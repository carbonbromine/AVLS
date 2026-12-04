# AVLS Kernel · Layer 1 架构决策记录与指导修正说明（ADR）

- **版本**：R2（`D2-L1-R2`，分支 `kernel-redesign/layer1-r2`）
- **状态**：已落地实现并经本轮反例验证（待主架构独立复审）

本文记录 Layer 1 第二轮独立重开发中的核心选型、被否决的备选方案、实测反例依据，以及开发过程中发现并主动修正的指导文档细节问题。

---

## ADR-01：工作身份与逻辑排序彻底分离（修复 R01）

- **历史前提验证**：审阅上一轮提交 `17724e12c588556b271a0ca4519e4b3401b31eba:src/Avls.Kernel/Transactions/TransactionSession.cs` 第 325–340 行确认，旧实现直接在子草稿上执行 `sequence = checked(frame.Draft.Sequence + 1)` 并用其构造 `new WorkId(_before.State.Identity, sequence)`。当候选拒绝丢弃子草稿后，`Sequence` 回滚复用，导致逃逸的旧 `WorkId` 与后续成功安排的新工作完全相等，从而可误取消新工作。
- **决策**：
  - `WorkId` 由 `(RuntimeScopeToken Scope, long IssuanceSerial)` 构成；`IssuanceSerial` 由单逻辑写者维护在草稿之外（`RuntimeStepExecutor` 实现 `IWorkSerialIssuer`），候选拒绝、外层回滚与顶层故障后**永不回收复用**，`checked` 溢出直接故障不回绕。
  - `WorkOrderKey` 由 `(LogicalInstant EffectiveAt, long Microstep, long OrderSequence)` 构成；`OrderSequence` 保存在 `TransactionDraft` 中，候选拒绝时随草稿自然回滚，**不产生语义排序空洞**。
- **被否决方案**：
  - 使用 `Guid.NewGuid()` 作为 `WorkId`：破坏确定性重放可追溯性，违反 v0.2 §5.2。
  - 临时草稿句柄 + 提交期身份重映射：需要重写状态与载荷内嵌的临时句柄，增加 codec 耦合与复杂度。
- **权衡**：允许未提交发行序号出现空洞（明确文档化 `IssuanceSerial` 不是 `Revision` 也不是 `OrderSequence`）；相同初态、配置、接纳序与确定性候选路径下，空洞本身也完全可重放。

---

## ADR-02：消除 `Transactions` 对 `Messaging`/`Scheduling` 的循环依赖（不引入全局 Contracts 层）

- **决策**：保持 `Avls.Kernel` 严格无环命名空间 DAG：`Transactions` 仅依赖 `State` 与 `Primitives`；跨模块仅共享极窄的 `OperationToken`、`ITransactionDispatcher`、`IWorkSerialIssuer` 与 `DerivedWorkSpec`。面向调用方的强类型 `Invoke`、`TryInvokeCandidate`、`Defer`、`RecordFact`、`QueryBefore`、`QueryCurrent` 以 `TransactionMessagingExtensions` 扩展方法形式定义在 `Avls.Kernel.Messaging` 中。
- **被否决方案**：新建纵向 `Avls.Kernel.Contracts` 命名空间/程序集（违反总体基线 §4）；或让 `Transactions` 直接引用 `MessageRouter`（违反 v0.2 §1）。
- **收益**：`ArchitectureBoundaryTests` 可通过源码/反射静态强制断言 `Transactions` 零引用 `Messaging`/`Scheduling`/`Runtime`，且 `Messaging` 与 `Scheduling` 彼此零依赖。

---

## ADR-03：双路径值隔离与保守静态图不可变证明（R07）

- **决策**：
  - `Direct` 路径由 `DirectValueSafety` 在注册期执行一次性递归字段图证明（**不维护任何可变静态缓存**，保证零静态可变状态）。
  - 明确拒绝 `ImmutableDictionary<K,V>` / `ImmutableList<T>` / `ImmutableHashSet<T>` 进入 `Direct` 路径：尽管它们表面不可变，但内部持有 `IEqualityComparer` / `IComparer` 接口引用，运行期可注入携带可变状态的自定义比较器。
  - 放行 `ImmutableArray<T>` **仅当** `T` 本身通过递归证明（此时 `T` 必为值类型或 `sealed` 不可变类，安全托管 C# 下不存在数组协变风险，且无外部比较器字段）。
  - 拒绝 `StructLayout(LayoutKind.Explicit)` 结构体，防止引用字段与整型重叠产生别名。
  - `Codec` 路径通过 `IValueCodec<T>` 将值冻结为运行时独占 `byte[]`（`Encode` 后强制防御性拷贝 `byte[]`，`Decode` 仅暴露 `ReadOnlySpan<byte>`），防止有缺陷或复用缓冲区的 codec 污染权威存储。
  - 默认 `allowNull: false`，区分“未赋值槽位”与“显式允许的 `null` 值”（通过 `StateCell.HasValue`）。
