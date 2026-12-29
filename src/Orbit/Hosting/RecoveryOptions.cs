namespace Orbit.Hosting;

/// <summary>离线维护与定时备份共用配置。密钥不进入日志、快照路径或业务 API。</summary>
internal sealed class RecoveryOptions
{
    internal required string Action { get; init; }
    internal required string Path { get; init; }
    internal required byte[] Key { get; init; }
    internal required int Interval { get; init; }
    internal required int MaxAge { get; init; }

    internal static RecoveryOptions Read(IConfigurationSection section, IWebHostEnvironment env)
    {
        var action = section["Action"]?.ToLowerInvariant() ?? "serve";
        var interval = section.GetValue("IntervalSeconds", 0);
        var age = section.GetValue("MaxAgeSeconds", 300);
        if (action is not ("serve" or "backup" or "restore" or "follow" or "promote" or "lease") ||
            interval is < 0 or > 86400 || age < 1 || action == "follow" && interval == 0)
            throw new InvalidOperationException("请检查 Orbit:Recovery 的动作、周期和时效要求。");
        var key = new byte[32];
        var path = "";
        if (action is "backup" or "restore" or "follow" || action == "serve" && interval > 0)
        {
            if (!Convert.TryFromBase64String(section["Key"] ?? "", key, out var length) || length != key.Length)
                throw new InvalidOperationException("请为快照设置独立的 Orbit__Recovery__Key，使用 32 字节的 Base64 编码。");
            path = System.IO.Path.GetFullPath(section["Path"] ?? "backup/latest.orbit", env.ContentRootPath);
            var web = env.WebRootPath ?? System.IO.Path.Combine(env.ContentRootPath, "wwwroot");
            var relative = System.IO.Path.GetRelativePath(web, path);
            if (!path.EndsWith(".orbit", StringComparison.Ordinal) ||
                !System.IO.Path.IsPathRooted(relative) && !relative.StartsWith(".." + System.IO.Path.DirectorySeparatorChar))
                throw new InvalidOperationException("快照必须是 wwwroot 外的 .orbit 文件。");
        }
        return new() { Action = action, Interval = interval, MaxAge = age, Path = path, Key = key };
    }
}
