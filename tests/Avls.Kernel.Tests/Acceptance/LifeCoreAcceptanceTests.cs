// ============================================================================
// 模块分层：Test - 原型应用回归（Avls.Kernel.Tests.Acceptance）
// 文件职责：验证活动生命周期、同步容量调整与模型超时，只经框架能力调用。
// ============================================================================

using System.Text.Json;
using Avls.Kernel.Runtime.Execution;
using Avls.LifeCorePrototype;
using Avls.Framework;

namespace Avls.Kernel.Tests.Acceptance;

/// <summary>经授权的只读观察，不在验收侧绕开状态所有者。</summary>
internal static class Observe
{
    internal static T Read<T>(this CapabilityClient client, string name) where T : class
    {
        var receipt = client.Query(new(name));
        Assert.Equal(CallStatus.Succeeded, receipt.Status);
        Assert.True(receipt.HasResult);
        return Assert.IsType<T>(receipt.Result.ReadAs<T>());
    }

    internal static async Task<AdvanceResult> Reach(this AvlsApplication app, int minutes)
    {
        var target = LifeScenarios.Start + TimeSpan.FromMinutes(minutes);
        var advance = await app.AdvanceToAsync(target);
        Assert.Equal(CallStatus.Succeeded, advance.Status);
        Assert.Equal(target, advance.Now);
        Assert.Equal(target, app.Now);
        return advance;
    }

    internal static async Task<CallResult<JsonElement>> Run(this CapabilityClient client, string name, object? args = null)
    {
        var receipt = await client.ExecuteAsync(new(name), args);
        Assert.Equal(CallStatus.Committed, receipt.Status);
        Assert.True(receipt.HasResult);
        return receipt;
    }
}

/// <summary>原 L01–L05 行为回归，新增 L07 在框架层的独立七日负载。</summary>
public sealed class LifeCoreAcceptanceTests
{
    private static ActivityEntry Activity(CapabilityClient audit, string id) =>
        audit.Read<List<ActivityEntry>>("behavior.inspect").Single(e => e.Definition.Id == id);

    private static async Task Stimulate(AvlsApplication app, double severity, int minutes, string summary) =>
        await app.Client("events").Run("mind.stimulus", new { source = "sensor", severity, summary, minutes });

    private static void CheckSevere(CapabilityClient audit, double expectedProgress)
    {
        Assert.Equal(new InjuryStatus(30, true), audit.Read<InjuryStatus>("health.inspect"));
        Assert.Equal(40, audit.Read<Plan>("attention.inspect").EffectiveCapacity, 6);
        var work = Activity(audit, "work");
        Assert.Equal(expectedProgress, work.Progress, 6);
        Assert.Equal(ActivityMode.Paused, work.Mode);
        Assert.Equal(0, work.Allocated, 6);
        var mind = audit.Read<MindReport>("mind.inspect");
        Assert.Single(mind.Stimuli);
        Assert.Equal(CognitiveRequestStatus.Pending, Assert.Single(mind.Requests).Status);
    }

    /// <summary>L01 验证预测和突发损伤复用相同的同步容量与认知流程，进度不倒算。</summary>
    /// <returns>两个独立实例的异步验收任务。</returns>
    [Fact]
    public async Task L01_PredictedAndExternalInjury_ShouldUseSameLcContractWithoutBackCalculation()
    {
        await using var predicted = await LifeScenarios.ActivitiesAsync();
        await using var external = await LifeScenarios.ActivitiesAsync();
        await predicted.Reach(50);
        var audit = predicted.Client("audit");
        CheckSevere(audit, 50);
        await predicted.Reach(60);
        Assert.Equal(50, Activity(audit, "work").Progress, 6);
        Assert.Equal(CognitiveRequestStatus.TimedOutFallback, audit.Read<MindReport>("mind.inspect").Requests[0].Status);
        var receipt = await external.Client("events").Run("health.injure", new { amount = 50 });
        Assert.Equal(LifeScenarios.Start, receipt.Now);
        CheckSevere(external.Client("audit"), 0);
    }

