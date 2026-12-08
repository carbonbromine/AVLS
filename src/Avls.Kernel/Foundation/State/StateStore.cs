// ============================================================================
// 模块分层：K0 - Foundation.State（Avls.Kernel.Foundation.State）
// 文件职责：实现基于持久不可变映射的权威状态存储 StateStore，负责写权检查、
//           读权限验证、隔离冻结与物化，不维护历史多版本缓存或领域业务解释。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Foundation.Primitives;

namespace Avls.Kernel.Foundation.State;

/// <summary>
/// 表示单个状态槽位在提交根中的冻结存储单元，包含已隔离值表示与最后写入版本。
/// </summary>
internal readonly record struct StateCell(object? StoredValue, Revision LastWriteRevision, bool HasValue);

/// <summary>
/// 不可变的持久化权威状态存储，每次写入返回共享结构的新实例而绝不修改原存储。
/// </summary>
internal sealed class StateStore
{
    private readonly RuntimeScopeToken _scope;
    private readonly StateRegistry _registry;
    private readonly ImmutableDictionary<int, StateCell> _cells;

    internal StateStore(
        RuntimeScopeToken scope,
        StateRegistry registry,
        ImmutableDictionary<int, StateCell> cells)
    {
        _scope = scope;
        _registry = registry;
        _cells = cells;
    }

    internal RuntimeScopeToken Scope => _scope;

    /// <summary>
    /// 以指定写者身份写入状态值，返回更新后的新 <see cref="StateStore"/>。
    /// </summary>
    internal StateStore Write<T>(StateKey<T> key, OwnerId writer, T value, Revision pendingRevision)
    {
        // 1. 先核验强类型状态键属于当前运行作用域且元数据一致，杜绝伪造或跨实例键篡改。
        if (!_registry.TryGetDescriptor(key, out var descriptor, out var error))
        {
            throw new ArgumentException(error, nameof(key));
        }

        // 2. 强制核验写者身份等于槽位所有者，禁止任何跨 Owner 直接写入。
        if (!writer.IsValid || !ReferenceEquals(writer.Scope, _scope) || !descriptor!.Owner.Equals(writer))
        {
            throw new UnauthorizedAccessException(
                $"Owner '{writer}' is not authorized to write state '{key}' owned by '{descriptor!.Owner}'.");
        }

        // 3. 在构造新持久槽位前执行双向隔离冻结；若编解码或空值检查失败则直接抛异常终止本次写入。
        var frozenValue = descriptor.Isolation.FreezeUntyped(value);
        var updatedCells = _cells.SetItem(key.SlotIndex, new StateCell(frozenValue, pendingRevision, HasValue: true));
        return new StateStore(_scope, _registry, updatedCells);
    }

    /// <summary>
    /// 以指定读取方身份读取并物化全新隔离状态值；无权限或非法键直接抛出异常。
    /// </summary>
    internal T Read<T>(StateKey<T> key, OwnerId? reader)
    {
        if (!TryReadCore(key, reader, out T value, out _, out var failureKind, out var error))
        {
            throw failureKind == ReadFailureKind.Unauthorized
                ? new UnauthorizedAccessException(error)
                : new ArgumentException(error, nameof(key));
        }

        return value;
    }

    /// <summary>
    /// 以指定读取方身份尝试读取状态值与最后写入版本号；越权或非法键仍严格抛出异常，绝不以返回 false 掩盖权限故障。
    /// </summary>
    internal bool TryRead<T>(StateKey<T> key, OwnerId? reader, out T value, out Revision lastWriteRevision)
    {
        if (!TryReadCore(key, reader, out value, out lastWriteRevision, out var failureKind, out var error))
        {
            if (failureKind == ReadFailureKind.MissingCell)
            {
                return false;
            }

            throw failureKind == ReadFailureKind.Unauthorized
                ? new UnauthorizedAccessException(error)
                : new ArgumentException(error, nameof(key));
        }

        return true;
    }

    /// <summary>
    /// 获取指定状态槽位的最后写入提交版本号；校验键合法性与读权限。
    /// </summary>
    internal Revision GetLastWriteRevision<T>(StateKey<T> key, OwnerId? reader)
    {
        if (!_registry.TryGetDescriptor(key, out var descriptor, out var error))
        {
            throw new ArgumentException(error, nameof(key));
        }

        if (!descriptor!.CanRead(reader))
        {
            throw new UnauthorizedAccessException(
                $"Reader '{reader?.ToString() ?? "<trusted>"}' is not authorized to read state '{key}'.");
        }

        return _cells.TryGetValue(key.SlotIndex, out var cell) && cell.HasValue
            ? cell.LastWriteRevision
            : Revision.Zero;
    }

    private bool TryReadCore<T>(
        StateKey<T> key,
        OwnerId? reader,
        out T value,
        out Revision lastWriteRevision,
        out ReadFailureKind failureKind,
        out string error)
    {
        if (!_registry.TryGetDescriptor(key, out var descriptor, out error))
        {
            value = default!;
            lastWriteRevision = Revision.Zero;
            failureKind = ReadFailureKind.InvalidKey;
            return false;
        }

        if (!descriptor!.CanRead(reader))
        {
            value = default!;
            lastWriteRevision = Revision.Zero;
            failureKind = ReadFailureKind.Unauthorized;
            error = $"Reader '{reader?.ToString() ?? "<trusted>"}' is not authorized to read state '{key}'.";
            return false;
        }

        if (!_cells.TryGetValue(key.SlotIndex, out var cell) || !cell.HasValue)
        {
            value = default!;
            lastWriteRevision = Revision.Zero;
            failureKind = ReadFailureKind.MissingCell;
            error = string.Empty;
            return false;
        }

        // 每次读取均通过隔离器物化独立副本，确保外部变更返回对象不影响存储根。
        value = descriptor.Isolation.MaterializeAs<T>(cell.StoredValue);
        lastWriteRevision = cell.LastWriteRevision;
        failureKind = ReadFailureKind.None;
        error = string.Empty;
        return true;
    }

    private enum ReadFailureKind
    {
        None = 0,
        InvalidKey = 1,
        Unauthorized = 2,
        MissingCell = 3
    }
}
