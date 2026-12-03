// ============================================================================
// 模块分层：Layer 2 - 盲盒路由与意图总线实现层 (Avls.Kernel.Events.Routing)
// 文件职责：实现两阶段匿名跨插件意图校验与原子提交钩子总线 (TwoPhaseIntentBus)。
//           支持免检直通（零监听自由拆装）、阶段一只读全员投票（一票否决零状态变更）、
//           阶段二按确定性顺序提交收集回执，以及提交完成后的内核事实留痕广播。
// 并发与边界设计说明：
//   1. 防并发双花（TOCTOU）门控：使用异步互斥信号量 _proposalGate (1, 1) 严格串行化
//      "阶段一校验 -> 阶段二提交" 的完整临界区，杜绝两个并发消费提案同时读取同一余额并通过校验。
//   2. 锁外广播防重入死锁设计：阶段二全部 CommitAsync 完成并收集完回执后，必须在向
//      IFactEventBus 发布 KernelTopics.IntentCommitted 事实事件【之前】显式释放 _proposalGate！
//      如此可确保任一订阅了 IntentCommitted 的下游插件在事件回调中级联发起新意图提案时，
//      能够顺利获取 _proposalGate，彻底根除跨总线重入死锁。
//   3. 确定性多拦截器排序：严格按 Order 升序 -> InterceptorNamespace 字典序升序 -> 注册序号升序排列，
//      确保无论插件装载顺序如何抖动，校验与提交序列恒定可重放。
// ============================================================================

using Avls.Kernel.Common;
using Avls.Kernel.Events.Contracts;

namespace Avls.Kernel.Events.Routing;

/// <summary>
/// 两阶段匿名跨插件意图校验与提交总线的默认线程安全实现。
/// </summary>
/// <remarks>
/// <para>协议不变量：</para>
/// <list type="number">
///   <item><description>无匹配拦截器时按自由免检直通放行（<see cref="IntentOutcome.IsUnmanagedPassThrough"/> 为 <see langword="true"/>），且不产生 <see cref="KernelTopics.IntentCommitted"/> 广播噪声。</description></item>
///   <item><description>存在匹配拦截器时，第一阶段完整问询全部匹配拦截器以一次性汇总所有否决理由；只要有任意一张 <see cref="IntentVoteKind.Veto"/> 选票，立即短路返回否决详情，绝不触发任何拦截器的第二阶段提交。</description></item>
///   <item><description>全票通过并完成第二阶段提交后，先释放提案互斥门控，再由 <see cref="NamespaceId.Kernel"/> 广播携带原始提案与回执快照的 <see cref="KernelTopics.IntentCommitted"/> 内部事实事件。</description></item>
/// </list>
/// </remarks>
public sealed class TwoPhaseIntentBus : IIntentHookBus, IDisposable
{
    /// <summary>
    /// <see cref="KernelTopics.IntentCommitted"/> 事实事件载荷字典中存放原始 <see cref="IntentProposal"/> 对象的标准键名。
    /// </summary>
    public const string ProposalPayloadKey = "proposal";

    /// <summary>
    /// <see cref="KernelTopics.IntentCommitted"/> 事实事件载荷字典中存放只读回执列表 <see cref="IReadOnlyList{T}"/>（元素为 <see cref="IntentReceipt"/>）的标准键名。
    /// </summary>
    public const string ReceiptsPayloadKey = "receipts";

    /// <summary>
    /// 模拟世界统一时钟，用于为自动派发的 <see cref="KernelTopics.IntentCommitted"/> 事实事件打上精确模拟时间戳。
    /// </summary>
    private readonly ISimulationClock _clock;

    /// <summary>
    /// 盲盒事实广播总线，用于在阶段二成功提交且释放门控锁后广播提交回执事实。
    /// </summary>
    private readonly IFactEventBus _factEventBus;

    /// <summary>
    /// 保护拦截器注册列表 <see cref="_interceptors"/> 与序号生成器 <see cref="_nextSequence"/> 的轻量同步锁。
    /// </summary>
    private readonly object _sync = new();

    /// <summary>
    /// 串行化提案两阶段审议（Validate + Commit）的异步互斥信号量（初始与最大计数均为 1），防止并发双花竞态。
    /// </summary>
    private readonly SemaphoreSlim _proposalGate = new(1, 1);

    /// <summary>
    /// 当前活跃的两阶段意图拦截器注册表。
    /// </summary>
    private readonly List<InterceptorRegistration> _interceptors = [];

