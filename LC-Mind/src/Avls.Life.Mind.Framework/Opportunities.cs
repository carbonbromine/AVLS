// ============================================================================
// 模块分层：Domain / Plugin Layer - Mind（Avls.Life.Mind.Framework）
// 文件职责：将可撤回的空闲线索登记为有界内部待办，并在同一事务内维护版本与最近预约。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Mind.Runtime;
using TaskOption = Avls.Life.Mind.Runtime.Option;

namespace Avls.Life.Mind.Framework;

/// <summary>只允许获准的来源为已绑定的对象提交线索。装配方选择回顾延迟，来源不能唤起特定包。</summary>
/// <remarks>每个对象唯一绑定，避免撤回回顾时影响感知或初始义务。</remarks>
/// <param name="Source">可提交并撤回该对象线索的插件主体名，非空且最多 64 个字符。</param>
/// <param name="Subject">独立的可回顾对象，非空且最多 64 个字符，不得与其他绑定重名。</param>
/// <param name="Delay">从接纳至最早复查的逻辑间隔，至少一个模拟刻度。</param>
public sealed record OpportunityBinding(string Source, string Subject, TimeSpan Delay)
{
    /// <summary>可选的逻辑刻度错峰策略，默认保持原定回顾时刻。仅装配方可设置。</summary>
    public ReviewCadence? Cadence { get; init; }
}

/// <summary>Version 是这个对象的单调机会版本。撤回时 Active 为 false，必须使用更高版本。</summary>
/// <remarks>来源只提供当前可用条件，不选择推理能力和业务动作。若机会已失效，应及时发送撤回。</remarks>
/// <param name="Version">对象内单调递增的正版本。同版同内容回放最近回执，同版异参拒收。</param>
/// <param name="Subject">装配时批准的对象键，连同直接调用主体定位私有通道。</param>
/// <param name="NextStep">候选步骤名称，最多 64 个字符。激活时非空且不能包含竖线。</param>
/// <param name="Minutes">完成下一步预计需要的分钟数，激活时必须为正。</param>
/// <param name="FreeMinutes">可支配分钟数上限，激活时必须为正，按复查后实际剩余时间进一步收紧。</param>
/// <param name="Until">窗口截止的绝对模拟刻度，激活时严格大于当前时刻。不含截止边界。</param>
/// <param name="Active">真表示登记或更新，假表示撤回该对象已登记的回顾。</param>
public sealed record Opportunity(long Version, string Subject, string NextStep, int Minutes, int FreeMinutes,
    long Until, bool Active);

/// <summary>声明调用 <c>lc.mind.offer</c> 时必需的外层字段。框架从调用帧核验直接来源。</summary>
/// <param name="Item">本次提交的一条候选机会或带更高版本的撤回。</param>
public sealed record OfferEnvelope(Opportunity Item);

/// <summary>机会登记回执。成功仅表示本次变更可随根提交，尚未生成判断或动作。</summary>
/// <param name="Version">原机会版本，供调用方按来源和对象核对。</param>
/// <param name="Status">区分登记成功、无可用空档、已撤回和拒收。重放只返回上次状态。</param>
public sealed record OfferAck(long Version, string Status);

/// <summary>每个绑定保留一份已接纳内容和回执，初始无版本。更老版本不会重新建立待办。</summary>
/// <param name="Latest">最新一次已登记的版本及原始内容。包括撤回和无可用窗口的输入。</param>
/// <param name="Status">该版本的原始回执，重放时不重新计算剩余时长。</param>
internal sealed record ObservedOffer(Opportunity? Latest, string Status);

/// <remarks>机会按来源与对象隔离。每个对象只保留最新已接纳版本及其回执，撤回必须递增版本。</remarks>
public sealed partial class MindPlugin
{
    /// <summary>装配规则只读，最近一次输入由框架保存，防止回滚根污染重放结果。</summary>
    /// <param name="Rule">固定的来源、对象和复查延迟。</param>
    /// <param name="Previous">属于该对象的重放记录符号。</param>
    private sealed record InputSlot(OpportunityBinding Rule, StateRef<ObservedOffer> Previous);
    // 同时匹配主体和对象。装配完成后只读，不允许角色动态添加未授权通道。
    private readonly Dictionary<(string Source, string Subject), InputSlot> _opportunities = new();

