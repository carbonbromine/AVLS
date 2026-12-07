// ============================================================================
// 模块分层：K1 - Runtime.Dispatch（Avls.Kernel.Runtime.Dispatch）
// 文件职责：定义静态事务定义抽象 TransactionDefinition 及强类型实现，负责入参冻结、
//           执行帧内同步调用、返回值冻结与出帧物化，确保调用与返回跨边界完全隔离。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;

namespace Avls.Kernel.Runtime.Dispatch;

/// <summary>
/// 擦除泛型后的内部事务定义基类，供运行期按 <see cref="TransactionToken"/> 统一调度执行。
/// </summary>
internal abstract class TransactionDefinition
{
    protected TransactionDefinition(TransactionToken token)
    {
        Token = token;
    }

    internal TransactionToken Token { get; }

    /// <summary>冻结未经类型化的入参对象（用于 Schedule 与 PredictionCandidate）。</summary>
    internal abstract object? FreezeArgsUntyped(object? rawArgs);

    /// <summary>在给定会话的受控帧内执行已冻结入参，并返回隔离物化后的结果对象。</summary>
    internal abstract object? ExecuteFrozenInSession(TransactionSession session, object? frozenArgs);
}

/// <summary>
/// 强类型静态事务定义，封装同步处理委托及入参/返回值双向隔离器。
/// </summary>
internal sealed class TransactionDefinition<TArgs, TResult> : TransactionDefinition
{
    private readonly Func<TransactionContext, TArgs, TResult> _handler;
    private readonly ValueSlotIsolation<TArgs> _argsIsolation;
    private readonly ValueSlotIsolation<TResult> _resultIsolation;

    internal TransactionDefinition(
        TransactionToken token,
        Func<TransactionContext, TArgs, TResult> handler,
        ValueSlotIsolation<TArgs> argsIsolation,
        ValueSlotIsolation<TResult> resultIsolation)
        : base(token)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(argsIsolation);
        ArgumentNullException.ThrowIfNull(resultIsolation);

        _handler = handler;
        _argsIsolation = argsIsolation;
        _resultIsolation = resultIsolation;
    }

    internal object? FreezeArgs(TArgs rawArgs) => _argsIsolation.Freeze(rawArgs);

    internal override object? FreezeArgsUntyped(object? rawArgs) => _argsIsolation.FreezeUntyped(rawArgs);

    /// <summary>
    /// 在现有会话的子帧中同步执行联合 <c>Invoke</c>，并在入帧前与出帧后完成双向深度隔离。
    /// </summary>
    internal TResult InvokeInSession(TransactionSession session, TArgs args)
    {
        ArgumentNullException.ThrowIfNull(session);

        // 1. 进入被调用方帧前先冻结入参；若入参包含未隔离可变对象或编码异常，立即投毒会话。
        object? frozenArgs;
        try
        {
            frozenArgs = _argsIsolation.Freeze(args);
        }
        catch (Exception ex)
        {
            session.Poison(ex);
            throw;
        }

        // 2. 切换至被调用所有者执行帧：在帧内物化独立入参副本、执行处理者并冻结返回值。
        var frozenResult = session.ExecuteInFrame(
            Token.Owner,
            ctx =>
            {
                var isolatedArgs = _argsIsolation.Materialize(frozenArgs);
                var rawResult = _handler(ctx, isolatedArgs);
                return _resultIsolation.Freeze(rawResult);
            });

        // 3. 退出被调用帧返回调用方之前，重新物化返回值副本；若解码失败或返回非法空值，
        //    立即投毒顶层会话，确保即使调用方 catch 也绝不提交部分修改。
        try
        {
            return _resultIsolation.Materialize(frozenResult);
        }
        catch (Exception ex)
        {
            session.Poison(ex);
            throw;
        }
    }

    internal override object? ExecuteFrozenInSession(TransactionSession session, object? frozenArgs)
    {
        ArgumentNullException.ThrowIfNull(session);

        // 1. 在目标所有者执行帧内物化已冻结入参，执行同步回调，并立即冻结返回值。
        var frozenResult = session.ExecuteInFrame(
            Token.Owner,
            ctx =>
            {
                var isolatedArgs = _argsIsolation.Materialize(frozenArgs);
                var rawResult = _handler(ctx, isolatedArgs);
                return _resultIsolation.Freeze(rawResult);
            });

        // 2. 在返回回执之前物化全新返回值副本，切断事务内部与外部调用方之间的任何可变引用共享。
        try
        {
            return _resultIsolation.Materialize(frozenResult);
        }
        catch (Exception ex)
        {
            session.Poison(ex);
            throw;
        }
    }
}
