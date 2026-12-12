// ============================================================================
// 模块分层：Sample - 成对对照实验（Avls.Daybook）
// 文件职责：每个种子重建两次独立街区，固定选择继续工作，仅切换虚构病程，比较相同九次录入和九次核对。
// ============================================================================

using Avls.Decisions;
using Avls.LifeModel;
using Avls.Town;

namespace Avls.Daybook;

internal static class Comparison
{
    // 固定行为用于隔离能力与注意力的影响。它不参与正常模拟，不能把结果解读为模型选择频率。
    private sealed class KeepWorking : IPolicy
    {
        /// <summary>每次在真实机会中重新选择工作，不越过中断或预设核对结果。</summary>
        /// <param name="view">本人观察。</param>
        /// <param name="cancellationToken">实验取消令牌。</param>
        /// <returns>一项明确标注来源的对照动作。</returns>
        public ValueTask<Proposal> ChooseAsync(Perspective view, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var work = view.Offers.Single(o => o.Purpose == "work");
            return ValueTask.FromResult(new Proposal(new(work.Act), "control"));
        }
    }

    private sealed record Trial(int Errors, int Streak, long? First, long Dry);

    internal static async Task RunAsync(int seed, int count, CancellationToken ct)
    {
        if (count is < 1 or > 500 || (long)seed + count - 1 > int.MaxValue)
            throw new ArgumentException("对照种子数须为一至五百，且最后一个种子不能超出整数范围。");
        List<Trial> active = [], healthy = [];
        int more = 0, less = 0;
        for (int n = 0; n < count; n++)
        {
            var scene = Scenario.Office(seed + n);
            var baseline = scene with { People = [scene.People[0] with { Growth = 0 }] };
            var first = await ObserveAsync(scene, ct);
            var second = await ObserveAsync(baseline, ct);
            active.Add(first);
            healthy.Add(second);
            if (first.Errors > second.Errors) more++;
            if (first.Errors < second.Errors) less++;
        }
        Console.WriteLine($"种子 {seed} 至 {seed + (count - 1)}，每对固定工作 54 分钟，只有增长速率不同。");
        Report("有负担", active);
        Report("健康组", healthy);
        Console.WriteLine($"成对比较 · 错误增多 {more} 组，相同 {count - more - less} 组，减少 {less} 组");
    }

    private static async Task<Trial> ObserveAsync(Scenario scene, CancellationToken ct)
    {
        await using var town = await TownSession.StartAsync(scene);
        await town.RunUntilAsync(town.Now + TimeSpan.FromMinutes(54), new KeepWorking(), ct);
        var job = town.Job("lin");
        if (job.Checked != 9 || job.Entered != 9)
            throw new InvalidOperationException("对照中未完成同等工作量，不能比较。");
        var views = town.Memories("lin");
        var mistakes = views.Where(m => m.Event == "mistake").ToArray();
        bool repeated = town.Frames.SelectMany(f => f.View.Observations)
            .Concat(town.Observe("lin")?.Observations ?? [])
            .Any(o => o.Signal is { Kind: "mistake", Value: >= 2 });
        return new(job.Errors, repeated ? 1 : 0, mistakes.FirstOrDefault()?.At, views.First(m => m.Event == "dry").At);
    }

    private static void Report(string label, List<Trial> runs)
    {
        var times = runs.Where(t => t.First.HasValue).Select(t => t.First.GetValueOrDefault()).ToArray();
        string range = times.Length == 0 ? "无" : $"{Output.Time(times.Min())} 至 {Output.Time(times.Max())}";
        Console.WriteLine($"{label} · 错行 {runs.Sum(t => t.Errors)}/{runs.Count * 9} · 连错至少两行 {runs.Sum(t => t.Streak)} 组 · " +
            $"没有错行 {runs.Count - times.Length} 组 · 最早一次检出范围 {range} · 首次口渴 {Output.Time(runs[0].Dry)}");
    }
}
