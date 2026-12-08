// ============================================================================
// 模块分层：Test - R3.1 独立宿主、安全点接纳、双预算与重入投毒测试（Avls.Kernel.Tests.Runtime.Execution）
// 文件职责：完整覆盖 R31-F01（内核/宿主物理拆分与排他 KernelDriverLease）、R31-F02（确定性安全点
//           优先接纳与双向公平）、R31-F03（AdvanceToAsync 步数与提交记录双预算与回执连续性）及
//           R31-F04（同线程回调重入必投毒回滚 vs 无关线程竞争不毒化合法驱动者）。
// ============================================================================

using System.Globalization;
using System.Reflection;
using Avls.Hosting;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using Avls.Kernel.Runtime.Scheduling;

namespace Avls.Kernel.Tests.Runtime.Execution;

/// <summary>
/// 针对 R3.1 宿主拆分、独占驱动租约、安全点优先接纳、异步双预算与重入/竞争隔离的验收测试套件（R31-F01 至 R31-F04）。
/// </summary>
/// <remarks>
/// 全部并发与交错时序均使用 <see cref="TaskCompletionSource"/>、<see cref="ManualResetEventSlim"/> 与
/// <see cref="Barrier"/> 确定性同步，不使用任何时间休眠或延时等待。
/// </remarks>
public sealed class HostAndReentrancyR31Tests
{
    private static LogicalInstant Minutes(int m) => new(TimeSpan.FromMinutes(m).Ticks);

    private static readonly IStructuredCodec<int> IntStructuredCodec = new DelegateStructuredCodec<int>(
        elem => elem.TryGetInt32(out int v) ? (true, v, string.Empty) : (false, 0, "Expected int"),
        v => StructuredPayload.FromJson(v.ToString(CultureInfo.InvariantCulture)));

