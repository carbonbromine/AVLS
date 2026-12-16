// ============================================================================
// 模块分层：Test - 领域验收（Avls.Kernel.Tests.Acceptance）
// 文件职责：保留 R31-L01 至 L04 语义，覆盖多程序集装配、真实时间线与过期能力。
// ============================================================================

using System.Reflection;
using System.Text.Json;
using Avls.Life.Attention;
using Avls.Life.Health;
using Avls.Life.Perception;
using Avls.Life.Work;
using Avls.LifeCorePrototype;
using Avls.Framework;

namespace Avls.Kernel.Tests.Acceptance;

/// <summary>保留 Case A/B/C 和钓鱼扩展的状态与授权反例，并加入四程序集端到端故事。</summary>
public sealed class R31DomainCasesAcceptanceTests
{
    private static TimeSpan At(int minutes) => LifeScenarios.Start + TimeSpan.FromMinutes(minutes);
    private static string[] Names(CapabilityClient client) => client.Discover().Select(c => c.Name).ToArray();
    private static (int Commands, int Queries, int Exports) Counts(AvlsApplication app) =>
        (app.TransactionDefinitionCount, app.QueryDefinitionCount, app.ExportCount);

    /// <summary>检查私有回调、主体可用性、事务内再判定、回滚与过期工具。</summary>
    /// <returns>完整的诊断与恢复路径。</returns>
    [Fact]
    public async Task R31_L01_CaseA_HealthPrivateCallbacksDynamicIcuLeakedHandlesAndSameRootRollback_ShouldPass()
    {
        await using var app = await LifeScenarios.HealthAsync();
        var initial = Counts(app);
        var model = app.Client("llm");
        var emergency = app.Client("emergency");
        var audit = app.Client("audit");
        var events = app.Client("events");
        var initialRevision = app.Revision;
        var names = Names(model);
        Assert.Contains("health.take_medicine", names);
        Assert.Contains("health.get_known_conditions", names);
        Assert.DoesNotContain("health.request_icu", names);
        Assert.DoesNotContain("health.go_to_hospital", names);
        Assert.DoesNotContain("attention.apply_capacity_effect", names);
        Assert.DoesNotContain(names, n => n.Contains("serious") || n.Contains("recover") || n.Contains("expire"));
        Assert.False(model.Read<KnownConditions>("health.get_known_conditions").KnownSevere);
        Assert.Equal(initialRevision, app.Revision);
        Assert.Equal("work.probe", Assert.Single(Names(app.Client("probe"))));
        Assert.Equal(CallStatus.Rejected, (await app.Client("probe").ScheduleAsync("health.expire_medicine", At(1))).Status);
        Assert.Equal(0, app.PendingWorkCount);

        var advance = await app.Reach(5);
        Assert.Equal("TimeBoundary", Assert.Single(advance.Commits).Source);
        var sick = audit.Read<HealthReport>("health.inspect");
        Assert.Equal(50, sick.HealthValue, 6);
        Assert.True(sick.Severe);
        Assert.False(sick.KnownSevere);
        Assert.Equal(new Allocation(40, 0), audit.Read<Allocation>("attention.inspect"));
        var work = audit.Read<WorkReport>("work.get_status");
        Assert.True(work.IsPaused);
        Assert.Equal(5, work.Progress, 6);
        var signal = Assert.Single(audit.Read<List<string>>("perception.signals"));
        var available = Assert.Single(emergency.Discover(), d => d.Name == "health.request_icu");
        Assert.DoesNotContain("health.request_icu", Names(model));
        Assert.DoesNotContain("health.go_to_hospital", Names(model));
        var subjective = model.Read<KnownConditions>("health.get_known_conditions");
        Assert.False(subjective.KnownSevere);
        Assert.Equal(signal, subjective.PerceivedSummary);
        using (var json = JsonDocument.Parse(Assert.IsType<string>(model.Query(new("health.get_known_conditions")).Result.GetRawText())))
        {
            Assert.False(json.RootElement.TryGetProperty("severity", out _));
            Assert.False(json.RootElement.TryGetProperty("severe", out _));
            Assert.False(json.RootElement.TryGetProperty("healthValue", out _));
        }

        Assert.Equal(CallStatus.Rejected, (await model.ExecuteAsync(new(available.Name))).Status);
        await emergency.Run("health.confirm_diagnosis");
        var confirmed = Assert.Single(model.Discover(), d => d.Name == "health.request_icu");
        Assert.Equal((available.Name, available.Version), (confirmed.Name, confirmed.Version));
        Assert.Contains("health.go_to_hospital", Names(model));
        Assert.Equal(initial, Counts(app));
        var rollback = await events.ExecuteAsync(new("health.recover_then_request"));
        Assert.Equal(CallStatus.Rejected, rollback.Status);
        Assert.Equal("INVOKE_NOTAVAILABLE", rollback.Code);
        Assert.Equal(sick with { KnownSevere = true }, audit.Read<HealthReport>("health.inspect"));
        Assert.Equal(new Allocation(40, 0), audit.Read<Allocation>("attention.inspect"));
        await model.Run(confirmed.Name);
        var treated = audit.Read<HealthReport>("health.inspect");
        Assert.Equal(1, treated.IcuRequestCount);
        Assert.True(treated.InTreatment);
        Assert.True(treated.Severe);
        Assert.Equal(50, treated.HealthValue, 6);
        await app.Reach(12);
        var recovered = audit.Read<HealthReport>("health.inspect");
        Assert.False(recovered.Severe);
        Assert.False(recovered.KnownSevere);
        Assert.Equal(At(11).Ticks, recovered.RecoveredAt);
        Assert.Equal(100, audit.Read<Allocation>("attention.inspect").EffectiveCapacity, 6);
        Assert.DoesNotContain(available.Name, Names(model));
        Assert.DoesNotContain(available.Name, Names(emergency));
        Assert.Equal(CallStatus.Rejected, (await model.ExecuteAsync(new(confirmed.Name))).Status);
        Assert.Equal(1, audit.Read<HealthReport>("health.inspect").IcuRequestCount);
        await model.Run("health.take_medicine");
        Assert.True(model.Read<KnownConditions>("health.get_known_conditions").MedicineActive);
        await app.Reach(27);
        Assert.False(model.Read<KnownConditions>("health.get_known_conditions").MedicineActive);
        Assert.Equal(1, audit.Read<HealthReport>("health.inspect").MedicineExpiredCount);
    }

