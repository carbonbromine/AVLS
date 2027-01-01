// ============================================================================
// 模块分层：Domain / Dm（Avls.Life.Dm）
// 文件职责：定义独立语义解释的最小文字协议，严格解码有限分类及局部序号，不接触插件上下文。
// ============================================================================

using System.Text.Encodings.Web;
using System.Text.Json;

namespace Avls.Life.Dm;

/// <summary>可向解释服务披露的一项做法。序号由当前数组位置决定。</summary>
/// <param name="Phrase">此次已经向角色展示的原话。</param>
/// <param name="NeedsWords">完成这项做法需要角色自己提供明确引语。</param>
public sealed record MeaningOption(string Phrase, bool NeedsWords);

/// <summary>语义服务的全部输入，独立于扮演角色的上下文。</summary>
/// <param name="Utterance">本轮原话中用于指定意图的部分，不含显式引语正文。</param>
/// <param name="HasWords">是否已经由角色明确附上正文。</param>
/// <param name="Options">本轮已展示且有可信映射的做法，按展示顺序排列，至多十六项。</param>
/// <param name="Clarifying">可选的紧邻待澄清原句，仅在上一轮与此轮的可见映射完全相同时提供。</param>
public sealed record MeaningInput(string Utterance, bool HasWords, MeaningOption[] Options,
    string? Clarifying = null);

/// <summary>等待解释的原文和本地绑定信息。零号表示没有请求，不能把整个记录交给模型。</summary>
/// <param name="Turn">只用于原窗口关联。</param>
/// <param name="Text">待回送的完整原话，含可能的引语。</param>
/// <param name="Input">唯一可以交给独立服务的投影。</param>
/// <param name="Previous">只供支持澄清上下文的适配器使用的一句原话，不能携带引语正文。</param>
public sealed record MeaningRequest(long Turn, string Text, MeaningInput Input, string? Previous = null);

/// <summary>复合句的第二次独立判断。只能指向两个不同的原选项，不能填写未来参数或动作列表。</summary>
/// <param name="First">先考虑的做法序号，一基。零表示没有可确信的顺序。</param>
/// <param name="Then">成功后才提示重新考虑的另一项。未能拆分时必须也为零。</param>
public sealed record OrderedPair(int First, int Then);

/// <summary>不具执行权的解释。模型不能填写命令、目标、参数、次数、结果或置信特权。</summary>
/// <param name="Kind">有限语义类别，按精确小写值核验。</param>
/// <param name="Pick">唯一做法的一基序号，其余类别必须为零。</param>
/// <param name="Sequence">仅复合句允许附加顺序判断，空表示没有发起第二次解释。</param>
/// <param name="Cue">仅主动回想时指向一个可见主题，零为宽泛回忆，空表示未另行核对。不是行动序号。</param>
public sealed record Meaning(string Kind, int Pick, OrderedPair? Sequence = null, int? Cue = null)
{
    /// <summary>检查类别和序号的一致性，线上解析和事务提交各自检查一次。</summary>
    /// <param name="count">原窗口已公开做法的数量。</param>
    /// <returns>仅表示解释格式与选择范围合法。</returns>
    public bool Fits(int count) => count is >= 0 and <= 16 &&
        (Cue is null || Kind == "recall" && Cue >= 0 && Cue <= count) && (Sequence is null ||
        Kind == "multiple" && (Sequence is { First: 0, Then: 0 } ||
            Sequence.First > 0 && Sequence.First <= count && Sequence.Then > 0 && Sequence.Then <= count &&
            Sequence.First != Sequence.Then)) && Kind switch
    {
        "now" or "later" => Pick > 0 && Pick <= count,
        "wait" or "recall" or "ambiguous" or "multiple" or "negative" or "conditional" or "unsupported" => Pick == 0,
        _ => false
    };
}

/// <summary>在事务外、没有任何客户端的环境中解释当前一句话。</summary>
public interface IMeaningInterpreter
{
    /// <summary>解释一份只含当轮可见短语的输入。</summary>
    /// <param name="input">不包含窗口号、原始状态、执行键、记忆或身份信息。</param>
    /// <param name="cancellation">本次等待的独立取消信号。</param>
    /// <returns>可供编排方复核的语义建议。</returns>
    Task<Meaning> InterpretAsync(MeaningInput input, CancellationToken cancellation);
}

