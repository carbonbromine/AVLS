// ============================================================================
// 模块分层：Test - L01–L05 Life Core 原型端到端验收测试（Avls.Kernel.Tests.Acceptance）
// 文件职责：仅通过 KernelRuntime 与 BoundedKernelHost 公共接口驱动 Avls.LifeCorePrototype，
//           验证 L01 自主重伤与无倒算提交、L02 Sports 零入侵扩展、L03 资源短缺/刺激/失能、
//           L04 平行活动状态一致性及 L05 异步认知超时/重复/代次失效闭环。
// ============================================================================

using Avls.Hosting;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using Avls.LifeCorePrototype;

namespace Avls.Kernel.Tests.Acceptance;

/// <summary>
/// 针对 <c>Avls.LifeCorePrototype</c> 的 L01–L05 纵向端到端验收测试套件。
/// </summary>
public sealed class LifeCoreAcceptanceTests
{
    private static LogicalInstant Time0900 => new(TimeSpan.FromHours(9).Ticks);

    /// <summary>
    /// L01：验证时间预测触发的重伤（09:00 推进至 09:50/10:00）与外部 <c>Execute</c> 注入重伤
    /// 均通过同一 LC 公共能力接口原子提交：保留 50.0 工作进度无倒算、有效容量降为 40、工作暂停、产生认知请求。
    /// </summary>
    [Fact]
    public void L01_PredictedAndExternalInjury_ShouldUseSameLcContractWithoutBackCalculation()
    {
        // 1. 路径 A：时间自然演化与预测在 09:50 触发重伤。
        using LifeCorePrototypeWorld worldA = LifeCorePrototypeFactory.Create(
            initialInstant: Time0900,
            initialHealth: 80.0,
            baseCapacity: 100.0);

        var t0950 = Time0900 + TimeSpan.FromMinutes(50);
        var t1000 = Time0900 + TimeSpan.FromMinutes(60);

        AdvanceReceipt adv0950 = worldA.Runtime.AdvanceTo(t0950);
        Assert.Equal(ExecutionStopReason.Completed, adv0950.StopReason);
        Assert.Equal(t0950, adv0950.EndNow);

        StateSnapshot snap0950 = worldA.Runtime.GetSnapshot();
        HealthState health0950 = snap0950.Read(worldA.HealthKey);
        AttentionState att0950 = snap0950.Read(worldA.AttentionKey);
        BehaviorState beh0950 = snap0950.Read(worldA.BehaviorKey);
        PerceptionState per0950 = snap0950.Read(worldA.PerceptionKey);
        CognitionState cog0950 = snap0950.Read(worldA.CognitionKey);

        Assert.Equal(30.0, health0950.Health, precision: 6);
        Assert.True(health0950.IsSeverelyInjured);
        Assert.Equal(40.0, att0950.EffectiveCapacity, precision: 6);
        Assert.Equal(50.0, beh0950.Activities["work"].Progress, precision: 6); // 过去 50 分钟进度绝不倒算抹除
        Assert.Equal(ActivityMode.Paused, beh0950.Activities["work"].Mode);
        Assert.Equal(0.0, beh0950.Activities["work"].Allocated, precision: 6);
        Assert.Single(per0950.Stimuli);
        Assert.Single(cog0950.Requests);
        Assert.Equal(CognitiveRequestStatus.Pending, cog0950.Requests[0].Status);

        // 继续推进到 10:00：暂停的工作保持 50.0，10:00 到期兜底自动触发。
        AdvanceReceipt adv1000 = worldA.Runtime.AdvanceTo(t1000);
        Assert.Equal(ExecutionStopReason.Completed, adv1000.StopReason);
        StateSnapshot snap1000 = worldA.Runtime.GetSnapshot();
        Assert.Equal(50.0, snap1000.Read(worldA.BehaviorKey).Activities["work"].Progress, precision: 6);
        Assert.Equal(CognitiveRequestStatus.TimedOutFallback, snap1000.Read(worldA.CognitionKey).Requests[0].Status);

        // 2. 路径 B：外部在 09:00 直接通过 Execute 注入 -50 伤害，走完全相同的 LC 公共能力接口。
        using LifeCorePrototypeWorld worldB = LifeCorePrototypeFactory.Create(
            initialInstant: Time0900,
            initialHealth: 80.0,
            baseCapacity: 100.0);

        ExecuteReceipt<Unit> extReceipt = worldB.Runtime.Execute(worldB.HostClient, worldB.ExternalInjuryTx, 50.0);
        Assert.Equal(ExecuteStatus.Committed, extReceipt.Status);
        Assert.Equal(Time0900, extReceipt.Now);

        StateSnapshot snapExt = worldB.Runtime.GetSnapshot();
        Assert.Equal(30.0, snapExt.Read(worldB.HealthKey).Health, precision: 6);
        Assert.True(snapExt.Read(worldB.HealthKey).IsSeverelyInjured);
        Assert.Equal(40.0, snapExt.Read(worldB.AttentionKey).EffectiveCapacity, precision: 6);
        Assert.Equal(ActivityMode.Paused, snapExt.Read(worldB.BehaviorKey).Activities["work"].Mode);
        Assert.Single(snapExt.Read(worldB.PerceptionKey).Stimuli);
        Assert.Single(snapExt.Read(worldB.CognitionKey).Requests);
        Assert.Equal(CognitiveRequestStatus.Pending, snapExt.Read(worldB.CognitionKey).Requests[0].Status);
    }

