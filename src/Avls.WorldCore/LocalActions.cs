// ============================================================================
// 模块分层：Domain - 世界行动机会（Avls.WorldCore）
// 文件职责：把地点、可见物、物件用途和真实请求转成通用动作。未探索的柜子、同伴背包和异地货架不参与目录。
// ============================================================================

using Avls.LifeModel;

namespace Avls.WorldCore;

internal sealed class LocalActions(Atlas atlas, Inventory world, string actor)
{
    internal IEnumerable<Offer> List(TimeSpan now, bool settling = false)
    {
        var scene = world.Look(atlas, actor);
        string here = scene.Place;
        if (here == "road") yield break;
        foreach (var landmark in scene.Map.Where(m => m.Id != here))
            yield return new(new("move", landmark.Id), landmark.Id == "home" ? "回家" : $"去{landmark.Name}",
                Atlas.Minutes(here, landmark.Id), "travel");

        if (here is "home" or "hospital" || (here == "office" && atlas.OfficeWater))
            yield return new(new("use", "water"), "在饮水点喝水", 3, "hydrate");
        if (here == "home")
        {
            int left = world.Person(actor).Meals;
            if (left > 0)
                yield return new(new("use", "kitchen"), $"吃家中的一份餐食（现有 {left} 份）", 18, "food");
            else if (atlas.LunchPrice > 0)
                yield return new(new("order", "provisions"), "订四份家用餐食并等候送达", 35, "food",
                    checked(atlas.LunchPrice * 3));
        }
        // 关门前已接单的堂食仍可完成，结算依然要复核地点、服务和账户。
        if (here == "office" && atlas.LunchPrice > 0 && (settling || OfficeHours.ServesMeals(now)))
            yield return new(new("use", "canteen"), "去食堂吃饭", 20, "food", atlas.LunchPrice);
        if (here == "park") yield return new(new("walk"), "沿河散步", 30, "leisure", Mode: ActivityMode.Relaxed);

        foreach (var type in atlas.Types.Values)
        {
            if (here == "office")
                yield return new(new("search", type.Kind, "cabinet"), $"到公共柜找{type.Name}", 5, type.Purpose());
            if (here == "home")
                yield return new(new("search", type.Kind, "box"), $"到家中药箱找{type.Name}", 3, type.Purpose());
            if (here == "shop" && world.Items.Any(i => i.Kind == type.Kind && i.Container == "shelf"))
                yield return new(new("buy", type.Kind), $"买{type.Name}", 3, type.Purpose(), type.Price);
        }

        foreach (var item in scene.Items)
            foreach (var option in Handle(scene, item)) yield return option;
        foreach (var option in Social(scene, now)) yield return option;
    }

    private IEnumerable<Offer> Handle(Scene scene, SeenItem item)
    {
        var held = scene.Items.SingleOrDefault(i => i.Container == "hand");
        if (item.Container != "hand" && held is null)
            yield return new(new("take", item.Id), item.Container == "worn" ? $"脱下{item.Name}" :
                $"从{ContainerNames.Display(item.Container)}取出{item.Name}", 1, item.Purpose);
        if (held is not null && (item.Container == "bag" ||
            item.Container is "cabinet" or "box" && world.Room(actor, atlas)))
            yield return new(new("swap", item.Id, held.Id), $"收起{held.Name}，换拿{item.Name}", 1, item.Purpose);

        if (item.Container == "hand")
        {
            var type = atlas.Types[world.Items.Single(i => i.Id == item.Id).Kind];
            if (type.Use != Use.Warm || !scene.Items.Any(i => i.Container == "worn"))
                yield return new(new("use", item.Id), type.UseTitle(), type.Minutes, item.Purpose,
                    Mode: type.Use == Use.Leisure ? ActivityMode.Relaxed : ActivityMode.Atomic);
            if (world.Room(actor, atlas))
                yield return new(new("put", item.Id, "bag"), $"把{item.Name}放回背包", 1, "tidy");
        }

        if (item.Container is not ("hand" or "bag")) yield break;
        if (scene.Place == "home" && item.Owner == actor)
            yield return new(new("put", item.Id, "box"), $"把{item.Name}收进家中药箱", 1, "tidy");
        if (scene.Place == "office" && item.Owner == "public")
            yield return new(new("put", item.Id, "cabinet"), $"把{item.Name}还到公共柜", 1, "return");
        if (atlas.People.TryGetValue(item.Owner, out var owner) && world.Together(actor, item.Owner))
            yield return new(new("return", item.Id, item.Owner), $"把{item.Name}还给{owner.Name}", 1, "return");
    }

    // 询问不探测对方的库存。只有对方在自己的回合明确同意后，才能借到或借出。
    private IEnumerable<Offer> Social(Scene scene, TimeSpan now)
    {
        foreach (var peer in atlas.People.Values.Where(p => world.Together(actor, p.Id)))
        {
            if (!world.Requests.Any(r => r.Asker == actor))
                foreach (var type in atlas.Types.Values.Where(t => t.Durable()))
                    yield return new(new("ask", type.Kind, peer.Id), $"问{peer.Name}能否借用{type.Name}", 2, type.Purpose());

            // 借用在右端点失效，即使到期回调与交付同刻，也不能利用处理顺序延长借期。
            foreach (var req in world.Requests.Where(r => r.Peer == actor && r.Asker == peer.Id && now.Ticks < r.Expires))
            {
                var type = atlas.Types[req.Kind];
                yield return new(new("decline", req.Kind, peer.Id), $"婉拒{peer.Name}借用{type.Name}", 1, "reply");
                foreach (var item in scene.Items.Where(i => i.Owner == actor && i.Container is "bag" or "hand"))
                    if (world.Items.Single(i => i.Id == item.Id).Kind == req.Kind)
                        yield return new(new("lend", item.Id, peer.Id), $"把{type.Name}借给{peer.Name}", 1, "reply");
            }
        }
    }

}
