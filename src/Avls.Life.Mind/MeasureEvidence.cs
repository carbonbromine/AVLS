// ============================================================================
// 模块分层：Domain / Mind（Avls.Life.Mind）
// 文件职责：核实提供者报告的现值与本人贡献，不估算收益或决定偏好。
// ============================================================================

using Avls.Framework;

namespace Avls.Life.Mind;

public sealed partial class MindPlugin
{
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

    // 结算消息可更新所见余额。把它归为本人的变动，必须额外核对原机会与尚在进行的尝试。
    private bool CaptureChange(PluginTransactionContext ctx, Lane lane, long version, VisibleMeasure value)
    {
        var change = value.Change!;
        if (ctx.States.Get(_watch).Current is not { } current || current.Reported ||
            change.OperationKey != current.Operation || current.Item.Source != lane.Port.Source ||
            current.Item.Topic != lane.Port.Topic || current.Item.Version >= version ||
            current.Item.Option.Key != change.Option || current.Item.Option.Target != change.Target ||
            change.EffortTicks > ctx.Now.Ticks - current.Started - current.Away) return false;
        ctx.States.Set(_watch, new(current with { Reported = true }));
        return true;
    }
}
