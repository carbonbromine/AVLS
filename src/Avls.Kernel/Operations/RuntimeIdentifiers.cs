// ============================================================================
// 模块分层：Layer 1 - 调度标识契约 (Avls.Kernel.Operations)
// 文件职责：任务、资源和授权的稳定标识；标识值本身不授予写权限。
// ============================================================================

using Avls.Kernel.Common;
using Avls.Kernel.Hosting;

namespace Avls.Kernel.Operations;

/// <summary>按模块作用域唯一的长期任务标识。</summary>
public readonly record struct OperationId : IComparable<OperationId>
{
    /// <summary>创建时绑定的任务所有者。</summary>
    public NamespaceId Owner { get; }

    /// <summary>模块内稳定键。</summary>
    public string Key { get; }

    /// <summary>判断标识是否完成初始化；默认结构体不是合法 ID。</summary>
    public bool IsValid => Owner.IsValid && !Owner.IsKernel && Key is not null;

    /// <summary>依据模块及稳定键构造标识，不注册任务。</summary>
    /// <param name="owner">有效且非保留的所有者。</param>
    /// <param name="key">经校验的稳定本地键。</param>
    /// <exception cref="ArgumentException">所有者或本地键无效。</exception>
    public OperationId(NamespaceId owner, string key)
    {
        if (!owner.IsValid || owner.IsKernel)
            throw new ArgumentException("任务所有者无效或为保留值。", nameof(owner));
        Owner = owner;
        Key = RuntimeCommand.RequireKey(key, nameof(key));
    }

    /// <summary>按所有者及本地键排序，保证结果顺序独立于哈希表。</summary>
    /// <param name="other">待比较的标识。</param>
    /// <returns>标准比较结果。</returns>
    public int CompareTo(OperationId other)
    {
        var owners = Owner.CompareTo(other.Owner);
        return owners != 0 ? owners : string.CompareOrdinal(Key, other.Key);
    }
}

/// <summary>受注册管理的资源 ID；申请时不能隐式创建。</summary>
public readonly record struct ResourceId : IComparable<ResourceId>
{
    /// <summary>资源注册及变更的所有者。</summary>
    public NamespaceId Owner { get; }

    /// <summary>资源所属的作用域；内核仅用于区分稳定键。</summary>
    public string Scope { get; }

    /// <summary>给定所有者与作用域内的本地键。</summary>
    public string Key { get; }

    /// <summary>默认结构体不是合法资源 ID。</summary>
    public bool IsValid => Owner.IsValid && !Owner.IsKernel && Scope is not null && Key is not null;

    /// <summary>构造稳定资源标识，不修改资源账本。</summary>
    /// <param name="owner">有效且非保留的所有者。</param>
    /// <param name="scope">非空作用域键。</param>
    /// <param name="key">非空本地资源键。</param>
    /// <exception cref="ArgumentException">所有者、作用域或键无效。</exception>
    public ResourceId(NamespaceId owner, string scope, string key)
    {
        if (!owner.IsValid || owner.IsKernel)
            throw new ArgumentException("资源所有者无效或为保留值。", nameof(owner));
        Owner = owner;
        Scope = RuntimeCommand.RequireKey(scope, nameof(scope));
        Key = RuntimeCommand.RequireKey(key, nameof(key));
    }

    /// <summary>按 Owner、Scope、Key 确定性排序。</summary>
    /// <param name="other">待比较的 ID。</param>
    /// <returns>标准比较结果。</returns>
    public int CompareTo(ResourceId other)
    {
        var owners = Owner.CompareTo(other.Owner);
        if (owners != 0) return owners;
        var scopes = string.CompareOrdinal(Scope, other.Scope);
        return scopes != 0 ? scopes : string.CompareOrdinal(Key, other.Key);
    }
}

/// <summary>可信宿主授予协调者对目标所有者既有任务和资源的计划变更能力，不授权写领域状态。</summary>
/// <param name="Coordinator">调用计划的绑定身份。</param>
/// <param name="Owner">授予变更权的目标模块。</param>
public readonly record struct RuntimePlanGrant(NamespaceId Coordinator, NamespaceId Owner);
