# Mind 详细说明 · 一个模拟居民如何认识世界、作出决定并记住后果

适用范围为 AVLS 第二十阶段的生产实现，覆盖单人生活、多人共同世界和面对面社会交往。核心源码在 [Avls.Life.Mind](../../src/Avls.Life.Mind)。本文从一个居民的视角讲清整条调用链。需要查方法签名时，参阅 [Mind 开发手册](mind.md)。

**Mind 决定这个人此刻能知道什么、能想起什么、什么时候有机会重新考虑。模拟 AI 决定自己相信什么、想做什么。DM 核对这句话能否成为一次具体尝试。最终做成了什么，由实际参与和业务结算证明。**

[查看真实记录](#10-从一份-deepseek-记录读懂整个过程) · [运行最小示例](#11-在本机走通一次决定) · [插件接入](#12-接入一个新的业务插件) · [排障](#13-排障时先找哪条证据)

第一次阅读可按下面的路线选择章节。

| 想弄清的问题 | 建议顺序 |
|---|---|
| 系统怎样限制一个有自主判断能力的 LLM | 第 1、2、6、7 节 |
| 为什么环境变了，角色却没看见，或看见后没有行动 | 第 3、4、5、13 节 |
| 为什么有些事会忘，另一些印象能跨越多次相遇 | 第 5、8、9 节 |
| 怎样接入新插件，如何在本机重现 | 第 10 至 13 节 |
| 哪些能力保留在当前生产路径 | 第 14 节 |

## 1. 谁决定角色知道什么

Life Core（LC）让模拟居民在程序约束的世界里生活。世界可以同时存在许多事实，其中只有一部分与这个人接触，接触过的内容又只有一部分会进入注意。角色根据自己的经历形成解释，解释可以不完整，也可能错。系统只允许它在当下条件内尝试行动。

```mermaid
flowchart LR
  P["身体、场所、工作、通信、交往"] -->|"本人当下能感到的投影"| M["Mind"]
  M <-->|"已注意的经历和有限唤回"| H["Memory"]
  M -->|"冻结的一轮叙述"| C["受信驱动 MindSession"]
  C <-->|"人设、感受、经历和本人表态"| L["模拟 AI 与角色 Agent"]
  C -->|"暂存本人便签"| M
  C -->|"本轮原句"| D["DM"]
  D <-->|"独立解释和候选核对"| I["DM 语义服务"]
  D <-->|"核对机会、消费窗口、反馈"| M
  D -->|"一次受限的尝试"| A["Activity"]
  A <-->|"能力、耗时与结算凭证"| P
  A -->|"原尝试的交接结果"| D
```

| 所有者 | 自己掌握的内容 | 交给下游的内容 |
|---|---|---|
| 各业务插件 | 身体、位置、库存、岗位、余额、原始消息等事实 | 获准给本人的体验、当前可做的事和真实结果 |
| [MindPlugin](../../src/Avls.Life.Mind/MindPlugin.cs) | 感知版本、注意窗口、内在感受、便签、计划、挂念和个人印象 | 给角色的自然语言材料，给 DM 的有限核对依据 |
| [MemoryPlugin](../../src/Avls.Life.Memory/MemoryPlugin.cs) | 已注意经历的版本记录、近期片段和较长期印象 | 本次相关的少量旧事 |
| [模拟 AI](../../src/Avls.Life.Conductor/PlanningCharacter.cs) | 对现状的理解、愿望、推理、说法、关系判断和取舍 | 一句当前意图，可附本人愿意留下的记事 |
| [MindSession](../../src/Avls.Life.Conductor/MindSession.cs) | 角色与解释服务的调用顺序、期限、窗口号、历史及未决工作 | 用正确的调用身份递交原始回复，等待程序核对 |
| [DM](../../src/Avls.Life.Dm/DmPlugin.cs) | 可见机会到动作的映射、解释草稿、待确认项、在途尝试和回执 | 给 Activity 的有限决定，给 Mind 的本人反馈 |
| [Activity](../../src/Avls.Life.Activity) 与 [Participation](../../src/Avls.Life.Participation) | 行动的接纳、资源条件、尝试键、参与时段与交接过程 | 使领域提供者可以按真实投入交付，由 DM 核对结果 |
| [通用 Agent](../../src/Avls.Life.Agent) | 消息格式、模型适配、工具往返、原始上下文预算 | 模型响应与用量。角色模板由 Mind 注入，语义模板由 DM 注入 |

### 谁能读到什么

[标准装配](../../samples/Avls.MindLab/LifeAssembly.cs)给 `actor` 的公开入口只有 `lc.mind.observe` 和 `lc.dm.intend`。技术适配器保留轮号、阶段等控制信息，角色获得的世界材料用自然语言表达。角色不能用一句“查询全部库存”取得 World 的查询能力。

`director` 是受信驱动身份。它可以读取 `desk`、`journal`、`dynamics` 等受限视图，按阶段调用准备、解释和结算入口。`observer` 用于共同世界审计。持有应用对象的宿主代码需要受信，模型和外部消息都不应得到该对象或任意客户端。权限边界在装配、框架授权、交易检查和领域复核中执行，提示词只协助模型理解表达方式。

`Observation.Text` 是连续的第一人称叙述。`MindDesk` 则将同一窗口的叙述、工作记录、计划和可用工具材料分栏。`PlanningCharacter` 使用后者组装请求。`Focus` 中包含的提供者标识、版本、目标和到期刻度供 DM 核对，不直接交给角色。角色在工具里使用的候选序号只对应本轮显示给它的文字。

## 2. 一次决定从哪里开始，到哪里结束

入口通常是一次业务变化、一个已到期的挂念或进行中活动的观察时刻。`MindSession.RunUntilAsync` 驱动单人，`RunTogetherAsync` 驱动多人。两者都先查 `lc.dm.next`。有未核对的交接时，驱动先处理交接，避免人物在同一件事上同时拿到相互矛盾的结果。

```mermaid
sequenceDiagram
    participant P as 业务插件
    participant M as Mind
    participant S as MindSession
    participant R as 角色模型
    participant D as DM
    participant A as Activity
    P->>M: notice 本人可见的新版本
    S->>D: next 后按方向调用 prepare
    D->>M: open 选取主题并联想
    S->>M: observe 与 desk
    S->>R: 本轮主观材料及允许的工具
    R-->>S: 一句意图与可选便签
    opt 有个人记事
        S->>M: stage_note 暂存
    end
    S->>D: intend 带轮号的原句
    opt 需要独立语义解释
        S->>D: meaning_request
        Note over S,D: 驱动在插件事务外请求独立解释服务
        S->>D: resolve 送回受限解释
    end
    D->>M: take 一次消费本人窗口
    alt 等待、回忆、重述或需要确认
        D-->>M: 按需要反馈或保留待核对提议
    else 已经明确的本人选择
        D->>A: submit 申请行动
        A->>D: claim 领取原决定
        D->>M: begin_attempt 复查当前机会
        A->>P: 复核条件并投入
        P-->>A: 实际结果或中断
        S->>D: reconcile 核对交接
        D->>M: reflect 记录本人结果
    end
```

这里的“同一次决定”可以跨好几次事务。请求 LLM 时没有一直占用的内核写事务。等待服务期间，来信、时间、身体或他人的行动都可能使旧窗口失效。返回后必须再核对。

| 观察到的标志 | 证明了什么 | 还需要检查什么 |
|---|---|---|
| `Observation.Turn > 0` | 这个人有一个尚未过期的窗口 | 本人是否表态，提交时窗口是否仍有效 |
| `stage_note` 返回 `Committed` | 草稿已与轮号、完整原句绑定 | DM 是否消费同一原句 |
| `Interpreting` | DM 已保留待解释的原句 | 解释有没有回来，候选和窗口是否仍有效 |
| `Proposed` | DM 准备让本人核对一个具体做法 | 新窗口中本人是否确认 |
| `Admitted` | Activity 已接纳安排 | 可能仍未真正开始，操作键可为零 |
| `Running` 或某次交接的 `Accepted` | 参与过程已开始或仍在进行 | 是否实际完成、被中断、搁置或条件失效 |
| DM 的 `Completed` | 此次动作已按交接凭证完成 | 动作本身是什么，是否有相应物品、资金或计划变化 |

尤其要看动作名称。完成“答应一起做”只能证明已作出回应。随后每个人还要决定是否投入，受托方的结算规则决定是否分钱。只看一条 `Completed` 无法判断整个目标是否达成。

## 3. 环境怎样变成个人感知

[感知契约](../../src/Avls.Life.Mind/Contracts.cs)分三个阶段。装配方先授予一条 `SensePort`，提供者在业务事务中送来 `Impression`，Mind 在主体真正注意到时才把对应做法冻结为 `Grounding`。这三者的存活时间不同。

### 从提供者到 Mind

| 字段 | 程序检查 | 接入时该怎样理解 |
|---|---|---|
| `Source + Topic` | 直接调用者必须与端口来源一致，主题必须登记，组合唯一 | 一个来源可以有多条主题。外部输入不能在载荷里自报另一个调用者 |
| `Version` | 逐条线路严格递增，第一版大于零 | 撤回也要发布新版。只要这个版本被替换，旧机会就失效 |
| `Salience`、`Tone` | 显著度不得超过该线路授权上限 1–100。非零感受要有授权，绝对值不能高于显著度 | 紧迫程度与舒适程度是不同的信息。提供者不能直接改写角色的信任和目标 |
| `Text`、`Lifetime` | 活跃投影用单行文字，最多 160 个 UTF-16 代码单元。通常有效期大于零且不超过 7 天 | 只有开通 `UntilReplaced` 的端口才能使用 `Perception.UntilChanged`，后续变化须主动换版或撤回 |
| `Options` | 每版至多 4 项。每项必须使用已登记的 `Key`，`Key + Target` 不能重复 | 允许只有感受、没有做法。目标是提供者可复核的标识，角色只看到短语 |
| `Phrase`、`Target` | 短语最多 40 个代码单元，须保留清晰的引语边界。目标最多 48 个 ASCII 字母、数字、短横线或下划线 | 同名短语即使技术目标不同，也不能靠候选顺序暗选其中一个 |
| `Measure`、`Estimate`、`Quantity` | 分别检查可感知量纲、预计变化或耗时、本人须填写的数值范围和精度 | 预计值不能替代结算。带实际变化的量测还要核对原操作键、旧值、目标、工作时长和是否已经报告 |
| `Personal`、`PersonCue` | 只有个人线路能带人物依据，事件不能来自未来，同一序号的依据、时刻和权重不能改写 | 姓名可以在介绍后更新，对同一人的既有判断继续保留 |

普通线路上限为 32 条，人物线路上限为 7 条，总计至多 39 条。每条只保留当前投影和版本。`Salience = 0` 表示撤回，要求文字为空、有效期为零、无候选。撤回不会让旧版本重新合法。

提供者通常在装配时调用 `RequireMind()`，在自己的事务中调用 `ctx.Convey(item)`。`notice` 返回 `false` 表示投递没有被接纳。`Convey` 会将失败升级为异常，阻止本次业务改变和它的主观投影只发布一半。直接调用 `notice` 的接入方需要自己检查结果。

### 什么时候可以作出决定

1. 驱动向 DM 请求准备这一轮。`lc.mind.wake` 只预测，`lc.mind.open` 才能选择焦点、写下已见时刻、触发记忆联想并冻结叙述。
2. Mind 先排除撤回和到期主题，再按注意机制取至多 4 条。即使每条都有 4 个做法，单个普通窗口也至多从这些主题得到 16 项。保留进度的主题还会过滤重复开工的选项。
3. 窗口用 `Turn` 区分。有效期通常至多 2 个模拟分钟，可能被已选投影、待确认提案、工作记录、计划、挂念或可接回进度的期限进一步缩短。有效区间左闭右开，恰好到期便不能消费。
4. 普通窗口内反复查询 `observe` 只读同一份材料。没有有效窗口时返回 `Turn = 0` 和空文字。角色不能靠查询刷新旧信息的寿命。
5. 已入选主题换版、收到显著度至少 85 的新投影或清醒宽度改变时，当前窗口可被撤销。一个未入选的普通变化无需让正在进行的推理全部作废。
6. `take` 只消费一次。DM 在真正尝试之前还会经 `begin_attempt` 再查来源、主题、版本、端点、完整做法和清醒状态。即使表态曾经有效，经过一段时间以后也可能做不成。

实现入口为 [Notice 与 Take](../../src/Avls.Life.Mind/MindPlugin.cs)、[Open 与 See](../../src/Avls.Life.Mind/Attention.cs) 和 [量测证据](../../src/Avls.Life.Mind/MeasureEvidence.cs)。

## 4. 为什么此刻先想到这件事

### 何时会重新考虑

模拟时间来自同一个逻辑时钟。服务超时采用单独的时间来源。一次模型响应在现实中花了几秒，并不自动给角色增加几秒工作进度。

[默认节律](../../src/Avls.Life.Mind/Awakening.cs)把普通决定之间的最短间隔设为 2 秒，把有持续线索时的再次回顾间隔设为 5 分钟。清醒宽度可由唯一获准的提供者设置成 0–4。宽度为 0 时，正在显示的窗口失效，已有线路继续保留，恢复意识后按当时的有效性重查。

| 触发来源 | 可能看见的原因 | 实际含义 |
|---|---|---|
| 紧急信号、反馈和新主题 | `Urgent`、`Feedback`、`NewImpression` | 有足够理由尽早重新选择焦点，仍需满足时间和清醒门槛 |
| 等待已久、需要累积 | `Reorient`、`Need` | 原先落选的内容再次竞争，或内部需要到达尚未确认的强度档 |
| 打算与真实进度 | `Reminder`、`Return`、`Resumption` | 重新考虑待办、接回期限或已经失去的进度 |
| 旧线索仍有效 | `Revisit` | 在没有更新输入时也可以再看一次 |
| 无可预测时刻 | `Quiet`、`Unconscious` | 等待业务、时钟或身体变化。驱动不应循环调用模型 |

`Awakening.At` 是可空的绝对模拟刻度。到达该时刻仍会重新核对。若在查询和推进之间有输入提交，[驱动](../../src/Avls.Life.Conductor/LifeLoop.cs)使用带版本的 `AdvanceOneAsync` 拒用旧预测，重新读取方向。不会一次把时钟推进到旧预测的终点而越过新提交。

### 需要、情绪和注意竞争

[MindProfile](../../src/Avls.Life.Mind/Motivation.cs)最多配置 8 项需要和 64 条关联。`Needs`、`Links` 表达个人关心什么，以及哪些感知或实际行动与它有关。`Breadth`、`Persistence`、`Reactivity` 分别控制注意广度、延续性和感受反应程度。`During` 控制进行中观察。裸建 `MindPlugin` 时缺省为 `Baseline`，没有需要且未启用 `During` 时使用基础排序。样例可通过 `LifeAssembly.Person()`、`Resident(...)` 或显式配置启用动态路径。

动态路径分为先筛选、后感受两步。先接收尚未处理的实际行动结果，并用先前已知的状态排序。本轮选中的新体验才进入感受计算，影响本人叙述与后续注意。这样，未被注意到的某句消息不能仅凭正文提前改变心情。

- **需要强度**。内部水平可以从初始值开始，按 `Rise` 随逻辑时间增加，上限 100。已注意且仍有效的不适可经主题关联形成外部压力。强度取两者较大值乘重要性再除以 100。行动关联配置的缓解量只在相应的真实成功结果被接收时生效。生理数值仍由身体插件结算。
- **竞争和犹豫**。强度至少 20 的需要才参与内心主次表达。前一次主导需要可暂时保留优势。另一需要达到 30 且与主导者差距不超过 15 时，叙述可以表达犹豫。内部压力跨过 50、80 两档可触发再考虑。
- **情绪**。愉悦度、唤醒度、掌控感由新感受和已核实的成败更新，在没有新刺激时分别按 30、12、60 个模拟分钟消退。选取焦点时，唤醒度至少 55 会使大于 1 的注意宽度再少一项。主动停下和根本没开始的尝试不会自动记成一次失败刺激。
- **主题排序**。未见的紧急主题优先，其后处理需要澄清的焦点及其具体目标，再给等得太久的线索机会，最后比较注意分量和稳定次序。未看过的线索等待 30 秒、看过的线索等待 10 分钟后可以进入逾期比较。基础路径使用紧急、澄清、未见和随时间增加的简单顺序。

动态排序中，同一优先层内的分量可按下式核对。

```text
注意分量 = 显著度 + 需要关联 + 已有打算 + 连续性
         − 熟悉度 + 过去结果的影响 + 情绪影响 + 新鲜与等待
```

这里比较的是哪些主题先进入视野。某个需要最强、某条线索排第一，都不会强制模拟 AI 选择相应行动。`lc.mind.dynamics` 提供受信侧核对所需的 `Last.Selected` 和个人感受，不能把这份诊断当作角色的提示材料。排序使用当时的状态，`Last.Feeling` 已经包含本次体验引发的变化，两者对应的计算时点有区别。

源代码依次见 [需要累积](../../src/Avls.Life.Mind/Needs.cs)、[情绪与结果](../../src/Avls.Life.Mind/Appraisal.cs)、[注意竞争](../../src/Avls.Life.Mind/Competition.cs)。

## 5. 五类记忆分别保存什么

“角色还记得”可以表示不同的事。排查时先选择正确的记录，再看对应的时间和容量。

| 内容和所有者 | 容量与时间 | 能做什么 |
|---|---|---|
| 当前感知，Mind | 每条线路的最新投影，按提供者期限失效 | 重新参与注意竞争，仍有效的做法才能进入当前选择 |
| 近期经历与长期印象，Memory | 近期 32 条，长期 16 条，版本记录另计 | 让本人回想以前遇到过什么，保留发生时间和后来有变化的提示 |
| 工作记录与个人任务，Mind | 最近 8 条普通决定、6 小时，最近 3 条直接展示。一个目标，至多 6 个待做步骤 | 保留自己的话、提醒、进度和最近一次实际尝试依据 |
| 自述与对人印象，Mind | 一份可修订的长期自述。每位接触者保留最近 4 次评价依据 | 保存个人理解。可以修订和淡化，不能改变他人的状态 |
| 原始模型上下文，Conductor 与 Agent | 默认 16 个完整回合、49,152 个 UTF-8 字节、6 个模拟小时，任一预算均可触发裁减 | 延续原始对话与工具往返，使前缀可复用。不能恢复过期的业务权限 |

### Memory 如何编码与唤回

只有普通开窗或途中实际观察时进入注意的材料才会送入 `lc.memory.associate`。一次普通联想最多接收 4 个外部主题和 1 条自身反馈。按 `Source + Topic` 记录已见最高版本，同一版反复出现不会产生新证据。

**版本记录与经历正文分开保存。** 即使一个人先后注意过全部 39 个外部主题，再收到自身反馈，也只需要 40 个版本位置。这个上限从 `SensePort.MaxPerMind + 1` 推导。近期正文仍然只有 32 条。最早的正文被淘汰后，不能再把同一版本当成新经历。[满容量回归测试](../../tests/Avls.Life.Mind.Tests/PerceptionCapacityTests.cs)覆盖普通线路、人物线路、本人反馈和首条线路更新。

- 近期经历按显著度保留 `1 + Salience` 个模拟小时，容量不足时优先移走较早的记录。一次最多唤回 2 条近期片段。
- 高显著度体验、带实际结果的本人经历，或至少相隔 1 小时出现的新版本相似经历，可以留下长期印象。澄清和单纯提出愿望不会巩固为已完成的个人成果。
- 同一印象通过新版本再次得到印证后，强度最高为 8。按最近一次有效印证计，保留期从 14 天逐级增加至 63 天。后来出现不同内容时，旧印象可以保留变化标记。容量竞争也可能使它更早退出。
- 普通联想优先唤回一天以前、与当下相关且最近 6 小时没有反复出现的印象。主动回想可跨主题，长期检索的时间门槛降到 1 小时。一次最多附带 1 条长期印象。读回旧事不会刷新其证据寿命。

记忆返回的是叙述。旧经历中曾经出现的做法，需要在新的 `Focus` 中有当前依据才能再次执行。应用重新启动时，内存状态不会自动从某个全局人物库恢复。MindLab 可以在新实例里按受检记录重演。

进一步查阅 [Memory 手册](mind_memory.md)、[巩固与检索实现](../../src/Avls.Life.Memory/Consolidation.cs)。

## 6. 提示词、短期上下文与角色自主推理

### Mind 准备内容，Agent 负责与模型交互

[MindPrompts](../../src/Avls.Life.Mind/MindPrompts.cs)定义角色指令、分栏布局、阶段提示和工具说明。装配可以传入不同的模板。`MindSession` 读取本人的固定模板，[PlanningCharacter](../../src/Avls.Life.Conductor/PlanningCharacter.cs)将已获准的内容填入 [PromptTemplate](../../src/Avls.Life.Agent/PromptTemplate.cs)。共同世界有独立成员作用域，带社会插件时选用 `MindPrompts.Social`。

| 模板位置 | 内容来自哪里 | 需要防止的混淆 |
|---|---|---|
| `persona` | 装配给本人的人设和自我称呼 | 他人没有自动获得这段人设 |
| `senses`、`feedback` | 当下所见、内心感受、已核对的上次结果或待确认问题 | 别人说“我给你钱了”和钱包实际收到钱是不同来源 |
| `memories`、`prospects` | 有年龄提示的旧经历、挂念、当前投入和可接回时限 | 以前能做的事可能已经失效 |
| `recent`、`memos`、`recency` | 近期表达、已提交的短提醒、长期自述、还有没有更早记录 | 含显式引语的意图在工作流水里用概述替代，避免把旧正文当成新的发送请求 |
| `plan`、`choices` | 当前个人目标、剩余步骤、本轮能考虑的做法 | 计划里的一步不占用物品、岗位或行动名额 |
| `stage` | 此刻是自由决定、解释核对、重述，还是途中选择 | 进行中只处理原行动，不附带启动另一项工作 |

`ICharacter` 可以只根据连续叙述回答一句话。需要读较早记录、安排任务和保留个人判断时，使用 `IPlanningCharacter`。角色本身可以由 LLM 实现，离线测试也可以传入可控的实现。两种接入最后都要通过同一个 DM 和实际提供者。

### 工具能改动的范围

| 工具 | 由谁使用 | 允许产生的结果 |
|---|---|---|
| `read_earlier` | 角色 | 阅读本人仍在工作记录期限内、未直接展开的早期片段 |
| `arrange` | 角色 | 提议便签、任务编辑、可选长期自述或对人的印象。仍需由原窗口接纳 |
| `express` | 角色 | 重述一项意图，把动作描述和需逐字投递的正文分开。金额输入有独立格式检查 |
| `weigh` | 进行中的角色 | 对眼下这次行动选择继续、中断，或在可保留时搁置 |
| `check_reading` | 独立 DM 解释服务 | 检查对原句的有限解释，不授予行动权 |

工具的集合与可提交字段随阶段变化。长时自述需要此前的实际尝试依据。对人形成印象需要本轮可评价的对象。确认、重述和途中复核不接收新的个人计划编辑。约束由工具参数校验、驱动和 Mind 的事务共同执行。模型仅在文字中声称自己调用了某个工具不会造成状态变更。

### 保留原文时怎样控制增长

[RoleJournal](../../src/Avls.Life.Conductor/RoleJournal.cs)暂存一个完整回合，包含角色输入、工具调用及返回，以及本轮适用的回复。在读取下一次上下文前，它用 `lc.dm.was_accepted(turn, text)` 复查窗口和原句。只有被接纳的原句才进入该历史。失效的候选不应占用下一轮的正式上下文。

[PromptHistory](../../src/Avls.Life.Agent/PromptHistory.cs)按整轮淘汰。先清除到龄回合。超过轮数或字节预算时成批移走较旧回合，通常缩回约一半，给仍放得下的最新完整回合留出空间。单轮就超过硬上限时，这一轮也不能留在前缀中。`MaxBytes` 计序列化消息的 UTF-8 字节，不等于 token 数，也不含本轮所有工具与系统消息。

这项设计让已接纳的原文和工具上下文能重复使用。服务端是否实际命中缓存仍以用量回执为准。关闭 `keepHistory` 只影响模型前缀，Mind 中的目标、已核销进度和个人印象继续存在。启用原生思考续接时，按本地私有资料处理 `.local.json`，不要放入公开回放。

### 角色服务和解释服务怎样失败

[驱动](../../src/Avls.Life.Conductor/MindSession.cs)按应用和成员保存调用状态。同一个人、同一轮至多尝试 2 次，同一逻辑时刻至多 8 次，一个服务计时分钟内至多 24 次。此处计驱动获准尝试的次数，一个尝试内部可能发生多次模型请求。角色调用和[解释调用](../../src/Avls.Life.Conductor/InterpretationFlow.cs)分别设 75 秒和 45 秒的取消期限。

已有未确认工作时先查原工作状态。若此前模型调用仍未结束，不并发补发同一人的另一轮。若 DM 已有待解释原句，优先续办解释。若本轮便签已经暂存，规划驱动可以取回绑定的原句。上述恢复都要重新检查窗口。`Limited`、`InvalidReply`、`InvalidMeaning`、`Unsettled` 等状态需要分别处理，不能笼统改写成角色选择了等待。

## 7. DM 怎样把原话变成安全的尝试

[装配路由](../../samples/Avls.MindLab/LifeAssembly.cs)用 `(Source, Topic, Key)` 选择动作。诉求可以用自然语言描述，目标从本人的有效机会取得。DM 无权向别人的窗口取选项，也不接受模型自行构造的目标标识。

### 独立语义路径

1. `lc.dm.intend` 检查本轮和单行原句。原句最长 200 个 UTF-16 代码单元。近期已接纳的同轮同句可以识别为重复提交。同轮换句产生冲突。
2. 在 `semantic: true` 时，通常先保留待解释的原句。驱动从 `meaning_request` 取得材料，把动作部分、是否有正文、候选短语和适用的澄清线索交给独立服务。可识别的引语正文留在受信侧，角色的私人便签、完整历史和账户明细不交给解释模型。
3. `resolve` 检查原轮、原句、当前候选和解释字段，再消费窗口。候选必须唯一可辨。结构不合法的解释会被拒绝，事务内已做的变更一起回滚。合规的“无法执行”分类可以被正常接纳，随后只给反馈。
4. 明确表示现在执行、逐字对应唯一短语且参数满足路由要求时，可以直接提交。带引语时还要有 `DirectQuote` 授权。语义转述、延期和两步先后通常需要本人在新窗口复核。若环境变化使原目标不再唯一，旧确认失效。
5. 本人确认后仍只安排当前一步。两步表达中，第一步真实完成后才留下第二步的提醒。到时必须重新看到机会并表态。报价要求一个明确正数。聊天里出现几种价钱，不能让解释器代选一个。

接受原话时，`lc.mind.take` 会同时核对 `stage_note`。相同窗口、相同原句且字段仍合法时，便签与表态一起生效。意图被听懂但没有做成事，个人想法仍可能保留。实际进度另由交付结果核对。

| 输入或状态 | 系统反应 |
|---|---|
| `Wait`、`Recall` | 等下一次机会，或请求下一轮联想。主动回想可以限于刚实际看见的主题 |
| `Ambiguous`、`Compound`、`Clarify` | 给本人澄清机会，不凭相似度替人挑选目标或拼接两次执行 |
| `Negative`、`Conditional`、`Unsupported` | 保留相应反馈，不创建该动作 |
| `Proposed` | 让本人核对具体做法、对象、正文或先后顺序，可放弃或改选 |
| `Deferred`、`PlanLimit` | 本人明确推迟后尝试登记挂念，满额时反馈未能登记 |
| `NotAdmitted`、`Blocked` | 安排没有被接纳，或尚未启动就遇到资源条件不足 |
| `Unconfirmed`、`OperatorReview` | 交接证据不完整、矛盾或要求复核。应查询原工作和活动，避免把重试变成重复执行 |

[语义装配](../../src/Avls.Life.Dm/SemanticFlow.cs)与[离线精确路径](../../src/Avls.Life.Dm/Language.cs)有区别。`LifeAssembly.Build` 的 `semantic` 参数默认是 `false`，适合受控输入和离线探针。`BuildCommunity` 默认是 `true`。启用语义服务时路由中的别名会被清空。应检查本轮可见候选、独立解释和本人复核，不能靠为某条测试句补别名扩大能力。

### 真正开始与完成

DM 建立一份有限决定，限定动作和目标，可领取一次。失效时刻取原机会端点和当前时刻加一天的较早值。Activity 生成操作键并调用 `lc.dm.claim`，DM 通过 `lc.mind.begin_attempt` 再查当前机会。若身体、位置、库存等条件已经变化，领域方仍有权拒绝。

[交接核对](../../src/Avls.Life.Dm/Outcomes.cs)检查活动、步骤、动作和尝试键。只有已经关闭、原操作键有效且交接结果为 `Done` 或 `Completed` 时，DM 才认定本次成功。本人主动终止与未开始分别记述。业务提供者负责扣钱、移交物品、结算工资或改变身体。Mind 只能根据实际结果修订主观记录。

## 8. 计划、挂念、真实进度与行动中的感知

一个人可以有一个明确目标、几件想稍后再考虑的事，以及数件已经动过手、还能接回的工作。三者各有自己的期限和操作。

| 对象 | 保存什么 | 满额或到期时怎样处理 |
|---|---|---|
| [个人计划](../../src/Avls.Life.Mind/WorkingMemory.cs) | 当前目标、余项、已验证的步数、暂停标志 | 一个目标，至多 6 步。有效编辑或匹配首步成功后再保留 14 天，单纯查看和 `keep` 不续期 |
| [未来打算](../../src/Avls.Life.Mind/ProspectiveMemory.cs) | 曾经想做的来源、主题、做法、目标及提醒时刻 | 至多 4 条，每条自登记起 14 天。新挂念不能静默挤掉已有的 4 条 |
| [保留的实际进度](../../src/Avls.Life.Mind/Suspension.cs) | 原活动、原操作键、本人已投入量、剩余工作、业务期限和原机会 | `During.Capacity` 配置为 0–4，默认 3。错过最晚接回时刻、条件换版或本人放弃时由 DM 先核对并释放 |

### 计划怎样前进

`arrange` 的 `memo` 和新建时的 `goal` 分别最多 80 个代码单元。工具用本轮选项序号指明步骤，驱动还原为短语，Mind 对唯一短语绑定来源、主题、类别和目标。同一短语对应多个做法时，不能靠文字相同推定已完成。

| 编辑或状态 | 含义 |
|---|---|
| `start` | 当前没有任务或登记的步骤已走完，可以创建新目标。允许只有目标，状态进入 `waiting` |
| `revise` | 用 1–6 个当前可见的步骤重排余项，保留已完成数及原暂停标志 |
| `pause` / `resume` | 暂停或恢复计划记录。手头正在进行的工作由另一条参与流程管理 |
| `drop` | 放下目标，保留已经发生的现实后果 |
| `keep` | 不改任务。可以有本轮提醒，也可以什么都不记 |
| `empty`、`active`、`paused`、`finished` | 依次表示没有当前目标、有余项、计划暂停、已登记的步骤全部走完 |

只有一次已核实的成功与未暂停计划的**第一个剩余步骤**在来源、主题、做法类别、目标和短语上完全匹配，`Done` 才加一。本人对“这个目标是否已实现”保留判断权。`finished` 只代表可核对的步骤已走完。另做一件有益的事可能获得真实收入，但原任务计数保持不变。

普通延期通常在半小时后首次提醒。两个明确动作有先后时，前项真实完成可立即提醒后项。消费到期提醒后，第一次间隔 6 小时，往后间隔 1 天。优先提示当前可重新选择的一项。提醒里不保存可自动发送的正文，唤起提醒也不签发行动。

### 行动进行到一半，新情况来了怎么办

[途中观察](../../src/Avls.Life.Mind/Monitoring.cs)由 `ActionAwareness` 启用。默认每 10 分钟复看进度，一般事件设 20 秒安静间隔。参与条件变化、紧急线索、将很快错过的机会等可以使观察提前。没有开启途中感知时，不应假设模型会定期检查在途工作。

驱动读取原参与的 `ActionPulse`，核对操作键、实际投入、预计总量、是否仍能参与和是否允许中断。一次观察可以只形成体验。只有确实可中断且有相应动因时，Mind 才开放一次 `Watching` 窗口。该窗口只在当前逻辑刻度有效。模型用 `weigh` 表态，不能在同一窗口开新工作。

- **继续**保留当前参与，后续仍按现实条件核对。
- **中断**要求原活动可以停止。实际交接成功后反馈本人主动停下，不能记成完工。
- **暂时搁置**还要求有容量、有可验证的部分投入、有原会话版本和期限，且原机会仍有效。最迟接回时刻为 `FinishBy − (Expected − Effective)`。如果连下一次最低思考间隔都容不下，不开放搁置选项。

搁置期间不增加有效投入。接回时复核原机会、期限、会话版本、已投入量、预期量和实际资源。默认从 5 分钟后开始提醒，后续间隔按 2、4、8 倍退让，且不会超过最迟接回时刻。本人可以明确放弃。因条件消失或期限到达而释放时，也要先有真实的业务处理。

## 9. 主观认识怎样随经历改变

### 自述与对人的看法

`outlook` 是本人根据以往一次实际尝试写下的可修订自述。必须有 `LastResult` 才能填写。省略时保留，空串表示撤回，非空最多 120 个代码单元。记录保留支持这次自述的原轮号和尝试反馈。这个来源能证明本人经历过该事，不能证明其解释正确。

[个人印象](../../src/Avls.Life.Mind/PersonalKnowledge.cs)走另一条路径。面对面插件先把与本人相关的经历转换为 `PersonCue`。初见外观和互报姓名后的称呼可以不同，底层来源与线路保持不变。模型在普通窗口中可选填一个 `impression`，包括对象 `about`、至多 72 个代码单元的 `view`，以及信任 `trust` 和亲近 `warmth` 两个方向。

只有本人实际注意到、距开窗未满 1 天、序号晚于此前评价的经历才可作为新依据。每个方向可以增加、不变或降低。可以信任一个人办事的能力，同时不想与他亲近。对方不会自动得到一条对称评价。

| 社会插件送达的依据 | 单次变化的分量 |
|---|---:|
| 普通来话、提议及部分未能完成的共同结果 | 1 |
| 对方已交出一份实际投入，或对方退出已接下的合作 | 2 |
| 已核对的共同交付或实物成交 | 3 |
| 仅本人发言等没有新增对方依据的事件 | 0 |

程序只约束来源、分量和幅度。选择正负方向、是否修改印象由本人决定。每个方向限于 −12 至 12，以最近一次实际评价为锚点，每过完整一周向零减一档。查询次数不影响消退。本人下次看到的是“有些保留”“有点亲切”等自然语言和最近的私人看法。数字与最近 4 条依据仅供受信核对。

### 同一个世界里的多份 Mind

[共同世界装配](../../samples/Avls.MindLab/Community.cs)给 2–8 位居民分别创建 `PluginScope`、角色入口、受信驱动、Mind、Memory、DM、Activity 及个人业务状态。公共库存与雇主在组外管理。开启 `Society` 时，再装配公共现场协调者及每人独立的社会插件。

[多人驱动](../../src/Avls.Life.Conductor/CommunityLoop.cs)要求会话完整覆盖同一应用的成员。同一时刻轮到多个人决定时，先让他们分别获得本人的材料。推理可以并发，[提交次序](../../src/Avls.Life.Conductor/DecisionBatch.cs)受控，服务回复快慢不决定谁拿到最后一份资源。资源争用由相应业务的交付规则裁决。

初见只能稳定区分外观。一方自我介绍成功只让收件人获得说话者的公开称呼。双方都介绍过后，才可交换正式报价或协商双人委托。交谈需在清醒、同地且连续在场的条件下完成。提案可改价、拒绝、撤回或过期。活动完成时再核对现场、提案版本、接收者和财物条件。聊天正文只送给当事人，旁人可以从名额或库存变化感受到影响。

完整规则见[共同世界](mind_community.md)与[社会机制](mind_society.md)。当前没有旁听、跨地居民对话、借贷追偿或多人合约的执行规则。外界来信仍由 [Messenger](../../src/Avls.Life.Messenger) 区分提醒、本人阅读和回复。

## 10. 从一份 DeepSeek 记录读懂整个过程

打开[纸坊院记录](../evidence/mind/society/yard.json)，以阿乔 `qiao` 为观察对象。下面使用从 1 开始的批次号。`Parts` 是从 0 开始的数组，所以第 14 批在 `Parts[13]`。一批可包含多次内部推进和多人的表态，批次号与个人轮号不能互换。

| 批次 | 记录中的事实 | 读这条记录时要注意什么 |
|---|---|---|
| 5–6 | 阿乔先提出练习配色，核对后开始 `engage`，得到操作键 2 | 表达、确认和开始是三个不同标志 |
| 8–9 | 小原发出共同委托邀请。阿乔在途中判断后暂时搁置原练习 | 练习还在计划里，已付出的时间没有被抹掉 |
| 10–11 | 阿乔表达同意并再次确认。回应动作 `respond` 以操作键 3 完成 | 两人共同接单，尚未收到分账 |
| 12–14 | 阿乔另行决定出力。`teamwork` 以操作键 4 完成，二人各投入 110 秒，各得 7.30 元 | 阿乔钱包从 1.35 增至 8.65 元。原计划的 `Done` 仍是 1，剩余步骤仍为练习配色 |
| 15 | 阿乔根据第 7 号交付事件修订了对小原的印象，提出回去接着练习 | 私人看法可以更新。提出接回还要等待实际恢复 |
| 17 | 交接出现 `Resumed` 与 `Running`，重新使用操作键 2 | 这是原练习的继续。第 24 批结束时也还没有练完 |

这份记录中，阿乔对小原的信任和亲近由各 1 变为各 4，小原对阿乔仍为各 1。阿乔写下“说好平分就真平分，做完就分账，是个说到做到的人。”这是她自己的解释，合作分账可以独立从双方收付和有限委托余额复核。

排查同类问题时，在同一批依次对照以下位置。

1. `Run.Events[]` 中按 `Member` 找本人，读 `Event.Decision.Experience` 与 `Intention`。这是本人当时的观察和原句，规划服务还会使用分栏材料与历史。
2. 找 `Event.Latest` 的 `Turn`、`Stage`、`ActivityId`、`OperationKey` 和 `Action`。不同人的操作键可能恰好相同，始终连同成员身份一起核对。
3. 到 `People[]` 找同一成员。`Journal` 反映本人的计划，`Wallet` 和 `Habitat` 核对钱物，`Body` 核对真实摄入和能力。
4. `Contacts[].Recent` 保存双方各自的近况，`Opinions[].Recent` 保存本人的评价依据。用 `Number` 与 `Encounters.Recent` 对应。记录已滚出最近窗口时回看更早批次。

这是一段实际生成并可重演的经历。相同配置再次在线运行时，角色可以作出不同选择。另有[途中离场未能互相认识](../evidence/mind/society/crossing.json)和[商量租用但没有成交](../evidence/mind/society/stalls.json)两种边界结果。

## 11. 在本机走通一次决定

示例使用正式的 Mind、Memory、DM、Activity 和样例业务装配。为了让每次运行都能检查同一条件，这里以固定原句代替模型生成，走精确解释路径。示例验证暂存、本人接纳和幂等性，不用于评价模型理解力。

下面的 C# 代码块已纳入 [verify_examples.py](../../tools/verify_examples.py)。可在仓库根目录运行 `python -B -X utf8 tools/verify_examples.py`。也可在引用 `samples/Avls.MindLab/Avls.MindLab.csproj` 的 .NET 9 控制台项目中单独运行。

```csharp
using Avls.Framework;
using Avls.Life.Mind;
using Avls.MindLab;

await using var app = LifeAssembly.Build(profile: LifeAssembly.Person(), semantic: false);
await app.StartAsync();
await LifeAssembly.OrientAsync(app);

var driver = app.Client("director");
var actor = app.Client("actor");
PersonalJournal Journal() => driver.Query(new("lc.mind.journal")).Result.ReadAs<PersonalJournal>();
Observation Observe() => actor.Query(new("lc.mind.observe")).Result.ReadAs<Observation>();

var prepared = await driver.ExecuteAsync(new("lc.dm.prepare"));
var before = Observe();
if (prepared.Status != CallStatus.Committed || !prepared.Result.GetBoolean() ||
    before.Turn == 0 || Observe().Turn != before.Turn)
    throw new InvalidOperationException("连续读取必须指向同一个有效窗口。");
if (actor.Query(new("lc.mind.journal")).Status != CallStatus.Unauthorized)
    throw new InvalidOperationException("角色不应取得受信查询权限。");

const string text = "先等等";
var note = new ThoughtNote("留意刚才的变化", "start", "弄清自己现在的处境", []);
var draft = await driver.ExecuteAsync(new("lc.mind.stage_note"),
    new { turn = before.Turn, text, note });
if (draft.Status != CallStatus.Committed || Journal().Mode != "empty")
    throw new InvalidOperationException("暂存不能直接发布目标。");

var request = new { turn = before.Turn, text };
var answer = await actor.ExecuteAsync(new("lc.dm.intend"), request);
var accepted = Journal();
if (answer.Status != CallStatus.Committed || accepted.Mode != "waiting" ||
    accepted.Goal != note.Goal || accepted.Done != 0 || Observe().Turn != 0)
    throw new InvalidOperationException("原句接纳后应当有目标，还没有完成步骤。");

var repeat = await actor.ExecuteAsync(new("lc.dm.intend"), request);
var conflict = await actor.ExecuteAsync(new("lc.dm.intend"),
    new { turn = before.Turn, text = "回想一下" });
if (repeat.Status != CallStatus.Committed || conflict.Status != CallStatus.Rejected ||
    Journal().Turn != accepted.Turn || Journal().Done != 0)
    throw new InvalidOperationException("同一轮不能产生第二份决定。");
Console.WriteLine($"第 {accepted.Turn} 轮，目标为{accepted.Goal}，已完成 {accepted.Done} 步。");
```

输出的关键是已经有目标，完成步数仍为 0。正式运行时由 `MindSession` 负责这些交接。不要在它已经驱动这个人时，另起一个循环同时调用 `prepare` 或替角色提交决定。

### 从源代码重放真实记录

以下命令使用已保存的模型回答，重新运行程序。首次构建需还原 .NET 依赖，回放本身不需要 API 密钥。

```powershell
dotnet build Avls.sln -c Release -warnaserror
dotnet test tests/Avls.Life.Mind.Tests -c Release --no-build --filter "FullyQualifiedName~PerceptionCapacityTests"
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/subjective/live-life.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --community --replay docs/evidence/mind/society/yard.json --reverse
python -B -X utf8 tools/verify_society.py
```

区分三种实验。固定输入验证可执行约束，保存的真实回答用于检验重演一致性，重新请求模型才能观察新的自主行为。要做新的在线实验，按[单人手册](mind_subjective.md)或[多人手册](mind_society.md)选择明确的运行上限和新文件名。续跑先核对已有前缀，同一累计前缀的用量只计一次。

## 12. 接入一个新的业务插件

从“角色凭什么知道这件事”开始设计。只需要告知体验时，可以只做前两步，不必为了让角色知道一件事就提供可执行动作。

| 顺序 | 实现工作 | 必须能回答的问题 |
|---|---|---|
| 1 | 明确由哪个插件持有事实，哪些条件允许本人获知。确定主题、版本、显著度上限和撤回时机 | 其他人和未参与者能否得到同样的信息 |
| 2 | 给提供者声明 `RequireMind()`，把 `SensePort` 装入本人的 `MindPlugin`，在状态发生变化的事务内 `Convey` | 换版、撤回、到期、无意识和外层事务回滚分别留下什么 |
| 3 | 有可选行动时声明 `Possibility`。给目标稳定标识和可辨认的短语。数值或正文由本人明确提供 | 同名目标、过期物品、数量含糊时能否安全停下 |
| 4 | 通过 `Route` 将获准的来源、主题和类别映射到 `ActionBinding`，由 Activity 调用提供者 | 能否绕开原窗口、授权、身体约束或工具资格 |
| 5 | 定义实际开始、耗时、参与、中断、可否搁置、终态和凭证。按需使用 `ParticipationClock` | 何时真正扣款或消耗库存，是否会有半笔交割、重复结算或无投入收益 |
| 6 | 如果该体验与个人需要有关，在装配层增加可选 `NeedLink`。把相应描述留在本人视角 | 去掉这条关联后，世界规则是否仍成立，角色是否仍有拒绝权 |
| 7 | 在 [MindLab](../../samples/Avls.MindLab) 装配，新增权限、同刻竞争、边界时刻、反向装配和回放测试 | 同一意图在资源足够与不足时，是否产生有证据支持的不同结果 |

阅读一条现有链路时，可以从 [Messenger](../../src/Avls.Life.Messenger) 的来信提醒和阅读开始，再读 [World](../../src/Avls.Life.World) 的库存与物品使用，最后读 [Society](../../src/Avls.Life.Society) 的当面交割。三条链路分别展示获知内容的条件、物品归属和消耗，以及双方同意、连续在场与对账。

## 13. 排障时先找哪条证据

用受信调试身份核对，不要给角色开放更多权限来排查。多人场景始终先选对成员作用域，再看时刻、轮号和操作键。

| 现象 | 第一处检查 | 继续追查 |
|---|---|---|
| 业务事实变了，角色完全不知道 | 来源、`Topic`、`Version`、投递结果 | 端口授权、外层提交、有效期、清醒状态、是否落选 |
| 角色明明看见过，稍后却说做不了 | 旧 `Grounding` 与最新线路 | 窗口失效、换版、目标歧义、真实时间和可用资源 |
| 一直没有新决定 | `lc.dm.next` 的 `Mode / Cause / At` | 先核对待交接、在途工作、已搁置期限和是否需要复核，再看是否到了下一次机会 |
| 角色答复了，个人记事没有生效 | `desk.Prepared` 与原轮、原句 | 是否仅暂存、是否仍在解释、是否处于禁止编辑的阶段、消费原句的事务是否被拒绝 |
| 一句话被反复要求确认 | `meaning_request` 中的候选和当前 `Focus` | 同名、正文与做法不符、数量不明确、原提案过期。重复确认受限，不自动代答 |
| 计划迟迟没有推进 | `journal.Mode / Remaining / Done` | 是否暂停，是否确为首步，五项身份是否一致，原尝试是否成功 |
| 原进度无法接回 | `lc.dm.inspect` 与原操作键 | `FinishBy`、有效投入、最新会话版本、机会是否仍在、身体资源是否允许 |
| 对同一人的印象没有变化 | `desk.Person` 和本人 `opinions` | 是否确实注意到新依据、是否已评价、是否过了一天、本人是否选择保留判断 |
| 角色在一段时间后忘记了对话 | 工作记录、Memory、原文前缀分别核对 | 三套时间与容量独立。查看原文是否超字节、是否被接纳、是否已换成员或历史策略 |
| 结果不确定或宿主请求超时 | 已有的工作句柄和 `lc.dm.next` | 先核实工作是否提交、拒绝或取消，再判断能否重试。避免给一次购买另发一个新操作键 |

可用于反查的测试入口包括[注意竞争](../../tests/Avls.Life.Mind.Tests/AttentionCompetitionTests.cs)、[主观判断边界](../../tests/Avls.Life.Mind.Tests/SubjectiveBoundaryTests.cs)、[语义解释](../../tests/Avls.Life.Mind.Tests/SemanticTests.cs)、[原文历史](../../tests/Avls.Life.Mind.Tests/RoleJournalTests.cs)、[恢复进度](../../tests/Avls.Life.Mind.Tests/ReturnIntegrationTests.cs)、[多人隐私](../../tests/Avls.Life.Mind.Tests/CommunityPrivacyTests.cs)和[关系修订](../../tests/Avls.Life.Mind.Tests/SocietyOpinionTests.cs)。

## 14. 当前生产实现与历史实验

第十五阶段重新划分了 Mind 与模拟 AI 的职责。后续生活环境、经济、到岗、多人和社会交往沿用这一边界。理解当前系统时，从 [MindPlugin](../../src/Avls.Life.Mind/MindPlugin.cs)、[MindProfile](../../src/Avls.Life.Mind/Motivation.cs)、[MindSession](../../src/Avls.Life.Conductor/MindSession.cs) 及 [LifeAssembly.CreateMind](../../samples/Avls.MindLab/LifeAssembly.cs) 开始。

- **生产路径**保留生理与环境约束、需要竞争、情绪余波、有限注意、记忆、本人计划、实际结果、途中感知、可接回进度和私人印象。角色可以误判、改变主意、遗漏机会，或者没有明确长期目标。
- **历史路径**在 [MindLab/Archive](../../samples/Avls.MindLab/Archive) 中保留目标生成、收益打分、偏差归因、人格与价值整合等早期实验。样例依据历史配置和记录协议装配相应实现。某些传输记录仍有旧字段，不能据此推断今天的生产 Mind 在后台给行动排序或替角色生成价值观。
- **尚未保证的能力**包括任意数量并行长期目标、跨进程自动持续的个人记忆、永不出错的语义理解、社会关系必然长期稳定。现有程序能检查主观判断有没有允许的输入和对应的表态，不能证明一个人对世界的理解完全正确。

| 继续阅读 | 对应资料 |
|---|---|
| 心智边界与基础协议 | [职责划分](../architecture/mind_subjective.md) · [Mind 接口表](mind.md) · [个人记事与迁移](mind_subjective.md) |
| 语言模型与记忆 | [DM](mind_dm.md) · [Agent](mind_agent.md) · [提示与原始窗口](../architecture/mind_prompts.md) · [Memory](mind_memory.md) |
| 执行与世界 | [Activity](activity.md) · [参与](mind_participation.md) · [身体与世界](mind_habitat.md) · [经济](mind_economy.md) · [到岗](mind_roster.md) |
| 多人及实验 | [共同生活](mind_community.md) · [社会交往](mind_society.md) · [真实记录与限制](mind_society_report.md) |
