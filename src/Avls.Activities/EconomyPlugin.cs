// ============================================================================
// 模块分层：Domain / Plugin - 经济与账本（Avls.Activities）
// 文件职责：维护个人、商店与雇主账户，购物和结薪均为同一事务内的双边转账，所有金额按分计算。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.LifeModel;

namespace Avls.Activities;

/// <summary>一笔转账同时变动的两个账户。</summary>
/// <param name="Id">转账的因果编号。</param>
/// <param name="From">付款账户。</param>
/// <param name="To">收款账户。</param>
/// <param name="Cents">转账正金额，单位分。</param>
/// <param name="Subject">关联的物件或工作批次。</param>
public sealed record Transfer(long Id, string From, string To, int Cents, string Subject);

/// <summary>明细裁剪不影响总额和累计交易笔数。</summary>
/// <param name="Name">账户标识。</param>
/// <param name="Cents">余额，不能为负。</param>
public sealed record Account(string Name, long Cents);

/// <summary>审计端可查看的完整余额及最近交易。</summary>
/// <param name="Accounts">稳定顺序的独立账户。</param>
/// <param name="Count">累积转账笔数。</param>
/// <param name="Recent">最多三十二条转账记录。</param>
public sealed record Ledger(Account[] Accounts, long Count, Transfer[] Recent)
{
    internal long Balance(string name) => Accounts.Single(a => a.Name == name).Cents;
    internal Ledger Post(Transfer t) => new(Accounts.Select(a => a.Name == t.From
        ? a with { Cents = checked(a.Cents - t.Cents) }
        : a.Name == t.To ? a with { Cents = checked(a.Cents + t.Cents) } : a).ToArray(),
        checked(Count + 1), Recent.Append(t).TakeLast(32).ToArray());
}

/// <summary>资金的唯一写入者。不提供指定任意收款人的转账功能。</summary>
/// <remarks>库存归世界所有。扣款和交货经同步嵌套事务共同发布，任何协议故障均整根撤销。</remarks>
/// <param name="wallets">人物的起始金额，单位分。</param>
/// <param name="budget">雇主可支付的总工资，单位分。</param>
[Plugin("bank")]
public sealed partial class EconomyPlugin(IReadOnlyDictionary<string, int> wallets, int budget) : IAvlsPlugin
{
    private readonly long _total = wallets.Values.Sum(x => (long)x) + budget;
    private readonly StateRef<Ledger> _ledger = StateRef.Define("ledger", new Ledger(
        [.. wallets.Select(x => new Account(x.Key, x.Value)), new("shop", 0), new("employer", budget)], 0, []));

    /// <summary>按交易类型分别授权，所有提交都核验总额守恒。</summary>
    /// <param name="builder">本实例的装配器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Grant("charge", "world", Access.Invoke);
        builder.Grant("wage", "work", Access.Invoke);
        builder.Grant("balance", "life", Access.Query);
        builder.Grant("inspect", "audit", Access.Query);
        builder.RequireCommand<Evidence, long>("trace.add");
        builder.Constraint(ctx =>
        {
            var accounts = ctx.States.Get(_ledger).Accounts;
            if (accounts.Any(a => a.Cents is < 0 or > int.MaxValue) || accounts.Sum(x => x.Cents) != _total)
                throw new InvalidOperationException("有账户越界或资金总额不守恒。");
        });
    }

    [Query("balance", Description = "供本人查看可支配金额。"), Export]
    private int Balance(PluginQueryContext ctx, [Description("账户所属者")] string actor) =>
        checked((int)ctx.States.Get(_ledger).Balance(actor));

    [Query("inspect", Description = "核对全部余额和最近交易。"), Export]
    private Ledger Inspect(PluginQueryContext ctx) => ctx.States.Get(_ledger);

    [Transaction("charge", Description = "仅在世界交货时向商家支付，零表示未成交。"), Export]
    private long Charge(PluginTransactionContext ctx, [Description("购买者")] string actor,
        [Description("价款分数")] int cents, [Description("商品实例")] string item,
        [Description("购买动作")] long start) => Pay(ctx, actor, actor, "shop", cents, item, start);

    [Transaction("wage", Description = "仅在工作批次完成时从雇主账户结薪。"), Export]
    private long Wage(PluginTransactionContext ctx, [Description("劳动者")] string actor,
        [Description("约定报酬分数")] int cents, [Description("批次标识")] string batch,
        [Description("工作凭据")] long start) => Pay(ctx, actor, "employer", actor, cents, batch, start);

    private long Pay(PluginTransactionContext ctx, string actor, string from, string to, int cents, string subject, long start)
    {
        if (cents <= 0 || from == to) throw new InvalidOperationException("无效的双边转账。");
        var ledger = ctx.States.Get(_ledger);
        if (ledger.Balance(from) < cents) return 0;
        long id = ctx.Invoke<long>("trace.add", new Evidence(actor, "transfer",
            $"{from} → {to}，{cents} 分，关联 {subject}", [start]));
        ctx.States.Set(_ledger, ledger.Post(new(id, from, to, cents, subject)));
        return id;
    }
}
