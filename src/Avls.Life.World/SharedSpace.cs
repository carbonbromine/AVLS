// ============================================================================
// 模块分层：Domain / World（Avls.Life.World）
// 文件职责：在真实场地看见可领取物资，分开公共交接和私人持有，交付与原付款、摄入在同一事务中完成。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind;
using Avls.Life.Participation;
using Avls.Life.Payments;

namespace Avls.Life.World;

public sealed partial class WorldPlugin
{
    private readonly ClaimPort? _counter;
    private readonly StateRef<OpeningLot[]> _opening = StateRef.Define<OpeningLot[]>("opening", []);
    private readonly StateRef<Transfer> _transfer = StateRef.Define("transfer", new Transfer(0, "", "", 0, -1));
    private readonly StateRef<int> _nearby = StateRef.Define("nearby", 0);
    private readonly StateRef<long> _miss = StateRef.Define("miss", 0L);

    private void RegisterPublicSpace(PluginBuilder b)
    {
        if (_counter is null) return;
        _counter.Register(b);
        b.GrantRead(_here, "commons");
        b.GrantRead(_opening, "commons");
        b.GrantRead(_transfer, "commons");
        b.Grant("company", "commons", Access.Invoke);
        b.RequireState<PublicStock[]>("commons.board");
        b.RequireState<SharedLayout>("commons.layout");
        string definition = SharedLayout.Describe(Layout);
        b.Constraint(c =>
        {
            var rules = c.States.Get<SharedLayout>("commons.layout");
            if (rules.Definition != definition || c.States.Get(_started) is >= 0 and var epoch && epoch != rules.Epoch)
                throw new InvalidOperationException("公共空间与个人的地图、批次或时钟定义不同。");
        });
    }

    [Transaction("company", Description = "更新同处人数，不显示他人身份和目的地"), Export]
    private void Company(PluginTransactionContext ctx, [Description("同处的其他人数")] int nearby)
    {
        if (nearby == ctx.States.Get(_nearby)) return;
        ctx.States.Set(_nearby, nearby);
        if (ctx.States.Get(_started) >= 0) Describe(ctx);
    }

    [Transaction("refresh", Description = "仅重新投影当事人确实可见的存量"), Export]
    private void PublicChange(PluginTransactionContext ctx)
    {
        if (ctx.States.Get(_started) >= 0) Describe(ctx);
    }

    [Transaction("allocation", Description = "只接受原公共申请的分配结果"), Export]
    private void Allocation(PluginTransactionContext ctx, [Description("原活动尝试键")] long key,
        [Description("是否排到")] bool won)
    {
        var request = _counter!.Decide(ctx, key, won);
        if (won) return;
        string name = Layout.Goods.Single(g => g.Id == request.Resource).Name;
        long version = checked(ctx.States.Get(_miss) + 1);
        ctx.States.Set(_miss, version);
        ctx.Convey(new("turnaway", version, $"这次没能拿到{name}，没排到可用的份额，也没有扣钱。",
            82, 2 * Minute, [], -16));
    }

    private LocalItem InReach(PluginTransactionContext ctx, Goods g, Stock own, string here, long age,
        int free, PublicStock[]? pool, ResourceClaim? claim)
    {
        if (pool is null) return new(g, own, here, ctx.Now, age, free);
        var stock = pool.Single(i => i.Id == g.Id);
        // 已被本人占用的份额只让本人继续原操作。别人的可用数已扣掉该部分。
        int mine = claim is { Phase: "Held" } && claim.Resource == g.Id ? claim.Units : 0;
        int available = stock.Available + mine;
        if (g.Price is not null)
        {
            var shelf = new Shelf(available, 0, 0);
            return new(g, own with { Shelf = shelf }, here, ctx.Now, age, free, false, stock.Held > mine);
        }
        if (own.Left + own.Lost > 0) return new(g, own, here, ctx.Now, age, free);
        // 个人没有手持份额时，现场看到的是公共对象。隐藏物件抵达新地点不自动泄露去向。
        bool visible = !g.Hidden || own.Found && (stock.OnDisplay || ctx.States.Get(_searched).Contains(stock.Site));
        var projection = own with { Location = stock.Site, Left = available, Found = visible };
        return new(g, projection, here, ctx.Now, age, free, true, stock.Held > mine);
    }

    // 隐藏是初始摆放方式。随身物件不会被旁人看见，明确放回公共空间后才暴露在新地点。
    // 只改变真正到场者的发现记录。此前曾搜索过该地点，也不会因不能再次搜索而永远错过它。
    private void NoticeReturns(PluginTransactionContext ctx, Stock[] stocks, PublicStock[] pool, string here)
    {
        bool changed = false;
        for (int i = 0; i < stocks.Length; i++)
        {
            if (stocks[i].Found || !pool[i].OnDisplay || pool[i].Site != here) continue;
            stocks[i] = stocks[i] with { Found = true };
            changed = true;
        }
        if (changed) ctx.States.Set(_stocks, stocks);
    }

    private PublicStock[]? Pool(ReadStates states) =>
        _counter is null ? null : states.Get<PublicStock[]>("commons.board");

