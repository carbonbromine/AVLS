// ============================================================================
// 模块分层：Layer 1 - Messaging（Avls.Kernel.Messaging）
// 文件职责：为 TransactionContext 提供强类型消息协作扩展方法（Invoke、
//           TryInvokeCandidate、Defer、RecordFact、QueryBefore、QueryCurrent），
//           在调用 Transactions 窄内部钩子前后完成句柄归属检查与值隔离冻结/物化。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Messaging;

/// <summary>
/// 为 <see cref="TransactionContext"/> 提供强类型的同步参与者调用、试探候选调用、
/// 延迟命令安排、事实暂存与只读查询扩展方法。
/// </summary>
/// <remarks>
/// 通过扩展方法暴露强类型消息接口，可保持 <c>Avls.Kernel.Transactions</c> 对 <c>Avls.Kernel.Messaging</c> 的零编译依赖。
/// 所有方法均在跨边界前校验句柄归属当前运行实例并执行值隔离冻结/物化；
/// 当传入未初始化或跨运行实例句柄时，仍会经由 <see cref="TransactionContext"/> 内部钩子路由，
/// 确保底层事务会话在抛出异常前完成活动帧校验与事务毒化。
/// </remarks>
public static class TransactionMessagingExtensions
{
    /// <summary>
    /// 在当前事务/候选草稿内同步调用指定目标参与者操作，并返回经隔离的暂存结果（对应 R04）。
    /// </summary>
    /// <typeparam name="TRequest">同步请求参数的准确 CLR 类型。</typeparam>
    /// <typeparam name="TResult">暂存返回值的准确 CLR 类型。</typeparam>
    /// <param name="context">当前活动帧对应的受限事务上下文。</param>
    /// <param name="operation">属于当前运行实例的有效同步参与者操作句柄。</param>
    /// <param name="request">传递给目标参与者的请求参数；未允许空值时不得为 <see langword="null"/>。</param>
    /// <returns>目标参与者返回的隔离暂存结果或结构化拒绝原因。</returns>
    /// <remarks>
    /// 本调用与当前上下文共享同一私有草稿，且在被调方执行期间暂停调用方父帧。
    /// 若被调方返回正常拒绝，当前草稿会立即被标记为拒绝态，禁止忽略拒绝继续写入或提交；
    /// 若需要可回滚的试探调用，请改用 <see cref="TryInvokeCandidate{TRequest, TResult}"/>。
    /// </remarks>
    /// <exception cref="ArgumentNullException">当 <paramref name="context"/> 为 <see langword="null"/>，或 <paramref name="request"/> 为 <see langword="null"/> 且该操作未允许空请求时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前参与者不在该操作的显式调用白名单中时抛出（并毒化事务）。</exception>
    /// <exception cref="TransactionBudgetExceededException">当同步调用深度超出运行实例配置上限时抛出（并毒化事务）。</exception>
    /// <exception cref="InvalidOperationException">当 <paramref name="operation"/> 无效/跨实例、上下文已失效、跨线程、当前草稿已拒绝、会话已毒化或编解码失败时抛出。</exception>
    public static ParticipantResult<TResult> Invoke<TRequest, TResult>(
        this TransactionContext context,
        ParticipantOperation<TRequest, TResult> operation,
        TRequest request)
    {
        ArgumentNullException.ThrowIfNull(context);

        // 1. 校验操作句柄归属当前运行实例；若未初始化或来自其他实例，仍经 InvokeInternal 路由，
        //    确保 TransactionSession 先完成帧守卫与毒化再抛出携带精确诊断的 InvalidOperationException。
        if (!operation.BelongsTo(context.Scope))
        {
            context.InvokeInternal(operation.Token, frozenRequest: null, out _, out _);
            throw new InvalidOperationException(
                $"ParticipantOperation '{operation}' is uninitialized or belongs to another runtime instance.");
        }

        // 2. 按注册隔离策略冻结请求（Direct 路径零拷贝；Codec 路径立即防御性复制字节数组），
        //    防止调用方与被调参与者共享任何可变请求对象别名。
        var frozenRequest = operation.RequestIsolation!.Freeze(request);

        // 3. 通过窄内部钩子在目标参与者受限子帧中同步执行；越权、深度超限与异常均会毒化事务。
        var accepted = context.InvokeInternal(operation.Token, frozenRequest, out var frozenResult, out var rejection);
        if (!accepted)
        {
            var reason = rejection ?? new RejectionReason(
                RejectionCategory.RuleViolation,
                "participant.rejected",
                $"Participant operation '{operation}' rejected invocation.");
            return ParticipantResult<TResult>.Reject(reason);
        }

        // 4. 接受时为调用方物化独立的暂存返回值副本（Codec 路径重新解码，Direct 路径直接返回）。
        var isolatedResult = operation.ResultIsolation!.Materialize(frozenResult);
        return ParticipantResult<TResult>.Accept(isolatedResult);
    }

