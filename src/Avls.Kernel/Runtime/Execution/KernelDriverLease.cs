// ============================================================================
// 模块分层：K1 - Runtime.Execution（Avls.Kernel.Runtime.Execution）
// 文件职责：实现面向独立宿主层（Avls.Hosting）的排他窄驱动租约 KernelDriverLease，
//           仅暴露安全点预检、接纳、单步推进、受权取消与只读诊断，彻底隔绝内部可变根与旁路。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;

namespace Avls.Kernel.Runtime.Execution;

/// <summary>
/// 表示对单个 <see cref="KernelRuntime"/> 的独占排他窄驱动租约，供内核外宿主（例如 <c>Avls.Hosting</c>）安全驱动。
/// </summary>
/// <remarks>
/// <para>
/// 同一 <see cref="KernelRuntime"/> 任意时刻至多允许存在一个活跃的 <see cref="KernelDriverLease"/>；
/// 在租约有效期间，直接调用 <see cref="KernelRuntime"/> 上的写入或驱动入口将被拒绝，防止绕过宿主产生双驱动竞争。
/// </para>
/// <para>
/// 本类型仅暴露预备冻结、安全点接纳、单步执行、取消与只读诊断，绝不暴露内部 <c>CommitRoot</c>、
/// <c>TransactionSession</c> 或 <c>TransactionRegistry</c>。
/// </para>
/// </remarks>
public sealed class KernelDriverLease : IDisposable
{
    private readonly KernelRuntime _runtime;
    private int _disposed;

