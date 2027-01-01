// ============================================================================
// 模块分层：Domain / Dm（Avls.Life.Dm）
// 文件职责：冻结待解释原话，核对迟到建议并发起必要的语义澄清。任何网络调用都在事务根外发生。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Mind;

namespace Avls.Life.Dm;

public sealed partial class DmPlugin
{
    // 原文由 actor 登记。服务只能按同一窗口和原句交回分类，不能借模型重试重写角色决定。
    private sealed record Draft(long Turn, string Text);
    private readonly StateRef<Draft> _draft = StateRef.Define<Draft>("draft", new(0, ""));
    private static readonly MeaningRequest NoRequest = new(0, "", new("", false, []));
    private sealed record Unclear(long Turn, long Until, string Head, Grounding[] Items);
    private readonly StateRef<Unclear> _unclear = StateRef.Define<Unclear>("unclear", new(0, 0, "", []));

    // 解释者最多延续一个问题。保存的是本人上一次无正文的未决表述，绝不把旧答案当作当前命令。
    private void RememberQuestion(PluginTransactionContext ctx, long turn, string input, Focus focus, Reading reading)
    {
        long limit = TimeSpan.TicksPerMinute * 2;
        long until = ctx.Now.Ticks > long.MaxValue - limit ? long.MaxValue : ctx.Now.Ticks + limit;
        bool pending = reading.Kind is "Ambiguous" or "Clarify" or "Compound" or "Proposed";
        var next = pending && focus.Items.Length > 0 && Split(input, out var head, out var words) &&
            words is null && head.Length > 0 && Statement(head) is not ("确认这样做" or "放下这件事")
            ? new Unclear(turn, until, head, focus.Items) : new Unclear(0, 0, "", []);
        ctx.States.Set(_unclear, next);
    }

    private static Preview Peek(PluginQueryContext ctx) =>
        ctx.Query(new("lc.mind.preview")).Result.ReadAs<Preview>();

    private void DiscardStale(PluginTransactionContext ctx)
    {
        var draft = ctx.States.Get(_draft);
        if (draft.Turn == 0 || Peek(ctx).Turn == draft.Turn) return;
        ctx.States.Set(_draft, new(0, ""));
        ctx.States.Set(_review, new(draft.Turn, "Stale", 0, 0, ""));
    }

    // 显式控制语句必须在本轮展示。自由表达一律交给解释服务，不走本地别名和子串逻辑。
    private static string Statement(string text) => text.EndsWith('。') ? text[..^1].TrimEnd() : text;

    private bool Reserve(PluginTransactionContext ctx, long turn, string input)
    {
        var preview = Peek(ctx);
        if (preview.Turn != turn || turn == 0)
        {
            ctx.Reject("Stale", "本轮感知已失效。");
            return true;
        }
        var draft = ctx.States.Get(_draft);
        if (draft.Turn != 0)
        {
            if (draft.Turn != turn || draft.Text != input) ctx.Reject("Conflict", "本轮正在核对另一句话。");
            return true;
        }
        if (Statement(input) is "确认这样做" or "放下这件事" || ActionChoice.IsDiscard(Statement(input)) ||
            !Split(input, out var head, out _) || head.Length == 0) return false;
        ctx.States.Set(_draft, new(turn, input));
        ctx.States.Set(_review, new(turn, "Interpreting", 0, 0, ""));
        return true;
    }

    private Reading ControlReading(string input, Focus focus)
    {
        if (Statement(input) == "放下这件事" && focus.Reminder > 0) return new("Released", "");
        if (Statement(input) == "确认这样做" && focus.Confirmation is { } item &&
            focus.Items.Contains(item) && focus.Items.Count(x => x.Option.Phrase == item.Option.Phrase) == 1 &&
            _routes.TryGetValue((item.Source, item.Topic, item.Option.Key), out var route) &&
            route.NeedsText(focus.Words is not null) == (focus.Words is not null))
        {
            if (focus.Later && focus.Words is null && !route.QuotedText) return new("Deferred", "");
            if (!focus.Later && (focus.Follow is null ||
                    focus.Words is null && !route.QuotedText && DistinctSteps(focus, item, focus.Follow)))
                return new("Act", "", item, route, focus.Words, Follow: focus.Follow);
        }
        // 原文只填了正文，缺少做法。只有一个可接收该字段的机会时，可以询问是否相合。
        // 即使候选完全唯一也不在此处绑定行动，正文只在紧邻有效窗口内供本人重新核对。
        if (Split(input, out var head, out var words) && head.Length == 0 && words is not null)
        {
            var candidates = Options(focus).Where(x => _routes[(x.Source, x.Topic, x.Option.Key)].QuotedText).ToArray();
            if (candidates is [var recipient] &&
                focus.Items.Count(x => x.Option.Phrase == recipient.Option.Phrase) == 1 &&
                !focus.Items.Any(x => x.Option.Phrase == Statement(words)))
                return new("Proposed", "我还得核对这句话的用途。", recipient, Quote: words);
            return new("Clarify", "我还得明确要对谁说这句话，不能只留下原话。");
        }
        return new("Clarify", "我还需要把这次的选择或要说的原话讲清楚。");
    }

