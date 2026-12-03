# AVLS Kernel V2：彻底语义失明的通用交互运行时

> 状态：设计提案，待审议；并非已实现的规格。基线：main @ 6e151d2e933e18d300d3715bfb9534dfb67c2753。
> 配套：[Life Core 注意力与活动机制设计](life_attention_design_proposal.md)。
> 范围：M1 重构及与 M2 持久化的衔接。本文不规定核心插件的发布、兼容性生态、跨版本替换协议，也不要求立即实现全部可选服务。
> 与旧稿关系：审议通过后，本提案优先于旧 [kernel_design_spec](kernel_design_spec.md)、[event_and_kernel_boundary_spec](event_and_kernel_boundary_spec.md) 中冲突的内核边界和 [Step 2](dev/kernel_step_2_suggestions.md) 的实现建议；旧稿保留为历史设计，实际代码在独立实现 PR 中迁移。

## 1. 目标与不变量

AVLS Kernel 是一个可独立运行的通用交互式运行时，而非人生模拟引擎。删除全部人生模拟核心插件及业务插件，宿主仍能启动、推进可选时钟、接收通用命令、读取状态、注册和释放任务/资源、关闭与恢复。空系统不应自行产生人物、饥饿、思考、活动、意识、LLM 请求或生活事件。

三层职责：

| 层 | 负责 | 不负责 |
| --- | --- | --- |
| Kernel | 时间、状态一致性、消息、通用长期任务、资源账本、调度执行、生命周期 | 人类行为规则、世界语义、注意力和认知 |
| Life Core | 定义世界及个体、活动、注意力、感知、人格、经济等领域模型及策略 | 绕过内核的资源与状态不变量 |
| Content | 具体活动、职业、媒体、消息、场所及领域扩展 | 自行定义与共享领域契约冲突的规则 |

核心插件 + 内核构成常规系统；业务插件可依赖官方领域契约；深度作者可替换核心插件并自行承担不兼容的后果。本提案不要求核心插件具有特殊 CLR 权限。宿主只需将必要的操作能力授予明确的运行时协调者。

准入判断：一个机制能否在删除 Life Core 后独立测试和使用？是否拥有跨场景的不变量？是否已存在实际用例？不能仅将 Survival 改名为 Tier2 以掩盖策略依赖。反过来，也不能因为某机制在其他系统可能有用，就提前将其放进内核。

### 1.1 明确不做

- 内核不定义人类资源维度、Maslow 档位、注意力屏障、人格、感知等级或自动恢复意愿。
- 不把 LLM、单意识焦点、六段式 Prompt 或 1:1 流速设为内核运行前提。
- 不要求所有插件交互都通过广播事件；命令、查询、事务内协调是不同机制。
- 不构造通用规则语言、全功能 ECS、分布式消息系统、任意 DAG 调度引擎或不可信 DLL 沙箱。
- M1 不实现通用持久化数据库、热替换和完整插件 SDK；保留对后续实现的明确契约。

## 2. 架构与唯一协调权

```mermaid
flowchart TD
    H[Host / Composition Root] --> R[Runtime Coordinator]
    P[Registered modules] --> R
    I[External input] --> R
    R --> T[Clock / Timers]
    R --> S[State / Transaction]
    R --> A[Operation lifecycle]
    R --> L[Resource ledger]
    R --> Q[Execution queue / Lease]
    R --> O[Committed outbox]
    O --> B[Fact bus / observers]
    Q --> E[Async executors]
    E --> I
    S -. checkpoint .-> D[Storage adapter M2]
```

依赖方向：Kernel 只能引用通用契约，不引用 Life Core、具体内容或 LLM SDK；Host 负责装配；Life Core 可以调用内核。Life Core 可选择状态中心混合模拟，也可构造纯事件驱动应用。Runtime Coordinator 是单个运行实例内的逻辑写入权威，不是承载所有策略的 God Object。各模块仍各自维护独立私有状态与计算逻辑。

建议 M1 以单写者（single writer）/串行命令队列为默认模型。并发外部输入及异步执行结果统一进入队列；读取只读快照可并行。不得在写入事务或协调器锁内等待外部 I/O、LLM、另一个排队命令或可能重入的订阅者。模块间同一步协调用同步、确定性、有限时长的事务处理程序；回调若需后续命令，应提交后排队而不是同步等待。

领域协调者通过注册阶段处理器或事务内调用进行策略计算。内核可提供有限、有序的阶段注册和事务入口，不需要知道阶段是生理还是认知。阶段依赖在启动时检查无环；同阶段顺序使用显式顺序与稳定 ID，不能依赖程序集加载顺序。

