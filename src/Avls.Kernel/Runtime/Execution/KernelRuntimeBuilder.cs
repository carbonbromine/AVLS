// ============================================================================
// 模块分层：K1 - Runtime.Execution（Avls.Kernel.Runtime.Execution）
// 文件职责：实现单次使用的装配期构建器 KernelRuntimeBuilder，负责注册 Owner、状态、
//           事务回调、预测器、区间演化、边界协调与纯最终约束，并在 Build() 时冻结注册表。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Scheduling;

namespace Avls.Kernel.Runtime.Execution;

/// <summary>
/// 装配期单次使用的运行时构建器，负责在启动阶段注册全部内核定义并在 <see cref="Build"/> 时验证冻结。
/// </summary>
public sealed class KernelRuntimeBuilder
{
    private readonly KernelRuntimeOptions _options;
    private readonly RuntimeScopeToken _scope;
    private readonly StateRegistry _stateRegistry;
    private readonly TransactionRegistry _transactionRegistry;
    private readonly HashSet<(NamespaceId Namespace, SymbolName Name)> _ownerKeys = [];
    private readonly List<RegisteredPredictor> _predictors = [];
    private readonly List<RegisteredEvolver> _evolvers = [];
    private readonly List<RegisteredBoundaryCoordinator> _boundaryCoordinators = [];
    private readonly List<FinalConstraintEntry> _constraints = [];
    private long _nextOwnerToken;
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

