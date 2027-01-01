// ============================================================================
// 模块分层：Domain / World（Avls.Life.World）
// 文件职责：维护在场、持有、昼夜、自然补给与失效。物品真值只在这个插件写入。
// ============================================================================

using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind;
using Avls.Life.Participation;
using Avls.Life.Payments;

namespace Avls.Life.World;

public sealed partial class WorldPlugin
{
    private const long Minute = TimeSpan.TicksPerMinute;
    private readonly Habitat? _habitat;
    private readonly PaymentPort _payment = new([]);

    /// <summary>只交给宿主用于登记单份价格，模型不能查询价目总表。</summary>
    /// <value>当前实际配置的收费项目副本。</value>
    public Price[] Prices => _payment.Prices;
    private readonly ParticipationClock _handling = new("world", interruptible: true);
    private readonly StateRef<long> _started = StateRef.Define("started", -1L);
    private readonly StateRef<long> _visit = StateRef.Define("visit", 0L);
    private readonly StateRef<string[]> _searched = StateRef.Define<string[]>("searched", []);
    private readonly StateRef<Stock[]> _stocks = StateRef.Define<Stock[]>("stocks", []);
    private readonly StateRef<int> _climate = StateRef.Define("climate", 0);
    private readonly StateRef<bool> _quiet = StateRef.Define("quiet", false);
    private readonly StateRef<int> _grams = StateRef.Define("grams", 0);
    private readonly StateRef<Impression[]> _visible = StateRef.Define<Impression[]>("visible", []);
    private readonly StateRef<string[]> _equipment = StateRef.Define<string[]>("equipment", []);
    private readonly string[] _workTools = [];
    private readonly string[] _workSites = [];
    // 只投影登记过的工作地点。其他地点和途中均为空，不授权账本查看地图、行程或完整位置。
    private readonly StateRef<string> _presence = StateRef.Define("presence", "");

    /// <summary>按地点和物品定义创建生活环境。启动前深拷贝数组并固定物品顺序。</summary>
    /// <param name="habitat">经过装配方配置的空间、物件和时间规则。</param>
    /// <param name="workTools">岗位所需的工具类别。仅发布这些类别中当前确实随身携带的部分。</param>
    /// <param name="workSites">需要在场证明的地点编号。只对这些地点投递进入和离开。</param>
    /// <param name="shared">公共存量交由同一内核中的公共空间持有，个人只保存已交接净额。</param>
    /// <param name="member">选装现场交接时由宿主固定的本方身份。</param>
    /// <param name="opening">从公共批次划归本人的期初份额。</param>
    /// <exception cref="ArgumentException">环境数据不合法。</exception>
    public WorldPlugin(Habitat habitat, string[]? workTools = null, string[]? workSites = null, bool shared = false,
        string? member = null, OpeningLot[]? opening = null)
    {
        ArgumentNullException.ThrowIfNull(habitat);
        if (member is not null && (!shared || string.IsNullOrWhiteSpace(member)))
            throw new ArgumentException("个人交接要求共享空间和有效身份。", nameof(member));
        _member = member;
        var frozen = _habitat = habitat.Freeze();
        _workSites = (workSites ?? []).Distinct().Order(StringComparer.Ordinal).ToArray();
        if (_workSites.Any(site => frozen.Places.All(place => place.Id != site)))
            throw new ArgumentException("到岗地点不存在。", nameof(workSites));
        _presence = StateRef.Define("presence", _workSites.Contains(frozen.Start) ? frozen.Start : "");
        _workTools = (workTools ?? []).Distinct().Order(StringComparer.Ordinal).ToArray();
        (_sites, _places, _here) = Locations(frozen.Places.Select(p => new Site(p.Id, p.Name, 0)).ToArray(), frozen.Start);
        _payment = new(frozen.Goods.Select(g => g.Price).OfType<Price>());
        if (shared) _counter = new("commons", _handling);
        var stocks = frozen.Goods.Select(g =>
            new Stock(g.Id, g.Site, !shared && g.Price is null ? g.Count : 0, 0, 0, 0, !g.Hidden,
                Shelf: shared || g.Price is null ? null : new(g.Count, 0, 0))).ToArray();
        var initial = OpeningLot.Freeze(frozen, opening);
        if (initial.Length > 0 && member is null)
            throw new ArgumentException("期初私人物资需要受信身份。", nameof(opening));
        _opening = StateRef.Define("opening", initial);
        foreach (var lot in initial)
        {
            int i = Array.FindIndex(stocks, s => s.Id == lot.Id);
            stocks[i] = stocks[i] with { Location = "bag", Left = lot.Units, Added = lot.Units, Found = true };
        }
        InitialGrams = Load(stocks);
        if (InitialGrams > frozen.BagGrams)
            throw new ArgumentException("期初物品超过本人背包容量。", nameof(opening));
        _stocks = StateRef.Define("stocks", stocks);
        _grams = StateRef.Define("grams", InitialGrams);
        _equipment = StateRef.Define("equipment", CarriedTools(stocks));
        _offerable = StateRef.Define("offerable", Saleable(stocks));
    }

