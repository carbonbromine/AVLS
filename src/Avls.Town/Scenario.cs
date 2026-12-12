// ============================================================================
// 模块分层：Application - 街区初态（Avls.Town）
// 文件职责：定义可保存的角色和物资配置，验证作用域、数量、数值范围并在启动前冻结。场景不包含演出时间表。
// ============================================================================

using Avls.LifeModel;
using Avls.WorldCore;

namespace Avls.Town;

/// <summary>单人入场配置。人物的前情、身体、任务及物资相互独立，只有身份在装配时关联。</summary>
/// <param name="Id">稳定的小写标识。</param>
/// <param name="Self">角色卡和初始心境。</param>
/// <param name="History">开局已有的个人记忆。</param>
/// <param name="Packing">背包中初始物品的类型。</param>
/// <param name="Place">开局地点。</param>
/// <param name="Cash">可用金额，单位分。</param>
/// <param name="BagSize">背包格数。</param>
/// <param name="Meals">家中储备餐食。</param>
/// <param name="Growth">每小时虚构负担增量，零表示健康对照。</param>
/// <param name="Water">初始水分可维持的基础分钟数。</param>
/// <param name="Hunger">距离饥饿的分钟数。</param>
/// <param name="Drowsiness">距离困倦的分钟数。</param>
/// <param name="Debt">睡眠损耗。</param>
/// <param name="Skill">工作技能分。</param>
/// <param name="Difficulty">任务难度分。</param>
/// <param name="Rows">每批核对行数。</param>
/// <param name="Wage">每批报酬，单位分。</param>
public sealed record Citizen(string Id, Personality Self, Backstory[] History, string[] Packing, string Place = "office",
    int Cash = 6000, int BagSize = 3, int Meals = 12, int Growth = 60, int Water = 52, int Hunger = 182,
    int Drowsiness = 765, int Debt = 7, int Skill = 74, int Difficulty = 60, int Rows = 56, int Wage = 9000);

/// <summary>一个小街区的全部初始条件。默认房屋按人独立，公共柜、商店和雇主由所有人共享。</summary>
/// <param name="Seed">分域抽样种子。</param>
/// <param name="People">一人或两人。装配时按稳定标识排序，确保同刻受理次序可复现。</param>
/// <param name="District">地标服务和商品模板。</param>
/// <param name="StartMinute">第一天从零点算起的分钟数。</param>
/// <param name="Payroll">雇主的初始总预算，单位分。</param>
public sealed record Scenario(int Seed, Citizen[] People, District District, int StartMinute = 540, int Payroll = 2_000_000)
{
    /// <summary>创建林然的普通工作日。只提供前情和初值，不安排异常或要求特定决定。</summary>
    /// <param name="seed">替换种子可改变录入差错、库存与搜寻。</param>
    /// <returns>可自由修改的独立场景。</returns>
    public static Scenario Office(int seed = 9)
    {
        var card = new Character("林然", "数据核对员，喜欢把东西收在固定地方。下班爱去河边。",
            "把手里的表核准，留点精力给晚上的生活。", "我再对一遍，心里就踏实了。", new(65, 77, 32, 70, 60));
        var lin = new Citizen("lin", new(card, 8, 52, 35),
            [new("sleep", "昨夜赶表格，过了凌晨一点才睡。")], ["coat"]);
        return new(seed, [lin], new([
            new("thermometer", "电子体温计", Use.Measure, 2, 2390, 2, 3500),
            new("coat", "针织外套", Use.Warm, 1),
            new("sandwich", "三明治", Use.Food, 10, 850, 6),
            new("bottle", "瓶装水", Use.Hydrate, 2, 250, 4),
            new("book", "短篇集", Use.Leisure, 25, 1600, 1, 7000)
        ]));
    }

    /// <summary>同一世界加入独立决策的同事。学习是否借出物品需要观察真实选择。</summary>
    /// <param name="seed">与单人对照使用相同的工作抽样序列。</param>
    /// <returns>共享世界的两人配置。</returns>
    public static Scenario Colleagues(int seed = 9)
    {
        var scene = Office(seed);
        var lin = scene.People[0];
        var zhou = new Character("周宁", "同组的分析员，常备日用品，喜欢与人协作。", "把自己这份数据做完，照应同伴。",
            "你先拿去，忙完放我桌上就行。", new(56, 71, 81, 88, 39));
        return scene with { People = [
            lin with { Self = lin.Self with { Card = lin.Self.Card with
                { Traits = lin.Self.Card.Traits with { Sociability = 82 } } } },
            new("zhou", new(zhou, 5, 65, 75), [], ["thermometer"], Growth: 0, Water: 95, Debt: 0)
        ] };
    }