    /// <summary>
    /// R31-F01：验证 <c>Avls.Kernel</c> 与 <c>Avls.Hosting</c> 程序集物理拆分边界、排他
    /// <see cref="KernelDriverLease"/> 租约生命周期（租约活跃期间阻断直接驱动与重复租约，释放后恢复直接驱动），
    /// 以及 <see cref="RuntimeClient"/> 无法触及管理员 API、全量快照或驱动租约。
    /// </summary>
    [Fact]
    public void R31_F01_KernelHostingSplitExclusiveLeaseAndClientBoundary_ShouldBeEnforced()
    {
        // 1. 验证程序集物理拆分与单向依赖方向。
        Assembly kernelAsm = typeof(KernelRuntime).Assembly;
        Assembly hostingAsm = typeof(BoundedKernelHost).Assembly;
        Assert.Equal("Avls.Kernel", kernelAsm.GetName().Name);
        Assert.Equal("Avls.Hosting", hostingAsm.GetName().Name);
        Assert.DoesNotContain(kernelAsm.GetReferencedAssemblies(), a => a.Name == "Avls.Hosting");
        Assert.Contains(hostingAsm.GetReferencedAssemblies(), a => a.Name == "Avls.Kernel");

        var t0 = Minutes(0);
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("r31.f01"),
            InitialInstant = t0
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("sys"), new SymbolName("driver"));
        ExternalPrincipalId ext = builder.RegisterExternalPrincipal(new NamespaceId("ext"), new SymbolName("client"));
        StateKey<int> valKey = builder.RegisterState(owner, new SymbolName("val"), 0);
        TransactionHandle<int, int> setTx = builder.RegisterTransaction<int, int>(
            owner,
            new NamespaceId("sys"),
            new SymbolName("set"),
            (ctx, v) =>
            {
                ctx.Write(valKey, v);
                return v;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable);

        using KernelRuntime runtime = builder.Build();
        RuntimeClient ownerClient = runtime.CreateClient(owner);
        RuntimeClient extClient = runtime.CreateClient(ext);

        // 2. 验证 RuntimeClient 公开契约绝不暴露 KernelRuntime、KernelDriverLease、全量快照或管理方法。
        MemberInfo[] clientPublicMembers = typeof(RuntimeClient).GetMembers(BindingFlags.Public | BindingFlags.Instance);
        string[] forbiddenClientMembers =
        [
            "Runtime",
            "AcquireDriverLease",
            "GetSnapshot",
            "GetPendingWorkSnapshot",
            "ReadCommitHistory",
            "CancelAsAdmin",
            "TryClearFault",
            "GrantExtraSameInstantWork",
            "Step",
            "AdvanceTo",
            "Close"
        ];
        foreach (string forbidden in forbiddenClientMembers)
        {
            Assert.DoesNotContain(clientPublicMembers, m => m.Name == forbidden);
        }

        Assert.Equal(CallerPrincipalKind.External, extClient.Principal.Kind);

        // 3. 获取独占驱动租约后，直接驱动 KernelRuntime 全部被拒绝，且重复获取租约被拒绝。
        Assert.False(runtime.HasActiveDriverLease);
        using (KernelDriverLease lease = runtime.AcquireDriverLease())
        {
            Assert.True(runtime.HasActiveDriverLease);
            Assert.False(lease.IsDisposed);

            Assert.Throws<InvalidOperationException>(() => runtime.AcquireDriverLease());
            Assert.Throws<InvalidOperationException>(() => runtime.Step(Minutes(1)));
            Assert.Throws<InvalidOperationException>(() => runtime.AdvanceTo(Minutes(1)));
            Assert.Throws<InvalidOperationException>(() => runtime.Execute(ownerClient, setTx, 1));
            Assert.Throws<InvalidOperationException>(() => runtime.Schedule(ownerClient, setTx, 1, Minutes(1)));
            Assert.Throws<InvalidOperationException>(() => runtime.Cancel(ownerClient, default));
            Assert.Throws<InvalidOperationException>(() => runtime.CancelAsAdmin(default));
            Assert.Throws<InvalidOperationException>(() => runtime.TryClearFault(out _));
            Assert.Throws<InvalidOperationException>(() => runtime.GrantExtraSameInstantWork(1));
            Assert.Throws<InvalidOperationException>(() => runtime.Close());

            // 经由窄租约自身可正常预备、接纳并单步驱动。
            Assert.True(lease.TryPrepareExecute(ownerClient, setTx, 42, out PreparedWorkRequest? prepared, out _));
            AdmissionReceipt adm = lease.AdmitPrepared(prepared!);
            Assert.Equal(AdmissionStatus.Accepted, adm.Status);
            DriverStepResult stepRes = lease.Step(t0);
            Assert.Equal(ExecutionStopReason.StepExecuted, stepRes.Receipt.StopReason);
            Assert.Equal(42, stepRes.IsolatedResult);
            Assert.Equal(42, lease.GetSnapshot().Read(valKey));
        }

        // 4. 释放租约后恢复直接驱动权限，且已释放租约拒绝后续操作。
        Assert.False(runtime.HasActiveDriverLease);
        ExecuteReceipt<int> directReceipt = runtime.Execute(ownerClient, setTx, 99);
        Assert.Equal(ExecuteStatus.Committed, directReceipt.Status);
        Assert.Equal(99, runtime.GetSnapshot().Read(valKey));

        KernelDriverLease lease2 = runtime.AcquireDriverLease();
        lease2.Dispose();
        Assert.True(lease2.IsDisposed);
        Assert.Throws<ObjectDisposedException>(() => lease2.Step(t0));
        Assert.Throws<ObjectDisposedException>(() => lease2.CancelAsAdmin(default));
    }

    /// <summary>
    /// R31-F02：在单切片步数上限高达 32 的 <see cref="BoundedKernelHost"/> 上，使用
    /// <see cref="TaskCompletionSource"/> 与 <see cref="ManualResetEventSlim"/> 在 Step 1 期间阻塞驱动线程、
    /// 并发提交外部 <c>Execute</c> 后放行 Step 1，验证该外部请求在紧邻的下一个安全点（精确 <c>Now = t1</c>）
    /// 立即被接纳并结算（绝不延迟到 32 步之后），同时保留同刻既有调度的 FIFO 顺序及双向公平性。
    /// </summary>
    [Fact]
    public async Task R31_F02_SafepointImmediateIngressAdmissionAndBidirectionalFairness_ShouldAdmitRightAfterStep1()
    {
        var t0 = Minutes(0);
        var t1 = Minutes(1);
        var t10 = Minutes(10);

        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("r31.f02"),
            InitialInstant = t0
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("sim"), new SymbolName("clock"));
        StateKey<int> seqCounterKey = builder.RegisterState(owner, new SymbolName("seq"), 0);

