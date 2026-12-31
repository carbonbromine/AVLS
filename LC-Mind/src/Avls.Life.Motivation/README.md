# 动机与问题形成插件

## 1. 职责与依赖

`motive.goal` 在角色的当前选择受到不确定条件影响时，登记一份有界、可修订、可撤回的候选问题。本项目独立引用公共 DTO、Framework 与其编译期生成器。它不引用心理插件、Mind 实现、Activity 或 Kernel。每次装配服务一个角色的一个目标实例。

高频观察通过 `motive_v2` 私有状态槽保存最近目标、精确版本、知晓时刻、已消费线索和复核标志。问题、活动提案、在途重试、撤回计数与票据等字段按需保存在同一快照里，随同一事务提交或回滚。每次需要线索时仍按授权查询，插件不会缓存其他角色的数据或前一次的授权结论。

公开契约与提案权限保持不变。新建宿主与输入重放已经验证。自行持久化私有槽的宿主需另行验证旧版状态迁移，不能把旧字节直接读作新版布局。

```mermaid
flowchart LR
  Facts[获准的领域事实] -->|observe| Motive[动机插件]
  Motive -->|只读 cue| Psy[可选的心理插件]
  Motive -->|受限提案命令| Mind[Mind]
  Supervisor[独立监督者] -->|只读 inspect| Motive
```

## 2. 核心类型和不变量

| 类型 | 职责 |
|---|---|
| `MotiveBinding` | 固定来源、监督者、实例、写入范围、偏好和依赖开关。来源不能指定目标插件或行动 |
| `GoalObservation` | 单调递增的来源快照。目标版本、估时版本、精简范围版本分别管理 |
| `IQuestionRule` | 比较当前选择与可能结果，只返回倾向、题型和事实引用。可注入受信的纯规则 |
| `DeadlineRule` | 比较现在动笔、再等十分钟和精简范围，采用十五分钟安全余量 |
| `ObjectiveDeadlineRule` | 仅用作 v0.4 对照，在没有心理线索的装配中按最晚安全启动时刻安排一次复核 |
| `ProposalDelivery` | 管理一个当前支持和一份待重试快照。只在登记成功时推进编号 |
| `MotiveView` | 监督者的本地诊断摘要。编号仅为来源登记号，无法据此申请启动工作 |

同一份不变的依据不重复提交，倾向变化不会自行替换既有题型。更换题型时先处理旧支持，新题使用新编号。禁止通过只写回执读取 Mind 结果或判断对方正在运行什么包。

## 3. 生命周期、算法与成本

1. 来源先在权威事实拥有者处提交变化，再在独立事务中向 `observe` 交付可用的事实快照。序号从正数开始，每次通常递增一。任务完成或取消时以更高序号发送 `Active=false`。
2. 启用心理线索时，插件要求本角色的 `psy.state.cue` 返回仍有效、未消费、对象匹配的关注线索。私人回想通知只安排下一模拟刻度复核，避免在同一调用栈中读取未提交的心理草稿。
3. 最近一次感知到的时间用于主观判断。真实模拟时间单独负责有效期。未看过时钟时不伪造剩余时间。
4. 规则计算 `0.60 × 重要性 + 0.40 × 把握 − 0.65 × 当前活动吸引力 − 启动阻力`。结果达到 10 时优先比较立即动笔，其余情况下先考虑延后十分钟。
5. 对比估时区间两端。仅一端能满足安排时形成可行性问题。完整版无论如何都来不及，且精简版时间足够、是否允许仍未知时，可以核实交付范围。

每次复核至多比较一对主要安排与一个相邻安排，每份提案最多四条引用。插件不逐帧扫描，也不申请常驻循环。普通写入忙碌时可按 1、2、4 模拟秒退避。新事实使旧的重试序号失效。

