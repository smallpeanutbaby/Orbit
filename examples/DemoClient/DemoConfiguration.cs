using System.Net;
using Orbit.Client;
using Orbit.Client.Configuration;

namespace DemoClient;

/// <summary>保存本次发布返回的修订号，退出时仅删除该修订号对应的当前配置。</summary>
internal sealed class DemoConfiguration(OrbitClient client, string namespaceId)
{
    private readonly ConfigKey _key = new("orders.json", namespaceId);
    private long? _revision;

    internal async Task PublishAsync()
    {
        // 只允许新建。直接使用提交响应中的修订号，避免随后读取时将其他人的版本当作自己的版本。
        var published = await client.Configs.PutAsync(_key, """{"pageSize":20}""", "json", expectedRevision: 0);
        _revision = published.Revision;
        Console.WriteLine($"已发布 {_key.Key} · 修订号 {_revision}");
    }

    internal async Task DeleteIfUnchangedAsync()
    {
        if (_revision is not long revision) return;
        try
        {
            await client.Configs.DeleteAsync(_key, expectedRevision: revision);
            Console.WriteLine("已删除演示配置");
        }
        catch (OrbitException ex) when (ex.StatusCode == HttpStatusCode.Conflict)
        {
            Console.WriteLine("演示配置已变更，保留当前配置。");
        }
    }
}
