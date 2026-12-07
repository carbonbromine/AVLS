// ============================================================================
// 模块分层：K0 - Foundation.State（Avls.Kernel.Foundation.State）
// 文件职责：管理装配期权威状态槽位注册、唯一 (Owner, Name) 防重、可选读取授权集合
//           AllowedReaders 校验及运行前冻结，生成初始 StateStore。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Foundation.Primitives;

namespace Avls.Kernel.Foundation.State;

/// <summary>
/// 描述单个已注册权威状态槽位的静态元数据与访问策略。
/// </summary>
internal sealed class StateDescriptor
{
    internal StateDescriptor(
        int slotIndex,
        OwnerId owner,
        SymbolName name,
        ValueSlotIsolation isolation,
        ImmutableHashSet<OwnerId>? allowedReaders)
    {
        SlotIndex = slotIndex;
        Owner = owner;
        Name = name;
        Isolation = isolation;
        AllowedReaders = allowedReaders;
    }

    internal int SlotIndex { get; }

    internal OwnerId Owner { get; }

    internal SymbolName Name { get; }

    internal ValueSlotIsolation Isolation { get; }

    /// <summary>
    /// 显式只读授权集合；为 <see langword="null"/> 时表示允许同运行实例全部有效所有者读取。
    /// 非空时，装配阶段已确保所属 <see cref="Owner"/> 始终包含在内。
    /// </summary>
    internal ImmutableHashSet<OwnerId>? AllowedReaders { get; }

    internal bool AllowReadOnlyByAllOwners => AllowedReaders is null;

    /// <summary>
    /// 校验给定读取方是否有权读取本状态槽位。
    /// </summary>
    /// <param name="reader">
    /// 为 <see langword="null"/> 时表示外部 <see cref="StateSnapshot"/> 或纯最终约束视图（可信全根只读观察）；
    /// 非空时表示事务帧或预测器绑定的 <see cref="OwnerId"/>。
    /// </param>
    internal bool CanRead(OwnerId? reader)
    {
        if (reader is null)
        {
            return true;
        }

        var readerValue = reader.Value;
        if (!readerValue.IsValid || !ReferenceEquals(readerValue.Scope, Owner.Scope))
        {
            return false;
        }

        return AllowedReaders is null || AllowedReaders.Contains(readerValue);
    }
}

/// <summary>
/// 装配期状态槽位注册表，运行前冻结并构建初始权威 <see cref="StateStore"/>。
/// </summary>
internal sealed class StateRegistry
{
    private readonly RuntimeScopeToken _scope;
    private readonly List<StateDescriptor> _descriptors = [];
    private readonly List<object?> _initialStoredValues = [];
    private readonly Dictionary<(OwnerId Owner, SymbolName Name), int> _indexByOwnerAndName = [];
    private bool _frozen;

    internal StateRegistry(RuntimeScopeToken scope)
    {
        ArgumentNullException.ThrowIfNull(scope);
        _scope = scope;
    }

    internal RuntimeScopeToken Scope => _scope;

    internal int Count => _descriptors.Count;

    /// <summary>
    /// 在装配期注册一个强类型状态槽位并立即校验及冻结初值。
    /// </summary>
    internal StateKey<T> Register<T>(
        OwnerId owner,
        SymbolName name,
        T initialValue,
        IValueCodec<T>? codec,
        bool allowNull,
        IEnumerable<OwnerId>? allowedReaders)
    {
        if (_frozen)
        {
            throw new InvalidOperationException("Cannot register state after the runtime registry has been frozen.");
        }

        // 1. 校验写入权威 Owner 属于本运行实例且名称有效，禁止空壳或跨实例身份挂载状态。
        if (!owner.IsValid || !ReferenceEquals(owner.Scope, _scope))
        {
            throw new ArgumentException("State owner must be valid and issued by the same runtime builder.", nameof(owner));
        }

        if (!name.IsValid)
        {
            throw new ArgumentException("State name must be valid.", nameof(name));
        }

        var compositeKey = (owner, name);
        if (_indexByOwnerAndName.ContainsKey(compositeKey))
        {
            throw new InvalidOperationException($"State '{owner}/{name}' is already registered.");
        }

        // 2. 若显式指定了读取白名单，所有读者必须同属当前运行实例，且所有者本身始终保留读取权。
        ImmutableHashSet<OwnerId>? allowedReaderSet = null;
        if (allowedReaders is not null)
        {
            var builder = ImmutableHashSet.CreateBuilder<OwnerId>();
            foreach (var reader in allowedReaders)
            {
                if (!reader.IsValid || !ReferenceEquals(reader.Scope, _scope))
                {
                    throw new ArgumentException(
                        $"Allowed reader '{reader}' must belong to the same runtime scope.",
                        nameof(allowedReaders));
                }

                builder.Add(reader);
            }

            builder.Add(owner);
            allowedReaderSet = builder.ToImmutable();
        }

        // 3. 校验值类型安全性并立即冻结初值，在装配期即截获不可变性违例、空值违例或编解码异常。
        var isolation = new ValueSlotIsolation<T>(codec, allowNull);
        var frozenInitial = isolation.Freeze(initialValue);

        var slotIndex = _descriptors.Count;
        var descriptor = new StateDescriptor(slotIndex, owner, name, isolation, allowedReaderSet);

        _descriptors.Add(descriptor);
        _initialStoredValues.Add(frozenInitial);
        _indexByOwnerAndName.Add(compositeKey, slotIndex);

        return new StateKey<T>(_scope, slotIndex, owner, name, isolation.StorageMode, allowNull);
    }

    /// <summary>
    /// 冻结注册表并构造处于初始版本（<see cref="Revision.Zero"/>）的持久化 <see cref="StateStore"/>。
    /// </summary>
    internal StateStore FreezeAndCreateInitialStore()
    {
        if (_frozen)
        {
            throw new InvalidOperationException("StateRegistry has already been frozen.");
        }

        _frozen = true;

        var cellsBuilder = ImmutableDictionary.CreateBuilder<int, StateCell>();
        for (var i = 0; i < _descriptors.Count; i++)
        {
            cellsBuilder.Add(i, new StateCell(_initialStoredValues[i], Revision.Zero, HasValue: true));
        }

        return new StateStore(_scope, this, cellsBuilder.ToImmutable());
    }

    /// <summary>
    /// 校验强类型状态键的作用域、槽位编号、类型及所有者一致性并解析对应描述符。
    /// </summary>
    internal bool TryGetDescriptor<T>(StateKey<T> key, out StateDescriptor? descriptor, out string error)
    {
        if (!key.IsValid)
        {
            descriptor = null;
            error = "StateKey is uninitialized (default).";
            return false;
        }

        if (!ReferenceEquals(key.Scope, _scope))
        {
            descriptor = null;
            error = $"StateKey '{key}' belongs to a different runtime instance.";
            return false;
        }

        if ((uint)key.SlotIndex >= (uint)_descriptors.Count)
        {
            descriptor = null;
            error = $"StateKey '{key}' references an out-of-range slot index {key.SlotIndex}.";
            return false;
        }

        var candidate = _descriptors[key.SlotIndex];
        if (candidate.Isolation.ValueType != typeof(T) ||
            !candidate.Owner.Equals(key.Owner) ||
            !candidate.Name.Equals(key.Name) ||
            candidate.Isolation.StorageMode != key.StorageMode ||
            candidate.Isolation.AllowNull != key.AllowNull)
        {
            descriptor = null;
            error = $"StateKey '{key}' does not match the registered descriptor at slot {key.SlotIndex}.";
            return false;
        }

        descriptor = candidate;
        error = string.Empty;
        return true;
    }
}
