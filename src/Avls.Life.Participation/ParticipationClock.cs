// ============================================================================
// 模块分层：Domain / Participation（Avls.Life.Participation）
// 文件职责：复用提供者私有的按键计时和证据发布规则，不拥有活动分配或业务结算权。
// ============================================================================

using System.Globalization;
using Avls.Framework;
using Avls.Life.Activity;

namespace Avls.Life.Participation;

/// <summary>受保护的单目标参数，均由可信链条注入。</summary>
/// <param name="Target">冻结机会指向的局部对象。</param>
/// <param name="OperationKey">由 Activity 签发、非零的原尝试键。</param>
public sealed record TargetInput(string Target, long OperationKey);

/// <summary>单步提供者的有限回执，不包含业务私有数据。</summary>
/// <param name="Status">开始、完成或需重选的固定分类。</param>
/// <param name="SessionId">会话标识，拒绝或瞬时动作时为空。</param>
public sealed record EffectResult(string Status, string SessionId)
{
    /// <summary>当前条件不允许完成该请求，需由角色重新选择。</summary>
    /// <value>无会话、无成功语义的业务结果。</value>
    public static EffectResult Declined => new("Declined", "");

    /// <summary>业务在本根中已发生，随整根一起发布。</summary>
    /// <value>无需后续投入的完成回执。</value>
    public static EffectResult Done => new("Done", "");
}

/// <summary>每个业务插件可组合一个有界时钟，默认单会话。主动过程按真实获配区间累计，被动过程按旅程经过时间累计。</summary>
/// <remarks>只声明宿主插件自己的状态与预测器，绝不创建第二条排期队列。提供者必须实现私有 finish 预测命令。</remarks>
public sealed class ParticipationClock
{
    private sealed record Period(string Id, string Target, long Key, long Remaining, long Deadline, long Required);
    private readonly StateRef<Period[]> _period = StateRef.Define<Period[]>("period", []);
    private readonly int _capacity;
    private readonly StateRef<Evidence> _evidence = StateRef.Define<Evidence>("evidence", new([], []));
    private readonly string _view;
    private readonly bool _passive;
    private readonly bool _interruptible;
    private readonly bool _resumable;

    /// <summary>绑定提供者自己的授权投影。</summary>
    /// <param name="provider">实际插件名。</param>
    /// <param name="passive">为真时受理后的过程无需持续参与。</param>
    /// <param name="interruptible">主动会话的提供者另外实现了 interrupt 事务时才开启。</param>
    /// <param name="resumable">业务方允许主动让出参与，保留未完成的投入直到原收尾期限。须同时支持提前结束。</param>
    /// <param name="capacity">一个提供者可同时保留的不同目标数，一至五。多位置须明确允许保留投入。</param>
    public ParticipationClock(string provider, bool passive = false, bool interruptible = false, bool resumable = false,
        int capacity = 1)
    {
        if (passive && interruptible) throw new ArgumentException("被动过程不能开放主动中断。", nameof(interruptible));
        if (resumable && !interruptible) throw new ArgumentException("保留进度还须允许放弃原会话。", nameof(resumable));
        if (capacity is < 1 or > 5 || capacity > 1 && !resumable)
            throw new ArgumentOutOfRangeException(nameof(capacity), "多会话须支持保留，容量为一至五。");
        _capacity = capacity;
        _resumable = resumable;
        _view = "lc.activity.alloc_" + provider.Replace('.', '_');
        _passive = passive;
        _interruptible = interruptible;
    }

    /// <summary>声明单目标持续业务，允许拒绝但没有自动替代动作。</summary>
    /// <param name="key">唯一动作键。</param>
    /// <param name="command">提供者的固定能力。</param>
    /// <param name="mode">开始和主动持续的资源要求。</param>
    /// <returns>装配时冻结的动作声明。</returns>
    public ActionBinding Bind(string key, string command, Mode mode) =>
        ActionBinding.For<TargetInput, EffectResult>(new(key, command, [mode],
            [new("Started", _passive ? Effect.Accepted : Effect.Running), new("Declined", Effect.Choose)],
            TargetField: "target", IdPath: "sessionId") { InterruptCommand = _interruptible ? "interrupt" : null });

    /// <summary>向提供者的声明表注册状态、演化和准确的完成时间边界。</summary>
    /// <param name="builder">该业务插件自己的作用域，实例只能注册一次。</param>
    public void Register(PluginBuilder builder)
    {
        builder.RegisterState(_period);
        builder.RegisterState(_evidence);
        builder.GrantRead(_evidence, "lc.activity");
        if (_interruptible) builder.Grant("interrupt", "lc.activity", Access.Invoke);
        builder.RequireCommand("lc.activity.signal");
        if (!_passive) builder.RequireState<GrantView>(_view);
        builder.Predict(Predict);
        builder.EvolveFromBefore(Accumulate);
    }

