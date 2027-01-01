# DM 自然语言编排手册

新语义装配把两个数字之间的半角或全角冒号保留为原句的一部分。明确引号和真正分隔符后的正文仍不交给解释模型。使用 `LegacyBodySeparator` 可复现旧拆句方式。单人历史协议和第十六版[共同世界](mind_community.md)录制保留原行为。

## 1. 三层决定

```mermaid
flowchart LR
  MindSession -->|intend| DmPlugin
  MindSession -->|meaning_request / resolve| DmPlugin
  MindSession -->|只交付 MeaningInput| InterpretingAgent
  InterpretingAgent -->|复用有限分类协议| MeaningInterpreter
  InterpretingAgent -->|受限分类| MindSession
  DmPlugin -->|preview / take / current / begin_attempt / plan| MindPlugin
  DmPlugin -->|本地兼容| Language
  DmPlugin -->|SubmitActivity / ActivityHandoff| ActivityPlugin
  ActivityPlugin -->|claim| DmPlugin
  ActivityPlugin --> Provider
  DmPlugin -->|reflect| MindPlugin
```

角色选择想做的事。DM 决定这句话是否足以申请一个有明确目标的动作。Activity 判定是否能够开始以及实际分配。业务结果始终来自提供者。

## 2. 状态字典

|记录|约束|
|---|---|
|Route|固定来源、主题、机会类别到动作键的映射。semantic 为真时清空兼容别名。带正文的动作须单独声明。|
|Draft、MeaningRequest|等待解释时只保留角色登记的轮号和原文。对外部服务只传 Input。没有有效请求时返回零号。|
|MeaningInput|行动原话、正文存在位及最多 16 项可见短语和正文要求。工具通道可附一句有限的澄清语境。序号不能复用到下一轮。|
|Unclear、Previous|同一组选项下紧邻的未决意图头部，只保留未附显式正文的原话。两分钟或下一次决定后失效。|
|Meaning、OrderedPair|有限分类与单选序号。可另有有序序号或回想主题，两者互斥。语义回答不带目标和执行参数。|
|Reading|本轮一次解释，中间值不持久化。实际目标只来自 Grounding。|
|Accepted[]|最近十六个已消费轮号、去首尾空白的原文与已提交的解释。换内容冲突，淘汰不恢复机会。|
|Decision[]、Held|同时至多一个前台安排。另有搁置项时最多保留两份独立授权。每份引用由轮号生成，最多生效一日，受原依据更早端点限制。|
|Shelf、Reservation|至多保留一个明确暂停的原安排。记住原活动版本、会话及版本、业务进度和时限，恢复不重复领取授权。|
|Review|调度侧阶段、活动号、尝试键和动作。角色看不到此记录。|
|Direction|在同一根上判断应该等待、核对、交给 Mind 或停止。`Latest` 始终保留最近已提交的判定。|

## 3. 解析、提交和核对

### 独立语义服务

启用 `new DmPlugin(routes, semantic: true)` 后，DM 不再调用本地短语解析器。内置两项针对已经展示内容的明确应答。“确认这样做”只能用于仍在场的原建议，“放下这件事”只能用于当前提醒。它们不是业务意图词表。角色的其他表述使用以下流程。

1. actor 以 intend 提交自己的原话。在当前窗口存在时保留原句，不消费机会，不签发授权。再次发送同一句无副作用，换句会冲突。显式引号或冒号划出的正文由程序保留。先后出现的动作说明留在意图部分，不能借截断把多个要求变成单步。孤立引语有唯一可用的正文槽时只询问其用途。无法确定边界时请求澄清。
2. director 取 meaning_request。解释者只收到 MeaningInput，先输出恰好包含 kind 与 pick 的 JSON 对象。now 和 later 必须选择唯一一项。wait、recall、ambiguous、multiple、negative、conditional 和 unsupported 的 pick 必须为零。正文最大 512 字符。拒绝重复键、越界、错误类型、附加字段和截断。
3. 不含正文时，可能再核对一次。multiple 且至少存在两个不同的非正文选项，可以请求顺序。返回的 first、then 必须同时为零或为互异的有效一基序号。顺序不确定时保持 Compound。第十五版启用 `keepUnordered`，在原有补问后仍只有半对或两个相同的有效序号时，舍弃整对，不创建授权。越界、未知字段与结构错误仍拒绝。recall 且有候选时可以询问回想主题。结果只能给出 cue，零表示没有唯一线索，正数只能来自本轮。行动 pick 仍为零。两种核对都只传入第一次的原始数据，不能读取历史记忆。
4. director 通过 resolve 提交原轮号、原句和解释。DM 重新消费窗口，重建顺序，核对选项唯一性和正文要求。仅当 now 指向本人逐字说出的唯一非正文选项时，直接进入行动提交。自由改写、发言、延期和两件事的顺序均须下一轮本人核对。服务不能生成“确认”类型的解释。候选的任一依据在核对前变化都会使整个问题失效。
5. 确认延期只调用 Mind 的 plan。确认复合建议只提交首步，后项留在 Pending 里作为将来打算。首步真实完成后才由 Mind 提醒。后项仍需新观察、新决定和新尝试键。签发与结果核对使用下文共有的第 3 至 5 步。

