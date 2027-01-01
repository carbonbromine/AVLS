// ============================================================================
// 模块分层：Domain / Dm（Avls.Life.Dm）
// 文件职责：在同一个只读根上合并认知预测与在办交接，挡住不允许并行或自动重发的工作。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind;

namespace Avls.Life.Dm;

/// <summary>交给受信驱动的操作种类，均不携带执行权限。</summary>
public enum DriveMode
{
    /// <summary>等待 Mind 给出的时刻，届时仍需重新开窗。</summary>
    Mind,
    /// <summary>已有在办行动，等待程序继续推进。</summary>
    Activity,
    /// <summary>需要一次独立的提交核对，不能据此调用模型。</summary>
    Reconcile,
    /// <summary>结果不确定或失去视野，停止自主推进，保留原键。</summary>
    ReviewRequired,
    /// <summary>在原在办关系内感知，尚未要求角色给出选择。</summary>
    Observe,
    /// <summary>在真实有效的复核窗口只等待本人决定继续、搁置或主动中断。</summary>
    Reconsider
}

/// <summary>单角色本次驱动选择，仅包含原因、可能的时刻与已经提交的最近判定。</summary>
/// <param name="Mode">本次可以做的事。</param>
/// <param name="Cause">预测动因或等待原因，仅供受信应用诊断。</param>
/// <param name="At">绝对逻辑刻度，空表示没有已知时间或需要外部处理。</param>
/// <param name="Latest">最近一次已提交的判定，未经核对的预测不会覆盖它。</param>
public sealed record Direction(DriveMode Mode, string Cause, long? At, Review Latest);

public sealed partial class DmPlugin
{
    [Query("next", Description = "只读判断先核对、等待在办行动还是允许角色思考"), Export]
    private Direction NextDirection(PluginQueryContext ctx)
    {
        var pause = CheckPause(ctx);
        if (pause is null) return Foreground(ctx);
        var latest = ctx.States.Get(_review);
        if (pause.Kind == "Unknown") return new(DriveMode.ReviewRequired, "UnconfirmedPause", null, latest);
        if (pause.Kind != "Held") return new(DriveMode.Reconcile, pause.Kind, ctx.Now.Ticks, latest);
        var next = Foreground(ctx);
        // 多项未完事务共享一个世界时钟。即使本人已忘记它们，也不能越过最早的失效边界。
        if (next.Mode == DriveMode.ReviewRequired || next.At <= pause.Item.LatestStart) return next;
        return new(DriveMode.Activity, "PauseLimit", pause.Item.LatestStart + 1, latest);
    }

    private Direction Foreground(PluginQueryContext ctx)
    {
        var latest = ctx.States.Get(_review);
        if (ctx.States.Get(_held).Pending is { } pending)
        {
            // 1. 阶段或原键发生变化才请求一根核对。已失败的撤回不能靠反复查询触发重试。
            var check = Assess(ctx, pending, latest);
            if (latest.Stage == "OperatorReview" && check.State.Next != "Closed")
                return new(DriveMode.ReviewRequired, latest.Stage, null, latest);
            if (check.Release || latest != check.Report)
                return new(DriveMode.Reconcile, "Handoff", ctx.Now.Ticks, latest);
            if (latest.Stage is "Unconfirmed" or "OperatorReview")
                return new(DriveMode.ReviewRequired, latest.Stage, null, latest);
            if (During(ctx, pending, check) is { At: { } at } attention &&
                (check.Deadline is null || at < check.Deadline))
                return new(attention.Cause == "Reconsider" ? DriveMode.Reconsider : DriveMode.Observe,
                    attention.Cause, at, latest);
            return new(DriveMode.Activity, latest.Stage, check.Deadline, latest);
        }

        // 2. 不允许迟到的解释占住新窗口。有效原句仍在原窗口内续交，不能再次向角色征求决定。
        var draft = ctx.States.Get(_draft);
        if (draft.Turn != 0)
            return Peek(ctx).Turn == draft.Turn
                ? new(DriveMode.Mind, "Interpretation", ctx.Now.Ticks, latest)
                : new(DriveMode.Reconcile, "ExpiredDraft", ctx.Now.Ticks, latest);
        var wake = ctx.Query(new("lc.mind.wake")).Result.ReadAs<Awakening>();
        return new(DriveMode.Mind, wake.Cause, wake.At, latest);
    }
}
