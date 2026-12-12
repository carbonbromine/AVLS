// ============================================================================
// 模块分层：Domain - 世界交互结算（Avls.WorldCore）
// 文件职责：兑现已复核的移动、寻找、交易、存放和用途。外部意图只能选择动作，无法提供结算参数。
// ============================================================================

using Avls.Framework;
using Avls.LifeModel;

namespace Avls.WorldCore;

// 这个对象的生命周期只有一次结算。框架解码得到的 world 是当前根私有的副本。
internal sealed partial class Interaction(Atlas atlas, Inventory world, PluginTransactionContext ctx, string actor, long start)
{
    private long Record(string kind, string detail, params long[] causes) =>
        ctx.Invoke<long>("trace.add", new Evidence(actor, kind, detail, [start, .. causes]));

    private Outcome Result(string kind, string detail, Signal signal, params long[] causes) =>
        new(Record(kind, detail, causes), [signal]);

    // 物件沿自身的上一笔移动回溯。即使人物已经忘记或中间换了保管人，也能查明实物从何而来。
    private long Transfer(Item item, string container, string kind, string detail, long cause = 0, string? owner = null)
    {
        long proof = Record(kind, detail, item.LastMove, cause);
        world.Move(item, container, proof, owner);
        return proof;
    }

    internal Outcome Apply(Offer offer)
    {
        var act = offer.Act;
        var person = world.Person(actor);
        switch (act.Verb)
        {
            case "walk":
                return Result("walk", "完成河边步行", new("relaxed", 45, "沿河散步", Topic: "leisure"));
            case "search": return Search(act);
            case "buy": return Buy(atlas.Types[act.Target]);
            case "order": return Refill(offer, person);
            case "ask": return Ask(act);
            case "decline": return Reply(act, null);
            case "use" when act.Target is "water" or "kitchen" or "canteen": return Service(offer, person);
        }

        var item = world.Items.Single(i => i.Id == act.Target);
        var type = atlas.Types[item.Kind];
        return act.Verb switch
        {
            "take" => Take(item, type),
            "swap" => Swap(item, type, act.Where),
            "put" => Put(item, type, act.Where),
            "use" => UseItem(item, type),
            "lend" => Reply(act, item),
            "return" => Return(item, type),
            _ => throw new InvalidOperationException("未绑定结算机制的世界动作。")
        };
    }

    private Outcome Search(Act act)
    {
        var type = atlas.Types[act.Target];
        Discovery result;
        if (act.Where == "cabinet") result = world.Search(atlas, actor, type.Kind);
        else
        {
            var item = world.Items.FirstOrDefault(i => i.Kind == type.Kind && i.Container == $"box:{actor}");
            result = new(item is not null, item is null ? "箱内没有该类物资" : "在本人药箱里", item?.LastMove ?? 0);
        }
        string location = ContainerNames.Display(act.Where);
        string kind = result.Found ? "found" : "miss";
        return Result(kind, $"在{location}寻找{type.Name}，{result.Detail}，本次{(result.Found ? "找到" : "没找到")}",
            new(kind, 55, type.Name, Topic: type.Purpose(), Where: act.Where, Reference: type.Kind), result.Cause);
    }

    private Outcome Buy(ItemType type)
    {
        // 1. 先核对货架和容量。失败的尝试耗时但不能产生扣款、负库存或虚构的个人资产。
        var item = world.Items.First(i => i.Kind == type.Kind && i.Container == "shelf");
        if (!world.Room(actor, atlas)) return Result("full", "无空位，未扣费", new("full", 62, Topic: type.Purpose()));
        long receipt = Charge(item.Id, type.Price);
        if (receipt == 0) return Result("short", "余额不足，未交货", new("short", 62, Topic: type.Purpose()));

        // 2. 商店现有的同一件实物变更所有者并进入背包。后续验证出错时，扣款同根回滚。
        long proof = Transfer(item, $"bag:{actor}", "purchase",
            $"{item.Id} 从货架转入 {actor} 的背包，所有权同步转移", receipt, actor);
        return new(proof, [new("purchase", 60, type.Name, type.Price, type.Purpose(), "背包", item.Id)]);
    }

    private long Charge(string item, int cents) => ctx.Invoke<long>("bank.charge", new { actor, cents, item, start });

    private Outcome Refill(Offer offer, Presence person)
    {
        // 团餐是按需制作的服务。送达后只增加家中份数，不会隔空吃饱，也不消耗商店的独立实物。
        long receipt = Charge(offer.Act.Target, offer.Cents);
        if (receipt == 0) return Result("short", "余额不足，备餐没有送达", new("short", 62, Topic: "food"));
        world.Change(person with { Meals = checked(person.Meals + 4) });
        return Result("delivery", "团餐送达，家中新增四份储备",
            new("provisions", 56, Value: offer.Cents, Topic: "food", Where: "家"), receipt);
    }

