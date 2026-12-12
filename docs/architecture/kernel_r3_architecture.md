> **历史基线，已由 [Kernel R4 与 Framework V1](../architecture/kernel_r4_architecture.md) 替代。** 旧存储、泛型句柄、默认读权、结构化执行链、项目依赖及示例只对应当时的源码。当前接口见 [迁移指南](../dev/r4_migration.md)。

# AVLS Kernel R3.1 总体架构规格

- **版本**：Kernel R3.1（在 R3 v1.0 基线上完成宿主拆分、统一能力导出与鉴权、一等公民查询及并发安全硬化）
- **工程基线**：`.NET 9.0` · 双生产程序集：`Avls.Kernel`（零 `ProjectReference`、零 `PackageReference`）+ `Avls.Hosting`（仅引用 `Avls.Kernel`，零第三方包）
- **定位**：一个由外部驱动、具有唯一模拟时间 `Now`、权威隔离状态、统一原子事务与受权公共能力契约的语义失明运行机器。

---

## 1. 设计边界与非目标

### 1.1 强制架构约束（MUST）
1. **内核零依赖 + 独立外围宿主双程序集边界（R31-D01）**：
   - `Avls.Kernel` 仅依赖 .NET BCL（含 `System.Text.Json`），零 `ProjectReference`、零 `PackageReference`、零 `InternalsVisibleTo("Avls.Hosting")`，保持纯粹的单逻辑驱动事务机。
   - `Avls.Hosting` 作为独立内核外宿主程序集，仅通过 `Avls.Kernel` 公开的排他窄租约 `KernelDriverLease` 驱动运行实例，隔离多线程外部并发接入与单驱动内核。
2. **彻底语义失明**：`Avls.Kernel` 与 `Avls.Hosting` 内部禁止出现任何具体人生、设备或 LLM 厂商领域概念（Health、Work、Sports、Economy、Attention、Behavior、Perception、Cognition、Personality、Emotion、Motivation、Memory、Resources、Activities、LLM Provider/Prompt 等）。即使删除所有人生模拟代码，二者仍可独立运行非人生模拟。
3. **唯一逻辑时间（`Now`）**：每个 `KernelRuntime` 实例由 K0 持有唯一 `LogicalInstant Now`，仅能通过外部显式 `Step` / `AdvanceTo`（或经 `KernelDriverLease` / `BoundedKernelHost`）推进。禁止使用墙钟（`DateTime.Now`、`DateTimeOffset.Now`、`TimeProvider`）、自走定时器或全局 Tick 脉冲广播。
4. **不跳过任何必要时间边界**：`AdvanceTo(target)` 仅表示推进目标上限，而非直接跳转。内核必须在每个边界停靠在 `min(target, earliest scheduled work, earliest valid prediction)`。
5. **默认私有 + 显式公共能力契约与统一鉴权（R31-D04–D09）**：
   - 事务与只读查询注册默认私有且必须显式声明触发入口 `TransactionPermissions`；非所有者（其他 `OwnerId` 或 `ExternalPrincipalId`）只能访问显式导出的公共能力并同时通过静态授权、Schema 校验与动态可用性复核。
   - 外部插件或模型适配器仅持有绑定单一主体的受限 `RuntimeClient`，无法获取全量快照、待处理工作表、驱动权或管理员取消权。
6. **双向深度隔离、防重入投毒与竞态隔离（R31-F04）**：状态槽位值、事务/查询入参、返回值及结构化载荷均经严格隔离校验；通过 `ICallbackScopeTracker` 精确区分「同线程活跃回调重入（立即投毒当前作用域）」与「无关线程竞争（仅拒绝调用线程，绝不污染合法事务）」。

### 1.2 明确非目标（DEFER — 禁止实现）
- 通用 `EventBus`、全局 Tick / 脉冲广播、反应式状态变化路由（`StateChangeRule` / R06）、事务内自动依赖发现引擎。
- 内核内置 `Activity`、`Process`、`Operation`、`Attention`、`Resources` 账本/求解器、或 LLM/Prompt/Memory/Cognition 子系统。
- 基于外部输入类型名的反射动态激活、第三方 JSON/Schema/DI 框架、通用 ECS、ODE 求解器、预测缓存与失效依赖图、`FixedSamplingGrid`、`Microstep`。
- 嵌套候选事务（`TryInvokeCandidate`）、savepoint、多写者并行冲突提交、插件动态卸载、分布式事务、永久 Event Store、磁盘持久化与跨进程崩溃恢复。

