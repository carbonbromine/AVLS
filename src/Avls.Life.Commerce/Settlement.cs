// ============================================================================
// 模块分层：Domain / Commerce（Avls.Life.Commerce）
// 文件职责：只按装配时的价表结算。用同根交付、本人钱包、雇主和收款方四处证据核对资金流。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Mind;
using Avls.Life.Payments;

namespace Avls.Life.Commerce;

/// <summary>账户所有者认可的单个收费来源。没有登记的插件没有支付入口。</summary>
/// <param name="Provider">实际提供者的插件标识。</param>
/// <param name="Prices">由提供者展示的全部报价，启动时与原件逐项核对。</param>
public sealed record PriceBook(string Provider, Price[] Prices);

/// <summary>消费环境的受信装配，不包含模型选择或行动次序。</summary>
/// <param name="OpeningFen">本人进入模拟时已有的资产，单位分。</param>
/// <param name="Books">各项业务共同使用的钱包和价表登记。</param>
/// <param name="HasWallet">是否装配本人可操作的收支查询端。</param>
/// <param name="EquipmentSource">提供随身工具种类的受信插件。没有工具要求时省略。</param>
/// <param name="CombinedDesk">仅用于重建原先把余额和职位绑定在同一公告中的实验。</param>
public sealed record MarketSetup(long OpeningFen, PriceBook[] Books, bool HasWallet = false,
    string? EquipmentSource = null, bool CombinedDesk = false);

/// <summary>一个独立收款方在当前环境内累积的营业收入。</summary>
/// <param name="Name">稳定的收款方名称。</param>
/// <param name="Fen">实际到账分数，拒付不计。</param>
public sealed record Merchant(string Name, long Fen);

/// <summary>一笔已交付或明确拒付的原始回执。报价不等于实付。</summary>
/// <param name="Number">自一开始的流水号，截断后仍连续。</param>
/// <param name="OperationKey">Activity 签发的原尝试。</param>
/// <param name="Provider">交付项目的提供者。</param>
/// <param name="Price">本次原报价。</param>
/// <param name="Paid">是否实际交付并扣款。假表示当时余额不足。</param>
/// <param name="BalanceAfter">该笔处理后的本人余额。</param>
/// <param name="At">实际收款或拒付的逻辑刻度。</param>
public sealed record PaymentReceipt(long Number, long OperationKey, string Provider, Price Price, bool Paid,
    long BalanceAfter, long At);

/// <summary>消费快照，全部金额为整数分。累计收入独立于最近回执的保留期。</summary>
/// <param name="Merchants">各收款方累计实际所得。</param>
/// <param name="Spent">本人累计支出。</param>
/// <param name="Recent">最近十六笔成交与拒付。被中断且未交付的操作不收费。</param>
public sealed record PaymentBook(Merchant[] Merchants, long Spent, PaymentReceipt[] Recent);

public sealed partial class CommercePlugin
{
    private readonly StateRef<long> _notice = StateRef.Define("notice", 0L);
    private readonly MarketSetup? _market;
    private readonly long _initialTreasury;
    private bool SeparatePay => _market is { CombinedDesk: false };

    /// <summary>可消费时工资累计与钱包余额分别投影。消费不会撤销另一件事已经取得的工作许可。</summary>
    /// <value>宿主应以实际装配的端口登记到 Mind。</value>
    public SensePort Desk => SeparatePay ? Port with
    {
        Metric = "earned_fen", Keys = HasShifts ? ["practice", "work", "attend"] : Port.Keys
    } : Port;

    private long Measure(Accounts account) => !SeparatePay ? account.Balance : _contract is null ?
        _initialTreasury - account.Treasury : checked(account.Balance + account.Market!.Spent - _market!.OpeningFen - Net(account.Peers));

    /// <summary>只有本人实际尝试付款后才能收到回执，不能由此发起支付。</summary>
    /// <value>独立的短期提示，不挤占工作与培训的业务会话。</value>
    public static SensePort ReceiptPort => new("commerce", "receipt", 90, [], UntilReplaced: true, AllowsTone: true);

