// ============================================================================
// 模块分层：Sample - 连续生活装配（Avls.LifeCorePrototype）
// 文件职责：隔离受信应用与模型，绑定单一会话并限制频率、并发及保留期。
// ============================================================================

using Avls.Framework;

namespace Avls.LifeCorePrototype;

/// <summary>模拟模型能使用的完整表面，不提供底层能力客户、执行状态或审计信息。</summary>
public interface IWriterSession
{
    /// <summary>固定请求名称，与隐藏客观状态无关。</summary>
    IReadOnlyList<string> Tools { get; }

    /// <summary>从一次查询原子取得角色已知的信息。</summary>
    /// <returns>主观事实，服务不可用时为空。</returns>
    SubjectiveView? Observe();

    /// <summary>提交生活意图。收到确认也要等待新证据，不能据此推断执行成败。</summary>
    /// <param name="input">模型送回的本轮选择。</param>
    /// <param name="serviceDeadline">仅结束当前网络等待，与逻辑时间独立。</param>
    /// <returns>已接收、限流、输入无效、服务超时或不可用。</returns>
    Task<string> SubmitAsync(LifeIntent input, CancellationToken serviceDeadline = default);
}

/// <summary>面向受信宿主的装配结果。模型仅取得 Model 属性。</summary>
public sealed class ContinuousLife : IAsyncDisposable
{
    private readonly WriterSession _session;

    private ContinuousLife(AvlsApplication app, Func<Task>? delivery, TimeProvider clock)
    {
        Runtime = app;
        _session = new WriterSession(app.Client("writer"), () => app.Now, delivery, clock, app.Stopping);
    }

    /// <summary>受信宿主持有的运行实例。</summary>
    public AvlsApplication Runtime { get; }

    /// <summary>交给模型的隔离适配器，一名角色一份，重连复用。</summary>
    public IWriterSession Model => _session;

    /// <summary>应用转交宿主的意图次数，包含后来被业务拒绝的尝试。仅供审计。</summary>
    public long Forwarded => _session.Forwarded;

    /// <summary>创建单名写作者、一个诊所和基本作息的连续场景。</summary>
    /// <param name="waitMinutes">到达至报告出具之间的分钟数。</param>
    /// <param name="extended">是否需要较长恢复期。</param>
    /// <param name="food">可用餐食份数。</param>
    /// <param name="reverse">反转插件安装顺序以检查对装配顺序的依赖。</param>
    /// <param name="delivery">可注入的传输延迟，在宿主已应答、模型收到应答之前执行。</param>
    /// <param name="serviceClock">限频使用单调服务时间，默认真实时间。</param>
    /// <returns>已启动的受信应用。调用方须释放运行实例。</returns>
    public static async Task<ContinuousLife> CreateAsync(int waitMinutes = 10, bool extended = false,
        int food = 30, bool reverse = false, Func<Task>? delivery = null, TimeProvider? serviceClock = null)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(food);
        if (waitMinutes is < 1 or > 60) throw new ArgumentOutOfRangeException(nameof(waitMinutes));
        IAvlsPlugin[] plugins = [new AgendaPlugin(), new DailyMindPlugin(),
            new DailyRoutinePlugin(food), new DailyPlacePlugin(waitMinutes, extended)];
        var builder = AvlsApplication.CreateBuilder().StartAt(LifeScenarios.Start).UseManualClock()
            .AddPrincipal("events").AddPrincipal("audit")
            .AddModelPrincipal("writer", "mind.observe", "mind.submit");
        foreach (var plugin in reverse ? plugins.Reverse() : plugins) builder.AddPlugin(plugin);
        var app = builder.Build();
        try
        {
            await app.StartAsync();
            return new(app, delivery, serviceClock ?? TimeProvider.System);
        }
        catch
        {
            await app.DisposeAsync();
            throw;
        }
    }

    /// <summary>关停场景。</summary>
    /// <returns>完成所有运行清理的异步任务。</returns>
    public ValueTask DisposeAsync() => Runtime.DisposeAsync();
}