    // 只允许一对完整引号或一个明确的冒号分隔。引号后的说明仍属于行动描述，不能悄悄丢掉条件或后续要求。
    /// <summary>仅重建旧录制时启用。早期协议将任何未加引号的第一个冒号视为正文起点。</summary>
    /// <value>默认保留数字内部的半角和全角冒号。</value>
    public bool LegacyBodySeparator { get; init; }

    // 数字间的冒号属于原表述。继续查找真正的正文分隔符，避免把时刻切开，
    // 也不能把随后引用的正文送给解释服务。显式引号的优先级仍高于冒号。
    private int BodySeparator(string text)
    {
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] is not ('：' or ':')) continue;
            if (!LegacyBodySeparator && i > 0 && i + 1 < text.Length &&
                char.IsDigit(text[i - 1]) && char.IsDigit(text[i + 1])) continue;
            return i;
        }
        return -1;
    }

    private bool Split(string text, out string head, out string? words)
    {
        head = text;
        words = null;
        int index = text.IndexOfAny(['「', '“', '」', '”']);
        string tail;
        if (index >= 0)
        {
            if (text[index] is not ('「' or '“')) return false;
            int end = text.IndexOf(text[index] == '「' ? '」' : '”', index + 1);
            if (end < 0) return false;
            var rest = text[(end + 1)..].Trim();
            if (rest.IndexOfAny(['「', '“', '」', '”']) >= 0) return false;
            tail = text[(index + 1)..end].Trim();
            var before = text[..index].TrimEnd(' ', '：', ':');
            head = rest is "" or "。" ? before : (before + " " + rest).Trim();
        }
        else
        {
            index = BodySeparator(text);
            if (index < 0) return true;
            head = text[..index].Trim();
            if (head.Length == 0) return false;
            tail = text[(index + 1)..].Trim();
        }
        if (tail.Length is < 1 or > 96 || tail.IndexOfAny(['「', '」', '“', '”']) >= 0) return false;
        words = tail;
        return true;
    }

    private Grounding[] Options(Focus focus) => focus.Items.Where(x =>
        _routes.ContainsKey((x.Source, x.Topic, x.Option.Key))).ToArray();

    // 先后两件事必须分别唯一、都在当前注意中且无需附言。后续项即使在场，也不会被写入 Activity 步骤。
    private bool DistinctSteps(Focus focus, Grounding first, Grounding then)
    {
        bool Single(Grounding item) => focus.Items.Contains(item) &&
            focus.Items.Count(x => x.Option.Phrase == item.Option.Phrase) == 1 &&
            _routes.TryGetValue((item.Source, item.Topic, item.Option.Key), out var route) && !route.QuotedText;
        return first.Option.Phrase != then.Option.Phrase && Single(first) && Single(then);
    }

    [Query("meaning_request", Description = "只读取得当前仍有效的语义请求"), Export]
    private MeaningRequest Request(PluginQueryContext ctx)
    {
        var draft = ctx.States.Get(_draft);
        if (draft.Turn == 0) return NoRequest;
        var view = Peek(ctx);
        if (view.Turn != draft.Turn || !Split(draft.Text, out string head, out var words)) return NoRequest;
        var options = Options(view.Focus).Select(x => new MeaningOption(x.Option.Phrase,
            _routes[(x.Source, x.Topic, x.Option.Key)].NeedsText(words is not null))).ToArray();
        var prior = ctx.States.Get(_unclear);
        string? previous = prior.Turn == draft.Turn - 1 && ctx.Now.Ticks < prior.Until &&
            view.Focus.Items.SequenceEqual(prior.Items) ? prior.Head : null;
        return new(draft.Turn, draft.Text, new(head, words is not null, options), previous);
    }

    [Transaction("resolve", Modes = Access.Execute, Consumable = true, Description = "复核原角色意图及一份有限解释"), Export]
    private void Resolve(PluginTransactionContext ctx, [Description("原窗口")] long turn,
        [Description("角色登记的原文")] string text, [Description("独立模型的受限分类")] Meaning meaning)
    {
        // 1. 已接纳的解释可原样重放，但不能用另一份解释重复执行或改变已作出的决定。
        if (ctx.States.Get(_log).FirstOrDefault(x => x.Turn == turn) is { } prior)
        {
            if (prior.Text != text || prior.Meaning != meaning) ctx.Reject("Conflict", "解释与已消费原文冲突。");
            return;
        }
        var draft = ctx.States.Get(_draft);
        if (turn <= 0 || draft.Turn != turn || draft.Text != text || Peek(ctx).Turn != turn ||
            CheckPause(ctx) is { Kind: not "Held" })
        {
            ctx.Reject("Stale", "原话或观察已经失效。");
            return;
        }

        // 2. 重建原选项顺序，严格验证本地序号。拒绝会回滚消费和日志，重试仍须使用原话。
        var focus = Take(ctx, turn, text);
        var options = Options(focus);
        if (!meaning.Fits(options.Length) || !Split(text, out var head, out var words))
        {
            ctx.Reject("Invalid", "解释与当前选择不符。");
            return;
        }
        ctx.States.Set(_draft, new(0, ""));
        Commit(ctx, turn, text, focus, Bind(meaning, focus, options, head, words), meaning);
    }

    private Reading Bind(Meaning meaning, Focus focus, Grounding[] options, string head, string? words)
    {
        // 主动回想只把当前主题交给 Mind，不携带目标和动作映射，不能复用选择路径。
        if (meaning is { Kind: "recall", Cue: > 0 } && words is null)
        {
            var cue = options[meaning.Cue.Value - 1];
            if (focus.Items.Count(x => x.Option.Phrase == cue.Option.Phrase) != 1)
                return new("Ambiguous", "我还没弄清想回顾的是哪件事。");
            return new("Recall", $"我试着回忆与“{cue.Option.Phrase}”有关的事。",
                Subject: new(cue.Source, cue.Topic, cue.Option.Phrase));
        }
        // 模型无法通过类别创建新参数、延后发言、代替角色确认，也没有置信度可跳过下一轮授权。
        if (meaning.Sequence is { First: > 0, Then: > 0 } order && words is null)
        {
            var first = options[order.First - 1];
            var then = options[order.Then - 1];
            if (DistinctSteps(focus, first, then))
                return new("Proposed", "我得再核对这两件事的先后。", first, Follow: then);
        }
        if (meaning.Pick == 0) return meaning.Kind switch
        {
            "wait" when words is null => new("Wait", ""),
            "recall" when words is null => new("Recall", "我试着回忆以前的事。"),
            "ambiguous" => new("Ambiguous", "还说不准具体是哪件事、哪个对象或哪一句原话，我得再想清楚。"),
            "multiple" => new("Compound", "我同时想了几件事，眼下先决定一件吧。"),
            "negative" => new("Negative", "我没有选择做这件事。"),
            "conditional" => new("Conditional", "这只是设想，我还没有作决定。"),
            _ => new("Unsupported", "这个想法目前还不能付诸行动。")
        };
        var item = options[meaning.Pick - 1];
        var route = _routes[(item.Source, item.Topic, item.Option.Key)];
        if (focus.Items.Count(x => x.Option.Phrase == item.Option.Phrase) != 1)
            return new("Ambiguous", "我还分不清说的是哪个对象。");
        if (words is null && item.Option.Quantity is { } quantity)
            return new("Clarify", quantity.Guidance(item.Option.Phrase));
        if (route.NeedsText(words is not null) != (words is not null) || words is not null && meaning.Kind == "later")
            return new("Clarify", "我得先决定当下的做法。只有要说话时才附上明确的原话。");

        // 唯一直接路径是角色已经逐字指明一项做法，且独立解释一致。其余建议仅生成澄清，不提交活动。
        if (meaning.Kind == "now" && (words is null || route.DirectQuote) && Statement(head) == item.Option.Phrase)
            return new("Act", "", item, route, words);
        return new("Proposed", "我得核对一下刚才的意思。", item, Quote: words, Later: meaning.Kind == "later");
    }
}
