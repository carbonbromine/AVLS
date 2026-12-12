// ============================================================================
// 模块分层：Test - K1 Runtime.Execution 回执连续性与故障恢复测试（Avls.Kernel.Tests.Runtime.Execution）
// 文件职责：覆盖 F21（BoundedKernelHost.AdvanceToAsync 交错提交零缺口连续性）、
//           CommitHistoryBuffer 环形覆盖 HasGap 精确报告，以及通过宿主观察故障停机、
//           target < Now 前置异常与 TryClearFault 恢复语义。
// ============================================================================

using Avls.Hosting;
using Avls.Kernel.Foundation.Primitives;
using static Avls.Kernel.Tests.Runtime.Execution.TestPayload;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;

namespace Avls.Kernel.Tests.Runtime.Execution;

/// <summary>
/// 针对 <see cref="BoundedKernelHost"/> 与 <see cref="CommitHistoryBuffer"/> 的回执连续性及故障处理测试套件（F21）。
/// </summary>
public sealed class ReceiptContinuityAndFaultTests
{
    private static LogicalInstant Minutes(int m) => new(TimeSpan.FromMinutes(m).Ticks);

    /// <summary>
    /// F21（交错提交零缺口）：在 <c>CommitHistoryCapacity = 3</c> 远小于窗口总提交数的条件下，
    /// 验证 <see cref="BoundedKernelHost.AdvanceToAsync(LogicalInstant, int?, int?, CancellationToken)"/> 仍能连续收集窗口内的全部交错提交
    /// （<c>Admission</c>、<c>Cancel</c>、<c>Execute</c>、<c>ScheduledWork</c>、<c>RejectionSettlement</c>、<c>TimeBoundary</c>），
    /// 满足 <c>StartRevision + Commits.Count == EndRevision</c> 且同时验证有界历史缓冲正确报告 <c>HasGap</c>。
    /// </summary>
    [Fact]
    public async Task F21_InterleavedHostAdvanceToAsync_ShouldPreserveContiguousCommitsAndReportHistoryGaps()
    {
        var t0 = Minutes(0);
        var t10 = Minutes(10);

        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("f21.continuity"),
            InitialInstant = t0,
            CommitHistoryCapacity = 3
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("biz"), new SymbolName("op"));
        StateHandle sumKey = builder.RegisterState(owner, new SymbolName("sum"), Pack(0), new(Valid<int>));

