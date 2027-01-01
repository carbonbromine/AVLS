// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：从本人经历生成有限的自述，允许本人在有依据的窗口给新原则起名。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

public sealed partial class RecordedMindPlugin
{
    private ValueFrame RecognizeValues(ValueFrame frame, ValueFrame? last)
    {
        string Wish(string key) => _profile.Needs.Single(n => n.Key == key).Wish;
        // 先提醒尚未顾及的事，再关注正在改变的判断。多个关系都参与计算，语言只展开一组。
        var selected = frame.Conflicts.OrderByDescending(c => c.Reason switch
            { "Return" => 4, "Reconsider" => 3, "Balance" or "Priority" => 2, _ => 1 })
            .ThenByDescending(c => c.Prior * c.Proposed < 0)
            .ThenByDescending(c => Math.Abs(c.Proposed)).ThenByDescending(c => c.LeftPressure + c.RightPressure).First();
        var rule = frame.Principles.SingleOrDefault(p => p.Left == selected.Left && p.Right == selected.Right);
        string a = Wish(selected.Left), b = Wish(selected.Right);
        bool repeat = last is { Guarded: false } && frame.At - last.At < RecentLife &&
            last.Conflicts.Any(c => c.Left == selected.Left && c.Right == selected.Right && c.Reason == selected.Reason &&
                Math.Sign(c.Proposed) == Math.Sign(selected.Proposed) && Math.Sign(c.Prior) == Math.Sign(selected.Prior)) &&
            last.Adjustments.Where(x => x.Divided).Select(x => x.Need)
                .SequenceEqual(frame.Adjustments.Where(x => x.Divided).Select(x => x.Need));
        if (rule?.Origin is null || rule is { Priority: 0, Care: 0 })
        {
            if (repeat || frame.Watching) return frame;
            return frame with { Voice = $"“{a}”和“{b}”都让我挂心，我还在掂量先顾哪一头。" };
        }
        // 表达取舍与给原则命名是两件事。同时有多组两难时，模型可能把眼下另一件事
        // 的打算当作原则的名字。只在指代唯一时开放命名，延后不消耗本人的命名机会。
        bool offer = !frame.Watching && frame.Conflicts.Length == 1 && rule.Title is null && !rule.Reconsidering &&
            (rule.Asked is null || frame.At - rule.Asked >= TimeSpan.TicksPerDay);
        var prior = last?.Principles.SingleOrDefault(p => p.Origin?.Last == rule.Origin.Last);
        if (!offer && repeat && prior is not null && prior.Revision == rule.Revision && prior.Title == rule.Title &&
            prior.Pending?.Need == rule.Pending?.Need) return frame;
        string thought;
        if (rule.Care > 0)
            thought = $"我慢慢发觉，“{a}”和“{b}”不必总舍掉一个。几次回头顾及另一件，两边都有收获。";
        else
        {
            var (first, other) = rule.Priority > 0 ? (a, b) : (b, a);
            thought = $"有几次“{other}”也很要紧，我还是先顾了“{first}”，确实有收获。" +
                $"这两件事碰到一起时，我愿意优先考虑“{first}”。";
        }
        if (rule.Title is { } name) thought += $"我把这份心意叫作“{name}”。";
        if (rule.Reconsidering) thought += "近来的经历让我有点犹豫，这个想法还得再看看。";
        else if (rule.Care > 0 && rule.Pending is { } claim)
            thought += $"上回先顾了另一头，现在也想给“{Wish(claim.Need)}”一点时间。";
        if (selected.Prior * selected.Proposed < 0)
            thought += $"可按我平时的轻重，我更偏向“{(selected.Prior > 0 ? a : b)}”。这回得想清楚怎么取舍。";
        else if (AcrossPrinciples(frame.Conflicts, selected) is { } third)
            thought += $"可一想到“{Wish(third)}”，我又有了不一样的打算，想给自己留点余地。";
        return frame with { Naming = offer ? rule.Origin.Last : null, Voice = thought };
    }

    // 两个独立的原则对同一项需要给出相反主张时，提醒本人另一原则所涉及的第三项。
    private static string? AcrossPrinciples(ValueConflict[] conflicts, ValueConflict selected)
    {
        foreach (string need in new[] { selected.Left, selected.Right })
        {
            int PullOn(ValueConflict c) => c.Left == need ? c.Proposed : c.Right == need ? -c.Proposed : 0;
            var other = conflicts.Where(c => PullOn(c) * PullOn(selected) < 0)
                .OrderByDescending(c => Math.Abs(c.Proposed)).FirstOrDefault();
            if (other is not null) return other.Left == need ? other.Right : other.Left;
        }
        return null;
    }

    // 兼顾时两方对等。有确定的先后倾向时，把方向单独交给当轮的命名提示，
    // 防止把最近做过的一件事误当成追求。这段自然语言不携带任何程序键或分值。
    private string? NamingPreference(ValueFrame? frame)
    {
        if (frame?.Naming is not { } key) return null;
        var p = frame.Principles.Single(r => r.Origin?.Last == key);
        if (p.Care > 0 || p.Priority == 0) return null;
        string Wish(string need) => _profile.Needs.Single(n => n.Key == need).Wish;
        var (first, other) = p.Priority > 0 ? (p.Left, p.Right) : (p.Right, p.Left);
        return $"当“{Wish(first)}”和“{Wish(other)}”难以兼得时，我愿意优先“{Wish(first)}”";
    }

    // 与原句一同消费才接纳。没有任何通道能通过一个名字指定方向、分量或已完成的事实。
    // 如窗口存活期间刚好跨过观察期边界，必须再核对版本，不能给新形成的另一种取向沿用旧称。
    private void NamePrinciple(PluginTransactionContext ctx, Window window, ThoughtNote? note)
    {
        if (window.Values is not { Naming: { } key } frame) return;
        var known = frame.Principles.Single(p => p.Origin?.Last == key);
        var tracks = ProjectPrinciples(ctx, ctx.Now.Ticks);
        int i = Array.FindIndex(tracks, t => t.Origin?.Last == key);
        if (i < 0 || tracks[i].Revision != known.Revision || tracks[i].Title is not null) return;
        tracks[i] = tracks[i] with { Title = note?.Title, Asked = ctx.Now.Ticks };
        ctx.States.Set(_principles, tracks);
    }
}
