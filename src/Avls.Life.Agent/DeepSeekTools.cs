// ============================================================================
// 模块分层：Domain / Agent（Avls.Life.Agent）
// 文件职责：将有限对话映射为官方函数调用，保留有序前缀，核对缓存与输入输出用量。
// ============================================================================

using System.Text.Json;

namespace Avls.Life.Agent;

/// <summary>服务报告的成功用量。只有完整、一致的输入命中明细才进入缓存计数。</summary>
/// <param name="Calls">通过传输信封检查的响应数。</param>
/// <param name="Total">报告的总消耗。</param>
/// <param name="Prompt">输入总量。</param>
/// <param name="Completion">输出总量。</param>
/// <param name="Hit">已明确命中的输入量。</param>
/// <param name="Miss">已明确未命中的输入量。</param>
/// <param name="Reported">返回有效缓存明细的响应数。</param>
public sealed record ServiceUsage(int Calls = 0, long Total = 0, long Prompt = 0, long Completion = 0,
    long Hit = 0, long Miss = 0, int Reported = 0)
{
    /// <summary>合并两个独立阶段的真实用量，不取每轮百分比的算术平均。</summary>
    /// <param name="value">另一阶段的用量。</param>
    /// <returns>两份用量之和。</returns>
    public ServiceUsage Add(ServiceUsage value) => new(Calls + value.Calls, Total + value.Total,
        Prompt + value.Prompt, Completion + value.Completion, Hit + value.Hit, Miss + value.Miss, Reported + value.Reported);
}

public sealed partial class DeepSeekModel
{
    /// <summary>仅发送一次请求。工具轮只解包原生函数，收束阶段即使远端仍声明工具也只接收正文。</summary>
    /// <param name="prompt">本轮唯一可用的说明、输入和独立工具历史。</param>
    /// <param name="cancellation">服务侧截止信号。</param>
    /// <returns>完整的纯文本结果或待核对的函数列表。</returns>
    /// <exception cref="HttpRequestException">请求传输失败或状态码不表示成功。</exception>
    /// <exception cref="InvalidDataException">请求超出边界或回复信封异常。</exception>
    /// <exception cref="OperationCanceledException">请求超时或会话取消。</exception>
    public Task<AgentReply> RespondAsync(AgentPrompt prompt, CancellationToken cancellation) =>
        SendPayload(BuildPayload(prompt), prompt.Choice != "none", prompt.Thinking, cancellation);

    /// <summary>独立测量对照请求。只返回服务计量和信封是否符合预期，不能获得或使用对照决定。</summary>
    /// <param name="prompt">只用于对照的请求，由调用者控制资料可见范围。</param>
    /// <param name="cancellation">本次网络等待截止信号。</param>
    /// <returns>本次实际计量和信封检查结果。未计入生产决定的用量。</returns>
    /// <exception cref="HttpRequestException">服务端调用失败。</exception>
    /// <exception cref="InvalidDataException">输入不合法或服务没有给出完整的计量。</exception>
    /// <exception cref="OperationCanceledException">传输超时或取消。</exception>
    public async Task<(ServiceUsage Meter, bool ExpectedShape)> MeasureAsync(AgentPrompt prompt, CancellationToken cancellation)
    {
        using var json = await Post(BuildPayload(prompt), cancellation).ConfigureAwait(false);
        var meter = ReadUsage(json.RootElement);
        if (meter.Reported != 1 || meter.Total != meter.Prompt + meter.Completion || meter.Prompt <= 0)
            throw new InvalidDataException("对照缺少有效用量。");
        try
        {
            _ = ReadReply(json.RootElement, prompt.Choice != "none", prompt.Thinking);
            return (meter, true);
        }
        catch (InvalidDataException) { return (meter, false); }
    }

