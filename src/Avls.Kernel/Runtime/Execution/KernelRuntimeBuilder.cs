// ============================================================================
// 模块分层：K1 - Runtime.Execution（Avls.Kernel.Runtime.Execution）
// 文件职责：实现单次使用的装配期构建器 KernelRuntimeBuilder，负责注册 Owner、外部授权主体、
//           状态、命令/查询定义（默认私有且触发入口显式声明）、显式公共导出、静态 Grant 与约束。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Scheduling;

namespace Avls.Kernel.Runtime.Execution;

/// <summary>
/// 装配期单次使用的运行时构建器，负责在启动阶段注册全部内核定义、公共导出与静态授权，并在 <see cref="Build"/> 时验证冻结。
/// </summary>
public sealed class KernelRuntimeBuilder
{
    private readonly KernelRuntimeOptions _options;
    private readonly RuntimeScopeToken _scope;
    private readonly StateRegistry _stateRegistry;
    private readonly TransactionRegistry _transactionRegistry;
    private readonly HashSet<(NamespaceId Namespace, SymbolName Name)> _ownerKeys = [];
    private readonly HashSet<(NamespaceId Namespace, SymbolName Name)> _externalPrincipalKeys = [];
    private readonly List<RegisteredPredictor> _predictors = [];
    private readonly List<RegisteredEvolver> _evolvers = [];
    private readonly List<RegisteredBoundaryCoordinator> _boundaryCoordinators = [];
    private readonly List<FinalConstraintEntry> _constraints = [];
    private long _nextOwnerToken;
    private long _nextExternalPrincipalToken;
    private bool _built;

    /// <summary>
    /// 使用可选配置创建新的运行实例构建器，并在构造阶段立即校验配置上下界。
    /// </summary>
    /// <param name="options">运行实例配置选项；为 <see langword="null"/> 时采用默认配置。</param>
    /// <exception cref="ArgumentException">当 <see cref="KernelRuntimeOptions.RuntimeId"/> 无效时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当任意容量或预算参数超出合法范围时抛出。</exception>
    public KernelRuntimeBuilder(KernelRuntimeOptions? options = null)
    {
        _options = options ?? new KernelRuntimeOptions();
        _options.Validate();

        _scope = new RuntimeScopeToken(_options.RuntimeId);
        _stateRegistry = new StateRegistry(_scope);
        _transactionRegistry = new TransactionRegistry(_scope);
    }

    /// <summary>
    /// 获取当前构建器绑定的运行实例诊断标识。
    /// </summary>
    public RuntimeId RuntimeId => _options.RuntimeId;

    /// <summary>获取当前已注册的事务定义总数。</summary>
    public int TransactionDefinitionCount => _transactionRegistry.Count;

    /// <summary>获取当前已注册的只读查询定义总数。</summary>
    public int QueryDefinitionCount => _transactionRegistry.Catalog.QueryCount;

    /// <summary>获取当前已显式导出的公共能力总数。</summary>
    public int ExportCount => _transactionRegistry.Catalog.ExportCount;

    /// <summary>
    /// 注册并签发一个新的领域权威身份 <see cref="OwnerId"/>（合并状态所有者与事务执行身份）。
    /// </summary>
    /// <param name="ns">所有者命名空间（仅用于组织与防重，不构成权限推导依据）。</param>
    /// <param name="name">所有者符号名称。</param>
    /// <returns>绑定到本运行实例的唯一 <see cref="OwnerId"/>。</returns>
    /// <exception cref="InvalidOperationException">当构建器已执行 <see cref="Build"/> 或 <c>(ns, name)</c> 重复注册时抛出。</exception>
    /// <exception cref="ArgumentException">当 <paramref name="ns"/> 或 <paramref name="name"/> 未初始化时抛出。</exception>
    public OwnerId RegisterOwner(NamespaceId ns, SymbolName name)
    {
        ThrowIfBuilt();

        if (!ns.IsValid)
        {
            throw new ArgumentException("Owner namespace must be valid.", nameof(ns));
        }

        if (!name.IsValid)
        {
            throw new ArgumentException("Owner name must be valid.", nameof(name));
        }

        if (!_ownerKeys.Add((ns, name)))
        {
            throw new InvalidOperationException($"Owner '{ns}.{name}' is already registered in this runtime.");
        }

        _nextOwnerToken = checked(_nextOwnerToken + 1);
        return new OwnerId(_scope, _nextOwnerToken, ns, name);
    }

