// ============================================================================
// 模块分层：Plugin / 动机状态存储（Avls.Life.Motivation）
// 文件职责：无损保存最近一次目标和复核进度，将低频投递与计时字段从常规观察中分离。
// ============================================================================

using Avls.Life.Mind.Sdk;

namespace Avls.Life.Motivation;

// 同一个事务槽内保持原子性。整数时钟和版本不经过浮点数，空值与零分别保存。
// Drive 先写，避免在缓冲区尾部为浮点数预留空间时触发扩容。
internal sealed record MotiveSnapshot(double Drive, long? KnownAt, string Status,
    long[] Versions, int[] Amounts, bool[] Flags, DeliverySnapshot? Delivery)
{
    internal static MotiveSnapshot Capture(MotiveState state)
    {
        var last = state.Last;
        return new(state.Drive, state.KnownAt, state.Status,
            last is null ? [state.SeenCue] :
                [state.SeenCue, last.Sequence, last.DueAt, last.GoalVersion, last.EstimateVersion, last.ScopeVersion],
            last is null ? [] : [last.LowMinutes, last.HighMinutes, last.Attraction, last.TrimmedMinutes],
            last is null ? [state.Scheduled] : [state.Scheduled, last.NoticeClock, last.Active, last.ScopeKnown],
            DeliverySnapshot.Capture(state));
    }

    internal MotiveState Restore()
    {
        // 心理回想可以先于第一份目标到达，此时仍须保留已预约的复核。
        if (Versions is [var seen] && Amounts is [] && Flags is [var reserved])
            return Build(null, seen, reserved);
        if (Versions is not [var cue, var sequence, var due, var goal, var estimate, var scope] ||
            Amounts is not [var low, var high, var attraction, var trimmed] ||
            Flags is not [var scheduled, var clock, var active, var known])
            throw new InvalidOperationException("动机状态快照布局无效。");
        var last = new GoalObservation(sequence, due, goal, estimate, low, high, attraction, clock,
            active, trimmed, scope, known);
        return Build(last, cue, scheduled);
    }

    private MotiveState Build(GoalObservation? last, long seen, bool scheduled) =>
        new(last, KnownAt, seen, scheduled, Drive, Delivery?.Question ?? "", Delivery?.Active, Delivery?.Pending,
            Delivery?.Submitted ?? 0, Delivery?.Updated ?? 0, Delivery?.Withdrawn ?? 0, Status,
            Delivery?.ReviewAt, Delivery?.ReviewTicket, Delivery?.Reviews ?? 0);
}

// 无投递历史、问题或计时状态时省略整个子记录。即使没有活动提案，也不能丢掉累计游标。
internal sealed record DeliverySnapshot(string Question, Proposal? Active, PendingDelivery? Pending,
    long Submitted, long Updated, long Withdrawn, long? ReviewAt, string? ReviewTicket, long Reviews)
{
    internal static DeliverySnapshot? Capture(MotiveState state) =>
        state is { Question: "", Active: null, Pending: null, Submitted: 0, Updated: 0, Withdrawn: 0,
            ReviewAt: null, ReviewTicket: null, Reviews: 0 }
            ? null
            : new(state.Question, state.Active, state.Pending, state.Submitted, state.Updated, state.Withdrawn,
                state.ReviewAt, state.ReviewTicket, state.Reviews);
}
