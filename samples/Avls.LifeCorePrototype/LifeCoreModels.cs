// ============================================================================
// 模块分层：Domain / Plugin - 活动与容量（Avls.LifeCorePrototype）
// 文件职责：按优先级和名称稳定规划活动，跨所有者同步更新，保留运动扩展示例。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.LifeCorePrototype;

/// <summary>活动获得资源后的运行阶段。</summary>
public enum ActivityMode
{
    /// <summary>分配充足。</summary>
    Active,
    /// <summary>按实际分配比例推进。</summary>
    Degraded,
    /// <summary>安全暂停。</summary>
    Paused,
    /// <summary>达到目标，释放容量。</summary>
    Completed,
    /// <summary>无法继续且不能直接暂停，进入确定性处置。</summary>
    IncapableFallback
}

/// <summary>建议在逻辑时间中的处理结果。</summary>
public enum CognitiveRequestStatus
{
    /// <summary>等待外部模型。</summary>
    Pending,
    /// <summary>已应用响应。</summary>
    Completed,
    /// <summary>到期后执行默认行为。</summary>
    TimedOutFallback,
    /// <summary>认知容量不足，直接处置。</summary>
    DeterministicIncapableHandled
}

/// <summary>活动契约，业务只需声明需求，无须自己维护对应的分配记录。</summary>
/// <param name="Id">活动唯一名称。</param>
/// <param name="Priority">小值优先。</param>
/// <param name="Demand">完整需求。</param>
/// <param name="Minimum">最小可运行量。</param>
/// <param name="Rate">满配每分钟进度。</param>
/// <param name="Target">可选目标进度。</param>
/// <param name="Pausable">是否能安全暂停。</param>
public sealed record ActivityDefinition(string Id, int Priority, double Demand, double Minimum,
    double Rate = 1, double? Target = null, bool Pausable = true);

/// <summary>行为域的权威活动条目。</summary>
/// <param name="Definition">活动约束和速率。</param>
/// <param name="Progress">已完成进度。</param>
/// <param name="Allocated">当前实际份额。</param>
/// <param name="Mode">活动模式。</param>
/// <param name="ExplicitPause">显式暂停锁。</param>
public sealed record ActivityEntry(ActivityDefinition Definition, double Progress, double Allocated,
    ActivityMode Mode, bool ExplicitPause);

/// <summary>注意力域按活动名记录的容量承诺。</summary>
/// <param name="Id">活动标识。</param>
/// <param name="Amount">可用容量。</param>
public sealed record Share(string Id, double Amount);

/// <summary>以来源为键叠加、替换或清除的影响。</summary>
/// <param name="Key">来源名。</param>
/// <param name="Capacity">执行偏移。</param>
/// <param name="Cognition">认知偏移。</param>
public sealed record Effect(string Key, double Capacity, double Cognition);

/// <summary>注意力模块的验收视图。</summary>
/// <param name="EffectiveCapacity">所有效果合并后的执行容量。</param>
/// <param name="EffectiveCognition">所有效果合并后的认知容量。</param>
/// <param name="Effects">生效的来源及偏移。</param>
/// <param name="Allocations">按名称排序的分配。</param>
public sealed record Plan(double EffectiveCapacity, double EffectiveCognition, List<Effect> Effects, List<Share> Allocations);

/// <summary>计算纯函数。装配初值和运行时重规划使用完全相同的排序规则。</summary>
internal static class AllocationRules
{
    internal static List<ActivityEntry> Allocate(IEnumerable<ActivityEntry> entries, double remaining)
    {
        var planned = new List<ActivityEntry>();
        foreach (var a in entries.OrderBy(a => a.Definition.Priority).ThenBy(a => a.Definition.Id, StringComparer.Ordinal))
        {
            // 1. 显式暂停与完成的活动不争抢容量。相同优先级按名称确定次序。
            var d = a.Definition;
            if (a.Mode == ActivityMode.Completed || a.ExplicitPause)
            {
                planned.Add(a with { Allocated = 0 });
                continue;
            }
            // 2. 不足以降级时全部让给后续活动，不能把不可用的残差分配给当前活动。
            double amount = remaining >= d.Demand ? d.Demand : d.Minimum > 0 && remaining >= d.Minimum ? remaining : 0;
            remaining -= amount;
            var mode = amount >= d.Demand ? ActivityMode.Active : amount > 0 ? ActivityMode.Degraded :
                d.Pausable ? ActivityMode.Paused : ActivityMode.IncapableFallback;
            planned.Add(a with { Allocated = amount, Mode = mode });
        }
        return planned;
    }

    internal static List<Share> Shares(List<ActivityEntry> entries) => entries.ConvertAll(a => new Share(a.Definition.Id, a.Allocated));
}

/// <summary>持有容量和资源承诺，通过嵌套调用把分配交给行为所有者执行。</summary>
/// <param name="initial">初始分配。</param>
/// <param name="capacity">执行容量基线。</param>
/// <param name="cognitive">认知容量基线。</param>
/// <param name="sports">是否批准已安装的运动扩展。</param>
[Plugin("attention")]
public sealed partial class PlannerPlugin(List<ActivityEntry> initial, double capacity, double cognitive, bool sports) : IAvlsPlugin
{
    private readonly StateRef<Plan> _plan = StateRef.Define("plan", new Plan(capacity, cognitive, [], AllocationRules.Shares(initial)));

