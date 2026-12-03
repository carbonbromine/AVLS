# AVLS 微内核事件系统与持续进程控制权威开发手册（v2.2 C# / .NET 9）

> **历史参考**：本文描述旧 M1；K0 已将事件组件与旧时钟原样移至 [Avls.Legacy.M1](../../src/Avls.Legacy.M1/Avls.Legacy.M1.csproj)。以下路径保留历史含义；V2 开发以 [当前契约](m1_v2_contract.md) 为准。
> **所属工程（旧基线）**：`Avls.Kernel` (`src/Avls.Kernel/Common` & `src/Avls.Kernel/Events`) <br>
> **配套测试**：`Avls.Kernel.Tests` (`tests/Avls.Kernel.Tests`)  
> **目标框架**：`.NET 9.0` (`C# 13`, `Nullable=enable`, `TreatWarningsAsErrors=true`, `GenerateDocumentationFile=true`)  
> **架构基线**：100% 业务语义失明（Semantic Blindness）、不可变冻结盲盒契约、单插件故障沙箱隔离、软硬双轨四分类中断状态机、无死锁锁外广播与单飞认知租约自动恢复闭环  
> **关联规范**：[`docs/event_and_kernel_boundary_spec.md`](../event_and_kernel_boundary_spec.md) · [`docs/kernel_design_spec.md`](../kernel_design_spec.md) · [`docs/dev/coding_and_comment_standards.md`](./coding_and_comment_standards.md)

---

## 第 1 章：模块切分与分层职责矩阵

内核事件系统是 AVLS 极简纯枢纽微内核（Pure Hub Microkernel）的心脏传输与过程控制底座。它**完全不感知任何具体生活或心智业务词汇**（如金钱、饥饿、高烧、车票、微信、记忆、日程），仅面向唯一命名空间（`NamespaceId`）提供**东八区双时钟演进、盲盒事实广播、两阶段匿名意图校验、持续进程槽（Span）生命周期托管以及认知唤醒节流门控**。

### 1.1 内部单向分层依赖架构图（Layer 0 ~ Layer 3）

```mermaid
flowchart TD
    subgraph L3["Layer 3: 事件微内核顶层装配与门面聚合层 (Avls.Kernel.Events)"]
        OPT["EventKernelOptions<br/>聚合 Inbox & Monitor · DeterministicTest / WithDebounce / Validate"]
        FACADE["EventKernelSubsystem<br/>纯组合根门面 · AssembleCore 单一真值装配 · 唤醒回路绑定 · 逆序释放"]
    end

    subgraph L2D["Layer 2D: 世界时间推进编排层 (Avls.Kernel.Events.Ticking)"]
        TICK["IWorldTickDriver / WorldTickDriver<br/>SemaphoreSlim 单步串行门控 · 时钟对齐 + WorldTick 广播 + Span 推进"]
    end

    subgraph L2A["Layer 2A: 盲盒路由与两阶段意图层 (Avls.Kernel.Events.Routing)"]
        MATCH["TopicMatcher<br/>ReadOnlySpan 零分配精确 / 层级前缀 / 全局通配匹配"]
        FBUS["IFactEventBus / BlindFactEventBus<br/>主题+标签双重命中去重 · 单插件异常沙箱隔离"]
        IBUS["IIntentHookBus / TwoPhaseIntentBus<br/>_proposalGate 防双花 · 免检直通 · 一票否决零脏写 · 锁外广播"]
    end

    subgraph L2B["Layer 2B: 持续进程槽状态机引擎层 (Avls.Kernel.Events.Spans)"]
        SPAN["ISpanManager / SpanManager<br/>双层锁分离 + 广播重入作用域 · 脉冲守恒定律 · 四分类中断结算"]
    end

    subgraph L2C["Layer 2C: 紧迫度校准、施密特监测与单飞门控层 (Avls.Kernel.Events.Gatekeeping)"]
        CAL["UrgencyCalibrator<br/>Maslow 五档封顶 + 命名空间动态权重 + 三级注意力频带"]
        SCH["SchmittUrgencyMonitor<br/>三档水位线 + 0.05 回差退档 + 分级冷却重提醒"]
        ARB["IWakeupArbiter / WakeupArbiter<br/>内部忽略 / 屏障暂存 / 软挂起入队 / 硬抢占直通四路分流"]
        INB["ICognitiveInbox / CognitiveInbox<br/>Single-Flight 信号量 · 滑动防抖封帧 · 提交与异常释放自动恢复挂起 Span"]
    end

    subgraph L1["Layer 1: 不可变事件契约层 (Avls.Kernel.Events.Contracts)"]
        ENUM["EventEnums<br/>WakeupLevel / UrgencyTier / SpanStatus / InterruptMode / IntentVoteKind"]
        FACT["FactEvent & KernelTopics<br/>OwnsTopic 归属防伪 + FrozenDictionary 盲盒信封 + 标准载荷键常量"]
        INTM["IntentModels<br/>IntentProposal / IntentVote / IntentReceipt / IntentVetoDetail / IntentOutcome / IIntentInterceptor"]
        SPNM["SpanModels<br/>SpanDefaults / SpanStartRequest / SpanSnapshot / SpanLifecycleEventData"]
        GATM["GatekeepingModels<br/>PerceptionSample / DeferredNotice / WakeupBatch / CognitiveTurnReport"]
    end

    subgraph L0["Layer 0: 微内核基础值对象与双时钟层 (Avls.Kernel.Common)"]
        NS["NamespaceId<br/>唯一命名空间正则强校验 · kernel 保留字保护 · OwnsTopic 前缀鉴权"]
        CLK["ISimulationClock / SimulationTimeZones<br/>SystemSimulationClock (Stopwatch 锚点平移) · ManualSimulationClock"]
    end

    OPT --> FACADE
    FACADE --> L2A & L2B & L2C & L2D
    L2D --> FBUS & L2B
    L2B --> FBUS
    SCH --> CAL & FBUS
    ARB --> SPAN & INB
    INB --> SPAN & FBUS
    IBUS --> MATCH & FBUS
    FBUS --> MATCH
    L2A & L2B & L2C & L2D --> L1 --> L0
```

> **严格单向无环依赖约束**：`Layer 0` 零外部依赖；`Layer 1` 仅依赖 `Layer 0`；`Layer 2B (Spans)` 与 `Layer 2C (Gatekeeping)` 仅通过 `Layer 2A` 的抽象接口（`IFactEventBus`）发布生命周期与回执事件，`Layer 2D (Ticking)` 仅依赖 `Layer 0`（`ISimulationClock`）、`Layer 2A`（`IFactEventBus`）与 `Layer 2B`（`ISpanManager`），而 `BlindFactEventBus` 的唤醒出口由顶层纯组合根 `Layer 3 (EventKernelSubsystem)` 在构造末尾通过 `SetWakeupSink` 延迟桥接至 `IWakeupArbiter.EvaluateAndRouteAsync`，彻底消除了编译期与构造期循环依赖。

---

### 1.2 `src/Avls.Kernel/` 全部源码文件逐文件职责清单

当前事件与基础子系统在 `src/Avls.Kernel/` 下共落地 **24 个 `.cs` 源码文件**（在原有 22 个文件基础上，按 SRP 将世界时间推进驱动器拆分为 `Events/Ticking/IWorldTickDriver.cs` 与 `WorldTickDriver.cs`，并将 `IFactEventBus`、`IIntentHookBus`、`ISpanManager`、`ICognitiveInbox`、`IWakeupArbiter` 接口契约及 `EventKernelOptions` 配置记录各自独立成文件，严格贯彻单一职责原则）：

