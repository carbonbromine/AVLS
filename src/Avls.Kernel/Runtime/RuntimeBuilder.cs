// ============================================================================
// 模块分层：Layer 1 - Runtime Coordination（Avls.Kernel.Runtime）
// 文件职责：提供最小可信静态装配入口 RuntimeBuilder，用于在运行开始前注册所有者、
//           参与者、双路径类型化状态、五类消息契约、R06 状态变化规则、全局最终约束、
//           固定采样网格、预测提供者、区间演化器与选择性边界协调器，并在 Build() 时冻结配置。
//           本文件不实现 DI 容器、自动插件发现、热插拔或完整 L3 Hosting。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Messaging;
using Avls.Kernel.Primitives;
using Avls.Kernel.Scheduling;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Runtime;

/// <summary>
/// 最小可信静态运行时装配器，用于构建并冻结单个独立的 <see cref="KernelRuntime"/> 实例。
/// </summary>
/// <remarks>
/// <para>
/// 每个 <see cref="RuntimeBuilder"/> 绑定独立的不可伪造 <see cref="RuntimeScopeToken"/>；
/// 调用 <see cref="Build"/> 后装配器永久冻结，不能再次注册或重复构建第二个实例。
/// 所有者（<see cref="OwnerId"/>）与写入参与者（<see cref="ParticipantId"/>）满足严格“一所有者一权威写者”约束，
/// 单个参与者可独占拥有多个所有者，但两个不同参与者不得共享同一所有者的写入权。
/// </para>
/// <para>
/// <see cref="Build"/> 返回前会无条件对初始状态运行全部已注册全局最终约束（见指导 §5.3）。
/// </para>
/// </remarks>
public sealed class RuntimeBuilder
{
    private readonly RuntimeOptions _options;
    private readonly RuntimeScopeToken _scope;

    private readonly List<OwnerId> _owners = [];
    private readonly List<ParticipantId> _participants = [];
    private readonly Dictionary<OwnerId, ParticipantId> _ownerWriters = [];
    private readonly List<StateSlotDescriptor> _stateSlots = [];
    private readonly HashSet<(long OwnerToken, string Name)> _stateNames = [];
    private readonly Dictionary<int, StateCell> _initialCells = [];

    private readonly List<QueryRegistration> _queries = [];
    private readonly HashSet<(string Ns, string Name)> _queryNames = [];

    private readonly List<CommandRegistration> _commands = [];
    private readonly HashSet<(string Ns, string Name)> _commandNames = [];

    private readonly List<ParticipantOperationRegistration> _participantOps = [];
    private readonly HashSet<(string Ns, string Name)> _participantOpNames = [];

    private readonly List<FactRegistration> _facts = [];
    private readonly HashSet<(string Ns, string Name)> _factNames = [];

    private readonly List<StateChangeRuleEntry> _stateChangeRules = [];
    private readonly HashSet<string> _stateChangeRuleNames = new(StringComparer.Ordinal);

    private readonly List<FinalConstraintEntry> _finalConstraints = [];
    private readonly HashSet<string> _finalConstraintNames = new(StringComparer.Ordinal);

    private readonly List<FixedSamplingGridEntry> _grids = [];
    private readonly List<PredictionProviderEntry> _predictions = [];
    private readonly HashSet<(BoundarySourceKind Kind, string Ns, string Name)> _boundarySourceNames = [];
    private int _nextBoundarySourceIndex;

    private readonly List<IntervalEvolverEntry> _evolvers = [];
    private readonly List<BoundaryCoordinatorEntry> _coordinators = [];

    private bool _built;

    /// <summary>
    /// 使用可选运行配置初始化新的静态装配器。
    /// </summary>
    /// <param name="options">运行配置与预算上限；为 <see langword="null"/> 时使用全部默认值。</param>
    /// <exception cref="ArgumentException">当显式传入的 <see cref="RuntimeOptions.RuntimeId"/> 无效时抛出。</exception>
    /// <exception cref="ArgumentOutOfRangeException">当任一预算配置非法时抛出。</exception>
    public RuntimeBuilder(RuntimeOptions? options = null)
    {
        _options = options is null ? new RuntimeOptions() : options with { };
        _options.Validate();

        var runtimeId = _options.RuntimeId ?? new RuntimeId(Guid.NewGuid());
        _scope = new RuntimeScopeToken(runtimeId);
    }

    /// <summary>获取即将构建的运行实例稳定诊断标识。</summary>
    public RuntimeId RuntimeId => _scope.Id;

