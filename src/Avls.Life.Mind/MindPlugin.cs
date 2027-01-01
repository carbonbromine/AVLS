// ============================================================================
// 模块分层：Domain / Mind（Avls.Life.Mind）
// 文件职责：按真实调用者接收主题版本，冻结有界注意窗口并在消费时再次校验。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.Life.Mind;

/// <summary>一名角色的主观证据、注意与思考机会的唯一写入者。</summary>
/// <remarks>配置在装配时复制。所有运行时记录归属于当前 Framework 实例，时效均为左闭右开。</remarks>
[Plugin("lc.mind")]
public sealed partial class MindPlugin : IAvlsPlugin
{
    // 每个主题独立分槽，过期或撤回后保留版本水位，避免旧包恢复已消失的机会。
    private sealed record Trace(long Version, long Until, string Text, int Salience, Possibility[] Options,
        long Received, long Shown, int Tone = 0, long? Value = null, PersonCue? Person = null);
    private sealed record Lane(SensePort Port, StateRef<Trace> Slot);
    private readonly Lane[] _lanes;
    private readonly string _vigilance;
    private readonly string _identity;
    private readonly MindPrompts _prompts;
    private readonly MindRhythm _rhythm;

    // 特别保存没有机会的感受。它们变化时旧决定的依据同样失效。
    // 段落由 Mind 在生成时划分。来信或感受即使带有类似标题，也不能改变段落归属。
    private sealed record Narrative(string Senses, string Feedback, string Memories, string Prospects, string Choices);
    private sealed record Window(long Number, long Until, int[] Attended, Narrative Story, Focus Focus,
        long Opened, Pencil? Pending = null, bool Watching = false, bool MayPause = false);
    private sealed record Question(long Turn, long Until, Suggestion Proposal);
    private sealed record Attention(long Serial, int Width, long Revisit, Window? Active,
        Experience? Feedback, bool Recall, int[] Previous, bool Clarify, Question? Question,
        RecallSubject? Subject = null, long ReadyAt = 0, Grounding? Checked = null, int Checks = 0);
    private readonly StateRef<Attention> _attention = StateRef.Define<Attention>("attention",
        new(0, 4, 0, null, null, false, [], false, null));

    /// <summary>冻结线路、角色已有的自我认识与清醒门控的唯一提供者。</summary>
    /// <param name="ports">一至三十二条独立感知线路，顺序不影响同分排序。</param>
    /// <param name="vigilance">唯一获准调整注意宽度的插件名。</param>
    /// <param name="identity">角色认识到的自身倾向和长期目标，至多二百四十字符。</param>
    /// <param name="prompts">本角色的静态提示定义，不进入主观观察、经历和业务账本。</param>
    /// <param name="rhythm">自主思考间隔与主动回顾间隔，使用逻辑时间。</param>
    /// <param name="profile">本人的需要、关联与气质。留空使用基础认知策略。</param>
    /// <exception cref="ArgumentException">主题重复、非法标识、显著度越界或自我叙述不合法。</exception>
    /// <exception cref="ArgumentOutOfRangeException">思考或回顾间隔非正。</exception>
    public MindPlugin(SensePort[] ports, string vigilance, string identity, MindPrompts? prompts = null,
        MindRhythm? rhythm = null, MindProfile? profile = null)
    {
        ArgumentNullException.ThrowIfNull(ports);
        ArgumentException.ThrowIfNullOrWhiteSpace(vigilance);
        if (ports.Length is < 1 or > SensePort.MaxPerMind || ports.Count(p => p.Personal) > SensePort.MaxPersonal ||
            ports.Count(p => !p.Personal) > SensePort.MaxGeneral || !Sentence(identity, 240) ||
            ports.Any(p => !Name(p.Topic) || p.Metric is not null && !Name(p.Metric) ||
                string.IsNullOrWhiteSpace(p.Source) || p.Source.Length > 64 ||
                p.Ceiling is < 1 or > 100 || p.Keys.Length > 32 || !p.Keys.All(Name) ||
                p.Keys.Distinct(StringComparer.Ordinal).Count() != p.Keys.Length) ||
            ports.DistinctBy(p => (p.Source, p.Topic)).Count() != ports.Length)
            throw new ArgumentException("感知线路或角色叙述不合法。", nameof(ports));
        _identity = identity;
        _prompts = prompts ?? MindPrompts.Subjective;
        _rhythm = rhythm ?? MindRhythm.Default;
        if (_rhythm.MinimumPause <= TimeSpan.Zero || _rhythm.RevisitAfter <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(rhythm), "两种认知间隔都必须为正。");
        _vigilance = vigilance;
        _lanes = ports.OrderBy(p => p.Source, StringComparer.Ordinal).ThenBy(p => p.Topic, StringComparer.Ordinal)
            .Select((p, i) => new Lane(p with { Keys = [.. p.Keys] },
                StateRef.Define<Trace>($"trace_{i}", new(0, 0, "", 0, [], 0, -1)))).ToArray();
        (_profile, _links) = BindProfile(profile ?? MindProfile.Baseline);
    }

