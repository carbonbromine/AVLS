// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：比较眼下确实想起并看清的几件事，按剩余投入和最晚时刻估计可行顺序。不会提交任何行动。
// ============================================================================

using System.Text;
using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    private PortfolioDecision? ConsiderReturns(PluginReadContext ctx, Selection selection, List<Grounding> options,
        long turn, bool watching, ReflectionMoment? reflection, ActionPulse? pulse = null)
    {
        if (selection.Thoughts is not { } ranked) return null;
        var active = ctx.States.Get(_pause).Pending;
        long now = ctx.Now.Ticks;
        var recalled = ranked.Where(t => t.Recalled).ToArray();
        var visible = recalled.Where(t =>
        {
            var task = active.Single(x => x.View.OperationKey == t.Work.OperationKey);
            return options.Contains(task.Original.Item) && options.Count(o => o.Option.Phrase == t.Work.Phrase) == 1;
        }).ToArray();
        var reminders = recalled.Where(t => t.Cue is "Due" or "Recall" or "Need" or "Schedule" || t.Work.Due <= now)
            .Select(t => t.Work.OperationKey).ToArray();
        var order = ScheduleReturns(visible, watching ? End(now, _rhythm.MinimumPause.Ticks) : now, reflection);
        var seen = visible.Select(t => t.Work.OperationKey).ToArray();
        // 单项最晚起点不代表这几件事连起来还做得完。把原顺序整体向后平移，最先用尽余量的一项决定边界。
        long? latest = null, review = null;
        if (order.Length >= 2)
        {
            long delay = order.Min(s => visible.Single(t => t.Work.OperationKey == s.OperationKey).Work.LatestStart - s.Start);
            long limit = checked(order[0].Start + delay);
            latest = limit;
            long lastChoice = limit - _rhythm.MinimumPause.Ticks;
            long warning = Math.Max(0, lastChoice) - _profile.Engagement!.Resumption!.BufferSeconds * TimeSpan.TicksPerSecond;
            review = warning > now ? warning : lastChoice > now ? lastChoice : null;
        }
        TentativeStep[]? later = pulse is { Engaged: true, Expected: { } expected, Effective: { } used } && expected > used
            ? ScheduleReturns(visible, End(End(now, expected - used), Allowance(expected - used, reflection)), reflection) : null;
        return new(turn, now, watching, ranked, seen, reminders, order,
            seen.Except(order.Select(x => x.OperationKey)).ToArray(), latest, review, later);
    }

    // 至多四项，空序加所有非空有序子集一共不超过 65 种。不能把单独来得及的几件事都当作一定能办到。
    // 递推时假定连续获配，只比较本人认识的剩余投入。切换预留一次决定间隔，真实执行仍须另作决定。
    private TentativeStep[] ScheduleReturns(PendingThought[] options, long ready, ReflectionMoment? reflection)
    {
        if (options.Length == 0) return [];
        var rule = _profile.Engagement!.Resumption!;
        long horizon = rule.RemindMinutes * TimeSpan.TicksPerMinute;
        TentativeStep[] best = [];
        int score = 0;
        var path = new List<TentativeStep>(options.Length);

        void TryOrder(long start, int used, int total)
        {
            // 同分先保住更多的事项，仍相同则沿用认知排序，结果不受字典和插件安装顺序影响。
            if (total > score || total == score && path.Count > best.Length)
            {
                best = [.. path];
                score = total;
            }
            for (int i = 0; i < options.Length; i++)
            {
                var item = options[i];
                var work = item.Work;
                if ((used & (1 << i)) != 0 || start > work.LatestStart) continue;
                long finish = checked(start + work.Remaining);
                // 越迟越要重新收心，且眼下的需要未必会保持这么久。这里比较保留机会的价值，
                // 不发放任何收益。极低分仍留一个选择余地，是否值得做由本人决定。
                int value = Math.Max(1, 40 + item.Priority + item.Reentry - Reentry(rule, start - work.At));
                int worth = Math.Max(1, (int)((Int128)value * horizon / ((Int128)horizon + (start - ready))));
                path.Add(new(work.OperationKey, start, finish, worth));
                // 预留放在衔接处，第一件即使卡在最晚接回点仍然可以选择。
                long next = End(End(finish, _rhythm.MinimumPause.Ticks), Allowance(work.Remaining, reflection));
                TryOrder(next, used | (1 << i), total + worth);
                path.RemoveAt(path.Count - 1);
            }
        }
        TryOrder(ready, 0, 0);
        return best;
    }

    // 相同目标的路线竞争可获得有界的提醒权重。不能跨越做法本来的权限、冷却、计划或成功标准。
    private static int ScheduleBias(PortfolioDecision? frame, Suspended? item)
    {
        if (item is null || frame is null || frame.Order.Length == 0 ||
            frame.Order[0].OperationKey != item.View.OperationKey) return 0;
        var candidate = frame.Ranked.Single(t => t.Work.OperationKey == item.View.OperationKey);
        int lost = frame.AfterCurrent is { } later && later.Length < frame.Order.Length ? 8 : 0;
        return Math.Clamp(candidate.Urgency / 3 + (frame.Visible.Length > 1 ? 8 : 0) + lost, 0, 32);
    }

    private Grounding[] DescribePortfolio(PluginReadContext ctx, StringBuilder story, PortfolioDecision frame,
        bool confirmation, ref long end)
    {
        var state = ctx.States.Get(_pause);
        // 自己刚才的搁置说明不能在漫长离开后绕过遗忘。真正的业务失效仍须明确通知。
        if (state.Notice.Length != 0 && (state.Last is not { Stage: "Paused" } prior ||
            frame.Ranked.Any(t => t.Recalled && t.Work.OperationKey == prior.OperationKey)))
            story.AppendLine(state.Notice);
        if (frame.ReviewAt is { } review) end = Math.Min(end, review);
        var returns = new List<Grounding>();
        foreach (var item in frame.Ranked)
        {
            var view = item.Work;
            end = Math.Min(end, End(view.LatestStart, 1));
            if (!item.Recalled) continue;
            if (frame.Visible.Contains(view.OperationKey))
            {
                var work = state.Pending.Single(x => x.View.OperationKey == view.OperationKey);
                returns.Add(work.Original.Item);
                string cue = item.Dormant ? "我这才想起" : item.Cue == "Due" ? "我又惦记起" : "我还记得";
                story.Append($"{cue}没做完的“{view.Phrase}”。").Append(TimeLeft(view, frame.At));
                if (!frame.Watching)
                {
                    story.Append("再选它就是接着做。");
                    if (!confirmation) story.Append($"要彻底放弃这一项，须单独说“{ActionChoice.DiscardFor(view.Phrase)}”。");
                }
                story.AppendLine();
            }
            else if (frame.Reminded.Contains(view.OperationKey))
                story.AppendLine($"我想起了没做完的“{view.Phrase}”，眼下还不能确定是否接得上。");
        }
        if (frame.Visible.Length > 1)
        {
            string Name(long id) => "“" + frame.Ranked.Single(t => t.Work.OperationKey == id).Work.Phrase + "”";
            if (frame.Order.Length > 0)
            {
                string order = string.Join("、", frame.Order.Select(x => Name(x.OperationKey)));
                story.AppendLine($"我估摸着，要是现在腾得出手又不受打扰，未完的事按{order}的顺序做比较合适。");
            }
            if (frame.Missed.Length > 0)
                story.AppendLine("这样一来，" + string.Join("、", frame.Missed.Select(Name)) + "就可能赶不上了。");
        }
        if (frame.AfterCurrent is { } later && frame.Visible.Length > 1)
        {
            var extraLoss = frame.Order.Where(s => later.All(p => p.OperationKey != s.OperationKey))
                .Select(s => "“" + frame.Ranked.Single(t => t.Work.OperationKey == s.OperationKey).Work.Phrase + "”");
            var names = string.Join("、", extraLoss);
            if (names.Length != 0)
                story.AppendLine($"要是先把手头的事做完，重新排过之后，{names}可能就排不进去了。");
            else if (!later.Select(x => x.OperationKey).SequenceEqual(frame.Order.Select(x => x.OperationKey)))
                story.AppendLine("如果先做完手里的事，回来恐怕还得调整顺序。");
        }
        return [.. returns];
    }
}
