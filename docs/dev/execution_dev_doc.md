# Runtime.Execution 模块开发手册（K1）

- **模块路径**：`src/Avls.Kernel/Runtime/Execution/`
- **命名空间**：`Avls.Kernel.Runtime.Execution`
- **所属层级**：K1（`Simulation Runtime`）
- **状态**：Kernel R3.1 已实现并通过 Release 零警告编译（`-warnaserror`）

---

## 1. 模块定位与真实子组件依赖图

`Runtime.Execution` 是 `Avls.Kernel` 内部的最高协调层，负责装配期冻结与能力授权配置（`KernelRuntimeBuilder`）、核心事务机预算配置（`KernelRuntimeOptions`）、六阶段单步提交引擎（`StepExecutor`）、有界环形历史记录（`CommitHistoryBuffer`）、统一回执与不透明预备包（`RuntimeReceipts` / `PreparedWorkRequest` / `DriverStepResult`）、受限绑定主体客户端（`RuntimeClient`）、排他窄驱动租约（`KernelDriverLease`），以及单逻辑驱动者与重入/竞态隔离管理（`KernelRuntime`）。

在 R3.1 中，原并发有界宿主 `BoundedKernelHost` 已按 R31-D01 彻底迁出至独立内核外宿主程序集 `Avls.Hosting`（详见 [`hosting_dev_doc.md`](./hosting_dev_doc.md)），仅通过 `KernelDriverLease` 窄契约与本模块交互。本模块可依赖 K0 全部模块以及 K1 的 `Dispatch` 与 `Scheduling`，零引用 `Avls.Hosting` 或任何业务程序集。

