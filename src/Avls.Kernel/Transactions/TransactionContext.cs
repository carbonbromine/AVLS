// ============================================================================
// 模块分层：Layer 1 - Transactions（Avls.Kernel.Transactions）
// 文件职责：定义绑定到单个活动调用帧的受限参与者事务上下文 TransactionContext，
//           严格隔离 Before/Current 读取、唯一所有者写入、工作取消及嵌套候选试探。
//           本类型不暴露 Commit 或 Rollback 全局权限，且在帧暂停/退出或跨线程访问时立即失效。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;

namespace Avls.Kernel.Transactions;

/// <summary>
/// 表示单次参与者调用或候选作用域的活动执行帧元数据。
/// </summary>
/// <remarks>
/// 当同步调用子参与者或进入子候选时，父帧被暂停（不再等于会话的 <c>_activeFrame</c>）；
/// 若回调捕获父 <see cref="TransactionContext"/> 并在子帧活跃期间或回调返回后继续调用，
/// 会话立即检测到帧失配、毒化顶层事务并抛出异常。
/// </remarks>
internal sealed class TransactionFrame
{
    internal TransactionFrame(
        ParticipantId participant,
        TransactionDraft draft,
        int callDepth,
        int candidateDepth)
    {
        Participant = participant;
        Draft = draft;
        CallDepth = callDepth;
        CandidateDepth = candidateDepth;
    }

    /// <summary>本帧绑定的权威参与者身份（写入、授权调用、取消与事实签发均以此为准）。</summary>
    internal ParticipantId Participant { get; }

    /// <summary>本帧操作的私有草稿对象。</summary>
    internal TransactionDraft Draft { get; }

    /// <summary>当前同步参与者调用栈深度（顶层为 1）。</summary>
    internal int CallDepth { get; }

    /// <summary>当前嵌套试探候选深度（非候选作用域为 0）。</summary>
    internal int CandidateDepth { get; }
}

/// <summary>
/// 向事务参与者、命令处理器、区间演化器与边界协调器颁发的受限事务执行上下文。
/// </summary>
/// <remarks>
/// <para>
/// 普通参与者不具备全局 <c>Commit</c> / <c>Rollback</c> 权限；所有写入仅针对当前帧所属的私有草稿，
/// 且仅允许写入当前 <see cref="Participant"/> 独占拥有的 <see cref="OwnerId"/> 状态槽位。
/// </para>
/// <para>
/// <see cref="TransactionContext"/> 仅在对应同步回调处于栈顶活动帧且位于同一逻辑写者线程时有效；
/// 禁止将其缓存到外部字段、跨线程传递或在异步任务中继续访问。任何逃逸访问均会毒化当前顶层事务并抛出异常。
/// </para>
/// <para>
/// 强类型消息操作（<c>Invoke</c>、<c>TryInvokeCandidate</c>、<c>Defer</c>、<c>RecordFact</c>、<c>QueryBefore</c>、<c>QueryCurrent</c>）
/// 通过 <c>Avls.Kernel.Messaging</c> 命名空间中的扩展方法提供，以保持 <c>Transactions</c> 对消息路由器的零编译依赖。
/// </para>
/// </remarks>
public sealed class TransactionContext
{
    private readonly TransactionSession _session;
    private readonly TransactionFrame _frame;

    internal TransactionContext(TransactionSession session, TransactionFrame frame)
    {
        _session = session;
        _frame = frame;
    }

    /// <summary>获取所属运行实例的稳定诊断标识。</summary>
    public RuntimeId RuntimeId => _session.Scope.Id;

    /// <summary>获取所属运行实例内部作用域令牌（供同程序集扩展方法校验句柄归属）。</summary>
    internal RuntimeScopeToken Scope => _session.Scope;

    /// <summary>获取当前活动帧绑定的参与者身份句柄。</summary>
    public ParticipantId Participant => _frame.Participant;

    /// <summary>获取本次事务开始时的已提交逻辑时刻。</summary>
    public LogicalInstant BeforeInstant => _session.BeforeRoot.Now;

    /// <summary>获取当前草稿的有效逻辑时刻（时间推进边界事务中为区间终点）。</summary>
    public LogicalInstant CurrentInstant => _frame.Draft.Now;

    /// <summary>获取本次事务开始时的已提交基线版本号。</summary>
    public Revision BaseRevision => _session.BeforeRoot.Revision;

    /// <summary>获取本次事务若成功提交将发布的版本号。</summary>
    public Revision PendingRevision => _session.PendingRevision;

