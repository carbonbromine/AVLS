// ============================================================================
// 模块分层：Domain / World（Avls.Life.World）
// 文件职责：统一持有公共物资、散放物件和环境时间，按真实地点核实交接，仅向各人转交可见数量。
// ============================================================================

using Avls.Framework;
using Avls.Life.Participation;

namespace Avls.Life.World;

/// <summary>一批公共物资的真实存量。已占用但未交付的物品仍在原地。</summary>
/// <param name="Id">批次编号。</param>
/// <param name="Site">当前存放地，整批取走后是上次存放地。</param>
/// <param name="Left">尚未交付或变质的数量。</param>
/// <param name="Added">累计补货数量。</param>
/// <param name="Taken">累计已领数量，含期初分配与现场使用。</param>
/// <param name="Returned">放回公共空间的累计数量。</param>
/// <param name="Spoiled">尚未领取就失效的数量。</param>
/// <param name="Last">同批次上次争抢时最后获配的成员。</param>
public sealed record Supply(string Id, string Site, int Left, long Added, long Taken, long Returned, int Spoiled, string Last);

/// <summary>经受信方核对的一次公共实物交接。</summary>
/// <param name="Key">本人实际完成的操作键。</param>
/// <param name="Id">物品编号。</param>
/// <param name="Site">交接地点。</param>
/// <param name="Units">正数为领到或使用，负数为放回。</param>
/// <param name="At">交接时刻。</param>
public sealed record Transfer(long Key, string Id, string Site, int Units, long At);

/// <summary>共享场所的汇总凭据。空间所有者读到各人所在地点，不读取钱包、记忆或计划。</summary>
/// <param name="Member">装配身份。</param>
/// <param name="Here">实际位置，途中不计算为同处。</param>
/// <param name="Last">本人的最近一次交接。</param>
/// <param name="Claim">本人的当前或最后一次申请。</param>
public sealed record Occupant(string Member, string Here, Transfer Last, ResourceClaim Claim);

/// <summary>仅供受信核验的公共世界快照。</summary>
/// <param name="Supplies">每批次唯一公共库存。</param>
/// <param name="People">在场和交付凭据。</param>
public sealed record CommonsView(Supply[] Supplies, Occupant[] People);

internal sealed record PublicStock(string Id, string Site, int Available, int Held, bool OnDisplay);
internal sealed record SharedLayout(string Definition, long Epoch)
{
    internal static string Describe(Habitat map) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
        System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { map.Places, map.Goods, map.Dawn, map.Dusk })));
}

/// <summary>共用场所的库存、交接和补给。每位参与者的发现、携带和消化仍由本人相应的插件管理。</summary>
[Plugin("commons")]
public sealed partial class CommonsPlugin : IAvlsPlugin
{
    private const long Minute = TimeSpan.TicksPerMinute;
    private readonly ClaimDesk _desk;
    private readonly Habitat _map;
    private readonly Dictionary<string, OpeningLot[]> _opening = new(StringComparer.Ordinal);
    private readonly long _epoch;
    private readonly StateRef<SharedLayout> _layout;
    private readonly StateRef<Supply[]> _supply;
    private readonly StateRef<PublicStock[]> _board;
    private readonly StateRef<string[]> _locations = StateRef.Define<string[]>("locations", []);

    /// <summary>按地图冻结库存，所有人共用同一补给和过期原点。</summary>
    /// <param name="members">真实参与者组名。</param>
    /// <param name="map">同一场所定义。个人起点和背包容量可以不同。</param>
    /// <param name="start">模拟的起始时刻。</param>
    /// <param name="offset">同刻第一批竞争的起始顺位。</param>
    /// <param name="opening">个人期初份额。总和不能超过公共批次，所有权不随名单顺序改变。</param>
    public CommonsPlugin(string[] members, Habitat map, TimeSpan start, int offset = 0,
        IReadOnlyDictionary<string, OpeningLot[]>? opening = null)
    {
        ArgumentNullException.ThrowIfNull(map);
        if (start.Ticks < 0) throw new ArgumentOutOfRangeException(nameof(start));
        _desk = new("world", members, offset);
        _map = map.Freeze();
        _epoch = start.Ticks;
        _layout = StateRef.Define("layout", new SharedLayout(SharedLayout.Describe(_map), _epoch));
        if (opening is not null && opening.Keys.Except(members).Any())
            throw new ArgumentException("期初物品的所有者没有装入本世界。", nameof(opening));
        foreach (string name in members)
            _opening.Add(name + ".world", OpeningLot.Freeze(_map, opening?.GetValueOrDefault(name)));
        var supplies = _map.Goods.Select(g =>
        {
            int given = _opening.Values.SelectMany(x => x).Where(l => l.Id == g.Id).Sum(l => l.Units);
            if (given > g.Count) throw new ArgumentException("期初分配超过了批次总量。", nameof(opening));
            return new Supply(g.Id, g.Site, g.Count - given, 0, given, 0, 0, "");
        }).ToArray();
        _supply = StateRef.Define("supply", supplies);
        _board = StateRef.Define("board", Board(supplies, []));
    }

