// ============================================================================
// 模块分层：K1 - Runtime.Dispatch（Avls.Kernel.Runtime.Dispatch）
// 文件职责：定义公共导出可见性 ExportVisibility、动态可用性谓词契约 AvailabilityPredicate、
//           已授权句柄投影 ExportDescriptor、目录快照及动态调用/查询回执结构。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;

namespace Avls.Kernel.Runtime.Dispatch;

/// <summary>
/// 指定显式导出的公共能力在运行实例内的默认静态可见与授权范围。
/// </summary>
/// <remarks>
/// 注意：任何导出可见性均不自动包含外部授权主体（<see cref="ExternalPrincipalId"/>）或宿主决策器；
/// 外部主体必须由可信装配层显式调用 <c>GrantAccess</c> 获得精确入口授权。
/// </remarks>
public enum ExportVisibility
{
    /// <summary>仅限所属所有者自身与在装配期显式获授 <c>GrantAccess</c> 的主体可见和调用（默认最小权限）。</summary>
    ExplicitGrantsOnly = 0,

    /// <summary>
    /// 允许同运行实例内的任意已注册领域所有者（<see cref="OwnerId"/>）在目标定义开放的常规入口上发现与调用
    /// （仍受动态可用性与入口位标志约束；跨所有者 <see cref="CapabilityAccessModes.Predict"/> 与外部主体仍需显式授权）。
    /// </summary>
    RuntimeOwners = 1
}

/// <summary>
/// 向动态可用性谓词传递的只读评估上下文，包含真实调用主体、请求入口模式与当前视图坐标。
/// </summary>
/// <param name="Caller">发起发现或公共调用的真实绑定调用主体。</param>
/// <param name="RequestedMode">当前正在评估的具体调用模式（单个入口位）。</param>
/// <param name="Now">当前评估状态视图对应的逻辑时刻。</param>
/// <param name="Revision">当前评估状态视图对应的版本号。</param>
public readonly record struct AvailabilityContext(
    CallerPrincipal Caller,
    CapabilityAccessModes RequestedMode,
    LogicalInstant Now,
    Revision Revision);

/// <summary>
/// 表示公共能力提供者在装配期声明的纯只读动态可用性谓词委托。
/// </summary>
/// <param name="state">绑定到能力提供者所有者的受限只读状态视图（退出回调后立即吊销）。</param>
/// <param name="context">包含真实调用主体与请求入口模式的评估上下文。</param>
/// <returns>若该公共能力在当前权威状态下对本次调用开放返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
/// <remarks>
/// 谓词必须保持同步、确定性、无写入与无外部 I/O。返回 <see langword="false"/> 表示普通不可用；
/// 抛出异常、越权读取或非法重入属于插件协议错误，绝不静默折算为 <see langword="false"/>。
/// </remarks>
public delegate bool AvailabilityPredicate(IReadOnlyStateView state, AvailabilityContext context);

/// <summary>仅附着在已注册句柄上的公开规则，私有能力不需要声明。</summary>
/// <param name="Visibility">静态可见范围，默认只允许所有者和显式授权主体。</param>
/// <param name="Availability">可选的纯动态谓词，针对每个入口逐一评估，所有者也不能绕过。</param>
public sealed record CapabilityExposure(
    ExportVisibility Visibility = ExportVisibility.ExplicitGrantsOnly,
    AvailabilityPredicate? Availability = null);

/// <summary>在当前主体与状态下可见的单项能力投影。发现结果只供定位，不能充当后续授权凭证。</summary>
/// <param name="Transaction">命令的运行时句柄；查询项为空。</param>
/// <param name="Query">查询的运行时句柄；命令项为空。</param>
/// <param name="AllowedModes">在当前快照中已通过静态授权和动态门控的入口子集。</param>
public sealed record ExportDescriptor(
    TransactionHandle? Transaction, QueryHandle? Query, CapabilityAccessModes AllowedModes)
{
    /// <summary>获取此能力的所有者，仅用于身份核对。</summary>
    public OwnerId Owner => Transaction?.Owner ?? Query.GetValueOrDefault().Owner;

    /// <summary>获取操作性质，据此选择对应的句柄字段。</summary>
    public CapabilityOperationKind Kind => Transaction.HasValue ? CapabilityOperationKind.Command : CapabilityOperationKind.Query;
}

