// ============================================================================
// 模块分层：Domain / Society（Avls.Life.Society）
// 文件职责：按实际时间边界检查双边收付、物权、原价条款、两份有效投入、订单占用与剩余预算。
// ============================================================================

using Avls.Framework;
using Avls.Life.Payments;

namespace Avls.Life.Society;

public sealed partial class EncounterPlugin
{
    private void Validate(TransitionContext c)
    {
        var old = c.Before.Get(_ledger);
        var now = c.Current.Get(_ledger);
        var events = now.Recent.Where(e => e.Number > old.High).ToArray();
        if (now.High != old.High + events.Length ||
            events.Where((e, i) => e.Number != old.High + i + 1 || e.At != c.Now.Ticks).Any() ||
            !now.Recent.SequenceEqual(old.Recent.Concat(events).TakeLast(RecentLimit)))
            throw new InvalidOperationException("双边事件漏记、重复或改写。");

        var paid = events.Where(e => e.Kind is "Completed" or "Traded").ToArray();
        foreach (var e in paid) VerifyPayment(e, old, events);
        foreach (var person in _rules.People)
        {
            string who = person.Member;
            var mine = paid.Where(e => e.From == who || e.To == who)
                .Select(e => e.First!.Member == who ? e.First! : e.Second!).SingleOrDefault();
            bool Matches(string end, PeerReceipt? expected)
            {
                string key = who + end;
                var before = c.Before.Get<PeerReceipt>(key);
                return c.Current.Get<PeerReceipt>(key) == (expected ?? before);
            }
            if (!Matches(".commerce.posting", mine) || !Matches(".world.handover", mine is { Units: not 0 } ? mine : null))
                throw new InvalidOperationException("双方成交、实际收付与物权转移必须逐笔配对。");
        }

        for (int i = 0; i < now.Orders.Length; i++)
        {
            var job = _rules.Orders[i];
            var account = now.Orders[i];
            if (account.Id != job.Id || account.Done + account.Held > job.Count ||
                account.Held != now.Pairs.Count(p => p.Offer is { Accepted: true } t && t.Asset == job.Id) ||
                account.Done != old.Orders[i].Done + paid.Count(e => e.Kind == "Completed" && e.Offer!.Asset == job.Id) ||
                account.RemainingFen != (long)(job.Count - account.Done) * job.RewardFen)
                throw new InvalidOperationException("委托的剩余预算、占用和实际完工件数不符。");
        }
        if (c.Duration == TimeSpan.Zero) return;
        var people = Places(c.Current);
        if (!people.SequenceEqual(c.Current.Get(_here)))
            throw new InvalidOperationException("交际现场与身体或位置不符。");
        foreach (var p in now.Pairs)
        {
            var a = people.Single(x => x.Member == p.A);
            var b = people.Single(x => x.Member == p.B);
            bool together = a.Awake && b.Awake && a.Place == b.Place && a.Place != "enroute";
            if (together != (p.Session != 0) || p.Offer is { } t &&
                (!together || !p.ToldA || !p.ToldB || !p.Involves(t.Author) || !p.Involves(t.First) ||
                t.Until <= c.Now.Ticks || t.Number < 1 || t.Number > now.High || t.FirstFen <= 0 ||
                (t.Team ? _rules.Job(t.Asset).Site != a.Place ||
                    t.FirstFen + t.SecondFen != _rules.Job(t.Asset).RewardFen :
                    t.Accepted || t.FirstFen != -t.SecondFen || !_rules.Items.Any(x => x.Id == t.Asset))))
                throw new InvalidOperationException("不在场、无效或逾期的提案不能保留。");
        }
    }

    private void VerifyPayment(Encounter e, EncounterView prior, Encounter[] events)
    {
        var pair = prior.Pairs.Single(p => p.Involves(e.From) && p.Other(e.From) == e.To);
        if (pair.Offer is not { } original || e.Offer is not { } t || original.Until <= e.At ||
            t with { FirstKey = original.FirstKey, SecondKey = original.SecondKey } != original ||
            (e.Kind == "Completed") != t.Team || t.Team != t.Accepted || e.Key <= 0 || e.Effort <= 0 ||
            e.First is not { } a || e.Second is not { } b ||
            a != new PeerReceipt(e.Number, t.Number, t.First, pair.Other(t.First), e.Site, t.Asset,
                t.Team ? 0 : -1, t.FirstFen, e.At) ||
            b != a with { Member = a.Peer, Peer = a.Member, Fen = t.SecondFen, Units = -a.Units })
            throw new InvalidOperationException("不能偷换双方已同意的条款。");
        if (!t.Team)
        {
            if (e.From == t.Author || a.Fen + b.Fen != 0)
                throw new InvalidOperationException("交易必须由另一方接受，且总资金不变。");
            return;
        }

        var job = _rules.Job(t.Asset);
        bool Worked(string person, long key) => key > 0 && (original.Contributed(person)
            ? (person == t.First ? original.FirstKey : original.SecondKey) == key
            : events.Any(x => x.From == person && x.Key == key && x.Offer?.Number == t.Number &&
                x.Kind is "Completed" or "Contributed" && x.Effort == job.Seconds * TimeSpan.TicksPerSecond));
        if (a.Fen + b.Fen != job.RewardFen || e.Site != job.Site ||
            !Worked(a.Member, t.FirstKey) || !Worked(b.Member, t.SecondKey))
            throw new InvalidOperationException("合作收入需要两份来自不同当事人的有效投入。");
    }
}
