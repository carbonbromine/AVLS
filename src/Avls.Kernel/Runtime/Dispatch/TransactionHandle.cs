// ============================================================================
// 模块分层：K1 - Runtime.Dispatch（Avls.Kernel.Runtime.Dispatch）
// 文件职责：定义类型化且绑定运行实例的事务句柄 TransactionHandle<TArgs, TResult>，
//           封装非泛型 TransactionToken 供调度、分派及外部调用方强类型使用。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;

namespace Avls.Kernel.Runtime.Dispatch;

/// <summary>
/// 表示绑定到特定运行实例的强类型已注册事务定义句柄。
/// </summary>
/// <typeparam name="TArgs">事务输入参数类型。</typeparam>
/// <typeparam name="TResult">事务返回值类型（无额外返回载荷时通常为 <see cref="Unit"/>）。</typeparam>
/// <remarks>
/// <para>
/// <see cref="TransactionHandle{TArgs, TResult}"/> 仅引用静态事务定义，不代表单次待执行实例（见 <see cref="WorkId"/>）。
/// 同一句柄可携带不同参数被反复执行或安排；取消某个待执行实例不会注销该句柄对应的定义。
/// </para>
/// </remarks>
public readonly record struct TransactionHandle<TArgs, TResult>
{
    internal TransactionHandle(TransactionToken token)
    {
        Token = token;
    }

    /// <summary>
    /// 获取底层非泛型窄事务标识，供 K0 工作索引及内部注册表解析。
    /// </summary>
    internal TransactionToken Token { get; }

    /// <summary>
    /// 获取所属运行实例的诊断标识；未初始化时返回 <c>default(RuntimeId)</c>。
    /// </summary>
    public RuntimeId RuntimeId => Token.RuntimeId;

    /// <summary>
    /// 获取拥有该事务处理函数的领域权威身份。
    /// </summary>
    public OwnerId Owner => Token.Owner;

    /// <summary>
    /// 获取事务所属命名空间。
    /// </summary>
    public NamespaceId Namespace => Token.Namespace;

    /// <summary>
    /// 获取事务符号名称。
    /// </summary>
    public SymbolName Name => Token.Name;

    /// <summary>
    /// 获取该事务允许触发的入口权限标志。
    /// </summary>
    public TransactionPermissions Permissions => Token.Permissions;

    /// <summary>
    /// 获取该事务的默认显式业务拒绝策略。
    /// </summary>
    public RejectionPolicy DefaultRejectionPolicy => Token.DefaultRejectionPolicy;

    /// <summary>
    /// 获取一个值，指示当前句柄是否已有效绑定运行实例且与泛型参数类型完全匹配。
    /// </summary>
    public bool IsValid =>
        Token.IsValid &&
        Token.ArgsType == typeof(TArgs) &&
        Token.ResultType == typeof(TResult);

    /// <summary>
    /// 返回用于诊断的可读句柄文本表示。
    /// </summary>
    /// <returns>底层 <see cref="TransactionToken"/> 的字符串表示。</returns>
    public override string ToString() => Token.ToString();
}