    /// <summary>期初实物负重，供宿主在第一帧前初始化身体能力。</summary>
    public int InitialGrams { get; }

    /// <summary>初始定义分配主题名，角色只能收到当前确实可见的那些投影。</summary>
    /// <value>每次读取都构造独立声明。地点查看、使用、带走和放下是不同的能力。</value>
    public SensePort[] Ports => _habitat is null ? [Port] :
        [new("world", "surroundings", 70, ["survey"], UntilReplaced: true, AllowsDuration: true),
            .. _counter is null ? Array.Empty<SensePort>() : [new SensePort("world", "turnaway", 90, [], AllowsTone: true)],
            .. _habitat.Goods.Select(g => new SensePort("world", Topic(g), 70,
                Keys(g), UntilReplaced: true, AllowsDuration: true))];

    private static string[] Keys(Goods g)
    {
        if (g.Price is not null && !g.Portable) return ["serve"];
        List<string> keys = [];
        if (g.Price is not null) keys.Add("buy");
        if (g.Water + g.Energy > 0) keys.Add("consume");
        if (g.Portable) keys.AddRange(["carry", "store"]);
        if (g.Portable && g.LifeMinutes > 0) keys.Add("discard");
        return [.. keys];
    }

    /// <summary>当前环境实际提供的动作声明。携带、查看与进食都需要持续投入。</summary>
    /// <value>固定业务路由，位置和成分只在结算方解释。</value>
    public ActionBinding[] Actions => _habitat is null ? [DrinkAction] :
        [_handling.Bind("survey", "world.survey", new("look", 10, 10, Awake: true)),
         _handling.Bind("carry", "world.carry", new("lift", 15, 15, Hands.Either, Awake: true)),
         _handling.Bind("store", "world.store", new("put", 10, 10, Hands.Either, Awake: true)),
         _handling.Bind("discard", "world.discard", new("dispose", 10, 10, Hands.Either, Awake: true)),
         _handling.Bind("consume", "world.consume", new("use", 10, 10, Hands.Either, Awake: true, Swallow: true)),
         .. PaidActions()];

    private IEnumerable<ActionBinding> PaidActions()
    {
        if (_payment.Prices.Length == 0) yield break;
        yield return _handling.Bind("buy", "world.buy", new("take", 15, 15, Hands.Either, Awake: true));
        yield return _handling.Bind("serve", "world.serve", new("use", 10, 10, Hands.Either, Awake: true, Swallow: true));
    }

    private sealed record Intake(int Water, int Energy);

    private void RegisterHabitat(PluginBuilder b)
    {
        _handling.Register(b);
        RegisterPublicSpace(b);
        RegisterHandover(b);
        _payment.Register(b);
        if (_workSites.Length > 0)
        {
            b.GrantRead(_presence, "commerce");
            b.RequireCommand("commerce.presence");
        }
        if (_workTools.Length > 0)
        {
            b.GrantRead(_equipment, "commerce");
            b.RequireCommand("commerce.equipment");
        }
        if (_payment.Prices.Length != 0)
        {
            b.Grant("buy", "lc.activity", Access.Invoke);
            b.Grant("serve", "lc.activity", Access.Invoke);
        }
        b.RequireCommand<Intake, bool>("body.intake");
        // 生理侧只读三个物理量。远方地图、物品名称、存量与发现状态不在授权内。
        b.GrantRead(_climate, "body");
        b.GrantRead(_quiet, "body");
        b.GrantRead(_grams, "body");
        foreach (var action in new[] { "survey", "carry", "store", "consume", "discard" })
            b.Grant(action, "lc.activity", Access.Invoke);
        b.Grant("habitat", "director", Access.Query);
        b.Predict(NextChange);
        b.Constraint(ctx =>
        {
            long start = ctx.States.Get(_started);
            if (start < 0) return;
            if (Exposure(ctx.States.Get(_here), ctx.Now) != (ctx.States.Get(_climate), ctx.States.Get(_quiet)) ||
                ctx.States.Get(_stocks).Where((s, i) => (s.Left > 0 || s.Shelf?.Remaining > 0) && Layout.Goods[i].LifeMinutes > 0 &&
                    ctx.Now.Ticks - start >= Layout.Goods[i].LifeMinutes * Minute).Any())
                throw new InvalidOperationException("环境或物品有效期与当前时刻不一致。");
        });
        b.ValidateTransition(ValidateHabitat);
    }

