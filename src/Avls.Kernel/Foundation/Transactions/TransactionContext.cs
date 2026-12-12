// ============================================================================
// 模块分层：K0 - Foundation.Transactions（Avls.Kernel.Foundation.Transactions）
// 文件职责：实现单次执行帧内受控事务上下文 TransactionContext，强制活动帧/线程防逃逸、
//           Owner 写权限、AllowedReaders 读权限、WorkId 取消授权及协议错误自动投毒。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;

namespace Avls.Kernel.Foundation.Transactions;

/// <summary>
/// 表示单次事务处理函数或区间演化回调执行期间的临时受限读写与控制上下文。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="TransactionContext"/> 严格绑定至所属顶层会话、当前活动调用帧及发起线程；
/// 禁止将该实例保存至异步延续、跨帧复用或在其他线程访问。任何违规或协议/隔离错误均会先投毒
/// 当前顶层事务再抛出异常，确保即使调用方捕获异常也绝不会提交被污染的草稿。
/// </para>
/// </remarks>
public sealed class TransactionContext
{
    private readonly TransactionSession _session;
    private readonly TransactionSession.ExecutionFrame _frame;

    internal TransactionContext(TransactionSession session, TransactionSession.ExecutionFrame frame)
    {
        _session = session;
        _frame = frame;
    }

    /// <summary>
    /// 获取当前运行实例的诊断标识。
    /// </summary>
    /// <exception cref="InvalidOperationException">当上下文已失效或发生跨线程访问时抛出。</exception>
    public RuntimeId RuntimeId
    {
        get
        {
            ValidateActiveFrameAndThread();
            return _session.Scope.RuntimeId;
        }
    }

    /// <summary>
    /// 获取当前活动执行帧所代表的领域所有者身份（拥有对应状态写入权与取消权）。
    /// </summary>
    /// <exception cref="InvalidOperationException">当上下文已失效或发生跨线程访问时抛出。</exception>
    public OwnerId Owner
    {
        get
        {
            ValidateActiveFrameAndThread();
            return _frame.Owner;
        }
    }

    /// <summary>
    /// 获取调用当前执行帧的直接调用主体（顶层帧为根触发主体，嵌套 <c>Invoke</c> 帧为外层所有者）。
    /// </summary>
    /// <exception cref="InvalidOperationException">当上下文已失效或发生跨线程访问时抛出。</exception>
    public CallerPrincipal Caller
    {
        get
        {
            ValidateActiveFrameAndThread();
            return _frame.Caller;
        }
    }

    /// <summary>
    /// 获取发起本次顶层事务的原始根主体，仅用于审计与溯源，不构成隐式权限继承。
    /// </summary>
    /// <exception cref="InvalidOperationException">当上下文已失效或发生跨线程访问时抛出。</exception>
    public CallerPrincipal Origin
    {
        get
        {
            ValidateActiveFrameAndThread();
            return _session.Origin;
        }
    }

    /// <summary>
    /// 获取本次事务开始前基线根的逻辑时刻 <c>Before.Now</c>。
    /// </summary>
    /// <exception cref="InvalidOperationException">当上下文已失效或发生跨线程访问时抛出。</exception>
    public LogicalInstant BeforeNow
    {
        get
        {
            ValidateActiveFrameAndThread();
            return _session.BeforeRoot.Now;
        }
    }

    /// <summary>
    /// 获取当前草稿拟提交的目标逻辑时刻 <c>Now</c>（时间边界推进时为边界终点 <c>To</c>）。
    /// </summary>
    /// <exception cref="InvalidOperationException">当上下文已失效或发生跨线程访问时抛出。</exception>
    public LogicalInstant Now
    {
        get
        {
            ValidateActiveFrameAndThread();
            return _session.Draft.Now;
        }
    }

    /// <summary>
    /// 获取本次事务开始前已提交基线根的版本号。
    /// </summary>
    /// <exception cref="InvalidOperationException">当上下文已失效或发生跨线程访问时抛出。</exception>
    public Revision BaseRevision
    {
        get
        {
            ValidateActiveFrameAndThread();
            return _session.BeforeRoot.Revision;
        }
    }

