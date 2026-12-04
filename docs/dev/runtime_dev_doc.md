# `Avls.Kernel.Runtime` 模块开发手册

- **模块分层**：Layer 1 - Runtime Coordination（`Avls.Kernel.Runtime`）
- **源码目录**：`src/Avls.Kernel/Runtime/`（7 个手写 `.cs` 文件）
- **测试目录**：
  - `tests/Avls.Kernel.Tests/Runtime/RuntimeLifecycleAndConcurrencyTests.cs`
  - `tests/Avls.Kernel.Tests/Runtime/ArchitectureBoundaryTests.cs`
- **对应规范**：`docs/dev/coding_and_comment_standards.md` §6（G12 八要素活体开发手册）
- **架构决策参考**：`docs/architecture/layer1_decisions.md`（ADR-01、ADR-06 FIX-01..FIX-10、ADR-07、ADR-08）
- **版本基线**：`2026-12-05` · 分支 `kernel-redesign/layer1-r2` · 起始基线 `ec68cdc`（当前分支父提交 `a354b37`）

---

## 1. 模块定位与真实子组件依赖图

### 1.1 模块职责边界

`Avls.Kernel.Runtime` 是 `Avls.Kernel` 命名空间无环 DAG 的**顶层唯一汇点（运行协调权威）**，将 `Primitives`、`State`、`Transactions`、`Messaging` 与 `Scheduling` 组装为独立、语义失明、单逻辑写者的 `KernelRuntime` 实例。

- **负责**：
  1. **静态装配与冻结**（`RuntimeBuilder`）：签发绑定到独占 `RuntimeScopeToken` 的不可伪造句柄，强制“一所有者一权威写者”约束，在 `Build()` 时冻结配置并对初态无条件运行全部全局最终约束。
  2. **有界配置校验**（`RuntimeOptions`）：集中管理调用深度、候选深度/尝试次数、待处理容量、并发接纳缓冲、推进预算与提交历史容量上限。
  3. **单逻辑写者串行门控与公平并发接纳**（`IngressCoordinator` + `PendingIngressRequest`，R09）：区分“到达未接纳缓冲”与“正式入根提交”，提供背压拒绝、接纳前取消、同线程重入毒化守卫、安全边界排空让渡、FIFO 写者接力移交与优雅关闭。
  4. **单步事务执行与统一根发布**（`RuntimeStepExecutor` + `KernelRuntime.PublishRoot`）：统一驱动全部 8 类 `CommitKind` 根变更路径，实现 `IWorkSerialIssuer`（防 ABA 永不回滚序号，R01）、终态拒绝结算、故障阻塞保留、阻塞期授权人工修复（FIX-03）与 `Revision == long.MaxValue` 溢出保根（FIX-04）。
  5. **无锁只读观察与有界提交历史交接**（`KernelRuntime` + `CommitHistoryBuffer`，R10）：提供无锁快照/查询、诊断遥测投影，以及显式报告覆盖缺口（`HasGap`）的固定容量环形提交历史。
- **不负责**：
  1. 不实现 DI 容器、自动插件发现、运行期热插拔或完整 L3 Hosting。
  2. 不实现永久 Event Store、异步广播分发线程或 L2 Outbox 服务。
  3. 不持有任何跨实例共享的可变静态状态、全局时钟或领域规则。

### 1.2 源码文件清单

| 文件路径 | 核心类型 / 枚举 | 职责摘要 |
|---|---|---|
| `src/Avls.Kernel/Runtime/RuntimeOptions.cs` | `RuntimeOptions` | 不可变运行配置、13 项 `Default*` 常量、3 项测试专用 `internal` 极值种子与 `Validate()` |
| `src/Avls.Kernel/Runtime/RuntimeReceipts.cs` | `RuntimeStatus`、`AdvanceIngressPolicy`、`AdvanceOptions`、`AdmissionStatus`、`AdmissionReceipt`、`AdvanceStatus`、`AdvanceReceipt`、`ExternalCancelStatus`、`ExternalCancelReceipt`、`RecoveryStatus`、`RecoveryReceipt`、`CommitHistoryPage`、`RuntimeDiagnosticsSnapshot` | 全部公开状态枚举、推进选项、不可变回执、历史分页与非权威诊断遥测快照 |
| `src/Avls.Kernel/Runtime/CommitHistoryBuffer.cs` | 内部 `CommitHistoryBuffer` | 独立短锁保护的固定容量环形提交历史缓冲与精确 `HasGap` 缺口判定（R10） |
| `src/Avls.Kernel/Runtime/IngressCoordinator.cs` | 内部 `PendingIngressRequest`、`IngressCoordinator` | 单逻辑写者门控、同线程重入守卫、有界 FIFO 缓冲队列、接纳前取消、背压与安全边界排空（R09） |
| `src/Avls.Kernel/Runtime/RuntimeStepExecutor.cs` | 内部 `WorkStepOutcome`、`BoundaryStepOutcome`、`RuntimeStepExecutor` | 单写者事务执行引擎（实现 `IWorkSerialIssuer`），统一处理 8 类根发布与失败结算 |
| `src/Avls.Kernel/Runtime/RuntimeCore.cs` | `KernelRuntime` | 对外唯一运行实例门面、唯一 `PublishRoot` 发布点与 `AdvanceToOnWriter` 确定性主循环 |
| `src/Avls.Kernel/Runtime/RuntimeBuilder.cs` | `RuntimeBuilder` | 最小可信静态装配入口与一次性冻结构建器 |

### 1.3 真实子组件与跨层依赖图

```mermaid
flowchart TD
    subgraph EXT["外部调用方 / 宿主 / 测试"]
        CALLER["App / Host / Test"]
    end

    subgraph RT["Avls.Kernel.Runtime (本模块)"]
        RB["RuntimeBuilder"]
        OPT["RuntimeOptions"]
        KR["KernelRuntime (RuntimeCore.cs)"]
        REC["RuntimeReceipts (Status / Options / Receipts / Page / Diagnostics)"]
        IC["IngressCoordinator (internal)"]
        PIR["PendingIngressRequest (internal)"]
        RSE["RuntimeStepExecutor (internal, IWorkSerialIssuer)"]
        CHB["CommitHistoryBuffer (internal)"]
    end

    subgraph MSG["Avls.Kernel.Messaging"]
        MR["MessageRouter / MessageKeys / StateChangeRule"]
    end

    subgraph SCH["Avls.Kernel.Scheduling"]
        BP["BoundaryPlanner / BoundaryInfo / BoundaryTrigger / LogicalInterval"]
    end

    subgraph TX["Avls.Kernel.Transactions"]
        TS["TransactionSession / CommitRoot / CommitRecord / PendingWorkIndex"]
    end

    subgraph ST["Avls.Kernel.State"]
        SS["StateRegistry / StateStore / StateSnapshot / RuntimeScopeToken / ValueSlotIsolation"]
    end

    subgraph PR["Avls.Kernel.Primitives"]
        PRI["LogicalInstant / Revision / NamespaceId / SymbolName"]
    end

    CALLER -->|"配置与注册"| RB
    RB --> OPT
    RB -->|"ValidateInitialState"| TS
    RB -->|"冻结构建"| MR
    RB -->|"冻结构建"| BP
    RB -->|"冻结构建"| SS
    RB -->|"Build() 创建"| KR

    CALLER -->|"GetSnapshot / ExecuteQuery / ReadCommitHistory / GetDiagnostics"| KR
    CALLER -->|"SubmitCommand[Async] / AdvanceTo / Cancel / Retry / Dispose / Manual / Close"| KR
    KR --> REC
    KR --> OPT
    KR -->|"无锁快照读 / 写者 Volatile.Write"| TS
    KR -->|"外部只读查询与命令校验"| MR
    KR -->|"SelectNextBoundary / Span 校验"| BP
    KR -->|"Enqueue / ExecuteExclusive / Drain / Close"| IC
    KR -->|"ExecuteActiveWork / ExecuteBoundaryAdvance / Cancel / Retry / Dispose / Manual"| RSE
    KR -->|"Append / ReadFrom"| CHB

    IC --> PIR
    IC -.->|"回调 admitOnWriter"| RSE
    IC -.->|"回调 onReentryPoison"| RSE
    IC -.->|"回调 onCloseFinalized"| KR
    RSE -.->|"回调 getRoot / publishRoot / updateHealth"| KR

    RSE -->|"创建会话与 FinalizeRoot"| TS
    RSE -->|"ResolveCommand / ITransactionDispatcher"| MR
    RSE -->|"遍历 Evolvers 与 Coordinators / Trigger.Matches"| BP
    CHB --> TS
    SS --> PRI
    TS --> SS
    TS --> PRI
```

> **回调装配说明**（`RuntimeCore.cs:80-95`）：`KernelRuntime` 在构造器中将 `getRoot`、`publishRoot`、`updateHealth` 注入 `RuntimeStepExecutor`，并将 `admitOnWriter = _executor.AdmitExternalRequest`、`onCloseFinalized` 注入 `IngressCoordinator`，确保全实例**仅存在唯一根发布点 `KernelRuntime.PublishRoot`**，不存在任何绕过路径。

---

## 2. 核心类型、枚举、字段不变式字典

### 2.1 `RuntimeOptions` 配置项与默认值

