# Avls.Hosting 模块开发手册（Host / Adapter）

- **模块路径**：`src/Avls.Hosting/`
- **程序集 / 命名空间**：`Avls.Hosting`
- **所属层级**：Host / Adapter（内核外独立并发有界宿主程序集）
- **状态**：Kernel R4.1 / Framework V1.1，覆盖推进接替、异常交付及统一关闭

---

## 1. 模块定位与真实子组件依赖图

`Avls.Hosting` 是依 R3.1 架构决策 **R31-D01** 与 **R31-D02** 从 `Avls.Kernel` 拆出的**独立内核外并发有界宿主程序集**（仅引用 `Avls.Kernel` 与 .NET BCL，零第三方 NuGet 依赖，仅使用 Kernel 公开契约）。其唯一职责是隔离多线程外部并发请求与单逻辑驱动内核：通过独占持有排他窄驱动租约 `KernelDriverLease`，以物理有界链表缓冲外部命令、调度与取消请求，在逻辑安全点执行双向公平切片，保障单步后即时检测外部新输入（**R31-F02**）、异步推进请求的步数与提交记录双总预算（**R31-F03**）、O(1) 取消物理槽位回收（F20）及无 AB-BA 死锁的优雅关闭。

```mermaid
flowchart TD
    subgraph Callers["外部多线程调用方 / 模型与 I/O 适配器"]
        C1["SubmitExecuteAsync"]
        C2["SubmitScheduleAsync"]
        C3["SubmitCancelAsync / SubmitCancelAsAdminAsync"]
        C4["AdvanceToAsync / PumpOnce / TryClearFault / GrantExtraSameInstantWork / CloseAsync"]
    end
    subgraph Hosting["Avls.Hosting（独立内核外宿主程序集）"]
        OPT["BoundedKernelHostOptions"]
        BKH["BoundedKernelHost : IDisposable"]
        Q["物理有界链表 _ingressQueue + _inFlightExecuteWaiters + _activeAdvance"]
        GATE["单切片门锁 _sliceGate + 协作驱动信号 _driverSignal"]

        BKH --> OPT
        BKH --> Q
        BKH --> GATE
    end
    subgraph KernelPublic["Avls.Kernel 公开窄契约（零内部可见性）"]
        DL["KernelDriverLease（排他窄驱动租约）"]
        PR["PreparedWorkRequest / DriverStepResult / Receipts"]
        CL["RuntimeClient（绑定主体客户端）"]
    end

    C1 --> BKH
    C2 --> BKH
    C3 --> BKH
    C4 --> BKH
    BKH --> DL
    BKH --> PR
    BKH --> CL
```

---

## 2. 核心类型、枚举与字段不变式字典

