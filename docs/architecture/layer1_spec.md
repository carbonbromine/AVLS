# Layer 1 Runtime Foundation — 实现规格（待主架构验收）

本文件描述当前实现而非永久冻结 API。行为目标见 [开发指导](../dev/layer1_development_guide.md)。原总体架构基线原文未取得；本文仅补充 L1 五职责域，不重建或替代原文。

## 1. 职责和依赖

| 职责域 | 实现 | 依赖 |
|---|---|---|
| State | State/OwnedState.cs | Primitives、BCL |
| Transactions | Transactions/TransactionSession.cs、CommitData.cs | State、Primitives、BCL；窄 IMessageDispatch 数据契约 |
| Messaging | Messaging/MessageRouter.cs | Transactions 窄契约、State、Primitives、BCL |
| Scheduling | Scheduling/BoundaryPlanner.cs | State、Transactions 边界数据、Primitives、BCL |
| Runtime Coordination | Runtime/RuntimeCore.cs | 上述四域、Primitives、BCL |

同一 Avls.Kernel 生产程序集；L0 无上层依赖，L1 不引用 L2/L3/Life Core。CommitRoot 包含 StateRoot（运行身份、时刻、Revision、冻结值及局部写入版本）、pending work、序号、微步骤、最近一次提交事实及最近显式终态结算记录。RuntimeCore 是唯一发布者，Monitor 串行写入，Volatile.Read/Write 原子取得或发布根。

## 2. 装配、状态与权限

RuntimeConfiguration 在运行开始前注册 Participant、Owner、StateKey<T>、OperationKey<T>、QueryKey<TRequest,TResult>、约束、预测、网格、演化与边界回调。每份配置仅创建一个 RuntimeCore，创建时冻结并校验初态。Owner 与 Participant 为运行作用域引用身份，具有稳定注册序号；同名实例可独立存在，一个 Participant 可持多个 Owner。NamespaceId 仅为名称。重复局部地址、未初始化符号、未知或跨实例句柄拒绝。可信装配模块可读取完整只读视图；仅实际活跃 Participant 能写其 Owner。Allow 授予目标参与者调用权，具体操作还需符合 OperationUse。RuntimeClient 仅暴露注册为 External 的命令/查询；RuntimeCore 是受信任操作者而非任意外部插件权限入口。

RegisterJson 为显式 JSON codec；Register 允许受信任纯 encode/decode。权威值存放在运行时独占复制的字节中，读取物化独立值；同样应用于 operation payload 和 fact。自定义 codec 必须可复现、无副作用、无可变别名，且适用类型能够无损往返。JSON 不是任意 CLR 对象图的通用克隆器，不声称验证任意 codec 纯度。null 拒绝；已注册值可表达自己的 Option。没有动态 schema 删除或注册。

Snapshot 固定运行身份、Now、Revision 与状态。VersionOf 给出精确状态地址的作用域令牌；显式同值写入也更新 LastWrite。初始 Revision=0，根发生权威变化时 checked +1；纯查询及无变更的内部事务不递增。旧快照按引用生命周期保留，不自动保存全部历史。RuntimeView 固定同一根的状态、pending 与事实。

## 3. 事务和通信

TransactionContext 仅在同步活跃调用帧和原线程有效；Before 固定已提交初态，Current 读取当前草稿。Invoke 按授权切换到目标 Participant，不另开事务或入队。普通拒绝使当前草稿拒绝；捕获越权、异常或超深调用仍会污染事务并禁止发布。TryCandidate 提供一级子草稿，包含状态、时间、pending、序号、微步骤和事实；拒绝完整丢弃，接受后合并且最终约束重验。约束按注册序只读检查 Before/Current；候选与最终使用完整约束集合。禁止嵌套候选、异步写入和同 Runtime 写者重入。回调和 codec 为可信短时同步代码，不是恶意同进程沙箱。

Query 使用固定已提交视图，事务内 QueryBefore/QueryCurrent 使用对应短时只读视图。Command 经 Admit 正式接纳，返回稳定 WorkId、有效时间与接纳版本；不是处理成功。Defer 在事务内分配 checked 序号、冻结 payload、记录直接 Cause 与 Issuer，原子发布。Cancel 仅允许同一发起参与者取消其尚待执行内部工作；外部待处理项由可信 RuntimeCore.CancelPending 处置。WorkId.Restore 只复原坐标，不提供权限。