    /// <summary>
    /// 注册并签发一个新的外部授权主体标识 <see cref="ExternalPrincipalId"/>（用于绑定受限外部客户端或外部决策适配器）。
    /// </summary>
    /// <param name="ns">外部主体命名空间。</param>
    /// <param name="name">外部主体符号名称。</param>
    /// <returns>绑定到本运行实例的唯一 <see cref="ExternalPrincipalId"/>。</returns>
    /// <exception cref="InvalidOperationException">当构建器已执行 <see cref="Build"/> 或重复注册时抛出。</exception>
    /// <exception cref="ArgumentException">当 <paramref name="ns"/> 或 <paramref name="name"/> 未初始化时抛出。</exception>
    public ExternalPrincipalId RegisterExternalPrincipal(NamespaceId ns, SymbolName name)
    {
        ThrowIfBuilt();

        if (!ns.IsValid)
        {
            throw new ArgumentException("External principal namespace must be valid.", nameof(ns));
        }

        if (!name.IsValid)
        {
            throw new ArgumentException("External principal name must be valid.", nameof(name));
        }

        if (!_externalPrincipalKeys.Add((ns, name)))
        {
            throw new InvalidOperationException($"External principal '{ns}.{name}' is already registered in this runtime.");
        }

        _nextExternalPrincipalToken = checked(_nextExternalPrincipalToken + 1);
        return new ExternalPrincipalId(_scope, _nextExternalPrincipalToken, ns, name);
    }

    /// <summary>
    /// 注册一个受隔离保护的强类型权威状态槽位及初值。
    /// </summary>
    /// <typeparam name="T">状态槽位类型，必须经深度不可变白名单验证或提供显式 <paramref name="codec"/>。</typeparam>
    /// <param name="owner">拥有该状态唯一写入权限的所有者。</param>
    /// <param name="name">状态在所属所有者下的唯一符号名称。</param>
    /// <param name="initialValue">初始状态值，在注册时即刻校验并冻结隔离。</param>
    /// <param name="codec">可选的显式编解码隔离器。</param>
    /// <param name="allowNull">是否允许槽位写入与读取 <see langword="null"/>（默认 <see langword="false"/>）。</param>
    /// <param name="allowedReaders">可选的读取白名单所有者集合。</param>
    /// <returns>绑定到本运行实例与所有者的强类型 <see cref="StateKey{T}"/>。</returns>
    public StateKey<T> RegisterState<T>(
        OwnerId owner,
        SymbolName name,
        T initialValue,
        IValueCodec<T>? codec = null,
        bool allowNull = false,
        IEnumerable<OwnerId>? allowedReaders = null)
    {
        ThrowIfBuilt();
        return _stateRegistry.Register(owner, name, initialValue, codec, allowNull, allowedReaders);
    }

    /// <summary>
    /// 注册一个带返回值的同步事务处理函数（默认私有不导出，且必须显式声明触发入口 <paramref name="permissions"/>）。
    /// </summary>
    /// <typeparam name="TArgs">输入参数类型。</typeparam>
    /// <typeparam name="TResult">返回值类型。</typeparam>
    /// <param name="owner">拥有该事务调用帧权限的所有者身份。</param>
    /// <param name="ns">事务命名空间。</param>
    /// <param name="name">事务名称。</param>
    /// <param name="handler">短时同步执行回调。</param>
    /// <param name="permissions">显式声明允许触发该事务的入口权限标志（禁止隐式默认 <c>All</c>）。</param>
    /// <param name="defaultRejectionPolicy">默认显式业务拒绝策略（默认 <see cref="RejectionPolicy.MustSucceed"/>）。</param>
    /// <param name="argsCodec">可选的入参显式隔离编解码器。</param>
    /// <param name="resultCodec">可选的返回值显式隔离编解码器。</param>
    /// <returns>绑定到本运行实例的强类型事务句柄。</returns>
    public TransactionHandle<TArgs, TResult> RegisterTransaction<TArgs, TResult>(
        OwnerId owner,
        NamespaceId ns,
        SymbolName name,
        Func<TransactionContext, TArgs, TResult> handler,
        TransactionPermissions permissions,
        RejectionPolicy defaultRejectionPolicy = RejectionPolicy.MustSucceed,
        IValueCodec<TArgs>? argsCodec = null,
        IValueCodec<TResult>? resultCodec = null)
    {
        ThrowIfBuilt();
        return _transactionRegistry.Register(
            owner,
            ns,
            name,
            handler,
            permissions,
            defaultRejectionPolicy,
            argsCodec,
            resultCodec);
    }

