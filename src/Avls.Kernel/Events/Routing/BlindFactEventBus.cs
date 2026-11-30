// ============================================================================
// 模块分层：Layer 2 - 盲盒路由与意图总线实现层 (Avls.Kernel.Events.Routing)
// 文件职责：实现微内核盲盒事实广播事件总线 (BlindFactEventBus)，支持基于主题模式与
//           抽象语义标签的一对多异步订阅分发、跨维度重复命中去重、单插件故障沙箱隔离，
//           以及面向认知唤醒仲裁管道的尾端异步移交。
// 并发与边界设计说明：
//   1. 采用“锁内极速快照 + 锁外异步派发”模型：轻量对象锁 _sync 仅保护订阅注册表的增删
//      与快照提取，绝不在持锁期间调用任何订阅插件回调、故障观测器或唤醒回调，彻底消除重入死锁。
//   2. 严格确定性顺序与双重命中去重：所有主题订阅与标签订阅共享单调递增注册序号并维护自然有序列表；
//      若同一 (SubscriberNamespace, Handler) 同时经由主题模式与语义标签命中同一事实事件，
//      快照阶段自动去重，确保该处理器在单次广播中按最早注册顺位仅触发一次。
//   3. 单插件故障沙箱：任一订阅者抛出非取消异常时均在独立沙箱内捕获、递增隔离计数并通知观测器，
//      绝不阻断后续订阅者执行或下游认知唤醒链路；仅当外部取消令牌显式请求取消时透传取消异常。
// ============================================================================

using Avls.Kernel.Common;
using Avls.Kernel.Events.Contracts;

namespace Avls.Kernel.Events.Routing;

/// <summary>
/// 微内核盲盒事实广播事件总线的默认线程安全实现。
/// </summary>
/// <remarks>
/// 严格遵循微内核“语义失明原则”：路由层仅读取 <see cref="FactEvent.Topic"/>、<see cref="FactEvent.SemanticTags"/>
/// 与 <see cref="FactEvent.WakeupLevel"/> 信封头字段，绝不触碰或解析冻结载荷 <see cref="FactEvent.Payload"/>。
/// </remarks>
public sealed class BlindFactEventBus : IFactEventBus
{
    /// <summary>
    /// 保护订阅列表 <see cref="_subscriptions"/> 与注册序号分配器 <see cref="_nextSequence"/> 的轻量同步锁。
    /// 严禁在持有此锁期间调用任何外部异步或同步委托。
    /// </summary>
    private readonly object _sync = new();

    /// <summary>
    /// 按注册时间（即单调递增序号 <see cref="SubscriptionEntry.Sequence"/>）严格升序排列的活动订阅表。
    /// 由于新订阅恒追加至末尾且退订移除不改变相对次序，列表始终保持天然升序。
    /// </summary>
    private readonly List<SubscriptionEntry> _subscriptions = [];

    /// <summary>
    /// 可选的订阅者异常隔离诊断观测回调，用于日志记录或遥测告警。
    /// </summary>
    private readonly Action<SubscriberFaultRecord>? _faultObserver;

    /// <summary>
    /// 在 <see cref="_sync"/> 锁保护下递增的全局订阅注册序号生成器，保证确定性派发次序。
    /// </summary>
    private long _nextSequence;

    /// <summary>
    /// 累计已进入发布流程的事实事件计数（通过 <see cref="Interlocked"/> 原子读写）。
    /// </summary>
    private long _publishedCount;

    /// <summary>
    /// 累计被故障沙箱捕获并隔离的订阅者未处理异常次数（通过 <see cref="Interlocked"/> 原子读写）。
    /// </summary>
    private long _isolatedFaultCount;

    /// <summary>
    /// 下游认知唤醒仲裁管道入口委托（支持运行时通过 <see cref="Volatile"/> 无锁安全热绑定或替换）。
    /// </summary>
    private Func<FactEvent, CancellationToken, Task>? _wakeupSink;

    /// <summary>
    /// 初始化 <see cref="BlindFactEventBus"/> 实例。
    /// </summary>
    /// <param name="wakeupSink">
    /// 可选的唤醒下游接收回调；当发布的事件 <see cref="FactEvent.WakeupLevel"/> 不为 <see cref="WakeupLevel.None"/> 时，
    /// 在所有普通订阅者执行完毕后调用。也可在构造后通过 <see cref="SetWakeupSink"/> 延迟绑定。
    /// </param>
    /// <param name="faultObserver">
    /// 可选的故障观测器回调；当某个插件订阅处理器抛出非取消异常被沙箱捕获时触发。
    /// </param>
    public BlindFactEventBus(
        Func<FactEvent, CancellationToken, Task>? wakeupSink = null,
        Action<SubscriberFaultRecord>? faultObserver = null)
    {
        _wakeupSink = wakeupSink;
        _faultObserver = faultObserver;
    }

