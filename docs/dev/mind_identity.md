# Mind 自我概念与人格连续性接入手册

> 这份文档记录历史机制，代码现位于 [MindLab 历史实现](../../samples/Avls.MindLab/Archive)。当前实现见[角色自主判断](../architecture/mind_subjective.md)。下文的旧配置类型现名为 `RecordedProfile`，仅在样例中使用。

## 1. 装配与职责

当角色有几条可行的路时，观察它真正选了什么。等行动有了可核实的后果，再让它逐渐形成对自己的认识。核心实现属于 [RecordedMindPlugin](../../samples/Avls.MindLab/Archive/MindPlugin.cs)。机制说明见[架构设计](../architecture/mind_identity.md)，逐轮记录见[实测报告](mind_identity_report.md)。

```mermaid
flowchart LR
    Lab[LifeAssembly] -->|注入 RecordedProfile 和 MindPrompts| M[RecordedMindPlugin]
    D[DmPlugin] -->|消费原窗口| M
    D -->|接纳与核对| A[ActivityPlugin]
    A -->|真实投入| P[业务插件]
    P -->|授权投影与个人变动| M
    D -->|原尝试终态| M
    M -->|有限的主观体验| S[MindSession]
    S --> C[PlanningCharacter]
    C --> T[ToolDialog]
    S -->|本人表态| D
    V[director] -->|查询 lc.mind.identity| M
```

|入口|启用方式|
|---|---|
|领域插件|`RecordedProfile` 同时配置 `Planning`、`Engagement`、`Reflection` 和 `Identity`。想学习数值收益时再加 `Criteria`|
|样例|`--life --identity` 使用第九版。`--life --recorded` 使用[第十版](mind_values.md)。`LifeAssembly.Evolving` 提供一份独立配置。`--recorded --profile` 直接根据输入字段确定版本，八版配置不会自动取得新能力|
|旧版|`--life --reflection` 或 `LifeAssembly.Reflective` 使用第八版。下层装配仍可使用 `RecordedProfile.Baseline`|
|多项事务|样例第八、九版要求 `Engagement.Resumption.Portfolio`。领域中的人格学习可单独配合在办观察，无须安装项目业务|
|语言模板|第九、十版自主样例装配 `MindPrompts.ExplicitPlanFields`。直接使用 `LifeAssembly.Build` 时可显式传 `prompts` 和 `profile`|

## 2. 需要、价值和证据

[Identity.cs](../../samples/Avls.MindLab/Archive/Identity.cs) 定义全部记录。下方只列 `RecordedProfile.Identity`。能直接启动样例的输入见[完整配置](../evidence/mind/identity/choices.input.json)和[工作清单](../evidence/mind/identity/studio.input.json)。

```json
{
  "Identity": {
    "MemoryDays": 7,
    "AgreementDays": 2,
    "Influence": 100,
    "Curiosity": 0,
    "Values": [
      { "Key": "independence", "Wish": "能靠自己过日子", "Needs": ["security"], "Anchor": -3 },
      { "Key": "mastery", "Wish": "好好磨练本事", "Needs": ["growth"], "Anchor": 3 }
    ]
  }
}
```

|字段|约束与含义|
|---|---|
|`IdentityPolicy.MemoryDays`|3–90 天，默认 30，至少覆盖 `AgreementDays`。个人感受、具体方法记忆、反思样本与这份近期证据各有寿命|
|`AgreementDays`|2–5，默认 2。每个方向按第一次有效取舍的核实时间单独开期，每期 24 个逻辑小时|
|`Influence`|0–100，默认 80。0 仍形成并展示诊断，但行动只采用初始偏好，不生成相应的自述。要做完全中性对照还须清零所有初值|
|`Curiosity`|−12 至 12，默认 0。只影响有熟悉和生疏手段可比较的选择，不会产生新需要|
|`Values`|省略或 `null` 时，每种需要沿用自己的键和愿望。显式声明时为 1–8 项，未归组的需要仍然参与原有动机与计划|
|`PersonalValue`|`Key` 唯一，1–48 个英文、数字、横线或下划线。`Wish` 为 1–32 个字符的单行愿望，首尾无空白。`Needs` 包含 1–8 个已存在且不能跨组重复的需要键。`Anchor` 为 −12 至 12，默认 0|

