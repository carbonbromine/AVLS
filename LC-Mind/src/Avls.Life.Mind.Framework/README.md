# LC Mind · Framework 接入

[MindPlugin.cs](MindPlugin.cs) 装配一个角色及一个授权域。插件键为 `lc.mind`，契约版本为 `1.0`。感知、思考和活动交接共享现有内核时钟与事务。桥接层只持有配置和状态符号，跨帧记录由 Framework 管理。生产项目引用 Mind 核心、提案账本、公共 SDK、Framework 和仅作分析器的生成器。配置动作映射时，宿主还需装配提供 Activity 1.0 契约的插件。[ActivityPort.cs](ActivityPort.cs) 使用当前帧内的同构数据进行查询与提交，构建应用时核对契约，无需引用活动实现程序集。

状态、故障处理、接入示例和验收用例见[桥接层开发手册](../../docs/dev/mind_framework_dev_doc.md)。

## 从最小的一次运行开始

以下代码可用于已引用本项目的 .NET 9 控制台。这个角色没有外部通道，通过现有画稿和一段空闲时间提出一个问题。宿主需要推进模拟时钟。

```csharp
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
var result = await app.AdvanceToAsync(TimeSpan.FromMinutes(10));
if (result.Status != CallStatus.Succeeded) throw new InvalidOperationException(result.Status.ToString());
var view = app.Client("audit").Query(new("lc.mind.inspect")).Result.ReadAs<MindView>();
Console.WriteLine(view.LastConclusion);
```

`Bound` 到期后核对已有义务。空闲机会 `Review` 先用 `ReviewRule.Propose` 检验“下一步名称|需要分钟|可用分钟|new”。已考虑过、格式不支持或时间不够就结束轻查。宿主装配的初始内部条件使用独立对象名，证据最长 96 个字符。首次正向推进会识别已到期的初始条件。

## 接入感知

为真实来源插件声明同一份通道配置，宿主必须安装该插件。

```csharp
var hall = new ChannelBinding(
    new Avls.Life.Mind.Perception.SensePolicy("sensor", "hall", "sound", Threshold: 60),
    "observe", TimeSpan.FromMilliseconds(10));
```

把 `[hall]` 作为 `MindPlugin` 的第三个参数，同时让 `IReasoner` 提供 `observe` 主题。来源的 `Configure` 声明 `builder.RequireCommand<SenseEnvelope, SenseAck>("lc.mind.sense")`。在该来源已有事务帧内调用下列代码。

```csharp
var item = new Avls.Life.Mind.Perception.SenseInput(
    1, 1, ctx.Now.Ticks, (ctx.Now + TimeSpan.FromSeconds(5)).Ticks, 78, "Pulse");
var ack = ctx.Invoke(new("lc.mind.sense"), new SenseEnvelope("hall", item))
    .Result.ReadAs<SenseAck>();
```

- `Source` 取直接调用主体，通道和对象由装配绑定。每通道对应独立对象，最多 16 条通道。宿主入口应裁剪输入并只暴露固定主体。测试用 `sensor.push` 仅存在于[测试适配器](../../tests/Integration/Fixtures.cs)。
- 所有时刻为绝对模拟 ticks，有效期左闭右开。来源负责原始采样、合并及连续性。感知回执 `Applied` 或 `Gap` 代表已接纳输入。未参与规划的状态更新也有回执。最近 16 条同号重投复用回执，同号异参返回 `Conflict`。普通队列满时收到 `Busy` 应保留原始投递号，在原有效期内重试。
- `Level` 支持连续量滞回。`Pulse` 按投递号独立锁存，后续安静不会覆盖它。新事实版本会让此前依据失去产生动作的资格。只有明确授予 `AllowHard` 的主体可发布 `Hard`，立即撤销未交付的动作意图和相应待审工作。失联及无覆盖均不可据此猜测业务结果。
- 队列中至多 16 条普通事项、8 条到期义务、8 条回顾。每次只消费一个到期项，同刻余项最早下一 tick 再执行。每次思考默认 24 单位成本，回调必须是纯同步计算。跨进程模型请求、真实外部副作用以及宿主级并发限额须另作适配。
- [ReminderClock.cs](ReminderClock.cs) 负责唯一最近有效预约。排期容量不足会保留已提交事项，使用 1、2、4 模拟秒退避，重试耗尽进入 `Blocked`。无需提前预约时，预测器只查定长唤醒摘要。静默期间仍有正向推进和事务维护成本。

## 在启动后登记空闲机会

在构造插件时指定 `opportunities: [new("leisure", "草稿", TimeSpan.FromMinutes(5))]`，启用 `consider` 主题。每个来源与对象在装配时唯一绑定，最多 8 个，不能与动作对象或初始日程重名。由来源声明 `builder.RequireCommand<OfferEnvelope, OfferAck>("lc.mind.offer")`。示例见 [OfferCases.cs](../../tests/Integration/OfferCases.cs)。

```csharp
var item = new Opportunity(1, "草稿", "画小样", 12, 20,
    (ctx.Now + TimeSpan.FromMinutes(30)).Ticks, true);
var ack = ctx.Invoke(new("lc.mind.offer"), new OfferEnvelope(item))
    .Result.ReadAs<OfferAck>();
```

当前实现只接受这类有时限的可选线索。成功回执指候选已排入日程，尚未生成问题号或意图。每个对象保留最新版本回执。相同版本相同内容复用回执，旧版本返回 Stale。同一机会发生实质变化才递增版本。使用更高版本并把 Active 设为 false 可撤回候选。来源负责及时更新可用时长和授权。复查前就会失效或余量不足时不入队。

