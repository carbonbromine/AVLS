// ============================================================================
// 模块分层：Domain / World（Avls.Life.World）
// 文件职责：独占角色位置和当地物件存量，只把此地可见信息投影到 Mind。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind;

namespace Avls.Life.World;

/// <summary>一个可到达地点与可消耗的饮水资源。</summary>
/// <param name="Id">短地点标识，保留 enroute 表示在途。</param>
/// <param name="Name">角色可辨认的地点名。</param>
/// <param name="Water">尚可使用的非负份数。</param>
public sealed record Site(string Id, string Name, int Water);

/// <summary>调度侧的世界核查视图。</summary>
/// <param name="Here">唯一当前位置，途中为 enroute。</param>
/// <param name="Sites">各地的真实存量快照。</param>
public sealed record WorldView(string Here, Site[] Sites);

/// <summary>面向单角色的小型空间和库存提供者。</summary>
/// <remarks>交通只能发起已验证的出发和到达。唯一位置在本插件写入，身体只持有同根投影。</remarks>
[Plugin("world")]
public sealed partial class WorldPlugin : IAvlsPlugin
{
    private readonly StateRef<Site[]> _sites;
    private readonly StateRef<string[]> _places;
    private readonly StateRef<string> _here;
    private readonly StateRef<string> _destination = StateRef.Define("destination", "");
    private readonly StateRef<long> _revision = StateRef.Define("revision", 0L);
    private sealed record DrinkInput(string Target, long OperationKey);
    private sealed record Consumed(string Status);

    /// <summary>冻结地点和饮水初始值。</summary>
    /// <param name="sites">一至三十二个有独立编号的地点。</param>
    /// <param name="start">角色所在的有效地点。</param>
    /// <exception cref="ArgumentException">编号非法、库存为负、起点缺失或地点重复。</exception>
    public WorldPlugin(Site[] sites, string start)
    {
        if (sites.Length is < 1 or > 32 || sites.DistinctBy(s => s.Id).Count() != sites.Length ||
            sites.All(s => s.Id != start) || sites.Any(s => s.Water < 0 || s.Id == "enroute" ||
                s.Id.Length is < 1 or > 32 || !s.Id.All(char.IsAsciiLetterOrDigit) ||
                string.IsNullOrWhiteSpace(s.Name) || s.Name.Length > 24 || s.Name.Any(char.IsControl)))
            throw new ArgumentException("地点清单无效。", nameof(sites));
        (_sites, _places, _here) = Locations(sites, start);
    }

    private static (StateRef<Site[]>, StateRef<string[]>, StateRef<string>) Locations(Site[] sites, string start) =>
        (StateRef.Define<Site[]>("sites", [.. sites]),
         StateRef.Define("places", sites.Select(s => s.Id).ToArray()), StateRef.Define("here", start));

    /// <summary>兼容旧档的即时饮水机会。</summary>
    /// <value>不包括其他地点的隐藏库存。</value>
    public static SensePort Port => new("world", "surroundings", 70, ["drink"], UntilReplaced: true, AllowsDuration: true);

    /// <summary>饮水要求一只手、清醒和可吞咽。</summary>
    /// <value>使用固定目标并对业务拒绝重新选择。</value>
    public static ActionBinding DrinkAction => ActionBinding.For<DrinkInput, Consumed>(new("drink", "world.drink",
        [new("sip", 5, 5, Hands.Either, Awake: true, Swallow: true)],
        [new("Drank", Effect.Done), new("Gone", Effect.Choose)], TargetField: "target"));

