using Orbit.Infrastructure.Database;

var builder = WebApplication.CreateBuilder(args);
var settings = ServerOptions.Read(builder);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.WebHost.UseUrls(settings.Urls).ConfigureKestrel(server =>
{
    server.AddServerHeader = false;
    server.Limits.MaxRequestBodySize = 1024 * 1024;
});
builder.Services.AddSingleton(settings);
builder.Services.AddSingleton(settings.Server);
using var store = new OrbitStore(settings.Database, settings.Server);
builder.Services.AddSingleton<IOrbitStore>(store);
builder.Services.AddSingleton<Registry>();
builder.Services.AddSingleton<ConfigurationCenter>();
builder.Services.AddSingleton<ConsoleService>();
builder.Services.AddSingleton<ClusterManager>();
builder.Services.AddSingleton<NodeWorker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<NodeWorker>());
builder.Services.AddOrbitLogin(settings);

var app = builder.Build();
await store.Initialize(app.Lifetime.ApplicationStopping);
app.UseMiddleware<RequestBoundary>();
app.UseDefaultFiles();
app.UseStaticFiles();
app.UseRouting();
app.UseRateLimiter();
app.UseAuthentication();
app.UseMiddleware<ScopeMiddleware>();

app.MapGet("/health", (NodeWorker worker) => worker.Ready
    ? Results.Json(new { status = "UP", application = "Orbit" })
    : Results.StatusCode(503)).WithMetadata(new PublicOperation());
app.MapAccounts(settings.Access);
app.MapNaming(app.Services.GetRequiredService<Registry>(), settings.Server);
app.MapConfig(app.Services.GetRequiredService<ConfigurationCenter>());
app.MapConsole(settings.Server, settings.Access);
app.Lifetime.ApplicationStarted.Register(() =>
    app.Logger.LogInformation("Orbit {Version} {Cluster}/{Node} · {Provider} · {Urls}",
        settings.Server.Version, settings.Server.ClusterId, settings.Server.NodeId,
        settings.Server.Provider, string.Join(", ", app.Urls)));
await app.RunAsync();