需要让一批角色分别回顾时，宿主可从 `Avls.Life.Mind.Runtime` 引入 `ReviewCadence`，将上面的绑定换成 `new OpportunityBinding("leisure", "草稿", TimeSpan.FromMinutes(5)) { Cadence = new ReviewCadence(TimeSpan.TicksPerSecond, 60, ordinal) }`。`ordinal` 是宿主分配给该角色的稳定非负序号。连续 120 个序号在每秒内各有一个时段，同一时段分到两人。仅当原有空闲分钟数完整保留时才能延后，实际求解仍取决于届时的线索与待办。若时间不足或未配置则沿用最早回顾时刻。重伤保护、到期义务与外部正式提案均不经过该排期。

每个角色仍单独构建、启动和释放 `AvlsApplication`。只有装配配置、授权和排期一致，且推理器及所有注入回调均为并发安全的纯函数时，才可在多个宿主注册同一份 `MindPlugin` 声明。不要共享角色的事务帧、预约令牌或判断结果。自定义包有可写字段时应按角色创建。参见 [报告场景的装配](../../tests/Integration/ReportAssembly.cs) 与 [跨角色隔离测试](../../tests/Integration/LoadContracts.cs)。

## 接入外部心理、动机与提案

宿主可用可选参数 `proposals: new ProposalOptions(ledger, delay, resultLifetime)` 启用外部提案。推理器还须实现 `ISnapshotReasoner`。未配置时保留上面的感知和机会路径。提案与旧日程共用最近预约，当前未完成的不同问题计入 `MindView.Pending`，提案答案不写入 `LastConclusion`。

- [公共契约](../Avls.Life.Mind.Sdk/README.md)给出六个写命令和三个查询的参数及返回。命令回执不附带结果，查询不能安排求解。单独的管理命令仅供指定宿主执行。
- [心理状态](../Avls.Life.Psyche/README.md)维护私有压力、回想与有限期的关注标记。[动机插件](../Avls.Life.Motivation/README.md)比较当前选择，仅在依据能影响选择时提出获准题型。两者可独立装配，桥接层不引用它们的实现。
- [真实装配](../../tests/Integration/ReportAssembly.cs)展示以独立事实来源提供精确材料，按结论的实际可行窗口限制有效期。配置与撤权细节见[外部插件接入手册](../../docs/dev/external_mind_dev_doc.md)。

## 交接给 Activity

可选构造参数 `new ActionMapping("decider", "report", "开始撰写", "write")` 把一个特定感知对象及受信结论映射成固定无参数活动。Activity 控制者名单应包含 `lc.mind`。装配独立授权方、容量方与业务提供者，参考 [Program.cs](../../tests/Integration/Program.cs) 的 `Start` 与 `Activity`。

| 能力 | 调用方 | 结果 |
|---|---|---|
| `lc.mind.sense` | 绑定来源通过 Invoke 投递 | 处理状态与投递号，不披露计划 |
| `lc.mind.offer` | 绑定的机会来源通过 Invoke 投递 | 候选回执、更新或撤回，不允许指定动作 |
| `lc.mind.inspect` | 受信监督主体通过 Query 读取 | 有界计数、最近状态、有效意图和活动阶段。提案的结论字段留空 |
| `lc.mind.intent` | 独立决定方通过 Query 读取 | 当前可审意图，过期或无意图时编号为 0 |
| `lc.mind.permit` | 独立决定方通过 Invoke 提供 `turnId` 和 `decisionRef` | 由 Activity 核验实际授权并接纳，重放最近同号同引用返回原回执 |

只有最新有效版本解析出的精确结论可以产生待审意图。当前支持一条无静态业务参数的动作、一个待审意图、一个跟进中的活动及最近一次成功交接回执。未确认前不会创建第二个活动。授权方必须依实际流程发放许可。真实的工作会话、进度及暂停状态仍归业务方和 Activity 管理。重伤时，容量所有者先在同一根中调用 `lc.activity.rebalance`，随后再向角色发送获准的重伤感知。已开工活动可能转为 `Waiting`，失去投入不等于显式 `Pause`。

若动作来自提案，另在 `ProposalOptions.Action` 中配置 `ProposalAction`，该动作对象不能同时走感知映射。独立决定方必须获准读取该通道的结论。伤前登记的支持在强制保护后不得再产生申请。许可前材料失效、读权撤销或答案过期，都会使申请失效。参考 [ProposalApprovalFlow.cs](../../tests/Integration/ProposalApprovalFlow.cs)。

## 在 LC-Mind 目录复跑

完整心理与动机回放可在根目录执行 `.\run-tests.ps1` 后打开 `reports/motivation.html`。仅复跑既有集成编号时执行下列命令。

```powershell
dotnet build tests/Integration/Integration.csproj -c Release --artifacts-path .artifacts -m:1 --disable-build-servers -warnaserror
dotnet .artifacts/bin/Integration/release/Integration.dll .artifacts/integration.json
```

使用与源码匹配的 .NET 9 SDK。若依赖源码另有位置，构建命令追加 `-p:AvlsSource=绝对路径/src`。测试以真实手动时钟运行，标准输出及可选文件均为含 `Id`、`Passed` 和 `Detail` 的 JSON 数组。任一断言失败返回非零退出码。F01–F13 检查权限、回滚、排期恢复、脉冲、到期和交接。O01–O02 检查动态机会的登记、撤回和窗口余量。K01–K04 使用[共享事件带](../../tests/DayFixture.cs)回放 24 小时。测试替身代表来源、授权方、工作提供者与本地能力，不能用这些调用次数推算实际模型账单。
