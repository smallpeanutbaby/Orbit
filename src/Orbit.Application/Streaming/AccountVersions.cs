using Orbit.Application.Clusters;
using Orbit.Application.Identity;

namespace Orbit.Application.Streaming;

/// <summary>推送前核对账号版本。一次变更会同时唤醒许多连接，等待中的连接共用下一次查询。</summary>
public sealed class AccountVersions(IIdentityStore accounts, Deployment server)
{
    private readonly SharedCalls<string, IReadOnlyDictionary<string, string>> _reads = new(batch =>
        BriefFailures.RetryAsync(ct => accounts.Versions(server.ClusterId, batch.ToHashSet(), ct)));

    /// <summary>读取账号的当前版本，账号不存在时为空。查询一定在本次调用之后开始，不会返回更早的结果。</summary>
    /// <param name="account">需要核对的动态账号。</param>
    /// <param name="ct">只取消本次等待，不影响同批的其他连接。</param>
    public async Task<string?> ReadAsync(string account, CancellationToken ct) =>
        (await _reads.Run(account).WaitAsync(ct)).GetValueOrDefault(account);
}
