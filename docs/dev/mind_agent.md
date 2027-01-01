# LLM Agent 与 MindSession 接入手册

[架构设计](../architecture/mind_agent.md) · [离开六天后的实际提示](../evidence/mind/agent/turn-11.txt) · [原文窗口设计](../architecture/mind_prompts.md) · [DeepSeek 同输入对照](mind_history_report.md)

[多居民运行](mind_community.md)按成员隔离角色历史、在途工作和请求额度。同刻推理可以并发，发布原话和解释各自按确定顺序进行。Mind 可注入 `WithChoiceRepair` 让规划者在本窗口修正一次越界序号。Agent 核心未增加场景模板。

## 1. 模块职责

```mermaid
flowchart LR
  M[Mind 的模板和窗口] -->|观察和分区| S[MindSession]
  S -->|核对上一轮回执| H[有界的私有原文]
  H -->|同一主体的完整对话前缀| A
  S -->|RoleView| A[PlanningCharacter]
  A --> R[角色的 ToolDialog]
  R --> P[独立模型连接]
  A -->|便签和原句| S
  S -->|只暂存便签| M
  S -->|actor 的一句话| D[DmPlugin]
  D -->|待解释的投影| S
  S -->|MeaningInput| I[InterpretingAgent]
  I --> T[解释方的 ToolDialog]
  T --> Q[独立模型连接]
  I -->|有限分类| S
  S -->|director 提交解释| D
  D -->|消费与反馈| M
  D --> X[Activity]
```

角色整理计划并决定眼下的一件事。DM 独立解释这句话。两边通过同一套有限工具协议分步作答，在不同实例里组织各自的资料。`Avls.Life.Agent` 没有项目引用、第三方包、框架句柄或世界读权。`Avls.Life.Conductor` 负责调用服务、限流、校验轮次和提交。

## 2. 接口与数据

|类型|责任和限制|
|---|---|
|[MindPrompts](../../src/Avls.Life.Mind/MindPrompts.cs) 与 [MeaningPrompts](../../src/Avls.Life.Dm/MeaningPrompts.cs)|角色模板由本人 Mind 注入。解释模板由独立语义通道注入。|
|[PromptTemplate](../../src/Avls.Life.Agent/PromptTemplate.cs)|受信模板中可有 `{{name}}`。单次渲染，未提供字段、非法名称、过长或未闭合时拒绝。|
|`PromptHistory`、`PromptTurn`、`PromptPrefix`|按调用者确认的完整轮次维护有界历史，只追加本轮新增消息。供本轮使用的快照保持不变。|
|`IAgentModel`|一次 `RespondAsync` 完成一次模型请求。模型实现不得自行执行工具或循环。|
|`AgentPrompt.ExportMessages()`|供其他模型适配器显式取出有序消息数组，含历史与本轮配对结果。开启思考时含私有原文，禁止记入诊断或跨主体转交。|
|`AgentPrompt`、`AgentTool`|稳定说明、本次资料、显式工具表、已确认前缀 `Prior`、当前工具往返 `History`、阶段选择和 JSON 要求。每次提供独立数组副本。|
|`AgentReply`、`ToolCall`、`ToolExchange`|一条最终正文或一批函数请求。原始函数标识只用于协议配对，不能授权业务操作。|
|`PlanningCharacter`、`IPlanningCharacter`|接收 `RoleView`，返回 `RoleDecision`。原话和个人提议分开。|
|`RoleView`|各段文字、可见做法、较早记录、任务阶段及可选澄清。阶段和较早记录不直接拼进资料。|
|`AgendaEdit`|`Memo / Edit / Goal / Steps`。工具序号随即换回原短语。无行动命令、进度或完成字段。|
|`InterpretingAgent`|独立的 `IClarifyingInterpreter`。仅接收 `MeaningInput`，与 DM 插件共用有限分类协议。|
|`ServiceUsage`|按请求累加成功响应、总量、输入、输出、命中、未命中和完整明细次数。|
|`MindSession`、`Cycle`|一个应用长期持有一个会话。`Experience` 是原始观察，完整分区提示可从工具档案重建。|
|`Character`、`ILanguageModel`|保留无工具的旧角色，普通决定起草与核对各一次。`IReviewingCharacter` 支持单次确认。|

