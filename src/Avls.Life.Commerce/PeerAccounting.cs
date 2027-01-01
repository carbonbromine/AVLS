// ============================================================================
// 模块分层：Domain / Commerce（Avls.Life.Commerce）
// 文件职责：分离商户消费、工资、私人收付和合作分成，只在实际交割边界入账。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Mind;
using Avls.Life.Payments;

namespace Avls.Life.Commerce;

/// <summary>本人终身累计的私人交割分类账。公开雇主与商户均不持有这些资金。</summary>
/// <param name="Paid">向其他人买入累计支付的分数。</param>
/// <param name="Sold">向其他人售出累计收到的分数。</param>
/// <param name="Shares">完成合作得到的累计分成。</param>
public sealed record PeerBook(long Paid, long Sold, long Shares);

public sealed partial class CommercePlugin
{
    private readonly string? _member;
    private readonly StateRef<PeerReceipt> _posting = StateRef.Define("posting", PeerReceipt.None);

    private void RegisterPeers(PluginBuilder b)
    {
        if (_member is null) return;
        b.GrantRead(_posting, "encounters");
        b.Grant("post", "encounters", Access.Invoke);
    }

    private static long Net(PeerBook? book) =>
        book is null ? 0 : checked(book.Sold + book.Shares - book.Paid);

    private static PeerBook Apply(PeerBook book, PeerReceipt r) => r.Units switch
    {
        0 => book with { Shares = checked(book.Shares + r.Fen) },
        1 => book with { Paid = checked(book.Paid - r.Fen) },
        -1 => book with { Sold = checked(book.Sold + r.Fen) },
        _ => throw new InvalidOperationException("私人交接的数量无效。")
    };

    [Transaction("post", Description = "仅在双方预检后按原分录执行收付"), Export]
    private bool Post(PluginTransactionContext ctx, [Description("本方交割凭证")] PeerReceipt receipt,
        [Description("通过双方预检后才写入")] bool commit)
    {
        var last = ctx.States.Get(_posting);
        var account = ctx.States.Get(_accounts);
        if (account.Peers is not { } book || !receipt.Follows(_member, last, ctx.Now.Ticks) ||
            last != ctx.States.GetBefore(_posting) || account.Balance < -receipt.Fen ||
            receipt.Fen > 0 && account.Balance > long.MaxValue - receipt.Fen)
            return false;
        if (!commit) return true;
        long balance = checked(account.Balance + receipt.Fen);
        ctx.States.Set(_posting, receipt);
        ctx.States.Set(_accounts, account with { Balance = balance, Peers = Apply(book, receipt) });
        string reason = receipt.Units switch { 0 => "合作分得", 1 => "向人买入支出", _ => "转售收到" };
        string line = FormattableString.Invariant($"{reason}{Math.Abs(receipt.Fen) / 100m:0.00}元，钱包余额{balance / 100m:0.00}元。");
        ctx.Convey(new("receipt", Revision(ctx), line, 79, 2 * TimeSpan.TicksPerMinute, []));
        return true;
    }

    private long PeerChange(TransitionContext c, Accounts old, Accounts now)
    {
        if (_member is null) return 0;
        var last = c.Before.Get(_posting);
        var entry = c.Current.Get(_posting);
        if (last == entry && old.Peers == now.Peers) return 0;
        if (!entry.Follows(_member, last, c.Now.Ticks) || now.Peers != Apply(old.Peers!, entry))
            throw new InvalidOperationException("私人账本与本方交割凭据不符。");
        return entry.Fen;
    }
}
