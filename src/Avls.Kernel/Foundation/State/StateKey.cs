// ============================================================================
// 模块分层：K0 - Foundation.State（Avls.Kernel.Foundation.State）
// 文件职责：定义绑定到运行实例与唯一 Owner 的强类型状态键 StateKey<T> 及非泛型标识
//           StateKeyId，用于在静态注册与读写边界提供类型与身份锚定。
// ============================================================================

using System.Runtime.CompilerServices;
using Avls.Kernel.Foundation.Primitives;

namespace Avls.Kernel.Foundation.State;

/// <summary>
/// 表示权威状态槽位擦除值类型后的稳定标识，用于在约束视图与诊断记录中索引被写入槽位。
/// </summary>
[KernelProvenImmutable]
public readonly record struct StateKeyId : IComparable<StateKeyId>
{
    internal StateKeyId(
        RuntimeScopeToken scope,
        int slotIndex,
        OwnerId owner,
        SymbolName name)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentOutOfRangeException.ThrowIfNegative(slotIndex);

        Scope = scope;
        SlotIndex = slotIndex;
        Owner = owner;
        Name = name;
    }

    /// <summary>
    /// 获取所属运行实例的私有作用域令牌。
    /// </summary>
    internal RuntimeScopeToken? Scope { get; }

    /// <summary>
    /// 获取状态槽位在注册表内的稳定整数序号（有效值大于或等于 0）。
    /// </summary>
    public int SlotIndex { get; }

    /// <summary>
    /// 获取拥有该状态槽位写入权的所有者身份。
    /// </summary>
    public OwnerId Owner { get; }

    /// <summary>
    /// 获取状态槽位在所属 <see cref="Owner"/> 下的符号名称。
    /// </summary>
    public SymbolName Name { get; }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化时返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.RuntimeId ?? default;

    /// <summary>
    /// 获取一个值，指示当前状态标识是否有效绑定到运行实例。
    /// </summary>
    public bool IsValid =>
        Scope is not null &&
        SlotIndex >= 0 &&
        Owner.IsValid &&
        ReferenceEquals(Owner.Scope, Scope) &&
        Name.IsValid;

    /// <summary>
    /// 按有效性、运行时、槽位索引、所有者与名称确定性比较两个 <see cref="StateKeyId"/>。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="StateKeyId"/>。</param>
    /// <returns>小于 0 表示当前在前，0 表示相等，大于 0 表示当前在后。</returns>
    public int CompareTo(StateKeyId other)
    {
        var validCompare = IsValid.CompareTo(other.IsValid);
        if (validCompare != 0)
        {
            return validCompare;
        }

        if (!IsValid)
        {
            return 0;
        }

        var runtimeCompare = RuntimeId.CompareTo(other.RuntimeId);
        if (runtimeCompare != 0)
        {
            return runtimeCompare;
        }

        var slotCompare = SlotIndex.CompareTo(other.SlotIndex);
        if (slotCompare != 0)
        {
            return slotCompare;
        }

        var ownerCompare = Owner.CompareTo(other.Owner);
        if (ownerCompare != 0)
        {
            return ownerCompare;
        }

        var nameCompare = Name.CompareTo(other.Name);
        if (nameCompare != 0)
        {
            return nameCompare;
        }

        if (ReferenceEquals(Scope, other.Scope))
        {
            return 0;
        }

        return RuntimeHelpers.GetHashCode(Scope).CompareTo(RuntimeHelpers.GetHashCode(other.Scope));
    }

    /// <summary>
    /// 判断两个 <see cref="StateKeyId"/> 是否属于同一运行实例且槽位及元数据完全相同。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="StateKeyId"/>。</param>
    /// <returns>相等返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool Equals(StateKeyId other) =>
        ReferenceEquals(Scope, other.Scope) &&
        SlotIndex == other.SlotIndex &&
        Owner.Equals(other.Owner) &&
        Name.Equals(other.Name);

    /// <summary>
    /// 返回与引用作用域和身份字段一致的哈希码。
    /// </summary>
    /// <returns>当前实例的哈希码。</returns>
    public override int GetHashCode() =>
        HashCode.Combine(RuntimeHelpers.GetHashCode(Scope), SlotIndex, Owner, Name);

    /// <summary>
    /// 返回用于诊断的可读状态标识文本。
    /// </summary>
    /// <returns>有效标识返回 <c>"{Owner}/{Name}#{SlotIndex}"</c>；未初始化返回 <c>"&lt;uninitialized&gt;"</c>。</returns>
    public override string ToString() =>
        IsValid ? $"{Owner}/{Name}#{SlotIndex}" : SymbolRules.UninitializedDisplay;
}

