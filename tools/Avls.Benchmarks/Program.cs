// ============================================================================
// 模块分层：诊断工具 - Avls.Benchmarks
// 文件职责：在隔离的 Release 进程测量端到端耗时、进程分配与分位数，验证每份样本的真实结算。
// ============================================================================

using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using Avls.Framework;

namespace Avls.Benchmarks;

internal static class Program
{
    private const int Rounds = 3;
    private const int Warmup = 20;
    private const int Samples = 100;

    private static async Task Main()
    {
        CultureInfo.DefaultThreadCurrentCulture = CultureInfo.InvariantCulture;
        Console.WriteLine($"{RuntimeInformation.OSDescription} {RuntimeInformation.ProcessArchitecture}, " +
            $"{RuntimeInformation.FrameworkDescription}, CPU={Environment.ProcessorCount}, " +
            $"timer={Stopwatch.Frequency}Hz, GC.Server={System.Runtime.GCSettings.IsServerGC}");
        Console.WriteLine($"rounds={Rounds} warmup={Warmup} samples={Samples}");
        foreach (int size in new[] { 10, 50, 100 }) await Regular(size);
        await Boundaries();
        foreach (int depth in new[] { 1, 5, 20 })
        {
            await Chain(depth, false);
            await Chain(depth, true);
            KernelProbes.CountCalls(depth);
        }

        await KernelProbes.Host();
        await Day(1);
        await Day(1440);
        await AcceleratedDay();
        await Recovery();
        Console.WriteLine($"peak_working_set_bytes={Peak()}");
    }

    // 在同一运行上每次前进一个 tick 重置同刻预算，避免把创建装配、宿主或定时器的成本算入恢复。
    private static async Task Recovery()
    {
        await using var app = AvlsApplication.CreateBuilder().UseManualClock().AddPrincipal("probe")
            .AddPlugin(new Checkpoints()).WithRuntimeLimits(1, 2, 1, 1, 8).Build();
        await app.StartAsync();
        var client = app.Client("probe");
        List<double> admission = [], blocked = [], limited = [], resumed = [];
        long a = 0, b = 0, c = 0, d = 0;
        for (int i = -Warmup; i < Samples; i++)
        {
            // 1. 两个同刻工作先填满待处理表，第三项未接纳。四个窗口分别测量，预热不计入样本。
            var now = app.Now;
            long bytes = GC.GetTotalAllocatedBytes(true);
            long stamp = Stopwatch.GetTimestamp();
            var first = await client.ScheduleAsync("checkpoints.mark", now);
            var second = await client.ScheduleAsync("checkpoints.mark", now);
            Record(admission, ref a, i, bytes, stamp);
            Check(first.Status == CallStatus.Accepted && second.Status == CallStatus.Accepted, "双项接纳失败");

            bytes = GC.GetTotalAllocatedBytes(true);
            stamp = Stopwatch.GetTimestamp();
            var full = await client.ScheduleAsync("checkpoints.mark", now);
            Record(limited, ref b, i, bytes, stamp);
            Check(full.Limit == Avls.Kernel.Runtime.Execution.BudgetLimit.Pending && full.Work is null, "容量应拒绝接纳");

            // 2. 仅处理一个工作后受阻。追加一次应恰好清空剩余工作并兑现原目标。
            bytes = GC.GetTotalAllocatedBytes(true);
            stamp = Stopwatch.GetTimestamp();
            var stop = await app.AdvanceToAsync(now + TimeSpan.FromTicks(1));
            Record(blocked, ref c, i, bytes, stamp);
            Check(stop.RemainingDue == 1 && app.Blocked != null && stop.Steps == 1, "同刻限制未生效");
            bytes = GC.GetTotalAllocatedBytes(true);
            stamp = Stopwatch.GetTimestamp();
            var result = await app.RecoverAsync(app.Blocked!, 1);
            Record(resumed, ref d, i, bytes, stamp);
            Check(result?.Status == CallStatus.Succeeded && app.Now == stop.Target &&
                app.PendingWorkCount == 0 && client.Inspect(second.Work!) == WorkState.Committed, "原工作未结算");
        }

        Print("recovery admit_pair", admission, a);
        Print("recovery pending_full", limited, b);
        Print("recovery block", blocked, c);
        Print("recovery grant_and_advance", resumed, d);

        static void Record(List<double> times, ref long total, int sample, long start, long stamp)
        {
            double us = Stopwatch.GetElapsedTime(stamp).TotalMicroseconds;
            long allocated = GC.GetTotalAllocatedBytes(true) - start;
            if (sample < 0) return;
            times.Add(us);
            total += allocated;
        }
    }

