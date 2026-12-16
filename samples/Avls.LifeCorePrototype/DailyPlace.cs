// ============================================================================
// 模块分层：Sample - 空间和报告（Avls.LifeCorePrototype）
// 文件职责：落实位置唯一性及移动、报告出具、可见通知、主动阅读之间的延迟。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.LifeCorePrototype;

/// <summary>空间持有的客观事实，只允许审计主体直接查询。</summary>
/// <param name="Location">唯一位置，包括路上这一中间态。</param>
/// <param name="Fish">已经收获的鱼。</param>
/// <param name="Version">报告局部版本。</param>
/// <param name="Ready">是否已经出具报告。</param>
/// <param name="Extended">是否需要较长恢复。</param>
/// <param name="Read">是否已经读完报告。</param>
public sealed record PlaceState(string Location, int Fish, long Version, bool Ready, bool Extended, bool Read);

/// <summary>负责移动、出具和交付报告，检查空间行为的客观前提。</summary>
/// <param name="waitMinutes">到达至出具报告的时间。</param>
/// <param name="extended">初始报告内容。</param>
[Plugin("place")]
public sealed partial class DailyPlacePlugin(int waitMinutes, bool extended) : IAvlsPlugin
{
    private readonly StateRef<PlaceState> _place = StateRef.Define("location",
        new PlaceState("home", 0, 1, false, extended, false));

