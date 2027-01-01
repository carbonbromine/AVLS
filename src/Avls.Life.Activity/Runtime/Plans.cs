// ============================================================================
// 模块分层：Domain / Plugin Layer - Activity（Avls.Life.Activity）
// 文件职责：验证有限段和可替换范围，分离活动进展版本、请求序号和预约代次。
// ============================================================================

using System.Text.Json;
using Avls.Framework;

namespace Avls.Life.Activity;

internal sealed partial class Engine
{
    /// <summary>提交只接纳安排。所有可预见的拒绝都在撤旧工作或写入新记录之前完成。</summary>
    internal Receipt Submit(PluginTransactionContext ctx, SubmitRequest request, long? minimumVersion = null)
    {
        long no = request.RequestNo;
        if (Replay(ctx, no, request, out var digest, minimumVersion) is { } replay) return replay;
        if (minimumVersion.HasValue && (minimumVersion <= 0 || request.Stop.Kind != StopKind.WaitFact))
            return Denied("InvalidStop", no);
        // 1. 只允许创建空身份，或修改本控制者且版本仍匹配的活动。
        bool create = request.Change == Change.Create;
        var old = request.ActivityId is long id ? _store.Find(ctx.States, id) : null;
        if (create && (request.ActivityId is not null || request.ExpectedRevision != 0))
            return Denied("InvalidRequest", no);
        if (!create)
        {
            if (old is null || old.Controller != ctx.Caller) return Denied("Hidden", no);
            if (old.Revision != request.ExpectedRevision) return Denied("Stale", no);
            if (old.Phase == Phase.Closed || old.Attempt is { Token: not 0 } ||
                old.Reason is "PendingCheck" or "Unconfirmed") return Denied("Stage", no);
            if (request.Change == Change.Append && (old.Phase != Phase.Waiting ||
                old.Reason is not ("NeedDM" or "WaitFact") || old.Queue.Length != 0))
                return Denied("Stage", no);
            if (old.Reason == "NeedDecision" && request.DecisionRef == old.LastDecision)
                return Denied("NewDecision", no);
        }

        // 2. 进行中的会话占用队首，旧前缀仅保留获准标量。新段不继承旧授权。
        int? free = create ? _store.Free(ctx.States) : null;
        if (free < 0) return Denied("Capacity", no);
        var prefix = old?.Done ?? [];
        bool keepSession = old?.Attempt?.SessionId is not null;
        Planned[] retained = keepSession ? [old!.Queue[0]] : [];
        if (ValidateSegment(ctx, request, prefix, retained, out var queue) is { } error)
            return Denied(error, no);

        // 3. 初次排不进时不落账。替换先作废旧代次，若队列满则保留明确补排义务。
        var book = ctx.States.Get(_store.Ledger);
        var plan = old ?? new Plan(checked(book.LastId + 1), ctx.Caller, 0, Phase.Ready, "", [], request.Stop, [], new());
        // 追加只更新未来段末条件，当前门槛仍持有建立时的版本与原提醒。
        plan = plan with { Revision = checked(plan.Revision + 1), Queue = queue, Stop = request.Stop,
            StopMinimumVersion = minimumVersion ?? 1 };
        bool keepGate = request.Change == Change.Append && plan.Gate is not null;
        if (!keepSession && !keepGate)
        {
            if (CancelForEdit(ctx, old ?? plan) is not { } cleared) return Denied("PendingCheck", no);
            plan = plan with { Wake = cleared.Wake, Gate = null, Attempt = null,
                Reason = plan.Phase == Phase.Paused ? "Paused" : "Ready" };
            if (plan.Phase != Phase.Paused)
            {
                plan = Arm(ctx, plan with { Phase = Phase.Ready }, "Run", ctx.Now.Ticks);
                if (create && plan.Wake.State != "Armed") return Denied("Busy", no);
                plan = plan with { Attempt = _store.Issue(ctx.States) };
            }
        }
        if (create) ctx.States.Set(_store.Ledger, ctx.States.Get(_store.Ledger) with { LastId = plan.Id });
        return Accept(ctx, plan, no, digest, free);
    }

