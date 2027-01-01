# Mind 在办感知与重规划接入手册

> 这份文档记录历史机制，代码现位于 [MindLab 历史实现](../../samples/Avls.MindLab/Archive)。当前实现见[角色自主判断](../architecture/mind_subjective.md)。下文的旧配置类型现名为 `RecordedProfile`，仅在样例中使用。

## 1. 选择装配

已有角色可以在 `RecordedProfile` 设置 `Engagement = new EngagementPolicy()`。需要有效的 `Planning` 和至少一项个人需要。没有独立计量条件时可以按定性目标权衡。配置不包含任何业务词表。已有端口、目标关联、DM 路由和动作清单继续分别装配。

|入口|运行方式|
|---|---|
|`LifeAssembly.Build()`|保留原基础装配。|
|`LifeAssembly.Intentional`、`--life --valuation`|第四版自主协议。保留第八阶段的定量价值与收益学习，等到交接才进行下一次普通决策。|
|`LifeAssembly.Adaptive`、`--life --adaptive`|第五版自主协议。沿用前一版角色需要和目标，增加在办策略。|
|`LifeAssembly.Resumable`、`--life --resumable`|第六版协议。符合条件时另可[保留进度](mind_resumption.md)。本手册其余示例沿用第五版。|
|`LifeAssembly.Managing`、`--life --portfolio`|第七版，启用[多项事务](mind_portfolio.md)。|
|`LifeAssembly.Reflective`、`--life --reflection`|第八版，启用[自我反思](mind_reflection.md)。|
|`LifeAssembly.Integrating`、`--life --recorded`|第十版，启用[价值形成与整合](mind_values.md)。|
|`LifeAssembly.Evolving`、`--identity`|第九版，启用[自我概念与人格连续性](mind_identity.md)。|
|`--life --recorded --profile 文件`|按文件声明的能力选协议。省略 `Engagement` 不会隐式开启途中询问。样例会在需要长期规划时补上缺省的 `Planning`。|

```mermaid
flowchart LR
    D[查询下一边界] --> H{有真实交接吗}
    H -->|有| R[Reconcile]
    H -->|无| O[Observe]
    O -->|仅感知| D
    O -->|需本人选择| W[Reconsider]
    W -->|继续| D
    W -->|中断| C{提供者确认}
    C -->|拒绝| W
    C -->|确认| P[按反馈重排]
    R --> P
    P --> M[Mind 普通窗口]
```

## 2. 配置及证据

[EngagementPolicy](../../samples/Avls.MindLab/Archive/Engagement.cs) 的参数均为整数。时间由模拟时钟给出，业务计时和服务计费分别处理。

|字段|范围|默认|影响|
|---|---|---|---|
|`ReviewMinutes`|1–60|10|缺少刺激时主动复查。|
|`QuietSeconds`|1–300|20|一般变化的合并时间，不能长于复查间隔。|
|`SwitchCost`|0–50|8|更换当前活动的主观代价。|
|`Margin`|0–30|6|优势严格超过此值才倾向改道。|
|`RetryMinutes`|1–60|3|主动中断后暂缓自动推荐原对象的时间。半小时提醒独立保留。|

机会端口可以用 `AllowsDuration: true` 只允许时长预期。`ActionEstimate(null, ticks)` 表示未知收益和公开耗时。零代表即时，空值代表未知，禁止负值和超过一天的估计。未启用相应计量能力的端口不能借此提供收益。动作开始后，提供者可在 `Session.Effort` 发布本人可见的投入和预期总量。持续计量不递增终态版本。

## 3. 接入新的动作

