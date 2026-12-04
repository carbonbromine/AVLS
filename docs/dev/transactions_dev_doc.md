# `Avls.Kernel.Transactions` 模块活体开发手册

- **模块分层**：Layer 1 — Transactions（`Avls.Kernel.Transactions`）
- **源码目录**：`src/Avls.Kernel/Transactions/`（共 8 个手写 `.cs` 文件）
- **对应验收测试**：`tests/Avls.Kernel.Tests/Transactions/PendingWorkIndexTests.cs`、`tests/Avls.Kernel.Tests/Transactions/TransactionSessionSpikeTests.cs`（辅以 `Runtime`、`Scenarios` 交叉验证）
- **基线版本**：`2026-12-05` · 分支 `kernel-redesign/layer1-r2` · 起点基线 `ec68cdc`（`Avls.Kernel`，`.NET 9` / `C# 13`）
- **规范依据**：`docs/dev/coding_and_comment_standards.md` §6（G12 门禁）、`docs/architecture/layer1_decisions.md`（ADR-01、ADR-02、ADR-04、ADR-05、ADR-06 FIX-01/02/07、ADR-08）

> 本文档为随源码同步演进的 8 要素活体开发手册，所有类型名、成员签名、字段不变式、复杂度与测试方法均严格核对当前源码。

---

## 1. 模块定位与真实子组件依赖图

### 1.1 模块定位与职责边界

`Avls.Kernel.Transactions` 是 Layer 1 的同步事务引擎与持久化工作索引层，仅依赖 `Primitives` 与 `State`，**对 `Messaging`、`Scheduling`、`Runtime` 保持零编译依赖**（ADR-02）。其核心职责包括：

1. **防 ABA 工作身份与逻辑排序彻底分离（R01 / ADR-01）**：`WorkId` 携带草稿外单调递增、永不回收复用的 `IssuanceSerial`；`WorkOrderKey` 携带 `(EffectiveAt, Microstep, OrderSequence)`，其中 `OrderSequence` 保存在 `TransactionDraft` 中随被拒候选回滚，不产生语义排序空洞。
2. **有界可嵌套试探候选（R02 / ADR-04）**：基于持久化不可变草稿 `TransactionDraft`，支持 `O(1)` 派生子候选与合并至直接父草稿；独立强制 `MaxCandidateDepth` 与单事务单调累计的 `MaxCandidateAttemptsPerTransaction`（失败尝试不回滚计数）。
3. **局部候选验证与全局最终约束分离（R03 / ADR-04）**：`CandidateValidationMode.Local` 仅运行可选纯局部校验器，允许合法中间态合并；`Full` 额外运行全部全局最终约束；顶层 `FinalizeRoot` 与初始化 `ValidateInitialState` 无条件按 `(Order, RegistrationIndex)` 执行全部全局最终约束。
4. **受限活动帧、毒化传染与强类型结果契约（R04）**：`TransactionContext` 仅在栈顶活动帧与创建线程内有效，不暴露全局 `Commit` / `Rollback`；子帧（子参与者调用、子候选、校验、查询）活跃期间暂停父帧；越权、逃逸、跨线程、异常或预算超限通过 `Interlocked.CompareExchange` 原子毒化顶层事务（即使回调 `catch` 异常也无法提交）。
5. **事务化持久化有序工作索引（R08 / ADR-05）**：`PendingWorkIndex` 同步维护活跃双表与阻塞双表，热路径 `TryPeekEarliestActive` / 插入 / 移除 / 阻塞迁移均为 `O(log N)`，统一以 `TotalCount = ActiveCount + BlockedCount` 计入 `MaxPendingWork`（FIX-02）。
6. **唯一不可变提交根与统一提交记录（R10 / ADR-08）**：定义 `CommitRoot`、`CommitRecord`（覆盖全部 8 类 `CommitKind`）、`CommittedFact` 与 `FactCoordinate(RuntimeId, Revision, Ordinal)`。

**非职责声明**：本模块不持有并发写者互斥锁，不直接替换运行时对外公开的根引用（由 `KernelRuntime` 统一 `Volatile.Write` 发布），不实现具体消息路由器或边界规划器，不执行广播分发或持久化 Event Store。

### 1.2 源文件清单

| 文件路径 | 核心类型 | 访问级别 | 职责摘要 |
|---|---|---|---|
| [WorkIdentity.cs](../../src/Avls.Kernel/Transactions/WorkIdentity.cs) | `WorkId`, `WorkOrderKey`, `OperationToken`, `WorkIssuerKind`, `WorkIssuer` | `public` | 防 ABA 身份、逻辑排序键、跨模块窄操作令牌与发行者凭据（R01） |
| [OutcomesAndReasons.cs](../../src/Avls.Kernel/Transactions/OutcomesAndReasons.cs) | `TransactionOutcome`, `RejectionCategory`, `RejectionReason`, `ValidationResult`, `CandidateValidationMode`, `Unit`, `ParticipantResult`, `ParticipantResult<TResult>`, `CandidateResult`, `CandidateResult<TResult>`, `CommandRejectionDisposition`, `CommandResult`, `TransactionBudgetExceededException` | `public` | 事务结果分类、结构化正常拒绝、候选校验模式、强类型结果与预算异常 |
| [PendingWorkIndex.cs](../../src/Avls.Kernel/Transactions/PendingWorkIndex.cs) | `WorkFailureInfo`, `PendingWorkDescriptor`, `PendingWorkEntry`, `PendingWorkIndex` | `public` / `internal` | 失败诊断、元数据投影与活跃/阻塞双表持久化有序工作索引（R08） |
| [FactAndCommitRoot.cs](../../src/Avls.Kernel/Transactions/FactAndCommitRoot.cs) | `FactCoordinate`, `StagedFact`, `CommittedFact`, `CommitKind`, `CommitRecord`, `CommitRoot` | `public` / `internal` | 事实坐标、隔离事实记录、8 类统一提交记录与原子提交根（R10） |
| [TransactionValidationView.cs](../../src/Avls.Kernel/Transactions/TransactionValidationView.cs) | `ScopedReadOnlyStateView`, `TransactionValidationView`, `FinalConstraintHandler`, `LocalCandidateValidator`, `FinalConstraintEntry` | `public` / `internal` | 带生命周期/线程守卫的只读双版本校验视图与约束委托 |
| [TransactionDraft.cs](../../src/Avls.Kernel/Transactions/TransactionDraft.cs) | `TransactionLimits`, `IWorkSerialIssuer`, `DerivedWorkSpec`, `ITransactionDispatcher`, `TransactionDraft` | `internal` | 私有可回滚草稿、单事务预算与解耦 `Messaging`/`Runtime` 的窄接口 |
| [TransactionContext.cs](../../src/Avls.Kernel/Transactions/TransactionContext.cs) | `TransactionFrame`, `TransactionContext` | `internal` / `public` | 绑定单个活动调用帧的受限参与者上下文与窄内部扩展钩子 |
| [TransactionSession.cs](../../src/Avls.Kernel/Transactions/TransactionSession.cs) | `TransactionBuildResult`, `TransactionSession` | `internal` | 单次顶层同步事务执行引擎、毒化、候选管理与 `FinalizeRoot` |

### 1.3 真实子组件依赖图（Mermaid）

> 注：为避免 Mermaid 将尖括号解析为 HTML 标签，图中泛型参数以圆括号标注，如 `ParticipantResult (TResult)` 对应 `ParticipantResult<TResult>`。`Messaging` 与 `Runtime` 通过实现 `ITransactionDispatcher` / `IWorkSerialIssuer` 实现依赖倒置，`Transactions` 对二者零引用。

