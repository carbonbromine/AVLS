# Mind 个人倾向、情感与注意开发手册

## 1. 从哪里接入

本页记录第六阶段策略。当前默认样例还包含[第七阶段的自主目标、复盘与做法学习](mind_purpose.md)和[行动价值与达标](mind_value.md)。下文的主题预期、两档提醒和排序公式适用于未设置 `Planning` 的角色。

[架构说明](../architecture/mind_motivation.md)定义职责和时间语义。Mind 在同一应用内保存当前人物的状态。装配方把可用感知端口交给 `MindPlugin`，通过最后一个可选的 `profile` 参数传入个人倾向。一个角色可以有多项需要，也可以只有内在需要而没有相关机会。

```mermaid
sequenceDiagram
    participant D as DM
    participant M as Mind
    participant R as 角色
    participant A as Activity 与提供者
    D->>M: wake 只读试算
    D->>M: open 核对清醒与动因
    M->>M: 交付反馈，竞争，评价所见
    R->>M: observe 冻结的自然语言
    R->>D: intend 自己的选择
    D->>M: take 消费该轮并核销提醒
    opt 有效意图且满足执行条件
        D->>A: 按原绑定尝试
        A-->>D: 核实本次实际结果
        D->>M: reflect 暂存个人结果
    end
```

## 2. 配置契约

[公开记录](../../src/Avls.Life.Mind/Motivation.cs)和[感知契约](../../src/Avls.Life.Mind/Contracts.cs)中所有时长均按逻辑时间解释。

|声明|范围、默认与含义|
|---|---|
|`Need(Key, Wish, Importance, Initial = 0, Rise = null)`|最多 8 项。键为 1 到 48 位 ASCII 字母、数字、短横线或下划线，区分大小写。愿望为不含控制字符且无首尾空白的单行短语，最长 32 个 UTF-16 代码单元，适合接在“我想”之后。重要性 1 到 100，初值 0 到 100。增长周期至少 1 分钟，留空不增长。|
|`NeedLink(Need, Source, Topic, Relevance, Option = null, Relief = 0)`|最多 64 项。按需要、来源、主题和可选的类别去重。相关度 1 到 100。未给类别时描述感觉本身，缓解量必须为零。指定类别时必须已在同一端口登记，缓解量 0 到 100。|
|`MindProfile(Needs, Links, Breadth = 4, Persistence = 15, Reactivity = 75, Planning = null)`|个人宽度 1 到 4，惯性 0 到 30，情感反应强度 0 到 100。装配时复制配置并按键排序。未设置规划且需要为空时保留基础策略。|
|`SensePort.AllowsTone` 与 `Impression.Tone`|端口默认无权表达非零感受，投影默认中性。负值表示不适，正值表示舒适，绝对值不超过显著度。撤回时必须为零。只有本人实际注意过的感受会影响情感。|
|`lc.mind.dynamics() → MindDynamics`|只授权 `director`。`Needs`、`Feeling` 为查询刻度 `At` 的投影。`Last` 是最近真实开窗时冻结的 `MindMoment`，未开窗或基础模式为 null。查询不会消费反馈。|

历史样例 `--motivation --profile` 接受最多 65,536 字节的 JSON，使用上述属性名且大小写一致。拒绝重复字段、未知字段、空需要表、孤立引用和未授权类别。该历史模式要求需要表非空。当前版 `--life --profile` 接受空的 `Needs` 和 `Links`，仍可独立启用行动感知。完整配置见[联系需求较高的样例](../evidence/mind/motivation/connection.json)。装配文件是受信输入，愿望只填写角色自己的需求，不能拼入外部来信或服务指令。

## 3. 时间、强度与结果结算

