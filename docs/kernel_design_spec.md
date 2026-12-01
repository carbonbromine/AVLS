# AI 虚拟人生模拟系统（AVLS）极简纯枢纽微内核设计指导规范（v2.1 C# .NET 9 定稿版）

> **文档版本**：v2.1（C# 13 / .NET 9 极简纯枢纽微内核工程定稿版，与 `event_and_kernel_boundary_spec.md` 及 `src/Avls.Kernel` 源码契约 1:1 严格对齐）  
> **版本演进说明**：
> - **v1.0（Python 3.12 早期原型方案）**：验证了“面向单 AI 深度模拟、1:1 默认时间流速、后台高频算术演化 + 前台低频事件唤醒、主观内感受优先”的核心架构可行性（当时仍包含 `pyproject.toml`、`asyncio` 及含记忆业务的 7 张混合表）。
> - **v2.0（纯枢纽微内核边界纯化）**：拍板锁定六大核心架构决策，将「记忆（`memory`）、日程闹钟（`schedule`）、人生目标（`goals`）」彻底剥离为标准对等插件，收敛出**盲盒事实广播 + 两阶段匿名意图钩子 + 持续进程槽（Span）软硬双轨中断 + 受配额管控的四端口注入 + 4 张纯抽象内核表**。
> - **v2.1（C# 13 / .NET 9 强类型定稿基线，当前生效）**：经技术栈横向评估，正式定型于 **C# 13 / .NET 9 (`net9.0`)** 强类型工程体系，通过编译期类型隔离、不可变冻结集合与无死锁异步状态机固化全部微内核边界。  
> **技术栈基线**：`C# 13 / .NET 9 (net9.0)` + `Microsoft.Data.Sqlite (WAL)` + `Microsoft.ML.Tokenizers` + `Microsoft.Extensions.AI` (`JsonSchemaExporter`) + `AssemblyLoadContext` 动态插件隔离  
> **部署目标**：`192.168.31.109`（Ubuntu 24.04.3 LTS / Intel N100 / 15 GiB RAM / NVMe `/` 热存储 + `/mnt/data` 3.6T 冷归档，采用 `linux-x64 --self-contained` 免依赖自包含二进制部署）

---

## 1. 设计哲学与纯枢纽微内核边界（Mechanism, Not Policy）

### 1.1 四大核心设计铁律
1. **极简纯枢纽微内核（Pure Hub Microkernel，100% 业务语义失明）**：内核**零生活业务硬编码**——不仅绝不感知“金钱、饥饿、生病、上班、微信、短视频、车票”，甚至连**记忆与反思（`memory`）、日程与闹钟（`schedule`）、人生目标与自我叙事（`goals`）**也全部剥离为标准对等插件程序集。内核仅负责**双时钟脉冲、盲盒事实事件路由、两阶段匿名意图钩子、持续进程槽（Span）控制、双轨唤醒仲裁、受 Token 配额管控的 Prompt 骨架装配、工具分发与命名空间隔离存储**。
2. **后台高频纯算术演化，前台低频事件认知**：在 1:1 真实时间流速下，每分钟的自然状态推进（如持续进程脉冲、生理代谢、行程推进）由 C# 纯内存/算术状态机在亚毫秒级静默完成（**零 Token 消耗**）；仅当发生**外部异步输入、持续进程自然完成、不可抗力硬抢占、或校准后感知紧迫度跨越施密特水位带且突破当前唤醒屏障**时，才经防抖合并窗口唤醒远端大模型进行一次认知决策。
3. **单飞认知租约（Single-Flight）与持续进程槽（Span）一等公民**：全局通过单飞信号量锁严格保证同一时刻最多运行一个 LLM 认知回合（`ICognitiveTurnLease`），彻底根除并发状态竞态与行为精神分裂；在机制层原生区分“秒级返回的瞬时工具”与“占用真实模拟时间的持续进程槽（`ISpanManager`）”，并配备**软硬双轨中断**与**回合末挂起态自动恢复**闭环。
4. **主观内感受转译与编译期硬边界防越权**：向 AI 注入感知时优先呈现经紧迫度裁剪的**第一人称主观体感描述（Somatic Cue）**而非裸露的游戏面板数值；同时利用 C# `readonly record struct`（`NamespaceId`）、`FrozenDictionary`、`FrozenSet` 与 `IScopedStateMutator` 在编译期和运行期物理杜绝跨命名空间伪造事件、篡改载荷或越权改写状态。

### 1.2 纯枢纽微内核 vs 解耦插件职责边界矩阵

| 职责域 | 微内核（`Avls.Kernel`）负责（纯机制层） | 标准插件（`Avls.Plugins.*`）负责（心智与领域业务层） |
| :--- | :--- | :--- |
| **时间与调度** | 维护绑定东八区（`Asia/Shanghai`）的 `ISimulationClock` 双时钟、`kernel.world.tick` 广播、持久化定时器表与宕机时间差三级恢复（`GapRecoveryPolicy`） | 订阅 `kernel.world.tick` 做 $O(1)$ 状态演化；`schedule` 插件向内核注册闹钟/待办到期时间戳触发唤醒 |
| **状态与存储** | 维护仅含 **4 类纯抽象结构** 的 `kernel_core.sqlite3`（WAL），提供绑定命名空间的 `IScopedStateMutator` 写隔离器与 `IReadOnlyWorldView` 只读快照 | 定义自有命名空间状态（如 `economy.*`、`health.*`）；重型检索插件（如 `memory`）管理独立 `memory.sqlite3`（`FTS5 trigram` + 向量列） |
| **跨插件通信** | 提供 **100% 载荷失明** 的一对多事实广播（`IFactEventBus`）与两阶段匿名意图校验钩子（`IIntentHookBus`，支持免检直通与一票否决零脏写） | 发布自有前缀 `FactEvent` 或订阅语义标签（如 `"late_night"`）；发起匿名意图（如 `"resource.money.spend"`）或注册 `IIntentInterceptor` 联合审批 |
| **持续态与中断** | 托管抽象持续进程槽 `ISpanManager`，派发 `started / pulse / suspended / resumed / completed / interrupted` 事件，执行软硬双轨中断与四分类结算标记 | 调用 `StartSpanAsync` 注册上班/睡眠/旅途，暴露专属优雅早退工具调用 `TerminateGracefullyAsync`，监听生命周期事件按 `InterruptMode` 结算奖惩 |
| **感知与唤醒门控** | 执行 Maslow 五档紧迫度限幅校准（`UrgencyCalibrator`）、施密特回差越界监测（`SchmittUrgencyMonitor`）、屏障仲裁（`WakeupArbiter`）与单飞防抖邮箱（`ICognitiveInbox`） | 上报 `PerceptionSample`（含原始紧迫度、第一人称强烈体感 `SomaticCue` 与背景简述 `AmbientSummary`） |
| **Prompt 与认知** | 刚性锁定六段式 Prefix-Cache 友好 Prompt 骨架，用 `Microsoft.ML.Tokenizers` 管控四端口配额，驱动 `Microsoft.Extensions.AI` 单飞循环并广播 `kernel.turn.completed` | 根据只读 `TurnQueryContext` 按需向三大固定槽位投递 `ContextFragment`（如 `memory` 注入回忆、`goals` 注入目标、`im` 注入当前会话）、提交 `CognitiveModifier` 及动态条件工具 |

