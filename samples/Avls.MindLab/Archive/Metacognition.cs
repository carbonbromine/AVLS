// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：从独立经历估计主观偏差、复查调整是否合适，生成下一次思考可采用的有界策略。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    // 以同类独立事件为单位。接近当前的感受、近期发生、较少被新经验覆盖的证据权重较大。
    // 分母另加两份中性先验。相反的结果会抵消，过往调整经常更差时还要降低迁移幅度。
    // 累积的始终是原估计误差，不能拿应用过的修正反复累加。
    private static ReflectionFinding WeighSelf(ReflectionPolicy policy, ReflectionSample[] events, string context, long now)
    {
        string aspect = events[0].Aspect;
        long life = policy.MemoryDays * TimeSpan.TicksPerDay;
        int mass = 0, usable = 0, error = 0, similar = 0, better = 0, worse = 0, support = 0, contrary = 0;
        for (int i = 0; i < events.Length; i++)
        {
            var e = events[i];
            bool alike = e.Context == context;
            if (alike) similar++;
            int fresh = (int)((life - (now - e.At)) * 100 / life);
            int weight = fresh * (alike ? 4 : 2) / (4 + events.Length - i - 1);
            if (weight > 0) usable++;
            mass += weight;
            int raw = e.Observed - e.Baseline;
            error += weight * raw;
            int distance = Math.Abs(e.Observed - e.Prediction) - Math.Abs(raw);
            if (distance < 0) { better++; support += weight; }
            if (distance > 0) { worse++; contrary += weight; }
        }
        int adjustment = 0;
        if (usable >= policy.MinimumSamples)
        {
            int gain = policy.Adaptation * (200 + support) / (200 + Math.Max(support, contrary));
            int correction = error * gain / (100 * (mass + 200));
            adjustment = aspect is Completion or TimedCompletion
                ? Math.Clamp(correction, -20, 20) : Math.Clamp(correction, 0, 60);
        }
        return new(aspect, events.Length, similar, mass == 0 ? 0 : error / mass, better, worse, adjustment, events[0].Yield?.Need);
    }

    // 这里只读取早于本次选择的经历。预测、撤窗和无须表态的本地检查都不算新经历。
    private ReflectionMoment? ReflectOnSelf(PluginReadContext ctx, long turn, string context, bool watching)
    {
        if (_profile.Reflection is not { } policy) return null;
        long now = ctx.Now.Ticks;
        var samples = ActiveEvidence(ctx, now);
        var findings = samples.GroupBy(s => (s.Aspect, s.Yield?.Need))
            .OrderBy(g => g.Key.Aspect, StringComparer.Ordinal).ThenBy(g => g.Key.Need, StringComparer.Ordinal)
            .Select(group => WeighSelf(policy, group.ToArray(), context, now)).ToArray();
        int Change(string aspect) => findings.FirstOrDefault(f => f.Aspect == aspect)?.Adjustment ?? 0;
        int reserve = Change(Overrun);
        int earlier = Change(Lapse);
        int caution = Change(RoundTrip) / 3;
        int doubts = Math.Max(0, -Math.Min(Change(Completion), Change(TimedCompletion)));
        int urgency = Math.Min(50, Math.Max(doubts * 2, Math.Max(reserve, earlier)));
        int review = Math.Max(1, (_profile.Planning!.ReviewMinutes * (100 - urgency) + 99) / 100);
        string voice = policy.Adaptation == 0 ? "" :
            ReconsiderSelf(ctx.States.Get(_mirror).Used, findings, samples, now);
        return new(turn, now, watching, context, findings, review, reserve, caution, earlier, voice);
    }

    // 第一次发现、方向翻转、有了验证依据或隔了一阵才重新提起。反证允许本人修正原来的印象。
    // 只说自己的感觉及应对办法，不能暴露未唤回的事务、分值、身份或任何新的动作口令。
    private static string ReconsiderSelf(ReflectionMoment? prior, ReflectionFinding[] findings,
        ReflectionSample[] samples, long now)
    {
        int Before(ReflectionFinding f) => prior?.Adjustment(f.Aspect, f.Need) ?? 0;
        ReflectionFinding? Earlier(ReflectionFinding f) => prior?.Findings
            .SingleOrDefault(p => p.Aspect == f.Aspect && p.Need == f.Need);
        bool Validated(ReflectionFinding f) => f.Improved >= 2 && f.Improved > f.Worsened;
        bool Doubtful(ReflectionFinding f) => f.Worsened >= 2 && f.Worsened > f.Improved;
        bool Mention(ReflectionFinding f)
        {
            if (Math.Abs(f.Adjustment) < 4) return false;
            if (prior is null || now - prior.At >= RecentLife || Earlier(f) is not { } old) return true;
            // 单纯的情绪起落可以影响策略力度，不能把没经历过的新事件说成又一次验证。
            return old.Adjustment == 0 || Math.Sign(old.Adjustment) != Math.Sign(f.Adjustment) ||
                Math.Abs(old.Adjustment) < 4 && f.Samples > old.Samples ||
                Validated(f) && !Validated(old) && f.Improved > old.Improved ||
                Doubtful(f) && !Doubtful(old) && f.Worsened > old.Worsened;
        }
        bool NowValidated(ReflectionFinding f) => Validated(f) && Earlier(f) is { } old && !Validated(old);
        // 两类把握分别积累、分别生效。只有两边本轮都要表达同向的新印象时才合说，
        // 一边已有反证或刚验证了调整效果时，保留各自的含义，不能用一句笼统的自信盖过去。
        var candidates = findings.Where(Mention).OrderByDescending(f => Math.Abs(f.Adjustment))
            .ThenBy(f => f.Aspect, StringComparer.Ordinal).ToArray();
        var shared = candidates.Where(f => f.Aspect is Completion or TimedCompletion &&
            !Doubtful(f) && !NowValidated(f)).ToArray();
        bool together = shared.Length == 2 && Math.Sign(shared[0].Adjustment) == Math.Sign(shared[1].Adjustment);
        string Describe(ReflectionFinding f)
        {
            if (Doubtful(f))
                return f.Aspect switch
                {
                    Overrun => "我给自己留的余量有几次偏多了，这回稍微收一点。",
                    RoundTrip => "我担心自己搁下就会折返，可有几次确实做了别的事。先别太早下结论。",
                    Lapse => "我怕自己又忘记，但也有几次没费力就想起了。还得看看。",
                    Shortfall => "有几次我把收获往少了算，反而比原先估得更偏。下回少打点折。",
                    _ => "有几次我重新掂量能不能做完，却估得更偏了。以前的经验未必总适用。"
                };
            if (NowValidated(f))
                return f.Aspect switch
                {
                    Overrun => "给自己多留些时间后，有几次估得更接近实际了。",
                    RoundTrip => "上次我担心自己会搁下又折返，后来确实有过这样的情况。",
                    Lapse => "我原先担心隔久了会忘，后来确实又有过要靠线索才想起的时候。",
                    Shortfall => "把预期收获往少了算，有几次反倒离实际更近。",
                    _ => "我重新掂量能不能做完，后来有几次确实估得更准了。"
                };
            if (together && f.Aspect is Completion or TimedCompletion)
                return f.Adjustment < 0
                    ? "不管事先能不能估出要花多久，我好像都高估了自己做完的把握。先试一步再往下排。"
                    : "有些事明明能做完，我起先却都没什么把握。下次也许可以多信自己一点。";
            string scope = f.Aspect == TimedCompletion ? "要花时间的事" : "说不准要花多久的事";
            return f.Aspect switch
            {
                Shortfall => "做成了也未必有我预想的那么多收获。我想把这类事的回报估得保守些。",
                Overrun => "回想起来，有些事从开始到做完比我预计的久。排接下来的事时，我想多留点空当。",
                RoundTrip => "我有时搁下手里的事，别的还没动手就又接了回来。下次换事做前，先想想值不值得。",
                Lapse => "之前有搁下的事，我得靠点线索才想得起来。下次还是早点回想一下。",
                _ when f.Adjustment < 0 => $"回头看，{scope}我有点高估了自己的把握。我想先试一小步，再看后面。",
                _ => $"回头看，{scope}我可能低估了自己的把握。这样的事也许可以更有信心些。"
            };
        }
        var words = candidates.Select(Describe).Distinct(StringComparer.Ordinal).Take(2).ToArray();
        if (words.Length > 0) return string.Concat(words);
        if (prior is not null && findings.Any(f => Math.Abs(Before(f)) >= 4 && Math.Abs(f.Adjustment) < 4 &&
            f.Worsened > Earlier(f)?.Worsened && samples.Any(s => s.Aspect == f.Aspect && s.Yield?.Need == f.Need && s.At >= prior.At)))
            return "最近也碰到和先前印象不一样的情况，那点经验还得再看看。";
        return "";
    }

    // 这是排日程时预计占用的时间。实际倒计时、有效投入、可接回截止与提供方报价始终使用原值。
    private static long? Budget(long? effort, ReflectionMoment? reflection) =>
        effort is { } ticks ? End(ticks, Allowance(ticks, reflection)) : null;

    private static long Allowance(long effort, ReflectionMoment? reflection) =>
        reflection is { Reserve: > 0 } ? (long)((Int128)effort * reflection.Reserve / 100) : 0;
}