    private bool Participating(ReadStates states, Period period) => _passive ||
        states.Get<GrantView>(_view).Items.Any(g => g.SessionId == period.Id);

    // 先按区间起点判断正式会话。截止时刻即使没有投入也必须收尾，避免遗留空转会话。
    private IEnumerable<Prediction> Predict(PluginReadContext ctx, TimeSpan horizon)
    {
        long first = long.MaxValue;
        foreach (var p in ctx.States.Get(_period))
        {
            long left = p.Deadline - ctx.Now.Ticks;
            if (Participating(ctx.States, p)) left = Math.Min(left, p.Remaining);
            if (left > 0) first = Math.Min(first, left);
        }
        if (first < long.MaxValue && first <= horizon.Ticks - ctx.Now.Ticks)
            yield return new(ctx.Now + TimeSpan.FromTicks(first), "finish");
    }

    private void Accumulate(IntervalContext interval)
    {
        var periods = interval.Before.Get(_period);
        bool changed = false;
        for (int i = 0; i < periods.Length; i++)
        {
            var p = periods[i];
            if (!Participating(interval.Before, p)) continue;
            long left = checked(p.Remaining - interval.Duration.Ticks);
            if (left < 0) throw new InvalidOperationException("越过了会话完成边界。");
            periods[i] = p with { Remaining = left };
            changed = true;
        }
        if (!changed) return;
        interval.Set(_period, periods);
        interval.Set(_evidence, Reading(periods));
    }

    /// <summary>在提供者验证业务条件后建立会话；同一提供者不允许覆盖在办过程。</summary>
    /// <param name="ctx">实际业务命令帧。</param>
    /// <param name="target">已验证的原始目标。</param>
    /// <param name="key">原尝试键。</param>
    /// <param name="duration">所需投入时长，大于零且至多一天。</param>
    /// <param name="finishBy">可选的业务绝对截止时刻。只能缩短原上限，足额恰好在截止刻度仍可结算。</param>
    /// <returns>开始回执或容量、时间不合法引起的重选。</returns>
    public EffectResult Begin(PluginTransactionContext ctx, string target, long key, TimeSpan duration,
        TimeSpan? finishBy = null)
    {
        var active = ctx.States.Get(_period);
        if (active.Length >= _capacity || active.Any(p => p.Key == key || p.Target == target) ||
            key <= 0 || duration.Ticks <= 0 ||
            duration > TimeSpan.FromDays(1) || long.MaxValue - ctx.Now.Ticks < 4 * duration.Ticks)
            return EffectResult.Declined;
        string id = "s" + key.ToString(CultureInfo.InvariantCulture);
        long deadline = Math.Min(finishBy?.Ticks ?? long.MaxValue, ctx.Now.Ticks + 4 * duration.Ticks);
        if (deadline < ctx.Now.Ticks + duration.Ticks) return EffectResult.Declined;
        var period = new Period(id, target, key, duration.Ticks, deadline, duration.Ticks);
        Period[] next = [.. active, period];
        ctx.States.Set(_period, next);
        ctx.States.Set(_evidence, Reading(next));
        return new("Started", id);
    }

    /// <summary>查询本提供者是否仍有在办或保留的参与，防止外来交接挪用正在操作的实物。</summary>
    /// <param name="ctx">本提供者的当前事务视图。</param>
    public bool Busy(PluginReadContext ctx) => ctx.States.Get(_period).Length != 0;

    /// <summary>供业务所有者在机会变化时判断原目标是否仍占用位置，包含暂时让出分配的会话。</summary>
    /// <param name="ctx">提供者自己的读取帧。</param>
    /// <param name="target">参与开始时绑定的原目标。</param>
    /// <returns>计时器仍持有该目标，未释放或结清。</returns>
    public bool IsOpen(PluginReadContext ctx, string target) =>
        ctx.States.Get(_period).Any(p => p.Target == target);

    /// <summary>业务所有者按原键核对累计有效投入，供未完成的工单记录真实成本。</summary>
    /// <param name="ctx">提供者自己的读取帧。</param>
    /// <param name="key">签发给本次参与的原尝试键。</param>
    /// <returns>尚未释放时已获配的刻度数，非本提供者的在办键返回空。</returns>
    public long? Effective(PluginReadContext ctx, long key) =>
        ctx.States.Get(_period).SingleOrDefault(p => p.Key == key) is { } period
            ? period.Required - period.Remaining : null;

