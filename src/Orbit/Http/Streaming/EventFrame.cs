using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace Orbit.Http.Streaming;

/// <summary>生成 SSE 帧。内容相同的帧只编码一次，由所有订阅者共用。</summary>
internal static class EventFrame
{
    // 以推送内容为键。最后一位订阅者改用新内容后，旧帧随之回收。
    private static readonly ConditionalWeakTable<object, Lazy<byte[]>> Shared = [];

    // Web 默认 JSON 编码将换行转义，单条事件的 data 始终只占一行。
    internal static byte[] Encode(string kind, object data) =>
        Encoding.UTF8.GetBytes($"event: {kind}\ndata: {JsonSerializer.Serialize(data, JsonSerializerOptions.Web)}\n\n");

    /// <summary>编码由多位订阅者共享的内容。source 须为不可变对象，且同一对象总是对应同样的帧。</summary>
    internal static byte[] Share<T>(T source, string kind, Func<T, object> data) where T : class =>
        Shared.GetValue(source, _ => new(() => Encode(kind, data(source)))).Value;
}
