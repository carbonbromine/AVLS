# Mind 的 Framework 接入开发手册

## 1. 职责与依赖

`MindPlugin` 把一个角色的[认知算法](mind_dev_doc.md)接入 Framework V1。插件名为 `lc.mind`，契约版本为 `1.0`。来源提交事实或可撤回的线索，框架在模拟时间到期时唤醒思考。结论只有在命中固定映射且取得独立许可后，才可能成为活动。

图中的实线表示运行时调用，虚线表示生成器参与构建或通过具名契约访问其他插件。

```mermaid
flowchart TD
    Source["获准来源"] -->|sense / offer| Plugin[MindPlugin]
    Supervisor["监督主体"] -->|inspect| Plugin
    Decider["独立决定方"] -->|intent / permit| Plugin
    Generator["Avls.Framework.Generators"] -.->|生成绑定| Plugin
    Plugin --> SenseGate
    Plugin --> Admission
    Admission --> Scheduler
    Plugin --> ReviewRule
    Plugin --> Clock[ReminderClock]
    Clock --> Scheduler
    Clock -->|注册预测与协调| Builder[PluginBuilder]
    Clock -->|排期与撤销| Frame[PluginTransactionContext]
    Framework["Framework 事务派发"] -->|boundary / step| Plugin
    Plugin -->|Think| IReasoner
    Providers["外部事实、提问者与读取者"] -->|独立写命令和查询| Plugin
    Plugin --> ProposalPort
    ProposalPort --> ProposalLedger
    ProposalPort --> Clock
    ProposalPort -->|Evaluate| ISnapshotReasoner
    Plugin --> Handoff
    Handoff --> ActivityPort
    ActivityPort -.->|Invoke| Submit["lc.activity.submit"]
    ActivityPort -.->|Query| Status["lc.activity.status"]
```

不配置 `ActionMapping` 时，`Handoff.Configure` 只登记交接状态，不要求活动提供者，不授予决定方入口。第 6 节展示这种最小装配。

外部提案通过可选的 `proposals` 接入。心理插件和动机插件可分别装配，桥接层只依赖公共契约。真实配置见 [ReportAssembly.cs](../../tests/Integration/ReportAssembly.cs)，读写分权、撤权和完整流程见[外部插件接入手册](external_mind_dev_doc.md)。

## 2. 核心类型和不变量

所有绝对时刻均取模拟时钟的 `long` 刻度，截止时刻本身无效。装配键按序号比较，必填键为 1 至 64 个字符且不能全为空白。业务方不能把调用者身份放进载荷替换 `ctx.Caller`。