| 属性 / 字段 | C# 类型 | 默认常量 / 默认值 | 合法范围 | 作用域与重置规则 |
|---|---|---|---|---|
| `RuntimeId` | `RuntimeId?` | `null` | `null` 或 `IsValid == true`（非空 `Guid`） | `null` 时 `RuntimeBuilder` 构造器生成 `Guid.NewGuid()`；重放请显式传入固定值 |
| `InitialInstant` | `LogicalInstant` | `LogicalInstant.Zero` | 任意 `long` 刻度 | 初始 `CommitRoot.Now`，绝不读取墙钟 |
| `MaxParticipantCallDepth` | `int` | `DefaultMaxParticipantCallDepth = 16` | `> 0` | 单事务同步参与者调用栈深度上限 |
| `MaxCandidateDepth` | `int` | `DefaultMaxCandidateDepth = 8` | `> 0` | 单事务嵌套试探候选深度上限（R02） |
| `MaxCandidateAttemptsPerTransaction` | `int` | `DefaultMaxCandidateAttemptsPerTransaction = 64` | `> 0` | 单事务累计候选尝试总数上限（拒绝不回滚计数） |
| `MaxPendingWork` | `int` | `DefaultMaxPendingWork = 4096` | `> 0` | `ActiveCount + BlockedCount <= MaxPendingWork`（FIX-02） |
| `MaxDerivedWorkPerTransaction` | `int` | `DefaultMaxDerivedWorkPerTransaction = 256` | `> 0` | 单事务新增派生工作上限（含 `Defer` 与 R06 规则） |
| `MaxFactsPerTransaction` | `int` | `DefaultMaxFactsPerTransaction = 256` | `> 0` | 单事务暂存事实上限 |
| `MaxIngressQueueCapacity` | `int` | `DefaultMaxIngressQueueCapacity = 1024` | `> 0` | 外部未接纳等待缓冲活跃请求上限（R09） |
| `MaxIngressAdmissionsPerDrain` | `int` | `DefaultMaxIngressAdmissionsPerDrain = 64` | `> 0` | 单次安全边界排空最多连续接纳的外部请求数（R09） |
| `MaxBoundariesPerAdvance` | `int` | `DefaultMaxBoundariesPerAdvance = 1024` | `> 0` | 单次 `AdvanceTo` 默认最大正时长边界数（每次调用重置） |
| `MaxWorkItemsPerAdvance` | `int` | `DefaultMaxWorkItemsPerAdvance = 4096` | `> 0` | 单次 `AdvanceTo` 默认最大工作项处理数（每次调用重置） |
| `MaxWorkItemsPerInstant` | `int` | `DefaultMaxWorkItemsPerInstant = 256` | `> 0` | 同刻累计执行工作硬上限（**跨批次持久**，时间前进或显式追加才放行） |
| `MaxMicrostepPerInstant` | `long` | `DefaultMaxMicrostepPerInstant = 64` | `> 0` | 同刻允许执行的最大微步骤编号（`dueWork.Microstep <= allowed`） |
| `CommitHistoryCapacity` | `int` | `DefaultCommitHistoryCapacity = 256` | `>= 0` | `0` 表示关闭环形缓冲（仍返回每次回执中的 `CommitRecord`，有提交后读取历史报 `HasGap = true`） |
| `InitialRevisionSeed`（`internal`） | `long` | `0` | `>= 0` | 仅内部验收测试构造版本号极值溢出（§10.1） |
| `InitialWorkIssuanceSerialSeed`（`internal`） | `long` | `0` | `>= 0` | 仅内部验收测试构造发行序号极值溢出（§10.1） |
| `InitialOrderSequenceSeed`（`internal`） | `long` | `0` | `>= 0` | 仅内部验收测试构造逻辑安排序号极值溢出（§10.1） |

### 2.2 公开枚举、选项与不可变回执

| 类型 | 枚举值 / 关键属性 | 不变式与关键语义 |
|---|---|---|
| `RuntimeStatus` | `Running(0)`、`Blocked(1)`、`Faulted(2)`、`Closed(3)` | 由 `KernelRuntime._status` 以 `int` 原子读写；`Closed` 不可逆 |
| `AdvanceIngressPolicy` | `YieldOnWaitingIngress(0)`、`AdmitAndContinue(1)` | 默认 `YieldOnWaitingIngress`：安全边界排空后若接纳了请求或仍有等待项则返回 `Yielded` |
| `AdvanceOptions` | `Default`（静态只读）、`IngressPolicy`、`MaxBoundariesOverride`、`MaxWorkItemsOverride`、`AdditionalSameInstantWorkBudget`、`AdditionalSameInstantMicrostepBudget` | 两个 `Override` 非空时必须 `> 0`；两个 `Additional*` 必须 `>= 0` |
| `AdmissionStatus` | `Admitted(0)`、`Cancelled(1)`、`Backpressure(2)`、`PendingCapacityExceeded(3)`、`PastInstantRejected(4)`、`Closed(5)`、`Faulted(6)` | 仅 `Admitted` 产生根发布（`CommitKind.Admission`） |
| `AdmissionReceipt` | `Status`、`IsAdmitted`、`WorkId`、`EffectiveAt`、`OrderSequence`、`Revision`、`Commit`、`Diagnostic` | `IsAdmitted == true` **仅代表**已原子写入 `CommitRoot.PendingWork`，**不代表**业务处理器已执行 |
| `AdvanceStatus` | `Completed(0)`、`Yielded(1)`、`BudgetExhausted(2)`、`Blocked(3)`、`Rejected(4)`、`Faulted(5)`、`InvalidTarget(6)`、`Closed(7)` | 精确区分正常完成、让渡、预算耗尽、阻塞、拒绝、故障、非法目标与关闭 |
| `AdvanceReceipt` | `Status`、`StartInstant`、`EndInstant`、`TargetInstant`、`StartRevision`、`EndRevision`、`BoundariesExecuted`、`WorkItemsExecuted`、`AdmittedDuringAdvanceCount`、`HasPendingDueWork`、`WaitingIngressCount`、`Commits`、`Rejection`、`Failure`、`Diagnostic` | **`Commits` 精确口径**：包含本次 `AdvanceTo` 主循环自身产生的全部真实 `CommitRecord`（工作执行、拒绝结算、故障阻塞、时间推进），**不含**安全边界顺带接纳产生的 `CommitKind.Admission` 记录（后者已归属各提交者的 `AdmissionReceipt.Commit` 并同样写入 `CommitHistoryBuffer`），因此当 `AdmittedDuringAdvanceCount > 0` 时 `EndRevision - StartRevision` 可能大于 `Commits.Length` |
| `ExternalCancelStatus` | `Cancelled(0)`、`NotFoundOrAlreadySettled(1)`、`Unauthorized(2)`、`Closed(3)`、`Faulted(4)` | 仅 `Cancelled` 递增版本并发布 `CommitKind.WorkCancellation` |
| `ExternalCancelReceipt` | `Status`、`WorkId`、`Commit`、`Diagnostic` | 未发生根变更时 `Commit` 为 `null` |
| `RecoveryStatus` | `Succeeded(0)`、`RejectedAndSettled(1)`、`StillBlocked(2)`、`NotFound(3)`、`Unauthorized(4)`、`Closed(5)`、`Faulted(6)` | 覆盖 `RetryBlockedWork`、`DisposeBlockedWork`、`ExecuteManualCommandWhenBlocked` |
| `RecoveryReceipt` | `Status`、`WorkId`、`Commit`、`Rejection`、`Failure`、`Diagnostic` | `StillBlocked` 时已更新 `BlockedWork` 的 `Failure` 诊断并发布 `WorkFaultBlock` |
| `CommitHistoryPage` | `RequestedFromRevision`、`CurrentRevision`、`EarliestAvailableRevision`、`HasGap`、`Records` | `Records` 按 `Revision` 严格升序；`HasGap == true` 时仍返回当前缓冲内可用的连续后缀 |
| `RuntimeDiagnosticsSnapshot` | `Status`、`Now`、`Revision`、`ActivePendingCount`、`BlockedWorkCount`、`BufferedIngressCount`、`LastWorkIssuanceSerial`、`LastOrderSequence`、`SameInstantWorkCount`、`PeakActivePendingCount`、`TotalBoundariesExecuted`、`TotalCoordinatorDispatches`、`TotalCoordinatorSkipped`、`SourceTriggerCounts`、`LastFaultDiagnostic` | **非权威诊断遥测**，严禁用于可重放领域决策；`LastWorkIssuanceSerial` 因不回收失败候选序号可能大于已提交工作总数 |

### 2.3 `RuntimeBuilder` 名称唯一性范围与冻结不变式

| 注册项 | 唯一性键 | 是否允许重名 | 备注 |
|---|---|---|---|
| `RegisterParticipant` | 无（按正整数 `Token` 递增 `1, 2, ...`） | 允许同 `NamespaceId` / 同 `SymbolName` | 每次调用签发独立 `ParticipantId` |
| `RegisterOwner` | 无（按正整数 `Token` 递增 `1, 2, ...`） | 允许同 `NamespaceId` / 同 `SymbolName` | 强绑定唯一 `authoritativeWriter`；单参与者可独占多个 `OwnerId`，但不同参与者不可共享同一 `OwnerId` |
| `RegisterDirectState` / `RegisterUninitializedDirectState` / `RegisterCodecState` / `RegisterUninitializedCodecState` | `(owner.Token, name.Value)` | 同 `OwnerId` 内禁止重复 | 默认 `allowNull = false`；`allowedReaders == null` 表示允许同实例全部可信参与者只读 |
| `RegisterQuery` / `RegisterCommand` / `RegisterParticipantOperation` / `RegisterFact` | `(ns.Value, name.Value)`（各自独立表） | 同类别同命名空间内禁止重复 | 无 `codec` 时走 `Direct` 路径（`allowNull: false`） |
| `RegisterStateChangeRule` / `RegisterFinalConstraint` | `name.Value`（`StringComparer.Ordinal`，各自独立表） | 运行实例内禁止重复 | 规则 `watchedStates` 去重且非空 |
| `RegisterFixedGrid` / `RegisterPredictionProvider` | `(Kind, ns.Value, name.Value)` | 同 `Kind` 同命名空间内禁止重复 | 共享 `_nextBoundarySourceIndex` 稠密递增索引 |
| `RegisterIntervalEvolver` / `RegisterBoundaryCoordinator` | 无（按 `(Order, RegistrationIndex)` 排序） | 允许重复诊断符号名 | 协调器构造前执行 `trigger.ValidateScope(_scope)` |

`_built` 为单向冻结标志：`Build()` 在第一行校验 `EnsureNotBuilt()` 后立即置 `_built = true`——即使 `ValidateInitialState` 因初态违反全局最终约束抛异常，该 `RuntimeBuilder` 也已不可复用（防止半冻结残留）。

### 2.4 内部核心状态字段字典