    /// <summary>
    /// 获取自总线启动以来累计发布的事实事件总数。
    /// </summary>
    public long PublishedCount => Interlocked.Read(ref _publishedCount);

    /// <summary>
    /// 获取因订阅方插件回调抛出异常而被总线故障沙箱成功隔离的累计次数。
    /// </summary>
    public long IsolatedFaultCount => Interlocked.Read(ref _isolatedFaultCount);

    /// <summary>
    /// 动态设置或替换下游认知唤醒仲裁回调（用于解决总线与唤醒仲裁器之间的双向装配循环依赖）。
    /// </summary>
    /// <param name="wakeupSink">新的唤醒下游回调委托；传入 <see langword="null"/> 表示卸载唤醒回调。</param>
    public void SetWakeupSink(Func<FactEvent, CancellationToken, Task>? wakeupSink)
    {
        Volatile.Write(ref _wakeupSink, wakeupSink);
    }

    /// <summary>
    /// 按事件主题匹配模式注册异步事实事件订阅者。
    /// </summary>
    /// <param name="subscriberNamespace">订阅方插件命名空间标识（必须有效初始化，用于异常归因审计与去重）。</param>
    /// <param name="topicPattern">要匹配的主题模式（支持 <c>"*"</c>、<c>"&lt;prefix&gt;.*"</c> 或精确多段主题）。</param>
    /// <param name="handler">接收不可变事实事件的异步处理委托。</param>
    /// <returns>幂等的 <see cref="IDisposable"/> 取消订阅句柄；重复调用 <see cref="IDisposable.Dispose"/> 安全无副作用。</returns>
    /// <exception cref="ArgumentException">
    /// 当 <paramref name="subscriberNamespace"/> 未有效初始化，或 <paramref name="topicPattern"/> 违反模式语法时抛出。
    /// </exception>
    /// <exception cref="ArgumentNullException">当 <paramref name="handler"/> 为 <see langword="null"/> 时抛出。</exception>
    public IDisposable SubscribeTopic(
        NamespaceId subscriberNamespace,
        string topicPattern,
        Func<FactEvent, CancellationToken, ValueTask> handler)
    {
        if (!subscriberNamespace.IsValid)
        {
            throw new ArgumentException("订阅方命名空间标识未有效初始化。", nameof(subscriberNamespace));
        }

        TopicMatcher.ValidatePattern(topicPattern);
        ArgumentNullException.ThrowIfNull(handler);

        var normalizedPattern = topicPattern.Trim();
        SubscriptionEntry entry;
        lock (_sync)
        {
            entry = new SubscriptionEntry(
                sequence: ++_nextSequence,
                isTopicSubscription: true,
                subscriberNamespace: subscriberNamespace,
                criteria: normalizedPattern,
                handler: handler);
            _subscriptions.Add(entry);
        }

        return new SubscriptionHandle(this, entry);
    }

    /// <summary>
    /// 按抽象语义标签注册异步事实事件订阅者，实现发布插件与订阅插件之间的零命名耦合联动。
    /// </summary>
    /// <param name="subscriberNamespace">订阅方插件命名空间标识（必须有效初始化）。</param>
    /// <param name="semanticTag">要监听的语义标签字符串（不能为空白，首尾空白修剪后按精确序号字节序匹配）。</param>
    /// <param name="handler">接收不可变事实事件的异步处理委托。</param>
    /// <returns>幂等的 <see cref="IDisposable"/> 取消订阅句柄；重复调用 <see cref="IDisposable.Dispose"/> 安全无副作用。</returns>
    /// <exception cref="ArgumentException">
    /// 当 <paramref name="subscriberNamespace"/> 未有效初始化，或 <paramref name="semanticTag"/> 为空白字符串或 <see langword="null"/> 时抛出。
    /// </exception>
    /// <exception cref="ArgumentNullException">当 <paramref name="handler"/> 为 <see langword="null"/> 时抛出。</exception>
    public IDisposable SubscribeTag(
        NamespaceId subscriberNamespace,
        string semanticTag,
        Func<FactEvent, CancellationToken, ValueTask> handler)
    {
        if (!subscriberNamespace.IsValid)
        {
            throw new ArgumentException("订阅方命名空间标识未有效初始化。", nameof(subscriberNamespace));
        }

        if (string.IsNullOrWhiteSpace(semanticTag))
        {
            throw new ArgumentException("订阅的语义标签不能为空白字符串或 null。", nameof(semanticTag));
        }

        ArgumentNullException.ThrowIfNull(handler);

        var normalizedTag = semanticTag.Trim();
        SubscriptionEntry entry;
        lock (_sync)
        {
            entry = new SubscriptionEntry(
                sequence: ++_nextSequence,
                isTopicSubscription: false,
                subscriberNamespace: subscriberNamespace,
                criteria: normalizedTag,
                handler: handler);
            _subscriptions.Add(entry);
        }

        return new SubscriptionHandle(this, entry);
    }

