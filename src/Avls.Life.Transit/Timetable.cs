// ============================================================================
// 模块分层：Domain / Transit（Avls.Life.Transit）
// 文件职责：计算本地下一班的候车、登车和发车边界，将车次身份绑定到原机会，跟踪实际到达。
// ============================================================================

using System.Text.Json.Serialization;
using Avls.Framework;
using Avls.Life.Mind;

namespace Avls.Life.Transit;

/// <summary>一条线路每天重复的发车时刻。只能在发车前的开放区间内上车。</summary>
/// <param name="Minutes">自当天零点起的发车分钟数，一到二十四个，不能重复。</param>
/// <param name="BoardingMinutes">发车前提前开放的分钟数，含开门刻度，不含发车刻度。</param>
/// <param name="PostArrival">是否在班次公告上标出按发车时间和路程计算的到达时间。</param>
public sealed record Departures(int[] Minutes, int BoardingMinutes = 3,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool PostArrival = false);

/// <summary>站台可以读取的候车依据。没有票价、余额或全城时刻表。</summary>
/// <param name="Target">当次车的内部目标，只能由真实线路签发。</param>
/// <param name="OpensAt">绝对开放刻度。</param>
public sealed record BoardingSlot(string Target, long OpensAt);

/// <summary>一次已经交付的乘车服务，轨迹只保留最近一次。</summary>
/// <param name="OperationKey">本次登车使用的原尝试键。</param>
/// <param name="Origin">已经离开的起点。</param>
/// <param name="Destination">已冻结的终点。</param>
/// <param name="Route">当前起点内唯一的原线路，同一目的地的不同票种不能替换。</param>
/// <param name="BoardedAt">上车并离开站台的时刻，此时才可能收费。</param>
/// <param name="Departure">车辆实际运行的起始时刻，提前上车在车内等待。</param>
/// <param name="Due">预计抵达时刻，按发车时刻和行驶时间计算。</param>
/// <param name="ArrivedAt">真正抵达时才记录。</param>
public sealed record RideRecord(long OperationKey, string Origin, string Destination, string Route,
    long BoardedAt, long Departure, long Due, long? ArrivedAt);

/// <summary>只供受信宿主核对的交通快照。</summary>
/// <param name="Latest">最近一次乘车，单纯候车和拒付不产生行程。</param>
public sealed record TransitView(RideRecord? Latest);

public sealed partial class TransitPlugin
{
    private const long Minute = TimeSpan.TicksPerMinute, Day = TimeSpan.TicksPerDay;
    private readonly bool _record;
    private readonly StateRef<TransitView> _log = StateRef.Define<TransitView>("log", new((RideRecord?)null));
    private readonly StateRef<BoardingSlot[]> _platform = StateRef.Define<BoardingSlot[]>("platform", []);
    private sealed record Trip(Link Route, string Target, long Opens, long Departure, long Arrival);

    /// <summary>是否需要按时刻重投本地线路并在宿主安装站台。</summary>
    /// <value>只有至少一条线路有每日班表时启用。</value>
    public bool HasSchedule => _links.Any(l => l.Service is not null);

    /// <summary>线路当前允许的操作随班表装配而定。候车与乘车各自占用一次选择。</summary>
    /// <value>不提供跳过候车或自动扣费的能力。</value>
    public SensePort Routes => HasSchedule ? Port with { Keys = ["ride", "waitride"] } : Port;

    private static Link Freeze(Link link)
    {
        if (link.Service is not { } s) return link;
        if (s.Minutes is not { Length: > 0 and <= 24 } || s.Minutes.Any(n => n is < 0 or >= 1440) ||
            s.BoardingMinutes is < 1 or > 60 || s.BoardingMinutes + link.Minutes > 1440 ||
            link.Phrase.Length + 7 > 40 || link.Phrase.Any(c => c is '\u2028' or '\u2029'))
            throw new ArgumentException("发车表、登车时长或总行程无效。");
        var sorted = s.Minutes.Order().ToArray();
        // 跨午夜的相邻两班也必须校验。交接恰在同一刻时，旧车已不可登乘。
        if (sorted.Where((n, i) => n - (i == 0 ? sorted[^1] - 1440 : sorted[i - 1]) < s.BoardingMinutes).Any())
            throw new ArgumentException("同一线路的登车时间重叠。");
        return link with { Service = s with { Minutes = sorted } };
    }

    private static string TimeOfDay(long at)
    {
        long minute = (at % Day + Day) % Day / Minute;
        return FormattableString.Invariant($"{minute / 60:00}:{minute % 60:00}");
    }

    private static string Description(Link l, long opens, long dep)
    {
        string schedule = l.Service is null ? "" : $"，下一班{TimeOfDay(opens)}开放登车、{TimeOfDay(dep)}发车";
        if (l.Service is { PostArrival: true })
        {
            // 开放登乘可能在前一天，抵达日以该班的开放日为准。跨日时两个时刻都单独标明。
            string Posted(long at) => ((opens % Day + Day) % Day + (at - opens) >= Day ? "次日" : "") + TimeOfDay(at);
            schedule = $"，下一班{TimeOfDay(opens)}开放登乘、{Posted(dep)}出发、{Posted(dep + l.Minutes * Minute)}抵达";
        }
        return FormattableString.Invariant($"{Phrase(l)}约需{l.Minutes}分钟{schedule}");
    }

