// ============================================================================
// 模块分层：Test / Mind 离线验收（全局命名空间）
// 文件职责：汇总 S、R、T、A 四组断言，运行 A01–A13 对照与复放，将诊断基准隔离在测试之后。
// ============================================================================

using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Encodings.Web;
using System.Text.Json;

/// <summary>命令行宿主，先输出可重放的数据，再单独计量运行成本。</summary>
internal static partial class Program
{
    // 与集成程序采用相同的列和顺序，以便联合发布且不遗漏失败项。
    private sealed record CheckResult(string Id, bool Passed, string Detail);
    // 批次时间和分配量均归一化到单日，按配置名关联输入，不作为正确性判据。
    private sealed record Measurement(string Name, int Batch, int Days, double MillisecondsPerDay, long BytesPerDay);

    // 第一个参数指定结果目录，第二个可选参数指定报告模板。失败时返回非零状态码。
    private static int Main(string[] args)
    {
        var dir = args.FirstOrDefault() ?? "results";
        Directory.CreateDirectory(dir);
        var options = new JsonSerializerOptions
        {
            IncludeFields = true, WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        };
        void Save(string name, object item) =>
            File.WriteAllText(Path.Combine(dir, name + ".json"), JsonSerializer.Serialize(item, options));
        // 1. 本轮独占断言集合，失败时仍落盘全部已完成场景。计时必须在成功之后才开始。
        var checks = new List<CheckResult>();
        var days = SimulationCases.Run((id, passed, detail) => checks.Add(new(id, passed, detail)));
        Save("days", days);
        Save("checks", checks);
        foreach (var row in checks.Where(c => !c.Passed)) Console.Error.WriteLine($"{row.Id} {row.Detail}");
        Console.WriteLine($"Simulation {checks.Count(c => c.Passed)}/{checks.Count}");
        foreach (var row in days)
            Console.WriteLine($"{row.Config.Name} {row.Totals.Raw} → {row.Totals.Delivered} → {row.Totals.Starts}");
        if (checks.Any(c => !c.Passed)) return 1;

        // 2. 报告时间只供核对环境。模拟已经结束，墙钟读数不会进入角色状态。
        var host = new
        {
            Runtime = RuntimeInformation.FrameworkDescription,
            OS = RuntimeInformation.OSDescription,
            Arch = RuntimeInformation.ProcessArchitecture.ToString(),
            TieredCompilation = Environment.GetEnvironmentVariable("DOTNET_TieredCompilation") ?? "runtime default",
            Environment.ProcessorCount,
            RecordedUtc = DateTime.UtcNow
        };
        var measures = Measure(days[..3].Select(day => day.Config).ToArray());
        Save("bench", new { Host = host, Measurements = measures });
        if (args.Length > 1) Publish(dir, args[1], days, measures, host, checks);
        return 0;
    }

    // 同一线程交替测量不同配置，按批求均值，并排除事件带构造与报告序列化。
    private static Measurement[] Measure(Scenario[] scenarios)
    {
        // 1. 预热所有路径以避免把首次装配开销算给第一组。
        var tests = scenarios.Select(s => new Day(s)).ToArray();
        foreach (var test in tests) for (int i = 0; i < 24; i++) test.Run(false);
        const int count = 80;
        var rows = new List<Measurement>();
        // 2. 按批轮转首个情境，仅在同一调用线程计算分配增量。
        for (int i = 0; i < 15; i++)
        for (int j = 0; j < tests.Length; j++)
        {
            int index = (i + j) % tests.Length;
            var test = tests[index];
            long alloc = GC.GetAllocatedBytesForCurrentThread();
            long start = Stopwatch.GetTimestamp();
            for (int k = 0; k < count; k++) test.Run(false);
            double duration = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            long bytes = GC.GetAllocatedBytesForCurrentThread() - alloc;
            rows.Add(new(scenarios[index].Name, i + 1, count, duration / count, bytes / count));
        }
        return rows.ToArray();
    }
}