| 类型和关键字段 | 写入方与可见范围 | 合法值与约束 |
|---|---|---|
| `ChannelBinding(SensePolicy Policy, string Topic, TimeSpan Delay)` | 宿主构造时绑定，来源只能交付该通道的输入 | 最多 16 条。来源与通道组合唯一，对象唯一。门槛 1 至 100，纪元为正，延迟至少一个刻度 |
| `SenseEnvelope(string Channel, SenseInput Input)`、`SenseAck(long Sequence, string Status)` | 绑定来源传入，收到自己的序号和状态 | 每通道独立水位，最近 16 条已接纳回执可重放。`Hard` 需要 `AllowHard` |
| `OpportunityBinding(string Source, string Subject, TimeSpan Delay)` | 宿主装配，来源按对象提交 | 最多 8 个独立对象，避开感知和初始日程对象。复查至少延迟一个刻度 |
| `Opportunity`、`ObservedOffer` | 来源提交 `long Version`，桥为每个对象保留一份内容和回执 | 版本为正。`bool Active` 为真时，`string NextStep` 非空、最长 64 字符且不含竖线，`int Minutes` 和 `int FreeMinutes` 均为正，`long Until` 在未来。撤回也须提供非 null 且不超过 64 字符的步骤名 |
| `Agenda.Jobs`、`Job.Due`、`Job.Until` | `ReminderClock` 在框架内保存，算法返回新快照 | 至多 16 项 `Sense`、8 项 `Bound`、8 项 `Review`，满足 `0 ≤ Due < Until`。初始条件限后两类，证据最长 96 个字符 |
| `Wake(long Generation, string State, long? Due, string? Ticket, int Retries)` | `ReminderClock` 独占写入，监督视图只公开代次、状态、时刻 | 仅 `Armed` 持有取消凭据。补排次数 0 至 3，空闲时无到期时刻 |
| `DecisionBook`、`MindView` | 插件记账，监督主体只读摘要 | `long Received / Protected / Turns / Calls / Spent` 随根提交，`int Dropped` 累计无法及时派发及清除的过期日程项。`int Pending` 为日程项数加仍待求解的不同提案问题数 |
| `ProposalOptions`、`ProposalState` | 受信装配与单角色提案状态分开保存 | 派发间隔和结果时长均须为正。提案结论最多 64 个字符，独立于旧路径。监督视图中的 `LastConclusion` 对提案留空 |
| `ActionMapping`、`IntentView` | 装配时固定一个对象、一个精确结论、一个动作和决定方。决定方查阅意图 | `long TurnId` 为问题编号。到达 `long ExpiresAt` 或无申请时返回 `(0, "", "", 0)` |
| `Delivery`、`ActivityReceipt` | `Handoff` 保存至多一个待审意图和上一次成功交接的回执。许可引用不进监督视图 | `long RequestNo` 只在接纳后推进。回执字段为 `bool Accepted`、`string Code`、`long ActivityId`、`long Revision`、`long RequestNo` |
| `ActivityPort.Phase?`、`MindView.ActivityPhase` | 活动方写入，桥只读当前阶段 | `Ready / Running / Waiting / Paused / Closed`。监督视图以 `None` 表示从未提交，以 `Hidden` 表示已知编号的阶段不可见。只有 `Closed` 允许替换已有活动 |

## 3. 生命周期、算法与成本

### 接纳、复查和派发

1. `MindPlugin.Sense` 先查直接来源，再由 `SenseGate.Apply` 核验连续性和是否触发。`Admission.Apply` 做过期清理、合并和容量判断。返回 `Busy` 时不提交水位，来源仍可在有效期内原号重试。若动作对象有新事实，旧意图即失效。强制保护还会撤销动作对象未派发的感知工作。
2. `MindPlugin.Offer` 先比版本，再在草稿里撤销旧回顾。可用分钟取 `FreeMinutes` 和复查后距离截止的剩余整分钟两者中的较小值。`ReviewRule.Match` 只登记可完成的候选。容量不足时不保存候选、不推进版本。撤回或余量不足时保存新版本并撤销旧候选。
3. `ReminderClock.Take` 拒绝旧代次和提前到达的回调。`Scheduler.Take` 清理过期项，从已到期项中按义务、感知、回顾的优先次序取一件，再按截止、到期、主题、对象、实例裁决。其余到期项最早下一刻度再执行。
4. `MindPlugin.Step` 对回顾先调用 `ReviewRule.Propose`，没有问题就结束。其余有效项才调用 `IReasoner.Think`。单次成本范围为 0 到已配置额度，包调用数为 0 到 32，状态非空且最长 64 个字符，结论非 null 且最长 1024 个字符。越界结果记一次 `InvalidResult`，包调用与成本按零入账。
5. 感知映射仅在 `Resolved`、对象匹配、感知版本仍为最新且结论精确匹配时保留意图。许可入口依次查主体、重放、意图时效、上一活动阶段。通过后仅提交 `Create`，步骤名为 `first`，版本 `1.0`，参数为 `{}`，绑定数组为空，完结策略为 `Complete`。

### 外部提案与交接

