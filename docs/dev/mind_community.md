# 共同世界开发手册

[架构决策](../architecture/mind_community.md) · [实测与验收](mind_community_report.md) · [装配代码](../../samples/Avls.MindLab/Community.cs) · [共同调度](../../src/Avls.Life.Conductor/CommunityLoop.cs) · [实验入口](../../samples/Avls.MindLab/CommunityRecord.cs)

## 1. 先确定状态的归属

首次阅读建议从一次普通应聘往下追。角色在自己的窗口里看见一份工作，DM 核验意向，Activity 调用本人经济插件开始参与。经济插件先核对本人资格和地点，登记本人申请。公共雇主统一核定班次、剩余工资和各人的申请。落选者得到本次结果，获配者还须投入劳动。最后由同一时刻的本人账本和雇主账本交叉核对实际工资。

```mermaid
flowchart TD
  subgraph A[居民甲]
    am[Mind 与个人记忆] --> ar[角色 Agent]
    ar --> ad[DM 与语义通道]
    ad --> aa[Activity]
    aa --> ap[个人 World 与 Commerce]
    ap --> am
  end
  subgraph B[居民乙]
    bm[Mind 与个人记忆] --> br[角色 Agent]
    br --> bd[DM 与语义通道]
    bd --> ba[Activity]
    ba --> bp[个人 World 与 Commerce]
    bp --> bm
  end
  ap <-->|申请与交接| sp[公共库存与位置]
  bp <-->|申请与交接| sp
  ap <-->|工单与结薪| em[共同岗位与预算]
  bp <-->|工单与结薪| em
  step[共同时间推进] --> sp
  step --> em
```

截止时间、参与时长、金额、地点和物件数量都由可执行的插件维护。LLM 可以自行选择等待、工作、出行、学习或放弃。它的计划、对别人的推测、口头声称和旧记忆都没有修改公共真值的权限。源码没有用人名、物名、行动短语或已有案例去决定获配者。

## 2. 在一个应用中装配

下例使用 [MindLab](../../samples/Avls.MindLab) 的装配函数。`town` 是从[示例环境](../../samples/Avls.MindLab/Environments/commons.json) 读入的 `Community`。应用方为每人各提供一个实现 `ICharacter` 的角色和一个 `IMeaningInterpreter`。两个委托都要返回该居民自己的服务实例。若模型需要工具和历史，使用 `IPlanningCharacter` 的构造重载，参照 `ResidentChannel` 和 `Tape.Open`。

```csharp
using Avls.Framework;
using Avls.Life.Dm;
using Avls.Life.Commerce;
using Avls.Life.Conductor;
using Avls.MindLab;

/// <summary>调用方为每人提供独立的角色与语义服务，并负责释放它们。</summary>
public static class SharedWorldExample
{
    /// <summary>启动一个共同世界，为每位居民独立决策并核对公共雇主的资金占用。</summary>
    public static async Task<CommunityRun> RunResidentsAsync(Community town,
        Func<string, ICharacter> actor, Func<string, IMeaningInterpreter> interpreter,
        CancellationToken cancellation)
    {
        await using var app = LifeAssembly.BuildCommunity(town);
        await app.StartAsync();
        await LifeAssembly.OrientCommunityAsync(app);
        var sessions = new List<MindSession>();
        try
        {
            foreach (var person in app.ModelScopes)
                sessions.Add(new MindSession(app, actor(person.Name),
                    interpreter(person.Name), scope: person));

            var target = app.Now + TimeSpan.FromHours(2);
            var run = await MindSession.RunTogetherAsync(sessions, target,
                maxBatches: 8, maxSteps: 1024, cancellation: cancellation);
            var audit = app.Client("observer").Query(new("employer.audit"));
            if (audit.HasResult)
                Console.WriteLine(audit.Result.ReadAs<EmployerView>().Reserved);
            return run;
        }
        finally
        {
            foreach (var session in sessions) await session.DisposeAsync();
        }
    }
}
```

下面的离线检查可以接在同一个示例项目中，从仓库根运行。这里的两个测试替身只用来验证装配和交接，实际实验由后文的独立模型驱动。

```csharp
using Avls.Life.Conductor;
using Avls.Life.Dm;
using Avls.MindLab;

var settingsFile = "samples/Avls.MindLab/Environments/commons.json";
var town = System.Text.Json.JsonSerializer.Deserialize<Community>(File.ReadAllText(settingsFile))
    ?? throw new InvalidDataException("缺少共同世界配置。");
var trial = await SharedWorldExample.RunResidentsAsync(town, _ => new IdleResident(),
    _ => new MeaningInterpreter((_, _, _) => Task.FromResult("""{"kind":"wait","pick":0}""")),
    CancellationToken.None);
if (trial.Turns < town.People.Length || trial.Stop is not (LifeStop.TurnLimit or LifeStop.Horizon))
    throw new InvalidOperationException(trial.Detail);
Console.WriteLine($"已运行 {trial.Batches} 批，参与表态 {trial.Turns} 人次。");

/// <summary>仅用于验证从观察到自然语言答复的接线。</summary>
sealed class IdleResident : ICharacter
{
    /// <inheritdoc />
    public Task<string> DecideAsync(string experience, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return Task.FromResult("我先等一等。");
    }
}
```

