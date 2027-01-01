// ============================================================================
// 模块分层：Domain / Society（Avls.Life.Society）
// 文件职责：仅向当事人投递当面发言、交付事实和当前能执行的机会，分开呈现自己的话与对方的说法。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Mind;
using static Avls.Life.Society.SocietyRules;

namespace Avls.Life.Society;

public sealed partial class SocialPlugin
{
    private Moment Experience(Dispatch delivery, string name)
    {
        var e = delivery.Fact;
        bool mine = e.From == _me;
        string who = mine ? "我" : name;
        var t = e.Offer;
        string text = e.Kind switch
        {
            "Spoke" => $"{who}说过「{delivery.Words}」。",
            "Introduced" => $"{who}作了自我介绍，说「{delivery.Words}」。",
            "Offered" or "Countered" => Schedule(t!, name),
            "Withdraw" => $"{who}撤回了提案。",
            "Decline" => $"{who}谢绝了提案。",
            "Unavailable" => "这次没有接到委托，没有分账。",
            "Accepted" => $"我和{name}共同接下了{_rules.Job(t!.Asset).Name}。",
            "Contributed" => $"{who}做完了{_rules.Job(t!.Asset).Name}中自己那份，整单还没有交付。",
            "Quit" => $"{who}退出了合作，这次没有分账。",
            "Expired" when t!.Accepted => $"与{name}的合作到期未完成，双方均未收款。",
            "Expired" => $"我和{name}的提案已经过期，没有成交。",
            "Separated" => "我们没能继续当面办理，原约定已失效，没有交割。",
            "Unsettled" => $"我和{name}没能办成交割，钱和物都没有转手。",
            "Completed" => $"我和{name}各自出力做完了{_rules.Job(t!.Asset).Name}，我实际收到{Amount(t.Share(_me))}。",
            "Traded" => t!.First == _me ? $"我把一份{_rules.Goods(t.Asset)}交给{name}，收到{Amount(t.FirstFen)}。" :
                $"我付给{name}{Amount(t.FirstFen)}，拿到一份{_rules.Goods(t.Asset)}。",
            _ => throw new InvalidOperationException("不能投递未定义的现场事实。")
        };
        if (delivery.Words.Length > 0 && e.Kind is not ("Spoke" or "Introduced"))
            text += $"{who}附了一句话「{delivery.Words}」。";
        int weight = e.Kind switch
        {
            "Completed" or "Traded" => 3,
            "Unsettled" or "Expired" or "Separated" or "Unavailable" => 1,
            _ when mine => 0,
            "Contributed" or "Quit" => 2,
            _ => 1
        };
        return new(e.Number, e.At, e.Kind, mine, delivery.Words, text, weight);
    }

    private static PersonCue Evidence(Contact person, Moment? basis)
    {
        // 有界的本人情境只用来读懂当前交流。旧引语保留原发言方向和时刻，不可作为新评价依据。
        long last = person.Recent.LastOrDefault()?.At ?? 0;
        var lines = person.Recent.Where(e => e.Number != basis?.Number &&
                last - e.At < 6 * TimeSpan.TicksPerHour && (e.Words.Length > 0 || e == person.Recent.LastOrDefault()))
            .TakeLast(2).ToArray();
        string Quote(Moment e) => $"{Clock(e.At)}，{e.Text}";
        if (lines.Sum(e => Quote(e).Length) > 320) lines = [lines[^1]];
        return new(person.Name, basis?.Number ?? 0, basis?.At ?? 0, basis?.Text ?? "", basis?.Weight ?? 0,
            string.Concat(lines.Select(Quote)), lines.FirstOrDefault()?.At ?? 0);
    }

    [Transaction("show", Description = "更新本人的连续现场与实际送达的双边事件"), Export]
    private void Show(PluginTransactionContext ctx, [Description("只含本人的相遇与回执")] Scene scene)
    {
        var bag = ctx.States.Get<string[]>("world.offerable");
        var catalog = ctx.States.Get<string[]>("world.catalog");
        var links = ctx.States.Get(_links);
        long revision = ctx.States.Get(_revision);
        for (int i = 0; i < links.Length; i++)
        {
            var before = links[i];
            string peer = _peers[i];
            var pair = scene.Present.SingleOrDefault(p => p.Involves(_me) && p.Other(_me) == peer);
            var news = scene.News.Where(x => x.Fact.From == peer || x.Fact.To == peer).ToArray();
            if (pair is null && before.Person is not { Here: true } && news.Length == 0) continue;

            var face = _rules.FaceOf(peer);
            bool named = pair?.Told(peer) ?? before.Person?.Named ?? false;
            string name = named ? face.Name : face.Appearance;
            var person = before.Person ?? new Contact(Topic(i), name, false, false, false, 0, 0, 0, 0, 0, []);
            var fresh = news.Select(d => Experience(d, name)).ToArray();
            person = person with
            {
                Name = name, Named = named, Introduced = pair?.Told(_me) ?? person.Introduced, Here = pair is not null,
                Visits = pair?.Visits ?? person.Visits, Trades = pair?.Trades ?? person.Trades, Jobs = pair?.Jobs ?? person.Jobs,
                Heard = checked(person.Heard + fresh.Count(x => x.Words.Length > 0 && !x.Mine)),
                Sent = checked(person.Sent + fresh.Count(x => x.Words.Length > 0 && x.Mine)),
                Recent = [.. person.Recent.Concat(fresh).TakeLast(8)]
            };
            var basis = fresh.LastOrDefault(m => m.Weight > 0) ?? before.Basis;
            var cue = Evidence(person, basis);
            Impression impression;
            Option[] menu = [];
            int page = 0;
            if (pair is null)
            {
                impression = fresh.Length != 0
                    ? new(Topic(i), 0, $"现在没法和{name}当面交流了。", 82,
                        2 * TimeSpan.TicksPerMinute, [], Person: cue)
                    : new(Topic(i), 0, "", 0, 0, []);
            }
            else
            {
                (string text, menu, page) = Choices(i, pair, person, bag, catalog, scene.Open, before.Page);
                // 自己同意合作也是新的义务，必须有机会注意到它，绝不能因此给对方加信任。
                bool newEvidence = fresh.Any(x => x.Weight > 0 || x.Kind == "Accepted");
                bool reminder = pair.Offer is { Accepted: true } order && !order.Contributed(_me) &&
                    ctx.Now.Ticks >= _rules.Reminder(order);
                if (reminder) text += "离约定的交付时间不远了。";
                int salience = reminder ? 94 : newEvidence ? 90 : pair.Offer is not null ? 75 : !named ? 56 : 46;
                // 一次发言只引起一次新刺激。无变化的现场不换版，不重开已消费的机会。
                if (fresh.Length == 0 && before.Shown is { Salience: > 0 } last &&
                    last.Text == text && last.Person == cue && last.Options.SequenceEqual(menu.Select(o => o.Offer))) continue;
                impression = new(Topic(i), 0, text, salience, Avls.Life.Mind.Perception.UntilChanged,
                    menu.Select(x => x.Offer).ToArray(), Person: cue);
            }
            ctx.Convey(impression with { Version = checked(++revision) });
            links[i] = new(person, page, basis, impression, menu);
        }
        if (revision == ctx.States.Get(_revision)) return;
        ctx.States.Set(_links, links);
        ctx.States.Set(_revision, revision);
    }
}
