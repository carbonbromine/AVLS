// ============================================================================
// 模块分层：Framework - Runtime
// 文件职责：协调单驱动租约、应用生命周期与单调计时器，通过宿主请求推进逻辑时间。
// ============================================================================

using Avls.Hosting;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Execution;

namespace Avls.Framework;

/// <summary>一次发布的诊断摘要，只有可信应用可查看。</summary>
/// <param name="Source">提交来源。</param>
/// <param name="Code">拒绝码或空。</param>
/// <param name="Now">提交时刻。</param>
/// <param name="Revision">连续版本。</param>
/// <param name="WorkId">关联工作序号。</param>
public sealed record CommitInfo(string Source, string? Code, TimeSpan Now, long Revision, long? WorkId);

/// <summary>一段有界的驱动结果。</summary>
/// <param name="Status">完成、预算耗尽或停止原因。</param>
/// <param name="Now">实际到达的时刻。</param>
/// <param name="Revision">最后提交的版本。</param>
/// <param name="Steps">实际步数。</param>
/// <param name="Commits">本次推进内的连续发布记录。</param>
public sealed record AdvanceResult(CallStatus Status, TimeSpan Now, long Revision, int Steps, IReadOnlyList<CommitInfo> Commits);

/// <summary>一个应用持有唯一运行实例和宿主，业务插件只获取各自回调上下文。</summary>
/// <remarks>显式启动。启动和停止串行且幂等，停止后不能重启。手动和定时目标共用同一推进互斥门。</remarks>
public sealed class AvlsApplication : IAsyncDisposable
{
    private readonly KernelRuntime _runtime;
    private readonly Bindings _table;
    private readonly IReadOnlyDictionary<string, ExternalPrincipalId> _external;
    private readonly IPluginLifetime[] _lifetimes;
    private readonly BoundedKernelHostOptions _options;
    // 生命周期与目标推进分用两把门。Stop 不争取推进权，否则可能等待正在等待 Close 的推进请求。
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly SemaphoreSlim _advance = new(1, 1);
    private readonly CancellationTokenSource _stopping = new();
    private readonly TimeSpan? _period;
    private readonly TimeProvider _source;
    // 锚点、基准时间、暂停标志和倍率在同一短锁内成组更新。锁外才提交宿主请求。
    private readonly object _clockSync = new();
    private double _speed;
    private long _anchor;
    private TimeSpan _logicalBase;
    private bool _paused;
    // 只计已成功启动的前缀，失败项由其自身释放尚未交付的资源。
    private int _started;
    private volatile bool _stopped;
    private volatile BoundedKernelHost? _host;
    // 仅供应用诊断，按自动目标实际收到的预算回执计数，不参与目标或边界计算。
    private long _automaticBudgetExhaustions;
    private Task _clock = Task.CompletedTask;

    internal AvlsApplication(KernelRuntime runtime, Bindings bindings, Dictionary<string, ExternalPrincipalId> external,
        IPluginLifetime[] lifetimes, BoundedKernelHostOptions options, TimeSpan? period, double speed, TimeProvider source)
    {
        _runtime = runtime;
        _table = bindings;
        _external = external;
        _lifetimes = lifetimes;
        _options = options;
        _period = period;
        _speed = speed;
        _source = source;
    }

    /// <summary>创建独立的一次性装配器。</summary>
    /// <returns>默认采用一分钟目标请求周期。</returns>
    public static AvlsApplicationBuilder CreateBuilder() => new();

    /// <summary>当前已提交逻辑时刻。</summary>
    public TimeSpan Now => TimeSpan.FromTicks(_runtime.Now.Ticks);
    /// <summary>当前已提交版本。</summary>
    public long Revision => _runtime.Revision.Value;
    /// <summary>已冻结的事务定义数。</summary>
    public int TransactionDefinitionCount => _runtime.TransactionDefinitionCount;
    /// <summary>已冻结的查询定义数。</summary>
    public int QueryDefinitionCount => _runtime.QueryDefinitionCount;
    /// <summary>具有公开属性的定义数。</summary>
    public int ExportCount => _runtime.ExportCount;
    /// <summary>当前已接纳且未结算的工作数，统计时创建诊断快照。</summary>
    public int PendingWorkCount => _runtime.GetPendingWorkSnapshot().Count;
    /// <summary>在宿主物理队列中等待接纳的请求数。</summary>
    public int PendingIngressCount => _host?.PendingIngressCount ?? 0;
    /// <summary>自动时钟退出任务，驱动故障通过此任务或运行入口传播。</summary>
    public Task ClockCompletion => _clock;
    /// <summary>本应用自启动以来自动推进收到的预算耗尽次数，不计显式调用。</summary>
    public long AutomaticBudgetExhaustions => Interlocked.Read(ref _automaticBudgetExhaustions);
    /// <summary>停止应用时通知外部任务结束的令牌。</summary>
    public CancellationToken Stopping => _stopping.Token;