    /// <summary>业务方只能投递，扮演方只能观察。开窗、交接和反思均由编排方发起。</summary>
    /// <param name="builder">本角色的声明作用域。</param>
    public void Configure(PluginBuilder builder)
    {
        if (HasDynamics) builder.EvolveFromBefore(AnchorStart);
        builder.Grant("dynamics", "director", Access.Query);
        builder.Grant("journal", "director", Access.Query);
        if (_lanes.Any(l => l.Port.Personal)) builder.Grant("opinions", "director", Access.Query);
        builder.Grant("room", "lc.dm", Access.Query);
        builder.Grant("retained", "lc.dm", Access.Query);
        foreach (var lane in _lanes) builder.RegisterState(lane.Slot);
        foreach (var provider in _lanes.Select(l => l.Port.Source).Distinct(StringComparer.Ordinal))
            builder.Grant("notice", provider, Access.Invoke);
        builder.Grant("attention_span", _vigilance, Access.Invoke);
        builder.Grant("observe", "actor", Access.Query);
        builder.Grant("desk", "director", Access.Query);
        builder.Grant("prompts", "director", Access.Query);
        builder.Grant("stage_note", "director", Access.Execute);
        builder.Grant("current", "lc.dm", Access.Query);
        builder.Grant("preview", "lc.dm", Access.Query);
        builder.Grant("wake", "lc.dm", Access.Query);
        builder.Grant("watch", "lc.dm", Access.Query);
        foreach (string name in new[] { "open", "take", "reflect", "plan", "begin_attempt", "attend", "respond", "resume", "lose_pause" })
            builder.Grant(name, "lc.dm", Access.Invoke);
        builder.RequireCommand<Association, Recollection>("lc.memory.associate");
    }

    // 线上标识仅用于内部比对，拒绝嵌套路径。展示文字限制为单行，不能借换行伪造下一段叙述。
    private static bool Name(string value) => value is { Length: > 0 and <= 48 } &&
        value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');

    private static bool Sentence(string value, int max) => !string.IsNullOrWhiteSpace(value) && value.Length <= max &&
        !value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');

    private static long End(long now, long length) => now > long.MaxValue - length ? long.MaxValue : now + length;

