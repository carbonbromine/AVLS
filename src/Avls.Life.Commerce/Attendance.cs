// ============================================================================
// 模块分层：Domain / Commerce（Avls.Life.Commerce）
// 文件职责：保留现场工单的实际开工、有效投入和结束原因，用原尝试键核对工资与每班限额。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind;

namespace Avls.Life.Commerce;

/// <summary>现场工单的原始约束与投入。时刻和时长均为逻辑刻度。</summary>
/// <param name="Job">受理时的职位。</param>
/// <param name="Site">必须保持在场的工作地点。</param>
/// <param name="OperationKey">实际发放的原工作键。</param>
/// <param name="OpensAt">本班开班时刻，首日凌晨的夜班允许对应前一天。</param>
/// <param name="ClosesAt">本班截止时刻，离场或暂停不能延后。</param>
/// <param name="StartedAt">业务方实际受理的时刻。</param>
/// <param name="FinishBy">原会话与实际班次两种期限中较早的一个。</param>
/// <param name="Required">本次必须足额完成的有效工时。</param>
/// <param name="Effective">截至查询或终止时已经真正获配的投入。</param>
/// <param name="EndedAt">不可逆的终止时刻，在办时为空。</param>
/// <param name="Result">在办、已结薪、主动终止、离场、丢失装备或超时。</param>
public sealed record Attendance(string Job, string Site, long OperationKey, long OpensAt, long ClosesAt,
    long StartedAt, long FinishBy, long Required, long Effective, long? EndedAt, string Result);

/// <summary>每个现场职位常量大小的考勤摘要。其他班次的名额与最后结过薪的那班独立。</summary>
/// <param name="Job">职位编号。</param>
/// <param name="Window">最近一笔已付工资所归属的班次起点，未支付过时为空。</param>
/// <param name="Units">上述一班已完成的份数，仅在同一个班次占用名额。</param>
/// <param name="Total">该职位累计取得工资的次数，工资明细回收后仍保留。</param>
/// <param name="Last">最近一次真实开工的记录。询问、表态和没有受理的尝试不会覆盖它。</param>
public sealed record ShiftRecord(string Job, long? Window, int Units, long Total, Attendance? Last);

public sealed partial class CommercePlugin
{
    private Attendance? CurrentShift(PluginReadContext ctx) => !HasShifts ? null :
        ctx.States.Get(_accounts).Roster!.SingleOrDefault(r => r.Last is { EndedAt: null })?.Last;

    private Attendance? OpenAttendance(PluginReadContext ctx) => CurrentShift(ctx) is { } active
        ? active with { Effective = _clock.Effective(ctx, active.OperationKey) ??
            throw new InvalidOperationException("现场投入没有对应的原活动。") } : null;

    private Accounts ReadAttendance(PluginQueryContext ctx, Accounts snapshot)
    {
        // 计时器是唯一进度来源。核查时只更新本次读取的副本，商家和角色没有写入工时的接口。
        if (OpenAttendance(ctx) is { } entry) WriteEntry(snapshot, entry);
        return snapshot;
    }

    private static void WriteEntry(Accounts account, Attendance entry)
    {
        var ledger = account.Roster!;
        int i = Array.FindIndex(ledger, s => s.Job == entry.Job);
        var line = ledger[i];
        ledger[i] = entry.Result == "Paid"
            ? new(line.Job, entry.OpensAt, line.Window == entry.OpensAt ? line.Units + 1 : 1,
                checked(line.Total + 1), entry)
            : line with { Last = entry };
    }

    private void LoseShift(PluginTransactionContext ctx, Attendance active, string reason)
    {
        var a = ctx.States.Get(_accounts);
        _contract?.Close(ctx, active.OperationKey, false);
        WriteEntry(a, active with { Result = reason, EndedAt = ctx.Now.Ticks });
        ctx.States.Set(_accounts, a);
        string why = reason switch
        {
            "Left" => "离开了工作地点",
            "MissingTool" => "不再带着工作所需的工具",
            "Expired" => "到了截止时间",
            _ => "停止了这份工作"
        };
        string text = FormattableString.Invariant($"我{why}，实际投入了{active.Effective / (decimal)TimeSpan.TicksPerMinute:0.##}分钟，没能结薪。");
        if (reason == "Outbid")
            text = $"我申请了{_jobs.Single(j => j.Id == active.Job).Title}，同时有人接单，这次我没排上，也没有工资。";
        ctx.Convey(new("receipt", Revision(ctx), text, reason == "Outbid" ? 86 : 80, 2 * WorkShift.Minute, [], -22));
    }