### 1.3 C# (.NET 9) 解决方案目录结构全景

```text
AIVirtualLifeSystem/
├── Avls.sln                                    # .NET 9 解决方案总入口
├── Directory.Build.props                       # 全局构建约束 (net9.0, Nullable=enable, TreatWarningsAsErrors=true, XML 文档强制生成)
├── README.md                                   # 仓库总览、架构导览与主控+子Agent研发规范
├── docs/                                       # 架构设计与模块开发文档中心
│   ├── feasibility_analysis.md                 # 初期单 AI 1:1 深度模拟可行性与 192.168.31.109 硬件实测报告
│   ├── language_tech_stack_evaluation.md       # Python 3.12 vs C# (.NET 9) vs C++20 技术栈选型对比评估
│   ├── kernel_design_spec.md                   # 【本文档】极简纯枢纽微内核总体设计指导规范 (v2.1)
│   ├── event_and_kernel_boundary_spec.md       # 事件系统、持续进程槽与四端口三方边界定稿规范 (v2.1)
│   └── dev/
│       ├── coding_and_comment_standards.md     # 主控+子Agent协同流、严苛注释标准与同步文档制度
│       └── event_system_dev_doc.md             # 事件系统模块权威开发手册 (分层矩阵、全量字典、状态机与并发详解)
├── src/
│   ├── Avls.Kernel/                            # 【极简纯枢纽微内核类库 —— 零生活与心智业务硬编码】
│   │   ├── Common/                             # Layer 0: NamespaceId 值对象、ISimulationClock 双时钟、停机缺口恢复策略
│   │   ├── Events/                             # Layer 1~3: 盲盒事件系统核心子域
│   │   │   ├── Contracts/                      #   FactEvent, KernelTopics, IntentModels, SpanModels, GatekeepingModels, EventEnums
│   │   │   ├── Routing/                        #   TopicMatcher, IFactEventBus/BlindFactEventBus, IIntentHookBus/TwoPhaseIntentBus
│   │   │   ├── Spans/                          #   ISpanManager/SpanManager (持续进程槽状态机与四分类软硬中断引擎)
│   │   │   ├── Gatekeeping/                    #   UrgencyCalibrator, SchmittUrgencyMonitor, IWakeupArbiter/WakeupArbiter, ICognitiveInbox/CognitiveInbox
│   │   │   ├── Ticking/                        #   IWorldTickDriver/WorldTickDriver (独立世界时间推进驱动器与单步串行门控)
│   │   │   ├── EventKernelOptions.cs           #   事件子系统防抖、施密特、权重与故障回调聚合配置包 (含 DeterministicTest 预设)
│   │   │   └── EventKernelSubsystem.cs         #   纯化事件内核组合根门面 (单一真值装配 + 通过 WorldTicker 暴露时间推进)
│   │   ├── Storage/                            # 4 表纯抽象 SQLite WAL 存储引擎、IScopedStateMutator 写隔离、IReadOnlyWorldView
│   │   ├── Ports/                              # 四大受控注入端口契约 (Perception / ContextFragment / CognitiveModifier / Tool) 与 Token 计量器
│   │   ├── Prompting/                          # 刚性锁定 Prefix-Cache 顺序的六段式 Prompt 骨架编译器与修饰沙箱壳
│   │   ├── Cognition/                          # 基于 Microsoft.Extensions.AI 的 Single-Flight 认知循环、保底原语路由与双模型路由器
│   │   └── Hosting/                            # IAvlsPlugin 契约、AssemblyLoadContext 动态隔离加载器与 HTTP SSE 只读观测总线
│   ├── Avls.Host/                              # Linux/Windows 可执行守护宿主入口 (支持 linux-x64 --self-contained 发布)
│   └── Plugins/                                # 【对等解耦插件群 —— 唯一命名空间隔离，插件间零项目引用】
│       ├── Avls.Plugins.Memory/                # namespace="memory"   (情景记忆 FTS5+TensorPrimitives 向量检索、睡眠日记反思)
│       ├── Avls.Plugins.Schedule/              # namespace="schedule" (闹钟定时器、待办事项管理)
│       ├── Avls.Plugins.Goals/                 # namespace="goals"    (长期心愿、自我叙事演进、预算防剁手意图拦截器)
│       ├── Avls.Plugins.Health/                # namespace="health"   (饱腹、困倦、体温疾病、认知迟钝修饰)
│       ├── Avls.Plugins.Economy/               # namespace="economy"  (工作班次 Span、薪资结算、余额扣费意图拦截器)
│       ├── Avls.Plugins.Life/                  # namespace="life"     (睡眠 Span、做饭点外卖、洗漱居家起居)
│       ├── Avls.Plugins.Im/                    # namespace="im"       (异步即时通讯、联系人会话按需上下文注入)
│       ├── Avls.Plugins.Media/                 # namespace="media"    (刷短视频流 Span、资讯热榜消费)
│       └── Avls.Plugins.Travel/                # namespace="travel"   (城市交通地图、匿名购票提案、旅途游览 Span)
└── tests/
    └── Avls.Kernel.Tests/                      # 基于 ManualSimulationClock 的微内核零抖动确定性 xUnit 单元测试套件
```

---

## 2. 微内核总体拓扑与认知闭环时序