    [Transaction("notice", Description = "接收一条已授权的主观投影"), Export]
    private bool Notice(PluginTransactionContext ctx, [Description("同主题单调投影")] Impression item)
    {
        // 1. 先绑定直接调用者。即使同一提供者被授予多个主题，也须逐一核对上限和机会种类。
        int index = Array.FindIndex(_lanes, l => l.Port.Source == ctx.Caller && l.Port.Topic == item.Topic);
        if (index < 0) return false;
        var lane = _lanes[index];
        var prior = ctx.States.Get(lane.Slot);
        if (item.Version <= prior.Version || item.Salience < 0 || item.Salience > lane.Port.Ceiling ||
            item.Tone != 0 && !lane.Port.AllowsTone || item.Tone < -item.Salience || item.Tone > item.Salience) return false;
        if (item.Salience == 0)
        {
            if (item.Text != "" || item.Lifetime != 0 || item.Options.Length != 0) return false;
        }
        else if (!Sentence(item.Text, 160) || item.Lifetime <= 0 ||
            item.Lifetime > TimeSpan.TicksPerDay * 7 && !(lane.Port.UntilReplaced && item.Lifetime == Perception.UntilChanged) ||
            item.Options.Length > 4 || item.Options.Any(o => !lane.Port.Keys.Contains(o.Key) ||
                o.Quantity is { } quantity && !quantity.Valid() ||
                o.Prepares is { } later && (later == o.Key || !lane.Port.Keys.Contains(later)) ||
                !Name(o.Target) || !Sentence(o.Phrase, 40) || o.Phrase != o.Phrase.Trim() ||
                o.Phrase.IndexOfAny(['「', '」', '。', '，', '；']) >= 0) ||
            item.Options.DistinctBy(o => (o.Key, o.Target)).Count() != item.Options.Length) return false;

        // 2. 新版本只替换当前线路。弱且不在焦点内的变化不能让正在推理的角色无故失去机会。
        if (!ValidMeasure(lane.Port, prior, item) || !PersonalEvidence(lane.Port, prior, item, ctx.Now.Ticks))
            return false;
        long now = ctx.Now.Ticks;
        // 个人变动须由当前尝试引起。观察变化本身不等于成功。
        if (item.Measure is { Change: not null } value && !CaptureChange(ctx, lane, item.Version, value)) return false;
        ctx.States.Set(lane.Slot, new(item.Version, End(now, item.Lifetime), item.Text,
            item.Salience, item.Options, now, -1, item.Tone, item.Measure?.Value, item.Person));
        if (HasDynamics && item.Salience == 0) EndFeeling(ctx, index);
        var mind = ctx.States.Get(_attention);
        if (mind.Active is { } active && (active.Attended.Contains(index) || item.Salience >= 85))
            ctx.States.Set(_attention, mind with { Active = null, Revisit = now });
        return true;
    }

    [Transaction("attention_span", Description = "调整当下可注意的主题数量"), Export]
    private void AttentionSpan(PluginTransactionContext ctx, [Description("零表示失去意识，最多四项")] int width)
    {
        if (width is < 0 or > 4) throw new ArgumentOutOfRangeException(nameof(width));
        var a = ctx.States.Get(_attention);
        if (a.Width != width) ctx.States.Set(_attention, a with { Width = width, Active = null, Revisit = ctx.Now.Ticks });
    }

    [Query("prompts", Description = "只向受信驱动提供本角色的静态提示定义"), Export]
    private MindPrompts Prompts(PluginQueryContext ctx) => _prompts;

    [Query("observe", Description = "读取当前有效的主观叙述"), Export]
    private Observation Observe(PluginQueryContext ctx) =>
        ctx.States.Get(_attention).Active is { } w && ctx.Now.Ticks < w.Until
            ? new(w.Number, _identity + "\n" + w.Story.Senses + w.Story.Feedback + w.Story.Memories +
                w.Story.Prospects + w.Story.Choices, w.Focus.Confirmation is not null)
            { Watching = w.Watching, CanPause = w.MayPause } : new(0, "");

    [Query("preview", Description = "仅允许编排者查看本轮已展示的选择，不消费窗口"), Export]
    private Preview PreviewWindow(PluginQueryContext ctx) =>
        ctx.States.Get(_attention).Active is { Watching: false } w && ctx.Now.Ticks < w.Until
            ? new(w.Number, w.Focus) : new(0, new([]));

    [Query("current", Description = "只核对某次机会在尝试时是否仍然存在"), Export]
    private bool Current(PluginQueryContext ctx, [Description("原轮冻结的依据")] Grounding item) =>
        IsCurrent(ctx, item);

    // 只读预检和尝试占用必须复用同一个版本、许可寿命和清醒门控判断。
    private bool IsCurrent(PluginReadContext ctx, Grounding item) =>
        ctx.States.Get(_attention).Width > 0 && StillOffered(ctx, item);

    private bool StillOffered(PluginReadContext ctx, Grounding item)
    {
        var lane = _lanes.FirstOrDefault(l => l.Port.Source == item.Source && l.Port.Topic == item.Topic);
        if (lane is null) return false;
        var trace = ctx.States.Get(lane.Slot);
        return trace.Version == item.Version && trace.Until == item.Until && ctx.Now.Ticks < trace.Until &&
            trace.Options.Contains(item.Option);
    }

