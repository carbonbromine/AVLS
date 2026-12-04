// ============================================================================
// 模块分层：Test - Layer 1 Scheduling 验收测试（Avls.Kernel.Tests.Scheduling）
// 文件职责：验证 LogicalInterval 正时长与 Int128 防溢出差值、FixedSamplingGridEntry 正负/极值坐标
//           及非重锚定数学语义（F11）、SP03/F08/F09/R05 多来源重合归因与纯截断跳过、两阶段推进与
//           微步骤不抢占顺序、固定 horizon=target 预测契约、预测/边界失败回滚及 BoundaryTrigger 作用域校验。
// ============================================================================

using Avls.Kernel.Messaging;
using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.Scheduling;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Tests.Scheduling;

/// <summary>
/// 针对 <c>Avls.Kernel.Scheduling</c> 边界规划、固定采样网格与选择性边界协调（SP03 / F08 / F09 / F11 / R05）的验收测试。
/// </summary>
public sealed class SchedulingAndBoundaryPlannerTests
{
    private static readonly NamespaceId TestNs = new("test.scheduling");

    /// <summary>
    /// 验证 <see cref="LogicalInterval"/> 对合法正时长区间精确计算 <see cref="LogicalInterval.Duration"/>，
    /// 对零时长、负时长及超出 <see cref="TimeSpan.MaxValue"/> 的跨度明确拒绝。
    /// </summary>
    [Fact]
    public void LogicalInterval_EnforcesStrictPositiveOrderAndExactDuration()
    {
        var pos = new LogicalInterval(new LogicalInstant(10), new LogicalInstant(35));
        Assert.Equal(new LogicalInstant(10), pos.Start);
        Assert.Equal(new LogicalInstant(35), pos.End);
        Assert.Equal(TimeSpan.FromTicks(25), pos.Duration);

        var crossZero = new LogicalInterval(new LogicalInstant(-20), new LogicalInstant(15));
        Assert.Equal(TimeSpan.FromTicks(35), crossZero.Duration);

        var maxSpan = new LogicalInterval(LogicalInstant.Zero, new LogicalInstant(long.MaxValue));
        Assert.Equal(TimeSpan.MaxValue, maxSpan.Duration);

        var nearMinMaxSpan = new LogicalInterval(new LogicalInstant(long.MinValue + 1), LogicalInstant.Zero);
        Assert.Equal(TimeSpan.MaxValue, nearMinMaxSpan.Duration);

        Assert.Throws<ArgumentException>(() => new LogicalInterval(new LogicalInstant(10), new LogicalInstant(10)));
        Assert.Throws<ArgumentException>(() => new LogicalInterval(new LogicalInstant(10), new LogicalInstant(9)));
        Assert.Throws<OverflowException>(() => new LogicalInterval(new LogicalInstant(long.MinValue), LogicalInstant.Zero));
        Assert.Throws<OverflowException>(() => new LogicalInterval(new LogicalInstant(long.MinValue), new LogicalInstant(long.MaxValue)));
    }

    /// <summary>
    /// 验证 <see cref="LogicalInterval.TryComputeNonNegativeSpan"/> 无异常地处理零跨度、正跨度、负跨度与 Int64 溢出跨度。
    /// </summary>
    [Fact]
    public void LogicalInterval_TryComputeNonNegativeSpan_HandlesValidNegativeAndOverflowCleanly()
    {
        Assert.True(LogicalInterval.TryComputeNonNegativeSpan(new LogicalInstant(5), new LogicalInstant(5), out var zeroSpan, out var zeroErr));
        Assert.Equal(TimeSpan.Zero, zeroSpan);
        Assert.Equal(string.Empty, zeroErr);

        Assert.True(LogicalInterval.TryComputeNonNegativeSpan(new LogicalInstant(-10), new LogicalInstant(20), out var posSpan, out var posErr));
        Assert.Equal(TimeSpan.FromTicks(30), posSpan);
        Assert.Equal(string.Empty, posErr);

        Assert.True(LogicalInterval.TryComputeNonNegativeSpan(LogicalInstant.Zero, new LogicalInstant(long.MaxValue), out var maxSpan, out var maxErr));
        Assert.Equal(TimeSpan.MaxValue, maxSpan);
        Assert.Equal(string.Empty, maxErr);

        Assert.False(LogicalInterval.TryComputeNonNegativeSpan(new LogicalInstant(10), new LogicalInstant(9), out var negSpan, out var negErr));
        Assert.Equal(TimeSpan.Zero, negSpan);
        Assert.False(string.IsNullOrEmpty(negErr));

        Assert.False(LogicalInterval.TryComputeNonNegativeSpan(new LogicalInstant(long.MinValue), new LogicalInstant(long.MaxValue), out var ovfSpan1, out var ovfErr1));
        Assert.Equal(TimeSpan.Zero, ovfSpan1);
        Assert.False(string.IsNullOrEmpty(ovfErr1));

        Assert.False(LogicalInterval.TryComputeNonNegativeSpan(new LogicalInstant(long.MinValue), LogicalInstant.Zero, out var ovfSpan2, out var ovfErr2));
        Assert.Equal(TimeSpan.Zero, ovfSpan2);
        Assert.False(string.IsNullOrEmpty(ovfErr2));
    }

