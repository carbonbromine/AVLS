// ============================================================================
// 模块分层：Domain / Mind（Avls.Life.Mind）
// 文件职责：在认知窗口中暂存个人便签，消费时记下决定，只按真实尝试结果推进当前任务。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.Life.Mind;

/// <summary>受信驱动暂存的个人便签。只能改变主观计划，不能承诺执行或声明完成。</summary>
/// <param name="Memo">供自己以后参考的短提醒，不是经历或推理原文。</param>
/// <param name="Edit">保持、新建、修改、暂停、继续或放弃。</param>
/// <param name="Goal">新建时的目标，其他操作留空。</param>
/// <param name="Steps">本次准备采用的剩余步骤，保留顺序和必要的重复。</param>
/// <param name="Title">只给这一轮展示过的已形成原则起名。省略表示不命名。</param>
/// <param name="Outlook">本人主动留下的可修订看法。省略表示保持，空串明确撤回。与旧版命名互斥。</param>
/// <param name="Judgment">本人对所见对象的私人看法，可省略。无法改变他人或业务真值。</param>
public sealed record ThoughtNote(string Memo, string Edit, string Goal, string[] Steps, string? Title = null, string? Outlook = null,
    PersonalJudgment? Judgment = null)
{
    /// <summary>名字只能是短语，不能混入引语、字段、序号、网址或分段符。空引用表示未起名。</summary>
    /// <param name="title">拟采用的本人说法。</param>
    /// <returns>能否作为纯展示的私人名称。</returns>
    public static bool ValidTitle(string? title) => title is null ||
        title.Length is >= 2 and <= 18 && title.Trim() == title && !title.Contains("  ", StringComparison.Ordinal) &&
        title.All(c => char.IsLetter(c) || c == ' ');
}

/// <summary>分区观察。除窗口绑定和计划状态外是角色自己的文字，所有内容都在同一个有效窗口下读取。</summary>
/// <param name="Turn">只供驱动核对轮号，零号无有效观察。</param>
/// <param name="Persona">角色已有的自我认识。</param>
/// <param name="Senses">此刻实际进入注意的感受。</param>
/// <param name="Feedback">上次本人反馈或当前核对问题。</param>
/// <param name="Memories">真正被唤回的回忆。</param>
/// <param name="Prospects">此刻的挂念。</param>
/// <param name="Choices">与原叙述次序完全相同的可选短语，不能用于签发动作。</param>
/// <param name="Recent">最近几次本人表态和实际结果。</param>
/// <param name="Memos">主动留下的简短主观提醒。</param>
/// <param name="Earlier">更早的短期条目，只在角色主动取阅时交给语言服务。</param>
/// <param name="Plan">可读进度与下一项在场情况，不能据此签发授权。</param>
/// <param name="Mode">驱动据此验证任务编辑，不能由消息内容切换。</param>
/// <param name="Prepared">同窗已定稿、尚待提交的原句。仅给驱动恢复用，不得重新送给模型。</param>
/// <param name="Unclear">若上一轮需要重新表达，附上受限的上次表态；仅供角色澄清。</param>
/// <param name="CanName">受信驱动仅在本人能为当前原则命名时开放对应字段。</param>
/// <param name="PriorityToName">有先后倾向的原则还需指出是哪一方优先，避免错用本轮的行动次序。</param>
public sealed record MindDesk(long Turn, string Persona, string Senses, string Feedback, string Memories, string Prospects,
    string[] Choices, string Recent, string Memos, string Earlier, string Plan, string Mode, string? Prepared = null,
    string? Unclear = null, bool CanName = false, string? PriorityToName = null)
{
    /// <summary>最近一件已核实且可回想的本人经历。模型只能写下自己的理解。</summary>
    /// <value>无经历或当前窗口不接受编辑时为空。</value>
    public string? Basis { get; init; }

    /// <summary>本轮可重新认识的一人。仅给出自己听过的称呼或看见的外貌。</summary>
    public string? Person { get; init; }

    /// <summary>本人此前写下的长期看法，单独展示，绝不能充当事实或执行依据。</summary>
    /// <value>原文或空引用。</value>
    public string? Outlook { get; init; }
}

/// <summary>本人可改变或撤回的自我认识。关联的经历用于追溯，不证明本人结论正确。</summary>
/// <param name="Turn">实际消费本人原话的轮号。</param>
/// <param name="At">写入时的逻辑刻度。</param>
/// <param name="Text">本人原文。</param>
/// <param name="ExperienceTurn">当时可见的最近一次实际尝试所属的决定。</param>
/// <param name="Experience">该次真实反馈。</param>
public sealed record PersonalOutlook(long Turn, long At, string Text, long ExperienceTurn, string Experience);

