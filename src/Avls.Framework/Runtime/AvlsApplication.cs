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
public sealed record AdvanceResult(CallStatus Status, TimeSpan Now, long Revision, int Steps, IReadOnlyList<CommitInfo> Commits)
{
    /// <summary>此次推进实际触及的限制，可同时命中多个预算。</summary>
    /// <value>没有中断时为零。</value>
    public BudgetLimit Limit { get; init; }

    /// <summary>用户或时钟请求的原目标。</summary>
    /// <value>短预算让出后继续推进到这一时刻。</value>
    public TimeSpan Target { get; init; }

    /// <summary>触及同刻硬限制时仍待处理的到期数量。</summary>
    /// <value>取自受阻快照，授额前仍须重检。</value>
    public int RemainingDue { get; init; }

    /// <summary>本次请求是否只耗尽步数或提交数，调用者可重新选择推进目标。</summary>
    /// <value>同刻硬限制即使与短预算同时命中也返回假，不能用循环重试代替受信恢复。</value>
    [System.Text.Json.Serialization.JsonIgnore]
    public bool CanContinue => Status == CallStatus.BudgetExhausted && Limit != BudgetLimit.None &&
        (Limit & ~(BudgetLimit.Steps | BudgetLimit.Commits)) == 0;
}

/// <summary>一个应用持有唯一运行实例和宿主，业务插件只获取各自回调上下文。</summary>
/// <remarks>停止请求可中断启动，清理等待启动交还资源。停止后不能重启。手动和定时目标共用同一推进互斥门。</remarks>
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
    // 暂停信号与倍率共享时钟锁。这里只保存当前暂停周期的等待者，关停通过 Stopping 唤醒。
    private TaskCompletionSource? _resumeSignal;
    private readonly IReadOnlySet<string> _models;
    // 只计已成功启动的前缀，失败项由其自身释放尚未交付的资源。
    private int _started;
    // 停止和运行阶段的认领在同一短锁内决胜。生命周期门另行保证认领者交还资源后才清理。
    // 持锁期间不调用插件、内核或时间源，也不等待取消回调。
    private enum Phase { Starting, Running, Stopping }
    private readonly object _stopSync = new();
    private volatile Phase _phase;
    private bool IsStopping => _phase == Phase.Stopping;

    // Run 等外层信号即可开始关闭。内层任务是首次 CancelAsync 的返回值，只有清理者等待它。
    private readonly TaskCompletionSource<Task> _stopRequested = new(TaskCreationOptions.RunContinuationsAsynchronously);
    // 首位清理者在短锁内登记，锁外完成。已加入本轮的启动和运行入口仍须观察已发布的失败。
    private TaskCompletionSource? _cleanup;
    private volatile BoundedKernelHost? _host;
    // 仅供应用诊断，按自动目标实际收到的预算回执计数，不参与目标或边界计算。
    private long _automaticBudgetExhaustions;
    private volatile Task _clock = Task.CompletedTask;

    internal AvlsApplication(KernelRuntime runtime, Bindings bindings, Dictionary<string, ExternalPrincipalId> external,
        IPluginLifetime[] lifetimes, BoundedKernelHostOptions options, TimeSpan? period, double speed, TimeProvider source,
        IReadOnlySet<string> models)
    {
        _runtime = runtime;
        _table = bindings;
        _external = external;
        _lifetimes = lifetimes;
        _options = options;
        _period = period;
        _speed = speed;
        _source = source;
        _models = models;
    }

    /// <summary>创建独立的一次性装配器。</summary>
    /// <returns>默认采用一分钟目标请求周期。</returns>
    public static AvlsApplicationBuilder CreateBuilder() => new();

    /// <summary>当前已提交逻辑时刻。</summary>
    public TimeSpan Now => TimeSpan.FromTicks(_runtime.Now.Ticks);
    /// <summary>此应用是否只由外部受信驱动显式推进。</summary>
    /// <value>取自装配时的时钟策略，暂停自动时钟不会改变驱动权。</value>
    public bool IsManualClock => _period is null;

    /// <summary>此受信应用中实际含受限模型的全部局部作用域。用于核对共同推进的完整名单。</summary>
    public IReadOnlyList<PluginScope> ModelScopes => _models.Select(id => _table.Group(id))
        .OfType<PluginScope>().Distinct().OrderBy(g => g.Name, StringComparer.Ordinal).ToArray();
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
    /// <summary>请求停止时通知启动插件和外部任务退出，令牌取消不代表清理完成。</summary>
    /// <value>从启动前到关闭后均可读取的同一停止信号。</value>
    public CancellationToken Stopping => _stopping.Token;

    private BoundedKernelHost Host => !IsStopping && _host is { } host ? host :
        throw new InvalidOperationException("应用尚未启动或已经停止。");

    /// <summary>为已安装外部主体签发受限客户端。</summary>
    /// <param name="principal">配置时声明的外部名称，不能冒充插件。</param>
    /// <returns>只能以绑定身份发起操作的客户端。</returns>
    public CapabilityClient Client(string principal) => _external.TryGetValue(principal, out var id)
        ? new(_runtime.CreateClient(id), Host, _table, _models.Contains(principal))
        : throw new UnauthorizedAccessException("未登记的外部身份。");

    /// <summary>按安装顺序启动插件，全部成功后再认领宿主和时钟。</summary>
    /// <returns>启动完成任务。失败或取消时先等待清理，清理成功则保留原异常。</returns>
    /// <exception cref="InvalidOperationException">停止后尝试重新启动。</exception>
    /// <exception cref="OperationCanceledException">本次启动被停止请求中断。</exception>
    /// <exception cref="AggregateException">启动出错且清理也发生错误。</exception>
    public Task StartAsync() => StartOrRunAsync(false, default);

    /// <summary>从启动前接入外部取消，运行至停止或时钟退出，最后等待本轮清理。</summary>
    /// <param name="ct">外部停止信号。预取消时跳过插件、宿主和时钟。</param>
    /// <returns>合作式停止且清理成功时正常完成，真实启动错误仍会传播。</returns>
    /// <exception cref="OperationCanceledException">启动项在停止请求前取消或使用其他取消令牌。</exception>
    /// <exception cref="InvalidOperationException">停止后尝试重新运行。</exception>
    /// <exception cref="AggregateException">清理失败，可能同时包含启动或时钟故障。</exception>
    public Task RunAsync(CancellationToken ct = default) => StartOrRunAsync(true, ct);

    // 直接启动成功后把关闭责任交给调用者。Run 和失败的启动一直持有本轮结果的观察责任。
    private async Task StartOrRunAsync(bool run, CancellationToken ct)
    {
        if (IsStopping) throw new InvalidOperationException("已停止的应用不可重启。");
        using var registration = ct.Register(RequestStop);
        Exception? failure = null;
        try
        {
            // 1. 注册覆盖整个启动和清理。时钟只在清理时取结果，避免错误从两条路径重复报告。
            await StartCoreAsync(run).ConfigureAwait(false);
            if (!run) return;
            if (_period is null) await _stopRequested.Task.ConfigureAwait(false);
            else await Task.WhenAny(_stopRequested.Task, _clock).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            failure = ex;
            throw;
        }
        finally
        {
            // 2. StartCore 已释放生命周期门。即使并发 Stop 已率先清理完，本调用仍需看到其失败。
            if (run || failure is not null)
            {
                try { await CloseAsync(observeCompleted: true).ConfigureAwait(false); }
                catch (AggregateException cleanup) when (failure is not null)
                {
                    throw new AggregateException(new[] { failure }.Concat(cleanup.InnerExceptions));
                }
            }
        }
    }

    // 只有启动者写入成功前缀和运行设施。清理者必须等本方法交还生命周期门后才可读取并释放。
    private async Task StartCoreAsync(bool run)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            // 1. 排队启动也须重检。每次令牌检查通过即认领本插件，稍后到达的停止由插件协作处理。
            lock (_stopSync)
            {
                Stopping.ThrowIfCancellationRequested();
                if (_phase == Phase.Running) return;
            }
            while (_started < _lifetimes.Length)
            {
                IPluginLifetime plugin;
                lock (_stopSync)
                {
                    Stopping.ThrowIfCancellationRequested();
                    plugin = _lifetimes[_started];
                }
                await plugin.StartAsync(Stopping).ConfigureAwait(false);
                // 正常返回已交付资源，必须先计数。抛错或取消者自行清理尚未交付的局部资源。
                _started++;
                Stopping.ThrowIfCancellationRequested();
            }

            // 2. 时间源可由外部实现。完成取样后在短锁内认领整个运行阶段，停止先到则禁止发布。
            var anchor = _source.GetTimestamp();
            lock (_stopSync)
            {
                Stopping.ThrowIfCancellationRequested();
                _phase = Phase.Running;
            }
            // 3. 认领先到时，即使紧接着收到停止，清理者仍会等本帧退出后回收全部已创建资源。
            _anchor = anchor;
            _logicalBase = Now;
            _host = new(_runtime, _options);
            if (_period is { } period) _clock = DriveAsync(period);
        }
        catch (OperationCanceledException ex) when (run && Stopping.IsCancellationRequested &&
            (!ex.CancellationToken.CanBeCanceled || ex.CancellationToken == Stopping))
        {
            // 必须在失败路径主动请求停止之前判断因果。插件可以用 TrySetCanceled() 响应停止，
            // 但自行提前取消或携带其他令牌的异常仍是启动失败。Run 的 finally 负责等待清理。
        }
        catch
        {
            // 在释放门前阻止排队者重试失败的启动。这里只发布信号，绝不反向等待清理。
            RequestStop();
            throw;
        }
        finally { _lifecycle.Release(); }
    }

    /// <summary>发起一次有界推进。步数或提交数耗尽时继续原目标，同刻硬限制需受信恢复。</summary>
    /// <param name="target">目标绝对时刻。</param>
    /// <param name="ct">取消本次请求，不撤销已有提交。</param>
    /// <returns>实际结算版本与提交序列。</returns>
    public Task<AdvanceResult> AdvanceToAsync(TimeSpan target, CancellationToken ct = default) =>
        Advance(target, false, ct);

    /// <summary>手动模式下最多走一步，在到期工作或第一个实际时间边界交还控制。</summary>
    /// <param name="target">允许前进的绝对上界。等于当前时刻时仅处理已到期工作。</param>
    /// <param name="expectedRevision">可选的查询版本。版本已变则返回 NotAvailable，调用方重新查询后再决定。</param>
    /// <param name="ct">取消待接纳的推进请求，已经提交的工作保留。</param>
    /// <returns>到达并结清目标时成功。短预算让出由 <see cref="AdvanceResult.CanContinue"/> 标记。</returns>
    /// <remarks>同一推进门、接纳队列和同刻额度仍生效。并发接纳也可能先用掉唯一提交名额。</remarks>
    /// <exception cref="InvalidOperationException">应用未运行或已装配自动时钟。</exception>
    /// <exception cref="ArgumentOutOfRangeException">目标早于实际时刻。</exception>
    /// <exception cref="OperationCanceledException">等待推进时被取消。</exception>
    public Task<AdvanceResult> AdvanceOneAsync(TimeSpan target, long? expectedRevision = null, CancellationToken ct = default) =>
        IsManualClock ? Advance(target, false, ct, single: true, expectedRevision: expectedRevision) :
            throw new InvalidOperationException("单步推进只适用于手动时钟。");

    private async Task<AdvanceResult> Advance(TimeSpan target, bool automatic, CancellationToken ct,
        bool recovering = false, bool single = false, long? expectedRevision = null)
    {
        // 时钟持有已认领的宿主，停止时由令牌或 Closed 结束，不靠吞掉 InvalidOperationException 识别取消。
        var host = automatic && _host is { } clockHost ? clockHost : Host;
        host.EnsureOutsideCallback();
        await _advance.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            // 其他显式推进可能抢先抵达。只有自动请求和原目标恢复会钳制过时目标，手动回退仍报错。
            if (automatic || recovering)
            {
                // 暂停时不持有推进门。返回控制到原循环，等恢复后继续同一个目标。
                lock (_clockSync)
                    if (_paused) return new(CallStatus.Accepted, Now, Revision, 0, []) { Target = target };
                if (target < Now) target = Now;
            }
            var receipt = expectedRevision is { } version
                ? await host.TryAdvanceOneAsync(new(target.Ticks), new(version), ct).ConfigureAwait(false)
                : await host.AdvanceToAsync(new(target.Ticks), maxSteps: single ? 1 : null,
                    maxCommits: single ? 1 : null, ct: ct).ConfigureAwait(false);
            if (receipt is null)
            {
                var state = host.GetSnapshot();
                return new(CallStatus.NotAvailable, TimeSpan.FromTicks(state.Now.Ticks), state.Revision.Value, 0, [])
                    { Target = target };
            }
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
                    c.Rejection?.Code, TimeSpan.FromTicks(c.Instant.Ticks), c.Revision.Value, c.WorkId?.IssuanceSerial)).ToArray())
            {
                Limit = receipt.Limit,
                Target = target,
                RemainingDue = receipt.RemainingDue
            };
        }
        finally { _advance.Release(); }
    }

    /// <summary>查看当前同刻受阻凭据，仅限受信应用。</summary>
    /// <value>无未解除的同刻受阻时为空，暂停与真实故障独立报告。</value>
    public WorkBlock? Blocked => _host?.Blocked;

    /// <summary>为本次受阻追加有限额度，并通过原推进门继续目标。相同凭据至多成功一次。</summary>
    /// <param name="block">本应用当前受阻凭据。</param>
    /// <param name="additional">严格为正的增量。</param>
    /// <returns>凭据过期、额度不足或已经停止时为空。暂停时仅确认授额，自动时钟在恢复后继续。</returns>
    /// <remarks>手动模式下如再次耗尽普通预算，继续推进返回的 Target。受阻期间不保留推进门。</remarks>
    public async Task<AdvanceResult?> RecoverAsync(WorkBlock block, int additional)
    {
        // 1. 先在宿主安全点消费凭据。回调重入会在等待任何门之前被拒绝。
        if (IsStopping || _host is not { } host || !host.TryGrant(block, additional)) return null;
        // 2. 仅即时工作时也要推进 Now。与已唤醒的时钟共用推进门，先后到达不会重复执行。
        try
        {
            return await Advance(block.Target, false, Stopping, recovering: true).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (IsStopping) { return null; }
        catch (InvalidOperationException) when (IsStopping) { return null; }
    }

    /// <summary>受信应用管理取消。通过原宿主排队和工作实例核验，不向插件或模型交付管理能力。</summary>
    /// <param name="work">本次运行签发的引用。</param>
    /// <param name="ct">接纳前可撤销的排队信号。</param>
    /// <returns>处理成功时携带是否实际移除的布尔值。</returns>
    public async Task<CallResult<bool>> CancelAsAdminAsync(WorkRef work, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return CapabilityClient.CancellationResult(
            await Host.SubmitCancelAsAdminAsync(work.Id, ct).ConfigureAwait(false));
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
            if (paused == true && !_paused)
                _resumeSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
            if (paused == false)
            {
                _resumeSignal?.TrySetResult();
                _resumeSignal = null;
            }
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
                    Task? resumed;
                    lock (_clockSync) resumed = _resumeSignal?.Task;
                    if (resumed is not null)
                    {
                        await resumed.WaitAsync(Stopping).ConfigureAwait(false);
                        continue;
                    }
                    var result = await Advance(target, true, Stopping).ConfigureAwait(false);
                    if (result.Status == CallStatus.Closed && IsStopping) return;
                    if (result.Status == CallStatus.Succeeded) break;
                    if (result.Status == CallStatus.Accepted) continue;
                    if (result.Status != CallStatus.BudgetExhausted)
                        throw new InvalidOperationException($"自动推进停止，状态为 {result.Status}。");

                    // 2. 短预算让出即可。硬限制以宿主发布的代次为准，无关接纳也会改变 Revision。
                    //    Advance 已释放推进门；先授额后订阅时，凭据已解除或其任务已完成。
                    if (result.Limit.HasFlag(BudgetLimit.SameInstant))
                    {
                        if (_host?.Blocked is { } block)
                            await block.Released.WaitAsync(Stopping).ConfigureAwait(false);
                    }
                    else await Task.Yield();
                }
            }
        }
        catch (OperationCanceledException) when (Stopping.IsCancellationRequested) { }
    }

    // 外部令牌回调只发布请求。首次 CancelAsync 同步置位，但异步执行插件注册的回调。
    private void RequestStop()
    {
        lock (_stopSync) RequestStopLocked();
    }

    // 与启动认领共用 _stopSync。只允许一次状态转换，避免后来的取消任务覆盖仍在执行的回调。
    private void RequestStopLocked()
    {
        if (IsStopping) return;
        _phase = Phase.Stopping;
        _stopRequested.SetResult(_stopping.CancelAsync());
    }

    /// <summary>立即请求停止，等待启动交还资源，再关闭宿主、等待回调和时钟、逆序释放成功插件。</summary>
    /// <remarks>忽略令牌的启动仍须自行返回。并发停止共享结果，完成后重复停止成功。</remarks>
    /// <returns>本轮清理任务，所有阶段均已尝试后才完成。</returns>
    /// <exception cref="AggregateException">本轮一项或多项清理失败。</exception>
    public Task StopAsync() => CloseAsync(observeCompleted: false);

    // 短锁只选出一个执行者，发布任务早于任何清理动作。回调和插件都不在锁内执行。
    private Task CloseAsync(bool observeCompleted)
    {
        TaskCompletionSource completion;
        lock (_stopSync)
        {
            if (_cleanup is { } existing)
                return !observeCompleted && existing.Task.IsCompleted ? Task.CompletedTask : existing.Task;
            RequestStopLocked();
            _cleanup = completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        _ = CompleteCloseAsync(completion);
        return completion.Task;
    }

    // 只有上面选出的执行者访问已交付的资源。每项独立收集失败，最终一次性发布给全部加入者。
    private async Task CompleteCloseAsync(TaskCompletionSource completion)
    {
        var errors = new List<Exception>();
        // 1. 等启动调用真正退出。此后停止状态阻止任何新启动，释放门后不再持门调用插件。
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        _lifecycle.Release();

        // 2. 某个取消回调可能正在等宿主队列中的请求，先关闭接纳并结算，再等待首次取消任务。
        try
        {
            if (_host is { } host) await host.CloseAsync().ConfigureAwait(false);
            else _runtime.Dispose();
        }
        catch (Exception ex) { errors.Add(ex); }
        var callbacks = await _stopRequested.Task.ConfigureAwait(false);
        try { await callbacks.ConfigureAwait(false); } catch (Exception ex) { errors.Add(ex); }
        try { await _clock.ConfigureAwait(false); } catch (Exception ex) { errors.Add(ex); }

        // 3. 每次先移出成功前缀再调用插件。单项失败不会造成重试或遗失更早交付的资源。
        while (_started > 0)
        {
            try { await _lifetimes[--_started].StopAsync().ConfigureAwait(false); }
            catch (Exception ex) { errors.Add(ex); }
        }
        // 同一宿主异常可能同时从关闭和时钟传回。只按引用去重，不合并消息相同的独立故障。
        if (errors.Count == 0) completion.SetResult();
        else completion.SetException(new AggregateException(errors.Distinct<Exception>(ReferenceEqualityComparer.Instance)));
    }

    /// <summary>加入当前停止流程，清理已完成时无需再次释放资源。</summary>
    /// <returns>与本次停止相同的完成结果。</returns>
    /// <exception cref="AggregateException">加入的清理过程发生错误。</exception>
    public ValueTask DisposeAsync() => new(StopAsync());
}
