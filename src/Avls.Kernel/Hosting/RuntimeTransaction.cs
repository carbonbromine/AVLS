// ============================================================================
// 模块分层：Layer 2 - 模块事务视图 (Avls.Kernel.Hosting)
// 文件职责：将单次回调限制在一个草稿与宿主绑定的状态作用域，不直接发布写入。
// ============================================================================

using System.Collections.Immutable;
using System.Text.Json;
using Avls.Kernel.Common;

namespace Avls.Kernel.Hosting;

/// <summary>已提交状态项及该项最后一次写入的全局 revision。</summary>
/// <param name="Revision">状态项最后一次写入对应的运行时版本。</param>
/// <param name="Value">不透明只读 JSON；从文档中克隆后才进入状态。</param>
public sealed record RuntimeStateEntry(long Revision, JsonElement Value);

internal readonly record struct RuntimeStateKey(NamespaceId Owner, string LocalKey);

internal sealed class RuntimeDraft(RuntimeSnapshot before, DateTimeOffset now)
{
    internal RuntimeSnapshot Before { get; } = before;
    internal DateTimeOffset Now { get; } = now;
    internal long Revision { get; } = checked(before.Revision + 1);
    internal ImmutableDictionary<RuntimeStateKey, RuntimeStateEntry> States { get; set; } = before.States;
}

/// <summary>仅在同步命令处理回调内有效的写入视图。</summary>
/// <remarks>先读自己的草稿；其他模块可经 BaseSnapshot 读取，但不能写入。草稿未获提交时全部写入丢弃。</remarks>
public sealed class RuntimeTransaction
{
    private readonly RuntimeDraft _draft;
    private readonly int _threadId = Environment.CurrentManagedThreadId;
    private bool _active = true;

    internal RuntimeTransaction(RuntimeDraft draft, NamespaceId owner)
    {
        _draft = draft;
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

    internal void End() => _active = false;

    private RuntimeStateKey Key(string key) => new(Owner, RuntimeCommand.RequireKey(key, nameof(key)));

    private void EnsureActive()
    {
        if (Environment.CurrentManagedThreadId != _threadId || !_active)
            throw new InvalidOperationException("仅原同步处理回调可使用事务草稿。");
    }
}