### 2.1 纯枢纽微内核七大基础设施子域拓扑图

```mermaid
flowchart TB
    subgraph External["时间真值与外部异步输入"]
        CLK["ISimulationClock (Asia/Shanghai, 1:1 常态 / 倍速测试 / ManualClock)"]
        EXT["外部异步信号 (IM Webhook / 资讯源 / 管理端观测)"]
    end

    subgraph Microkernel["Avls.Kernel 极简纯枢纽微内核 (.NET 9, 100% 业务语义失明)"]
        FBUS["IFactEventBus (盲盒事实广播 + 单插件异常沙箱)"]
        IBUS["IIntentHookBus (两阶段匿名意图校验与有序提交)"]
        SPAN["ISpanManager (持续进程槽 + 软硬双轨中断状态机)"]
        GATE["UrgencyCalibrator + SchmittUrgencyMonitor + WakeupArbiter"]
        INBOX["ICognitiveInbox (滑动防抖合并窗 + Single-Flight 单飞租约)"]
        PORTS["Ports & PromptCompiler (Microsoft.ML.Tokenizers 配额守门 + 锁定六段骨架)"]
        COG["CognitiveEngine (Microsoft.Extensions.AI + 快慢双模型路由)"]
        STORE["SqliteKernelStore (4 张纯抽象 WAL 表 + IScopedStateMutator 写隔离)"]
        HOST["PluginHost & Observer (AssemblyLoadContext 隔离 + HTTP SSE 只读流)"]
    end

    subgraph MindPlugins["心智类标准插件 (无特权)"]
        PMEM["Avls.Plugins.Memory (memory.sqlite3 FTS5+Vector)"]
        PSCH["Avls.Plugins.Schedule (闹钟/日程)"]
        PGOAL["Avls.Plugins.Goals (自我叙事/预算锁)"]
    end

    subgraph LifePlugins["生活领域标准插件 (<namespace>.*)"]
        PLIFE["health / economy / life / im / media / travel ..."]
    end

    CLK -->|分钟级 kernel.world.tick & AdvanceTimeAsync| FBUS & SPAN
    EXT -->|转换领域事件| PLIFE
    MindPlugins & LifePlugins <-->|发布 FactEvent / 订阅 Topic 或 Tag| FBUS
    MindPlugins & LifePlugins <-->|ProposeIntentAsync / IIntentInterceptor| IBUS
    IBUS -->|阶段二提交成功自动广播 kernel.intent.committed| FBUS
    SPAN -->|广播 started/pulse/suspended/resumed/completed/interrupted| FBUS
    MindPlugins & LifePlugins -->|上报 PerceptionSample| GATE
    FBUS -->|携带唤醒级别事件| GATE
    GATE <-->|PreemptHard / SuspendForDecision| SPAN
    GATE -->|获准唤醒 / 待阅积压| INBOX
    INBOX -->|AcquireNextTurnAsync 交付 WakeupBatch| COG
    COG -->|传入只读 TurnQueryContext 按需收稿| PORTS
    MindPlugins & LifePlugins -->|提交 ContextFragment / CognitiveModifier / 动态工具| PORTS
    PORTS -->|锁定 Prefix-Cache 六段式 Prompt + 工具 Schema| COG
    COG -->|调用内核保底原语或插件工具| SPAN & MindPlugins & LifePlugins
    COG -->|CompleteTurnAsync 自动恢复挂起 Span 并广播 kernel.turn.completed| INBOX & FBUS
    MindPlugins & LifePlugins <-->|自有命名空间写 / 全局只读视图| STORE
    HOST -.->|实时推送独白/Span进度/感知快照| SSE["Observer SSE 客户端"]
```

### 2.2 单次软中断唤醒、按需组装与回合自动恢复完整时序

```mermaid
sequenceDiagram
    autonumber
    participant Clock as ISimulationClock
    participant Health as Avls.Plugins.Health
    participant Im as Avls.Plugins.Im
    participant Gate as WakeupArbiter & SpanManager
    participant Inbox as CognitiveInbox
    participant Cog as CognitiveEngine
    participant Ports as Ports & PromptCompiler
    participant Mem as Avls.Plugins.Memory
    participant LLM as Remote LLM (Microsoft.Extensions.AI)

    Note over Gate: 当前主槽正在运行 economy.office_work (Elapsed=95m, WakeupBarrier=0.55)
    Clock->>Health: WorldTicker.TickWorldAsync(1.0m) -> 广播 kernel.world.tick
    Health->>Gate: 上报高烧体感 / 发布 FactEvent(SoftWakeup, Urgency=0.86 >= 0.55)
    Gate->>Gate: SuspendForDecisionAsync("primary") -> 状态冻结为 SuspendedSoft
    Gate->>Inbox: EnqueueApprovedWakeup(evt) 开启 3s 滑动防抖窗口
    Im-->>Gate: 1.2s 后好友林晓发来消息 FactEvent(SoftWakeup, Urgency=0.60 >= 0.55)
    Gate-->>Inbox: 合并入同一防抖窗口
    Inbox->>Cog: 窗口封帧，授予独占租约 ICognitiveTurnLease(WakeupBatch 含 2 条触发事件)
    Cog->>Ports: 构造只读 TurnQueryContext(SimNow, Batch, WorldSnapshot) 向全插件征集端口输入
    Mem-->>Ports: 检索林晓相关情景记忆 -> ContextFragment(MemoryStream)
    Im-->>Ports: 仅提取林晓最近会话 -> ContextFragment(ActiveScene)
    Health-->>Ports: 提交高烧疲惫语气修饰 -> CognitiveModifier(Urgency=0.86)
    Ports-->>Cog: Token 配额截断后输出六段式锁定 Prompt + 条件解锁工具集
    Cog->>LLM: 单飞推理请求 (产出 InnerMonologue + Tool Calls)
    alt 分支 A：仅调用瞬时工具回复消息 (未调中断亦未启新 Span)
        LLM-->>Cog: 独白 + 调用瞬时工具 im__reply_message("我有点发烧，先把这段代码收个尾")
        Cog->>Inbox: lease.CompleteTurnAsync(report)
        Inbox->>Gate: 检测到 office_work 仍处 SuspendedSoft -> 自动调用 ResumeSpanAsync 恢复 Active！
    else 分支 B：调用经济插件请假工具并开启就医新 Span
        LLM-->>Cog: 调用 economy__request_sick_leave() + health__go_to_hospital()
        Cog->>Gate: TerminateGracefullyAsync(PluginGraceful) 结算 95m 工时 -> StartSpanAsync 启动就医进程
        Cog->>Inbox: lease.CompleteTurnAsync(report)
    end
    Inbox->>Mem: 自动广播 kernel.turn.completed (携带独白、情绪与动作摘要供记忆插件无感归档)
```

