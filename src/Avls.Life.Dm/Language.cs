// ============================================================================
// 模块分层：Domain / Dm（Avls.Life.Dm）
// 文件职责：只解释完整肯定句和受限引语，将歧义、未知行为和认知动作分别交还编排层。
// ============================================================================

using Avls.Life.Mind;

namespace Avls.Life.Dm;

/// <summary>提供者、主题、机会类别三者共同约束的静态翻译规则。</summary>
/// <param name="Source">实际送达证据的插件。</param>
/// <param name="Topic">已登记的感知主题。</param>
/// <param name="Key">该主题允许的机会类别。</param>
/// <param name="Action">受信 Activity 清单中的动作键。</param>
/// <param name="Aliases">可接受的等价肯定句，须保持动作和对象语义，不得含否定或承诺其他效果。</param>
/// <param name="QuotedText">为真时只接受带一段明确引语的句子，正文只能填充文本字段。</param>
/// <param name="DirectQuote">当解释服务与本人完整动作短语逐字一致且对象唯一，能否直接采用本人明确附上的原话。</param>
/// <param name="OptionalQuote">行动可原样附带一句话。正文不改变目标或参数，没有附言时提交空文本。</param>
public sealed record Route(string Source, string Topic, string Key, string Action, string[] Aliases, bool QuotedText = false,
    bool DirectQuote = false, bool OptionalQuote = false)
{
    // 请求中的正文位只说明本轮所需的参数形状。解释者始终拿不到引语。
    internal bool NeedsText(bool supplied) => QuotedText || OptionalQuote && supplied;
}

/// <summary>只交给调度者的阶段证据。是否接纳与业务结果分开记录。</summary>
/// <param name="Turn">最近一次已消费的轮次，没有时为零。</param>
/// <param name="Stage">解释、在办、核对或终态分类。</param>
/// <param name="ActivityId">最近本轮的活动号，未创建为零。</param>
/// <param name="OperationKey">Activity 预留或已使用的尝试键，尚未取得时为零。仅凭此键不能证明已开工。</param>
/// <param name="Action">已绑定动作，无动作时为空字符串。</param>
public sealed record Review(long Turn, string Stage, long ActivityId, long OperationKey, string Action);

// 参数只来自冻结目标、原句的显式引语和装配表。诊断码留在服务侧。
internal sealed record Reading(string Kind, string Feedback, Grounding? Evidence = null,
    Route? Route = null, string? Quote = null, bool Later = false, Grounding? Follow = null,
    RecallSubject? Subject = null);

internal static class Language
{
    // 一次只去除一个人称前缀和一句收尾标点。不能用关键词包含关系吞掉条件、否定或第二个动作。
    private static string Affirmation(string sentence)
    {
        string text = sentence.Trim();
        if ((text.EndsWith('。') || text.EndsWith('！') || text.EndsWith('.')) &&
            (text.IndexOfAny(['：', ':']) < 0 || text is [.., '」' or '”', _])) text = text[..^1].TrimEnd();
        foreach (string prefix in new[] { "我打算先", "我决定先", "我想先", "我准备先", "我现在先", "我现在", "我准备", "我打算", "我决定", "我先", "我要", "我想", "我", "现在先", "现在", "先" })
            if (text.StartsWith(prefix, StringComparison.Ordinal)) return text[prefix.Length..].Trim();
        return text;
    }

    // 相似度只能生成问题，永远不直接签发决定。只在动词起点相同且短语完整按序出现时询问。
    // 否定、条件、并列和引语一律不推测；这些拦截只是减少误问，真正的授权仍需下一轮明确确认。
    private static bool MaySuggest(string text) => text.Length is > 1 and <= 48 &&
        text.All(char.IsLetterOrDigit) && !text.Any(c => "不没别勿再或若但后和并".Contains(c)) &&
        !text.Contains("如果", StringComparison.Ordinal);

    private static bool Ordered(string text, string phrase)
    {
        if (phrase.Length < 2 || phrase.Length >= text.Length || phrase[0] != text[0]) return false;
        int cursor = 0;
        foreach (char c in text)
            if (c == phrase[cursor] && ++cursor == phrase.Length) return true;
        return false;
    }

