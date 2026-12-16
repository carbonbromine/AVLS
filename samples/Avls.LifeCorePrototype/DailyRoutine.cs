// ============================================================================
// 模块分层：Sample - 自主作息（Avls.LifeCorePrototype）
// 文件职责：按模拟时间处理健康变化、恢复与模型离线时基本需要。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

namespace Avls.LifeCorePrototype;

/// <summary>最小自主生活的计数和下一次触发阈值。时刻均为绝对逻辑 tick。</summary>
/// <param name="Meals">用餐次数。</param>
/// <param name="Sleeps">入睡次数。</param>
/// <param name="Rests">短暂休息次数。</param>
/// <param name="Misses">食物不足的尝试次数。</param>
/// <param name="Food">剩余份数。</param>
/// <param name="MealAt">达到饥饿阈值或重试的时刻。</param>
/// <param name="RestAt">下次短休阈值。</param>
/// <param name="SleepAt">下次就寝阈值。</param>
/// <param name="WakeAt">恢复清醒时刻，无占用时取最大值。</param>
/// <param name="Rate">当前写作速率。</param>
/// <param name="Phase">症状处理阶段。</param>
public sealed record RoutineState(int Meals, int Sleeps, int Rests, int Misses, int Food,
    long MealAt, long RestAt, long SleepAt, long WakeAt, int Rate, int Phase);

/// <summary>连续八日夹具的内在变化、观察时机和离线自主行为。</summary>
/// <param name="food">初始食物份数。</param>
[Plugin("routine")]
public sealed partial class DailyRoutinePlugin(int food) : IAvlsPlugin
{
    private const long Minute = TimeSpan.TicksPerMinute;
    private const long Hour = TimeSpan.TicksPerHour;
    private readonly StateRef<RoutineState> _state = StateRef.Define("routine",
        new RoutineState(0, 0, 0, 0, food, 12 * Hour, 13 * Hour, 22 * Hour, long.MaxValue, 2, 0));

    private static long SymptomAt(int phase) => phase switch
    {
        0 => 9 * Hour + 5 * Minute,  // 实际能力先下降。
        1 => 9 * Hour + 6 * Minute,  // 一分钟后才察觉。
        2 => 9 * Hour + 7 * Minute,  // 随后失去写作能力。
        _ => long.MaxValue
    };

    /// <summary>用下一项真实阈值驱动，不在应用外另设轮询线程。</summary>
    /// <param name="builder">作息装配器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Require("agenda");
        builder.Require("mind");
        builder.Grant("treat", "place", Access.Invoke);
        builder.Grant("restock", "events", Access.Execute);
        builder.Grant("inspect", "audit", Access.Query);
        builder.Predict((ctx, horizon) =>
        {
            var state = ctx.States.Get(_state);
            long next = Math.Min(SymptomAt(state.Phase), Math.Min(state.MealAt,
                Math.Min(state.RestAt, Math.Min(state.SleepAt, state.WakeAt))));
            return next <= horizon.Ticks ? [new Prediction(TimeSpan.FromTicks(next), "cycle")] : [];
        });
    }

    [Transaction("cycle", Modes = Access.Predict)]
    private void Cycle(PluginTransactionContext ctx)
    {
        long now = ctx.Now.Ticks;
        var s = ctx.States.Get(_state);
        if (now == SymptomAt(s.Phase))
        {
            if (s.Phase == 1) ctx.Invoke(new("mind.notice"), new { target = "clinic", evidence = "头晕", version = 1L });
            s = s with { Rate = s.Phase == 2 ? 0 : 1, Phase = s.Phase + 1 };
        }

        // 先唤醒、再处理饥饿。每日 06、12、18 点供餐。缺粮每半小时重试，夜间推迟到起床。
        if (now == s.WakeAt) s = s with { WakeAt = long.MaxValue };
        if (now == s.MealAt)
        {
            if (s.Food == 0)
                s = s with { Misses = s.Misses + 1, MealAt = now + 30 * Minute };
            else
            {
                long midnight = now - now % TimeSpan.TicksPerDay;
                long next = now - midnight < 12 * Hour ? 12 : now - midnight < 18 * Hour ? 18 : 30;
                s = s with { Food = s.Food - 1, Meals = s.Meals + 1, MealAt = midnight + next * Hour };
            }
        }

        if (now == s.SleepAt)
        {
            long wake = now + 8 * Hour;
            s = s with
            {
                Sleeps = s.Sleeps + 1, SleepAt = now + TimeSpan.TicksPerDay, WakeAt = wake,
                MealAt = Math.Max(s.MealAt, wake), RestAt = wake + 4 * Hour
            };
        }
        else if (now == s.RestAt)
            s = s with { Rests = s.Rests + 1, RestAt = now + 4 * Hour, WakeAt = now + 10 * Minute };

        Apply(ctx, s);
    }

    private void Apply(PluginTransactionContext ctx, RoutineState s)
    {
        ctx.States.Set(_state, s);
        ctx.Invoke(new("agenda.limit"), new { rate = s.Rate, awake = s.WakeAt == long.MaxValue });
    }

    [Transaction("treat", Description = "按实际报告安排观察时长。")]
    [Export]
    private void Treat(PluginTransactionContext ctx, [Description("是否延长观察")] bool extended)
    {
        var state = ctx.States.Get(_state);
        if (state.Phase != 3) ctx.Reject("CARE", "无需重复处理报告。");
        ctx.States.Set(_state, state with { Phase = 4 });
        ctx.Schedule("recover", ctx.Now + TimeSpan.FromMinutes(extended ? 120 : 30));
    }

    [Transaction("recover", Modes = Access.Schedule)]
    private void Recover(PluginTransactionContext ctx)
    {
        Apply(ctx, ctx.States.Get(_state) with { Phase = 5, Rate = 2 });
        ctx.Invoke(new("mind.notice"), new { target = "desk", evidence = "已恢复，是否重新写作", version = 2L });
    }

    [Transaction("restock", Modes = Access.Execute, Description = "补充一份食物。", Consumable = false)]
    [Export]
    private void Restock(PluginTransactionContext ctx)
    {
        var s = ctx.States.Get(_state);
        ctx.States.Set(_state, s with { Food = checked(s.Food + 1) });
    }

    [Query("inspect", Description = "检查自主行为触发时刻和次数。")]
    [Export]
    private RoutineState Inspect(PluginQueryContext ctx) => ctx.States.Get(_state);
}