**可选客观提醒**　只有宿主明确使用 `new MotivationPlugin(binding with { UseCue = false }, new ObjectiveDeadlineRule())` 才启用 v0.4 的提醒基线。它与心理路径互斥。默认路径不以此提醒决定首次提问。该基线以最长估时和 15 分钟预留反推单次复核，过点时立即复核。已完成或重估会取消或移动旧预约。估时未知时只提交目标引用，宿主应允许 `work_estimate` 为可选证据。缺少估时能力时没有答案。可通过只读监督视图的 `ReviewAt` 和 `Reviews` 检查预约和复核次数，见 [真实对照](../../tests/Integration/ObjectiveFlow.cs)。

## 4. 接口与故障处理

| 能力 | 权限和启用条件 |
|---|---|
| `motive.goal.observe` | 事实插件的 Invoke。传入 `GoalArgs`，只确认输入状态，重复投递不重复执行 |
| `motive.goal.recall` | 启用心理线索时仅对 `psy.state` 授予 Invoke，无参。预约失败返回 Busy |
| `motive.goal.inspect` | 独立监督者的只读 Query，不允许普通事实源读取 |
| `psy.state.cue` | 启用心理线索时需要授权的无参 Query |
| `lc.mind.propose` | 提案写入已启用时必需的 Invoke |
| `lc.mind.update`、`lc.mind.withdraw` | 各自按装配开关单独声明 Invoke，不能用其他入口代替 |

`UseCue=false` 允许领域事件直接复核。`CanPropose=false` 只执行局部判断，不声明任何 Mind 依赖。若必需依赖的版本、授权或结构不匹配，框架在装配阶段拒绝。停用提案来源后，业务回执 Denied 不会推进本地游标。撤回权缺席时，事实拥有者仍要独立使无效依据失效。

## 5. 语义失明和层级依赖自检

心理模块只交付实例、版本、是否值得关注和时效。动机模块不能读取原始压力、私人想法或任何 Mind 查询。Mind 需要独立验证 `goal_due`、`work_estimate`、`scope` 的真实拥有者及版本。事实发布者负责独立登记与失效。题型所需的来源范围与已装配许可不符时拒绝登记。正式问题、预算、求解和行动许可始终在其他模块中裁决。

## 6. 最小可运行示例

将以下片段放在引用本项目的 .NET 9 控制台中，可直接对照同一目标的局部比较。按真实框架装配的示例见 [ProposalSecurity.cs](../../tests/Integration/ProposalSecurity.cs) 中的 `CapacityAsync`。

```csharp
using Avls.Life.Motivation;

var owner = new MotiveBinding("source", "monitor", 92, 30, 55, UseCue: false);
var report = new GoalObservation(1, TimeSpan.FromHours(18).Ticks, 8, 5, 45, 105, 72, true);
var choice = new DeadlineRule().Evaluate(owner, report, 120);
Console.WriteLine($"{choice.Question} / {choice.Drive:F1}");
```

预期为 `deadline_fit`，切换倾向为负 34.6。窗口剩余 95 分钟，耗时 45 分钟时可行，耗时 105 分钟时不可行。角色此时仍想维持当前活动。

## 7. 测试与反例对应关系

| 场景 | 公开测试入口 |
|---|---|
| 偏好改变候选安排、原题稳定、精简许可已知时不提问 | [MotivationTests.cs](../../tests/Avls.Life.Mind.Tests/MotivationTests.cs) |
| 来源与监督者重叠、偏好越界、编号无效 | 同文件的装配失败测试 |
| 独立领域模式、角色容量已满、原号重试、更新与完成撤回 | [ProposalSecurityTests.cs](../../tests/Avls.Life.Mind.Tests/ProposalSecurityTests.cs) |
| 权限隔离、外层拒绝、失效与撤权 | 同文件其余场景 |

## 8. 版本记录

v0.5 设计对应的首版动机插件采用 SDK 契约 1.0。当前规则处理一份交付承诺，其他领域可实现新的纯判断策略并配置相应题型。