    internal static long Peak()
    {
        using var process = Process.GetCurrentProcess();
        return process.PeakWorkingSet64;
    }

    internal static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }

    internal static void Print(string label, List<double> elapsedUs, long allocated)
    {
        // 时间样本保留原始顺序直至采样结束。最近秩分位数在小样本下也不会超出数组。
        elapsedUs.Sort();
        double Percentile(double p) => elapsedUs[(int)Math.Ceiling(p * elapsedUs.Count) - 1];
        Console.WriteLine($"{label} n={elapsedUs.Count} p50_us={Percentile(.50):F2} " +
            $"p95_us={Percentile(.95):F2} ops_s={1_000_000d / elapsedUs.Average():F1} " +
            $"alloc_B_op={(double)allocated / elapsedUs.Count:F0}");
    }

    private static async Task Regular(int size)
    {
        var samples = new List<double>(Samples * Rounds);
        long bytes = 0;
        for (int round = 0; round < Rounds; round++)
        {
            var setup = AvlsApplication.CreateBuilder().UseManualClock();
            foreach (var meter in Meter.Create(0).Take(size)) setup.AddPlugin(meter);
            await using var app = setup.Build();
            await app.StartAsync();
            // 1. 在同一配置上预热，不将建根、表达式编译和第一次线程切换计入常规步样本。
            for (int i = 1; i <= Warmup; i++)
                Check((await app.AdvanceToAsync(TimeSpan.FromSeconds(i))).Status == CallStatus.Succeeded, "预热失败");
            long start = GC.GetTotalAllocatedBytes(precise: true);
            for (int i = 1; i <= Samples; i++)
            {
                var at = TimeSpan.FromSeconds(i + Warmup);
                long tick = Stopwatch.GetTimestamp();
                var result = await app.AdvanceToAsync(at);
                samples.Add(Stopwatch.GetElapsedTime(tick).TotalMicroseconds);
                // 2. 只有一请求一根时才将宿主往返近似为一次 Step 的实际使用成本。
                Check(result.Status == CallStatus.Succeeded && result.Now == at && result.Steps == 1 &&
                    result.Commits.Count == 1, "常规步未实际提交");
            }
            bytes += GC.GetTotalAllocatedBytes(precise: true) - start;
        }
        Print($"step plugins={size}", samples, bytes);
    }

    private static async Task Chain(int depth, bool rollback)
    {
        var samples = new List<double>(Samples * Rounds);
        long bytes = 0;
        for (int round = 0; round < Rounds; round++)
        {
            var setup = AvlsApplication.CreateBuilder().UseManualClock().AddPrincipal("probe")
                .WithBudgets(1024, 2048, maxDepth: 20);
            foreach (var meter in Meter.Create(depth).Take(depth)) setup.AddPlugin(meter);
            await using var app = setup.Build();
            await app.StartAsync();
            var client = app.Client("probe");
            var request = new ChainInput(rollback);
            long start = 0;
            for (int i = -Warmup; i < Samples; i++)
            {
                if (i == 0) start = GC.GetTotalAllocatedBytes(precise: true);
                long tick = Stopwatch.GetTimestamp();
                var receipt = await client.ExecuteAsync(new("meter_00.relay"), request);
                if (i >= 0) samples.Add(Stopwatch.GetElapsedTime(tick).TotalMicroseconds);
                Check(rollback ? receipt.Status == CallStatus.Rejected && receipt.Code == "ROLLBACK" :
                    receipt.Status == CallStatus.Committed && receipt.Result.GetInt32() == depth, "调用链结算异常");
            }
            bytes += GC.GetTotalAllocatedBytes(precise: true) - start;
            for (int i = 0; i < depth; i++)
            {
                var query = client.Query(new($"meter_{i:D2}.inspect"));
                Check(query.HasResult && query.Result.GetInt64() == (rollback ? 0 : Samples + Warmup), "调用链状态不原子");
            }
        }
        Print($"chain depth={depth} rollback={rollback}", samples, bytes);
    }

    private static async Task Boundaries()
    {
        var samples = new List<double>();
        long bytes = 0;
        for (int i = -1; i < Rounds; i++)
        {
            var probe = new ThresholdMeter();
            await using var app = AvlsApplication.CreateBuilder().AddPlugin(probe).UseManualClock().Build();
            await app.StartAsync();
            long start = GC.GetTotalAllocatedBytes(precise: true);
            long tick = Stopwatch.GetTimestamp();
            var result = await app.AdvanceToAsync(TimeSpan.FromSeconds(100));
            double elapsed = Stopwatch.GetElapsedTime(tick).TotalMicroseconds;
            long allocated = GC.GetTotalAllocatedBytes(precise: true) - start;
            Check(result.Status == CallStatus.Succeeded && result.Commits.Count == 15 &&
                result.Steps == 15 && probe.Actions == 30, "多模型预测漏过边界");
            if (i < 0) continue;
            if (i == 0) Console.WriteLine($"thresholds models=3 levels=10 boundaries={result.Steps} " +
                $"candidates={probe.Candidates} actions={probe.Actions}");
            samples.Add(elapsed);
            bytes += allocated;
        }
        Print("threshold_advance", samples, bytes);
    }

    private static async Task Day(int minutesPerTarget)
    {
        // 1. 两种步长具有相同的 24 个已接纳整点动作和同一组 10 个插件。只改变请求目标密度。
        for (int round = -1; round < Rounds; round++)
        {
            var setup = AvlsApplication.CreateBuilder().UseManualClock().WithBudgets(16, 32)
                .AddPrincipal("probe").AddPlugin(new Checkpoints());
            foreach (var meter in Meter.Create(0).Take(10)) setup.AddPlugin(meter);
            await using var app = setup.Build();
            await app.StartAsync();
            var client = app.Client("probe");
            for (int hour = 1; hour <= 24; hour++)
            {
                var mark = await client.ScheduleAsync("checkpoints.mark", TimeSpan.FromHours(hour));
                Check(mark.Status == CallStatus.Accepted, "计划工作未接纳");
            }

            int exhausted = 0, commits = 0, requests = 0;
            long start = GC.GetTotalAllocatedBytes(precise: true);
            long tick = Stopwatch.GetTimestamp();
            for (int minute = minutesPerTarget; minute <= 1440; minute += minutesPerTarget)
            {
                // 2. 耗尽时保留原目标，要求至少发布一个根。拒绝无进展重试，避免压测假死。
                while (true)
                {
                    requests++;
                    var result = await app.AdvanceToAsync(TimeSpan.FromMinutes(minute));
                    commits += result.Commits.Count;
                    if (result.Status == CallStatus.Succeeded) break;
                    Check(result.Status == CallStatus.BudgetExhausted && result.Steps > 0, "整日推进停滞");
                    exhausted++;
                }
            }
            double elapsed = Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
            long bytes = GC.GetTotalAllocatedBytes(precise: true) - start;
            Check(app.Now == TimeSpan.FromDays(1) && app.PendingWorkCount == 0 && app.Revision == 24 + commits &&
                commits == (minutesPerTarget == 1 ? 1464 : 48), "整日推进遗漏提交");
            if (round < 0) continue;
            Console.WriteLine($"day minute_stride={minutesPerTarget} round={round + 1} ms={elapsed:F2} " +
                $"commits={commits} requests={requests} exhausted={exhausted} alloc_B={bytes} peak_B={Peak()}");
        }
    }

    private static async Task AcceleratedDay()
    {
        // 自动驱动与显式推进分别测量。这里只发送一次周期通知，应用自己处理请求预算和重试。
        for (int round = -1; round < Rounds; round++)
        {
            var source = new MinuteSource();
            var lastFrame = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var setup = AvlsApplication.CreateBuilder().UseAcceleratedClock(1440, source: source)
                .WithBudgets(16, 32).AddPrincipal("probe").AddPlugin(new Checkpoints(lastFrame));
            foreach (var meter in Meter.Create(0).Take(10)) setup.AddPlugin(meter);
            await using var app = setup.Build();
            await app.StartAsync();
            var client = app.Client("probe");
            for (int hour = 1; hour <= 24; hour++)
            {
                var mark = await client.ScheduleAsync("checkpoints.mark", TimeSpan.FromHours(hour));
                Check(mark.Status == CallStatus.Accepted, "自动驱动计划工作未接纳");
            }
            long start = GC.GetTotalAllocatedBytes(precise: true);
            long tick = Stopwatch.GetTimestamp();
            source.Pulse();
            var completed = await Task.WhenAny(lastFrame.Task, app.ClockCompletion).WaitAsync(TimeSpan.FromSeconds(30));
            Check(completed == lastFrame.Task, "自动时钟异常退出");
            // 进入末帧不等于已提交。等待同刻空请求获得推进权，检查没有由诊断工具补做的工作。
            var barrier = await app.AdvanceToAsync(TimeSpan.FromDays(1));
            double elapsed = Stopwatch.GetElapsedTime(tick).TotalMilliseconds;
            long bytes = GC.GetTotalAllocatedBytes(precise: true) - start;
            Check(barrier.Steps == 0 && barrier.Status == CallStatus.Succeeded &&
                app.Revision == 72 && app.AutomaticBudgetExhaustions == 2 && app.PendingWorkCount == 0, "加速时钟未完成整日目标");
            if (round < 0) continue;
            Console.WriteLine($"automatic speed=1440 round={round + 1} ms={elapsed:F2} " +
                $"commits={app.Revision - 24} exhausted={app.AutomaticBudgetExhaustions} alloc_B={bytes} peak_B={Peak()}");
        }
    }
}