```mermaid
flowchart TD
    subgraph Lower["下层依赖 (严格无环)"]
        Prim["Avls.Kernel.Primitives"]
        State["Avls.Kernel.State (StateStore / StateKey / ValueSlotIsolation / IReadOnlyStateView)"]
    end

    subgraph L1Tx["Layer 1: Avls.Kernel.Transactions"]
        WId["WorkIdentity (WorkId / WorkOrderKey / OperationToken / WorkIssuer)"]
        Out["OutcomesAndReasons (TransactionOutcome / RejectionReason / ParticipantResult / CandidateResult / CommandResult)"]
        PIdx["PendingWorkIndex / PendingWorkEntry / PendingWorkDescriptor / WorkFailureInfo"]
        Root["CommitRoot / CommitRecord / CommittedFact / FactCoordinate / CommitKind"]
        VView["TransactionValidationView / ScopedReadOnlyStateView / FinalConstraintEntry"]
        Draft["TransactionDraft / TransactionLimits / DerivedWorkSpec"]
        DispIf["ITransactionDispatcher (internal interface)"]
        IssuerIf["IWorkSerialIssuer (internal interface)"]
        Ctx["TransactionContext / TransactionFrame"]
        Sess["TransactionSession / TransactionBuildResult"]
    end

    subgraph Upper["上层模块 (仅向下依赖 Transactions)"]
        Msg["Avls.Kernel.Messaging (MessageRouter 实现 ITransactionDispatcher, Extensions 调用 *Internal)"]
        Sched["Avls.Kernel.Scheduling (读取 CommitRoot / PendingWorkIndex / OperationToken)"]
        Rt["Avls.Kernel.Runtime (RuntimeStepExecutor 实现 IWorkSerialIssuer 并驱动 TransactionSession)"]
    end

    WId --> Prim
    WId --> State
    Out --> State
    PIdx --> WId
    PIdx --> Out
    PIdx --> Prim
    PIdx --> State
    Root --> WId
    Root --> Out
    Root --> PIdx
    Root --> Prim
    Root --> State
    VView --> Out
    VView --> Prim
    VView --> State
    Draft --> WId
    Draft --> Out
    Draft --> PIdx
    Draft --> Root
    Draft --> State
    DispIf --> WId
    DispIf --> Out
    DispIf --> VView
    DispIf --> State
    Ctx --> Sess
    Ctx --> Draft
    Ctx --> WId
    Ctx --> Out
    Sess --> Draft
    Sess --> Root
    Sess --> PIdx
    Sess --> VView
    Sess --> DispIf
    Sess --> IssuerIf
    Sess --> Ctx

    Msg -.->|"实现 ITransactionDispatcher"| DispIf
    Msg -->|"调用 *Internal 钩子"| Ctx
    Rt -.->|"实现 IWorkSerialIssuer"| IssuerIf
    Rt -->|"创建/FinalizeRoot/发布"| Sess
    Sched -->|"查询最早工作与到期操作"| Root
```

---

## 2. 核心类型、枚举、字段不变式字典

### 2.1 身份与排序类型（`WorkIdentity.cs`）

| 类型 | C# 声明 | 关键字段 / 属性 | 读写边界 | 合法值 / 默认值 / 溢出语义 |
|---|---|---|---|---|
| `WorkId` | `public readonly record struct : IComparable<WorkId>`（`[KernelProvenImmutable]`） | `Scope`（`internal RuntimeScopeToken?`）、`IssuanceSerial`（`public long`）、`RuntimeId`、`IsValid` | 仅 `internal` 构造 | 有效：`Scope != null && IssuanceSerial > 0`；`default`：`IsValid == false`。由 `IWorkSerialIssuer` 在草稿外 `checked` 递增，**候选拒绝/故障永不复用**；溢出抛 `OverflowException` 不回绕。`Equals` 按 `ReferenceEquals(Scope, ...)` 与 `IssuanceSerial`；`CompareTo` 仅用于诊断/确定性集合键，**不得用于执行排序** |
| `WorkOrderKey` | `public readonly record struct : IComparable<WorkOrderKey>`（`[KernelProvenImmutable]`） | `EffectiveAt`（`LogicalInstant`）、`Microstep`（`long`）、`OrderSequence`（`long`） | 公开构造器，全只读 | `Microstep >= 0`、`OrderSequence > 0`（否则抛 `ArgumentOutOfRangeException`）。`default` 不合法（`OrderSequence == 0`）。按 `(EffectiveAt, Microstep, OrderSequence)` 字典序全序比较；同刻派生 `Microstep = checked(BaseMicrostep + 1)`，未来工作 `Microstep = 0` |
| `OperationToken` | `public readonly record struct : IComparable<OperationToken>`（`[KernelProvenImmutable]`） | `Scope`（`internal`）、`RegistrationIndex`（`internal int`）、`RuntimeId`、`Namespace`、`Name`、`TargetParticipant`、`IsValid` | 仅 `internal` 构造 | 有效：`Scope != null && RegistrationIndex >= 0 && TargetParticipant.IsValid`；可安全存入 Direct 状态槽位 |
| `WorkIssuerKind` | `public enum` | `External = 0`、`Participant = 1`、`StateChangeRule = 2` | — | 区分取消权限与审计来源 |
| `WorkIssuer` | `public readonly record struct`（`[KernelProvenImmutable]`） | `Kind`、`Participant`、`RuleIndex`；静态 `External` | 仅 `internal` 构造 | `External`：`(External, default, -1)`；`Participant`：`(Participant, p, -1)`；`StateChangeRule`：`(StateChangeRule, default, ruleIndex)` |

### 2.2 结果、拒绝与枚举类型（`OutcomesAndReasons.cs`）

| 类型 | C# 声明 | 成员 / 字段 | 不变式与默认值语义 |
|---|---|---|---|
| `TransactionOutcome` | `public enum` | `Committed = 0`, `Rejected = 1`, `Conflict = 2`, `Cancelled = 3`, `Faulted = 4`, `BudgetExhausted = 5` | 顶层语义结果分类（I13） |
| `RejectionCategory` | `public enum` | `RuleViolation = 0`, `ConstraintViolation = 1`, `PreconditionConflict = 2`, `CapacityExceeded = 3`, `InvalidOperation = 4` | 结构化正常拒绝分类 |
| `CandidateValidationMode` | `public enum` | `Local = 0`, `Full = 1` | `Local` 仅跑可选局部校验器；`Full` 额外跑全部全局最终约束 |
| `CommandRejectionDisposition` | `public enum` | `BlockForRecovery = 0`, `SettleAndConsume = 1` | 默认保守策略 `BlockForRecovery` |
| `RejectionReason` | `public readonly record struct`（`[KernelProvenImmutable]`） | `Category`, `Code`, `Message` | 构造禁止 `string.IsNullOrWhiteSpace(code)`（`ArgumentException`）及 `message == null`（`ArgumentNullException`） |
| `ValidationResult` | `public readonly record struct`（`[KernelProvenImmutable]`） | `IsValid`, `Reason`；工厂 `Valid`, `Reject(code, msg)`, `Reject(reason)` | `default` 时 `IsValid == false, Reason == null`（引擎会补齐兜底 `RejectionReason`） |
| `Unit` | `public readonly record struct`（`[KernelProvenImmutable]`） | `static Unit Value => default` | 零载荷空单元类型 |
| `ParticipantResult` | `public readonly record struct`（`[KernelProvenImmutable]`） | `IsAccepted`, `IsRejected`, `Rejection`；工厂 `Accept()`, `Reject(reason)`, `Reject(code, msg)` | `default` 为 `IsRejected == true, Rejection == null` |
| `ParticipantResult<TResult>` | `public readonly record struct`（**刻意不标** `[KernelProvenImmutable]`） | `IsAccepted`, `IsRejected`, `Value`, `Rejection`；工厂 `Accept(value)`, `Reject(...)` | 未标特性以便 `DirectValueSafety` 递归检查 `_value` 的 `TResult` 类型；`IsAccepted == false` 时读 `Value` 抛 `InvalidOperationException` |
| `CandidateResult` / `CandidateResult<TResult>` | `public readonly record struct` | `IsAccepted`, `IsRejected`, `Value`（泛型）, `Rejection` | 仅 `internal` 工厂构造；被拒时读 `Value` 抛 `InvalidOperationException` |
| `CommandResult` | `public readonly record struct`（`[KernelProvenImmutable]`） | `IsAccepted`, `IsRejected`, `Rejection`, `DispositionOverride`；工厂 `Accept()`, `Reject(reason)`, `RejectAndBlock(reason)`, `RejectAndSettle(reason)`, `RejectAndSettle(code, msg)` | `DispositionOverride == null` 时沿用命令注册默认策略 |
| `TransactionBudgetExceededException` | `public sealed class : InvalidOperationException` | `BudgetKind`（`string`）、`Limit`（`long`） | 触及 `MaxParticipantCallDepth` / `MaxCandidateDepth` / `MaxCandidateAttemptsPerTransaction` / `MaxDerivedWorkPerTransaction` / `MaxPendingWork` / `MaxFactsPerTransaction` 时抛出并毒化会话 |

