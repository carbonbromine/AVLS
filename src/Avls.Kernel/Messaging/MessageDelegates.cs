// ============================================================================
// 模块分层：Layer 1 - Messaging（Avls.Kernel.Messaging）
// 文件职责：定义强类型只读查询、顶层命令、同步参与者操作与 R06 状态变化路由规则的
//           核心回调委托契约。本文件不持有任何注册表、路由逻辑或事务会话状态。
// ============================================================================

using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Messaging;

/// <summary>
/// 表示基于只读状态视图执行的纯查询处理器委托。
/// </summary>
/// <typeparam name="TRequest">经值隔离证明或编解码器保护的查询请求类型（逆变）。</typeparam>
/// <typeparam name="TResult">经值隔离证明或编解码器保护的查询结果类型（协变）。</typeparam>
/// <param name="view">仅在本次查询调用期间有效的只读状态视图；禁止缓存或跨线程逃逸。</param>
/// <param name="request">已完成隔离物化的查询请求参数。</param>
/// <returns>确定性计算得到的查询结果；跨边界返回前将按注册策略重新冻结与物化。</returns>
/// <remarks>
/// 查询处理器必须为纯只读、短时且确定性的同步逻辑：不得修改权威状态、不得安排工作、不得依赖墙钟或随机数。
/// 在事务内通过 <c>QueryBefore</c> 或 <c>QueryCurrent</c> 调用期间，当前活动事务帧会被暂时挂起，
/// 以阻止处理器通过捕获的 <see cref="TransactionContext"/> 旁路写入草稿。
/// </remarks>
public delegate TResult QueryHandler<in TRequest, out TResult>(IReadOnlyStateView view, TRequest request);

/// <summary>
/// 表示负责在顶层事务帧中执行待处理命令的处理器委托。
/// </summary>
/// <typeparam name="TPayload">经值隔离证明或编解码器保护的命令载荷类型（逆变）。</typeparam>
/// <param name="context">绑定到命令目标参与者顶层活动帧的受限事务上下文；不授予全局提交或回滚权限。</param>
/// <param name="payload">从独占冻结存储中新物化的命令载荷副本。</param>
/// <returns>指示本次命令草稿阶段接受或正常拒绝（含可选处置覆盖策略）的 <see cref="CommandResult"/>。</returns>
/// <remarks>
/// 每次执行（包括阻塞工作项经显式恢复后重试）均会从不可变冻结缓冲重新物化 <paramref name="payload"/>，
/// 确保失败尝试对可变载荷对象的任何就地修改都不会污染后续重试。
/// 返回 <see cref="CommandResult.Accept"/> 仅表示处理器接受草稿，仍须通过全部全局最终约束方可原子发布。
/// </remarks>
public delegate CommandResult CommandHandler<in TPayload>(TransactionContext context, TPayload payload);

/// <summary>
/// 表示在同一次顶层事务内被其他授权参与者同步调用的参与者操作处理器委托（对应 R04）。
/// </summary>
/// <typeparam name="TRequest">经值隔离保护的同步请求参数类型（逆变）。</typeparam>
/// <typeparam name="TResult">经值隔离保护的暂存返回值类型。</typeparam>
/// <param name="context">绑定到被调目标参与者受限子帧的事务上下文，与调用方共享当前私有草稿。</param>
/// <param name="request">已完成隔离物化的请求参数副本。</param>
/// <returns>携带隔离暂存返回值或结构化拒绝原因的 <see cref="ParticipantResult{TResult}"/>。</returns>
/// <remarks>
/// 被调方在子帧中仅能写入自己独占拥有的 <see cref="OwnerId"/> 状态槽位；调用方父帧在本次回调期间处于暂停状态。
/// 若返回正常拒绝，直接调用会立即将当前草稿标记为拒绝态；若调用方需要回退试探，必须使用显式试探候选（<c>TryCandidate</c> / <c>TryInvokeCandidate</c>）。
/// </remarks>
public delegate ParticipantResult<TResult> ParticipantHandler<in TRequest, TResult>(
    TransactionContext context,
    TRequest request);

/// <summary>
/// 表示 R06 状态变化路由规则的纯只读载荷工厂委托，用于根据已提交前的合法草稿状态决定是否派生同刻后续命令。
/// </summary>
/// <typeparam name="TPayload">目标命令的准确载荷类型。</typeparam>
/// <param name="view">仅在本次规则求值期间有效的双版本只读校验视图（<see cref="TransactionValidationView.Before"/> 与 <see cref="TransactionValidationView.Current"/>）。</param>
/// <param name="payload">当返回 <see langword="true"/> 时输出待冻结并随本事务原子暂存的目标命令载荷；返回 <see langword="false"/> 时忽略。</param>
/// <returns>若需要派生一条同刻下一微步骤的后续命令则返回 <see langword="true"/>；否则返回 <see langword="false"/>。</returns>
/// <remarks>
/// 本委托仅在顶层事务通过全部全局最终约束后按确定性顺序（<c>(Order, Index)</c>）调用，
/// 且同一条规则在单次提交内即使命中多个订阅状态键也只会合并求值一次。
/// 禁止在工厂内执行任何外部副作用、异步操作或缓存 <paramref name="view"/> 引用。
/// </remarks>
public delegate bool StateChangePayloadFactory<TPayload>(TransactionValidationView view, out TPayload payload);
