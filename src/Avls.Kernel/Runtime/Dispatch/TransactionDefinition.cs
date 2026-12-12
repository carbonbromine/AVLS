// ============================================================================
// 模块分层：K1 - Avls.Kernel.Runtime.Dispatch
// 文件职责：声明非泛型事务处理委托、强制注册配置与单一事务定义。
// ============================================================================

using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.Transactions;

namespace Avls.Kernel.Runtime.Dispatch;

/// <summary>在被调用者的写权帧内同步处理一个已验证的不可变载荷。</summary>
/// <param name="context">仅本次回调及其当前线程有效的事务上下文。</param>
/// <param name="args">已通过绑定输入契约的单值。</param>
/// <returns>必须通过绑定输出契约的非空引用，空序列是否合法由契约决定。</returns>
public delegate EncodedValue TransactionHandler(TransactionContext context, EncodedValue args);

/// <summary>事务注册时必须显式选择拒绝策略和双向验证器，任何入口共用同一配置。</summary>
/// <param name="DefaultRejectionPolicy">顶层业务拒绝时保留工作或消费结算的策略。</param>
/// <param name="InputValidator">接纳、嵌套或预测规划时调用的纯输入验证器。</param>
/// <param name="OutputValidator">处理函数正常返回后、提交前的纯输出验证器。</param>
public sealed record TransactionRegistrationOptions(
    RejectionPolicy DefaultRejectionPolicy, PayloadValidator InputValidator, PayloadValidator OutputValidator);

/// <summary>封装唯一持有处理委托的事务定义。目录仅持有策略，不能单独执行命令。</summary>
internal sealed record TransactionDefinition(
    TransactionHandle Handle, TransactionHandler Handler, TransactionRegistrationOptions Options, CapabilityPolicy Policy);
