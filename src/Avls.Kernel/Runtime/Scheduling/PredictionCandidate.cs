// ============================================================================
// 模块分层：K1 - Runtime.Scheduling（Avls.Kernel.Runtime.Scheduling）
// 文件职责：定义边界预测候选值对象 PredictionCandidate，封装预测触发时刻、
//           事务窄标识、未冻结原始参数及静态参数类型供 BoundaryPlanner 全量校验。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Dispatch;

namespace Avls.Kernel.Runtime.Scheduling;

/// <summary>
/// 表示边界预测器在当前状态上计算得到的一条临时时间边界触发候选。
/// </summary>
/// <remarks>
/// <para>
/// <see cref="PredictionCandidate"/> 不是永久待处理工作（见 <see cref="WorkId"/>），仅在单轮正时间推进选边界时
/// 参与比较与校验；一旦任意提交改变权威状态，旧候选立即失效，下一轮将全量重新预测。
/// </para>
/// </remarks>
public readonly struct PredictionCandidate
{
    private readonly bool _handleTypeValid;

    private PredictionCandidate(
        LogicalInstant at,
        TransactionToken token,
        object? rawArgs,
        Type? providedArgsType,
        RejectionPolicy? rejectionPolicyOverride,
        bool handleTypeValid)
    {
        At = at;
        Token = token;
        RawArgs = rawArgs;
        ProvidedArgsType = providedArgsType;
        RejectionPolicyOverride = rejectionPolicyOverride;
        _handleTypeValid = handleTypeValid;
    }

    /// <summary>
    /// 获取预测边界触发的逻辑时刻；合法时必须严格晚于当前 <c>Now</c> 且不超过本轮预测视野上限。
    /// </summary>
    public LogicalInstant At { get; }

    /// <summary>
    /// 获取可选的拒绝策略覆盖；为 <see langword="null"/> 时沿用目标事务定义的默认策略。
    /// </summary>
    public RejectionPolicy? RejectionPolicyOverride { get; }

    internal TransactionToken Token { get; }

    internal object? RawArgs { get; }

    internal Type? ProvidedArgsType { get; }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化时返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Token.RuntimeId;

    /// <summary>
    /// 获取目标事务定义的所有者身份。
    /// </summary>
    public OwnerId Owner => Token.Owner;

    /// <summary>
    /// 获取目标事务定义的命名空间。
    /// </summary>
    public NamespaceId Namespace => Token.Namespace;

    /// <summary>
    /// 获取目标事务定义的符号名称。
    /// </summary>
    public SymbolName Name => Token.Name;

    /// <summary>
    /// 获取目标事务定义的入口权限标志。
    /// </summary>
    public TransactionPermissions Permissions => Token.Permissions;

    /// <summary>
    /// 获取一个值，指示当前候选是否携带有效句柄及匹配的输入参数静态类型。
    /// </summary>
    public bool IsValid =>
        _handleTypeValid &&
        Token.IsValid &&
        ProvidedArgsType is not null &&
        Token.ArgsType == ProvidedArgsType;

    /// <summary>
    /// 使用强类型事务句柄与输入参数创建一条边界预测候选。
    /// </summary>
    /// <typeparam name="TArgs">目标事务输入参数类型。</typeparam>
    /// <typeparam name="TResult">目标事务返回值类型。</typeparam>
    /// <param name="at">预测事件触发的逻辑时刻（需满足 <c>Now &lt; at &lt;= horizon</c>）。</param>
    /// <param name="handle">已注册且具备 <see cref="TransactionPermissions.Predictable"/> 权限的事务句柄。</param>
    /// <param name="args">传递给边界事务回调的原始参数载荷（将在规划阶段进行隔离冻结校验）。</param>
    /// <param name="rejectionPolicyOverride">可选的拒绝策略覆盖。</param>
    /// <returns>构造好的 <see cref="PredictionCandidate"/>。</returns>
    public static PredictionCandidate Create<TArgs, TResult>(
        LogicalInstant at,
        TransactionHandle<TArgs, TResult> handle,
        TArgs args,
        RejectionPolicy? rejectionPolicyOverride = null)
    {
        return new PredictionCandidate(
            at,
            handle.Token,
            args,
            typeof(TArgs),
            rejectionPolicyOverride,
            handle.IsValid);
    }
}