    [Transaction("take", Description = "一次性消费此刻仍有效的窗口"), Export]
    private Focus Take(PluginTransactionContext ctx, [Description("适配器随原回答携带的轮号")] long turn,
        [Description("由本人提交并通过编排方核对的原句")] string text)
    {
        var a = ctx.States.Get(_attention);
        // 所有可改变焦点的写入都经由本插件同步撤窗。过期无需额外定时工作，按读取时刻再验。
        var w = a.Active;
        if (w is null || w.Watching || w.Number != turn || ctx.Now.Ticks >= w.Until)
        {
            ctx.Reject("Stale", "本轮感知已失效。");
            return new([]);
        }
        AcceptThought(ctx, w, text);
        Acknowledge(ctx, w.Focus.Reminder);
        AcknowledgeReturn(ctx, w);
        if (HasDynamics) AcknowledgeNeeds(ctx, w);
        // 只统计同一机会的连续核对。重复提议不会被当成本人的确认。
        var check = w.Focus.Confirmation;
        ctx.States.Set(_attention, a with { Active = null, Feedback = null, Recall = false, Subject = null,
            Previous = w.Attended, Clarify = false, Question = null, Checked = check,
            Checks = check is null ? 0 : check == a.Checked ? Math.Min(2, a.Checks + 1) : 1,
            Revisit = End(ctx.Now.Ticks, _rhythm.RevisitAfter.Ticks),
            ReadyAt = End(ctx.Now.Ticks, _rhythm.MinimumPause.Ticks) });
        return w.Focus;
    }

    [Transaction("reflect", Description = "记录本轮可确认的自身体验或回想要求"), Export]
    private void Reflect(PluginTransactionContext ctx, [Description("已过滤的主观反馈")] string text,
        [Description("是否主动回想")] bool recall, [Description("是否需要保持原焦点以便澄清")] bool clarify,
        [Description("本次待明确的原始机会，没有时为空")] Suggestion? candidate,
        [Description("已经核对终态的个人尝试，普通反思为空")] PersonalResult? result,
        [Description("角色明确选择的回想主题，仅本次唤回有效")] RecallSubject? subject)
    {
        var a = ctx.States.Get(_attention);
        // 真实终态可能恰好落在等待本人的途中表态时。终态优先，过时回答不再有控制权。
        if (result is not null && a.Active is { Watching: true }) a = a with { Active = null };
        if (!Sentence(text, 160) || a.Active is not null || a.Serial == 0 || a.Feedback is not null)
            throw new InvalidOperationException("不能覆盖未交付的反思。");
        if (subject is not null && (!recall || result is not null || candidate is not null ||
            !a.Previous.Any(i => _lanes[i].Port.Source == subject.Source && _lanes[i].Port.Topic == subject.Topic &&
                ctx.States.Get(_lanes[i].Slot).Options.Any(option => option.Phrase == subject.Phrase))))
            throw new InvalidOperationException("回想线索必须来自刚才真正注意到的主题。");
        if (candidate is not null && (candidate.Original.Length > 200 || candidate.Words?.Length > 96 ||
            candidate.Later && candidate.Words is not null || result is not null ||
            candidate.Follow is not null && (candidate.Words is not null || candidate.Later ||
                candidate.Follow.Option.Phrase == candidate.Item.Option.Phrase)))
            throw new InvalidOperationException("澄清不能包含确认结果或可延后发送的正文。");
        if (candidate is { Original.Length: > 0 } && a.Checks == 2 && a.Checked == candidate.Item)
        {
            text = $"“{candidate.Item.Option.Phrase}”仍未确认，暂时没有开始。";
            candidate = null;
            clarify = false;
        }
        var question = candidate is null ? null : new Question(a.Serial,
            Math.Min(Math.Min(candidate.Item.Until, candidate.Follow?.Until ?? long.MaxValue),
                End(ctx.Now.Ticks, 2 * TimeSpan.TicksPerMinute)), candidate);
        var cue = result is null ? null : RecordResult(ctx, result);
        if (result is not null)
        {
            EndEngagement(ctx, result);
            if (HasDynamics) HoldOutcome(ctx, result);
        }
        if (result is { Succeeded: true, Follow: { } then } && !Remember(ctx, then, immediate: true))
            text += "我暂时记不住后面的打算。";
        ctx.States.Set(_attention, a with { Feedback = new("lc.mind", "self", a.Serial, text, 65, ctx.Now.Ticks, cue),
            Recall = recall, Clarify = clarify, Question = question, Subject = subject });
    }
}
