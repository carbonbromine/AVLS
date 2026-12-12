// ============================================================================
// 模块分层：Application - 显式装配（Avls.Town）
// 文件职责：集中登记插件、模型身份、只读审计与驱动预算。这里不推进时间，不指定人物行动。
// ============================================================================

using Avls.Activities;
using Avls.Framework;
using Avls.LifeCore;
using Avls.LifeEdges;
using Avls.WorldCore;

namespace Avls.Town;

/// <summary>可信宿主安装的一项新业务。每次启动、重放或分叉都会单独创建插件。</summary>
/// <remarks>仅接入活动目录与审计追加。地点和专注分别按需授权。存档不包含工厂或程序集名。</remarks>
/// <param name="Name">与生成器的 Plugin 名称一致，不能与主体或既有插件重名。</param>
/// <param name="Create">每次返回新实例的确定性工厂，只捕获不可变的配置。</param>
/// <param name="NeedsPlace">是否授予 world.place 只读访问。</param>
/// <param name="NeedsFocus">是否授予 life.focus 只读访问。</param>
/// <param name="Revision">正版本号。改变规则或构造配置时由装配者递增。</param>
public sealed record ActivityModule(string Name, Func<IAvlsPlugin> Create, bool NeedsPlace = false,
    bool NeedsFocus = false, int Revision = 1);

/// <summary>街区的唯一装配入口。业务插件相互之间只通过框架契约协作。</summary>
public static class Composition
{
    // 用公开登记信息辨别规则包。只做比较，绝不根据存档反射创建类型或推断授权。
    internal static string? Signature(ActivityModule[] modules)
    {
        if (modules.Length == 0) return null;
        if (modules.Any(m => m is null || m.Create is null || m.Revision <= 0 || string.IsNullOrWhiteSpace(m.Name)) ||
            modules.Select(m => m.Name).Distinct(StringComparer.Ordinal).Count() != modules.Length)
            throw new ArgumentException("扩展活动必须有唯一名称、合法版本和工厂。", nameof(modules));
        return string.Join("|", modules.Select(m =>
            FormattableString.Invariant($"{m.Name}@{m.Revision}/{m.NeedsPlace}/{m.NeedsFocus}")));
    }

    /// <summary>创建未启动应用。一般调用者使用 <see cref="TownSession"/> 自动管理启动、收集与关闭。</summary>
    /// <param name="scenario">开局配置，组装前复制。</param>
    /// <param name="modules">可选的受信活动工厂，顺序即登记顺序。</param>
    /// <returns>一套拥有独立内核、时钟和权限的应用，调用方负责异步释放。</returns>
    /// <exception cref="ArgumentException">初态超出模拟或契约范围。</exception>
    public static AvlsApplication Build(Scenario scenario, params ActivityModule[] modules) => Configure(scenario, modules).Build();

    /// <summary>获得尚未冻结的完整装配，可追加自定义插件或验收约束，再调用一次 Build。</summary>
    /// <param name="scenario">初始条件，调用前后不会持有其可变数组。</param>
    /// <param name="modules">可选的活动扩展，权限由装配者授予。</param>
    /// <returns>独立的可信装配器。自定义代码须自己维护其重放规则和版本。</returns>
    /// <exception cref="ArgumentException">初态不合法。</exception>
    public static AvlsApplicationBuilder Configure(Scenario scenario, params ActivityModule[] modules)
    {
        _ = Signature(modules);
        var config = scenario.Freeze();
        var people = config.People;
        var start = TimeSpan.FromMinutes(config.StartMinute);
        var builder = AvlsApplication.CreateBuilder().StartAt(start).UseManualClock().WithBudgets(1, 32);
        foreach (var person in people) builder.AddModelPrincipal(person.Id, "life.observe", "life.intend");

        // 行动提供者和授予的位置权限集中登记。增加业务无需让 Life 或世界插件按业务名称分支。
        ActivitySource[] sources = [new("body"), new("world", StartVerb: "move"),
            new("work", NeedsFocus: true), new("notes", NeedsFocus: true),
            .. modules.Select(m => new ActivitySource(m.Name, m.NeedsFocus))];
        string[] readers = ["body", "work", "notes", .. modules.Where(m => m.NeedsPlace).Select(m => m.Name)];
        foreach (var module in modules) builder.AddPlugin(module.Create());
        return builder.AddPrincipal("audit")
            .AddPlugin(new Chronicle(["life", "illness", "bank", .. sources.Select(s => s.Name)]))
            .AddPlugin(new LifePlugin(people.Select(p => p.Id), sources))
            .AddPlugin<PerceptionPlugin>()
            .AddPlugin(new PersonalityPlugin(people.ToDictionary(p => p.Id, p => p.Self), start))
            .AddPlugin(new MemoryPlugin(people.ToDictionary(p => p.Id, p => p.History), start))
            .AddPlugin(new BodyPlugin(people.Select(p => new BodyStart(p.Id, p.Water, p.Hunger, p.Drowsiness, p.Debt)), start))
            .AddPlugin(new IllnessPlugin(people.ToDictionary(p => p.Id, p => p.Growth), start))
            .AddPlugin(new EconomyPlugin(people.ToDictionary(p => p.Id, p => p.Cash), config.Payroll))
            .AddPlugin(new WorkPlugin(people.Select(p => new Assignment(p.Id, p.Skill, p.Difficulty, p.Rows, p.Wage)), config.Seed))
            .AddPlugin(new FieldNotesPlugin(people.ToDictionary(p => p.Id, p => p.Self.Card.Name), config.Seed))
            .AddPlugin(new WorldPlugin(config.District, people.Select(p => new Resident(p.Id, p.Self.Card.Name,
                p.Place, p.Packing, p.BagSize, p.Meals)).ToArray(), config.Seed, readers));
    }
}