    /// <summary>
    /// 向盲盒总线广播一条不可变事实事件：按注册顺序去重通知所有匹配的订阅者（单插件故障沙箱隔离），
    /// 并在携带唤醒意图时移交下游唤醒仲裁回调。
    /// </summary>
    /// <param name="factEvent">待发布的不可变事实事件信封。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>表示广播及可选唤醒移交全流程完成的异步任务。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="factEvent"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="OperationCanceledException">当 <paramref name="cancellationToken"/> 已请求取消且执行流响应取消时抛出。</exception>
    public async Task PublishAsync(FactEvent factEvent, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(factEvent);

        Interlocked.Increment(ref _publishedCount);

        // 阶段 1：在轻量同步锁内快照筛选所有匹配的主题订阅与语义标签订阅。
        // 由于 _subscriptions 严格按单调递增 Sequence 升序维护，遍历顺序即为注册先后顺序；
        // 使用 DedupKey 对同一 (SubscriberNamespace, Handler) 跨维度重复命中执行保留首次的去重。
        List<SubscriptionEntry>? matchedSnapshot = null;
        lock (_sync)
        {
            HashSet<SubscriberHandlerKey>? seenHandlers = null;

            for (var i = 0; i < _subscriptions.Count; i++)
            {
                var sub = _subscriptions[i];
                if (!sub.Matches(factEvent))
                {
                    continue;
                }

                matchedSnapshot ??= [];
                if (matchedSnapshot.Count == 0)
                {
                    matchedSnapshot.Add(sub);
                    continue;
                }

                // 仅在至少出现第 2 条匹配订阅时惰性初始化去重哈希表，保持零/单订阅热路径极低开销
                seenHandlers ??=
                [
                    new SubscriberHandlerKey(
                        matchedSnapshot[0].SubscriberNamespace,
                        matchedSnapshot[0].Handler)
                ];

                if (seenHandlers.Add(new SubscriberHandlerKey(sub.SubscriberNamespace, sub.Handler)))
                {
                    matchedSnapshot.Add(sub);
                }
            }
        }

        // 阶段 2：在锁外按注册顺序依次调用各订阅者回调，每个订阅者包裹在独立故障隔离沙箱内。
        if (matchedSnapshot is not null)
        {
            for (var i = 0; i < matchedSnapshot.Count; i++)
            {
                var sub = matchedSnapshot[i];
                try
                {
                    await sub.Handler(factEvent, cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    Interlocked.Increment(ref _isolatedFaultCount);
                    InvokeFaultObserverSafely(new SubscriberFaultRecord(sub.SubscriberNamespace, factEvent, ex));
                }
            }
        }

        // 阶段 3：所有普通订阅者执行完毕后，若事件带有认知唤醒级别，移交唤醒仲裁下游回调。
        if (factEvent.WakeupLevel != WakeupLevel.None)
        {
            var sink = Volatile.Read(ref _wakeupSink);
            if (sink is not null)
            {
                await sink(factEvent, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// 从内部订阅表中线程安全地移除指定订阅条目。
    /// </summary>
    /// <param name="entry">待卸载的订阅条目实例。</param>
    private void Unsubscribe(SubscriptionEntry entry)
    {
        lock (_sync)
        {
            _subscriptions.Remove(entry);
        }
    }

    /// <summary>
    /// 在保护性沙箱内调用外部故障观测器，防止日志或监控回调自身抛错破坏事件总线主流程。
    /// </summary>
    /// <param name="record">封装了故障命名空间、事件与异常详情的诊断记录。</param>
    private void InvokeFaultObserverSafely(SubscriberFaultRecord record)
    {
        if (_faultObserver is null)
        {
            return;
        }

        try
        {
            _faultObserver.Invoke(record);
        }
        catch
        {
            // 防御性吞咽观测器自身异常，确保单插件故障审计绝不二次炸毁总线或阻断后续订阅者。
        }
    }

    /// <summary>
    /// 用于对同一插件命名空间与同一回调委托组合执行跨主题/跨标签双重命中去重的复合键。
    /// </summary>
    private readonly struct SubscriberHandlerKey : IEquatable<SubscriberHandlerKey>
    {
        /// <summary>订阅方插件命名空间。</summary>
        private readonly NamespaceId _subscriberNamespace;

        /// <summary>事件处理委托引用。</summary>
        private readonly Func<FactEvent, CancellationToken, ValueTask> _handler;

        /// <summary>
        /// 构造去重复合键实例。
        /// </summary>
        /// <param name="subscriberNamespace">订阅方插件命名空间。</param>
        /// <param name="handler">订阅回调委托。</param>
        public SubscriberHandlerKey(
            NamespaceId subscriberNamespace,
            Func<FactEvent, CancellationToken, ValueTask> handler)
        {
            _subscriberNamespace = subscriberNamespace;
            _handler = handler;
        }

        /// <summary>
        /// 判断两个订阅去重键是否代表同一命名空间下的同一回调委托。
        /// </summary>
        /// <param name="other">要比较的另一个复合键。</param>
        /// <returns>若命名空间与委托均相等则返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
        public bool Equals(SubscriberHandlerKey other) =>
            _subscriberNamespace.Equals(other._subscriberNamespace)
            && EqualityComparer<Func<FactEvent, CancellationToken, ValueTask>>.Default.Equals(_handler, other._handler);

        /// <inheritdoc />
        public override bool Equals(object? obj) =>
            obj is SubscriberHandlerKey other && Equals(other);

        /// <inheritdoc />
        public override int GetHashCode() =>
            HashCode.Combine(_subscriberNamespace, _handler);
    }

    /// <summary>
    /// 表示单条不可变的内部主题或语义标签订阅注册记录。
    /// </summary>
    private sealed class SubscriptionEntry
    {
        /// <summary>获取全局单调递增注册序号。</summary>
        public long Sequence { get; }

        /// <summary>指示该条目是否为主题模式订阅（<see langword="true"/> 为主题订阅，<see langword="false"/> 为语义标签订阅）。</summary>
        public bool IsTopicSubscription { get; }

        /// <summary>获取订阅方插件命名空间标识。</summary>
        public NamespaceId SubscriberNamespace { get; }

        /// <summary>获取规范化后的主题模式字符串或精确语义标签名。</summary>
        public string Criteria { get; }

        /// <summary>获取异步事件处理委托。</summary>
        public Func<FactEvent, CancellationToken, ValueTask> Handler { get; }

        /// <summary>
        /// 初始化一条订阅注册记录。
        /// </summary>
        /// <param name="sequence">单调递增注册序号。</param>
        /// <param name="isTopicSubscription">是否为主题模式订阅。</param>
        /// <param name="subscriberNamespace">订阅方命名空间。</param>
        /// <param name="criteria">已修剪空白的主题模式或语义标签。</param>
        /// <param name="handler">异步处理委托。</param>
        public SubscriptionEntry(
            long sequence,
            bool isTopicSubscription,
            NamespaceId subscriberNamespace,
            string criteria,
            Func<FactEvent, CancellationToken, ValueTask> handler)
        {
            Sequence = sequence;
            IsTopicSubscription = isTopicSubscription;
            SubscriberNamespace = subscriberNamespace;
            Criteria = criteria;
            Handler = handler;
        }

        /// <summary>
        /// 判断当前订阅条目是否匹配给定的事实事件。
        /// </summary>
        /// <param name="factEvent">待匹配的事实事件。</param>
        /// <returns>匹配成功返回 <see langword="true"/>，否则返回 <see langword="false"/>。</returns>
        public bool Matches(FactEvent factEvent)
        {
            if (IsTopicSubscription)
            {
                return TopicMatcher.IsMatch(Criteria, factEvent.Topic);
            }

            // FactEvent.SemanticTags 在构造时已使用 StringComparer.Ordinal 规范化冻结，Contains 即为精确 Ordinal 匹配
            return factEvent.SemanticTags.Contains(Criteria);
        }
    }

    /// <summary>
    /// 提供幂等退订能力的 <see cref="IDisposable"/> 订阅生命周期句柄。
    /// </summary>
    private sealed class SubscriptionHandle : IDisposable
    {
        /// <summary>所属事件总线引用（退订后置空以协助垃圾回收）。</summary>
        private BlindFactEventBus? _bus;

        /// <summary>绑定的内部订阅条目（退订后置空以协助垃圾回收）。</summary>
        private SubscriptionEntry? _entry;

        /// <summary>原子退订状态标记（0 表示生效中，1 表示已退订）。</summary>
        private int _disposed;

        /// <summary>
        /// 构造订阅退订句柄。
        /// </summary>
        /// <param name="bus">所属事实事件总线。</param>
        /// <param name="entry">对应的订阅条目。</param>
        public SubscriptionHandle(BlindFactEventBus bus, SubscriptionEntry entry)
        {
            _bus = bus;
            _entry = entry;
        }

        /// <summary>
        /// 幂等地解除当前事件订阅；多次并发或重复调用均安全且无额外副作用。
        /// </summary>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            var bus = _bus;
            var entry = _entry;
            _bus = null;
            _entry = null;

            if (bus is not null && entry is not null)
            {
                bus.Unsubscribe(entry);
            }
        }
    }
}
