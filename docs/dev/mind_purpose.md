# Mind 自主目标、计划、学习与习惯开发手册

> 这份文档记录历史机制，代码现位于 [MindLab 历史实现](../../samples/Avls.MindLab/Archive)。当前实现见[角色自主判断](../architecture/mind_subjective.md)。下文的旧配置类型现名为 `RecordedProfile`，仅在样例中使用。

## 1. 选择策略与装配入口

先看[架构说明](../architecture/mind_purpose.md)。每个实例代表一名角色。角色配置属于装配方，个人经历由本实例的 Mind 维护。没有新消息时，受信驱动用 `lc.dm.next` 判断何时需要开窗。

```mermaid
sequenceDiagram
    participant D as DM
    participant M as Mind
    participant C as 角色与工具
    participant W as Activity 和提供者
    D->>M: wake 只读试算
    D->>M: open
    M->>M: 接受本人反馈并更新经验
    M->>M: 选择注意、形成目标、复盘可行步骤
    M-->>C: 感受、挂念和可编辑的计划
    C-->>D: 表达本轮决定
    D->>M: take 消费本轮并核销到期复盘
    opt 实际选择了当下可用的做法
        D->>W: 单步委托
        W-->>D: 原键交接
        D->>M: reflect 等候下次清醒开窗
    end
```

|入口|启用内容|自主样例证据|
|---|---|---|
|`LifeAssembly.Build()` 或 `--life --baseline`|基础注意、回忆、个人便签和明确推迟的打算|第一版|
|`LifeAssembly.Disposition` 或 `--life --motivation`|另加需要竞争、情绪、注意转移|第二版|
|`LifeAssembly.PlanningOnly` 或 `--life --planning`|另加长期方向、滚动计划、做法预期与情境习惯|第三版|
|`LifeAssembly.Intentional` 或 `--life --valuation`|另加[行动价值、实收学习和独立达标条件](mind_value.md)|第四版|
|`LifeAssembly.Adaptive` 或 `--life --adaptive`|另加[行动中的感知、取舍和重规划](mind_interruption.md)|第五版|
|`LifeAssembly.Resumable` 或 `--life --resumable`|增加[行动进度保留和接续](mind_resumption.md)|第六版|
|`LifeAssembly.Managing` 或 `--life --portfolio`|增加[多项记忆竞争和调度](mind_portfolio.md)|第七版|
|`LifeAssembly.Integrating` 或 `--life --recorded`|增加[价值观自主形成与整合](mind_values.md)|第十版|
|`LifeAssembly.Evolving` 或 `--identity`|增加[自我概念与长期取向](mind_identity.md)|第九版|
|`LifeAssembly.Reflective` 或 `--life --reflection`|增加[自我反思和计划校准](mind_reflection.md)|第八版|

应用直接构造 `RecordedProfile` 时用 `Planning: new PlanningPolicy()` 启用。默认空值保留旧语义。`--life --recorded --profile` 在省略 `Planning` 时补入默认策略。要用旧配置复现实验，显式传 `--motivation`。样例还支持 `--from-history` 复核早期的基础对话，不能混用个人倾向或离开参数。

## 2. 声明需要和已有机会

[配置](../../samples/Avls.MindLab/Archive/Motivation.cs)仍允许最多 8 项需要、64 条关联，详见[动机手册](mind_motivation.md)。长期模式至少要有一项需要。`Need.Wish` 描述“我想……”后面的方向。可以完全没有行动关联。装配时校验未知主题、重复关联、未公布类别及取值范围。

[Possibility](../../src/Avls.Life.Mind/Contracts.cs) 在原先的 `Key, Target, Phrase` 之后增加两个可选字段。

|字段|由谁填|约束|
|---|---|---|
|`Prepares`|感知提供者|只表达本人有依据知道的准备关系，必须是同一端口的另一已声明类别。缺省为空。不包含未来目标对象。|
|`Repeatable`|感知提供者|缺省为假。允许预计重复投入，每一次都必须重新选取。|

需要与机会通过来源、主题和类别建立关联。感受关联不带类别和缓解量。带类别的关联可以有缓解量，只有真实完成该类别时减去本人的内在压力。做准备可以增加原追求的关联进度，但不能透支下一步的缓解。DM 仍只绑定当前机会。没有新增关键词、别名或领域分支。

## 3. 设定时间尺度

[PlanningPolicy 与公开记录](../../samples/Avls.MindLab/Archive/Purpose.cs)使用整数，时间全部按模拟时钟计算。合法的外部 JSON 见[短间隔实验配置](../evidence/mind/purpose/practice.json)。该文件专用于观察有限轮次里的重复投入。

|参数|默认|合法范围|影响|
|---|---:|---|---|
|`FormAt`|50|20 至 100|达到综合形成点并高于缓解点时，可以形成目标。另在自然增长跨过这一档时提醒一次。|
|`SettleAt`|24|0 至 `FormAt - 1`|当前强度不高于此值时缓解。|
|`ReviewMinutes`|360|5 至 1440|复盘间隔、提前准备的预测范围、放下建议的冷静期、连续行为联想的时间上限。|
|`HorizonDays`|14|1 至 30|该段追求的最长寿命，回顾和重复尝试不延期。|
|`PracticeMinutes`|30|1 至 1440|同情境两次强化之间按本人实际决定的时刻计算的最短间隔。|
|`MemoryDays`|30|2 至 90|预期向中性回归、习惯衰退及有效经验的期限。|

