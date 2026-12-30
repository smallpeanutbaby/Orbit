# Orbit.Client

面向 .NET 10 的独立 SDK。支持实例注册、租约续期、服务发现、配置管理和 SSE 订阅。无需引入服务端、数据库驱动或网关。

Standalone .NET 10 SDK for service registration, lease renewal, discovery, configuration and SSE subscriptions. It has no gateway or database dependencies.

```csharp
using Orbit.Client;
using Orbit.Client.Services;

using var http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false });
var client = new OrbitClient(http, [new Uri("http://127.0.0.1:8848")],
    Environment.GetEnvironmentVariable("ORBIT_TOKEN"), expectedClusterId: "default");
var target = new OrbitServiceTarget("orders");
foreach (var endpoint in await target.ResolveAsync(client))
    Console.WriteLine(endpoint);
```

在长期运行的进程中复用 HttpClient 和 OrbitClient。网关应用按需选用 Orbit.Yarp 或 Orbit.Ocelot。
Reuse both clients for the lifetime of your service. For a gateway, choose Orbit.Yarp or Orbit.Ocelot.

[中文接入指南](https://github.com/smallpeanutbaby/Orbit/blob/main/docs/client.md) · [English guide](https://github.com/smallpeanutbaby/Orbit/blob/main/docs/client.en.md)
