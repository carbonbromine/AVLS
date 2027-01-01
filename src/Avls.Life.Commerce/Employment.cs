// ============================================================================
// 模块分层：Domain / Commerce（Avls.Life.Commerce）
// 文件职责：把公共雇主提供的空缺与本人的工具、技能、工时和收款事实相接，不授予其他钱包的读权。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Mind;
using Avls.Life.Participation;

namespace Avls.Life.Commerce;

public sealed partial class CommercePlugin
{
    private readonly ClaimPort? _contract;
    private void RegisterEmployment(PluginBuilder b)
    {
        if (_contract is null) return;
        _contract.Register(b);
        b.RequireState<Vacancy[]>("employer.board");
        b.RequireState<string>("employer.terms");
        string terms = EmployerPlugin.Agreement(_jobs, _initialTreasury);
        b.Constraint(c =>
        {
            if (c.States.Get<string>("employer.terms") != terms)
                throw new InvalidOperationException("雇主与个人岗位约定不一致。");
        });
    }

    private static Vacancy Notice(PluginReadContext ctx, Job job) =>
        ctx.States.Get<Vacancy[]>("employer.board").Single(p => p.Job == job.Id);

    private bool Funded(PluginReadContext ctx, Accounts a, Job j) =>
        _contract is null ? a.Treasury >= j.PayFen : Notice(ctx, j).Funded;

    private int LeftHere(PluginReadContext ctx, Accounts a, Job job, long window)
    {
        if (_contract is null) return Left(a, job, window);
        var state = Notice(ctx, job);
        return job.Shift!.Limit - (state.Window == window ? state.Occupied : 0);
    }

    [Transaction("allocation", Description = "按原工作键接收公共雇主对同刻申请的裁决"), Export]
    private void Allocation(PluginTransactionContext ctx, [Description("原工作键")] long key,
        [Description("是否取得工资预留和真实份额")] bool won)
    {
        var attendance = OpenAttendance(ctx);
        var bid = _contract!.Decide(ctx, key, won);
        if (won) return;
        if (attendance is not null) LoseShift(ctx, attendance, "Outbid");
        else
        {
            string title = _jobs.Single(j => j.Id == bid.Resource).Title;
            ctx.Convey(new("receipt", Revision(ctx), $"我也申请了{title}，这次没排上，没有开工或领钱。",
                86, 2 * WorkShift.Minute, [], -18));
        }
    }

    [Transaction("refresh", Description = "有真实的公共岗位变化，按本人的资格重新展示"), Export]
    private void RefreshVacancies(PluginTransactionContext ctx)
    {
        if (ctx.States.Get(_revision) == 0) return;
        if (HasShifts) RefreshShiftBoard(ctx);
        else if (!Occupied(ctx)) Publish(ctx);
    }

    // 个人工作位置受原参与占用。不能因外界变化更新版本，导致本人暂停后失去仍有效的原凭据。
    private bool Occupied(PluginReadContext ctx) => _jobs.Any(j =>
        _clock.IsOpen(ctx, "s_" + j.Id) || _clock.IsOpen(ctx, "w_" + j.Id));

    private long SharedWage(TransitionContext c, Accounts old, Accounts now)
    {
        var previous = _contract!.Read(c.Before);
        var current = _contract.Read(c.Current);
        bool taken = current != previous && current.Phase == "Taken";
        long wage = checked(Measure(now) - Measure(old));
        if (now.Treasury != 0 || wage != (taken ? _jobs.Single(j => j.Id == current.Resource).PayFen : 0) ||
            taken && (now.Recent.LastOrDefault() is not { } item || item.Job != current.Resource ||
                item.At != c.Now.Ticks || item.OperationKey != current.Key || current.Units != 1))
            throw new InvalidOperationException("工资必须与本人的原始工单一一对应。");
        return wage;
    }
}
