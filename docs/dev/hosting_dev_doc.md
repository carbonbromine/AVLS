# Avls.Hosting 模块开发手册（Host / Adapter）

- **模块路径**：`src/Avls.Hosting/`
- **程序集 / 命名空间**：`Avls.Hosting`
- **所属层级**：Host / Adapter（内核外独立并发有界宿主程序集）
- **状态**：Kernel R3.1 全新拆出并实现，通过 Release 零警告编译（`-warnaserror`）

---

## 1. 模块定位与真实子组件依赖图

`Avls.Hosting` 是依 R3.1 架构决策 **R31-D01** 与 **R31-D02** 从 `Avls.Kernel` 拆出的**独立内核外并发有界宿主程序集**（仅引用 `Avls.Kernel` 与 .NET BCL，零第三方 NuGet 依赖，零 `InternalsVisibleTo` 特权）。其唯一职责是隔离多线程外部并发请求与单逻辑驱动内核：通过独占持有排他窄驱动租约 `KernelDriverLease`，以物理有界链表缓冲外部命令、调度与取消请求，在逻辑安全点执行双向公平切片，保障单步后即时检测外部新输入（**R31-F02**）、异步推进请求的步数与提交记录双总预算（**R31-F03**）、O(1) 取消物理槽位回收（F20）及无 AB-BA 死锁的优雅关闭。