    /// <summary>
    /// 在一个独立的隔离试探候选作用域内同步调用目标参与者操作（对应 R02 / R03 / R04）。
    /// </summary>
    /// <typeparam name="TRequest">同步请求参数的准确 CLR 类型。</typeparam>
    /// <typeparam name="TResult">暂存返回值的准确 CLR 类型。</typeparam>
    /// <param name="context">当前活动帧对应的受限事务上下文。</param>
    /// <param name="operation">属于当前运行实例的有效同步参与者操作句柄。</param>
    /// <param name="request">传递给目标参与者的请求参数。</param>
    /// <param name="mode">候选校验模式：默认 <see cref="CandidateValidationMode.Local"/> 仅运行可选局部校验器；<see cref="CandidateValidationMode.Full"/> 额外要求全部全局最终约束通过。</param>
    /// <param name="localValidator">可选的纯只读局部候选校验委托。</param>
    /// <returns>若被调方接受且通过所选模式校验，合并到直接父草稿并返回已隔离的暂存结果；若正常拒绝，完整丢弃子草稿并返回拒绝原因。</returns>
    /// <remarks>
    /// 本方法自动透传 <paramref name="operation"/> 注册时绑定的结果编解码器给 <c>TransactionContext.TryCandidate</c>，
    /// 使 Codec 隔离的返回类型无需调用方重复传入编解码器。
    /// 注意：底层 <c>TryCandidate</c> 要求候选接受时的返回值非 <see langword="null"/>；若操作返回 <see langword="null"/> 将触发异常并毒化事务。
    /// 候选被拒绝后，其内部写入、延迟工作、取消、事实及语义排序序号全部回滚，而已发行的 <see cref="WorkId"/> 序号永不复用（R01）。
    /// </remarks>
    /// <exception cref="ArgumentNullException">当 <paramref name="context"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前参与者无权调用 <paramref name="operation"/> 时抛出（并毒化事务）。</exception>
    /// <exception cref="TransactionBudgetExceededException">当超出最大候选嵌套深度、单事务最大候选尝试次数或最大调用深度时抛出（并毒化事务）。</exception>
    /// <exception cref="InvalidOperationException">当 <paramref name="operation"/> 无效/跨实例、上下文失效、候选内发生故障或编解码失败时抛出。</exception>
    public static CandidateResult<TResult> TryInvokeCandidate<TRequest, TResult>(
        this TransactionContext context,
        ParticipantOperation<TRequest, TResult> operation,
        TRequest request,
        CandidateValidationMode mode = CandidateValidationMode.Local,
        LocalCandidateValidator? localValidator = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        // 1. 先检查操作句柄归属，防止未初始化 Codec 操作在 TryCandidate 中误报 Direct 不可变校验失败；
        //    仍经 InvokeInternal 路由以确保活动帧守卫与事务毒化语义一致。
        if (!operation.BelongsTo(context.Scope))
        {
            context.InvokeInternal(operation.Token, frozenRequest: null, out _, out _);
            throw new InvalidOperationException(
                $"ParticipantOperation '{operation}' is uninitialized or belongs to another runtime instance.");
        }

        // 2. 开启有界隔离候选草稿执行调用，并透传操作绑定的 ResultCodec 以支持 Codec 返回值隔离。
        return context.TryCandidate(
            mode,
            child => child.Invoke(operation, request),
            operation.ResultCodec,
            localValidator);
    }