    /// <summary>获取当前同步参与者调用深度（顶层为 1）。</summary>
    public int CallDepth => _frame.CallDepth;

    /// <summary>获取当前嵌套试探候选深度（顶层非候选作用域为 0）。</summary>
    public int CandidateDepth => _frame.CandidateDepth;

    /// <summary>获取一个值，指示当前帧是否位于显式试探候选作用域内。</summary>
    public bool IsCandidateScope => _frame.CandidateDepth > 0;

    /// <summary>
    /// 从事务开始时固定的已提交基线（<c>Before</c>）读取指定状态键的隔离值。
    /// </summary>
    /// <typeparam name="T">状态的准确 CLR 类型。</typeparam>
    /// <param name="key">属于当前运行实例的有效状态键。</param>
    /// <returns>隔离后的基线状态值。</returns>
    /// <exception cref="InvalidOperationException">当上下文已失效、跨线程访问、键无效/跨实例或类型不匹配时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前参与者无权读取该状态键时抛出。</exception>
    /// <exception cref="KeyNotFoundException">当状态键在基线中尚未赋值时抛出。</exception>
    public T ReadBefore<T>(StateKey<T> key) => _session.ReadBefore(_frame, key);

    /// <summary>
    /// 尝试从 <c>Before</c> 基线读取指定状态键的隔离值。
    /// </summary>
    /// <typeparam name="T">状态的准确 CLR 类型。</typeparam>
    /// <param name="key">属于当前运行实例的有效状态键。</param>
    /// <param name="value">存在时输出隔离值；否则输出 <see langword="default"/>。</param>
    /// <returns>若存在则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool TryReadBefore<T>(StateKey<T> key, out T value) =>
        _session.TryReadBefore(_frame, key, out value, out _);

    /// <summary>
    /// 尝试从 <c>Before</c> 基线读取指定状态键的隔离值及其最后写入提交版本。
    /// </summary>
    /// <typeparam name="T">状态的准确 CLR 类型。</typeparam>
    /// <param name="key">属于当前运行实例的有效状态键。</param>
    /// <param name="value">存在时输出隔离值；否则输出 <see langword="default"/>。</param>
    /// <param name="lastWriteRevision">存在时输出该槽位最后写入版本号。</param>
    /// <returns>若存在则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool TryReadBefore<T>(StateKey<T> key, out T value, out Revision lastWriteRevision) =>
        _session.TryReadBefore(_frame, key, out value, out lastWriteRevision);

    /// <summary>
    /// 获取指定状态键在 <c>Before</c> 基线中的最后一次写入提交版本号（不触发 Codec 解码）。
    /// </summary>
    /// <typeparam name="T">状态的准确 CLR 类型。</typeparam>
    /// <param name="key">属于当前运行实例的有效状态键。</param>
    /// <returns>基线最后写入版本号。</returns>
    public Revision GetBeforeRevision<T>(StateKey<T> key) => _session.GetBeforeRevision(_frame, key);

    /// <summary>
    /// 从当前事务/候选草稿（<c>Current</c>）读取指定状态键的最新隔离值。
    /// </summary>
    /// <typeparam name="T">状态的准确 CLR 类型。</typeparam>
    /// <param name="key">属于当前运行实例的有效状态键。</param>
    /// <returns>隔离后的当前暂存状态值。</returns>
    /// <exception cref="InvalidOperationException">当上下文已失效、跨线程访问、键无效/跨实例或类型不匹配时抛出。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前参与者无权读取该状态键时抛出。</exception>
    /// <exception cref="KeyNotFoundException">当状态键尚未赋值时抛出。</exception>
    public T ReadCurrent<T>(StateKey<T> key) => _session.ReadCurrent(_frame, key);

    /// <summary>
    /// 尝试从当前草稿（<c>Current</c>）读取指定状态键的隔离值。
    /// </summary>
    /// <typeparam name="T">状态的准确 CLR 类型。</typeparam>
    /// <param name="key">属于当前运行实例的有效状态键。</param>
    /// <param name="value">存在时输出隔离值；否则输出 <see langword="default"/>。</param>
    /// <returns>若存在则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool TryReadCurrent<T>(StateKey<T> key, out T value) =>
        _session.TryReadCurrent(_frame, key, out value, out _);

