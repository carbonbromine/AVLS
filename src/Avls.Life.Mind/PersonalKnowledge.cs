// ============================================================================
// 模块分层：Domain / Mind（Avls.Life.Mind）
// 文件职责：从真正进入本轮注意的交往依据形成单向的个人看法，保留来源、限幅、遗忘和同一经历的去重。
// ============================================================================

using System.Text;
using Avls.Framework;

namespace Avls.Life.Mind;

/// <summary>同一条专用感知线路始终对应同一个人，外貌称呼可在得知对方名字后改变。</summary>
/// <param name="Name">本人已经知道的称呼，不提供内部身份。</param>
/// <param name="Number">这次可供评价的经历号。只有在场、没有新经历时可为零。</param>
/// <param name="At">本人得到这份依据的逻辑时刻。</param>
/// <param name="Basis">对方说过的话或本人亲历的事实，不包含对方的主观状态。</param>
/// <param name="Weight">证据强度。转述较弱，已核实的共同结果较强。没有方向性。</param>
/// <param name="Context">便于理解的短期对话片段，不能充当新的依据。</param>
/// <param name="ContextAt">最早短期片段的时刻，重复出现不延长保留时间。</param>
public sealed record PersonCue(string Name, long Number, long At, string Basis, int Weight, string Context, long ContextAt = 0);

/// <summary>模拟者自愿留下的主观看法。变化由本人给出，不能写入绝对分数。</summary>
/// <param name="About">自己实际看见的称呼。</param>
/// <param name="View">此时的看法，可在以后修订。</param>
/// <param name="Trust">信任变化，负一、零或正一。</param>
/// <param name="Warmth">亲近感变化，负一、零或正一。</param>
public sealed record PersonalJudgment(string About, string View, int Trust, int Warmth);

/// <summary>一条已经随本人决定提交的看法，保留原始依据，审计可与客观记录交叉核验。</summary>
/// <param name="Turn">本人的认知轮次。</param>
/// <param name="At">作出判断的时刻。</param>
/// <param name="Number">已注意的个人经历号。</param>
/// <param name="Basis">听闻或亲历的原始依据。</param>
/// <param name="Weight">本次证据强度。</param>
/// <param name="Judgment">本人的评价。</param>
public sealed record OpinionEntry(long Turn, long At, long Number, string Basis, int Weight, PersonalJudgment Judgment);

/// <summary>本人对一人的长期印象。量值仅供核验，模型只看到自然语言。</summary>
/// <param name="Source">受信来源。</param>
/// <param name="Topic">不随改称呼变化的个人主题。</param>
/// <param name="Trust">信任倾向，正负十二以内。</param>
/// <param name="Warmth">亲近倾向，正负十二以内。</param>
/// <param name="Count">累计独立评价次数。</param>
/// <param name="Recent">最近四次评价。</param>
public sealed record Opinion(string Source, string Topic, int Trust, int Warmth, long Count, OpinionEntry[] Recent);

public sealed partial class MindPlugin
{
    // 有界于安装线路数。没有为可疑文字自动建立新对象的入口。
    private readonly StateRef<Opinion[]> _opinions = StateRef.Define<Opinion[]>("opinions", []);
    private sealed record SubjectEvidence(SensePort Port, PersonCue Cue, Opinion? Old);

    private static bool PersonalEvidence(SensePort port, Trace prior, Impression item, long now)
    {
        if (item.Person is not { } p) return !port.Personal || item.Salience == 0;
        if (!port.Personal || item.Salience == 0 || !Sentence(p.Name, 20) || p.Name.Trim() != p.Name ||
            p.Number < 0 || p.At < 0 || p.At > now || p.ContextAt < 0 || p.ContextAt > now || p.Context != "" && !Sentence(p.Context, 320) ||
            (p.Number == 0 ? p.Weight != 0 || p.Basis != "" : p.Weight is < 1 or > 3 || !Sentence(p.Basis, 260)))
            return false;
        if (prior.Person is not { } old) return true;
        return p.Number > old.Number || p.Number == old.Number && p.Basis == old.Basis &&
            p.Weight == old.Weight && p.At == old.At;
    }

    private static Opinion? Lookup(Opinion[] history, SensePort port) =>
        history.SingleOrDefault(o => o.Source == port.Source && o.Topic == port.Topic);

