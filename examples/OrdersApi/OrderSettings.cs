namespace OrdersApi;

/// <summary>订单接口的业务设置。本地默认值在 appsettings.json 中，发布到 Orbit 后由远端值覆盖。</summary>
internal sealed class OrderSettings
{
    public int PageSize { get; set; }
    public string? Notice { get; set; }
}
