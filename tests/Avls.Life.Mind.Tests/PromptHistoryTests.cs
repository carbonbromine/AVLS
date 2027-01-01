// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：验证模板能力、整轮原样续接、跨轮隔离、字节淘汰与思考模式的协议约束。
// ============================================================================

using System.Text;
using System.Text.Json;
using Avls.Life.Agent;
using static Avls.Life.Mind.Tests.ModelQueue;

namespace Avls.Life.Mind.Tests;

/// <summary>不依赖业务角色、网络或计费的对话层反例。</summary>
public sealed class PromptHistoryTests
{
    private static readonly AgentTool Local = new("lookup", "取阅", """{"type":"object"}""");

    /// <summary>同一模板可以重复填充和换序。动态数据中的花括号、回车和空格逐字保留。</summary>
    [Fact]
    public void RenderOnce()
    {
        var format = new PromptTemplate("{{b}}\r\n{{a}}/{{b}}");
        var data = new Dictionary<string, string> { ["a"] = " {{b}}\r\n ", ["b"] = "甲", ["unused"] = "保密" };
        Assert.Equal("甲\n {{b}}\r\n /甲", format.Render(data));
        data["b"] = "丙";
        Assert.Equal("丙\n {{b}}\r\n /丙", format.Render(data));
        Assert.Throws<InvalidDataException>(() => new PromptTemplate("{{missing}}").Render(data));
        Assert.Throws<InvalidDataException>(() => new PromptTemplate("{{a}}", 2).Render(data));
        Assert.Throws<InvalidDataException>(() => new PromptTemplate(new string('x', 16_385)));
        Assert.Throws<InvalidDataException>(() => new PromptTemplate(string.Concat(Enumerable.Repeat("{{k}}", 129))));
    }

    /// <summary>不能求值、读取成员、读取文件或接受没有闭合的槽。</summary>
    /// <param name="source">无法编译的模板。</param>
    [Theory]
    [InlineData("")]
    [InlineData("{{x")]
    [InlineData("{{}}")]
    [InlineData("{{obj.field}}")]
    [InlineData("{{f()}}")]
    [InlineData("{{../data}}")]
    public void RejectInvalidTemplates(string source) =>
        Assert.Throws<InvalidDataException>(() => new PromptTemplate(source));

    private static async Task<PromptTurn> Make(string input, PromptPrefix? prefix = null)
    {
        var dialog = new ToolDialog(new ModelQueue(Plain("收到。")), "说明", input, prefix, false);
        await dialog.FinishAsync(false, default);
        return dialog.Seal();
    }

    private static JsonElement Messages(PromptPrefix prefix, bool native = false) =>
        DeepSeekModel.BuildPayload(new("说明", "新输入", [Local], [], "none", false)
            { Prior = prefix, Thinking = native }).GetProperty("messages");

