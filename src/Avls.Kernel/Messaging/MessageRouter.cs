// ============================================================================
// 模块分层：Layer 1 - Messaging（Avls.Kernel.Messaging）
// 文件职责：实现运行期冻结的消息路由注册表 MessageRouter 及其四类冻结注册项，
//           显式实现 ITransactionDispatcher 窄回调契约，统一守卫作用域归属、准确类型、
//           最小权限白名单、值隔离边界与 R06 状态变化规则的确定性合并求值。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Messaging;

/// <summary>
/// 表示运行期冻结的单条只读查询注册记录。
/// </summary>
internal sealed class QueryRegistration
{
    /// <summary>
    /// 初始化冻结的查询注册记录。
    /// </summary>
    internal QueryRegistration(
        int index,
        NamespaceId ns,
        SymbolName name,
        Type requestType,
        Type resultType,
        ValueSlotIsolation requestIsolation,
        ValueSlotIsolation resultIsolation,
        Func<IReadOnlyStateView, object?, object?> executeFrozen)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        if (!ns.IsValid)
        {
            throw new ArgumentException("QueryRegistration requires a valid NamespaceId.", nameof(ns));
        }

        if (!name.IsValid)
        {
            throw new ArgumentException("QueryRegistration requires a valid SymbolName.", nameof(name));
        }

        ArgumentNullException.ThrowIfNull(requestType);
        ArgumentNullException.ThrowIfNull(resultType);
        ArgumentNullException.ThrowIfNull(requestIsolation);
        ArgumentNullException.ThrowIfNull(resultIsolation);
        ArgumentNullException.ThrowIfNull(executeFrozen);

        if (requestIsolation.ValueType != requestType)
        {
            throw new ArgumentException(
                $"Request isolation type '{requestIsolation.ValueType.FullName}' does not match '{requestType.FullName}'.",
                nameof(requestIsolation));
        }

        if (resultIsolation.ValueType != resultType)
        {
            throw new ArgumentException(
                $"Result isolation type '{resultIsolation.ValueType.FullName}' does not match '{resultType.FullName}'.",
                nameof(resultIsolation));
        }

        Index = index;
        Namespace = ns;
        Name = name;
        RequestType = requestType;
        ResultType = resultType;
        RequestIsolation = requestIsolation;
        ResultIsolation = resultIsolation;
        ExecuteFrozen = executeFrozen;
    }

    /// <summary>查询在冻结表中的稠密注册索引。</summary>
    internal int Index { get; }

    /// <summary>查询所属命名空间名称。</summary>
    internal NamespaceId Namespace { get; }

    /// <summary>查询的局部符号名。</summary>
    internal SymbolName Name { get; }

    /// <summary>查询请求的准确 CLR 类型。</summary>
    internal Type RequestType { get; }

    /// <summary>查询结果的准确 CLR 类型。</summary>
    internal Type ResultType { get; }

    /// <summary>请求参数的值隔离器（供外部查询入口二次校验与冻结）。</summary>
    internal ValueSlotIsolation RequestIsolation { get; }

    /// <summary>返回值的值隔离器（供外部查询入口二次校验与物化）。</summary>
    internal ValueSlotIsolation ResultIsolation { get; }

    /// <summary>接收只读视图与已冻结请求，返回已冻结结果的统一执行委托。</summary>
    internal Func<IReadOnlyStateView, object?, object?> ExecuteFrozen { get; }

    /// <summary>
    /// 从强类型隔离器与 <see cref="QueryHandler{TRequest, TResult}"/> 创建冻结查询注册记录。
    /// </summary>
    internal static QueryRegistration Create<TRequest, TResult>(
        int index,
        NamespaceId ns,
        SymbolName name,
        ValueSlotIsolation<TRequest> requestIsolation,
        ValueSlotIsolation<TResult> resultIsolation,
        QueryHandler<TRequest, TResult> handler)
    {
        ArgumentNullException.ThrowIfNull(requestIsolation);
        ArgumentNullException.ThrowIfNull(resultIsolation);
        ArgumentNullException.ThrowIfNull(handler);

        return new QueryRegistration(
            index,
            ns,
            name,
            typeof(TRequest),
            typeof(TResult),
            requestIsolation,
            resultIsolation,
            (view, frozenRequest) =>
            {
                // 1. 将已冻结请求物化为独立副本，防止查询处理器与调用方共享可变请求别名。
                var isolatedRequest = requestIsolation.Materialize(frozenRequest);
                // 2. 在受限只读状态视图上执行纯查询处理器。
                var rawResult = handler(view, isolatedRequest);
                // 3. 在离开处理器边界前冻结结果，防止处理器保留可变引用篡改返回值。
                return resultIsolation.Freeze(rawResult);
            });
    }
}