    /// <summary>已知准确名称仍无调用权限，私有越权投毒，公开拒绝按可消费工作结算。</summary>
    /// <param name="mode">越权访问类型。</param>
    /// <param name="expected">R4 对应的结算状态。</param>
    /// <returns>每次使用独立应用，故障不会污染下一轮。</returns>
    [Theory]
    [InlineData("invoke", CallStatus.Faulted)]
    [InlineData("schedule", CallStatus.Faulted)]
    [InlineData("attention", CallStatus.Rejected)]
    public async Task CaseA_LeakedNames_CannotActAsHealth(string mode, CallStatus expected)
    {
        await using var app = await LifeScenarios.HealthAsync();
        var audit = app.Client("audit");
        var receipt = await app.Client("probe").ExecuteAsync(new("work.probe"), new { mode });
        Assert.Equal(expected, receipt.Status);
        Assert.NotNull(receipt.WorkId);
        Assert.Equal(expected == CallStatus.Faulted ? 1 : 0, app.PendingWorkCount);
        Assert.False(audit.Read<HealthReport>("health.inspect").Severe);
        Assert.Equal(100, audit.Read<Allocation>("attention.inspect").EffectiveCapacity, 6);
        Assert.Equal(0, audit.Read<WorkReport>("work.get_status").Progress, 6);
    }

    /// <summary>跨插件预测私有动作必须在规划期失败，不能提交到下一时刻。</summary>
    /// <returns>违规预测的推进任务。</returns>
    [Fact]
    public async Task CaseA_RoguePrediction_NeverMovesTime()
    {
        await using var app = await LifeScenarios.HealthAsync(roguePrediction: true);
        Assert.Equal(CallStatus.Faulted, (await app.AdvanceToAsync(At(2))).Status);
        Assert.Equal(At(0), app.Now);
        Assert.Equal(0, app.Revision);
    }

