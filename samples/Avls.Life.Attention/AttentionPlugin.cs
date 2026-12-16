// ============================================================================
// 模块分层：Domain / Plugin - 注意力（Avls.Life.Attention）
// 文件职责：将健康造成的容量变化与工作暂停放在同一次事务中。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.Life.Attention;

/// <summary>当前容量与实际工作分配。</summary>
/// <param name="EffectiveCapacity">应用健康影响后的可用总量。</param>
/// <param name="WorkAllocated">工作实际可使用的份额。</param>
public sealed record Allocation(double EffectiveCapacity, double WorkAllocated);

/// <summary>注意力所有者只接受健康插件施加的影响，容量不足时同步暂停工作。</summary>
[Plugin("attention")]
public sealed partial class AttentionPlugin : IAvlsPlugin
{
    private static readonly StateRef<Allocation> Plan = StateRef.Define("plan", new Allocation(100, 70));

    /// <summary>在最后一道约束检查容量，拒绝超额或负分配。</summary>
    /// <param name="builder">本插件声明，跨插件授权延后到绑定阶段验证。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Require("health");
        builder.Require("work");
        builder.Grant("apply_capacity_effect", "health", Access.Invoke);
        builder.Grant("inspect", "audit", Access.Query);
        builder.Constraint(ctx =>
        {
            var plan = ctx.States.Get(Plan);
            if (plan.WorkAllocated < 0 || plan.WorkAllocated > plan.EffectiveCapacity)
                throw new InvalidOperationException("工作分配超出实际可用容量。");
        });
    }

    [Transaction("apply_capacity_effect", Description = "按健康变化重算容量并维护分配合法性。")]
    [Export]
    private void Apply(PluginTransactionContext ctx, [Description("相对于基准的容量变化")] double delta)
    {
        var plan = ctx.States.Get(Plan);
        double effective = Math.Max(0, 100 + delta);
        // 1. 保留显式停止状态，恢复了容量也不能自动开始另一项工作。
        double work = effective < 50 ? 0 : Math.Min(effective, plan.WorkAllocated);
        ctx.States.Set(Plan, new(effective, work));
        // 2. 在根约束之前同步更新工作，不靠下一次时钟推进补救。
        if (work == 0 && plan.WorkAllocated > 0) ctx.Invoke(new("work.pause"));
    }

    [Query("inspect", Description = "核对容量与分配。")]
    [Export]
    private Allocation Inspect(PluginQueryContext ctx) => ctx.States.Get(Plan);
}
