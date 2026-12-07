// ============================================================================
// 模块分层：K1 - Runtime.Dispatch（Avls.Kernel.Runtime.Dispatch）
// 文件职责：实现事务注册表 TransactionRegistry，负责装配期唯一键防重、入参/返回值
//           安全性检查、运行前冻结及实现 ITransactionDispatcher 同步分派契约。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;

namespace Avls.Kernel.Runtime.Dispatch;

/// <summary>
/// 装配期事务回调注册表与运行期只读分派定位器。
/// </summary>
internal sealed class TransactionRegistry : ITransactionDispatcher
{
    private readonly RuntimeScopeToken _scope;
    private readonly List<TransactionDefinition> _definitions = [];
    private readonly Dictionary<(OwnerId Owner, NamespaceId Namespace, SymbolName Name), int> _indexByKey = [];
    private bool _frozen;

    internal TransactionRegistry(RuntimeScopeToken scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        _scope = scope;
    }

    internal RuntimeScopeToken Scope => _scope;

    internal int Count => _definitions.Count;

    /// <summary>
    /// 注册强类型同步事务处理函数，校验入参/返回值隔离性并签发绑定句柄。
    /// </summary>
    internal TransactionHandle<TArgs, TResult> Register<TArgs, TResult>(
        OwnerId owner,
        NamespaceId @namespace,
        SymbolName name,
        Func<TransactionContext, TArgs, TResult> handler,
        TransactionPermissions permissions,
        RejectionPolicy defaultRejectionPolicy,
        IValueCodec<TArgs>? argsCodec,
        IValueCodec<TResult>? resultCodec)
    {
        if (_frozen)
        {
            throw new InvalidOperationException("Cannot register transactions after the runtime registry has been frozen.");
        }

        // 1. 校验所有者属于当前作用域、符号合法且回调委托非空。
        if (!owner.IsValid || !ReferenceEquals(owner.Scope, _scope))
        {
            throw new ArgumentException("Transaction owner must be valid and issued by the same runtime builder.", nameof(owner));
        }

        if (!@namespace.IsValid)
        {
            throw new ArgumentException("Transaction namespace must be valid.", nameof(@namespace));
        }

        if (!name.IsValid)
        {
            throw new ArgumentException("Transaction name must be valid.", nameof(name));
        }

        ArgumentNullException.ThrowIfNull(handler);

        var compositeKey = (owner, @namespace, name);
        if (_indexByKey.ContainsKey(compositeKey))
        {
            throw new InvalidOperationException($"Transaction '{owner}/{@namespace}.{name}' is already registered.");
        }

        // 2. 在装配期即构造并验证入参及返回值隔离器，禁止未受保护的可变类型进入运行期。
        var argsIsolation = new ValueSlotIsolation<TArgs>(argsCodec, allowNull: false);
        var resultIsolation = new ValueSlotIsolation<TResult>(resultCodec, allowNull: false);

        var registrationIndex = _definitions.Count;
        var token = new TransactionToken(
            _scope,
            registrationIndex,
            owner,
            @namespace,
            name,
            permissions,
            defaultRejectionPolicy,
            typeof(TArgs),
            typeof(TResult));

        var definition = new TransactionDefinition<TArgs, TResult>(
            token,
            handler,
            argsIsolation,
            resultIsolation);

        _definitions.Add(definition);
        _indexByKey.Add(compositeKey, registrationIndex);

        return new TransactionHandle<TArgs, TResult>(token);
    }

    internal void Freeze()
    {
        _frozen = true;
    }

