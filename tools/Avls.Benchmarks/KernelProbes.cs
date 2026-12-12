// ============================================================================
// 模块分层：诊断工具 - Avls.Benchmarks
// 文件职责：用独立字节契约测量内核触发验证的次数，并以手动宿主隔离并发排队、取消与到期结算。
// ============================================================================

using System.Diagnostics;
using Avls.Hosting;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using static Avls.Benchmarks.Program;

namespace Avls.Benchmarks;

internal static class KernelProbes
{
    internal static void CountCalls(int depth)
    {
        // 1. 与 Framework 的链使用相同的写入、嵌套和拒绝位置。探针独立构建，计数不污染延迟测量。
        var builder = new KernelRuntimeBuilder(new() { MaxInvokeDepth = 20 });
        var owners = Enumerable.Range(0, depth)
            .Select(i => builder.RegisterOwner(new("chain"), new($"node_{i}"))).ToArray();
        var handles = new TransactionHandle[depth];
        var external = builder.RegisterExternalPrincipal(new("external"), new("probe"));
        int encoded = 0, validated = 0;
        EncodedValue Encode(byte value)
        {
            encoded++;
            return EncodedValue.CopyFrom([value]);
        }
        bool Validate(EncodedValue value)
        {
            validated++;
            return value.Length == 1;
        }

        for (int i = 0; i < depth; i++)
        {
            int index = i;
            var count = builder.RegisterState(owners[i], new("count"), Encode(0), new(Validate));
            handles[index] = builder.RegisterTransaction(owners[index], new("chain"), new("relay"),
                (ctx, args) =>
                {
                    byte input = args.ToArray()[0];
                    ctx.Write(count, Encode((byte)(ctx.Read(count).ToArray()[0] + 1)));
                    if (index + 1 < depth)
                        Check(ctx.Invoke(handles[index + 1], Encode(input)).HasResult, "探针嵌套调用失败");
                    if (index == 0 && input != 0) ctx.Reject("ROLLBACK", "根回滚计数");
                    return Encode(1);
                }, i == 0 ? TransactionPermissions.ExternalExecutable : TransactionPermissions.InternalInvokable,
                new(RejectionPolicy.Consumable, Validate, Validate));
            builder.Export(handles[i], new());
            if (i == 0)
                builder.GrantAccess(handles[i], CallerPrincipal.FromExternal(external), CapabilityAccessModes.Execute);
            else
                builder.GrantAccess(handles[i], CallerPrincipal.FromOwner(owners[i - 1]), CapabilityAccessModes.Invoke);
        }

        // 2. 每一级各有一次命令输入、一次状态写入和一次输出。若根拒绝，根处理器不再返回结果。
        using var runtime = builder.Build();
        var client = runtime.CreateClient(external);
        foreach (byte reject in new byte[] { 0, 1 })
        {
            encoded = validated = 0;
            var receipt = runtime.Execute(client, handles[0], Encode(reject));
            Check(receipt.Status == (reject == 0 ? ExecuteStatus.Committed : ExecuteStatus.Rejected) &&
                encoded == 3 * depth - reject && validated == encoded, "跨层编码及验证计数不匹配");
            Console.WriteLine($"probe depth={depth} rollback={reject != 0} encodes={encoded} validator_calls={validated}");
        }
    }

    internal static async Task Host()
    {
        const int capacity = 64, cancelled = 16, overflow = 8;
        var admissions = new List<double>();
        var settlements = new List<double>();
        long admissionBytes = 0, settlementBytes = 0;
        for (int round = -3; round < 30; round++)
        {
            var builder = new KernelRuntimeBuilder();
            var owner = builder.RegisterOwner(new("host"), new("meter"));
            var handle = builder.RegisterTransaction(owner, new("host"), new("mark"),
                (_, value) => value, TransactionPermissions.Schedulable,
                new(RejectionPolicy.MustSucceed, PayloadValidators.AnyBytes, PayloadValidators.AnyBytes));
            using var runtime = builder.Build();
            var client = runtime.CreateClient(owner);
            using var host = new BoundedKernelHost(runtime, new()
            {
                MaxIngressQueueCapacity = capacity,
                MaxIngressAdmissionsPerBatch = 8,
                MaxAdvanceStepsPerHostSlice = 8
            }, autoDrive: false);

            var args = EncodedValue.CopyFrom(new byte[256]);
            using var cancel = new CancellationTokenSource();
            var tasks = new Task<AdmissionReceipt>[capacity + cancelled + overflow];
            var until = new LogicalInstant(TimeSpan.FromHours(1).Ticks);
            long start = GC.GetTotalAllocatedBytes(precise: true);
            long tick = Stopwatch.GetTimestamp();

            // 1. 手动驱动允许精确地把队列压满，容量不足和取消后的物理回收不受消费者速度影响。
            Parallel.For(0, capacity, i =>
            {
                // 分两批放入，保证待撤销的 16 项都已进入队列。
                tasks[i] = host.SubmitScheduleAsync(client, handle, args, until, ct: i < cancelled ? cancel.Token : default);
            });
            int peak = host.PendingIngressCount;
            Check(peak == capacity, "未达到物理峰值");
            for (int i = capacity; i < capacity + overflow; i++)
                tasks[i] = host.SubmitScheduleAsync(client, handle, args, until);
            cancel.Cancel();
            Check(host.PendingIngressCount == capacity - cancelled, "未同步释放取消槽位");
            Parallel.For(capacity + overflow, tasks.Length,
                i => tasks[i] = host.SubmitScheduleAsync(client, handle, args, until));

            while (host.PendingIngressCount > 0) Check(host.PumpOnce(), "接纳无进展");
            var results = await Task.WhenAll(tasks);
            double acceptedUs = Stopwatch.GetElapsedTime(tick).TotalMicroseconds;
            long acceptedBytes = GC.GetTotalAllocatedBytes(precise: true) - start;
            Check(results.Count(r => r.Status == AdmissionStatus.Accepted) == capacity &&
                results.Count(r => r.Status == AdmissionStatus.BudgetExhausted && r.Limit == BudgetLimit.Ingress && r.WorkId is null) == overflow &&
                results.Count(r => r.Status == AdmissionStatus.Cancelled) == cancelled, "接纳状态不符");

            // 2. 等全部未来工作完成接纳才开始计时，区分入队成本与一小时后同刻执行的结算成本。
            start = GC.GetTotalAllocatedBytes(precise: true);
            tick = Stopwatch.GetTimestamp();
            var task = host.AdvanceToAsync(until);
            for (int i = 0; !task.IsCompleted && i < 100; i++) host.PumpOnce();
            Check(task.IsCompleted, "宿主未在预算内结算");
            var result = await task;
            double settledUs = Stopwatch.GetElapsedTime(tick).TotalMicroseconds;
            long settledBytes = GC.GetTotalAllocatedBytes(precise: true) - start;
            Check(result.StopReason == ExecutionStopReason.Completed && result.StepsExecuted == capacity + 1 &&
                host.GetPendingWorkSnapshot().Count == 0, "宿主未结算全部未来工作");
            if (round < 0) continue;
            if (round == 0) Console.WriteLine($"host peak_queue={peak} rejected_capacity={overflow} " +
                $"cancelled={cancelled} accepted={capacity} steps={result.StepsExecuted}");
            admissions.Add(acceptedUs);
            settlements.Add(settledUs);
            admissionBytes += acceptedBytes;
            settlementBytes += settledBytes;
        }
        Print("host_admission_batch", admissions, admissionBytes);
        Print("host_settlement_batch", settlements, settlementBytes);
    }
}
