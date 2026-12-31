// ============================================================================
// 模块分层：Domain / Plugin Layer - Mind（Avls.Life.Mind.Framework）
// 文件职责：装配单角色受限入口，连接感知、调度与同步推理，活动执行交由已授权的独立提供者。
// ============================================================================

using System.ComponentModel;
using Avls.Framework;
using Avls.Life.Mind.Perception;
using Avls.Life.Mind.Planning;
using Avls.Life.Mind.Runtime;

namespace Avls.Life.Mind.Framework;

/// <summary>
/// 装配单角色 <c>lc.mind</c> 插件。接纳已授权的感知和内部条件，按逻辑时间处理推理与交接。
/// </summary>
/// <remarks>实例字段只存装配配置和状态符号。角色的计数、意图和预约由框架草稿隔离，
/// 必须随根事务提交后才对外生效。配置和权限完全相同且所有注入回调均为并发安全的纯函数时，
/// 可把同一份声明分别注册在不同宿主中。各自注册身份和状态，禁止复用执行帧或角色数据。
/// 调用 <see cref="IReasoner"/> 时只交付当前主题、对象、
/// 有权查看的证据和预算。回调应同步、有界且无外部副作用，不得持有执行帧或操作行为插件。</remarks>
[Plugin("lc.mind", Version = "1.0")]
public sealed partial class MindPlugin : IAvlsPlugin
{
    /// <summary>通道绑定与状态符号在构造期成对锁定，不让来源选择其他主体或其他通道的历史。</summary>
    /// <param name="Binding">宿主确定的感知规则、主题和派发时限。</param>
    /// <param name="State">该通道独享的水位、覆盖信息与投递历史符号。</param>
    private sealed record Port(ChannelBinding Binding, ChannelJournal State);
    // 只按直接调用主体与通道查表，最多 16 项。装配后不再增删或通过遍历顺序裁决。
    private readonly Dictionary<(string Source, string Channel), Port> _ports = new();
    // 跨宿主只复用只读契约。每个角色的上一次结论和计数仍在独立的事务状态中。
    private static readonly StateRef<DecisionBook> _book = StateRef.Define("book", new DecisionBook());
    // 全部感知、内在条件和机会共用最近预约，内核独占时钟推进。
    private readonly ReminderClock _clock;
    // 由宿主注入，必须是同步计算。该依赖不持有命令、授权或状态写权。
    private readonly IReasoner _reasoner;
    // 每个实例至多映射一个动作，决定方必须独立批准，推理器不能直接提交。
    private readonly Handoff _handoff;
    // 唯一可读取监督视图的主体，名称在装配期确定，不由输入载荷提供。
    private readonly string _supervisor;
    // 对单次推理提供的固定上限，越界结果不能成为行动依据。
    private readonly int _budget;

