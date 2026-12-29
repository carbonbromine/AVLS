// ============================================================================
// 模块分层：Test / Mind 工作与重伤单场景（IntegrationTests）
// 文件职责：用真实手动时钟、两轮选包和活动插件重放写作与受伤，逐步核对提交后的可见结果。
//           探针只复制测试能力的输入输出，不读取事务草稿，不参与选包、许可或进度计算。
// ============================================================================

using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind.Framework;
using Avls.Life.Mind.Planning;

namespace IntegrationTests;

// 回调实际拿到的只读材料和返回文本。每次调用都生成独立副本，不存放框架句柄。
internal sealed record FlowPackage(string Id, IReadOnlyDictionary<string, string> Inputs, string Output, string Value);

// 同一逻辑时刻可有多个已提交操作，必须保留列表中的顺序，不能按时刻合并。
internal sealed record FlowStep(string Id, long AtTicks, MindView Mind, Production Desk, IntentView Intent,
    object Input, object Output, string Check, bool Passed);

// 只有九个断言都成立才能通过。未调用包独立列示，禁止把它当成第三次实际派发。
internal sealed record WorkInjuryFlow(bool Passed, IReadOnlyList<FlowStep> Steps,
    IReadOnlyList<FlowPackage> Packages, string Unused);

/// <remarks>重伤演示单独创建应用，在手动时钟暂停时读取监督视图，与其他场景互不共享状态。</remarks>
public sealed partial class IntegrationCases
{
    // 先注册目标能力，再注册依赖，验证实际执行由材料可用性决定。无关包具备输入但不能补全目标。
    private static PlanningReasoner WorkReasoner(List<FlowPackage> packages, string unused)
    {
        Capability[] catalog =
        [
            new("judge-work", "observe", "decision", [new("cue")],
                p => new(p.Inputs["cue"] == "报告草稿已就绪" ? "开始撰写" : "继续观察")),
            new(unused, "observe", "weather", [new("observation")], _ => new("天气未知")),
            new("read-cue", "observe", "cue", [new("observation")],
                p => new(p.Subject == "report" && p.Inputs["observation"] == "Level:80" ? "报告草稿已就绪" : "信息不足"))
        ];

        // 单个应用串行调用。仅测试装饰器记录实际投影和纯函数回执，诊断内容不会反向进入判断。
        Capability Trace(Capability binding) => binding with
        {
            Query = projection =>
            {
                var reply = binding.Query(projection);
                packages.Add(new(binding.Id, new Dictionary<string, string>(projection.Inputs), binding.Output, reply.Value));
                return reply;
            }
        };
        return new PlanningReasoner([new("observe", new("decision"))], catalog.Select(Trace));
    }

