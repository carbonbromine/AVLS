# Mind 价值观自主形成、冲突与整合接入手册

> 这份文档记录历史机制，代码现位于 [MindLab 历史实现](../../samples/Avls.MindLab/Archive)。当前实现见[角色自主判断](../architecture/mind_subjective.md)。下文的旧配置类型现名为 `RecordedProfile`，仅在样例中使用。

## 1. 装配与职责

要观察一个人如何学会在两件事之间安排轻重，请从 [RecordedProfile](../../samples/Avls.MindLab/Archive/Motivation.cs) 和 [FormationPolicy](../../samples/Avls.MindLab/Archive/ValueDevelopment.cs) 开始。领域设计见[机制说明](../architecture/mind_values.md)。实测数据、控制组和失败分支见[验收报告](mind_values_report.md)。

```mermaid
flowchart LR
    P[RecordedProfile] --> M[RecordedMindPlugin]
    B[感觉和机会的所有者] --> M
    M --> W[本人的观察窗口]
    W --> H[表态与可选便签]
    H --> D[DM 解释及确认]
    D --> A[Activity]
    A --> B
    B --> E[个人结果核对]
    E --> M
    M --> Q[导演按提交版本读取两份诊断]
```

- 直接调用 `LifeAssembly.Build()` 保持基础装配。要开启完整样例，传入 `profile: LifeAssembly.Integrating, prompts: MindPrompts.ExplicitPlanFields`。在线语义解释还需 `semantic: true` 以及独立的角色、DM 通道。
- 自己装配领域时，启用 `Formation` 需要 `Identity`、`Reflection`、`Engagement` 和 `Planning`。`Criteria` 只在需要核对实际量化缺口时配置。第十版样例另沿用第七版起的多项事务配置。领域的最小示例见第 6 节。
- `--life --recorded` 使用第十版。`--life --identity` 保留第九版，`--life --reflection` 保留第八版。自带 `--profile` 时按配置实际字段选择协议。只有提供 `Formation` 才会开启新机制。新旧档案分别采用原有工具形状和模板。
- 业务插件仍独占资格、状态和个人回执。`actor` 只获得主观观察和意图入口。`director` 能读取诊断，不能把长期取向当成下一步的授权。

## 2. 设置参数与对照

下面是可合并到第九版配置根对象的新增字段。完整输入可直接使用[兼顾实验](../evidence/mind/values/integration.input.json)。

```json
{
  "Formation": {
    "Influence": 80,
    "ReturnHours": 6,
    "MinimumPressure": 30
  }
}
```

|字段|默认及合法范围|作用|
|---|---|---|
|`Formation.Influence`|80，0–100|控制新原则参与权衡的力度。0 保留观察和学习，关闭新机制的评分、表达、命名、规划调整和重复确认后的重新考虑|
|`Formation.ReturnHours`|6，1–24|先前获益到另一项获益的最长间隔。到期瞬间已失效|
|`Formation.MinimumPressure`|30，20–80|有效需要双方各自的最低关联压力。另要求差值不超过 25|
|`Identity.MemoryDays`|30，3–90|可用于新印证的近期时长，至少等于所需期数|
|`Identity.AgreementDays`|2，2–5|形成或调整方向需要几个连续同类完整观察期|
|`Identity.Values`|缺省按各项需要给出自我认识的起点|可以合并或不覆盖某些需要。新原则仍从空集合开始|

删除 `Formation` 可复用原行为和档案结构。只想比较行为影响时，保留相同配置并仅将 `Formation.Influence` 设为 0。`Identity.Influence` 独立控制已有的自我认识。不要同时调整两处。

## 3. 从诊断还原一次经历

用 `ValueDevelopment.Read(driver)` 读取完整对照。`lc.mind.values` 返回当前的 `ValueState`，`lc.mind.value_decision` 返回当时的 `ValueDecision`。单次契约最多 65,536 字节。两个接口分别传输，均只授予 `director`。两次读取必须同一提交版本、同一逻辑时刻且都成功，否则抛出 `InvalidOperationException`。若有并发提交，在稳定边界重新读取两份。第十版档案仍以完整的 `Values` 保存这次对照。

