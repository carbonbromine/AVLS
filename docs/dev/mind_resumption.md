# Mind 未完行动接入手册

> 这份文档记录历史机制，代码现位于 [MindLab 历史实现](../../samples/Avls.MindLab/Archive)。当前实现见[角色自主判断](../architecture/mind_subjective.md)。下文的旧配置类型现名为 `RecordedProfile`，仅在样例中使用。

## 1. 选择启用范围

本阶段支持一个前台安排和一项已暂停的投入。前台每次只能执行一件事。暂停让出 Activity 分配，提供者仍为原会话保留业务位置。短期离开可能错过机会，能否回来须在当时重新核对。

|入口|作用|
|---|---|
|`LifeAssembly.Integrating`、`--life --recorded`|第十版，启用[价值形成与整合](mind_values.md)。|
|`LifeAssembly.Evolving`、`--identity`|第九版，启用[自我概念与长期取向](mind_identity.md)。|
|`LifeAssembly.Reflective`、`--life --reflection`|第八版，启用[自我反思](mind_reflection.md)。|
|`LifeAssembly.Managing`、`--life --portfolio`|第七版。启用[多项竞争、遗忘和调度](mind_portfolio.md)。|
|`LifeAssembly.Resumable`、`--life --resumable`|第六版。启用[在办观察](mind_interruption.md)与进度保留。|
|`LifeAssembly.Adaptive`、`--life --adaptive`|第五版。途中只允许继续或中断。|
|`LifeAssembly.Build()`|直接构造仍使用基础装配。传 `profile: LifeAssembly.Resumable` 才打开本阶段能力。|
|`--life --recorded --profile 文件`|按配置启用。`Engagement` 存在而内部的 `Resumption` 为空时走第五版。参见[实测配置](../evidence/mind/resumption/profile.json)。|

`--resume` 用于从记录重建运行。角色接回未完成的工作是另一件事，可以在任何一次普通运行中发生。两种操作都不会重置业务期限。

## 2. 为角色设置偏好

[ResumptionPolicy](../../samples/Avls.MindLab/Archive/Resumption.cs) 挂在 `RecordedProfile.Engagement.Resumption`。装配时要求角色已经启用长期规划和在办感知。个人参数只能影响评价、建议和提醒。提供者独立决定是否保留原业务。

|参数|允许范围|默认值|效果|
|---|---:|---:|---|
|`RemindMinutes`|1–60|5|第一次想起旧事的间隔，同时用作估计未知耗时的尺度。|
|`ReentryCost`|0–40|4|重新接上思路的基本主观负担。离开越久，越接近基本值的两倍。|
|`BufferSeconds`|1–600|30|希望预留的余量。影响回来的主观把握及临近截止前的提醒。|

`LatestStart = FinishBy - (Expected - Effective)` 是仍有机会做完的最晚开始刻度。这个估计假设回来后一直获配，临时等待仍可能使它落空。逻辑时钟使用 `TimeSpan.Ticks`。显示给角色的近似时长不参与实际判定。

## 3. 为提供者声明承诺

1. 先按[持续会话](mind_participation.md)实现正常的开始、投入和结算，按[中断手册](mind_interruption.md)提供只向 `lc.activity` 授权的 `interrupt` 事务。使用定长计时器时构造 `new ParticipationClock(provider, interruptible: true, resumable: true)`。所有参与模式都必须允许中断。
2. 自定义提供者要在同一 `Session` 发布正版本、`Effort` 和绝对 `FinishBy`。承诺保留期间，暂停的原键、会话号、版本、所需投入、已投入和截止刻度必须稳定。继续演化时只按正式获配区间累加。到达期限要按原会话给出确定终态。禁止因恢复再次领取授权。
3. 若一个来源的一个主题共用唯一业务位置，设置 `SensePort.RetainsSlot = true`。搁置时，角色仍可获知原来有权看到的环境和报价，只保留原做法。提供者还要在自身入口检查占用。该开关不承诺其他主题可以并行。
4. 本阶段适用于有确定工作量、由本人持续参与、无需带引语的行动。提供者须能主动终止并且原授权可以覆盖约定的整个期限。业务方可以让同一技术动作的不同会话采用不同承诺。样例只有劳动和练习开启保留，休息可中断，乘车受理后不开放本人取消。