    /// <summary>
    /// 在当前事务/候选草稿内延迟安排一条后续命令，并返回永不复用的防 ABA 工作身份 <see cref="WorkId"/>。
    /// </summary>
    /// <typeparam name="TPayload">命令载荷的准确 CLR 类型。</typeparam>
    /// <param name="context">当前活动帧对应的受限事务上下文。</param>
    /// <param name="command">属于当前运行实例的有效命令句柄。</param>
    /// <param name="payload">命令载荷；未允许空值时不得为 <see langword="null"/>。</param>
    /// <param name="effectiveAt">可选的逻辑生效时刻；为 <see langword="null"/> 时表示当前草稿时刻（落入同刻下一微步骤，不得抢占当前批次）；不得早于 <see cref="TransactionContext.CurrentInstant"/>。</param>
    /// <param name="preconditions">可选的局部状态版本前提列表；构造时会立即复制为不可变快照。</param>
    /// <returns>新签发的永不复用 <see cref="WorkId"/>；若所在候选或顶层事务最终回滚，该工作不会发布且此序号永久作废（R01）。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="context"/> 为 <see langword="null"/>，或 <paramref name="payload"/> 为 <see langword="null"/> 且命令未允许空载荷时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前参与者不在该命令的显式延迟授权白名单中时抛出（并毒化事务）。</exception>
    /// <exception cref="TransactionBudgetExceededException">当超出单事务最大派生工作数或运行实例最大待处理容量时抛出（并毒化事务）。</exception>
    /// <exception cref="InvalidOperationException">当 <paramref name="command"/> 无效/跨实例、<paramref name="effectiveAt"/> 早于当前时刻、版本前提含跨实例键、上下文失效或编码失败时抛出。</exception>
    public static WorkId Defer<TPayload>(
        this TransactionContext context,
        CommandKey<TPayload> command,
        TPayload payload,
        LogicalInstant? effectiveAt = null,
        IReadOnlyList<StatePrecondition>? preconditions = null)
    {
        ArgumentNullException.ThrowIfNull(context);

        // 1. 校验命令句柄归属当前运行实例；无效或跨实例句柄仍经 DeferInternal 路由，确保毒化事务。
        if (!command.BelongsTo(context.Scope))
        {
            context.DeferInternal(command.Token, frozenPayload: null, effectiveAt, ImmutableArray<StatePrecondition>.Empty);
            throw new InvalidOperationException(
                $"CommandKey '{command}' is uninitialized or belongs to another runtime instance.");
        }

        // 2. 在写入待处理草稿前冻结载荷，确保后续修改调用方对象不会污染待执行工作项。
        var frozenPayload = command.PayloadIsolation!.Freeze(payload);

        // 3. 将可选版本前提快照为不可变数组（兼容 default(ImmutableArray<StatePrecondition>) 且避免迭代器装箱）。
        ImmutableArray<StatePrecondition> preconditionArray;
        if (preconditions is null)
        {
            preconditionArray = ImmutableArray<StatePrecondition>.Empty;
        }
        else if (preconditions is ImmutableArray<StatePrecondition> existingImmutable)
        {
            preconditionArray = existingImmutable.IsDefault ? ImmutableArray<StatePrecondition>.Empty : existingImmutable;
        }
        else if (preconditions.Count == 0)
        {
            preconditionArray = ImmutableArray<StatePrecondition>.Empty;
        }
        else
        {
            var builder = ImmutableArray.CreateBuilder<StatePrecondition>(preconditions.Count);
            for (var i = 0; i < preconditions.Count; i++)
            {
                builder.Add(preconditions[i]);
            }

            preconditionArray = builder.MoveToImmutable();
        }

        // 4. 委托底层会话完成延迟授权、时间轴单调性、前提归属、预算检查及防 ABA WorkId 签发。
        return context.DeferInternal(command.Token, frozenPayload, effectiveAt, preconditionArray);
    }

    /// <summary>
    /// 在当前事务/候选草稿内暂存一条已冻结的领域事实记录；仅在顶层提交成功发布后对外可见。
    /// </summary>
    /// <typeparam name="TPayload">事实载荷的准确 CLR 类型。</typeparam>
    /// <param name="context">当前活动帧对应的受限事务上下文。</param>
    /// <param name="fact">属于当前运行实例且唯一签发者为当前参与者的有效事实键句柄。</param>
    /// <param name="payload">事实载荷；未允许空值时不得为 <see langword="null"/>。</param>
    /// <remarks>
    /// 若当前位于试探候选作用域且候选被拒绝，暂存的事实会随子草稿完整丢弃，不会进入最终提交记录。
    /// </remarks>
    /// <exception cref="ArgumentNullException">当 <paramref name="context"/> 为 <see langword="null"/>，或 <paramref name="payload"/> 为 <see langword="null"/> 且该事实未允许空载荷时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前参与者不是 <paramref name="fact"/> 的唯一授权签发者时抛出（并毒化事务）。</exception>
    /// <exception cref="TransactionBudgetExceededException">当单次事务暂存事实总数超出配置上限时抛出（并毒化事务）。</exception>
    /// <exception cref="InvalidOperationException">当 <paramref name="fact"/> 无效/跨实例、上下文失效、当前草稿已拒绝、会话已毒化或编码失败时抛出。</exception>
    public static void RecordFact<TPayload>(
        this TransactionContext context,
        FactKey<TPayload> fact,
        TPayload payload)
    {
        ArgumentNullException.ThrowIfNull(context);

        // 1. 校验事实键归属；跨实例句柄绝不传入其原始 RegistrationIndex（避免误撞本实例同索引槽位），
        //    统一传入 -1 经 RecordFactInternal 触发活动帧校验与事务毒化。
        if (!fact.BelongsTo(context.Scope))
        {
            context.RecordFactInternal(factKeyIndex: -1, frozenPayload: null);
            throw new InvalidOperationException(
                $"FactKey '{fact}' is uninitialized or belongs to another runtime instance.");
        }

        // 2. 在暂存到草稿前冻结事实载荷，确保已提交历史事实彻底隔离于调用方可变别名。
        var frozenPayload = fact.PayloadIsolation!.Freeze(payload);

        // 3. 委托底层会话检查事实数量预算与唯一签发者权限，并追加至当前草稿。
        context.RecordFactInternal(fact.RegistrationIndex, frozenPayload);
    }