/// <summary>
/// 表示运行期冻结的单条顶层命令注册记录。
/// </summary>
internal sealed class CommandRegistration
{
    /// <summary>
    /// 初始化冻结的命令注册记录。
    /// </summary>
    internal CommandRegistration(
        OperationToken token,
        Type payloadType,
        ValueSlotIsolation payloadIsolation,
        bool allowExternalSubmission,
        ImmutableHashSet<ParticipantId>? allowedDeferredCallers,
        bool allowAllParticipantsToDefer,
        CommandRejectionDisposition defaultRejectionDisposition,
        bool allowManualExecutionWhenBlocked,
        Func<TransactionContext, object?, CommandResult> executeFrozen)
    {
        if (!token.IsValid)
        {
            throw new ArgumentException("CommandRegistration requires a valid OperationToken.", nameof(token));
        }

        ArgumentNullException.ThrowIfNull(payloadType);
        ArgumentNullException.ThrowIfNull(payloadIsolation);
        ArgumentNullException.ThrowIfNull(executeFrozen);

        if (payloadIsolation.ValueType != payloadType)
        {
            throw new ArgumentException(
                $"Payload isolation type '{payloadIsolation.ValueType.FullName}' does not match '{payloadType.FullName}'.",
                nameof(payloadIsolation));
        }

        Token = token;
        PayloadType = payloadType;
        PayloadIsolation = payloadIsolation;
        AllowExternalSubmission = allowExternalSubmission;
        AllowedDeferredCallers = allowedDeferredCallers ?? ImmutableHashSet<ParticipantId>.Empty;
        AllowAllParticipantsToDefer = allowAllParticipantsToDefer;
        DefaultRejectionDisposition = defaultRejectionDisposition;
        AllowManualExecutionWhenBlocked = allowManualExecutionWhenBlocked;
        ExecuteFrozen = executeFrozen;
    }

    /// <summary>命令对应的不可变窄操作令牌。</summary>
    internal OperationToken Token { get; }

    /// <summary>命令载荷的准确 CLR 类型。</summary>
    internal Type PayloadType { get; }

    /// <summary>命令载荷的值隔离器（Direct 或 Codec）。</summary>
    internal ValueSlotIsolation PayloadIsolation { get; }

    /// <summary>是否允许通过运行时外部提交入口接纳该命令。</summary>
    internal bool AllowExternalSubmission { get; }

    /// <summary>显式获授权在事务内通过 <c>Defer</c> 延迟安排该命令的参与者白名单。</summary>
    internal ImmutableHashSet<ParticipantId> AllowedDeferredCallers { get; }

    /// <summary>是否显式允许同运行实例内全部参与者延迟安排该命令。</summary>
    internal bool AllowAllParticipantsToDefer { get; }

    /// <summary>命令发生正常拒绝且未由处理器覆盖时的默认处置策略。</summary>
    internal CommandRejectionDisposition DefaultRejectionDisposition { get; }

    /// <summary>当运行实例存在阻塞工作项时，是否允许人工显式执行该命令。</summary>
    internal bool AllowManualExecutionWhenBlocked { get; }

    /// <summary>接收顶层事务上下文与已冻结载荷，执行命令处理器的统一委托。</summary>
    internal Func<TransactionContext, object?, CommandResult> ExecuteFrozen { get; }

    /// <summary>
    /// 判断指定参与者是否显式获授权在事务内延迟安排本命令（不隐式放行未列入白名单的任何参与者）。
    /// </summary>
    internal bool CanDeferFrom(ParticipantId caller) =>
        AllowAllParticipantsToDefer || AllowedDeferredCallers.Contains(caller);