---

## 2. 总体分层与无环依赖 DAG（R3.1）

```mermaid
flowchart TD
    subgraph Outer["内核外应用与适配层"]
        APP["Life Core / 业务插件 / 设备模拟 / 外部决策适配器<br/>（受限访问经 RuntimeClient，管理接入经 BoundedKernelHost）"]
        HOST["Avls.Hosting（独立宿主程序集 · 仅引用 Avls.Kernel）<br/>BoundedKernelHost · BoundedKernelHostOptions"]
        APP --> HOST
        APP --> E
    end

    subgraph Kernel["Avls.Kernel（核心零依赖程序集 · 仅依赖 .NET BCL）"]
        subgraph K1["K1 — Simulation Runtime（模拟运行层）"]
            E["Runtime.Execution<br/>KernelRuntimeBuilder · KernelRuntime · KernelDriverLease · RuntimeClient · StepExecutor"]
            S["Runtime.Scheduling<br/>BoundaryPlanner · PredictionCandidate · 演化/预测/协调委托"]
            D["Runtime.Dispatch<br/>CapabilityCatalog · StructuredPayload/Schema/Codec · QueryHandle/Context · DispatchExtensions"]
            E --> S
            E --> D
            S --> D
        end

        subgraph K0["K0 — Atomic Foundation（原子基础层）"]
            T["Foundation.Transactions<br/>CommitRoot · PendingWorkIndex · TransactionContext(Origin/Caller/Owner) · ICallbackScopeTracker"]
            V["Foundation.State<br/>StateRegistry · StateStore · Direct/Codec 隔离 · StateSnapshot"]
            P["Foundation.Primitives<br/>LogicalInstant/Interval · Revision · OwnerId · ExternalPrincipalId · CallerPrincipal · ExportId · QueryToken · WorkId"]
            T --> V
            T --> P
            V --> P
        end

        D --> T
        S --> T
        E --> T
    end

    HOST -->|"仅经排他窄租约 KernelDriverLease"| E
```

### 严格依赖顺序（由 `ArchitectureBoundaryTests` 源码 + 反射双重门禁验证）

| 程序集 / 层级 | 命名空间 | 允许依赖的内部命名空间 / 程序集 |
|---|---|---|
| `Avls.Kernel` · K0 | `Avls.Kernel.Foundation.Primitives` | **无**（仅 BCL） |
| `Avls.Kernel` · K0 | `Avls.Kernel.Foundation.State` | `Foundation.Primitives` |
| `Avls.Kernel` · K0 | `Avls.Kernel.Foundation.Transactions` | `Foundation.Primitives`, `Foundation.State` |
| `Avls.Kernel` · K1 | `Avls.Kernel.Runtime.Dispatch` | `Foundation.Primitives`, `Foundation.State`, `Foundation.Transactions` |
| `Avls.Kernel` · K1 | `Avls.Kernel.Runtime.Scheduling` | `Foundation.Primitives`, `Foundation.State`, `Foundation.Transactions`, `Runtime.Dispatch` |
| `Avls.Kernel` · K1 | `Avls.Kernel.Runtime.Execution` | `Foundation.Primitives`, `Foundation.State`, `Foundation.Transactions`, `Runtime.Dispatch`, `Runtime.Scheduling` |
| `Avls.Hosting` · Host | `Avls.Hosting` | 仅公开引用 `Avls.Kernel`（无内部可见性特权）+ BCL |

`Avls.Kernel` 内部保持**零可变静态字段**，所有身份、句柄、导出与权限均通过私有引用对象 `RuntimeScopeToken` 严格绑定到具体运行实例。

---

## 3. 核心机制（R3.1）

### 3.1 身份、主体与受限客户端模型
- **`OwnerId` 与 `ExternalPrincipalId`**：`OwnerId` 表示运行实例内部领域权威（拥有状态写权与事务执行帧权）；`ExternalPrincipalId` 表示外部授权主体（宿主操作者、脚本或模型适配器）。二者通过 `CallerPrincipal` 统一承载于执行帧、工作签发记录与静态授权表，类型互不混淆。
- **执行帧三身份（`Origin` / `Caller` / `Owner`，R31-D10）**：`TransactionContext` 分别暴露当前帧写权主体 `Owner`、直接调用主体 `Caller` 与根触发主体 `Origin`。`Origin` 仅作审计溯源，**绝不构成权限继承**。
- **受限 `RuntimeClient`（R31-D04）**：由 `KernelRuntime.CreateClient(...)` 签发，仅暴露 `Discover`、`TryResolveExport`、`Query`、`QueryExport`（全部在最新已提交根上无锁只读执行），绝不暴露全量 `StateSnapshot`、待处理工作表、驱动入口或管理员取消权。
- **防 ABA `WorkId` 与 `WorkOrderKey` 分离**：`WorkId` 永不复用；调度排序仍由 `(LogicalInstant DueAt, long OrderSequence)` 严格 FIFO 决定。取消权限区分普通 `Cancel(client, workId)`（仅原签发者或目标所有者）与受信 `CancelAsAdmin(workId)`。

