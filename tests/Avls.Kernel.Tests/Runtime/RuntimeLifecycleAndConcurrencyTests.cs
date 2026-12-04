// ============================================================================
// 模块分层：Test - Layer 1 Runtime 验收测试（Avls.Kernel.Tests.Runtime）
// 文件职责：验证 F15 空运行实例与多实例隔离、F10 同刻版本单调与只读零递增、F07 同步递归与同刻环路预算、
//           F16/§5.4 拒绝结算/阻塞/人工修复/重试/处置/外部取消全生命周期、R09/G09 确定性并发接纳与背压/取消/关闭、
//           R10/G10 全类别 CommitRecord 与有界历史环缓冲缺口语义，以及 §10.1 极值与序号溢出防护。
// ============================================================================

using Avls.Kernel.Messaging;
using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.Scheduling;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Tests.Runtime;

/// <summary>
/// 针对 <c>KernelRuntime</c> 生命周期、预算防护、故障恢复、确定性并发接纳（R09/G09）、
/// 统一提交历史（R10/G10）与极值溢出（§10.1）的验收测试。
/// </summary>
public sealed class RuntimeLifecycleAndConcurrencyTests
{
    private static readonly NamespaceId TestNs = new("test.runtime");
    private static readonly TimeSpan SyncTimeout = TimeSpan.FromSeconds(10);

    private sealed class MutableBox
    {
        public string Tag { get; set; } = string.Empty;
        public List<int> Items { get; set; } = [];
    }

    /// <summary>
    /// F15：验证零模块、零状态、零命令的空 <see cref="KernelRuntime"/> 能够按配置初始时刻启动、
    /// 读取快照、正向推进、拒绝负向推进、拒绝默认命令、幂等关闭，并在关闭后继续提供最后已提交快照。
    /// </summary>
    [Fact]
    public void EmptyRuntime_LifecycleAndFinalSnapshotAfterClose()
    {
        var initial = new LogicalInstant(123);
        var builder = new RuntimeBuilder(new RuntimeOptions { InitialInstant = initial });
        var runtime = builder.Build();

        Assert.Equal(RuntimeStatus.Running, runtime.Status);
        var initSnap = runtime.GetSnapshot();
        Assert.Equal(runtime.Id, initSnap.RuntimeId);
        Assert.Equal(initial, initSnap.Instant);
        Assert.Equal(Revision.Zero, initSnap.Revision);
        Assert.Equal(0, initSnap.ActivePendingWorkCount);
        Assert.Equal(0, initSnap.BlockedWorkCount);

        var advPos = runtime.AdvanceTo(new LogicalInstant(200));
        Assert.Equal(AdvanceStatus.Completed, advPos.Status);
        Assert.Equal(new LogicalInstant(200), advPos.EndInstant);
        Assert.Equal(1, advPos.BoundariesExecuted);
        Assert.Equal(new Revision(1), advPos.EndRevision);

        var advNeg = runtime.AdvanceTo(new LogicalInstant(150));
        Assert.Equal(AdvanceStatus.InvalidTarget, advNeg.Status);
        Assert.Equal(new LogicalInstant(200), runtime.GetSnapshot().Instant);
        Assert.Equal(new Revision(1), runtime.GetSnapshot().Revision);

        Assert.Throws<InvalidOperationException>(() => runtime.SubmitCommand(default(CommandKey<int>), 1));

        // 幂等关闭与释放。
        runtime.Close();
        runtime.Close();
        runtime.Dispose();
        Assert.Equal(RuntimeStatus.Closed, runtime.Status);

        Assert.Equal(AdvanceStatus.Closed, runtime.AdvanceTo(new LogicalInstant(250)).Status);
        Assert.Equal(ExternalCancelStatus.Closed, runtime.CancelExternalWork(default).Status);
        Assert.Equal(RecoveryStatus.Closed, runtime.RetryBlockedWork(default).Status);
        Assert.Equal(RecoveryStatus.Closed, runtime.DisposeBlockedWork(default, "drop").Status);
        Assert.Equal(RecoveryStatus.Closed, runtime.ExecuteManualCommandWhenBlocked(default).Status);

        // 关闭后仍可读取最后已提交快照。
        var finalSnap = runtime.GetSnapshot();
        Assert.Equal(new LogicalInstant(200), finalSnap.Instant);
        Assert.Equal(new Revision(1), finalSnap.Revision);
    }

    /// <summary>
    /// F15：验证两个具有完全相同 <see cref="RuntimeId"/> 与命名空间的独立运行实例彼此彻底隔离，无共享可变静态状态。
    /// </summary>
    [Fact]
    public void TwoRuntimes_WithIdenticalRuntimeIdAndNamespace_AreCompletelyIsolated()
    {
        var sharedId = new RuntimeId(Guid.Parse("22222222-3333-4444-5555-666666666666"));

        static (KernelRuntime Rt, StateKey<int> Key, CommandKey<int> Cmd) Create(RuntimeId id)
        {
            var b = new RuntimeBuilder(new RuntimeOptions { RuntimeId = id });
            var p = b.RegisterParticipant(TestNs, new SymbolName("worker"));
            var own = b.RegisterOwner(TestNs, new SymbolName("own"), p);
            var key = b.RegisterDirectState(own, new SymbolName("val"), 10);
            var cmd = b.RegisterCommand<int>(TestNs, new SymbolName("set"), p, (ctx, v) =>
            {
                ctx.Write(key, v);
                return CommandResult.Accept();
            });
            return (b.Build(), key, cmd);
        }

        var (rt1, key1, cmd1) = Create(sharedId);
        var (rt2, key2, _) = Create(sharedId);
        using (rt1)
        using (rt2)
        {
            var adm1 = rt1.SubmitCommand(cmd1, 999);
            rt1.AdvanceTo(new LogicalInstant(50));

            var snap1 = rt1.GetSnapshot();
            var snap2 = rt2.GetSnapshot();
            Assert.Equal(999, snap1.Read(key1));
            Assert.Equal(new LogicalInstant(50), snap1.Instant);
            Assert.Equal(new Revision(3), snap1.Revision);

            Assert.Equal(10, snap2.Read(key2));
            Assert.Equal(LogicalInstant.Zero, snap2.Instant);
            Assert.Equal(Revision.Zero, snap2.Revision);
            Assert.Equal(0, rt2.GetDiagnostics().LastWorkIssuanceSerial);

            // 跨实例句柄被严格拒绝。
            Assert.Throws<InvalidOperationException>(() => snap2.Read(key1));
            Assert.Equal(ExternalCancelStatus.Faulted, rt2.CancelExternalWork(adm1.WorkId!.Value).Status);
        }
    }

    /// <summary>
    /// F10：验证同一逻辑时刻的多次提交使 <see cref="Revision"/> 严格递增，
    /// 而纯只读操作与无到期工作的 <c>AdvanceTo(Now)</c> 绝不递增版本号。
    /// </summary>
    [Fact]
    public void SameInstantCommits_StrictlyIncreaseRevision_WhilePureReadsAndNoOpAdvanceDoNot()
    {
        var builder = new RuntimeBuilder(new RuntimeOptions { InitialInstant = new LogicalInstant(50) });
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
        var counter = builder.RegisterDirectState(own, new SymbolName("counter"), 0);
        var query = builder.RegisterQuery<Unit, int>(TestNs, new SymbolName("get"), (v, _) => v.Read(counter));
        var inc = builder.RegisterCommand<int>(TestNs, new SymbolName("inc"), p, (ctx, d) =>
        {
            ctx.Write(counter, ctx.ReadCurrent(counter) + d);
            return CommandResult.Accept();
        });

        using var runtime = builder.Build();
        var a1 = runtime.SubmitCommand(inc, 1);
        var a2 = runtime.SubmitCommand(inc, 2);
        var adv = runtime.AdvanceTo(new LogicalInstant(50));

        Assert.Equal(new Revision(1), a1.Revision);
        Assert.Equal(new Revision(2), a2.Revision);
        Assert.Equal(2, adv.Commits.Length);
        Assert.Equal(new Revision(3), adv.Commits[0].Revision);
        Assert.Equal(new Revision(4), adv.Commits[1].Revision);
        Assert.All(adv.Commits, c => Assert.Equal(new LogicalInstant(50), c.Instant));

        var stableRev = runtime.GetSnapshot().Revision;
        Assert.Equal(new Revision(4), stableRev);

        // 纯只读接口与零工作 AdvanceTo(Now) 均不得改变版本号。
        Assert.Equal(3, runtime.ExecuteQuery(query, Unit.Value));
        _ = runtime.GetSnapshot();
        _ = runtime.ReadCommitHistory(new Revision(1));
        _ = runtime.GetDiagnostics();
        _ = runtime.GetPendingWorkSnapshot();
        _ = runtime.GetBlockedWorkSnapshot();
        _ = runtime.GetLatestFacts();

        var noop = runtime.AdvanceTo(new LogicalInstant(50));
        Assert.Equal(AdvanceStatus.Completed, noop.Status);
        Assert.Empty(noop.Commits);
        Assert.Equal(stableRev, noop.EndRevision);
        Assert.Equal(stableRev, runtime.GetSnapshot().Revision);
    }

    /// <summary>
    /// F07：验证同步参与者递归 <c>A -&gt; B -&gt; A</c> 触及 <see cref="RuntimeOptions.MaxParticipantCallDepth"/> 后
    /// 返回 <see cref="AdvanceStatus.BudgetExhausted"/>，草稿完整回滚，工作项安全迁入阻塞集合。
    /// </summary>
    [Fact]
    public void SynchronousRecursion_HitsMaxParticipantCallDepth_RollsBackAndBlocksWork()
    {
        var builder = new RuntimeBuilder(new RuntimeOptions { MaxParticipantCallDepth = 5 });
        var pA = builder.RegisterParticipant(TestNs, new SymbolName("a"));
        var pB = builder.RegisterParticipant(TestNs, new SymbolName("b"));
        var ownA = builder.RegisterOwner(TestNs, new SymbolName("own_a"), pA);
        var ownB = builder.RegisterOwner(TestNs, new SymbolName("own_b"), pB);
        var countA = builder.RegisterDirectState(ownA, new SymbolName("count"), 0);
        var countB = builder.RegisterDirectState(ownB, new SymbolName("count"), 0);

        ParticipantOperation<int, int> opA = default;
        ParticipantOperation<int, int> opB = default;

        opA = builder.RegisterParticipantOperation<int, int>(
            TestNs,
            new SymbolName("op_a"),
            pA,
            (ctx, n) =>
            {
                ctx.Write(countA, ctx.ReadCurrent(countA) + 1);
                return ctx.Invoke(opB, n + 1);
            },
            allowedCallers: [pB]);

        opB = builder.RegisterParticipantOperation<int, int>(
            TestNs,
            new SymbolName("op_b"),
            pB,
            (ctx, n) =>
            {
                ctx.Write(countB, ctx.ReadCurrent(countB) + 1);
                return ctx.Invoke(opA, n + 1);
            },
            allowedCallers: [pA]);

        var start = builder.RegisterCommand<Unit>(
            TestNs,
            new SymbolName("start"),
            pA,
            (ctx, _) =>
            {
                ctx.Write(countA, 1);
                ctx.Invoke(opB, 1);
                return CommandResult.Accept();
            });

        using var runtime = builder.Build();
        var adm = runtime.SubmitCommand(start, Unit.Value);
        var receipt = runtime.AdvanceTo(LogicalInstant.Zero);

        Assert.Equal(AdvanceStatus.BudgetExhausted, receipt.Status);
        Assert.Equal("budget.MaxParticipantCallDepth", receipt.Failure?.Code);
        Assert.Equal(RuntimeStatus.Blocked, runtime.Status);

        var snap = runtime.GetSnapshot();
        Assert.Equal(0, snap.Read(countA));
        Assert.Equal(0, snap.Read(countB));
        Assert.Equal(adm.WorkId, Assert.Single(runtime.GetBlockedWorkSnapshot()).Id);
    }