    /// <summary>
    /// L02：验证通过 <see cref="LifeCorePluginInstaller"/> 外挂 <c>Sports</c> 活动与能力影响，
    /// 无需修改 Kernel、Health、Work 或 Attention 代码即可与健康伤害双重影响独立合并并保持硬容量不变式。
    /// </summary>
    [Fact]
    public void L02_AddSportsPluginAndMergeDualCapacityEffects_ShouldNotModifyCoreBranches()
    {
        TransactionHandle<Unit, Unit> sportsFatigueTx = default;

        using LifeCorePrototypeWorld world = LifeCorePrototypeFactory.Create(
            initialInstant: Time0900,
            initialHealth: 80.0,
            baseCapacity: 100.0,
            pluginInstallers:
            [
                (builder, contracts) =>
                {
                    OwnerId sportsOwner = builder.RegisterOwner(new NamespaceId("plugin.sports"), new SymbolName("runner"));
                    var (tx, exportId) = builder.RegisterTool<Unit, Unit>(
                        sportsOwner,
                        new NamespaceId("plugin.sports"),
                        new SymbolName("fatigue"),
                        (ctx, _) =>
                        {
                            ctx.Invoke(contracts.RegisterDynamicActivityTx, new ActivityDefinition(
                                "sports",
                                Priority: 2,
                                Demand: 25.0,
                                MinViableAllocation: 15.0,
                                ProgressRatePerMinute: 1.0));
                            ctx.Invoke(contracts.ApplyCapacityEffectTx, new CapacityEffectArgs(
                                "sports.fatigue",
                                CapacityDelta: -15.0,
                                CognitiveDelta: 0.0,
                                Reason: "running-fatigue"));
                            return Unit.Value;
                        },
                        TransactionPermissions.ExternalExecutable,
                        new ExportRegistrationOptions
                        {
                            PublicName = "plugin.sports.fatigue",
                            Description = "动态注册运动活动并施加独立运动疲劳容量影响。",
                            InputSchema = StructuredSchema.EmptyObject(),
                            Visibility = ExportVisibility.ExplicitGrantsOnly
                        },
                        UnitStructuredCodec.Instance,
                        UnitStructuredCodec.Instance);
                    builder.GrantAccess(exportId, contracts.HostPrincipal, CapabilityAccessModes.Execute);
                    sportsFatigueTx = tx;
                }
            ]);

        // 1. 触发 Sports 插件事务：引入 -15 容量影响（有效容量 85），Work 获得 80 Active，Sports 仅剩 5 < MinViable(15) 保持 Paused。
        Assert.Equal(ExecuteStatus.Committed, world.Runtime.Execute(world.HostClient, sportsFatigueTx, Unit.Value).Status);
        AttentionState att1 = world.Runtime.GetSnapshot().Read(world.AttentionKey);
        BehaviorState beh1 = world.Runtime.GetSnapshot().Read(world.BehaviorKey);
        Assert.Equal(85.0, att1.EffectiveCapacity, precision: 6);
        Assert.Equal(ActivityMode.Active, beh1.Activities["work"].Mode);
        Assert.Equal(ActivityMode.Paused, beh1.Activities["sports"].Mode);

        // 2. 再推进 50 分钟触发健康重伤 (-60)：两种来源影响独立共存，总有效容量 = 100 - 15 - 60 = 25，
        //    Work (MinViable=50) 暂停，Sports (Demand=25, MinViable=15) 自动接管 25 Active，满足硬分配不变式！
        AdvanceReceipt adv = world.Runtime.AdvanceTo(Time0900 + TimeSpan.FromMinutes(50));
        Assert.Equal(ExecutionStopReason.Completed, adv.StopReason);

        StateSnapshot snap2 = world.Runtime.GetSnapshot();
        AttentionState att2 = snap2.Read(world.AttentionKey);
        BehaviorState beh2 = snap2.Read(world.BehaviorKey);
        Assert.Equal(25.0, att2.EffectiveCapacity, precision: 6);
        Assert.Equal(-15.0, att2.CapacityEffects["sports.fatigue"], precision: 6);
        Assert.Equal(-60.0, att2.CapacityEffects["health.severe_injury"], precision: 6);
        Assert.Equal(ActivityMode.Paused, beh2.Activities["work"].Mode);
        Assert.Equal(ActivityMode.Active, beh2.Activities["sports"].Mode);
        Assert.True(att2.Allocations.Values.Sum() <= att2.EffectiveCapacity + 1e-9);
    }

