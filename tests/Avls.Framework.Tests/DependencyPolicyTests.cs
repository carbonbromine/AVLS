// ============================================================================
// 模块分层：Test - DependencyPolicyTests
// 文件职责：用真实生成的私有参数记录和不同消费端 DTO 验证依赖的全图装配、契约差异和授权。
// ============================================================================

using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Avls.Framework.Tests;

// 字段声明顺序、CLR 属性名、说明文字故意不同，线上名称、单位、范围和可空性保持一致。
internal sealed record ConsumerInput(string? Note,
    [property: JsonPropertyName("item"), Description("消费端读数"), Range(0, 10), Unit("米")] int Amount);
internal sealed record WrongWidth([property: Range(0, 10), Unit("米")] long Item, string? Note);
internal sealed record WrongRange([property: Range(0, 9), Unit("米")] int Item, string? Note);
internal sealed record WrongUnit([property: Range(0, 10), Unit("秒")] int Item, string? Note);
internal sealed record WrongNullable([property: Range(0, 10), Unit("米")] int Item, string Note);
internal sealed record WrongName([property: Range(0, 10), Unit("米")] int Amount, string? Note);
internal sealed record WrongList(List<string> Labels);

[Plugin("policy.source", Version = "1.2")]
internal sealed partial class DependencyProvider(string? problem) : IAvlsPlugin
{
    private static readonly StateRef<int> Count = StateRef.Define("count", 3);

    /// <summary>反向依赖消费端，声明双向依赖图。分别授予同一操作的调用和排期权。</summary>
    /// <param name="b">提供端作用域。</param>
    public void Configure(PluginBuilder b)
    {
        b.RequireQuery<int>("receiver.verify");
        if (problem != "state_grant") b.GrantRead(Count, "receiver");
        if (problem != "query_grant") b.Grant("read", "receiver", Access.Query);
        b.Grant("update", "receiver", Access.Invoke);
        if (problem != "schedule_grant") b.Grant("update", "receiver", Access.Schedule);
        b.Grant("apply", "receiver", Access.Invoke);
        b.Grant("labels", "receiver", Access.Query);
        b.Grant("note", "receiver", Access.Query);
        b.Grant("names", "receiver", Access.Query);
        b.Grant("predicted", "receiver", Access.Predict);
    }

    [Query("read", Description = "读取数值"), Export]
    private int Read(PluginQueryContext ctx,
        [Description("提供端数值"), Range(0, 10), Unit("米")] int item, [Description("备注")] string? note) =>
        item + ctx.States.Get(Count);

    [Query("private")]
    private int Hidden(PluginQueryContext ctx) => -1;

    [Query("labels", Description = "标签数量"), Export]
    private int Labels(PluginQueryContext ctx, [Description("标签")] List<string?> labels) => labels.Count;

    [Query("note", Description = "当前备注"), Export]
    private string? Note(PluginQueryContext ctx) => null;

    [Query("names", Description = "当前名称集合"), Export]
    private List<string?> Names(PluginQueryContext ctx) => [null];

    [Transaction("update", Description = "更新", Modes = Access.Invoke | Access.Schedule), Export]
    private void Update(PluginTransactionContext ctx) => ctx.States.Set(Count, ctx.States.Get(Count) + 1);

    [Transaction("apply", Description = "申请", Modes = Access.Invoke), Export]
    private int Apply(PluginTransactionContext ctx,
        [Description("数值"), Range(0, 10), Unit("米")] int item, [Description("备注")] string? note) =>
        item + ctx.Query(new("receiver.verify")).Result.GetInt32();

    [Transaction("predicted", Description = "仅支持所有者必达预测", Modes = Access.Predict, Consumable = false), Export]
    private void Predict(PluginTransactionContext ctx) { }
}

[Plugin("receiver")]
internal sealed partial class DependencyConsumer(string? problem) : IAvlsPlugin, IPluginLifetime
{
    internal int Starts { get; private set; }