    /// <summary>独立插件、迟到的工具调用、分钟内阈值和突发损伤必须满足同一套物理约束。</summary>
    /// <returns>同时运行两个世界并收回模拟模型任务。</returns>
    [Fact]
    public async Task F01_F03_F06_P04_P05_IndependentPluginsAndLateDecision()
    {
        Type[] pluginTypes = [typeof(HealthPlugin), typeof(AttentionPlugin), typeof(WorkPlugin), typeof(PerceptionPlugin)];
        Assert.Equal(4, pluginTypes.Select(t => t.Assembly).Distinct().Count());
        foreach (Type plugin in pluginTypes)
        {
            Assert.DoesNotContain(plugin.Assembly.GetReferencedAssemblies(), a => a.Name is "Avls.Kernel" or "Avls.Hosting");
        }

        await using var app = await LifeScenarios.HealthAsync(fast: true);
        await using var other = await LifeScenarios.HealthAsync(fast: true);
        var model = app.Client("llm");
        var audit = app.Client("audit");
        var otherAudit = other.Client("audit");
        var tool = Assert.Single(model.Discover(Access.Execute), c => c.Name == "work.write_novel");
        Assert.DoesNotContain("health.inspect", Names(model));
        Assert.Equal(CallStatus.Unauthorized, model.Query(new("health.inspect")).Status);
        Assert.False(audit.Read<WorkReport>("work.get_status").IsPaused);
        var reply = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<CallResult<JsonElement>> ThinkAsync() => await model.ExecuteAsync(new(await reply.Task));
        var reasoning = ThinkAsync();
        Assert.Equal(CallStatus.Accepted, (await app.Client("events").ScheduleAsync("work.checkpoint", At(1))).Status);
        var crossing = At(1) + TimeSpan.FromSeconds(30);
        var advance = await app.AdvanceToAsync(crossing);
        Assert.Equal(CallStatus.Succeeded, advance.Status);
        Assert.Equal(new[] { "TimeBoundary", "ScheduledWork", "TimeBoundary" }, advance.Commits.Select(c => c.Source));
        Assert.Equal(new[] { At(1), At(1), crossing }, advance.Commits.Select(c => c.Now));
        Assert.Equal(advance.Revision, app.Revision);
        Assert.True(audit.Read<HealthReport>("health.inspect").Severe);
        Assert.Equal(30, audit.Read<HealthReport>("health.inspect").HealthValue, 6);
        Assert.Equal(new Allocation(40, 0), audit.Read<Allocation>("attention.inspect"));
        var work = audit.Read<WorkReport>("work.get_status");
        Assert.True(work.IsPaused);
        Assert.Equal(1.5, work.Progress, 6);
        Assert.Equal(At(1).Ticks, Assert.Single(work.Checkpoints));
        Assert.DoesNotContain(tool.Name, Names(model));
        Assert.Equal(advance.Revision, app.Revision);

        Assert.Equal(CallStatus.Accepted, (await app.Client("events").ScheduleAsync("work.checkpoint", At(2))).Status);
        await app.Reach(3);
        Assert.Equal(new[] { At(1).Ticks, At(2).Ticks }, audit.Read<WorkReport>("work.get_status").Checkpoints);
        Assert.False(reasoning.IsCompleted);
        Assert.Equal(At(0), other.Now);
        Assert.Equal(0, other.Revision);
        Assert.Equal(80, otherAudit.Read<HealthReport>("health.inspect").HealthValue, 6);
        Assert.False(otherAudit.Read<WorkReport>("work.get_status").IsPaused);
        Assert.Contains(tool.Name, Names(other.Client("llm")));
        reply.SetResult(tool.Name);
        var stale = await reasoning;
        Assert.Equal(CallStatus.Rejected, stale.Status);
        Assert.Equal("CAPABILITY_UNAVAILABLE", stale.Code);
        Assert.Equal(0, audit.Read<WorkReport>("work.get_status").NovelsWritten);

        // 离散损伤不能等下一轮预测。接纳后只有一条业务提交，所有领域即刻一致。
        var abrupt = await other.Client("events").Run("health.apply_damage", new { amount = 70 });
        Assert.Equal(abrupt.AdmissionRevision + 1, abrupt.Revision);
        Assert.Equal(At(0), other.Now);
        Assert.Equal(10, otherAudit.Read<HealthReport>("health.inspect").HealthValue, 6);
        Assert.True(otherAudit.Read<HealthReport>("health.inspect").Severe);
        Assert.Equal(new Allocation(40, 0), otherAudit.Read<Allocation>("attention.inspect"));
        Assert.True(otherAudit.Read<WorkReport>("work.get_status").IsPaused);
        Assert.Single(otherAudit.Read<List<string>>("perception.signals"));
        Assert.Equal(abrupt.Revision, other.Revision);
    }

