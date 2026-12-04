# AVLS Kernel · Layer 1（Runtime Foundation）规格说明

- **版本**：R2（`D2-L1-R2`，分支 `kernel-redesign/layer1-r2`）
- **基线**：`kernel-redesign/layer0@ec68cdc71b9e8bde583e106a5e995133041b5613`（Layer 0 原语冻结未改）
- **程序集**：`Avls.Kernel`（单一生产程序集，零项目引用，零第三方 NuGet 依赖，仅依赖 `.NET 9 BCL`）
- **技术约束**：`net9.0` · `Nullable=enable` · `TreatWarningsAsErrors=true` · `GenerateDocumentationFile=true`
- **参考依据**：[`kernel_architecture_baseline.md`](./kernel_architecture_baseline.md)、[`kernel_architecture_addendum_l1_r2.md`](./kernel_architecture_addendum_l1_r2.md)、[`layer1_development_guide.md`](../dev/layer1_development_guide.md)（v0.2）

> 本文档描述本轮实际实现的 Layer 1 公共契约、模块依赖边界、隔离/授权/事务/调度/并发语义与最小接入方式。各模块内部细节请见对应活体开发手册 `docs/dev/<module>_dev_doc.md`；架构选型与对 v0.2 指导的修正记录请见 [`layer1_decisions.md`](./layer1_decisions.md)。

---

## 1. 模块划分与严格无环依赖图

```mermaid
flowchart TD
    L0["Layer 0: Avls.Kernel.Primitives<br/>(LogicalInstant, NamespaceId, Revision, SymbolName)"]
    ST["Avls.Kernel.State<br/>身份句柄 / 双路径隔离 / 持久化存储 / 快照"]
    TX["Avls.Kernel.Transactions<br/>草稿 / 嵌套候选 / 约束视图 / WorkId / 有序工作索引 / CommitRoot"]
    MS["Avls.Kernel.Messaging<br/>五类消息键 / 路由器 / R06 状态变化规则 / 扩展方法"]
    SC["Avls.Kernel.Scheduling<br/>LogicalInterval / 边界源 / 触发器 / 采样网格 / BoundaryPlanner"]
    RT["Avls.Kernel.Runtime<br/>RuntimeBuilder / KernelRuntime / IngressCoordinator / StepExecutor / HistoryBuffer"]

    ST --> L0
    TX --> ST
    TX --> L0
    MS --> TX
    MS --> ST
    MS --> L0
    SC --> TX
    SC --> ST
    SC --> L0
    RT --> MS
    RT --> SC
    RT --> TX
    RT --> ST
    RT --> L0
```

关键边界约束：
- `Primitives`（L0）保持 5 个 `.cs` 文件逐字节冻结，零上层依赖。
- `Transactions` 零引用 `Messaging`、`Scheduling`、`Runtime`；通过窄内部接口 `ITransactionDispatcher`、`IWorkSerialIssuer` 与不可变令牌 `OperationToken` 解耦。
- `Messaging` 与 `Scheduling` 彼此零依赖。
- `Avls.Kernel` 零 L2/L3/Life Core/旧 M1 引用，零墙钟/随机数/文件/网络依赖，零可变静态字段。

---

## 2. 唯一权威提交根与不变量

逻辑上，单个 `KernelRuntime` 实例仅维护一份不可变提交根引用 `CommitRoot`：

```text
R = (Scope, Now, Revision, CurrentMicrostep, SameInstantWorkCount,
     LastOrderSequence, StateStore, PendingWorkIndex, LatestFacts, LastCommit)
```

- **单一写者发布**：所有能修改权威状态的入口（外部命令接纳、到期工作执行、终态拒绝结算、故障阻塞、人工处置、外部取消、正时长边界推进、阻塞期人工修复）均经由 `IngressCoordinator` 串行获取唯一写者权，并仅通过 `KernelRuntime.PublishRoot` 以 `Volatile.Write` 原子替换 `_currentRoot`。
- **无锁并发快照**：`GetSnapshot()` 与 `ExecuteQuery()` 通过 `Volatile.Read` 读取不可变 `CommitRoot`，外部读者永远只能观察到完整旧根或完整新根（不变量 I04）。
- **版本规则**：
  - 初始 `Revision = 0`（内部测试种子仅通过 `InternalsVisibleTo("Avls.Kernel.Tests")` 暴露用于极值溢出验证）。
  - 每次成功发布权威根变更（含接纳、消费工作、终态拒绝结算、阻塞迁入、处置、取消、正时长推进）使 `Revision` 严格 `checked(+1)`。
  - 纯查询、`GetSnapshot`、`GetDiagnostics`、`ReadCommitHistory`、未接纳请求、无命中取消、失败边界事务与无到期工作的 `AdvanceTo(Now)` 不递增 `Revision`。
  - 当 `Revision == long.MaxValue` 无法递增时，保留现有 `CommitRoot` 完好无损并转为 `RuntimeStatus.Faulted`，绝不回绕。

