// ============================================================================
// 模块分层：Domain / Plugin Layer - Mind（Avls.Life.Mind.Runtime）
// 文件职责：在离线宿主内串行推进一个角色的接纳、回顾、预算和派发。
//           此对象不跨框架事务保存状态，不模拟业务执行或许可签发。
// ============================================================================

using Avls.Life.Mind.Perception;
using Avls.Life.Mind.Planning;

namespace Avls.Life.Mind.Runtime;

/// <summary>绑定离线回放的获准感知输入和问题主题。</summary>
/// <param name="Policy">受信主体、通道及关注策略。</param>
/// <param name="Topic">本通道可以激活的主题键。</param>
public sealed record Source(SensePolicy Policy, string Topic);
/// <summary>概括一次感知接纳的结果，供回放统计。</summary>
/// <param name="Status">来源校验、重放或日程接纳的状态。</param>
/// <param name="Accepted">本次是否实际提交新通道状态。</param>
/// <param name="Scored">新接纳的观测是否属于普通评分种类。</param>
/// <param name="Score">受理分数，未参与评分时为零。</param>
/// <param name="Protected">是否执行了旧感知候选的强制失效。</param>
/// <param name="Routing">本次在宿主中的处理去向，区分重放、拒收、吸收、保护和入队。</param>
public sealed record Intake(string Status, bool Accepted, bool Scored, int Score, bool Protected, string Routing);
/// <summary>记录本次所选任务及计算结果，供离线复盘。</summary>
/// <param name="Job">本次消费的实际到期任务。</param>
/// <param name="Status">轻量退出原因或规划器返回的解决状态。</param>
/// <param name="Result">进入完整规划时的结果，未调用推理器则为空引用。</param>
/// <param name="Question">本次使用的证据或提问，未进入完整规划默认为空串。</param>
public sealed record Outcome(Job Job, string Status, ReasonResult? Result, string Question = "");

/// <summary>由单一调用者推进一个角色的离线感知与思考。</summary>
/// <remarks>仅用于独立运行和回放。时刻由宿主提供，成员没有并发保护。生产桥在框架事务中托管状态，不能混用本对象的队列。</remarks>
public sealed class MindSession
{
    // 每个通道独立保存绑定与最后的已提交观测。排队失败时不更新此槽。
    private sealed class Slot(Source binding)
    {
        /// <summary>取得本通道装配时固定的主题与策略。</summary>
        /// <value>仅用于当前角色的只读绑定。</value>
        public Source Binding { get; } = binding;
        /// <summary>访问最近一次完整接纳的通道快照。</summary>
        /// <value>从空状态开始，只有宿主确认排队结果后才替换。</value>
        public SenseState State { get; set; } = SenseState.Empty;
    }

    // 以稳定通道键隔离最多 32 份状态，构造后不增加新绑定。
    private readonly Dictionary<string, Slot> _sources;
    // 受信的同步计算入口，仅在额度允许且输入有效时被调用。
    private readonly IReasoner _reasoner;
    // 默认启用关注阈值，控制组关闭后仍执行身份及保护检查。
    private readonly bool _screen;
    // 仅由宿主替换单角色的已提交日程，内容代次可使旧派发失效。
    private Agenda _agenda = Agenda.Empty;
    // 当前角色独享最近的已审组合，未通过费用核验不得登记。
    private readonly ReviewBook _reviews = new();
    // 最近处理的逻辑时刻，只能由显式入口单调推进。
    private long _now;

    /// <summary>装配一个空日程且初始清醒的离线角色。</summary>
    /// <remarks>初始时刻为零。宿主可另行登记到期义务和空闲回顾。</remarks>
    /// <param name="sources">通道与对象分别唯一的已核验绑定序列，最多 32 项。</param>
    /// <param name="reasoner">同步纯函数推理入口，须遵守给定的费用上限。</param>
    /// <param name="screen">默认启用普通关注筛选，关闭只用于同轨迹对照。</param>
    /// <exception cref="ArgumentNullException">来源序列或推理器为空引用。</exception>
    /// <exception cref="ArgumentException">通道或对象重复，或来源数超过 32。</exception>
    public MindSession(IEnumerable<Source> sources, IReasoner reasoner, bool screen = true)
    {
        _sources = sources.ToDictionary(s => s.Policy.Channel, s => new Slot(s), StringComparer.Ordinal);
        if (_sources.Values.Select(s => s.Binding.Policy.Subject).Distinct(StringComparer.Ordinal).Count() != _sources.Count)
            throw new ArgumentException("每个感知对象只绑定一条通道。");
        if (_sources.Count > 32) throw new ArgumentException("感知源超过 32 个。");
        _reasoner = reasoner ?? throw new ArgumentNullException(nameof(reasoner));
        _screen = screen;
    }