/// <summary>受信侧只读核对，分开本人意愿、已核销步数与主观认识。不含待交草稿或可执行身份。</summary>
/// <param name="Turn">已消费的最近一次普通窗口。</param>
/// <param name="Memo">当时的便签。</param>
/// <param name="Goal">本人当前保留的目标。</param>
/// <param name="Remaining">本人尚未走完的步骤。</param>
/// <param name="Done">已按真实结果核销的步骤数。</param>
/// <param name="Mode">本人计划的状态。</param>
/// <param name="Outlook">本人最近一次主动保存且尚未撤回的看法。</param>
public sealed record PersonalJournal(long Turn, string Memo, string Goal, string[] Remaining, int Done,
    string Mode, PersonalOutlook? Outlook);

public sealed partial class MindPlugin
{
    // 便签只挂在当前窗口里，失效时随窗口消失。工作记忆与长时记忆没有相互写入的通道。
    private sealed record Pencil(string Text, ThoughtNote Note);
    private sealed record Entry(long Turn, long At, string Intention, string Memo, string Outcome);
    private sealed record Binding(string Source, string Topic, string Key, string Target);
    private sealed record Step(string Phrase, Binding? Link);
    private sealed record Project(string Goal, Step[] Left, int Done, bool Paused, long Until, string Last);
    private sealed record GroundedResult(long Turn, long At, string Feedback);
    private sealed record Board(Entry[] Entries, Project? Task, GroundedResult? LastResult = null,
        PersonalOutlook? Outlook = null);
    private readonly StateRef<Board> _board = StateRef.Define<Board>("board", new([], null));
    private const long RecentLife = 6 * TimeSpan.TicksPerHour;
    private const long PlanLife = 14 * TimeSpan.TicksPerDay;

    private static Binding Identify(Grounding g) => new(g.Source, g.Topic, g.Option.Key, g.Option.Target);
    private static bool SameStep(Step s, Grounding g) => s.Link == Identify(g) && s.Phrase == g.Option.Phrase;
    private static Project? CurrentTask(Board state, long now) => state.Task is { } task && task.Until > now ? task : null;
    private static string Mode(Project? task) => task switch
    {
        null => "empty", { Paused: true } => "paused",
        { Left.Length: 0, Done: 0 } => "waiting",
        { Left.Length: 0 } => "finished", _ => "active"
    };