## 3. 时间与模拟步进

区分以下时间：

- 实际单调时间：防抖、超时、执行耗时。不可用于领域时间进度。
- 逻辑时间：计时器、任务时间戳、确定性模拟。宿主可选择手动、实时或加速推进。
- UTC 墙钟：审计与恢复对齐，可跳变，不作为单调时长的依据。

统一逻辑区间为 [t0,t1)，先依据 t0 已提交的分配及状态推进该区间，再处理 t1 的外部输入、到期计时器与边界转换，计算下一段分配。若输入发生在区间内部，应切分到该逻辑边界；不可使用 t1 的新状态倒算整段进度。相同时间的命令按明确优先序与入队序号稳定排序。迟到外部输入保留发生时间及接收时间，默认于当前边界生效，不自动修改过去。推进跨度上限由宿主配置，防止长时间跳步跳过计时器与完成边界。

建议接口（名称为指导，非冻结 API）：

```csharp
public interface IRuntimeClock
{
    DateTimeOffset Now { get; }
}
public interface IRuntimeStepper
{
    ValueTask AdvanceToAsync(DateTimeOffset target, CancellationToken ct);
}
public interface ITimerScheduler
{
    TimerId Schedule(TimerSpec spec);
    bool Cancel(TimerId id);
}
```

TimerSpec 具有 Owner、稳定 ID、DueAt、可选周期与显式 missed-tick 策略（FireOnce / CatchUp / Skip）。重复调度以原计划锚点为准。处理程序必须轻量、可重复测试。实时输入不必等下一分钟 tick 才处理。空闲时无领域处理器也可推进时间。逻辑时间不允许倒退；恢复不得把时间跨度默认为某种人生安全规则。

## 4. 状态、事务与事实事件

### 4.1 权威状态

每个状态对象只有一个写入所有者、稳定 Key 与版本。内核管理通用状态快照和协调事务，不解释字段的业务含义。M1 可以采用内存状态仓库、不可变记录及 copy-on-write，不需要设计通用数据库查询语言。

命令在基于已提交版本的事务中验证并暂存状态、任务变更、资源分配和待发布事实。全部验证成功后整体提交；失败、取消、异常必须回滚未提交的变更。尤其不能让多个 CommitAsync 顺序修改真实状态后再期待 SQLite 检查点弥补部分提交。事务前置检查不得产生不可撤销副作用。外部 I/O 在提交后执行，并带幂等键；无法回滚的外部行为用显式补偿/失败状态表示。

建议机制：

```csharp
public interface IRuntimeTransaction
{
    long BaseRevision { get; }
    // Scoped immutable state access and staged updates.
    // Stage operation changes, resource allocation and outbox records.
}
public interface ICommandDispatcher
{
    ValueTask<CommandResult> ExecuteAsync(CommandEnvelope command, CancellationToken ct);
}
```

内核提供命令 ID、预期版本、请求所有者及结果（Success / Rejected / Conflict / Fault）。必需命令无处理者必须拒绝，不得默认为成功；可选 veto hook 无订阅者可以通过。查询返回标注 revision 的快照，不能改写状态。跨模块协作若需原子性，必须在同一事务内协调，或显式建模为多步工作流，不可假设多个异步消息自然形成事务。

### 4.2 事实不是请求，也不是感知

通用 FactEvent 仅保留事件 ID、来源、Topic、发生逻辑时间、提交序号、可选因果/关联 ID、版本化载荷；移除 WakeupLevel、Urgency、IsVisibleToAi、AiSummary。内核事件命名空间保留给生命周期等技术事实。载荷应递归不可变或明确复制/序列化；FrozenDictionary 只冻结外层不足以实现深度不可变。来源身份由宿主授予的 scoped context 绑定，而不是信任调用者传入字符串。

提交成功后按稳定顺序发布事实。订阅者读取已提交快照，故障隔离并审计；不得在事实回调中直接修改共享内存或等待持锁的命令。内部必须协调的工作不通过异步广播来完成。因果链设保护（深度/每批预算/循环诊断），避免递归无限发布。

M1 可以采用进程内 outbox；M2 将状态快照、事务标识与持久 outbox 一起提交，支持至少一次交付及订阅者幂等。不要承诺 exactly-once 外部副作用。事件日志可用于审计与诊断，不自动等同于完整事件溯源；若领域选择事件溯源，应保证该状态的事件是唯一权威来源。

