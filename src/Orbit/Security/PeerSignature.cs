using System.Security.Cryptography;
using System.Text;
using Orbit.Application.Outage;
using Orbit.Domain.Clusters;

namespace Orbit.Security;

/// <summary>
/// 节点之间的消息签名。密钥由双方本次启动的标识组成，只保存在数据库中，能读取数据库的节点才能互相通信。
/// </summary>
internal static class PeerSignature
{
    internal const string NodeHeader = "X-Orbit-Node";
    internal const string SequenceHeader = "X-Orbit-Sequence";
    internal const string DigestHeader = "X-Orbit-Digest";
    internal const string SignatureHeader = "X-Orbit-Signature";

    /// <summary>正文的摘要。先核对签名再读取正文，不必为无效的请求占用内存。</summary>
    internal static string Digest(ReadOnlySpan<byte> body) => Convert.ToHexStringLower(SHA256.HashData(body));

    /// <summary>签名包含方向、双方、编号和正文摘要，不能挪用到其他消息。</summary>
    /// <param name="from">发送这段内容的节点。</param>
    /// <param name="to">接收的节点。</param>
    /// <param name="reply">是否为回复。</param>
    /// <param name="sequence">消息编号，回复使用原消息的编号。</param>
    /// <param name="digest">正文摘要。</param>
    internal static string Sign(Member from, Member to, bool reply, long sequence, string digest)
    {
        // 双方使用相同的密钥，按节点名排序。
        var (first, second) = string.CompareOrdinal(from.NodeId, to.NodeId) < 0 ? (from, to) : (to, from);
        var key = Encoding.UTF8.GetBytes($"{first.SessionId}:{second.SessionId}");
        var text = string.Join('\n', reply ? "orbit-peer-reply" : "orbit-peer-message", from.ClusterId, from.NodeId, to.NodeId,
            sequence.ToString(System.Globalization.CultureInfo.InvariantCulture), digest);
        return Convert.ToHexStringLower(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(text)));
    }

    /// <summary>用固定时间比较签名。</summary>
    internal static bool Matches(string expected, string? actual) => actual is not null &&
        CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected), Encoding.ASCII.GetBytes(actual));
}