```mermaid
flowchart TD
    subgraph Callers["外部多线程调用方 / 模型与 I/O 适配器"]
        C1["SubmitExecuteAsync / SubmitExecuteExportAsync"]
        C2["SubmitScheduleAsync / SubmitScheduleExportAsync"]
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
| `BoundedKernelHostOptions` | `public sealed record` | 五项配置均须严格 `> 0`：<br/>• `MaxIngressQueueCapacity = 1024`<br/>• `MaxIngressAdmissionsPerBatch = 32`<br/>• `MaxAdvanceStepsPerHostSlice = 32`<br/>• `DefaultMaxStepsPerAdvanceRequest = 1024`<br/>• `DefaultMaxCommitsPerAdvanceRequest = 2048` | 在 `BoundedKernelHost` 构造时经 `Validate()` 校验；与 `KernelRuntimeOptions` 完全解耦（R31-D01 / R31-D03） |
| `BoundedKernelHost` | `public sealed : IDisposable` | 独占持有不可为 `null` 且未释放的 `KernelDriverLease`；提供 `(KernelDriverLease, options?, autoDrive)` 主构造与 `(KernelRuntime, options?, autoDrive)` 便捷构造（内部调用 `runtime.AcquireDriverLease()`） | 线程安全对外；`CloseAsync()` 幂等且在释放底层运行实例后自动调用 `_lease.Dispose()` |
| `_ingressQueue` / `PendingIngressRequest` | `LinkedList<PendingIngressRequest>` | 处于 `Queued` 状态的物理节点总数严格满足 `_ingressQueue.Count <= MaxIngressQueueCapacity`；状态单向跃迁 `Queued -> Claimed / Cancelled / Closed` | 仅在短锁 `_queueSync` 内操作链表节点与状态；摘除或取消时立即 `ClearPayload()` 并返回 `CancellationTokenRegistration` 在锁外 `Dispose()` |
| `_inFlightExecuteWaiters` | `Dictionary<WorkId, InFlightExecuteWaiter>` | 追踪已接纳进入内核但尚未结算的强类型（`TypedExecuteWaiter<TResult>`）与结构化（`StructuredExecuteWaiter`）立即执行请求 | 结算、被取消、停机故障或宿主关闭时必从映射移除并在锁外完成 `TaskCompletionSource`（启用 `RunContinuationsAsynchronously`） |
| `ActiveAdvanceRequest` | `private sealed class` | 追踪当前唯一活跃 `AdvanceToAsync` 请求的 `Target`、`MaxSteps`、`MaxCommits`、`StartNow`、`StartRevision`、`StepsExecuted` 与连续 `_commits` 列表 | 任意时刻至多一个活跃 `AdvanceToAsync`；并发双推进立即抛出 `InvalidOperationException` |
| `_sliceGate` / `_driverSignal` | `SemaphoreSlim(1, 1)` / `SemaphoreSlim(0)` | `_sliceGate` 串行化后台 `DriverLoopAsync`、手动 `PumpOnce`、`TryClearFault`、`GrantExtraSameInstantWork` 与 `CloseCoreAsync` 对 `_lease` 的全部驱动访问 | `_signalPending` 合并唤醒信号，避免无界释放 `_driverSignal` |

---

## 3. 核心算法、并发安全、公平性与复杂度

- **入队前隔离与物理槽位 O(1) 取消回收（F20）**：
  - 所有 `SubmitExecute*` / `SubmitSchedule*` 在进入 `_queueSync` 之前先调用 `_lease.TryPrepare*` 完成绑定客户端作用域检查、静态授权、结构化 Schema 检验与参数冻结隔离，避免非法请求占用队列槽位。
  - 入队后若 `CancellationToken` 触发，回调 `CancelQueuedRequest` 在短锁内 O(1) 将 `LinkedListNode` 从 `_ingressQueue` 物理移除、置状态为 `Cancelled`、调用 `PreparedWorkRequest.ClearPayload()` 立即释放冻结参数引用、解绑 `CancellationTokenRegistration`，随后**在锁外**释放注册句柄并完成任务。即使驱动长期阻塞，万次提交/取消也不会产生墓碑或内存泄漏。
- **两阶段切片与每步后安全点优先接纳（R31-F02 / F19 双向公平）**：
  1. **阶段 A（安全点有界接纳）**：在短锁内初始化活跃 `AdvanceToAsync` 的 `StartNow`/`StartRevision`（确保后续 `Commits` 连续覆盖本批提交），并摘取至多 `MaxIngressAdmissionsPerBatch` 条请求。锁外释放取消注册后逐条调用 `ProcessAdmissionInSlice`：
     - 若活跃 `AdvanceToAsync` 已耗尽 `MaxCommits` 总提交预算，先完结该推进请求（避免提交列表超界）；
     - 调用 `_lease.AdmitPrepared(prepared)` / `_lease.Cancel*` 并将实际产生的 `CommitRecord` 记录至活跃 `AdvanceToAsync`；
     - 某请求因 `MaxPendingWork` 等原因接纳失败仅结算该请求自身，绝不阻塞同批后续 `Cancel` 请求（无队头阻塞）。
  2. **阶段 B（有界步进 + 单步后即时检测外部新输入，R31-F02）**：
     - 只要存在活跃 `AdvanceToAsync` 或待结算 `_inFlightExecuteWaiters`，循环执行最多 `MaxAdvanceStepsPerHostSlice` 次 `_lease.Step(stepTarget)`（确保至少给予一次推进机会，防止持续外部输入饿死模拟推进）；
     - 每次 `Step` 之前与之后均检查活跃 `AdvanceToAsync` 的双总预算（`StepsExecuted >= MaxSteps || CommitsCount >= MaxCommits`）；
     - **R31-F02 关键规则**：每执行完一次 `StepExecuted` 后，立即在短锁内检测 `_ingressQueue.Count > 0`；一旦发现新外部输入（例如外部异步决策结果或用户命令）已到达队列，立即 `break` 终止本切片剩余连续步进，把控制权交还下一安全点的阶段 A 优先接纳，确保外部命令在紧邻的下一个逻辑安全点生效而不被连续切片延迟跨越多步逻辑时间。
     - 若单步结算了某 `SettledWorkId` 或本步提交中某业务事务取消了其他在途 `Execute` 等待者（`CollectCancelledInFlightWaiters`），均收集至 `postSliceCompletions` 并在切片 `finally` 块锁外完成对应 `TaskCompletionSource`。
- **异步推进双总预算与回执版本连续性（R31-F03 / F21）**：
  - `AdvanceToAsync(target, maxSteps?, maxCommits?, ct)` 默认使用 `DefaultMaxStepsPerAdvanceRequest = 1024` 与 `DefaultMaxCommitsPerAdvanceRequest = 2048` 双重总上限。
  - `_commits` 直接收集该推进窗口内所有实际提交（含交错的 `Admission`、`Cancel`、`Execute`、`ScheduledWork`、`RejectionSettlement`、`TimeBoundary`），保证 `StartRevision.Value + Commits.Count == EndRevision.Value` 且内存严格有界（最多 `maxCommits` 条），不依赖有界 `CommitHistoryBuffer`。
  - 达到任一预算上限时调用 `FinishActiveAdvanceOnBudgetLimit`：通过无锁 `_lease.HasDueWorkAtNow()` 判定若恰好 `Now == Target && !HasDueWorkAtNow()` 则返回 `Completed`，否则返回 `BudgetExhausted` 并附带 `(steps=..., commits=...)` 诊断。
- **无 AB-BA 死锁的优雅关闭（`CloseAsync`）**：
  - `CloseAsync()` 在 `_queueSync` 内仅幂等创建 `_closeTask` 与置位 `_closing = true`，随即在**锁外**异步启动 `CloseCoreAsync()`：
    1. 短锁内排空全部未接纳 `_ingressQueue`，记录其 `CancellationTokenRegistration`；锁外依次 `Dispose()` 注册（彻底杜绝锁内 `Dispose()` 等待同步取消回调回抢 `_queueSync` 的 AB-BA 死锁），并完成全部排队项为 `Closed`；
    2. 唤醒并等待后台 `_driverTask` 自然退出；
    3. 获取 `_sliceGate` 后调用 `_lease.Close()` 不可逆关闭底层运行实例；
    4. 短锁内取出剩余 `_inFlightExecuteWaiters` 与 `_activeAdvance`，锁外释放注册并明确全部完成为 `ExecuteStatus.Closed` / `ExecutionStopReason.Closed`；
    5. 最后调用 `_lease.Dispose()` 归还排他驱动租约。
- **复杂度**：入队、O(1) 取消物理摘除与单次 `Advance` 记录追加均为 `O(1)`；单切片时间复杂度为 `O(B · log N + S · StepCost)`（`B <= MaxIngressAdmissionsPerBatch`，`S <= MaxAdvanceStepsPerHostSlice`）。

---

## 4. 公开接口与返回/异常矩阵

| 公开入口 | 正常返回 | 前置失败 / 异常 / 拒绝 / 故障矩阵 | 说明 |
|---|---|---|---|
| `BoundedKernelHost(KernelDriverLease / KernelRuntime, options?, autoDrive)` | 构造完成的宿主实例 | 租约为 `null` 抛 `ArgumentNullException`；已释放租约抛 `ObjectDisposedException`；`runtime` 已被占用抛 `InvalidOperationException`；任意配置 `<= 0` 抛 `ArgumentOutOfRangeException` | `autoDrive: false` 禁用后台循环，供 `PumpOnce()` 确定性步进 |
| `SubmitExecuteAsync<TArgs, TResult>(client, handle, args, ct)` | `Task<ExecuteReceipt<TResult>>` | 关闭返回 `Closed`；预取消返回 `Cancelled`；`TryPrepareExecute` 失败返回 `Rejected`；队满返回 `BudgetExhausted`；运行时故障/预算耗尽返回 `Faulted`/`BudgetExhausted`（保留已接纳 `WorkId`） | 绝不无限挂起在途任务 |
| `SubmitExecuteExportAsync(client, exportId / publicName, input, ct)` | `Task<StructuredExecuteReceipt>` | 同上；公共导出未找到/未授权/Schema 非法在入队前返回 `Rejected`；执行期动态不可用走 `Rejected`（`CAPABILITY_UNAVAILABLE`） | 通过公共导出标识或精确名称提交结构化命令 |
| `SubmitScheduleAsync<TArgs, TResult>(client, handle, args, dueAt, policyOverride?, ct)` | `Task<AdmissionReceipt>` | 关闭返回 `Closed`；预取消返回 `Cancelled`；静态鉴权/策略覆盖越权/参数隔离/`dueAt < Now`/公共不可用返回 `Rejected`；队满返回 `BudgetExhausted` | 接纳成功不等于已执行 |
| `SubmitScheduleExportAsync(client, exportId, input, dueAt, ct)` | `Task<AdmissionReceipt>` | 同上；接纳安全点自动复核 `CapabilityAccessModes.Schedule` 动态可用性 | 返回 `AdmissionReceipt` |
| `SubmitCancelAsync(client, workId, ct)` / `SubmitCancelAsAdminAsync(workId, ct)` | `Task<CancelReceipt>` | 关闭返回 `Closed`；`ct` 取消排队请求将任务置为 Canceled；队满返回 `CancelStatus.Faulted` 附容量诊断；其余按内核 `Cancel` / `CancelAsAdmin` 语义返回 | 普通客户端仅可使用 `SubmitCancelAsync` |
| `AdvanceToAsync(target, maxSteps?, maxCommits?, ct)` | `Task<AdvanceReceipt>` | `maxSteps`/`maxCommits <= 0` 或 `target < Now` 抛 `ArgumentOutOfRangeException`；并发双推进抛 `InvalidOperationException`；关闭/故障返回对应 `StopReason`；`ct` 取消置任务为 Canceled | 受双总预算约束（R31-F03），返回连续提交列表 |
| `PumpOnce()` | `bool`（本切片是否处理了任何工作） | 若宿主已关闭返回 `false` | 同步获取 `_sliceGate` 执行单个完整切片 |
| `TryClearFault(out string? diagnostic)` | `bool` | 宿主/内核已关闭或未处于 `Faulted` 返回 `false`；否则在 `_sliceGate` 下经 `_lease.TryClearFault` 恢复为 `Running` | 允许宿主安全执行故障恢复而不释放独占租约 |
| `GrantExtraSameInstantWork(int additionalAllowance)` | `void` | `additionalAllowance <= 0` 抛 `ArgumentOutOfRangeException`；宿主/租约已关闭抛 `InvalidOperationException` | 在 `_sliceGate` 下经 `_lease.GrantExtraSameInstantWork` 放行同刻额度 |
| `CloseAsync()` / `Dispose()` | `Task` / `void` | 幂等安全，可并发多次调用共享同一 `_closeTask` | 释放全部排队与在途等待者，关闭内核并释放 `KernelDriverLease` |
| `GetSnapshot()` / `GetPendingWorkSnapshot()` / `ReadCommitHistory(from)` / `PendingIngressCount` / `Status` | 对应只读诊断快照与计数 | 无锁或短锁读取，不阻塞驱动切片 | 仅限持有宿主实例的受信管理/观测层 |

---

## 5. 语义失明与层级依赖自检

- **源码路径**：`src/Avls.Hosting/BoundedKernelHost.cs`、`src/Avls.Hosting/BoundedKernelHostOptions.cs`（共 **2** 个 `.cs` 文件）及 `src/Avls.Hosting/Avls.Hosting.csproj`。
- **依赖验证**：`Avls.Hosting.csproj` 仅包含单一 `<ProjectReference Include="..\Avls.Kernel\Avls.Kernel.csproj" />`，零 `PackageReference`；`Avls.Kernel` 对 `Avls.Hosting` 零反向引用且零 `InternalsVisibleTo("Avls.Hosting")`，证明宿主完全仅通过公开窄契约 `KernelDriverLease` 工作。
- **静态自检**：彻底语义失明，不包含任何人生/设备领域词汇、墙钟读取、`Thread.Sleep`、`Task.Delay`、`#pragma warning disable` 或 `null!`。

