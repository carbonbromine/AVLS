// ============================================================================
// 模块分层：Sample - 预约仲裁（Avls.LifeCorePrototype）
// 文件职责：两个独立的同刻预测作申请，单一资源所有者在协调阶段排序并统一落账。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.LifeCorePrototype;

/// <summary>唯一座位及两位顾客的资源账。申请只在同一个时间边界内暂存。</summary>
/// <param name="Holder">占用者，空串表示空闲。</param>
/// <param name="Alice">第一位角色余额。</param>
/// <param name="Bob">第二位角色余额。</param>
/// <param name="Income">座位收入。</param>
/// <param name="Reservations">已登记的预约顺序。</param>
/// <param name="Claims">到达但尚未仲裁的申请。</param>
/// <param name="Arrivals">实际收到的不同申请数。</param>
public sealed record SeatBook(string Holder, int Alice, int Bob, int Income, List<string> Reservations,
    List<string> Claims, int Arrivals);

/// <summary>座位拥有者。预约先后由真实预约事务决定，未预约时按稳定标识裁决。</summary>
/// <param name="broken">启用负例，第二次申请已进入处理器后故意拒绝。</param>
[Plugin("seat")]
public sealed partial class SeatPlugin(bool broken = false) : IAvlsPlugin
{
    private static readonly StateRef<SeatBook> Ledger = StateRef.Define("ledger", new SeatBook("", 5, 5, 0, [], [], 0));

    /// <summary>两个独立参与者仅可递交申请，协调阶段统一结算。</summary>
    /// <param name="builder">座位装配器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Grant("reserve", "events", Access.Execute);
        builder.Grant("claim", "alice", Access.Invoke);
        builder.Grant("claim", "bob", Access.Invoke);
        builder.Grant("inspect", "audit", Access.Query);
        builder.Coordinate((ctx, _) =>
        {
            var ledger = ctx.States.Get(Ledger);
            if (ledger.Claims.Count == 0) return;
            // 先比较预约序位，再比较不可由参数伪造的申请人标识。
            int Priority(string id) => ledger.Reservations.IndexOf(id) is var i && i >= 0 ? i : int.MaxValue;
            string winner = ledger.Claims.OrderBy(Priority).ThenBy(id => id, StringComparer.Ordinal).First();
            ctx.States.Set(Ledger, ledger with
            {
                Holder = winner, Alice = ledger.Alice - (winner == "alice" ? 2 : 0),
                Bob = ledger.Bob - (winner == "bob" ? 2 : 0), Income = ledger.Income + 2, Claims = []
            });
        });
        builder.Constraint(ctx =>
        {
            var ledger = ctx.States.Get(Ledger);
            if (ledger.Alice + ledger.Bob + ledger.Income != 10 || ledger.Claims.Count != 0 ||
                ledger.Income != (ledger.Holder == "" ? 0 : 2))
                throw new InvalidOperationException("座位账不平。");
        });
    }

    [Transaction("reserve", Modes = Access.Execute, Description = "登记座位预约。", Consumable = true)]
    [Export]
    private void Reserve(PluginTransactionContext ctx, [Description("预约人")] string id)
    {
        var ledger = ctx.States.Get(Ledger);
        if (id is not ("alice" or "bob") || ledger.Reservations.Contains(id) || ledger.Holder != "")
            ctx.Reject("RESERVATION", "预约不合法。");
        ledger.Reservations.Add(id);
        ctx.States.Set(Ledger, ledger);
    }

    [Transaction("claim", Description = "顾客到达时递交本人申请。")]
    [Export]
    private void Claim(PluginTransactionContext ctx)
    {
        var ledger = ctx.States.Get(Ledger);
        if (ledger.Holder != "" || ledger.Claims.Contains(ctx.Caller)) return;
        ledger.Claims.Add(ctx.Caller);
        ctx.States.Set(Ledger, ledger with { Arrivals = ledger.Arrivals + 1 });
        if (broken && ledger.Claims.Count == 2)
            ctx.Reject("BROKEN_PREDICTION", "故意违反必达预测协议。");
    }

    [Query("inspect", Description = "审计资源守恒。")]
    [Export]
    private SeatBook Inspect(PluginQueryContext ctx) => ctx.States.Get(Ledger);
}

/// <summary>参与者共用相同到达时刻，各自独立发布预测与提交申请。</summary>
internal static class Appointment
{
    internal static void Register(PluginBuilder builder)
    {
        builder.Require("seat");
        var at = LifeScenarios.Start + TimeSpan.FromMinutes(1);
        builder.Predict((ctx, horizon) => ctx.Now < at && at <= horizon ? [new Prediction(at, "arrive")] : []);
    }
}

/// <summary>第一位独立客人。</summary>
[Plugin("alice")]
public sealed partial class AlicePlugin : IAvlsPlugin
{
    /// <summary>声明本人的到达预测。</summary>
    /// <param name="builder">本顾客的装配器。</param>
    public void Configure(PluginBuilder builder) => Appointment.Register(builder);

    [Transaction("arrive", Modes = Access.Predict)]
    private void Arrive(PluginTransactionContext ctx) => ctx.Invoke(new("seat.claim"));
}

/// <summary>第二位独立客人。</summary>
[Plugin("bob")]
public sealed partial class BobPlugin : IAvlsPlugin
{
    /// <summary>声明本人的到达预测。</summary>
    /// <param name="builder">本顾客的装配器。</param>
    public void Configure(PluginBuilder builder) => Appointment.Register(builder);

    [Transaction("arrive", Modes = Access.Predict)]
    private void Arrive(PluginTransactionContext ctx) => ctx.Invoke(new("seat.claim"));
}