        var step1Entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowStep1Exit = new ManualResetEventSlim(false);
        var executionOrderAtT1 = new List<string>();
        var firstBoundaryObserved = false;

        TransactionHandle<string, LogicalInstant> recordTx = builder.RegisterTransaction<string, LogicalInstant>(
            owner,
            new NamespaceId("sim"),
            new SymbolName("record"),
            (ctx, label) =>
            {
                ctx.Write(seqCounterKey, ctx.Read(seqCounterKey) + 1);
                if (ctx.Now == t1)
                {
                    executionOrderAtT1.Add(label);
                }

                return ctx.Now;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable);

        builder.RegisterEvolution(owner, (ctx, interval) =>
        {
            // Step 1 正是推进 [t0, t1) 的正时间边界；在进入该边界时确定性暂停，等待外部 Execute 入队。
            if (!firstBoundaryObserved && interval.End == t1)
            {
                firstBoundaryObserved = true;
                step1Entered.TrySetResult();
                allowStep1Exit.Wait();
            }
        });

        using KernelRuntime runtime = builder.Build();
        RuntimeClient client = runtime.CreateClient(owner);
        using var host = new BoundedKernelHost(
            runtime,
            new BoundedKernelHostOptions
            {
                MaxAdvanceStepsPerHostSlice = 32,
                MaxIngressAdmissionsPerBatch = 32
            },
            autoDrive: true);

        // 1. 预先在 t1..t10 安排 10 个边界工作（t1 有既有工作 sched_t1，用于同时检验 FIFO 不被抢占）。
        var initScheds = new List<Task<AdmissionReceipt>>();
        for (int m = 1; m <= 10; m++)
        {
            initScheds.Add(host.SubmitScheduleAsync(client, recordTx, $"sched_t{m}", Minutes(m)));
        }

        AdmissionReceipt[] initReceipts = await Task.WhenAll(initScheds).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.All(initReceipts, r => Assert.Equal(AdmissionStatus.Accepted, r.Status));

        // 2. 启动长程 AdvanceToAsync(t10)，待 Step 1 ([t0, t1)) 进入并暂停后提交外部 Execute。
        Task<AdvanceReceipt> advanceTask = host.AdvanceToAsync(t10);
        await step1Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Task<ExecuteReceipt<LogicalInstant>> midExecuteTask = host.SubmitExecuteAsync(client, recordTx, "external_exec_after_step1");
        Assert.Equal(1, host.PendingIngressCount);

        // 3. 放行 Step 1：宿主必须在 Step 1 结束后立刻中断本轮 32 步切片，在精确 Now == t1 接纳并结算外部 Execute！
        allowStep1Exit.Set();

        ExecuteReceipt<LogicalInstant> execReceipt = await midExecuteTask.WaitAsync(TimeSpan.FromSeconds(5));
        AdvanceReceipt advReceipt = await advanceTask.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Equal(ExecuteStatus.Committed, execReceipt.Status);
        Assert.Equal(t1, execReceipt.Now);
        Assert.Equal(t1, execReceipt.Result);

        // 同时验证 FIFO 保持：t1 时刻原有 sched_t1 必须先于刚在 t1 接纳的 external_exec_after_step1 执行，且二者均早于 t2。
        Assert.Equal(["sched_t1", "external_exec_after_step1"], executionOrderAtT1);
        Assert.Equal(ExecutionStopReason.Completed, advReceipt.StopReason);
        Assert.Equal(t10, advReceipt.EndNow);
        Assert.Equal(11, host.GetSnapshot().Read(seqCounterKey));

        // 4. 双向公平验证（手动切片，零 Sleep）：MaxIngressAdmissionsPerBatch=1 且 MaxAdvanceStepsPerHostSlice=32，
        //    同时存在连续待接纳队列与多步推进时，每个切片既给接纳 1 次机会又给推进至少 1 步，且每步后见新输入即让渡。
        var fairBuilder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("r31.f02.fair"),
            InitialInstant = t0
        });
        OwnerId fairOwner = fairBuilder.RegisterOwner(new NamespaceId("sim"), new SymbolName("fair"));
        StateKey<int> fairCountKey = fairBuilder.RegisterState(fairOwner, new SymbolName("count"), 0);
        TransactionHandle<int, int> fairTx = fairBuilder.RegisterTransaction<int, int>(
            fairOwner,
            new NamespaceId("sim"),
            new SymbolName("inc"),
            (ctx, d) =>
            {
                int next = ctx.Read(fairCountKey) + d;
                ctx.Write(fairCountKey, next);
                return next;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable);

        using KernelRuntime fairRt = fairBuilder.Build();
        RuntimeClient fairClient = fairRt.CreateClient(fairOwner);
        using var fairHost = new BoundedKernelHost(
            fairRt,
            new BoundedKernelHostOptions
            {
                MaxIngressAdmissionsPerBatch = 1,
                MaxAdvanceStepsPerHostSlice = 32
            },
            autoDrive: false);

        Task<AdmissionReceipt> q1 = fairHost.SubmitScheduleAsync(fairClient, fairTx, 1, Minutes(1));
        Task<AdmissionReceipt> q2 = fairHost.SubmitScheduleAsync(fairClient, fairTx, 1, Minutes(2));
        Task<AdmissionReceipt> q3 = fairHost.SubmitScheduleAsync(fairClient, fairTx, 1, Minutes(3));
        Task<AdvanceReceipt> fairAdv = fairHost.AdvanceToAsync(Minutes(4));

        // 第 1 切片：仅接纳 q1 (队列剩 2) 并仅推 1 步到达 Minutes(1) 即见队列非空而让渡。
        Assert.True(fairHost.PumpOnce());
        Assert.Equal(2, fairHost.PendingIngressCount);
        Assert.Equal(Minutes(1), fairHost.GetSnapshot().Now);
        Assert.False(fairAdv.IsCompleted);

        while (!fairAdv.IsCompleted && fairHost.PumpOnce())
        {
        }

        Assert.Equal(AdmissionStatus.Accepted, (await q1).Status);
        Assert.Equal(AdmissionStatus.Accepted, (await q2).Status);
        Assert.Equal(AdmissionStatus.Accepted, (await q3).Status);
        Assert.Equal(ExecutionStopReason.Completed, (await fairAdv).StopReason);
        Assert.Equal(3, fairHost.GetSnapshot().Read(fairCountKey));
    }

    /// <summary>
    /// R31-F03：在存在密集正时间边界与持续外部接纳/取消流的长程 <see cref="BoundedKernelHost.AdvanceToAsync(LogicalInstant, int?, int?, CancellationToken)"/> 中，
    /// 验证 <c>maxSteps</c> 与 <c>maxCommits</c> 双预算各自独立触发 <c>BudgetExhausted</c>、
    /// <c>Commits</c> 连续覆盖 <c>(StartRevision, EndRevision]</c>、剩余工作完整保留、
    /// 预算耗尽后的后续接纳不泄漏入已完成的推进回执，以及抵达目标无到期工作时返回 <c>Completed</c>。
    /// </summary>
    [Fact]
    public async Task R31_F03_AdvanceToAsyncDualBudgets_ShouldBoundStepsAndCommitsWithContiguousReceipts()
    {
        var t0 = Minutes(0);
        var t20 = Minutes(20);

        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("r31.f03"),
            InitialInstant = t0
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("sim"), new SymbolName("budget"));
        StateKey<int> doneKey = builder.RegisterState(owner, new SymbolName("done"), 0);
        TransactionHandle<int, int> workTx = builder.RegisterTransaction<int, int>(
            owner,
            new NamespaceId("sim"),
            new SymbolName("work"),
            (ctx, delta) =>
            {
                int next = ctx.Read(doneKey) + delta;
                ctx.Write(doneKey, next);
                return next;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable);

        using KernelRuntime runtime = builder.Build();
        RuntimeClient client = runtime.CreateClient(owner);
        using var host = new BoundedKernelHost(
            runtime,
            new BoundedKernelHostOptions
            {
                MaxIngressAdmissionsPerBatch = 4,
                MaxAdvanceStepsPerHostSlice = 16,
                DefaultMaxStepsPerAdvanceRequest = 100,
                DefaultMaxCommitsPerAdvanceRequest = 100
            },
            autoDrive: false);

        // 安排 20 个密集正边界工作（t1..t20）。
        var workIds = new List<WorkId>();
        for (int m = 1; m <= 20; m++)
        {
            Task<AdmissionReceipt> admTask = host.SubmitScheduleAsync(client, workTx, 1, Minutes(m));
            while (host.PumpOnce())
            {
            }

            AdmissionReceipt adm = await admTask;
            Assert.Equal(AdmissionStatus.Accepted, adm.Status);
            workIds.Add(adm.WorkId!.Value);
        }

        static void AssertContiguousCommits(AdvanceReceipt receipt)
        {
            Assert.Equal(receipt.EndRevision.Value - receipt.StartRevision.Value, receipt.Commits.Count);
            long expected = receipt.StartRevision.Value + 1;
            foreach (CommitRecord c in receipt.Commits)
            {
                Assert.Equal(expected, c.Revision.Value);
                expected++;
            }
        }

        // 1. maxSteps 预算独立触发 BudgetExhausted：限制 maxSteps=5, maxCommits=100。
        Task<AdvanceReceipt> stepBoundedTask = host.AdvanceToAsync(t20, maxSteps: 5, maxCommits: 100);
        while (!stepBoundedTask.IsCompleted && host.PumpOnce())
        {
        }

        AdvanceReceipt stepBounded = await stepBoundedTask;
        Assert.Equal(ExecutionStopReason.BudgetExhausted, stepBounded.StopReason);
        Assert.Equal(5, stepBounded.StepsExecuted);
        Assert.True(stepBounded.EndNow < t20);
        AssertContiguousCommits(stepBounded);
        Assert.NotEmpty(host.GetPendingWorkSnapshot());

        // 2. maxCommits 预算独立触发 BudgetExhausted（含交错外部接纳与取消提交）：限制 maxSteps=100, maxCommits=4。
        Task<AdvanceReceipt> commitBoundedTask = host.AdvanceToAsync(t20, maxSteps: 100, maxCommits: 4);
        Task<CancelReceipt> cancelLastTask = host.SubmitCancelAsync(client, workIds[^1]);
        Task<AdmissionReceipt> extraSchedTask = host.SubmitScheduleAsync(client, workTx, 1, Minutes(19));
        while (!commitBoundedTask.IsCompleted && host.PumpOnce())
        {
        }

        AdvanceReceipt commitBounded = await commitBoundedTask;
        Assert.Equal(ExecutionStopReason.BudgetExhausted, commitBounded.StopReason);
        Assert.Equal(4, commitBounded.Commits.Count);
        Assert.True(commitBounded.StepsExecuted < 100);
        Assert.True(commitBounded.EndNow < t20);
        AssertContiguousCommits(commitBounded);
        Assert.Equal(CancelStatus.Cancelled, (await cancelLastTask).Status);
        Assert.Equal(AdmissionStatus.Accepted, (await extraSchedTask).Status);

        // 3. 预算耗尽后发起的新外部 Execute 仍正常接纳并结算，且绝不渗入已完成回执的 Commits 列表。
        int snapshotCommitCount = commitBounded.Commits.Count;
        Task<ExecuteReceipt<int>> postBudgetExecTask = host.SubmitExecuteAsync(client, workTx, 100);
        while (!postBudgetExecTask.IsCompleted && host.PumpOnce())
        {
        }

        ExecuteReceipt<int> postBudgetExec = await postBudgetExecTask;
        Assert.Equal(ExecuteStatus.Committed, postBudgetExec.Status);
        Assert.Equal(snapshotCommitCount, commitBounded.Commits.Count);
        Assert.True(postBudgetExec.SettlementRevision > commitBounded.EndRevision);

        // 4. 充足预算继续推进至 t20：无剩余到期工作时干净返回 Completed，Commits 全连续。
        Task<AdvanceReceipt> finishTask = host.AdvanceToAsync(t20, maxSteps: 200, maxCommits: 200);
        while (!finishTask.IsCompleted && host.PumpOnce())
        {
        }

        AdvanceReceipt finished = await finishTask;
        Assert.Equal(ExecutionStopReason.Completed, finished.StopReason);
        Assert.Equal(t20, finished.EndNow);
        AssertContiguousCommits(finished);
        Assert.Empty(host.GetPendingWorkSnapshot());
        // 原始 20 项取消 1 项 + 追加 1 项 = 20 项 (+20)，加上一次 Execute(+100) = 120。
        Assert.Equal(120, host.GetSnapshot().Read(doneKey));
    }

    /// <summary>
    /// R31-F04：验证事务回调内写入状态与安排工作后发起重入调用（即使捕获异常）必须整根回滚并进入 <c>Faulted</c>；
    /// 同时验证无关线程的并发驱动竞争抛出异常但绝不毒化合法驱动线程上正在提交的事务。
    /// </summary>
    [Fact]
    public async Task R31_F04_TransactionReentrancyPoisonsAndRollsBackWhileUnrelatedThreadContentionDoesNot()
    {
        var t0 = Minutes(0);
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("r31.f04.tx"),
            InitialInstant = t0
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("tx"), new SymbolName("worker"));
        StateKey<int> valKey = builder.RegisterState(owner, new SymbolName("val"), 10);

        KernelRuntime? capturedRuntime = null;
        RuntimeClient? capturedClient = null;
        WorkId? stagedScheduleFromReentrant = null;

        TransactionHandle<int, Unit> childWork = builder.RegisterTransaction<int>(
            owner,
            new NamespaceId("tx"),
            new SymbolName("child"),
            (ctx, v) => ctx.Write(valKey, v),
            TransactionPermissions.Schedulable);

        TransactionHandle<int, Unit> reentrantTx = builder.RegisterTransaction<int>(
            owner,
            new NamespaceId("tx"),
            new SymbolName("reentrant"),
            (ctx, mode) =>
            {
                // 先修改状态并安排未来工作，再分别尝试重入 Step / Execute / Schedule / Cancel 并吞掉异常。
                ctx.Write(valKey, 999);
                stagedScheduleFromReentrant = ctx.Schedule(childWork, 888, ctx.Now + TimeSpan.FromMinutes(5));

                Assert.Throws<InvalidOperationException>(() =>
                {
                    switch (mode)
                    {
                        case 0:
                            capturedRuntime!.Step(t0);
                            break;
                        case 1:
                            capturedRuntime!.Execute(capturedClient!, childWork, 1);
                            break;
                        case 2:
                            capturedRuntime!.Schedule(capturedClient!, childWork, 1, t0);
                            break;
                        default:
                            capturedRuntime!.Cancel(capturedClient!, stagedScheduleFromReentrant.Value);
                            break;
                    }
                });
            },
            TransactionPermissions.ExternalExecutable);

        var enteredBlockingTx = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowBlockingTxExit = new ManualResetEventSlim(false);
        TransactionHandle<int, int> legitimateBlockingTx = builder.RegisterTransaction<int, int>(
            owner,
            new NamespaceId("tx"),
            new SymbolName("legit_block"),
            (ctx, v) =>
            {
                ctx.Write(valKey, v);
                _ = ctx.Schedule(childWork, v + 1, ctx.Now + TimeSpan.FromMinutes(2));
                enteredBlockingTx.TrySetResult();
                allowBlockingTxExit.Wait();
                return v;
            },
            TransactionPermissions.ExternalExecutable);

        using KernelRuntime runtime = builder.Build();
        RuntimeClient client = runtime.CreateClient(owner);
        capturedRuntime = runtime;
        capturedClient = client;

        // 1. 依次验证 Step / Execute / Schedule / Cancel 四种重入被 catch 后，整根均 Faulted 且全部写入/安排回滚。
        for (int mode = 0; mode < 4; mode++)
        {
            stagedScheduleFromReentrant = null;
            ExecuteReceipt<Unit> receipt = runtime.Execute(client, reentrantTx, mode);
            Assert.Equal(ExecuteStatus.Faulted, receipt.Status);
            Assert.Equal(RuntimeStatus.Faulted, runtime.Status);
            Assert.Equal(10, runtime.GetSnapshot().Read(valKey));
            Assert.NotNull(stagedScheduleFromReentrant);
            Assert.DoesNotContain(runtime.GetPendingWorkSnapshot(), d => d.Id == stagedScheduleFromReentrant!.Value);

            Assert.True(runtime.TryClearFault(out _));
            Assert.Equal(CancelStatus.Cancelled, runtime.Cancel(client, receipt.WorkId!.Value).Status);
            Assert.Empty(runtime.GetPendingWorkSnapshot());
        }

        // 2. 无关线程并发调用 Step / Execute / Schedule / Cancel 必须抛出 InvalidOperationException，
        //    但绝不得毒化合法驱动线程正在执行的事务。
        Task<ExecuteReceipt<int>> driverTask = Task.Run(() => runtime.Execute(client, legitimateBlockingTx, 77));
        await enteredBlockingTx.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Throws<InvalidOperationException>(() => runtime.Step(t0));
        Assert.Throws<InvalidOperationException>(() => runtime.Execute(client, legitimateBlockingTx, 1));
        Assert.Throws<InvalidOperationException>(() => runtime.Schedule(client, childWork, 1, Minutes(1)));
        Assert.Throws<InvalidOperationException>(() => runtime.CancelAsAdmin(default));

        allowBlockingTxExit.Set();
        ExecuteReceipt<int> legitReceipt = await driverTask.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(ExecuteStatus.Committed, legitReceipt.Status);
        Assert.Equal(77, legitReceipt.Result);
        Assert.Equal(RuntimeStatus.Running, runtime.Status);
        Assert.Equal(77, runtime.GetSnapshot().Read(valKey));
        Assert.Single(runtime.GetPendingWorkSnapshot());
    }

    /// <summary>
    /// R31-F04（只读回调防吞重入）：验证预测器（Predictor）、最终约束（FinalConstraint）、
    /// 外部与事务内查询（Query）以及动态可用性谓词（AvailabilityPredicate）回调中触发重入驱动并捕获异常时，
    /// 均不可被吞掉而必须触发故障或投毒回滚。
    /// </summary>
    [Fact]
    public void R31_F04_ReadOnlyCallbacksReentrancy_ShouldNeverBeSwallowed()
    {
        var t0 = Minutes(0);
        var t5 = Minutes(5);

        // 1. Predictor 重入并 catch -> Step/AdvanceTo 必须 Faulted 且 Now 不变。
        {
            var b = new KernelRuntimeBuilder(new KernelRuntimeOptions { InitialInstant = t0 });
            OwnerId owner = b.RegisterOwner(new NamespaceId("ro"), new SymbolName("pred"));
            KernelRuntime? rtRef = null;
            b.RegisterPrediction(owner, (_, _, _) =>
            {
                Assert.Throws<InvalidOperationException>(() => rtRef!.Step(t5));
                return [];
            });

            using KernelRuntime rt = b.Build();
            rtRef = rt;
            StepReceipt step = rt.Step(t5);
            Assert.Equal(ExecutionStopReason.Faulted, step.StopReason);
            Assert.Equal(RuntimeStatus.Faulted, rt.Status);
            Assert.Equal(t0, rt.Now);
        }

        // 2. FinalConstraint 重入并 catch -> 整根事务必须 Faulted 并回滚状态写入。
        {
            var b = new KernelRuntimeBuilder(new KernelRuntimeOptions { InitialInstant = t0 });
            OwnerId owner = b.RegisterOwner(new NamespaceId("ro"), new SymbolName("cons"));
            StateKey<int> valKey = b.RegisterState(owner, new SymbolName("val"), 1);
            TransactionHandle<int, Unit> writeTx = b.RegisterTransaction<int>(
                owner,
                new NamespaceId("ro"),
                new SymbolName("write"),
                (ctx, v) => ctx.Write(valKey, v),
                TransactionPermissions.ExternalExecutable);

            KernelRuntime? rtRef = null;
            b.RegisterConstraint("reentrant-constraint", view =>
            {
                if (view.Current.Read(valKey) != 1)
                {
                    Assert.Throws<InvalidOperationException>(() => rtRef!.Step(t0));
                }
            });

            using KernelRuntime rt = b.Build();
            rtRef = rt;
            RuntimeClient client = rt.CreateClient(owner);
            ExecuteReceipt<Unit> receipt = rt.Execute(client, writeTx, 55);
            Assert.Equal(ExecuteStatus.Faulted, receipt.Status);
            Assert.Equal(RuntimeStatus.Faulted, rt.Status);
            Assert.Equal(1, rt.GetSnapshot().Read(valKey));
        }

        // 3. Query 回调重入并 catch：外部查询返回 QueryStatus.Faulted；事务内查询抛异常并投毒整根回滚。
        {
            var b = new KernelRuntimeBuilder(new KernelRuntimeOptions { InitialInstant = t0 });
            OwnerId owner = b.RegisterOwner(new NamespaceId("ro"), new SymbolName("qry"));
            StateKey<int> valKey = b.RegisterState(owner, new SymbolName("val"), 5);
            KernelRuntime? rtRef = null;

            QueryHandle<Unit, int> reentrantQuery = b.RegisterQuery<Unit, int>(
                owner,
                new NamespaceId("ro"),
                new SymbolName("bad_query"),
                (qctx, _) =>
                {
                    Assert.Throws<InvalidOperationException>(() => rtRef!.Step(t0));
                    return qctx.Read(valKey);
                });

            TransactionHandle<int, int> txCallingQuery = b.RegisterTransaction<int, int>(
                owner,
                new NamespaceId("ro"),
                new SymbolName("call_query"),
                (ctx, nextVal) =>
                {
                    ctx.Write(valKey, nextVal);
                    Assert.Throws<InvalidOperationException>(() => ctx.Query(reentrantQuery, Unit.Value));
                    return nextVal;
                },
                TransactionPermissions.ExternalExecutable);

            using KernelRuntime rt = b.Build();
            rtRef = rt;
            RuntimeClient client = rt.CreateClient(owner);

            QueryReceipt<int> externalQueryReceipt = client.Query(reentrantQuery, Unit.Value);
            Assert.Equal(QueryStatus.Faulted, externalQueryReceipt.Status);
            Assert.Equal(RuntimeStatus.Running, rt.Status);

            ExecuteReceipt<int> txReceipt = rt.Execute(client, txCallingQuery, 99);
            Assert.Equal(ExecuteStatus.Faulted, txReceipt.Status);
            Assert.Equal(RuntimeStatus.Faulted, rt.Status);
            Assert.Equal(5, rt.GetSnapshot().Read(valKey));
        }

        // 4. AvailabilityPredicate 重入并 catch：Discover 抛出 InvalidOperationException；
        //    事务内 TryInvokeExport 投毒整根回滚；外部 ScheduleExport 故障停机。
        {
            var b = new KernelRuntimeBuilder(new KernelRuntimeOptions { InitialInstant = t0 });
            OwnerId ownerA = b.RegisterOwner(new NamespaceId("ro"), new SymbolName("avail_a"));
            OwnerId ownerB = b.RegisterOwner(new NamespaceId("ro"), new SymbolName("avail_b"));
            StateKey<int> valBKey = b.RegisterState(ownerB, new SymbolName("val_b"), 7);
            KernelRuntime? rtRef = null;

            var (_, exportId) = b.RegisterTool<int, int>(
                ownerA,
                new NamespaceId("ro"),
                new SymbolName("tool"),
                (_, x) => x,
                TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable | TransactionPermissions.Schedulable,
                new ExportRegistrationOptions
                {
                    PublicName = "ro.reentrant_avail",
                    Description = "Tool with reentrant availability predicate",
                    InputSchema = StructuredSchema.Integer(),
                    Visibility = ExportVisibility.RuntimeOwners,
                    Availability = (_, _) =>
                    {
                        Assert.Throws<InvalidOperationException>(() => rtRef!.Step(t0));
                        return true;
                    }
                },
                IntStructuredCodec,
                IntStructuredCodec);

            TransactionHandle<int, Unit> callerTx = b.RegisterTransaction<int>(
                ownerB,
                new NamespaceId("ro"),
                new SymbolName("invoke_bad_avail"),
                (ctx, x) =>
                {
                    ctx.Write(valBKey, 888);
                    Assert.Throws<InvalidOperationException>(() =>
                        ctx.TryInvokeExport(exportId, StructuredPayload.FromJson(x.ToString(CultureInfo.InvariantCulture))));
                },
                TransactionPermissions.ExternalExecutable);

            using KernelRuntime rt = b.Build();
            rtRef = rt;
            RuntimeClient clientB = rt.CreateClient(ownerB);

            Assert.Throws<InvalidOperationException>(() => clientB.Discover());

            ExecuteReceipt<Unit> txRes = rt.Execute(clientB, callerTx, 1);
            Assert.Equal(ExecuteStatus.Faulted, txRes.Status);
            Assert.Equal(RuntimeStatus.Faulted, rt.Status);
            Assert.Equal(7, rt.GetSnapshot().Read(valBKey));

            Assert.True(rt.TryClearFault(out _));
            Assert.Equal(CancelStatus.Cancelled, rt.Cancel(clientB, txRes.WorkId!.Value).Status);

            AdmissionReceipt schedRes = rt.ScheduleExport(clientB, exportId, StructuredPayload.FromJson("1"), t5);
            Assert.Equal(AdmissionStatus.Faulted, schedRes.Status);
            Assert.Equal(RuntimeStatus.Faulted, rt.Status);
        }
    }
}
