// ============================================================================
// 模块分层：Test - K1 Runtime.Execution 核心运行时测试（Avls.Kernel.Tests.Runtime.Execution）
// 文件职责：覆盖 F10–F18、F22（双实例确定性重放）、F23（关闭后阻断与有界历史缺口检测）与
//           F24（边界约束及预测权限故障停机），完整验证六阶段 Step、前置优先级、预算与恢复语义。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using static Avls.Kernel.Tests.Runtime.Execution.TestPayload;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using Avls.Kernel.Runtime.Scheduling;

namespace Avls.Kernel.Tests.Runtime.Execution;

/// <summary>
/// 针对 <see cref="KernelRuntimeBuilder"/> 与 <see cref="KernelRuntime"/> 的核心执行与反例测试套件（F10–F18, F22–F24）。
/// </summary>
public sealed class RuntimeExecutionTests
{
    private sealed class MutableBox
    {
        public int Value { get; set; }
        public List<string> Trace { get; set; } = [];
    }

    private static LogicalInstant InstantMinutes(int minutesFromZero) =>
        new(TimeSpan.FromMinutes(minutesFromZero).Ticks);

    /// <summary>
    /// F10：验证空闲 <c>Execute</c> 不推进正时间且返回隔离结果；当当前时刻已存在待处理 <c>Schedule(Now)</c> 工作时，
    /// <c>Execute</c> 必须遵循 FIFO 顺序排在其后且绝不抢占，同时区分接纳版本与结算版本。
    /// </summary>
    [Fact]
    public void F10_IdleAndBusyExecuteWithSameInstantSchedule_ShouldPreserveFifoAndIsolateReturnValue()
    {
        var t0 = InstantMinutes(9 * 60);
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("f10.runtime"),
            InitialInstant = t0
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("sys"), new SymbolName("worker"));
        StateHandle boxKey = builder.RegisterState(owner, new SymbolName("box"), Pack(new MutableBox { Value = 0 }), new(Valid<MutableBox>));

        TransactionHandle op = builder.RegisterTransaction(
            owner,
            new NamespaceId("sys"),
            new SymbolName("append"),
            FunctionOf<string, MutableBox>((ctx, label) =>
            {
                MutableBox cur = ctx.Read(boxKey).Unpack<MutableBox>();
                cur.Value += 1;
                cur.Trace.Add(label);
                ctx.Write(boxKey, Pack(cur));
                return new MutableBox { Value = cur.Value, Trace = [.. cur.Trace] };
            }),
            TransactionPermissions.All,
            new(RejectionPolicy.MustSucceed, Valid<string>, Valid<MutableBox>));

        using KernelRuntime rt = builder.Build();
        RuntimeClient client = rt.CreateClient(owner);

        // 1. 空闲 Execute：零时间推进，返回隔离副本，接纳版 = 1，结算版 = 2。
        ExecuteReceipt idleReceipt = rt.Execute(client, op, Pack("idle"));
        Assert.Equal(ExecuteStatus.Committed, idleReceipt.Status);
        Assert.Equal(t0, idleReceipt.Now);
        Assert.Equal(new Revision(1), idleReceipt.AdmissionRevision);
        Assert.Equal(new Revision(2), idleReceipt.SettlementRevision);
        Assert.True(idleReceipt.HasResult);
        Assert.Equal(["idle"], idleReceipt.Result.Unpack<MutableBox>().Trace);

        // 修改返回对象不得污染内核状态。
        idleReceipt.Result.Unpack<MutableBox>().Trace.Add("tamper");
        Assert.Equal(["idle"], rt.GetSnapshot().Read(boxKey).Unpack<MutableBox>().Trace);

        // 2. 先在 Now 安排 s1、s2，再执行 Execute("exec")：必须严格按 s1 -> s2 -> exec 执行。
        AdmissionReceipt s1 = rt.Schedule(client, op, Pack("sched1"), t0);
        AdmissionReceipt s2 = rt.Schedule(client, op, Pack("sched2"), t0);
        Assert.Equal(AdmissionStatus.Accepted, s1.Status);
        Assert.Equal(AdmissionStatus.Accepted, s2.Status);

