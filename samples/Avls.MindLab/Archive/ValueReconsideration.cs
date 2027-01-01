// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：在同一项两难反复未能确认时释放焦点，重新寻找可行的第一步。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    // 记录的是本人已经看过并且实际答过的核对，不保留原话、消息正文或新授权。
    // 一轮只有收到另一份提议时才算没有确认。沿用上一窗口的有效期和完整机会身份。
    private sealed record Hesitation(long Turn, long Until, Grounding Item, bool Again, bool Reopen = false);

    private Hesitation? CheckedChoice(Attention attention, Window window)
    {
        if (_profile.Formation is not { Influence: > 0 } || window.Focus.Confirmation is not { } item ||
            window.Values is not { Guarded: false } values) return null;
        var choice = values.Options.SingleOrDefault(o => o.Phrase == item.Option.Phrase);
        if (choice is null || !values.Conflicts.Any(c => c.Left == choice.Need || c.Right == choice.Need))
            return null;
        bool again = attention.Check is { Reopen: false } prior && prior.Turn == window.Number - 1 &&
            prior.Item == item && window.Opened < prior.Until;
        return new(window.Number, window.Until, item, again);
    }

    // 本人连续两次没有认可同一机会，独立解释却仍回到它。此时解除澄清优先级，
    // 让本人重新选一步。保留候选本身，下一次再选它仍须经过正常确认。
    private static bool ReopenChoice(Attention attention, Suggestion? suggestion, long now) =>
        suggestion is { Original.Length: > 0 } && attention.Check is { Again: true, Reopen: false } check &&
        check.Turn == attention.Serial && now < check.Until && suggestion.Item == check.Item;

    private static bool LookingAgain(Attention attention, long now) =>
        attention.Check is { Reopen: true } check && check.Turn == attention.Serial && now < check.Until;

    // 仅借用一个普通注意位置。紧急、已久等的主题和注意宽度仍按原有规则处理。
    private void NoticeAlternative(Attention attention, Candidate[] order, int width, long when,
        Suspended[] suspended, PendingThought[]? thoughts)
    {
        if (!LookingAgain(attention, when) || width < 1 || width >= order.Length ||
            order[width - 1].Weight!.Priority != "Normal" ||
            order.Take(width).Any(c => !attention.Previous.Contains(c.Index))) return;
        int next = Array.FindIndex(order, width, c => !attention.Previous.Contains(c.Index) &&
            AvailableWhileHeld(_lanes[c.Index], c.Trace, suspended, thoughts).Any());
        if (next >= 0) (order[width - 1], order[next]) = (order[next], order[width - 1]);
    }
}