    /// <summary>装配时拒绝重复和越界绑定，确保每次更新只会作废本对象的可选回顾。</summary>
    private void BindOpportunities(OpportunityBinding[] bindings, HashSet<string> occupied, Agenda initial)
    {
        if (bindings.Length > Scheduler.MaxReviews) throw new ArgumentException("回顾来源过多。");
        foreach (var b in bindings)
        {
            if (string.IsNullOrWhiteSpace(b.Source) || b.Source.Length > 64 || b.Delay.Ticks < 1 ||
                string.IsNullOrWhiteSpace(b.Subject) || b.Subject.Length > 64 || !occupied.Add(b.Subject) ||
                initial.Jobs.Any(j => j.Subject == b.Subject))
                throw new ArgumentException("回顾对象必须有独立且明确的来源。");
            _opportunities.Add((b.Source, b.Subject), new(b,
                StateRef.Define($"offer_{_opportunities.Count}", new ObservedOffer(null, ""))));
        }
    }

    /// <summary>为每个绑定登记独立状态。按直接调用主体去重授权，运行期仍核对具体对象。</summary>
    private void ConfigureOpportunities(PluginBuilder builder)
    {
        foreach (var port in _opportunities.Values) builder.RegisterState(port.Previous);
        foreach (var source in _opportunities.Keys.Select(k => k.Source).Distinct(StringComparer.Ordinal))
            builder.Grant("offer", source, Access.Invoke);
    }

    /// <summary>以相同版本作为重复投递的判据。成功更新同时改变候选和预约，失败保留旧日程。</summary>
    /// <param name="ctx">来源发起的事务帧，提供直接主体和计算可用窗口的当前时刻。</param>
    /// <param name="item">绑定对象的候选或撤回。实质变更必须使用更高的对象版本。</param>
    /// <returns>原版本及登记、无可用窗口、撤回或拒绝状态。同版同参沿用最近回执。</returns>
    [Transaction("offer", Description = "登记一项有期限的可选回顾线索或撤回原线索"), Export]
    private OfferAck Offer(PluginTransactionContext ctx, [Description("获准的当前对象与可用时段")] Opportunity item)
    {
        // 1. 身份核验先于读状态，避免无权调用者探查版本。重放沿用原回执，不重新评价已过期的窗口。
        if (!_opportunities.TryGetValue((ctx.Caller, item.Subject), out var port))
            return new(item.Version, "Denied");
        var previous = ctx.States.Get(port.Previous);
        if (previous.Latest is { } old)
        {
            if (item.Version < old.Version) return new(item.Version, "Stale");
            if (item.Version == old.Version)
                return new(item.Version, old == item ? previous.Status : "Conflict");
        }
        var now = ctx.Now.Ticks;
        if (item.Version < 1 || item.NextStep is null || item.NextStep.Length > 64 ||
            (item.Active && (string.IsNullOrWhiteSpace(item.NextStep) || item.NextStep.Contains('|')
            || item.Until <= now || item.Minutes <= 0 || item.FreeMinutes <= 0)))
            return new(item.Version, "Invalid");

        // 2. 先在临时日程中撤去旧项。更高版本即使已无充足时间，也必须使之前的候选失效。
        var before = _clock.Pending(ctx.States);
        var pending = Scheduler.Invalidate(before, item.Subject, "Review");
        string status = "Withdrawn";
        if (item.Active)
        {
            // 3. 只考虑复查时刻之后真正剩下的时间，不能把即将消失的空闲重复使用。
            var delay = port.Rule.Delay.Ticks;
            long remaining = Math.Max(0, item.Until - now - delay) / TimeSpan.TicksPerMinute;
            int free = (int)Math.Min(remaining, item.FreeMinutes);
            var candidate = ReviewRule.Match(new("offer", free, now, item.Until, item.Version),
                [new TaskOption(item.Subject, item.NextStep, item.Minutes, item.Version)], delay, now);
            status = "NoWindow";
            if (candidate is not null)
            {
                // 先按原规则形成问题。允许延后时仍须保留证据所列的全部空闲分钟。
                if (port.Rule.Cadence is { } cadence)
                {
                    long latest = item.Until - free * TimeSpan.TicksPerMinute;
                    candidate = candidate with { Due = cadence.Align(candidate.Due, latest) };
                }
                pending = Scheduler.Enqueue(pending, candidate, out status);
                if (status != "Accepted") return new(item.Version, status);
            }
        }
        // 4. 若入队失败，上面已经返回，旧预约和版本不受影响。其余分支统一提交新状态。
        if (before.Generation != pending.Generation) _clock.Update(ctx, pending);
        ctx.States.Set(port.Previous, new(item, status));
        return new(item.Version, status);
    }
}
