// ============================================================================
// 模块分层：Layer 1 - State（Avls.Kernel.State）
// 文件职责：实现基于持久化不可变字典的状态存储 StateStore 与槽位单元 StateCell，
//           支持 O(1) 事务草稿派生、O(log N) 隔离读写及每槽位独立最后写入版本追踪。
//           本文件不执行参与者身份帧校验或提交根发布。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Primitives;

namespace Avls.Kernel.State;

/// <summary>
/// 表示单个状态槽位在某一快照中的不可变存储单元。
/// </summary>
/// <remarks>
/// <see cref="HasValue"/> 用于严格区分“已注册但未赋初值（缺失）”与“显式写入了合法 <see langword="null"/>”。
/// Direct 路径下 <see cref="StoredValue"/> 直接存放深度不可变值；Codec 路径下存放运行时独占的 <see cref="byte"/> 数组。
/// </remarks>
internal readonly record struct StateCell(object? StoredValue, Revision LastWriteRevision, bool HasValue);

/// <summary>
/// 不可变持久化状态存储，封装运行实例某一提交版本或事务草稿的全部已注册状态单元。
/// </summary>
/// <remarks>
/// 所有写操作均通过结构共享返回新的 <see cref="StateStore"/> 实例，绝不就地修改既有实例；
/// 因此历史 <see cref="StateSnapshot"/>、父事务草稿与子候选草稿之间天然隔离且派生开销为 O(1)。
/// 并发只读访问完全无锁且线程安全。
/// </remarks>
internal sealed class StateStore
{
    private readonly ImmutableDictionary<int, StateCell> _cells;

    /// <summary>
    /// 初始化不可变状态存储。
    /// </summary>
    internal StateStore(StateRegistry registry, ImmutableDictionary<int, StateCell> cells)
    {
        Registry = registry;
        _cells = cells;
    }

    /// <summary>
    /// 所属运行实例的冻结状态注册表。
    /// </summary>
    internal StateRegistry Registry { get; }

    /// <summary>
    /// 所属运行实例作用域令牌。
    /// </summary>
    internal RuntimeScopeToken Scope => Registry.Scope;

    /// <summary>
    /// 尝试读取指定状态键的当前隔离值及其最后一次写入提交版本；若传入 <paramref name="reader"/> 则执行读权限校验。
    /// </summary>
    internal bool TryRead<T>(
        StateKey<T> key,
        ParticipantId? reader,
        out T value,
        out Revision lastWriteRevision)
    {
        var descriptor = Registry.Resolve(key, out var isolation);
        if (reader.HasValue && !descriptor.CanRead(reader.Value))
        {
            throw new UnauthorizedAccessException(
                $"Participant '{reader.Value}' is not authorized to read state '{key}'.");
        }

        if (!_cells.TryGetValue(key.SlotIndex, out var cell) || !cell.HasValue)
        {
            value = default!;
            lastWriteRevision = Revision.Zero;
            return false;
        }

        value = isolation.Materialize(cell.StoredValue);
        lastWriteRevision = cell.LastWriteRevision;
        return true;
    }

    /// <summary>
    /// 读取指定状态键的当前隔离值；若槽位尚未赋值则抛出 <see cref="KeyNotFoundException"/>。
    /// </summary>
    internal T Read<T>(StateKey<T> key, ParticipantId? reader = null)
    {
        if (!TryRead(key, reader, out var value, out _))
        {
            throw new KeyNotFoundException($"State '{key}' has not been initialized with a value.");
        }

        return value;
    }

    /// <summary>
    /// 尝试查询指定非泛型状态键的最后一次写入提交版本（不触发值物化，零解码开销）。
    /// </summary>
    internal bool TryGetLastWriteRevision(StateKeyId keyId, ParticipantId? reader, out Revision lastWriteRevision)
    {
        var descriptor = Registry.ResolveId(keyId);
        if (reader.HasValue && !descriptor.CanRead(reader.Value))
        {
            throw new UnauthorizedAccessException(
                $"Participant '{reader.Value}' is not authorized to inspect revision of state '{keyId}'.");
        }

        if (!_cells.TryGetValue(keyId.SlotIndex, out var cell) || !cell.HasValue)
        {
            lastWriteRevision = Revision.Zero;
            return false;
        }

        lastWriteRevision = cell.LastWriteRevision;
        return true;
    }

    /// <summary>
    /// 验证状态键与（可选的）写入参与者所有权后，冻结 <paramref name="value"/> 并返回包含更新单元的新 <see cref="StateStore"/>。
    /// </summary>
    /// <remarks>
    /// 显式写入（包括同值写入）始终将 <see cref="StateCell.LastWriteRevision"/> 更新为 <paramref name="writeRevision"/>，
    /// 不依赖通用的深相等比较算法。
    /// </remarks>
    internal StateStore WithWrite<T>(StateKey<T> key, T value, Revision writeRevision, ParticipantId? writer)
    {
        // 1. 先解析并验证键归属与准确类型，防止跨 Runtime 或 default 键进入存储。
        var descriptor = Registry.Resolve(key, out var isolation);

        // 2. 事务内写入必须校验当前活动参与者是否为该 Owner 的唯一权威写者。
        if (writer.HasValue && !descriptor.WriterParticipant.Equals(writer.Value))
        {
            throw new UnauthorizedAccessException(
                $"Participant '{writer.Value}' cannot write state '{key}' owned by '{descriptor.KeyId.Owner}' " +
                $"(authoritative writer: '{descriptor.WriterParticipant}').");
        }

        // 3. 在构造新持久化树节点前完成冻结，确保编码异常或 null 违规不会留下任何半成品状态。
        var frozen = isolation.Freeze(value);
        var updatedCells = _cells.SetItem(key.SlotIndex, new StateCell(frozen, writeRevision, HasValue: true));
        return new StateStore(Registry, updatedCells);
    }
}