    /// <summary>只有装配过的个人空间可以看到公共库存投影，只有公共空间需要实物交接和在场事实。</summary>
    /// <param name="b">本域的声明作用域。</param>
    public void Configure(PluginBuilder b)
    {
        _desk.Register(b);
        foreach (var member in _desk.Providers)
        {
            b.GrantRead(_board, member);
            b.GrantRead(_layout, member);
            b.RequireState<string>(member + ".here");
            b.RequireState<OpeningLot[]>(member + ".opening");
            b.Constraint(c =>
            {
                if (!c.States.Get<OpeningLot[]>(member + ".opening").SequenceEqual(_opening[member]))
                    throw new InvalidOperationException("期初物资分配与个人产权不一致。");
            });
            b.RequireState<Transfer>(member + ".transfer");
            b.RequireCommand<CompanyNotice, VoidResult>(member + ".company");
        }
        b.Grant("audit", "observer", Access.Query);
        b.Grant("orient", "observer", Access.Execute);
        b.Predict(Next);
        b.Coordinate(Settle);
        b.ValidateTransition(Validate);
    }

    [Query("audit", Description = "核验共享空间与真实库存"), Export]
    private CommonsView Audit(PluginQueryContext ctx) => new(ctx.States.Get(_supply), People(ctx.States));

    private Occupant[] People(ReadStates states) => _desk.Read(states).Select(x => new Occupant(x.Member,
        states.Get<string>(x.Member + ".world.here"), states.Get<Transfer>(x.Member + ".world.transfer"), x.Claim)).ToArray();

    private sealed record CompanyNotice(int Nearby);
    private string[] Here(ReadStates s) => _desk.Providers.Select(p => s.Get<string>(p + ".here")).ToArray();

    [Transaction("orient", Modes = Access.Execute, Description = "按起点投递实际在场人数"), Export]
    private void Orient(PluginTransactionContext ctx) => Neighbours(ctx);

    private void Neighbours(PluginTransactionContext ctx)
    {
        var places = Here(ctx.States);
        var old = ctx.States.Get(_locations);
        if (places.SequenceEqual(old)) return;
        ctx.States.Set(_locations, places);
        int i = 0;
        foreach (var provider in _desk.Providers)
        {
            string site = places[i++];
            int nearby = site == "enroute" ? 0 : places.Count(p => p == site) - 1;
            ctx.Invoke(new(provider + ".company"), new CompanyNotice(nearby));
        }
    }

    // 货架和无人持有的物件只有一条寿命。部分取走的私人份额由同一原点、各自的保管人负责。
    private IEnumerable<Prediction> Next(PluginReadContext ctx, TimeSpan horizon)
    {
        if (ctx.Now >= horizon) yield break;
        long age = ctx.Now.Ticks - _epoch;
        long delta = Here(ctx.States).SequenceEqual(ctx.States.Get(_locations)) ? long.MaxValue : 1;
        var supplies = ctx.States.Get(_supply);
        for (int i = 0; i < supplies.Length; i++)
        {
            var g = _map.Goods[i];
            if (supplies[i].Left > 0 && g.LifeMinutes > 0 && g.LifeMinutes * Minute > age)
                delta = Math.Min(delta, g.LifeMinutes * Minute - age);
            if (supplies[i].Left < g.Count && g.RefillMinutes > 0)
            {
                long period = g.RefillMinutes * Minute;
                delta = Math.Min(delta, period - age % period);
            }
        }
        if (delta != long.MaxValue && delta <= horizon.Ticks - ctx.Now.Ticks)
            yield return new(ctx.Now + TimeSpan.FromTicks(delta), "environment");
    }

    // 两种触发都只请求一个真实边界。延后到协调帧共同核对，不依赖预测回调的注册顺序。
    [Transaction("environment", Modes = Access.Predict)]
    private void EnvironmentChange(PluginTransactionContext ctx) { }

    [Transaction("batch", Modes = Access.Predict)]
    private void Batch(PluginTransactionContext ctx) { }

    private static int Held(Applicant[] people, string id) => people
        .Where(p => p.Claim.Phase == "Held" && p.Claim.Resource == id).Sum(p => p.Claim.Units);

    private static PublicStock[] Board(Supply[] supply, Applicant[] people) => supply.Select(s =>
    {
        int held = Held(people, s.Id);
        return new PublicStock(s.Id, s.Site, s.Left - held, held, s.Returned > 0 && s.Left > 0);
    }).ToArray();

