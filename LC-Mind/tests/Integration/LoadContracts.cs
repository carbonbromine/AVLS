// ============================================================================
// 模块分层：Test / 多角色并发契约
// 文件职责：走正式框架入口核对有限重放、同根撤销、角色隔离与授权。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind.Framework;
using Avls.Life.Mind.Perception;
using Avls.Life.Mind.Planning;
using Avls.Life.Mind.Runtime;
using Avls.Life.Mind.Sdk;
using Avls.Life.Motivation;
using System.Globalization;

namespace IntegrationTests;

public sealed partial class IntegrationCases
{
    /// <summary>从受权线索产生回顾，再并入强制保护。返回预约和最终判断，用于核对可选错峰。</summary>
    public static async Task<(long? Due, long Protected, long EarlyTurns, MindView End)> ReviewTimingAsync(
        ReviewCadence? cadence, long spare, bool withdraw)
    {
        var mind = new MindPlugin(PlanningReasoner.Single(["consider"], (_, _, text) => text), "tester",
            [new(new("sensor", "health", "pain", AllowHard: true), "consider", TimeSpan.FromTicks(1))],
            opportunities: [new("leisure", "草稿", TimeSpan.FromTicks(1)) { Cadence = cadence }]);
        await using var app = AvlsApplication.CreateBuilder().UseManualClock().AddPrincipal("tester")
            .AddPlugin(new Sensor()).AddPlugin(new Leisure()).AddPlugin(mind).Build();
        await app.StartAsync();
        var item = new Opportunity(1, "草稿", "画画", 10, 20, 20 * Minute + 1 + spare, true);
        var answer = await Run<OfferAck>(app, "leisure.update", new OfferEnvelope(item));
        if (answer.Status != "Accepted") throw new InvalidOperationException("回顾线索没有进入日程");
        var due = Read<MindView>(app).WakeAt;
        await Push(app, "health", kind: "Hard", value: 1);
        var immediate = Read<MindView>(app);
        if (withdraw)
            await Run<OfferAck>(app, "leisure.update", new OfferEnvelope(item with { Version = 2, Active = false }));
        await At(app, 3);
        var early = Read<MindView>(app);
        await At(app, 10);
        return (due, immediate.Protected, early.Turns, Read<MindView>(app));
    }

    /// <summary>相同通道、编号与版本跨角色并发运行；分别核实材料、时钟、停读、停写和新建初值。</summary>
    public static async Task<bool> SharedRulesIsolationAsync()
    {
        var sample = Samples()[0];
        await using var first = ReportAssembly.Create(sample);
        await using var second = ReportAssembly.Create(sample);
        await first.StartAsync();
        await second.StartAsync();
        const long due = Begin + 120 * Minute;
        static Task<WriteAck> Publish(AvlsApplication host, string alias, long version, string value) =>
            Run<WriteAck>(host, "report.source.publish", new MaterialArgs(new("facts", 3, alias, version, value, due)));
        static ResultView Answer(AvlsApplication host) => host.Client("tester")
            .Query(new("lc.mind.problem_result"), new ReadArgs(new("r17", 41, 1))).Result.ReadAs<ResultView>();
        static async Task Judge(AvlsApplication host, string estimate)
        {
            await Publish(host, "goal_due", 8, due.ToString(CultureInfo.InvariantCulture));
            await Publish(host, "work_estimate", 1, estimate);
            await Run<WriteAck>(host, "report.source.observe", new ObservationArgs(new(1, "R17", due, 80, 72, true)));
            await Run<WriteAck>(host, "report.source.compare", new GoalArgs(new(1, due, 8, 1, 45, 105, 72, true)));
            await At(host, Begin + 2);
        }
        await Task.WhenAll(Judge(first, "48"), Judge(second, "105"));
        if (Answer(first).Answer != "feasible" || Answer(second).Answer != "at_risk") return false;
        if (!await Run<bool>(first, "lc.mind.restrict_source", new { principal = "tester", mode = "read" }))
            return false;
        if (Answer(first).Status != "Hidden" || Answer(second).Answer != "at_risk") return false;
        if (!await Run<bool>(second, "lc.mind.restrict_source", new { principal = "report.source", mode = "write" }))
            return false;
        if ((await Publish(second, "work_estimate", 2, "48")).Status != "Denied" ||
            (await Publish(first, "work_estimate", 2, "105")).Status != "Recorded") return false;
        await At(first, Begin + Minute);
        await using var fresh = ReportAssembly.Create(sample);
        await fresh.StartAsync();
        return Answer(second).Answer == "at_risk" && second.Now.Ticks == Begin + 2 &&
            Answer(fresh).Status == "Hidden" && Read<MindView>(fresh) is { Turns: 0, Calls: 0 };
    }

    /// <summary>用跳号、同版本、同号冲突、回滚和覆盖窗口检查感知回执，记录最终水位。</summary>
    public static async Task<(string[] Status, long Received)> ReplayWindowAsync()
    {
        await using var app = await Start();
        var status = new List<string>();
        static SenseInput Sample(int i) => new(i * 3, i, 0, 60 * Second, 10, i == 2 ? "Lost" : "Level");
        async Task Check(SenseInput input) =>
            status.Add((await Run<SenseAck>(app, "sensor.push", new SenseEnvelope("hall", input))).Status);
        for (int i = 1; i <= 17; i++)
            await Run<SenseAck>(app, "sensor.push", new SenseEnvelope("hall", Sample(i)));
        await Check(Sample(1));
        await Check(Sample(2));
        await Check(Sample(3) with { Value = 20 });
        await Check(Sample(17) with { Sequence = 52 });
        await Check(Sample(17) with { Sequence = 52, Value = 20 });
        await Check(Sample(17) with { Epoch = 2 });
        var rollback = await app.Client("tester").ExecuteAsync(new("sensor.abort"),
            new SenseEnvelope("hall", Sample(18)));
        if (rollback.Status == CallStatus.Committed) throw new InvalidOperationException("故意拒绝的输入已提交");
        await Check(Sample(2));
        await Check(Sample(18) with { Value = 11 });
        await Check(Sample(2));
        for (int i = 19; i <= 82; i++)
            await Run<SenseAck>(app, "sensor.push", new SenseEnvelope("hall", Sample(i)));
        for (int i = 66; i <= 82; i++) await Check(Sample(i));
        return (status.ToArray(), Read<MindView>(app).Received);
    }
}