    /// <summary>工具回调刚结束时也要检查取消，避免最后一条未交付的结果被单独封存。</summary>
    /// <returns>取消不产生可取出的完整轮次。</returns>
    [Fact]
    public async Task CancelDuringCallbackCannotSeal()
    {
        using var cancel = new CancellationTokenSource();
        var model = new ModelQueue(Tool("lookup", "{}"));
        var dialog = new ToolDialog(model, "说明", "输入", Local);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => dialog.UseAsync("lookup", _ =>
        {
            cancel.Cancel();
            return "已经撤销";
        }, cancel.Token));
        Assert.Throws<InvalidOperationException>(() => dialog.Seal(true));
    }

    /// <summary>精确核对完整原文、工具配对、先前助手正文和私有字段，下一轮只增加新消息。</summary>
    /// <returns>业务使用去首尾空白的文本，模型续接仍保留原样。普通序列化不能得到私有内容。</returns>
    [Fact]
    public async Task PreserveRawMessagesAndAppendOnly()
    {
        const string input = "  第一次\r\n{{unused}} ";
        const string args = " { \"item\" : \"水\" } ";
        const string answer = "  结果\n留白 ";
        const string final = "\n我的答复。  ";
        const string marker = "私有标记-α\r\n";
        var suggestion = Tool("lookup", args, "provider-002") with { ReasoningContent = marker, AssistantContent = "" };
        var returned = Plain(final) with { ReasoningContent = "下一段  " };
        var model = new ModelQueue(suggestion, returned);
        var dialog = new ToolDialog(model, "说明", input, null, true, Local);
        await dialog.UseAsync("lookup", _ => answer, default);
        Assert.Equal(final.Trim(), await dialog.FinishAsync(false, default));
        var turn = dialog.Seal();
        Assert.Throws<InvalidOperationException>(() => dialog.Seal());
        Assert.Equal(4, turn.Count);
        var first = DeepSeekModel.BuildPayload(model.Seen[0]);
        Assert.Equal("enabled", first.GetProperty("thinking").GetProperty("type").GetString());
        Assert.Equal("auto", first.GetProperty("tool_choice").GetString());
        Assert.False(first.TryGetProperty("temperature", out _));
        var second = DeepSeekModel.BuildPayload(model.Seen[1]);
        Assert.Equal("none", second.GetProperty("tool_choice").GetString());
        var history = new PromptHistory();
        history.Append(0, turn);
        var prefix = history.Snapshot(0);
        var messages = Messages(prefix, true);
        var old = second.GetProperty("messages");
        Assert.Equal(old.GetRawText(), JsonSerializer.Serialize(model.Seen[1].ExportMessages()));
        var external = new AgentPrompt("说明", "新输入", [Local], [], "none", false)
            { Prior = prefix, Thinking = true };
        Assert.Equal(messages.GetRawText(), JsonSerializer.Serialize(external.ExportMessages()));
        Assert.Throws<InvalidDataException>(() => (external with { Thinking = false }).ExportMessages());
        Assert.DoesNotContain(marker, JsonSerializer.Serialize(external));
        for (int i = 0; i < old.GetArrayLength(); i++) Assert.Equal(old[i].GetRawText(), messages[i].GetRawText());
        Assert.Equal(6, messages.GetArrayLength());
        Assert.Equal(input, messages[1].GetProperty("content").GetString());
        Assert.Equal("", messages[2].GetProperty("content").GetString());
        Assert.Equal(marker, messages[2].GetProperty("reasoning_content").GetString());
        var function = messages[2].GetProperty("tool_calls")[0];
        Assert.Equal("provider-002", function.GetProperty("id").GetString());
        Assert.Equal(args, function.GetProperty("function").GetProperty("arguments").GetString());
        Assert.Equal("provider-002", messages[3].GetProperty("tool_call_id").GetString());
        Assert.Equal(answer, messages[3].GetProperty("content").GetString());
        Assert.Equal(final, messages[4].GetProperty("content").GetString());
        Assert.Equal(returned.ReasoningContent, messages[4].GetProperty("reasoning_content").GetString());
        Assert.Equal("新输入", messages[5].GetProperty("content").GetString());
        Assert.Throws<InvalidDataException>(() => Messages(prefix));
        Assert.DoesNotContain("私有标记", suggestion.ToString());
        Assert.DoesNotContain("ReasoningContent", JsonSerializer.Serialize(suggestion));
        Assert.DoesNotContain("reasoning_content", JsonSerializer.Serialize(model.Seen));
        Assert.DoesNotContain("Messages", JsonSerializer.Serialize(turn));
        Assert.DoesNotContain("Turns", JsonSerializer.Serialize(prefix));
    }

    /// <summary>从实际回复结构中区分空串、缺失、超长、错误类型和工具原始的空正文。</summary>
    [Fact]
    public void ReadOnlyRequestedContinuation()
    {
        static JsonElement Response(object? value) => JsonSerializer.SerializeToElement(new
        {
            choices = new[] { new { finish_reason = "stop", message = new
                { role = "assistant", content = "  定稿\n", reasoning_content = value } } }
        });
        Assert.Equal("定稿", DeepSeekModel.ReadContent(Response("标记")));
        Assert.Equal("  定稿\n", DeepSeekModel.ReadReply(Response("标记"), false, false).Text);
        Assert.Null(DeepSeekModel.ReadReply(Response("标记"), false, false).ReasoningContent);
        Assert.Equal("", DeepSeekModel.ReadReply(Response(""), false, true).ReasoningContent);
        Assert.Throws<InvalidDataException>(() => DeepSeekModel.ReadReply(Response(null), false, true));
        Assert.Throws<InvalidDataException>(() => DeepSeekModel.ReadReply(Response(1), false, true));
        Assert.Throws<InvalidDataException>(() => DeepSeekModel.ReadReply(Response(new string('x', 16_385)), false, true));
        var data = JsonSerializer.SerializeToElement(new
        {
            choices = new[] { new { finish_reason = "tool_calls", message = new { role = "assistant", content = " ",
                reasoning_content = "  标记  ", tool_calls = new[] { new { id = "x", type = "function",
                    function = new { name = "lookup", arguments = "{}" } } } } } }
        });
        var reply = DeepSeekModel.ReadReply(data, true, true);
        Assert.Equal(" ", reply.AssistantContent);
        Assert.Equal("  标记  ", reply.ReasoningContent);
    }

    /// <summary>拒绝工具阶段的缺失字段、未完成的补正、无最终结果的失败和重复提取。</summary>
    /// <returns>只允许受信的纯工具流程显式封存完整的消息组。</returns>
    [Fact]
    public async Task SealOnlyComplete()
    {
        var missing = new ToolDialog(new ModelQueue(Tool("lookup", "{}")), "说明", "输入", null, true, Local);
        await Assert.ThrowsAsync<InvalidDataException>(() => missing.UseAsync("lookup", _ => "返回", default));
        Assert.Throws<InvalidOperationException>(() => missing.Seal(true));
        var bad = new ToolDialog(new ModelQueue(Tool("lookup", "{}"), Plain(" ")), "说明", "输入", Local);
        await bad.UseAsync("lookup", _ => "答", default);
        await Assert.ThrowsAsync<InvalidDataException>(() => bad.FinishAsync(false, default));
        Assert.Throws<InvalidOperationException>(() => bad.Seal(true));
        var amend = new ToolDialog(new ModelQueue(Tool("lookup", "{}")), "说明", "输入", Local);
        await amend.UseCheckedAsync("lookup", _ => new("待修订", true), default);
        Assert.Throws<InvalidOperationException>(() => amend.Seal(true));
        var complete = new ToolDialog(new ModelQueue(Tool("lookup", "{}")), "说明", "输入", Local);
        await complete.UseAsync("lookup", _ => "工具结果", default);
        Assert.Throws<InvalidOperationException>(() => complete.Seal());
        Assert.Equal(3, complete.Seal(true).Count);
        Assert.Throws<InvalidOperationException>(() => complete.Seal(true));
        await Assert.ThrowsAsync<InvalidOperationException>(() => complete.FinishAsync(false, default));
    }

    /// <summary>到达上限前一直保留完整前缀，越界时成批移除，旧快照不受影响。</summary>
    /// <returns>不递归保存原来的前缀，到期时只丢弃已过期的整轮。</returns>
    [Fact]
    public async Task BatchTrimWithoutRecursion()
    {
        var history = new PromptHistory(new(4, 4096, 10));
        for (int i = 0; i < 4; i++) history.Append(i, await Make($"第{i}轮", history.Snapshot(i)));
        var before = history.Snapshot(3);
        Assert.Equal(4, before.Count);
        Assert.Equal(10, Messages(before).GetArrayLength());
        history.Append(4, await Make("第4轮", before));
        var after = history.Snapshot(4);
        Assert.Equal(3, after.Dropped);
        Assert.Equal(2, after.Count);
        Assert.Equal("第3轮", Messages(after)[1].GetProperty("content").GetString());
        Assert.Equal("第4轮", Messages(after)[3].GetProperty("content").GetString());
        Assert.Equal(4, before.Count);
        Assert.Equal("第0轮", Messages(before)[1].GetProperty("content").GetString());
        Assert.Equal(2, history.Snapshot(12).Count);
        Assert.Equal(1, history.Snapshot(13).Count);
        Assert.Equal(0, history.Snapshot(14).Count);
        Assert.Equal(5, history.Snapshot(14).Dropped);
        Assert.Throws<ArgumentOutOfRangeException>(() => history.Snapshot(13));
    }

    /// <summary>容量按紧凑 UTF-8 消息计量。恰好容纳、超出一字节和超大整轮均不可导致半截历史。</summary>
    /// <returns>一次超大轮次后仍可从新一轮恢复。</returns>
    [Fact]
    public async Task LimitByBytes()
    {
        var unit = await Make("甲乙丙");
        var ascii = await Make("abc");
        Assert.Equal(Encoding.UTF8.GetByteCount("甲乙丙") - 3, unit.Bytes - ascii.Bytes);
        var history = new PromptHistory(new(MaxBytes: unit.Bytes * 4));
        for (int i = 0; i < 4; i++) history.Append(0, unit);
        Assert.Equal(unit.Bytes * 4, history.Snapshot(0).Bytes);
        history.Append(1, unit);
        Assert.Equal(2, history.Snapshot(1).Count);
        var tight = new PromptHistory(new(MaxBytes: unit.Bytes - 1));
        tight.Append(2, ascii);
        Assert.Equal(1, tight.Snapshot(2).Count);
        tight.Append(3, unit);
        Assert.Equal(0, tight.Snapshot(3).Count);
        Assert.Equal(2, tight.Snapshot(3).Dropped);
        tight.Append(4, ascii);
        Assert.Equal(1, tight.Snapshot(4).Count);
        Assert.Throws<ArgumentOutOfRangeException>(() => new PromptHistory(new(0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PromptHistory(new(97)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PromptHistory(new(MaxBytes: 262_145)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PromptHistory(new(Lifetime: 0)));
    }
}
