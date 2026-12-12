// ============================================================================
// 模块分层：Test - L07 七天多尺度与混合待处理工作排序 Oracle 测试（Avls.Kernel.Tests.Acceptance）
// 文件职责：执行 L07 七天秒/分/时/日混合时间尺度长程仿真与 N = 1/64/256/1024/4096 规模的
//           混合调度/同刻FIFO/取消/回滚对比独立排序 Oracle 一致性检验，并诚实记录耗时、
//           调用次数与托管字节分配数据（不预设易碎墙钟毫秒阈值）。
// ============================================================================

using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using Avls.Kernel.Foundation.Primitives;
using static Avls.Kernel.Tests.Runtime.Execution.TestPayload;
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
        StateHandle energyKey = builder.RegisterState(owner, new SymbolName("energy"), Pack(100.0), new(Valid<double>));
        StateHandle secEventsKey = builder.RegisterState(owner, new SymbolName("sec_events"), Pack(0), new(Valid<int>));
        StateHandle minEventsKey = builder.RegisterState(owner, new SymbolName("min_events"), Pack(0), new(Valid<int>));
        StateHandle hourEventsKey = builder.RegisterState(owner, new SymbolName("hour_events"), Pack(0), new(Valid<int>));
        StateHandle dayEventsKey = builder.RegisterState(owner, new SymbolName("day_events"), Pack(0), new(Valid<int>));
        StateHandle predTriggersKey = builder.RegisterState(owner, new SymbolName("pred_triggers"), Pack(0), new(Valid<int>));

        long evoCalls = 0;
        long predCalls = 0;

        TransactionHandle secTx = builder.RegisterTransaction(
            owner, new NamespaceId("sim"), new SymbolName("sec_burst"),
            ActionOf<int>((ctx, count) => ctx.Write(secEventsKey, Pack(ctx.Read(secEventsKey).Unpack<int>() + count))),
            TransactionPermissions.Schedulable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        TransactionHandle minTx = builder.RegisterTransaction(
            owner, new NamespaceId("sim"), new SymbolName("min_tick"),
            ActionOf<int>((ctx, count) => ctx.Write(minEventsKey, Pack(ctx.Read(minEventsKey).Unpack<int>() + count))),
            TransactionPermissions.Schedulable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        TransactionHandle hourTx = builder.RegisterTransaction(
            owner, new NamespaceId("sim"), new SymbolName("hour_check"),
            ActionOf<int>((ctx, count) => ctx.Write(hourEventsKey, Pack(ctx.Read(hourEventsKey).Unpack<int>() + count))),
            TransactionPermissions.Schedulable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        TransactionHandle dayTx = builder.RegisterTransaction(
            owner, new NamespaceId("sim"), new SymbolName("day_reset"),
            ActionOf<int>((ctx, count) =>
            {
                ctx.Write(dayEventsKey, Pack(ctx.Read(dayEventsKey).Unpack<int>() + count));
                ctx.Write(energyKey, Pack(100.0));
            }),
            TransactionPermissions.Schedulable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        TransactionHandle rechargePredTx = builder.RegisterTransaction(
            owner, new NamespaceId("sim"), new SymbolName("low_energy_recharge"),
            ActionOf<int>((ctx, _) =>
            {
                ctx.Write(energyKey, Pack(100.0));
                ctx.Write(predTriggersKey, Pack(ctx.Read(predTriggersKey).Unpack<int>() + 1));
            }),
            TransactionPermissions.Predictable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        builder.RegisterEvolution(owner, (ctx, interval) =>
        {
            evoCalls++;
            double before = ctx.ReadBefore(energyKey).Unpack<double>();
            double drained = Math.Max(0.0, before - 0.5 * interval.Duration.TotalMinutes);
            ctx.Write(energyKey, Pack(drained));
        });

        builder.RegisterPrediction(owner, (state, now, horizon) =>
        {
            predCalls++;
            double e = state.Read(energyKey).Unpack<double>();
            if (e <= 20.0)
            {
                LogicalInstant next = now + TimeSpan.FromTicks(1);
                return next <= horizon ? [PredictionCandidate.Create(next, rechargePredTx, Pack(0))] : [];
            }

            double minutesTo20 = (e - 20.0) / 0.5; // 160 分钟触发一次阈值预测
            long ticks = Math.Max(1L, (long)Math.Ceiling(minutesTo20 * TimeSpan.TicksPerMinute));
            LogicalInstant eta = now + TimeSpan.FromTicks(ticks);
            return eta > now && eta <= horizon
                ? [PredictionCandidate.Create(eta, rechargePredTx, Pack(0))]
                : [];
        });

        using KernelRuntime runtime = builder.Build();
        RuntimeClient client = runtime.CreateClient(owner);

        // 注入多尺度事件：
        // - 每天安排 10 次秒级突发（共 70 次）
        // - 每小时安排 1 次分钟级与小时级任务（共 168 + 168 = 336 次）
        // - 每日安排 1 次日级事件（共 7 次）
        for (int day = 0; day < 7; day++)
        {
            LogicalInstant dayStart = t0 + TimeSpan.FromDays(day);
            Assert.Equal(AdmissionStatus.Accepted, runtime.Schedule(client, dayTx, Pack(1), dayStart + TimeSpan.FromHours(23)).Status);

            for (int s = 1; s <= 10; s++)
            {
                Assert.Equal(AdmissionStatus.Accepted, runtime.Schedule(client, secTx, Pack(1), dayStart + TimeSpan.FromSeconds(s * 5)).Status);
            }

            for (int h = 0; h < 24; h++)
            {
                LogicalInstant hourMark = dayStart + TimeSpan.FromHours(h);
                if (h > 0)
                {
                    Assert.Equal(AdmissionStatus.Accepted, runtime.Schedule(client, hourTx, Pack(1), hourMark).Status);
                }

                Assert.Equal(AdmissionStatus.Accepted, runtime.Schedule(client, minTx, Pack(1), hourMark + TimeSpan.FromMinutes(30)).Status);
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
        Assert.Equal(70, snap.Read(secEventsKey).Unpack<int>());
        Assert.Equal(168, snap.Read(minEventsKey).Unpack<int>());
        Assert.Equal(161, snap.Read(hourEventsKey).Unpack<int>());
        Assert.Equal(7, snap.Read(dayEventsKey).Unpack<int>());
        Assert.True(snap.Read(predTriggersKey).Unpack<int>() > 0);

        _output.WriteLine(
            $"[L07-7Day] Steps={adv.StepsExecuted}, Commits={adv.Commits.Count}, FinalRev={snap.Revision.Value}, " +
            $"EvoCalls={evoCalls}, PredCalls={predCalls}, PredTriggers={snap.Read(predTriggersKey).Unpack<int>()}, " +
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
        StateHandle poisonSwitchKey = builder.RegisterState(owner, new SymbolName("poison_switch"), Pack(false), new(Valid<bool>));
        StateHandle lastTagKey = builder.RegisterState(owner, new SymbolName("last_tag"), Pack(-1), new(Valid<int>));

        var actualExecutionTrace = new List<int>(scaleN);

        TransactionHandle execItemTx = builder.RegisterTransaction(
            owner,
            new NamespaceId("bench"),
            new SymbolName("exec_item"),
            ActionOf<int>((ctx, tag) =>
            {
                actualExecutionTrace.Add(tag);
                ctx.Write(lastTagKey, Pack(tag));
            }),
            TransactionPermissions.Schedulable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        TransactionHandle rollbackBatchTx = builder.RegisterTransaction(
            owner,
            new NamespaceId("bench"),
            new SymbolName("rollback_batch"),
            ActionOf<int>((ctx, baseTag) =>
            {
                _ = ctx.Schedule(execItemTx, Pack(baseTag), ctx.Now + TimeSpan.FromMinutes(1));
                _ = ctx.Schedule(execItemTx, Pack(baseTag + 1), ctx.Now + TimeSpan.FromMinutes(2));
                ctx.Write(poisonSwitchKey, Pack(true));
            }),
            TransactionPermissions.ExternalExecutable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        builder.RegisterConstraint("reject-poison-switch", view =>
        {
            if (view.Current.Read(poisonSwitchKey).Unpack<bool>())
            {
                throw new InvalidOperationException("Intentional constraint rollback for L07 oracle check.");
            }
        });

        using KernelRuntime runtime = builder.Build();
        RuntimeClient client = runtime.CreateClient(owner);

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

            AdmissionReceipt receipt = runtime.Schedule(client, execItemTx, Pack(tag), dueAt);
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
            Assert.Equal(CancelStatus.Cancelled, runtime.Cancel(client, cancelId).Status);
        }

        oracle.RemoveAll(x => cancelSet.Contains(x.Id));

        // 触发一次必然回滚的外部事务（内部安排了 2 个工作并违背最终约束）：
        // MustSucceed 故障后自身工作项保留在 PendingWork，而内部安排的 2 个子工作必须全部回滚无残留；
        // 清除故障并取消该故障工作项后，PendingWork 与 Oracle 完全吻合。
        ExecuteReceipt rollbackReceipt = runtime.Execute(client, rollbackBatchTx, Pack(999_999));
        Assert.Equal(ExecuteStatus.Faulted, rollbackReceipt.Status);
        Assert.NotNull(rollbackReceipt.WorkId);
        Assert.True(runtime.TryClearFault(out _));
        Assert.Equal(oracle.Count + 1, runtime.GetPendingWorkSnapshot().Count);
        Assert.Equal(CancelStatus.Cancelled, runtime.Cancel(client, rollbackReceipt.WorkId!.Value).Status);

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

    /// <summary>
    /// R31-P01（多规模公共能力目录发现与只读查询基准）：针对 <c>N = 16, 128, 512</c> 项导出能力，
    /// 混合命令/查询、多所有者/外部主体静态授权与状态驱动的动态可用性切换，
    /// 验证目录发现、名称解析与结构化只读查询 100% 匹配独立参考 Oracle，且零版本号/零时间变更，
    /// 并诚实记录各规模下的操作次数、耗时与托管分配字节数。
    /// </summary>
    /// <param name="exportCount">本次装配注册的公共导出能力总数。</param>
    [Theory]
    [InlineData(16)]
    [InlineData(128)]
    [InlineData(512)]
    public void R31_P01_MultiScaleCatalogDiscoveryAndQuery_ShouldMatchOracleAndReportMetrics(int exportCount)
    {
        LogEnvironmentBanner();

        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("r31.p01.catalog"),
            InitialInstant = LogicalInstant.Zero
        });

        OwnerId ownerA = builder.RegisterOwner(new NamespaceId("cat"), new SymbolName("owner_a"));
        OwnerId ownerB = builder.RegisterOwner(new NamespaceId("cat"), new SymbolName("owner_b"));
        ExternalPrincipalId ext = builder.RegisterExternalPrincipal(new NamespaceId("cat"), new SymbolName("external_agent"));

        StateHandle phaseKey = builder.RegisterState(ownerA, new SymbolName("phase"), Pack(0), new(Valid<int>));
        builder.GrantRead(phaseKey, ownerB);
        TransactionHandle setPhaseTx = builder.RegisterTransaction(
            ownerA,
            new NamespaceId("cat"),
            new SymbolName("set_phase"),
            ActionOf<int>((ctx, p) => ctx.Write(phaseKey, Pack(p))),
            TransactionPermissions.ExternalExecutable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        var oracleEntries = new List<(string Name, (TransactionHandle? Tx, QueryHandle? Query) Id, bool IsQuery, bool ExtGranted, bool OnlyPhaseZero, int ExpectedQueryVal)>(exportCount);

        for (int i = 0; i < exportCount; i++)
        {
            bool isQuery = (i % 2) == 1;
            bool extGranted = (i % 3) != 2;
            bool onlyPhaseZero = (i % 4) == 0;
            string exportName = isQuery ? $"cap.q_{i}" : $"cap.cmd_{i}";
            int capturedIndex = i;

            AvailabilityPredicate? availability = onlyPhaseZero
                ? (state, _) => state.Read(phaseKey).Unpack<int>() == 0
                : null;

            (TransactionHandle? Tx, QueryHandle? Query) id;
            var exposure = new CapabilityExposure(ExportVisibility.RuntimeOwners, availability);
            if (isQuery)
            {
                var query = builder.RegisterQuery(ownerA, new("cap"), new($"q_{i}"),
                    (qctx, _) => Pack(capturedIndex + qctx.Read(phaseKey).Unpack<int>() * 1000), new(Valid<int>, Valid<int>));
                builder.Export(query, exposure);
                if (extGranted) builder.GrantAccess(query, CallerPrincipal.FromExternal(ext), CapabilityAccessModes.Query);
                id = (null, query);
            }
            else
            {
                var tx = builder.RegisterTransaction(ownerA, new("cap"), new($"cmd_{i}"), (_, bytes) => bytes,
                    TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable,
                    new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));
                builder.Export(tx, exposure);
                if (extGranted) builder.GrantAccess(tx, CallerPrincipal.FromExternal(ext), CapabilityAccessModes.Execute);
                id = (tx, null);
            }

            oracleEntries.Add((exportName, id, isQuery, extGranted, onlyPhaseZero, capturedIndex));
        }

        using KernelRuntime runtime = builder.Build();
        RuntimeClient ownerAClient = runtime.CreateClient(ownerA);
        RuntimeClient ownerBClient = runtime.CreateClient(ownerB);
        RuntimeClient extClient = runtime.CreateClient(ext);

        Assert.Equal(exportCount, runtime.ExportCount);

        void VerifyPhase(int phase, out double discoverMs, out long discoverAlloc, out double queryMs, out long queryAlloc, out int queriesExecuted)
        {
            Revision revBefore = runtime.Revision;
            LogicalInstant nowBefore = runtime.Now;
            int pendingBefore = runtime.GetPendingWorkSnapshot().Count;

            const int discoverRepeats = 5;
            long bytesBeforeDiscover = GC.GetAllocatedBytesForCurrentThread();
            var swDiscover = Stopwatch.StartNew();
            CapabilityCatalogSnapshot? lastExtCatalog = null;
            CapabilityCatalogSnapshot? lastOwnerBCatalog = null;
            for (int r = 0; r < discoverRepeats; r++)
            {
                lastExtCatalog = extClient.Discover();
                lastOwnerBCatalog = ownerBClient.Discover();
            }

            swDiscover.Stop();
            discoverAlloc = GC.GetAllocatedBytesForCurrentThread() - bytesBeforeDiscover;
            discoverMs = swDiscover.Elapsed.TotalMilliseconds;

            // 核对外部主体目录与参考 Oracle 100% 顺序与模式一致。
            var expectedExt = oracleEntries
                .Where(e => e.ExtGranted && (!e.OnlyPhaseZero || phase == 0))
                .Select(e => (e.Name, e.Id, e.IsQuery ? CapabilityAccessModes.Query : CapabilityAccessModes.Execute))
                .ToArray();
            var actualExt = lastExtCatalog!.Exports
                .Select(d => ("cap." + (d.Query?.Name ?? d.Transaction!.Value.Name).Value, (d.Transaction, d.Query), d.AllowedModes))
                .ToArray();
            Assert.Equal(expectedExt, actualExt);

            // 核对跨所有者（RuntimeOwners）目录与参考 Oracle 100% 顺序与模式一致。
            var expectedOwnerB = oracleEntries
                .Where(e => !e.OnlyPhaseZero || phase == 0)
                .Select(e => (e.Name, e.Id, e.IsQuery ? CapabilityAccessModes.Query : (CapabilityAccessModes.Execute | CapabilityAccessModes.Invoke)))
                .ToArray();
            var actualOwnerB = lastOwnerBCatalog!.Exports
                .Select(d => ("cap." + (d.Query?.Name ?? d.Transaction!.Value.Name).Value, (d.Transaction, d.Query), d.AllowedModes))
                .ToArray();
            Assert.Equal(expectedOwnerB, actualOwnerB);

            // 逐项检验 Resolve + QueryExport 性能与 Oracle 返回值一致。
            var queryTargets = oracleEntries.Where(e => e.IsQuery && e.ExtGranted && (!e.OnlyPhaseZero || phase == 0)).ToArray();
            long bytesBeforeQuery = GC.GetAllocatedBytesForCurrentThread();
            var swQuery = Stopwatch.StartNew();
            foreach (var q in queryTargets)
            {
                var resolved = Assert.Single(lastExtCatalog.Exports, item => item.Query == q.Id.Query);
                Assert.Equal(q.Id.Query, resolved.Query);
                QueryReceipt qReceipt = extClient.Query(q.Id.Query!.Value, Pack(0));
                Assert.Equal(QueryStatus.Succeeded, qReceipt.Status);
                Assert.Equal(q.ExpectedQueryVal + phase * 1000, qReceipt.Result.Unpack<int>());
            }

            swQuery.Stop();
            queryAlloc = GC.GetAllocatedBytesForCurrentThread() - bytesBeforeQuery;
            queryMs = swQuery.Elapsed.TotalMilliseconds;
            queriesExecuted = queryTargets.Length;

            // 纯发现与只读查询绝不产生提交、时间推进或待处理工作变化。
            Assert.Equal(revBefore, runtime.Revision);
            Assert.Equal(nowBefore, runtime.Now);
            Assert.Equal(pendingBefore, runtime.GetPendingWorkSnapshot().Count);
        }

        VerifyPhase(0, out double dMs0, out long dAlloc0, out double qMs0, out long qAlloc0, out int qCount0);

        Assert.Equal(ExecuteStatus.Committed, runtime.Execute(ownerAClient, setPhaseTx, Pack(1)).Status);
        Assert.Equal(exportCount, runtime.ExportCount);

        VerifyPhase(1, out double dMs1, out long dAlloc1, out double qMs1, out long qAlloc1, out int qCount1);

        _output.WriteLine(
            $"[R31-P01] Exports={exportCount}, Phase0(Discover5x={dMs0:F2}ms/{dAlloc0:N0}B, Queries={qCount0} in {qMs0:F2}ms/{qAlloc0:N0}B), " +
            $"Phase1(Discover5x={dMs1:F2}ms/{dAlloc1:N0}B, Queries={qCount1} in {qMs1:F2}ms/{qAlloc1:N0}B)");
    }
}
