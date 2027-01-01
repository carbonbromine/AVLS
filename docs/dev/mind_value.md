# Mind 行动价值与达标判断接入手册

> 这份文档记录历史机制，代码现位于 [MindLab 历史实现](../../samples/Avls.MindLab/Archive)。当前实现见[角色自主判断](../architecture/mind_subjective.md)。下文的旧配置类型现名为 `RecordedProfile`，仅在样例中使用。

## 1. 何时使用计量

需要有可观察的目标值、做法有可比较的效果时，给角色声明 `GoalCriterion`。关联到同一需要的直接做法共用这一尺度。没有独立判据的社交、好奇等追求可继续用[第七阶段的定性规划](mind_purpose.md)。详细的时间顺序和公式见[架构说明](../architecture/mind_value.md)。

```mermaid
sequenceDiagram
    participant P as 业务提供者
    participant M as Mind
    participant R as 本人
    participant D as DM 和 Activity
    P->>M: 已知条件、现值和当下机会
    M->>R: 感受、收益预期、预计投入和滚动安排
    R->>D: 选择或等待
    D->>M: 真实占用时核对原机会与尝试键
    D->>P: 对原对象执行
    P->>M: 更新现值，可附本次实际变动
    D->>M: 按原键核对终态
    M->>M: 下次清醒开窗学习一次
    M->>M: 按已经注意的有效现值判断目标
```

## 2. 装配约束

|位置|填写内容与范围|
|---|---|
|`RecordedProfile`|启用 `Planning`，可选 `Criteria`。省略时保留原策略，配置时填写 1 至 8 条。每项需要至多一个条件，每条来源和主题至多一种个人尺度。|
|`GoalCriterion`|需要键、来源、主题和量名必须与实际端口和关联匹配。至少一条同需要、同线路的直接做法。该需要在这条线路上的所有固定 `Relief` 都要置零。|
|`Baseline`、`Target`|不同的非负 `long`。目标大于基准时追求至少达到，反向时追求至多达到。基准用来确定尺度，不可充当观察。|
|`Label`、`Unit`、`Decimals`|本人能懂的单行量名和单位，分别最多 16、8 字符。显示小数位 0 至 6。存储、比较和归因始终使用同一整数最小单位。|
|`FullRelief`、`TimeWeight`|分别是完整走过参考区间可缓解的内在压力和时间敏感度，范围 0 至 100，缺省 70、24。它们不改变账本或实际耗时。|

如果角色已经有 `Planning` 和 `NeedLink`，保留原需要、性格和复盘设置。逐条迁移能可靠计量的关联即可。构造阶段遇到量纲不符、重复需要或重复计奖配置会抛出 `ArgumentException`。

## 3. 业务方交付什么

1. 在 `SensePort.Metric` 声明稳定名称。需要交付数量时，`Impression.Measure` 携带同名 `VisibleMeasure` 和非负现值。撤回和普通非计量投影均不得夹带预估。来源由框架调用帧确定。
2. 在本人能看到的 `Possibility.Estimate` 交付有符号预计变化、预计有效投入，或只交付其中一项。未知项留空。完全没有先验就省略 `ActionEstimate`。变化不能取 `long.MinValue`，投入范围为零到一天的逻辑刻度。`Repeatable` 只说明可以设想重复。
3. 结算时业务方先按自己的规则处理真实状态。若确有本人贡献，用新的 `VisibleMeasure` 附上 `PersonalChange`，包括原键、原做法、原对象、紧邻结算前的可见量、实际投入。即使效果是零也可交付。外界变化和纯准备只更新现值。
4. 使用 `ParticipationClock` 时可通过 `Finish(ctx, (target, key, effort) => ...)` 获取业务结算依据。保持业务写入、投影和完成通知处于同一事务根。重复、越权、错误前值、早于实际投入的报告会被拒绝。`Convey` 会使调用方因交付失败而回滚。

[Commerce](mind_commerce.md) 使用整数分。`Job.EstimatedPayFen` 存在时只公布预估，实际入账始终由 `PayFen` 决定。[Body](mind_environment.md) 使用本人可感知的疲惫档位，短休后允许仍然疲惫。

## 4. 如何读取结果

|接口|含义|
|---|---|
|`lc.mind.observe`|角色取得当时的自然语言资料。可见建议与实际决定可能不同。|
|`lc.mind.dynamics`|受信侧读当前压力和情绪，`Last` 是最近一次真实开窗时的快照。|
|`lc.mind.purpose`|对照 `Last.Focus`、`Goals`、`Steps`、`Update` 与 `Experience`。准备工作可以增加关联进度。|
|`lc.mind.valuation`|仅 `director` 可读。`Readings` 记录有效现值与缺口，`Choices` 给出可辨识的直接做法估计，`Received` 只对应这个窗口刚刚收到的个人变动。轮号零表示尚无评价。|

核对时按 `Turn` 和 `At` 对齐三个窗口。`Received.FromTurn` 指回原决定，`Received.Version` 指向结算时来源版本。新版本可能已经覆盖旧现值，也可能尚未进入注意。反复读同一快照不会再次入账。`Samples` 是当前收益条件下的样本数，和 `Attempts`、`Successes` 统计口径不同。

## 5. 如何解释状态

