// ============================================================================
// 模块分层：Test / Mind 集成验收（IntegrationTests）
// 文件职责：驱动 F01–F13 的权限、回滚、恢复、许可、重伤与容量反例，串行收集 K、O 组观测。
// ============================================================================

using System.Text.Encodings.Web;
using System.Text.Json;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind.Framework;
using Avls.Life.Mind.Perception;
using Avls.Life.Mind.Planning;
using Avls.Life.Mind.Runtime;

namespace IntegrationTests;

/// <summary>集成程序的一项独立验收，编号与诊断在输出文件中保持关联。</summary>
/// <param name="Id">验收编号，场景意外中断时为失败场景名。</param>
/// <param name="Passed">仅当本次观测满足本条全部条件时为真。</param>
/// <param name="Detail">包含原始观测或异常消息的诊断说明。</param>
internal sealed record CheckResult(string Id, bool Passed, string Detail);

internal static class Program
{
    /// <summary>执行真实 Framework 集成验收并将结果写到标准输出和可选文件。</summary>
    /// <param name="args">常规验收可给出结果路径。使用 <c>--flow 文件路径</c> 独立导出重伤场景。</param>
    /// <returns>全部通过返回零，存在任一失败记录时返回一。</returns>
    public static async Task<int> Main(string[] args)
    {
        if (args is ["--motivation-load", var loadFile])
        {
            var load = await IntegrationCases.MotivationLoadAsync();
            var file = Path.GetFullPath(loadFile);
            Directory.CreateDirectory(Path.GetDirectoryName(file) ?? Environment.CurrentDirectory);
            var text = JsonSerializer.Serialize(load, new JsonSerializerOptions { WriteIndented = true });
            Console.WriteLine(text);
            await File.WriteAllTextAsync(file, text);
            return load.Passed ? 0 : 1;
        }
        if (args is ["--motivation", var destination])
        {
            var trace = await IntegrationCases.MotivationAsync();
            var file = Path.GetFullPath(destination);
            Directory.CreateDirectory(Path.GetDirectoryName(file) ?? Environment.CurrentDirectory);
            await File.WriteAllTextAsync(file, JsonSerializer.Serialize(trace, new JsonSerializerOptions
            {
                WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }));
            foreach (var scenario in trace.Scenarios)
            {
                Console.WriteLine($"{scenario.Name} {scenario.Checks.Count(c => c.Passed)}/{scenario.Checks.Length}");
                foreach (var failure in scenario.Checks.Where(c => !c.Passed)) Console.Error.WriteLine(failure.Label);
            }
            return trace.Passed ? 0 : 1;
        }

        // 演示单独运行，不向既有十九项断言及其行为基线追加记录。
        if (args is ["--flow", ..])
        {
            if (args.Length != 2 || string.IsNullOrWhiteSpace(args[1]))
            {
                Console.Error.WriteLine("用法：Integration --flow 输出文件.json");
                return 2;
            }
            var flow = await IntegrationCases.RunWorkInjuryFlowAsync();
            var path = Path.GetFullPath(args[1]);
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? Directory.GetCurrentDirectory());
            await File.WriteAllTextAsync(path, JsonSerializer.Serialize(flow, new JsonSerializerOptions
            {
                WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
            }));
            foreach (var step in flow.Steps)
                Console.WriteLine($"{TimeSpan.FromTicks(step.AtTicks).TotalSeconds,2} 秒  " +
                    $"[{(step.Passed ? "通过" : "失败")}] {step.Check}");
            Console.WriteLine($"重伤流程 {flow.Steps.Count(s => s.Passed)}/{flow.Steps.Count} 步通过，记录见 {path}");
            return flow.Passed ? 0 : 1;
        }