    /// <summary>
    /// 校验句柄作用域、注册索引、类型签名与调用权限并解析底层事务定义。
    /// </summary>
    internal bool TryResolve(
        TransactionToken token,
        TransactionPermissions requiredPermission,
        Type? expectedArgsType,
        Type? expectedResultType,
        out TransactionDefinition? definition,
        out string error,
        out bool isPermissionError)
    {
        isPermissionError = false;

        if (!token.IsValid)
        {
            definition = null;
            error = "Transaction handle/token is uninitialized (default).";
            return false;
        }

        if (!ReferenceEquals(token.Scope, _scope))
        {
            definition = null;
            error = $"Transaction '{token}' belongs to a different runtime instance.";
            return false;
        }

        if ((uint)token.RegistrationIndex >= (uint)_definitions.Count)
        {
            definition = null;
            error = $"Transaction '{token}' has an out-of-range registration index {token.RegistrationIndex}.";
            return false;
        }

        var candidate = _definitions[token.RegistrationIndex];
        if (!candidate.Token.Equals(token))
        {
            definition = null;
            error = $"Transaction '{token}' does not match the registered definition.";
            return false;
        }

        if (expectedArgsType is not null && candidate.Token.ArgsType != expectedArgsType)
        {
            definition = null;
            error = $"Transaction '{token}' args type mismatch: expected '{candidate.Token.ArgsType}', got '{expectedArgsType}'.";
            return false;
        }

        if (expectedResultType is not null && candidate.Token.ResultType != expectedResultType)
        {
            definition = null;
            error = $"Transaction '{token}' result type mismatch: expected '{candidate.Token.ResultType}', got '{expectedResultType}'.";
            return false;
        }

        if (requiredPermission != TransactionPermissions.None &&
            (candidate.Token.Permissions & requiredPermission) != requiredPermission)
        {
            definition = null;
            isPermissionError = true;
            error = $"Transaction '{token}' lacks required permission '{requiredPermission}' (actual '{candidate.Token.Permissions}').";
            return false;
        }

        definition = candidate;
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// 校验强类型句柄与入口权限，并在调度或接纳前立即冻结入参快照。
    /// </summary>
    internal bool TryValidateAndFreezeArgs<TArgs, TResult>(
        TransactionHandle<TArgs, TResult> handle,
        TArgs args,
        TransactionPermissions requiredPermission,
        out TransactionToken token,
        out object? frozenArgs,
        out string error,
        out bool isPermissionError)
    {
        if (!handle.IsValid)
        {
            token = default;
            frozenArgs = null;
            error = "TransactionHandle is uninitialized or has mismatched generic type arguments.";
            isPermissionError = false;
            return false;
        }

        if (!TryResolve(
                handle.Token,
                requiredPermission,
                typeof(TArgs),
                typeof(TResult),
                out var definition,
                out error,
                out isPermissionError))
        {
            token = default;
            frozenArgs = null;
            return false;
        }

        try
        {
            frozenArgs = ((TransactionDefinition<TArgs, TResult>)definition!).FreezeArgs(args);
            token = definition.Token;
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            token = default;
            frozenArgs = null;
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// 校验非泛型预测候选令牌与入参并冻结参数载荷。
    /// </summary>
    internal bool TryValidateAndFreezePredictionArgs(
        TransactionToken token,
        object? rawArgs,
        out object? frozenArgs,
        out string error) =>
        TryValidateAndFreezePredictionArgs(
            token,
            rawArgs,
            expectedArgsType: null,
            out frozenArgs,
            out error);

    /// <summary>
    /// 校验非泛型预测候选令牌、入参静态类型并冻结参数载荷。
    /// </summary>
    internal bool TryValidateAndFreezePredictionArgs(
        TransactionToken token,
        object? rawArgs,
        Type? expectedArgsType,
        out object? frozenArgs,
        out string error)
    {
        if (!TryResolve(
                token,
                TransactionPermissions.Predictable,
                expectedArgsType,
                expectedResultType: null,
                out var definition,
                out error,
                out _))
        {
            frozenArgs = null;
            return false;
        }

        try
        {
            frozenArgs = definition!.FreezeArgsUntyped(rawArgs);
            error = string.Empty;
            return true;
        }
        catch (Exception ex)
        {
            frozenArgs = null;
            error = ex.Message;
            return false;
        }
    }

    /// <inheritdoc/>
    TResult ITransactionDispatcher.InvokeInSession<TArgs, TResult>(
        TransactionSession session,
        TransactionToken token,
        TArgs args)
    {
        ArgumentNullException.ThrowIfNull(session);

        // 1. 在会话中先校验句柄与 InternalInvokable 权限；任何越权或非法句柄必须在抛出前投毒会话。
        if (!TryResolve(
                token,
                TransactionPermissions.InternalInvokable,
                typeof(TArgs),
                typeof(TResult),
                out var definition,
                out var error,
                out var isPermissionError))
        {
            Exception ex = isPermissionError
                ? new UnauthorizedAccessException(error)
                : new ArgumentException(error, nameof(token));
            session.Poison(ex);
            throw ex;
        }

        return ((TransactionDefinition<TArgs, TResult>)definition!).InvokeInSession(session, args);
    }

    /// <inheritdoc/>
    object? ITransactionDispatcher.FreezeArgsForSchedule(TransactionToken token, object? args)
    {
        if (!TryResolve(
                token,
                TransactionPermissions.Schedulable,
                expectedArgsType: null,
                expectedResultType: null,
                out var definition,
                out var error,
                out var isPermissionError))
        {
            throw isPermissionError
                ? new UnauthorizedAccessException(error)
                : new ArgumentException(error, nameof(token));
        }

        return definition!.FreezeArgsUntyped(args);
    }
}
