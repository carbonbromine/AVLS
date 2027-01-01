// ============================================================================
// 模块分层：Domain / Agent（Avls.Life.Agent）
// 文件职责：按调用者提供的提示、历史和权限驱动一轮工具对话，阻止循环、混合回答及越权调用。
// ============================================================================

namespace Avls.Life.Agent;

/// <summary>由代码定义的本地工具说明。语言服务只能提出调用，不持有委托或调用身份。</summary>
/// <param name="Name">稳定的本地函数名。</param>
/// <param name="Description">用途与边界。</param>
/// <param name="Parameters">固定的参数对象格式，仍由工具独立验证。</param>
public sealed record AgentTool(string Name, string Description, string Parameters);

/// <summary>服务发回的一次工具请求。</summary>
/// <param name="Id">只供这一段对话配对，不能映射到业务编号。</param>
/// <param name="Name">必须属于本次公开的白名单。</param>
/// <param name="Arguments">尚未认可的参数正文。</param>
public sealed record ToolCall(string Id, string Name, string Arguments);

/// <summary>同一次工具回答和逐项配对的本地文字。随整轮封存时保留原始次序。</summary>
/// <param name="Calls">经过检查的独立请求。</param>
/// <param name="Answers">与请求顺序一致的纯文字结果。</param>
public sealed record ToolExchange(ToolCall[] Calls, string[] Answers)
{
    // 这两个字段只在协议内部用于对话续接，不能成为工具参数或出现在默认对象打印中。
    internal string? ReasoningContent { get; init; }
    internal string? AssistantContent { get; init; }
}

/// <summary>一个完整且有界的语言输入。工具、固定说明与正文前缀在同一轮内不变。</summary>
/// <param name="Instruction">系统要求，不能包含业务插件动态文字。</param>
/// <param name="Content">按稳定程度排列的当前资料。</param>
/// <param name="Tools">本轮可用的工具定义。</param>
/// <param name="History">当前一轮内已完成的工具调用，不含其他会话。</param>
/// <param name="Choice">必须调用、指定函数或禁止调用。</param>
/// <param name="Json">是否要求最终正文为一个对象。</param>
public sealed record AgentPrompt(string Instruction, string Content, AgentTool[] Tools, ToolExchange[] History,
    string Choice, bool Json)
{
    /// <summary>本次固定使用的先前完整轮次，只能出现在系统说明之后、当前资料之前。</summary>
    /// <value>空引用表示未启用跨轮历史。</value>
    public PromptPrefix? Prior { get; init; }

    /// <summary>当前通道是否请求原生思考并延续原始返回。</summary>
    /// <value>默认关闭，不从提示文字中推断。</value>
    public bool Thinking { get; init; }

    /// <summary>请求服务各阶段采用一致的工具声明方式。模型提议仍必须满足本地 Choice。</summary>
    /// <value>在支持自动选择的服务上可减少因切换远端工具约束而改变的前缀。</value>
    public bool StableTools { get; init; }

    /// <summary>为受信模型适配器生成有序的对话消息，不依赖特定模型、连接或业务模板。</summary>
    /// <remarks>显式导出包含私有续接字段。只用于同一主体的请求，禁止写入诊断或转交其他通道。</remarks>
    /// <returns>只读消息数组，依次为固定说明、先前整轮、当前资料和本轮工具往返。</returns>
    /// <exception cref="InvalidDataException">输入越界、工具未配对或混合了不同思考模式。</exception>
    public System.Text.Json.JsonElement ExportMessages() =>
        System.Text.Json.JsonSerializer.SerializeToElement(ComposeMessages(), ChatMessages.Transport);

    // 内置适配器可以直接把同一份消息嵌进请求，避免为长前缀构建两遍 JSON。
    internal List<object> ComposeMessages()
    {
        if (string.IsNullOrWhiteSpace(Instruction) || Instruction.Length > 2400 ||
            string.IsNullOrWhiteSpace(Content) || Content.Length > 6500 || History is null or { Length: > 2 })
            throw new InvalidDataException("消息内容或工具回合数越界。");
        if (History.Any(h => h is null || (h.ReasoningContent is not null) != Thinking) ||
            Prior?.Turns.Any(t => t.Thinking != Thinking) == true)
            throw new InvalidDataException("不能混用不同思考模式的消息。");
        List<object> messages = [new { role = "system", content = Instruction }];
        Prior?.AppendTo(messages);
        messages.Add(new { role = "user", content = Content });
        ChatMessages.AddTools(messages, History);
        return messages;
    }
}

