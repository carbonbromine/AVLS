// ============================================================================
// 模块分层：Sample - 统一应用入口（Avls.LifeCorePrototype）
// 文件职责：运行活动、健康、职业、通勤、异步模型和七日演示，核对实际结算。
// ============================================================================

using Avls.Framework;
using Avls.Life.Health;
using Avls.Life.Work;
using Avls.LifeCorePrototype;

// 各场景只与被授权的客户端交互。脚本遇到异常回执直接失败，不把错误折叠成默认输出。
static T Read<T>(CapabilityClient client, string name) where T : class =>
    client.Query(new(name)).Result.ReadAs<T>() ?? throw new InvalidOperationException($"读取 {name} 失败。");

static void Expect(CallStatus status, CallStatus expected = CallStatus.Committed)
{
    if (status != expected) throw new InvalidOperationException($"期望 {expected}，实际 {status}。");
}

var start = LifeScenarios.Start;
await using (var app = await LifeScenarios.ActivitiesAsync(sports: true))
{
    var audit = app.Client("audit");
    Expect((await app.AdvanceToAsync(start + TimeSpan.FromHours(1))).Status, CallStatus.Succeeded);
    var health = Read<InjuryStatus>(audit, "health.inspect");
    var plan = Read<Plan>(audit, "attention.inspect");
    var work = Read<List<ActivityEntry>>(audit, "behavior.inspect").Single();
    Expect((await app.Client("events").ExecuteAsync(new("sports.fatigue"))).Status);
    var next = Read<Plan>(audit, "attention.inspect");
    var report = Read<MindReport>(audit, "mind.inspect");
    Console.WriteLine($"[L01-L05] Health={health.Health:F1}, Capacity={plan.EffectiveCapacity}->{next.EffectiveCapacity}, " +
        $"Progress={work.Progress:F1}, Mode={work.Mode}, Requests={report.Requests.Count}");
}

await using (var app = await LifeScenarios.HealthAsync())
{
    var model = app.Client("llm");
    var emergency = app.Client("emergency");
    static bool Icu(CapabilityClient client) => client.Discover().Any(c => c.Name == "health.request_icu");
    Expect((await app.AdvanceToAsync(start + TimeSpan.FromMinutes(5))).Status, CallStatus.Succeeded);
    bool before = Icu(model), rescue = Icu(emergency);
    Expect((await emergency.ExecuteAsync(new("health.confirm_diagnosis"))).Status);
    bool confirmed = Icu(model);
    Expect((await model.ExecuteAsync(new("health.request_icu"))).Status);
    Expect((await app.AdvanceToAsync(start + TimeSpan.FromMinutes(12))).Status, CallStatus.Succeeded);
    Console.WriteLine($"[Case A] Visible={before}, Emergency={rescue}, Confirmed={confirmed}, Recovered={Icu(model)}, " +
        $"Progress={Read<WorkReport>(app.Client("audit"), "work.get_status").Progress}");
}

await using (var app = await LifeScenarios.CareerAsync())
{
    var model = app.Client("llm");
    Expect((await model.ExecuteAsync(new("work.accept_job"), new { targetProfession = "Writer" })).Status);
    Expect((await app.Client("planner").ScheduleAsync("work.write_novel", start + TimeSpan.FromHours(1),
        new { chapterTitle = "Ch1" })).Status, CallStatus.Accepted);
    Expect((await app.AdvanceToAsync(start + TimeSpan.FromMinutes(30))).Status, CallStatus.Succeeded);
    Expect((await model.ExecuteAsync(new("work.resign"))).Status);
    var end = await app.AdvanceToAsync(start + TimeSpan.FromHours(1));
    Expect(end.Status, CallStatus.Succeeded);
    Console.WriteLine($"[Case B] Profession={Read<WorkPendingTasksView>(model, "work.get_pending_tasks").Profession}, " +
        $"Consumed={end.Commits.Count(c => c.Source == "RejectionSettlement")}");
}