- 第一次正步长记录真实起点。更早发生的开窗直接采用当下逻辑时刻。压力从初值或上次实际缓解重新起算。设累计时间为 `dt`，周期为 `Rise`，则 `Internal = min(100, 起始压力 + floor(100 × dt / Rise))`。乘法用 `Int128`。连续切段和重复查询不丢失时间余数。
- 取所有仍有效且已注意的同项不适中最大的 `floor(-Tone × Relevance / 100)` 为 `Felt`，没有则为零。`Strength = floor(max(Internal, Felt) × Importance / 100)`。新版本尚未入选时旧感受保留至自身失效、被重新注意或明确撤回。撤回不会补偿一份正向情绪。
- 仅加权后的内在分量达到 50 和 80 时能独立产生 `Need`。按最小原始压力和最小逻辑刻度分两次向上取整。若没有可达的下一档，不登记未来工作。提交 `take` 才记住该次窗口已经展示的档位。实际成功可重新降低档位，之后允许再次上升。
- 本次强度至少 20 的需要参加主导竞争。按强度降序、键的序号升序选取。前一主导者有至多 `Persistence / 2` 的保留优势，四分钟内衰减。另一项强度至少 30 且与主导项相差不超过 15 时表达犹豫。至多叙述两项，不影响其他需要的排序贡献。
- 只有已核实的本人结果可以进入 `Pending`。下次开窗处理同来源、主题和类别的成功缓解，失败不减压力。内在缓解不会抹掉尚可感到的外在不适。普通澄清、未核实的尝试、自称已做过、回想或重复核对均无此效果。
- [Appraisal.cs](../../src/Avls.Life.Mind/Appraisal.cs) 分别保存愉快度、激活度和掌控感的最近变化值与刻度。前后两者范围为 −100 到 100，激活度为 0 到 100。各自在 30、12、60 分钟后恢复中性。期望按感知主题保存，45 分钟回零。越符合预期，单次冲击越小。同方向累积受剩余空间限制。强度变化只刷新真正受影响的维度。
- 结果评价先于选取主题，新看到的刺激在选取后一次性汇总。激活度至少 55 时，从身体宽度和个人宽度的较小值减一，清醒时至少保留一项。身体宽度为零直接禁止开窗。基于每轮选择前的激活度判断宽度，不能从本轮结束时的激活度倒推本轮宽度。

## 4. 注意竞争与边界

按[注意竞争代码](../../src/Avls.Life.Mind/Competition.cs)过滤已过期或撤回的主题。新刺激显著度至少 85 时为 `Urgent`。紧邻澄清的有效原焦点为 `Clarify`，其中与问题原对象一致者优先。`Overdue` 按应重新考虑的时刻升序，未见线索为送达后 30 秒，熟悉线索为上次呈现后 10 分钟。其余为 `Normal`。达到等待期限提高竞争优先级，无法保证抢占强刺激或获得执行资格。

同一档内完成上述比较后，按 `AttentionWeight.Score()` 的降序选取。最后按来源与主题的序号排序。

|贡献|取值方法|
|---|---|
|显著度、兴趣|显著度来自提供者。兴趣是适用关联中最大的 `floor(Strength × Relevance / 125)`，指定类别必须真实在场。|
|计划与打算|未暂停计划的实际首步加 32，到期且尚未失效的打算加 24，取较大者。核对来源、主题、类别、目标和短语。|
|惯性与熟悉度|上轮仍是同一版本的焦点获得惯性，两分钟消退。每次真实呈现熟悉度增加 12、上限 40，十分钟后消退。熟悉度从总分扣除。|
|结果历史与情感|同主题预期的贡献限于 −24 到 24。激活、不快和缺乏把握会提高强刺激的相对权重。|
|新鲜度|未见加 15，每等三秒再加一，等待奖励上限 100。|

[预测](../../src/Avls.Life.Mind/Awakening.cs)和实际开窗共用选择函数。短暂落选的新线索可以在等待期限产生 `Reorient`，如有更早的寿命终点或宽度恢复，按该时刻先试算。临界时刻已过期的线索不再出现。宿主分段停靠时，单凭分值自然衰减不能制造一个新刺激，先核对最近真实竞争时刻。查询只试算副本。任何开窗根回滚都会撤销本轮写入。

