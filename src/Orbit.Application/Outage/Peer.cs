using Orbit.Application.Streaming;
using Orbit.Domain.Clusters;
using Orbit.Domain.Naming;

namespace Orbit.Application.Outage;

/// <summary>同一集群的另一个节点，以及还没有发给它的变更。除 Sending 外都由调用方加锁访问。</summary>
internal sealed class Peer
{
    internal Peer(Member node, Func<Peer, Task<bool>> exchange) =>
        (Node, Sending) = (node, new(_ => exchange(this)));

    internal Member Node { get; set; }

    /// <summary>同一时刻只向一个节点发送一条消息，期间产生的变更合并到下一条。</summary>
    internal SharedCalls<bool, bool> Sending { get; }

    /// <summary>已经尝试过联系。</summary>
    internal bool Checked { get; set; }

    /// <summary>从何时起一直发送失败，使用单调时钟。没有失败时为空。</summary>
    internal long? FailingSince { get; set; }

    /// <summary>最近一次发送成功。</summary>
    internal bool Connected { get; set; }

    /// <summary>最近一次收到对方消息的时刻，使用单调时钟。</summary>
    internal long? HeardAt { get; set; }

    /// <summary>对方最近一次回复时能够访问数据库。</summary>
    internal bool Up { get; set; }

    /// <summary>最近一次发送失败的原因。</summary>
    internal string Problem { get; set; } = "";

    /// <summary>对方最近一次回复时能够联系上的节点。</summary>
    internal string[] Contacts { get; set; } = [];

    /// <summary>对方最近一次与数据库核对距回复时的时长。</summary>
    internal TimeSpan Age { get; set; }

    /// <summary>还没有得到确认的变更。</summary>
    internal HashSet<InstanceKey> Pending { get; } = [];

    /// <summary>此时刻之前收到的心跳已经发送。</summary>
    internal long BeatsSent { get; set; }

    /// <summary>发给对方的消息编号，以及从对方收到的最大编号。</summary>
    internal long Sent { get; set; }

    internal long Received { get; set; }
}
