// ============================================================================
// 模块分层：Layer 1 - State（Avls.Kernel.State）
// 文件职责：定义强类型状态键 StateKey<T>、非泛型状态键标识 StateKeyId 与局部版本前提
//           StatePrecondition，全部绑定运行实例作用域且不可由外部伪造。
//           本文件不执行状态读写或并发控制。
// ============================================================================

using System.Globalization;
using Avls.Kernel.Primitives;

namespace Avls.Kernel.State;

/// <summary>
/// 表示已注册状态槽位的非泛型不可变标识，用于提交记录、状态变化路由订阅与局部版本前提校验。
/// </summary>
/// <remarks>
/// <see cref="StateKeyId"/> 只能通过有效的 <see cref="StateKey{T}.Id"/> 获取，内部携带运行实例作用域令牌。
/// 跨运行实例或未初始化的 <see cref="StateKeyId"/> 在任何内核入口中均会被拒绝。
/// </remarks>
[KernelProvenImmutable]
public readonly record struct StateKeyId : IComparable<StateKeyId>
{
    /// <summary>
    /// 所属运行实例的不可伪造引用令牌；<see langword="null"/> 表示未初始化默认值。
    /// </summary>
    internal readonly RuntimeScopeToken? Scope;

    /// <summary>
    /// 在所属运行实例 <see cref="StateRegistry"/> 中的稠密槽位索引（从 0 开始，有效时非负）。
    /// </summary>
    internal readonly int SlotIndex;

    /// <summary>
    /// 由装配器在注册状态键时构造对应的非泛型状态键标识。
    /// </summary>
    internal StateKeyId(
        RuntimeScopeToken scope,
        int slotIndex,
        OwnerId owner,
        SymbolName name,
        Type valueType,
        ValueStorageMode storageMode)
    {
        Scope = scope;
        SlotIndex = slotIndex;
        Owner = owner;
        Name = name;
        ValueType = valueType;
        StorageMode = storageMode;
    }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化默认值返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.Id ?? default;

    /// <summary>
    /// 获取该状态槽位归属的所有者句柄。
    /// </summary>
    public OwnerId Owner { get; }

    /// <summary>
    /// 获取该状态槽位在所有者范围内的符号名。
    /// </summary>
    public SymbolName Name { get; }

    /// <summary>
    /// 获取该状态槽位绑定的准确 CLR 值类型；未初始化默认值返回 <see langword="null"/>。
    /// </summary>
    public Type? ValueType { get; }

    /// <summary>
    /// 获取该状态槽位的值隔离存储路径。
    /// </summary>
    public ValueStorageMode StorageMode { get; }

    /// <summary>
    /// 获取一个值，指示当前标识是否有效。
    /// </summary>
    public bool IsValid => Scope is not null && SlotIndex >= 0 && ValueType is not null;

    /// <summary>
    /// 判断当前标识是否属于指定运行实例作用域。
    /// </summary>
    internal bool BelongsTo(RuntimeScopeToken scope) => IsValid && ReferenceEquals(Scope, scope);

    /// <summary>
    /// 按运行实例作用域引用与稠密槽位索引判断等价性。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="StateKeyId"/>。</param>
    /// <returns>同为未初始化或来自同一运行实例且槽位索引一致时返回 <see langword="true"/>。</returns>
    public bool Equals(StateKeyId other) => ReferenceEquals(Scope, other.Scope) && SlotIndex == other.SlotIndex && IsValid == other.IsValid;

    /// <summary>
    /// 返回与 <see cref="Equals(StateKeyId)"/> 一致的哈希码。
    /// </summary>
    /// <returns>当前标识的哈希码。</returns>
    public override int GetHashCode() =>
        Scope is null ? 0 : HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Scope), SlotIndex);

    /// <summary>
    /// 按运行实例标识与注册槽位索引提供确定性全序比较；未初始化值排在最前。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="StateKeyId"/>。</param>
    /// <returns>小于 0 表示在前，0 表示相等位置，大于 0 表示在后。</returns>
    public int CompareTo(StateKeyId other)
    {
        if (!IsValid && !other.IsValid)
        {
            return 0;
        }

        if (!IsValid)
        {
            return -1;
        }

        if (!other.IsValid)
        {
            return 1;
        }

        var runtimeCmp = RuntimeId.CompareTo(other.RuntimeId);
        return runtimeCmp != 0 ? runtimeCmp : SlotIndex.CompareTo(other.SlotIndex);
    }

    /// <summary>
    /// 返回可读的诊断表示文本。
    /// </summary>
    /// <returns>包含所有者、符号名与槽位索引的诊断字符串。</returns>
    public override string ToString() =>
        IsValid
            ? string.Create(CultureInfo.InvariantCulture, $"state:{Owner.Namespace}/{Owner.Name}.{Name}[{SlotIndex}]")
            : "<uninitialized-state-key>";
}

