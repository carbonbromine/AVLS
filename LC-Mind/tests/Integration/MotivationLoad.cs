// ============================================================================
// 模块分层：Test / 多角色回归
// 文件职责：按批并发启动独立角色，比对每个观察点和串行运行的差异，单独记录实际耗时。
// ============================================================================

using System.Diagnostics;

namespace IntegrationTests;

/// <summary>每批使用相同的实例名和局部编号，分别统计缺失、额外提案和逐步差异。</summary>
public sealed record LoadSummary(bool Passed, int Actors, int BatchWidth, int Steps, int DifferentActors,
    long Missed, long Extra, long Submissions, long Turns, long Calls, long Intents, double[] BatchMilliseconds);

public sealed partial class IntegrationCases
{
    /// <summary>每次先串行建立对照，再并发运行四批角色。耗时包括装配和释放，不用于功能判定。</summary>
    public static async Task<LoadSummary> MotivationLoadAsync()
    {
        var baseline = await MotivationAsync();
        var samples = Samples();
        var timings = new double[4];
        int differences = 0, steps = 0;
        long missed = 0, extra = 0, submitted = 0, turns = 0, calls = 0, intents = 0;
        for (int batch = 0; batch < timings.Length; batch++)
        {
            var timer = Stopwatch.StartNew();
            var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var tasks = samples.Select(s => Play(s, start.Task)).ToArray();
            start.SetResult();
            var results = await Task.WhenAll(tasks);
            timings[batch] = Math.Round(timer.Elapsed.TotalMilliseconds, 2);
            for (int i = 0; i < samples.Length; i++)
            {
                var expected = baseline.Scenarios[i];
                var actual = results[i];
                if (!actual.Steps.SequenceEqual(expected.Steps) || !actual.Checks.SequenceEqual(expected.Checks))
                    differences++;
                steps += actual.Steps.Length;
                var final = actual.Steps[^1];
                var delta = final.Submitted - expected.Steps[^1].Submitted;
                missed += Math.Max(0, -delta);
                extra += Math.Max(0, delta);
                submitted += final.Submitted;
                turns += final.Turns;
                calls += final.Calls;
                intents += actual.Steps.Count(row => row.Intent != 0);
            }
        }
        return new(baseline.Passed && differences == 0 && intents == 0,
            samples.Length * timings.Length, samples.Length, steps, differences, missed, extra, submitted,
            turns, calls, intents, timings);
    }
}
