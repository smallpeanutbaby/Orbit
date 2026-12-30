namespace Orbit.Client.Applications;

/// <summary>应用所属空间内的配置声明，不包含配置正文。</summary>
public sealed record ConfigLink(string Key, string Group = "DEFAULT_GROUP");
