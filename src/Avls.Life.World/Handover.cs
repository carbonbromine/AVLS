// ============================================================================
// 模块分层：Domain / World（Avls.Life.World）
// 文件职责：只交接个人已持有的合法实物，保留原批次及寿命，逐字段验证所有权变化。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Payments;

namespace Avls.Life.World;

public sealed partial class WorldPlugin
{
    private readonly string? _member;
    private readonly StateRef<string[]> _catalog = StateRef.Define<string[]>("catalog", []);
    private readonly StateRef<string[]> _offerable = StateRef.Define<string[]>("offerable", []);
    private readonly StateRef<PeerReceipt> _handover = StateRef.Define("handover", PeerReceipt.None);

    private sealed record Releasing(string Tool);

    private void RegisterHandover(PluginBuilder b)
    {
        if (_member is null) return;
        b.GrantRead(_here, "encounters");
        b.GrantRead(_visit, "encounters");
        b.GrantRead(_handover, "encounters");
        b.GrantRead(_offerable, "social");
        b.GrantRead(_catalog, "social");
        b.Grant("exchange", "encounters", Access.Invoke);
        if (_workTools.Length > 0) b.RequireCommand<Releasing, bool>("commerce.release");
        b.Constraint(c =>
        {
            if (!Saleable(c.States.Get(_stocks)).SequenceEqual(c.States.Get(_offerable)))
                throw new InvalidOperationException("可转让清单与实际随身物不符。");
        });
    }

    // 收费的随身实物有明确的私人产权。公共借用品、已放下的物品及变质品不在内。
    private string[] Saleable(Stock[] stocks) => stocks.Where((s, i) =>
        s is { Found: true, Location: "bag", Left: > 0 } && Layout.Goods[i] is { Price: not null, Portable: true })
        .Select(s => s.Id).ToArray();

    private void ShowBag(PluginTransactionContext ctx, Stock[] stocks)
    {
        var items = Saleable(stocks);
        if (!items.SequenceEqual(ctx.States.Get(_offerable))) ctx.States.Set(_offerable, items);
    }

    // 记下确实在本人周围出现过的商品种类，包括已售罄的货架。离场后只记得名字，
    // 不能由这个清单得知别人的库存、另一地点的现价或哪里刚刚补了货。
    private void RememberArticles(PluginTransactionContext ctx, List<Avls.Life.Mind.Impression> visible)
    {
        var old = ctx.States.Get(_catalog);
        var seen = Layout.Goods.Where(g => g is { Price: not null, Portable: true } &&
            (old.Contains(g.Id) || visible.Any(v => v.Topic == Topic(g)))).Select(g => g.Id).ToArray();
        if (!seen.SequenceEqual(old)) ctx.States.Set(_catalog, seen);
    }

    private Stock? MoveUnit(Stock old, Goods goods, PeerReceipt entry, long age, int grams)
    {
        if (!goods.Portable || goods.Price is null || goods.LifeMinutes > 0 && age >= goods.LifeMinutes * Minute ||
            entry.Units == 0 || old.Lost > 0 || old.Location != "bag" && old.Left > 0 ||
            entry.Units < 0 && (old.Left <= 0 || !old.Found) ||
            entry.Units > 0 && (old.Left >= 100 || grams + goods.Grams > Layout.BagGrams)) return null;
        return old with
        {
            Location = "bag", Found = true,
            Left = old.Left + entry.Units, Added = checked(old.Added + entry.Units)
        };
    }

    [Transaction("exchange", Description = "同一现场按原协议进行私人实物交接"), Export]
    private bool Exchange(PluginTransactionContext ctx, [Description("本方交割凭证")] PeerReceipt receipt,
        [Description("通过双方预检后才写入")] bool commit)
    {
        int index = Array.FindIndex(Layout.Goods, g => g.Id == receipt.Asset);
        var stocks = ctx.States.Get(_stocks);
        var last = ctx.States.Get(_handover);
        if (_member is null || index < 0 || !receipt.Follows(_member, last, ctx.Now.Ticks) ||
            last != ctx.States.GetBefore(_handover) || ctx.States.Get(_here) != receipt.Site ||
            ctx.States.Get(_started) < 0 || _handling.Busy(ctx) ||
            ctx.States.Get(_transfer) != ctx.States.GetBefore(_transfer) ||
            stocks[index] != ctx.States.GetBefore(_stocks)[index]) return false;
        var next = MoveUnit(stocks[index], Layout.Goods[index], receipt, ctx.Now.Ticks - ctx.States.Get(_started),
            ctx.States.Get(_grams));
        if (next is null) return false;
        stocks[index] = next;
        // 用交割后的随身状态预检。还有同类工具时，岗位资格没有变化。
        if (receipt.Units < 0 && Layout.Goods[index].Tool is { } tool && _workTools.Contains(tool) &&
            !CarriedTools(stocks).Contains(tool) &&
            !ctx.Invoke(new("commerce.release"), new Releasing(tool)).Result.GetBoolean()) return false;
        if (!commit) return true;
        ctx.States.Set(_stocks, stocks);
        ctx.States.Set(_handover, receipt);
        // 触发负重、岗位所需工具与可见物品重新投影，保留原来的公共货架账。
        Describe(ctx);
        return true;
    }

    private PeerReceipt? HandoverChange(TransitionContext c, bool publicMove, Stock[] before, Stock[] after, string here)
    {
        if (_member is null) return null;
        var current = c.Current.Get(_handover);
        var previous = c.Before.Get(_handover);
        if (current == previous) return null;
        int i = Array.FindIndex(Layout.Goods, g => g.Id == current.Asset);
        // 同一边界其他批次可能刚变质，负重不因此减少。
        if (i < 0 || publicMove || !current.Follows(_member, previous, c.Now.Ticks) || current.Site != here ||
            after[i] != MoveUnit(before[i], Layout.Goods[i], current, c.Now.Ticks - c.Current.Get(_started),
                c.Before.Get(_grams)))
            throw new InvalidOperationException("物品转手缺乏现场依据或更改了原批次。");
        return current;
    }
}
