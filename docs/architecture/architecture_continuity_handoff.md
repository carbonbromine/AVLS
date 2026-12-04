# AVLS 架构研究交接：LLM 混合生命模拟与新内核

版本：Architecture Continuity v3.0 · 2026-12-05
用途：主架构 Agent 的连续研究入口，不是实现任务书，不冻结未验证的 API。
基线：carbonbromine/AVLS，kernel-redesign/layer1-r2@4b3001db238c1b9d37d6102fbef7b2a3ce7927d0。
来源：2026-12-05 交接 v2.0、随后 State/Health/Work、人格核心、LLM 决策及提示词扩展讨论；历史 Life Core 详细参数、场景和验收完整保留于 [原始交接 §§9–15](../history/AVLS_Kernel_Redesign_Handoff.md)。

## 0. 主架构 Agent 的职责与证据边界

主架构 Agent 负责问题研究、架构推演、开发任务书、实际源码/Diff/调用链/失败路径审阅和独立验收。用户决定下一开发阶段；不要擅自冻结候选、进入 L2 或 Life Core 实现。先从复杂人生场景提取不变量、构造反例、比较候选、做最小纵向原型，再收敛。已有代码不是不可改变的前提。开发规范要求详细中文文件横幅、XML 文档、内部不变量及分步 Why 注释，模块八要素手册同步，零警告构建；详见 [工程规范](../dev/coding_and_comment_standards.md)。

已确认方向：Kernel 彻底语义失明；自主演化不依赖 LLM；人格核心承载注意力、认知和行为；外围插件通过公共领域契约贡献影响、刺激、工具和上下文；利用 LLM 进行开放性语义判断，不以 LLM 代替确定性约束。集中仲裁、分布式贡献，不能让状态所有者查找并逐一调用消费者。
候选：LC0–LC3 职责分组、临时资源协调的具体形式、唤醒算法、Prompt 贡献类型、扩展 API、Resources/Operations 范围、Brain 表示。本文示例数值不是心理学定律，也不是测试证据。

