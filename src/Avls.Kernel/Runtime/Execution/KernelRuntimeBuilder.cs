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
        _stateRegistry = new StateRegistry(_scope, _options.MaxEncodedValueBytes);
        _transactionRegistry = new TransactionRegistry(_scope, _options.MaxEncodedValueBytes, _options.MaxInvokeDepth);
    }

    /// <summary>
    /// 获取当前构建器绑定的运行实例诊断标识。
    /// </summary>
    public RuntimeId RuntimeId => _options.RuntimeId;

    /// <summary>获取当前已注册的事务定义总数。</summary>
    public int TransactionDefinitionCount => _transactionRegistry.Count;

    /// <summary>获取当前已注册的只读查询定义总数。</summary>
    public int QueryDefinitionCount => _transactionRegistry.QueryCount;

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

    /// <summary>分配默认私有的状态槽，绑定写入前验证器。</summary>
    /// <param name="owner">本实例内唯一写入者。</param>
    /// <param name="name">所有者下唯一的槽名。</param>
    /// <param name="initialValue">不超过实例上限的不可变初值。</param>
    /// <param name="options">显式指定值验证器。</param>
    /// <returns>仅在本实例有效的访问句柄。</returns>
    public StateHandle RegisterState(OwnerId owner, SymbolName name, EncodedValue initialValue, StateRegistrationOptions options)
    {
        ThrowIfBuilt();
        ValidateOwner(owner);
        return _stateRegistry.Register(owner, name, initialValue, options);
    }

    /// <summary>冻结前显式增加一个读者，永远不改变写入者。</summary>
    /// <param name="handle">所属状态。</param>
    /// <param name="reader">同实例内获得读取权的所有者。</param>
    public void GrantRead(StateHandle handle, OwnerId reader)
    {
        ThrowIfBuilt();
        ValidateOwner(reader);
        _stateRegistry.GrantRead(handle, reader);
    }

    /// <summary>注册私有事务，可在冻结前额外配置公开性。</summary>
    /// <param name="owner">回调执行时使用的所有者身份。</param>
    /// <param name="ns">注册命名空间。</param>
    /// <param name="name">本地唯一名称。</param>
    /// <param name="handler">短时同步回调，须返回非空编码值。</param>
    /// <param name="permissions">合法的触发模式集合，公开声明不能扩大它。</param>
    /// <param name="options">绑定输入输出验证和执行策略。</param>
    /// <returns>本实例唯一的事务句柄。</returns>
    public TransactionHandle RegisterTransaction(OwnerId owner, NamespaceId ns, SymbolName name,
        TransactionHandler handler, TransactionPermissions permissions, TransactionRegistrationOptions options)
    {
        ThrowIfBuilt();
        ValidateOwner(owner);
        return _transactionRegistry.Register(owner, ns, name, handler, permissions, options);
    }

    /// <summary>为事务绑定公开属性，所有者自行调用也受动态谓词约束。</summary>
    /// <param name="handle">已注册的事务。</param>
    /// <param name="exposure">可见性与可用性声明。</param>
    public void Export(TransactionHandle handle, CapabilityExposure exposure)
    {
        ThrowIfBuilt();
        _transactionRegistry.Export(handle, exposure);
    }

    /// <summary>在冻结前为公开事务逐模式授权，授权不会沿调用链传递。</summary>
    /// <param name="handle">已声明公开的事务。</param>
    /// <param name="grantee">真实调用主体。</param>
    /// <param name="modes">与操作及触发权限匹配的模式。</param>
    public void GrantAccess(TransactionHandle handle, CallerPrincipal grantee, CapabilityAccessModes modes)
    {
        ThrowIfBuilt();
        _transactionRegistry.GrantAccess(handle, grantee, modes);
    }

    /// <summary>注册私有只读查询，可在冻结前额外配置公开性。</summary>
    /// <param name="owner">回调执行时使用的所有者身份。</param>
    /// <param name="ns">注册命名空间。</param>
    /// <param name="name">本地唯一名称。</param>
    /// <param name="handler">短时同步回调，须返回非空编码值。</param>
    /// <param name="options">绑定输入输出验证和执行策略。</param>
    /// <returns>本实例唯一的只读查询句柄。</returns>
    public QueryHandle RegisterQuery(OwnerId owner, NamespaceId ns, SymbolName name,
        QueryHandler handler, QueryRegistrationOptions options)
    {
        ThrowIfBuilt();
        ValidateOwner(owner);
        return _transactionRegistry.RegisterQuery(owner, ns, name, handler, options);
    }

    /// <summary>为只读查询绑定公开属性，所有者自行调用也受动态谓词约束。</summary>
    /// <param name="handle">已注册的只读查询。</param>
    /// <param name="exposure">可见性与可用性声明。</param>
    public void Export(QueryHandle handle, CapabilityExposure exposure)
    {
        ThrowIfBuilt();
        _transactionRegistry.Export(handle, exposure);
    }

    /// <summary>在冻结前为公开只读查询逐模式授权，授权不会沿调用链传递。</summary>
    /// <param name="handle">已声明公开的只读查询。</param>
    /// <param name="grantee">真实调用主体。</param>
    /// <param name="modes">与操作及触发权限匹配的模式。</param>
    public void GrantAccess(QueryHandle handle, CallerPrincipal grantee, CapabilityAccessModes modes)
    {
        ThrowIfBuilt();
        _transactionRegistry.GrantAccess(handle, grantee, modes);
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
    /// <param name="reader">插件约束必须指定读取者。可信装配层可省略以检查全局不变量。</param>
    public void RegisterConstraint(string name, Action<TransactionValidationView> validator, OwnerId? reader = null)
    {
        ThrowIfBuilt();

        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("Constraint name must not be null or whitespace.", nameof(name));
        }

        ArgumentNullException.ThrowIfNull(validator);
        if (reader.HasValue) ValidateOwner(reader.Value);
        _constraints.Add(new FinalConstraintEntry(name, validator, reader));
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
        try
        {
            foreach (var constraint in constraints)
            {
                constraint.Validate(initialRoot, initialRoot.State, initialRoot.Now, initialRoot.Revision,
                    ImmutableSortedSet<StateHandle>.Empty, message => violation ??= message);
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
        _scope.EnsureOutsideValidation();
        if (_built)
        {
            throw new InvalidOperationException("KernelRuntimeBuilder can only be built once.");
        }
    }
}