## 5. 通用长期任务（Operation / Span）

长期任务只表示具有可追踪生命周期、可选进度及资源占用的一段运行过程。保留 Span 名称亦可，但移除绑定人类注意力的行为。

### 5.1 最小状态机

| 状态 | 含义 |
| --- | --- |
| Pending | 已创建，尚未实际执行 |
| Running | 当前执行条件满足 |
| Paused | 暂停，仍可恢复 |
| Completed | 正常终结 |
| Cancelled | 取消或被终结 |
| Faulted | 不可继续的执行错误 |

终态不可逆。创建/启动、暂停、恢复、完成、取消、失败均为明确命令；重复命令按 ID 幂等处理。每次转换记录原因、时间、版本与因果 ID。暂停不是终结；新任务申请资源冲突时默认拒绝或进入 Pending，由外部策略提出暂停/降级/终结计划。不得仅因同组而自动终结旧任务。

区分生命周期与领域执行模式：Foreground、Background、Degraded 是 Life Core 的领域状态，不是 Kernel 状态枚举。内核仅记录实际任务是否执行、资源分配与通用测量值。某任务暂停时其他独立任务可继续推进。

### 5.2 时间与进度

- StartedAt / TerminatedAt：逻辑时间戳。
- ActiveDuration：Running 状态的实际逻辑时间累计。
- WallDuration：自启动至当前或终态的逻辑时间。
- Progress：可选的带单位/版本的领域提交值，不能默认等于 ActiveDuration。
- CompletionCondition：外部策略决定完成；可使用通用计时器或明确的目标数量辅助实现。

无固定 PlannedMinutes 必填要求。原 PlannedEndSimAt 可变为可选估计，不当作永久完成时刻。对暂停的活动是否保留某些资源，由分配方案明确决定；终结时必须释放全部所属账本占用。内核不解释进度为工时、播放位置或认知产出。

M1 不需要内核执行任意用户提供的连续微分方程；允许领域在每个确定性步进边界提交 progress delta，并校验终态、有限数值、版本与定义单位。进度是否单调由所选进度契约定义；默认累计量不得为负。任务 ID 与领域对象 ID 分离；领域可将多个任务关联同一对象。不得因为 LLM 执行完毕就自动恢复所有暂停任务。

## 6. 通用资源账本

### 6.1 抽象

ResourceId 是受注册管理的稳定、不透明标识；可包含所有者与作用域。注册者定义容量类型与单位，普通任务不能通过临时字符串隐式创建资源。

- 独占资源：容量 1，整数分配。
- 离散计数资源：非负整数容量与分配。
- 连续容量资源：非负有限数值，统一量化/精度约定。

使用整数固定刻度（如 basis points）可避免浮点边界分歧；若使用 double 则拒绝 NaN/Infinity，并采用统一容差与比较规则。0 容量合法。内核不定义任何人类资源名称或默认容量。注册者可提供容量变更权限；普通申请者只能操作自己的任务/申请，跨任务重分配由获得协调权限的策略提交。

```csharp
public record ResourceDefinition(ResourceId Id, ResourceKind Kind, decimal Capacity);
public record ResourceAllocation(OperationId Operation, ResourceId Resource, decimal Amount);
public record AllocationPlan(long ExpectedRevision,
    IReadOnlyList<AllocationChange> Changes,
    IReadOnlyList<CapacityChange> CapacityChanges,
    IReadOnlyList<OperationTransition> Transitions);
```

示意接口采用精确十进制；实际实现可选定固定点整数，勿同时维护多个数值真源。Demand（需求）是外部策略输入，Allocation（实际分配）是内核权威账本。内核可提供冲突报告，不根据 Demand 自行决定谁更重要。

### 6.2 原子分配与容量下降

对每个资源 k，在每次提交之后满足：

    capacity[k] >= 0
    allocation[i,k] >= 0
    sum_i allocation[i,k] <= capacity[k]

独占/离散资源还需满足整数约束。资源必须存在，任务必须非终态。对多资源申请必须全量验证后原子提交，不得占住一个资源等待另一个导致持有等待死锁。以 ExpectedRevision 防止读取后竞争修改。

动态降容不能先修改容量再留下一帧超额占用；容量变化与对应释放/降级/暂停必须通过同一个 AllocationPlan 原子提交。无法得到合法方案则拒绝并报告原因，由上层决定替代方案。紧急失效亦需有明确的受影响任务集合和原子释放方案。避免全局 HardPreempt 这种未指定作用范围的默认操作。