        // 1. 一轮验收只持有自己的记录，在全部异步场景收束后统一序列化。
        var results = new List<CheckResult>();
        await IntegrationCases.RunAsync((id, passed, detail) => results.Add(new(id, passed, detail)));
        var output = JsonSerializer.Serialize(results, new JsonSerializerOptions
        {
            WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        // 2. 文件与标准输出使用同一序列化结果，退出码保留场景异常对应的失败。
        Console.WriteLine(output);
        if (args.Length > 0) await File.WriteAllTextAsync(args[0], output);
        return results.All(r => r.Passed) ? 0 : 1;
    }
}

/// <summary>为控制台和测试宿主提供同一套真实框架验收场景。</summary>
/// <remarks>每轮使用独立的断言接收器。每个场景都有自己的角色、能力目录和手动时钟，按顺序释放。</remarks>
public sealed partial class IntegrationCases
{
    // 统一使用绝对模拟刻度，禁止将真实等待时间混入活动进度。
    private const long Second = TimeSpan.TicksPerSecond;
    // 接收器仅存在于当前运行对象中。不同入口或重复运行不能继承之前的结果。
    private readonly Action<string, bool, string> _check;

    private IntegrationCases(Action<string, bool, string> check) => _check = check;

    /// <summary>运行 F01–F13、K01–K04 和 O01–O02，逐项报告观测及失败。</summary>
    /// <param name="check">接收编号、判定和说明的非空回调。场景异常会产生附加失败行。</param>
    /// <returns>所有独立场景及其宿主释放完毕后结束的任务。</returns>
    /// <exception cref="ArgumentNullException">未提供结果接收器。</exception>
    public static Task RunAsync(Action<string, bool, string> check)
    {
        ArgumentNullException.ThrowIfNull(check);
        return new IntegrationCases(check).Execute();
    }

    // 串行提交各组结果，保证文件顺序可复核，互不共享插件状态。
    private async Task Execute()
    {
        await RunCase("事务和排期", Clock);
        await RunCase("队列满载", CapacityTest);
        await RunCase("内在驱动", Quiet);
        await RunCase("动作交接", Activity);
        await RunCase("失效保护", Protection);
        await RunCase("感知脉冲", Pulses);
        await RunCase("满载重试", Backpressure);
        await RunCase("有效期边界", Expiry);
        await RunCase("整日回放", () => DayReplay.RunAsync(_check));
        await RunCase("动态回顾", () => OfferCases.RunAsync(_check));
    }

    // 用单独的失败行保留异常，后续项目仍运行。xUnit 额外校验缺失的编号。
    private async Task RunCase(string name, Func<Task> test)
    {
        try { await test(); }
        catch (Exception e)
        {
            _check(name, false, e.Message);
            Console.Error.WriteLine(e);
        }
    }

    // 通用观察模板无角色可变数据。独立任务或行为批准规则仍按装配参数构建。
    private static readonly Lazy<MindPlugin> Observer = new(() => SensorMind(false, null));

    private static MindPlugin SensorMind(bool withWork, Job[]? jobs)
    {
        // 1. 以固定题型和来源绑定隔离推理内容，只在涉及真实行为时授权重伤来源。
        var reasoner = PlanningReasoner.Single(["observe", "consider"],
            (_, subject, evidence) => subject == "report" ? "开始撰写" : evidence);
        ChannelBinding[] channels = [
            new(new("sensor", "hall", "sound"), "observe", TimeSpan.FromSeconds(3)),
            new(new("sensor", "draft", "report"), "observe", TimeSpan.FromSeconds(1))];
        if (withWork)
            channels = [..channels, new(new("body", "health", "pain", 100, true), "observe", TimeSpan.FromSeconds(1))];
        return new MindPlugin(reasoner, "tester", channels,
            withWork ? new("decider", "report", "开始撰写", "write") : null, jobs);
    }

    private static async Task<AvlsApplication> Start(int limit = 4096, bool withWork = false, Job[]? jobs = null)
    {
        var plugin = !withWork && jobs == null ? Observer.Value : SensorMind(withWork, jobs);
        // 2. 所有场景从零刻度启动，按需补齐行为提供方，避免共享容量或许可。
        var builder = AvlsApplication.CreateBuilder().UseManualClock().StartAt(TimeSpan.Zero)
            .WithRuntimeLimits(maxPendingWork: limit)
            .AddPrincipal("tester").AddPrincipal("visitor").AddPlugin(new Sensor()).AddPlugin(plugin);
        if (withWork)
            builder.AddPlugin(new Decider()).AddPlugin(new Body()).AddPlugin(new Desk())
                .AddPlugin(new ActivityPlugin(["lc.mind"], "decider", "body", [Desk.Action]));
        var app = builder.Build();
        await app.StartAsync();
        return app;
    }

