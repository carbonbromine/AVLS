// ============================================================================
// 模块分层：Test - K1 Runtime.Scheduling 边界规划器测试（Avls.Kernel.Tests.Runtime.Scheduling）
// 文件职责：验证 BoundaryPlanner 的 horizon = min(target, earliestScheduledWork) 计算、
//           基于最新根的全量重预测、同刻预测 (predictorOrder, returnOrder) 稳定性、
//           F14 全量候选校验（禁止提前短路掩盖后续非法候选）及 F24 预测视图防逃逸/权限隔离。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Scheduling;

namespace Avls.Kernel.Tests.Runtime.Scheduling;

/// <summary>
/// 针对 <see cref="BoundaryPlanner"/> 与 <see cref="PredictionCandidate"/> 的边界规划测试套件（F11–F16, F24）。
/// </summary>
public sealed class BoundaryPlannerTests
{
    private sealed class MutableBox
    {
        public int Value { get; set; }
    }

    private sealed class ThrowingEncodeCodec : IValueCodec<MutableBox>
    {
        public byte[] Encode(MutableBox value) => throw new InvalidOperationException("Prediction arg encode failed.");

        public MutableBox Decode(ReadOnlySpan<byte> payload) => new();
    }

    private static (
        RuntimeScopeToken Scope,
        OwnerId OwnerA,
        OwnerId OwnerB,
        StateRegistry StateReg,
        TransactionRegistry TxReg) CreateHarness(string runtimeName = "planner.test")
    {
        var scope = new RuntimeScopeToken(new RuntimeId(runtimeName));
        var ownerA = new OwnerId(scope, 1, new NamespaceId("ns"), new SymbolName("owner_a"));
        var ownerB = new OwnerId(scope, 2, new NamespaceId("ns"), new SymbolName("owner_b"));
        return (scope, ownerA, ownerB, new StateRegistry(scope), new TransactionRegistry(scope));
    }

    /// <summary>
    /// 验证本轮预测视野上限 <c>horizon</c> 精确等于 <c>min(target, earliestScheduledWork)</c>，
    /// 且在无任何预测候选时返回 <c>horizon</c> 作为下一个边界。
    /// </summary>
    [Fact]
    public void SelectNextBoundary_HorizonCalculation_ShouldEqualMinOfTargetAndEarliestScheduledWork()
    {
        var h = CreateHarness();
        TransactionHandle<int, Unit> schedHandle = h.TxReg.Register<int, Unit>(
            h.OwnerA,
            new NamespaceId("ns"),
            new SymbolName("sched"),
            (_, _) => Unit.Value,
            TransactionPermissions.All,
            RejectionPolicy.MustSucceed,
            null,
            null);

        StateStore store = h.StateReg.FreezeAndCreateInitialStore();
        h.TxReg.Freeze();

        var now = new LogicalInstant(1_000);
        var schedAt = new LogicalInstant(1_200);
        var pending = PendingWorkIndex.Empty(h.Scope).Add(new PendingWorkEntry(
            new WorkId(h.Scope, 1),
            schedHandle.Token,
            1,
            new WorkOrderKey(schedAt, 1),
            new WorkIssuer(WorkIssuerKind.External, default),
            RejectionPolicy.MustSucceed,
            null));

        var rootWithSched = new CommitRoot(h.Scope, now, Revision.Zero, store, pending, 1, 0, null);
        var observedHorizons = new List<LogicalInstant>();

        var planner = new BoundaryPlanner(
            h.Scope,
            h.TxReg,
            [
                new RegisteredPredictor(h.OwnerA, (_, predNow, horizon) =>
                {
                    Assert.Equal(now, predNow);
                    observedHorizons.Add(horizon);
                    return [];
                })
            ]);

        // 1. target = 2000 > schedAt(1200) -> horizon 必须被截断为 1200。
        BoundarySelectionResult r1 = planner.SelectNextBoundary(rootWithSched, new LogicalInstant(2_000));
        Assert.Equal(BoundarySelectionKind.Selected, r1.Kind);
        Assert.Equal(schedAt, r1.TargetInstant);
        Assert.Empty(r1.Predictions);

        // 2. target = 1100 < schedAt(1200) -> horizon 等于 1100。
        BoundarySelectionResult r2 = planner.SelectNextBoundary(rootWithSched, new LogicalInstant(1_100));
        Assert.Equal(BoundarySelectionKind.Selected, r2.Kind);
        Assert.Equal(new LogicalInstant(1_100), r2.TargetInstant);

        Assert.Equal([new LogicalInstant(1_200), new LogicalInstant(1_100)], observedHorizons);
    }

