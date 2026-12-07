# Runtime.Execution 模块开发手册（K1）

- **模块路径**：`src/Avls.Kernel/Runtime/Execution/`
- **命名空间**：`Avls.Kernel.Runtime.Execution`
- **所属层级**：K1（`Simulation Runtime`）
- **状态**：M2 核心运行引擎与 M3 薄有界宿主 `BoundedKernelHost` 均已实现并通过 Release 零警告编译（`-warnaserror`）

---

## 1. 模块定位与真实子组件依赖图

`Runtime.Execution` 是整个内核的最高协调层，负责装配期冻结（`KernelRuntimeBuilder`）、配置预算检验（`KernelRuntimeOptions`）、六阶段单步提交引擎（`StepExecutor`）、有界环形历史记录（`CommitHistoryBuffer`）、统一回执模型（`RuntimeReceipts`）、单逻辑驱动者与故障/关闭生命周期管理（`KernelRuntime`），以及负责外部并发接纳与双向公平驱动的薄有界宿主（`BoundedKernelHost`）。本模块可依赖 K0 全部模块以及 K1 的 `Dispatch` 与 `Scheduling`。

```mermaid
flowchart TD
    subgraph External[外部并发调用方 / 应用适配器]
        EXT[SubmitExecuteAsync / SubmitScheduleAsync / SubmitCancelAsync / AdvanceToAsync / PumpOnce]
    end
    subgraph Lower[K0 & K1 Lower Modules]
        PR[Foundation.Primitives]
        ST[Foundation.State]
        TX[Foundation.Transactions]
        DP[Runtime.Dispatch]
        SC[Runtime.Scheduling]
    end
    subgraph RE[Avls.Kernel.Runtime.Execution]
        BKH[BoundedKernelHost]
        OP[KernelRuntimeOptions]
        RC[RuntimeReceipts / StepExecutionDetail]
        HB[CommitHistoryBuffer]
        SE[StepExecutor]
        KB[KernelRuntimeBuilder]
        KR[KernelRuntime]

        EXT --> BKH
        BKH --> KR
        BKH --> RC
        BKH --> DP
        KB --> OP
        KB --> KR
        KR --> OP
        KR --> RC
        KR --> HB
        KR --> SE
        SE --> RC
        SE --> SC
        SE --> DP
        SE --> TX
        HB --> RC
    end
    RE --> Lower
```

---

## 2. 核心类型、枚举与字段不变式字典

| 类型 | 类别 / 关键字段 | 合法值与核心不变式 | 并发与生命周期边界 |
|---|---|---|---|
| `KernelRuntimeOptions` | `public sealed record` | `RuntimeId.IsValid`；`CommitHistoryCapacity >= 0`；其余全部容量与预算 `> 0` | 在 `KernelRuntimeBuilder` 构造及 `Build()` 时校验 |
| `RuntimeStatus` | `enum` | `Running(0)`、`Faulted(1)`、`Closed(2)` | `Closed` 不可逆（`TryClearFault` 返回 `false`）；`Faulted` 仅通过 `TryClearFault` 恢复 |
| `ExecutionStopReason` | `enum` | `Completed(0)`、`StepExecuted(1)`、`BudgetExhausted(2)`、`Faulted(3)`、`Closed(4)` | 描述 `Step` / `AdvanceTo` / `AdvanceToAsync` 返回时的真实停止原因 |
| `ExecuteStatus` / `AdmissionStatus` / `CancelStatus` | `enum` | 严格区分排队/接纳成功、业务拒绝、预算耗尽、故障、取消与关闭 | 接纳成功（`AdmissionRevision`）与最终结算（`SettlementRevision`）明确分离 |
| `CommitHistoryBuffer` | `internal sealed`；循环数组 `_buffer` | 仅保留最近 `_capacity` 条提交记录；`HasGap` 在 `earliest.Value > 1 && fromRevision < earliest`（或 `_capacity == 0 && _latestRevision > 0`）时为 `true` | 短锁 `_sync` 保护并发读取与快照拷贝，绝不依赖此缓冲构造当前批次的 `AdvanceReceipt.Commits` |
| `StepExecutor` | `internal sealed` | 六阶段算法保证每次 `ExecuteStep` 至多发布一次 `CommitRoot` | 到期工作 FIFO 优先于时间边界；边界失败绝不推进 `Now` |
| `KernelRuntimeBuilder` | `public sealed` | 单次构建保护 `_built`；`Build()` 冻结状态与事务注册表并在初始根上校验全部纯最终约束 | 仅限装配期使用 |
| `KernelRuntime` | `public sealed : IWorkSerialIssuer, IDisposable` | `_driverActive`（`Interlocked.CompareExchange`）防并发/重入；`_currentRoot` 通过 `Volatile.Read/Write` 无锁发布 | `GetSnapshot` / `GetPendingWorkSnapshot` / `ReadCommitHistory` 支持任意线程无锁只读 |
| `BoundedKernelHost` | `public sealed : IDisposable`；`_ingressQueue`（`LinkedList`）、`_inFlightExecuteWaiters`、`_sliceGate` | 物理排队节点数受 `MaxIngressQueueCapacity` 严格上限约束；所有 `TaskCompletionSource` 启用 `RunContinuationsAsynchronously` 并在锁外完成 | 短锁 `_queueSync` 仅保护链表与等待者映射，绝不在锁内调用内核或完成 `Task` |

