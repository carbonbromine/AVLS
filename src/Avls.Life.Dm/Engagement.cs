// ============================================================================
// 模块分层：Domain / Dm（Avls.Life.Dm）
// 文件职责：核准正在进行的同一会话。复核只允许维持、暂时让位或经 Activity 结束，不开启第二项行动。
// ============================================================================

using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind;

namespace Avls.Life.Dm;

/// <summary>受信驱动得到的在办观察。预测后情况改变时，驱动须回到原有的交接流程。</summary>
/// <param name="Review">当前实际在办状态。</param>
/// <param name="Moment">本次真正写入的注意记录，没有写入则为空。</param>
public sealed record ActionObservation(Review Review, WatchMoment? Moment);

public sealed partial class DmPlugin
{
    private sealed record PulseInput(ActionPulse Pulse);
    private sealed record ResponseInput(long Turn, ActionPulse Pulse, string Choice);

    // 在同一只读根或事务草稿上交叉核对控制者、原步骤、尝试和提供方参与状态。
    private ActionPulse? Pulse(PluginQueryContext ctx, Pending pending, Assessment check)
    {
        if (check.Release || pending.Key <= 0 || check.State.Next != "Wait" ||
            check.Report.Stage is not ("Running" or "Accepted") || check.State.CurrentKey != pending.Key ||
            check.State.Last?.OperationKey != pending.Key) return null;
        var status = ctx.ActivityStatus(pending.Id);
        if (status.Revision != check.State.Revision || status.OperationKey != pending.Key ||
            status.Participation is not { } p || p.Passive != (check.Report.Stage == "Accepted")) return null;
        bool available = (ctx.States.Get(_shelf).Length == 0 || ctx.Query(new("lc.mind.room")).Result.GetBoolean()) &&
            !_routes[(pending.Ground.Source, pending.Ground.Topic, pending.Ground.Option.Key)].QuotedText;
        return new(pending.Key, p.Passive, p.Engaged, p.CanInterrupt, p.Effort?.Effective, p.Effort?.Expected)
            { FinishBy = available ? p.FinishBy : null, SessionVersion = available ? p.SessionVersion : null };
    }

    private Awakening? During(PluginQueryContext ctx, Pending pending, Assessment check) =>
        Pulse(ctx, pending, check) is { } pulse
            ? ctx.Query(new("lc.mind.watch"), new PulseInput(pulse)).Result.ReadAs<Awakening>() : null;

    [Transaction("observe_action", Modes = Access.Execute, Description = "仅在原行动确实到达感知边界时检查进度"), Export]
    private ActionObservation ObserveAction(PluginTransactionContext ctx) => SenseAction(ctx);

    private ActionObservation SenseAction(PluginTransactionContext ctx)
    {
        var report = ctx.States.Get(_review);
        if (CheckPause(ctx) is not { Kind: not "Held" } &&
            ctx.States.Get(_held).Pending is { } pending && report.Stage is "Running" or "Accepted")
        {
            var check = Assess(ctx, pending, report);
            if (check.Report == report && Pulse(ctx, pending, check) is { } pulse)
            {
                var input = new PulseInput(pulse);
                var next = ctx.Query(new("lc.mind.watch"), input).Result.ReadAs<Awakening>();
                if (next.At == ctx.Now.Ticks && next.Cause != "Reconsider")
                    return new(report, ctx.Invoke(new("lc.mind.attend"), input).Result.ReadAs<WatchMoment>());
            }
        }
        return new(report, null);
    }

    private void RespondToAction(PluginTransactionContext ctx, Pending pending, long turn, string input, Accepted[] log)
    {
        var current = ctx.States.Get(_review);
        var check = Assess(ctx, pending, current);
        if (input is not (ActionChoice.Continue or ActionChoice.Interrupt or ActionChoice.Pause) ||
            check.Report != current || Pulse(ctx, pending, check) is not { CanInterrupt: true } pulse ||
            !ctx.Invoke(new("lc.mind.respond"), new ResponseInput(turn, pulse, input)).Result.GetBoolean())
        {
            ctx.Reject("Busy", "在办行动只接受原复核窗口的有效表态。");
            return;
        }
        ctx.States.Set(_log, [.. log.TakeLast(15), new(turn, input, null)]);
        if (input == ActionChoice.Pause)
        {
            Pause(ctx, pending, turn, pulse, check.State);
            return;
        }
        if (input == ActionChoice.Continue)
        {
            // 不重复申请授权，不变更 Activity 的版本、投入或尝试键。下一次查询按原交接恢复运行状态。
            ctx.States.Set(_review, current with { Stage = "Continued" });
            return;
        }
        var receipt = ctx.ControlActivity(new(Next(ctx), pending.Id, check.State.Revision, Control.Interrupt));
        if (!receipt.Accepted)
        {
            ctx.Reject("Stale", "中断未获确认，保留原安排。");
            return;
        }
        Settle(ctx);
        if (ctx.States.Get(_held).Pending is not null || ctx.States.Get(_review).Stage != "Stopped")
            throw new InvalidOperationException("没有取得原会话的主动终止结果。");
    }
}