---

## 3. 五模块公开契约总览

### 3.1 `Avls.Kernel.State`

| 公开类型 | 角色 | 核心契约 |
|---|---|---|
| `RuntimeId` | 运行实例诊断/重放标识 | 包装非空 `Guid`；`default.IsValid == false` |
| `OwnerId` | 状态所有者能力句柄 | 内部构造、绑定私有 `RuntimeScopeToken` 引用与唯一正 `Token`；允许同 `NamespaceId`/`SymbolName` 多实例不互相覆盖；严格“一所有者一权威写者” |
| `ParticipantId` | 可执行参与者身份句柄 | 事务帧、授权调用、事实签发与取消权限主体；单个参与者可独占拥有 0/1/N 个 `OwnerId` |
| `ValueStorageMode` | 隔离路径枚举 | `Direct`（直接值）/ `Codec`（独占字节编解码） |
| `IValueCodec<T>` | 可信纯编解码契约 | `Encode(T) -> byte[]`（内核防御性复制）、`Decode(ReadOnlySpan<byte>) -> T`（每次物化独立实例） |
| `JsonValueCodec<T>` | JSON 隔离编解码器 | 基于只读 `JsonSerializerOptions` 副本的 UTF-8 JSON 往返隔离 |
| `DelegateValueCodec<T>` | 自定义委托编解码器 | 封装纯 `encode`/`decode` 委托并防御性复制字节数组 |
| `DirectValueSafety` | 保守深度不可变静态图证明 | `TryVerifyDeeplyImmutable` / `EnsureDeeplyImmutable`；零静态可变缓存；明确拒绝非 `readonly` 结构体、含可变字段结构体、`LayoutKind.Explicit`、非 `sealed` 类、数组、委托、接口、`object`、`nint`/`nuint`、`ImmutableDictionary`/`ImmutableList`；仅在元素 `T` 通过证明时放行 `ImmutableArray<T>` |
| `StateKey<T>` / `StateKeyId` | 强类型 / 非泛型状态槽位键 | 绑定 `RuntimeScopeToken` 与稠密槽位索引；默认 `allowNull: false`；`TryRead` 区分未赋值与合法 `null` |
| `StatePrecondition` | 局部状态版本前提 | `(StateKeyId Key, Revision ExpectedRevision)`，用于避免无关所有者变更导致全局版本误冲突 |
| `IReadOnlyStateView` / `StateSnapshot` | 只读状态视图与外部不可变快照 | 显式写入（含同值写入）更新槽位 `LastWriteRevision`；`GetLastWriteRevision` 零解码开销 |

### 3.2 `Avls.Kernel.Transactions`

