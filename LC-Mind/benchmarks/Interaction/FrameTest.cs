// ============================================================================
// 模块分层：Test / 并发压力验收
// 文件职责：单帧统一放行全部角色，最后一名完成后结算。按原计划帧时刻统计实际截止和垃圾收集。
// ============================================================================

using System.Diagnostics;
using System.Globalization;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace IntegrationTests;

public sealed partial class IntegrationCases
{
    private static readonly long Freq = Stopwatch.Frequency;
    private static long Stamp() => Stopwatch.GetTimestamp();
    private static double Ms(long duration) => duration * 1000.0 / Freq;

    private static bool Thinking(string mode, int i, int f) => mode switch
    {
        "sense" or "aware" => false,
        "think" => true,
        "mix" => (f + i) % 10 == 0,
        "spread" => (f + i) % Hz == 0,
        "burst" => f % Hz == 0,
        _ => throw new ArgumentException("未知场景 " + mode)
    };

    private static int Frame(Actor[] actors, Task[] tasks, string mode, int f)
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        int active = 0;
        for (int i = 0; i < tasks.Length; i++)
        {
            bool think = Thinking(mode, i, f);
            tasks[i] = actors[i].Frame(gate.Task, think);
            if (think) active++;
        }
        gate.SetResult();
        Task.WhenAll(tasks).GetAwaiter().GetResult();
        return active;
    }

    private static long[] Totals(Actor[] actors, int count)
    {
        long[] totals = new long[5];
        for (int i = 0; i < count; i++)
        {
            var a = actors[i].Check();
            totals[0] += a.Seen;
            totals[1] += a.Turns;
            totals[2] += a.Calls;
            totals[3] += a.Fits;
            totals[4] += a.Risks;
        }
        return totals;
    }

    private static object Stats(long[] values)
    {
        long[] ordered = values.Order().ToArray();
        int n = ordered.Length;
        double P(double fraction) => Ms(ordered[(int)Math.Ceiling(n * fraction) - 1]);
        return new { p50 = P(.5), p95 = P(.95), p99 = P(.99), p999 = P(.999), max = P(1),
            avg = Ms(ordered.Sum()) / n, over4 = ordered.Count(v => Ms(v) > 4),
            over8 = ordered.Count(v => Ms(v) > 8), late = ordered.Count(v => v * Hz > Freq) };
    }

    private static void RunBatch(string folder, string key, string mode, Actor[] actors, int count,
        int warm, int frames, bool paced, FrameTimer timer)
    {
        using var process = Process.GetCurrentProcess();
        var tasks = new Task[count];
        for (int f = 0; f < warm; f++) Frame(actors, tasks, mode, f);
        var initial = Totals(actors, count);
        var work = new long[frames];
        var offset = new long[frames];
        var gc = new int[frames];
        var active = new int[frames];
        long mem = process.PrivateMemorySize64;
        long allocated = GC.GetTotalAllocatedBytes(true);
        var cpu = process.TotalProcessorTime;
        int g0 = GC.CollectionCount(0), g1 = GC.CollectionCount(1), g2 = GC.CollectionCount(2);
        var start = DateTimeOffset.UtcNow;
        long origin = Stamp();
        long end = origin;
        int misses = 0, peakStreak = 0, streak = 0;
        for (int f = 0; f < frames; f++)
        {
            long target = origin + f * Freq / Hz;
            if (paced) timer.Until(target);
            long began = Stamp();
            int a = GC.CollectionCount(0), b = GC.CollectionCount(1), c = GC.CollectionCount(2);
            active[f] = Frame(actors, tasks, mode, f);
            end = Stamp();
            work[f] = end - began;
            offset[f] = paced ? began - target : 0;
            gc[f] = (a != GC.CollectionCount(0) ? 1 : 0) | (b != GC.CollectionCount(1) ? 2 : 0)
                | (c != GC.CollectionCount(2) ? 4 : 0);
            bool late = paced ? end > origin + (f + 1L) * Freq / Hz : work[f] * Hz > Freq;
            if (late) { misses++; peakStreak = Math.Max(peakStreak, ++streak); }
            else streak = 0;
        }
        var gcCounts = new[] { GC.CollectionCount(0) - g0, GC.CollectionCount(1) - g1, GC.CollectionCount(2) - g2 };
        long bytes = GC.GetTotalAllocatedBytes(true) - allocated;
        var cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
        process.Refresh();
        long memoryEnd = process.PrivateMemorySize64;
        var final = Totals(actors, count);
        var deltas = final.Zip(initial, (last, prior) => last - prior).ToArray();
        int turned = active.Sum();
        Require(deltas[0] == (long)frames * count && deltas[1] == turned && deltas[2] == 2L * turned &&
                deltas[3] + deltas[4] == turned, "整批核对不符");
        var response = work.Zip(offset, (x, y) => x + y).ToArray();
        var delivered = Stats(response);
        var stamp = new { start, sdkRuntime = RuntimeInformation.FrameworkDescription, system = RuntimeInformation.OSDescription,
            cpus = Environment.ProcessorCount, serverGc = GCSettings.IsServerGC, available = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes,
            highResolutionTimer = timer.HighResolution, frequency = Freq, key, mode, count, warm, frames, paced, hz = Hz,
            elapsedMs = Ms(end - origin), cpuMs, gcCounts, mem, memoryEnd, bytes, misses, peakStreak,
            received = deltas[0], turns = deltas[1], calls = deltas[2], feasible = deltas[3], risk = deltas[4],
            checkedStates = count, work = Stats(work), delivered, workTicks = work, offsetTicks = offset,
            active, gc };
        File.WriteAllText(Path.Combine(folder, key + ".json"), JsonSerializer.Serialize(stamp));
        var sorted = response.Order().ToArray();
        double P(double pct) => Ms(sorted[(int)Math.Ceiling(pct * frames) - 1]);
        Console.WriteLine($"{key,-23} n={count,3}  p50={P(.5),6:F2} p95={P(.95),6:F2} p99={P(.99),6:F2} " +
            $"max={P(1),6:F2} missed={misses}/{frames}  GC={string.Join('/', gcCounts)}  private={memoryEnd / 1048576}MiB " +
            $"turns={turned}  alloc={bytes / 1024.0 / frames:F0}KiB/frame");
    }

    /// <summary>显式压测入口。同进程可复用角色逐档加压。每档单独保存完整原始帧记录。</summary>
    public static void Main(string[] args)
    {
        CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
        if (args.Length < 3) throw new ArgumentException("参数为 输出目录 批次名 负载:人数:预热帧:测量帧:节拍");
        string folder = Path.Combine(args[0], "runs");
        Directory.CreateDirectory(folder);
        using var timer = new FrameTimer();
        var actors = new List<Actor>();
        bool? sensors = null;
        try
        {
            int order = 0;
            foreach (string spec in args.Skip(2))
            {
                var fields = spec.Split(':');
                string mode = fields[0];
                int warm = int.Parse(fields[2]), frames = int.Parse(fields[3]);
                bool paced = fields[4] == "60";
                Require(frames >= 1 && warm >= 0 && (paced || fields[4] == "max"), "参数无效");
                sensors ??= mode == "sense";
                Require(sensors == (mode == "sense"), "基础感知使用独立装配");
                foreach (int count in fields[1].Split(',').Select(int.Parse))
                {
                    Require(count is >= 1 and <= 768, "人数越界");
                    while (actors.Count < count)
                    {
                        int size = Math.Min(6, count - actors.Count);
                        var added = Enumerable.Range(actors.Count, size).Select(i =>
                            Task.Run(() => Actor.Create(i, sensors.Value))).ToArray();
                        actors.AddRange(Task.WhenAll(added).GetAwaiter().GetResult());
                        using var process = Process.GetCurrentProcess();
                        Require(process.PrivateMemorySize64 < 3L * 1024 * 1024 * 1024, "压测进程内存达到本轮保护上限");
                    }
                    string id = $"{args[1]}-{++order:D2}-{mode}-{count}";
                    RunBatch(folder, id, mode, actors.ToArray(), count, warm, frames, paced, timer);
                }
            }
        }
        finally
        {
            foreach (var actor in actors) actor.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }
    }
}