    /// <summary>
    /// 注册一个新的可执行参与者身份句柄。允许同一命名空间甚至相同符号名注册多个独立实例（各自拥有唯一正整数令牌）。
    /// </summary>
    /// <param name="ns">有效的命名空间名称（仅作分组标识，不授予权限）。</param>
    /// <param name="name">有效的局部符号名。</param>
    /// <returns>绑定到本运行实例的不可伪造 <see cref="ParticipantId"/>。</returns>
    /// <exception cref="InvalidOperationException">当装配器已冻结时抛出。</exception>
    /// <exception cref="ArgumentException">当 <paramref name="ns"/> 或 <paramref name="name"/> 未初始化时抛出。</exception>
    public ParticipantId RegisterParticipant(NamespaceId ns, SymbolName name)
    {
        EnsureNotBuilt();
        EnsureValidName(ns, nameof(ns));
        EnsureValidName(name, nameof(name));

        var token = checked(_participants.Count + 1L);
        var id = new ParticipantId(_scope, token, ns, name);
        _participants.Add(id);
        return id;
    }

    /// <summary>
    /// 注册一个新的独立状态所有者范围，并将其独占写入权绑定到唯一的 <paramref name="authoritativeWriter"/>。
    /// </summary>
    /// <param name="ns">有效的命名空间名称（允许同命名空间注册多个不同所有者实例）。</param>
    /// <param name="name">有效的局部符号名（允许不同实例同名，互不覆盖）。</param>
    /// <param name="authoritativeWriter">拥有该所有者写入权的唯一参与者句柄。</param>
    /// <returns>绑定到本运行实例的不可伪造 <see cref="OwnerId"/>。</returns>
    /// <exception cref="InvalidOperationException">当装配器已冻结或参与者无效/跨实例时抛出。</exception>
    /// <exception cref="ArgumentException">当名称未初始化时抛出。</exception>
    public OwnerId RegisterOwner(NamespaceId ns, SymbolName name, ParticipantId authoritativeWriter)
    {
        EnsureNotBuilt();
        EnsureValidName(ns, nameof(ns));
        EnsureValidName(name, nameof(name));
        EnsureOwnedParticipant(authoritativeWriter, nameof(authoritativeWriter));

        var token = checked(_owners.Count + 1L);
        var owner = new OwnerId(_scope, token, ns, name);
        _owners.Add(owner);
        _ownerWriters.Add(owner, authoritativeWriter);
        return owner;
    }

    /// <summary>
    /// 注册采用 <see cref="ValueStorageMode.Direct"/> 直接值路径的强类型状态项并赋初值（R07）。
    /// </summary>
    /// <typeparam name="T">必须通过 <see cref="DirectValueSafety.EnsureDeeplyImmutable"/> 保守证明深度不可变的类型。</typeparam>
    /// <param name="owner">归属的有效所有者句柄。</param>
    /// <param name="name">在该所有者范围内唯一的符号名。</param>
    /// <param name="initialValue">初始状态值；当 <paramref name="allowNull"/> 为 <see langword="false"/> 时禁止为 <see langword="null"/>。</param>
    /// <param name="allowNull">是否显式允许存储 <see langword="null"/>（默认 <see langword="false"/>）。</param>
    /// <param name="allowedReaders">可选显式读取白名单；为 <see langword="null"/> 时允许同实例全部可信参与者只读访问。</param>
    /// <returns>绑定到本实例的强类型 <see cref="StateKey{T}"/>。</returns>
    public StateKey<T> RegisterDirectState<T>(
        OwnerId owner,
        SymbolName name,
        T initialValue,
        bool allowNull = false,
        IEnumerable<ParticipantId>? allowedReaders = null)
    {
        var isolation = ValueSlotIsolation<T>.CreateDirect(allowNull);
        return RegisterStateCore(owner, name, isolation, hasInitialValue: true, initialValue, allowedReaders);
    }

    /// <summary>
    /// 注册采用 <see cref="ValueStorageMode.Direct"/> 直接值路径、初始为空缺（未赋值）的强类型状态项。
    /// </summary>
    /// <typeparam name="T">经证明深度不可变的状态类型。</typeparam>
    /// <param name="owner">归属的有效所有者句柄。</param>
    /// <param name="name">在该所有者范围内唯一的符号名。</param>
    /// <param name="allowNull">是否显式允许后续写入 <see langword="null"/>（默认 <see langword="false"/>）。</param>
    /// <param name="allowedReaders">可选显式读取白名单。</param>
    /// <returns>绑定到本实例的强类型 <see cref="StateKey{T}"/>。</returns>
    public StateKey<T> RegisterUninitializedDirectState<T>(
        OwnerId owner,
        SymbolName name,
        bool allowNull = false,
        IEnumerable<ParticipantId>? allowedReaders = null)
    {
        var isolation = ValueSlotIsolation<T>.CreateDirect(allowNull);
        return RegisterStateCore(owner, name, isolation, hasInitialValue: false, default!, allowedReaders);
    }

