// ============================================================================
// 模块分层：Test / Framework 提案权限（IntegrationTests）
// 文件职责：装配相互独立的写者、阶段读者和答案读者，按实际调用帧核验拒绝、回滚与重放。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Mind.Framework;
using Avls.Life.Mind.Planning;
using Avls.Life.Mind.Proposals;
using Avls.Life.Mind.Sdk;
using Avls.Life.Motivation;

namespace IntegrationTests;

// 仅此来源能登记目标及其材料。测试入口固定目标，不能通过参数指定任何任意代理调用。
[Plugin("contract_writer")]
internal sealed partial class ProposalAuthor : IAvlsPlugin
{
    internal static ProposalArgs Input(long no = 41) => new(new("work", 3, no, 1,
        "report", "R17", no is >= 1 and <= 4 ? $"slot{no}" : no == 42 ? "alternative_fit" : "fit",
        [new("observation", 1)], TimeSpan.TicksPerHour * 4));

    /// <summary>声明写入契约和单独的测试发起者，故意不给写者声明任何获准查询。</summary>
    public void Configure(PluginBuilder builder)
    {
        builder.RequireCommand<ProposalArgs, WriteAck>("lc.mind.propose");
        builder.RequireCommand<MaterialArgs, WriteAck>("lc.mind.material");
        builder.RequireCommand<InvalidateArgs, WriteAck>("lc.mind.invalidate");
        builder.RequireCommand<SuggestArgs, WriteAck>("lc.mind.suggest");
        foreach (string command in new[] { "put", "send", "abort", "hint", "expire", "forward", "fact", "release" })
            builder.Grant(command, "tester", Access.Execute);
        builder.Grant("probe", "tester", Access.Query);
    }

    [Transaction("put", Modes = Access.Execute, Description = "登记已知材料"), Export]
    private WriteAck Put(PluginTransactionContext ctx) => ctx.Invoke(new("lc.mind.material"),
        new MaterialArgs(new("work", 3, "observation", 1, "ready", 4 * TimeSpan.TicksPerHour)))
        .Result.ReadAs<WriteAck>();

    [Transaction("send", Modes = Access.Execute, Description = "登记受限问题"), Export]
    private WriteAck Send(PluginTransactionContext ctx, [Description("正的来源编号")] long no) =>
        ctx.Invoke(new("lc.mind.propose"), Input(no)).Result.ReadAs<WriteAck>();

    [Transaction("abort", Modes = Access.Execute, Consumable = true, Description = "先写入再拒绝整个事务"), Export]
    private void Abort(PluginTransactionContext ctx)
    {
        var ack = ctx.Invoke(new("lc.mind.propose"), Input()).Result.ReadAs<WriteAck>();
        if (ack.Status != "Recorded") throw new InvalidOperationException("未成功登记提案草稿");
        ctx.Reject("ROLLBACK", "外层拒绝，登记和预约均应回滚");
    }

    [Transaction("hint", Modes = Access.Execute, Description = "只传递提案的次序与建议值"), Export]
    private WriteAck Hint(PluginTransactionContext ctx, [Description("建议序号")] long sequence,
        [Description("建议紧迫度")] int urgency) => ctx.Invoke(new("lc.mind.suggest"),
        new SuggestArgs(new("work", 3, 41, 1, sequence, 50, urgency))).Result.ReadAs<WriteAck>();

    [Transaction("expire", Modes = Access.Execute, Description = "使一号材料失效"), Export]
    private WriteAck Expire(PluginTransactionContext ctx) => ctx.Invoke(new("lc.mind.invalidate"),
        new InvalidateArgs(new("work", 3, "observation", 1))).Result.ReadAs<WriteAck>();

    [Transaction("forward", Modes = Access.Execute, Description = "向独立装配的动机插件提交局部事实"), Export]
    private WriteAck Forward(PluginTransactionContext ctx, [Description("本目标的局部事实")] GoalObservation item) =>
        ctx.Invoke(new("motive.goal.observe"), new GoalArgs(item)).Result.ReadAs<WriteAck>();