    /// <summary>
    /// F07 / §6.3：验证跨事务同刻环路 <c>A -&gt; B -&gt; A</c> 触及 <see cref="RuntimeOptions.MaxWorkItemsPerInstant"/> 时停止且不越过 <c>Now</c>；
    /// 后续不带 <see cref="AdvanceOptions.AdditionalSameInstantWorkBudget"/> 的调用仍返回 <see cref="AdvanceStatus.BudgetExhausted"/>；
    /// 传入显式追加额度后精确推进对应条数。
    /// </summary>
    [Fact]
    public void CrossTransactionSameInstantLoop_HitsMaxWorkItemsPerInstant_RequiresExplicitAdditionalBudget()
    {
        var builder = new RuntimeBuilder(new RuntimeOptions
        {
            MaxWorkItemsPerInstant = 4,
            MaxMicrostepPerInstant = 1000,
        });

        var pA = builder.RegisterParticipant(TestNs, new SymbolName("a"));
        var pB = builder.RegisterParticipant(TestNs, new SymbolName("b"));
        var ownA = builder.RegisterOwner(TestNs, new SymbolName("own_a"), pA);
        var ticks = builder.RegisterDirectState(ownA, new SymbolName("ticks"), 0);
        var keepLooping = builder.RegisterDirectState(ownA, new SymbolName("loop"), true);

        CommandKey<Unit> cmdA = default;
        CommandKey<Unit> cmdB = default;

        cmdA = builder.RegisterCommand<Unit>(
            TestNs,
            new SymbolName("cmd_a"),
            pA,
            (ctx, _) =>
            {
                ctx.Write(ticks, ctx.ReadCurrent(ticks) + 1);
                if (ctx.ReadCurrent(keepLooping))
                {
                    ctx.Defer(cmdB, Unit.Value);
                }

                return CommandResult.Accept();
            },
            allowedDeferredCallers: [pB]);

        cmdB = builder.RegisterCommand<Unit>(
            TestNs,
            new SymbolName("cmd_b"),
            pB,
            (ctx, _) =>
            {
                if (ctx.ReadCurrent(keepLooping))
                {
                    ctx.Defer(cmdA, Unit.Value);
                }

                return CommandResult.Accept();
            },
            allowedDeferredCallers: [pA]);

        using var runtime = builder.Build();
        runtime.SubmitCommand(cmdA, Unit.Value);

        var batch1 = runtime.AdvanceTo(new LogicalInstant(10));
        Assert.Equal(AdvanceStatus.BudgetExhausted, batch1.Status);
        Assert.Equal(LogicalInstant.Zero, batch1.EndInstant);
        Assert.Equal(4, batch1.WorkItemsExecuted);
        Assert.True(batch1.HasPendingDueWork);
        Assert.Single(runtime.GetPendingWorkSnapshot());
        Assert.Equal(4, runtime.GetDiagnostics().SameInstantWorkCount);

        // 不提供 AdditionalSameInstantWorkBudget 再次调用，必须仍被同刻环路保护拦截。
        var retryNoExtra = runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.Equal(AdvanceStatus.BudgetExhausted, retryNoExtra.Status);
        Assert.Equal(0, retryNoExtra.WorkItemsExecuted);
        Assert.Empty(retryNoExtra.Commits);

        // 显式追加 3 条同刻工作预算，应精确再执行 3 条。
        var batchExtra = runtime.AdvanceTo(
            new LogicalInstant(10),
            new AdvanceOptions { AdditionalSameInstantWorkBudget = 3 });
        Assert.Equal(AdvanceStatus.BudgetExhausted, batchExtra.Status);
        Assert.Equal(LogicalInstant.Zero, batchExtra.EndInstant);
        Assert.Equal(3, batchExtra.WorkItemsExecuted);
        Assert.Equal(7, runtime.GetDiagnostics().SameInstantWorkCount);
        Assert.Single(runtime.GetPendingWorkSnapshot());

        // 追加额度消耗完毕后，再次无额外额度调用仍应停止。
        var retryAgain = runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.Equal(AdvanceStatus.BudgetExhausted, retryAgain.Status);
        Assert.Equal(0, retryAgain.WorkItemsExecuted);
    }

    /// <summary>
    /// F07：验证跨事务同刻派生链触及 <see cref="RuntimeOptions.MaxMicrostepPerInstant"/> 时停止、保留未执行工作项，
    /// 仅在显式提供 <see cref="AdvanceOptions.AdditionalSameInstantMicrostepBudget"/> 后继续推进。
    /// </summary>
    [Fact]
    public void CrossTransactionSameInstantLoop_HitsMaxMicrostepPerInstant_RequiresExplicitAdditionalBudget()
    {
        var builder = new RuntimeBuilder(new RuntimeOptions
        {
            MaxMicrostepPerInstant = 3,
            MaxWorkItemsPerInstant = 100,
        });

        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
        var depthState = builder.RegisterDirectState(own, new SymbolName("depth"), -1);

        CommandKey<int> chain = default;
        chain = builder.RegisterCommand<int>(
            TestNs,
            new SymbolName("chain"),
            p,
            (ctx, step) =>
            {
                ctx.Write(depthState, step);
                ctx.Defer(chain, step + 1);
                return CommandResult.Accept();
            },
            allowedDeferredCallers: [p]);

        using var runtime = builder.Build();
        runtime.SubmitCommand(chain, 0);

        // 执行 microstep 0, 1, 2, 3（共 4 项），在 microstep=4 > 3 处停止。
        var r1 = runtime.AdvanceTo(new LogicalInstant(10));
        Assert.Equal(AdvanceStatus.BudgetExhausted, r1.Status);
        Assert.Equal(LogicalInstant.Zero, r1.EndInstant);
        Assert.Equal(4, r1.WorkItemsExecuted);
        Assert.Equal(3, runtime.GetSnapshot().Read(depthState));
        Assert.Equal(4, Assert.Single(runtime.GetPendingWorkSnapshot()).OrderKey.Microstep);

        // 不追加额度时继续返回 BudgetExhausted。
        var r2 = runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.Equal(AdvanceStatus.BudgetExhausted, r2.Status);
        Assert.Equal(0, r2.WorkItemsExecuted);

        // 追加 2 级微步额度 -> 精确执行 microstep 4 与 5，停在 6。
        var r3 = runtime.AdvanceTo(
            LogicalInstant.Zero,
            new AdvanceOptions { AdditionalSameInstantMicrostepBudget = 2 });
        Assert.Equal(AdvanceStatus.BudgetExhausted, r3.Status);
        Assert.Equal(2, r3.WorkItemsExecuted);
        Assert.Equal(5, runtime.GetSnapshot().Read(depthState));
        Assert.Equal(6, Assert.Single(runtime.GetPendingWorkSnapshot()).OrderKey.Microstep);
    }

    /// <summary>
    /// F07：验证单次调用的 <see cref="AdvanceOptions.MaxBoundariesOverride"/> 与
    /// <see cref="AdvanceOptions.MaxWorkItemsOverride"/> 支持无损多批快进恢复。
    /// </summary>
    [Fact]
    public void PerCallBoundaryAndWorkBudgets_AllowCleanMultiBatchResume()
    {
        static (int Sum, Revision Rev, LogicalInstant End) RunBatched(int? maxBoundaries, int? maxWork)
        {
            var builder = new RuntimeBuilder();
            var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
            var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
            var sum = builder.RegisterDirectState(own, new SymbolName("sum"), 0);
            var grid = builder.RegisterFixedGrid(TestNs, new SymbolName("g10"), LogicalInstant.Zero, TimeSpan.FromTicks(10));

            var add = builder.RegisterCommand<int>(
                TestNs,
                new SymbolName("add"),
                p,
                (ctx, d) =>
                {
                    ctx.Write(sum, ctx.ReadCurrent(sum) + d);
                    return CommandResult.Accept();
                },
                allowExternalSubmission: false,
                allowedDeferredCallers: [p]);

            builder.RegisterBoundaryCoordinator(
                new SymbolName("emit"),
                p,
                BoundaryTrigger.OnSources(grid),
                (ctx, b) =>
                {
                    ctx.Defer(add, (int)b.Interval.End.Ticks);
                    ctx.Defer(add, 1);
                    return ParticipantResult.Accept();
                });

            using var runtime = builder.Build();
            var opts = new AdvanceOptions
            {
                MaxBoundariesOverride = maxBoundaries,
                MaxWorkItemsOverride = maxWork,
            };

            var target = new LogicalInstant(50);
            var batches = 0;
            while (true)
            {
                batches++;
                Assert.True(batches <= 50, "Multi-batch resume did not converge within expected step count.");
                var r = runtime.AdvanceTo(target, opts);
                if (r.Status == AdvanceStatus.Completed)
                {
                    break;
                }

                Assert.Equal(AdvanceStatus.BudgetExhausted, r.Status);
            }

            var snap = runtime.GetSnapshot();
            return (snap.Read(sum), snap.Revision, snap.Instant);
        }

        var full = RunBatched(null, null);
        var byBoundary = RunBatched(2, null);
        var byWork = RunBatched(null, 2);

        Assert.Equal(155, full.Sum); // (10+20+30+40+50) + 5*1
        Assert.Equal(full, byBoundary);
        Assert.Equal(full, byWork);
    }