| 序号 | 所属分层 | 相对路径 (`src/Avls.Kernel/...`) | 核心公开类型 | 职责边界与核心机制摘要 |
| :---: | :---: | :--- | :--- | :--- |
| 01 | Layer 0 | `Common/NamespaceId.cs` | `NamespaceId` | 全局唯一命名空间值对象，编译期正则 `^[a-z][a-z0-9_]{1,31}$` 校验、保留 `NamespaceId.Kernel`、提供 `OwnsTopic` 前缀所有权鉴权。 |
| 02 | Layer 0 | `Common/ISimulationClock.cs` | `ISimulationClock`, `SimulationTimeZones`, `SystemSimulationClock`, `ManualSimulationClock` | 显式绑定 `Asia/Shanghai` 世界时区的双时钟体系：基于 `Stopwatch` 单调计时器实现无跳变倍速切换，并提供零抖动确定性手动测试时钟。 |
| 03 | Layer 1 | `Events/Contracts/EventEnums.cs` | `WakeupLevel`, `UrgencyTier`, `SpanStatus`, `InterruptMode`, `IntentVoteKind` | 集中定义三级唤醒级别、五档马斯洛需求优先级、持续进程四状态、四种细分中断成因与两阶段意图选票枚举。 |
| 04 | Layer 1 | `Events/Contracts/FactEvent.cs` | `KernelTopics`, `FactEvent` | 定义 `kernel.*` 纯机制标准事件主题常量与标准载荷键常量 `WorldTickDeltaMinutesPayloadKey`（`"delta_minutes"`），以及不可变盲盒事实信封（构造期强制 `OwnsTopic` 鉴权并固化 `FrozenDictionary` 载荷）。 |
| 05 | Layer 1 | `Events/Contracts/IntentModels.cs` | `IntentProposal`, `IntentVote`, `IntentReceipt`, `IntentVetoDetail`, `IntentOutcome`, `IIntentInterceptor` | 定义跨插件零点名两阶段意图协议的提案、选票、回执、否决详情、裁决结果及拦截器契约接口。 |
| 06 | Layer 1 | `Events/Contracts/SpanModels.cs` | `SpanDefaults`, `SpanStartRequest`, `SpanSnapshot`, `SpanLifecycleEventData` | 定义持续进程槽默认常量、启动请求包、只读运行态快照及 `kernel.span.*` 标准结算载荷模型。 |
| 07 | Layer 1 | `Events/Contracts/GatekeepingModels.cs` | `PerceptionSample`, `DeferredNotice`, `WakeupBatch`, `CognitiveTurnReport` | 定义环境感知上报输入、屏障拦截待阅通知、防抖合并唤醒批次帧及单飞回合完成回执模型。 |
| 08 | Layer 2A | `Events/Routing/TopicMatcher.cs` | `TopicMatcher` | 无状态零分配路由模式校验与匹配工具，支持全局 `"*"`、严格点号边界层级前缀 `"<prefix>.*"` 与多段精确主题匹配。 |
| 09 | Layer 2A | `Events/Routing/IFactEventBus.cs` | `SubscriberFaultRecord`, `IFactEventBus` | 定义一对多单向事实广播总线接口及订阅插件未捕获异常的诊断审计记录。 |
| 10 | Layer 2A | `Events/Routing/BlindFactEventBus.cs` | `BlindFactEventBus` | 盲盒事实总线生产实现：锁内快照提取、`(NamespaceId, Handler)` 跨主题与标签双重命中去重、单插件异常沙箱隔离及唤醒出口转发。 |
| 11 | Layer 2A | `Events/Routing/IIntentHookBus.cs` | `IIntentHookBus` | 定义两阶段匿名跨插件意图校验与有序提交钩子总线接口。 |
| 12 | Layer 2A | `Events/Routing/TwoPhaseIntentBus.cs` | `TwoPhaseIntentBus` | 两阶段意图总线生产实现：`_proposalGate` 防并发双花、零拦截免检直通、三级确定性排序、否决零脏写及**锁外广播 `kernel.intent.committed` 防重入死锁**。 |
| 13 | Layer 2B | `Events/Spans/ISpanManager.cs` | `ISpanManager` | 定义持续进程槽（Span）查询、启动顶替、脉冲推进、软挂起恢复、鉴权优雅早退、保底强退及硬抢占控制接口。 |
| 14 | Layer 2B | `Events/Spans/SpanManager.cs` | `SpanManager` | 持续进程槽核心状态机引擎：双层锁分离 + 广播重入串行作用域、自适应容差脉冲守恒与尾脉冲补齐、跨插件越权拦截及四分类中断派发。 |
| 15 | Layer 2C | `Events/Gatekeeping/UrgencyCalibrator.cs` | `PerceptionAttentionBand`, `CalibratedPerception`, `UrgencyCalibrator` | Maslow 五档硬上限校准器：支持命名空间动态权重调节、指标前缀防伪校验及静默/背景/焦点三段认知注意力频带划分。 |
| 16 | Layer 2C | `Events/Gatekeeping/SchmittUrgencyMonitor.cs` | `UrgencyBandRule`, `SchmittUrgencyMonitor` | 多水位带施密特紧迫度监测器：实现上升沿跨带触发、`0.05` 迟滞回差防震荡退档与同档持续高水位分级冷却重提醒。 |
| 17 | Layer 2C | `Events/Gatekeeping/IWakeupArbiter.cs` | `WakeupRoutingAction`, `WakeupRoutingDecision`, `IWakeupArbiter` | 定义候选事实事件进入认知邮箱前的四路唤醒门控裁决枚举、裁决回执结构与仲裁器契约。 |
| 18 | Layer 2C | `Events/Gatekeeping/WakeupArbiter.cs` | `WakeupArbiter` | 唤醒门控仲裁器实现：协调后台忽略、屏障拦截转积压、越障软挂起主槽进程及硬抢占先强断进程再旁路防抖入队。 |
| 19 | Layer 2C | `Events/Gatekeeping/ICognitiveInbox.cs` | `ICognitiveTurnLease`, `ICognitiveInbox` | 定义 Single-Flight 单飞认知回合独占租约与滑动防抖合并邮箱契约。 |
| 20 | Layer 2C | `Events/Gatekeeping/CognitiveInbox.cs` | `CognitiveInbox` | 单飞合并邮箱实现：基于 `Stopwatch` 单调时钟滑动防抖与最大等待封顶、硬抢占信号即时截断、以及**正常提交与异常 `DisposeAsync` 双路径自动恢复挂起进程**。 |
| 21 | Layer 2D | `Events/Ticking/IWorldTickDriver.cs` | `IWorldTickDriver` | 定义世界时间单步推进驱动器契约：暴露 `CompletedTickCount`、`TotalAdvancedSimMinutes` 只读累计指标与 `TickWorldAsync` 异步推进原语。 |
| 22 | Layer 2D | `Events/Ticking/WorldTickDriver.cs` | `WorldTickDriver` | 世界时间推进编排实现：注入 `(ISimulationClock, IFactEventBus, ISpanManager)`，内置 `SemaphoreSlim(1, 1)` 单步串行门控防并发跳帧乱序，按严格因果序推进时钟、广播 `kernel.world.tick`（引用 `KernelTopics.WorldTickDeltaMinutesPayloadKey`）并推进 `SpanManager`，实现 `IDisposable`。 |
| 23 | Layer 3 | `Events/EventKernelOptions.cs` | `EventKernelOptions` | 事件微内核全局不可变配置记录：聚合强类型 `Inbox`（`CognitiveInboxOptions`）与 `Monitor`（`SchmittMonitorOptions`）及权重/水位带/故障回调，提供 `DeterministicTest`、`WithDebounce` 预设与 `Validate()`。 |
| 24 | Layer 3 | `Events/EventKernelSubsystem.cs` | `EventKernelSubsystem` | 纯化后的事件微内核顶层组合根门面：收敛为 1 个公开 9 参显式 DI 构造函数（`WakeupArbiter` 接口化为 `IWakeupArbiter`）+ 1 个私有委托构造；静态工厂收敛为 `CreateDefault` 与 `CreateWithBusFactories`（共享 `AssembleCore`），暴露 `WorldTicker` 并按逆序 `Dispose()`。 |

---

### 1.3 `tests/Avls.Kernel.Tests/` 全部 6 个单元测试文件职责清单

| 序号 | 测试文件路径 (`tests/Avls.Kernel.Tests/...`) | 测试类名称 | 覆盖层级 | 核心验收职责概述 |
| :---: | :--- | :--- | :---: | :--- |
| 01 | `ContractsAndClockTests.cs` | `ContractsAndClockTests` | Layer 0 ~ 1 | 验证 `NamespaceId` 格式约束与 `kernel` 保留字保护、UTC 宿主机时间自动对齐东八区及倍率切换单调性、`FactEvent` 防冒名保护与载荷冻结不可变性。 |
| 02 | `RoutingAndIntentBusTests.cs` | `RoutingAndIntentBusTests` | Layer 2A | 验证 `TopicMatcher` 正反边界、`BlindFactEventBus` 主题+标签双重命中去重与单插件抛错沙箱隔离、`TwoPhaseIntentBus` 免检直通、一票否决零脏写与有序提交广播。 |
| 03 | `SpanLifecycleAndInterruptTests.cs` | `SpanLifecycleAndInterruptTests` | Layer 2B | 验证小数步长脉冲总和守恒定律、`SuspendedSoft` 冻结期间零计时与恢复续跑、`TerminateGracefullyAsync` 归属鉴权、四种中断模式分类及回调重入启动新 Span 零死锁。 |
| 04 | `GatekeepingAndInboxTests.cs` | `GatekeepingAndInboxTests` | Layer 2C | 验证 Maslow 五档封顶与注意力分档、施密特跨带触发/冷却抑制/`0.05` 回差复位、高屏障睡眠积压通知合并排空、单飞互斥串行及租约异常 `DisposeAsync` 自动恢复挂起进程。 |
| 05 | `EndToEndEventSystemScenarioTests.cs` | `EndToEndEventSystemScenarioTests` | Layer 3 (E2E) | 基于 `EventKernelSubsystem.CreateDefault` 与模拟插件（经济、健康、社交、记忆）全链路验证软中断请病假、未请假互斥自动顶替、回微信自动恢复上班、急性昏迷硬抢占旁路防抖四大闭环。 |
| 06 | `WorldTickDriverAndSubsystemTests.cs` | `WorldTickDriverAndSubsystemTests` | Layer 2D & Layer 3 | 验证 `WorldTickDriver` 严格因果推进、`SemaphoreSlim` 并发单步串行防乱序与累计指标、`EventKernelOptions`（`DeterministicTest` / `WithDebounce` / `Validate`）及 `EventKernelSubsystem` 单一真值装配与逆序释放。 |

---

## 第 2 章：主控 + 子 Agent 协同开发切分记录

在里程碑 M1（事件系统与持续进程控制底座）研发过程中，团队严格执行 [`docs/dev/coding_and_comment_standards.md`](./coding_and_comment_standards.md) 所确立的 **“契约先行锁定 -> 物理文件排他切片并行 -> 主控并发审查与零警告验收收口”** 工程范式：

| 协同角色 | 负责域定位 | 独占负责/交付的物理文件范围 | 关键工程职责与边界协同成果 |
| :--- | :--- | :--- | :--- |
| **主控 Agent**<br/>*(Lead / Master Agent)* | 架构拍板、契约锁定、并发审查与统一门禁收口 | `Avls.sln`, `Directory.Build.props`,<br/>`src/Avls.Kernel/Common/*`,<br/>`src/Avls.Kernel/Events/Contracts/*`,<br/>底层接口契约及 `SpanManager.cs` 并发核验 | 1. 先行锁定 `NamespaceId`、`ISimulationClock`、`FactEvent`、`IntentProposal`、`SpanSnapshot`、`WakeupBatch` 及核心接口签名；<br/>2. 开启 `TreatWarningsAsErrors=true` 与 `GenerateDocumentationFile=true` 编译器级注释门禁；<br/>3. 统一审查跨组件锁序与回调重入死锁风险，执行 `dotnet build -warnaserror` 与 `dotnet test` 集成收口。 |
| **子 Agent 1**<br/>*(Routing & Intent Bus Engineer)* | 盲盒事实路由与两阶段匿名意图总线实现 | `src/Avls.Kernel/Events/Routing/TopicMatcher.cs`,<br/>`BlindFactEventBus.cs`,<br/>`TwoPhaseIntentBus.cs` | 落地零分配层级通配匹配、订阅快照双重命中去重、单插件异常沙箱隔离、`_proposalGate` 防双花门控，以及阶段二提交完成后**先释放信号量再锁外广播 `kernel.intent.committed`** 的防重入死锁机制。 |
| **子 Agent 2**<br/>*(Gatekeeping, Inbox & Facade Engineer)* | 紧迫度防通胀、施密特监测、唤醒仲裁、单飞邮箱与顶层门面 | `src/Avls.Kernel/Events/Gatekeeping/UrgencyCalibrator.cs`,<br/>`SchmittUrgencyMonitor.cs`, `IWakeupArbiter.cs`, `WakeupArbiter.cs`, `CognitiveInbox.cs`,<br/>`Events/EventKernelOptions.cs`, `EventKernelSubsystem.cs` | 落地 Maslow 五档封顶校准、施密特 `0.05` 回差防抖监测、软硬双轨仲裁、基于 `Stopwatch` 的滑动防抖单飞邮箱、**`CompleteTurnAsync` 与异常 `DisposeAsync` 双路径自动恢复挂起进程闭环**及 `EventKernelSubsystem` 顶层接线。 |
| **子 Agent 3**<br/>*(Full-Path Deterministic Test Author)* | 全路径毫秒级确定性单元测试与端到端生活仿真 | `tests/Avls.Kernel.Tests/RoutingAndIntentBusTests.cs`,<br/>`SpanLifecycleAndInterruptTests.cs`,<br/>`GatekeepingAndInboxTests.cs`,<br/>`EndToEndEventSystemScenarioTests.cs` | 全程采用 `ManualSimulationClock` 与 `debounceWindow: TimeSpan.Zero` 编写无真实睡眠抖动的高密度测试套件，100% 覆盖正常流、越权异常、重入无死锁、故障隔离与四大跨插件生活场景。 |
| **子 Agent 4**<br/>*(Architecture & Dev Doc Author)* | 根指南、总体规范升级与事件系统权威开发手册 | `README.md`,<br/>`docs/kernel_design_spec.md` (升级至 v2.1),<br/>`docs/dev/event_system_dev_doc.md` | 将总体微内核设计规范从早期 Python 原型全面同步升级至 C# / .NET 9 v2.1 定稿版，编写仓库根导航指南，并与全部源码及测试文件逐字段、逐签名 1:1 核对撰写本开发手册。 |

---

## 第 3 章：全量核心类型、枚举与字段内涵字典

本章严格对齐 `src/Avls.Kernel` 源码实现，完整列出所有核心值对象、枚举、不可变记录与配置类的字段类型、取值不变式、微内核可见性边界及设计内涵。

### 3.1 基础值对象与模拟时钟契约（`Avls.Kernel.Common`）

