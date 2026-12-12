> **历史基线，已由 [Kernel R4 与 Framework V1](../architecture/kernel_r4_architecture.md) 替代。** 旧存储、泛型句柄、默认读权、结构化执行链、项目依赖及示例只对应当时的源码。当前接口见 [迁移指南](../dev/r4_migration.md)。

# AVLS Kernel R3 / R3.1 架构决策记录（ADR）

本文档记录 Kernel R3 的核心工程基线决策（**D01–D10**）、Kernel R3.1 的深化与硬化架构决策（**R31-D01–R31-D11**）以及从 R2 工作区永久移除的机制与依据，作为实现、评审与后续反例演进的权威依据。如实测反例证明需要调整某一默认值，须先更新本 ADR 并经主控确认，禁止擅自扩大内核职责。

---

## 一、R3 基线核心工程决策（D01–D10）

### ADR-D01：单一核心程序集、两层六职责与 `OwnerId` 合并
- **决策**：核心内核保持单一生产程序集 `Avls.Kernel`（零 `ProjectReference` / `PackageReference`），内部划分为 K0（`Primitives`、`State`、`Transactions`）与 K1（`Dispatch`、`Scheduling`、`Execution`）；将 R2 的 `Owner` 与 `ParticipantId` 合并为单一 `OwnerId`。
- **原因**：减少内核内部跨程序集与双身份模型带来的映射成本和认知负担；依赖方向由静态架构边界测试严格保证。
- **R3.1 演进关系**：保留 `Avls.Kernel` 两层六职责与零依赖不变；并发有界宿主依 **R31-D01** 拆入独立的内核外程序集 `Avls.Hosting`；外部调用身份依 **R31-D04** 引入与 `OwnerId` 类型隔离的 `ExternalPrincipalId` / `CallerPrincipal`。

### ADR-D02：单逻辑驱动者 + 内核外薄有界宿主，`Execute` 复用同刻队列
- **决策**：内核执行模型为单逻辑驱动者（强制线程/重入防线，支持无锁并发读取 `StateSnapshot`）；外部并发输入由内核外的 `BoundedKernelHost` 使用有界链表缓冲并在安全点接纳；`Execute` 经接纳进入同刻待处理工作并按安全边界运行，不抢占活动事务。
- **原因**：消除 R2 多写者锁竞争、反向饥饿与回调期跨线程状态撕裂风险；保持所有修改路径统一经过同套事务机。
- **R3.1 演进关系**：依 **R31-D01** / **R31-D02** 彻底将 `BoundedKernelHost` 迁出 `Avls.Kernel` 并以排他 `KernelDriverLease` 约束宿主边界；依 **R31-D03** 增补单步后即时检测外部新输入（R31-F02）与双总预算（R31-F03）。

### ADR-D03：同刻 FIFO 与预测固定注册序，取消 `Microstep`
- **决策**：`WorkOrderKey` 仅包含 `(DueAt, OrderSequence)`，按时间升序与 FIFO 序号执行，移除 R2 的 `Microstep` 优先级分层；同刻多个预测按 `(predictorRegistrationOrder, returnOrder)` 固定顺序在同一边界草稿内执行。
- **原因**：确保跨运行实例完全可重放的确定性；强耦合原子约束通过联合事务（`Invoke`）而非队列优先级插队解决。
- **复核条件**：若出现真实领域必须依赖同刻优先级且联合事务无法合理表达的反例时再行评估。

### ADR-D04：全量重新预测与全量正区间演化
- **决策**：每次需要正时间推进时，基于最新 `BeforeRoot` 全量重算所有 `BoundaryPredictor`；每个正时间区间 `[From, To)` 调用全部 `IntervalEvolutionHandler`。首版不建设预测缓存、依赖追踪或失效图。
- **原因**：保证逻辑语义简洁无陈旧预测残留（见 F12），遵循直观语义。
- **复核条件**：在 L07 多尺度基准测试出现真实性能瓶颈后再引入按需或增量优化。