    /// <summary>
    /// 基于事务开始时固定的已提交基线视图（<c>Before</c>）同步执行只读查询。
    /// </summary>
    /// <typeparam name="TRequest">查询请求的准确 CLR 类型。</typeparam>
    /// <typeparam name="TResult">查询结果的准确 CLR 类型。</typeparam>
    /// <param name="context">当前活动帧对应的受限事务上下文。</param>
    /// <param name="query">属于当前运行实例的有效查询句柄。</param>
    /// <param name="request">查询请求参数；未允许空值时不得为 <see langword="null"/>。</param>
    /// <returns>经隔离物化后的查询结果副本。</returns>
    /// <remarks>
    /// 查询执行期间当前参与者的读权限约束依然生效，且当前活动事务帧会被暂时挂起以防止旁路写入。
    /// </remarks>
    /// <exception cref="ArgumentNullException">当 <paramref name="context"/> 为 <see langword="null"/>，或 <paramref name="request"/> 为 <see langword="null"/> 且查询未允许空请求时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当查询处理器读取了当前参与者无权访问的状态槽位时抛出（并毒化事务）。</exception>
    /// <exception cref="InvalidOperationException">当 <paramref name="query"/> 无效/跨实例、上下文失效、跨线程、会话已毒化或编解码失败时抛出。</exception>
    public static TResult QueryBefore<TRequest, TResult>(
        this TransactionContext context,
        QueryKey<TRequest, TResult> query,
        TRequest request) =>
        ExecuteQueryCore(context, query, request, useCurrent: false);

    /// <summary>
    /// 基于当前事务/候选草稿的最新暂存视图（<c>Current</c>）同步执行只读查询。
    /// </summary>
    /// <typeparam name="TRequest">查询请求的准确 CLR 类型。</typeparam>
    /// <typeparam name="TResult">查询结果的准确 CLR 类型。</typeparam>
    /// <param name="context">当前活动帧对应的受限事务上下文。</param>
    /// <param name="query">属于当前运行实例的有效查询句柄。</param>
    /// <param name="request">查询请求参数；未允许空值时不得为 <see langword="null"/>。</param>
    /// <returns>经隔离物化后的查询结果副本。</returns>
    /// <remarks>
    /// 查询执行期间当前参与者的读权限约束依然生效，且当前活动事务帧会被暂时挂起以防止旁路写入。
    /// </remarks>
    /// <exception cref="ArgumentNullException">当 <paramref name="context"/> 为 <see langword="null"/>，或 <paramref name="request"/> 为 <see langword="null"/> 且查询未允许空请求时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当查询处理器读取了当前参与者无权访问的状态槽位时抛出（并毒化事务）。</exception>
    /// <exception cref="InvalidOperationException">当 <paramref name="query"/> 无效/跨实例、上下文失效、跨线程、会话已毒化或编解码失败时抛出。</exception>
    public static TResult QueryCurrent<TRequest, TResult>(
        this TransactionContext context,
        QueryKey<TRequest, TResult> query,
        TRequest request) =>
        ExecuteQueryCore(context, query, request, useCurrent: true);

    /// <summary>
    /// 统一执行事务内 <c>Before</c>/<c>Current</c> 只读查询的内部辅助流程。
    /// </summary>
    private static TResult ExecuteQueryCore<TRequest, TResult>(
        TransactionContext context,
        QueryKey<TRequest, TResult> query,
        TRequest request,
        bool useCurrent)
    {
        ArgumentNullException.ThrowIfNull(context);

        // 1. 校验查询键归属；跨实例句柄统一映射为 -1 避免误命中本实例同索引查询，并经 QueryInternal 毒化事务。
        if (!query.BelongsTo(context.Scope))
        {
            context.QueryInternal(queryKeyIndex: -1, useCurrent, frozenRequest: null);
            throw new InvalidOperationException(
                $"QueryKey '{query}' is uninitialized or belongs to another runtime instance.");
        }

        // 2. 按注册隔离策略冻结请求参数，阻断调用方与查询处理器之间的可变别名。
        var frozenRequest = query.RequestIsolation!.Freeze(request);

        // 3. 在挂起活动事务帧的受限只读状态视图中执行查询。
        var frozenResult = context.QueryInternal(query.RegistrationIndex, useCurrent, frozenRequest);

        // 4. 将冻结查询结果物化为调用方独立副本返回。
        return query.ResultIsolation!.Materialize(frozenResult);
    }
}