    private void Request(PluginTransactionContext ctx, string action, string id, long key)
    {
        if (_counter is null || action is "survey" or "store" or "discard") return;
        var g = Layout.Goods.Single(x => x.Id == id);
        var stock = ctx.States.Get(_stocks).Single(s => s.Id == id);
        bool publicUse = g.Price is null && stock.Left == 0 && action is "carry" or "consume";
        if (!publicUse && action is not ("serve" or "buy")) return;
        int units = action == "carry" ? Pool(ctx.States)!.Single(x => x.Id == id).Available : 1;
        // 申请使用的是这一次开放窗口。关门或整批失效时终止，不把旧预约留到下一次开门。
        long remaining = g.LifeMinutes == 0 ? long.MaxValue :
            g.LifeMinutes * Minute - (ctx.Now.Ticks - ctx.States.Get(_started));
        if (g.Hours is { } hours)
        {
            long untilClose = hours.Closes * TimeSpan.TicksPerHour - ctx.Now.Ticks % TimeSpan.TicksPerDay;
            if (untilClose <= 0) untilClose += TimeSpan.TicksPerDay;
            remaining = Math.Min(remaining, untilClose);
        }
        _counter.Apply(ctx, key, id, action, units, remaining == long.MaxValue ? null : TimeSpan.FromTicks(remaining));
    }

    private void Cross(PluginTransactionContext ctx, long key, Goods g, int units)
    {
        if (units > 0) _counter!.Close(ctx, key, true);
        ctx.States.Set(_transfer, new(key, g.Id, ctx.States.Get(_here), units, ctx.Now.Ticks));
    }

    private bool SharedUse(PluginTransactionContext ctx, long key, string action, Goods g, Stock old, out Stock after)
    {
        after = old;
        var claim = _counter!.Read(ctx.States);
        if (claim.Phase != "Held" || claim.Key != key || claim.Resource != g.Id || claim.Purpose != action)
            return false;
        int units = claim.Units;
        if (action is "buy" or "serve")
        {
            // 只把这次拿到的份额借给原有交付过程。公共柜台不会被复制进个人实物。
            if (!Trade(ctx, g, old with { Shelf = new(1, 0, 0) }, key, out var sold)) return false;
            after = sold with { Shelf = null, Added = checked(old.Added + 1) };
        }
        else if (action == "consume")
        {
            if (!ctx.Invoke(new("body.intake"), new Intake(g.Water, g.Energy)).Result.GetBoolean()) return false;
            after = old with { Location = ctx.States.Get(_here), Used = checked(old.Used + 1), Added = checked(old.Added + 1) };
        }
        else if (action == "carry")
            after = old with { Location = "bag", Left = units, Added = checked(old.Added + units) };
        else throw new InvalidOperationException("公共交接类型无效。");
        Cross(ctx, key, g, units);
        return true;
    }

    // 私有保管的净领用数 = 手里余量 + 本人已用 + 在手中变质 + 已丢弃。公共转交只改净领用数。
    private void ValidateCustody(TransitionContext c, Stock[] before, Stock[] after, string here, PaidDelivery? delivery)
    {
        var record = c.Current.Get(_transfer);
        var prior = c.Before.Get(_transfer);
        bool crossed = record != prior;
        if (crossed && (record.Key <= prior.Key || record.At != c.Now.Ticks || record.Site != here ||
            record.Units == 0 || !Layout.Goods.Any(g => g.Id == record.Id)))
            throw new InvalidOperationException("交接不是原操作的现场事实。");
        var handover = HandoverChange(c, crossed, before, after, here);
        int sales = 0;
        for (int i = 0; i < after.Length; i++)
        {
            var g = Layout.Goods[i];
            var s = after[i];
            var old = before[i];
            // 私人转手不动公共货架，不伪造再次向商户付款。变化已经逐字段核对。
            if (handover?.Asset == g.Id) continue;
            int units = crossed && g.Id == record.Id ? record.Units : 0;
            bool sale = units > 0 && g.Price is not null;
            if (sale) sales++;
            if (s.Id != g.Id || s.Shelf is not null || s.Left is < 0 or > 100 ||
                s.Used < old.Used || s.Lost < 0 || s.Discarded < old.Discarded ||
                s.Lost + s.Discarded < old.Lost + old.Discarded || s.Added - old.Added != units ||
                s.Added != checked(s.Left + s.Used + s.Lost + s.Discarded) || old.Found && !s.Found ||
                units != 0 && !old.Found || s.Location != "bag" && !Layout.Places.Any(x => x.Id == s.Location) ||
                units > 0 && (s.Used == old.Used ? s.Location != "bag" || s.Left != old.Left + units :
                    s.Used != old.Used + 1 || units != 1) ||
                units < 0 && (old.Location != "bag" || s.Left != 0 || s.Location != here || -units != old.Left) ||
                units == 0 && s.Location != old.Location && !(old.Location == "bag" && s.Location == here ||
                    old.Location == here && s.Location == "bag") ||
                units == 0 && s.Used > old.Used && old.Location != "bag" && old.Location != here ||
                sale && (g.Site != here || units != 1 || delivery?.Code != g.Price!.Code || delivery.OperationKey != record.Key))
                throw new InvalidOperationException("个人持有量、实际摄入、交接位置或收款凭据不符。");
        }
        if (sales != (delivery is null ? 0 : 1)) throw new InvalidOperationException("实际成交缺失交付证据。");
    }
}
