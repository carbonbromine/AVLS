# Mind 开发手册

首次接入请先读 [Mind 详细说明](mind_guide.md)，了解一个决定从主观感知到实际交付的全过程。本页提供接口和不变量速查。

当前默认自主运行使用[角色自主判断与程序约束](mind_subjective.md)。历史评分机制只在 MindLab 旧协议中装配。

## 1. 所有权与调用方向

Mind 负责角色此刻能知道什么、还能注意到哪些线索以及什么时候应该重新判断。它只依赖 Framework 和编译期生成器，不引用 DM、Activity、模型或具体业务程序集。各插件只提交自己的可见投影。模拟 AI 自行判断和表态，DM、Activity 和业务提供者分别负责解释、编排和结算。

```mermaid
flowchart LR
  Provider -->|Convey| MindPlugin
  BodyPlugin -->|attention_span| MindPlugin
  DmPlugin -->|open / take / reflect / plan| MindPlugin
  DmPlugin -->|preview / current / begin_attempt| MindPlugin
  MindPlugin -->|提醒或清除| Aim
  MindPlugin -->|associate| MemoryPlugin
  MindSession -->|observe / desk / stage_note| MindPlugin
  MindSession -->|分区主观视野| PlanningCharacter
  MindPlugin -->|消费表态与核对成败| Board
```

## 2. 数据与不变量

|记录|写入权与限制|
|---|---|
|SensePort|受信装配方设置来源、主题、显著度上限、机会白名单、感受授权、独立时长授权和可选量纲。每人至少 1 条。普通线路最多 32 条，个人线路最多 7 条，分别计数。|
|MindProfile、MindDynamics|可选的个人倾向与受信侧诊断。最多八项需要、六十四项关联。感受取决于实际注意和个人反馈。详见[个人倾向手册](mind_motivation.md)。|
|Impression、Possibility|业务方给出单行感受、版本和最多四项做法。感受最多 160 个 UTF-16 代码单元，做法最多 40，目标最长 48 位。|
|VisibleMeasure、PersonalChange|已知现值由提供者报告。带贡献归属的变化要核对原尝试键、目标、旧值和投入。当前生产路径不生成收益评分。|
|QuantityInput|可见做法要求的数值单位、精度与上限。DM 和提供者各自校验，不能靠聊天内容猜金额。|
|PersonCue、PersonalJudgment、Opinion|受信来源提供本人可见的人物依据。本人可在普通窗口提交独立的信任、亲近方向和看法。|
|Trace、Lane|Mind 独占的逐主题状态，保存有效端点、初次接收、最近进入焦点的时刻及当前版本。撤回也保留水位。|
|Attention、Window|一个有效窗口，宽度 0 到 4。记录选中线路、冻结叙述、一次性选择依据和当前反馈。宽度为零时不打开观察。消费时更新自主决定下界 ReadyAt 和主动回顾时间 Revisit。|
|MindRhythm、Awakening|正的思考间隔和主动回顾间隔，默认两秒与五分钟。预测只含原因和可空的绝对逻辑刻度。|
|Observation、Focus|适配器用轮号和 Verifying 区分自由决定与核对，角色只看文字。Focus 只由 DM 消费，附来源、版本、机会和有效端点。Confirmation 和 Follow 都必须真实在场并可唯一辨认。|
|Suggestion、Question|本人原话、可选正文、待核对的前项、可选的后续打算或延期。待答问题不进入历史。|
|Experience、ResultCue、RecallSubject|已注意的片段。自身结果可以保留原主题、当时的短语和是否完成。主动回想可以限定这一条检索线索。没有目标标识、权限或可执行参数。|
|Aim|最多四件事，保留创建轮号、来源、主题、对象身份、类别、文字、创建时间、到期点和提示间隔。只供 Mind 自己做同一性比较。|
|MindDesk、Narrative|冻结的文字分区和工作记忆。只有受信驱动可取。模型收不到轮号和已暂存的定稿。|
|ThoughtNote、Pencil|待提交的个人提醒和编辑请求，只随原窗口的同一句话生效，随撤窗消失。|
|Board、Entry、Project|八条工作记录与一个任务。最近三条直接展示，其余五条按需读取。没有业务执行或写入 Memory 的能力。|
|PersonalJournal、PersonalOutlook|个人记事只报告已消费的意愿与已核对进度。自述可替换、撤回，附上当时可见的上一次实际尝试反馈。|

## 3. 感知如何变为一次决策