### ADR-D05：`Before` 积分、预测事务、可选末端协调与单次边界提交
- **决策**：正时间边界在同一草稿中依次执行：① 基于 `Before` 状态的区间演化积分；② 本边界选中的预测事务；③ 可选的显式 `BoundaryCoordinationHandler`；④ 纯最终约束并一次性提交 `Now = To`。
- **原因**：防止边界时刻刚发生的新条件倒算过去区间，同时确保新时刻的硬约束在提交前一次性成立。
- **R3.1 演进关系**：跨所有者公开预测在步骤 ② 前依 **R31-D08** 基于演化后 `CurrentState` 复核动态可用性，不可用时安全跳过而不污损边界。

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

## 二、R3.1 硬化与统一能力架构决策（R31-D01–R31-D11）

### ADR-R31-D01：将 `BoundedKernelHost` 拆出至独立生产程序集 `Avls.Hosting`
- **决策**：将并发有界宿主 `BoundedKernelHost` 及其配置 `BoundedKernelHostOptions` 从 `Avls.Kernel` 彻底迁出至独立生产程序集 `src/Avls.Hosting/`（仅 `<ProjectReference>` 指向 `Avls.Kernel`，零第三方包，零 `InternalsVisibleTo` 特权）。`KernelRuntimeOptions` 仅保留内核核心预算（`MaxPendingWork=4096`、`MaxSameInstantWork=256`、`MaxInvokeDepth=16`、`MaxStepsPerAdvance=1024`、`CommitHistoryCapacity=256`）。
- **原因**：物理隔离「纯单线程确定性事务机（`Avls.Kernel`）」与「多线程并发接入/队列/驱动循环宿主（`Avls.Hosting`）」，确保不需异步宿主的嵌入或纯确定性测试场景只依赖零依赖的 `Avls.Kernel`，并从编译边界杜绝宿主偷窥内核内部根或注册表。
- **验证锚点**：`Avls.Kernel.csproj` 零 `ProjectReference`/零 `PackageReference`；`Avls.Hosting.csproj` 仅引用 `Avls.Kernel`；`Avls.Kernel/Properties/AssemblyInfo.cs` 仅对 `Avls.Kernel.Tests` 开放内部可见性。

### ADR-R31-D02：排他窄驱动租约 `KernelDriverLease`
- **决策**：`KernelRuntime.AcquireDriverLease()` 以原子 `Interlocked.CompareExchange` 签发全实例唯一排他租约 `KernelDriverLease`。租约活跃期间，任何绕过该租约直接调用 `KernelRuntime` 写/驱动入口的尝试均被拒绝抛出 `InvalidOperationException`。租约仅暴露不透明预备包（`PreparedWorkRequest`）、`TryPrepare*`、`AdmitPrepared`、`Cancel`、`CancelAsAdmin`、`Step`（返回受限 `DriverStepResult`）、`TryClearFault`、`GrantExtraSameInstantWork`、`Close` 及只读诊断快照，绝不暴露内部 `CommitRoot`、`TransactionSession` 或 `TransactionRegistry`。
- **原因**：为内核外宿主提供足够完备、零权限旁路且可复用的驱动协议，彻底消除「宿主与直接调用方双驱动竞争」隐患。
- **复核条件**：任何需要新增宿主运维能力时，只能通过窄值对象扩展 `KernelDriverLease`，严禁暴露内部可变对象或为 `Avls.Hosting` 开启 `InternalsVisibleTo`。

### ADR-R31-D03：宿主安全点优先接纳（R31-F02）与异步推进双总预算（R31-F03）
- **决策**：
  1. `BoundedKernelHostOptions` 默认值定为：`MaxIngressQueueCapacity = 1024`、`MaxIngressAdmissionsPerBatch = 32`、`MaxAdvanceStepsPerHostSlice = 32`、`DefaultMaxStepsPerAdvanceRequest = 1024`、`DefaultMaxCommitsPerAdvanceRequest = 2048`。
  2. **R31-F02（单步后安全点优先接纳）**：切片阶段 B 每完成一步 `StepExecuted` 后立即检测 `_ingressQueue.Count > 0`，一旦有新外部输入到达队列便立即结束当前连续步进段、交还阶段 A 在紧邻的下一安全点优先接纳；同时每切片至少在有待推进任务时提供步进机会，维持双向公平。
  3. **R31-F03（双总预算）**：单次 `AdvanceToAsync(target, maxSteps?, maxCommits?, ct)` 同时受总步数（默认 1024）与总提交记录数（默认 2048，覆盖窗口内全部交错 `Admission`/`Cancel`/`Execute`/`ScheduledWork`/`RejectionSettlement`/`TimeBoundary` 提交）双重上限约束，到达任一上限即有界返回 `Completed`（若恰好 `Now == target && !HasDueWorkAtNow()`）或 `BudgetExhausted`。
