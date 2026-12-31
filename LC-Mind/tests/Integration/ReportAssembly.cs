// ============================================================================
// 模块分层：Test / 插件接入夹具
// 文件职责：模拟独立事实拥有者、已批准的领域能力和不同角色的授权装配，不参与动机决策。
// ============================================================================

using System.ComponentModel;
using System.Collections.Concurrent;
using System.Globalization;
using Avls.Framework;
using Avls.Life.Mind.Framework;
using Avls.Life.Mind.Planning;
using Avls.Life.Mind.Proposals;
using Avls.Life.Mind.Sdk;
using Avls.Life.Motivation;
using Avls.Life.Psyche;
using InputMaterial = Avls.Life.Mind.Sdk.Material;

namespace IntegrationTests;

// 每个转交命令独立形成一个根事务。测试者不能直接写入 Mind、心理或动机状态槽。
[Plugin("report.source")]
internal sealed partial class ReportSource(bool feedback) : IAvlsPlugin
{
    /// <summary>针对受控演示只允许固定方向与字段的操作。</summary>
    public void Configure(PluginBuilder builder)
    {
        builder.RequireCommand<MaterialArgs, WriteAck>("lc.mind.material");
        builder.RequireCommand<InvalidateArgs, WriteAck>("lc.mind.invalidate");
        builder.RequireCommand<GoalArgs, WriteAck>("motive.goal.observe");
        builder.RequireCommand<ObservationArgs, WriteAck>("psy.state.observe");
        foreach (string name in new[] { "publish", "invalidate", "observe", "compare" })
            builder.Grant(name, "tester", Access.Execute);
        if (!feedback) return;
        builder.RequireCommand<ReadArgs, WriteAck>("psy.state.feedback");
        builder.Grant("consume", "tester", Access.Execute);
    }

    [Transaction("publish", Modes = Access.Execute, Description = "提供经核实的报告材料"), Export]
    private WriteAck Publish(PluginTransactionContext ctx, [Description("报告版本")] InputMaterial request) =>
        ctx.Invoke(new("lc.mind.material"), new MaterialArgs(request)).Result.ReadAs<WriteAck>();

    [Transaction("invalidate", Modes = Access.Execute, Description = "撤销过时事实"), Export]
    private WriteAck Invalidate(PluginTransactionContext ctx, [Description("旧材料")] Invalidation request) =>
        ctx.Invoke(new("lc.mind.invalidate"), new InvalidateArgs(request)).Result.ReadAs<WriteAck>();

    [Transaction("observe", Modes = Access.Execute, Description = "投递环境变化"), Export]
    private WriteAck Observe(PluginTransactionContext ctx, [Description("当前观察")] PsycheInput input) =>
        ctx.Invoke(new("psy.state.observe"), new ObservationArgs(input)).Result.ReadAs<WriteAck>();

    [Transaction("compare", Modes = Access.Execute, Description = "转交当前可选安排"), Export]
    private WriteAck Compare(PluginTransactionContext ctx, [Description("范围与耗时")] GoalObservation observation) =>
        ctx.Invoke(new("motive.goal.observe"), new GoalArgs(observation)).Result.ReadAs<WriteAck>();

    [Transaction("consume", Modes = Access.Execute, Description = "请求心理插件读取获准摘要"), Export]
    private WriteAck Consume(PluginTransactionContext ctx, [Description("获准别名")] ReadKey request) =>
        ctx.Invoke(new("psy.state.feedback"), new ReadArgs(request)).Result.ReadAs<WriteAck>();
}

internal sealed record ObservationArgs(PsycheInput Input);

internal sealed record ProfileCase(string Name, PsycheProfile Profile, int Friction,
    int First, string Question, bool Feedback = false, bool Derived = false, bool Hidden = false,
    bool Quiet = false, bool Known = false, int Pull = 40, bool Write = true, bool Revoke = false);

internal static class ReportAssembly
{
    private const string Source = "report.source";
    private const string Provider = "motive.goal";
    private const string Psyche = "psy.state";

    // 仅三个装配开关参与分组，上限八份。共享的推理回调是纯函数，字典不接收角色或输入标识。
    private static readonly ConcurrentDictionary<(bool Hidden, bool Feedback, bool Write), Lazy<MindPlugin>>
        Profiles = new();
    private static readonly Lazy<PlanningReasoner> Reasoning = new(Planner);