1. 送达使用直接调用者和主题选择槽。正版本必须递增。撤回采用空文字、零显著度、零寿命、空做法。普通寿命最大七日。只有声明 `UntilReplaced` 的线路能使用 `Perception.UntilChanged`，其所有者须在事实改变的同根更新或撤回。失效后不会自动恢复。
2. 打开窗口时只读取仍有效的槽。基础策略依次考虑首次呈现的强刺激（至少 85）、澄清时仍有效的原焦点、尚未呈现的线索、显著度加等待分、来源和主题的序号。基础等待分每整逻辑分钟加三。启用个人倾向时按[动机与注意架构](../architecture/mind_motivation.md)比较同时竞争的需要、任务、感受和过往经历。注意宽度限制进入焦点的数量，落选主题会保留至撤回、换版或过期。
3. 只把选中经历与反馈交给记忆。自我认识、当前体验、刚才的反馈、带时间标记的回忆和此刻做法分别叙述。没有把模型生成的猜想存回感知。进入注意表示窗口已形成，无法证明远端模型读完了它。
4. 窗口有效至两分钟或最早线索到期，以先到者为准。焦点任一线路更新、新到强刺激、宽度改变均同步撤窗。普通无关更新不会打断推理。观察不写状态，重复开窗复用原轮号。消费后按 `MindRhythm.RevisitAfter` 安排主动回顾，新的输入或到期打算可以更早引起注意。
5. 消费与 DM 提交同根。实际尝试前只认原机会，不能借新版本替换原目标。所有时间使用模拟刻度。一次排序为 O(n log n)，空间 O(n) 加有界记忆。内核串行化根写入，网络调用期间没有开放的插件帧。

### 跨日观察和未来打算

感知持续可见一天后用最初送达时间注明年龄。离开一小时以上才看到上次反馈时，使用反馈产生时的年龄。回忆保留来源与变化提示。重复观察同一证据不会赋予它新的接收时刻。

明确推迟并再次确认，或一项允许重试的行动实际未能完成，都会留下半小时以后可提醒的打算。带正文的行动从不自动存入打算。第一件事确实完成时，经本人核对的后续意愿可立即提醒。每次最多呈现一项，当前有对应机会者优先，之后比较提醒到期时间和创建轮号。收到新问题时先核对原意，不同时呈现另一项打算。主动回想可以提前看到一项，不能延长寿命。

只有成功消费这次窗口才推迟下一次提醒。到期首次提醒后间隔六小时，以后间隔一天，创建十四天时失效。清醒宽度为零时不提示。四个位置已满时新的明确延期返回 PlanLimit。同一对象重新明确延期可以更新时间。只有确认完成同一来源、主题、类别、对象和原短语的事情，或本人明确放下当前提示，才会提前清除它。提醒不产生新机会。没有在场做法时仍可记起曾经的愿望。

### 角色模板与原始消息

`MindPlugin` 的 `prompts` 参数可在装配时替换 [MindPrompts](../../src/Avls.Life.Mind/MindPrompts.cs)。同一个应用的模板固定。`director` 查询静态配置，角色只能读取经过筛选的观察。一般消息、来信和模型文本都不能决定模板或工具权限。

角色的原始对话保留在受信驱动的有界窗口里。模型得到的旧引语、旧序号、备忘建议只能作为当时的主观材料。即使清空全部原文，下面的工作记录、进度和结果校验仍独立成立。详见[模板与历史](../architecture/mind_prompts.md)。

### 工作记忆与长期任务

`desk` 和 `observe` 使用同一窗口。前者按类型取出各段，后者保留原始连续叙述。工作记录以本人的已提交决定为单位，包含短提醒和已经得到的真实反馈。显式引语在流水中用概述替代。六个逻辑小时后不再提供，窗口终点也受最早失效的工作记录和计划约束。重复读取不刷新年龄。原句到期后，重述工具和便签限制同时解除，旧的含糊表态不会阻止新的普通决定。

`stage_note` 只接受本轮可见原短语，最多六步。暂存后仍无决策权。DM 调用 `take` 时同根接纳原句匹配的便签，解释建议被拒绝时回滚。任务只跟踪首步。已核对结果的来源、主题、类别、对象及原短语全部匹配，且任务未暂停、结果成功时，前进一步。重新编排保留已完成数。最近一次成功推进或主动编辑十四个逻辑日后到期，`keep` 不延长。计划和挂念相互独立。详细转换见 [Agent 架构](../architecture/mind_agent.md)。

## 4. 接口与失败语义