    /// <summary>
    /// 尝试从当前草稿（<c>Current</c>）读取指定状态键的隔离值及其最后写入版本。
    /// </summary>
    /// <typeparam name="T">状态的准确 CLR 类型。</typeparam>
    /// <param name="key">属于当前运行实例的有效状态键。</param>
    /// <param name="value">存在时输出隔离值；否则输出 <see langword="default"/>。</param>
    /// <param name="lastWriteRevision">若本次草稿已写入则为 <see cref="PendingRevision"/>，否则为基线最后写入版本。</param>
    /// <returns>若存在则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool TryReadCurrent<T>(StateKey<T> key, out T value, out Revision lastWriteRevision) =>
        _session.TryReadCurrent(_frame, key, out value, out lastWriteRevision);

    /// <summary>
    /// 获取指定状态键在当前草稿（<c>Current</c>）中的最后写入版本号（不触发 Codec 解码）。
    /// </summary>
    /// <typeparam name="T">状态的准确 CLR 类型。</typeparam>
    /// <param name="key">属于当前运行实例的有效状态键。</param>
    /// <returns>当前草稿下的最后写入版本号。</returns>
    public Revision GetCurrentRevision<T>(StateKey<T> key) => _session.GetCurrentRevision(_frame, key);

    /// <summary>
    /// 将隔离后的新值写入当前参与者独占拥有的状态槽位（仅影响当前私有草稿）。
    /// </summary>
    /// <typeparam name="T">状态的准确 CLR 类型。</typeparam>
    /// <param name="key">归属于当前 <see cref="Participant"/> 独占所有者的有效状态键。</param>
    /// <param name="value">待写入的新值；未声明 <c>allowNull: true</c> 时禁止为 <see langword="null"/>。</param>
    /// <remarks>
    /// 显式写入（包括写入与旧值相等的值）都会将槽位记入已写集合并更新其局部写入版本为 <see cref="PendingRevision"/>。
    /// 若跨所有者写入，会立即毒化顶层事务并抛出 <see cref="UnauthorizedAccessException"/>（即使调用方捕获异常也无法提交）。
    /// </remarks>
    /// <exception cref="UnauthorizedAccessException">当当前参与者不是该状态所有者的唯一权威写者时抛出。</exception>
    /// <exception cref="ArgumentNullException">当 <paramref name="value"/> 为 <see langword="null"/> 且该状态未允许空值时抛出。</exception>
    /// <exception cref="InvalidOperationException">当上下文已失效、跨线程、会话已毒化、当前作用域已拒绝或编码失败时抛出。</exception>
    public void Write<T>(StateKey<T> key, T value) => _session.Write(_frame, key, value);

    /// <summary>
    /// 在当前草稿内尝试取消一条由当前 <see cref="Participant"/> 自己发行的活跃待处理工作项。
    /// </summary>
    /// <param name="workId">属于当前运行实例的有效工作身份句柄。</param>
    /// <returns>若该工作在当前草稿活跃索引中存在且取消成功则返回 <see langword="true"/>；若来自被拒候选、已消费、已取消或处于阻塞状态则返回 <see langword="false"/>。</returns>
    /// <remarks>
    /// 由于 <see cref="WorkId.IssuanceSerial"/> 永不复用（R01），被拒绝候选或故障事务中逃逸的旧句柄绝不会误命中后续新安排的工作项。
    /// </remarks>
    /// <exception cref="InvalidOperationException">当 <paramref name="workId"/> 未初始化或属于其他运行实例，或上下文已失效时抛出（并毒化事务）。</exception>
    /// <exception cref="UnauthorizedAccessException">当目标工作项存在但并非由当前参与者发行时抛出（并毒化事务）。</exception>
    public bool CancelWork(WorkId workId) => _session.CancelWork(_frame, workId);