## 3. 一次决定如何展开

1. `ThinkAsync` 先检查上次工作的终态，再请 DM 准备本次观察。有正在运行的决定时复用同一任务。没有思考动因时返回 `Idle`，不请求服务。
2. 角色从当前 `MindDesk` 得到分区。`lc.mind.prompts` 提供受信配置，`PlanningCharacter.Compose` 按默认布局组织人设、长期任务、最近表态、个人提醒、记忆、挂念、感受、反馈、可见做法。本人核对和重新表态由窗口字段选择，不能靠消息文字切换。
3. 普通决定通过 `arrange` 暂拟计划。可以先用 `read_earlier` 取阅较早记录。对话最多两次工具请求，实际结果按原顺序附加。定稿和核对只接收正文。声明过的工具也不能在这个阶段执行。需要重新表达时用一次 `express` 分开行动和要说的原话。
4. 受信驱动把便签暂存在原窗口，随后 actor 提交原句。DM 需要语义建议时，驱动只转交独立的文字投影。`check_reading` 初判后执行结构核对，必要时请求语义复核。顺序或回想主题另起对话，至多再补正一次。
5. DM 在原轮次内复核并消费原句，同时由 Mind 接纳同文便签。本人改写、延期、发言和有序安排均需再次核对。只有真实完成首步才推进进度。显式单轮调用方另行推进逻辑时间并调用 `ReconcileAsync`，`RunUntilAsync` 则在实际边界按需核对。
6. `ToolDialog.Seal` 只冻结本轮消息。下一次确实要请求角色时，`lc.dm.was_accepted` 核对原窗口与原句，确认成功才加入私有历史。没有轮号、权限或进度从旧消息中恢复。
7. 解释失败时，原句在未过期的窗口中保留。再次思考优先处理原请求。预算不足时保留原 `WorkRef`，先核对是否已经提交。不能根据历史缺口推测成功。已暂存的定稿可由 `Prepared` 恢复。

## 4. 限额、取消和失败

|边界|默认值或处理方式|
|---|---|
|跨轮原文|`HistoryBudget` 默认 16 轮、49,152 字节、6 个模拟小时。轮数和字节任一超限时成批回落到约一半，最少保留装得下的最新一轮。单轮超限时清空过往前缀。|
|模型请求|说明 2,400 字符，资料 6,500 字符，每批最多两个函数、最多四种工具。函数参数上限 2,048 字符，单个本地结果上限 2,400 字符。|
|角色|共享 75 秒。普通决定 2 至 3 次请求，核对或重新表态 1 次。最终表态单行且至多 200 字符。|
|DM|共享 45 秒。无语义请求时为零，否则 1 至 4 次。初判、可选复核、独立细分、可选格式补正各最多一次。|
|单个 HTTP 请求|最长 45 秒，最终请求上限 384 KiB，响应上限 64 KiB。非思考模式工具调用最多输出 384 token，正文最多 192 token。原生思考模式单次最多输出 3,072 token。|
|调度|同一应用的角色每逻辑时刻至多八次尝试，每窗口最多两次，每服务分钟最多二十四次。显式思考和自主运行共享计数，重建会话不清零。一个决定可以包含多次模型请求。网络时间不推进模拟。|
|`Limited / Unsettled / Stale`|额度不足或有迟到服务、原工作未结束、观察已失效。先检查原工作和时钟，不能在新窗口补交旧回答。|
|`InvalidReply / InvalidMeaning`|角色或解释回复不合协议。无默认选择，不退回词表。缺解释服务时返回 `MissingInterpreter`。|
|`Network / HTTP-… / Cancelled`|传输失败、HTTP 状态或取消。解释通道对应 `MeaningNetwork / MeaningHTTP-… / MeaningCancelled`。|
|`Committed`|相关提交已生效。实际结果看 `Review` 与业务记录，不能只根据此值增加进度。|

