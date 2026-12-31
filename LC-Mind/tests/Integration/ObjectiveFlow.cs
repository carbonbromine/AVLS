// ============================================================================
// 模块分层：Test / 客观承诺的手动时钟回放
// 文件职责：停用心理线索，实际登记目标、修正估时和推进私有提醒，独立读取动机及 Mind 的运行统计。
// ============================================================================

using System.ComponentModel;
using System.Globalization;
using Avls.Framework;
using Avls.Life.Mind.Framework;
using Avls.Life.Mind.Planning;
using Avls.Life.Mind.Proposals;
using Avls.Life.Mind.Sdk;
using Avls.Life.Motivation;

namespace IntegrationTests;

[Plugin("objective.source")]
internal sealed partial class ObjectiveSource : IAvlsPlugin
{
    /// <summary>事实写入和动机观察分成两个独立事务，测试者只发起固定操作。</summary>
    public void Configure(PluginBuilder builder)
    {
        builder.RequireCommand<MaterialArgs, WriteAck>("lc.mind.material");
        builder.RequireCommand<GoalArgs, WriteAck>("motive.goal.observe");
        builder.Grant("fact", "tester", Access.Execute);
        builder.Grant("observe", "tester", Access.Execute);
    }

    [Transaction("fact", Modes = Access.Execute, Description = "登记报告的目标或者估时"), Export]
    private WriteAck Fact(PluginTransactionContext ctx, [Description("事实")] Avls.Life.Mind.Sdk.Material request) =>
        ctx.Invoke(new("lc.mind.material"), new MaterialArgs(request)).Result.ReadAs<WriteAck>();

    [Transaction("observe", Modes = Access.Execute, Description = "把工作量变化投给动机插件"), Export]
    private WriteAck Observe(PluginTransactionContext ctx, [Description("观察")] GoalObservation observation) =>
        ctx.Invoke(new("motive.goal.observe"), new GoalArgs(observation)).Result.ReadAs<WriteAck>();
}

/// <summary>同一刻度的动机状态和认知工作量。</summary>
public sealed record ObjectiveStep(MotiveView Motive, int Pending, long Turns, long Calls, string Answer);

public sealed partial class IntegrationCases
{
    /// <summary>以十四点为起点，在无心理插件的角色上重放客观承诺。估时为零表示未知。</summary>
    public static async Task<ObjectiveStep[]> ObjectiveAsync(string change, int minutes = 60)
    {
        const long due = Begin + 240 * Minute;
        var binding = new MotiveBinding("objective.source", "tester", 92, 30, 55, UseCue: false);
        var ledger = new ProposalLedger([
            new("objective.source", "facts", 3, "report", "R17", "work", ["material"], [],
                [new("goal_due", ["check"], ["tester"]), new("work_estimate", ["check"], ["tester"])]),
            new("motive.goal", "report_due", 3, "report", "R17", "work", ["propose", "update", "withdraw"],
                [new("deadline_fit", "check", ["goal_due"], ["work_estimate"])], [])],
            [new("tester", "basis", "motive.goal", "report_due", "problem_result", ["possible", "late"])]);
        var reasoner = new PlanningReasoner([new("check", new("answer"))],
            [new("check", "check", "answer", [new("goal_due"), new("work_estimate"), new("mind_now")],
                p => new(long.Parse(p.Inputs["goal_due"], CultureInfo.InvariantCulture) -
                    long.Parse(p.Inputs["mind_now"], CultureInfo.InvariantCulture) >=
                    long.Parse(p.Inputs["work_estimate"], CultureInfo.InvariantCulture) * Minute ? "possible" : "late"))]);
        var mind = new MindPlugin(reasoner, "tester", [], proposals:
            new(ledger, TimeSpan.FromTicks(1), TimeSpan.FromMinutes(5)));
        await using var app = AvlsApplication.CreateBuilder().UseManualClock().StartAt(TimeSpan.FromTicks(Begin))
            .AddPrincipal("tester").AddPlugin(new ObjectiveSource())
            .AddPlugin(new MotivationPlugin(binding, new ObjectiveDeadlineRule())).AddPlugin(mind).Build();
        await app.StartAsync();
        var rows = new List<ObjectiveStep>();
        void Take()
        {
            var view = Read<MindView>(app);
            var motive = Read<MotiveView>(app, "motive.goal.inspect");
            var answer = app.Client("tester").Query(new("lc.mind.problem_result"),
                new ReadArgs(new("basis", motive.ProposalNo, motive.Version))).Result.ReadAs<ResultView>();
            rows.Add(new(motive, view.Pending, view.Turns, view.Calls, answer.Status == "View" ? answer.Answer : "Hidden"));
        }
        async Task Store(string key, long revision, long value)
        {
            var ack = await Run<WriteAck>(app, "objective.source.fact", new MaterialArgs(
                new("facts", 3, key, revision, value.ToString(CultureInfo.InvariantCulture), due)));
            if (ack.Status != "Recorded") throw new InvalidOperationException(ack.Status);
        }
        async Task Send(long sequence, int estimate, bool active)
        {
            if (active && estimate > 0) await Store("work_estimate", sequence, estimate);
            var args = new GoalArgs(new(sequence, due, 1, estimate > 0 ? sequence : 0, estimate, estimate,
                90, false, active));
            for (int repeat = 0; repeat < 2; repeat++)
            {
                var ack = await Run<WriteAck>(app, "objective.source.observe", args);
                if (ack.Status != "Applied") throw new InvalidOperationException(ack.Status);
            }
            Take();
        }
        await Store("goal_due", 1, due);
        if (change == "window")
        {
            await At(app, Begin + 180 * Minute);
            await Send(1, minutes, true);
            await At(app, Begin + 180 * Minute + 1);
            Take();
            return [..rows];
        }
        await Send(1, 60, true);
        if (change is "finish" or "revise")
        {
            await At(app, Begin + (change == "finish" ? 130 : 140) * Minute);
            await Send(2, minutes, change != "finish");
        }
        foreach (long offset in new[] { 165 * Minute - 1, 165 * Minute, 165 * Minute + 1, 220 * Minute })
        {
            await At(app, Begin + offset);
            Take();
        }
        return [..rows];
    }
}