    private Habitat Layout => _habitat ?? throw new InvalidOperationException("未装配生活环境。");
    private static string Topic(Goods goods) => "item_" + goods.Id;
    private bool Day(TimeSpan now) => now.Hours >= Layout.Dawn && now.Hours < Layout.Dusk;
    private static int Weight(Goods goods, Stock stock) => goods.Grams * (stock.Left + stock.Lost);
    private int Load(Stock[] stocks) => stocks.Select((s, i) =>
        s.Location == "bag" ? Weight(Layout.Goods[i], s) : 0).Sum();

    private (int Climate, bool Quiet) Exposure(string here, TimeSpan now)
    {
        var place = Layout.Places.SingleOrDefault(p => p.Id == here);
        // 在途视为有遮蔽但嘈杂。没有提前使用终点的环境条件。
        return place is null ? (0, false) : (Day(now) ? place.Day : place.Night, place.Quiet);
    }

    [Query("habitat", Description = "核查真实持有、存量和环境变化"), Export]
    private HabitatView HabitatAudit(PluginQueryContext ctx) =>
        new(ctx.States.Get(_started), Day(ctx.Now), ctx.States.Get(_climate), ctx.States.Get(_quiet),
            ctx.States.Get(_grams), ctx.States.Get(_searched), ctx.States.Get(_stocks));

    // 昼夜以世界时钟为准，库存寿命和补给以首次启用为原点。满额时不排空转的补给事件。
    private IEnumerable<Prediction> NextChange(PluginReadContext ctx, TimeSpan horizon)
    {
        long start = ctx.States.Get(_started);
        if (start < 0) yield break;
        long age = ctx.Now.Ticks - start;
        long ToHour(int hour)
        {
            long distance = hour * TimeSpan.TicksPerHour - ctx.Now.Ticks % TimeSpan.TicksPerDay;
            return distance > 0 ? distance : distance + TimeSpan.TicksPerDay;
        }
        long delta = ToHour(Day(ctx.Now) ? Layout.Dusk : Layout.Dawn);
        var stocks = ctx.States.Get(_stocks);
        for (int i = 0; i < stocks.Length; i++)
        {
            var g = Layout.Goods[i];
            if (g.Hours is { } hours && stocks[i].Found && g.Site == ctx.States.Get(_here))
                delta = Math.Min(delta, ToHour(hours.Open(ctx.Now) ? hours.Closes : hours.Opens));
            if ((stocks[i].Left > 0 || stocks[i].Shelf?.Remaining > 0) && g.LifeMinutes > 0 && g.LifeMinutes * Minute > age)
                delta = Math.Min(delta, g.LifeMinutes * Minute - age);
            if (_counter is null && (stocks[i].Shelf?.Remaining ?? stocks[i].Left) < g.Count && g.RefillMinutes > 0)
            {
                long period = g.RefillMinutes * Minute;
                delta = Math.Min(delta, period - age % period);
            }
        }
        if (delta <= horizon.Ticks - ctx.Now.Ticks) yield return new(ctx.Now + TimeSpan.FromTicks(delta), "change");
    }

