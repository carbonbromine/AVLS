# Mind 自我反思与偏差校准接入手册

> 这份文档记录历史机制，代码现位于 [MindLab 历史实现](../../samples/Avls.MindLab/Archive)。当前实现见[角色自主判断](../architecture/mind_subjective.md)。下文的旧配置类型现名为 `RecordedProfile`，仅在样例中使用。

## 1. 选择装配方式

|入口|启用的能力|
|---|---|
|`--life --recorded` 或 `LifeAssembly.Integrating`|第十版，加入[价值形成与整合](mind_values.md)|
|`--identity` 或 `LifeAssembly.Evolving`|第九版，在反思基础上增加[自我概念、人格连续性与长期价值观](mind_identity.md)|
|`--life --reflection` 或 `LifeAssembly.Reflective`|第八版，包含多项未完事务和个人反思。初始没有任何反思证据|
|`--life --portfolio` 或 `LifeAssembly.Managing`|第七版，[多项未完事务](mind_portfolio.md)，不启用反思|
|`--life --resumable` 或 `LifeAssembly.Resumable`|第六版，[单项接续](mind_resumption.md)|
|`LifeAssembly.ForProjects(items)`|按自定义项目建立关联。需要反思时加 `with { Reflection = new() }`|
|`LifeAssembly.Build()`|代码直接调用继续沿用基础装配。通过 `profile` 明确传入配置|

在 [RecordedProfile](../../samples/Avls.MindLab/Archive/Motivation.cs) 上设置 `Reflection`。核心装配要求已启用 `Planning` 与 `Engagement`，可单独用来校准成败与耗时。要学习量化回报，需配置[计量线路](mind_value.md)。学习折返和提取另需多项记忆。MindLab 的第八、九版自主运行统一要求 `Engagement.Resumption.Portfolio`。

## 2. 配置个人倾向

```json
{
  "Reflection": {
    "MemoryDays": 14,
    "MinimumSamples": 2,
    "Adaptation": 80,
    "Optimism": 0
  }
}
```

上方只展示新增部分。可直接装配的整份输入见[个人配置](../evidence/mind/reflection/judgment.input.json)。

|字段|范围|作用|
|---|---|---|
|`MemoryDays`|1–90|反思凭据的逻辑寿命。到期不再参与判断。和 `Planning.MemoryDays` 分开控制|
|`MinimumSamples`|2–6|同类、同量纲中权重大于零的独立样本下限。一个人反复想到一件事不会多算|
|`Adaptation`|0–100|采纳经验的强度。零时继续记录与核误，关闭据此产生的修正与反思原话|
|`Optimism`|−30–30|进入判断前的完成把握偏移，单位为百分点。用来模拟个体起点差异，不代表有经验|

做严格的无干预对照时同时设 `Adaptation = 0` 和 `Optimism = 0`。只改变前者会保留原有个人倾向。想继续使用旧协议，省略整个 `Reflection`。不要在输入里预填成功率、已完成结果或自评历史。

## 3. 读取证据

```mermaid
sequenceDiagram
    participant D as 受信驱动
    participant M as Mind
    participant R as 角色
    participant S as DM 与提供者
    D->>S: 准备一次思考或在办取舍
    S->>M: 当前个人感知
    M-->>R: 有限的主观判断和可选做法
    R->>S: 本人表达意图
    S->>M: 消费相应窗口
    S->>M: 实际尝试开始后绑定预测
    S->>M: 核实原尝试的结果
    D->>M: 查询 lc.mind.reflection
    M-->>D: Last、Current 与 Recent
```

[ReflectionView](../../samples/Avls.MindLab/Archive/Reflection.cs) 由 `director` 查询，时刻为绝对逻辑刻度。`actor` 沿用 `lc.mind.observe` 与 `lc.dm.intend`。`lc.mind.reflect` 是既有交接事务，不能用它注入自评样本。