    // 资源窗口只会缩短申请所在会话的上限。有效投入和所需时长保持原值，不能靠提前结束得到交付。
    internal void LimitAllocation(PluginTransactionContext ctx, long key, TimeSpan availableFor)
    {
        var active = ctx.States.Get(_period);
        if (active is not [var p] || p.Key != key || p.Remaining != p.Required || availableFor <= TimeSpan.Zero)
            throw new InvalidOperationException("只有新建的原会话可以绑定资源窗口。");
        if (availableFor.Ticks >= p.Deadline - ctx.Now.Ticks) return;
        active[0] = p with { Deadline = ctx.Now.Ticks + availableFor.Ticks };
        ctx.States.Set(_period, active);
        ctx.States.Set(_evidence, Reading(active));
    }

    // 只供同一程序集的申请口在下一刻度落选时使用。保留短暂尝试，不给成功、工资或物品。
    internal void DenyAllocation(PluginTransactionContext ctx, long key)
    {
        var active = ctx.States.Get(_period);
        var p = active.Single(x => x.Key == key);
        if (_capacity != 1 || _passive || p.Required - p.Remaining > 1 || p.Remaining <= 0)
            throw new InvalidOperationException("分配结果到达时已越过原始申请边界。");
        ctx.States.Set(_period, []);
        ctx.States.Set(_evidence, Reading([], new Session(p.Id, p.Key, 2, false, false)
            { Effort = new(p.Required - p.Remaining, p.Required) }));
        ctx.Invoke(new("lc.activity.signal"), new { fact = "session", subject = p.Id, version = 2L });
    }

    // 同一发布同时包含仍在运行或暂停的会话，以及本根刚结束的各项凭据。
    private Evidence Reading(Period[] periods, params Session[] closed) =>
        new([], [.. periods.Select(p => new Session(p.Id, p.Key, 1, true)
        {
            Effort = new(p.Required - p.Remaining, p.Required),
            FinishBy = _resumable ? p.Deadline : null
        }), .. closed]);

    /// <summary>由 Activity 主动请求结束一项尚未到期的会话。释放业务位置，绝不调用成功结算。</summary>
    /// <param name="ctx">与控制操作相同的事务草稿。</param>
    /// <param name="sessionId">由本提供者实际分配的会话。</param>
    /// <param name="operationKey">原尝试键。</param>
    /// <returns>只有写入明确的未完成终态后才返回真。</returns>
    public bool Interrupt(PluginTransactionContext ctx, string sessionId, long operationKey)
    {
        var active = ctx.States.Get(_period);
        if (!_interruptible || ctx.Caller != "lc.activity" ||
            active.SingleOrDefault(x => x.Key == operationKey && x.Id == sessionId) is not { } p ||
            p.Remaining <= 0 || ctx.Now.Ticks >= p.Deadline) return false;
        var remaining = active.Where(x => x.Key != operationKey).ToArray();
        ctx.States.Set(_period, remaining);
        ctx.States.Set(_evidence, Reading(remaining, new Session(p.Id, p.Key, 2, false, false)
            { Effort = new(p.Required - p.Remaining, p.Required) }));
        return true;
    }

    /// <summary>只有完整投入后才在原提供者帧调用业务结算，按原键发布终态。</summary>
    /// <param name="ctx">该插件私有 finish 预测命令的事务帧。</param>
    /// <param name="settle">以原始目标重验业务版本、结算并返回能否确认成功的同步方法。</param>
    public void Finish(PluginTransactionContext ctx, Func<string, bool> settle) =>
        Finish(ctx, (target, _, _) => settle(target));

    /// <summary>在完整投入的同一根交回原键与有效投入量，供业务方发布本人可以感知的结算。</summary>
    /// <param name="ctx">原提供者的收尾事务。调用方不能传入完成标记或自填投入量。</param>
    /// <param name="settle">依次接收原目标、原尝试键、已足额投入的刻度，返回业务结算是否成功。</param>
    public void Finish(PluginTransactionContext ctx, Func<string, long, long, bool> settle)
    {
        var active = ctx.States.Get(_period);
        var closing = active.Where(p => p.Remaining == 0 || ctx.Now.Ticks >= p.Deadline).OrderBy(p => p.Key).ToArray();
        if (closing.Length == 0) return;
        // 1. 可能同时有前台完成、其他多个后台过期。只对真实满额投入调用对应的结算一次。
        var terminal = closing.Select(p => new Session(p.Id, p.Key, 2, false,
            p.Remaining == 0 && settle(p.Target, p.Key, p.Required))).ToArray();
        var remaining = active.Except(closing).ToArray();
        ctx.States.Set(_period, remaining);
        // 2. 先完整发布原键和终态，再逐项通知。任何一次回调都不能看见只完成一半的证据集。
        ctx.States.Set(_evidence, Reading(remaining, terminal));
        foreach (var p in closing)
            ctx.Invoke(new("lc.activity.signal"), new { fact = "session", subject = p.Id, version = 2L });
    }
}