    /// <summary>构造无凭据请求。工具名及格式顺序固定，批次仅在原对话末尾追加。</summary>
    /// <param name="prompt">已筛选的有限会话。</param>
    /// <returns>供本地协议测试或既有固定端点发送的请求正文。</returns>
    /// <exception cref="InvalidDataException">工具表、历史、文字上界、函数选择或配对有误。</exception>
    /// <exception cref="JsonException">本地的函数参数定义不是合法的 JSON 文档。</exception>
    public static JsonElement BuildPayload(AgentPrompt prompt)
    {
        if (prompt.Tools.Length > 4 || prompt.Json && prompt.Choice != "none" ||
            prompt.Choice != "none" && (prompt.Tools.Length == 0 || prompt.Choice != "required" &&
            !prompt.Tools.Any(t => t.Name == prompt.Choice)))
            throw new InvalidDataException("工具请求形状不合法。");
        Dictionary<string, object> payload = new()
        {
            ["model"] = "deepseek-flash", ["stream"] = false,
            ["max_tokens"] = prompt.Thinking ? 3072 : prompt.Choice == "none" ? 192 : 384,
            ["thinking"] = new { type = prompt.Thinking ? "enabled" : "disabled" }, ["messages"] = prompt.ComposeMessages()
        };
        if (prompt.Thinking) payload["reasoning_effort"] = "low";
        else payload["temperature"] = prompt.Json || prompt.Choice != "none" ? 0.0 : 0.35;
        if (prompt.Tools.Length > 0)
        {
            payload["tools"] = prompt.Tools.Select(t => new
            {
                type = "function",
                function = new { name = t.Name, description = t.Description, parameters = JsonSerializer.Deserialize<JsonElement>(t.Parameters) }
            });
            // 思考模式下服务不支持强制函数。只改变传输选项，ToolDialog 仍按原白名单和阶段验收。
            payload["tool_choice"] = prompt.StableTools || prompt.Thinking && prompt.Choice != "none" ? "auto" :
                prompt.Choice is "required" or "none" ? prompt.Choice :
                new { type = "function", function = new { name = prompt.Choice } };
        }
        if (prompt.Json) payload["response_format"] = new { type = "json_object" };
        return JsonSerializer.SerializeToElement(payload);
    }

    // 只在明确等待函数请求时解包。工具名称、次数和参数字段分别由本轮白名单与具体工具再核对。
    /// <summary>拒绝截断、混合正文、服务端工具、重复字段与无效调用身份。</summary>
    /// <param name="root">受响应大小上限约束的服务返回。</param>
    /// <returns>一批尚未获执行许可的工具请求。</returns>
    /// <exception cref="InvalidDataException">缺少完整唯一的工具批次，或正文与函数提议混用。</exception>
    public static AgentReply ReadCalls(JsonElement root)
    {
        if (!Unique(root) || !root.TryGetProperty("choices", out var choices) ||
            choices.ValueKind != JsonValueKind.Array || choices.GetArrayLength() != 1 || !Unique(choices[0]) ||
            Field(choices[0], "finish_reason") != "tool_calls" || !choices[0].TryGetProperty("message", out var message) ||
            !Unique(message) || Field(message, "role") != "assistant" || message.TryGetProperty("server_tool_calls", out _) ||
            message.TryGetProperty("function_call", out _) ||
            message.TryGetProperty("content", out var body) && body.ValueKind != JsonValueKind.Null &&
                (body.ValueKind != JsonValueKind.String || !string.IsNullOrWhiteSpace(ToolDialog.ReadText(body))) ||
            !message.TryGetProperty("tool_calls", out var calls) || calls.ValueKind != JsonValueKind.Array ||
            calls.GetArrayLength() is < 1 or > 2)
            throw new InvalidDataException("没有收到单一完整的工具请求批次。");

        List<ToolCall> items = [];
        foreach (var call in calls.EnumerateArray())
        {
            if (!Unique(call) || Field(call, "type") != "function" || Field(call, "id") is not { Length: > 0 and <= 128 } id ||
                string.IsNullOrWhiteSpace(id) || id.Any(char.IsControl) || items.Any(c => c.Id == id) ||
                !call.TryGetProperty("function", out var function) || !Unique(function) ||
                Field(function, "name") is not { Length: > 0 and <= 48 } name ||
                Field(function, "arguments") is not { Length: > 0 and <= 2048 } args)
                throw new InvalidDataException("函数名、编号或参数无效。");
            items.Add(new(id, name, args));
        }
        return new("", [.. items]) { AssistantContent = ToolDialog.ReadText(body) };
    }

    /// <summary>读取接口的实际计数。缺失或冲突的命中信息不记入命中率分母。</summary>
    /// <param name="root">服务端回答，仅取用量字段。</param>
    /// <returns>此响应的一份用量，缺字段仍计一次完成。</returns>
    public static ServiceUsage ReadUsage(JsonElement root)
    {
        if (!Unique(root) || !root.TryGetProperty("usage", out var usage) || !Unique(usage)) return new(1);
        static int? Count(JsonElement e, string key) => e.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out int n) && n >= 0 ? n : null;
        int? prompt = Count(usage, "prompt_tokens"), completion = Count(usage, "completion_tokens");
        int? hit = Count(usage, "prompt_cache_hit_tokens"), miss = Count(usage, "prompt_cache_miss_tokens");
        var used = new ServiceUsage(1, Count(usage, "total_tokens") ?? 0, prompt ?? 0, completion ?? 0);
        if (usage.TryGetProperty("prompt_tokens_details", out var d) &&
            (!Unique(d) || d.TryGetProperty("cached_tokens", out _) && Count(d, "cached_tokens") != hit))
            return used;
        if (prompt is not null && hit is not null && miss is not null && (long)hit + miss == prompt)
            return used with { Hit = hit.Value, Miss = miss.Value, Reported = 1 };
        return used;
    }
}