1. [ProposalPort](../../src/Avls.Life.Mind.Framework/ProposalPort.cs) 按当前事务帧识别来源。提案派发和多来源依赖到期复核纳入 `ReminderClock` 的最早预约。同刻优先处理原日程，余项最早下一刻度再派发。
2. 派发时取至多一组已核验快照，调用 `ISnapshotReasoner.Evaluate`。受信 `ValidUntil` 函数可以把答案提前截断，实际有效期还受最大寿命、材料和支持的共同限制。结果按独立读取授权披露。
3. [ProposalApproval](../../src/Avls.Life.Mind.Framework/ProposalApproval.cs) 仅在同时绑定 `ProposalAction` 和 `ActionMapping` 时启用。该动作对象不能再绑定感知通道。查意图和许可交接时复核决定方获准读取的具体答案、修订与截止。获准的 `Hard` 保护还会记录指定来源通道的最高编号，阻止伤前待答问题稍后生成申请。

### 预约、线程和回滚

| 当前状态 | 条件与处理 |
|---|---|
| `Idle` | 没有待办时不设预约。接纳使日程改变时重新计算最近时刻 |
| `Initial` | 初始日程有到期时刻，预测器据此给出正向推进边界，协调器在到期后补排 |
| `Armed` | 持有唯一有效预约。最近时刻未变则复用。若在推进开始前已到期且推进前后摘要完全一致，协调器才尝试恢复遗漏回调 |
| `NeedsSchedule` | 排期容量不足时保留已接纳的日程，按 1、2、4 个模拟秒退避，且不早于原到期时刻 |
| `Blocked` | 重试耗尽或退避时间会溢出，停止主动补排。保留摘要供监督，之后改变日程仍会重新计算预约 |

宿主负责推进和释放应用。插件保存只读配置和状态符号，所有跨帧值经当前框架事务读写。外层拒绝会一并回滚预约、事实水位、计数、意图和请求号。不要缓存执行帧，也不要在 `Think` 内部启动异步副作用。若多个实例共享推理器，注入方负责其线程安全。框架无法回滚回调写到进程外的内容。

[ChannelJournal](../../src/Avls.Life.Mind.Framework/ChannelJournal.cs) 把最新观测与最近 15 条旧回执分别注册为角色状态。新号只读最新观测，成功接纳才轮转一格。旧号重投按接纳顺序重建窗口。读取或覆盖最新回执为 O(1)，旧号查找最坏 O(H)。[ProposalStore](../../src/Avls.Life.Mind.Framework/ProposalStore.cs) 在同一根事务内分别提交发生变化的事实、支持、权限与进度。`ProposalLedger.Schedule` 一次计算待办数和下次复核时刻。授权、到期与材料版本随每次派发和结果读取重新核验。

[ReviewCadence](../../src/Avls.Life.Mind/Runtime/ReviewCadence.cs) 是可选的只读排期。宿主在 `OpportunityBinding.Cadence` 选择周期、时段数和非负的角色序号。先调用原来的 `ReviewRule.Match`，再在最早复查和 `Until - free × TimeSpan.TicksPerMinute` 之间对齐时刻。超出该范围就保持原时刻，绝不缩减用于判断的整分钟数。每次对齐为 O(1)。默认关闭，外部 SDK 无权设置。到期义务、重伤保护、提案与撤回继续走原路径。

每个角色独占一个应用和事务状态，不能以多个角色共用一个 `lc.mind` 实例状态的方式节省启动开销。跨宿主可复用只读声明，前提是配置、授权、角色排期均相同且注入的包和回调为并发安全的纯函数。参考装配以三个布尔配置作为键，最多复用八种模板。模板不保存输入、主体的动态授权、角色号、审批或结论。

设通道数为 C，单通道回执数为 H，机会对象数为 O，待办数为 J。预测只读一份 `Wake`，耗时和额外空间为 O(1)。普通感知处理新号时连同日程操作为 O(1 + J)，旧号重试最坏 O(H)。机会更新为 O(J)。单次派发最多扫描日程及绑定通道，耗时 O(J + C) 加一次受信推理，日程复制最多 O(J)。角色持久状态为 O(C × H + O + J)，各项均有上限。框架事务和外部活动提供者另计。

## 4. 接口与故障处理

