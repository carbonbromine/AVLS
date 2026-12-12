// ============================================================================
// 模块分层：Domain / Plugin - 数据核对（Avls.Activities）
// 文件职责：按真实工作单元录入数据，在后续核对时揭示差错，累计连续行数，完成当日批次后结薪。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.LifeModel;

namespace Avls.Activities;

/// <summary>每天一批的数据任务。</summary>
/// <param name="Actor">执行人。</param>
/// <param name="Skill">技能分。</param>
/// <param name="Difficulty">任务难度分。</param>
/// <param name="Rows">每批应核对的行数。</param>
/// <param name="Wage">每批完成的分币报酬。</param>
public sealed record Assignment(string Actor, int Skill, int Difficulty, int Rows, int Wage);

/// <summary>工作审计记录，尚未核对的错误不属于角色知识。</summary>
/// <param name="Entered">历次录入总行数，也是下一次独立抽样序号的基础。</param>
/// <param name="Checked">实际核对并纠正的总行数。</param>
/// <param name="Errors">录入时产生的错误总数。</param>
/// <param name="Detected">已被核对发现的错误总数。</param>
/// <param name="Pending">待核对的录入凭据，零为没有。</param>
/// <param name="Wrong">当前待核对行是否有误。</param>
/// <param name="Streak">最近十分钟内连续核对出错的行数。</param>
/// <param name="LastErrorAt">上一次检出的逻辑刻度。</param>
/// <param name="LastCheck">上一次核对的证据。</param>
/// <param name="CompletedDay">最近交付的逻辑日号，负一为尚未交付。</param>
public sealed record Job(int Entered = 0, int Checked = 0, int Errors = 0, int Detected = 0, long Pending = 0,
    bool Wrong = false, int Streak = 0, long LastErrorAt = 0, long LastCheck = 0, int CompletedDay = -1);

/// <summary>只依赖工作地点、能力和结薪接口，不能读取具体疾病、记忆或角色判断。</summary>
/// <remarks>录入四分钟，核对两分钟。中断不会提前核对、丢弃或重新抽取已经录入的行。</remarks>
/// <param name="jobs">人物和岗位任务。</param>
/// <param name="seed">分域抽样种子。</param>
[Plugin("work")]
public sealed partial class WorkPlugin(IEnumerable<Assignment> jobs, int seed) : IAvlsPlugin
{
    private readonly Dictionary<string, (Assignment Task, StateRef<Job> State)> _jobs =
        jobs.ToDictionary(x => x.Actor, x => (x, StateRef.Define(x.Actor, new Job())));

    /// <summary>限制只有核心能开始及结算单元，并验证两个阶段的数量守恒。</summary>
    /// <param name="builder">当前装配器。</param>
    public void Configure(PluginBuilder builder)
    {
        foreach (var (_, state) in _jobs.Values) builder.RegisterState(state);
        builder.Grant("offer", "life", Access.Query);
        builder.Grant("finish", "life", Access.Invoke);
        builder.Grant("inspect", "audit", Access.Query);
        builder.RequireQuery<ActorRef, string>("world.place");
        builder.RequireQuery<ActorRef, Capacity>("life.focus");
        builder.RequireCommand<Evidence, long>("trace.add");
        builder.Require("bank");
        builder.Constraint(ctx =>
        {
            foreach (var (_, state) in _jobs.Values)
            {
                var j = ctx.States.Get(state);
                if (j.Entered - j.Checked != (j.Pending == 0 ? 0 : 1) ||
                    j.Errors - j.Detected != (j.Wrong ? 1 : 0) || (j.Wrong && j.Pending == 0))
                    throw new InvalidOperationException("未核对行数或未检出错误数不守恒。");
            }
        });
    }

    [Query("offer", Description = "只有在办公室且仍有任务时可以开始下一个单元。"), Export]
    private Offer[] Offer(PluginQueryContext ctx, [Description("劳动者")] string actor)
    {
        var (task, state) = _jobs[actor];
        var j = ctx.States.Get(state);
        if (!OfficeHours.CanWork(ctx.Now) || j.CompletedDay == ctx.Now.Days ||
            ctx.Query<string>("world.place", new ActorRef(actor)) != "office") return [];
        string progress = $"第 {j.Checked % task.Rows + 1}/{task.Rows} 行";
        return [j.Pending == 0 ? new(new("work"), $"录入{progress}", 4, "work", Mode: ActivityMode.Focused)
            : new(new("work"), $"核对{progress}", 2, "work", Mode: ActivityMode.Focused)];
    }

