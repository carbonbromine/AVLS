# 外部插件与 Mind 接入手册 · v0.4 / v0.5

完整装配见 [ReportAssembly.cs](../../tests/Integration/ReportAssembly.cs)，模拟时钟和断言见 [MotivationFlow.cs](../../tests/Integration/MotivationFlow.cs)。若只开发提问者，可从[公共契约](../../src/Avls.Life.Mind.Sdk/README.md)开始。

## 1. 职责与依赖

```mermaid
flowchart LR
  Source["承诺与事实来源"] -->|observe| Psy["心理状态 psy.state"]
  Source -->|observe| Mot["动机 motive.goal"]
  Mot -->|只读 cue| Psy
  Psy -.->|可选 recall 通知| Mot
  Mot -->|propose / update / withdraw| Mind["lc.mind"]
  Source -->|material / invalidate| Mind
  Psy -.->|获准后只读 problem_result| Mind
  Mind --> Ledger["提案账本"]
  Mind -->|Evaluate| Planner["规划与能力"]
  Decider["独立决定方"] -.->|intent / permit| Mind
  Mind -.->|获批才 submit| Activity["Activity"]
```

实线展示组合示例的基本调用，虚线表示可选能力。箭头从调用方指向提供方。两种外部插件分别构建，各自只直接依赖 Framework 和公共 SDK，生成器仅参与编译。两者不互引，也不引用 Mind 的实现。Mind 的装配方负责审批权限、能力目录、材料来源和时限。内核沿用已有的时钟、状态、事务、预约与取消接口。

## 2. 核心类型和不变量

| 装配项 | 责任与边界 |
|---|---|
| [PsycheOptions](../../src/Avls.Life.Psyche/README.md) | 绑定一个角色的一项承诺。独立设置监督者、线索读者、可选结果别名和回想方式。未启用反馈与主动通知时可单独装配 |
| [MotiveBinding](../../src/Avls.Life.Motivation/README.md) | 固定事实来源、目标实例和提案通道。`UseCue=false` 可由领域观察独立触发，`CanPropose=false` 只做本地判断 |
| [ProposalChannel、ProposalRule](../../src/Avls.Life.Mind.Proposals/Bindings.cs) | 固定来源、通道、代次、对象、实例和共享范围。每个题型映射至宿主选择的主题，明确必要与可选材料 |
| `MaterialSlot` | 事实拥有者唯一。`Readers` 限定可处理材料的能力标识，`Audiences` 限定可收取披露内容的主体。两套清单分开维护 |
| `ProjectionGrant` | 逐个绑定读取者、操作、读取别名及来源通道。结果另设精确答案码清单，上下文另绑材料别名 |
| [ProposalOptions](../../src/Avls.Life.Mind.Framework/ProposalPort.cs) | 启用独立账本，固定正派发间隔和正结果寿命。按需配置管理者、行为申请和缩短答案时效的宿主函数 |

一个角色最多 16 条提案通道、16 个材料槽、32 条读取绑定、16 份未到期支持。每个来源最多保留 4 份支持，每份引用 1 至 4 项材料。提案修订、材料修订、求解结果修订及提示序号各自独立。绝对时刻使用同一模拟时钟的 ticks，所有截止点均排除在有效区间外。

## 3. 生命周期、算法与成本

以“18 点交报告，能否再玩十分钟”为例。