| 内部类 | 字段 / 成员 | 类型 | 读写线程 / 同步方式 | 不变式 |
|---|---|---|---|---|
| `KernelRuntime` | `_currentRoot` | `CommitRoot` | 仅单写者 `Volatile.Write`；任意线程无锁 `Volatile.Read` | 永不为 `null`；引用切换瞬间外部仅见完整旧根或完整新根 |
| `KernelRuntime` | `_status` | `int` | `Volatile.Read` / `Volatile.Write` | 合法值 `0..3`；一旦为 `Closed (3)`，`UpdateHealth` 忽略后续写入 |
| `KernelRuntime` | `_lastFaultDiagnostic` | `string?` | `Volatile.Read` / `Volatile.Write` | 恢复为 `Running` 且 `diagnostic == null` 时清零 |
| `KernelRuntime` | `_peakActivePendingCount` | `int` | `Volatile.Read` + CAS 循环更新 | 单调非减 |
| `KernelRuntime` | `_grantedExtraSameInstantWork` / `_grantedExtraSameInstantMicrostep` | `long` | 仅单写者读写 | `>= 0`；在 `PublishRoot` 检测到 `nextRoot.Now > previousNow` 时自动清零 |
| `PendingIngressRequest` | `_state` | `int` | `Interlocked.CompareExchange` + `Volatile.Read` | `StateQueued(0) -> StateClaimed(1) \| StateCancelled(2) \| StateClosed(3)`（单向终态） |
| `PendingIngressRequest` | `Completion` | `TaskCompletionSource<AdmissionReceipt>` | 锁外 `TrySetResult` | 强制 `TaskCreationOptions.RunContinuationsAsynchronously` |
| `IngressCoordinator` | `_lock` | `System.Threading.Lock` | 极短临界区 | 持锁期间**严禁**执行用户回调、`PublishRoot` 或完成 `TaskCompletionSource` |
| `IngressCoordinator` | `_ingressQueue` / `_queuedActiveCount` | `Queue<PendingIngressRequest>` / `int` | `_lock` 保护 | `_queuedActiveCount` 仅统计仍为 `StateQueued` 的请求，已取消项立减配额并惰性跳过 |
| `IngressCoordinator` | `_writerWaiters` | `Queue<TaskCompletionSource<bool>>` | `_lock` 保护 | FIFO 接力移交写者独占权 |
| `IngressCoordinator` | `_writerActive` / `_writerThreadId` | `bool` / `int` | `_lock` 切换 + `Volatile` 读写 `_writerThreadId` | 无写者或移交瞬间 `_writerThreadId == -1` |
| `IngressCoordinator` | `_closing` / `_closed` / `_closedCompletion` | `volatile bool` / `volatile bool` / `TCS<bool>` | `_lock` 置位 + 锁外完成 | 单向转换：`false -> _closing -> _closed` |
| `RuntimeStepExecutor` | `_lastWorkIssuanceSerial` | `long` | 单写者 `Volatile.Write`；诊断 `Volatile.Read` | 严格单调递增，候选拒绝/事务回滚/故障后**永不回收**（R01） |
| `RuntimeStepExecutor` | `_activeSession` | `TransactionSession?` | `Volatile.Read` / `Volatile.Write` | 同步回调执行期间非 `null`，供重入守卫立即调用 `Poison` |
| `RuntimeStepExecutor` | `_totalBoundariesExecuted` / `_totalCoordinatorDispatches` / `_totalCoordinatorSkipped` | `long` | `Interlocked` 累加 / `Volatile.Read` | 仅边界提交成功后更新 |
| `RuntimeStepExecutor` | `_sourceTriggerCounts` | `Dictionary<BoundarySourceId, long>` | `lock (_sourceTriggerCounts)` | 仅边界提交成功后更新；对外返回 `ImmutableDictionary` 快照 |
| `CommitHistoryBuffer` | `_gate` / `_ring` / `_head` / `_count` / `_hasEvicted` / `_initialRevision` / `_latestRevision` | `Lock` / `CommitRecord[]` / `int` / `int` / `bool` / `Revision` / `Revision` | 独立短锁 `_gate` | `0 <= _count <= _ring.Length`；`Capacity == 0` 时 `_ring = []` |

### 2.5 全部 8 类 `CommitKind` 根发布对照表

| `CommitKind` | 触发方法（`RuntimeStepExecutor`） | `Now` 变化 | `CurrentMicrostep` | `SameInstantWorkCount` | `LastOrderSequence` | `State` / `LatestFacts` |
|---|---|---|---|---|---|---|
| `Admission (0)` | `AdmitExternalRequest` | 不变 | 不变 | 不变 | `+1` | `State` 不变；`LatestFacts = Empty` |
| `WorkExecution (1)` | `ExecuteActiveWork` / `RetryBlockedWork` | 不变 | 活跃：`max(cur, entry.Microstep)`；重试：不变 | 活跃（`AdvanceTo`）：`+1`；重试：不变 | 草稿最新值 | 更新为新草稿 `State` 与 `Facts` |
| `WorkRejectionSettlement (2)` | `SettleWorkFailure`（`SettleAndConsume`） | 不变 | 活跃：`max(cur, entry.Microstep)`；重试：不变 | 活跃（`AdvanceTo`）：`+1`；重试/人工：不变 | **沿用旧根** | **沿用旧根 `State`**；`LatestFacts = Empty` |
| `WorkFaultBlock (3)` | `SettleWorkFailure`（`BlockForRecovery` / 故障 / 预算） | 不变 | **沿用旧根** | **沿用旧根** | **沿用旧根** | **沿用旧根 `State`**；`LatestFacts = Empty` |
| `WorkDisposition (4)` | `DisposeBlockedWork` | 不变 | 不变 | 不变 | 不变 | `State` 不变；`LatestFacts = Empty` |
| `WorkCancellation (5)` | `CancelExternalWork` | 不变 | 不变 | 不变 | 不变 | `State` 不变；`LatestFacts = Empty` |
| `TimeAdvance (6)` | `ExecuteBoundaryAdvance` | 推进至 `Interval.End` | 重置为 `0` | 重置为 `0` | 草稿最新值 | 更新为新草稿 `State` 与 `Facts` |
| `ManualRecoveryExecution (7)` | `ExecuteManualCommandWhenBlocked` | **不变** | `max(cur, entry.Microstep)` | **不变**（`incrementSameInstantCount: false`） | 草稿最新值 | 更新为新草稿 `State` 与 `Facts` |

---

## 3. 核心状态机、并发算法、生命周期、回滚与复杂度

### 3.1 `KernelRuntime` 生命周期状态机

```mermaid
flowchart LR
    RUN["Running (0)"]
    BLK["Blocked (1)"]
    FLT["Faulted (2)"]
    CLS["Closed (3) - 终态, 最后快照仍只读可读"]

    RUN -->|"WorkFaultBlock (故障 / 阻塞拒绝 / 事务内预算或序号溢出)"| BLK
    BLK -->|"RetryBlockedWork 成功或 SettleAndConsume, 且 BlockedCount == 0"| RUN
    BLK -->|"DisposeBlockedWork 后 BlockedCount == 0"| RUN
    BLK -->|"ExecuteManualCommandWhenBlocked 成功 (BlockedCount > 0)"| BLK
    RUN -->|"根级溢出 (Revision == long.MaxValue 或接纳三序号溢出)"| FLT
    BLK -->|"恢复/取消/处置时 Revision 溢出"| FLT
    RUN -->|"Close() / Dispose()"| CLS
    BLK -->|"Close() / Dispose()"| CLS
    FLT -->|"Close() / Dispose()"| CLS
```

- 注意：边界预测无效/抛异常、演化器或协调器抛异常会令当次 `AdvanceTo` 返回 `AdvanceStatus.Faulted` 并保持原根不变，但**不会**把 `RuntimeStatus` 切为永久 `Faulted`；只有无法再安全递增值发布的**根级序号溢出**（如 `Revision == long.MaxValue`）才会将 `RuntimeStatus` 设为 `Faulted`。

### 3.2 `IngressCoordinator` 状态机与写者接力协议（R09）

单条 `PendingIngressRequest` 的生命周期严格单向：

```mermaid
flowchart LR
    Q["StateQueued (0) - 占用 _queuedActiveCount"]
    CL["StateClaimed (1) - 不可再被 CancellationToken 撤销"]
    CA["StateCancelled (2) - 立即释放配额, 队列节点惰性跳过"]
    CD["StateClosed (3) - Close() 立即拒绝"]

    Q -->|"DrainIngressOnWriter 抢占 (CAS + _lock)"| CL
    Q -->|"TryCancelQueuedRequest (CAS + _lock)"| CA
    Q -->|"DrainAllQueuedForCloseLocked / 关闭中出队"| CD
```

**核心并发机制与因果顺序**（`src/Avls.Kernel/Runtime/IngressCoordinator.cs`）：

1. **锁外预处理**（`RuntimeCore.cs:204-211`）：`SubmitCommandAsync` 先检查 `ThrowIfReentrant`（若违规立即毒化活跃 `TransactionSession` 并抛 `InvalidOperationException`），再在**进入 `_lock` 之前**完成 `ResolveExternalCommand`（句柄归属、外部提交权限）、`ValidateAndFreezePreconditions` 与 `isolation.Freeze(payload)`，既缩短临界区，又保证非法参数快速失败而不占用背压配额。
2. **无人持锁快路径**：`EnqueueSubmissionAsync` 在 `_lock` 内依次检查 `_closing || _closed`（返回 `Closed`）与 `_queuedActiveCount >= _maxIngressQueueCapacity`（返回 `Backpressure`，不丢弃已有请求）。入队后若 `!_writerActive`，当前线程直接接管写者身份（`_writerActive = true`、`_writerThreadId = currentThread`），锁外调用 `DrainIngressOnWriter(maxCount: int.MaxValue)` 并在 `finally` 中 `ReleaseWriter()`。
3. **接纳前取消 vs 接纳后不可撤销**：仅对未立即成为写者且 `cancellationToken.CanBeCanceled` 的请求注册 `TryCancelQueuedRequest`。若取消发生在 `StateQueued` 阶段，CAS 转为 `StateCancelled`、**立即** `_queuedActiveCount--` 释放背压配额，并在锁外完成 `AdmissionStatus.Cancelled`（队列中的旧节点在出队时由第 307 行惰性跳过）；若写者已先一步将请求 CAS 为 `StateClaimed`，取消回调为空操作，绝不撤销已开始或已完成的正式接纳。
4. **`ReleaseWriter` 四级优先级防失唤醒循环**（第 479–533 行）：
   - **优先级 1**：若 `_closing && !_closed` → 排空并拒绝所有残留 `StateQueued` 请求为 `Closed`，锁外完成回执并执行 `FinalizeCloseOnWriter()`（触发 `onCloseFinalized` 与 `_closedCompletion.TrySetResult(true)`），继续循环。
   - **优先级 2**：若 `!_closing && !_closed && _queuedActiveCount > 0` → 锁外 `DrainIngressOnWriter(_maxAdmissionsPerDrain)`，继续循环，彻底杜绝“最后入队者无人唤醒”竞态窗口。
   - **优先级 3**：若 `_writerWaiters.Count > 0` → **保持 `_writerActive = true` 不释放**，将 `_writerThreadId` 置 `-1`，锁外 `nextWaiter.TrySetResult(true)` 完成 FIFO 写者接力移交。
   - **优先级 4**：队列与等待者全空 → 置 `_writerActive = false`、`_writerThreadId = -1` 并返回。