    // 查询返回快照，缺失时保留调用名，避免把默认值当作有效观测。
    private static T Read<T>(AvlsApplication app, string name = "lc.mind.inspect")
    {
        var call = app.Client("tester").Query(new(name));
        if (!call.HasResult) throw new InvalidOperationException($"{name} {call.Status}");
        return call.Result.ReadAs<T>();
    }

    // 只接收已提交命令的结果。业务拒绝码与根事务拒绝属于不同观察层次。
    private static async Task<T> Run<T>(AvlsApplication app, string name, object? args = null)
    {
        var call = await app.Client("tester").ExecuteAsync(new(name), args);
        if (call.Status != CallStatus.Committed || !call.HasResult)
            throw new InvalidOperationException($"{name} {call.Status}");
        return call.Result.ReadAs<T>();
    }

    // 各集成场景统一核对推进状态和到达刻度。推进失败时旧快照也可能看似静默，不能算通过。
    internal static async Task At(AvlsApplication app, long ticks)
    {
        var call = await app.AdvanceToAsync(TimeSpan.FromTicks(ticks));
        if (call.Status != CallStatus.Succeeded || call.Now.Ticks != ticks)
            throw new InvalidOperationException($"推进 {ticks} 时 {call.Status}");
    }

    // 用同一序号和版本构造投递，重放时完整复用原输入。
    private static Task<SenseAck> Push(AvlsApplication app, string channel, long seq = 1,
        string kind = "Level", int value = 80, long end = 60 * Second) =>
        Run<SenseAck>(app, "sensor.push", new SenseEnvelope(channel, new(seq, seq, 0, end, value, kind)));

    private async Task Clock()
    {
        // 1. 外部命令占一个内核位置，另留一个给最近唤醒。先确认越权请求不影响接纳计数。
        await using var app = await Start(2);
        var visit = app.Client("visitor").Query(new("lc.mind.inspect"));
        var forged = await Push(app, "hall", kind: "Hard");
        var low = await Push(app, "hall", value: 10);
        var before = Read<MindView>(app);
        _check("F01", visit.Status == CallStatus.Unauthorized && forged.Status == "Denied" &&
            low.Status == "Applied" && before is { Received: 1, Calls: 0, Pending: 0 },
            $"访客查询 {visit.Status}，普通来源伪报重伤 {forged.Status}，低分变化仅吸收，调用 {before.Calls}");
        // 2. 在已有预约时拒绝新的外层事务，核对原预约和整份监督快照。
        await Push(app, "hall", 2);
        var first = Read<MindView>(app);
        var denied = await app.Client("tester").ExecuteAsync(new("sensor.abort"),
            new SenseEnvelope("draft", new(1, 1, 0, 60 * Second, 80)));
        var restored = Read<MindView>(app);
        _check("F02", denied.Status == CallStatus.Rejected && restored == first && restored.WakeAt == 3 * Second,
            $"外层拒绝 {denied.Status}，原预约 {restored.WakeAt / Second} 秒，整份监督投影一致 {restored == first}");
        // 3. 同一序号可在回滚后重新提交，提交后只允许同参重放。
        var replay = await Push(app, "draft");
        var duplicate = await Push(app, "draft");
        var conflict = await Push(app, "draft", value: 90);
        var current = Read<MindView>(app);
        _check("F03", replay.Status == "Applied" && duplicate == replay && conflict.Status == "Conflict" &&
            current is { Received: 3, Pending: 2, Scheduling: "Armed" } && current.WakeAt == Second,
            $"同号重投 {duplicate.Status}，异参 {conflict.Status}。{current.Pending} 个在办项共享最近唤醒 {current.WakeAt / Second} 秒");
        // 4. 逐次越过两个截止点，验证共享唤醒按到期次序重排并最终撤销。
        await At(app, Second);
        var middle = Read<MindView>(app);
        await At(app, 3 * Second);
        var final = Read<MindView>(app);
        _check("F04", middle is { LastSubject: "report", Calls: 1 } && middle.WakeAt == 3 * Second &&
            final is { LastSubject: "sound", Calls: 2, Turns: 2, Pending: 0, Scheduling: "Idle" },
            $"1 秒时处理 {middle.LastSubject}，3 秒时处理 {final.LastSubject}，共 {final.Calls} 次调用，最终 {final.Scheduling}");
    }

