# Mind 多项未完事务接入手册

> 这份文档记录历史机制，代码现位于 [MindLab 历史实现](../../samples/Avls.MindLab/Archive)。当前实现见[角色自主判断](../architecture/mind_subjective.md)。下文的旧配置类型现名为 `RecordedProfile`，仅在样例中使用。

## 1. 选择配置

|入口|适用范围|
|---|---|
|`--life --recorded`、`LifeAssembly.Integrating`|第十版。增加[价值形成与整合](mind_values.md)|
|`--identity`、`LifeAssembly.Evolving`|第九版。增加[长期价值观与人格连续性](mind_identity.md)|
|`--life --reflection`、`LifeAssembly.Reflective`|第八版。增加[自我反思与偏差校准](mind_reflection.md)|
|`--life --portfolio`、`LifeAssembly.Managing`|第七版。个人项目、多项保留、有限提取和动态调度|
|`--life --resumable`、`LifeAssembly.Resumable`|第六版。单项保留与接续|
|`--life --adaptive`、`LifeAssembly.Adaptive`|第五版。在办观察与中断|
|`LifeAssembly.Build()`|代码直接调用时保持基础装配，按需传入 `profile`|

`--recorded --profile` 依照输入配置确定协议。[装配检查](../../samples/Avls.MindLab/Archive/Needs.cs)会拒绝未授权的需要关联或无法实现的容量。只有 `Engagement.Resumption.Portfolio` 存在才启用多项认知。需要启用规划与在办观察，是否按量化条件判断收益由装配方选择。`--projects` 用于第七至十版。接续第三至第十版记录时直接使用原档内的配置和协议。

## 2. 调节个人特征

在 [RecordedProfile](../../samples/Avls.MindLab/Archive/Motivation.cs) 的 `Engagement.Resumption` 下设置 [PortfolioPolicy](../../samples/Avls.MindLab/Archive/Portfolio.cs)。

|字段|范围|默认值|含义|
|---|---|---|---|
|`Capacity`|1–4|3|最多能保留的未完投入。位置用完就不再提供新的暂停选项|
|`RecallWidth`|1–Capacity|2|每次最多提取几项。清醒程度和唤起水平还会影响实际注意宽度|
|`RetentionMinutes`|1–1440|20|无干扰、无复述时初始强度减半所需的逻辑分钟|
|`RecallThreshold`|1–90|35|自发回忆的最低强度。更低时须借线索唤回|

容量为 1 时请同时指定 `RecallWidth = 1`。未启用 `Reflection` 时这种配置仍使用第七版的遗忘、点名放弃和记录格式。要复现历史的第六版行为，使用 `--resumable` 或将 `Portfolio` 留空。单项提醒间隔、缓冲和收心负担沿用 [ResumptionPolicy](mind_resumption.md)。

## 3. 装配业务与需要

[ProjectSpec](../../src/Avls.Life.Projects/ProjectPlugin.cs) 每次装配 1–5 项独立目标。`Id` 是提供者内部的稳定主题，使用 1–24 个 ASCII 字母、数字、下划线或短横线。`Phrase` 是不重复的肯定式做法，最长 32 个 UTF-16 代码单元。`Minutes` 为 1–240 分钟，`AfterSeconds` 为首次定向后 0–86400 秒，`Salience` 为 1–100。开放同一刻的项目按 `Id` 排序。

`LifeAssembly.ForProjects(items)` 产生独立配置，为每条项目感知关联成长需要。可重写其 `Needs`、`Links` 和 `Engagement`。若同时提供配置和项目表，关联的 `Source` 须为 `projects`，`Topic` 须匹配项目 ID，做法键为 `advance`。也可以不为某一项配置需要。实际开放并不保证会进入注意。

需要自己的提供者时，继续使用[参与计时](mind_participation.md)。支持多位置需同时启用中断和接续。提供者独立公布原键、投入、期限及终态，针对每项真实目标独立验收。不要把整份待办清单直接注入模型，也不要在认知模块判断做法名称。

## 4. 读取一次决定

```mermaid
sequenceDiagram
    participant D as 受信驱动
    participant M as Mind
    participant R as 角色
    participant C as DM 和 Activity
    participant P as 提供者
    D->>C: 核对已有安排
    C->>M: 当前机会和实际参与
    M->>R: 有限视野和可能的先后顺序
    R->>C: 本轮本人表态
    C->>M: 消费对应窗口
    C->>P: 核对原目标和会话
    P-->>C: 已投入和实际终态
    D->>M: 只读核查 portfolio
```

从 `director` 读取 `lc.mind.portfolio`。`actor` 只读 `lc.mind.observe`，通过 `lc.dm.intend` 提交一句话。调用 `MindSession` 时由会话完成这些交接。

- `Pending` 是查询时刻的状态。`Last.Ranked`、`Last.Visible`、`Last.Reminded`、`Last.Order` 分别表示当时的竞争、可辨认对象、真正复述和可行顺序。它们的数量可以不同。
- `LatestFirst` 只适用于该次至少含两项的顺序。`AfterCurrent` 为空值时缺少估计依据，空数组表示评估后没有一项能排进去。
- `Recent` 最多保留十六次变动。跨段追踪时用 `OperationKey`、`FromTurn`、`Pauses` 和时刻对账。`lc.mind.resumption` 只保留最近一次变化，不能据此统计有几件事。
- `projects.audit` 的 `Offered` 是实际仍开放的项目，包含可能正在做的项目。`Finished` 才是成功凭据。余额与学习另核 `commerce.audit` 和 `lc.mind.valuation`。

## 5. 本人可作的选择

