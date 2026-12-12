// ============================================================================
// 模块分层：Framework - 状态与事务适配（Avls.Framework）
// 文件职责：把插件排期参数一次编码到内核草稿，并按实例绑定的引用或私有预约凭据撤销。
//           业务代次由插件持有，实际工作、排序、取消权限和提交历史由内核统一维护。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;

namespace Avls.Framework;

/// <summary>在当前插件事务中申请的一项排期。批量入口按输入顺序立即编码并验证。</summary>
/// <param name="Name">本地或全限定事务名，调用插件须获排期权。</param>
/// <param name="At">不早于当前模拟时刻的绝对到期时间。</param>
/// <param name="Args">按目标契约编码的参数对象，省略时使用空对象。</param>
public readonly record struct ScheduleItem(string Name, TimeSpan At, object? Args = null);

/// <summary>插件可以正常处理的整批排期结果。越权和协议故障仍传播到根事务。</summary>
public enum BatchStatus
{
    /// <summary>整批已写入草稿，尚未最终提交。</summary>
    Accepted,
    /// <summary>一项或多项目标当前不可用，整批未加入草稿。</summary>
    NotAvailable,
    /// <summary>整批合法但草稿剩余容量不够，零项排入。</summary>
    CapacityExceeded
}

/// <summary>插件事务内批量申请的受限回执。明细不可作为根提交或工作完成的证据。</summary>
public sealed class BatchResult
{
    internal BatchResult(ScheduleBatchReceipt receipt)
    {
        Status = receipt.Status switch
        {
            ScheduleBatchStatus.Accepted => BatchStatus.Accepted,
            ScheduleBatchStatus.NotAvailable => BatchStatus.NotAvailable,
            ScheduleBatchStatus.CapacityExceeded => BatchStatus.CapacityExceeded,
            _ => throw new InvalidOperationException("未知的批量排期状态。")
        };
        Work = Array.AsReadOnly(receipt.WorkIds.Select(id => new WorkRef(id)).ToArray());
    }

    /// <summary>当前根草稿是否接受整批。</summary>
    public BatchStatus Status { get; }

    /// <summary>与输入顺序一致的暂定工作引用，非接受状态下为空。</summary>
    public IReadOnlyList<WorkRef> Work { get; }
}

/// <summary>插件同步执行帧上的排期和撤销入口，与状态修改共享同一草稿、回滚规则及线程限制。</summary>
public sealed partial class PluginTransactionContext
{
    /// <summary>按严格语义安排单项工作，并取得可供当前实例内授权取消的真实引用。</summary>
    /// <param name="name">本地或全限定事务名。</param>
    /// <param name="at">不早于当前逻辑时刻的绝对到期时间。</param>
    /// <param name="args">立即编码的参数，省略时使用空对象。</param>
    /// <returns>本根提交前暂定的工作引用，序号仅供诊断关联。</returns>
    /// <exception cref="InvalidOperationException">容量已满、目标缺失、编码失败、跨线程或已离开执行帧。</exception>
    /// <exception cref="ArgumentException">时间或参数违反契约。</exception>
    /// <exception cref="UnauthorizedAccessException">没有目标排期权限。</exception>
    /// <exception cref="TransactionRejectedException">动态不可用，整根按原有策略拒绝。</exception>
    public WorkRef ScheduleWork(string name, TimeSpan at, object? args = null)
    {
        _ = Now;
        var op = Table.Find(Bindings.Full(Id, name), false);
        if (op?.Transaction is not { } handle) throw new InvalidOperationException("调度目标不可用。");
        return new(_ctx.Schedule(handle, States.ConvertValue(() => ContractJson.EncodeArguments(args)), new(at.Ticks)));
    }

