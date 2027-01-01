// ============================================================================
// 模块分层：Domain / World（Avls.Life.World）
// 文件职责：定义可替换地点与物品批次，限制每种物理规则适用的范围。
// ============================================================================

using System.Text.Json.Serialization;
using Avls.Life.Payments;

namespace Avls.Life.World;

/// <summary>有昼夜差异的地点。冷热只是模拟档位，不对应真实气象单位。</summary>
/// <param name="Id">稳定的地点编号。</param>
/// <param name="Name">可被当前角色辨认的名称。</param>
/// <param name="Day">白天的冷热档，负二至正二。</param>
/// <param name="Night">夜间的冷热档，负二至正二。</param>
/// <param name="Quiet">是否安静，影响休息质量。</param>
/// <param name="Description">只能在当地察觉的短描述。</param>
public sealed record Place(string Id, string Name, int Day = 0, int Night = 0, bool Quiet = true,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Description = null);

/// <summary>固定设施的每日开放时段，允许跨过午夜。开放整点包含，关闭整点不包含。</summary>
/// <param name="Opens">开始营业的整点。</param>
/// <param name="Closes">结束营业的整点。</param>
public sealed record ServiceHours(int Opens, int Closes)
{
    internal bool Open(TimeSpan now) => Opens < Closes ? now.Hours >= Opens && now.Hours < Closes :
        now.Hours >= Opens || now.Hours < Closes;
}

/// <summary>物品的一批同质份额。整批移动，按份摄入。没有摄入成分的物件也可以搬运。</summary>
/// <param name="Id">批次编号，不含位置，不随移动改变。</param>
/// <param name="Name">一批物品的可见名称。</param>
/// <param name="Site">初始地点。</param>
/// <param name="Count">起始份数，也是固定来源或店内货架的容量。</param>
/// <param name="Grams">每份携带重量，单位克。</param>
/// <param name="Water">每份水分的模拟量。</param>
/// <param name="Energy">每份能量的模拟量。</param>
/// <param name="Use">摄入一份时的自然说法，不可摄入则留空。</param>
/// <param name="Seconds">使用一份所需的实际参与秒数。</param>
/// <param name="Portable">允许带走整批余量。</param>
/// <param name="Hidden">当地实际查看之前不可见。</param>
/// <param name="LifeMinutes">自世界启用至整批失效的分钟数，零表示不失效。</param>
/// <param name="RefillMinutes">固定来源每隔多少分钟恢复一份，零表示不会再生。</param>
/// <param name="Hours">固定来源可使用的每日时段，留空表示没有时段限制。</param>
/// <param name="Price">留空维持原物件。可移动物件按份购买，不可移动设施按单次完成服务收费。</param>
/// <param name="PickupSeconds">外带交易的获配时间，默认三十秒，与食用耗时分开。</param>
/// <param name="Tool">可反复使用的工具类别。限可携带、无摄入成分且不设失效时刻的物件。</param>
public sealed record Goods(string Id, string Name, string Site, int Count, int Grams,
    int Water = 0, int Energy = 0, string Use = "", int Seconds = 120, bool Portable = true,
    bool Hidden = false, int LifeMinutes = 0, int RefillMinutes = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ServiceHours? Hours = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Price? Price = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PickupSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Tool = null);