| 公开类型 | 角色 | 核心契约 |
|---|---|---|
| `WorkId` | 防 ABA 工作身份（R01） | `(RuntimeScopeToken, IssuanceSerial)`；`IssuanceSerial` 在单写者内 `checked` 单调递增，候选拒绝、外层回滚与顶层故障后**永不复用**；不授予权限，不参与执行排序 |
| `WorkOrderKey` | 确定性逻辑排序键（R01 / I09） | `(EffectiveAt, Microstep, OrderSequence)`；`OrderSequence` 存于草稿内，候选拒绝时回滚，不产生语义排序空洞 |
| `OperationToken` | 窄操作身份令牌 | 在 `Transactions`/`Messaging`/`Scheduling` 间安全传递命令或参与者操作身份，消除循环依赖 |
| `WorkIssuerKind` / `WorkIssuer` | 发行来源与主体 | 区分 `External`、`Participant`、`StateChangeRule`，决定最小取消权限 |
| `TransactionOutcome` / `RejectionCategory` / `RejectionReason` | 结果与结构化拒绝 | 区分 `Committed` / `Rejected` / `Conflict` / `Cancelled` / `Faulted` / `BudgetExhausted` |
| `CandidateValidationMode` | 候选校验模式（R03） | `Local`（仅可选局部校验器）/ `Full`（含全部全局最终约束）；顶层提交与初始化始终无条件运行全部最终约束 |
| `ParticipantResult` / `ParticipantResult<TResult>` | 参与者暂存返回（R04） | 强类型隔离返回值 + 结构化正常拒绝；接受仅表示当前草稿阶段成功 |
| `CandidateResult` / `CandidateResult<TResult>` | 候选返回 | 表示已合并到直接父草稿或已丢弃回滚 |
| `CommandRejectionDisposition` / `CommandResult` | 命令处置策略 | `BlockForRecovery`（默认保守阻塞）或 `SettleAndConsume`（丢弃业务草稿后独立原子结算消费） |
| `TransactionBudgetExceededException` | 事务预算超限异常 | 立即毒化顶层事务并归类为 `BudgetExhausted`，禁止吞异常偷交 |
| `WorkFailureInfo` / `PendingWorkDescriptor` | 阻塞诊断与工作投影 | 不暴露内部冻结载荷缓冲区 |
| `FactCoordinate` / `CommittedFact` | 事实坐标与隔离事实（R10） | `(RuntimeId, Revision, Ordinal)`；`ReadPayload<T>()` 每次隔离物化 |
| `CommitKind` / `CommitRecord` | 统一提交记录（R10） | 覆盖全部 8 类根发布路径，记录因果、已写状态、安排/取消/消费/阻塞/处置工作及事实列表 |
| `TransactionValidationView` | 双版本只读校验视图 | 暴露 `Before`、`Current`、`WrittenStates`、`WasWritten<T>`；离开同步回调立即失效并毒化逃逸访问 |
| `TransactionContext` | 受限参与者事务帧上下文 | 提供 `ReadBefore`/`ReadCurrent`/`Write`/`CancelWork`/`TryCandidate`；无全局 Commit/Rollback；父帧在子帧期间暂停，任何逃逸/跨线程/越权访问均毒化顶层事务 |

### 3.3 `Avls.Kernel.Messaging`

| 公开类型 | 角色 | 核心契约 |
|---|---|---|
| `QueryKey<TRequest, TResult>` | 只读查询键 | 外部并发查询与事务内 `QueryBefore`/`QueryCurrent` |
| `CommandKey<TPayload>` | 命令键 | 显式控制 `AllowExternalSubmission`、内部 `Defer` 白名单、默认拒绝处置及 `AllowManualExecutionWhenBlocked` |
| `ParticipantOperation<TRequest, TResult>` | 同步参与者操作键（R04） | 显式调用方白名单；请求与结果双重隔离 |
| `FactKey<TPayload>` | 事实记录键（R10） | 绑定唯一授权签发 `ParticipantId` |
| `StateChangeRuleId` | 状态变化规则标识（R06） | 静态装配，关注显式 `StateKeyId` 集合，同提交多键命中默认合并为一次，在最终约束通过后原子派生同刻下一微步后续命令 |
| `TransactionMessagingExtensions` | `TransactionContext` 扩展方法 | `Invoke`、`TryInvokeCandidate`、`Defer`、`RecordFact`、`QueryBefore`、`QueryCurrent`；非法/跨实例句柄统一路由入会话毒化并抛出 |

### 3.4 `Avls.Kernel.Scheduling`

