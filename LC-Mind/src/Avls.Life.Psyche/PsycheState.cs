// ============================================================================
// 模块分层：Domain / 私有感受状态（Avls.Life.Psyche）
// 文件职责：维护模拟时间上的基础评价、本地关注与不依赖受限结果的平行投影。
// ============================================================================

namespace Avls.Life.Psyche;

// 纯值快照只用于本角色的事务草稿，不能作为跨插件查询返回值。
internal sealed record PsycheState(PsycheInput? Last = null, long At = 0, double Baseline = 0,
    double Level = 0, double? Risk = null, int Estimate = 0, int Hint = 0, bool PlainFocus = false,
    bool PrivateFocus = false, long CueRevision = 0, long CueUntil = 0, long Recalls = 0)
{
    internal bool Active(long now) => Last is { Active: true } && now < Last.Until;

    internal double PressureAt(long now) => PressureModel.Advance(Baseline, Level, TimeSpan.FromTicks(now - At));

    internal PsycheState Observe(PsycheInput input, PsycheOptions options, long now, double relief)
    {
        // 1. 先折算旧区间，再接纳新的主观时间。没有看表时不借用真实时钟补足认知。
        if (!input.Active) return this with { Last = input, CueUntil = 0, PrivateFocus = false, PlainFocus = false };
        int estimate = Math.Max(Math.Max(Estimate, options.Profile.EstimateMinutes), input.EstimateFloor);
        double? risk = input.ClockSeen
            ? Math.Min(100, 100d * estimate * TimeSpan.TicksPerMinute / (input.Until - now))
            : Risk;
        // 时间尚不可知时不建立估时压力曲线。没有风险依据时仍可以响应独立的显著线索。
        double level = risk.HasValue ? PressureModel.Evaluate(options.Profile, risk.Value) : 0;
        double baseline = Risk.HasValue ? PressureAt(now) : level / 2;
        var next = this with { Last = input, Estimate = estimate, Risk = risk };
        return next.Sample(input, baseline, level, now, input.Hint, relief, options.CueLifetimeTicks);
    }

    internal PsycheState Recall(long now, double relief, long lifetime)
    {
        if (Last is not { } prior || !Active(now)) return this;
        // 自主回想不能重新施加已经消失的外界线索，也不能修改来源输入版本。
        return Sample(prior, PressureAt(now), Level, now, 0, relief, lifetime)
            with { Recalls = checked(Recalls + 1) };
    }

    private PsycheState Sample(PsycheInput input, double baseline, double level, long now,
        int hint, double relief, long lifetime)
    {
        double plain = PressureModel.Attention(baseline, hint, input.Attraction);
        double local = PressureModel.Attention(Math.Max(0, baseline - relief), hint, input.Attraction);
        // 2. 独立的迟滞开关保证无派生授权时，连下一次复核也不依赖本地反馈。
        return this with
        {
            At = now, Baseline = baseline, Level = level, Hint = hint,
            PlainFocus = PressureModel.Focus(PlainFocus, plain),
            PrivateFocus = PressureModel.Focus(relief > 0 ? PrivateFocus : PlainFocus, local),
            CueRevision = checked(CueRevision + 1),
            CueUntil = now + Math.Min(lifetime, input.Until - now)
        };
    }
}

internal sealed record RecallTicket(long Generation = 0, long? Due = null, string? Token = null);
