// ============================================================================
// 模块分层：Sample - 连续生活活动（Avls.LifeCorePrototype）
// 文件职责：维护一名角色的唯一焦点、手部占用与整数写作成果。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.LifeCorePrototype;

/* 精力、注意力和手部在一张计划中结算。活动的资源声明与分配器正交。
 * 这个小场景每次只有一个焦点。即使两个请求用的是不同名字，也不能重叠占有同一双手。 */

/// <summary>单人当前占用和累计成果。所有时间量均为整数。</summary>
/// <param name="Focus">正在进行的活动，空串表示空闲。</param>
/// <param name="Hands">已占用手的数量。</param>
/// <param name="Rate">每个逻辑 tick 对写作贡献的半 tick 个数。</param>
/// <param name="HalfTicks">实际完成的写作量，以半 tick 计。</param>
/// <param name="Awake">是否允许自主发起活动。</param>
public sealed record Agenda(string Focus, int Hands, int Rate, long HalfTicks, bool Awake);

/// <summary>活动的唯一调度者，同时负责连续劳动的积分与独立验算。</summary>
[Plugin("agenda")]
public sealed partial class AgendaPlugin : IAvlsPlugin
{
    private static readonly StateRef<Agenda> Plan = StateRef.Define("plan", new Agenda("", 0, 2, 0, true));

    // 新增收拾行李只在这里声明两只手，并与写作共用同一个申请入口。
    private static int HandsFor(string name) => name switch
    {
        "write" or "read" => 1,
        "pack" => 2,
        "walk" or "" => 0,
        _ => throw new InvalidOperationException("缺少活动资源声明。")
    };

    /// <summary>按职责分离申请、能力调整和审计权限。</summary>
    /// <param name="builder">当前活动插件的装配器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Grant("start", "mind", Access.Invoke);
        builder.Grant("start", "place", Access.Invoke);
        builder.Grant("release", "place", Access.Invoke);
        builder.Grant("limit", "routine", Access.Invoke);
        builder.Grant("inspect", "audit", Access.Query);

        builder.EvolveFromBefore(ctx =>
        {
            var plan = ctx.Before.Get(Plan);
            if (plan.Focus == "write")
                ctx.Set(Plan, plan with { HalfTicks = checked(plan.HalfTicks + ctx.Duration.Ticks * plan.Rate) });
        });
        builder.ValidateTransition(ctx =>
        {
            var before = ctx.Before.Get(Plan);
            var next = ctx.Current.Get(Plan);
            // 边界末端获得或丧失能力都不反过来改变已经度过的区间。零时事务不能刷出任何劳动。
            var rate = before.Focus == "write" ? before.Rate : 0;
            if (next.HalfTicks - before.HalfTicks != checked(rate * ctx.Duration.Ticks) ||
                next.Rate is < 0 or > 2 || next.Hands != HandsFor(next.Focus) ||
                (next.Focus == "write" && next.Rate == 0) || (next.Focus != "" && !next.Awake))
                throw new InvalidOperationException("活动占用或劳动守恒校验失败。");
        });
    }

    [Transaction("start", Description = "从资源表申请当前活动。")]
    [Export]
    private void Start(PluginTransactionContext ctx, [Description("拟启动的活动")] string activity)
    {
        var plan = ctx.States.Get(Plan);
        var hands = HandsFor(activity);
        if (plan.Hands + hands > 2 || plan.Focus != "" || !plan.Awake || (activity == "write" && plan.Rate == 0))
            ctx.Reject("BUSY", "当前无法分配相应精力、注意力或双手。");
        ctx.States.Set(Plan, plan with { Focus = activity, Hands = hands });
        // 该活动持续三分钟，离线也会交还资源。
        if (activity == "pack") ctx.Schedule("finish_pack", ctx.Now + TimeSpan.FromMinutes(3));
    }

    [Transaction("finish_pack", Modes = Access.Schedule)]
    private void FinishPack(PluginTransactionContext ctx) => Free(ctx, "pack");

    [Transaction("release", Description = "归还原活动占用。")]
    [Export]
    private void Release(PluginTransactionContext ctx, [Description("原活动")] string activity) => Free(ctx, activity);

    private static void Free(PluginTransactionContext ctx, string activity)
    {
        var plan = ctx.States.Get(Plan);
        if (plan.Focus == activity) ctx.States.Set(Plan, plan with { Focus = "", Hands = 0 });
    }

    [Transaction("limit", Description = "依据生理反馈调整写作和清醒能力。")]
    [Export]
    private void Limit(PluginTransactionContext ctx, [Description("每刻可投入的半刻单位数")] int rate, [Description("是否清醒")] bool awake)
    {
        var plan = ctx.States.Get(Plan) with { Rate = rate, Awake = awake };
        if (!awake || (rate == 0 && plan.Focus == "write")) plan = plan with { Focus = "", Hands = 0 };
        // 调高上限时不自动取得旧活动的资源，复工须再次申请。
        ctx.States.Set(Plan, plan);
    }

    [Query("inspect", Description = "审计当前计划、占用和写作投入。")]
    [Export]
    private Agenda Inspect(PluginQueryContext ctx) => ctx.States.Get(Plan);
}
