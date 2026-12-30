using Orbit.Domain.Common;
using Orbit.Domain.Identity;

namespace Orbit.Domain.Applications;

/// <summary>
/// 一个命名空间内的应用资料和声明式依赖。Code 是稳定标识，Version 是业务版本，
/// StateTag 是每次提交都会改变的并发标记。账号关联只保存用户名。
/// </summary>
public sealed record ManagedApplication(string NamespaceId, string Code, string Name, string Owner,
    string Team, string Version, string Description, IReadOnlyList<ServiceLink> Services,
    IReadOnlyList<ConfigLink> Configs, IReadOnlyList<string> DependsOn, IReadOnlyList<string> Accounts,
    string StateTag = "", long UpdatedAt = 0)
{
    /// <summary>与 SDK 上报的应用标识保持一致，可直接作为一个 URL 路径段。</summary>
    public static void CheckCode(string? code)
    {
        static bool Alphanumeric(char c) => char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c);
        if (code is not { Length: >= 1 and <= 64 } || !Alphanumeric(code[0]) ||
            code.Any(c => !Alphanumeric(c) && c is not ('-' or '_' or '.')))
            throw Fault.Invalid("应用编码须以小写字母或数字开头，限 1 到 64 个小写字母、数字、点、下划线或连字符。");
    }

    /// <summary>先验证单条资料，再在空间锁内核对其他应用和账号。允许提前声明尚未部署的服务和配置。</summary>
    public void Validate()
    {
        CheckCode(Code);
        CheckText(NamespaceId, "namespaceId", 200);
        CheckText(Name, "name", 120);
        CheckText(Owner, "owner", 120);
        CheckText(Team, "team", 120, optional: true);
        CheckText(Version, "version", 120, optional: true);
        if (Description is null || Description.Length > 500 || Description.Contains('\0'))
            throw Fault.Invalid("应用说明最长 500 个字符，不能包含空字符。");

        CheckSet(Services, "services");
        foreach (var item in Services)
        {
            CheckText(item.Group, "group", 200);
            CheckText(item.Service, "service", 200);
            if (item.Service.Contains("@@")) throw Fault.Invalid("请使用独立的 group 与 service 字段。");
        }
        CheckSet(Configs, "configs");
        foreach (var item in Configs)
        {
            CheckText(item.Group, "group", 200);
            CheckText(item.Key, "key", 200);
        }
        CheckSet(Accounts, "accounts");
        foreach (var username in Accounts) Account.ValidateName(username);
        CheckSet(DependsOn, "dependsOn");
        foreach (var code in DependsOn) CheckCode(code);
        if (DependsOn.Contains(Code)) throw Fault.Invalid("应用不能依赖自身。");
    }

    /// <summary>同一服务只有一个责任应用。同一分组与名称在不同空间互不干扰。</summary>
    public void CheckRelations(IReadOnlyList<ManagedApplication> applications)
    {
        var known = applications.Where(a => a.NamespaceId == NamespaceId && a.Code != Code).ToArray();
        var codes = known.Select(a => a.Code).ToHashSet(StringComparer.Ordinal);
        if (DependsOn.Any(code => !codes.Contains(code)))
            throw new Fault(ErrorCode.ApplicationDependencyMissing, "依赖的应用不在当前命名空间，请先创建或刷新。");
        var desired = Services.ToHashSet();
        if (desired.Count == 0) return;
        foreach (var other in known)
            if (other.Services.Any(desired.Contains))
                throw new Fault(ErrorCode.ApplicationServiceTaken, $"服务已归属应用 {other.Code}，请先解除原有关联。");
    }

    private static void CheckText(string? value, string field, int max, bool optional = false)
    {
        if (value is null || (!optional && value.Length == 0) || value.Length > max ||
            value != value.Trim() || value.Any(char.IsControl))
            throw Fault.Invalid($"{field} 长度应为 {(optional ? 0 : 1)} 到 {max}，不能包含首尾空白或控制字符。");
    }

    private static void CheckSet<T>(IReadOnlyList<T>? values, string field)
    {
        if (values is null || values.Count > 64 || values.Any(x => x is null) ||
            values.Distinct().Count() != values.Count)
            throw Fault.Invalid($"{field} 最多允许 64 项，不能包含 null 或重复项。");
    }
}