    private BoundedKernelHost Host => !_stopped && _host is { } host ? host :
        throw new InvalidOperationException("应用尚未启动或已经停止。");

    /// <summary>为已安装外部主体签发受限客户端。</summary>
    /// <param name="principal">配置时声明的外部名称，不能冒充插件。</param>
    /// <returns>只能以绑定身份发起操作的客户端。</returns>
    public CapabilityClient Client(string principal) => _external.TryGetValue(principal, out var id)
        ? new(_runtime.CreateClient(id), Host, _table)
        : throw new UnauthorizedAccessException("未登记的外部身份。");

    /// <summary>依次启动插件，全部完成后再开启宿主和时钟。</summary>
    /// <returns>启动完成任务，失败时逆序释放已启动资源。</returns>
    public async Task StartAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_stopped) throw new InvalidOperationException("已停止的应用不可重启。");
            if (_host is not null) return;
            try
            {
                for (; _started < _lifetimes.Length; _started++)
                    await _lifetimes[_started].StartAsync(Stopping).ConfigureAwait(false);
                _host = new(_runtime, _options);
                lock (_clockSync)
                {
                    _anchor = _source.GetTimestamp();
                    _logicalBase = Now;
                }
                if (_period is { } period) _clock = DriveAsync(period);
            }
            catch
            {
                await CloseCore().ConfigureAwait(false);
                throw;
            }
        }
        finally { _lifecycle.Release(); }
    }

    /// <summary>启动并等待取消、主动停止或时钟故障。</summary>
    /// <param name="ct">外部停止信号。</param>
    /// <returns>关闭完成任务，自动推进失败向上传播。</returns>
    public async Task RunAsync(CancellationToken ct = default)
    {
        await StartAsync().ConfigureAwait(false);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, Stopping);
        var end = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = linked.Token.Register(() => end.TrySetResult());
        try
        {
            if (_period is null) await end.Task.ConfigureAwait(false);
            else await await Task.WhenAny(end.Task, _clock).ConfigureAwait(false);
        }
        finally { await StopAsync().ConfigureAwait(false); }
    }

    /// <summary>发起一次有界推进。手动模式预算耗尽时再次提交同一目标即可继续。</summary>
    /// <param name="target">目标绝对时刻。</param>
    /// <param name="ct">取消本次请求，不撤销已有提交。</param>
    /// <returns>实际结算版本与提交序列。</returns>
    public Task<AdvanceResult> AdvanceToAsync(TimeSpan target, CancellationToken ct = default) =>
        Advance(target, false, ct);

    private async Task<AdvanceResult> Advance(TimeSpan target, bool automatic, CancellationToken ct)
    {
        var host = Host;
        await _advance.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 其他显式推进可能抢先抵达。只有自动请求会钳制过时目标，手动回退仍报错。
            if (automatic && target < Now) target = Now;
            var receipt = await host.AdvanceToAsync(new(target.Ticks), ct).ConfigureAwait(false);
            if (automatic && receipt.StopReason == ExecutionStopReason.BudgetExhausted)
                Interlocked.Increment(ref _automaticBudgetExhaustions);
            var status = receipt.StopReason switch
            {
                ExecutionStopReason.Completed => CallStatus.Succeeded,
                ExecutionStopReason.Closed => CallStatus.Closed,
                ExecutionStopReason.BudgetExhausted => CallStatus.BudgetExhausted,
                _ => CallStatus.Faulted
            };
            return new(status, TimeSpan.FromTicks(receipt.EndNow.Ticks), receipt.EndRevision.Value,
                receipt.StepsExecuted, receipt.Commits.Select(c => new CommitInfo(c.Source.ToString(),
                    c.Rejection?.Code, TimeSpan.FromTicks(c.Instant.Ticks), c.Revision.Value, c.WorkId?.IssuanceSerial)).ToArray());
        }
        finally { _advance.Release(); }
    }

    // 以一个固定锚点计算累计时间，不按唤醒次数累加。暂停和变速时才重建锚点。
    private TimeSpan Target(long stamp) => _paused ? _logicalBase :
        _logicalBase + _source.GetElapsedTime(_anchor, stamp) * _speed;

    private void Adjust(bool? paused, double? speed)
    {
        _ = Host;
        lock (_clockSync)
        {
            var stamp = _source.GetTimestamp();
            var elapsedTarget = Target(stamp);
            _logicalBase = elapsedTarget < Now ? Now : elapsedTarget;
            _anchor = stamp;
            _paused = paused ?? _paused;
            _speed = speed ?? _speed;
        }
    }

    /// <summary>暂停新目标，已接纳的工作及外部同刻请求仍可完成。</summary>
    public void Pause() => Adjust(true, null);

    /// <summary>重建单调基准，暂停时长不计入模拟。</summary>
    public void Resume() => Adjust(false, null);

    /// <summary>保留变化前已累计的时间，后续使用新倍率。</summary>
    /// <param name="speed">有限正数。</param>
    public void SetSpeed(double speed)
    {
        if (speed <= 0 || !double.IsFinite(speed)) throw new ArgumentOutOfRangeException(nameof(speed));
        Adjust(null, speed);
    }

    private async Task DriveAsync(TimeSpan interval)
    {
        using var timer = new PeriodicTimer(interval, _source);
        try
        {
            while (await timer.WaitForNextTickAsync(Stopping).ConfigureAwait(false))
            {
                TimeSpan target;
                lock (_clockSync)
                {
                    if (_paused) continue;
                    target = Target(_source.GetTimestamp());
                }

                // 1. 保留本次目标直至完成，不让更晚的计时器通知覆盖尚未抵达的边界。
                while (!Stopping.IsCancellationRequested)
                {
                    var previous = Revision;
                    var result = await Advance(target, true, Stopping).ConfigureAwait(false);
                    if (result.Status == CallStatus.Succeeded) break;
                    if (result.Status != CallStatus.BudgetExhausted)
                        throw new InvalidOperationException($"自动推进停止，状态为 {result.Status}。");

                    // 2. 同刻硬预算需要人工处理。无新提交时停止，避免永远空转。
                    if (result.Revision == previous) throw new InvalidOperationException("同刻工作预算耗尽，推进无进展。");
                    await Task.Yield();
                }
            }
        }
        catch (OperationCanceledException) when (Stopping.IsCancellationRequested) { }
        catch (InvalidOperationException) when (_stopped) { }
    }

    /// <summary>停止自动驱动和接纳，随后逆序等待插件释放资源。</summary>
    /// <returns>可并发等待的幂等关闭任务。</returns>
    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try { if (!_stopped) await CloseCore().ConfigureAwait(false); }
        finally { _lifecycle.Release(); }
    }

    private async Task CloseCore()
    {
        _stopped = true;
        var errors = new List<Exception>();
        // 即使某个取消回调失败，也必须关闭租约并尝试释放余下全部生命周期资源。
        // 先发布停止信号。取消回调可能正在等待未结算的宿主请求，故须先启动关闭，再等待回调。
        var cancelled = _stopping.CancelAsync();
        try
        {
            if (_host is { } host) await host.CloseAsync().ConfigureAwait(false);
            else _runtime.Dispose();
        }
        catch (Exception ex) { errors.Add(ex); }
        try { await cancelled.ConfigureAwait(false); } catch (Exception ex) { errors.Add(ex); }
        try { await _clock.ConfigureAwait(false); } catch (Exception ex) { errors.Add(ex); }
        while (_started > 0)
        {
            try { await _lifetimes[--_started].StopAsync().ConfigureAwait(false); }
            catch (Exception ex) { errors.Add(ex); }
        }
        if (errors.Count != 0) throw new AggregateException(errors);
    }

    /// <summary>异步关闭应用。</summary>
    /// <returns>停止完成任务。</returns>
    public ValueTask DisposeAsync() => new(StopAsync());
}