---

## 3. 核心算法、并发安全与复杂度

- **严格前置优先级（`KernelRuntime` 所有驱动入口）**：
  1. **单驱动者与重入防线**：通过 `Interlocked.CompareExchange(ref _driverActive, 1, 0)` 立即拦截多线程并发驱动或活跃回调内部重入，直接抛出 `InvalidOperationException`，不改变根或状态。
  2. **`Closed` 状态拦截**：返回 `Closed` 停止原因或回执；`TryClearFault` 返回 `false`。
  3. **`Faulted` 状态保护**：`Step`/`AdvanceTo`/`Execute`/`Schedule`/`Cancel` 均返回 `Faulted` 结果并保持当前根与待处理工作供诊断；仅 `TryClearFault(out diagnostic)` 清除故障。
  4. **`target < Now` 检查**：处于 `Running` 时若目标时刻早于当前 `Now`，先于任何根修改抛出 `ArgumentOutOfRangeException`。
- **六阶段 `Step` 算法（`StepExecutor.ExecuteStep`）**：
  - **阶段 2（到期工作优先）**：`PendingWork.TryPeekEarliestDue(Now)` 命中时检查 `SameInstantWorkCount < MaxSameInstantWork + _grantedExtraSameInstantWork`；摘除队首并执行事务（`Committed` / `Consumable` `RejectionSettlement` / `MustSucceed` 故障）。
  - **阶段 3（目标完成）**：无到期工作且 `Now == target` 返回 `Completed`（零虚假提交）。
  - **阶段 4–6（正时间边界）**：调用 `BoundaryPlanner.SelectNextBoundary`；创建 `ProposedNow = next` 的单一边界会话，按序执行全部 `Evolvers`（基于 `Before` 结算 `[From, To)`）、同刻选中的 `Predictions`、可选 `BoundaryCoordinators` 与全部 `Constraints`；成功则原子提交 `Now = next` 并重置 `SameInstantWorkCount = 0`，任一阶段失败则整体回滚（`Now` 保持 `From`）并进入 `Faulted`。