    /// <summary>
    /// 注册一个无额外业务返回载荷（返回 <see cref="Unit"/>）的同步事务处理函数（默认私有且触发入口须显式声明）。
    /// </summary>
    /// <typeparam name="TArgs">输入参数类型。</typeparam>
    /// <param name="owner">拥有该事务调用帧权限的所有者身份。</param>
    /// <param name="ns">事务命名空间。</param>
    /// <param name="name">事务名称。</param>
    /// <param name="handler">短时同步执行回调。</param>
    /// <param name="permissions">显式声明允许触发该事务的入口权限标志。</param>
    /// <param name="defaultRejectionPolicy">默认显式业务拒绝策略。</param>
    /// <param name="argsCodec">可选的入参显式隔离编解码器。</param>
    /// <returns>返回值为 <see cref="Unit"/> 的强类型事务句柄。</returns>
    public TransactionHandle<TArgs, Unit> RegisterTransaction<TArgs>(
        OwnerId owner,
        NamespaceId ns,
        SymbolName name,
        Action<TransactionContext, TArgs> handler,
        TransactionPermissions permissions,
        RejectionPolicy defaultRejectionPolicy = RejectionPolicy.MustSucceed,
        IValueCodec<TArgs>? argsCodec = null)
    {
        ArgumentNullException.ThrowIfNull(handler);
        return RegisterTransaction<TArgs, Unit>(
            owner,
            ns,
            name,
            (ctx, args) =>
            {
                handler(ctx, args);
                return Unit.Value;
            },
            permissions,
            defaultRejectionPolicy,
            argsCodec,
            resultCodec: null);
    }

    /// <summary>
    /// 为已注册事务定义创建唯一公共导出并绑定结构化编解码器。
    /// </summary>
    /// <typeparam name="TArgs">事务输入参数类型。</typeparam>
    /// <typeparam name="TResult">事务返回值类型。</typeparam>
    /// <param name="handle">已注册的目标事务句柄。</param>
    /// <param name="exportOptions">公共导出契约配置（唯一名称、描述、InputSchema、可见性与动态可用性）。</param>
    /// <param name="structuredArgsCodec">结构化入参编解码器（<see cref="Unit"/> 可省略）。</param>
    /// <param name="structuredResultCodec">结构化结果编解码器（<see cref="Unit"/> 可省略）。</param>
    /// <returns>稳定且实例绑定的 <see cref="ExportId"/>。</returns>
    public ExportId ExportTransaction<TArgs, TResult>(
        TransactionHandle<TArgs, TResult> handle,
        ExportRegistrationOptions exportOptions,
        IStructuredCodec<TArgs>? structuredArgsCodec = null,
        IStructuredCodec<TResult>? structuredResultCodec = null)
    {
        ThrowIfBuilt();
        return _transactionRegistry.ExportTransaction(handle, exportOptions, structuredArgsCodec, structuredResultCodec);
    }