    /// <summary>L02 验证独立扩展的疲劳影响与健康容量影响叠加，不改动既有活动分配逻辑。</summary>
    /// <returns>完成两次计划核验的任务。</returns>
    [Fact]
    public async Task L02_AddSportsPluginAndMergeDualCapacityEffects_ShouldNotModifyCoreBranches()
    {
        await using var app = await LifeScenarios.ActivitiesAsync(sports: true);
        var audit = app.Client("audit");
        await app.Client("events").Run("sports.fatigue");
        Assert.Equal(85, audit.Read<Plan>("attention.inspect").EffectiveCapacity, 6);
        Assert.Equal(ActivityMode.Active, Activity(audit, "work").Mode);
        Assert.Equal(ActivityMode.Paused, Activity(audit, "sports").Mode);
        await app.Reach(50);
        var plan = audit.Read<Plan>("attention.inspect");
        Assert.Equal(25, plan.EffectiveCapacity, 6);
        Assert.Equal(-15, plan.Effects.Single(e => e.Key == "sports.fatigue").Capacity, 6);
        Assert.Equal(-60, plan.Effects.Single(e => e.Key == "health.severe_injury").Capacity, 6);
        Assert.Equal(ActivityMode.Paused, Activity(audit, "work").Mode);
        Assert.Equal(ActivityMode.Active, Activity(audit, "sports").Mode);
        Assert.True(plan.Allocations.Sum(s => s.Amount) <= plan.EffectiveCapacity);
    }

    /// <summary>L03 验证资源不足降级、强刺激及零认知容量下的立即兜底。</summary>
    /// <returns>覆盖三种初始容量的任务。</returns>
    [Fact]
    public async Task L03_ShortagePlanSufficientResourceSevereStimulusAndZeroCognitiveCapacity_ShouldBehaveDeterministically()
    {
        await using var shortage = await LifeScenarios.ActivitiesAsync(capacity: 60,
            activities: [new("work", 1, 80, 40), new("music", 2, 30, 10)]);
        var audit = shortage.Client("audit");
        Assert.Equal(ActivityMode.Degraded, Activity(audit, "work").Mode);
        Assert.Equal(60, Activity(audit, "work").Allocated, 6);
        Assert.Equal(ActivityMode.Paused, Activity(audit, "music").Mode);
        Assert.Equal(60, audit.Read<Plan>("attention.inspect").Allocations.Sum(s => s.Amount), 6);

        await using var enough = await LifeScenarios.ActivitiesAsync();
        await Stimulate(enough, 0.9, 10, "Fire alarm");
        var enoughAudit = enough.Client("audit");
        Assert.Equal(ActivityMode.Active, Activity(enoughAudit, "work").Mode);
        var mind = enoughAudit.Read<MindReport>("mind.inspect");
        Assert.Single(mind.Stimuli);
        Assert.Equal(CognitiveRequestStatus.Pending, Assert.Single(mind.Requests).Status);

        await using var zero = await LifeScenarios.ActivitiesAsync(cognitive: 0);
        await Stimulate(zero, 0.95, 10, "Severe shock");
        var fallback = zero.Client("audit").Read<MindReport>("mind.inspect");
        Assert.Equal(CognitiveRequestStatus.DeterministicIncapableHandled, Assert.Single(fallback.Requests).Status);
        Assert.Equal(1, fallback.IncapableFallbackCount);
        Assert.Equal(0, zero.PendingWorkCount);
        Assert.Single((await zero.Reach(11)).Commits);
    }

    /// <summary>L04 覆盖并行活动、降级、自然完成、手动暂停、插入同优先级活动及恢复。</summary>
    /// <returns>完整生命周期检查任务。</returns>
    [Fact]
    public async Task L04_ParallelWorkAndMusicLifecycle_ShouldStayConsistentAndKernelHasZeroActivityTypes()
    {
        Assert.DoesNotContain(typeof(KernelRuntime).Assembly.GetTypes(), t => t.Name.Contains("Activity", StringComparison.Ordinal));
        await using var app = await LifeScenarios.ActivitiesAsync(initialHealth: 100,
            activities: [new("work", 1, 80, 40), new("music", 2, 20, 10, Target: 10)]);
        var audit = app.Client("audit");
        var events = app.Client("events");
        await app.Reach(5);
        Assert.Equal(5, Activity(audit, "work").Progress, 6);
        Assert.Equal(5, Activity(audit, "music").Progress, 6);
        await events.Run("attention.apply", new { key = "mild.distraction", delta = -10, cognition = 0 });
        Assert.Equal(ActivityMode.Active, Activity(audit, "work").Mode);
        Assert.Equal(ActivityMode.Degraded, Activity(audit, "music").Mode);
        Assert.Equal(10, Activity(audit, "music").Allocated, 6);
        await app.Reach(15);
        Assert.Equal(ActivityMode.Completed, Activity(audit, "music").Mode);
        Assert.Equal(10, Activity(audit, "music").Progress, 6);
        Assert.Equal(0, Activity(audit, "music").Allocated, 6);
        Assert.Equal(15, Activity(audit, "work").Progress, 6);
        await events.Run("behavior.pause", new { id = "work" });
        Assert.Equal(ActivityMode.Paused, Activity(audit, "work").Mode);
        await events.Run("attention.apply", new { key = "mild.distraction", delta = 0, cognition = 0 });
        await events.Run("behavior.register", new { definition = new ActivityDefinition("reading", 1, 50, 20) });
        Assert.Equal(ActivityMode.Active, Activity(audit, "reading").Mode);
        Assert.Equal(ActivityMode.Paused, Activity(audit, "work").Mode);
        var share = audit.Read<Plan>("attention.inspect").Allocations.Single(s => s.Id == "reading");
        Assert.Equal(50, share.Amount, 6);
        Assert.Equal(share.Amount, Activity(audit, "reading").Allocated, 6);
        await events.Run("behavior.resume", new { id = "work" });
        var work = Activity(audit, "work");
        Assert.Equal(ActivityMode.Active, Activity(audit, "reading").Mode);
        Assert.Equal(ActivityMode.Degraded, work.Mode);
        Assert.False(work.ExplicitPause);
        Assert.Equal(50, work.Allocated, 6);
        var final = audit.Read<Plan>("attention.inspect");
        Assert.Equal(50, final.Allocations.Single(s => s.Id == "work").Amount, 6);
        Assert.Equal(50, final.Allocations.Single(s => s.Id == "reading").Amount, 6);
        Assert.True(final.Allocations.Sum(s => s.Amount) <= final.EffectiveCapacity);
    }

