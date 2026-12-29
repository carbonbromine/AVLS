# LC Mind

独立的单角色认知插件。感知、唤醒和选包由纯 C# 核心负责。Framework 插件处理授权、事务和最近一次预约，行为提供者负责实际工作。本插件单独构建，不修改现有内核驱动、默认应用和行为层。

**第一次看流程，运行下方单场景测试并打开生成的 `reports/work-injury.html`。** 可逐步查看实际包调用、许可和工作台状态。点击自动播放，或使用左右方向键切换九个检查点。展开某一步可查看按源码说明的调用顺序、实际输入输出和操作结束后的三份快照。

双击 [Run-Flow.cmd](Run-Flow.cmd) 或在 `LC-Mind/` 目录执行 `.\run-tests.ps1 -Flow` 可单独重跑。其他平台执行 `python3 tools/acceptance.py --flow-only`。测试使用真实框架和活动插件，测试能力将固定的草稿信号转换成写作意图。模拟从第 0 秒运行到第 16 秒。报告只回放最近一次通过的记录，运行失败时可查看 `reports/flow-checks/result.json` 和同目录日志。

普通验收生成 `reports/index.html` 和 `reports/测试报告.md`，显示 92 项行为断言。xUnit 另有 6 项工程与活动契约测试，重伤流程单独记录 9 个检查点。

## 运行

在 Windows 双击 [Run-Mind.cmd](Run-Mind.cmd) 执行 Mind 验收并打开交互式报告，窗口会停留。需要 .NET 9 SDK（建议 9.0.3xx，需支持 .slnx）、Python 3.10+ 和本仓库的 `../src`。首次还原 xUnit 等测试包需要 NuGet 源或齐全的本地缓存。模拟无需外部模型。

```powershell
cd LC-Mind
.\run-tests.ps1
# 同时运行原项目的全部验收，要求 Git 和干净的基线工作区
.\run-tests.ps1 -Full
```

脚本接受 `-Dotnet`、`-Python`、`-AvlsSource`（指向 src）、`-ReportDirectory` 和 `-Offline`。Windows 默认优先使用现有测试包缓存。指定 `-Offline` 后缺包会直接失败。在其他平台可用 `python3 tools/acceptance.py --full`。完整模式在本仓库运行 AVLS 验收，核对整个 `src/` 的 Git 树与基线 [3d97af6](https://github.com/carbonbromine/AVLS/commit/3d97af6d426e8324f04b28af0046e7ef2fab7877) 一致，程序不会自行检出或重置源码。

完整验收的状态保存在 `reports/acceptance/result.json`，仅验收 Mind 的状态保存在 `reports/mind-checks/result.json`。两者分开留存日志和 TRX。每轮都会更新同一输出目录下的模拟报告和计时样本，另存可指定 `-ReportDirectory .artifacts/reports-next`。单独运行纯核心可用以下命令。

```powershell
dotnet build tests/Simulation -c Release --artifacts-path .artifacts -m:1 -warnaserror
dotnet .artifacts/bin/Simulation/release/Simulation.dll .artifacts/standalone
```

## 工程与接入边界

[LC-Mind.slnx](LC-Mind.slnx) 包含五个项目，统一使用 .NET 9、可空检查、XML 文档和警告即错误。

| 项目 | 职责与依赖 |
|---|---|
| [Avls.Life.Mind](docs/dev/mind_dev_doc.md) | 纯认知计算，零项目引用、零包依赖。通过 `IReasoner` 和受信装配的能力扩展 |
| [Avls.Life.Mind.Framework](docs/dev/mind_framework_dev_doc.md) | 引用本插件的计算核心和 Framework，生成器仅作分析器。由 [ActivityPort](src/Avls.Life.Mind.Framework/ActivityPort.cs) 声明类型化命令和查询 |
| [Simulation](tests/Simulation) | 纯核心的确定性场景、反例、计时和报告 |
| [Integration](tests/Integration) | 显式装配真实 Activity，验证逻辑时间、授权、排期、事务和活动契约 |
| [Avls.Life.Mind.Tests](tests/Avls.Life.Mind.Tests) | xUnit 按编号执行原有 92 项断言，另检验两项桥接契约和四项工程要求 |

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

## 当前实现与限制

| 设计 | 本次已实现 | 仍未实现或仅在测试中模拟 |
|---|---|---|
| v0.1 | 独立绑定、同轮隔离、跨轮共享、意图与许可分离、真实 Activity 交接与失效 | 单个待审意图、单个在跟活动、固定无参数动作。完整意图控制、反馈订阅、跨进程恢复和任意业务适配留待后续 |
| v0.2 | 材料缺口、按路径选包、等级/成本/时限策略、复用、环检测、一次条件补查 | 同步入口每题上限 4 轮、24 单位、128 次绑定检查和 4 条候选路径。虚拟延迟及改道仅用于 Simulate，真实外部 pending/resolve、逐轮跨事务异步调度未接入 |
| v0.3 | 有界感知、失联与缺口、滞回、单一最近预约、初始条件和运行中可更新的空闲机会、必要保护 | 角色只在已授权线索上组合问题。当前空闲规则比较下一步耗时与可用时间。自由语言推理、真实多角色宿主限流和完整睡眠策略未接入。配额、轮转和睡眠在离线宿主验证 |

问题主题和目标由装配方声明。Mind 根据已知材料和包的输入输出反向查找缺口，不能自行推导任意生活事件的目标。当前不依赖 Memory。不会持续扫描个人历史，不会自行发明世界事实。感官来源需要按约定提供覆盖或失联通知。低频输入与空闲回顾可以减少开销，不能消除来源采样、框架推进或持久状态的成本。

## 测试入口和数据

| 文件 | 用途 |
|---|---|
| [共享输入带](tests/DayFixture.cs) · [离线日程](tests/Simulation/Day.cs) | 相同输入比较对照、门槛、失联和自由回顾。标签只用于统计 |
| [真实内核回放](tests/Integration/DayReplay.cs) · [动态机会](tests/Integration/OfferCases.cs) | 完整推进 24 小时，核对实际思考数。另测静默后再登记、撤回与重放 |
| [真实交接测试](tests/Integration/Program.cs) · [夹具](tests/Integration/Fixtures.cs) | 许可、重复交付、重伤、排期补偿、根回滚、队列溢出、脉冲与有效期 |
| 逐条轨迹 `reports/days.json` · 断言 `reports/checks.json` · 集成结果 `reports/integration.json` · 计时批次 `reports/bench.json` | 对照报告中的每一项。计时仅为离线小负载，不含外部模型或图形引擎 |

首轮排查时发现普通队列满后原序号可能被错误确认、旧高分回落后仍留在队列、推理异常提前消耗回顾标记，已补 T12–T14。感知接纳由两个宿主共用一份实现。完整覆盖范围以报告中的断言为准，三版策划中未列入本次测试的项目不标记为通过。