`observer` 是装配方的核账身份。角色接收当事人的自然语言，不持有应用对象。宿主要保管 `app.Client` 的创建权，不能让模型决定登录名。确认一切对外输出都来自正确的组，尤其要避免将录制器里各人的原话拼进公共提示。

## 3. 配置居民和资源

| 配置 | 单位与范围 | 作用 |
|---|---|---|
| `Environment` | 既有生活配置，必须有 `Economy` | 世界、共同起点时刻、商店、班车和默认个人条件 |
| `People` | 2 至 8 人，`Id` 为互异的单段标识，至多 24 个字符 | `Persona` 必填。`Start`、`OpeningFen`、`Body`、`BagGrams` 可覆盖默认值 |
| `Perception`、`Projects` | 各人可选 | 单独装配感知规则和个人项目。缺省值沿用当前生活装配 |
| `Jobs` | 1 至 2 个岗位 | `PayFen` 以分计。`Shift` 为空是远程件，现场工作按 `Limit` 限制每班结薪与在办总数 |
| `Environment.Economy.EmployerFen` | 非负整数，分 | 全体岗位共用，保留部分不可再接单。`OpeningFen` 则是每人的期初余额 |
| `World.Goods[].Count` | 每批 1 至 100 份 | 公共初始份数。`RefillMinutes` 以分钟为周期，每次最多加一份，按既有物件规则与过期、移动互斥 |
| `JobOffset`、`SupplyOffset` | 非负整数，按总人数取余 | 初始同刻顺位。用于可重复的初始条件对照，默认均为 0 |

地点、批次与报价仍按[生活环境](mind_habitat.md)、[经济与交易](mind_economy.md)、[班次与通勤](mind_roster.md)的校验规则配置。共同世界额外校验地图与物件定义、环境纪元、岗位定义和资金约定。调整居民的地理起点、背包或身体无需复制一份公共物资。

仓库另附三份可直接交给 `--settings` 的起点。分别是[同处一地且期初没有现金](../../samples/Avls.MindLab/Environments/commons-jobs.json)、[身体状态与钱包不同](../../samples/Avls.MindLab/Environments/commons-refill.json)和[四人分住两地，两个岗位共用资金](../../samples/Avls.MindLab/Environments/commons-river.json)。配置描述初始条件，居民自行决定做什么。两份 `-first` 对照沿用三人配置，各自仅将 `JobOffset` 或 `SupplyOffset` 设为零。

## 4. 身份、时间和交接

1. 在同一构建器上创建公共插件。用一个 `PluginScope` 实例装配同一名居民的主体与插件，并只导入需要的公共提供者。全名由 Framework 创建。如 `lin.actor` 通过自己的 `lc.mind.observe` 看见的仍是林本人的窗口。全局提供者收到的真正调用方含作用域前缀。
2. `StartAsync` 后执行一次 `OrientCommunityAsync`。公共方先登记各人起点，个人插件随后投递环境初始状态。额外来信可由宿主用 `app.Client(scope.Member("inbox"))` 提交 `im.deliver`。共同运行没有预置来信，单人样例的 `DeliverySeconds` 在此不产生任务。
3. 用同一应用全部成员调用 `MindSession.RunTogetherAsync`。应用方在这段期间交出显式推进权。每个居民有专属服务计时、在途工作和历史。调用顺序不指定获配顺序，单个成员不能独自调用 `RunUntilAsync` 推动整个世界。
4. 每个边界先确认已有行动结果，再观察在办动作。需要思考的人在同一逻辑时刻进入独立的服务调用。不需要思考的人继续自己的安排。取所有成员最早的已知动因，使用带版本的单步推进，业务预测可以更早停下来。
5. `Run.Turns` 是实际参与本次表态的人次，`Run.Batches` 是同刻批数。一次批次可含多次表态，也可以有多次观察、交接和连续演化。谁接到工作、谁拿到货看 `Claim.Phase`、考勤或交接凭据，不能由 `Admitted` 或一句角色表态推断。
6. `StepLimit` 表示内部步数用尽。剩余步数不够全体到点成员时不拆批。`TurnLimit` 表示已到下一次表态机会。`Horizon` 表示达到目标时刻。`ReviewRequired` 和 `Incomplete` 要核对未完成的交接或服务。已接纳的事实不会因另一人的请求失败被撤回。