    private static MindPlugin BuildMind(bool hidden, bool feedback, bool write)
    {
        // 事实源和动机来源相互独立。事实可以提供给求解能力和获准的结果读者。
        string[] audience = hidden ? ["tester"] : ["tester", Psyche];
        var source = new ProposalChannel(Source, "facts", 3, "report", "R17", "work",
            ["material", "invalidate"], [],
            [new("goal_due", ["window", "judge", "scope_check"], audience),
             new("work_estimate", ["judge"], audience), new("scope", ["scope_check"], audience)]);
        var questions = new ProposalChannel(Provider, "report_due", 3, "report", "R17", "work",
            ["propose", "update", "withdraw"],
            [new("deadline_fit", "wait", ["goal_due", "work_estimate"]),
             new("start_fit", "start", ["goal_due", "work_estimate"]),
             new("scope_fit", "scope", ["goal_due", "scope"])], []);
        var readers = new List<ProjectionGrant> { new("tester", "r17", Provider, "report_due",
            "problem_result", ["feasible", "at_risk", "allowed", "unavailable"]) };
        if (feedback) readers.Add(new(Psyche, "r17", Provider, "report_due",
            "problem_result", ["feasible"]));
        var ledger = new ProposalLedger(write ? [source, questions] : [source], write ? [..readers] : []);
        return new MindPlugin(Reasoning.Value, "tester", [], proposals:
            new(ledger, TimeSpan.FromTicks(1), TimeSpan.FromMinutes(35), "tester", ValidUntil: AnswerBoundary));
    }

    internal static AvlsApplication Create(ProfileCase sample)
    {
        var mind = Profiles.GetOrAdd((sample.Hidden, sample.Feedback, sample.Write),
            static key => new(() => BuildMind(key.Hidden, key.Feedback, key.Write))).Value;
        var psyche = new PsychePlugin(new(Source, "tester", "R17", sample.Profile, Provider,
            sample.Feedback ? "r17" : null, sample.Derived, sample.Quiet, sample.Quiet, CueAdministrator: "tester"));
        var motive = new MotivationPlugin(new(Source, "tester", sample.Profile.Importance,
            sample.Profile.Confidence, sample.Friction, CanPropose: sample.Write, CanUpdate: sample.Write,
            CanWithdraw: sample.Write));
        return AvlsApplication.CreateBuilder().UseManualClock().StartAt(TimeSpan.FromHours(14))
            .AddPrincipal("tester").AddPlugin(new ReportSource(sample.Feedback)).AddPlugin(psyche)
            .AddPlugin(motive).AddPlugin(mind).Build();
    }

    // 结论可以用到最后一个仍满足交付条件的刻度，下一刻不得继续依赖旧的乐观结论。
    private static long AnswerBoundary(ProposalWork work, string answer, long now)
    {
        if (answer is not ("feasible" or "allowed")) return work.ExpiresAt;
        long Read(string key) => long.Parse(work.Inputs.Single(i => i.Key == key).Value, CultureInfo.InvariantCulture);
        long minutes = answer == "allowed" ? 40 : 15 + (work.Topic == "wait" ? 10 : 0) + Read("work_estimate");
        return Read("goal_due") - minutes * TimeSpan.TicksPerMinute + 1;
    }

    private static PlanningReasoner Planner()
    {
        static long Value(Projection facts, string name) =>
            long.Parse(facts.Inputs[name], CultureInfo.InvariantCulture);

        static Capability Window(string topic, int delay) =>
            new("window", topic, "available", [new("goal_due"), new("mind_now")], p =>
                new((Value(p, "goal_due") - Value(p, "mind_now") -
                    (15 + delay) * TimeSpan.TicksPerMinute).ToString(CultureInfo.InvariantCulture)));

        static Capability Check(string topic) =>
            new("judge", topic, "answer", [new("available"), new("work_estimate")], p =>
                new(Value(p, "available") >= Value(p, "work_estimate") * TimeSpan.TicksPerMinute ?
                    "feasible" : "at_risk"));

        return new([new("wait", new("answer")), new("start", new("answer")), new("scope", new("answer"))],
            [Window("wait", 10), Window("start", 0), Check("wait"), Check("start"),
             new("scope_check", "scope", "answer", [new("scope"), new("goal_due"), new("mind_now")], p =>
                 new(p.Inputs["scope"] == "allowed" && Value(p, "goal_due") - Value(p, "mind_now") >=
                     40 * TimeSpan.TicksPerMinute ? "allowed" : "unavailable"))]);
    }
}
