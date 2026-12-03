// ============================================================================
// 模块分层：Layer 2 - 模块事务视图 (Avls.Kernel.Hosting)
// 文件职责：将单次回调限制在一个草稿与宿主绑定的状态作用域，不直接发布写入。
// ============================================================================

using System.Buffers.Binary;
using System.Collections.Immutable;
using System.Text.Json;
using Avls.Kernel.Common;
using Avls.Kernel.Operations;

namespace Avls.Kernel.Hosting;

/// <summary>已提交状态项及该项最后一次写入的全局 revision。</summary>
/// <param name="Revision">状态项最后一次写入对应的运行时版本。</param>
/// <param name="Value">不透明只读 JSON；从文档中克隆后才进入状态。</param>
public sealed record RuntimeStateEntry(long Revision, JsonElement Value);

internal readonly record struct RuntimeStateKey(NamespaceId Owner, string LocalKey);

internal sealed record RuntimeTimer(long Sequence, DateTimeOffset DueAt, RuntimeCommand Command);

internal sealed class RuntimeDraft(RuntimeSnapshot before, DateTimeOffset now, int depth, int factLimit,
    Func<NamespaceId, string, bool> hasHandler, ImmutableHashSet<RuntimePlanGrant> grants)
{
    internal RuntimeSnapshot Before { get; } = before;
    internal DateTimeOffset Now { get; } = now;
    internal long Revision { get; } = checked(before.Revision + 1);
    internal int Depth { get; } = depth;
    internal int FactLimit { get; } = factLimit;
    internal Func<NamespaceId, string, bool> HasHandler { get; } = hasHandler;
    internal ImmutableHashSet<RuntimePlanGrant> Grants { get; } = grants;
    internal OperationLedger Ledger { get; set; } = before.Ledger;
    internal OperationPlanResult? RejectedPlan { get; set; }
    internal ImmutableDictionary<RuntimeStateKey, RuntimeStateEntry> States { get; set; } = before.States;
    internal ImmutableDictionary<RuntimeStateKey, RuntimeTimer> Timers { get; set; } = before.Timers;
    internal long TimerSequence { get; set; } = before.TimerSequence;
    internal List<RuntimeFact> Facts { get; } = [];
}

/// <summary>仅在同步命令处理回调内有效的写入视图。</summary>
/// <remarks>先读自己的草稿；其他模块可经 BaseSnapshot 读取，但不能写入。草稿未获提交时全部写入丢弃。</remarks>
public sealed partial class RuntimeTransaction
{
    private readonly RuntimeDraft _draft;
    private readonly Guid? _commandId;
    private readonly int _threadId = Environment.CurrentManagedThreadId;
    private bool _active = true;

    internal RuntimeTransaction(RuntimeDraft draft, NamespaceId owner, Guid? commandId = null)
    {
        _draft = draft;
        _commandId = commandId;
        Owner = owner;
    }

    /// <summary>宿主绑定的状态所属模块。</summary>
    public NamespaceId Owner { get; }

    /// <summary>事务开始时已提交的跨模块只读视图，不含草稿。</summary>
    public RuntimeSnapshot BaseSnapshot => _draft.Before;

    /// <summary>本次处理的逻辑时刻；不是墙钟，也不使用迟到输入的原始时间倒推。</summary>
    public DateTimeOffset Now => _draft.Now;

    /// <summary>读取当前模块状态，优先返回草稿中的已暂存写入。</summary>
    /// <param name="key">本地稳定状态键。</param>
    /// <returns>可为空的状态项；空表示键不存在或已删除。</returns>
    /// <exception cref="InvalidOperationException">不在原回调期间或从其他线程使用。</exception>
    /// <exception cref="ArgumentException">本地键非法。</exception>
    public RuntimeStateEntry? ReadState(string key)
    {
        EnsureActive();
        return _draft.States.GetValueOrDefault(Key(key));
    }

    /// <summary>在当前模块内暂存新增或更新，不直接提交。</summary>
    /// <param name="key">本地稳定状态键。</param>
    /// <param name="value">需要克隆的不透明 JSON。</param>
    /// <exception cref="InvalidOperationException">不在原回调期间或从其他线程使用。</exception>
    /// <exception cref="ArgumentException">本地键或 JSON 非法。</exception>
    public void SetState(string key, JsonElement value)
    {
        EnsureActive();
        var entry = new RuntimeStateEntry(_draft.Revision, RuntimeCommand.CloneJson(value, nameof(value)));
        _draft.States = _draft.States.SetItem(Key(key), entry);
    }

