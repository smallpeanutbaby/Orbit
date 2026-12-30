using Orbit.Application.Clusters;
using Orbit.Application.Identity;

namespace Orbit.Application.Streaming;

/// <summary>把同一时刻到期的连接心跳合并为一次续约和一次账号查询，数据库开销不随空闲连接数增长。</summary>
public sealed class ConnectionChecks(IStreamStore directory, IIdentityStore accounts, Deployment server)
{
    private static readonly TimeSpan Window = TimeSpan.FromMilliseconds(20);
    private readonly Lock _gate = new();
    private Batch? _open;

    private sealed class Batch
    {
        internal readonly HashSet<string> Leases = [];
        internal readonly HashSet<string> Accounts = [];
        internal readonly TaskCompletionSource<(IReadOnlySet<string> Alive, IReadOnlyDictionary<string, string> Versions)>
            Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>续约连接并读取账号的当前版本。查询一定在本次调用之后开始，不会返回更早的结果。</summary>
    /// <param name="lease">只含一个目标的连接租约。</param>
    /// <param name="account">需要核对的动态账号，不需要时为空。</param>
    /// <param name="ct">只取消本次等待，不影响同批的其他连接。</param>
    public async Task<ConnectionState> CheckAsync(StreamLease lease, string? account, CancellationToken ct)
    {
        Batch batch;
        lock (_gate)
        {
            if (_open is null)
            {
                var created = _open = new();
                using (ExecutionContext.SuppressFlow())
                    _ = Task.Run(() => RunAsync(created), CancellationToken.None);
            }
            batch = _open;
            batch.Leases.Add(lease.Id);
            if (account is not null) batch.Accounts.Add(account);
        }
        var (alive, versions) = await batch.Result.Task.WaitAsync(ct);
        return new(alive.Contains(lease.Id), account is null ? null : versions.GetValueOrDefault(account));
    }

    private async Task RunAsync(Batch batch)
    {
        await Task.Delay(Window);
        // 封口后不再加入新的连接，集合可以安全读取。
        lock (_gate) _open = null;
        try
        {
            batch.Result.SetResult(await ReadAsync(batch));
        }
        catch (Exception ex) { batch.Result.SetException(ex); }
    }

    // 续约和读取账号版本都可以安全重复。
    private Task<(IReadOnlySet<string>, IReadOnlyDictionary<string, string>)> ReadAsync(Batch batch) =>
        BriefFailures.RetryAsync<(IReadOnlySet<string>, IReadOnlyDictionary<string, string>)>(async ct =>
        {
            var alive = await directory.Renew(batch.Leases, ct);
            return (alive, batch.Accounts.Count == 0 ? new Dictionary<string, string>()
                : await accounts.Versions(server.ClusterId, batch.Accounts, ct));
        });
}