### 2.3 工作索引与诊断类型（`PendingWorkIndex.cs`）

| 类型 | C# 声明 | 关键字段 / 属性 | 不变式 |
|---|---|---|---|
| `WorkFailureInfo` | `public sealed record` | `Category`, `Code`, `Message`, `ExceptionType`, `FailedAtRevision`, `FailedAtInstant`, `AttemptCount` | 不含 `Exception` 对象引用，确保外部隔离；`AttemptCount >= 1` |
| `PendingWorkDescriptor` | `public sealed record` | `Id`, `Operation`, `OrderKey`, `CauseWorkId`, `Issuer`, `AttemptCount`, `IsBlocked`, `LastFailure` | 不暴露内部 `FrozenPayload` 缓冲 |
| `PendingWorkEntry` | `internal sealed class` | 上述元数据 + `FrozenPayload`、`Preconditions`（`ImmutableArray<StatePrecondition>`）、`DefaultRejectionDisposition`、`AllowManualExecutionWhenBlocked` | 完全不可变；`WithFailure` 返回新实例 |
| `PendingWorkIndex` | `internal sealed class` | `_byId`、`_orderedActive`、`_blockedById`、`_orderedBlocked`；静态 `Empty`；`ActiveCount`、`BlockedCount`、`TotalCount` | 1) `_byId.Count == _orderedActive.Count` 且 `(Id, OrderKey)` 双向一一对应；2) `_blockedById.Count == _orderedBlocked.Count` 且活跃与阻塞 `WorkId` 严格不相交；3) `TotalCount = checked(_byId.Count + _blockedById.Count)` |

### 2.4 事实、提交记录与提交根（`FactAndCommitRoot.cs`）

| 类型 | C# 声明 | 关键字段 / 属性 | 不变式 |
|---|---|---|---|
| `FactCoordinate` | `public readonly record struct : IComparable<FactCoordinate>`（`[KernelProvenImmutable]`） | `RuntimeId`, `Revision`, `Ordinal`（`int`） | `Ordinal >= 0`（否则 `ArgumentOutOfRangeException`）；按 `(RuntimeId, Revision, Ordinal)` 全序比较 |
| `StagedFact` | `internal sealed class` | `FactKeyIndex`, `Namespace`, `Name`, `Issuer`, `FrozenPayload`, `Isolation` | 仅存于 `TransactionDraft`，顶层 `FinalizeRoot` 才赋予 `FactCoordinate` |
| `CommittedFact` | `public sealed class` | `Coordinate`, `Namespace`, `Name`, `Issuer`, `PayloadType`, `StorageMode` | 私有 `_frozenPayload` 与 `_isolation`；Codec 模式下每次 `ReadPayload<T>` / `TryReadPayload<T>` 解码全新副本 |
| `CommitKind` | `public enum` | `Admission = 0`, `WorkExecution = 1`, `WorkRejectionSettlement = 2`, `WorkFaultBlock = 3`, `WorkDisposition = 4`, `WorkCancellation = 5`, `TimeAdvance = 6`, `ManualRecoveryExecution = 7` | 覆盖全部 8 类根发布路径 |
| `CommitRecord` | `public sealed class` | `RuntimeId`, `Revision`, `PreviousInstant`, `Instant`, `Kind`, `CauseWorkId`, `WrittenStates`（按槽位索引升序）, `ScheduledWorkIds`, `CancelledWorkIds`, `ConsumedWorkIds`, `BlockedWorkIds`, `DisposedWorkIds`, `Facts`（按 `Ordinal` 升序）, `Rejection`, `Failure`, `DispositionReason`, `IsPureTruncationBoundary`, `BoundarySourceTags` | 每次 `Revision` 严格 +1 的根发布精确对应 1 条 `CommitRecord`；`BoundarySourceTags` 若 `IsDefault` 自动归一化为空数组 |
| `CommitRoot` | `internal sealed class` | `Scope`, `Now`, `Revision`, `CurrentMicrostep`, `SameInstantWorkCount`, `LastOrderSequence`, `State`, `PendingWork`, `LatestFacts`, `LastCommit` | 彻底不可变；`SameInstantWorkCount` 跨批次保留，仅 `Now` 严格前进时重置为 0；初始 `Revision`（默认 0）时 `LastCommit == null` |

### 2.5 草稿、帧、上下文、校验视图与会话

| 类型 | C# 声明 | 关键字段 / 属性 | 读写边界与失效语义 |
|---|---|---|---|
| `TransactionLimits` | `internal sealed record` | `MaxParticipantCallDepth`, `MaxCandidateDepth`, `MaxCandidateAttemptsPerTransaction`, `MaxPendingWork`, `MaxDerivedWorkPerTransaction`, `MaxFactsPerTransaction` | 全部正整数（由 `RuntimeOptions.Validate()` 保证） |
| `TransactionDraft` | `internal sealed class` | `CurrentState`, `PendingWork`, `Now`, `BaseMicrostep`, `LastOrderSequence`, `WrittenSlots`, `ScheduledWorkIds`, `CancelledWorkIds`, `ConsumedWorkIds`, `StagedFacts`, `DerivedWorkCount`, `IsRejected`, `Rejection` | 全部集合为持久化不可变集合；`BaseMicrostep` 惰性计算 `ComputeFollowUpMicrostep() => checked(BaseMicrostep + 1)`（FIX-07）；`MarkRejected` 单调置位保留首个原因 |
| `TransactionFrame` | `internal sealed class` | `Participant`, `Draft`, `CallDepth`（顶层=1）, `CandidateDepth`（非候选=0） | 构造期只读 |
| `TransactionContext` | `public sealed class` | `RuntimeId`, `Participant`, `BeforeInstant`, `CurrentInstant`, `BaseRevision`, `PendingRevision`, `CallDepth`, `CandidateDepth`, `IsCandidateScope` | 仅当 `!_closed && CurrentManagedThreadId == _ownerThreadId && ReferenceEquals(_activeFrame, _frame)` 时可读/写；不暴露 `Commit`/`Rollback` |
| `ScopedReadOnlyStateView` | `internal sealed class : IReadOnlyStateView` | `_store`, `_reader`, `_ownerThreadId`, `_onViolation`, `volatile bool _active` | 离开回调后 `Invalidate()` 置 `_active = false`；过期/跨线程调用触发 `_onViolation`（毒化活跃会话）并抛 `InvalidOperationException` |
| `TransactionValidationView` | `public sealed class` | `RuntimeId`, `BeforeInstant`, `CurrentInstant`, `PendingRevision`, `Before`, `Current`, `WrittenStates`；`WasWritten<T>` | `_beforeView` / `_currentView` 均传 `reader: null`（全局约束与 R06 规则可跨所有者只读校验）；离开回调后递归 `Invalidate()` |
| `TransactionSession` | `internal sealed class` | `BeforeRoot`, `PendingRevision`, `_rootDraft`, `_activeFrame`, `_totalCandidateAttempts`, `_poisonFault`, `volatile bool _closed` | 构造期即执行 `checked(beforeRoot.Revision.Value + 1)`；`_totalCandidateAttempts` 跨被拒候选单调递增；`_poisonFault` 通过 `Interlocked.CompareExchange` 保留首个故障 |

---

## 3. 核心状态机与算法、线程安全、生命周期、回滚与复杂度

### 3.1 `TransactionSession` 生命周期与 `FinalizeRoot` 7 步因果管线