#### `NamespaceId`（`readonly partial record struct : IComparable<NamespaceId>`）
| 成员名称 | C# 类型 | 取值约束与不变式 | 设计内涵与隔离作用 |
| :--- | :--- | :--- | :--- |
| `Kernel` | `static readonly NamespaceId` | 固定常量 `"kernel"`（内部跳过插件限制初始化） | 微内核保留的唯一系统级身份标识，专门用于发布 `kernel.*` 基础设施事实事件。 |
| `Value` | `string` | 源生成正则 `^[a-z][a-z0-9_]{1,31}$`（2~32 字符，小写字母开头） | 经首尾空白修剪与合法性验证后的底层唯一命名空间字符串。 |
| `IsValid` | `bool` | `!string.IsNullOrEmpty(Value)` | 防御 C# 值类型默认构造 `default(NamespaceId)` 绕过参数校验的安全守卫属性。 |
| `IsKernel` | `bool` | `Value == "kernel"` (Ordinal) | 判定当前标识是否为微内核保留命名空间。 |
| `CreateForPlugin(name)` | `static NamespaceId` | 格式非法或传入 `"kernel"` 均抛 `ArgumentException` | 外部业务插件注册命名空间的唯一合法入口，物理阻断业务插件冒充内核身份。 |
| `OwnsTopic(topic)` | `bool` | `IsValid` 且 `topic` 以 `"{Value}."` 开头且后缀长度 `> 0` | 在 `FactEvent` 与 `UrgencyCalibrator` 入口处强制执行主题/指标前缀归属鉴权，杜绝跨命名空间伪造。 |

#### `ISimulationClock`（`interface`）及实现类属性
| 成员名称 | C# 类型 | 取值约束与不变式 | 设计内涵与时区保障 |
| :--- | :--- | :--- | :--- |
| `WorldTimeZone` | `TimeZoneInfo` | 默认通过 `SimulationTimeZones.GetAsiaShanghai()` 解析（兼容 Linux IANA `"Asia/Shanghai"`、Windows `"China Standard Time"` 与兜底自定义 `+08:00`） | 显式锁定的模拟世界地理时区，彻底消除 Ubuntu 服务器系统时区为 `Etc/UTC` 导致的昼夜颠倒问题。 |
| `Scale` | `double` | `SystemSimulationClock` 强制有限正数（`> 0`，拒绝 `NaN`/`Infinity`）；生产默认 `1.0` | 模拟时间相对于物理单调时间的流速倍率（如 `60.0` 表示现实 1 秒推进模拟 1 分钟）。 |
| `Now` | `DateTimeOffset` | 恒对齐至 `WorldTimeZone` 偏移（如 `+08:00`），严格单调不倒退 | 微内核与全插件读取当前模拟世界时间的唯一合法真值源。 |

---

### 3.2 核心机制枚举字典（`EventEnums.cs`、`UrgencyCalibrator.cs`、`IWakeupArbiter.cs`）

| 枚举类型 | 枚举项与整型值 | 内核处理语义与取值内涵 |
| :--- | :--- | :--- |
| **`WakeupLevel`**<br/>*(`Events.Contracts`)* | `None = 0`<br/>`SoftWakeup = 1`<br/>`HardPreempt = 2` | • `None`：纯内部流转事件（如 `kernel.world.tick`、`kernel.span.pulse`），绝不触发 LLM 认知唤醒；<br/>• `SoftWakeup`：常规高优事件（如高烧、急信、进程自然完成），需与主槽 `WakeupBarrier` 比对，越过则将活跃进程置为 `SuspendedSoft` 唤醒 LLM 自主裁决；<br/>• `HardPreempt`：不可抗力强制抢占事件（如急性休克昏迷），内核无需询问 LLM，先行调用 `PreemptHardAsync` 强制终结全场活跃进程，再以 `bypassDebounce: true` 旁路防抖立即唤醒认知。 |
| **`UrgencyTier`**<br/>*(`Events.Contracts`)* | `Critical = 0` (`Cap = 1.00`)<br/>`Survival = 1` (`Cap = 0.95`)<br/>`Obligation = 2` (`Cap = 0.85`)<br/>`Affective = 3` (`Cap = 0.65`)<br/>`Leisure = 4` (`Cap = 0.45`) | 马斯洛五级需求优先级硬封顶分层：从机制根源上锁死各领域的有效紧迫度天花板，防止短视频/逛街等休闲插件（上限 `0.45`）因自评虚高而压过生理病痛（上限 `0.95`）或工作考勤（上限 `0.85`）。 |
| **`SpanStatus`**<br/>*(`Events.Contracts`)* | `Active = 0`<br/>`SuspendedSoft = 1`<br/>`Completed = 2`<br/>`Interrupted = 3` | • `Active`：正常随模拟时钟推进并按周期派发 `kernel.span.pulse`；<br/>• `SuspendedSoft`：因软唤醒越过屏障而被临时冻结进度（期间 `AdvanceTimeAsync` 严禁累加 `ElapsedMinutes`），若当前单飞回合结束未被中断则自动恢复为 `Active`；<br/>• `Completed`：有效执行时长达到 `PlannedMinutes` 自然圆满完结（终态）；<br/>• `Interrupted`：未达计划总时长提前终结（终态，具体成因由 `InterruptMode` 四分类标识）。 |
| **`InterruptMode`**<br/>*(`Events.Contracts`)* | `PluginGraceful = 0`<br/>`LlmAbrupt = 1`<br/>`MutexSuperseded = 2`<br/>`HardPreempt = 3` | • `PluginGraceful`：LLM 调用所属插件专属工具（经 `TerminateGracefullyAsync` 归属鉴权通过，附带自定义 `ExitTag` 如 `"sick_leave"`）；<br/>• `LlmAbrupt`：LLM 直接调用内核保底原语 `kernel__interrupt_span`（`InterruptAbruptlyAsync`）强退；<br/>• `MutexSuperseded`：LLM 未调结束工具直接启动同 `MutexGroup` 新进程，由内核 `StartSpanAsync` 自动先行顶替清理旧进程防死锁；<br/>• `HardPreempt`：遭遇 `WakeupLevel.HardPreempt` 极端事件由内核直接强制清场。 |
| **`IntentVoteKind`**<br/>*(`Events.Contracts`)* | `Allow = 0`<br/>`Veto = 1` | 两阶段匿名意图总线第一阶段（`ValidateAsync` 只读预检）选票结论：全员 `Allow` 方可进入第二阶段 `CommitAsync`；任一 `Veto` 立即阻断提交并零状态变更退回否决原因。 |
| **`PerceptionAttentionBand`**<br/>*(`Events.Gatekeeping`)* | `SilentSteadyState = 0` (`< 0.30`)<br/>`AmbientBackground = 1` (`[0.30, 0.70)`)<br/>`FocalSomatic = 2` (`>= 0.70`) | 校准后有效紧迫度面向 Prompt 组装的三级注意力频带：稳态静默省略（节约 Token 与注意力）、背景单行简述、焦点区高亮注入第一人称主观体感 `SomaticCue`。 |
| **`WakeupRoutingAction`**<br/>*(`Events.Gatekeeping`)* | `Ignored = 0`<br/>`DeferredByBarrier = 1`<br/>`EnqueuedSoftWakeup = 2`<br/>`PreemptedHard = 3` | `IWakeupArbiter.EvaluateAndRouteAsync` 执行完毕后的四路门控裁决结果枚举，分别对应内部事件忽略、低于主槽屏障拦截暂存、软挂起主槽并入队合并、硬抢占强断进程并旁路防抖直通。 |

---

### 3.3 `FactEvent`、`KernelTopics` 与 `SubscriberFaultRecord` 字典

#### 内核保留标准主题常量（`KernelTopics`）
| 常量标识符 | 主题字符串值 | 默认 `WakeupLevel` | 标准 `Payload` 键约定与触发时机 |
| :--- | :--- | :---: | :--- |
| `WorldTick` | `"kernel.world.tick"` | `None` | 载荷键由常量 `KernelTopics.WorldTickDeltaMinutesPayloadKey = "delta_minutes"` 定义（值类型 `double`，`WorldTickDriver.DeltaMinutesPayloadKey` 亦引用该常量），由 `WorldTickDriver.TickWorldAsync`（经 `kernel.WorldTicker`）广播驱动插件后台算术演化。 |
| `SpanStarted` | `"kernel.span.started"` | `None` | `["span_detail"] = SpanLifecycleEventData`，新持续进程激活时广播（`IsVisibleToAi = true`）。 |
| `SpanPulse` | `"kernel.span.pulse"` | `None` | `["span_detail"] = SpanLifecycleEventData`（含 `DeltaMinutes > 0`），按周期刻度及收尾尾脉冲派发。 |
| `SpanSuspended` | `"kernel.span.suspended"` | `None` | `["span_detail"] = SpanLifecycleEventData`，活跃进程被软唤醒事件冻结为 `SuspendedSoft` 时广播。 |
| `SpanResumed` | `"kernel.span.resumed"` | `None` | `["span_detail"] = SpanLifecycleEventData`，挂起进程显式或回合末自动恢复为 `Active` 时广播。 |
| `SpanCompleted` | `"kernel.span.completed"` | `SoftWakeup` | `["span_detail"] = SpanLifecycleEventData`，进程自然到达 `PlannedMinutes` 时以 `CompletionWakeupUrgency` 软唤醒认知。 |
| `SpanInterrupted` | `"kernel.span.interrupted"` | `None` | `["span_detail"] = SpanLifecycleEventData`（含非空 `InterruptMode`、`ExitTag`、`SupersededBy`），供所属插件差异化结算。 |
| `IntentCommitted` | `"kernel.intent.committed"` | `None` | `["proposal"] = IntentProposal`, `["receipts"] = IReadOnlyList<IntentReceipt>`，两阶段意图提交成功后锁外留痕广播。 |
| `UrgencyCrossed` | `"kernel.urgency.crossed"` | `SoftWakeup` | `["calibrated_sample"] = CalibratedPerception`, `["band_name"] = string`, `["band_index"] = int`，施密特跨带或冷却重提醒时派发。 |
| `TurnCompleted` | `"kernel.turn.completed"` | `None` | `["turn_report"] = CognitiveTurnReport`，单飞认知租约正常完成时广播，供记忆插件无感归档独白与行为。 |

#### `FactEvent`（`sealed record`）字段级可见性与不变式
| 属性名 | 类型 | 内核可见性 | 取值不变式与防篡改设计 |
| :--- | :--- | :---: | :--- |
| `EventId` | `string` | 只读路由/溯源 | 非空白字符串；构造缺省时自动生成 32 位无连字符 `Guid.NewGuid().ToString("N")`。 |
| `CausationId` | `string?` | 只读因果链 | 触发本事件的上游 `EventId`、`ProposalId` 或 `SpanId`；空白输入自动归一化为 `null`。 |
| `SimTime` | `DateTimeOffset` | 只读时间戳 | 发生时刻的模拟世界时间（带世界时区偏移）。 |
| `Source` | `NamespaceId` | 强校验鉴权 | 必须满足 `Source.IsValid == true`，否则抛 `ArgumentException`。 |
| `Topic` | `string` | 强校验路由 | 构造时强制校验 `Source.OwnsTopic(Topic)`，越权冒名直接抛 `ArgumentException`。 |
| `WakeupLevel` | `WakeupLevel` | 门控分流依据 | 决定是否移交下游 `IWakeupArbiter` 以及走软唤醒还是硬抢占通道。 |
| `Urgency` | `double` | 纯数值比大小 | 拒绝 `NaN`/`Infinity`（抛 `ArgumentOutOfRangeException`），超出区间自动执行 `Math.Clamp(urgency, 0.0, 1.0)`。 |
| `IsVisibleToAi` | `bool` | 可见性过滤 | 为 `true` 时允许进入待阅积压通知栏（`DeferredNotice`）及供记忆插件订阅采集。 |
| `AiSummary` | `string` | **不透明搬运** | `null` 自动转 `""`；面向 AI 第一人称视角的自然语言事件简述，内核原样搬运绝不解析词义。 |
| `SemanticTags` | `FrozenSet<string>` | 精确集合匹配 | 过滤空白、修剪首尾后固化为 Ordinal `FrozenSet<string>`，支撑跨插件零点名标签联动。 |
| `Payload` | `IReadOnlyDictionary<string, object?>` | **100% 绝对失明** | 构造期立即深拷贝转为 `FrozenDictionary<string, object?>`（空输入复用 `Empty` 单例），防止订阅者 A 篡改字典污染订阅者 B，内核绝不解析插件私有键。 |