    /// <summary>
    /// 从强类型载荷隔离器与 <see cref="CommandHandler{TPayload}"/> 创建冻结命令注册记录。
    /// </summary>
    internal static CommandRegistration Create<TPayload>(
        OperationToken token,
        ValueSlotIsolation<TPayload> payloadIsolation,
        bool allowExternalSubmission,
        ImmutableHashSet<ParticipantId>? allowedDeferredCallers,
        bool allowAllParticipantsToDefer,
        CommandRejectionDisposition defaultRejectionDisposition,
        bool allowManualExecutionWhenBlocked,
        CommandHandler<TPayload> handler)
    {
        ArgumentNullException.ThrowIfNull(payloadIsolation);
        ArgumentNullException.ThrowIfNull(handler);

        return new CommandRegistration(
            token,
            typeof(TPayload),
            payloadIsolation,
            allowExternalSubmission,
            allowedDeferredCallers,
            allowAllParticipantsToDefer,
            defaultRejectionDisposition,
            allowManualExecutionWhenBlocked,
            (context, frozenPayload) =>
            {
                // 1. 每次执行（含阻塞恢复重试）均从独占冻结表示新物化载荷副本，避免失败尝试污染原载荷。
                var isolatedPayload = payloadIsolation.Materialize(frozenPayload);
                // 2. 在目标参与者顶层事务帧内执行命令处理器。
                return handler(context, isolatedPayload);
            });
    }
}

/// <summary>
/// 表示运行期冻结的单条同步参与者操作注册记录（对应 R04）。
/// </summary>
internal sealed class ParticipantOperationRegistration
{
    /// <summary>
    /// 初始化冻结的参与者操作注册记录。
    /// </summary>
    internal ParticipantOperationRegistration(
        OperationToken token,
        Type requestType,
        Type resultType,
        ImmutableHashSet<ParticipantId>? allowedCallers,
        bool allowAllParticipants,
        Func<TransactionContext, object?, (bool Accepted, object? FrozenResult, RejectionReason? Rejection)> executeFrozen)
    {
        if (!token.IsValid)
        {
            throw new ArgumentException("ParticipantOperationRegistration requires a valid OperationToken.", nameof(token));
        }

        ArgumentNullException.ThrowIfNull(requestType);
        ArgumentNullException.ThrowIfNull(resultType);
        ArgumentNullException.ThrowIfNull(executeFrozen);

        Token = token;
        RequestType = requestType;
        ResultType = resultType;
        AllowedCallers = allowedCallers ?? ImmutableHashSet<ParticipantId>.Empty;
        AllowAllParticipants = allowAllParticipants;
        ExecuteFrozen = executeFrozen;
    }

    /// <summary>操作对应的不可变窄操作令牌。</summary>
    internal OperationToken Token { get; }

    /// <summary>同步请求参数的准确 CLR 类型。</summary>
    internal Type RequestType { get; }

    /// <summary>暂存返回值的准确 CLR 类型。</summary>
    internal Type ResultType { get; }

    /// <summary>显式获授权同步调用该操作的参与者白名单。</summary>
    internal ImmutableHashSet<ParticipantId> AllowedCallers { get; }

    /// <summary>是否显式允许同运行实例内全部参与者调用该操作。</summary>
    internal bool AllowAllParticipants { get; }

    /// <summary>在目标参与者子帧内执行并冻结暂存返回值的统一委托。</summary>
    internal Func<TransactionContext, object?, (bool Accepted, object? FrozenResult, RejectionReason? Rejection)> ExecuteFrozen { get; }

    /// <summary>
    /// 判断指定调用方参与者是否获授权同步调用本操作。
    /// </summary>
    internal bool CanInvokeFrom(ParticipantId caller) =>
        AllowAllParticipants || AllowedCallers.Contains(caller);

    /// <summary>
    /// 从强类型隔离器与 <see cref="ParticipantHandler{TRequest, TResult}"/> 创建冻结参与者操作注册记录。
    /// </summary>
    internal static ParticipantOperationRegistration Create<TRequest, TResult>(
        OperationToken token,
        ValueSlotIsolation<TRequest> requestIsolation,
        ValueSlotIsolation<TResult> resultIsolation,
        ImmutableHashSet<ParticipantId>? allowedCallers,
        bool allowAllParticipants,
        ParticipantHandler<TRequest, TResult> handler)
    {
        ArgumentNullException.ThrowIfNull(requestIsolation);
        ArgumentNullException.ThrowIfNull(resultIsolation);
        ArgumentNullException.ThrowIfNull(handler);

        return new ParticipantOperationRegistration(
            token,
            typeof(TRequest),
            typeof(TResult),
            allowedCallers,
            allowAllParticipants,
            (context, frozenRequest) =>
            {
                // 1. 将调用方已冻结请求物化为全新副本，切断跨参与者可变对象别名。
                var isolatedRequest = requestIsolation.Materialize(frozenRequest);
                // 2. 在目标参与者受限子帧中同步执行业务逻辑。
                var result = handler(context, isolatedRequest);
                // 3. 若正常拒绝，直接返回结构化原因（兼容 default(ParticipantResult<TResult>) 补齐兜底原因），不冻结 Value。
                if (result.IsRejected)
                {
                    var reason = result.Rejection ?? new RejectionReason(
                        RejectionCategory.RuleViolation,
                        "participant.rejected",
                        $"Participant operation '{token}' rejected invocation.");
                    return (false, null, reason);
                }

                // 4. 若接受，在子帧结束前立即冻结暂存返回值，防止被调方保留别名并篡改返回值。
                var frozenResult = resultIsolation.Freeze(result.Value);
                return (true, frozenResult, null);
            });
    }
}