    /// <summary>授权健康和运动上报影响，行为域只能申请重规划。</summary>
    /// <param name="builder">插件声明收集器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Require("behavior");
        builder.Require("health");
        builder.Require("mind");
        builder.Grant("apply", "health", Access.Invoke);
        builder.Grant("apply", "events", Access.Execute);
        if (sports) builder.Grant("apply", "sports", Access.Invoke);
        builder.Grant("replan", "behavior", Access.Invoke);
        builder.Grant("inspect", "audit", Access.Query);
        builder.Grant("cognitive", "mind", Access.Query);
        builder.Constraint(ctx =>
        {
            // 约束只读取显式授权的行为槽，同时核对总量与每个所有者的实际份额。
            var plan = ctx.States.Get(_plan);
            var entries = ctx.States.Get<List<ActivityEntry>>("behavior.activities");
            if (plan.Allocations.Sum(s => s.Amount) > plan.EffectiveCapacity + 1e-9 ||
                !plan.Allocations.SequenceEqual(AllocationRules.Shares(entries)))
                throw new InvalidOperationException("活动分配和容量承诺不一致。");
        });
    }

    [Transaction("apply", Modes = Access.Invoke | Access.Execute, Description = "替换指定来源的容量影响。")]
    [Export]
    private void Apply(PluginTransactionContext ctx, [Description("影响来源")] string key,
        [Description("执行容量变化")] double delta, [Description("认知容量变化")] double cognition)
    {
        var plan = ctx.States.Get(_plan);
        plan.Effects.RemoveAll(e => e.Key == key);
        if (delta != 0 || cognition != 0) plan.Effects.Add(new(key, delta, cognition));
        ctx.States.Set(_plan, plan with
        {
            EffectiveCapacity = Math.Max(0, capacity + plan.Effects.Sum(e => e.Capacity)),
            EffectiveCognition = Math.Max(0, cognitive + plan.Effects.Sum(e => e.Cognition))
        });
        ctx.Invoke(new("replan"));
    }

    [Transaction("replan", Description = "重算所有活动可行份额。")]
    [Export]
    private void Replan(PluginTransactionContext ctx)
    {
        var plan = ctx.States.Get(_plan);
        var entries = AllocationRules.Allocate(ctx.States.Get<List<ActivityEntry>>("behavior.activities"), plan.EffectiveCapacity);
        ctx.States.Set(_plan, plan with { Allocations = AllocationRules.Shares(entries) });
        ctx.Invoke(new("behavior.apply_plan"), new { entries });
    }

    [Query("inspect", Description = "核对容量与活动承诺。")]
    [Export]
    private Plan Inspect(PluginQueryContext ctx) => ctx.States.Get(_plan);

    [Query("cognitive", Description = "返回当前认知容量。")]
    [Export]
    private double Capacity(PluginQueryContext ctx) => ctx.States.Get(_plan).EffectiveCognition;
}

/// <summary>活动所有者。连续进度读取区间起点的配置和分配。</summary>
/// <param name="initial">应用已算出的初始分配。</param>
/// <param name="sports">是否授权运动扩展。</param>
[Plugin("behavior")]
public sealed partial class BehaviorPlugin(List<ActivityEntry> initial, bool sports) : IAvlsPlugin
{
    private readonly StateRef<List<ActivityEntry>> _activities = StateRef.Define("activities", initial);