    /// <summary>
    /// F16 / §5.4：验证 <see cref="CommandRejectionDisposition.SettleAndConsume"/> 正常拒绝时，
    /// 丢弃失败草稿中的全部写入、延迟定时器与暂存事实，并以独立 <see cref="CommitKind.WorkRejectionSettlement"/> 移除工作。
    /// </summary>
    [Fact]
    public void SettleAndConsume_NormalRejection_DiscardsPartialDraftAndConsumesWork()
    {
        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
        var val = builder.RegisterDirectState(own, new SymbolName("val"), 10);
        var fact = builder.RegisterFact<string>(TestNs, new SymbolName("evt"), p);

        var timer = builder.RegisterCommand<Unit>(
            TestNs, new SymbolName("timer"), p, (_, _) => CommandResult.Accept(),
            allowExternalSubmission: false, allowedDeferredCallers: [p]);

        var reason = new RejectionReason(RejectionCategory.RuleViolation, "order.invalid", "Invalid order payload.");
        var cmd = builder.RegisterCommand<Unit>(
            TestNs,
            new SymbolName("reject_me"),
            p,
            (ctx, _) =>
            {
                ctx.Write(val, 999);
                ctx.Defer(timer, Unit.Value, new LogicalInstant(20));
                ctx.RecordFact(fact, "discarded-fact");
                return CommandResult.RejectAndSettle(reason);
            });

        using var runtime = builder.Build();
        var adm = runtime.SubmitCommand(cmd, Unit.Value);
        var receipt = runtime.AdvanceTo(LogicalInstant.Zero);

        Assert.Equal(AdvanceStatus.Completed, receipt.Status);
        Assert.Equal(RuntimeStatus.Running, runtime.Status);

        var commit = Assert.Single(receipt.Commits);
        Assert.Equal(CommitKind.WorkRejectionSettlement, commit.Kind);
        Assert.Equal(reason, commit.Rejection);
        Assert.Equal(adm.WorkId!.Value, Assert.Single(commit.ConsumedWorkIds));
        Assert.Empty(commit.WrittenStates);
        Assert.Empty(commit.ScheduledWorkIds);
        Assert.Empty(commit.Facts);

        Assert.Equal(10, runtime.GetSnapshot().Read(val));
        Assert.Empty(runtime.GetPendingWorkSnapshot());
        Assert.Empty(runtime.GetBlockedWorkSnapshot());
        Assert.Empty(runtime.GetLatestFacts());
    }

    /// <summary>
    /// F16 / §5.4：验证 <see cref="CommandRejectionDisposition.BlockForRecovery"/> 拒绝与未处理异常故障
    /// 均完整丢弃草稿、迁入阻塞集合（<see cref="CommitKind.WorkFaultBlock"/>）、将状态置为 <see cref="RuntimeStatus.Blocked"/>，
    /// 并阻止后续 <c>AdvanceTo</c> 越过时间边界。
    /// </summary>
    /// <param name="isException">为 <see langword="true"/> 时抛出异常，否则返回阻塞拒绝。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BlockForRecovery_RejectionOrException_DiscardsDraftAndHaltsAdvancement(bool isException)
    {
        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
        var val = builder.RegisterDirectState(own, new SymbolName("val"), 7);
        var fact = builder.RegisterFact<string>(TestNs, new SymbolName("evt"), p);
        var timer = builder.RegisterCommand<Unit>(
            TestNs, new SymbolName("timer"), p, (_, _) => CommandResult.Accept(),
            allowExternalSubmission: false, allowedDeferredCallers: [p]);

        var failing = builder.RegisterCommand<Unit>(
            TestNs,
            new SymbolName("fail"),
            p,
            (ctx, _) =>
            {
                ctx.Write(val, 888);
                ctx.Defer(timer, Unit.Value, new LogicalInstant(10));
                ctx.RecordFact(fact, "must-not-publish");
                if (isException)
                {
                    throw new InvalidOperationException("unhandled crash");
                }

                return CommandResult.Reject(new RejectionReason(RejectionCategory.RuleViolation, "need.repair", "Requires repair."));
            },
            defaultRejectionDisposition: CommandRejectionDisposition.BlockForRecovery);

        using var runtime = builder.Build();
        var adm = runtime.SubmitCommand(failing, Unit.Value);
        var r1 = runtime.AdvanceTo(new LogicalInstant(50));

        Assert.Equal(AdvanceStatus.Blocked, r1.Status);
        Assert.Equal(LogicalInstant.Zero, r1.EndInstant);
        Assert.Equal(RuntimeStatus.Blocked, runtime.Status);

        var blockCommit = Assert.Single(r1.Commits);
        Assert.Equal(CommitKind.WorkFaultBlock, blockCommit.Kind);
        Assert.Equal(adm.WorkId!.Value, Assert.Single(blockCommit.BlockedWorkIds));
        Assert.Equal(isException ? "Fault" : "Rejected", blockCommit.Failure?.Category);

        Assert.Equal(7, runtime.GetSnapshot().Read(val));
        Assert.Empty(runtime.GetPendingWorkSnapshot());
        Assert.Single(runtime.GetBlockedWorkSnapshot());
        Assert.Empty(runtime.GetLatestFacts());

        // 再次尝试推进必须立即以 Blocked 停止且不递增版本。
        var revBefore = runtime.GetSnapshot().Revision;
        var r2 = runtime.AdvanceTo(new LogicalInstant(50));
        Assert.Equal(AdvanceStatus.Blocked, r2.Status);
        Assert.Empty(r2.Commits);
        Assert.Equal(revBefore, runtime.GetSnapshot().Revision);
    }

    /// <summary>
    /// F16 / G01：验证阻塞期人工修复（授权校验 + <see cref="CommitKind.ManualRecoveryExecution"/>）、
    /// 失败重试递增 <c>AttemptCount</c> 且可变载荷干净重物化、成功重试恰好消费一次（二次重试返回 <c>NotFound</c>）、
    /// 故障与重试间的防 ABA <see cref="WorkId"/> 严格单调（旧句柄无法误取消新延迟工作），以及 <c>DisposeBlockedWork</c>。
    /// </summary>
    [Fact]
    public void RecoveryLifecycle_ManualRepairRetryExactlyOnceG01AndDispose()
    {
        var boxCodec = new JsonValueCodec<MutableBox>();
        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
        var ready = builder.RegisterDirectState(own, new SymbolName("ready"), false);
        var processedCount = builder.RegisterDirectState(own, new SymbolName("processed"), 0);

        var childExecuted = new List<string>();
        var childCmd = builder.RegisterCommand<string>(
            TestNs,
            new SymbolName("child"),
            p,
            (_, label) =>
            {
                childExecuted.Add(label);
                return CommandResult.Accept();
            },
            allowExternalSubmission: false,
            allowedDeferredCallers: [p]);

        var issuedChildIds = new List<WorkId>();
        var seenTags = new List<string>();

        var mainCmd = builder.RegisterCommand<MutableBox>(
            TestNs,
            new SymbolName("main"),
            p,
            (ctx, box) =>
            {
                // 验证每次重试均从独占冻结字节重新物化，上次失败的原地修改不会污染下次尝试。
                seenTags.Add($"{box.Tag}:{box.Items.Count}");
                box.Tag = "mutated-during-attempt";
                box.Items.Add(999);

                var childId = ctx.Defer(childCmd, "from-main", new LogicalInstant(10));
                issuedChildIds.Add(childId);

                if (!ctx.ReadBefore(ready))
                {
                    throw new InvalidOperationException("system not ready");
                }

                ctx.Write(processedCount, ctx.ReadCurrent(processedCount) + 1);
                return CommandResult.Accept();
            },
            payloadCodec: boxCodec);

        var unauthRepair = builder.RegisterCommand<Unit>(
            TestNs, new SymbolName("unauth_repair"), p, (_, _) => CommandResult.Accept(),
            allowManualExecutionWhenBlocked: false);

        var authRepair = builder.RegisterCommand<Unit>(
            TestNs,
            new SymbolName("auth_repair"),
            p,
            (ctx, _) =>
            {
                ctx.Write(ready, true);
                return CommandResult.Accept();
            },
            allowManualExecutionWhenBlocked: true);

        WorkId oldFaultedChildToTryCancel = default;
        bool? oldCancelResult = null;
        var tryCancelOldCmd = builder.RegisterCommand<Unit>(
            TestNs,
            new SymbolName("try_cancel_old"),
            p,
            (ctx, _) =>
            {
                oldCancelResult = ctx.CancelWork(oldFaultedChildToTryCancel);
                return CommandResult.Accept();
            });

        var alwaysFailCmd = builder.RegisterCommand<Unit>(
            TestNs, new SymbolName("always_fail"), p, (_, _) => throw new InvalidOperationException("fatal"));

        using var runtime = builder.Build();
        var mainAdm = runtime.SubmitCommand(mainCmd, new MutableBox { Tag = "clean", Items = [1, 2] });
        var mainId = mainAdm.WorkId!.Value;

        // 第 1 次尝试故障并阻塞。
        Assert.Equal(AdvanceStatus.Blocked, runtime.AdvanceTo(LogicalInstant.Zero).Status);
        Assert.Equal(1, Assert.Single(runtime.GetBlockedWorkSnapshot()).AttemptCount);

        // 修复前重试 -> StillBlocked 且 AttemptCount == 2。
        var retryFail = runtime.RetryBlockedWork(mainId);
        Assert.Equal(RecoveryStatus.StillBlocked, retryFail.Status);
        Assert.Equal(2, retryFail.Failure?.AttemptCount);
        Assert.Equal(2, Assert.Single(runtime.GetBlockedWorkSnapshot()).AttemptCount);

        // 阻塞期人工执行未授权命令 -> Unauthorized。
        var unauthAdm = runtime.SubmitCommand(unauthRepair, Unit.Value);
        Assert.Equal(RecoveryStatus.Unauthorized, runtime.ExecuteManualCommandWhenBlocked(unauthAdm.WorkId!.Value).Status);

        // 阻塞期人工执行已授权修复命令 -> ManualRecoveryExecution。
        var repairAdm = runtime.SubmitCommand(authRepair, Unit.Value);
        var repairReceipt = runtime.ExecuteManualCommandWhenBlocked(repairAdm.WorkId!.Value);
        Assert.Equal(RecoveryStatus.Succeeded, repairReceipt.Status);
        Assert.Equal(CommitKind.ManualRecoveryExecution, repairReceipt.Commit?.Kind);
        Assert.True(runtime.GetSnapshot().Read(ready));
        Assert.Equal(RuntimeStatus.Blocked, runtime.Status);

        // 清理未授权命令以免干扰后续断言。
        Assert.Equal(ExternalCancelStatus.Cancelled, runtime.CancelExternalWork(unauthAdm.WorkId!.Value).Status);

        // 修复后重试成功并恢复 Running。
        var retryOk = runtime.RetryBlockedWork(mainId);
        Assert.Equal(RecoveryStatus.Succeeded, retryOk.Status);
        Assert.Equal(CommitKind.WorkExecution, retryOk.Commit?.Kind);
        Assert.Equal(RuntimeStatus.Running, runtime.Status);
        Assert.Equal(1, runtime.GetSnapshot().Read(processedCount));

        // 同一 WorkId 再次重试 -> NotFound（恰好成功执行一次）。
        var revAfterSuccess = runtime.GetSnapshot().Revision;
        var retryDuplicate = runtime.RetryBlockedWork(mainId);
        Assert.Equal(RecoveryStatus.NotFound, retryDuplicate.Status);
        Assert.Equal(revAfterSuccess, runtime.GetSnapshot().Revision);

        // 3 次尝试均拿到未被污染的原始 Codec 载荷。
        Assert.Equal<string>(new[] { "clean:2", "clean:2", "clean:2" }, seenTags);

        // G01：3 次尝试签发的 child WorkId 严格递增，且旧故障句柄无法取消重试成功发布的 child 工作。
        Assert.Equal(3, issuedChildIds.Count);
        Assert.True(issuedChildIds[1].IssuanceSerial > issuedChildIds[0].IssuanceSerial);
        Assert.True(issuedChildIds[2].IssuanceSerial > issuedChildIds[1].IssuanceSerial);
        oldFaultedChildToTryCancel = issuedChildIds[0];

        runtime.SubmitCommand(tryCancelOldCmd, Unit.Value);
        var adv10 = runtime.AdvanceTo(new LogicalInstant(10));
        Assert.Equal(AdvanceStatus.Completed, adv10.Status);
        Assert.False(oldCancelResult);
        Assert.Equal<string>(new[] { "from-main" }, childExecuted);

        // DisposeBlockedWork 移除阻塞项、记录处置原因并恢复 Running。
        var badAdm = runtime.SubmitCommand(alwaysFailCmd, Unit.Value);
        Assert.Equal(AdvanceStatus.Blocked, runtime.AdvanceTo(new LogicalInstant(10)).Status);
        Assert.Throws<ArgumentException>(() => runtime.DisposeBlockedWork(badAdm.WorkId!.Value, "   "));

        var disp = runtime.DisposeBlockedWork(badAdm.WorkId!.Value, "operator-approved-drop");
        Assert.Equal(RecoveryStatus.Succeeded, disp.Status);
        Assert.Equal(CommitKind.WorkDisposition, disp.Commit?.Kind);
        Assert.Equal("operator-approved-drop", disp.Commit?.DispositionReason);
        Assert.Equal(badAdm.WorkId!.Value, Assert.Single(disp.Commit!.DisposedWorkIds));
        Assert.Equal(RuntimeStatus.Running, runtime.Status);
        Assert.Empty(runtime.GetBlockedWorkSnapshot());
    }