    /// <summary>
    /// 验证每次调用 <see cref="BoundaryPlanner.SelectNextBoundary"/> 均基于最新已提交根全量重算，
    /// 不保留过期预测缓存；且同刻多预测严格保持 <c>(predictorOrder, returnOrder)</c>。
    /// </summary>
    [Fact]
    public void SelectNextBoundary_RepredictsFromLatestRootAndPreservesCoincidentOrder()
    {
        var h = CreateHarness();
        StateKey<int> modeKey = h.StateReg.Register(h.OwnerA, new SymbolName("mode"), 0, null, false, null);

        TransactionHandle<int, Unit> pred1Tx = h.TxReg.Register<int, Unit>(
            h.OwnerA,
            new NamespaceId("pred"),
            new SymbolName("p1"),
            (_, _) => Unit.Value,
            TransactionPermissions.Predictable,
            RejectionPolicy.MustSucceed,
            null,
            null);

        TransactionHandle<int, Unit> pred2Tx = h.TxReg.Register<int, Unit>(
            h.OwnerB,
            new NamespaceId("pred"),
            new SymbolName("p2"),
            (_, _) => Unit.Value,
            TransactionPermissions.Predictable,
            RejectionPolicy.MustSucceed,
            null,
            null);

        StateStore store0 = h.StateReg.FreezeAndCreateInitialStore();
        h.TxReg.Freeze();

        var t0 = new LogicalInstant(100);
        var tTarget = new LogicalInstant(500);
        var root0 = new CommitRoot(h.Scope, t0, Revision.Zero, store0, PendingWorkIndex.Empty(h.Scope), 0, 0, null);

        var planner = new BoundaryPlanner(
            h.Scope,
            h.TxReg,
            [
                new RegisteredPredictor(h.OwnerA, (state, now, _) =>
                {
                    int mode = state.Read(modeKey);
                    if (mode == 0)
                    {
                        return [PredictionCandidate.Create(now + TimeSpan.FromTicks(300), pred1Tx, 1)];
                    }

                    // mode != 0 时：返回两个同刻 150 与一个更晚 250。
                    return
                    [
                        PredictionCandidate.Create(now + TimeSpan.FromTicks(250), pred1Tx, 99),
                        PredictionCandidate.Create(now + TimeSpan.FromTicks(150), pred1Tx, 11),
                        PredictionCandidate.Create(now + TimeSpan.FromTicks(150), pred1Tx, 12)
                    ];
                }),
                new RegisteredPredictor(h.OwnerB, (state, now, _) =>
                {
                    int mode = state.Read(modeKey);
                    return mode == 0
                        ? []
                        : [PredictionCandidate.Create(now + TimeSpan.FromTicks(150), pred2Tx, 21)];
                })
            ]);

        // 1. 基线 root0 (mode=0) 选中 t0+300 = 400。
        BoundarySelectionResult res0 = planner.SelectNextBoundary(root0, tTarget);
        Assert.Equal(BoundarySelectionKind.Selected, res0.Kind);
        Assert.Equal(new LogicalInstant(400), res0.TargetInstant);
        Assert.Single(res0.Predictions);

        // 2. 更新状态到 mode=1 后重预测：旧 400 不复存在，新选出 250，且同刻动作按 (P1-11, P1-12, P2-21) 排列。
        StateStore store1 = store0.Write(modeKey, h.OwnerA, 1, new Revision(1));
        var root1 = new CommitRoot(h.Scope, t0, new Revision(1), store1, PendingWorkIndex.Empty(h.Scope), 0, 0, null);
        BoundarySelectionResult res1 = planner.SelectNextBoundary(root1, tTarget);

        Assert.Equal(BoundarySelectionKind.Selected, res1.Kind);
        Assert.Equal(new LogicalInstant(250), res1.TargetInstant);
        Assert.Equal(3, res1.Predictions.Count);
        Assert.Equal(pred1Tx.Token, res1.Predictions[0].Token);
        Assert.Equal(11, res1.Predictions[0].FrozenArgs);
        Assert.Equal(pred1Tx.Token, res1.Predictions[1].Token);
        Assert.Equal(12, res1.Predictions[1].FrozenArgs);
        Assert.Equal(pred2Tx.Token, res1.Predictions[2].Token);
        Assert.Equal(21, res1.Predictions[2].FrozenArgs);
    }

