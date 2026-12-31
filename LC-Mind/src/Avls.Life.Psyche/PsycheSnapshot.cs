// ============================================================================
// 模块分层：Plugin / 心理状态存储（Avls.Life.Psyche）
// 文件职责：在私有状态槽与心理领域记录间无损转换，集中维护第二版布局。
// ============================================================================

namespace Avls.Life.Psyche;

// 高频事务只编解码四组同类型值。数组仅用于当前状态槽，领域计算不接触下标或共享缓冲区。
// 浮点值先写，给 JSON 数字格式化留足连续空间，避免小快照也触发缓冲区扩容。
internal sealed record PsycheSnapshot(double[] Pressure, long[] Timeline, int[] Inputs, bool[] Flags)
{
    internal static PsycheSnapshot Empty { get; } = new([], [], [], []);

    internal static PsycheSnapshot Capture(PsycheState state)
    {
        var last = state.Last ?? throw new InvalidOperationException("采样缺少已接纳的心理观察。");
        return new(
            state.Risk is double risk ? [state.Baseline, state.Level, risk] : [state.Baseline, state.Level],
            [last.Sequence, last.Until, state.At, state.CueRevision, state.CueUntil, state.Recalls],
            [last.Hint, last.Attraction, last.EstimateFloor, state.Estimate, state.Hint],
            [last.ClockSeen, last.Active, state.PlainFocus, state.PrivateFocus]);
    }

    internal PsycheState Restore(string instance)
    {
        if (this is { Timeline: [], Inputs: [], Flags: [], Pressure: [] }) return new();
        if (Timeline is not [var sequence, var until, var at, var revision, var cueUntil, var recalls] ||
            Inputs is not [var hint, var attraction, var floor, var estimate, var sampledHint] ||
            Flags is not [var clockSeen, var active, var plainFocus, var privateFocus] ||
            Pressure is not [var baseline, var level, ..])
            throw new InvalidOperationException("心理状态快照布局无效。");
        double? risk = Pressure switch
        {
            [_, _] => null,
            [_, _, var value] => value,
            _ => throw new InvalidOperationException("心理压力快照布局无效。")
        };
        // Observe 已核对实例。保留上次原始提示与本次采样提示的区别，回想时两者可以不同。
        var last = new PsycheInput(sequence, instance, until, hint, attraction, clockSeen, floor, active);
        return new(last, at, baseline, level, risk, estimate, sampledHint, plainFocus, privateFocus,
            revision, cueUntil, recalls);
    }
}
