// ============================================================================
// 模块分层：Adapter - DeepSeek 接入（Avls.Decisions）
// 文件职责：在事务外按次调用固定 HTTPS 端点，限时限量解析最终消息，失败时明确标示是否转用离线策略。
// ============================================================================

using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Avls.LifeModel;

namespace Avls.Decisions;

/// <summary>有界的 DeepSeek JSON 决策器。单驱动使用，密钥只进入认证头，不放入提案和回放。</summary>
/// <remarks>每个角色决定至多两次请求，只有格式错误允许再问一次。网络或账号错误不重发同一轮。</remarks>
public sealed class DeepSeekPolicy : IPolicy, IDisposable
{
    private readonly HttpClient _http;
    private readonly string _model;
    private readonly int _limit;
    private readonly IPolicy? _fallback;
    private bool _blocked;

    /// <summary>创建适用于一段实验的客户端。真实应用使用默认的禁止跳转传输层。</summary>
    /// <param name="apiKey">只从进程环境或隐藏输入读取的凭证。</param>
    /// <param name="maxCalls">整段实验允许的最大联网请求数，含重试。</param>
    /// <param name="model">DeepSeek 模型名。</param>
    /// <param name="fallback">故障或用尽额度时采用的策略，空表示明确停止。</param>
    /// <param name="transport">可信测试替身，提供时所有权转交给本对象。</param>
    /// <param name="timeout">每次请求最长等待时间，默认三十秒。</param>
    /// <exception cref="ArgumentException">凭证、模型名、预算或超时无效。</exception>
    public DeepSeekPolicy(string apiKey, int maxCalls, string model = "deepseek-flash", IPolicy? fallback = null,
        HttpMessageHandler? transport = null, TimeSpan? timeout = null)
    {
        if (string.IsNullOrWhiteSpace(apiKey) || apiKey.Any(c => c is <= ' ' or >= (char)127))
            throw new ArgumentException("请提供有效的 API 密钥。", nameof(apiKey));
        if (string.IsNullOrWhiteSpace(model) || model.Length > 80 || model.Any(c => !char.IsAsciiLetterOrDigit(c) &&
            c is not ('-' or '_' or '.'))) throw new ArgumentException("模型名无效。", nameof(model));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxCalls);
        _limit = maxCalls;
        _model = model;
        _fallback = fallback;
        _http = new HttpClient(transport ?? new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            Timeout = timeout ?? TimeSpan.FromSeconds(30), MaxResponseContentBufferSize = 65_536
        };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
    }

    /// <summary>发起的 HTTP 请求总数，包含失败和格式重试。</summary>
    /// <value>从零开始，最多为本实例的请求预算。</value>
    public int Calls { get; private set; }
    /// <summary>实际取得合法模型提案的轮数，不含离线补位。</summary>
    /// <value>通过本地格式校验的次数，最终提交还需核心核准。</value>
    public int Accepted { get; private set; }
    /// <summary>服务端在成功解析的响应中报告的累计令牌，不对未返回用量的请求做推断。</summary>
    /// <value>本次会话所有有效用量字段之和，尚未获得报告时为零。</value>
    public long ReportedTokens { get; private set; }

    /// <summary>用本轮的受限投影请求一个意图，调用方取消不会触发补位。</summary>
    /// <param name="view">单个角色的当前观察。</param>
    /// <param name="cancellationToken">应用停止或主动取消。</param>
    /// <returns>模型或显式标为 fallback 的离线提案。</returns>
    /// <exception cref="InvalidOperationException">没有提供补位策略且无法取得可用选择。</exception>
    public async ValueTask<Proposal> ChooseAsync(Perspective view, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        string reason = _blocked ? "服务已暂停" : "达到请求上限";
        for (int attempt = 0; !_blocked && Calls < _limit && attempt < 2; attempt++)
        {
            try
            {
                var prompt = PromptComposer.Compose(view);
                var content = await RequestAsync(prompt, attempt > 0, cancellationToken).ConfigureAwait(false);
                if (PromptComposer.Parse(view, content) is { } intent)
                {
                    Accepted++;
                    return new(intent, _model, attempt == 0 ? "模型选择" : "格式重试后选择");
                }
                reason = "模型输出不符合选择契约";
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                reason = "请求超时";
                break;
            }
            catch (HttpRequestException error)
            {
                int status = (int?)error.StatusCode ?? 0;
                _blocked = status is 400 or 401 or 402 or 403 or 404 or 422 or 429;
                reason = status == 0 ? "网络失败" : $"HTTP {status}";
                break;
            }
            catch (JsonException) { reason = "响应格式错误"; }
            catch (ArgumentOutOfRangeException) { reason = "提示词超出预算"; break; }
        }

        cancellationToken.ThrowIfCancellationRequested();
        if (_fallback is null) throw new InvalidOperationException($"DeepSeek 未能给出意图，{reason}。");
        var plan = await _fallback.ChooseAsync(view, cancellationToken).ConfigureAwait(false);
        return plan with { By = "fallback", Note = $"{reason}，{plan.Note}" };
    }

    private async Task<string?> RequestAsync(ChatPrompt prompt, bool correct, CancellationToken ct)
    {
        // 1. 端点固定，禁止自动跳转。模型没有工具执行权或读取其他会话的历史消息。
        var payload = new
        {
            model = _model, stream = false, response_format = new { type = "json_object" },
            thinking = new { type = "disabled" }, max_tokens = 200,
            messages = new[]
            {
                new { role = "system", content = prompt.System +
                    (correct ? "\n上次没有得到有效选择。请核对编号，严格按示例返回两个字段。" : "") },
                new { role = "user", content = prompt.User }
            }
        };
        Calls++;
        using var reply = await _http.PostAsJsonAsync("https://api.deepseek.com/chat/completions", payload, ct)
            .ConfigureAwait(false);
        reply.EnsureSuccessStatusCode();

        // 2. 不保留原始回包、服务端错误正文或推理字段。拒绝截断结果和非预期响应结构。
        using var doc = JsonDocument.Parse(await reply.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false),
            new() { MaxDepth = 16 });
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (root.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object &&
            usage.TryGetProperty("total_tokens", out var tokens) && tokens.ValueKind == JsonValueKind.Number &&
            tokens.TryGetInt32(out int total) && total > 0) ReportedTokens += total;
        if (!root.TryGetProperty("choices", out var choices) || choices.ValueKind != JsonValueKind.Array ||
            choices.GetArrayLength() != 1 || choices[0].ValueKind != JsonValueKind.Object) return null;
        var result = choices[0];
        try
        {
            if (!result.TryGetProperty("finish_reason", out var finish) || finish.ValueKind != JsonValueKind.String ||
                finish.GetString() != "stop" || !result.TryGetProperty("message", out var msg) ||
                msg.ValueKind != JsonValueKind.Object || !msg.TryGetProperty("content", out var content) ||
                content.ValueKind != JsonValueKind.String) return null;
            return content.GetString();
        }
        catch (InvalidOperationException)
        {
            // 外层 JSON 可通过结构校验，但字符串转义里仍可能含有孤立的 UTF-16 代理项。
            return null;
        }
    }

    /// <summary>释放本段实验的连接和测试传输层。</summary>
    public void Dispose() => _http.Dispose();
}
