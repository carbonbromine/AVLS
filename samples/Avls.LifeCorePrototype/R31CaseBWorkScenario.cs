// ============================================================================
// 模块分层：Domain / Plugin - 职业（Avls.LifeCorePrototype）
// 文件职责：保留职业切换、同根重验与延迟任务失效结算，观察者只读。
// ============================================================================

using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using Avls.Framework;

namespace Avls.LifeCorePrototype;

/// <summary>同一冻结目录下允许发生变化的职业状态。</summary>
public enum WorkProfession
{
    /// <summary>无在职任务。</summary>
    Unemployed,
    /// <summary>开放写作与投稿。</summary>
    Writer,
    /// <summary>开放代码提交。</summary>
    Programmer
}

/// <summary>对只读观察者开放的工作摘要。</summary>
/// <param name="Profession">当前职业。</param>
/// <param name="ProfessionGeneration">职业切换代次。</param>
/// <param name="PendingTasks">任务列表的独立副本。</param>
/// <param name="NovelsWritten">已写章节计数。</param>
/// <param name="ManuscriptsSubmitted">投稿计数。</param>
/// <param name="CodeCommits">提交计数。</param>
/// <param name="ActiveCognitiveRequests">未过期建议数。</param>
/// <param name="ExpiredCognitiveRequests">失效建议数。</param>
public sealed record WorkPendingTasksView(WorkProfession Profession, int ProfessionGeneration, List<string> PendingTasks,
    int NovelsWritten, int ManuscriptsSubmitted, int CodeCommits, int ActiveCognitiveRequests, int ExpiredCognitiveRequests);

/// <summary>职业变更只修改权威槽，不替换能力声明或已接纳的工作。</summary>
/// <remarks>旧职业排期在真正结算时复核，认知建议到期与排期互不替代。</remarks>
[Plugin("work")]
public sealed partial class CareerPlugin : IAvlsPlugin
{
    private sealed record Advice(int Id, WorkProfession Profession, long CreatedAt, long ExpiresAt, bool Expired);
    private sealed record Job(WorkProfession Profession, int Generation, int Searches, int Chapters,
        int Submissions, int Commits, List<string> Tasks, List<Advice> Requests);

    private static readonly StateRef<Job> State = StateRef.Define("state", new Job(WorkProfession.Unemployed, 1, 0, 0, 0, 0, [], []));

    /// <summary>只有规划主体可以为未来排期，观察者只取得查询。</summary>
    /// <param name="builder">收集本插件权限声明。</param>
    public void Configure(PluginBuilder builder)
    {
        foreach (string who in new[] { "planner", "llm" })
        {
            foreach (string name in new[] { "find_job", "accept_job", "resign", "submit_manuscript", "write_code" })
                builder.Grant(name, who, Access.Execute);
            builder.Grant("write_novel", who, who == "planner" ? Access.Execute | Access.Schedule : Access.Execute);
            builder.Grant("get_pending_tasks", who, Access.Query);
        }
        builder.Grant("get_pending_tasks", "observer", Access.Query);
        builder.Grant("accept_then_write", "events", Access.Execute);
        builder.Grant("resign_then_write", "events", Access.Execute);
        builder.Grant("request", "events", Access.Execute);
    }

    private bool Employed(PluginReadContext ctx) => ctx.States.Get(State).Profession != WorkProfession.Unemployed;
    private bool Writer(PluginReadContext ctx) => ctx.States.Get(State).Profession == WorkProfession.Writer;
    private bool Programmer(PluginReadContext ctx) => ctx.States.Get(State).Profession == WorkProfession.Programmer;

    [Transaction("find_job", Modes = Access.Execute, Description = "记录一次求职。", Consumable = true)]
    [Export]
    private void FindJob(PluginTransactionContext ctx)
    {
        var job = ctx.States.Get(State);
        ctx.States.Set(State, job with { Searches = checked(job.Searches + 1) });
    }

    [Transaction("accept_job", Modes = Access.Invoke | Access.Execute, Description = "接受作家或程序员职位并初始化任务。", Consumable = true)]
    [Export]
    private void AcceptJob(PluginTransactionContext ctx, [Description("目标职业")] WorkProfession targetProfession)
    {
        if (targetProfession == WorkProfession.Unemployed) ctx.Reject("INVALID_JOB", "不能接受空职位。");
        var job = ctx.States.Get(State);
        ctx.States.Set(State, job with
        {
            Profession = targetProfession,
            Generation = checked(job.Generation + 1),
            Tasks = [targetProfession == WorkProfession.Writer ? "draft-chapter-1" : "implement-core-module"]
        });
    }

