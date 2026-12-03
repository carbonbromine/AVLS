// ============================================================================
// 模块分层：Layer 2 - 任务和资源事务入口 (Avls.Kernel.Hosting)
// 文件职责：仅允许绑定模块对既有事务草稿应用完整计划，不产生第二份状态权威。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Operations;

namespace Avls.Kernel.Hosting;

public sealed partial class RuntimeTransaction
{
    /// <summary>读取草稿中的任务；可见本边界已暂存的有效时长和先前变更。</summary>
    /// <param name="id">任务标识。</param>
    /// <returns>不存在时为空。</returns>
    /// <exception cref="InvalidOperationException">仅支持原同步回调内读取草稿。</exception>
    public OperationSnapshot? FindOperation(OperationId id)
    {
        EnsureActive();
        return _draft.Ledger.Operations.GetValueOrDefault(id);
    }

    /// <summary>列出任务在当前草稿中实际持有的资源，按资源 ID 排序。</summary>
    /// <param name="id">任务标识。</param>
    /// <returns>无分配时为空集合。</returns>
    /// <exception cref="InvalidOperationException">仅支持原同步回调内读取草稿。</exception>
    public ImmutableArray<ResourceAllocation> GetAllocations(OperationId id)
    {
        EnsureActive();
        return _draft.Ledger.GetAllocations(id);
    }

    /// <summary>读取当前草稿中资源的注册容量与单位。</summary>
    /// <param name="id">已经登记的资源标识。</param>
    /// <returns>不存在时为空。</returns>
    public ResourceSnapshot? FindResource(ResourceId id)
    {
        EnsureActive();
        return _draft.Ledger.Resources.GetValueOrDefault(id);
    }

    /// <summary>列出当前草稿中某资源的实际持有者，按任务 ID 稳定排序。</summary>
    /// <param name="id">需要查询的资源标识。</param>
    /// <returns>不可变持有集合；未登记或未占用时为空。</returns>
    public ImmutableArray<ResourceAllocation> GetResourceAllocations(ResourceId id)
    {
        EnsureActive();
        return _draft.Ledger.GetResourceAllocations(id);
    }

    /// <summary>验证并暂存完整计划；拒绝任何计划会令整个边界终止提交。</summary>
    /// <param name="plan">显式任务及容量、分配、进度变更；由领域策略基于最新状态生成。</param>
    /// <returns>暂存结果，或令边界拒绝的首个原因；成功不等于已提交。</returns>
    /// <exception cref="ArgumentNullException">计划为空。</exception>
    /// <exception cref="InvalidOperationException">仅支持原同步回调内操作草稿。</exception>
    public OperationPlanResult ApplyPlan(OperationPlan plan)
    {
        EnsureActive();
        ArgumentNullException.ThrowIfNull(plan);
        if (_draft.RejectedPlan is { } rejected)
            return rejected;
        var verdict = _draft.Ledger.TryApply(plan, Owner, _draft.Grants, Now, _draft.Revision, _commandId, out var next);
        if (verdict.IsApplied)
            _draft.Ledger = next;
        else
            _draft.RejectedPlan = verdict;
        return verdict;
    }
}
