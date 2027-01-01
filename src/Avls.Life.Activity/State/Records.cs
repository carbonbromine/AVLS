// ============================================================================
// 模块分层：Domain / Plugin Layer - Activity（Avls.Life.Activity）
// 文件职责：集中保存私有记录、投影与去重槽。所有读写沿用事务帧，插件实例只保存符号。
// ============================================================================

using Avls.Framework;

namespace Avls.Life.Activity;

/// <summary>每步携带接纳时的决定和固定目标。改写未来时不能改变进行中的委托。</summary>
internal sealed record Planned(StepSpec Step, string Decision, string? Target);

/// <summary>仅保存白名单内的短标量文本，保留原 JSON 类型供同活动后继消费。</summary>
internal sealed record Output(string Path, string Json);

/// <summary>成功前缀的受限投影，同时防止新步骤撞用已执行的编号。</summary>
internal sealed record Completed(string StepId, Output[] Values);

/// <summary>首次排期前固定键，调用令牌只在本根业务帧内存在，正式会话须与提供方核对。</summary>
internal sealed record Attempt(long Key, long Token = 0, string? SessionId = null, bool Passive = false,
    Output[]? Values = null);

/// <summary>单活动一次只等待一种私有工作。代次只控制撤销，不能代替业务尝试键。</summary>
internal sealed record Wake(long Generation = 0, string Purpose = "", long Due = 0, string? Reservation = null,
    int Retries = 0, string State = "None");

/// <summary>等待条件与后续新段分离，追加时继续保留原有事实门槛。</summary>
internal sealed record Gate(string Source, string Fact, string Subject, long MinimumVersion, bool Reminded = false);

/// <summary>单活动有界队列，首项含进行中的会话。暂停保留队列，终态不再持有任何工作。</summary>
internal sealed record Plan(long Id, string Controller, long Revision, Phase Phase, string Reason,
    Planned[] Queue, StopSpec Stop, Completed[] Done, Wake Wake, Attempt? Attempt = null,
    Gate? Gate = null, string? LastStep = null, long LastKey = 0, string? ReceiptRef = null,
    string? LastDecision = null, string? ResultCode = null, long DispatchAt = -1, int DispatchCount = 0,
    string? ResourceBlock = null, OutcomeView? Last = null, long StopMinimumVersion = 1)
{
    /// <summary>控制者只能得到进展副本，预约、受保护参数和令牌都不进入结果。</summary>
    internal Progress View() => new(Id, Revision, Phase, Reason, Done.Length,
        Queue.FirstOrDefault()?.Step.StepId ?? LastStep, Attempt?.Key ?? LastKey,
        ReceiptRef, Wake.State, Gate?.Reminded ?? false, ResultCode, Reason == "Resources" ? ResourceBlock : null);
}

/// <summary>槽位允许尚未接纳活动，避免空状态顶层类型歧义。</summary>
internal sealed record Slot(Plan? Value);

/// <summary>总账记录分配归属，专属视图中剥离活动和提供者身份。</summary>
internal sealed record Allocation(long Id, string Provider, Grant Grant);

/// <summary>单角色分配真值与单调编号，不随活动槽位回收而复位。</summary>
internal sealed record Book(long LastId, long LastOperation, long GrantVersion, Allocation[] Allocations);

/// <summary>同一控制者近期的完整请求摘要与原接纳结果。</summary>
internal sealed record Entry(string Digest, Receipt Receipt);

/// <summary>高水位独立于可淘汰的回执，旧序号永不重新发行。</summary>
internal sealed record Window(long High, Entry[] Entries);

/// <summary>每个运行实例将符号解析为自己的句柄，状态从不缓存在对象字段中。</summary>
internal sealed class Store
{
    // 只把本区间确实占用的资源强度交给容量所有者。排队、暂停、被动会话不计入。
    internal readonly StateRef<int> Workload = StateRef.Define("workload", 0);
    internal readonly StateRef<Book> Ledger = StateRef.Define<Book>("ledger", new(0, 0, 0, []));
    internal readonly Dictionary<string, StateRef<Window>> Windows = new(StringComparer.Ordinal);
    internal readonly Dictionary<string, StateRef<GrantView>> Views = new(StringComparer.Ordinal);
    private readonly StateRef<Slot>[] _slots = Enumerable.Range(0, 16)
        .Select(i => StateRef.Define<Slot>($"plan_{i}", new(null))).ToArray();

    internal Store(string[] controllers, IEnumerable<ActionBinding> actions)
    {
        foreach (var name in controllers)
            Windows.Add(name, StateRef.Define<Window>($"window_{Windows.Count}", new(0, [])));
        foreach (var name in actions.Where(x => x.Continuous).Select(x => x.Provider).Distinct(StringComparer.Ordinal))
            Views.Add(name, StateRef.Define<GrantView>("alloc_" + name.Replace('.', '_'), new([])));
    }

    /// <summary>集合持有的状态显式注册一次，只给对应提供者一份投影的读权。</summary>
    internal void Register(PluginBuilder builder)
    {
        builder.RegisterState(Ledger);
        builder.RegisterState(Workload);
        foreach (var slot in _slots) builder.RegisterState(slot);
        foreach (var window in Windows.Values) builder.RegisterState(window);
        foreach (var (provider, view) in Views)
        {
            builder.RegisterState(view);
            builder.GrantRead(view, provider);
        }
    }

    /// <summary>按接纳序号枚举非空槽；每次从当前读视图取副本，不跨嵌套调用复用。</summary>
    internal Plan[] All(ReadStates states) => _slots.Select(s => states.Get(s).Value)
        .OfType<Plan>().OrderBy(p => p.Id).ToArray();

    /// <summary>持续参与只看时间段起点，槽回收顺序不能改变同一边界的记录顺序。</summary>
    internal IEnumerable<Plan> Before(TransactionStates states) => _slots.Select(s => states.GetBefore(s).Value)
        .OfType<Plan>().OrderBy(p => p.Id);

    /// <summary>只回收最早的终态记录，跨圈查询必须同时匹配真实编号。</summary>
    internal int Free(ReadStates states)
    {
        int index = -1;
        long earliest = long.MaxValue;
        for (int i = 0; i < _slots.Length; ++i)
        {
            var plan = states.Get(_slots[i]).Value;
            if (plan is null) return i;
            if (plan.Phase == Phase.Closed && plan.Id < earliest) (earliest, index) = (plan.Id, i);
        }
        return index;
    }

    internal Plan? Find(ReadStates states, long id) => All(states).FirstOrDefault(p => p.Id == id);

    /// <summary>遗失检测按完整编号读取根起点，防止混入当前帧新建的工作。</summary>
    internal Plan? AllBefore(TransactionStates states, long id) =>
        _slots.Select(s => states.GetBefore(s).Value).FirstOrDefault(p => p?.Id == id);

    /// <summary>仅创建时传入空闲位置，其他写入按完整身份重新定位。</summary>
    internal void Put(TransactionStates states, Plan plan, int? free = null)
    {
        var slot = free is int index ? _slots[index] : _slots.First(s => states.Get(s).Value?.Id == plan.Id);
        states.Set(slot, new(plan));
    }

    /// <summary>同一草稿内预留单调键。根拒绝时随首次排期回滚。</summary>
    internal Attempt Issue(TransactionStates states)
    {
        var book = states.Get(Ledger);
        long key = checked(book.LastOperation + 1);
        states.Set(Ledger, book with { LastOperation = key });
        return new(key);
    }
}
