// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：根据未注意时长和显著度分配有限焦点，把当下、主观做法及回忆分段叙述。
// ============================================================================

using System.Text;
using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    // 等待分随上次呈现时间增长，未曾进入焦点的线索有一次新奇加分。只用整数逻辑分钟。
    private sealed record Candidate(int Index, Trace Trace, long Score, AttentionWeight? Weight = null);

    private List<Candidate> Candidates(PluginReadContext ctx, long now)
    {
        List<Candidate> available = [];
        for (int i = 0; i < _lanes.Length; i++)
        {
            var t = ctx.States.Get(_lanes[i].Slot);
            if (t.Salience == 0 || t.Until <= now) continue;
            long age = (now - Math.Max(t.Shown, t.Received)) / TimeSpan.TicksPerMinute;
            long score = t.Salience + (t.Shown < 0 ? 20 : 0) + 3 * age;
            available.Add(new(i, t, score));
        }
        return available;
    }

    private static Candidate[] BasicOrder(List<Candidate> available, Attention attention)
    {
        // 澄清时优先保持刚才谈到的有效对象。换版后 Shown 回到负值，新证据不能继承旧焦点。
        // 新到的强刺激始终能打断澄清；撤回和过期已在上面排除，绝不从上一轮复制机会。
        return available.OrderByDescending(x => x.Trace.Salience >= 85 && x.Trace.Shown < 0)
            .ThenByDescending(x => attention.Clarify && x.Trace.Shown >= 0 && attention.Previous.Contains(x.Index))
            .ThenByDescending(x => x.Trace.Shown < 0)
            .ThenByDescending(x => x.Score).ThenBy(x => x.Index).ToArray();
    }

    [Transaction("open", Description = "在有思考动因时冻结一轮关注与回忆"), Export]
    private bool Open(PluginTransactionContext ctx)
    {
        // 1. 同一有效窗口反复读取不改写记忆。无反馈、无新刺激时保留主动回顾间隔。
        var a = ctx.States.Get(_attention);
        long now = ctx.Now.Ticks;
        if (NextOpening(ctx, a, now, out var selection, out var aims).At != now) return false;
        if (a.Active is { } current && now < current.Until) return true;

        // 2. 先选后叙述。没有进入焦点的证据不会进入记忆、候选集或有效期计算。
        var selected = selection.Ranked.Take(selection.Width).ToArray();
        string inner = Attend(ctx, a, selection, selected);
        List<Experience> present = [];
        List<Grounding> options = [];
        long end = End(now, TimeSpan.TicksPerMinute * 2);
        // 工作记忆也属于同一份观察。过期前关闭原窗口，不能在临界点沿用旧计划编辑或旧便签。
        var board = ctx.States.Get(_board);
        if (CurrentTask(board, now) is { AutoNeed: null } plan) end = Math.Min(end, plan.Until);
        foreach (var entry in board.Entries)
            if (now - entry.At < RecentLife) end = Math.Min(end, End(entry.At, RecentLife));
        See(ctx, selected, present, options, ref end, selection.Thoughts);
        var reflection = _profile.Reflection is not null && ctx.States.Get(_inner).Last is { } moment
            ? ReflectOnSelf(ctx, moment.Turn, Context(moment.Feeling, moment.Needs), false) : null;
        var frame = ConsiderReturns(ctx, selection, options, checked(a.Serial + 1), false, reflection);
        // 待确认的问题只在紧邻的一轮展示。它既不是既成经历，也不能在过期、换版或歧义时诱导确认。
        var message = a.Feedback?.Text;
        Suggestion? confirmation = null;
        if (a.Question is { } question)
        {
            var p = question.Proposal;
            bool Unique(Grounding item) => options.Contains(item) &&
                options.Count(o => o.Option.Phrase == item.Option.Phrase) == 1;
            if (question.Turn == a.Serial && now < question.Until && Unique(p.Item) &&
                (p.Follow is null || Unique(p.Follow)))
            {
                confirmation = p;
                end = Math.Min(end, question.Until);
                if (p.Original.Length > 0)
                {
                    string when = p.Later ? "留待以后再考虑" : "现在就做";
                    string words = p.Words is null ? "" : $"，原话为「{p.Words}」";
                    string then = p.Follow is null ? "" :
                        $"，做完后只提醒我重新考虑“{p.Follow.Option.Phrase}”，到时另作决定";
                    message = $"我说的是「{p.Original}」。我的意思是{when}“{p.Item.Option.Phrase}”{words}{then}吗？" +
                        "只有完全符合本意才说“确认这样做”，否则可以另作选择。";
                }
            }
            else message = "之前的打算需要重新考虑。";
        }
        else if (a.Feedback is { } feedback) present.Add(feedback);

        // 3. 唤回与保存同根完成。记忆只允许补充过去的文字，不参与当前机会集合。
        var call = ctx.Invoke(new("lc.memory.associate"), new Association([.. present], a.Recall, a.Subject));
        var memory = call.Result.ReadAs<Recollection>();
        var past = memory.Past;
        // 避免同时出现两个“这件事”。优先处理紧邻的澄清，未展示的打算仍保持原提醒时间。
        var aim = confirmation is null && a.Subject is null ? Reminder(aims, options, now, a.Recall) : null;
        if (aim is not null) end = Math.Min(end, aim.Until);
        var story = new StringBuilder();
        string Section()
        {
            string value = story.ToString().ReplaceLineEndings("\n");
            story.Clear();
            return value;
        }
        if (inner.Length > 0) story.AppendLine(inner);
        DescribeSenses(story, selected, now);
        string senses = Section();
        if (message is not null && a.Feedback is { } report)
        {
            // 离线数日后首次开窗，上一条结果仍须交付，但不能把过去的体验说成刚刚发生。
            if (now - report.At >= TimeSpan.TicksPerHour)
                story.Append("我记得").Append(Ago(now, report.At)).Append("留下的反馈（现在可能已变）：");
            else story.Append("刚才，");
            story.AppendLine(message);
        }
        string response = Section();
        foreach (var e in past)
        {
            long minutes = (now - e.At) / TimeSpan.TicksPerMinute;
            story.Append(minutes == 0 ? "我记得刚才" : FormattableString.Invariant($"我记得约{minutes}分钟前"))
                .Append("的经历（现在可能已变）：").AppendLine(e.Text);
        }
        DescribeHistory(story, now, memory.Distant);
        if (a.Recall && past.Length == 0 && memory.Distant is null && aim is null)
            story.AppendLine("我暂时想不起别的细节。");
        string memories = Section();
        string direction = Deliberate(ctx, options, ref end, frame, reflection, selection.Positions,
            !a.Clarify && confirmation is null, out var self, out var values);
        if (direction.Length > 0) story.AppendLine(direction);
        DescribeAim(story, now, aim, options);
        var returnable = frame is null ? DescribeReturn(ctx, story, options, confirmation is not null, ref end) : null;
        var returns = frame is null ? null : DescribePortfolio(ctx, story, frame, confirmation is not null, ref end);
        string prospects = Section();
        if (options.Count > 0)
            story.Append("此刻我想得到的做法有：").Append(string.Join("、", options.Select(o => o.Option.Phrase))).AppendLine("。");
        story.Append("我也可以先等等，或回想一下。");
        var window = new Window(checked(a.Serial + 1), end, selected.Select(c => c.Index).ToArray(),
            new(senses, response, memories, prospects, Section()), new([.. options], confirmation?.Item, confirmation?.Words,
                confirmation?.Later ?? false, aim?.Id ?? 0, confirmation?.Follow) { Resumable = returnable, Returns = returns },
            now, Portfolio: frame, Reflection: reflection, Identity: self, Values: values);
        ctx.States.Set(_attention, a with { Serial = window.Number, Active = window });
        return true;
    }

    private void See(PluginTransactionContext ctx, Candidate[] selected, List<Experience> present,
        List<Grounding> options, ref long end, PendingThought[]? thoughts)
    {
        long now = ctx.Now.Ticks;
        foreach (var candidate in selected)
        {
            var lane = _lanes[candidate.Index];
            var t = candidate.Trace;
            end = Math.Min(end, t.Until);
            present.Add(new(lane.Port.Source, lane.Port.Topic, t.Version, t.Text, t.Salience, now));
            foreach (var option in AvailableWhileHeld(lane, t, ctx.States.Get(_pause).Pending, thoughts))
                options.Add(new(lane.Port.Source, lane.Port.Topic, t.Version, t.Until, option));
            ctx.States.Set(lane.Slot, t with { Shown = now });
        }
    }

    private static void DescribeSenses(StringBuilder story, Candidate[] selected, long now)
    {
        foreach (var c in selected)
        {
            // 持续可见不意味着内容刚刚产生。区别投影送达与每次注意，避免长时间离开后误读旧的相对时间。
            if (now - c.Trace.Received >= TimeSpan.TicksPerDay)
                story.Append("我仍注意到（").Append(Ago(now, c.Trace.Received)).Append("传来的信息，时间以当时为准）：");
            else story.Append("我现在注意到：");
            story.AppendLine(c.Trace.Text);
        }
    }
}