    /// <summary>
    /// 获取本次事务若成功提交后将产生的新根版本号。
    /// </summary>
    /// <exception cref="InvalidOperationException">当上下文已失效或发生跨线程访问时抛出。</exception>
    public Revision PendingRevision
    {
        get
        {
            ValidateActiveFrameAndThread();
            return _session.PendingRevision;
        }
    }

    /// <summary>
    /// 获取当前执行帧在顶层事务中的嵌套调用深度（顶层为 1，每层 <c>Invoke</c> 加 1）。
    /// </summary>
    /// <exception cref="InvalidOperationException">当上下文已失效或发生跨线程访问时抛出。</exception>
    public int CallDepth
    {
        get
        {
            ValidateActiveFrameAndThread();
            return _frame.CallDepth;
        }
    }

    internal TransactionSession Session => _session;

    internal OwnerId FrameOwner => _frame.Owner;

    internal TransactionContext ValidateForExtensionCall()
    {
        ValidateActiveFrameAndThread();
        return this;
    }

    /// <summary>
    /// 从基线已提交根（<c>Before</c>）读取指定状态槽位的隔离值。
    /// </summary>
    /// <param name="key">目标状态键，必须属于同一运行实例且当前所有者有权读取。</param>
    /// <returns>经过深度隔离的基线状态值。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="key"/> 未初始化或跨实例时抛出（并投毒当前事务）。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前所有者不在该槽位读取授权范围内时抛出（并投毒当前事务）。</exception>
    /// <exception cref="InvalidOperationException">当上下文失效、跨线程访问时抛出（并投毒当前事务）。</exception>
    public EncodedValue ReadBefore(StateHandle key)
    {
        ValidateActiveFrameAndThread();

        try
        {
            return _session.Draft.BeforeState.Read(key, _frame.Owner);
        }
        catch (Exception ex)
        {
            _session.Poison(ex);
            throw;
        }
    }

    /// <summary>
    /// 尝试从基线已提交根（<c>Before</c>）读取指定状态槽位的隔离值。
    /// </summary>
    /// <param name="key">目标状态键。</param>
    /// <param name="value">读取成功时输出隔离后的基线状态值。</param>
    /// <returns>若槽位存在有效值则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="key"/> 未初始化或跨实例时抛出（并投毒当前事务）。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前所有者无读权限时抛出（并投毒当前事务）。</exception>
    /// <exception cref="InvalidOperationException">当上下文失效、跨线程访问时抛出（并投毒当前事务）。</exception>
    public bool TryReadBefore(StateHandle key, out EncodedValue value)
    {
        ValidateActiveFrameAndThread();

        try
        {
            return _session.Draft.BeforeState.TryRead(key, _frame.Owner, out value, out _);
        }
        catch (Exception ex)
        {
            _session.Poison(ex);
            throw;
        }
    }

    /// <summary>
    /// 获取基线已提交根（<c>Before</c>）中指定状态槽位的最后写入提交版本号。
    /// </summary>
    /// <param name="key">目标状态键。</param>
    /// <returns>基线根中该槽位的最后写入版本号。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="key"/> 未初始化或跨实例时抛出（并投毒当前事务）。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前所有者无读权限时抛出（并投毒当前事务）。</exception>
    /// <exception cref="InvalidOperationException">当上下文失效或跨线程访问时抛出（并投毒当前事务）。</exception>
    public Revision GetBeforeLastWriteRevision(StateHandle key)
    {
        ValidateActiveFrameAndThread();

        try
        {
            return _session.Draft.BeforeState.GetLastWriteRevision(key, _frame.Owner);
        }
        catch (Exception ex)
        {
            _session.Poison(ex);
            throw;
        }
    }

    /// <summary>
    /// 从当前共享事务草稿（<c>Current</c>）读取指定状态槽位的最新隔离值。
    /// </summary>
    /// <param name="key">目标状态键。</param>
    /// <returns>当前草稿中的最新隔离状态值。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="key"/> 未初始化或跨实例时抛出（并投毒当前事务）。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前所有者无读权限时抛出（并投毒当前事务）。</exception>
    /// <exception cref="InvalidOperationException">当上下文失效、跨线程访问时抛出（并投毒当前事务）。</exception>
    public EncodedValue Read(StateHandle key)
    {
        ValidateActiveFrameAndThread();

        try
        {
            return _session.Draft.CurrentState.Read(key, _frame.Owner);
        }
        catch (Exception ex)
        {
            _session.Poison(ex);
            throw;
        }
    }

