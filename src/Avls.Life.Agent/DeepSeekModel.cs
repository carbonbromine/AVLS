// ============================================================================
// 模块分层：Domain / Agent（Avls.Life.Agent）
// 文件职责：只对固定 HTTPS 端点发起请求，分别核对最终正文和函数提议，并单独统计调用。
// ============================================================================

using System.Net.Http.Headers;
using System.Text.Json;

namespace Avls.Life.Agent;

/// <summary>非流式 DeepSeek 适配器，凭据只用于当前实例向固定官方端点发出的请求。</summary>
/// <remarks>由调用者释放。禁用重定向和 Cookie，不记录请求头、原始响应、推理内容或错误正文。</remarks>
public sealed partial class DeepSeekModel : ILanguageModel, IAgentModel, IDisposable
{
    private readonly HttpClient _http;
    private readonly object _meter = new();
    private ServiceUsage _usage = new();
    private ServiceUsage _discarded = new();
    private string? _discardedShape;

    /// <summary>建立独立的模型连接池，网络等待不推进模拟时间。不同角色和解释方各自持有实例。</summary>
    /// <param name="apiKey">从进程环境或受信凭据服务取得的访问令牌。</param>
    /// <exception cref="ArgumentException">令牌缺失或包含空白字符。</exception>
    public DeepSeekModel(string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Any(char.IsWhiteSpace))
            throw new ArgumentException("需要有效访问令牌。", nameof(apiKey));
        _http = new(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new("https://api.deepseek.com/"),
            Timeout = TimeSpan.FromSeconds(45),
            MaxResponseContentBufferSize = 65_536
        };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    }

    /// <summary>通过响应结构和完成原因校验的请求数。</summary>
    /// <value>只用于服务侧诊断，不参与角色决策。</value>
    public int Completed => Usage.Calls;

    /// <summary>服务端针对成功回答报告的总用量。</summary>
    /// <value>未报告用量的调用不增加此值。</value>
    public long Tokens => Usage.Total;

    /// <summary>一次性读取一致的服务计数，不推测或补写未回报的缓存值。</summary>
    /// <value>当前连接已经接收并通过传输信封检查的累积计量，首次调用前全为零。</value>
    public ServiceUsage Usage { get { lock (_meter) return _usage; } }

    /// <summary>服务已回报用量，但回答不合本阶段协议而被拒收的计量。</summary>
    /// <value>单独保留费用依据，不混进成功轨迹，无法解析的响应没有可用计量。</value>
    public ServiceUsage Discarded { get { lock (_meter) return _discarded; } }

    /// <summary>最近一次拒收的完成类型和消息形状，只返回本地枚举，不回显任意服务字段。</summary>
    /// <value>没有可解析的拒收记录时为空引用。</value>
    public string? DiscardedShape { get { lock (_meter) return _discardedShape; } }

    private static string Shape(JsonElement root)
    {
        if (!Unique(root) || !root.TryGetProperty("choices", out var list) ||
            list.ValueKind != JsonValueKind.Array || list.GetArrayLength() != 1 || !Unique(list[0]) ||
            !list[0].TryGetProperty("message", out var message) || !Unique(message)) return "异常信封";
        string reason = Field(list[0], "finish_reason") switch
        {
            "stop" => "停止", "tool_calls" => "工具", "length" => "截断", _ => "其他"
        };
        bool text = !string.IsNullOrWhiteSpace(Field(message, "content"));
        int count = message.TryGetProperty("tool_calls", out var tools) && tools.ValueKind == JsonValueKind.Array
            ? tools.GetArrayLength() : -1;
        return $"{reason}，含正文 {text}，工具列表长度 {count}";
    }

    /// <summary>调用一次固定模型，不配置工具或结构化世界数据。</summary>
    /// <param name="instruction">扮演说明。</param>
    /// <param name="experience">当下的语言环境，最多五千字符。</param>
    /// <param name="cancellation">网络服务的截止信号。</param>
    /// <returns>一条正常结束的助手正文。</returns>
    /// <exception cref="HttpRequestException">传输失败或服务响应非成功。</exception>
    /// <exception cref="InvalidDataException">输入超限、正文缺失或输出截断。</exception>
    /// <exception cref="OperationCanceledException">服务超时或调用者取消。</exception>
    public Task<string> CompleteAsync(string instruction, string experience, CancellationToken cancellation) =>
        SendAsync(instruction, experience, false, cancellation);

    /// <summary>由独立服务请求一个 JSON 对象，仍需由调用方校验字段、语义和本地范围。</summary>
    /// <param name="instruction">不含世界状态的固定协议说明，须明确要求 JSON。</param>
    /// <param name="data">仅当次的有限输入，不与扮演请求共享对话。</param>
    /// <param name="cancellation">网络等待截止。</param>
    /// <returns>完整、非空的正文，不能直接当作程序能力调用。</returns>
    /// <exception cref="HttpRequestException">服务未成功响应。</exception>
    /// <exception cref="InvalidDataException">输入超限、截断或正文缺失。</exception>
    /// <exception cref="OperationCanceledException">传输超时或取消。</exception>
    public Task<string> CompleteJsonAsync(string instruction, string data, CancellationToken cancellation) =>
        SendAsync(instruction, data, true, cancellation);

    private async Task<string> SendAsync(string instruction, string experience, bool jsonOutput,
        CancellationToken cancellation)
    {
        if (instruction.Length > 1000 || experience.Length > 5000)
            throw new InvalidDataException("语言输入超限。");
        var messages = new[] { new { role = "system", content = instruction }, new { role = "user", content = experience } };
        object payload = jsonOutput ? new
        {
            model = "deepseek-flash", stream = false, max_tokens = 192, thinking = new { type = "disabled" },
            messages, response_format = new { type = "json_object" }, temperature = 0
        } : new
        {
            model = "deepseek-flash", stream = false, max_tokens = 192, thinking = new { type = "disabled" }, messages
        };
        return (await SendPayload(payload, false, false, cancellation).ConfigureAwait(false)).Text.Trim();
    }

    private async Task<JsonDocument> Post(object payload, CancellationToken cancellation)
    {
        // 以最终 UTF-8 请求体兜底。历史最多 256 KiB，另为系统、工具表、当前资料和工具往返留出空间。
        byte[] bytes = JsonSerializer.SerializeToUtf8Bytes(payload, ChatMessages.Transport);
        if (bytes.Length > 393_216) throw new InvalidDataException("完整请求超过 384 KiB。");
        using var content = new ByteArrayContent(bytes);
        content.Headers.ContentType = new("application/json");
        using var response = await _http.PostAsync("chat/completions", content, cancellation).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new HttpRequestException("语言服务未成功响应。", null, response.StatusCode);

        return JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellation).ConfigureAwait(false));
    }

    // 只提取正常结束的一条助手消息。不能执行截断到恰好像合法指令的片段。
    private async Task<AgentReply> SendPayload(object payload, bool allowTools, bool thinking, CancellationToken cancellation)
    {
        using var json = await Post(payload, cancellation).ConfigureAwait(false);
        var counts = ReadUsage(json.RootElement);
        AgentReply reply;
        try { reply = ReadReply(json.RootElement, allowTools, thinking); }
        catch (InvalidDataException)
        {
            lock (_meter)
            {
                _discarded = _discarded.Add(counts);
                _discardedShape = Shape(json.RootElement);
            }
            throw;
        }
        lock (_meter) _usage = _usage.Add(counts);
        return reply;
    }

    private static bool Unique(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object) return false;
        var names = new HashSet<string>(StringComparer.Ordinal);
        try
        {
            foreach (var property in value.EnumerateObject())
                if (!names.Add(property.Name)) return false;
        }
        catch (InvalidOperationException) { return false; }
        return true;
    }

    private static string? Field(JsonElement obj, string key) =>
        obj.TryGetProperty(key, out var field) ? ToolDialog.ReadText(field) : null;

    /// <summary>验证语言服务的单条响应，仅解包最终正文。</summary>
    /// <param name="root">传输层限制大小后的响应对象。</param>
    /// <returns>无前后空白的正文。</returns>
    /// <exception cref="InvalidDataException">缺字段、非正常结束、工具调用或空正文。</exception>
    public static string ReadContent(JsonElement root) => ReadRawText(root).Trim();

    /// <summary>读取服务的原始助手字段，保留首尾空白和工具编号，不采集响应元数据。</summary>
    /// <param name="root">经大小限制的服务端响应。</param>
    /// <param name="allowTools">当前是否只接受工具请求。</param>
    /// <param name="thinking">是否需要私有的原生思考续接字段。</param>
    /// <returns>完整协议消息。调用方需要另行校验业务约束。</returns>
    /// <exception cref="InvalidDataException">协议字段缺失、截断、类型错误或超出上限。</exception>
    public static AgentReply ReadReply(JsonElement root, bool allowTools, bool thinking)
    {
        var reply = allowTools ? ReadCalls(root) : new AgentReply(ReadRawText(root), []);
        if (!thinking) return reply;
        string? value = Field(root.GetProperty("choices")[0].GetProperty("message"), "reasoning_content");
        if (value is null || value.Length > 16_384)
            throw new InvalidDataException("原生思考续接字段缺失或超长。");
        return reply with { ReasoningContent = value };
    }

    private static string ReadRawText(JsonElement root)
    {
        if (Unique(root) && root.TryGetProperty("choices", out var choices) &&
            choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() == 1 &&
            Unique(choices[0]) && Field(choices[0], "finish_reason") == "stop" &&
            choices[0].TryGetProperty("message", out var m) && Unique(m) &&
            Field(m, "role") == "assistant" && !m.TryGetProperty("tool_calls", out _) &&
            !m.TryGetProperty("server_tool_calls", out _) && !m.TryGetProperty("function_call", out _) &&
            Field(m, "content") is { Length: > 0 and <= 512 } answer && !string.IsNullOrWhiteSpace(answer)) return answer;
        throw new InvalidDataException("回答缺失或不完整。");
    }

    /// <summary>终止未结束的网络请求并释放连接资源。</summary>
    public void Dispose() => _http.Dispose();
}
