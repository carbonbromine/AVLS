// ============================================================================
// 模块分层：K1 - Avls.Kernel.Runtime.Dispatch
// 文件职责：按单一句柄合并触发权限、主体授权与动态门控，在一致视图上投影可发现能力。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;

namespace Avls.Kernel.Runtime.Dispatch;

/// <summary>每个定义唯一的授权策略。注册表冻结后只读，不缓存动态谓词结果。</summary>
internal sealed class CapabilityPolicy
{
    private readonly Dictionary<CallerPrincipal, CapabilityAccessModes> _grants = [];
    private readonly CapabilityAccessModes _triggers;

    internal CapabilityPolicy(TransactionHandle handle)
    {
        Transaction = handle;
        Owner = handle.Owner;
        // 按命名规则显式映射。新增枚举位不会仅因碰巧位值相同而获得触发权。
        if (handle.Permissions.HasFlag(TransactionPermissions.ExternalExecutable))
        {
            _triggers |= CapabilityAccessModes.Execute;
        }

        if (handle.Permissions.HasFlag(TransactionPermissions.InternalInvokable))
        {
            _triggers |= CapabilityAccessModes.Invoke;
        }

        if (handle.Permissions.HasFlag(TransactionPermissions.Schedulable))
        {
            _triggers |= CapabilityAccessModes.Schedule;
        }

        if (handle.Permissions.HasFlag(TransactionPermissions.Predictable))
        {
            _triggers |= CapabilityAccessModes.Predict;
        }
    }

    internal CapabilityPolicy(QueryHandle handle)
    {
        Query = handle;
        Owner = handle.Owner;
        _triggers = CapabilityAccessModes.Query;
    }

    internal TransactionHandle? Transaction { get; }
    internal QueryHandle? Query { get; }
    internal OwnerId Owner { get; }
    internal CapabilityExposure? Exposure { get; private set; }

    internal void Expose(CapabilityExposure exposure)
    {
        ArgumentNullException.ThrowIfNull(exposure);
        if (!Enum.IsDefined(exposure.Visibility))
        {
            throw new ArgumentOutOfRangeException(nameof(exposure));
        }

        if (Exposure is not null)
        {
            throw new InvalidOperationException("Capability already exported.");
        }

        Exposure = exposure;
    }

    internal void Grant(CallerPrincipal grantee, CapabilityAccessModes modes)
    {
        if (Exposure is null)
        {
            throw new InvalidOperationException("Cannot grant access to a private capability.");
        }

        if (!grantee.IsValid || grantee.Scope != Owner.Scope || grantee.Kind == CallerPrincipalKind.RuntimeAdmin)
        {
            throw new ArgumentException("Invalid grantee.", nameof(grantee));
        }

        var permittedKind = Query.HasValue ? CapabilityAccessModes.Query : CapabilityAccessModes.AllCommandModes;
        if (modes == CapabilityAccessModes.None || (modes & ~permittedKind) != 0)
        {
            throw new ArgumentException("Invalid access mode for this capability.", nameof(modes));
        }

        // 同一主体可以分多次申请各入口。授权并集永远受定义触发权限的上界约束。
        _grants[grantee] = _grants.GetValueOrDefault(grantee) | modes;
    }

    internal CapabilityAccessModes AuthorizedModes(CallerPrincipal caller)
    {
        // 1. 句柄仅用于定位。所有者也只能使用注册时显式允许的入口。
        if (!caller.IsValid || caller.Scope != Owner.Scope)
        {
            return CapabilityAccessModes.None;
        }

        if (caller.Kind == CallerPrincipalKind.Owner && caller.Owner == Owner)
        {
            return _triggers;
        }

        // 2. 未公开的定义拒绝一切跨主体调用。组可见性既不覆盖外部主体，也不隐含跨所有者预测。
        if (Exposure is null)
        {
            return CapabilityAccessModes.None;
        }

        var granted = _grants.GetValueOrDefault(caller);
        if (caller.Kind == CallerPrincipalKind.Owner && Exposure.Visibility == ExportVisibility.RuntimeOwners)
        {
            granted |= _triggers & ~CapabilityAccessModes.Predict;
        }

        return granted & _triggers;
    }

    internal bool Available(CallerPrincipal caller, CapabilityAccessModes mode, StateStore state,
        LogicalInstant now, Revision revision, ICallbackScopeTracker? tracker)
    {
        if (Exposure?.Availability is not { } predicate)
        {
            return true;
        }

        // 1. 门控只读取被调方可见的状态。违规先登记再抛出，防止谓词吞掉重入异常后返回真。
        bool violation = false;
        var view = new ScopedReadOnlyStateView(state.Scope, now, revision, state, Owner,
            Environment.CurrentManagedThreadId, _ => violation = true, tracker);
        tracker?.PushScope(_ => violation = true);
        try
        {
            var available = predicate(view, new AvailabilityContext(caller, mode, now, revision));
            if (violation)
            {
                throw new InvalidOperationException("Availability callback violated read-only scope.");
            }

            return available;
        }
        catch (Exception ex)
        {
            // 2. 谓词抛出的拒绝异常也属于协议错误，不允许伪造可消费结算。
            throw new InvalidOperationException("Availability predicate protocol violation.", ex);
        }
        finally
        {
            tracker?.PopScope();
            view.Invalidate();
        }
    }
}

/// <summary>严格按导出顺序发现能力，只负责公开策略，不持有业务定义或第二执行身份。</summary>
internal sealed class CapabilityCatalog(RuntimeScopeToken scope)
{
    private readonly List<CapabilityPolicy> _exports = [];

    internal int ExportCount => _exports.Count;

    internal void Export(CapabilityPolicy policy, CapabilityExposure exposure)
    {
        policy.Expose(exposure);
        _exports.Add(policy);
    }

    internal CapabilityCatalogSnapshot Discover(CallerPrincipal caller, StateStore stateStore, LogicalInstant now,
        Revision revision, CapabilityAccessModes modeFilter, ICallbackScopeTracker? callbackScopeTracker)
    {
        scope.EnsureOutsideValidation();
        if (!caller.IsValid || caller.Scope != scope || stateStore.Scope != scope)
        {
            throw new ArgumentException("Invalid discovery scope.");
        }

        // 1. 在一致的状态版本上先过滤静态模式，再逐位复核动态门控。未授权主体不会触发提供方回调。
        ReadOnlySpan<CapabilityAccessModes> modes = [
            CapabilityAccessModes.Execute, CapabilityAccessModes.Invoke, CapabilityAccessModes.Schedule,
            CapabilityAccessModes.Predict, CapabilityAccessModes.Query
        ];
        var results = new List<ExportDescriptor>();
        foreach (var entry in _exports)
        {
            var candidates = entry.AuthorizedModes(caller);
            if (modeFilter != CapabilityAccessModes.None)
            {
                candidates &= modeFilter;
            }

            var available = CapabilityAccessModes.None;
            foreach (var mode in modes)
            {
                if ((candidates & mode) != 0 &&
                    entry.Available(caller, mode, stateStore, now, revision, callbackScopeTracker))
                {
                    available |= mode;
                }
            }

            // 2. 不输出零权限的占位符，也不向调用方泄露完整授权表或谓词委托。
            if (available != CapabilityAccessModes.None)
            {
                results.Add(new ExportDescriptor(entry.Transaction, entry.Query, available));
            }
        }

        return new CapabilityCatalogSnapshot(scope.RuntimeId, now, revision, caller, results.AsReadOnly());
    }
}
