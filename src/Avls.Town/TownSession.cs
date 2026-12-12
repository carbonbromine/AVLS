// ============================================================================
// 模块分层：Application - 街区运行（Avls.Town）
// 文件职责：在内核边界之间等待人物选择，先耗尽同刻工作再交付观察。记录已提交的输入和审计事件。
// ============================================================================

using Avls.Activities;
using Avls.Decisions;
using Avls.Framework;
using Avls.LifeCore;
using Avls.LifeModel;
using Avls.WorldCore;

namespace Avls.Town;

/// <summary>一次已接受的决定及其输入视角。仅用于诊断和复现实验。</summary>
/// <param name="View">提交时的个人视角。</param>
/// <param name="Proposal">采用的提案，只有意图进入内核。</param>
/// <param name="EntryId">对应的活动开始记录。</param>
public sealed record Frame(Perspective View, Proposal Proposal, long EntryId);

/// <summary>单驱动的应用门面。记录每次已经提交的决定，以便在相同初态下脱离网络重演。</summary>
/// <remarks>逐个等待异步操作结束。审计投影仅供可信调用方查看，不可作为决策器输入。历史随时长增长。</remarks>
public sealed partial class TownSession : IAsyncDisposable
{
    private readonly Scenario _config;
    private readonly string? _extensions;
    private readonly AvlsApplication _app;
    private readonly CapabilityClient _audit;
    private readonly List<Entry> _events = [];
    private readonly List<Frame> _frames = [];
    private readonly Dictionary<(string Actor, long Memory), long> _origins = [];
    private int _driving;

    private TownSession(Scenario config, AvlsApplication app, string? extensions)
    {
        _config = config;
        _extensions = extensions;
        _app = app;
        _audit = app.Client("audit");
    }