| 类型 | 类别 / 关键字段 | 合法值与核心不变式 | 并发与生命周期边界 |
|---|---|---|---|
| `BoundedKernelHostOptions` | `public sealed record` | 下列五项配置须严格 `> 0`：<br/>• `MaxIngressQueueCapacity = 1024`<br/>• `MaxIngressAdmissionsPerBatch = 32`<br/>• `MaxAdvanceStepsPerHostSlice = 32`<br/>• `DefaultMaxStepsPerAdvanceRequest = 1024`<br/>• `DefaultMaxCommitsPerAdvanceRequest = 2048`<br/>同刻追加量 `MaxExtraWorkPerInstant = 4096` 和次数 `MaxRecoveriesPerInstant = 16` 可为零，不可为负 | 在 `BoundedKernelHost` 构造时经 `Validate()` 校验；与 `KernelRuntimeOptions` 完全解耦（R31-D01 / R31-D03） |
| `BoundedKernelHost` | `public sealed : IDisposable` | 独占持有不可为 `null` 且未释放的 `KernelDriverLease`；提供 `(KernelDriverLease, options?, autoDrive)` 主构造与 `(KernelRuntime, options?, autoDrive)` 便捷构造（内部调用 `runtime.AcquireDriverLease()`） | 线程安全对外；`CloseAsync()` 幂等且在释放底层运行实例后自动调用 `_lease.Dispose()` |
| `_ingressQueue` / `PendingIngressRequest` | `LinkedList<PendingIngressRequest>` | 处于 `Queued` 状态的物理节点总数严格满足 `_ingressQueue.Count <= MaxIngressQueueCapacity`；状态单向跃迁 `Queued -> Claimed / Cancelled / Closed` | 仅在短锁 `_queueSync` 内操作链表节点与状态；取消或关闭时清空载荷，认领后保留至接纳完成或异常结算，注册在锁外 `Unregister()` |
| `_inFlightExecuteWaiters` | `Dictionary<WorkId, ExecuteWaiter>` | 追踪已接纳进入内核但尚未结算的编码立即执行请求 | 结算、被取消、停机故障或宿主关闭时必从映射移除并在锁外完成 `TaskCompletionSource`（启用 `RunContinuationsAsynchronously`） |
| `ActiveAdvanceRequest` | `private sealed class` | 追踪当前唯一活跃 `AdvanceToAsync` 请求的 `Target`、`MaxSteps`、`MaxCommits`、`StartNow`、`StartRevision`、`StepsExecuted` 与连续 `_commits` 列表 | 任意时刻至多一个活跃 `AdvanceToAsync`；并发双推进立即抛出 `InvalidOperationException` |
| `_sliceGate` / `_driverSignal` | `SemaphoreSlim(1, 1)` / `SemaphoreSlim(0)` | `_sliceGate` 串行化后台 `DriverLoopAsync`、手动 `PumpOnce`、`TryClearFault`、`GrantExtraSameInstantWork` 与 `ExecuteCloseAsync` 对 `_lease` 的全部驱动访问 | `_signalPending` 合并唤醒信号，避免无界释放 `_driverSignal` |

---

## 3. 核心算法、并发安全、公平性与复杂度

- **入队前隔离与物理槽位 O(1) 取消回收（F20）**：
  - 所有 `SubmitExecute*` / `SubmitSchedule*` 在进入 `_queueSync` 之前先调用 `_lease.TryPrepare*` 完成绑定客户端作用域检查、静态授权、长度与策略检查。不可变字节可以直接传递。输入验证回调只在驱动的接纳安全点执行，绝不在队列锁内或提交线程执行。
  - 入队后若 `CancellationToken` 触发，回调 `CancelQueuedRequest` 在短锁内 O(1) 将 `LinkedListNode` 从 `_ingressQueue` 物理移除、置状态为 `Cancelled`、调用 `请求节点的 ClearPayload()` 立即释放冻结参数引用、解绑 `CancellationTokenRegistration`，随后在锁外先发布取消，再用非阻塞的 `Unregister()` 解除注册。若令牌在挂接期间已触发，迟到的注册会自行解除。即使驱动长期阻塞，万次提交/取消也不会产生墓碑或内存泄漏。
- **两阶段切片与每步后安全点优先接纳（R31-F02 / F19 双向公平）**：
  1. **阶段 A（安全点有界接纳）**：在短锁内初始化活跃 `AdvanceToAsync` 的 `StartNow`/`StartRevision`（确保后续 `Commits` 连续覆盖本批提交），并摘取至多 `MaxIngressAdmissionsPerBatch` 条请求。锁外释放取消注册后逐条调用 `ProcessAdmissionInSlice`：
     - 若活跃 `AdvanceToAsync` 已耗尽 `MaxCommits` 总提交预算，先完结该推进请求（避免提交列表超界）；
     - 调用 `_lease.AdmitPrepared(prepared)` / `_lease.Cancel*` 并将实际产生的 `CommitRecord` 记录至活跃 `AdvanceToAsync`；
     - 某请求因 `MaxPendingWork` 等原因接纳失败仅结算该请求自身，绝不阻塞同批后续 `Cancel` 请求（无队头阻塞）。
  2. **阶段 B（有界步进 + 单步后即时检测外部新输入，R31-F02）**：
     - 只要存在活跃 `AdvanceToAsync` 或待结算 `_inFlightExecuteWaiters`，循环执行最多 `MaxAdvanceStepsPerHostSlice` 次 `_lease.Step(stepTarget)`（确保至少给予一次推进机会，防止持续外部输入饿死模拟推进）；
     - 每次 `Step` 之前与之后均检查活跃 `AdvanceToAsync` 的双总预算（`StepsExecuted >= MaxSteps || CommitsCount >= MaxCommits`）；
     - **R31-F02 关键规则**：每执行完一次 `StepExecuted` 后，立即在短锁内检测 `_ingressQueue.Count > 0`；一旦发现新外部输入（例如外部异步决策结果或用户命令）已到达队列，立即 `break` 终止本切片剩余连续步进，把控制权交还下一安全点的阶段 A 优先接纳，确保外部命令在紧邻的下一个逻辑安全点生效而不被连续切片延迟跨越多步逻辑时间。
     - 若单步结算了某 `SettledWorkId` 或本步提交中某业务事务取消了其他在途 `Execute` 等待者（`CollectCancelledWaiter`），均收集至 `postSliceCompletions` 并由切片在队列锁外逐项完成对应 `TaskCompletionSource`。
