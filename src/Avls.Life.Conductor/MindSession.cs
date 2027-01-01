// ============================================================================
// 模块分层：Domain / Conductor（Avls.Life.Conductor）
// 文件职责：隔离受信驱动和模型主体，合并并发思考，限制服务预算并只回送原窗口的一句话。
// ============================================================================

using System.Runtime.CompilerServices;
using System.Text.Json;
using Avls.Framework;
using Avls.Life.Agent;
using Avls.Life.Dm;
using Avls.Life.Mind;

namespace Avls.Life.Conductor;

/// <summary>留给调度者的诊断，绝不回传给扮演角色的语言服务。</summary>
/// <param name="Status">服务或提交阶段，Committed 只表示窗口已消费。</param>
/// <param name="Turn">本次观察的绑定轮号，未开窗为零。</param>
/// <param name="Experience">原始观察叙述。使用规划角色时，按同一窗口的分区资料另行组装模型输入。</param>
/// <param name="Intention">角色最终的一句话，未提交时可以为空。</param>
/// <param name="Interpretation">本轮真正使用的独立解释，无需服务时为空。</param>
/// <param name="Verifying">本轮是否由 Mind 真正展示了待核对做法。</param>
public sealed record Cycle(string Status, long Turn, string Experience, string Intention,
    Interpretation? Interpretation = null, bool Verifying = false);

/// <summary>可重放的语义证据，不含密钥、提示词、草稿或服务端原始消息。</summary>
/// <param name="Input">交给解释服务的最小投影。</param>
/// <param name="Meaning">已经核对格式的回答。</param>
public sealed record Interpretation(MeaningInput Input, Meaning Meaning);

/// <summary>受信应用的长期角色会话，支持手动思考和有界的自主运行。</summary>
/// <remarks>同一会话内的手动思考共享在途任务。每个应用的每个角色同时只允许一个会话驱动。多人按共同边界推进。</remarks>
public sealed partial class MindSession : IAsyncDisposable
{
    // 一个应用可以先后重建会话，但分段恢复不能同时移交两份时钟与解释权。
    private sealed class Driver(TimeProvider meter)
    {
        internal TimeProvider Meter { get; } = meter;
        internal int Busy;
        internal Outstanding? Unsettled;
        internal Task? Late;
        internal RoleJournal? Journal;

        // 额度归属于同一模拟角色。只有取得驱动权的操作读写计数，重建连接不能额外取得次数。
        // 服务分钟只限制请求密度，不参与逻辑时间推进。窗口与同刻限制各自独立，失败也计入。
        private readonly Queue<long> _minute = new();
        private long _turn;
        private int _attempts;
        private long _instant = -1;
        private int _burst;

        internal bool Permit(long turn, long instant)
        {
            if (_turn != turn) { _turn = turn; _attempts = 0; }
            if (_instant != instant) { _instant = instant; _burst = 0; }
            long now = Meter.GetTimestamp();
            while (_minute.TryPeek(out var t) && Meter.GetElapsedTime(t, now) >= TimeSpan.FromMinutes(1))
                _minute.Dequeue();
            if (_attempts >= 2 || _burst >= 8 || _minute.Count >= 24) return false;
            _minute.Enqueue(now);
            _attempts++;
            _burst++;
            return true;
        }
    }
    private static readonly ConditionalWeakTable<AvlsApplication, Dictionary<string, Driver>> Drivers = new();

    // 同一角色始终使用同一单调时间源。角色之间的调用限额与原始对话互不共享。
    private static Driver BindDriver(AvlsApplication app, string member, TimeProvider? serviceClock)
    {
        var group = Drivers.GetValue(app, _ => new(StringComparer.Ordinal));
        lock (group)
        {
            if (!group.TryGetValue(member, out var driver))
                group.Add(member, driver = new(serviceClock ?? TimeProvider.System));
            if (serviceClock is not null && !ReferenceEquals(driver.Meter, serviceClock))
                throw new InvalidOperationException("同一角色不能更换服务计时来源。");
            return driver;
        }
    }

    private readonly string _member;

    private readonly AvlsApplication _app;
    private readonly Driver _driver;
    private readonly CapabilityClient _actor;
    private readonly CapabilityClient _director;
    private readonly ICharacter? _character;
    private readonly IPlanningCharacter? _planner;
    private readonly IMeaningInterpreter? _interpreter;
    private readonly CancellationTokenSource _stop = new();
    private readonly object _gate = new();
    private Task? _flight;
    private bool _closed;

    private sealed record Outstanding(CapabilityClient Owner, WorkRef Work);