---

## 6. 最小可编译接入示例

以下示例演示使用 R3.1 真实 `Avls.Hosting` 与 `Avls.Kernel` API 构造独占宿主的绑定主体提交、公共导出异步执行、双预算异步推进、故障恢复与优雅关闭：

```csharp
using Avls.Hosting;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;

var builder = new KernelRuntimeBuilder();
var owner = builder.RegisterOwner(new NamespaceId("sim.core"), new SymbolName("worker"));
var ext = builder.RegisterExternalPrincipal(new NamespaceId("ext.host"), new SymbolName("client"));
var countKey = builder.RegisterState(owner, new SymbolName("count"), 0);

var intSchema = StructuredSchema.Object([new StructuredPropertySchema("delta", StructuredSchema.Integer(minimum: 1))]);
var intCodec = new DelegateStructuredCodec<int>(
    el => el.TryGetProperty("delta", out var p) && p.TryGetInt32(out var v) ? (true, v, string.Empty) : (false, 0, "Invalid"),
    v => StructuredPayload.FromJson($"{{\"count\":{v}}}"));

var (_, incExport) = builder.RegisterTool<int, int>(
    owner,
    new NamespaceId("sim.core"),
    new SymbolName("inc"),
    (ctx, delta) =>
    {
        var next = ctx.Read(countKey) + delta;
        ctx.Write(countKey, next);
        return next;
    },
    TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable,
    new ExportRegistrationOptions
    {
        PublicName = "worker.inc",
        Description = "增加计数",
        InputSchema = intSchema
    },
    intCodec,
    intCodec);

builder.GrantAccess(incExport, ext, CapabilityAccessModes.Execute | CapabilityAccessModes.Schedule);

using var runtime = builder.Build();
var client = runtime.CreateClient(ext);

var hostOptions = new BoundedKernelHostOptions
{
    MaxIngressQueueCapacity = 1024,
    MaxIngressAdmissionsPerBatch = 32,
    MaxAdvanceStepsPerHostSlice = 32,
    DefaultMaxStepsPerAdvanceRequest = 1024,
    DefaultMaxCommitsPerAdvanceRequest = 2048
};

using var host = new BoundedKernelHost(runtime, hostOptions, autoDrive: false);
var execTask = host.SubmitExecuteExportAsync(client, "worker.inc", StructuredPayload.FromJson("{\"delta\":5}"));
var advanceTask = host.AdvanceToAsync(runtime.Now + TimeSpan.FromMinutes(1), maxSteps: 64, maxCommits: 128);

while (host.PumpOnce()) { }

var execReceipt = await execTask;
var advanceReceipt = await advanceTask;
await host.CloseAsync();
```