    /// <summary>
    /// 便捷包装：原子注册同步命令事务并同时创建唯一公共导出；任一参数或导出配置失败时不留下半注册定义。
    /// </summary>
    /// <typeparam name="TArgs">命令输入参数类型。</typeparam>
    /// <typeparam name="TResult">命令返回值类型。</typeparam>
    /// <param name="owner">拥有该命令的所有者身份。</param>
    /// <param name="ns">内部事务命名空间。</param>
    /// <param name="name">内部事务符号名称。</param>
    /// <param name="handler">短时同步处理委托。</param>
    /// <param name="permissions">显式声明允许触发的入口权限标志。</param>
    /// <param name="exportOptions">公共导出契约配置。</param>
    /// <param name="structuredArgsCodec">结构化入参编解码器（<see cref="Unit"/> 可省略）。</param>
    /// <param name="structuredResultCodec">结构化返回值编解码器（<see cref="Unit"/> 可省略）。</param>
    /// <param name="defaultRejectionPolicy">默认拒绝策略（对外命令默认 <see cref="RejectionPolicy.Consumable"/>）。</param>
    /// <param name="argsCodec">可选状态深隔离入参编解码器。</param>
    /// <param name="resultCodec">可选状态深隔离返回值编解码器。</param>
    /// <returns>包含强类型内部句柄与稳定公共 <see cref="ExportId"/> 的二元组。</returns>
    public (TransactionHandle<TArgs, TResult> Handle, ExportId ExportId) RegisterTool<TArgs, TResult>(
        OwnerId owner,
        NamespaceId ns,
        SymbolName name,
        Func<TransactionContext, TArgs, TResult> handler,
        TransactionPermissions permissions,
        ExportRegistrationOptions exportOptions,
        IStructuredCodec<TArgs>? structuredArgsCodec = null,
        IStructuredCodec<TResult>? structuredResultCodec = null,
        RejectionPolicy defaultRejectionPolicy = RejectionPolicy.Consumable,
        IValueCodec<TArgs>? argsCodec = null,
        IValueCodec<TResult>? resultCodec = null)
    {
        ThrowIfBuilt();
        return _transactionRegistry.RegisterAndExport(
            owner,
            ns,
            name,
            handler,
            permissions,
            defaultRejectionPolicy,
            exportOptions,
            structuredArgsCodec,
            structuredResultCodec,
            argsCodec,
            resultCodec);
    }

    /// <summary>
    /// 注册一个强类型同步只读查询定义（默认私有不导出，零提交、零时间推进）。
    /// </summary>
    /// <typeparam name="TArgs">查询输入参数类型。</typeparam>
    /// <typeparam name="TResult">查询返回值类型。</typeparam>
    /// <param name="owner">拥有该查询定义的所有者身份。</param>
    /// <param name="ns">查询命名空间。</param>
    /// <param name="name">查询符号名称。</param>
    /// <param name="handler">受限只读查询委托。</param>
    /// <param name="argsCodec">可选入参深隔离编解码器。</param>
    /// <param name="resultCodec">可选返回值深隔离编解码器。</param>
    /// <returns>绑定到本运行实例的强类型 <see cref="QueryHandle{TArgs, TResult}"/>。</returns>
    public QueryHandle<TArgs, TResult> RegisterQuery<TArgs, TResult>(
        OwnerId owner,
        NamespaceId ns,
        SymbolName name,
        Func<QueryContext, TArgs, TResult> handler,
        IValueCodec<TArgs>? argsCodec = null,
        IValueCodec<TResult>? resultCodec = null)
    {
        ThrowIfBuilt();
        return _transactionRegistry.RegisterQuery(owner, ns, name, handler, argsCodec, resultCodec);
    }

    /// <summary>
    /// 为已注册只读查询定义创建唯一公共导出并绑定结构化编解码器。
    /// </summary>
    /// <typeparam name="TArgs">查询输入参数类型。</typeparam>
    /// <typeparam name="TResult">查询返回值类型。</typeparam>
    /// <param name="handle">已注册的强类型查询句柄。</param>
    /// <param name="exportOptions">公共导出契约配置。</param>
    /// <param name="structuredArgsCodec">结构化入参编解码器（<see cref="Unit"/> 可省略）。</param>
    /// <param name="structuredResultCodec">结构化返回值编解码器（<see cref="Unit"/> 可省略）。</param>
    /// <returns>稳定且实例绑定的 <see cref="ExportId"/>。</returns>
    public ExportId ExportQuery<TArgs, TResult>(
        QueryHandle<TArgs, TResult> handle,
        ExportRegistrationOptions exportOptions,
        IStructuredCodec<TArgs>? structuredArgsCodec = null,
        IStructuredCodec<TResult>? structuredResultCodec = null)
    {
        ThrowIfBuilt();
        return _transactionRegistry.ExportQuery(handle, exportOptions, structuredArgsCodec, structuredResultCodec);
    }

