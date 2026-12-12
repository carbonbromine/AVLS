# Execution 模块开发手册 · Kernel R4

## 1. 组件与依赖

`src/Avls.Kernel/Runtime/Execution` 实现同步单驱动、工作接纳、原子发布和回执。直接驱动与租约驱动复用同一执行器。调用端选择一种驱动方式。

```mermaid
flowchart TD
  B[KernelRuntimeBuilder] --> R[KernelRuntime]
  R --> C[RuntimeClient]
  R --> L[KernelDriverLease]
  L --> R
  R --> S[StepExecutor]
  S --> P[BoundaryPlanner]
  S --> D[TransactionRegistry]
  S --> T[TransactionSession]
  T --> G[CommitRoot]
  R --> H[CommitHistoryBuffer]
  C --> D
```

## 2. 类型与不变量

|对象|权威内容及限制|
|---|---|
|`KernelRuntimeOptions`|默认工作上限 4096、同刻 256、嵌套 16、推进 1024 步、历史 256、单值 65536 字节。历史容量允许为零，其余须为正。|
|`KernelRuntimeBuilder`|单次构建，先注册身份再注册定义，逐项声明读取和能力授权。Build 检查初始约束，冻结注册表。|
|`PreparedWorkRequest`|不透明包只持有本实例标识、真实调用者、句柄、不可变字节及时间策略。预备不占工作号。|
|`CommitRoot`|时间、版本、状态、待处理索引和顺序号组成同一只读根。工作身份单独签发，回滚不复用。|
|`DriverStepResult`|一次最多一个提交，只有命中的立即工作可由 `ToExecuteReceipt` 转换。`HasResult` 区分合法空字节和无结果。|
|`RuntimeClient`|固定主体，仅发现与只读查询。不可获取管理员快照、取消权或租约。|

## 3. 从接纳到发布

1. 预检绑定身份、静态权限、参数上限及策略覆盖。接纳安全点在当前根检查时间，运行纯输入验证器，定时提交还检查动态可用性。条件满足才签发工作号、分配同刻顺序、提交接纳记录。立即请求也按同刻 FIFO 排队。
2. 每步先检查故障、关闭、目标和同刻预算。若有到期工作，从草稿摘除最早项，以实际签发者复核权限与动态条件，在事务帧中校验输出。可消费拒绝只提交摘除，必要工作失败保留原根。
3. 无到期工作且目标尚远时，全量预测至目标或最近计划。对最早正区间按注册顺序执行演化，从 Before 取基准，按确定次序复核并执行同刻预测，再运行边界协调和最终约束。正区间一次发布，落在边界的计划和衍生工作由后续单步继续处理。详见 [Scheduling](scheduling_dev_doc.md)。
4. 故障不得跨过失败边界。有限历史用 `HasGap` 明示淘汰，回执以起止版本和实际记录对账。连续同刻预算跨 Advance 保留，只有正时间推进清空相应计数。
5. 驱动和签发租约先争取同一原子标记，再比对租约，最后释放标记。回调栈按线程隔离，递归驱动或借用失效查询会投毒当前线程上的所有活跃回调。其他线程单纯竞争只拒绝竞争者。

## 4. 接口与失败矩阵

|入口|成功与可恢复失败|协议或生命周期问题|
|---|---|---|
|`RegisterState / RegisterTransaction / RegisterQuery`|返回非泛型句柄，Export 仅附加策略|空验证器、重复身份、跨实例或冻结后注册均拒绝|
|`Execute(client,handle,args)`|`Committed` 返回已验字节，`Rejected` 检查 WorkId 区分未接纳和已结算|`Faulted / BudgetExhausted / Closed`，已接纳时保留身份，禁止误读旧结果|
|`Schedule(client,handle,args,dueAt,...)`|`Accepted` 只表示接纳。非法载荷、过去时间或动态不可用时拒绝|回调异常为故障，禁止使用客户端覆盖他人的拒绝策略|
|`Cancel / CancelAsAdmin`|签发者或目标所有者可取消，未命中返回 NotFound|Invalid、Unauthorized、Faulted、Closed 各有独立状态|
|`Step / AdvanceTo`|StepExecuted 或 Completed，耗尽预算可从 EndNow 继续|反向目标、非法预算抛参数异常，故障需明确恢复|
|`AcquireDriverLease / Close / TryClearFault`|租约独占，Close 不可逆，清障不跳步|活跃租约下直接驱动、重复签发和回调重入抛 InvalidOperationException|

