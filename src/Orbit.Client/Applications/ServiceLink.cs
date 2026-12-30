namespace Orbit.Client.Applications;

/// <summary>应用所属空间内的服务声明。未部署时仍可提前设置。</summary>
public sealed record ServiceLink(string Service, string Group = "DEFAULT_GROUP");
