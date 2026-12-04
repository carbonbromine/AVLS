// ============================================================================
// 模块分层：Layer 1 - State（Avls.Kernel.State）
// 文件职责：维护运行期冻结的状态槽位注册表与所有者唯一写入权映射，提供句柄归属、
//           准确类型与读/写权限校验。本文件不保存状态值，也不管理事务草稿。
// ============================================================================

using System.Collections.Immutable;

namespace Avls.Kernel.State;

/// <summary>
/// 描述单个已注册状态槽位的冻结元数据与隔离策略。
/// </summary>
/// <remarks>
/// 所有字段在运行时 <c>Build()</c> 完成后彻底只读，可被任意读者线程与单逻辑写者并发安全访问。
/// </remarks>
internal sealed class StateSlotDescriptor
{
    /// <summary>
    /// 初始化冻结的状态槽位描述符。
    /// </summary>
    internal StateSlotDescriptor(
        StateKeyId keyId,
        ParticipantId writerParticipant,
        ValueSlotIsolation isolation,
        ImmutableHashSet<ParticipantId>? allowedReaders)
    {
        KeyId = keyId;
        WriterParticipant = writerParticipant;
        Isolation = isolation;
        AllowedReaders = allowedReaders;
    }

    /// <summary>
    /// 该槽位的非泛型唯一标识（包含作用域、索引、所有者、符号名、准确 CLR 类型与存储模式）。
    /// </summary>
    internal StateKeyId KeyId { get; }

    /// <summary>
    /// 拥有该槽位所属 <see cref="OwnerId"/> 的唯一权威写入参与者；其他参与者严禁直接写入。
    /// </summary>
    internal ParticipantId WriterParticipant { get; }

    /// <summary>
    /// 绑定到该槽位的值隔离器（Direct 或 Codec）。
    /// </summary>
    internal ValueSlotIsolation Isolation { get; }

    /// <summary>
    /// 显式读取白名单；为 <see langword="null"/> 时表示允许同运行实例内所有可信参与者只读访问，
    /// 非 <see langword="null"/> 时仅允许集合内参与者（及写入所有者自身）读取。
    /// </summary>
    internal ImmutableHashSet<ParticipantId>? AllowedReaders { get; }

    /// <summary>
    /// 判断指定参与者是否具有读取该槽位的权限。
    /// </summary>
    internal bool CanRead(ParticipantId reader) =>
        AllowedReaders is null || reader.Equals(WriterParticipant) || AllowedReaders.Contains(reader);
}

/// <summary>
/// 保存单个运行实例在装配期冻结的全部状态槽位描述符与所有者绑定关系。
/// </summary>
/// <remarks>
/// 构造完成后完全不可变（基于 <see cref="ImmutableArray{T}"/> 与 <see cref="ImmutableDictionary{TKey, TValue}"/>），
/// 支持 O(1) 按槽位索引读取与无锁并发查询。
/// </remarks>
internal sealed class StateRegistry
{
    private readonly ImmutableArray<StateSlotDescriptor> _slots;
    private readonly ImmutableDictionary<OwnerId, ParticipantId> _ownerWriters;

    /// <summary>
    /// 使用已校验完毕的槽位数组与所有者唯一写者表构造冻结注册表。
    /// </summary>
    internal StateRegistry(
        RuntimeScopeToken scope,
        ImmutableArray<StateSlotDescriptor> slots,
        ImmutableDictionary<OwnerId, ParticipantId> ownerWriters)
    {
        Scope = scope;
        _slots = slots;
        _ownerWriters = ownerWriters;
    }

    /// <summary>
    /// 所属运行实例作用域令牌。
    /// </summary>
    internal RuntimeScopeToken Scope { get; }

    /// <summary>
    /// 已注册状态槽位总数。
    /// </summary>
    internal int Count => _slots.Length;

    /// <summary>
    /// 按稠密槽位索引获取描述符（调用前须确保索引来自本实例有效键）。
    /// </summary>
    internal StateSlotDescriptor GetByIndex(int slotIndex) => _slots[slotIndex];

    /// <summary>
    /// 校验强类型状态键归属当前运行实例、索引合法且 CLR 类型精确匹配，并返回强类型隔离器与描述符。
    /// </summary>
    internal StateSlotDescriptor Resolve<T>(StateKey<T> key, out ValueSlotIsolation<T> typedIsolation)
    {
        if (!key.BelongsTo(Scope))
        {
            throw new InvalidOperationException(
                key.IsValid
                    ? $"StateKey '{key}' belongs to a different runtime instance ({key.RuntimeId})."
                    : $"StateKey<{typeof(T).Name}> is uninitialized (default).");
        }

        if ((uint)key.SlotIndex >= (uint)_slots.Length)
        {
            throw new InvalidOperationException($"StateKey slot index {key.SlotIndex} is out of range for this runtime.");
        }

        var descriptor = _slots[key.SlotIndex];
        if (descriptor.Isolation is not ValueSlotIsolation<T> isolation)
        {
            throw new InvalidOperationException(
                $"StateKey type mismatch at slot {key.SlotIndex}: registered '{descriptor.KeyId.ValueType?.FullName}', requested '{typeof(T).FullName}'.");
        }

        typedIsolation = isolation;
        return descriptor;
    }

    /// <summary>
    /// 校验非泛型状态键标识归属当前运行实例且索引、类型一致，并返回描述符。
    /// </summary>
    internal StateSlotDescriptor ResolveId(StateKeyId keyId)
    {
        if (!keyId.BelongsTo(Scope))
        {
            throw new InvalidOperationException(
                keyId.IsValid
                    ? $"StateKeyId '{keyId}' belongs to a different runtime instance ({keyId.RuntimeId})."
                    : "StateKeyId is uninitialized (default).");
        }

        if ((uint)keyId.SlotIndex >= (uint)_slots.Length)
        {
            throw new InvalidOperationException($"StateKeyId slot index {keyId.SlotIndex} is out of range for this runtime.");
        }

        var descriptor = _slots[keyId.SlotIndex];
        if (descriptor.KeyId.ValueType != keyId.ValueType)
        {
            throw new InvalidOperationException(
                $"StateKeyId type mismatch at slot {keyId.SlotIndex}: registered '{descriptor.KeyId.ValueType?.FullName}', supplied '{keyId.ValueType?.FullName}'.");
        }

        return descriptor;
    }

    /// <summary>
    /// 查询指定所有者绑定的唯一权威写入参与者。
    /// </summary>
    internal bool TryGetOwnerWriter(OwnerId owner, out ParticipantId writer)
    {
        if (!owner.BelongsTo(Scope))
        {
            writer = default;
            return false;
        }

        return _ownerWriters.TryGetValue(owner, out writer);
    }
}
