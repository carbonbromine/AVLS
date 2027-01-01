// ============================================================================
// 模块分层：Domain / Commerce（Avls.Life.Commerce）
// 文件职责：唯一雇主在同一根中按真实工单分配名额与预算，结算当期所有实际完工的工资。
// ============================================================================

using Avls.Framework;
using Avls.Life.Participation;

namespace Avls.Life.Commerce;

/// <summary>一项工作最后实际付款的班次及跨班累计，远程岗位不记班次。</summary>
/// <param name="Job">岗位编号。</param>
/// <param name="Window">最近结薪的班次起点。</param>
/// <param name="Units">该班已付件数。</param>
/// <param name="Total">累计付款件数。</param>
/// <param name="Last">本岗位上一次同刻竞争中最后获配者，无竞争时保持。</param>
public sealed record Payroll(string Job, long? Window, int Units, long Total, string Last = "");

/// <summary>供受信方复核的公共雇主账户。已占用金额是余额的一部分。</summary>
/// <param name="Cash">雇主实际还有的分数。</param>
/// <param name="Reserved">尚在工作中的应付上限。</param>
/// <param name="Payroll">各岗位已经兑现的数量。</param>
/// <param name="Last">上次公共预算不足时最后一位获配者，独立于各岗位的轮候。</param>
/// <param name="Applicants">按成员区分的本次或最近一份申请，包含各自的局部操作键。</param>
public sealed record EmployerView(long Cash, long Reserved, Payroll[] Payroll, string Last, Applicant[] Applicants);

// 公告只含真实可申请的份额和资金可用性。不会把同事、总预算或历史工资交给本人的 Mind。
internal sealed record Vacancy(string Job, bool Funded, long? Window, int Occupied, int Held);

/// <summary>共享班次、远程用工及资金池。任何一个用工方都不能独自增加全局名额。</summary>
[Plugin("employer")]
public sealed partial class EmployerPlugin : IAvlsPlugin
{
    private readonly ClaimDesk _desk;
    private readonly Job[] _jobs;
    private readonly long _initial;
    private readonly StateRef<string> _terms;
    private readonly StateRef<long> _cash;
    private readonly StateRef<Payroll[]> _ledger;
    private readonly StateRef<string> _last = StateRef.Define("last", "");
    private readonly StateRef<Vacancy[]> _board;

    /// <summary>绑定同一份职位表，个人资格仍由各自的经济插件复核。</summary>
    /// <param name="members">参与者的组名。</param>
    /// <param name="jobs">所有人共享的工作定义。</param>
    /// <param name="treasury">雇主的唯一初始预算，按分记。</param>
    /// <param name="offset">首次同时申请时的起始顺位。</param>
    public EmployerPlugin(string[] members, Job[] jobs, long treasury, int offset = 0)
    {
        _desk = new("commerce", members, offset);
        if (treasury < 0 || jobs is not { Length: 1 or 2 } || jobs.Any(j => j is null || j.PayFen <= 0) ||
            jobs.DistinctBy(j => j.Id).Count() != jobs.Length)
            throw new ArgumentException("岗位表或资金不合规。");
        _initial = treasury;
        _jobs = [.. jobs];
        _terms = StateRef.Define("terms", Agreement(_jobs, treasury));
        _cash = StateRef.Define("cash", treasury);
        _ledger = StateRef.Define("ledger", jobs.Select(j => new Payroll(j.Id, null, 0, 0)).ToArray());
        _board = StateRef.Define("board", jobs.Select(j => new Vacancy(j.Id, treasury >= j.PayFen, null, 0, 0)).ToArray());
    }

