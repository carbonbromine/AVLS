// ============================================================================
// 模块分层：Test / Mind 框架回放（IntegrationTests）
// 文件职责：把共用日程交给真实手动时钟，K01–K04 核对正常、无输入、高门槛与断线四组终态。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind.Framework;
using Avls.Life.Mind.Perception;
using Avls.Life.Mind.Planning;
using Avls.Life.Mind.Runtime;

namespace IntegrationTests;

/// <summary>把同一条已合并外部轨迹交给真实 Framework，时间单位从分钟换成绝对 ticks。</summary>
internal static class DayReplay
{
    /// <summary>逐个重建角色，使用相同外部事件带验证框架派发与离线预期一致。</summary>
    /// <param name="check">接收编号、核对结果与终态统计的同步回调。</param>
    /// <returns>四组应用及其排期资源释放后结束的任务。</returns>
    /// <exception cref="InvalidOperationException">时钟推进失败或来源实际交付回执不符合约定。</exception>
    public static async Task RunAsync(Action<string, bool, string> check)
    {
        await Replay("K01", new Scenario("日常"), 23, check);
        await Replay("K02", new Scenario("安静日", Quiet: true), 4, check);
        await Replay("K03", new Scenario("门槛 90", Threshold: 90), 5, check);
        await Replay("K04", new Scenario("风扇失联", Fan: "Lost"), 22, check);
    }

    // 输入始终来自当天已知日程。所有入口统一换算后才与内核时钟和有效期比较。
    private static long T(int minute) => TimeSpan.FromMinutes(minute).Ticks;

    // 每次创建独立应用，输入和标注来自同一份夹具，允许复核内核的实际计数。
    private static async Task Replay(string id, Scenario config, int expected, Action<string, bool, string> check)
    {
        // 1. 从事件带声明必要通道。安静日不装配空来源，仍保留内在时间条件。
        var tape = DayFixture.Tape(config);
        var channels = tape.Select(x => x.Channel).Distinct().Select(name =>
            new ChannelBinding(new SensePolicy("sensor", name, name, config.Threshold, AllowHard: name is "body" or "charge"),
                "observe", TimeSpan.FromMilliseconds(10))).ToArray();
        List<Job> jobs =
        [
            new("Bound", "need", "hunger", "越过关注线", T(690), T(705)),
            new("Bound", "verify", "commit", "复核约定", T(1085), T(1100)),
            new("Review", "consider", "drawing", "草图|12|20|new", T(551), T(620)),
            new("Review", "consider", "seen", "整理|10|15|seen", T(851), T(1020)),
            new("Review", "consider", "draft", "书签|8|20|new", T(1151), T(1380))
        ];
        if (!config.Quiet) jobs.Add(new("Bound", "verify", "reply", "核对待办", T(990), T(1000)));
        // 2. 使用与离线对照同样的一次同步计算，排除模型波动。
        var reasoner = PlanningReasoner.Single(["observe", "need", "verify", "consider"], (_, subject, value) => subject + value);
        var builder = AvlsApplication.CreateBuilder().UseManualClock().StartAt(TimeSpan.Zero)
            .AddPrincipal("tester");
        if (channels.Length != 0) builder.AddPlugin(new Sensor());
        await using var app = builder.AddPlugin(new MindPlugin(reasoner, "tester", channels, initial: jobs.ToArray())).Build();
        await app.StartAsync();
        var client = app.Client("tester");
        Dictionary<string, int> seq = new();
        // 3. 先推进到事实发生的刻度，再由授权主体注入一条合并记录，不能提前交付。
        foreach (var item in tape)
        {
            await IntegrationCases.At(app, TimeSpan.FromMinutes(item.At).Ticks);
            int version = seq[item.Channel] = seq.GetValueOrDefault(item.Channel) + 1;
            var input = new SenseInput(version, version, T(item.At), T(item.At + 12), item.Value, item.Kind);
            var sent = await client.ExecuteAsync(new("sensor.push"), new SenseEnvelope(item.Channel, input));
            var ack = item.Kind == "Lost" ? "Gap" : "Applied";
            if (sent.Status != CallStatus.Committed || sent.Result.ReadAs<SenseAck>().Status != ack)
                throw new InvalidOperationException($"交付异常 {item.Name} {sent.Status}");
        }
        // 4. 继续推进到次日边界，只有所有预约均收束才能认可最终计数。
        await IntegrationCases.At(app, TimeSpan.FromDays(1).Ticks);
        var view = client.Query(new("lc.mind.inspect")).Result.ReadAs<MindView>();
        check(id, view.Turns == expected && view.Calls == expected
            && view.Pending == 0 && view.Received == tape.Length && view.Dropped == 0
            && view.Protected == (config.Quiet ? 0 : 2) && view.WakeAt is null,
            $"真实 Framework 24 小时「{config.Name}」，交付 {view.Received}，保护 {view.Protected}，思考 {view.Turns}，调用 {view.Calls}，待办 {view.Pending}，丢弃 {view.Dropped}。");
    }
}