## 4. 在什么窗口作什么决定

```mermaid
flowchart TD
    A[前台投入] --> B{当前复核}
    B -->|继续| A
    B -->|中断且已证实| E[交付前台结果]
    B -->|可保留且本人选择| C[原项暂停并让出分配]
    C --> D{普通决定}
    D -->|做其他事| F[独立前台交接]
    F --> D
    D -->|选择同一原项| G{原条件和容量有效}
    G -->|获配| A
    G -->|无容量| C
    D -->|明确放弃| H[核实原会话终态]
    C -->|撤回或超时| H
    H -->|缺证| J[停止本段等待复核]
    H -->|已证实| K[保留其他前台结果]
```

- `Observation.CanPause` 只说明当次可选择搁置。`Preference` 说明倾向。同样倾向继续的两个人可能有不同的选择范围。
- `IEngagedCharacter` 的四参 `WeighAsync` 取得 `canPause`。旧三参实现仍可使用。纯文字角色由 Mind 注入 `During` 或 `DuringPause`。规划角色在 `resumable` 模式接受单个 `weigh`，参数只能为 `continue`、`pause`、`interrupt` 三者之一。`engaged` 模式只开放原来两项。
- 途中不得夹带新业务、目标、参数或便签。普通窗口重新看见原做法才可以接回，选中它不能再开副本。自由转述须经 DM 解释并由本人确认，准确指明的唯一做法仍走原有校验。`ActionChoice.Discard` 只在明确展示的普通窗口放弃当前保留进度。
- 计划便签中的 `pause` 和 `resume` 只管理角色自己的计划，不能暂停或恢复 Activity。提醒到期也只能使角色重新考虑。

## 5. 读取与排查

|受信入口或字段|判读方法|
|---|---|
|`lc.dm.next`|驱动选择前台与搁置边界中更早的一处。`Return` 表示该想起了，`PauseLimit` 表示必须检查是否还来得及。|
|`WatchMoment.Pause`|空值表示不能搁置。`Preferred` 只表示当前比较的结论。`Exclusive` 表示若改做该候选就不能同时保留原位置。|
|`lc.mind.resumption`、每段末 `Resumption`|查询最近一次搁置的状态。`Stage == Paused` 才表示当前仍有搁置。`Saved` 和 `Remaining` 记录最近一次暂停时的进度，接回后不会充当实时进度条。|
|`FromTurn`、`Turn`、`OperationKey`|分别核对最初决定、最近搁置或接回表态、原尝试。过期没有主动表态，`Turn` 为零。|
|`Due`、`Reminders`、`Pauses`、`Away`|下一提醒、已消费的提醒数、同一键搁置次数、已结束的离开区间之和。暂停中当前尚未结束的区间另按 `Now - At` 核算。|
|`Purpose.Update`、`Valuation.Received`|结果交接后的普通窗口才可能出现。检查最初的 `FromTurn`、完整有效投入和独立变动凭据。|

一个运行段可能先接回再完成。要检查这两步，查看 `Run.Events`，不要只看段末状态。后续新任务可以正常进行，上一项的 `Completed` 或 `Expired` 仍会留作最近一次诊断。

## 6. 可执行示例

这个离线角色在途中决定保留工作，临时喝一口水，然后再选原做法。示例检查接回时是否沿用原键、最后一个刻度是否计入投入，以及是否只结算一次。测试角色只给出表态，不拥有时钟、资源或账户的写权限。