- **限制说明**：对于需要高频单元素修改的大型键值集合，若直接作为单个 `Codec` 状态项会承担整项编解码开销；上层应通过分片状态键、增量聚合或将只读数组存为 `ImmutableArray<T>` 缓解，L1 不提前建设 Memory 存储或通用 ECS。

---

## ADR-04：有界嵌套候选（R02）、局部/最终约束分离（R03）与类型化参与返回（R04）

- **决策**：
  - `TransactionDraft` 全部字段基于持久化不可变集合（`ImmutableDictionary`、`ImmutableSortedDictionary`、`ImmutableSortedSet`、`ImmutableList`），子候选派生 `CreateChild()` 与合并 `AdoptChild()` 均为 **O(1)** 引用赋值。
  - `MaxCandidateDepth` 与 `MaxCandidateAttemptsPerTransaction` 独立配置；后者在单次顶层事务内单调递增、不随候选拒绝回滚，杜绝 1 层深度无限试探循环。
  - 父帧在子帧（子候选、子参与者、查询、约束校验）活跃期间暂停；任何通过捕获父 `TransactionContext` 发起的读取/写入，以及跨线程/过期访问、跨 `OwnerId` 写入或越权调用，均通过 `Interlocked.CompareExchange` 原子毒化顶层事务，即使调用方 `catch` 异常也无法提交。
  - `CandidateValidationMode.Local` 仅运行可选纯局部校验器，允许合法中间态合并；`Full` 额外运行全部全局最终约束；顶层 `FinalizeRoot` 与 `RuntimeBuilder.Build()` 无条件运行全部全局最终约束。
  - `ParticipantOperation<TRequest, TResult>` 双向隔离请求与暂存结果；直接 `Invoke` 被正常拒绝时立即调用 `draft.MarkRejected(reason)`，防止被调方拒绝前的局部写入被调用方忽略后溜进提交；可恢复试探必须使用 `TryCandidate` / `TryInvokeCandidate`。

---

## ADR-05：事务化持久化有序工作索引（R08）

- **决策**：`PendingWorkIndex` 同时维护活跃双表 `(ImmutableDictionary<WorkId, PendingWorkEntry>, ImmutableSortedDictionary<WorkOrderKey, WorkId>)` 与阻塞双表 `(BlockedById, OrderedBlocked)`。
  - 插入、取消、消费、阻塞与窥视最早到期项 `TryPeekEarliestActive` 均为 **O(log N)**（仅沿有序树最左链下降，零全量排序）；
  - 草稿派生与回滚为 **O(1)**，无需第二可变调度权威；
  - `CollectDueOperationsAtEarliest` 仅扫描 `EffectiveAt == earliest` 的前缀节点；
  - `GetActiveOrderedProjection()` 与热路径彻底分离，避免诊断投影成本污染正常调度。
- **被否决方案**：每次从 `ImmutableDictionary` 全量枚举排序（O(N log N) 每步，高密度 pending 下退化明显）。

---

## ADR-06：对 v0.2 指导文档细节的架构修正与补全记录

开发过程中发现若干指导文档未细化或存在边界张力的架构点，已按最小不变量原则主动修正并全部纳入反例测试：