---

## 3. 核心子系统 C# 强类型契约与机制详解

### 3.1 基础值对象、双时钟与停机恢复策略（`Avls.Kernel.Common`）

#### 3.1.1 唯一命名空间隔离令牌（`NamespaceId`）
- 定义为 `public readonly partial record struct NamespaceId : IComparable<NamespaceId>`，使用源生成正则 `[GeneratedRegex("^[a-z][a-z0-9_]{1,31}$")]` 在构造期实施零反射高速校验。
- 内置系统保留常量 `NamespaceId.Kernel`（`"kernel"`）；外部插件注册一律通过 `NamespaceId.CreateForPlugin(name)`，试图抢占 `"kernel"` 立即抛出 `ArgumentException`。
- 提供 `OwnsTopic(string topic)` 方法：强制要求任何插件发布的事实事件主题必须以 `"{Namespace}."` 开头，从路由源头根除跨插件伪造领域事件的可能。

#### 3.1.2 绑定显式世界时区的双时钟模型（`ISimulationClock`）
目标服务器 `192.168.31.109` 系统时区为 `Etc/UTC`，因此内核严禁任何模块直接调用 `DateTime.Now`，统一由 `ISimulationClock` 提供对齐至 `SimulationTimeZones.GetAsiaShanghai()`（兼容 Linux IANA `Asia/Shanghai` 与 Windows `China Standard Time`）的 `DateTimeOffset Now`：

$$T_{\text{sim}}(t) = T_{\text{sim\_anchor}} + \operatorname{Round}\big((t_{\text{mono}} - t_{\text{mono\_anchor}}) \times \text{Scale}\big)$$

- **`SystemSimulationClock`（生产与倍速压测时钟）**：底层采用 `Stopwatch.GetTimestamp()` 硬件单调计数器驱动，完全免疫系统 NTP 校时回跳。调用 `SetScale(newScale)` 切换流速（如从 `1.0` 常态切至 `120.0` 倍速压测）时，先在锁内将当前时刻固化为新 `_simAnchor` 再更新 `_scale`，数学上严格保证时间连续单调不跳变。
- **`ManualSimulationClock`（确定性单元测试时钟）**：仅在显式调用 `Advance(TimeSpan)` 或 `SetNow(DateTimeOffset)` 时单向前进（传入负跨度立即抛 `ArgumentOutOfRangeException`），使跨越数小时乃至数天的持续进程与冷却期测试可在几毫秒内零抖动跑完。

#### 3.1.3 进程重启 / 宕机后的三级时间差恢复策略（`GapRecoveryPolicy`）
内核在 `kernel_meta` 表实时记录 `last_tick_sim_at`。服务重启检测到与当前真实东八区时间存在停机缺口 $\Delta T$ 时，按三级策略平滑自愈：
1. **短缺口（$\Delta T \le 15\text{ min}$，如常规升级重启）**：按分钟步长静默快进补跑脉冲（期间屏蔽普通紧迫度唤醒），对齐当前时刻后合并执行一次唤醒检查。
2. **中缺口（$15\text{ min} < \Delta T \le 12\text{ h}$，如宿主机短时维护）**：先将停机前未完结的活跃 `Span` 推进结算至其 `PlannedEndSimAt`；剩余空白时长进入**安全限幅演化模式**（负面生理/考勤紧迫度封顶于 `0.75`，绝不允许无人值守停机期间把 AI“饿死”或“连续旷工开除”），随后注入恢复过渡事件苏醒。
3. **长休眠（$\Delta T > 12\text{ h}$，如停机数日）**：启用**时间胶囊平滑对齐**，冻结停机期间的负面数值惩罚，直接将时钟锚定至当前东八区时间，并在苏醒帧附带叙事过渡提示（*“平淡规律的日子一晃过去了几天……”*）。

---

### 3.2 盲盒事实广播与两阶段匿名意图钩子（`Avls.Kernel.Events.Contracts` & `Routing`）

#### 3.2.1 不可变盲盒事实信封（`FactEvent`）与 `IFactEventBus`
- **严格区分信封头与黑盒载荷**：`FactEvent` 为 `sealed record`，内核仅读取 `EventId`、`CausationId`、`SimTime`、`Source`、`Topic`、`WakeupLevel`（`None | SoftWakeup | HardPreempt`）、`Urgency`（自动钳制于 `[0.0, 1.0]`）、`IsVisibleToAi`、`AiSummary` 与 `SemanticTags`（`FrozenSet<string>`）。
- **物理防篡改载荷**：`Payload` 在构造函数中立即拷贝固化为 `FrozenDictionary<string, object?>`，防止订阅插件 A 修改字典对象污染订阅插件 B；内核对业务插件的 `Payload` 保持 **100% 语义失明**。
- **双重订阅与故障沙箱（`BlindFactEventBus`）**：支持按主题通配（`TopicMatcher`：精确匹配、层级前缀 `prefix.*`、全局 `*`）与按语义标签（`SubscribeTag`）订阅，并对同时命中两者的同一处理器自动去重；每个订阅回调均包裹在独立异常沙箱内，单插件抛错仅记录 `SubscriberFaultRecord` 并递增 `IsolatedFaultCount`，**绝不阻断其余插件或炸毁内核主循环**。