        TransactionHandle addTx = builder.RegisterTransaction(
            owner,
            new NamespaceId("biz"),
            new SymbolName("add"),
            FunctionOf<int, int>((ctx, x) =>
            {
                int next = ctx.Read(sumKey).Unpack<int>() + x;
                ctx.Write(sumKey, Pack(next));
                return next;
            }),
            TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        TransactionHandle rejectableTx = builder.RegisterTransaction(
            owner,
            new NamespaceId("biz"),
            new SymbolName("rejectable"),
            ActionOf<int>((ctx, _) => ctx.Reject("CONSUMED", "expected rejection")),
            TransactionPermissions.All,
            new(RejectionPolicy.Consumable, Valid<int>, Valid<int>));

        using KernelRuntime runtime = builder.Build();
        RuntimeClient client = runtime.CreateClient(owner);
        using var host = new BoundedKernelHost(
            runtime,
            new BoundedKernelHostOptions
            {
                MaxIngressAdmissionsPerBatch = 2,
                MaxAdvanceStepsPerHostSlice = 2
            },
            autoDrive: false);

        // 先排入一个未来工作（准备后续取消）和一个可消费工作。
        Task<AdmissionReceipt> schedCancelTarget = host.SubmitScheduleAsync(client, addTx, Pack(999), Minutes(8));
        Task<AdmissionReceipt> schedRejectWork = host.SubmitScheduleAsync(client, rejectableTx, Pack(1), Minutes(3));
        while (host.PumpOnce())
        {
        }

        WorkId workToCancel = (await schedCancelTarget).WorkId!.Value;
        Assert.Equal(AdmissionStatus.Accepted, (await schedRejectWork).Status);

        // 启动 AdvanceTo(t10)，同时在推进中间穿插 SubmitSchedule、SubmitCancel 和 SubmitExecute。
        Task<AdvanceReceipt> advanceTask = host.AdvanceToAsync(t10);
        Assert.True(host.PumpOnce());

        Task<AdmissionReceipt> midSched = host.SubmitScheduleAsync(client, addTx, Pack(50), Minutes(6));
        Task<CancelReceipt> midCancel = host.SubmitCancelAsync(client, workToCancel);
        Task<ExecuteReceipt> midExec = host.SubmitExecuteAsync(client, addTx, Pack(25));

        while (!advanceTask.IsCompleted)
        {
            if (!host.PumpOnce())
            {
                break;
            }
        }

        AdvanceReceipt adv = await advanceTask;
        Assert.Equal(ExecutionStopReason.Completed, adv.StopReason);
        Assert.Equal(t10, adv.EndNow);
        Assert.Equal(AdmissionStatus.Accepted, (await midSched).Status);
        Assert.Equal(CancelStatus.Cancelled, (await midCancel).Status);
        Assert.Equal(ExecuteStatus.Committed, (await midExec).Status);

        // 核心 F21 不变量：AdvanceReceipt.Commits 必须从 StartRevision + 1 连续到 EndRevision，零缺口。
        Assert.Equal(adv.EndRevision.Value - adv.StartRevision.Value, adv.Commits.Count);
        Assert.True(adv.Commits.Count >= 6);

        long expectedRev = adv.StartRevision.Value + 1;
        foreach (CommitRecord record in adv.Commits)
        {
            Assert.Equal(expectedRev, record.Revision.Value);
            expectedRev++;
        }

        // 确认覆盖多种交错提交源：Admission、Cancel、Execute、ScheduledWork、RejectionSettlement、TimeBoundary。
        CommitSource[] sources = adv.Commits.Select(c => c.Source).Distinct().ToArray();
        Assert.Contains(CommitSource.Admission, sources);
        Assert.Contains(CommitSource.Cancel, sources);
        Assert.Contains(CommitSource.Execute, sources);
        Assert.Contains(CommitSource.ScheduledWork, sources);
        Assert.Contains(CommitSource.RejectionSettlement, sources);
        Assert.Contains(CommitSource.TimeBoundary, sources);

        // 有界历史缓冲区仅保留最近 3 条：读取早期版本报告 HasGap = true，读取保留起点报告 HasGap = false。
        CommitHistoryPage gapped = host.ReadCommitHistory(new Revision(1));
        Assert.True(gapped.HasGap);
        Assert.Equal(adv.EndRevision, gapped.LatestRevision);
        Assert.Equal(new Revision(adv.EndRevision.Value - 2), gapped.EarliestRetainedRevision);
        Assert.Equal(3, gapped.Commits.Count);

        CommitHistoryPage exact = host.ReadCommitHistory(gapped.EarliestRetainedRevision);
        Assert.False(exact.HasGap);
        Assert.Equal(3, exact.Commits.Count);
        Assert.Equal(75, host.GetSnapshot().Read(sumKey).Unpack<int>());
    }

    /// <summary>
    /// 验证通过 <see cref="BoundedKernelHost"/> 运行遇到故障停机时，<c>AdvanceToAsync</c> 与在途 <c>Execute</c>
    /// 均明确报告 <c>Faulted</c>、保留现场状态、前置校验拦截 <c>target &lt; Now</c>，且经 <see cref="KernelRuntime.TryClearFault"/> 清除后可恢复运行。
    /// </summary>
    [Fact]
    public async Task HostFaultedLifecycle_TargetPreconditionAndTryClearFaultRecovery_ShouldBehaveConsistently()
    {
        var t0 = Minutes(10);
        var t15 = Minutes(15);
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("f21.fault"),
            InitialInstant = t0
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("sys"), new SymbolName("ctrl"));
        StateHandle shouldFailKey = builder.RegisterState(owner, new SymbolName("should_fail"), Pack(true), new(Valid<bool>));
        StateHandle doneCountKey = builder.RegisterState(owner, new SymbolName("done_count"), Pack(0), new(Valid<int>));