/// <summary>整日压测的整点工作，独立于十个演化插件。</summary>
/// <param name="lastFrame">可选的末帧通知，不向执行帧传回外部任务。</param>
[Plugin("checkpoints")]
internal sealed class Checkpoints(TaskCompletionSource? lastFrame = null) : IAvlsPlugin
{
    /// <summary>只允许外部通过未来工作入口安排动作。</summary>
    /// <param name="builder">诊断插件声明作用域。</param>
    public void Declare(PluginBuilder builder)
    {
        builder.Transaction<Empty, VoidResult>("mark", "整点检查", Access.Schedule, false, true, null,
            (ctx, _) =>
            {
                if (ctx.Now == TimeSpan.FromDays(1)) lastFrame?.TrySetResult();
                return default;
            }, false);
        builder.Grant("mark", "probe", Access.Schedule);
    }
}

/// <summary>为自动加速负载产生一次精确的一分钟单调时钟通知，不使用墙钟控制模拟。</summary>
internal sealed class MinuteSource : TimeProvider
{
    private long _stamp;
    private Action? _pulse;

    /// <summary>时间戳直接采用 TimeSpan 刻度。</summary>
    public override long TimestampFrequency => TimeSpan.TicksPerSecond;

    /// <summary>取得当前基准时间。</summary>
    /// <returns>自启动以来经过的单调刻度。</returns>
    public override long GetTimestamp() => Volatile.Read(ref _stamp);

