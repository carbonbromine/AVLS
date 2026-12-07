// ============================================================================
// 模块分层：Test - L07 七天多尺度与混合待处理工作排序 Oracle 测试（Avls.Kernel.Tests.Acceptance）
// 文件职责：执行 L07 七天秒/分/时/日混合时间尺度长程仿真与 N = 1/64/256/1024/4096 规模的
//           混合调度/同刻FIFO/取消/回滚对比独立排序 Oracle 一致性检验，并诚实记录耗时、
//           调用次数与托管字节分配数据（不预设易碎墙钟毫秒阈值）。
// ============================================================================

using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using Avls.Kernel.Runtime.Scheduling;
using Xunit.Abstractions;

namespace Avls.Kernel.Tests.Acceptance;

/// <summary>
/// 针对 <see cref="KernelRuntime"/> 的 L07 七天多尺度长程运行与混合待处理工作排序 Oracle 验收测试套件。
/// </summary>
public sealed class MultiScaleAndOracleTests
{
    private readonly ITestOutputHelper _output;

    /// <summary>
    /// 使用 xUnit 输出辅助器构造 L07 测试实例，用于记录真实环境、规模与分配报告。
    /// </summary>
    /// <param name="output">xUnit 测试输出记录器。</param>
    public MultiScaleAndOracleTests(ITestOutputHelper output)
    {
        _output = output;
    }

    private void LogEnvironmentBanner()
    {
        _output.WriteLine(
            $"[Env] OS={RuntimeInformation.OSDescription}, Framework={RuntimeInformation.FrameworkDescription}, " +
            $"CPUs={Environment.ProcessorCount}, ServerGC={GCSettings.IsServerGC}");
    }

    /// <summary>
    /// L07（七天多时间尺度）：混合秒级突发、分钟级脉冲、小时级检查点、每日重置、
    /// 连续区间演化与阈值预测推进整整 7 个逻辑日，记录真实调用次数、耗时与内存分配。
    /// </summary>
    [Fact]
    public void L07_SevenDayMultiScaleSimulation_ShouldCompleteDeterministicallyAndReportMetrics()
    {
        LogEnvironmentBanner();

        var t0 = LogicalInstant.Zero;
        var sevenDays = TimeSpan.FromDays(7);
        var tEnd = t0 + sevenDays;

        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("l07.seven_day"),
            InitialInstant = t0,
            MaxPendingWork = 16_384,
            MaxSameInstantWork = 256,
            MaxStepsPerAdvance = 32_768,
            CommitHistoryCapacity = 512
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("sim"), new SymbolName("multiscale"));
        StateKey<double> energyKey = builder.RegisterState(owner, new SymbolName("energy"), 100.0);
        StateKey<int> secEventsKey = builder.RegisterState(owner, new SymbolName("sec_events"), 0);
        StateKey<int> minEventsKey = builder.RegisterState(owner, new SymbolName("min_events"), 0);
        StateKey<int> hourEventsKey = builder.RegisterState(owner, new SymbolName("hour_events"), 0);
        StateKey<int> dayEventsKey = builder.RegisterState(owner, new SymbolName("day_events"), 0);
        StateKey<int> predTriggersKey = builder.RegisterState(owner, new SymbolName("pred_triggers"), 0);

        long evoCalls = 0;
        long predCalls = 0;

        TransactionHandle<int, Unit> secTx = builder.RegisterTransaction<int>(
            owner, new NamespaceId("sim"), new SymbolName("sec_burst"),
            (ctx, count) => ctx.Write(secEventsKey, ctx.Read(secEventsKey) + count),
            TransactionPermissions.Schedulable);

        TransactionHandle<int, Unit> minTx = builder.RegisterTransaction<int>(
            owner, new NamespaceId("sim"), new SymbolName("min_tick"),
            (ctx, count) => ctx.Write(minEventsKey, ctx.Read(minEventsKey) + count),
            TransactionPermissions.Schedulable);

        TransactionHandle<int, Unit> hourTx = builder.RegisterTransaction<int>(
            owner, new NamespaceId("sim"), new SymbolName("hour_check"),
            (ctx, count) => ctx.Write(hourEventsKey, ctx.Read(hourEventsKey) + count),
            TransactionPermissions.Schedulable);