#### 3.2.2 两阶段匿名跨插件意图校验总线（`IIntentHookBus`）
为解决“旅游买票需扣经济插件余额并受目标插件月度预算约束，但三个插件 DLL 之间零编译引用”的难题，`TwoPhaseIntentBus` 实现两阶段原子协议：
1. **免检直通（`IsUnmanagedPassThrough = true`）**：若当前未挂载任何匹配 `proposal.IntentTopic`（如 `"resource.money.spend"`）的拦截器，默认直接返回 `IsApproved = true`，确保任意单个插件拆出都能独立运行。
2. **阶段一（`ValidateAsync` 全员只读预检投票）**：按 `IIntentInterceptor.Order` 升序及命名空间字典序依次调用匹配拦截器的只读校验；一旦任一拦截器返回 `IntentVote.Veto(reasonCode, reasonForAi)`，汇总所有否决理由立即退回 `IsApproved = false`，**阶段二一次都不执行，彻底杜绝“扣了钱却没买成票”的半截脏状态**。
3. **阶段二（`CommitAsync` 有序提交与锁外广播）**：全票 `Allow` 后按相同确定性顺序执行 `CommitAsync` 收集 `IntentReceipt`，并在释放提案门控锁后自动向 `IFactEventBus` 广播 `KernelTopics.IntentCommitted`（`"kernel.intent.committed"`）留痕。

---

### 3.3 持续进程槽（Span）与软硬双轨四分类中断引擎（`Avls.Kernel.Events.Spans`）

在微内核视角下，“上班 4 小时”、“夜间睡眠 7.5 小时”、“坐高铁 2 小时”、“刷短视频 20 分钟”统统只是占用某一互斥组（默认 `SpanDefaults.PrimaryMutexGroup = "primary"`）的抽象持续进程（`SpanSnapshot`）。

#### 3.3.1 四种标准中断结算模式（`InterruptMode`）
当持续进程未达 `PlannedMinutes` 而提前终结（`SpanStatus.Interrupted`）时，内核在 `kernel.span.interrupted` 事件载荷的 `SpanLifecycleEventData` 中精准标注以下四种成因之一，赋能所属插件做差异化业务结算：
1. **`InterruptMode.PluginGraceful`（插件专属工具优雅早退）**：LLM 调用了所属插件暴露的专属工具（如 `economy__request_sick_leave`），插件内部调用 `TerminateGracefullyAsync(callerNamespace, spanId, exitTag, reason)`。内核强制校验 `callerNamespace == span.Owner`（越权立即抛 `UnauthorizedAccessException`），携带自定义 `ExitTag`（如 `"sick_leave"`）平滑结算。
2. **`InterruptMode.LlmAbrupt`（内核通用保底强退）**：LLM 直接调用内核常驻原语 `kernel__interrupt_span`，触发 `InterruptAbruptlyAsync` 强行中止。
3. **`InterruptMode.MutexSuperseded`（互斥槽自动顶替防卡死）**：LLM 未调任何结束工具而直接启动了同 `MutexGroup` 的新持续进程（如发烧时直接调用 `health__go_to_hospital`），`StartSpanAsync` 自动先行以 `MutexSuperseded` 终结旧进程并广播结算事件，再激活新进程，彻底消除状态卡死。
4. **`InterruptMode.HardPreempt`（不可抗力硬抢占）**：收到 `WakeupLevel.HardPreempt` 极端事件（如急性昏迷休克），内核在唤醒 LLM 前调用 `PreemptHardAsync` 直接强制终止活跃进程，杜绝“已昏迷的 AI 仍决定继续敲代码”的逻辑荒谬。

#### 3.3.2 脉冲守恒与防重入无死锁并发架构
- **脉冲守恒定律**：`SpanManager.AdvanceTimeAsync` 通过脉冲计数 `EmittedPulseCount` 与累计脉冲时长 `PulsedMinutes` 加尾脉冲补齐机制（自适应容忍 `1e-9` IEEE-754 浮点尾差），严格保证任何自然完成进程派发的全部 `kernel.span.pulse` 事件 `DeltaMinutes` 之和精确等于 `PlannedMinutes`，且处于 `SuspendedSoft` 冻结期间绝对不累加时长。
- **双层锁分离 + 广播重入串行作用域**：写路径由 `SemaphoreSlim _stateGate` 配合同调用链 `AsyncLocal<ReentrantPublishScope>` 串行化，读路径由轻量内存锁 `_snapshotLock` 保护预生成的不可变快照镜像 `_activeSnapshots`；所有外部委托与事件广播均在同步内存锁之外执行，允许订阅插件在收到 `SpanCompleted` / `SpanInterrupted` 回调的同一调用链中安全重入调用 `StartSpanAsync` 或 `GetActiveSpan` 而绝不死锁。

---

### 3.4 Maslow 紧迫度校准、施密特监测与单飞合并邮箱（`Avls.Kernel.Events.Gatekeeping`）

1. **Maslow 五档紧迫度防通胀校准（`UrgencyCalibrator`）**：
   - 按 `UrgencyTier` 硬性封顶各需求层上限：`Critical (1.00)`、`Survival (0.95)`、`Obligation (0.85)`、`Affective (0.65)`、`Leisure (0.45)`，支持叠加命名空间权重乘数 $W_{\text{ns}}$：
     $$U_{\text{eff}} = \min\Big(\operatorname{TierCap}(\text{tier}),\ \operatorname{Clamp}(U_{\text{raw}}, 0.0, 1.0) \times W_{\text{ns}}\Big)$$
   - 同时映射至三级注意力频段（`PerceptionAttentionBand`）：`SilentSteadyState (< 0.30)` 潜意识静默省略、`AmbientBackground ([0.30, 0.70))` 背景简述、`FocalSomatic (>= 0.70)` 显著焦点完整注入主观体感。
2. **施密特触发器防抖监测（`SchmittUrgencyMonitor`）**：
   - 设立三道唤醒水位线：`Notice (0.65，冷却 25m)`、`Urgent (0.80，冷却 10m)`、`Critical (0.92，冷却 3m)`，并引入 **`HysteresisMargin = 0.05`** 回差裕量。
   - 仅当感知指标向上跨越更高水位档，或停留在当前档位已超过对应冷却期时，才触发一次 `kernel.urgency.crossed` 软唤醒候选；数值必须回落至 `档位阈值 - 0.05` 以下才退档复位，彻底根治临界值附近每分钟反复唠叨打断 AI 的顽疾。