    /// <summary>声明只读授权、同步计划和完成预测。</summary>
    /// <param name="builder">插件声明收集器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Require("attention");
        builder.GrantRead(_activities, "attention");
        builder.Grant("apply_plan", "attention", Access.Invoke);
        builder.Grant("register", "events", Access.Execute);
        if (sports) builder.Grant("register", "sports", Access.Invoke);
        builder.Grant("pause", "mind", Access.Invoke);
        builder.Grant("resume", "mind", Access.Invoke);
        builder.Grant("pause", "events", Access.Execute);
        builder.Grant("resume", "events", Access.Execute);
        builder.Grant("inspect", "audit", Access.Query);
        builder.Predict(Predict);
        builder.EvolveFromBefore(ctx =>
        {
            var entries = ctx.Before.Get(_activities);
            for (int i = 0; i < entries.Count; i++)
            {
                var activity = entries[i];
                // 满速与半速积累按半刻度换算，消除常用速率在逐秒切分时的漂移。
                double rate = Rate(activity);
                double value = rate is 1 or 0.5
                    ? (Math.Round(activity.Progress * (2L * TimeSpan.TicksPerMinute)) + rate * 2 * ctx.Duration.Ticks)
                        / (2L * TimeSpan.TicksPerMinute)
                    : activity.Progress + rate * ctx.Duration.TotalMinutes;
                entries[i] = activity with { Progress = Math.Min(value, activity.Definition.Target ?? value) };
            }
            ctx.Set(_activities, entries);
        });
    }

    private static double Rate(ActivityEntry activity) =>
        activity.Mode is ActivityMode.Active or ActivityMode.Degraded && activity.Definition.Demand > 0
            ? activity.Definition.Rate * Math.Min(1, activity.Allocated / activity.Definition.Demand) : 0;

    private IEnumerable<Prediction> Predict(PluginReadContext ctx, TimeSpan horizon)
    {
        foreach (var a in ctx.States.Get(_activities))
        {
            double rate = Rate(a);
            if (a.Definition.Target is not double target || rate <= 0) continue;
            double ticks = Math.Ceiling((target - a.Progress) / rate * TimeSpan.TicksPerMinute);
            if (ticks <= (horizon - ctx.Now).Ticks)
                yield return new Prediction(ctx.Now + TimeSpan.FromTicks(Math.Max(1, checked((long)ticks))), "complete");
        }
    }

    [Transaction("complete", Modes = Access.Predict)]
    private void Complete(PluginTransactionContext ctx)
    {
        // 一次收齐同刻达到目标的所有活动。其余同刻候选复核后无事可做，避免重复分配。
        var entries = ctx.States.Get(_activities);
        bool changed = false;
        for (int i = 0; i < entries.Count; i++)
        {
            var a = entries[i];
            if (a.Mode == ActivityMode.Completed || a.Definition.Target is not double target || a.Progress < target - 1e-9) continue;
            entries[i] = a with { Progress = target, Allocated = 0, Mode = ActivityMode.Completed };
            changed = true;
        }
        if (changed) SaveAndReplan(ctx, entries);
    }

    private void SaveAndReplan(PluginTransactionContext ctx, List<ActivityEntry> entries)
    {
        ctx.States.Set(_activities, entries);
        ctx.Invoke(new("attention.replan"));
    }

    [Transaction("apply_plan", Description = "接收注意力模块给出的新计划。")]
    [Export]
    private void ApplyPlan(PluginTransactionContext ctx, [Description("完整活动计划")] List<ActivityEntry> entries) =>
        ctx.States.Set(_activities, entries);

    [Transaction("register", Modes = Access.Invoke | Access.Execute, Description = "注册动态活动并重规划。", Consumable = true)]
    [Export]
    private void Register(PluginTransactionContext ctx, [Description("活动约束和速率")] ActivityDefinition definition)
    {
        if (definition.Demand <= 0 || definition.Minimum < 0 || definition.Minimum > definition.Demand ||
            definition.Rate < 0 || definition.Target <= 0)
            ctx.Reject("INVALID_ACTIVITY", "活动需求或速率无效。");
        var entries = ctx.States.Get(_activities);
        entries.RemoveAll(a => a.Definition.Id == definition.Id);
        entries.Add(new(definition, 0, 0, ActivityMode.Paused, false));
        SaveAndReplan(ctx, entries);
    }

    [Transaction("pause", Modes = Access.Invoke | Access.Execute, Description = "显式暂停活动。")]
    [Export]
    private void Pause(PluginTransactionContext ctx, [Description("活动标识")] string id) => SetPause(ctx, id, true);

    [Transaction("resume", Modes = Access.Invoke | Access.Execute, Description = "恢复活动并重新分配。")]
    [Export]
    private void Resume(PluginTransactionContext ctx, [Description("活动标识")] string id) => SetPause(ctx, id, false);

    private void SetPause(PluginTransactionContext ctx, string id, bool paused)
    {
        var entries = ctx.States.Get(_activities);
        int index = entries.FindIndex(a => a.Definition.Id == id);
        if (index < 0 || entries[index].Mode == ActivityMode.Completed || entries[index].ExplicitPause == paused) return;
        var entry = entries[index];
        entries[index] = entry with
        {
            ExplicitPause = paused, Allocated = 0,
            Mode = entry.Definition.Pausable ? ActivityMode.Paused : ActivityMode.IncapableFallback
        };
        SaveAndReplan(ctx, entries);
    }

    [Query("inspect", Description = "检查行为活动与分配。")]
    [Export]
    private List<ActivityEntry> Inspect(PluginQueryContext ctx) => ctx.States.Get(_activities);
}

/// <summary>独立运动扩展通过两个授权动作参与已有资源竞争。</summary>
[Plugin("sports")]
public sealed partial class SportsPlugin : IAvlsPlugin
{
    /// <summary>声明所需业务插件，提供方仍需分别批准。</summary>
    /// <param name="builder">声明收集器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Require("behavior");
        builder.Require("attention");
        builder.Grant("fatigue", "events", Access.Execute);
    }

    [Transaction("fatigue", Modes = Access.Execute, Description = "开始运动并施加疲劳。")]
    [Export]
    private void Fatigue(PluginTransactionContext ctx)
    {
        ctx.Invoke(new("behavior.register"), new { definition = new ActivityDefinition("sports", 2, 25, 15) });
        ctx.Invoke(new("attention.apply"), new { key = "sports.fatigue", delta = -15, cognition = 0 });
    }
}