---

## 7. 测试覆盖矩阵

| 覆盖目标 | 对应验收编号 | 实际测试落地位置 | 当前证据状态 |
|---|---|---|---|
| 繁忙宿主同刻 `Execute` FIFO 顺序与返回值隔离 | F10 | `tests/Avls.Kernel.Tests/Runtime/Execution/HostFairnessAndConcurrencyTests.cs` (`F10_BusyHostExecute_ShouldRespectFifoAndIsolateResult`) | 已实现并通过 `dotnet test` |
| 并发输入与持续推进双向公平、无队头阻塞及单步后安全点优先接纳 | F19 / R31-F02 | `tests/Avls.Kernel.Tests/Runtime/Execution/HostFairnessAndConcurrencyTests.cs` | 已实现并通过 `dotnet test` |
| 阻塞驱动下万次提交/取消物理槽位上限与载荷清理验证 | F20 | `tests/Avls.Kernel.Tests/Runtime/Execution/HostFairnessAndConcurrencyTests.cs` (`F20_BlockedDriver10000SubmitCancelCycles_ShouldNeverExceedQueueCapacityOrLeakNodes`) | 已实现并通过 `dotnet test` |
| `CloseAsync` 与 `CancellationToken` 并发无 AB-BA 死锁、在途等待者明确关闭 | §8.3 / Gate 2 | `tests/Avls.Kernel.Tests/Runtime/Execution/HostFairnessAndConcurrencyTests.cs` | 已实现并通过 `dotnet test` |
| 交错 `AdvanceToAsync` 连续提交回执、双总预算（`maxSteps` / `maxCommits`）及宿主故障恢复（`TryClearFault`） | F21 / R31-F03 | `tests/Avls.Kernel.Tests/Runtime/Execution/ReceiptContinuityAndFaultTests.cs` | 已实现并通过 `dotnet test` |
| 异步外部决策模拟（非阻塞、幂等、超时与陈旧代数过滤） | L05 | `tests/Avls.Kernel.Tests/Acceptance/LifeCoreAcceptanceTests.cs` & `samples/Avls.LifeCorePrototype/` | 已实现并通过 `dotnet test` |