    /// <summary>
    /// 验证 <see cref="FixedSamplingGridEntry"/> 在正坐标、负坐标、非零相位锚点与截断上界下严格遵循数学向下取整除法。
    /// </summary>
    /// <param name="anchorTicks">网格锚点刻度。</param>
    /// <param name="stepTicks">采样步长刻度。</param>
    /// <param name="nowTicks">当前逻辑时刻刻度。</param>
    /// <param name="horizonTicks">推进目标上界刻度。</param>
    /// <param name="expectedTicks">期望下一网格点刻度；无命中时为 <see langword="null"/>。</param>
    [Theory]
    [InlineData(0L, 10L, 0L, 100L, 10L)]
    [InlineData(0L, 10L, 5L, 100L, 10L)]
    [InlineData(0L, 10L, 9L, 100L, 10L)]
    [InlineData(0L, 10L, 10L, 100L, 20L)]
    [InlineData(0L, 10L, 5L, 9L, null)]
    [InlineData(0L, 10L, 5L, 10L, 10L)]
    [InlineData(0L, 10L, 10L, 10L, null)]
    [InlineData(0L, 10L, 10L, 5L, null)]
    [InlineData(0L, 10L, -5L, 10L, 0L)]
    [InlineData(0L, 10L, -10L, 10L, 0L)]
    [InlineData(0L, 10L, -11L, 10L, -10L)]
    [InlineData(0L, 10L, -20L, -5L, -10L)]
    [InlineData(0L, 10L, -1L, 0L, 0L)]
    [InlineData(3L, 10L, 0L, 50L, 3L)]
    [InlineData(3L, 10L, 3L, 50L, 13L)]
    [InlineData(3L, 10L, -8L, 50L, -7L)]
    [InlineData(3L, 10L, -7L, 50L, 3L)]
    [InlineData(-3L, 10L, -14L, 50L, -13L)]
    [InlineData(-3L, 10L, -13L, 50L, -3L)]
    [InlineData(-3L, 10L, -3L, 50L, 7L)]
    public void FixedSamplingGridEntry_ComputeNext_HandlesPositiveNegativeAndShiftedAnchors(
        long anchorTicks,
        long stepTicks,
        long nowTicks,
        long horizonTicks,
        long? expectedTicks)
    {
        var scope = new RuntimeScopeToken(new RuntimeId(Guid.NewGuid()));
        var id = new BoundarySourceId(scope, 0, BoundarySourceKind.SamplingGrid, TestNs, new SymbolName("grid"));
        var entry = new FixedSamplingGridEntry(id, new LogicalInstant(anchorTicks), TimeSpan.FromTicks(stepTicks));

        var actual = entry.ComputeNext(new LogicalInstant(nowTicks), new LogicalInstant(horizonTicks));
        var expected = expectedTicks.HasValue ? new LogicalInstant(expectedTicks.Value) : (LogicalInstant?)null;
        Assert.Equal(expected, actual);
    }

    /// <summary>
    /// 验证 <see cref="FixedSamplingGridEntry"/> 在 <see cref="long.MinValue"/> 与 <see cref="long.MaxValue"/> 极端坐标下
    /// 使用 <see cref="Int128"/> 算术绝不发生 Int64 溢出，并拒绝非正步长。
    /// </summary>
    [Fact]
    public void FixedSamplingGridEntry_ExtremeInt64Coordinates_NeverOverflows()
    {
        var scope = new RuntimeScopeToken(new RuntimeId(Guid.NewGuid()));
        var id = new BoundarySourceId(scope, 0, BoundarySourceKind.SamplingGrid, TestNs, new SymbolName("extreme"));

        // anchor=long.MinValue, step=10, now=long.MaxValue -> null（无 Int64 溢出）。
        var fromMin = new FixedSamplingGridEntry(id, new LogicalInstant(long.MinValue), TimeSpan.FromTicks(10));
        Assert.Null(fromMin.ComputeNext(new LogicalInstant(long.MaxValue), new LogicalInstant(long.MaxValue)));
        Assert.Null(fromMin.ComputeNext(new LogicalInstant(long.MaxValue - 1), new LogicalInstant(long.MaxValue)));

        // long.MinValue + 1844674407370955161 * 10 = long.MaxValue - 5（恰好落在 (long.MaxValue - 7, long.MaxValue] 内）。
        Assert.Equal(
            new LogicalInstant(long.MaxValue - 5),
            fromMin.ComputeNext(new LogicalInstant(long.MaxValue - 7), new LogicalInstant(long.MaxValue)));

        // anchor=long.MaxValue, step=10, now=long.MinValue -> long.MinValue + 5。
        var fromMax = new FixedSamplingGridEntry(id, new LogicalInstant(long.MaxValue), TimeSpan.FromTicks(10));
        Assert.Equal(
            new LogicalInstant(long.MinValue + 5),
            fromMax.ComputeNext(new LogicalInstant(long.MinValue), new LogicalInstant(long.MinValue + 20)));

        // 超大步长 step=long.MaxValue。
        var giantFromZero = new FixedSamplingGridEntry(id, LogicalInstant.Zero, TimeSpan.MaxValue);
        Assert.Equal(
            new LogicalInstant(long.MaxValue),
            giantFromZero.ComputeNext(LogicalInstant.Zero, new LogicalInstant(long.MaxValue)));

        var giantFromOne = new FixedSamplingGridEntry(id, new LogicalInstant(1), TimeSpan.MaxValue);
        Assert.Null(giantFromOne.ComputeNext(new LogicalInstant(1), new LogicalInstant(long.MaxValue)));

        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FixedSamplingGridEntry(id, LogicalInstant.Zero, TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() =>
            new FixedSamplingGridEntry(id, LogicalInstant.Zero, TimeSpan.FromTicks(-1)));
    }

