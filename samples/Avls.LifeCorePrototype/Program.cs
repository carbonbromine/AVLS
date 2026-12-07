// ============================================================================
// 模块分层：Sample - 最小 Life Core 原型控制台入口（Avls.LifeCorePrototype）
// 文件职责：演示 09:00->10:00 重伤预测截断、无倒算工作进度提交、LC 联合降级、
//           独立 Sports 活动扩展及宿主演示异步认知工具回包流程。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using Avls.LifeCorePrototype;

// 1. 装配基础世界：09:00 Health=80、Cap=100、Work 需求 80，同时挂接独立 Sports 活动与能力影响。
TransactionHandle<Unit, Unit> sportsFatigueTx = default;

var world = LifeCorePrototypeFactory.Create(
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
            sportsFatigueTx = builder.RegisterTransaction<Unit>(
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
                },
                TransactionPermissions.ExternalExecutable);
        }
    ]);

using var _ = world;
using var host = new BoundedKernelHost(world.Runtime, autoDrive: true);

var t0900 = world.Runtime.Now;
var t1000 = t0900 + TimeSpan.FromMinutes(60);

// 2. 自主推进至 10:00：09:20 Music 完成，09:50 Health 触及重伤阈值 30，50 分钟工作进度无倒算提交。
var adv1 = await host.AdvanceToAsync(t1000);
var snapAfterInjury = host.GetSnapshot();
var health = snapAfterInjury.Read(world.HealthKey);
var attention = snapAfterInjury.Read(world.AttentionKey);
var behavior = snapAfterInjury.Read(world.BehaviorKey);
var cognition = snapAfterInjury.Read(world.CognitionKey);

Console.WriteLine(
    $"[Avls.LifeCorePrototype] Stop={adv1.StopReason}, Now={TimeSpan.FromTicks(snapAfterInjury.Now.Ticks)}, " +
    $"Health={health.Health:F1}, EffCap={attention.EffectiveCapacity:F0}, " +
    $"WorkProgress={behavior.Activities["work"].Progress:F1}, WorkMode={behavior.Activities["work"].Mode}, " +
    $"CogRequests={cognition.Requests.Count}, Fallbacks={cognition.FallbackCount}");

// 3. 在 10:00 触发独立 Sports 疲劳影响，验证无需修改核心分支即可合并容量影响。
var sportsReceipt = await host.SubmitExecuteAsync(sportsFatigueTx, Unit.Value);
var snapAfterSports = host.GetSnapshot();
Console.WriteLine(
    $"[Sports Plugin] Status={sportsReceipt.Status}, EffCap={snapAfterSports.Read(world.AttentionKey).EffectiveCapacity:F0}");

await host.CloseAsync();
