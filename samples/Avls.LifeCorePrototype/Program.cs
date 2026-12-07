// ============================================================================
// 模块分层：Sample - Life Core 原型与 R3.1 领域场景控制台入口（Avls.LifeCorePrototype）
// 文件职责：通过独立宿主 Avls.Hosting 演示原有 L01–L05 Life Core 原型、Case A 健康动态 ICU、
//           Case B 职业迁移与调度失效以及 Case C 五领域 + 脚本化 LLM + Fishing 插件端到端闭环。
// ============================================================================

using Avls.Hosting;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using Avls.LifeCorePrototype;

// 1. 运行基础 Life Core 原型（L01–L05）：09:00->10:00 重伤预测截断、无倒算进度及独立 Sports 插件。
{
    TransactionHandle<Unit, Unit> sportsFatigueTx = default;

    using var world = LifeCorePrototypeFactory.Create(
        initialActivities:
        [
            new ActivityDefinition("work", Priority: 1, Demand: 80.0, MinViableAllocation: 50.0, ProgressRatePerMinute: 1.0),
            new ActivityDefinition("music", Priority: 2, Demand: 20.0, MinViableAllocation: 10.0, ProgressRatePerMinute: 1.0, TargetProgress: 20.0)
        ],
        pluginInstallers:
        [
            (builder, contracts) =>
            {
                var sportsOwner = builder.RegisterOwner(new NamespaceId("plugin.sports"), new SymbolName("runner"));
                var (tx, exportId) = builder.RegisterTool<Unit, Unit>(
                    sportsOwner,
                    new NamespaceId("plugin.sports"),
                    new SymbolName("fatigue"),
                    (ctx, _) =>
                    {
                        ctx.Invoke(contracts.ApplyCapacityEffectTx, new CapacityEffectArgs(
                            "sports.fatigue",
                            CapacityDelta: -15.0,
                            CognitiveDelta: 0.0,
                            Reason: "post-sport-fatigue"));
                        return Unit.Value;
                    },
                    TransactionPermissions.ExternalExecutable,
                    new ExportRegistrationOptions
                    {
                        PublicName = "plugin.sports.fatigue",
                        Description = "施加独立运动疲劳容量影响。",
                        InputSchema = StructuredSchema.EmptyObject(),
                        Visibility = ExportVisibility.ExplicitGrantsOnly
                    },
                    UnitStructuredCodec.Instance,
                    UnitStructuredCodec.Instance);
                builder.GrantAccess(exportId, contracts.HostPrincipal, CapabilityAccessModes.Execute);
                sportsFatigueTx = tx;
            }
        ]);

    using var host = new BoundedKernelHost(world.Runtime, autoDrive: true);

    var t0900 = world.Runtime.Now;
    var t1000 = t0900 + TimeSpan.FromMinutes(60);

    var adv1 = await host.AdvanceToAsync(t1000);
    var snapAfterInjury = host.GetSnapshot();
    var health = snapAfterInjury.Read(world.HealthKey);
    var attention = snapAfterInjury.Read(world.AttentionKey);
    var behavior = snapAfterInjury.Read(world.BehaviorKey);
    var cognition = snapAfterInjury.Read(world.CognitionKey);

    var sportsReceipt = await host.SubmitExecuteAsync(world.HostClient, sportsFatigueTx, Unit.Value);
    var snapAfterSports = host.GetSnapshot();

    Console.WriteLine(
        $"[LifeCore:L01-L05] Stop={adv1.StopReason}, Health={health.Health:F1}, EffCap={attention.EffectiveCapacity:F0}->{snapAfterSports.Read(world.AttentionKey).EffectiveCapacity:F0}, " +
        $"WorkProgress={behavior.Activities["work"].Progress:F1}, WorkMode={behavior.Activities["work"].Mode}, " +
        $"CogRequests={cognition.Requests.Count}, SportsStatus={sportsReceipt.Status}");

    await host.CloseAsync();
}

