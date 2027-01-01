// ============================================================================
// 模块分层：Domain / Body（Avls.Life.Body）
// 文件职责：只拥有体感、清醒和执行容量，用精确逻辑阈值控制注意并通知 Activity 重算。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind;
using Avls.Life.Participation;

namespace Avls.Life.Body;

/// <summary>调度侧可核对的生理计时量，模型只能看到发生变化的感受。</summary>
/// <param name="Dry">距上次摄入水分的逻辑刻度，旧档最多九十分钟。</param>
/// <param name="AwakeTime">累计清醒刻度，旧档最多四小时。</param>
/// <param name="SleepLeft">当前睡眠剩余刻度，零表示清醒。</param>
public sealed record Vitals(long Dry, long AwakeTime, long SleepLeft);

/// <summary>按实际环境、活动和摄入演化的模拟身体，兼任 Activity 容量所有者。</summary>
/// <remarks>阈值只表达虚拟世界规则。位置由世界维护，此处仅在同根投影到容量。</remarks>
[Plugin("body")]
public sealed partial class BodyPlugin : IAvlsPlugin
{
    private const long Minute = TimeSpan.TicksPerMinute;
    private readonly StateRef<Vitals> _vitals;
    private readonly StateRef<Capacity> _capacity;
    private readonly StateRef<long> _version = StateRef.Define("version", 0L);
    private readonly ParticipationClock _rest = new("body", interruptible: true);

    /// <summary>建立与世界初始位置一致的容量。</summary>
    /// <param name="location">世界提供的初始地点。</param>
    /// <param name="dryMinutes">初始饮水间隔，零至九十分钟。</param>
    /// <param name="awakeMinutes">初始清醒时长，零至二百三十九分钟。</param>
    /// <exception cref="ArgumentOutOfRangeException">初始时间超出模拟区间。</exception>
    public BodyPlugin(string location, int dryMinutes = 0, int awakeMinutes = 0)
    {
        if (dryMinutes is < 0 or > 90) throw new ArgumentOutOfRangeException(nameof(dryMinutes));
        if (awakeMinutes is < 0 or >= 240) throw new ArgumentOutOfRangeException(nameof(awakeMinutes));
        var initial = new Vitals(dryMinutes * Minute, awakeMinutes * Minute, 0);
        _vitals = StateRef.Define("vitals", initial);
        _capacity = StateRef.Define("capacity", Project(initial, location));
    }

    /// <summary>体感线路仅允许提出休息意向。</summary>
    /// <value>每次返回独立配置。</value>
    public static SensePort Port => new("body", "feeling", 100, ["rest"], AllowsTone: true, Metric: "tired");

    /// <summary>自主短休须有实际持续投入。</summary>
    /// <value>不要求手和屏幕，但须清醒。</value>
    public ActionBinding RestAction => _rest.Bind("rest", "body.rest", new("quiet", 0, 0, Awake: true));

    /// <summary>只授权世界同步饮水和位置。真实强度仅 Activity 可读。</summary>
    /// <param name="b">身体的声明表。</param>
    public void Configure(PluginBuilder b)
    {
        _rest.Register(b);
        b.RequireMind();
        b.RequireCommand("lc.mind.attention_span");
        b.RequireCommand("lc.activity.rebalance");
        b.RequireState<string>("world.here");
        b.GrantRead(_capacity, "lc.activity");
        b.Grant("feel", "director", Access.Execute);
        b.Grant("check", "director", Access.Query);
        if (_living) RegisterPhysiology(b);
        else b.Grant("hydrate", "world", Access.Invoke);
        b.Grant("locate", "world", Access.Invoke);
        b.Grant("rest", "lc.activity", Access.Invoke);
        b.Predict(Predict);
        b.EvolveFromBefore(Evolve);
        b.ValidateTransition(c =>
        {
            if (_living)
            {
                ValidateBody(c);
                return;
            }
            var current = c.Current.Get(_vitals);
            var expected = Project(current, c.Current.Get<string>("world.here"));
            if (expected != c.Current.Get(_capacity) || current.SleepLeft < 0 || current.Dry is < 0 or > 90 * Minute)
                throw new InvalidOperationException("身体容量与生理或位置不一致。");
        });
    }

    private static Capacity Project(Vitals v, string location)
    {
        bool awake = v.SleepLeft == 0;
        int points = awake ? 100 - (v.Dry >= 90 * Minute ? 40 : 0) - (v.AwakeTime >= 120 * Minute ? 35 : 0) : 0;
        return new(points, awake, awake, awake, awake, awake, location);
    }

    // 只在下一个感受、容量或清醒状态的切换点切段。一次长推进与逐秒推进应命中相同边界。
    private IEnumerable<Prediction> Predict(PluginReadContext ctx, TimeSpan horizon)
    {
        var v = ctx.States.Get(_vitals);
        if (_living)
        {
            long dt = Metabolism.Next(ctx.States.Get(_physiology), Rates(ctx.States, v), v.SleepLeft);
            if (dt <= horizon.Ticks - ctx.Now.Ticks)
                yield return new(ctx.Now + TimeSpan.FromTicks(dt), "threshold");
            yield break;
        }
        long next = v.SleepLeft > 0 ? v.SleepLeft :
            (v.AwakeTime < 120 * Minute ? 120 : 240) * Minute - v.AwakeTime;
        if (v.Dry < 90 * Minute) next = Math.Min(next, (v.Dry < 45 * Minute ? 45 : 90) * Minute - v.Dry);
        if (next > 0 && next <= horizon.Ticks - ctx.Now.Ticks)
            yield return new(ctx.Now + TimeSpan.FromTicks(next), "threshold");
    }

