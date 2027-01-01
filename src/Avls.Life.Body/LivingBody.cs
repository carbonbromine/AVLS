// ============================================================================
// 模块分层：Domain / Body（Avls.Life.Body）
// 文件职责：绑定外界物理投影、摄入和睡眠，只向 Mind 发送实际感受与可考虑的做法。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Activity;
using Avls.Life.Mind;
using Avls.Life.Participation;

namespace Avls.Life.Body;

public sealed partial class BodyPlugin
{
    private readonly bool _living;
    private readonly bool _encounters;
    // 只公开此刻能否当面交流，不允许公共协调者读取身体状态或主观体验。
    private readonly StateRef<bool> _awake = StateRef.Define("awake", true);
    private readonly StateRef<Physiology> _physiology = StateRef.Define<Physiology>("physiology",
        new(0, 0, 0, 0, 0, 0, 0, 0));
    private readonly StateRef<string> _sensation = StateRef.Define("sensation", "");

    /// <summary>启用连续生理演化。水分、能量和睡眠压力直接由初始条件给出。</summary>
    /// <param name="location">与世界相同的起点。</param>
    /// <param name="initial">可用储备与已累积负担。</param>
    /// <param name="encounters">是否向现场交互提供清醒证明。</param>
    /// <param name="initialGrams">世界给出的真实期初负重，单位克。</param>
    public BodyPlugin(string location, BodySeed initial, bool encounters = false, int initialGrams = 0)
    {
        if (initialGrams is < 0 or > 50000) throw new ArgumentOutOfRangeException(nameof(initialGrams));
        _living = true;
        _encounters = encounters;
        var state = Metabolism.Initial(initial);
        _physiology = StateRef.Define("physiology", state);
        _vitals = StateRef.Define("vitals", new Vitals(0, 0, 0));
        _capacity = StateRef.Define("capacity", Metabolism.Project(state, true, location, initialGrams));
    }

    /// <summary>按当前装配选择体感契约。新版不用单项缓解分数替代真实生理量。</summary>
    /// <value>允许短休与入睡的自然语言机会。</value>
    public SensePort Feeling => _living
        ? new("body", "feeling", 100, ["rest", "sleep"], UntilReplaced: true, AllowsTone: true, AllowsDuration: true)
        : Port;

    /// <summary>短休必须持续参与，入睡动作只负责切换清醒状态，恢复在后续真实时间内发生。</summary>
    /// <value>由 Activity 检查起始时的清醒条件。</value>
    public ActionBinding[] Actions => _living ? [RestAction,
        ActionBinding.For<TargetInput, EffectResult>(new("sleep", "body.sleep", [new("lie", 0, 0, Awake: true)],
            [new("Done", Effect.Done), new("Declined", Effect.Choose)], TargetField: "target"))] : [RestAction];

    private void RegisterPhysiology(PluginBuilder b)
    {
        if (_encounters)
        {
            b.GrantRead(_awake, "encounters");
            b.Constraint(c =>
            {
                if (c.States.Get(_awake) != c.States.Get(_capacity).Awake)
                    throw new InvalidOperationException("在场清醒证明与身体能力不符。");
            });
        }
        b.RequireState<int>("world.climate");
        b.RequireState<int>("world.grams");
        b.RequireState<bool>("world.quiet");
        b.RequireState<int>("lc.activity.workload");
        b.Grant("intake", "world", Access.Invoke);
        b.Grant("sleep", "lc.activity", Access.Invoke);
        b.Grant("physiology", "director", Access.Query);
    }

    private static bool Resting(ReadStates states) =>
        states.Get<GrantView>("lc.activity.alloc_body").Items.Length != 0;

    private static Metabolism.Rates Rates(ReadStates states, Vitals v) => Metabolism.Flow(
        states.Get<int>("world.climate"), states.Get<int>("world.grams"), states.Get<bool>("world.quiet"),
        states.Get<int>("lc.activity.workload"), v.SleepLeft > 0, Resting(states));

    private Capacity Ability(ReadStates states) => Metabolism.Project(states.Get(_physiology),
        states.Get(_vitals).SleepLeft == 0, states.Get<string>("world.here"), states.Get<int>("world.grams"));

    private bool CanRest(ReadStates states) => states.Get(_vitals).SleepLeft == 0 &&
        Metabolism.Fatigue(states.Get(_physiology)) > 0;

    [Query("physiology", Description = "调度侧核查身体储备与实际投入"), Export]
    private BodyView InspectBody(PluginQueryContext ctx) => new(ctx.States.Get(_physiology),
        ctx.States.Get(_capacity), ctx.States.Get<int>("lc.activity.workload"), Resting(ctx.States));

    [Transaction("intake", Description = "只接收世界已经核验的一份成分"), Export]
    private bool Intake(PluginTransactionContext ctx, [Description("本份水分")] int water,
        [Description("本份能量")] int energy)
    {
        var p = ctx.States.Get(_physiology);
        if (water is < 0 or > 450 || energy is < 0 or > 450 || water + energy is < 1 or > 450 ||
            !Ability(ctx.States).Swallow) return false;
        ctx.States.Set(_physiology, p with
        {
            PendingWater = p.PendingWater + water * Minute,
            PendingEnergy = p.PendingEnergy + energy * Minute,
            IngestedWater = checked(p.IngestedWater + water),
            IngestedEnergy = checked(p.IngestedEnergy + energy)
        });
        if (water > 0) ctx.States.Set(_vitals, ctx.States.Get(_vitals) with { Dry = 0 });
        PublishBody(ctx);
        return true;
    }

