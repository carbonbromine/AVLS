// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：严格行程夹具，独立核价、接驾、主动上下车和被动到站，不将车辆进度写入 Activity。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.Life.Activity.Tests;

/// <summary>每次报价生成新编号。旧条目的金额、路线和有效期不可改指。</summary>
internal sealed record Fare(string Id, string Destination, string Vehicle, string Pricing, long Amount, long Until, int Version);
internal sealed record ShownFare(Fare? Offer, long OperationKey, long SeenAt);
internal sealed record ExactInput(string QuoteId, long MaxFeeFen, long OperationKey);
internal sealed record ShowInput(string Destination, string QuoteId, long OperationKey);
internal sealed record RideInput(string Destination, string RideId, long OperationKey);
internal sealed record Pickup(string Status, string? SessionId, string? RideId);
internal sealed record RideLedger(string Stage = "Idle", long Charged = 0, long Key = 0, string? RideId = null,
    long Cutoff = 0, long Boarded = 0, long Waiting = 0, long Exited = 0, int Calls = 0);
internal sealed record TripOptions(long Amount = 3000, string Vehicle = "standard", string Pricing = "fixed",
    bool Unknown = false, bool Reject = false);

/// <summary>只接受一笔有效行程。报价展示、单据与会话使用不同的编号，司机回调没有人物行动权。</summary>
[Plugin("trip")]
internal sealed partial class Trip(TripOptions options) : IAvlsPlugin
{
    private readonly StateRef<Fare[]> _offers = StateRef.Define<Fare[]>("offers", []);
    private readonly StateRef<ShownFare> _shown = StateRef.Define<ShownFare>("shown", new(null, 0, 0));
    private readonly StateRef<RideLedger> _ride = StateRef.Define<RideLedger>("ride", new());
    private readonly StateRef<Evidence> _sessions = StateRef.Define<Evidence>("evidence", new([], []));

    internal static ActionBinding Estimate => ActionBinding.For<Inquiry, Started>(new("estimate", "trip.estimate",
        [new("request", 1, 1, Awake: true)], [new("Quoted", Effect.Done)],
        TargetField: "destination", IdPath: "sessionId", Outputs: ["sessionId"]));
    internal static ActionBinding Display => ActionBinding.For<ShowInput, Started>(new("display", "trip.show",
        [new("screen", 20, 40, Hands.Either, Awake: true, Screen: true)],
        [new("Shown", Effect.Done), new("Expired", Effect.Choose)],
        TargetField: "destination", IdPath: "sessionId", Inputs: ["quoteId"]));

    internal static ActionBinding Exact => ActionBinding.For<ExactInput, Pickup>(OrderSpec(true));
    internal static ActionBinding Capped => ActionBinding.For<Order, Pickup>(OrderSpec(false));

    /// <summary>指定报价保护静态编号。上限模式只保护目的地，允许另行绑定有效报价。</summary>
    private static ActionSpec OrderSpec(bool exact) => new(exact ? "pickup_exact" : "pickup_cap",
        exact ? "trip.exact" : "trip.capped", [new("mobile", 5, 5, Hands.Either, Awake: true, Screen: true)],
        [new("Ordered", Effect.Accepted), new("Changed", Effect.Choose), new("Expired", Effect.Choose),
         new("Busy", Effect.Choose)], TargetField: exact ? "quoteId" : "destination", FeeField: "maxFeeFen",
        IdPath: "sessionId", Outputs: ["rideId"], Inputs: exact ? [] : ["quoteId"], CheckQuery: "trip.lookup");

    internal static ActionBinding Board => RideStep("board", "Aboard", false);
    internal static ActionBinding Wait => RideStep("wait_arrival", "Waiting", true);
    internal static ActionBinding Alight => RideStep("alight", "Exited", false);
    private static ActionBinding RideStep(string key, string code, bool passive) =>
        ActionBinding.For<RideInput, Started>(new(key, $"trip.{key}",
            passive ? [new("passenger", 0, 0)] : [new("move", 10, 20, Awake: true)],
            [new(code, passive ? Effect.Accepted : Effect.Done), new("Missed", Effect.Choose),
             new("WrongRide", Effect.Choose)], TargetField: "destination", Inputs: ["rideId"], IdPath: "sessionId"));

