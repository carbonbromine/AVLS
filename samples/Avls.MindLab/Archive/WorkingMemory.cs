// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：在认知窗口中暂存个人便签，消费时记下决定，只按真实尝试结果推进当前任务。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;
public sealed partial class RecordedMindPlugin
{
    // 便签只挂在当前窗口里，失效时随窗口消失。工作记忆与长时记忆没有相互写入的通道。
    private sealed record Pencil(string Text, ThoughtNote Note);
    private sealed record Entry(long Turn, long At, string Intention, string Memo, string Outcome);
    private sealed record Binding(string Source, string Topic, string Key, string Target);
    private sealed record Step(string Phrase, Binding? Link);
    private sealed record Project(string Goal, Step[] Left, int Done, bool Paused, long Until, string Last,
        string? AutoNeed = null);
    private sealed record Board(Entry[] Entries, Project? Task);
    private readonly StateRef<Board> _board = StateRef.Define<Board>("board", new([], null));
    private const long RecentLife = 6 * TimeSpan.TicksPerHour;
    private const long PlanLife = 14 * TimeSpan.TicksPerDay;

    private static Binding Identify(Grounding g) => new(g.Source, g.Topic, g.Option.Key, g.Option.Target);
    private static bool SameStep(Step s, Grounding g) => s.Link == Identify(g) && s.Phrase == g.Option.Phrase;
    private static Project? CurrentTask(Board state, long now) => state.Task is { } task && task.Until > now ? task : null;
    private static string Mode(Project? task) => task switch
    {
        null => "empty", { Paused: true } => "paused", { AutoNeed: not null } => "suggested",
        { Left.Length: 0, Done: 0 } => "waiting",
        { Left.Length: 0 } => "finished", _ => "active"
    };

    // 可见性只修饰当前任务的表述。过去绑定的对象即使在场，也没有权利绕开下一次决定。
    private static string Describe(Project? task, Grounding[] options)
    {
        if (task is null) return "";
        string head = FormattableString.Invariant($"目标“{task.Goal}”，已有{task.Done}步得到完成反馈。");
        if (task.AutoNeed is not null && !task.Paused)
        {
            head += "这是我暂时想到的安排，也可以另定目标、重排或放下。";
            if (task.Left.Length == 0) return head + "尚无把握安排下一步，留待条件变化后再想。";
        }
        if (task.Left.Length == 0) return head + (task.Paused ? "目标已暂停，尚未安排步骤。" :
            task.Done > 0 ? "计划内步骤已走完，目标本身还需自己判断。" : "只有目标，尚未安排步骤。遇到合适的做法时可重排余项。");
        var step = task.Left[0];
        var same = options.Where(o => o.Option.Phrase == step.Phrase).ToArray();
        string availability = step.Link is null ? "首步尚未绑定，看到明确做法后可修改计划。" :
            same is [var one] && SameStep(step, one) ? "首步此刻可重新选择。" : "首步暂时没有唯一对应的做法。";
        string status = task.Paused ? "计划已暂停。" : "计划进行中。";
        return head + status + task.Last + "余下依次是“" + string.Join("”、“", task.Left.Select(s => s.Phrase)) +
            "”。" + availability;
    }