- 配套诊断记录 **`SubscriberFaultRecord(NamespaceId SubscriberNamespace, FactEvent Event, Exception Exception)`**：当订阅插件回调抛错被 `BlindFactEventBus` 沙箱捕获时生成，准确锁定故障归属命名空间、触发事件与异常栈。

---

### 3.4 两阶段匿名意图模型字典（`IntentModels.cs`）

| 类型名称 | 字段 / 成员签名 | 取值不变式与两阶段协议内涵 |
| :--- | :--- | :--- |
| **`IntentProposal`**<br/>*(`sealed record`)* | • `ProposalId: string`<br/>• `Source: NamespaceId`<br/>• `IntentTopic: string`<br/>• `SimTime: DateTimeOffset`<br/>• `Parameters: IReadOnlyDictionary<string, object?>`<br/>• `CausationId: string?` | • `Source.IsValid` 必为真，`IntentTopic` 必非空白（注意：**不带目标插件前缀**，如 `"resource.money.spend"`，实现发起方与审批方彻底匿名解耦）；<br/>• `Parameters` 构造期自动冻结为 `FrozenDictionary<string, object?>`，防止多拦截器审议中途篡改提案参数。 |
| **`IntentVote`**<br/>*(`readonly record struct`)* | • `Kind: IntentVoteKind`<br/>• `ReasonCode: string`<br/>• `ReasonForAi: string`<br/>• 静态工厂：`Allow(note)` / `Veto(code, reasonForAi)` | 阶段一只读预检选票：`Allow` 默认填充 `"OK"`；`Veto` 若传入空白 `reasonCode` 自动兜底为 `"VETOED"`，并携带可直接反馈给大模型的自然语言拒绝解释 `ReasonForAi`。 |
| **`IntentReceipt`**<br/>*(`sealed record`)* | • `InterceptorNamespace: NamespaceId`<br/>• `Summary: string`<br/>• `Metadata: IReadOnlyDictionary<string, object?>?` | 阶段二（`CommitAsync`）实际扣减资源或变更状态后由拦截器签发的命名空间执行凭证（如扣款流水号、扣后余额快照）。 |
| **`IntentVetoDetail`**<br/>*(`sealed record`)* | • `VetoedBy: NamespaceId`<br/>• `ReasonCode: string`<br/>• `ReasonForAi: string` | 记录投出否决票的具体插件命名空间、机器码与面向 AI 的拒绝说明。 |
| **`IntentOutcome`**<br/>*(`sealed record`)* | • `ProposalId: string`<br/>• `IsApproved: bool`<br/>• `IsUnmanagedPassThrough: bool`<br/>• `Vetoes: IReadOnlyList<IntentVetoDetail>`<br/>• `Receipts: IReadOnlyList<IntentReceipt>` | • 当零拦截器匹配时：`IsApproved = true, IsUnmanagedPassThrough = true, Receipts = []`，保障单插件拆出可免检独立运行；<br/>• 当被任一拦截器否决时：`IsApproved = false, Vetoes = [...] (非空), Receipts = []`；<br/>• 当全票通过时：`IsApproved = true, IsUnmanagedPassThrough = false, Receipts = [...]`。 |
| **`IIntentInterceptor`**<br/>*(`interface`)* | • `InterceptorNamespace: NamespaceId`<br/>• `TopicPattern: string`<br/>• `Order: int => 0`<br/>• `ValidateAsync(proposal, ct)`<br/>• `CommitAsync(proposal, ct)` | • `TopicPattern` 经 `TopicMatcher.ValidatePattern` 严格校验；<br/>• **契约铁律**：`ValidateAsync` 必须保持 100% 纯只读无副作用，严禁修改任何插件持久化或内存业务状态！ |

---

### 3.5 持续进程槽（Span）模型字典（`SpanModels.cs`）

- **`SpanDefaults` 常量**：`PrimaryMutexGroup = "primary"`、`DefaultPulseIntervalMinutes = 1.0`、`DefaultCompletionUrgency = 0.72`、`LifecycleDetailPayloadKey = "span_detail"`。

| 字段 / 属性 | 所属模型 | 类型 | 取值不变式与状态机语义 |
| :--- | :---: | :--- | :--- |
| `SpanId` | `SpanSnapshot` | `string` | 32 位无连字符唯一 GUID；调用 `TerminateGracefullyAsync` 时凭此 ID 精确核销目标进程。 |
| `Owner` | 请求 & 快照 | `NamespaceId` | 必须 `IsValid == true`；标识拥有该进程的业务插件，是 `PluginGraceful` 优雅早退鉴权的唯一凭据。 |
| `SpanType` | 请求 & 快照 | `string` | 非空白字符串（如 `"office_work"`、`"night_sleep"`）；互斥顶替时以 `"{Owner}.{SpanType}"` 填入 `SupersededBy`。 |
| `DisplayTitle` | 请求 & 快照 | `string` | 非空白人类可读活动标题（如 `"在公司工位写代码上班"`），供 Prompt 场景槽与生命周期摘要直接嵌入。 |
| `MutexGroup` | 请求 & 快照 | `string` | 非空白互斥组名（默认 `"primary"`）。同一互斥组同一时刻至多容纳 1 个 `Active` 或 `SuspendedSoft` 进程。 |
| `StartedSimAt` / `PlannedEndSimAt` | `SpanSnapshot` | `DateTimeOffset` | 启动模拟时刻与按无挂起理想情况推算的初始预计完成时刻（若中途曾软挂起冻结，实际完成时刻顺延）。 |
| `PlannedMinutes` | 请求 & 快照 | `double` | 严格有限正数（`> 0.0`，拒绝 `0`、负数、`NaN`、`Infinity`），表示计划总有效执行模拟分钟数。 |
| `ElapsedMinutes` | `SpanSnapshot` | `double` | 闭区间 `[0.0, PlannedMinutes]`；仅在 `SpanStatus.Active` 期间随推进累加，`SuspendedSoft` 期间严格冻结不变。 |
| `RemainingMinutes` | `SpanSnapshot` | `double` | 计算属性 `Math.Max(0.0, PlannedMinutes - ElapsedMinutes)`。 |
| `ProgressRatio` | `SpanSnapshot` | `double` | 计算属性 `Math.Clamp(ElapsedMinutes / PlannedMinutes, 0.0, 1.0)`。 |
| `PulseIntervalMinutes` | 请求 & 快照 | `double` | 严格有限正数（默认 `1.0`），控制派发 `kernel.span.pulse` 增量事件的固定步长。 |
| `WakeupBarrier` | 请求 & 快照 | `double` | 拒绝 `NaN`/`Infinity`，自动钳制于 `[0.0, 1.0]`（默认 `0.55`）；低于此值的软唤醒被拦截转入待阅积压。 |
| `CompletionWakeupUrgency` | 请求 & 快照 | `double` | 拒绝 `NaN`/`Infinity`，自动钳制于 `[0.0, 1.0]`（默认 `0.72`）；自然完成事件 `kernel.span.completed` 的软唤醒紧迫度。 |
| `Status` | `SpanSnapshot` | `SpanStatus` | 当前快照所处的生命周期状态（活跃槽字典中仅存在 `Active` 或 `SuspendedSoft`）。 |
| `SemanticTags` | 请求 & 快照 | `FrozenSet<string>` | 构造快照时固化为 `FrozenSet<string>`，自动继承至该进程派发的所有 `kernel.span.*` 事件上。 |
| `OpaqueContext` | 请求 & 快照 | `IReadOnlyDictionary<string, object?>` | 构造快照时固化为 `FrozenDictionary<string, object?>`，原样保管插件私有上下文（如班次号、时薪快照），内核绝对失明。 |
| `DeltaMinutes` / `InterruptMode` / `ExitTag` / `Reason` / `SupersededBy` | `SpanLifecycleEventData` | 组合结算字段 | 封装于 `Payload["span_detail"]`：`pulse` 事件携带 `DeltaMinutes > 0`；`interrupted` 事件携带非空 `InterruptMode`、优雅退出标签 `ExitTag` 或顶替者标识 `SupersededBy`。 |

---

### 3.6 感知校准、门控唤醒批次与内核配置字典（`GatekeepingModels.cs`、`UrgencyCalibrator.cs`、`EventKernelOptions.cs`）

| 类型名称 | 核心字段与类型 | 取值不变式与工程设计内涵 |
| :--- | :--- | :--- |
| **`PerceptionSample`** | `Source: NamespaceId`, `MetricKey: string`, `Tier: UrgencyTier`, `RawUrgency: double`, `SomaticCue: string`, `AmbientSummary: string = ""` | 插件上报的单点感知采样；校准时强制验证 `Source.IsValid && Source.OwnsTopic(MetricKey)` 且 `RawUrgency` 为有限实数。 |
| **`CalibratedPerception`** | `Sample: PerceptionSample`, `EffectiveUrgency: double`, `AttentionBand: PerceptionAttentionBand` | `UrgencyCalibrator.Calibrate` 的不可变输出，`EffectiveUrgency` 严格受限于 `[0.0, GetTierCap(Sample.Tier)]`，并附带三段式注意力分类。 |
| **`UrgencyBandRule`** | `Name: string`, `Threshold: double`, `CooldownMinutes: double` | 施密特监测器单级水位规则：`Name` 非空白，`Threshold` 位于 `[0.0, 1.0]` 且多档间严格单调递增，`CooldownMinutes >= 0.0`。 |
| **`WakeupRoutingDecision`** | `Action: WakeupRoutingAction`, `AffectedSpanId: string? = null` | 唤醒仲裁器的结构化裁决回执，记录执行的路由动作及关联的阻挡/挂起/被硬抢占进程 ID。 |
| **`DeferredNotice`** | `OriginalEvent: FactEvent`, `BufferedSimAt: DateTimeOffset`, `BlockedBySpanId: string` | 在高屏障持续进程期间被静默挡下的可见低优通知，保留入队模拟时间与阻挡它的 `SpanId`。 |
| **`WakeupBatch`** | `BatchId: string`, `WakeupSimTime: DateTimeOffset`, `ContainsHardPreempt: bool`, `MaxUrgency: double`, `TriggerEvents: IReadOnlyList<FactEvent>`, `DrainedDeferredNotices: IReadOnlyList<DeferredNotice>`, `ActiveOrSuspendedSpan: SpanSnapshot?` | 单飞认知邮箱封帧后交付 LLM 引擎的完整唤醒上下文包：`TriggerEvents` 至少含 1 条直接触发事件，`DrainedDeferredNotices` 一次性排空此前积压通知，`ActiveOrSuspendedSpan` 提供封帧瞬间主槽快照。 |
| **`CognitiveTurnReport`** | `TurnId: string`, `InnerMonologue: string`, `MoodTag: string`, `ExecutedActions: IReadOnlyList<string>`, `TriggerEventIds: IReadOnlyList<string>` | 单轮认知结束后回交租约的报告，由内核自动封装进 `kernel.turn.completed` 事件广播给记忆等订阅插件。 |
| **`EventKernelOptions`** | • `Inbox: CognitiveInboxOptions`<br/>• `Monitor: SchmittMonitorOptions`<br/>• `CustomUrgencyBands: IReadOnlyList<UrgencyBandRule>?`<br/>• `NamespaceUrgencyWeights: IReadOnlyDictionary<NamespaceId, double>?`<br/>• `FaultObserver: Action<SubscriberFaultRecord>?`<br/>• 预设与工厂：`DeterministicTest`、`WithDebounce(debounceWindow, maxBatchWait)`、`Validate()` | 事件微内核聚合根的一站式强类型不可变配置包：直接聚合 `Inbox`（`CognitiveInboxOptions`）与 `Monitor`（`SchmittMonitorOptions`）消除两套配置并存；提供静态预设 `EventKernelOptions.DeterministicTest`（零防抖测试专用）与快捷工厂 `EventKernelOptions.WithDebounce(TimeSpan debounceWindow, TimeSpan? maxBatchWait = null)`，装配前统一调用 `Validate()` 校验约束。 |