    /// <summary>创建单角色的不可变装配配置，并将初始条件转成有界的逻辑日程。</summary>
    /// <remarks>通道、动作映射和日程只在构造时绑定。初始条件不会直接调用推理器，
    /// 需宿主正向推进逻辑时间才会处理。未提供动作映射时不声明对活动提供者的依赖。</remarks>
    /// <param name="reasoner">宿主提供的受信同步推理器，不得执行外部副作用或自行推进时钟。</param>
    /// <param name="supervisor">有权查询本实例监督视图的主体，非空且最多 64 个字符。</param>
    /// <param name="channels">零至十六个感知绑定。每个对象只能归属一个通道，每个来源和通道组合唯一。</param>
    /// <param name="action">可选的单步动作映射，所用对象必须已经绑定感知通道。</param>
    /// <param name="initial">可选初始待办，仅接受独立于感知的到期义务和空闲回顾。时刻为绝对模拟刻度。</param>
    /// <param name="budget">单次推理成本上限，取 1 至 24 个单位，默认 24。</param>
    /// <param name="opportunities">可选的动态机会绑定，最多八条，不能与感知和初始日程共用对象。</param>
    /// <param name="proposals">可选的独立提案账本绑定，不设置时保持既有能力授权和日程。</param>
    /// <exception cref="ArgumentNullException">推理器或感知绑定数组为空引用。</exception>
    /// <exception cref="ArgumentOutOfRangeException">单次推理额度不在允许范围内。</exception>
    /// <exception cref="ArgumentException">主体或绑定无效、重复、对象越界或初始日程无法接纳。</exception>
    public MindPlugin(IReasoner reasoner, string supervisor, ChannelBinding[] channels,
        ActionMapping? action = null, Job[]? initial = null, int budget = 24,
        OpportunityBinding[]? opportunities = null, ProposalOptions? proposals = null)
    {
        // 1. 先确定实例的授权和预算范围，避免使用调用时才传入的身份与额度。
        static bool Key(string s) => !string.IsNullOrWhiteSpace(s) && s.Length <= 64;
        _reasoner = reasoner ?? throw new ArgumentNullException(nameof(reasoner));
        if (!Key(supervisor)) throw new ArgumentException("监督主体无效", nameof(supervisor));
        if (budget is < 1 or > 24) throw new ArgumentOutOfRangeException(nameof(budget));
        _budget = budget;
        _supervisor = supervisor;
        ArgumentNullException.ThrowIfNull(channels);
        if (channels.Length > Scheduler.MaxOrdinary) throw new ArgumentException("超过通道上限", nameof(channels));
        // 2. 感知对象必须唯一，交接时才能按对象查到唯一的最新版本。
        var subjects = new HashSet<string>(StringComparer.Ordinal);
        foreach (var binding in channels)
        {
            var p = binding.Policy;
            if (!Key(p.Source) || !Key(p.Channel) || !Key(p.Subject) || !Key(binding.Topic) ||
                !subjects.Add(p.Subject) || binding.Delay.Ticks < 1 || p.Threshold is < 1 or > 100 ||
                p.Epoch < 1 || !_ports.TryAdd((p.Source, p.Channel),
                    new(binding, ChannelJournal.For(_ports.Count))))
                throw new ArgumentException("感知绑定无效或重复", nameof(channels));
        }
        if (action is not null && (!Key(action.Subject) || subjects.Contains(action.Subject) == (proposals?.Action is not null) ||
            !Key(action.ActionKey) ||
            !Key(action.Authority) || !Key(action.RequiredConclusion)))
            throw new ArgumentException("动作绑定必须选择一个独立的感知或提案来源", nameof(action));

        // 3. 初始义务和机会使用独立对象，避免内部提醒被错误解释为可执行动作。
        var pending = Agenda.Empty;
        foreach (var item in initial ?? [])
        {
            if (item.Kind is not ("Bound" or "Review") || item.Evidence is null ||
                item.Evidence.Length > 96 || subjects.Contains(item.Subject))
                throw new ArgumentException("初始日程必须独立于感知对象", nameof(initial));
            pending = Scheduler.Enqueue(pending, item, out string status);
            if (status != "Accepted") throw new ArgumentException("初始日程无效、重复或超限", nameof(initial));
        }
        BindOpportunities(opportunities ?? [], subjects, pending);
        _clock = new(pending, proposals is not null);
        if (proposals is not null) _proposals = new(proposals, reasoner, _clock, action);
        _handoff = new(action, _proposals?.Approval);
    }

    /// <summary>向当前插件声明感知、机会、监督与可选交接权限，并登记唯一的唤醒协调逻辑。</summary>
    /// <remarks>只有授权来源能调用对应入口。步骤派发和预测边界始终为私有能力。
    /// 实例运行时按框架执行帧重新核验调用方，本方法不授予通用调用权。</remarks>
    /// <param name="builder">当前插件独占的声明作用域，仅在框架装配阶段有效。</param>
    /// <exception cref="InvalidOperationException">作用域已冻结，或状态和能力声明不符合框架约束。</exception>
    public void Configure(PluginBuilder builder)
    {
        foreach (var port in _ports.Values) port.State.Register(builder);
        foreach (var source in _ports.Keys.Select(k => k.Source).Distinct(StringComparer.Ordinal))
            builder.Grant("sense", source, Access.Invoke);
        builder.Grant("inspect", _supervisor, Access.Query);
        ConfigureOpportunities(builder);
        _proposals?.Configure(builder);
        _clock.Configure(builder);
        _handoff.Configure(builder);
    }