    [Query("desk", Description = "仅取本窗口已允许的分段叙述和本人的工作记忆"), Export]
    private MindDesk Desk(PluginQueryContext ctx)
    {
        var a = ctx.States.Get(_attention);
        if (a.Active is not { } w || ctx.Now.Ticks >= w.Until)
            return new(0, "", "", "", "", "", [], "", "", "", "", "empty");

        // 读取时不更新年龄。旧版投影、模拟业务原始快照、操作键和未提交的草稿均没有输出路径。
        var state = ctx.States.Get(_board);
        var history = state.Entries.Where(e => w.Opened - e.At < RecentLife).ToArray();
        var near = history.TakeLast(3).ToArray();
        string Line(Entry entry) => Ago(w.Opened, entry.At) + "，我表达过「" + entry.Intention + "」。" + entry.Outcome;
        string recent = string.Join("\n", near.Select(Line));
        string notes = string.Join("\n", near.Where(e => e.Memo.Length > 0).Select(e => e.Memo));
        string earlier = string.Join("\n", history.SkipLast(3).Select(e =>
            Line(e) + (e.Memo.Length > 0 ? " 当时的提醒是“" + e.Memo + "”。" : "")));
        var task = CurrentTask(state, w.Opened);
        string plan = w.Watching && task is not null ? $"原来的目标是“{task.Goal}”，手头这一步尚未结算。" :
            Describe(task, w.Focus.Items);
        return new(w.Number, _identity, w.Story.Senses, w.Story.Feedback, w.Story.Memories, w.Story.Prospects,
            w.Focus.Items.Select(g => g.Option.Phrase).ToArray(), recent, notes, earlier,
            plan, w.Watching ? ctx.States.Get(_watch).Last?.Pause is not null ? "resumable" : "engaged" :
                Mode(task), w.Pending?.Text,
            a.Clarify && a.Question is null ? near.LastOrDefault()?.Intention : null, w.Values?.Naming is not null,
            NamingPreference(w.Values));
    }

    // 对外部服务已验证过的文字再做独立检查。没有“完成”操作。修改只替换余下步骤，不改已核对的总数。
    private static bool Valid(ThoughtNote note, Project? task)
    {
        if (note.Memo.Length != 0 && !Sentence(note.Memo, 80)) return false;
        if (note.Steps.Length > 6 || note.Steps.Any(s => !Sentence(s, 40) || s.Trim() != s)) return false;
        if (note.Edit == "start")
            return Mode(task) is "empty" or "finished" or "suggested" && Sentence(note.Goal, 80);
        if (note.Goal.Length != 0) return false;
        if (note.Edit == "revise") return note.Steps.Length > 0 && Mode(task) is "active" or "waiting" or "paused" or "suggested";
        if (note.Steps.Length != 0) return false;
        return note.Edit switch
        {
            "keep" => true,
            "pause" => Mode(task) is "active" or "waiting" or "suggested",
            "resume" => task is { Paused: true },
            "drop" => task is not null,
            _ => false
        };
    }

    [Transaction("stage_note", Modes = Access.Execute, Consumable = true, Description = "暂存与一个窗口和本人原话绑定的个人便签"), Export]
    private void StageNote(PluginTransactionContext ctx, [Description("角色所见窗口")] long turn,
        [Description("待本人提交的完整原句")] string text, [Description("尚未生效的主观备忘")] ThoughtNote note)
    {
        var a = ctx.States.Get(_attention);
        if (a.Active is not { Watching: false } w || w.Number != turn || ctx.Now.Ticks >= w.Until || w.Focus.Confirmation is not null ||
            !Sentence(text, 200) || text != text.Trim() || note.Outlook is not null || !ThoughtNote.ValidTitle(note.Title) ||
            note.Title is not null && w.Values?.Naming is null || !Valid(note, CurrentTask(ctx.States.Get(_board), ctx.Now.Ticks)) ||
            note.Steps.Any(s => !w.Focus.Items.Any(g => g.Option.Phrase == s)))
        {
            ctx.Reject("Invalid", "便签、窗口或计划状态不符。");
            return;
        }
        if (w.Pending is { } old)
        {
            if (old.Text != text || old.Note.Edit != note.Edit || old.Note.Memo != note.Memo || old.Note.Title != note.Title ||
                old.Note.Goal != note.Goal || !old.Note.Steps.SequenceEqual(note.Steps))
                ctx.Reject("Conflict", "不能改写本轮已暂存的便签。");
            return;
        }
        ctx.States.Set(_attention, a with { Active = w with { Pending = new(text, note) } });
    }

