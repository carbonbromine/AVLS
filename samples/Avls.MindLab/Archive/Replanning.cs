// ============================================================================
// 模块分层：Sample / MindLab 旧协议（仅复现实验 1–10）
// 文件职责：交接后只把本人曾经考虑的替代项带回注意竞争，依新感知复核计划，不转交许可。
// ============================================================================

using Avls.Framework;

using Avls.Life.Mind;

namespace Avls.MindLab.Archive;

/// <summary>行动结束后首次正常规划的调整记录。仅供受信驱动核对。</summary>
/// <param name="Turn">实际重新规划的窗口，零表示尚未发生。</param>
/// <param name="FromTurn">已经结清的原行动决定。</param>
/// <param name="ReviewTurn">该次行动中本人最后一次有效取舍。</param>
/// <param name="At">重新规划的时刻。</param>
/// <param name="Interrupted">上次是否由本人主动结束。</param>
/// <param name="Original">上次真正尝试的做法。</param>
/// <param name="Alternative">本人复核时曾考虑的最有竞争力的一项。</param>
/// <param name="Availability">在新窗口里按同一身份、版本、可见性和有效期得到的核对结果。</param>
/// <param name="PreviousFocus">原来的主导目标。</param>
/// <param name="Focus">按现在的压力与机会重新竞争的主导目标。</param>
/// <param name="Plan">保留个人安排、选择新方向、重排手段或暂时等待。</param>
/// <param name="Steps">本轮形成的剩余步骤，不能直接执行。</param>
public sealed record PlanRevision(long Turn, long FromTurn, long ReviewTurn, long At, bool Interrupted,
    string Original, string? Alternative, string Availability, string PreviousFocus, string Focus,
    string Plan, string[] Steps);

public sealed partial class RecordedMindPlugin
{
    // 不保存可执行的机会，也不保存消息正文。身份只用于检验新窗口再次看见的那一项。
    private sealed record Hint(Binding Item, string Phrase, long Version, long Until)
    {
        internal static Hint From(Grounding g) => new(Identify(g), g.Option.Phrase, g.Version, g.Until);
        internal bool Matches(Grounding g) => Item == Identify(g) && Phrase == g.Option.Phrase &&
            g.Version == Version && g.Until == Until;
    }

    private sealed record Revisit(long Original, long Reviewed, string Phrase, bool Stopped, Hint? Alternative, long At)
    {
        internal static Revisit Empty => new(0, 0, "", false, null, 0);
        internal bool Live(long now) => now - At < RecentLife && Alternative?.Until > now;
    }

    private readonly StateRef<Revisit> _revisit = StateRef.Define("revisit", Revisit.Empty);
    private readonly StateRef<PlanRevision> _revision = StateRef.Define<PlanRevision>("replanning",
        new(0, 0, 0, 0, false, "", null, "", "", "", "", []));

    [Query("replanning", Description = "复核最近一次在办表态之后的真实重规划"), Export]
    private PlanRevision Revision(PluginQueryContext ctx) => ctx.States.Get(_revision);

    private string Replan(PluginTransactionContext ctx, MindMoment moment, List<Grounding> options, Intentions state,
        PersonalGoal? focus, Project? old, Arrangement plan)
    {
        if (_profile.Engagement is null || ctx.States.Get(_revisit) is not { Original: > 0 } revisit) return "";
        ctx.States.Set(_revisit, Revisit.Empty);
        var candidate = revisit.Alternative;
        string known = "None";
        if (candidate is not null)
        {
            // 失去注意不代表机会不存在。换版的相同对象可作为新机会独立入选，不得继承旧判断。
            var same = options.Where(o => o.Option.Phrase == candidate.Phrase).ToArray();
            known = !revisit.Live(moment.At) ? "Expired" :
                same.Length > 1 ? "Ambiguous" :
                same is [var one] && candidate.Matches(one) ? "Visible" :
                options.Any(g => candidate.Item == Identify(g)) ? "Changed" : "Unseen";
        }
        string before = state.Last?.Focus ?? "";
        string after = focus?.Need ?? "";
        string change = plan.Kind is "Personal" or "Paused" ? "Preserved" :
            plan.Choice is null ? "Wait" : before != after ? "Refocused" :
            old is { Left.Length: > 0 } && SameStep(old.Left[0], plan.Choice.Item) ? "Continue" : "Revised";
        ctx.States.Set(_revision, new(moment.Turn, revisit.Original, revisit.Reviewed, moment.At, revisit.Stopped,
            revisit.Phrase, candidate?.Phrase, known, before, after, change,
            plan.Task?.Left.Select(s => s.Phrase).ToArray() ?? []));
        string words = known switch
        {
            "Visible" => $"之前想到的“{candidate!.Phrase}”现在仍然可以重新考虑。",
            "Changed" => "之前考虑的机会有了变化，要再看现在的条件。",
            "Unseen" or "Expired" or "Ambiguous" => "现在还不能确定之前想到的那条路是否走得通。",
            _ => ""
        };
        if (revisit.Stopped && change == "Preserved") words += "先前亲自定下的计划还在，我可以重新安排余下步骤。";
        return words;
    }
}