    private static bool Key(string? s) => s is { Length: > 0 and <= 16 } && s[0] is >= 'a' and <= 'z'
        && s.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_');
    private static bool Text(string? s, int max) => !string.IsNullOrWhiteSpace(s) && s.Length <= max
        && !s.Any(char.IsControl) && System.Text.Encoding.UTF8.GetString(System.Text.Encoding.UTF8.GetBytes(s)) == s;

    // 冻结数组，防止外部修改场景让运行期契约和重放输入分离。上界由单个受控 JSON 载荷反推。
    internal Scenario Freeze()
    {
        if (People is not { Length: 1 or 2 } || District?.Catalog is not { Length: <= 8 }
            || StartMinute is < 0 or >= 1440 || Payroll is < 0 or > 100_000_000
            || District.Visibility is < 0 or > 10000 || District.LunchPrice is < 0 or > 1_000_000)
            throw new ArgumentException("人数、起点、物资数量或预算不在可支持的范围内。");

        HashSet<string> types = [];
        foreach (var t in District.Catalog)
            if (t is null || !Key(t.Kind) || !types.Add(t.Kind) || !Text(t.Name, 18) || !Enum.IsDefined(t.Use)
                || t.Minutes is < 1 or > 120 || t.Stock is < 0 or > 24 || t.Price is < 0 or > 1_000_000
                || (t.Stock > 0 && t.Price == 0) || t.CabinetChance is < 0 or > 10000)
                throw new ArgumentException("物品种类、用途、价格、时间或柜中概率不合法。");
        if (District.Catalog.Sum(t => t.Stock) > 32) throw new ArgumentException("初始货架超过三十二件。");

        HashSet<string> reserved = ["trace", "life", "persona", "memory", "perception", "body", "illness", "bank",
            "work", "world", "audit", "public", "employer", "shop", "office", "home", "park", "hospital", "notes", "road"];
        foreach (var p in People)
        {
            if (p is null || !Key(p.Id) || !reserved.Add(p.Id) || p.Self?.Card?.Traits is not { } t ||
                !Text(p.Self.Card.Name, 16) || !Text(p.Self.Card.Goal, 100) || !Text(p.Self.Card.Identity, 180)
                || !Text(p.Self.Card.Voice, 90) || p.History is not { Length: <= 4 }
                || p.History.Any(h => h is null || !Key(h.Topic) || !Text(h.Text, 96)) ||
                new[] { t.Diligence, t.Openness, t.Sensitivity, t.Sociability, t.Kindness, p.Self.Stress, p.Self.Trust,
                    p.Self.WaterHabit, p.Skill, p.Difficulty }.Any(v => v is < 0 or > 100))
                throw new ArgumentException("角色身份、倾向、记忆或技能不合法。");
            if (p.Place is not ("office" or "home" or "shop" or "park" or "hospital")
                || p.BagSize is < 0 or > 8 || p.Packing is null || p.Packing.Length > p.BagSize
                || p.Packing.Any(k => !types.Contains(k)) || p.Cash is < 0 or > 100_000_000
                || p.Growth is < 0 or > 600 || p.Meals is < 0 or > 1000 || p.Debt is < 0 or > 50
                || p.Rows is < 1 or > 1000 || p.Wage is < 1 or > 1_000_000
                || new[] { p.Water, p.Hunger, p.Drowsiness }.Any(v => v is < 1 or > 2880))
                throw new ArgumentException("居民的地点、物资、身体或工作初值不合法。");
        }
        return this with
        {
            People = People.OrderBy(p => p.Id, StringComparer.Ordinal).Select(p => p with
                { History = p.History.ToArray(), Packing = p.Packing.ToArray() }).ToArray(),
            District = District with { Catalog = District.Catalog.ToArray() }
        };
    }
}