    // 带兼容序列化属性的装配数据不进入运行期状态契约。只核对冻结的定义和预算是否一致。
    internal static string Agreement(Job[] jobs, long treasury) => Convert.ToHexString(
        System.Security.Cryptography.SHA256.HashData(System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new { jobs, treasury })));

    /// <summary>申请方只读公开空缺和双方约定的职位摘要。汇总只给受信核查者。</summary>
    /// <param name="b">当前公共所有者。</param>
    public void Configure(PluginBuilder b)
    {
        _desk.Register(b);
        foreach (var member in _desk.Providers)
        {
            b.GrantRead(_terms, member);
            b.GrantRead(_board, member);
        }
        b.Grant("audit", "observer", Access.Query);
        b.Coordinate(Settle);
        b.ValidateTransition(Validate);
    }

    // 仅设边界。等全部个人时钟和时间触发器完成后，再处理一整批工单。
    [Transaction("batch", Modes = Access.Predict)]
    private void Batch(PluginTransactionContext ctx) { }

    private Job JobOf(ResourceClaim r) => _jobs.Single(j => j.Id == r.Resource);
    private long Reserved(Applicant[] all) => all.Where(a => a.Claim.Phase == "Held").Sum(a => (long)JobOf(a.Claim).PayFen);

    [Query("audit", Description = "核对公共预算与所有成员的工单"), Export]
    private EmployerView Audit(PluginQueryContext ctx)
    {
        var all = _desk.Read(ctx.States);
        return new(ctx.States.Get(_cash), Reserved(all), ctx.States.Get(_ledger), ctx.States.Get(_last), all);
    }

    private static int Paid(Payroll line, long window) => line.Window == window ? line.Units : 0;
    private static int Held(IEnumerable<Applicant> people, Job j, long window) =>
        people.Count(p => p.Claim.Phase == "Held" && p.Claim.Resource == j.Id && j.Shift!.Window(p.Claim.At) == window);

    private Vacancy[] Board(long cash, Payroll[] ledger, Applicant[] people)
    {
        long free = cash - Reserved(people);
        return _jobs.Select((j, i) =>
        {
            var pending = people.Where(p => p.Claim.Phase == "Held" && p.Claim.Resource == j.Id).ToArray();
            long? window = pending.Length > 0 && j.Shift is { } s ? s.Window(pending[0].Claim.At) : ledger[i].Window;
            int taken = window is { } w ? Paid(ledger[i], w) : 0;
            return new Vacancy(j.Id, free >= j.PayFen, window, taken + pending.Length, pending.Length);
        }).ToArray();
    }

    // 名额与资金是两种不同的稀缺性。若丙独自接了另一岗，不能让甲乙争一岗的轮候每次回到甲。
    // 先按各岗顺位取出本班装得下的申请。预算不足时，各岗只派队首参与资金池轮转。
    private void Allocate(PluginTransactionContext ctx, Applicant[] people, long cash, Payroll[] ledger)
    {
        var waiting = people.Where(a => a.Claim.Phase == "Pending").ToArray();
        var queues = new List<Queue<Applicant>>();
        for (int i = 0; i < _jobs.Length; i++)
        {
            var job = _jobs[i];
            var line = _desk.Line(waiting.Where(p => p.Claim.Resource == job.Id), ledger[i].Last);
            if (line.Length == 0) continue;
            int seats = line.Length;
            if (job.Shift is { } shift)
            {
                long w = shift.Window(line[0].Claim.At);
                seats = shift.Limit - Paid(ledger[i], w) - Held(people, job, w);
            }
            if (seats > 0) queues.Add(new(line.Take(seats)));
        }

        int eligible = queues.Sum(q => q.Count);
        long free = cash - Reserved(people);
        string last = ctx.States.Get(_last);
        List<Applicant> approved = [];
        while (queues.Count != 0)
        {
            var head = _desk.Line(queues.Select(q => q.Peek()), last)[0];
            var job = JobOf(head.Claim);
            if (free >= job.PayFen)
            {
                approved.Add(head);
                free -= job.PayFen;
                last = head.Member;
                queues.Single(q => q.Peek() == head).Dequeue();
                queues.RemoveAll(q => q.Count == 0);
            }
            else
            {
                // 同岗价格相同，本轮余款也只会减少。移除该队不妨碍别的岗位使用剩余预算。
                queues.RemoveAll(q => q.Peek() == head);
            }
        }
        if (approved.Count > 0 && approved.Count < eligible) ctx.States.Set(_last, last);
        for (int i = 0; i < ledger.Length; i++)
        {
            var job = ledger[i].Job;
            var granted = approved.Where(a => a.Claim.Resource == job).ToArray();
            if (granted.Length > 0 && granted.Length < waiting.Count(a => a.Claim.Resource == job))
                ledger[i] = ledger[i] with { Last = granted[^1].Member };
        }
        foreach (var a in waiting) _desk.Resolve(ctx, a, approved.Contains(a));
    }

    private void Settle(PluginTransactionContext ctx, TimeSpan duration)
    {
        var people = _desk.Read(ctx.States);
        var ledger = ctx.States.Get(_ledger);
        long cash = ctx.States.Get(_cash);
        foreach (var a in people.Where(p => p.Claim.Phase == "Taken" && p.Claim.Changed == ctx.Now.Ticks))
        {
            int index = Array.FindIndex(_jobs, j => j.Id == a.Claim.Resource);
            var job = _jobs[index];
            var before = ledger[index];
            long? window = job.Shift?.Window(a.Claim.At);
            ledger[index] = new(job.Id, window, window is { } w ? Paid(before, w) + 1 : 0, checked(before.Total + 1), before.Last);
            cash = checked(cash - job.PayFen);
        }
        if (cash != ctx.States.Get(_cash)) ctx.States.Set(_cash, cash);
        if (people.Any(a => a.Claim.Phase == "Pending"))
        {
            Allocate(ctx, people, cash, ledger);
            people = _desk.Read(ctx.States);
        }
        if (!ledger.SequenceEqual(ctx.States.Get(_ledger))) ctx.States.Set(_ledger, ledger);

        var board = Board(cash, ledger, people);
        if (board.SequenceEqual(ctx.States.Get(_board))) return;
        ctx.States.Set(_board, board);
        _desk.Notify(ctx);
    }

    private void Validate(TransitionContext c)
    {
        var people = _desk.Read(c.Current);
        var ledger = c.Current.Get(_ledger);
        var before = c.Before.Get(_ledger);
        long cash = c.Current.Get(_cash);
        var paid = people.Where(p => p.Claim.Phase == "Taken" && p.Claim.Changed == c.Now.Ticks && c.Duration > TimeSpan.Zero).ToArray();
        long spent = 0;
        for (int i = 0; i < ledger.Length; i++)
        {
            var j = _jobs[i];
            var row = ledger[i];
            var receipts = paid.Where(a => a.Claim.Resource == j.Id).ToArray();
            if (row.Job != j.Id || row.Total - before[i].Total != receipts.Length ||
                receipts.Length == 0 && (before[i] with { Last = row.Last }) != row ||
                before[i].Last != row.Last && !people.Any(p => p.Member == row.Last &&
                    p.Claim.Resource == j.Id && p.Claim.Phase == "Held" && p.Claim.Changed == c.Now.Ticks))
                throw new InvalidOperationException("全局计件数量与各人的实际交付不符。");
            spent = checked(spent + row.Total * j.PayFen);
            if (j.Shift is not { } s) continue;
            if (row.Units > s.Limit || receipts.Any(a => s.Window(a.Claim.At) != row.Window) ||
                receipts.Length > 0 && row.Units != Paid(before[i], row.Window!.Value) + receipts.Length)
                throw new InvalidOperationException("班次实际工资与额度不符。");
            foreach (var a in people.Where(p => p.Claim.Phase == "Held" && p.Claim.Resource == j.Id))
            {
                long w = s.Window(a.Claim.At);
                if (Paid(row, w) + Held(people, j, w) > s.Limit || c.Now.Ticks - w >= s.Length)
                    throw new InvalidOperationException("工单超额占用或跨过了原班。");
            }
        }
        if (cash < Reserved(people) || checked(cash + spent) != _initial ||
            c.Before.Get(_cash) - cash != paid.Sum(a => (long)JobOf(a.Claim).PayFen) ||
            c.Duration.Ticks > 0 && !Board(cash, ledger, people).SequenceEqual(c.Current.Get(_board)))
            throw new InvalidOperationException("雇主的实际工资、预留款或剩余预算不相符。");
    }
}