    /// <summary>应用关闭时取消外部等待，已发放的工具客户端不能接受迟到动作。</summary>
    /// <returns>等待模拟模型任务明确结束，不在事务中阻塞或轮询。</returns>
    [Fact]
    public async Task F08_StopCancelsPendingModelAndClosesClient()
    {
        await using var app = await LifeScenarios.HealthAsync();
        var model = app.Client("llm");
        var response = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<CallStatus> ReceiveAsync()
        {
            var tool = await response.Task.WaitAsync(app.Stopping);
            return (await model.ExecuteAsync(new(tool))).Status;
        }
        var pending = ReceiveAsync();
        Assert.False(pending.IsCompleted);
        await app.Reach(1);
        await app.StopAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        response.SetResult("work.write_novel");
        Assert.Empty(model.Discover());
        Assert.Equal(CallStatus.Closed, (await model.ExecuteAsync(new("work.write_novel"))).Status);
        Assert.Equal(At(1), app.Now);
        Assert.Equal(0, app.PendingIngressCount);
    }

    /// <summary>离职使计划写作失效，重新入职不更换公开契约。</summary>
    /// <returns>覆盖职位、排期和认知到期的独立检查。</returns>
    [Fact]
    public async Task R31_L02_CaseB_WorkProfessionTransitionsScheduledObsolescenceRollbackAndOrthogonality_ShouldPass()
    {
        await using var app = await LifeScenarios.CareerAsync();
        var counts = Counts(app);
        var model = app.Client("llm");
        var observer = app.Client("observer");
        var planner = app.Client("planner");
        var events = app.Client("events");
        WorkPendingTasksView Read() => observer.Read<WorkPendingTasksView>("work.get_pending_tasks");
        var initial = Names(model);
        Assert.Contains("work.find_job", initial);
        Assert.Contains("work.accept_job", initial);
        Assert.Contains("work.get_pending_tasks", initial);
        Assert.DoesNotContain("work.write_novel", initial);
        Assert.DoesNotContain("work.submit_manuscript", initial);
        Assert.DoesNotContain("work.write_code", initial);
        Assert.DoesNotContain("work.write_novel", Names(planner));
        Assert.Equal(CallStatus.Rejected, (await planner.ExecuteAsync(new("work.write_novel"), new { chapterTitle = "TooEarly" })).Status);
        await events.Run("work.accept_then_write");
        Assert.Equal(WorkProfession.Writer, Read().Profession);
        Assert.Equal(1, Read().NovelsWritten);
        await model.Run("work.resign");
        Assert.Equal(WorkProfession.Unemployed, Read().Profession);
        await model.Run("work.accept_job", new { targetProfession = "Writer" });
        var novel = Assert.Single(model.Discover(), c => c.Name == "work.write_novel");
        Assert.Contains("work.submit_manuscript", Names(model));
        Assert.DoesNotContain("work.write_code", Names(model));
        Assert.Equal(counts, Counts(app));
        Assert.Equal("work.get_pending_tasks", Assert.Single(Names(observer)));
        Assert.Equal(CallStatus.Rejected, (await observer.ExecuteAsync(new(novel.Name), new { chapterTitle = "Unauthorized" })).Status);
        Assert.Equal(CallStatus.Rejected, (await events.ExecuteAsync(new("work.resign_then_write"))).Status);
        Assert.Equal(WorkProfession.Writer, Read().Profession);
        Assert.Equal(1, Read().NovelsWritten);
        var scheduled = await planner.ScheduleAsync(novel.Name, At(60), new { chapterTitle = "Scheduled-1000" });
        Assert.Equal(CallStatus.Accepted, scheduled.Status);
        var request = await events.ExecuteAsync(new("work.request"), new { minutes = 15 });
        Assert.Equal(CallStatus.Committed, request.Status);
        await app.Reach(30);
        Assert.Equal(1, Read().ExpiredCognitiveRequests);
        await model.Run("work.resign");
        Assert.DoesNotContain(novel.Name, Names(model));
        Assert.DoesNotContain("work.submit_manuscript", Names(model));
        var end = await app.Reach(60);
        Assert.Contains(end.Commits, c => c.Source == "RejectionSettlement" && c.Code == "CAPABILITY_UNAVAILABLE" && c.WorkId == scheduled.WorkId);
        Assert.Equal(1, Read().NovelsWritten);
        Assert.Equal(CallStatus.Rejected, (await model.ExecuteAsync(new(novel.Name), new { chapterTitle = "Stale" })).Status);
        await model.Run("work.accept_job", new { targetProfession = "Programmer" });
        Assert.Contains("work.write_code", Names(model));
        Assert.DoesNotContain(novel.Name, Names(model));
        Assert.DoesNotContain("work.submit_manuscript", Names(model));
        await model.Run("work.write_code", new { moduleName = "Dispatch" });
        Assert.Equal(1, Read().CodeCommits);
        await model.Run("work.resign");
        await model.Run("work.accept_job", new { targetProfession = "Writer" });
        var next = Assert.Single(model.Discover(), c => c.Name == novel.Name);
        Assert.Equal((novel.Version, novel.InputSchema), (next.Version, next.InputSchema));
        Assert.Equal(counts, Counts(app));
        Assert.Equal(WorkProfession.Writer, Read().Profession);
        Assert.Equal(0, Read().ActiveCognitiveRequests);
        Assert.Equal(1, Read().ExpiredCognitiveRequests);
    }

