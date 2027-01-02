using System.Buffers.Binary;
using System.Text;

namespace Orbit.Application.Dns;

/// <summary>收到的查询。格式错误时仍保留编号，以便答复原因。</summary>
public sealed class DnsQuery
{
    private const int HeaderLength = 12;
    private const int MaxName = 255;
    private const int MaxLabel = 63;

    private DnsQuery(ushort id, ushort flags)
    {
        Id = id;
        Flags = flags;
    }

    /// <summary>请求编号，原样返回。</summary>
    public ushort Id { get; }

    /// <summary>请求的标志位，答复时沿用操作类型和递归要求。</summary>
    internal ushort Flags { get; }

    /// <summary>无法处理的原因，可以处理时为 <see cref="DnsCode.NoError"/>。</summary>
    public DnsCode Problem { get; private set; }

    /// <summary>所查的名称，不带末尾的点。</summary>
    public string Name { get; private set; } = "";

    /// <summary>所查的记录类型。</summary>
    public DnsType Type { get; private set; }

    /// <summary>问题部分的原文。答复必须保留原来的大小写，部分解析器据此识别伪造的答复。</summary>
    internal byte[] Question { get; private set; } = [];

    /// <summary>请求带有扩展信息，答复时也要附带。</summary>
    internal bool Extended { get; private set; }

    /// <summary>对方通过 UDP 最多能接收的长度。</summary>
    public int PayloadLimit { get; private set; } = 512;

    /// <summary>解析请求。过短的内容和其他服务器的答复不应回复，返回空值。</summary>
    public static DnsQuery? Read(ReadOnlySpan<byte> packet)
    {
        if (packet.Length < HeaderLength) return null;
        var flags = Number(packet, 2);
        if ((flags & 0x8000) != 0) return null;
        var query = new DnsQuery(Number(packet, 0), flags);
        query.Problem = (flags & 0x7800) != 0 ? DnsCode.NotImplemented : query.ReadBody(packet);
        return query;
    }

    private DnsCode ReadBody(ReadOnlySpan<byte> packet)
    {
        // 一次只有一个问题，查询中不应包含答案。
        if (Number(packet, 4) != 1 || Number(packet, 6) != 0 || Number(packet, 8) != 0) return DnsCode.FormatError;
        var (at, labels) = (HeaderLength, new List<string>());
        while (true)
        {
            if (at >= packet.Length) return DnsCode.FormatError;
            var length = packet[at++];
            if (length == 0) break;
            if (length > MaxLabel || at + length > packet.Length || at + length - HeaderLength >= MaxName) return DnsCode.FormatError;
            labels.Add(Encoding.UTF8.GetString(packet.Slice(at, length)));
            at += length;
        }
        if (at + 4 > packet.Length) return DnsCode.FormatError;
        Name = string.Join('.', labels);
        Type = (DnsType)Number(packet, at);
        var @class = Number(packet, at + 2);
        at += 4;
        Question = packet[HeaderLength..at].ToArray();
        for (var extra = Number(packet, 10); extra > 0; extra--)
            if (!ReadExtra(packet, ref at, out var version)) return DnsCode.FormatError;
            else if (version != 0) return DnsCode.BadVersion;
        // 1 为互联网，255 为任意。
        return @class is 1 or 255 ? DnsCode.NoError : DnsCode.Refused;
    }

    // 只识别扩展信息，其他附加记录跳过。
    private bool ReadExtra(ReadOnlySpan<byte> packet, ref int at, out int version)
    {
        version = 0;
        while (true)
        {
            if (at >= packet.Length) return false;
            var length = packet[at++];
            if (length == 0) break;
            if (length >= 0xC0)
            {
                at++;
                break;
            }
            if (length > MaxLabel) return false;
            at += length;
        }
        if (at + 10 > packet.Length) return false;
        var (type, limit, size) = (Number(packet, at), Number(packet, at + 2), Number(packet, at + 8));
        if (type == (ushort)DnsType.Opt)
        {
            (Extended, version) = (true, packet[at + 5]);
            PayloadLimit = Math.Max(PayloadLimit, limit);
        }
        at += 10 + size;
        return at <= packet.Length;
    }

    private static ushort Number(ReadOnlySpan<byte> packet, int at) => BinaryPrimitives.ReadUInt16BigEndian(packet[at..]);
}
