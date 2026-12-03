# M1 V2：首批冻结契约及交接补充

适用：M1 V2 实现，不是已交付功能。与 [基线记录](m1_v2_status.md)、[Kernel V2](../kernel_runtime_v2_proposal.md)、[Life Core](../life_attention_design_proposal.md) 配套。两份提案中的演示签名和数字不是最终 API；后续包不得擅自更改这里的约束，具体未冻结签名在对应包开工前由主控补充。

## D1：依赖与迁移

Kernel → 无领域或模型依赖；Life Core → Kernel（A0 纯领域先零引用）；Content → Life Core 领域契约；可信宿主负责装配。无核心插件时可查询、推进、关闭，K1 加入通用命令。禁止语义改名伪装、默认人物/资源、隐式 LLM、默认分钟或时区。Fact 通知不是写入依据。对每个状态只设一个写入所有者；不双跑旧版与 V2。

K0 将现存 Events 和带上海默认值的旧时间适配器**原样隔离**到 Avls.Legacy.M1 项目，以保留历史回归证据，旧命名空间暂不改，旧回归工程独占旧引用。旧组件不进入 V2 宿主、Kernel、Life Core 和 V2 测试的依赖闭包。暂保 NamespaceId 纯标识值对象（不是能力令牌）。迁移是过渡，不发布兼容 SDK；K4 决定何时归档/移除 Legacy，不因旧测试将领域规则搬回 Kernel。

### K0 首批 API（冻结）

命名空间 Avls.Kernel.Hosting：公开 sealed RuntimeCoordinator : IAsyncDisposable；构造函数 RuntimeCoordinator(DateTimeOffset initialTime)；RuntimeSnapshot GetSnapshot()；ValueTask AdvanceToAsync(DateTimeOffset target, CancellationToken cancellationToken = default)；ValueTask DisposeAsync()。RuntimeSnapshot 是不可改的 sealed record，公开读属性 long Revision、DateTimeOffset Now。初始 revision=0，时间以 UTC 偏移规范化；同 instant 无操作、不加版本；倒退抛 ArgumentOutOfRangeException；推进恰一次原子发布与递增；已取消抛 OperationCanceledException，不提交（已关闭优先于已取消，已取消优先于倒退；写锁内最后一次取消检查是接受提交的边界）；关闭幂等且关闭后查询/推进抛 ObjectDisposedException，已取出的旧快照仍有效。K0 无领域事件、命令或定时器；本门面延续到 K1，K1 加内容而非平行维护另一个时钟。并发调用应可线性化。

## D2：协调事务、事件和时钟（K1 开工门禁）

- 单写者按接纳序列处理外部命令，异步结果也是命令；只读者看到一次发布的不可变 RuntimeSnapshot。一次事务从一个 revision 派生，暂存状态、时间/任务/资源、outbox，验证后一起发布。Rejected/Conflict/Fault/提交前取消不能增加 revision 或泄漏事实；取消在提交点之后不撤销成功。命令正常返回 Success/Rejected/Conflict/Fault，缺必需处理器 Rejected，未注册可选 veto 可通过。ExpectedRevision 不符走 Conflict，外部按新快照重新规划；不重放旧计划。命令 ID 显式提供；重复提交不得重复生效，精确去重范围在 K1 冻结（不能隐瞒逐出边界）。
- 通过 scoped context 将 NamespaceId 与权限绑定，不信任 payload 自称的 Owner。任务/资源拥有者管理自身对象，跨所有者重配须显式授权。状态键为 (NamespaceId, 本地稳定键)，模块拥有自己的记录；通过同一协调事务跨模块合成，不共用可变对象。M1 声明可信模块，不提供不可信 DLL 隔离。
- 短时、同步、确定性的处理器只能通过当前事务写入；禁止持有写入权时陪跑外部 I/O、发布事实或等待队列。事务对象结束后不可再写。事务内重入拒绝，不进入同一队列等待。提交后有序投递，订阅者故障隔离、诊断；回调可向独立写队列提交（命令完成不等待事实投递），因果任务有预算。Fact 包含稳定 ID、绑定来源、topic、逻辑时间、提交 revision/序号、schema 版本、不透明深不可变 JSON、可选因果/关联 ID；不带可见性、紧迫性及语义优先级。使用克隆的 JsonElement，不能只冻结外层。M1 内存 outbox，不保证重启后交付或外部恰好一次。
- 逻辑时间比较瞬时 UTC，精度 .NET tick；墙钟仅审计；执行超时/防抖用单调时间（可注入）。已知输入/截止/定时器落在跨度内部则切段。每个边界是一个原子提交，跨多个边界的 AdvanceTo 失败不回滚已经成功的早先边界。先按 t0 状态推进 [t0,t1)，然后应用 t1 输入、到期及转换。M1 先支持单次定时器，t1 同类依主队列接纳序列 / 计时器注册序号；同边界硬失效必须先于依赖它的行为/认知回包授权。外源迟到输入保留原时间，默认当前生效。禁止同边界无限调度（到期 <= 当前时间的新定时器拒绝；即时命令另设因果预算）。