1. 先按[持续会话手册](mind_participation.md)配置正式投入和业务结算。需要允许主动放弃时，构造 `ParticipationClock(provider, interruptible: true)`，由 `Register` 授权，`Bind` 固定本提供者的本地命令 `interrupt`。
2. 提供者实现同名导出事务，参数严格为 `string sessionId` 和 `long operationKey`，返回 `bool`。使用定长计时器时直接委托 `_clock.Interrupt(ctx, sessionId, operationKey)`。自定义提供者用 `ActionSpec.InterruptCommand` 声明本地名称，由 Activity 核对契约、版本和调用权限。只向 `lc.activity` 开放 `Access.Invoke`。
3. 只能结束原会话。核对唯一会话号和原键，清除在办占用，写入更高版本的 `Eligible=false, Completed=false`。由 Activity 完成同一次控制的交接。不要在此回调里再次发送完成信号、发工资、提升技能或启动后续动作。
4. 模式的 `Interruptible` 限制是否允许打断，动作还必须显式支持主动结束。失去分配时，仅当所有模式均允许打断才可请求结束。`Effect.Accepted` 的被动过程不能借此取消。`Pause`、`Resume`、`Withdraw` 的契约见 [Activity 手册](activity.md)。

## 4. 角色和提示词

`IEngagedCharacter.WeighAsync` 接收第一人称描述、倾向与取消信号。输出只能是 `ActionChoice.Continue` 或 `ActionChoice.Interrupt`。仅实现 `ICharacter` 时仍走 `DecideAsync`，也必须遵守该窗口的两种表达。普通业务意图另开窗口解释。

使用 [PlanningCharacter](../../src/Avls.Life.Conductor/PlanningCharacter.cs) 时，`MindPrompts.During`、`DuringLayout`、`WeighDescription`、`Weighed` 由 Mind 注入。规划角色只能调用一次 `weigh`，参数为 `{"choice":"continue"}` 或 `{"choice":"interrupt"}`。调度器不给角色原键、账本、诊断分数或未来事件。不得将 `WatchMoment` 原样拼进任何提示。专用表态不经过 DM 的自然语言模型。成功提交的对话沿用原有历史上限和复用机制。

## 5. 观测及排错

|可信入口或字段|读取方式|
|---|---|
|`lc.dm.next`|只读。`Observe` 表示可在 `At` 检查，`Reconsider` 表示需要本人表态。`Activity` 继续沿真实边界推进。|
|`lc.dm.observe_action`|受信驱动执行。重新核对原交接，只有真正到点才返回非空 `ActionObservation.Moment`。|
|`LifeEvent.Watch`|读取 `Selected`、`Feeling`、`Current`、`Best`、`Friction` 与 `Margin`。`Turn=0` 时本次检查没有调用角色。|
|`LifeEvent.Decision`|取舍轮的 `Cause` 为 `Reconsider`。`Decision.Turn` 是表态轮，`Latest.Turn` 仍属于原行动。|
|`lc.mind.replanning`|查询最近一次实际重规划。检查 `Turn` 和 `At` 是否属于当前窗口。`Availability` 只描述替代项的可见性，`Plan` 说明是否保留、继续、改换、重排或等待。|
|`Purpose.Update` 与 `Valuation.Received`|交接后下一普通窗口才消费。先核实 `FromTurn`，再核实原动作、有效投入和真实变化。|

普通感知受步数限制。`maxTurns: 0` 可以观察并停在待表态处。`maxSteps` 用尽后从当前逻辑时刻继续。迟到、换版或受阻时重读交接，不能自动补发。空白或非法工具回答不会写入有效历史。真实结算先于同刻的感知。

## 6. 最小可执行对照

这个样例由测试角色指定首个动作，在复核时采纳 Mind 倾向。时间、机会评估和是否开窗全部交给正式驱动。第一次运行只给一轮预算，第二次在原刻度交出表态。把整段交给 `tools/verify_examples.py` 可以编译执行。