    /// <summary>
    /// F11：验证固定采样网格锚定到绝对逻辑原点，跨多次分段 <c>AdvanceTo</c> 调用时绝不重新起算相位。
    /// </summary>
    [Fact]
    public void FixedSamplingGrid_SegmentedAdvanceTo_DoesNotReanchor()
    {
        static (List<long> Hits, int SampleSum, long GridCount) Run(long[] targets)
        {
            var hits = new List<long>();
            var builder = new RuntimeBuilder();
            var p = builder.RegisterParticipant(TestNs, new SymbolName("sampler"));
            var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
            var sum = builder.RegisterDirectState(own, new SymbolName("sum"), 0);
            var grid = builder.RegisterFixedGrid(TestNs, new SymbolName("g10"), LogicalInstant.Zero, TimeSpan.FromTicks(10));

            builder.RegisterBoundaryCoordinator(
                new SymbolName("on_grid"),
                p,
                BoundaryTrigger.OnSources(grid),
                (ctx, info) =>
                {
                    hits.Add(info.Interval.End.Ticks);
                    ctx.Write(sum, ctx.ReadCurrent(sum) + (int)info.Interval.End.Ticks);
                    return ParticipantResult.Accept();
                });

            using var runtime = builder.Build();
            foreach (var t in targets)
            {
                var r = runtime.AdvanceTo(new LogicalInstant(t));
                Assert.Equal(AdvanceStatus.Completed, r.Status);
            }

            var diag = runtime.GetDiagnostics();
            return (hits, runtime.GetSnapshot().Read(sum), diag.SourceTriggerCounts[grid]);
        }

        var single = Run([30]);
        var segmented = Run([3, 7, 10, 14, 22, 29, 30]);

        Assert.Equal<long>(new long[] { 10, 20, 30 }, single.Hits);
        Assert.Equal<long>(single.Hits, segmented.Hits);
        Assert.Equal(single.SampleSum, segmented.SampleSum);
        Assert.Equal(3, single.GridCount);
        Assert.Equal(single.GridCount, segmented.GridCount);
    }

    /// <summary>
    /// SP03 / F08 / R05：验证固定采样网格、预测阈值、外部输入与已安排定时器在同一时刻重合时，
    /// <see cref="BoundaryInfo.Sources"/> 按 <c>SamplingGrid -&gt; Prediction -&gt; ScheduledWork -&gt; TargetTruncation</c>
    /// 完整保留全部重合来源且 <see cref="BoundaryInfo.IsPureTruncation"/> 为 <see langword="false"/>。
    /// </summary>
    [Fact]
    public void CoincidingBoundarySources_AllRecordedInDeterministicOrder_AndNotPureTruncation()
    {
        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("coord"));

        var extCmd = builder.RegisterCommand<string>(
            TestNs, new SymbolName("ext_cmd"), p, (_, _) => CommandResult.Accept());
        var timerCmd = builder.RegisterCommand<string>(
            TestNs, new SymbolName("timer_cmd"), p, (_, _) => CommandResult.Accept(),
            allowExternalSubmission: false, allowedDeferredCallers: [p]);
        var scheduleTimerCmd = builder.RegisterCommand<long>(
            TestNs,
            new SymbolName("schedule_timer"),
            p,
            (ctx, at) =>
            {
                ctx.Defer(timerCmd, "due", new LogicalInstant(at));
                return CommandResult.Accept();
            });

        var g1 = builder.RegisterFixedGrid(TestNs, new SymbolName("g1"), LogicalInstant.Zero, TimeSpan.FromTicks(20));
        var g2 = builder.RegisterFixedGrid(TestNs, new SymbolName("g2"), LogicalInstant.Zero, TimeSpan.FromTicks(20));

        // 故意先注册 order=10 的预测源，再注册 order=-1 的预测源，验证按 (Order, RegistrationIndex) 归因排序。
        var predLate = builder.RegisterPredictionProvider(
            TestNs, new SymbolName("pred_late"), (_, _) => new LogicalInstant(20), order: 10);
        var predEarly = builder.RegisterPredictionProvider(
            TestNs, new SymbolName("pred_early"), (_, _) => new LogicalInstant(20), order: -1);

        BoundaryInfo? capturedBoundary = null;
        builder.RegisterBoundaryCoordinator(
            new SymbolName("capture"),
            p,
            BoundaryTrigger.AnySemanticBoundary,
            (_, boundary) =>
            {
                capturedBoundary = boundary;
                return ParticipantResult.Accept();
            });

        using var runtime = builder.Build();
        runtime.SubmitCommand(scheduleTimerCmd, 20L, effectiveAt: LogicalInstant.Zero);
        runtime.AdvanceTo(LogicalInstant.Zero);
        runtime.SubmitCommand(extCmd, "ext_at_20", effectiveAt: new LogicalInstant(20));

        var receipt = runtime.AdvanceTo(new LogicalInstant(20));
        Assert.Equal(AdvanceStatus.Completed, receipt.Status);
        Assert.NotNull(capturedBoundary);

