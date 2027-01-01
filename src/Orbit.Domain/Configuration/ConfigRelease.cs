using Orbit.Domain.Common;

namespace Orbit.Domain.Configuration;

/// <summary>不可变的配置申请与审批状态。提交时固定基线修订，审核和放量时都须再次检查。</summary>
public sealed record ConfigRelease(long Id, Change Change, int Percentage, string Status,
    string Author, string? Reviewer, long CreatedAt, long UpdatedAt, CanaryTargets? Targets = null,
    int Priority = Canary.DefaultPriority)
{
    /// <summary>创建申请时必须明确基线。删除和首次创建不允许灰度，以免部分读者看不到配置。</summary>
    /// <param name="change">候选正文和基线修订。</param>
    /// <param name="current">当前正式版。</param>
    /// <param name="percentage">省略时，有指定客户端按 0 处理，否则为 100。</param>
    /// <param name="author">提交人。</param>
    /// <param name="now">提交时刻。</param>
    /// <param name="targets">指定的客户端，百分比在此之外另外选取。</param>
    /// <param name="priority">同一配置有多个灰度时的判断顺序，数值大的先判断。</param>
    public static ConfigRelease Submit(Change change, ConfigVersion? current, int? percentage, string author, long now,
        CanaryTargets? targets = null, int? priority = null)
    {
        if (change.ExpectedRevision is null) throw Fault.Invalid("提交申请需要 expectedRevision。");
        var share = percentage ?? (targets is null ? 100 : 0);
        if (targets is null && share is < 1 or > 100) throw Fault.Invalid("percentage 范围为 1 至 100。");
        if (targets is not null && share is < 0 or > 99) throw Fault.Invalid("指定客户端灰度时，percentage 范围为 0 至 99。");
        if (priority is < 1 or > 100) throw Fault.Invalid("priority 范围为 1 至 100。");
        if (priority is not null && share == 100) throw Fault.Invalid("只有灰度申请可以设置 priority。");
        if (!change.ShouldApply(current)) throw new Fault(ErrorCode.ConfigUnchanged, "配置没有变化。");
        if (share < 100 && (current is null || change.Content is null))
            throw Fault.Invalid("仅可对已存在的配置灰度更新。");
        return new(0, change, share, "pending", author, null, now, now, targets, priority ?? Canary.DefaultPriority);
    }

    /// <summary>监听和读取用于判断是否命中的元数据，不含正文。</summary>
    public Canary ToCanary() => new(Change.Key, Id, Percentage, Change.ExpectedRevision ?? 0, Targets, Priority);

    /// <summary>命中灰度的客户端读到的版本。修订号使用灰度游标，与监听返回的一致。</summary>
    public ConfigVersion Replace(ConfigVersion stable) => stable with
    {
        Format = Change.Format,
        Content = Change.Content ?? throw new InvalidDataException("灰度申请缺少正文。"),
        Revision = ToCanary().Revision,
        ModifiedAt = UpdatedAt
    };

    /// <summary>同一配置的另一个候选已全量发布。基线随之改变，此候选不会再命中，因此一并结束。</summary>
    public ConfigRelease End(long now) => this with { Status = "cancelled", UpdatedAt = now };

    /// <summary>审核和放量需要独立于作者的身份。撤销灰度只移除候选版本，稳定版本无需回写。</summary>
    public ConfigRelease Decide(string action, string actor, long now)
    {
        if (action == "cancel")
        {
            if (Status is not ("pending" or "canary")) throw new Fault(ErrorCode.ReleaseStateConflict, "该申请已结束。");
            if (actor != Author && actor != Reviewer)
                throw new Fault(ErrorCode.ReleaseActorNotAllowed, "仅提交者或原审核者可以撤销。");
            return this with { Status = "cancelled", UpdatedAt = now };
        }
        if (string.Equals(actor, Author, StringComparison.OrdinalIgnoreCase))
            throw new Fault(ErrorCode.ReleaseActorNotAllowed, "提交人不能审核或放量自己的申请。");
        var next = (Status, action) switch
        {
            ("pending", "approve") => Percentage < 100 ? "canary" : "published",
            ("pending", "reject") => "rejected",
            ("canary", "promote") => "published",
            _ => throw new Fault(ErrorCode.ReleaseStateConflict, "当前申请状态不支持此操作。")
        };
        return this with { Status = next, Reviewer = Reviewer ?? actor, UpdatedAt = now };
    }
}
