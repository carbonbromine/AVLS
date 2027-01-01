// ============================================================================
// 模块分层：Domain / Transit（Avls.Life.Transit）
// 文件职责：从当前地点导出有向线路，把受理、在途与到达分开并由世界确认位置。
// ============================================================================

using System.ComponentModel;
using System.Text.Json.Serialization;
using Avls.Life.Payments;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind;
using Avls.Life.Participation;

namespace Avls.Life.Transit;

/// <summary>一条可选票价的直达线路，反向出行须单独配置。</summary>
/// <param name="Origin">出发地。</param>
/// <param name="Destination">到达地。</param>
/// <param name="Phrase">包含具体目的地的自然说法。</param>
/// <param name="Minutes">一至一千四百四十分钟的行程。</param>
/// <param name="Fare">实际登车才支付的固定票价，留空为免费。</param>
/// <param name="Service">每日发车与提前登车时间，未设置时沿用随到随走。</param>
public sealed record Link(string Origin, string Destination, string Phrase, int Minutes,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Price? Fare = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Departures? Service = null);

/// <summary>按有向边验证本地出行，受理后交由独立的被动会话计时。</summary>
/// <remarks>线路只用于本地展示和耗时核验，实际位置由世界独占。</remarks>
[Plugin("transit")]
public sealed partial class TransitPlugin : IAvlsPlugin
{
    private readonly Link[] _links;
    private readonly PaymentPort _payment;

    /// <summary>当前有向线路提供的收费项目，供宿主登记。</summary>
    /// <value>不包含免费路线。</value>
    public Price[] Prices => _payment.Prices;

    // 付费线路绑定具体票种，不能只凭相同目的地互换。免费线路维持原目标编号。
    private static string Target(Link l) => l.Fare is null ? l.Destination : "fare_" + l.Fare.Code;
    private static string Phrase(Link l) => l.Fare?.Describe(l.Phrase) ?? l.Phrase;
    private static string Timetable(IEnumerable<Link> links) => string.Join("；", links.Select(l =>
        FormattableString.Invariant($"{Phrase(l)}约需{l.Minutes}分钟"))) + "。";

    private readonly ParticipationClock _journey = new("transit", passive: true);
    private readonly StateRef<long> _revision = StateRef.Define("revision", 0L);

    /// <summary>冻结各起点可选路线。</summary>
    /// <param name="links">每个起点最多四条互异的直达线路。</param>
    /// <param name="logRides">启用行程核查。具有固定车次的线路总会启用。</param>
    /// <exception cref="ArgumentException">重复、自环、时间非法或显示文字不合法。</exception>
    public TransitPlugin(Link[] links, bool logRides = false)
    {
        ArgumentNullException.ThrowIfNull(links);
        if (links.Any(l => l is null || string.IsNullOrWhiteSpace(l.Phrase)))
            throw new ArgumentException("线路缺失。", nameof(links));
        _payment = new(links.Select(l => l.Fare).OfType<Price>());
        if (links.DistinctBy(l => (l.Origin, Target(l))).Count() != links.Length ||
            // 候车与其他线路的乘车也不能同名，即使目的地或票种不同。
            links.GroupBy(l => l.Origin).Any(g => g.SelectMany(l => l.Service is null
                ? new[] { Phrase(l) } : [Phrase(l), Waiting(l)]).GroupBy(x => x).Any(group => group.Count() > 1)) ||
            links.GroupBy(l => l.Origin).Any(group => Timetable(group).Length > 160) ||
            links.GroupBy(l => l.Origin).Any(group => group.Count() > 4) ||
            links.Any(l => l.Destination == l.Origin || l.Minutes is < 1 or > 1440 ||
                l.Phrase.Length is < 1 or > 28 || l.Phrase != l.Phrase.Trim() ||
                l.Phrase.Any(char.IsControl) || l.Phrase.IndexOfAny(['「', '」', '。', '，', '；']) >= 0))
            throw new ArgumentException("线路清单不合法。", nameof(links));
        _links = links.Select(Freeze).ToArray();
        _record = HasSchedule || logRides;
        if (_links.GroupBy(l => l.Origin).Any(g => g.Sum(UpperLength) > 160))
            throw new ArgumentException("当地时刻表超过一条感知上限。", nameof(links));
    }

    /// <summary>仅展示从当前位置可出发的做法。</summary>
    /// <value>不包含远端路线或库存。</value>
    public static SensePort Port => new("transit", "routes", 60, ["ride"], UntilReplaced: true, AllowsDuration: true);

