// ============================================================================
// 模块分层：Test - 模型适配器（Avls.Town.Tests）
// 文件职责：用本地传输替身验证实际请求边界、输出白名单、预算、格式重试、取消和离线兜底。测试不联网。
// ============================================================================

using System.Net;
using System.Text.Json;
using Avls.Decisions;
using Avls.LifeModel;

namespace Avls.Town.Tests;

/// <summary>全部测试使用假凭证。意图与主观判断只能通过同一受限角色入口影响模拟。</summary>
public sealed class ModelTests
{
    private sealed class Stub(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> reply) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            reply(request, cancellationToken);
    }

    private static HttpResponseMessage Answer(string content, string finish = "stop") => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(new
        {
            choices = new[] { new { finish_reason = finish, message = new { content } } },
            usage = new { total_tokens = 120 }
        }))
    };

    /// <summary>构造同一个人能看见的情境，隐藏库存和负担不同仍应发送相同的消息。</summary>
    [Fact]
    public async Task PromptExcludesObjectiveSecretsAndSeparatesBeliefs()
    {
        var original = WorldTests.Meter(0, 0);
        var alternate = WorldTests.Meter(10000, 3).Change(p => p with { Growth = 42 });
        await using var a = await TownSession.StartAsync(original);
        await using var b = await TownSession.StartAsync(alternate);
        var first = PromptComposer.Compose(a.Observe("lin")!);
        Assert.Equal(first, PromptComposer.Compose(b.Observe("lin")!));
        Assert.DoesNotContain("illness", first.User);
        Assert.DoesNotContain("shared-meter", first.User);
        Assert.DoesNotContain("stock-", first.User);
        Assert.DoesNotContain("℃", first.User);
        Assert.Throws<ArgumentOutOfRangeException>(() => PromptComposer.Compose(a.Observe("lin")!, 40));
        await a.Do(new("wait"), belief: "也许空调坏了，我已经有一支仪器？");
        var second = PromptComposer.Compose(a.Observe("lin")!);
        Assert.Equal(first.System, second.System);
        Assert.Contains("当时的猜想或愿望", second.User);
        Assert.Contains("空调坏了", second.User);
        Assert.Empty(a.World().Items);
        Assert.Empty(a.Accounts().Recent);
        Assert.DoesNotContain(a.Memories("lin"), m => m.Kind == MemoryKind.Episode && m.Text.Contains("空调"));
    }

    /// <summary>严格限制两个字段，禁止模型伪造其他身份、指定执行地址或直接制造结果。</summary>
    [Fact]
    public async Task OnlyOneOfferedChoiceIsAccepted()
    {
        await using var sim = await TownSession.StartAsync(Scenario.Office());
        var v = sim.Observe("lin")!;
        foreach (string bad in new[]
        {
            "", "   ", "null", "[]", "{}", "输出如下", "{\"choice\":0,\"belief\":\"\"}",
            """{"choice":1000,"belief":""}""", """{"choice":1,"belief":"a","actor":"zhou"}""",
            """{"choice":1,"choice":2,"belief":"重复"}""", """{"choice":"1","belief":""}""",
            """{"choice":2,"belief":false}""", """{"choice":2,"belief":"\n"}""",
            """{"choice":2,"belief":"\uD800"}""", """{"choice":1,"tool":"bank.wage"}""",
            JsonSerializer.Serialize(new { choice = 1, belief = new string('哈', 61) }),
            "{\"choice\":1,\"belief\":\"\uD800\"}"
        }) Assert.Null(PromptComposer.Parse(v, bad));
        string maximum = new('哈', 60);
        Assert.Equal(maximum, PromptComposer.Parse(v, JsonSerializer.Serialize(new { choice = 1, belief = maximum }))?.Belief);
        Assert.Equal(new Intent(v.Offers[0].Act, "试一试"), PromptComposer.Parse(v, """{"choice":1,"belief":"试一试"}"""));
    }

    /// <summary>服务返回损坏的消息字符串时只做一次格式重试，未能解析的文字不能写为信念。</summary>
    [Fact]
    public async Task InvalidServiceTextUsesOneBoundedRetry()
    {
        await using var town = await TownSession.StartAsync(Scenario.Office());
        const string malformed = """{"choices":[{"finish_reason":"stop","message":{"content":"\uD800"}}]}""";
        using var net = new DeepSeekPolicy("unit-test-key", 4, fallback: new Planner(),
            transport: new Stub((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent(malformed) })));
        var answer = await net.ChooseAsync(town.Observe("lin")!);
        Assert.Equal("fallback", answer.By);
        Assert.Equal(2, net.Calls);
        Assert.Equal(0, net.Accepted);
        Assert.Empty(town.Events);
    }

    /// <summary>只有短时间内反复亲自使用同一台设备才给出次数提示。超过窗口后保留经历，移除提醒。</summary>
    [Fact]
    public async Task PromptHighlightsOnlyRealRepeatedUses()
    {
        await using var town = await TownSession.StartAsync(WorldTests.Meter(0, 0).Change(p => p with { Packing = ["meter"] }));
        await town.Do(new("take", "own-lin-0"));
        await town.Do(new("use", "own-lin-0"));
        Assert.DoesNotContain("次数", PromptComposer.Compose(town.Observe("lin")!).User);
        await town.Do(new("use", "own-lin-0"));
        using var doc = JsonDocument.Parse(PromptComposer.Compose(town.Observe("lin")!).User);
        var repeats = doc.RootElement.GetProperty("一刻钟内重复的尝试");
        Assert.Equal(1, repeats.GetArrayLength());
        Assert.Equal(2, repeats[0].GetProperty("次数").GetInt32());
        await town.RunUntilAsync(Exercise.At(9, 24));
        var later = PromptComposer.Compose(town.Observe("lin")!).User;
        Assert.Contains("℃", later);
        Assert.DoesNotContain("次数", later);
    }

    /// <summary>空白输出只重问一次，始终在同一时刻；密钥只进入认证头。</summary>
    [Fact]
    public async Task CorrectsBlankJsonWithoutAdvancingTime()
    {
        await using var town = await TownSession.StartAsync(Scenario.Office());
        int n = 0;
        var transport = new Stub(async (request, ct) =>
        {
            Assert.Equal("https://api.deepseek.com/chat/completions", request.RequestUri?.AbsoluteUri);
            Assert.Equal("Bearer unit-test-key", request.Headers.Authorization?.ToString());
            string json = await request.Content!.ReadAsStringAsync(ct);
            Assert.DoesNotContain("unit-test-key", json);
            using var doc = JsonDocument.Parse(json);
            var payload = doc.RootElement;
            Assert.Equal("disabled", payload.GetProperty("thinking").GetProperty("type").GetString());
            Assert.Equal("json_object", payload.GetProperty("response_format").GetProperty("type").GetString());
            Assert.Equal(2, payload.GetProperty("messages").GetArrayLength());
            return Answer(++n == 1 ? "  " : """{"choice":1,"belief":"缓一缓"}""");
        });
        using var net = new DeepSeekPolicy("unit-test-key", 2, transport: transport);
        var result = await net.ChooseAsync(town.Observe("lin")!);
        Assert.Equal("deepseek-flash", result.By);
        Assert.Equal(new Act("rest"), result.Intent.Act);
        Assert.Equal(240, net.ReportedTokens);
        Assert.Equal(2, net.Calls);
        Assert.Equal(1, net.Accepted);
        Assert.Equal(Exercise.At(9, 0), town.Now);
        Assert.Empty(town.Events);
        Assert.DoesNotContain("unit-test-key", JsonSerializer.Serialize(town.Record()));
    }

    /// <summary>服务端拒绝和截断均不得伪装成模型决定。认证错误不重复请求。</summary>
    [Fact]
    public async Task FallbackIsVisibleAndBounded()
    {
        await using var town = await TownSession.StartAsync(Scenario.Office());
        var view = town.Observe("lin")!;
        using var invalid = new DeepSeekPolicy("invalid", 3, fallback: new Planner(),
            transport: new Stub((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized))));
        Assert.Contains("401", (await invalid.ChooseAsync(view)).Note);
        Assert.Equal("fallback", (await invalid.ChooseAsync(view)).By);
        Assert.Equal(1, invalid.Calls);

        using var truncated = new DeepSeekPolicy("invalid", 2, fallback: new Planner(),
            transport: new Stub((_, _) => Task.FromResult(Answer("""{"choice":1,"belief":"不该采用"}""", "length"))));
        Assert.Equal("fallback", (await truncated.ChooseAsync(view)).By);
        Assert.Equal("fallback", (await truncated.ChooseAsync(view)).By);
        Assert.Equal(2, truncated.Calls);
        Assert.Equal(0, truncated.Accepted);
    }

    /// <summary>网络等待不推进模拟，用户主动取消不会执行补位策略。</summary>
    [Fact]
    public async Task CancellationDoesNotSubmit()
    {
        await using var town = await TownSession.StartAsync(Scenario.Office());
        using var stop = new CancellationTokenSource();
        var received = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var net = new DeepSeekPolicy("invalid", 2, fallback: new Planner(), transport: new Stub((_, token) =>
        {
            received.SetResult();
            return new TaskCompletionSource<HttpResponseMessage>().Task.WaitAsync(token);
        }));
        var running = town.RunUntilAsync(Exercise.At(11, 0), net, stop.Token);
        await received.Task;
        Assert.Equal(Exercise.At(9, 0), town.Now);
        await Assert.ThrowsAsync<InvalidOperationException>(() => town.RunUntilAsync(Exercise.At(9, 5)));
        stop.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
        Assert.Empty(town.Events);
        Assert.Empty(town.Frames);
        await town.RunUntilAsync(Exercise.At(9, 5));
        Assert.Equal(Exercise.At(9, 5), town.Now);
    }
}