|字段|核对方法|
|---|---|
|`At`、`Retained`|当前查询时刻与仍有效的总条数。档案每段按 `Run.Now` 对齐|
|`Last`|最后实际消费的窗口。用 `Turn`、`At` 和 `Watching` 区分普通选择与在办表态，尚未消费时可为空|
|`Last.Findings`|按 `Aspect` 与可空的 `Need` 区分。`Error` 是相对原判断的加权误差。`Improved`、`Worsened` 分别统计调整后更接近、更远的次数|
|`Last.Voice`|当时进入角色体验的自我评价。有依据也可以暂时不说。实际取舍仍查 `Decision.Intention` 和 `Latest.Stage`|
|`Current`|尚在前台的原始预测。用 `FromTurn`、`OperationKey` 对账。搁下时前台为空，接回后比较原始内容|
|`Recent`|最近六条个人证据。`Baseline`、`Prediction`、`Observed` 为原估计、修正后估计与观察结果。`Expected`、`Spent`、`Away` 以刻度记录耗时。`Yield` 内三项按目标的原始单位记录|

## 4. 沿一次调整核账

1. 在 `Parts[i].Reflection.Last` 读取本人当时的判断。段末可能已有刚收到的新结果，不能把同段 `Recent` 全部倒填为决策依据。
2. 用 `Valuation.Choices` 核对做法经验、`Confidence` 和剩余次数。`BudgetedDelta` 缺省即沿用 `Delta`。二者都不会直接改变 `Readings` 或账户。
3. 从 `Purpose.Route`、`Steps`、`Goals[].ReviewAt` 检查计划。`OneStep` 只试一步，`Personal` 保留本人写定的安排。缺口清零须有实际读数。
4. 途中先看 `Run.Events[].Watch` 的 `Turn`。零表示本地处理。只有实际进入新表态的记录才对应新的 `Last`。核对中断时要看相邻段的 `Latest`，不能凭一次建议判断行动已经停止。
5. 接回后，用原键核对 `Portfolio`、当前预测和最终凭据。`Away` 只进个人耗时比较。有效劳动仍查提供方，按 `FromTurn` 回到最初决定。
6. 下一次选择按时间、情境和新证据重算。误差越大不一定修正越大，还要看新鲜程度、相反样本和之前的修正是否可靠。

## 5. 接入新业务

向 [Mind](../../samples/Avls.MindLab/Archive/MindPlugin.cs) 申明端口、需要和关联，再由 DM 装配已有的受信动作。只有个人可感知的机会才能作为选择。若仅希望学习时间，请在允许的端口发布原始估时。若还能观察实际收益，须由业务方在同一原键、做法、对象、正确前值和版本上发布 `PersonalChange`。先提交业务效果，再由 DM 核实。缺失、撤销和无关变动不能合成零收入。

判断类别和证据来源的完整对应关系见[架构说明](../architecture/mind_reflection.md)。接入自定义行业无需增加行为名称判断或修改 LLM Agent。装配方决定哪些结果可被个人感知，模型仍可不同意本次建议。

## 6. 可执行示例

依次开放三项陌生项目。固定表态只用于比较三次选择前的预测。开始和完成都经过正式业务插件，示例中不写入心理状态。第三次开始前只有两份完成证据，段末才看到第三份。