- **原因**：解决高吞吐外部输入与长时模拟推进交错时的两大边界风险——防止外部模型/用户命令延迟跨越多步逻辑时间，同时防止高频接纳/取消使 `AdvanceReceipt.Commits` 列表无界膨胀。

### ADR-R31-D04：不可伪造外部主体 `ExternalPrincipalId`、受限客户端 `RuntimeClient` 与管理取消隔离
- **决策**：
  1. 在 K0 `Primitives` 引入与 `OwnerId` 类型独立的 `ExternalPrincipalId` 及统一值对象 `CallerPrincipal`（`None`/`Owner`/`External`/`RuntimeAdmin`），均绑定不可伪造的 `RuntimeScopeToken`。
  2. `KernelRuntime.CreateClient(ExternalPrincipalId / OwnerId)` 签发不透明 `RuntimeClient`（禁止包装 `RuntimeAdmin`）；`RuntimeClient` 仅暴露 `Discover`、`TryResolveExport`、`Query`、`QueryExport`，**绝不暴露** `GetSnapshot`、`GetPendingWorkSnapshot`、`ReadCommitHistory`、驱动权或管理员取消权。
  3. 外部命令、调度与普通取消统一要求传入绑定 `RuntimeClient`；`Cancel(client, workId)` 严格校验调用主体须为原签发者或目标事务所有者；仅在 `KernelRuntime`、`KernelDriverLease` 与 `BoundedKernelHost` 保留受信管理员入口 `CancelAsAdmin` / `SubmitCancelAsAdminAsync`。
- **原因**：防止外部插件或模型适配器伪造 `OwnerId` 越权，并确保受限外部实体无法绕过权限读取未授权全局状态或取消他人工作。

### ADR-R31-D05：默认私有 + 显式触发入口 `permissions` + 显式单导出与统一静态授权
- **决策**：
  1. `KernelRuntimeBuilder.RegisterTransaction` 取消 R3 的隐式 `TransactionPermissions.All` 默认参数，强制调用方显式声明入口触发位；所有已注册事务与查询默认私有不导出。
  2. 每个命令或查询定义至多通过 `ExportTransaction`/`ExportQuery`（或原子便捷包装 `RegisterTool`/`RegisterQueryTool`）创建一个全局名称唯一（不区分大小写防冲突、精确 Ordinal 查找）的公共导出 `ExportId`。
  3. 静态可见性默认为 `ExportVisibility.ExplicitGrantsOnly`（最小权限）；`ExportVisibility.RuntimeOwners` 仅对同实例注册 `OwnerId` 放行常规入口（不含跨所有者 `Predict`，且**绝不**自动对 `ExternalPrincipalId` 开放）。所有非所有者访问（含持有泄露强类型 `TransactionHandle` 的情形，R31-A02）必须同时满足：目标已导出 + 定义开放对应入口位 + 命中静态 `GrantAccess` / 可见性规则。
- **原因**：消除「拿到句柄即越权调用内部私有事务」的隐蔽权限漏洞，使强类型调用与公共导出调用遵循完全一致的最小权限安全基线。

### ADR-R31-D06：基于 .NET BCL `System.Text.Json` 的厂商无关有界结构化桥接
- **决策**：仅依赖 .NET BCL `System.Text.Json`（零第三方 JSON/Schema 库）实现深度不可变 `StructuredPayload`（默认物理上限 `StructuredPayloadLimits.Default`：64 KiB、深度 16、单对象 64 字段、单数组 128 项、单字符串 4096 字符，禁注释/尾随逗号/重复键）、严格执行的 `StructuredSchema`（默认 `AllowAdditionalProperties = false`，支持类型/必填/枚举/区间/长度/数组校验与 `ToJsonSchemaString()` 导出）以及装配期显式注册的 `IStructuredCodec<T>`（含 `UnitStructuredCodec` 与 `DelegateStructuredCodec<T>`）。严禁按调用方类型名反射激活对象；若命令已修改草稿状态后输出结构化编码抛出异常，依 **R31-E02** 立即投毒整根回滚。
- **原因**：在不破坏 `Avls.Kernel` 零第三方依赖与语义失明的前提下，让外部模型/脚本/协议适配器能以统一、安全、严格验证的结构化契约发现与调用内核能力。