取消某个等待者只结束该等待者。`DisposeAsync` 先阻止新调用，在锁外取消服务并等待正在提交的工作。服务忽略取消时迟到内容不能补交。客户端由装配者释放。工作记录、调用批次和服务限流队列都有上界。

## 5. 模型连接与缓存

[DeepSeekModel](../../src/Avls.Life.Agent/DeepSeekModel.cs) 使用固定官方 HTTPS 端点，禁用重定向和 Cookie。两个通道各有一个独立实例。样例从进程级 `DEEPSEEK_API_KEY` 获取密钥，使用 `deepseek-flash` 非流式请求。默认不请求原生思考。`--thinking` 在角色通道开启低强度思考，按[思考模式协议](https://api-docs.deepseek.com/zh-cn/guides/thinking_mode/)返回原始续接字段。空串保留，缺失或超限则拒收。命令行、诊断和档案都不需要密钥内容。真实调用消耗账户额度。

[DeepSeekTools](../../src/Avls.Life.Agent/DeepSeekTools.cs) 将工具提议与定稿分别映射为[函数调用](https://api-docs.deepseek.com/zh-cn/guides/tool_calls/)和[普通或 JSON 输出](https://api-docs.deepseek.com/zh-cn/guides/json_mode/)。同一阶段使用固定说明与工具表，同轮只在末尾追加真实工具返回。开启跨轮原文的角色在普通决定和核对中采用稳定的 `auto` 声明方式。`Choice` 始终是本地验收条件，任何阶段不符的提议都会被拒绝。重述阶段使用单独的工具表。正文和工具两条解析路径分别检查结束原因、单一候选、重复字段、混合回答与长度限制。

[上下文缓存](https://api-docs.deepseek.com/zh-cn/guides/kv_cache/)由服务端管理。`ReadUsage` 要求命中和未命中均为非负整数，两者之和等于输入量。额外报告的已缓存量也必须一致。无有效明细时不把该请求算入比率。分析成本时同时核对未命中、输出及调用次数。`DeepSeekModel.Discarded` 单列已解析到用量但被拒收的信封。`MeasureAsync` 只返回对照用量和信封检查结果，调用者无法执行这条回复。

## 6. 可执行的离线接入

`MindPrompts.Layout` 的命名槽包括 `persona`、`plan`、`recent`、`memos`、`memories`、`prospects`、`senses`、`feedback`、`choices`、`recency`、`stage`。默认布局中的后两个槽说明是否可以回看、此刻处于哪个阶段。`earlier` 只可通过工具取阅。任何模板都不能直接取出原生思考、轮号、真实对象键或内部授权。其他调用方可以直接使用 `new PromptTemplate(pattern).Render(values)` 定义自己的字段。

当前 `MindPlugin` 默认注入 [MindPrompts.Subjective](mind_subjective.md)。`AllowOpenGoals` 允许只有目标的计划，也允许走完步骤后用 `revise` 继续同一目标。可回顾真实经历时，适配器把本人上次留下的 `Outlook` 和最近结果 `Basis` 分开标记，仅普通编辑接受可选的 `outlook`。这些材料不会进入语义解释服务。

历史第十版的[价值观形成](mind_values.md)由 Mind 决定本轮是否允许为一条已形成的原则命名。`arrange` 只在允许时增加 `title`，沿用一次原有的整理机会。稳定前缀不拼入变化的个人权衡，通用 Agent 不负责推断或修改人格。

第九版自主样例从 Mind 注入 `MindPrompts.ExplicitPlanFields`。自我认识随[个人经历](mind_identity.md)进入动态体验，人设前缀保持不变。计划工具的补问说明各编辑方式允许的字段组合，合法性仍由 `PlanningCharacter` 校验。旧版按原来的补问文字重演。

下例由 Mind 注入改动过的布局，用两个独立的本地模型替身运行同一套工具协议。角色提出提醒和等待，DM 只看到要理解的原句与可选做法。真实装配可将两个替身分别换成独立的 `DeepSeekModel`，由外层负责释放。

```csharp
using Avls.Life.Agent;
using Avls.Life.Conductor;
using Avls.Life.Mind;

var prompts = MindPrompts.Subjective with
{
    Layout = "【本人的资料】\n" + MindPrompts.Subjective.Layout,
    Decide = "现在我要自己决定一件事。"
};
await using var demo = Avls.MindLab.LifeAssembly.Build(semantic: true, prompts: prompts);
await demo.StartAsync();
await Avls.MindLab.LifeAssembly.OrientAsync(demo);
var actor = new PlanningCharacter(new HandbookModel(false));
var dm = new InterpretingAgent(new HandbookModel(true));
await using var session = new MindSession(demo, actor, dm, new HistoryBudget(MaxTurns: 8, MaxBytes: 32_768));
var outcome = await session.ThinkAsync();
if (outcome.Status != "Committed" || (await session.ReconcileAsync()).Stage != "Wait")
    throw new InvalidOperationException("等待意图未正确提交。");

/// <summary>模拟一个独立的角色连接或语义连接。只回答当前请求。</summary>
internal sealed class HandbookModel(bool reader) : IAgentModel
{
    /// <summary>按当前工具选择给出一条提议或最终正文，不持有业务客户端。</summary>
    /// <param name="prompt">本次请求。</param>
    /// <param name="cancellation">会话截止信号。</param>
    /// <returns>角色的一句话、个人便签或受限分类。</returns>
    public Task<AgentReply> RespondAsync(AgentPrompt prompt, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        const string wait = """{"kind":"wait","pick":0}""";
        const string note = """{"memo":"以后核对当时的想法","edit":"keep","goal":"","steps":[]}""";
        if (!reader && (!prompt.Content.StartsWith("【本人的资料】", StringComparison.Ordinal) || prompt.Prior?.Count != 0))
            throw new InvalidOperationException("未使用 Mind 的布局或首轮带入其他历史。");
        if (reader && (prompt.Prior is not null || prompt.Thinking))
            throw new InvalidOperationException("解释者获得了错误的上下文。");
        if (reader && prompt.Content.Contains("以后核对当时的想法", StringComparison.Ordinal))
            throw new InvalidOperationException("解释者看到了私人便签。");
        AgentReply answer = (reader, prompt.Choice) switch
        {
            (false, "arrange") => new("", [new("a", "arrange", note)]),
            (true, "check_reading") => new("", [new("b", "check_reading", wait)]),
            (_, "none") => new(reader ? wait : "先等等", []),
            _ => throw new InvalidOperationException("意外的工具选择。")
        };
        return Task.FromResult(answer);
    }
}
```

## 7. 自动验证

|重点|核对入口|
|---|---|
|模板归属、独立解释、过期窗口、重试、隔离|[RoleJournalTests](../../tests/Avls.Life.Mind.Tests/RoleJournalTests.cs)|
|原始空白和换行、工具编号、私有字段、整轮淘汰|[PromptHistoryTests](../../tests/Avls.Life.Mind.Tests/PromptHistoryTests.cs)|
|两批同输入对照、回放篡改与隐私|[历史核验](../../tools/verify_history.py)|
|完整工具批次、固定前缀、按需取阅|ToolTests.ValidateCompleteBatchFirst、KeepReportedToolOrder、PrefixAndDeferredRecall、StopOrReuse|
|并发、取消与重复定稿|AgentReviewTests.DialogRejectsConcurrentAdvancement、ClosingDuringFinalReplyLeavesNoPreparedNote|
|格式、重复键、跨平台换行、用量|AgentProtocolTests.ToolEnvelope、MeterRequiresBothSides、AgentReviewTests.RejectMalformedText、PortableInstructions|
|确认、澄清、独立发言|ToolTests.ReviewIsOneCall、AgentProtocolTests.SpeakerSuppliesMissingWords、AgentBoundaryTests.DmContextIsOneQuestion|
|复核选择、补正与真实样本|AgentReviewTests.ReviewFollowsScope、CompareRealPrimaryReadings、AgentBoundaryTests.BoundedCorrection|
|同窗提交、恢复与迟到|AgentBoundaryTests.RecoverOneDecision、FailedMeaningDoesNotCommitNotes、AgentReviewTests.ClosingDuringFinalReplyLeavesNoPreparedNote|
|长期进度与容量|WorkingMemoryTests.ProgressRequiresSameTarget、AgendaProgressBelongsToMatchingOutcomes、BoundedContextAcrossNinetySixTurns|
|旧版回归与新版逐请求重演|[原有核验](../../tools/verify_mind.py) 和 [Agent 核验](../../tools/verify_agent.py)|

## 8. 演进和兼容

[在办复核](mind_resumption.md)也由 Mind 选择当次模板。`engaged` 模式使用 `During` 和 `WeighDescription`。只有本轮得到保留承诺的 `resumable` 模式使用 `DuringPause` 和 `PauseDescription`，并为 `weigh` 添加 `pause`。两者共用 `DuringLayout`。角色不能凭历史工具调用放宽本轮范围。

[在办表态](mind_interruption.md)使用 `engaged` 模式。模板 `During`、`DuringLayout`、`WeighDescription`、`Weighed` 由 Mind 装配。角色只调用一次 `weigh`，严格核对 `choice` 为 `continue` 或 `interrupt`。不附带记事、操作新行动或解释原话的工具。提交成功后沿用原角色历史，未通过检查的响应不进入成功前缀。

开启[自主规划](mind_purpose.md)后，`suggested` 表示仍可取舍的自动建议。`arrange` 允许直接新建个人任务，也可接管、暂停或放下。已经由本人接管的活动计划仍要先修改或放下。角色继续通过现有挂念和长期任务分区获取自然语言，通用 LLM 层不保存需要表和执行权限。

第五阶段增加[分段驱动](mind_life_loop.md)。同一应用的会话共享唯一驱动位置，显式单轮只与本会话正在进行的单轮合并。排他范围还覆盖独立核对，换会话不能绕开迟到的服务或未结工作。创建空闲会话不会切换历史。取得驱动权后，在需要角色时选择当前策略。实际切换到无历史策略会断开先前的私有前缀，切回时不会恢复它。

第四版新增角色原文窗口。`Character`、`PlanningCharacter`、`RoleView`、`AgendaEdit`、`RoleDecision` 和角色接口归入 `Avls.Life.Conductor`。原来只引用 `Avls.Life.Agent` 的调用方如需这些类型，应引用 Conductor。传输和模板引擎仍可单独使用。

`--live` 默认启用原文窗口和按风险复核。`--history-turns 1..96` 和 `--history-bytes 1..262144` 设置上限。`--no-history` 关闭跨轮前缀，仍保留本轮工具结果和 Mind 的长期进度。`--thinking` 只影响角色。开启后可在内存中使用，若要求写档则文件名必须以 `.local.json` 结尾。私有档为明文，默认受 Git 忽略，保管责任仍在宿主。示例命令见[实测报告](mind_history_report.md)。

`--full-review` 强制每次初判都调用模型复核。`--classic` 启用第二阶段兼容协议。`--resume` 从新模拟实例离线重算旧记录，沿用旧协议、窗口、思考模式与复核策略，只对新增决定请求服务。每次新增 1 至 12 轮，工具版累计最多 96 轮，兼容版最多 24 轮。`--after-hours` 可额外推进 0 至 720 个逻辑小时。

MindLab 每次离线重建至多十二轮后，将专供计量的 `ReplayClock` 向前移动一个服务分钟。这样历史重演不挤占下一段或新增在线决定的额度。恢复结束后不再移动偏移量。模拟时刻、记忆年龄、观察寿命、业务投入和网络超时都不读取这份偏移。

`--replay` 和 `--replay-evaluation` 均可离线运行。`--replay` 配合 `--show-turn` 和一基帧号，在整份工具记录通过后输出该帧的说明、资料、工具表、调用选择和追加的本地回复。第四版还显示历史轮数、字节和累计移出数，不显示私有思考。`--check-comparison` 和 `--replay` 一起用，离线重新构造有无前缀的全部配对请求。`--compare-history` 需要显式 `--live`，会消耗额度。档案含虚构个人资料和工具提议，适用于模拟实验。接入真实外部服务时需另行保证私有数据保护和副作用去重。