5. **异步延续隔离**：所有 `TaskCompletionSource` 均使用 `TaskCreationOptions.RunContinuationsAsynchronously` 并在 `_lock` 之外 `TrySetResult`，防止外部 `await` 延续同步抢占写者调用栈。
6. **优雅关闭（`Close()`）**：幂等；锁内立即置 `_closing = true` 并收集全部 `StateQueued` 项在锁外返回 `AdmissionStatus.Closed`。若当前无活跃写者则立即收尾；若存在活跃写者则阻塞等待 `_closedCompletion.Task` 直至活跃写者在下一安全提交边界退出。

### 3.3 R09 安全边界排空与零饥饿让渡

`KernelRuntime` 在两处保障并发外部输入绝不被连续推进或控制调用饿死：

1. **入口预排空**：`ExecuteExclusive(..., drainBeforeAction: true)` 在执行 `AdvanceTo`、`CancelExternalWork`、`RetryBlockedWork`、`DisposeBlockedWork`、`ExecuteManualCommandWhenBlocked` 主体前，先排空至多 `MaxIngressAdmissionsPerDrain` 条等待中的外部请求。
2. **每步安全提交边界排空**（`TryHandleSafeBoundaryIngress`，`RuntimeCore.cs:625-660`）：在 `AdvanceTo` 中**每一条**工作项提交之后以及**每一个**正时长边界提交之后（此时无任何打开的 `TransactionDraft`）：
   - 若 `_ingress.IsClosingOrClosed` → 立即返回 `AdvanceStatus.Closed`。
   - 若 `_ingress.HasWaitingIngress` → 按 FIFO 排空至多 `MaxIngressAdmissionsPerDrain` 条请求，并将实际 `IsAdmitted` 的条数累加到 `admittedDuringAdvance`。
   - 若 `policy == AdvanceIngressPolicy.YieldOnWaitingIngress` 且 `drained > 0 || _ingress.HasWaitingIngress` → 立即返回 `AdvanceStatus.Yielded`，保证外部提交在连续 `AdvanceTo` 紧循环下最多等待 **1 步** 即获正式接纳机会。（注：若排空的请求全部因 `PastInstantRejected` / `PendingCapacityExceeded` / `Faulted` 被拒且队列已清空，则 `drained == 0 && !HasWaitingIngress`，推进继续。）
   - 若 `policy == AdvanceIngressPolicy.AdmitAndContinue` → 唤醒提交者后在同一次 `AdvanceTo` 内继续循环，新接纳且 `effectiveAt == Now` 的工作将在下一轮 `4a` 立即被观察到。

### 3.4 `AdvanceTo` 主推进循环

定义在 `src/Avls.Kernel/Runtime/RuntimeCore.cs:409-623`：

```mermaid
flowchart TD
    IN["AdvanceTo(target, options): 校验 options, ExecuteExclusive(drainBeforeAction: true)"]
    G1{"Closed / Faulted / Blocked?"}
    R_LIFE["返回 Closed / Faulted / Blocked"]
    G2{"TryComputeNonNegativeSpan(startRoot.Now, target)"}
    R_INV["返回 InvalidTarget (根不变)"]
    G3["checked 累加 AdditionalSameInstantWorkBudget / MicrostepBudget (溢出返 Faulted)"]
    LOOP["while (true): 检查 IsClosingOrClosed / BlockedCount > 0"]
    DUE{"TryPeekEarliestDueActive(root.Now, out dueWork)"}
    BUD_W{"workExecuted >= maxWorkItems 或 SameInstantWorkCount >= allowedWork 或 dueWork.Microstep > allowedMicrostep?"}
    R_BUD["返回 BudgetExhausted (保留未处理工作)"]
    EX_W["ExecuteActiveWork(dueWork, WorkExecution, incrementSameInstantCount: true); 记录 CommitRecord"]
    W_OVF{"HitRootOverflow?"}
    R_FLT["返回 Faulted"]
    W_BLK{"MovedToBlocked?"}
    R_STOP["BudgetExhausted -> BudgetExhausted; 否则 -> Blocked"]
    SB1{"TryHandleSafeBoundaryIngress"}
    R_YLD["返回 Closed 或 Yielded"]
    EQ{"root.Now == target?"}
    R_OK["返回 Completed"]
    BUD_B{"boundariesExecuted >= maxBoundaries?"}
    PLAN["BoundaryPlanner.SelectNextBoundary(root, target)"]
    P_OK{"Status == Selected?"}
    R_PF["SpanOverflow -> InvalidTarget; 其余 -> Faulted"]
    EX_B["ExecuteBoundaryAdvance(boundary)"]
    B_OK{"Status == Completed?"}
    R_BF["返回 Rejected / BudgetExhausted / Faulted"]
    SB2{"TryHandleSafeBoundaryIngress"}

    IN --> G1
    G1 -->|"是"| R_LIFE
    G1 -->|"否"| G2
    G2 -->|"false"| R_INV
    G2 -->|"true"| G3 --> LOOP --> DUE
    DUE -->|"有到期工作"| BUD_W
    BUD_W -->|"超限"| R_BUD
    BUD_W -->|"通过"| EX_W --> W_OVF
    W_OVF -->|"是"| R_FLT
    W_OVF -->|"否"| W_BLK
    W_BLK -->|"是"| R_STOP
    W_BLK -->|"否"| SB1
    SB1 -->|"true"| R_YLD
    SB1 -->|"false"| LOOP
    DUE -->|"无到期工作"| EQ
    EQ -->|"是"| R_OK
    EQ -->|"否"| BUD_B
    BUD_B -->|"超限"| R_BUD
    BUD_B -->|"通过"| PLAN --> P_OK
    P_OK -->|"否"| R_PF
    P_OK -->|"是"| EX_B --> B_OK
    B_OK -->|"否"| R_BF
    B_OK -->|"是"| SB2
    SB2 -->|"true"| R_YLD
    SB2 -->|"false"| LOOP
```

**满容量预移除不变式（FIX-02）**：`ExecuteActiveWork` 在构造 `TransactionSession` 前先在私有副本上执行 `root.PendingWork.TryRemoveActive(entry.Id, ..., out pendingWithoutEntry)`，并将 `pendingWithoutEntry` 传入会话。这样在 `TotalCount == MaxPendingWork` 满载边界下，“消费 1 项并派生 1 项”仍能合法提交；若事务失败或拒绝，草稿整体丢弃，原工作项完好留在 `CommitRoot` 中。活跃项迁入阻塞集合（`MoveActiveToBlocked`）净容量增量为 `0`，不会因满载而无法阻塞保留。

**外部接纳微步骤分配规则**（`RuntimeStepExecutor.cs:191`）：
- `effectiveAt == root.Now` → `microstep = root.CurrentMicrostep`（排在当前微步骤尾部，不抢占已入队的更小 `OrderSequence` 工作）。
- `effectiveAt > root.Now` → `microstep = 0`。

### 3.5 跨批次同刻预算与单批快进预算分离（FIX-08）

| 预算维度 | 存储位置 | 跨连续 `AdvanceTo` 是否持久 | 重置 / 放行条件 |
|---|---|---|---|
| `SameInstantWorkCount` vs `MaxWorkItemsPerInstant` | `CommitRoot.SameInstantWorkCount` | **是（跨批次持久）** | 仅 `Now` 严格前进（`TimeAdvance` 重置为 `0`），或显式传入 `AdvanceOptions.AdditionalSameInstantWorkBudget > 0` |
| `dueWork.OrderKey.Microstep` vs `MaxMicrostepPerInstant` | `WorkOrderKey.Microstep` + `_grantedExtraSameInstantMicrostep` | **是（同刻持续生效）** | 仅 `Now` 严格前进（`PublishRoot` 清零追加额度），或显式传入 `AdvanceOptions.AdditionalSameInstantMicrostepBudget > 0` |
| `MaxBoundariesPerAdvance` / `MaxBoundariesOverride` | `AdvanceToOnWriter` 局部变量 | 否（每次调用重置） | 每次 `AdvanceTo` 重新计数，支持无损多批快进续推 |
| `MaxWorkItemsPerAdvance` / `MaxWorkItemsOverride` | `AdvanceToOnWriter` 局部变量 | 否（每次调用重置） | 每次 `AdvanceTo` 重新计数，支持无损多批快进续推 |

- 追加额度累加使用 `checked` 算术（防溢出绕过，溢出返回 `AdvanceStatus.Faulted`）；与基础上限求和采用 `SafeAdd`（在 `Int128` 域相加并饱和至 `long.MaxValue`）。

### 3.6 `Revision == long.MaxValue` 与三类序号溢出保根（FIX-04 / §10.1）

| 溢出场景 | 检测位置 | 行为与保根语义 |
|---|---|---|
| 外部接纳时 `Revision`、`LastOrderSequence` 或 `_lastWorkIssuanceSerial` 达 `long.MaxValue` | `AdmitExternalRequest`（L175–186） | **先同时预检三者 `checked(+1)`，全部通过后才推进不可逆的 `_lastWorkIssuanceSerial`**；任一溢出则根、队列与三个计数器均原封不动，切 `RuntimeStatus.Faulted`，返回 `AdmissionStatus.Faulted` |
| 工作执行 / 边界推进启动或失败结算时 `Revision == long.MaxValue` | `ExecuteWorkCore`（L749）、`ExecuteBoundaryAdvance`（L614）、`SettleWorkFailure`（L854） | 显式捕获 `OverflowException`，**避免二次溢出陷阱**（不再尝试以 `Revision + 1` 发布 `WorkFaultBlock`）；原 `CommitRoot` 与活跃工作项逐字段保持不变，切 `RuntimeStatus.Faulted`，返回 `AdvanceStatus.Faulted` / `RecoveryStatus.Faulted`（`HitRootOverflow = true`、`Code = "runtime.revision_overflow"`） |
| 外部取消或阻塞处置时 `Revision == long.MaxValue` | `CancelExternalWork`（L550）、`DisposeBlockedWork`（L471） | 原根与工作索引不变，切 `RuntimeStatus.Faulted`，返回 `ExternalCancelStatus.Faulted` / `RecoveryStatus.Faulted` |
| 事务内 `Defer` 时 `IssuanceSerial` 或 `OrderSequence` 达 `long.MaxValue`（且 `Revision < long.MaxValue`） | `TransactionSession` 抛 `OverflowException` → `ExecuteWorkCore` `catch` | 丢弃业务草稿；因 `Revision` 仍可 `+1`，`SettleWorkFailure` 将该工作原子迁入阻塞集合（`WorkFailureInfo.Category = "Overflow"`、`Code = "numeric.overflow"`），`AdvanceTo` 返回 `AdvanceStatus.Blocked` |