## 5. 接入另一种稀缺资源

[申请端](../../src/Avls.Life.Participation/Claims.cs) 和[公共端](../../src/Avls.Life.Participation/ClaimDesk.cs) 只约定参与、原键、成员和时序，供需规则留给业务所有者。

| 阶段 | 个人提供者 | 公共所有者 |
|---|---|---|
| 申请 | 受权 Activity 启动实际参与后调用 `Apply`，写入 `Pending` | 只读声明过的各人申请。按待办预测一个刻度后的边界 |
| 裁决 | `allocation` 仅接受绑定服务与本人原键。`Decide` 拒绝时通知 Activity | 对照实际余量、场所或班次取 `Line`，对每份申请调用一次 `Resolve`。获配变为 `Held`，其余为 `Denied` |
| 履约 | 以本人原键核对投入、工具、地点、支付和交付。成功才 `Close(..., true)` | 配合所有者的正时长协调回调，按本刻 `Taken` 和交接凭据统一入账 |
| 退出 | 中断、过时和失败调用 `Close(..., false)` 或 `Expire`，变为 `Released` | 预留失效，刷新可用量。暂停不等于退出 |
| 对外 | 只呈现本人确能感知的现象，角色不会收到管理表 | 通过 `Notify` 触发各居民重新投影，再在提交前查守恒条件 |

同刻冲突时先按各岗位当前轮候选出不超过班额的队列，公共预算不足时只比较各队首，逐单预留整份工资。每个物件批次独立轮换。首批偏移量和实际成员排序都写入可重建的装配。没有人有权自动替未获配者改投另一岗。晚到的申请不会抢走已经保留的名额。

物件有时效或营业窗口时，由个人提供者在 `ClaimPort.Apply` 里传入 `availableFor`，其值为从现在到最早失效边界的时长。关门时不能仍占一份，过期也不可继续保留。哪怕投入正巧足够，交付处还要核验物件此刻能否使用。公共端使用同一刻度的最终状态对账。可参考[公共物件申请](../../src/Avls.Life.World/SharedSpace.cs)。

整批搬走、用掉一份、买一份和现场服务的交付规则不同。增加资源类型时同时设计认知投影、申请量、完成凭据、失效与归还、同刻冲突顺序和最终校验。若某种资源有自己的占用区间、价格或多个并发持有者，应在该业务中表达这些规则，不能只加一条自然语言告示。

## 6. 运行、重演和续接

从仓库根目录执行。离线重演不读取密钥。新实验使用官方 DeepSeek，需在启动进程中提供 `DEEPSEEK_API_KEY`。在线命令会产生真实服务用量，输出必须使用新路径。

```powershell
dotnet build Avls.sln -c Release -warnaserror
$lab = "samples/Avls.MindLab/bin/Release/net9.0/Avls.MindLab.dll"
dotnet $lab --community --replay docs/evidence/mind/commons/jobs.json
dotnet $lab --community --replay docs/evidence/mind/commons/refill.json --reverse
python -B tools/verify_community.py
```

```powershell
dotnet $lab --community --live --batches 6 --minutes 90 --record first.json
dotnet $lab --community --live --resume first.json --batches 6 --record next.json
dotnet $lab --community --live --settings samples/Avls.MindLab/Environments/commons.json --batches 6 --record alternate.json
```

- 新实验缺省为 180 分钟上限、6 批。单次最多 12 批，含已核对前缀最多 96 批，目标跨度最多 1440 分钟。`--resume` 固定原条件和目标。每一次接续必须从空应用重建全体成员的完整前缀，通过后才读取凭据。`--reverse` 仅用于离线重演。
- 缺省社会插件的共同世界使用协议十七，原协议十六的资料仍可重演和接续。两版按批保存 `Run`、`Employer`、`Commons` 和逐居民 `People`。每次归档的总用量包含前缀。统计多次接续时只保留最长有效档，并单独计算未形成完整批次的请求与无效信封。
- 协议十七保留连续数字之间的冒号。独立解释者可收到包含时刻或比例的完整表述。其后若有明确的正文分隔或引号，真实消息仍留在 DM。早期档案为保持输入一致，接续时沿用原有拆句规则。
- 如服务中断，程序停止，已完成的新批次可保存至输出名追加 `.prefix.json` 的文件。失败批次不会冒充完整样本。若本段首批失败，原档仍可使用。不要自行改回复、粘贴两份存档或无限重试。
- 角色工具的原文和反馈在本人有界历史中保留。多人装配给出一次可见序号修正机会。只有格式正确、引用了当前窗口之外位置的提议才按此规则整体退回。重提仍由本人完成，与既有工具补问共享次数和截止时间。失败时没有旧序号转换、默认计划或代选。
- 录制对象包括合成人设、本人便签、原文和工具参数。它适用于受信测试端，生产日志需另行控制访问和保存期。重放能证明记录与实现一致，不能单独证明服务来源或防止有人重制整档。