/// <summary>显式接受紧邻未决表述的解释者。未选择此接口的实现仍只收到当前原句和可见选项。</summary>
public interface IClarifyingInterpreter : IMeaningInterpreter { }

/// <summary>独立无历史语义服务。传输由装配者注入，不依赖 Agent 或特定模型提供方。</summary>
/// <remarks>仅在服务侧调用。推理输出需要通过格式核验、窗口复核和角色授权，不能作为动作参数。</remarks>
public sealed class MeaningInterpreter : IMeaningInterpreter
{
    private readonly Func<string, string, CancellationToken, Task<string>> _complete;
    private readonly Func<string, string, CancellationToken, Task<string>> _classify;
    private readonly bool _refine;
    private readonly bool _keepUnordered;
    private readonly MeaningPrompts _prompts;
    private static readonly JsonSerializerOptions Wire = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>使用独立的结构化语言通道，不接收工具、会话历史或模型主体凭证。</summary>
    /// <param name="complete">以固定说明、当轮数据和取消令牌请求一条完整 JSON 正文。</param>
    /// <param name="refine">是否允许复合句或主动回想追加一次核对。关闭时可单独测量首轮分类。</param>
    /// <exception cref="ArgumentNullException">没有提供调用实现。</exception>
    /// <param name="classify">可选的首轮核对实现。二次判断仍独立接收原始材料。</param>
    /// <param name="prompts">语义通道自己的要求，不接收角色提示。</param>
    /// <param name="keepUnordered">当两个合法范围内的序号无法组成顺序时，丢弃整对序号，只返回有效的复合分类。</param>
    public MeaningInterpreter(Func<string, string, CancellationToken, Task<string>> complete, bool refine = true,
        Func<string, string, CancellationToken, Task<string>>? classify = null, MeaningPrompts? prompts = null,
        bool keepUnordered = false)
    {
        _complete = complete ?? throw new ArgumentNullException(nameof(complete));
        _classify = classify ?? complete;
        _refine = refine;
        _keepUnordered = keepUnordered;
        _prompts = prompts ?? MeaningPrompts.Default;
    }