- **异步推进双总预算与回执版本连续性（R31-F03 / F21）**：
  - `AdvanceToAsync(target, maxSteps?, maxCommits?, ct)` 默认使用 `DefaultMaxStepsPerAdvanceRequest = 1024` 与 `DefaultMaxCommitsPerAdvanceRequest = 2048` 双重总上限。
  - `TryAdvanceOneAsync(LogicalInstant target, Revision expectedRevision, CancellationToken ct = default)` 先同步拒绝回调重入，再异步等待切片门，在门内比较版本并登记一步、一提交的普通推进请求。释放切片门之后才等待完成。运行中版本不符返回空，不安装请求。匹配后发生的新接纳会先占用提交名额。关闭、故障、取消、同刻限制和已有推进沿用原入口语义。额外版本比较的时间和空间都是常数级。
  - `_commits` 直接收集该推进窗口内所有实际提交（含交错的 `Admission`、`Cancel`、`Execute`、`ScheduledWork`、`RejectionSettlement`、`TimeBoundary`），保证 `StartRevision.Value + Commits.Count == EndRevision.Value` 且内存严格有界（最多 `maxCommits` 条），不依赖有界 `CommitHistoryBuffer`。
  - 达到任一预算上限时调用 `FinishActiveAdvanceOnBudgetLimit`：通过无锁 `_lease.HasDueWorkAtNow()` 判定若恰好 `Now == Target && !HasDueWorkAtNow()` 则返回 `Completed`，否则返回 `BudgetExhausted` 并附带 `(steps=..., commits=...)` 诊断。
- **推进接替（H-01）**
  - `AdvanceToAsync` 入口遇到过去的目标会同步抛出 `ArgumentOutOfRangeException`。此时读取的是已发布的时间，旧单步可能正在演化中。
  - `ClaimAdvanceUnderGate` 在切片门内重读时间、版本，再以短锁比较并认领当前请求。阶段 A 的认领确定接纳批次的统计起点。阶段 B 每个单步都须单独认领，认领就是单步的开始。调用内核之前已经退出短锁。
  - 令牌回调只按对象身份争夺槽位，取消任务无需等待旧单步。已认领的单步可以提交，后续单步不再归它。取消、过期判定或正常结算中先摘槽者负责完成，迟到回调不能清除后继请求。
  - 例如 A 在从 0 演化到 100 时取消，B 在旧步提交前入槽。提交后，目标 50 仅使 B 的任务以参数异常结束，不钳制、不调用该步、不记步或提交。目标 100 仍须按预算处理同刻到期工作。目标 150 从 100 及其对应版本开始计算，不包含 A 的提交。三种情形均保留驱动服务能力。