FactRecord 是提交事实，不是广播或投递协议。RuntimeView.Facts 仅保留最新根变更中的事实；AdvanceResult 中的每项 TransactionResult 可携带事实及写入、安排、取消摘要，调用方需要历史时自行导出。最近显式终态结算及恢复诊断可读取；没有永久 Event Store。

## 4. 逻辑时间与运行顺序

初始逻辑时刻显式指定。AdvanceTo 拒绝过去目标或不可表示的跨度；相同目标处理当前到期工作但不制造正时长演化。根内工作顺序为 (instant, microstep, stable sequence)。当前已接纳同刻工作按此顺序执行，派生即时工作进入下一微步骤；未来工作从微步骤 0 开始。时间推进选择 target、下一待执行时刻、固定原点网格、预测建议中的最早值，保留重合原因。预测每次重新运行，必须严格晚于 Now 且不超过候选 horizon；无效建议使推进故障。网格计算用 Int128 防止跨零差值溢出。

边界事务先设草稿 Now=end，随后按注册顺序执行 [start,end) 演化，再执行强制边界协调，最终校验并一次发布状态、时间、工作和事实；普通到期项随后执行。演化应依据 Before 和领域提供的联合模型，禁止用边界后状态倒算先前区间。BoundaryInterval.Reason/IsSemantic 区分调用目标截断与真实预测、网格或工作边界；纯截断不应触发额外领域决策。回调仍执行，领域需检查原因。线性整数模型可验证分段语义等价，Revision 不要求相同。不提供试探式自适应步长/通用数值求解器。

## 5. 接纳、结果、预算与恢复

RuntimeCore.Admit 先检查取消和 ingress 容量，进入单写者 gate 后再次检查、校验路由与时间、冻结 payload 和前提、分配序号与 Revision，原子入根。未指定时刻在正式接纳的 Now 生效；过去时刻拒绝。并发调用以实际取得 gate 的接纳顺序为准，而非线程启动顺序。前提在处理时按局部 LastWrite 重验；冲突有独立终态结算，失败业务草稿不提交。

AdvanceTo 是显式有界批次；达到目标且当前无到期项才 Reached。Committed 原子消费工作与提交业务变更；普通 Rejected 默认阻塞，注册 rejectIsTerminal 才允许独立拒绝结算；Conflict 独立结算。Faulted 保留必要工作或失败区间并阻止越过；RetryBlocked 明确释放阻塞供下一次显式驱动，SettleBlocked 为可信操作者带理由终态处置。取消只在安全边界观测，不撤销既有提交。Close 拒绝新的写入和推进，保留快照及未结算工作，已注册只读查询仍可使用。

默认正整数限制：参与深度 32、pending 1024、每提交事实 1024、每批边界 128、每同刻工作 1024、每批工作 4096、每同刻微步骤 256、ingress 64。超 ingress/pending 的外部接纳返回 Backpressure；事务内超容量故障并回滚。每次显式 AdvanceTo 重置执行预算；不自动重试或继续。长推进交还控制权后可以接纳新输入。可信同步回调不可强行抢占。实现仅保证进程存活期间的可靠性。

## 6. 最小使用

```csharp
using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.Transactions;

var config = new RuntimeConfiguration();
var p = config.RegisterParticipant(new NamespaceId("counter"));
var owner = config.RegisterOwner(p, new NamespaceId("counter"));
var count = config.RegisterJson(owner, new SymbolName("value"), 0);
var add = config.RegisterJsonOperation<int>(p, new SymbolName("add"),
    OperationUse.External, (ctx, n) =>
    {
        ctx.Write(count, checked(ctx.ReadCurrent(count) + n));
        return true;
    });
var runtime = new RuntimeCore(config, LogicalInstant.Zero);
var accepted = runtime.Client.Admit(add, 3);
var result = runtime.AdvanceTo(LogicalInstant.Zero);
var value = runtime.Snapshot.Read(count); // 3
runtime.Close();
```

完整独立应用见 samples/Avls.Kernel.DeviceDemo，验收证据见 [执行报告](../dev/layer1_execution_report.md)。不实现 L2 任务/资源/执行/通知、L3 完整宿主、Life Core、跨进程持久化、热插拔、旧 API 兼容或任意代码安全隔离。