    /// <summary>只发送当次最小投影。无正文时至多追加一次核对，区分未来顺序和回忆主题。</summary>
    /// <param name="input">从编排者取得的可展示选项。</param>
    /// <param name="cancellation">驱动方的等待期限。</param>
    /// <returns>无业务授权的解释。</returns>
    /// <exception cref="InvalidDataException">输入超限或结构化回答不合规。</exception>
    /// <exception cref="OperationCanceledException">会话关闭或推理超时。</exception>
    public async Task<Meaning> InterpretAsync(MeaningInput input, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        if (input.Utterance.Length is < 1 or > 200 || input.Options.Length > 16 || input.Clarifying?.Length > 200 ||
            input.Options.Any(o => o.Phrase.Length is < 1 or > 40))
            throw new InvalidDataException("语义输入越界。");
        // 保持常用做法顺序稳定，当前原话放在变化较大的末段。没有澄清时保持原来的三字段投影。
        var data = new Dictionary<string, object>
        {
            ["options"] = input.Options.Select((o, i) => new { number = i + 1, phrase = o.Phrase, needsWords = o.NeedsWords }),
            ["hasWords"] = input.HasWords
        };
        if (input.Clarifying is { } previous) data["clarifying"] = previous;
        data["utterance"] = input.Utterance;
        string wire = JsonSerializer.Serialize(data, Wire);
        var answer = await _classify(_prompts.Instruction, wire, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        var primary = Parse(answer, input.Options.Length);
        if (!_refine || input.HasWords) return primary;
        if (primary.Kind == "recall" && input.Options.Length > 0)
        {
            // 历史始终留在 Memory。这里只核对本人问的是哪件事，不能通过回想字段得到行动授权。
            var hint = await _complete(_prompts.Retrieval, wire, cancellation).ConfigureAwait(false);
            cancellation.ThrowIfCancellationRequested();
            return Refine(primary, hint, input.Options.Length);
        }
        if (primary.Kind != "multiple" ||
            input.Options.Where(o => !o.NeedsWords).Select(o => o.Phrase).Distinct(StringComparer.Ordinal).Count() < 2)
            return primary;

        // 第二次调用只看同一份原始数据，不带上一次模型输出。两次请求共享截止，不能递归扩张。
        var ordered = await _complete(_prompts.Ordering, wire, cancellation).ConfigureAwait(false);
        cancellation.ThrowIfCancellationRequested();
        if (_keepUnordered)
        {
            // 多项分类已经独立核实。两个同号或一半为零不能决定先后，不能抽出其中一项。
            // 只承认完整、无额外字段、范围合法的二元组。越界、畸形和无效主分类仍须拒绝。
            var pair = ReadOrder(ordered);
            if (pair.First >= 0 && pair.Then >= 0 && pair.First <= input.Options.Length &&
                pair.Then <= input.Options.Length && !(primary with { Sequence = pair }).Fits(input.Options.Length))
                return primary;
        }
        return Refine(primary, ordered, input.Options.Length);
    }

    /// <summary>在独立核对过程中复用同一份严格解码。畸形、越界或互相冲突的字段都必须被拒绝。</summary>
    /// <param name="primary">尚未带有附加信息的首次分类。</param>
    /// <param name="answer">待核对的完整对象。</param>
    /// <param name="count">原投影中的可选短语数。</param>
    /// <returns>只能用于后续复核的语义解释。</returns>
    public static Meaning Refine(Meaning primary, string answer, int count)
    {
        if (primary is not { Pick: 0, Sequence: null, Cue: null, Kind: "multiple" or "recall" })
            throw new InvalidDataException("类别不允许二次解释。");
        var refined = primary.Kind == "recall" ? primary with { Cue = ReadCue(answer) } :
            primary with { Sequence = ReadOrder(answer) };
        if (!refined.Fits(count)) throw new InvalidDataException("二次建议超出当前有效范围。");
        return refined;
    }

    private static int ReadCue(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 512) throw new InvalidDataException("回想回答无效。");
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2 });
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 1 &&
                root.TryGetProperty("cue", out var cue) && cue.ValueKind == JsonValueKind.Number && cue.TryGetInt32(out int index))
                return index;
        }
        catch (JsonException) { throw new InvalidDataException("回想回答不是完整对象。"); }
        throw new InvalidDataException("回想回答字段无效。");
    }

    // 不接受部分顺序或模型自带的其余字段。是否真的能提示这对做法还由提交根重新判断。
    private static OrderedPair ReadOrder(string json)
    {
        if (string.IsNullOrWhiteSpace(json) || json.Length > 512) throw new InvalidDataException("顺序回答无效。");
        try
        {
            using var document = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 2 });
            var root = document.RootElement;
            if (root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 2 &&
                root.TryGetProperty("first", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetInt32(out int first) &&
                root.TryGetProperty("then", out var b) && b.ValueKind == JsonValueKind.Number && b.TryGetInt32(out int then))
                return new(first, then);
        }
        catch (JsonException) { throw new InvalidDataException("顺序回答不是完整对象。"); }
        throw new InvalidDataException("顺序回答字段无效。");
    }

    /// <summary>检查结构、精确字段、重复键、整数和本地候选范围。没有默认选项。</summary>
    /// <param name="answer">未截断的 JSON 对象字符串，最多五百一十二字符。</param>
    /// <param name="count">本轮公开的候选数。</param>
    /// <returns>经格式验证的纯数据。</returns>
    /// <exception cref="InvalidDataException">解析失败、字段非法或序号不匹配。</exception>
    public static Meaning Parse(string answer, int count)
    {
        if (string.IsNullOrWhiteSpace(answer) || answer.Length > 512)
            throw new InvalidDataException("解释正文为空或超限。");
        try
        {
            using var document = JsonDocument.Parse(answer, new JsonDocumentOptions { MaxDepth = 2 });
            var root = document.RootElement;
            // 两个不同的必填属性同时存在且恰好出现两项，防止同名覆盖及附加可执行字段。
            if (root.ValueKind == JsonValueKind.Object && root.EnumerateObject().Count() == 2 &&
                root.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String &&
                root.TryGetProperty("pick", out var p) && p.ValueKind == JsonValueKind.Number && p.TryGetInt32(out int n))
            {
                var meaning = new Meaning(k.GetString()!, n);
                if (meaning.Fits(count)) return meaning;
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new InvalidDataException("无法解码解释。");
        }
        throw new InvalidDataException("解释不满足有限协议。");
    }
}
