// ============================================================================
// 模块分层：K0 - Avls.Kernel.Foundation.State
// 文件职责：装配私有状态、校验初值、增补显式读权并一次性冻结描述符。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Foundation.Primitives;

namespace Avls.Kernel.Foundation.State;

/// <summary>声明状态初值与每次写入共同遵守的内容契约，读权另行授予。</summary>
/// <param name="ValueValidator">必须显式提供的纯验证回调；具有任意字节语义时选用 <see cref="PayloadValidators.AnyBytes"/>。</param>
public sealed record StateRegistrationOptions(PayloadValidator ValueValidator);

/// <summary>冻结前仅允许增补读权。空集合表示私有，所有者的读取权永远不依赖集合内容。</summary>
internal sealed record StateDescriptor(
    StateHandle Handle, PayloadValidator Validator, ImmutableHashSet<OwnerId> AllowedReaders)
{
    // 空身份仅由可信快照或全局约束传入。普通调用帧和受限视图均绑定真实 Reader。
    internal bool CanRead(OwnerId? reader) =>
        reader is null || reader == Handle.Owner || AllowedReaders.Contains(reader.Value);
}

/// <summary>按所有者和名称装配状态。冻结后不再改动描述符，全部提交根共享相同的读写策略。</summary>
internal sealed class StateRegistry
{
    private readonly List<StateDescriptor> _descriptors = [];
    private readonly List<EncodedValue> _initial = [];
    private readonly HashSet<(OwnerId, SymbolName)> _names = [];
    private bool _frozen;

    internal StateRegistry(RuntimeScopeToken scope, int maxBytes = 65_536)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxBytes);
        Scope = scope;
        MaxBytes = maxBytes;
    }

    internal RuntimeScopeToken Scope { get; }
    internal int MaxBytes { get; }
    internal int Count => _descriptors.Count;

    internal StateHandle Register(
        OwnerId owner, SymbolName name, EncodedValue initialValue, StateRegistrationOptions options)
    {
        // 1. 检查身份后才可执行回调，避免向无效注册透露已有槽位的契约。
        EnsureMutable();
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(options.ValueValidator);
        ArgumentNullException.ThrowIfNull(initialValue);
        if (!owner.IsValid || owner.Scope != Scope || !name.IsValid)
        {
            throw new ArgumentException("Invalid state owner or symbol.");
        }

        if (_names.Contains((owner, name)))
        {
            throw new InvalidOperationException("Duplicate state registration.");
        }

        // 2. 在消耗槽号之前完成所有可失败校验。回调无法通过重入注册污染本次装配。
        if (!Scope.Validate(initialValue, MaxBytes, options.ValueValidator))
        {
            throw new ArgumentException("Invalid initial state value.", nameof(initialValue));
        }

        var handle = new StateHandle(Scope, Count, owner, name);
        _names.Add((owner, name));
        _descriptors.Add(new StateDescriptor(handle, options.ValueValidator, []));
        _initial.Add(initialValue);
        return handle;
    }

    internal void GrantRead(StateHandle handle, OwnerId reader)
    {
        EnsureMutable();
        var descriptor = Resolve(handle);
        if (!reader.IsValid || reader.Scope != Scope)
        {
            throw new ArgumentException("Invalid reader.", nameof(reader));
        }

        _descriptors[handle.SlotIndex] = descriptor with { AllowedReaders = descriptor.AllowedReaders.Add(reader) };
    }

    internal StateStore FreezeAndCreateInitialStore()
    {
        EnsureMutable();
        _frozen = true;
        var cells = ImmutableDictionary.CreateBuilder<int, StateCell>();
        for (int i = 0; i < Count; i++)
        {
            cells.Add(i, new StateCell(_initial[i], Revision.Zero));
        }

        // 持久树已拥有全部引用，释放装配期的初始载荷，避免旧槽位被注册表永久保活。
        _initial.Clear();
        _names.Clear();
        return new StateStore(this, cells.ToImmutable());
    }

    internal StateDescriptor Resolve(StateHandle handle)
    {
        Scope.EnsureOutsideValidation();
        if (!handle.IsValid || handle.Scope != Scope || (uint)handle.SlotIndex >= (uint)Count ||
            _descriptors[handle.SlotIndex].Handle != handle)
        {
            throw new ArgumentException("Invalid state handle.", nameof(handle));
        }

        return _descriptors[handle.SlotIndex];
    }

    private void EnsureMutable()
    {
        Scope.EnsureOutsideValidation();
        if (_frozen)
        {
            throw new InvalidOperationException("State registry is frozen.");
        }
    }
}