// 2. 运行 R31-L01（Case A）：健康私有重病预测、主观知识门控 ICU 及康复关闭。
using (var caseA = CaseAHealthScenarioFactory.Create())
{
    var t0900 = caseA.Runtime.Now;
    caseA.Runtime.AdvanceTo(t0900 + TimeSpan.FromMinutes(5));
    var cogBeforeConfirm = caseA.CognitionClient.Discover().Exports.Any(e => e.Name == "health.request_icu");
    var emgBeforeConfirm = caseA.EmergencyClient.Discover().Exports.Any(e => e.Name == "health.request_icu");
    caseA.Runtime.ExecuteExport(caseA.EmergencyClient, "health.confirm_diagnosis", StructuredPayload.EmptyObject);
    var cogAfterConfirm = caseA.CognitionClient.Discover().Exports.Any(e => e.Name == "health.request_icu");
    caseA.Runtime.ExecuteExport(caseA.CognitionClient, "health.request_icu", StructuredPayload.EmptyObject);
    caseA.Runtime.AdvanceTo(t0900 + TimeSpan.FromMinutes(12));
    var cogAfterRecover = caseA.CognitionClient.Discover().Exports.Any(e => e.Name == "health.request_icu");

    Console.WriteLine(
        $"[R31-L01:CaseA] IcuVisible(Cog0905={cogBeforeConfirm}, Emg0905={emgBeforeConfirm}, CogConfirmed={cogAfterConfirm}, CogRecovered={cogAfterRecover}), " +
        $"WorkProgress={caseA.Runtime.GetSnapshot().Read(caseA.WorkKey).Progress:F1}");
}

// 3. 运行 R31-L02（Case B）：职业切换与已调度写作过时消费拒绝。
using (var caseB = CaseBWorkScenarioFactory.Create())
{
    var t0900 = caseB.Runtime.Now;
    caseB.Runtime.ExecuteExport(caseB.ModelClient, "work.accept_job", StructuredPayload.FromJson("{\"targetProfession\":\"Writer\"}"));
    caseB.Runtime.ScheduleExport(caseB.PlannerClient, caseB.WriteNovelExportId, StructuredPayload.FromJson("{\"chapterTitle\":\"Ch1\"}"), t0900 + TimeSpan.FromMinutes(60));
    caseB.Runtime.AdvanceTo(t0900 + TimeSpan.FromMinutes(30));
    caseB.Runtime.ExecuteExport(caseB.ModelClient, "work.resign", StructuredPayload.EmptyObject);
    var adv1000 = caseB.Runtime.AdvanceTo(t0900 + TimeSpan.FromMinutes(60));

    Console.WriteLine(
        $"[R31-L02:CaseB] Profession={caseB.Runtime.GetSnapshot().Read(caseB.WorkKey).Profession}, " +
        $"ScheduledConsumedRejections={adv1000.Commits.Count(c => c.Source == Avls.Kernel.Foundation.Transactions.CommitSource.RejectionSettlement)}");
}

// 4. 运行 R31-L03/L04（Case C + Fishing 插件）：五领域协作、脚本化 LLM 外部决策与零入侵插件发现。
using (var caseC = CaseCFiveDomainFactory.Create(pluginInstallers: [FishingPlugin.Install]))
using (var host = new BoundedKernelHost(caseC.Runtime, autoDrive: true))
{
    var t0900 = caseC.Runtime.Now;
    await host.SubmitScheduleAsync(caseC.WorldClient, caseC.WorldRoadClosureTx, Unit.Value, t0900 + TimeSpan.FromMinutes(2));
    await host.SubmitScheduleAsync(caseC.WorkClient, caseC.WorkDeadlineTx, Unit.Value, t0900 + TimeSpan.FromMinutes(7));
    await host.SubmitScheduleAsync(caseC.WorldClient, caseC.WorldCloseStopATx, Unit.Value, t0900 + TimeSpan.FromMinutes(8));

    await host.AdvanceToAsync(t0900 + TimeSpan.FromMinutes(9));
    var staleDecision = caseC.LlmAdapter.BuildDecisionPayload(1, expectedRouteGeneration: 1, "demo-stale", "travel.request_exit_at", "StopA");
    var staleReceipt = await host.SubmitExecuteExportAsync(caseC.LlmAdapter.Client, "cognition.submit_decision", staleDecision);

    await host.AdvanceToAsync(t0900 + TimeSpan.FromMinutes(25));
    await host.SubmitExecuteExportAsync(caseC.LlmAdapter.Client, "fishing.arrive_at_river", StructuredPayload.EmptyObject);
    var fishReceipt = await host.SubmitExecuteExportAsync(caseC.LlmAdapter.Client, "fishing.cast_line", StructuredPayload.EmptyObject);

    var snap = host.GetSnapshot();
    Console.WriteLine(
        $"[R31-L03/L04:CaseC] StaleStopA={staleReceipt.Status}, Location={snap.Read(caseC.TravelKey).Location}, " +
        $"Health={snap.Read(caseC.HealthKey).HealthValue:F1}, WorkMode={snap.Read(caseC.AttentionKey).Activities["work"].Mode}, " +
        $"FishingStatus={fishReceipt.Status}");

    await host.CloseAsync();
}