### 3.2 统一导出、静态授权、动态可用性与只读查询
- **显式公共导出与结构化契约（R31-D05/D06）**：命令与查询默认私有；每个定义至多导出一个具有唯一 `PublicName`、必填 `StructuredSchema` 与装配期显式 `IStructuredCodec<T>` 的公共能力（`ExportId`）。`StructuredPayload` 施加物理上限（默认 64 KiB / 深度 16 / 64 属性 / 128 数组项 / 4096 字符），`StructuredSchema` 在解码前强制执行严格字段/类型/范围/枚举校验，杜绝未知字段注入与反射激活。
- **静态授权 + 动态可用性全链路一致（R31-D07）**：
  - 静态权限取「定义入口位 ∩ 静态授权（所有者自调 / `RuntimeOwners` 常规入口 / 显式 `GrantAccess`）」；私有未导出定义绝不能被跨所有者句柄调用（R31-A02）。
  - 动态 `AvailabilityPredicate(IReadOnlyStateView, AvailabilityContext)` 在目录发现、公共 `Schedule` 接纳期、到期工作执行期、事务内 `Invoke`/`Schedule`/`Query` 与外部 `Query` 全链路评估，彻底消除 TOCTOU；正常返回 `false` 走拒绝/不可用，谓词异常/越权/重入按协议故障投毒。
- **一等公民只读查询（R31-D09）**：`QueryHandle<TArgs, TResult>` 与 `QueryContext` 支持外部快照并发查询与事务内 `CurrentState` 查询，零提交、零时间推进、零同刻预算消耗、双向隔离。

### 3.3 六阶段 `Step(target)` 与跨所有者公开预测安全跳过
每次 `Step(target)` 至多发布一次提交根：
1. **守卫与状态检查**：按 R31-F04 顺序校验：同线程活跃回调重入（投毒并抛出）→ 独占 `KernelDriverLease` 排他校验 → 无关线程并发竞争拒绝（不毒化合法事务）→ `Closed`/`Faulted` 状态返回 → `target >= Now` 校验。
2. **到期工作执行（`DueAt <= Now`）**：校验同刻连续工作预算，取 `(DueAt, OrderSequence)` FIFO 首项：
   - 进入目标 handler 前以原签发主体与路径复核静态授权与动态可用性（公共能力不可用时绝不进入 handler，按 `CAPABILITY_UNAVAILABLE` 走 `RejectionSettlement` 消费，R31-A06/A08）；
   - 若为结构化公共导出工作，提交前完成返回值编码（编码失败按 R31-E02 投毒回滚整根）；
   - `Committed` 原子发布新根；`Consumable` 显式拒绝发布 `RejectionSettlement` 根；`MustSucceed` 拒绝或任何投毒故障保留 `BeforeRoot` 与该工作项并置为 `Faulted`。
3. **目标已达判断**：无到期工作且 `Now == target` 返回 `Completed`（零虚假提交）。
4. **全量边界预测与所有者鉴权**：调用全部 `BoundaryPredictor`（视野 `horizon = min(target, earliest scheduled work)`），受 `ScopedReadOnlyStateView` 与 `ICallbackScopeTracker` 保护；非短路校验所有候选的时刻、参数隔离与预测器所有者 `Predict` 权限（R31-A05：跨所有者须显式 `GrantAccess(..., Predict)` 且目标为 `Consumable`）。
5. **统一时间边界提交（`[From, To)` 正区间）**：在 `ProposedNow = To` 的单一边界草稿上依次运行：
   - 全部 `IntervalEvolutionHandler`（基于 `Before` 积分过去区间）；
   - 同刻选中预测事务：对跨所有者公开预测，先在演化后的 `CurrentState` 上复核 `Predict` 动态可用性，不可用时**安全跳过**而不触发边界故障（R31-D08）；
   - 可选 `BoundaryCoordinationHandler` 与全部纯最终约束 `TransactionValidationView`。
