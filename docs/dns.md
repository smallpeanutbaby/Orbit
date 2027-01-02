# 通过 DNS 查询服务

**简体中文** · [English](dns.en.md)

[服务发现](discovery.md) · [服务端参数](settings.md#dns-服务) · [HTTP API](api.md#注册与发现) · [运行手册](operations.md)

没有 Orbit SDK 的程序也能找到服务，例如旧系统、Nginx、第三方软件和脚本。它们只需要把 `orders.orbit` 这样的域名当作地址使用，由系统自带的 DNS 解析完成查询。从 0.0.7 起可用，默认关闭。

能使用 SDK 的应用仍建议使用 [SDK](sdks.md)。DNS 有缓存，实例变化要等几秒才能体现，多数程序也不会自动重试其他地址。

## 开启

在每个节点上设置监听地址，然后重启：

```bash
export Orbit__Dns__Listen=127.0.0.1:8653
```

注册一个实例后，用 `dig` 查询：

```bash
dig @127.0.0.1 -p 8653 orders.orbit +short
dig @127.0.0.1 -p 8653 orders.orbit SRV
```

第一条返回可用实例的 IP，第二条还包含端口和权重。结果与 [服务查询](discovery.md)使用同一套规则，只包含健康、启用且权重大于零的实例，并遵守保护阈值。

让其他机器使用时，把地址改为 `0.0.0.0:8653` 并设置 `Orbit__AllowRemote=true`。容器需要同时发布两种协议，例如 `-p 8653:8653/udp -p 8653:8653/tcp`。

> **DNS 查询没有账号。** 能访问这个端口的机器，都能查到所列命名空间中全部服务的地址。默认只开放 `public`。请用防火墙限制来源，不要暴露到公网。

## 名称的写法

完整的写法是 `服务.分组.命名空间.orbit`。默认分组 `DEFAULT_GROUP` 和列表中的第一个命名空间可以省略。

| 名称 | 对应的服务 |
| --- | --- |
| `orders.orbit` | 第一个命名空间，默认分组 |
| `orders.shop.orbit` | 第一个命名空间，分组 `shop` |
| `orders.prod.orbit` | 命名空间 `prod`，默认分组 |
| `orders.shop.prod.orbit` | 命名空间 `prod`，分组 `shop` |

- **开放其他命名空间。** 设置 `Orbit__Dns__Namespaces=public,prod`。没有列出的命名空间查询不到。
- **不区分大小写。** 服务名可以带点，例如 `Shop.Billing` 的名称为 `shop.billing.orbit`。
- **分组与命名空间同名时，** `orders.prod.orbit` 始终表示命名空间 `prod`，其他命名空间的同名分组不能占用它。
- **更换后缀。** 设置 `Orbit__Dns__Suffix`，例如 `svc.example.com`。不要使用公网上已有的域名，以免影响正常访问。

## 支持的记录

| 类型 | 内容 |
| --- | --- |
| A、AAAA | 实例的 IPv4 或 IPv6 地址，去除重复并打乱顺序。不包含端口，适合所有实例使用同一个端口的服务 |
| SRV | 每个实例的地址、端口和权重。也接受 `_http._tcp.orders.orbit` 这种写法 |

实例很多时，一次 UDP 答复放不下全部地址，解析器会自动改用 TCP。所以防火墙要同时放行 UDP 和 TCP。

## 让系统使用 Orbit 的 DNS

不要把 Orbit 直接设为系统的唯一 DNS 服务器，它只答复 `orbit` 后缀，其他域名一律拒绝。正确做法是让现有的 DNS 服务器只把这个后缀转发给 Orbit，并填写全部节点。

**CoreDNS 和 Kubernetes**

在 CoreDNS 的配置中增加一段。Kubernetes 的配置位于 `kube-system` 命名空间的 ConfigMap `coredns`。

```text
orbit:53 {
    errors
    cache 5
    forward . 10.0.0.11:8653 10.0.0.12:8653 10.0.0.13:8653 {
        failover SERVFAIL REFUSED
    }
}
```

`failover` 让 CoreDNS 在一个节点暂时无法读取服务时改用下一个。旧版本的 CoreDNS 没有这个选项，可以去掉。

**dnsmasq**

```text
server=/orbit/10.0.0.11#8653
server=/orbit/10.0.0.12#8653
all-servers
```

`all-servers` 不能省略。默认情况下 dnsmasq 只使用其中一台，实测该节点停机后约三分之一的查询失败，每次等待 4 秒。加上后同样的测试没有失败。

**Nginx**

从 1.27.3 起，开源版本的 Nginx 可以按 SRV 记录取得端口和权重，实例变化时不需要重新加载。

```nginx
resolver 10.0.0.2 valid=5s;
upstream orders {
    zone orders 64k;
    server orders.orbit service=http resolve;
}
```

`resolver` 填写上面配置的 CoreDNS 或 dnsmasq。

## 缓存和故障

- **变化多久生效。** 默认允许缓存 5 秒，用 `Orbit__Dns__TtlSeconds` 修改。部分程序会忽略这个时间，例如 Java 默认缓存 30 秒，还有程序只在启动时查询一次。
- **新注册的服务。** 节点最多 1 秒后能答复。之前查询过这个名称时，还要等缓存到期。
- **数据库中断。** 节点继续答复，中断期间注册的临时实例也能查询。完全无法读取时，使用 30 分钟内的最近一次结果。
- **节点停机。** 转发服务器会改用其他节点。实测 CoreDNS 转发到两个节点，其中一个突然停机，10 秒内的 196 次查询全部成功。
- **流量上限。** 设置了[流量上限](settings.md#流量上限)时，DNS 查询计入每秒读取次数，超出时答复 `REFUSED`。

## 监控和排查

`orbit_dns_queries_total` 按 `result` 统计查询次数：

| `result` | 含义 |
| --- | --- |
| `answered` | 返回了记录 |
| `empty` | 服务存在，但没有可用的实例，或者没有所查的记录类型 |
| `unknown` | 没有这个服务 |
| `refused` | 名称不以指定后缀结尾，或者超出流量上限 |
| `invalid` | 请求格式错误或不支持 |
| `failed` | 暂时无法读取服务 |
| `dropped` | 同时处理的查询过多，没有答复 |

- **节点无法启动，提示无法监听。** 端口被其他程序占用，或者没有权限使用 1024 以下的端口。Ubuntu 的 `systemd-resolved` 会占用 `127.0.0.53:53`。
- **返回 `NXDOMAIN`。** 核对服务名、分组和命名空间，再确认命名空间已经列在 `Orbit__Dns__Namespaces` 中。
- **返回成功但没有地址。** 服务存在，但实例都不健康、已停用或权重为零。查询 AAAA 时，没有 IPv6 地址的服务也是这样。
- **`dig` 有结果，应用却无法解析。** 应用使用的是系统的 DNS 服务器，请检查转发设置。
