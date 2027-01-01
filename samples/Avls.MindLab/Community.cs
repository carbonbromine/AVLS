// ============================================================================
// 模块分层：Sample - MindLab（Avls.MindLab）
// 文件职责：按一份地图、库存和职位表安装独立居民插件组，初始条件不指定任何行为或结果。
// ============================================================================

using System.Text.Json.Serialization;
using Avls.Framework;
using Avls.Life.Body;
using Avls.Life.Commerce;
using Avls.Life.Mind;
using Avls.Life.Projects;
using Avls.Life.World;
using Avls.Life.Society;

namespace Avls.MindLab;

/// <summary>一名居民的初始条件。没有指定的物理参数继承环境默认值。</summary>
/// <param name="Id">装配用的组名，不写进角色文字。</param>
/// <param name="Persona">本人知道的初始人设。</param>
/// <param name="Start">可选的初始位置。</param>
/// <param name="OpeningFen">个人钱包初始金额。</param>
/// <param name="Body">个人的水分、能量和困意。</param>
/// <param name="BagGrams">个人携带上限。</param>
/// <param name="Perception">个人感知与需要，可省略。</param>
/// <param name="Projects">个人事务。不向别人发布。</param>
/// <param name="OpeningBag">选装社会环境时可以从已有批次分配期初物品。</param>
public sealed record ResidentSeed(string Id, string Persona, string? Start = null, long? OpeningFen = null,
    BodySeed? Body = null, int? BagGrams = null, MindProfile? Perception = null, ProjectSpec[]? Projects = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] OpeningLot[]? OpeningBag = null)
{
    /// <summary>固定组内的公共提供者。其余插件、模型和收件身份各自独立。</summary>
    /// <param name="social">选装共同现场时允许解析该提供者的名字。</param>
    /// <returns>当前装配使用的作用域描述。</returns>
    public PluginScope Scope(bool social = false) => social ? new(Id, "commons", "employer", "encounters") :
        new(Id, "commons", "employer");

    internal LivingEnvironment Personal(LivingEnvironment env) => env with
    {
        World = env.World with { Start = Start ?? env.World.Start, BagGrams = BagGrams ?? env.World.BagGrams },
        Body = Body ?? env.Body,
        Economy = env.Economy! with { OpeningFen = OpeningFen ?? env.Economy.OpeningFen }
    };
}

/// <summary>居民通过独立行为影响其他人的初始世界，无预设决策、到达顺序或赢家。</summary>
/// <param name="Environment">公共地图、物资、交通和资金。期初钱包仅作个人默认值。</param>
/// <param name="Jobs">共享工作表。</param>
/// <param name="People">二至八人。名单顺序不影响同刻竞争。</param>
/// <param name="JobOffset">雇主初始轮转位置。</param>
/// <param name="SupplyOffset">各批物资的初始轮转位置。</param>
/// <param name="Society">选装公开身份和共同委托。省略时保留旧版匿名世界。</param>
public sealed record Community(LivingEnvironment Environment, Job[] Jobs, ResidentSeed[] People,
    int JobOffset = 0, int SupplyOffset = 0,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SocietySettings? Society = null);