---

## 第 4 章：核心引擎类与函数级实现详解（含并发与状态机时序图）

### 4.1 双时钟引擎：`SystemSimulationClock` & `ManualSimulationClock`

1. **单调计时器锚点平移公式**：
   为彻底免疫操作系统墙上时钟 NTP 回拨及宿主机 `Etc/UTC` 时区干扰，`SystemSimulationClock` 仅在初始化时将锚点时间转换至 `WorldTimeZone`（`Asia/Shanghai`）存入 `_simAnchor`，并记录硬件单调计数器起点 `_monoAnchorTimestamp = Stopwatch.GetTimestamp()`。任意时刻读取 `Now` 时执行：
   $$T_{\text{sim}}(t) = T_{\text{sim\_anchor}} + \operatorname{Round}\Big(\operatorname{ElapsedTicks}(t_{\text{mono\_anchor}}, t) \times \text{Scale}\Big)$$
2. **倍速动态切换无跳变连续性证明（`SetScale`）**：
   设在单调时刻 $t_1$ 将流速倍率从 $S_{\text{old}}$ 切换为 $S_{\text{new}}$（`newScale > 0`）。若直接修改 `_scale`，会导致历史区间 $[t_0, t_1]$ 被错误乘上新倍率而发生时间暴涨或倒流跳变。`SetScale` 在 `lock (_sync)` 内原子执行三步重锚：
   - 先按旧倍率算出切换瞬间的精确模拟时间：$T_{\text{sim}}'(t_1) = T_{\text{sim\_anchor}} + \operatorname{Round}((t_1 - t_0) \times S_{\text{old}})$；
   - 令新锚点 `_simAnchor = T_sim'(t_1)`，`_monoAnchorTimestamp = t_1`；
   - 更新 `_scale = S_new`。
   因此在切换右极限 $t \to t_1^+$ 时，$\operatorname{ElapsedTicks}(t_1, t) \to 0$，恒有 $T_{\text{sim}}^+(t_1) = T_{\text{sim}}^-(t_1)$，且对任意 $t_2 > t_1$ 恒有 $T_{\text{sim}}(t_2) \ge T_{\text{sim}}(t_1)$，严格保证了跨倍率切换的时间连续性与单调性。
3. **`ManualSimulationClock` 确定性推进守卫**：
   时间完全静止，唯有显式调用 `Advance(TimeSpan delta)`（要求 `delta >= TimeSpan.Zero`）或 `SetNow(DateTimeOffset targetTime)`（转换至 `WorldTimeZone` 后要求 `aligned >= _now`）才向前步进；任何企图向过去倒退的调用均立即抛出 `ArgumentOutOfRangeException`。

---

### 4.2 盲盒路由与两阶段匿名意图引擎：`TopicMatcher`、`BlindFactEventBus`、`TwoPhaseIntentBus`

#### 4.2.1 `TopicMatcher`（零分配层级边界匹配）
- `ValidatePattern(string pattern)`：严禁空串、单段无点号词（如 `"health"`）、首尾点号（`".a"` / `"a."`）、连续双点号（`"a..b"`）、中间通配（`"a.*.b"`）及粘连星号（`"health*"`），仅放行 `"*"`、`"<prefix>.*"` 与多段精确主题。
- `IsMatch(string pattern, string topic)`：全程使用 `ReadOnlySpan<char>` 与 `StringComparison.Ordinal` 零堆内存分配切片比较。对于前缀通配 `"kernel.span.*"`，截取带末尾点号的前缀 `"kernel.span."`（`patternSpan[..^1]`）并要求 `topicSpan.StartsWith("kernel.span.") && topicSpan.Length > "kernel.span.".Length`，从根本上杜绝误匹配父级根词 `"kernel.span"` 或同前缀异名主题 `"kernel.spanner.x"`。

#### 4.2.2 `BlindFactEventBus`（双重命中去重与单插件异常沙箱）
- **锁内极速快照 + 复合键去重**：`PublishAsync` 先原子递增 `_publishedCount`，随后在轻量 `lock (_sync)` 内遍历按单调注册序号 `Sequence` 自然升序排列的 `_subscriptions` 列表。当至少命中 2 条订阅时，惰性构建 `HashSet<SubscriberHandlerKey>`（以 `(SubscriberNamespace, Handler)` 为复合相等键）：若同一插件使用同一回调委托同时订阅了 `"social.*"` 主题与 `"late_night"` 标签，且某事件同时命中两者，自动保留最早注册顺位**仅触发 1 次**。
- **锁外故障隔离沙箱**：完全退出 `_sync` 锁后逐个 `await sub.Handler(factEvent, ct)`：
  - 若捕获 `OperationCanceledException` 且 `ct.IsCancellationRequested == true`，正常向上透传取消信号；
  - 若捕获其他任何插件异常（含插件内部伪造的取消异常），立即原子递增 `_isolatedFaultCount` 并在二次保护 `try/catch` 中回调 `_faultObserver(new SubscriberFaultRecord(...))`，**确保单插件崩溃绝不阻断同批次后续订阅者及尾端唤醒仲裁**。

#### 4.2.3 `TwoPhaseIntentBus`（防并发双花 TOCTOU 与锁外广播防重入死锁）

```mermaid
sequenceDiagram
    autonumber
    participant Caller as 发起插件 (travel)
    participant Gate as TwoPhaseIntentBus (_proposalGate)
    participant Eco as 拦截器1 (economy, Order=10)
    participant Goal as 拦截器2 (goals, Order=20)
    participant FBus as BlindFactEventBus

    Caller->>Gate: ProposeIntentAsync("resource.money.spend", {amount: 260m})
    activate Gate
    Note over Gate: WaitAsync 获取 _proposalGate(1,1) 串行锁，杜绝并发双花 TOCTOU
    Gate->>Gate: lock(_sync) 提取匹配拦截器并按 Order -> Namespace -> Sequence 排序
    alt 0 个匹配拦截器 (如精简部署未加载 economy/goals)
        Gate->>Gate: Release() 释放 _proposalGate
        Gate-->>Caller: IntentOutcome(IsApproved=true, IsUnmanagedPassThrough=true) [不广播噪声事件]
    else 存在 >= 1 个匹配拦截器
        Note over Gate,Goal: 阶段 1：全员只读预检投票（收集全部否决理由，严禁改状态）
        Gate->>Eco: ValidateAsync(proposal, ct)
        Eco-->>Gate: IntentVote.Allow()
        Gate->>Goal: ValidateAsync(proposal, ct)
        Goal-->>Gate: IntentVote.Allow() / Veto(...)
        alt 存在至少 1 张 Veto 否决票
            Gate->>Gate: Release() 释放 _proposalGate（阶段 2 零调用，保证零脏写！）
            Gate-->>Caller: IntentOutcome(IsApproved=false, Vetoes=[...], Receipts=[])
        else 全票 Allow 通过
            Note over Gate,Goal: 阶段 2：按相同确定性顺序执行状态扣减并收集非空回执
            Gate->>Eco: CommitAsync(proposal, ct)
            Eco-->>Gate: IntentReceipt(economy, "已扣除 260 元")
            Gate->>Goal: CommitAsync(proposal, ct)
            Goal-->>Gate: IntentReceipt(goals, "已计入出行预算")
            Gate->>Gate: 【关键防死锁】先调用 _proposalGate.Release() 释放门控信号量！
            deactivate Gate
            Gate->>FBus: 锁外 PublishAsync(kernel.intent.committed, Payload={proposal, receipts})
            Note over FBus: 若订阅者在回调内级联发起新 ProposeIntentAsync，可无阻碍获取 _proposalGate！
            Gate-->>Caller: IntentOutcome(IsApproved=true, Receipts=[...])
        end
    end
```

---

### 4.3 持续进程槽引擎：`SpanManager`（双层锁、重入作用域、脉冲守恒与四分类中断）

#### 4.3.1 双层锁分离 + 广播重入串行作用域（彻底消除重入自死锁）
`SpanManager` 需要同时面对两类高危并发场景：① 外部多线程随时高频同步查询 `GetActiveSpan()`；② `SpanManager` 发布 `SpanCompleted` / `SpanInterrupted` / `SpanPulse` 时，下游 `WakeupArbiter` 或业务插件订阅者极可能**在同一异步调用栈内同步回调 `GetActiveSpan()` 甚至异步重入调用 `SuspendForDecisionAsync()` 或 `StartSpanAsync()`**！
为此，`SpanManager` 构建了严密的三重并发防护：
1. **读路径零阻塞快照镜像（`_snapshotLock` + `_activeSnapshots`）**：所有槽位增删与进度刷新均在极轻量内存锁 `_snapshotLock`（锁内纯内存操作，零 `await`）中同步更新 `_activeSlots` 与 `_activeSnapshots` 镜像字典；`GetActiveSpan` 与 `GetAllActiveSpans` 直接读取不可变 `SpanSnapshot` 镜像，完全不等待写路径异步信号量。
2. **写路径顶层串行门控（`_stateGate = SemaphoreSlim(1, 1)`）**：串行化所有外部并发发起的状态机跃迁方法。
3. **同调用链广播重入作用域（`AsyncLocal<ReentrantPublishScope?> _reentrantPublishScope`）**：每当 `PublishSpanEventAsync` 向事件总线广播事件时，自动压入激活态 `ReentrantPublishScope`（内含独立的 `InnerGate = SemaphoreSlim(1, 1)`）。若订阅回调在同一异步上下文内重入调用 `StartSpanAsync` 等写方法，`WaitStateGateAsync` 自动识别活跃作用域并改用 `InnerGate` 串行承接（无需重复争抢已被外层栈帧持有的 `_stateGate`），且每步脉冲循环重入 `_snapshotLock` 时均通过 `IsSlotStillActiveLocked(slot)` 复核槽位是否已被回调中断或挂起，从根源上消灭了异步锁自死锁与状态覆盖竞态。