    [Transaction("sleep", Description = "在困倦时主动入睡"), Export]
    private EffectResult Sleep(PluginTransactionContext ctx, [Description("自身")] string target,
        [Description("本次尝试")] long operationKey)
    {
        if (target != "self" || operationKey <= 0 || !CanRest(ctx.States) ||
            Metabolism.Fatigue(ctx.States.Get(_physiology)) < 2) return EffectResult.Declined;
        FallAsleep(ctx);
        PublishBody(ctx);
        return EffectResult.Done;
    }

    // 主动入睡与过度疲倦进入同一种睡眠状态。期间仍会消耗水和能量，安静程度决定恢复速度。
    private void FallAsleep(PluginTransactionContext ctx)
    {
        long pressure = ctx.States.Get(_physiology).Pressure;
        ctx.States.Set(_vitals, ctx.States.Get(_vitals) with { SleepLeft = pressure / 3, AwakeTime = 0 });
    }

    private void PublishBody(PluginTransactionContext ctx)
    {
        var ability = Ability(ctx.States);
        bool first = ctx.States.Get(_version) == 0;
        if (first || ctx.States.Get(_capacity) != ability)
        {
            ctx.States.Set(_capacity, ability);
            if (_encounters) ctx.States.Set(_awake, ability.Awake);
            ctx.Invoke(new("lc.activity.rebalance"));
            ctx.Invoke(new("lc.mind.attention_span"), new { width = !ability.Awake ? 0 : ability.Points < 50 ? 2 : 4 });
        }
        // 睡眠期间只维护真值，醒来重发当时体感。没有消化、冷热或疲劳档位变化时不制造新刺激。
        if (!ability.Awake)
        {
            ctx.States.Set(_sensation, "");
            return;
        }
        var p = ctx.States.Get(_physiology);
        int thirst = Metabolism.Thirst(p), hunger = Metabolism.Hunger(p);
        int tired = Metabolism.Fatigue(p), strain = Metabolism.Discomfort(p);
        string drink = thirst switch { 2 => "渴得很难受。", 1 => "有些口渴。", _ => "不渴。" };
        string food = hunger switch { 2 => "饿得发虚。", 1 => "肚子有些饿。", _ => "现在不饿。" };
        string rest = tired switch { >= 4 => "困得快睁不开眼了。", 3 => "很疲倦。", 2 => "有些困了。",
            1 => "有点累。", _ => "精神还行。" };
        string temperature = strain switch { 2 => "冷热让我很不舒服。", 1 => "身上还有些不适。", _ => "" };
        string digestion = Metabolism.Full(p) ? "胃很撑，暂时咽不下了。" :
            (p.PendingWater > 0 ? "刚补过水。" : "") + (p.PendingEnergy > 0 ? "刚吃过东西，还在消化。" : "");
        string text = drink + food + rest + temperature + digestion;
        if (ctx.States.Get(_sensation) == text) return;
        ctx.States.Set(_sensation, text);
        int distress = Math.Max(Math.Max(thirst, hunger) switch { 2 => 95, 1 => 65, _ => 0 },
            Math.Max(tired * 23, strain * 40));
        if (Metabolism.Full(p)) distress = Math.Max(60, distress);
        List<Possibility> actions = [];
        if (tired > 0) actions.Add(new("rest", "self", "休息一会儿", Estimate: new(null, 10 * Minute)));
        if (tired >= 2) actions.Add(new("sleep", "self", "躺下睡一觉", Estimate: new(null, p.Pressure / 3)));
        long version = checked(ctx.States.Get(_version) + 1);
        ctx.States.Set(_version, version);
        ctx.Convey(new("feeling", version, text, Math.Max(15, distress), Perception.UntilChanged, [.. actions], -distress));
    }

    private void ValidateBody(TransitionContext ctx)
    {
        var state = ctx.Current.Get(_physiology);
        var prior = ctx.Before.Get(_physiology);
        var v = ctx.Current.Get(_vitals);
        // 离散动作只能往待吸收区增加一份。即使在睡醒、换地点或工作收尾同刻，也不能直接补储备。
        var elapsed = ctx.Duration > TimeSpan.Zero
            ? Metabolism.Evolve(prior, Rates(ctx.Before, ctx.Before.Get(_vitals)), ctx.Duration.Ticks) : prior;
        long water = state.IngestedWater - prior.IngestedWater, energy = state.IngestedEnergy - prior.IngestedEnergy;
        if (water is < 0 or > 450 || energy is < 0 or > 450 || water + energy > 450 ||
            state.Water != elapsed.Water || state.Energy != elapsed.Energy || state.Pressure != elapsed.Pressure ||
            state.Strain != elapsed.Strain || state.PendingWater != elapsed.PendingWater + water * Minute ||
            state.PendingEnergy != elapsed.PendingEnergy + energy * Minute)
            throw new InvalidOperationException("摄入与区间实际吸收量不一致。");
        if (state.Water is < 0 or > Metabolism.Max || state.Energy is < 0 or > Metabolism.Max ||
            state.Pressure is < 0 or > Metabolism.Max || state.Strain is < 0 or > Metabolism.Max ||
            state.PendingWater < 0 || state.PendingEnergy < 0 || state.PendingWater + state.PendingEnergy > 2 * Metabolism.Meal ||
            v.SleepLeft < 0 || v.Dry < 0 || v.AwakeTime < 0 || v.SleepLeft > 0 && v.AwakeTime != 0 ||
            state.Pressure == Metabolism.Max && v.SleepLeft == 0 || ctx.Current.Get(_capacity) != Ability(ctx.Current))
            throw new InvalidOperationException("生理状态、摄入或执行能力不一致。");
    }
}