        var info = capturedBoundary!;
        Assert.Equal(new LogicalInterval(LogicalInstant.Zero, new LogicalInstant(20)), info.Interval);
        Assert.True(info.IsTargetReached);
        Assert.False(info.IsPureTruncation);
        Assert.True(info.HasSource(g1));
        Assert.True(info.HasSource(g2));
        Assert.True(info.HasSource(predEarly));
        Assert.True(info.HasSource(predLate));
        Assert.True(info.HasDueOperation(timerCmd.Token));
        Assert.True(info.HasDueOperation(extCmd.Token));
        Assert.True(info.HasKind(BoundarySourceKind.SamplingGrid));
        Assert.True(info.HasKind(BoundarySourceKind.Prediction));
        Assert.True(info.HasKind(BoundarySourceKind.ScheduledWork));
        Assert.True(info.HasKind(BoundarySourceKind.TargetTruncation));

        // 验证确定性全序：SamplingGrid(注册序) -> Prediction(Order序) -> ScheduledWork(索引序) -> TargetTruncation。
        Assert.Equal(7, info.Sources.Length);
        Assert.Equal(BoundarySource.SamplingGrid(g1), info.Sources[0]);
        Assert.Equal(BoundarySource.SamplingGrid(g2), info.Sources[1]);
        Assert.Equal(BoundarySource.Prediction(predEarly), info.Sources[2]);
        Assert.Equal(BoundarySource.Prediction(predLate), info.Sources[3]);
        Assert.Equal(BoundarySource.ScheduledWork(timerCmd.Token), info.Sources[4]);
        Assert.Equal(BoundarySource.ScheduledWork(extCmd.Token), info.Sources[5]);
        Assert.Equal(BoundarySource.TargetTruncation(), info.Sources[6]);