每次尝试只处理一份角色原文，每个窗口至多一个受限活动。输入检查限 200 字符、16 个当前机会，选择与唯一性复核为有界线性扫描。解释错误不降级到旧别名。服务不可达时原句只保留在尚未过期的窗口内。`refine: false` 关闭顺序和回想主题判断。兼容版 `MeaningInterpreter` 最多请求两次。

### 工具通道的复核与权限

[InterpretingAgent](../../src/Avls.Life.Conductor/InterpretingAgent.cs) 实现 `IClarifyingInterpreter`。语义分类、工具核对、顺序和主动回想的文字均由独立的 [MeaningPrompts](../../src/Avls.Life.Dm/MeaningPrompts.cs) 注入。角色的原生思考与原始历史不进入解释请求。窗口的来源、版本、期限、选项及顺序全部吻合时，驱动可以额外提供紧邻的未决意图。解释者看不到人设、便签、计划、业务键和已划界的引语正文。未划界的自然语言仍属于原句。

先用 `check_reading` 提出初判，程序检查精确字段、类别、范围、同名和正文约束。歧义、复合、发言、同名、澄清和可能直接申请的行动保留一次 JSON 复核。其他情况采用初判继续正常的程序验证和本人核对。`reviewAll: true` 强制每次复核。顺序或回忆主题另起对话，错误形状或范围只许补正一次。共用 45 秒，最多四次请求。检查的结果不会赋予模型任何额外权限。

### 本地兼容及共用的执行路径

1. 只允许一行、去除首尾空白后 1 至 200 字符。识别完整肯定式，允许少量第一人称前缀或“先”以及收尾标点。逐项只比对本轮展示的短语和该线路的可信别名。相同短语命中多项则要求澄清。匹配数上界为 16 项机会及各自的别名数。
2. 对需要引语的动作允许闭合中文引号或明确的冒号，最多 96 字符。正文使用 JSON 序列化为固定 text 字段。没有动词、引号未闭合、普通动作后附加内容、否定和复合句都不产生可执行步骤。当前只覆盖明确表达，开放式同义句可能无法识别。
3. 先按原轮原文去重，再通过 Mind 消费一次窗口。等待、回想和澄清只改变认知。物理行动由受信表构造一个 1.0 版步骤，target 绑定冻结目标，禁止模型提供操作键、能力名、费用、版本或步骤。未接纳时撤销授权，反馈没有开始。
4. Activity 在执行根调用 claim。DM 复核版本、时效、清醒与同一机会，再以原尝试键占用唯一次数。根失败占用随之回滚。业务失败属于已发生的尝试，保留业务方实际成本。
5. 核对时检查所属活动、步骤、动作和原键。只有明确关闭并取得 Done 或 Completed 才写完成反馈。无资源且尚未开始时撤回，避免占住唯一位置。已开始的持续会话等待实际结算。未确认时禁止换键补发。

`next` 与上述核对共享 `Assess`。被预留的正键不证明已发生真实尝试。主动参与在等待资源期间仍受决定到期与原依据寿命的较早端点约束，先处理该时刻已经到期的实际工作。被动过程一旦 `Accepted`，后续只认原键的真实结果。状态没有变化的在办安排不反复提交空核对。需要人工处理时保留原关联。

当角色添加修饰语，DM 只在起始字符相同、完整短语按顺序出现、可见候选唯一时向 Mind 提出一个问题。附带正文的做法不适用。简短的否定、条件、并列等过滤只用于减少误问。提出问题时没有决定和活动号。Mind 复核下一轮仍展示同一版本、目标及短语，才允许角色主动说“确认这样做”。更换目标、撤回、超时、先做别的事或出现歧义均失效。候选本身不写入记忆。

