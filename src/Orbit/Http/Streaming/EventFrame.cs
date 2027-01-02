using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Orbit.Http.Streaming;

/// <summary>生成 SSE 帧。内容相同的帧只编码和压缩一次，由所有订阅者共用。</summary>
internal static class EventFrame
{
    // 以推送内容为键。最后一位订阅者改用新内容后，旧帧随之回收。
    private static readonly ConditionalWeakTable<object, Lazy<byte[]>> Shared = [];

    private static readonly ConditionalWeakTable<byte[], Lazy<byte[]>> Compressed = [];

    /// <summary>gzip 文件头。压缩的事件流先发送它，再依次发送各个压缩后的帧。</summary>
    internal static readonly byte[] GzipHeader = [0x1f, 0x8b, 8, 0, 0, 0, 0, 0, 0, 0xff];

    // Web 默认 JSON 编码将换行转义，单条事件的 data 始终只占一行。
    internal static byte[] Encode(string kind, object data) =>
        Encoding.UTF8.GetBytes($"event: {kind}\ndata: {JsonSerializer.Serialize(data, JsonSerializerOptions.Web)}\n\n");

    internal static readonly byte[] Ping = Encode("ping", new { });

    /// <summary>授权失效，客户端不应再重连。</summary>
    internal static readonly byte[] Denied = Encode("denied", new { });

    /// <summary>
    /// 附带重连时间的心跳。retry 是 SSE 标准字段，收到后应在这段时间内随机选一个时刻改连其他节点。
    /// 不认识它的客户端把这一帧当作普通心跳，连接断开后再按自己的间隔重连。
    /// </summary>
    internal static readonly byte[] Move = [.. "retry: 200\n"u8, .. Ping];

    /// <summary>编码由多位订阅者共享的内容。source 须为不可变对象，且同一对象总是对应同样的帧。</summary>
    internal static byte[] Share<T>(T source, string kind, Func<T, object> data) where T : class =>
        Shared.GetValue(source, _ => new(() => Encode(kind, data(source)))).Value;

    /// <summary>
    /// 压缩一帧。每帧不引用之前的内容并对齐到整字节，所以任意几帧都能拼成有效的 gzip 数据，
    /// 每条连接不必各自压缩一遍。连接没有终点，因此不发送 gzip 的结尾校验。
    /// </summary>
    internal static byte[] Compress(byte[] frame) => Compressed.GetValue(frame, _ => new(() =>
    {
        using var output = new MemoryStream();
        using var deflate = new DeflateStream(output, CompressionLevel.Optimal, leaveOpen: true);
        deflate.Write(frame);
        deflate.Flush();
        // 关闭压缩流会写入结束标记，必须在此之前取出内容。
        return output.ToArray();
    })).Value;
}