    private static Project? Edit(Project? old, ThoughtNote note, Grounding[] options, long now)
    {
        // 计划只记身份，不保留版本、正文或授权。不在场和同名都只能形成未绑定的主观子目标。
        Step Make(string phrase)
        {
            var exact = options.Where(g => g.Option.Phrase == phrase).ToArray();
            return new(phrase, exact is [var one] ? Identify(one) : null);
        }
        long until = End(now, PlanLife);
        return note.Edit switch
        {
            "start" => new(note.Goal, note.Steps.Select(Make).ToArray(), 0, false, until, ""),
            // 本人接管之后，后续自动复盘只提出建议，不覆盖本人明确选定或暂停的步骤。
            "revise" => old! with { Left = note.Steps.Select(Make).ToArray(), Last = "", Until = until, AutoNeed = null },
            "pause" => old! with { Paused = true, Until = old.AutoNeed is null ? until : old.Until },
            "resume" => old! with { Paused = false, Until = old.AutoNeed is null ? until : old.Until },
            "drop" => null,
            _ => old
        };
    }

    // 在编排者真正消费原话的根中接纳。模型过期、解释错误或后续事务失败都不能留下已生效的便签。
    private void AcceptThought(PluginTransactionContext ctx, Window window, string text)
    {
        long now = ctx.Now.Ticks;
        var state = ctx.States.Get(_board);
        var task = CurrentTask(state, now);
        var note = window.Pending is { } proposed && proposed.Text == text ? proposed.Note : null;
        NamePrinciple(ctx, window, note);
        if (note is not null && Valid(note, task))
        {
            string? previous = task?.AutoNeed;
            task = Edit(task, note, window.Focus.Items, now);
            if (note.Edit == "drop" && previous is not null && _profile.Planning is { } policy)
            {
                var inner = ctx.States.Get(_inner);
                if (inner.Intentions is { } intentions)
                    ctx.States.Set(_inner, inner with
                    {
                        Intentions = intentions with
                        {
                            RestNeed = previous,
                            RestUntil = End(now, policy.ReviewMinutes * TimeSpan.TicksPerMinute)
                        }
                    });
            }
        }
        // 已明确划界的消息正文不重复进入短期流水，整句由 DM 在原窗口处理。
        string decision = text.IndexOfAny(['「', '」', '“', '”', '：', ':']) >= 0 ? "一项带引语的打算" : text;
        var entry = new Entry(window.Number, now, decision, note?.Memo ?? "", "");
        ctx.States.Set(_board, new([.. state.Entries.Where(e => now - e.At < RecentLife).TakeLast(7), entry], task));
    }

    // 唯一推进点来自 DM 按原尝试核对后的本人反馈。接纳、规划或模型自报结果都到不了此处。
    private void ObserveAttempt(PluginTransactionContext ctx, PersonalResult result)
    {
        var state = ctx.States.Get(_board);
        // 回来时本人又表达过一次决定，反馈落在这条近期流水。学习仍单独使用第一次的归属。
        var active = ctx.States.Get(_watch).Current;
        long turn = active?.Returned?.Turn ?? active?.FromTurn ?? ctx.States.Get(_attention).Serial;
        if (state.Entries.LastOrDefault() is not { } latest || latest.Turn != turn || latest.Outcome.Length != 0)
            throw new InvalidOperationException("结果与本人决定不符。");
        string phrase = result.Item.Option.Phrase;
        string feedback = result.Succeeded ? $"我做完了“{phrase}”。" : $"我没能完成“{phrase}”。";
        if (_profile.Planning is not null && !result.Attempted) feedback = $"我还没开始“{phrase}”。";
        if (result.Voluntary) feedback = $"我中途停下了“{phrase}”，这次没有做完。";
        var task = CurrentTask(state, ctx.Now.Ticks);
        if (task is { Paused: false, Left.Length: > 0 } && SameStep(task.Left[0], result.Item))
            task = result.Succeeded
                ? task with { Done = checked(task.Done + 1), Left = task.Left[1..], Last = "", Until = End(ctx.Now.Ticks, PlanLife) }
                : task with { Last = result.Voluntary ? "我中途换了打算，原来的步骤还没走完。" :
                    _profile.Planning is not null && !result.Attempted
                    ? "上次未能开始，仍待重新考虑。" : "上次没做成，仍待重新考虑。" };
        var entries = state.Entries.ToArray();
        entries[^1] = latest with { Outcome = feedback };
        ctx.States.Set(_board, new(entries, task));
    }
}