    private static bool CloseShift(PluginTransactionContext ctx, Accounts a, Job job, long key, long effort)
    {
        // 即使此刻已过最后开工线，只要原工单的有效投入赶在收班前完成，仍应支付。
        if (Sheet(a, job).Last is not { Result: "OnDuty" } entry || entry.OperationKey != key ||
            entry.Site != ctx.States.Get<string>("world.presence") || entry.Required != effort ||
            ctx.Now.Ticks > entry.FinishBy || Left(a, job, entry.OpensAt) <= 0) return false;
        WriteEntry(a, entry with { Result = "Paid", Effective = effort, EndedAt = ctx.Now.Ticks });
        return true;
    }

    private void ValidateRoster(TransitionContext ctx, Accounts old, Accounts now, long wage)
    {
        var previous = old.Roster!;
        var next = now.Roster!;
        if (next.Length != previous.Length || next.Count(r => r.Last is { EndedAt: null }) > 1)
            throw new InvalidOperationException("考勤条目数量或在办数异常。");
        long at = ctx.Now.Ticks;
        var paid = wage > 0 ? now.Recent[^1] : null;
        for (int i = 0; i < next.Length; i++)
        {
            var before = previous[i];
            var after = next[i];
            var job = _jobs.Single(j => j.Id == before.Job);
            var shift = job.Shift!;
            bool earning = paid?.Job == job.Id;
            if (after.Job != before.Job || after.Total - before.Total != (earning ? 1 : 0) ||
                after.Units > shift.Limit || !earning && (before.Units != after.Units || before.Window != after.Window))
                throw new InvalidOperationException("班次份额与本次工资不一致。");
            if (before == after) continue;
            var entry = after.Last ?? throw new InvalidOperationException("考勤记录不能消失。");
            if (entry.OperationKey <= 0 || entry.Job != job.Id || entry.Site != shift.Site ||
                entry.OpensAt != shift.Window(entry.StartedAt) || entry.ClosesAt - entry.OpensAt != shift.Length ||
                entry.Required != Duration(job, Level(old, job)) * WorkShift.Minute ||
                entry.FinishBy != Math.Min(entry.ClosesAt, entry.StartedAt + 4 * entry.Required) ||
                entry.StartedAt + entry.Required > entry.FinishBy ||
                entry.Effective < 0 || entry.Effective > Math.Min(entry.Required, at - entry.StartedAt))
                throw new InvalidOperationException("开工条件、原始期限或工时不符。");
            if (entry.EndedAt is null)
            {
                if (earning || entry.StartedAt != at || entry.Result != "OnDuty" ||
                    before.Last is { EndedAt: null } || ctx.Current.Get<string>("world.presence") != entry.Site ||
                    Left(old, job, entry.OpensAt) <= 0)
                    throw new InvalidOperationException("没有有效的到岗凭据。");
                continue;
            }
            if (entry.EndedAt != at || before.Last is not { Result: "OnDuty" } original ||
                entry != (original with { EndedAt = at, Result = entry.Result, Effective = entry.Effective }) ||
                earning != (entry.Result == "Paid") || earning &&
                (entry.Effective != entry.Required || at > entry.FinishBy || paid!.OperationKey != entry.OperationKey ||
                 paid.At != at || after.Window != entry.OpensAt ||
                 after.Units != (before.Window == entry.OpensAt ? before.Units + 1 : 1) ||
                 ctx.Current.Get<string>("world.presence") != entry.Site))
                throw new InvalidOperationException("考勤终态、工作键与实际工资不一致。");
        }
    }
}