| 编号 | 发现的问题 / 架构张力 | 实际修正方案 | 涉及文件 |
|---|---|---|---|
| **FIX-01** | **R06 状态变化规则与全局最终约束的执行顺序未显式固定**：若规则先于最终约束求值，规则会看到尚未验证的非法中间态，且约束拒绝时会白白消耗 `WorkId` 发行序号。 | 固定在 `FinalizeRoot` 中**先**运行全部全局最终约束，通过后**再**按 `(Order, Index)` 求值匹配的 R06 规则；若规则抛异常或触发 `MaxPendingWork` / `MaxDerivedWorkPerTransaction`，整体回滚原事务，绝不静默丢弃派生工作。初始化（Revision 0）不触发 R06。 | `TransactionSession.cs` |
| **FIX-02** | **满容量边界下“消费 1 项并派生 1 项”误拒 & 阻塞项无界堆积风险**：若在未从草稿移除当前执行项前校验 `MaxPendingWork`，满容量时合法接力会被误杀；若阻塞项不计入容量，长期故障会导致内存无界增长。 | 执行工作前在私有草稿中预移除该工作项（失败时草稿丢弃，原工作完好留在 `CommitRoot`），并以 `TotalCount = ActiveCount + BlockedCount <= MaxPendingWork` 统一限容。将活跃项迁入阻塞集合时净增量 0，不会因满容量而无法阻塞保留。 | `PendingWorkIndex.cs`, `RuntimeStepExecutor.cs` |
| **FIX-03** | **纯确定性运行时在阻塞状态下的可修复性缺口**：v0.2 §5.4 要求阻塞工作停止越过边界并提供 `RetryBlockedWork`。若阻塞期间禁止一切命令执行，则不依赖外部可变全局变量的纯状态应用无法先修复导致故障的权威状态再重试成功。 | 新增显式 opt-in 标志 `allowManualExecutionWhenBlocked`（默认 `false`）与 `KernelRuntime.ExecuteManualCommandWhenBlocked(workId)`：仅允许人工单步执行已授权的到期修复命令，**不推进逻辑时间**，不绕过 `AdvanceTo` 的阻塞停止保护，且发射独立的 `CommitKind.ManualRecoveryExecution` 提交记录。 | `RuntimeBuilder.cs`, `RuntimeStepExecutor.cs`, `RuntimeCore.cs` |
| **FIX-04** | **`Revision == long.MaxValue` 溢出时的二次溢出陷阱**：当基线版本已达 `long.MaxValue` 时，工作失败结算若尝试以 `Revision + 1` 将工作迁入 `BlockedWork` 会再次触发 `OverflowException`。 | 在 `RuntimeStepExecutor` 中显式捕获版本号溢出：保持现有 `CommitRoot` 与原活跃工作项**逐字段不动**，不回绕 `Revision`，将运行状态切换为 `RuntimeStatus.Faulted` 并保留诊断文本。外部接纳亦在推进 `_lastWorkIssuanceSerial` 之前预检全部三类序号溢出。 | `RuntimeStepExecutor.cs` |
| **FIX-05** | **预测提供者 `horizon` 随 `earliest` 动态收缩导致的注册顺序假故障**：若在多提供者或存在更早定时器时于循环中途把 `horizon` 缩小为 `earliest`，合法返回 `T=10`（处于 `(now, target=20]`）的预测源会因定时器在 `T=5` 而被误判为 `InvalidPrediction`。 | `BoundaryPlanner.SelectNextBoundary` 统一向所有预测提供者传入固定的 `horizon = target` 校验 `now < suggested <= target`，再对所有合法候选取最小值 `earliest`，彻底消除注册顺序引发的假故障。 | `BoundaryPlanner.cs` |
| **FIX-06** | **固定采样网格在负坐标与极值跨度下的 `Int64` 截断与溢出风险**：C# `/` 向零截断在 `now < anchor` 时会算出错误网格点，且 `now - anchor` 在极值坐标下会溢出 `long`。 | 采用 .NET 9 内置 `Int128` 实现精确向下取整除法 `floor((now - anchor) / interval)`，覆盖 `long.MinValue..long.MaxValue` 全部坐标且零溢出。 | `SchedulingDelegates.cs` |
| **FIX-07** | **`Microstep == long.MaxValue` 极值工作项的提前溢出**：若在打开 `TransactionSession` 时急切计算 `checked(entry.Microstep + 1)`，即使工作项不产生任何同刻后续工作也会误报溢出。 | 在 `TransactionDraft` 中改为保存 `BaseMicrostep`，仅在实际调用同刻 `Defer` 或 R06 派生时惰性执行 `ComputeFollowUpMicrostep()`（`checked(BaseMicrostep + 1)`）。 | `TransactionDraft.cs`, `TransactionSession.cs` |
| **FIX-08** | **跨批次同刻循环预算与多批快进预算分离（§6.3）**：若所有预算每次 `AdvanceTo` 都清零，盲目 `while (BudgetExhausted)` 会绕过同刻环路保护；若全部持久保存，正常多批快进又无法续推。 | `SameInstantWorkCount` 存入 `CommitRoot` 跨批次持久（仅当 `Now` 严格前进或调用方显式传入 `AdvanceOptions.AdditionalSameInstantWorkBudget` 时放行）；`MaxBoundariesPerAdvance` 与 `MaxWorkItemsPerAdvance` 为单次调用预算，支持分段快进续推。 | `RuntimeCore.cs`, `RuntimeReceipts.cs` |
| **FIX-09** | **同 `RuntimeId` 重放实例的句柄跨实例隔离**：确定性重放时两个独立 `KernelRuntime` 常配置相同的固定 `RuntimeId`（`Guid`），若仅比较 `Guid` 会允许跨实例误用句柄。 | 引入内核私有无状态引用对象 `RuntimeScopeToken`，所有句柄等价性与归属校验均采用 `ReferenceEquals`，即使 `RuntimeId` 相同也 100% 隔离。 | `RuntimeIdentity.cs` |
| **FIX-10** | **同工作区独立分支说明**：v0.2 §2 建议以 `ec68cdc` 建立新分支与独立 worktree。由于当前 IDE 活跃工作区 `d:\DSHProject\AIVirtualLifeSystem` 起始即处于干净的 `ec68cdc`，且系统要求产物位于活跃工作区内，本轮在活跃工作区直接创建独立分支 `kernel-redesign/layer1-r2`（保持 `kernel-redesign/layer0` 与 `kernel-redesign/layer1` 原样指向 `ec68cdc`，保留历史对象 `17724e12` 不做任何清理/强推）。 | 已记录于本 ADR 与执行报告基线章节。 | Git 分支元数据 |