/// <summary>
/// 表示运行期冻结的单条事实键注册记录。
/// </summary>
internal sealed class FactRegistration
{
    /// <summary>
    /// 初始化冻结的事实注册记录。
    /// </summary>
    internal FactRegistration(
        int index,
        NamespaceId ns,
        SymbolName name,
        ParticipantId issuer,
        ValueSlotIsolation isolation)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(index);
        if (!ns.IsValid)
        {
            throw new ArgumentException("FactRegistration requires a valid NamespaceId.", nameof(ns));
        }

        if (!name.IsValid)
        {
            throw new ArgumentException("FactRegistration requires a valid SymbolName.", nameof(name));
        }

        if (!issuer.IsValid)
        {
            throw new ArgumentException("FactRegistration requires a valid issuer ParticipantId.", nameof(issuer));
        }

        ArgumentNullException.ThrowIfNull(isolation);

        Index = index;
        Namespace = ns;
        Name = name;
        Issuer = issuer;
        Isolation = isolation;
    }

    /// <summary>事实在冻结表中的稠密注册索引。</summary>
    internal int Index { get; }

    /// <summary>事实所属命名空间名称。</summary>
    internal NamespaceId Namespace { get; }

    /// <summary>事实的局部符号名。</summary>
    internal SymbolName Name { get; }

    /// <summary>唯一获授权签发该事实的参与者句柄。</summary>
    internal ParticipantId Issuer { get; }

    /// <summary>事实载荷的值隔离器（供已提交事实读取时物化）。</summary>
    internal ValueSlotIsolation Isolation { get; }
}

/// <summary>
/// 单个运行实例在装配冻结后持有的不可变消息路由器。
/// </summary>
/// <remarks>
/// 所有注册表均基于 <see cref="ImmutableArray{T}"/> 在构造期完成完整性校验与确定性排序，
/// 运行期完全只读、无任何可变状态，可被单逻辑写者与任意并发只读查询线程安全共享。
/// </remarks>
internal sealed class MessageRouter : ITransactionDispatcher
{
    private readonly ImmutableArray<QueryRegistration> _queries;
    private readonly ImmutableArray<CommandRegistration> _commands;
    private readonly ImmutableArray<ParticipantOperationRegistration> _participantOperations;
    private readonly ImmutableArray<FactRegistration> _facts;
    private readonly ImmutableArray<StateChangeRuleEntry> _stateChangeRules;