    /// <summary>授权方只能核对已展示报价，控制者没有报价账本的读权。</summary>
    /// <param name="builder">业务权限与共享证据声明。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.RequireState<Capacity>("health.capacity");
        builder.GrantRead(_sessions, "lc.activity");
        builder.GrantRead(_shown, "dm");
        builder.Grant("verify", "auth", Access.Query);
        foreach (string command in new[] { "estimate", "show", "exact", "capped", "board", "wait_arrival", "alight" })
            builder.Grant(command, "lc.activity", Access.Invoke);
        builder.Grant("lookup", "lc.activity", Access.Query);
        builder.Grant("audit", "tester", Access.Query);
        builder.Grant("replace", "tester", Access.Execute);
    }

    private static string Location(PluginReadContext ctx) => ctx.States.Get<Capacity>("health.capacity").Location;

    /// <summary>只在业务方发放新报价，替换保留旧条目，最新有效编号才可成交。</summary>
    private Fare Issue(PluginTransactionContext ctx, string destination, long amount)
    {
        var offers = ctx.States.Get(_offers);
        var next = new Fare($"Q{offers.Length + 8}", destination, options.Vehicle, options.Pricing,
            amount, (ctx.Now + TimeSpan.FromMinutes(2)).Ticks, offers.Length + 1);
        ctx.States.Set(_offers, [.. offers, next]);
        return next;
    }

    [Transaction("estimate", Description = "取得报价编号"), Export]
    private Started EstimateFare(PluginTransactionContext ctx, [Description("目的地")] string destination,
        [Description("询价键")] long operationKey) => new("Quoted", Issue(ctx, destination, options.Amount).Id);

    [Transaction("replace", Modes = Access.Execute, Description = "业务重新报价使旧报价失效"), Export]
    private void Replace(PluginTransactionContext ctx, [Description("新价格")] long amount) =>
        Issue(ctx, ctx.States.Get(_offers).Last().Destination, amount);

    [Transaction("show", Description = "在屏幕上展示已获取的当前报价"), Export]
    private Started Show(PluginTransactionContext ctx, [Description("目的地")] string destination,
        [Description("报价编号")] string quoteId, [Description("显示键")] long operationKey)
    {
        var fare = ctx.States.Get(_offers).LastOrDefault();
        if (fare is null || fare.Id != quoteId || fare.Destination != destination || ctx.Now.Ticks >= fare.Until ||
            !ctx.States.Get<Capacity>("health.capacity").Screen) return new("Expired", null);
        ctx.States.Set(_shown, new(fare, operationKey, ctx.Now.Ticks));
        return new("Shown", fare.Id);
    }

    [Query("verify", Description = "仅核对本次可见报价是否仍有效"), Export]
    private bool Verify(PluginQueryContext ctx, [Description("问题关联展示")] ShownFare shown) =>
        shown == ctx.States.Get(_shown) && shown.Offer is { } fare &&
        fare == ctx.States.Get(_offers).LastOrDefault() && ctx.Now.Ticks < fare.Until;

    [Transaction("exact", Description = "按唯一指定报价下单"), Export]
    private Pickup PayExact(PluginTransactionContext ctx, [Description("不可替换报价")] string quoteId,
        [Description("可信金额")] long maxFeeFen, [Description("成交键")] long operationKey) =>
        Pay(ctx, quoteId, maxFeeFen, operationKey, null);

    [Transaction("capped", Description = "按指定路线和金额上限下单"), Export]
    private Pickup PayCapped(PluginTransactionContext ctx, [Description("目标")] string destination,
        [Description("候选报价")] string quoteId, [Description("上限")] long maxFeeFen,
        [Description("成交键")] long operationKey) => Pay(ctx, quoteId, maxFeeFen, operationKey, destination);

    /// <summary>只有同一笔订单的原键能查询受理结果。未知键没有可证明的付款。</summary>
    [Query("lookup", Description = "按原键核对接驾订单"), Export]
    private Pickup Lookup(PluginQueryContext ctx, [Description("原键")] long operationKey) =>
        ReceiptOf(ctx, operationKey);

    private Pickup ReceiptOf(PluginReadContext ctx, long operationKey)
    {
        var ledger = ctx.States.Get(_ride);
        return ledger.Key == operationKey && ledger.RideId is not null
            ? new("Ordered", $"Pickup{operationKey}", ledger.RideId) : new("Unknown", null, null);
    }

    private Pickup Pay(PluginTransactionContext ctx, string quoteId, long limit, long key, string? destination)
    {
        // 1. 防重先于重验。精确许可核对整份展示，限额许可还要检查固定计价和车型。
        var ledger = ctx.States.Get(_ride);
        if (ledger.Key == key) return ReceiptOf(ctx, key);
        ledger = ledger with { Calls = ledger.Calls + 1 };
        ctx.States.Set(_ride, ledger);
        if (ledger.Key != 0) return new("Busy", null, null);
        var fare = ctx.States.Get(_offers).LastOrDefault();
        if (fare is null || fare.Id != quoteId || fare.Until <= ctx.Now.Ticks) return new("Expired", null, null);
        bool matches = destination is null ? fare == ctx.States.Get(_shown).Offer && fare.Amount == limit :
            fare.Destination == destination && fare.Amount <= limit;
        if (!matches || fare is not { Vehicle: "standard", Pricing: "fixed", Destination: "hospital", Amount: > 0 } ||
            Location(ctx) != "home") return new("Changed", null, null);

        // 2. 司机到达、接驾截止和车辆到站均由业务独立排期，任何一个排不进都不扣费。
        var cutoff = ctx.Now + TimeSpan.FromMinutes(5);
        if (ctx.TryScheduleBatch(new ScheduleItem("driver", ctx.Now + TimeSpan.FromMinutes(4)),
            new ScheduleItem("deadline", cutoff), new ScheduleItem("station", ctx.Now + TimeSpan.FromMinutes(24)))
            .Status != BatchStatus.Accepted) return new("Busy", null, null);
        ctx.States.Set(_ride, ledger with { Key = key, Charged = fare.Amount, Stage = "Ordered",
            RideId = $"T{key}", Cutoff = cutoff.Ticks });
        ctx.States.Set(_sessions, new([], [new($"Pickup{key}", key, 1, false)]));
        if (options.Reject) ctx.Reject("UNDO", "验证成交后整根回滚");
        return options.Unknown ? new("Unknown", null, null) : ReceiptOf(ctx, key);
    }

    /// <summary>会话完成只由对应的业务时刻确认，避免接驾和到站相互串用。</summary>
    private void Complete(PluginTransactionContext ctx, long key)
    {
        var evidence = ctx.States.Get(_sessions);
        var session = evidence.Sessions.Single(s => s.OperationKey == key);
        if (session.Completed is not null) return;
        ctx.States.Set(_sessions, evidence with { Sessions = evidence.Sessions.Select(s => s == session
            ? s with { Version = 2, Completed = true } : s).ToArray() });
        ctx.Invoke(new("lc.activity.signal"), new { fact = "session", subject = session.Id, version = 2L });
    }

    [Transaction("driver", Modes = Access.Schedule)]
    private void Driver(PluginTransactionContext ctx)
    {
        var ride = ctx.States.Get(_ride);
        ctx.States.Set(_ride, ride with { Stage = "DriverHere" });
        Complete(ctx, ride.Key);
    }

    [Transaction("deadline", Modes = Access.Schedule)]
    private void Deadline(PluginTransactionContext ctx)
    {
        var ride = ctx.States.Get(_ride);
        if (ride.Stage == "DriverHere") ctx.States.Set(_ride, ride with { Stage = "Missed" });
    }

    [Transaction("board", Description = "检查接驾时窗后主动上车"), Export]
    private Started Enter(PluginTransactionContext ctx, [Description("目的地")] string destination,
        [Description("绑定车单")] string rideId, [Description("上车尝试")] long operationKey)
    {
        var ride = ctx.States.Get(_ride);
        if (ride.RideId != rideId || destination != "hospital") return new("WrongRide", null);
        if (ride.Stage != "DriverHere" || ctx.Now.Ticks >= ride.Cutoff || Location(ctx) != "home")
            return new("Missed", null);
        ctx.States.Set(_ride, ride with { Stage = "Aboard", Boarded = operationKey });
        ctx.Invoke(new("health.arrive"), new { location = "cabin" });
        return new("Aboard", rideId);
    }

    [Transaction("wait_arrival", Description = "建立独立的乘车等待"), Export]
    private Started AwaitArrival(PluginTransactionContext ctx, [Description("目的地")] string destination,
        [Description("绑定车单")] string rideId, [Description("乘车等待键")] long operationKey)
    {
        var ride = ctx.States.Get(_ride);
        if (ride.RideId != rideId || destination != "hospital" || ride.Stage != "Aboard" || ride.Waiting != 0 ||
            Location(ctx) != "cabin") return new("WrongRide", null);
        string session = $"Arrival{operationKey}";
        var evidence = ctx.States.Get(_sessions);
        ctx.States.Set(_sessions, evidence with { Sessions = [.. evidence.Sessions, new(session, operationKey, 1, false)] });
        ctx.States.Set(_ride, ride with { Waiting = operationKey });
        return new("Waiting", session);
    }

    [Transaction("station", Modes = Access.Schedule)]
    private void Station(PluginTransactionContext ctx)
    {
        var ride = ctx.States.Get(_ride);
        if (ride.Stage != "Aboard") return;
        ctx.States.Set(_ride, ride with { Stage = "AtStation" });
        if (ride.Waiting != 0) Complete(ctx, ride.Waiting);
    }

    [Transaction("alight", Description = "到站后主动下车"), Export]
    private Started Exit(PluginTransactionContext ctx, [Description("目的地")] string destination,
        [Description("绑定车单")] string rideId, [Description("下车尝试")] long operationKey)
    {
        var ride = ctx.States.Get(_ride);
        if (ride.RideId != rideId || destination != "hospital" || ride.Stage != "AtStation" ||
            Location(ctx) != "cabin") return new("WrongRide", null);
        ctx.States.Set(_ride, ride with { Stage = "Exited", Exited = operationKey });
        ctx.Invoke(new("health.arrive"), new { location = destination });
        return new("Exited", rideId);
    }

    [Query("audit", Description = "测试行程与实际净扣款"), Export]
    private RideLedger Audit(PluginQueryContext ctx) => ctx.States.Get(_ride);
}