    /// <summary>
    /// 尝试从当前共享事务草稿（<c>Current</c>）读取指定状态槽位的最新隔离值。
    /// </summary>
    /// <param name="key">目标状态键。</param>
    /// <param name="value">读取成功时输出最新隔离状态值。</param>
    /// <returns>若槽位存在有效值则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="key"/> 未初始化或跨实例时抛出（并投毒当前事务）。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前所有者无读权限时抛出（并投毒当前事务）。</exception>
    /// <exception cref="InvalidOperationException">当上下文失效、跨线程访问时抛出（并投毒当前事务）。</exception>
    public bool TryRead(StateHandle key, out EncodedValue value)
    {
        ValidateActiveFrameAndThread();

        try
        {
            return _session.Draft.CurrentState.TryRead(key, _frame.Owner, out value, out _);
        }
        catch (Exception ex)
        {
            _session.Poison(ex);
            throw;
        }
    }

    /// <summary>
    /// 获取当前共享事务草稿（<c>Current</c>）中指定状态槽位的最后写入版本号（若本事务已写入则返回 <see cref="PendingRevision"/>）。
    /// </summary>
    /// <param name="key">目标状态键。</param>
    /// <returns>当前草稿中该槽位的最后写入版本号。</returns>
    /// <exception cref="ArgumentException">当 <paramref name="key"/> 未初始化或跨实例时抛出（并投毒当前事务）。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前所有者无读权限时抛出（并投毒当前事务）。</exception>
    /// <exception cref="InvalidOperationException">当上下文失效或跨线程访问时抛出（并投毒当前事务）。</exception>
    public Revision GetLastWriteRevision(StateHandle key)
    {
        ValidateActiveFrameAndThread();

        try
        {
            return _session.Draft.CurrentState.GetLastWriteRevision(key, _frame.Owner);
        }
        catch (Exception ex)
        {
            _session.Poison(ex);
            throw;
        }
    }

    /// <summary>
    /// 将隔离后的新状态值写入当前共享事务草稿（<c>Current</c>），要求当前执行帧所有者等于状态键所有者。
    /// </summary>
    /// <param name="key">目标状态键。</param>
    /// <param name="value">要写入的新状态值，将在进入草稿前验证长度和内容。</param>
    /// <exception cref="ArgumentException">当 <paramref name="key"/> 未初始化或跨实例时抛出（并投毒当前事务）。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前执行帧所有者不等于 <paramref name="key"/> 的所有者时抛出（并投毒当前事务）。</exception>
    /// <exception cref="InvalidOperationException">当上下文失效、跨线程访问或空值/契约验证失败时抛出（并投毒当前事务）。</exception>
    public void Write(StateHandle key, EncodedValue value)
    {
        ValidateActiveFrameAndThread();

        try
        {
            _session.Draft.CurrentState = _session.Draft.CurrentState.Write(
                key,
                _frame.Owner,
                value,
                _session.PendingRevision);
            _session.Draft.WrittenKeys.Add(key);
        }
        catch (Exception ex)
        {
            // 1. 任何写入权越权、跨实例键或验证失败都必须投毒当前顶层事务，
            //    防止调用方捕获异常后继续提交未完整修改的草稿。
            _session.Poison(ex);
            throw;
        }
    }

    /// <summary>一次调用允许提交的最大项数，独立于当前容量，限制单帧同步预检和复制成本。</summary>
    public const int MaxScheduleBatchSize = 4096;

    /// <summary>按输入顺序原子地向当前草稿安排一批工作。返回后由业务决定是否保留本根的其他修改。</summary>
    /// <remarks>
    /// 仅在回调所属线程与活动帧内可调用。先冻结请求并校验所有权限、参数、时刻和动态条件，
    /// 再在同一草稿检查容量。动态不可用与槽位不足均不消费工作号，也不会拒绝整根。
    /// </remarks>
    /// <param name="requests">有序非空批次，最多 <see cref="MaxScheduleBatchSize"/> 项。</param>
    /// <returns>整批暂存成功的工作号，或无任何新增工作的可预期失败。</returns>
    /// <exception cref="InvalidOperationException">作用域已失效、跨线程、验证回调违规。</exception>
    /// <exception cref="ArgumentException">项数越界、操作句柄或载荷非法、过去时刻或非法策略。</exception>
    /// <exception cref="UnauthorizedAccessException">排期或覆盖拒绝策略未获授权。</exception>
    /// <exception cref="OverflowException">排序计数或工作号已耗尽，根不可提交。</exception>
    public ScheduleBatchReceipt TryScheduleBatch(params ReadOnlySpan<ScheduleRequest> requests)
    {
        ValidateActiveFrameAndThread();
        return _session.StageScheduleBatch(_frame.Owner, requests);
    }