内核不实现人格化的分配优化。初期提供 TryApplyPlan、GetSnapshot、ExplainConflict、ReleaseAll 等可测试原语即可。等第二个真实需求出现后，再考虑提取通用调度算法。公平、优先级、防饥饿如需作为通用策略，必须可替换且无业务含义。

## 7. 通用异步执行服务

当前 CognitiveInbox 的防抖、批处理与单飞逻辑可抽取为可选 ExecutionQueue / ExecutionLease：

- 每个 execution group 可配置并发上限、批处理策略、单调时间防抖与最大等待。
- 请求必须包含稳定 ID、Owner、可选幂等键、有效期、相关状态版本与不透明载荷。
- 内核负责排队、租约、取消、超时、结果交付；不负责是否需要发起请求、如何组装认知内容或如何恢复其他任务。
- 未开始的请求可取消/合并；合并策略由调用者定义，不得默认丢弃请求语义。
- 领取请求不等于成功完成。异常租约释放不得自动宣告成功；明确 retry / dead-letter / cancelled，避免静默丢失。
- 异步结果回到协调器命令队列，依据最新状态重新验证；不在 await 期间锁住逻辑时间。
- LLM client、tokenizer、Prompt、工具描述可由外部适配器提供；空内核不需要网络、API key 或模型依赖。

## 8. 持久化衔接（M2）

[现有 M2 方案](dev/storage_and_recovery_plan.md) 中的表结构应待 M1 接口确定后重新审查，不在本 PR 改写。M1 先保证内存事务、快照与可重复执行。

M2 最低恢复边界：逻辑时钟/提交序号、各模块版本化状态、非终态长期任务、资源账本、未触发计时器、幂等记录/未处理 outbox、未完成异步请求元数据（不能持久化 CLR Task 或 lease 对象）。恢复时校验所有资源账本和任务引用；未知领域状态由所属模块迁移或拒绝启动，不由内核猜测语义。

停机补时策略由宿主/领域显式选择。内核不定义“避免饿死”“停止扣工资”等补时规则。恢复时远端请求状态未知应标为待确认或显式重试；不得保证外部执行恰好一次。检查点失败不得伪造已持久提交。M2 应验证进程崩溃后重启，重复交付可去重。

## 9. 对 M1 现有代码的迁移计划

| 当前实现 | 处置 |
| --- | --- |
| Common/ISimulationClock.cs、NamespaceId.cs | 保留并明确时间与身份契约 |
| Routing/BlindFactEventBus.cs | 保留盲路由；剥离自动 WakeupSink，改为提交后通知 |
| Routing/TwoPhaseIntentBus.cs | 保留预检思想；修复无处理者/部分提交/重入问题 |
| Contracts/FactEvent.cs | 移除固定认知字段，采用深度不可变载荷 |
| Contracts/SpanModels.cs | 保留技术生命周期，移除固定 MutexGroup、屏障、完成唤醒、强制时长 |
| Spans/SpanManager.cs | 抽取通用任务状态机与资源事务；去除默认自动顶替 |
| Ticking/WorldTickDriver.cs | 通用步进与明确边界；不再自动假设所有领域都按分钟脉冲 |
| Gatekeeping/UrgencyCalibrator.cs | 移至 Life Core，重做刺激评估 |
| Gatekeeping/SchmittUrgencyMonitor.cs | 可复用迟滞数值算法抽取；具体水位与触发迁移 |
| Gatekeeping/WakeupArbiter.cs | 迁至 Life Core 并重写；删除主槽隐式决定唤醒 |
| Gatekeeping/CognitiveInbox.cs | 抽取通用执行队列；领域待阅、自动恢复迁出 |
| Contracts/GatekeepingModels.cs | PerceptionSample、DeferredNotice、CognitiveTurnReport 移出内核 |
| EventKernelSubsystem.cs | 保留组合根思想；改为 Runtime 门面，不直接编排领域逻辑 |

原测试文件中的健康、消息、睡眠等语义场景迁移至 Life Core 测试；内核测试用 task_a、resource_x 等抽象标识。不要为保留旧测试而在 Kernel 增加兼容的领域别名。当前阶段未有稳定外部 SDK，允许一次明确的破坏性迁移；先记录变更并提供源码映射，不承诺旧 API 长期兼容。

