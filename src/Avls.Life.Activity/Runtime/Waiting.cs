// ============================================================================
// 模块分层：Domain / Plugin Layer - Activity（Avls.Life.Activity）
// 文件职责：按证据关闭会话或打开事实门槛，提醒和信号均不能单独证明业务完成。
// ============================================================================

using System.Text.Json.Nodes;
using Avls.Framework;

namespace Avls.Life.Activity;

internal sealed partial class Engine
{
    private Session? SessionOf(ReadStates states, Plan p)
    {
        if (p.Attempt is not { SessionId: { } id } attempt) return null;
        Session? found = null;
        // 同一提供者内的会话号必须唯一。不能按数组顺序在相互矛盾的终态中挑一个结算。
        foreach (var session in EvidenceOf(states, _actions[p.Queue[0].Step.ActionKey].Provider).Sessions)
        {
            if (session.Id != id) continue;
            if (found is not null || session.OperationKey != attempt.Key || session.Version <= 0) return null;
            found = session;
        }
        return found;
    }

    private static bool Known(ReadStates states, Gate gate) =>
        EvidenceOf(states, gate.Source).Facts.Any(f => f.Name == gate.Fact &&
            f.Subject == gate.Subject && f.Version >= gate.MinimumVersion);

    /// <summary>早到证据和后续信号共用一次终结，清理会话前保留原键及其业务引用。</summary>
    private Plan EndSession(PluginTransactionContext ctx, Plan p, bool success, bool checking = false) => success
        ? Finish(ctx, Record(ctx, p, "Completed", "Completed", p.Attempt!.SessionId, checking), p.Attempt.Values ?? [])
        : Failed(ctx, p, "SessionFailed", "SessionFailed");

    /// <summary>完成才保存前缀，段末等待建立时重读现有事实，避免信号早到导致永久睡眠。</summary>
    private Plan Finish(PluginTransactionContext ctx, Plan p, Output[] values)
    {
        // 1. 只消费业务已经确认的队首，后继在本根提交后才可运行。
        var current = p.Queue[0];
        p = p with { Done = [.. p.Done, new(current.Step.StepId, values)], Queue = p.Queue[1..],
            LastStep = current.Step.StepId, LastDecision = current.Decision, LastKey = p.Attempt!.Key,
            Attempt = null, Revision = checked(p.Revision + 1) };
        if (p.Queue.Length != 0) return Ready(ctx, p);
        var stop = p.Stop;
        if (stop.Kind == StopKind.Complete) return Close(ctx, p, "Completed");
        p = p with { Phase = Phase.Waiting, Reason = stop.Kind.ToString() };
        if (stop.Kind != StopKind.WaitFact) return p;

        // 2. 只有声明过的字符串结果才可作为事实对象，不把未知编号解释为匹配所有对象。
        string? subject = stop.Subject;
        if (Reference(stop.Subject!) is { } reference)
        {
            var value = p.Done.First(s => s.StepId == reference.Step).Values.First(v => v.Path == reference.Path);
            subject = Arguments.Text(JsonNode.Parse(value.Json));
        }
        if (!Arguments.Name(subject)) return p with { Reason = "NeedDecision", ResultCode = "InvalidSubject" };
        var gate = new Gate(stop.Source!, stop.Fact!, subject!, p.StopMinimumVersion);
        if (Known(ctx.States, gate)) return p with { Reason = "NeedDM" };
        p = p with { Gate = gate };
        return stop.RemindAtTicks is long due ? Arm(ctx, p, "Reminder", due) : p;
    }

    /// <summary>满足事实仅打开原门槛；没有已获准的追加段时仍等待编排者。</summary>
    private Plan OpenGate(PluginTransactionContext ctx, Plan p)
    {
        var opened = Cancel(ctx, p) with { Gate = null, Revision = checked(p.Revision + 1) };
        return opened.Queue.Length == 0 ? opened with { Reason = "NeedDM" } : Ready(ctx, opened);
    }

    /// <summary>只相信直接发布者的同版本快照。重复、迟到和重入中的提示都不推进旧意图。</summary>
    internal void Signal(PluginTransactionContext ctx, string fact, string subject, long version)
    {
        if (version <= 0) return;
        var evidence = EvidenceOf(ctx.States, ctx.Caller);
        bool changed = false;
        foreach (var p in _store.All(ctx.States))
        {
            // 1. 普通事实只匹配角色可读来源。业务审批无法替代角色已读。
            if (p.Gate is { } gate && gate.Source == ctx.Caller && gate.Fact == fact && gate.Subject == subject &&
                version >= gate.MinimumVersion && evidence.Facts.Contains(new(fact, subject, version)))
            {
                _store.Put(ctx.States, OpenGate(ctx, p));
                continue;
            }
            // 2. 业务已受理时带原键核对，撤回已清除关联，迟到结果只留在业务账。
            if (fact != "session" || p.Attempt is not { SessionId: { } id } a || id != subject ||
                _actions[p.Queue[0].Step.ActionKey].Provider != ctx.Caller ||
                SessionOf(ctx.States, p) is not { } session || session.Version != version) continue;
            if (session.Completed is bool success)
            {
                var next = EndSession(ctx, p, success);
                if (p.Phase == Phase.Paused && next.Phase == Phase.Ready)
                    next = Cancel(ctx, next) with { Phase = Phase.Paused, Reason = "Paused" };
                _store.Put(ctx.States, next);
            }
            changed = true;
        }
        if (changed) Balance(ctx);
    }
}