```mermaid
flowchart TD
    New["构造 TransactionSession (checked Revision + 1)"] --> Exec["ExecuteTopLevel (压入 CallDepth=1 活动帧)"]
    Exec --> Ops{"回调内操作"}
    Ops -->|"ReadBefore/ReadCurrent"| GuardR["GuardRead (线程+未关闭+栈顶帧+未毒化)"]
    Ops -->|"Write/CancelWork/Defer/RecordFact"| GuardM["GuardMutate (GuardRead + !Draft.IsRejected)"]
    Ops -->|"InvokeParticipant"| SubFrame["深度校验 -> 暂停父帧 -> 目标子帧共享 Draft -> 拒绝则 MarkRejected"]
    Ops -->|"TryCandidate (R02/R03)"| Cand["隔离返回类型 -> 深度+总次数预算 -> O(1) CreateChild -> 暂停父帧"]
    Cand --> CandDec{"子候选决策"}
    CandDec -->|"PoisonFault != null"| ThrowPoison["抛出并毒化顶层事务"]
    CandDec -->|"Rejected"| DropChild["丢弃子草稿 (OrderSequence 回滚, WorkId 永久作废)"]
    CandDec -->|"Accepted"| ValCand["ValidateDraft (Local: 仅局部校验器; Full: +全部最终约束)"]
    ValCand -->|"Valid"| Adopt["O(1) parent.AdoptChild + 物化隔离返回值"]
    ValCand -->|"Invalid"| DropChild

    Exec --> Fin["FinalizeRoot"]
    Fin --> F1["1. 检查 PoisonFault -> BudgetExhausted / Faulted"]
    F1 -->|"未毒化"| F2["2. 检查 _rootDraft.IsRejected -> Rejected"]
    F2 -->|"未拒绝"| F3["3. 重验 StatePrecondition -> Conflict"]
    F3 -->|"匹配"| F4["4. 运行全部全局最终约束 (Order, RegistrationIndex) -> Rejected (跳过 R06)"]
    F4 -->|"全通过"| F5["5. 若 WrittenSlots 非空: 求值 R06 规则并原子暂存同刻 Microstep+1 派生工作"]
    F5 -->|"未超预算/未异常"| F6["6. 分配 FactCoordinate (RuntimeId, PendingRevision, ordinal)"]
    F6 --> F7["7. 构造有序 WrittenStates + CommitRecord + CommitRoot -> Committed"]
    F7 --> Close["finally: CloseSession (_closed=true, _activeFrame=null)"]
```

**关键因果约束（Why）**：
1. **为何 R06 规则排在全局最终约束之后（FIX-01）**：避免规则观察到尚未通过最终约束的非法中间态，且在约束拒绝时不白白消耗 `WorkId` 发行序号。若 R06 规则抛异常或触发 `MaxDerivedWorkPerTransaction` / `MaxPendingWork`，整个事务原子回滚，绝不静默丢弃派生工作。
2. **为何 `InvokeParticipant` 正常拒绝立即 `MarkRejected`**：被调参与者可能在返回 `Reject` 之前已经向共享的 `callerFrame.Draft` 写入了局部状态；立即标记拒绝态可防止调用方忽略返回值继续写入（触发 `GuardMutate` 毒化）或直接返回 `Accept` 溜进提交（被 `FinalizeRoot` 第 2 步拦截）。需要可恢复试探必须使用 `TryCandidate` / `TryInvokeCandidate`。
3. **为何 `Defer` 惰性计算 `ComputeFollowUpMicrostep()`（FIX-07）**：若某工作项本身 `Microstep == long.MaxValue` 但不产生任何同刻后续工作（或仅安排未来时刻工作 `microstep = 0`），事务仍可正常提交；只有实际执行同刻 `Defer` 或 R06 同刻派生时才触发 `checked(BaseMicrostep + 1)` 溢出故障。
4. **为何满容量下“消费 1 项并派生 1 项”合法（FIX-02）**：`RuntimeStepExecutor.ExecuteActiveWork` 在构造 `TransactionSession` 前先在 `initialPendingWork` 中预移除当前执行项，并传入 `preConsumedWorkId: entry.Id`；若事务回滚，草稿丢弃，原工作仍完整保留在 `CommitRoot` 中。
5. **为何 `WorkId` 与 `OrderSequence` 分离（R01）**：`_serialIssuer.IssueNextSerial()` 位于草稿之外（由 `RuntimeStepExecutor` 维护），候选拒绝、外层候选回滚或顶层故障后永不回滚；`LastOrderSequence` 位于 `TransactionDraft` 中，拒绝时自动回滚，保证已提交工作的语义排序无空洞。

### 3.2 并发线程安全与毒化模型

- **单写者线程绑定**：`TransactionSession` 构造时记录 `_ownerThreadId = Environment.CurrentManagedThreadId`。所有活跃读写均校验 `CurrentManagedThreadId == _ownerThreadId`、`!_closed` 与 `ReferenceEquals(_activeFrame, frame)`。
- **跨线程逃逸毒化**：若回调将 `TransactionContext` 或 `TransactionValidationView` 泄漏给后台线程，后台线程触发 `GuardRead` / `Guard` 时通过 `Interlocked.CompareExchange(ref _poisonFault, fault, null)` 原子写入首个故障，确保写者线程即使未直接捕获该线程异常，在下一操作或 `FinalizeRoot` 第 1 步也必定中止并回滚。
- **外部不可变对象**：`CommitRoot`、`CommitRecord`、`CommittedFact`、`PendingWorkIndex`、`PendingWorkEntry`、`PendingWorkDescriptor`、`WorkFailureInfo` 一经构造完全不可变，可跨任意线程无锁共享。

### 3.3 帧挂起与回滚边界

- **帧挂起时机**：
  - `InvokeParticipant`：`_activeFrame = childFrame`，`finally` 恢复 `callerFrame`；
  - `TryCandidate`：`_activeFrame = childFrame`，`finally` 恢复 `parentFrame`；
  - `ExecuteQuery`：`_activeFrame = null`，`finally` 使 `ScopedReadOnlyStateView.Invalidate()` 并恢复 `frame`；
  - `ValidateDraft`：`_activeFrame = null`，`finally` 使 `TransactionValidationView.Invalidate()` 并恢复 `resumeFrame`；
  - `FinalizeRoot` R06 求值：`_activeFrame = null`，`finally` 使 `ruleView.Invalidate()`；整体 `finally` 调用 `CloseSession()`。
- **回滚粒度**：
  - 子候选正常拒绝/校验失败：丢弃 `childDraft`，父草稿的 `CurrentState`、`PendingWork`（含取消与新增）、`LastOrderSequence`、`WrittenSlots`、`ScheduledWorkIds`、`CancelledWorkIds`、`ConsumedWorkIds`、`StagedFacts`、`DerivedWorkCount` **全部零残留复原**；仅保留 `_totalCandidateAttempts` 与已消耗的 `WorkId.IssuanceSerial`。
  - 外层候选拒绝：连同已合并进外层的内层候选一并丢弃。
  - 顶层拒绝/冲突/毒化/预算超限/异常：不发布 `NextRoot`，由 `RuntimeStepExecutor` 依据 `CommandRejectionDisposition` 与结果类别决定终态拒绝结算或原子迁入阻塞集合。

### 3.4 时间与空间复杂度

设 $N$ 为待处理工作数（活跃 $N_a$、阻塞 $N_b$，$N = N_a + N_b$），$M$ 为已赋值状态槽位数，$W$ 为单事务显式写入槽位数，$C$ 为全局最终约束数，$F$ 为暂存事实数：