    private void Evolve(IntervalContext ctx)
    {
        var v = ctx.Before.Get(_vitals);
        long dt = ctx.Duration.Ticks;
        if (_living)
        {
            ctx.Set(_physiology, Metabolism.Evolve(ctx.Before.Get(_physiology), Rates(ctx.Before, v), dt));
            ctx.Set(_vitals, new(checked(v.Dry + dt), v.SleepLeft > 0 ? 0 : checked(v.AwakeTime + dt),
                Math.Max(0, v.SleepLeft - dt)));
            return;
        }
        ctx.Set(_vitals, new(Math.Min(90 * Minute, v.Dry + dt), v.SleepLeft > 0 ? 0 : v.AwakeTime + dt,
            Math.Max(0, v.SleepLeft - dt)));
    }

    [Transaction("threshold", Modes = Access.Predict)]
    private void Threshold(PluginTransactionContext ctx)
    {
        if (_living)
        {
            if (ctx.States.Get(_physiology).Pressure >= Metabolism.Max) FallAsleep(ctx);
            PublishBody(ctx);
            return;
        }
        if (ctx.States.Get(_vitals).AwakeTime >= 240 * Minute)
            ctx.States.Set(_vitals, ctx.States.Get(_vitals) with { AwakeTime = 0, SleepLeft = 30 * Minute });
        Publish(ctx);
    }

    [Transaction("feel", Modes = Access.Execute, Description = "首次感受自身状态"), Export]
    private void Feel(PluginTransactionContext ctx)
    {
        if (ctx.States.Get(_version) == 0) Publish(ctx);
    }

    [Transaction("hydrate", Description = "饮水实际发生后解除口渴"), Export]
    private void Hydrate(PluginTransactionContext ctx)
    {
        ctx.States.Set(_vitals, ctx.States.Get(_vitals) with { Dry = 0 });
        Publish(ctx);
    }

    [Transaction("locate", Description = "同步世界位置到动作容量"), Export]
    private void Locate(PluginTransactionContext ctx)
    {
        if (_living)
        {
            PublishBody(ctx);
            return;
        }
        ctx.States.Set(_capacity, Project(ctx.States.Get(_vitals), ctx.States.Get<string>("world.here")));
        ctx.Invoke(new("lc.activity.rebalance"));
    }

    [Transaction("rest", Description = "开始一次主动短休"), Export]
    private EffectResult Rest(PluginTransactionContext ctx, [Description("需要调养的自身")] string target,
        [Description("本次尝试键")] long operationKey) =>
        target == "self" && (_living ? CanRest(ctx.States) : ctx.States.Get(_vitals).AwakeTime >= 120 * Minute)
            ? _rest.Begin(ctx, target, operationKey, TimeSpan.FromMinutes(10)) : EffectResult.Declined;

    [Transaction("interrupt", Description = "仅由活动控制者按原尝试结束未完成的参与"), Export]
    private bool Interrupt(PluginTransactionContext ctx, [Description("原会话号")] string sessionId,
        [Description("已发放的尝试键")] long operationKey) => _rest.Interrupt(ctx, sessionId, operationKey);

    [Transaction("finish", Modes = Access.Predict)]
    private void Finish(PluginTransactionContext ctx) => _rest.Finish(ctx, (target, key, effort) =>
    {
        // 新版按真正获配的区间恢复，收尾时不能再发放整段收益。
        if (_living) return true;
        var v = ctx.States.Get(_vitals);
        ctx.States.Set(_vitals, v with { AwakeTime = Math.Max(0, v.AwakeTime - 90 * Minute) });
        // 只告诉本人是否仍然感到累。清醒计时和容量继续由身体独占。
        Publish(ctx, new(key, "rest", target, v.AwakeTime >= 120 * Minute ? 1 : 0, effort));
        return true;
    });

    [Query("check", Description = "核查身体计时量"), Export]
    private Vitals Check(PluginQueryContext ctx) => ctx.States.Get(_vitals);

    private void Publish(PluginTransactionContext ctx, PersonalChange? change = null)
    {
        if (_living)
        {
            PublishBody(ctx);
            return;
        }
        // 1. 先更改执行能力和注意宽度，不能等角色察觉后才失去操作能力。
        var v = ctx.States.Get(_vitals);
        var cap = Project(v, ctx.States.Get<string>("world.here"));
        ctx.States.Set(_capacity, cap);
        ctx.Invoke(new("lc.activity.rebalance"));
        ctx.Invoke(new("lc.mind.attention_span"), new { width = !cap.Awake ? 0 : cap.Points < 50 ? 2 : 4 });
        // 2. 主观投影只带能感知的档位，不传内部计时值。睡眠中不开放观察，醒来时再生成当时的感受。
        long version = checked(ctx.States.Get(_version) + 1);
        ctx.States.Set(_version, version);
        bool tired = v.AwakeTime >= 120 * Minute;
        string thirst = v.Dry >= 90 * Minute ? "嗓子干得很难受。" : v.Dry >= 45 * Minute ? "有些口渴。" : "现在不渴。";
        int weight = v.Dry >= 90 * Minute ? 95 : tired ? 75 : v.Dry >= 45 * Minute ? 65 : 15;
        // 只表达已经能感到的不适档位。身体没有角色的动机表，也不规定要怎样应对。
        int tone = v.Dry >= 90 * Minute ? -95 : tired ? -70 : v.Dry >= 45 * Minute ? -55 : 0;
        ctx.Convey(new("feeling", version, thirst + (tired ? "我已经很累了。" : "精神还行。"),
            weight, TimeSpan.TicksPerDay, tired ? [new("rest", "self", "休息一会儿",
                Estimate: new(-1, 10 * Minute))] : [], tone, new("tired", tired ? 1 : 0, change)));
    }
}