### ADR-R31-D07：纯只读动态可用性谓词与全链路防 TOCTOU 复核
- **决策**：公共导出可选绑定纯同步只读谓词 `AvailabilityPredicate(IReadOnlyStateView state, AvailabilityContext context)`（`state` 绑定到能力提供者 `Owner` 并在退出后立即吊销，且处于 `ICallbackScopeTracker` 重入防线内）。除在目录发现（`Discover` / `DiscoverExports`）中过滤外，还必须在**公共 `Schedule` 接纳期**以及**实际执行期**（`StepExecutor` 执行到期工作、事务内 `Invoke`/`TryInvokeExport`/`Schedule`/`Query` 及外部 `Query`）基于当前权威状态或草稿 `CurrentState` 复核可用性，彻底消除发现与执行间的 TOCTOU 窗口。返回 `false` 走普通拒绝/不可用回执（命令执行期以 `CAPABILITY_UNAVAILABLE` 结算消费）；谓词抛异常、越权读取或非法重入视为插件协议错误直接投毒/故障，绝不折算为 `false`。
- **原因**：防止过期的外部决策在世界状态变化后误触发不再合法的操作，同时严格区分「正常业务不可用」与「插件代码缺陷」。

### ADR-R31-D08：预测器所有者鉴权（R31-A05）与跨所有者公开预测安全跳过
- **决策**：
  1. `BoundaryPlanner` 校验每个候选时以预测器注册 `OwnerId` 作为真实调用主体核验 `CapabilityAccessModes.Predict` 授权：触发自身事务直接放行；触发其他所有者事务时，目标**必须已显式导出**、拥有针对该预测器所有者的**显式 `GrantAccess(..., CapabilityAccessModes.Predict)`**（不随 `ExportVisibility.RuntimeOwners` 自动开放），且目标默认拒绝策略必须为 `RejectionPolicy.Consumable`（并禁止覆写为 `MustSucceed`）。
  2. 在时间边界事务中，全部 `IntervalEvolutionHandler` 执行完毕后，若选中预测属于跨所有者公开预测，`StepExecutor` 基于演化后 `CurrentState` 复核其 `Predict` 动态可用性；若此时已不可用（返回 `false`），**安全跳过该预测动作**并在回执诊断中说明，继续正常提交该时间边界（仅当可用性谓词发生协议违规时才投毒进 `Faulted`）。
- **原因**：既堵住预测器越权触发他人私有事务的漏洞，又避免跨所有者公共条件在区间演化中被先发生的状态变化自然解除时把整个时间边界误判为系统崩溃。

### ADR-R31-D09：一等公民同步只读查询（`QueryHandle` / `QueryContext`）
- **决策**：引入与 `TransactionHandle` 对称的一等公民同步只读查询体系（`QueryToken`、`QueryHandle<TArgs, TResult>`、`QueryContext`、`QueryReceipt<TResult>`、`StructuredQueryReceipt`），支持外部经 `RuntimeClient` 在最新已提交不可变快照上无锁并发执行，也支持在活跃事务内经 `ctx.Query` / `ctx.QueryExport` 在草稿 `CurrentState` 上读取同事务先前写入。查询零提交、零时间推进、零同刻预算消耗、双向深度隔离且禁止写入/调度/重入。
- **原因**：为外部客户端与跨所有者协作提供受权、可控粒度、无副作用的数据观测通道，替代向外部暴露全量 `StateSnapshot` 的粗放做法。