### 3.7 `ExecuteManualCommandWhenBlocked` 阻塞期修复路径（FIX-03）

当 `RuntimeStatus == Blocked` 时，`AdvanceTo` 拒绝越过时间边界。对于不依赖外部可变全局变量的纯确定性应用，需按以下路径安全修复权威状态：

1. 装配期为修复命令显式设置 `allowManualExecutionWhenBlocked: true`（默认 `false`）。
2. 运行期提交修复命令：`var repairAdm = runtime.SubmitCommand(repairCmd, payload);`（`effectiveAt` 默认为当前 `Now`；不可为未来时刻）。
3. 调用 `runtime.ExecuteManualCommandWhenBlocked(repairAdm.WorkId!.Value)`，按严格顺序校验：
   - 已关闭 → `RecoveryStatus.Closed`；
   - `workId` 未初始化或跨实例（`!workId.BelongsTo(_scope)`) → `RecoveryStatus.Faulted`；
   - 不在活跃待处理索引（`!TryGetActive`） → `RecoveryStatus.NotFound`；
   - 未声明 `AllowManualExecutionWhenBlocked` → `RecoveryStatus.Unauthorized`；
   - `entry.OrderKey.EffectiveAt > root.Now`（拒绝提前执行未来工作，**绝不推进逻辑时间**） → `RecoveryStatus.Faulted`。
4. 委托 `ExecuteActiveWork(entry, CommitKind.ManualRecoveryExecution, incrementSameInstantCount: false)` 执行：
   - 成功时发射 `CommitKind.ManualRecoveryExecution` 提交记录，**不消耗同刻工作预算**；
   - 若阻塞集合仍非空，`RuntimeStatus` **保持 `Blocked`**，不会绕过 `AdvanceTo` 的阻塞保护。
5. 调用 `runtime.RetryBlockedWork(blockedWorkId)`（每次重试均从独占冻结字节重新物化载荷，防止上次失败修改污染；成功后二次重试返回 `RecoveryStatus.NotFound`，确保恰好成功消费一次）或 `runtime.DisposeBlockedWork(blockedWorkId, reason)`；当 `BlockedCount` 归零时自动恢复 `RuntimeStatus.Running`。

### 3.8 `CommitHistoryBuffer` 有界环形缓冲与缺口语义（R10）

定义在 `src/Avls.Kernel/Runtime/CommitHistoryBuffer.cs`：

- 使用独立极短锁 `_gate`（与 `IngressCoordinator._lock` 完全分离），仅在 `PublishRoot` 后 `Append`（O(1)）及外部 `ReadFrom` 复制引用切片时持有；慢消费者在锁外处理返回的 `CommitHistoryPage`，绝不阻塞写者。
- 有效请求起点计算：`effectiveStart = fromRevisionInclusive <= _initialRevision ? (_initialRevision.Value == long.MaxValue ? _initialRevision : _initialRevision + 1) : fromRevisionInclusive`（因初始版本 `Revision.Zero` 无 `CommitRecord`）。

| 条件分支 | `HasGap` | `EarliestAvailableRevision` | `Records` | 典型场景 |
|---|---|---|---|---|
| `currentRev <= _initialRevision \|\| fromRevisionInclusive > currentRev` | `false` | `_count > 0 ? _ring[_head].Revision : null` | `Empty` | 尚无任何提交；或请求未来版本（如已有 Rev 1..5，查 Rev 6） |
| `_ring.Length == 0 \|\| _count == 0` | `_hasEvicted && effectiveStart <= currentRev` | `null` | `Empty` | `CommitHistoryCapacity == 0` 且已发布 `>= 1` 次提交时查 `Rev 1` → `HasGap = true` |
| 非空环形缓冲（`earliest = _ring[_head].Revision`） | `effectiveStart < earliest` | `earliest` | 所有 `rec.Revision >= effectiveStart` 的升序连续后缀 | 容量 3、发布 Rev 1..5：查 Rev 1 → `HasGap = true`, `[3,4,5]`；查 Rev 3 → `HasGap = false`, `[3,4,5]` |

### 3.9 锁层级、线程安全与时间/空间复杂度

- **零嵌套锁（天然无死锁）**：模块内 3 把短锁（`IngressCoordinator._lock`、`CommitHistoryBuffer._gate`、`RuntimeStepExecutor._sourceTriggerCounts`）彼此**从不嵌套持有**，且任何持锁区间均不调用用户回调或 `TaskCompletionSource`。
- **惰性取消队列物理长度说明**：`PendingIngressRequest` 在接纳前取消后会立即将 `_queuedActiveCount--` 释放背压配额，但旧对象留在 `_ingressQueue` 中直至写者出队时跳过（`IngressCoordinator.cs:307-311`）。若活跃写者长时间运行且外部高频反复“入队 → 取消 → 再入队”，队列物理数组在下次排空前可能暂时大于 `MaxIngressQueueCapacity`。

| 公开操作 | 时间复杂度 | 空间复杂度 | 同步方式 |
|---|---|---|---|
| `GetSnapshot()` / `GetLatestFacts()` | O(1) | O(1) | 完全无锁（`Volatile.Read`） |
| `ExecuteQuery(...)` | O(1) + T_codec + T_query | O(1) + 载荷物化 | 完全无锁（基于当前 `StateSnapshot`） |
| `GetPendingWorkSnapshot()` / `GetBlockedWorkSnapshot()` | O(N) | O(N) | 完全无锁（诊断投影，与热路径分离） |
| `ReadCommitHistory(from)` | O(CommitHistoryCapacity) | O(返回记录数) | 独立极短锁 `_gate` |
| `GetDiagnostics()` | O(已命中边界源数) | O(已命中边界源数) | 无锁读 + 短锁 `_ingress` / `_sourceTriggerCounts` |
| `SubmitCommandAsync(...)` | O(P_pre + T_freeze) + 均摊 O(1) 入队（快路径含排空 O(k log N)） | O(1) 节点 + 冻结载荷 | 锁外冻结 + 短锁入队 |
| `AdmitExternalRequest`（内部） | O(log N) | O(log N) 持久化路径复制 | 单逻辑写者 |
| `CancelExternalWork` / `DisposeBlockedWork` | O(log N) | O(log N) | 单逻辑写者 |
| `AdvanceTo`（单条工作步） | O(log N + T_tx) | O(log N + 草稿变更量) | 单逻辑写者 |
| `AdvanceTo`（单个边界步） | O(log N + G + P · T_pred + K log N + T_boundary) | O(G + P + S + 草稿变更量) | 单逻辑写者 |

---

## 4. 公开接口签名及返回/异常/拒绝/故障矩阵

### 4.1 `RuntimeBuilder` 公开接口签名

```csharp
public sealed class RuntimeBuilder
{
    public RuntimeBuilder(RuntimeOptions? options = null);
    public RuntimeId RuntimeId { get; }

    public ParticipantId RegisterParticipant(NamespaceId ns, SymbolName name);
    public OwnerId RegisterOwner(NamespaceId ns, SymbolName name, ParticipantId authoritativeWriter);

    public StateKey<T> RegisterDirectState<T>(OwnerId owner, SymbolName name, T initialValue, bool allowNull = false, IEnumerable<ParticipantId>? allowedReaders = null);
    public StateKey<T> RegisterUninitializedDirectState<T>(OwnerId owner, SymbolName name, bool allowNull = false, IEnumerable<ParticipantId>? allowedReaders = null);
    public StateKey<T> RegisterCodecState<T>(OwnerId owner, SymbolName name, IValueCodec<T> codec, T initialValue, bool allowNull = false, IEnumerable<ParticipantId>? allowedReaders = null);
    public StateKey<T> RegisterUninitializedCodecState<T>(OwnerId owner, SymbolName name, IValueCodec<T> codec, bool allowNull = false, IEnumerable<ParticipantId>? allowedReaders = null);

    public QueryKey<TRequest, TResult> RegisterQuery<TRequest, TResult>(NamespaceId ns, SymbolName name, QueryHandler<TRequest, TResult> handler, IValueCodec<TRequest>? requestCodec = null, IValueCodec<TResult>? resultCodec = null);
    public CommandKey<TPayload> RegisterCommand<TPayload>(NamespaceId ns, SymbolName name, ParticipantId targetParticipant, CommandHandler<TPayload> handler, IValueCodec<TPayload>? payloadCodec = null, bool allowExternalSubmission = true, IEnumerable<ParticipantId>? allowedDeferredCallers = null, bool allowAllParticipantsToDefer = false, CommandRejectionDisposition defaultRejectionDisposition = CommandRejectionDisposition.BlockForRecovery, bool allowManualExecutionWhenBlocked = false);
    public ParticipantOperation<TRequest, TResult> RegisterParticipantOperation<TRequest, TResult>(NamespaceId ns, SymbolName name, ParticipantId targetParticipant, ParticipantHandler<TRequest, TResult> handler, IEnumerable<ParticipantId>? allowedCallers = null, bool allowAllParticipants = false, IValueCodec<TRequest>? requestCodec = null, IValueCodec<TResult>? resultCodec = null);
    public FactKey<TPayload> RegisterFact<TPayload>(NamespaceId ns, SymbolName name, ParticipantId issuer, IValueCodec<TPayload>? payloadCodec = null);

    public StateChangeRuleId RegisterStateChangeRule<TPayload>(SymbolName name, IEnumerable<StateKeyId> watchedStates, CommandKey<TPayload> targetCommand, StateChangePayloadFactory<TPayload> payloadFactory, int order = 0);
    public void RegisterFinalConstraint(SymbolName name, FinalConstraintHandler handler, int order = 0);

    public BoundarySourceId RegisterFixedGrid(NamespaceId ns, SymbolName name, LogicalInstant anchor, TimeSpan interval);
    public BoundarySourceId RegisterPredictionProvider(NamespaceId ns, SymbolName name, BoundaryPredictionProvider provider, int order = 0);
    public void RegisterIntervalEvolver(SymbolName name, ParticipantId participant, IntervalEvolutionHandler handler, int order = 0);
    public void RegisterBoundaryCoordinator(SymbolName name, ParticipantId participant, BoundaryTrigger trigger, BoundaryCoordinatorHandler handler, int order = 0);

    public KernelRuntime Build();
}
```

### 4.2 `KernelRuntime` 公开接口签名