```mermaid
flowchart TD
    subgraph External["外部调用方与独立宿主层"]
        HOST["Avls.Hosting: BoundedKernelHost（仅持 KernelDriverLease）"]
        PLUGIN["外部适配器 / 决策插件（仅持 RuntimeClient）"]
    end
    subgraph Lower["K0 & K1 Lower Modules"]
        PR["Foundation.Primitives"]
        ST["Foundation.State"]
        TX["Foundation.Transactions (ICallbackScopeTracker / IWorkSerialIssuer)"]
        DP["Runtime.Dispatch (CapabilityCatalog / TransactionRegistry)"]
        SC["Runtime.Scheduling (BoundaryPlanner)"]
    end
    subgraph RE["Avls.Kernel.Runtime.Execution"]
        OP["KernelRuntimeOptions"]
        RC["RuntimeReceipts / PreparedWorkRequest / DriverStepResult"]
        HB["CommitHistoryBuffer"]
        SE["StepExecutor"]
        CL["RuntimeClient"]
        DL["KernelDriverLease"]
        KB["KernelRuntimeBuilder"]
        KR["KernelRuntime : IWorkSerialIssuer, ICallbackScopeTracker, IDisposable"]

        HOST --> DL
        PLUGIN --> CL
        DL --> KR
        DL --> RC
        CL --> KR
        CL --> DP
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
| `KernelRuntimeOptions` | `public sealed record` | 仅保留内核核心预算：`RuntimeId`、`InitialInstant`、`MaxPendingWork(4096)`、`MaxSameInstantWork(256)`、`MaxInvokeDepth(16)`、`MaxStepsPerAdvance(1024)`、`CommitHistoryCapacity(256)`；宿主队列参数已迁出至 `BoundedKernelHostOptions` | 在 `KernelRuntimeBuilder` 构造及 `Build()` 时校验 |
| `RuntimeStatus` | `enum` | `Running(0)`、`Faulted(1)`、`Closed(2)` | `Closed` 不可逆（`TryClearFault` 返回 `false`）；`Faulted` 仅通过 `TryClearFault` 恢复 |
| `ExecutionStopReason` | `enum` | `Completed(0)`、`StepExecuted(1)`、`BudgetExhausted(2)`、`Faulted(3)`、`Closed(4)` | 描述 `Step` / `AdvanceTo` / 宿主 `AdvanceToAsync` 的停止原因 |
| `ExecuteStatus` / `AdmissionStatus` / `CancelStatus` | `enum` | 严格区分接纳成功、业务拒绝、预算耗尽、故障、取消与关闭；`ExecuteReceipt<TResult>` 与 `StructuredExecuteReceipt` 分离 `AdmissionRevision` 与 `SettlementRevision` | 取消状态明确区分 `Unauthorized`、`Invalid`、`NotFound`、`Cancelled`、`Faulted`、`Closed` |
| `PreparedWorkRequest` | `public sealed class`；`ClearPayload()` | 不透明已预备请求包，封装已校验的 `Scope`、`Token`、`FrozenArgs`、`Caller`、`IsImmediateExecute`、`DueAt`、`IsPublicPath`、`ExportId`、`RejectionPolicyOverride`、`EncodeStructuredResult` | 仅由 `KernelDriverLease.TryPrepare*` 内部构造，防止宿主侧篡改主体或绕过参数隔离；`ClearPayload()` 支持队列取消/关闭时立即释放引用 |
| `DriverStepResult` | `public sealed record` | 面向 `KernelDriverLease` 暴露的窄单步结果，含 `Receipt`、`SettledWorkId`、`WorkOutcome`、`IsolatedResult`、`HasIsolatedResult`、`StructuredResult`、`Rejection` | 绝不暴露内部 `CommitRoot`、`TransactionSession` 或 `TransactionRegistry` |
| `RuntimeClient` | `public sealed class`；`RuntimeId`、`Principal` | 由 `KernelRuntime.CreateClient(ExternalPrincipalId)` 或 `CreateClient(OwnerId)` 签发；禁止包装 `RuntimeAdmin` 主体 | 仅暴露 `Discover`、`TryResolveExport`、`Query`、`QueryExport`；零全量快照、零待处理表、零驱动权、零管理员取消权；全部读取在单一已提交稳定根上无锁并发执行 |
| `KernelDriverLease` | `public sealed class : IDisposable` | 同一 `KernelRuntime` 任意时刻至多一个活跃租约（`Interlocked.CompareExchange`）；租约活跃期间阻断所有直接调用 `KernelRuntime` 的写/驱动入口 | 仅暴露 `TryPrepare*`、`AdmitPrepared`、`Cancel`、`CancelAsAdmin`、`Step`、`TryClearFault`、`GrantExtraSameInstantWork`、`Close` 及只读状态/快照/历史查询 |
| `CommitHistoryBuffer` | `internal sealed`；循环数组 `_buffer` | 仅保留最近 `_capacity` 条提交记录；`HasGap` 在 `earliest.Value > 1 && fromRevision < earliest`（或 `_capacity == 0 && _latestRevision > 0`）时为 `true` | 短锁 `_sync` 保护并发读写 |
| `StepExecutor` | `internal sealed` | 六阶段单步引擎，执行到期工作（含执行期静态授权 + 动态可用性复核 + 结构化结果编码回滚）与正时间边界（含跨所有者公开预测演化后安全跳过） | 每次 `ExecuteStep` 至多发布一次 `CommitRoot` |
| `KernelRuntimeBuilder` | `public sealed` | 单次构建保护 `_built`；`RegisterTransaction` 强制要求显式 `permissions`；支持 `RegisterExternalPrincipal`、`ExportTransaction`、`RegisterTool`、`RegisterQuery`、`ExportQuery`、`RegisterQueryTool`、`GrantAccess`、`GrantQueryAccess`、`GrantAccessToGroup` | `Build()` 冻结全部注册表并在初始根上校验全部纯最终约束 |
| `KernelRuntime` | `public sealed : IWorkSerialIssuer, ICallbackScopeTracker, IDisposable` | `_activeDriverLease` 独占租约；`_driverActive` 原子驱动锁；`_callbackScopesByThread` 线程级活跃回调栈；`_currentRoot` 无锁发布 | `GetSnapshot` / `GetPendingWorkSnapshot` / `ReadCommitHistory` / `RuntimeClient` 查询支持任意线程并发只读 |

---

## 3. 核心算法、并发安全与复杂度

- **回调重入投毒 vs 无关线程并发竞争的严格区分（R31-F04 / R31-D11）**：
  - `KernelRuntime` 实现 `ICallbackScopeTracker`，在 `_callbackScopesByThread`（按 `CurrentManagedThreadId` 索引的栈）中登记当前线程所处的全部活跃回调作用域（事务帧、区间演化、边界预测、纯最终约束、只读查询、动态可用性谓词）。
  - 每次进入 `EnterDriverGuard(KernelDriverLease? callerLease = null)` 或 `AcquireDriverLease()` 时按以下顺序校验：
    1. **同线程活跃回调重入**：若当前线程在 `_callbackScopesByThread` 中存在活跃回调栈，先构造 `InvalidOperationException`，依次调用栈上全部 `onReentrantViolation(ex)` 投毒当前会话/视图，再向外抛出异常——即便回调代码 `catch` 该异常也绝不可能提交被污染草稿。
    2. **独占驱动租约校验**：若 `_activeDriverLease != null && !ReferenceEquals(_activeDriverLease, callerLease)`，直接向调用线程抛出 `InvalidOperationException`，不污染任何合法事务。
    3. **无关线程并发竞争**：`Interlocked.CompareExchange(ref _driverActive, 1, 0) != 0` 时仅拒绝竞争线程并抛出 `InvalidOperationException`，**绝不毒化**正在另一合法线程上运行的活跃事务。
- **六阶段 `Step` 算法（R3.1 升级要点）**：
  - **阶段 2（到期工作执行与防 TOCTOU）**：
    - 摘除 `(DueAt, OrderSequence)` FIFO 队首，创建携带 `Origin`、`CurrentWorkId` 与 `ICallbackScopeTracker` 的 `TransactionSession`；
    - 执行目标处理器前，以 `dueWork.Issuer.Principal` 与 `dueWork.Issuer.IsPublicPath` 复核静态授权及当前权威状态下的动态可用性：不可用时绝不进入目标 handler，标记 `CAPABILITY_UNAVAILABLE` 按普通 `RejectionSettlement` 消费（R31-A06/A08）；可用性谓词违规时投毒进入 `Faulted`；
    - 若 `dueWork.EncodeStructuredResult == true`，在 `FinalizeRoot` 前完成结构化结果编码；编码异常立即投毒并整根回滚（R31-E02）。
  - **阶段 4–6（正时间边界与跨所有者公开预测安全跳过 R31-D08）**：
    - `BoundaryPlanner.SelectNextBoundary` 全量重算并校验预测器所有者权限；
    - 在边界草稿上依次运行 `Evolvers` → `Predictions`（跨所有者公开预测先基于演化后 `CurrentState` 复核 `CapabilityAccessModes.Predict` 动态可用性，不可用时安全跳过而不触发边界故障）→ 可选 `BoundaryCoordinators` → 全部 `Constraints`；
    - 成功则原子发布 `Now = nextInstant` 并重置 `SameInstantWorkCount = 0` 与 `_grantedExtraSameInstantWork = 0`；失败则整体回滚并置为 `Faulted`。
- **受权取消与管理员取消隔离（R31-D04）**：
  - `Cancel(RuntimeClient client, WorkId workId)` 校验 `client` 归属本运行实例，仅当 `client.Principal` 等于 `entry.Issuer.Principal` 或 `client.Principal` 为目标事务定义 `Owner` 时允许物理移除并发布 `CommitSource.Cancel` 根，否则返回 `CancelStatus.Unauthorized`。
  - `CancelAsAdmin(WorkId workId)` 仅暴露于 `KernelRuntime` 与 `KernelDriverLease`（绝不暴露于 `RuntimeClient`），供受信宿主/运维路径执行强制取消。
- **公共 `Schedule` 接纳期动态可用性检验（R31-D07）**：
  - `AdmitPreparedWithoutDriverGuard` 对非即时公共调度请求（`!IsImmediateExecute && IsPublicPath`）在写入待处理表前同步评估 `CapabilityAccessModes.Schedule` 动态可用性；不可用时直接返回 `AdmissionStatus.Rejected` 而不污染队列；谓词违规时进入 `RuntimeStatus.Faulted`。
- **复杂度**：单步到期工作调度与物理删除为 `O(log N)`；`AcquireDriverLease` / `EnterDriverGuard` 正常路径为 `O(1)`；`RuntimeClient.Query` 无锁读取最新根为 `O(1)` + 业务查询耗时。

---

## 4. 公开接口与返回/异常矩阵

| 公开入口 | 正常返回 | 前置失败 / 异常 / 故障语义 | 说明 |
|---|---|---|---|
| `KernelRuntimeBuilder.RegisterTransaction` | `TransactionHandle<TArgs, TResult>` | 构建后抛 `InvalidOperationException`；重复注册抛 `InvalidOperationException`；非法参数抛 `ArgumentException` | **必须显式传入 `TransactionPermissions`**，默认私有不导出 |
| `KernelRuntimeBuilder.RegisterTool` / `RegisterQueryTool` | `(Handle, ExportId)` | 预检全部配置与 `IStructuredCodec` 失败即抛异常，不留下半注册定义 | 便捷原子注册 + 唯一公共导出包装 |
| `KernelRuntimeBuilder.ExportTransaction` / `ExportQuery` / `GrantAccess*` | `ExportId` / `void` | 重复导出、对私有定义授权或命令/查询模式交叉授权均抛异常 | `GrantAccess` 不能越过定义未开放的触发入口 |
| `KernelRuntime.CreateClient(ExternalPrincipalId / OwnerId)` | `RuntimeClient` | 非法或跨实例主体抛 `ArgumentException` | 仅暴露发现与只读查询，绝不暴露全量快照或写入口 |
| `KernelRuntime.AcquireDriverLease()` | `KernelDriverLease` | 已有活跃租约或回调重入抛 `InvalidOperationException` | 租约释放前直接调用 `KernelRuntime` 驱动方法均抛 `InvalidOperationException` |
| `KernelRuntime.Execute` / `ExecuteExport`（`RuntimeClient`） | `ExecuteReceipt<TResult>` / `StructuredExecuteReceipt` | 并发/重入/租约占用抛 `InvalidOperationException`；未授权/Schema 非法返回 `Rejected`；动态不可用走 `Rejected`（`CAPABILITY_UNAVAILABLE`）；预算耗尽返回 `BudgetExhausted` | `ExecuteExport` 支持 `ExportId` 或精确 `publicName` |
| `KernelRuntime.Schedule` / `ScheduleExport`（`RuntimeClient`） | `AdmissionReceipt` | 同上；`dueAt < Now` 或公共调度当前不可用返回 `Rejected`；队满返回 `BudgetExhausted` | 非目标所有者禁止覆盖 `rejectionPolicyOverride` |
| `KernelRuntime.Cancel(client, workId)` / `CancelAsAdmin(workId)` | `CancelReceipt` | 无效/跨实例身份返回 `Invalid`；非签发者且非目标所有者返回 `Unauthorized`；不存在返回 `NotFound` | `CancelAsAdmin` 跳过主体匹配，仅限受信管理层 |
| `KernelRuntime.Step` / `AdvanceTo` | `StepReceipt` / `AdvanceReceipt` | `Running` 下 `target < Now` 抛 `ArgumentOutOfRangeException`；`Closed`/`Faulted` 返回对应 `StopReason` | 保证 `StartRevision + Commits.Count == EndRevision` |
| `KernelRuntime.TryClearFault` / `GrantExtraSameInstantWork` / `Close` | `bool` / `void` | `Close` 不可逆；`GrantExtraSameInstantWork(<=0)` 抛 `ArgumentOutOfRangeException`；`Closed` 下 `TryClearFault` 返回 `false` | `KernelDriverLease` 同步暴露对应受租约保护的 `TryClearFault` 与 `GrantExtraSameInstantWork` |
| `KernelDriverLease` 全部驱动方法 | 对应预备/接纳/步进/取消/恢复结果 | 已释放租约调用抛 `ObjectDisposedException`；回调重入投毒并抛 `InvalidOperationException` | 供 `Avls.Hosting` 实现内核外有界并发宿主 |

---

## 5. 语义失明与层级依赖自检

- **源码路径**：`src/Avls.Kernel/Runtime/Execution/*.cs`（共 **8** 个 `.cs` 文件：`CommitHistoryBuffer.cs`、`KernelDriverLease.cs`、`KernelRuntime.cs`、`KernelRuntimeBuilder.cs`、`KernelRuntimeOptions.cs`、`RuntimeClient.cs`、`RuntimeReceipts.cs`、`StepExecutor.cs`）。
- **依赖验证**：仅引入 `Avls.Kernel.Foundation.*`、`Avls.Kernel.Runtime.Dispatch`、`Avls.Kernel.Runtime.Scheduling` 与 BCL；零引用 `Avls.Hosting`、任何外部程序集或业务领域概念。
- **静态自检**：无墙钟读取、无内核内部定时器、无可变静态字段、零 `Thread.Sleep`/`Task.Delay`、零 `#pragma warning disable`、零 `null!`。

---

## 6. 最小可编译接入示例

以下示例演示使用 R3.1 真实 API 完成装配、签发 `RuntimeClient`、直接驱动执行与只读查询，以及获取 `KernelDriverLease` 移交独占驱动权：

```csharp
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;

var builder = new KernelRuntimeBuilder();
var owner = builder.RegisterOwner(new NamespaceId("sim.core"), new SymbolName("worker"));
var ext = builder.RegisterExternalPrincipal(new NamespaceId("ext.cli"), new SymbolName("operator"));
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
    },
    TransactionPermissions.ExternalExecutable | TransactionPermissions.Schedulable,
    RejectionPolicy.Consumable);

var countQuery = builder.RegisterQuery<Unit, int>(
    owner,
    new NamespaceId("sim.core"),
    new SymbolName("get_count"),
    (qctx, _) => qctx.Read(countKey));

var intSchema = StructuredSchema.Object([new StructuredPropertySchema("delta", StructuredSchema.Integer())]);
var intCodec = new DelegateStructuredCodec<int>(
    el => el.TryGetProperty("delta", out var p) && p.TryGetInt32(out var v) ? (true, v, string.Empty) : (false, 0, "Invalid"),
    v => StructuredPayload.FromJson($"{{\"value\":{v}}}"));

var incExport = builder.ExportTransaction(
    incTx,
    new ExportRegistrationOptions { PublicName = "worker.inc", Description = "累加计数", InputSchema = intSchema },
    intCodec,
    intCodec);
var queryExport = builder.ExportQuery(
    countQuery,
    new ExportRegistrationOptions { PublicName = "worker.count", Description = "读取计数", InputSchema = StructuredSchema.EmptyObject() },
    structuredResultCodec: intCodec);

builder.GrantAccess(incExport, ext, CapabilityAccessModes.Execute);
builder.GrantAccess(queryExport, ext, CapabilityAccessModes.Query);

using var runtime = builder.Build();
var client = runtime.CreateClient(ext);

var execReceipt = runtime.ExecuteExport(client, "worker.inc", StructuredPayload.FromJson("{\"delta\":3}"));
var queryReceipt = client.QueryExport("worker.count", StructuredPayload.EmptyObject);
var advanceReceipt = runtime.AdvanceTo(runtime.Now + TimeSpan.FromMinutes(1));

using var lease = runtime.AcquireDriverLease();
// lease 活跃期间直接调用 runtime.Step(...) 将被拒绝，须经 lease.Step(...) 或宿主驱动
```

---

## 7. 测试覆盖矩阵

| 覆盖目标 | 对应验收编号 | 实际测试落地位置 | 当前证据状态 |
|---|---|---|---|
| 空闲/阻塞同刻 `Execute` 队列、步进预算、故障停机恢复、确定性重放与溢出 | F10 / F15–F18 / F22 / F23 | `tests/Avls.Kernel.Tests/Runtime/Execution/RuntimeExecutionTests.cs` | 已实现并通过 `dotnet test` |
| 同线程回调重入投毒 vs 无关线程竞争不毒化合法事务、独占 `KernelDriverLease` 排他性 | R31-F04 / R31-D02 | `RuntimeExecutionTests.cs` & `HostFairnessAndConcurrencyTests.cs` | 随 R3.1 执行与宿主测试验证 |
| 绑定主体 `RuntimeClient`、外部 `ExecuteExport`/`ScheduleExport`、`Cancel` vs `CancelAsAdmin` | R31-D04 / R31-D05 / R31-D09 | `DispatchTests.cs` & `RuntimeExecutionTests.cs` | 随 R3.1 统一鉴权与能力目录套件验证 |
| `AdvanceReceipt.Commits` 连续性、`CommitHistoryBuffer` 缺口与故障恢复 | F21 / §8.3 | `tests/Avls.Kernel.Tests/Runtime/Execution/ReceiptContinuityAndFaultTests.cs` | 已实现并通过 `dotnet test` |
| 严格无环依赖 DAG、零可变静态字段与语义失明扫描 | 架构门禁 | `tests/Avls.Kernel.Tests/Runtime/Execution/ArchitectureBoundaryTests.cs` | 已实现并通过 `dotnet test` |

---

## 8. 版本演进记录

- **2026-12-07（R3 M2 / P2）**：全新实现 `Runtime.Execution` 核心 6 个文件。
- **2026-12-07（R3 M3–M4 & Gate 2）**：曾内嵌 `BoundedKernelHost.cs` 并修复 Phase A/B 起始版本及 `CloseAsync` AB-BA 死锁。
- **2026-12-07（R3.1 升级）**：
  1. **宿主拆分（R31-D01）**：将 `BoundedKernelHost` 与宿主队列选项彻底移出 `Avls.Kernel`，迁至独立生产程序集 `Avls.Hosting`；`KernelRuntimeOptions` 精简为纯内核核心预算；
  2. **窄驱动租约（R31-D02）**：新增 `KernelDriverLease.cs`、`PreparedWorkRequest`、`DriverStepResult` 及 `KernelRuntime.AcquireDriverLease()`，并开放受租约保护的 `TryClearFault` 与 `GrantExtraSameInstantWork`；
  3. **绑定客户端与主体隔离（R31-D04）**：新增 `RuntimeClient.cs`，所有外部 `Execute`/`Schedule`/`Cancel` 入口均改为显式绑定 `RuntimeClient` 参数，并分离 `Cancel(client, workId)` 与 `CancelAsAdmin(workId)`；
  4. **回调重入投毒与竞态区分（R31-F04）**：`KernelRuntime` 实现 `ICallbackScopeTracker`，精确区分同线程活跃回调重入投毒与无关线程竞争拒绝；
  5. **显式触发入口与公共导出装配（R31-D05/D06/D09）**：`KernelRuntimeBuilder.RegisterTransaction` 取消隐式 `TransactionPermissions.All` 默认值，新增 `RegisterExternalPrincipal`、`ExportTransaction`、`RegisterTool`、`RegisterQuery`、`ExportQuery`、`RegisterQueryTool`、`GrantAccess*`。
  6. **R3 → R3.1 迁移要点**：① 引用 `Avls.Hosting` 程序集以使用 `BoundedKernelHost` / `BoundedKernelHostOptions`；② 为所有 `RegisterTransaction` 调用补齐显式 `TransactionPermissions`；③ 通过 `runtime.CreateClient(...)` 签发 `RuntimeClient` 后再调用 `Execute`/`Schedule`/`Cancel`。
