// ============================================================================
// 模块分层：K1 - Runtime.Dispatch（Avls.Kernel.Runtime.Dispatch）
// 文件职责：实现统一能力注册与鉴权目录 CapabilityCatalog，集中管理命令/查询显式导出、
//           静态 Grant 授权表、动态 Availability 评估、目录发现及全入口一致校验。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;

namespace Avls.Kernel.Runtime.Dispatch;

/// <summary>
/// 标识统一静态授权检查的结果类别。
/// </summary>
internal enum AuthorizationStatus
{
    /// <summary>静态授权通过，可进入后续参数检验与动态可用性评估。</summary>
    Allowed = 0,

    /// <summary>目标标识未初始化、跨运行实例或不存在。</summary>
    InvalidOrNotFound = 1,

    /// <summary>调用主体未被授权、目标为私有未导出定义或入口触发位标志不匹配。</summary>
    Unauthorized = 2
}

/// <summary>
/// 内部冻结存储的公共能力导出条目，关联唯一导出标识与底层命令或查询定义。
/// </summary>
internal sealed class ExportEntry
{
    internal ExportEntry(
        ExportId id,
        OwnerId owner,
        string description,
        StructuredSchema inputSchema,
        StructuredSchema? outputSchema,
        ExportVisibility visibility,
        AvailabilityPredicate? availability,
        string? contractVersion,
        ImmutableDictionary<string, string> metadata,
        TransactionDefinition? commandDefinition,
        QueryDefinition? queryDefinition)
    {
        Id = id;
        Owner = owner;
        Description = description;
        InputSchema = inputSchema;
        OutputSchema = outputSchema;
        Visibility = visibility;
        Availability = availability;
        ContractVersion = contractVersion;
        Metadata = metadata;
        CommandDefinition = commandDefinition;
        QueryDefinition = queryDefinition;
    }

    internal ExportId Id { get; }

    internal OwnerId Owner { get; }

    internal string Name => Id.PublicName!;

    internal CapabilityOperationKind Kind => Id.Kind;

    internal string Description { get; }

    internal StructuredSchema InputSchema { get; }

    internal StructuredSchema? OutputSchema { get; }

    internal ExportVisibility Visibility { get; }

    internal AvailabilityPredicate? Availability { get; }

    internal string? ContractVersion { get; }

    internal ImmutableDictionary<string, string> Metadata { get; }

    internal TransactionDefinition? CommandDefinition { get; }

    internal QueryDefinition? QueryDefinition { get; }

    internal ExportDescriptor ToDescriptor(CapabilityAccessModes allowedModes) =>
        new(
            Id,
            Name,
            Owner,
            Kind,
            Description,
            InputSchema,
            OutputSchema,
            allowedModes,
            ContractVersion,
            Metadata);
}

/// <summary>
/// 封装动态可用性评估结果，明确区分普通不可用（<c>false</c>）与插件协议违规。
/// </summary>
internal readonly record struct AvailabilityEvaluation(
    bool IsAvailable,
    bool IsProtocolViolation,
    string? Diagnostic);

/// <summary>
/// 统一管理命令导出、只读查询定义、静态授权（Grant）、动态可用性评估及目录发现的冻结目录。
/// </summary>
internal sealed class CapabilityCatalog
{
    private const int MaxPublicNameLength = 128;
    private const int MaxDescriptionLength = 512;
    private const int MaxContractVersionLength = 32;
    private const int MaxMetadataEntries = 32;
    private const int MaxMetadataKeyLength = 64;
    private const int MaxMetadataValueLength = 256;

    private readonly RuntimeScopeToken _scope;
    private readonly List<QueryDefinition> _queries = [];
    private readonly Dictionary<(OwnerId Owner, NamespaceId Namespace, SymbolName Name), int> _queryIndexByKey = [];
    private readonly List<ExportEntry> _exports = [];
    private readonly Dictionary<string, int> _exportIndexByNameIgnoreCase = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<int, int> _exportIndexByCommandRegIndex = [];
    private readonly Dictionary<int, int> _exportIndexByQueryRegIndex = [];
    private readonly Dictionary<(ExportId ExportId, CallerPrincipal Grantee), CapabilityAccessModes> _grants = [];
    private bool _frozen;