    /// <summary>五域案例复核封路、迟到建议、同刻到站与超时顺序，治疗后恢复不自动复工。</summary>
    /// <returns>完整多领域时间线任务。</returns>
    [Fact]
    public async Task R31_L03_CaseC_FiveDomainTimelineScriptedLlmExternalLoopAndAllValidationGuards_ShouldPass()
    {
        var fields = typeof(ScriptedLlmAdapter).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.Equal(typeof(CapabilityClient), Assert.Single(fields).FieldType);
        await using var app = await LifeScenarios.JourneyAsync();
        var model = app.Client("llm");
        var adapter = new ScriptedLlmAdapter(model);
        var events = app.Client("events");
        var audit = app.Client("audit");
        HealthReport Health() => audit.Read<HealthReport>("health.inspect");
        AdviceReport Cognition() => audit.Read<AdviceReport>("cognition.inspect");
        TravelReport Travel() => audit.Read<TravelReport>("travel.inspect");
        WorkReport Work() => model.Read<WorkReport>("work.get_status");
        WorldReport World() => audit.Read<WorldReport>("world.inspect");
        VectorPlan Plan() => audit.Read<VectorPlan>("attention.inspect");
        VectorActivity Activity(string name) => Plan().Activities.Single(a => a.Id == name);

        Assert.Equal(CallStatus.Accepted, (await events.ScheduleAsync("world.road_closure", At(2))).Status);
        Assert.Equal(CallStatus.Accepted, (await events.ScheduleAsync("work.deadline", At(7))).Status);
        Assert.Equal(CallStatus.Accepted, (await events.ScheduleAsync("world.close_stop", At(8))).Status);
        var revision = app.Revision;
        var initial = adapter.DiscoverCapabilities().Select(c => c.Name).ToArray();
        Assert.Equal(revision, app.Revision);
        Assert.Contains("work.write_novel", initial);
        Assert.Contains("travel.request_exit_at", initial);
        Assert.Contains("cognition.submit_decision", initial);
        Assert.DoesNotContain("health.request_icu", initial);
        Assert.DoesNotContain("attention.apply_capacity_effect", initial);
        Assert.DoesNotContain(initial, n => n.Contains("private", StringComparison.OrdinalIgnoreCase));

        await app.Reach(2);
        Assert.Equal(56, Health().HealthValue, 6);
        Assert.Equal(2, Work().Progress, 6);
        Assert.True(World().RoadClosed);
        Assert.Equal(2, Travel().MovedKm, 6);
        Assert.Equal(12, Travel().Route.RemainingKm, 6);
        Assert.Equal(0.5, Travel().Route.SpeedKmPerMin, 6);

        var severe = await app.Reach(5);
        Assert.Equal("TimeBoundary", Assert.Single(severe.Commits).Source);
        Assert.Equal(50, Health().HealthValue, 6);
        Assert.True(Health().Severe);
        Assert.True(Health().KnownSevere);
        Assert.Equal(5, Work().Progress, 6);
        Assert.Equal(10.5, Travel().Route.RemainingKm, 6);
        Assert.Equal(new CapacityVector(40, 100, 100), Plan().EffectiveCapacity);
        Assert.Equal(new VectorEffect("health.severe", new(-60, 0, 0)), Assert.Single(Plan().Effects));
        Assert.Equal(new CapacityVector(10, 0, 20), Activity("commute").Allocated);
        Assert.Equal(new CapacityVector(0, 30, 0), Activity("music").Allocated);
        Assert.Equal(default, Activity("work").Allocated);
        Assert.True(Activity("work").Locked);
        Assert.True(Work().IsPaused);
        Assert.Equal(ActivityMode.Paused, Activity("work").Mode);
        var request = Assert.Single(Cognition().Requests);
        Assert.Equal(1, request.RequestId);
        Assert.Equal(CognitiveRequestStatus.Pending, request.Status);
        Assert.Equal(At(10).Ticks, request.ExpiresAt);
        var before = app.Revision;
        Assert.Contains("health.request_icu", Names(model));
        var observed = adapter.ObserveWorldContext();
        Assert.Equal(before, app.Revision);
        Assert.Equal(1, Assert.Single(observed.Requests).RequestId);
        Assert.Equal(1, observed.Route.RouteGeneration);
        Assert.Contains("StopA", observed.Route.AvailableStops);
        Assert.Equal(5, observed.Work.Progress, 6);
        Assert.Equal(At(7).Ticks, observed.Work.DeadlineTicks);

        await app.Reach(7);
        Assert.True(Work().IsOverdue);
        Assert.Equal(5, Work().Progress, 6);
        Assert.Equal(9.5, Travel().Route.RemainingKm, 6);
        await app.Reach(8);
        var route = Travel();
        Assert.Equal(2, route.Route.RouteGeneration);
        Assert.DoesNotContain("StopA", route.Route.AvailableStops);
        Assert.Contains("StopB", route.Route.AvailableStops);
        Assert.Equal("StopB", route.NextStop);
        Assert.Equal(1, route.DistanceToNextStopKm);

        await app.Reach(9);
        var stale = await adapter.DecideAsync(1, 1, "late", "travel.request_exit_at", "StopA");
        Assert.Equal(CallStatus.Rejected, stale.Status);
        Assert.Equal("STALE_ROUTE_GENERATION", stale.Code);
        var closed = await adapter.DecideAsync(1, 2, "closed", "travel.request_exit_at", "StopA");
        Assert.Equal(CallStatus.Rejected, closed.Status);
        Assert.Equal("STOP_UNAVAILABLE", closed.Code);
        Assert.Equal(CallStatus.Rejected, (await adapter.DecideAsync(1, 99, "wrong", "ack")).Status);
        var unauthorized = await model.ExecuteAsync(new("attention.apply_capacity_effect"),
            new { effectKey = "spoof", executiveDelta = 999, auditoryDelta = 0, locomotionDelta = 0 });
        Assert.Equal(CallStatus.Rejected, unauthorized.Status);
        Assert.Null(unauthorized.WorkId);
        Assert.Equal(new CapacityVector(40, 100, 100), Plan().EffectiveCapacity);
        Assert.Equal(CallStatus.Rejected, (await adapter.DecideAsync(1, 2, "spoof", "attention.apply_capacity_effect")).Status);
        Assert.Equal(CallStatus.Rejected, (await adapter.DecideAsync(1, 2, "proxy", "travel.start_clinic")).Status);
        var spoofed = await model.ExecuteAsync(new("cognition.submit_decision"),
            new { requestId = 1, expectedRouteGeneration = 2, responseKey = "spoof", actionName = "ack", targetStop = (string?)null, claimedOwner = "health" });
        Assert.Equal(CallStatus.Rejected, spoofed.Status);
        var invalid = await model.ExecuteAsync(new("cognition.submit_decision"), new JsonArguments("""{"requestId":"not-an-int","expectedRouteGeneration":2}"""));
        Assert.Equal(CallStatus.Rejected, invalid.Status);
        Assert.Null(invalid.WorkId);
        Assert.Null(spoofed.WorkId);
        Assert.Equal(CognitiveRequestStatus.Pending, Cognition().Requests[0].Status);
        Assert.Empty(Cognition().AppliedKeys);
        Assert.Null(Travel().RequestedExitStop);

        // 同一时刻只能先发布到站边界，超时处置必须看到最新位置。
        var ten = await app.Reach(10);
        Assert.Equal(new[] { "TimeBoundary", "ScheduledWork" }, ten.Commits.Select(c => c.Source));
        Assert.All(ten.Commits, c => Assert.Equal(At(10), c.Now));
        Assert.Equal(At(10).Ticks, Travel().StopBArrivedAt);
        Assert.Contains("location=StopB:stopB_already_arrived=True", Assert.Single(Cognition().TimeoutAuditLog), StringComparison.Ordinal);
        Assert.Equal(CognitiveRequestStatus.TimedOutFallback, Cognition().Requests[0].Status);
        Assert.Equal(1, Cognition().Requests.Count(r => r.Status == CognitiveRequestStatus.TimedOutFallback));
        Assert.Equal(1, Health().IcuRequestCount);
        var clinic = Travel().Route;
        Assert.Equal(TravelPhase.EnRouteToClinic, clinic.Phase);
        Assert.Equal("EnRouteToClinic", clinic.Location);
        Assert.Equal("Clinic", clinic.Destination);
        Assert.Equal(3, clinic.RemainingKm, 6);
        Assert.Equal(0.5, clinic.SpeedKmPerMin, 6);
        var expired = await adapter.DecideAsync(1, 2, "expired", "ack");
        Assert.Equal(CallStatus.Rejected, expired.Status);
        Assert.Equal("REQUEST_EXPIRED", expired.Code);
        await app.Reach(16);
        Assert.Equal(TravelPhase.ArrivedAtClinic, Travel().Route.Phase);
        Assert.Equal("Clinic", Travel().Route.Location);
        Assert.Equal(At(16).Ticks, Travel().ClinicArrivedAt);
        Assert.Equal(ActivityMode.Completed, Activity("commute").Mode);
        Assert.Equal(ActivityMode.Active, Activity("clinic_treatment").Mode);
        Assert.True(Health().InTreatment);
        Assert.Equal(50, Health().HealthValue, 6);
        Assert.NotEqual(100, Health().HealthValue);
        await app.Reach(25);
        Assert.False(Health().Severe);
        Assert.Equal(At(22).Ticks, Health().RecoveredAt);
        Assert.Equal(new CapacityVector(100, 100, 100), Plan().EffectiveCapacity);
        Assert.Empty(Plan().Effects);
        Assert.True(Activity("work").Locked);
        Assert.Equal(new CapacityVector(10, 0, 0), Activity("clinic_treatment").Allocated);
        Assert.Equal(new CapacityVector(0, 30, 0), Activity("music").Allocated);
        Assert.DoesNotContain("health.request_icu", Names(model));
        Assert.Equal(ActivityMode.Paused, Activity("work").Mode);
        Assert.Equal(0, Activity("work").Allocated.Executive, 6);
        Assert.Equal(5, Work().Progress, 6);

        await events.Run("perception.record_symptom", new { summary = "post-recovery-check" });
        await events.Run("world.weather");
        Assert.Equal(1, World().AmbientWeatherTick);
        var valid = await adapter.DecideAsync(2, 2, "valid", "ack");
        Assert.Equal(CallStatus.Committed, valid.Status);
        Assert.Equal("accepted:ack", valid.Result.GetString());
        var duplicate = await adapter.DecideAsync(2, 2, "valid", "ack");
        Assert.Equal(CallStatus.Committed, duplicate.Status);
        Assert.Equal("duplicate-idempotent", duplicate.Result.GetString());
        Assert.Equal("valid", Assert.Single(Cognition().AppliedKeys));
        Assert.Equal(CognitiveRequestStatus.Completed, Cognition().Requests[1].Status);
        Assert.Empty(adapter.ObserveWorldContext().Requests);
        await app.Reach(31);
        Assert.Single(Cognition().TimeoutAuditLog);
    }