```csharp
public sealed class KernelRuntime : IDisposable
{
    public RuntimeId Id { get; }
    public RuntimeStatus Status { get; }
    public RuntimeOptions Options { get; }

    public StateSnapshot GetSnapshot();
    public TResult ExecuteQuery<TRequest, TResult>(QueryKey<TRequest, TResult> query, TRequest request);
    public IReadOnlyList<PendingWorkDescriptor> GetPendingWorkSnapshot();
    public IReadOnlyList<PendingWorkDescriptor> GetBlockedWorkSnapshot();
    public IReadOnlyList<CommittedFact> GetLatestFacts();
    public CommitHistoryPage ReadCommitHistory(Revision fromRevisionInclusive);
    public RuntimeDiagnosticsSnapshot GetDiagnostics();

    public Task<AdmissionReceipt> SubmitCommandAsync<TPayload>(CommandKey<TPayload> command, TPayload payload, LogicalInstant? effectiveAt = null, IReadOnlyList<StatePrecondition>? preconditions = null, CancellationToken cancellationToken = default);
    public AdmissionReceipt SubmitCommand<TPayload>(CommandKey<TPayload> command, TPayload payload, LogicalInstant? effectiveAt = null, IReadOnlyList<StatePrecondition>? preconditions = null, CancellationToken cancellationToken = default);
    public AdvanceReceipt AdvanceTo(LogicalInstant target, AdvanceOptions? options = null);

    public ExternalCancelReceipt CancelExternalWork(WorkId workId);
    public RecoveryReceipt RetryBlockedWork(WorkId workId);
    public RecoveryReceipt DisposeBlockedWork(WorkId workId, string reason);
    public RecoveryReceipt ExecuteManualCommandWhenBlocked(WorkId workId);

    public void Close();
    public void Dispose();
}
```

### 4.3 返回 / 异常 / 拒绝 / 背压 / 故障矩阵

| 类别 | 接口与场景 | 返回状态 / 抛出异常 | 根与版本变化 |
|---|---|---|---|
| **幂等空操作** | `AdvanceTo(Now)` 且无到期工作 | `AdvanceStatus.Completed`（`Commits` 为空） | `Revision` 不变 |
| **幂等空操作** | 重复调用 `Close()` / `Dispose()` | 正常返回 | 保持 `Closed`，最后快照仍可读 |
| **幂等空操作** | `CancelExternalWork(id)` 对已取消、已消费、失败候选或阻塞项 | `ExternalCancelStatus.NotFoundOrAlreadySettled` | `Revision` 不变，历史不撤销 |
| **幂等空操作** | `RetryBlockedWork(id)` / `DisposeBlockedWork(id, r)` 不在阻塞集；`ExecuteManualCommandWhenBlocked(id)` 不在活跃集 | `RecoveryStatus.NotFound` | `Revision` 不变 |
| **幂等空操作** | `ReadCommitHistory(rev)` 当 `rev > currentRev` 或尚无提交 | `CommitHistoryPage(HasGap: false, Records: Empty)` | 无副作用 |
| **前置条件失败（异常）** | `RuntimeOptions.Validate()` / `new RuntimeBuilder(opts)` 非法预算、负历史容量、负测试种子或无效 `RuntimeId` | `ArgumentOutOfRangeException` 或 `ArgumentException` | 未构建实例 |
| **前置条件失败（异常）** | `RuntimeBuilder` 冻结后注册、重复 `Build()`、重复命名、跨实例/未初始化句柄、初态违反全局最终约束 | `InvalidOperationException`（空/无效名称或空 `watchedStates` 为 `ArgumentException`；空委托为 `ArgumentNullException`；非深度不可变 Direct 类型由 `DirectValueSafety` 抛异常） | 装配中止 |
| **前置条件失败（异常）** | `SubmitCommand[Async]` 传入无效/跨实例命令键、类型不匹配、跨实例 `StatePrecondition` 或编码失败 | `InvalidOperationException` | 不入队、不占配额 |
| **前置条件失败（异常）** | `SubmitCommand[Async]` 命令 `allowExternalSubmission == false` | `UnauthorizedAccessException` | 不入队、不占配额 |
| **前置条件失败（异常）** | `SubmitCommand[Async]` 载荷为 `null`（未允许空值） | `ArgumentNullException` | 不入队、不占配额 |
| **前置条件失败（异常）** | `ExecuteQuery` 传入无效/跨实例查询键或类型不匹配 | `InvalidOperationException` | 无副作用 |
| **前置条件失败（异常）** | `AdvanceTo` 传入非法 `AdvanceOptions` 覆盖值或负追加额度 | `ArgumentOutOfRangeException` | 不获取写者锁 |
| **前置条件失败（异常）** | `DisposeBlockedWork(id, reason)` 当 `reason` 为 `null` 或空白 | `ArgumentException` | 不获取写者锁 |
| **前置条件失败（异常）** | 活动写者回调内同线程重入 `SubmitCommand[Async]` / `AdvanceTo` / `CancelExternalWork` / `RetryBlockedWork` / `DisposeBlockedWork` / `ExecuteManualCommandWhenBlocked` / `Close` | **先毒化 `_activeSession`**，再抛 `InvalidOperationException` | 即使回调 `catch` 异常也无法提交 |
| **正常拒绝 / 取消 / 关闭** | `SubmitCommand[Async]` 令牌已取消或接纳前取消 | `AdmissionStatus.Cancelled` | 未入根，释放背压配额 |
| **正常拒绝 / 取消 / 关闭** | `SubmitCommand[Async]` 显式 `effectiveAt < Now`（含并发推进越过目标） | `AdmissionStatus.PastInstantRejected` | 不回滚历史，根不变 |
| **正常拒绝 / 取消 / 关闭** | 实例正在关闭或已关闭时调用写/控制入口 | `AdmissionStatus.Closed` / `AdvanceStatus.Closed` / `ExternalCancelStatus.Closed` / `RecoveryStatus.Closed` | 根不变 |
| **正常拒绝 / 取消 / 关闭** | `AdvanceTo(target)` 当 `target < Now` 或跨度 `> TimeSpan.MaxValue` | `AdvanceStatus.InvalidTarget` | 根不变 |
| **正常拒绝 / 取消 / 关闭** | 边界事务被演化器/协调器/最终约束正常拒绝 | `AdvanceStatus.Rejected` | 丢弃草稿，根与遥测不变 |
| **正常拒绝 / 取消 / 关闭** | 工作正常拒绝/前提冲突且 `SettleAndConsume` | `AdvanceTo` 继续推进（`WorkRejectionSettlement`）；恢复入口返 `RecoveryStatus.RejectedAndSettled` | 丢弃业务草稿，`Revision + 1` 移除工作 |
| **正常拒绝 / 取消 / 关闭** | `CancelExternalWork` 针对参与者或 R06 规则派生工作 | `ExternalCancelStatus.Unauthorized` | 根不变 |
| **正常拒绝 / 取消 / 关闭** | `ExecuteManualCommandWhenBlocked` 针对未标注 `allowManualExecutionWhenBlocked: true` 的命令 | `RecoveryStatus.Unauthorized` | 根不变 |
| **背压与预算耗尽** | 未接纳缓冲区达到 `MaxIngressQueueCapacity` | `AdmissionStatus.Backpressure`（同步完成 `Task`） | 不阻塞、不丢弃已有排队项 |
| **背压与预算耗尽** | `ActiveCount + BlockedCount >= MaxPendingWork` | `AdmissionStatus.PendingCapacityExceeded` | 保留既有工作，根不变 |
| **背压与预算耗尽** | 安全边界排空外部输入且策略为 `YieldOnWaitingIngress` | `AdvanceStatus.Yielded` | 已提交步骤保留，等待续推 |
| **背压与预算耗尽** | 触及单批边界/工作预算、同刻工作/微步预算 | `AdvanceStatus.BudgetExhausted` | 保留未处理工作 |
| **背压与预算耗尽** | 单事务内触及调用深度/候选深度/尝试次数/派生数/事实数/待处理容量 | 工作：`AdvanceStatus.BudgetExhausted`（工作迁入阻塞，`RuntimeStatus.Blocked`）；边界：`AdvanceStatus.BudgetExhausted`（草稿回滚） | 业务草稿完整撤销 |
| **运行故障与溢出** | 工作未处理异常、毒化、事务内序号溢出或 `BlockForRecovery` 拒绝/冲突 | `AdvanceStatus.Blocked`（`WorkFaultBlock`）；恢复入口返 `RecoveryStatus.StillBlocked` | 丢弃业务草稿，`Revision + 1` 迁入/更新阻塞集，`RuntimeStatus.Blocked` |
| **运行故障与溢出** | `CancelExternalWork` / `RetryBlockedWork` / `DisposeBlockedWork` / `ExecuteManualCommandWhenBlocked` 传入 `default` 或跨实例 `WorkId`（或人工执行未来工作） | `ExternalCancelStatus.Faulted` / `RecoveryStatus.Faulted` | 根不变 |
| **运行故障与溢出** | `Revision == long.MaxValue` 溢出或接纳三序号溢出 | `AdmissionStatus.Faulted` / `AdvanceStatus.Faulted` / `ExternalCancelStatus.Faulted` / `RecoveryStatus.Faulted` | **保根不动**，`RuntimeStatus.Faulted` |
| **运行故障与溢出** | 预测提供者非法时刻/异常、边界事务异常、追加同刻预算溢出 | `AdvanceStatus.Faulted` | 丢弃草稿，原根不变 |

---

## 5. 语义失明与层级依赖自检

### 5.1 编译期依赖核查（实测源码 `using` 清单）

| 源文件 | `Avls.Kernel.*` 引用 | BCL 命名空间引用 |
|---|---|---|
| `CommitHistoryBuffer.cs` | `Primitives`、`Transactions` | `System.Collections.Immutable` |
| `RuntimeOptions.cs` | `Primitives`、`State`、`Transactions` | （仅隐式全局 `using`） |
| `IngressCoordinator.cs` | `Primitives`、`State`、`Transactions` | `System.Collections.Immutable` |
| `RuntimeReceipts.cs` | `Primitives`、`Scheduling`、`State`、`Transactions` | `System.Collections.Immutable` |
| `RuntimeBuilder.cs` | `Messaging`、`Primitives`、`Scheduling`、`State`、`Transactions` | `System.Collections.Immutable` |
| `RuntimeCore.cs` | `Messaging`、`Primitives`、`Scheduling`、`State`、`Transactions` | `System.Collections.Immutable` |
| `RuntimeStepExecutor.cs` | `Messaging`、`Primitives`、`Scheduling`、`State`、`Transactions` | `System.Collections.Immutable` |