/// <summary>最终正文与工具提议严格二选一。供应方单独返回的续接字段不参与业务解析。</summary>
/// <param name="Text">服务端最终回答的原始文字，工具阶段为空串。</param>
/// <param name="Calls">仅在要求工具时非空。</param>
public sealed record AgentReply(string Text, ToolCall[] Calls)
{
    /// <summary>供应方明确返回的原生思考字段，仅用于同一主体的私有历史回传。</summary>
    /// <value>关闭原生思考时为空引用。禁止作为普通正文、工具参数或诊断输出。</value>
    [System.Text.Json.Serialization.JsonIgnore]
    public string? ReasoningContent { get; init; }

    /// <summary>工具提议阶段原始的空正文表示，保留空引用与空白字符串的差别。</summary>
    /// <value>只在工具调用的助手消息上有效。</value>
    public string? AssistantContent { get; init; }

    /// <summary>只描述回复形状，避免一般诊断输出模型生成的个人材料。</summary>
    /// <returns>正文长度与调用数。</returns>
    public override string ToString() => $"AgentReply({Text.Length}, {Calls.Length})";
}

// 只有受信本地工具才可提出补问。无结果的第一次提议不会被应用，第二次必须是同一函数的新调用。
/// <summary>本地工具返回的受限反馈。只有调用方可以要求一次补正。</summary>
/// <param name="Text">待加入当前对话的结果。</param>
/// <param name="AskAgain">仅在首次提议未被接纳且必须调用同一工具修正时为真。</param>
public sealed record ToolAnswer(string Text, bool AskAgain = false);

/// <summary>无状态的工具对话传输。只有已声明的本地工具可以被上层解释。</summary>
public interface IAgentModel
{
    /// <summary>发出一次调用，不能自行执行函数或自动重试。</summary>
    /// <param name="prompt">此角色或解释服务的独立请求。</param>
    /// <param name="cancellation">整个决策共享的取消及截止信号。</param>
    /// <returns>待程序核对的回答或函数请求。</returns>
    Task<AgentReply> RespondAsync(AgentPrompt prompt, CancellationToken cancellation);
}

/// <summary>一轮短期工具对话。最多两个工具回合和一次最终回答，工具只读或产生待核对的局部提议。</summary>
/// <remarks>每次决策新建，拒绝并发推进和重复完成。仅本地明确要求补正时可以重新提议同一工具。</remarks>
public sealed class ToolDialog
{
    private readonly IAgentModel _model;
    private readonly string _instruction;
    private readonly string _content;
    private readonly AgentTool[] _tools;
    private readonly List<ToolExchange> _history = [];
    private readonly HashSet<string> _ids = new(StringComparer.Ordinal);
    private readonly HashSet<string> _used = new(StringComparer.Ordinal);
    private int _busy;
    private bool _finished;
    private string? _amend;
    private readonly PromptPrefix? _prior;
    private readonly bool _thinking;
    private AgentReply? _last;
    private bool _sealed;

    /// <summary>固定本轮所有请求的工具声明方式，是否接纳回答仍按本地阶段校验。</summary>
    /// <value>默认由远端同时提供阶段约束。启用时每次都使用相同的自动选择参数。</value>
    public bool StableTools { get; init; }

    // 字面量可能含有无法解码的 Unicode 转义。对模型正文和工具实参保持一致的拒绝语义。
    /// <summary>严格读取 JSON 文字。模型返回的非法字符不能静默替换。</summary>
    /// <param name="value">待检查的字段。</param>
    /// <returns>原始文字，非字符串时为空引用。</returns>
    /// <exception cref="InvalidDataException">无法解码的字符转义。</exception>
    public static string? ReadText(System.Text.Json.JsonElement value)
    {
        if (value.ValueKind != System.Text.Json.JsonValueKind.String) return null;
        try { return value.GetString(); }
        catch (InvalidOperationException) { throw new InvalidDataException("回答含有无效文字。"); }
    }

    /// <summary>冻结这次交互的说明、资料和工具表。不同用途不能在一轮内换表。</summary>
    /// <param name="model">本次会话的独立传输。</param>
    /// <param name="instruction">不带动态数据的稳定说明。</param>
    /// <param name="content">已按权限筛选的文字。</param>
    /// <param name="tools">不超过四种已知工具，名称必须唯一。</param>
    /// <exception cref="ArgumentNullException">缺少服务。</exception>
    /// <exception cref="InvalidDataException">内容或工具数量、名称、长度不符合协议。</exception>
    public ToolDialog(IAgentModel model, string instruction, string content, params AgentTool[] tools)
        : this(model, instruction, content, null, false, tools) { }