| 操作 | 时间复杂度 | 空间 / 分配特征 |
|---|---|---|
| `TransactionDraft.CreateChild()` / `AdoptChild()` | $O(1)$ | 常量字段拷贝，持久化集合结构共享 |
| `PendingWorkIndex.AddActive` / `TryRemoveActive` / `TryRemoveBlocked` | $O(\log N)$ | 同步更新哈希树（`ImmutableDictionary`）与有序 AVL 树（`ImmutableSortedDictionary`） |
| `PendingWorkIndex.MoveActiveToBlocked` | $O(\log N)$ | 活跃双表移除 + 阻塞双表插入（`TotalCount` 净增 0） |
| `PendingWorkIndex.UpdateBlockedFailure` | $O(\log N_b)$ | 仅更新 `_blockedById`（`OrderKey` 不变） |
| `PendingWorkIndex.TryPeekEarliestActive` / `TryPeekEarliestDueActive` | $O(\log N_a)$ | 仅沿 `_orderedActive` 最左链下降 1 步 + `_byId` 查找；**零全量排序** |
| `PendingWorkIndex.CollectDueOperationsAtEarliest(earliest)` | $O(\log N_a + K \log N_a)$（$K$ 为该最早时刻的活跃项数） | 仅扫描 `EffectiveAt == earliest` 前缀，遇 `> instant` 立即 `break`；仅命中时分配 `HashSet` 与 `Builder` |
| `PendingWorkIndex.GetActiveOrderedProjection` / `GetBlockedOrderedProjection` | $O(N_a)$ 遍历（每项 `_byId` 查找，严格最坏 $O(N_a \log N_a)$） | 与热路径分离的诊断投影 |
| `TransactionSession.Write` | $O(\log M + \log W)$（+ Codec 编解码/复制） | 持久化状态树与 `WrittenSlots` 路径复制 |
| `TransactionSession.CancelWork` | $O(\log N_a)$ | 活跃双表移除 + `ImmutableList` 追加 |
| `TransactionSession.FinalizeRoot` | $O(|P|\log M + \sum T_{\text{constraint}} + T_{\text{R06}} + D\log N + F + W)$ | $|P|$ 为前提数，$D$ 为 R06 派生工作数 |

---

## 4. 公开接口签名及返回 / 异常 / 拒绝 / 故障矩阵

### 4.1 `TransactionContext` 公开 API

> 强类型消息扩展方法（`Invoke`、`TryInvokeCandidate`、`Defer`、`RecordFact`、`QueryBefore`、`QueryCurrent`）定义在 `Avls.Kernel.Messaging.TransactionMessagingExtensions`，详见 [messaging_dev_doc.md](./messaging_dev_doc.md)。

| 方法签名 | 正常返回 | 幂等空操作 / 缺失 | 正常拒绝 | 异常与毒化语义（运行故障） |
|---|---|---|---|---|
| `T ReadBefore<T>(StateKey<T> key)` / `T ReadCurrent<T>(StateKey<T> key)` | 隔离后的状态值 | — | — | 帧失效/跨线程/已毒化/非法或跨实例键/类型不匹配/解码失败 → `InvalidOperationException`（**毒化**）；越权读 → `UnauthorizedAccessException`（**毒化**）；未赋值 → `KeyNotFoundException`（方法自身不直接调用 `Poison`，若未捕获由 `ExecuteTopLevel`/`TryCandidate` 毒化） |
| `bool TryReadBefore<T>(StateKey<T> key, out T value)` / `(... out Revision lastWriteRevision)` | `true` + 隔离值（+ 版本） | 未赋值返回 `false`（`default`, `Revision.Zero`） | — | 同上（**不抛** `KeyNotFoundException`）；`InvalidOperationException` / `UnauthorizedAccessException` 均**毒化** |
| `bool TryReadCurrent<T>(StateKey<T> key, out T value)` / `(... out Revision lastWriteRevision)` | `true` + 隔离值（+ 版本） | 未赋值返回 `false` | — | 同上；若本次草稿已写，版本为 `PendingRevision` |
| `Revision GetBeforeRevision<T>(StateKey<T> key)` / `GetCurrentRevision<T>(StateKey<T> key)` | 最后写入版本（零解码） | — | — | 同 `ReadBefore`/`ReadCurrent`；未赋值抛 `KeyNotFoundException` |
| `void Write<T>(StateKey<T> key, T value)` | 写入当前私有草稿并记入 `WrittenSlots`（含同值写） | — | — | **任意异常均毒化**：跨 `OwnerId` 写 → `UnauthorizedAccessException`；未允许 `null` → `ArgumentNullException`；帧失效/跨线程/草稿已拒绝/已毒化/非法键/编码失败 → `InvalidOperationException` |
| `bool CancelWork(WorkId workId)` | 活跃且为当前参与者发行：移除并返回 `true` | 有效同实例 `workId` 不在活跃索引（来自被拒候选/已消费/已取消/已阻塞）：返回 `false`（**不毒化**） | — | `default` 或跨实例 `workId` / 帧失效 / 草稿已拒绝 → `InvalidOperationException`（**毒化**）；非当前参与者发行（他人/外部/R06 规则）→ `UnauthorizedAccessException`（**毒化**） |
| `CandidateResult<TResult> TryCandidate<TResult>(CandidateValidationMode mode, Func<TransactionContext, ParticipantResult<TResult>> action, IValueCodec<TResult>? resultCodec = null, LocalCandidateValidator? localValidator = null)` | 合并至直接父草稿，返回 `IsAccepted == true` + 隔离 `Value` | — | `action` 返回 `Reject`、子草稿被直接 `Invoke` 拒绝或校验未通过 → 丢弃子草稿，返回 `IsRejected == true` + `Rejection`（**不毒化**） | `action == null` → `ArgumentNullException`（前置校验在 `GuardMutate` 前）；超深度/总尝试次数 → `TransactionBudgetExceededException`（**毒化**，`BudgetExhausted`）；`TResult` 未隔离/返回 `null`/帧失效/子回调异常/毒化传染 → `InvalidOperationException` / `ArgumentNullException` / 原异常（**毒化**） |
| `CandidateResult TryCandidate(CandidateValidationMode mode, Func<TransactionContext, ParticipantResult> action, LocalCandidateValidator? localValidator = null)` | 包装为 `Unit` 版本，合并返回 `IsAccepted == true` | — | 丢弃子草稿，返回 `IsRejected == true` + `Rejection` | 同上 |

### 4.2 `TransactionValidationView` 与 `CommittedFact` 公开 API

| 类型与签名 | 正常返回 | 幂等 / 不匹配返回 | 异常与失效语义 |
|---|---|---|---|
| `TransactionValidationView.Before` / `Current` / `WrittenStates` | 只读视图 / 按槽位升序键列表 | 无副作用 | 回调返回后已失效或跨线程访问 → 触发 `onViolation`（活跃会话被毒化）并抛 `InvalidOperationException` |
| `bool TransactionValidationView.WasWritten<T>(StateKey<T> key)` | 显式写过（含同值写）返回 `true` | 未写返回 `false` | 视图失效/跨线程/`default` 或跨实例键 → `InvalidOperationException` |
| `T CommittedFact.ReadPayload<T>()` | 隔离后的载荷副本（Codec 每次新解码） | — | `typeof(T) != PayloadType` 或 Codec 解码失败 → `InvalidOperationException` |
| `bool CommittedFact.TryReadPayload<T>(out T payload)` | 类型匹配返回 `true` + 隔离载荷 | 类型不匹配返回 `false`（`default`） | 仅当类型匹配但 Codec 解码损坏时抛 `InvalidOperationException` |

### 4.3 公开委托签名

- `public delegate ValidationResult FinalConstraintHandler(TransactionValidationView view);`
- `public delegate ValidationResult LocalCandidateValidator(TransactionValidationView view);`

---

## 5. 语义失明与层级依赖自检

| 检查项 | 预期契约 | 实际源码路径与核验证据 |
|---|---|---|
| **层级依赖 DAG（零循环依赖）** | 仅允许引用 `Avls.Kernel.Primitives` 与 `Avls.Kernel.State`；**零引用** `Messaging`、`Scheduling`、`Runtime` | 全目录 8 个 `.cs` 文件实际 `using` 仅含：`System.Collections.Immutable`、`System.Globalization`、`System.Runtime.CompilerServices`、`Avls.Kernel.Primitives`、`Avls.Kernel.State`。跨模块协作完全通过 `TransactionDraft.cs` 中的窄内部接口 `ITransactionDispatcher`、`IWorkSerialIssuer` 与值类型 `OperationToken`、`DerivedWorkSpec` 倒置注入 |
| **零可变静态状态** | 不得存在可变静态字段或全局事务上下文（如 `AsyncLocal` / `ThreadStatic`） | 全目录仅 1 个静态字段：`PendingWorkIndex.Empty`（`internal static readonly PendingWorkIndex`，`PendingWorkIndex.cs:268`，四张内部表均为 `.Empty` 不可变集合） |
| **时间与纯度红线** | 零墙钟、零随机 ID（否决 `Guid.NewGuid()` 作为 `WorkId`）、零 I/O/网络 | `WorkId` 仅使用单调 `IssuanceSerial`；逻辑时间全部显式传入 `LogicalInstant` |
| **语义失明** | 不含任何领域概念、特殊事件名、人生模块名或旧架构符号 | `TransactionSession`、`PendingWorkIndex`、`CommitRecord` 仅操作泛型槽位索引、不透明 `OperationToken`、`WorkId` 与已冻结 `object?` 载荷 |
| **静态守护测试** | 源码词法 + 反射双校验 | `ArchitectureBoundaryTests.SourceFiles_FollowStrictAcyclicNamespaceDependencyDag`、`CompiledAssemblyTypes_FollowStrictAcyclicNamespaceDependencyDag`、`ProductionKernelSources_ContainZeroForbiddenSemanticOrImpureTokens`、`KernelAssembly_HasZeroMutableStaticFields` |