```csharp
using Avls.Framework;
using Avls.Life.Commerce;
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.Life.Mind;
using Avls.MindLab.Archive;
using Avls.MindLab;

var profile = LifeAssembly.Adaptive with { Breadth = 4 };
var job = new Job("entry", "资料整理", "录入", 0, 3, 40, 1200);
await using var app = LifeAssembly.Build(dryMinutes: 89, awakeMinutes: 0, jobs: [job], profile: profile);
await app.StartAsync();
await LifeAssembly.OrientAsync(app);
await using var session = new MindSession(app, new InterruptionHandbookActor());
var boundary = app.Now + TimeSpan.FromMinutes(1);
var before = await session.RunUntilAsync(boundary, maxTurns: 1);
var watch = before.Events.Single(e => e.Watch?.Turn > 0).Watch!;
if (before.Next?.Mode != DriveMode.Reconsider || watch.Current!.Effort != TimeSpan.FromMinutes(39).Ticks ||
    !watch.PreferSwitch || watch.Best is null)
    throw new InvalidOperationException("没有按剩余投入重新权衡。");
var after = await session.RunUntilAsync(boundary, maxTurns: 1);
var stopped = after.Events.Single(e => e.Latest.Stage == "Stopped");
var wallet = app.Client("director").Query(new("commerce.audit")).Result.ReadAs<Accounts>();
if (stopped.Latest.Turn != watch.FromTurn || stopped.Decision?.Turn != watch.Turn ||
    stopped.Latest.OperationKey != watch.Pulse.OperationKey || wallet.Balance != 0)
    throw new InvalidOperationException("中断的归属或结算不正确。");

/// <summary>仅用于示范在办表态，普通窗口给出一个测试输入。</summary>
sealed class InterruptionHandbookActor : IEngagedCharacter
{
    /// <summary>给出初始选择。</summary>
    public Task<string> DecideAsync(string experience, CancellationToken cancellation) =>
        Task.FromResult("做一份资料整理");

    /// <summary>示例直接接受倾向。真实角色可以自行选择。</summary>
    public Task<string> WeighAsync(string experience, string preference, CancellationToken cancellation) =>
        Task.FromResult(preference);
}
```

## 7. 离线重建、续跑和实测

先在仓库根目录完成 Release 构建。以下命令不联网，前两个输出文件须事先不存在。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --adaptive --start 89 0 1800 --jobs docs/evidence/mind/interruption/long.json --rounds 1 --minutes 60 --record prefix.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --resume prefix.json --rounds 7 --record joined.json
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --replay docs/evidence/mind/interruption/deepseek-strain.json
python -B tools/verify_interruption.py
```

`--start` 只设置经过的口渴分钟数 0–90、清醒分钟数 0–239、模拟投递延迟秒数 0–10800。未指定时的初始口渴与清醒时间分别为 55 和 30 分钟，延迟为 37.1234567 秒。`--minutes` 为 1–180。单次新增 1–12 轮，累计至多 24 轮。`--resume` 要求同来源且上段达到轮数上限，原样继承配置，从空实例重演全部前缀。可以停在 `Mind` 或 `Reconsider`。`--away` 只允许在普通窗口前离开。

需要实际服务时使用 `--live` 和进程级 `DEEPSEEK_API_KEY`，限获准的模拟输入，按服务实际用量计费。下面是一组新运行的输入，模型的再次回答可能不同。留档使用新路径，失败不写入不完整轨迹。

```bash
dotnet run --project samples/Avls.MindLab -c Release --no-build -- --life --adaptive --live --profile docs/evidence/mind/interruption/balanced.json --jobs docs/evidence/mind/interruption/thin.json --start 44 119 60 --rounds 7 --minutes 60 --record live-prefix.json
```

## 8. 边界与验证

运行 [verify_interruption.py](../../tools/verify_interruption.py) 可复算主观取舍、原键时长、工资守恒、反馈与计量。它也会重建待表态的断点并拒绝篡改。单元测试另覆盖资源暂停、同刻完成、输入晚到、睡眠、过期和提供者回滚。完整对照见[实测报告](mind_interruption_report.md)，公式与边界见[架构设计](../architecture/mind_interruption.md)。

本阶段保留单角色、一个在办位置。主动结束会放弃未完进度。需要可保存的中间成果时，应由相应业务提供者定义可见成果、恢复资格与结算。不要将一段主观记忆当作可执行存档。
