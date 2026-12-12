// ============================================================================
// 模块分层：Test - K1 Runtime.Execution 有界宿主并发与公平性测试（Avls.Kernel.Tests.Runtime.Execution）
// 文件职责：覆盖 BoundedKernelHost 的 F10 忙时宿主执行隔离、F19 双向公平切片与关闭/取消竞态、
//           队列满/待处理满不头阻塞取消，以及 F20 驱动阻塞下 10,000+ 次提交取消物理内存有界回归。
// ============================================================================

using Avls.Hosting;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Foundation.Primitives;
using static Avls.Kernel.Tests.Runtime.Execution.TestPayload;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;

namespace Avls.Kernel.Tests.Runtime.Execution;

/// <summary>
/// 针对 <see cref="BoundedKernelHost"/> 的并发接纳、双向公平调度、物理槽位回收与优雅关闭测试套件（F10, F19, F20）。
/// </summary>
/// <remarks>
/// 所有并发时序全部通过 <see cref="ManualResetEventSlim"/>、<see cref="TaskCompletionSource{TResult}"/> 与
/// 确定性 <see cref="BoundedKernelHost.PumpOnce"/> 构造，不使用任何线程休眠或延时等待。
/// </remarks>
public sealed class HostFairnessAndConcurrencyTests
{
    /// <summary>A06 手动宿主占住唯一槽，执行、排期及取消都必须在接纳前报告队列满。</summary>
    [Fact]
    public async Task R41_IngressLimitNeverIssuesWorkOrReportsKernelFault()
    {
        var builder = new KernelRuntimeBuilder();
        var owner = builder.RegisterOwner(new("queue"), new("owner"));
        var command = builder.RegisterTransaction(owner, new("queue"), new("run"),
            FunctionOf<int, int>((_, number) => number),
            TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));
        using var runtime = builder.Build();
        using var host = new BoundedKernelHost(runtime, new() { MaxIngressQueueCapacity = 1 }, autoDrive: false);
        var client = runtime.CreateClient(owner);
        var first = host.SubmitScheduleAsync(client, command, Pack(1), Minutes(1));
        var submit = await host.SubmitExecuteAsync(client, command, Pack(2));
        var schedule = await host.SubmitScheduleAsync(client, command, Pack(3), Minutes(1));
        var cancel = await host.SubmitCancelAsync(client, default);
        Assert.Equal(BudgetLimit.Ingress, submit.Limit);
        Assert.Equal(BudgetLimit.Ingress, schedule.Limit);
        Assert.Equal(BudgetLimit.Ingress, cancel.Limit);
        Assert.Equal(CancelStatus.BudgetExhausted, cancel.Status);
        Assert.Null(submit.WorkId);
        Assert.Null(schedule.WorkId);
        Assert.True(host.PumpOnce());
        Assert.Equal(1, (await first).WorkId?.IssuanceSerial);
        Assert.Equal(RuntimeStatus.Running, host.Status);
    }

    /// <summary>C03 以处理器入口为屏障，分别让取消排在执行之前和执行期间，结算只能有一个。</summary>
    /// <param name="before">是否让取消先进入同一安全点。</param>
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task R41_CancellationAndExecutionHaveOneTerminalCommit(bool before)
    {
        using var release = new ManualResetEventSlim(before);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var builder = new KernelRuntimeBuilder();
        var owner = builder.RegisterOwner(new("race"), new("actor"));
        var command = builder.RegisterTransaction(owner, new("race"), new("work"),
            FunctionOf<int, int>((_, number) =>
            {
                entered.TrySetResult();
                if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException("取消屏障未释放。");
                return number;
            }), TransactionPermissions.Schedulable, new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));
        using var runtime = builder.Build();
        using var host = new BoundedKernelHost(runtime, autoDrive: false);
        var client = runtime.CreateClient(owner);
        var submission = host.SubmitScheduleAsync(client, command, Pack(1), Minutes(1));
        host.PumpOnce();
        var id = (await submission).WorkId!.Value;

        // 1. 先入队的取消可在步进前删除工作。已进入处理器后发出的请求只能在下个安全点被处理。
        var advancing = host.AdvanceToAsync(Minutes(1));
        Task<bool>? running = null;
        if (!before)
        {
            running = Task.Run(() => host.PumpOnce());
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        var cancel = host.SubmitCancelAsync(client, id);
        release.Set();
        if (running is not null) await running;
        host.PumpOnce();
        Assert.Equal(before ? CancelStatus.Cancelled : CancelStatus.NotFound,
            (await cancel.WaitAsync(TimeSpan.FromSeconds(5))).Status);
        Assert.Equal(ExecutionStopReason.Completed, (await advancing.WaitAsync(TimeSpan.FromSeconds(5))).StopReason);

        // 2. 不凭队列消失判断赢家，直接验证发布历史中该工作只有唯一的非接纳提交。
        var record = Assert.Single(host.ReadCommitHistory(new Revision(1)).Commits,
            item => item.WorkId == id && item.Source != CommitSource.Admission);
        Assert.Equal(before ? CommitSource.Cancel : CommitSource.ScheduledWork, record.Source);
        Assert.Empty(host.GetPendingWorkSnapshot());
    }

    private sealed class LargePayload
    {
        public int Id { get; set; }
        public string Blob { get; set; } = string.Empty;
    }

    private static LogicalInstant Minutes(int m) => new(TimeSpan.FromMinutes(m).Ticks);

    /// <summary>
    /// F10（经由宿主）：验证并发运行期间通过 <see cref="BoundedKernelHost.SubmitExecuteAsync"/>
    /// 提交的请求不抢占既有同刻工作、区分接纳版本与结算版本，且返回深度隔离的值。
    /// </summary>
    [Fact]
    public async Task F10_BusyHostExecute_ShouldRespectFifoAndIsolateResult()
    {
        var t0 = Minutes(0);
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("f10.host"),
            InitialInstant = t0
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("sys"), new SymbolName("log"));
        StateHandle logKey = builder.RegisterState(owner, new SymbolName("log"), Pack(new List<string>()), new(Valid<List<string>>));
        TransactionHandle appendTx = builder.RegisterTransaction(
            owner,
            new NamespaceId("sys"),
            new SymbolName("append"),
            FunctionOf<string, List<string>>((ctx, item) =>
            {
                List<string> list = ctx.Read(logKey).Unpack<List<string>>();
                list.Add(item);
                ctx.Write(logKey, Pack(list));
                return [.. list];
            }),
            TransactionPermissions.All,
            new(RejectionPolicy.MustSucceed, Valid<string>, Valid<List<string>>));

        using KernelRuntime runtime = builder.Build();
        RuntimeClient client = runtime.CreateClient(owner);
        using var host = new BoundedKernelHost(runtime, autoDrive: false);

        Task<AdmissionReceipt> s1 = host.SubmitScheduleAsync(client, appendTx, Pack("first"), t0);
        Task<AdmissionReceipt> s2 = host.SubmitScheduleAsync(client, appendTx, Pack("second"), t0);
        Task<ExecuteReceipt> exec = host.SubmitExecuteAsync(client, appendTx, Pack("host_exec"));

        while (host.PumpOnce())
        {
        }

        Assert.Equal(AdmissionStatus.Accepted, (await s1).Status);
        Assert.Equal(AdmissionStatus.Accepted, (await s2).Status);

        ExecuteReceipt execReceipt = await exec;
        Assert.Equal(ExecuteStatus.Committed, execReceipt.Status);
        Assert.Equal(t0, execReceipt.Now);
        Assert.True(execReceipt.SettlementRevision > execReceipt.AdmissionRevision);
        Assert.True(execReceipt.HasResult);
        Assert.Equal(["first", "second", "host_exec"], execReceipt.Result.Unpack<List<string>>());

        execReceipt.Result.Unpack<List<string>>().Add("caller_mutated");
        Assert.Equal(["first", "second", "host_exec"], host.GetSnapshot().Read(logKey).Unpack<List<string>>());
    }

    /// <summary>
    /// F19（双向公平与不头阻塞）：验证持续外部输入流与多步 <see cref="BoundedKernelHost.AdvanceToAsync(LogicalInstant, int?, int?, CancellationToken)"/>
    /// 在有限切片配额下交替推进且互不饿死，同时验证 <c>MaxPendingWork</c> 满载拒绝不会头阻塞后续 <c>Cancel</c>。
    /// </summary>
    [Fact]
    public async Task F19_BidirectionalFairnessAndNoHeadOfLineBlocking_ShouldProgressBothStreams()
    {
        var t0 = Minutes(0);
        var t20 = Minutes(20);
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("f19.fairness"),
            InitialInstant = t0,
            MaxPendingWork = 64
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("sim"), new SymbolName("fair"));
        StateHandle countKey = builder.RegisterState(owner, new SymbolName("count"), Pack(0), new(Valid<int>));
        TransactionHandle incTx = builder.RegisterTransaction(
            owner,
            new NamespaceId("sim"),
            new SymbolName("inc"),
            FunctionOf<int, int>((ctx, delta) =>
            {
                int next = ctx.Read(countKey).Unpack<int>() + delta;
                ctx.Write(countKey, Pack(next));
                return next;
            }),
            TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        builder.RegisterEvolution(owner, (ctx, interval) =>
        {
            // 每分钟仅 1 个增量，便于追踪步数切分。
            ctx.Write(countKey, Pack(ctx.ReadBefore(countKey).Unpack<int>() + (int)interval.Duration.TotalMinutes));
        });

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

        // 1. 先排入 6 个调度（时刻 1..6）并启动 AdvanceTo(t20)；因每切片限 2 接纳与 2 步进，
        //    第一轮切片仅接纳 2 项并推进前 2 步（在 R31-F02 下每步后发现队列非空即让渡，故至少切多轮切片），其余请求留在排队队列与后续输入交替进入。
        var scheduledTasks = new List<Task<AdmissionReceipt>>();
        for (int i = 1; i <= 6; i++)
        {
            scheduledTasks.Add(host.SubmitScheduleAsync(client, incTx, Pack(10), Minutes(i)));
        }

        Task<AdvanceReceipt> advanceTask = host.AdvanceToAsync(t20);

        Assert.True(host.PumpOnce());
        Assert.False(advanceTask.IsCompleted);
        Assert.Equal(4, host.PendingIngressCount);

        // 在推进中途继续并发注入 SubmitExecuteAsync，验证不会饿死且能穿插接纳结算。
        Task<ExecuteReceipt> midExecute = host.SubmitExecuteAsync(client, incTx, Pack(100));

        int slices = 1;
        while (!advanceTask.IsCompleted)
        {
            if (!host.PumpOnce())
            {
                break;
            }

            slices++;
        }

        Assert.True(slices >= 3);
        AdvanceReceipt advReceipt = await advanceTask;
        Assert.Equal(ExecutionStopReason.Completed, advReceipt.StopReason);
        Assert.Equal(t20, advReceipt.EndNow);
        Assert.Equal(ExecuteStatus.Committed, (await midExecute).Status);
        foreach (Task<AdmissionReceipt> st in scheduledTasks)
        {
            Assert.Equal(AdmissionStatus.Accepted, (await st).Status);
        }

        // 20 分钟演化 (+20) + 6 次调度 (+60) + 1 次 Execute (+100) = 180。
        Assert.Equal(180, host.GetSnapshot().Read(countKey).Unpack<int>());

        // 2. 验证 MaxPendingWork 满载时不发生头阻塞：填满待处理队列后，
        //    先入队的 Execute/Schedule 迅速失败为 BudgetExhausted 并释放槽位，紧跟的 Cancel 立即成功腾空并让后续 Execute 通过。
        var holBuilder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("f19.hol"),
            InitialInstant = t0,
            MaxPendingWork = 2
        });
        OwnerId holOwner = holBuilder.RegisterOwner(new NamespaceId("hol"), new SymbolName("o"));
        TransactionHandle holTx = holBuilder.RegisterTransaction(
            holOwner,
            new NamespaceId("hol"),
            new SymbolName("op"),
            FunctionOf<int, int>((_, x) => x),
            TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));
        using KernelRuntime holRuntime = holBuilder.Build();
        RuntimeClient holClient = holRuntime.CreateClient(holOwner);
        using var holHost = new BoundedKernelHost(
            holRuntime,
            new BoundedKernelHostOptions { MaxIngressAdmissionsPerBatch = 8 },
            autoDrive: false);

        Task<AdmissionReceipt> fill1 = holHost.SubmitScheduleAsync(holClient, holTx, Pack(1), Minutes(10));
        Task<AdmissionReceipt> fill2 = holHost.SubmitScheduleAsync(holClient, holTx, Pack(2), Minutes(10));
        while (holHost.PumpOnce())
        {
        }

        WorkId w1 = (await fill1).WorkId!.Value;
        Assert.Equal(AdmissionStatus.Accepted, (await fill2).Status);

        Task<ExecuteReceipt> blockedExec = holHost.SubmitExecuteAsync(holClient, holTx, Pack(10));
        Task<AdmissionReceipt> blockedSched = holHost.SubmitScheduleAsync(holClient, holTx, Pack(20), Minutes(10));
        Task<CancelReceipt> cancelW1 = holHost.SubmitCancelAsync(holClient, w1);
        Task<ExecuteReceipt> unblockedExec = holHost.SubmitExecuteAsync(holClient, holTx, Pack(30));

        while (holHost.PumpOnce())
        {
        }

        Assert.Equal(ExecuteStatus.BudgetExhausted, (await blockedExec).Status);
        Assert.Equal(AdmissionStatus.BudgetExhausted, (await blockedSched).Status);
        Assert.Equal(CancelStatus.Cancelled, (await cancelW1).Status);
        ExecuteReceipt unblockedReceipt = await unblockedExec;
        Assert.Equal(ExecuteStatus.Committed, unblockedReceipt.Status);
        Assert.Equal(30, unblockedReceipt.Result.Unpack<int>());
    }

    /// <summary>
    /// F19（关闭与在途竞态）：验证当驱动线程正处于单步执行中时调用 <see cref="BoundedKernelHost.CloseAsync"/>，
    /// 未接纳队列立即返回 <c>Closed</c>、已接纳未结算的在途 <c>Execute</c> 等待者明确返回 <c>ExecuteStatus.Closed</c>，
    /// 同时内核 <c>PendingWork</c> 仍保留未结算条目，且关闭后绝不返回虚假 <c>Accepted</c>。
    /// </summary>
    [Fact]
    public async Task F19_CloseAsyncMidStep_ShouldFailQueuedAndCompleteInFlightWaitersAsClosed()
    {
        var t0 = Minutes(0);
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("f19.close"),
            InitialInstant = t0
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("sys"), new SymbolName("o"));
        var stepEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowStepExit = new ManualResetEventSlim(false);

        TransactionHandle gateTx = builder.RegisterTransaction(
            owner,
            new NamespaceId("sys"),
            new SymbolName("gate"),
            FunctionOf<int, int>((_, x) =>
            {
                if (x == 1)
                {
                    stepEntered.TrySetResult();
                    allowStepExit.Wait();
                }

                return x * 10;
            }),
            TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        using KernelRuntime runtime = builder.Build();
        RuntimeClient client = runtime.CreateClient(owner);
        using var host = new BoundedKernelHost(
            runtime,
            new BoundedKernelHostOptions
            {
                MaxIngressAdmissionsPerBatch = 16,
                MaxAdvanceStepsPerHostSlice = 16
            },
            autoDrive: true);

        // 1. 同批次提交两笔 Execute：第一笔 (1) 进入运行并阻塞在 allowStepExit，第二笔 (2) 同批被接纳进入 PendingWork/_inFlightExecuteWaiters。
        Task<ExecuteReceipt> inFlightRunning = host.SubmitExecuteAsync(client, gateTx, Pack(1));
        Task<ExecuteReceipt> inFlightPending = host.SubmitExecuteAsync(client, gateTx, Pack(2));

        await stepEntered.Task;

        // 2. 在驱动线程正阻塞于第一笔步骤内时，再排队一批未接纳请求并立即调用 CloseAsync。
        Task<ExecuteReceipt> queuedExec = host.SubmitExecuteAsync(client, gateTx, Pack(3));
        Task<AdmissionReceipt> queuedSched = host.SubmitScheduleAsync(client, gateTx, Pack(4), Minutes(5));
        Task<CancelReceipt> queuedCancel = host.SubmitCancelAsync(client, default);

        Task closeTask = host.CloseAsync();

        // 3. 关闭一经发起，未接纳队列应立即完成为 Closed（无需等第一步退出），且新提交立即拒绝为 Closed。
        Assert.Equal(ExecuteStatus.Closed, (await queuedExec).Status);
        Assert.Equal(AdmissionStatus.Closed, (await queuedSched).Status);
        Assert.Equal(CancelStatus.Closed, (await queuedCancel).Status);
        Assert.Equal(ExecuteStatus.Closed, (await host.SubmitExecuteAsync(client, gateTx, Pack(5))).Status);
        Assert.Equal(AdmissionStatus.Closed, (await host.SubmitScheduleAsync(client, gateTx, Pack(6), Minutes(5))).Status);

        // 4. 放行正在进行的单步后，CloseAsync 应完成；第一笔完成为 Committed，第二笔（已接纳未结算）完成为 Closed 并保留在 PendingWork。
        allowStepExit.Set();
        await closeTask;

        ExecuteReceipt firstReceipt = await inFlightRunning;
        ExecuteReceipt secondReceipt = await inFlightPending;

        Assert.Equal(ExecuteStatus.Committed, firstReceipt.Status);
        Assert.Equal(10, firstReceipt.Result.Unpack<int>());

        Assert.Equal(ExecuteStatus.Closed, secondReceipt.Status);
        Assert.NotNull(secondReceipt.WorkId);
        Assert.True(secondReceipt.AdmissionRevision.Value > 0);
        Assert.Contains(runtime.GetPendingWorkSnapshot(), d => d.Id == secondReceipt.WorkId!.Value);
        Assert.Equal(RuntimeStatus.Closed, host.Status);
    }

    /// <summary>
    /// F20：在驱动被阻塞且 <c>MaxIngressQueueCapacity = 64</c> 的有界宿主上连续执行 10,000+ 次带载荷提交与取消，
    /// 验证取消请求立即物理移除链表节点并释放载荷引用，<see cref="BoundedKernelHost.PendingIngressCount"/> 始终不超过上限，
    /// 解阻后新提交仍正常执行。
    /// </summary>
    [Fact]
    public async Task F20_BlockedDriver10000SubmitCancelCycles_ShouldNeverExceedQueueCapacityOrLeakNodes()
    {
        var t0 = Minutes(0);
        const int queueCap = 64;

        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("f20.memory"),
            InitialInstant = t0
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("mem"), new SymbolName("o"));
        TransactionHandle workTx = builder.RegisterTransaction(
            owner,
            new NamespaceId("mem"),
            new SymbolName("process"),
            FunctionOf<LargePayload, int>((_, arg) => arg.Id),
            TransactionPermissions.All,
            new(RejectionPolicy.MustSucceed, Valid<LargePayload>, Valid<int>));

        var driverBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowDriverContinue = new ManualResetEventSlim(false);
        TransactionHandle blockerTx = builder.RegisterTransaction(
            owner,
            new NamespaceId("mem"),
            new SymbolName("block"),
            FunctionOf<int, int>((_, x) =>
            {
                driverBlocked.TrySetResult();
                allowDriverContinue.Wait();
                return x;
            }),
            TransactionPermissions.ExternalExecutable,
            new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

        using KernelRuntime runtime = builder.Build();
        RuntimeClient client = runtime.CreateClient(owner);
        using var host = new BoundedKernelHost(
            runtime,
            new BoundedKernelHostOptions { MaxIngressQueueCapacity = queueCap },
            autoDrive: true);

        Task<ExecuteReceipt> blockerTask = host.SubmitExecuteAsync(client, blockerTx, Pack(1));
        await driverBlocked.Task;

        // 分 200 批 * 每批 60 项 = 12,000 次 Submit + Cancel，队列容量仅 64，若未物理释放必定在第二批即超限失败。
        string payloadBlob = new('P', 1024);
        const int batchCount = 200;
        const int batchSize = 60;
        var totalCancelled = 0;

        for (int b = 0; b < batchCount; b++)
        {
            using var cts = new CancellationTokenSource();
            var tasks = new List<Task<ExecuteReceipt>>(batchSize);

            for (int i = 0; i < batchSize; i++)
            {
                var payload = new LargePayload { Id = b * batchSize + i, Blob = payloadBlob };
                tasks.Add(host.SubmitExecuteAsync(client, workTx, Pack(payload), cts.Token));
                Assert.InRange(host.PendingIngressCount, 0, queueCap);
            }

            cts.Cancel();
            Assert.Equal(0, host.PendingIngressCount);

            ExecuteReceipt[] receipts = await Task.WhenAll(tasks);
            for (int i = 0; i < receipts.Length; i++)
            {
                Assert.Equal(ExecuteStatus.Cancelled, receipts[i].Status);
                totalCancelled++;
            }
        }

        Assert.Equal(12_000, totalCancelled);
        Assert.Equal(0, host.PendingIngressCount);

        // 解阻后继续提交正常请求必须顺利接纳并完成。
        allowDriverContinue.Set();
        Assert.Equal(ExecuteStatus.Committed, (await blockerTask).Status);

        ExecuteReceipt postCheck = await host.SubmitExecuteAsync(client, workTx, Pack(new LargePayload { Id = 777, Blob = "ok" }));
        Assert.Equal(ExecuteStatus.Committed, postCheck.Status);
        Assert.Equal(777, postCheck.Result.Unpack<int>());
    }

    /// <summary>
    /// 回归测试（AB-BA 死锁防线）：在 <c>autoDrive: false</c> 与 <c>autoDrive: true</c> 两种模式下，
    /// 使用 <see cref="Barrier"/> 同步并发触发 <see cref="CancellationTokenSource.Cancel()"/> 与
    /// <see cref="BoundedKernelHost.CloseAsync"/>（同时覆盖排队中的 <c>SubmitExecuteAsync</c> 与进行中的 <c>AdvanceToAsync</c>），
    /// 验证连续 20 轮均在短超时内无死锁完成、队列物理归零且所有回执确定性收敛为 <c>Cancelled</c> 或 <c>Closed</c>。
    /// </summary>
    /// <param name="autoDrive">指示宿主是否启用后台自动驱动循环。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CloseAsync_ConcurrentWithCancellationToken_ShouldNeverDeadlockAcrossAutoAndManualDrive(bool autoDrive)
    {
        var t0 = Minutes(0);
        var t10 = Minutes(10);
        const int iterations = 20;

        for (int iter = 0; iter < iterations; iter++)
        {
            var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
            {
                RuntimeId = new RuntimeId("f19.abba"),
                InitialInstant = t0
            });

            OwnerId owner = builder.RegisterOwner(new NamespaceId("sys"), new SymbolName("race"));
            var gateEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            using var allowGateExit = new ManualResetEventSlim(false);

            TransactionHandle gateTx = builder.RegisterTransaction(
                owner,
                new NamespaceId("sys"),
                new SymbolName("gate"),
                FunctionOf<int, int>((_, x) =>
                {
                    if (autoDrive && x == 0)
                    {
                        gateEntered.TrySetResult();
                        allowGateExit.Wait();
                    }

                    return x;
                }),
                TransactionPermissions.ExternalExecutable,
                new(RejectionPolicy.MustSucceed, Valid<int>, Valid<int>));

            using KernelRuntime runtime = builder.Build();
            RuntimeClient client = runtime.CreateClient(owner);
            using var host = new BoundedKernelHost(runtime, autoDrive: autoDrive);

            Task<ExecuteReceipt>? gateTask = null;
            if (autoDrive)
            {
                gateTask = host.SubmitExecuteAsync(client, gateTx, Pack(0));
                await gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }

            using var cts = new CancellationTokenSource();
            var queuedTasks = new Task<ExecuteReceipt>[4];
            for (int q = 0; q < queuedTasks.Length; q++)
            {
                queuedTasks[q] = host.SubmitExecuteAsync(client, gateTx, Pack(q + 1), cts.Token);
            }

            Task<AdvanceReceipt> advanceTask = host.AdvanceToAsync(t10, cts.Token);

            // 1. 使用 Barrier(2) 在同一同步点并发发起 cts.Cancel() 与 host.CloseAsync()，直接压测两把锁交叉顺序。
            using var barrier = new Barrier(2);
            var closeTaskSource = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
            Task cancelThread = Task.Run(() =>
            {
                barrier.SignalAndWait();
                cts.Cancel();
            });

            Task closeStartThread = Task.Run(() =>
            {
                barrier.SignalAndWait();
                closeTaskSource.SetResult(host.CloseAsync());
            });

            await closeStartThread.WaitAsync(TimeSpan.FromSeconds(5));
            Task closeTask = await closeTaskSource.Task.WaitAsync(TimeSpan.FromSeconds(5));
            await cancelThread.WaitAsync(TimeSpan.FromSeconds(5));

            if (autoDrive)
            {
                allowGateExit.Set();
            }

            // 2. 所有关闭与取消任务必须在短超时内彻底收敛，绝不发生 AB-BA 死锁。
            await closeTask.WaitAsync(TimeSpan.FromSeconds(5));

            if (gateTask is not null)
            {
                ExecuteReceipt gateReceipt = await gateTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(
                    gateReceipt.Status is ExecuteStatus.Committed or ExecuteStatus.Closed,
                    $"Unexpected gate receipt status: {gateReceipt.Status}");
            }

            Assert.Equal(0, host.PendingIngressCount);
            Assert.Equal(RuntimeStatus.Closed, host.Status);

            ExecuteReceipt[] receipts = await Task.WhenAll(queuedTasks).WaitAsync(TimeSpan.FromSeconds(5));
            for (int q = 0; q < receipts.Length; q++)
            {
                Assert.True(
                    receipts[q].Status is ExecuteStatus.Cancelled or ExecuteStatus.Closed,
                    $"Expected Cancelled or Closed, got {receipts[q].Status}");
            }

            try
            {
                AdvanceReceipt advReceipt = await advanceTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.Equal(ExecutionStopReason.Closed, advReceipt.StopReason);
            }
            catch (OperationCanceledException)
            {
                // AdvanceToAsync 在 CloseAsync 之前先被 cts.Cancel() 取消，属于合法确定性收敛。
            }
        }
    }
}