    /// <summary>
    /// 注册采用 <see cref="ValueStorageMode.Codec"/> 独占字节编解码隔离路径的强类型状态项并赋初值（R07）。
    /// </summary>
    /// <typeparam name="T">由 <paramref name="codec"/> 负责深度隔离的状态或聚合类型。</typeparam>
    /// <param name="owner">归属的有效所有者句柄。</param>
    /// <param name="name">在该所有者范围内唯一的符号名。</param>
    /// <param name="codec">绑定的可信纯编解码器。</param>
    /// <param name="initialValue">初始状态值（立即冻结，后续修改原对象不会影响初态）。</param>
    /// <param name="allowNull">是否显式允许存储 <see langword="null"/>（默认 <see langword="false"/>）。</param>
    /// <param name="allowedReaders">可选显式读取白名单。</param>
    /// <returns>绑定到本实例的强类型 <see cref="StateKey{T}"/>。</returns>
    public StateKey<T> RegisterCodecState<T>(
        OwnerId owner,
        SymbolName name,
        IValueCodec<T> codec,
        T initialValue,
        bool allowNull = false,
        IEnumerable<ParticipantId>? allowedReaders = null)
    {
        var isolation = ValueSlotIsolation<T>.CreateCodec(codec, allowNull);
        return RegisterStateCore(owner, name, isolation, hasInitialValue: true, initialValue, allowedReaders);
    }

    /// <summary>
    /// 注册采用 <see cref="ValueStorageMode.Codec"/> 隔离路径、初始未赋值的强类型状态项。
    /// </summary>
    /// <typeparam name="T">受隔离的状态或聚合类型。</typeparam>
    /// <param name="owner">归属的有效所有者句柄。</param>
    /// <param name="name">在该所有者范围内唯一的符号名。</param>
    /// <param name="codec">绑定的可信纯编解码器。</param>
    /// <param name="allowNull">是否显式允许后续写入 <see langword="null"/>（默认 <see langword="false"/>）。</param>
    /// <param name="allowedReaders">可选显式读取白名单。</param>
    /// <returns>绑定到本实例的强类型 <see cref="StateKey{T}"/>。</returns>
    public StateKey<T> RegisterUninitializedCodecState<T>(
        OwnerId owner,
        SymbolName name,
        IValueCodec<T> codec,
        bool allowNull = false,
        IEnumerable<ParticipantId>? allowedReaders = null)
    {
        var isolation = ValueSlotIsolation<T>.CreateCodec(codec, allowNull);
        return RegisterStateCore(owner, name, isolation, hasInitialValue: false, default!, allowedReaders);
    }

    /// <summary>
    /// 注册只读查询处理器（支持外部并发查询与事务内 <c>QueryBefore</c>/<c>QueryCurrent</c>）。
    /// </summary>
    /// <typeparam name="TRequest">请求类型（无 codec 时须通过 Direct 不可变证明）。</typeparam>
    /// <typeparam name="TResult">结果类型（无 codec 时须通过 Direct 不可变证明）。</typeparam>
    /// <param name="ns">查询所属命名空间。</param>
    /// <param name="name">在命名空间内唯一的查询符号名。</param>
    /// <param name="handler">纯只读查询处理委托。</param>
    /// <param name="requestCodec">可选请求隔离编解码器。</param>
    /// <param name="resultCodec">可选结果隔离编解码器。</param>
    /// <returns>绑定到本实例的强类型 <see cref="QueryKey{TRequest, TResult}"/>。</returns>
    public QueryKey<TRequest, TResult> RegisterQuery<TRequest, TResult>(
        NamespaceId ns,
        SymbolName name,
        QueryHandler<TRequest, TResult> handler,
        IValueCodec<TRequest>? requestCodec = null,
        IValueCodec<TResult>? resultCodec = null)
    {
        EnsureNotBuilt();
        EnsureValidName(ns, nameof(ns));
        EnsureValidName(name, nameof(name));
        ArgumentNullException.ThrowIfNull(handler);

        if (!_queryNames.Add((ns.Value, name.Value)))
        {
            throw new InvalidOperationException($"Duplicate query registration: '{ns}/{name}'.");
        }

        var reqIso = CreateIsolation(requestCodec);
        var resIso = CreateIsolation(resultCodec);
        var index = _queries.Count;
        _queries.Add(QueryRegistration.Create(index, ns, name, reqIso, resIso, handler));
        return new QueryKey<TRequest, TResult>(_scope, index, ns, name, reqIso, resIso);
    }

