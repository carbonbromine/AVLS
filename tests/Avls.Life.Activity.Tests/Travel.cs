// ============================================================================
// 模块分层：Test - Activity（Avls.Life.Activity.Tests）
// 文件职责：验收 T11、T13–T15 的查价、成交、上车和到达，费用和被动行程只在 Travel 结算。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.Life.Activity.Tests;

internal sealed record Inquiry(string Destination, long OperationKey);
internal sealed record Quote(string Status, string QuoteId, long FareFen);
internal sealed record Order(string Destination, string QuoteId, long MaxFeeFen, long OperationKey);
internal sealed record Ordered(string Status, string? RideId);
internal sealed record TravelBook(int Quotes, string? Destination, string? QuoteId, long ValidUntil, long Charged,
    int Orders, string Stage, long Key);

/// <summary>受限单行程提供者，只有真实成交才接受订单，受理后独立推进和发布证据。</summary>
[Plugin("travel")]
internal sealed partial class Travel(long price = 3000) : IAvlsPlugin
{
    private readonly StateRef<Evidence> _evidence = StateRef.Define<Evidence>("evidence", new([], []));
    private readonly StateRef<TravelBook> _book = StateRef.Define<TravelBook>("book", new(0, null, null, 0, 0, 0, "Idle", 0));

    internal static ActionBinding QuoteAction => ActionBinding.For<Inquiry, Quote>(new("quote", "travel.quote",
        [new("ask", 0, 0, Awake: true)], [new("Quoted", Effect.Done)], TargetField: "destination",
        IdPath: "quoteId", Outputs: ["quoteId"]));

    internal static ActionBinding RideAction => ActionBinding.For<Order, Ordered>(new("ride", "travel.order",
        [new("mobile", 5, 5, Hands.Either, Awake: true)], [new("Ordered", Effect.Accepted),
            new("Expired", Effect.Choose), new("PriceChanged", Effect.Choose), new("Busy", Effect.Choose)],
        TargetField: "destination", FeeField: "maxFeeFen", IdPath: "rideId", Inputs: ["quoteId"]));

    /// <summary>把订单账和对外会话证据分开，Activity 只能读取后者。</summary>
    /// <param name="builder">行程提供方的声明表。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Grant("quote", "lc.activity", Access.Invoke);
        builder.Grant("order", "lc.activity", Access.Invoke);
        builder.GrantRead(_evidence, "lc.activity");
        builder.RequireState<Capacity>("health.capacity");
        builder.Grant("book", "tester", Access.Query);
    }

    [Transaction("quote", Description = "返回两分钟内有效的报价"), Export]
    private Quote Ask(PluginTransactionContext ctx, [Description("目的地")] string destination,
        [Description("查价键")] long operationKey)
    {
        var book = ctx.States.Get(_book);
        string id = $"Q{book.Quotes + 8}";
        ctx.States.Set(_book, book with { Quotes = book.Quotes + 1, QuoteId = id, Destination = destination,
            ValidUntil = (ctx.Now + TimeSpan.FromMinutes(2)).Ticks });
        return new("Quoted", id, 3000);
    }

    [Transaction("order", Description = "核价后接受一笔行程"), Export]
    private Ordered Pay(PluginTransactionContext ctx, [Description("确认目的地")] string destination,
        [Description("报价编号")] string quoteId, [Description("费用上限分")] long maxFeeFen,
        [Description("成交尝试键")] long operationKey)
    {
        // 1. 去重先于报价过期检查，成交时再次核实当前金额，不擅自更换车辆。
        var book = ctx.States.Get(_book);
        if (book.Key == operationKey) return new("Ordered", "T1");
        if (book.Orders != 0) return new("Busy", null);
        if (destination != book.Destination || book.QuoteId != quoteId || ctx.Now.Ticks >= book.ValidUntil)
            return new("Expired", null);
        if (price > maxFeeFen) return new("PriceChanged", null);
        // 2. 被动流程接纳前确保上车和到达均可排，不把回调保存在 Activity 中。
        if (ctx.TryScheduleBatch(new ScheduleItem("board", ctx.Now + TimeSpan.FromMinutes(4)),
            new ScheduleItem("arrive", ctx.Now + TimeSpan.FromMinutes(24), new { destination }))
            .Status != BatchStatus.Accepted) return new("Busy", null);
        ctx.States.Set(_book, book with { Orders = 1, Stage = "Ordered", Key = operationKey, Charged = price });
        ctx.States.Set(_evidence, new([], [new("T1", operationKey, 1, false)]));
        return new("Ordered", "T1");
    }

    [Transaction("board", Modes = Access.Schedule)]
    private void Board(PluginTransactionContext ctx)
    {
        var book = ctx.States.Get(_book);
        if (ctx.States.Get<Capacity>("health.capacity") is { Location: "home", Awake: true })
            ctx.States.Set(_book, book with { Stage = "Aboard" });
        else Complete(ctx, false);
    }

    [Transaction("arrive", Modes = Access.Schedule)]
    private void Arrive(PluginTransactionContext ctx, string destination)
    {
        if (ctx.States.Get(_book).Stage != "Aboard") return;
        ctx.Invoke(new("health.arrive"), new { location = destination });
        Complete(ctx, true);
    }

    /// <summary>客观结果与提示同根更新，旧段撤回后仍保留实际到达记录。</summary>
    private void Complete(PluginTransactionContext ctx, bool ok)
    {
        var book = ctx.States.Get(_book);
        ctx.States.Set(_book, book with { Stage = ok ? "Arrived" : "Missed" });
        ctx.States.Set(_evidence, new([], [new("T1", book.Key, 2, false, ok)]));
        ctx.Invoke(new("lc.activity.signal"), new { fact = "session", subject = "T1", version = 2L });
    }

    [Query("book", Description = "仅测试端核查行程账"), Export]
    private TravelBook Read(PluginQueryContext ctx) => ctx.States.Get(_book);
}
