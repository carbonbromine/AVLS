# AVLS — AI Virtual Life System（单 AI 1:1 深度虚拟人生模拟系统）

> **GitHub 仓库**：<https://github.com/carbonbromine/AVLS>  
> **技术栈基线**：`C# 13 / .NET 9 (net9.0)` · `SQLite WAL` · `Microsoft.ML.Tokenizers` · `Microsoft.Extensions.AI` · `AssemblyLoadContext`  
> **架构定位**：面向单 AI 深度模拟与 1:1 真实时间流速的 **极简纯枢纽微内核（Pure Hub Microkernel） + 唯一命名空间高自由插件架构**  
> **开源协议**：[MIT License](./LICENSE)

> **M1 V2 正在重构**：请先看 [当前状态](./docs/dev/m1_v2_status.md) 与 [架构契约](./docs/dev/m1_v2_contract.md)。下文旧内核架构、目录和里程碑保留为历史参考。

---

## 1. 项目愿景与核心架构定位

**AI Virtual Life System (AVLS)** 致力于构建一个让**单个 AI 个体在与现实同步的 1:1 物理时间流速（默认绑定东八区 `Asia/Shanghai`）下真实生活、自主抉择并长期演化**的深度虚拟人生系统。

区别于传统回合制文字 RPG 或多智能体浅层沙盒，AVLS 在架构层确立了两大核心支点：

1. **体验层：1:1 真实昼夜流转 + 主观内感受（Interoception）驱动**
   - **后台高频纯算术脉冲，前台低频事件认知**：AI 上班 4 小时、睡眠 7.5 小时或乘坐高铁 2 小时期间，后台每分钟通过亚毫秒级 C# 状态机静默完成生理代谢与进程推进（**零大模型 Token 消耗**）；仅当感知紧迫度跨越施密特水位带、持续进程自然完成或外部突发事件越过屏障时，才经防抖合并唤醒远端大模型产出第一人称**内心独白（Inner Monologue）**与行动决策。
   - **去面板化的类人自主性**：优先向 AI 呈现经过 Maslow 五级需求校准的主观体感描述（如*“胃里空落落地发酸”*、*“高烧令你头重脚轻”*）而非冰冷的属性数值，让 AI 自然涌现“为了把代码收尾再忍 15 分钟饥饿”或“睡前管不住手多刷一会儿短视频”的鲜活人格。
   - **楚门的世界式无扰观测**：内置只读 HTTP SSE 实时流，人类观察者可随时静默观看 AI 当前的活动进度、主观体感与内心独白，绝不干扰其独立生活轨迹。

2. **工程层：极简纯枢纽微内核（Pure Hub Microkernel） + 唯一命名空间对等插件生态**
   - 严格贯彻 **“机制与策略彻底分离（Mechanism, Not Policy）”**：`Avls.Kernel` 对具体生活词汇保持 **100% 业务语义失明（Semantic Blindness）**——不仅零硬编码“金钱、饱腹、生病、车票、微信”，连**记忆与反思（`memory`）、日程闹钟（`schedule`）、人生目标（`goals`）**也全部剥离为无特权的标准对等插件。新增任何生活玩法或替换整套记忆检索引擎，微内核源码与 4 张抽象 SQLite 表 **0 行改动**。

---

## 2. 核心架构亮点

```mermaid
flowchart LR
    subgraph Plugins["全对等可插拔插件生态 (唯一 NamespaceId · 零跨插件编译引用)"]
        direction TB
        MIND["心智插件群<br/>memory · schedule · goals"]
        LIFE["生活插件群<br/>health · economy · life · im · media · travel ..."]
    end

    subgraph Kernel["Avls.Kernel 极简纯枢纽微内核 (.NET 9 · 100% 业务语义失明)"]
        direction TB
        K1["东八区双时钟 ISimulationClock<br/>(1:1 常态 / 倍速压测 / 停机三级自愈)"]
        K2["盲盒事实广播 IFactEventBus<br/>+ 两阶段匿名意图钩子 IIntentHookBus"]
        K3["持续进程槽 ISpanManager<br/>(软中断冻结裁决 / 优雅早退 / 互斥顶替 / 硬抢占)"]
        K4["Maslow 紧迫度校准 + 施密特防抖监测<br/>+ 单飞防抖合并邮箱 ICognitiveInbox"]
        K5["受 Token 配额管控的四端口锁定 Prompt 骨架<br/>+ 4 张纯抽象 SQLite WAL 命名空间写隔离存储"]
    end

    MIND <-->|强类型不可变冻结契约| Kernel
    LIFE <-->|强类型不可变冻结契约| Kernel
```