- **宿主故障与关闭（H-02）**
  - 业务拒绝、预算耗尽、请求取消和过期目标保留各自的结果。内核返回的 `Faulted` 仍可经 `TryClearFault` 恢复。只有宿主本身意外抛错才触发不可逆关闭。除明确的目标比较外，其他参数异常同样按宿主故障处理。
  - 切片的本地批次按已移交前缀与未处理后缀划分。接纳后，执行等待者由 `_inFlightExecuteWaiters` 持有。确定了真实结果的请求进入 `postSliceCompletions`，每项保存交付和失败两个动作。切片逐项尝试发布，一项失败会使对应任务失败，后续真实结果仍继续发布。
  - 故障时先封闭接纳。切片负责交付已知结果、释放批尾载荷并结束未知的批次请求。队列、残留等待者和活动推进槽中结果未知的任务由统一关闭流程以原始故障结束。**异常不能证明请求未执行或状态已回滚**，调用方应核对快照与提交历史，宿主不会自动重试。
  - `CloseAsync` 在查询缓存前检查回调重入。内部 `BeginClose` 只建立一次关闭任务，重复调用返回同一任务，失败也不重做清理。手动 `PumpOnce` 释放切片门后启动关闭并抛出原异常。后台驱动同样先交还切片门，然后发起关闭并退出，不反向等待关闭任务。
  - 正常关闭先将尚未认领的队列请求按 `Closed` 结算，避免取消回调等待排队请求。唤醒并等待驱动后，关闭执行者取得切片门，此时已开始的回调已收尾。若外部关闭恰好与故障切片交付重叠，结果未知的队列请求等待真实回执发布后再结算。
  - 即使等待驱动出错，仍尝试关闭运行实例、结算等待者与活动推进、唤醒 `WorkBlock.Released` 并归还租约。`_lease.Close()` 失败仍调用 `_lease.Dispose()`。关闭任务在上述尝试结束后完成，单个故障保留原始异常和堆栈，独立错误以 `AggregateException` 报告，同一异常按对象身份去重。
- **复杂度**：入队、O(1) 取消物理摘除与单次 `Advance` 记录追加均为 `O(1)`；单切片时间复杂度为 `O(B · log N + S · StepCost)`（`B <= MaxIngressAdmissionsPerBatch`，`S <= MaxAdvanceStepsPerHostSlice`）。

---

## 4. 公开接口与返回/异常矩阵

| 公开入口 | 正常返回 | 前置失败 / 异常 / 拒绝 / 故障矩阵 | 说明 |
|---|---|---|---|
| `BoundedKernelHost(KernelDriverLease / KernelRuntime, options?, autoDrive)` | 构造完成的宿主实例 | 租约为 `null` 抛 `ArgumentNullException`；已释放租约抛 `ObjectDisposedException`；`runtime` 已被占用抛 `InvalidOperationException`；容量、切片或默认预算非正，或同刻恢复配置为负时 抛 `ArgumentOutOfRangeException` | `autoDrive: false` 禁用后台循环，供 `PumpOnce()` 确定性步进 |
| `SubmitExecuteAsync(client, handle, args, ct)` | `Task<ExecuteReceipt>` | 关闭返回 `Closed`；预取消返回 `Cancelled`；`TryPrepareExecute` 失败返回 `Rejected`；队满返回 `BudgetExhausted`；运行时故障/预算耗尽返回 `Faulted`/`BudgetExhausted`（保留已接纳 `WorkId`） | 绝不无限挂起在途任务 |
| `SubmitScheduleAsync(client, handle, args, dueAt, policyOverride?, ct)` | `Task<AdmissionReceipt>` | 关闭返回 `Closed`；预取消返回 `Cancelled`；静态鉴权/策略覆盖越权/输入验证失败/`dueAt < Now`/公共不可用返回 `Rejected`；队满返回 `BudgetExhausted` | 接纳成功不等于已执行 |
| `SubmitCancelAsync(client, workId, ct)` / `SubmitCancelAsAdminAsync(workId, ct)` | `Task<CancelReceipt>` | 关闭返回 `Closed`；`ct` 取消排队请求将任务置为 Canceled；队满返回 `CancelStatus.BudgetExhausted` 和 `Limit=Ingress`；其余按内核 `Cancel` / `CancelAsAdmin` 语义返回 | 普通客户端仅可使用 `SubmitCancelAsync` |
| `AdvanceToAsync(target, maxSteps?, maxCommits?, ct)` | `Task<AdvanceReceipt>` | `maxSteps`/`maxCommits <= 0` 或入口 `target < Now` 同步抛 `ArgumentOutOfRangeException`，安全点才过期则仅任务以此异常结束；并发双推进抛 `InvalidOperationException`；关闭/故障返回对应 `StopReason`；`ct` 取消置任务为 Canceled | 受双总预算约束（R31-F03），返回连续提交列表 |
| `PumpOnce()` | `bool`（本切片是否处理了任何工作） | 若宿主已关闭返回 `false`，意外异常触发关闭并原样抛出 | 同步获取 `_sliceGate` 执行单个完整切片 |
| `TryClearFault(out string? diagnostic)` | `bool` | 宿主/内核已关闭或未处于 `Faulted` 返回 `false`；否则在 `_sliceGate` 下经 `_lease.TryClearFault` 恢复为 `Running` | 允许宿主安全执行故障恢复而不释放独占租约 |
| `GrantExtraSameInstantWork(int additionalAllowance)` | `void` | `additionalAllowance <= 0` 抛 `ArgumentOutOfRangeException`；宿主/租约已关闭抛 `InvalidOperationException` | 同刻追加次数和总量受限，超过限制抛 InvalidOperationException。异步控制器应使用带代次的 TryGrant |
| `CloseAsync()` / `Dispose()` | `Task` / `void` | 幂等共享同一 `_closeTask`，释放后报告原故障或聚合错误 | 释放全部排队与在途等待者，关闭内核并释放 `KernelDriverLease` |
| `GetSnapshot()` / `GetPendingWorkSnapshot()` / `ReadCommitHistory(from)` / `PendingIngressCount` / `Status` | 对应只读诊断快照与计数 | 无锁或短锁读取，不阻塞驱动切片 | 仅限持有宿主实例的受信管理/观测层 |

