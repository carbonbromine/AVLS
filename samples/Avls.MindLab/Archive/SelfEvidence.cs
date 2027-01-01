// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：从真实尝试、接回和提取事件收集自我判断误差，拒绝把计划、未决状态或自述当作结果。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    private const string Completion = "Completion", TimedCompletion = "TimedCompletion",
        Overrun = "Overrun", RoundTrip = "RoundTrip", Lapse = "Lapse", Shortfall = "Shortfall";

    private sealed record Mirror(ReflectionMoment? Used);
    private readonly StateRef<Mirror> _mirror = StateRef.Define<Mirror>("mirror", new(null));
    private readonly StateRef<ReflectionSample[]> _evidence = StateRef.Define<ReflectionSample[]>("self_evidence", []);

    [Query("reflection", Description = "检验实际经历、最近一次已采纳的自我判断和原尝试预估"), Export]
    private ReflectionView ReadReflection(PluginQueryContext ctx)
    {
        long now = ctx.Now.Ticks;
        var samples = ActiveEvidence(ctx, now);
        return new(now, samples.Length, samples.TakeLast(6).ToArray(), ctx.States.Get(_mirror).Used,
            ctx.States.Get(_watch).Current?.Forecast);
    }

    private ReflectionSample[] ActiveEvidence(PluginReadContext ctx, long now) =>
        _profile.Reflection is { } rule ? ctx.States.Get(_evidence)
            .Where(e => now - e.At < rule.MemoryDays * TimeSpan.TicksPerDay).ToArray() : [];

    // 一般判断分开留十二个样本。收益按至多八个独立量纲各留六个，避免不同单位互相污染。重复搁置只保留第一次可核实的观察，避免一次犹豫支配整个人的自我认识。
    // 比较基线保留在原预测里，后续校准不会把反思产生的判断再当成未经调整的独立事实。
    private void Register(PluginTransactionContext ctx, ReflectionSample sample)
    {
        var active = ActiveEvidence(ctx, ctx.Now.Ticks);
        int limit = sample.Aspect == Shortfall ? 6 : 12;
        var prior = active.Where(e => e.Aspect == sample.Aspect && e.Yield?.Need == sample.Yield?.Need).ToArray();
        if (prior.Any(e => e.OperationKey == sample.OperationKey)) return;
        ctx.States.Set(_evidence, prior.Length < limit ? [.. active, sample] :
            [.. active.Where(e => e != prior[0]), sample]);
    }

    private void AcceptReflection(PluginTransactionContext ctx, Window w)
    {
        if (w.Reflection is { } reflection) ctx.States.Set(_mirror, new(reflection));
    }

    // 与路线估算使用同一套输入。未估时与已知时长的行动分开校准，避免把大量即刻完成的经验
    // 原封不动迁移给需要持续投入的承诺。做法学习仍只认识它自己实际的那些成败。
    private long? ExpectedEffort(Grounding item, Lesson? past, long now) =>
        PredictReturn(past?.Yield, item.Option.Estimate, now).Effort is > 0 and var known ? known : null;

    private int Temper(int raw) => Math.Clamp(raw + (_profile.Reflection?.Optimism ?? 0), 0, 100);

    private static int Calibrate(int baseline, long? effort, ReflectionMoment reflection) =>
        Math.Clamp(baseline + reflection.Adjustment(effort.HasValue ? TimedCompletion : Completion), 0, 100);

    private SelfForecast? ForecastSelf(PluginReadContext ctx, Grounding item, long key, long turn)
    {
        if (_profile.Reflection is null) return null;
        if (ctx.States.Get(_mirror).Used is not { Watching: false } reflection || reflection.Turn != turn)
            throw new InvalidOperationException("实际尝试缺少本人原决定的判断。");
        var state = ctx.States.Get(_inner).Intentions!;
        var past = FindLesson(state, item, reflection.At);
        long? effort = ExpectedEffort(item, past, reflection.At);
        int baseline = Temper(past is null ? 50 : Confidence(past, reflection.At));
        YieldComparison? yield = null;
        var valuation = ctx.States.Get(_valuation);
        if (valuation.Turn == turn &&
            valuation.Choices.SingleOrDefault(x => x.Phrase == item.Option.Phrase) is { Delta: { } amount } option &&
            valuation.Readings.Any(r => r.Need == option.Need && r.State == "Short") &&
            _criteria.Any(c => c.Rule.Need == option.Need && c.Direction * amount > 0))
            yield = new(option.Need, amount, option.BudgetedDelta ?? amount);
        return new(turn, key, reflection.Context, baseline, Calibrate(baseline, effort, reflection),
            effort, effort is null ? 0 : reflection.Reserve, yield);
    }

    // EndEngagement 已核对原键、动作以及中断意愿。这里不能从请求、口头承诺或技术性撤单学习。
    private void ReviewOutcome(PluginTransactionContext ctx, Engagement current, PersonalResult result)
    {
        if (current.Forecast is not { } f || !result.Attempted || result.Voluntary) return;
        long now = ctx.Now.Ticks;
        Register(ctx, new(f.Effort is null ? Completion : TimedCompletion, f.FromTurn, f.OperationKey,
            now, f.Context, f.Baseline, f.Confidence, result.Succeeded ? 100 : 0,
            result.Succeeded ? "Succeeded" : "Failed"));

        if (!result.Succeeded) return;
        var proof = ctx.States.Get(_inner).Pending?.Return;
        // 比较的是本人当时的预测，包括对旧经验的使用。没有原键变动时绝不能把缺失当作零回报。
        // 以原估计作分母，方向相反的两种目标均以正数表示未兑现的比例。先扩大再减，避免溢出。
        if (f.Yield is { } value && proof is not null)
        {
            int Gap(long amount) => (int)Int128.Clamp(((Int128)value.Expected - amount) * 100 / value.Expected, -100, 100);
            Register(ctx, new(Shortfall, f.FromTurn, f.OperationKey, now, f.Context, 0,
                Gap(value.Budgeted), Gap(proof.Delta), "Settled", Yield: value with { Actual = proof.Delta }));
        }
        if (f.Effort is not { } expected) return;
        long away = current.Returned?.Away ?? 0;
        long? measured = proof?.Change.EffortTicks;
        // 有个人计量时只加亲自搁下的间隔。无计量时，前台时长恰好与原估计闭合才可解释离开成本。
        // 资源空档、外部推迟核对或未报告的实际耗时，不能擅自归因为自己分心。
        if (measured is null && now - current.Started - away != expected) return;
        long spent = measured ?? expected;
        var excess = ((Int128)spent + away - expected) * 100 / expected;
        int observed = (int)Int128.Clamp(excess, -100, 100);
        Register(ctx, new(Overrun, f.FromTurn, f.OperationKey, now, f.Context, 0, f.Reserve,
            observed, measured is not null ? "Measured" : "Accounted", expected, spent, away));
    }

    // 搁置时只记下预期。接回时才能知道这段时间里是否真的开始过另一项尝试。
    // 专注于可以观察的行为，不推断本人本来想做什么，也不把主动放弃或被撤回说成失忆。
    private sealed record PauseForecast(string Context, int ReversalRisk, int RecallRisk);

    private static PauseForecast? AnticipatePause(ReflectionMoment? reflection) =>
        reflection is null ? null : new(reflection.Context, reflection.Adjustment(RoundTrip), reflection.Earlier);

    private void ReviewSwitch(PluginTransactionContext ctx, Suspended held, Reversal? reversal)
    {
        if (held.Prediction is not { } prediction || held.Original.Considered is null ||
            held.AlternativePressure is null || ctx.Now.Ticks - held.View.At >= RecentLife) return;
        Register(ctx, new(RoundTrip, held.View.FromTurn, held.View.OperationKey, ctx.Now.Ticks,
            prediction.Context, 0, prediction.ReversalRisk, reversal is null ? 0 : 100,
            reversal is null ? "OtherAttempt" : "DirectReturn"));
    }

    private void ReviewRecall(PluginTransactionContext ctx, Suspended held, PendingThought thought)
    {
        if (held.Prediction is not { } prediction) return;
        // 仅在本人消费了复述时，才知道那一刻是否需要额外线索。没有被唤起的事项不能泄漏进反思。
        Register(ctx, new(Lapse, held.View.FromTurn, held.View.OperationKey, ctx.Now.Ticks,
            prediction.Context, 0, prediction.RecallRisk, thought.Dormant ? 100 : 0,
            thought.Dormant ? "Aided" : "Accessible"));
    }
}