    /// <summary>
    /// F14：验证全量候选校验绝不因先出现更早的有效候选而提前短路，
    /// 任何时间越界（<c>&lt;= Now</c> 或 <c>&gt; horizon</c>）、外域句柄、未初始化候选、缺乏 <c>Predictable</c> 权限、
    /// 参数编码失败、返回 <see langword="null"/> 或抛出异常均立即返回 <c>Faulted</c> 且不推进 <c>Now</c>。
    /// </summary>
    [Fact]
    public void F14_InvalidCandidates_EarlierValidCandidateMustNeverMaskLaterInvalidCandidate()
    {
        var h = CreateHarness("f14.main");
        var foreign = CreateHarness("f14.foreign");

        TransactionHandle<int, Unit> predHandle = h.TxReg.Register<int, Unit>(
            h.OwnerA,
            new NamespaceId("ns"),
            new SymbolName("pred_ok"),
            (_, _) => Unit.Value,
            TransactionPermissions.Predictable,
            RejectionPolicy.MustSucceed,
            null,
            null);

        TransactionHandle<int, Unit> predHandleB = h.TxReg.Register<int, Unit>(
            h.OwnerB,
            new NamespaceId("ns"),
            new SymbolName("pred_ok_b"),
            (_, _) => Unit.Value,
            TransactionPermissions.Predictable,
            RejectionPolicy.MustSucceed,
            null,
            null);

        TransactionHandle<int, Unit> nonPredHandle = h.TxReg.Register<int, Unit>(
            h.OwnerB,
            new NamespaceId("ns"),
            new SymbolName("non_pred"),
            (_, _) => Unit.Value,
            TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable,
            RejectionPolicy.MustSucceed,
            null,
            null);

        TransactionHandle<MutableBox, Unit> badCodecHandle = h.TxReg.Register<MutableBox, Unit>(
            h.OwnerB,
            new NamespaceId("ns"),
            new SymbolName("bad_codec"),
            (_, _) => Unit.Value,
            TransactionPermissions.Predictable,
            RejectionPolicy.MustSucceed,
            new ThrowingEncodeCodec(),
            null);

        TransactionHandle<int, Unit> foreignHandle = foreign.TxReg.Register<int, Unit>(
            foreign.OwnerA,
            new NamespaceId("ns"),
            new SymbolName("pred_ok"),
            (_, _) => Unit.Value,
            TransactionPermissions.Predictable,
            RejectionPolicy.MustSucceed,
            null,
            null);

        StateStore store0 = h.StateReg.FreezeAndCreateInitialStore();
        h.TxReg.Freeze();
        _ = foreign.StateReg.FreezeAndCreateInitialStore();
        foreign.TxReg.Freeze();

        var now = new LogicalInstant(1_000);
        var scheduledAt = new LogicalInstant(1_500);
        var pending = PendingWorkIndex.Empty(h.Scope).Add(new PendingWorkEntry(
            new WorkId(h.Scope, 1),
            nonPredHandle.Token,
            1,
            new WorkOrderKey(scheduledAt, 1),
            new WorkIssuer(WorkIssuerKind.External, default),
            RejectionPolicy.MustSucceed,
            null));
        var root = new CommitRoot(h.Scope, now, Revision.Zero, store0, pending, 1, 0, null);
        var target = new LogicalInstant(2_000); // 因此 horizon = min(2000, 1500) = 1500

        // 第一个预测器始终返回一个合法且极早的候选 (1010)；第二个预测器（或同预测器第二项）构造各类非法情形，验证绝不被掩盖。
        Func<LogicalInstant, LogicalInstant, IEnumerable<PredictionCandidate>>[] invalidFactories =
        [
            (n, _) => [PredictionCandidate.Create(n, predHandleB, 1)], // At == Now
            (n, _) => [PredictionCandidate.Create(n - TimeSpan.FromTicks(1), predHandleB, 1)], // At < Now
            (_, hz) => [PredictionCandidate.Create(hz + TimeSpan.FromTicks(1), predHandleB, 1)], // At > horizon (scheduled)
            (n, _) => [PredictionCandidate.Create(n + TimeSpan.FromTicks(50), foreignHandle, 1)], // 外域句柄
            (_, _) => [default(PredictionCandidate)], // 未初始化候选
            (n, _) => [PredictionCandidate.Create(n + TimeSpan.FromTicks(50), nonPredHandle, 1)], // 缺少 Predictable 权限
            (n, _) => [PredictionCandidate.Create(n + TimeSpan.FromTicks(50), badCodecHandle, new MutableBox())], // 参数冻结抛异常
            (_, _) => null!, // 预测器返回 null
            (_, _) => throw new InvalidOperationException("Predictor crashed") // 预测器抛异常
        ];

        foreach (var badFactory in invalidFactories)
        {
            var planner = new BoundaryPlanner(
                h.Scope,
                h.TxReg,
                [
                    new RegisteredPredictor(h.OwnerA, (_, n, _) => [PredictionCandidate.Create(n + TimeSpan.FromTicks(10), predHandle, 7)]),
                    new RegisteredPredictor(h.OwnerB, (_, n, hz) => badFactory(n, hz))
                ]);

            BoundarySelectionResult res = planner.SelectNextBoundary(root, target);
            Assert.Equal(BoundarySelectionKind.Faulted, res.Kind);
            Assert.Equal(now, res.TargetInstant);
            Assert.Empty(res.Predictions);
            Assert.False(string.IsNullOrWhiteSpace(res.Diagnostic));
        }

        // 同一个预测器先 yield 一个合法较早候选，再 yield 一个非法较晚候选，同样不能被掩盖。
        IEnumerable<PredictionCandidate> LazyWithLateInvalid(IReadOnlyStateView _, LogicalInstant n, LogicalInstant hz)
        {
            yield return PredictionCandidate.Create(n + TimeSpan.FromTicks(5), predHandle, 1);
            yield return PredictionCandidate.Create(hz + TimeSpan.FromTicks(10), predHandle, 2);
        }

        var singlePlanner = new BoundaryPlanner(
            h.Scope,
            h.TxReg,
            [new RegisteredPredictor(h.OwnerA, LazyWithLateInvalid)]);
        BoundarySelectionResult lazyRes = singlePlanner.SelectNextBoundary(root, target);
        Assert.Equal(BoundarySelectionKind.Faulted, lazyRes.Kind);
        Assert.Equal(now, lazyRes.TargetInstant);
    }