/// <summary>
/// 表示绑定到具体运行实例与所有者的强类型权威状态变量句柄。
/// </summary>
/// <typeparam name="T">状态槽位存储的领域类型。</typeparam>
/// <remarks>
/// <see cref="StateKey{T}"/> 仅作为声明引用与读取/写入凭据；持有键本身并不授予写入权，
/// 实际写入必须由执行帧中具有匹配 <see cref="Owner"/> 的事务处理函数发起。
/// </remarks>
public readonly record struct StateKey<T>
{
    internal StateKey(
        RuntimeScopeToken scope,
        int slotIndex,
        OwnerId owner,
        SymbolName name,
        ValueStorageMode storageMode,
        bool allowNull)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentOutOfRangeException.ThrowIfNegative(slotIndex);

        Scope = scope;
        SlotIndex = slotIndex;
        Owner = owner;
        Name = name;
        StorageMode = storageMode;
        AllowNull = allowNull;
    }

    /// <summary>
    /// 获取所属运行实例的私有作用域令牌。
    /// </summary>
    internal RuntimeScopeToken? Scope { get; }

    /// <summary>
    /// 获取注册表内分配的稳定槽位索引。
    /// </summary>
    internal int SlotIndex { get; }

    /// <summary>
    /// 获取对该状态槽位拥有唯一写入权限的所有者身份。
    /// </summary>
    public OwnerId Owner { get; }

    /// <summary>
    /// 获取状态槽位在所属 <see cref="Owner"/> 下的符号名称。
    /// </summary>
    public SymbolName Name { get; }

    /// <summary>
    /// 获取该状态槽位采用的深度隔离存储模式。
    /// </summary>
    public ValueStorageMode StorageMode { get; }

    /// <summary>
    /// 获取一个值，指示该状态槽位是否允许写入与读取 <see langword="null"/>。
    /// </summary>
    public bool AllowNull { get; }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化时返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Scope?.RuntimeId ?? default;

    /// <summary>
    /// 获取对应的非泛型状态键标识。
    /// </summary>
    public StateKeyId Id => IsValid ? new StateKeyId(Scope!, SlotIndex, Owner, Name) : default;

    /// <summary>
    /// 获取一个值，指示当前状态键是否已由运行实例装配签发且元数据有效。
    /// </summary>
    public bool IsValid =>
        Scope is not null &&
        SlotIndex >= 0 &&
        Owner.IsValid &&
        ReferenceEquals(Owner.Scope, Scope) &&
        Name.IsValid;

    /// <summary>
    /// 判断两个强类型状态键是否指向同一运行实例的同一槽位与配置。
    /// </summary>
    /// <param name="other">要比较的另一个 <see cref="StateKey{T}"/>。</param>
    /// <returns>相等返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
    public bool Equals(StateKey<T> other) =>
        ReferenceEquals(Scope, other.Scope) &&
        SlotIndex == other.SlotIndex &&
        Owner.Equals(other.Owner) &&
        Name.Equals(other.Name) &&
        StorageMode == other.StorageMode &&
        AllowNull == other.AllowNull;

    /// <summary>
    /// 返回与引用作用域和键元数据一致的哈希码。
    /// </summary>
    /// <returns>当前实例的哈希码。</returns>
    public override int GetHashCode() =>
        HashCode.Combine(RuntimeHelpers.GetHashCode(Scope), SlotIndex, Owner, Name, StorageMode, AllowNull);

    /// <summary>
    /// 返回用于诊断的可读状态键文本。
    /// </summary>
    /// <returns>有效键返回 <c>"{Owner}/{Name}&lt;{typeof(T).Name}&gt;#{SlotIndex}"</c>；未初始化返回 <c>"&lt;uninitialized&gt;"</c>。</returns>
    public override string ToString() =>
        IsValid ? $"{Owner}/{Name}<{typeof(T).Name}>#{SlotIndex}" : SymbolRules.UninitializedDisplay;
}
