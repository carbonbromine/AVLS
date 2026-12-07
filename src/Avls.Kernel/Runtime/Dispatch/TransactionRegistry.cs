// ============================================================================
// 模块分层：K1 - Runtime.Dispatch（Avls.Kernel.Runtime.Dispatch）
// 文件职责：实现事务与查询统一注册表 TransactionRegistry，协作 CapabilityCatalog 完成
//           装配期防重、导出与授权校验、运行前冻结及全入口一致分派与隔离执行。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;

namespace Avls.Kernel.Runtime.Dispatch;

/// <summary>
/// 装配期事务/查询回调注册表与运行期只读统一分派器。
/// </summary>
internal sealed class TransactionRegistry : ITransactionDispatcher
{
    private readonly RuntimeScopeToken _scope;
    private readonly List<TransactionDefinition> _definitions = [];
    private readonly Dictionary<(OwnerId Owner, NamespaceId Namespace, SymbolName Name), int> _indexByKey = [];
    private readonly CapabilityCatalog _catalog;
    private bool _frozen;

    internal TransactionRegistry(RuntimeScopeToken scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        _scope = scope;
        _catalog = new CapabilityCatalog(scope);
    }

    internal RuntimeScopeToken Scope => _scope;

    internal int Count => _definitions.Count;

    internal CapabilityCatalog Catalog => _catalog;

    /// <summary>
    /// 注册强类型同步事务处理函数，校验入参/返回值隔离性并签发绑定句柄（默认私有不导出）。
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
        var definition = CreateAndStoreDefinition(
            owner,
            @namespace,
            name,
            handler,
            permissions,
            defaultRejectionPolicy,
            argsCodec,
            resultCodec);