    /// <summary>
    /// 使用冻结的消息注册表与状态变化路由规则构造 <see cref="MessageRouter"/>，并强制校验索引稠密性与作用域归属。
    /// </summary>
    internal MessageRouter(
        RuntimeScopeToken scope,
        ImmutableArray<QueryRegistration> queries,
        ImmutableArray<CommandRegistration> commands,
        ImmutableArray<ParticipantOperationRegistration> participantOperations,
        ImmutableArray<FactRegistration> facts,
        ImmutableArray<StateChangeRuleEntry> stateChangeRules)
    {
        ArgumentNullException.ThrowIfNull(scope);
        Scope = scope;

        // 1. 归一化未初始化的 ImmutableArray，并验证每张表的稠密索引与运行实例作用域一致。
        _queries = queries.IsDefault ? ImmutableArray<QueryRegistration>.Empty : queries;
        for (var i = 0; i < _queries.Length; i++)
        {
            var entry = _queries[i] ?? throw new ArgumentException($"QueryRegistration at index {i} is null.", nameof(queries));
            if (entry.Index != i)
            {
                throw new ArgumentException($"QueryRegistration at slot {i} has mismatched index {entry.Index}.", nameof(queries));
            }
        }

        _commands = commands.IsDefault ? ImmutableArray<CommandRegistration>.Empty : commands;
        for (var i = 0; i < _commands.Length; i++)
        {
            var entry = _commands[i] ?? throw new ArgumentException($"CommandRegistration at index {i} is null.", nameof(commands));
            if (!entry.Token.BelongsTo(scope) || entry.Token.RegistrationIndex != i)
            {
                throw new ArgumentException(
                    $"CommandRegistration at slot {i} does not belong to scope or has mismatched token index {entry.Token.RegistrationIndex}.",
                    nameof(commands));
            }
        }

        _participantOperations = participantOperations.IsDefault
            ? ImmutableArray<ParticipantOperationRegistration>.Empty
            : participantOperations;
        for (var i = 0; i < _participantOperations.Length; i++)
        {
            var entry = _participantOperations[i]
                ?? throw new ArgumentException($"ParticipantOperationRegistration at index {i} is null.", nameof(participantOperations));
            if (!entry.Token.BelongsTo(scope) || entry.Token.RegistrationIndex != i)
            {
                throw new ArgumentException(
                    $"ParticipantOperationRegistration at slot {i} does not belong to scope or has mismatched token index {entry.Token.RegistrationIndex}.",
                    nameof(participantOperations));
            }
        }

        _facts = facts.IsDefault ? ImmutableArray<FactRegistration>.Empty : facts;
        for (var i = 0; i < _facts.Length; i++)
        {
            var entry = _facts[i] ?? throw new ArgumentException($"FactRegistration at index {i} is null.", nameof(facts));
            if (entry.Index != i || !entry.Issuer.BelongsTo(scope))
            {
                throw new ArgumentException(
                    $"FactRegistration at slot {i} has mismatched index {entry.Index} or foreign issuer '{entry.Issuer}'.",
                    nameof(facts));
            }
        }

        // 2. 校验每条 R06 状态变化规则的目标命令均已注册且属于本实例，并按 (Order, Index) 强制冻结排序。
        var normalizedRules = stateChangeRules.IsDefault
            ? ImmutableArray<StateChangeRuleEntry>.Empty
            : stateChangeRules;
        for (var i = 0; i < normalizedRules.Length; i++)
        {
            var rule = normalizedRules[i]
                ?? throw new ArgumentException($"StateChangeRuleEntry at index {i} is null.", nameof(stateChangeRules));
            if (!rule.TargetCommand.BelongsTo(scope)
                || (uint)rule.TargetCommand.RegistrationIndex >= (uint)_commands.Length
                || !MatchesToken(_commands[rule.TargetCommand.RegistrationIndex].Token, rule.TargetCommand))
            {
                throw new ArgumentException(
                    $"StateChangeRuleEntry '{rule.Id}' references unknown or foreign target command '{rule.TargetCommand}'.",
                    nameof(stateChangeRules));
            }
        }

        _stateChangeRules = normalizedRules.Length <= 1
            ? normalizedRules
            : normalizedRules.Sort(static (left, right) => left.Id.CompareTo(right.Id));
    }

    /// <summary>获取所属运行实例的不可伪造作用域令牌。</summary>
    internal RuntimeScopeToken Scope { get; }

    /// <summary>获取已注册查询总数。</summary>
    internal int QueryCount => _queries.Length;

    /// <summary>获取已注册命令总数。</summary>
    internal int CommandCount => _commands.Length;

    /// <summary>获取已注册同步参与者操作总数。</summary>
    internal int ParticipantOperationCount => _participantOperations.Length;

    /// <summary>获取已注册事实键总数。</summary>
    internal int FactCount => _facts.Length;

    /// <summary>获取按 <c>(Order, Index)</c> 预排序的不可变状态变化路由规则数组。</summary>
    internal ImmutableArray<StateChangeRuleEntry> StateChangeRules => _stateChangeRules;

    /// <summary>
    /// 按非泛型操作令牌解析已注册命令记录（供运行时调度执行待处理工作项时调用）。
    /// </summary>
    /// <param name="token">待解析的命令操作令牌。</param>
    /// <returns>匹配的冻结 <see cref="CommandRegistration"/>。</returns>
    /// <exception cref="InvalidOperationException">当令牌未初始化、属于其他运行实例、索引越界或元数据失配时抛出。</exception>
    internal CommandRegistration ResolveCommand(OperationToken token)
    {
        // 1. 先检查作用域归属，区分未初始化默认值与跨实例句柄。
        if (!token.BelongsTo(Scope))
        {
            throw new InvalidOperationException(
                token.IsValid
                    ? $"Command token '{token}' belongs to a different runtime instance ({token.RuntimeId})."
                    : "Command token is uninitialized (default).");
        }

        // 2. 使用无符号边界检查验证稠密索引范围，防止越界访问。
        if ((uint)token.RegistrationIndex >= (uint)_commands.Length)
        {
            throw new InvalidOperationException(
                $"Command token index {token.RegistrationIndex} is out of range for this runtime.");
        }

        // 3. 核对命名空间、符号名与目标参与者，防止将参与者操作令牌误当作命令令牌解析。
        var registration = _commands[token.RegistrationIndex];
        if (!MatchesToken(registration.Token, token))
        {
            throw new InvalidOperationException(
                $"OperationToken '{token}' does not match registered command '{registration.Token}'.");
        }

        return registration;
    }