---

## 6. 最小可编译接入示例

以下示例严格通过 `RuntimeBuilder` 与 `KernelRuntime` 公开 API 演示跨所有者联合事务、嵌套候选（R02）、`Local` vs `Full` 约束分离（R03）、强类型返回（R04）、防 ABA `WorkId`（R01）与 `CommitRecord` / `CommitHistoryPage`（R10）：

```csharp
using Avls.Kernel.Messaging;
using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Examples;

/// <summary>
/// 演示 <c>Avls.Kernel.Transactions</c> 嵌套候选、Local/Full 约束分离、防 ABA WorkId 与提交记录交接的最小示例。
/// </summary>
public static class TransactionsMinimalExample
{
    private readonly record struct AllocationPlan(int Allocated, WorkId TimerId);

    /// <summary>
    /// 运行三参与者联合事务并核验回滚、防 ABA 与提交历史不变量。
    /// </summary>
    public static void Run()
    {
        var ns = new NamespaceId("demo.tx");
        var options = new RuntimeOptions
        {
            MaxParticipantCallDepth = 8,
            MaxCandidateDepth = 4,
            MaxCandidateAttemptsPerTransaction = 16,
            MaxPendingWork = 64,
            CommitHistoryCapacity = 32,
        };
        var builder = new RuntimeBuilder(options);

        var coord = builder.RegisterParticipant(ns, new SymbolName("coord"));
        var alloc = builder.RegisterParticipant(ns, new SymbolName("alloc"));
        var reconcile = builder.RegisterParticipant(ns, new SymbolName("reconcile"));

        var ownCoord = builder.RegisterOwner(ns, new SymbolName("coord_state"), coord);
        var ownAlloc = builder.RegisterOwner(ns, new SymbolName("alloc_state"), alloc);
        var ownRec = builder.RegisterOwner(ns, new SymbolName("rec_state"), reconcile);

        var capacity = builder.RegisterDirectState(ownCoord, new SymbolName("capacity"), 100);
        var reserved = builder.RegisterDirectState(ownAlloc, new SymbolName("reserved"), 40);
        var held = builder.RegisterDirectState(ownRec, new SymbolName("held"), 40);

        // 全局最终约束：reserved + held <= capacity（顶层提交与 Full 候选无条件校验）。
        builder.RegisterFinalConstraint(
            new SymbolName("budget_cap"),
            view => view.Current.Read(reserved) + view.Current.Read(held) <= view.Current.Read(capacity)
                ? ValidationResult.Valid
                : ValidationResult.Reject("budget.exceeded", "Reserved + Held exceeds capacity."));

        var timerCmd = builder.RegisterCommand<string>(
            ns,
            new SymbolName("timer"),
            alloc,
            (_, _) => CommandResult.Accept(),
            allowExternalSubmission: false,
            allowedDeferredCallers: [alloc]);

        var doneFact = builder.RegisterFact<string>(ns, new SymbolName("rebalanced"), coord);

        WorkId burnedTimerId = default;

        // Allocator 内部先试探一个被拒候选（消耗一个 WorkId），再在成功候选内返回强类型 AllocationPlan。
        var shrinkAllocOp = builder.RegisterParticipantOperation<int, AllocationPlan>(
            ns,
            new SymbolName("shrink_alloc"),
            alloc,
            (ctx, targetReserved) =>
            {
                var failedTry = ctx.TryCandidate(
                    CandidateValidationMode.Local,
                    bad =>
                    {
                        bad.Write(reserved, 999);
                        burnedTimerId = bad.Defer(timerCmd, "burned", new LogicalInstant(50));
                        return ParticipantResult.Reject("alloc.try_rejected", "Discard draft plan.");
                    });
                if (!failedTry.IsRejected)
                {
                    return ParticipantResult<AllocationPlan>.Reject("alloc.unexpected", "Expected rejection.");
                }

                var goodTry = ctx.TryCandidate<AllocationPlan>(
                    CandidateValidationMode.Local,
                    good =>
                    {
                        good.Write(reserved, targetReserved);
                        var activeTimer = good.Defer(timerCmd, "active", new LogicalInstant(100));
                        return ParticipantResult<AllocationPlan>.Accept(new AllocationPlan(targetReserved, activeTimer));
                    },
                    localValidator: v => v.Current.Read(reserved) >= 0
                        ? ValidationResult.Valid
                        : ValidationResult.Reject("alloc.negative", "Reserved must be non-negative."));

                return goodTry.IsAccepted
                    ? ParticipantResult<AllocationPlan>.Accept(goodTry.Value)
                    : ParticipantResult<AllocationPlan>.Reject(goodTry.Rejection!.Value);
            },
            allowedCallers: [coord]);

        var shrinkHeldOp = builder.RegisterParticipantOperation<int, Unit>(
            ns,
            new SymbolName("shrink_held"),
            reconcile,
            (ctx, targetHeld) =>
            {
                ctx.Write(held, targetHeld);
                return ParticipantResult<Unit>.Accept(Unit.Value);
            },
            allowedCallers: [coord]);

        var checkCancelBurnedOp = builder.RegisterParticipantOperation<WorkId, bool>(
            ns,
            new SymbolName("cancel_stale"),
            alloc,
            (ctx, staleId) => ParticipantResult<bool>.Accept(ctx.CancelWork(staleId)),
            allowedCallers: [coord]);

        WorkId activeTimerId = default;
        var shrinkCmd = builder.RegisterCommand<int>(
            ns,
            new SymbolName("shrink_capacity"),
            coord,
            (ctx, newCap) =>
            {
                // 容量降至 50（此时 reserved=40, held=40，中间态 80 > 50）。
                ctx.Write(capacity, newCap);

                // Full 模式试探：25 + 40 = 65 > 50，被全局最终约束立即拒绝并回滚。
                var fullTry = ctx.TryInvokeCandidate(shrinkAllocOp, 25, CandidateValidationMode.Full);
                if (!fullTry.IsRejected)
                {
                    return CommandResult.RejectAndSettle("tx.expected_full_reject", "Full mode should reject intermediate state.");
                }

                // Local 模式试探：允许合法中间态 25 + 40 = 65 暂存合并。
                var localTry = ctx.TryInvokeCandidate(shrinkAllocOp, 25, CandidateValidationMode.Local);
                if (!localTry.IsAccepted)
                {
                    return CommandResult.RejectAndSettle(localTry.Rejection!.Value);
                }

                activeTimerId = localTry.Value.TimerId;

                // R01 防 ABA：使用被拒候选逃逸的 burnedTimerId 尝试取消必须返回 false，不误伤 activeTimerId。
                var cancelledBurned = ctx.Invoke(checkCancelBurnedOp, burnedTimerId);
                if (!cancelledBurned.IsAccepted || cancelledBurned.Value)
                {
                    return CommandResult.RejectAndSettle("tx.aba_violation", "Burned WorkId must not cancel active work.");
                }

                // Reconciler 将 held 降至 25，顶层总和 25 + 25 = 50 <= 50，通过最终约束。
                var rec = ctx.Invoke(shrinkHeldOp, 25);
                if (!rec.IsAccepted)
                {
                    return CommandResult.RejectAndSettle(rec.Rejection!.Value);
                }

                ctx.RecordFact(doneFact, "cap=50,reserved=25,held=25");
                return CommandResult.Accept();
            },
            defaultRejectionDisposition: CommandRejectionDisposition.SettleAndConsume);

        using var runtime = builder.Build();
        var snap0 = runtime.GetSnapshot();
        var pre = new StatePrecondition(capacity.Id, snap0.GetLastWriteRevision(capacity));

        var adm = runtime.SubmitCommand(shrinkCmd, 50, preconditions: [pre]);
        var adv = runtime.AdvanceTo(LogicalInstant.Zero);
        var history = runtime.ReadCommitHistory(new Revision(1));

        if (!adm.IsAdmitted
            || adv.Status != AdvanceStatus.Completed
            || adv.Commits.Length != 1
            || adv.Commits[0].Kind != CommitKind.WorkExecution
            || adv.Commits[0].Facts.Length != 1
            || activeTimerId.IssuanceSerial <= burnedTimerId.IssuanceSerial
            || history.HasGap
            || history.Records.Length != 2)
        {
            throw new InvalidOperationException("Transaction example assertion failed.");
        }
    }
}
```