    /// <summary>行程开始要求清醒，出发后不持续占手或注意。</summary>
    /// <value>按原目标受理的被动活动。</value>
    public ActionBinding RideAction => _journey.Bind("ride", "transit.ride", new("board", 10, 10, Awake: true));

    /// <summary>绑定位置只读权与世界提供的两段移动协议。</summary>
    /// <param name="b">交通声明表。</param>
    public void Configure(PluginBuilder b)
    {
        _journey.Register(b);
        RegisterSchedule(b);
        _payment.Register(b);
        if (_payment.Prices.Length > 0)
            b.ValidateTransition(c =>
            {
                if (_payment.Change(c) is not { } paid) return;
                string origin = c.Before.Get<string>("world.here");
                if (c.Current.Get<string>("world.here") != "enroute" ||
                    !_links.Any(l => l.Origin == origin && l.Fare?.Code == paid.Code))
                    throw new InvalidOperationException("没有实际出发，不能收取票款。");
            });
        b.RequireMind();
        b.RequireState<string>("world.here");
        b.RequireState<string[]>("world.places");
        b.RequireCommand("world.depart");
        b.RequireCommand("world.arrive");
        b.Grant("orient", "director", Access.Execute);
        b.Grant("ride", "lc.activity", Access.Invoke);
        b.Constraint(c =>
        {
            var places = c.States.Get<string[]>("world.places");
            if (_links.Any(l => !places.Contains(l.Origin) || !places.Contains(l.Destination)))
                throw new InvalidOperationException("路线引用了不存在的地点。");
        });
    }

    [Transaction("orient", Modes = Access.Execute, Description = "首次辨认当地路线"), Export]
    private void Orient(PluginTransactionContext ctx)
    {
        if (ctx.States.Get(_revision) == 0) Publish(ctx);
    }

    [Transaction("ride", Description = "按当前位置登车出发"), Export]
    private EffectResult Ride(PluginTransactionContext ctx, [Description("冻结的目的地")] string target,
        [Description("出行原键")] long operationKey)
    {
        string origin = ctx.States.Get<string>("world.here");
        var trip = Local(origin, ctx.Now.Ticks).SingleOrDefault(t => t.Target == target);
        if (trip is null || ctx.Now.Ticks < trip.Opens || trip.Route.Fare is { } fare &&
            !_payment.Check(ctx, fare, operationKey)) return EffectResult.Declined;
        var link = trip.Route;
        // 1. 先确认可以计时，避免人已经离开但旅程无法收尾。
        var result = _journey.Begin(ctx, link.Destination, operationKey, TimeSpan.FromTicks(trip.Arrival - ctx.Now.Ticks));
        if (result.Status != "Started") return result;
        // 2. 真实出发立即收回原地的感知机会，途中不提前交付目的地信息。
        if (!ctx.Invoke(new("world.depart"), new { origin, target = link.Destination }).Result.GetBoolean())
            throw new InvalidOperationException("行程与当前地点不符。");
        if (_record) ctx.States.Set(_log, new(new(operationKey, link.Origin, link.Destination,
            Target(link), ctx.Now.Ticks, trip.Departure, trip.Arrival, null)));
        // 登车是车票的交付时刻。旅程即使跨过睡眠或离开边界也不再收费。
        if (link.Fare is { } price) _payment.Deliver(ctx, price, operationKey);
        Publish(ctx);
        return result;
    }

    [Transaction("finish", Modes = Access.Predict)]
    private void Finish(PluginTransactionContext ctx) => _journey.Finish(ctx, target =>
    {
        ctx.Invoke(new("world.arrive"), new { target });
        if (_record)
        {
            var last = ctx.States.Get(_log).Latest ?? throw new InvalidOperationException("没有本次登车记录。");
            ctx.States.Set(_log, new(last with { ArrivedAt = ctx.Now.Ticks }));
        }
        Publish(ctx);
        return true;
    });

    private void Publish(PluginTransactionContext ctx)
    {
        string here = ctx.States.Get<string>("world.here");
        var links = _links.Where(l => l.Origin == here).ToArray();
        long v = checked(ctx.States.Get(_revision) + 1);
        ctx.States.Set(_revision, v);
        if (HasSchedule)
        {
            PublishLocal(ctx, here, v);
            return;
        }
        ctx.Convey(links.Length == 0 ? new("routes", v, "", 0, 0, []) :
            new("routes", v, Timetable(links),
                30, Perception.UntilChanged, links.Select(l => new Possibility("ride", Target(l), Phrase(l),
                    Estimate: new(null, l.Minutes * TimeSpan.TicksPerMinute))).ToArray()));
    }
}