3. **双轨唤醒仲裁与单飞防抖邮箱（`WakeupArbiter` & `CognitiveInbox`）**：
   - `SoftWakeup` 事件若低于当前主进程 `WakeupBarrier`，被静默拦截存入 `DeferredNotice` 待阅缓冲区（待 AI 睡醒或下次被高优事件唤醒时随 `WakeupBatch.DrainedDeferredNotices` 一并排空展示）；若突破屏障，则先冻结主进程为 `SuspendedSoft` 再投入合并窗。
   - `CognitiveInbox` 默认开启 `DebounceWindow = 3s` 滑动合并窗（上限 `MaxBatchWait = 8s`，`HardPreempt` 支持 `bypassDebounce: true` 立即截断封帧），并通过单飞锁交付 `ICognitiveTurnLease`。
   - **回合收尾防冻结闭环**：当调用 `lease.CompleteTurnAsync(report)`（或因异常进入 `DisposeAsync` 兜底）时，邮箱自动扫描所有仍停留在 `SuspendedSoft` 的进程并调用 `ResumeSpanAsync` 恢复运行，确保“上班途中顺手回条消息”后无缝继续上班计时。

---

### 3.5 受配额管控的四端口刚性 Prompt 骨架编译器（`Avls.Kernel.Ports` & `Prompting`）

为同时实现**高命中大模型 Prefix KV Cache**、**插件细腻影响心智体验**与**杜绝 Prompt 膨胀失控**，`PromptCompiler` 刚性锁死以下六段式拼装顺序，并通过 `Microsoft.ML.Tokenizers` 实施硬性 Token 配额截断：

```text
================ [System 静态前缀区：最大化命中大模型 Prefix KV Cache] ================
[段 0：内核元协议与基础人设头 (内核持有，全天静态不变)]
  - 核心身份底色、性格特质、语言风格（加载自人设配置）
  - 沉浸铁律：你是真实生活在现代都市中的独立个体，严禁自视作 AI 助手，严禁提及系统术语或数值。

[槽位 A：SelfAnchor 身份锚点、长期目标与今日日程 (全局预算 <= 600 Tokens，单插件 <= 350T)]
  - 优先排布 IsCacheStable = true 的稳定片段（如 goals 插件注入的阶段心愿、schedule 注入的今日日程）

[槽位 B：CognitiveMod 状态认知与语气修饰区 (全局预算 <= 150 Tokens，单条 <= 50T，最多 Top-3)]
  - 仅采纳 Urgency >= 0.50 的 CognitiveModifier（如高烧昏沉、微醺、极度困倦），由内核套上防越权沙箱壳

================ [Tools 工具契约区：条件可见性门控过滤] ================
[动态工具栏：单插件 <= 6 个，全局总计 <= 20 个]
  - 内核常驻保底原语（kernel__interrupt_span / kernel__resume_span）+ 通过可见性谓词的插件工具 Schema

================ [User 动态上下文与唤醒尾帧区：按需精准装填] ================
[槽位 C：MemoryStream 情景记忆召回与近期心智流水 (全局预算 <= 1000 Tokens，单插件 <= 350T)]
  - 由 memory 插件基于 TurnQueryContext 按需检索注入相关往事、人际印象与最近行为独白流水

[槽位 D：PerceptionField 紧迫度分层主观体感区 (全局预算 <= 600 Tokens)]
  - 焦点区 (Urgency >= 0.70)：完整展示 SomaticCue 第一人称强烈体感
  - 背景区 (0.30 <= Urgency < 0.70)：紧凑单行展示 AmbientSummary（最多 Top-8 条）
  - 稳态区 (< 0.30)：静默省略，不占任何注意力与 Token

[槽位 E：ActiveScene 当前进程槽进度与实时场景详情 (全局预算 <= 900 Tokens，单插件 <= 350T)]
  - 内核注入当前 ActiveOrSuspendedSpan 进度条 + 活跃插件注入局部场景（如 im 当前对话窗口、media 当前视频流）

[固定尾帧：WakeupBatch 本次唤醒直接原因 + 待阅积压通知 + JSON 结构化独白/工具输出指令]
```

> **防越权沙箱保护**：任何插件通过端口 ③ 提交的 `CognitiveModifier.Instruction` 在进入 `[槽位 B]` 前，均由内核剥离控制字符并强制包裹于防注入隔离壳内（限定仅能影响行文语气与详略，严禁覆盖 JSON 输出格式与安全协议）。

---

### 3.6 单飞认知引擎、双模型路由与动态插件宿主（`Avls.Kernel.Cognition` & `Hosting`）

1. **Single-Flight 认知循环与步数护栏**：
   - 基于 `Microsoft.Extensions.AI`（`IChatClient`）与 `.NET 9` 原生 `JsonSchemaExporter` 自动从 C# 强类型参数生成标准 Function Calling Schema。
   - 单轮认知租约内最多允许连续调用 **`MaxInstantSteps = 6`** 次瞬时工具（如：查天气 -> 查车票 -> 查余额 -> 匿名买票 -> 给朋友发消息 -> 开启“收拾行李”持续进程）；一旦成功启动新的持续进程（`Span`）或显式调用恢复原语，立即结束本轮 ReAct 循环并提交 `CognitiveTurnReport`。
2. **快慢双模型动态路由器（`ModelRouter`）**：
   - **`FastModel`（高性价比轻量快模型）**：承接日常简单生理响应与常规状态衔接（如起床洗漱、饿了点常吃外卖、刷完短视频决定睡前收尾），压降 7×24 小时常态运行成本。
   - **`DeepModel`（旗舰高推理模型）**：当 `WakeupBatch` 涉及深度社交互动、存在多项 `Urgency >= 0.75` 的两难冲突、包含重大资金/人生规划标签、或由 `memory` 插件发起夜间深度日记反思时自动升级路由。
3. **标准插件契约（`IAvlsPlugin`）与 `AssemblyLoadContext` 隔离宿主**：
   - 每个插件编译为独立类库程序集，由宿主通过独立 `AssemblyLoadContext` 加载，分配编译期绑定的 `NamespaceId` 与专属 `IScopedStateMutator`。
   - `Avls.Plugins.Memory` 在自有 SQLite 库中结合原生 `FTS5 (tokenize='trigram')` 中文子串索引与 `.NET 9 System.Numerics.TensorPrimitives.CosineSimilarity` SIMD 硬件加速向量点乘，在不引入任何外部向量数据库或重型本地模型的前提下，10,000 条记忆混合检索耗时 `< 1ms`。

---

### 3.7 4 张纯抽象内核 SQLite WAL 表与 `192.168.31.109` 部署规范（`Avls.Kernel.Storage`）

剥离一切具体业务与记忆表后，微内核核心数据库 `kernel_core.sqlite3`（开启 `PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA busy_timeout=5000;`）永久收敛为 **4 类纯抽象机制表**，新增任意数量插件均无需改动内核 Schema：