## 5. 边界自检

本层仅依赖 K0、Dispatch、Scheduling 与 BCL。不解码、不调用异步服务，不使用墙钟，不向业务回调分发管理接口。历史与全量快照仅限可信管理端。查询异常不改变权威根，事务内协议违规优先于可消费拒绝。

## 6. 可编译示例

引用 Avls.Kernel，在控制台顶层执行。显式放行任意字节只适合回显这种无需解释内容的契约。

```csharp
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;

var builder = new KernelRuntimeBuilder();
var owner = builder.RegisterOwner(new("example"), new("service"));
var echo = builder.RegisterTransaction(owner, new("demo"), new("echo"),
    (_, input) => input, TransactionPermissions.ExternalExecutable,
    new(RejectionPolicy.Consumable, PayloadValidators.AnyBytes, PayloadValidators.AnyBytes));
using var runtime = builder.Build();
var client = runtime.CreateClient(owner);
var bytes = EncodedValue.CopyFrom([0xff, 0x00]);
var receipt = runtime.Execute(client, echo, bytes);
if (!receipt.HasResult || receipt.Result?.Length != 2)
    throw new InvalidOperationException("回显未提交。");
```

## 7. 测试映射

|文件（tests/Avls.Kernel.Tests/Runtime 下）|断言|
|---|---|
|Execution/RuntimeExecutionTests.cs|F10–13、F15–18、F22–24，同刻次序、失败时刻、清障、历史缺口、租约与直接驱动竞争|
|Execution/ReceiptContinuityAndFaultTests.cs|混合接纳与推进的版本连续性、故障回执|
|Execution/HostAndReentrancyR31Tests.cs|线程级重入与无关竞争、租约与关闭|
|Dispatch/EncodedContractTests.cs|输入验证重入、输出非法、过期只读帧、整根回滚|
|Execution/ArchitectureBoundaryTests.cs|编译依赖和禁止领域语义|

## 8. 版本变化

R4 删除泛型执行、独立结构化调用及双结果。接纳与执行仍为不同提交。接纳前拒绝不产生工作号，成功的嵌套结果只有在根提交后才能当成最终结果。

控制入口调用 `KernelDriverLease.EnsureOutsideCallback()`，先通过内核现有线程栈判定重入，随后才允许等待切片、排队取消或改变关闭状态。否则回调内的 PumpOnce 会等待当前线程持有的门。见 `HostAndReentrancyR31Tests.C04_HostDefersValidationAndRejectsRecursiveControlBeforeWaiting`，同时验证超长载荷不占槽、排队取消不验证、合法长度的非法内容只在安全点拒绝。

### R4.1 分项预算

`RuntimeReceipts.cs` 增加可组合的 `BudgetLimit`。接纳失败为 Pending，宿主队满为 Ingress，两者均无新工作号。推进切片触及 Steps 或 Commits 时继续原目标。若仍有到期工作而同刻额度耗尽，同时返回 SameInstant 和剩余到期数。完成优先，实际故障保持故障。只有正时间推进会重置当刻额度。可消费拒绝也消耗一次工作。`StepExecutor` 直接在触限分支记录原因，禁止解析诊断文本。

查询原工作时区分 `CommitSource.RejectionSettlement`、Execute、ScheduledWork、Cancel 及父提交的 `CancelledWork`。事务内取消没有独立 Revision，历史缺口不可反推业务结果。详见 [恢复与查询](framework_dev_doc.md) 和 `RecoveryTests`。
