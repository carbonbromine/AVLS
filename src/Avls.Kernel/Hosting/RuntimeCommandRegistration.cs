// ============================================================================
// 模块分层：Layer 1 - 宿主注册与身份绑定 (Avls.Kernel.Hosting)
// 文件职责：固定可信命令入口；处理器只能通过当前事务修改拥有的状态。
// ============================================================================

using Avls.Kernel.Common;

namespace Avls.Kernel.Hosting;

/// <summary>宿主启动时为一个模块注册的必需命令处理器和可选否决检查。</summary>
/// <remarks>回调必须同步、短时、无外部副作用；不得等待同一协调器或保留事务对象。</remarks>
public sealed class RuntimeCommandRegistration
{
    /// <summary>由可信宿主选择的非保留命名空间。</summary>
    public NamespaceId Owner { get; }

    /// <summary>在同一命名空间内唯一的本地命令名。</summary>
    public string Name { get; }

    internal Func<RuntimeTransaction, RuntimeCommand, bool> Handle { get; }
    internal Func<RuntimeSnapshot, RuntimeCommand, bool>? Veto { get; }

    /// <summary>创建不可变注册；模块不能通过命令更改注册身份。</summary>
    /// <param name="owner">有效、非 kernel 的命名空间。</param>
    /// <param name="name">符合命令信封规则的本地名称。</param>
    /// <param name="handle">短时同步处理器；返回 true 接受草稿，false 完全丢弃。</param>
    /// <param name="veto">可选只读检查；返回 true 否决，false 放行。</param>
    /// <exception cref="ArgumentException">命名空间或命令名不合法。</exception>
    /// <exception cref="ArgumentNullException">未提供必需处理器。</exception>
    public RuntimeCommandRegistration(NamespaceId owner, string name,
        Func<RuntimeTransaction, RuntimeCommand, bool> handle,
        Func<RuntimeSnapshot, RuntimeCommand, bool>? veto = null)
    {
        if (!owner.IsValid || owner.IsKernel)
            throw new ArgumentException("模块命名空间无效或为保留值。", nameof(owner));
        ArgumentNullException.ThrowIfNull(handle);
        Owner = owner;
        Name = RuntimeCommand.RequireKey(name, nameof(name));
        Handle = handle;
        Veto = veto;
    }
}

/// <summary>由宿主授予模块的命令提交入口；不提供协调器管理权限。</summary>
public sealed class RuntimeClient
{
    private readonly RuntimeCoordinator _coordinator;

    internal RuntimeClient(RuntimeCoordinator coordinator, NamespaceId owner)
    {
        _coordinator = coordinator;
        Owner = owner;
    }

    /// <summary>宿主绑定的模块身份；不能由调用时的载荷覆盖。</summary>
    public NamespaceId Owner { get; }

    /// <summary>提交一个仅路由到所属模块的命令。</summary>
    /// <param name="command">不可变命令信封。</param>
    /// <param name="cancellationToken">提交生效之前可取消；提交之后不撤销。</param>
    /// <returns>最终裁决；队列饱和或回调重入也有明确拒绝结果。</returns>
    /// <exception cref="ArgumentNullException">命令为空。</exception>
    /// <exception cref="OperationCanceledException">命令在提交前被取消。</exception>
    /// <exception cref="ObjectDisposedException">协调器已不接收新工作。</exception>
    public ValueTask<RuntimeCommandResult> ExecuteAsync(RuntimeCommand command, CancellationToken cancellationToken = default)
        => _coordinator.SubmitCommand(Owner, command, cancellationToken);
}