    /// <summary>
    /// 注册命令处理器（支持外部接纳提交、事务内延迟安排 <c>Defer</c> 与 R06 状态变化路由目标）。
    /// </summary>
    /// <typeparam name="TPayload">命令载荷类型（无 codec 时须通过 Direct 不可变证明）。</typeparam>
    /// <param name="ns">命令所属命名空间。</param>
    /// <param name="name">在命名空间内唯一的命令符号名。</param>
    /// <param name="targetParticipant">负责执行该命令的目标参与者句柄。</param>
    /// <param name="handler">短时同步命令处理委托。</param>
    /// <param name="payloadCodec">可选载荷隔离编解码器。</param>
    /// <param name="allowExternalSubmission">是否允许外部调用方通过 <see cref="KernelRuntime.SubmitCommand{TPayload}"/> 提交（默认 <see langword="true"/>）。</param>
    /// <param name="allowedDeferredCallers">允许在事务内 <c>Defer</c> 该命令的参与者白名单；为 <see langword="null"/> 时默认禁止未显式授权的内部 <c>Defer</c>（除非 <paramref name="allowAllParticipantsToDefer"/> 为 <see langword="true"/>）。</param>
    /// <param name="allowAllParticipantsToDefer">是否允许同实例内全部参与者 <c>Defer</c> 该命令（默认 <see langword="false"/>）。</param>
    /// <param name="defaultRejectionDisposition">正常拒绝时的默认工作处置策略（默认 <see cref="CommandRejectionDisposition.BlockForRecovery"/>）。</param>
    /// <param name="allowManualExecutionWhenBlocked">是否允许运行时处于阻塞状态时经人工显式单步执行以修复权威状态（默认 <see langword="false"/>）。</param>
    /// <returns>绑定到本实例的强类型 <see cref="CommandKey{TPayload}"/>。</returns>
    public CommandKey<TPayload> RegisterCommand<TPayload>(
        NamespaceId ns,
        SymbolName name,
        ParticipantId targetParticipant,
        CommandHandler<TPayload> handler,
        IValueCodec<TPayload>? payloadCodec = null,
        bool allowExternalSubmission = true,
        IEnumerable<ParticipantId>? allowedDeferredCallers = null,
        bool allowAllParticipantsToDefer = false,
        CommandRejectionDisposition defaultRejectionDisposition = CommandRejectionDisposition.BlockForRecovery,
        bool allowManualExecutionWhenBlocked = false)
    {
        EnsureNotBuilt();
        EnsureValidName(ns, nameof(ns));
        EnsureValidName(name, nameof(name));
        EnsureOwnedParticipant(targetParticipant, nameof(targetParticipant));
        ArgumentNullException.ThrowIfNull(handler);

        if (!_commandNames.Add((ns.Value, name.Value)))
        {
            throw new InvalidOperationException($"Duplicate command registration: '{ns}/{name}'.");
        }

        var callers = BuildParticipantSet(allowedDeferredCallers, nameof(allowedDeferredCallers));
        var payloadIso = CreateIsolation(payloadCodec);
        var index = _commands.Count;
        var token = new OperationToken(_scope, index, ns, name, targetParticipant);

        _commands.Add(CommandRegistration.Create(
            token,
            payloadIso,
            allowExternalSubmission,
            callers,
            allowAllParticipantsToDefer,
            defaultRejectionDisposition,
            allowManualExecutionWhenBlocked,
            handler));

        return new CommandKey<TPayload>(
            _scope,
            token,
            payloadIso,
            allowExternalSubmission,
            defaultRejectionDisposition,
            allowManualExecutionWhenBlocked);
    }