- **盲盒事实广播（`IFactEventBus`） + 两阶段匿名意图钩子（`IIntentHookBus`）**：
  - `FactEvent` 在构造期强制校验 `NamespaceId.OwnsTopic` 防跨命名空间冒名，并将 `Payload` 深拷贝固化为 `FrozenDictionary<string, object?>`；`BlindFactEventBus` 支持主题通配与抽象语义标签订阅、跨维度双重命中去重及**单插件异常隔离沙箱**（单插件抛错绝不阻断其他插件或炸毁内核）。
  - `TwoPhaseIntentBus` 支持跨插件零点名联合审批（如 `travel` 插件发起 `"resource.money.spend"`，由 `economy` 余额拦截器与 `goals` 预算锁拦截器按 `Validate -> Commit` 两阶段原子审批；任一否决实现**零脏写回退**，未挂载拦截器时自动 `IsUnmanagedPassThrough` 免检直通）。
- **持续进程槽（`ISpanManager`）与软硬双轨四分类中断状态机**：
  - 弥合“LLM 瞬时函数调用”与“1:1 真实时间跨小时活动”的核心鸿沟，严格满足**脉冲守恒定律**（$\sum \Delta t_{\text{pulse}} = \text{PlannedMinutes}$）。
  - 原生支持软中断挂起待裁决（`SuspendedSoft`）与四种细分中断结算模式：`PluginGraceful`（所属插件专属工具鉴权优雅早退，如请病假）、`LlmAbrupt`（内核保底 `kernel__interrupt_span`）、`MutexSuperseded`（同互斥槽启动新进程自动先行顶替防卡死）与 `HardPreempt`（不可抗力如急性昏迷先强断进程再旁路防抖立即唤醒）。
- **Maslow 紧迫度防通胀校准与施密特防抖单飞邮箱（`ICognitiveInbox`）**：
  - `UrgencyCalibrator` 按 `Critical (1.00) / Survival (0.95) / Obligation (0.85) / Affective (0.65) / Leisure (0.45)` 五档硬封顶，杜绝娱乐插件虚报紧迫度抢占生存需求；`SchmittUrgencyMonitor` 引入三档水位线（`0.65 / 0.80 / 0.92`）、分级冷却期与 `0.05` 施密特回差裕量，根治临界点每分钟反复唤醒风暴。
  - `CognitiveInbox` 提供滑动防抖封帧、低优通知待阅积压（`DeferredNotice`）与全局 **Single-Flight 单飞认知租约（`ICognitiveTurnLease`）**；回合结束（`CompleteTurnAsync`）或异常释放（`DisposeAsync`）时**自动检测并恢复仍处于 `SuspendedSoft` 的进程槽**，实现“上班途中顺手回条消息不断工时”的防呆闭环。
- **受 Token 配额管控的四端口 Prompt 骨架与 Linux 自包含部署**：
  - 锁死面向大模型 Prefix KV Cache 优化的六段式 Prompt 骨架，使用 `Microsoft.ML.Tokenizers` 对感知采样、场景片段（`ContextFragment`）、认知修饰（`CognitiveModifier` 含防注入沙箱壳）与动态条件工具实施硬性配额截断。
  - 支持一键交叉编译为 `linux-x64 --self-contained` 自包含原生程序部署至 `192.168.31.109`（Ubuntu 24.04 / Intel N100），目标主机免装 .NET 环境，常驻内存仅 **`60 MB ~ 110 MB`**。

---

## 3. 工程目录结构全景图