    /// <summary>
    /// 验证 <see cref="KernelRuntime.CancelExternalWork"/> 的幂等性、已消费历史不可撤销、
    /// 拒绝取消参与者/规则派生工作以及拒绝默认/跨实例 <see cref="WorkId"/>。
    /// </summary>
    [Fact]
    public void CancelExternalWork_EnforcesAuthorizationIdempotencyAndHistoryImmutability()
    {
        var foreignBuilder = new RuntimeBuilder();
        var fp = foreignBuilder.RegisterParticipant(TestNs, new SymbolName("p"));
        var fcmd = foreignBuilder.RegisterCommand<Unit>(TestNs, new SymbolName("c"), fp, (_, _) => CommandResult.Accept());
        using var foreignRt = foreignBuilder.Build();
        var foreignWorkId = foreignRt.SubmitCommand(fcmd, Unit.Value).WorkId!.Value;

        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
        var state = builder.RegisterDirectState(own, new SymbolName("s"), 0);

        var noopCmd = builder.RegisterCommand<Unit>(
            TestNs, new SymbolName("noop"), p, (_, _) => CommandResult.Accept(),
            allowedDeferredCallers: [p]);

        builder.RegisterStateChangeRule(
            new SymbolName("emit_rule"),
            [state.Id],
            noopCmd,
            (TransactionValidationView _, out Unit payload) =>
            {
                payload = Unit.Value;
                return true;
            });

        WorkId participantDeferredId = default;
        var spawnCmd = builder.RegisterCommand<int>(
            TestNs,
            new SymbolName("spawn"),
            p,
            (ctx, v) =>
            {
                ctx.Write(state, v);
                participantDeferredId = ctx.Defer(noopCmd, Unit.Value, new LogicalInstant(50));
                return CommandResult.Accept();
            });

        using var runtime = builder.Build();

        // 1. 取消外部待处理工作 + 幂等二次取消（不递增版本）。
        var extAdm = runtime.SubmitCommand(noopCmd, Unit.Value, effectiveAt: new LogicalInstant(100));
        var c1 = runtime.CancelExternalWork(extAdm.WorkId!.Value);
        Assert.Equal(ExternalCancelStatus.Cancelled, c1.Status);
        Assert.Equal(CommitKind.WorkCancellation, c1.Commit?.Kind);

        var revAfterCancel = runtime.GetSnapshot().Revision;
        var c2 = runtime.CancelExternalWork(extAdm.WorkId!.Value);
        Assert.Equal(ExternalCancelStatus.NotFoundOrAlreadySettled, c2.Status);
        Assert.Null(c2.Commit);
        Assert.Equal(revAfterCancel, runtime.GetSnapshot().Revision);

        // 2. 消费 spawnCmd（产生 1 条参与者延迟工作 + 1 条规则派生工作）。
        var spawnAdm = runtime.SubmitCommand(spawnCmd, 77);
        var step = runtime.AdvanceTo(LogicalInstant.Zero, new AdvanceOptions { MaxWorkItemsOverride = 1 });
        Assert.Equal(AdvanceStatus.BudgetExhausted, step.Status);

        // 取消已消费的外部工作不会撤销 state=77 且不递增版本。
        var revAfterSpawn = runtime.GetSnapshot().Revision;
        var cConsumed = runtime.CancelExternalWork(spawnAdm.WorkId!.Value);
        Assert.Equal(ExternalCancelStatus.NotFoundOrAlreadySettled, cConsumed.Status);
        Assert.Equal(revAfterSpawn, runtime.GetSnapshot().Revision);
        Assert.Equal(77, runtime.GetSnapshot().Read(state));

        // 3. 外部取消参与者派生与规则派生工作 -> Unauthorized。
        Assert.Equal(ExternalCancelStatus.Unauthorized, runtime.CancelExternalWork(participantDeferredId).Status);
        var ruleWork = Assert.Single(runtime.GetPendingWorkSnapshot(), w => w.Issuer.Kind == WorkIssuerKind.StateChangeRule);
        Assert.Equal(ExternalCancelStatus.Unauthorized, runtime.CancelExternalWork(ruleWork.Id).Status);

        // 4. 默认与跨实例 WorkId -> Faulted。
        Assert.Equal(ExternalCancelStatus.Faulted, runtime.CancelExternalWork(default).Status);
        Assert.Equal(ExternalCancelStatus.Faulted, runtime.CancelExternalWork(foreignWorkId).Status);
    }

    /// <summary>
    /// R09 / G09：使用确定性同步屏障暂停 <c>AdvanceTo</c>，验证并发外部提交进入缓冲队列，
    /// 并在 <see cref="AdvanceIngressPolicy.YieldOnWaitingIngress"/> 下于紧邻的下一安全提交边界（1 步内）完成接纳并让渡。
    /// </summary>
    [Fact]
    public async Task ConcurrentIngress_YieldOnWaitingIngress_AdmitsAtVeryNextSafeBoundary()
    {
        using var enteredBoundary1 = new ManualResetEventSlim(false);
        using var releaseBoundary1 = new ManualResetEventSlim(false);

        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
        var received = builder.RegisterDirectState(own, new SymbolName("received"), 0);
        var grid = builder.RegisterFixedGrid(TestNs, new SymbolName("g10"), LogicalInstant.Zero, TimeSpan.FromTicks(10));

        var extCmd = builder.RegisterCommand<int>(TestNs, new SymbolName("ext"), p, (ctx, v) =>
        {
            ctx.Write(received, v);
            return CommandResult.Accept();
        });

        builder.RegisterBoundaryCoordinator(new SymbolName("pause_once"), p, BoundaryTrigger.OnSources(grid), (_, b) =>
        {
            if (b.Interval.End.Ticks == 10)
            {
                enteredBoundary1.Set();
                Assert.True(releaseBoundary1.Wait(SyncTimeout));
            }

            return ParticipantResult.Accept();
        });

        using var runtime = builder.Build();
        var advanceTask = Task.Run(() => runtime.AdvanceTo(
            new LogicalInstant(50),
            new AdvanceOptions { IngressPolicy = AdvanceIngressPolicy.YieldOnWaitingIngress }));

        Assert.True(enteredBoundary1.Wait(SyncTimeout));

        // 写者处于活动状态时，SubmitCommandAsync 立即入队缓冲并返回未完成任务（零 Sleep）。
        var submitTask = runtime.SubmitCommandAsync(extCmd, 99);
        Assert.False(submitTask.IsCompleted);
        Assert.Equal(1, runtime.GetDiagnostics().BufferedIngressCount);

        releaseBoundary1.Set();

        var advReceipt = await advanceTask.WaitAsync(SyncTimeout);
        var admReceipt = await submitTask.WaitAsync(SyncTimeout);

        Assert.Equal(AdvanceStatus.Yielded, advReceipt.Status);
        Assert.Equal(1, advReceipt.BoundariesExecuted);
        Assert.Equal(new LogicalInstant(10), advReceipt.EndInstant);
        Assert.Equal(1, advReceipt.AdmittedDuringAdvanceCount);
        Assert.True(advReceipt.HasPendingDueWork);
        Assert.Equal(0, advReceipt.WaitingIngressCount);

        Assert.Equal(AdmissionStatus.Admitted, admReceipt.Status);
        Assert.Equal(new LogicalInstant(10), admReceipt.EffectiveAt);
        Assert.Equal(0, runtime.GetSnapshot().Read(received));
    }

