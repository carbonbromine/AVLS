// ============================================================================
// 模块分层：K1 - Avls.Kernel.Runtime.Dispatch
// 文件职责：定义只读查询、双向验证配置与不可越权的受限查询视图。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;

namespace Avls.Kernel.Runtime.Dispatch;

/// <summary>在一致的只读视图上同步处理已验证的查询参数。</summary>
/// <param name="context">绑定到被查询所有者的受限回调作用域。</param>
/// <param name="args">通过输入验证器的不可变字节序列。</param>
/// <returns>须通过输出契约的非空引用，不产生任何提交。</returns>
public delegate EncodedValue QueryHandler(QueryContext context, EncodedValue args);

/// <summary>查询定义的双向纯验证规则。</summary>
/// <param name="InputValidator">入参不符时返回无执行的非法输入回执。</param>
/// <param name="OutputValidator">输出不符属于查询协议故障。</param>
public sealed record QueryRegistrationOptions(PayloadValidator InputValidator, PayloadValidator OutputValidator);

internal sealed record QueryDefinition(
    QueryHandle Handle, QueryHandler Handler, QueryRegistrationOptions Options, CapabilityPolicy Policy);

/// <summary>查询的只读执行环境，可按提供方身份读取授权状态和调用其他查询。</summary>
/// <remarks>所有操作仅限回调线程和生命周期。内嵌查询复用同一状态版本，既不能升级权限也不能调度工作。</remarks>
public sealed class QueryContext : IReadOnlyStateView
{
    private readonly ScopedReadOnlyStateView _view;
    private readonly OwnerId _owner;
    private readonly CallerPrincipal _caller;
    private readonly Func<QueryHandle, EncodedValue, QueryReceipt> _query;

    internal QueryContext(OwnerId owner, CallerPrincipal caller, ScopedReadOnlyStateView view,
        Func<QueryHandle, EncodedValue, QueryReceipt> query)
    {
        _owner = owner;
        _caller = caller;
        _view = view;
        _query = query;
    }

    /// <inheritdoc/>
    public RuntimeId RuntimeId => _view.RuntimeId;

    /// <summary>获取为本次查询提供读取权限的真实所有者。</summary>
    public OwnerId Owner { get { _view.EnsureActive(); return _owner; } }

    /// <summary>获取当前查询的直接调用方，不授予隐式访问权。</summary>
    public CallerPrincipal Caller { get { _view.EnsureActive(); return _caller; } }

    /// <inheritdoc/>
    public LogicalInstant Now => _view.Now;

    /// <inheritdoc/>
    public Revision Revision => _view.Revision;

    /// <inheritdoc/>
    public EncodedValue Read(StateHandle key) => _view.Read(key);

    /// <inheritdoc/>
    public bool CanRead(StateHandle key) => _view.CanRead(key);

    /// <inheritdoc/>
    public bool TryRead(StateHandle key, out EncodedValue value) => _view.TryRead(key, out value);

    /// <inheritdoc/>
    public bool TryRead(StateHandle key, out EncodedValue value, out Revision lastWriteRevision) =>
        _view.TryRead(key, out value, out lastWriteRevision);

    /// <inheritdoc/>
    public Revision GetLastWriteRevision(StateHandle key) => _view.GetLastWriteRevision(key);

    /// <summary>在同一状态版本内按当前查询所有者的权限继续只读查询。</summary>
    /// <param name="handle">所属运行实例的查询句柄。</param>
    /// <param name="args">非空引用的查询参数，仍须按目标契约验证。</param>
    /// <returns>包含本次读取坐标与经验证的暂定结果或失败原因。</returns>
    /// <exception cref="InvalidOperationException">回调已过期或发生跨线程访问。</exception>
    public QueryReceipt Query(QueryHandle handle, EncodedValue args)
    {
        _view.EnsureActive();
        return _view.SuspendFor(() => _query(handle, args));
    }

    /// <inheritdoc/>
    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    public void FailProtocol(string message) => _view.FailProtocol(message);
}