## 5. 复杂度与权限

持久化一组有界需要、每线路一份历史、三个情绪维度、一个待交结果和最近一次开窗快照。额外运行状态随需要数和线路数线性增长，模拟时间本身不会增加记录数。单次排序对 `n` 条线路、`l` 个关联、`d` 项需要约为 `O(n log n + l + d log d)`，每主题最多四个机会、最多四项打算。仅在有未见候选仍可能存活时，额外检查至多 `n` 个不同失效时刻和一个注意宽度恢复时刻。不会产生逐秒排期。

投影只携带感觉和已有做法。模型没有 `dynamics` 权限，拿不到候选权重、业务真值和未读正文。`Voice` 进入 `Senses` 段，保持历史模板的静态前缀。DM 只能对本轮可见机会解释，确认后仍须检查原版本。重放时从空应用重新推进，禁止把 `Moment` 反写回插件。

## 6. 可运行接入

```csharp
using Avls.Framework;
using Avls.Life.Mind;
using Avls.MindLab;

var profile = LifeAssembly.Person() with { Breadth = 2 };
await using var person = LifeAssembly.Build(profile: profile);
await person.StartAsync();
await LifeAssembly.OrientAsync(person);
var director = person.Client("director");
var prepared = await director.ExecuteAsync(new("lc.dm.prepare"));
var dynamics = director.Query(new("lc.mind.dynamics")).Result.ReadAs<MindDynamics>();
var view = person.Client("actor").Query(new("lc.mind.observe")).Result.ReadAs<Observation>();
if (prepared.Status != CallStatus.Committed || dynamics.Last is not { Width: 2 } current ||
    view.Turn != current.Turn || !view.Text.Contains(current.Voice, StringComparison.Ordinal))
    throw new InvalidOperationException("角色与诊断窗口不一致。");
```

构建后在仓库根目录执行。以下命令全程离线。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --motivation
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --motivation --profile docs/evidence/mind/motivation/connection.json
dotnet run --project samples/Avls.MindLab -c Release --no-build --no-restore -- --life --replay docs/evidence/mind/motivation/deepseek.json
python -B -X utf8 tools/verify_motivation.py
```

## 7. 验证与故障定位

|要核查的现象|入口|
|---|---|
|跨档、未答过期、伪造感受、同输入换需求|[MotivationTests](../../tests/Avls.Life.Mind.Tests/MotivationTests.cs)|
|反馈是否只交付一次、适应、撤回和睡眠|[AppraisalTests](../../tests/Avls.Life.Mind.Tests/AppraisalTests.cs)|
|紧急打断、澄清、等待、分段、注意恢复和计划|[AttentionCompetitionTests](../../tests/Avls.Life.Mind.Tests/AttentionCompetitionTests.cs)|
|真实装配全天推进、五次失能、中途交接|[AutonomousLifeTests](../../tests/Avls.Life.Mind.Tests/AutonomousLifeTests.cs)|
|重建轨迹、分渠道用量、错误证据和配置|[verify_motivation.py](../../tools/verify_motivation.py)|

查“没有反应”时，先看 `lc.dm.next` 是否仍有在办行动、暂时失能或处于思考间隔。再比较 `Last.At` 与当前投影的 `At`，区分已经发生的体验与尚未被注意的变化。诊断中的 `Selected` 只列入选项，不保存落选线索的正文或候选。

## 8. 版本与兼容

2026-12-29，第六阶段。`--life --motivation` 装配 `LifeAssembly.Disposition` 并记录第二版证据，含 `Profile` 和每次决定前的 `Moment`。`LifeAssembly.Build()`、无 `--life` 的旧入口以及 `--life --baseline` 继续使用基础策略。第一版自主运行档自动按原模式重建，`--from-history` 采用原有上下文。带个人倾向的记录不能混入旧提示下的回答。`--record` 只写新路径。真实服务的运行方式和局限见[验收报告](mind_motivation_report.md)。