`IdentityView.At` 是本次查询的逻辑刻度。各段结束时可直接与 `Run.Now` 换算核对。

|视图|怎样使用|
|---|---|
|`Last`|最后一个已消费的 `IdentityMoment`。按 `Turn`、`At`、`Watching` 对齐决定。`Guarded` 为真时略过人格偏移和取证。`Options` 是当时能用于比较的直接手段，`Voice` 允许为空|
|`Current`|当前行动绑定的 `IdentityOrigin`。通过 `Turn` 回原提议，以 `FromTurn` 查真正发起的轮次，用 `OperationKey` 对账。没有可比选择、已经搁置或完成时可以为空|
|`Recent`|最多六条 `IdentityExperience`。`Choice`、`Alternative`、`Method` 都属于原窗口。`Basis` 与 `Change` 属于后来的核实结果|
|`Positions`|每项价值及最后一项 `Value = null` 的尝新倾向。每个 `SelfPosition` 含初值、稳定变化、近期倾向、采纳分、冲突标记和分期累计数。`Last.Positions` 冻结本轮决定前的信息|
|`Shift`|最近一次真正改变 `Core` 的 `IdentityShift`。用 `Since`、`At` 查印证区间，`Before`、`After` 查方向，`Example` 可从历史业务记录定位一项支持本次改变的已核实尝试|

## 3. 生命周期与复杂度

1. 在普通开窗时复用 `Routes` 已筛选的候选。先以原始压力比较，再把价值用于目标分数和同一需要的方法排序。一般注意竞争在本次新感受进入意识前，使用此前已感知的需要与情绪。
2. `Take` 或 `Respond` 消费窗口后才更新 `Last`。`BeginEngagement` 绑定真实尝试。澄清沿用原提议，暂停由原参与记录保存取舍，接回不产生第二次投票。
3. `EndEngagement` 先核对行动、尝试键和结果，再由 `RememberChoice` 记录。每次核实最多影响两个价值方向和一种方法倾向。以事务状态新副本提交，外层失败会一起撤销。网络请求不在事务内。
4. 查询和预判都只投影。到达下一次有效选择时才把之前已经闭合的期次和新证据一起写回。每个方向最多八期、一个变化摘要。空白期没有虚构票数。

状态归单个人的插件实例所有。驱动按应用已有的单驱动约束串行推进，不能在宿主外修改返回记录来写入记忆。设 `V` 为实际方向数（含尝新，至多 9），`W` 为窗口中的直接候选数（至多 16）。投影至多遍历 `8V` 期。候选还要检查原关联、已记住的手段和搁置项，均延用已有上限。按压力找对照最坏需 `O(W log W)`。长期空间只与方向数、每期摘要和固定审计窗口有关，不随生命长度增长。

## 4. 入口与失败语义

|入口或情况|结果|
|---|---|
|`new RecordedMindPlugin(ports, vigilance, identity, prompts, rhythm, profile)`|先绑定需要和计量线路，再校验个人价值。依赖不全、越界、重复或引用未知需要抛出 `ArgumentException`，参数名为 `profile`|
|`director.Query(new("lc.mind.identity")).Result.ReadAs<IdentityView>()`|只读，无参数。未启用时 `Positions` 和 `Recent` 为空，`Last`、`Current` 为空引用。重复查询不推进修订号|
|`actor.Query(new("lc.mind.observe"))`|只得到允许的主观体验。直接访问 `lc.mind.identity` 不获授权|
|`actor.ExecuteAsync(new("lc.dm.intend"), new { turn, text })`|沿用 DM 的窗口、幂等与语义核对。陈述偏好、提出计划或被阻挡均不能直接写入人格。失效窗口无法提交|
|`director.ExecuteAsync(new("lc.dm.reconcile"))`|只有实际尝试与业务终态匹配才可能新增一条。重复核对不重复计数。内部原决定或尝试不符时以运行故障回滚|
|行动无结果|`Failed`、`Unverified`、`NotAdvanced` 可留下已作出取舍的事实。主动终止、未尝试和过期不积累价值证据|
|重演和在线服务|原档或请求证据不一致则停止。计划提议有一次补问机会，字段仍冲突时报告 `Incomplete InvalidReply`，没有新档，也没有替代决定|