|入口|允许方|结果|
|---|---|---|
|`lc.mind.prompts() → MindPrompts`|director|只读静态角色模板。不会打开窗口或消费工作记录。|
|`lc.mind.opinions() → Opinion[]`|director|仅当装配个人线路时授权。查询本人有依据的印象及按模拟时间淡化后的倾向。|
|`lc.mind.dynamics() → MindDynamics`|director|核对当前需要与情绪投影、最近一次开窗及其入选依据，不产生新体验。|
|`lc.mind.journal() → PersonalJournal`|director|核对已消费的便签、本人目标、剩余步骤、已核实完成数和最近一条可修订自述。无编辑不能凭空生成目标。|
|`wake() → Awakening`|DM|按 `max(Now, ReadyAt)` 检查届时仍有效的动因。可复用的有效窗口即时返回。没有预测时刻时等待环境下一次变化。|
|`lc.mind.notice(item) → bool`|注册提供者|非法、乱序或越主题返回 false，无改变。`Convey` 把失败升为提供者集成错误，整根不发布。|
|`attention_span(width)`|唯一的清醒门控提供者|越界抛出参数异常。关闭时保留主题，撤销观察。|
|`open() → bool`|DM|有动因且清醒才开窗。记忆故障沿同一根回滚。|
|`observe() → Observation`|actor|不可观察时轮号零、文字为空。没有内部证据表。|
|`desk() → MindDesk`|director|按开窗时刻返回各段。同窗已暂存的原句只供恢复流程使用。|
|`stage_note(turn, text, note)`|director|同轮同文同提议可重复。无有效窗口、正在核对、步骤不在视野或编辑不合法则拒绝。|
|`take(turn, text) → Focus`|DM|消费旧轮、过期或已收回窗口时拒绝。传入本人的原话，仅接纳与之匹配的暂存便签。|
|`begin_attempt(item, operationKey) → bool`|DM|在实际占用时复核原机会并登记个人变动的归属。只有原尝试经核对后的终态才可影响进度。|
|`watch`、`attend`、`respond`|DM|预测何时观察、消费一次注意、接收本人对原参与的回答。观察不替本人选择。|
|`room`、`retained`、`resume`、`lose_pause`|DM|核对容量、已保留的进度、实际接回或失去的原尝试。任何变更均须和 Activity 同步。|
|`current(item) → bool`|DM|只检查原线路的版本、真实端点及原选择。|
|`preview() → Preview`|DM|只读有效原轮和 Focus。零号没有有效机会。外部角色无此权限。|
|`reflect(text, recall, clarify, candidate, result, subject)`|DM|普通反馈、核对问题和真实结果各自有来源。问题保留至紧邻一轮，最长两分钟且不能晚于任一候选失效。回想主题还要能在刚刚消费的注意线路中找到。|
|`plan(item, reminder) → bool`|DM|已确认的延期与释放互斥。容量不足或没有对应打算时返回 false。没有已消费窗口的写入为集成错误。|

## 5. 依赖审查

[ProspectiveMemory.cs](../../src/Avls.Life.Mind/ProspectiveMemory.cs) 仅操作认知状态。没有调度、访问提供者或执行待办的能力。与长期印象的区别见[长期认知架构](../architecture/mind_semantics.md)。

[Contracts.cs](../../src/Avls.Life.Mind/Contracts.cs) 提供正向投影 SDK。[MindPlugin.cs](../../src/Avls.Life.Mind/MindPlugin.cs) 使用调用帧身份和显式授权。[Attention.cs](../../src/Avls.Life.Mind/Attention.cs) 负责选取和文字组织。业务插件是受信代码，系统无法仅凭自然语言判断发布者是否说真话。敏感信息必须先在所有者处筛选，IM 的未读正文隔离有单独反例。

## 6. 最小接入

以下声明构造一个只传感受的实例。运行时由 [LifeAssembly](../../samples/Avls.MindLab/LifeAssembly.cs) 展示完整的提供者、角色、DM 与记忆装配。

```csharp
var perception = new Avls.Life.Mind.MindPlugin(
    [new("sensor", "sound", 70, [])], "sensor", "我在留意周围的声音。");
var fact = new Avls.Life.Mind.Impression("sound", 1, "我听到一阵响声。", 60,
    TimeSpan.TicksPerMinute, []);
if (fact.Options.Length != 0) throw new InvalidOperationException();
```

在提供方的 Configure 调用 `builder.RequireMind()`，随后在事实提交帧用 `ctx.Convey(fact)` 送达。注册来源才有权调用，声明依赖不会授予权限。

## 7. 验证矩阵