```text
AIVirtualLifeSystem/
├── Avls.sln                                    # .NET 9 解决方案总入口
├── Directory.Build.props                       # 全局严苛编译门禁 (net9.0, LangVersion=latest, Nullable=enable, TreatWarningsAsErrors=true, GenerateDocumentationFile=true)
├── LICENSE                                     # MIT 开源许可证
├── README.md                                   # 项目总览与工程研发指南（本文档）
├── docs/                                       # 架构评估、边界规范与开发文档中心
│   ├── feasibility_analysis.md                 # 单 AI 1:1 深度模拟可行性分析与 192.168.31.109 服务器实测报告
│   ├── language_tech_stack_evaluation.md       # Python 3.12 vs C# (.NET 9) vs C++20 技术栈多维对比评估
│   ├── kernel_design_spec.md                   # 极简纯枢纽微内核总体设计指导规范 (v2.1 C# .NET 9 版)
│   ├── event_and_kernel_boundary_spec.md       # 事件系统、Span 双轨中断与四端口三方边界详细规范 (v2.1 定稿版)
│   └── dev/                                    # 工程规范与模块级同步活体开发手册
│       ├── coding_and_comment_standards.md     # 主控+子Agent协同研发流、编译器级注释标准与同步文档制度
│       └── event_system_dev_doc.md             # 事件系统模块权威开发手册 (分层矩阵、全量字段字典、核心算法与实战示例)
├── src/
│   ├── Avls.Kernel/                            # 【核心极简微内核类库 —— 100% 业务语义失明】
│   │   ├── Avls.Kernel.csproj
│   │   ├── Common/                             # Layer 0: NamespaceId 唯一命名空间值对象、ISimulationClock 东八区双时钟
│   │   ├── Events/                             # Layer 1~3: 盲盒事件系统与持续进程控制核心子域 (M1 已完成)
│   │   │   ├── Contracts/                      #   EventEnums, FactEvent & KernelTopics, IntentModels, SpanModels, GatekeepingModels
│   │   │   ├── Routing/                        #   TopicMatcher, IFactEventBus/BlindFactEventBus, IIntentHookBus/TwoPhaseIntentBus
│   │   │   ├── Spans/                          #   ISpanManager/SpanManager (脉冲守恒、四分类中断、双层锁分离与锁外广播)
│   │   │   ├── Gatekeeping/                    #   UrgencyCalibrator, SchmittUrgencyMonitor, IWakeupArbiter/WakeupArbiter, ICognitiveInbox/CognitiveInbox
│   │   │   ├── Ticking/                        #   IWorldTickDriver/WorldTickDriver (独立世界时间推进驱动器与单步串行门控)
│   │   │   ├── EventKernelOptions.cs           #   事件微内核全局防抖、施密特回差、权重与故障审计配置包 (含 DeterministicTest 预设)
│   │   │   └── EventKernelSubsystem.cs         #   纯化事件内核组合根门面 (单一真值装配 + 通过 WorldTicker 暴露时间推进)
│   │   ├── Storage/                            # [M2 规划] 4 张纯抽象 SQLite WAL 表与 IScopedStateMutator 命名空间写隔离
│   │   ├── Ports/                              # [M3 规划] 四端口注入契约与 Microsoft.ML.Tokenizers 精确配额守门员
│   │   ├── Prompting/                          # [M3 规划] Prefix-Cache 友好的六段式刚性锁定 Prompt 骨架编译器
│   │   ├── Cognition/                          # [M4 规划] 基于 Microsoft.Extensions.AI 的单飞认知循环与快慢双模型路由
│   │   └── Hosting/                            # [M4 规划] AssemblyLoadContext 动态插件隔离宿主与 HTTP SSE 只读观测流
│   ├── Avls.Host/                              # [M4 规划] 跨平台守护进程宿主入口 (支持 linux-x64 自包含发布)
│   └── Plugins/                                # [M4+ 规划] 对等可插拔插件生态 (memory, schedule, goals, health, economy, life, im, media, travel)
└── tests/
    └── Avls.Kernel.Tests/                      # 基于 xUnit 与 ManualSimulationClock 的毫秒级零抖动全路径单元测试套件
        ├── Avls.Kernel.Tests.csproj
        └── *Tests.cs                           # 覆盖基础契约、双时钟、盲盒路由、两阶段意图、Span 状态机与门控单飞邮箱
```

---

## 4. 主控 + 子 Agent（Master + Subagent）工程开发与代码注释规范

AVLS 采用多智能体高可靠工程协同体系，所有代码合入严格受 [`Directory.Build.props`](./Directory.Build.props) 与 [`docs/dev/coding_and_comment_standards.md`](./docs/dev/coding_and_comment_standards.md) 约束：