        TransactionHandle mayFailTx = builder.RegisterTransaction(
            owner,
            new NamespaceId("sys"),
            new SymbolName("run"),
            FunctionOf<int, int>((ctx, x) =>
            {
                if (ctx.Read(shouldFailKey).Unpack<bool>())
                {
                    ctx.Reject("MUST_SUCCEED_FAIL", "fail while armed");
                }

                int next = ctx.Read(doneCountKey).Unpack<int>() + x;
                ctx.Write(doneCountKey, Pack(next));
                return next;
            }),
            TransactionPermissions.All,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        TransactionHandle disarmTx = builder.RegisterTransaction(
            owner,
            new NamespaceId("sys"),
            new SymbolName("disarm"),
            ActionOf<bool>((ctx, value) => ctx.Write(shouldFailKey, Pack(value))),
            TransactionPermissions.ExternalExecutable,
            new(RejectionPolicy.MustSucceed, Valid<bool>, Valid<int>));

        using KernelRuntime runtime = builder.Build();
        RuntimeClient client = runtime.CreateClient(owner);
        using var host = new BoundedKernelHost(runtime, autoDrive: false);

        // 1. Running 状态下 target < Now 抛出 ArgumentOutOfRangeException，且不更改状态或根。
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => host.AdvanceToAsync(t0 - TimeSpan.FromTicks(1)));
        Assert.Equal(RuntimeStatus.Running, host.Status);

        // 2. 安排一个位于 t12 的 MustSucceed 失败工作并启动 AdvanceTo(t15)，推进至 t12 后在执行阶段 Faulted。
        Task<AdmissionReceipt> schedFail = host.SubmitScheduleAsync(client, mayFailTx, Pack(5), Minutes(12));
        Task<AdvanceReceipt> advFaultTask = host.AdvanceToAsync(t15);
        while (host.PumpOnce())
        {
        }

        WorkId faultedWorkId = (await schedFail).WorkId!.Value;
        AdvanceReceipt advFault = await advFaultTask;
        Assert.Equal(ExecutionStopReason.Faulted, advFault.StopReason);
        Assert.Equal(Minutes(12), advFault.EndNow);
        Assert.Equal(RuntimeStatus.Faulted, host.Status);
        Assert.Single(host.GetPendingWorkSnapshot());

        // 3. Faulted 状态下，新的 AdvanceToAsync（哪怕 target < Now）与 Execute 均直接报告 Faulted。
        AdvanceReceipt faultedAdvance = await host.AdvanceToAsync(Minutes(0));
        Assert.Equal(ExecutionStopReason.Faulted, faultedAdvance.StopReason);

        Task<ExecuteReceipt> faultedExecTask = host.SubmitExecuteAsync(client, mayFailTx, Pack(1));
        while (host.PumpOnce())
        {
        }

        Assert.Equal(ExecuteStatus.Faulted, (await faultedExecTask).Status);

        // 4. 在宿主独占租约期间直接调用 runtime.TryClearFault 必须被拒绝；经 host.TryClearFault 清除后，
        //    先以管理员或所有者身份取消故障工作、执行修复并重新调度，再继续 AdvanceTo(t15) 恢复完成。
        Assert.Throws<InvalidOperationException>(() => runtime.TryClearFault(out _));
        Assert.True(host.TryClearFault(out string? diag));
        Assert.Contains("MUST_SUCCEED_FAIL", diag, StringComparison.Ordinal);
        Assert.Equal(RuntimeStatus.Running, host.Status);

        Task<CancelReceipt> cancelFaultedTask = host.SubmitCancelAsAdminAsync(faultedWorkId);
        Task<ExecuteReceipt> disarmTask = host.SubmitExecuteAsync(client, disarmTx, Pack(false));
        Task<AdmissionReceipt> retrySchedTask = host.SubmitScheduleAsync(client, mayFailTx, Pack(5), Minutes(13));
        Task<AdvanceReceipt> recoveredTask = host.AdvanceToAsync(t15);
        while (host.PumpOnce())
        {
        }

        Assert.Equal(CancelStatus.Cancelled, (await cancelFaultedTask).Status);
        Assert.Equal(ExecuteStatus.Committed, (await disarmTask).Status);
        Assert.Equal(AdmissionStatus.Accepted, (await retrySchedTask).Status);
        AdvanceReceipt recovered = await recoveredTask;
        Assert.Equal(ExecutionStopReason.Completed, recovered.StopReason);
        Assert.Equal(t15, recovered.EndNow);
        Assert.Equal(5, host.GetSnapshot().Read(doneCountKey).Unpack<int>());
        Assert.Empty(host.GetPendingWorkSnapshot());
    }
}