    /// <summary>装配并启动新街区，启动故障不遗留运行资源。</summary>
    /// <param name="scenario">只包含初始条件的场景。</param>
    /// <param name="modules">可选活动工厂，每次启动独立装配。</param>
    /// <returns>由调用方使用 await using 管理的运行实例。</returns>
    /// <exception cref="ArgumentException">初态或活动扩展配置不合法。</exception>
    public static async Task<TownSession> StartAsync(Scenario scenario, params ActivityModule[] modules)
    {
        var frozen = scenario.Freeze();
        var extensions = Composition.Signature(modules);
        var app = Composition.Build(frozen, modules);
        try
        {
            await app.StartAsync().ConfigureAwait(false);
            return new(frozen, app, extensions);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>唯一的当前逻辑时刻。</summary>
    /// <value>自街区第一天零点起算的时间，包含已推进的完整天数。</value>
    public TimeSpan Now => _app.Now;
    /// <summary>可信观察者的因果日志副本，包含角色不知道的事件。批量访问时保存本次返回值。</summary>
    /// <value>按发布序排列的已提交事件，新会话为空。</value>
    public IReadOnlyList<Entry> Events => _events.Select(Copy).ToArray();
    /// <summary>已被接收的决定副本，不包括自动继续或习惯。批量访问时保存本次返回值。</summary>
    /// <value>每一帧含当时的本人视角、外部答复和开始活动的证据编号。</value>
    public IReadOnlyList<Frame> Frames => _frames.Select(Copy).ToArray();
    /// <summary>用于核对活动中断是否真正撤销了预约。</summary>
    /// <value>本应用所有尚未消费或撤销的已排工作总数。</value>
    public int Pending => _app.PendingWorkCount;

    // 对外的审计投影也要隔离可变数组。否则一次可视化排序或摘要整理就可能改变以后的重放结果。
    private static Entry Copy(Entry e) => e with { Fact = e.Fact with { Parents = e.Fact.Parents.ToArray() } };

    private static Frame Copy(Frame frame)
    {
        var view = frame.View;
        var scene = view.Scene;
        return frame with { View = view with
        {
            Scene = scene with
            {
                Items = scene.Items.ToArray(), Peers = scene.Peers.ToArray(),
                Map = scene.Map.Select(p => p with { Services = p.Services.ToArray() }).ToArray()
            },
            Needs = view.Needs.ToArray(), Observations = view.Observations.ToArray(), Offers = view.Offers.ToArray(),
            Memories = view.Memories.Select(m => m with { Sources = m.Sources.ToArray() }).ToArray()
        } };
    }

    private static T Checked<T>(CallResult<T> result) => result.HasResult ? result.Result! :
        throw new InvalidOperationException($"模拟查询失败，状态 {result.Status}。");

    /// <summary>查询当前认知机会，忙碌者不会重复收到提示。</summary>
    /// <param name="actor">事先注册的角色。</param>
    /// <returns>个人视角，正在进行活动时为空。</returns>
    public Perspective? Observe(string actor) => Checked(_app.Client(actor).Query<Perspective?>("life.observe"));

    /// <summary>审计所有物件的真实位置、所有权和库存。</summary>
    /// <returns>独立的世界快照。</returns>
    public Inventory World() => Checked(_audit.Query<Inventory>("world.inspect"));

    /// <summary>核对转账和金额守恒。</summary>
    /// <returns>账本副本。</returns>
    public Ledger Accounts() => Checked(_audit.Query<Ledger>("bank.inspect"));

    /// <summary>审计工作错误和检出数。</summary>
    /// <param name="actor">被观察者。</param>
    /// <returns>工作私有进度副本。</returns>
    public Job Job(string actor) => Inspect<Job>("work.inspect", actor);

    /// <summary>检查某人的电子手记，包括尚未整理的观察素材。</summary>
    /// <param name="actor">记录者的主体标识。</param>
    /// <returns>当前手记的独立副本。</returns>
    public Notebook Notebook(string actor) => Inspect<Notebook>("notes.inspect", actor);

    /// <summary>复核正在绘制的图卡、已完成数量和最近展示的作品。</summary>
    /// <param name="actor">图卡的作者。</param>
    /// <returns>个人图册的独立进度副本。</returns>
    public Album Album(string actor) => Inspect<Album>("notes.album", actor);

    /// <summary>核对当前活动。</summary>
    /// <param name="actor">被观察者。</param>
    /// <returns>当下轮次和前台活动。</returns>
    public ActivityStatus Status(string actor) => Inspect<ActivityStatus>("life.inspect", actor);

    /// <summary>核对个人经历、信念与反思的关联。</summary>
    /// <param name="actor">记忆持有人。</param>
    /// <returns>保留中的记忆副本。</returns>
    public Memory[] Memories(string actor) => Inspect<Memory[]>("memory.inspect", actor);

    /// <summary>在已提交的审计中查一次亲历或信念的出处。即使后来忘了它，仍可复核原记录。</summary>
    /// <param name="actor">记忆的持有人，不同人物的个人编号可能相同。</param>
    /// <param name="memoryId">本人记忆序号。复核一条印象时，分别传入它的各个 Sources。</param>
    /// <returns>对应的全局事件号。前情、印象本身及没有记录的编号返回空。</returns>
    public long? MemoryOrigin(string actor, long memoryId) =>
        _origins.TryGetValue((actor, memoryId), out long id) ? id : null;

    /// <summary>查看性格和适应情况。</summary>
    /// <param name="actor">被观察者。</param>
    /// <returns>稳定角色卡和当前短期状态。</returns>
    public Personality Personality(string actor) => Inspect<Personality>("persona.self", actor);

    /// <summary>核对隐藏病程。</summary>
    /// <param name="actor">被观察者。</param>
    /// <returns>客观负担与下一阈值。</returns>
    public CourseReport Course(string actor) => Inspect<CourseReport>("illness.inspect", actor);

    private T Inspect<T>(string query, string actor) => Checked(_audit.Query<T>(query, new ActorRef(actor)));

    // 只允许一个驱动者推进或接收模型回答。禁止两个驱动者的日志收集、查验与决定顺序相互穿插。
    private void Enter()
    {
        if (Interlocked.CompareExchange(ref _driving, 1, 0) != 0)
            throw new InvalidOperationException("同一街区正在接受另一项操作。");
    }

    /// <summary>手动为一个已读轮次提交意图。旧轮次拒绝，不能因此写入记忆。</summary>
    /// <param name="view">此前取得的个人观察，仅使用绑定的主体、时刻和轮次。</param>
    /// <param name="intent">角色希望做的事。</param>
    /// <returns>已提交为真，业务拒绝为假。</returns>
    /// <exception cref="InvalidOperationException">另一操作正在驱动会话或结算发生协议故障。</exception>
    public async Task<bool> TryAsync(Perspective view, Intent intent)
    {
        Enter();
        try { return await SubmitAsync(view, new(intent)).ConfigureAwait(false); }
        finally { Volatile.Write(ref _driving, 0); }
    }

    private async Task<bool> SubmitAsync(Perspective view, Proposal proposal)
    {
        // 接纳条件与重放一致，拒绝没有来源的提案，避免生成当场就无法重演的记录。
        if (proposal?.Intent?.Act is null || proposal.Intent.Belief is null ||
            string.IsNullOrWhiteSpace(proposal.By) || proposal.Note is null) return false;
        // 重新读取可信副本用于存证，外部策略即便改写输入数组也无法伪造目录或污染回放记录。
        var actual = Observe(view.Actor);
        if (actual is null || actual.Turn != view.Turn || actual.At != view.At) return false;
        var receipt = await _app.Client(view.Actor).ExecuteAsync("life.intend",
            new { view.Turn, view.At, proposal.Intent }).ConfigureAwait(false);
        if (receipt.Status is CallStatus.Rejected or CallStatus.InvalidInput) return false;
        if (receipt.Status != CallStatus.Committed)
            throw new InvalidOperationException($"意图结算失败，状态 {receipt.Status}。");
        Collect();
        // 决定之后提供者还可能立即登记出发。将视角绑定到真正的决定，不能误绑到出发或其他结果。
        _frames.Add(new(actual, proposal, _events.Last(e => e.Source == "life" && e.Fact.Kind == "decision").Id));
        return true;
    }

    /// <summary>推进到目标时刻，空闲时可选用人物策略。终点不提前做下一轮决定。</summary>
    /// <param name="target">不早于当前的绝对逻辑时刻。</param>
    /// <param name="policy">为空时只兑现已有活动和自主变化。</param>
    /// <param name="ct">在真实边界或模型等待处检查取消，已接纳的根不会半途撤销。</param>
    /// <returns>目标时刻的同刻活动全部处理后完成。</returns>
    /// <exception cref="ArgumentOutOfRangeException">目标早于当前时刻。</exception>
    /// <exception cref="OperationCanceledException">外部取消或会话正在关闭。</exception>
    /// <exception cref="InvalidOperationException">重叠驱动、非法提案、内核阻塞或审计记录缺失。</exception>
    public async Task RunUntilAsync(TimeSpan target, IPolicy? policy = null, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(target, Now);
        Enter();
        try
        {
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct, _app.Stopping);
            while (Now < target)
            {
                stop.Token.ThrowIfCancellationRequested();
                if (policy is not null)
                {
                    foreach (var person in _config.People)
                    {
                        if (Observe(person.Id) is not { } view) continue;
                        var choice = await policy.ChooseAsync(view, stop.Token).ConfigureAwait(false);
                        stop.Token.ThrowIfCancellationRequested();
                        if (!await SubmitAsync(view, choice).ConfigureAwait(false))
                            throw new InvalidOperationException("策略未能提供合法意图。");
                    }
                }
                await BoundaryAsync(target).ConfigureAwait(false);
            }
        }
        finally { Volatile.Write(ref _driving, 0); }
    }

    private async Task BoundaryAsync(TimeSpan target)
    {
        // 1. 每次最多一个真实内核边界。没有任何每分钟轮询或第二条时间线。
        var before = Now;
        await StepAsync(target).ConfigureAwait(false);
        if (Now <= before) throw new InvalidOperationException("逻辑时钟没有取得进展。");

        // 2. 同刻预测与到期事务可能分别提交，必须全部处理后才允许外部推理。
        while (await StepAsync(Now).ConfigureAwait(false) == CallStatus.BudgetExhausted) { }
    }

    private async Task<CallStatus> StepAsync(TimeSpan target)
    {
        var step = await _app.AdvanceToAsync(target).ConfigureAwait(false);
        if (step.Status is not (CallStatus.Succeeded or CallStatus.BudgetExhausted) || _app.Blocked is not null)
            throw new InvalidOperationException($"模拟在 {Now} 停止，状态 {step.Status}，预算 {step.Limit}。");
        if (step.Commits.Count > 0) Collect();
        return step.Status;
    }

    private void Collect()
    {
        long after = _events.Count;
        var batch = Checked(_audit.Query<Entry[]>("trace.since", new { after }));
        foreach (var fact in batch)
        {
            if (fact.Id != _events.Count + 1L) throw new InvalidOperationException("未及时取得审计窗口，记录存在缺口。");
            if (fact.MemoryId > 0) _origins.Add((fact.Fact.Actor, fact.MemoryId), fact.Id);
            _events.Add(fact);
        }
    }

    /// <summary>关闭当前实例，并向正在等待的决策器传播停止信号。</summary>
    /// <returns>释放驱动租约后完成。</returns>
    public ValueTask DisposeAsync() => _app.DisposeAsync();
}
