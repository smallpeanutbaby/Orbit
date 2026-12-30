using Orbit.Domain.Common;

namespace Orbit.Domain.Configuration;

/// <summary>不可变的配置申请与审批状态。提交时固定基线修订，审核和放量时都须再次检查。</summary>
public sealed record ConfigRelease(long Id, Change Change, int Percentage, string Status,
    string Author, string? Reviewer, long CreatedAt, long UpdatedAt)
{
    /// <summary>创建申请时必须明确基线。删除和首次创建不允许灰度，以免部分读者看不到配置。</summary>
    public static ConfigRelease Submit(Change change, ConfigVersion? current, int percentage, string author, long now)
    {
        if (change.ExpectedRevision is null) throw Fault.Invalid("提交申请需要 expectedRevision。");
        if (percentage is < 1 or > 100) throw Fault.Invalid("percentage 范围为 1 至 100。");
        if (!change.ShouldApply(current)) throw new Fault(ErrorCode.ConfigUnchanged, "配置没有变化。");
        if (percentage < 100 && (current is null || change.Content is null))
            throw Fault.Invalid("仅可对已存在的配置灰度更新。");
        return new(0, change, percentage, "pending", author, null, now, now);
    }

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
