// ============================================================================
// 模块分层：K1 - Avls.Kernel.Runtime.Dispatch
// 文件职责：按句柄注册与定位命令、查询，统一内容验证、授权复核和受控执行。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;

namespace Avls.Kernel.Runtime.Dispatch;

/// <summary>按运行实例保存唯一的事务和查询定义，冻结后所有读取共享同一策略对象。</summary>
internal sealed class TransactionRegistry : ITransactionDispatcher
{
    private readonly int _maxBytes;
    private readonly int _maxQueryDepth;
    private readonly List<TransactionDefinition> _transactions = [];
    private readonly List<QueryDefinition> _queries = [];
    private readonly HashSet<(OwnerId, NamespaceId, SymbolName, CapabilityOperationKind)> _keys = [];
    private bool _frozen;

    internal TransactionRegistry(RuntimeScopeToken scope, int maxBytes = 65_536, int maxQueryDepth = 16)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxQueryDepth);
        Scope = scope;
        _maxBytes = maxBytes;
        _maxQueryDepth = maxQueryDepth;
        Catalog = new CapabilityCatalog(scope);
    }

    internal RuntimeScopeToken Scope { get; }
    internal int Count => _transactions.Count;
    internal int QueryCount => _queries.Count;
    internal CapabilityCatalog Catalog { get; }

    internal TransactionHandle Register(OwnerId owner, NamespaceId ns, SymbolName name,
        TransactionHandler handler, TransactionPermissions permissions, TransactionRegistrationOptions options)
    {
        EnsureMutable();
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.InputValidator);
        ArgumentNullException.ThrowIfNull(options.OutputValidator);
        if ((permissions & ~TransactionPermissions.All) != 0 || !Enum.IsDefined(options.DefaultRejectionPolicy))
        {
            throw new ArgumentException("Invalid trigger permission or rejection policy.");
        }

        // 在消耗名称和槽号前校验全部参数，失败重试不会留下半个定义。
        var handle = new TransactionHandle(Scope, Count, owner, ns, name, permissions, options.DefaultRejectionPolicy);
        AddKey(owner, ns, name, CapabilityOperationKind.Command);
        _transactions.Add(new TransactionDefinition(handle, handler, options, new CapabilityPolicy(handle)));
        return handle;
    }

    internal QueryHandle RegisterQuery(OwnerId owner, NamespaceId ns, SymbolName name,
        QueryHandler handler, QueryRegistrationOptions options)
    {
        EnsureMutable();
        ArgumentNullException.ThrowIfNull(handler);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.InputValidator);
        ArgumentNullException.ThrowIfNull(options.OutputValidator);
        var handle = new QueryHandle(Scope, QueryCount, owner, ns, name);
        AddKey(owner, ns, name, CapabilityOperationKind.Query);
        _queries.Add(new QueryDefinition(handle, handler, options, new CapabilityPolicy(handle)));
        return handle;
    }

    internal void Export(TransactionHandle handle, CapabilityExposure exposure)
    {
        EnsureMutable();
        Catalog.Export(Resolve(handle).Policy, exposure);
    }

    internal void Export(QueryHandle handle, CapabilityExposure exposure)
    {
        EnsureMutable();
        Catalog.Export(Resolve(handle).Policy, exposure);
    }

    internal void GrantAccess(TransactionHandle handle, CallerPrincipal grantee, CapabilityAccessModes modes)
    {
        EnsureMutable();
        Resolve(handle).Policy.Grant(grantee, modes);
    }

    internal void GrantAccess(QueryHandle handle, CallerPrincipal grantee, CapabilityAccessModes modes)
    {
        EnsureMutable();
        Resolve(handle).Policy.Grant(grantee, modes);
    }

    internal void Freeze()
    {
        EnsureMutable();
        _keys.Clear();
        _frozen = true;
    }

    // 只读静态信息可在宿主准备时检查，绝不在队列锁下执行验证器或可用性回调。
    internal bool TryAuthorize(CallerPrincipal caller, TransactionHandle handle, CapabilityAccessModes mode, out string error)
    {
        Scope.EnsureOutsideValidation();
        if (!Registered(handle) || mode is not (CapabilityAccessModes.Execute or CapabilityAccessModes.Invoke or
                CapabilityAccessModes.Schedule or CapabilityAccessModes.Predict) ||
            (_transactions[handle.RegistrationIndex].Policy.AuthorizedModes(caller) & mode) == 0)
        {
            error = "Invalid or unauthorized capability.";
            return false;
        }

        error = string.Empty;
        return true;
    }

    internal bool ValidateInput(TransactionHandle handle, EncodedValue args, ICallbackScopeTracker? tracker) =>
        Validate(args, Resolve(handle).Options.InputValidator, tracker);

    internal bool IsAvailable(CallerPrincipal caller, TransactionHandle handle, CapabilityAccessModes mode,
        StateStore state, LogicalInstant now, Revision revision, ICallbackScopeTracker? tracker) =>
        Resolve(handle).Policy.Available(caller, mode, state, now, revision, tracker);

    // 1. 调用方先完成真实入口的静态鉴权、输入验证与动态复核。这里唯一负责入帧和输出验证。
    // 2. 在被调帧退出之前验证返回值，任何失败由 ExecuteInFrame 投毒，父层捕获也不能提交。
    internal EncodedValue ExecuteInSession(TransactionSession session, CallerPrincipal caller,
        TransactionHandle handle, EncodedValue args)
    {
        var definition = Resolve(handle);
        return session.ExecuteInFrame(handle.Owner, context =>
        {
            var result = definition.Handler(context, args);
            if (!Validate(result, definition.Options.OutputValidator, session.CallbackScopeTracker))
            {
                throw new InvalidOperationException("Transaction output violates its contract.");
            }

            return result;
        }, caller);
    }

    internal InvokeReceipt Invoke(TransactionSession session, CallerPrincipal caller,
        TransactionHandle handle, EncodedValue args)
    {
        // 1. 跨实例和越权访问私有句柄属于协议违规。公开能力允许探测前置条件而不执行目标。
        var failure = session.RunReadOnly<InvokeReceipt?>(() =>
        {
            var definition = Resolve(handle);
            if (!TryAuthorize(caller, handle, CapabilityAccessModes.Invoke, out var error))
            {
                if (definition.Policy.Exposure is null)
                {
                    throw new UnauthorizedAccessException(error);
                }

                return new InvokeReceipt(InvokeStatus.Unauthorized, false, null, error);
            }

            if (!ValidateInput(handle, args, session.CallbackScopeTracker))
            {
                if (definition.Policy.Exposure is null)
                {
                    throw new ArgumentException("Invalid private invocation input.", nameof(args));
                }

                return new InvokeReceipt(InvokeStatus.InvalidInput, false, null, "Invalid input.");
            }

            return IsAvailable(caller, handle, CapabilityAccessModes.Invoke, session.Draft.CurrentState,
                session.Draft.Now, session.PendingRevision, session.CallbackScopeTracker)
                ? null
                : new InvokeReceipt(InvokeStatus.NotAvailable, false, null, "Capability unavailable.");
        });

        // 2. 成功仅表明嵌套帧返回有效结果，草稿仍由外层最终裁决。
        return failure ?? new InvokeReceipt(InvokeStatus.Succeeded, true, ExecuteInSession(session, caller, handle, args), null);
    }

    bool ITransactionDispatcher.ValidateSchedule(TransactionSession session, CallerPrincipal caller,
        TransactionHandle handle, EncodedValue args)
    {
        _ = Resolve(handle);
        if (!TryAuthorize(caller, handle, CapabilityAccessModes.Schedule, out var error))
        {
            throw new UnauthorizedAccessException(error);
        }

        if (!ValidateInput(handle, args, session.CallbackScopeTracker))
        {
            throw new ArgumentException("Invalid schedule input.", nameof(args));
        }

        return IsAvailable(caller, handle, CapabilityAccessModes.Schedule, session.Draft.CurrentState,
            session.Draft.Now, session.PendingRevision, session.CallbackScopeTracker);
    }

    internal QueryReceipt ExecuteQueryInView(CallerPrincipal caller, QueryHandle handle, EncodedValue args,
        StateStore stateStore, LogicalInstant now, Revision revision, ICallbackScopeTracker? callbackScopeTracker,
        out bool isProtocolViolation, int depth = 1)
    {
        QueryReceipt Failure(QueryStatus status) => new(status, now, revision, false, null, status.ToString());
        isProtocolViolation = false;
        if (!Registered(handle))
        {
            return Failure(QueryStatus.NotFound);
        }

        var definition = _queries[handle.RegistrationIndex];
        if ((definition.Policy.AuthorizedModes(caller) & CapabilityAccessModes.Query) == 0)
        {
            return Failure(QueryStatus.Unauthorized);
        }

        try
        {
            // 1. 先验证静态权限，再验证载荷和可用性，越权调用不触及任何提供方回调。
            if (depth > _maxQueryDepth)
            {
                throw new InvalidOperationException("Maximum query depth exceeded.");
            }

            if (!Validate(args, definition.Options.InputValidator, callbackScopeTracker))
            {
                return Failure(QueryStatus.InvalidInput);
            }

            if (!definition.Policy.Available(caller, CapabilityAccessModes.Query, stateStore, now, revision, callbackScopeTracker))
            {
                return Failure(QueryStatus.NotAvailable);
            }

            // 2. 只读嵌套复用同一版本，切换直接调用者及读取权限，子查询违规不可由外层吞掉。
            bool violation = false;
            QueryReceipt Nested(QueryHandle target, EncodedValue input)
            {
                var nested = ExecuteQueryInView(CallerPrincipal.FromOwner(handle.Owner), target, input, stateStore,
                    now, revision, callbackScopeTracker, out var fault, depth + 1);
                violation |= fault;
                return nested;
            }

            var view = new ScopedReadOnlyStateView(Scope, now, revision, stateStore, handle.Owner,
                Environment.CurrentManagedThreadId, _ => violation = true, callbackScopeTracker);
            callbackScopeTracker?.PushScope(_ => violation = true);
            try
            {
                var result = definition.Handler(new QueryContext(handle.Owner, caller, view, Nested), args);
                if (violation || !Validate(result, definition.Options.OutputValidator, callbackScopeTracker))
                {
                    throw new InvalidOperationException("Query protocol violation.");
                }

                return new QueryReceipt(QueryStatus.Succeeded, now, revision, true, result, null);
            }
            finally
            {
                callbackScopeTracker?.PopScope();
                view.Invalidate();
            }
        }
        catch (Exception)
        {
            // 3. 外部查询只返回受控故障；事务中的查询还必须通过调用方投毒，禁止部分提交。
            isProtocolViolation = true;
            return Failure(QueryStatus.Faulted);
        }
    }

    private bool Validate(EncodedValue value, PayloadValidator validator, ICallbackScopeTracker? tracker)
    {
        // 同线程驱动重入和捕获上下文访问均不可被验证器吞掉，其他线程的并发争用不会触发此帧。
        bool violation = false;
        tracker?.PushScope(_ => violation = true);
        try
        {
            var valid = Scope.Validate(value, _maxBytes, validator);
            return violation ? throw new InvalidOperationException("Validator reentrancy.") : valid;
        }
        finally
        {
            tracker?.PopScope();
        }
    }

    private bool Registered(TransactionHandle handle) =>
        handle.IsValid && handle.Scope == Scope && (uint)handle.RegistrationIndex < (uint)Count &&
        _transactions[handle.RegistrationIndex].Handle == handle;

    private bool Registered(QueryHandle handle) =>
        handle.IsValid && handle.Scope == Scope && (uint)handle.RegistrationIndex < (uint)QueryCount &&
        _queries[handle.RegistrationIndex].Handle == handle;

    private TransactionDefinition Resolve(TransactionHandle handle) =>
        Registered(handle) ? _transactions[handle.RegistrationIndex] : throw new ArgumentException("Invalid transaction handle.", nameof(handle));

    private QueryDefinition Resolve(QueryHandle handle) =>
        Registered(handle) ? _queries[handle.RegistrationIndex] : throw new ArgumentException("Invalid query handle.", nameof(handle));

    private void AddKey(OwnerId owner, NamespaceId ns, SymbolName name, CapabilityOperationKind kind)
    {
        if (!_keys.Add((owner, ns, name, kind)))
        {
            throw new InvalidOperationException("Duplicate capability registration.");
        }
    }

    private void EnsureMutable()
    {
        Scope.EnsureOutsideValidation();
        if (_frozen)
        {
            throw new InvalidOperationException("Transaction registry is frozen.");
        }
    }
}