    /// <summary>从受信应用取得两个不同的受限客户端，角色只收到字符串。</summary>
    /// <param name="app">已按 actor 与 director 授权的应用。</param>
    /// <param name="character">无运行权限的角色服务，由外层负责生命周期。</param>
    /// <param name="interpreter">独立的语义服务。要求语义解释却没有装配时保留原句，禁止替代执行。</param>
    /// <param name="scope">在多人装配中绑定实际成员。留空沿用原单人入口。</param>
    /// <param name="serviceClock">只计量服务分钟的单调时间源。默认继承本应用的设置，首次装配默认用系统计时。</param>
    /// <exception cref="ArgumentNullException">没有提供角色或应用。</exception>
    /// <exception cref="InvalidOperationException">显式更换本应用已经绑定的服务计时来源。</exception>
    public MindSession(AvlsApplication app, ICharacter character, IMeaningInterpreter? interpreter = null,
        TimeProvider? serviceClock = null, PluginScope? scope = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        _app = app;
        _member = scope?.Name ?? "";
        _actor = app.Client(scope?.Member("actor") ?? "actor");
        _director = app.Client(scope?.Member("director") ?? "director");
        _character = character ?? throw new ArgumentNullException(nameof(character));
        _interpreter = interpreter;
        _driver = BindDriver(app, _member, serviceClock);
    }

    /// <summary>启用分区观察和工作便签，仍只允许本人通过原来的自然语言入口提交行动。</summary>
    /// <param name="app">包含认知、编排和驱动身份的应用。</param>
    /// <param name="planner">只有主观文字视野的规划角色。</param>
    /// <param name="interpreter">与角色隔离的语义解释者。</param>
    /// <param name="budget">跨轮原始历史的轮数、字节与逻辑时间预算，由应用选择。</param>
    /// <param name="thinking">仅为角色通道请求原生思考。解释方始终使用自己的独立输入。</param>
    /// <param name="keepHistory">关闭时不携带跨轮原文，保留本轮工具和 Mind 已核实的进度。</param>
    /// <param name="scope">在多人装配中绑定实际成员。留空沿用原单人入口。</param>
    /// <param name="serviceClock">仅用于服务请求密度计量，离线重演可在首次装配时提供独立的单调时间源。</param>
    /// <exception cref="ArgumentNullException">缺少应用、规划角色或独立解释者。</exception>
    /// <exception cref="ArgumentOutOfRangeException">历史预算不合法。</exception>
    /// <exception cref="InvalidOperationException">显式更换本应用已经绑定的服务计时来源。</exception>
    public MindSession(AvlsApplication app, IPlanningCharacter planner, IMeaningInterpreter interpreter,
        HistoryBudget? budget = null, bool thinking = false, bool keepHistory = true, TimeProvider? serviceClock = null, PluginScope? scope = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        _app = app;
        _member = scope?.Name ?? "";
        _actor = app.Client(scope?.Member("actor") ?? "actor");
        _director = app.Client(scope?.Member("director") ?? "director");
        _planner = planner ?? throw new ArgumentNullException(nameof(planner));
        _interpreter = interpreter ?? throw new ArgumentNullException(nameof(interpreter));
        _thinking = thinking;
        if (keepHistory)
        {
            _historyBudget = budget ?? new();
            // 配置错误在装配时发现。直到真正获得驱动并请求角色之前，不切换本应用的历史。
            _initialJournal = new(_historyBudget, thinking);
        }
        _driver = BindDriver(app, _member, serviceClock);
    }

    /// <summary>核对前次安排，在有有效观察时调用角色并提交一句话。</summary>
    /// <param name="cancellation">仅控制本调用方等待，不撤回共享的已接纳工作。</param>
    /// <returns>本次共享操作的调度侧记录。</returns>
    /// <exception cref="ObjectDisposedException">会话已经关闭。</exception>
    /// <exception cref="OperationCanceledException">本次等待被取消。</exception>
    /// <exception cref="InvalidOperationException">此应用已有另一项驱动操作。</exception>
    public Task<Cycle> ThinkAsync(CancellationToken cancellation = default)
    {
        cancellation.ThrowIfCancellationRequested();
        return StartOperation(() => RunOnceAsync(_stop.Token), share: true).WaitAsync(cancellation);
    }

