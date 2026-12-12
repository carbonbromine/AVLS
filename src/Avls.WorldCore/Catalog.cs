// ============================================================================
// 模块分层：Domain - 世界物品定义（Avls.WorldCore）
// 文件职责：限定可复用的物件用途、库存模板、入场物资与公共服务，不从名字推断权限。
// ============================================================================

using Avls.LifeModel;

namespace Avls.WorldCore;

/// <summary>模拟器已经实现的用途。新增同类物品只需提供配置。</summary>
public enum Use
{
    /// <summary>拿在手中才能测量本人的模拟体温。</summary>
    Measure,
    /// <summary>从手上穿到身上才提供保暖。</summary>
    Warm,
    /// <summary>使用时消耗一件并缓解饥饿。</summary>
    Food,
    /// <summary>使用时消耗一件并补充水分。</summary>
    Hydrate,
    /// <summary>持有并投入时间后获得消遣体验。</summary>
    Leisure
}

/// <summary>物品类型的可信配置。只有明确列入公共柜模板的类型才可延迟生成。</summary>
/// <param name="Kind">场景内唯一的种类标识。</param>
/// <param name="Name">人物认识的物品名称。</param>
/// <param name="Use">绑定的已实现用途。</param>
/// <param name="Minutes">实际使用时间。</param>
/// <param name="Price">商店报价，单位分。</param>
/// <param name="Stock">初始的实物库存数。</param>
/// <param name="CabinetChance">柜中存在一件的万分比，空值表示该柜不支持此类型。</param>
/// <param name="Working">实例初始是否完好，仅在使用时揭示故障。</param>
public sealed record ItemType(string Kind, string Name, Use Use, int Minutes, int Price = 0, int Stock = 0,
    int? CabinetChance = null, bool Working = true)
{
    internal string Purpose() => Use.ToString().ToLowerInvariant();
    internal bool Durable() => Use is Use.Measure or Use.Warm or Use.Leisure;
    internal string UseTitle() => Use switch
    {
        Use.Measure => $"用{Name}量体温",
        Use.Warm => $"穿上{Name}",
        Use.Hydrate => $"喝{Name}",
        Use.Food => $"吃{Name}",
        _ => $"用{Name}消遣一会儿"
    };
}

/// <summary>每个角色的独立物资和初始地点。</summary>
/// <param name="Id">人物主体名。</param>
/// <param name="Name">同伴看到的称呼。</param>
/// <param name="Place">初始地点。</param>
/// <param name="Packing">装入背包的物品种类，可重复。</param>
/// <param name="Size">背包格数，手中最多另拿一件。</param>
/// <param name="Meals">家中剩余餐食份数。</param>
public sealed record Resident(string Id, string Name, string Place, string[] Packing, int Size, int Meals);

/// <summary>角色共同生活的场所和物资配置。</summary>
/// <param name="Catalog">物品白名单与库存条件。</param>
/// <param name="OfficeWater">办公室饮水设施是否可用。</param>
/// <param name="Visibility">每次搜寻已有物资时的发现率，单位万分比。</param>
/// <param name="LunchPrice">团餐服务的单份价格，单位分。零表示关闭食堂和家庭备餐配送。</param>
public sealed record District(ItemType[] Catalog, bool OfficeWater = true, int Visibility = 9200, int LunchPrice = 1200);

// 地标描述的是公开常识。库存、背包和家庭药箱在各自的实体里，不进地图。
internal sealed class Atlas
{
    internal readonly Dictionary<string, ItemType> Types;
    internal readonly Dictionary<string, Resident> People;
    internal readonly Landmark[] Map;
    internal readonly bool OfficeWater;
    internal readonly int Visibility;
    internal readonly int LunchPrice;
    internal readonly int Seed;

    internal Atlas(District district, Resident[] people, int seed)
    {
        Seed = seed;
        Types = district.Catalog.ToDictionary(t => t.Kind);
        People = people.ToDictionary(p => p.Id, p => p with { Packing = p.Packing.ToArray() });
        OfficeWater = district.OfficeWater;
        Visibility = district.Visibility;
        LunchPrice = district.LunchPrice;
        List<Service> office = [new("work")];
        if (OfficeWater) office.Add(new("hydrate"));
        if (LunchPrice > 0) office.Add(new("food", LunchPrice));
        var priceList = Types.Values.Where(t => t.Price > 0).GroupBy(t => t.Purpose())
            .Select(g => new Service(g.Key, g.Min(t => t.Price))).ToArray();
        Map = [
            new("office", "办公室", office.ToArray()),
            new("shop", "街角商店", priceList),
            new("home", "家", [new("sleep"), new("hydrate"), new("food"), new("edit")]),
            new("park", "河边公园", [new("leisure"), new("nature")]),
            new("hospital", "医院大厅", [new("hydrate")])
        ];
    }

    internal static int Minutes(string from, string to) => (from, to) switch
    {
        ("office", "shop") or ("shop", "office") => 7,
        ("office", "park") or ("park", "office") => 5,
        ("home", _) or (_, "home") => 18,
        _ => 12
    };
}
