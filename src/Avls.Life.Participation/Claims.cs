// ============================================================================
// 模块分层：Domain / Participation（Avls.Life.Participation）
// 文件职责：把同刻提出的资源申请与实际领取分开，按原参与会话校验赢得、落选、中止和交付。
// ============================================================================

using Avls.Framework;

namespace Avls.Life.Participation;

/// <summary>单一业务位置最近一份申请，所属人由状态的内核所有者确定。</summary>
/// <param name="Key">本人的 Activity 尝试键。零表示从未申请。</param>
/// <param name="Resource">业务方自己的资源标识。</param>
/// <param name="Purpose">提供者实际开始的操作类型。</param>
/// <param name="Units">本次不可拆分的数量。</param>
/// <param name="At">提出申请的绝对刻度。</param>
/// <param name="Phase">申请、占用、落选、释放或兑现。</param>
/// <param name="Changed">最近一次状态变动的绝对刻度。</param>
public sealed record ResourceClaim(long Key, string Resource, string Purpose, int Units, long At, string Phase, long Changed)
{
    internal static ResourceClaim Empty => new(0, "", "", 0, 0, "None", 0);
}

/// <summary>某业务所有者对一个公共分配方的申请口。一人一个位置，可连续申请，不能复用原键。</summary>
/// <param name="service">本业务唯一的分配方。</param>
/// <param name="clock">记录这次真实参与的原时钟。</param>
public sealed class ClaimPort(string service, ParticipationClock clock)
{
    private readonly StateRef<ResourceClaim> _claim = StateRef.Define("claim", ResourceClaim.Empty);

    /// <summary>投影最小申请，不向分配方授予个人状态的通用读权。</summary>
    /// <param name="b">使用者本身的声明作用域。</param>
    public void Register(PluginBuilder b)
    {
        b.RegisterState(_claim);
        b.GrantRead(_claim, service);
        b.Grant("allocation", service, Access.Invoke);
        b.Grant("refresh", service, Access.Invoke);
        b.ValidateTransition(Check);
    }

    /// <summary>读取本业务的单个申请。</summary>
    /// <param name="states">受限读取视图。</param>
    /// <returns>当前或最近的申请。</returns>
    public ResourceClaim Read(ReadStates states) => states.Get(_claim);

    /// <summary>只有已经实际开始的操作才能登记，尚未取得任何份额。</summary>
    /// <param name="ctx">参与开始所在的执行帧。</param>
    /// <param name="key">已发放的原尝试键。</param>
    /// <param name="resource">所属资源。</param>
    /// <param name="purpose">真实操作。</param>
    /// <param name="units">不可拆分的数量。</param>
    /// <param name="availableFor">从现在到资源可用窗口结束的时长。到点不再继续参与，交付仍须复核当刻资格。</param>
    public void Apply(PluginTransactionContext ctx, long key, string resource, string purpose, int units = 1,
        TimeSpan? availableFor = null)
    {
        var last = Read(ctx.States);
        if (key <= last.Key || units <= 0 || last.Phase is "Pending" or "Held" ||
            clock.Effective(ctx, key) != 0 || ctx.Caller != "lc.activity")
            throw new InvalidOperationException("缺少新启动的原参与会话。");
        if (availableFor is { } span) clock.LimitAllocation(ctx, key, span);
        ctx.States.Set(_claim, new(key, resource, purpose, units, ctx.Now.Ticks, "Pending", ctx.Now.Ticks));
    }

    /// <summary>接回分配方在下一个刻度给出的结果。失手立即结束本次会话并通知 Activity。</summary>
    /// <param name="ctx">仅允许登记的分配方进入。</param>
    /// <param name="key">原始尝试键。</param>
    /// <param name="won">是否分到所需全部份额。</param>
    /// <returns>已登记的分配结果。</returns>
    public ResourceClaim Decide(PluginTransactionContext ctx, long key, bool won)
    {
        var request = Read(ctx.States);
        if (ctx.Caller != service || request.Key != key || request.Phase != "Pending" || ctx.Now.Ticks - request.At != 1)
            throw new InvalidOperationException("不是原申请的同批裁决。");
        var result = request with { Phase = won ? "Held" : "Denied", Changed = ctx.Now.Ticks };
        ctx.States.Set(_claim, result);
        if (!won) clock.DenyAllocation(ctx, key);
        return result;
    }

    /// <summary>已占用才可兑现。结束其他无关任务不会误释放本申请。</summary>
    /// <param name="ctx">所有者的实际收尾帧。</param>
    /// <param name="key">实际收尾的尝试键。</param>
    /// <param name="taken">是否已实际交付。</param>
    public void Close(PluginTransactionContext ctx, long key, bool taken)
    {
        var request = Read(ctx.States);
        if (request.Key != key || request.Phase is not ("Held" or "Pending"))
        {
            if (taken) throw new InvalidOperationException("交付与申请不符。");
            return;
        }
        if (taken && request.Phase != "Held") throw new InvalidOperationException("未分得的份额不能兑现。");
        ctx.States.Set(_claim, request with { Phase = taken ? "Taken" : "Released", Changed = ctx.Now.Ticks });
    }

    /// <summary>在参与时钟自行到期后归还未完成的占用。</summary>
    /// <param name="ctx">提供者的完成预测。</param>
    public void Expire(PluginTransactionContext ctx)
    {
        var request = Read(ctx.States);
        if (request.Phase is "Pending" or "Held" && clock.Effective(ctx, request.Key) is null)
            Close(ctx, request.Key, false);
    }

    private void Check(TransitionContext c)
    {
        var prior = Read(c.Before);
        var next = Read(c.Current);
        if (prior == next) return;
        bool same = next == (prior with { Phase = next.Phase, Changed = next.Changed });
        bool valid = next.Phase switch
        {
            "Pending" => prior.Phase is not ("Pending" or "Held") && next.Key > prior.Key && next.At == next.Changed,
            "Held" or "Denied" => same && prior.Phase == "Pending" && next.Changed - next.At == 1,
            "Released" => same && prior.Phase is "Pending" or "Held",
            "Taken" => same && prior.Phase == "Held" && c.Duration.Ticks > 0,
            _ => false
        };
        if (!valid || next.Changed != c.Now.Ticks || next.Units < 1)
            throw new InvalidOperationException("申请主体、原键、份额或状态变化不合规。");
    }
}