    /// <summary>为本轮绑定固定历史。后续请求只能在其末尾追加本轮新消息。</summary>
    /// <param name="model">本次对话的独立传输。</param>
    /// <param name="instruction">本次固定说明。</param>
    /// <param name="content">已经填充的本轮资料。</param>
    /// <param name="prior">相同主体、模板和推理设置下的历史快照。</param>
    /// <param name="thinking">是否要求服务提供原生思考续接字段。</param>
    /// <param name="tools">可信工具声明。</param>
    /// <exception cref="ArgumentNullException">缺少模型。</exception>
    /// <exception cref="InvalidDataException">输入超限或工具表无效。</exception>
    public ToolDialog(IAgentModel model, string instruction, string content, PromptPrefix? prior, bool thinking,
        params AgentTool[] tools)
    {
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _prior = prior;
        _thinking = thinking;
        if (string.IsNullOrWhiteSpace(instruction) || instruction.Length > 2400 ||
            string.IsNullOrWhiteSpace(content) || content.Length > 6500 || tools.Length > 4 ||
            tools.Any(t => string.IsNullOrWhiteSpace(t.Name) || t.Name.Length > 48 ||
                t.Name is "none" or "required" || !t.Name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_') ||
                t.Description.Length > 400 || t.Parameters.Length > 1600) ||
            tools.DistinctBy(t => t.Name, StringComparer.Ordinal).Count() != tools.Length)
            throw new InvalidDataException("对话内容或工具表越界。");
        // 跨平台签出时原始多行字符串的换行会变化。固定系统前缀，不改写任何使用者正文或工具实参。
        _instruction = instruction.ReplaceLineEndings("\n");
        _content = content;
        _tools = [.. tools];
    }