    internal static Reading Interpret(string input, Focus focus, IReadOnlyDictionary<(string, string, string), Route> routes)
    {
        string text = Affirmation(input);
        if (text is "先等等" or "等等" or "等一等" or "先等一等" or "再等等") return new("Wait", "");
        if (text is "回想一下" or "仔细回想一下") return new("Recall", "我试着回忆以前的事。");
        if (text is "确认这样做" or "就这样做")
        {
            // 仅下一轮、同一版本、同一目标且仍在注意中才可确认。不能借确认句填充正文。
            if (focus.Confirmation is { } g && focus.Items.Contains(g) &&
                routes.TryGetValue((g.Source, g.Topic, g.Option.Key), out var route) && !route.QuotedText)
                return new("Act", "", g, route);
            return new("Unsupported", "我没有可以直接确认的做法，需要重新选择。");
        }

        // 1. 只允许闭合引语或动词后的明确冒号。其后即使是另一条命令也只作正文。
        string? quote = null;
        int start = text.IndexOfAny(['「', '“']);
        int colon = text.IndexOfAny(['：', ':']);
        if (start >= 0 && text.EndsWith(text[start] == '「' ? '」' : '”'))
        {
            quote = text[(start + 1)..^1].Trim();
            text = text[..start].TrimEnd(' ', '：', ':');
        }
        else if (colon > 0)
        {
            quote = text[(colon + 1)..].Trim();
            text = text[..colon].TrimEnd();
        }
        if (quote is not null && (quote.Length is < 1 or > 96 || quote.IndexOfAny(['「', '」', '“', '”']) >= 0))
            return new("Clarify", "我还没想清楚具体要说哪一句话。");

        // 2. 同句命中两个可见对象时，禁止依赖集合顺序替角色决定。看不到的对象不参与推断。
        List<Reading> matches = [];
        foreach (var item in focus.Items)
        {
            if (!routes.TryGetValue((item.Source, item.Topic, item.Option.Key), out var route)) continue;
            if (text != item.Option.Phrase && !route.Aliases.Contains(text, StringComparer.Ordinal)) continue;
            if (quote is null && item.Option.Quantity is { } quantity)
                matches.Add(new("Clarify", quantity.Guidance(item.Option.Phrase)));
            else if (route.NeedsText(quote is not null) != (quote is not null))
                matches.Add(new("Clarify", route.QuotedText ? "我得先说清做法，再用冒号接上要说的原话。" : "这个做法用不着附上一段话。"));
            else matches.Add(new("Act", "", item, route, quote));
        }
        if (matches.Count == 0 && quote is not null && focus.Items.Where(item =>
            routes.TryGetValue((item.Source, item.Topic, item.Option.Key), out var rule) && rule.QuotedText)
            .ToArray() is [var recipient])
            return new("Clarify", $"我还没说清要对谁开口。如果要“{recipient.Option.Phrase}”，先照这句说，再用冒号接上原话。");
        if (matches.Count == 0 && (text.Contains("然后", StringComparison.Ordinal) ||
            text.Contains("，再", StringComparison.Ordinal) || text.Contains("，接着", StringComparison.Ordinal)))
            return new("Compound", "我把几件事混在一起了。先明确一件眼下要做的事，其余等有了结果再考虑。");
        if (matches.Count == 0 && quote is null && MaySuggest(text))
        {
            var nearby = focus.Items.Where(item =>
                routes.TryGetValue((item.Source, item.Topic, item.Option.Key), out var rule) && !rule.QuotedText &&
                (Ordered(text, item.Option.Phrase) || rule.Aliases.Any(alias => Ordered(text, alias)))).ToArray();
            if (nearby is [var one] && focus.Items.Count(x => x.Option.Phrase == one.Option.Phrase) == 1)
                return new("Proposed", $"我刚才没说清。我的意思是“{one.Option.Phrase}”吗？如果是，我可以说“确认这样做”，也可以另作选择。", one);
        }
        return matches.Count switch
        {
            1 => matches[0],
            > 1 => new("Ambiguous", "有几种做法都说得通，我得明确选哪一个。"),
            _ => new("Unsupported", "我没能把这个想法付诸行动，先挑一件眼下能做的事说清楚吧。")
        };
    }
}
