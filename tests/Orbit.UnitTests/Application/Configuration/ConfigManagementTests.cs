using Orbit.Application.Abstractions;
using Orbit.Application.Configuration;
using Orbit.Domain.Common;
using Orbit.Domain.Configuration;
using Orbit.UnitTests.Support;

namespace Orbit.UnitTests.Application.Configuration;

/// <summary>验证克隆以指定的稳定版本为准，沿用目标配置的审批与并发机制。</summary>
public sealed class ConfigManagementTests
{
    private readonly TestStore _db = new();
    private readonly UserScope _user = new("test", "writer");
    private readonly ConfigKey _source = new("dev", "billing", "options");
    private readonly ConfigKey _target = new("prod", "billing", "options");

    public ConfigManagementTests()
    {
        _db.Versions[_source] = new("dev", "billing", "options", "json", "{}", 4, 900);
    }

    [Fact]
    public async Task ApprovalCopiesTheReviewedSnapshot()
    {
        var service = new ConfigManagement(_db, new(true));
        var result = await service.Clone(_user, _source, 4, _target, 0, default);
        Assert.Equal(0, result.Revision);
        Assert.True(result.ApprovalId > 0);
        Assert.Equal("prod", _db.Guard);
        Assert.False(_db.Versions.ContainsKey(_target));
        _db.Versions.Remove(_source);
        await new ReleaseService(_db).Decide(new("test", "reviewer"), "prod", result.ApprovalId, "approve", default);
        Assert.Equal("{}", _db.Versions[_target].Content);
        Assert.Equal("json", _db.Versions[_target].Format);
    }

    [Fact]
    public async Task SnapshotChangesFailBeforeTargetWrite()
    {
        var service = new ConfigManagement(_db, new(false));
        var error = await Assert.ThrowsAsync<Fault>(() => service.Clone(_user, _source, 3, _target, 0, default));
        Assert.Equal(Failure.Conflict, error.Kind);
        Assert.Empty(_db.Changes);
        Assert.Empty(_db.AuditLog);
    }
}