    /// <summary>
    /// L03：验证资源短缺时的合法规划、资源充足但遭遇严重刺激时独立形成认知机会，
    /// 以及认知容量归零时的确定性失能处置（不挂起无效外部异步请求）。
    /// </summary>
    [Fact]
    public void L03_ShortagePlanSufficientResourceSevereStimulusAndZeroCognitiveCapacity_ShouldBehaveDeterministically()
    {
        // 1. 资源短缺规划：容量 60 < Work(80) + Music(30)，Work 降级分配 60，Music 暂停。
        using (LifeCorePrototypeWorld shortWorld = LifeCorePrototypeFactory.Create(
                   initialInstant: Time0900,
                   baseCapacity: 60.0,
                   initialActivities:
                   [
                       new ActivityDefinition("work", Priority: 1, Demand: 80.0, MinViableAllocation: 40.0, ProgressRatePerMinute: 1.0),
                       new ActivityDefinition("music", Priority: 2, Demand: 30.0, MinViableAllocation: 10.0, ProgressRatePerMinute: 1.0)
                   ]))
        {
            BehaviorState beh = shortWorld.Runtime.GetSnapshot().Read(shortWorld.BehaviorKey);
            AttentionState att = shortWorld.Runtime.GetSnapshot().Read(shortWorld.AttentionKey);
            Assert.Equal(ActivityMode.Degraded, beh.Activities["work"].Mode);
            Assert.Equal(60.0, beh.Activities["work"].Allocated, precision: 6);
            Assert.Equal(ActivityMode.Paused, beh.Activities["music"].Mode);
            Assert.Equal(60.0, att.Allocations.Values.Sum(), precision: 6);
        }

        // 2. 资源充足 (Cap=100) 时遭遇严重刺激：行为维持 Active 不变，但认知机会独立创建。
        using (LifeCorePrototypeWorld stimWorld = LifeCorePrototypeFactory.Create(
                   initialInstant: Time0900,
                   baseCapacity: 100.0,
                   baseCognitiveCapacity: 100.0))
        {
            ExecuteReceipt<Unit> stimRes = stimWorld.Runtime.Execute(
                stimWorld.HostClient,
                stimWorld.Contracts.SubmitStimulusTx,
                new StimulusArgs("environment.alarm", 0.9, "Fire alarm", TimeSpan.FromMinutes(10)));
            Assert.Equal(ExecuteStatus.Committed, stimRes.Status);

            StateSnapshot snap = stimWorld.Runtime.GetSnapshot();
            Assert.Equal(ActivityMode.Active, snap.Read(stimWorld.BehaviorKey).Activities["work"].Mode);
            Assert.Single(snap.Read(stimWorld.PerceptionKey).Stimuli);
            Assert.Single(snap.Read(stimWorld.CognitionKey).Requests);
            Assert.Equal(CognitiveRequestStatus.Pending, snap.Read(stimWorld.CognitionKey).Requests[0].Status);
        }

        // 3. 认知容量归零：同样严重刺激下不再挂起 Pending 请求，直接进入确定性失能处置。
        using (LifeCorePrototypeWorld zeroCogWorld = LifeCorePrototypeFactory.Create(
                   initialInstant: Time0900,
                   baseCapacity: 100.0,
                   baseCognitiveCapacity: 0.0))
        {
            ExecuteReceipt<Unit> stimRes = zeroCogWorld.Runtime.Execute(
                zeroCogWorld.HostClient,
                zeroCogWorld.Contracts.SubmitStimulusTx,
                new StimulusArgs("environment.alarm", 0.95, "Severe shock", TimeSpan.FromMinutes(10)));
            Assert.Equal(ExecuteStatus.Committed, stimRes.Status);

            CognitionState cog = zeroCogWorld.Runtime.GetSnapshot().Read(zeroCogWorld.CognitionKey);
            Assert.Single(cog.Requests);
            Assert.Equal(CognitiveRequestStatus.DeterministicIncapableHandled, cog.Requests[0].Status);
            Assert.Equal(1, cog.IncapableFallbackCount);
            Assert.Empty(zeroCogWorld.Runtime.GetPendingWorkSnapshot());
        }
    }

