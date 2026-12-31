// ============================================================================
// 模块分层：Domain / 外部动机与问题形成插件（Avls.Life.Motivation）
// 文件职责：维护当前实例的单条事实、提案和重试快照，拒绝篡改旧版本。
// ============================================================================

using Avls.Life.Mind.Sdk;

namespace Avls.Life.Motivation;

// 每个实例至多一份在途普通写入。消息内容被冻结，退避时不重算版本和证据。
internal sealed record PendingDelivery(Proposal Item, int Attempt, string Ticket);

internal sealed record MotiveState(GoalObservation? Last = null, long? KnownAt = null,
    long SeenCue = 0, bool Scheduled = false, double Drive = 0, string Question = "", Proposal? Active = null,
    PendingDelivery? Pending = null, long Submitted = 0, long Updated = 0, long Withdrawn = 0,
    string Status = "Idle", long? ReviewAt = null, string? ReviewTicket = null, long Reviews = 0)
{
    internal static double DriveFor(MotiveBinding binding, GoalObservation observation) =>
        0.60 * binding.Importance + 0.40 * binding.Confidence - 0.65 * observation.Attraction - binding.Friction;

    internal static string? Rejection(GoalObservation? old, GoalObservation next)
    {
        // 每次更新都是完整快照，可跨过未发送的观察序号。重复交付不会重算倾向或重新发送。
        if (next.Sequence <= 0 || next.GoalVersion <= 0) return "Invalid";
        if (old != null)
        {
            if (next.Sequence == old.Sequence) return next == old ? "Applied" : "Conflict";
            if (next.Sequence < old.Sequence || !old.Active || next.GoalVersion < old.GoalVersion)
                return "Stale";
        }
        if (!next.Active) return null;
        if (next.DueAt < 1 || next.Attraction is < 0 or > 100 ||
            next.EstimateVersion < 0 || next.ScopeVersion < 0 || next.TrimmedMinutes < 0 ||
            next.LowMinutes < 0 || next.HighMinutes < next.LowMinutes ||
            next.EstimateVersion == 0 && next.HighMinutes != 0 ||
            next.EstimateVersion > 0 && next.LowMinutes == 0) return "Invalid";
        if (old == null) return null;
        if (next.EstimateVersion < old.EstimateVersion || next.ScopeVersion < old.ScopeVersion) return "Stale";
        if (next.GoalVersion == old.GoalVersion && next.DueAt != old.DueAt ||
            next.EstimateVersion == old.EstimateVersion &&
                (next.LowMinutes != old.LowMinutes || next.HighMinutes != old.HighMinutes) ||
            next.ScopeVersion == old.ScopeVersion &&
                (next.TrimmedMinutes != old.TrimmedMinutes || next.ScopeKnown != old.ScopeKnown))
            return "Conflict";
        return null;
    }
}