    /// <summary>在当前模块内暂存移除；不存在时无副作用。</summary>
    /// <param name="key">本地稳定状态键。</param>
    /// <exception cref="InvalidOperationException">不在原回调期间或从其他线程使用。</exception>
    /// <exception cref="ArgumentException">本地键非法。</exception>
    public void RemoveState(string key)
    {
        EnsureActive();
        _draft.States = _draft.States.Remove(Key(key));
    }

    /// <summary>暂存本模块一次性定时器；生效后在首个到期边界路由到本模块命令。</summary>
    /// <param name="key">本模块内唯一的稳定定时器标识。</param>
    /// <param name="dueAt">必须严格晚于当前事务逻辑时间；UTC 比较。</param>
    /// <param name="commandName">本模块已注册的命令名。</param>
    /// <param name="payload">可选深克隆 JSON。</param>
    /// <returns>暂存成功为 true；到期不合法、标识占用或命令缺失为 false，草稿不变。</returns>
    /// <exception cref="ArgumentException">本地键、命令名称或载荷非法。</exception>
    /// <exception cref="InvalidOperationException">不在原同步回调期间使用。</exception>
    public bool TryScheduleTimer(string key, DateTimeOffset dueAt, string commandName, JsonElement? payload = null)
    {
        EnsureActive();
        var scopedKey = Key(key);
        var name = RuntimeCommand.RequireKey(commandName, nameof(commandName));
        var due = dueAt.ToUniversalTime();
        if (due <= Now || _draft.Timers.ContainsKey(scopedKey) || !_draft.HasHandler(Owner, name))
            return false;

        // 定时器标识与注册序号同一草稿提交；不用随机数，重放时内部命令标识稳定。
        var sequence = checked(_draft.TimerSequence + 1);
        Span<byte> id = stackalloc byte[16];
        id.Clear();
        BinaryPrimitives.WriteInt64BigEndian(id, sequence);
        id[15] = 1;
        var command = new RuntimeCommand(new Guid(id), name, payload: payload, occurredAt: due);
        _draft.Timers = _draft.Timers.Add(scopedKey, new RuntimeTimer(sequence, due, command));
        _draft.TimerSequence = sequence;
        return true;
    }

    /// <summary>暂存取消本模块内的一次性定时器。</summary>
    /// <param name="key">已经注册的本地定时器标识。</param>
    /// <returns>存在并暂存移除时为 true。</returns>
    /// <exception cref="ArgumentException">定时器标识非法。</exception>
    /// <exception cref="InvalidOperationException">不在原同步回调期间使用。</exception>
    public bool CancelTimer(string key)
    {
        EnsureActive();
        var scopedKey = Key(key);
        if (!_draft.Timers.ContainsKey(scopedKey))
            return false;
        _draft.Timers = _draft.Timers.Remove(scopedKey);
        return true;
    }

    /// <summary>暂存一个只有成功提交后才可见的事实。</summary>
    /// <param name="topic">带当前模块前缀和非空后缀的通用主题。</param>
    /// <param name="schemaVersion">正整数载荷版本。</param>
    /// <param name="payload">可选不透明 JSON；入口深克隆。</param>
    /// <param name="correlationId">可选关联标识，仅用于上层追踪。</param>
    /// <exception cref="ArgumentException">主题不归当前模块所有，或 JSON 不合法。</exception>
    /// <exception cref="ArgumentOutOfRangeException">schema 版本不为正。</exception>
    /// <exception cref="InvalidOperationException">不在原同步回调期间使用，或单次事实预算不足。</exception>
    public void PublishFact(string topic, int schemaVersion = 1, JsonElement? payload = null, Guid? correlationId = null)
    {
        EnsureActive();
        var validTopic = RuntimeCommand.RequireKey(topic, nameof(topic));
        if (!Owner.OwnsTopic(validTopic))
            throw new ArgumentException("事实主题必须归属于绑定模块。", nameof(topic));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(schemaVersion);
        if (_draft.Facts.Count >= _draft.FactLimit)
            throw new RuntimeOutboxFullException();
        JsonElement? cloned = payload is { } json ? RuntimeCommand.CloneJson(json, nameof(payload)) : null;
        _draft.Facts.Add(new RuntimeFact(Owner, validTopic, Now, _draft.Revision, _draft.Facts.Count,
            schemaVersion, cloned, _commandId, correlationId));
    }

    internal void End() => _active = false;

    private RuntimeStateKey Key(string key) => new(Owner, RuntimeCommand.RequireKey(key, nameof(key)));

    private void EnsureActive()
    {
        if (Environment.CurrentManagedThreadId != _threadId || !_active)
            throw new InvalidOperationException("仅原同步处理回调可使用事务草稿。");
    }
}