    [Query("inspect", Description = "核对尚未被本人发现的差错和累计产出。"), Export]
    private Job Inspect(PluginQueryContext ctx, [Description("劳动者")] string actor) => ctx.States.Get(_jobs[actor].State);

    [Transaction("finish", Description = "结束已经投入时间的录入或核对单元。"), Export]
    private Outcome Finish(PluginTransactionContext ctx, [Description("劳动者")] string actor,
        [Description("本次动作")] Act act, [Description("开始凭据")] long start)
    {
        if (act != new Act("work") || ctx.Query<string>("world.place", new ActorRef(actor)) != "office")
            return new(start, [new("unavailable", 60)]);
        var (task, state) = _jobs[actor];
        var job = ctx.States.Get(state);
        var (next, result) = job.Pending == 0 ? Enter(ctx, task, job, start) : Check(ctx, task, job, start);
        ctx.States.Set(state, next);
        return result;
    }

    private (Job, Outcome) Enter(PluginTransactionContext ctx, Assignment task, Job job, long start)
    {
        // 错误风险由工作领域定义。身体与分心只通过共用能力影响本次样本，不会直接制造错行。
        string actor = task.Actor;
        var c = ctx.Query<Capacity>("life.focus", new ActorRef(actor));
        int risk = Math.Clamp(100 + (task.Difficulty - task.Skill) * 12
            + (100 - c.Focus) * 42 + (100 - c.Stability) * 32, 60, 9500);
        int row = checked(job.Entered + 1);
        int roll = Sampling.Draw(seed, $"entry/{actor}", row);
        bool wrong = roll < risk;
        long id = ctx.Invoke<long>("trace.add", new Evidence(actor, wrong ? "error" : "entry",
            $"累计第 {row} 行，专注 {c.Focus}，稳定 {c.Stability}，风险 {risk}/10000，样本 {roll}，待核对",
            [start, c.Cause, c.Distraction]));
        return (job with { Entered = row, Errors = job.Errors + (wrong ? 1 : 0), Wrong = wrong, Pending = id },
            new(id, [], true));
    }

    private static (Job, Outcome) Check(PluginTransactionContext ctx, Assignment task, Job job, long start)
    {
        // 1. 核对只检查真实的上一行。中间有正确行或间隔过长就从一次开始重新累计。
        bool close = ctx.Now.Ticks - job.LastErrorAt <= 10 * TimeSpan.TicksPerMinute;
        int streak = !job.Wrong ? 0 : close ? job.Streak + 1 : 1;
        string actor = task.Actor;
        long check = ctx.Invoke<long>("trace.add", new Evidence(actor, job.Wrong ? "detected" : "checked",
            job.Wrong ? $"发现并修正第 {job.Entered} 行，连续 {streak} 行" : $"第 {job.Entered} 行一致",
            [start, job.Pending, streak > 1 ? job.LastCheck : 0]));
        var next = job with
        {
            Checked = job.Checked + 1, Pending = 0, Wrong = false, LastCheck = check, Streak = streak,
            Detected = job.Detected + (job.Wrong ? 1 : 0), LastErrorAt = job.Wrong ? ctx.Now.Ticks : job.LastErrorAt
        };
        List<Signal> signals = [];
        if (job.Wrong) signals.Add(new("mistake", streak > 1 ? 78 : 39, Value: streak, Topic: "work"));
        if (next.Checked % task.Rows != 0) return (next, new(check, signals.ToArray(), true));

        // 2. 只有最后一行核对后才能结薪。雇主资金不足要如实保留完成但没有到账的结果。
        string batch = FormattableString.Invariant($"batch-{next.Checked / task.Rows}");
        long payment = ctx.Invoke<long>("bank.wage", new { actor, cents = task.Wage, batch, start = check });
        signals.Add(payment > 0 ? new("paid", 67, Value: task.Wage, Topic: "work") : new("done", 65, Topic: "work"));
        return (next with { CompletedDay = ctx.Now.Days }, new(payment > 0 ? payment : check, signals.ToArray()));
    }
}