    /// <summary>
    /// L04：验证并行 <c>Work</c> 与 <c>Music</c> 的降级、完成、暂停与恢复一致性，
    /// 并确认 <c>Avls.Kernel</c> 程序集内不存在任何 <c>Activity</c> 领域类型。
    /// </summary>
    [Fact]
    public void L04_ParallelWorkAndMusicLifecycle_ShouldStayConsistentAndKernelHasZeroActivityTypes()
    {
        // 断言 Kernel 程序集不包含任何 Activity 领域类型。
        Type[] kernelActivityTypes = typeof(KernelRuntime).Assembly
            .GetTypes()
            .Where(t => t.Name.Contains("Activity", StringComparison.Ordinal))
            .ToArray();
        Assert.Empty(kernelActivityTypes);

        using LifeCorePrototypeWorld world = LifeCorePrototypeFactory.Create(
            initialInstant: Time0900,
            initialHealth: 100.0,
            baseCapacity: 100.0,
            initialActivities:
            [
                new ActivityDefinition("work", Priority: 1, Demand: 80.0, MinViableAllocation: 40.0, ProgressRatePerMinute: 1.0),
                new ActivityDefinition("music", Priority: 2, Demand: 20.0, MinViableAllocation: 10.0, ProgressRatePerMinute: 1.0, TargetProgress: 10.0)
            ]);

        // 1. 09:00 -> 09:05：两者全额 Active，Music 进度达到 5.0，Work 达到 5.0。
        Assert.Equal(ExecutionStopReason.Completed, world.Runtime.AdvanceTo(Time0900 + TimeSpan.FromMinutes(5)).StopReason);
        BehaviorState beh0905 = world.Runtime.GetSnapshot().Read(world.BehaviorKey);
        Assert.Equal(5.0, beh0905.Activities["work"].Progress, precision: 6);
        Assert.Equal(5.0, beh0905.Activities["music"].Progress, precision: 6);

        // 2. 09:05 施加 -10 容量干扰 -> 有效容量 90：Work 维持 80 Active，Music 降级为 10 Degraded。
        Assert.Equal(ExecuteStatus.Committed, world.Runtime.Execute(
            world.HostClient,
            world.Contracts.ApplyCapacityEffectTx,
            new CapacityEffectArgs("mild.distraction", -10.0, 0.0, "distraction")).Status);
        BehaviorState behDegraded = world.Runtime.GetSnapshot().Read(world.BehaviorKey);
        Assert.Equal(ActivityMode.Active, behDegraded.Activities["work"].Mode);
        Assert.Equal(ActivityMode.Degraded, behDegraded.Activities["music"].Mode);
        Assert.Equal(10.0, behDegraded.Activities["music"].Allocated, precision: 6);

        // 3. 09:05 -> 09:15：Music 以 0.5/min 速率再推进 5.0，在 09:15 自主预测完成并释放分配！
        Assert.Equal(ExecutionStopReason.Completed, world.Runtime.AdvanceTo(Time0900 + TimeSpan.FromMinutes(15)).StopReason);
        BehaviorState beh0915 = world.Runtime.GetSnapshot().Read(world.BehaviorKey);
        Assert.Equal(ActivityMode.Completed, beh0915.Activities["music"].Mode);
        Assert.Equal(10.0, beh0915.Activities["music"].Progress, precision: 6);
        Assert.Equal(0.0, beh0915.Activities["music"].Allocated, precision: 6);
        Assert.Equal(15.0, beh0915.Activities["work"].Progress, precision: 6);

        // 4. 暂停 Work 再取消干扰，最后注册替代活动验证状态与分配一致性。
        Assert.Equal(ExecuteStatus.Committed, world.Runtime.Execute(world.HostClient, world.Contracts.PauseActivityTx, "work").Status);
        Assert.Equal(ActivityMode.Paused, world.Runtime.GetSnapshot().Read(world.BehaviorKey).Activities["work"].Mode);

        Assert.Equal(ExecuteStatus.Committed, world.Runtime.Execute(
            world.HostClient,
            world.Contracts.ApplyCapacityEffectTx,
            new CapacityEffectArgs("mild.distraction", 0.0, 0.0, "cleared")).Status);
        Assert.Equal(ExecuteStatus.Committed, world.Runtime.Execute(
            world.HostClient,
            world.Contracts.RegisterDynamicActivityTx,
            new ActivityDefinition("reading", Priority: 1, Demand: 50.0, MinViableAllocation: 20.0, ProgressRatePerMinute: 1.0)).Status);

        AttentionState midAtt = world.Runtime.GetSnapshot().Read(world.AttentionKey);
        BehaviorState midBeh = world.Runtime.GetSnapshot().Read(world.BehaviorKey);
        Assert.Equal(ActivityMode.Active, midBeh.Activities["reading"].Mode);
        Assert.Equal(ActivityMode.Paused, midBeh.Activities["work"].Mode);
        Assert.Equal(50.0, midAtt.Allocations["reading"], precision: 6);
        Assert.Equal(midAtt.Allocations["reading"], midBeh.Activities["reading"].Allocated, precision: 6);

        // 5. 显式恢复 Work（ResumeActivityTx）：在 Reading 占用 50 后，Work 恢复为 50 Degraded，总分配 100 <= 100。
        Assert.Equal(ExecuteStatus.Committed, world.Runtime.Execute(world.HostClient, world.Contracts.ResumeActivityTx, "work").Status);
        AttentionState finalAtt = world.Runtime.GetSnapshot().Read(world.AttentionKey);
        BehaviorState finalBeh = world.Runtime.GetSnapshot().Read(world.BehaviorKey);
        Assert.Equal(ActivityMode.Active, finalBeh.Activities["reading"].Mode);
        Assert.Equal(ActivityMode.Degraded, finalBeh.Activities["work"].Mode);
        Assert.False(finalBeh.Activities["work"].IsExplicitlyPaused);
        Assert.Equal(50.0, finalBeh.Activities["work"].Allocated, precision: 6);
        Assert.Equal(50.0, finalAtt.Allocations["work"], precision: 6);
        Assert.Equal(50.0, finalAtt.Allocations["reading"], precision: 6);
        Assert.True(finalAtt.Allocations.Values.Sum() <= finalAtt.EffectiveCapacity + 1e-9);
    }

