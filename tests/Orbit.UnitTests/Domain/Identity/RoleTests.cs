using System.Text.Json;
using Orbit.Domain.Common;
using Orbit.Domain.Configuration;
using Orbit.Domain.Identity;

namespace Orbit.UnitTests.Domain.Identity;

/// <summary>检查角色与账号授权的合并、上限和旧账号资料的读取。</summary>
public sealed class RoleTests
{
    private static readonly ResourceGrant Read = new("shop", "*", "config", "*", "read");
    private static readonly ResourceGrant Write = new("shop", "app", "config", "limits", "write");
    private static readonly ConfigKey Limits = new("shop", "app", "limits");

    private static Dictionary<string, Role> Index(params Role[] roles) => roles.ToDictionary(role => role.Name);

    /// <summary>直接授权和多个角色取并集，同一目标取较大的权限。</summary>
    [Fact]
    public void AccountGainsTheUnionOfItsRoles()
    {
        var roles = Index(Role.Create("viewer", "只读", [Read]), Role.Create("limits-owner", null, [Write, Read]));
        var account = Account.Create("lin", "person", null, ["viewer", "limits-owner"]).Resolve(roles);
        Assert.Empty(account.Grants);
        Assert.Equal([Read, Write], account.RoleGrants);
        var policy = account.Effective();
        Assert.Equal("writer", policy.Role);
        Assert.True(policy.Allows(Limits, true));
        Assert.True(policy.Allows(Limits with { Name = "other" }));
        Assert.False(policy.Allows(Limits with { Name = "other" }, true));
        Assert.False(policy.FullAccess);
    }

    /// <summary>角色修改后规则和版本都改变，直接授权和凭据保留。</summary>
    [Fact]
    public void RefreshReplacesRoleRulesAndVersion()
    {
        var role = Role.Create("editor", "", [Write]);
        var account = Account.Create("lin", "person", [Read], ["editor"]).Resolve(Index(role));
        var narrowed = account.Refresh(Index(role.Edit("", [Write with { Access = "metadata" }])));
        Assert.NotEqual(account.Version, narrowed.Version);
        Assert.True(narrowed.HasCredential);
        Assert.False(narrowed.Effective().Allows(Limits, true));
        Assert.True(narrowed.Effective().Allows(Limits));
    }

    /// <summary>编辑账号时省略角色表示不改，传空数组才解除。没有角色时必须保留至少一条授权，否则会成为不受限制的账号。</summary>
    [Fact]
    public void RolesAreKeptUnlessReplacedAndNeverLeaveAnAccountUnlimited()
    {
        var account = Account.Create("lin", "person", null, ["viewer"]);
        Assert.Equal(["viewer"], account.Edit(true, [], null).Roles);
        Assert.Empty(account.Edit(true, [Read], []).Roles);
        Assert.Throws<Fault>(() => account.Edit(true, [], []));
        Assert.Throws<Fault>(() => Account.Create("lin", "person", null));
        Assert.Throws<InvalidOperationException>(() => account.Effective());
    }

    [Fact]
    public void RejectsUnknownDuplicateAndExcessiveRoles()
    {
        var missing = Assert.Throws<Fault>(() => Account.Create("lin", "person", null, ["gone"]).Resolve(Index()));
        Assert.Equal(ErrorCode.RoleNotFound, missing.Code);
        Assert.Throws<Fault>(() => Account.Create("lin", "person", null, ["a", "a"]));
        Assert.Throws<Fault>(() => Account.Create("lin", "person", null, [.. Enumerable.Range(0, 17).Select(i => $"r{i}")]));
        foreach (var name in new[] { "admin", "Writer", "", "角色" }) Assert.Throws<Fault>(() => Role.Create(name, "", [Read]));
        Assert.Throws<Fault>(() => Role.Create("empty", "", []));
        Assert.Throws<Fault>(() => Role.Create("long", new string('x', 401), [Read]));

        ResourceGrant[] Rules(int seed) => [.. Enumerable.Range(0, 64).Select(i => Read with { Name = $"{seed}-{i}" })];
        var roles = Index([.. Enumerable.Range(0, 5).Select(i => Role.Create($"r{i}", "", Rules(i)))]);
        Assert.Equal(256, Account.Create("lin", "person", null, ["r0", "r1", "r2", "r3"]).Resolve(roles).RoleGrants.Count);
        Assert.Throws<Fault>(() => Account.Create("lin", "person", null, ["r0", "r1", "r2", "r3", "r4"]).Resolve(roles));
    }

    /// <summary>升级前保存的账号资料没有角色字段，读取后等同于没有绑定角色。</summary>
    [Fact]
    public void ReadsAccountsSavedBeforeRolesExisted()
    {
        const string saved = """
            {"Username":"web","Kind":"service","Enabled":true,"Grants":[{"NamespaceId":"shop","Group":"*","Resource":"config","Name":"*","Access":"read"}],
             "Version":"0123456789abcdef0123456789abcdef","HasCredential":true}
            """;
        var account = JsonSerializer.Deserialize<Account>(saved)!;
        Assert.Empty(account.Roles);
        Assert.Empty(account.RoleGrants);
        Assert.True(account.Effective().Allows(Limits));
        var again = JsonSerializer.Deserialize<Account>(JsonSerializer.Serialize(account.Edit(true, null, ["viewer"])
            .Resolve(Index(Role.Create("viewer", "", [Read])))))!;
        Assert.Equal(["viewer"], again.Roles);
        Assert.Equal([Read], again.RoleGrants);
    }
}
