// ============================================================================
// 模块分层：Domain / Agent（Avls.Life.Agent）
// 文件职责：只保存调用者确认的完整原始轮次，按年龄、轮数与实际消息字节成批淘汰，禁止递归保存旧前缀。
// ============================================================================

using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Avls.Life.Agent;

/// <summary>调用者为一段独立会话选择的历史预算，与当前输入和本轮工具调用的硬上限分开计算。</summary>
/// <param name="MaxTurns">最多保留的完整轮数，一至九十六。</param>
/// <param name="MaxBytes">历史消息的 UTF-8 字节上限，最高 256 KiB。</param>
/// <param name="Lifetime">按宿主时钟计量的寿命，单位为时间刻度。到点即失效。</param>
public sealed record HistoryBudget(int MaxTurns = 16, int MaxBytes = 49_152,
    long Lifetime = 6 * TimeSpan.TicksPerHour);

/// <summary>本轮在协议层真实发生的用户消息、助手回答与成对工具消息。与先前轮次没有嵌套引用。</summary>
/// <remarks>外部只能读取计量。可回传的私有内容限模型适配器显式组包，不进入诊断或默认序列化。</remarks>
public sealed class PromptTurn
{
    internal JsonElement Messages { get; }
    internal bool Thinking { get; }

    /// <summary>本轮消息以实际请求使用的紧凑编码序列化后的大小。</summary>
    /// <value>包括消息边界，作为历史预算的计量单位。</value>
    public int Bytes { get; }

    /// <summary>完整消息数，含每条工具结果。</summary>
    /// <value>只计算这一轮新增的消息。</value>
    public int Count => Messages.GetArrayLength();

    internal PromptTurn(string input, ToolExchange[] history, AgentReply? last)
    {
        Thinking = last?.ReasoningContent is not null || history.Any(h => h.ReasoningContent is not null);
        List<object> messages = [new { role = "user", content = input }];
        ChatMessages.AddTools(messages, history);
        if (last is not null)
            messages.Add(last.ReasoningContent is null ? new { role = "assistant", content = last.Text } :
                new { role = "assistant", content = last.Text, reasoning_content = last.ReasoningContent });
        Messages = JsonSerializer.SerializeToElement(messages, ChatMessages.Transport);
        Bytes = Encoding.UTF8.GetByteCount(Messages.GetRawText());
    }
}

/// <summary>给单次决定使用的历史快照。后续维护历史不会改变已经发出的请求。</summary>
public sealed class PromptPrefix
{
    internal PromptTurn[] Turns { get; }
    internal PromptPrefix(PromptTurn[] turns, int dropped)
    {
        Turns = turns;
        Dropped = dropped;
        Bytes = turns.Sum(t => t.Bytes);
    }

    /// <summary>已保留的完整轮次。</summary>
    /// <value>不计本次尚未确认的消息。</value>
    public int Count => Turns.Length;

    /// <summary>历史的累计字节数。</summary>
    /// <value>按每轮完整数组计量，独立于当前轮。</value>
    public int Bytes { get; }

    /// <summary>此会话已经排除的总轮数。</summary>
    /// <value>包括过期、超限和无法单独容纳的轮次。</value>
    public int Dropped { get; }

    internal void AppendTo(List<object> messages)
    {
        foreach (var turn in Turns)
            foreach (var message in turn.Messages.EnumerateArray()) messages.Add(message);
    }
}

/// <summary>每个独立主体专用的有界历史。仅接收已核对的一整轮，不自行承认模型输出。</summary>
/// <remarks>锁内只维护本机不可变消息和计量。达到高位后回落到约一半，避免每一轮都重写缓存前缀。</remarks>
public sealed class PromptHistory
{
    private readonly Queue<(long At, PromptTurn Turn)> _turns = new();
    private readonly HistoryBudget _budget;
    private long _now;
    private int _bytes;
    private int _dropped;