    /// <summary>获取当前窗口的可选计算账目。</summary>
    /// <value>未配置时以整型上限作为名额和费用上限。</value>
    public Capacity Budget { get; private set; } = new(0, 0, int.MaxValue, long.MaxValue);
    /// <summary>读取当前日程的最近唤醒条件。</summary>
    /// <value>最早逻辑刻度，无待办时为空引用。</value>
    public long? NextWake => Scheduler.Next(_agenda);
    /// <summary>读取日程内容代次用于拒绝旧回调。</summary>
    /// <value>初始为零，仅随日程改变递增。</value>
    public long Generation => _agenda.Generation;
    /// <summary>统计已登记且尚未消费或清理的任务。</summary>
    /// <value>全部分类的待办总数，可能含尚未清理的过期项。</value>
    public int Pending => _agenda.Jobs.Length;
    /// <summary>统计已清理的过期及首次派发已过晚的事项。</summary>
    /// <value>初始为零，普通门槛过滤不计入。</value>
    public int MissedDeadlines { get; private set; }
    /// <summary>读取或设置是否允许执行非必要工作。</summary>
    /// <value>默认为真。休息时仍处理 Bound 类义务。</value>
    public bool Awake { get; set; } = true;

    /// <summary>应用可信宿主分配的窗口额度。</summary>
    /// <remarks>旧版本和无效额度不修改账目。同窗修订保留累计用量。</remarks>
    /// <param name="window">本角色当前或更新的窗口编号。</param>
    /// <param name="revision">同一窗口中严格递增的正版本。</param>
    /// <param name="turns">可选题名额上限，零表示本窗口不再接纳。</param>
    /// <param name="cost">可选计算的非负成本上限。</param>
    public void SetQuota(long window, long revision, int turns, long cost) =>
        Budget = Budget.Amend(window, revision, turns, cost);

    /// <summary>接收一条获准观测并同步核验日程接纳。</summary>
    /// <remarks>离线宿主的排队延迟为零。失败保留通道水位和日程，已推进的逻辑时间不回退。</remarks>
    /// <param name="now">不早于上次处理的逻辑时刻。</param>
    /// <param name="caller">由宿主确认的直接来源。</param>
    /// <param name="channel">宿主装配的感知通道键。</param>
    /// <param name="input">对应对象的观测与有效区间。</param>
    /// <param name="features">宿主计算的局部分项，默认全零。</param>
    /// <returns>表示是否新接纳、实际分数和处理去向的回执。</returns>
    /// <exception cref="ArgumentOutOfRangeException">尝试回退逻辑时间。</exception>
    /// <exception cref="ArgumentException">装配的感知策略不合法。</exception>
    /// <exception cref="OverflowException">需要改动日程时内容代次已耗尽。</exception>
    public Intake Receive(long now, string caller, string channel, SenseInput input, SenseFeatures features = default)
    {
        Move(now);
        // 1. 从装配绑定定位通道，再由门控核实直接主体，输入不能自行选择主题。
        if (!_sources.TryGetValue(channel, out var slot))
            return new("Denied", false, false, 0, false, "Rejected");
        var policy = slot.Binding.Policy;
        var response = SenseGate.Apply(slot.State, policy, caller, input, now, features);
        if (!response.Accepted) return new(response.Status, false, false, response.Score, false, "NoChange");
        // 2. 以旧队列试算接纳。满载先拒收，避免把未入队的独立脉冲误记成已提交。
        var decision = Admission.Apply(_agenda, response, input, slot.Binding.Topic, now, 0, _screen);
        if (!decision.Accepted) return new(decision.Status, false, false, response.Score, false, "Rejected");
        // 3. 仅完整受理后替换两份快照并统计清理数量，调用方必须串行使用。
        slot.State = response.State;
        _agenda = decision.Agenda;
        MissedDeadlines += decision.Expired;
        bool scored = input.Kind is "Level" or "Stopped" or "Pulse";
        return new(response.Status, true, scored, response.Score, response.Protect, decision.Status);
    }

