// ============================================================================
// 模块分层：K1 - Avls.Kernel.Runtime.Dispatch
// 文件职责：从当前帧提取真实调用者，转交统一注册表执行，保持联合回滚和作用域检查。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.Transactions;

namespace Avls.Kernel.Runtime.Dispatch;

/// <summary>为当前事务帧提供唯一的句柄调用、未来安排、只读查询与发现入口。</summary>
/// <remarks>直接调用者固定为当前帧所有者，调用方不能传入主体。任何操作均受事务线程与生命周期约束。</remarks>
public static class DispatchExtensions
{
    /// <summary>在共享草稿的嵌套帧内执行目标事务，暂时挂起当前帧。</summary>
    /// <param name="context">当前有效事务帧。</param>
    /// <param name="handle">已在同一运行实例注册的目标事务。</param>
    /// <param name="args">由目标输入契约检查的不可变参数。</param>
    /// <returns>公开能力前置检查失败或经验证的暂定结果，根回滚会撤销所有嵌套变更。</returns>
    /// <exception cref="ArgumentException">句柄无效、跨实例或私有调用参数非法，投毒根事务。</exception>
    /// <exception cref="UnauthorizedAccessException">私有定义访问越权或缺少必要触发权限。</exception>
    /// <exception cref="TransactionRejectedException">被调用者拒绝，根事务不能提交业务修改。</exception>
    /// <exception cref="InvalidOperationException">上下文失效或协议违规。</exception>
    public static InvokeReceipt Invoke(this TransactionContext context, TransactionHandle handle, EncodedValue args)
    {
        var session = ActiveSession(context);
        return ((TransactionRegistry)session.Dispatcher).Invoke(session, CallerPrincipal.FromOwner(context.FrameOwner), handle, args);
    }

    /// <summary>在当前草稿暂存工作，提交成功后按目标时刻和序号进入统一队列。</summary>
    /// <param name="context">当前有效帧。</param>
    /// <param name="handle">允许调度的同实例事务。</param>
    /// <param name="args">待验证的不可变参数，接纳后不会被调用方修改。</param>
    /// <param name="dueAt">不得早于当前草稿时刻。</param>
    /// <param name="rejectionPolicyOverride">只有目标所有者允许覆盖，默认沿用注册值。</param>
    /// <returns>永不复用的工作身份。回滚后该身份对应的工作不存在。</returns>
    /// <exception cref="ArgumentException">参数、时间或句柄非法。</exception>
    /// <exception cref="UnauthorizedAccessException">越权调度或覆盖他人策略。</exception>
    /// <exception cref="InvalidOperationException">上下文失效、工作表已满或协议违规。</exception>
    /// <exception cref="OverflowException">工作号或排序序号已耗尽。</exception>
    /// <exception cref="TransactionRejectedException">调度目标动态不可用。</exception>
    public static WorkId Schedule(this TransactionContext context, TransactionHandle handle, EncodedValue args,
        LogicalInstant dueAt, RejectionPolicy? rejectionPolicyOverride = null)
    {
        var session = ActiveSession(context);
        return session.StageSchedule(context.FrameOwner, WorkIssuerKind.Owner, handle, args, dueAt,
            rejectionPolicyOverride, session.CurrentWorkId);
    }

    /// <summary>基于当前草稿执行同步只读查询。查询期间暂停调用者帧，杜绝借权写入。</summary>
    /// <param name="context">当前有效事务帧。</param>
    /// <param name="handle">同实例的只读查询句柄。</param>
    /// <param name="args">按目标契约验证的参数。</param>
    /// <returns>未提交视图中的查询结果或前置条件失败。</returns>
    /// <exception cref="InvalidOperationException">上下文失效或查询协议故障，根事务不可提交。</exception>
    public static QueryReceipt Query(this TransactionContext context, QueryHandle handle, EncodedValue args)
    {
        var session = ActiveSession(context);
        return session.RunReadOnly(() =>
        {
            var receipt = ((TransactionRegistry)session.Dispatcher).ExecuteQueryInView(
                CallerPrincipal.FromOwner(context.FrameOwner), handle, args, session.Draft.CurrentState,
                session.Draft.Now, session.PendingRevision, session.CallbackScopeTracker, out var violation);
            if (violation)
            {
                throw new InvalidOperationException("Query protocol violation.");
            }

            return receipt;
        });
    }

    /// <summary>根据当前草稿和真实帧所有者发现已授权且可用的能力。</summary>
    /// <param name="context">当前有效事务帧。</param>
    /// <param name="modeFilter">待筛选的入口集合，空集合表示全部入口。</param>
    /// <returns>一致版本的只读目录快照，不能代替后续执行鉴权。</returns>
    /// <exception cref="InvalidOperationException">上下文失效或可用性谓词违规。</exception>
    public static CapabilityCatalogSnapshot Discover(this TransactionContext context,
        CapabilityAccessModes modeFilter = CapabilityAccessModes.None)
    {
        var session = ActiveSession(context);
        return session.RunReadOnly(() => ((TransactionRegistry)session.Dispatcher).Catalog.Discover(
            CallerPrincipal.FromOwner(context.FrameOwner), session.Draft.CurrentState, session.Draft.Now,
            session.PendingRevision, modeFilter, session.CallbackScopeTracker));
    }

    private static TransactionSession ActiveSession(TransactionContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.ValidateForExtensionCall().Session;
    }
}