    /// <summary>建立空历史，不依赖系统时钟。</summary>
    /// <param name="budget">固定的容量和寿命，缺省为十六轮、四十八 KiB、六小时。</param>
    /// <exception cref="ArgumentOutOfRangeException">预算越过本实现的硬上限。</exception>
    public PromptHistory(HistoryBudget? budget = null)
    {
        _budget = budget ?? new();
        if (_budget.MaxTurns is < 1 or > 96 || _budget.MaxBytes is < 1 or > 262_144 || _budget.Lifetime <= 0)
            throw new ArgumentOutOfRangeException(nameof(budget));
    }

    private void RemoveFirst()
    {
        _bytes -= _turns.Dequeue().Turn.Bytes;
        if (_dropped < int.MaxValue) _dropped++;
    }

    private void Advance(long now)
    {
        if (now < _now) throw new ArgumentOutOfRangeException(nameof(now), "会话时间不能倒退。");
        _now = now;
        while (_turns.TryPeek(out var head) && now - head.At >= _budget.Lifetime) RemoveFirst();
    }

    /// <summary>仅加入本轮新增的完整消息。超大单轮会切断旧历史，下轮依靠调用者提供的当前资料恢复。</summary>
    /// <param name="now">确认时刻，不能倒退。</param>
    /// <param name="turn">调用者确认可进入此会话的原始轮次。</param>
    /// <exception cref="ArgumentOutOfRangeException">时间倒退。</exception>
    public void Append(long now, PromptTurn turn)
    {
        ArgumentNullException.ThrowIfNull(turn);
        lock (_turns)
        {
            Advance(now);
            _turns.Enqueue((now, turn));
            _bytes += turn.Bytes;
            if (_turns.Count <= _budget.MaxTurns && _bytes <= _budget.MaxBytes) return;
            int goal = Math.Max(1, _budget.MaxTurns / 2);
            int limit = Math.Min(_budget.MaxBytes, Math.Max(turn.Bytes, _budget.MaxBytes / 2));
            while (_turns.Count > goal || _bytes > limit) RemoveFirst();
        }
    }

    /// <summary>取出仍有效的连续后缀。读取不会延长任何一轮的寿命。</summary>
    /// <param name="now">宿主当前时刻。</param>
    /// <returns>按原始先后顺序排列的只读快照。</returns>
    /// <exception cref="ArgumentOutOfRangeException">时间倒退。</exception>
    public PromptPrefix Snapshot(long now)
    {
        lock (_turns)
        {
            Advance(now);
            return new([.. _turns.Select(t => t.Turn)], _dropped);
        }
    }
}

// 同一编码同时用于发出本轮和以后还原。本地只保存协议字段，不能把模型响应中的服务元数据带回去。
internal static class ChatMessages
{
    internal static readonly JsonSerializerOptions Transport = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    internal static void AddTools(List<object> messages, ToolExchange[] history)
    {
        foreach (var h in history)
        {
            if (h.Calls is null or { Length: < 1 or > 2 } || h.Answers is null ||
                h.Calls.Length != h.Answers.Length ||
                h.Calls.Any(c => c is null || c.Name is not { Length: > 0 and <= 48 } ||
                    c.Id is not { Length: > 0 and <= 128 } || c.Arguments is not { Length: > 0 and <= 2048 }) ||
                h.Answers.Any(a => string.IsNullOrWhiteSpace(a) || a.Length > 2400))
                throw new InvalidDataException("工具请求与回答不配对。");
            var assistant = new Dictionary<string, object?>
            {
                ["role"] = "assistant",
                ["content"] = h.AssistantContent,
                ["tool_calls"] = h.Calls.Select(c => new { id = c.Id, type = "function", function = new { name = c.Name, arguments = c.Arguments } })
            };
            if (h.ReasoningContent is not null) assistant["reasoning_content"] = h.ReasoningContent;
            messages.Add(assistant);
            for (int i = 0; i < h.Calls.Length; i++)
                messages.Add(new { role = "tool", tool_call_id = h.Calls[i].Id, content = h.Answers[i] });
        }
    }
}