## D3：Operation 与 Resource（K2 开工门禁）

OperationId 与 ActivityId/ContextId 分离；MVP Life Core 一个 Activity 零或一个 Operation、零或一个 Context，关联靠 ID，不复制内核执行状态。A1 在同一个 Life Core 程序集中使用独立的 ActivityId → OperationId 关联，A0 不发明临时 OperationId；恢复意图只保留独立记录，不再嵌入复制。Context 可以持续且无 Operation。Operation 生命周期：

| 输入 | 允许结果与最低条件 |
|---|---|
| 不存在 → Start | 资源允许则 Running；只有显式允许等待且有理由、重评触发和有效期才能 Pending，M1 Pending 不持资源；未接受则 Rejected，无对象 |
| Pending → Activate | 等待未过期、前置和分配合法，置 StartedAt |
| Running → Pause → Paused | 可暂停；计划明确最终保留/释放；保留 ID、进度、StartedAt |
| Paused → Resume → Running | 按最新上下文和资源重验，仍使用原 ID |
| Running → Complete → Completed | 所有者或授权协调者确认所注册的完成条件；Paused 完成在 M1 不支持，除非后续显式扩展 |
| Pending/Running/Paused → Cancel 或 Fail | Cancelled 与 Faulted 分离并记录原因；无隐式完成 |
| 任意终态 | 所有资源释放；ID 不复用、不复活。相同已处理命令按约定幂等，不以新命令冒充重放 |

自然时长（StartedAt 到当前/终态）、Running 有效时间（按上一已提交状态积分）和领域工作量独立，Pending 不累加后两者；默认不强制计划时长。过期等待由有界逻辑边界明确取消，等待不是部分占有。暂停期间允许显式保留物理资源但不产生执行进度。

资源先注册，稳定资源 ID 由作用域/所有者/本地键标识；持有主体是 OperationId。单位与精度注册时绑定；账本用非负 long 固定整数刻度，连续资源按注册的单位量化，独占最大 1（可降为 0），离散整数各自单位。校验用检查溢出的累计或逐项比较剩余容量。任何注册/改容量/分配/释放与任务转换都进同一个最终状态草稿验证；要求所有有效引用、权限、非负数、总量不超容，失败整体回滚。不自动抢占，不以事件历史重算占用。Phase A1 的唯一前景由 Life Core 注册独占资源并从其分配**派生**焦点；不得维护双真源。声明更紧急不构成取消原任务的授权。

## D4：领域对象、竞争与恢复

客观 Context / Stimulus 与 Motivation / Attention 与 Cognition / Behavior Intention / Activity 与 Operation 分别建模。A0 只冻结纯领域数据契约（无运行时引用、无可变集合），命名空间 Avls.Life.Core，可按模块细分：