```csharp
using Avls.Framework;
using Avls.Life.Commerce;
using Avls.Life.Conductor;
using Avls.Life.Mind;
using Avls.MindLab.Archive;
using Avls.MindLab;

var profile = LifeAssembly.Resumable with { Breadth = 4 };
var job = new Job("index", "归档", "编目", 0, 3, 5, 1200);
await using var app = LifeAssembly.Build(89, 0, jobs: [job], profile: profile);
await app.StartAsync();
await LifeAssembly.OrientAsync(app);
var start = app.Now;
var driver = app.Client("director");
Accounts Account() => driver.Query(new("commerce.audit")).Result.ReadAs<Accounts>();
ResumptionView Progress() => driver.Query(new("lc.mind.resumption")).Result.ReadAs<ResumptionView>();
await using var session = new MindSession(app, new ReturnHandbookActor());
var run = await session.RunUntilAsync(start + TimeSpan.FromSeconds(64));
var paused = run.Events.Single(e => e.Latest.Stage == "Paused").Latest;
var resumed = run.Events.Single(e => e.Latest.Stage == "Resumed").Latest;
if (paused.OperationKey <= 0 || paused.OperationKey != resumed.OperationKey ||
    Progress().Away != TimeSpan.FromSeconds(4).Ticks || Progress().FromTurn != 1)
    throw new InvalidOperationException("没有接回同一份原进度。");
var due = start + TimeSpan.FromSeconds(304);
await session.RunUntilAsync(due - TimeSpan.FromTicks(1));
if (Account().Balance != 0) throw new InvalidOperationException("提前入账。");
await session.RunUntilAsync(due);
if (Account().Recent.Length != 1 || Account().Balance != 1200 || Progress().Stage != "Completed")
    throw new InvalidOperationException("原始劳动没有准确收尾。");

/// <summary>只用第一人称表态驱动验收。</summary>
sealed class ReturnHandbookActor : ICharacter
{
    private readonly Queue<string> _choices = new(["做一份归档", ActionChoice.Pause, "喝一口水", "做一份归档"]);

    /// <summary>按本例预设意愿答复。</summary>
    /// <param name="experience">本人本次所见。</param>
    /// <param name="cancellation">取消通知。</param>
    /// <returns>一次选择。</returns>
    public Task<string> DecideAsync(string experience, CancellationToken cancellation) =>
        Task.FromResult(_choices.TryDequeue(out string? choice) ? choice : "先等等");
}
```

## 7. 回放、离开与续跑

在仓库根目录完成 Release 构建。下列命令均为离线运行，写入时须选用不存在的路径。首段停在已搁置的普通窗口。第二段从空实例复核前缀，再继续原记录。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --resumable --start 89 0 1800 --jobs docs/evidence/mind/interruption/long.json --minutes 60 --rounds 2 --record paused.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --resume paused.json --rounds 6 --record joined.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/resumption/deepseek-brief.json
python -B tools/verify_resumption.py
```

`--away 2 1` 表示在第二个运行段结束后离开一个逻辑小时。只在下一步为普通思考时允许离开。期间世界仍会推进，个人不会表态。`--resume` 可接续下一步为 `Mind` 或 `Reconsider` 且上次停于 `TurnLimit` 的第三至第十版记录。不能改换来源，单次新增最多十二轮，第三至六版总计最多二十四轮，第七至十版最多四十八轮。

## 8. 故障与验收

- `ResumeBlocked` 表示本人想接回，当前却无法获配。保持原进度、原时限和同一次暂停。重新选择前检查可见性和资源。
- `Changed` 表示原机会已被撤回或换版，`Expired` 表示已过最晚起点，`Discarded` 表示本人明确放弃。只有原会话确认收尾后才移除保留。新工作须重新决定。
- `ReviewRequired` 表示缺少可信交接。`UnconfirmedPause` 需核对原证据，`UnconfirmedHandoff` 表示收尾被拒绝。不要自动重发控制，不要假定已经释放。提供者独立给出可靠终态后可以重新核对。
- 参见[架构推导](../architecture/mind_resumption.md)、[真实对照与验收](mind_resumption_report.md)、[独立验算](../../tools/verify_resumption.py)和[接续集成测试](../../tests/Avls.Life.Mind.Tests/ReturnIntegrationTests.cs)。自动验收从记录重演，不依赖在线凭据。
