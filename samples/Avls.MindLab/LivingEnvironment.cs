// ============================================================================
// 模块分层：Sample - MindLab（Avls.MindLab）
// 文件职责：把世界、身体和有向交通数据组合成可重建的起始条件，不携带角色脚本。
// ============================================================================

using System.Text.Json;
using System.Text.Json.Serialization;
using Avls.Life.Body;
using Avls.Life.Commerce;
using Avls.Life.Transit;
using Avls.Life.World;

namespace Avls.MindLab;

/// <summary>经济系统的初始资金条件，工资表由独立的职位扩展提供。</summary>
/// <param name="OpeningFen">钱包期初余额，单位分。</param>
/// <param name="EmployerFen">雇主可支付的总预算，单位分。</param>
/// <param name="WalletSeconds">主动查看收支需要的实际参与秒数。留空不装配手机钱包。</param>
public sealed record EconomySeed(long OpeningFen, long EmployerFen = 10000,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? WalletSeconds = null);

/// <summary>一份可序列化的初始装配。交通不替世界保管位置，身体也不需要知道地图。</summary>
/// <param name="World">地点、物件和可达性规则。</param>
/// <param name="Body">初始生理储备。</param>
/// <param name="Links">可选的有向通行方式。</param>
/// <param name="StartHour">启用时刻的小时。</param>
/// <param name="DeliverySeconds">模拟来信相对启用时刻的秒数。</param>
/// <param name="Economy">留空重现第十二版。配置后启用独立的商户与钱包。</param>
public sealed record LivingEnvironment(Habitat World, BodySeed Body, Link[] Links, int StartHour = 9,
    int DeliverySeconds = 37,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] EconomySeed? Economy = null)
{
    /// <summary>内置的第十四版初始环境与外部文件使用相同的数据结构，启动不依赖当前目录。</summary>
    /// <value>每次解析出一份新的环境，避免多个角色共用可变数组。</value>
    public static LivingEnvironment MarketTown => Embedded<LivingEnvironment>("market.json");

    /// <summary>具有按时发车和按需通行线路的生活区。</summary>
    /// <value>使用与外部环境相同的格式，数据中没有角色意向。</value>
    public static LivingEnvironment District => Embedded<LivingEnvironment>("district.json");

    /// <summary>独立装配的示范岗位。班表采用场地编号，公开名称仍由世界提供。</summary>
    /// <value>每次读取都重新解析数组。</value>
    public static Job[] DistrictJobs => Embedded<Job[]>("district-jobs.json");

    private static T Embedded<T>(string name) where T : class
    {
        using var stream = typeof(LivingEnvironment).Assembly.GetManifestResourceStream(name)
            ?? throw new InvalidOperationException("缺少内置环境或岗位表。");
        return JsonSerializer.Deserialize<T>(stream, new JsonSerializerOptions
        {
            RespectNullableAnnotations = true, RespectRequiredConstructorParameters = true,
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
        }) ?? throw new InvalidOperationException("内置环境或岗位表为空。");
    }

    /// <summary>可由外部文件完全替换的一组装配数据。</summary>
    /// <value>没有预设行动、规划、物品使用顺序或结局。</value>
    public static LivingEnvironment Default => new(
        new("home",
            [new("home", "住处", Description: "木窗朝着内院。"),
             new("studio", "共享工作室", 1, 0, false, "隔壁有机器运转的声音。"),
             new("park", "河岸凉亭", 2, -1, Description: "石凳旁能听到流水。")],
            [new("bottle", "随身水壶", "home", 2, 350, 280, Use: "喝一份壶里的水", Seconds: 45),
             new("bread", "杂粮面包", "home", 2, 180, Energy: 320, Use: "吃一份杂粮面包", Seconds: 240, Hidden: true, LifeMinutes: 360),
             new("soup", "热汤", "studio", 1, 450, 140, 260, "喝一碗热汤", 300, Portable: false, LifeMinutes: 100),
             new("meal", "自助餐台", "studio", 2, 380, 60, 360, "在餐台吃一份简餐", 600, Portable: false,
                 RefillMinutes: 180, Hours: new(7, 20)),
             new("fruit", "鲜梨", "park", 3, 220, 140, 120, "吃一个鲜梨", 180, Hidden: true, LifeMinutes: 180),
             new("tap", "过滤饮水机", "park", 2, 250, 250, Use: "在饮水机旁喝杯水", Seconds: 60,
                 Portable: false, RefillMinutes: 30)], BagGrams: 1200, Background: "我住在河畔的小镇。"),
        new(310, 375, 275),
        [new("home", "studio", "坐班车去共享工作室", 8), new("studio", "home", "坐班车回住处", 7),
         new("home", "park", "坐车去河岸凉亭", 12), new("park", "home", "从凉亭乘车回住处", 10),
         new("studio", "park", "从工作室乘车去河岸凉亭", 6), new("park", "studio", "从凉亭乘车去共享工作室", 6)]);

    internal void Validate()
    {
        if (World is null || Body is null || Links is null || World.Places is null || World.Goods is null || World.Goods.Any(g => g is null) || World.Places.Any(p => p is null) ||
            StartHour is < 0 or >= 24 || DeliverySeconds is < 0 or > 10800 ||
            Links.Any(l => l is null || string.IsNullOrWhiteSpace(l.Phrase) || l.Phrase.IndexOfAny(['\u2028', '\u2029']) >= 0 ||
                World.Places.All(p => p.Id != l.Origin) || World.Places.All(p => p.Id != l.Destination)))
            throw new ArgumentException("场地、身体、交通或起始时间无效。");
        if (Economy is null && (World.Goods.Any(g => g.Price is not null) || Links.Any(l => l.Fare is not null)) ||
            Economy is { } budget && (budget.OpeningFen < 0 || budget.EmployerFen < 0 ||
                budget.OpeningFen > long.MaxValue - budget.EmployerFen))
            throw new ArgumentException("收费项目缺少账户配置或初始资金无效。");
    }
}