- ContextId、ActivityId、StimulusId、IntentionId：不同强类型，不可相互隐式转换，稳定值不能为空；Context 是客观状态而非任务，ActivityLifecycle=Created/Ongoing/Completed/Abandoned/Failed，ExecutionMode=Foreground/Background/Degraded/Paused 不替代阶段。仅 Ongoing 具有当前模式（可 Paused）；Created 或终态没有当前模式。不在 A0 发明临时 OperationId 或保存一份 Kernel 状态。
- StimulusKind=Transient/Persistent/Notification/Obligation/Internal；StimulusAvailability=Active/Expired/Withdrawn 与 AwarenessStatus=Unnoticed/Noticed/Acknowledged 正交。记录稳定 ID、源引用、单调 source revision、时戳与可选有效期；发现重复/旧版处理不属于 A0。Internal Motivation 以独立 MotivationId 标识候选信号，不是承诺，BehaviorIntention 独立且至少 Candidate/Committed/Resolved，无 Pending Operation 副作用。
- ResumePolicy=AutoResume/PreferResume/Reconsider/NeverResume；ResumeIntention 包含 ActivityId、触发关联、挂起时间、可选有效期、Context 与进度引用。A0 构造不可变资料，不替 A1 决定恢复。profile 仅域内声明，最小 Executive/Visual/Auditory/Verbal/Motor 0..100 + 是否占前景（需求而非分配），None/Light/Moderate/Heavy/Full = 0/10/30/60/100；领域已校准 profile 允许 0..100 的其他整数，不向内容插件暴露全局分值或任意重定义标尺。无浮点魔法值。后续接口未用到的字段不先抽成服务；A0 禁止新增公共分派/存储接口及跨层 API。
- A1 领域协调者生成完整计划：先硬约束（失能仅停止受影响对象，保留独立客观过程）再提交任何新决策；已批准意图可请求条件切换，前景优先、有限降级模式、稳定 ID 后台分配。恢复按有效意图、关联来源、地点/目标/Context/资源重验，不恢复所有 Paused。计算并提交 t1 的下一段分配，不回填上一段。Context、设备播放、行为产出互不推导，只有显式规则改变设备。
- A2 Fact/Stimulus/Observation 分离，以当前活跃刺激为候选，不用积压历史充当感知。按稳定 ID 与 source revision 去重；撤销/到期必须有防旧版复活策略，有界内存不能以静默忘记版本为代价。只有有效且真正进入意识才形成 Observation，不越权标已读。Q/B/K 为统一据情境计算的领域竞争标尺，D≥0 仅获资格；迟滞、冷却、预算，跟踪已有动机的满足/变化；没有固定的 .65 前置门槛；可信硬约束绕过普通仲裁。第 80 分钟示例只做测试 profile。
- K3/A3 执行租约不用真实模型：入队、领取、观察交付、完成各有边界；申请认知资源与释放/原子转交使用同一个计划。领取和结果提交按最新有效性与权限复核；逻辑钟不因网络等待而暂停；失效或异常释放租约，不能假造观察，不从租约无条件恢复任务。

## 顺序、文件所有权与验收

| 包 | 依赖 / 首个验收切片 |
|---|---|
| K0 与 A0 | P0 后独立并行。K0 独占 Kernel/Legacy、旧测试项目文件、Runtime 测试及其开发文档、solution；A0 独占 Life Core、对应测试与其开发文档，不改 solution。主控在 K0 结束后才将 A0 项目登记进 solution；A0 可独立运行。 |
| K1 | K0 验收后，单写者/时钟/状态/事实，验证 K03–K06/K12；先给重入、跨边界回滚、嵌套载荷的反例。 |
| K2 | K1 后，设备并行、原子切换和降容、拒绝不动旧任务、原 ID 恢复，K07–K10/K14；K3 可在 K1 契约稳定后做独立执行器，联调依赖 K2。 |
| A1 | K2+A0，原子活动切换、暂停进度与持续在岗、硬约束只影响相关对象（A04–A07/A11、T02–T03/T06/T09/T12–T13）。 |
| A2 | A0+A1，活性/撤销、动态屏障、疲劳动机、无候选任务副作用（A08–A10/A12–A15、T01/T04/T07）。 |
| A3 | K3+A1+A2，脚本决策与认知资源转移、撤回与失能后的迟到结果、请假保留目标（A01–A03/A16–A17、T05/T08/T10–T11/T14）。 |
| K4/A4 | 完整验收 K01–K14/A01–A20/T01–T14；重放、长时有界、确定性解释轨迹、空宿主与非人生设备；K15 属 M2。 |

验收顺序：核对真实文件 diff → 跑包内新增的成功/拒绝/边界测试及旧回归 → 构造独立反例 → 更新状态/证据/未决项 → 下一包。Git 分支或远端不由子 Agent 修改；不删除/放宽失败断言以制造全绿。不引入模型调用、热替换、优化器、SQLite 或计划引擎作为 M1 前置。