---

## 7. 单元 / 集成 / 反例测试覆盖矩阵

> **执行状态说明**：以下列出仓库中实际通过主控统一构建与测试的测试类与测试方法名（`Avls.sln` Release `-warnaserror` 0 警告 0 错误，全量 `364/364` 通过，§6 最小示例零警告编译通过；最终 HEAD SHA 与完整日志见 [`layer1_execution_report.md`](./layer1_execution_report.md)）。

### 7.1 `PendingWorkIndexTests`（`tests/Avls.Kernel.Tests/Transactions/PendingWorkIndexTests.cs`，共 5 个测试：4 Fact + 1 Theory）

| 测试方法名 | 源码行 | 类型 | 关联编号 | 检验内容与证据要点 |
|---|---|---|---|---|
| `EmptyIndex_HasZeroCountsAndPassesConsistency` | L25 | Fact | R08 / G08 | 空索引计数、窥视、到期收集、诊断投影与 `VerifyConsistency` |
| `PersistentMutations_LeavePreviousIndexInstancesUnchanged` | L44 | Fact | R08 / G08 | 新增、阻塞迁移、阻塞失败更新、活跃/阻塞移除及缺失移除返回自身引用；全部历史快照 `v0..v6` 完好 |
| `DuplicateWorkIdOrOrderKey_AndInvalidStateTransitions_AreRejectedCleanly` | L118 | Fact | R08 / G08 | 活跃/阻塞重复 `WorkId`、重复 `WorkOrderKey`、非法状态迁移及 `WorkOrderKey` 负/零参数拒绝 |
| `CollectDueOperationsAtEarliest_ReturnsExactDistinctOrderedOperations` | L157 | Fact | R08 / G08 | 精确收集目标时刻去重活跃操作令牌（按首次 `(Microstep, OrderSequence)` 序），排除早/晚及阻塞项 |
| `RandomSeedOracle_MatchesSortedListAcrossInterleavedOperations` | L202 | Theory | R08 / G08 | 规模 `1 / 64 / 256 / 1024`，固定种子 `new Random(42 + initialCount)` 交错增删阻塞更新，逐项匹配排序预言机 |

### 7.2 `TransactionSessionSpikeTests`（`tests/Avls.Kernel.Tests/Transactions/TransactionSessionSpikeTests.cs`，共 30 个测试：28 Fact + 2 Theory）

| 测试方法名 | 源码行 | 类型 | 关联编号 | 检验内容与证据要点 |
|---|---|---|---|---|
| `Sp01_CrossOwnerInvocation_SharesCurrentPreservesBeforeAndRestoresCaller` | L323 | Fact | SP01 / F01 / F05 | A 同步调 B 共享 `Current`、`Before` 不变、返回恢复调用方帧并原子提交 |
| `Sp01_ChildInvocationThrowing_RestoresCallerFrameAndPoisonsSession` | L387 | Fact | SP01 / F05 | 子参与者抛异常后恢复父帧并毒化会话，捕获后亦不可读写提交 |
| `Sp01_CrossOwnerDirectWrite_ThrowsUnauthorizedAndPoisonsEvenWhenCaught` | L430 | Fact | SP01 / F01 | 跨 `OwnerId` 写抛 `UnauthorizedAccessException` 并毒化，捕获返回 `Accept` 仍 `Faulted` |
| `Sp02_NestedCandidates_InnerRejectThenInnerAccept_MergesOnlyAcceptedInner` | L470 | Fact | SP02 / R02 / G02 | 嵌套候选：内层 1 失败（写/延迟/取消/事实/排序全回滚），内层 2 成功合并且 `OrderSequence` 无空洞 |
| `Sp02_OuterCandidateReject_RollsBackAcceptedInnerCandidateCompletely` | L591 | Fact | SP02 / R02 / G02 | 外层候选拒绝级联回滚已合并的内层候选全部变更 |
| `TryCandidate_EnforcesReturnValueIsolation` | L687 | Fact | R04 / R07 | 无 codec 返回 `List<string>` 拒绝并毒化；带 `JsonValueCodec` 返回值隔离 |
| `G02_MaxCandidateDepthExceeded_ThrowsBudgetExceptionAndPoisonsSession` | L737 | Fact | R02 / G02 | 超 `MaxCandidateDepth` 抛 `TransactionBudgetExceededException` 并返回 `BudgetExhausted` |
| `G02_MaxCandidateAttempts_CountsAcrossRejectedDepthOneCandidates` | L786 | Fact | R02 / G02 | 1 层深度连续被拒候选仍累计 `MaxCandidateAttemptsPerTransaction` |
| `G02_CapturedParentContextDuringChildCandidate_ThrowsAndPoisons` | L835 | Theory | R02 / G02 | 子候选活跃期间使用捕获的父上下文读/写均抛 `InvalidOperationException` 并毒化 |
| `G02_CapturedContextDuringChildInvocationValidatorOrQuery_ThrowsAndPoisons` | L879 | Fact | F05 / G02 | 子参与者调用、局部校验器、最终约束、事务内查询期间访问父上下文均毒化 |
| `G02_ExpiredContextAfterCandidateOrSessionEnds_ThrowsInvalidOperationException` | L994 | Fact | F05 / G02 | 会话或子候选结束后访问过期 `TransactionContext` 抛 `InvalidOperationException` |
| `G02_CrossThreadContextAccess_ThrowsAndPoisonsSession` | L1050 | Theory | F05 / G02 | 跨托管线程访问 `TransactionContext` 立即抛异常并原子毒化会话 |
| `G02_DirectRejectedInvoke_MarksDraftRejectedAndPreventsCommit` | L1098 | Fact | F03 / G02 | 直接 `Invoke` 拒绝立即置 `Draft.IsRejected`，再写毒化、忽略返回仍无法提交 |
| `R01_RejectedCandidateWorkId_CannotCancelSubsequentWorkAndLeavesNoOrderSequenceGap` | L1205 | Fact | R01 / G01 | 被拒候选 `timerA` 不可复用且 `CancelWork(timerA)` 返回 `false`，`timerB` 得 `OrderSequence == 1` |
| `R01_OuterCandidateRejection_InvalidatesWorkIdIssuedByAcceptedInnerCandidate` | L1255 | Fact | R01 / G01 | 外层拒绝使已接受内层返回的 `WorkId` 永久失效 |
| `R01_FaultedTopLevelWorkId_CannotCancelRetryWork` | L1306 | Fact | R01 / G01 | 顶层故障事务逃逸 `WorkId` 无法误取消重试事务安排的新工作 |
| `R01_CancelWork_EnforcesIssuerOwnershipAndRejectsDefaultOrForeignWorkIds` | L1352 | Fact | R01 / G01 | 越权取消他人/外部/规则工作抛 `UnauthorizedAccessException` 并毒化；取消阻塞项返回 `false`；`default`/跨实例抛 `InvalidOperationException` 并毒化 |
| `Sp04_LocalCandidateAllowsTemporaryGlobalViolationThenCommitsWhenRebalanced` | L1477 | Fact | SP04 / R03 / G03 | `Local` 候选允许中间态 `65 > 50` 合并，经 C 补平至 `50 <= 50` 后原子提交 |
| `Sp04_FullCandidateRejectsTemporaryGlobalViolationAndAllowsFallback` | L1537 | Fact | SP04 / R03 / G03 | `Full` 候选立即拒绝 `65 > 50` 中间态并允许回退合法方案 |
| `Sp04_UnrebalancedLocalMerge_RejectedAtFinalizeRootAndSkipsStateChangeRules` | L1596 | Fact | SP04 / R03 / G03 / FIX-01 | 未补平的 `Local` 合并在 `FinalizeRoot` 被拒并跳过 R06 规则求值 |
| `InitialStateConstraintViolation_ThrowsAndLocalValidatorShortCircuitsFullValidation` | L1642 | Fact | R03 / F04 | 局部校验拒绝短路全局约束；多约束按序执行；初态违规 `ValidateInitialState` 抛异常 |
| `EscapedTransactionValidationView_ThrowsAfterValidatorReturnsAndPoisonsLiveSession` | L1725 | Fact | R03 / F04 / G03 | 逃逸 `TransactionValidationView` 及 `Before`/`Current` 视图返回后失效并毒化活跃会话 |
| `StatePrecondition_SucceedsWhenUnrelatedOwnerChangedAndConflictsOnMismatch` | L1815 | Fact | F13 | 无关所有者变更不误冲突；版本不匹配或缺失返回 `Conflict`；跨实例前提键触发故障 |
| `RevisionAtMaxValue_ThrowsOverflowExceptionOnSessionCreation` | L1899 | Fact | §10.1 | `Revision == long.MaxValue` 构造会话即 `checked` 抛 `OverflowException` |
| `WorkSerialAndOrderSequenceAtMaxValue_CommitWithoutDeferAndOverflowOnDefer` | L1910 | Fact | §10.1 | `IssuanceSerial` / `OrderSequence` 达 `long.MaxValue` 无派生可提交，派生即溢出回滚 |
| `BaseMicrostepAtMaxValue_SucceedsWithoutSameInstantDeferAndOverflowsOnSameInstantDefer` | L1965 | Fact | FIX-07 / §10.1 | `BaseMicrostep == long.MaxValue` 仅安排未来工作可提交，同刻 `Defer`/R06 派生溢出；过去时刻被拒 |
| `Budget_MaxParticipantCallDepthExceeded_ReturnsBudgetExhausted` | L2040 | Fact | F05 / F07 | 超 `MaxParticipantCallDepth` 返回 `BudgetExhausted` |
| `Budget_MaxDerivedWorkPerTransactionExceeded_ReturnsBudgetExhausted` | L2079 | Fact | F06 / F07 | 直接 `Defer` 与 R06 派生超上限均返回 `BudgetExhausted`；被拒候选派生计数正确回滚 |
| `Budget_MaxFactsPerTransactionExceeded_AndCommittedFactPayloadIsolation` | L2144 | Fact | R10 / G10 | 超 `MaxFactsPerTransaction` 返回 `BudgetExhausted`；`CommittedFact` Codec 载荷读取隔离 |
| `Budget_MaxPendingWorkIncludesBlockedItems_AndReturnsBudgetExhausted` | L2204 | Fact | FIX-02 / F16 | `MaxPendingWork` 统一计入 `ActiveCount + BlockedCount` |

