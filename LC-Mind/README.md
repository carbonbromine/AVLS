# LC Mind

这是单角色的认知插件和两个可单独编译的外部插件。心理插件维护私有感受，动机插件形成问题，Mind 决定是否求解和调用哪些能力。行为仍需另行授权。项目依赖现有框架的事务和模拟时钟，不修改宿主的核心循环。

先在本目录运行 [Run-Motivation.cmd](Run-Motivation.cmd)，打开生成的 `reports/motivation.html`。在「牵挂又拖延」中查看提问与求解，切换到「无写权限」「自主回想」或「反馈后撤权」核对权限和回想。接入见[外部插件开发手册](docs/dev/external_mind_dev_doc.md)。

[Run-Flow.cmd](Run-Flow.cmd) 单独重跑重伤停工场景，生成 `reports/work-injury.html`。报告展示从意图许可到 Activity 停工的九个检查点。[Run-Mind.cmd](Run-Mind.cmd) 运行整套 Mind 验收，生成 `reports/index.html`。

[多角色压力测试](benchmarks/Interaction/README.md) 提供持续感知、心理与动机交互、全员思考三种负载的复跑命令和计时口径。

## 运行

在 Windows 双击 [Run-Mind.cmd](Run-Mind.cmd) 执行 Mind 验收并打开交互式报告，窗口会停留。需要 .NET 9 SDK（建议 9.0.3xx，需支持 .slnx）、Python 3.10+ 和本仓库的 `../src`。首次还原 xUnit 等测试包需要 NuGet 源或齐全的本地缓存。模拟无需外部模型。

```powershell
cd LC-Mind
.\run-tests.ps1
# 同时运行原项目的全部验收，要求 Git 和干净的基线工作区
.\run-tests.ps1 -Full
# 分别导出两个源码包，并在独立目录解压构建
python tools/package_plugins.py --output reports/packages
```