### 9.1 推荐工程结构

    src/Avls.Kernel/
      Common/ Time/ State/ Messaging/ Operations/
      Resources/ Execution/ Hosting/
    src/Avls.Life.Core/        # 首个领域实现，可先作为单一程序集
      Activities/ Perception/ Attention/ Cognition/
    tests/Avls.Kernel.Tests/
    tests/Avls.Life.Core.Tests/

名字不冻结；可沿用既有代码组织逐步迁移。Hosting 与 Storage 分期实现。核心插件生态细节另行讨论。

## 10. 分包实施与验收

### K0：冻结边界、建立最小空宿主

列出所有领域字段和隐式自动动作；建立 Kernel → Life Core 禁止引用的测试；空宿主启动、逻辑时钟推进、关闭，不产生领域事件。不需要完整插件加载器。

### K1：时间、命令与内存事务

实现单写者协调器、边界时间、可取消计时器、状态版本、事务暂存及 outbox。先修复 TwoPhaseIntentBus 的原子性及重入问题。

### K2：长期任务与资源

实现任务状态机、原子多资源计划、容量变化、资源归还、活动进度提交。用非人生语义的设备任务 A/B 演示互斥与共享。禁止默认自动终结。

### K3：通用异步执行

拆分 CognitiveInbox，保留单飞/防抖/最大等待；验证异常、取消、过期和迟到结果，世界时间继续推进。

### K4：Life Core 参考实现与联调

以配套设计稿的测试场景验证抽象；若需要新内核机制，先说明跨领域不变量和最小接口，不允许将人类语义回迁。M2 设计审查后实施存储。

### 10.1 强制验收矩阵

| ID | 测试 | 必须满足 |
| --- | --- | --- |
| K-01 | 零核心插件宿主 | 正常启动、推进、关闭；无 LLM、无领域默认值 |
| K-02 | 模块引用检查 | Kernel 不引用 Life Core 或模型 SDK |
| K-03 | 手动时钟与计时器 | 边界精确、同时间稳定排序、无重复到期 |
| K-04 | 两项状态变更后注入失败 | 状态、任务、资源、outbox 全部不提交 |
| K-05 | 未注册命令/可选 hook | 命令拒绝；可选 hook 允许无订阅者 |
| K-06 | 事务回调与订阅者重入 | 无持锁 await、无死锁、后续命令有序 |
| K-07 | 原子多资源申请失败 | 无半占用、旧任务不被意外终结 |
| K-08 | 容量从 100 降至 60 | 同事务合法重分配或拒绝，无超额中间态 |
| K-09 | 暂停、恢复、终结 | active duration 正确、其他任务不受影响、终结释放资源 |
| K-10 | 并发资源修改 | 过期 revision 拒绝或重算，无负数/超额 |
| K-11 | 异步任务卡住/取消/迟到 | 时间继续、租约释放、结果重新验证 |
| K-12 | 载荷嵌套可变对象 | 发布后无法篡改快照/历史 |
| K-13 | 同输入与随机种子回放 | 领域未启用时内核状态序列一致；外部结果作为输入记录 |
| K-14 | 非人生设备调度示例 | 无人类语义接口即可完成并行/暂停/恢复 |
| K-15 | M2 恢复（后续） | 检查点一致、资源无泄漏、outbox 幂等 |

测试应尽量使用 ManualSimulationClock 与可控假执行器，禁止依赖真实 LLM 或长时间 Sleep。实施 PR 按仓库现有 .NET 工程标准运行 dotnet build -warnaserror 与 dotnet test。本文未运行这些测试，也不声称已实现。

## 11. 风险与待决事项

- 过度抽象：只有单一用途的感知、领域上下文与优先级计算留在 Life Core；通用算法不必都成为内核服务。
- 调度权冲突：唯一写入协调器；资源账本唯一，领域策略可提出计划而不可各自提交矛盾分配。
- 模块回调耗时：要求轻量、可诊断、无外部 I/O；必要的外部处理走异步执行。
- 事务与存储成本：M1 优先内存正确性；M2 再选择 SQLite 存储布局与迁移方案。
- 确定性范围：只保证相同已记录输入、配置、逻辑时间和种子下的可重放行为，不保证外部 LLM 每次返回相同文本。
- 待审议：统一数值刻度、事务状态类型、时间分辨率、计时器接口；先以 K1/K2 原型验证。
- 模型自由度：核心插件可以选择多焦点/非人类模型，内核不得要求默认 Life Core 的算法或资源。

最终准则：内核不负责给交互赋予意义，只保证交互在时间、状态、资源与执行上的可靠性。它是承载领域规则的运行时，不是缩小版人生模拟系统。
