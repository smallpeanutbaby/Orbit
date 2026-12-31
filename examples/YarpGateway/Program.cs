using Orbit.Client;
using Orbit.Client.Services;
using Orbit.Yarp;
using Yarp.ReverseProxy.Configuration;

var builder = WebApplication.CreateBuilder(args);
var settings = builder.Configuration;
var target = new OrbitServiceTarget("orders",
    settings["ORBIT_NAMESPACE"] ?? "public",
    settings["ORBIT_GROUP"] ?? "DEFAULT_GROUP",
    settings["ORBIT_ZONES"]?.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries));

// 订阅与业务转发使用独立的 HTTP 客户端。宿主停止时容器会释放注册中心连接。
builder.Services.AddSingleton(_ => new HttpClient(new HttpClientHandler { AllowAutoRedirect = false })
{
    Timeout = TimeSpan.FromSeconds(5)
});
builder.Services.AddSingleton(sp => new OrbitClient(sp.GetRequiredService<HttpClient>(),
    [new Uri(settings["ORBIT_URL"] ?? "http://127.0.0.1:8848")],
    settings["ORBIT_USERNAME"], settings["ORBIT_PASSWORD"],
    expectedClusterId: settings["ORBIT_CLUSTER_ID"] ?? "default", appId: "yarp-gateway"));

// 路径和查询字符串原样转发。只允许显式声明的路由使用注册中心中的服务。
builder.Services.AddReverseProxy()
    .LoadFromMemory([new RouteConfig
    {
        RouteId = "orders",
        ClusterId = "orders",
        Match = new RouteMatch { Path = "/orders/{**catch-all}" }
    }], [])
    // 按控制台中设置的实例权重分流。省略策略时使用 YARP 默认的负载均衡。
    .AddOrbitCluster(new ClusterConfig
    {
        ClusterId = "orders",
        LoadBalancingPolicy = OrbitYarpExtensions.WeightedPolicy
    }, target);

var app = builder.Build();
app.MapReverseProxy();
await app.RunAsync();