脚本接受 `-Dotnet`、`-Python`、`-AvlsSource`（指向 src）、`-ReportDirectory` 和 `-Offline`。Windows 默认优先使用现有测试包缓存。指定 `-Offline` 后缺包会直接失败。在其他平台可用 `python3 tools/acceptance.py --full`。完整模式在本仓库运行 AVLS 验收，核对整个 `src/` 的 Git 树与基线 [3d97af6](https://github.com/carbonbromine/AVLS/commit/3d97af6d426e8324f04b28af0046e7ef2fab7877) 一致，程序不会自行检出或重置源码。

完整验收的状态保存在 `reports/acceptance/result.json`，仅验收 Mind 的状态保存在 `reports/mind-checks/result.json`。两者分开留存日志和 TRX。每轮都会更新同一输出目录下的模拟报告和计时样本，另存可指定 `-ReportDirectory .artifacts/reports-next`。单独运行纯核心可用以下命令。

```powershell
dotnet build tests/Simulation -c Release --artifacts-path .artifacts -m:1 -warnaserror
dotnet .artifacts/bin/Simulation/release/Simulation.dll .artifacts/standalone
```

## 工程与接入边界

[LC-Mind.slnx](LC-Mind.slnx) 包含九个项目，统一使用 .NET 9、可空检查、XML 文档和警告即错误。

| 项目 | 职责与依赖 |
|---|---|
| [Avls.Life.Mind](docs/dev/mind_dev_doc.md) | 纯认知计算，零项目引用、零包依赖。通过 `IReasoner` 和受信装配的能力扩展 |
| [Avls.Life.Mind.Sdk](src/Avls.Life.Mind.Sdk/README.md) | 纯数据契约，定义写回执、独立查询与心理线索，不引用实现 |
| [Avls.Life.Mind.Proposals](src/Avls.Life.Mind.Proposals/README.md) | 仅依赖计算核心和 SDK，管理合并、版本、按来源轮换与披露 |
| [Avls.Life.Mind.Framework](docs/dev/mind_framework_dev_doc.md) | 注册授权、角色状态与预约，调用规划器。由 [ActivityPort](src/Avls.Life.Mind.Framework/ActivityPort.cs) 声明类型化命令和查询 |
| [Avls.Life.Psyche](src/Avls.Life.Psyche/README.md) | 心理状态、有限回想和受限反馈，仅引用框架、编译期生成器及 SDK |
| [Avls.Life.Motivation](src/Avls.Life.Motivation/README.md) | 局部比较和提案交付，直接依赖同上，不引用心理或 Mind 的实现 |
| [Simulation](tests/Simulation) | 纯核心的确定性场景、反例、计时和报告 |
| [Integration](tests/Integration) | 显式装配真实 Activity，验证逻辑时间、授权、排期、事务和活动契约 |
| [Avls.Life.Mind.Tests](tests/Avls.Life.Mind.Tests) | xUnit 运行原有 92 项断言及桥接、工程、问题形成、权限、反馈、负载和审批回归 |

**接入变化**　只需要认知时可不安装 Activity。需要动作交接时，宿主须显式装配兼容 Activity 1.0 的提供者。若旧宿主通过 Mind 间接获得 `Avls.Life.Activity` 的 C# 类型，现在需要直接引用对应项目。配置动作映射后，输入或回执形状不兼容会在装配时被拒绝。

单独跑 xUnit 可用 `dotnet test LC-Mind.slnx -c Release -m:1`。完整脚本还会核查 [MSBuild 依赖](tools/verify_boundaries.py)、[手册示例](tools/verify_examples.py) 和 [改造前的行为摘要](tests/behavior-baseline.json)。跨平台比较只统一换行，原始文件哈希一并保留。任一环节失败后验收脚本返回非零。自动化入口见 [CI 工作流](../.github/workflows/lc-mind.yml)。

## 运行路径

1. 来源将可合并的稳定读数在本地归并，保留峰值和必要边沿。感知变化经 [SenseGate](src/Avls.Life.Mind/Perception/SenseGate.cs) 校验调用者、时效、重复、连续性和关注门槛。
2. [Admission](src/Avls.Life.Mind/Runtime/Admission.cs) 在感知接纳和排队之间作原子判断。队列满时未接纳的投递保留原序号重试。强制失效先于普通兴趣。稳定背景不会唤起整套包。
3. 外部信号、内在义务和空闲线索共用 [Scheduler](src/Avls.Life.Mind/Runtime/Scheduler.cs)。[ReminderClock](src/Avls.Life.Mind.Framework/ReminderClock.cs) 把最近条件交给现有内核。没有新工作时停止预约。
4. [PlanningReasoner](src/Avls.Life.Mind/Planning/PlanningReasoner.cs) 查当前材料和完成条件，反向匹配可用能力。只派发就绪节点，同轮各自只看获准的快照。只有未解决的缺口才触发下一轮。
5. [MindPlugin](src/Avls.Life.Mind.Framework/MindPlugin.cs) 保存判断，只允许绑定的准确结果形成意图。决定所有者另发许可，Activity 负责正式接纳、执行和重算投入。认知包拿不到任何活动命令或内核上下文。

## 接入新能力

先看 [Framework 接入说明](src/Avls.Life.Mind.Framework/README.md)。独立认知包通过受信装配提供 `Capability` 的输入、输出、等级、成本和只读回调。目标由 `TopicPolicy` 声明。下例用两个可替换能力验证依赖，第一轮提取线索，第二轮判断。

```csharp
using Avls.Life.Mind.Planning;

var reasoner = new PlanningReasoner(
    [new TopicPolicy("observe", new Requirement("decision"))],
    [
        new Capability("read", "observe", "cue", [new("observation")],
            p => new PackageReply(p.Inputs["observation"])),
        new Capability("judge", "observe", "decision", [new("cue")],
            p => new PackageReply(p.Inputs["cue"].StartsWith("Pulse:") ? "核对门口" : "继续观察"))
    ]);
var result = reasoner.Think("observe", "door", "Pulse:78", 4);
Console.WriteLine($"{result.Conclusion}，调用 {result.Calls} 次");
```

该例仅演示协议，具体物体或事件的语义由宿主提供。回调必须纯净、同步、耗时有界。真实网络、收费和业务副作用不可放入回调。完整路径及超时案例见 [RouteCases.cs](tests/Simulation/RouteCases.cs)。

## 五版设计与本次取舍

| 设计 | 本次已实现 | 仍未实现或仅在测试中模拟 |
|---|---|---|
| v0.1 | 独立绑定、同轮隔离、跨轮共享、意图与许可分离、真实 Activity 交接与失效 | 单个待审意图、单个在跟活动、固定无参数动作。完整意图控制、反馈订阅、跨进程恢复和任意业务适配留待后续 |
| v0.2 | 材料缺口、按路径选包、等级/成本/时限策略、复用、环检测、一次条件补查 | 同步入口每题上限 4 轮、24 单位、128 次绑定检查和 4 条候选路径。虚拟延迟及改道仅用于 Simulate，真实外部 pending/resolve、逐轮跨事务异步调度未接入 |
| v0.3 | 有界感知、失联与缺口、滞回、单一最近预约、初始条件和运行中可更新的空闲机会、必要保护 | 角色只在已授权线索上组合问题。当前空闲规则比较下一步耗时与可用时间。自由语言推理、真实多角色宿主限流和完整睡眠策略未接入。配额、轮转和睡眠在离线宿主验证 |
| v0.4 | 外部提问、受限材料与建议、六写三读分权、同题合并、撤权、客观时钟对照和行为交接复核 | 受信宿主预先装配题型、事实和权限，变更授权代次需要重新装配。能力调用仍是有界同步执行 |
| v0.5 | 心理与动机独立，分开处理压力、注意、切换倾向、答案缓解和对外派生。提供无刺激回想与多实例对照 | 单实例单目标。内置规则针对交付承诺。心理参数为策划假设，其他领域通过 `IQuestionRule` 扩展。完整热替换、跨进程恢复和长时多角色调度待验证 |

当前不依赖 Memory。不会持续扫描个人历史，不会自行发明世界事实。感官来源需要按约定提供覆盖或失联通知。低频输入与空闲回顾可以减少开销，不能消除来源采样、框架推进或持久状态的成本。

## 测试入口和数据

| 文件 | 用途 |
|---|---|
| [实际插件装配](tests/Integration/ReportAssembly.cs) · [事件重放](tests/Integration/MotivationFlow.cs) · [并发对照](tests/Integration/MotivationLoad.cs) | 12 个场景，分别核对心理线索、提案、实际求解与可见结果 |
| [提案权限](tests/Integration/ProposalSecurity.cs) · [行为复核](tests/Integration/ProposalApprovalFlow.cs) | 直接身份、回滚、队列饱和、材料失效、许可重放及重伤保护 |
| [共享输入带](tests/DayFixture.cs) · [离线日程](tests/Simulation/Day.cs) | 相同输入比较对照、门槛、失联和自由回顾。标签只用于统计 |
| [真实内核回放](tests/Integration/DayReplay.cs) · [动态机会](tests/Integration/OfferCases.cs) | 完整推进 24 小时，核对实际思考数。另测静默后再登记、撤回与重放 |
| [真实交接测试](tests/Integration/Program.cs) · [夹具](tests/Integration/Fixtures.cs) | 许可、重复交付、重伤、排期补偿、根回滚、队列溢出、脉冲与有效期 |
| `reports/days.json` · `reports/checks.json` · `reports/integration.json` · `reports/bench.json` | 对照报告中的每一项。计时仅为离线小负载，不含外部模型或图形引擎 |

首轮排查时发现普通队列满后原序号可能被错误确认、旧高分回落后仍留在队列、推理异常提前消耗回顾标记，已补 T12–T14。感知接纳由两个宿主共用一份实现。完整覆盖范围以报告中的断言为准，策划中未列入本次测试的项目不标记为通过。
