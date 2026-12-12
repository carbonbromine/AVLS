// ============================================================================
// 模块分层：Domain / Plugin - 工作（Avls.Life.Work）
// 文件职责：依据区间起点积分并记录同刻计划事件，校验工具动态可用性。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.Life.Work;

/// <summary>工作进度与截止状态，全部时间使用绝对逻辑刻度。</summary>
/// <param name="Progress">已经完成的工作量。</param>
/// <param name="IsPaused">当前是否已暂停。</param>
/// <param name="DeadlineTicks">工作截止时刻。</param>
/// <param name="IsOverdue">截至期限是否未完成。</param>
/// <param name="NovelsWritten">已接受的写作次数。</param>
/// <param name="Checkpoints">已执行的计划检查点。</param>
public sealed record WorkReport(double Progress, bool IsPaused, long DeadlineTicks, bool IsOverdue, int NovelsWritten, List<long> Checkpoints);

/// <summary>工作进度只依据区间起点状态积分，暂停不会倒算过去的工作。</summary>
/// <param name="roguePrediction">负例专用，尝试预测另一个所有者的私有动作。</param>
[Plugin("work")]
public sealed partial class WorkPlugin(bool roguePrediction = false) : IAvlsPlugin
{
    private static readonly StateRef<WorkReport> Current = StateRef.Define("current",
        new WorkReport(0, false, new TimeSpan(9, 7, 0).Ticks, false, 0, []));

    /// <summary>向注意力开放暂停操作，计划事件与模型操作使用独立的模式授权。</summary>
    /// <param name="builder">本插件声明。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Require("attention");
        builder.Require("health");
        builder.Grant("pause", "attention", Access.Invoke);
        builder.Grant("checkpoint", "events", Access.Schedule);
        builder.Grant("deadline", "events", Access.Schedule);
        builder.Grant("probe", "probe", Access.Execute);
        builder.Grant("write_novel", "llm", Access.Execute);
        builder.Grant("get_status", "llm", Access.Query);
        builder.Grant("get_status", "audit", Access.Query);
        builder.Evolve((ctx, interval) =>
        {
            var before = ctx.States.GetBefore(Current);
            if (!before.IsPaused)
                ctx.States.Set(Current, before with { Progress = before.Progress + interval.TotalMinutes });
        });
        if (roguePrediction)
        {
            builder.Predict((ctx, horizon) =>
            {
                var at = ctx.Now + TimeSpan.FromMinutes(1);
                return at <= horizon ? [new Prediction(at, "health.serious")] : [];
            });
        }
    }

    [Transaction("pause", Description = "暂停连续工作，保留历史进度。")]
    [Export]
    private void Pause(PluginTransactionContext ctx) =>
        ctx.States.Set(Current, ctx.States.Get(Current) with { IsPaused = true });

    [Transaction("checkpoint", Modes = Access.Schedule, Description = "登记计划事件实际发生的时刻。")]
    [Export]
    private void Checkpoint(PluginTransactionContext ctx)
    {
        var work = ctx.States.Get(Current);
        work.Checkpoints.Add(ctx.Now.Ticks);
        ctx.States.Set(Current, work);
    }

    [Transaction("deadline", Modes = Access.Schedule, Description = "在截止时刻检查工作目标。")]
    [Export]
    private void Deadline(PluginTransactionContext ctx)
    {
        var work = ctx.States.Get(Current);
        if (work.Progress < 20) ctx.States.Set(Current, work with { IsOverdue = true });
    }

    private bool Working(PluginReadContext ctx) => !ctx.States.Get(Current).IsPaused;

    [Transaction("write_novel", Modes = Access.Execute, Description = "工作进行中可提交章节。", Consumable = true)]
    [Export, AvailableWhen(nameof(Working))]
    private void WriteNovel(PluginTransactionContext ctx)
    {
        var work = ctx.States.Get(Current);
        if (work.IsPaused) ctx.Reject("PAUSED", "当前无法写作。");
        ctx.States.Set(Current, work with { NovelsWritten = checked(work.NovelsWritten + 1) });
    }

    [Query("get_status", Description = "查看工作进度与截止状态。")]
    [Export]
    private WorkReport GetStatus(PluginQueryContext ctx) => ctx.States.Get(Current);

    [Transaction("probe", Modes = Access.Execute, Description = "负例专用，尝试越权并验证回滚。", Consumable = true)]
    [Export]
    private void Probe(PluginTransactionContext ctx, [Description("待验证的访问模式")] string mode)
    {
        // 即使已修改自己的草稿，越权动作失败后也必须回滚。
        ctx.States.Set(Current, ctx.States.Get(Current) with { Progress = 999 });
        try
        {
            switch (mode)
            {
                case "invoke": ctx.Invoke("health.serious"); break;
                case "schedule": ctx.Schedule("health.expire_medicine", ctx.Now); break;
                case "attention": ctx.Invoke("attention.apply_capacity_effect", new { delta = -50d }); break;
                default: ctx.Reject("INVALID_PROBE", "未知测试分支。"); break;
            }
        }
        catch (UnauthorizedAccessException)
        {
            // 故意吞下越权异常，验证私有访问违规仍然使整个根无法提交。
        }
    }
}