宿主构造签名为 `MindPlugin(IReasoner reasoner, string supervisor, ChannelBinding[] channels, ActionMapping? action = null, Job[]? initial = null, int budget = 24, OpportunityBinding[]? opportunities = null, ProposalOptions? proposals = null)`。框架调用 `void Configure(PluginBuilder builder)` 登记状态、权限、预测、协调和可选依赖。

| 调用 | 正常结果或幂等操作 | 前置条件失败或故障 |
|---|---|---|
| 构造与装配 | `budget` 限 1 至 24，合法绑定生成受限入口 | 空推理器或通道数组抛 `ArgumentNullException`，预算越界抛 `ArgumentOutOfRangeException`，配置冲突抛 `ArgumentException`。已冻结的声明作用域不能再写入。开启动作映射后，缺少能力、版本或结构不兼容、未获授权均无法完成装配 |
| `Invoke lc.mind.sense(SenseEnvelope) → SenseAck` | `Applied` 或 `Gap`，同号同参返回原回执。已吸收或来不及派发的事实也可能得到 `Applied` | `Denied / Invalid / Expired / Stale / Conflict` 不推进水位。`Busy` 可原号重试。`Gap` 代表连续性不足，不据此断言业务已停止 |
| `Invoke lc.mind.offer(OfferEnvelope) → OfferAck` | `Accepted / NoWindow / Withdrawn`。同版同参复用最近回执，即便已完成回顾也不开新题 | `Denied / Invalid / Stale / Conflict / Busy`。调用方需区分旧版本、同版异参和暂时满载 |
| `Query lc.mind.inspect() → MindView` | 监督主体读当前摘要，不触发推理 | 未授权查询由框架拦截。读取已知活动时，提供者故障不转成虚假的关闭状态 |
| [提案 SDK](../../src/Avls.Life.Mind.Sdk/README.md) 的六个 Invoke 和三个 Query | 独立授予写入、状态、结果或单项上下文访问权 | 未启用时不授予入口。装配要求推理器同时实现 `ISnapshotReasoner` 并通过外部材料校验 |
| `Execute lc.mind.restrict_source`、`Execute lc.mind.disable_source` | 管理者独立停读、停写或撤销主体在账本中的授权与支持 | 非管理者无执行权，不能通过管理命令恢复或增授权限 |
| `Query lc.mind.intent() → IntentView` | 决定方可重复查询，空视图不消耗申请 | 没有映射或调用者未获授权时，框架拒绝访问 |
| `Invoke lc.mind.permit(long turnId, string decisionRef) → ActivityReceipt` | 同一最近成功问题号和许可引用返回原回执。外部可以用线上字段一致的类型读取 | 本地拒绝有 `Denied / Conflict / Stale / AlreadyActive`。活动方业务拒绝如 `DecisionDenied` 原样返回，不推进请求号。缺少实际调用结果时抛 `InvalidOperationException` |

调用者先检查框架调用状态，再读业务回执。越权可能在入口前被框架拦截，不能假设必有业务返回值。受检计数溢出、推理器抛异常和返回值解码失败都属于运行故障，交由框架按根事务处理。`boundary` 和 `step` 分别只供预测与预约使用。

## 5. 语义失明和层级依赖自检