    /// <summary>
    /// 注册事务内同步参与者操作，支持强类型隔离请求与返回值及正常拒绝原因（对应 R04）。
    /// </summary>
    /// <typeparam name="TRequest">请求类型（无 codec 时须通过 Direct 证明）。</typeparam>
    /// <typeparam name="TResult">暂存结果类型（无 codec 时须通过 Direct 证明）。</typeparam>
    /// <param name="ns">操作所属命名空间。</param>
    /// <param name="name">在命名空间内唯一的操作符号名。</param>
    /// <param name="targetParticipant">执行该操作的目标参与者句柄。</param>
    /// <param name="handler">短时同步参与者处理委托。</param>
    /// <param name="allowedCallers">获授权同步调用该操作的调用方参与者白名单。</param>
    /// <param name="allowAllParticipants">是否允许同实例内全部参与者调用（默认 <see langword="false"/>）。</param>
    /// <param name="requestCodec">可选请求隔离编解码器。</param>
    /// <param name="resultCodec">可选结果隔离编解码器。</param>
    /// <returns>绑定到本实例的强类型 <see cref="ParticipantOperation{TRequest, TResult}"/>。</returns>
    public ParticipantOperation<TRequest, TResult> RegisterParticipantOperation<TRequest, TResult>(
        NamespaceId ns,
        SymbolName name,
        ParticipantId targetParticipant,
        ParticipantHandler<TRequest, TResult> handler,
        IEnumerable<ParticipantId>? allowedCallers = null,
        bool allowAllParticipants = false,
        IValueCodec<TRequest>? requestCodec = null,
        IValueCodec<TResult>? resultCodec = null)
    {
        EnsureNotBuilt();
        EnsureValidName(ns, nameof(ns));
        EnsureValidName(name, nameof(name));
        EnsureOwnedParticipant(targetParticipant, nameof(targetParticipant));
        ArgumentNullException.ThrowIfNull(handler);

        if (!_participantOpNames.Add((ns.Value, name.Value)))
        {
            throw new InvalidOperationException($"Duplicate participant operation registration: '{ns}/{name}'.");
        }

        var callers = BuildParticipantSet(allowedCallers, nameof(allowedCallers));
        var reqIso = CreateIsolation(requestCodec);
        var resIso = CreateIsolation(resultCodec);
        var index = _participantOps.Count;
        var token = new OperationToken(_scope, index, ns, name, targetParticipant);

        _participantOps.Add(ParticipantOperationRegistration.Create(
            token,
            reqIso,
            resIso,
            callers,
            allowAllParticipants,
            handler));

        return new ParticipantOperation<TRequest, TResult>(_scope, token, reqIso, resIso, resultCodec);
    }

    /// <summary>
    /// 注册提交内事实记录键，并绑定唯一授权签发参与者（对应 R10）。
    /// </summary>
    /// <typeparam name="TPayload">事实载荷类型（无 codec 时须通过 Direct 证明）。</typeparam>
    /// <param name="ns">事实所属命名空间。</param>
    /// <param name="name">在命名空间内唯一的事实符号名。</param>
    /// <param name="issuer">唯一获授权签发该事实的参与者句柄。</param>
    /// <param name="payloadCodec">可选载荷隔离编解码器。</param>
    /// <returns>绑定到本实例的强类型 <see cref="FactKey{TPayload}"/>。</returns>
    public FactKey<TPayload> RegisterFact<TPayload>(
        NamespaceId ns,
        SymbolName name,
        ParticipantId issuer,
        IValueCodec<TPayload>? payloadCodec = null)
    {
        EnsureNotBuilt();
        EnsureValidName(ns, nameof(ns));
        EnsureValidName(name, nameof(name));
        EnsureOwnedParticipant(issuer, nameof(issuer));

        if (!_factNames.Add((ns.Value, name.Value)))
        {
            throw new InvalidOperationException($"Duplicate fact key registration: '{ns}/{name}'.");
        }

        var iso = CreateIsolation(payloadCodec);
        var index = _facts.Count;
        _facts.Add(new FactRegistration(index, ns, name, issuer, iso));
        return new FactKey<TPayload>(_scope, index, ns, name, issuer, iso);
    }

