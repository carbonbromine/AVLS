// ============================================================================
// 模块分层：Test - Framework（Avls.Framework.Tests）
// 文件职责：验证 D01、D03 的起点积分、双根验证、过滤写入集合与约束逃逸防护。
// ============================================================================

namespace Avls.Framework.Tests;

[Plugin("capacity")]
internal sealed partial class CapacitySource : IAvlsPlugin
{
    private static readonly StateRef<long> Rate = StateRef.Define("rate", 1L);
    private static readonly StateRef<int> Hidden = StateRef.Define("secret", 7);

    /// <summary>在终点清零产能，并对私有槽写回原值。</summary>
    /// <param name="b">只授予积分器速率读权。</param>
    public void Configure(PluginBuilder b)
    {
        b.GrantRead(Rate, "production");
        b.EvolveFromBefore(ctx =>
        {
            Assert.IsNotType<TransactionStates>(ctx.Before);
            ctx.Set(Rate, 0L);
            ctx.Set(Hidden, ctx.Before.Get(Hidden));
        });
        b.ValidateTransition(v =>
        {
            if (v.Duration > TimeSpan.Zero) Assert.Contains("capacity.secret", v.WrittenKeys);
        });
    }
}

[Plugin("production")]
internal sealed partial class Production(int fault) : IAvlsPlugin
{
    private static readonly StateRef<long> Total = StateRef.Define("total", 0L);
    private static readonly StateRef<long> Balance = StateRef.Define("balance", 100L);
    internal TimeSpan CheckedAt { get; private set; }
    internal TransitionContext? Saved { get; private set; }
    internal IntervalContext? Interval { get; private set; }

    /// <summary>检查单位产能与余额总量，两者均属提交前的最终不变量。</summary>
    /// <param name="b">本插件声明。</param>
    public void Configure(PluginBuilder b)
    {
        b.Require("capacity");
        b.Grant("read", "audit", Access.Query);
        b.EvolveFromBefore(ctx =>
        {
            Interval = ctx;
            long units = ctx.Before.Get<long>("capacity.rate") * ctx.Duration.Ticks / TimeSpan.TicksPerSecond;
            if (fault == 1) units++;
            ctx.Set(Total, ctx.Before.Get(Total) + units);
            ctx.Set(Balance, ctx.Before.Get(Balance) - units + (fault == 2 ? 1 : 0));
        });
        b.ValidateTransition(v =>
        {
            Saved = v;
            CheckedAt = v.Now;
            if (v.Duration == TimeSpan.Zero)
            {
                Assert.Empty(v.WrittenKeys);
                Assert.Equal(v.Current.Get(Total), v.Before.Get(Total));
                return;
            }
            Assert.DoesNotContain("capacity.secret", v.WrittenKeys);
            Assert.Contains("capacity.rate", v.WrittenKeys);
            if (fault == 3)
            {
                try { _ = v.Before.Get<int>("capacity.secret"); }
                catch (InvalidOperationException) { /* 捕获后仍必须投毒。 */ }
            }
            long delta = v.Current.Get(Total) - v.Before.Get(Total);
            if (delta < 0 || delta * TimeSpan.TicksPerSecond > v.Before.Get<long>("capacity.rate") * v.Duration.Ticks)
                throw new InvalidOperationException("超额产出");
            if (delta + v.Current.Get(Balance) != v.Before.Get(Balance))
                throw new InvalidOperationException("余额不守恒");
        });
    }

    [Query("read", Description = "读取累计进度"), Export]
    private long Read(PluginQueryContext ctx) => ctx.States.Get(Total);
}

/// <summary>跨安装顺序重放相同一秒，违规草稿不发布。</summary>
public sealed class TransitionTests
{
    /// <summary>起点与终点应分开，越权、超额、余额异常均须原子回滚。</summary>
    /// <param name="reverse">是否先安装积分器。</param>
    /// <param name="fault">0 合法，1 超额，2 余额不守恒，3 越权。</param>
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    [InlineData(false, 3)]
    public async Task LeftEndpointIsStableAndValidationIsAtomic(bool reverse, int fault)
    {
        var producer = new Production(fault);
        var builder = AvlsApplication.CreateBuilder().UseManualClock().AddPrincipal("audit");
        if (reverse) builder.AddPlugin(producer).AddPlugin<CapacitySource>();
        else builder.AddPlugin<CapacitySource>().AddPlugin(producer);
        await using var app = builder.Build();
        await app.StartAsync();
        var result = await app.AdvanceToAsync(TimeSpan.FromSeconds(1));
        Assert.Equal(fault == 0 ? CallStatus.Succeeded : CallStatus.Faulted, result.Status);
        Assert.Equal(fault == 0 ? TimeSpan.FromSeconds(1) : TimeSpan.Zero, app.Now);
        Assert.Equal(fault == 0 ? 1 : 0, app.Revision);
        if (fault == 0) Assert.Equal(1, app.Client("audit").Query(new("production.read")).Result.GetInt64());
        // 失败的转换仍在真实终点核对，回滚只能撤销发布，不能将校验凭据的时刻改回起点。
        Assert.Equal(TimeSpan.FromSeconds(1), producer.CheckedAt);
        Assert.Throws<InvalidOperationException>(() => producer.Saved!.Now);
        Assert.Throws<InvalidOperationException>(() => producer.Saved!.WrittenKeys);
        Assert.Throws<InvalidOperationException>(() => producer.Interval!.Duration);
    }
}