## 5. 接入新业务时检查什么

- [需要绑定](../../samples/Avls.MindLab/Archive/Needs.cs)使用本人已有的需要键和已授权端口。`PersonalValue.Wish` 只用于表达。关联按稳定标识建立，换措辞不会产生新的倾向。
- [取舍归因](../../samples/Avls.MindLab/Archive/IdentityEvidence.cs)只处理同一有限视野内的可执行手段。业务插件决定资格与实收。若有量纲须沿原尝试签发 `PersonalChange`。单纯看到现值改变不足以给本次行动记功。
- [长期投影](../../samples/Avls.MindLab/Archive/IdentityContinuity.cs)只读逻辑时间与个人证据。[主观表达](../../samples/Avls.MindLab/Archive/SelfConcept.cs)只说一项有依据的认识。原始身份、本人计划、技能与目标条件仍由各自原组件拥有。
- [MindPrompts](../../src/Avls.Life.Mind/MindPrompts.cs) 持有普通文本和补问措辞。[PlanningCharacter](../../src/Avls.Life.Conductor/PlanningCharacter.cs) 持有工具协议校验。不要把领域价值名称、行为脚本或提示模板写进通用 LLM 组件。

## 6. 最小可执行示例

在同一应用开放三项机会，其中两项服务于同一需要。示例固定前两次表态，以便核对真实执行之后能形成哪一层认识。示例不会直接写入任何心理状态。

```csharp
using Avls.Framework;
using Avls.Life.Mind;
using Avls.MindLab.Archive;
using Avls.Life.Projects;
using Avls.MindLab;

ProjectSpec[] items = [
    new("first", "校订标题", 1, 0, 98),
    new("second", "补写说明", 1, 62, 98),
    new("other", "整理收件箱", 1, 0, 98)
];
var profile = new RecordedProfile(
    [new("craft", "磨练本领", 100, 75), new("order", "保持整洁", 100, 75)],
    [new("craft", "projects", "first", 100, "advance", 5),
     new("craft", "projects", "second", 100, "advance", 5),
     new("order", "projects", "other", 100, "advance", 5)],
    Reactivity: 0, Planning: new(), Engagement: new() { Resumption = new() { Portfolio = new() } },
    Reflection: new(), Identity: new());
await using var app = LifeAssembly.Build(0, 0, profile: profile, projects: items);
await app.StartAsync();
await LifeAssembly.OrientAsync(app);
var driver = app.Client("director");
var actor = app.Client("actor");
IdentityView InspectSelf() => driver.Query(new("lc.mind.identity")).Result.ReadAs<IdentityView>();

foreach (var item in items.Take(2))
{
    var prepared = await driver.ExecuteAsync(new("lc.dm.prepare"));
    var view = actor.Query(new("lc.mind.observe")).Result.ReadAs<Observation>();
    if (!prepared.Result.GetBoolean() || !view.Text.Contains(item.Phrase))
        throw new InvalidOperationException("本轮未见原机会。");
    var answer = await actor.ExecuteAsync(new("lc.dm.intend"), new { turn = view.Turn, text = item.Phrase });
    if (answer.Status != CallStatus.Committed) throw new InvalidOperationException("意图未提交。");
    await app.AdvanceToAsync(app.Now);
    await driver.ExecuteAsync(new("lc.dm.reconcile"));
    var started = InspectSelf().Current ?? throw new InvalidOperationException("没有在办取舍。");
    await app.AdvanceToAsync(app.Now + TimeSpan.FromMinutes(1));
    await driver.ExecuteAsync(new("lc.dm.reconcile"));
    var state = InspectSelf();
    if (state.Recent[^1].Origin != started || state.Recent[^1].Change != 5)
        throw new InvalidOperationException("实收没有对应原尝试。");
    var self = state.Positions.Single(p => p.Value == "craft");
    Console.WriteLine($"完成 {self.Chosen} 次，近期 {self.Recent}，长期 {self.Core}");
    await app.AdvanceToAsync(app.Now + TimeSpan.FromSeconds(2));
}

var learned = InspectSelf().Positions.Single(p => p.Value == "craft");
if (learned.Supported != 2 || learned.Periods != 1 || learned.Recent <= 0 || learned.Core != 0)
    throw new InvalidOperationException("同一天的两次获益只能形成近期印象。");
```

