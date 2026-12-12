// ============================================================================
// 模块分层：Domain / Plugin - LC 边缘人格（Avls.LifeEdges）
// 文件职责：把稳定角色卡、逐渐减轻的压力、协作信任和饮水习惯分开，只有亲历可以触发适应。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.LifeModel;

namespace Avls.LifeEdges;

/// <summary>角色卡不可变，短期压力会恢复，信任与习惯跨日保留。两人场景中信任指唯一同伴。</summary>
/// <param name="people">从主体名到初始人格的映射，在插件构造时冻结。</param>
/// <param name="start">初始逻辑时刻。</param>
[Plugin("persona")]
public sealed partial class PersonalityPlugin(IReadOnlyDictionary<string, Personality> people, TimeSpan start) : IAvlsPlugin
{
    // 保存压力的基准点而非每步扣除，分段推进和在中途多次查询的结果相同。
    private sealed record Mood(Personality Self, long At)
    {
        internal Personality AtTime(long now) => Self with
        {
            Stress = (int)Math.Max(0, Self.Stress - (now - At) / (4 * TimeSpan.TicksPerMinute))
        };

        internal Mood React(Observation view)
        {
            var current = AtTime(view.At);
            string kind = view.Signal.Kind;
            int stress = kind switch
            {
                "mistake" => 4 + current.Card.Traits.Diligence / 10,
                "chill" or "ache" => 4 + current.Card.Traits.Sensitivity / 6,
                "miss" or "short" or "refused" or "gone" => 6,
                "paid" or "drink" or "borrow" => -6,
                "rested" or "relaxed" or "better" or "page" or "sighting" or "card" => -18,
                "viewcard" => -current.Card.Traits.Openness / 12,
                "slept" => -50,
                _ => 0
            };
            int trust = kind switch { "borrow" => 8,
                "received" => 12, "refused" => -3, _ => 0 };
            // 没有情绪变化的日常动作不能重置压力恢复计时器。
            var next = Self with
            {
                Stress = stress == 0 ? Self.Stress : Math.Clamp(current.Stress + stress, 0, 100),
                Trust = Math.Clamp(Self.Trust + trust, 0, 100),
                WaterHabit = Math.Min(100, Self.WaterHabit + (kind == "drink" ? 8 : 0))
            };
            return new(next, stress == 0 ? At : view.At);
        }
    }

    private readonly Dictionary<string, StateRef<Mood>> _profiles = people.ToDictionary(
        p => p.Key, p => StateRef.Define(p.Key, new Mood(p.Value, start.Ticks)));

    /// <summary>为每人注册单独状态，仅授予核心读取和回应感知的权限。</summary>
    /// <param name="builder">本次装配的声明入口。</param>
    public void Configure(PluginBuilder builder)
    {
        foreach (var state in _profiles.Values) builder.RegisterState(state);
        builder.Grant("self", "life", Access.Query);
        builder.Grant("self", "audit", Access.Query);
        builder.Grant("react", "life", Access.Invoke);
    }

    [Query("self", Description = "读取此刻的人格与心境。"), Export]
    private Personality Self(PluginQueryContext ctx, [Description("当事人")] string actor) =>
        ctx.States.Get(_profiles[actor]).AtTime(ctx.Now.Ticks);

    [Transaction("react", Description = "根据一次本人感知调整短期压力和长期习惯。"), Export]
    private void React(PluginTransactionContext ctx, [Description("当事人")] string actor,
        [Description("新近注意到的事情")] Observation view)
    {
        var state = _profiles[actor];
        ctx.States.Set(state, ctx.States.Get(state).React(view));
    }
}