    private async Task CapacityTest()
    {
        // 1. 由测试来源暂时占住唯一槽位，使已接纳事项进入待补排状态。
        await using var app = await Start(1);
        await Run<SenseAck>(app, "sensor.hold");
        var atStart = Read<MindView>(app);
        // 2. 只推进时间，由预测器报告待补排边界，再由协调器恢复预约，无需来源二次投递。
        await At(app, 2 * Second);
        var after = Read<MindView>(app);
        _check("F05", atStart is { Scheduling: "NeedsSchedule", Pending: 1 } &&
            after is { Scheduling: "Idle", Calls: 1, Received: 1 },
            $"占满唯一排期槽后 {atStart.Scheduling}，无重投，容量恢复后共接纳 {after.Received} 条、调用 {after.Calls} 次");
    }

    private async Task Quiet()
    {
        // 1. 让新旧线索与固定预约错开到期，以便区分主动回顾和必要复核。
        await using var app = await Start(jobs: [
            new("Review", "consider", "sketch", "草图|12|20|new", Second, 5 * Second),
            new("Review", "consider", "copy", "草图|12|20|old", 2 * Second, 5 * Second),
            new("Bound", "observe", "appointment", "复核预约", 3 * Second, 5 * Second)]);
        await At(app, Second);
        var first = Read<MindView>(app);
        await At(app, 2 * Second);
        var second = Read<MindView>(app);
        // 2. 继续静默至一小时，主动回顾和固定预约之外不应再有思考。
        await At(app, 3600 * Second);
        var last = Read<MindView>(app);
        _check("F06", first.LastConclusion.Contains("草图") && first.Turns == 1 && second.Turns == 1 &&
            last is { Received: 0, Turns: 2, LastSubject: "appointment", Scheduling: "Idle" },
            $"零输入推进一小时，首题“{first.LastConclusion}”，旧线索不新增，最终共 {last.Turns} 题，状态 {last.Scheduling}");
    }

    private async Task Activity()
    {
        // 1. 先拿到真实意图，用错误的决定引用确认授权失败不启动业务会话。
        await using var app = await Start(withWork: true);
        await Push(app, "draft");
        await At(app, Second);
        var intent = Read<IntentView>(app, "decider.inspect");
        var no = await Run<Receipt>(app, "decider.approve", new { intent.TurnId, decisionRef = "unknown" });
        var before = Read<Production>(app, "desk.stats");
        _check("F07", intent.TurnId == 1 && !no.Accepted && no.Code == "DecisionDenied" && before.Sessions == 0,
            $"收到意图 {intent.TurnId}，无效授权 {no.Code}，工作会话 {before.Sessions}");
        // 2. 通过有效许可工作五秒，再重放原许可排除重复会话。
        var ok = new { intent.TurnId, decisionRef = "license" };
        var start = await Run<Receipt>(app, "decider.approve", ok);
        var accepted = Read<MindView>(app);
        await At(app, 6 * Second);
        var duplicate = await Run<Receipt>(app, "decider.approve", ok);
        var active = Read<Production>(app, "desk.stats");
        _check("F08", start.Accepted && start == duplicate && accepted.ActivityPhase == "Ready" &&
            active is { Sessions: 1, Points: 80 } && active.ActiveTicks == 5 * Second,
            $"接纳时 {accepted.ActivityPhase}。授权重放后仍为 {active.Sessions} 个会话，获 {active.Points} 点投入，工作 {active.ActiveTicks / Second} 秒");
        // 3. 在重伤同一根事务结束时读取投入，再跨十秒确认业务进度冻结。
        await Run<SenseAck>(app, "body.injury");
        var now = Read<Production>(app, "desk.stats");
        var injured = Read<MindView>(app);
        await At(app, 16 * Second);
        var later = Read<Production>(app, "desk.stats");
        _check("F09", now.Points == 0 && injured.Protected == 1 && later.ActiveTicks == active.ActiveTicks &&
            injured.ActivityPhase == "Waiting" && injured.Turns == 1 && later.Sessions == 1,
            $"重伤同根投入 {active.Points} → {now.Points}，活动阶段 {injured.ActivityPhase}。再过 10 秒累计工作仍为 {later.ActiveTicks / Second} 秒，认知总计 {injured.Turns} 题");
    }

