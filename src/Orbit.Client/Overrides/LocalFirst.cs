using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace Orbit.Client.Overrides;

/// <summary>让订阅优先使用本地应急文件中的内容。Orbit 的连接一直保持，关闭开关后可以立即恢复。</summary>
internal static class LocalFirst
{
    /// <summary>合并 Orbit 的推送和文件的变化。</summary>
    /// <param name="file">没有设置时原样返回 Orbit 的推送。</param>
    /// <param name="source">建立 Orbit 的订阅。</param>
    /// <param name="combine">根据文件内容和 Orbit 最近一次推送计算结果，文件中没有相关内容时原样返回后者。Orbit 还没有推送时为空。</param>
    /// <param name="same">文件中的无关内容变化后，结果相同就不再返回一次。</param>
    /// <param name="ct">取消订阅。</param>
    internal static async IAsyncEnumerable<T> Merge<T>(OverrideFile? file, Func<CancellationToken, IAsyncEnumerable<T>> source,
        Func<OverrideContent, T?, T?> combine, Func<T, T, bool> same, [EnumeratorCancellation] CancellationToken ct) where T : class
    {
        if (file is null)
        {
            await foreach (var item in source(ct).ConfigureAwait(false)) yield return item;
            yield break;
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        await using var items = source(stop.Token).GetAsyncEnumerator(CancellationToken.None);
        Task<bool>? next = null;
        try
        {
            var content = file.Current;
            var changed = file.WaitAsync(content, stop.Token);
            T? live = null, shown = combine(content, null);
            if (shown is not null) yield return shown;
            next = items.MoveNextAsync().AsTask();
            while (true)
            {
                // 文件中有内容时，Orbit 的订阅因为授权等原因结束也不影响使用，等开关关闭后再报告。
                var held = next.IsFaulted && combine(content, null) is not null;
                await Task.WhenAny(held ? changed : next, changed).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                var arrived = false;
                if (changed.IsCompleted)
                {
                    await changed.ConfigureAwait(false);
                    content = file.Current;
                    changed = file.WaitAsync(content, stop.Token);
                }
                else
                {
                    if (next.IsFaulted && combine(content, null) is not null) continue;
                    if (!await next.ConfigureAwait(false)) yield break;
                    (live, arrived) = (items.Current, true);
                }
                var value = combine(content, live);
                // 刚关闭开关时如果 Orbit 还没有推送过，继续使用文件中的内容，直到收到推送。
                if (value is not null && (arrived && ReferenceEquals(value, live) || shown is null || !same(value, shown)))
                {
                    shown = value;
                    yield return value;
                }
                if (arrived) next = items.MoveNextAsync().AsTask();
            }
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            // 读取完成之前不能释放枚举器。
            if (next is not null) await ((Task)next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }
}