- [项目引用](../../src/Avls.Life.Mind.Framework/Avls.Life.Mind.Framework.csproj)限于 `Avls.Life.Mind`、`Avls.Life.Mind.Sdk`、`Avls.Life.Mind.Proposals`、`Avls.Framework` 和仅作为分析器的 `Avls.Framework.Generators`。插件不直接引用 Kernel、Hosting、Activity、心理或动机实现。
- [MindPlugin.cs](../../src/Avls.Life.Mind.Framework/MindPlugin.cs) 和 [Opportunities.cs](../../src/Avls.Life.Mind.Framework/Opportunities.cs) 在应用侧解释感知与回顾。[Contracts.cs](../../src/Avls.Life.Mind.Framework/Contracts.cs) 区分调用方、监督方和内部记录。内核无需理解对象、认知成本、主题或伤情。
- [ReminderClock.cs](../../src/Avls.Life.Mind.Framework/ReminderClock.cs) 仅使用 Framework 的预测、协调、排期、取消和状态接口，无自建轮询线程。静默期间仍有框架推进维护成本。
- [Handoff.cs](../../src/Avls.Life.Mind.Framework/Handoff.cs) 负责许可、意图时效和幂等。[ActivityPort.cs](../../src/Avls.Life.Mind.Framework/ActivityPort.cs) 负责命令、查询与线上结构。调用只使用当前帧，`RequireCommand` 与 `RequireQuery` 在装配时核验结构、版本和授权。更新提供者时需比对字段、可空性及完整枚举集合。
- [集成装配](../../tests/Integration/Integration.csproj)独立引用真实活动插件。重伤用例由[容量提供者 Body](../../tests/Integration/Fixtures.cs)先调用 `lc.activity.rebalance`，再通知 Mind 撤销待审意图。已开工会话可能因投入降为零进入 `Waiting`。显式暂停属于活动控制权限，Mind 未获得该权限。

## 6. 最小可运行示例

在启用隐式引用的 .NET 9 控制台中引用 `src/Avls.Life.Mind.Framework/Avls.Life.Mind.Framework.csproj`，将下列顶级语句放入 `Program.cs`。本例只装配一个监督主体、一个回顾和一个同步推理器。无需安装活动插件。

```csharp
using System;
using Avls.Framework;
using Avls.Life.Mind.Framework;
using Avls.Life.Mind.Planning;
using Avls.Life.Mind.Runtime;

var reasoner = PlanningReasoner.Single(["consider"], (_, _, question) => question);
var review = new Job("Review", "consider", "画稿", "草图|12|20|new",
    TimeSpan.FromMinutes(10).Ticks, TimeSpan.FromMinutes(30).Ticks);

await using var app = AvlsApplication.CreateBuilder()
    .UseManualClock().StartAt(TimeSpan.Zero)
    .AddPrincipal("audit")
    .AddPlugin(new MindPlugin(reasoner, "audit", [], initial: [review]))
    .Build();
await app.StartAsync();
var advance = await app.AdvanceToAsync(TimeSpan.FromMinutes(10));
if (advance.Status != CallStatus.Succeeded)
    throw new InvalidOperationException(advance.Status.ToString());
var query = app.Client("audit").Query(new("lc.mind.inspect"));
if (!query.HasResult)
    throw new InvalidOperationException(query.Status.ToString());
var view = query.Result.ReadAs<MindView>();
if (view.Turns != 1 || view.Pending != 0 || !view.LastConclusion.Contains("草图"))
    throw new InvalidOperationException("预期只形成一个关于草图的问题。");
Console.WriteLine(view.LastConclusion);
```

程序推进十分钟，输出有关画稿和草图的一个问题。接入真实来源与决定方可参考[插件接入说明](../../src/Avls.Life.Mind.Framework/README.md)和[集成装配样例](../../tests/Integration/Fixtures.cs)。

## 7. 测试与反例对应关系

在项目根运行 `run-tests.ps1`，按编号查阅`reports/checks.json`和`reports/integration.json`。F 组方法均属于 [IntegrationCases](../../tests/Integration/Program.cs)。