    private async Task Protection()
    {
        // 1. 取得尚未获批的意图编号，保留给迟到审批。
        await using var app = await Start(withWork: true);
        await Push(app, "draft");
        await At(app, Second);
        var old = Read<MindView>(app);
        // 2. 先触发保护，再持旧编号申请，不能重新交付活动。
        await Run<SenseAck>(app, "body.injury");
        var stale = await Run<Receipt>(app, "decider.approve", new { turnId = old.IntentId, decisionRef = "license" });
        var view = Read<MindView>(app);
        _check("F10", old.IntentId > 0 && view.IntentId == 0 && view.ActivityId == 0 && stale.Code == "Stale",
            $"重伤前待审意图 {old.IntentId}，失效后迟到许可 {stale.Code}，已交付活动编号 {view.ActivityId}");
    }

    private async Task Pulses()
    {
        await using var app = await Start();
        // 1. 两个短脉冲后立即恢复安静，区分瞬时事实与可覆盖的当前状态。
        await Push(app, "hall", 1, "Pulse", 71);
        await Push(app, "hall", 2, "Pulse", 78);
        await Push(app, "hall", 3, "Fast", 0);
        // 2. 在到期刻度与下一刻度分别读取，检查派发顺序及剩余数量。
        await At(app, 3 * Second);
        var first = Read<MindView>(app);
        await At(app, 3 * Second + 1);
        var next = Read<MindView>(app);
        _check("F11", first.Turns == 1 && next.Turns == 2 && first.LastConclusion == "Pulse:71" &&
            next.LastConclusion == "Pulse:78" && next.Pending == 0,
            $"两个短脉冲后恢复安静，前后两次派发依次保留 {first.LastConclusion}、{next.LastConclusion}");
    }

    private async Task Backpressure()
    {
        await using var app = await Start();
        // 1. 填满普通队列后继续提交，忙碌回执不能推进版本或覆盖未消费事实。
        for (int i = 1; i <= Scheduler.MaxOrdinary; ++i)
            await Push(app, "hall", i, "Pulse", 60 + i);
        var full = Read<MindView>(app);
        var busy = await Push(app, "hall", 17, "Pulse");
        var after = Read<MindView>(app);
        // 2. 到期释放容量后重试原编号，最终按入队和消费总数排除漏投。
        await At(app, 3 * Second);
        var retry = await Push(app, "hall", 17, "Pulse");
        await At(app, 7 * Second);
        var final = Read<MindView>(app);
        _check("F12", full == after && busy.Status == "Busy" && retry.Status == "Applied" &&
            final is { Turns: 17, Received: 17, Dropped: 0, Pending: 0 },
            $"排满 {full.Pending} 项后第 17 条收到 {busy.Status}，释放后原号重投 {retry.Status}，合计 {final.Turns} 题");
    }

    private async Task Expiry()
    {
        await using var app = await Start(withWork: true);
        // 1. 让意图先在有效期内生成，避免将未生成误判为超期失效。
        await Push(app, "draft", end: 2 * Second);
        await At(app, Second);
        var valid = Read<MindView>(app);
        // 2. 在截止刻度本身提交许可，验证半开有效区间的右边界。
        await At(app, 2 * Second);
        var result = await Run<Receipt>(app, "decider.approve", new { turnId = valid.IntentId, decisionRef = "license" });
        var after = Read<MindView>(app);
        _check("F13", valid.IntentId > 0 && result.Code == "Stale" && after is { IntentId: 0, ActivityId: 0 },
            $"第 1 秒产生意图，第 2 秒恰逢截止，许可返回 {result.Code}，未提交活动");
    }
}