|要求|实际测试|
|---|---|
|M1 来源、上限、回滚、时效|BoundaryTests.GrantsAndProvenance、RollbackAndExpiry|
|M2 主题共存、强刺激、局部换版、撤回|BoundaryTests.LocalSupersessionAndWithdrawal|
|M3 宽度、顺序、长期离线|AgentTests.AmbiguityAndVigilance、LifeTests.EightDaysWithoutDecisions|
|M4 澄清保持对象，记忆不授权|LifeTests.LiveLanguageRegression、BoundaryTests.MemoryCannotAuthorize|
|M4 待确认问题不进入记忆，换版、过期或失去焦点时不再展示|BoundaryTests.ClarificationIsNotAuthority、LifeTests.QualifiedExpressionNeedsAnotherDecision|
|提醒、失能、改主意、同名对象及容量|LongHorizonTests.ReminderWakesButCannotResurrectAnAction、CompletionMustMatchAim、AimLimitDoesNotSilentlyOverwrite|
|跨日时效、迟到反馈|LongHorizonTests.OldCuesStayDatedUntilReplaced、FeedbackAfterAbsenceIsDated|
|先后关系只在首项完成后形成提醒|SequenceTests.FirstOutcomeGatesTheReminder、WithdrawalOfLaterStep|
|回忆主题只影响本轮，不会重新得到行动权限|RecallTests.RecallCannotMakeAnAction、RecordedRecallUsesTheSameHistory|
|工作记录的来源、寿命和事务性|WorkingMemoryTests.AtomicUntilAccepted、NoteNeedsTheSameSentence、LimitedByTimeAndCount|
|对象绑定、进度和有界恢复|WorkingMemoryTests.ProgressRequiresSameTarget、FailedAttemptKeepsTask、BoundedContextAcrossNinetySixTurns|

## 8. 演进

第二十阶段加入 7 条可选个人线路、人物证据、私人印象和数值输入。完整运行方式见[社会机制手册](mind_society.md)。

当前版增加 `MindProfile.During`、`lc.mind.journal` 与 `ThoughtNote.Outlook`。长期看法必须绑定先前可见的实际尝试结果。它只影响本人日后拿到的材料。新配置不再接收旧规划、估值、反思或人格参数。

以下第七至十四阶段的接口属于 [MindLab 历史装配](../../samples/Avls.MindLab/Archive)。原 `MindProfile` 在那里对应 `RecordedProfile`，不属于当前生产接口。

第十二阶段增加 [ReflectionPolicy](mind_reflection.md)。用 `lc.mind.reflection` 分开查看上一轮采用的判断、前台原预测和事后凭据。该只读核验能力只授予受信驱动。

第十一阶段增加 [PortfolioPolicy](mind_portfolio.md)。用 `lc.mind.portfolio` 区分保留、想起、实际看见和排入建议的范围。只有受信驱动可以核对排名以及暂时无法想起的事项。

第十阶段为 `Engagement.Resumption` 提供[未完事项的管理](mind_resumption.md)。`lc.mind.resumption` 供受信驱动核对原决定、投入、提醒和结果，角色只得到本次可以理解的叙述。

第九阶段可通过 `MindProfile.Engagement` 开启[途中感知与重规划](mind_interruption.md)。`watch` 预测，`attend` 消费一次真实注意，`respond` 绑定本人表态，三者由 DM 根据原尝试调用。可信驱动可查询 `replanning`。普通行动窗口和受限表态窗口不能互换。

第八阶段增加可选的 `MindProfile.Criteria` 与 `SensePort.Metric`。提供者可以报告同一量纲的预计变化、本人可见现值与原键实测变化。Mind 在真实开窗时核对达标、计算收益并修正估计。详见[计量开发手册](mind_value.md)。

2026-12-29 第七阶段在 `MindProfile.Planning` 开启时增加目标形成、经验学习、情境习惯、到期复盘和 `lc.mind.purpose`。详见[长期规划开发手册](mind_purpose.md)。

2026-12-29 第六阶段扩展了可选的 `profile`、端口的 `AllowsTone` 与投影的 `Tone`。具体接入见[动机、情感与注意开发手册](mind_motivation.md)。

2026-12-29 第五阶段将预测与开窗共用的判断放入 [Awakening.cs](../../src/Avls.Life.Mind/Awakening.cs)。构造器新增可选的 `rhythm`，手动开窗仍由受信调用方控制。见[自主运行手册](mind_life_loop.md)。

2026-12-29 第三阶段加入 [WorkingMemory](../../src/Avls.Life.Mind/WorkingMemory.cs)，扩展 `take` 原句参数。Mind、DM 和驱动需要同步构建，actor 仍只有观察与向 DM 提交一句话的权限。

2026-12-29 第二阶段扩展 Observation、Focus、Experience 及 reflect 契约。装配时需同步编译 Mind、Memory、DM 和驱动，旧本地档案可通过兼容入口按原话重演。新增提示规则不会让旧打算自动生效。

2026-12-29 首版。保留 DailyMind 的原型装配，正式实现单独安装。实测暴露澄清对象丢失，增加有限焦点保持。八日离线检查区分长期持续可见的来源和限时观察。后续多角色须分别隔离来源、记忆、活动和发起身份。