    /// <summary>
    /// 注册静态选择性状态变化路由规则（对应 R06）：当最终提交显式写入任一受关注状态键时，
    /// 合并为单次求值并在同一事务草稿内原子派生同刻下一微步后续命令。
    /// </summary>
    /// <typeparam name="TPayload">目标命令载荷类型。</typeparam>
    /// <param name="name">运行实例内唯一的规则符号名。</param>
    /// <param name="watchedStates">非空的受关注状态键标识集合（全部须属于本实例）。</param>
    /// <param name="targetCommand">目标已注册命令键。</param>
    /// <param name="payloadFactory">纯只读筛选与载荷生成委托；返回 <see langword="false"/> 时本次提交不派生工作。</param>
    /// <param name="order">确定性求值顺序（升序执行，默认 0；同序按注册顺序）。</param>
    /// <returns>已注册的规则标识 <see cref="StateChangeRuleId"/>。</returns>
    public StateChangeRuleId RegisterStateChangeRule<TPayload>(
        SymbolName name,
        IEnumerable<StateKeyId> watchedStates,
        CommandKey<TPayload> targetCommand,
        StateChangePayloadFactory<TPayload> payloadFactory,
        int order = 0)
    {
        EnsureNotBuilt();
        EnsureValidName(name, nameof(name));
        ArgumentNullException.ThrowIfNull(watchedStates);
        ArgumentNullException.ThrowIfNull(payloadFactory);

        if (!_stateChangeRuleNames.Add(name.Value))
        {
            throw new InvalidOperationException($"Duplicate state-change rule registration: '{name}'.");
        }

        if (!targetCommand.BelongsTo(_scope))
        {
            throw new InvalidOperationException($"Target command '{targetCommand}' is invalid or belongs to another runtime.");
        }

        var slotsBuilder = ImmutableSortedSet.CreateBuilder<int>();
        foreach (var stateId in watchedStates)
        {
            if (!stateId.BelongsTo(_scope) || (uint)stateId.SlotIndex >= (uint)_stateSlots.Count)
            {
                throw new InvalidOperationException($"Watched state key '{stateId}' is invalid or belongs to another runtime.");
            }

            slotsBuilder.Add(stateId.SlotIndex);
        }

        var slots = slotsBuilder.ToImmutable();
        if (slots.IsEmpty)
        {
            throw new ArgumentException("State-change rule must watch at least one StateKeyId.", nameof(watchedStates));
        }

        var id = new StateChangeRuleId(_stateChangeRules.Count, name, order);
        _stateChangeRules.Add(StateChangeRuleEntry.Create(id, slots, targetCommand, payloadFactory));
        return id;
    }

    /// <summary>
    /// 注册全局最终约束函数（初始化与每次顶层提交前无条件按确定性顺序执行，对应 R03）。
    /// </summary>
    /// <param name="name">运行实例内唯一的约束符号名。</param>
    /// <param name="handler">纯只读、短时约束委托。</param>
    /// <param name="order">显式校验顺序（升序执行，默认 0；同序按注册顺序）。</param>
    public void RegisterFinalConstraint(SymbolName name, FinalConstraintHandler handler, int order = 0)
    {
        EnsureNotBuilt();
        EnsureValidName(name, nameof(name));
        ArgumentNullException.ThrowIfNull(handler);

        if (!_finalConstraintNames.Add(name.Value))
        {
            throw new InvalidOperationException($"Duplicate final constraint registration: '{name}'.");
        }

        _finalConstraints.Add(new FinalConstraintEntry(order, _finalConstraints.Count, name, handler));
    }

    /// <summary>
    /// 注册锚定固定逻辑时间原点的采样网格（不随 <c>AdvanceTo</c> 分段调用重新起算，对应 §7.3–7.5）。
    /// </summary>
    /// <param name="ns">网格所属命名空间。</param>
    /// <param name="name">网格符号名（在同类边界源与命名空间内唯一）。</param>
    /// <param name="anchor">固定时间原点坐标。</param>
    /// <param name="interval">严格为正的采样步长。</param>
    /// <returns>可用于 <see cref="BoundaryTrigger.OnSources"/> 选择性绑定的 <see cref="BoundarySourceId"/>。</returns>
    public BoundarySourceId RegisterFixedGrid(NamespaceId ns, SymbolName name, LogicalInstant anchor, TimeSpan interval)
    {
        EnsureNotBuilt();
        EnsureValidName(ns, nameof(ns));
        EnsureValidName(name, nameof(name));
        if (interval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(interval), interval, "Sampling grid interval must be strictly positive.");
        }

        if (!_boundarySourceNames.Add((BoundarySourceKind.SamplingGrid, ns.Value, name.Value)))
        {
            throw new InvalidOperationException($"Duplicate fixed sampling grid registration: '{ns}/{name}'.");
        }