## 4. 公开能力和结果处理

|入口或阶段|调用者与处理|
|---|---|
|`was_accepted(turn,text) → bool`|director 只读核对最近十六次消费日志中的轮号和原句，供历史接纳使用。返回真不表示已执行。|
|`observe_action() → ActionObservation`|director 在预测到点后执行。再次核对原会话与当前分配，最多提交一次途中感知。|
|`next() → Direction`|director 只读。优先在办交接，其次待交原话，空闲时向 Mind 预测下次机会。|
|`prepare() → bool`、`reconcile() → Review`|director 先核对在办安排并清理失效原话，前者在可继续时还会请求 Mind 开窗。|
|`inspect() → Review`|director 只读最近判定，不触发执行。|
|`intend(turn, text)`|actor 唯一可执行入口。已确认原文幂等；冲突、失效、空白或超长采用可消费拒绝。提交确认不证明实际完成。|
|`meaning_request() → MeaningRequest`|director 只读。窗口撤回、到期或失能后不再交付旧请求。|
|`resolve(turn, text, meaning)`|director 提交。原解释重放幂等，换句、换分类、越界、过期均拒绝并回滚。|
|Interpreting、Stale|等待服务解释。窗口失效时下一次 prepare 或 reconcile 放弃旧原句，禁止将结果挪到新轮次。|
|Negative、Conditional|本人没有决定执行这件事，不签发活动。|
|Deferred、Released、PlanLimit|本人确认延期、放下当前提醒或没有空闲记忆位置，不提交业务步骤。|
|`claim(decisionRef, operationKey) → bool`|只有 Activity 可占用，原键重入不再次扣次数。|
|Wait、Recall|等待新刺激或回顾间隔；主动回想只请求历史文字。|
|Ambiguous、Clarify、Compound|保留有效焦点重新表达，强刺激仍可打断。|
|Proposed|只提出一个待澄清的问题。未经下一轮明确确认不执行。|
|Unsupported、NotAdmitted|无法解释或排期未接纳。以自然语言说明没有做成，重新选择。|
|Admitted、Waiting、Running、Accepted|分别表示已排入、等待、持续会话、被动受理。都不能从中推断完成。|
|Blocked、Interrupted、Declined|启动被阻、执行未完成或提供者要求重选。释放可关闭的安排。|
|Unconfirmed、OperatorReview|保留在办关系给原键核对或人工检查。未提供强制跳过未知结果的入口。|
|Completed|本轮同一尝试已得到真实完成证明。|

## 5. 隔离审查

[MeaningInterpreter](../../src/Avls.Life.Dm/MeaningInterpreter.cs) 是独立纯文字服务适配器，只接受外部注入的传输委托。[SemanticFlow](../../src/Avls.Life.Dm/SemanticFlow.cs) 在事务内执行确定性绑定。两个路径不共享模型历史，业务程序集不参与自然语言识别。

[Language](../../src/Avls.Life.Dm/Language.cs) 只识别文字。[DmPlugin](../../src/Avls.Life.Dm/DmPlugin.cs) 不引用具体业务程序集，调用目标均为固定的 Mind 和 Activity 能力。[Outcomes](../../src/Avls.Life.Dm/Outcomes.cs) 只根据受限交接解释阶段，不把原始业务回执透传。新接入方须遵守 [Activity 约束](activity.md)，尤其不能把任意用户文本作为处理器路径。

## 6. 最小声明

```csharp
var mapping = new Avls.Life.Dm.Route("reader", "notice", "open", "read_note", []);
var dm = new Avls.Life.Dm.DmPlugin([mapping], semantic: true);
var reader = new Avls.Life.Dm.MeaningInterpreter((_, _, _) =>
    Task.FromResult("""{"kind":"now","pick":1}"""));
var result = await reader.InterpretAsync(new("我想瞧瞧便条", false, [new("查看便条", false)]), default);
if (result.Pick != 1) throw new InvalidOperationException();
```

对应感知端口须允许 open，提供者在当前机会给出短语和目标。Activity 声明保护字段 target。若带正文，增加固定 text 字段并启用 QuotedText。DM 只生成这个受限形状。

## 7. 验证矩阵

