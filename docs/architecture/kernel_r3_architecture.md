# AVLS Kernel R3 总体架构规格

- **版本**：R3 / v1.0
- **工程基线**：`.NET 9.0` · 单一生产程序集 `Avls.Kernel`（零 `ProjectReference`、零 `PackageReference`）
- **定位**：一个由外部驱动、具有唯一模拟时间 `Now`、权威隔离状态与统一原子事务能力的语义失明运行机器。

---

## 1. 设计边界与非目标

### 1.1 强制架构约束（MUST）
1. **单一生产程序集与零外部依赖**：`Avls.Kernel` 仅依赖 .NET BCL，不拆分六套独立程序集，不引入第三方核心框架。
2. **彻底语义失明**：内核内部禁止出现任何具体人生或应用领域概念（Health、Work、Sports、Economy、Attention、Behavior、Perception、Cognition、Personality、Emotion、Motivation、Memory、Resources、Activities、LLM Provider/Prompt 等）。即使删除所有人生模拟上层代码，`Avls.Kernel` 仍可独立运行非人生模拟（如设备物理/热控制）。
3. **唯一逻辑时间（`Now`）**：每个 `KernelRuntime` 实例由 K0 持有唯一 `LogicalInstant Now`，仅能通过外部显式 `Step` / `AdvanceTo` 推进。禁止使用墙钟（`DateTime.Now`、`DateTimeOffset.Now`、`TimeProvider`）、自走定时器或全局 Tick 脉冲广播。
4. **不跳过任何必要时间边界**：`AdvanceTo(target)` 仅表示推进目标上限，而非直接跳转。内核必须在每个边界停靠在 `min(target, earliest scheduled work, earliest valid prediction)`。
5. **统一同步事务机器**：`Execute`、`Schedule` 与 `Prediction` 共用完全一致的 `Dispatch` 事务处理函数契约、`TransactionContext`、`Current` 草稿、纯最终约束与整根原子发布语义；事务内部跨 Owner 协作通过 `Invoke` 在同一草稿的嵌套执行帧中同步完成。
6. **单逻辑驱动者 + 内核外薄有界宿主**：内核强制单驱动者访问、重入保护与调用帧/线程归属防逃逸；并发外部输入由内核外的 `BoundedKernelHost` 以物理有界队列接纳并在安全点批量注入。
7. **双向深度隔离与投毒防御**：状态槽位值、事务入参 `TArgs` 与返回值 `TResult` 均须通过 `DirectValueSafety` 白名单校验或显式 `IValueCodec<T>` 编解码隔离。任何协议违例、越权读写、视图逃逸或编解码失败均立即投毒当前顶层事务，防止被调用方 `catch` 后把半截草稿带入提交。

### 1.2 明确非目标（DEFER — 禁止实现）
- 通用 `EventBus`、全局 Tick / 脉冲广播、反应式状态变化路由（`StateChangeRule` / R06）、事务内自动依赖发现引擎。
- 内核内置 `Activity`、`Process`、`Operation`、`Attention`、`Resources` 账本/求解器、或 LLM/Prompt/Memory/Cognition 子系统。
- 通用 ECS、ODE 求解器、预测结果缓存与失效依赖图、`FixedSamplingGrid` 固定采样网格、`Microstep` 优先级分层。
- 嵌套候选事务（`TryInvokeCandidate`）、savepoint、多写者并行冲突提交、插件动态卸载、分布式事务、永久 Event Store、磁盘持久化与跨进程崩溃恢复。

---

## 2. 两层六职责与无环依赖 DAG

```mermaid
flowchart TD
    subgraph K1[K1 — Simulation Runtime（模拟运行层）]
        E[Runtime.Execution<br/>装配冻结 · 单驱动步进 · 预算与故障 · BoundedKernelHost]
        S[Runtime.Scheduling<br/>BoundaryPlanner · 预测/演化调度 · 边界选择]
        D[Runtime.Dispatch<br/>TransactionHandle · 注册表 · Invoke/Schedule 扩展]
        E --> S
        E --> D
        S --> D
    end

    subgraph K0[K0 — Atomic Foundation（原子基础层）]
        T[Foundation.Transactions<br/>CommitRoot · PendingWorkIndex · TransactionContext/Session]
        V[Foundation.State<br/>StateRegistry · StateStore · Direct/Codec 隔离 · StateSnapshot]
        P[Foundation.Primitives<br/>LogicalInstant/Interval · Revision · OwnerId · WorkId · WorkOrderKey]
        T --> V
        T --> P
        V --> P
    end

    D --> T
    S --> T
    E --> T
```

