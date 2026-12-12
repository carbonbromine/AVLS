// ============================================================================
// 模块分层：Domain / Plugin - LC 身体与需要（Avls.LifeEdges）
// 文件职责：在实际时间区间内消耗水分，预测口渴、饥饿与睡意，统一对外提供身体能力和生活动作。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.LifeModel;

namespace Avls.LifeEdges;

/// <summary>起始的日常需要。时间量均相对开局，水分以无负担时能维持的分钟数计。</summary>
/// <param name="Actor">主体名。</param>
/// <param name="WaterMinutes">饮水余量。</param>
/// <param name="MealMinutes">预计多久后感到饥饿。</param>
/// <param name="SleepMinutes">预计多久后困倦。</param>
/// <param name="Debt">睡眠不足带来的初始能力损失。</param>
public sealed record BodyStart(string Actor, int WaterMinutes, int MealMinutes, int SleepMinutes, int Debt);

/// <summary>身体状态的唯一写入者。时间模型为虚构参数，只用于人生模拟。</summary>
/// <remarks>水分用整数结算，阈值取首次满足条件的逻辑刻度。新负担只影响之后的区间。</remarks>
/// <param name="people">人物初始需要。</param>
/// <param name="start">初始逻辑时刻。</param>
[Plugin("body")]
public sealed partial class BodyPlugin(IEnumerable<BodyStart> people, TimeSpan start) : IAvlsPlugin
{
    private const long Minute = TimeSpan.TicksPerMinute;
    private sealed record Body(long Water, int Dry, long MealAt, long SleepAt, int Debt, int Strain, bool Warm, long Cause)
    {
        // 每刻消耗的整数单位。口渴只提醒两次，之后持续影响能力，直到真实饮水。
        internal int Rate() => 100 + Strain / 2;
        internal long Next(long now) => Math.Min(Math.Min(MealAt, SleepAt),
            Dry == 2 ? long.MaxValue : checked(now + (Water + Rate() - 1) / Rate()));

        internal Capacity Available()
        {
            int penalty = Debt + Dry * 5 + (MealAt == long.MaxValue ? 8 : 0) + (SleepAt == long.MaxValue ? 18 : 0);
            int discomfort = Warm && Strain >= 50 ? 6 : 0;
            return new(Math.Clamp(100 - penalty - Strain / 2 + discomfort, 0, 100),
                Math.Clamp(100 - penalty / 2 - Strain * 4 / 5, 0, 100), Cause);
        }
    }

    private readonly Dictionary<string, StateRef<Body>> _states = people.ToDictionary(p => p.Actor,
        p => StateRef.Define(p.Actor, new Body(p.WaterMinutes * 100 * Minute, 0,
            start.Ticks + p.MealMinutes * Minute, start.Ticks + p.SleepMinutes * Minute, p.Debt, 0, false, 0)));

    /// <summary>安装阈值、连续消耗、受限的负担和补充入口。</summary>
    /// <param name="builder">当前插件装配器。</param>
    public void Configure(PluginBuilder builder)
    {
        foreach (var state in _states.Values) builder.RegisterState(state);
        builder.Grant("strain", "illness", Access.Invoke);
        builder.Grant("satisfy", "world", Access.Invoke);
        builder.Grant("capacity", "life", Access.Query);
        builder.Grant("capacity", "audit", Access.Query);
        builder.Grant("offer", "life", Access.Query);
        builder.Grant("finish", "life", Access.Invoke);
        builder.Require("world");
        builder.Require("life");
        builder.RequireCommand<Evidence, long>("trace.add");
        builder.Predict(Predict);
        builder.EvolveFromBefore(ctx =>
        {
            foreach (var state in _states.Values)
            {
                var b = ctx.Before.Get(state);
                if (b.Water > 0)
                    ctx.Set(state, b with { Water = Math.Max(0, b.Water - checked(ctx.Duration.Ticks * b.Rate())) });
            }
        });
    }

    private IEnumerable<Prediction> Predict(PluginReadContext ctx, TimeSpan horizon)
    {
        foreach (var (actor, state) in _states)
        {
            long due = ctx.States.Get(state).Next(ctx.Now.Ticks);
            if (due != long.MaxValue && due <= horizon.Ticks)
                yield return new(TimeSpan.FromTicks(due), "need", new { actor });
        }
    }

    [Transaction("need", Modes = Access.Predict)]
    private void Need(PluginTransactionContext ctx, string actor)
    {
        var b = ctx.States.Get(_states[actor]);
        // 多种需要可能同时到达。逐一置位，每种只消耗一次，已经饥饿时不再每分钟发信号。
        if (b.Water == 0 && b.Dry < 2)
        {
            b = b with { Dry = b.Dry + 1, Water = b.Dry == 0 ? 25 * 100 * Minute : 0 };
            b = Report(ctx, actor, b, $"水分余量耗尽，第 {b.Dry} 次提示，消耗速率 {b.Rate()}",
                new("dry", b.Dry == 1 ? 38 : 72, Topic: "hydrate"));
        }
        if (b.MealAt <= ctx.Now.Ticks)
            b = Report(ctx, actor, b with { MealAt = long.MaxValue }, "距离上次进食已达到饥饿阈值",
                new("hungry", 74, Topic: "food"));
        if (b.SleepAt <= ctx.Now.Ticks)
            Report(ctx, actor, b with { SleepAt = long.MaxValue }, "连续清醒已达到睡意阈值",
                new("tired", 84, Topic: "sleep"));
    }