### 4.1 四阶段协同研发纪律
1. **契约先行锁定（Contract-First Freeze）**：任何模块编码前，由**主控 Agent** 先行设计并落地 `Common` 与 `Contracts` / 接口定义，锁定跨模块强类型签名与架构不变式；子 Agent 严禁擅自篡改已冻结的公开契约。
2. **无重叠模块切片并行研发（Disjoint Module Slicing）**：主控 Agent 按正交边界将核心实现层、单元测试套件与开发文档切分为**物理文件路径完全互斥**的任务白名单，分派给多个专业**子 Agent** 并行编码，彻底消除并发覆写冲突。
3. **同步活体开发文档（No Dev-Doc, No Merge）**：每次交付或演进核心子系统，必须同步维护 `docs/dev/<module>_dev_doc.md`，确保类名、方法签名、字段不变式与真实代码 100% 对齐。
4. **主控统一编译、并发审查与测试收口（Centralized Gate）**：子 Agent 严禁在并行阶段争抢执行 `dotnet build/test` 或 `git` 命令；全部切片完成后由**主控 Agent** 统一审查并发边界（如锁外异步广播防重入死锁、TOCTOU 双花防护），执行零警告编译与全量回归验收。
5. **分层算力配额规范（Tiered Model Quota Discipline）**：**主控 Agent（Lead Agent）**负责高复杂度架构边界设计、跨模块契约冻结、并发死锁审查与最终集成门禁；**并行子 Agent（Subagents）**在契约已冻结、职责切片清晰的前提下，默认优先选用**轻量高效模型（`Model: "flash"`）**执行具体模块实现、确定性测试编写与文档同步，兼顾高并发吞吐与长周期研发配额稳定性。

### 4.2 编译器级 100% 详尽中文注释硬性标准
仓库全局启用 `<Nullable>enable</Nullable>`、`<TreatWarningsAsErrors>true</TreatWarningsAsErrors>` 与 `<GenerateDocumentationFile>true</GenerateDocumentationFile>`——**任何公开类型、枚举成员、属性、方法或 `record` 主构造参数缺失 XML 注释均触发 `CS1591` 编译错误直接阻断构建**。全仓源码必须满足四层详尽中文注释规范：
- **文件头模块切分与并发横幅**：每个 `.cs` 文件顶部标明所属层级（`Layer 0 ~ Layer 3`）、文件职责边界，以及状态机类的**锁层级顺序与锁外广播防重入死锁设计说明**；
- **类型与接口契约说明**：使用 `<summary>` 与 `<remarks>` 阐明设计定位、语义失明红线及核心机制不变式；
- **字段与属性语义内涵**：拒绝复读变量名的无效注释，必须写明字段的机制角色（内核可读 / 不透明搬运 / 完全失明）、物理量纲、合法取值区间（如 `[0.0, 1.0]` 钳制或 `NaN` 拒绝）与集合不可变冻结保证；
- **函数作用、异常契约与并发边界注释**：完整标注 `<param>`、`<returns>`、`<exception>`，并在临界区内外切换、两阶段短路回退、脉冲尾差补齐与单飞租约收尾恢复等关键路径编写分步推演行内注释。

---

## 5. 快速构建、测试与发布命令

### 5.1 本地构建与全量测试（要求 `.NET 9.0 SDK`）
在仓库根目录（`Avls.sln` 所在路径）执行：

```powershell
# 1. 还原依赖并执行零警告严格编译（任何缺失的公开 XML 注释或可空警告均按错误处理）
dotnet build Avls.sln -warnaserror

# 2. 运行全量确定性 xUnit 单元测试套件
dotnet test Avls.sln --no-build --logger "console;verbosity=normal"
```

### 5.2 Linux 服务器（`192.168.31.109`）免依赖自包含发布
面向目标服务器 `192.168.31.109`（Ubuntu 24.04.3 LTS / Intel N100 / NVMe 热盘 + `/mnt/data` 3.6T 冷归档盘），无需在服务器安装 .NET 运行时，直接在本地交叉编译发布：

```powershell
# 生成 linux-x64 自包含发布目录（待 M4 Avls.Host 宿主落地后直接面向宿主工程执行）
dotnet publish -c Release -r linux-x64 --self-contained -o ./publish/linux-x64
```

部署至目标主机后，热数据（`kernel_core.sqlite3` 与 `plugin_db/*.sqlite3`）置于 NVMe SSD `/home/sourcecode/avls/runtime/`，历史事件流与每日反思日记归档至 `/mnt/data/avls_archive/`，并通过 `systemd --user`（设置 `MemoryMax=512M`、`Restart=on-failure`）常驻守护运行。

---

## 6. 核心文档导航索引与里程碑进度表

### 6.1 核心架构与开发文档导航