    [Transaction("fact", Modes = Access.Execute, Description = "为容量场景登记目标或估时"), Export]
    private WriteAck Fact(PluginTransactionContext ctx, [Description("事实别名")] string alias,
        [Description("事实修订")] long revision) => ctx.Invoke(new("lc.mind.material"),
        new MaterialArgs(new("work", 3, alias, revision, "ready", 4 * TimeSpan.TicksPerHour)))
        .Result.ReadAs<WriteAck>();

    [Transaction("release", Modes = Access.Execute, Description = "撤回本人的一份支持释放容量"), Export]
    private WriteAck Release(PluginTransactionContext ctx) => ctx.Invoke(new("lc.mind.withdraw"),
        new WithdrawArgs(new("work", 3, 4, 2))).Result.ReadAs<WriteAck>();

    [Query("probe", Description = "检查写者是否能越权读取"), Export]
    private string Probe(PluginQueryContext ctx)
    {
        var status = ctx.Query(new("lc.mind.problem_status"), new ReadArgs(new("stage", 41, 1)), FailureMode.Optional);
        var answer = ctx.Query(new("lc.mind.problem_result"), new ReadArgs(new("answer", 41, 1)), FailureMode.Optional);
        return $"{status.Status}/{answer.Status}";
    }
}

[Plugin("contract_stage")]
internal sealed partial class ProposalStageReader : IAvlsPlugin
{
    /// <summary>只获状态读取。写入、读答案两种探测只返回框架状态。</summary>
    public void Configure(PluginBuilder builder)
    {
        builder.RequireQuery<ReadArgs, StatusView>("lc.mind.problem_status");
        builder.Grant("stage", "tester", Access.Query);
        builder.Grant("answer", "tester", Access.Query);
        builder.Grant("write", "tester", Access.Execute);
    }

    [Query("stage", Description = "查询指定别名的处理阶段"), Export]
    private string Stage(PluginQueryContext ctx, [Description("授权读取别名")] string alias) =>
        ctx.Query(new("lc.mind.problem_status"), new ReadArgs(new(alias, 41, 1))).Result.ReadAs<StatusView>().Status;

    [Query("answer", Description = "核对结果读取的独立权限"), Export]
    private string Answer(PluginQueryContext ctx) => ctx.Query(new("lc.mind.problem_result"),
        new ReadArgs(new("answer", 41, 1)), FailureMode.Optional).Status.ToString();

    [Transaction("write", Modes = Access.Execute, Description = "核对写入的独立权限"), Export]
    private string Write(PluginTransactionContext ctx) =>
        ctx.Invoke(new("lc.mind.propose"), ProposalAuthor.Input(42), FailureMode.Optional).Status.ToString();
}

[Plugin("contract_answer")]
internal sealed partial class ProposalAnswerReader : IAvlsPlugin
{
    /// <summary>这个主体对一个题目同时具有结果读取和单一上下文读取两种权限。</summary>
    public void Configure(PluginBuilder builder)
    {
        builder.RequireQuery<ReadArgs, ResultView>("lc.mind.problem_result");
        builder.RequireQuery<ContextArgs, ContextView>("lc.mind.context");
        builder.Grant("answer", "tester", Access.Query);
        builder.Grant("context", "tester", Access.Query);
    }

    [Query("answer", Description = "读取允许披露的答案摘要"), Export]
    private ResultView Answer(PluginQueryContext ctx, [Description("预置的别名")] string alias) =>
        ctx.Query(new("lc.mind.problem_result"), new ReadArgs(new(alias, 41, 1))).Result.ReadAs<ResultView>();

    [Query("context", Description = "读取已授权的上下文"), Export]
    private ContextView Context(PluginQueryContext ctx, [Description("绑定的实例")] string instance) =>
        ctx.Query(new("lc.mind.context"), new ContextArgs(new("known", instance))).Result.ReadAs<ContextView>();
}

// 容量分别按来源与角色计数，需三个其他真实主体和原来的写者各提交四份。
internal static class CapacityBatch
{
    internal static void Configure(PluginBuilder builder)
    {
        builder.RequireCommand<ProposalArgs, WriteAck>("lc.mind.propose");
        builder.Grant("fill", "tester", Access.Execute);
    }

    internal static int Push(PluginTransactionContext ctx)
    {
        int accepted = 0;
        for (int no = 1; no <= 4; no++)
            if (ctx.Invoke(new("lc.mind.propose"), ProposalAuthor.Input(no)).Result.ReadAs<WriteAck>().Status
                == "Recorded") accepted++;
        return accepted;
    }
}

