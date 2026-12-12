// ============================================================================
// 模块分层：Host / Adapter - Avls.Hosting
// 文件职责：在单驱动安全点发布同刻受阻凭据，按逻辑时刻累计追加量并唤醒原有推进流程。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Execution;

namespace Avls.Hosting;

/// <summary>一次受阻的不可伪造凭据。即使受阻时刻相同，也须持有当前这一代引用。</summary>
/// <remarks>仅供受信控制器查看。保存的是首次观察时的快照，后续普通接纳不会使凭据过期。</remarks>
public sealed class WorkBlock
{
    private readonly TaskCompletionSource _resume = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal WorkBlock(LogicalInstant now, LogicalInstant target, int due, int granted, int recoveries)
    {
        Instant = TimeSpan.FromTicks(now.Ticks);
        Target = TimeSpan.FromTicks(target.Ticks);
        Due = due;
        Granted = granted;
        Recoveries = recoveries;
    }

    /// <summary>获取发生同刻受阻的模拟时刻。</summary>
    /// <value>不能单独用作恢复凭据。</value>
    public TimeSpan Instant { get; }
    /// <summary>获取首次受阻的原目标。</summary>
    /// <value>无推进请求的即时工作以当前时刻为目标。</value>
    public TimeSpan Target { get; }
    /// <summary>获取受阻时待执行的到期数量。</summary>
    /// <value>不含未来工作。</value>
    public int Due { get; }
    /// <summary>获取当前时刻已经批准的额外工作数。</summary>
    /// <value>普通重试不会清零。</value>
    public int Granted { get; }
    /// <summary>获取当前时刻成功恢复次数。</summary>
    /// <value>正时间推进后才重置。</value>
    public int Recoveries { get; }
    /// <summary>等待该代解除，获准追加、取消全部到期项或关闭均可唤醒。</summary>
    /// <value>解除只提示复查，不代表已经结算。先唤醒后订阅也不会错过。</value>
    public Task Released => _resume.Task;
    internal void Wake() => _resume.TrySetResult();
}

public sealed partial class BoundedKernelHost
{
    // 只有切片持有者变更计数。发布后的对象不可变，管理线程读取无需进入内核。
    private WorkBlock? _block;
    private LogicalInstant _accountedInstant;
    private int _granted;
    private int _recoveries;

    /// <summary>获取当前受阻凭据，无阻塞时为空。</summary>
    /// <value>重复等待同一代不会生成新的额度。</value>
    public WorkBlock? Blocked => Volatile.Read(ref _block);

    /// <summary>在应用层等待推进门之前执行与宿主一致的回调重入检查。</summary>
    /// <exception cref="InvalidOperationException">当前线程正在内核回调中，原事务也将被标记为故障。</exception>
    public void EnsureOutsideCallback() => _lease.EnsureOutsideCallback();

    private void RefreshCounters()
    {
        if (_accountedInstant == _lease.Now) return;
        _accountedInstant = _lease.Now;
        _recoveries = 0;
        _granted = 0;
    }

    private void ObserveBlock(LogicalInstant target)
    {
        if (Blocked is not null) return;
        RefreshCounters();
        var now = _lease.Now;
        int due = _lease.DueCount();
        Volatile.Write(ref _block, new(now, target, due, _granted, _recoveries));
    }

    private void EndBlock() => Interlocked.Exchange(ref _block, null)?.Wake();

    private bool GrantUnderGate(int additional)
    {
        // 1. 检查时刻总量，按剩余额度比较，避免加法溢出或用新代次绕开总量。
        RefreshCounters();
        if (_recoveries >= _options.MaxRecoveriesPerInstant ||
            additional > _options.MaxExtraWorkPerInstant - _granted) return false;
        // 2. 先交给原租约成功授额，再消耗当前凭据。异步等待者不会在此切片内执行。
        _lease.GrantExtraSameInstantWork(additional);
        _granted += additional;
        _recoveries++;
        EndBlock();
        return true;
    }

    /// <summary>只为当前受阻代次授额一次。调用方随后继续原目标，不重新提交已接纳的工作。</summary>
    /// <param name="block">此宿主当前公开的凭据。</param>
    /// <param name="additional">严格为正的追加量。</param>
    /// <returns>关闭、过期、故障、跨实例及超过累计限额时均为假。</returns>
    /// <exception cref="ArgumentOutOfRangeException">追加量非正。</exception>
    public bool TryGrant(WorkBlock block, int additional)
    {
        _lease.EnsureOutsideCallback();
        ArgumentNullException.ThrowIfNull(block);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(additional);
        _sliceGate.Wait();
        try
        {
            // 3. 必须在切片内重验。时刻相同、第一次命令迟到也不能跨代追加。
            return ReferenceEquals(Blocked, block) && !IsHostOrRuntimeClosed()
                && _lease.Status == RuntimeStatus.Running && _lease.Now.Ticks == block.Instant.Ticks
                && _lease.IsSameInstantBlocked() && GrantUnderGate(additional);
        }
        finally { _sliceGate.Release(); }
    }
}