    /// <summary>
    /// 在当前事务草稿内尝试取消一件待执行工作项；仅在顶层事务最终提交后生效。
    /// </summary>
    /// <param name="workId">目标待处理工作身份（必须属于当前运行实例）。</param>
    /// <returns>
    /// 若该工作项当前存在于草稿待处理表中且授权合法，物理移除并返回 <see langword="true"/>；
    /// 若 <paramref name="workId"/> 属于本运行实例但当前不存在（例如已执行、已取消或来自已回滚事务），
    /// 干净返回 <see langword="false"/> 而不抛出异常也不投毒事务。
    /// </returns>
    /// <exception cref="ArgumentException">当 <paramref name="workId"/> 未初始化或属于其他运行实例时抛出（并投毒当前事务）。</exception>
    /// <exception cref="UnauthorizedAccessException">当当前执行帧既非工作签发所有者又非目标事务所有者时抛出（并投毒当前事务）。</exception>
    /// <exception cref="InvalidOperationException">当上下文失效或跨线程访问时抛出（并投毒当前事务）。</exception>
    public bool Cancel(WorkId workId)
    {
        ValidateActiveFrameAndThread();

        // 1. 先检查 WorkId 作用域；默认值或跨实例 WorkId 属于协议违例，必须在抛出前投毒。
        return CanCancel(workId) && _session.StageCancellation(workId);
    }

    /// <summary>为当前草稿中有权取消的工作创建可编码的实例内定位凭据。</summary>
    /// <remarks>
    /// 凭据只能与业务预约代次共同保存在私有状态。它既不授予取消权，也不参与排序或跨实例重放。
    /// 同一工作重复绑定得到相同凭据，工作回滚、结算或撤销后凭据不再指向任何待处理项。
    /// </remarks>
    /// <param name="workId">本实例尚在草稿工作表内的真实工作号。</param>
    /// <returns>可编码的不透明短字符串，仅在当前运行实例内有效。</returns>
    /// <exception cref="ArgumentException">工作号无效或属于其他运行实例。</exception>
    /// <exception cref="UnauthorizedAccessException">当前所有者既不是签发者也不是目标所有者。</exception>
    /// <exception cref="InvalidOperationException">工作已离开工作表或当前执行帧失效。</exception>
    public string BindReservation(WorkId workId)
    {
        ValidateActiveFrameAndThread();
        if (!CanCancel(workId)) FailProtocol("Cannot bind a reservation to absent work.");
        return _session.Scope.BindReservation(workId);
    }

    /// <summary>在当前草稿按实例内凭据定位工作，再按签发者或目标所有者权限撤销。</summary>
    /// <param name="reservation">同一实例内此前绑定的凭据，不能用业务序号或裸工作号替代。</param>
    /// <returns>实际移除为真。过期、损坏、其他实例、已经执行或重复撤销均为假。</returns>
    /// <exception cref="UnauthorizedAccessException">凭据有效且工作仍在，但当前帧无权撤销。</exception>
    /// <exception cref="InvalidOperationException">当前帧过期、暂停或跨线程。</exception>
    public bool CancelReservation(string reservation)
    {
        ValidateActiveFrameAndThread();
        return _session.Scope.TryResolveReservation(reservation, out var id) && Cancel(id);
    }