    /// <summary>启动计数仅用于断言装配期不存在生命周期启动副作用。</summary>
    /// <param name="stopping">停止信号。</param>
    /// <returns>同步完成。</returns>
    public ValueTask StartAsync(CancellationToken stopping)
    {
        Starts++;
        return ValueTask.CompletedTask;
    }

    /// <summary>无需后台清理。</summary>
    /// <returns>已完成任务。</returns>
    public ValueTask StopAsync() => ValueTask.CompletedTask;

    /// <summary>每种反例只改动一个契约条件或授权，确保诊断确实来自对应检查。</summary>
    /// <param name="b">消费端作用域。</param>
    public void Configure(PluginBuilder b)
    {
        b.Grant("verify", "policy.source", Access.Query);
        b.Grant("run", "operator", Access.Execute);
        const string read = "policy.source.read";
        const string version = "1.2";
        switch (problem)
        {
            case "missing": b.RequireQuery<int>("policy.source.missing", version); break;
            case "version": b.RequireQuery<ConsumerInput, int>(read, "1.1"); break;
            case "kind": b.RequireQuery<int>("policy.source.update", version); break;
            case "result": b.RequireQuery<ConsumerInput, long>(read, version); break;
            case "private": b.RequireQuery<int>("policy.source.private", version); break;
            case "no_args": b.RequireQuery<int>(read, version); break;
            case "width": b.RequireQuery<WrongWidth, int>(read, version); break;
            case "range": b.RequireQuery<WrongRange, int>(read, version); break;
            case "unit": b.RequireQuery<WrongUnit, int>(read, version); break;
            case "nullable": b.RequireQuery<WrongNullable, int>(read, version); break;
            case "field": b.RequireQuery<WrongName, int>(read, version); break;
            case "items": b.RequireQuery<WrongList, int>("policy.source.labels", version); break;
            case "result_null": b.RequireQuery<string>("policy.source.note", version); break;
            case "result_items": b.RequireQuery<List<string>>("policy.source.names", version); break;
            case "invalid_mask": b.RequireQuery<List<string?>>("policy.source.names", version, resultNullability: "10"); break;
            case "unsupported": b.RequireQuery<object, int>(read, version); break;
            case "state_type": b.RequireState<long>("policy.source.count", version); break;
            case "state_name": b.RequireState<int>("policy.source.other", version); break;
            case "command_mode": b.RequireCommand<ConsumerInput, int>("policy.source.apply", Access.Schedule, version); break;
            case "command_result": b.RequireCommand<ConsumerInput, long>("policy.source.apply", version: version); break;
            case "command_input": b.RequireCommand<WrongWidth, int>("policy.source.apply", version: version); break;
            case "prediction": b.RequireCommand<VoidResult>("policy.source.predicted", Access.Predict, version); break;
        }

        // 双向声明不代表相互授权。Build 应利用所有未清理的 Grant，操作的参数记录由生成器提供。
        b.RequireQuery<ConsumerInput, int>(read, version);
        b.RequireCommand<VoidResult>("policy.source.update", Access.Invoke | Access.Schedule, version);
        b.RequireCommand<ConsumerInput, int>("policy.source.apply", version: version);
        b.RequireState<int>("policy.source.count", version);
        b.RequireQuery<string?>("policy.source.note", version, nullableResult: true);
        b.RequireQuery<List<string?>>("policy.source.names", version, resultNullability: "1");
    }

    [Query("verify", Description = "提供者反向调用"), Export]
    private int Verify(PluginQueryContext ctx) => 10;

    [Transaction("run", Modes = Access.Execute, Description = "验证嵌套调用"), Export]
    private int Run(PluginTransactionContext ctx)
    {
        var request = new ConsumerInput(null, 4);
        int before = ctx.Query(new("policy.source.read", "1.2"), request).Result.GetInt32();
        ctx.Invoke(new("policy.source.update", "1.2"));
        int applied = ctx.Invoke(new("policy.source.apply", "1.2"), request).Result.GetInt32();
        return before + applied + ctx.States.Get<int>("policy.source.count");
    }
}

