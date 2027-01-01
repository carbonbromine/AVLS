// ============================================================================
// 模块分层：Domain / Society（Avls.Life.Society）
// 文件职责：仅由本人已知称呼、同处机会、当前条款和自己背包生成可做的事，不替当事人选择。
// ============================================================================

using Avls.Life.Mind;
using static Avls.Life.Society.SocietyRules;

namespace Avls.Life.Society;

public sealed partial class SocialPlugin
{
    private static string Clock(long at)
    {
        var t = TimeSpan.FromTicks(at);
        return FormattableString.Invariant($"第{t.Days + 1}天{t.Hours:00}:{t.Minutes:00}:{t.Seconds:00}");
    }

    private string Schedule(Terms t, string peer)
    {
        string author = t.Author == _me ? "我" : peer;
        string deadline = $"{Clock(t.Until)}前";
        if (!t.Team)
        {
            string direction = _me == t.First ? $"我卖给{peer}" : $"{peer}卖给我";
            return $"{author}的报价，{direction}一份{_rules.Goods(t.Asset)}，{Amount(t.FirstFen)}，{deadline}当面同意才成交。";
        }
        var job = _rules.Job(t.Asset);
        int mine = t.Share(_me);
        string terms = FormattableString.Invariant($"合做{job.Name}，各做{job.Seconds}秒，我分{Amount(mine)}，对方分{Amount(job.RewardFen - mine)}。");
        if (!t.Accepted) return $"{author}提议{terms}{deadline}双方同意才接单。";
        string progress = t.Contributed(_me) ? "我已做完，等对方。" :
            t.FirstKey != 0 || t.SecondKey != 0 ? "对方已做完，我还没做完。" : "双方还没做完。";
        return $"已约好{terms}{progress}{deadline}双方都在这里交付才分账。";
    }

