# Mind 核心开发手册

适用程序集为 `Avls.Life.Mind`。读者可从第 6 节直接运行一个最小问题，再按第 7 节定位对应的真实测试。

## 1. 职责与依赖

核心为单个角色计算“是否值得问、还缺什么、哪些能力可用、何时停下”。它给出判断和下一次可能需要处理的逻辑时刻。宿主拥有时间推进与提交权。实际动作仍需单独获得许可，见 [Framework 接入手册](mind_framework_dev_doc.md)。

```mermaid
flowchart LR
    Source["获准来源"] --> Window[SignalWindow]
    Window -->|选择可交付读数| Host["离线宿主"]
    Host --> Session[MindSession]
    Session --> Gate[SenseGate]
    Session --> Intake[Admission]
    Intake --> Schedule[Scheduler]
    Session --> Schedule
    Session --> Book[ReviewBook]
    Book --> Review[ReviewRule]
    Host --> Review
    Session --> Capacity
    Session --> IReasoner
    PlanningReasoner -. 实现 .-> IReasoner
    PlanningReasoner --> PlanSearch
    PlanningReasoner -->|只读投影| Query["Capability.Query"]
    Bridge["MindPlugin"] --> Gate
    Bridge --> Intake
    Bridge --> Schedule
    Bridge --> Review
    Bridge --> IReasoner
    Bridge -->|获准提案快照| ISnapshotReasoner
    PlanningReasoner -. 实现 .-> ISnapshotReasoner
```

同一份纯函数供离线宿主与框架插件使用。离线的 `MindSession` 独占日程与观测槽。框架插件用框架事务保存快照。两个入口不能同时拥有同一个角色的状态。图中 `Host` 是外部调用者的角色名。

v0.4 / v0.5 的提案由独立账本提供已核验输入。心理状态与动机判断分别在外部插件中完成，相关授权与时效见[外部插件接入手册](external_mind_dev_doc.md)。核心负责在获准的快照内选包求解。

## 2. 核心类型和不变量

| 类型或属性 | 写入与读取规则 | 约束 |
|---|---|---|
| `SignalWindow` | 来源把同一对象、同一代次的可合并读数折叠，按值更新窗口 | 包含首末值、最低与最高值、次数和两个方向的越界次数。精确节奏和独立脉冲须另行保留 |
| `SensePolicy`、`SenseInput` | 宿主绑定来源、通道、对象和代次。来源报告事实，不可借输入改变权限 | 投递号和事实版本均为正，连续游标可选。观测有效区间为 `[At, ExpiresAt)`，覆盖证明区间为 `[CoverageFrom, CoveredUntil)` |
| `SenseState`、`SenseReceipt` | 每通道各自维护已接受的最高投递号和最近 16 份回执。数组按只读访问 | 同号同参仅复用状态。超出历史窗口的旧号不得重新解释为新事件 |
| `SenseFeatures`、`SenseResult` | 宿主提供当前目标等局部特征，门控输出关注资格和保护标记 | 强度在 0 至 100 之间。关注阈值为 1 至 100，默认 60，持续高位默认降至 50 才可再触发 |
| `Job`、`Agenda` | 调度器通过复制产生新日程。角色外部只持有已提交快照 | 合并键由分类、主题、对象及实例组成。版本比较只在同键内生效。窗口为 `[Due, Until)`，内容代次独立于物理预约凭证 |
| `Option`、`FreeTime`、`ReviewBook` | 只检查获准的当前材料，宿主保证空闲分钟数对应预计复查点 | 检查最多 4 条引用，尝试至多 2 个许可组合。保存最近 16 个已审对象、实例、版本组合 |
| `Capacity`、`FairShare` | 宿主为可选项更新名额和额度。角色分配器仅持有轮转位置 | 同窗修订保留已用量，旧版本忽略。名额分配不证明计算完成 |
| `TopicPolicy`、`Requirement` | 仅装配方指定完成条件与策略 | 每题至多 24 单位、4 轮、10000 模拟毫秒。等级 1 至 3，目标与附加要求共同满足才结束 |
| `Capability`、`Material`、`Projection` | 目录复制输入与读者数组，能力仅读取获准投影 | 每个能力至多 8 个输入。读者为空引用表示无附加限制，空数组禁止所有能力读取。材料和各投影键值总量分别受 4096 UTF-8 字节约束 |
| `PlanPreference` | 宿主选择依据优先 QualityFirst、节约优先 EconomyFirst 或时限优先 DeadlineFirst | 比较路径的最低依据等级、总费用和预计完成上界。非法枚举值在装配时拒绝 |
| `ReplyKind`、`PackageReply` | 包可答复 Answer、要求补查 Need、无意见 NoOpinion 或报告反证 Contrary | 只允许一次通过核验的 Need。反证终止本题并留下争议 |
| `ReasonResult`、`PlanReport` | 面向受信调用者。宿主须核实结论状态与费用 | 已尝试的失败调用仍计费。报告中的模拟毫秒不等于处理器耗时 |