```csharp
using Avls.Framework;
using Avls.Life.Mind;
using Avls.MindLab.Archive;
using Avls.Life.Projects;
using Avls.MindLab;

ProjectSpec[] items = [
    new("one", "核对目录", 1, 0, 98),
    new("two", "校阅题注", 1, 62, 98),
    new("three", "清点图册", 1, 124, 98)
];
var profile = LifeAssembly.ForProjects(items) with { Breadth = 4, Reflection = new() };
await using var app = LifeAssembly.Build(0, 0, profile: profile, projects: items);
await app.StartAsync();
await LifeAssembly.OrientAsync(app);
var driver = app.Client("director");
var actor = app.Client("actor");
ReflectionView Inspect() => driver.Query(new("lc.mind.reflection")).Result.ReadAs<ReflectionView>();

foreach (var item in items)
{
    var prepared = await driver.ExecuteAsync(new("lc.dm.prepare"));
    var view = actor.Query(new("lc.mind.observe")).Result.ReadAs<Observation>();
    if (!prepared.Result.GetBoolean() || !view.Text.Contains(item.Phrase))
        throw new InvalidOperationException("当前没有看见这项机会。");
    var result = await actor.ExecuteAsync(new("lc.dm.intend"), new { turn = view.Turn, text = item.Phrase });
    if (result.Status != CallStatus.Committed) throw new InvalidOperationException("表态未提交。");
    await app.AdvanceToAsync(app.Now);
    await driver.ExecuteAsync(new("lc.dm.reconcile"));
    var forecast = Inspect().Current ?? throw new InvalidOperationException("没有实际开始。");
    Console.WriteLine($"{view.Turn} 轮，原把握 {forecast.Baseline}，本次把握 {forecast.Confidence}");
    await app.AdvanceToAsync(app.Now + TimeSpan.FromMinutes(1));
    await driver.ExecuteAsync(new("lc.dm.reconcile"));
    await app.AdvanceToAsync(app.Now + TimeSpan.FromSeconds(2));
}

var end = Inspect();
var beforeThird = end.Last!.Findings.Single(f => f.Aspect == "TimedCompletion");
if (beforeThird.Samples != 2 || beforeThird.Adjustment <= 0 ||
    end.Recent.Count(s => s.Aspect == "TimedCompletion") != 3 || end.Current is not null)
    throw new InvalidOperationException("预测时点与事后证据不符。");
```

实际输出的三次把握为 50、50、66。保持证据来源不变把 `Adaptation` 设为零，第三次也只采用原判断。手册的最后一个断言针对开启调整的装配。

## 7. 分段、重演与实测

从仓库根目录先完成 Release 构建。以下重演会核对完整决策和真实业务结果，不需要联网。后两条离线命令创建新档，运行前请为每次输出选一个尚未使用的文件名。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/reflection/live-adjust.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/reflection/live-control.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/reflection/live-carry.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --reflection --minutes 50 --away 6 24 --rounds 12 --record TestResults/reflect-a.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --resume TestResults/reflect-a.json --rounds 12 --record TestResults/reflect-b.json
```

每次增加 1–12 轮。第七至十版累计至多 48 轮。`--resume` 只接续仍有时间且停在可继续思考的 `TurnLimit` 原档。应用先空载重建并逐段比较，再进入新增部分。只允许原来源，参数和配置沿用原记录。第九版起还可[追加将来的离开时段](mind_identity.md)。重演失败、目标文件已存在、配置字段重复均须停止。

以下一条会产生实际 API 用量。仅在服务进程已配置 `DEEPSEEK_API_KEY` 时执行。不要把密钥放入命令参数、角色设定或档案。另选 `audit.input.json` 做仅观察对照，或 `doubt.input.json` 比较初始把握。在线新增要继续带 `--live`，每次使用新文件名。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --recorded --live --minutes 45 --rounds 9 --start 0 0 965 --projects docs/evidence/mind/reflection/projects.input.json --jobs docs/evidence/mind/reflection/jobs.input.json --profile docs/evidence/mind/reflection/judgment.input.json --record TestResults/reflect-live.json
```

## 8. 排查和验收

|现象|核对位置|
|---|---|
|看见误差但没有调整|同组内有效样本数、年龄和个人采纳率。调小的整数结果可能为零|
|做成了却仍建议多做几次|完成与回报分别学习。比较原收益、预算、实收和条件缺口|
|接回后估计与当下选择不一致|`Current` 属于原尝试。后来重新估算的 `Choices` 只用于当前取舍|
|多了一次暂停|检查 `Best.DelayCost`、`Pause.Advantage` 和边界。提高自信有时会造成额外折返|
|一次没想起就没有提取证据|仍未唤起的事项没有进入本人视角。只对消费过的复述记账|
|实测停在 `InvalidMeaning`|本段解释未完成。保留已验证的旧档单独核算失败段调用，不用离线回答替代|

```bash
dotnet test tests/Avls.Life.Mind.Tests -c Release --no-restore --filter FullyQualifiedName~Reflection
python -B tools/verify_examples.py
python -B tools/verify_portfolio.py
python -B tools/verify_reflection.py
```

[第十二阶段验收](mind_reflection_report.md)记录了各对照组的实际用量、已知局限以及能推翻错误判断的测试。