    private async Task<AgentReply> Request(string choice, bool json, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_finished) throw new InvalidOperationException("该次对话已关闭。");
        // 实现方拿到独立副本，不能趁请求修改后续校验要用的白名单或历史记录。
        var history = _history.Select(h => h with { Calls = [.. h.Calls], Answers = [.. h.Answers] }).ToArray();
        var result = await _model.RespondAsync(new(_instruction, _content, [.. _tools], history, choice, json)
            { Prior = _prior, Thinking = _thinking, StableTools = StableTools }, token).ConfigureAwait(false);
        token.ThrowIfCancellationRequested();
        if (result?.Text is null || result.Calls is null || result.ReasoningContent?.Length > 16_384 ||
            result.AssistantContent?.Length > 512 || !string.IsNullOrWhiteSpace(result.AssistantContent) ||
            _thinking != (result.ReasoningContent is not null))
            throw new InvalidDataException("服务未按当前模式给出完整回答。");
        return result with { Calls = [.. result.Calls] };
    }

    /// <summary>请求工具并逐项匹配返回值。先验完整批次的名称及身份，再处理纯本地数据。</summary>
    /// <param name="choice">指定一种函数，或用 required 让模型自行选择。</param>
    /// <param name="read">只读查询或暂存本轮局部提议，禁止从这里修改世界或提交业务操作。</param>
    /// <param name="cancellation">本次决策的共同截止信号。</param>
    /// <returns>完成这一批本地核对。失败关闭对话，外层丢弃全部局部提议。</returns>
    /// <exception cref="InvalidDataException">指定函数或模型返回的批次无效、重复或超限。</exception>
    /// <exception cref="InvalidOperationException">请求与在途操作重叠或对话已经关闭。</exception>
    /// <exception cref="OperationCanceledException">服务调用或本地核对期间取消。</exception>
    public Task UseAsync(string choice, Func<ToolCall, string> read, CancellationToken cancellation) =>
        UseCheckedAsync(choice, c => new(read(c)), cancellation);

    /// <summary>校验一批提议，允许可信回调提出一次修正要求。</summary>
    /// <param name="choice">本次可用的函数名或受限选择要求。</param>
    /// <param name="read">只能读取或暂存本轮局部提议的可信回调。</param>
    /// <param name="cancellation">本次共同截止信号。</param>
    /// <returns>本批结果已按顺序加入对话。</returns>
    /// <exception cref="InvalidDataException">批次无效或超过补正预算。</exception>
    /// <exception cref="InvalidOperationException">对话已关闭或正在被推进。</exception>
    public async Task UseCheckedAsync(string choice, Func<ToolCall, ToolAnswer> read, CancellationToken cancellation)
    {
        if (Interlocked.Exchange(ref _busy, 1) != 0) throw new InvalidOperationException("不能并发推进一次对话。");
        try
        {
            if (_history.Count >= 2 || _tools.Length == 0 || _amend is not null && _amend != choice ||
                choice != "required" && (!_tools.Any(t => t.Name == choice) || _used.Contains(choice)))
                throw new InvalidDataException("工具阶段或指定工具无效。");
            _amend = null;
            var reply = await Request(choice, false, cancellation).ConfigureAwait(false);
            if (reply.Text.Length != 0 || reply.Calls.Length is < 1 or > 2)
                throw new InvalidDataException("工具提议必须与最终回答分开。");
            foreach (var call in reply.Calls)
            {
                if (call is null || string.IsNullOrWhiteSpace(call.Id) || call.Id.Length > 128 ||
                    call.Id.Any(char.IsControl) || !_ids.Add(call.Id) || !_tools.Any(t => t.Name == call.Name) ||
                    choice != "required" && call.Name != choice || !_used.Add(call.Name) ||
                    string.IsNullOrWhiteSpace(call.Arguments) || call.Arguments.Length > 2048)
                    throw new InvalidDataException("工具不存在、重复、越界或超出授权范围。");
            }
            var answers = new List<string>();
            foreach (var call in reply.Calls)
            {
                cancellation.ThrowIfCancellationRequested();
                var answer = read(call);
                if (string.IsNullOrWhiteSpace(answer.Text) || answer.Text.Length > 2400)
                    throw new InvalidDataException("工具结果为空或过长。");
                if (answer.AskAgain)
                {
                    if (_amend is not null || _history.Count > 0) throw new InvalidDataException("超出一次工具补问。");
                    _amend = call.Name;
                    _used.Remove(call.Name);
                }
                answers.Add(answer.Text);
            }
            cancellation.ThrowIfCancellationRequested();
            _history.Add(new(reply.Calls, [.. answers])
            {
                ReasoningContent = reply.ReasoningContent, AssistantContent = reply.AssistantContent
            });
        }
        catch { _finished = true; throw; }
        finally { Volatile.Write(ref _busy, 0); }
    }

    /// <summary>用原始前缀与本轮真实工具结果收束，禁止继续调用工具。</summary>
    /// <param name="json">最终回答是否使用对象格式。</param>
    /// <param name="cancellation">本次决策的共同截止信号。</param>
    /// <returns>完整正文。业务含义由调用方再次检查。</returns>
    /// <exception cref="InvalidDataException">仍需补正，或最终回复不是有界单条正文。</exception>
    /// <exception cref="InvalidOperationException">并发推进或重复结束一次对话。</exception>
    /// <exception cref="OperationCanceledException">服务截止或会话关闭。</exception>
    public async Task<string> FinishAsync(bool json, CancellationToken cancellation)
    {
        if (Interlocked.Exchange(ref _busy, 1) != 0) throw new InvalidOperationException("不能并发推进一次对话。");
        try
        {
            if (_amend is not null) throw new InvalidDataException("还有未核对的工具提议。");
            var reply = await Request("none", json, cancellation).ConfigureAwait(false);
            if (reply.Calls.Length != 0 || reply.AssistantContent is not null ||
                string.IsNullOrWhiteSpace(reply.Text) || reply.Text.Length > 512)
                throw new InvalidDataException("最终回答不是单条完整正文。");
            _last = reply;
            return reply.Text.Trim();
        }
        finally { _finished = true; Volatile.Write(ref _busy, 0); }
    }

    /// <summary>冻结本轮新增的原始消息。不会自动写进历史，业务调用方仍须确认该轮确实已被接纳。</summary>
    /// <param name="toolOnly">允许以已有完整工具结果结束，适用于没有额外助手正文的流程。</param>
    /// <returns>一次性取出的本轮原始记录，不含此前的历史前缀。</returns>
    /// <exception cref="InvalidOperationException">仍未定稿、尚待补正、有请求在途、已经失败或重复取出。</exception>
    public PromptTurn Seal(bool toolOnly = false)
    {
        if (Interlocked.Exchange(ref _busy, 1) != 0) throw new InvalidOperationException("不能提取在途对话。");
        try
        {
            if (_sealed || _amend is not null || _last is null && (!toolOnly || _history.Count == 0 || _finished))
                throw new InvalidOperationException("只有已完成的对话可以归入本轮。");
            _sealed = _finished = true;
            return new(_content, [.. _history], _last);
        }
        finally { Volatile.Write(ref _busy, 0); }
    }
}