#### 4.3.2 脉冲守恒定律与尾脉冲补齐算法（`AdvanceSingleActiveSlotAsync`）
为消除十进制小数步长（如 `0.1` 分钟或 `PlannedMinutes = 2.5, PulseIntervalMinutes = 1.0`）在 IEEE-754 双精度浮点累加下的漂移与漏发/多发脉冲问题，`MutableSpanSlot` 维护整数脉冲计数 `EmittedPulseCount` 与已派发脉冲累计时长 `PulsedMinutes`，并计算自适应容差：
$$\varepsilon = \min\big(10^{-9},\ \min(\text{PulseIntervalMinutes}, \text{PlannedMinutes}) \times 10^{-6}\big)$$
单次推进 `deltaMinutes` 分为严格四阶段：
1. **目标进度钳制**：仅推进 `SpanStatus.Active` 槽位（严格跳过 `SuspendedSoft`），计算 `targetElapsed = Min(PlannedMinutes, ElapsedMinutes + deltaMinutes)`；若 `PlannedMinutes - targetElapsed <= ε` 则判定到达终点并精确钳制 `targetElapsed = PlannedMinutes`。
2. **常规周期刻度脉冲派发**：循环计算下一理论刻度点 `nextPulseMark = (EmittedPulseCount + 1) * PulseIntervalMinutes`；只要 `nextPulseMark < PlannedMinutes - ε` 且 `nextPulseMark <= targetElapsed + ε`，即派发 `DeltaMinutes = nextPulseMark - PulsedMinutes` 的 `kernel.span.pulse` 事件并推进 `PulsedMinutes = nextPulseMark`（无累积浮点舍入漂移）。
3. **尾脉冲精确补齐（守恒关键步）**：若本次到达 `PlannedMinutes`，计算残余未脉冲量 `remainingPulseDelta = PlannedMinutes - PulsedMinutes`；若 `remainingPulseDelta > ε`（例如 `2.5 - 2.0 = 0.5`），先行补发最后一段 `DeltaMinutes = remainingPulseDelta` 的尾脉冲并令 `PulsedMinutes = PlannedMinutes`。由此严格证明：
   $$\sum_{i=1}^{K} \Delta t_{\text{pulse}, i} = \text{PulsedMinutes}_{\text{final}} \equiv \text{PlannedMinutes}$$
4. **自然完结收尾唤醒**：复核尾脉冲回调未提前打断该槽位后，从 `_activeSlots` 与 `_activeSnapshots` 移除槽位，置状态为 `SpanStatus.Completed`，派发 `WakeupLevel.SoftWakeup`（`Urgency = CompletionWakeupUrgency`）的 `kernel.span.completed` 事件唤醒认知。

#### 4.3.3 归属权鉴权与四种中断模式行为对比表

| 触发方法 | 产出 `InterruptMode` | 权限与前置条件校验 | 事件载荷与状态机行为 |
| :--- | :---: | :--- | :--- |
| `TerminateGracefullyAsync(callerNs, spanId, exitTag, reason, ct)` | `PluginGraceful` | 强制校验 `callerNs.IsValid` 且 **`matchedSlot.Owner == callerNs`**；跨插件冒名调用立即抛 `UnauthorizedAccessException` 且原槽位毫发无损 | 移除槽位并置 `Interrupted`，在 `SpanLifecycleEventData` 中原样填入插件自定义 `ExitTag`（如 `"sick_leave"`）与 `Reason` 广播 `kernel.span.interrupted`。 |
| `InterruptAbruptlyAsync(mutexGroup, reason, causationId, ct)` | `LlmAbrupt` | 供内核常驻保底工具 `kernel__interrupt_span` 调用；目标槽为空时幂等返回 `null` | 移除目标互斥槽进程，以 `InterruptMode.LlmAbrupt` 广播 `kernel.span.interrupted`。 |
| `StartSpanAsync(request, causationId, ct)` *(同互斥组冲突时)* | `MutexSuperseded` | 发现目标 `MutexGroup` 已存在 `Active` 或 `SuspendedSoft` 旧进程时自动触发 | **先终结旧槽并同步广播 `kernel.span.interrupted`（记录 `SupersededBy = "{newOwner}.{newType}"`），再创建新槽并广播 `kernel.span.started`**，确保因果时序绝对严密且永不卡死。 |
| `PreemptHardAsync(hardEvent, targetMutexGroup, ct)` | `HardPreempt` | `targetMutexGroup == null` 时按创建序号摘除全场所有活跃/挂起槽位；否则摘除指定槽位 | 批量置为 `Interrupted` 并按序广播 `kernel.span.interrupted`（`CausationId = hardEvent.EventId`），返回全部被抢占快照列表。 |

---

### 4.4 紧迫度校准、施密特防抖、唤醒仲裁与单飞合并邮箱（`Events.Gatekeeping`）

#### 4.4.1 `UrgencyCalibrator` 与 `SchmittUrgencyMonitor` 抗抖动算法
1. **五档封顶与注意力分类（`UrgencyCalibrator`）**：
   校验 `sample.Source.OwnsTopic(sample.MetricKey)` 通过后，从 `ConcurrentDictionary<NamespaceId, double>` 无锁读取命名空间动态权重 $W_{\text{ns}}$（默认 `1.0`，支持运行时 `SetNamespaceWeight` 热调参），按公式计算有效紧迫度：
   $$U_{\text{eff}} = \operatorname{Clamp}\Big(\min\big(\operatorname{Clamp}(U_{\text{raw}}, 0.0, 1.0) \times W_{\text{ns}},\ \operatorname{GetTierCap}(\text{tier})\big),\ 0.0, 1.0\Big)$$
   并按阈值 `0.30` 与 `0.70` 归入 `SilentSteadyState`、`AmbientBackground` 或 `FocalSomatic`。
2. **三档施密特回差退档与分级冷却算法（`SchmittUrgencyMonitor`）**：
   默认配置三档升序规则：`Notice (0.65, 25m)`、`Urgent (0.80, 10m)`、`Critical (0.92, 3m)`，回差裕度 `HysteresisMargin = 0.05`：
   - **上升沿立即触发**：若当前 $U_{\text{eff}}$ 达到的档位索引 `crossedBand > state.ActiveBandIndex`，无视低档位剩余冷却，立即晋升 `ActiveBandIndex = crossedBand`、刷新 `LastAlertSimTime = now` 并发出 `kernel.urgency.crossed`（`SoftWakeup`）；
   - **施密特回差保持与逐级退档**：当未向上跨带且 `ActiveBandIndex >= 0` 时，执行循环退档检查：
     ```csharp
     while (state.ActiveBandIndex >= 0 &&
            effective < (_bands[state.ActiveBandIndex].Threshold - HysteresisMargin) - 1e-9)
     {
         state.ActiveBandIndex--;
     }
     ```
     例如指标跨越 `0.65` 激活第 0 档后，即便下一分钟回落至 `0.62`（仍处于 `[0.60, 0.65)` 回差保持区内），档位依然锁存在 `0` 档不复位，后续回升至 `0.66` 也不会重复触发上升沿告警；唯有真正缓解跌破 `0.60`（如 `0.59`）才退回 `-1` 并清空冷却计时；
   - **高水位冷却重提醒**：若持续停留在激活档位且 `(now - LastAlertSimTime).TotalMinutes >= CooldownMinutes - 1e-9`，刷新告警时刻并再次派发提醒。

#### 4.4.2 `WakeupArbiter` 与 `CognitiveInbox` 单飞防抖及挂起自动恢复时序

```mermaid
sequenceDiagram
    autonumber
    participant Bus as BlindFactEventBus
    participant Arb as WakeupArbiter
    participant Span as SpanManager
    participant Inbox as CognitiveInbox (_singleFlightGate)
    participant Lease as CognitiveTurnLease
    participant Engine as 上层认知循环 (LLM)

    Bus->>Arb: EvaluateAndRouteAsync(candidateEvent)
    alt WakeupLevel == None
        Arb-->>Bus: WakeupRoutingDecision(Ignored)
    else WakeupLevel == HardPreempt (如急性昏迷)
        Arb->>Span: PreemptHardAsync(evt, targetMutexGroup: null) [先斩后奏强断全部活跃进程]
        Arb->>Inbox: EnqueueApprovedWakeup(evt, bypassDebounce: true) [发 _bypassSignal 立即截断防抖!]
        Arb-->>Bus: WakeupRoutingDecision(PreemptedHard, firstSpanId)
    else WakeupLevel == SoftWakeup
        Arb->>Span: GetActiveSpan("primary")
        alt 存在主槽进程 且 Urgency + 1e-9 < WakeupBarrier
            opt IsVisibleToAi == true
                Arb->>Inbox: AddDeferredNotice(evt, primary.SpanId)
            end
            Arb-->>Bus: WakeupRoutingDecision(DeferredByBarrier, primary.SpanId)
        else 主槽空闲 或 Urgency 越过唤醒屏障
            opt 主槽进程处于 SpanStatus.Active
                Arb->>Span: SuspendForDecisionAsync("primary", evt) [冻结为 SuspendedSoft]
            end
            Arb->>Inbox: EnqueueApprovedWakeup(evt, bypassDebounce: false)
            Arb-->>Bus: WakeupRoutingDecision(EnqueuedSoftWakeup, primary?.SpanId)
        end
    end

    Engine->>Inbox: AcquireNextTurnAsync(ct)
    activate Inbox
    Note over Inbox: 1. 获取 _singleFlightGate(1,1) 单飞锁<br/>2. 等待滑动窗口 Min(DebounceWindow - ElapsedLast, MaxBatchWait - ElapsedFirst) 或 _bypassSignal<br/>3. 锁内原子排空 _pendingWakeups 与 _deferredNotices，标记 IsTurnInFlight = true
    Inbox-->>Engine: 移交独占租约 ICognitiveTurnLease(WakeupBatch)
    alt 正常完成路径：调用 lease.CompleteTurnAsync(report, ct)
        Engine->>Lease: CompleteTurnAsync(report, ct)
        Lease->>Span: ResumeRemainingSuspendedSpansAsync() [自动恢复所有仍处 SuspendedSoft 的进程为 Active!]
        Lease->>Bus: PublishAsync(kernel.turn.completed, Payload["turn_report"] = report)
        Lease->>Inbox: finally -> EndTurnAndReleaseGate() 释放单飞锁
    else 异常崩溃/超时路径：未调 CompleteTurnAsync 直接进入 await using 的 DisposeAsync()
        Engine->>Lease: DisposeAsync()
        Lease->>Span: SafeFallbackResumeSuspendedSpansAsync() [吞异常尽力恢复所有挂起进程防永久冻结!]
        Lease->>Inbox: finally -> EndTurnAndReleaseGate() 归还单飞锁防系统永久死锁!
    end
    deactivate Inbox
```

---

### 4.5 世界时间推进驱动器与纯化组合根门面：`WorldTickDriver` & `EventKernelSubsystem`

v2.2 重构将运行期时间推进编排与静态组件装配彻底解耦，形成清晰的 Layer 2D / Layer 3 职责边界：