先按时间区分四份信息。所有绝对时刻都是模拟时钟的 `TimeSpan` 刻度。

|字段|含义与核对办法|
|---|---|
|`Last`|上一个**已消费**窗口实际使用的判断。`Turn` 和 `At` 属于决定时刻。`Watching` 是途中表态，`Guarded` 是强烈唤起或不适保护。刚开窗、暂存便签和重读都不会消费它|
|`Current`|正在投入的尝试及其最初的 `Chosen`、`Foregone` 和 `Claim`。提议与实际发起可分别在 `Turn` 和 `FromTurn`。搁置期间随原事项保留，接续沿用原键|
|`Recent`|本人真正尝试过的近期取舍，最多八条。`Basis`、`Change` 表示结果和量纲。`ReturnedFor` 指向被补足的原尝试键|
|`Principles`|按查询时刻 `At` 投影的候选或已形成原则。与 `Last.Principles` 不同，允许包含本轮后来才发生的结算、命名或时间闭合|

`Origin == null` 表示仍在积累经历。形成后用 `Origin.Last` 识别本人的这条原则。`Revision` 是最近真实改变。`Periods` 是尚保留的期数，`Agreement` 是已闭合的连续同类期数。`Pattern` 取 `Left`、`Right`、`Together`、`Mixed`、`LeftSetback`、`RightSetback`、`Setback` 或空串。`Pending` 是一份有期限的牵挂，`Reconsidering` 表示近期证据使原看法暂时减弱。

每个需要对至多八期，一人最多二十八对。没有新证据也会按时钟计算过期。`Last` 作为原决定快照仍可含当时有效的旧依据，不能把它理解成此刻仍可使用的记忆或权限。

## 4. 读懂冲突、计划与本人命名

`Last.Options` 是真正入选的直接手段。`Last.Conflicts` 每组含左右需要、双方压力、相关原则键与以下量。左侧按键序决定，正数倾向左侧。

|字段|解释|
|---|---|
|`Reason`|`Open` 尚无主张，`Priority` 已有先后倾向，`Balance` 当前力求兼顾，`Return` 回头顾及另一方，`Reconsider` 近期证据使其犹豫|
|`Prior`|既有取向左减右的相对差，包含初始偏重|
|`Proposed`|新原则打算给左边加的分数，右边取相反数|
|`Overlap`|旧习得偏移已经同时覆盖的同向分量。原锚点不参与抵扣|
|`Shift`|`Proposed − Overlap`，仍需与其他相关原则合并|
|`Last.Adjustments`|每项需要记录参与的原则数、净调整 `Points` 和分歧 `Divided`。`Prior` 是两端差，`Points` 是单端值，不能直接相加|

自动建议若从 `Repeat` 变成 `LeaveRoom`，只保留可行的第一步，随后重新评估。角色自己确定的 `Personal` 计划不被这条规则截短。若重复确认没有进展，重新开放普通选择不会下发额外行动。

[角色工具](../../src/Avls.Life.Conductor/PlanningCharacter.cs)只在 `MindDesk.CanName` 为真时为 `arrange` 增加必填字符串 `title`。可以提交空串表示暂不命名，进入领域后为空引用。有效名字长 2–18 个字符，只允许字母、汉字等 `char.IsLetter` 字符及中间单空格。`PriorityToName` 提供侧重的具体愿望。其他窗口必须省略 `title`，误带空串时可按原工具补交一次，不接受越权的非空名称。

`lc.mind.stage_note` 暂存原轮号、完整表态与 `ThoughtNote`。重复相同请求幂等，改写冲突，错误字段、失效窗口与未经邀请的命名均拒绝。消费原句时要再核对形成依据和当前修订。拒绝命名后至少隔一个逻辑日才再邀请。提示定义归 [MindPrompts](../../src/Avls.Life.Mind/MindPrompts.cs)，编排器不自行推断价值方向。

## 5. 对接新的世界对象