    internal CapabilityCatalog(RuntimeScopeToken scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        _scope = scope;
    }

    internal int QueryCount => _queries.Count;

    internal int ExportCount => _exports.Count;

    internal void Freeze()
    {
        _frozen = true;
    }

    /// <summary>
    /// 在装配期注册一个强类型同步只读查询定义，默认私有不公开。
    /// </summary>
    internal QueryHandle<TArgs, TResult> RegisterQuery<TArgs, TResult>(
        OwnerId owner,
        NamespaceId @namespace,
        SymbolName name,
        Func<QueryContext, TArgs, TResult> handler,
        IValueCodec<TArgs>? argsCodec,
        IValueCodec<TResult>? resultCodec)
    {
        ThrowIfFrozen();

        if (!owner.IsValid || !ReferenceEquals(owner.Scope, _scope))
        {
            throw new ArgumentException("Query owner must be valid and issued by this runtime builder.", nameof(owner));
        }

        if (!@namespace.IsValid)
        {
            throw new ArgumentException("Query namespace must be valid.", nameof(@namespace));
        }

        if (!name.IsValid)
        {
            throw new ArgumentException("Query name must be valid.", nameof(name));
        }

        ArgumentNullException.ThrowIfNull(handler);

        var compositeKey = (owner, @namespace, name);
        if (_queryIndexByKey.ContainsKey(compositeKey))
        {
            throw new InvalidOperationException($"Query '{owner}/{@namespace}.{name}' is already registered.");
        }

        var argsIsolation = new ValueSlotIsolation<TArgs>(argsCodec, allowNull: false);
        var resultIsolation = new ValueSlotIsolation<TResult>(resultCodec, allowNull: false);

        var regIndex = _queries.Count;
        var token = new QueryToken(_scope, regIndex, owner, @namespace, name, typeof(TArgs), typeof(TResult));
        var definition = new QueryDefinition<TArgs, TResult>(token, handler, argsIsolation, resultIsolation);

        _queries.Add(definition);
        _queryIndexByKey.Add(compositeKey, regIndex);

        return new QueryHandle<TArgs, TResult>(token);
    }

    /// <summary>
    /// 校验公共导出配置（用于提前验证，防止 RegisterTool 便捷包装在导出失败时留下半注册定义）。
    /// </summary>
    internal ImmutableDictionary<string, string> ValidateExportOptions(
        ExportRegistrationOptions options,
        CapabilityOperationKind kind)
    {
        ThrowIfFrozen();
        ArgumentNullException.ThrowIfNull(options);

        ValidatePublicName(options.PublicName);
        if (_exportIndexByNameIgnoreCase.ContainsKey(options.PublicName))
        {
            throw new InvalidOperationException(
                $"Public export name '{options.PublicName}' conflicts with an existing export (case-insensitive unique constraint).");
        }

        if (string.IsNullOrWhiteSpace(options.Description) || options.Description.Length > MaxDescriptionLength)
        {
            throw new ArgumentException(
                $"Export description must be non-empty and at most {MaxDescriptionLength} characters.",
                nameof(options));
        }

        if (options.InputSchema is null)
        {
            throw new ArgumentException("Export InputSchema is required for public capabilities.", nameof(options));
        }

        if (options.ContractVersion is not null &&
            (string.IsNullOrWhiteSpace(options.ContractVersion) || options.ContractVersion.Length > MaxContractVersionLength))
        {
            throw new ArgumentException(
                $"ContractVersion must be non-whitespace and at most {MaxContractVersionLength} characters when specified.",
                nameof(options));
        }

        var metadataBuilder = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.Ordinal);
        if (options.Metadata is not null)
        {
            if (options.Metadata.Count > MaxMetadataEntries)
            {
                throw new ArgumentOutOfRangeException(
                    nameof(options),
                    $"Export metadata exceeds maximum entry limit ({MaxMetadataEntries}).");
            }

            foreach (var pair in options.Metadata)
            {
                if (string.IsNullOrWhiteSpace(pair.Key) || pair.Key.Length > MaxMetadataKeyLength)
                {
                    throw new ArgumentException(
                        $"Metadata key '{pair.Key}' must be 1..{MaxMetadataKeyLength} characters.",
                        nameof(options));
                }

                if (pair.Value is null || pair.Value.Length > MaxMetadataValueLength)
                {
                    throw new ArgumentException(
                        $"Metadata value for key '{pair.Key}' must be non-null and at most {MaxMetadataValueLength} characters.",
                        nameof(options));
                }

                metadataBuilder.Add(pair.Key, pair.Value);
            }
        }