    /// <summary>
    /// 校验并解析允许外部提交的强类型命令注册记录及对应载荷隔离器（供运行时外部提交入口调用）。
    /// </summary>
    /// <typeparam name="TPayload">调用方提供的命令载荷准确 CLR 类型。</typeparam>
    /// <param name="key">外部提交传入的强类型命令句柄。</param>
    /// <param name="isolation">校验通过后输出强类型载荷值隔离器。</param>
    /// <returns>匹配的冻结 <see cref="CommandRegistration"/>。</returns>
    /// <exception cref="InvalidOperationException">当句柄无效、跨实例、索引越界或载荷类型不匹配时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当该命令未开启外部提交权限（<see cref="CommandKey{TPayload}.AllowExternalSubmission"/> 为 <see langword="false"/>）时抛出。</exception>
    internal CommandRegistration ResolveExternalCommand<TPayload>(
        CommandKey<TPayload> key,
        out ValueSlotIsolation<TPayload> isolation)
    {
        // 1. 校验强类型命令句柄归属本运行实例。
        if (!key.BelongsTo(Scope))
        {
            throw new InvalidOperationException(
                key.IsValid
                    ? $"CommandKey '{key}' belongs to a different runtime instance ({key.RuntimeId})."
                    : $"CommandKey<{typeof(TPayload).Name}> is uninitialized (default).");
        }

        // 2. 通过底层令牌解析冻结注册项。
        var registration = ResolveCommand(key.Token);

        // 3. 纵深防御：验证准确 CLR 载荷类型与强类型隔离器完全一致。
        if (registration.PayloadType != typeof(TPayload)
            || registration.PayloadIsolation is not ValueSlotIsolation<TPayload> typedIsolation)
        {
            throw new InvalidOperationException(
                $"Command '{key}' payload type mismatch: expected '{registration.PayloadType.FullName}', got '{typeof(TPayload).FullName}'.");
        }

        // 4. 强制执行外部提交权限边界，禁止外部直接触发仅限内部延迟或规则派生的命令。
        if (!registration.AllowExternalSubmission)
        {
            throw new UnauthorizedAccessException(
                $"Command '{key}' does not allow external submission.");
        }

        isolation = typedIsolation;
        return registration;
    }

    /// <summary>
    /// 针对外部只读快照视图执行强类型查询，并对请求与返回值执行完整值隔离（供运行时外部查询入口调用）。
    /// </summary>
    /// <typeparam name="TRequest">查询请求的准确 CLR 类型。</typeparam>
    /// <typeparam name="TResult">查询结果的准确 CLR 类型。</typeparam>
    /// <param name="key">属于本运行实例的有效查询句柄。</param>
    /// <param name="view">非空的只读状态视图（通常为已提交快照）。</param>
    /// <param name="request">调用方提供的查询请求参数。</param>
    /// <returns>经隔离物化后的查询结果副本。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="view"/> 为 <see langword="null"/>，或请求为 <see langword="null"/> 且未允许空值时抛出。</exception>
    /// <exception cref="InvalidOperationException">当查询句柄无效、跨实例、索引越界或请求/结果类型不匹配时抛出。</exception>
    internal TResult ExecuteExternalQuery<TRequest, TResult>(
        QueryKey<TRequest, TResult> key,
        IReadOnlyStateView view,
        TRequest request)
    {
        ArgumentNullException.ThrowIfNull(view);

        // 1. 校验查询句柄归属本运行实例与索引合法性。
        if (!key.BelongsTo(Scope))
        {
            throw new InvalidOperationException(
                key.IsValid
                    ? $"QueryKey '{key}' belongs to a different runtime instance ({key.RuntimeId})."
                    : $"QueryKey<{typeof(TRequest).Name}, {typeof(TResult).Name}> is uninitialized (default).");
        }

        if ((uint)key.RegistrationIndex >= (uint)_queries.Length)
        {
            throw new InvalidOperationException(
                $"QueryKey index {key.RegistrationIndex} is out of range for this runtime.");
        }

        // 2. 纵深防御：验证注册表中的准确请求/结果类型并取出强类型隔离器。
        var registration = _queries[key.RegistrationIndex];
        if (registration.RequestType != typeof(TRequest)
            || registration.ResultType != typeof(TResult)
            || registration.RequestIsolation is not ValueSlotIsolation<TRequest> requestIsolation
            || registration.ResultIsolation is not ValueSlotIsolation<TResult> resultIsolation)
        {
            throw new InvalidOperationException(
                $"Query '{key}' signature mismatch: expected ({registration.RequestType.FullName}) -> {registration.ResultType.FullName}, " +
                $"got ({typeof(TRequest).FullName}) -> {typeof(TResult).FullName}.");
        }

        // 3. 冻结外部请求 -> 委托 ExecuteFrozen 物化/执行/冻结结果 -> 为外部调用方物化独立副本。
        var frozenRequest = requestIsolation.Freeze(request);
        var frozenResult = registration.ExecuteFrozen(view, frozenRequest);
        return resultIsolation.Materialize(frozenResult);
    }