[Plugin("capacity_1")]
internal sealed partial class Capacity1 : IAvlsPlugin
{
    /// <summary>安装独立的容量来源，限于四份固定提案。</summary>
    public void Configure(PluginBuilder builder) => CapacityBatch.Configure(builder);

    [Transaction("fill", Modes = Access.Execute, Description = "填充同一安全范围内的四份支持"), Export]
    private int Fill(PluginTransactionContext ctx) => CapacityBatch.Push(ctx);
}

[Plugin("capacity_2")]
internal sealed partial class Capacity2 : IAvlsPlugin
{
    /// <summary>安装独立的容量来源，限于四份固定提案。</summary>
    public void Configure(PluginBuilder builder) => CapacityBatch.Configure(builder);

    [Transaction("fill", Modes = Access.Execute, Description = "填充同一安全范围内的四份支持"), Export]
    private int Fill(PluginTransactionContext ctx) => CapacityBatch.Push(ctx);
}

[Plugin("capacity_3")]
internal sealed partial class Capacity3 : IAvlsPlugin
{
    /// <summary>安装独立的容量来源，限于四份固定提案。</summary>
    public void Configure(PluginBuilder builder) => CapacityBatch.Configure(builder);

    [Transaction("fill", Modes = Access.Execute, Description = "填充同一安全范围内的四份支持"), Export]
    private int Fill(PluginTransactionContext ctx) => CapacityBatch.Push(ctx);
}

/// <summary>用当前 SDK 构建新的手动时钟角色，分别记录拒绝结果与有效公开投影。</summary>
public static class ProposalSecurity
{
    private const long Second = TimeSpan.TicksPerSecond;

    private static async Task AdvanceAsync(AvlsApplication app, long ticks)
    {
        var step = await app.AdvanceToAsync(TimeSpan.FromTicks(ticks));
        if (step.Status != CallStatus.Succeeded || step.Now.Ticks != ticks)
            throw new InvalidOperationException($"授权场景未到达预期时刻 {ticks}，状态为 {step.Status}");
    }