    /// <summary>受理来源变更并同步调整待办、意图与预约，拒收时保留原投递水位。</summary>
    /// <param name="ctx">当前事务帧，提供直接调用者、模拟时间和隔离的状态草稿。</param>
    /// <param name="channel">当前来源已绑定的通道键，与直接调用者共同定位感知历史。</param>
    /// <param name="input">本次观测、序号、版本和有效区间。重试时保留原始内容。</param>
    /// <returns>原投递号和接纳或拒绝状态。同号同参在保留期内返回原回执。</returns>
    [Transaction("sense", Description = "接收已装配通道的一项变化"), Export]
    private SenseAck Sense(PluginTransactionContext ctx, [Description("已绑定通道")] string channel,
        [Description("观测及有效区间")] SenseInput input)
    {
        // 1. 必须先认证直接调用方，再读取该通道的版本和重放记录，防止跨主体探测。
        if (!_ports.TryGetValue((ctx.Caller, channel), out var port)) return new(input.Sequence, "Denied");
        var binding = port.Binding;
        var prior = port.State.Read(ctx.States, binding.Policy, input.Sequence, out int nextSlot);
        var result = SenseGate.Apply(prior, binding.Policy, ctx.Caller, input, ctx.Now.Ticks);
        if (!result.Accepted) return new(input.Sequence, result.Status);
        var book = ctx.States.Get(_book);
        // 2. 接纳与排队共用一份草稿。队列满时原号可重试，不能提前推进通道水位。
        var before = _clock.Pending(ctx.States);
        var decision = Admission.Apply(before, result, input, binding.Topic, ctx.Now.Ticks, binding.Delay.Ticks);
        if (!decision.Accepted) return new(input.Sequence, decision.Status);
        var pending = decision.Agenda;
        var subject = binding.Policy.Subject;
        // 3. 保护事件必须撤除相关判断资格。动作所依赖的版本改变时原意图也需要重审。
        if (result.Protect && _handoff.Subject is string target)
            pending = Scheduler.Invalidate(pending, target, "Sense");
        port.State.Save(ctx.States, prior, nextSlot, result.State);
        if (result.Protect || _handoff.Subject == subject) _handoff.Replace(ctx, null);
        if (result.Protect) _proposals?.Approval?.Protect(ctx);
        // 4. 必要时才调整下一次唤醒。回执和统计都随外层根提交，不能提前对外发布。
        if (pending.Generation != before.Generation) _clock.Update(ctx, pending);
        ctx.States.Set(_book, book with
        {
            Dropped = checked(book.Dropped + decision.Expired),
            Received = checked(book.Received + 1),
            Protected = checked(book.Protected + (result.Protect ? 1 : 0))
        });
        return new(input.Sequence, result.Status);
    }

    /// <summary>仅用于在逻辑时间轴上切分边界，由同一正区间末尾的协调器负责补排。</summary>
    [Transaction("boundary", Modes = Access.Predict)]
    private void Boundary(PluginTransactionContext ctx) { }

