# 让角色自己思考和行动

从[职责与约束](../architecture/mind_subjective.md)理解边界，从[实测报告](mind_subjective_report.md)核对结果。本页说明第十一版如何接入。后续版本保留相同主观边界，第十二版加入[生活环境和身体](mind_habitat.md)，第十四版还包含[工资、物品和服务](mind_economy.md)，默认的第十五版加入[到岗与通勤](mind_roster.md)。协议号是 MindLab 运行记录版本，与功能阶段编号分开。

[共同世界](mind_community.md)为每位居民独立创建感知、角色和语义解释通道。暂停任务经过本人语义核对后，仍要满足同一原键、唯一可见选项和原截止时间。

## 1. 先装配感知，再选择角色服务

`MindPlugin` 只依赖 Framework 及编译期生成器。业务插件声明 `SensePort`，在原事实改变的事务中投递 `Impression`。DM 用同一来源、主题、动作类别注册 `Route`。具体行为仍需 Activity 绑定和提供者支持。业务允许做什么、角色能注意到什么、角色愿意做什么可以完全不同。

下面的离线示例准备一次窗口，检查尚未表达的角色没有由程序编造的计划。手册验收会编译并执行它。

```csharp
using Avls.Framework;
using Avls.Life.Mind;
using Avls.MindLab;

var profile = LifeAssembly.Person() with
{
    Breadth = 2,
    During = new ActionAwareness(ReviewMinutes: 6, QuietSeconds: 15, Capacity: 2)
};
await using var simulation = LifeAssembly.Build(semantic: true, profile: profile,
    persona: "我是个习惯在安静时回顾一天的人。");
await simulation.StartAsync();
await LifeAssembly.OrientAsync(simulation);
var director = simulation.Client("director");
var prepared = await director.ExecuteAsync(new("lc.dm.prepare"));
var view = simulation.Client("actor").Query(new("lc.mind.observe")).Result.ReadAs<Observation>();
var book = director.Query(new("lc.mind.journal")).Result.ReadAs<PersonalJournal>();
if (prepared.Status != CallStatus.Committed || view.Turn <= 0 || view.Text.Length == 0 ||
    book.Turn != 0 || book.Goal != "" || book.Outlook is not null)
    throw new InvalidOperationException("准备观察不得替本人作出决定。");
```

- `LifeAssembly.Person(projects)` 根据已安装的主题给出一份示例气质。`LifeAssembly.Build()` 未传配置时只使用基础感知。也能显式传 `MindProfile.Baseline with { During = new() }`，完全不配置需要，单独启用途中观察。
- 当前模板为 `MindPrompts.Subjective`，可从它派生并通过 `prompts` 注入。初始人设固定，变化的自述、经验、计划和感受放在后续材料。模型工具由 [PlanningCharacter](../../src/Avls.Life.Conductor/PlanningCharacter.cs) 根据窗口开放。通用 Agent 无需知道角色和业务。
- 接入独立的角色和解释模型、管理会话与原始历史，见[Agent 开发手册](mind_agent.md)。使用 `MindSession.RunUntilAsync` 推进，见[运行手册](mind_life_loop.md)。不要把 `director`、`inbox`、应用对象或验收档案给模型。

## 2. 状态和可写范围

|所在层|可以做什么|强制约束|
|---|---|---|
|感知|`Needs`、`Links`、`Breadth`、`Persistence`、`Reactivity` 影响主观体验|来源与版本校验，清醒门控，最多同时注意四个主题。不得按收益或人格为角色选择行动|
|在办|`During` 设定多久留意一次、何时合并普通刺激、可以保留几项进度|`ReviewMinutes` 和 `RemindMinutes` 各 1–60，`QuietSeconds` 1–300，`Capacity` 0–4。默认 10、5 分钟，20 秒，3 项。有效期和业务能力另查|
|角色|自然语言表达一次当前意愿。普通窗口可用 `read_earlier` 和 `arrange`，重述用 `express`，途中选择用 `weigh`|工具只整理自己的材料、表达意愿。工具参数中的本轮序号仅引用面前的自然语言选项，不能传入真实对象、活动、许可或世界写入|
|受信驱动|`lc.mind.desk` 取本次分区资料，`lc.mind.stage_note` 暂存一份便签|绑定到一个有效窗口和一条原句。重复同稿幂等，更换内容冲突。失效、事务回滚或不同句子不能使草稿生效|
|DM|解释、要求本人澄清或确认、消费原窗、向 Activity 提交并核对结果|解释模型只有 `check_reading`，无角色历史或计划写权限。旧建议、便签和未确认的请求不能直接执行|
|核验|`lc.mind.journal` 查询已生效的 `PersonalJournal`|只授予 `director`。`Turn`、`Memo` 指最近一次仍在短期记忆里的普通决定。途中征求表态不会冒充普通编辑。查询不刷新寿命|

