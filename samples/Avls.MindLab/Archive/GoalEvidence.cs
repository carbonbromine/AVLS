// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：在个人视野内判断具体条件，冻结受信诊断并用自然语言说明收益、差距与不确定性。
// ============================================================================

using System.Globalization;
using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    // 已进入注意、未撤回且仍在期内的同一版证据允许复用。未见的新版本只使旧判断失去依据。
    private GoalReading[] ReadCriteria(PluginTransactionContext ctx, PersonalGoal[] goals, long now, ref long end)
    {
        if (_criteria.Length == 0) return [];
        var prior = ctx.States.Get(_valuation).Readings;
        var result = new List<GoalReading>();
        foreach (var c in _criteria)
        {
            string need = c.Rule.Need;
            var trace = ctx.States.Get(_lanes[c.Lane].Slot);
            if (trace.Shown < 0 || trace.Until <= now || trace.Value is not { } value)
            {
                result.Add(new(need, "Unknown", null, null, 0, 0, ""));
                continue;
            }

            end = Math.Min(end, trace.Until);
            long gap = c.Remaining(value);
            string state = gap == 0 ? "Met" : "Short";
            string? previous = prior.SingleOrDefault(r => r.Need == need)?.State;
            string transition = (previous, state) switch
            {
                ("Short", "Met") => "Reached",
                // 结果交付时新现值可能还没有进入注意。迟一轮确认也需要告诉本人，但不会再奖励一次。
                ("Unknown" or null, "Met") => "Confirmed",
                ("Met", "Short") => "Reopened",
                ("Unknown", "Short") when goals.Any(g => g.Need == need && g.Status == "Unverified") => "Reopened",
                _ => ""
            };
            result.Add(new(need, state, value, gap, trace.Version, trace.Until, transition));
        }
        return [.. result];
    }

    private static string Quantity(GoalCriterion rule, long amount)
    {
        decimal value = amount;
        for (int i = 0; i < rule.Decimals; i++) value /= 10m;
        return value.ToString("0.######", CultureInfo.InvariantCulture) + rule.Unit;
    }

    // 可感知的个人结算可随反馈成为记忆。只陈述原来那一次的差额，不暗示这就是现在的数量。
    private string ReceiptWords(Outcome outcome)
    {
        if (outcome.Return is not { } proof) return "";
        var c = DirectCriterion(outcome.Lane, outcome.Option)!;
        long delta = proof.Delta;
        string effect = delta == 0 ? "没有变化" : (delta > 0 ? "增加了" : "减少了") + Quantity(c.Rule, Math.Abs(delta));
        return $"那次{c.Rule.Label}{effect}。";
    }

    // 只有当前关注的目标、实际转折或刚得到的反馈值得专门提及。所有数值都来自本人可见的计量。
    private string ExplainValue(ValueMoment evaluation, PersonalGoal? focus, Approach? choice)
    {
        if (evaluation.Readings.Length == 0) return "";
        var words = new System.Text.StringBuilder();
        if (evaluation.Received is { } outcome)
        {
            if (outcome.Surprise >= 10) words.Append("这次比我想的更有收获。");
            if (outcome.Surprise <= -10) words.Append("这次的收获没有达到我的预期。");
            if (outcome.EffortTicks is >= TimeSpan.TicksPerMinute)
                words.Append(FormattableString.Invariant($"那次实际投入了约{outcome.EffortTicks.Value / (decimal)TimeSpan.TicksPerMinute:0.#}分钟。"));
        }
        foreach (var reading in evaluation.Readings)
        {
            bool active = reading.Need == focus?.Need;
            if (!active && reading.Transition.Length == 0 && evaluation.Received?.Need != reading.Need) continue;
            var rule = _criteria.Single(c => c.Rule.Need == reading.Need).Rule;
            string aim = rule.Label + (rule.Target > rule.Baseline ? "至少" : "至多") + Quantity(rule, rule.Target);
            if (reading.Value is not { } amount)
            {
                words.Append($"关于“{aim}”，我还没有把握判断现在是否达标。");
                continue;
            }

            string have = $"按我看到的，{rule.Label}是{Quantity(rule, amount)}。";
            if (reading.State == "Met")
                words.Append(have).Append($"“{aim}”这个目标已经达到了。");
            else
            {
                if (reading.Transition == "Reopened") words.Append("原先达到的目标现在又有了差距。");
                words.Append(have).Append($"离“{aim}”还差{Quantity(rule, reading.Remaining!.Value)}。");
            }
            if (!active) continue;
            // 本人也许另有计划。照样可以看见两种办法的预计效果，不能只给出系统偏好的那一句。
            // 只用本轮可辨认的短语和已掌握的量，不把诊断分数、对象键或未获知的真实值写进叙述。
            var comparisons = evaluation.Choices.Where(q => q.Need == reading.Need)
                .OrderByDescending(q => q == choice?.Value).ThenByDescending(q => q.Net)
                .ThenBy(q => q.Phrase, StringComparer.Ordinal).Take(2);
            foreach (var item in comparisons)
            {
                words.Append('“').Append(item.Phrase).Append('”');
                if (item.Samples > 0) words.Append("按亲身经历看，");
                if (item.Delta is not { } delta) words.Append("效果还不清楚");
                else if (delta == 0) words.Append("可能没有变化");
                else words.Append("可能让").Append(rule.Label).Append(delta > 0 ? "增加" : "减少")
                    .Append(Quantity(rule, Math.Abs(delta)));
                if (item.BudgetedDelta is { } planned)
                    words.Append("，做打算时先按").Append(planned > 0 ? "增加" : "减少")
                        .Append(Quantity(rule, Math.Abs(planned))).Append("来算，最后还得看实际结果");
                if (item.EffortTicks is >= TimeSpan.TicksPerMinute)
                    words.Append(FormattableString.Invariant($"，一次估计要用约{item.EffortTicks.Value / (decimal)TimeSpan.TicksPerMinute:0.#}分钟"));
                if (item.Risk >= 5) words.Append("，过去的效果和预期有些出入");
                words.Append('。');
            }
            if (choice?.Value is { } forecast)
            {
                if (forecast.Repetitions > 1)
                    words.Append(FormattableString.Invariant($"若选“{forecast.Phrase}”，估计还得成功约{forecast.Repetitions}次，每次都要看实际情况。"));
                else if (forecast.Repetitions == 1) words.Append($"顺利的话，“{forecast.Phrase}”再做一次可能就够了。");
            }
        }
        return words.ToString();
    }
}
