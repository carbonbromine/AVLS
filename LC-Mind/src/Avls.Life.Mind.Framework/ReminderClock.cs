// ============================================================================
// 模块分层：Domain / Plugin Layer - Mind（Avls.Life.Mind.Framework）
// 文件职责：维护每个角色的一份最近预约、正区间补排及过期派发识别。时钟本身由框架推进。
// ============================================================================

using Avls.Framework;
using Avls.Life.Mind.Runtime;

namespace Avls.Life.Mind.Framework;

/// <summary>
/// 仅管理一份有效预约，凭据和日程同根发布。预测器只看定长摘要，
/// 不为每个通道、包或线索各注册一份轮询逻辑。
/// </summary>
internal sealed class ReminderClock
{
    // 只保存最近一项的时刻、代次及物理凭据。预测器依此摘要作常数规模的边界检查。
    private readonly StateRef<Wake> _wake;
    // 日程由状态槽隔离，更新队列与更换预约同根进行。其内容代次与物理预约代次不同。
    private readonly StateRef<Agenda> _agenda;

    /// <summary>冻结装配给定的初始日程。没有初始条件的实例不登记主动唤醒。</summary>
    internal ReminderClock(Agenda initial)
    {
        _agenda = StateRef.Define("agenda", initial);
        _wake = StateRef.Define("wake", Scheduler.Next(initial) is long due
            ? new Wake(State: "Initial", Due: due) : new Wake());
    }

    /// <summary>在受限作用域登记状态和时间回调。预测只报告未被物理预约覆盖的最近边界。</summary>
    internal void Configure(PluginBuilder builder)
    {
        builder.RegisterState(_agenda);
        builder.RegisterState(_wake);
        builder.Predict((ctx, horizon) =>
        {
            // 1. 已排入内核的工作无需重复预测。空闲、阻塞及无法继续正向推进时不报告边界。
            var wake = ctx.States.Get(_wake);
            if (wake.State is not ("Initial" or "NeedsSchedule") ||
                wake.Due is not long due || ctx.Now.Ticks == long.MaxValue) return [];
            // 2. 初始已到期的条件没有启动事务，至下一个正边界核验有效性。
            long at = Math.Max(ctx.Now.Ticks + 1, due);
            return at <= horizon.Ticks ? [new Prediction(TimeSpan.FromTicks(at), "boundary")] : [];
        });
        builder.Coordinate(Coordinate);
    }

    /// <summary>读当前可见的预约快照，调用者不得向外部投影原始取消凭据。</summary>
    internal Wake Current(ReadStates states) => states.Get(_wake);
    /// <summary>读取当前帧的有限日程。队列修改须通过更新入口同步维护预约。</summary>
    internal Agenda Pending(ReadStates states) => states.Get(_agenda);

    /// <summary>在正区间末端恢复尚未安排或已遗失的工作。协调回调不直接运行推理器。</summary>
    private void Coordinate(PluginTransactionContext ctx, TimeSpan duration)
    {
        // 1. 只在正区间边界判断需要恢复的预约，离散输入自行维护待办。
        if (duration <= TimeSpan.Zero) return;
        var wake = Current(ctx.States);
        if (wake.Due is not long due || due > ctx.Now.Ticks) return;
        // 2. 首次预约不耗重试。只有先前的排期尝试失败才增记一次。
        if (wake.State is "Initial" or "NeedsSchedule")
            Schedule(ctx, ctx.Now.Ticks, wake, wake.State == "Initial" ? 0 : wake.Retries + 1);
        else if (wake.State == "Armed" && due <= ctx.BeforeNow.Ticks && ctx.States.GetBefore(_wake) == wake)
        {
            // 3. 终点正好到期的工作仍将独立派发。只恢复起点已经遗失的纯计算。
            if (wake.Ticket is not null) ctx.CancelReservation(wake.Ticket);
            if (wake.Retries >= 3)
                ctx.States.Set(_wake, wake with { State = "Blocked", Ticket = null });
            else Schedule(ctx, ctx.Now.Ticks, wake, wake.Retries + 1);
        }
    }

    /// <summary>提交一份新的日程，并按最小到期时刻复用、撤销或替换物理预约。</summary>
    internal void Update(PluginTransactionContext ctx, Agenda agenda, bool afterStep = false)
    {
        // 1. 先记录日程，最早时刻未变就复用现有工作。回调会重读日程，不携带过期问题号。
        var wake = Current(ctx.States);
        ctx.States.Set(_agenda, agenda);
        long? next = Scheduler.Next(agenda);
        if (next == wake.Due && wake.State == "Armed") return;
        // 2. 即使取消原凭据未成功，替换或清空仍推进代次，防止旧回调误消费新日程。
        if (wake.Ticket is not null) ctx.CancelReservation(wake.Ticket);
        if (next is not long at)
        {
            if (wake.State != "Idle") ctx.States.Set(_wake, new(checked(wake.Generation + 1)));
            return;
        }
        // 3. 同刻只消费一项，余项最早下一 tick 执行，读取时重新检查过期。
        long earliest = afterStep ? checked(ctx.Now.Ticks + 1) : ctx.Now.Ticks;
        Schedule(ctx, Math.Max(at, earliest), wake, 0);
    }

    /// <summary>一次只申请一项私有工作。容量不足时按 1、2、4 模拟秒退避，耗尽后进入阻塞。</summary>
    private void Schedule(PluginTransactionContext ctx, long at, Wake previous, int retry)
    {
        // 1. 每次使用新代次。只有框架接纳后才能绑定该项的私有取消凭据。
        long generation = checked(previous.Generation + 1);
        var batch = ctx.TryScheduleBatch(new ScheduleItem("step", TimeSpan.FromTicks(at), new { generation }));
        if (batch.Status == BatchStatus.Accepted)
        {
            ctx.States.Set(_wake, new(generation, "Armed", at, ctx.BindReservation(batch.Work[0]), retry));
            return;
        }
        // 2. 拒收时尚无有效物理凭据。预算耗尽或剩余时间不足时显式阻塞，避免溢出或无限补排。
        long wait = TimeSpan.TicksPerSecond << retry;
        bool blocked = retry >= 3 || ctx.Now.Ticks > long.MaxValue - wait;
        // 感知已接纳时保留原日程及高水位，下一次重试保留原截止。
        ctx.States.Set(_wake, new(generation, blocked ? "Blocked" : "NeedsSchedule",
            blocked ? at : Math.Max(at, ctx.Now.Ticks + wait), null, retry));
    }

    /// <summary>从当前有效预约中消费至多一项，并计算受截止影响的数量。旧工作只读返回。</summary>
    internal Job? Take(PluginTransactionContext ctx, long generation, out int expired)
    {
        // 1. 旧代次和提前到达的工作不能清除当前预约，过期统计也不得重复计入。
        expired = 0;
        var wake = Current(ctx.States);
        if (wake.State != "Armed" || wake.Generation != generation || wake.Due > ctx.Now.Ticks) return null;
        // 2. 先消费预约，再按已提交的逻辑时刻取出有效项。清理过期项时不计入正常派发的这一项。
        ctx.States.Set(_wake, new(generation));
        var pending = Pending(ctx.States);
        var rest = Scheduler.Take(pending, ctx.Now.Ticks, out var task);
        expired = pending.Jobs.Length - rest.Jobs.Length - (task is null ? 0 : 1);
        // 3. 处理器返回前就登记下一项，随后的推理故障会同时撤销本次消费和补排。
        Update(ctx, rest, true);
        return task;
    }
}
