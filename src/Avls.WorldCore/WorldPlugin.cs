// ============================================================================
// 模块分层：Domain / Plugin - 世界核心（Avls.WorldCore）
// 文件职责：拥有地点、容器、物品和借用请求。按可见现场发出机会，在耗时结束后重新验证并同步交付结果。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.LifeModel;

namespace Avls.WorldCore;

/// <summary>共享世界的唯一写入者。对人物只投影现场，隐藏库存不影响搜索和询问选项。</summary>
/// <remarks>不持有任何模型或外部存储，所有物资变动与付款、身体效果共享框架事务。</remarks>
[Plugin("world")]
public sealed partial class WorldPlugin : IAvlsPlugin
{
    private readonly Atlas _atlas;
    private readonly StateRef<Inventory> _inventory;
    private readonly string[] _readers;
    // 每种用途只保留最后一次成交的凭据。买家后来如何搬动物品，与货架何时变空无关。
    private sealed record Sale(string Purpose, long Proof);
    private readonly StateRef<List<Sale>> _sales = StateRef.Define("sales", new List<Sale>());

    /// <summary>构造一个独立的共享街区。</summary>
    /// <param name="district">可信物资与服务配置。</param>
    /// <param name="residents">已通过装配器校验的居民。</param>
    /// <param name="seed">库存和搜寻使用各自稳定的样本序列。</param>
    /// <param name="readers">装配期授权读取人物所在地的插件，仅能知道地点。</param>
    public WorldPlugin(District district, Resident[] residents, int seed, IEnumerable<string> readers)
    {
        _atlas = new(district, residents, seed);
        _inventory = StateRef.Define("inventory", Inventory.Open(_atlas));
        _readers = readers.Distinct(StringComparer.Ordinal).ToArray();
    }

    /// <summary>将位置、现场和完整审计分开授权，只有核心可以提交结算。</summary>
    /// <param name="builder">本插件的声明作用域。</param>
    public void Configure(PluginBuilder builder)
    {
        foreach (string reader in _readers) builder.Grant("place", reader, Access.Query);
        builder.Grant("look", "life", Access.Query);
        builder.Grant("companion", "notes", Access.Query);
        builder.Grant("offer", "life", Access.Query);
        builder.Grant("begin", "life", Access.Invoke);
        builder.Grant("finish", "life", Access.Invoke);
        builder.Grant("inspect", "audit", Access.Query);
        builder.RequireQuery<ActorRef, Reading>("illness.read");
        builder.RequireCommand<Evidence, long>("trace.add");
        builder.Require("body");
        builder.Require("life");
        builder.Require("bank");
        builder.Constraint(ctx => ctx.States.Get(_inventory).Validate(_atlas));
        builder.Predict((ctx, horizon) => ctx.States.Get(_inventory).Requests
            .Where(r => r.Expires <= horizon.Ticks)
            .Select(r => new Prediction(TimeSpan.FromTicks(r.Expires), "expire", new { r.Cause })));
    }

    [Transaction("expire", Modes = Access.Predict)]
    private void Expire(PluginTransactionContext ctx, long cause)
    {
        var world = ctx.States.Get(_inventory);
        var request = world.Requests.Single(r => r.Cause == cause);
        world.Requests.Remove(request);
        ctx.States.Set(_inventory, world);
        long id = ctx.Invoke<long>("trace.add", new Evidence(request.Asker, "expired", "借用请求到期，没有转移物品", [cause]));
        ctx.Invoke("life.stimulate", new { actor = request.Asker, signal = new Signal("timeout", 55,
            _atlas.Types[request.Kind].Name, Topic: _atlas.Types[request.Kind].Purpose()), cause = id });
    }

    [Query("place", Description = "读取行动者所在地点，不公开其他物品。"), Export]
    private string Place(PluginQueryContext ctx, [Description("行动者")] string actor) =>
        ctx.States.Get(_inventory).Person(actor).Place;

    [Query("companion", Description = "只报告公共地点当面可见的同伴。"), Export]
    private string Companion(PluginQueryContext ctx, [Description("观察者")] string actor)
    {
        var world = ctx.States.Get(_inventory);
        return _atlas.People.Keys.SingleOrDefault(peer => world.Together(actor, peer)) ?? "";
    }

    [Query("look", Description = "只展示此人的随身物、现场可见物与已知地标。"), Export]
    private Scene Look(PluginQueryContext ctx, [Description("观察者")] string actor) =>
        ctx.States.Get(_inventory).Look(_atlas, actor);

    [Query("inspect", Description = "核对真实库存与归属，禁止用于模型输入。"), Export]
    private Inventory Inspect(PluginQueryContext ctx) => ctx.States.Get(_inventory);