    /// <summary>
    /// F24：验证预测器持有的 <see cref="IReadOnlyStateView"/> 受 <c>AllowedReaders</c> 与作用域吊销/线程保护；
    /// 越权读取即使被内部 <c>catch</c> 也导致规划失败，且视图在返回后立即失效。
    /// </summary>
    [Fact]
    public void F24_PredictorView_ShouldEnforceAllowedReadersAndInvalidateAfterCallback()
    {
        var h = CreateHarness("f24.planner");
        StateKey<int> secretKey = h.StateReg.Register(h.OwnerB, new SymbolName("secret"), 42, null, false, [h.OwnerB]);
        StateKey<int> publicKey = h.StateReg.Register(h.OwnerB, new SymbolName("pub"), 7, null, false, null);

        StateStore store = h.StateReg.FreezeAndCreateInitialStore();
        h.TxReg.Freeze();
        var root = new CommitRoot(h.Scope, new LogicalInstant(100), Revision.Zero, store, PendingWorkIndex.Empty(h.Scope), 0, 0, null);

        // 1. OwnerA 的预测器读取仅限 OwnerB 的状态并在内部 catch UnauthorizedAccessException，仍必须返回 Faulted。
        var unauthPlanner = new BoundaryPlanner(
            h.Scope,
            h.TxReg,
            [
                new RegisteredPredictor(h.OwnerA, (state, _, _) =>
                {
                    Assert.Throws<UnauthorizedAccessException>(() => _ = state.Read(secretKey));
                    return [];
                })
            ]);

        BoundarySelectionResult unauthRes = unauthPlanner.SelectNextBoundary(root, new LogicalInstant(200));
        Assert.Equal(BoundarySelectionKind.Faulted, unauthRes.Kind);
        Assert.Equal(root.Now, unauthRes.TargetInstant);

        // 2. 预测器捕获视图引用并在退出后读取，必须立即抛出 InvalidOperationException；跨线程读取同样被阻断。
        IReadOnlyStateView? escapedView = null;
        var escapePlanner = new BoundaryPlanner(
            h.Scope,
            h.TxReg,
            [
                new RegisteredPredictor(h.OwnerA, (state, _, _) =>
                {
                    escapedView = state;
                    Assert.Equal(7, state.Read(publicKey));
                    return [];
                })
            ]);

        BoundarySelectionResult escapeRes = escapePlanner.SelectNextBoundary(root, new LogicalInstant(200));
        Assert.Equal(BoundarySelectionKind.Selected, escapeRes.Kind);
        Assert.NotNull(escapedView);
        Assert.Throws<InvalidOperationException>(() => _ = escapedView!.Read(publicKey));
    }
}
