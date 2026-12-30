using Orbit.Application.Clusters;
using Orbit.Application.Identity;

namespace Orbit.Application.Streaming;

/// <summary>推送前核对账号版本。一次变更会同时唤醒许多连接，等待中的连接共用下一次查询。</summary>
public sealed class AccountVersions(IIdentityStore accounts, Deployment server)
{
    private readonly Lock _gate = new();
    private Batch? _waiting;
    private bool _running;

    private sealed class Batch
    {
        internal readonly HashSet<string> Accounts = [];
        internal readonly TaskCompletionSource<IReadOnlyDictionary<string, string>> Result =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>读取账号的当前版本，账号不存在时为空。查询一定在本次调用之后开始，不会返回更早的结果。</summary>
    /// <param name="account">需要核对的动态账号。</param>
    /// <param name="ct">只取消本次等待，不影响同批的其他连接。</param>
    public async Task<string?> ReadAsync(string account, CancellationToken ct)
    {
        Batch batch;
        lock (_gate)
        {
            batch = _waiting ??= new();
            batch.Accounts.Add(account);
            if (!_running)
            {
                _running = true;
                // 共享任务不继承第一个请求的上下文和身份。
                using (ExecutionContext.SuppressFlow())
                    _ = Task.Run(RunAsync, CancellationToken.None);
            }
        }
        return (await batch.Result.Task.WaitAsync(ct)).GetValueOrDefault(account);
    }

    // 同一时刻最多执行一次查询，期间到达的连接合并到下一次。
    private async Task RunAsync()
    {
        while (true)
        {
            Batch batch;
            lock (_gate)
            {
                if (_waiting is null)
                {
                    _running = false;
                    return;
                }
                (batch, _waiting) = (_waiting, null);
            }
            try
            {
                batch.Result.SetResult(await BriefFailures.RetryAsync(
                    ct => accounts.Versions(server.ClusterId, batch.Accounts, ct)));
            }
            catch (Exception ex) { batch.Result.SetException(ex); }
        }
    }
}