```sql
-- 1. 内核时钟锚点与运行元数据表
CREATE TABLE kernel_meta (
    key         TEXT PRIMARY KEY,   -- sim_clock_anchor | last_tick_sim_at | schema_version
    value_json  TEXT NOT NULL,
    updated_at  TEXT NOT NULL
);

-- 2. 插件唯一命名空间状态 KV 表（由 IScopedStateMutator 强制写隔离，支持单事务原子提交）
CREATE TABLE namespace_kv (
    namespace   TEXT NOT NULL,
    key         TEXT NOT NULL,
    value_json  TEXT NOT NULL,
    updated_at  TEXT NOT NULL,
    PRIMARY KEY (namespace, key)
);

-- 3. 持续进程槽（Span）运行态持久化表（保障服务重启后无缝恢复正在进行的上班/睡眠/旅途）
CREATE TABLE active_spans (
    mutex_group              TEXT PRIMARY KEY, -- 默认 "primary"
    span_id                  TEXT NOT NULL UNIQUE,
    owner_ns                 TEXT NOT NULL,
    span_type                TEXT NOT NULL,
    display_title            TEXT NOT NULL,
    started_sim_at           TEXT NOT NULL,    -- ISO-8601 DateTimeOffset (+08:00)
    planned_end_sim_at       TEXT NOT NULL,
    planned_minutes          REAL NOT NULL,
    elapsed_minutes          REAL NOT NULL,
    pulse_interval_min       REAL NOT NULL,
    wakeup_barrier           REAL NOT NULL,
    completion_wakeup_urg    REAL NOT NULL,
    status                   TEXT NOT NULL,    -- Active | SuspendedSoft
    semantic_tags_json       TEXT NOT NULL,
    opaque_context_json      TEXT NOT NULL
);

-- 4. 内核持久化定时器与事件因果审计流水表（超期流水自动滚动压缩归档至 /mnt/data）
CREATE TABLE kernel_timers (
    timer_id     TEXT PRIMARY KEY,
    owner_ns     TEXT NOT NULL,
    fire_sim_at  TEXT NOT NULL,
    topic        TEXT NOT NULL,
    payload_json TEXT NOT NULL
);
CREATE INDEX idx_kernel_timers_fire ON kernel_timers(fire_sim_at);

CREATE TABLE event_journal (
    seq_id             INTEGER PRIMARY KEY AUTOINCREMENT,
    event_id           TEXT NOT NULL UNIQUE,
    causation_id       TEXT,
    sim_time           TEXT NOT NULL,
    source_ns          TEXT NOT NULL,
    topic              TEXT NOT NULL,
    wakeup_level       TEXT NOT NULL,
    urgency            REAL NOT NULL,
    is_visible_to_ai   INTEGER NOT NULL,
    ai_summary         TEXT NOT NULL,
    semantic_tags_json TEXT NOT NULL,
    payload_json       TEXT NOT NULL
);
```

#### 目标服务器 `192.168.31.109` 部署与资源护栏标准
- **免环境自包含发布**：开发机执行 `dotnet publish src/Avls.Host/Avls.Host.csproj -c Release -r linux-x64 --self-contained`，目标 Ubuntu 24.04 主机**无需安装 .NET Runtime**，直接运行原生二进制文件。
- **冷热双盘目录布局**：
  - **NVMe SSD 热数据区（`/home/sourcecode/avls/runtime/`）**：存放可执行程序、`kernel_core.sqlite3` 及 `plugin_db/*.sqlite3`（如 `memory.sqlite3`）。
  - **3.6T 大盘冷归档区（`/mnt/data/avls_archive/`）**：存放滚动归档的 `events/YYYY-MM-DD.jsonl.zst`、每日反思日记与 `VACUUM INTO` 自动冷备快照。
- **内存预算与守护进程**：.NET 9 主进程 + SQLite WAL + 全套核心插件常驻 RSS 仅约 **`60 MB ~ 110 MB`**；通过 `systemd --user`（配合 `loginctl enable-linger sourcecode`）设置 `MemoryMax=512M` 与 `Restart=on-failure`（5s 退避自愈），对同机运行的 GitLab 等存量服务零干扰，同时通过本地鉴权 HTTP SSE 端点实时输出 AI 内心独白与状态快照。

---

## 4. 跨插件零耦合联动全景验证示例

以**“深夜 00:40 刷短视频（`media`） -> 熬夜引发困倦越界（`health`） -> 入睡（`life`） -> 触发夜间反思日记（`memory` & `goals`）”**为例，验证纯枢纽微内核在零业务代码参与下的完整闭环承载力：

1. **Maslow 限幅防喧宾夺主**：`health` 上报 `health.sleepiness`（`UrgencyTier.Survival`，原始紧迫度 `0.62`，进入背景感知区：*“上下眼皮有点打架，该准备睡了”*）；`media` 上报 `media.boredom`（`UrgencyTier.Leisure`，即使自评 `0.90` 亦被内核硬封顶于 `0.45`）。
2. **自主微惰性开启持续进程**：AI 结合人设产生独白*“躺床上再刷 15 分钟短视频就睡”*，调用 `media__scroll_videos(minutes: 15)`，底层向 `ISpanManager` 注册 `PlannedMinutes = 15.0` 的 `Span` 并附带语义标签 `["entertainment", "screen_time", "late_night"]`。
3. **语义标签无点名副作用**：每分钟 `kernel.span.pulse` 自动继承上述语义标签广播；`health` 插件通过 `SubscribeTag("late_night")` 静默监听（完全不知道对方是 `media` 插件），逐步将困倦紧迫度推升至 `0.81`，跨越施密特 `Urgent (0.80)` 水位线。
4. **自然完结与切入深度睡眠**：`00:55` 刷视频 `Span` 到点派发 `kernel.span.completed` 软唤醒 AI；此时焦点区呈现强烈体感*“困意阵阵袭来，手机差点砸到脸上”*，AI 调用 `life__sleep(hours: 7.5)` 启动带 `"deep_rest"` 语义标签且 `WakeupBarrier = 0.85` 的高屏障睡眠 `Span`。
5. **插件自主驱动夜间记忆整合**：睡眠期间普通好友消息因低于 `0.85` 自动进入 `DeferredNotice` 不吵醒 AI；同时 `memory` 与 `goals` 插件监听到带 `"deep_rest"` 标签的 `kernel.span.started` 事件，自主在后台拉取当日 `kernel.turn.completed` 流水生成第一人称日记并刷新次日 `SelfAnchor` 意图——**全过程微内核一行记忆、睡眠或视频代码都没写！**