    private Supply Update(Goods g, Supply s, Occupant[] people, long now)
    {
        long age = now - _epoch;
        if (g.LifeMinutes > 0 && age >= g.LifeMinutes * Minute)
        {
            if (people.Any(p => p.Last.At == now && p.Last.Id == g.Id))
                throw new InvalidOperationException("失效物件不能交接。");
            return s with { Spoiled = s.Spoiled + s.Left, Left = 0 };
        }

        // 依据边界之前的短缺决定是否补一份。此刻交付不能额外触发补货。
        int refill = s.Left < g.Count && g.RefillMinutes > 0 && age % (g.RefillMinutes * Minute) == 0 ? 1 : 0;
        foreach (var person in people.Where(p => p.Last.Id == g.Id && p.Last.At == now))
        {
            var x = person.Last;
            if (x.Site != person.Here || x.Site == "enroute" || x.Units == 0)
                throw new InvalidOperationException("交接缺少对应地点和数量。");
            if (x.Units < 0)
            {
                if (g.Price is not null || !g.Portable || s.Left != 0)
                    throw new InvalidOperationException("只能放回自己握有的整批公共物件。");
                s = s with { Site = x.Site, Left = -x.Units, Returned = checked(s.Returned - x.Units) };
            }
            else
            {
                if (x.Site != s.Site || x.Units > s.Left || g.Hours?.Open(TimeSpan.FromTicks(now)) == false ||
                    person.Claim is not { Phase: "Taken" } r || r.Resource != g.Id || r.Units != x.Units ||
                    r.Changed != now || r.Key != x.Key)
                    throw new InvalidOperationException("公共物资的交付没有匹配的在场凭据。");
                s = s with { Left = s.Left - x.Units, Taken = checked(s.Taken + x.Units) };
            }
        }
        return s with { Left = s.Left + refill, Added = checked(s.Added + refill) };
    }

    private void Settle(PluginTransactionContext ctx, TimeSpan duration)
    {
        var places = People(ctx.States);
        var claims = places.Select(p => new Applicant(p.Member, p.Claim)).ToArray();
        var before = ctx.States.Get(_supply);
        var next = new Supply[before.Length];
        for (int i = 0; i < before.Length; i++)
        {
            var g = _map.Goods[i];
            var s = Update(g, before[i], places, ctx.Now.Ticks);
            var line = _desk.Line(claims.Where(a => a.Claim.Resource == g.Id), s.Last);
            int left = s.Left - Held(claims, g.Id);
            string? winner = null;
            int wins = 0;
            foreach (var a in line)
            {
                bool won = left >= a.Claim.Units && g.Hours?.Open(ctx.Now) != false &&
                    places.Single(p => p.Member == a.Member).Here == s.Site;
                _desk.Resolve(ctx, a, won);
                if (!won) continue;
                left -= a.Claim.Units;
                winner = a.Member;
                wins++;
            }
            next[i] = wins < line.Length && winner is not null ? s with { Last = winner } : s;
        }
        if (!before.SequenceEqual(next)) ctx.States.Set(_supply, next);
        var board = Board(next, _desk.Read(ctx.States));
        if (!ctx.States.Get(_board).SequenceEqual(board))
        {
            ctx.States.Set(_board, board);
            _desk.Notify(ctx);
        }
        Neighbours(ctx);
    }

    private void Validate(TransitionContext c)
    {
        var supplies = c.Current.Get(_supply);
        var prior = c.Before.Get(_supply);
        var people = People(c.Current);
        var board = c.Current.Get(_board);
        if (c.Now.Ticks < _epoch || supplies.Length != _map.Goods.Length ||
            c.Duration > TimeSpan.Zero && !board.SequenceEqual(Board(supplies, _desk.Read(c.Current))))
            throw new InvalidOperationException("场所时钟或库存公告不一致。");
        for (int i = 0; i < supplies.Length; i++)
        {
            var g = _map.Goods[i];
            var s = supplies[i];
            var old = prior[i];
            var moves = people.Where(a => a.Last.Id == g.Id && a.Last.At == c.Now.Ticks && c.Duration.Ticks > 0).ToArray();
            if (s.Id != g.Id || s.Left < 0 || s.Left > g.Count || board[i].Available < 0 ||
                board[i].Held > 0 && g.Hours?.Open(c.Now) == false ||
                s.Added < old.Added || s.Added - old.Added > 1 || s.Spoiled < old.Spoiled ||
                s.Taken - old.Taken != moves.Sum(a => Math.Max(0, a.Last.Units)) ||
                s.Returned - old.Returned != moves.Sum(a => Math.Max(0, -a.Last.Units)) ||
                checked(g.Count + s.Added + s.Returned) != checked(s.Left + s.Taken + s.Spoiled) ||
                s.Site != old.Site && s.Returned == old.Returned)
                throw new InvalidOperationException("公共来源、实物交接或持有数量不守恒。");
        }
    }
}