    /// <inheritdoc />
    bool ITransactionDispatcher.InvokeParticipant(
        OperationToken operation,
        ParticipantId caller,
        object? frozenRequest,
        Func<ParticipantId, Func<TransactionContext, (bool Accepted, object? FrozenResult, RejectionReason? Rejection)>, (bool Accepted, object? FrozenResult, RejectionReason? Rejection)> runInChildFrame,
        out object? frozenResult,
        out RejectionReason? rejection)
    {
        ArgumentNullException.ThrowIfNull(runInChildFrame);

        // 1. 校验目标操作令牌归属本运行实例、索引有效且与参与者操作表元数据精确一致。
        if (!operation.BelongsTo(Scope))
        {
            throw new InvalidOperationException(
                operation.IsValid
                    ? $"ParticipantOperation token '{operation}' belongs to a different runtime instance ({operation.RuntimeId})."
                    : "ParticipantOperation token is uninitialized (default).");
        }

        if ((uint)operation.RegistrationIndex >= (uint)_participantOperations.Length)
        {
            throw new InvalidOperationException(
                $"ParticipantOperation token index {operation.RegistrationIndex} is out of range for this runtime.");
        }

        var registration = _participantOperations[operation.RegistrationIndex];
        if (!MatchesToken(registration.Token, operation))
        {
            throw new InvalidOperationException(
                $"OperationToken '{operation}' does not match registered participant operation '{registration.Token}'.");
        }

        // 2. 校验调用方参与者归属及显式调用白名单（未显式授权一律抛出 UnauthorizedAccessException）。
        if (!caller.BelongsTo(Scope))
        {
            throw new InvalidOperationException($"Caller participant '{caller}' is uninitialized or belongs to another runtime.");
        }

        if (!registration.CanInvokeFrom(caller))
        {
            throw new UnauthorizedAccessException(
                $"Participant '{caller}' is not authorized to invoke operation '{operation}'.");
        }

        // 3. 切换至目标参与者受限子帧执行操作（父帧暂停与恢复由 TransactionSession 保障）。
        var outcome = runInChildFrame(
            registration.Token.TargetParticipant,
            ctx => registration.ExecuteFrozen(ctx, frozenRequest));

        frozenResult = outcome.FrozenResult;
        rejection = outcome.Rejection;
        return outcome.Accepted;
    }

    /// <inheritdoc />
    void ITransactionDispatcher.AuthorizeDeferredCommand(
        OperationToken command,
        ParticipantId caller,
        out CommandRejectionDisposition defaultDisposition,
        out bool allowManualWhenBlocked)
    {
        // 1. 解析并核验命令令牌归属、范围与元数据一致性。
        var registration = ResolveCommand(command);

        // 2. 校验调用方归属，并严格检查显式延迟安排授权白名单（绝不隐式放行未列入者）。
        if (!caller.BelongsTo(Scope))
        {
            throw new InvalidOperationException($"Caller participant '{caller}' is uninitialized or belongs to another runtime.");
        }

        if (!registration.CanDeferFrom(caller))
        {
            throw new UnauthorizedAccessException(
                $"Participant '{caller}' is not authorized to defer command '{command}'.");
        }

        // 3. 返回命令冻结的拒绝处置策略与阻塞期人工执行标记，供草稿构建 PendingWorkEntry。
        defaultDisposition = registration.DefaultRejectionDisposition;
        allowManualWhenBlocked = registration.AllowManualExecutionWhenBlocked;
    }