---

## ADR-07：并发接纳公平性与单写者让渡（R09）

- **决策**：采用 `IngressCoordinator`（极短互斥锁 `System.Threading.Lock` + 有界 FIFO `_ingressQueue` + FIFO `_writerWaiters` 接力移交）。
  - 外部载荷冻结与参数校验在进入写者锁前完成；
  - 锁内绝不执行任何用户回调或 `TaskCompletionSource` 延续（`RunContinuationsAsynchronously`）；
  - `AdvanceTo` 在**每一个**安全提交边界（单步工作或单个时间边界提交之后）检查 `_ingressQueue` 并按 FIFO 排空至多 `MaxIngressAdmissionsPerDrain` 条请求；默认策略 `YieldOnWaitingIngress` 随即返回 `AdvanceStatus.Yielded`，保证连续 `AdvanceTo` 紧循环下外部输入最多等待 **1 步** 即可获得正式接纳机会（亦提供 `AdmitAndContinue` 策略）；
  - `Close()` 在锁内设置 `_closing`、立即拒绝所有未正式入根的缓冲请求，并等待活跃写者在下一安全边界退出，保留最终已提交快照只读可读。
  - 同线程写者重入通过 `Volatile.Read(ref _writerThreadId)` 即时检测，先毒化活跃 `TransactionSession` 再抛出 `InvalidOperationException`，避免自死锁。

---

## ADR-08：提交记录交接与未来 L2 Notifications 边界（R10）

- **决策**：
  - 全部 8 类根发布路径统一生成 `CommitRecord`（含 `FactCoordinate(RuntimeId, Revision, Ordinal)`、因果工作、有序已写状态键及工作变更集合）；
  - `AdvanceReceipt.Commits` 返回本批全部真实提交记录而非仅最后一条；
  - `CommitHistoryBuffer` 为固定容量环形缓冲，使用独立极短锁，慢消费者在锁外处理切片不阻塞写者，旧记录被覆盖或容量为 0 时显式报告 `HasGap = true`；
  - `GetLatestFacts()` 仅明确定位为最近一次提交的便捷投影；
  - 可靠业务记录通过“测试应用内独立 Outbox Owner 事务内同提交 + 显式确认消费”验证开放性，不在 L1 提前建设真实 L2 Outbox 或广播分发线程。

---

## 遗留与后续待主架构评估事项

1. **`ParticipantOperation` / `TryCandidate` 的 `allowNull` 返回值**：当前默认遵循 v0.2 §4.2 统一禁止顶层 `null`（推荐使用 `Nullable<T>` 或自定义 `readonly record struct` 表达可选语义）；若未来 L2 确有顶层可空引用返回需求，可在 `TryCandidate` 与消息注册方法增加显式 `allowNullResult` 参数。
2. **冻结异常被回调 `catch` 的边界**：`TransactionMessagingExtensions` 在进入 `*Internal` 前调用 `Freeze(payload)`，若调用方主动捕获 `ArgumentNullException` / codec 异常且继续返回成功，虽然草稿未被污染，但如主架构希望“任何被吞掉的编码失败也必须毒化事务”，可增加内部 `TransactionContext.PoisonInternal(Exception)` 钩子（当前所有越权、非法/跨实例句柄、未捕获编码异常均已毒化）。
3. **高密度大型集合增量状态**：R07 实测对比数据见执行报告；如需在 L2/Life Core 承载超大键值图（如万级记忆节点），建议在 L2 或领域层分片，不破坏 L1 的深度隔离不变式。
4. **预测提供者增量失效缓存**：当前每个正时长边界重新求值全部预测提供者以保证零陈旧预测风险；若未来实测提供者数量或单次求值成为瓶颈，可在显式声明依赖 `StateKeyId` 的前提下引入按 `WrittenSlots` 失效的缓存。