1. **独立世界时间推进驱动器（Layer 2D：`Avls.Kernel.Events.Ticking` -> `IWorldTickDriver` / `WorldTickDriver`）**：
   - **最小依赖与只读遥测**：仅注入 `(ISimulationClock, IFactEventBus, ISpanManager)`，对外暴露只读累计指标 `CompletedTickCount`、`TotalAdvancedSimMinutes` 以及核心异步原语 `TickWorldAsync(double deltaMinutes = 1.0, CancellationToken ct = default)`，并实现 `IDisposable`。
   - **并发单步串行门控**：内置 `SemaphoreSlim(1, 1)` 单步推进串行锁，防止多线程并发调用 `TickWorldAsync` 时发生跳帧、时钟与脉冲步长交错乱序。
   - **严格因果推进顺序**：
     1. 若时钟为 `ManualSimulationClock` 则先对齐推进时钟；
     2. 向 `FactBus` 广播静默 `KernelTopics.WorldTick`（`WakeupLevel.None`，载荷键引用 Layer 1 常量 `KernelTopics.WorldTickDeltaMinutesPayloadKey = "delta_minutes"`，`WorldTickDriver.DeltaMinutesPayloadKey` 同步引用该常量），驱动各业务插件执行后台纯算术状态演化；
     3. 调用 `await Spans.AdvanceTimeAsync(deltaMinutes, ct)`，推进所有处于 `SpanStatus.Active` 的持续进程派发周期脉冲，并在到点时触发 `kernel.span.completed` 软唤醒。
2. **纯化后的顶层组合根门面（Layer 3：`EventKernelSubsystem`）**：
   - **收敛构造入口**：仅保留 **1 个公开全显式接口化 9 参 DI 构造函数**（`WakeupArbiter` 参数与公开只读属性同步升级为接口 `IWakeupArbiter`）以及 **1 个私有委托构造函数**（仅供内部工厂注入 `recordedFaults` 队列），彻底消除半自动装配歧义。
   - **单一真值工厂装配（`AssembleCore`）**：静态工厂收敛为 `CreateDefault(ISimulationClock? clock = null, EventKernelOptions? options = null)` 与 `CreateWithBusFactories(clock, factBusFactory, intentBusFactory, EventKernelOptions? options = null)`，两者均通过 `options.Validate()` 校验并委派至内部单一真值装配函数 `AssembleCore(...)`；外部统一通过只读属性 `WorldTicker`（`IWorldTickDriver`）推进世界时间，通过 `GetRecordedFaults()` 查询故障审计快照。
   - **逆序生命周期销毁（`Dispose`）**：严格按依赖逆序释放托管资源：`WorldTicker -> CognitiveInbox -> SpanManager -> IntentBus -> FactBus`。

---

## 第 5 章：完整实战接入指南与单元测试验收矩阵

### 5.1 实战示例一：上班途中高烧请病假优雅早退 vs 急性昏迷硬抢占差异化结算

以下代码片段与 `Avls.Kernel` 真实公开 API 100% 精确对齐，可直接编译运行：

```csharp
using Avls.Kernel.Common;
using Avls.Kernel.Events;
using Avls.Kernel.Events.Contracts;

// 1. 使用可控东八区时钟与确定性零防抖预设组装事件微内核门面
var clock = new ManualSimulationClock(new DateTimeOffset(2026, 11, 30, 9, 0, 0, TimeSpan.FromHours(8)));
using var kernel = EventKernelSubsystem.CreateDefault(clock, EventKernelOptions.DeterministicTest);

var economyNs = NamespaceId.CreateForPlugin("economy");
var healthNs  = NamespaceId.CreateForPlugin("health");

// 2. 经济插件订阅 kernel.span.* 生命周期事件，按完成或 4 种不同中断模式差异化结算薪资与全勤奖
decimal walletBalance = 0m;
decimal attendanceBonus = 200m;

using var economySub = kernel.FactBus.SubscribeTopic(economyNs, "kernel.span.*", (evt, _) =>
{
    if (evt.Topic is not (KernelTopics.SpanCompleted or KernelTopics.SpanInterrupted))
        return ValueTask.CompletedTask;

    var detail = (SpanLifecycleEventData)evt.Payload[SpanDefaults.LifecycleDetailPayloadKey]!;
    if (detail.Span.Owner != economyNs || detail.Span.SpanType != "office_work")
        return ValueTask.CompletedTask;

    decimal earnedWage = (decimal)detail.Span.ElapsedMinutes * 1.0m; // 每分钟工时费 1 元
    if (evt.Topic == KernelTopics.SpanCompleted)
    {
        walletBalance += earnedWage + attendanceBonus;
    }
    else
    {
        walletBalance += earnedWage;
        // 合规请病假 (PluginGraceful + "sick_leave") 与突发昏迷不可抗力 (HardPreempt) 免扣全勤奖；擅自离岗扣光全勤奖
        bool exemptPenalty = (detail.InterruptMode == InterruptMode.PluginGraceful && detail.ExitTag == "sick_leave")
                             || detail.InterruptMode == InterruptMode.HardPreempt;
        if (!exemptPenalty)
            attendanceBonus = 0m;
    }
    return ValueTask.CompletedTask;
});

// --- 分支演示 1：软中断高烧 39.2°C -> 请病假优雅早退 -> 交接医院就诊 ---
var workSpan = await kernel.Spans.StartSpanAsync(new SpanStartRequest
{
    Owner = economyNs,
    SpanType = "office_work",
    DisplayTitle = "在工位写代码上班",
    PlannedMinutes = 240.0,
    WakeupBarrier = 0.60
});

await kernel.WorldTicker.TickWorldAsync(95.0); // 经独立 WorldTickDriver 自动拨快手动时钟 95 分钟、广播 WorldTick 并推进活跃 Span

// 健康插件抛出高烧软唤醒事件 (0.86 >= 0.60)，内核自动将 office_work 冻结为 SuspendedSoft 并入箱
var feverEvent = new FactEvent(
    source: healthNs,
    topic: "health.high_fever",
    simTime: clock.Now,
    wakeupLevel: WakeupLevel.SoftWakeup,
    urgency: 0.86,
    isVisibleToAi: true,
    aiSummary: "突发高烧 39.2°C，浑身发冷头晕");
await kernel.FactBus.PublishAsync(feverEvent);

await using (var lease = await kernel.Inbox.AcquireNextTurnAsync())
{
    // LLM 先调用经济插件请病假工具（校验 economyNs == workSpan.Owner 通过，触发 PluginGraceful）
    await kernel.Spans.TerminateGracefullyAsync(
        callerNamespace: economyNs,
        spanId: workSpan.SpanId,
        exitTag: "sick_leave",
        reason: "突发高烧 39.2°C 向主管请病假就医");

    // 紧接着启动医院门诊持续进程接管 primary 槽位
    await kernel.Spans.StartSpanAsync(new SpanStartRequest
    {
        Owner = healthNs,
        SpanType = "hospital_clinic",
        DisplayTitle = "在医院发热门诊输液",
        PlannedMinutes = 120.0
    });

    await lease.CompleteTurnAsync(new CognitiveTurnReport(
        TurnId: lease.Batch.BatchId,
        InnerMonologue: "已经跟主管请好病假了，先去医院把烧退下来。",
        MoodTag: "虚弱但安心",
        ExecutedActions: ["economy__apply_sick_leave", "health__visit_hospital"],
        TriggerEventIds: [feverEvent.EventId]));
}
// 此时 walletBalance == 95m，attendanceBonus == 200m（免罚），当前活跃 Span 为 "hospital_clinic"！
```

---

### 5.2 实战示例二：旅游插件匿名发起买票扣款经经济与目标插件联合两阶段审批

以下示例演示 `travel` 插件在**完全不引用、不感知 `economy` 与 `goals` 插件**的前提下，通过 `IIntentHookBus` 完成余额核验、月度预算锁拦截与原子扣款：

```csharp
using Avls.Kernel.Common;
using Avls.Kernel.Events;
using Avls.Kernel.Events.Contracts;

var clock = new ManualSimulationClock(new DateTimeOffset(2026, 11, 30, 14, 0, 0, TimeSpan.FromHours(8)));
using var kernel = EventKernelSubsystem.CreateDefault(clock, EventKernelOptions.DeterministicTest);

var travelNs  = NamespaceId.CreateForPlugin("travel");
var economyNs = NamespaceId.CreateForPlugin("economy");
var goalsNs   = NamespaceId.CreateForPlugin("goals");

decimal cashBalance = 500m;
decimal monthlyTravelBudgetLimit = 300m;

// 1. 经济插件注册余额拦截器 (Order = 10，优先检查账户余额)
using var ecoReg = kernel.IntentBus.RegisterInterceptor(new WalletSpendInterceptor(
    economyNs,
    getBalance: () => cashBalance,
    deduct: amount => cashBalance -= amount));

// 2. 人生目标插件注册预算防剁手拦截器 (Order = 20，二次核验单笔旅行预算上限)
using var goalReg = kernel.IntentBus.RegisterInterceptor(new TravelBudgetInterceptor(
    goalsNs,
    maxAllowed: monthlyTravelBudgetLimit));

// 3. 旅游插件匿名发起一笔 420 元头等舱车票消费提案 -> 被 goals 插件一票否决，cashBalance 保持 500 元零脏写！
var expensiveProposal = new IntentProposal(
    source: travelNs,
    intentTopic: "resource.money.spend",
    simTime: clock.Now,
    parameters: new Dictionary<string, object?> { ["amount"] = 420m, ["category"] = "travel", ["memo"] = "商务座高铁票" });

IntentOutcome rejected = await kernel.IntentBus.ProposeIntentAsync(expensiveProposal);
// rejected.IsApproved == false, rejected.Vetoes[0].ReasonCode == "BUDGET_EXCEEDED", cashBalance == 500m

// 4. 旅游插件改签发起 260 元二等座提案 -> 两拦截器全票 Allow 并按 Order 依次 Commit 扣款，自动广播 kernel.intent.committed！
var normalProposal = new IntentProposal(
    source: travelNs,
    intentTopic: "resource.money.spend",
    simTime: clock.Now,
    parameters: new Dictionary<string, object?> { ["amount"] = 260m, ["category"] = "travel", ["memo"] = "二等座高铁票" });

IntentOutcome approved = await kernel.IntentBus.ProposeIntentAsync(normalProposal);
// approved.IsApproved == true, approved.Receipts.Count == 2, cashBalance == 240m

public sealed class WalletSpendInterceptor(
    NamespaceId ns, Func<decimal> getBalance, Action<decimal> deduct) : IIntentInterceptor
{
    public NamespaceId InterceptorNamespace => ns;
    public string TopicPattern => "resource.money.*";
    public int Order => 10;

    public ValueTask<IntentVote> ValidateAsync(IntentProposal proposal, CancellationToken ct = default)
    {
        var amount = Convert.ToDecimal(proposal.Parameters["amount"]);
        return ValueTask.FromResult(getBalance() >= amount
            ? IntentVote.Allow("活期余额充足")
            : IntentVote.Veto("INSUFFICIENT_FUNDS", $"账户余额仅剩 {getBalance():F2} 元，不足支付 {amount:F2} 元"));
    }

    public ValueTask<IntentReceipt?> CommitAsync(IntentProposal proposal, CancellationToken ct = default)
    {
        var amount = Convert.ToDecimal(proposal.Parameters["amount"]);
        deduct(amount);
        return ValueTask.FromResult<IntentReceipt?>(
            new IntentReceipt(ns, $"已扣款 {amount:F2} 元，剩余余额 {getBalance():F2} 元"));
    }
}

public sealed class TravelBudgetInterceptor(NamespaceId ns, decimal maxAllowed) : IIntentInterceptor
{
    public NamespaceId InterceptorNamespace => ns;
    public string TopicPattern => "resource.money.spend";
    public int Order => 20;

    public ValueTask<IntentVote> ValidateAsync(IntentProposal proposal, CancellationToken ct = default)
    {
        var amount = Convert.ToDecimal(proposal.Parameters["amount"]);
        var isTravel = Equals(proposal.Parameters.GetValueOrDefault("category"), "travel");
        if (isTravel && amount > maxAllowed)
            return ValueTask.FromResult(IntentVote.Veto("BUDGET_EXCEEDED", $"单笔旅行预算上限为 {maxAllowed:F0} 元，需预留月底房租"));
        return ValueTask.FromResult(IntentVote.Allow());
    }

    public ValueTask<IntentReceipt?> CommitAsync(IntentProposal proposal, CancellationToken ct = default) =>
        ValueTask.FromResult<IntentReceipt?>(new IntentReceipt(ns, "已通过旅行预算核销"));
}
```