### 严格依赖顺序（由静态源码边界测试强制验证）

| 层级 | 命名空间 | 允许依赖的内部命名空间 |
|---|---|---|
| K0 | `Avls.Kernel.Foundation.Primitives` | **无**（仅 BCL） |
| K0 | `Avls.Kernel.Foundation.State` | `Foundation.Primitives` |
| K0 | `Avls.Kernel.Foundation.Transactions` | `Foundation.Primitives`, `Foundation.State` |
| K1 | `Avls.Kernel.Runtime.Dispatch` | `Foundation.Primitives`, `Foundation.State`, `Foundation.Transactions` |
| K1 | `Avls.Kernel.Runtime.Scheduling` | `Foundation.Primitives`, `Foundation.State`, `Foundation.Transactions`, `Runtime.Dispatch` |
| K1 | `Avls.Kernel.Runtime.Execution` | `Foundation.Primitives`, `Foundation.State`, `Foundation.Transactions`, `Runtime.Dispatch`, `Runtime.Scheduling` |

同时要求 `Avls.Kernel` 内部**零可变静态字段**，所有状态、权限与身份均通过私有引用对象 `RuntimeScopeToken` 绑定到具体运行实例。

---

## 3. 核心机制

### 3.1 身份与权限模型（`OwnerId` & `WorkId`）
- **`OwnerId`**：合并 R2 的 `Owner` 与 `Participant`，作为唯一权威身份。由 `KernelRuntimeBuilder.RegisterOwner` 签发并绑定至 `RuntimeScopeToken`。
- **读写权限**：状态槽位仅允许其注册 `Owner` 写入；默认允许同运行实例内所有注册 Owner、预测器、快照与约束读取，也可显式指定 `AllowedReaders`（`OwnerId` 集合，且自动包含所属 `Owner`）限制读取范围。外部 `StateSnapshot` 与纯最终约束 `TransactionValidationView` 在隔离保护下拥有全运行根的只读观察权。
- **防 ABA `WorkId` 与 `WorkOrderKey` 分离**：`WorkId` 按单调 `IssuanceSerial` 发行且永不因回滚、取消或消费而复用；调度排序由独立的 `WorkOrderKey(LogicalInstant DueAt, long OrderSequence)` 决定，同刻默认 FIFO，无 `Microstep` 维度。

### 3.2 统一事务模型与双向隔离
- **单草稿多帧执行**：一次顶层事务从不可变 `CommitRoot` 派生共享 `TransactionDraft`（`Current`）。外部触发或 `Invoke` 进入目标 `Owner` 的执行帧；调用方与被调用方在同一个 `Current` 上读写并暂存 `Schedule`/`Cancel`，返回时隔离返回值并恢复原帧，直至顶层通过全部纯 `RegisterConstraint` 后一次发布新 `CommitRoot`（`Revision + 1`）。
- **全边界值隔离**：状态初值、`Write` 值、事务入参 `TArgs`（含 `Execute`、`Schedule`、`Prediction`、`Invoke`）、事务返回值 `TResult` 及 `StateSnapshot` 读取均经 `DirectValueSafety` 白名单或 `IValueCodec<T>` 隔离（编码字节数组拷贝与解码独立物化），彻底消除共享可变引用泄漏。

### 3.3 六阶段 `Step(target)` 与时间演进算法

每次 `Step(target)` 至多发布一次提交根：

1. **前置与状态检查**：验证单驱动者与非重入；若 `Closed` 返回 `Closed`；若 `Faulted` 返回 `Faulted`；检查 `target >= Now`（否则抛出 `ArgumentOutOfRangeException`，不污染根与状态）。
2. **到期工作执行（`DueAt <= Now`）**：若存在到期工作，校验 `SameInstantWorkCount < MaxSameInstantWork + grantedExtra`，取 `(DueAt, OrderSequence)` FIFO 首项执行独立事务：
   - `Committed`：原子发布新根（`SameInstantWorkCount + 1`）。
   - `RejectionPolicy.Consumable` 显式业务拒绝（且无投毒故障）：丢弃业务草稿，单独发布一笔 `RejectionSettlement` 根，仅移除该 `WorkId` 并使 `Revision + 1`、`SameInstantWorkCount + 1`。
   - `MustSucceed` 拒绝或任何协议/隔离/异常故障：保留 `BeforeRoot` 与该 `PendingWork` 项（不跳过），切换为 `RuntimeStatus.Faulted`。