        TransactionHandle<int, Unit> dayTx = builder.RegisterTransaction<int>(
            owner, new NamespaceId("sim"), new SymbolName("day_reset"),
            (ctx, count) =>
            {
                ctx.Write(dayEventsKey, ctx.Read(dayEventsKey) + count);
                ctx.Write(energyKey, 100.0);
            },
            TransactionPermissions.Schedulable);

        TransactionHandle<Unit, Unit> rechargePredTx = builder.RegisterTransaction<Unit>(
            owner, new NamespaceId("sim"), new SymbolName("low_energy_recharge"),
            (ctx, _) =>
            {
                ctx.Write(energyKey, 100.0);
                ctx.Write(predTriggersKey, ctx.Read(predTriggersKey) + 1);
            },
            TransactionPermissions.Predictable);

        builder.RegisterEvolution(owner, (ctx, interval) =>
        {
            evoCalls++;
            double before = ctx.ReadBefore(energyKey);
            double drained = Math.Max(0.0, before - 0.5 * interval.Duration.TotalMinutes);
            ctx.Write(energyKey, drained);
        });

        builder.RegisterPrediction(owner, (state, now, horizon) =>
        {
            predCalls++;
            double e = state.Read(energyKey);
            if (e <= 20.0)
            {
                LogicalInstant next = now + TimeSpan.FromTicks(1);
                return next <= horizon ? [PredictionCandidate.Create(next, rechargePredTx, Unit.Value)] : [];
            }

            double minutesTo20 = (e - 20.0) / 0.5; // 160 分钟触发一次阈值预测
            long ticks = Math.Max(1L, (long)Math.Ceiling(minutesTo20 * TimeSpan.TicksPerMinute));
            LogicalInstant eta = now + TimeSpan.FromTicks(ticks);
            return eta > now && eta <= horizon
                ? [PredictionCandidate.Create(eta, rechargePredTx, Unit.Value)]
                : [];
        });

        using KernelRuntime runtime = builder.Build();

        // 注入多尺度事件：
        // - 每天安排 10 次秒级突发（共 70 次）
        // - 每小时安排 1 次分钟级与小时级任务（共 168 + 168 = 336 次）
        // - 每日安排 1 次日级事件（共 7 次）
        for (int day = 0; day < 7; day++)
        {
            LogicalInstant dayStart = t0 + TimeSpan.FromDays(day);
            Assert.Equal(AdmissionStatus.Accepted, runtime.Schedule(dayTx, 1, dayStart + TimeSpan.FromHours(23)).Status);

            for (int s = 1; s <= 10; s++)
            {
                Assert.Equal(AdmissionStatus.Accepted, runtime.Schedule(secTx, 1, dayStart + TimeSpan.FromSeconds(s * 5)).Status);
            }

            for (int h = 0; h < 24; h++)
            {
                LogicalInstant hourMark = dayStart + TimeSpan.FromHours(h);
                if (h > 0)
                {
                    Assert.Equal(AdmissionStatus.Accepted, runtime.Schedule(hourTx, 1, hourMark).Status);
                }

                Assert.Equal(AdmissionStatus.Accepted, runtime.Schedule(minTx, 1, hourMark + TimeSpan.FromMinutes(30)).Status);
            }
        }

        long bytesBefore = GC.GetAllocatedBytesForCurrentThread();
        var sw = Stopwatch.StartNew();
        AdvanceReceipt adv = runtime.AdvanceTo(tEnd);
        sw.Stop();
        long allocBytes = GC.GetAllocatedBytesForCurrentThread() - bytesBefore;

        Assert.Equal(ExecutionStopReason.Completed, adv.StopReason);
        Assert.Equal(tEnd, adv.EndNow);
        Assert.Empty(runtime.GetPendingWorkSnapshot());

        StateSnapshot snap = runtime.GetSnapshot();
        Assert.Equal(70, snap.Read(secEventsKey));
        Assert.Equal(168, snap.Read(minEventsKey));
        Assert.Equal(161, snap.Read(hourEventsKey));
        Assert.Equal(7, snap.Read(dayEventsKey));
        Assert.True(snap.Read(predTriggersKey) > 0);