    /// <summary>
    /// L05：通过 <see cref="BoundedKernelHost"/> 模拟内核外异步 LLM 推理流程，验证等待推理期间世界继续推进、
    /// 合法响应幂等去重、超时兜底生效后迟到响应被消费拒绝，以及过时代次响应被安全拒绝。
    /// </summary>
    [Fact]
    public async Task L05_SimulatedExternalAsyncLlm_ShouldNotBlockWorldAndHandleIdempotencyTimeoutAndStaleGeneration()
    {
        // 验证 Avls.Kernel 中没有任何 LLM SDK 类型或引用。
        Assert.DoesNotContain(
            typeof(KernelRuntime).Assembly.GetReferencedAssemblies(),
            a => a.Name is not null && a.Name.Contains("OpenAI", StringComparison.OrdinalIgnoreCase));

        using LifeCorePrototypeWorld world = LifeCorePrototypeFactory.Create(
            initialInstant: Time0900,
            initialHealth: 100.0,
            baseCapacity: 100.0);
        using var host = new BoundedKernelHost(world.Runtime, autoDrive: true);

        // 1. 请求 #1：由严重刺激在 09:00 触发 Pending 请求 (ExpiresAt = 09:10)；异步外部推理任务暂不返回，世界先推进到 09:05。
        var llmWorkerGate = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        ExecuteReceipt<Unit> stim1 = await host.SubmitExecuteAsync(
            world.HostClient,
            world.Contracts.SubmitStimulusTx,
            new StimulusArgs("sensor", 0.85, "Need advice #1", TimeSpan.FromMinutes(10)));
        Assert.Equal(ExecuteStatus.Committed, stim1.Status);

        AdvanceReceipt adv0905 = await host.AdvanceToAsync(Time0900 + TimeSpan.FromMinutes(5));
        Assert.Equal(ExecutionStopReason.Completed, adv0905.StopReason);
        Assert.Equal(Time0900 + TimeSpan.FromMinutes(5), adv0905.EndNow);

        // 外部异步模型在 09:05 给出响应并提交回包，随后重复提交同一 ResponseKey 应幂等返回不重复修改状态。
        llmWorkerGate.SetResult("pause:work");
        string toolAction = await llmWorkerGate.Task;

        ExecuteReceipt<string> resp1 = await host.SubmitExecuteAsync(
            world.HostClient,
            world.HandleCognitiveResponseTx,
            new CognitiveResponseArgs(RequestId: 1, Generation: 1, ResponseKey: "llm-key-1", ToolAction: toolAction));
        Assert.Equal(ExecuteStatus.Committed, resp1.Status);
        Assert.Equal("applied:pause:work", resp1.Result);
        Assert.Equal(ActivityMode.Paused, host.GetSnapshot().Read(world.BehaviorKey).Activities["work"].Mode);

        ExecuteReceipt<string> dupResp1 = await host.SubmitExecuteAsync(
            world.HostClient,
            world.HandleCognitiveResponseTx,
            new CognitiveResponseArgs(RequestId: 1, Generation: 1, ResponseKey: "llm-key-1", ToolAction: toolAction));
        Assert.Equal(ExecuteStatus.Committed, dupResp1.Status);
        Assert.Equal("duplicate-idempotent", dupResp1.Result);

        // 2. 请求 #2：09:05 发起超时为 5 分钟（09:10 到期）的请求；世界推进至 09:11 触发自动超时兜底，随后迟到回包被拒绝消费。
        Assert.Equal(ExecuteStatus.Committed, (await host.SubmitExecuteAsync(
            world.HostClient,
            world.Contracts.SubmitStimulusTx,
            new StimulusArgs("sensor", 0.90, "Need advice #2", TimeSpan.FromMinutes(5)))).Status);

        AdvanceReceipt adv0911 = await host.AdvanceToAsync(Time0900 + TimeSpan.FromMinutes(11));
        Assert.Equal(ExecutionStopReason.Completed, adv0911.StopReason);
        CognitionState cog0911 = host.GetSnapshot().Read(world.CognitionKey);
        Assert.Equal(CognitiveRequestStatus.TimedOutFallback, cog0911.Requests[1].Status);
        Assert.Equal(1, cog0911.FallbackCount);

        ExecuteReceipt<string> lateResp2 = await host.SubmitExecuteAsync(
            world.HostClient,
            world.HandleCognitiveResponseTx,
            new CognitiveResponseArgs(RequestId: 2, Generation: 1, ResponseKey: "llm-key-2", ToolAction: "ack"));
        Assert.Equal(ExecuteStatus.Rejected, lateResp2.Status);
        Assert.NotNull(lateResp2.Rejection);
        Assert.Equal("request-expired", lateResp2.Rejection.Code);

        // 3. 请求 #3：生成后将代次推进至 Generation=2，过时 Generation=1 回包必须被明确拒绝且不改变状态。
        Assert.Equal(ExecuteStatus.Committed, (await host.SubmitExecuteAsync(
            world.HostClient,
            world.Contracts.SubmitStimulusTx,
            new StimulusArgs("sensor", 0.95, "Need advice #3", TimeSpan.FromMinutes(10)))).Status);
        Assert.Equal(ExecuteStatus.Committed, (await host.SubmitExecuteAsync(world.HostClient, world.AdvanceGenerationTx, Unit.Value)).Status);

        ExecuteReceipt<string> staleResp3 = await host.SubmitExecuteAsync(
            world.HostClient,
            world.HandleCognitiveResponseTx,
            new CognitiveResponseArgs(RequestId: 3, Generation: 1, ResponseKey: "llm-key-3", ToolAction: "ack"));
        Assert.Equal(ExecuteStatus.Rejected, staleResp3.Status);
        Assert.NotNull(staleResp3.Rejection);
        Assert.Equal("stale-generation", staleResp3.Rejection.Code);
        Assert.Equal(CognitiveRequestStatus.Pending, host.GetSnapshot().Read(world.CognitionKey).Requests[2].Status);

        await host.CloseAsync();
    }
}