1. `report.source` 通过 `lc.mind.material` 提交 `goal_due`、`work_estimate` 等事实。该来源也在独立事务中把所需的观察分别交付给心理和动机插件。观察内容由各插件自行裁剪和核验。
2. `psy.state` 根据最近感知、人物特征、时间与当前活动更新私有状态。`psy.state.cue` 只公开有限期的关注标记。开启主动回想后，心理插件可在自身预约点通知 `motive.goal.recall`。后者在下一刻度读取已提交线索。无须逐帧调用 Mind。
3. `motive.goal` 用 `IQuestionRule` 比较当前选择。若估时上下界会改变判断，则产生候选问题。玩家仍想继续娱乐时，也可能已经因报告感到着急。用一个硬性余量门槛同时控制压力和开工会消除这种差异。既有 `lc.mind.offer` 路径的空闲窗口检查仅用于其原有机会。
4. 在示例中，`deadline_fit` 映射到再等十分钟的 `wait`，`start_fit` 映射到立即开工的 `start`，`scope_fit` 映射到核实精简范围的 `scope`。依据改变可同题更新，换题先撤回本来源支持。新领域可替换规则、配置题型并装配对应能力。
5. Mind 核验身份、题型、版本和材料。属于同一范围、对象、实例、正式主题和题型的有效支持合并求解。派发前按来源轮换，再比较截止和有限提示。原日程与提案共用一份最近预约，同刻先处理原日程，每次最多处理一项。
6. `ISnapshotReasoner.Evaluate` 在真实派发刻度加入 `mind_now`。外部不能填时钟、正式目标或内部能力的输出。规划器按获准输入选包，派生材料沿依赖取读取权交集。调用须同步、有界，无对外副作用。超出本轮预算或未得出结论都不能凭查询重开本题。
7. 结果截止取支持、材料、最长寿命及可选 `ValidUntil(work, answer, now)` 中的最早点。该函数仅由受信宿主配置，返回绝对刻度，只能缩短有效期。报告例中从 18 点倒推 60 分钟工作和 15 分钟缓冲，立即开工的肯定结论最多用到 16:45 整，再过一个刻度即失效。

## 4. 接口与故障处理

使用 [SDK 的九项操作表](../../src/Avls.Life.Mind.Sdk/README.md)确定最小权限。调用方声明 `RequireCommand` 或 `RequireQuery`，提供方按操作授予 `Invoke` 或 `Query`。框架校验操作、结构、版本与授权，账本再核对 `ctx.Caller`、通道、代次及具体范围。

- `propose / update / withdraw / material / invalidate / suggest` 六项写入分别授权。提案只引用事实别名与修订。写回执不含待办、计划、估算费用、反馈或意图。`Recorded` 随根提交生效，事务整体拒绝时状态和预约一起回滚。
- 同号同修订同内容在有效记录内幂等。相同修订改参数返回 `Conflict`，跳版返回 `Gap`。同一来源、通道和代次仍有有效期内的同题支持时，相同证据集合仅换号、调序或改期再升版均返回 `Invalid`。过时或失效依据返回 `Stale`。
- 容量满时，`Busy` 不消耗新编号。动机插件按 1、2、4 模拟秒做有限重试。事实失效与撤回不占新建名额。所有者可先提交失效水位，防止迟到的旧版材料重新生效。
- `problem_status / problem_result / context` 三项查询相互独立。只读状态看不到答案。结果须通过当前别名、来源与版本、答案码、全部依据披露范围及有效期检查。`Hidden` 不说明哪个条件失败。框架亦可在操作前拒绝访问。

## 5. 语义失明和层级依赖自检

**反馈。** 默认不配置 `ResultAlias`。开启后，来源调用 `psy.state.feedback` 仅提供定位键，心理插件自行读取 `problem_result`，只接受仍有效的 `feasible`。已核验请求对触发方统一返回 `Checked`。同一结果修订只能消费一次，私有缓解以 24 起始，半衰期 25 分钟，最长 15 分钟。到期、失效和撤读权均停止使用。默认对外关注线索遵循无反馈基线。仅当宿主确认全部授权允许向指定读者派生，才可配置 `AllowDerived=true`。

由 `ProposalOptions.Administrator` 独立指定管理者。`Execute lc.mind.restrict_source` 的 `read` 或 `write` 分别阻断该主体在账本的新查询或新写入，保留已有合法支持。`Execute lc.mind.disable_source` 一并停用两者和既有支持，使该来源材料失去效力。其余来源的有效依据仍可复核。心理插件可另行指定 `CueAdministrator`，执行 `psy.state.revoke_cue` 停用线索与通知，不改变提案权。管理命令不能授予新权限。恢复或变更派生用途须重新装配并更新相关通道代次。

**行为。** 默认不申请任何行为。确需交接时，选择感知映射或同时配置 `ProposalAction` 与 `ActionMapping` 的提案映射。同一动作不能绑定两条路径。提案模式要求决定方独立于提问者且有对应的答案读取权。查意图和交接时均重新核对结论、修订、有效期与授权。决定方另行提交许可，Activity 最终核验。重伤 `Hard` 会清除待审意图，并阻止伤前已登记但尚未求解的支持稍后生成申请。已开工活动的投入由容量所有者经 `rebalance` 调整，归零后可能进入 `Waiting`，显式暂停权限仍归活动控制者。