| 公开类型 | 角色 | 核心契约 |
|---|---|---|
| `LogicalInterval` | 半开正时长区间 `[Start, End)` | 要求 `End > Start` 且 `Duration = checked(End - Start)` 可表示；`TryComputeNonNegativeSpan` 无异常检测负目标与 `Int64` 溢出 |
| `BoundarySourceKind` / `BoundarySourceId` / `BoundarySource` / `BoundaryInfo` | 精确边界来源归因（R05） | 完整保留同刻全部命中来源（`SamplingGrid` → `Prediction` → 去重 `ScheduledWork` → `TargetTruncation`），严格区分 `IsPureTruncation` |
| `BoundaryTrigger` | 声明式选择性触发器（R05） | `AllBoundaries`、`AnySemanticBoundary`、`AnyScheduledWork`、`AnyPrediction`、`AnySamplingGrid`、`OnSources`、`OnDueOperations`、`AnyOf`；未匹配协调器**不被派发调用** |
| `BoundaryPredictionProvider` / `IntervalEvolutionHandler` / `BoundaryCoordinatorHandler` | 调度委托 | 预测提供者须返回 `null` 或 `now < t <= horizon`（固定 `horizon = target`）；非法建议或异常触发 `Faulted` 且原根不变 |

固定采样网格使用 `Int128` 向下取整除法，锚定固定 `Anchor` 不随 `AdvanceTo` 分段调用重新起算，且在负坐标与 `long.MinValue`/`long.MaxValue` 极值下无 `Int64` 溢出。

### 3.5 `Avls.Kernel.Runtime`

| 公开类型 | 角色 | 核心契约 |
|---|---|---|
| `RuntimeOptions` | 不可变运行配置与预算 | 全部预算须为正整数；`CommitHistoryCapacity >= 0`；显式 `InitialInstant`（无默认墙钟） |
| `RuntimeBuilder` | 最小可信静态装配器 | 单次 `Build()` 冻结全部配置并强制校验初始状态满足全部全局最终约束 |
| `KernelRuntime` | 唯一运行协调实例（`IDisposable`） | 提供 `GetSnapshot`、`ExecuteQuery`、`GetPendingWorkSnapshot`、`GetBlockedWorkSnapshot`、`GetLatestFacts`、`ReadCommitHistory`、`GetDiagnostics`、`SubmitCommand`/`SubmitCommandAsync`、`AdvanceTo`、`CancelExternalWork`、`RetryBlockedWork`、`DisposeBlockedWork`、`ExecuteManualCommandWhenBlocked`、`Close`/`Dispose` |
| `AdvanceOptions` / `AdvanceIngressPolicy` | 推进控制选项 | 支持 `YieldOnWaitingIngress`（默认零饥饿让渡）与 `AdmitAndContinue`，支持单批覆盖与同刻预算显式追加 |
| 回执类型 | 不可变结果对象 | `AdmissionReceipt`、`AdvanceReceipt`（含本批全部 `CommitRecord`）、`ExternalCancelReceipt`、`RecoveryReceipt`、`CommitHistoryPage`（显式 `HasGap`）、`RuntimeDiagnosticsSnapshot` |

---

## 4. 关键执行时序与生命周期

### 4.1 顶层事务提交管线

1. 校验会话未被毒化、顶层草稿未被直接参与者拒绝。
2. 复验全部 `StatePrecondition`（与 `BeforeRoot` 局部最后写入版本精确匹配，不匹配返回 `Conflict`）。
3. 按 `(Order, RegistrationIndex)` 无条件运行全部全局 `FinalConstraint`（不通过返回 `Rejected`，不浪费 `WorkId` 序号）。
4. 对非空 `WrittenSlots` 按 `(Order, Index)` 求值匹配的 R06 `StateChangeRule`（每条规则单提交合并一次），将派生工作原子写入同一草稿（`microstep = checked(BaseMicrostep + 1)`）；容量不足或规则抛异常则整事务回滚。
5. 为暂存事实分配确定性坐标 `(RuntimeId, PendingRevision, ordinal)`。
6. 构造不可变 `CommitRecord` 与 `CommitRoot`，由单逻辑写者通过 `Volatile.Write` 原子发布并追加至 `CommitHistoryBuffer`。

### 4.2 混合逻辑时间推进循环（`AdvanceTo`）