    // 先保存能力，再提供可能被忽略的感觉。日志编号只用于追因，人物得到的信号中没有私有数值。
    private Body Report(PluginTransactionContext ctx, string actor, Body b, string change, Signal? signal, long source = 0)
    {
        var ability = b.Available();
        long cause = ctx.Invoke<long>("trace.add", new Evidence(actor, "capacity",
            $"{change}，专注 {ability.Focus}，稳定 {ability.Stability}", [b.Cause, source]));
        var next = b with { Cause = cause };
        ctx.States.Set(_states[actor], next);
        if (signal is not null) ctx.Invoke("life.stimulate", new { actor, signal, cause });
        return next;
    }

    [Transaction("strain", Description = "更新疾病造成的负担，感受受衣物影响。"), Export]
    private void Strain(PluginTransactionContext ctx, [Description("当事人")] string actor,
        [Description("新负担")] int level, [Description("变化依据")] long cause)
    {
        var b = ctx.States.Get(_states[actor]);
        Signal? signal = level switch
        {
            >= 75 when b.Strain < 75 => new("ache", b.Warm ? 74 : 92, Topic: "health"),
            >= 55 when b.Strain < 55 => new("chill", b.Warm ? 56 : 76, Topic: "health"),
            < 55 when b.Strain >= 55 => new("better", 60, Topic: "health"),
            _ => null
        };
        Report(ctx, actor, b with { Strain = level }, $"身体负担 {b.Strain} → {level}", signal, cause);
    }

    [Transaction("satisfy", Description = "由已结算的实物或场所服务引起状态变化。"), Export]
    private long Satisfy(PluginTransactionContext ctx, [Description("使用者")] string actor,
        [Description("已兑现的用途")] string purpose, [Description("使用依据")] long cause)
    {
        var b = ctx.States.Get(_states[actor]);
        var next = purpose switch
        {
            "hydrate" => b with { Water = 145 * 100 * Minute, Dry = 0 },
            "food" => b with { MealAt = ctx.Now.Ticks + 330 * Minute },
            "warm" => b with { Warm = true },
            "remove" => b with { Warm = false },
            _ => throw new InvalidOperationException("未登记这种身体效果。")
        };
        return Report(ctx, actor, next, $"落实 {purpose} 效果", null, cause).Cause;
    }

    [Query("capacity", Description = "读取当前可用能力，不返回病因。"), Export]
    private Capacity CapacityOf(PluginQueryContext ctx, [Description("能力所属者")] string actor) =>
        ctx.States.Get(_states[actor]).Available();

    [Query("offer", Description = "可行的短休、等待以及夜间在家睡眠。"), Export]
    private Offer[] Offer(PluginQueryContext ctx, [Description("当事人")] string actor)
    {
        bool home = ctx.Query<string>("world.place", new ActorRef(actor)) == "home";
        List<Offer> choices = [new(new("rest"), home ? "在家休息" : "短休", home ? 45 : 25, "rest",
            Mode: ActivityMode.Relaxed), new(new("wait"), "等一会儿", 5, "wait")];
        if ((ctx.Now.Hours >= 21 || ctx.Now.Hours < 6) && home)
            choices.Add(new(new("sleep"), "在家睡到早上", (7 - ctx.Now.Hours + 24) % 24 * 60 - ctx.Now.Minutes,
                "sleep", Mode: ActivityMode.Asleep));
        return choices.ToArray();
    }

    [Transaction("finish", Description = "真实休息完成后减轻困倦。"), Export]
    private Outcome Finish(PluginTransactionContext ctx, [Description("当事人")] string actor,
        [Description("已批准动作")] Act act, [Description("开始凭据")] long start)
    {
        var b = ctx.States.Get(_states[actor]);
        if (act.Verb == "wait") return new(start, [new("wait", 30)]);
        bool sleep = act.Verb == "sleep";
        if (sleep && ctx.Query<string>("world.place", new ActorRef(actor)) != "home")
            return new(start, [new("unavailable", 55)]);
        var next = sleep ? b with { Debt = 0, SleepAt = ctx.Now.Ticks + 15 * TimeSpan.TicksPerHour }
            : b with { Debt = Math.Max(0, b.Debt - 3) };
        long cause = Report(ctx, actor, next, sleep ? "睡醒" : "短休结束", null, start).Cause;
        if (!sleep) return new(cause, [new("rested", 34, Topic: "rest")]);

        // 睡着时可能错过感觉。醒来重新感受尚未解除的需要，不编造夜间起床喝水或进食的经历。
        List<Signal> signals = [new("slept", 48, Topic: "sleep")];
        if (b.Dry > 0) signals.Add(new("dry", 68, Topic: "hydrate"));
        if (b.MealAt == long.MaxValue) signals.Add(new("hungry", 74, Topic: "food"));
        if (b.Strain >= 75) signals.Add(new("ache", b.Warm ? 74 : 92, Topic: "health"));
        else if (b.Strain >= 55) signals.Add(new("chill", b.Warm ? 56 : 76, Topic: "health"));
        return new(cause, signals.ToArray());
    }
}