    /// <summary>接收唯一的默认周期计时器注册，通知由夹具显式触发。</summary>
    /// <param name="callback">框架计时器回调。</param>
    /// <param name="state">原样转交的计时器状态。</param>
    /// <param name="dueTime">固定为一分钟。</param>
    /// <param name="period">固定为一分钟。</param>
    /// <returns>不产生实际唤醒的可释放句柄。</returns>
    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        Program.Check(_pulse is null && dueTime == TimeSpan.FromMinutes(1) && dueTime == period, "周期配置不符");
        _pulse = () => callback(state);
        return System.CreateTimer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
    }

    internal void Pulse()
    {
        Volatile.Write(ref _stamp, TimeSpan.TicksPerMinute);
        (_pulse ?? throw new InvalidOperationException("计时器尚未注册"))();
    }
}

/// <summary>三个模型的只读计数探针，采样值绝不反馈给模型计算。</summary>
[Plugin("thresholds")]
internal sealed class ThresholdMeter : IAvlsPlugin
{
    internal int Candidates { get; private set; }
    internal int Actions { get; private set; }

    /// <summary>登记三个十阈值模型，两个同速、一个双速，产生同刻和竞争边界。</summary>
    /// <param name="builder">该实例的声明收集器。</param>
    public void Declare(PluginBuilder builder)
    {
        builder.Transaction<Empty, VoidResult>("cross", "记录交叉", Access.Predict, false, false, null,
            (_, _) => { Actions++; return default; }, false);
        for (int i = 0; i < 3; i++)
        {
            int speed = i == 1 ? 2 : 1;
            var state = StateRef.Define($"model_{i}", 0d);
            builder.RegisterState(state);
            var rules = builder.Model(state, (_, initial) =>
                new ProbeModel(initial, speed, () => Candidates++));
            for (int threshold = 10; threshold <= 100; threshold += 10)
                rules.OnCrossAbove(threshold, "cross");
        }
    }

    private sealed class ProbeModel(double initial, int speed, Action observe) : IIntervalModel
    {
        /// <summary>按固定正速率进行精确整秒积分。</summary>
        /// <param name="elapsed">当前模型基线后的时长。</param>
        /// <returns>该时刻的状态值。</returns>
        public double At(TimeSpan elapsed) => initial + speed * elapsed.TotalSeconds;

        /// <summary>记录真正返回的候选数，重复规划时同一将来交叉可重复计入。</summary>
        /// <param name="threshold">十的整数倍。</param>
        /// <param name="above">夹具只采用上穿。</param>
        /// <param name="limit">本轮上界时长。</param>
        /// <returns>上界以内首次上穿时长，未发生则为空。</returns>
        public TimeSpan? FirstCrossing(double threshold, bool above, TimeSpan limit)
        {
            if (!above || threshold <= initial || At(limit) < threshold) return null;
            observe();
            return TimeSpan.FromSeconds((threshold - initial) / speed);
        }
    }
}
