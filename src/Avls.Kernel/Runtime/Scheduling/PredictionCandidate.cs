// ============================================================================
// 模块分层：K1 - Avls.Kernel.Runtime.Scheduling
// 文件职责：封装候选时刻、唯一事务句柄和不可变参数，规划时统一验证。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;

namespace Avls.Kernel.Runtime.Scheduling;

/// <summary>由预测器提出的离散时间动作，只有全体候选均通过验证后才可参与边界选择。</summary>
/// <remarks>候选只携带非泛型句柄和不可变载荷，不缓存发现结果、授权或可用性。</remarks>
public readonly struct PredictionCandidate
{
    private PredictionCandidate(LogicalInstant at, TransactionHandle handle, EncodedValue args, RejectionPolicy? policy)
    {
        At = at;
        Handle = handle;
        Args = args;
        RejectionPolicyOverride = policy;
    }

    /// <summary>获取预测动作对应的逻辑时刻，须严格晚于当前时刻。</summary>
    public LogicalInstant At { get; }

    /// <summary>获取请求覆盖的拒绝策略，空值表示沿用注册策略。</summary>
    public RejectionPolicy? RejectionPolicyOverride { get; }

    internal TransactionHandle Handle { get; }
    internal EncodedValue Args { get; }

    /// <summary>获取运行实例诊断标识，不作为跨实例身份凭据。</summary>
    public RuntimeId RuntimeId => Handle.RuntimeId;

    /// <summary>获取目标事务所有者，可能不同于预测器所有者。</summary>
    public OwnerId Owner => Handle.Owner;

    /// <summary>获取目标事务命名空间。</summary>
    public NamespaceId Namespace => Handle.Namespace;

    /// <summary>获取目标事务局部符号。</summary>
    public SymbolName Name => Handle.Name;

    /// <summary>获取目标声明的触发权限，与实际主体授权取交集。</summary>
    public TransactionPermissions Permissions => Handle.Permissions;

    /// <summary>获取候选结构是否完整。时间、权限与契约仍须由规划器检查。</summary>
    public bool IsValid => Handle.IsValid && Args is not null &&
        (RejectionPolicyOverride is null || Enum.IsDefined(RejectionPolicyOverride.Value));

    /// <summary>建立不可变预测候选，不立即执行目标，不分配工作号。</summary>
    /// <param name="at">位于本轮开闭区间内的逻辑时刻。</param>
    /// <param name="handle">允许预测的同实例事务句柄。</param>
    /// <param name="args">将由规划器按目标契约检查的非空载荷。</param>
    /// <param name="rejectionPolicyOverride">跨所有者预测只允许可消费策略。</param>
    /// <returns>待统一规划的动作，不能直接调用。</returns>
    public static PredictionCandidate Create(LogicalInstant at, TransactionHandle handle, EncodedValue args,
        RejectionPolicy? rejectionPolicyOverride = null) => new(at, handle, args, rejectionPolicyOverride);
}