    /// <summary>通过宿主直接登记已核准的内部条件。</summary>
    /// <remarks>外部变化应使用 <see cref="Receive"/> 核验来源。</remarks>
    /// <param name="job">仅接受尚未失效的 Bound 或 Review 事项。</param>
    /// <returns>成功为 Accepted 或 Merged，拒绝时返回格式、时效、版本、冲突或容量原因。</returns>
    /// <exception cref="OverflowException">需要改动日程时内容代次已耗尽。</exception>
    public string Register(Job job)
    {
        if (job.Kind is not ("Bound" or "Review") || job.Until <= _now) return "Invalid";
        _agenda = Scheduler.Enqueue(_agenda, job, out string status);
        return status;
    }

    /// <summary>预置已经考察的机会，便于从已知状态开始回放。</summary>
    /// <remarks>只保留最近十六条身份，重复登记仍占用一个位置。</remarks>
    /// <param name="job">包含对象、机会和工作版本的回顾任务。</param>
    public void RememberReview(Job job) => _reviews.Remember(job);

    /// <summary>按预约代次检查并最多消费一个到期项。</summary>
    /// <remarks>必要复核使用独立预算。推理异常原样传播，尚未消费的日程仍可重试，逻辑时间不回退。</remarks>
    /// <param name="now">当前模拟刻度。代次有效时不得回退。</param>
    /// <param name="expectedGeneration">排期时取得的日程内容代次。</param>
    /// <returns>代次失效或没有合格任务时为空引用，否则返回轻查退出原因或完整判断结果。</returns>
    /// <exception cref="ArgumentOutOfRangeException">有效派发的时刻早于上次处理。</exception>
    /// <exception cref="InvalidOperationException">推理器返回非法成本或调用次数。</exception>
    /// <exception cref="OverflowException">需要改动日程时内容代次已耗尽。</exception>
    public Outcome? Step(long now, long expectedGeneration)
    {
        // 1. 先排除过时代次，旧回调既不推进时间也不能清除新预约。
        if (expectedGeneration != Generation) return null;
        Move(now);
        // 2. 临时选出一项并核对过期数。尚未进入计算时可立即提交单纯的清理。
        var next = Scheduler.Take(_agenda, now, out var job);
        var expired = Pending - next.Jobs.Length - (job is null ? 0 : 1);
        if (job is null)
        {
            MissedDeadlines += expired;
            _agenda = next;
            return null;
        }

        // 3. 休息、可选额度与重复回顾按序检查，必要复核始终有独立机会。
        var evidence = job.Evidence;
        bool mandatory = job.Kind == "Bound";
        long available = mandatory ? 24 : Math.Min(24, Budget.Available);
        Outcome output;
        if (!Awake && !mandatory) output = new(job, "Dormant", null);
        else if (available <= 0) output = new(job, "NoQuota", null);
        else if (job.Kind == "Review" && (evidence = _reviews.Check(job)) is null)
            output = new(job, "NoChange", null);
        else
        {
            // 4. 先核验返回的实际费用，再扣款和登记已审身份，故障重试仍能看到原始问题。
            var result = _reasoner.Think(job.Topic, job.Subject, evidence, available);
            if (result.Cost < 0 || result.Cost > available || result.Calls < 0)
                throw new InvalidOperationException("推理器违反调用额度。");
            if (!mandatory) Budget = Budget.Charge(result.Cost);
            if (job.Kind == "Review") _reviews.Remember(job);
            output = new(job, result.Status, result, evidence);
        }
        MissedDeadlines += expired;
        _agenda = next;
        return output;
    }

    // 在当前宿主中拒绝回退。接纳或计算失败不会撤回已观察到的时间。
    private void Move(long now)
    {
        if (now < _now) throw new ArgumentOutOfRangeException(nameof(now), "不能回退逻辑时间。");
        _now = now;
    }
}
