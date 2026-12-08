// ============================================================================
// 模块分层：K1 - Runtime.Dispatch（Avls.Kernel.Runtime.Dispatch）
// 文件职责：定义公共导出可见性 ExportVisibility、动态可用性谓词契约 AvailabilityPredicate、
//           公共契约描述 ExportDescriptor、目录快照及动态调用/查询回执结构。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;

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
/// <param name="ExportId">目标公共导出的稳定标识。</param>
/// <param name="Now">当前评估状态视图对应的逻辑时刻。</param>
/// <param name="Revision">当前评估状态视图对应的版本号。</param>
public readonly record struct AvailabilityContext(
    CallerPrincipal Caller,
    CapabilityAccessModes RequestedMode,
    ExportId ExportId,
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

/// <summary>
/// 封装装配期显式导出某项命令或查询时的公共契约配置。
/// </summary>
public sealed record ExportRegistrationOptions
{
    /// <summary>获取或初始化运行实例内全局唯一（不区分大小写防冲突）的公共导出名称。</summary>
    public required string PublicName { get; init; }

    /// <summary>获取或初始化非空、有限长度的公共能力说明文本（仅作数据描述，绝不参与鉴权）。</summary>
    public required string Description { get; init; }

    /// <summary>获取或初始化必填的结构化输入参数 Schema，用于在动态调用前强制校验载荷。</summary>
    public required StructuredSchema InputSchema { get; init; }

    /// <summary>获取或初始化可选的结构化输出结果 Schema。</summary>
    public StructuredSchema? OutputSchema { get; init; }

    /// <summary>获取或初始化静态可见范围（默认 <see cref="ExportVisibility.ExplicitGrantsOnly"/>）。</summary>
    public ExportVisibility Visibility { get; init; } = ExportVisibility.ExplicitGrantsOnly;

    /// <summary>获取或初始化可选的动态可用性只读谓词；为 <see langword="null"/> 时默认恒为可用。</summary>
    public AvailabilityPredicate? Availability { get; init; }

    /// <summary>获取或初始化可选的静态契约版本标签（例如 <c>"1.0"</c>）。</summary>
    public string? ContractVersion { get; init; }

    /// <summary>获取或初始化可选的有界不可变扩展元数据字典（不参与鉴权，不承载领域执行规则）。</summary>
    public IReadOnlyDictionary<string, string>? Metadata { get; init; }
}

/// <summary>
/// 面向发现与解析返回的公共能力深度不可变描述 DTO，不暴露内部定义句柄、委托或访问策略实现。
/// </summary>
/// <param name="Id">稳定且实例绑定的公共导出标识。</param>
/// <param name="Name">全局唯一的公共导出名称。</param>
/// <param name="Owner">提供该能力的领域所有者身份。</param>
/// <param name="Kind">能力操作性质（命令或只读查询）。</param>
/// <param name="Description">能力说明文本。</param>
/// <param name="InputSchema">输入参数结构化 Schema。</param>
/// <param name="OutputSchema">可选的输出结果结构化 Schema。</param>
/// <param name="AllowedModes">针对本次发现主体在当前状态下实际已授权且可用的入口模式子集。</param>
/// <param name="ContractVersion">可选的静态契约版本标签。</param>
/// <param name="Metadata">经过隔离复制的有界不可变扩展元数据。</param>
[KernelProvenImmutable]
public sealed record ExportDescriptor(
    ExportId Id,
    string Name,
    OwnerId Owner,
    CapabilityOperationKind Kind,
    string Description,
    StructuredSchema InputSchema,
    StructuredSchema? OutputSchema,
    CapabilityAccessModes AllowedModes,
    string? ContractVersion,
    ImmutableDictionary<string, string> Metadata);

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
/// 标识在事务内部通过 <c>TryInvokeExport</c> 尝试调用公共导出的结果状态。
/// </summary>
public enum ExportInvokeStatus
{
    /// <summary>公共导出校验、授权与可用性均通过且目标处理函数正常返回。</summary>
    Succeeded = 0,

    /// <summary>目标导出名称或标识不存在（私有定义也统一归为未找到，避免泄露隐藏定义）。</summary>
    NotFound = 1,

    /// <summary>当前调用主体缺乏目标导出的静态调用授权或目标未开放 <c>InternalInvokable</c> 入口。</summary>
    Unauthorized = 2,

    /// <summary>目标导出在当前草稿权威状态下动态不可用，目标处理函数未被执行。</summary>
    NotAvailable = 3,

    /// <summary>结构化输入未通过 Schema 或解码器校验，目标处理函数未被执行。</summary>
    InvalidInput = 4
}

/// <summary>
/// 描述事务内部通过 <c>TryInvokeExport</c> 尝试动态调用公共导出的结构化回执。
/// </summary>
/// <param name="Status">调用尝试的裁决状态。</param>
/// <param name="ExportId">解析到的稳定导出标识（未找到时为 <see langword="null"/>）。</param>
/// <param name="Result">当 <see cref="Status"/> 为 <see cref="ExportInvokeStatus.Succeeded"/> 时的隔离结构化返回值。</param>
/// <param name="Diagnostic">当未成功时面向调用方的受控诊断说明。</param>
public sealed record StructuredInvokeReceipt(
    ExportInvokeStatus Status,
    ExportId? ExportId,
    StructuredPayload? Result,
    string? Diagnostic);

/// <summary>
/// 标识一次只读查询调用（强类型或结构化公共导出）的最终裁决状态。
/// </summary>
public enum QueryStatus
{
    /// <summary>查询成功执行并返回深度隔离结果，未产生提交根或时间推进。</summary>
    Succeeded = 0,

    /// <summary>目标查询标识或公共名称不存在。</summary>
    NotFound = 1,

    /// <summary>当前调用主体无权执行目标查询。</summary>
    Unauthorized = 2,

    /// <summary>目标公共查询在当前状态下动态不可用，处理函数未被执行。</summary>
    NotAvailable = 3,

    /// <summary>输入参数未通过类型、Schema 或隔离校验，处理函数未被执行。</summary>
    InvalidInput = 4,

    /// <summary>查询处理函数、可用性谓词或结果隔离期间发生未捕获异常或协议违规。</summary>
    Faulted = 5
}

/// <summary>
/// 描述强类型只读查询执行结果的不可变回执。
/// </summary>
/// <typeparam name="TResult">查询返回值类型。</typeparam>
/// <param name="Status">查询裁决状态。</param>
/// <param name="Now">查询所读取状态视图对应的逻辑时刻。</param>
/// <param name="Revision">查询所读取状态视图对应的版本号。</param>
/// <param name="HasResult">指示 <paramref name="Result"/> 是否包含有效隔离结果。</param>
/// <param name="Result">当 <paramref name="HasResult"/> 为 <see langword="true"/> 时的隔离返回值。</param>
/// <param name="Diagnostic">负结果或协议故障诊断说明。</param>
public sealed record QueryReceipt<TResult>(
    QueryStatus Status,
    LogicalInstant Now,
    Revision Revision,
    bool HasResult,
    TResult? Result,
    string? Diagnostic);

/// <summary>
/// 描述通过公共导出入口执行结构化只读查询的不可变回执。
/// </summary>
/// <param name="Status">查询裁决状态。</param>
/// <param name="ExportId">解析到的稳定导出标识（若存在）。</param>
/// <param name="Now">查询所读取状态视图对应的逻辑时刻。</param>
/// <param name="Revision">查询所读取状态视图对应的版本号。</param>
/// <param name="Result">当 <see cref="Status"/> 为 <see cref="QueryStatus.Succeeded"/> 时的隔离结构化返回值。</param>
/// <param name="Diagnostic">负结果或协议故障诊断说明。</param>
public sealed record StructuredQueryReceipt(
    QueryStatus Status,
    ExportId? ExportId,
    LogicalInstant Now,
    Revision Revision,
    StructuredPayload? Result,
    string? Diagnostic);