本例两次的 `Recent` 依次为 0、5，`Core` 均为 0。跨期改变见[两次离开的完整归档](../evidence/mind/identity/choices.json)。

## 7. 验收与反例

|问题|可执行检查|
|---|---|
|同日重复、停止观察、跨日形成与反向演化|[IdentityContinuityTests](../../tests/Avls.Life.Mind.Tests/IdentityContinuityTests.cs) 按刻度检查边界、八期上限和长期变化摘要|
|价值迁移与熟悉程度|[IdentityTransferTests](../../tests/Avls.Life.Mind.Tests/IdentityTransferTests.cs) 对比更名、关联需要、记忆到期和明显偏弱的替代项|
|正反目标、超额进展、缺失凭据、无选择及不适|[IdentityEvidenceTests](../../tests/Avls.Life.Mind.Tests/IdentityEvidenceTests.cs) 通过真实插件投递和核对|
|澄清、搁置、插入行动、接续、放弃与途中取舍|[IdentityActionTests](../../tests/Avls.Life.Mind.Tests/IdentityActionTests.cs) 查最早窗口、原键、业务回执和投入|
|无效配置、关闭能力、零采纳、工具补问|[IdentityBoundaryTests](../../tests/Avls.Life.Mind.Tests/IdentityBoundaryTests.cs) 校验输入和回退边界|
|实测、归因、计量、续跑及防篡改|[verify_identity.py](../../tools/verify_identity.py) 从空实例重演，同时按可见机会和实际终态独立复算|

完成 Release 构建后，用以下命令离线核对。

```bash
dotnet test tests/Avls.Life.Mind.Tests -c Release --no-build --filter FullyQualifiedName~Identity
python -B tools/verify_identity.py
python -B tools/verify_examples.py
```

## 8. 版本与复现

2026-12-30，第十三阶段。新增可选 `Identity` 与第九版自主档案。以前的档案按原协议和模板重演，既有角色不会被补写成长经历。直接构造领域配置时，省略 `Identity` 即沿用原有策略。

以下三个命令分别创建前缀、续跑和重演。使用尚未占用的输出路径。在仓库根目录执行。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --recorded --minutes 115 --start 0 0 10800 --jobs docs/evidence/mind/identity/studio.input.json --profile docs/evidence/mind/identity/choices.input.json --rounds 3 --record TestResults/self-start.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --resume TestResults/self-start.json --away 3 27 --away 8 27 --rounds 9 --record TestResults/self-later.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay TestResults/self-later.json
```

每次 1–12 轮，第九版最多累计 48 轮。`--away N H` 在累计第 N 轮结束后离开 H 个逻辑小时，H 取 1–720。N 须递增且小于本次结束后的总轮数。首段记入 `Away`，之后为 `MoreAway`。只允许在 `TurnLimit` 且下一步是 `Mind` 时离开。在办等待表态的 `Reconsider` 可先正常续跑。世界仍继续演化，离开时间延长原终点，不给角色虚构行动或空白期印证。

真实运行在启动与续跑命令的 `--life` 后都加 `--live`，仅向进程提供 `DEEPSEEK_API_KEY`。先查看末段实际状态，再决定是否追加离开时段。在线会产生用量，角色选择和耗时可能不同。`--replay` 单独使用，不请求服务。协议要求在线续跑沿用原来源，即使有本地记录也不能替换尚未产生的新决定。