    private static int UpperLength(Link l) => l.Service is not { } service ? Description(l, 0, 0).Length + 1 :
        service.Minutes.Max(n => Description(l, (n - service.BoardingMinutes) * Minute, n * Minute).Length) + 1;

    private static string Waiting(Link link) => $"在站台候车（{link.Phrase}）";

    private static Trip? Upcoming(Link l, long now)
    {
        long drive = l.Minutes * Minute;
        if (l.Service is not { } service)
            return now > long.MaxValue - drive ? null : new(l, Target(l), now, now, now + drive);

        // 从所有发车时刻中选择严格晚于现在的第一班。下一班可能已在次日，不从当前日期截断。
        long today = now % Day;
        long next = service.Minutes.Select(n => n * Minute).FirstOrDefault(t => t > today,
            Day + service.Minutes[0] * Minute);
        if (long.MaxValue - now < next - today + drive) return null;
        long dep = now + (next - today);
        long open = dep - service.BoardingMinutes * Minute;
        string line = l.Fare is { } fare ? "p" + fare.Code : "f" + l.Destination;
        // 同一站点内唯一。即使隔天同名车到站，昨天的确认也不再有相同的目标。
        string target = FormattableString.Invariant($"b_{line}_{dep / Minute}");
        return new(l, target, open, dep, dep + drive);
    }

    private IEnumerable<Trip> Local(string here, long now) =>
        _links.Where(l => l.Origin == here).Select(l => Upcoming(l, now)).OfType<Trip>();

    private void RegisterSchedule(PluginBuilder b)
    {
        if (_record)
        {
            b.Grant("audit", "director", Access.Query);
            b.ValidateTransition(CheckRide);
        }
        if (!HasSchedule) return;
        b.GrantRead(_platform, "station");
        b.Predict(NextService);
    }

    [Query("audit", Description = "核对原车次和实际行程"), Export]
    private TransitView Audit(PluginQueryContext ctx) => ctx.States.Get(_log);

    private IEnumerable<Prediction> NextService(PluginReadContext ctx, TimeSpan horizon)
    {
        if (ctx.States.Get(_revision) == 0) yield break;
        long now = ctx.Now.Ticks;
        long boundary = Local(ctx.States.Get<string>("world.here"), now)
            .Where(t => t.Route.Service is not null)
            .Select(t => now < t.Opens ? t.Opens : t.Departure).DefaultIfEmpty(long.MaxValue).Min();
        if (boundary != long.MaxValue && boundary <= horizon.Ticks)
            yield return new(TimeSpan.FromTicks(boundary), "schedule");
    }

    [Transaction("schedule", Modes = Access.Predict)]
    private void Schedule(PluginTransactionContext ctx) => Publish(ctx);

    private void PublishLocal(PluginTransactionContext ctx, string here, long version)
    {
        long now = ctx.Now.Ticks;
        var trips = Local(here, now).ToArray();
        ctx.States.Set(_platform, trips.Where(t => t.Route.Service is not null)
            .Select(t => new BoardingSlot(t.Target, t.Opens)).ToArray());
        if (trips.Length == 0)
        {
            ctx.Convey(new("routes", version, "", 0, 0, []));
            return;
        }
        // 只有上车和候车其中一种机会。候车不带票价输入，候车结束不承诺接续。
        var options = trips.Select(t => now < t.Opens
            ? new Possibility("waitride", t.Target, Waiting(t.Route))
            : new Possibility("ride", t.Target, Phrase(t.Route),
                Estimate: new(null, t.Route.Minutes * Minute))).ToArray();
        string text = string.Join("；", trips.Select(t => Description(t.Route, t.Opens, t.Departure))) + "。";
        int salience = trips.Any(t => t.Route.Service is not null && now >= t.Opens) ? 60 : 38;
        ctx.Convey(new("routes", version, text, salience, Perception.UntilChanged, options));
    }

    private void CheckRide(TransitionContext ctx)
    {
        var first = ctx.Before.Get(_log).Latest;
        var last = ctx.Current.Get(_log).Latest;
        string from = ctx.Before.Get<string>("world.here"), to = ctx.Current.Get<string>("world.here");
        var payment = _payment.Change(ctx);
        if (first == last)
        {
            if (from != to || payment is not null) throw new InvalidOperationException("位置或付款缺少实际行程。");
            return;
        }
        long at = ctx.Now.Ticks;
        if (last is { ArrivedAt: null })
        {
            var link = _links.Single(l => l.Origin == from && Target(l) == last.Route);
            var trip = Upcoming(link, at);
            if (first is { ArrivedAt: null } || to != "enroute" || last.BoardedAt != at ||
                last.Origin != from || last.Destination != link.Destination || last.OperationKey <= 0 ||
                trip is null || at < trip.Opens || last.Departure != trip.Departure || last.Due != trip.Arrival ||
                (link.Fare is null ? payment is not null : payment != new Avls.Life.Payments.PaidDelivery(link.Fare.Code, last.OperationKey)))
                throw new InvalidOperationException("登车窗口、原票种、出发时间和付款不一致。");
        }
        else if (first is not { ArrivedAt: null } || from != "enroute" || to != first.Destination ||
            at != first.Due || last != (first with { ArrivedAt = at }) || payment is not null)
            throw new InvalidOperationException("到站凭据与原行程不一致。");
    }
}
