// ============================================================================
// 模块分层：Domain / World（Avls.Life.World）
// 文件职责：区分商家货架、属于本人的实物和就地使用的服务，交付一份时才请求付款。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Mind;
using Avls.Life.Participation;
using Avls.Life.Payments;

namespace Avls.Life.World;

public sealed partial class WorldPlugin
{
    // 只有身在原址、确实能看见的店面才会投影。离店后同一主题只剩个人已经带走的东西。
    private static Impression? AtCounter(LocalItem item, Impression? personal)
    {
        var g = item.Goods;
        var shelf = item.Stock.Shelf!;
        var price = g.Price!;
        if (item.Expired) return personal;
        var offers = new List<Possibility>(personal?.Options ?? []);
        string hours = g.Hours is { } h ? $"每天{h.Opens}点至{h.Closes}点开放。" : "";
        string label = FormattableString.Invariant($"{price.Seller}的{g.Name}每份{price.Fen / 100m:0.00}元。");
        string condition;
        if (!item.Open) condition = "现在没开门。";
        else if (shelf.Remaining == 0 && item.InUse) condition = "剩下的已有人在取。";
        else if (shelf.Remaining == 0) condition = g.RefillMinutes > 0 ? "暂时售罄，稍后会补货。" : "已售罄。";
        else
        {
            string action = g.Portable ? "buy" : "serve";
            string use = g.Water > 0 && g.Energy > 0 ? "解渴又充饥" :
                g.Water > 0 ? "解渴" : g.Energy > 0 ? "充饥" : g.Tool is { } tool ? $"可作{tool}" : "物件";
            string kind = g.Portable ? $"可带走，每份{g.Grams}克" : "现场用";
            condition = $"店内余{shelf.Remaining}份，{use}，{kind}。";
            if (item.Seconds(action) is { } seconds)
            {
                string phrase = g.Portable ? $"买一份{g.Name}" : g.Use;
                offers.Add(Option(action, g.Id, price.Describe(phrase), seconds));
            }
            else condition += !item.Held && item.Stock.Left > 0 ? "先取回放下的同批物件。" : "现在装不下。";
        }
        return new(Topic(g), 0, $"{label}{hours}{condition}{personal?.Text}",
            personal is not null ? 52 : offers.Count > 0 ? 48 : 30, Perception.UntilChanged, [.. offers]);
    }

    [Transaction("buy", Description = "按当前单价购买一份并亲自取走"), Export]
    private EffectResult Buy(PluginTransactionContext ctx, [Description("在场货架")] string target,
        [Description("原尝试")] long operationKey) => Begin(ctx, "buy", target, operationKey);

    [Transaction("serve", Description = "在当地实际使用一次收费服务"), Export]
    private EffectResult Serve(PluginTransactionContext ctx, [Description("在场设施")] string target,
        [Description("原尝试")] long operationKey) => Begin(ctx, "serve", target, operationKey);

    private bool Trade(PluginTransactionContext ctx, Goods g, Stock s, long key, out Stock after)
    {
        after = s;
        // 可达性、时段、剩余份数和重量已由同一个 RequiredSeconds 再验。此刻重新询付，不沿用开工结果。
        if (g.Price is not { } price || s.Shelf is not { Remaining: > 0 } shelf ||
            !_payment.Check(ctx, price, key)) return false;
        if (!g.Portable && !ctx.Invoke(new("body.intake"), new Intake(g.Water, g.Energy)).Result.GetBoolean())
            return false;
        // 至此全部可预期的拒绝都已结束。后续任何异常会让摄入、实物、扣款与回执一起回滚。
        _payment.Deliver(ctx, price, key);
        var sold = shelf with { Remaining = shelf.Remaining - 1, Sold = checked(shelf.Sold + 1) };
        after = g.Portable
            ? s with { Shelf = sold, Left = s.Left + 1, Location = "bag" }
            : s with { Shelf = sold, Used = checked(s.Used + 1) };
        return true;
    }

    private static bool CheckShelf(Goods g, Stock prior, Stock next, string here, PaidDelivery? delivery)
    {
        if (g.Price is null && next.Shelf is null) return false;
        if (g.Price is null || next.Shelf is not { } shelf || prior.Shelf is not { } old ||
            shelf.Remaining < 0 || shelf.Remaining > g.Count || shelf.Spoiled < old.Spoiled ||
            g.Count + next.Added != shelf.Remaining + shelf.Sold + shelf.Spoiled ||
            shelf.Sold < old.Sold || shelf.Sold - old.Sold > 1)
            throw new InvalidOperationException("店内库存、已售与失效份数不符。");
        if (shelf.Sold == old.Sold) return false;
        if (delivery?.Code != g.Price.Code || here != g.Site || !prior.Found ||
            (g.Portable ? next.Location != "bag" || next.Left != prior.Left + 1 || next.Used != prior.Used
                : next.Used != prior.Used + 1 || next.Left != 0))
            throw new InvalidOperationException("货架变化缺少原址交付或现场使用事实。");
        return true;
    }
}