- `Avls.Kernel.Runtime` 仅依赖下层 5 个内核命名空间，且没有任何下层命名空间反向引用 `Runtime`。
- `src/Avls.Kernel/Avls.Kernel.csproj` 无任何项目引用或第三方包依赖（纯 `net9.0`）。

### 5.2 语义失明与确定性例外说明

- **零墙钟 / 随机数 / I/O / 网络 / 领域词**：7 个文件均不含 `DateTime.Now`、`DateTimeOffset.Now`、`TimeProvider`、`System.Random`、`System.IO`、`System.Net`、`#pragma warning disable` 或任何 L2/L3/Life Core 领域标识符。
- **零可变静态状态**：仅含 `RuntimeOptions` 的 `const` 常量与 `AdvanceOptions.Default` 不可变静态只读实例（列入 `ArchitectureBoundaryTests` 白名单）。
- **`Guid.NewGuid()`（`RuntimeBuilder.cs:83`）**：仅当调用方未设置 `RuntimeOptions.RuntimeId` 时用于生成实例诊断 ID；确定性重放必须显式传入固定 `RuntimeId`（且跨实例句柄隔离依赖 `RuntimeScopeToken` 引用相等而非 `Guid`，见 FIX-09）。
- **`Environment.CurrentManagedThreadId`（`IngressCoordinator.cs`）**：仅用于单写者同线程重入检测，绝不参与逻辑顺序排序。
- **并发原语**：`System.Threading.Lock`、`Volatile`、`Interlocked`、`TaskCompletionSource`、`CancellationToken` 仅承担 R09 串行写者与公平缓冲协调职责。

---

## 6. 最小可编译接入示例

以下示例严格使用仓库现有公开 API，演示装配冻结、版本前提提交、阻塞后经 `ExecuteManualCommandWhenBlocked` 人工修复、`RetryBlockedWork` 恰好成功一次、无锁查询、`ReadCommitHistory` 缺口检查、异步提交与 `Close()` 后快照读取：

```csharp
using Avls.Kernel.Messaging;
using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

public static class RuntimeMinimalExample
{
    public static async Task RunAsync()
    {
        var ns = new NamespaceId("sample.runtime");
        var options = new RuntimeOptions
        {
            RuntimeId = new RuntimeId(Guid.Parse("11111111-2222-3333-4444-555555555555")),
            InitialInstant = LogicalInstant.Zero,
            CommitHistoryCapacity = 32,
            MaxWorkItemsPerInstant = 64,
        };

        var builder = new RuntimeBuilder(options);
        var worker = builder.RegisterParticipant(ns, new SymbolName("worker"));
        var owner = builder.RegisterOwner(ns, new SymbolName("own"), worker);
        var ready = builder.RegisterDirectState(owner, new SymbolName("ready"), false);
        var total = builder.RegisterDirectState(owner, new SymbolName("total"), 0);
        var appliedFact = builder.RegisterFact<int>(ns, new SymbolName("applied"), worker);

        var readTotal = builder.RegisterQuery<Unit, int>(
            ns,
            new SymbolName("read_total"),
            (view, _) => view.Read(total));

        // 业务命令：默认拒绝策略为 BlockForRecovery，未就绪时正常拒绝并阻塞等待恢复。
        var addCmd = builder.RegisterCommand<int>(
            ns,
            new SymbolName("add"),
            worker,
            (ctx, delta) =>
            {
                if (!ctx.ReadBefore(ready))
                {
                    return CommandResult.Reject(new RejectionReason(
                        RejectionCategory.RuleViolation,
                        "system.not_ready",
                        "Runtime state is not ready."));
                }

                var next = checked(ctx.ReadCurrent(total) + delta);
                ctx.Write(total, next);
                ctx.RecordFact(appliedFact, next);
                return CommandResult.Accept();
            },
            defaultRejectionDisposition: CommandRejectionDisposition.BlockForRecovery);

        // 显式授权阻塞期人工单步执行的修复命令（FIX-03）。
        var repairCmd = builder.RegisterCommand<Unit>(
            ns,
            new SymbolName("mark_ready"),
            worker,
            (ctx, _) =>
            {
                ctx.Write(ready, true);
                return CommandResult.Accept();
            },
            allowManualExecutionWhenBlocked: true);

        // 全局最终约束：初始化与每次顶层提交前无条件校验。
        builder.RegisterFinalConstraint(
            new SymbolName("non_negative_total"),
            view => view.Current.Read(total) >= 0
                ? ValidationResult.Valid
                : ValidationResult.Reject("total.negative", "Total must be non-negative."));

        using KernelRuntime runtime = builder.Build();

        // 1. 携带局部状态版本前提提交业务命令；执行时因 ready == false 进入 Blocked。
        StateSnapshot initial = runtime.GetSnapshot();
        var precondition = new StatePrecondition(total.Id, initial.GetLastWriteRevision(total));
        AdmissionReceipt adm = runtime.SubmitCommand(addCmd, 40, preconditions: [precondition]);
        WorkId workId = adm.WorkId!.Value;

        AdvanceReceipt blocked = runtime.AdvanceTo(new LogicalInstant(10));
        if (blocked.Status == AdvanceStatus.Blocked)
        {
            // 2. 阻塞期提交并人工执行授权修复命令（不推进逻辑时间，发射 ManualRecoveryExecution）。
            AdmissionReceipt repairAdm = runtime.SubmitCommand(repairCmd, Unit.Value);
            RecoveryReceipt repaired = runtime.ExecuteManualCommandWhenBlocked(repairAdm.WorkId!.Value);
            _ = repaired.Commit?.Kind; // CommitKind.ManualRecoveryExecution

            // 3. 显式重试阻塞工作（成功消费一次后自动恢复 Running）。
            RecoveryReceipt retried = runtime.RetryBlockedWork(workId);
            _ = retried.Status; // RecoveryStatus.Succeeded
        }

        // 4. 异步提交 + 公平让渡选项推进。
        AdmissionReceipt asyncAdm = await runtime.SubmitCommandAsync(addCmd, 2);
        _ = asyncAdm.IsAdmitted; // true
        _ = runtime.AdvanceTo(
            new LogicalInstant(10),
            new AdvanceOptions { IngressPolicy = AdvanceIngressPolicy.YieldOnWaitingIngress });

        // 5. 无锁只读查询与有界提交历史检查（R10）。
        int currentTotal = runtime.ExecuteQuery(readTotal, Unit.Value); // 42
        CommitHistoryPage page = runtime.ReadCommitHistory(new Revision(1));
        _ = (currentTotal, page.HasGap, page.Records.Length);

        // 6. 幂等关闭后仍可读取最后已提交快照。
        runtime.Close();
        StateSnapshot finalSnap = runtime.GetSnapshot();
        _ = (finalSnap.Instant, finalSnap.Revision, finalSnap.Read(total));
    }
}
```

---

## 7. 单元/集成/反例测试覆盖矩阵

> **执行状态声明**：以下映射真实存在的测试类、方法名与行号，已由主控统一执行 `dotnet build -c Release -warnaserror`（0 警告 0 错误）与 `dotnet test`（全量 `364/364` 通过），且 §6 最小示例已实测零警告编译通过；最终 HEAD SHA 与完整证据见 [`layer1_execution_report.md`](./layer1_execution_report.md)。

### 7.1 生命周期、预算、恢复、并发接纳、提交历史与极值溢出测试（`RuntimeLifecycleAndConcurrencyTests.cs`）

共 **25 个测试方法**（23 个 `[Fact]` + 2 个 `[Theory]` 含 7 组 `[InlineData]`，合计 30 个用例）：