途中窗口只对手头这一项表态。`ActionChoice.Continue` 继续，`ActionChoice.Interrupt` 主动中断，`CanPause` 为真时另可用 `ActionChoice.Pause` 保留进度。规划角色仍用已有的 `weigh` 工具。要接回某一项，等普通窗口真正展示它，重新选择其做法。自由表达由独立 DM 解释，若提出建议则另行确认。

彻底丢掉一份保留进度时，只在普通、未待确认的窗口独立提交 `ActionChoice.DiscardFor(当轮唯一做法)`。未指明对象、对象已不可见、混入另一个动作、试图凭旧序号放弃，都不能释放进度。`回想一下` 可以请求下一轮回顾。回顾只改变提取机会。

## 6. 可执行的双事务检查

下面用受控表态建立两个原投入。三条线索分时出现，验证前两条在同一提供者内独立暂停，第三条只引起观察。没有直接写入记忆、进度或结算。真实角色可以有不同决定。

```csharp
using Avls.Framework;
using Avls.Life.Mind;
using Avls.MindLab.Archive;
using Avls.Life.Projects;
using Avls.MindLab;

ProjectSpec[] items = [
    new("alpha", "整理底稿", 12, 0, 96),
    new("beta", "校阅草案", 6, 30, 96),
    new("gamma", "绘制草图", 9, 60, 96)
];
var profile = LifeAssembly.ForProjects(items) with
{
    Breadth = 4,
    Engagement = new(QuietSeconds: 4) { Resumption = new() { Portfolio = new(2, 2, 20, 35) } }
};
await using var app = LifeAssembly.Build(0, 0, profile: profile, projects: items);
await app.StartAsync();
await LifeAssembly.OrientAsync(app);
var origin = app.Now;
var driver = app.Client("director");
var actor = app.Client("actor");

async Task Choose(string answer)
{
    var prepared = await driver.ExecuteAsync(new("lc.dm.prepare"));
    var view = actor.Query(new("lc.mind.observe")).Result.ReadAs<Observation>();
    if (!prepared.Result.GetBoolean() || view.Turn == 0 ||
        (answer == ActionChoice.Pause ? !view.CanPause : !view.Text.Contains(answer)))
        throw new InvalidOperationException("当轮没有这项选择。");
    var response = await actor.ExecuteAsync(new("lc.dm.intend"), new { turn = view.Turn, text = answer });
    if (response.Status != CallStatus.Committed) throw new InvalidOperationException("表态未提交。");
}

for (int index = 0; index < 2; index++)
{
    await Choose(items[index].Phrase);
    await app.AdvanceToAsync(app.Now);
    await driver.ExecuteAsync(new("lc.dm.reconcile"));
    await app.AdvanceToAsync(origin + TimeSpan.FromSeconds((index + 1) * 30));
    await Choose(ActionChoice.Pause);
    await app.AdvanceToAsync(app.Now + TimeSpan.FromSeconds(2));
}
var snapshot = driver.Query(new("lc.mind.portfolio")).Result.ReadAs<PortfolioView>();
var audit = driver.Query(new("projects.audit")).Result.ReadAs<ProjectView>();
var saved = snapshot.Pending.OrderBy(t => t.Work.FromTurn).Select(t => t.Work.Saved);
if (!saved.SequenceEqual(new long[] { 30 * TimeSpan.TicksPerSecond, 28 * TimeSpan.TicksPerSecond }) ||
    snapshot.Pending.Select(t => t.Work.OperationKey).Distinct().Count() != 2 || audit.Finished.Length != 0)
    throw new InvalidOperationException("保留时间或原尝试不符。");
Console.WriteLine($"独立保留 {snapshot.Pending.Length} 项，实际完成 {audit.Finished.Length} 项。");
```

## 7. 重放和分段

在仓库根目录构建 Release 后执行下列命令。写入档案时选用不存在的文件名。前三条分别验证两项同时存在、提取困难和需要唤回。后两条以离线探针重建一组对照的前 24 轮。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/portfolio/live-pair.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/portfolio/live-forgotten.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/portfolio/live-recalled.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --recorded --start 44 119 120 --minutes 90 --projects docs/evidence/mind/portfolio/personal-projects.input.json --profile docs/evidence/mind/portfolio/interests.input.json --rounds 12 --record first.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --resume first.json --rounds 12 --record more.json
```

每次新增 1–12 轮。第七至十版累计上限为 48 轮，旧版续跑限 24 轮。`--resume` 在新应用先重演整份记录，确认全部一致后才允许新增。每 12 轮离线恢复隔开服务计量窗口，重演结束后偏移固定。真实请求仍由原单调时钟计量。模型历史和档案大小限制没有随轮数放宽。

## 8. 排查和验收

|现象|先检查|
|---|---|
|有原进度却看不到做法|看 `Dormant`、`Cue`、`Recalled`、实际焦点与 `Visible`。同时检查同名歧义和业务版本|
|有建议却没有开始|核对普通决定、语义确认、原授权和 Activity 资源。`ResumeBlocked` 仍保留原尝试|
|反复搁置又返回|看途中 `Best.Reversals` 和 `DelayCost`。该项只调整主观判断，不能替本人取消一次选择|
|后台丢失没有出现在前台结果|核对 `Recent` 的各个原键。DM 可先处理多份过期，再交付同刻的前台完成|
|有提示却没有收入|只有业务结算能够改变余额。按 `FromTurn` 检查学习归属和有效时长|

运行 `python -B tools/verify_portfolio.py` 从零检查第七版档案。运行 `python -B tools/verify_examples.py` 编译并执行手册代码。具体输入、实测计量和已知边界见[验收报告](mind_portfolio_report.md)。