    private Task<T> StartOperation<T>(Func<Task<T>> work, bool share = false)
    {
        TaskCompletionSource<T> start;
        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_closed, this);
            if (share && _flight is Task<T> current) return current;
            if (Interlocked.CompareExchange(ref _driver.Busy, 1, 0) != 0)
                throw new InvalidOperationException("本应用已有其他角色驱动正在运行。");
            start = new(TaskCreationOptions.RunContinuationsAsynchronously);
            _flight = start.Task;
        }
        // 先公布共享任务再在锁外进入插件或网络。同步完成的离线实现也不会在锁中回调。
        _ = RunAsync(start, work);
        return start.Task;
    }

    private async Task RunAsync<T>(TaskCompletionSource<T> promise, Func<Task<T>> work)
    {
        T? result = default;
        Exception? error = null;
        try { result = await work().ConfigureAwait(false); }
        catch (Exception ex) { error = ex; }
        // 任务续体强制异步，锁内只发布结果和释放名额。已完成的等待者立即再次调用时不会复用旧轮。
        lock (_gate)
        {
            _flight = null;
            Volatile.Write(ref _driver.Busy, 0);
            if (error is null) promise.TrySetResult(result!);
            else promise.TrySetException(error);
        }
    }

    private bool PreviousSettled()
    {
        if (_driver.Unsettled is not { } request) return true;
        if (request.Owner.Inspect(request.Work) is not (WorkState.Committed or WorkState.Rejected or WorkState.Cancelled))
            return false;
        _driver.Unsettled = null;
        return true;
    }

    private async Task<Cycle> RunOnceAsync(CancellationToken cancellation, ReplySlot? slot = null)
    {
        // 1. 没有明确结算的工作不再发起新决定。没有感知时完全跳过网络。
        if (!PreviousSettled()) return new("Unsettled", 0, "", "");
        if (_driver.Late is { IsCompleted: false }) return new("Limited", 0, "", "");
        _driver.Late = null;
        var prep = await _director.ExecuteAsync(new("lc.dm.prepare")).ConfigureAwait(false);
        if (prep.Status != CallStatus.Committed || !prep.HasResult)
        {
            if (prep.Work is { } work && prep.Status != CallStatus.Rejected) _driver.Unsettled = new(_director, work);
            return new(prep.Status.ToString(), 0, "", "");
        }
        if (!prep.Result.GetBoolean()) return new("Idle", 0, "", "");
        var view = _actor.Query(new("lc.mind.observe"));
        if (!view.HasResult) return new(view.Status.ToString(), 0, "", "");
        var o = view.Result.ReadAs<Observation>();
        if (o.Turn == 0) return new("Stale", 0, "", "");
        // 有效的原话一旦交给编排方，解释重试不能再次改变角色的任务或回答。
        var pending = Request();
        if (!_driver.Permit(o.Turn, view.Now.Ticks)) return new("Limited", o.Turn, "", "");
        if (pending.Turn > 0) return await InterpretAsync(o, pending, cancellation, slot).ConfigureAwait(false);
        var journal = OpenJournal();

        // 2. 网络在事务之外，服务侧故障只反馈给驱动者。角色看不到凭据、诊断、轮号或原始状态。
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        deadline.CancelAfter(TimeSpan.FromSeconds(75));
        string text;
        AgendaEdit? note = null;
        PromptTurn? transcript = null;
        try
        {
            deadline.Token.ThrowIfCancellationRequested();
            if (_planner is not null)
            {
                var desk = _director.Query(new("lc.mind.desk"));
                if (!desk.HasResult || desk.Result.ReadAs<MindDesk>() is not { } p || p.Turn != o.Turn)
                    return new("Stale", o.Turn, o.Text, "");
                if (p.Prepared is { } prepared) text = prepared;
                else
                {
                    var personal = new RoleView(p.Persona, p.Senses, p.Feedback, p.Memories, p.Prospects,
                        p.Choices, p.Recent, p.Memos, p.Earlier, p.Plan, p.Mode, p.Unclear)
                    {
                        Prompts = Prompts(), Thinking = _thinking, CanName = p.CanName, PriorityToName = p.PriorityToName,
                        Basis = p.Basis, Outlook = p.Outlook, Person = p.Person,
                        Exchange = journal is null ? null : new(journal.Read(_director, view.Now.Ticks))
                    };
                    var call = _planner.DecideAsync(personal, o.Verifying, deadline.Token);
                    _driver.Late = call;
                    var decision = await call.WaitAsync(deadline.Token).ConfigureAwait(false);
                    text = decision.Text.Trim();
                    note = decision.Note;
                    transcript = personal.Exchange?.Take(decision);
                    if ((o.Verifying || o.Watching || o.Preference is not null) && note is not null)
                        return new("InvalidReply", o.Turn, o.Text, "");
                }
            }
            else
            {
                var actor = _character is Character plain ? plain.Bind(Prompts()) : _character!;
                var call = (o.Watching || o.Preference is not null) && actor is IEngagedCharacter busy
                    ? busy.WeighAsync(o.Text, o.Preference ?? "", o.CanPause, deadline.Token)
                    : o.Verifying && actor is IReviewingCharacter reviewer
                    ? reviewer.ReviewAsync(o.Text, deadline.Token)
                    : actor.DecideAsync(o.Text, deadline.Token);
                _driver.Late = call;
                text = await call.WaitAsync(deadline.Token).ConfigureAwait(false);
            }
            _driver.Late = null;
            deadline.Token.ThrowIfCancellationRequested();
            if (string.IsNullOrWhiteSpace(text) || text.Length > 200 ||
                text.Any(c => char.IsControl(c) || c is '\u2028' or '\u2029'))
                return new("InvalidReply", o.Turn, o.Text, "");
        }
        catch (OperationCanceledException)
        {
            // 第三方角色可能忽略取消。只等待服务预算，遗留任务的回答不能补交，也不能堆叠新调用。
            ObserveLateFailure();
            return new("Cancelled", o.Turn, o.Text, "");
        }
        catch (HttpRequestException e)
        {
            return new(e.StatusCode is { } code ? $"HTTP-{(int)code}" : "Network", o.Turn, o.Text, "");
        }
        catch (Exception ex) when (ex is JsonException or InvalidDataException)
        {
            return new("InvalidReply", o.Turn, o.Text, "");
        }

        // 3. 主观便签先挂在原窗口上。这里即使预算用尽，恢复也只会提交同一句话，不再次调用角色。
        if (slot is not null)
        {
            await slot.BeforeIntent().ConfigureAwait(false);
            if (cancellation.IsCancellationRequested) return new("Cancelled", o.Turn, o.Text, "");
        }
        if (transcript is not null) journal?.Stage(o.Turn, view.Now.Ticks, text, transcript);
        if (note is not null)
        {
            var thought = new ThoughtNote(note.Memo, note.Edit, note.Goal, [.. note.Steps], note.Title, note.Outlook, note.Judgment);
            var staged = await _director.ExecuteAsync(new("lc.mind.stage_note"),
                new { turn = o.Turn, text, note = thought }).ConfigureAwait(false);
            if (staged.Status != CallStatus.Committed)
            {
                if (staged.Work is { } work && staged.Status != CallStatus.Rejected) _driver.Unsettled = new(_director, work);
                return new(staged.Status.ToString(), o.Turn, o.Text, text);
            }
        }
        // 4. 原轮号与原文一起回送，服务超时不得撤销已提交的尝试或把旧回答重新绑定到新窗口。
        if (cancellation.IsCancellationRequested) return new("Cancelled", o.Turn, o.Text, "");
        var submitted = await _actor.ExecuteAsync(new("lc.dm.intend"), new { turn = o.Turn, text }).ConfigureAwait(false);
        if (submitted.Work is { } workRef && submitted.Status is not (CallStatus.Committed or CallStatus.Rejected))
            _driver.Unsettled = new(_actor, workRef);
        if (submitted.Status == CallStatus.Committed)
        {
            var next = Request();
            if (next.Turn > 0)
                return next.Text == text.Trim() ? await InterpretAsync(o, next, cancellation, slot).ConfigureAwait(false)
                    : new("Stale", o.Turn, o.Text, text);
        }
        return new(submitted.Status.ToString(), o.Turn, o.Text, text, Verifying: o.Verifying);
    }

    /// <summary>只核对当前安排，供受信驱动在时间推进之后取得真实阶段。</summary>
    /// <returns>独立于模型的提交与结果证据。</returns>
    /// <exception cref="InvalidOperationException">核对根没有提交。</exception>
    /// <exception cref="ObjectDisposedException">会话已经关闭。</exception>
    public Task<Review> ReconcileAsync() => StartOperation(async () =>
    {
        if (!PreviousSettled()) throw new InvalidOperationException("上次工作仍未确认。");
        var r = await ReconcileCoreAsync().ConfigureAwait(false);
        if (r.Status != CallStatus.Committed || !r.HasResult) throw new InvalidOperationException("核对未提交。");
        return r.Result.ReadAs<Review>();
    });

    private async Task<CallResult<JsonElement>> ReconcileCoreAsync()
    {
        var result = await _director.ExecuteAsync(new("lc.dm.reconcile")).ConfigureAwait(false);
        if (result.Work is { } work && result.Status is not (CallStatus.Committed or CallStatus.Rejected))
            _driver.Unsettled = new(_director, work);
        return result;
    }

    /// <summary>阻止新调用，在锁外取消服务并等待正在提交的操作。</summary>
    /// <returns>最后一次共享任务完成后的释放。</returns>
    public async ValueTask DisposeAsync()
    {
        Task? flight;
        lock (_gate)
        {
            if (_closed) return;
            _closed = true;
            flight = _flight;
        }
        await _stop.CancelAsync().ConfigureAwait(false);
        try { if (flight is not null) await flight.ConfigureAwait(false); }
        finally { _stop.Dispose(); }
    }
}