    [Transaction("change", Modes = Access.Predict)]
    private void Change(PluginTransactionContext ctx)
    {
        long age = ctx.Now.Ticks - ctx.States.Get(_started);
        var stocks = ctx.States.Get(_stocks);
        var before = ctx.States.GetBefore(_stocks);
        for (int i = 0; i < stocks.Length; i++)
        {
            var g = Layout.Goods[i];
            var s = stocks[i];
            if (g.LifeMinutes > 0 && age >= g.LifeMinutes * Minute)
                stocks[i] = s with
                {
                    Lost = s.Lost + s.Left, Left = 0,
                    Shelf = s.Shelf is { } seller ? seller with
                        { Spoiled = seller.Spoiled + seller.Remaining, Remaining = 0 } : null
                };
            // 只给区间开始时确实缺货的来源补给。同刻消费不能凭命令顺序多领一份。
            if (_counter is null && g.RefillMinutes > 0 && (before[i].Shelf?.Remaining ?? before[i].Left) < g.Count &&
                age % (g.RefillMinutes * Minute) == 0)
                stocks[i] = s.Shelf is { } shelf
                    ? s with { Shelf = shelf with { Remaining = shelf.Remaining + 1 }, Added = checked(s.Added + 1) }
                    : s with { Left = s.Left + 1, Added = checked(s.Added + 1) };
        }
        ctx.States.Set(_stocks, stocks);
        Describe(ctx);
    }

    // 只输出种类。未发现的、未付款的、放在当地的物件都不构成随身装备。
    private string[] CarriedTools(Stock[] stock) => _workTools.Where(tool => stock.Where((s, i) =>
        s is { Location: "bag", Found: true, Left: > 0 } && Layout.Goods[i].Tool == tool).Any()).ToArray();

    private void ValidateHabitat(TransitionContext c)
    {
        var after = c.Current.Get(_stocks);
        var before = c.Before.Get(_stocks);
        var here = c.Current.Get(_here);
        var searched = c.Current.Get(_searched);
        int grams = Load(after);
        var delivery = _payment.Change(c);
        if (after.Length != Layout.Goods.Length || c.Current.Get(_grams) != grams || grams > Layout.BagGrams ||
            after.Sum(s => s.Used) - before.Sum(s => s.Used) > 1 ||
            searched.Distinct().Count() != searched.Length || c.Before.Get(_searched).Except(searched).Any())
            throw new InvalidOperationException("批次或负重投影不一致。");
        if (_counter is not null) ValidateCustody(c, before, after, here, delivery);
        else ValidateSingle(after, before, here, searched, delivery);
        if (_workSites.Length > 0 && c.Current.Get(_presence) !=
            (_workSites.Contains(c.Current.Get(_here)) ? c.Current.Get(_here) : ""))
            throw new InvalidOperationException("到岗证明与实际地点不符。");
        if (_workTools.Length > 0 && !CarriedTools(after).SequenceEqual(c.Current.Get(_equipment)))
            throw new InvalidOperationException("随身工具与持有实物不一致。");
    }

    private void ValidateSingle(Stock[] after, Stock[] before, string here, string[] searched, PaidDelivery? delivery)
    {
        int sales = 0;
        for (int i = 0; i < after.Length; i++)
        {
            var g = Layout.Goods[i];
            var s = after[i];
            var prior = before[i];
            bool sold = CheckShelf(g, prior, s, here, delivery);
            if (sold) sales++;
            // 原批已经在另一地点耗尽时，位置只是最后记录。新成交不搬运任何旧实物。
            bool empty = prior.Left == 0 && prior.Lost == 0;
            if (s.Id != g.Id || s.Left < 0 || s.Left > (g.Price is null ? g.Count : 100) || s.Used < prior.Used ||
                s.Lost < 0 || s.Discarded < prior.Discarded || s.Lost + s.Discarded < prior.Lost + prior.Discarded ||
                s.Added < prior.Added || (s.Shelf?.Sold ?? g.Count + s.Added) != s.Left + s.Used + s.Lost + s.Discarded ||
                !g.Portable && s.Location != g.Site || s.Location != "bag" && !Layout.Places.Any(p => p.Id == s.Location) ||
                !s.Found && (prior.Found || s.Location != g.Site || s.Used != 0) ||
                g.Hidden && s.Found && !searched.Contains(g.Site) ||
                s.Used > prior.Used && prior.Location != here && prior.Location != "bag" ||
                s.Location != prior.Location && !((prior.Location == here || sold && empty) && s.Location == "bag" ||
                    prior.Location == "bag" && s.Location == here))
                throw new InvalidOperationException("物品的可达性、单一归属、寿命或存量守恒约束未满足。");
        }
        if (sales != (delivery is null ? 0 : 1)) throw new InvalidOperationException("交付必须对应一份新成交。");
    }
}