- **`BoundedKernelHost` 并发有界接纳、物理回收与双向公平**：
  - **入队前隔离与 O(1) 取消回收（F20）**：`SubmitExecuteAsync` / `SubmitScheduleAsync` 先于入队完成句柄校验与入参隔离，避免非法载荷占用队列；入队后注册 `CancellationToken` 回调，排队期间取消在短锁内 O(1) 摘除 `LinkedListNode`、清空 `FrozenArgs` 引用、注销 `CancellationTokenRegistration` 并在锁外完成为 `Cancelled`，确保万次提交/取消后内存与物理槽位严格受限。
  - **安全点交替切片公平性（F19）**：`RunSingleSliceUnderGate` 先从队列排空至多 `MaxIngressAdmissionsPerBatch` 条请求（某请求因 `MaxPendingWork` 拒绝时仅完成该项而不阻塞后续 `Cancel` 请求），再在 `MaxAdvanceStepsPerHostSlice` 步上限内执行立即结算或推进 `AdvanceToAsync`，保障持续并发输入与长时推进互不饿死。
  - **回执版本连续性（F21）**：活跃 `AdvanceToAsync` 在切片开始接纳前初始化 `StartRevision`，并直接收集期间经 `Admission`、`Cancel`、`Execute`、`RejectionSettlement`、`ScheduledWork` 与 `TimeBoundary` 产生的每一条 `CommitRecord`，保证 `StartRevision.Value + Commits.Count == EndRevision.Value`，不依赖有界历史缓冲。
  - **优雅关闭（§8.3）**：`CloseAsync()` 置位 `_closing`，排空未接纳队列为 `Closed`，等待后台驱动与切片门锁到达安全点后关闭 `KernelRuntime`，并将全部已接纳但未结算的在途 `_inFlightExecuteWaiters` 与 `AdvanceToAsync` 明确完成为 `Closed`（同时在 `KernelRuntime.PendingWork` 保留未结算实例供诊断）。
- **复杂度**：单步到期工作调度为 `O(log N)`；宿主入队/取消物理节点回收为 `O(1)`；`AdvanceReceipt` 收集为 `O(Steps)`。

---

## 4. 公开接口与返回/异常矩阵

| 公开入口 | 正常返回 | 前置失败 / 异常 / 故障语义 | 说明 |
|---|---|---|---|
| `KernelRuntimeBuilder` & `KernelRuntime` | 对应句柄、快照与同步回执 | 并发/重入抛 `InvalidOperationException`；`Running` 下 `target < Now` 抛 `ArgumentOutOfRangeException`；故障/关闭返回对应状态 | 严格区分接纳与结算 |
| `BoundedKernelHost.SubmitExecuteAsync` | `Task<ExecuteReceipt<TResult>>` | 队列满返回 `BudgetExhausted`；入队前校验失败返回 `Rejected`；`ct` 取消排队项返回 `Cancelled`；关停返回 `Closed`；运行时故障/预算停机返回 `Faulted`/`BudgetExhausted`（保留 `WorkId`） | 绝不无限挂起在途任务 |
| `BoundedKernelHost.SubmitScheduleAsync` | `Task<AdmissionReceipt>` | 队列满返回 `BudgetExhausted`；校验失败或 `dueAt < Now` 返回 `Rejected`；`ct` 取消返回 `Cancelled`；关停返回 `Closed` | 接纳成功不等于已执行 |
| `BoundedKernelHost.SubmitCancelAsync` | `Task<CancelReceipt>` | 队列达 `MaxIngressQueueCapacity` 时返回 `CancelStatus.Faulted` 并附带容量上限诊断；`ct` 取消请求本身将任务置为 Canceled；关停返回 `Closed`；其余按内核 `Cancel` 语义返回 | 取消队列不阻塞于队首满额的 `Schedule` |
| `BoundedKernelHost.AdvanceToAsync` | `Task<AdvanceReceipt>` | `target < Now` 抛 `ArgumentOutOfRangeException`；并发双推进抛 `InvalidOperationException`；关停/故障返回对应 `StopReason`；`ct` 取消置任务为 Canceled | 收集全部交错提交记录 |
| `BoundedKernelHost.PumpOnce` / `CloseAsync` | `bool` / `Task` | 外部绕过宿主占用内核抛 `InvalidOperationException`；`CloseAsync` 幂等可重复等待 | `autoDrive: false` 支持确定性步进 |

---

## 5. 语义失明与层级依赖自检

- **源码路径**：`src/Avls.Kernel/Runtime/Execution/*.cs`（共 7 个 `.cs` 文件，含 `BoundedKernelHost.cs`）。
- **依赖验证**：仅引入 `Avls.Kernel.Foundation.*`、`Avls.Kernel.Runtime.Dispatch`、`Avls.Kernel.Runtime.Scheduling` 与 BCL；零引用任何外部程序集或业务领域概念。
- **静态自检**：无墙钟读取、无内核内部定时器、无可变静态字段、零 `Thread.Sleep`/`Task.Delay` 同步假象。