### ADR-R31-D10：执行帧三身份模型（`Origin` / `Caller` / `Owner`）与无隐式权限继承
- **决策**：`TransactionContext` 明确区分三个作用域绑定身份：`Owner`（当前帧拥有写权与取消权的领域所有者）、`Caller`（直接调用当前帧的 `CallerPrincipal`）与 `Origin`（发起顶层事务的原始根 `CallerPrincipal`，仅用于审计溯源，**绝不构成权限传递或隐式继承**）。同步 `Invoke` 进入子帧时，子帧 `Caller` 自动设为外层帧 `Owner`，`Origin` 保持不变；`WorkIssuer` 同步记录 `Principal`、`Origin`、`IsPublicPath` 与 `ExportId`。
- **原因**：清晰支撑多跳联合事务与外部触发链路的审计溯源，同时杜绝混淆代理人（Confused Deputy）权限提权问题。

### ADR-R31-D11：线程级回调重入投毒与无关线程并发竞争隔离（R31-F04）
- **决策**：通过 K0 内部接口 `ICallbackScopeTracker`（由 `KernelRuntime` 按托管线程 ID 维护回调栈实现）在进入事务帧、区间演化、边界预测、纯最终约束、只读查询与动态可用性谓词时压入违规投毒回调，退出时在 `finally` 弹出。`KernelRuntime` 驱动守卫据此严格区分两类违规：
  1. **同线程活跃回调重入**：先投毒该线程上全部活跃回调作用域，再抛出 `InvalidOperationException`（即使被回调 `catch` 也绝不提交污染草稿）；
  2. **无关线程并发竞争或绕过活跃 `KernelDriverLease`**：直接向非法调用线程抛出 `InvalidOperationException`，**绝不毒化**合法驱动线程正在执行的事务。
- **原因**：修复粗粒度全局锁/标志无法区分「恶意/误用重入」与「外部无关线程误调用」的缺陷，保证合法驱动线程的事务完整性不受无关竞争线程破坏。

---

## 三、R2 淘汰机制与删除清单

为消除旧设计复杂度并修复已知静态审阅缺陷，以下 R2 目录与机制已从工作区永久移除（Git 历史保留于基线提交 `4b3001db238c1b9d37d6102fbef7b2a3ce7927d0` 之前）：

| 已移除 R2 机制/目录 | 位置 | 移除依据 |
|---|---|---|
| `Messaging` 子系统与 `StateChangeRule`（R06） | `src/Avls.Kernel/Messaging/*` | 属于 DEFER 的自动反应式传播机制；R3/R3.1 改为显式 `Dispatch.Invoke` / `Schedule` 与公共能力导出（D06） |
| `ParticipantId` 双重身份体系 | `src/Avls.Kernel/State/RuntimeIdentity.cs` | 合并为单一 `OwnerId`（D01），外部主体另由 `ExternalPrincipalId` 隔离（R31-D04） |
| 嵌套候选事务（`TryInvokeCandidate` / 局部回滚） | `src/Avls.Kernel/Transactions/*` | 取消复杂嵌套回退状态机，统一为单草稿同步 `Invoke` 与顶层整根原子提交（D06） |
| `Microstep` 优先级与 `FixedSamplingGrid`（R05） | `src/Avls.Kernel/Scheduling/*` | 移除微步分层与固定采样网格，改为 `(DueAt, OrderSequence)` FIFO 与外部注册预测/正区间演化（D03、D04） |
| `OrderedBlocked` 阻塞双索引与取消墓碑 | `src/Avls.Kernel/Transactions/PendingWorkIndex.cs` | 故障项直接保留于 `PendingWork` 阻断推进；`Cancel` 执行物理删除，零墓碑累积（D08） |
| 多写者并发锁协调器（`IngressCoordinator`） | `src/Avls.Kernel/Runtime/*` | 替换为单逻辑驱动者 `KernelRuntime` + 排他窄租约 `KernelDriverLease` + 独立程序集 `Avls.Hosting`（D02、R31-D01、R31-D02） |
| 旧 R2 样例与 L0–L3 历史文档 | `samples/Avls.Kernel.DeviceDemo/*`、`docs/history/*`、旧 `docs/architecture/*` 与 `docs/dev/*` | 防止新旧四层规格混用；由 R3/R3.1 架构文档、参考样例及七份八要素模块手册替代 |