## 7. 如何判断相互影响

先固定初始状态和意向，再只改变一件事实。可以少一位申请人、换一个合法首轮顺位、增加一份库存或改变另一人是否中断。若交接、下一次观察或对方可执行的行动没有随之变化，应从公告、原窗口校验和实际状态三处查起。

| 检查面 | 入口 | 核对内容 |
|---|---|---|
| 身份与授权 | [PluginScopeTests](../../tests/Avls.Framework.Tests/PluginScopeTests.cs) | 相同插件在两组安装，串读、错误主体、越权取消、回滚和每个模型的白名单 |
| 私人数据 | [CommunityPrivacyTests](../../tests/Avls.Life.Mind.Tests/CommunityPrivacyTests.cs) | 同号私信、互不串读、个人回复、会话重连与历史分离 |
| 共同推进 | [CommunityLoopTests](../../tests/Avls.Life.Mind.Tests/CommunityLoopTests.cs) | 返回先后、部分失败重接、分段与整段、取消、八人批次和预算 |
| 同时表态 | [CommunityDecisionTests](../../tests/Avls.Life.Mind.Tests/CommunityDecisionTests.cs) | 先后或同时返回、解释失败续接、固定自己的选择只改变另一人的决定，核对第三人购得实物与否 |
| 岗位 | [SharedWorkTests](../../tests/Avls.Life.Mind.Tests/SharedWorkTests.cs) | 真实有效工时、过期公告、释放、岗位队列与同刻计件 |
| 钱包与交付 | [SharedEconomyTests](../../tests/Avls.Life.Mind.Tests/SharedEconomyTests.cs) | 不同岗位共同资金、工具资格、付款与到账、拒付者不能垄断 |
| 公共物件 | [SharedSupplyTests](../../tests/Avls.Life.Mind.Tests/SharedSupplyTests.cs) 和 [PublicObjectTests](../../tests/Avls.Life.Mind.Tests/PublicObjectTests.cs) | 同批供给与补充、隐藏和异地发现、整批移动、到期失效、关门再开与实际摄入 |
| 工具反馈 | [AgentProtocolTests](../../tests/Avls.Life.Mind.Tests/AgentProtocolTests.cs) | 仅原窗口补问一次，畸形调用与重复错误仍须拒绝 |

维护者还应运行 [Python 独立检查](../../tools/verify_community.py)。它核对事件、通道用量和公共账，调用 .NET 正序与倒序重演，再检查篡改是否被拒绝。自由运行能展示角色在特定环境中的选择。改变一个条件并固定其他输入的实验，才用于证明该条件确实产生了差异。

### 八人长时检查

```powershell
python -B tools/verify_community_long.py
```

可从仓库根目录单独运行[长时检查](../../tools/verify_community_long.py)。它在临时项目中编译[测试程序](../../tools/probes/CommunityTrial.cs)，清除子进程中的密钥变量，使用 `commons-refill.json` 的起点循环生成八个独立身份。每人有自己的随机源，只从当下看到的原选项取样。复核在办动作时依照该窗口允许的继续、中断或暂停作答。测试计时器为每个本地答复计四秒服务时间，生活中的实际耗时仍由各个业务提供者计算。该检查不用模型，也不评估决策是否像人。

正向装配每 40 批重建会话，反向装配每 9 批重建，同时交换会话输入顺序。两次都以两小时为目标。每段核对公共钱款、预留工资、个人收支、持有与摄入。到点后逐字节比较所有生活事件和最终状态，打印一致内容的摘要。每次只比较同一构建内两次试验的结果，随机序列和 JSON 表达可能随运行库变化。

## 8. 扩展限制与成本

同一个逻辑世界内最多八人。一次决策批的并发人数不超过到点人数，一人一条角色通道和一条语义通道。每人的角色历史缺省至多 16 轮、49,152 字节、6 小时，完整轮次按既有策略移出。服务分钟额度按成员分别计量。调用量还包括计划工具、确认、澄清和按需语义解释。

每次正时长推进都会核实已声明的公共关系。简单轮候最多扫描八人，每批物件和岗位数量也有上限。多人世界的空间、通讯、个人历史和合成录制档有不同的访问权限。运行时只需维护当下状态和有限历史，档案会随批数和人数增长。读取单份档案限制为 24 MiB，输入环境限制为 256 KiB。

[第二十阶段](mind_society.md) 已支持在场居民间的自愿买卖与双人合作。若今后允许加入、退出、跨世界迁移或多人共乘，应先定义身份生命周期、进行中预约、撤销规则和交付证据。单人 `--life` 的历史协议仍按原设置运行，公共模式从独立入口启动。