|个人证据|对追求和计划的影响|
|---|---|
|`Short`|仍有差距。若存在可重复且正向的做法，可估计成功次数。近期步骤上限六个。|
|`Met`|现值满足条件。期限内已经存在的追求可以进入 `Achieved`。没有追求时也可单独确认现状。|
|`Unknown`|缺少可用现值，数量和缺口均为空。此前已达标的追求转为 `Unverified`，等待确认。|
|`Reached`、`Confirmed`|前者对应从未达标变为达标，后者对应从没有有效判断到证实达标。都不单独奖励。|
|`Reopened`|原来已满足的条件再度出现缺口。曾经追求且已达标的目标重新建立期限和进度。|

没有独立判据的追求保留 `Eased`。旧追求到期时优先记作 `Expired`，即使同刻现值恰好达标。角色自己编辑、暂停的计划仍由本人控制。

`Purpose.Route` 为 `Recheck` 时，曾经没有见效的做法被列为一次试探。前提是当前仍有正向预估、本人看得到差距，且已过至少一个复盘间隔。没有新结算前，收益仍为零，其他可行做法优先。实际例子见[复盘后再次短休](../evidence/mind/value/deepseek-review.json)。

## 6. 可运行示例

下面给现有装配换一个目标值，首次观察时检查预计次数。此处只调用受信开窗，不选择行动，账本应当保持初值。

```csharp
using Avls.Framework;
using Avls.Life.Commerce;
using Avls.Life.Mind;
using Avls.MindLab.Archive;
using Avls.MindLab;

var template = LifeAssembly.Intentional;
var changed = template.Criteria!.Single() with { Target = 3000, TimeWeight = 36 };
var profile = template with { Criteria = [changed] };
var job = new Job("sort", "资料分类", "整理", 0, 2, 5, 600, EstimatedPayFen: 1000);
await using var app = LifeAssembly.Build(profile: profile, jobs: [job]);
await app.StartAsync();
await LifeAssembly.OrientAsync(app);
var director = app.Client("director");
var opened = await director.ExecuteAsync(new("lc.dm.prepare"));
var value = director.Query(new("lc.mind.valuation")).Result.ReadAs<ValueMoment>();
var offer = value.Choices.Single();
var wallet = director.Query(new("commerce.audit")).Result.ReadAs<Accounts>();
if (opened.Status != CallStatus.Committed || value.Readings.Single().Remaining != 3000 ||
    offer.Delta != 1000 || offer.Repetitions != 3 || offer.Samples != 0 ||
    value.Received is not null || wallet.Balance != 0)
    throw new InvalidOperationException("不能把预估当成个人收入。");
```

## 7. 命令与兼容性

在仓库根目录执行。以下命令只使用本地文件。离线探针按固定规则表态，可以检查确定性。真实角色的决定保存在 `deepseek-*.json` 和 `deepseek.json` 中。

```bash
dotnet build Avls.sln -c Release -warnaserror
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --valuation --jobs docs/evidence/mind/value/forecast.json --minutes 60 --rounds 8
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --valuation --profile docs/evidence/mind/value/dual.json --jobs docs/evidence/mind/value/half.json --away 1 2 --minutes 60 --rounds 10
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/value/deepseek.json
python -B -X utf8 tools/verify_value.py
```

- `--life --valuation` 选择协议四。`--life --adaptive` 保留[协议五](mind_interruption.md)，`--life --resumable` 保留[协议六](mind_resumption.md)，`--life --recorded` 使用[协议十](mind_values.md)。自定义 `--profile` 不带 `Engagement` 时，含 `Criteria` 用协议四，省略 `Criteria` 用协议三。`--planning`、`--motivation`、`--baseline` 分别选择第三、二、一版。`LifeAssembly.Build()` 直接调用仍是基础装配。
- `--jobs` 仅可搭配启用计量的自主运行。传一至两个职位，表与个人配置文件各不超过 65,536 字节。可参考[预估职位](../evidence/mind/value/forecast.json)及[两种目标](../evidence/mind/value/dual.json)。
- `--record` 只写新文件。`--replay` 从空应用重建，重算业务并比较完整档案。`--resume` 接收第三、四版同来源已核对且停在轮数上限的档案，每次追加 1 至 12 轮，累计不超过 24 轮。原配置和职位一起继承。`--away` 单次可跨越 1 至 720 逻辑小时。
- `--live` 会产生实际模型用量。仅使用获准的进程凭据和可信模拟输入。请求失败时未完成的运行不会冒充有效记录。复测参数见[实测报告](mind_value_report.md)。

## 8. 调试顺序

先看 `Run.Events` 的原决定和终态，随后看业务方是否写入，再看下轮 `Received`。最后检查 `Moment.Selected`、`Readings` 与 `Purpose`。一次观察和该段结束时的业务视图可能相隔数分钟，两者不能直接视为同一时刻。

|需要复核的约束|对应测试或程序|
|---|---|
|端口、尝试键、回滚、失能与重复交付|[MeasureEvidenceTests](../../tests/Avls.Life.Mind.Tests/MeasureEvidenceTests.cs)|
|投入、兑现偏差、重新估价、年龄和容量|[ReturnLearningTests](../../tests/Avls.Life.Mind.Tests/ReturnLearningTests.cs)|
|外界帮助、过期、反向目标、回落与极值|[AchievementTests](../../tests/Avls.Life.Mind.Tests/AchievementTests.cs)|
|真实工资、疲惫、主动改选和跨目标竞争|[ValueIntegrationTests](../../tests/Avls.Life.Mind.Tests/ValueIntegrationTests.cs)|
|从空实例重建、独立复算与拒绝篡改|[verify_value.py](../../tools/verify_value.py)|