/// <summary>在 Host 之外记录模型实际请求频率，拒绝回滚不会恢复额度。</summary>
internal sealed class WriterSession(CapabilityClient writer, Func<TimeSpan> nowInWorld,
    Func<Task>? delivery, TimeProvider clock, CancellationToken stopping) : IWriterSession
{
    private sealed class Attempt(long started)
    {
        internal long Started { get; } = started;
        internal TaskCompletionSource<string> Answer { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal WorkRef? Work { get; set; }
    }

    private readonly object _gate = new();
    private readonly Dictionary<LifeIntent, Attempt> _attempts = [];
    private readonly Queue<long> _admitted = [];
    private long _forwarded;
    private int _atInstant;
    private TimeSpan _instant;

    internal long Forwarded => Interlocked.Read(ref _forwarded);

    /// <inheritdoc/>
    public IReadOnlyList<string> Tools { get; } = Array.AsReadOnly<string>(["mind.observe", "mind.submit"]);

    /// <inheritdoc/>
    public SubjectiveView? Observe() => writer.Query(new("mind.observe")).Result.ReadAs<SubjectiveView>();

    private bool Settled(Attempt item) => item.Answer.Task.IsCompleted &&
        (item.Work is null || writer.Inspect(item.Work) is WorkState.Committed or WorkState.Rejected or WorkState.Cancelled);

    private bool Admit(LifeIntent input, long now)
    {
        // 不为伪造的回合单独创建桶。一个会话固定一名主体，所有回合共用总速率与并发上限。
        while (_admitted.TryPeek(out var stamp) && clock.GetElapsedTime(stamp, now) >= TimeSpan.FromSeconds(1))
            _admitted.Dequeue();
        // 限制同一逻辑时刻的总接纳量。即便世界暂停数日、网络额度多次刷新，也不会耗尽同刻预算。
        var instant = nowInWorld();
        if (instant != _instant)
        {
            _instant = instant;
            _atInstant = 0;
        }
        if (_atInstant >= 32 || _admitted.Count >= 24 || _attempts.Count >= 64 ||
            _attempts.Keys.Count(k => k.Turn == input.Turn) >= 4 ||
            _attempts.Values.Count(a => !Settled(a)) >= 4) return false;
        _admitted.Enqueue(now);
        _atInstant++;
        return true;
    }

    /// <inheritdoc/>
    public async Task<string> SubmitAsync(LifeIntent input, CancellationToken serviceDeadline = default)
    {
        if (serviceDeadline.IsCancellationRequested) return "服务超时";
        if (input is not { Turn: > 0, Key.Length: > 0 and <= 48,
                Action.Length: > 0 and <= 24, Target.Length: > 0 and <= 24 }) return "输入无效";
        var normalized = input.Normalize();
        Attempt entry;
        bool first = false;
        lock (_gate)
        {
            var now = clock.GetTimestamp();
            // 保留两分钟。尚未结算的工作固定保留，原工作仍待处理时禁止因网络超时重发。
            foreach (var pair in _attempts.Where(p => clock.GetElapsedTime(p.Value.Started, now)
                         >= TimeSpan.FromMinutes(2) && Settled(p.Value)).ToArray())
                _attempts.Remove(pair.Key);

            if (_attempts.TryGetValue(normalized, out var found)) entry = found;
            else
            {
                if (!Admit(normalized, now)) return "限流";
                _attempts.Add(normalized, entry = new(now));
                first = true;
            }
        }

        // 把归一化键交给唯一的提交者。调用者的服务截止仅约束等待，不能取消已经接纳的工作。
        if (first) _ = SendAsync(normalized, entry);
        try { return await entry.Answer.Task.WaitAsync(serviceDeadline); }
        catch (OperationCanceledException) { return "服务超时"; }
    }

    private async Task SendAsync(LifeIntent intent, Attempt entry)
    {
        try
        {
            Interlocked.Increment(ref _forwarded);
            var result = await writer.ExecuteAsync(new("mind.submit"),
                new { turn = intent.Turn, key = intent.Key, action = intent.Action, target = intent.Target });
            // 已回送明确终态时可安全进入有限保留期。其余有工作号的请求若证据过期，保持封闭。
            if (result.Status is not (CallStatus.Committed or CallStatus.Rejected))
                lock (_gate) entry.Work = result.Work;
            if (delivery != null) await delivery().WaitAsync(stopping);
            // 明确区分服务状态和业务结果。拒绝原因、载荷、工作号、世界修订号只留在受信侧。
            entry.Answer.TrySetResult(result.Status switch
            {
                CallStatus.Committed or CallStatus.Rejected => "已接收",
                CallStatus.BudgetExhausted when result.Work != null => "已接收",
                _ => "服务不可用"
            });
        }
        catch (Exception)
        {
            // 不让受信运行错误成为试探隐藏状态的渠道。故障仍由运行实例公开给运维。
            entry.Answer.TrySetResult("服务不可用");
        }
    }
}