    /// <summary>授予位置只读权、交通变更权和 Activity 的有限消耗权。</summary>
    /// <param name="b">世界声明表。</param>
    public void Configure(PluginBuilder b)
    {
        b.RequireMind();
        if (_habitat is null)
        {
            b.RequireCommand("body.hydrate");
            b.Grant("drink", "lc.activity", Access.Invoke);
        }
        else RegisterHabitat(b);
        b.RequireCommand("body.locate");
        b.GrantRead(_here, "body");
        b.GrantRead(_here, "transit");
        b.GrantRead(_places, "transit");
        b.Grant("look", "director", Access.Execute);
        b.Grant("inspect", "director", Access.Query);
        b.Grant("depart", "transit", Access.Invoke);
        b.Grant("arrive", "transit", Access.Invoke);
        b.ValidateTransition(c =>
        {
            var after = c.Current.Get(_sites);
            var before = c.Before.Get(_sites);
            if (after.Length != before.Length || after.Where((s, i) =>
                s.Id != before[i].Id || s.Water < 0 || s.Water > before[i].Water).Any() ||
                (c.Current.Get(_here) == "enroute") != (c.Current.Get(_destination) != ""))
                throw new InvalidOperationException("库存或在途约束未满足。");
        });
    }

    [Transaction("look", Modes = Access.Execute, Description = "首次察看当地环境"), Export]
    private void Look(PluginTransactionContext ctx)
    {
        if (ctx.States.Get(_revision) != 0) return;
        if (_habitat is not null) ctx.States.Set(_started, _counter is null ? ctx.Now.Ticks : ctx.States.Get<SharedLayout>("commons.layout").Epoch);
        Describe(ctx);
    }

    [Query("inspect", Description = "调度侧核对位置与存量"), Export]
    private WorldView Inspect(PluginQueryContext ctx) => new(ctx.States.Get(_here), ctx.States.Get(_sites));

    [Transaction("drink", Description = "消耗此地一份水"), Export]
    private Consumed Drink(PluginTransactionContext ctx, [Description("原投影中的地点")] string target,
        [Description("本次尝试键")] long operationKey)
    {
        var sites = ctx.States.Get(_sites);
        int i = Array.FindIndex(sites, s => s.Id == target);
        if (operationKey <= 0 || ctx.States.Get(_here) != target || i < 0 || sites[i].Water == 0) return new("Gone");
        // 先扣存量，再同步身体。任一投影或后继调用失败均撤销整根。
        sites[i] = sites[i] with { Water = sites[i].Water - 1 };
        ctx.States.Set(_sites, sites);
        ctx.Invoke(new("body.hydrate"));
        Describe(ctx);
        return new("Drank");
    }

    [Transaction("depart", Description = "确认真实出发并离开原地点"), Export]
    private bool Depart(PluginTransactionContext ctx, [Description("已核对的起点")] string origin,
        [Description("本次目的地")] string target)
    {
        if (origin == "enroute" || origin == target || ctx.States.Get(_here) != origin ||
            !ctx.States.Get(_sites).Any(s => s.Id == target)) return false;
        ctx.States.Set(_destination, target);
        Move(ctx, "enroute");
        return true;
    }

    [Transaction("arrive", Description = "核对本次目的地后实际到达"), Export]
    private void Arrive(PluginTransactionContext ctx, [Description("本次原目的地")] string target)
    {
        if (ctx.States.Get(_here) != "enroute" || ctx.States.Get(_destination) != target)
            throw new InvalidOperationException("在途目的地失配。");
        ctx.States.Set(_destination, "");
        Move(ctx, target);
    }

    private void Move(PluginTransactionContext ctx, string location)
    {
        ctx.States.Set(_here, location);
        if (_habitat is null) ctx.Invoke(new("body.locate"));
        else ctx.States.Set(_visit, checked(ctx.States.Get(_visit) + 1));
        Describe(ctx);
    }

    private void Describe(PluginTransactionContext ctx)
    {
        if (_habitat is not null)
        {
            Refresh(ctx, _habitat);
            return;
        }
        var here = ctx.States.Get(_here);
        var site = ctx.States.Get(_sites).SingleOrDefault(s => s.Id == here);
        long version = checked(ctx.States.Get(_revision) + 1);
        ctx.States.Set(_revision, version);
        string text = site is null ? "我还在路上。" :
            $"我在{site.Name}。" + (site.Water > 0 ? "手边有能喝的水。" : "这里没有现成的水。");
        ctx.Convey(new("surroundings", version, text, 50, Perception.UntilChanged,
            site is { Water: > 0 } ? [new("drink", here, "喝一口水", Estimate: new(null, 0))] : []));
    }
}