    private static PaymentBook? PrepareMarket(MarketSetup? input, long treasury, out MarketSetup? frozen)
    {
        frozen = null;
        if (input is null) return null;
        if (input.OpeningFen < 0 || input.OpeningFen > long.MaxValue - treasury ||
            input.Books is null || input.Books.Any(b => b is null || string.IsNullOrWhiteSpace(b.Provider) ||
                b.Prices is not { Length: > 0 } || b.Prices.Any(p => p is null)) ||
            input.Books.DistinctBy(b => b.Provider).Count() != input.Books.Length)
            throw new ArgumentException("期初资金或价表来源无效。");
        var prices = input.Books.SelectMany(b => b.Prices).ToArray();
        foreach (var price in prices) price.Validate();
        if (prices.DistinctBy(p => p.Code).Count() != prices.Length)
            throw new ArgumentException("不同收费项目必须有独立的价目编号。");
        frozen = input with { Books = input.Books.Select(b => b with
        {
            Prices = b.Prices.OrderBy(p => p.Code, StringComparer.Ordinal).ToArray()
        }).ToArray() };
        return new(prices.Select(p => p.Seller).Distinct().Order(StringComparer.Ordinal)
            .Select(name => new Merchant(name, 0)).ToArray(), 0, []);
    }

    private void RegisterMarket(PluginBuilder b)
    {
        if (_market!.HasWallet) b.Grant("statement", "wallet", Access.Invoke);
        foreach (var owner in _market.Books)
        {
            var provider = owner.Provider;
            b.RequireState<Price[]>(provider + ".posted");
            b.RequireState<PaidDelivery>(provider + ".issued");
            b.Grant("check", provider, Access.Invoke);
            b.Grant("pay", provider, Access.Invoke);
            b.Constraint(c =>
            {
                if (!c.States.Get<Price[]>(provider + ".posted").SequenceEqual(owner.Prices))
                    throw new InvalidOperationException("实际价目与登记的收款方或金额不符。");
            });
        }
    }

    private Price? Find(string caller, string code) => _market?.Books
        .SingleOrDefault(b => b.Provider == caller)?.Prices.SingleOrDefault(p => p.Code == code);

    [Transaction("check", Description = "只核验已登记项目的支付能力"), Export]
    private bool Check(PluginTransactionContext ctx, [Description("原价目编号")] string code,
        [Description("原尝试键")] long operationKey) => Settle(ctx, code, operationKey, false);

    [Transaction("pay", Description = "实际交付时按原价目一次结算"), Export]
    private bool Pay(PluginTransactionContext ctx, [Description("原价目编号")] string code,
        [Description("原尝试键")] long operationKey) => Settle(ctx, code, operationKey, true);

    private bool Settle(PluginTransactionContext ctx, string code, long key, bool collect)
    {
        var a = ctx.States.Get(_accounts);
        // 收费操作不支持挂起后迟到交付。一个角色同一时刻只有一笔前台消费。
        // 保存最后一次尝试键，即使早期回执已经被回收也不能再次扣款。
        if (a.Market is not { } book || Find(ctx.Caller, code) is not { } price ||
            key <= (book.Recent.LastOrDefault()?.OperationKey ?? 0)) return false;
        bool enough = a.Balance >= price.Fen;
        if (enough && !collect) return true;
        int amount = enough ? price.Fen : 0;
        long balance = a.Balance - amount;
        long number = checked((book.Recent.LastOrDefault()?.Number ?? 0) + 1);
        var receipt = new PaymentReceipt(number, key, ctx.Caller, price, enough, balance, ctx.Now.Ticks);
        var merchants = book.Merchants.Select(m => m.Name != price.Seller ? m :
            m with { Fen = checked(m.Fen + amount) }).ToArray();
        ctx.States.Set(_accounts, a with
        {
            Balance = balance,
            Market = new(merchants, checked(book.Spent + amount), [.. book.Recent.TakeLast(15), receipt])
        });
        // 旧版共享同一主题，付款会给职位换版并意外撤回搁置许可。新装配仅更新收支通知。
        if (enough && !SeparatePay) Publish(ctx);
        string message = enough
            ? FormattableString.Invariant($"已向{price.Seller}付了{price.Fen / 100m:0.00}元，余额{balance / 100m:0.00}元。")
            : FormattableString.Invariant($"{price.Seller}要收{price.Fen / 100m:0.00}元，我只有{balance / 100m:0.00}元，还差{(price.Fen - balance) / 100m:0.00}元，没能成交，也没扣钱。");
        ctx.Convey(new("receipt", Revision(ctx), message, enough ? 67 : 90,
            2 * TimeSpan.TicksPerMinute, [], enough ? 0 : -35));
        return enough;
    }

    private long Revision(PluginTransactionContext ctx)
    {
        long v = checked(ctx.States.Get(_notice) + 1);
        ctx.States.Set(_notice, v);
        return v;
    }