1. 在真正拥有业务状态的插件发布有版本和时限的机会，提供本人能够理解的表述。在配置用 `Source / Topic / Option` 关联到对应需要。不能通过文字匹配把角色没见到的事情带进来。
2. 直接路线要能唯一归因。具有多个需要关联的同一做法仍可用于一般规划，但不会强行归为某次两难的一端。相同需要的新手段只要条件合格，即可继承有关这对需要的原则。
3. 涉及真实指标时，用同一尝试的 `PersonalChange` 表达实际前后变化。未拿到有效结果只能记未核实。内在缓解只表示本人体验，不能代替外部业务指标。
4. 记录 `Values.Last`、DM 的提议与确认、活动尝试键和最终结果。要测试迁移，仅更换方法，保留两项需要及可比压力。要测试适用边界，换掉另一项需要或令其不再可行。
5. 调参时同时看角色的实际决定、业务结果和下一次取舍。`Voice` 及名称仅帮助阅读。自由生成的两条不同轨迹无法单独证明某一分量造成了差异。

## 6. 两组完整取舍的可执行示例

这里固定四次表态，演示即使只配置一项笼统的个人价值，两项需要也会逐渐形成兼顾关系。每次都走实际插件、投入与核对，没有直接写心理状态。为简洁起见，本例采用内在缓解指标。原始收入仍由 Commerce 结算。

```csharp
using Avls.Framework;
using Avls.Life.Mind;
using Avls.MindLab.Archive;
using Avls.MindLab;

var profile = new RecordedProfile(
    [new("skill", "掌握技巧", 100, 74), new("reserve", "留好储备", 100, 73)],
    [new("skill", "commerce", "desk", 100, "practice", 5),
     new("reserve", "commerce", "desk", 100, "work", 5)],
    Reactivity: 0, Planning: new(), Engagement: new(), Reflection: new(),
    Identity: new(Values: [new("everyday", "过好每一天", ["skill", "reserve"])]),
    Formation: new());
await using var app = LifeAssembly.Build(0, 0, profile: profile,
    jobs: [new("notes", "笔记校正", "校对", 0, 2, 2, 500)]);
await app.StartAsync();
await LifeAssembly.OrientAsync(app);
var driver = app.Client("director");
var actor = app.Client("actor");
ValueDevelopment ReadValues() => ValueDevelopment.Read(driver);

for (int day = 1; day <= 2; day++)
{
    foreach (string phrase in new[] { "练习校对", "做一份笔记校正" })
    {
        await driver.ExecuteAsync(new("lc.dm.prepare"));
        var view = actor.Query(new("lc.mind.observe")).Result.ReadAs<Observation>();
        if (!view.Text.Contains(phrase)) throw new InvalidOperationException("当前没有这条路。");
        var sent = await actor.ExecuteAsync(new("lc.dm.intend"), new { turn = view.Turn, text = phrase });
        if (sent.Status != CallStatus.Committed) throw new InvalidOperationException("表态没有提交。");
        await app.AdvanceToAsync(app.Now);
        await driver.ExecuteAsync(new("lc.dm.reconcile"));
        var started = ReadValues().Current ?? throw new InvalidOperationException("没有在办的取舍。");
        await app.AdvanceToAsync(app.Now + TimeSpan.FromMinutes(2));
        await driver.ExecuteAsync(new("lc.dm.reconcile"));
        var actual = ReadValues().Recent.Last();
        if (actual.Trade != started || actual.Basis != "Relieved" || actual.Change != 5)
            throw new InvalidOperationException("结算和原取舍不符。");
        await app.AdvanceToAsync(app.Now + TimeSpan.FromSeconds(2));
    }
    var pair = ReadValues().Recent;
    if (pair[^1].ReturnedFor != pair[^2].Trade.OperationKey)
        throw new InvalidOperationException("两次独立的结果没有相互印证。");
    await app.AdvanceToAsync(app.Now + TimeSpan.FromHours(27));
    var principle = ReadValues().Principles.Single();
    if (principle.Care != day - 1 || (principle.Origin is not null) != (day == 2))
        throw new InvalidOperationException("原则形成时间不符。");
    Console.WriteLine($"闭合 {principle.Agreement} 期，兼顾程度为 {principle.Care}");
}
```

