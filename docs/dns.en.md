# Find services through DNS

[简体中文](dns.md) · **English**

[Service discovery](discovery.en.md) · [Server settings](settings.en.md#dns-server) · [HTTP API](api.en.md#registration-and-discovery) · [Operations](operations.en.md)

Programs without an Orbit SDK can find services too, for example legacy systems, Nginx, third-party software, and scripts. They use a domain name such as `orders.orbit` as the address, and the DNS resolver of the system does the lookup. Available from 0.0.7 and off by default.

Applications that can use an [SDK](sdks.en.md) should still do so. DNS answers are cached, so changes take a few seconds to show, and most programs do not retry another address on their own.

## Turn it on

Set a listening address on every node, then restart:

```bash
export Orbit__Dns__Listen=127.0.0.1:8653
```

Register an instance and query it with `dig`:

```bash
dig @127.0.0.1 -p 8653 orders.orbit +short
dig @127.0.0.1 -p 8653 orders.orbit SRV
```

The first command returns the IP addresses of available instances. The second also returns ports and weights. The results follow the same rules as [service queries](discovery.en.md): only healthy, enabled instances with a weight above zero, subject to the protection threshold.

To serve other machines, use `0.0.0.0:8653` and set `Orbit__AllowRemote=true`. A container has to publish both protocols, for example `-p 8653:8653/udp -p 8653:8653/tcp`.

> **DNS queries carry no account.** Every machine that reaches this port can look up the addresses of all services in the listed namespaces. Only `public` is listed by default. Restrict the sources with a firewall, and never expose the port to the internet.

## Names

The full form is `service.group.namespace.orbit`. The default group `DEFAULT_GROUP` and the first listed namespace can be left out.

| Name | Service |
| --- | --- |
| `orders.orbit` | First namespace, default group |
| `orders.shop.orbit` | First namespace, group `shop` |
| `orders.prod.orbit` | Namespace `prod`, default group |
| `orders.shop.prod.orbit` | Namespace `prod`, group `shop` |

- **Serve more namespaces.** Set `Orbit__Dns__Namespaces=public,prod`. Namespaces that are not listed cannot be looked up.
- **Names are not case-sensitive.** Service names may contain dots. `Shop.Billing` becomes `shop.billing.orbit`.
- **If a group and a namespace share a name,** `orders.prod.orbit` always means the namespace `prod`. A group with that name in another namespace cannot take it over.
- **Change the suffix.** Set `Orbit__Dns__Suffix`, for example to `svc.example.com`. Do not use a domain that exists on the internet, or normal access to it breaks.

## Supported records

| Type | Contents |
| --- | --- |
| A, AAAA | IPv4 or IPv6 addresses of the instances, without duplicates and in random order. They contain no port, so they suit services whose instances all use the same one |
| SRV | Address, port, and weight of each instance. `_http._tcp.orders.orbit` works as well |

When a service has many instances, one UDP reply cannot hold all addresses, and the resolver switches to TCP on its own. Firewalls therefore need to allow both UDP and TCP.

## Make a system use Orbit for DNS

Do not make Orbit the only DNS server of a system. It answers names under `orbit` and refuses everything else. Instead, let your existing DNS server forward this suffix to Orbit, and list all nodes.

**CoreDNS and Kubernetes**

Add a block to the CoreDNS configuration. In Kubernetes, it is in the ConfigMap `coredns` in the namespace `kube-system`.

```text
orbit:53 {
    errors
    cache 5
    forward . 10.0.0.11:8653 10.0.0.12:8653 10.0.0.13:8653 {
        failover SERVFAIL REFUSED
    }
}
```

With `failover`, CoreDNS tries the next node when one cannot read the services for a moment. Older CoreDNS versions do not have this option, so leave it out there.

**dnsmasq**

```text
server=/orbit/10.0.0.11#8653
server=/orbit/10.0.0.12#8653
all-servers
```

Keep `all-servers`. By default dnsmasq uses only one of them. In our test, about a third of the queries failed after that node stopped, each after a wait of 4 seconds. With the option, the same test had no failures.

**Nginx**

From 1.27.3, open source Nginx reads ports and weights from SRV records and follows instance changes without a reload.

```nginx
resolver 10.0.0.2 valid=5s;
upstream orders {
    zone orders 64k;
    server orders.orbit service=http resolve;
}
```

Set `resolver` to the CoreDNS or dnsmasq server from above.

## Caching and failures

- **How soon changes show.** Answers may be cached for 5 seconds by default. Change this with `Orbit__Dns__TtlSeconds`. Some programs ignore it. Java, for example, caches for 30 seconds by default, and some programs look a name up only once at startup.
- **New services.** A node answers for them after at most 1 second. If the name was looked up before, the cached answer has to expire first.
- **Database outage.** Nodes keep answering, including for ephemeral instances registered during the outage. If a node cannot read at all, it uses the last result from the past 30 minutes.
- **Node failure.** The forwarding server switches to another node. In our test with CoreDNS and two nodes, one node was killed and all 196 queries in the following 10 seconds succeeded.
- **Traffic limits.** With [traffic limits](settings.en.md#traffic-limits), DNS queries count as reads per second. Queries over the limit get `REFUSED`.

## Monitoring and troubleshooting

`orbit_dns_queries_total` counts queries by `result`:

| `result` | Meaning |
| --- | --- |
| `answered` | Records were returned |
| `empty` | The service exists, but has no available instance or no record of the requested type |
| `unknown` | There is no such service |
| `refused` | The name is outside the suffix, or a traffic limit was exceeded |
| `invalid` | The request is malformed or not supported |
| `failed` | The services could not be read for the moment |
| `dropped` | Too many queries at the same time, so no answer was sent |

- **The node does not start and reports that it cannot listen.** Another program uses the port, or the process may not use ports below 1024. On Ubuntu, `systemd-resolved` occupies `127.0.0.53:53`.
- **The answer is `NXDOMAIN`.** Check the service name, group, and namespace, then make sure that the namespace is listed in `Orbit__Dns__Namespaces`.
- **The query succeeds without an address.** The service exists, but all instances are unhealthy, disabled, or have a weight of zero. AAAA queries look the same for services without an IPv6 address.
- **`dig` works, but the application cannot resolve the name.** The application uses the DNS server of the system. Check the forwarding rule.