---

## 5. 语义失明与层级依赖自检

- **源码路径**：`src/Avls.Hosting/BoundedKernelHost.cs`、`src/Avls.Hosting/BoundedKernelHostOptions.cs`、`src/Avls.Hosting/WorkBlock.cs`及 `src/Avls.Hosting/Avls.Hosting.csproj`。
- **依赖验证**：`Avls.Hosting.csproj` 仅包含单一 `<ProjectReference Include="..\Avls.Kernel\Avls.Kernel.csproj" />`，零 `PackageReference`；`Avls.Kernel` 对 `Avls.Hosting` 零反向引用且零 `InternalsVisibleTo("Avls.Hosting")`，宿主通过公开窄契约 `KernelDriverLease` 工作。只有测试程序集 `Avls.Kernel.Tests` 可经宿主友元声明设置单实例内部钩子 `TestHook`，在接纳、步进、交付或关闭边界抛出哨兵异常。未向应用增加故障配置。
- **静态自检**：彻底语义失明，不包含任何人生/设备领域词汇、墙钟读取、`Thread.Sleep`、`Task.Delay`、`#pragma warning disable` 或 `null!`。

---

## 6. 最小可编译接入示例

引用 Avls.Hosting 和 Avls.Kernel，在启用隐式 using 的控制台中运行。先等待立即请求，再推进未来目标。配置在签发租约前检查，避免无效选项占用实例。

```csharp
using Avls.Hosting;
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
using var host = new BoundedKernelHost(runtime);
var receipt = await host.SubmitExecuteAsync(client, echo, bytes);
if (receipt.Status != ExecuteStatus.Committed) throw new InvalidOperationException();
var progress = await host.AdvanceToAsync(new LogicalInstant(10));
Console.WriteLine(progress.EndRevision);
await host.CloseAsync();
```

## 7. 测试覆盖矩阵

