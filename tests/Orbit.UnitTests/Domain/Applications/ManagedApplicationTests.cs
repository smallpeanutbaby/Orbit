using Orbit.Domain.Applications;
using Orbit.Domain.Common;

namespace Orbit.UnitTests.Domain.Applications;

/// <summary>应用代码边界、重复关联和服务认领规则。</summary>
public sealed class ManagedApplicationTests
{
    private static readonly ManagedApplication App = new("dev", "shop", "商城", "小何", "", "1", "",
        [new("orders", "submit")], [new("sys", "theme")], [], []);

    [Theory]
    [InlineData("")]
    [InlineData("Shop")]
    [InlineData("shop/a")]
    [InlineData("-shop")]
    [InlineData("shop ")]
    [InlineData("商店")]
    public void RejectsInvalidCode(string code) =>
        Assert.Equal(Failure.Invalid, Assert.Throws<Fault>(() => (App with { Code = code }).Validate()).Kind);

    [Fact]
    public void RejectsNullDuplicateUnboundedAndSelfReferences()
    {
        var invalid = new[]
        {
            App with { Services = [null!] },
            App with { Services = [new("a", "b@@c")] },
            App with { Services = [new("a", "b"), new("a", "b")] },
            App with { Configs = [new("a", " key")] },
            App with { Configs = Enumerable.Range(1, 65).Select(i => new ConfigLink("a", i.ToString())).ToArray() },
            App with { DependsOn = [App.Code] },
            App with { DependsOn = ["ok", "ok"] },
            App with { Accounts = ["admin"] },
            App with { Name = "" },
            App with { Owner = new string('a', 121) },
            App with { Description = "x\0y" }
        };
        foreach (var item in invalid) Assert.Equal(Failure.Invalid, Assert.Throws<Fault>(item.Validate).Kind);
    }

    [Fact]
    public void ServicesHaveOneOwnerPerScopeAndConfigsCanBeShared()
    {
        var peer = App with { Code = "mobile" };
        Assert.Equal(Failure.Conflict, Assert.Throws<Fault>(() => App.CheckRelations([peer])).Kind);
        App.CheckRelations([peer with { Services = [new("delivery", "submit")] }]);
        App.CheckRelations([peer with { NamespaceId = "other" }]);
        var missing = App with { DependsOn = ["mobile"] };
        Assert.Throws<Fault>(() => missing.CheckRelations([peer with { NamespaceId = "other" }]));
    }
}