    /// <summary>L05 使用显式等待门验证世界可推进、重复响应幂等、超时和过时代次拒绝。</summary>
    /// <returns>结束时不存在后台模型任务。</returns>
    [Fact]
    public async Task L05_SimulatedExternalAsyncLlm_ShouldNotBlockWorldAndHandleIdempotencyTimeoutAndStaleGeneration()
    {
        Assert.DoesNotContain(typeof(KernelRuntime).Assembly.GetReferencedAssemblies(),
            a => a.Name?.Contains("OpenAI", StringComparison.OrdinalIgnoreCase) == true);
        await using var app = await LifeScenarios.ActivitiesAsync(initialHealth: 100);
        var model = app.Client("llm");
        var audit = app.Client("audit");
        var gate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        Task<CallResult<JsonElement>> Respond(int id, string action) =>
            model.ExecuteAsync(new("mind.respond"), new { id, generation = 1, key = $"llm-key-{id}", action });
        async Task<CallResult<JsonElement>> WaitAsync() => await Respond(1, await gate.Task);

        await Stimulate(app, 0.85, 10, "Need advice #1");
        var pending = WaitAsync();
        await app.Reach(5);
        Assert.False(pending.IsCompleted);
        gate.SetResult("pause:work");
        var first = await pending;
        Assert.Equal(CallStatus.Committed, first.Status);
        Assert.Equal("applied:pause:work", first.Result.GetString());
        Assert.Equal(ActivityMode.Paused, Activity(audit, "work").Mode);
        var duplicate = await Respond(1, "pause:work");
        Assert.Equal(CallStatus.Committed, duplicate.Status);
        Assert.Equal("duplicate-idempotent", duplicate.Result.GetString());
        await Stimulate(app, 0.9, 5, "Need advice #2");
        await app.Reach(11);
        var report = audit.Read<MindReport>("mind.inspect");
        Assert.Equal(CognitiveRequestStatus.TimedOutFallback, report.Requests[1].Status);
        Assert.Equal(1, report.FallbackCount);
        var late = await Respond(2, "ack");
        Assert.Equal(CallStatus.Rejected, late.Status);
        Assert.Equal("request-expired", late.Code);
        await Stimulate(app, 0.95, 10, "Need advice #3");
        await app.Client("events").Run("mind.advance_generation");
        var stale = await Respond(3, "ack");
        Assert.Equal(CallStatus.Rejected, stale.Status);
        Assert.Equal("stale-generation", stale.Code);
        Assert.Equal(CognitiveRequestStatus.Pending, audit.Read<MindReport>("mind.inspect").Requests[2].Status);
    }

    /// <summary>L07 框架经过四百余次排期和重预测，所有事件计数与独立日历一致。</summary>
    /// <returns>七日仿真任务。</returns>
    [Fact]
    public async Task L07_FrameworkWeek_PreservesScheduledEventsAndPredictions()
    {
        var result = await SevenDaySimulation.RunAsync();
        Assert.Equal(70, result.Seconds);
        Assert.Equal(168, result.Minutes);
        Assert.Equal(161, result.Hours);
        Assert.Equal(7, result.Days);
        Assert.Equal(8 + 6 * 9, result.Recharges);
    }
}