1. 检查状态（`Closed` / `Faulted` / `Blocked` 立即返回）与目标区间合法性（`target >= Now` 且跨度可表示为 `TimeSpan`）。
2. 循环：
   - **优先消费当前 `Now` 最早到期工作**：通过持久化有序索引 `PendingWorkIndex.TryPeekEarliestDueActive` 在 O(log N) 选取最小 `(EffectiveAt, Microstep, OrderSequence)`；校验单批预算、跨批次持久的 `MaxWorkItemsPerInstant` 与 `MaxMicrostepPerInstant`；执行并结算。
   - **安全提交边界检查（R09）**：每完成 1 步工作或 1 个时间边界，立即检查关闭请求与 `IngressCoordinator` 等待队列；有等待输入时按 FIFO 排空至多 `MaxIngressAdmissionsPerDrain` 条（`YieldOnWaitingIngress` 下随即返回 `AdvanceStatus.Yielded`）。
   - **到达 `target` 且无到期工作**：返回 `AdvanceStatus.Completed`。
   - **选择最早正时长边界**：综合 `target`、最早活跃工作、全部固定采样网格与全部预测提供者（固定 `horizon = target`），收集同刻全部命中来源。
   - **执行单个联合边界事务 `[Now, end)`**：阶段 A 运行全部区间演化器；阶段 B 仅派发 `Trigger.Matches(boundary)` 为 `true` 的选择性边界协调器；阶段 C 运行最终约束与 R06 规则；边界内新安排的同刻工作落入 `microstep = 1`（排在既有 `microstep = 0` 到期工作之后）；原子发布并重置 `CurrentMicrostep = 0`、`SameInstantWorkCount = 0`。

### 4.3 必要工作失败与恢复语义

- **正常拒绝 + `SettleAndConsume`**：完整撤销业务草稿（零状态写入、零派生工作、零候选事实），独立发布 `CommitKind.WorkRejectionSettlement` 消费该工作并记录 `RejectionReason`。
- **正常拒绝 + `BlockForRecovery` / 异常 / 越权 / 逃逸 / 事务预算耗尽**：完整撤销业务草稿，将工作连同 `WorkFailureInfo` 原子迁入阻塞集合（`CommitKind.WorkFaultBlock`），状态置为 `RuntimeStatus.Blocked`，`AdvanceTo` 停止越过该时刻。
- **阻塞期修复与恢复**：
  - `ExecuteManualCommandWhenBlocked(workId)`：仅允许显式注册 `allowManualExecutionWhenBlocked: true` 的到期命令在 `Now` 单步执行，用于纯确定性状态修复。
  - `RetryBlockedWork(workId)`：重新执行阻塞项；成功时原子移除并恢复 `Running`（若无其余阻塞项），二次重试返回 `NotFound`（恰好成功消费一次）。
  - `DisposeBlockedWork(workId, reason)`：人工授权终态移除并记录 `DispositionReason`。

---

## 5. 最小可编译使用示例

```csharp
using Avls.Kernel.Messaging;
using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.Transactions;

var ns = new NamespaceId("demo.counter");
var builder = new RuntimeBuilder(new RuntimeOptions { InitialInstant = LogicalInstant.Zero });

var worker = builder.RegisterParticipant(ns, new SymbolName("worker"));
var owner = builder.RegisterOwner(ns, new SymbolName("state"), worker);
var countKey = builder.RegisterDirectState(owner, new SymbolName("count"), initialValue: 0);

var addCmd = builder.RegisterCommand<int>(
    ns,
    new SymbolName("add"),
    worker,
    (ctx, delta) =>
    {
        if (delta < 0)
        {
            return CommandResult.RejectAndSettle("counter.negative", "Delta must be non-negative.");
        }

        ctx.Write(countKey, checked(ctx.ReadCurrent(countKey) + delta));
        return CommandResult.Accept();
    });

using var runtime = builder.Build();
var admission = runtime.SubmitCommand(addCmd, 5);
var advance = runtime.AdvanceTo(LogicalInstant.Zero);
var snapshot = runtime.GetSnapshot();
// admission.IsAdmitted == true, advance.Status == AdvanceStatus.Completed, snapshot.Read(countKey) == 5
```

---

## 6. 明确非目标（留待 L2 / L3 / 领域层）

- 长期任务生命周期、共享资源账本与分配优化（L2 Operations / Resources）
- 事务外异步执行器、Lease、超时重试、LLM 接口（L2 Execution）
- 广播订阅总线与可靠外部观察者投递队列（L2 Notifications）
- DI 容器、自动插件发现、热插拔与宿主进程管理（L3 Runtime Hosting）
- 持久化、分布式事务、永久 Event Store、固定点求解器或 ODE 数值引擎
- 任何 Life Core 人生模拟领域规则或旧 M1/M1 V2 兼容层