### 7.3 跨模块集成与场景验证交叉引用

| 测试类 | 测试方法名 | 源码行 | 关联编号 | 验证侧重点 |
|---|---|---|---|---|
| `ArchitectureBoundaryTests` | `SourceFiles_FollowStrictAcyclicNamespaceDependencyDag` / `CompiledAssemblyTypes_FollowStrictAcyclicNamespaceDependencyDag` | L77 / L125 | F15 | `Transactions` 零引用 `Messaging`/`Scheduling`/`Runtime` |
| `NestedCollaborationAndOutboxTests` | `NestedCollaboration_FullCandidateOnIntermediateState_IsRejected` | L566 | R03 / G03 | 端到端中间态 `Full` 模式拒绝 |
| `NestedCollaborationAndOutboxTests` | `NestedCollaboration_OuterCandidateRejection_CascadesRollbackAndInvalidatesAllWorkIds` | L594 | R01 / R02 / G01 / G02 | 端到端外层拒绝级联回滚与 `WorkId` 作废 |
| `NestedCollaborationAndOutboxTests` | `NestedCollaboration_LocalOuterCandidateWithReconcilerAndAuditRule_CommitsCleanly` | L655 | G01–G05 | `Local` 嵌套试探 + 补平 + R06 合并 + `CancelWork` 防 ABA 完整链路 |
| `NestedCollaborationAndOutboxTests` | `OutboxExtension_AtomicReliableRecordsAcrossUnpolledCommitsCapacityAndAck` / `OutboxExtension_SlowExternalReader_DoesNotBlockSingleWriterCommits` | L749 / L822 | R10 / G10 | 事务内可靠发件箱与非阻塞慢读者 |
| `MultiScaleAndLoadVerificationTests` | `HighDensityPendingWorkScale_MatchesSortedOracleAcrossScales_R08` | L448 | R08 / G08 | 端到端 `1/64/256/1024` 高密度待处理队列与预言机对照 |
| `RuntimeLifecycleAndConcurrencyTests` | `CommitRecord_UniformAcrossAllEightKinds_WithMonotonicFactsAndBatchCompleteness` | L1382 | R10 / G10 | 全部 8 类 `CommitKind` 提交记录一致性 |
| `RuntimeLifecycleAndConcurrencyTests` | `ExtremeSequenceSeeds_FailCleanlyWithoutWrapOrRootCorruption` | L1555 | FIX-04 / §10.1 | 版本/发行/排序极值种子溢出保护 |

---

## 8. 版本演进记录

| 日期 | 分支 / 提交基线 | 变化原因 | 影响范围 | 相对 L1 R1 的迁移与兼容说明 |
|---|---|---|---|---|
| `2026-12-05` | 分支 `kernel-redesign/layer1-r2` · 起点基线 `ec68cdc`（含前置 L0 收口 `a354b37`） | 执行 Layer 1 第二轮独立重开发（`D2-L1-R2`），修复 R01 ABA 漏洞并落地 R02/R03/R04/R08/R10、ADR-02 无环解耦及 FIX-01/02/07 | `src/Avls.Kernel/Transactions/` 全部 8 个文件与 `PendingWorkIndexTests.cs`、`TransactionSessionSpikeTests.cs` | 1. **R01 修复**：废除 L1 R1（`17724e12:TransactionSession.cs` L325–340）直接用草稿 `Sequence + 1` 构造 `WorkId` 的实现，彻底拆分草稿外单调 `WorkId.IssuanceSerial` 与草稿内可回滚 `WorkOrderKey.OrderSequence`。<br>2. **R02 / R03**：一级黑盒候选升级为有界可嵌套 `TryCandidate`，分离 `CandidateValidationMode.Local` 与 `Full`，新增独立预算 `MaxCandidateDepth` 与 `MaxCandidateAttemptsPerTransaction`。<br>3. **R04**：参与者结果由 `bool`/无返回升级为 `ParticipantResult` / `ParticipantResult<TResult>` 与 `RejectionReason`；直接 `Invoke` 拒绝立即 `MarkRejected` 防止脏草稿漏提交。<br>4. **R08**：以双表持久化有序索引 `PendingWorkIndex` 替代每次全量枚举排序，并将阻塞项计入 `TotalCount <= MaxPendingWork`。<br>5. **ADR-02 解耦**：`Transactions` 移除对 `MessageRouter` 的直接依赖，强类型消息扩展迁至 `Avls.Kernel.Messaging.TransactionMessagingExtensions`，调用方需引入 `using Avls.Kernel.Messaging;`。<br>6. **FIX-01 / FIX-07**：固定 R06 规则在全局最终约束之后求值；`Microstep + 1` 改为同刻派生时惰性 `checked` 计算。<br>7. **R10**：新增 `CommitRecord`（8 类 `CommitKind`）与 `FactCoordinate(RuntimeId, Revision, Ordinal)` 统一交接契约。 |