        return new TransactionHandle<TArgs, TResult>(definition.Token);
    }

    /// <summary>
    /// 原子完成事务注册与公共导出（便捷工具注册包装）；若导出校验失败则不留下半注册定义。
    /// </summary>
    internal (TransactionHandle<TArgs, TResult> Handle, ExportId ExportId) RegisterAndExport<TArgs, TResult>(
        OwnerId owner,
        NamespaceId @namespace,
        SymbolName name,
        Func<TransactionContext, TArgs, TResult> handler,
        TransactionPermissions permissions,
        RejectionPolicy defaultRejectionPolicy,
        ExportRegistrationOptions exportOptions,
        IStructuredCodec<TArgs>? structuredArgsCodec,
        IStructuredCodec<TResult>? structuredResultCodec,
        IValueCodec<TArgs>? argsCodec,
        IValueCodec<TResult>? resultCodec)
    {
        if (_frozen)
        {
            throw new InvalidOperationException("Cannot register transactions after the runtime registry has been frozen.");
        }

        // 1. 先完整预检事务与导出配置及结构化编解码器，避免导出失败留下半注册事务定义。
        ValidateCommandRegistrationInputs(owner, @namespace, name, handler);
        if (structuredArgsCodec is null && typeof(TArgs) != typeof(Unit))
        {
            throw new ArgumentException($"Non-Unit args type '{typeof(TArgs).Name}' requires an explicit IStructuredCodec.", nameof(structuredArgsCodec));
        }

        if (structuredResultCodec is null && typeof(TResult) != typeof(Unit))
        {
            throw new ArgumentException($"Non-Unit result type '{typeof(TResult).Name}' requires an explicit IStructuredCodec.", nameof(structuredResultCodec));
        }

        _ = _catalog.ValidateExportOptions(exportOptions, CapabilityOperationKind.Command);

        var definition = CreateAndStoreDefinition(
            owner,
            @namespace,
            name,
            handler,
            permissions,
            defaultRejectionPolicy,
            argsCodec,
            resultCodec);

        var exportId = _catalog.ExportCommand(definition, exportOptions, structuredArgsCodec, structuredResultCodec);
        return (new TransactionHandle<TArgs, TResult>(definition.Token), exportId);
    }

    /// <summary>
    /// 为已注册的强类型事务定义创建唯一公共导出。
    /// </summary>
    internal ExportId ExportTransaction<TArgs, TResult>(
        TransactionHandle<TArgs, TResult> handle,
        ExportRegistrationOptions exportOptions,
        IStructuredCodec<TArgs>? structuredArgsCodec,
        IStructuredCodec<TResult>? structuredResultCodec)
    {
        if (_frozen)
        {
            throw new InvalidOperationException("Cannot export transactions after the runtime registry has been frozen.");
        }

        string error = "TransactionHandle is invalid.";
        if (!handle.IsValid ||
            !TryResolve(handle.Token, TransactionPermissions.None, typeof(TArgs), typeof(TResult), out var rawDef, out error, out _))
        {
            throw new ArgumentException(
                string.IsNullOrEmpty(error) ? "TransactionHandle is invalid." : error,
                nameof(handle));
        }

        return _catalog.ExportCommand(
            (TransactionDefinition<TArgs, TResult>)rawDef!,
            exportOptions,
            structuredArgsCodec,
            structuredResultCodec);
    }

    /// <summary>
    /// 注册强类型同步只读查询（默认私有不导出）。
    /// </summary>
    internal QueryHandle<TArgs, TResult> RegisterQuery<TArgs, TResult>(
        OwnerId owner,
        NamespaceId @namespace,
        SymbolName name,
        Func<QueryContext, TArgs, TResult> handler,
        IValueCodec<TArgs>? argsCodec,
        IValueCodec<TResult>? resultCodec) =>
        _catalog.RegisterQuery(owner, @namespace, name, handler, argsCodec, resultCodec);

    /// <summary>
    /// 原子完成只读查询注册与公共导出；导出配置不合法时不留下半注册查询。
    /// </summary>
    internal (QueryHandle<TArgs, TResult> Handle, ExportId ExportId) RegisterAndExportQuery<TArgs, TResult>(
        OwnerId owner,
        NamespaceId @namespace,
        SymbolName name,
        Func<QueryContext, TArgs, TResult> handler,
        ExportRegistrationOptions exportOptions,
        IStructuredCodec<TArgs>? structuredArgsCodec,
        IStructuredCodec<TResult>? structuredResultCodec,
        IValueCodec<TArgs>? argsCodec,
        IValueCodec<TResult>? resultCodec)
    {
        if (_frozen)
        {
            throw new InvalidOperationException("Cannot register queries after the runtime registry has been frozen.");
        }

        if (structuredArgsCodec is null && typeof(TArgs) != typeof(Unit))
        {
            throw new ArgumentException($"Non-Unit args type '{typeof(TArgs).Name}' requires an explicit IStructuredCodec.", nameof(structuredArgsCodec));
        }

        if (structuredResultCodec is null && typeof(TResult) != typeof(Unit))
        {
            throw new ArgumentException($"Non-Unit result type '{typeof(TResult).Name}' requires an explicit IStructuredCodec.", nameof(structuredResultCodec));
        }

        _ = _catalog.ValidateExportOptions(exportOptions, CapabilityOperationKind.Query);

        var handle = _catalog.RegisterQuery(owner, @namespace, name, handler, argsCodec, resultCodec);
        var exportId = _catalog.ExportQuery(handle, exportOptions, structuredArgsCodec, structuredResultCodec);
        return (handle, exportId);
    }

    internal ExportId ExportQuery<TArgs, TResult>(
        QueryHandle<TArgs, TResult> handle,
        ExportRegistrationOptions exportOptions,
        IStructuredCodec<TArgs>? structuredArgsCodec,
        IStructuredCodec<TResult>? structuredResultCodec) =>
        _catalog.ExportQuery(handle, exportOptions, structuredArgsCodec, structuredResultCodec);

    internal void GrantAccess(ExportId exportId, CallerPrincipal grantee, CapabilityAccessModes modes) =>
        _catalog.GrantAccess(exportId, grantee, modes);

    internal void GrantAccess(TransactionToken token, CallerPrincipal grantee, CapabilityAccessModes modes)
    {
        if (!_catalog.TryGetExportForCommand(token, out var exportEntry) || exportEntry is null)
        {
            throw new InvalidOperationException(
                $"Cannot grant access to private non-exported transaction '{token}'. Export it explicitly first.");
        }

        _catalog.GrantAccess(exportEntry.Id, grantee, modes);
    }

    internal void GrantAccess(QueryToken token, CallerPrincipal grantee, CapabilityAccessModes modes)
    {
        if (!_catalog.TryGetExportForQuery(token, out var exportEntry) || exportEntry is null)
        {
            throw new InvalidOperationException(
                $"Cannot grant access to private non-exported query '{token}'. Export it explicitly first.");
        }

        _catalog.GrantAccess(exportEntry.Id, grantee, modes);
    }

    internal void Freeze()
    {
        _frozen = true;
        _catalog.Freeze();
    }

    /// <summary>
    /// 校验句柄作用域、注册索引、类型签名与入口触发位并解析底层事务定义。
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
    /// 针对真实调用主体校验强类型句柄、入口位、静态授权并冻结入参快照（用于外部 Execute / Schedule）。
    /// </summary>
    internal bool TryValidateAndFreezeArgsForCaller<TArgs, TResult>(
        CallerPrincipal caller,
        TransactionHandle<TArgs, TResult> handle,
        TArgs args,
        CapabilityAccessModes requestedMode,
        out TransactionToken token,
        out object? frozenArgs,
        out bool isPublicPath,
        out ExportEntry? exportEntry,
        out string error,
        out bool isPermissionError)
    {
        isPublicPath = false;
        exportEntry = null;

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
                TransactionPermissions.None,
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

        var auth = _catalog.AuthorizeCommandStatic(
            caller,
            definition!,
            requestedMode,
            explicitPublicPath: false,
            out isPublicPath,
            out exportEntry,
            out error);

        if (auth != AuthorizationStatus.Allowed)
        {
            token = default;
            frozenArgs = null;
            isPermissionError = auth == AuthorizationStatus.Unauthorized;
            return false;
        }

        try
        {
            frozenArgs = ((TransactionDefinition<TArgs, TResult>)definition!).FreezeArgs(args);
            token = definition.Token;
            error = string.Empty;
            isPermissionError = false;
            return true;
        }
        catch (Exception ex)
        {
            token = default;
            frozenArgs = null;
            error = ex.Message;
            isPermissionError = false;
            return false;
        }
    }

    /// <summary>
    /// 针对真实调用主体解析公共命令导出、校验静态授权、执行严格 Schema 与编解码验证并冻结入参。
    /// </summary>
    internal bool TryValidateAndFreezeExportCommandArgs(
        CallerPrincipal caller,
        ExportId? exportId,
        string? publicName,
        StructuredPayload? input,
        CapabilityAccessModes requestedMode,
        out ExportEntry? exportEntry,
        out TransactionDefinition? definition,
        out object? frozenArgs,
        out ExportInvokeStatus failureStatus,
        out string error)
    {
        exportEntry = null;
        definition = null;
        frozenArgs = null;
        failureStatus = ExportInvokeStatus.Succeeded;

        if (!caller.IsValid || !ReferenceEquals(caller.Scope, _scope))
        {
            failureStatus = ExportInvokeStatus.Unauthorized;
            error = "CallerPrincipal is uninitialized or belongs to another runtime.";
            return false;
        }

        // 1. 解析公共导出（按 ExportId 或唯一名称）；私有定义不存在于目录，一律返回 NotFound 避免信息泄漏。
        var found = exportId.HasValue
            ? _catalog.TryGetExportById(exportId.Value, out exportEntry)
            : _catalog.TryGetExportByName(publicName, out exportEntry);

        if (!found || exportEntry is null || exportEntry.Kind != CapabilityOperationKind.Command || exportEntry.CommandDefinition is null)
        {
            failureStatus = ExportInvokeStatus.NotFound;
            error = "Requested public command export was not found.";
            return false;
        }

        // 2. 统一静态鉴权（触发位标志 + Grant/Owner 策略）。
        var auth = _catalog.AuthorizeCommandStatic(
            caller,
            exportEntry.CommandDefinition,
            requestedMode,
            explicitPublicPath: true,
            out _,
            out _,
            out error);

        if (auth != AuthorizationStatus.Allowed)
        {
            failureStatus = ExportInvokeStatus.Unauthorized;
            return false;
        }

        // 3. 严格验证结构化输入载荷与解码冻结；任何非法输入在目标 handler 运行前拒绝。
        if (input is null)
        {
            failureStatus = ExportInvokeStatus.InvalidInput;
            error = "Structured input payload must not be null.";
            return false;
        }

        if (!exportEntry.InputSchema.TryValidate(input, out error))
        {
            failureStatus = ExportInvokeStatus.InvalidInput;
            return false;
        }

        using var doc = input.ParseDocument();
        if (!exportEntry.CommandDefinition.TryDecodeAndFreezeStructuredArgs(doc.RootElement, out frozenArgs, out error))
        {
            failureStatus = ExportInvokeStatus.InvalidInput;
            return false;
        }

        definition = exportEntry.CommandDefinition;
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// 校验预测器所有者对候选事务的预测授权与参数隔离（依 R31-A05 与 R31-D08）。
    /// </summary>
    internal bool TryValidateAndFreezePredictionArgsForOwner(
        OwnerId predictorOwner,
        TransactionToken token,
        object? rawArgs,
        Type? expectedArgsType,
        out object? frozenArgs,
        out bool isPublicCrossOwner,
        out ExportEntry? exportEntry,
        out string error)
    {
        isPublicCrossOwner = false;
        exportEntry = null;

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

        var caller = CallerPrincipal.FromOwner(predictorOwner);
        var auth = _catalog.AuthorizeCommandStatic(
            caller,
            definition!,
            CapabilityAccessModes.Predict,
            explicitPublicPath: false,
            out var requiresAvailability,
            out exportEntry,
            out error);

        if (auth != AuthorizationStatus.Allowed)
        {
            frozenArgs = null;
            return false;
        }

        isPublicCrossOwner = !predictorOwner.Equals(definition!.Token.Owner);
        if (isPublicCrossOwner)
        {
            // 跨所有者公开预测不得绑定 MustSucceed 必要生命周期定义（防不可用时污染时间边界）。
            if (definition.Token.DefaultRejectionPolicy != RejectionPolicy.Consumable)
            {
                frozenArgs = null;
                error = $"Cross-owner public prediction target '{definition.Token}' must use RejectionPolicy.Consumable.";
                return false;
            }

            _ = requiresAvailability;
        }

        try
        {
            frozenArgs = definition.FreezeArgsUntyped(rawArgs);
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

    /// <summary>
    /// 在事务内部通过公共导出动态调用命令，返回受控结构化回执或按协议规则投毒会话。
    /// </summary>
    internal StructuredInvokeReceipt InvokeExportInSession(
        TransactionSession session,
        CallerPrincipal caller,
        ExportId? exportId,
        string? publicName,
        StructuredPayload? input)
    {
        ArgumentNullException.ThrowIfNull(session);

        if (!TryValidateAndFreezeExportCommandArgs(
                caller,
                exportId,
                publicName,
                input,
                CapabilityAccessModes.Invoke,
                out var exportEntry,
                out var definition,
                out var frozenArgs,
                out var failureStatus,
                out var error))
        {
            return new StructuredInvokeReceipt(failureStatus, exportEntry?.Id, Result: null, error);
        }

        // 1. 基于当前草稿 CurrentState 在提供者所有者视图内复核动态可用性（消除 TOCTOU）。
        var availability = _catalog.EvaluateAvailability(
            exportEntry!,
            caller,
            CapabilityAccessModes.Invoke,
            session.Draft.CurrentState,
            session.Draft.Now,
            session.PendingRevision,
            session.CallbackScopeTracker);

        if (availability.IsProtocolViolation)
        {
            var ex = new InvalidOperationException(availability.Diagnostic ?? "Availability predicate protocol violation.");
            session.Poison(ex);
            throw ex;
        }

        if (!availability.IsAvailable)
        {
            return new StructuredInvokeReceipt(
                ExportInvokeStatus.NotAvailable,
                exportEntry!.Id,
                Result: null,
                $"Export '{exportEntry.Name}' is currently unavailable.");
        }

        // 2. 在目标所有者执行帧中运行统一事务定义；若结果编码失败（已写状态后），投毒整根回滚（R31-E02）。
        var isolatedResult = definition!.ExecuteFrozenInSession(session, caller, frozenArgs);
        try
        {
            var encoded = definition.EncodeStructuredResult(isolatedResult);
            return new StructuredInvokeReceipt(ExportInvokeStatus.Succeeded, exportEntry!.Id, encoded, Diagnostic: null);
        }
        catch (Exception ex)
        {
            session.Poison(ex);
            throw;
        }
    }

    /// <summary>
    /// 在给定状态视图上执行强类型同步只读查询，返回隔离结果（零提交、零时间推进）。
    /// </summary>
    internal QueryReceipt<TResult> ExecuteTypedQueryInView<TArgs, TResult>(
        CallerPrincipal caller,
        QueryHandle<TArgs, TResult> handle,
        TArgs args,
        StateStore stateStore,
        LogicalInstant now,
        Revision revision,
        ICallbackScopeTracker? callbackScopeTracker,
        out bool isProtocolViolation)
    {
        isProtocolViolation = false;

        string resolveError = "QueryHandle is uninitialized or mismatched.";
        if (!handle.IsValid ||
            !_catalog.TryResolveQueryDefinition(handle.Token, typeof(TArgs), typeof(TResult), out var rawDef, out resolveError))
        {
            return new QueryReceipt<TResult>(
                QueryStatus.NotFound,
                now,
                revision,
                HasResult: false,
                Result: default,
                string.IsNullOrEmpty(resolveError) ? "QueryHandle is uninitialized or mismatched." : resolveError);
        }

        var definition = (QueryDefinition<TArgs, TResult>)rawDef!;
        var auth = _catalog.AuthorizeQueryStatic(
            caller,
            definition,
            explicitPublicPath: false,
            out var shouldEvaluateAvailability,
            out var exportEntry,
            out var authError);

        if (auth != AuthorizationStatus.Allowed)
        {
            return new QueryReceipt<TResult>(
                auth == AuthorizationStatus.Unauthorized ? QueryStatus.Unauthorized : QueryStatus.NotFound,
                now,
                revision,
                HasResult: false,
                Result: default,
                authError);
        }

        object? frozenArgs;
        try
        {
            frozenArgs = definition.FreezeArgs(args);
        }
        catch (Exception ex)
        {
            return new QueryReceipt<TResult>(QueryStatus.InvalidInput, now, revision, HasResult: false, Result: default, ex.Message);
        }

        if (shouldEvaluateAvailability && exportEntry is not null)
        {
            var availability = _catalog.EvaluateAvailability(
                exportEntry,
                caller,
                CapabilityAccessModes.Query,
                stateStore,
                now,
                revision,
                callbackScopeTracker);

            if (availability.IsProtocolViolation)
            {
                isProtocolViolation = true;
                return new QueryReceipt<TResult>(QueryStatus.Faulted, now, revision, HasResult: false, Result: default, availability.Diagnostic);
            }

            if (!availability.IsAvailable)
            {
                return new QueryReceipt<TResult>(
                    QueryStatus.NotAvailable,
                    now,
                    revision,
                    HasResult: false,
                    Result: default,
                    $"Query export '{exportEntry.Name}' is currently unavailable.");
            }
        }

        string? violation = null;
        var scopedView = new ScopedReadOnlyStateView(
            _scope,
            now,
            revision,
            stateStore,
            definition.Token.Owner,
            Environment.CurrentManagedThreadId,
            msg => violation ??= msg);
        var queryContext = new QueryContext(definition.Token.Owner, caller, scopedView);

        callbackScopeTracker?.PushScope(ex => violation ??= ex.Message);
        try
        {
            var result = definition.ExecuteTyped(queryContext, frozenArgs);
            if (violation is not null)
            {
                isProtocolViolation = true;
                return new QueryReceipt<TResult>(QueryStatus.Faulted, now, revision, HasResult: false, Result: default, violation);
            }

            return new QueryReceipt<TResult>(QueryStatus.Succeeded, now, revision, HasResult: true, result, Diagnostic: null);
        }
        catch (Exception ex)
        {
            isProtocolViolation = true;
            return new QueryReceipt<TResult>(
                QueryStatus.Faulted,
                now,
                revision,
                HasResult: false,
                Result: default,
                violation ?? ex.Message);
        }
        finally
        {
            callbackScopeTracker?.PopScope();
            scopedView.Invalidate();
        }
    }

    /// <summary>
    /// 在给定状态视图上执行结构化公共导出只读查询（零提交、零时间推进）。
    /// </summary>
    internal StructuredQueryReceipt ExecuteExportQueryInView(
        CallerPrincipal caller,
        ExportId? exportId,
        string? publicName,
        StructuredPayload? input,
        StateStore stateStore,
        LogicalInstant now,
        Revision revision,
        ICallbackScopeTracker? callbackScopeTracker,
        out bool isProtocolViolation)
    {
        isProtocolViolation = false;

        if (!caller.IsValid || !ReferenceEquals(caller.Scope, _scope))
        {
            return new StructuredQueryReceipt(QueryStatus.Unauthorized, null, now, revision, null, "Invalid CallerPrincipal.");
        }

        var found = exportId.HasValue
            ? _catalog.TryGetExportById(exportId.Value, out var exportEntry)
            : _catalog.TryGetExportByName(publicName, out exportEntry);

        if (!found || exportEntry is null || exportEntry.Kind != CapabilityOperationKind.Query || exportEntry.QueryDefinition is null)
        {
            return new StructuredQueryReceipt(QueryStatus.NotFound, null, now, revision, null, "Requested public query export was not found.");
        }

        var auth = _catalog.AuthorizeQueryStatic(
            caller,
            exportEntry.QueryDefinition,
            explicitPublicPath: true,
            out _,
            out _,
            out var authError);

        if (auth != AuthorizationStatus.Allowed)
        {
            return new StructuredQueryReceipt(QueryStatus.Unauthorized, exportEntry.Id, now, revision, null, authError);
        }

        string schemaError = "Structured input payload must not be null.";
        if (input is null || !exportEntry.InputSchema.TryValidate(input, out schemaError))
        {
            return new StructuredQueryReceipt(
                QueryStatus.InvalidInput,
                exportEntry.Id,
                now,
                revision,
                null,
                input is null ? "Structured input payload must not be null." : schemaError);
        }

        object? frozenArgs;
        using (var doc = input.ParseDocument())
        {
            if (!exportEntry.QueryDefinition.TryDecodeAndFreezeStructuredArgs(doc.RootElement, out frozenArgs, out var decodeError))
            {
                return new StructuredQueryReceipt(QueryStatus.InvalidInput, exportEntry.Id, now, revision, null, decodeError);
            }
        }

        var availability = _catalog.EvaluateAvailability(
            exportEntry,
            caller,
            CapabilityAccessModes.Query,
            stateStore,
            now,
            revision,
            callbackScopeTracker);

        if (availability.IsProtocolViolation)
        {
            isProtocolViolation = true;
            return new StructuredQueryReceipt(QueryStatus.Faulted, exportEntry.Id, now, revision, null, availability.Diagnostic);
        }

        if (!availability.IsAvailable)
        {
            return new StructuredQueryReceipt(
                QueryStatus.NotAvailable,
                exportEntry.Id,
                now,
                revision,
                null,
                $"Query export '{exportEntry.Name}' is currently unavailable.");
        }

        string? violation = null;
        var scopedView = new ScopedReadOnlyStateView(
            _scope,
            now,
            revision,
            stateStore,
            exportEntry.Owner,
            Environment.CurrentManagedThreadId,
            msg => violation ??= msg);
        var queryContext = new QueryContext(exportEntry.Owner, caller, scopedView);

        callbackScopeTracker?.PushScope(ex => violation ??= ex.Message);
        try
        {
            var payload = exportEntry.QueryDefinition.ExecuteStructured(queryContext, frozenArgs);
            if (violation is not null)
            {
                isProtocolViolation = true;
                return new StructuredQueryReceipt(QueryStatus.Faulted, exportEntry.Id, now, revision, null, violation);
            }

            return new StructuredQueryReceipt(QueryStatus.Succeeded, exportEntry.Id, now, revision, payload, Diagnostic: null);
        }
        catch (Exception ex)
        {
            isProtocolViolation = true;
            return new StructuredQueryReceipt(QueryStatus.Faulted, exportEntry.Id, now, revision, null, violation ?? ex.Message);
        }
        finally
        {
            callbackScopeTracker?.PopScope();
            scopedView.Invalidate();
        }
    }

    /// <inheritdoc/>
    TResult ITransactionDispatcher.InvokeInSession<TArgs, TResult>(
        TransactionSession session,
        CallerPrincipal caller,
        TransactionToken token,
        TArgs args)
    {
        ArgumentNullException.ThrowIfNull(session);

        // 1. 先解析句柄与泛型签名；越权或非法句柄必须在抛出前投毒当前顶层会话。
        if (!TryResolve(
                token,
                TransactionPermissions.None,
                typeof(TArgs),
                typeof(TResult),
                out var definition,
                out var resolveError,
                out _))
        {
            var ex = new ArgumentException(resolveError, nameof(token));
            session.Poison(ex);
            throw ex;
        }

        // 2. 统一静态鉴权：检查真实 Caller、InternalInvokable 位与私有/Grant 规则（防泄露句柄越权 R31-A02）。
        var auth = _catalog.AuthorizeCommandStatic(
            caller,
            definition!,
            CapabilityAccessModes.Invoke,
            explicitPublicPath: false,
            out var shouldEvaluateAvailability,
            out var exportEntry,
            out var authError);

        if (auth != AuthorizationStatus.Allowed)
        {
            Exception ex = auth == AuthorizationStatus.Unauthorized
                ? new UnauthorizedAccessException(authError)
                : new ArgumentException(authError, nameof(token));
            session.Poison(ex);
            throw ex;
        }

        // 3. 跨所有者调用公共导出能力时，在当前草稿 Current 上复核动态可用性；不可用则普通业务拒绝并整根回滚。
        if (shouldEvaluateAvailability && exportEntry is not null)
        {
            var availability = _catalog.EvaluateAvailability(
                exportEntry,
                caller,
                CapabilityAccessModes.Invoke,
                session.Draft.CurrentState,
                session.Draft.Now,
                session.PendingRevision,
                session.CallbackScopeTracker);

            if (availability.IsProtocolViolation)
            {
                var ex = new InvalidOperationException(availability.Diagnostic ?? "Availability predicate protocol violation.");
                session.Poison(ex);
                throw ex;
            }

            if (!availability.IsAvailable)
            {
                var reason = new RejectionReason(
                    "CAPABILITY_UNAVAILABLE",
                    $"Export '{exportEntry.Name}' is currently unavailable under current authoritative state.",
                    exportEntry.Owner);
                session.MarkRejected(reason);
                throw new TransactionRejectedException(reason);
            }
        }

        return ((TransactionDefinition<TArgs, TResult>)definition!).InvokeInSession(session, caller, args);
    }

    /// <inheritdoc/>
    object? ITransactionDispatcher.ValidateAndFreezeArgsForSchedule(
        TransactionSession session,
        CallerPrincipal caller,
        TransactionToken token,
        object? args,
        bool isPublicPath,
        out bool effectiveIsPublicPath,
        out ExportId? resolvedExportId,
        out bool availabilityRejected,
        out string? availabilityDiagnostic)
    {
        effectiveIsPublicPath = false;
        resolvedExportId = null;
        availabilityRejected = false;
        availabilityDiagnostic = null;

        if (!TryResolve(
                token,
                TransactionPermissions.None,
                expectedArgsType: null,
                expectedResultType: null,
                out var definition,
                out var resolveError,
                out _))
        {
            throw new ArgumentException(resolveError, nameof(token));
        }

        var auth = _catalog.AuthorizeCommandStatic(
            caller,
            definition!,
            CapabilityAccessModes.Schedule,
            explicitPublicPath: isPublicPath,
            out effectiveIsPublicPath,
            out var exportEntry,
            out var authError);

        if (auth != AuthorizationStatus.Allowed)
        {
            throw auth == AuthorizationStatus.Unauthorized
                ? new UnauthorizedAccessException(authError)
                : new ArgumentException(authError, nameof(token));
        }

        resolvedExportId = effectiveIsPublicPath ? exportEntry?.Id : null;

        if (effectiveIsPublicPath && exportEntry is not null)
        {
            var availability = _catalog.EvaluateAvailability(
                exportEntry,
                caller,
                CapabilityAccessModes.Schedule,
                session.Draft.CurrentState,
                session.Draft.Now,
                session.PendingRevision,
                session.CallbackScopeTracker);

            if (availability.IsProtocolViolation)
            {
                throw new InvalidOperationException(availability.Diagnostic ?? "Availability predicate protocol violation.");
            }

            if (!availability.IsAvailable)
            {
                availabilityRejected = true;
                availabilityDiagnostic = $"Export '{exportEntry.Name}' is currently unavailable for Schedule.";
                return null;
            }
        }

        return definition!.FreezeArgsUntyped(args);
    }

    private void ValidateCommandRegistrationInputs<TArgs, TResult>(
        OwnerId owner,
        NamespaceId @namespace,
        SymbolName name,
        Func<TransactionContext, TArgs, TResult> handler)
    {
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
    }

    private TransactionDefinition<TArgs, TResult> CreateAndStoreDefinition<TArgs, TResult>(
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

        ValidateCommandRegistrationInputs(owner, @namespace, name, handler);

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
        _indexByKey.Add((owner, @namespace, name), registrationIndex);
        return definition;
    }
}
