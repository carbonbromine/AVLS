// ============================================================================
// 模块分层：Test - Mind（Avls.Life.Mind.Tests）
// 文件职责：错开委托截止与业务完成边界，验证主动投入期限、被动受理和原键收尾。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.Life.Memory;
using Avls.Life.Mind;
using Avls.Life.Participation;

namespace Avls.Life.Mind.Tests;

[Plugin("brief")]
internal sealed partial class BriefService(bool passive, long lifetime) : IAvlsPlugin
{
    private readonly StateRef<Capacity> _capacity = StateRef.Define<Capacity>("capacity",
        new(100, true, true, true, true, true, "here"));
    private readonly ParticipationClock _clock = new("brief", passive);
    internal ActionBinding Action => _clock.Bind("engage", "brief.begin", new("ready", 1, 2, Awake: true));
    internal static TimeSpan Duration => TimeSpan.FromTicks(170000003);

    /// <summary>提供者仅授予投递和实际开始权限。</summary>
    /// <param name="b">本测试提供者的装配配置。</param>
    public void Configure(PluginBuilder b)
    {
        b.RequireMind();
        _clock.Register(b);
        b.GrantRead(_capacity, "lc.activity");
        b.Grant("offer", "director", Access.Execute);
        b.Grant("begin", "lc.activity", Access.Invoke);
    }

    [Transaction("offer", Modes = Access.Execute, Description = "投递一条有期限的机会"), Export]
    private void Offer(PluginTransactionContext ctx) =>
        ctx.Convey(new("chance", 1, "现在可以开始。", 60, lifetime, [new("use", "local", "开始参与")]));

    [Transaction("begin", Description = "开始持续一段时间的真实会话"), Export]
    private EffectResult Begin(PluginTransactionContext ctx, [Description("原目标")] string target,
        [Description("真实尝试键")] long operationKey) => _clock.Begin(ctx, target, operationKey, Duration);

    [Transaction("finish", Modes = Access.Predict)]
    private void Finish(PluginTransactionContext ctx) => _clock.Finish(ctx, target => target == "local");
}

/// <summary>主动参与每个区间都要有有效授权，已受理的被动过程只等原键证据。</summary>
public sealed class EngagementTests
{
    /// <summary>已获得的投入可结算到授权端点。少一刻即无法完成主动行动，被动过程不借持续投入。</summary>
    /// <param name="passive">被动等待或持续投入。</param>
    /// <param name="lifetime">启动决定和机会共同有效的刻度数。</param>
    /// <param name="completes">是否应当取得确实完成的反馈。</param>
    /// <returns>检查到期点、完成点、原键及失效后观察。</returns>
    [Theory]
    [InlineData(false, 1, false)]
    [InlineData(false, 170000002, false)]
    [InlineData(false, 170000003, true)]
    [InlineData(true, 1, true)]
    public async Task GroundExpiresAfterStart(bool passive, long lifetime, bool completes)
    {
        var service = new BriefService(passive, lifetime);
        await using var app = AvlsApplication.CreateBuilder().UseManualClock().AddPrincipal("director")
            .AddModelPrincipal("actor", "lc.mind.observe", "lc.dm.intend")
            .AddPlugin(service).AddPlugin(new MemoryPlugin())
            .AddPlugin(new MindPlugin([new("brief", "chance", 80, ["use"])], "brief", "我想试一次。"))
            .AddPlugin(new DmPlugin([new("brief", "chance", "use", "engage", [])]))
            .AddPlugin(new ActivityPlugin(["lc.dm"], "lc.dm", "brief", [service.Action])).Build();
        await app.StartAsync();
        Assert.Equal(CallStatus.Committed, (await app.Client("director").ExecuteAsync(new("brief.offer"))).Status);
        var role = new Responses("开始参与");
        await using var s = new MindSession(app, role);
        var initial = await s.RunUntilAsync(TimeSpan.Zero);
        Assert.Equal(DriveMode.Activity, initial.Next!.Mode);
        Assert.Equal(passive ? "Accepted" : "Running", initial.Next.Latest.Stage);
        Assert.Equal(passive ? (long?)null : lifetime, initial.Next.At);
        var end = await s.RunUntilAsync(BriefService.Duration * 4);
        Assert.Equal(LifeStop.Horizon, end.Stop);
        var result = Assert.Single(end.Events, e => e.Decision is null);
        Assert.Equal(completes ? "Completed" : "Interrupted", result.Latest.Stage);
        Assert.Equal(completes ? BriefService.Duration : TimeSpan.FromTicks(lifetime), result.At);
        Assert.Equal(initial.Next.Latest.OperationKey, result.Latest.OperationKey);
        Assert.Equal(2, role.Heard.Count);
        Assert.Contains(completes ? "我做完了" : "没能完成", role.Heard.Last());
        Assert.DoesNotContain("此刻我想得到的做法", role.Heard.Last());
        Assert.Equal(completes ? "Quiet" : "Reminder", end.Next!.Cause);
    }
}