public static partial class LifeAssembly
{
    /// <summary>把所有角色、共同空间和雇主装入一个手动时钟应用。</summary>
    /// <param name="community">同一世界的配置。</param>
    /// <param name="semantic">启用独立解释者。关闭只供离线协议测试使用。</param>
    /// <param name="legacyBodySeparator">仅兼容第十六版语义输入。</param>
    /// <param name="reverse">反向安装全部插件以核验顺序独立性。</param>
    /// <returns>由受信调用者管理生命周期的应用。</returns>
    public static AvlsApplication BuildCommunity(Community community, bool semantic = true, bool reverse = false,
        bool legacyBodySeparator = false)
    {
        ArgumentNullException.ThrowIfNull(community);
        if (community is not { Environment.Economy: { } budget, People.Length: >= 2 and <= 8, Jobs.Length: > 0 } ||
            community.People.Any(x => x is null || string.IsNullOrWhiteSpace(x.Persona) || x.Id is not { Length: <= 24 } ||
                x.Id is "observer" or "commons" or "employer") ||
            community.People.DistinctBy(x => x.Id).Count() != community.People.Length)
            throw new ArgumentException("需要一份公共经济、职位表和互异的居民身份。", nameof(community));
        if (community.Society is null && community.People.Any(p => p.OpeningBag is not null))
            throw new ArgumentException("个人期初产权需要装配社会环境。", nameof(community));
        var env = community.Environment;
        env.Validate();
        var start = TimeSpan.FromHours(env.StartHour);
        var builder = AvlsApplication.CreateBuilder().UseManualClock().StartAt(start).AddPrincipal("observer");
        var names = community.People.Select(p => p.Id).ToArray();
        List<(PluginScope? Scope, IAvlsPlugin Plugin)> parts =
        [
            (null, new CommonsPlugin(names, env.World, start, community.SupplyOffset,
                community.People.ToDictionary(p => p.Id, p => p.OpeningBag ?? []))),
            (null, new EmployerPlugin(names, community.Jobs, budget.EmployerFen, community.JobOffset))
        ];
        SocietyRules? rules = null;
        if (community.Society is { } society)
        {
            rules = new(society, names, env.World.Places.Select(x => x.Id).ToArray(),
                env.World.Goods.Where(g => g is { Portable: true, Price: not null }).Select(g => new Article(g.Id, g.Name)).ToArray());
            // 所有可流通资金可能最终集中在一人名下。装配时就排除无法记账的世界。
            decimal total = budget.EmployerFen + community.People.Sum(p => (decimal)(p.OpeningFen ?? budget.OpeningFen)) +
                society.Orders.Sum(o => (decimal)o.RewardFen * o.Count);
            if (total > long.MaxValue)
                throw new ArgumentException("期初资产、雇主预算和委托总额超过账本容量。", nameof(community));
            parts.Add((null, new EncounterPlugin(rules)));
        }
        foreach (var person in community.People)
        {
            var group = person.Scope(rules is not null);
            builder.AddPrincipal(group, "director").AddPrincipal(group, "inbox")
                .AddModelPrincipal(group, "actor", "lc.mind.observe", "lc.dm.intend");
            var own = person.Personal(env);
            var social = rules is null ? null : new SocialPlugin(rules, person.Id);
            string identity = person.Persona;
            if (community.Society is { } setting)
                identity += $"我向别人介绍自己时叫{setting.Faces.Single(f => f.Member == person.Id).Name}。";
            var plugins = Components(0, 0, 0, community.Jobs, budget.EmployerFen, semantic,
                social is null ? MindPrompts.WithChoiceRepair : MindPrompts.Social,
                person.Perception, person.Projects, identity, own, false, true, legacyBodySeparator,
                social, social is null ? null : person.Id, person.OpeningBag);
            foreach (var plugin in plugins) parts.Add((group, plugin));
        }
        foreach (var (scope, plugin) in reverse ? parts.AsEnumerable().Reverse() : parts)
        {
            if (scope is null) builder.AddPlugin(plugin);
            else builder.AddPlugin(scope, plugin);
        }
        return builder.Build();
    }

    /// <summary>建立在场与个人感知。没有任何模型调用或角色行为。</summary>
    /// <param name="app">已启动的共享应用。</param>
    /// <returns>所有居民获得各自初始观察的任务。</returns>
    public static async Task OrientCommunityAsync(AvlsApplication app)
    {
        var initial = await app.Client("observer").ExecuteAsync(new("commons.orient"));
        if (initial.Status != CallStatus.Committed) throw new InvalidOperationException("公共空间初始化失败。");
        foreach (var group in app.ModelScopes)
            await OrientAsync(app.Client(group.Member("director")));
        var observer = app.Client("observer");
        if (observer.Discover(Access.Execute).Any(x => x.Name == "encounters.orient") &&
            (await observer.ExecuteAsync(new("encounters.orient"))).Status != CallStatus.Committed)
            throw new InvalidOperationException("建立初次相遇失败。");
    }
}