/// <summary>运行与控制台和 xUnit 共用的离线认知验收，返回可复核的完整模拟日记录。</summary>
/// <remarks>每轮独立创建场景和问题集合。外部仅接收断言，不持有角色实例，不负责推进时钟。</remarks>
public static class SimulationCases
{
    /// <summary>依次核对感知、路线、调度、十一组模拟日、重复回放和参数组合。</summary>
    /// <param name="check">按编号、成功标记和观测详情接收断言的非空回调。</param>
    /// <returns>按固定情境顺序排列的独立运行结果，供报告发布和回放比较。</returns>
    /// <exception cref="ArgumentNullException">未提供结果接收器。</exception>
    /// <exception cref="InvalidOperationException">日程登记或输入投递异常，或到日终仍存在积压与过期。</exception>
    public static DayResult[] Run(Action<string, bool, string> check)
    {
        ArgumentNullException.ThrowIfNull(check);
        // 1. 组内异常使用独立失败行保存，后续各组继续验收。
        void Suite(string name, Action<Action<string, bool, string>> run)
        {
            try { run(check); }
            catch (Exception e) { check(name, false, e.ToString()); }
        }

        Suite("感知", PerceptionCases.Run);
        Suite("规划", RouteCases.Run);
        Suite("时间与主动性", RuntimeCases.Run);

        // 2. 预期启动数独立于被测策略。实际记录完整调用次数和漏提情况。
        Scenario[] scenarios =
        [
            new("每条普通变化都规划", Screen: false),
            new("按需 · 默认"),
            new("背景采样 ×12", Rate: 120),
            new("门槛 45", Threshold: 45),
            new("门槛 75", Threshold: 75),
            new("门槛 90", Threshold: 90),
            new("风扇失联", Fan: "Lost"),
            new("回顾推迟至 240 分钟", Interval: 240),
            new("安静日", Quiet: true),
            new("安静日关闭回顾", Quiet: true, Interval: 0),
            new("默认关闭回顾", Interval: 0)
        ];
        var days = scenarios.Select(s => new Day(s).Run(true)).ToArray();
        int[] turns = [104, 23, 23, 32, 14, 5, 22, 22, 4, 2, 21];
        for (int i = 0; i < days.Length; i++)
        {
            var t = days[i].Totals;
            check($"A{i + 1:00}", t.Starts == turns[i] && t.Failed == 0 && t.Calls == t.Starts &&
                t.Missed == (i == 4 ? 1 : i == 5 ? 2 : 0),
                $"{scenarios[i].Name}，启动 {t.Starts}，包调用 {t.Calls}，漏提 {t.Missed}/{t.Marked}，未解决 {t.Failed}。");
        }
        // 3. 同一条件下逐行比较时刻、状态与唤醒，再执行全部参数组合。
        var replay = new Day(scenarios[1]).Run(true);
        check("A12", days[1].Trace.SequenceEqual(replay.Trace), $"相同初始状态重放，逐条比较 {replay.Trace.Count} 条日志。");
        Suite("全组合", Sweep);
        return days;
    }

    // 各维度做笛卡尔积，在规划器之外根据固定事件带核算应触发数量。
    private static void Sweep(Action<string, bool, string> check)
    {
        int total = 0;
        List<string> mismatches = [];
        foreach (bool quiet in new[] { false, true })
        foreach (int rate in new[] { 1, 10, 120 })
        foreach (int gate in new[] { 45, 60, 75, 90 })
        foreach (string fan in new[] { "Stopped", "Fast", "Lost" })
        foreach (int interval in new[] { 0, 30, 120, 240 })
        {
            // 1. 回放时关闭轨迹以验证诊断开关不影响决策。
            var config = new Scenario("矩阵", gate, rate, interval, quiet, fan);
            var r = new Day(config).Run(false).Totals;
            // 2. 根据场景标签和阈值推导计数，避免复制生产筛选器的内部实现。
            int auto = interval == 0 ? 0 : interval == 240 ? 1 : 2;
            int regular = quiet ? 0 : (gate switch { 45 => 26, 60 => 17, 75 => 9, _ => 0 })
                + (fan == "Stopped" && gate <= 74 ? 1 : 0);
            int misses = quiet ? 0 : (fan == "Stopped" && gate > 74 ? 1 : 0) + (gate > 78 ? 1 : 0);
            total++;
            if (r.Raw != (quiet ? 0 : 96 * rate + 18) || r.Delivered != (quiet ? 0 : 103)
                || r.Protected != (quiet ? 0 : 2) || r.Scored != (quiet ? 0 : fan == "Stopped" ? 99 : 98)
                || r.External != regular || r.Autonomous != auto || r.Missed != misses
                || r.Due != (quiet ? 2 : 3) || r.Failed != 0 || r.Calls != r.Starts
                || r.Starts != regular + r.Due + auto) mismatches.Add(config.ToString());
        }
        check("A13", total == 288 && mismatches.Count == 0,
            $"2 种环境 × 3 档读数 × 4 档门槛 × 3 种风扇状态 × 4 档回顾，共 {total} 组，偏差 {mismatches.Count}。"
            + string.Join(" / ", mismatches.Take(2)));
    }
}