    /// <summary>意图只能申请移动、阅读和垂钓，审计和报告修订另行授权。</summary>
    /// <param name="builder">空间插件的装配器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Require("mind");
        builder.Require("agenda");
        builder.Require("routine");
        builder.Grant("move", "mind", Access.Invoke);
        builder.Grant("read", "mind", Access.Invoke);
        builder.Grant("fish", "mind", Access.Invoke);
        builder.Grant("fish", "events", Access.Execute);
        builder.Grant("depart", "events", Access.Execute);
        builder.Grant("look", "events", Access.Execute);
        builder.Grant("replace", "events", Access.Execute);
        builder.Grant("inspect", "audit", Access.Query);
        builder.ValidateTransition(ctx =>
        {
            var p = ctx.Current.Get(_place);
            var previous = ctx.Before.Get(_place);
            if (p.Location is not ("home" or "walking" or "clinic" or "river") || p.Fish < 0 ||
                (p.Fish != previous.Fish && (previous.Location != "river" || p.Location != "river")))
                throw new InvalidOperationException("空间或库存不一致。");
        });
    }

    [Transaction("move", Description = "开始前往诊所。")]
    [Export]
    private void Move(PluginTransactionContext ctx)
    {
        var p = ctx.States.Get(_place);
        if (p.Location != "home") ctx.Reject("LOCATION", "已经离家。");
        ctx.Invoke(new("agenda.start"), new { activity = "walk" });
        ctx.States.Set(_place, p with { Location = "walking" });
        ctx.Schedule("arrive", ctx.Now + TimeSpan.FromMinutes(5));
    }

    [Transaction("arrive", Modes = Access.Schedule)]
    private void Arrive(PluginTransactionContext ctx)
    {
        ctx.Invoke(new("agenda.release"), new { activity = "walk" });
        ctx.States.Set(_place, ctx.States.Get(_place) with { Location = "clinic" });
        ctx.Invoke(new("mind.notice"), new { target = "waiting", evidence = "已到诊所，等待报告", version = 1L });
        ctx.Schedule("issue", ctx.Now + TimeSpan.FromMinutes(waitMinutes));
    }

    [Transaction("issue", Modes = Access.Schedule)]
    private void Issue(PluginTransactionContext ctx)
    {
        // 出具本身不产生主观知识。下一分钟通知，只告知可以领取，仍未交付内容。
        ctx.States.Set(_place, ctx.States.Get(_place) with { Ready = true });
        ctx.Schedule("notify", ctx.Now + TimeSpan.FromMinutes(1));
    }

    [Transaction("notify", Modes = Access.Schedule)]
    private void Notify(PluginTransactionContext ctx) => ObservePlace(ctx);

    [Transaction("look", Modes = Access.Execute, Description = "受信感知重新查看现场。", Consumable = true)]
    [Export]
    private void Look(PluginTransactionContext ctx) => ObservePlace(ctx);

    private void ObservePlace(PluginTransactionContext ctx)
    {
        var p = ctx.States.Get(_place);
        if (p.Location == "home")
            ctx.Invoke(new("mind.notice"), new { target = "desk", evidence = "桌上的稿件", version = 1L });
        else if (p.Location == "clinic" && p.Ready && !p.Read)
            ctx.Invoke(new("mind.notice"), new { target = "report", evidence = "可领取报告", version = p.Version });
        else ctx.Reject("NO_EVIDENCE", "当前没有可更新的证据。");
    }

    [Transaction("replace", Modes = Access.Execute, Description = "后台修订未交付的报告。", Consumable = true)]
    [Export]
    private void Replace(PluginTransactionContext ctx)
    {
        var p = ctx.States.Get(_place);
        if (!p.Ready || p.Read) ctx.Reject("NO_REPORT", "当前无法修订。");
        ctx.States.Set(_place, p with { Extended = !p.Extended, Version = checked(p.Version + 1) });
    }

    [Transaction("read", Description = "核对感知时的版本并开始阅读。")]
    [Export]
    private void Read(PluginTransactionContext ctx, [Description("感知证据记录的版本")] long version)
    {
        var p = ctx.States.Get(_place);
        if (p.Location != "clinic" || !p.Ready || p.Read || p.Version != version)
            ctx.Reject("STALE", "请重新查看现场。");
        ctx.Invoke(new("agenda.start"), new { activity = "read" });
        ctx.Schedule("finish", ctx.Now + TimeSpan.FromMinutes(2), new { version });
    }

    [Transaction("finish", Modes = Access.Schedule)]
    private void Finish(PluginTransactionContext ctx, [Description("感知证据记录的版本")] long version)
    {
        ctx.Invoke(new("agenda.release"), new { activity = "read" });
        var p = ctx.States.Get(_place);
        if (p.Version != version)
        {
            ObservePlace(ctx);
            return;
        }
        ctx.States.Set(_place, p with { Read = true });
        ctx.Invoke(new("mind.notice"), new { target = "result", evidence = p.Extended ? "延长观察" : "短时观察", version });
        ctx.Invoke(new("routine.treat"), new { extended = p.Extended });
    }

    // 对照路线。受信行程只能发起移动，不能绕过在途时间或直接设置到达结果。
    [Transaction("depart", Modes = Access.Execute, Description = "离开诊所前往河边。", Consumable = true)]
    [Export]
    private void Depart(PluginTransactionContext ctx)
    {
        var p = ctx.States.Get(_place);
        if (p.Location != "clinic" || !p.Read) ctx.Reject("LOCATION", "先在诊所领取并阅读报告。");
        ctx.Invoke(new("agenda.start"), new { activity = "walk" });
        ctx.States.Set(_place, p with { Location = "walking" });
        ctx.Invoke(new("mind.notice"), new { target = "waiting", evidence = "正在去河边", version = p.Version });
        ctx.Schedule("reach_river", ctx.Now + TimeSpan.FromMinutes(5));
    }

    [Transaction("reach_river", Modes = Access.Schedule)]
    private void ReachRiver(PluginTransactionContext ctx)
    {
        ctx.Invoke(new("agenda.release"), new { activity = "walk" });
        var p = ctx.States.Get(_place);
        ctx.States.Set(_place, p with { Location = "river" });
        ctx.Invoke(new("mind.notice"), new { target = "river", evidence = "已到达河边", version = p.Version });
    }

    [Transaction("fish", Modes = Access.Invoke | Access.Execute, Description = "尝试在河边取得一条鱼。", Consumable = true)]
    [Export]
    private void Fish(PluginTransactionContext ctx)
    {
        var p = ctx.States.Get(_place);
        if (p.Location != "river") ctx.Reject("LOCATION", "只有到达河边才能垂钓。");
        ctx.States.Set(_place, p with { Fish = checked(p.Fish + 1) });
    }

    [Query("inspect", Description = "核对实际位置、报告与库存。")]
    [Export]
    private PlaceState Inspect(PluginQueryContext ctx) => ctx.States.Get(_place);
}