/// <summary>单角色空间的静态定义。连接地点的方式由交通插件独立定义。</summary>
/// <param name="Start">起点。</param>
/// <param name="Places">一至三十二个地点。</param>
/// <param name="Goods">零至十二批物件，每批占一个独立的感知主题。</param>
/// <param name="BagGrams">角色随身容器的载重上限，零表示不能带走物品。</param>
/// <param name="SurveySeconds">查看一处地点需要实际投入的秒数。</param>
/// <param name="Dawn">白天开始的整点。</param>
/// <param name="Dusk">夜晚开始的整点。</param>
/// <param name="Background">角色生活在此地已知的简短背景，不包含隐藏物品或未来状态。</param>
public sealed record Habitat(string Start, Place[] Places, Goods[] Goods, int BagGrams = 2500,
    int SurveySeconds = 90, int Dawn = 6, int Dusk = 18,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Background = null)
{
    internal Habitat Freeze()
    {
        static bool Id(string? value) => value is { Length: > 0 and <= 32 } && value.All(char.IsAsciiLetterOrDigit);
        static bool Label(string? value, int limit) => !string.IsNullOrWhiteSpace(value) && value.Length <= limit &&
            value.Trim() == value && !value.Any(char.IsControl) &&
            value.IndexOfAny(['「', '」', '。', '，', '；', '、', '\u2028', '\u2029']) < 0;

        static bool Detail(string? value) => value is null || !string.IsNullOrWhiteSpace(value) &&
            value.Length <= 28 && !value.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029');
        if (!Detail(Background) || Places is not { Length: >= 1 and <= 32 } || Places.Any(p => p is null ||
            !Id(p.Id) || p.Id is "enroute" or "bag" || !Label(p.Name, 24) || !Detail(p.Description) ||
            p.Day is < -2 or > 2 || p.Night is < -2 or > 2) ||
            Places.DistinctBy(p => p.Id).Count() != Places.Length || Places.All(p => p.Id != Start) ||
            BagGrams is < 0 or > 50000 || SurveySeconds is < 1 or > 3600 ||
            Dawn is < 0 or > 22 || Dusk <= Dawn || Dusk > 23)
            throw new ArgumentException("地点、昼夜时刻、起点或携带上限无效。");

        if (Goods is null or { Length: > 12 } || Goods.Any(g => g is null ||
            !Id(g.Id) || !Label(g.Name, 20) || Places.All(p => p.Id != g.Site) ||
            g.Count is < 1 or > 100 || g.Grams is < 1 or > 50000 || g.Seconds is < 1 or > 3600 ||
            g.Water is < 0 or > 450 || g.Energy is < 0 or > 450 || g.Water + g.Energy > 450 ||
            (g.Water + g.Energy == 0 ? !g.Portable || g.Use != "" : !Label(g.Use, 40)) ||
            g.LifeMinutes is < 0 or > 525600 || g.RefillMinutes is < 0 or > 10080 ||
            g.PickupSeconds is not null && (g.Price is null || !g.Portable || g.PickupSeconds is < 1 or > 3600) ||
            g.Tool is { } tool && (tool.Length is < 1 or > 8 || !tool.All(char.IsLetterOrDigit) ||
                !g.Portable || g.Water + g.Energy != 0 || g.LifeMinutes != 0) ||
            g.Price is not null && !g.Portable && g.Use.Length > 28 ||
            g.RefillMinutes > 0 && (g.Portable && g.Price is null || g.LifeMinutes > 0) ||
            g.Hours is { } h && (g.Portable && g.Price is null || h.Opens is < 0 or > 23 || h.Closes is < 0 or > 23 || h.Opens == h.Closes)) ||
            Goods.DistinctBy(g => g.Id).Count() != Goods.Length ||
            Goods.Any(a => Goods.Any(b => a.Id != b.Id && (a.Portable || b.Portable || a.Site == b.Site) &&
                (a.Name == b.Name || a.Use != "" && a.Use == b.Use))))
            throw new ArgumentException("批次、单份成分、物品说明或自然变化规则无效。");
        return this with
        {
            Places = Places.OrderBy(p => p.Id, StringComparer.Ordinal).ToArray(),
            Goods = Goods.OrderBy(g => g.Id, StringComparer.Ordinal).ToArray()
        };
    }
}

/// <summary>只能在原址出货的库存。已售份数另由个人实物或现场服务的使用量印证。</summary>
/// <param name="Remaining">尚未售出的可用份数。</param>
/// <param name="Sold">已经完成交付的累计份数。</param>
/// <param name="Spoiled">售出前失效的份数，不计入角色负重。</param>
public sealed record Shelf(int Remaining, long Sold, int Spoiled);

/// <summary>可持有的同批物件只有一个位置。商户未交付的货物始终在独立的货架上。</summary>
/// <param name="Id">批次编号。</param>
/// <param name="Location">唯一所在地点，bag 表示随身携带。</param>
/// <param name="Left">可用份数。</param>
/// <param name="Used">已经摄入的份数。</param>
/// <param name="Lost">已经变质但尚在原处的份数。</param>
/// <param name="Added">独立环境为自然补充量，共享环境为公共交接及私人转手的净持有流入，含已使用或损耗的份额。</param>
/// <param name="Found">无需继续查找，仍须在场或随身才可见。</param>
/// <param name="Discarded">变质后实际被丢弃的份数，已离开当前物品系统。</param>
/// <param name="Shelf">收费时附带的商家库存，不赋予角色直接取用权。</param>
public sealed record Stock(string Id, string Location, int Left, long Used, int Lost, long Added, bool Found,
    int Discarded = 0, Shelf? Shelf = null);

/// <summary>仅供调度和回放核验的世界快照，不是角色的观察。</summary>
/// <param name="Started">首次启用的逻辑时刻。</param>
/// <param name="Daylight">当前是否白天。</param>
/// <param name="Climate">当前位置的冷热档。</param>
/// <param name="Quiet">当前位置是否安静。</param>
/// <param name="Grams">当前实际负重。</param>
/// <param name="Searched">亲自完成查看的地点。</param>
/// <param name="Stocks">包括未发现及远方物件的真实状态。</param>
public sealed record HabitatView(long Started, bool Daylight, int Climate, bool Quiet, int Grams,
    string[] Searched, Stock[] Stocks);