    /// <summary>
    /// 便捷包装：原子注册同步只读查询并同时创建唯一公共导出；任一校验失败时不留下半注册查询。
    /// </summary>
    /// <typeparam name="TArgs">查询输入参数类型。</typeparam>
    /// <typeparam name="TResult">查询返回值类型。</typeparam>
    /// <param name="owner">拥有该查询的所有者身份。</param>
    /// <param name="ns">内部查询命名空间。</param>
    /// <param name="name">内部查询符号名称。</param>
    /// <param name="handler">受限只读查询委托。</param>
    /// <param name="exportOptions">公共导出契约配置。</param>
    /// <param name="structuredArgsCodec">结构化入参编解码器（<see cref="Unit"/> 可省略）。</param>
    /// <param name="structuredResultCodec">结构化返回值编解码器（<see cref="Unit"/> 可省略）。</param>
    /// <param name="argsCodec">可选状态深隔离入参编解码器。</param>
    /// <param name="resultCodec">可选状态深隔离返回值编解码器。</param>
    /// <returns>包含强类型查询句柄与稳定公共 <see cref="ExportId"/> 的二元组。</returns>
    public (QueryHandle<TArgs, TResult> Handle, ExportId ExportId) RegisterQueryTool<TArgs, TResult>(
        OwnerId owner,
        NamespaceId ns,
        SymbolName name,
        Func<QueryContext, TArgs, TResult> handler,
        ExportRegistrationOptions exportOptions,
        IStructuredCodec<TArgs>? structuredArgsCodec = null,
        IStructuredCodec<TResult>? structuredResultCodec = null,
        IValueCodec<TArgs>? argsCodec = null,
        IValueCodec<TResult>? resultCodec = null)
    {
        ThrowIfBuilt();
        return _transactionRegistry.RegisterAndExportQuery(
            owner,
            ns,
            name,
            handler,
            exportOptions,
            structuredArgsCodec,
            structuredResultCodec,
            argsCodec,
            resultCodec);
    }

    /// <summary>
    /// 在装配期为指定主体授予某公共导出的静态访问模式（私有未导出定义无法被授权）。
    /// </summary>
    /// <param name="exportId">已注册的公共导出标识。</param>
    /// <param name="grantee">获授调用主体（所有者或外部授权主体）。</param>
    /// <param name="modes">允许该主体使用的调用模式掩码。</param>
    public void GrantAccess(ExportId exportId, CallerPrincipal grantee, CapabilityAccessModes modes)
    {
        ThrowIfBuilt();
        _transactionRegistry.GrantAccess(exportId, grantee, modes);
    }

    /// <summary>
    /// 便捷重载：为指定领域所有者授予某公共导出的静态访问模式。
    /// </summary>
    /// <param name="exportId">已注册的公共导出标识。</param>
    /// <param name="grantee">获授领域所有者身份。</param>
    /// <param name="modes">允许该所有者使用的调用模式掩码。</param>
    public void GrantAccess(ExportId exportId, OwnerId grantee, CapabilityAccessModes modes) =>
        GrantAccess(exportId, CallerPrincipal.FromOwner(grantee), modes);

    /// <summary>
    /// 便捷重载：为指定外部主体授予某公共导出的静态访问模式。
    /// </summary>
    /// <param name="exportId">已注册的公共导出标识。</param>
    /// <param name="grantee">获授外部授权主体身份。</param>
    /// <param name="modes">允许该外部主体使用的调用模式掩码。</param>
    public void GrantAccess(ExportId exportId, ExternalPrincipalId grantee, CapabilityAccessModes modes) =>
        GrantAccess(exportId, CallerPrincipal.FromExternal(grantee), modes);

    /// <summary>
    /// 便捷重载：通过已导出事务句柄为指定主体授予静态访问模式；若该事务为私有未导出定义将抛出异常。
    /// </summary>
    /// <typeparam name="TArgs">事务入参类型。</typeparam>
    /// <typeparam name="TResult">事务返回值类型。</typeparam>
    /// <param name="handle">已显式导出的事务句柄。</param>
    /// <param name="grantee">获授主体。</param>
    /// <param name="modes">允许使用的调用模式掩码。</param>
    public void GrantAccess<TArgs, TResult>(
        TransactionHandle<TArgs, TResult> handle,
        CallerPrincipal grantee,
        CapabilityAccessModes modes)
    {
        ThrowIfBuilt();
        _transactionRegistry.GrantAccess(handle.Token, grantee, modes);
    }