    /// <summary>及时下车请求只应用一次，重复响应不会改写目标站，超时任务不会重复兜底。</summary>
    /// <returns>覆盖有效建议分支和能力代理权限。</returns>
    [Fact]
    public async Task CaseC_TimelyExit_IsAtomicAndDoesNotRepeat()
    {
        await using var app = await LifeScenarios.JourneyAsync();
        var adapter = new ScriptedLlmAdapter(app.Client("llm"));
        var audit = app.Client("audit");
        await app.Reach(5);
        var first = await adapter.DecideAsync(1, 1, "response", "travel.request_exit_at", "StopA");
        Assert.Equal(CallStatus.Committed, first.Status);
        Assert.Equal("accepted:travel.request_exit_at", first.Result.GetString());
        var duplicate = await adapter.DecideAsync(1, 1, "response", "travel.request_exit_at", "StopB");
        Assert.Equal(CallStatus.Committed, duplicate.Status);
        Assert.Equal("duplicate-idempotent", duplicate.Result.GetString());
        Assert.Equal("StopA", audit.Read<TravelReport>("travel.inspect").RequestedExitStop);
        await app.Reach(10);
        var ledger = audit.Read<AdviceReport>("cognition.inspect");
        Assert.Empty(ledger.TimeoutAuditLog);
        Assert.Equal("response", Assert.Single(ledger.AppliedKeys));
        Assert.Equal(CognitiveRequestStatus.Completed, Assert.Single(ledger.Requests).Status);
        Assert.Equal(0, audit.Read<HealthReport>("health.inspect").IcuRequestCount);
    }

