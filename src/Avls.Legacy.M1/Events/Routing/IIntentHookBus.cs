// ============================================================================
// 模块分层：Layer 2 - 盲盒路由与意图总线接口层 (Avls.Kernel.Events.Routing)
// 文件职责：定义匿名跨插件两阶段意图校验与原子提交钩子总线契约 (IIntentHookBus)。
// ============================================================================

using Avls.Kernel.Events.Contracts;

namespace Avls.Kernel.Events.Routing;

/// <summary>
/// 定义两阶段匿名跨插件意图校验总线契约：支持插件在不耦合任何目标插件名称的前提下，
/// 对前置条件与共享资源扣减（如消费扣款、预算校验、状态准入）执行全员只读投票与有序提交。
/// </summary>
public interface IIntentHookBus
{
    /// <summary>
    /// 注册一个两阶段意图拦截器。调用返回对象的 <see cref="IDisposable.Dispose"/> 即可动态卸载拦截器。
    /// </summary>
    /// <param name="interceptor">实现 <see cref="IIntentInterceptor"/> 的插件拦截器实例。</param>
    /// <returns>用于解除注册的 <see cref="IDisposable"/> 令牌。</returns>
    IDisposable RegisterInterceptor(IIntentInterceptor interceptor);

    /// <summary>
    /// 发起一次匿名跨插件意图提案：
    /// <list type="number">
    ///   <item><description>若当前无任何拦截器匹配该意图主题，默认按免检放行（<c>IsUnmanagedPassThrough = true</c>）返回批准。</description></item>
    ///   <item><description>阶段一按 <see cref="IIntentInterceptor.Order"/> 顺序调用所有匹配拦截器的 <see cref="IIntentInterceptor.ValidateAsync"/>；任一拦截器投出 <see cref="IntentVoteKind.Veto"/> 则立即终止并零状态变更返回否决详情。</description></item>
    ///   <item><description>阶段二在全票通过后按序调用 <see cref="IIntentInterceptor.CommitAsync"/> 收集回执，并在事实总线上自动广播 <see cref="KernelTopics.IntentCommitted"/> 事件。</description></item>
    /// </list>
    /// </summary>
    /// <param name="proposal">待审议的匿名意图提案。</param>
    /// <param name="cancellationToken">异步取消令牌。</param>
    /// <returns>包含放行状态、否决详情或提交回执的 <see cref="IntentOutcome"/>。</returns>
    Task<IntentOutcome> ProposeIntentAsync(IntentProposal proposal, CancellationToken cancellationToken = default);
}