    /// <summary>
    /// 开启一个有界、可嵌套的隔离试探候选作用域（对应 R02 / R03 / R04），并返回强类型隔离暂存结果。
    /// </summary>
    /// <typeparam name="TResult">候选成功时返回的暂存结果类型。</typeparam>
    /// <param name="mode">校验模式：<see cref="CandidateValidationMode.Local"/> 仅运行可选局部校验器；<see cref="CandidateValidationMode.Full"/> 额外要求全部全局最终约束通过。</param>
    /// <param name="action">在子候选草稿与暂停父帧条件下同步执行的试探逻辑。</param>
    /// <param name="resultCodec">当 <typeparamref name="TResult"/> 无法通过 <see cref="DirectValueSafety"/> 直接证明深度不可变时提供的隔离编解码器；为 <see langword="null"/> 时按 Direct 路径强制校验。</param>
    /// <param name="localValidator">可选的纯只读局部候选校验器。</param>
    /// <returns>若候选接受且通过校验，合并到直接父草稿并返回已隔离的结果；若正常拒绝，完整丢弃子草稿（含语义排序序号）并返回拒绝原因。</returns>
    /// <remarks>
    /// 候选内发行的 <see cref="WorkId"/> 序号在拒绝后永不回收复用（R01）。
    /// 若候选内抛出异常、越权、发生父帧逃逸或超出候选深度/总尝试次数预算，顶层事务将被毒化并中止，不会吞异常转为正常拒绝。
    /// </remarks>
    /// <exception cref="ArgumentNullException">当 <paramref name="action"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="TransactionBudgetExceededException">当超出最大候选嵌套深度或单事务最大候选尝试次数时抛出。</exception>
    /// <exception cref="InvalidOperationException">当 <typeparamref name="TResult"/> 未隔离、上下文失效或候选内发生故障时抛出。</exception>
    public CandidateResult<TResult> TryCandidate<TResult>(
        CandidateValidationMode mode,
        Func<TransactionContext, ParticipantResult<TResult>> action,
        IValueCodec<TResult>? resultCodec = null,
        LocalCandidateValidator? localValidator = null) =>
        _session.TryCandidate(_frame, mode, action, resultCodec, localValidator);

    /// <summary>
    /// 开启一个无返回载荷的有界、可嵌套隔离试探候选作用域（对应 R02 / R03）。
    /// </summary>
    /// <param name="mode">候选校验模式（<see cref="CandidateValidationMode.Local"/> 或 <see cref="CandidateValidationMode.Full"/>）。</param>
    /// <param name="action">在子候选草稿内同步执行的试探逻辑。</param>
    /// <param name="localValidator">可选的纯只读局部候选校验器。</param>
    /// <returns>表示已合并到直接父草稿或已回滚拒绝的 <see cref="CandidateResult"/>。</returns>
    /// <exception cref="ArgumentNullException">当 <paramref name="action"/> 为 <see langword="null"/> 时抛出。</exception>
    /// <exception cref="TransactionBudgetExceededException">当超出最大候选嵌套深度或单事务最大候选尝试次数时抛出。</exception>
    public CandidateResult TryCandidate(
        CandidateValidationMode mode,
        Func<TransactionContext, ParticipantResult> action,
        LocalCandidateValidator? localValidator = null)
    {
        ArgumentNullException.ThrowIfNull(action);
        var wrapped = _session.TryCandidate(
            _frame,
            mode,
            child =>
            {
                var decision = action(child);
                return decision.IsAccepted
                    ? ParticipantResult<Unit>.Accept(Unit.Value)
                    : ParticipantResult<Unit>.Reject(decision.Rejection!.Value);
            },
            resultCodec: null,
            localValidator);

        return wrapped.IsAccepted
            ? CandidateResult.Accepted()
            : CandidateResult.Rejected(wrapped.Rejection!.Value);
    }

    /// <summary>
    /// 供 <c>Avls.Kernel.Messaging</c> 扩展方法调用的窄内部同步参与者调用钩子。
    /// </summary>
    internal bool InvokeInternal(
        OperationToken operation,
        object? frozenRequest,
        out object? frozenResult,
        out RejectionReason? rejection) =>
        _session.InvokeParticipant(_frame, operation, frozenRequest, out frozenResult, out rejection);

    /// <summary>
    /// 供 <c>Avls.Kernel.Messaging</c> 扩展方法调用的窄内部延迟命令暂存钩子。
    /// </summary>
    internal WorkId DeferInternal(
        OperationToken command,
        object? frozenPayload,
        LogicalInstant? effectiveAt,
        ImmutableArray<StatePrecondition> preconditions) =>
        _session.Defer(_frame, command, frozenPayload, effectiveAt, preconditions);

    /// <summary>
    /// 供 <c>Avls.Kernel.Messaging</c> 扩展方法调用的窄内部事实记录暂存钩子。
    /// </summary>
    internal void RecordFactInternal(int factKeyIndex, object? frozenPayload) =>
        _session.RecordFact(_frame, factKeyIndex, frozenPayload);

    /// <summary>
    /// 供 <c>Avls.Kernel.Messaging</c> 扩展方法调用的窄内部只读查询钩子。
    /// </summary>
    internal object? QueryInternal(int queryKeyIndex, bool useCurrent, object? frozenRequest) =>
        _session.ExecuteQuery(_frame, queryKeyIndex, useCurrent, frozenRequest);
}
