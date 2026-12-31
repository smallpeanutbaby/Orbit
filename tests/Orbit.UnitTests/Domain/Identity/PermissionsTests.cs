using Orbit.Domain.Common;
using Orbit.Domain.Configuration;
using Orbit.Domain.Identity;
using Orbit.Domain.Naming;

namespace Orbit.UnitTests.Domain.Identity;

/// <summary>覆盖角色上限、同名资源隔离、授权交集和账号校验。</summary>
public sealed class PermissionsTests
{
    private static readonly ConfigKey Key = new("team", "shop", "orders");
    private static readonly ResourceGrant Rule = new("team", "shop", "config", "orders", "metadata");

    /// <summary>只允许列出元数据的授权不应影响同名服务，也不能与另一条写权限拼接。</summary>
    [Fact]
    public void MixedRulesDoNotCombineAttributes()
    {
        var policy = Permissions.Scoped([
            Rule, new("team", "*", "service", "orders", "read"),
            new("test", "shop", "config", "*", "write")
        ]);
        Assert.Equal("writer", policy.Role);
        Assert.Equal("team", policy.DefaultNamespace);
        Assert.True(policy.AllowsMetadata(Key));
        Assert.False(policy.Allows(Key));
        Assert.False(policy.Allows(Key, true));
        Assert.False(policy.AllowsMetadata(Key with { Group = "other" }));
        Assert.True(policy.Allows(Key with { NamespaceId = "test", Name = "other" }, true));
        Assert.True(policy.Allows(new ServiceKey("team", "other", "orders")));
        Assert.False(policy.Allows(new ServiceKey("team", "shop", "orders"), true));
        Assert.False(policy.Allows(new ServiceKey("team", "shop", "Orders")));
        Assert.False(policy.AllowsNamespace("public"));
    }

    /// <summary>固定角色可读取所有资源，只有管理员和写入角色能修改。</summary>
    [Theory]
    [InlineData("admin", true)]
    [InlineData("writer", true)]
    [InlineData("reader", false)]
    public void BuiltInRolesStillCheckWritePermission(string role, bool canWrite)
    {
        var permissions = Permissions.BuiltIn(role);
        Assert.True(permissions.FullAccess);
        Assert.True(permissions.Allows(Key));
        Assert.Equal(canWrite, permissions.Allows(Key, true));
        Assert.Equal(role == "admin", permissions.AllowsApproval(Key));
    }

    /// <summary>审批包含读取但不含写入，写入也不含审批。两者只能在各自命中的资源上叠加。</summary>
    [Fact]
    public void ApprovalAndWriteAreSeparateGrants()
    {
        var approve = Rule with { Access = "approve" };
        var write = Rule with { Access = "write" };
        var approver = Permissions.Scoped([approve]);
        Assert.Equal("approver", approver.Role);
        Assert.True(approver.AllowsMetadata(Key));
        Assert.True(approver.Allows(Key));
        Assert.False(approver.Allows(Key, true));
        Assert.True(approver.AllowsApproval(Key));
        Assert.False(approver.AllowsApproval(Key with { NamespaceId = "test" }));
        Assert.False(approver.AllowsApproval(Key with { Group = "other" }));
        Assert.False(approver.AllowsApproval(Key with { Name = "other" }));
        Assert.False(Permissions.Scoped([write]).AllowsApproval(Key));

        var both = Permissions.Scoped([write, approve]);
        Assert.Equal("writer", both.Role);
        Assert.True(both.Allows(Key, true) && both.AllowsApproval(Key));
        Assert.Throws<Fault>(() => Permissions.Scoped([approve, approve]));
        Assert.Throws<Fault>(() => Permissions.Scoped([write, approve, Rule]));
        Assert.Throws<Fault>(() => Permissions.Scoped([approve with { Resource = "service" }]));
    }

    /// <summary>空数组、空项、未知权限和重复规则均不产生可用身份。</summary>
    [Fact]
    public void InvalidGrantSetsAreRejected()
    {
        Assert.Throws<Fault>(() => Permissions.Scoped(null));
        Assert.Throws<Fault>(() => Permissions.Scoped([]));
        Assert.Throws<Fault>(() => Permissions.Scoped([null!]));
        Assert.Throws<Fault>(() => Permissions.Scoped([Rule, Rule with { Access = "write" }]));
        Assert.Throws<Fault>(() => Permissions.Scoped([Rule with { NamespaceId = "*" }]));
        Assert.Throws<Fault>(() => Permissions.Scoped([Rule with { Name = " order " }]));
        Assert.Throws<Fault>(() => Permissions.Scoped([Rule with { Resource = "service" }]));
        Assert.Throws<Fault>(() => Permissions.Scoped([Rule with { Access = "admin" }]));
        Assert.Throws<Fault>(() => Permissions.Scoped(
            Enumerable.Range(0, 65).Select(i => Rule with { Name = $"item{i}" }).ToArray()));
    }

    /// <summary>账号不可冒用部署角色或路径片段，统一使用小写标识。</summary>
    [Theory]
    [InlineData("admin")]
    [InlineData("writer")]
    [InlineData("reader")]
    [InlineData("..")]
    [InlineData("a/b")]
    [InlineData("Alice")]
    [InlineData("")]
    public void ReservedAndInvalidNamesAreRejected(string name) =>
        Assert.Throws<Fault>(() => Account.Create(name, "person", [Rule]));

    /// <summary>禁用清空凭据，重复启用不会让旧凭据恢复，服务账号永远不能建立浏览器会话。</summary>
    [Fact]
    public void DisabledCredentialsNeverRevive()
    {
        var service = Account.Create("worker-1", "service", [Rule]);
        Assert.True(service.CanAuthenticate(false));
        Assert.False(service.CanAuthenticate(true));
        var disabled = service.Edit(false, [Rule]);
        Assert.NotEqual(service.Version, disabled.Version);
        Assert.Throws<Fault>(() => disabled.ChangeCredential(true));
        var enabled = disabled.Edit(true, [Rule]);
        Assert.False(enabled.CanAuthenticate(false));
        Assert.True(enabled.ChangeCredential(true).CanAuthenticate(false));
    }
}
