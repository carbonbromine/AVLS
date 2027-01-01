// ============================================================================
// 模块分层：Domain / Plugin Layer - Activity（Avls.Life.Activity）
// 文件职责：以同一份业务会话复核控制权限、投入和终止结果。中断不得演变为业务成功或再次启动。
// ============================================================================

using Avls.Framework;

namespace Avls.Life.Activity;

internal sealed partial class Engine
{
    // 分配是当前事实，不能沿用上次查询的“可中断”。等待资源时没有正式模式，
    // 只有所有模式均允许中断才放行。已受理的被动过程绝不经过这个结束入口。
    private ParticipationView? Participation(PluginQueryContext ctx, Plan p)
    {
        bool parked = p.Phase == Phase.Paused && p.Reason == "Paused";
        if (p.Attempt is not { Token: 0, SessionId: { } id } attempt || p.Queue.Length == 0 ||
            !parked && p.Phase is not (Phase.Running or Phase.Waiting) ||
            SessionOf(ctx.States, p) is not { Completed: null } session) return null;
        var spec = _actions[p.Queue[0].Step.ActionKey].Spec;
        var grant = ctx.States.Get(_store.Ledger).Allocations.SingleOrDefault(x => x.Id == p.Id)?.Grant;
        bool engaged = grant is not null && grant.SessionId == id && !attempt.Passive;
        var authority = Authority(ctx, p.Controller, p.Queue[0].Decision, 0);
        bool allowed = !attempt.Passive && spec.InterruptCommand is not null &&
            authority is not null && Match(authority, p.Queue[0]) is not null;
        bool canStop = allowed && !parked &&
            (engaged ? spec.Modes.Any(m => m.Name == grant!.Mode && m.Interruptible) :
                p.Reason == "Resources" && spec.Modes.All(m => m.Interruptible));
        var effort = session.Effort is { Effective: >= 0, Expected: not <= 0 } reading ? reading : null;

        // 暂停后正式分配消失，不能猜测以后会分到哪一种模式。只对所有模式都可中断、
        // 期限受原授权覆盖且有确切剩余投入的会话，允许让位期间保留原业务。
        long? by = allowed && (parked ? grant is null : engaged && canStop) && spec.Modes.All(m => m.Interruptible) &&
            session is { Eligible: true, FinishBy: { } due } && due > ctx.Now.Ticks && due <= authority!.ExpiresAtTicks &&
            effort is { Effective: > 0, Expected: { } required } && required > effort.Effective ? due : null;
        if (parked && by is null) return null;
        return new(attempt.Passive, engaged, canStop, effort)
            { FinishBy = by, SessionVersion = by.HasValue ? session.Version : null };
    }

    // 业务提供者不回调 signal，由当前控制帧直接收尾。要求新终态、同一键和原计划都
    // 一致。缺证、子帧回调改写计划或业务拒绝均须回滚整根，不能留下半次释放。
    private Plan? Interrupt(PluginTransactionContext ctx, Plan p)
    {
        var action = _actions[p.Queue[0].Step.ActionKey];
        var before = SessionOf(ctx.States, p)!;
        _store.Put(ctx.States, p with { Attempt = p.Attempt! with { Token = before.OperationKey } });
        var result = ctx.Invoke(new($"{action.Provider}.{action.Spec.InterruptCommand}", action.Spec.Version),
            new StopSession(before.Id, before.OperationKey));
        if (!result.HasResult || !result.Result.GetBoolean() ||
            _store.Find(ctx.States, p.Id) is not { } current || current.Revision != p.Revision ||
            current.Attempt?.Key != before.OperationKey || current.Attempt.Token != before.OperationKey ||
            current.Attempt.SessionId != before.Id ||
            SessionOf(ctx.States, current) is not { Eligible: false, Completed: false } after ||
            after.Version <= before.Version)
        {
            // 业务拒绝、缺证或业务回执冲突必须连同父帧表态一并撤销。不能只返回否定回执
            // 后发布半份草稿，也不能让这次未获确认的取舍破坏整个角色后续的时间推进。
            ctx.Reject("UnconfirmedStop", "中断未获原业务会话的唯一终止证据。");
            return null;
        }
        return Close(ctx, Record(ctx, current, "Interrupted",
            p.Phase == Phase.Paused ? "Relinquished" : "Voluntary", before.Id), "Interrupted");
    }
}