    /// <summary>
    /// 便捷重载：通过已导出事务句柄为指定所有者授予静态访问模式。
    /// </summary>
    /// <typeparam name="TArgs">事务入参类型。</typeparam>
    /// <typeparam name="TResult">事务返回值类型。</typeparam>
    /// <param name="handle">已显式导出的事务句柄。</param>
    /// <param name="grantee">获授所有者。</param>
    /// <param name="modes">允许使用的调用模式掩码。</param>
    public void GrantAccess<TArgs, TResult>(
        TransactionHandle<TArgs, TResult> handle,
        OwnerId grantee,
        CapabilityAccessModes modes) =>
        GrantAccess(handle, CallerPrincipal.FromOwner(grantee), modes);

    /// <summary>
    /// 便捷重载：通过已导出事务句柄为指定外部主体授予静态访问模式。
    /// </summary>
    /// <typeparam name="TArgs">事务入参类型。</typeparam>
    /// <typeparam name="TResult">事务返回值类型。</typeparam>
    /// <param name="handle">已显式导出的事务句柄。</param>
    /// <param name="grantee">获授外部主体。</param>
    /// <param name="modes">允许使用的调用模式掩码。</param>
    public void GrantAccess<TArgs, TResult>(
        TransactionHandle<TArgs, TResult> handle,
        ExternalPrincipalId grantee,
        CapabilityAccessModes modes) =>
        GrantAccess(handle, CallerPrincipal.FromExternal(grantee), modes);

    /// <summary>
    /// 便捷重载：通过已导出查询句柄为指定主体授予只读查询静态访问权限。
    /// </summary>
    /// <typeparam name="TArgs">查询入参类型。</typeparam>
    /// <typeparam name="TResult">查询返回值类型。</typeparam>
    /// <param name="handle">已显式导出的查询句柄。</param>
    /// <param name="grantee">获授主体。</param>
    public void GrantQueryAccess<TArgs, TResult>(QueryHandle<TArgs, TResult> handle, CallerPrincipal grantee)
    {
        ThrowIfBuilt();
        _transactionRegistry.GrantAccess(handle.Token, grantee, CapabilityAccessModes.Query);
    }

    /// <summary>
    /// 批量将一组公共能力导出按适用入口授权给指定主体（命令自动过滤命令模式，查询自动过滤查询模式）。
    /// </summary>
    /// <param name="exports">目标公共导出标识集合。</param>
    /// <param name="grantee">获授主体。</param>
    /// <param name="modes">期望授予的调用模式组合。</param>
    public void GrantAccessToGroup(
        IEnumerable<ExportId> exports,
        CallerPrincipal grantee,
        CapabilityAccessModes modes)
    {
        ThrowIfBuilt();
        ArgumentNullException.ThrowIfNull(exports);

        foreach (var exportId in exports)
        {
            var effectiveModes = exportId.Kind == CapabilityOperationKind.Query
                ? modes & CapabilityAccessModes.Query
                : modes & CapabilityAccessModes.AllCommandModes;
            if (effectiveModes != CapabilityAccessModes.None)
            {
                _transactionRegistry.GrantAccess(exportId, grantee, effectiveModes);
            }
        }
    }

    /// <summary>
    /// 注册一个绑定到指定所有者的纯边界预测函数。
    /// </summary>
    /// <param name="owner">预测函数执行时使用的只读授权与候选预测鉴权所有者身份。</param>
    /// <param name="predictor">纯只读边界预测委托。</param>
    public void RegisterPrediction(OwnerId owner, BoundaryPredictor predictor)
    {
        ThrowIfBuilt();
        ValidateOwner(owner);
        ArgumentNullException.ThrowIfNull(predictor);

        _predictors.Add(new RegisteredPredictor(owner, predictor));
    }

    /// <summary>
    /// 注册一个绑定到指定所有者的正时间区间演化回调。
    /// </summary>
    /// <param name="owner">演化回调执行帧所使用的所有者写入身份。</param>
    /// <param name="handler">区间演化回调委托。</param>
    public void RegisterEvolution(OwnerId owner, IntervalEvolutionHandler handler)
    {
        ThrowIfBuilt();
        ValidateOwner(owner);
        ArgumentNullException.ThrowIfNull(handler);

        _evolvers.Add(new RegisteredEvolver(owner, handler));
    }