---

## 5. 研发工程规范（主控 + 子 Agent 协同范式 & 代码注释标准）

为保障微内核演进的高内聚、零竞态与长期可维护性，AVLS 全仓严格执行以下工程研发与质量门禁规范：

### 5.1 主控 + 子 Agent（Master + Subagent）并行研发范式
1. **契约先行锁定（Contract-First Locking）**：任何子系统开发启动前，由**主控 Agent** 先行完成架构边界拍板，在 `Common` 与 `Contracts` / 接口层落地全部强类型枚举、不可变 Record 与核心接口签名，锁定跨模块契约基线。
2. **无重叠模块切片并行研发（Disjoint Module Slicing）**：主控 Agent 按正交子域将实现类、单元测试套件与架构/开发文档拆分为**文件白名单完全不重叠**的独立任务切片，分派给多个专业**子 Agent** 并行研发，从物理上消除多 Agent 并发写冲突。
3. **主控统一编译、并发审查与测试收口（Centralized Verification Gate）**：子 Agent 专注契约实现与文档对齐，严禁在并行阶段各自执行 `dotnet build`、`dotnet test`（避免争抢 MSBuild `obj/bin` 文件锁）或执行 `git` 操作；所有切片汇合后，由**主控 Agent** 统一审查锁序与防重入死锁边界，执行 `-warnaserror` 编译、全量测试与版本提交。

### 5.2 编译器级零警告门禁与 100% 详尽中文注释规范
根级 `Directory.Build.props` 全局启用：
```xml
<TargetFramework>net9.0</TargetFramework>
<LangVersion>latest</LangVersion>
<Nullable>enable</Nullable>
<TreatWarningsAsErrors>true</TreatWarningsAsErrors>
<GenerateDocumentationFile>true</GenerateDocumentationFile>
```
- **编译器级注释门禁**：开启 `GenerateDocumentationFile=true` 配合 `TreatWarningsAsErrors=true` 后，任何 `public` / `protected` 类型、枚举成员、记录属性、接口方法或参数若遗漏 XML 文档注释，编译器将直接报 `CS1591` 错误阻断构建。
- **四级详尽中文注释标准**：
  1. **文件头模块横幅注释**：每个 `.cs` 文件顶部必须标明所属架构分层（`Layer 0 ~ Layer 3`）、文件核心职责边界，以及核心实现类的并发锁层级与防重入死锁设计说明；
  2. **类型与接口 `<summary>` / `<remarks>` 注释**：清晰阐明该类型的设计意图、不变式保障（如盲盒语义失明、脉冲守恒定律）与跨模块协作方式；
  3. **字段、常量与属性语义注释**：无论公开属性还是复杂状态机的私有核心字段（如门控信号量、脉冲累积器、施密特回差状态），均须准确注释其业务/机制含义、单位量纲、取值范围及线程安全归属；
  4. **方法签名、异常契约与关键分支行内注释**：完整标注 `<param>`、`<returns>`、`<exception>` 边界条件，并在锁内外切换、两阶段回退、防抖截断等关键控制流处编写清晰的中文行内注释。

---

## 6. 四阶段研发里程碑（M1 ~ M4）与验收矩阵

| 里程碑 | 阶段主题与核心交付模块 | 关键量化验收标准 | 当前状态 |
| :---: | :--- | :--- | :---: |
| **M1** | **基础值对象、双时钟、盲盒事件系统、Span 进程槽与门控邮箱**<br/>(`Avls.Kernel.Common` & `Avls.Kernel.Events.*` + `Avls.Kernel.Tests`) | 1. 东八区双时钟单调演进与倍率切换无跳变；<br/>2. `FactEvent` 防冒名与冻结载荷、单插件异常沙箱隔离；<br/>3. `IIntentHookBus` 免检直通、多拦截器联合审批与否决零脏写；<br/>4. `SpanManager` 脉冲守恒、软硬双轨四分类中断、锁外广播防重入死锁；<br/>5. 施密特 `0.05` 回差防抖、单飞租约收尾自动恢复挂起 Span；<br/>6. `dotnet build -warnaserror` 零警告且全套 xUnit 测试 100% 通过。 | **已完成 ✅** |
| **M2** | **4 表纯抽象 SQLite WAL 持久化与命名空间写隔离存储**<br/>(`Avls.Kernel.Storage`) | 1. 基于 `Microsoft.Data.Sqlite` 落地 WAL 4 表 Schema 与单事务原子落盘；<br/>2. `IScopedStateMutator` 编译期+运行期拦截跨命名空间越权写；<br/>3. 验证服务崩溃重启后 `active_spans` 进度恢复与三级停机缺口自愈（`GapRecoveryPolicy`）。 | **待启动 ⏳** |
| **M3** | **四端口 Token 配额守门员与刚性锁定 Prompt 骨架编译器**<br/>(`Avls.Kernel.Ports` & `Avls.Kernel.Prompting`) | 1. 集成 `Microsoft.ML.Tokenizers` 实现各槽位与单插件精确 Token 计量截断；<br/>2. 验证 `IsCacheStable` 前缀字节级确定性稳定（保障 Prefix Cache 命中率）；<br/>3. 验证 `CognitiveModifier` 防越权沙箱壳与动态工具数量上限守门。 | **待启动 ⏳** |
| **M4** | **单飞认知引擎、动态插件宿主、首批核心插件与 Linux 自包含部署**<br/>(`Avls.Kernel.Cognition`, `Avls.Host` & `Avls.Plugins.*`) | 1. 基于 `Microsoft.Extensions.AI` 跑通 Single-Flight 认知循环、双模型路由与 `kernel.turn.completed` 回执闭环；<br/>2. `AssemblyLoadContext` 动态挂载 `memory` / `health` / `economy` / `life` 等插件跑通 7 天倍速仿真；<br/>3. `linux-x64 --self-contained` 发布至 `192.168.31.109` 稳定守护运行且常驻 RSS `< 150 MB`。 | **待启动 ⏳** |