/// <summary>
/// 表示绑定到特定运行实例与所有者的强类型状态键句柄。
/// </summary>
/// <typeparam name="T">状态值的准确 CLR 类型。</typeparam>
/// <remarks>
/// <see cref="StateKey{T}"/> 仅由运行时装配入口在配置冻结前签发，外部代码不可伪造。
/// 持有 <see cref="StateKey{T}"/> 并不自动授予写入权限；写入必须在活动事务帧内由拥有该 <see cref="Owner"/> 的唯一参与者执行。
/// </remarks>
[KernelProvenImmutable]
public readonly record struct StateKey<T>
{
    /// <summary>
    /// 所属运行实例的不可伪造引用令牌；<see langword="null"/> 表示未初始化默认值。
    /// </summary>
    internal readonly RuntimeScopeToken? Scope;

    /// <summary>
    /// 在所属运行实例中的稠密槽位索引（有效时 &gt;= 0）。
    /// </summary>
    internal readonly int SlotIndex;

    /// <summary>
    /// 由装配器在注册状态项时构造强类型状态键。
    /// </summary>
    internal StateKey(
        RuntimeScopeToken scope,
        int slotIndex,
        OwnerId owner,
        SymbolName name,
        ValueStorageMode storageMode,
        bool allowNull)
    {
        Scope = scope;
        SlotIndex = slotIndex;
        Owner = owner;
        Name = name;
        StorageMode = storageMode;
        AllowNull = allowNull;
    }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化默认值返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.Id ?? default;

    /// <summary>
    /// 获取该状态项归属的所有者句柄。
    /// </summary>
    public OwnerId Owner { get; }

    /// <summary>
    /// 获取该状态项在所有者作用域内的唯一符号名。
    /// </summary>
    public SymbolName Name { get; }

    /// <summary>
    /// 获取该状态项采用的值隔离路径。
    /// </summary>
    public ValueStorageMode StorageMode { get; }

    /// <summary>
    /// 获取一个值，指示该状态项是否显式允许存储 <see langword="null"/> 值。
    /// </summary>
    public bool AllowNull { get; }

    /// <summary>
    /// 获取一个值，指示当前状态键是否为由有效运行实例签发的合法句柄。
    /// </summary>
    public bool IsValid => Scope is not null && SlotIndex >= 0;

    /// <summary>
    /// 获取与当前强类型状态键对应的非泛型 <see cref="StateKeyId"/>。
    /// </summary>
    public StateKeyId Id => IsValid ? new StateKeyId(Scope!, SlotIndex, Owner, Name, typeof(T), StorageMode) : default;

    /// <summary>
    /// 判断当前状态键是否属于指定运行实例作用域。
    /// </summary>
    internal bool BelongsTo(RuntimeScopeToken scope) => IsValid && ReferenceEquals(Scope, scope);

    /// <summary>
    /// 按运行实例作用域引用与槽位索引判断等价性。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="StateKey{T}"/>。</param>
    /// <returns>同为未初始化或来自同一运行实例且槽位索引一致时返回 <see langword="true"/>。</returns>
    public bool Equals(StateKey<T> other) => ReferenceEquals(Scope, other.Scope) && SlotIndex == other.SlotIndex && IsValid == other.IsValid;

    /// <summary>
    /// 返回与 <see cref="Equals(StateKey{T})"/> 一致的哈希码。
    /// </summary>
    /// <returns>当前状态键的哈希码。</returns>
    public override int GetHashCode() =>
        Scope is null ? 0 : HashCode.Combine(System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Scope), SlotIndex);

    /// <summary>
    /// 返回可读的诊断表示文本。
    /// </summary>
    /// <returns>包含所有者、符号名、类型名与存储模式的诊断字符串。</returns>
    public override string ToString() =>
        IsValid
            ? string.Create(CultureInfo.InvariantCulture, $"state<{typeof(T).Name}>:{Owner.Namespace}/{Owner.Name}.{Name}[{SlotIndex}]")
            : $"<uninitialized-state-key<{typeof(T).Name}>>";
}

/// <summary>
/// 表示针对单个状态槽位的局部乐观并发版本前提，用于避免无关所有者变更导致全局版本误冲突。
/// </summary>
/// <remarks>
/// 校验语义为：事务基线快照 <c>Before</c> 中 <see cref="Key"/> 的最后一次写入版本必须严格等于 <see cref="ExpectedRevision"/>。
/// 若不匹配，事务或工作项按 <c>Conflict</c> 语义拒绝，不应用过时变更。
/// </remarks>
[KernelProvenImmutable]
public readonly record struct StatePrecondition
{
    /// <summary>
    /// 构造一条局部状态版本前提。
    /// </summary>
    /// <param name="key">目标状态槽位的有效非泛型标识。</param>
    /// <param name="expectedRevision">期望该槽位在事务开始时的最后写入提交版本。</param>
    /// <exception cref="ArgumentException">当 <paramref name="key"/> 为未初始化无效值时抛出。</exception>
    public StatePrecondition(StateKeyId key, Revision expectedRevision)
    {
        if (!key.IsValid)
        {
            throw new ArgumentException("StatePrecondition requires a valid StateKeyId.", nameof(key));
        }

        Key = key;
        ExpectedRevision = expectedRevision;
    }

    /// <summary>
    /// 获取待检验的目标状态槽位标识。
    /// </summary>
    public StateKeyId Key { get; }

    /// <summary>
    /// 获取期望的局部最后写入版本号。
    /// </summary>
    public Revision ExpectedRevision { get; }
}
