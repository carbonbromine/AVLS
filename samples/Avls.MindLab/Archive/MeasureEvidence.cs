// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：在真实调用帧上核对计量、尝试和结算。本人变动与外界现状各自保留到该消费的时刻。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    // 索引只在装配时生成，配置不可在角色运行中换量纲。一个条件可以有多种互相竞争的做法。
    private sealed record Criterion(int Lane, int Need, GoalCriterion Rule)
    {
        internal int Direction => Rule.Target > Rule.Baseline ? 1 : -1;
        internal long Range => Math.Abs(Rule.Target - Rule.Baseline);
        internal long Remaining(long value) => Math.Max(0, (Rule.Target - value) * Direction);
        internal int Potential(long value) =>
            (int)((Int128)Math.Clamp((value - Rule.Baseline) * Direction, 0, Range) * Rule.FullRelief / Range);

        // 先升到宽整数再做差，覆盖接近长整型上界的数量和从增加变为减少的估计修正。
        internal int Percent(Int128 amount) => (int)Int128.Clamp(amount * Direction * 100 / Range, -100, 100);
    }

    private readonly Criterion[] _criteria;
    private Criterion[] BindCriteria(RecordedProfile profile)
    {
        if (profile.Criteria is null) return [];
        var rules = profile.Criteria;
        if (profile.Planning is null || rules.Length is < 1 or > 8 ||
            rules.Any(c => c is null || !Sentence(c.Label, 16) || !Sentence(c.Unit, 8) ||
                c.Baseline < 0 || c.Target < 0 || c.Target == c.Baseline || c.FullRelief is < 0 or > 100 ||
                c.Decimals is < 0 or > 6 || c.TimeWeight is < 0 or > 100) ||
            rules.DistinctBy(c => c.Need).Count() != rules.Length ||
            rules.DistinctBy(c => (c.Source, c.Topic)).Count() != rules.Length)
            throw new ArgumentException("目标条件必须各有一个需要和独占的量纲。", nameof(profile));
        return rules.Select(c =>
        {
            int lane = Array.FindIndex(_lanes, l => l.Port.Source == c.Source && l.Port.Topic == c.Topic &&
                l.Port.Metric is not null && l.Port.Metric == c.Metric);
            int need = Array.FindIndex(profile.Needs, n => n.Key == c.Need);
            // 同一做法对这项需要只能按真实差额评价，不能再叠加一次固定缓解。
            if (lane < 0 || need < 0 || !_links[lane].Any(l => l.Need == need && l.Option is not null) ||
                _links[lane].Any(l => l.Need == need && l.Relief != 0))
                throw new ArgumentException("条件须绑定获准计量的线路和直接做法，不得重复配置固定缓解。", nameof(profile));
            return new Criterion(lane, need, c);
        }).OrderBy(c => c.Need).ToArray();
    }

    private Criterion? DirectCriterion(int lane, string option) =>
        _criteria.SingleOrDefault(c => c.Lane == lane && _links[lane].Any(l => l.Need == c.Need && l.Option == option));

    private static bool ValidMeasure(SensePort port, Trace prior, Impression item)
    {
        if (item.Measure is not { } value)
            return item.Options.All(o => o.Estimate is null || port.AllowsDuration &&
                o.Estimate is { Delta: null, EffortTicks: >= 0 and <= TimeSpan.TicksPerDay });
        if (item.Salience == 0 || port.Metric is null || port.Metric != value.Metric || value.Value < 0) return false;
        if (item.Options.Any(o => o.Estimate is { } e &&
            (e.Delta is null && e.EffortTicks is null || e.Delta == long.MinValue ||
             e.EffortTicks is < 0 or > TimeSpan.TicksPerDay))) return false;
        return value.Change is not { } change || change.OperationKey > 0 && port.Keys.Contains(change.Option) &&
            Name(change.Target) && change.Before == prior.Value && change.EffortTicks is not (< 0 or > TimeSpan.TicksPerDay);
    }

    // DM 同时只能持有一项在办行动。沿用该生命周期，在核准真实尝试时才开放一个写入位置。
    private sealed record Settlement(PersonalChange Change, long After, long Version)
    {
        internal long Delta => After - Change.Before;
    }

    private sealed record Tracking(int Lane, long Version, long Operation, long Started, string Option,
        string Target, Settlement? Evidence = null)
    {
        internal static Tracking Empty => new(-1, 0, 0, 0, "", "");
    }

    private readonly StateRef<Tracking> _tracking = StateRef.Define("tracking", Tracking.Empty);
    private readonly StateRef<ValueMoment> _valuation = StateRef.Define<ValueMoment>("valuation", new(0, 0, [], [], null));

    [Transaction("begin_attempt", Description = "原机会仍有效时绑定本次实际尝试"), Export]
    private bool BeginAttempt(PluginTransactionContext ctx, [Description("原窗口的唯一做法")] Grounding item,
        [Description("活动发放的原尝试键")] long operationKey)
    {
        if (operationKey <= 0 || !IsCurrent(ctx, item)) return false;
        BeginEngagement(ctx, item, operationKey);
        var c = _criteria.SingleOrDefault(x => x.Rule.Source == item.Source && x.Rule.Topic == item.Topic);
        if (c is null) return true;
        if (ctx.States.Get(_tracking).Operation != 0) throw new InvalidOperationException("上一笔个人变动尚未核对。");
        ctx.States.Set(_tracking, new(c.Lane, item.Version, operationKey, ctx.Now.Ticks, item.Option.Key, item.Option.Target));
        return true;
    }

    // 来源和主题由 Notice 的直接调用者确定。原键、对象、版本、已投入时长全部闭合才暂存。
    // 提供者的无关外部变化仍能正常更新现值，只是不能自称是本人这次做成的。
    private bool CaptureChange(PluginTransactionContext ctx, int lane, long version, VisibleMeasure value)
    {
        if (!_criteria.Any(c => c.Lane == lane)) return true;
        var t = ctx.States.Get(_tracking);
        var change = value.Change!;
        if (t.Lane != lane || t.Operation != change.OperationKey || t.Version >= version ||
            t.Target != change.Target || t.Option != change.Option || t.Evidence is not null ||
            change.EffortTicks > ctx.Now.Ticks - t.Started) return false;
        ctx.States.Set(_tracking, t with { Evidence = new(change, value.Value, version) });
        return true;
    }

    // 声称完成、准备、失败、缺少报告或结果未定都不能学到一次成功收益。未核对时 DM 不会调用此处。
    private Settlement? TakeSettlement(PluginTransactionContext ctx, int lane, PersonalResult result)
    {
        if (_criteria.Length == 0) return null;
        var t = ctx.States.Get(_tracking);
        if (t.Operation == 0) return null;
        ctx.States.Set(_tracking, Tracking.Empty);
        var g = result.Item;
        if (t.Lane != lane || t.Version != g.Version || t.Option != g.Option.Key || t.Target != g.Option.Target ||
            result.Attempted && result.OperationKey != t.Operation)
            throw new InvalidOperationException("真实尝试与结算的来源或身份不符。");
        return result.Attempted && result.Succeeded && DirectCriterion(lane, t.Option) is not null ? t.Evidence : null;
    }

    [Query("valuation", Description = "核对最后一次开窗时的具体条件、做法估计与已感知结算"), Export]
    private ValueMoment Valuation(PluginQueryContext ctx) => ctx.States.Get(_valuation);
}
