using Orbit.Infrastructure.Persistence;
using Orbit.Infrastructure.Recovery;

namespace Orbit.Hosting;

/// <summary>维护模式不监听 HTTP 端口。提升由运维在隔离原主库后单独执行，不依据网络超时自动切主。</summary>
internal static class RecoveryCommands
{
    internal static async Task Run(RecoveryOptions plan, ServerOptions settings, ConfigProtection protection,
        Orbit.Application.Clusters.IWriteConsensus consensus)
    {
        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, args) => { args.Cancel = true; stop.Cancel(); };
        var ct = stop.Token;
        var server = settings.Server;
        var database = settings.Database;
        var standby = new StandbyDatabase(database, server, protection, consensus);
        switch (plan.Action)
        {
            case "backup":
                var writer = new SnapshotWriter(database, server.ClusterId);
                var stamp = await writer.Export(plan.Path, plan.Key, ct);
                Console.WriteLine($"backup cluster={server.ClusterId} snapshot={stamp}");
                break;
            case "lease":
                await LeaseMaintenance.Update(database, server, consensus, ct);
                Console.WriteLine($"lease cluster={server.ClusterId} applied");
                break;
            case "promote":
                var promoted = await standby.Promote(plan.MaxAge, ct);
                Console.WriteLine($"promote cluster={server.ClusterId} snapshot={promoted}");
                break;
            case "restore":
            case "follow":
                await standby.Prepare(ct);
                do
                {
                    try
                    {
                        var current = await standby.Apply(plan.Path, plan.Key, ct);
                        var age = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - current;
                        Console.WriteLine($"standby cluster={server.ClusterId} snapshot={current} ageMs={age}");
                        if (age > plan.MaxAge * 1000L) Console.Error.WriteLine("快照滞后超过提升阈值。");
                    }
                    catch (Exception error) when (plan.Action == "follow" && !ct.IsCancellationRequested &&
                        error is IOException or System.Data.Common.DbException or System.Security.Cryptography.CryptographicException)
                    {
                        Console.Error.WriteLine($"同步失败，保留上次快照并重试。{error.GetType().Name}");
                    }
                    if (plan.Action == "restore") break;
                    await Task.Delay(TimeSpan.FromSeconds(plan.Interval), ct);
                } while (!ct.IsCancellationRequested);
                break;
        }
    }
}