    // 两条撤销路径及预约绑定共享同一个权限裁决。不存在与未获授权分开，后者必须使整根投毒。
    private bool CanCancel(WorkId workId)
    {
        if (!workId.IsValid || !ReferenceEquals(workId.Scope, _session.Scope))
        {
            var ex = new ArgumentException(
                $"WorkId '{workId}' is uninitialized or belongs to a different runtime instance.",
                nameof(workId));
            _session.Poison(ex);
            throw ex;
        }

        if (!_session.Draft.CurrentPendingWork.TryGet(workId, out var entry) || entry is null)
            return false;

        if (entry.Issuer.Principal == CallerPrincipal.FromOwner(_frame.Owner) || entry.Transaction.Owner == _frame.Owner)
            return true;

        var denied = new UnauthorizedAccessException("Current owner is not authorized to cancel this work.");
        _session.Poison(denied);
        throw denied;
    }

    /// <summary>
    /// 显式声明当前事务因可预期业务前提不满足而被拒绝，并立即抛出 <see cref="TransactionRejectedException"/>。
    /// </summary>
    /// <param name="code">机器可读的非空业务拒绝代码。</param>
    /// <param name="message">描述业务拒绝原因的可读说明。</param>
    /// <exception cref="ArgumentException">当 <paramref name="code"/> 为空或空白时抛出（并投毒当前事务）。</exception>
    /// <exception cref="TransactionRejectedException">标记会话拒绝状态后始终抛出以中断当前处理函数。</exception>
    /// <exception cref="InvalidOperationException">当上下文失效或跨线程访问时抛出（并投毒当前事务）。</exception>
    public void Reject(string code, string message)
    {
        ValidateActiveFrameAndThread();

        if (string.IsNullOrWhiteSpace(code))
        {
            var ex = new ArgumentException("Rejection code must not be null or whitespace.", nameof(code));
            _session.Poison(ex);
            throw ex;
        }

        // 先在会话上不可逆地标记业务拒绝再抛出中断异常，
        // 即使外层业务代码 catch 了该异常，顶层 FinalizeRoot 也绝不会把半截草稿误提交为成功。
        var reason = new RejectionReason(code, message ?? string.Empty, _frame.Owner);
        _session.MarkRejected(reason);
        throw new TransactionRejectedException(reason);
    }

    private void ValidateActiveFrameAndThread()
    {
        _session.Scope.EnsureOutsideValidation();
        if (_session.IsFinalized)
        {
            // 已结束根的错误标记不能影响新根，故先通知此刻仍在执行的同实例回调。
            _session.CallbackScopeTracker?.CheckCallbackReentrancyAndPoisonIfActive();
            // 最终校验开始时事务帧已失效，但新根尚未发布。此时复用逃逸帧仍需阻断提交。
            var ex = new InvalidOperationException("TransactionContext has expired after the top-level transaction finalized.");
            _session.Poison(ex);
            throw ex;
        }

        if (Environment.CurrentManagedThreadId != _session.OwnerThreadId)
        {
            var ex = new InvalidOperationException(
                $"TransactionContext cannot be accessed from thread {Environment.CurrentManagedThreadId}; expected thread {_session.OwnerThreadId}.");
            _session.Poison(ex);
            throw ex;
        }

        if (!_frame.IsActive)
        {
            var ex = new InvalidOperationException(
                "TransactionContext is no longer active because its execution frame has exited or is paused by a nested Invoke.");
            _session.Poison(ex);
            throw ex;
        }
    }

    /// <summary>在当前执行帧的权限范围内检查状态是否可读，仅用于投影目录。</summary>
    /// <param name="key">属于同一运行实例的状态句柄。</param>
    /// <returns>本所有者可读返回真，未授予读权返回假。</returns>
    /// <exception cref="ArgumentException">无效或跨实例句柄使根事务投毒。</exception>
    /// <exception cref="InvalidOperationException">调用帧失效或跨线程。</exception>
    public bool CanRead(StateHandle key)
    {
        ValidateActiveFrameAndThread();
        try
        {
            return _session.Draft.CurrentState.CanRead(key, _frame.Owner);
        }
        catch (Exception ex)
        {
            _session.Poison(ex);
            throw;
        }
    }

    /// <summary>报告适配器协议失败，使本次根事务不可提交，即使上层捕获了异常。</summary>
    /// <param name="message">无敏感信息的诊断说明。</param>
    /// <exception cref="InvalidOperationException">调用即抛出，禁止被当成可消费的业务拒绝。</exception>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    public void FailProtocol(string message)
    {
        ValidateActiveFrameAndThread();
        var error = new InvalidOperationException(message);
        _session.Poison(error);
        throw error;
    }
}