        ExecuteReceipt busyReceipt = rt.Execute(client, op, Pack("exec"));
        Assert.Equal(ExecuteStatus.Committed, busyReceipt.Status);
        Assert.Equal(t0, busyReceipt.Now);
        Assert.Equal(["idle", "sched1", "sched2", "exec"], busyReceipt.Result.Unpack<MutableBox>().Trace);
        Assert.Empty(rt.GetPendingWorkSnapshot());
    }

    /// <summary>
    /// F11：验证 09:00 推进至 09:10（存在 09:01 预测与 09:02 安排工作）精确切分为
    /// <c>[09:00,09:01)</c>、<c>[09:01,09:02)</c>、<c>[09:02,09:10)</c> 三个正区间且按序完成所有回调。
    /// </summary>
    [Fact]
    public void F11_PredictionAndScheduleInsideAdvanceWindow_ShouldVisitExactThreePositiveIntervals()
    {
        var t0900 = InstantMinutes(9 * 60);
        var t0901 = InstantMinutes(9 * 60 + 1);
        var t0902 = InstantMinutes(9 * 60 + 2);
        var t0910 = InstantMinutes(9 * 60 + 10);

        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("f11.runtime"),
            InitialInstant = t0900
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("sim"), new SymbolName("clock"));
        StateHandle integralKey = builder.RegisterState(owner, new SymbolName("integral"), Pack(0), new(Valid<int>));
        StateHandle predFiredKey = builder.RegisterState(owner, new SymbolName("pred_fired"), Pack(false), new(Valid<bool>));
        StateHandle schedFiredKey = builder.RegisterState(owner, new SymbolName("sched_fired"), Pack(false), new(Valid<bool>));

        var observedIntervals = new List<LogicalInterval>();

        TransactionHandle predTx = builder.RegisterTransaction(
            owner,
            new NamespaceId("sim"),
            new SymbolName("on_pred"),
            ActionOf<int>((ctx, arg) =>
            {
                Assert.Equal(t0901, ctx.Now);
                Assert.Equal(1, arg);
                ctx.Write(predFiredKey, Pack(true));
            }),
            TransactionPermissions.Predictable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        TransactionHandle schedTx = builder.RegisterTransaction(
            owner,
            new NamespaceId("sim"),
            new SymbolName("on_sched"),
            ActionOf<int>((ctx, arg) =>
            {
                Assert.Equal(t0902, ctx.Now);
                Assert.Equal(2, arg);
                ctx.Write(schedFiredKey, Pack(true));
            }),
            TransactionPermissions.Schedulable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        builder.RegisterEvolution(owner, (ctx, interval) =>
        {
            observedIntervals.Add(interval);
            int beforeVal = ctx.ReadBefore(integralKey).Unpack<int>();
            int minutes = (int)interval.Duration.TotalMinutes;
            ctx.Write(integralKey, Pack(beforeVal + minutes * 10));
        });

        builder.RegisterPrediction(owner, (state, now, horizon) =>
        {
            if (!state.Read(predFiredKey).Unpack<bool>() && now < t0901 && t0901 <= horizon)
            {
                return [PredictionCandidate.Create(t0901, predTx, Pack(1))];
            }

            return [];
        });

        using KernelRuntime rt = builder.Build();
        RuntimeClient client = rt.CreateClient(owner);
        Assert.Equal(AdmissionStatus.Accepted, rt.Schedule(client, schedTx, Pack(2), t0902).Status);

        AdvanceReceipt adv = rt.AdvanceTo(t0910);
        Assert.Equal(ExecutionStopReason.Completed, adv.StopReason);
        Assert.Equal(t0910, adv.EndNow);
        Assert.Equal(4, adv.StepsExecuted); // 3 个正边界 + 1 个 09:02 到期工作
        Assert.Equal(4, adv.Commits.Count);

        Assert.Equal(
            [
                new LogicalInterval(t0900, t0901),
                new LogicalInterval(t0901, t0902),
                new LogicalInterval(t0902, t0910)
            ],
            observedIntervals);

        StateSnapshot snap = rt.GetSnapshot();
        Assert.Equal(100, snap.Read(integralKey).Unpack<int>()); // 10 分钟 * 10 = 100
        Assert.True(snap.Read(predFiredKey).Unpack<bool>());
        Assert.True(snap.Read(schedFiredKey).Unpack<bool>());
    }

    /// <summary>
    /// F12：验证旧预测（09:30）在中间安排工作（09:10）或即时执行改变状态后立即失效并基于最新根重预测，
    /// 旧预测绝不会残留触发。
    /// </summary>
    [Fact]
    public void F12_StalePredictionInvalidatedByScheduleAndExecute_ShouldRepredictAndNeverFireOldBoundary()
    {
        var t0900 = InstantMinutes(9 * 60);
        var t0910 = InstantMinutes(9 * 60 + 10);
        var t0915 = InstantMinutes(9 * 60 + 15);
        var t0930 = InstantMinutes(9 * 60 + 30);
        var t0940 = InstantMinutes(9 * 60 + 40);

        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("f12.runtime"),
            InitialInstant = t0900
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("sim"), new SymbolName("engine"));
        StateHandle modeKey = builder.RegisterState(owner, new SymbolName("mode"), Pack(0), new(Valid<int>));
        StateHandle firedBoundaryTagKey = builder.RegisterState(owner, new SymbolName("fired_tag"), Pack(0), new(Valid<int>));

        TransactionHandle predEvent = builder.RegisterTransaction(
            owner,
            new NamespaceId("sim"),
            new SymbolName("pred_event"),
            ActionOf<int>((ctx, tag) => ctx.Write(firedBoundaryTagKey, Pack(tag))),
            TransactionPermissions.Predictable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        TransactionHandle switchMode = builder.RegisterTransaction(
            owner,
            new NamespaceId("sim"),
            new SymbolName("switch_mode"),
            ActionOf<int>((ctx, newMode) => ctx.Write(modeKey, Pack(newMode))),
            TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        // mode == 0 -> 预测 09:30 (tag=30)；mode == 1 -> 预测 09:15 (tag=15)；mode == 2 -> 无预测。
        builder.RegisterPrediction(owner, (state, now, horizon) =>
        {
            int mode = state.Read(modeKey).Unpack<int>();
            if (mode == 0 && now < t0930 && t0930 <= horizon)
            {
                return [PredictionCandidate.Create(t0930, predEvent, Pack(30))];
            }

            if (mode == 1 && now < t0915 && t0915 <= horizon)
            {
                return [PredictionCandidate.Create(t0915, predEvent, Pack(15))];
            }

            return [];
        });

        using KernelRuntime rt = builder.Build();
        RuntimeClient client = rt.CreateClient(owner);
        Assert.Equal(AdmissionStatus.Accepted, rt.Schedule(client, switchMode, Pack(1), t0910).Status);

        // 先推进到 09:20：09:00 -> 09:10 (horizon 截断，09:30 未被选中) -> 09:10 执行 switchMode(1) -> 重预测 09:15 (tag=15) -> 09:20。
        AdvanceReceipt adv1 = rt.AdvanceTo(InstantMinutes(9 * 60 + 20));
        Assert.Equal(ExecutionStopReason.Completed, adv1.StopReason);
        Assert.Equal(15, rt.GetSnapshot().Read(firedBoundaryTagKey).Unpack<int>());

        // 再 Execute(switchMode, 2) 并推进到 09:40：旧 09:30 绝不会触发。
        Assert.Equal(ExecuteStatus.Committed, rt.Execute(client, switchMode, Pack(2)).Status);
        AdvanceReceipt adv2 = rt.AdvanceTo(t0940);
        Assert.Equal(ExecutionStopReason.Completed, adv2.StopReason);
        Assert.Equal(15, rt.GetSnapshot().Read(firedBoundaryTagKey).Unpack<int>());
    }

    /// <summary>
    /// F13：验证同刻多个预测、到达该时刻的安排工作及派生的同刻工作严格按以下顺序执行：
    /// Evolvers（基于 Before 积分）-> Pred1 -> Pred2（在边界 Current 上累加且不干扰重预测）->
    /// 可选 BoundaryCoordinator -> 边界提交 -> ScheduledWork -> DerivedWork FIFO。
    /// </summary>
    [Fact]
    public void F13_CoincidentPredictionsScheduledAndDerivedWork_ShouldExecuteInExactSixPhaseOrder()
    {
        var t0900 = InstantMinutes(9 * 60);
        var t0905 = InstantMinutes(9 * 60 + 5);

        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("f13.runtime"),
            InitialInstant = t0900
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("sim"), new SymbolName("seq"));
        StateHandle logKey = builder.RegisterState(owner, new SymbolName("log"), Pack(new List<string>()), new(Valid<List<string>>));
        StateHandle boundaryDoneKey = builder.RegisterState(owner, new SymbolName("boundary_done"), Pack(false), new(Valid<bool>));

        void AppendLog(TransactionContext ctx, string item)
        {
            List<string> list = ctx.Read(logKey).Unpack<List<string>>();
            list.Add(item);
            ctx.Write(logKey, Pack(list));
        }

        TransactionHandle derivedHandle = builder.RegisterTransaction(
            owner,
            new NamespaceId("sim"),
            new SymbolName("derived"),
            ActionOf<string>((ctx, tag) => AppendLog(ctx, tag)),
            TransactionPermissions.Schedulable,
            new(RejectionPolicy.MustSucceed, Valid<string>, Valid<int>));

        TransactionHandle pred1Handle = builder.RegisterTransaction(
            owner,
            new NamespaceId("sim"),
            new SymbolName("pred1"),
            ActionOf<string>((ctx, tag) =>
            {
                AppendLog(ctx, tag);
                _ = ctx.Schedule(derivedHandle, Pack("derived_from_pred1"), ctx.Now);
            }),
            TransactionPermissions.Predictable,
            new(RejectionPolicy.MustSucceed, Valid<string>, Valid<int>));

        TransactionHandle pred2Handle = builder.RegisterTransaction(
            owner,
            new NamespaceId("sim"),
            new SymbolName("pred2"),
            ActionOf<string>((ctx, tag) =>
            {
                // Pred2 必须能看到 Evolver 与 Pred1 在同一边界草稿 Current 上的修改，同时 ReadBefore 仍为空。
                Assert.Empty(ctx.ReadBefore(logKey).Unpack<List<string>>());
                Assert.Contains("evolver", ctx.Read(logKey).Unpack<List<string>>());
                Assert.Contains("pred1", ctx.Read(logKey).Unpack<List<string>>());
                AppendLog(ctx, tag);
                ctx.Write(boundaryDoneKey, Pack(true));
            }),
            TransactionPermissions.Predictable,
            new(RejectionPolicy.MustSucceed, Valid<string>, Valid<int>));

        TransactionHandle schedHandle = builder.RegisterTransaction(
            owner,
            new NamespaceId("sim"),
            new SymbolName("sched"),
            ActionOf<string>((ctx, tag) =>
            {
                AppendLog(ctx, tag);
                _ = ctx.Schedule(derivedHandle, Pack("derived_from_sched"), ctx.Now);
            }),
            TransactionPermissions.Schedulable,
            new(RejectionPolicy.MustSucceed, Valid<string>, Valid<int>));

        builder.RegisterEvolution(owner, (ctx, interval) =>
        {
            Assert.Equal(t0900, interval.Start);
            Assert.Equal(t0905, interval.End);
            AppendLog(ctx, "evolver");
        });

        builder.RegisterPrediction(owner, (state, now, horizon) =>
        {
            if (!state.Read(boundaryDoneKey).Unpack<bool>() && now < t0905 && t0905 <= horizon)
            {
                return
                [
                    PredictionCandidate.Create(t0905, pred1Handle, Pack("pred1")),
                    PredictionCandidate.Create(t0905, pred2Handle, Pack("pred2"))
                ];
            }

            return [];
        });

        builder.RegisterBoundaryCoordination(owner, (ctx, _) => AppendLog(ctx, "coordinator"));

        using KernelRuntime rt = builder.Build();
        RuntimeClient client = rt.CreateClient(owner);
        Assert.Equal(AdmissionStatus.Accepted, rt.Schedule(client, schedHandle, Pack("scheduled"), t0905).Status);

        AdvanceReceipt adv = rt.AdvanceTo(t0905);
        Assert.Equal(ExecutionStopReason.Completed, adv.StopReason);
        Assert.Equal(
            [
                "evolver",
                "pred1",
                "pred2",
                "coordinator",
                "scheduled",
                "derived_from_pred1",
                "derived_from_sched"
            ],
            rt.GetSnapshot().Read(logKey).Unpack<List<string>>());
    }

    /// <summary>
    /// F15：验证无预测器时的单纯区间演化、零长度操作（<c>AdvanceTo(Now)</c>/<c>Execute</c>/<c>Schedule</c>/<c>Cancel</c>）
    /// 零次演化调用，以及线性演化分段切分与整段推进的数学等价性。
    /// </summary>
    [Fact]
    public void F15_ZeroLengthOperationsAndLinearPiecewiseEquivalence_ShouldHold()
    {
        var t0 = InstantMinutes(0);
        var t3 = InstantMinutes(3);
        var t7 = InstantMinutes(7);
        var t10 = InstantMinutes(10);

        KernelRuntime CreateLinearRuntime(out StateHandle valKey, out StateHandle evoCountKey)
        {
            var b = new KernelRuntimeBuilder(new KernelRuntimeOptions
            {
                RuntimeId = new RuntimeId("f15.linear"),
                InitialInstant = t0
            });
            OwnerId owner = b.RegisterOwner(new NamespaceId("lin"), new SymbolName("integrator"));
            StateHandle vKey = b.RegisterState(owner, new SymbolName("value"), Pack(0), new(Valid<int>));
            StateHandle cKey = b.RegisterState(owner, new SymbolName("evo_count"), Pack(0), new(Valid<int>));
            b.RegisterEvolution(owner, (ctx, interval) =>
            {
                int mins = (int)interval.Duration.TotalMinutes;
                ctx.Write(vKey, Pack(ctx.ReadBefore(vKey).Unpack<int>() + mins * 5));
                ctx.Write(cKey, Pack(ctx.ReadBefore(cKey).Unpack<int>() + 1));
            });
            _ = b.RegisterTransaction(owner, new NamespaceId("lin"), new SymbolName("noop"), ActionOf<int>((_, _) => { }), TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable, new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));
            valKey = vKey;
            evoCountKey = cKey;
            return b.Build();
        }

        using KernelRuntime rtDirect = CreateLinearRuntime(out StateHandle valDirect, out StateHandle countDirect);
        using KernelRuntime rtSplit = CreateLinearRuntime(out StateHandle valSplit, out StateHandle countSplit);

        // 1. 零长度 AdvanceTo(Now) / Execute / Schedule / Cancel 绝对不触发演化回调。
        var noopHandle = default(TransactionHandle);
        var bZero = new KernelRuntimeBuilder(new KernelRuntimeOptions { InitialInstant = t0 });
        OwnerId zOwner = bZero.RegisterOwner(new NamespaceId("z"), new SymbolName("o"));
        StateHandle zEvoCalls = bZero.RegisterState(zOwner, new SymbolName("evo"), Pack(0), new(Valid<int>));
        bZero.RegisterEvolution(zOwner, (ctx, _) => ctx.Write(zEvoCalls, Pack(ctx.ReadBefore(zEvoCalls).Unpack<int>() + 1)));
        noopHandle = bZero.RegisterTransaction(zOwner, new NamespaceId("z"), new SymbolName("noop"), ActionOf<int>((_, _) => { }), TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable, new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));
        using KernelRuntime zRt = bZero.Build();
        RuntimeClient zClient = zRt.CreateClient(zOwner);

        Assert.Equal(ExecutionStopReason.Completed, zRt.AdvanceTo(t0).StopReason);
        Assert.Equal(ExecuteStatus.Committed, zRt.Execute(zClient, noopHandle, Pack(1)).Status);
        AdmissionReceipt sched = zRt.Schedule(zClient, noopHandle, Pack(1), t10);
        Assert.Equal(AdmissionStatus.Accepted, sched.Status);
        Assert.Equal(CancelStatus.Cancelled, zRt.Cancel(zClient, sched.WorkId!.Value).Status);
        Assert.Equal(0, zRt.GetSnapshot().Read(zEvoCalls).Unpack<int>());

        // 2. 整段 0->10 与分段 0->3->7->10 的线性积分结果必须完全一致。
        Assert.Equal(ExecutionStopReason.Completed, rtDirect.AdvanceTo(t10).StopReason);
        Assert.Equal(ExecutionStopReason.Completed, rtSplit.AdvanceTo(t3).StopReason);
        Assert.Equal(ExecutionStopReason.Completed, rtSplit.AdvanceTo(t7).StopReason);
        Assert.Equal(ExecutionStopReason.Completed, rtSplit.AdvanceTo(t10).StopReason);

        Assert.Equal(50, rtDirect.GetSnapshot().Read(valDirect).Unpack<int>());
        Assert.Equal(1, rtDirect.GetSnapshot().Read(countDirect).Unpack<int>());
        Assert.Equal(50, rtSplit.GetSnapshot().Read(valSplit).Unpack<int>());
        Assert.Equal(3, rtSplit.GetSnapshot().Read(countSplit).Unpack<int>());
    }

    /// <summary>
    /// F16：验证 09:01 边界演化或预测事务失败时，<c>Now</c> 保持 09:00、状态置为 <c>Faulted</c>，
    /// 绝不跳过失败边界推进至 09:02/09:10；同时验证 <c>TryClearFault</c> 恢复与 <c>Closed</c> 不可复活契约。
    /// </summary>
    [Fact]
    public void F16_BoundaryFailureAt0901_ShouldFaultAt0900NeverSkipAndSupportClearFaultUntilClosed()
    {
        var t0900 = InstantMinutes(9 * 60);
        var t0901 = InstantMinutes(9 * 60 + 1);
        var t0902 = InstantMinutes(9 * 60 + 2);
        var t0910 = InstantMinutes(9 * 60 + 10);

        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("f16.runtime"),
            InitialInstant = t0900
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("sim"), new SymbolName("ctrl"));
        StateHandle armedFaultKey = builder.RegisterState(owner, new SymbolName("armed_fault"), Pack(true), new(Valid<bool>));
        StateHandle schedRanKey = builder.RegisterState(owner, new SymbolName("sched_ran"), Pack(false), new(Valid<bool>));

        TransactionHandle predCrash = builder.RegisterTransaction(
            owner,
            new NamespaceId("sim"),
            new SymbolName("pred_crash"),
            ActionOf<int>((ctx, _) =>
            {
                if (ctx.Read(armedFaultKey).Unpack<bool>())
                {
                    throw new InvalidOperationException("Boundary fault at 09:01!");
                }
            }),
            TransactionPermissions.Predictable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        TransactionHandle schedWork = builder.RegisterTransaction(
            owner,
            new NamespaceId("sim"),
            new SymbolName("sched_0902"),
            ActionOf<int>((ctx, _) => ctx.Write(schedRanKey, Pack(true))),
            TransactionPermissions.Schedulable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        TransactionHandle repairTx = builder.RegisterTransaction(
            owner,
            new NamespaceId("sim"),
            new SymbolName("repair"),
            ActionOf<bool>((ctx, armed) => ctx.Write(armedFaultKey, Pack(armed))),
            TransactionPermissions.ExternalExecutable,
            new(RejectionPolicy.MustSucceed, Valid<bool>, Valid<int>));

        builder.RegisterPrediction(owner, (state, now, horizon) =>
        {
            if (state.Read(armedFaultKey).Unpack<bool>() && now < t0901 && t0901 <= horizon)
            {
                return [PredictionCandidate.Create(t0901, predCrash, Pack(1))];
            }

            return [];
        });

        using KernelRuntime rt = builder.Build();
        RuntimeClient client = rt.CreateClient(owner);
        WorkId schedId = rt.Schedule(client, schedWork, Pack(1), t0902).WorkId!.Value;

        // 1. 09:01 边界失败：停在 09:00，Faulted，绝不跳去 09:02 或 09:10。
        AdvanceReceipt advFault = rt.AdvanceTo(t0910);
        Assert.Equal(ExecutionStopReason.Faulted, advFault.StopReason);
        Assert.Equal(t0900, advFault.EndNow);
        Assert.Equal(RuntimeStatus.Faulted, rt.Status);
        Assert.False(rt.GetSnapshot().Read(schedRanKey).Unpack<bool>());

        // 2. Faulted 状态下，Step/AdvanceTo/Execute/Schedule/Cancel 均保持 Faulted（即使 target < Now 也优先返回 Faulted）。
        Assert.Equal(ExecutionStopReason.Faulted, rt.Step(t0910).StopReason);
        Assert.Equal(ExecutionStopReason.Faulted, rt.AdvanceTo(t0900 - TimeSpan.FromTicks(1)).StopReason);
        Assert.Equal(ExecuteStatus.Faulted, rt.Execute(client, repairTx, Pack(false)).Status);
        Assert.Equal(AdmissionStatus.Faulted, rt.Schedule(client, schedWork, Pack(2), t0910).Status);
        Assert.Equal(CancelStatus.Faulted, rt.Cancel(client, schedId).Status);

        // 3. TryClearFault 清除故障后执行修复并重推至 09:10，随后测试 Close 不可被 TryClearFault 复活。
        Assert.True(rt.TryClearFault(out string? diag));
        Assert.Contains("09:01", diag, StringComparison.Ordinal);
        Assert.Equal(RuntimeStatus.Running, rt.Status);
        Assert.False(rt.TryClearFault(out _));

        Assert.Equal(ExecuteStatus.Committed, rt.Execute(client, repairTx, Pack(false)).Status);
        AdvanceReceipt recovered = rt.AdvanceTo(t0910);
        Assert.Equal(ExecutionStopReason.Completed, recovered.StopReason);
        Assert.Equal(t0910, recovered.EndNow);
        Assert.True(rt.GetSnapshot().Read(schedRanKey).Unpack<bool>());

        rt.Close();
        Assert.Equal(RuntimeStatus.Closed, rt.Status);
        Assert.False(rt.TryClearFault(out _));
        Assert.Equal(RuntimeStatus.Closed, rt.Status);
    }

    /// <summary>
    /// F17：验证递归同刻 <c>Schedule(Now)</c> 命中 <c>MaxSameInstantWork</c> 后，
    /// 重复调用 <c>AdvanceTo(Now)</c> 保持 <c>BudgetExhausted</c>；显式 <c>GrantExtraSameInstantWork</c> 与正时间推进
    /// 均正确放行/重置；以及深层递归 <c>Invoke</c> 超出 <c>MaxInvokeDepth</c> 干净故障。
    /// </summary>
    [Fact]
    public void F17_SameInstantWorkBudgetAndInvokeDepth_ShouldEnforceLimitsAndPreserveAcrossAdvances()
    {
        var t0 = InstantMinutes(1);
        var t1 = InstantMinutes(2);

        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("f17.runtime"),
            InitialInstant = t0,
            MaxSameInstantWork = 3,
            MaxInvokeDepth = 2
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("sim"), new SymbolName("loop"));
        StateHandle runsKey = builder.RegisterState(owner, new SymbolName("runs"), Pack(0), new(Valid<int>));

        TransactionHandle chain = default;
        chain = builder.RegisterTransaction(
            owner,
            new NamespaceId("sim"),
            new SymbolName("chain"),
            ActionOf<int>((ctx, remaining) =>
            {
                ctx.Write(runsKey, Pack(ctx.Read(runsKey).Unpack<int>() + 1));
                if (remaining > 0)
                {
                    _ = ctx.Schedule(chain, Pack(remaining - 1), ctx.Now);
                }
            }),
            TransactionPermissions.All,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        TransactionHandle deepInvoke = default;
        deepInvoke = builder.RegisterTransaction(
            owner,
            new NamespaceId("sim"),
            new SymbolName("deep"),
            FunctionOf<int, int>((ctx, depth) => depth <= 0 ? 0 : ctx.Invoke(deepInvoke, Pack(depth - 1)).Result.Unpack<int>() + 1),
            TransactionPermissions.All,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        using KernelRuntime rt = builder.Build();
        RuntimeClient client = rt.CreateClient(owner);
        Assert.Equal(AdmissionStatus.Accepted, rt.Schedule(client, chain, Pack(4), t0).Status); // 共 5 次执行

        // 1. 第一次推进至 t1：最多执行 3 个同刻工作后因 MaxSameInstantWork=3 返回 BudgetExhausted，停在 t0。
        AdvanceReceipt adv1 = rt.AdvanceTo(t1);
        Assert.Equal(ExecutionStopReason.BudgetExhausted, adv1.StopReason);
        Assert.Equal(t0, adv1.EndNow);
        Assert.Equal(3, rt.GetSnapshot().Read(runsKey).Unpack<int>());

        // 2. 不授予额外额度再次调用 AdvanceTo(t0) 或 AdvanceTo(t1) 必须保持 BudgetExhausted（计数跨调用保持）。
        Assert.Equal(ExecutionStopReason.BudgetExhausted, rt.AdvanceTo(t0).StopReason);
        Assert.Equal(ExecutionStopReason.BudgetExhausted, rt.AdvanceTo(t1).StopReason);
        Assert.Equal(3, rt.GetSnapshot().Read(runsKey).Unpack<int>());

        // 3. 显式授予 +2 额外同刻额度后，剩余 2 个工作完成并推进至 t1（且正时间推进重置计数与额外额度）。
        rt.GrantExtraSameInstantWork(2);
        AdvanceReceipt adv2 = rt.AdvanceTo(t1);
        Assert.Equal(ExecutionStopReason.Completed, adv2.StopReason);
        Assert.Equal(t1, adv2.EndNow);
        Assert.Equal(5, rt.GetSnapshot().Read(runsKey).Unpack<int>());

        // 4. 在新时刻 t1 再次运行 3 次同刻工作确认计数已在正时间推进时归零。
        Assert.Equal(AdmissionStatus.Accepted, rt.Schedule(client, chain, Pack(2), t1).Status);
        Assert.Equal(ExecutionStopReason.Completed, rt.AdvanceTo(t1).StopReason);
        Assert.Equal(8, rt.GetSnapshot().Read(runsKey).Unpack<int>());

        // 5. 推进至 t2 重置同刻计数后，嵌套 Invoke 超出 MaxInvokeDepth=2 干净进入 Faulted。
        Assert.Equal(ExecutionStopReason.Completed, rt.AdvanceTo(InstantMinutes(3)).StopReason);
        ExecuteReceipt deepFail = rt.Execute(client, deepInvoke, Pack(2));
        Assert.Equal(ExecuteStatus.Faulted, deepFail.Status);
        Assert.Equal(RuntimeStatus.Faulted, rt.Status);
    }

    /// <summary>
    /// F18：验证 <c>Consumable</c> 拒绝发布 <c>RejectionSettlement</c>、<c>MustSucceed</c> 拒绝保留根与工作并故障、
    /// <c>Cancel</c> 原子移除工作，以及严格前置优先级（<c>target &lt; Now</c> 抛异常不损坏根与状态、并发/重入防御）。
    /// </summary>
    [Fact]
    public void F18_RejectionSettlementCancelAndPreconditionPrecedence_ShouldHold()
    {
        var t0 = InstantMinutes(10);
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("f18.runtime"),
            InitialInstant = t0
        });

        OwnerId ownerA = builder.RegisterOwner(new NamespaceId("biz"), new SymbolName("owner_a"));
        OwnerId ownerB = builder.RegisterOwner(new NamespaceId("biz"), new SymbolName("owner_b"));
        StateHandle valKey = builder.RegisterState(ownerA, new SymbolName("val"), Pack(100), new(Valid<int>));

        TransactionHandle rejectable = builder.RegisterTransaction(
            ownerA,
            new NamespaceId("biz"),
            new SymbolName("work"),
            FunctionOf<bool, int>((ctx, shouldReject) =>
            {
                ctx.Write(valKey, Pack(999));
                if (shouldReject)
                {
                    ctx.Reject("BIZ_NOPE", "rejected cleanly");
                }

                return 42;
            }),
            TransactionPermissions.All,
            new(RejectionPolicy.Consumable, Valid<bool>, Valid<int>));

        KernelRuntime? capturedRuntime = null;
        RuntimeClient? capturedClientA = null;
        WorkId? stagedInsideReentrant = null;
        TransactionHandle reentrantAttempt = builder.RegisterTransaction(
            ownerA,
            new NamespaceId("biz"),
            new SymbolName("reentrant"),
            ActionOf<int>((ctx, _) =>
            {
                // R31-F04：回调先写入状态并安排工作，随后重入调用运行时并捕获异常；
                // 重入必须不可逆投毒整根事务并回滚全部写入与调度。
                ctx.Write(valKey, Pack(777));
                stagedInsideReentrant = ctx.Schedule(rejectable, Pack(false), t0 + TimeSpan.FromMinutes(2));
                Assert.Throws<InvalidOperationException>(() => capturedRuntime!.Step(t0));
                Assert.Throws<InvalidOperationException>(() => capturedRuntime!.Schedule(capturedClientA!, rejectable, Pack(false), t0));
                Assert.Throws<InvalidOperationException>(() => capturedRuntime!.AdvanceTo(t0));
            }),
            TransactionPermissions.ExternalExecutable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        using KernelRuntime rt = builder.Build();
        RuntimeClient clientA = rt.CreateClient(ownerA);
        RuntimeClient clientB = rt.CreateClient(ownerB);
        capturedRuntime = rt;
        capturedClientA = clientA;

        // 1. R31-F04：回调重入即使被 catch，仍必须 Faulted 且完全回滚 valKey=777 与内部安排工作。
        ExecuteReceipt reentrantReceipt = rt.Execute(clientA, reentrantAttempt, Pack(1));
        Assert.Equal(ExecuteStatus.Faulted, reentrantReceipt.Status);
        Assert.Equal(RuntimeStatus.Faulted, rt.Status);
        Assert.Equal(100, rt.GetSnapshot().Read(valKey).Unpack<int>());
        Assert.NotNull(stagedInsideReentrant);
        Assert.DoesNotContain(rt.GetPendingWorkSnapshot(), d => d.Id == stagedInsideReentrant!.Value);

        // 清除故障并取消该故障工作项后继续验证后续矩阵。
        Assert.True(rt.TryClearFault(out _));
        Assert.Equal(CancelStatus.Cancelled, rt.Cancel(clientA, reentrantReceipt.WorkId!.Value).Status);
        Assert.Empty(rt.GetPendingWorkSnapshot());
        Assert.Equal(RuntimeStatus.Running, rt.Status);

        // 2. target < Now 抛出 ArgumentOutOfRangeException，且不更改状态为 Faulted。
        Assert.Throws<ArgumentOutOfRangeException>(() => rt.Step(t0 - TimeSpan.FromTicks(1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => rt.AdvanceTo(t0 - TimeSpan.FromTicks(1)));
        Assert.Equal(RuntimeStatus.Running, rt.Status);

        // 3. Consumable Execute 显式拒绝 -> ExecuteStatus.Rejected，丢弃 val=999，发布 RejectionSettlement 提交。
        ExecuteReceipt consumableRes = rt.Execute(clientA, rejectable, Pack(true));
        Assert.Equal(ExecuteStatus.Rejected, consumableRes.Status);
        Assert.Equal("BIZ_NOPE", consumableRes.Rejection!.Code);
        Assert.Equal(consumableRes.AdmissionRevision.Value + 1, consumableRes.SettlementRevision.Value);
        Assert.Equal(100, rt.GetSnapshot().Read(valKey).Unpack<int>());
        Assert.Empty(rt.GetPendingWorkSnapshot());
        CommitHistoryPage history = rt.ReadCommitHistory(consumableRes.SettlementRevision);
        Assert.Equal(CommitSource.RejectionSettlement, history.Commits.Single().Source);

        // 4. Cancel 矩阵：Cancelled / Unauthorized / NotFound / Invalid。
        WorkId w1 = rt.Schedule(clientA, rejectable, Pack(false), t0 + TimeSpan.FromMinutes(1)).WorkId!.Value;
        Assert.Equal(CancelStatus.Unauthorized, rt.Cancel(clientB, w1).Status);
        Assert.Equal(CancelStatus.Invalid, rt.Cancel(clientA, default(WorkId)).Status);
        Assert.Equal(CancelStatus.Invalid, rt.CancelAsAdmin(default(WorkId)).Status);
        Assert.Equal(CancelStatus.Cancelled, rt.Cancel(clientA, w1).Status);
        Assert.Equal(CancelStatus.NotFound, rt.Cancel(clientA, w1).Status);

        // 5. MustSucceed 拒绝保留待处理工作并进入 Faulted。
        WorkId mustWork = rt.Schedule(clientA, rejectable, Pack(true), t0, RejectionPolicy.MustSucceed).WorkId!.Value;
        Assert.Equal(ExecutionStopReason.Faulted, rt.AdvanceTo(t0).StopReason);
        Assert.Equal(RuntimeStatus.Faulted, rt.Status);
        Assert.Contains(rt.GetPendingWorkSnapshot(), d => d.Id == mustWork);
        Assert.Equal(100, rt.GetSnapshot().Read(valKey).Unpack<int>());
    }

    /// <summary>
    /// F22：验证两个独立运行时实例在完全相同的配置与输入序列下产生比特级一致的 <c>Now</c>、
    /// <c>Revision</c>、待处理工作、提交历史与状态快照。
    /// </summary>
    [Fact]
    public void F22_TwoIndependentRuntimesWithIdenticalInputs_ShouldProduceIdenticalTrajectory()
    {
        (KernelRuntime Runtime, RuntimeClient Client, StateHandle ScoreKey, TransactionHandle AddTx) BuildInstance()
        {
            var b = new KernelRuntimeBuilder(new KernelRuntimeOptions
            {
                RuntimeId = new RuntimeId("f22.deterministic"),
                InitialInstant = InstantMinutes(0)
            });
            OwnerId owner = b.RegisterOwner(new NamespaceId("sim"), new SymbolName("actor"));
            StateHandle scoreKey = b.RegisterState(owner, new SymbolName("score"), Pack(10), new(Valid<int>));
            TransactionHandle addTx = b.RegisterTransaction(
                owner,
                new NamespaceId("sim"),
                new SymbolName("add"),
                FunctionOf<int, int>((ctx, delta) =>
                {
                    int next = ctx.Read(scoreKey).Unpack<int>() + delta;
                    ctx.Write(scoreKey, Pack(next));
                    return next;
                }),
                TransactionPermissions.All,
                new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

            b.RegisterEvolution(owner, (ctx, interval) =>
                ctx.Write(scoreKey, Pack(ctx.ReadBefore(scoreKey).Unpack<int>() + (int)interval.Duration.TotalMinutes)));

            b.RegisterPrediction(owner, (state, now, horizon) =>
            {
                var nextAt = InstantMinutes(5);
                return state.Read(scoreKey).Unpack<int>() < 50 && now < nextAt && nextAt <= horizon
                    ? [PredictionCandidate.Create(nextAt, addTx, Pack(7))]
                    : [];
            });

            KernelRuntime built = b.Build();
            return (built, built.CreateClient(owner), scoreKey, addTx);
        }

        var (rt1, client1, key1, tx1) = BuildInstance();
        var (rt2, client2, key2, tx2) = BuildInstance();
        using var d1 = rt1;
        using var d2 = rt2;

        static (ExecuteReceipt Exec, AdvanceReceipt Adv1, AdmissionReceipt Sched, AdvanceReceipt Adv2) Drive(
            KernelRuntime rt,
            RuntimeClient client,
            TransactionHandle tx)
        {
            ExecuteReceipt exec = rt.Execute(client, tx, Pack(3));
            AdvanceReceipt adv1 = rt.AdvanceTo(InstantMinutes(6));
            AdmissionReceipt sched = rt.Schedule(client, tx, Pack(11), InstantMinutes(8));
            AdvanceReceipt adv2 = rt.AdvanceTo(InstantMinutes(10));
            return (exec, adv1, sched, adv2);
        }

        var r1 = Drive(rt1, client1, tx1);
        var r2 = Drive(rt2, client2, tx2);

        Assert.Equal(r1.Exec.Result.Unpack<int>(), r2.Exec.Result.Unpack<int>());
        Assert.Equal(rt1.Now, rt2.Now);
        Assert.Equal(rt1.Revision, rt2.Revision);
        Assert.Equal(rt1.GetSnapshot().Read(key1).Unpack<int>(), rt2.GetSnapshot().Read(key2).Unpack<int>());
        Assert.Equal(rt1.GetPendingWorkSnapshot().Count, rt2.GetPendingWorkSnapshot().Count);

        CommitHistoryPage h1 = rt1.ReadCommitHistory(new Revision(1));
        CommitHistoryPage h2 = rt2.ReadCommitHistory(new Revision(1));
        Assert.Equal(h1.Commits.Select(c => (c.Revision, c.Instant, c.Source, c.Outcome)),
                     h2.Commits.Select(c => (c.Revision, c.Instant, c.Source, c.Outcome)));
    }

    /// <summary>
    /// F23 &amp; F24：验证关闭后操作拦截、提交历史环形覆盖缺口报告（<c>HasGap</c>）、
    /// 装配期约束/参数校验及并行驱动线程防线（使用 <see cref="ManualResetEventSlim"/> 同步，零 Sleep）。
    /// </summary>
    [Fact]
    public async Task F23AndF24_ClosedBoundsHistoryGapBuilderGuardsAndConcurrentDriverGuard_ShouldHold()
    {
        // 1. 非法配置、初始违背约束与单次 Build 限制。
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            _ = new KernelRuntimeBuilder(new KernelRuntimeOptions { MaxPendingWork = 0 }));
        Assert.Throws<ArgumentException>(() =>
            _ = new KernelRuntimeBuilder(new KernelRuntimeOptions { RuntimeId = default }));

        var badInitBuilder = new KernelRuntimeBuilder();
        OwnerId badOwner = badInitBuilder.RegisterOwner(new NamespaceId("ns"), new SymbolName("o"));
        StateHandle negKey = badInitBuilder.RegisterState(badOwner, new SymbolName("neg"), Pack(-1), new(Valid<int>));
        badInitBuilder.RegisterConstraint("Positive", v =>
        {
            if (v.Current.Read(negKey).Unpack<int>() < 0)
            {
                throw new InvalidOperationException("Initial state must be non-negative.");
            }
        });
        Assert.Throws<InvalidOperationException>(() => badInitBuilder.Build());
        Assert.Throws<InvalidOperationException>(() => badInitBuilder.Build());

        // 2. 有界提交历史缓冲区容量 = 2，产生 4 笔提交后验证 HasGap 检测、MaxPendingWork=1 与并发驱动防线。
        var t0 = InstantMinutes(0);
        var b = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("f23.hist"),
            InitialInstant = t0,
            CommitHistoryCapacity = 2,
            MaxPendingWork = 1
        });
        OwnerId owner = b.RegisterOwner(new NamespaceId("ns"), new SymbolName("o"));
        StateHandle valKey = b.RegisterState(owner, new SymbolName("val"), Pack(0), new(Valid<int>));

        using var enteredHandler = new ManualResetEventSlim(false);
        using var allowExitHandler = new ManualResetEventSlim(false);

        TransactionHandle blockingTx = b.RegisterTransaction(
            owner,
            new NamespaceId("ns"),
            new SymbolName("step"),
            FunctionOf<int, int>((ctx, x) =>
            {
                if (x == 999)
                {
                    enteredHandler.Set();
                    allowExitHandler.Wait();
                }

                ctx.Write(valKey, Pack(x));
                return x;
            }),
            TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        using KernelRuntime rt = b.Build();
        RuntimeClient client = rt.CreateClient(owner);

        // 产生 4 笔提交 (Rev 1..4)
        Assert.Equal(ExecuteStatus.Committed, rt.Execute(client, blockingTx, Pack(1)).Status);
        Assert.Equal(ExecuteStatus.Committed, rt.Execute(client, blockingTx, Pack(2)).Status);

        CommitHistoryPage gappedPage = rt.ReadCommitHistory(new Revision(1));
        Assert.True(gappedPage.HasGap);
        Assert.Equal(new Revision(3), gappedPage.EarliestRetainedRevision);
        Assert.Equal(new Revision(4), gappedPage.LatestRevision);
        Assert.Equal([new Revision(3), new Revision(4)], gappedPage.Commits.Select(c => c.Revision).ToArray());

        CommitHistoryPage exactPage = rt.ReadCommitHistory(new Revision(3));
        Assert.False(exactPage.HasGap);

        // MaxPendingWork = 1 上限测试。
        WorkId scheduled1 = rt.Schedule(client, blockingTx, Pack(10), t0 + TimeSpan.FromMinutes(1)).WorkId!.Value;
        AdmissionReceipt overflowSched = rt.Schedule(client, blockingTx, Pack(20), t0 + TimeSpan.FromMinutes(1));
        Assert.Equal(AdmissionStatus.BudgetExhausted, overflowSched.Status);
        Assert.Equal(CancelStatus.Cancelled, rt.Cancel(client, scheduled1).Status);

        // R31-F04 并发双驱动防线（零 Sleep）：无关线程竞争抛出 InvalidOperationException，但绝不毒化合法驱动线程事务。
        Task<ExecuteReceipt> driverTask = Task.Run(() => rt.Execute(client, blockingTx, Pack(999)));
        enteredHandler.Wait();
        Assert.Throws<InvalidOperationException>(() => rt.Step(t0));
        Assert.Throws<InvalidOperationException>(() => rt.AdvanceTo(t0));
        Assert.Throws<InvalidOperationException>(() => rt.Execute(client, blockingTx, Pack(123)));
        // 尚在直接驱动回调时不得授予新租约，否则宿主在第一次接纳时就会与原驱动竞争。
        Exception? leaseError;
        try
        {
            leaseError = Record.Exception(() =>
            {
                using var racingLease = rt.AcquireDriverLease();
            });
        }
        finally
        {
            allowExitHandler.Set();
        }
        ExecuteReceipt driverReceipt = await driverTask;
        Assert.Equal(ExecuteStatus.Committed, driverReceipt.Status);
        Assert.IsType<InvalidOperationException>(leaseError);
        Assert.Equal(999, driverReceipt.Result.Unpack<int>());
        Assert.Equal(999, rt.GetSnapshot().Read(valKey).Unpack<int>());
        Assert.Equal(RuntimeStatus.Running, rt.Status);

        // Close 后全面阻断写与推进。
        rt.Close();
        Assert.Equal(ExecutionStopReason.Closed, rt.Step(t0 + TimeSpan.FromMinutes(5)).StopReason);
        Assert.Equal(ExecutionStopReason.Closed, rt.AdvanceTo(t0 + TimeSpan.FromMinutes(5)).StopReason);
        Assert.Equal(ExecuteStatus.Closed, rt.Execute(client, blockingTx, Pack(1)).Status);
        Assert.Equal(AdmissionStatus.Closed, rt.Schedule(client, blockingTx, Pack(1), t0).Status);
        Assert.Equal(CancelStatus.Closed, rt.Cancel(client, scheduled1).Status);
        Assert.Throws<InvalidOperationException>(() => rt.GrantExtraSameInstantWork(1));
    }
}