    [Query("offer", Description = "提供世界中可尝试的互动，不保证完成时资源仍可用。"), Export]
    private Offer[] Offer(PluginQueryContext ctx, [Description("行动者")] string actor) =>
        new LocalActions(_atlas, ctx.States.Get(_inventory), actor).List(ctx.Now).ToArray();

    [Transaction("begin", Description = "移动开始时离开原位置，抵达前不能当面接触任何一方。"), Export]
    private long Begin(PluginTransactionContext ctx, [Description("出发者")] string actor,
        [Description("已经核准的行程")] Act act, [Description("出发的依据")] long start)
    {
        var world = ctx.States.Get(_inventory);
        var person = world.Person(actor);
        if (act.Verb != "move" || person.Place == "road" || person.Place == act.Target ||
            !_atlas.Map.Any(m => m.Id == act.Target))
            throw new InvalidOperationException("目的地或当前位置与出发请求不匹配。");
        world.Change(person with { Place = "road", Destination = act.Target });
        ctx.States.Set(_inventory, world);
        return ctx.Invoke<long>("trace.add", new Evidence(actor, "depart", $"{person.Place} → {act.Target}，在途", [start]));
    }

    [Transaction("finish", Description = "重新查验可及性，结算一个世界动作。"), Export]
    private Outcome Finish(PluginTransactionContext ctx, [Description("当事人")] string actor,
        [Description("已投入时间的尝试")] Act act, [Description("活动开始的依据")] long start)
    {
        // 1. 开始时的目录不锁定物资。同刻争用由内核顺序结算，后来者只体验到拿不到物品。
        var world = ctx.States.Get(_inventory);
        if (act.Verb == "move")
        {
            var person = world.Person(actor);
            if (person.Place != "road" || person.Destination != act.Target)
                throw new InvalidOperationException("到达与已生效行程不符。");
            var target = _atlas.Map.Single(m => m.Id == act.Target);
            world.Change(person with { Place = target.Id, Destination = "" });
            ctx.States.Set(_inventory, world);
            long arrival = ctx.Invoke<long>("trace.add", new Evidence(actor, "arrive", $"抵达{target.Name}", [start]));
            return Arrival(ctx, world, target, actor, arrival);
        }
        var offer = new LocalActions(_atlas, world, actor).List(ctx.Now, settling: true).SingleOrDefault(x => x.Act == act);
        if (offer is null)
        {
            long id = ctx.Invoke<long>("trace.add", new Evidence(actor, "blocked", "完成时机会已消失，未交付也未扣费", [start]));
            return new(id, [new("unavailable", 61)]);
        }

        // 2. 只在公共柜的真实搜寻结束时揭晓。后续搜索共享这份结果，包括确定的空柜。
        if (act is { Verb: "search", Where: "cabinet" } && !world.Resolved)
        {
            world = world.Resolve(_atlas);
            long resolved = ctx.Invoke<long>("trace.add", new Evidence(actor, "resolve",
                $"公共柜首次确定，共 {world.Items.Count(i => i.Container == "cabinet")} 件", [start]));
            world = world with { CabinetCause = resolved };
            foreach (var item in world.Items.Where(i => i.Container == "cabinet").ToArray())
                world.Move(item, "cabinet", resolved);
        }
        var result = new Interaction(_atlas, world, ctx, actor, start).Apply(offer);
        if (act.Verb == "buy" && result.Signals.Any(s => s.Kind == "purchase"))
        {
            var sales = ctx.States.Get(_sales);
            sales.RemoveAll(s => s.Purpose == offer.Purpose);
            sales.Add(new(offer.Purpose, result.Cause));
            ctx.States.Set(_sales, sales);
        }
        ctx.States.Set(_inventory, world);
        return result;
    }

    private Outcome Arrival(PluginTransactionContext ctx, Inventory world, Landmark place, string actor, long proof)
    {
        List<Signal> seen = [new("arrive", 38, place.Name, Topic: place.Id)];
        if (place.Id != "shop") return new(proof, seen.ToArray());

        // 真正抵达才能看到空货架。同一用途有多种商品时，只要还有替代品，就不能推断整类售罄。
        foreach (var group in _atlas.Types.Values.Where(t => t.Price > 0).GroupBy(t => t.Purpose()))
        {
            if (world.Items.Any(i => i.Container == "shelf" && _atlas.Types[i.Kind].Purpose() == group.Key)) continue;
            long last = ctx.States.Get(_sales).SingleOrDefault(s => s.Purpose == group.Key)?.Proof ?? 0;
            var label = group.First().Name + (group.Count() > 1 ? "等同类商品" : "");
            proof = ctx.Invoke<long>("trace.add", new Evidence(actor, "shelf", $"到店时{label}无货", [proof, last]));
            seen.Add(new("soldout", 50, label, Topic: group.Key, Where: place.Id, Reference: group.Key));
        }
        return new(proof, seen.ToArray());
    }
}