    private SubjectEvidence? Subject(PluginReadContext ctx, Window w)
    {
        if (w.Watching || w.Focus.Confirmation is not null ||
            Restatement(ctx.States.Get(_board), ctx.States.Get(_attention), w) is not null) return null;
        // 只在冻结过的主题中选择。该主题一旦改变，原窗口会由 Notice 直接作废。
        foreach (int index in w.Attended)
        {
            var lane = _lanes[index];
            if (!lane.Port.Personal || ctx.States.Get(lane.Slot).Person is not { Number: > 0 } p ||
                w.Opened - p.At >= TimeSpan.TicksPerDay) continue;
            var old = Lookup(ctx.States.Get(_opinions), lane.Port);
            if (old is null || old.Recent[^1].Number < p.Number) return new(lane.Port, p, old);
        }
        return null;
    }

    private bool Eligible(PluginReadContext ctx, Window w, PersonalJudgment? j) => j is null ||
        j.Trust is >= -1 and <= 1 && j.Warmth is >= -1 and <= 1 && Sentence(j.View, 72) &&
        j.View.Trim() == j.View && Subject(ctx, w)?.Cue.Name == j.About;

    // 一周没有新依据，分量减少一档。按上一次真实判断求值，查询或多次切分时间不加速遗忘。
    private static Opinion Aged(Opinion old, long at)
    {
        long weeks = (at - old.Recent[^1].At) / (7 * TimeSpan.TicksPerDay);
        int Lighter(int x) => Math.Sign(x) * (int)Math.Max(0L, Math.Abs(x) - weeks);
        return old with { Trust = Lighter(old.Trust), Warmth = Lighter(old.Warmth) };
    }

    private void ReviseOpinion(PluginTransactionContext ctx, Window w, PersonalJudgment judgment)
    {
        var evidence = Subject(ctx, w);
        if (evidence is null || !Eligible(ctx, w, judgment))
            throw new InvalidOperationException("评价必须来自这个人本轮实际注意到的经历。");
        var p = evidence.Cue;
        var port = evidence.Port;
        var old = evidence.Old is { } history ? Aged(history, ctx.Now.Ticks) : new(port.Source, port.Topic, 0, 0, 0, []);
        int Revise(int value, int direction) => Math.Clamp(value + direction * p.Weight, -12, 12);
        var entry = new OpinionEntry(w.Number, ctx.Now.Ticks, p.Number, p.Basis, p.Weight, judgment);
        var next = old with
        {
            Count = checked(old.Count + 1), Trust = Revise(old.Trust, judgment.Trust),
            Warmth = Revise(old.Warmth, judgment.Warmth), Recent = [.. old.Recent.TakeLast(3), entry]
        };
        ctx.States.Set(_opinions, [.. ctx.States.Get(_opinions).Where(x => x.Source != port.Source || x.Topic != port.Topic), next]);
    }

    private void RecallPerson(PluginReadContext ctx, StringBuilder story, int index, PersonCue cue, long now)
    {
        if (cue.Context.Length > 0 && now - cue.ContextAt < RecentLife) story.AppendLine(cue.Context);
        if (cue.Number > 0 && now - cue.At < TimeSpan.TicksPerDay)
            story.Append("我记得").Append(Ago(now, cue.At)).Append("，").AppendLine(cue.Basis);
        if (Lookup(ctx.States.Get(_opinions), _lanes[index].Port) is not { } old) return;
        var o = Aged(old, now);
        var last = o.Recent[^1];
        string trust = o.Trust switch { <= -5 => "相当戒备", < 0 => "有些保留", 0 => "尚难判断", < 5 => "有些信任", _ => "颇为信赖" };
        string warmth = o.Warmth switch { <= -5 => "疏远", < 0 => "有点生分", 0 => "平淡", < 5 => "有点亲切", _ => "亲近" };
        story.Append("我对").Append(cue.Name).Append("的私人印象（可能有误），信任上").Append(trust)
            .Append("，感情上").Append(warmth).Append("。").Append(Ago(now, last.At))
            .Append("我曾想过“").Append(last.Judgment.View).AppendLine("”。");
    }

    [Query("opinions", Description = "核验本人已亲自提交的有来源的长期印象"), Export]
    private Opinion[] Opinions(PluginQueryContext ctx) =>
        ctx.States.Get(_opinions).Select(o => Aged(o, ctx.Now.Ticks)).ToArray();
}
