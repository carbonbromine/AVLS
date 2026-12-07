// ============================================================================
// 模块分层：K1 - Runtime.Dispatch（Avls.Kernel.Runtime.Dispatch）
// 文件职责：提供事务上下文上的扩展调用入口 Invoke 与 Schedule，使事务处理函数可在
//           共享草稿内同步联合其他 Owner 或派生未来工作，并在违例时先投毒后抛出。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.Transactions;

namespace Avls.Kernel.Runtime.Dispatch;

/// <summary>
/// 为 <see cref="TransactionContext"/> 提供受控内部联合调用（<see cref="Invoke{TArgs, TResult}"/>）
/// 与工作安排（<see cref="Schedule{TArgs, TResult}"/>）扩展方法。
/// </summary>
public static class DispatchExtensions
{
    /// <summary>
    /// 在当前顶层事务共享草稿的嵌套执行帧中同步调用另一个已注册事务处理函数。
    /// </summary>
    /// <typeparam name="TArgs">目标事务输入参数类型。</typeparam>
    /// <typeparam name="TResult">目标事务返回值类型。</typeparam>
    /// <param name="context">当前活跃的事务上下文。</param>
    /// <param name="handle">目标事务定义句柄，必须属于同一运行实例且具备 <see cref="TransactionPermissions.InternalInvokable"/> 权限。</param>
    /// <param name="args">传递给目标处理函数的参数，将在入帧前经深度隔离。</param>
    /// <returns>经过深度隔离后物化的目标事务返回值。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="context"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentException">当 <paramref name="handle"/> 未初始化、类型不匹配或属于其他运行实例时抛出（并投毒当前事务）。</exception>
    /// <exception cref="UnauthorizedAccessException">当目标事务未授权 <see cref="TransactionPermissions.InternalInvokable"/> 时抛出（并投毒当前事务）。</exception>
    /// <exception cref="InvalidOperationException">当上下文失效、跨线程访问、超出最大调用深度或入参/返回值隔离失败时抛出（并投毒当前事务）。</exception>
    /// <exception cref="TransactionRejectedException">当被调用处理函数显式调用 <see cref="TransactionContext.Reject"/> 时抛出（保留拒绝状态，即使被捕获也拒绝顶层提交）。</exception>
    public static TResult Invoke<TArgs, TResult>(
        this TransactionContext context,
        TransactionHandle<TArgs, TResult> handle,
        TArgs args)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ValidateForExtensionCall();

        // 1. 先检查句柄基本合法性与运行作用域，防止伪造或跨实例句柄绕过注册表校验。
        if (!handle.IsValid || !ReferenceEquals(handle.Token.Scope, context.Session.Scope))
        {
            var ex = new ArgumentException(
                $"TransactionHandle '{handle}' is uninitialized or belongs to a different runtime instance.",
                nameof(handle));
            context.Session.Poison(ex);
            throw ex;
        }

        // 2. 委托运行期分派器校验权限、切换 Owner 执行帧并完成入参/返回值双向隔离。
        return context.Session.Dispatcher.InvokeInSession<TArgs, TResult>(
            context.Session,
            handle.Token,
            args);
    }

    /// <summary>
    /// 在当前事务草稿中安排一项未来或当前时刻独立执行的待处理工作；仅在顶层事务成功提交后生效。
    /// </summary>
    /// <typeparam name="TArgs">目标事务输入参数类型。</typeparam>
    /// <typeparam name="TResult">目标事务返回值类型。</typeparam>
    /// <param name="context">当前活跃的事务上下文。</param>
    /// <param name="handle">目标事务定义句柄，必须属于同一运行实例且具备 <see cref="TransactionPermissions.Schedulable"/> 权限。</param>
    /// <param name="args">工作参数载荷，将在暂存时立即冻结隔离。</param>
    /// <param name="dueAt">预定执行逻辑时刻，必须大于或等于当前 <see cref="TransactionContext.Now"/>。</param>
    /// <param name="rejectionPolicyOverride">可选的拒绝策略覆盖；为 <see langword="null"/> 时继承事务定义默认策略。</param>
    /// <returns>分配给本次待处理工作实例且永不复用的 <see cref="WorkId"/>。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="context"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="ArgumentException">当 <paramref name="handle"/> 未初始化、类型不匹配或属于其他运行实例时抛出（并投毒当前事务）。</exception>
    /// <exception cref="UnauthorizedAccessException">当目标事务未授权 <see cref="TransactionPermissions.Schedulable"/> 时抛出（并投毒当前事务）。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当 <paramref name="dueAt"/> 早于当前 <see cref="TransactionContext.Now"/> 时抛出（并投毒当前事务）。</exception>
    /// <exception cref="InvalidOperationException">当上下文失效、跨线程访问、达到最大待处理工作上限或参数隔离失败时抛出（并投毒当前事务）。</exception>
    /// <exception cref="OverflowException">当工作身份或安排序号超出 <see cref="long.MaxValue"/> 时抛出（并投毒当前事务）。</exception>
    public static WorkId Schedule<TArgs, TResult>(
        this TransactionContext context,
        TransactionHandle<TArgs, TResult> handle,
        TArgs args,
        LogicalInstant dueAt,
        RejectionPolicy? rejectionPolicyOverride = null)
    {
        ArgumentNullException.ThrowIfNull(context);
        context.ValidateForExtensionCall();

        // 1. 先检查句柄基本合法性与运行作用域；非法句柄必须在抛出前投毒当前会话。
        if (!handle.IsValid || !ReferenceEquals(handle.Token.Scope, context.Session.Scope))
        {
            var ex = new ArgumentException(
                $"TransactionHandle '{handle}' is uninitialized or belongs to a different runtime instance.",
                nameof(handle));
            context.Session.Poison(ex);
            throw ex;
        }

        // 2. 在草稿中暂存安排工作并关联当前事务的 Owner 与上游 WorkId。
        return context.Session.StageSchedule(
            context.FrameOwner,
            WorkIssuerKind.Owner,
            handle.Token,
            args,
            dueAt,
            rejectionPolicyOverride,
            context.Session.CurrentWorkId);
    }
}