    /// <summary>按私有预约代次取一项到期工作。只对仍然有效的证据进行同步推理。</summary>
    [Transaction("step", Modes = Access.Schedule)]
    private void Step(PluginTransactionContext ctx, long generation)
    {
        // 1. 先核对预约代次并安排后续工作。旧代次不得消费新预约，过期计入丢弃而不再推理。
        var job = _clock.Take(ctx, generation, out int expired, out bool proposal);
        if (proposal)
        {
            Proposals.Dispatch(ctx, _book, _budget, _handoff);
            return;
        }
        var book = ctx.States.Get(_book);
        if (expired != 0)
        {
            book = book with { Dropped = checked(book.Dropped + expired) };
            ctx.States.Set(_book, book);
        }
        if (job is null) return;
        // 2. 空闲回顾先做局部核验，无可用组合直接结束，避免把空回顾计入完整思考。
        string? evidence = job.Kind == "Review" ? ReviewRule.Propose(job.Subject, job.Evidence) : job.Evidence;
        if (evidence is null) return;
        var result = _reasoner.Think(job.Topic, job.Subject, evidence, _budget);
        // 3. 先校验受信能力的结果上限，越界按无效结论记账，阻止后续交接。
        if (result.Cost < 0 || result.Cost > _budget || result.Calls is < 0 or > 32 ||
            string.IsNullOrWhiteSpace(result.Status) || result.Status.Length > 64 ||
            result.Conclusion is null || result.Conclusion.Length > 1024)
            result = new("InvalidResult", "", 0, 0);
        long turn = checked(book.Turns + 1);
        ctx.States.Set(_book, book with
        {
            Turns = turn, Calls = checked(book.Calls + result.Calls), Spent = checked(book.Spent + result.Cost),
            Subject = job.Subject, Status = result.Status, Conclusion = result.Conclusion
        });
        // 4. 瞬时事件可以锁存，但旧版本不能据此发起新活动。必须重读当前对象版本。
        if (_proposals?.Approval is null && job.Subject == _handoff.Subject && result.Status == "Resolved" &&
            _ports.Values.Single(p => p.Binding.Policy.Subject == job.Subject).State.Version(ctx.States) == job.Version)
            _handoff.Replace(ctx, new(turn, job.Subject, result.Conclusion, job.Until));
    }

    /// <summary>向决定方返回当前可见的申请。读取不占用许可，也不延长原有效期。</summary>
    /// <param name="ctx">已通过决定方授权的只读帧，提供核验截止所用的逻辑时刻。</param>
    /// <returns>当前有效的意图，尚未形成申请或到达截止时返回编号为零的空视图。</returns>
    [Query("intent", Description = "查看当前有效的待审意图"), Export]
    private IntentView Intent(PluginQueryContext ctx) => _handoff.Intent(ctx);

    /// <summary>按原问题号复核独立许可，交接成功也必须等待外层根提交。</summary>
    /// <param name="ctx">决定方发起的当前事务帧，提交时沿用本次根事务。</param>
    /// <param name="turnId">决定方审核的原问题编号，必须为正。</param>
    /// <param name="decisionRef">独立决定方发布的许可编号，非空且最多 64 个字符。</param>
    /// <returns>本地拒绝或活动方回执。最近成功的问题号与许可引用相同时重放原回执。</returns>
    /// <exception cref="InvalidOperationException">活动查询或提交未返回可读取的结果。</exception>
    [Transaction("permit", Description = "以独立授权提交当前意图对应的一步活动"), Export]
    private ActivityReceipt Permit(PluginTransactionContext ctx, [Description("原意图编号")] long turnId,
        [Description("决定所有者发布的许可编号")] string decisionRef) =>
        _handoff.Deliver(ctx, turnId, decisionRef);

    /// <summary>仅向监督主体提供有界计数和进展，不披露取消凭据、决定引用或独立来源的原始投递。</summary>
    /// <param name="ctx">监督主体获准使用的只读帧，限定当前可见的状态和活动查询范围。</param>
    /// <returns>同一帧中的推理、预约、意图和活动摘要。没有活动时阶段为 <c>None</c>。</returns>
    /// <exception cref="InvalidOperationException">已知活动编号的状态查询未返回可读取的结果。</exception>
    [Query("inspect", Description = "检查调度计数和最近一次判断"), Export]
    private MindView Inspect(PluginQueryContext ctx)
    {
        var book = ctx.States.Get(_book);
        var wake = _clock.Current(ctx.States);
        var (id, phase) = _handoff.Current(ctx);
        return new(book.Received, book.Protected, book.Turns, book.Calls, book.Spent,
            _clock.Pending(ctx.States).Jobs.Length + (_proposals?.Pending(ctx) ?? 0),
            wake.State, wake.Due, wake.Generation, book.Subject,
            book.Status, book.Conclusion, _handoff.Intent(ctx).TurnId, id, phase, book.Dropped);
    }
}