    /// <summary>
    /// 注册一个可选的正时间边界末端显式协调回调（按注册顺序在区间演化与预测事务之后执行）。
    /// </summary>
    /// <param name="owner">末端协调执行帧所使用的所有者写入身份。</param>
    /// <param name="handler">边界末端协调回调委托。</param>
    public void RegisterBoundaryCoordination(OwnerId owner, BoundaryCoordinationHandler handler)
    {
        ThrowIfBuilt();
        ValidateOwner(owner);
        ArgumentNullException.ThrowIfNull(handler);

        _boundaryCoordinators.Add(new RegisteredBoundaryCoordinator(owner, handler));
    }

    /// <summary>
    /// 注册一个用于检验整根最终一致性的纯只读约束验证器。
    /// </summary>
    /// <param name="name">约束名称，用于诊断报告。</param>
    /// <param name="validator">接收 <see cref="TransactionValidationView"/> 并验证不变式的纯验证委托。</param>
    public void RegisterConstraint(string name, Action<TransactionValidationView> validator)
    {
        ThrowIfBuilt();

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Constraint name must not be null or whitespace.", nameof(name));
        }

        ArgumentNullException.ThrowIfNull(validator);
        _constraints.Add(new FinalConstraintEntry(name, validator));
    }

    /// <summary>
    /// 冻结全部注册表、校验初始状态满足全部最终约束并构建可运行的 <see cref="KernelRuntime"/> 实例。
    /// </summary>
    /// <returns>初始化完成的唯一驱动运行实例。</returns>
    public KernelRuntime Build()
    {
        ThrowIfBuilt();
        _options.Validate();

        // 1. 先标记已构建，阻止任何后续回调或并发重入对本构建器执行追加注册。
        _built = true;

        var initialStore = _stateRegistry.FreezeAndCreateInitialStore();
        _transactionRegistry.Freeze();

        var initialRoot = new CommitRoot(
            _scope,
            _options.InitialInstant,
            Revision.Zero,
            initialStore,
            PendingWorkIndex.Empty(_scope),
            orderSequence: 0,
            sameInstantWorkCount: 0,
            lastCommitRecord: null);

        var constraintsSnapshot = _constraints.ToArray();

        // 2. 初始提交根必须满足全部已注册纯最终约束；否则在运行期启动前即失败，不放行非法初始世界。
        ValidateInitialRoot(initialRoot, constraintsSnapshot);

        return new KernelRuntime(
            _options,
            _scope,
            _transactionRegistry,
            _predictors.ToArray(),
            _evolvers.ToArray(),
            _boundaryCoordinators.ToArray(),
            constraintsSnapshot,
            initialRoot);
    }

    private static void ValidateInitialRoot(CommitRoot initialRoot, FinalConstraintEntry[] constraints)
    {
        if (constraints.Length == 0)
        {
            return;
        }

        string? violation = null;
        var threadId = Environment.CurrentManagedThreadId;

        var beforeView = new ScopedReadOnlyStateView(
            initialRoot.Scope,
            initialRoot.Now,
            initialRoot.Revision,
            initialRoot.State,
            reader: null,
            threadId,
            msg => violation ??= msg);

        var currentView = new ScopedReadOnlyStateView(
            initialRoot.Scope,
            initialRoot.Now,
            initialRoot.Revision,
            initialRoot.State,
            reader: null,
            threadId,
            msg => violation ??= msg);

        var validationView = new TransactionValidationView(
            beforeView,
            currentView,
            ImmutableSortedSet<StateKeyId>.Empty,
            initialRoot.Scope,
            msg => violation ??= msg);

        try
        {
            foreach (var constraint in constraints)
            {
                constraint.Validator(validationView);
                if (violation is not null)
                {
                    throw new InvalidOperationException(
                        $"Initial root constraint '{constraint.Name}' violated view rules: {violation}");
                }
            }
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            throw new InvalidOperationException(
                $"Initial root failed final constraint validation: {ex.Message}",
                ex);
        }
        finally
        {
            beforeView.Invalidate();
            currentView.Invalidate();
        }
    }

    private void ValidateOwner(OwnerId owner)
    {
        if (!owner.IsValid || !ReferenceEquals(owner.Scope, _scope))
        {
            throw new ArgumentException("Owner must be valid and issued by this runtime builder.", nameof(owner));
        }
    }

    private void ThrowIfBuilt()
    {
        if (_built)
        {
            throw new InvalidOperationException("KernelRuntimeBuilder can only be built once.");
        }
    }
}