    /// <summary>运行一次从草稿感知、两轮选包、审批和工作到重伤后十秒的真实框架测试。</summary>
    /// <returns>九步断言、各次操作后的可见快照以及诊断包调用记录。</returns>
    /// <exception cref="InvalidOperationException">推进未到达目标时刻、事务未提交或查询无有效结果。</exception>
    internal static async Task<WorkInjuryFlow> RunWorkInjuryFlowAsync()
    {
        // 1. 只有身体来源能发强制信号。动作映射约束目标和结论，决定方仍需独立提交许可。
        const string unused = "read-weather";
        var packages = new List<FlowPackage>();
        var steps = new List<FlowStep>();
        var mind = new MindPlugin(WorkReasoner(packages, unused), "tester",
            [new(new("sensor", "draft", "report"), "observe", TimeSpan.FromSeconds(1)),
             new(new("body", "health", "pain", 100, true), "observe", TimeSpan.FromSeconds(1))],
            new("decider", "report", "开始撰写", "write"));
        await using var app = AvlsApplication.CreateBuilder().UseManualClock().StartAt(TimeSpan.Zero)
            .AddPrincipal("tester").AddPlugin(new Sensor()).AddPlugin(mind).AddPlugin(new Decider())
            .AddPlugin(new Body()).AddPlugin(new Desk())
            .AddPlugin(new ActivityPlugin(["lc.mind"], "decider", "body", [Desk.Action])).Build();
        await app.StartAsync();

        // 2. 每次命令提交或时间推进结束后，用三个获准入口交叉核对，不将内层暂存回执当成最终状态。
        FlowStep Capture(string id, long ticks, object input, object output, string check,
            Func<MindView, Production, IntentView, bool> verify)
        {
            long at = app.Now.Ticks;
            var state = Read<MindView>(app);
            var desk = Read<Production>(app, "desk.stats");
            var intent = Read<IntentView>(app, "decider.inspect");
            bool passed = at == ticks && app.Now.Ticks == at && state.IntentId == intent.TurnId &&
                state.Calls == packages.Count && state.Dropped == 0 && verify(state, desk, intent);
            var step = new FlowStep(id, at, state, desk, intent, input, output, check, passed);
            steps.Add(step);
            return step;
        }

        Capture("initial", 0, new { StartTicks = 0, ManualClock = true }, new { NowTicks = app.Now.Ticks },
            "零时刻无感知、无预约、无意图，工作台尚未启动。",
            (m, d, i) => m is { Received: 0, Pending: 0, Scheduling: "Idle", WakeAt: null, Turns: 0,
                Calls: 0, ActivityId: 0 } && d == new Production(0, 0, 0) && i.TurnId == 0);

        // 3. 感知成功只代表已入队。到第一秒才允许派发，判断与业务授权分开核对。
        var input = new SenseEnvelope("draft", new(1, 1, 0, 60 * Second, 80));
        var ack = await Run<SenseAck>(app, "sensor.push", input);
        Capture("sense", 0, input, ack, "草稿信号被接纳，预约第 1 秒唤醒，此刻尚未思考。",
            (m, d, i) => ack is { Sequence: 1, Status: "Applied" } && m is
                { Received: 1, Pending: 1, Scheduling: "Armed", WakeAt: Second, Calls: 0, Turns: 0 } &&
                d.Sessions == 0 && i.TurnId == 0);

        await At(app, Second);
        var thought = Capture("think", Second, new { TargetTicks = Second }, new { NowTicks = app.Now.Ticks },
            "只调用 read-cue 和 judge-work，形成一个待审意图，工作台仍未启动。",
            (m, d, i) => packages is [var read, var judge] &&
                read is { Id: "read-cue", Output: "cue", Value: "报告草稿已就绪", Inputs.Count: 1 } &&
                read.Inputs.GetValueOrDefault("observation") == "Level:80" &&
                judge is { Id: "judge-work", Output: "decision", Value: "开始撰写", Inputs.Count: 1 } &&
                judge.Inputs.GetValueOrDefault("cue") == read.Value &&
                m is { Turns: 1, Calls: 2, Spent: 2, Pending: 0, WakeAt: null, LastStatus: "Resolved",
                    LastSubject: "report", LastConclusion: "开始撰写", ActivityId: 0 } &&
                i is { TurnId: 1, Subject: "report", Conclusion: "开始撰写", ExpiresAt: 60 * Second } && d.Sessions == 0);

        // 4. 先用错误许可验证拒绝不消耗待审意图。随后只替换许可引用，保持原问题号。
        var invalid = new { thought.Intent.TurnId, DecisionRef = "unknown" };
        var denied = await Run<Receipt>(app, "decider.approve", invalid);
        Capture("denied", Second, invalid, denied, "无效许可被拒绝，原意图保留，未创建活动。",
            (m, d, i) => denied is { Accepted: false, Code: "DecisionDenied" } && i == thought.Intent &&
                m.ActivityId == 0 && d == thought.Desk);

        var permit = new { thought.Intent.TurnId, DecisionRef = "license" };
        var accepted = await Run<Receipt>(app, "decider.approve", permit);
        Capture("approved", Second, permit, accepted, "有效许可获接纳，意图已交付，活动处于 Ready。",
            (m, d, i) => accepted is { Accepted: true, ActivityId: > 0 } && m.ActivityId == accepted.ActivityId &&
                m.ActivityPhase == "Ready" && i.TurnId == 0 && d == new Production(0, 0, 0));

        // 5. 完整工作五秒后原样重放已批准的请求，核对回执相等并排除第二个业务会话。
        await At(app, 6 * Second);
        var working = Capture("working", 6 * Second, new { TargetTicks = 6 * Second }, new { NowTicks = app.Now.Ticks },
            "唯一会话获得 80 点投入，累计工作 5 秒。",
            (m, d, i) => m.ActivityId == accepted.ActivityId && m.ActivityPhase == "Running" &&
                d is { Sessions: 1, Points: 80, ActiveTicks: 5 * Second } && i.TurnId == 0);
        var replay = await Run<Receipt>(app, "decider.approve", permit);
        Capture("replay", 6 * Second, permit, replay, "原许可重放得到相同回执，会话、投入和进度不变。",
            (m, d, i) => replay == accepted && m == working.Mind && d == working.Desk && i == working.Intent);

        // 6. 身体插件在同一事务中先重算资源再发保护信号。这里只观测提交后的状态，不虚构中间快照。
        var protection = await Run<SenseAck>(app, "body.injury");
        var injured = Capture("injury", 6 * Second, new { Command = "body.injury" }, protection,
            "重伤后投入归零，原活动等待资源，保护计数加一，未启动新思考。",
            (m, d, i) => protection.Status == "Applied" && m.ActivityId == accepted.ActivityId &&
                m is { Received: 2, Protected: 1, Turns: 1, Calls: 2, ActivityPhase: "Waiting", Pending: 0 } &&
                d == working.Desk with { Points = 0 } && i.TurnId == 0);

        // 7. 实际跨过十秒后再次查询，确认进度停在五秒，不能仅凭受伤当刻的零投入推断。
        await At(app, 16 * Second);
        Capture("verify", 16 * Second, new { TargetTicks = 16 * Second }, new { NowTicks = app.Now.Ticks },
            "继续推进 10 秒，活动仍在等待，累计工作仍为 5 秒，没有新增包调用。",
            (m, d, i) => m.ActivityId == injured.Mind.ActivityId &&
                m is { ActivityPhase: "Waiting", Received: 2, Protected: 1, Turns: 1, Calls: 2, Pending: 0, WakeAt: null } &&
                d == injured.Desk && d is { Sessions: 1, Points: 0, ActiveTicks: 5 * Second } && i.TurnId == 0);
        return new(steps.Count == 9 && steps.All(step => step.Passed), steps, packages, unused);
    }
}