    [Transaction("resign", Modes = Access.Execute | Access.Invoke, Description = "离职并作废所有未完成的职业建议。", Consumable = true)]
    [Export, AvailableWhen(nameof(Employed))]
    private void Resign(PluginTransactionContext ctx)
    {
        var job = ctx.States.Get(State);
        if (!Employed(ctx)) ctx.Reject("ALREADY_UNEMPLOYED", "当前没有职位。");
        ctx.States.Set(State, job with
        {
            Profession = WorkProfession.Unemployed,
            Generation = checked(job.Generation + 1),
            Tasks = [],
            Requests = job.Requests.ConvertAll(r => r with { Expired = true })
        });
    }

    [Transaction("write_novel", Modes = Access.Invoke | Access.Execute | Access.Schedule, Description = "在职作家写作章节。", Consumable = true)]
    [Export, AvailableWhen(nameof(Writer))]
    private void WriteNovel(PluginTransactionContext ctx, [Description("章节名")][MinLength(1)] string chapterTitle)
    {
        var job = ctx.States.Get(State);
        if (!Writer(ctx) || string.IsNullOrWhiteSpace(chapterTitle)) ctx.Reject("INVALID_CHAPTER", "职业或章节名无效。");
        job.Tasks.Add($"written:{chapterTitle}");
        ctx.States.Set(State, job with { Chapters = checked(job.Chapters + 1) });
    }

    [Transaction("submit_manuscript", Modes = Access.Execute, Description = "在职作家登记稿件。", Consumable = true)]
    [Export, AvailableWhen(nameof(Writer))]
    private void Submit(PluginTransactionContext ctx)
    {
        var job = ctx.States.Get(State);
        if (!Writer(ctx)) ctx.Reject("NOT_A_WRITER", "非作家无法投稿。");
        ctx.States.Set(State, job with { Submissions = checked(job.Submissions + 1) });
    }

    [Transaction("write_code", Modes = Access.Execute, Description = "程序员提交模块。", Consumable = true)]
    [Export, AvailableWhen(nameof(Programmer))]
    private void WriteCode(PluginTransactionContext ctx, [Description("模块名称")][MinLength(1)] string moduleName)
    {
        var job = ctx.States.Get(State);
        if (!Programmer(ctx) || string.IsNullOrWhiteSpace(moduleName)) ctx.Reject("INVALID_MODULE", "职业或模块名无效。");
        job.Tasks.Add($"coded:{moduleName}");
        ctx.States.Set(State, job with { Commits = checked(job.Commits + 1) });
    }

    [Transaction("accept_then_write", Modes = Access.Execute, Description = "同根入职并开始写作。", Consumable = true)]
    [Export]
    private void Begin(PluginTransactionContext ctx)
    {
        ctx.Invoke(new("accept_job"), new { targetProfession = "Writer" });
        ctx.Invoke(new("write_novel"), new { chapterTitle = "Chapter-Atomic-1" });
    }

    [Transaction("resign_then_write", Modes = Access.Execute, Description = "演示同根离职后的不可用动作触发回滚。", Consumable = true)]
    [Export]
    private void InvalidSequence(PluginTransactionContext ctx)
    {
        ctx.Invoke(new("resign"));
        ctx.Invoke(new("write_novel"), new { chapterTitle = "Chapter-Should-Rollback" });
    }

    [Transaction("request", Modes = Access.Execute, Description = "建立具有独立到期时刻的职业建议。")]
    [Export]
    private int Request(PluginTransactionContext ctx, [Description("建议有效分钟数")][Range(1, 1440)] int minutes)
    {
        var job = ctx.States.Get(State);
        var id = job.Requests.Count + 1;
        var at = ctx.Now + TimeSpan.FromMinutes(minutes);
        job.Requests.Add(new(id, job.Profession, ctx.Now.Ticks, at.Ticks, false));
        ctx.States.Set(State, job);
        ctx.Schedule("expire", at, new { id });
        return id;
    }

    [Transaction("expire", Modes = Access.Schedule)]
    private void Expire(PluginTransactionContext ctx, int id)
    {
        var job = ctx.States.Get(State);
        var advice = job.Requests[id - 1];
        if (advice.Expired) return;
        job.Requests[id - 1] = advice with { Expired = true };
        ctx.States.Set(State, job);
    }

    [Query("get_pending_tasks", Description = "读取当前职业、任务及建议统计。")]
    [Export]
    private WorkPendingTasksView Read(PluginQueryContext ctx)
    {
        var job = ctx.States.Get(State);
        var expired = job.Requests.Count(r => r.Expired);
        return new(job.Profession, job.Generation, job.Tasks, job.Chapters, job.Submissions,
            job.Commits, job.Requests.Count - expired, expired);
    }
}