/// <summary>E01 在 Host 构造之前检查显式声明，不推断任意运行时调用。</summary>
public sealed class DependencyPolicyTests
{
    private static AvlsApplicationBuilder Builder() =>
        AvlsApplication.CreateBuilder().UseManualClock().AddPrincipal("operator");

    /// <summary>两个安装方向都必须支持相互依赖。通过后使用真实查询、嵌套调用和状态读取验证绑定。</summary>
    /// <param name="reverse">为真时先安装提供者。</param>
    /// <returns>等待事务发布。</returns>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RequiredCapabilities_HandleForwardAndCircularReferences(bool reverse)
    {
        var provider = new DependencyProvider(null);
        var consumer = new DependencyConsumer(null);
        var builder = Builder();
        if (reverse) builder.AddPlugin(provider).AddPlugin(consumer);
        else builder.AddPlugin(consumer).AddPlugin(provider);
        await using var app = builder.Build();
        Assert.Equal(0, consumer.Starts);
        await app.StartAsync();
        Assert.Equal(1, consumer.Starts);
        var committed = await app.Client("operator").ExecuteAsync(new("receiver.run"));
        Assert.Equal(CallStatus.Committed, committed.Status);
        Assert.Equal(25, committed.Result.GetInt32()); // 旧值加参数为 7，反向查询后为 14，更新后的状态值为 4。
    }

    /// <summary>单项差异要报告两端、全名、预期和实际，不能等到执行路径才首次发现。</summary>
    /// <param name="problem">错误配置。</param>
    /// <param name="target">提供者局部名。</param>
    /// <param name="detail">授权、类型或字段差异的稳定线索。</param>
    [Theory]
    [InlineData("provider", "read", "未安装")]
    [InlineData("missing", "missing", "未注册")]
    [InlineData("version", "read", "版本 1.1")]
    [InlineData("kind", "update", "查询")]
    [InlineData("result", "read", "结果.")]
    [InlineData("private", "private", "私有能力")]
    [InlineData("no_args", "read", "无参对象")]
    [InlineData("width", "read", "item.x-number-type")]
    [InlineData("range", "read", "item.maximum")]
    [InlineData("unit", "read", "item.x-unit")]
    [InlineData("nullable", "read", "note.type")]
    [InlineData("field", "read", "输入.properties")]
    [InlineData("items", "labels", "labels.items.type")]
    [InlineData("result_null", "note", "结果.type")]
    [InlineData("result_items", "names", "结果.items.type")]
    [InlineData("invalid_mask", "names", "集合元素可空性")]
    [InlineData("unsupported", "read", "可绑定的消费端契约")]
    [InlineData("state_type", "count", "状态类型")]
    [InlineData("state_name", "other", "状态")]
    [InlineData("state_grant", "count", "状态读授权")]
    [InlineData("query_grant", "read", "可用模式")]
    [InlineData("schedule_grant", "update", "Schedule")]
    [InlineData("command_mode", "apply", "可用模式")]
    [InlineData("command_result", "apply", "结果.")]
    [InlineData("command_input", "apply", "item.x-number-type")]
    [InlineData("prediction", "predicted", "跨插件预测")]
    public void Mismatches_AreActionableBeforeStartup(string problem, string target, string detail)
    {
        var consumer = new DependencyConsumer(problem);
        var builder = Builder().AddPlugin(consumer);
        if (problem != "provider") builder.AddPlugin(new DependencyProvider(problem));
        var error = Assert.Throws<InvalidOperationException>(() => builder.Build());
        Assert.Contains("消费者 receiver", error.Message);
        Assert.Contains("提供者 policy.source", error.Message);
        Assert.Contains("目标 policy.source." + target, error.Message);
        Assert.Contains("需要", error.Message);
        Assert.Contains("实际", error.Message);
        Assert.Contains(detail, error.Message);
        Assert.Equal(0, consumer.Starts);
    }
}
