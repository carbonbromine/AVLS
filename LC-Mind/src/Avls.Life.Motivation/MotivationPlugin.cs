// ============================================================================
// 模块分层：Domain / 外部动机与问题形成插件（Avls.Life.Motivation）
// 文件职责：接收授权事实，按单次心理线索复核，在根事务草稿中推进本地发送游标。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Mind.Sdk;

namespace Avls.Life.Motivation;

/// <summary>按角色实例装配的动机插件，只依赖明确授予的心理线索和 Mind 提案写入端口。</summary>
/// <remarks>仅注册局部快照和发送状态。无需读取任何 Mind 状态、队列、结果或许可。</remarks>
[Plugin("motive.goal", Version = "1.0")]
public sealed partial class MotivationPlugin : IAvlsPlugin
{
    private readonly MotiveBinding _binding;
    private readonly IQuestionRule _rule;
    // 只共享不可变的状态声明，目标版本和提案游标始终从当前帧取得。
    private static readonly StateRef<MotiveSnapshot> _state = StateRef.Define("motive_v2", MotiveSnapshot.Capture(new()));
    private static readonly DeadlineRule DefaultRule = new();

    /// <summary>冻结一个来源通道和一种纯判断策略。</summary>
    /// <param name="binding">身份、个人偏好、可选依赖与提案编号起点。</param>
    /// <param name="rule">仅接收本地快照的无副作用策略。缺省使用报告时限比较。</param>
    public MotivationPlugin(MotiveBinding binding, IQuestionRule? rule = null)
    {
        static bool Key(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 64;
        ArgumentNullException.ThrowIfNull(binding);
        if (!Key(binding.Source) || !Key(binding.Supervisor) || binding.Source == binding.Supervisor ||
            !Key(binding.Instance) || !Key(binding.Channel) || !Key(binding.Subject) ||
            binding.Epoch < 1 || binding.FirstProposalNo < 1 || binding.Importance is < 0 or > 100 ||
            binding.Confidence is < 0 or > 100 || binding.Friction is < 0 or > 100 ||
            binding.UseCue && binding.Supervisor == "psy.state")
            throw new ArgumentException("动机来源、权限、通道或个人参数无效。", nameof(binding));
        _binding = binding;
        _rule = rule ?? DefaultRule;
        if (binding.UseCue && _rule is IObjectiveReviewRule)
            throw new ArgumentException("同一目标的客观时钟与心理提问只允许选用其一。", nameof(rule));
    }

    private static MotiveState Load(PluginReadContext ctx) =>
        ctx.States.Get(_state).Restore();

    private static void Save(PluginTransactionContext ctx, MotiveState state) =>
        ctx.States.Set(_state, MotiveSnapshot.Capture(state));

    /// <summary>分别声明受限输入、调试读取、可选心理投影与逐项提案写入依赖。</summary>
    /// <param name="builder">当前插件的装配器。</param>
    public void Configure(PluginBuilder builder)
    {
        // 本类的只读状态字段由 SDK 生成的 Declare 统一注册。
        builder.Grant("observe", _binding.Source, Access.Invoke);
        builder.Grant("inspect", _binding.Supervisor, Access.Query);
        if (_binding.UseCue)
        {
            builder.RequireQuery<CueView>("psy.state.cue");
            builder.Grant("recall", "psy.state", Access.Invoke);
        }
        if (!_binding.CanPropose) return;
        builder.RequireCommand<ProposalArgs, WriteAck>("lc.mind.propose");
        if (_binding.CanUpdate) builder.RequireCommand<ProposalArgs, WriteAck>("lc.mind.update");
        if (_binding.CanWithdraw) builder.RequireCommand<WithdrawArgs, WriteAck>("lc.mind.withdraw");
    }

    [Transaction("observe", Description = "登记授权目标与工作量变化"), Export]
    private WriteAck Observe(PluginTransactionContext ctx,
        [Description("当前实例的完整事实快照")] GoalObservation observation)
    {
        if (ctx.Caller != _binding.Source) return new(0, 0, "Denied");
        var state = Load(ctx);
        var prior = state.Last;
        var rejection = MotiveState.Rejection(prior, observation);
        if (rejection != null) return new(0, 0, rejection);

        // 接收方只向事实源确认输入。是否想起、是否提问和 Mind 的登记号不回传。
        if (_rule is IObjectiveReviewRule clock)
            return ObserveObjective(ctx, state, observation, clock);
        if (state.Pending is { } pending) ctx.CancelReservation(pending.Ticket);
        state = state with
        {
            Last = observation,
            KnownAt = observation.NoticeClock ? ctx.Now.Ticks : state.KnownAt,
            Pending = null
        };
        Evaluate(ctx, state, observation);
        return new(0, 0, "Applied");
    }

    private WriteAck ObserveObjective(PluginTransactionContext ctx, MotiveState state,
        GoalObservation input, IObjectiveReviewRule clock)
    {
        long now = ctx.Now.Ticks;
        bool active = input.Active && input.DueAt > now;
        long at = active ? clock.ReviewAt(input) : 0;
        if (active && at >= input.DueAt) return new(0, 0, "Invalid");
        string? token = null;
        // 替换预约时先取得新凭据。若容量不足，保留旧快照供来源用相同序号重试。
        if (at > now)
        {
            var batch = ctx.TryScheduleBatch(new ScheduleItem("objective", TimeSpan.FromTicks(at),
                new { sequence = input.Sequence }));
            if (batch.Status != BatchStatus.Accepted) return new(0, 0, "Busy");
            token = ctx.BindReservation(batch.Work[0]);
        }
        if (state.ReviewTicket is { } ticket) ctx.CancelReservation(ticket);
        if (state.Pending is { } pending) ctx.CancelReservation(pending.Ticket);
        state = state with { Last = input, KnownAt = now, Pending = null,
            ReviewAt = token == null ? null : at, ReviewTicket = token };
        if (active && token == null)
            Evaluate(ctx, state with { Reviews = checked(state.Reviews + 1) }, input);
        else
            Save(ctx, ProposalDelivery.Close(ctx, _binding, state));
        return new(0, 0, "Applied");
    }

    [Transaction("objective", Modes = Access.Schedule)]
    private void Objective(PluginTransactionContext ctx, long sequence)
    {
        var state = Load(ctx);
        if (_rule is not IObjectiveReviewRule || state.Last is not { Active: true } last ||
            last.Sequence != sequence || state.ReviewAt is not long due || due > ctx.Now.Ticks) return;
        Evaluate(ctx, state with { KnownAt = ctx.Now.Ticks, ReviewTicket = null, ReviewAt = null,
            Reviews = checked(state.Reviews + 1) }, last);
    }

    [Transaction("recall", Description = "为私有回想预约一次独立复核"), Export]
    private WriteAck Recall(PluginTransactionContext ctx)
    {
        if (!_binding.UseCue || ctx.Caller != "psy.state") return new(0, 0, "Denied");
        // 通知栈中不反查心理草稿。下一刻度才读取已提交投影，重复通知合并到一个预约。
        var state = Load(ctx);
        if (!state.Scheduled)
        {
            if (ctx.Now == TimeSpan.MaxValue ||
                ctx.TryScheduleBatch(new ScheduleItem("review", ctx.Now + TimeSpan.FromTicks(1))).Status
                    != BatchStatus.Accepted) return new(0, 0, "Busy");
            Save(ctx, state with { Scheduled = true });
        }
        return new(0, 0, "Scheduled");
    }

    [Transaction("review", Modes = Access.Schedule)]
    private void Review(PluginTransactionContext ctx)
    {
        var state = Load(ctx) with { Scheduled = false };
        if (state.Last is { } last && state.Pending is null) Evaluate(ctx, state, last);
        else Save(ctx, state);
    }

    private void Evaluate(PluginTransactionContext ctx, MotiveState state, GoalObservation input)
    {
        var now = ctx.Now.Ticks;
        if (state.Active is { } old && now >= old.ExpiresAt) state = state with { Active = null };
        if (!input.Active || now >= input.DueAt)
        {
            Save(ctx, ProposalDelivery.Close(ctx, _binding, state));
            return;
        }

        // 只有最新且有效的本对象线索可以开启新一次比较。未获关注不等于旧目标已完成。
        state = state with { Drive = MotiveState.DriveFor(_binding, input) };
        if (_binding.UseCue)
        {
            var cue = ctx.Query(new("psy.state.cue")).Result.ReadAs<CueView>();
            if (cue.Status != "View" || cue.Instance != _binding.Instance ||
                cue.Revision <= state.SeenCue || cue.ExpiresAt <= now)
            {
                Save(ctx, state with { Status = "NoCue" });
                return;
            }
            state = state with { SeenCue = cue.Revision };
            if (!cue.Focused)
            {
                Save(ctx, state with { Status = "NoCue" });
                return;
            }
        }

        long minutes = state.KnownAt is long at ? (input.DueAt - at) / TimeSpan.TicksPerMinute : -1;
        var choice = _rule.Evaluate(_binding, input, minutes, state.Active?.Question ?? "");
        var next = ProposalDelivery.Apply(ctx, _binding, state, choice, input.DueAt);
        Save(ctx, next);
    }

    [Transaction("retry", Modes = Access.Schedule)]
    private void Retry(PluginTransactionContext ctx, long sequence, int attempt)
    {
        var state = Load(ctx);
        if (state.Pending is not { } pending || state.Last?.Sequence != sequence || pending.Attempt != attempt)
            return;
        var next = ProposalDelivery.Retry(ctx, state, pending);
        Save(ctx, next);
    }

    [Query("inspect", Description = "核验动机插件自身的局部判断和发送记录"), Export]
    private MotiveView Inspect(PluginQueryContext ctx)
    {
        var state = Load(ctx);
        var active = state.Active is { } old && old.ExpiresAt > ctx.Now.Ticks ? old : null;
        return new(state.Last?.Sequence ?? 0, state.Drive, state.Question, active?.ProposalNo ?? 0,
            active?.Version ?? 0, state.Submitted, state.Updated, state.Withdrawn, state.Status,
            state.ReviewAt, state.Reviews);
    }
}
