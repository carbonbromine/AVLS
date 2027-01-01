// ============================================================================
// 模块分层：Domain / Society（Avls.Life.Society）
// 文件职责：只解释来自冻结机会的结构化交往行为，谈话原文从不触发提案、接受或付款。
// ============================================================================

using Avls.Life.Payments;
using static Avls.Life.Society.SocietyRules;

namespace Avls.Life.Society;

public sealed partial class EncounterPlugin
{
    private bool Apply(Round round, string me, Attempt action)
    {
        var g = action.Gesture;
        string peer = g.Peer;
        int i = Array.FindIndex(round.Pairs, p => p.Involves(me) && p.Other(me) == peer);
        if (i < 0 || g.Session == 0 || round.Pairs[i].Session != g.Session) return false;
        var pair = round.Pairs[i];
        var t = pair.Offer;
        bool authored = t?.Author == me;
        bool mutual = pair.ToldA && pair.ToldB;
        // 对话可以交错。只涉及条件的行为才需要核对原提案版本。
        switch (g.Verb)
        {
            case "Introduce" when !pair.Told(me):
                round.Pairs[i] = me == pair.A ? pair with { ToldA = true } : pair with { ToldB = true };
                round.Record("Introduced", me, peer, action);
                return true;
            case "Talk":
                round.Record("Spoke", me, peer, action);
                return true;
            case "Consider" when mutual && t is null:
                return true;
        }
        if (!mutual || g.Version != (t?.Number ?? 0) ||
            t is not null && (g.Asset != t.Asset || round.Now >= t.Until)) return false;
        long until = Deadline(round.Now, _rules.OfferSeconds);
        switch (g.Verb)
        {
            case "Sell" when t is null && action.Fen > 0 && _rules.Items.Any(x => x.Id == g.Asset):
                t = new(round.Next, me, me, g.Asset, action.Fen, -action.Fen, until);
                break;
            case "Bid" when t is null && action.Fen > 0 && _rules.Items.Any(x => x.Id == g.Asset):
                // 求购只说明愿意付出的价格。卖家不因收到询价就取得物品或失去拒绝权。
                t = new(round.Next, me, peer, g.Asset, action.Fen, -action.Fen, until);
                break;
            case "Invite" when t is null:
                var job = _rules.Job(g.Asset);
                var book = round.Orders.Single(x => x.Id == g.Asset);
                if (job.Site != round.Place(me) || book.Done + book.Held >= job.Count) return false;
                int half = job.RewardFen / 2;
                t = new(round.Next, me, me, g.Asset, half, job.RewardFen - half, until);
                break;
            case "Counter" when t is { Accepted: false } && !authored && action.Fen > 0:
                int pot = t.FirstFen + t.SecondFen;
                int first = !t.Team || t.First == me ? action.Fen : pot - action.Fen;
                if (first == t.FirstFen || first <= 0 || t.Team && first >= pot) return false;
                t = t with { Author = me, Number = round.Next, Until = until, FirstFen = first, SecondFen = pot - first };
                break;
            case "Withdraw" when t is { Accepted: false } && authored:
            case "Decline" when t is { Accepted: false } && !authored:
            case "Quit" when t is { Accepted: true }:
                if (t.Accepted) Reserve(round, t.Asset, -1);
                round.Record(g.Verb, me, peer, action, t);
                round.Pairs[i] = pair with { Offer = null };
                return true;
            case "Accept" when t is { Accepted: false } && !authored:
                if (!t.Team) return Settle(round, i, me, action, t);
                // 接受发生在这个边界，不预留陌生人的岗位或现金。未能接单不产生义务。
                if (round.Pairs.Any(x => x.Offer is { Accepted: true } && (x.Involves(me) || x.Involves(peer))) ||
                    !Reserve(round, t.Asset, 1))
                {
                    round.Record("Unavailable", me, peer, action, t);
                    round.Pairs[i] = pair with { Offer = null };
                    return false;
                }
                t = t with { Accepted = true, Until = Deadline(round.Now, _rules.WorkSeconds) };
                round.Record("Accepted", me, peer, action, t);
                round.Pairs[i] = pair with { Offer = t };
                return true;
            case "Work" when t is { Accepted: true } && !t.Contributed(me):
                var order = _rules.Job(t.Asset);
                if (order.Site != round.Place(me) || g.Seconds != order.Seconds) return false;
                t = me == t.First ? t with { FirstKey = action.Key } : t with { SecondKey = action.Key };
                if (t.FirstKey > 0 && t.SecondKey > 0) return Settle(round, i, me, action, t);
                round.Record("Contributed", me, peer, action, t);
                round.Pairs[i] = pair with { Offer = t };
                return true;
            default:
                return false;
        }
        round.Record(g.Verb == "Counter" ? "Countered" : "Offered", me, peer, action, t);
        round.Pairs[i] = pair with { Offer = t };
        return true;
    }

    private bool Reserve(Round round, string job, int delta)
    {
        int index = Array.FindIndex(round.Orders, b => b.Id == job);
        var book = round.Orders[index];
        if (book.Done + book.Held + delta > _rules.Job(job).Count) return false;
        if (book.Held + delta < 0) throw new InvalidOperationException("委托预留不能为负。");
        round.Orders[index] = book with { Held = book.Held + delta };
        return true;
    }

    private bool Settle(Round round, int index, string me, Attempt action, Terms t)
    {
        var pair = round.Pairs[index];
        string other = pair.Other(t.First);
        var a = new PeerReceipt(round.Next, t.Number, t.First, other, round.Place(me), t.Asset,
            t.Team ? 0 : -1, t.FirstFen, round.Now);
        var b = a with { Member = other, Peer = t.First, Units = -a.Units, Fen = t.SecondFen };

        // 预检返回一个布尔值，不能从中取得他人的资产明细。四次落账同属这一个时间边界。
        bool Post(PeerReceipt entry, string command, bool commit) =>
            round.Context.Invoke(new(entry.Member + "." + command), new PeerPost(entry, commit)).Result.GetBoolean();
        bool Both(bool commit) => Post(a, "commerce.post", commit) && Post(b, "commerce.post", commit) &&
            (t.Team || Post(a, "world.exchange", commit) && Post(b, "world.exchange", commit));

        if (t.Team) Reserve(round, t.Asset, -1);
        if (!Both(false))
        {
            round.Record("Unsettled", me, pair.Other(me), action, t);
            round.Pairs[index] = pair with { Offer = null };
            return false;
        }
        if (!Both(true)) throw new InvalidOperationException("预检后的交割条件发生变化，本次边界必须整体撤销。");
        if (t.Team)
        {
            int i = Array.FindIndex(round.Orders, x => x.Id == t.Asset);
            var book = round.Orders[i];
            round.Orders[i] = book with
            {
                Done = book.Done + 1,
                RemainingFen = checked(book.RemainingFen - _rules.Job(t.Asset).RewardFen)
            };
        }
        round.Pairs[index] = pair with
        {
            Offer = null, Trades = checked(pair.Trades + (t.Team ? 0 : 1)), Jobs = checked(pair.Jobs + (t.Team ? 1 : 0))
        };
        round.Record(t.Team ? "Completed" : "Traded", me, pair.Other(me), action, t, a, b);
        return true;
    }
}
