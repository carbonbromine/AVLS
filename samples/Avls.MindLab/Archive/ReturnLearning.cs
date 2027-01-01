// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：分别估计成功后会有什么变化、要付出多少投入以及以往的偏差。完成概率仍由原经验维护。
// ============================================================================

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    // 同一做法和对象的最后一种可比较条件。无结算的成功不能重置这段经验的年龄。
    private sealed record YieldMemory(ActionEstimate? Terms, long Delta, long? Effort, int Samples, int Risk, long At);
    private sealed record PredictionOfReturn(long? Delta, long? Effort, int Samples, int Risk);

    private PredictionOfReturn PredictReturn(YieldMemory? prior, ActionEstimate? terms, long now)
    {
        long life = _profile.Planning!.MemoryDays * TimeSpan.TicksPerDay;
        if (prior is null || now - prior.At >= life || terms is not null && terms != prior.Terms)
            return new(terms?.Delta, terms?.EffortTicks, 0, 0);

        // 重读不算再练习。可靠的新条件优先，同条件的旧偏差随时间线性回到当前报价。
        // 从实测值出发，只扣掉确实随时间消退的整单位。若先算剩余权重再截断，
        // 即便只过一刻度，零收益也可能立即跳回预告的一整单位，尤其会误判二值感觉。
        long age = Math.Max(0, now - prior.At);
        long? Estimate(long? known, long? quoted) => (known, quoted) switch
        {
            (null, _) => quoted,
            (_, null) => known,
            ({ } k, { } q) => (long)(k + ((Int128)q - k) * age / life)
        };
        return new(Estimate(prior.Delta, terms?.Delta), Estimate(prior.Effort, terms?.EffortTicks),
            prior.Samples, prior.Risk - (int)((Int128)prior.Risk * age / life));
    }

    // 向最新样本移动一半。遇到最小单位的差距仍能修正，不把一次落空永久保留成微小正回报。
    private static long? Adjust(long? expected, long? observed)
    {
        if (observed is not { } actual) return expected;
        if (expected is not { } initial) return actual;
        return (long)(actual + ((Int128)initial - actual) / 2);
    }

    private sealed record Attribution(YieldMemory Memory, ReturnObservation Report, int Benefit, bool Advanced);

    // 用决定时的条件算预期偏差。领取反馈可能在数日以后，不能把今天的新条件倒填到当时。
    private Attribution? Attribute(Inner state, Outcome result, long now, NeedLevel[] before)
    {
        if (result.Return is not { } proof || (result.Origin?.Moment ?? state.Last) is not { } last || state.Intentions is not { } intentions)
            return null;
        var c = DirectCriterion(result.Lane, result.Option)!;
        var past = FindLesson(intentions, result.Step, last.At)?.Yield;
        var estimate = PredictReturn(past, result.Quote, last.At);
        long? actualTime = proof.Change.EffortTicks;
        int surprise = estimate.Delta is { } d ? c.Percent((Int128)proof.Delta - d) : 0;
        int risk = (estimate.Risk + Math.Abs(surprise)) / 2;
        // 第一次实际观察取代单纯的预告，之后相同条件的观察才共同修正估计。
        long learned = estimate.Samples == 0 ? proof.Delta : Adjust(estimate.Delta, proof.Delta)!.Value;
        long? effort = estimate.Samples == 0 ? actualTime : Adjust(estimate.Effort, actualTime);
        var memory = new YieldMemory(result.Quote, learned, effort, Math.Min(255, estimate.Samples + 1), risk, now);

        // 对比本次实际跨过的区间，按端点分别取整。小额多次和一次等额的效益一致，越过目标没有额外奖赏。
        int pressure = before[c.Need].Internal;
        int difference = c.Potential(proof.After) - c.Potential(proof.Change.Before);
        int relief = Math.Clamp(difference, pressure - 100, pressure);
        var report = new ReturnObservation(c.Rule.Need, last.Turn, proof.Version, estimate.Delta, proof.Delta,
            actualTime, relief, surprise, learned, effort);
        long progress = c.Remaining(proof.Change.Before) - c.Remaining(proof.After);
        return new(memory, report, c.Percent((Int128)progress * c.Direction), progress > 0);
    }

    // 收益、成本和可靠性可分别变化。只把剩余缺口以内的效益带入排序，不能无限追逐超过目标的单笔数量。
    private static int EffortCost(Criterion c, long? effort)
    {
        if (effort is not { } ticks) return 0;
        return (int)(ticks * c.Rule.TimeWeight / (ticks + 30 * TimeSpan.TicksPerMinute));
    }

    private ActionValue Evaluate(Criterion c, Grounding item, GoalReading reading, Lesson? lesson,
        int confidence, long now, ReflectionMoment? reflection)
    {
        var expected = PredictReturn(lesson?.Yield, item.Option.Estimate, now);
        int benefit = 0, risk = expected.Risk / 2;
        long? budgeted = null;
        long? repetitions = null;
        if (reading.Remaining is { } gap && expected.Delta is { } amount)
        {
            long toward = amount * c.Direction;
            long useful = Math.Min(gap, toward);
            benefit = c.Percent((Int128)useful * c.Direction);
            // 个人过去容易把同类收益估高时，在新安排里留出余地。具体做法本身已经有计量经验，
            // 则更多地信任这份直接证据。不能把近似相同的短缺同时计作收益折扣和第二笔风险。
            int reserve = (reflection?.Adjustment(Shortfall, c.Rule.Need) ?? 0) / (1 + expected.Samples);
            if (reserve > 0 && toward > 0 && gap > 0)
            {
                long planned = toward - (long)((Int128)toward * reserve / 100);
                if (planned < toward)
                {
                    budgeted = planned * c.Direction;
                    int covered = c.Percent((Int128)Math.Min(gap, planned) * c.Direction);
                    risk = Math.Max(risk, (benefit - covered) * confidence / 100);
                    toward = planned;
                }
            }
            if (toward > 0 && (item.Option.Repeatable || toward >= gap))
                repetitions = gap == 0 ? 0 : 1 + (gap - 1) / toward;
        }
        int cost = EffortCost(c, Budget(expected.Effort, reflection));
        int net = benefit * confidence / 100 - cost - risk;
        return new(c.Rule.Need, item.Option.Phrase, expected.Delta, expected.Effort, expected.Samples,
            confidence, benefit, cost, risk, net, repetitions) { BudgetedDelta = budgeted };
    }
}