---

## 8. 版本演进记录

- **2026-12-07（R3.1 新建程序集）**：
  1. 依 **R31-D01** 与 **R31-D02** 将原位于 `Avls.Kernel.Runtime.Execution` 的 `BoundedKernelHost` 完整迁出至独立程序集 `src/Avls.Hosting/`，新增独立配置类型 `BoundedKernelHostOptions`，仅通过 `KernelDriverLease` 排他窄边界驱动 `KernelRuntime`；
  2. 新增 **R31-F02** 单步后外部队列安全点即时检测，确保外部输入在紧邻下一逻辑安全点优先接纳；
  3. 新增 **R31-F03** `AdvanceToAsync` 总步数（默认 1024）与总提交记录数（默认 2048）双预算约束；
  4. 新增公共结构化导出提交入口 `SubmitExecuteExportAsync` / `SubmitScheduleExportAsync`，区分绑定客户端取消 `SubmitCancelAsync(client, workId)` 与管理员取消 `SubmitCancelAsAdminAsync(workId)`；
  5. 暴露受 `_sliceGate` 与独占租约保护的 `TryClearFault(out string?)` 与 `GrantExtraSameInstantWork(int)`，使宿主托管实例可安全恢复故障与放宽同刻预算而无需释放租约；
  6. 完整保留 Gate 2 修复的无 AB-BA 死锁 `CloseAsync()` 实现与 F20 物理槽位 O(1) 取消清理。
