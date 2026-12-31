// ============================================================================
// 模块分层：Plugin / 外部心理状态（Avls.Life.Psyche）
// 文件职责：分别授权事实写入、最小线索读取与监督查询，维护私有提醒和可选结果反馈。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Mind.Sdk;

namespace Avls.Life.Psyche;

/// <summary>在独立插件内折算一份承诺的主观感受。既不接管核心注意力，也不持有行动权限。</summary>
[Plugin("psy.state", Version = "1.0")]
public sealed partial class PsychePlugin : IAvlsPlugin
{
    private readonly PsycheOptions _options;
    // StateRef 只含初值与只读契约。每个宿主仍独立注册状态和读写授权。
    private static readonly StateRef<PsycheSnapshot> _state = StateRef.Define("private_state_v2", PsycheSnapshot.Empty);
    private static readonly StateRef<RecallTicket> _ticket = StateRef.Define("recall_ticket", new RecallTicket());
    private static readonly StateRef<ResultFeedback> _feedback = StateRef.Define("result_feedback", new ResultFeedback());
    private static readonly StateRef<bool> _cueRevoked = StateRef.Define("cue_revoked", false);

    /// <summary>固定来源、角色实例和各方向权限。可在未安装认知与动机插件时独立运行。</summary>
    /// <param name="options">由宿主明确授予的权限及该角色的初始评价。</param>
    public PsychePlugin(PsycheOptions options)
    {
        static bool Key(string? value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 64;
        ArgumentNullException.ThrowIfNull(options);
        if (!Key(options.Source) || !Key(options.Instance) || !Key(options.Supervisor) ||
            options.Profile is not { Importance: >= 0 and <= 100, Confidence: >= 0 and <= 100,
                Uncertainty: >= 0 and <= 100, EstimateMinutes: > 0 } || options.CueLifetimeTicks <= 0 ||
            options.CueReader != null && (!Key(options.CueReader) || options.CueReader == options.Supervisor) ||
            options.CueAdministrator is { } admin && (!Key(admin) || options.CueReader == null ||
                admin == options.Source || admin == options.CueReader) ||
            options.ResultAlias != null && !Key(options.ResultAlias) ||
            options.AllowDerived && (options.ResultAlias == null || options.CueReader == null) ||
            options.NotifyRecall && (!options.AutoRecall || options.CueReader != "motive.goal" ||
                                     options.CueLifetimeTicks <= 1))
            throw new ArgumentException("心理状态绑定、权限或参数无效。", nameof(options));
        _options = options;
    }

    private PsycheState Load(PluginReadContext ctx) =>
        ctx.States.Get(_state).Restore(_options.Instance);

    private static void Save(PluginTransactionContext ctx, PsycheState state) =>
        ctx.States.Set(_state, PsycheSnapshot.Capture(state));

    /// <summary>逐项声明输入、输出和可选依赖。任何读取者都不直接访问私有状态槽。</summary>
    /// <param name="builder">当前心理插件的装配器。</param>
    public void Configure(PluginBuilder builder)
    {
        builder.Grant("observe", _options.Source, Access.Invoke);
        builder.Grant("inspect", _options.Supervisor, Access.Query);
        if (_options.CueReader is string reader)
            builder.Grant("cue", reader, Access.Query);
        if (_options.CueAdministrator is string admin)
            builder.Grant("revoke_cue", admin, Access.Execute);
        if (_options.ResultAlias != null)
        {
            builder.RequireQuery<ReadArgs, ResultView>("lc.mind.problem_result");
            builder.Grant("feedback", _options.Source, Access.Invoke);
        }
        if (_options.NotifyRecall) builder.RequireCommand<WriteAck>("motive.goal.recall");
    }

    [Transaction("observe", Description = "接收获准的承诺或环境变化"), Export]
    private WriteAck Observe(PluginTransactionContext ctx, [Description("来源观察")] PsycheInput input)
    {
        if (ctx.Caller != _options.Source || input.Instance != _options.Instance)
            return new(0, input.Sequence, "Denied");
        var state = Load(ctx);
        long now = ctx.Now.Ticks;
        if (input.Sequence < 1 || input.Hint is < 0 or > 100 || input.Attraction is < 0 or > 100 ||
            input.EstimateFloor < 0 || input.Active && input.Until <= now)
            return new(0, input.Sequence, "Invalid");
        if (state.Last is { } last)
        {
            if (input.Sequence == last.Sequence)
                return new(0, input.Sequence, last == input ? "Recorded" : "Conflict");
            if (input.Sequence < last.Sequence || !last.Active)
                return new(0, input.Sequence, "Stale");
        }

        // 没有读取别名的装配没有反馈写入口。已授权的反馈仍逐次核验当前版本和到期点。
        ResultFeedback? feedback = _options.ResultAlias is null ? null : ctx.States.Get(_feedback);
        bool invalidate = !input.Active || input.Until != state.Last?.Until || input.EstimateFloor > state.Estimate;
        double relief = invalidate ? 0 : feedback?.Relief(ctx) ?? 0;
        var next = state.Observe(input, _options, now, relief);
        if (_options.AutoRecall && !Arm(ctx, next)) return new(0, input.Sequence, "Busy");
        Save(ctx, next);
        if (feedback is { Until: not 0 } && relief <= 0)
            ctx.States.Set(_feedback, feedback.Invalidate());
        return new(0, input.Sequence, "Recorded");
    }

    private bool Arm(PluginTransactionContext ctx, PsycheState state)
    {
        // 私有时钟只依据不含反馈的基础趋势。未获派生权限的反馈不能改变对外通知时序。
        var current = ctx.States.Get(_ticket);
        long now = ctx.Now.Ticks;
        long? due = null;
        if (state.Active(now) && !state.PlainFocus && state.Last is { } input &&
            PressureModel.RecallAfter(state.Baseline, state.Level, input.Attraction) is { } delay &&
            delay.Ticks < input.Until - now)
            due = now + delay.Ticks;
        if (current.Due == due) return true;
        long generation = checked(current.Generation + 1);
        string? token = null;
        if (due is long at)
        {
            var batch = ctx.TryScheduleBatch(new ScheduleItem("recall", TimeSpan.FromTicks(at), new { generation }));
            if (batch.Status != BatchStatus.Accepted) return false;
            token = ctx.BindReservation(batch.Work[0]);
        }
        if (current.Token != null) ctx.CancelReservation(current.Token);
        ctx.States.Set(_ticket, new(generation, due, token));
        return true;
    }

    [Transaction("recall", Modes = Access.Schedule)]
    private void Recall(PluginTransactionContext ctx, long generation)
    {
        var ticket = ctx.States.Get(_ticket);
        long now = ctx.Now.Ticks;
        if (ticket.Generation != generation || ticket.Due is not long due || due > now) return;
        ctx.States.Set(_ticket, new(generation));
        var state = Load(ctx);
        if (!state.Active(now)) return;
        double relief = ctx.States.Get(_feedback).Relief(ctx);
        var next = state.Recall(now, relief, _options.CueLifetimeTicks);
        Save(ctx, next);
        if (_options.NotifyRecall && !ctx.States.Get(_cueRevoked) &&
            (_options.AllowDerived ? next.PrivateFocus : next.PlainFocus))
        {
            // 目标只登记自己的私有检查。下一根事务再按授权重新读取线索。
            ctx.Invoke(new("motive.goal.recall"), failure: FailureMode.Optional);
        }
    }

    [Transaction("feedback", Description = "按单题别名核验有效的认知摘要"), Export]
    private WriteAck Feedback(PluginTransactionContext ctx, [Description("已授权问题的定位信息")] ReadKey request)
    {
        if (ctx.Caller != _options.Source || _options.ResultAlias == null || request.Alias != _options.ResultAlias ||
            request.ProposalNo < 1 || request.Version < 1) return new(0, 0, "Denied");
        if (Load(ctx).Active(ctx.Now.Ticks))
            ctx.States.Set(_feedback, ctx.States.Get(_feedback).Consume(ctx, request));
        // 触发者没有结果读权。不存在、已读取、被隐藏和有效的结果返回同一回执。
        return new(0, 0, "Checked");
    }

    [Transaction("revoke_cue", Modes = Access.Execute, Description = "停止对外披露本实例的关注线索"), Export]
    private bool RevokeCue(PluginTransactionContext ctx)
    {
        if (ctx.Caller != _options.CueAdministrator) return false;
        ctx.States.Set(_cueRevoked, true);
        return true;
    }

    [Query("cue", Description = "读取指定承诺的有期限关注线索"), Export]
    private CueView Cue(PluginQueryContext ctx)
    {
        if (ctx.Caller != _options.CueReader || _options.CueAdministrator is not null && ctx.States.Get(_cueRevoked))
            return new("Hidden", "", 0, false, 0);
        var s = Load(ctx);
        if (!s.Active(ctx.Now.Ticks) || ctx.Now.Ticks >= s.CueUntil)
            return new("Hidden", "", 0, false, 0);
        bool usePrivate = _options.AllowDerived && ctx.States.Get(_feedback).Relief(ctx) > 0;
        return new("View", _options.Instance, s.CueRevision, usePrivate ? s.PrivateFocus : s.PlainFocus, s.CueUntil);
    }

    [Query("inspect", Description = "只读核对私有感受、临时缓解和本角色的回想次数"), Export]
    private PsycheView Inspect(PluginQueryContext ctx)
    {
        var s = Load(ctx);
        long now = ctx.Now.Ticks;
        if (!s.Active(now) || s.Last is not { } input)
            return new(s.Last?.Sequence ?? 0, 0, 0, 0, false, 0, null, s.Recalls);
        double baseline = s.PressureAt(now);
        double relief = ctx.States.Get(_feedback).Relief(ctx);
        double pressure = Math.Max(0, baseline - relief);
        double attention = PressureModel.Attention(pressure, now == s.At ? s.Hint : 0, input.Attraction);
        return new(input.Sequence, baseline, pressure, attention, relief > 0 ? s.PrivateFocus : s.PlainFocus,
            relief, ctx.States.Get(_ticket).Due, s.Recalls);
    }
}