**M1 V2 重构入口**：[当前状态与测试证据](./docs/dev/m1_v2_status.md) · [本轮架构契约](./docs/dev/m1_v2_contract.md) · [内核设计](./docs/kernel_runtime_v2_proposal.md) · [Life Core 注意力设计](./docs/life_attention_design_proposal.md)。其余架构描述和里程碑表记录重构前基线；发生冲突以本轮契约为准。

| 文档路径 | 类别与版本 | 核心内容导览 |
| :--- | :---: | :--- |
| [`docs/event_and_kernel_boundary_spec.md`](./docs/event_and_kernel_boundary_spec.md) | 边界定稿规范 `v2.1` | **核心必读**：六大架构拍板总表、Span 软硬双轨中断四分支推演、盲盒广播与两阶段匿名意图协议、四端口配额契约与 4 张内核表。 |
| [`docs/kernel_design_spec.md`](./docs/kernel_design_spec.md) | 总体设计规范 `v2.1` | 纯枢纽微内核七大子域完整拓扑、C# .NET 9 强类型机制设计、双时钟与停机三级恢复、`192.168.31.109` 冷热分层部署规范。 |
| [`docs/dev/event_system_dev_doc.md`](./docs/dev/event_system_dev_doc.md) | 模块开发手册 | **权威研发参考**：事件系统 Layer 0~3 全部源码与测试文件职责清单、主控+子Agent切分记录、全量类型字段字典、核心算法并发时序与实战接入代码。 |
| [`docs/dev/coding_and_comment_standards.md`](./docs/dev/coding_and_comment_standards.md) | 工程研发宪法 | 主控 + 子 Agent 四阶段并行协同流、文件头横幅与 `CS1591` XML 注释硬性规范、编码安全红线与同步活体开发文档制度。 |
| [`docs/language_tech_stack_evaluation.md`](./docs/language_tech_stack_evaluation.md) | 技术选型评估 | Python 3.12 vs C# (.NET 9) vs C++20 在命名空间编译期隔离、插件热加载、Schema 生成与运行内存上的横向评估。 |
| [`docs/feasibility_analysis.md`](./docs/feasibility_analysis.md) | 可行性与硬件画像 | 单 AI 1:1 时间流速深度模拟论证、日均 Token 预算测算及目标主机 `192.168.31.109` 硬件与存储实测画像。 |

### 6.2 研发里程碑进度表（M1 ~ M4）

| 里程碑 | 阶段目标与交付子系统 | 核心验收指标 | 当前进度 |
| :---: | :--- | :--- | :---: |
| **M1** | **事件系统、双时钟、Span 持续进程槽与门控单飞邮箱**<br/>(`Avls.Kernel.Common` & `Avls.Kernel.Events.*` + `Avls.Kernel.Tests`) | 东八区双时钟无跳变切换、`FactEvent` 防冒名冻结盲盒、`IIntentHookBus` 两阶段审批与免检直通、`SpanManager` 脉冲守恒与四分类软硬中断、施密特回差防抖与单飞租约收尾自动恢复、`-warnaserror` 零警告通过全套 xUnit 测试 | **已完成 ✅** |
| **M2** | **4 表纯抽象 SQLite WAL 持久化与命名空间写隔离存储**<br/>(`Avls.Kernel.Storage`) | `Microsoft.Data.Sqlite` WAL 原子事务、`IScopedStateMutator` 越权写拦截、进程重启 `active_spans` 恢复与停机缺口三级自愈 | **待启动 ⏳** |
| **M3** | **四端口 Token 配额守门员与锁定 Prompt 骨架编译器**<br/>(`Avls.Kernel.Ports` & `Avls.Kernel.Prompting`) | `Microsoft.ML.Tokenizers` 单插件/全局硬性配额截断、`IsCacheStable` 前缀稳定性验证、`CognitiveModifier` 防越权沙箱壳 | **待启动 ⏳** |
| **M4** | **单飞认知引擎、动态插件宿主与 Linux 自包含部署**<br/>(`Avls.Kernel.Cognition`, `Avls.Host` & `Avls.Plugins.*`) | `Microsoft.Extensions.AI` 单飞循环与双模型路由、`AssemblyLoadContext` 插件隔离加载、SSE 只读观测流及 `192.168.31.109` 守护上线 | **待启动 ⏳** |

---

## 7. 开源许可证

本项目采用 [MIT License](./LICENSE) 授权开源。Copyright (c) 2026 carbonbromine.