## 3. 个人记事和反馈

角色在 `arrange` 中填 `memo`、`edit`、`goal`、`steps`。短提醒和目标各最多 80 字。本人看见可供回顾的实际尝试后，才有可选的 `outlook`。本地还会检查字段、单行长度、阶段、当时选项和任务状态。协议的文本上限按 .NET 字符串长度计算。

|编辑|适用状态及结果|
|---|---|
|`keep`|不改变目标和进度，不续期|
|`start`|没有任务或旧步骤已走完时，可以创建新目标。允许暂时没有步骤。新任务从零计数|
|`revise`|已存在目标时，用当前可见的 1–6 步替换余项。保留已完成数与暂停状态。旧步骤均已走完仍可继续原目标|
|`pause`、`resume`|暂停或恢复个人计划，只影响计划记录。对正在投入的活动要另行表达，由 DM 和提供者处理|
|`drop`|主动放下当前目标。不会撤销已发生的业务效果|

`empty` 表示没有目标，`waiting` 表示只有愿望，`active` 表示有余项，`paused` 表示暂停，`finished` 只表示已登记的步骤用完。判断人生目标是否实现仍由本人负责。只有原尝试成功且和未暂停的第一步在来源、主题、类别、目标与短语上全部一致，才增加一次 `Done`。即使本人确实做成其他事，计数仍可保持不变。

`outlook` 省略时保留上次内容，空字符串撤回，非空时替换为本人单行原文，最多 120 字。`PersonalOutlook` 同时记下写入时刻及当时可见的上次真实尝试反馈。该证据只能说明本人有过这一经历，不能证明个人解释正确。核对窗口、重述和途中表态都不能编辑。本人在普通决定中不必每次写新看法。

短期流水最多八条、保留六个逻辑小时。最近三条直接展示，其余可主动取阅。一个目标自有效编辑或实际推进后保留十四个逻辑日。长期自述只保留一份，最近一次实际反馈也只有一份，展示时标注年龄。原始模型历史受独立的[轮数、字节和离开时长预算](mind_agent.md)限制。长期材料不会因原始消息被裁掉而自动丢失。

## 4. 运行、恢复和兼容

在仓库根目录按 [README](../../README.md) 构建 Release。以下只用本地记录，输出文件必须尚不存在。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --subjective --minutes 115 --rounds 6 --record TestResults/person-first.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --resume TestResults/person-first.json --rounds 6 --record TestResults/person-next.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/subjective/live-life.json
python -B -X utf8 tools/verify_subjective.py
```

使用已注入当前进程的 `DEEPSEEK_API_KEY` 可以运行以下两条独立在线实验。第一条含人设，第二条启用角色原生思考。保管运行记录时要考虑角色原话和消息隐私。带原生续接数据的档案只允许输出为 `.local.json`，不要提交或转发。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --subjective --live --minutes 115 --rounds 8 --persona "我喜欢把最近的经历想清楚再做决定。" --record TestResults/person-live.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --subjective --live --thinking --minutes 115 --rounds 8 --record TestResults/person-thinking.local.json
```

- 新实验用 `--life --subjective` 选择第十一版。`--persona` 最多 240 字，`--profile` 只接受 `MindProfile` 的字段，缺少 `During` 时样例补入默认节律。`--jobs`、`--projects` 和 `--start` 仍由样例装配方处理。
- 每次 1–12 轮，累计最多 48 轮。`--resume` 继承协议、来源、人设、配置和历史策略。先从空实例逐项核对完整前缀，之后才创建在线服务，新增轮次另存新文件。在线续跑保留 `--live`，不用重传 `--thinking`。`--away N H` 表示累计 N 轮后离开 H 个逻辑小时，只能在没有待核对交接且下一步为 `Mind` 时使用。模拟停止时可能尚有在途活动，应检查 `Run.Next`。
- [历史实验](../../samples/Avls.MindLab/Archive)通过 `--recorded` 或原历史模式显式选择。旧档 `--replay`、`--resume` 自动识别原协议。旧 `MindProfile` 的规划、反思、身份和价值参数迁至 `Avls.MindLab.Archive.RecordedProfile`。当前配置不静默接受这些参数。旧版规则没有在生产程序集加载。
- `--life` 不加 `--live` 使用离线探针核对编排。它不能验证模型的理解、思考或价值取舍。公开在线档案不含原生思考或连接凭据。