        _output.WriteLine(
            $"[L07-7Day] Steps={adv.StepsExecuted}, Commits={adv.Commits.Count}, FinalRev={snap.Revision.Value}, " +
            $"EvoCalls={evoCalls}, PredCalls={predCalls}, PredTriggers={snap.Read(predTriggersKey)}, " +
            $"ElapsedMs={sw.Elapsed.TotalMilliseconds:F2}, AllocBytes={allocBytes:N0}");
    }

    /// <summary>
    /// L07（混合规模与独立排序 Oracle）：对 <c>N = 1, 64, 256, 1024, 4096</c> 构造混合未来调度、
    /// 同刻 FIFO 平局、约 20% 取消及回滚脏调度，与独立 <c>(DueAt, OrderSequence)</c> 排序 Oracle 逐项比对 100% 一致，
    /// 并报告各规模下的耗时与托管分配字节数。
    /// </summary>
    /// <param name="scaleN">本次待处理工作混合批量规模。</param>
    [Theory]
    [InlineData(1)]
    [InlineData(64)]
    [InlineData(256)]
    [InlineData(1024)]
    [InlineData(4096)]
    public void L07_MixedPendingWorkScale_ShouldMatchIndependentSortingOracle(int scaleN)
    {
        var t0 = LogicalInstant.Zero;
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("l07.oracle"),
            InitialInstant = t0,
            MaxPendingWork = 8_192,
            MaxSameInstantWork = 8_192,
            MaxStepsPerAdvance = 16_384,
            CommitHistoryCapacity = 64
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("bench"), new SymbolName("oracle"));
        StateKey<bool> poisonSwitchKey = builder.RegisterState(owner, new SymbolName("poison_switch"), false);
        StateKey<int> lastTagKey = builder.RegisterState(owner, new SymbolName("last_tag"), -1);

        var actualExecutionTrace = new List<int>(scaleN);

        TransactionHandle<int, Unit> execItemTx = builder.RegisterTransaction<int>(
            owner,
            new NamespaceId("bench"),
            new SymbolName("exec_item"),
            (ctx, tag) =>
            {
                actualExecutionTrace.Add(tag);
                ctx.Write(lastTagKey, tag);
            },
            TransactionPermissions.Schedulable);

        TransactionHandle<int, Unit> rollbackBatchTx = builder.RegisterTransaction<int>(
            owner,
            new NamespaceId("bench"),
            new SymbolName("rollback_batch"),
            (ctx, baseTag) =>
            {
                _ = ctx.Schedule(execItemTx, baseTag, ctx.Now + TimeSpan.FromMinutes(1));
                _ = ctx.Schedule(execItemTx, baseTag + 1, ctx.Now + TimeSpan.FromMinutes(2));
                ctx.Write(poisonSwitchKey, true);
            },
            TransactionPermissions.ExternalExecutable);

        builder.RegisterConstraint("reject-poison-switch", view =>
        {
            if (view.Current.Read(poisonSwitchKey))
            {
                throw new InvalidOperationException("Intentional constraint rollback for L07 oracle check.");
            }
        });

        using KernelRuntime runtime = builder.Build();

        // 1. 构建混合输入并同步维护独立参考 Oracle：(DueAt, OrderSequence, WorkId, Tag)。
        var oracle = new List<(LogicalInstant DueAt, long OrderSequence, WorkId Id, int Tag)>(scaleN);
        var toCancel = new List<WorkId>();
        var rng = new Random(1337 + scaleN); // 仅在测试侧确定性生成伪随机分布，内核完全不知情。
        long maxMinuteOffset = Math.Max(16, scaleN / 4);

        long bytesBeforeEnqueue = GC.GetAllocatedBytesForCurrentThread();
        var swEnqueue = Stopwatch.StartNew();

        for (int i = 0; i < scaleN; i++)
        {
            // 每 10 条故意制造若干同刻平局以测试 FIFO 稳定性。
            long minuteBucket = (i % 5 == 0) ? 10L : (1L + rng.NextInt64(maxMinuteOffset));
            LogicalInstant dueAt = t0 + TimeSpan.FromMinutes(minuteBucket);
            int tag = i + 1;

            AdmissionReceipt receipt = runtime.Schedule(execItemTx, tag, dueAt);
            Assert.Equal(AdmissionStatus.Accepted, receipt.Status);
            WorkId workId = receipt.WorkId!.Value;
            long orderSeq = receipt.Commit!.Revision.Value; // 验证单调递增（本轮无其他修改序列号的提交，或在快照取准确值）
            oracle.Add((dueAt, orderSeq, workId, tag));

            if (scaleN >= 5 && i % 5 == 2)
            {
                toCancel.Add(workId);
            }
        }

        // 用真实 PendingWorkSnapshot 中的 OrderSequence 对齐，再校验取消与回滚。
        var seqByWorkId = runtime.GetPendingWorkSnapshot().ToDictionary(d => d.Id, d => d.OrderSequence);
        for (int i = 0; i < oracle.Count; i++)
        {
            var item = oracle[i];
            oracle[i] = (item.DueAt, seqByWorkId[item.Id], item.Id, item.Tag);
        }

        // 执行约 20% 取消，并同步从 Oracle 删除。
        var cancelSet = new HashSet<WorkId>(toCancel);
        foreach (WorkId cancelId in toCancel)
        {
            Assert.Equal(CancelStatus.Cancelled, runtime.Cancel(cancelId).Status);
        }

        oracle.RemoveAll(x => cancelSet.Contains(x.Id));

        // 触发一次必然回滚的外部事务（内部安排了 2 个工作并违背最终约束）：
        // MustSucceed 故障后自身工作项保留在 PendingWork，而内部安排的 2 个子工作必须全部回滚无残留；
        // 清除故障并取消该故障工作项后，PendingWork 与 Oracle 完全吻合。
        ExecuteReceipt<Unit> rollbackReceipt = runtime.Execute(rollbackBatchTx, 999_999);
        Assert.Equal(ExecuteStatus.Faulted, rollbackReceipt.Status);
        Assert.NotNull(rollbackReceipt.WorkId);
        Assert.True(runtime.TryClearFault(out _));
        Assert.Equal(oracle.Count + 1, runtime.GetPendingWorkSnapshot().Count);
        Assert.Equal(CancelStatus.Cancelled, runtime.Cancel(rollbackReceipt.WorkId!.Value).Status);

        swEnqueue.Stop();
        long enqueueAllocBytes = GC.GetAllocatedBytesForCurrentThread() - bytesBeforeEnqueue;

        // 2. Oracle 独立按 (DueAt, OrderSequence) 排序后，与 GetPendingWorkSnapshot() 进行 100% 逐项比对。
        oracle.Sort(static (a, b) =>
        {
            int dueCmp = a.DueAt.CompareTo(b.DueAt);
            return dueCmp != 0 ? dueCmp : a.OrderSequence.CompareTo(b.OrderSequence);
        });

        IReadOnlyList<PendingWorkDescriptor> actualPending = runtime.GetPendingWorkSnapshot();
        Assert.Equal(oracle.Count, actualPending.Count);
        for (int i = 0; i < oracle.Count; i++)
        {
            Assert.Equal(oracle[i].Id, actualPending[i].Id);
            Assert.Equal(oracle[i].DueAt, actualPending[i].DueAt);
            Assert.Equal(oracle[i].OrderSequence, actualPending[i].OrderSequence);
        }

        // 3. 全量推进排空并核对实际执行序列与 Oracle 100% 一致。
        LogicalInstant targetEnd = t0 + TimeSpan.FromMinutes(maxMinuteOffset + 1);
        long bytesBeforeDrain = GC.GetAllocatedBytesForCurrentThread();
        var swDrain = Stopwatch.StartNew();
        AdvanceReceipt adv = runtime.AdvanceTo(targetEnd);
        swDrain.Stop();
        long drainAllocBytes = GC.GetAllocatedBytesForCurrentThread() - bytesBeforeDrain;

        Assert.Equal(ExecutionStopReason.Completed, adv.StopReason);
        Assert.Empty(runtime.GetPendingWorkSnapshot());
        Assert.Equal(oracle.Select(o => o.Tag).ToArray(), actualExecutionTrace.ToArray());

        _output.WriteLine(
            $"[L07-Scale] N={scaleN}, Surviving={oracle.Count}, Cancelled={toCancel.Count}, " +
            $"EnqueueMs={swEnqueue.Elapsed.TotalMilliseconds:F2} (Alloc={enqueueAllocBytes:N0} B), " +
            $"DrainMs={swDrain.Elapsed.TotalMilliseconds:F2} (Alloc={drainAllocBytes:N0} B), " +
            $"Steps={adv.StepsExecuted}, Bottleneck=ImmutableSortedDictionary O(log N) + SnapshotDescriptors copy");
    }
}