## 6. 最小可运行示例

在 .NET 9 控制台中引用 [提案工程](../../src/Avls.Life.Mind.Proposals/Avls.Life.Mind.Proposals.csproj)。下面用纯计算验证装配和投影。主体字符串仅用于离线模拟，真实调用必须交由 [Framework 适配层](../../src/Avls.Life.Mind.Framework/ProposalEndpoints.cs)从当前帧识别。

```csharp
using System;
using Avls.Life.Mind.Planning;
using Avls.Life.Mind.Proposals;
using Avls.Life.Mind.Sdk;

var ledger = new ProposalLedger([
    new("source", "facts", 1, "report", "R17", "team", ["material"], [],
        [new("observation", ["assess"], ["reader"])]),
    new("writer", "work", 1, "report", "R17", "team", ["propose"],
        [new("fit", "judge", ["observation"])], [])
], [new("reader", "answer", "writer", "work", "problem_result", ["allowed"])]);
var planner = PlanningReasoner.Single(["judge"], (_, _, value) =>
    value == "ready" ? "allowed" : "unknown");
if (!ledger.AcceptsTopics(planner.AcceptsInput)) throw new InvalidOperationException();
var first = ledger.Material(ProposalState.Empty, "source",
    new("facts", 1, "observation", 1, "ready", TimeSpan.TicksPerHour), 0);
var next = ledger.Propose(first.State, "writer",
    new("work", 1, 41, 1, "report", "R17", "fit", [new("observation", 1)],
        TimeSpan.TicksPerHour), 0);
var work = ledger.Next(next.State, 1) ?? throw new InvalidOperationException();
var result = planner.Evaluate(work.Topic, work.Subject, work.Inputs, 1, 24);
var done = ledger.Complete(next.State, work,
    result.Status == "Resolved" ? result.Conclusion : null, 1, TimeSpan.TicksPerMinute);
var key = new ReadKey("answer", 41, 1);
Console.WriteLine(ledger.Result(done, "writer", key, 2).Status);
Console.WriteLine(ledger.Result(done, "reader", key, 2).Answer);
```

写入者应看到 `Hidden`，获准读者看到 `allowed`。在实际应用里由 `MindPlugin` 管理账本与唤醒。用 [ReportAssembly.Create](../../tests/Integration/ReportAssembly.cs) 对照宿主装配，特别检查 `report.source`、`psy.state`、`motive.goal` 各自的授权。示例的 `tester` 同时负责测试驱动和多项监督，正式部署应按用途拆分。

## 7. 测试与反例对应关系

| 验证目标 | 源码入口 |
|---|---|
| 多来源、版本、换号重提、失效、授权交集、上限与轮换 | [ProposalLedgerTests](../../tests/Avls.Life.Mind.Tests/ProposalLedgerTests.cs) |
| 框架操作分权、根回滚、撤权和满载重试 | [ProposalSecurity](../../tests/Integration/ProposalSecurity.cs) |
| 关注线索、反馈、估时差异与题型选择 | [PsycheTests](../../tests/Avls.Life.Mind.Tests/PsycheTests.cs)、[MotivationTests](../../tests/Avls.Life.Mind.Tests/MotivationTests.cs) |
| 人物对照、静默回想、可行窗口和反馈派生 | [MotivationFlow](../../tests/Integration/MotivationFlow.cs) |
| 许可重放、撤销结果读权、伤前与伤后交接 | [ProposalApprovalFlow](../../tests/Integration/ProposalApprovalFlow.cs)、[WorkInjuryFlow](../../tests/Integration/WorkInjuryFlow.cs) |

在 LC-Mind 根目录执行 `.\run-tests.ps1`。完成后打开 `reports/motivation.html` 对照 `reports/motivation.json`。

## 8. 版本记录

v0.4 对应外置提案、受限读写和独立审批。v0.5 增加心理状态、主动回想、选择比较和有限反馈。`lc.mind` 保持契约版本 1.0，未配置 `proposals` 时沿用原日程。当前两种外部插件各管理一个角色的一项目标，内置规则围绕交付承诺。长期记忆、多目标统筹、远程异步回包和跨角色资源调度均不在本示例范围内。此处的权限约束适用于受信进程内的框架调用，宿主仍须审查装载的本地代码及其副作用。
