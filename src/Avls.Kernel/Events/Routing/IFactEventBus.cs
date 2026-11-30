// ============================================================================
// 模块分层：Layer 2 - 盲盒路由与意图总线接口层 (Avls.Kernel.Events.Routing)
// 文件职责：定义一对多单向事实广播总线 (IFactEventBus) 与异常隔离统计契约。
// ============================================================================

using Avls.Kernel.Common;
using Avls.Kernel.Events.Contracts;

namespace Avls.Kernel.Events.Routing;

/// <summary>
/// 当某个插件的事件订阅处理器在异步执行中抛出未捕获异常时生成的故障诊断记录。
/// </summary>
/// <param name="SubscriberNamespace">发生异常的订阅方插件命名空间。</param>
/// <param name="Event">当时正在处理的事实事件信封。</param>
/// <param name="Exception">捕获到的具体异常对象。</param>
public sealed record SubscriberFaultRecord(
    NamespaceId SubscriberNamespace,
    FactEvent Event,
    Exception Exception);

/// <summary>
/// 定义微内核盲盒事实广播事件总线契约：负责按主题模式或语义标签执行一对多异步事件投递、
/// 单插件故障沙箱隔离，并将携带唤醒意图的事件移交唤醒仲裁管道。
/// </summary>
public interface IFactEventBus
{
    /// <summary>获取自启动以来累计成功发布的事实事件总数。</summary>
    long PublishedCount { get; }

    /// <summary>获取因订阅方插件代码抛错而被沙箱隔离捕获的累计异常次数。</summary>
    long IsolatedFaultCount { get; }

    /// <summary>
    /// 按事件主题模式订阅事实广播（支持精确主题如 <c>"kernel.span.interrupted"</c>、前缀通配如 <c>"health.*"</c> 或全局通配 <c>"*"</c>）。
    /// </summary>
    /// <param name="subscriberNamespace">订阅方插件命名空间（用于故障归因审计）。</param>
    /// <param name="topicPattern">要匹配的主题模式字符串。</param>
    /// <param name="handler">异步事件回调委托。</param>
    /// <returns>用于取消订阅的 <see cref="IDisposable"/> 句柄。</returns>
    IDisposable SubscribeTopic(
        NamespaceId subscriberNamespace,
        string topicPattern,
        Func<FactEvent, CancellationToken, ValueTask> handler);

    /// <summary>
    /// 按抽象语义标签订阅事实广播（当 <see cref="FactEvent.SemanticTags"/> 包含指定标签时触发，实现发布方与订阅方彻底解耦）。
    /// </summary>
    /// <param name="subscriberNamespace">订阅方插件命名空间。</param>
    /// <param name="semanticTag">要监听的语义标签（如 <c>"late_night"</c>）。</param>
    /// <param name="handler">异步事件回调委托。</param>
    /// <returns>用于取消订阅的 <see cref="IDisposable"/> 句柄。</returns>
    IDisposable SubscribeTag(
        NamespaceId subscriberNamespace,
        string semanticTag,
        Func<FactEvent, CancellationToken, ValueTask> handler);

    /// <summary>
    /// 向事件总线发布一条不可变事实事件：依次在异常隔离沙箱中通知所有匹配的插件订阅者，
    /// 若事件的 <see cref="FactEvent.WakeupLevel"/> 非 <see cref="WakeupLevel.None"/> 则转发至唤醒仲裁回调。
    /// </summary>
    /// <param name="factEvent">待广播的不可变事实事件。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    Task PublishAsync(FactEvent factEvent, CancellationToken cancellationToken = default);
}