    /// <summary>
    /// 在 <see cref="_sync"/> 保护下递增的拦截器注册序号分配器，作为相同优先级与同命名空间下的最终确定性决胜键。
    /// </summary>
    private long _nextSequence;

    /// <summary>
    /// 原子生命周期释放标志（0 表示正常运行，1 表示已调用 <see cref="Dispose"/>）。
    /// </summary>
    private int _disposed;

    /// <summary>
    /// 初始化 <see cref="TwoPhaseIntentBus"/> 实例。
    /// </summary>
    /// <param name="clock">模拟世界统一时钟接口实例。</param>
    /// <param name="factEventBus">用于广播意图已提交留痕事件的盲盒事实总线。</param>
    /// <exception cref="ArgumentNullException">当 <paramref name="clock"/> 或 <paramref name="factEventBus"/> 为 <see langword="null"/> 时抛出。</exception>
    public TwoPhaseIntentBus(ISimulationClock clock, IFactEventBus factEventBus)
    {
        ArgumentNullException.ThrowIfNull(clock);
        ArgumentNullException.ThrowIfNull(factEventBus);

        _clock = clock;
        _factEventBus = factEventBus;
    }

    /// <summary>
    /// 获取当前已注册且尚未卸载的活动意图拦截器总数。
    /// </summary>
    public int InterceptorCount
    {
        get
        {
            lock (_sync)
            {
                return _interceptors.Count;
            }
        }
    }

    /// <summary>
    /// 向意图总线注册一个两阶段校验与提交拦截器。
    /// </summary>
    /// <param name="interceptor">实现 <see cref="IIntentInterceptor"/> 契约的插件拦截器实例。</param>
    /// <returns>幂等的 <see cref="IDisposable"/> 卸载令牌；调用其 <see cref="IDisposable.Dispose"/> 即可动态移除该拦截器。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="interceptor"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentException">
    /// 当 <see cref="IIntentInterceptor.InterceptorNamespace"/> 未有效初始化，
    /// 或 <see cref="IIntentInterceptor.TopicPattern"/> 违反 <see cref="TopicMatcher.ValidatePattern"/> 规则时抛出。
    /// </exception>
    /// <exception cref="ObjectDisposedException">当当前 <see cref="TwoPhaseIntentBus"/> 实例已被释放时抛出。</exception>
    public IDisposable RegisterInterceptor(IIntentInterceptor interceptor)
    {
        ArgumentNullException.ThrowIfNull(interceptor);

        var interceptorNamespace = interceptor.InterceptorNamespace;
        if (!interceptorNamespace.IsValid)
        {
            throw new ArgumentException("意图拦截器的 InterceptorNamespace 未有效初始化。", nameof(interceptor));
        }

        TopicMatcher.ValidatePattern(interceptor.TopicPattern);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        var normalizedPattern = interceptor.TopicPattern.Trim();
        var order = interceptor.Order;

        InterceptorRegistration registration;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);

