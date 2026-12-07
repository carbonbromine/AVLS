# AVLS Kernel R3 架构决策记录（ADR）

本文档记录 Kernel R3 的核心工程默认值决策（**D01–D10**）以及从 R2 工作区永久移除的机制与依据，作为实现、评审与后续反例演进的权威依据。如实测反例证明需要调整某一默认值，须先更新本 ADR 并经主控确认，禁止擅自扩大内核职责。

---

## 一、R3 核心工程决策（D01–D10）

### ADR-D01：单一生产程序集、两层六职责与 `OwnerId` 合并
- **决策**：保持单一生产程序集 `Avls.Kernel`（零 `ProjectReference` / `PackageReference`），内部划分为 K0（`Primitives`、`State`、`Transactions`）与 K1（`Dispatch`、`Scheduling`、`Execution`）；将 R2 的 `Owner` 与 `ParticipantId` 合并为单一 `OwnerId`。
- **原因**：减少跨程序集与双身份模型带来的映射成本和认知负担；依赖方向由静态架构边界测试严格保证。
- **复核条件**：仅当出现无法通过 `OwnerId` + `Invoke` 表达的合法委托写入反例时重新评估。

### ADR-D02：单逻辑驱动者 + 内核外薄有界宿主，`Execute` 复用同刻队列
- **决策**：内核执行模型为单逻辑驱动者（强制线程/重入防线，支持无锁并发读取 `StateSnapshot`）；外部并发输入由内核外的 `BoundedKernelHost` 使用有界链表缓冲并在安全点接纳；`Execute` 经接纳进入同刻待处理工作并按安全边界运行，不抢占活动事务。
- **原因**：消除 R2 多写者锁竞争、反向饥饿与回调期跨线程状态撕裂风险；保持所有修改路径统一经过同套事务机。
- **复核条件**：须通过 F19/F20 双向公平性与物理槽位回收实测。

### ADR-D03：同刻 FIFO 与预测固定注册序，取消 `Microstep`
- **决策**：`WorkOrderKey` 仅包含 `(DueAt, OrderSequence)`，按时间升序与 FIFO 序号执行，移除 R2 的 `Microstep` 优先级分层；同刻多个预测按 `(predictorRegistrationOrder, returnOrder)` 固定顺序在同一边界草稿内执行。
- **原因**：确保跨运行实例完全可重放的确定性；强耦合原子约束通过联合事务（`Invoke`）而非队列优先级插队解决。
- **复核条件**：若出现真实领域必须依赖同刻优先级且联合事务无法合理表达的反例时再行评估。

### ADR-D04：全量重新预测与全量正区间演化
- **决策**：每次需要正时间推进时，基于最新 `BeforeRoot` 全量重算所有 `BoundaryPredictor`；每个正时间区间 `[From, To)` 调用全部 `IntervalEvolutionHandler`。首版不建设预测缓存、依赖追踪或失效图。
- **原因**：保证逻辑语义简洁无陈旧预测残留（见 F12），遵循用户确认的直观语义。
- **复核条件**：在 L07 多尺度基准测试出现真实性能瓶颈后再引入按需或增量优化。

### ADR-D05：`Before` 积分、预测事务、可选末端协调与单次边界提交
- **决策**：正时间边界在同一草稿中依次执行：① 基于 `Before` 状态的区间演化积分；② 本边界选中的预测事务；③ 可选的显式 `BoundaryCoordinationHandler`；④ 纯最终约束并一次性提交 `Now = To`。
- **原因**：防止边界时刻刚发生的新条件倒算过去区间，同时确保新时刻的硬约束在提交前一次性成立。
- **复核条件**：若原型与样例表明无需单独末端协调入口，可评估精简，但同边界原子合法性不可省略。

### ADR-D06：移除嵌套候选事务、`StateChangeRule`（R06）与独立资源/长任务层
- **决策**：不在内核内实现 `TryInvokeCandidate`、R06 状态变化路由、通用 `EventBus`、内核 `Activity`/`Resources`/`Attention` 框架。
- **原因**：多级局部回退与自动反应式传播极易导致隐式级联与硬约束绕过；跨模块协调由 Life Core 通过显式 `Invoke`、`Schedule` 与纯计划完成。
- **复核条件**：仅当出现纯计划与显式公共契约无法合理表达的真实反例时，再评估最小 savepoint 或窄订阅机制。