    /// <summary>
    /// R09 / G09：验证在 <see cref="AdvanceIngressPolicy.AdmitAndContinue"/> 策略下，
    /// 暂停期间到达的外部命令在下一安全边界接纳后立即于同一次 <c>AdvanceTo</c> 调用中执行。
    /// </summary>
    [Fact]
    public async Task ConcurrentIngress_AdmitAndContinue_AdmitsAndExecutesDuringSameAdvance()
    {
        using var enteredBoundary1 = new ManualResetEventSlim(false);
        using var releaseBoundary1 = new ManualResetEventSlim(false);

        LogicalInstant? executedAt = null;
        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
        var val = builder.RegisterDirectState(own, new SymbolName("val"), 0);
        var grid = builder.RegisterFixedGrid(TestNs, new SymbolName("g10"), LogicalInstant.Zero, TimeSpan.FromTicks(10));

        var extCmd = builder.RegisterCommand<int>(TestNs, new SymbolName("ext"), p, (ctx, v) =>
        {
            executedAt = ctx.CurrentInstant;
            ctx.Write(val, v);
            return CommandResult.Accept();
        });

        builder.RegisterBoundaryCoordinator(new SymbolName("pause_once"), p, BoundaryTrigger.OnSources(grid), (_, b) =>
        {
            if (b.Interval.End.Ticks == 10)
            {
                enteredBoundary1.Set();
                Assert.True(releaseBoundary1.Wait(SyncTimeout));
            }

            return ParticipantResult.Accept();
        });

        using var runtime = builder.Build();
        var advanceTask = Task.Run(() => runtime.AdvanceTo(
            new LogicalInstant(50),
            new AdvanceOptions { IngressPolicy = AdvanceIngressPolicy.AdmitAndContinue }));

        Assert.True(enteredBoundary1.Wait(SyncTimeout));
        var submitTask = runtime.SubmitCommandAsync(extCmd, 321);
        Assert.Equal(1, runtime.GetDiagnostics().BufferedIngressCount);

        releaseBoundary1.Set();

        var advReceipt = await advanceTask.WaitAsync(SyncTimeout);
        var admReceipt = await submitTask.WaitAsync(SyncTimeout);

        Assert.Equal(AdvanceStatus.Completed, advReceipt.Status);
        Assert.Equal(new LogicalInstant(50), advReceipt.EndInstant);
        Assert.Equal(5, advReceipt.BoundariesExecuted);
        Assert.Equal(1, advReceipt.AdmittedDuringAdvanceCount);
        Assert.Equal(1, advReceipt.WorkItemsExecuted);
        Assert.True(admReceipt.IsAdmitted);
        Assert.Equal(new LogicalInstant(10), executedAt);
        Assert.Equal(321, runtime.GetSnapshot().Read(val));
    }

    /// <summary>
    /// R09 / G09：验证紧循环连续 <c>AdvanceTo</c> 压力下，外部提交者在有界边界数内必然获接纳，绝不发生饥饿。
    /// </summary>
    [Fact]
    public async Task ConcurrentIngress_TightLoopContinuousAdvance_CompletesWithoutStarvation()
    {
        using var enteredFirst = new ManualResetEventSlim(false);
        using var releaseFirst = new ManualResetEventSlim(false);
        using var enteredMid = new ManualResetEventSlim(false);
        using var releaseMid = new ManualResetEventSlim(false);

        var builder = new RuntimeBuilder(new RuntimeOptions { MaxIngressAdmissionsPerDrain = 2 });
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
        var sum = builder.RegisterDirectState(own, new SymbolName("sum"), 0);
        var grid = builder.RegisterFixedGrid(TestNs, new SymbolName("g1"), LogicalInstant.Zero, TimeSpan.FromTicks(1));

        var addCmd = builder.RegisterCommand<int>(TestNs, new SymbolName("add"), p, (ctx, v) =>
        {
            ctx.Write(sum, ctx.ReadCurrent(sum) + v);
            return CommandResult.Accept();
        });

        builder.RegisterBoundaryCoordinator(new SymbolName("gate"), p, BoundaryTrigger.OnSources(grid), (_, b) =>
        {
            if (b.Interval.End.Ticks == 1)
            {
                enteredFirst.Set();
                Assert.True(releaseFirst.Wait(SyncTimeout));
            }
            else if (b.Interval.End.Ticks == 25)
            {
                enteredMid.Set();
                Assert.True(releaseMid.Wait(SyncTimeout));
            }

            return ParticipantResult.Accept();
        });

        using var runtime = builder.Build();
        var advanceTask = Task.Run(() => runtime.AdvanceTo(
            new LogicalInstant(60),
            new AdvanceOptions { IngressPolicy = AdvanceIngressPolicy.AdmitAndContinue }));

        // 在第 1 步入队 5 条（每安全边界排空 2 条 -> 最多 3 个边界内全部接纳，远早于 T=25）。
        Assert.True(enteredFirst.Wait(SyncTimeout));
        var wave1 = Enumerable.Range(1, 5).Select(i => runtime.SubmitCommandAsync(addCmd, i)).ToArray();
        Assert.Equal(5, runtime.GetDiagnostics().BufferedIngressCount);
        releaseFirst.Set();

        var wave1Receipts = await Task.WhenAll(wave1).WaitAsync(SyncTimeout);
        Assert.All(wave1Receipts, r =>
        {
            Assert.Equal(AdmissionStatus.Admitted, r.Status);
            Assert.True(r.EffectiveAt!.Value.Ticks <= 4);
        });

        // 在第 25 步再入队 3 条。
        Assert.True(enteredMid.Wait(SyncTimeout));
        var wave2 = Enumerable.Range(6, 3).Select(i => runtime.SubmitCommandAsync(addCmd, i)).ToArray();
        releaseMid.Set();

        var wave2Receipts = await Task.WhenAll(wave2).WaitAsync(SyncTimeout);
        Assert.All(wave2Receipts, r =>
        {
            Assert.Equal(AdmissionStatus.Admitted, r.Status);
            Assert.True(r.EffectiveAt!.Value.Ticks <= 27);
        });

        var advReceipt = await advanceTask.WaitAsync(SyncTimeout);
        Assert.Equal(AdvanceStatus.Completed, advReceipt.Status);
        Assert.Equal(8, advReceipt.AdmittedDuringAdvanceCount);
        Assert.Equal(36, runtime.GetSnapshot().Read(sum)); // 1+2+...+8
    }