            registration = new InterceptorRegistration(
                interceptor: interceptor,
                interceptorNamespace: interceptorNamespace,
                topicPattern: normalizedPattern,
                order: order,
                sequence: ++_nextSequence);
            _interceptors.Add(registration);
        }

        return new InterceptorRegistrationHandle(this, registration);
    }

    /// <summary>
    /// 发起一次匿名跨插件意图提案，在互斥门控下依次完成匹配筛选、只读投票与有序提交，并在锁外广播提交留痕事实。
    /// </summary>
    /// <param name="proposal">待审议的不可变匿名意图提案。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>包含审批结论、免检标记、否决原因列表或提交回执列表的 <see cref="IntentOutcome"/>。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="proposal"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ObjectDisposedException">当当前 <see cref="TwoPhaseIntentBus"/> 实例已被释放时抛出。</exception>
    /// <exception cref="OperationCanceledException">当等待门控锁或拦截器执行期间 <paramref name="cancellationToken"/> 触发取消时抛出。</exception>
    public async Task<IntentOutcome> ProposeIntentAsync(
        IntentProposal proposal,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        // 进入提案串行门控，杜绝并发提案之间的 TOCTOU（检查时与使用时）资源双花竞态
        await _proposalGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var gateHeld = true;
        IReadOnlyList<IntentReceipt> receiptsReadOnly;

        try
        {
            // 1. 快照筛选所有匹配 proposal.IntentTopic 的活动拦截器
            List<InterceptorRegistration>? matched = null;
            lock (_sync)
            {
                for (var i = 0; i < _interceptors.Count; i++)
                {
                    var entry = _interceptors[i];
                    if (TopicMatcher.IsMatch(entry.TopicPattern, proposal.IntentTopic))
                    {
                        matched ??= [];
                        matched.Add(entry);
                    }
                }
            }

            // 2. 免检直通：当前无任何拦截器监听该意图主题时，释放信号量并直接放行，不广播 IntentCommitted
            if (matched is null || matched.Count == 0)
            {
                _proposalGate.Release();
                gateHeld = false;

                return new IntentOutcome
                {
                    ProposalId = proposal.ProposalId,
                    IsApproved = true,
                    IsUnmanagedPassThrough = true,
                    Vetoes = [],
                    Receipts = []
                };
            }

            // 3. 确定性排序：Order 升序 -> InterceptorNamespace 字典序升序 -> 注册序号 Sequence 升序
            if (matched.Count > 1)
            {
                matched.Sort(InterceptorRegistrationComparer.Instance);
            }

            // 4. 阶段一（只读预检投票）：按序调用全部匹配拦截器的 ValidateAsync，汇总所有否决票
            List<IntentVetoDetail>? vetoes = null;
            for (var i = 0; i < matched.Count; i++)
            {
                var entry = matched[i];
                var vote = await entry.Interceptor.ValidateAsync(proposal, cancellationToken).ConfigureAwait(false);
                if (vote.Kind == IntentVoteKind.Veto)
                {
                    vetoes ??= [];
                    vetoes.Add(new IntentVetoDetail(
                        VetoedBy: entry.InterceptorNamespace,
                        ReasonCode: string.IsNullOrWhiteSpace(vote.ReasonCode) ? "VETOED" : vote.ReasonCode,
                        ReasonForAi: vote.ReasonForAi ?? string.Empty));
                }
            }

            // 只要存在至少 1 张否决票，立即释放信号量并返回否决结果，绝对不执行阶段二！
            if (vetoes is { Count: > 0 })
            {
                _proposalGate.Release();
                gateHeld = false;

                return new IntentOutcome
                {
                    ProposalId = proposal.ProposalId,
                    IsApproved = false,
                    IsUnmanagedPassThrough = false,
                    Vetoes = vetoes.AsReadOnly(),
                    Receipts = []
                };
            }

            // 5. 阶段二（有序提交）：全票放行后按相同确定性顺序调用 CommitAsync，收集所有非 null 回执
            var receipts = new List<IntentReceipt>(matched.Count);
            for (var i = 0; i < matched.Count; i++)
            {
                var entry = matched[i];
                var receipt = await entry.Interceptor.CommitAsync(proposal, cancellationToken).ConfigureAwait(false);
                if (receipt is not null)
                {
                    receipts.Add(receipt);
                }
            }

            receiptsReadOnly = receipts.AsReadOnly();

            // 关键防死锁设计：在向事实总线广播 IntentCommitted 之前主动释放 _proposalGate，
            // 允许事件订阅者在回调中安全地嵌套调用 ProposeIntentAsync 而不会发生重入自死锁。
            _proposalGate.Release();
            gateHeld = false;
        }
        finally
        {
            if (gateHeld)
            {
                _proposalGate.Release();
            }
        }

        // 6. 锁外广播留痕：由内核命名空间发布不可变 IntentCommitted 内部事实事件（不唤醒 AI、对 AI 意识不可见）
        var payload = new Dictionary<string, object?>(capacity: 2, comparer: StringComparer.Ordinal)
        {
            [ProposalPayloadKey] = proposal,
            [ReceiptsPayloadKey] = receiptsReadOnly
        };

        var committedEvent = new FactEvent(
            source: NamespaceId.Kernel,
            topic: KernelTopics.IntentCommitted,
            simTime: _clock.Now,
            wakeupLevel: WakeupLevel.None,
            urgency: 0.0,
            isVisibleToAi: false,
            payload: payload,
            causationId: proposal.ProposalId);

        await _factEventBus.PublishAsync(committedEvent, cancellationToken).ConfigureAwait(false);

        return new IntentOutcome
        {
            ProposalId = proposal.ProposalId,
            IsApproved = true,
            IsUnmanagedPassThrough = false,
            Vetoes = [],
            Receipts = receiptsReadOnly
        };
    }

    /// <summary>
    /// 幂等地释放意图总线持有的同步信号量并清空所有已注册拦截器。
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_sync)
        {
            _interceptors.Clear();
        }

        _proposalGate.Dispose();
    }

    /// <summary>
    /// 从注册表中线程安全地移除指定拦截器条目。
    /// </summary>
    /// <param name="registration">待卸载的拦截器注册记录。</param>
    private void Unregister(InterceptorRegistration registration)
    {
        lock (_sync)
        {
            _interceptors.Remove(registration);
        }
    }

    /// <summary>
    /// 封装单个已注册拦截器及其在注册时刻冻结的路由元数据与排序键。
    /// </summary>
    private sealed class InterceptorRegistration
    {
        /// <summary>获取插件提供的拦截器实例。</summary>
        public IIntentInterceptor Interceptor { get; }

        /// <summary>获取经校验后的拦截器所属命名空间。</summary>
        public NamespaceId InterceptorNamespace { get; }

        /// <summary>获取经校验并修剪首尾空白后的主题匹配模式。</summary>
        public string TopicPattern { get; }

        /// <summary>获取执行顺序优先级数值（越小越先执行）。</summary>
        public int Order { get; }

        /// <summary>获取全局单调递增注册序号。</summary>
        public long Sequence { get; }

        /// <summary>
        /// 构造拦截器注册条目快照。
        /// </summary>
        /// <param name="interceptor">拦截器实例。</param>
        /// <param name="interceptorNamespace">拦截器所属命名空间。</param>
        /// <param name="topicPattern">规范化后的主题匹配模式。</param>
        /// <param name="order">执行优先级顺序。</param>
        /// <param name="sequence">单调递增注册序号。</param>
        public InterceptorRegistration(
            IIntentInterceptor interceptor,
            NamespaceId interceptorNamespace,
            string topicPattern,
            int order,
            long sequence)
        {
            Interceptor = interceptor;
            InterceptorNamespace = interceptorNamespace;
            TopicPattern = topicPattern;
            Order = order;
            Sequence = sequence;
        }
    }

    /// <summary>
    /// 实现拦截器确定性三级排序规则的无状态比较器：
    /// <c>Order</c> 升序 -&gt; <c>InterceptorNamespace</c> 字典序升序 -&gt; 注册序号 <c>Sequence</c> 升序。
    /// </summary>
    private sealed class InterceptorRegistrationComparer : IComparer<InterceptorRegistration>
    {
        /// <summary>全局唯一单例比较器实例。</summary>
        public static readonly InterceptorRegistrationComparer Instance = new();

        /// <summary>防止外部实例化的私有构造函数。</summary>
        private InterceptorRegistrationComparer()
        {
        }

        /// <summary>
        /// 按确定性三级排序规则比较两个拦截器注册条目。
        /// </summary>
        /// <param name="x">第一个拦截器注册条目。</param>
        /// <param name="y">第二个拦截器注册条目。</param>
        /// <returns>标准比较结果整数。</returns>
        public int Compare(InterceptorRegistration? x, InterceptorRegistration? y)
        {
            if (ReferenceEquals(x, y))
            {
                return 0;
            }

            if (x is null)
            {
                return -1;
            }

            if (y is null)
            {
                return 1;
            }

            var orderComparison = x.Order.CompareTo(y.Order);
            if (orderComparison != 0)
            {
                return orderComparison;
            }

            var namespaceComparison = x.InterceptorNamespace.CompareTo(y.InterceptorNamespace);
            if (namespaceComparison != 0)
            {
                return namespaceComparison;
            }

            return x.Sequence.CompareTo(y.Sequence);
        }
    }

    /// <summary>
    /// 提供幂等卸载能力的拦截器注册生命周期句柄。
    /// </summary>
    private sealed class InterceptorRegistrationHandle : IDisposable
    {
        /// <summary>所属意图总线引用（卸载后置空以协助垃圾回收）。</summary>
        private TwoPhaseIntentBus? _bus;

        /// <summary>绑定的拦截器注册记录（卸载后置空以协助垃圾回收）。</summary>
        private InterceptorRegistration? _registration;

        /// <summary>原子卸载状态标记（0 表示生效中，1 表示已卸载）。</summary>
        private int _disposed;

        /// <summary>
        /// 构造拦截器卸载句柄。
        /// </summary>
        /// <param name="bus">所属两阶段意图总线。</param>
        /// <param name="registration">对应的拦截器注册条目。</param>
        public InterceptorRegistrationHandle(TwoPhaseIntentBus bus, InterceptorRegistration registration)
        {
            _bus = bus;
            _registration = registration;
        }

        /// <summary>
        /// 幂等地卸载当前意图拦截器；多次重复或并发调用均安全无副作用。
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var bus = _bus;
            var registration = _registration;
            _bus = null;
            _registration = null;

            if (bus is not null && registration is not null)
            {
                bus.Unregister(registration);
            }
        }
    }
}