| 测试方法名 | 行号 | 类型 / 用例数 | 关联编号 | 覆盖契约 / 反例证据 |
|---|---|---|---|---|
| `EmptyRuntime_LifecycleAndFinalSnapshotAfterClose` | L37 | `[Fact]` | F15 | 空实例启动、正向推进、负向 `InvalidTarget`、默认命令拒绝、幂等 `Close`/`Dispose`、关闭后拒绝写入口且可读最后快照 |
| `TwoRuntimes_WithIdenticalRuntimeIdAndNamespace_AreCompletelyIsolated` | L86 | `[Fact]` | F15 / FIX-09 | 相同 `RuntimeId` 与命名空间双实例彻底隔离；跨实例 `StateKey` / `WorkId` 严格拒绝 |
| `SameInstantCommits_StrictlyIncreaseRevision_WhilePureReadsAndNoOpAdvanceDoNot` | L134 | `[Fact]` | F10 | 同刻多次提交 `Revision` 严格递增；纯只读与无到期工作 `AdvanceTo(Now)` 零递增 |
| `SynchronousRecursion_HitsMaxParticipantCallDepth_RollsBackAndBlocksWork` | L183 | `[Fact]` | F07 | 同步递归 `A -> B -> A` 触及 `MaxParticipantCallDepth` 返 `BudgetExhausted`（`budget.MaxParticipantCallDepth`）、回滚草稿并阻塞 |
| `CrossTransactionSameInstantLoop_HitsMaxWorkItemsPerInstant_RequiresExplicitAdditionalBudget` | L249 | `[Fact]` | F07 / FIX-08 | 跨事务同刻环路触及 `MaxWorkItemsPerInstant` 跨批次持久拦截；仅显式 `AdditionalSameInstantWorkBudget` 精确放行 |
| `CrossTransactionSameInstantLoop_HitsMaxMicrostepPerInstant_RequiresExplicitAdditionalBudget` | L335 | `[Fact]` | F07 / FIX-08 | 同刻派生链触及 `MaxMicrostepPerInstant` 停止并保留待处理项；仅 `AdditionalSameInstantMicrostepBudget` 放行 |
| `PerCallBoundaryAndWorkBudgets_AllowCleanMultiBatchResume` | L391 | `[Fact]` | F07 / FIX-08 | `MaxBoundariesOverride` 与 `MaxWorkItemsOverride` 分批快进结果与单批完全等价 |
| `SettleAndConsume_NormalRejection_DiscardsPartialDraftAndConsumesWork` | L464 | `[Fact]` | F16 | `SettleAndConsume` 丢弃写入/定时器/事实，以独立 `WorkRejectionSettlement` 移除工作 |
| `BlockForRecovery_RejectionOrException_DiscardsDraftAndHaltsAdvancement` | L519 | `[Theory]` (2) | F16 | 阻塞拒绝与未处理异常均丢弃草稿、发布 `WorkFaultBlock`、置 `Blocked` 并阻止越界推进 |
| `RecoveryLifecycle_ManualRepairRetryExactlyOnceG01AndDispose` | L580 | `[Fact]` | F16 / G01 / FIX-03 | 阻塞期未授权拒绝、授权 `ManualRecoveryExecution` 修复、Codec 载荷干净重物化、重试递增 `AttemptCount`、成功恰好一次（二次 `NotFound`）、防 ABA `WorkId` 严格递增及 `DisposeBlockedWork` |
| `CancelExternalWork_EnforcesAuthorizationIdempotencyAndHistoryImmutability` | L735 | `[Fact]` | — | 外部取消成功、二次幂等 `NotFoundOrAlreadySettled`、已消费不可撤销、拒绝取消参与者/R06 规则工作（`Unauthorized`）、拒绝默认/跨实例 `WorkId`（`Faulted`） |
| `ConcurrentIngress_YieldOnWaitingIngress_AdmitsAtVeryNextSafeBoundary` | L815 | `[Fact]` | R09 / G09 | 确定性 `ManualResetEventSlim` 屏障暂停 `AdvanceTo`，验证 1 步内在安全边界排空接纳并返回 `Yielded` |
| `ConcurrentIngress_AdmitAndContinue_AdmitsAndExecutesDuringSameAdvance` | L877 | `[Fact]` | R09 / G09 | `AdmitAndContinue` 在安全边界接纳后于同一次 `AdvanceTo` 内立即执行 |
| `ConcurrentIngress_TightLoopContinuousAdvance_CompletesWithoutStarvation` | L935 | `[Fact]` | R09 / G09 | `MaxIngressAdmissionsPerDrain = 2` 下连续推进两波并发入队，有界边界内全部接纳零饥饿 |
| `ConcurrentIngress_Backpressure_RejectsThirdWithoutDroppingFirstTwo` | L1011 | `[Fact]` | R09 / G09 | `MaxIngressQueueCapacity = 2` 时第 3 条同步返 `Backpressure`，前 2 条按 FIFO 正常接纳 |
| `ConcurrentIngress_PreAdmissionCancellationPreventsRootMutation_PostAdmissionDoesNotRevoke` | L1057 | `[Fact]` | R09 / G09 | 预取消与缓冲期取消均返 `Cancelled` 且立即释放背压配额；正式接纳后取消不撤销 |
| `ConcurrentClose_RacingWithPausedAdvanceTo_StopsCleanlyAtSafeBoundary` | L1128 | `[Fact]` | R09 / G09 | `Close()` 立即拒绝未接纳缓冲项为 `Closed`，`AdvanceTo` 在安全边界停机，最后快照一致可读 |
| `ExternalSubmission_PastEffectiveAt_ReturnsPastInstantRejected` | L1186 | `[Fact]` | — | 同步及并发推进越过目标时刻的过去 `effectiveAt` 均返 `PastInstantRejected` 且根不变 |
| `ConcurrentSnapshotReaders_AlwaysObserveAtomicCoupledState` | L1233 | `[Fact]` | F02 | 4 个并发无锁读线程在 200 次耦合写入 `(A=k, B=-k)` 期间始终满足 `A + B == 0` 且版本单调非减 |
| `SameThreadReentrancy_ThrowsAndPoisonsEvenIfCaught` | L1315 | `[Theory]` (5) | R09 | `submit` / `submit_async` / `advance` / `cancel` / `close` 同线程重入均抛 `InvalidOperationException` 并毒化事务，即使 `catch` 也无法提交 |
| `CommitRecord_UniformAcrossAllEightKinds_WithMonotonicFactsAndBatchCompleteness` | L1383 | `[Fact]` | R10 / G10 | 全部 8 类 `CommitKind` 统一记录、`FactCoordinate` 单调、`AdvanceReceipt.Commits` 批完整性、`GetLatestFacts` 覆盖与历史事实独立解码隔离 |
| `CommitHistoryBuffer_EvictionZeroCapacityAndFutureQuery_ReportsExactGapSemantics` | L1481 | `[Fact]` | R10 / G10 | 容量 3 淘汰缺口、精确边界 `Rev 3` 无缺口、未来版本无缺口、容量 0 提交前后精确 `HasGap` 语义 |
| `LogicalInstantExtremes_UnrepresentableSpan_ReturnsInvalidTargetWithoutMutatingRoot` | L1530 | `[Fact]` | §10.1 | `[long.MinValue, long.MaxValue]` 返 `InvalidTarget` 且根不变；恰好 `TimeSpan.MaxValue` 合法推进 |
| `ExtremeSequenceSeeds_FailCleanlyWithoutWrapOrRootCorruption` | L1556 | `[Fact]` | §10.1 / FIX-04 | `InitialRevisionSeed` / `InitialWorkIssuanceSerialSeed` / `InitialOrderSequenceSeed` 达 `long.MaxValue` 时接纳、工作执行、事务内 `Defer` 与边界推进均安全故障不回绕 |
| `RuntimeOptionsAndBuilder_RejectInvalidBudgetsDoubleBuildAndPostBuildRegistration` | L1681 | `[Fact]` | — | 校验全部 17 项非法配置、零历史容量合法、重复 `Build()`、冻结后继续注册与初态违反最终约束 |

### 7.2 架构边界守护测试（`tests/Avls.Kernel.Tests/Runtime/ArchitectureBoundaryTests.cs`）

共 **5 个 `[Fact]` 测试方法**：

| 测试方法名 | 行号 | 覆盖守护不变式 |
|---|---|---|
| `SourceFiles_FollowStrictAcyclicNamespaceDependencyDag` | L78 | 剥离注释与字符串后逐文件校验 `Avls.Kernel.*` 无环依赖 DAG |
| `CompiledAssemblyTypes_FollowStrictAcyclicNamespaceDependencyDag` | L126 | 反射检查程序集全部类型的基类、接口、字段、构造器与方法签名 DAG |
| `ProductionKernelSources_ContainZeroForbiddenSemanticOrImpureTokens` | L217 | 扫描 22 个语义失明/墙钟/随机数/I/O/网络/`#pragma` 禁词 |
| `KernelAssembly_HasZeroMutableStaticFields` | L251 | 校验程序集零可变静态字段且只读静态字段全在不可变白名单内 |
| `PrimitivesDirectory_ContainsExactFiveFrozenCSharpFiles` | L292 | 校验 `src/Avls.Kernel/Primitives/` 精确保持 5 个冻结 `.cs` 文件 |

### 7.3 跨模块场景 / 负载 / 重放集成测试

| 测试类与文件 | 代表测试方法 | 关联编号 | 覆盖重点 |
|---|---|---|---|
| `DeviceControlScenarioTests`（`tests/Avls.Kernel.Tests/Scenarios/DeviceControlScenarioTests.cs`） | `DeterministicReplay_IdenticalInputsProduceByteIdenticalTrajectory`、`DeterministicReplay_DifferentAdmissionOrderProducesExpectedDifferentTrajectory`、`DeterministicReplay_AcrossTurkishAndFrenchCultures_YieldsIdenticalOutput`、`LateExternalResult_HandlesUnrelatedRevisionsStalePreconditionsAndDuplicates` | F03 / F10 / G05 | 确定性重放、接纳顺序敏感性、跨文化一致性、迟到外部结果前提冲突 |
| `MultiScaleAndLoadVerificationTests`（`tests/Avls.Kernel.Tests/Scenarios/MultiScaleAndLoadVerificationTests.cs`） | `FairIngressUnderContinuousAdvance_BoundedLatencyAndFifoOrder_R09`、`HighDensityPendingWorkScale_MatchesSortedOracleAcrossScales_R08`、`LongRunStability_SevenLogicalDaysAutonomousDeviceControl`、`LongRunStability_TenThousandMixedWorkItems` | R08 / R09 / §10.1 | 并发接纳延迟与 FIFO 顺序、高密度待处理队列规模验证、7 逻辑天与万级混合工作长时稳定性 |
| `NestedCollaborationAndOutboxTests`（`tests/Avls.Kernel.Tests/Scenarios/NestedCollaborationAndOutboxTests.cs`） | `OutboxExtension_AtomicReliableRecordsAcrossUnpolledCommitsCapacityAndAck`、`OutboxExtension_SlowExternalReader_DoesNotBlockSingleWriterCommits` | R10 / G10 | 事务内 Outbox 可靠记录开放性与慢读者零阻塞验证 |

---

## 8. 版本演进记录

| 日期 | 分支 / 基线 | 变化原因 | 影响范围 | 相对 L1 R1 的迁移与兼容说明 |
|---|---|---|---|---|
| `2026-12-05` | `kernel-redesign/layer1-r2` · 基线 `ec68cdc`（分支父提交 `a354b37`） | Layer 1 第二轮独立重开发（`D2-L1-R2`）：彻底分离 `WorkId` 与 `WorkOrderKey` 消除 ABA（R01 / ADR-01）；引入 `IngressCoordinator` 安全边界排空与零饥饿让渡（R09 / ADR-07）；统一 8 类 `CommitRecord` 与有界缺口历史环缓冲（R10 / ADR-08）；落地 FIX-02 满载预移除与统一限容、FIX-03 阻塞期授权人工修复、FIX-04 `Revision == long.MaxValue` 溢出保根、FIX-08 跨批次同刻预算分离、FIX-09 `RuntimeScopeToken` 跨实例隔离 | 新增并冻结 `src/Avls.Kernel/Runtime/` 全部 7 个生产文件、`RuntimeLifecycleAndConcurrencyTests.cs` 与 `ArchitectureBoundaryTests.cs`；同步建立本八要素活体手册 | **主要迁移点**：(1) 并发提交改为 `SubmitCommandAsync` / `SubmitCommand` 返回 `AdmissionReceipt`（显式区分 `Backpressure`、`Cancelled`、`Admitted`），`AdvanceTo` 默认采用 `YieldOnWaitingIngress`，外部调用循环需显式处理 `AdvanceStatus.Yielded`；(2) 同刻 `BudgetExhausted` 不可靠无参 `while` 绕过，须显式传入 `AdvanceOptions.AdditionalSameInstantWorkBudget` / `AdditionalSameInstantMicrostepBudget`；(3) 阻塞态纯确定性状态修复须注册 `allowManualExecutionWhenBlocked: true` 并调用 `ExecuteManualCommandWhenBlocked`；(4) `GetLatestFacts()` 仅作最近提交便捷投影，可靠消费须读取 `AdvanceReceipt.Commits`、`ReadCommitHistory`（检查 `HasGap`）或采用事务内 Outbox 状态 |