3. **目标已达判断**：若无到期工作且 `Now == target`，直接返回 `ExecutionStopReason.Completed`（不产生虚假提交）。
4. **全量边界预测**：在 `BeforeRoot` 状态上调用全部已注册 `BoundaryPredictor`（视野上限 `horizon = min(target, earliest scheduled work)`）。每个预测器使用独立的作用域与线程受限只读视图；全量校验其返回的**每一个** `PredictionCandidate`（禁止找到更早候选后提前短路而放过后续非法候选）。任一预测器或候选非法即转入 `Faulted`，`Now` 保持不变。
5. **统一时间边界提交（`[From, To)` 正区间）**：创建拟提交时间 `Now = To` 的单一边界草稿：
   - 调用全部已注册 `IntervalEvolutionHandler`，传入 `LogicalInterval(From, To)`；演化函数基于 `Before` 状态计算过去区间增量，避免被边界后才发生的事件倒算。
   - 按 `(注册序, 返回序)` 固定顺序执行该 `To` 时刻的所有选中预测事务处理器（共用同一边界草稿）。
   - 若已注册可选的 `BoundaryCoordinationHandler`，执行边界末端显式协调。
   - 在完整边界草稿上运行全部纯最终约束。
6. **原子提交与失败停机**：若成功，一次性发布 `Now = To` 与全部演化/预测/协调变更，重置 `SameInstantWorkCount = 0`；若任意阶段失败或违约，整体丢弃草稿，保留 `BeforeRoot`（`Now = From`），进入 `RuntimeStatus.Faulted`，禁止越过失败边界继续推进。

### 3.4 单驱动宿主（`BoundedKernelHost`）与有界公平
- 内核本身不承载多线程写锁竞争；并发外部请求由 `BoundedKernelHost` 通过物理上限为 `MaxIngressQueueCapacity` 的链表队列缓冲。
- 取消排队中的请求立即物理摘除链表节点并清空载荷引用，确保长期阻塞驱动时的物理内存占用受控。
- 每次驱动切片在安全点交替执行有界批量接纳（`MaxIngressAdmissionsPerBatch`）与有界步进/结算（`MaxAdvanceStepsPerHostSlice`），防止输入饿死推进或长推进饿死接纳/取消。
- `CloseAsync()` 有界停机：拒绝新提交，排空未接纳队列返回 `Closed`，等待当前安全步结束后关闭内核，并将所有已接纳但未结算的在途 `Execute` 等待者明确完成为 `ExecuteStatus.Closed`。

---

## 4. 失败、拒绝与恢复语义

| 状态 / 结果 | 语义 | 对权威提交根的影响 |
|---|---|---|
| `Committed` | 业务事务或时间边界成功通过所有约束 | 原子发布完整新根，`Revision + 1` |
| `Rejected`（`Consumable`） | 无协议故障下的显式业务拒绝 | 业务草稿丢弃；单独提交 `RejectionSettlement` 消费该 `WorkId` |
| `Rejected`（`MustSucceed`） | 必要事务被显式拒绝 | 保留 `BeforeRoot` 与待处理工作，Runtime 进入 `Faulted` |
| `Faulted` | 未捕获异常、越权、隔离失败、约束失败、帧逃逸、溢出 | 投毒优先级高于业务拒绝；保留 `BeforeRoot`，停止推进，需显式 `TryClearFault` 诊断恢复 |
| `BudgetExhausted` | 达到 `MaxStepsPerAdvance` 或 `MaxSameInstantWork`（跨调用保持） | 已提交进度保留，剩余工作保留 |
| `Cancelled` | 合法权限取消待执行实例 | 原子移除对应 `WorkId`（物理删除无墓碑），不影响事务定义 |
| `Closed` | 运行时已关闭 | 不可逆终止，拒绝新修改，保留可读快照与未决工作诊断信息 |