|要求|实际测试|
|---|---|
|D1 整句与歧义|AgentTests.NoSubstringFallback、AmbiguityAndVigilance、LifeTests.LiveLanguageRegression|
|D2 接纳与执行分离、重放冲突|BoundaryTests.AdmissionIsNotAnEffect、BoundedReplayAndStrongDistraction|
|D2 排队后目标换版、澄清时效与撤回|BoundaryTests.ChangedAfterAdmissionBeforeClaim、ClarificationIsNotAuthority|
|D3 拒绝、未知及资源闭锁|BoundaryTests.RejectionAndUnknown、LifeTests.BlockedStartDoesNotTrapTheOnlyDecision|
|持续和被动反馈|LifeTests.EditDuringReading、LocationHasOneOwner、InterruptedStudyCannotGrantSkill|
|分类、原句、失效与最小投影|SemanticTests.ClosedProtocol、IsolatedReadback、WrongAdviceIsNotAuthority、LateMeaning|
|重复解释与正文归属|SemanticTests.RequestIsBoundAndSingleUse、OnlyTheSpeakerOwnsQuotedWords|
|顺序、原键与未来打算|SequenceTests.RecordedOrderNeedsASecondDecision、FirstOutcomeGatesTheReminder、InvalidOrderFailsClosed|
|主题序号与行动权隔离|RecallTests.InvalidRecallIsNotASelection、RecallCannotMakeAnAction|
|未决语境与工具复核边界|AgentBoundaryTests.DmContextIsOneQuestion、BoundedCorrection、AgentReviewTests.ReviewFollowsScope|
|实测记录双策略对照|AgentReviewTests.CompareRealPrimaryReadings、[自动核验](../../tools/verify_agent.py)|

## 8. 演进

第十一阶段的[多项未完事务](mind_portfolio.md)在每次接回时核对 `Focus.Returns` 中的唯一原对象。核对每份保留的时限，异常优先，证据不明时要求复核。`ActionChoice.DiscardFor` 只允许放弃当轮可见、可区分、未在询问确认的一项。旧版单项继续使用 `Focus.Resumable`。

第十阶段增加[暂时离开和接回原进度](mind_resumption.md)。`prepare`、`reconcile` 在收尾时允许整根拒绝。先检查搁置窗口，确认实际原键后再核对前台。原进度失效时，即使下轮还会看见同名同版的做法，也要使关联的语义提问失效。

第九阶段在一次真实尝试中允许多次[复核表态](mind_interruption.md)。`Continued` 保留原键，下一次交接复核恢复运行判定。`Stopped` 必须已取得 `Interrupted / Voluntary`。委托失效或提供者超时的 `Interrupted` 保留独立语义。表态轮不能绑定新的业务意图，必须在释放位置后使用新窗口。`lc.dm.intend` 的可消费拒绝允许原表态被拒绝后重新判断。

第八阶段在 Activity 实际占用决定时经 `lc.mind.begin_attempt` 登记尝试。`PersonalResult.OperationKey` 绑定原交接，未开始的安排使用零。DM 仍只核对机会与真实成败。计量来源由业务方负责，收益解释和个人达标由 [Mind](mind_value.md) 负责。语义候选没有增加尝试键、结算权限或业务别名。

第七阶段给 `PersonalResult` 增加 `Attempted`。仅有 Activity 预留键不能证明已尝试。DM 核对决定占用和原键交接，未开始时仍可说明受阻，不能强化习惯或惩罚预期。见[目标与学习](mind_purpose.md)。

2026-12-29 第五阶段增加 [Direction](../../src/Avls.Life.Dm/Direction.cs)，配合[自主运行](mind_life_loop.md)。没有扩展业务词表、模型权限或同时可保留的安排数。

2026-12-29 第三阶段默认启用独立工具解释和按风险复核。原有 `IMeaningInterpreter` 仍只获得当轮资料。可选 `IClarifyingInterpreter` 明确声明支持上一轮的受限语境。

2026-12-29 第二阶段在线使用独立语义协议，保留本地兼容选项。无针对既有样本扩充的业务词表。后续替换模型时实现 IMeaningInterpreter，保留原轮、有限输出、程序授权和核对流程。

2026-12-29 初版。第一轮真实模型暴露独立“先”前缀不匹配，第二轮暴露冒号回复与无动词正文。两者均保留为回归输入。首版不支持任意参数规划、多步骤授权和并发在办安排。