示例输出依次为“闭合 1 期，兼顾程度为 0”和“闭合 2 期，兼顾程度为 1”。[手册检查](../../tools/verify_examples.py)会提取、编译并运行这段代码。

## 7. 验收与反例

|应当验证的性质|可执行检查|
|---|---|
|八项需要、二十八对已命名关系和十六种做法同时出现|[容量与跨轮确认](../../tests/Avls.Life.Mind.Tests/ValueFormationCapacityTests.cs)|
|配置、关闭与旁观、急迫保护|[边界](../../tests/Avls.Life.Mind.Tests/ValueFormationBoundaryTests.cs)|
|实际收益、量纲、唯一替代项、重复无效|[证据](../../tests/Avls.Life.Mind.Tests/ValueFormationEvidenceTests.cs)|
|观察期、牵挂到期、反转和反例|[演变](../../tests/Avls.Life.Mind.Tests/ValueFormationGrowthTests.cs)|
|新路线迁移、不同关系的冲突与其他条件|[决定](../../tests/Avls.Life.Mind.Tests/ValueFormationDecisionTests.cs)|
|旧依据抵扣、自动计划及途中压力|[整合](../../tests/Avls.Life.Mind.Tests/ValueFormationResolutionTests.cs)|
|提议、搁置接续与主动终止|[行动](../../tests/Avls.Life.Mind.Tests/ValueFormationActionTests.cs)|
|名称权限、拒绝、含义变化和原始工具记录|[命名](../../tests/Avls.Life.Mind.Tests/ValueFormationNameTests.cs)|
|反复澄清、紧急注意和真正确认|[重新考虑](../../tests/Avls.Life.Mind.Tests/ValueFormationReconsiderationTests.cs)|
|从零重演、独立复算、对照及拒绝篡改|[verify_values.py](../../tools/verify_values.py)|
|两条长时轨迹，共 720 次决定，逐轮复算疑虑和长期变化|[verify_values_long.py](../../tools/verify_values_long.py) 在隔离目录编译并运行[长时探针](../../tools/probes/ValueHistory.cs)|

在仓库根目录完成 Release 构建后，可离线运行以下命令。

```bash
dotnet test tests/Avls.Life.Mind.Tests -c Release --no-build --filter FullyQualifiedName~ValueFormation
python -B tools/verify_values.py
python -B tools/verify_examples.py
# 可选长时验收，重用本机已安装的 SDK 和测试依赖
python -B tools/verify_values_long.py
```

## 8. 第十版档案及分段复现

2026-12-31，第十四阶段。新增 `Profile.Formation` 和每段 `Values`，保留第九版离开选项与原协议回放。以下三条命令使用新文件名，创建四轮前缀、追加八轮，再从空应用重建。结果应与[十二轮整跑](../evidence/mind/values/integration.json)逐字段一致。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --recorded --minutes 115 --start 0 0 10800 --jobs docs/evidence/mind/identity/studio.input.json --profile docs/evidence/mind/values/integration.input.json --rounds 4 --record TestResults/values-first.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --resume TestResults/values-first.json --away 4 27 --away 8 27 --rounds 8 --record TestResults/values-both.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay TestResults/values-both.json
```

每次新增 1–12 轮，第十版累计至多 48 轮。`--away N H` 使用累计轮数和 1–720 逻辑小时，按 N 递增。只能在下一步为 `Mind` 时离开，不能倒改已有间隔。`--resume` 要求原来源一致，原段达到轮数上限且下一步为 `Mind` 或 `Reconsider`。先从空实例核对全部前缀，再继续新决定。单份记录不能超过 4,000,000 字节。

实际在线启动及续跑均在 `--life` 后加 `--live`，进程读取 `DEEPSEEK_API_KEY`。会产生模型用量，不能预先保证下一步状态或轮数。`--replay` 单独使用，复用已核对的模型响应，无需联网或密钥。