| 编号或测试 | 入口与核对范围 | 有意覆盖的边界 |
|---|---|---|
| S01–S14、T01–T14 | [PerceptionCases.Run](../../tests/Simulation/PerceptionCases.cs)、[RuntimeCases.Run](../../tests/Simulation/RuntimeCases.cs) | 先独立核验门控、迟到、重复、满载和队列清理 |
| F01–F04 | `Clock` | 越权、伪造重伤、低分吸收、外层拒绝回滚、同号异参、多个待办共用最近预约 |
| F05–F06 | `CapacityTest`、`Quiet` | 排期槽耗尽后自动补排，零输入时按已知条件复查，跳过旧线索 |
| F07–F10 | `Activity`、`Protection` | 无效许可不能开工，重放只建一个会话，开工后重伤归零投入，开工前重伤使迟到许可失效 |
| F11–F13 | `Pulses`、`Backpressure`、`Expiry` | 两次脉冲分刻派发，第 17 条原号重试，恰到截止时拒绝交付 |
| K01–K04 | [DayReplay.RunAsync](../../tests/Integration/DayReplay.cs) | 相同日程在日常、静默、高门槛、失联四种配置下回放 |
| O01–O02 | [OfferCases.RunAsync](../../tests/Integration/OfferCases.cs) | 长时间静默后登记机会，未授权对象、同版重放、异参冲突、撤回、窗口不足 |
| 活动许可与重放 | [ActivityContractTests](../../tests/Avls.Life.Mind.Tests/ActivityContractTests.cs) | 同号同许可重放原回执，更换许可返回 `Conflict`，上一活动未终结时新申请返回 `AlreadyActive` 并保留原活动和待审意图 |
| 活动契约反例 | [ActivityContractTests](../../tests/Avls.Life.Mind.Tests/ActivityContractTests.cs) | 即便命令名称、版本和授权匹配，提供者若将 `request` 的对象类型改为整数，框架仍会在构建应用时拒绝装配 |
| 独立流程演示 | [RunWorkInjuryFlowAsync](../../tests/Integration/WorkInjuryFlow.cs) | 检查九个提交后或推进后状态，依次核对感知、两轮真实包回调、拒绝、许可、写作、重复提交、重伤与十秒后进度。使用 `python3 tools/acceptance.py --flow-only` 生成 `reports/work-injury.html` 和 `reports/work-injury.json` |
| 工程门禁 | [EngineeringStandardsTests](../../tests/Avls.Life.Mind.Tests/EngineeringStandardsTests.cs) | 手写文件头、中文 XML 和两份开发手册。第 6 节示例另行编译运行 |
| 提案端口与审批 | [ProposalPortTests](../../tests/Avls.Life.Mind.Tests/ProposalPortTests.cs)、[ProposalApprovalFlow](../../tests/Integration/ProposalApprovalFlow.cs) | 提案到期、材料失效、决定方失去读权、重伤保护、许可重放与活动接纳 |
| 多角色与分配 | [LoadContractTests](../../tests/Avls.Life.Mind.Tests/LoadContractTests.cs) 和 [LoadContracts](../../tests/Integration/LoadContracts.cs) | 跨角色读写隔离、回执轮转与回滚、普通回顾错峰与撤销、窗口边界和保护时刻 |

## 8. 版本记录

| 日期与基线 | 变更原因 | 兼容与迁移 |
|---|---|---|
| 2026-12-29 · `3d97af6` 对接基线 | 把感知、可选机会、按需思考和单步授权接入现有模拟时钟 | `lc.mind` 版本 1.0，每实例一个角色、一个授权域 |
| 2026-12-29 · 工程对齐 | 隔离活动实现依赖，集中维护同构协议，补齐职责、中文文档和回归证据 | 保持插件名、入口、状态字段、回执结构和认知规则。原来依靠传递引用访问 Activity 类型的宿主须显式引用其 SDK 所在项目。启用映射时，结构不匹配的提供者会在构建应用时被拒绝 |
| `3d97af6` · 工作中重伤回放 | 区分获批、开工和失去投入，记录测试包实际获得的材料 | 增加独立测试入口和报告。普通及完整验收也会执行该场景，其九个检查点单独记账，保留原有 92 项行为基线 |
| v0.4 / v0.5 · 可选提案 | 增加按来源授权、受限求解、投影及可选行为申请 | 原构造调用可直接重新编译。启用提案时须为当前角色装配通道、材料、能力读者和结果披露范围 |
| v0.5 · 多角色优化 | 分离回执与提案状态，减少不变写入，允许宿主选择普通回顾时段 | SDK 和公开调用不变。私有状态布局已变更，请按新宿主装配。自建快照恢复须另行完成版本转换，本版没有验证旧私有快照直接加载 |