    /// <summary>整批预检并尝试一次性写入当前草稿，调用者可在容量不足或暂不可用时选择延后或拒绝。</summary>
    /// <remarks>必须一起成功的业务应先检查返回状态再写入，或在未接受时显式拒绝整根。</remarks>
    /// <param name="items">按业务顺序排列的 1 至 4096 项请求，按当前插件身份统一验证。</param>
    /// <returns>整批暂定工作引用或零插入的失败状态。</returns>
    /// <exception cref="InvalidOperationException">目标不存在、编解码失败、跨帧或请求个数不合法。</exception>
    /// <exception cref="ArgumentException">时间或载荷违反契约。</exception>
    /// <exception cref="UnauthorizedAccessException">任何目标未向当前插件授予排期权。</exception>
    /// <exception cref="OverflowException">内核工作号或顺序计数不足。</exception>
    public BatchResult TryScheduleBatch(params ReadOnlySpan<ScheduleItem> items)
    {
        _ = Now;
        if (items.Length is < 1 or > TransactionContext.MaxScheduleBatchSize)
            _ctx.FailProtocol("批次项数越界。");

        // 1. 在进入任意参数序列化前固定列表，所有 DTO 都在触发内核回调前完成隔离。
        var snapshot = items.ToArray();
        var requests = new ScheduleRequest[snapshot.Length];
        for (int i = 0; i < snapshot.Length; i++)
        {
            var item = snapshot[i];
            if (string.IsNullOrWhiteSpace(item.Name) || item.At < TimeSpan.Zero)
                _ctx.FailProtocol("排期名称或时间无效。");
            var target = Table.Find(Bindings.Full(Id, item.Name), false)?.Transaction;
            if (!target.HasValue) _ctx.FailProtocol("调度目标不可用。");
            var args = States.ConvertValue(() => ContractJson.EncodeArguments(item.Args));
            requests[i] = new(target.Value, args, new(item.At.Ticks));
        }

        // 2. 容量、权限、可用性与 FIFO 仅由内核决定，SDK 不缓存剩余槽位，也不逐条尝试后补偿。
        return new BatchResult(_ctx.TryScheduleBatch(requests));
    }

    /// <summary>撤销本实例内由当前插件签发或以当前插件为目标的工作。</summary>
    /// <param name="work">排期返回的真实引用，不支持由裸工作序号构造。</param>
    /// <returns>本次确实从草稿移除则为真，已完成或已撤销则为假。父事务回滚时撤销也回滚。</returns>
    /// <exception cref="ArgumentException">引用来自其他运行实例或无效。</exception>
    /// <exception cref="UnauthorizedAccessException">当前插件无权撤销。</exception>
    /// <exception cref="InvalidOperationException">执行帧已失效或跨线程调用。</exception>
    public bool Cancel(WorkRef work) => _ctx.Cancel(work?.Id ?? default);

    /// <summary>为待处理工作取得跨事务可编码的实例内凭据。业务应以稳定预约 ID 和代次为键保存凭据。</summary>
    /// <remarks>凭据包含实例认证信息，仅存于插件私有状态，不可用于排序、跨实例存档或外部授权。</remarks>
    /// <param name="work">当前草稿中本插件有权撤销的工作引用。</param>
    /// <returns>同一运行实例、同一工作重复绑定保持一致的不透明短字符串。</returns>
    /// <exception cref="ArgumentException">引用无效或跨运行实例。</exception>
    /// <exception cref="UnauthorizedAccessException">没有目标工作撤销权。</exception>
    /// <exception cref="InvalidOperationException">工作已结束、执行帧已失效或跨线程调用。</exception>
    public string BindReservation(WorkRef work) => _ctx.BindReservation(work?.Id ?? default);

    /// <summary>按私有状态中的预约凭据定位并尝试撤销。插件必须另外校验业务预约 ID、当前代次和请求者。</summary>
    /// <param name="reservation">由当前运行实例为真实工作签发的凭据。</param>
    /// <returns>实际移除为真。其他实例、篡改、过期、已完成或重复撤销返回假。</returns>
    /// <exception cref="UnauthorizedAccessException">凭据有效且工作在表内，但当前插件无权撤销。</exception>
    /// <exception cref="InvalidOperationException">执行帧已失效或跨线程调用。</exception>
    public bool CancelReservation(string reservation) => _ctx.CancelReservation(reservation);
}
