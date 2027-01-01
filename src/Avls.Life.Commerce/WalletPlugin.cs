// ============================================================================
// 模块分层：Domain / Commerce（Avls.Life.Commerce）
// 文件职责：可选的本人查账入口。只负责设备操作与计时，摘要由收支账的所有者生成。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind;
using Avls.Life.Participation;

namespace Avls.Life.Commerce;

/// <summary>可独立于劳动会话使用的手机钱包。既无资金写权，也不能替角色付款。</summary>
[Plugin("wallet")]
public sealed partial class WalletPlugin : IAvlsPlugin
{
    private readonly ParticipationClock _clock = new("wallet", interruptible: true);
    private readonly StateRef<bool> _shown = StateRef.Define("shown", false);
    private readonly TimeSpan _duration;

    /// <summary>装配一个实际占用屏幕、手和注意力的本人查询入口。</summary>
    /// <param name="seconds">查账所需的有效时间，一至三千六百秒。</param>
    public WalletPlugin(int seconds)
    {
        if (seconds is < 1 or > 3600) throw new ArgumentOutOfRangeException(nameof(seconds));
        _duration = TimeSpan.FromSeconds(seconds);
    }

    /// <summary>只公布设备能力，不长期缓存上一刻的余额。</summary>
    /// <value>钱包的唯一主动机会。</value>
    public static SensePort Port => new("wallet", "account", 50, ["statement"],
        UntilReplaced: true, AllowsDuration: true);

    /// <summary>实际打开账单的参与要求。</summary>
    /// <value>查看必须通过已提交的 Activity。</value>
    public ActionBinding Action => _clock.Bind("statement", "wallet.open",
        new("read", 15, 15, Hands.Either, Awake: true, Screen: true));

    /// <summary>声明最小读取能力，只有收支账在查询结束时发布本人摘要。</summary>
    /// <param name="builder">钱包的装配声明。</param>
    public void Configure(PluginBuilder builder)
    {
        _clock.Register(builder);
        builder.RequireMind();
        builder.RequireCommand("commerce.statement");
        builder.Grant("orient", "director", Access.Execute);
        builder.Grant("open", "lc.activity", Access.Invoke);
    }

    [Transaction("orient", Modes = Access.Execute, Description = "辨认自己的手机钱包"), Export]
    private void Orient(PluginTransactionContext ctx)
    {
        if (ctx.States.Get(_shown)) return;
        ctx.States.Set(_shown, true);
        ctx.Convey(new("account", 1, "手机上能查自己的收支。", 40, Perception.UntilChanged,
            [new("statement", "self", "查看钱包收支", Estimate: new(null, _duration.Ticks))]));
    }

    [Transaction("open", Description = "开始查看本人收支"), Export]
    private EffectResult Open(PluginTransactionContext ctx, [Description("本人账户")] string target,
        [Description("本次尝试键")] long operationKey) =>
        target == "self" && ctx.States.Get(_shown) ? _clock.Begin(ctx, target, operationKey, _duration) : EffectResult.Declined;

    [Transaction("interrupt", Description = "停止查账"), Export]
    private bool Interrupt(PluginTransactionContext ctx, [Description("原会话")] string sessionId,
        [Description("原尝试")] long operationKey) => _clock.Interrupt(ctx, sessionId, operationKey);

    [Transaction("finish", Modes = Access.Predict)]
    private void Finish(PluginTransactionContext ctx) => _clock.Finish(ctx, _ =>
    {
        ctx.Invoke(new("commerce.statement"));
        return true;
    });
}