    /// <summary>新增独立钓鱼插件，无需修改应用核心或为其另建执行入口。</summary>
    /// <returns>从目录发现、拒绝、成功到只读查询的完整任务。</returns>
    [Fact]
    public async Task R31_L04_FishingPlugin_ShouldBeDiscoverableAndInvocableViaSameGenericCatalogWithoutCoreChanges()
    {
        await using var app = await LifeScenarios.JourneyAsync(new FishingPlugin());
        var counts = Counts(app);
        var model = app.Client("llm");
        var names = Names(model);
        Assert.Contains("fishing.arrive_at_river", names);
        Assert.Contains("fishing.get_status", names);
        Assert.DoesNotContain("fishing.cast_line", names);
        Assert.Equal(CallStatus.Rejected, (await model.ExecuteAsync(new("fishing.cast_line"))).Status);
        await model.Run("fishing.arrive_at_river");
        var cast = Assert.Single(model.Discover(), c => c.Name == "fishing.cast_line");
        Assert.Equal(counts, Counts(app));
        var result = await model.ExecuteAsync(new(cast.Name));
        Assert.Equal(CallStatus.Committed, result.Status);
        Assert.Equal(1, result.Result.GetProperty("fishCaught").GetInt32());
        var revision = app.Revision;
        Assert.Equal(new FishingStatus(true, true, 1), model.Read<FishingStatus>("fishing.get_status"));
        Assert.Equal(revision, app.Revision);
    }
}
