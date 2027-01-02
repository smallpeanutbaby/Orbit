using System.Buffers.Binary;
using System.Text;

namespace Orbit.Application.Dns;

/// <summary>按协议编码答复。</summary>
public static class DnsWriter
{
    /// <summary>UDP 答复的最大长度。更长时会被网络拆分，部分防火墙会丢弃拆分后的数据。</summary>
    public const int MaxDatagram = 1232;

    private const int ExtensionLength = 11;

    /// <summary>编码一次答复，不超过指定长度。记录放不下时设置截断标志，对方会改用 TCP 重新查询。</summary>
    public static byte[] Write(DnsQuery query, DnsReply reply, int ttlSeconds, int limit)
    {
        var output = new MemoryStream(Math.Min(limit, MaxDatagram));
        output.Write(stackalloc byte[12]);
        output.Write(query.Question);
        var room = limit - (query.Extended ? ExtensionLength : 0);
        var answers = Append(output, reply.Answers, ttlSeconds, room);
        var truncated = answers < reply.Answers.Count;
        var zone = reply.Zone is { } info ? Append(output, [info], ttlSeconds, room) : 0;
        var extra = truncated ? 0 : Append(output, reply.Extra, ttlSeconds, room);
        if (query.Extended)
        {
            // 结果超过 4 位时，高位放在扩展信息中。
            output.WriteByte(0);
            Number(output, (ushort)DnsType.Opt);
            Number(output, MaxDatagram);
            output.Write([(byte)((int)reply.Code >> 4), 0, 0, 0, 0, 0]);
            extra++;
        }
        var packet = output.ToArray();
        // 依次为答复、操作类型、权威、截断、是否要求递归和结果。不提供递归查询。
        var flags = 0x8000 | query.Flags & 0x7900 | (reply.Code is DnsCode.NoError or DnsCode.NameError ? 0x0400 : 0) |
            (truncated ? 0x0200 : 0) | (int)reply.Code & 0xF;
        ReadOnlySpan<int> header = [query.Id, flags, query.Question.Length > 0 ? 1 : 0, answers, zone, extra];
        for (var i = 0; i < header.Length; i++) BinaryPrimitives.WriteUInt16BigEndian(packet.AsSpan(i * 2), (ushort)header[i]);
        return packet;
    }

    /// <summary>编码名称，每一段之前为长度，以零结尾。</summary>
    internal static byte[] Encode(string name)
    {
        var output = new MemoryStream(name.Length + 2);
        foreach (var label in name.Split('.'))
        {
            output.WriteByte((byte)label.Length);
            output.Write(Encoding.ASCII.GetBytes(label));
        }
        output.WriteByte(0);
        return output.ToArray();
    }

    internal static void Number(Stream output, int value) => output.Write([(byte)(value >> 8), (byte)value]);

    private static int Append(MemoryStream output, IReadOnlyList<DnsRecord> records, int ttlSeconds, int room)
    {
        for (var i = 0; i < records.Count; i++)
        {
            var record = records[i];
            // 与所查名称相同时指向问题部分，从第 12 字节开始。
            byte[] owner = record.Name is { } name ? Encode(name) : [0xC0, 12];
            if (output.Length + owner.Length + 10 + record.Data.Length > room) return i;
            output.Write(owner);
            Number(output, (ushort)record.Type);
            Number(output, 1);
            Number(output, ttlSeconds >> 16);
            Number(output, ttlSeconds);
            Number(output, record.Data.Length);
            output.Write(record.Data);
        }
        return records.Count;
    }
}