    private void WageNotice(PluginTransactionContext ctx, Job job, long balance)
    {
        if (SeparatePay || _market!.HasWallet)
        {
            string text = FormattableString.Invariant($"{job.Title}的报酬到账{job.PayFen / 100m:0.00}元，当前余额{balance / 100m:0.00}元。");
            ctx.Convey(new("receipt", Revision(ctx), text, 78, 2 * TimeSpan.TicksPerMinute, [], 10));
        }
        else if (ctx.States.Get(_notice) > 0)
            ctx.Convey(new("receipt", Revision(ctx), "", 0, 0, []));
    }

    [Transaction("statement", Description = "本人查询完成后显示钱包摘要"), Export]
    private void Statement(PluginTransactionContext ctx)
    {
        var account = ctx.States.Get(_accounts);
        var book = account.Market!;
        long earned = _contract is null ? _initialTreasury - account.Treasury : Measure(account);
        string text = FormattableString.Invariant($"刚查到钱包余额{account.Balance / 100m:0.00}元，累计工资{earned / 100m:0.00}元，累计消费{book.Spent / 100m:0.00}元。");
        if (account.Peers is { } peers)
            text += FormattableString.Invariant($"与人交易共付{peers.Paid / 100m:0.00}元，收{peers.Sold / 100m:0.00}元，合作分得{peers.Shares / 100m:0.00}元。");
        if (book.Recent.LastOrDefault() is { } recent)
            text += recent.Paid
                ? FormattableString.Invariant($"最近一次向{recent.Price.Seller}付了{recent.Price.Fen / 100m:0.00}元。")
                : $"最近一次在{recent.Price.Seller}没有付成。";
        // 往来只以本人可见的文字短暂出现。雇主预算、其他商家、操作键和价目表都不进入观察。
        ctx.Convey(new("receipt", Revision(ctx), text, 90, 2 * TimeSpan.TicksPerMinute, []));
    }

    // 当前根最多一笔前台交易。核对金额时不依赖回执中的 Paid，也不把工资和支出的净值当成毛收入。
    private long CheckPayment(TransitionContext c, Accounts old, Accounts now, long peer)
    {
        var before = old.Market!;
        var after = now.Market!;
        var setup = _market!;
        if (after.Spent < 0 || after.Spent != after.Merchants.Sum(m => m.Fen) ||
            after.Merchants.Any(m => m.Fen < 0) || after.Merchants.Length != before.Merchants.Length ||
            _contract is null && checked(now.Balance + now.Treasury + after.Spent) != setup.OpeningFen + _initialTreasury)
            throw new InvalidOperationException("钱包、雇主和商户合计不守恒。");

        var prior = before.Recent.LastOrDefault();
        var last = after.Recent.LastOrDefault();
        var next = prior == last ? null : last;
        foreach (var owner in setup.Books)
        {
            string state = owner.Provider + ".issued";
            var delivery = c.Current.Get<PaidDelivery>(state);
            bool changed = c.Before.Get<PaidDelivery>(state) != delivery;
            if (changed != (next is { Paid: true } && next.Provider == owner.Provider) ||
                changed && (delivery.OperationKey != next!.OperationKey || delivery.Code != next.Price.Code))
                throw new InvalidOperationException("付款与提供者实际交付不一致。");
        }
        long paid = after.Spent - before.Spent;
        if (next is null)
        {
            if (paid != 0 || !before.Recent.SequenceEqual(after.Recent) ||
                !before.Merchants.SequenceEqual(after.Merchants))
                throw new InvalidOperationException("没有新回执时不能改变收款账。");
            return 0;
        }
        if (Find(next.Provider, next.Price.Code) != next.Price || next.Number != (prior?.Number ?? 0) + 1 ||
            next.OperationKey <= (prior?.OperationKey ?? 0) || next.BalanceAfter != now.Balance - peer ||
            next.Paid != (old.Balance >= next.Price.Fen) || paid != (next.Paid ? next.Price.Fen : 0) ||
            !after.Recent.SequenceEqual(before.Recent.TakeLast(15).Append(next)) ||
            !after.Merchants.SequenceEqual(before.Merchants.Select(m => m.Name == next.Price.Seller ?
                m with { Fen = checked(m.Fen + paid) } : m)))
            throw new InvalidOperationException("报价、支付能力、流水或收款方不一致。");
        return paid;
    }
}