## 3. 生命周期、算法与成本

### 接纳与派发

1. 宿主先确认直接调用者，再按通道读取快照。门控校验权限、投递重放、时间、版本和覆盖。覆盖中断时状态为未知，可触发必要保护。
2. 分值取幅度、预期偏差、相关度和新颖度的最大值，再考虑等待补偿、重复与负载，限制在 0 至 100。默认模式下持续量得分回落到 50 或以下，会重新允许触发，并撤销尚未派发的普通状态判断。独立脉冲具有自己的实例键。
3. `Admission.Apply` 只返回拟提交的日程。若普通槽已满，调用者保留原通道水位和原日程，来源可以重投同号。接纳成功后才同时替换观测与日程。
4. `Scheduler.Next` 返回最早派发时刻，空日程无需预约。到点后检查内容代次，过滤失效项。每次仅处理一个任务，按 Bound、Sense、Review 分类，其后按截止、到期、主题、对象、实例比较。这个顺序只影响同一个角色的内部工作。
5. 离线宿主在休息或额度不足时消费并结束可选项，保留到期义务的独立机会。回顾若没有新问题也直接结束。只有推理器正常返回且费用合法，才扣可选预算、标记已审并提交余下日程。

### 选包与归并

1. 从全部目标向前置输入反推所需材料和等级，已满足的分支不再调用。共享前置取最严格的等级。每种待补材料只选择一个生产者。
2. 针对每条候选路径按前置就绪次序模拟排程。检查读权、候选成本、剩余轮数、各轮最长等待与材料过期时间。成环且无法推进时舍弃该路径。
3. 达标路径优先比较配置的第一指标，再按其他指标、轮数与稳定键裁决。每次查找至多保留 4 条候选，全题累计检查至多 128 个绑定。每 32 项记录一次续查。受限时无法证明全局最优。
4. 每轮先构造所有投影，再派发至多 8 项能力。虚拟延后能力每轮至多 2 项。整轮统一收束后，下一轮才可读取本轮材料。超时或无意见允许按策略重算，已经计费的绑定不能重试。相邻两轮之间间隔 10 模拟毫秒。

### 隔离与复杂度

- 单角色宿主串行使用，不自行加锁或启动后台线程。目录构造后只读，跨角色共享时委托本身必须可重入，不得捕获可变的角色私有状态。
- 离线推理抛错时日程尚未提交，费用和已审窗口不变，逻辑时刻仍然前进。框架中的根事务回滚由框架负责。任何回调造成的外部副作用不能靠本地记录撤销。
- 单次原始采样摘要更新为 O(1)。接纳最多比较和复制 16 份回执。日程扫描与快照复制为 O(n)，n 最多 32，含 16 个普通槽、8 个到期槽、8 个回顾槽。名额分配器单轮最多扫描全部角色一次。
- 装配按同一主题和输出组内的标识排序。若总绑定为 B，排序至多 O(B log B)，索引与声明大小线性相关。规划分支组合数可能快速增长，运行时受检查、轮数、工作空间和投影上限约束。每次重算从命中索引开始，工作空间至多 16 项。不能使用这些上限推导任意用户代码的最大执行时间。

## 4. 接口、返回和异常

参数的完整定义见各声明的中文 XML。下表列出使用时需要区别的结果。