    /// <summary>
    /// 注册并签发一个新的领域权威身份 <see cref="OwnerId"/>（合并状态所有者与事务调用身份）。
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
    /// 注册一个受隔离保护的强类型权威状态槽位及初值。
    /// </summary>
    /// <typeparam name="T">状态槽位类型，必须经深度不可变白名单验证或提供显式 <paramref name="codec"/>。</typeparam>
    /// <param name="owner">拥有该状态唯一写入权限的所有者。</param>
    /// <param name="name">状态在所属所有者下的唯一符号名称。</param>
    /// <param name="initialValue">初始状态值，在注册时即刻校验并冻结隔离。</param>
    /// <param name="codec">可选的显式编解码隔离器。</param>
    /// <param name="allowNull">是否允许槽位写入与读取 <see langword="null"/>（默认 <see langword="false"/>）。</param>
    /// <param name="allowedReaders">
    /// 可选的读取白名单所有者集合；为 <see langword="null"/> 时允许同运行实例内全部有效所有者读取；
    /// 非空时，所有参与者须同属本运行实例且所属 <paramref name="owner"/> 始终隐式包含在内。
    /// </param>
    /// <returns>绑定到本运行实例与所有者的强类型 <see cref="StateKey{T}"/>。</returns>
    /// <exception cref="InvalidOperationException">当已冻结、槽位重名、类型不安全或初值冻结失败时抛出。</exception>
    /// <exception cref="ArgumentException">当所有者、名称或白名单读者非法或跨实例时抛出。</exception>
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
    /// 注册一个带返回值的同步事务处理函数。
    /// </summary>
    /// <typeparam name="TArgs">输入参数类型。</typeparam>
    /// <typeparam name="TResult">返回值类型。</typeparam>
    /// <param name="owner">拥有该事务调用帧权限的所有者身份。</param>
    /// <param name="ns">事务命名空间。</param>
    /// <param name="name">事务名称。</param>
    /// <param name="handler">短时同步执行回调。</param>
    /// <param name="permissions">允许触发该事务的入口权限标志（默认全部允许）。</param>
    /// <param name="defaultRejectionPolicy">默认显式业务拒绝策略（默认 <see cref="RejectionPolicy.MustSucceed"/>）。</param>
    /// <param name="argsCodec">可选的入参显式隔离编解码器。</param>
    /// <param name="resultCodec">可选的返回值显式隔离编解码器。</param>
    /// <returns>绑定到本运行实例的强类型事务句柄。</returns>
    /// <exception cref="InvalidOperationException">当已冻结、事务重名或入参/返回值类型未通过安全检查时抛出。</exception>
    /// <exception cref="ArgumentException">当身份或符号未初始化或跨实例时抛出。</exception>
    /// <exception cref="ArgumentNullException">当 <paramref name="handler"/> 为 <see langword="null"/> 时抛出。</exception>
    public TransactionHandle<TArgs, TResult> RegisterTransaction<TArgs, TResult>(
        OwnerId owner,
        NamespaceId ns,
        SymbolName name,
        Func<TransactionContext, TArgs, TResult> handler,
        TransactionPermissions permissions = TransactionPermissions.All,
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
    /// 注册一个无额外业务返回载荷（返回 <see cref="Unit"/>）的同步事务处理函数。
    /// </summary>
    /// <typeparam name="TArgs">输入参数类型。</typeparam>
    /// <param name="owner">拥有该事务调用帧权限的所有者身份。</param>
    /// <param name="ns">事务命名空间。</param>
    /// <param name="name">事务名称。</param>
    /// <param name="handler">短时同步执行回调。</param>
    /// <param name="permissions">允许触发该事务的入口权限标志（默认全部允许）。</param>
    /// <param name="defaultRejectionPolicy">默认显式业务拒绝策略（默认 <see cref="RejectionPolicy.MustSucceed"/>）。</param>
    /// <param name="argsCodec">可选的入参显式隔离编解码器。</param>
    /// <returns>返回值为 <see cref="Unit"/> 的强类型事务句柄。</returns>
    /// <exception cref="InvalidOperationException">当已冻结、事务重名或入参类型未通过安全检查时抛出。</exception>
    /// <exception cref="ArgumentException">当身份或符号未初始化或跨实例时抛出。</exception>
    /// <exception cref="ArgumentNullException">当 <paramref name="handler"/> 为 <see langword="null"/> 时抛出。</exception>
    public TransactionHandle<TArgs, Unit> RegisterTransaction<TArgs>(
        OwnerId owner,
        NamespaceId ns,
        SymbolName name,
        Action<TransactionContext, TArgs> handler,
        TransactionPermissions permissions = TransactionPermissions.All,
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
    /// 注册一个绑定到指定所有者的纯边界预测函数。
    /// </summary>
    /// <param name="owner">预测函数执行时使用的只读授权所有者身份。</param>
    /// <param name="predictor">纯只读边界预测委托。</param>
    /// <exception cref="InvalidOperationException">当构建器已完成构建时抛出。</exception>
    /// <exception cref="ArgumentException">当 <paramref name="owner"/> 无效或属于其他运行实例时抛出。</exception>
    /// <exception cref="ArgumentNullException">当 <paramref name="predictor"/> 为 <see langword="null"/> 时抛出。</exception>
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
    /// <exception cref="InvalidOperationException">当构建器已完成构建时抛出。</exception>
    /// <exception cref="ArgumentException">当 <paramref name="owner"/> 无效或属于其他运行实例时抛出。</exception>
    /// <exception cref="ArgumentNullException">当 <paramref name="handler"/> 为 <see langword="null"/> 时抛出。</exception>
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
    /// <exception cref="InvalidOperationException">当构建器已完成构建时抛出。</exception>
    /// <exception cref="ArgumentException">当 <paramref name="owner"/> 无效或属于其他运行实例时抛出。</exception>
    /// <exception cref="ArgumentNullException">当 <paramref name="handler"/> 为 <see langword="null"/> 时抛出。</exception>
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
    /// <exception cref="InvalidOperationException">当构建器已完成构建时抛出。</exception>
    /// <exception cref="ArgumentException">当 <paramref name="name"/> 为空或空白时抛出。</exception>
    /// <exception cref="ArgumentNullException">当 <paramref name="validator"/> 为 <see langword="null"/> 时抛出。</exception>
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
    /// <exception cref="InvalidOperationException">当本构建器已被构建过，或初始根未能通过全部最终约束时抛出。</exception>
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