await using (var app = await LifeScenarios.JourneyAsync(new FishingPlugin()))
{
    var events = app.Client("events");
    var model = app.Client("llm");
    var audit = app.Client("audit");
    Expect((await events.ScheduleAsync("world.road_closure", start + TimeSpan.FromMinutes(2))).Status, CallStatus.Accepted);
    Expect((await events.ScheduleAsync("work.deadline", start + TimeSpan.FromMinutes(7))).Status, CallStatus.Accepted);
    Expect((await events.ScheduleAsync("world.close_stop", start + TimeSpan.FromMinutes(8))).Status, CallStatus.Accepted);
    Expect((await app.AdvanceToAsync(start + TimeSpan.FromMinutes(9))).Status, CallStatus.Succeeded);
    var stale = await new ScriptedLlmAdapter(model).DecideAsync(1, 1, "late", "travel.request_exit_at", "StopA");
    Expect(stale.Status, CallStatus.Rejected);
    Expect((await app.AdvanceToAsync(start + TimeSpan.FromMinutes(25))).Status, CallStatus.Succeeded);
    Expect((await model.ExecuteAsync(new("fishing.arrive_at_river"))).Status);
    var catchResult = await model.ExecuteAsync(new("fishing.cast_line"));
    Expect(catchResult.Status);
    Console.WriteLine($"[Case C] Stale={stale.Status}, Location={Read<RouteView>(model, "travel.get_route_status").Location}, " +
        $"Health={Read<HealthReport>(audit, "health.inspect").HealthValue:F1}, Paused={Read<WorkReport>(model, "work.get_status").IsPaused}, " +
        $"Catch={catchResult.Result.GetProperty("fishCaught").GetInt32()}");
}

await using (var app = await LifeScenarios.HealthAsync(fast: true))
{
    var model = app.Client("llm");
    var tool = model.Discover().Single(c => c.Name == "work.write_novel");
    var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
    async Task<CallStatus> ThinkAsync() => (await model.ExecuteAsync(new(await response.Task))).Status;
    var pending = ThinkAsync();
    Expect((await app.Client("events").ScheduleAsync("work.checkpoint", start + TimeSpan.FromMinutes(1))).Status, CallStatus.Accepted);
    var advance = await app.AdvanceToAsync(start + TimeSpan.FromMinutes(2));
    Expect(advance.Status, CallStatus.Succeeded);
    var severeAt = advance.Commits.Single(c => c.Now == start + TimeSpan.FromSeconds(90) && c.Source == "TimeBoundary").Now;
    if (pending.IsCompleted) throw new InvalidOperationException("模拟响应不应已完成。");
    response.SetResult(tool.Name);
    Expect(await pending, CallStatus.Rejected);
    var work = Read<WorkReport>(model, "work.get_status");
    Console.WriteLine($"[R4] Checkpoint={TimeSpan.FromTicks(work.Checkpoints.Single())}, Severe={severeAt}, Progress={work.Progress:F1}, " +
        $"Paused={work.IsPaused}, Now={app.Now}, LateTool=Rejected");
}

Console.WriteLine($"[L07] {await SevenDaySimulation.RunAsync()}");

// 模型只拿到两个动作。以下推进、审计和控制权始终由受信宿主持有。
await using (var day = await ContinuousLife.CreateAsync())
{
    var app = day.Runtime;
    var model = day.Model;
    async Task Choose(int minute, string action)
    {
        Expect((await app.AdvanceToAsync(start + TimeSpan.FromMinutes(minute))).Status, CallStatus.Succeeded);
        var view = model.Observe() ?? throw new InvalidOperationException("主观观察不可用。");
        if (await model.SubmitAsync(new(view.Turn, $"k{minute}", action, view.Target)) != "已接收")
            throw new InvalidOperationException("模型会话无法送达。");
    }
    await Choose(0, "write");
    await Choose(10, "move");
    await Choose(27, "read");
    await Choose(60, "write");
    Expect((await app.AdvanceToAsync(start + TimeSpan.FromDays(8))).Status, CallStatus.Succeeded);
    var audit = app.Client("audit");
    var routine = Read<RoutineState>(audit, "routine.inspect");
    var decisions = Read<DecisionLog>(audit, "mind.inspect");
    if (decisions.Charges != 4 || routine.Sleeps != 8 || routine.Meals != 24 || routine.Rests != 24)
        throw new InvalidOperationException("连续八日场景结算不符。");
    Console.WriteLine($"[R4.1] Decisions={decisions.Charges}, Meals={routine.Meals}, Rests={routine.Rests}, Sleeps={routine.Sleeps}");
}
