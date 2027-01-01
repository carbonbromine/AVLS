// ============================================================================
// 模块分层：Domain / Participation（Avls.Life.Participation）
// 文件职责：限定每个公共所有者可以读取的申请，安排同刻裁决并维持与到达顺序无关的轮转。
// ============================================================================

using Avls.Framework;

namespace Avls.Life.Participation;

/// <summary>受信核对时将业务申请和所属人配对。模型不能提交此身份。</summary>
/// <param name="Member">从装配表取出的组名。</param>
/// <param name="Claim">该组自己的最新申请。</param>
public sealed record Applicant(string Member, ResourceClaim Claim);

/// <summary>帮助公共提供者批量读取并答复，资金、数量和成功条件由各域分别决定。</summary>
public sealed class ClaimDesk
{
    private readonly string _provider;
    private readonly string[] _members;
    private readonly int _offset;

    /// <summary>相同的初始顺位和成员集合产生相同的轮转顺序。</summary>
    /// <param name="provider">申请所在组内的提供者。</param>
    /// <param name="members">真实参与者，最多八名。</param>
    /// <param name="offset">初始顺位，允许装配者换位复核。</param>
    public ClaimDesk(string provider, string[] members, int offset = 0)
    {
        if (members is not { Length: >= 2 and <= 8 } || members.Distinct().Count() != members.Length ||
            offset < 0) throw new ArgumentException("公共分配需要二至八个不同成员及非负初始顺位。");
        _members = members.Order(StringComparer.Ordinal).ToArray();
        _provider = provider;
        _offset = offset % members.Length;
        foreach (var name in _members) _ = new PluginScope(name).Member(provider);
    }

    /// <summary>申请方的真实所有者名。只在受信装配和内部核验中使用。</summary>
    public IEnumerable<string> Providers => _members.Select(Provider);

    private string Provider(string name) => name + "." + _provider;
    private sealed record Decision(long Key, bool Won);

    /// <summary>双向绑定最小依赖。分配方提供名为 batch 的预测入口，在协调阶段统一处理。</summary>
    /// <param name="b">公共提供者的声明作用域。</param>
    public void Register(PluginBuilder b)
    {
        foreach (string name in Providers)
        {
            b.RequireState<ResourceClaim>(name + ".claim");
            b.RequireCommand<Decision, VoidResult>(name + ".allocation");
            b.RequireCommand<VoidResult>(name + ".refresh");
        }
        b.Predict(Next);
    }

    // 直到所有同刻的外部提交与到期工作都处理完才可能推进一个刻度。
    // 零耗时主动放弃也需要重发公告，否则下次自然边界可能很远。
    private IEnumerable<Prediction> Next(PluginReadContext ctx, TimeSpan horizon)
    {
        if (ctx.Now < horizon && Read(ctx.States).Any(a => a.Claim.Phase == "Pending" ||
            a.Claim.Phase == "Released" && a.Claim.Changed == ctx.Now.Ticks))
            yield return new(ctx.Now + TimeSpan.FromTicks(1), "batch");
    }

    /// <summary>按稳定的成员次序读出全部申请，规模与人数相同。</summary>
    /// <param name="states">公共方获准读取的视图。</param>
    /// <returns>以真实组名区分的本轮证据。</returns>
    public Applicant[] Read(ReadStates states) => _members.Select(m =>
        new Applicant(m, states.Get<ResourceClaim>(Provider(m) + ".claim"))).ToArray();

    /// <summary>从上一轮最后一位获配者的下一人起，跳过未申请者。无争抢时调用者可保留原顺位。</summary>
    /// <param name="applicants">同一竞争池的申请。</param>
    /// <param name="last">上次竞争最后获配者。首轮传空串。</param>
    /// <returns>已经与网络时延、装配顺序及提交顺序解耦的队列。</returns>
    public Applicant[] Line(IEnumerable<Applicant> applicants, string last)
    {
        int first = last == "" ? _offset : (Array.IndexOf(_members, last) + 1) % _members.Length;
        return applicants.Where(a => a.Claim.Phase == "Pending")
            .OrderBy(a => (Array.IndexOf(_members, a.Member) + _members.Length - first) % _members.Length).ToArray();
    }

    /// <summary>把裁决送回原所有者。失败将导致同根的申请、占用、公告和效果一起回滚。</summary>
    /// <param name="ctx">公共所有者的边界协调帧。</param>
    /// <param name="applicant">按真实状态取得的申请。</param>
    /// <param name="won">该申请能否全部满足。</param>
    public void Resolve(PluginTransactionContext ctx, Applicant applicant, bool won) =>
        ctx.Invoke(new(Provider(applicant.Member) + ".allocation"), new Decision(applicant.Claim.Key, won));

    /// <summary>只通知重新查看。由每个提供者按自己的地点、能力和发现情况决定可见内容。</summary>
    /// <param name="ctx">公告发生变化的事务。</param>
    public void Notify(PluginTransactionContext ctx)
    {
        foreach (var provider in Providers) ctx.Invoke(new(provider + ".refresh"));
    }
}