    // 可见性只修饰当前任务的表述。过去绑定的对象即使在场，也没有权利绕开下一次决定。
    private static string Describe(Project? task, Grounding[] options)
    {
        if (task is null) return "";
        string head = FormattableString.Invariant($"目标“{task.Goal}”，已有{task.Done}步得到完成反馈。");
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

    [Query("journal", Description = "核对本人已经提交的计划、原文和已核销的步数"), Export]
    private PersonalJournal Journal(PluginQueryContext ctx)
    {
        var state = ctx.States.Get(_board);
        var last = state.Entries.LastOrDefault();
        if (last is not null && ctx.Now.Ticks - last.At >= RecentLife) last = null;
        var task = CurrentTask(state, ctx.Now.Ticks);
        return new(last?.Turn ?? 0, last?.Memo ?? "", task?.Goal ?? "",
            task?.Left.Select(x => x.Phrase).ToArray() ?? [], task?.Done ?? 0, Mode(task), state.Outlook);
    }

    // 开放重述工具与拒绝便签必须依据同一条仍在记忆内的原话。长时间离开后，
    // 旧反馈仍能提示上次没有说清，但过期的原话不能再把本人锁在重述阶段。
    private static string? Restatement(Board state, Attention a, Window window) =>
        a.Clarify && a.Question is null && state.Entries.LastOrDefault() is { } last &&
        window.Opened - last.At < RecentLife ? last.Intention : null;

    // 只在可编辑的普通窗口提供一件确实经历过的反馈。没有这份经历，不能凭空生成长期自述。
    private static GroundedResult? Basis(Board state, Attention a, Window window) =>
        window.Watching || window.Focus.Confirmation is not null || Restatement(state, a, window) is not null
            ? null : state.LastResult;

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
            plan, w.Watching ? w.MayPause ? "resumable" : "engaged" : Mode(task), w.Pending?.Text,
            Restatement(state, a, w))
        {
            Person = Subject(ctx, w)?.Cue.Name,
            Outlook = state.Outlook?.Text,
            Basis = Basis(state, a, w) is { } b ? Ago(w.Opened, b.At) + "，" + b.Feedback : null
        };
    }

    // 对外部服务已验证过的文字再做独立检查。没有“完成”操作。修改只替换余下步骤，不改已核对的总数。
    private static bool Valid(ThoughtNote note, Project? task)
    {
        if (note.Title is not null || note.Outlook is { Length: > 0 } thought &&
            (!Sentence(thought, 120) || thought.Trim() != thought)) return false;
        if (note.Memo.Length != 0 && !Sentence(note.Memo, 80)) return false;
        if (note.Steps.Length > 6 || note.Steps.Any(s => !Sentence(s, 40) || s.Trim() != s)) return false;
        if (note.Edit == "start")
            return Mode(task) is "empty" or "finished" && Sentence(note.Goal, 80);
        if (note.Goal.Length != 0) return false;
        if (note.Edit == "revise") return note.Steps.Length > 0 && Mode(task) is "active" or "waiting" or "paused" or "finished";
        if (note.Steps.Length != 0) return false;
        return note.Edit switch
        {
            "keep" => true,
            "pause" => Mode(task) is "active" or "waiting",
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
        var state = ctx.States.Get(_board);
        if (a.Active is not { Watching: false } w || w.Number != turn || ctx.Now.Ticks >= w.Until ||
            w.Focus.Confirmation is not null || Restatement(state, a, w) is not null ||
            !Sentence(text, 200) || text != text.Trim() || note.Outlook is not null && state.LastResult is null ||
            !Valid(note, CurrentTask(state, ctx.Now.Ticks)) || !Eligible(ctx, w, note.Judgment) ||
            note.Steps.Any(s => !w.Focus.Items.Any(g => g.Option.Phrase == s)))
        {
            ctx.Reject("Invalid", "便签、窗口或计划状态不符。");
            return;
        }
        if (w.Pending is { } old)
        {
            if (old.Text != text || old.Note.Edit != note.Edit || old.Note.Memo != note.Memo || old.Note.Outlook != note.Outlook ||
                old.Note.Judgment != note.Judgment ||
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
            "revise" => old! with { Left = note.Steps.Select(Make).ToArray(), Last = "", Until = until },
            "pause" => old! with { Paused = true, Until = until },
            "resume" => old! with { Paused = false, Until = until },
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
        var outlook = state.Outlook;
        if (note is not null && Valid(note, task))
        {
            task = Edit(task, note, window.Focus.Items, now);
            if (note.Judgment is { } judgment) ReviseOpinion(ctx, window, judgment);
            if (note.Outlook is { } written && Basis(state, ctx.States.Get(_attention), window) is { } basis)
                outlook = written.Length == 0 ? null : new(window.Number, now, written, basis.Turn, basis.Feedback);
        }
        // 已明确划界的消息正文不重复进入短期流水，整句由 DM 在原窗口处理。
        string decision = text.IndexOfAny(['「', '」', '“', '”', '：', ':']) >= 0 ? "一项带引语的打算" : text;
        var entry = new Entry(window.Number, now, decision, note?.Memo ?? "", "");
        ctx.States.Set(_board, new([.. state.Entries.Where(e => now - e.At < RecentLife).TakeLast(7), entry], task, state.LastResult, outlook));
    }

    // 唯一推进点来自 DM 按原尝试核对后的本人反馈。接纳、规划或模型自报结果都到不了此处。
    private void ObserveAttempt(PluginTransactionContext ctx, PersonalResult result)
    {
        var state = ctx.States.Get(_board);
        // 接续时本人又表达过一次决定，实际反馈记录在这条近期流水，原尝试身份不变。
        var active = ctx.States.Get(_watch).Current;
        long turn = active?.Resumed ?? active?.FromTurn ?? ctx.States.Get(_attention).Serial;
        if (state.Entries.LastOrDefault() is not { } latest || latest.Turn != turn || latest.Outcome.Length != 0)
            throw new InvalidOperationException("结果与本人决定不符。");
        string phrase = result.Item.Option.Phrase;
        string feedback = result.Succeeded ? $"我做完了“{phrase}”。" : $"我没能完成“{phrase}”。";
        if (!result.Attempted) feedback = $"我还没开始“{phrase}”。";
        if (result.Voluntary) feedback = $"我中途停下了“{phrase}”，这次没有做完。";
        var task = CurrentTask(state, ctx.Now.Ticks);
        if (task is { Paused: false, Left.Length: > 0 } && SameStep(task.Left[0], result.Item))
            task = result.Succeeded
                ? task with { Done = checked(task.Done + 1), Left = task.Left[1..], Last = "", Until = End(ctx.Now.Ticks, PlanLife) }
                : task with { Last = result.Voluntary ? "我中途换了打算，原来的步骤还没走完。" :
                    !result.Attempted
                    ? "上次未能开始，仍待重新考虑。" : "上次没做成，仍待重新考虑。" };
        var entries = state.Entries.ToArray();
        entries[^1] = latest with { Outcome = feedback };
        ctx.States.Set(_board, state with { Entries = entries, Task = task,
            LastResult = result.Attempted ? new(turn, ctx.Now.Ticks, feedback) : state.LastResult });
    }
}