`Need` 与 `GoalReview` 共用已有驱动。若有更早的交接、强刺激、反馈、挂念或注意变化，驱动仍处理较早的时刻。一次开窗可以同时复盘多件事。复盘核销只在该窗口真正消费时发生。过期、失能、迟到和只读预测都不能吞掉提醒。旧追求刚好到期也要保留未核销的复盘。

## 4. 读懂竞争和计划

本节说明第三版的定性策略。第四版保留它处理未设置条件的需要。对已设置条件的追求，完成多少步、内在压力降低多少和是否达标分别记录。只有看见有效达标现值才进入 `Achieved`，证据消失后改为 `Unverified`。详见[行动价值](mind_value.md)。

`MindMoment.Lead` 代表当下的主要需要，`PurposeMoment.Focus` 代表这段时间最想推进的方向。`Born` 和 `Need` 一起标识同一段追求。`Progress` 与 `Setbacks` 只统计该段内相关的真实结果，不能用步数推断原目标已达成。

[目标计算](../../samples/Avls.MindLab/Archive/Goals.cs)将即时强度、激活、情绪效价、掌控感和候选做法的经验合成分值，限于 0 至 150。若有可以尝试的准备方式，且一个复盘间隔之后的内生压力预计会达到形成点，加入未来比现在高出的部分的一半。没有提前量就没有这项加分。保留原重心时最多另加 `Persistence / 2`，复盘时撤去。分数相同先看形成时刻，再按需要键排序。

[安排](../../samples/Avls.MindLab/Archive/Planning.cs)根据 `Relevance + Confidence - 50 + Habit / 4` 比较已声明做法，准备步骤扣 25。可直接考虑的优先于暂缓项，同一可行性下已声明手段优先于经验联想。重复投入先从重要度和缓解点反推最大可接受内在压力，再将差额按单次缓解量向上取整，限制在一至六步。每次得到新反馈都重算条件。

|`Route`|含义|
|---|---|
|`Prepare`、`Direct`、`Repeat`|准备、直接考虑或预期多次投入。只包含当前有唯一对应的做法。|
|`Learned`|根据[两次相邻的真实完成](../../samples/Avls.MindLab/Archive/Sequences.cs)建议尝试曾有转机的第一步。第二步不因此开放。|
|`Await`、`RetryLater`|缺少可靠机会，或之前主动推迟、遇到失败和资源阻碍。|
|`Rest`、`NoGoal`|本人刚放下一条建议，或当前没有主导追求。|
|`Personal`、`Paused`|保留本人明确建立、修改或暂停的安排。|

`MindDesk.Mode` 为 `suggested` 时可直接 `start` 新目标，也可 `revise`、`pause`、`drop` 或 `keep`。`revise` 把计划交由本人管理。暂停后仅在本人恢复、放下或期限到达时解除。角色另立任务与内在追求可以并存。对个人任务的编辑不能把未完成的行动改成完成。

## 5. 观察经验和情境习惯

通过 `director.Query(new("lc.mind.purpose"))` 读取 `MindPurpose`。`Experience` 按查询时刻与当下情境投影，`Last` 固定在最近一次真实开窗。比较历史时读取 `Last.Experience`，不要拿当前投影替换旧证据。没有启用策略或从未开窗时 `Last` 为空。[学习代码](../../samples/Avls.MindLab/Archive/Learning.cs)只保留最近得到实际结果的 32 种做法、每种最多三条情境习惯、至多 8 条两步联想和一条待核验的相邻经历。

- `Update.FromTurn` 绑定当时的窗口。`Decided` 是实际提交时刻，`Settled` 是 DM 核对时刻，`Last.At` 是接收结果的时刻。先看 `Kind`。`NotStarted` 表示尚未开始，只会受阻，不产生尝试经验。缺少终态则无更新。
- 成功按 100、失败按 0 与个人预期求差，将误差的一半向零取整后加回原估计。无经验时从 50 起步。预期只影响同一对象同一做法的惊喜、注意和规划。失败时暂缓推荐的间隔从 5 分钟开始倍增，最高 320 分钟。原有的个人提醒可能更晚。本人仍可主动改选。
- 情境取作决定时的观察。激活度至少 55 为 `Activated`，否则任何一项已感到的不适至少 50 为 `Uneasy`，其余为 `Steady`。首次或间隔足够的成功将习惯增加剩余空间的 28%，失败将对应习惯减半。当前情境下习惯至少 55 时，建议可表达成“这种时候我常会想到这个办法”。情境变化不抹掉另一情境下的经历。
- 习惯按最近强化或实际削弱的起点线性衰退，完成预期按最后获知真实结果的时间向 50 回归。查询不刷新时刻。联想需要两端经验仍有效，且联想本身未过期。
- 估计与实际效果分别保留。`Relief` 只统计该反馈确实减掉的内在压力。它不把外在感觉的变化归因到个人选择，也不代表收入、技能或回复结果。
- 直接关联的 `Relief` 配置为零时，若同一追求中两次成功都伴有同来源同主题的新不适证据且均未缓解，[效果比较](../../samples/Avls.MindLab/Archive/Benefit.cs)暂缓推荐该手段。每个目标只保留最近一种未见改善的做法，感受好转、目标换代或经过一个复盘间隔即可解除。