### ADR-D07：深度不可变白名单 + 显式编解码隔离与纯最终约束
- **决策**：状态槽位、事务入参 `TArgs` 及返回值 `TResult` 必须通过 `DirectValueSafety` 白名单校验（禁止可变容器、接口、数组、`ImmutableDictionary`/`ImmutableList`）或由调用方提供显式 `IValueCodec<T>`。最终约束 `TransactionValidationView` 仅提供只读对比视图。
- **原因**：修复 R2 对返回值缺少隔离、只读接口误当作深不可变的风险，保证已发布快照及草稿间零可变引用泄漏。

### ADR-D08：可消费拒绝显式结算，必要工作与协议故障停机保护
- **决策**：区分 `RejectionPolicy.Consumable`（无投毒故障时丢弃业务草稿并发布单笔消费结算根）与 `RejectionPolicy.MustSucceed`（保持原根与原待处理工作并置为 `Faulted`）；任何协议/权限/隔离/视图逃逸异常通过 `_poisonFault` 强制覆盖一切业务拒绝。
- **原因**：避免把业务不可行性误当作系统崩溃，同时杜绝 `Faulted` 工作被悄悄跳过或被 `catch` 后误提交半截变更。移除 R2 中复杂易错的 `OrderedBlocked` 双索引，故障项直接留在 `PendingWork` FIFO 队列中阻塞推进直至显式清理或取消。

### ADR-D09：单 `Step` 至多发布一笔提交根，有界推进与连续回执
- **决策**：每次 `Step` 至多产生一笔提交根；`AdvanceTo` 为有界循环，`SameInstantWorkCount` 跨 `AdvanceTo` 调用保持（仅正时间推进或显式授权重置）；`AdvanceReceipt.Commits` 覆盖区间内所有真实提交版本（含接纳、取消、消费、边界等），保证版本连续无缺口。
- **原因**：防止同刻无限派生通过循环调用绕过预算限制，并为上层提供可审计的无遗漏提交序列。

### ADR-D10：进程内只读快照与有界诊断缓冲，暂不做持久化与崩溃恢复
- **决策**：提供无锁 `StateSnapshot` 与有界循环 `CommitHistoryBuffer`（覆盖时显式标注 `HasGap`）；不包含数据库存储、事件溯源日志或跨进程恢复协议。
- **原因**：内核只保证进程内权威状态与一致快照导出，实际磁盘存储/Checkpoint 属于外围 Host 扩展职责。

---

## 二、R2 淘汰机制与删除清单

为消除旧设计复杂度并修复已知静态审阅缺陷，以下 R2 目录与机制已从工作区永久移除（Git 历史保留于基线提交 `4b3001db238c1b9d37d6102fbef7b2a3ce7927d0` 之前）：

| 已移除 R2 机制/目录 | 位置 | 移除依据 |
|---|---|---|
| `Messaging` 子系统与 `StateChangeRule`（R06） | `src/Avls.Kernel/Messaging/*` | 属于 DEFER 的自动反应式传播机制；R3 改为显式 `Dispatch.Invoke` / `Schedule` 与纯计划（D06） |
| `ParticipantId` 双重身份体系 | `src/Avls.Kernel/State/RuntimeIdentity.cs` | 合并为单一 `OwnerId`（D01），消除双身份权限对齐复杂度 |
| 嵌套候选事务（`TryInvokeCandidate` / 局部回滚） | `src/Avls.Kernel/Transactions/*` | 取消复杂嵌套回退状态机，统一为单草稿同步 `Invoke` 与顶层整根原子提交（D06） |
| `Microstep` 优先级与 `FixedSamplingGrid`（R05） | `src/Avls.Kernel/Scheduling/*` | 移除微步分层与固定采样网格，改为 `(DueAt, OrderSequence)` FIFO 与外部注册预测/正区间演化（D03、D04） |
| `OrderedBlocked` 阻塞双索引与取消墓碑 | `src/Avls.Kernel/Transactions/PendingWorkIndex.cs` | 故障项直接保留于 `PendingWork` 阻断推进；`Cancel` 执行物理删除，零墓碑累积（D08） |
| 多写者并发锁协调器（`IngressCoordinator`） | `src/Avls.Kernel/Runtime/*` | 替换为单逻辑驱动者 `KernelRuntime` + 内核外物理有界队列 `BoundedKernelHost`（D02） |
| 旧 R2 样例与 L0–L3 历史文档 | `samples/Avls.Kernel.DeviceDemo/*`、`docs/history/*`、旧 `docs/architecture/*` 与 `docs/dev/*` | 防止新旧四层规格混用；由 R3 两层六职责文档、两个 R3 参考样例及六份八要素模块手册替代 |