---

### 5.3 纯枢纽语义失明自检清单与单元测试全路径验收矩阵

#### 微内核纯洁性自检核对单
- [x] **零业务词汇耦合**：`src/Avls.Kernel` 全量 24 个源码文件中不包含任何针对具体生活插件（如 `"economy"`、`"health"`、`"sleep"`）的条件分支硬编码；
- [x] **零墙钟直接调用**：全仓内核与测试代码零调用 `DateTime.Now`，统一注入 `ISimulationClock`；
- [x] **零可变共享载荷**：所有事件 `Payload`、`IntentProposal.Parameters`、`SpanSnapshot.OpaqueContext` 与 `SemanticTags` 均在构造期转为 `FrozenDictionary` / `FrozenSet`；
- [x] **零持锁外部回调**：`BlindFactEventBus`、`TwoPhaseIntentBus`、`SpanManager`、`SchmittUrgencyMonitor`、`CognitiveInbox`、`WorldTickDriver` 均严格确保不在同步 `lock` 块内执行外部插件委托或异步等待。

#### `tests/Avls.Kernel.Tests` 单元测试全路径覆盖矩阵（6 大测试集 · 26 个独立测试方法 · 34 个执行测试点）

| 测试类文件 | 测试用例方法名 | 核心验证断言与边界不变式 |
| :--- | :--- | :--- |
| **`ContractsAndClockTests.cs`** | `NamespaceId_ShouldEnforceFormatAndProtectKernelReservedName` | 命名空间正则合法性、`OwnsTopic` 边界及严禁业务插件冒用 `"kernel"` 保留字。 |
| | `SimulationClocks_ShouldAnchorToAsiaShanghaiAndMaintainMonotonicity` | UTC 输入自动对齐东八区 `+08:00`、禁止负向倒流、`SetScale` 倍速切换单调不跳变。 |
| | `FactEvent_ShouldRejectSpoofedTopicAndFreezePayloadImmutably` | 跨命名空间伪造主题当场抛异常、`Urgency` 自动钳制 `[0,1]`、外部修改原字典不影响冻结载荷。 |
| **`RoutingAndIntentBusTests.cs`** | `TopicMatcher_ExactPrefixAndGlobalWildcard_ShouldMatchAccurately` | 精确、全局 `*` 及点号边界前缀 `"kernel.span.*"`（拒绝 `"kernel.span"` 与 `"kernel.spanner.x"`）。 |
| | `TopicMatcher_InvalidPatterns_ShouldThrowArgumentException` | `[Theory]` 9 组非法模式（空串、`a.*.b`、`health*`、`*.health`、单段词、首尾点、双点）全拦截。 |
| | `BlindFactEventBus_TopicAndTagDeduplicationAndIdempotentUnsubscribe_ShouldDeliverCleanly` | 同一 `(Namespace, Handler)` 同时命中主题与标签严格仅触发 1 次，且重复 `Dispose` 退订幂等安全。 |
| | `BlindFactEventBus_WhenSingleSubscriberThrows_ShouldIsolateFaultAndStillNotifyOthersAndWakeupSink` | 单插件抛错被沙箱捕获记入 `SubscriberFaultRecord`，不阻断前后正常订阅插件及 `wakeupSink`。 |
| | `TwoPhaseIntentBus_WhenNoInterceptorMatches_ShouldPassThroughUnmanaged` | 零匹配拦截器时 `IsApproved=true, IsUnmanagedPassThrough=true` 免检放行且不产生广播噪声。 |
| | `TwoPhaseIntentBus_WhenSecondInterceptorVetoes_ShouldPreserveZeroDirtyWritesInFirstInterceptor` | 逆序注册仍按 `Order` 升序校验；后序拦截器否决时前序拦截器 `CommitAsync` 调用严格为 0（零脏写）。 |
| | `TwoPhaseIntentBus_WhenAllInterceptorsApprove_ShouldCommitInOrderAndBroadcastCommittedFact` | 全票通过后按 `Order` 有序提交收集回执，并在锁外自动广播携带 `proposal` 与 `receipts` 的留痕事件。 |
| **`SpanLifecycleAndInterruptTests.cs`** | `AdvanceTimeAsync_WithFractionalPlannedDuration_ShouldConservePulseSumAndComplete` | `Planned=2.5, Interval=1.0` 产出脉冲序列 `[1.0, 1.0, 0.5]`，总和精确守恒为 `2.5` 并触发完成唤醒。 |
| | `SuspendAndResume_ShouldFreezeElapsedTimeWhileSuspendedAndContinueAccuratelyAfterResume` | `SuspendedSoft` 期间推进时钟 `ElapsedMinutes` 严格冻结为零增长，恢复后无缝接续残余进度完结。 |
| | `TerminateGracefullyAsync_ShouldEnforceNamespaceOwnershipAndEmitPluginGracefulWithExitTag` | 跨插件越权调用抛 `UnauthorizedAccessException` 且不伤原槽位；所属插件调用携带 `ExitTag` 优雅终结。 |
| | `InterruptModes_MutexSupersededAbruptAndHardPreempt_ShouldClassifyAllCausesAccurately` | 互斥槽自动顶替（先发中断再发启动）、保底强退与多互斥组全场硬抢占的精确因果顺序与元数据校验。 |
| | `LifecycleCallbacks_ReenteringStartSpanAndQueryingState_ShouldNotDeadlock` | 在 `SpanCompleted` 与 `SpanInterrupted` 回调内直接同步读快照并重入调用 `StartSpanAsync` 零死锁。 |
| **`GatekeepingAndInboxTests.cs`** | `UrgencyCalibrator_ShouldEnforceMaslowTierCapsCustomWeightsAndAttentionBands` | 娱乐插件虚报 `0.99` 被硬封顶于 `0.45`，动态权重更新生效，三级注意力频带切分精确。 |
| | `SchmittUrgencyMonitor_ShouldTriggerOnRisingCrossingsEnforceCooldownAndApplyHysteresis` | 三档上升沿连续触发、冷却期内静默抑制、超时重提醒及 `0.05` 回差死区防震荡退档复位。 |
| | `WakeupArbiterAndCognitiveInbox_ShouldDeferBelowBarrierAndCoalesceBatchWhenWoken` | 高屏障睡眠期间低优通知静默积压至 `DeferredNotices`，清晨越障唤醒时一次性合并封帧排空。 |
| | `CognitiveInbox_SingleFlightMutexAndFaultyLeaseDispose_ShouldSerializeTurnsAndAutoRecoverSuspendedSpan` | 单飞锁严格阻塞并发第 2 回合；第 1 回合异常 `DisposeAsync` 自动恢复挂起进程并安全交棒第 2 回合。 |
| **`EndToEndEventSystemScenarioTests.cs`** | `ScenarioA_SoftInterruptWithSickLeaveToolAndHospitalHandover_ShouldSettleWithoutPenalty` | 高烧软中断冻结上班 -> 请病假优雅早退免扣全勤奖 -> 无缝交接医院门诊持续进程。 |
| | `ScenarioB_SoftInterruptDirectlyStartingHospitalWithoutLeave_ShouldAutoSupersedeMutexSafely` | 高烧后未请假直接启动就医 -> 内核自动 `MutexSuperseded` 顶替清理旧进程并按早退扣考勤奖。 |
| | `ScenarioC_UrgentWeChatInstantReply_ShouldAutoResumeWorkAndBroadcastTurnCompletedToMemory` | 上班途中回高优微信仅调瞬时工具 -> `CompleteTurnAsync` 自动恢复上班跑满全程 + 记忆插件沉淀独白。 |
| | `ScenarioD_AcuteComaHardPreempt_ShouldForceInterruptWorkBeforeBypassingDebounceToWakeCognition` | 20s 长防抖配置下突发急性昏迷 -> 内核先强断上班完成被动结算，再旁路防抖零等待立即唤醒认知。 |
| **`WorldTickDriverAndSubsystemTests.cs`** | `WorldTickDriver_ShouldAdvanceClockEmitWorldTickAndAdvanceSpansInStrictCausalOrder` | 验证 `WorldTickDriver` 先对齐手动时钟、再广播带标准步长键的 `WorldTick`、最后推进 `Span` 的严格三步因果顺序与越界拦截。 |
| | `WorldTickDriver_ConcurrentTicks_ShouldSerializeSafelyWithoutRaceConditions` | 验证内置 `SemaphoreSlim(1, 1)` 单步推进串行锁在 20 线程并发跳帧下零乱序、零丢步长。 |
| | `EventKernelSubsystem_ConvergedFactoriesAndDispose_ShouldWireLoopAndReleaseCleanly` | 验证 `EventKernelOptions.DeterministicTest`、`CreateDefault`、`CreateWithBusFactories` 单一真值装配与级联逆序销毁。 |

> *注：6 个测试文件总计包含 **26 个独立测试方法（34 个执行测试点）**（其中 `TopicMatcher_InvalidPatterns` 含 9 组内联数据），全部采用确定性时钟在毫秒级完成验证。*

---

## 附录：版本演进记录

| 日期 | 版本 | 变更摘要 | 影响范围 |
| :---: | :---: | :--- | :--- |
| 2026-12-02 | **v2.2** | 完成 Layer 2D / Layer 3 重构同步：剥离独立世界时间推进驱动器 `IWorldTickDriver` / `WorldTickDriver`（内置 `SemaphoreSlim(1, 1)` 单步串行门控与 `IDisposable`）；`KernelTopics.WorldTickDeltaMinutesPayloadKey` 下沉至 Layer 1 `FactEvent.cs`；`EventKernelOptions` 直接聚合 `Inbox` / `Monitor` 并提供 `DeterministicTest` / `WithDebounce` / `Validate()`；`EventKernelSubsystem` 收敛为 1 个公开 9 参 DI 构造（`WakeupArbiter` 接口化为 `IWakeupArbiter`）+ 唯一 `CreateDefault` / `CreateWithBusFactories`（共享 `AssembleCore`）、暴露 `WorldTicker` 与逆序 `Dispose()`；新增 `WorldTickDriverAndSubsystemTests.cs`（全套扩展至 6 个测试文件、26 个测试方法、34 个执行测试点）。 | `Avls.Kernel.Events.*`, `Avls.Kernel.Tests` |
| 2026-11-30 | **v2.1** | 完成 M1 事件系统全量 22 个源码文件与 5 个确定性测试套件落地；补全主控+子Agent切分记录、全量类型字段不变式字典、双层锁与重入作用域防死锁分析、脉冲守恒证明、租约异常释放自动恢复闭环及双跨插件实战示例。 | `Avls.Kernel.Common`, `Avls.Kernel.Events.*`, `Avls.Kernel.Tests` |
| 2026-11-30 | v2.0 | 建立 C# / .NET 9 四层事件系统开发文档初始骨架。 | `docs/dev/event_system_dev_doc.md` |