6. **原子提交与失败停机**：成功则一次性发布 `Now = To` 并重置 `SameInstantWorkCount = 0`；失败则整根回滚（`Now = From`）并进入 `Faulted`。

### 3.4 独立宿主 `BoundedKernelHost`（`Avls.Hosting`）
- 通过 `KernelDriverLease` 独占驱动运行实例，暴露强类型与公共导出异步提交（`SubmitExecute*`、`SubmitSchedule*`、`SubmitCancel*`）、双总预算 `AdvanceToAsync`（默认 `1024` 步 / `2048` 提交，R31-F03）、`PumpOnce`、受切片门锁保护的 `TryClearFault` / `GrantExtraSameInstantWork` 与无 AB-BA 死锁的 `CloseAsync`。
- 阶段 A 有界接纳（默认 32 条）与阶段 B 步进交替执行，且阶段 B 每完成一步即刻检查外部输入队列（R31-F02），发现新输入立即让渡至下一安全点优先接纳；排队取消执行 O(1) 物理节点移除与载荷清理（F20）。

---

## 4. 失败、拒绝与恢复语义

| 状态 / 结果 | 语义 | 对权威提交根的影响 |
|---|---|---|
| `Committed` | 业务事务或时间边界成功通过所有约束（与可选结构化输出编码） | 原子发布完整新根，`Revision + 1` |
| `Rejected`（`Consumable` / `CAPABILITY_UNAVAILABLE`） | 无协议故障下的显式业务拒绝或执行期公共动态不可用 | 业务草稿丢弃；单独提交 `RejectionSettlement` 消费该 `WorkId` |
| `Rejected`（`MustSucceed`） | 必要事务被显式拒绝 | 保留 `BeforeRoot` 与待处理工作，Runtime 进入 `Faulted` |
| `Faulted` | 未捕获异常、越权、隔离/结构化编码失败、可用性谓词违规、约束失败、重入/逃逸、溢出 | 投毒优先级高于业务拒绝；保留 `BeforeRoot`，停止推进，需经 `KernelRuntime.TryClearFault` 或宿主 `BoundedKernelHost.TryClearFault` 诊断恢复 |
| `BudgetExhausted` | 达到 `MaxStepsPerAdvance`、宿主双总预算（`maxSteps`/`maxCommits`）、`MaxSameInstantWork` 或队列上限 | 已提交进度保留，剩余工作保留 |
| `Cancelled` | 合法权限取消待执行实例（或宿主排队请求被 `CancellationToken` O(1) 物理移除） | 已接纳项物理删除并发布 `Cancel` 提交；排队项零提交物理回收 |
| `Closed` | 运行时或宿主已关闭 | 不可逆终止，拒绝新修改，保留可读快照与未决工作诊断信息 |

---

## 5. R3 → R3.1 升级迁移说明

1. **宿主程序集迁移**：原位于 `Avls.Kernel.Runtime.Execution` 的 `BoundedKernelHost` 已迁至独立程序集 `Avls.Hosting`（命名空间 `Avls.Hosting`），宿主队列与切片预算迁至 `BoundedKernelHostOptions`。不需要并发宿主的纯确定性工程仅引用 `Avls.Kernel` 即可。
2. **显式触发入口权限**：`KernelRuntimeBuilder.RegisterTransaction` 不再提供隐式 `TransactionPermissions.All` 默认值，需按最小权限显式传入 `ExternalExecutable` / `InternalInvokable` / `Schedulable` / `Predictable` 组合。
3. **绑定主体客户端接入**：外部调用 `Execute`、`Schedule`、`Cancel` 须先由 `runtime.CreateClient(ExternalPrincipalId / OwnerId)` 签发 `RuntimeClient`；管理员强制取消请显式调用 `CancelAsAdmin` / `SubmitCancelAsAdminAsync`。
4. **跨所有者调用显式导出与授权**：非所有者通过强类型句柄或公共名称调用他人事务/查询/预测前，提供方须显式 `ExportTransaction` / `ExportQuery`（或 `RegisterTool` / `RegisterQueryTool`）并通过 `GrantAccess`（或 `ExportVisibility.RuntimeOwners`，不含跨所有者 `Predict`）授权。
5. **宿主托管故障恢复**：宿主接管独占驱动租约后，请通过 `host.TryClearFault(out diagnostic)` 与 `host.GrantExtraSameInstantWork(allowance)` 执行恢复与放宽预算，不要直接绕过宿主调用 `runtime` 写接口。
