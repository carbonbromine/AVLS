// ============================================================================
// 模块分层：Domain / Plugin Layer - Activity（Avls.Life.Activity）
// 文件职责：管理唯一私有预约、正边界补排和拒绝后遗失识别，禁止凭据外泄或盲目重发。
// ============================================================================

using Avls.Framework;

namespace Avls.Life.Activity;

internal sealed partial class Engine
{
    /// <summary>无论物理取消是否成功都推进代次，防止迟到工作命中新意图。</summary>
    private static Plan Cancel(PluginTransactionContext ctx, Plan p)
    {
        if (p.Wake.Reservation is { } reservation) ctx.CancelReservation(reservation);
        return p with { Wake = new(checked(p.Wake.Generation + 1)) };
    }

    /// <summary>控制命令可能比下一时间边界先到。无法撤销原启动时只允许按原键核对。</summary>
    private Plan? CancelForEdit(PluginTransactionContext ctx, Plan p)
    {
        if (p.Wake is not { Purpose: "Run", Reservation: { } reservation }) return Cancel(ctx, p);
        var cleared = p with { Wake = new(checked(p.Wake.Generation + 1)) };
        if (ctx.CancelReservation(reservation)) return cleared;
        var lost = cleared with { Phase = Phase.Waiting, Reason = "PendingCheck", Revision = checked(p.Revision + 1) };
        _store.Put(ctx.States, Arm(ctx, lost, "Check", ctx.Now.Ticks));
        return null;
    }

    /// <summary>一次只预约一件工作。失败不部分接纳，最多在三个正时间边界重试。</summary>
    private static Plan Arm(PluginTransactionContext ctx, Plan p, string purpose, long due, int retry = 0)
    {
        if (p.Wake.Reservation is not null) throw new InvalidOperationException("不能覆盖有效预约。");
        long generation = checked(p.Wake.Generation + 1);
        long at = Math.Max(ctx.Now.Ticks, due);
        // 跨段追加仍共享同刻上限，不能靠反复提交或立即核对耗尽同一时刻的全部预算。
        if (p.DispatchAt == at && p.DispatchCount >= 8)
        {
            if (at == long.MaxValue) return p with { Wake = new(generation, purpose, at, State: "Blocked") };
            at = checked(at + 1);
        }
        var batch = ctx.TryScheduleBatch(new ScheduleItem("dispatch", TimeSpan.FromTicks(at),
            new { activityId = p.Id, generation, purpose }));
        if (batch.Status == BatchStatus.Accepted)
            return p with { Wake = new(generation, purpose, at, ctx.BindReservation(batch.Work[0]), retry, "Armed") };
        long wait = TimeSpan.TicksPerSecond << retry;
        bool blocked = retry >= 3 || ctx.Now.Ticks > long.MaxValue - wait;
        return p with { Wake = new(generation, purpose, blocked ? at : Math.Max(at, ctx.Now.Ticks + wait),
            null, retry, blocked ? "Blocked" : "NeedsSchedule") };
    }

    /// <summary>后继独立执行，启动键必须在执行根之前持久化，防止拒绝后丢失核对依据。</summary>
    private Plan Ready(PluginTransactionContext ctx, Plan p) =>
        Arm(ctx, p with { Phase = Phase.Ready, Reason = "Ready", Attempt = p.Attempt ?? _store.Issue(ctx.States) },
            "Run", ctx.Now.Ticks);

    /// <summary>只在正时间边界核对起点已到期的旧预约。终点刚到期的工作仍等待下一次派发。</summary>
    private void Coordinate(PluginTransactionContext ctx, TimeSpan duration)
    {
        if (duration <= TimeSpan.Zero) return;
        foreach (var p in _store.All(ctx.States))
        {
            var wake = p.Wake;
            if (wake.State == "NeedsSchedule" && wake.Due <= ctx.Now.Ticks)
                _store.Put(ctx.States, Arm(ctx, p, wake.Purpose, ctx.Now.Ticks, wake.Retries + 1));
            if (wake.State != "Armed" || wake.Due > ctx.BeforeNow.Ticks) continue;
            // 1. 同代次的起点快照才可能是已被消费的工作，不能误伤本边界的新预约。
            var before = _store.AllBefore(ctx.States, p.Id);
            if (before?.Wake != wake) continue;
            var lost = Cancel(ctx, p) with { Phase = Phase.Waiting, Reason = "PendingCheck",
                Revision = checked(p.Revision + 1) };
            // 2. 已提交尝试仅经独立查询核对。核对本身遗失时停止，确保故障恢复有界。
            _store.Put(ctx.States, wake.Purpose == "Run" ? Arm(ctx, lost, "Check", ctx.Now.Ticks) :
                lost with { Reason = "Unconfirmed" });
        }
        Balance(ctx);
    }

    /// <summary>私有工作没有业务参数。先消费匹配的预约，再从当前草稿决定唯一效果。</summary>
    internal void Dispatch(PluginTransactionContext ctx, long id, long generation, string purpose)
    {
        var p = _store.Find(ctx.States, id);
        if (p is null || p.Wake.State != "Armed" || p.Wake.Generation != generation ||
            p.Wake.Purpose != purpose || p.Wake.Due > ctx.Now.Ticks || p.Phase is Phase.Closed or Phase.Paused)
            return;
        p = p with { Wake = new(generation), DispatchAt = ctx.Now.Ticks,
            DispatchCount = p.DispatchAt == ctx.Now.Ticks ? checked(p.DispatchCount + 1) : 1 };
        _store.Put(ctx.States, p);
        switch (purpose)
        {
            case "Run" when p.Phase == Phase.Ready: Start(ctx, p); break;
            case "Check" when p.Reason == "PendingCheck": Check(ctx, p); break;
            case "Reminder" when p.Gate is not null:
                if (Known(ctx.States, p.Gate)) _store.Put(ctx.States, OpenGate(ctx, p));
                else if (!p.Gate.Reminded)
                {
                    // 预接新段时队首可能已变，提醒仍归属于建门的最后一次成功判定。
                    if (p.Last is { } origin) _feedback?.Publish(ctx, id, origin, "Reminder");
                    _store.Put(ctx.States, p with { Gate = p.Gate with { Reminded = true },
                        Revision = checked(p.Revision + 1) });
                }
                break;
        }
    }
}