    /// <inheritdoc />
    void ITransactionDispatcher.AuthorizeFact(
        int factKeyIndex,
        ParticipantId issuer,
        out NamespaceId ns,
        out SymbolName name,
        out ValueSlotIsolation isolation)
    {
        // 1. 校验事实注册索引合法性（跨实例或未初始化 FactKey 会由扩展方法映射为 -1 在此统一拒绝并毒化）。
        if ((uint)factKeyIndex >= (uint)_facts.Length)
        {
            throw new InvalidOperationException(
                "FactKey is uninitialized, out of range, or belongs to another runtime instance.");
        }

        // 2. 校验签发者归属并核验其是否为该事实键的唯一授权签发者。
        if (!issuer.BelongsTo(Scope))
        {
            throw new InvalidOperationException($"Issuer participant '{issuer}' is uninitialized or belongs to another runtime.");
        }

        var registration = _facts[factKeyIndex];
        if (!registration.Issuer.Equals(issuer))
        {
            throw new UnauthorizedAccessException(
                $"Participant '{issuer}' is not authorized to record fact '{registration.Namespace}/{registration.Name}'; " +
                $"only issuer '{registration.Issuer}' is permitted.");
        }

        // 3. 返回事实元数据与隔离器，供提交发布阶段构造 CommittedFact。
        ns = registration.Namespace;
        name = registration.Name;
        isolation = registration.Isolation;
    }

    /// <inheritdoc />
    object? ITransactionDispatcher.ExecuteQuery(int queryKeyIndex, IReadOnlyStateView view, object? frozenRequest)
    {
        ArgumentNullException.ThrowIfNull(view);

        // 校验查询注册索引（跨实例或未初始化 QueryKey 会由扩展方法映射为 -1 在此统一拒绝并毒化）。
        if ((uint)queryKeyIndex >= (uint)_queries.Length)
        {
            throw new InvalidOperationException(
                "QueryKey is uninitialized, out of range, or belongs to another runtime instance.");
        }

        return _queries[queryKeyIndex].ExecuteFrozen(view, frozenRequest);
    }

    /// <inheritdoc />
    ImmutableArray<DerivedWorkSpec> ITransactionDispatcher.EvaluateStateChangeRules(
        ImmutableSortedSet<int> writtenSlots,
        TransactionValidationView view)
    {
        ArgumentNullException.ThrowIfNull(writtenSlots);
        ArgumentNullException.ThrowIfNull(view);

        // 1. 快速路径：无规则或本次提交未显式写入任何状态槽位时零分配返回。
        if (_stateChangeRules.IsEmpty || writtenSlots.IsEmpty)
        {
            return ImmutableArray<DerivedWorkSpec>.Empty;
        }

        // 2. 按预排序的 (Order, Index) 确定性顺序遍历规则；
        //    每条规则即使同时命中多个已写状态键，也仅求值一次（单次提交内自动合并去重，对应 R06）。
        ImmutableArray<DerivedWorkSpec>.Builder? builder = null;
        foreach (var rule in _stateChangeRules)
        {
            if (!rule.MatchesAny(writtenSlots))
            {
                continue;
            }

            var (shouldEmit, frozenPayload) = rule.Evaluator(view);
            if (!shouldEmit)
            {
                continue;
            }

            builder ??= ImmutableArray.CreateBuilder<DerivedWorkSpec>();
            builder.Add(new DerivedWorkSpec(
                rule.Id.Index,
                rule.TargetCommand,
                frozenPayload,
                rule.DefaultRejectionDisposition,
                rule.AllowManualExecutionWhenBlocked));
        }

        return builder is null ? ImmutableArray<DerivedWorkSpec>.Empty : builder.ToImmutable();
    }

    /// <summary>
    /// 核对两个 <see cref="OperationToken"/> 的作用域、索引及全部诊断元数据完全一致，
    /// 防止命令令牌与参与者操作令牌在相同索引位置发生交叉误用。
    /// </summary>
    private static bool MatchesToken(OperationToken expected, OperationToken actual) =>
        expected.Equals(actual)
        && expected.Namespace.Equals(actual.Namespace)
        && expected.Name.Equals(actual.Name)
        && expected.TargetParticipant.Equals(actual.TargetParticipant);
}
