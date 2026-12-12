// ============================================================================
// 模块分层：Domain / Plugin - 虚构病程（Avls.Activities）
// 文件职责：根据个人变化速率预测负担越界，只向身体投影影响。仪器读数只对使用实物的世界插件开放。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.LifeModel;

namespace Avls.Activities;

/// <summary>本次虚构病程的客观投影，专供测试与审计。</summary>
/// <param name="Level">当下实际模拟负担。</param>
/// <param name="Band">上一次投影给身体的能力分段。</param>
/// <param name="Next">下一个能力分段的逻辑刻度，空值表示不再变化。</param>
public sealed record CourseReport(int Level, int Band, long? Next);

/// <summary>用一段增长、一段恢复的曲线模拟急性不适。无工作、地点、症状台词或预定演出时间。</summary>
/// <remarks>速率、分段和读数均为虚构游戏参数，没有临床意义。零速率的健康对照不注册任何边界。</remarks>
/// <param name="rates">每人每小时增加的虚构负担点数。</param>
/// <param name="start">初态逻辑时间。</param>
[Plugin("illness")]
public sealed partial class IllnessPlugin(IReadOnlyDictionary<string, int> rates, TimeSpan start) : IAvlsPlugin
{
    private const long Hour = TimeSpan.TicksPerHour;
    private const int Peak = 90;
    private const int Recovery = 9;

    // 分段是能力或体感有明显变化的负担水平。恢复阶段只在跨越分段时通知身体。
    private static readonly int[] Bands = [0, 20, 40, 55, 75, Peak, 60, 30, 0];
    private sealed record Course(int Rate, long Onset, int Stage, long Cause)
    {
        private long Rising(int level) => checked(Onset + (level * Hour + Rate - 1) / Rate);

        internal long? Next()
        {
            if (Rate == 0 || Stage == Bands.Length - 1) return null;
            int level = Bands[Stage + 1];
            return Bands[Stage] < level ? Rising(level) : Rising(Peak) + (Peak - level) * Hour / Recovery;
        }

        internal int At(long now)
        {
            if (Rate == 0) return 0;
            long peakAt = Rising(Peak);
            if (now <= peakAt) return (int)((now - Onset) * Rate / Hour);
            if (now >= peakAt + Peak * Hour / Recovery) return 0;
            return Peak - (int)((now - peakAt) * Recovery / Hour);
        }
    }

    private readonly Dictionary<string, StateRef<Course>> _courses = rates.ToDictionary(x => x.Key,
        x => StateRef.Define(x.Key, new Course(x.Value, start.Ticks, 0, 0)));

    /// <summary>只接入身体、日志和仪器读取端。</summary>
    /// <param name="builder">本次声明器。</param>
    public void Configure(PluginBuilder builder)
    {
        foreach (var state in _courses.Values) builder.RegisterState(state);
        builder.Require("body");
        builder.RequireCommand<Evidence, long>("trace.add");
        builder.Grant("inspect", "audit", Access.Query);
        builder.Grant("read", "world", Access.Query);
        builder.Predict((ctx, horizon) => _courses.Select(x => (Actor: x.Key, At: ctx.States.Get(x.Value).Next()))
            .Where(x => x.At <= horizon.Ticks)
            .Select(x => new Prediction(TimeSpan.FromTicks(x.At.GetValueOrDefault()), "cross", new { x.Actor })));
    }

    [Transaction("cross", Modes = Access.Predict)]
    private void Cross(PluginTransactionContext ctx, string actor)
    {
        var state = _courses[actor];
        var current = ctx.States.Get(state);
        int level = Bands[current.Stage + 1];
        if (current.Next() != ctx.Now.Ticks || current.At(ctx.Now.Ticks) != level)
            throw new InvalidOperationException("病程预测与实际积分不一致。");

        long cause = ctx.Invoke<long>("trace.add", new Evidence(actor, "burden",
            $"虚构负担达到 {level}，每小时{(level > Bands[current.Stage] ? $"增长 {current.Rate}" : $"恢复 {Recovery}")}",
            [current.Cause]));
        ctx.States.Set(state, current with { Stage = current.Stage + 1, Cause = cause });
        ctx.Invoke("body.strain", new { actor, level, cause });
    }

    [Query("read", Description = "仅供已经兑现测量用途的设备读取当刻模拟值。"), Export]
    private Reading Read(PluginQueryContext ctx, [Description("测量对象")] string actor)
    {
        var course = ctx.States.Get(_courses[actor]);
        return new(365 + course.At(ctx.Now.Ticks) * 22 / 90, course.Cause);
    }

    [Query("inspect", Description = "核对私有变化曲线。"), Export]
    private CourseReport Inspect(PluginQueryContext ctx, [Description("核对的人物")] string actor)
    {
        var c = ctx.States.Get(_courses[actor]);
        return new(c.At(ctx.Now.Ticks), Bands[c.Stage], c.Next());
    }
}