        var id = new BoundarySourceId(_scope, _nextBoundarySourceIndex++, BoundarySourceKind.SamplingGrid, ns, name);
        _grids.Add(new FixedSamplingGridEntry(id, anchor, interval));
        return id;
    }

    /// <summary>
    /// 注册纯只读边界预测提供者（对应 §7.2 与 R05）。
    /// </summary>
    /// <param name="ns">预测源所属命名空间。</param>
    /// <param name="name">预测源符号名。</param>
    /// <param name="provider">纯只读预测委托，须返回 <see langword="null"/> 或满足 <c>now &lt; t &lt;= horizon</c> 的时刻。</param>
    /// <param name="order">显式求值顺序（升序，默认 0）。</param>
    /// <returns>可用于 <see cref="BoundaryTrigger.OnSources"/> 精确绑定的 <see cref="BoundarySourceId"/>。</returns>
    public BoundarySourceId RegisterPredictionProvider(
        NamespaceId ns,
        SymbolName name,
        BoundaryPredictionProvider provider,
        int order = 0)
    {
        EnsureNotBuilt();
        EnsureValidName(ns, nameof(ns));
        EnsureValidName(name, nameof(name));
        ArgumentNullException.ThrowIfNull(provider);

        if (!_boundarySourceNames.Add((BoundarySourceKind.Prediction, ns.Value, name.Value)))
        {
            throw new InvalidOperationException($"Duplicate prediction provider registration: '{ns}/{name}'.");
        }

        var id = new BoundarySourceId(_scope, _nextBoundarySourceIndex++, BoundarySourceKind.Prediction, ns, name);
        _predictions.Add(new PredictionProviderEntry(id, order, _predictions.Count, provider));
        return id;
    }

    /// <summary>
    /// 注册区间权威演化处理器（每次正时长区间推进均按确定顺序执行，从 <c>Before</c> 计算变化）。
    /// </summary>
    /// <param name="name">演化器诊断符号名。</param>
    /// <param name="participant">绑定执行的参与者身份句柄。</param>
    /// <param name="handler">短时同步演化委托。</param>
    /// <param name="order">显式阶段顺序（升序执行，默认 0）。</param>
    public void RegisterIntervalEvolver(
        SymbolName name,
        ParticipantId participant,
        IntervalEvolutionHandler handler,
        int order = 0)
    {
        EnsureNotBuilt();
        EnsureValidName(name, nameof(name));
        EnsureOwnedParticipant(participant, nameof(participant));
        ArgumentNullException.ThrowIfNull(handler);

        _evolvers.Add(new IntervalEvolverEntry(order, _evolvers.Count, name, participant, handler));
    }

    /// <summary>
    /// 注册选择性边界协调器（对应 R05）：仅当边界满足 <paramref name="trigger"/> 时才实际派发调用。
    /// </summary>
    /// <param name="name">协调器诊断符号名。</param>
    /// <param name="participant">绑定执行的参与者身份句柄。</param>
    /// <param name="trigger">声明式边界来源触发过滤器。</param>
    /// <param name="handler">短时同步协调委托（在区间演化器之后、全局最终约束之前执行）。</param>
    /// <param name="order">显式阶段顺序（升序执行，默认 0）。</param>
    public void RegisterBoundaryCoordinator(
        SymbolName name,
        ParticipantId participant,
        BoundaryTrigger trigger,
        BoundaryCoordinatorHandler handler,
        int order = 0)
    {
        EnsureNotBuilt();
        EnsureValidName(name, nameof(name));
        EnsureOwnedParticipant(participant, nameof(participant));
        ArgumentNullException.ThrowIfNull(trigger);
        ArgumentNullException.ThrowIfNull(handler);
        trigger.ValidateScope(_scope);

        _coordinators.Add(new BoundaryCoordinatorEntry(order, _coordinators.Count, name, participant, trigger, handler));
    }

    /// <summary>
    /// 冻结全部装配配置、对初始状态执行所有全局最终约束，并返回独立的 <see cref="KernelRuntime"/> 实例。
    /// </summary>
    /// <returns>就绪的 <see cref="KernelRuntime"/> 实例。</returns>
    /// <exception cref="InvalidOperationException">当装配器已调用过 <see cref="Build"/>，或初始状态违反任一全局最终约束时抛出。</exception>
    public KernelRuntime Build()
    {
        EnsureNotBuilt();
        _built = true;

        // 1. 冻结状态注册表与初始不可变状态存储。
        var registry = new StateRegistry(
            _scope,
            _stateSlots.ToImmutableArray(),
            _ownerWriters.ToImmutableDictionary());
        var initialState = new StateStore(registry, _initialCells.ToImmutableDictionary());

        // 2. 按 (Order, RegistrationIndex) 稳定排序全局最终约束，并在返回实例前强制验证初态合法性。
        var sortedConstraints = _finalConstraints
            .OrderBy(c => c.Order)
            .ThenBy(c => c.RegistrationIndex)
            .ToImmutableArray();

        var initialRevision = new Revision(_options.InitialRevisionSeed);
        var initialRoot = new CommitRoot(
            _scope,
            _options.InitialInstant,
            initialRevision,
            currentMicrostep: 0,
            sameInstantWorkCount: 0,
            lastOrderSequence: _options.InitialOrderSequenceSeed,
            initialState,
            PendingWorkIndex.Empty,
            ImmutableArray<CommittedFact>.Empty,
            lastCommit: null);

        TransactionSession.ValidateInitialState(initialRoot, sortedConstraints);

        // 3. 冻结消息路由器与边界规划器（零循环依赖）。
        var router = new MessageRouter(
            _scope,
            _queries.ToImmutableArray(),
            _commands.ToImmutableArray(),
            _participantOps.ToImmutableArray(),
            _facts.ToImmutableArray(),
            _stateChangeRules.ToImmutableArray());

        var planner = new BoundaryPlanner(
            _grids.ToImmutableArray(),
            _predictions.ToImmutableArray(),
            _evolvers.ToImmutableArray(),
            _coordinators.ToImmutableArray());

        return new KernelRuntime(_scope, _options, initialRoot, router, planner, sortedConstraints);
    }

    private StateKey<T> RegisterStateCore<T>(
        OwnerId owner,
        SymbolName name,
        ValueSlotIsolation<T> isolation,
        bool hasInitialValue,
        T initialValue,
        IEnumerable<ParticipantId>? allowedReaders)
    {
        EnsureNotBuilt();
        EnsureOwnedOwner(owner, nameof(owner));
        EnsureValidName(name, nameof(name));

        if (!_stateNames.Add((owner.Token, name.Value)))
        {
            throw new InvalidOperationException($"Duplicate state name '{name}' under owner '{owner}'.");
        }

        var readers = BuildParticipantSet(allowedReaders, nameof(allowedReaders));
        var slotIndex = _stateSlots.Count;
        var writer = _ownerWriters[owner];
        var keyId = new StateKeyId(_scope, slotIndex, owner, name, typeof(T), isolation.Mode);

        if (hasInitialValue)
        {
            var frozen = isolation.Freeze(initialValue);
            _initialCells[slotIndex] = new StateCell(frozen, new Revision(_options.InitialRevisionSeed), HasValue: true);
        }

        _stateSlots.Add(new StateSlotDescriptor(keyId, writer, isolation, readers));
        return new StateKey<T>(_scope, slotIndex, owner, name, isolation.Mode, isolation.AllowNull);
    }

    private static ValueSlotIsolation<T> CreateIsolation<T>(IValueCodec<T>? codec) =>
        codec is null
            ? ValueSlotIsolation<T>.CreateDirect(allowNull: false)
            : ValueSlotIsolation<T>.CreateCodec(codec, allowNull: false);

    private ImmutableHashSet<ParticipantId>? BuildParticipantSet(IEnumerable<ParticipantId>? participants, string paramName)
    {
        if (participants is null)
        {
            return null;
        }

        var builder = ImmutableHashSet.CreateBuilder<ParticipantId>();
        foreach (var p in participants)
        {
            EnsureOwnedParticipant(p, paramName);
            builder.Add(p);
        }

        return builder.ToImmutable();
    }

    private void EnsureNotBuilt()
    {
        if (_built)
        {
            throw new InvalidOperationException("RuntimeBuilder has already been built and frozen; further registrations are prohibited.");
        }
    }

    private void EnsureOwnedParticipant(ParticipantId participant, string paramName)
    {
        if (!participant.BelongsTo(_scope))
        {
            throw new InvalidOperationException(
                participant.IsValid
                    ? $"Parameter '{paramName}' references ParticipantId '{participant}' belonging to another runtime."
                    : $"Parameter '{paramName}' is an uninitialized ParticipantId.");
        }
    }

    private void EnsureOwnedOwner(OwnerId owner, string paramName)
    {
        if (!owner.BelongsTo(_scope) || !_ownerWriters.ContainsKey(owner))
        {
            throw new InvalidOperationException(
                owner.IsValid
                    ? $"Parameter '{paramName}' references OwnerId '{owner}' belonging to another runtime."
                    : $"Parameter '{paramName}' is an uninitialized OwnerId.");
        }
    }

    private static void EnsureValidName(NamespaceId ns, string paramName)
    {
        if (!ns.IsValid)
        {
            throw new ArgumentException("NamespaceId must be initialized and valid.", paramName);
        }
    }

    private static void EnsureValidName(SymbolName name, string paramName)
    {
        if (!name.IsValid)
        {
            throw new ArgumentException("SymbolName must be initialized and valid.", paramName);
        }
    }
}