    /// <summary>按输入顺序建立可引用字段表，绝不把未来步骤当作已证实的结果。</summary>
    private string? ValidateSegment(PluginTransactionContext ctx, SubmitRequest request, Completed[] prefix,
        Planned[] retained, out Planned[] queue)
    {
        queue = [];
        if (request.Steps.Length is < 1 or > 8 || prefix.Length + retained.Length + request.Steps.Length > 24)
            return "Capacity";
        if (!Arguments.Name(request.DecisionRef) ||
            Authority(ctx, ctx.Caller, request.DecisionRef, request.Steps.Length) is not { } decision)
            return "DecisionDenied";
        var paths = prefix.ToDictionary(x => x.StepId, x => x.Values.Select(o => o.Path).ToArray());
        List<Planned> items = [.. retained];
        foreach (var current in retained)
            paths.Add(current.Step.StepId, _actions[current.Step.ActionKey].Spec.Outputs!);
        foreach (var step in request.Steps)
        {
            if (!Arguments.Name(step.StepId) || paths.ContainsKey(step.StepId) ||
                !_actions.TryGetValue(step.ActionKey, out var action) || step.Version != action.Spec.Version ||
                action.Spec.Controllers is { } allowed && !allowed.Contains(ctx.Caller)) return "InvalidAction";
            if (!Available(ctx, action.Spec)) return "NotAvailable";
            if (step.Bindings.Length > 2 || step.Bindings.Select(b => b.Field).Distinct().Count() != step.Bindings.Length ||
                step.Bindings.Any(b => !paths.TryGetValue(b.StepId, out var outputs) || !outputs.Contains(b.Path)))
                return "InvalidBinding";
            if (Arguments.Parse(step.ArgsJson) is not { } args || !Arguments.Static(args, action.Spec, out var target))
                return "InvalidInput";
            var item = new Planned(step, decision.Id, target);
            if (Match(decision, item) is not { } choice) return "DecisionDenied";
            if (Arguments.Compose(action, item, prefix, choice, 1, true) is null) return "InvalidInput";
            paths.Add(step.StepId, action.Spec.Outputs!);
            items.Add(item);
        }
        var stop = request.Stop;
        if (stop.Kind == StopKind.WaitFact)
        {
            if (stop.Source is null || !_facts.TryGetValue(stop.Source, out var names) ||
                !names.Contains(stop.Fact) || stop.Subject is not { } subject || stop.RemindAtTicks < ctx.Now.Ticks)
                return "InvalidStop";
            if (Reference(subject) is { } reference)
            {
                if (!paths.TryGetValue(reference.Step, out var outputs) || !outputs.Contains(reference.Path))
                    return "InvalidBinding";
            }
            else if (!Arguments.Name(subject)) return "InvalidStop";
        }
        else if (stop.Source is not null || stop.Subject is not null || stop.Fact is not null || stop.RemindAtTicks is not null)
            return "InvalidStop";

        // 已转义队列和停止条件共限 24 KiB，另留前缀、会话输出、预约和计数器空间。
        queue = [.. items];
        return JsonSerializer.SerializeToUtf8Bytes(new { queue, stop }, Arguments.Json).Length > 24 * 1024
            ? "Capacity" : null;
    }

    private static (string Step, string Path)? Reference(string subject)
    {
        int dot = subject.IndexOf('.');
        return subject.StartsWith('$') && dot > 1 ? (subject[1..dot], subject[(dot + 1)..]) : null;
    }

    /// <summary>显式控制只影响未来投入。受理后的被动过程和结果核对不能通过暂停改写。</summary>
    internal Receipt ControlPlan(PluginTransactionContext ctx, ControlRequest request)
    {
        long no = request.RequestNo;
        if (Replay(ctx, no, request, out var digest) is { } replay) return replay;
        var p = _store.Find(ctx.States, request.ActivityId);
        if (p is null || p.Controller != ctx.Caller) return Denied("Hidden", no);
        if (p.Revision != request.ExpectedRevision) return Denied("Stale", no);
        if (p.Phase == Phase.Closed || p.Attempt is { Token: not 0 }) return Denied("Stage", no);
        // 1. 对等待选择、被动单据和待核对事项只允许撤回，防止恢复时变相重发。
        switch (request.Operation)
        {
            case Control.Interrupt:
            case Control.ReleasePaused:
                var participation = Participation(ctx, p);
                if (request.Operation == Control.Interrupt ? participation is not { CanInterrupt: true } :
                    p.Phase != Phase.Paused || participation?.FinishBy is null) return Denied("Stage", no);
                if (Interrupt(ctx, p) is not { } stopped) return Denied("UnconfirmedStop", no);
                p = stopped;
                break;
            case Control.Withdraw:
                p = Close(ctx, p, "Withdrawn");
                break;
            case Control.Pause when p.Phase is Phase.Ready or Phase.Running ||
                p.Phase == Phase.Waiting && p.Reason == "Resources":
                if (CancelForEdit(ctx, p) is not { } cleared) return Denied("PendingCheck", no);
                p = cleared with { Phase = Phase.Paused, Reason = "Paused" };
                break;
            case Control.Resume when p.Phase == Phase.Paused:
                if (p.Attempt?.SessionId is not null)
                    p = p with { Phase = Phase.Waiting, Reason = "Resources" };
                else p = Ready(ctx, p);
                break;
            default: return Denied("Stage", no);
        }
        // 2. 先写控制结果再重算，从当前草稿决定谁可恢复，绝不直接重调原启动命令。
        p = p with { Revision = checked(p.Revision + 1) };
        var receipt = Accept(ctx, p, no, digest);
        Balance(ctx);
        return receipt;
    }

    private static Plan Close(PluginTransactionContext ctx, Plan p, string reason) =>
        Cancel(ctx, p) with { Queue = [], Attempt = null, Gate = null, Phase = Phase.Closed, Reason = reason,
            LastKey = p.Attempt?.Key ?? p.LastKey, LastStep = p.Queue.FirstOrDefault()?.Step.StepId ?? p.LastStep };
}