    private static AvlsApplication Create()
    {
        var ledger = new ProposalLedger(
        [
            new("contract_writer", "work", 3, "report", "R17", "personal",
                ["propose", "material", "invalidate", "suggest"],
                [new("fit", "judge", ["observation"]), new("alternative_fit", "judge", ["observation"])],
                [new("observation", ["assess"], ["contract_answer"])])
        ],
        [
            new("contract_stage", "stage", "contract_writer", "work", "problem_status"),
            new("contract_answer", "answer", "contract_writer", "work", "problem_result", ["allowed"]),
            new("contract_answer", "restricted", "contract_writer", "work", "problem_result", ["alternative"]),
            new("contract_answer", "known", "contract_writer", "work", "context", MaterialAlias: "observation")
        ]);
        var reasoner = PlanningReasoner.Single(["judge", "observe"],
            (topic, _, value) => topic == "observe" ? "observed" : value == "ready" ? "allowed" : "unknown");
        var mind = new MindPlugin(reasoner, "tester",
            [new(new("sensor", "draft", "paper"), "observe", TimeSpan.FromSeconds(1))],
            proposals: new(ledger, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5), "operator"));
        return AvlsApplication.CreateBuilder().UseManualClock().StartAt(TimeSpan.Zero)
            .AddPrincipal("tester").AddPrincipal("operator").AddPlugin(new Sensor())
            .AddPlugin(new ProposalAuthor()).AddPlugin(new ProposalStageReader())
            .AddPlugin(new ProposalAnswerReader()).AddPlugin(mind).Build();
    }

    private static async Task<T> Execute<T>(AvlsApplication app, string name, object? args = null,
        string caller = "tester")
    {
        var receipt = await app.Client(caller).ExecuteAsync(new(name), args);
        if (receipt.Status != CallStatus.Committed || !receipt.HasResult)
            throw new InvalidOperationException($"{name} 未提交，状态为 {receipt.Status}");
        return receipt.Result.ReadAs<T>();
    }

    private static T Query<T>(AvlsApplication app, string name, object? args = null)
    {
        var receipt = app.Client("tester").Query(new(name), args);
        if (receipt.Status != CallStatus.Succeeded || !receipt.HasResult)
            throw new InvalidOperationException($"{name} 未成功，状态为 {receipt.Status}");
        return receipt.Result.ReadAs<T>();
    }

    private static async Task<string> Post(AvlsApplication app, long no = 41) =>
        (await Execute<WriteAck>(app, "contract_writer.send", new { no })).Status;

    private static ResultView Result(AvlsApplication app, string alias = "answer") =>
        Query<ResultView>(app, "contract_answer.answer", new { alias });

    private static string Stage(AvlsApplication app, string alias = "stage") =>
        Query<string>(app, "contract_stage.stage", new { alias });

    private static ContextView Context(AvlsApplication app, string instance = "R17") =>
        Query<ContextView>(app, "contract_answer.context", new { instance });

    private static async Task StartAsync(AvlsApplication app)
    {
        await app.StartAsync();
        if ((await Execute<WriteAck>(app, "contract_writer.put")).Status != "Recorded")
            throw new InvalidOperationException("前置事实未登记");
    }

    /// <summary>对比写者、阶段读者和指定结果读者对同一提案的真实访问权限。</summary>
    public static async Task<(string Submit, string WriterProbe, string ReaderWrite, string ReaderResult,
        string Status, string UnknownAlias, string WrongInstance, string Answer, string UnlistedAnswer)> AuthorityAsync()
    {
        await using var app = Create();
        await StartAsync(app);
        var submit = await Post(app);
        await AdvanceAsync(app, Second);
        return (submit, Query<string>(app, "contract_writer.probe"),
            await Execute<string>(app, "contract_stage.write"), Query<string>(app, "contract_stage.answer"),
            Stage(app), Stage(app, "unbound"), Context(app, "other").Status, Result(app).Answer,
            Result(app, "restricted").Status);
    }

    /// <summary>确认外层拒绝没有遗留预约，重试和感知同刻触发时两者都能完成。</summary>
    public static async Task<(string Refusal, string Before, int PendingBefore, string Retry, string Replay,
        int Pending, MindView First, MindView Second, string Answer)> RollbackAsync()
    {
        await using var app = Create();
        await StartAsync(app);
        MindView View() => Query<MindView>(app, "lc.mind.inspect");
        var failure = await app.Client("tester").ExecuteAsync(new("contract_writer.abort"));
        var before = Stage(app);
        int count = View().Pending;
        var retry = await Post(app);
        var replay = await Post(app);
        await Execute<SenseAck>(app, "sensor.push", new SenseEnvelope("draft", new(1, 1, 0, 20 * Second, 80)));
        int pending = View().Pending;
        await AdvanceAsync(app, Second);
        var first = View();
        await AdvanceAsync(app, Second + 1);
        return (failure.Status.ToString(), before, count, retry, replay, pending, first, View(), Result(app).Answer);
    }

    /// <summary>在同一投影上检查提示序号、材料失效和旧版投递。</summary>
    public static async Task<(string First, string Replay, string Conflict, string Gap, string Invalid,
        string Context, string Answer, string Removed, string OldMaterial, string AfterContext, string AfterResult)>
        EvidenceAsync()
    {
        await using var app = Create();
        await StartAsync(app);
        await Post(app);
        async Task<string> Hint(long sequence, int urgency) =>
            (await Execute<WriteAck>(app, "contract_writer.hint", new { sequence, urgency })).Status;
        var first = await Hint(1, 75);
        var replay = await Hint(1, 75);
        var conflict = await Hint(1, 74);
        var gap = await Hint(3, 75);
        var invalid = await Hint(2, 101);
        await AdvanceAsync(app, Second);
        var context = Context(app).Value;
        var answer = Result(app).Answer;
        var removed = await Execute<WriteAck>(app, "contract_writer.expire");
        var stale = await Execute<WriteAck>(app, "contract_writer.put");
        return (first, replay, conflict, gap, invalid, context, answer, removed.Status, stale.Status,
            Context(app).Status, Result(app).Status);
    }

    /// <summary>仅管理员得以停用注册主体，按先读者再来源的顺序检查隔离。</summary>
    public static async Task<(string Untrusted, string Before, bool ReaderRevoked, string After,
        string WriterStillWorks, bool SourceRevoked, string Replay, string Status, int Pending)> RevokeAsync()
    {
        await using var app = Create();
        await StartAsync(app);
        await Post(app);
        await AdvanceAsync(app, Second);
        var untrusted = await app.Client("tester").ExecuteAsync(new("lc.mind.disable_source"),
            new { principal = "contract_answer" });
        var before = Result(app).Answer;
        var reader = await Execute<bool>(app, "lc.mind.disable_source", new { principal = "contract_answer" },
            "operator");
        var after = Result(app).Status;
        var writer = await Post(app, 42);
        var source = await Execute<bool>(app, "lc.mind.disable_source", new { principal = "contract_writer" },
            "operator");
        return (untrusted.Status.ToString(), before, reader, after, writer, source, await Post(app), Stage(app),
            Query<MindView>(app, "lc.mind.inspect").Pending);
    }

    /// <summary>按真实配额制造一次普通拒收，观察独立动机插件重投、同题替换与完成撤回。</summary>
    public static async Task<(int Filled, MotiveView Before, string Released, MotiveView After, string Conflict,
        string Stale, MotiveView Final)> CapacityAsync()
    {
        static ProposalChannel Channel(string source) => new(source, "work", 3, "report", "R17", "personal",
            ["propose"], Enumerable.Range(1, 4).Select(n =>
                new ProposalRule($"slot{n}", "judge", ["observation"])).ToArray(), []);
        var writer = Channel("contract_writer") with
        {
            Commands = ["propose", "material", "invalidate", "suggest", "withdraw"],
            Materials = [new("observation", ["assess"], []), new("goal_due", ["assess"], []),
                new("work_estimate", ["assess"], [])]
        };
        var motive = new ProposalChannel("motive.goal", "report_due", 3, "report", "R17", "personal",
            ["propose", "update", "withdraw"],
            [new("deadline_fit", "judge", ["goal_due", "work_estimate"])], []);
        var ledger = new ProposalLedger([writer, Channel("capacity_1"), Channel("capacity_2"), Channel("capacity_3"),
            motive], []);
        var mind = new MindPlugin(PlanningReasoner.Single(["judge"], (_, _, _) => "ok"), "tester", [],
            proposals: new(ledger, TimeSpan.FromSeconds(10), TimeSpan.FromMinutes(1)));
        var binding = new MotiveBinding("contract_writer", "tester", 92, 30, 55, UseCue: false);
        await using var app = AvlsApplication.CreateBuilder().UseManualClock().StartAt(TimeSpan.Zero)
            .AddPrincipal("tester").AddPlugin(new ProposalAuthor()).AddPlugin(new Capacity1())
            .AddPlugin(new Capacity2()).AddPlugin(new Capacity3())
            .AddPlugin(new MotivationPlugin(binding)).AddPlugin(mind).Build();
        await StartAsync(app);
        MotiveView View() => Query<MotiveView>(app, "motive.goal.inspect");
        async Task<string> Forward(GoalObservation item) =>
            (await Execute<WriteAck>(app, "contract_writer.forward", new { item })).Status;
        async Task Store(string alias, long revision)
        {
            var ack = await Execute<WriteAck>(app, "contract_writer.fact", new { alias, revision });
            if (ack.Status != "Recorded") throw new InvalidOperationException("容量场景缺少材料");
        }

        await Store("goal_due", 8);
        await Store("work_estimate", 5);
        int filled = 0;
        for (int i = 1; i <= 4; i++)
            if (await Post(app, i) == "Recorded") filled++;
        for (int i = 1; i <= 3; i++) filled += await Execute<int>(app, $"capacity_{i}.fill");
        var item = new GoalObservation(1, TimeSpan.FromHours(2).Ticks, 8, 5, 45, 105, 72, true);
        await Forward(item);
        var before = View();
        var release = await Execute<WriteAck>(app, "contract_writer.release");
        await AdvanceAsync(app, Second);
        var after = View();

        var conflict = await Forward(item with { Attraction = 30 });
        await Store("work_estimate", 6);
        await Forward(item with { Sequence = 2, EstimateVersion = 6, HighMinutes = 110 });
        var stale = await Forward(item);
        await Forward(item with { Sequence = 3, Active = false });
        return (filled, before, release.Status, after, conflict, stale, View());
    }
}