        _ = kind;
        return metadataBuilder.ToImmutable();
    }

    /// <summary>
    /// 显式导出已注册事务定义并绑定结构化编解码器（每个定义至多允许一个公共导出）。
    /// </summary>
    internal ExportId ExportCommand<TArgs, TResult>(
        TransactionDefinition<TArgs, TResult> definition,
        ExportRegistrationOptions options,
        IStructuredCodec<TArgs>? argsCodec,
        IStructuredCodec<TResult>? resultCodec)
    {
        ThrowIfFrozen();
        ArgumentNullException.ThrowIfNull(definition);

        if (_exportIndexByCommandRegIndex.ContainsKey(definition.Token.RegistrationIndex))
        {
            throw new InvalidOperationException(
                $"Transaction '{definition.Token}' has already been exported (at most one export per definition).");
        }

        var effectiveArgsCodec = ResolveStructuredCodec(argsCodec, "args");
        var effectiveResultCodec = ResolveStructuredCodec(resultCodec, "result");
        var frozenMetadata = ValidateExportOptions(options, CapabilityOperationKind.Command);

        definition.AttachStructuredCodecs(effectiveArgsCodec, effectiveResultCodec);

        var exportIndex = _exports.Count;
        var exportId = new ExportId(_scope, exportIndex, options.PublicName, CapabilityOperationKind.Command);
        var entry = new ExportEntry(
            exportId,
            definition.Token.Owner,
            options.Description,
            options.InputSchema,
            options.OutputSchema,
            options.Visibility,
            options.Availability,
            options.ContractVersion,
            frozenMetadata,
            commandDefinition: definition,
            queryDefinition: null);

        _exports.Add(entry);
        _exportIndexByNameIgnoreCase.Add(options.PublicName, exportIndex);
        _exportIndexByCommandRegIndex.Add(definition.Token.RegistrationIndex, exportIndex);
        return exportId;
    }

    /// <summary>
    /// 显式导出已注册只读查询定义并绑定结构化编解码器（每个定义至多允许一个公共导出）。
    /// </summary>
    internal ExportId ExportQuery<TArgs, TResult>(
        QueryHandle<TArgs, TResult> handle,
        ExportRegistrationOptions options,
        IStructuredCodec<TArgs>? argsCodec,
        IStructuredCodec<TResult>? resultCodec)
    {
        ThrowIfFrozen();

        if (!TryResolveQueryDefinition(handle.Token, typeof(TArgs), typeof(TResult), out var rawDef, out var err))
        {
            throw new ArgumentException(err, nameof(handle));
        }

        var definition = (QueryDefinition<TArgs, TResult>)rawDef!;
        if (_exportIndexByQueryRegIndex.ContainsKey(definition.Token.RegistrationIndex))
        {
            throw new InvalidOperationException(
                $"Query '{definition.Token}' has already been exported (at most one export per definition).");
        }

        var effectiveArgsCodec = ResolveStructuredCodec(argsCodec, "args");
        var effectiveResultCodec = ResolveStructuredCodec(resultCodec, "result");
        var frozenMetadata = ValidateExportOptions(options, CapabilityOperationKind.Query);

        definition.AttachStructuredCodecs(effectiveArgsCodec, effectiveResultCodec);

        var exportIndex = _exports.Count;
        var exportId = new ExportId(_scope, exportIndex, options.PublicName, CapabilityOperationKind.Query);
        var entry = new ExportEntry(
            exportId,
            definition.Token.Owner,
            options.Description,
            options.InputSchema,
            options.OutputSchema,
            options.Visibility,
            options.Availability,
            options.ContractVersion,
            frozenMetadata,
            commandDefinition: null,
            queryDefinition: definition);

        _exports.Add(entry);
        _exportIndexByNameIgnoreCase.Add(options.PublicName, exportIndex);
        _exportIndexByQueryRegIndex.Add(definition.Token.RegistrationIndex, exportIndex);
        return exportId;
    }

    /// <summary>
    /// 在装配期为指定主体授予某公共导出的静态访问模式（严格禁止对未导出私有定义授权）。
    /// </summary>
    internal void GrantAccess(ExportId exportId, CallerPrincipal grantee, CapabilityAccessModes modes)
    {
        ThrowIfFrozen();

        if (!TryGetExportById(exportId, out var entry) || entry is null)
        {
            throw new ArgumentException($"ExportId '{exportId}' is invalid or belongs to another runtime.", nameof(exportId));
        }

        if (!grantee.IsValid || !ReferenceEquals(grantee.Scope, _scope))
        {
            throw new ArgumentException("Grantee CallerPrincipal must be valid and belong to this runtime.", nameof(grantee));
        }

        if (grantee.Kind == CallerPrincipalKind.RuntimeAdmin)
        {
            throw new ArgumentException("Cannot grant ordinary export access to RuntimeAdmin principal.", nameof(grantee));
        }

        if (modes == CapabilityAccessModes.None)
        {
            throw new ArgumentException("GrantAccess modes must not be None.", nameof(modes));
        }

        if (entry.Kind == CapabilityOperationKind.Command && (modes & CapabilityAccessModes.Query) != 0)
        {
            throw new ArgumentException($"Cannot grant Query mode on command export '{entry.Name}'.", nameof(modes));
        }

        if (entry.Kind == CapabilityOperationKind.Query && (modes & CapabilityAccessModes.AllCommandModes) != 0)
        {
            throw new ArgumentException($"Cannot grant command modes on query export '{entry.Name}'.", nameof(modes));
        }

        var key = (entry.Id, grantee);
        if (_grants.TryGetValue(key, out var existing))
        {
            _grants[key] = existing | modes;
        }
        else
        {
            _grants.Add(key, modes);
        }
    }

    /// <summary>
    /// 尝试根据事务窄标识查找对应的公共导出；若该事务为私有未导出定义，返回 <see langword="false"/>。
    /// </summary>
    internal bool TryGetExportForCommand(TransactionToken token, out ExportEntry? entry)
    {
        if (token.IsValid &&
            ReferenceEquals(token.Scope, _scope) &&
            _exportIndexByCommandRegIndex.TryGetValue(token.RegistrationIndex, out var exportIndex))
        {
            entry = _exports[exportIndex];
            return true;
        }

        entry = null;
        return false;
    }

    /// <summary>
    /// 尝试根据查询窄标识查找对应的公共导出；若该查询为私有未导出定义，返回 <see langword="false"/>。
    /// </summary>
    internal bool TryGetExportForQuery(QueryToken token, out ExportEntry? entry)
    {
        if (token.IsValid &&
            ReferenceEquals(token.Scope, _scope) &&
            _exportIndexByQueryRegIndex.TryGetValue(token.RegistrationIndex, out var exportIndex))
        {
            entry = _exports[exportIndex];
            return true;
        }

        entry = null;
        return false;
    }

    internal bool TryGetExportById(ExportId exportId, out ExportEntry? entry)
    {
        if (!exportId.IsValid ||
            !ReferenceEquals(exportId.Scope, _scope) ||
            (uint)exportId.ExportIndex >= (uint)_exports.Count)
        {
            entry = null;
            return false;
        }

        var candidate = _exports[exportId.ExportIndex];
        if (!candidate.Id.Equals(exportId))
        {
            entry = null;
            return false;
        }

        entry = candidate;
        return true;
    }

    internal bool TryGetExportByName(string? publicName, out ExportEntry? entry)
    {
        if (string.IsNullOrWhiteSpace(publicName) ||
            !_exportIndexByNameIgnoreCase.TryGetValue(publicName, out var index))
        {
            entry = null;
            return false;
        }

        // 名称查找按精确匹配确认（同时在装配期已阻止大小写冲突），防止大小写混淆误解析。
        var candidate = _exports[index];
        if (!string.Equals(candidate.Name, publicName, StringComparison.Ordinal))
        {
            entry = null;
            return false;
        }

        entry = candidate;
        return true;
    }

    internal bool TryResolveQueryDefinition(
        QueryToken token,
        Type? expectedArgsType,
        Type? expectedResultType,
        out QueryDefinition? definition,
        out string error)
    {
        if (!token.IsValid || !ReferenceEquals(token.Scope, _scope))
        {
            definition = null;
            error = $"Query '{token}' is uninitialized or belongs to a different runtime instance.";
            return false;
        }

        if ((uint)token.RegistrationIndex >= (uint)_queries.Count)
        {
            definition = null;
            error = $"Query '{token}' has an out-of-range registration index.";
            return false;
        }

        var candidate = _queries[token.RegistrationIndex];
        if (!candidate.Token.Equals(token))
        {
            definition = null;
            error = $"Query '{token}' does not match the registered definition.";
            return false;
        }

        if (expectedArgsType is not null && candidate.Token.ArgsType != expectedArgsType)
        {
            definition = null;
            error = $"Query '{token}' args type mismatch.";
            return false;
        }

        if (expectedResultType is not null && candidate.Token.ResultType != expectedResultType)
        {
            definition = null;
            error = $"Query '{token}' result type mismatch.";
            return false;
        }

        definition = candidate;
        error = string.Empty;
        return true;
    }

    /// <summary>
    /// 统一命令静态鉴权核心：同时校验作用域、入口触发位标志、私有隔离与主体静态 Grant。
    /// </summary>
    internal AuthorizationStatus AuthorizeCommandStatic(
        CallerPrincipal caller,
        TransactionDefinition definition,
        CapabilityAccessModes requestedMode,
        bool explicitPublicPath,
        out bool shouldEvaluateAvailability,
        out ExportEntry? exportEntry,
        out string error)
    {
        shouldEvaluateAvailability = false;
        exportEntry = null;

        if (!caller.IsValid || !ReferenceEquals(caller.Scope, _scope))
        {
            error = "CallerPrincipal is uninitialized or belongs to a different runtime instance.";
            return AuthorizationStatus.InvalidOrNotFound;
        }

        var requiredTrigger = MapModeToPermission(requestedMode);
        if (requiredTrigger == TransactionPermissions.None ||
            (definition.Token.Permissions & requiredTrigger) != requiredTrigger)
        {
            error = $"Transaction '{definition.Token}' lacks trigger permission '{requiredTrigger}'.";
            return AuthorizationStatus.Unauthorized;
        }

        TryGetExportForCommand(definition.Token, out exportEntry);

        // 1. 目标所属所有者自身调用：内部路径不受公共导出与公共可用性限制；
        //    但若显式经公共导出路径（InvokeExport / ExecuteExport / ScheduleExport），仍须执行公共可用性检查。
        if (caller.Kind == CallerPrincipalKind.Owner && caller.Owner.Equals(definition.Token.Owner))
        {
            if (explicitPublicPath && exportEntry is null)
            {
                error = $"Transaction '{definition.Token}' is not publicly exported.";
                return AuthorizationStatus.Unauthorized;
            }

            shouldEvaluateAvailability = explicitPublicPath && exportEntry is not null;
            error = string.Empty;
            return AuthorizationStatus.Allowed;
        }

        // 2. 非所有者主体（其他 Owner 或外部主体）：目标必须已显式导出，且具备静态授权。
        if (exportEntry is null)
        {
            error = $"Caller '{caller}' cannot access private non-exported transaction '{definition.Token}'.";
            return AuthorizationStatus.Unauthorized;
        }

        if (!HasStaticExportGrant(exportEntry, caller, requestedMode))
        {
            error = $"Caller '{caller}' is not authorized for mode '{requestedMode}' on export '{exportEntry.Name}'.";
            return AuthorizationStatus.Unauthorized;
        }

        shouldEvaluateAvailability = true;
        error = string.Empty;
        return AuthorizationStatus.Allowed;
    }

    /// <summary>
    /// 统一只读查询静态鉴权核心：校验作用域、私有隔离与主体静态 Query Grant。
    /// </summary>
    internal AuthorizationStatus AuthorizeQueryStatic(
        CallerPrincipal caller,
        QueryDefinition definition,
        bool explicitPublicPath,
        out bool shouldEvaluateAvailability,
        out ExportEntry? exportEntry,
        out string error)
    {
        shouldEvaluateAvailability = false;
        exportEntry = null;

        if (!caller.IsValid || !ReferenceEquals(caller.Scope, _scope))
        {
            error = "CallerPrincipal is uninitialized or belongs to a different runtime instance.";
            return AuthorizationStatus.InvalidOrNotFound;
        }

        TryGetExportForQuery(definition.Token, out exportEntry);

        if (caller.Kind == CallerPrincipalKind.Owner && caller.Owner.Equals(definition.Token.Owner))
        {
            if (explicitPublicPath && exportEntry is null)
            {
                error = $"Query '{definition.Token}' is not publicly exported.";
                return AuthorizationStatus.Unauthorized;
            }

            shouldEvaluateAvailability = explicitPublicPath && exportEntry is not null;
            error = string.Empty;
            return AuthorizationStatus.Allowed;
        }

        if (exportEntry is null)
        {
            error = $"Caller '{caller}' cannot access private non-exported query '{definition.Token}'.";
            return AuthorizationStatus.Unauthorized;
        }

        if (!HasStaticExportGrant(exportEntry, caller, CapabilityAccessModes.Query))
        {
            error = $"Caller '{caller}' is not authorized to execute query export '{exportEntry.Name}'.";
            return AuthorizationStatus.Unauthorized;
        }

        shouldEvaluateAvailability = true;
        error = string.Empty;
        return AuthorizationStatus.Allowed;
    }

    /// <summary>
    /// 在提供者所有者只读视图与活跃回调防线下，评估目标公共导出在当前状态上的动态可用性。
    /// </summary>
    internal AvailabilityEvaluation EvaluateAvailability(
        ExportEntry entry,
        CallerPrincipal caller,
        CapabilityAccessModes requestedMode,
        StateStore stateStore,
        LogicalInstant now,
        Revision revision,
        ICallbackScopeTracker? callbackScopeTracker)
    {
        if (entry.Availability is null)
        {
            return new AvailabilityEvaluation(IsAvailable: true, IsProtocolViolation: false, Diagnostic: null);
        }

        string? violationMessage = null;
        var scopedView = new ScopedReadOnlyStateView(
            _scope,
            now,
            revision,
            stateStore,
            entry.Owner,
            Environment.CurrentManagedThreadId,
            msg => violationMessage ??= msg);

        var ctx = new AvailabilityContext(caller, requestedMode, entry.Id, now, revision);
        callbackScopeTracker?.PushScope(ex => violationMessage ??= ex.Message);
        try
        {
            var available = entry.Availability(scopedView, ctx);
            if (violationMessage is not null)
            {
                return new AvailabilityEvaluation(
                    IsAvailable: false,
                    IsProtocolViolation: true,
                    Diagnostic: $"Availability predicate for '{entry.Name}' violated read-only scope: {violationMessage}");
            }

            return new AvailabilityEvaluation(available, IsProtocolViolation: false, Diagnostic: null);
        }
        catch (Exception ex)
        {
            return new AvailabilityEvaluation(
                IsAvailable: false,
                IsProtocolViolation: true,
                Diagnostic: $"Availability predicate for '{entry.Name}' threw {ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            callbackScopeTracker?.PopScope();
            scopedView.Invalidate();
        }
    }

    /// <summary>
    /// 在单一一致状态视图上为指定调用主体发现全部已授权且当前可用的公共能力目录（按注册顺序稳定排列）。
    /// </summary>
    internal CapabilityCatalogSnapshot Discover(
        CallerPrincipal caller,
        StateStore stateStore,
        LogicalInstant now,
        Revision revision,
        CapabilityAccessModes modeFilter,
        ICallbackScopeTracker? callbackScopeTracker)
    {
        if (!caller.IsValid || !ReferenceEquals(caller.Scope, _scope))
        {
            throw new ArgumentException("CallerPrincipal is uninitialized or belongs to a different runtime.", nameof(caller));
        }

        var results = new List<ExportDescriptor>();
        var effectiveFilter = modeFilter == CapabilityAccessModes.None
            ? (CapabilityAccessModes.AllCommandModes | CapabilityAccessModes.Query)
            : modeFilter;

        // 1. 按固定冻结注册序遍历全部公共导出，逐一计算对该主体的静态授权模式与动态可用子集。
        for (var i = 0; i < _exports.Count; i++)
        {
            var entry = _exports[i];
            var candidateModes = ComputeStaticallyAuthorizedModes(entry, caller) & effectiveFilter;
            if (candidateModes == CapabilityAccessModes.None)
            {
                continue;
            }

            var availableModes = EvaluateAvailableModesForEntry(
                entry,
                caller,
                candidateModes,
                stateStore,
                now,
                revision,
                callbackScopeTracker,
                out var protocolViolationDiagnostic);

            if (protocolViolationDiagnostic is not null)
            {
                throw new InvalidOperationException(protocolViolationDiagnostic);
            }

            if (availableModes != CapabilityAccessModes.None)
            {
                results.Add(entry.ToDescriptor(availableModes));
            }
        }

        return new CapabilityCatalogSnapshot(_scope.RuntimeId, now, revision, caller, results);
    }

    /// <summary>
    /// 在单一一致状态视图上为调用主体按公共名称解析单条已授权且可用的公共能力描述。
    /// </summary>
    internal bool TryResolveExportDescriptor(
        CallerPrincipal caller,
        string publicName,
        StateStore stateStore,
        LogicalInstant now,
        Revision revision,
        CapabilityAccessModes modeFilter,
        ICallbackScopeTracker? callbackScopeTracker,
        out ExportDescriptor? descriptor)
    {
        if (!caller.IsValid || !ReferenceEquals(caller.Scope, _scope))
        {
            throw new ArgumentException("CallerPrincipal is uninitialized or belongs to a different runtime.", nameof(caller));
        }

        if (!TryGetExportByName(publicName, out var entry) || entry is null)
        {
            descriptor = null;
            return false;
        }

        var effectiveFilter = modeFilter == CapabilityAccessModes.None
            ? (CapabilityAccessModes.AllCommandModes | CapabilityAccessModes.Query)
            : modeFilter;

        var candidateModes = ComputeStaticallyAuthorizedModes(entry, caller) & effectiveFilter;
        if (candidateModes == CapabilityAccessModes.None)
        {
            descriptor = null;
            return false;
        }

        var availableModes = EvaluateAvailableModesForEntry(
            entry,
            caller,
            candidateModes,
            stateStore,
            now,
            revision,
            callbackScopeTracker,
            out var protocolViolationDiagnostic);

        if (protocolViolationDiagnostic is not null)
        {
            throw new InvalidOperationException(protocolViolationDiagnostic);
        }

        if (availableModes == CapabilityAccessModes.None)
        {
            descriptor = null;
            return false;
        }

        descriptor = entry.ToDescriptor(availableModes);
        return true;
    }

    private CapabilityAccessModes EvaluateAvailableModesForEntry(
        ExportEntry entry,
        CallerPrincipal caller,
        CapabilityAccessModes candidateModes,
        StateStore stateStore,
        LogicalInstant now,
        Revision revision,
        ICallbackScopeTracker? callbackScopeTracker,
        out string? protocolViolationDiagnostic)
    {
        protocolViolationDiagnostic = null;

        if (entry.Availability is null)
        {
            return candidateModes;
        }

        var availableModes = CapabilityAccessModes.None;
        ReadOnlySpan<CapabilityAccessModes> singleModes =
        [
            CapabilityAccessModes.Execute,
            CapabilityAccessModes.Invoke,
            CapabilityAccessModes.Schedule,
            CapabilityAccessModes.Predict,
            CapabilityAccessModes.Query
        ];

        for (var i = 0; i < singleModes.Length; i++)
        {
            var mode = singleModes[i];
            if ((candidateModes & mode) == 0)
            {
                continue;
            }

            var eval = EvaluateAvailability(entry, caller, mode, stateStore, now, revision, callbackScopeTracker);
            if (eval.IsProtocolViolation)
            {
                protocolViolationDiagnostic = eval.Diagnostic;
                return CapabilityAccessModes.None;
            }

            if (eval.IsAvailable)
            {
                availableModes |= mode;
            }
        }

        return availableModes;
    }

    private CapabilityAccessModes ComputeStaticallyAuthorizedModes(ExportEntry entry, CallerPrincipal caller)
    {
        var definedModes = entry.Kind == CapabilityOperationKind.Query
            ? CapabilityAccessModes.Query
            : MapPermissionsToModes(entry.CommandDefinition!.Token.Permissions);

        if (caller.Kind == CallerPrincipalKind.Owner && caller.Owner.Equals(entry.Owner))
        {
            return definedModes;
        }

        var granted = CapabilityAccessModes.None;
        if (caller.Kind == CallerPrincipalKind.Owner && entry.Visibility == ExportVisibility.RuntimeOwners)
        {
            // RuntimeOwners 默认放行同实例所有者的常规入口，但跨所有者 Predict 仍要求显式 Grant（依 R31-D08）。
            granted |= definedModes & ~CapabilityAccessModes.Predict;
        }

        if (_grants.TryGetValue((entry.Id, caller), out var explicitGrant))
        {
            granted |= explicitGrant;
        }

        return definedModes & granted;
    }

    private bool HasStaticExportGrant(ExportEntry entry, CallerPrincipal caller, CapabilityAccessModes mode)
    {
        if (caller.Kind == CallerPrincipalKind.Owner &&
            entry.Visibility == ExportVisibility.RuntimeOwners &&
            mode != CapabilityAccessModes.Predict)
        {
            return true;
        }

        return _grants.TryGetValue((entry.Id, caller), out var granted) &&
               (granted & mode) == mode;
    }

    private static TransactionPermissions MapModeToPermission(CapabilityAccessModes mode) => mode switch
    {
        CapabilityAccessModes.Execute => TransactionPermissions.ExternalExecutable,
        CapabilityAccessModes.Invoke => TransactionPermissions.InternalInvokable,
        CapabilityAccessModes.Schedule => TransactionPermissions.Schedulable,
        CapabilityAccessModes.Predict => TransactionPermissions.Predictable,
        _ => TransactionPermissions.None
    };

    private static CapabilityAccessModes MapPermissionsToModes(TransactionPermissions permissions)
    {
        var modes = CapabilityAccessModes.None;
        if ((permissions & TransactionPermissions.ExternalExecutable) != 0)
        {
            modes |= CapabilityAccessModes.Execute;
        }

        if ((permissions & TransactionPermissions.InternalInvokable) != 0)
        {
            modes |= CapabilityAccessModes.Invoke;
        }

        if ((permissions & TransactionPermissions.Schedulable) != 0)
        {
            modes |= CapabilityAccessModes.Schedule;
        }

        if ((permissions & TransactionPermissions.Predictable) != 0)
        {
            modes |= CapabilityAccessModes.Predict;
        }

        return modes;
    }

    private static IStructuredCodec<T> ResolveStructuredCodec<T>(IStructuredCodec<T>? codec, string role)
    {
        if (codec is not null)
        {
            return codec;
        }

        if (typeof(T) == typeof(Unit))
        {
            return (IStructuredCodec<T>)(object)UnitStructuredCodec.Instance;
        }

        throw new ArgumentException(
            $"Exporting non-Unit type '{typeof(T).Name}' requires an explicit IStructuredCodec<{typeof(T).Name}> for {role}.",
            role);
    }

    private static void ValidatePublicName(string publicName)
    {
        if (string.IsNullOrWhiteSpace(publicName) || publicName.Length > MaxPublicNameLength)
        {
            throw new ArgumentException(
                $"Public export name must be 1..{MaxPublicNameLength} ASCII characters.",
                nameof(publicName));
        }

        if (publicName[0] is '.' or '-' || publicName[^1] is '.' or '-')
        {
            throw new ArgumentException(
                $"Public export name '{publicName}' cannot start or end with '.' or '-'.",
                nameof(publicName));
        }

        var prevDot = false;
        for (var i = 0; i < publicName.Length; i++)
        {
            var ch = publicName[i];
            var valid = (ch >= 'a' && ch <= 'z') ||
                        (ch >= 'A' && ch <= 'Z') ||
                        (ch >= '0' && ch <= '9') ||
                        ch is '.' or '_' or '-';
            if (!valid)
            {
                throw new ArgumentException(
                    $"Public export name '{publicName}' contains invalid character '{ch}'.",
                    nameof(publicName));
            }

            if (ch == '.')
            {
                if (prevDot)
                {
                    throw new ArgumentException(
                        $"Public export name '{publicName}' cannot contain consecutive dots.",
                        nameof(publicName));
                }

                prevDot = true;
            }
            else
            {
                prevDot = false;
            }
        }
    }

    private void ThrowIfFrozen()
    {
        if (_frozen)
        {
            throw new InvalidOperationException("Cannot modify CapabilityCatalog after runtime freeze.");
        }
    }
}