/// <summary>
/// 表示在单一一致状态视图上为特定调用主体计算得到的公共能力目录快照。
/// </summary>
/// <param name="RuntimeId">所属运行实例诊断标识。</param>
/// <param name="Now">计算本目录快照时的逻辑时刻。</param>
/// <param name="Revision">计算本目录快照时的提交版本号。</param>
/// <param name="Caller">发起本次发现的真实绑定调用主体。</param>
/// <param name="Exports">按固定注册顺序排列、已过滤授权与动态可用性的公共能力描述列表。</param>
public sealed record CapabilityCatalogSnapshot(
    RuntimeId RuntimeId,
    LogicalInstant Now,
    Revision Revision,
    CallerPrincipal Caller,
    IReadOnlyList<ExportDescriptor> Exports);

/// <summary>
/// 标识在事务内部通过 <c>Invoke</c> 尝试调用公共导出的结果状态。
/// </summary>
public enum InvokeStatus
{
    /// <summary>公共导出校验、授权与可用性均通过且目标处理函数正常返回。</summary>
    Succeeded = 0,

    /// <summary>目标句柄未注册。</summary>
    NotFound = 1,

    /// <summary>当前调用主体缺乏目标导出的静态调用授权或目标未开放 <c>InternalInvokable</c> 入口。</summary>
    Unauthorized = 2,

    /// <summary>目标导出在当前草稿权威状态下动态不可用，目标处理函数未被执行。</summary>
    NotAvailable = 3,

    /// <summary>输入未通过长度或绑定验证，目标处理函数未被执行。</summary>
    InvalidInput = 4
}

/// <summary>在同一草稿中同步调用得到的暂定回执，根提交前结果不能被视为已生效。</summary>
/// <param name="Status">前置检查的裁决；处理函数中的业务拒绝或故障直接向外传播。</param>
/// <param name="HasResult">只有成功执行且返回值已验证时为真。</param>
/// <param name="Result">已验证的字节序列；缺失结果时为空引用。</param>
/// <param name="Diagnostic">不包含调用参数或私有状态的有界诊断。</param>
public sealed record InvokeReceipt(
    InvokeStatus Status,
    bool HasResult,
    EncodedValue? Result,
    string? Diagnostic);

/// <summary>
/// 标识一次只读查询调用的最终裁决状态。
/// </summary>
public enum QueryStatus
{
    /// <summary>查询成功执行并返回深度隔离结果，未产生提交根或时间推进。</summary>
    Succeeded = 0,

    /// <summary>目标查询标识不存在。</summary>
    NotFound = 1,

    /// <summary>当前调用主体无权执行目标查询。</summary>
    Unauthorized = 2,

    /// <summary>目标公共查询在当前状态下动态不可用，处理函数未被执行。</summary>
    NotAvailable = 3,

    /// <summary>输入参数未通过长度或绑定契约校验，处理函数未被执行。</summary>
    InvalidInput = 4,

    /// <summary>查询处理函数、可用性谓词或结果隔离期间发生未捕获异常或协议违规。</summary>
    Faulted = 5
}

/// <summary>
/// 描述只读查询执行结果的不可变回执。
/// </summary>
/// <param name="Status">查询裁决状态。</param>
/// <param name="Now">查询所读取状态视图对应的逻辑时刻。</param>
/// <param name="Revision">查询所读取状态视图对应的版本号。</param>
/// <param name="HasResult">指示 <paramref name="Result"/> 是否包含有效隔离结果。</param>
/// <param name="Result">当 <paramref name="HasResult"/> 为 <see langword="true"/> 时的隔离返回值。</param>
/// <param name="Diagnostic">负结果或协议故障诊断说明。</param>
public sealed record QueryReceipt(
    QueryStatus Status,
    LogicalInstant Now,
    Revision Revision,
    bool HasResult,
    EncodedValue? Result,
    string? Diagnostic);
