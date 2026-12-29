# Orbit

**C# 服务注册、发现与配置中心** · 0.3.0 · .NET 10 · ASP.NET Core · Dapper

Orbit 帮助应用找到可用的服务地址，读取和监听配置。服务端提供独立的 JSON API 和中文控制台，C# 客户端支持同集群节点切换。单机可以直接使用 SQLite，多节点共用 PostgreSQL 或 MySQL。

> **升级提示**　0.3 重新设计了 HTTP 协议和 C# SDK，旧客户端需要同步升级。业务接口统一在 `/api/v1` 下，健康检查为 `/health`。升级前请看[迁移说明](docs/upgrade.md)。

[控制台入门](docs/console.md) · [HTTP 示例](docs/api.md) · [OpenAPI](docs/openapi.yaml) · [C# SDK](docs/client.md) · [工程架构](docs/architecture.md) · [功能审查](docs/review.md)

## 五分钟试用

准备 [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)。在仓库根目录执行以下命令，保持第一个终端运行。

```sh
dotnet restore Orbit.slnx --locked-mode
dotnet run --project src/Orbit
```

在浏览器地址栏打开 <http://127.0.0.1:8848>。默认仅接受本机请求，无需登录，任何本机进程都可以读写。SQLite 的默认文件是 `src/Orbit/data/orbit.db`。如果使用已编译的运行包，安装 ASP.NET Core Runtime 10，在解压目录执行 `dotnet Orbit.dll`。

另开一个终端，在仓库根目录启动示例。

```sh
dotnet run --project examples/DemoClient -- --watch
```

1. 确认终端打印了 `demo-...` 命名空间和“心跳成功”。在控制台刷新并选择该命名空间。
2. 在“服务发现”查看 `demo-orders`。示例只注册回环地址，不会在 18080 端口启动业务网站。
3. 在“配置中心”编辑 `orders.json`，发布后打开历史，对比两个版本。恢复会以当前版本为条件重新发布。
4. 按 Ctrl+C 停止示例。示例会尝试注销实例并删除自己发布的配置。若你改过配置，新版本会保留。结束演练后可以手动清理。

## 第一次调用 API

以下 Bash 示例仅针对未启用认证的本机。它在独立的临时命名空间里发布和读取配置，最后删除刚发布的版本。需要 curl 和 Python 3。

```bash
set -e
base=http://127.0.0.1:8848/api/v1
ns="readme-$(date +%s)-$$"
result=$(curl -fsS -X PUT "$base/configs" -H 'Content-Type: application/json' \
  -d "{\"namespaceId\":\"$ns\",\"key\":\"theme\",\"content\":\"blue\",\"expectedRevision\":0}")
revision=$(printf '%s' "$result" | python3 -c 'import json,sys; print(json.load(sys.stdin)["revision"])')
curl -fsS "$base/configs?namespaceId=$ns&key=theme"
curl -fsS -X DELETE "$base/configs?namespaceId=$ns&key=theme&expectedRevision=$revision"
```

读取结果包含 `content` 和正整数 `revision`。并发写入导致版本变化时，条件删除会返回 409。详见[实例注册与发现、监听和恢复](docs/api.md)。

## 部署选择

| 使用场景 | 推荐配置 | 说明 |
| --- | --- | --- |
| 本机开发 | SQLite + Standalone | 启动时自动建表，临时实例在单机重启后清空 |
| 多节点服务 | PostgreSQL 或 MySQL + Cluster | 同一可写库、相同集群 ID 与实例租期，每个节点使用独立 ID |
| 两套逻辑环境 | [双集群三节点 Compose](deploy/README.md) | alpha 运行两个节点，beta 运行一个节点。三者共享 PostgreSQL |
| 需要独立管理权限 | 分开数据库、令牌和票据密钥 | 同库管理员可跨集群操作，命名空间只提供数据分组 |

**上线前要确认的边界**　共享主库故障会影响所有节点。当前没有跨库复制、个人账号授权、配置密文存储或主动业务探活。配置正文和历史可由有读取权限的账号查看。远程访问须显式开启认证并配置受保护的传输。不要把默认开发模式直接开放到网络。

## 模块与文档

| 目标 | 代码入口 | 指南 |
| --- | --- | --- |
| 管理实例、配置、命名空间、审计 | [中文控制台](src/Orbit/wwwroot) | [控制台操作](docs/console.md) |
| 接入服务端 | [HTTP 路由](src/Orbit/Http) · [客户端](src/Orbit.Client) | [接口参考](docs/api.md) · [C# 示例](docs/client.md) |
| 修改业务规则 | [领域模型](src/Orbit.Domain) · [应用用例](src/Orbit.Application) | [架构与写入时序](docs/architecture.md) |
| 配置和部署 | [宿主](src/Orbit/Hosting) · [数据库](src/Orbit.Infrastructure) | [参数表](docs/settings.md) · [运维手册](docs/operations.md) |
| 参与开发 | [单元测试](tests/Orbit.UnitTests) · [分层检查](tests/architecture.py) | [开发约定](CONTRIBUTING.md) · [测试说明](docs/testing.md) |
| 评估升级 | [示例程序](examples/DemoClient) | [升级检查表](docs/upgrade.md) · [代码审查与功能缺口](docs/review.md) |

## 构建与验证

```sh
dotnet test tests/Orbit.UnitTests -c Release
python3 tests/verify.py
node --test tests/config-text.test.cjs tests/console-api.test.cjs
dotnet publish src/Orbit/Orbit.csproj -c Release --no-self-contained -p:UseAppHost=false -o artifacts/Orbit
```

Python 脚本覆盖依赖锁、Release 构建、C# 单元测试、工程约束、HTTP、升级、集群和客户端切换。Node 测试独立运行，浏览器控制台自身无需 Node 构建。独立外部数据库的验证步骤见[测试说明](docs/testing.md)。