    private Outcome Take(Item item, ItemType type)
    {
        string container = item.Container.Split(':')[0];
        long cause = Transfer(item, $"hand:{actor}", "take", $"{item.Id} 从 {item.Container} 移至手中，所有者 {item.Owner}");
        if (container == "worn") cause = Satisfy("remove", cause);
        string kind = container == "cabinet" && type.Durable() ? "shared" : "take";
        return new(cause, [new(kind, 43, type.Name, Topic: type.Purpose(),
            Where: ContainerNames.Display(container), Reference: item.Id)]);
    }

    private Outcome Put(Item item, ItemType type, string to)
    {
        string container = to == "cabinet" ? to : $"{to}:{actor}";
        string kind = to switch { "box" => "stored", "cabinet" => "returned", _ => "put" };
        long proof = Transfer(item, container, kind, $"{item.Id} 放入 {container}，所有者 {item.Owner}");
        return new(proof, [new(kind, 46, type.Name, Topic: type.Purpose(), Where: ContainerNames.Display(to), Reference: item.Id)]);
    }

    private Outcome Swap(Item item, ItemType type, string heldId)
    {
        // 同一背包内替换不多占格子。柜中物品则须有空位收起旧物，机会已在本次现场复核。
        var held = world.Items.Single(i => i.Id == heldId && i.Container == $"hand:{actor}");
        long cause = Record("swap", $"{held.Id} 收进背包并从 {item.Container} 换拿 {item.Id}", held.LastMove, item.LastMove);
        world.Move(held, $"bag:{actor}", cause);
        world.Move(item, $"hand:{actor}", cause);
        var previous = atlas.Types[held.Kind];
        string container = item.Container.Split(':')[0];
        return new(cause, [new("put", 42, previous.Name, Topic: previous.Purpose(), Where: "背包", Reference: held.Id),
            new(container == "cabinet" && type.Durable() ? "shared" : "take", 43, type.Name,
                Topic: type.Purpose(), Where: ContainerNames.Display(container), Reference: item.Id)]);
    }

    private long Satisfy(string purpose, long cause) =>
        ctx.Invoke<long>("body.satisfy", new { actor, purpose, cause });

    private Outcome Service(Offer offer, Presence person)
    {
        string key = offer.Act.Target;
        long receipt = 0;
        if (offer.Cents > 0)
        {
            receipt = Charge(key, offer.Cents);
            if (receipt == 0) return Result("short", "餐费不足，未供餐", new("short", 61, Topic: "food"));
        }
        if (key == "kitchen") world.Change(person with { Meals = person.Meals - 1 });
        long cause = Satisfy(offer.Purpose, Record("service", $"{person.Place} 提供 {key}", receipt));
        Signal signal = key == "water" ? new("drink", 38, Topic: "hydrate")
            : new("meal", 40, key == "kitchen" ? "家里的饭" : "食堂的饭", Topic: "food");
        return new(cause, [signal]);
    }

    private Outcome UseItem(Item item, ItemType type)
    {
        if (item.Container != $"hand:{actor}") throw new InvalidOperationException("使用前必须真实持有。");
        if (!item.Working) return Result("broken", $"{item.Id} 故障",
            new("broken", 68, type.Name, Topic: type.Purpose(), Reference: item.Id), item.LastMove);
        switch (type.Use)
        {
            case Use.Measure:
                // 受限的白名单读取，没有按模型输入查任意属性的反射路径。
                var reading = ctx.Query<Reading>("illness.read", new ActorRef(actor));
                return Result("reading", $"用 {item.Id} 实测，读数为 {reading.Tenths} 个十分之一度",
                    new("reading", 76, type.Name, reading.Tenths, type.Purpose(), Reference: item.Id), reading.Cause, item.LastMove);
            case Use.Warm:
                long wear = Transfer(item, $"worn:{actor}", "wear", $"穿上 {item.Id}");
                return new(Satisfy("warm", wear), [new("warm", 43, type.Name, Topic: "warm", Reference: item.Id)]);
            case Use.Leisure:
                return Result("leisure", $"用 {item.Id} 消遣",
                    new("relaxed", 45, $"使用{type.Name}", Topic: "leisure", Reference: item.Id), item.LastMove);
            case Use.Food:
            case Use.Hydrate:
                long consumed = Transfer(item, "spent", "consume", $"消耗 {item.Id}");
                long effect = Satisfy(type.Purpose(), consumed);
                return new(effect, [new(type.Use == Use.Food ? "meal" : "drink", 40, type.Name,
                    Topic: type.Purpose(), Reference: item.Id)]);
            default: throw new InvalidOperationException("物品用途未登记。");
        }
    }
}