---

## 6. 最小可编译接入示例

以下示例演示通过 `BoundedKernelHost`（`autoDrive: false` 与异步提交）进行并发接纳、单切片推进与优雅关闭：

```csharp
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Execution;

var builder = new KernelRuntimeBuilder();
var owner = builder.RegisterOwner(new NamespaceId("sim.core"), new SymbolName("worker"));
var countKey = builder.RegisterState(owner, new SymbolName("count"), 0);
var incTx = builder.RegisterTransaction<int, int>(
    owner,
    new NamespaceId("sim.core"),
    new SymbolName("inc"),
    (ctx, delta) =>
    {
        var next = ctx.Read(countKey) + delta;
        ctx.Write(countKey, next);
        return next;
    });

using var runtime = builder.Build();
using var host = new BoundedKernelHost(runtime, autoDrive: false);
var execTask = host.SubmitExecuteAsync(incTx, 3);
var advanceTask = host.AdvanceToAsync(runtime.Now + TimeSpan.FromMinutes(1));
while (host.PumpOnce()) { }
var execReceipt = await execTask;
var advanceReceipt = await advanceTask;
await host.CloseAsync();
```

---

## 7. 测试覆盖矩阵（M2 + M3 状态）

| 覆盖目标 | 对应验收编号 | 测试落地位置（由测试编写者同步维护） | 当前证据状态 |
|---|---|---|---|
| 空闲/阻塞同刻 `Execute` 队列、步进预算、故障停机恢复、确定性重放与溢出 | F10 / F15–F18 / F22 / F23 | `tests/Avls.Kernel.Tests/Runtime/Execution/RuntimeExecutionTests.cs` | 已实现并通过 `dotnet test` |
| 并发输入、持续推进与关闭/取消竞态的双向公平（`Barrier`/`TCS`） | F19 | `tests/Avls.Kernel.Tests/Runtime/Execution/HostFairnessAndConcurrencyTests.cs` | 已实现并通过 `dotnet test` |
| 阻塞驱动下万次提交/取消物理槽位与载荷清理验证 | F20 | `tests/Avls.Kernel.Tests/Runtime/Execution/HostFairnessAndConcurrencyTests.cs` | 已实现并通过 `dotnet test` |
| `AdvanceReceipt.Commits` 连续性、`CommitHistoryBuffer` 缺口与在途关闭语义 | F21 / §8.3 | `tests/Avls.Kernel.Tests/Runtime/Execution/ReceiptContinuityAndFaultTests.cs` | 已实现并通过 `dotnet test` |
| 严格无环依赖 DAG、零可变静态字段与语义失明扫描 | 架构门禁 | `tests/Avls.Kernel.Tests/Runtime/Execution/ArchitectureBoundaryTests.cs` | 已实现并通过 `dotnet test` |

---

## 8. 版本演进记录

- **2026-12-07（M2 / P2）**：按 R3 全新实现 `Runtime.Execution` 核心 6 个文件。
- **2026-12-07（M3 / P3）**：新增 `BoundedKernelHost.cs`，实现物理有界链表接纳队列、O(1) 取消物理清理、安全点双向公平切片、在途 `Execute` 结算关联、连续版本回执收集与优雅关闭；同步更新本手册八要素。
- **2026-12-07（M4 / P4）**：修复 `BoundedKernelHost` 在 Phase A/B 间隙附着 `AdvanceToAsync` 起始版本号初始化及时间边界内取消在途 `Execute` 的及时结算检查。
- **2026-12-07（Gate 2 修复）**：修复 `BoundedKernelHost.CloseAsync()` 在持有 `_queueSync` 时同步进入 `CloseCoreAsync()` 导致的 `CancellationTokenRegistration.Dispose()` AB-BA 死锁，并补充 `SubmitCancelAsync` 队列满返回 `CancelStatus.Faulted` 文档说明。