| 入口 | 成功或幂等 | 拒绝、空结果或故障 |
|---|---|---|
| `SignalWindow.Start(int,int)`、`Add(int)` | 返回新窗口，原窗口保持不变 | 未初始化抛 InvalidOperationException，样本计数溢出抛 OverflowException |
| `SenseGate.Apply(SenseState,SensePolicy,string,SenseInput,long,SenseFeatures)` | Applied 或 Gap。重放可能同样返回原状态，需同时查看 Accepted | Denied、Invalid、Expired、Stale、Conflict 都不提交。非法绑定抛 ArgumentException |
| `SenseGate.Score(int,SenseFeatures)`、`EffectiveKind(SenseState,long)` | 返回关注分或当前有效种类 | 分值越界时截断。无有效观测时种类为 Unknown |
| `SenseGate.Expectation(SenseState,long,long,long,long)` | Observed、Pending、Unobserved 或 Unknown | 仅完整证明可以支持缺席判断。非法区间抛 ArgumentException |
| `Admission.Apply(Agenda,SenseResult,SenseInput,string,long,long,bool)` | 返回拟接纳或吸收的 Decision | 未接纳时沿用旧日程。负延迟抛 ArgumentOutOfRangeException |
| `Scheduler.Enqueue(Agenda,Job,out string)`、`Take(Agenda,long,out Job?)` | 接纳、合并或移除一项，未命中时可只清理过期项 | Busy 和非法输入不推进代次。代次溢出抛 OverflowException |
| `Scheduler.Next(Agenda)`、`Prune(Agenda,long)`、`Invalidate(Agenda,string,string?)` | 查看最早到期时刻、移除过期项或按对象与分类撤销 | 空日程的下次时刻为空。清理未命中时沿用原快照，代次溢出抛 OverflowException |
| `ReviewRule.Match(FreeTime,ReadOnlySpan<Option>,long,long)`、`Propose(string,string)` | 返回一条候选或一条提问 | 空档不够、旧线索、缺少授权或格式错误，在相应阶段返回空引用 |
| `ReviewBook.Check(Job)`、`Remember(Job)` | 先只读检查。调用者另行登记已审组合 | 已审或内容不合法时不产生问题。直接重复登记仍占槽 |
| `MindSession(IEnumerable<Source>,IReasoner,bool)` | 按通道构造独立角色 | 空来源序列引用或空推理器抛 ArgumentNullException。来源超限、重复通道或对象抛 ArgumentException |
| `MindSession.Receive(long,string,string,SenseInput,SenseFeatures)`、`Register(Job)`、`Step(long,long)` | Receive 提交一次观测，Register 登记内部条件，Step 消费至多一项 | 派发代次过旧时返回空引用。时间回退抛 ArgumentOutOfRangeException，违规计费抛 InvalidOperationException |
| `MindSession.SetQuota(long,long,int,long)`、`RememberReview(Job)` | 更新本窗可选额度，或预置一项已审组合 | 旧额度不生效。预置标记不验证提问内容，仅用于受信回放 |
| `Capacity.Amend(long,long,int,long)`、`Charge(long)` | 同窗更新上限，旧修订不改变原账目 | 费用超限或无名额时扣费抛 InvalidOperationException |
| `FairShare.Allocate(ReadOnlySpan<bool>,int)` | 按游标轮转返回获选索引，无申请时返回空数组 | 负名额抛 ArgumentOutOfRangeException |
| `PlanningReasoner(IEnumerable<TopicPolicy>,IEnumerable<Capability>)`、`Single(IEnumerable<string>,Func<string,string,string,string>)` | 冻结完整目录或构造单步判断目录 | 策略非法、标识重复、绑定无效抛 ArgumentException。Single 的空委托抛 ArgumentNullException |
| `IReasoner.Think(string,string,string,long)` | 同步返回 ReasonResult，完整材料允许零次调用 | 主题缺失为 UnknownTopic，输入不合格为 InvalidInput。不能解决时保持未决 |
| `ISnapshotReasoner.AcceptsInput(string,string)` | 装配时校验主题与外部材料别名 | `PlanningReasoner` 排除未知主题、正式目标、内部产物与保留时钟键 `mind_now` |
| `ISnapshotReasoner.Evaluate(string,string,IReadOnlyList<Material>,long,long)` | 接收主题、对象、已授权材料、派发刻度和预算，由规划器补入真实模拟时钟，使用同步能力 | 负刻度、非法材料、对象不匹配、空快照或材料达到工作空间上限返回 `InvalidInput` |
| `PlanningReasoner.Simulate(string,string,IEnumerable<Material>,long)` | 返回含每轮实际结果的 PlanReport | 预计赶不上总截止的路径不入选。实际等待达到绑定的正上限时记录 Timeout。明确反证为 Contested，预算不足可为 Unresolved。委托异常向宿主传播 |

## 5. 依赖和权限自检

[核心工程](../../src/Avls.Life.Mind/Avls.Life.Mind.csproj) 使用 .NET 9 基础类库。无第三方包、无 Kernel、Hosting、Activity 或具体外部模型依赖。核心不反向引用框架适配层。

对派生材料，路径模拟与实际执行都取生产者输出读权和上游材料读权的交集。若能力 A 计算剩余时间，而能力 B 要据此判断可行性，则原材料也须允许 B 处理。最终面向插件主体的披露由[提案账本](../../src/Avls.Life.Mind.Proposals/README.md)独立核验。

