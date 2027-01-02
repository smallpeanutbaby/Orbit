using System.Globalization;
using Orbit.Application.Operations;

namespace Orbit.Http;

/// <summary>在核对账号之前检查流量上限，超出时以最小的开销拒绝。</summary>
internal sealed class TrafficMiddleware(RequestDelegate next, TrafficControl traffic)
{
    /// <summary>长连接在整个请求期间占用一个名额，其他请求只消耗一次额度。</summary>
    public async Task InvokeAsync(HttpContext ctx)
    {
        if (ctx.GetEndpoint()?.Metadata.GetMetadata<TrafficClass>()?.Kind is not { } kind)
        {
            await next(ctx);
            return;
        }
        var source = ctx.Connection.RemoteIpAddress?.ToString() ?? "";
        if (kind != TrafficKind.Connections)
        {
            if (traffic.Enter(kind, source) is { } wait) throw Limited(ctx, wait, "当前节点的请求过多，请稍后重试。");
            await next(ctx);
            return;
        }
        if (!traffic.Connect(source)) throw Limited(ctx, TimeSpan.FromSeconds(5), "当前节点的长连接数量已达上限，请稍后重试。");
        try { await next(ctx); }
        finally { traffic.Disconnect(source); }
    }

    private static ApiError Limited(HttpContext ctx, TimeSpan wait, string message)
    {
        ctx.Response.Headers.RetryAfter = Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        return new(ApiErrorCode.RateLimited, message);
    }
}