| 覆盖目标 | 对应验收编号 | 实际测试落地位置 | 当前证据状态 |
|---|---|---|---|
| 繁忙宿主同刻 `Execute` FIFO 顺序与返回值隔离 | F10 | `tests/Avls.Kernel.Tests/Runtime/Execution/HostFairnessAndConcurrencyTests.cs` (`F10_BusyHostExecute_ShouldRespectFifoAndIsolateResult`) | 已实现并通过 `dotnet test` |
| 旧步取消后接替、过期竞争、同刻处理与版本归属 | H-T01～04 | `tests/Avls.Kernel.Tests/Runtime/Execution/HostInfrastructureTests.cs` | 自动与手动驱动 |
| 批次、等待者、活动槽与延后交付，异常关闭、阻塞唤醒及租约回收 | H-T05～09 | `tests/Avls.Kernel.Tests/Runtime/Execution/HostInfrastructureTests.cs` | 宿主边界独立故障注入 |
| 外部停止与驱动故障并发、缓存关闭任务重入防线 | H-02 / F-01 | `tests/Avls.Kernel.Tests/Runtime/Execution/HostLifecycleIntegrationTests.cs` | 真实应用关闭 |
| 并发输入与持续推进双向公平、无队头阻塞及单步后安全点优先接纳 | F19 / R31-F02 | `tests/Avls.Kernel.Tests/Runtime/Execution/HostFairnessAndConcurrencyTests.cs` | 已实现并通过 `dotnet test` |
| 阻塞驱动下万次提交/取消物理槽位上限与载荷清理验证 | F20 | `tests/Avls.Kernel.Tests/Runtime/Execution/HostFairnessAndConcurrencyTests.cs` (`F20_BlockedDriver10000SubmitCancelCycles_ShouldNeverExceedQueueCapacityOrLeakNodes`) | 已实现并通过 `dotnet test` |
| `CloseAsync` 与 `CancellationToken` 并发无 AB-BA 死锁、在途等待者明确关闭 | §8.3 / Gate 2 | `tests/Avls.Kernel.Tests/Runtime/Execution/HostFairnessAndConcurrencyTests.cs` | 已实现并通过 `dotnet test` |
| 交错 `AdvanceToAsync` 连续提交回执、双总预算（`maxSteps` / `maxCommits`）及宿主故障恢复（`TryClearFault`） | F21 / R31-F03 | `tests/Avls.Kernel.Tests/Runtime/Execution/ReceiptContinuityAndFaultTests.cs` | 已实现并通过 `dotnet test` |
| 异步外部决策模拟（非阻塞、幂等、超时与陈旧代数过滤） | L05 | `tests/Avls.Kernel.Tests/Acceptance/LifeCoreAcceptanceTests.cs` & `samples/Avls.LifeCorePrototype/` | 已实现并通过 `dotnet test` |

---

## 8. 版本演进记录

2026-12-29，受信调用者可以按只读快照版本登记单步，避免查询和推进之间漏过输入。`HostInfrastructureTests.ConditionalStepRechecksAtSafePoint` 覆盖旧步未交还和等待取消，`ConditionalStepYieldsToConcurrentAdmission` 覆盖比较后接纳、按新版本续行和关闭。原批量推进、内核和租约契约不变。

R3.1 拆出独立有界宿主。R4 合并执行和调度的重复入口，所有 Execute 等待者按工作号使用一个结果类型，取消物理回收、双预算和关闭顺序保持。租约在已占用的直接驱动期间无法取得。

控制入口调用 `KernelDriverLease.EnsureOutsideCallback()`，先通过内核现有线程栈判定重入，随后才允许等待切片、排队取消或改变关闭状态。否则回调内的 PumpOnce 会等待当前线程持有的门。见 `HostAndReentrancyR31Tests.C04_HostDefersValidationAndRejectsRecursiveControlBeforeWaiting`，同时验证超长载荷不占槽、排队取消不验证、合法长度的非法内容只在安全点拒绝。

### R4.1 同刻恢复与等待者

`WorkBlock.cs` 保存一代受阻凭据及累计上限。`Blocked` 为空表示没有已观察到的硬限制。`TryGrant(WorkBlock block, int additional)` 先检查回调重入，在切片安全点重验对象身份、时刻、余量和运行状态。非正增量抛异常，重复、超额、关闭及跨实例返回 false。批准后原目标由控制器继续。`Released` 仅是复查信号，已解除时立即可等待。取消到期项、正常恢复或关闭都不会重建宿主。等待者回调异步派发，切片和推进门不跨受阻等待持有。

旧 `GrantExtraSameInstantWork` 用于受信同步管理，共用每时刻额度和次数。不要把它直接交给会重发的异步输入。`WorkBlock.Due` 是首次受阻时的到期数，`AdvanceReceipt.RemainingDue` 取当次切片的精确到期数。统计按有序索引扫描到首项未来工作。`CollectCancelledWaiter` 只处理本次根发布的取消明细，成本与实际取消数成正比。参见 `RecoveryTests` 与 `HostFairnessAndConcurrencyTests.R41_IngressLimitNeverIssuesWorkOrReportsKernelFault`。
