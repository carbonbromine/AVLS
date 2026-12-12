// ============================================================================
// 模块分层：K1 - Runtime.Execution（Avls.Kernel.Runtime.Execution）
// 文件职责：定义不透明且绑定运行实例与单一主体的受限客户端 RuntimeClient，仅向外部插件或
//           决策适配器提供受控目录发现与只读查询，绝不暴露全量快照、驱动权或管理接口。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Dispatch;

namespace Avls.Kernel.Runtime.Execution;

/// <summary>
/// 绑定到具体运行实例与单一不可伪造调用主体的受限能力客户端。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="RuntimeClient"/> 只能由受信装配层经 <see cref="KernelRuntime.CreateClient(ExternalPrincipalId)"/> 或
/// <see cref="KernelRuntime.CreateClient(OwnerId)"/> 签发。外部决策插件（例如脚本或模型适配器）仅持有本对象，
/// 无法获取 <see cref="KernelRuntime"/>、<see cref="KernelDriverLease"/>、全量状态快照、待处理工作表或任何私有定义。
/// </para>
/// <para>
/// 所有目录发现与只读查询均在单一已提交稳定根上无锁并发执行，不推进逻辑时间，不递增版本号，也不消耗同刻预算。
/// </para>
/// </remarks>
public sealed class RuntimeClient
{
    private readonly KernelRuntime _runtime;

    internal RuntimeClient(KernelRuntime runtime, CallerPrincipal principal)
    {
        ArgumentNullException.ThrowIfNull(runtime);
        if (!principal.IsValid || !ReferenceEquals(principal.Scope, runtime.Scope))
        {
            throw new ArgumentException("CallerPrincipal must belong to the target runtime.", nameof(principal));
        }

        if (principal.Kind == CallerPrincipalKind.RuntimeAdmin)
        {
            throw new ArgumentException("RuntimeClient cannot wrap a RuntimeAdmin principal.", nameof(principal));
        }

        _runtime = runtime;
        Principal = principal;
    }

    internal KernelRuntime Runtime => _runtime;

    internal RuntimeScopeToken Scope => _runtime.Scope;

    /// <summary>
    /// 获取本客户端所属运行实例的诊断标识。
    /// </summary>
    public RuntimeId RuntimeId => _runtime.Id;

    /// <summary>
    /// 获取本客户端不可伪造的绑定调用主体。
    /// </summary>
    public CallerPrincipal Principal { get; }

    /// <summary>
    /// 在当前最新已提交的一致快照上，为本绑定主体发现全部已授权且当前可用的公共能力目录。
    /// </summary>
    /// <param name="modeFilter">可选的调用模式过滤掩码；为 <see cref="CapabilityAccessModes.None"/> 时返回全部允许模式。</param>
    /// <returns>按固定注册顺序排列的不可变公共能力目录快照。</returns>
    public CapabilityCatalogSnapshot Discover(CapabilityAccessModes modeFilter = CapabilityAccessModes.None) =>
        _runtime.DiscoverForPrincipal(Principal, modeFilter);

    /// <summary>
    /// 以本绑定主体身份在最新已提交的一致快照上执行编码同步只读查询（零提交、零时间推进）。
    /// </summary>
    /// <param name="handle">已注册的编码查询句柄。</param>
    /// <param name="args">查询输入参数。</param>
    /// <returns>包含查询状态与隔离返回值的 <see cref="QueryReceipt"/>。</returns>
    public QueryReceipt Query(QueryHandle handle, EncodedValue args) =>
        _runtime.ExecuteQueryForPrincipal(Principal, handle, args);
}