| 历史/现行阶段 | 证据与状态 |
|---|---|
| M1/M1 V2 | [4d53389](https://github.com/carbonbromine/AVLS/tree/4d5338943afdf84cb31803637bc5caf0347a69ed)，旧事件中心与共享 Owner 仅供反例，不要求兼容 |
| L0 | [ec68cdc](https://github.com/carbonbromine/AVLS/tree/ec68cdc71b9e8bde583e106a5e995133041b5613)，此前静态审阅，四原语冻结 |
| L1 R1 | [17724e1](https://github.com/carbonbromine/AVLS/tree/17724e12c588556b271a0ca4519e4b3401b31eba)，CI #31 成功，主架构有条件通过 |
| L1 R2 | [4b3001d](https://github.com/carbonbromine/AVLS/tree/4b3001db238c1b9d37d6102fbef7b2a3ce7927d0)，远程树存在五模块源码、测试和报告；开发 Agent 自测报告已提供，仍待主架构独立复审 |
| L2/L3/LC/业务插件 | 本基线尚未实现；不将下文当作现有 API |

本轮仅整理文档，核对远程树、文档及关键规格/ADR；没有重新审阅全部生产源码或运行 .NET，不能替代 R2 验收。后续查实际 SHA、CI 和运行证据。现行实现说明见 [L1 规格](layer1_spec.md)，执行契约见 [R2 指导](../dev/layer1_development_guide.md)，实现 Agent 的修正见 [ADR](layer1_decisions.md)，不得把候选或报告当成已经批准的契约。

## 1. 项目本质：程序与 LLM 的混合生命模拟

AVLS 不是聊天机器人加工具、事件总线加定时任务或全靠规则表的人生模拟。个体持续具有身体、心理、注意力、动机、认知、行为、记忆与成长，客观世界和身体即使没有 LLM 也随时间演化。Host 默认近 1:1 现实时间，可暂停、快进和重放。行为具有持续时间、并发、降级、暂停、完成、恢复与真实反馈。高频低成本演化、选择性注意、低频高成本显式认知相互分离。

程序负责状态演化、物理/业务合法性和必要兜底；LLM 负责对开放情境的理解、价值判断和行为选择。无需为每一种疾病与职业、情绪与社交、回忆与消费预先编写映射。LLM 也不能制造客观事实、绕过资源/经济约束或直接写状态。它可以是人格的显式认知主体，而不是内核调度器。

~~~mermaid
flowchart TD
    E["外围业务插件 / Content / World"]
    LC["Life Core: 领域契约、人格运行、动态机制"]
    C["认知上下文与工具装配"]
    H["Application Host / LLM Adapter"]
    L3["L3 Runtime Hosting"]
    L2["L2 Runtime Services"]
    L1["L1 Runtime Foundation"]
    L0["L0 Primitives"]
    E --> LC
    E --> L1
    C --> LC
    H --> C
    H --> E
    H --> L3
    LC --> L2
    LC --> L1
    L3 --> L2
    L3 --> L1
    L2 --> L1
    L1 --> L0
~~~

箭头是允许依赖方向的示意，不是固定调用链或程序集方案。实际插件只依赖需要的公共领域契约，LC 的具体实现不反向引用外围插件。Host 装配二者。内核不依赖 LC、LLM、世界内容。目标是可信官方插件的高扩展性，不是恶意代码沙箱、分布式框架或第三方市场。

## 2. Kernel L0–L3

完整层级基线：[原总体架构](kernel_architecture_baseline.md) + [R2 五模块增补](kernel_architecture_addendum_l1_r2.md)。上层可直接使用下层合法契约，不要求层层转发或每层独立程序集，不建立全局万能 Contracts。

| 层 | 机制 | 边界 |
|---|---|---|
| L0 Primitives | NamespaceId、SymbolName、LogicalInstant、Revision | 名称不等于身份权限；逻辑坐标 100ns signed long、checked 算术；版本非负、不分配；内部 SymbolRules 共享 ASCII 文法 |
| L1 Foundation | State、Transactions、Messaging、Scheduling、Runtime Coordination | 唯一运行权威；不理解人类、活动策略、唤醒或模型 |
| L2 Services（候选） | Operations、Resources、Execution、Notifications | 通用服务必须使用 L1 权威，不产生第二账本/提交根 |
| L3 Hosting（候选） | 装配、注册、配置、身份绑定、生命周期、外部入口 | L1 RuntimeBuilder 的最小静态装配不等于完整 L3；应用 Host 决定真实环境与领域组合 |

L0 不引入 EntityId、通用 Id<T>、全局 Result、统一数量/权限或持久化协议。详见 [L0 规格](layer0_spec.md)。

### 2.1 L1 State 与隔离

State 是所有需受一致性、所有权、快照、事务与时间保护的权威数据，不是人物属性表。Health 的健康值、Work 的经济值、Attention 的容量贡献、Memory 的记忆、Brain 的激活结构均可由各自 Owner 注册类型化 State；临时计算、可重建缓存、外部连接不必纳入权威根。若缓存影响未来权威结果则需明确可重现规则。

| 对象（概念/现 R2 名称） | 语义 |
|---|---|
| RuntimeId / RuntimeScopeToken | 诊断重放标识与真实实例隔离不同；同 Guid 不代表同实例 |
| NamespaceId / SymbolName | 稳定机器名称，不自动授权 |
| ParticipantId / OwnerId | 事务执行主体与独立状态写入边界；一参与者可拥有多个 Owner，一个 Owner 一权威写者 |
| StateKey<T> / StateKeyId | 运行时签发的类型化状态槽位键，不等于自由字符串 |
| StateSnapshot / Before / Current | 外部稳定快照、事务初始条件、最新草稿；可信参与者只读其他合法状态，写入只能由其权威参与者完成 |
| Revision / LastWriteRevision | 根发布版本与槽位最后显式写入版本；异步结果采用动作相关局部前提 |
| Direct / Codec | 可证明深度不可变直接值或冻结且独立物化；不可变容器不保证元素不可变 |

状态存储管理权属于 Kernel；领域解释与写入权属于对应 Owner。隔离不是禁止协作，也不是恶意同进程代码的安全沙箱。聚合粒度由领域决定，Brain 大图需比较分块、结构共享、槽位成本，不提前冻结万能图存储。

### 2.2 事务、消息、调度、协调

统一逻辑提交根 R=(Scope, Now, Revision, State, PendingWork, SequenceMetadata, RequiredRecords)。物理布局见 L1 规格；一次原子发布同时包含必要状态、时间、工作安排/消费/取消与记录。逻辑时间相同可以多次提交。候选支持有界嵌套、全 Delta 隔离、局部校验与最终约束分离；正常拒绝和故障毒化不同；不可在事务内等待真实 I/O 或 LLM。

Messaging 五语义：Query 纯读；Command 独立短时工作；Participant Invocation 同事务受控调用及暂存结果（不是解耦的充分条件）；Deferred Command 原子安排后续工作；Fact Record 已发生事实，不是请求或强一致性修复。WorkId 永不复用，与可回滚 WorkOrderKey(EffectiveAt,Microstep,OrderSequence) 分离。工作另含目标、隔离 payload、发行权限、直接因果父和失败/结算信息。L1 OperationToken 只是消息操作标识，不等于 L2 长期 Operation。

Scheduling：下一边界=min(目标、到期工作、固定原点网格、纯预测)。预测严格晚于 Now 且不超过 horizon，所有同刻来源保留。先处理当前到期工作，按稳定同刻微步排序；再以 Before 为初始条件计算 [Now,next)，必要强制协调和时间/状态/工作共同提交；然后处理普通到期输入。不能用刚决定的暂停倒算此前工作。区间连续演化、选择性边界决策、低频累计分开；无固定人生 Tick，无万能 ODE。纯截断不应触发无关语义决策；积分分段误差需明确。

Runtime 唯一逻辑写者、快照并发读、安全提交边界接纳让渡；接纳与执行不同。失败必要工作保留阻塞，显式 Retry/Settle，预算耗尽返回真实进度。工作、候选深度/次数、同刻微步、Pending、Ingress、记录均有界。逻辑时间、真实单调超时、UTC 日历分离。真实 LLM 输出记录后可重放，不宣称真实网络可确定复现。

### 2.3 R1 问题及 R2 复审要点

旧 M1 事件中心导致多真源、静态屏障和过期 DeferredNotice、默认抢占恢复、浅隔离及慢观察者背压；V2 跨 Owner 无共同 Current、失败候选毒化、内生阈值不足、注意力诊断未真正控制资源、认知授权/清理缺口、手动测试伪闭环。R1 参考应用设备自主轨迹优于手工组合，但仍有以下风险。R2 任务书及现有 ADR 不因本交接被覆盖。

| R | 目标改进 | 对 LC 的意义 |
|---|---|---|
| R01 | WorkId 与排序分离防 ABA | 过期取消不伤新认知/行为 |
| R02 | 有界嵌套候选 | 多层行为备选与联合计划 |
| R03 | Local/Full 分离，最终约束必跑 | 暂时非法草稿可合法协调 |
| R04 | 强类型请求/结果、拒绝诊断 | 工具计划与协作 |
| R05 | 多尺度、选择性边界 | 身体/注意力/脑图不同频率 |
| R06 | 精确状态变化规则 | 选择性必要后续评估 |
| R07 | Direct/Codec 双路径 | 高频值与复杂记忆 |
| R08 | 事务化有序索引及密集负载 | 未来工作与同刻队列 |
| R09 | 安全边界接纳公平性 | 异步结果及时回流 |
| R10 | 全提交坐标/可靠记录桥 | 请求交接与失败诊断 |
| R11 | 恢复真实文档与旧系统隔离 | 避免历史设计误作现行 |
| R12 | 中文注释与模块手册 | 主架构硬门禁 |

R2 文档已说明 FIX-01..10：尤其 R06 在最终约束之后，仅派生后续工作；阻塞期间授权人工修复；版本溢出保根；固定 horizon；跨批次同刻预算；同 RuntimeId 实例隔离。主架构需核查实际生产路径、Freeze 异常被 catch 的毒化边界、返回 null、密集图状态、预测缓存必要性。I01–I15、F01–F16、G01–G12、SP01–SP05 全部按 [指导](../dev/layer1_development_guide.md) 和 [执行报告](../dev/layer1_execution_report.md) 独立复验，不以测试数替代证据。

### 2.4 L2/L3 的后续设计

Operations 是跨逻辑时间的长期执行对象，候选 Pending/Running/Paused/Completed/Cancelled/Faulted，拒绝/冲突是请求结果。Pause 保留身份及进度，终态不可复活，wall elapsed/active duration/effective work 不同。不是 L1 Transaction 或 Work Item。行为并行、替换、暂停的是 Operation/Activity，不是已提交事务。实际产出与恢复条件由领域决定，不造万能 DAG 或默认抢占。

Resources 暂倾向薄通用账本：资源身份、单位、容量、实际 allocation、原子联合分配/释放，非负与 sum(A)<=C。Demand、存量/耗材、能力、真实占用区分；不可让 Attention 另存一份分配真源。注意力定义、有效容量计算、优先级、LLM 评审、降级策略属于 LC。是否保留统一账本、是否将部分能力放回 LC，需比较设备/电力/座位等非人生用例与 LC 专用资源方案。

Execution：事务外真实执行的身份、Attempt/Generation、租约、并发、取消、真实单调超时、幂等、迟到回包、失败/Dispose/关闭的完整清理。先提交请求再发外部 I/O；物理槽与人格认知资源不同。Notifications：已提交记录交接、明确背压/合并/丢弃策略；关键后续工作同事务，不依赖 observer；LatestFacts 或有界 history 有缺口，不是可靠 outbox。未来 M2 checkpoint 包含时间、状态、工作、Operation、资源、执行元数据、幂等和 outbox；不持久化 CLR Task/锁/活租约，崩溃外部副作用需确认或幂等重试，不承诺跨进程 exactly-once。

L3 装配通用模块、身份、配置和生命周期；App Host 装配 LC/外围插件、模型适配器、真实输入、时间速率。禁止 Kernel 注册 Prompt、Attention、Health 或 LLM 专用接口。

## 3. Life Core：人格模拟核心（候选职责分层）

LC 不只是若干普通插件，而是外围业务共同依赖的人格机制。下列 LC0–LC3 是功能分组，未冻结严格线性程序集关系；应保持依赖无环、各模块独立权威，Host 装配。

| 分组 | 内容 |
|---|---|
| LC0 Life Domain Foundation | Capability/Effect、AttentionDemand、Stimulus/Observation、Context、BehaviorDefinition/Intention、反馈与贡献契约 |
| LC1 Personality Runtime | Perception、Attention、Cognition、Behavior/Activity、Wakeup Policy（独立职责，模块归属待定） |
| LC2 Personality Dynamics | Body 通用能力/生理状态、Motivation、Emotion、Personality、Memory、Habit、Growth、Goals、Brain 候选 |
| LC3 Cognitive Integration | Cognitive Context & Tool Composition，Prompt、主观上下文、记忆/工具选择与认知预算接口 |

Body 与 Health 的边界按职责而非名称划分：通用身体能力、意识、生理反馈接口可在 LC；具体疾病、治疗和就医行为可由外围 Health 插件负责。LC 不需知道具体职业、疾病或商品。Memory 真实经验、工作/情景/语义/程序性候选分层；Emotion 短期情绪，Personality 长期倾向；Growth 根据真实熟练度修正需求，不无限增加容量；Habit 根据真实执行反馈强化；Goals 跨活动与情境；Motivation 驱动力不等于行为承诺。

### 3.1 多维注意力与行为

历史候选维度：foreground 独占1，executive/visual/auditory/verbal/motor 默认容量100；用稀疏需求配置及可注册维度，区分物理设备占用。需求档 None=0, Light=10, Moderate=30, Heavy=60, Full=100，仅工程示例。编程前景示例 80/65/5/55/25，背景音乐 5/0/25/5/0；播放进度与实际观看/理解进度不同。Activity 生命周期 Created/Ongoing/Completed/Abandoned/Failed 与模式 Foreground/Background/Degraded/Paused 正交；终态释放资源，账本与活动原子一致。Context 如在岗、乘车并不必占注意力，工资与情境/劳动规则独立；Goal/Intention/Activity/Operation 不必一一对应。

可行处置 Coexist/Degrade/Suspend/Replace/Reject/Pending/ForcePreempt，能力失效时按已注册的安全处置，不盲目 Cancel。恢复是独立集合与意图，不是 LIFO 栈；AutoResume/PreferResume/Reconsider/NeverResume 候选，检查真实触发对象、版本、有效期、地点/设备、目标和资源。工作结束由有效工作量、时间、事件或能力条件决定；实际速率依 mode/allocation/state/skill；暂停不积累正常工作量。认知资源释放与新行为启动尽量原子转交，所有退出路径清理。

### 3.2 双通道 Health 场景与资源策略

Health 不调用 Work，也不遍历插件。Health 自己演化疾病状态，提供可解释、有版本/有效期的能力影响和疼痛/不适刺激。避免 CanWork 作为全局能力，避免直接 SetCapacity 导致最后写者覆盖。能力影响可由注册贡献统一归并，单位、界限、来源、重复合并及生命周期明确，不建万能 Buff。Work/Driving/Sports 等声明模式、执行条件与处置，不依赖具体疾病。只索引依赖变化的活跃对象；反向依赖/阈值索引是候选，需证据支持。

例：09:00 健康80、工作正常需求80/容量100；到09:50 健康30，重病使执行控制容量40。需求 D=80、容量 C=40、旧分配 A=80，压力200%。真实分配不能在已提交根保持80/40。历史区间 [09:00,09:50) 正常计算工作与工资。能力影响不要求被意识到才生效；疼痛即使不造成资源不足也可能唤醒。疾病真值不等于个体知道诊断。

用户建议可配置程序优先级处理或 LLM 评审，超时/超次数程序兜底。改进候选为两阶段：同事务先执行最小合法临时处置（有合法降级模式则限速，否则暂挂或安全过渡），保留需求、冲突与恢复意图；提交合法根并生成认知机会，再由程序/LLM 决定最终继续、休息、请假、就医。不能为等待 LLM 暂停整个世界或维持非法 allocation。LLM 不具备认知能力时程序照常安全处置。优先级属领域行为/Operation，不是数据库事务；兜底不默认永久取消。

策略候选 Automatic、LLM Review、Hybrid、Rule Only、Deferred Review；真实超时、逻辑有效期、最大尝试次数、重试/冷却、默认 Pause/Degrade、不可自动恢复的条件分别定义。若容量100降至85，需求仍合法；资源路径不触发，但感知路径仍可唤醒。多个相关原因需合并。驾驶等需预定义安全过渡，不是简单 Paused。

关键未解问题：Health 只写自己状态时，谁在当前事务完成能力/账本/活动调整？R06 在最终约束之后，不能修复非法草稿。优先比较 A=领域统一边界/命令协调入口 + B=L2 容量及分配联合计划；若无法覆盖所有写入入口（时间演化、外部命令、工具、初始化、恢复），再论证 C=L1 有界选择性提交前协调扩展点。区分硬约束（同步）、普通影响（R06 后续工作）、观察通知（提交后）。不得全局广播或无界固定点传播；明确阶段、顺序、预算、失败、反例与索引一致性。Participant Invocation 保障所有权，不天然消除语义耦合。

### 3.3 感知、注意力竞争和认知唤醒

客观 Fact、当前 Stimulus、实际 Observation、Motivation、Cognitive Opportunity、Wakeup Request、Cognitive Session、Behavior Intention 必须区分。Transient 刺激到期消失；Persistent 同 ID 更新/撤销；Notification 未读业务状态独立；Obligation 随时间紧迫；Internal 动机可增强/衰减/满足。源版本/tombstone 防迟到复活，过期未感知刺激不能进入记忆；不积压无限 DeferredNotice。

历史注意力候选 Q=clip(0.30U+0.25S+0.20Rel+0.15Attr+0.10N-0.15H,0,1)，Qeff=clip(R*Q,0,1)，B=clip(0.10+0.35E+0.25G-0.20F+boundedModifiers,floor,ceiling)，D=Qeff-B-K。U紧迫、S显著、Rel相关、Attr吸引、N新颖、H习惯化、R响应能力、E投入、G稳定、F疲劳、K切换成本。D>=0 候选资格不是必然动作；迟滞/冷却/驻留/预算与受控紧急旁路；疲劳可能同时降低容量、屏障或响应。身体负荷历史模型 F'=clip(F+alpha*actualLoad*dt-beta*recovery*dt,0,1)，刷手机不必恢复全部疲劳。动机满足/延迟/拒绝/强化与真实反馈关联。随机触发可用有种子 hazard，记录输入与随机流，验证分段误差。

唤醒不只是资源不足，还包括外部/内部刺激、动机、目标/义务、活动结束、异常结果、记忆联想、内部思绪、显式请求、反思机会。普通刺激先经前注意/Perception、Attention 竞争、观察/机会，再由 Wakeup Policy 决定忽略、自动行为或显式认知；资源冲突可以独立贡献机会，仍需认知能力、预算与有效性检查。不是每个 Fact 调 LLM。相同因果问题的健康下降、疼痛、容量不足、降级和动机合并，避免多次唤醒；有效期、去重、迟滞、冷却、请求更新、会话抢占策略均待验证。

Wakeup Request 候选字段：RequestId、Source、Reason、TriggerReferences、ObservationReferences、CreatedAt、ValidUntil、Urgency、DecisionScope、Preconditions、Budget、FallbackPolicy、Status。领取重验并为显式认知取得合法资源；前景可暂停工作，世界继续。LLM 执行在事务外，回包重新检查局部前提、请求代次、刺激/目标/场景和能力，失效拒绝或有界重规划。认知完成释放资源并原子转交行为；超时/取消/异常/关闭等所有路径保持合法恢复记录。不把模型调用成功视为行为成功。

## 4. LC 外的业务插件与扩展点

外围插件提供职业、经济、健康疾病、社交、交通、地点、物品、设备、娱乐、教育等真实领域状态与规则。它们拥有自己的 State 与领域语义，依赖 LC 公共契约及必要 Kernel API；不得依赖其他外围插件的内部实现，必要组合由已注册领域计划与 LLM 开放语义解决。共享领域契约可演进，不追求任何插件加入永远零领域修改；禁止针对具体疾病/职业修改 Kernel。

| 候选扩展点 | 输入/输出及限制 |
|---|---|
| State/Command/Query/Evolution/Prediction | 通过 L1 装配；自己状态所有权、授权、区间与纯预测约束 |
| CapabilityContributor | 来源、版本、有效期、维度、单位、可归并影响；不直接覆盖他人状态 |
| StimulusProvider | 当前刺激、更新撤销、主观可感知线索；事实不等于观察 |
| MotivationContributor / AttentionEffect | 有界动机、评分修饰、相关性；不任意设置最终分数 |
| BehaviorDefinition / ConstraintProvider | 活动身份、模式、能力/资源需求、速率、完成及安全处置；不绕过仲裁 |
| FeedbackConsumer | 基于实际行为与真实结果进行满足、情绪、习惯和成长更新 |
| CognitiveContributor | 结构化、有来源/版本/可见性/相关性的认知信息 |
| ToolProvider | 稳定名称、描述、参数 schema、授权、前提、结果、幂等/失效语义 |
| WakeupPolicy | 消费有效认知机会、能力/预算/去重信息；不允许任意插件自称 Critical 强行唤醒 |

上述为职责命名非现有 C# 接口；生产者不查找/通知所有消费者。新增 Sports 只注册自身需求/动作/刺激/工具；新增 Habit/Growth 必须实际改变轨迹，而非仅增加诊断值。扩展点不要膨胀为全局共享黑板或任意 Modifier；状态与派生贡献、一次性效果、真实观察分别管理。

## 5. Prompt 与工具：相对独立的认知集成基础设施

用户明确希望外围插件只能通过提示词系统提供的方法注入信息/工具，避免 Cognition 对 Health、Work、Memory 的硬编码依赖。建议 Cognitive Context & Tool Composition 独立职责：Context Registry、Prompt Assembly、Tool Registry、Tool Selection、Context Budget、Access Policy。插件可贡献身份、情境、观察、相关记忆、决策问题、约束描述和工具定义；系统统一渲染 Prompt、处理来源冲突、上下文与 token 预算，按相关性选择而非把所有插件文本拼接。插件数据不自动变为高优先级指令，约束最终以程序验证为准。用户提出可注入内核状态，必须通过授权的主观投影或必要运行诊断，不能将整个世界真值暴露给人格。Memory 提供相关经验及受限查询工具；工具输出也需遵守感知/知识边界。真实 I/O 由 Host Adapter 执行。

示例 Cognitive Frame：当前处于工作情境、已感受到严重不适、注意力不足导致工作临时降级、长期目标、相关实际记忆、允许的工具 work.request_leave / work.continue_degraded / health.request_rest / health.request_hospital_visit / memory.search / behavior.inspect_current。模型可根据语义选择，而非 Health 硬编码请假。

工具调用流程：LLM 输出 -> dispatcher 验证工具身份/参数/授权/会话与时效 -> 领域 handler 生成计划 -> L1 Command 接纳 -> Transaction/候选及 L2 资源计划 -> Commit 或结构化 Reject -> 真实结果反馈。工具调用是请求，不等于已成功执行；模型没有直接 State 写权限。查询与 Preview 不长期持有事务，最终 Commit 重新验证；多动作必须原子成立时由注册 handler 组织联合计划，不由 LLM 多次独立调用保证一致性。工具循环有限，过时调用不重复应用；保留决策及执行原因。

## 6. Brain / 脑图研究（未冻结）

此前完整脑图节点、边、脑区映射及公式原文没有找回；不能假装已有批准方案。可确认历史 M1 有认知记忆层（工作记忆、情景检索、人际图谱、反思、模型路由）和前注意/显式认知分离。Brain 可是功能性认知网络、语义联想图、动态激活图、工作空间或功能脑区模型，这些不必合为一张图。候选 A：无独立脑图的分布式功能 baseline；B：类型化稀疏语义/激活图，节点为内部表征或记忆/目标引用，边为关联/促进/抑制，激活与长期结构分开；C：多个独立功能子网络组合。示例 a_next=clamp(decay(a,dt)+incoming(a,edges,dt)+inputs,bounds)，同步/异步、单位、稳定性、阈值、随机流、预算必须论证，不是生物神经科学事实。

Brain 若有独立动态状态则自有 Owner，不吞并 Body/Memory/Motivation/Attention，不复制客观事实；激活不等于注意/认知/行动。时间、事务、失效、学习、遗忘、规模、计算预算与可复现性须明确。高频图演化不等于消耗模拟注意力或每节点调用 LLM。以联想、走神、情境触发、习惯化、内部思绪竞争、反馈学习反例比较 A/B/C，证明实际新增能力再选择；不得先造 Graph Runtime 再找问题。后续如借鉴 Wickens/Pashler/Monsell、思绪游离、传播激活或全局工作空间，重新查原始研究。

## 7. 验证与研发路线

先独立复审 R2 生产代码、Diff、失败路径、中文规范和 CI，再研究 L2 Operations+Resources 的非人生/人格联合切片，随后 Execution/Notifications 与最小 L3；Life Core 需求研究可并行反推内核。D3 自主注意力/动机/行为 MVP 可用脚本认知；D4 插件扩展与 Brain/记忆研究；D5 多场景、长期运行、重放、性能和收敛；M2 持久化恢复另议。任何阶段不以实现存在或报告绿灯替代证据。

继承 [历史 S1–S9、K01–K16、A01–A18](../history/AVLS_Kernel_Redesign_Handoff.md)：看剧临时工作并恢复；回复消息；音乐并行；腹痛/能力失效；工作疲劳→摸鱼→恢复；未注意刺激撤销；认知异常迟到；Habit/Growth 扩展；非人生设备。测试只注入初始状态、真实外部事实和脚本决策，不能手工逐步调用 Evaluate/Enqueue/Complete/Resume 来伪造闭环。

新增研究验收（非已执行）：
- 资源不足、资源仍充足但疼痛显著、无意识三种健康轨迹；容量与真实分配无非法公开窗口。
- 同事务协调覆盖演化/外部命令/工具调用/初始化/恢复；失败候选全回滚，选择性依赖与无界环反例。
- LLM 始终超时、错误、重复、超次数、身体恢复、迟到结果；程序仍合法运行，资源和中断记录无泄漏。
- 新外围插件无需改 Health/Work/Attention/Cognition 的具体业务分支即可真实改变轨迹；增加工具无需核心实现修改；验证工具授权、信息边界、prompt 冲突与预算。
- 同因果多事件合并；撤销未观察刺激不进入记忆；Brain 高频演化不导致无意义调用。
- 实际 LLM 在无预设跨插件语义映射的情境中使用多个插件工具完成合理计划，对比纯规则 baseline；脚本只能证明运行机制，不证明开放语义能力。
- 删除 LC 后非人生内核仍独立运行；固定输入/种子/外部结果重放，七天虚拟运行及高频终态任务检查活跃对象、历史、去重和资源有界；报告实际性能与误差，不预先许诺真实性。

当前关键决策：A+B 是否足以覆盖硬约束协调；L2 Resources 与 Operations 的最薄边界；唤醒职责及合并策略；认知资源与真实执行租约；结构化贡献/工具装配；Brain 是否需要独立 Owner。以上均保留候选。主架构继续以需求—反例—比较—原型—实际源码验收为流程。