        var timeCommit = receipt.Commits[0];
        Assert.Equal(CommitKind.TimeAdvance, timeCommit.Kind);
        Assert.False(timeCommit.IsPureTruncationBoundary);
        Assert.Equal<string>(info.ToDiagnosticTags(), timeCommit.BoundarySourceTags);
    }

    /// <summary>
    /// R05 / G06：验证纯调用目标截断边界将 <see cref="BoundaryInfo.IsPureTruncation"/> 置为 <see langword="true"/>，
    /// 仅派发 <see cref="BoundaryTrigger.AllBoundaries"/> 协调器，并跳过所有语义与来源筛选协调器。
    /// </summary>
    [Fact]
    public void PureTruncationBoundary_SetsIsPureTruncation_AndSkipsSemanticAndSourceCoordinators()
    {
        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var cmd = builder.RegisterCommand<Unit>(TestNs, new SymbolName("future"), p, (_, _) => CommandResult.Accept());
        var grid = builder.RegisterFixedGrid(TestNs, new SymbolName("g10"), LogicalInstant.Zero, TimeSpan.FromTicks(10));
        var pred = builder.RegisterPredictionProvider(
            TestNs, new SymbolName("p15"), (_, h) => h >= new LogicalInstant(15) ? new LogicalInstant(15) : null);

        var allCount = 0;
        var semanticCount = 0;
        var gridKindCount = 0;
        var predKindCount = 0;
        var workKindCount = 0;
        var onSourceCount = 0;
        var onOpCount = 0;
        BoundaryInfo? seenInfo = null;

        builder.RegisterBoundaryCoordinator(new SymbolName("c_all"), p, BoundaryTrigger.AllBoundaries, (_, b) =>
        {
            allCount++;
            seenInfo = b;
            return ParticipantResult.Accept();
        });
        builder.RegisterBoundaryCoordinator(new SymbolName("c_sem"), p, BoundaryTrigger.AnySemanticBoundary, (_, _) =>
        {
            semanticCount++;
            return ParticipantResult.Accept();
        });
        builder.RegisterBoundaryCoordinator(new SymbolName("c_gkind"), p, BoundaryTrigger.AnySamplingGrid, (_, _) =>
        {
            gridKindCount++;
            return ParticipantResult.Accept();
        });
        builder.RegisterBoundaryCoordinator(new SymbolName("c_pkind"), p, BoundaryTrigger.AnyPrediction, (_, _) =>
        {
            predKindCount++;
            return ParticipantResult.Accept();
        });
        builder.RegisterBoundaryCoordinator(new SymbolName("c_wkind"), p, BoundaryTrigger.AnyScheduledWork, (_, _) =>
        {
            workKindCount++;
            return ParticipantResult.Accept();
        });
        builder.RegisterBoundaryCoordinator(new SymbolName("c_src"), p, BoundaryTrigger.OnSources(grid, pred), (_, _) =>
        {
            onSourceCount++;
            return ParticipantResult.Accept();
        });
        builder.RegisterBoundaryCoordinator(new SymbolName("c_op"), p, BoundaryTrigger.OnDueOperations(cmd.Token), (_, _) =>
        {
            onOpCount++;
            return ParticipantResult.Accept();
        });

        using var runtime = builder.Build();
        runtime.SubmitCommand(cmd, Unit.Value, effectiveAt: new LogicalInstant(20));

        var receipt = runtime.AdvanceTo(new LogicalInstant(7));
        Assert.Equal(AdvanceStatus.Completed, receipt.Status);
        Assert.NotNull(seenInfo);
        Assert.True(seenInfo!.IsPureTruncation);
        Assert.True(seenInfo.IsTargetReached);
        Assert.Equal(BoundarySource.TargetTruncation(), Assert.Single(seenInfo.Sources));

        Assert.Equal(1, allCount);
        Assert.Equal(0, semanticCount);
        Assert.Equal(0, gridKindCount);
        Assert.Equal(0, predKindCount);
        Assert.Equal(0, workKindCount);
        Assert.Equal(0, onSourceCount);
        Assert.Equal(0, onOpCount);

        var diag = runtime.GetDiagnostics();
        Assert.Equal(1, diag.TotalBoundariesExecuted);
        Assert.Equal(1, diag.TotalCoordinatorDispatches);
        Assert.Equal(6, diag.TotalCoordinatorSkipped);

        var timeCommit = Assert.Single(receipt.Commits);
        Assert.True(timeCommit.IsPureTruncationBoundary);
        Assert.Equal<string>(new[] { "target" }, timeCommit.BoundarySourceTags);
    }

    /// <summary>
    /// F08 / F09 / R05：验证严格两阶段执行顺序：
    /// 区间演化器 -&gt; 选择性边界协调器 -&gt; 全局最终约束（随 <c>Now = T</c> 原子提交），
    /// 随后按 <c>OrderSequence</c> 执行既有 <c>microstep = 0</c> 工作，
    /// 最后再执行边界派生与工作派生的 <c>microstep = 1</c> 同刻后续项，绝不抢占剩余 <c>microstep = 0</c> 工作。
    /// </summary>
    [Fact]
    public void TwoPhaseBoundaryAndMicrosteps_ExecutesInStrictDeterministicOrderWithoutPreemption()
    {
        var trace = new List<string>();
        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("actor"));
        var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
        var phaseState = builder.RegisterDirectState(own, new SymbolName("phase"), "init");

        var followUpCmd = builder.RegisterCommand<string>(
            TestNs,
            new SymbolName("follow_up"),
            p,
            (ctx, tag) =>
            {
                Assert.Equal(new LogicalInstant(10), ctx.CurrentInstant);
                trace.Add($"work:{tag}");
                ctx.Write(phaseState, tag);
                return CommandResult.Accept();
            },
            allowExternalSubmission: false,
            allowedDeferredCallers: [p]);

        var dueCmd = builder.RegisterCommand<string>(
            TestNs,
            new SymbolName("due_work"),
            p,
            (ctx, label) =>
            {
                Assert.Equal(new LogicalInstant(10), ctx.CurrentInstant);
                if (label == "A")
                {
                    // 必须观察到边界事务（演化 + 协调）已原子提交后的状态。
                    Assert.Equal("coord2", ctx.ReadBefore(phaseState));
                    ctx.Defer(followUpCmd, "work_a_followup");
                }

                trace.Add($"work:{label}");
                ctx.Write(phaseState, label);
                return CommandResult.Accept();
            });

        builder.RegisterIntervalEvolver(new SymbolName("ev2"), p, (ctx, interval, _) =>
        {
            Assert.Equal(TimeSpan.FromTicks(10), interval.Duration);
            trace.Add("evolver:2");
            ctx.Write(phaseState, "ev2");
            return ParticipantResult.Accept();
        }, order: 10);

        builder.RegisterIntervalEvolver(new SymbolName("ev1"), p, (ctx, _, _) =>
        {
            trace.Add("evolver:1");
            ctx.Write(phaseState, "ev1");
            return ParticipantResult.Accept();
        }, order: 0);

        builder.RegisterBoundaryCoordinator(new SymbolName("c2"), p, BoundaryTrigger.AnySemanticBoundary, (ctx, _) =>
        {
            trace.Add("coord:2");
            ctx.Write(phaseState, "coord2");
            return ParticipantResult.Accept();
        }, order: 10);

        builder.RegisterBoundaryCoordinator(new SymbolName("c1"), p, BoundaryTrigger.AnySemanticBoundary, (ctx, _) =>
        {
            trace.Add("coord:1");
            ctx.Write(phaseState, "coord1");
            ctx.Defer(followUpCmd, "boundary_followup");
            return ParticipantResult.Accept();
        }, order: 0);

        builder.RegisterFinalConstraint(new SymbolName("audit_constraint"), view =>
        {
            if (view.PendingRevision > Revision.Zero)
            {
                trace.Add($"constraint:{view.Current.Read(phaseState)}");
            }

            return ValidationResult.Valid;
        });

        using var runtime = builder.Build();
        runtime.SubmitCommand(dueCmd, "A", effectiveAt: new LogicalInstant(10));
        runtime.SubmitCommand(dueCmd, "B", effectiveAt: new LogicalInstant(10));

        var receipt = runtime.AdvanceTo(new LogicalInstant(10));
        Assert.Equal(AdvanceStatus.Completed, receipt.Status);
        Assert.Equal(1, receipt.BoundariesExecuted);
        Assert.Equal(4, receipt.WorkItemsExecuted);

        string[] expected =
        [
            "evolver:1",
            "evolver:2",
            "coord:1",
            "coord:2",
            "constraint:coord2",
            "work:A",
            "constraint:A",
            "work:B",
            "constraint:B",
            "work:boundary_followup",
            "constraint:boundary_followup",
            "work:work_a_followup",
            "constraint:work_a_followup",
        ];
        Assert.Equal(expected, trace);
    }

    /// <summary>
    /// 验证在边界抵达前取消已安排的外部工作与参与者延迟定时器后，两者既不会形成语义边界也不会执行。
    /// </summary>
    [Fact]
    public void CancelledScheduledWork_BeforeBoundary_PreventsBoundaryAndExecution()
    {
        var executed = new List<string>();
        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));

        var extCmd = builder.RegisterCommand<string>(
            TestNs, new SymbolName("ext"), p, (_, s) => { executed.Add(s); return CommandResult.Accept(); });

        var timerCmd = builder.RegisterCommand<string>(
            TestNs, new SymbolName("timer"), p, (_, s) => { executed.Add(s); return CommandResult.Accept(); },
            allowExternalSubmission: false, allowedDeferredCallers: [p]);

        WorkId timerId = default;
        var scheduleCmd = builder.RegisterCommand<Unit>(
            TestNs,
            new SymbolName("sched"),
            p,
            (ctx, _) =>
            {
                timerId = ctx.Defer(timerCmd, "timer_15", new LogicalInstant(15));
                return CommandResult.Accept();
            });

        var cancelTimerCmd = builder.RegisterCommand<Unit>(
            TestNs,
            new SymbolName("cancel_timer"),
            p,
            (ctx, _) =>
            {
                Assert.True(ctx.CancelWork(timerId));
                return CommandResult.Accept();
            });

        using var runtime = builder.Build();
        var extAdmit = runtime.SubmitCommand(extCmd, "ext_10", effectiveAt: new LogicalInstant(10));
        runtime.SubmitCommand(scheduleCmd, Unit.Value, effectiveAt: LogicalInstant.Zero);
        runtime.AdvanceTo(LogicalInstant.Zero);

        var cancelReceipt = runtime.CancelExternalWork(extAdmit.WorkId!.Value);
        Assert.Equal(ExternalCancelStatus.Cancelled, cancelReceipt.Status);

        runtime.SubmitCommand(cancelTimerCmd, Unit.Value, effectiveAt: LogicalInstant.Zero);
        runtime.AdvanceTo(LogicalInstant.Zero);

        var adv = runtime.AdvanceTo(new LogicalInstant(20));
        Assert.Equal(AdvanceStatus.Completed, adv.Status);
        Assert.Equal(1, adv.BoundariesExecuted);
        Assert.Equal(0, adv.WorkItemsExecuted);
        Assert.True(Assert.Single(adv.Commits).IsPureTruncationBoundary);
        Assert.Empty(executed);
    }

    /// <summary>
    /// 验证边界预测提供者的 <c>horizon</c> 固定为调用方 <c>target</c>：
    /// 当 <c>target = 20</c> 且存在更早定时器 <c>T = 5</c> 时，提供者返回合法 <c>T = 10</c> 不会误报无效预测，
    /// 规划器按 <c>5 -&gt; 10 -&gt; 20</c> 依次选定边界。
    /// </summary>
    [Fact]
    public void PredictionProvider_FixedHorizonEqualsTarget_SelectsEarlierTimerWithoutFalseFault()
    {
        var seenHorizons = new List<(long Now, long Horizon)>();
        var boundaryEnds = new List<long>();

        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var timerCmd = builder.RegisterCommand<Unit>(TestNs, new SymbolName("timer"), p, (_, _) => CommandResult.Accept());

        builder.RegisterPredictionProvider(
            TestNs,
            new SymbolName("threshold_10"),
            (view, horizon) =>
            {
                seenHorizons.Add((view.Instant.Ticks, horizon.Ticks));
                return view.Instant < new LogicalInstant(10) && horizon >= new LogicalInstant(10)
                    ? new LogicalInstant(10)
                    : null;
            });

        builder.RegisterBoundaryCoordinator(
            new SymbolName("log_boundary"),
            p,
            BoundaryTrigger.AllBoundaries,
            (_, b) =>
            {
                boundaryEnds.Add(b.Interval.End.Ticks);
                return ParticipantResult.Accept();
            });

        using var runtime = builder.Build();
        runtime.SubmitCommand(timerCmd, Unit.Value, effectiveAt: new LogicalInstant(5));

        var receipt = runtime.AdvanceTo(new LogicalInstant(20));
        Assert.Equal(AdvanceStatus.Completed, receipt.Status);
        Assert.Equal<long>(new long[] { 5, 10, 20 }, boundaryEnds);
        Assert.Equal<(long, long)>(new[] { (0L, 20L), (5L, 20L), (10L, 20L) }, seenHorizons);
    }

    /// <summary>
    /// 验证预测提供者返回 <c>suggested == now</c>、<c>suggested &lt; now</c>、<c>suggested &gt; target</c>
    /// 或抛出未处理异常时，<c>AdvanceTo</c> 返回 <see cref="AdvanceStatus.Faulted"/>，
    /// 且 <c>Now</c>、<c>Revision</c>、<c>State</c> 与 <c>PendingWork</c> 完全保持不变。
    /// </summary>
    /// <param name="mode">待测试的非法预测模式。</param>
    /// <param name="expectedCode">期望的失败错误码。</param>
    [Theory]
    [InlineData("equal_now", "scheduling.invalid_prediction")]
    [InlineData("before_now", "scheduling.invalid_prediction")]
    [InlineData("after_target", "scheduling.invalid_prediction")]
    [InlineData("throws", "scheduling.provider_fault")]
    public void PredictionProvider_InvalidOrThrowing_ReturnsFaultedWithoutMutatingRoot(string mode, string expectedCode)
    {
        var builder = new RuntimeBuilder(new RuntimeOptions { InitialInstant = new LogicalInstant(10) });
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
        var state = builder.RegisterDirectState(own, new SymbolName("val"), 42);
        var futureCmd = builder.RegisterCommand<Unit>(TestNs, new SymbolName("future"), p, (_, _) => CommandResult.Accept());

        IReadOnlyStateView? escapedView = null;
        builder.RegisterPredictionProvider(
            TestNs,
            new SymbolName("bad_pred"),
            (view, horizon) =>
            {
                escapedView = view;
                return mode switch
                {
                    "equal_now" => view.Instant,
                    "before_now" => new LogicalInstant(view.Instant.Ticks - 1),
                    "after_target" => new LogicalInstant(horizon.Ticks + 1),
                    "throws" => throw new InvalidOperationException("predictor exploded"),
                    _ => throw new ArgumentOutOfRangeException(nameof(mode)),
                };
            });

        builder.RegisterIntervalEvolver(new SymbolName("ev"), p, (ctx, _, _) =>
        {
            ctx.Write(state, 999);
            return ParticipantResult.Accept();
        });

        using var runtime = builder.Build();
        var pending = runtime.SubmitCommand(futureCmd, Unit.Value, effectiveAt: new LogicalInstant(50));
        var beforeSnap = runtime.GetSnapshot();

        var receipt = runtime.AdvanceTo(new LogicalInstant(30));
        Assert.Equal(AdvanceStatus.Faulted, receipt.Status);
        Assert.Equal(expectedCode, receipt.Failure?.Code);
        Assert.Empty(receipt.Commits);

        var afterSnap = runtime.GetSnapshot();
        Assert.Equal(beforeSnap.Instant, afterSnap.Instant);
        Assert.Equal(beforeSnap.Revision, afterSnap.Revision);
        Assert.Equal(42, afterSnap.Read(state));
        Assert.Equal(pending.WorkId, Assert.Single(runtime.GetPendingWorkSnapshot()).Id);

        // 临时预测视图在回调结束后必须立即失效。
        Assert.NotNull(escapedView);
        Assert.Throws<InvalidOperationException>(() => escapedView!.Read(state));
    }

    /// <summary>
    /// 验证区间演化器拒绝、边界协调器拒绝或全局最终约束拒绝边界事务时，
    /// <c>AdvanceTo</c> 返回 <see cref="AdvanceStatus.Rejected"/>，且提交根与边界遥测计数完全不变。
    /// </summary>
    /// <param name="rejectStage">触发拒绝的阶段名称。</param>
    [Theory]
    [InlineData("evolver")]
    [InlineData("coordinator")]
    [InlineData("constraint")]
    public void BoundaryAdvance_RejectionAtAnyStage_RollsBackCompletely(string rejectStage)
    {
        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
        var state = builder.RegisterDirectState(own, new SymbolName("val"), 10);
        var fact = builder.RegisterFact<string>(TestNs, new SymbolName("f"), p);
        var cmd = builder.RegisterCommand<Unit>(
            TestNs, new SymbolName("c"), p, (_, _) => CommandResult.Accept(), allowedDeferredCallers: [p]);

        builder.RegisterIntervalEvolver(new SymbolName("ev"), p, (ctx, _, _) =>
        {
            ctx.Write(state, rejectStage == "constraint" ? 500 : 20);
            ctx.Defer(cmd, Unit.Value, new LogicalInstant(100));
            ctx.RecordFact(fact, "ev_fact");
            return rejectStage == "evolver"
                ? ParticipantResult.Reject("evolver.reject", "evolver rejected")
                : ParticipantResult.Accept();
        });

        builder.RegisterBoundaryCoordinator(new SymbolName("coord"), p, BoundaryTrigger.AllBoundaries, (ctx, _) =>
        {
            ctx.Write(state, rejectStage == "constraint" ? 500 : 30);
            ctx.Defer(cmd, Unit.Value, new LogicalInstant(200));
            return rejectStage == "coordinator"
                ? ParticipantResult.Reject("coordinator.reject", "coordinator rejected")
                : ParticipantResult.Accept();
        });

        builder.RegisterFinalConstraint(new SymbolName("cap_100"), view =>
            view.Current.Read(state) <= 100
                ? ValidationResult.Valid
                : ValidationResult.Reject("constraint.reject", "exceeded 100"));

        using var runtime = builder.Build();
        var existing = runtime.SubmitCommand(cmd, Unit.Value, effectiveAt: new LogicalInstant(50));
        var beforeSnap = runtime.GetSnapshot();

        var receipt = runtime.AdvanceTo(new LogicalInstant(10));
        Assert.Equal(AdvanceStatus.Rejected, receipt.Status);
        Assert.Equal($"{rejectStage}.reject", receipt.Rejection?.Code);
        Assert.Empty(receipt.Commits);
        Assert.Equal(0, receipt.BoundariesExecuted);

        var afterSnap = runtime.GetSnapshot();
        Assert.Equal(beforeSnap.Instant, afterSnap.Instant);
        Assert.Equal(beforeSnap.Revision, afterSnap.Revision);
        Assert.Equal(10, afterSnap.Read(state));
        Assert.Equal(existing.WorkId, Assert.Single(runtime.GetPendingWorkSnapshot()).Id);
        Assert.Empty(runtime.GetLatestFacts());

        var diag = runtime.GetDiagnostics();
        Assert.Equal(0, diag.TotalBoundariesExecuted);
        Assert.Equal(0, diag.TotalCoordinatorDispatches);
        Assert.Equal(0, diag.TotalCoordinatorSkipped);
    }

    /// <summary>
    /// 验证 <see cref="BoundaryTrigger"/> 拒绝空参数、未初始化句柄及跨运行实例句柄（含嵌套 <c>AnyOf</c>），
    /// 并准确匹配 <c>OnDueOperations</c> 与 <c>AnyOf</c> 析取条件。
    /// </summary>
    [Fact]
    public void BoundaryTrigger_ScopeValidationAndMatching_WorksAccurately()
    {
        // 非法构造参数校验。
        Assert.Throws<ArgumentException>(() => BoundaryTrigger.OnSources());
        Assert.Throws<ArgumentException>(() => BoundaryTrigger.OnSources(default(BoundarySourceId)));
        Assert.Throws<ArgumentException>(() => BoundaryTrigger.OnDueOperations());
        Assert.Throws<ArgumentException>(() => BoundaryTrigger.OnDueOperations(default(OperationToken)));
        Assert.Throws<ArgumentException>(() => BoundaryTrigger.AnyOf());
        Assert.Throws<ArgumentException>(() => BoundaryTrigger.AnyOf(BoundaryTrigger.AllBoundaries, null!));

        // 外部运行实例句柄（故意使用相同 RuntimeId）。
        var sharedId = new RuntimeId(Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"));
        var foreignBuilder = new RuntimeBuilder(new RuntimeOptions { RuntimeId = sharedId });
        var foreignP = foreignBuilder.RegisterParticipant(TestNs, new SymbolName("p"));
        var foreignGrid = foreignBuilder.RegisterFixedGrid(TestNs, new SymbolName("g1"), LogicalInstant.Zero, TimeSpan.FromTicks(10));
        var foreignCmd = foreignBuilder.RegisterCommand<Unit>(TestNs, new SymbolName("op_a"), foreignP, (_, _) => CommandResult.Accept());

        var builder = new RuntimeBuilder(new RuntimeOptions { RuntimeId = sharedId });
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var g1 = builder.RegisterFixedGrid(TestNs, new SymbolName("g1"), LogicalInstant.Zero, TimeSpan.FromTicks(10));
        var g2 = builder.RegisterFixedGrid(TestNs, new SymbolName("g2"), LogicalInstant.Zero, TimeSpan.FromTicks(15));
        var cmdA = builder.RegisterCommand<Unit>(TestNs, new SymbolName("op_a"), p, (_, _) => CommandResult.Accept());
        var cmdB = builder.RegisterCommand<Unit>(TestNs, new SymbolName("op_b"), p, (_, _) => CommandResult.Accept());

        // 直接与嵌套 AnyOf 中的跨实例 BoundarySourceId / OperationToken 均被拒绝。
        Assert.Throws<InvalidOperationException>(() =>
            builder.RegisterBoundaryCoordinator(new SymbolName("bad_src"), p, BoundaryTrigger.OnSources(foreignGrid), (_, _) => ParticipantResult.Accept()));
        Assert.Throws<InvalidOperationException>(() =>
            builder.RegisterBoundaryCoordinator(
                new SymbolName("bad_nested_src"),
                p,
                BoundaryTrigger.AnyOf(BoundaryTrigger.AllBoundaries, BoundaryTrigger.AnyOf(BoundaryTrigger.OnSources(foreignGrid))),
                (_, _) => ParticipantResult.Accept()));
        Assert.Throws<InvalidOperationException>(() =>
            builder.RegisterBoundaryCoordinator(new SymbolName("bad_op"), p, BoundaryTrigger.OnDueOperations(foreignCmd.Token), (_, _) => ParticipantResult.Accept()));
        Assert.Throws<InvalidOperationException>(() =>
            builder.RegisterBoundaryCoordinator(
                new SymbolName("bad_nested_op"),
                p,
                BoundaryTrigger.AnyOf(BoundaryTrigger.OnSources(g1), BoundaryTrigger.OnDueOperations(foreignCmd.Token)),
                (_, _) => ParticipantResult.Accept()));

        var opAHits = new List<long>();
        var compositeHits = new List<long>();
        var g2Hits = new List<long>();

        builder.RegisterBoundaryCoordinator(
            new SymbolName("only_op_a"),
            p,
            BoundaryTrigger.OnDueOperations(cmdA.Token),
            (_, b) =>
            {
                opAHits.Add(b.Interval.End.Ticks);
                return ParticipantResult.Accept();
            });

        var nestedTrigger = BoundaryTrigger.AnyOf(
            BoundaryTrigger.AnyOf(BoundaryTrigger.OnSources(g1)),
            BoundaryTrigger.OnDueOperations(cmdA.Token));

        builder.RegisterBoundaryCoordinator(
            new SymbolName("g1_or_op_a"),
            p,
            nestedTrigger,
            (_, b) =>
            {
                compositeHits.Add(b.Interval.End.Ticks);
                return ParticipantResult.Accept();
            });

        builder.RegisterBoundaryCoordinator(
            new SymbolName("only_g2"),
            p,
            BoundaryTrigger.OnSources(g2),
            (_, b) =>
            {
                g2Hits.Add(b.Interval.End.Ticks);
                return ParticipantResult.Accept();
            });

        using var runtime = builder.Build();
        runtime.SubmitCommand(cmdB, Unit.Value, effectiveAt: new LogicalInstant(4));
        runtime.SubmitCommand(cmdA, Unit.Value, effectiveAt: new LogicalInstant(6));

        // 边界序列应为：4(cmdB), 6(cmdA), 10(g1), 15(g2), 18(纯截断)。
        var receipt = runtime.AdvanceTo(new LogicalInstant(18));
        Assert.Equal(AdvanceStatus.Completed, receipt.Status);
        Assert.Equal(5, receipt.BoundariesExecuted);
        Assert.Equal<long>(new long[] { 6 }, opAHits);
        Assert.Equal<long>(new long[] { 6, 10 }, compositeHits);
        Assert.Equal<long>(new long[] { 15 }, g2Hits);
    }
}
