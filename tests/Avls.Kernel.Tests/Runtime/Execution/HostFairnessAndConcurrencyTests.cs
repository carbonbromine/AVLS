// ============================================================================
// 模块分层：Test - K1 Runtime.Execution 有界宿主并发与公平性测试（Avls.Kernel.Tests.Runtime.Execution）
// 文件职责：覆盖 BoundedKernelHost 的 F10 忙时宿主执行隔离、F19 双向公平切片与关闭/取消竞态、
//           队列满/待处理满不头阻塞取消，以及 F20 驱动阻塞下 10,000+ 次提交取消物理内存有界回归。
// ============================================================================

using Avls.Hosting;
using Avls.Kernel.Foundation.Primitives;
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
    private sealed class LargePayload
    {
        public int Id { get; set; }
        public string Blob { get; set; } = string.Empty;
    }

    private static LogicalInstant Minutes(int m) => new(TimeSpan.FromMinutes(m).Ticks);

    /// <summary>
    /// F10（经由宿主）：验证并发运行期间通过 <see cref="BoundedKernelHost.SubmitExecuteAsync{TArgs, TResult}"/>
    /// 提交的请求不抢占既有同刻工作、区分接纳版本与结算版本，且返回深度隔离的值。
    /// </summary>
    [Fact]
    public async Task F10_BusyHostExecute_ShouldRespectFifoAndIsolateResult()
    {
        var codec = new JsonValueCodec<List<string>>();
        var t0 = Minutes(0);
        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("f10.host"),
            InitialInstant = t0
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("sys"), new SymbolName("log"));
        StateKey<List<string>> logKey = builder.RegisterState(owner, new SymbolName("log"), new List<string>(), codec);
        TransactionHandle<string, List<string>> appendTx = builder.RegisterTransaction<string, List<string>>(
            owner,
            new NamespaceId("sys"),
            new SymbolName("append"),
            (ctx, item) =>
            {
                List<string> list = ctx.Read(logKey);
                list.Add(item);
                ctx.Write(logKey, list);
                return [.. list];
            },
            TransactionPermissions.All,
            RejectionPolicy.MustSucceed,
            argsCodec: null,
            resultCodec: codec);

        using KernelRuntime runtime = builder.Build();
        RuntimeClient client = runtime.CreateClient(owner);
        using var host = new BoundedKernelHost(runtime, autoDrive: false);

        Task<AdmissionReceipt> s1 = host.SubmitScheduleAsync(client, appendTx, "first", t0);
        Task<AdmissionReceipt> s2 = host.SubmitScheduleAsync(client, appendTx, "second", t0);
        Task<ExecuteReceipt<List<string>>> exec = host.SubmitExecuteAsync(client, appendTx, "host_exec");

        while (host.PumpOnce())
        {
        }

        Assert.Equal(AdmissionStatus.Accepted, (await s1).Status);
        Assert.Equal(AdmissionStatus.Accepted, (await s2).Status);

        ExecuteReceipt<List<string>> execReceipt = await exec;
        Assert.Equal(ExecuteStatus.Committed, execReceipt.Status);
        Assert.Equal(t0, execReceipt.Now);
        Assert.True(execReceipt.SettlementRevision > execReceipt.AdmissionRevision);
        Assert.True(execReceipt.HasResult);
        Assert.Equal(["first", "second", "host_exec"], execReceipt.Result!);

        execReceipt.Result!.Add("caller_mutated");
        Assert.Equal(["first", "second", "host_exec"], host.GetSnapshot().Read(logKey));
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
        StateKey<int> countKey = builder.RegisterState(owner, new SymbolName("count"), 0);
        TransactionHandle<int, int> incTx = builder.RegisterTransaction<int, int>(
            owner,
            new NamespaceId("sim"),
            new SymbolName("inc"),
            (ctx, delta) =>
            {
                int next = ctx.Read(countKey) + delta;
                ctx.Write(countKey, next);
                return next;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable);

        builder.RegisterEvolution(owner, (ctx, interval) =>
        {
            // 每分钟仅 1 个增量，便于追踪步数切分。
            ctx.Write(countKey, ctx.ReadBefore(countKey) + (int)interval.Duration.TotalMinutes);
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
            scheduledTasks.Add(host.SubmitScheduleAsync(client, incTx, 10, Minutes(i)));
        }

        Task<AdvanceReceipt> advanceTask = host.AdvanceToAsync(t20);

        Assert.True(host.PumpOnce());
        Assert.False(advanceTask.IsCompleted);
        Assert.Equal(4, host.PendingIngressCount);

        // 在推进中途继续并发注入 SubmitExecuteAsync，验证不会饿死且能穿插接纳结算。
        Task<ExecuteReceipt<int>> midExecute = host.SubmitExecuteAsync(client, incTx, 100);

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
        Assert.Equal(180, host.GetSnapshot().Read(countKey));

        // 2. 验证 MaxPendingWork 满载时不发生头阻塞：填满待处理队列后，
        //    先入队的 Execute/Schedule 迅速失败为 BudgetExhausted 并释放槽位，紧跟的 Cancel 立即成功腾空并让后续 Execute 通过。
        var holBuilder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("f19.hol"),
            InitialInstant = t0,
            MaxPendingWork = 2
        });
        OwnerId holOwner = holBuilder.RegisterOwner(new NamespaceId("hol"), new SymbolName("o"));
        TransactionHandle<int, int> holTx = holBuilder.RegisterTransaction<int, int>(
            holOwner,
            new NamespaceId("hol"),
            new SymbolName("op"),
            (_, x) => x,
            TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable);
        using KernelRuntime holRuntime = holBuilder.Build();
        RuntimeClient holClient = holRuntime.CreateClient(holOwner);
        using var holHost = new BoundedKernelHost(
            holRuntime,
            new BoundedKernelHostOptions { MaxIngressAdmissionsPerBatch = 8 },
            autoDrive: false);

        Task<AdmissionReceipt> fill1 = holHost.SubmitScheduleAsync(holClient, holTx, 1, Minutes(10));
        Task<AdmissionReceipt> fill2 = holHost.SubmitScheduleAsync(holClient, holTx, 2, Minutes(10));
        while (holHost.PumpOnce())
        {
        }

        WorkId w1 = (await fill1).WorkId!.Value;
        Assert.Equal(AdmissionStatus.Accepted, (await fill2).Status);

        Task<ExecuteReceipt<int>> blockedExec = holHost.SubmitExecuteAsync(holClient, holTx, 10);
        Task<AdmissionReceipt> blockedSched = holHost.SubmitScheduleAsync(holClient, holTx, 20, Minutes(10));
        Task<CancelReceipt> cancelW1 = holHost.SubmitCancelAsync(holClient, w1);
        Task<ExecuteReceipt<int>> unblockedExec = holHost.SubmitExecuteAsync(holClient, holTx, 30);

        while (holHost.PumpOnce())
        {
        }

        Assert.Equal(ExecuteStatus.BudgetExhausted, (await blockedExec).Status);
        Assert.Equal(AdmissionStatus.BudgetExhausted, (await blockedSched).Status);
        Assert.Equal(CancelStatus.Cancelled, (await cancelW1).Status);
        ExecuteReceipt<int> unblockedReceipt = await unblockedExec;
        Assert.Equal(ExecuteStatus.Committed, unblockedReceipt.Status);
        Assert.Equal(30, unblockedReceipt.Result);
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

        TransactionHandle<int, int> gateTx = builder.RegisterTransaction<int, int>(
            owner,
            new NamespaceId("sys"),
            new SymbolName("gate"),
            (_, x) =>
            {
                if (x == 1)
                {
                    stepEntered.TrySetResult();
                    allowStepExit.Wait();
                }

                return x * 10;
            },
            TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable);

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
        Task<ExecuteReceipt<int>> inFlightRunning = host.SubmitExecuteAsync(client, gateTx, 1);
        Task<ExecuteReceipt<int>> inFlightPending = host.SubmitExecuteAsync(client, gateTx, 2);

        await stepEntered.Task;

        // 2. 在驱动线程正阻塞于第一笔步骤内时，再排队一批未接纳请求并立即调用 CloseAsync。
        Task<ExecuteReceipt<int>> queuedExec = host.SubmitExecuteAsync(client, gateTx, 3);
        Task<AdmissionReceipt> queuedSched = host.SubmitScheduleAsync(client, gateTx, 4, Minutes(5));
        Task<CancelReceipt> queuedCancel = host.SubmitCancelAsync(client, default);

        Task closeTask = host.CloseAsync();

        // 3. 关闭一经发起，未接纳队列应立即完成为 Closed（无需等第一步退出），且新提交立即拒绝为 Closed。
        Assert.Equal(ExecuteStatus.Closed, (await queuedExec).Status);
        Assert.Equal(AdmissionStatus.Closed, (await queuedSched).Status);
        Assert.Equal(CancelStatus.Closed, (await queuedCancel).Status);
        Assert.Equal(ExecuteStatus.Closed, (await host.SubmitExecuteAsync(client, gateTx, 5)).Status);
        Assert.Equal(AdmissionStatus.Closed, (await host.SubmitScheduleAsync(client, gateTx, 6, Minutes(5))).Status);

        // 4. 放行正在进行的单步后，CloseAsync 应完成；第一笔完成为 Committed，第二笔（已接纳未结算）完成为 Closed 并保留在 PendingWork。
        allowStepExit.Set();
        await closeTask;

        ExecuteReceipt<int> firstReceipt = await inFlightRunning;
        ExecuteReceipt<int> secondReceipt = await inFlightPending;

        Assert.Equal(ExecuteStatus.Committed, firstReceipt.Status);
        Assert.Equal(10, firstReceipt.Result);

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
        var codec = new JsonValueCodec<LargePayload>();
        var t0 = Minutes(0);
        const int queueCap = 64;

        var builder = new KernelRuntimeBuilder(new KernelRuntimeOptions
        {
            RuntimeId = new RuntimeId("f20.memory"),
            InitialInstant = t0
        });

        OwnerId owner = builder.RegisterOwner(new NamespaceId("mem"), new SymbolName("o"));
        TransactionHandle<LargePayload, int> workTx = builder.RegisterTransaction<LargePayload, int>(
            owner,
            new NamespaceId("mem"),
            new SymbolName("process"),
            (_, arg) => arg.Id,
            TransactionPermissions.All,
            RejectionPolicy.MustSucceed,
            argsCodec: codec);

        var driverBlocked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var allowDriverContinue = new ManualResetEventSlim(false);
        TransactionHandle<int, int> blockerTx = builder.RegisterTransaction<int, int>(
            owner,
            new NamespaceId("mem"),
            new SymbolName("block"),
            (_, x) =>
            {
                driverBlocked.TrySetResult();
                allowDriverContinue.Wait();
                return x;
            },
            TransactionPermissions.ExternalExecutable);

        using KernelRuntime runtime = builder.Build();
        RuntimeClient client = runtime.CreateClient(owner);
        using var host = new BoundedKernelHost(
            runtime,
            new BoundedKernelHostOptions { MaxIngressQueueCapacity = queueCap },
            autoDrive: true);

        Task<ExecuteReceipt<int>> blockerTask = host.SubmitExecuteAsync(client, blockerTx, 1);
        await driverBlocked.Task;

        // 分 200 批 * 每批 60 项 = 12,000 次 Submit + Cancel，队列容量仅 64，若未物理释放必定在第二批即超限失败。
        string payloadBlob = new('P', 1024);
        const int batchCount = 200;
        const int batchSize = 60;
        var totalCancelled = 0;

        for (int b = 0; b < batchCount; b++)
        {
            using var cts = new CancellationTokenSource();
            var tasks = new List<Task<ExecuteReceipt<int>>>(batchSize);

            for (int i = 0; i < batchSize; i++)
            {
                var payload = new LargePayload { Id = b * batchSize + i, Blob = payloadBlob };
                tasks.Add(host.SubmitExecuteAsync(client, workTx, payload, cts.Token));
                Assert.InRange(host.PendingIngressCount, 0, queueCap);
            }

            cts.Cancel();
            Assert.Equal(0, host.PendingIngressCount);

            ExecuteReceipt<int>[] receipts = await Task.WhenAll(tasks);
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

        ExecuteReceipt<int> postCheck = await host.SubmitExecuteAsync(client, workTx, new LargePayload { Id = 777, Blob = "ok" });
        Assert.Equal(ExecuteStatus.Committed, postCheck.Status);
        Assert.Equal(777, postCheck.Result);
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

            TransactionHandle<int, int> gateTx = builder.RegisterTransaction<int, int>(
                owner,
                new NamespaceId("sys"),
                new SymbolName("gate"),
                (_, x) =>
                {
                    if (autoDrive && x == 0)
                    {
                        gateEntered.TrySetResult();
                        allowGateExit.Wait();
                    }

                    return x;
                },
                TransactionPermissions.ExternalExecutable);

            using KernelRuntime runtime = builder.Build();
            RuntimeClient client = runtime.CreateClient(owner);
            using var host = new BoundedKernelHost(runtime, autoDrive: autoDrive);

            Task<ExecuteReceipt<int>>? gateTask = null;
            if (autoDrive)
            {
                gateTask = host.SubmitExecuteAsync(client, gateTx, 0);
                await gateEntered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            }

            using var cts = new CancellationTokenSource();
            var queuedTasks = new Task<ExecuteReceipt<int>>[4];
            for (int q = 0; q < queuedTasks.Length; q++)
            {
                queuedTasks[q] = host.SubmitExecuteAsync(client, gateTx, q + 1, cts.Token);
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
                ExecuteReceipt<int> gateReceipt = await gateTask.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.True(
                    gateReceipt.Status is ExecuteStatus.Committed or ExecuteStatus.Closed,
                    $"Unexpected gate receipt status: {gateReceipt.Status}");
            }

            Assert.Equal(0, host.PendingIngressCount);
            Assert.Equal(RuntimeStatus.Closed, host.Status);

            ExecuteReceipt<int>[] receipts = await Task.WhenAll(queuedTasks).WaitAsync(TimeSpan.FromSeconds(5));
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