- [感知契约](../../src/Avls.Life.Mind/Perception/Contracts.cs) 仅保存受信通道与状态数据。[门控](../../src/Avls.Life.Mind/Perception/SenseGate.cs) 使用显式时间，不访问宿主客户端。
- [接纳算法](../../src/Avls.Life.Mind/Runtime/Admission.cs) 和 [日程算法](../../src/Avls.Life.Mind/Runtime/Scheduler.cs) 返回新快照。内核的预约凭证、事务句柄和全局顺序不进入这些类型。
- [认知契约](../../src/Avls.Life.Mind/Planning/Contracts.cs) 中的回调只接收投影。[搜索](../../src/Avls.Life.Mind/Planning/PlanSearch.cs) 不执行能力，[规划器](../../src/Avls.Life.Mind/Planning/PlanningReasoner.cs) 负责形成视图、计费与归并。宿主通过 `IReasoner` 注入实现。
- [离线宿主](../../src/Avls.Life.Mind/Runtime/MindSession.cs) 的时钟和额度由调用方交付。只有适配层可以把核准的结论交给独立决定方。程序集内普通委托不是隔离沙箱，未知或不可信代码不得直接注册。

## 6. 最小可运行示例

在引用 `Avls.Life.Mind` 的 .NET 9 控制台中运行。这里约定一刻度为一模拟秒。角色仅获准看到独立敲门声，重复交付相同脉冲不得生成第二题。

```csharp
using System;
using Avls.Life.Mind.Perception;
using Avls.Life.Mind.Planning;
using Avls.Life.Mind.Runtime;

var engine = PlanningReasoner.Single(["observe"],
    (_, _, text) => text == "Pulse:78" ? "核对门口" : "继续观察");
var channel = new Source(new SensePolicy("room", "sound", "door"), "observe");
var actor = new MindSession([channel], engine);
var knock = new SenseInput(1, 1, 10, 20, 78, "Pulse");
var accepted = actor.Receive(10, "room", "sound", knock);
var repeat = actor.Receive(10, "room", "sound", knock);
if (!accepted.Accepted || repeat.Accepted || actor.NextWake != 10)
    throw new InvalidOperationException("脉冲接纳或去重异常");
var outcome = actor.Step(10, actor.Generation);
if (outcome?.Result is not { Status: "Resolved", Conclusion: "核对门口", Calls: 1 }
    || actor.NextWake != null)
    throw new InvalidOperationException("回放结果不符合预期");
Console.WriteLine("Mind 核心示例通过");
```

## 7. 测试与反例对应关系

| 标识 | 实际入口 | 检查重点 |
|---|---|---|
| S01–S14 | [PerceptionCases.Run](../../tests/Simulation/PerceptionCases.cs) | 稳定输入、双边沿、漂移、阈值、失联、授权、回执恢复、随机窗口与完整数组回算 |
| R01–R32 | [RouteCases.Run](../../tests/Simulation/RouteCases.cs)、CheckGraph、CheckIsolation | 选包、时限、超时改道、依赖环、绑定数上限、同轮读权、等价集合与冲突 |
| T01–T14 | [RuntimeCases.Run](../../tests/Simulation/RuntimeCases.cs) | 过期、同题合并、睡眠、配额、队列满后原号重试、推理失败不提前登记 |
| A01–A13 | [离线程序](../../tests/Simulation/Program.cs) 的 SimulationCases.Run 与 Sweep、[Day.Run](../../tests/Simulation/Day.cs) | 11 个整日场景、同轨迹重放和 288 组参数矩阵 |
| K01–K04、O01–O02 | [DayReplay.RunAsync](../../tests/Integration/DayReplay.cs)、[OfferCases.RunAsync](../../tests/Integration/OfferCases.cs) | 共享输入在真实框架的结果，运行中提交、更新和撤回机会 |
| F01–F13 | [IntegrationCases](../../tests/Integration/Program.cs) | 真实事务回滚、唤醒补排、行为授权、重伤保护与过期 |

在项目根目录运行 `run-tests.ps1`，再从 `reports/checks.json` 与 `reports/integration.json` 对照编号。计时数据用于比较离线回放，不能用作角色逻辑输入。

## 8. 版本记录

| 基线 | 变更原因 | 兼容性与迁移 |
|---|---|---|
| 2026-12-29 · 对接上游 `3d97af6` 的首版 | 将三版设计的接纳、按需规划和回顾落到可独立回放的 C# 代码 | 核心使用单角色、单授权域，不内置长期记忆或远程回包执行器 |
| 2026-12-29 · 工程对齐 | 补充中文职责、字段不变量、分步因果说明、XML 和开发示例，以便在严格构建下验证 | 计算核心未改变方法签名、输入格式、阈值、搜索、预算和时间规则。原调用者无需迁移持久化数据 |
| v0.4 / v0.5 · 外部提案 | 新增受限材料快照入口并收紧派生产物读取范围 | 保留 `IReasoner.Think`。启用提案时须同时提供 `ISnapshotReasoner`，原先只授权给首个能力的材料须复核下游能力清单 |