    /// <summary>
    /// R09 / G09：验证外部缓冲区满载（<see cref="RuntimeOptions.MaxIngressQueueCapacity"/> = 2）时，
    /// 第 3 条提交立即返回 <see cref="AdmissionStatus.Backpressure"/> 而不阻塞、也不丢弃已有 2 条排队请求。
    /// </summary>
    [Fact]
    public async Task ConcurrentIngress_Backpressure_RejectsThirdWithoutDroppingFirstTwo()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);

        var builder = new RuntimeBuilder(new RuntimeOptions { MaxIngressQueueCapacity = 2 });
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var cmd = builder.RegisterCommand<int>(TestNs, new SymbolName("c"), p, (_, _) => CommandResult.Accept());

        builder.RegisterIntervalEvolver(new SymbolName("pause"), p, (_, _, _) =>
        {
            entered.Set();
            Assert.True(release.Wait(SyncTimeout));
            return ParticipantResult.Accept();
        });

        using var runtime = builder.Build();
        var advTask = Task.Run(() => runtime.AdvanceTo(new LogicalInstant(10)));
        Assert.True(entered.Wait(SyncTimeout));

        var t1 = runtime.SubmitCommandAsync(cmd, 1);
        var t2 = runtime.SubmitCommandAsync(cmd, 2);
        Assert.Equal(2, runtime.GetDiagnostics().BufferedIngressCount);

        // 第 3 条立即以 Backpressure 同步完成。
        var t3 = runtime.SubmitCommandAsync(cmd, 3);
        Assert.True(t3.IsCompleted);
        var r3 = await t3;
        Assert.Equal(AdmissionStatus.Backpressure, r3.Status);
        Assert.Equal(2, runtime.GetDiagnostics().BufferedIngressCount);

        release.Set();
        await advTask.WaitAsync(SyncTimeout);

        var r1 = await t1.WaitAsync(SyncTimeout);
        var r2 = await t2.WaitAsync(SyncTimeout);
        Assert.Equal(AdmissionStatus.Admitted, r1.Status);
        Assert.Equal(AdmissionStatus.Admitted, r2.Status);
        Assert.True(r2.OrderSequence > r1.OrderSequence);
    }

    /// <summary>
    /// R09 / G09：验证正式接纳前取消 <see cref="CancellationToken"/> 返回 <see cref="AdmissionStatus.Cancelled"/>
    /// 且绝不进入 <c>CommitRoot</c>（同时立即释放背压配额），而正式接纳后取消不会撤销已接纳工作。
    /// </summary>
    [Fact]
    public async Task ConcurrentIngress_PreAdmissionCancellationPreventsRootMutation_PostAdmissionDoesNotRevoke()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);

        var executed = new List<int>();
        var builder = new RuntimeBuilder(new RuntimeOptions { MaxIngressQueueCapacity = 2 });
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var cmd = builder.RegisterCommand<int>(TestNs, new SymbolName("c"), p, (_, v) =>
        {
            executed.Add(v);
            return CommandResult.Accept();
        });

        builder.RegisterIntervalEvolver(new SymbolName("pause"), p, (_, _, _) =>
        {
            entered.Set();
            Assert.True(release.Wait(SyncTimeout));
            return ParticipantResult.Accept();
        });

        using var runtime = builder.Build();

        // 已预先取消的令牌绝不触碰提交根。
        using var preCts = new CancellationTokenSource();
        preCts.Cancel();
        var preReceipt = await runtime.SubmitCommandAsync(cmd, 0, cancellationToken: preCts.Token);
        Assert.Equal(AdmissionStatus.Cancelled, preReceipt.Status);
        Assert.Equal(Revision.Zero, runtime.GetSnapshot().Revision);

        var advTask = Task.Run(() => runtime.AdvanceTo(new LogicalInstant(10)));
        Assert.True(entered.Wait(SyncTimeout));

        using var cts1 = new CancellationTokenSource();
        using var cts2 = new CancellationTokenSource();

        var t1 = runtime.SubmitCommandAsync(cmd, 1, cancellationToken: cts1.Token);
        var t2 = runtime.SubmitCommandAsync(cmd, 2, cancellationToken: cts2.Token);
        Assert.Equal(2, runtime.GetDiagnostics().BufferedIngressCount);

        // 在写者释放前取消 t1 -> 立即 Cancelled 且释放配额，t3 可顺利入队。
        cts1.Cancel();
        var r1 = await t1.WaitAsync(SyncTimeout);
        Assert.Equal(AdmissionStatus.Cancelled, r1.Status);
        Assert.Null(r1.Commit);
        Assert.Equal(1, runtime.GetDiagnostics().BufferedIngressCount);

        var t3 = runtime.SubmitCommandAsync(cmd, 3);
        Assert.Equal(2, runtime.GetDiagnostics().BufferedIngressCount);

        release.Set();
        await advTask.WaitAsync(SyncTimeout);

        var r2 = await t2.WaitAsync(SyncTimeout);
        var r3 = await t3.WaitAsync(SyncTimeout);
        Assert.Equal(AdmissionStatus.Admitted, r2.Status);
        Assert.Equal(AdmissionStatus.Admitted, r3.Status);

        // 正式接纳后再取消 cts2 不得撤销 t2。
        cts2.Cancel();
        var runReceipt = runtime.AdvanceTo(new LogicalInstant(10));
        Assert.Equal(AdvanceStatus.Completed, runReceipt.Status);
        Assert.Equal<int>(new[] { 2, 3 }, executed);
    }

    /// <summary>
    /// R09 / G09：验证 <c>Close()</c> 与暂停中的 <c>AdvanceTo</c> 并发竞态时，
    /// 未接纳缓冲请求立即收到 <see cref="AdmissionStatus.Closed"/>，<c>AdvanceTo</c> 在安全提交边界返回
    /// <see cref="AdvanceStatus.Closed"/>，且最后已提交快照保持一致可读。
    /// </summary>
    [Fact]
    public async Task ConcurrentClose_RacingWithPausedAdvanceTo_StopsCleanlyAtSafeBoundary()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);

        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
        var step = builder.RegisterDirectState(own, new SymbolName("step"), 0);
        var grid = builder.RegisterFixedGrid(TestNs, new SymbolName("g10"), LogicalInstant.Zero, TimeSpan.FromTicks(10));
        var cmd = builder.RegisterCommand<int>(TestNs, new SymbolName("c"), p, (_, _) => CommandResult.Accept());

        builder.RegisterBoundaryCoordinator(new SymbolName("tick"), p, BoundaryTrigger.OnSources(grid), (ctx, b) =>
        {
            ctx.Write(step, (int)b.Interval.End.Ticks);
            if (b.Interval.End.Ticks == 10)
            {
                entered.Set();
                Assert.True(release.Wait(SyncTimeout));
            }

            return ParticipantResult.Accept();
        });

        using var runtime = builder.Build();
        var advTask = Task.Run(() => runtime.AdvanceTo(new LogicalInstant(50)));
        Assert.True(entered.Wait(SyncTimeout));

        var bufferedTask = runtime.SubmitCommandAsync(cmd, 1);
        Assert.Equal(1, runtime.GetDiagnostics().BufferedIngressCount);

        var closeTask = Task.Run(() => runtime.Close());

        // Close() 会先置 _closing=true 并立即拒绝全部未接纳缓冲项，再等待写者退出（确定性信号，零 Sleep）。
        var bufferedReceipt = await bufferedTask.WaitAsync(SyncTimeout);
        Assert.Equal(AdmissionStatus.Closed, bufferedReceipt.Status);

        release.Set();
        var advReceipt = await advTask.WaitAsync(SyncTimeout);
        await closeTask.WaitAsync(SyncTimeout);

        Assert.Equal(AdvanceStatus.Closed, advReceipt.Status);
        Assert.Equal(1, advReceipt.BoundariesExecuted);
        Assert.Equal(new LogicalInstant(10), advReceipt.EndInstant);
        Assert.Equal(RuntimeStatus.Closed, runtime.Status);

        var snap = runtime.GetSnapshot();
        Assert.Equal(new LogicalInstant(10), snap.Instant);
        Assert.Equal(10, snap.Read(step));

        Assert.Equal(AdmissionStatus.Closed, runtime.SubmitCommand(cmd, 2).Status);
    }

    /// <summary>
    /// 验证显式传入早于当前逻辑时刻 <c>Now</c> 的外部命令（包括并发推进越过目标时刻的场景）
    /// 均返回 <see cref="AdmissionStatus.PastInstantRejected"/> 且不修改提交根。
    /// </summary>
    [Fact]
    public async Task ExternalSubmission_PastEffectiveAt_ReturnsPastInstantRejected()
    {
        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);

        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var cmd = builder.RegisterCommand<Unit>(TestNs, new SymbolName("c"), p, (_, _) => CommandResult.Accept());

        var shouldPause = true;
        builder.RegisterIntervalEvolver(new SymbolName("pause"), p, (_, _, _) =>
        {
            if (shouldPause)
            {
                shouldPause = false;
                entered.Set();
                Assert.True(release.Wait(SyncTimeout));
            }

            return ParticipantResult.Accept();
        });

        using var runtime = builder.Build();

        // 并发场景：在 [0, 10) 推进中途提交 effectiveAt=5，待边界提交 Now=10 后排空接纳被判为过去时刻。
        var advTask = Task.Run(() => runtime.AdvanceTo(new LogicalInstant(10)));
        Assert.True(entered.Wait(SyncTimeout));
        var staleTask = runtime.SubmitCommandAsync(cmd, Unit.Value, effectiveAt: new LogicalInstant(5));
        release.Set();

        await advTask.WaitAsync(SyncTimeout);
        var staleReceipt = await staleTask.WaitAsync(SyncTimeout);
        Assert.Equal(AdmissionStatus.PastInstantRejected, staleReceipt.Status);

        // 同步场景：Now=10 时显式提交 effectiveAt=9。
        var revBefore = runtime.GetSnapshot().Revision;
        var pastReceipt = runtime.SubmitCommand(cmd, Unit.Value, effectiveAt: new LogicalInstant(9));
        Assert.Equal(AdmissionStatus.PastInstantRejected, pastReceipt.Status);
        Assert.Equal(revBefore, runtime.GetSnapshot().Revision);
        Assert.Empty(runtime.GetPendingWorkSnapshot());
    }

    /// <summary>
    /// F02：验证单逻辑写者原子更新耦合状态对 <c>(A = k, B = -k)</c> 期间，
    /// 多个并发无锁读者线程始终观察到完整一致的快照（<c>A + B == 0</c> 且版本号单调不减）。
    /// </summary>
    [Fact]
    public async Task ConcurrentSnapshotReaders_AlwaysObserveAtomicCoupledState()
    {
        var builder = new RuntimeBuilder();
        var pA = builder.RegisterParticipant(TestNs, new SymbolName("a"));
        var pB = builder.RegisterParticipant(TestNs, new SymbolName("b"));
        var ownA = builder.RegisterOwner(TestNs, new SymbolName("own_a"), pA);
        var ownB = builder.RegisterOwner(TestNs, new SymbolName("own_b"), pB);
        var stateA = builder.RegisterDirectState(ownA, new SymbolName("a"), 0);
        var stateB = builder.RegisterDirectState(ownB, new SymbolName("b"), 0);

        var setB = builder.RegisterParticipantOperation<int, Unit>(
            TestNs,
            new SymbolName("set_b"),
            pB,
            (ctx, v) =>
            {
                ctx.Write(stateB, v);
                return ParticipantResult<Unit>.Accept(Unit.Value);
            },
            allowedCallers: [pA]);

        var updatePair = builder.RegisterCommand<int>(
            TestNs,
            new SymbolName("update_pair"),
            pA,
            (ctx, k) =>
            {
                ctx.Write(stateA, k);
                var res = ctx.Invoke(setB, -k);
                Assert.True(res.IsAccepted);
                return CommandResult.Accept();
            });

        using var runtime = builder.Build();
        using var startGate = new ManualResetEventSlim(false);
        using var stopCts = new CancellationTokenSource();
        long totalReads = 0;

        var readers = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            startGate.Wait();
            var lastRev = Revision.Zero;
            while (!stopCts.IsCancellationRequested)
            {
                var snap = runtime.GetSnapshot();
                var a = snap.Read(stateA);
                var b = snap.Read(stateB);
                Assert.Equal(0, a + b);
                Assert.True(snap.Revision >= lastRev);
                lastRev = snap.Revision;
                Interlocked.Increment(ref totalReads);
            }
        })).ToArray();

        startGate.Set();
        for (var k = 1; k <= 200; k++)
        {
            runtime.SubmitCommand(updatePair, k);
            var r = runtime.AdvanceTo(new LogicalInstant(k));
            Assert.Equal(AdvanceStatus.Completed, r.Status);
        }

        stopCts.Cancel();
        await Task.WhenAll(readers).WaitAsync(SyncTimeout);

        var finalSnap = runtime.GetSnapshot();
        Assert.Equal(200, finalSnap.Read(stateA));
        Assert.Equal(-200, finalSnap.Read(stateB));
        Assert.True(Volatile.Read(ref totalReads) > 0);
    }

    /// <summary>
    /// R09：验证在活动命令回调内同线程重入任意运行时写/控制入口均立即抛出 <see cref="InvalidOperationException"/>
    /// 并毒化当前事务（即使回调捕获异常返回 Accept 也不会提交）。
    /// </summary>
    /// <param name="entryPoint">待测试的同线程重入入口名称。</param>
    [Theory]
    [InlineData("submit")]
    [InlineData("submit_async")]
    [InlineData("advance")]
    [InlineData("cancel")]
    [InlineData("close")]
    public void SameThreadReentrancy_ThrowsAndPoisonsEvenIfCaught(string entryPoint)
    {
        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
        var marker = builder.RegisterDirectState(own, new SymbolName("marker"), 0);

        KernelRuntime? runtimeRef = null;
        CommandKey<Unit> helperCmd = builder.RegisterCommand<Unit>(
            TestNs, new SymbolName("helper"), p, (_, _) => CommandResult.Accept());

        var caught = false;
        var reentrantCmd = builder.RegisterCommand<Unit>(
            TestNs,
            new SymbolName("reentrant"),
            p,
            (ctx, _) =>
            {
                ctx.Write(marker, 999);
                try
                {
                    switch (entryPoint)
                    {
                        case "submit":
                            runtimeRef!.SubmitCommand(helperCmd, Unit.Value);
                            break;
                        case "submit_async":
                            runtimeRef!.SubmitCommandAsync(helperCmd, Unit.Value);
                            break;
                        case "advance":
                            runtimeRef!.AdvanceTo(new LogicalInstant(1));
                            break;
                        case "cancel":
                            runtimeRef!.CancelExternalWork(default);
                            break;
                        case "close":
                            runtimeRef!.Close();
                            break;
                        default:
                            throw new ArgumentOutOfRangeException(nameof(entryPoint));
                    }
                }
                catch (InvalidOperationException)
                {
                    caught = true;
                }

                return CommandResult.Accept();
            });

        using var runtime = builder.Build();
        runtimeRef = runtime;
        runtime.SubmitCommand(reentrantCmd, Unit.Value);

        var receipt = runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.True(caught);
        Assert.Equal(AdvanceStatus.Blocked, receipt.Status);
        Assert.Equal(RuntimeStatus.Blocked, runtime.Status);
        Assert.Equal(0, runtime.GetSnapshot().Read(marker));
        Assert.Equal(CommitKind.WorkFaultBlock, Assert.Single(receipt.Commits).Kind);
    }

    /// <summary>
    /// R10 / G10：验证全部 8 类 <see cref="CommitKind"/> 均产出统一 <see cref="CommitRecord"/>、
    /// <see cref="FactCoordinate"/> 单调递增、<see cref="AdvanceReceipt.Commits"/> 完整保留批次内全部提交、
    /// 且 <see cref="KernelRuntime.GetLatestFacts"/> 被下一次提交覆盖而历史缓冲区完整保留。
    /// </summary>
    [Fact]
    public void CommitRecord_UniformAcrossAllEightKinds_WithMonotonicFactsAndBatchCompleteness()
    {
        var boxCodec = new JsonValueCodec<MutableBox>();
        var builder = new RuntimeBuilder(new RuntimeOptions { CommitHistoryCapacity = 64 });
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
        var state = builder.RegisterDirectState(own, new SymbolName("s"), 0);
        var factKey = builder.RegisterFact<MutableBox>(TestNs, new SymbolName("audit"), p, payloadCodec: boxCodec);

        var emitFactsCmd = builder.RegisterCommand<int>(TestNs, new SymbolName("emit"), p, (ctx, v) =>
        {
            ctx.Write(state, v);
            ctx.RecordFact(factKey, new MutableBox { Tag = "f0", Items = [v] });
            ctx.RecordFact(factKey, new MutableBox { Tag = "f1", Items = [v, v + 1] });
            return CommandResult.Accept();
        });

        var settleRejectCmd = builder.RegisterCommand<Unit>(TestNs, new SymbolName("reject_settle"), p, (_, _) =>
            CommandResult.RejectAndSettle("demo.reject", "settled"));

        var faultCmd = builder.RegisterCommand<Unit>(TestNs, new SymbolName("fault"), p, (_, _) =>
            throw new InvalidOperationException("block me"));

        var manualRepairCmd = builder.RegisterCommand<Unit>(TestNs, new SymbolName("repair"), p, (ctx, _) =>
        {
            ctx.Write(state, 100);
            return CommandResult.Accept();
        }, allowManualExecutionWhenBlocked: true);

        using var runtime = builder.Build();

        // 1. Admission + 2. WorkExecution（带 2 条可变事实）+ 3. WorkRejectionSettlement（同一 AdvanceTo 批次返回全部提交）。
        runtime.SubmitCommand(emitFactsCmd, 10);
        runtime.SubmitCommand(settleRejectCmd, Unit.Value);
        var multiAdv = runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.Equal(2, multiAdv.Commits.Length);
        Assert.Equal(CommitKind.WorkExecution, multiAdv.Commits[0].Kind);
        Assert.Equal(CommitKind.WorkRejectionSettlement, multiAdv.Commits[1].Kind);

        var f0 = multiAdv.Commits[0].Facts[0];
        var f1 = multiAdv.Commits[0].Facts[1];
        Assert.Equal(new FactCoordinate(runtime.Id, multiAdv.Commits[0].Revision, 0), f0.Coordinate);
        Assert.Equal(new FactCoordinate(runtime.Id, multiAdv.Commits[0].Revision, 1), f1.Coordinate);
        Assert.True(f0.Coordinate.CompareTo(f1.Coordinate) < 0);

        // LatestFacts 已被随后的 WorkRejectionSettlement 覆盖为空。
        Assert.Empty(runtime.GetLatestFacts());

        // 4. WorkCancellation。
        var toCancel = runtime.SubmitCommand(emitFactsCmd, 20, effectiveAt: new LogicalInstant(99));
        Assert.Equal(ExternalCancelStatus.Cancelled, runtime.CancelExternalWork(toCancel.WorkId!.Value).Status);

        // 5. WorkFaultBlock + 6. ManualRecoveryExecution + 7. WorkDisposition。
        var toFault = runtime.SubmitCommand(faultCmd, Unit.Value);
        Assert.Equal(AdvanceStatus.Blocked, runtime.AdvanceTo(LogicalInstant.Zero).Status);

        var repairAdm = runtime.SubmitCommand(manualRepairCmd, Unit.Value);
        Assert.Equal(RecoveryStatus.Succeeded, runtime.ExecuteManualCommandWhenBlocked(repairAdm.WorkId!.Value).Status);
        Assert.Equal(RecoveryStatus.Succeeded, runtime.DisposeBlockedWork(toFault.WorkId!.Value, "done").Status);

        // 8. TimeAdvance。
        Assert.Equal(AdvanceStatus.Completed, runtime.AdvanceTo(new LogicalInstant(25)).Status);

        var page = runtime.ReadCommitHistory(new Revision(1));
        Assert.False(page.HasGap);
        Assert.Equal(new Revision(1), page.EarliestAvailableRevision);
        Assert.Equal(runtime.GetSnapshot().Revision, page.CurrentRevision);

        for (var i = 0; i < page.Records.Length; i++)
        {
            Assert.Equal(runtime.Id, page.Records[i].RuntimeId);
            Assert.Equal(new Revision(i + 1), page.Records[i].Revision);
        }

        var kinds = page.Records.Select(r => r.Kind).ToHashSet();
        Assert.Contains(CommitKind.Admission, kinds);
        Assert.Contains(CommitKind.WorkExecution, kinds);
        Assert.Contains(CommitKind.WorkRejectionSettlement, kinds);
        Assert.Contains(CommitKind.WorkFaultBlock, kinds);
        Assert.Contains(CommitKind.WorkDisposition, kinds);
        Assert.Contains(CommitKind.WorkCancellation, kinds);
        Assert.Contains(CommitKind.TimeAdvance, kinds);
        Assert.Contains(CommitKind.ManualRecoveryExecution, kinds);

        // 历史缓冲区中仍保留早期事实，且 ReadPayload<T>() 每次解码均为独立副本。
        var historicFact = page.Records.First(r => r.Kind == CommitKind.WorkExecution).Facts[0];
        var copy1 = historicFact.ReadPayload<MutableBox>();
        copy1.Items.Add(9999);
        var copy2 = historicFact.ReadPayload<MutableBox>();
        Assert.Equal<int>(new[] { 10 }, copy2.Items);
        Assert.Throws<InvalidOperationException>(() => historicFact.ReadPayload<int>());
        Assert.False(historicFact.TryReadPayload<int>(out _));
    }

    /// <summary>
    /// R10 / G10：验证 <c>CommitHistoryBuffer</c> 在淘汰旧记录、容量为 0 及请求未来版本时的精确 <c>HasGap</c> 语义。
    /// </summary>
    [Fact]
    public void CommitHistoryBuffer_EvictionZeroCapacityAndFutureQuery_ReportsExactGapSemantics()
    {
        // 容量 = 3，产生 5 次提交（Rev 1..5）。
        var b3 = new RuntimeBuilder(new RuntimeOptions { CommitHistoryCapacity = 3 });
        using var rt3 = b3.Build();
        for (var t = 1; t <= 5; t++)
        {
            rt3.AdvanceTo(new LogicalInstant(t));
        }

        var gapPage = rt3.ReadCommitHistory(new Revision(1));
        Assert.True(gapPage.HasGap);
        Assert.Equal(new Revision(3), gapPage.EarliestAvailableRevision);
        Assert.Equal(new Revision(5), gapPage.CurrentRevision);
        Assert.Equal<long>(new long[] { 3, 4, 5 }, gapPage.Records.Select(r => r.Revision.Value));

        var exactPage = rt3.ReadCommitHistory(new Revision(3));
        Assert.False(exactPage.HasGap);
        Assert.Equal<long>(new long[] { 3, 4, 5 }, exactPage.Records.Select(r => r.Revision.Value));

        var futurePage = rt3.ReadCommitHistory(new Revision(6));
        Assert.False(futurePage.HasGap);
        Assert.Empty(futurePage.Records);
        Assert.Equal(new Revision(5), futurePage.CurrentRevision);

        // 容量 = 0。
        var b0 = new RuntimeBuilder(new RuntimeOptions { CommitHistoryCapacity = 0 });
        using var rt0 = b0.Build();
        var emptyBefore = rt0.ReadCommitHistory(new Revision(1));
        Assert.False(emptyBefore.HasGap);
        Assert.Empty(emptyBefore.Records);

        rt0.AdvanceTo(new LogicalInstant(1));
        var afterOne = rt0.ReadCommitHistory(new Revision(1));
        Assert.True(afterOne.HasGap);
        Assert.Null(afterOne.EarliestAvailableRevision);
        Assert.Empty(afterOne.Records);
        Assert.Equal(new Revision(1), afterOne.CurrentRevision);

        var futureZero = rt0.ReadCommitHistory(new Revision(2));
        Assert.False(futureZero.HasGap);
        Assert.Empty(futureZero.Records);
    }

    /// <summary>
    /// §10.1：验证 <see cref="LogicalInstant"/> 极值坐标下不可表示跨度返回 <see cref="AdvanceStatus.InvalidTarget"/>
    /// 且不修改提交根，而恰好等于 <see cref="TimeSpan.MaxValue"/> 的合法跨度可正常推进。
    /// </summary>
    [Fact]
    public void LogicalInstantExtremes_UnrepresentableSpan_ReturnsInvalidTargetWithoutMutatingRoot()
    {
        var minBuilder = new RuntimeBuilder(new RuntimeOptions { InitialInstant = new LogicalInstant(long.MinValue) });
        using var minRt = minBuilder.Build();

        var overflowAdv = minRt.AdvanceTo(new LogicalInstant(long.MaxValue));
        Assert.Equal(AdvanceStatus.InvalidTarget, overflowAdv.Status);
        Assert.Equal(new LogicalInstant(long.MinValue), minRt.GetSnapshot().Instant);
        Assert.Equal(Revision.Zero, minRt.GetSnapshot().Revision);

        var maxValidAdv = minRt.AdvanceTo(new LogicalInstant(-1)); // (-1) - long.MinValue == long.MaxValue
        Assert.Equal(AdvanceStatus.Completed, maxValidAdv.Status);
        Assert.Equal(new LogicalInstant(-1), minRt.GetSnapshot().Instant);

        var maxBuilder = new RuntimeBuilder(new RuntimeOptions { InitialInstant = new LogicalInstant(long.MaxValue) });
        using var maxRt = maxBuilder.Build();
        var stayAtMax = maxRt.AdvanceTo(new LogicalInstant(long.MaxValue));
        Assert.Equal(AdvanceStatus.Completed, stayAtMax.Status);
        Assert.Equal(0, stayAtMax.BoundariesExecuted);
    }

    /// <summary>
    /// §10.1：验证内部极值种子 <c>InitialRevisionSeed</c>、<c>InitialWorkIssuanceSerialSeed</c> 与
    /// <c>InitialOrderSequenceSeed</c> 达 <see cref="long.MaxValue"/> 时，接纳、工作执行与边界推进均安全故障且绝不回绕。
    /// </summary>
    [Fact]
    public void ExtremeSequenceSeeds_FailCleanlyWithoutWrapOrRootCorruption()
    {
        // 1. InitialRevisionSeed = long.MaxValue：接纳与边界推进均 Faulted。
        {
            var b = new RuntimeBuilder(new RuntimeOptions { InitialRevisionSeed = long.MaxValue });
            var p = b.RegisterParticipant(TestNs, new SymbolName("p"));
            var cmd = b.RegisterCommand<Unit>(TestNs, new SymbolName("c"), p, (_, _) => CommandResult.Accept());
            using var rt = b.Build();

            var adm = rt.SubmitCommand(cmd, Unit.Value);
            Assert.Equal(AdmissionStatus.Faulted, adm.Status);
            Assert.Equal(RuntimeStatus.Faulted, rt.Status);
            Assert.Equal(new Revision(long.MaxValue), rt.GetSnapshot().Revision);
            Assert.Empty(rt.GetPendingWorkSnapshot());
        }
        {
            var b = new RuntimeBuilder(new RuntimeOptions { InitialRevisionSeed = long.MaxValue });
            using var rt = b.Build();

            var adv = rt.AdvanceTo(new LogicalInstant(10));
            Assert.Equal(AdvanceStatus.Faulted, adv.Status);
            Assert.Equal(RuntimeStatus.Faulted, rt.Status);
            Assert.Equal(LogicalInstant.Zero, rt.GetSnapshot().Instant);
            Assert.Equal(new Revision(long.MaxValue), rt.GetSnapshot().Revision);
        }

        // 2. InitialRevisionSeed = long.MaxValue - 1：接纳升至 long.MaxValue，随后工作执行安全 Faulted 且保留原根。
        {
            var b = new RuntimeBuilder(new RuntimeOptions { InitialRevisionSeed = long.MaxValue - 1 });
            var p = b.RegisterParticipant(TestNs, new SymbolName("p"));
            var own = b.RegisterOwner(TestNs, new SymbolName("own"), p);
            var s = b.RegisterDirectState(own, new SymbolName("s"), 5);
            var cmd = b.RegisterCommand<Unit>(TestNs, new SymbolName("c"), p, (ctx, _) =>
            {
                ctx.Write(s, 99);
                return CommandResult.Accept();
            });
            using var rt = b.Build();

            var adm = rt.SubmitCommand(cmd, Unit.Value);
            Assert.True(adm.IsAdmitted);
            Assert.Equal(new Revision(long.MaxValue), adm.Revision);

            var adv = rt.AdvanceTo(LogicalInstant.Zero);
            Assert.Equal(AdvanceStatus.Faulted, adv.Status);
            Assert.Equal(RuntimeStatus.Faulted, rt.Status);
            Assert.Equal(new Revision(long.MaxValue), rt.GetSnapshot().Revision);
            Assert.Equal(5, rt.GetSnapshot().Read(s));
            Assert.Single(rt.GetPendingWorkSnapshot());
        }

        // 3. InitialWorkIssuanceSerialSeed = long.MaxValue（接纳）与 long.MaxValue - 1（事务内 Defer）。
        {
            var b = new RuntimeBuilder(new RuntimeOptions { InitialWorkIssuanceSerialSeed = long.MaxValue });
            var p = b.RegisterParticipant(TestNs, new SymbolName("p"));
            var cmd = b.RegisterCommand<Unit>(TestNs, new SymbolName("c"), p, (_, _) => CommandResult.Accept());
            using var rt = b.Build();

            Assert.Equal(AdmissionStatus.Faulted, rt.SubmitCommand(cmd, Unit.Value).Status);
            Assert.Equal(long.MaxValue, rt.GetDiagnostics().LastWorkIssuanceSerial);
            Assert.Equal(Revision.Zero, rt.GetSnapshot().Revision);
        }
        {
            var b = new RuntimeBuilder(new RuntimeOptions { InitialWorkIssuanceSerialSeed = long.MaxValue - 1 });
            var p = b.RegisterParticipant(TestNs, new SymbolName("p"));
            var own = b.RegisterOwner(TestNs, new SymbolName("own"), p);
            var s = b.RegisterDirectState(own, new SymbolName("s"), 1);
            CommandKey<Unit> deferSelf = default;
            deferSelf = b.RegisterCommand<Unit>(TestNs, new SymbolName("c"), p, (ctx, _) =>
            {
                ctx.Write(s, 2);
                ctx.Defer(deferSelf, Unit.Value, new LogicalInstant(10));
                return CommandResult.Accept();
            }, allowedDeferredCallers: [p]);
            using var rt = b.Build();

            Assert.True(rt.SubmitCommand(deferSelf, Unit.Value).IsAdmitted);
            var adv = rt.AdvanceTo(LogicalInstant.Zero);
            Assert.Equal(AdvanceStatus.Blocked, adv.Status);
            Assert.Equal("Overflow", adv.Failure?.Category);
            Assert.Equal("numeric.overflow", adv.Failure?.Code);
            Assert.Equal(1, rt.GetSnapshot().Read(s));
            Assert.Equal(long.MaxValue, rt.GetDiagnostics().LastWorkIssuanceSerial);
        }

        // 4. InitialOrderSequenceSeed = long.MaxValue（接纳）与 long.MaxValue - 1（事务内 Defer）。
        {
            var b = new RuntimeBuilder(new RuntimeOptions { InitialOrderSequenceSeed = long.MaxValue });
            var p = b.RegisterParticipant(TestNs, new SymbolName("p"));
            var cmd = b.RegisterCommand<Unit>(TestNs, new SymbolName("c"), p, (_, _) => CommandResult.Accept());
            using var rt = b.Build();

            Assert.Equal(AdmissionStatus.Faulted, rt.SubmitCommand(cmd, Unit.Value).Status);
            Assert.Equal(long.MaxValue, rt.GetDiagnostics().LastOrderSequence);
            Assert.Equal(Revision.Zero, rt.GetSnapshot().Revision);
        }
        {
            var b = new RuntimeBuilder(new RuntimeOptions { InitialOrderSequenceSeed = long.MaxValue - 1 });
            var p = b.RegisterParticipant(TestNs, new SymbolName("p"));
            var own = b.RegisterOwner(TestNs, new SymbolName("own"), p);
            var s = b.RegisterDirectState(own, new SymbolName("s"), 1);
            CommandKey<Unit> deferSelf = default;
            deferSelf = b.RegisterCommand<Unit>(TestNs, new SymbolName("c"), p, (ctx, _) =>
            {
                ctx.Write(s, 2);
                ctx.Defer(deferSelf, Unit.Value, new LogicalInstant(10));
                return CommandResult.Accept();
            }, allowedDeferredCallers: [p]);
            using var rt = b.Build();

            Assert.True(rt.SubmitCommand(deferSelf, Unit.Value).IsAdmitted);
            var adv = rt.AdvanceTo(LogicalInstant.Zero);
            Assert.Equal(AdvanceStatus.Blocked, adv.Status);
            Assert.Equal("Overflow", adv.Failure?.Category);
            Assert.Equal("numeric.overflow", adv.Failure?.Code);
            Assert.Equal(1, rt.GetSnapshot().Read(s));
            Assert.Equal(long.MaxValue, rt.GetDiagnostics().LastOrderSequence);
        }
    }

    /// <summary>
    /// 验证 <see cref="RuntimeOptions.Validate"/> 拒绝非正预算、负历史容量与无效显式 <see cref="RuntimeId"/>，
    /// 以及 <see cref="RuntimeBuilder"/> 拒绝重复 <c>Build()</c>、冻结后继续注册与违反初态最终约束。
    /// </summary>
    [Fact]
    public void RuntimeOptionsAndBuilder_RejectInvalidBudgetsDoubleBuildAndPostBuildRegistration()
    {
        Assert.Throws<ArgumentException>(() => (new RuntimeOptions { RuntimeId = default(RuntimeId) }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new RuntimeOptions { MaxParticipantCallDepth = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new RuntimeOptions { MaxCandidateDepth = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new RuntimeOptions { MaxCandidateAttemptsPerTransaction = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new RuntimeOptions { MaxPendingWork = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new RuntimeOptions { MaxDerivedWorkPerTransaction = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new RuntimeOptions { MaxFactsPerTransaction = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new RuntimeOptions { MaxIngressQueueCapacity = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new RuntimeOptions { MaxIngressAdmissionsPerDrain = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new RuntimeOptions { MaxBoundariesPerAdvance = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new RuntimeOptions { MaxWorkItemsPerAdvance = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new RuntimeOptions { MaxWorkItemsPerInstant = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new RuntimeOptions { MaxMicrostepPerInstant = 0 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new RuntimeOptions { CommitHistoryCapacity = -1 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new RuntimeOptions { InitialRevisionSeed = -1 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new RuntimeOptions { InitialWorkIssuanceSerialSeed = -1 }).Validate());
        Assert.Throws<ArgumentOutOfRangeException>(() => (new RuntimeOptions { InitialOrderSequenceSeed = -1 }).Validate());

        // 合法零历史容量通过校验。
        new RuntimeOptions { CommitHistoryCapacity = 0 }.Validate();

        // 重复 Build 与冻结后继续注册抛 InvalidOperationException。
        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        using var rt = builder.Build();
        Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.Throws<InvalidOperationException>(() => builder.RegisterParticipant(TestNs, new SymbolName("p2")));
        Assert.Throws<InvalidOperationException>(() => builder.RegisterOwner(TestNs, new SymbolName("own"), p));
        Assert.Throws<InvalidOperationException>(() => builder.RegisterFixedGrid(TestNs, new SymbolName("g"), LogicalInstant.Zero, TimeSpan.FromTicks(1)));

        // 非法初态在 Build() 时被全局最终约束立即拒绝。
        var badInit = new RuntimeBuilder();
        var bp = badInit.RegisterParticipant(TestNs, new SymbolName("p"));
        var bOwn = badInit.RegisterOwner(TestNs, new SymbolName("own"), bp);
        var bState = badInit.RegisterDirectState(bOwn, new SymbolName("positive"), -1);
        badInit.RegisterFinalConstraint(
            new SymbolName("must_be_positive"),
            v => v.Current.Read(bState) >= 0 ? ValidationResult.Valid : ValidationResult.Reject("init.neg", "negative"));
        Assert.Throws<InvalidOperationException>(() => badInit.Build());
    }
}