    internal KernelDriverLease(KernelRuntime runtime)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        _runtime = runtime;
    }

    /// <summary>获取所绑定运行实例的诊断标识。</summary>
    public RuntimeId Id => _runtime.Id;

    /// <summary>获取所绑定运行实例的核心预算配置快照。</summary>
    public KernelRuntimeOptions Options => _runtime.Options;

    /// <summary>获取当前已提交权威根的逻辑时刻 <c>Now</c>（线程安全无锁读取）。</summary>
    public LogicalInstant Now => _runtime.Now;

    /// <summary>获取当前已提交权威根的单调版本号（线程安全无锁读取）。</summary>
    public Revision Revision => _runtime.Revision;

    /// <summary>获取当前运行实例生命周期状态（线程安全无锁读取）。</summary>
    public RuntimeStatus Status => _runtime.Status;

    /// <summary>获取一个值，指示本驱动租约是否已释放。</summary>
    public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

    /// <summary>检查当前已提交根在 <see cref="Now"/> 时刻是否存在已到期的待处理工作（无锁读取，不分配快照列表）。</summary>
    /// <returns>若存在 <c>DueAt &lt;= Now</c> 的待处理工作则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool HasDueWorkAtNow() => _runtime.HasDueWorkAtNow();

    /// <summary>获取当前最新已提交根的不可变只读状态快照（支持并发读取）。</summary>
    /// <returns>冻结的不可变 <see cref="StateSnapshot"/>。</returns>
    public StateSnapshot GetSnapshot() => _runtime.GetSnapshot();

    /// <summary>导出当前待处理工作表的只读摘要列表（支持并发读取）。</summary>
    /// <returns>按确定性执行顺序排列的待处理工作摘要集合。</returns>
    public IReadOnlyList<PendingWorkDescriptor> GetPendingWorkSnapshot() => _runtime.GetPendingWorkSnapshot();

    /// <summary>从有界循环历史缓冲区读取指定起始版本号之后的提交记录。</summary>
    /// <param name="fromRevisionInclusive">起始提交版本号（包含）。</param>
    /// <returns>包含提交记录及覆盖缺口标记的历史页。</returns>
    public CommitHistoryPage ReadCommitHistory(Revision fromRevisionInclusive) =>
        _runtime.ReadCommitHistory(fromRevisionInclusive);

    /// <summary>
    /// 在宿主入队前（无需持有驱动锁）校验强类型立即执行请求的静态权限并隔离冻结入参。
    /// </summary>
    /// <typeparam name="TArgs">事务输入参数类型。</typeparam>
    /// <typeparam name="TResult">事务返回值类型。</typeparam>
    /// <param name="client">发起请求的绑定能力客户端。</param>
    /// <param name="handle">目标事务句柄。</param>
    /// <param name="args">原始输入参数。</param>
    /// <param name="prepared">校验成功时输出不透明的已预备工作请求包。</param>
    /// <param name="error">校验失败时输出诊断信息。</param>
    /// <returns>静态权限与参数冻结均通过返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool TryPrepareExecute<TArgs, TResult>(
        RuntimeClient client,
        TransactionHandle<TArgs, TResult> handle,
        TArgs args,
        out PreparedWorkRequest? prepared,
        out string error) =>
        _runtime.TryPrepareExecuteInternal(client, handle, args, out prepared, out error);

    /// <summary>
    /// 在宿主入队前校验结构化公共导出立即执行请求的静态权限、Schema 并冻结入参。
    /// </summary>
    /// <param name="client">发起请求的绑定能力客户端。</param>
    /// <param name="exportId">目标公共命令导出标识。</param>
    /// <param name="input">有界结构化输入载荷。</param>
    /// <param name="prepared">校验成功时输出不透明的已预备工作请求包。</param>
    /// <param name="error">校验失败时输出诊断信息。</param>
    /// <returns>静态权限、Schema 与解码冻结均通过返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool TryPrepareExecuteExport(
        RuntimeClient client,
        ExportId exportId,
        StructuredPayload input,
        out PreparedWorkRequest? prepared,
        out string error) =>
        _runtime.TryPrepareExportCommandInternal(
            client,
            exportId,
            publicName: null,
            input,
            isImmediateExecute: true,
            dueAt: default,
            out prepared,
            out _,
            out error);

    /// <summary>
    /// 在宿主入队前按公共名称校验结构化公共导出立即执行请求并冻结入参。
    /// </summary>
    /// <param name="client">发起请求的绑定能力客户端。</param>
    /// <param name="publicName">公共导出名称（精确匹配）。</param>
    /// <param name="input">有界结构化输入载荷。</param>
    /// <param name="prepared">校验成功时输出不透明的已预备工作请求包。</param>
    /// <param name="resolvedExportId">若解析到公共导出则输出其稳定标识。</param>
    /// <param name="error">校验失败时输出诊断信息。</param>
    /// <returns>静态权限、Schema 与解码冻结均通过返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool TryPrepareExecuteExport(
        RuntimeClient client,
        string publicName,
        StructuredPayload input,
        out PreparedWorkRequest? prepared,
        out ExportId? resolvedExportId,
        out string error) =>
        _runtime.TryPrepareExportCommandInternal(
            client,
            exportId: null,
            publicName,
            input,
            isImmediateExecute: true,
            dueAt: default,
            out prepared,
            out resolvedExportId,
            out error);

    /// <summary>
    /// 在宿主入队前校验强类型调度请求的静态权限并隔离冻结入参。
    /// </summary>
    /// <typeparam name="TArgs">事务输入参数类型。</typeparam>
    /// <typeparam name="TResult">事务返回值类型。</typeparam>
    /// <param name="client">发起请求的绑定能力客户端。</param>
    /// <param name="handle">目标事务句柄。</param>
    /// <param name="args">原始输入参数。</param>
    /// <param name="dueAt">预定执行逻辑时刻。</param>
    /// <param name="rejectionPolicyOverride">可选拒绝策略覆盖（仅允许目标所有者调度自身事务时指定）。</param>
    /// <param name="prepared">校验成功时输出不透明的已预备工作请求包。</param>
    /// <param name="error">校验失败时输出诊断信息。</param>
    /// <returns>静态权限与参数冻结均通过返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool TryPrepareSchedule<TArgs, TResult>(
        RuntimeClient client,
        TransactionHandle<TArgs, TResult> handle,
        TArgs args,
        LogicalInstant dueAt,
        RejectionPolicy? rejectionPolicyOverride,
        out PreparedWorkRequest? prepared,
        out string error) =>
        _runtime.TryPrepareScheduleInternal(client, handle, args, dueAt, rejectionPolicyOverride, out prepared, out error);

    /// <summary>
    /// 在宿主入队前校验结构化公共导出调度请求的静态权限、Schema 并冻结入参。
    /// </summary>
    /// <param name="client">发起请求的绑定能力客户端。</param>
    /// <param name="exportId">目标公共命令导出标识。</param>
    /// <param name="input">有界结构化输入载荷。</param>
    /// <param name="dueAt">预定执行逻辑时刻。</param>
    /// <param name="prepared">校验成功时输出不透明的已预备工作请求包。</param>
    /// <param name="error">校验失败时输出诊断信息。</param>
    /// <returns>静态权限、Schema 与解码冻结均通过返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool TryPrepareScheduleExport(
        RuntimeClient client,
        ExportId exportId,
        StructuredPayload input,
        LogicalInstant dueAt,
        out PreparedWorkRequest? prepared,
        out string error) =>
        _runtime.TryPrepareExportCommandInternal(
            client,
            exportId,
            publicName: null,
            input,
            isImmediateExecute: false,
            dueAt,
            out prepared,
            out _,
            out error);

    /// <summary>
    /// 在安全点将已预备的工作请求包原子接纳写入内核待处理安排表（对公共调度同步复核当前动态可用性）。
    /// </summary>
    /// <param name="prepared">由本租约预备生成的请求包。</param>
    /// <returns>接纳提交回执。</returns>
    /// <exception cref="ObjectDisposedException">当租约已释放时抛出。</exception>
    /// <exception cref="InvalidOperationException">当发生并发驱动或回调重入时抛出。</exception>
    public AdmissionReceipt AdmitPrepared(PreparedWorkRequest prepared)
    {
        ThrowIfDisposed();
        return _runtime.AdmitPreparedViaLease(this, prepared);
    }

    /// <summary>
    /// 以指定绑定客户端身份取消尚未执行的待处理工作项并原子提交。
    /// </summary>
    /// <param name="client">发起取消的绑定能力客户端（须为原签发者或目标事务所有者）。</param>
    /// <param name="workId">目标待处理工作身份。</param>
    /// <returns>取消结果回执。</returns>
    public CancelReceipt Cancel(RuntimeClient client, WorkId workId)
    {
        ThrowIfDisposed();
        return _runtime.CancelViaLease(this, client, workId);
    }

    /// <summary>
    /// 以受信宿主管理员身份取消尚未执行的待处理工作项并原子提交（不可暴露给普通外部客户端）。
    /// </summary>
    /// <param name="workId">目标待处理工作身份。</param>
    /// <returns>取消结果回执。</returns>
    public CancelReceipt CancelAsAdmin(WorkId workId)
    {
        ThrowIfDisposed();
        return _runtime.CancelAsAdminViaLease(this, workId);
    }

    /// <summary>
    /// 在独占驱动保护下执行至多一次原子根提交并返回窄单步结果。
    /// </summary>
    /// <param name="target">推进目标上限时刻。</param>
    /// <returns>包含标准回执与结算工作载荷的 <see cref="DriverStepResult"/>。</returns>
    public DriverStepResult Step(LogicalInstant target)
    {
        ThrowIfDisposed();
        return _runtime.StepViaLease(this, target);
    }

    /// <summary>
    /// 尝试在独占驱动保护下将运行实例从 <see cref="RuntimeStatus.Faulted"/> 恢复为 <see cref="RuntimeStatus.Running"/>。
    /// </summary>
    /// <param name="diagnostic">恢复成功时输出原故障诊断文本；未处于故障状态时为 <see langword="null"/>。</param>
    /// <returns>若成功清除故障标志则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool TryClearFault(out string? diagnostic)
    {
        ThrowIfDisposed();
        return _runtime.TryClearFaultViaLease(this, out diagnostic);
    }

    /// <summary>
    /// 在独占驱动保护下为当前逻辑时刻追加额外的同刻连续工作执行额度。
    /// </summary>
    /// <param name="additionalAllowance">要追加的同刻工作额度（必须严格大于 0）。</param>
    public void GrantExtraSameInstantWork(int additionalAllowance)
    {
        ThrowIfDisposed();
        _runtime.GrantExtraSameInstantWorkViaLease(this, additionalAllowance);
    }

    /// <summary>
    /// 不可逆地关闭底层运行实例；幂等安全。
    /// </summary>
    public void Close()
    {
        ThrowIfDisposed();
        _runtime.CloseViaLease(this);
    }

    /// <summary>
    /// 释放本独占驱动租约，使底层运行实例不再被当前宿主独占。
    /// </summary>
    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 0)
        {
            _runtime.ReleaseDriverLease(this);
        }
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(KernelDriverLease), "Driver lease has already been disposed.");
        }
    }
}