    private (string Text, Option[] Options, int Page) Choices(int index, Acquaintance pair, Contact contact,
        string[] bag, string[] catalog, string[] jobs, int page)
    {
        string peer = _peers[index];
        string name = contact.Name;
        string known = contact.Named ? $"{name}在这里。" : $"眼前有{name}，我还不知道对方的名字。";
        if (!contact.Introduced) known += "对方还没听我介绍自己。";
        if (!contact.Introduced || !contact.Named)
        {
            if (jobs.FirstOrDefault() is { } id)
            {
                var job = _rules.Job(id);
                known += FormattableString.Invariant($"附近在招人搭档{job.Name}，各做{job.Seconds}秒，共付{Amount(job.RewardFen)}。");
            }
            known += "互相介绍后可以当面谈合作或转让自己的货物。";
        }
        string identity = known;
        if (contact.Visits > 1) known += FormattableString.Invariant($"我们碰过{contact.Visits}次面。");
        if (contact.Trades + contact.Jobs > 0)
            known += FormattableString.Invariant($"此前成交{contact.Trades}次，共同交付{contact.Jobs}次。");

        Option Make(string verb, string phrase, int seconds, string asset = "", int offset = 0)
        {
            string key = verb switch
            {
                "Introduce" or "Talk" or "Sell" or "Bid" or "Counter" => "speak",
                "Work" => "teamwork", "Consider" => "consider", _ => "respond"
            };
            long version = verb is "Introduce" or "Talk" ? 0 : pair.Offer?.Number ?? 0;
            var gesture = new Gesture(peer, pair.Session, version, verb, asset, seconds);
            string target = FormattableString.Invariant($"{index}_{pair.Session:x}_{version:x}_{verb}_{offset:x}");
            // 机会只声明本人应当报出的数量范围，绝不预填价格。分配总额时给另一方至少留一分。
            var offer = new Possibility(key, target, phrase, Estimate: new(null, seconds * TimeSpan.TicksPerSecond));
            if (verb is "Sell" or "Bid" or "Counter")
            {
                int cap = pair.Offer is { Team: true } t ? t.FirstFen + t.SecondFen - 1 : 10000000;
                offer = offer with { Quantity = new("元", 2, cap) };
            }
            return new(offer, gesture);
        }

        var talk = Make("Talk", $"对{name}说", 3);
        if (!contact.Introduced)
            return (known, [Make("Introduce", $"向{name}自我介绍并说", 5), talk], 0);
        if (!contact.Named) return (known, [talk], 0);
        if (pair.Offer is { } t)
        {
            string terms = Schedule(t, name);
            // 给临期提示保留空间。长历史只影响背景的显示，不缩略交易条件。
            string state = (known.Length + terms.Length > 140 ? identity : known) + terms;
            Option Act(string verb, string phrase) => Make(verb, phrase, 6, t.Asset);
            if (t.Accepted)
            {
                var job = _rules.Job(t.Asset);
                var quit = Act("Quit", $"退出和{name}的{job.Name}合作");
                if (t.Contributed(_me)) return (state, [talk, quit], 0);
                return (state, [Make("Work", $"为和{name}约好的{job.Name}出力", job.Seconds, t.Asset), talk, quit], 0);
            }
            if (t.Author == _me)
                return (state, [talk, Act("Withdraw", $"撤回给{name}的提案")], 0);
            if (!t.Team && t.First == _me && !bag.Contains(t.Asset))
                return (state + "我手头没有可交付的这一份。", [Act("Decline", $"谢绝{name}的提案"), talk], 0);
            string accept = t.Team ? $"和{name}接下{_rules.Job(t.Asset).Name}我分{Amount(t.Share(_me))}" :
                t.First == _me ? $"卖给{name}{_rules.Goods(t.Asset)}收{Amount(t.FirstFen)}" :
                $"向{name}买{_rules.Goods(t.Asset)}付{Amount(t.FirstFen)}";
            string counter = t.Team ? $"向{name}提出改分成我拿" :
                t.First == _me ? $"向{name}还价卖{_rules.Goods(t.Asset)}" : $"向{name}还价买{_rules.Goods(t.Asset)}";
            return (state, [Act("Accept", accept), Act("Counter", counter), Act("Decline", $"谢绝{name}的提案"), talk], 0);
        }

        // 同一个人始终只占一个主题。如果选择过多，可主动花时间再想想别的委托或随身物。
        List<(Option Choice, string Detail)> available = [];
        for (int i = 0; i < _rules.Orders.Length; i++)
        {
            var job = _rules.Orders[i];
            if (!jobs.Contains(job.Id)) continue;
            string detail = FormattableString.Invariant($"{job.Name}各做{job.Seconds}秒，共付{Amount(job.RewardFen)}。");
            available.Add((Make("Invite", $"邀请{name}合做{job.Name}", 7, job.Id, i), detail));
        }
        for (int i = 0; i < _rules.Items.Length; i++)
        {
            var g = _rules.Items[i];
            if (bag.Contains(g.Id))
                available.Add((Make("Sell", $"向{name}报价卖一份{g.Name}", 6, g.Id, i), ""));
            else if (catalog.Contains(g.Id))
                available.Add((Make("Bid", $"向{name}报价求购一份{g.Name}", 6, g.Id, i), ""));
        }
        bool more = available.Count > 3;
        int current = more ? page % ((available.Count + 1) / 2) : 0;
        var visible = available.Skip(current * 2).Take(more ? 2 : 3).ToArray();
        string details = string.Concat(visible.Select(x => x.Detail));
        var text = (known.Length + details.Length > 148 ? identity : known) + details;
        if (visible.Any(v => v.Detail != "")) text += "先平分，可商量。";
        List<Option> choices = [talk, .. visible.Select(x => x.Choice)];
        if (more) choices.Add(Make("Consider", $"再想想和{name}还能谈什么", 3));
        return (text, [.. choices], current);
    }
}