## 6. 最小可运行示例

下例从装配开始，检查表达层与诊断层的轮号相同，并确认仅观察不会执行任何步骤。手册示例编译器会实际运行这段代码。

```csharp
using Avls.Framework;
using Avls.Life.Mind;
using Avls.MindLab.Archive;
using Avls.MindLab;

var profile = LifeAssembly.PlanningOnly with
{
    Planning = new PlanningPolicy(ReviewMinutes: 90, PracticeMinutes: 20)
};
await using var app = LifeAssembly.Build(profile: profile);
await app.StartAsync();
await LifeAssembly.OrientAsync(app);
var director = app.Client("director");
MindPurpose Check() => director.Query(new("lc.mind.purpose")).Result.ReadAs<MindPurpose>();
if (Check().Last is not null) throw new InvalidOperationException("开窗前不应产生个人目标。");
var opened = await director.ExecuteAsync(new("lc.dm.prepare"));
var seen = app.Client("actor").Query(new("lc.mind.observe")).Result.ReadAs<Observation>();
var current = Check().Last ?? throw new InvalidOperationException("应当已有目标快照。");
if (opened.Status != CallStatus.Committed || current.Turn != seen.Turn ||
    current.Focus.Length == 0 || !seen.Text.Contains(current.Voice, StringComparison.Ordinal) ||
    current.Experience.Length != 0 || current.Goals.Any(g => g.Progress != 0))
    throw new InvalidOperationException("观察绑定或行动归属有误。");
```

## 7. 运行、离开与续跑

在仓库根目录执行。以下使用录制的虚构角色和离线角色，不访问在线服务。

```bash
dotnet build Avls.sln -c Release -warnaserror
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --planning
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --planning --away 4 24 --minutes 60 --rounds 12
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --replay docs/evidence/mind/purpose/deepseek-return.json
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --replay docs/evidence/mind/purpose/deepseek-continued.json
python -B -X utf8 tools/verify_purpose.py
```

- `--away N H` 指第 N 个决定及其在办交接结束后，让外部驱动离开 1 至 720 个逻辑小时。原来可用的运行分钟数不变。身体、世界、排期和记忆年龄继续推进。恢复时重验意识、旧条件与提醒。必须在两段之间，时间范围不足时拒绝出档。
- `--record 新文件` 只写新路径。`--replay 文件` 独占本次命令，从空实例重算。`--resume 文件 --rounds 追加轮数 --record 新文件` 要求第三至第十版、原运行停在轮数上限并已到达下一次思考窗口（第五至十版也支持待表态的 `Reconsider`），继承原时限、离开安排和个人配置。每次新增 1 到 12 轮，第三至六版合计最多 24 轮，第七至十版最多 48 轮。第九版起还可[追加将来的离开时段](mind_identity.md)。原逻辑终点先到则提前停止。
- 离线源继续使用离线探针，在线源需显式加 `--live`。复核前缀时不建立在线连接。追加调用数与全段重放用量分别显示。新档保留完整前缀，统计时不要同时把短档和长档相加。线上只使用受信的本地模拟档，不能用陌生档案续发请求。
- 正式调用需事先通过进程环境提供 `DEEPSEEK_API_KEY`。在线失败时退出，不回退到脚本、不自动补发、不用半段覆盖原档。公示证据只有合成场景，真实用户的对话与便签不应公开。

## 8. 回归定位

|现象|测试入口|
|---|---|
|无外界消息、情绪差异和复盘失效|[GoalFormationTests](../../tests/Avls.Life.Mind.Tests/GoalFormationTests.cs)|
|接管、重排、真实多步投入和失败改道|[PlanningTests](../../tests/Avls.Life.Mind.Tests/PlanningTests.cs)|
|提前准备、关联形成和反例|[SequenceLearningTests](../../tests/Avls.Life.Mind.Tests/SequenceLearningTests.cs)|
|练习间隔、情境切换、对象隔离、容量与遗忘|[HabitLearningTests](../../tests/Avls.Life.Mind.Tests/HabitLearningTests.cs)|
|真实工具接口、资源受阻、结果未知和跨周切分|[PurposeIntegrationTests](../../tests/Avls.Life.Mind.Tests/PurposeIntegrationTests.cs)|
|一整天的多次失能、醒后认知与真实账本|[AutonomousLifeTests](../../tests/Avls.Life.Mind.Tests/AutonomousLifeTests.cs)|

[独立验证器](../../tools/verify_purpose.py)同时核对重演、间隔、预期、习惯、期限和错误输入。实测条件、计量与不足见[验收报告](mind_purpose_report.md)。
