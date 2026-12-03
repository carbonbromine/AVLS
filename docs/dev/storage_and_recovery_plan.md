# AVLS 里程碑 M2 分析评估与详细开发方案：持久化底座、命名空间写隔离存储、持久化定时器与停机自愈（`Avls.Kernel.Storage`）

> **文档状态**：方案设计评审版（待确认后启动 M2 编码）  
> **所属里程碑**：Milestone M2（承接已完成验收的 M1 `Avls.Kernel.Common` & `Avls.Kernel.Events`）  
> **目标模块**：`src/Avls.Kernel/Storage`（及 `Common` / `Events` 最小无侵入恢复扩展接口）  
> **外部依赖增量**：仅新增官方轻量驱动 `Microsoft.Data.Sqlite`（`9.0.*`），保持零重型 ORM 依赖  
> **关联规范**：[`docs/kernel_design_spec.md`](../kernel_design_spec.md) · [`docs/event_and_kernel_boundary_spec.md`](../event_and_kernel_boundary_spec.md) · [`docs/dev/event_system_dev_doc.md`](./event_system_dev_doc.md)

---

## 1. 模块选型评估：为什么下一个模块必须是 M2（`Storage & Recovery`）？

在 M1 完成后，微内核已具备完整的纯内存事件路由、两阶段意图审批、持续进程槽（Span）四分类中断与单飞防抖认知邮箱。对剩余三大里程碑（M2 存储恢复、M3 四端口与 Prompt 编译器、M4 认知引擎与宿主）进行依赖拓扑分析，**M2（`Avls.Kernel.Storage`）是承上启下的必经枢纽**：

```mermaid
flowchart LR
    subgraph M1["M1 已完成：内存态事件与持续进程底座"]
        CLK["ISimulationClock"]
        BUS["IFactEventBus / IIntentHookBus"]
        SPAN["ISpanManager"]
        TICK["IWorldTickDriver"]
    end

    subgraph M2["M2 本阶段：持久化、写隔离状态与停机自愈 (Avls.Kernel.Storage)"]
        KV["NamespaceStateStore<br/>(IScopedStateMutator + IReadOnlyWorldView)"]
        TIMER["PersistentTimerScheduler<br/>(kernel_timers 到期扫描触发)"]
        CKPT["SqliteKernelCheckpoint<br/>(WAL 单事务原子落盘 + event_journal)"]
        REC["GapRecoveryCoordinator<br/>(Span 跨重启续接 + 三级停机缺口恢复)"]
    end

    subgraph M3["M3 下一阶段：四端口配额与 Prompt 编译器"]
        TQC["TurnQueryContext<br/>(强依赖 IReadOnlyWorldView!)"]
        PORTS["IToolDescriptor.IsVisible / ContextFragment"]
    end

    M1 <-->|状态快照持久 / 崩溃恢复 / 定时触发| M2
    KV -->|提供零锁内存快照 IReadOnlyWorldView| TQC --> PORTS
```

### 1.1 前置必要性论证
1. **为 M3 解锁核心输入契约 `IReadOnlyWorldView`**：
   - 在已锁定的三方边界规范中，M3 每次组装 Prompt 前向所有插件分发的查询上下文为 `TurnQueryContext(DateTimeOffset SimNow, WakeupBatch Batch, IReadOnlyWorldView WorldSnapshot)`，且端口 ④ 动态工具可见性谓词 `IToolDescriptor.IsVisible(TurnQueryContext)` 直接读取 `WorldSnapshot`。若不先完成 M2 的命名空间状态存储与只读快照视图，M3 将缺乏真实状态底座。
2. **补齐 1:1 长期连续模拟的生命线（防重启失忆与状态撕裂）**：
   - 目标服务器 `192.168.31.109` 上的 7×24 小时守护进程不可避免会经历版本发布重启、宿主机维护或偶发断电。纯内存态下，重启将导致“正在进行的 7.5 小时睡眠或 4 小时上班瞬间丢失”、“定好的次日 08:00 闹钟蒸发”、“停机时长无法度量”。M2 将赋予微内核完整的**事务级崩溃一致性与跨重启生命周期连续性**。

---

## 2. 六大核心工程难点深度评估与技术决策

在保持微内核 **100% 业务语义失明（Semantic Blindness）** 的前提下，将动态内存事件系统落地到 SQLite 存在 6 个极易踩坑的隐性陷阱。评估与解法如下：

### 难点 1：高频全局只读查询 vs 跨命名空间严格写隔离
- **问题评估**：每分钟 `WorldTick` 以及每轮认知拼装 Prompt 时，多个插件和工具门控谓词会高频读取全局状态（例如 `travel` 读取当前城市、`health` 读取自身生理值）。如果每次读取都查询 SQLite 或争抢全局互斥锁，会产生大量无谓 I/O 与锁竞争；同时必须物理杜绝 `media` 插件越权修改 `economy.cash` 的可能。
- **架构解法：「内存不可变快照双缓冲 + 绑定命名空间的写修改器」**
  1. **读路径零 I/O、零锁等待**：`NamespaceStateStore` 底层维护一份不可变内存字典快照（`FrozenDictionary` / 写时复制引用切换 `ImmutableDictionary<NamespaceId, ImmutableDictionary<string, JsonElement>>`）。`IReadOnlyWorldView` 直接读取当前内存快照引用并反序列化为目标类型，耗时 `< 1 μs`，完全不触碰 SQLite。
  2. **写路径编译期 + 运行期双重硬隔离**：业务插件在初始化时仅能从内核拿到绑定了自身 `NamespaceId` 的窄接口 `IScopedStateMutator`（方法签名只有 `Set<T>(string key, T value)`，根本没有 `namespace` 参数！），从 API 层面物理消灭跨命名空间越权写。

### 难点 2：SQLite WAL 写放大与 `SQLITE_BUSY` 并发冲突
- **问题评估**：如果在每次插件调用 `mutator.Set(...)`、每次发布 `FactEvent`、每次 `Span` 脉冲时都单独开启一次 SQLite 事务提交，一分钟内会产生数十次小事务刷盘（`fsync`），不仅损耗 `192.168.31.109` 的 NVMe SSD 寿命，还会引发多线程连接间的 `SQLITE_BUSY` 锁超时。
- **架构解法：「内存脏键暂存（Dirty Staging）+ 检查点单事务原子落盘（Single-Writer Atomic Checkpoint）」**
  1. 连接初始化强制执行：`PRAGMA journal_mode=WAL; PRAGMA synchronous=NORMAL; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;`。
  2. 运行期 `IScopedStateMutator.Set/Remove` 立即更新内存最新状态并标记脏键（Dirty Keys），发布的事实事件先进入内存 `EventJournalStagingQueue`。
  3. 由 `IKernelPersistenceCoordinator.FlushCheckpointAsync(ct)` 在**四大确定性边界**（① `WorldTickDriver` 单步推进末尾、② `TwoPhaseIntentBus` 提交成功末尾、③ `ICognitiveTurnLease` 回合完结末尾、④ 宿主优雅停机 `DisposeAsync`）通过单写者信号量串行开启**唯一一个 `BEGIN IMMEDIATE ... COMMIT` 事务**，将脏 KV、`active_spans` 快照、`kernel_timers` 变更、`event_journal` 批次与 `kernel_meta.last_tick_sim_at` **一次性原子写入落盘**！常态下每分钟仅 1 次磁盘事务，崩溃后所有表严格对齐同一模拟时刻。

### 难点 3：盲盒字典（`OpaqueContext` / `Payload`）的 `System.Text.Json` 反序列化陷阱
- **问题评估**：M1 中 `SpanSnapshot.OpaqueContext` 与 `FactEvent.Payload` 类型均为 `IReadOnlyDictionary<string, object?>`。在 .NET `System.Text.Json` 中，直接反序列化 `Dictionary<string, object?>` 会把所有值变成装箱的 `JsonElement`（而非原始的 `string`、`double`、`long`、`bool`），导致插件在服务重启恢复 `Span` 后执行 `(string)span.OpaqueContext["shift_id"]` 时直接抛出 `InvalidCastException`！
- **架构解法：内置递归确定性编解码器 `BlindBoxJsonCodec`**
  - 写入 SQLite JSON 列时：支持基础标量（`string`, `bool`, `int`/`long`, `double`/`decimal`）、嵌套字典/数组及任意可序列化 Record；
  - 从 `active_spans` 或 `kernel_timers` 恢复读取时：通过自定义 `JsonConverter` 递归将 `JsonValueKind` 还原为原生 CLR 类型（`string`、`bool`、整数优先转 `long`/浮点转 `double`、嵌套对象还原为 `FrozenDictionary<string, object?>`、数组还原为 `IReadOnlyList<object?>`），同时提供无损辅助扩展方法供插件安全读取，彻底消除跨重启类型退化 Bug。

### 难点 4：`SpanManager` 跨重启恢复时的「脉冲守恒」与「防重复 Started 广播」
- **问题评估**：M1 的 `ISpanManager.StartSpanAsync` 会生成全新 `SpanId`、将 `ElapsedMinutes` 置零，并广播 `kernel.span.started`。若服务在 AI 上班第 `95.0` 分钟重启，直接调用 `StartSpanAsync` 会导致工时清零且重复触发开工事件。
- **架构解法：为 `ISpanManager` / `SpanManager` 增补内核级无副作用恢复入口 `RestoreSpans`**
  - 新增持久化快照记录 `PersistedSpanState`（完整保留原 `SpanId`、`StartedSimAt`、`PlannedMinutes`、`ElapsedMinutes`、`Status`、`OpaqueContext` 等）；
  - `SpanManager.RestoreSpans(IEnumerable<PersistedSpanState>)` 在启动期直接重建内部槽位与快照镜像（**不广播 `kernel.span.started`**），并根据 `ElapsedMinutes` 与 `PulseIntervalMinutes` 精确反推已派发脉冲数 `EmittedPulseCount` 与 `PulsedMinutes`，**确保崩溃前已脉冲 95 分钟 + 重启后剩余脉冲 145 分钟严格守恒为 240 分钟**！

### 难点 5：`kernel_timers` 持久化定时器表的唤醒元数据补全
- **问题评估**：原初步 DDL 草案中 `kernel_timers` 仅有 `(timer_id, owner_ns, fire_sim_at, topic, payload_json)` 5 列。但如果 `schedule` 插件注册一个“明早 07:30 叫醒起床”的闹钟定时器，到点触发构造 `FactEvent` 时，若缺少 `wakeup_level`、`urgency`、`is_visible_to_ai`、`ai_summary` 与 `semantic_tags_json`，内核将无法发出携带唤醒意图的事实事件！
- **架构解法：对齐 `FactEvent` 信封头补全 `kernel_timers` 表结构，并无缝挂载至 `WorldTickDriver`**
  - 将 `WakeupLevel`、`Urgency`、`IsVisibleToAi`、`AiSummary`、`SemanticTags` 完整纳入 `ScheduledTimerRequest` 与 `kernel_timers` 表，注册时同样强制校验 `Owner.OwnsTopic(Topic)`；
  - 保持内核定时器纯粹性：**内核仅托管一次性（One-Shot）精确模拟时间戳触发器**；复杂的“每周一至周五工作日重复闹钟、节假日跳过”等日历策略全部交由上层 `Avls.Plugins.Schedule` 插件在每次闹钟触发回调中计算并注册下一次时间戳。
  - 在上一轮刚刚解耦独立的 `WorldTickDriver.TickWorldAsync` 中注入可选的 `IKernelTimerScheduler?`：每次拨快时钟后，先扫描并触发所有 `FireSimAt <= clock.Now` 的到期定时器事件，再广播 `kernel.world.tick` 与推进 `SpanManager`，因果链条浑然一体！

### 难点 6：100% 语义失明前提下的三级停机缺口恢复（`GapRecoveryPolicy`）
- **问题评估**：当服务停机 $\Delta T = T_{\text{target}} - T_{\text{last\_persisted}}$ 后重启，内核完全不懂什么是“饥饿”或“旷工”，如何在不引入业务代码的前提下实现平滑自愈且不把 AI“饿死”？
- **架构解法：通过「时钟重锚 + 唤醒静默门控 + 恢复模式元数据事件」实现纯机制自愈**
  1. 为 `ISimulationClock` 扩展内核重锚接口 `IControllableSimulationClock`（或在 `SystemSimulationClock` 上增加 `Reanchor(DateTimeOffset newSimNow)`，与 `ManualSimulationClock.SetNow` 对称），允许启动恢复器首先将时钟精准拨回停机前的 `last_tick_sim_at`，追帧完成后再对齐至当前真实东八区时间。
  2. 为 `WakeupArbiter` 增加短暂可控的**恢复期软唤醒静默门控（Suppression Scope）**，并为 `kernel.world.tick` 载荷增加可选标准键 `KernelTopics.WorldTickModePayloadKey = "tick_mode"`（`"normal"` | `"silent_catchup"` | `"safe_recovery"`）：
     - **Tier 1 短缺口（$\Delta T \le 15\text{ min}$）**：开启软唤醒抑制门控，按 `1.0` 分钟步长静默补跑 `WorldTick(mode="silent_catchup")`、到期定时器与 `Span` 推进；补齐到当前时刻后解除门控，仅对最终状态做一次唤醒评估。
     - **Tier 2 中缺口（$15\text{ min} < \Delta T \le 12\text{ h}$）**：开启软唤醒抑制门控；若停机前有活跃 `Span`（如正在睡觉 7 小时，停机了 4 小时），先推进结算该 `Span` 的有效进度（不超过 `RemainingMinutes`）；对剩余空白时长按粗粒度步长（如每 `5` 或 `15` 分钟一帧）派发 `WorldTick(mode="safe_recovery")`（各生理插件见 `"safe_recovery"` 标志可自主将负面衰减封顶在安全水位），最后解除门控并广播一条 `kernel.recovery.resumed`（`SoftWakeup`）让 AI 自然苏醒衔接生活。
     - **Tier 3 长休眠（$\Delta T > 12\text{ h}$）**：**时间胶囊平滑对齐（Time-Capsule Alignment）**——绝不空跑成千上万次脉冲；若有陈旧未完结 `Span` 则安全清理结算，过期一次性定时器标记跳过或汇总，直接调用 `clock.Reanchor(targetWallSimNow)` 对齐当前东八区时间，并广播 `kernel.recovery.time_capsule`（携带停机跨度分钟数 `gap_minutes`），让 AI 像度过了一段平淡日常一样无缝恢复运行！

---

## 3. 模块分层架构与目录文件切分规划

延续 M1 确立的清晰四层无环结构，`Storage` 子系统内部划分为 **契约层（Contracts） -> 状态/定时/SQLite/恢复四大引擎层 -> 顶层持久化协调门面**，预计新增 **13 个源码文件** 与 **4 个测试文件**：

```mermaid
flowchart TD
    subgraph L3["Layer 3: 存储与持久化顶层协调门面 (Avls.Kernel.Storage)"]
        OPT["StorageKernelOptions<br/>热库路径 / 冷归档路径 / 日志过滤策略 / GapRecoveryOptions"]
        SUB["StorageKernelSubsystem<br/>一键建库迁移 · 启动恢复引导 · 检查点原子提交 · 冷归档调度"]
    end

    subgraph L2D["Layer 2D: 崩溃恢复与停机自愈层 (Storage.Recovery)"]
        GAP["IGapRecoveryCoordinator / GapRecoveryCoordinator<br/>三级缺口判定 (<=15m / <=12h / >12h) · Span 恢复 · 时间胶囊对齐"]
        ARC["IEventJournalArchiver / JsonlGzipJournalArchiver<br/>超期流水导出 .jsonl.gz 至冷盘并清理热库"]
    end

    subgraph L2C["Layer 2C: 持久化定时器调度层 (Storage.Timers)"]
        TMR["IKernelTimerScheduler / PersistentTimerScheduler<br/>最小堆内存队列 + 脏变更跟踪 · 到期扫描派发 FactEvent"]
    end

    subgraph L2B["Layer 2B: SQLite WAL 原子存储引擎层 (Storage.Sqlite)"]
        CODEC["BlindBoxJsonCodec<br/>FrozenDictionary / 原生标量无损 JSON 编解码"]
        CONN["SqliteConnectionFactory & SchemaMigrator<br/>WAL + NORMAL + busy_timeout=5000 + 5张表幂等建表"]
        REPO["SqliteCheckpointRepository<br/>单写者 BEGIN IMMEDIATE 原子刷盘 (Meta/KV/Spans/Timers/Journal)"]
    end

    subgraph L2A["Layer 2A: 命名空间写隔离状态层 (Storage.State)"]
        STORE["INamespaceStateStore / NamespaceStateStore<br/>Immutable 双缓冲零锁快照 + ScopedStateMutator 写隔离 + 脏键集"]
    end

    subgraph L1["Layer 1: 存储与恢复不可变契约层 (Storage.Contracts)"]
        SCON["IReadOnlyWorldView / IScopedStateMutator<br/>ScheduledTimerModels / PersistedSpanState / GapRecoveryModels"]
    end

    OPT --> SUB
    SUB --> L2A & L2B & L2C & L2D
    L2D --> L2A & L2B & L2C
    L2B --> CODEC & CONN & L1
    L2A & L2C --> L1
```

### 3.1 拟新建与最小扩展文件清单

#### （一）对既有 M1 模块的最小无侵入扩展（仅 4 处极窄钩子，100% 向后兼容现有 34 个测试）
| 目标文件 | 最小扩展内容说明 |
| :--- | :--- |
| `Common/ISimulationClock.cs` | 在 `SystemSimulationClock` 新增 `Reanchor(DateTimeOffset targetSimTime)`（支持启动恢复重锚定当前模拟时间），提取可选接口 `ISettableSimulationClock`（由 `SystemSimulationClock` 与 `ManualSimulationClock` 共同实现）。 |
| `Events/Contracts/FactEvent.cs` | 在 `KernelTopics` 补充 3 个恢复与模式常量：`WorldTickModePayloadKey = "tick_mode"`、`RecoveryResumed = "kernel.recovery.resumed"`、`RecoveryTimeCapsule = "kernel.recovery.time_capsule"`。 |
| `Events/Spans/ISpanManager.cs` & `SpanManager.cs` | 新增 `RestoreSpans(IEnumerable<SpanSnapshot> snapshots)`，支持启动时无副作用还原活跃/挂起进程并精确重算已脉冲计数。 |
| `Events/Gatekeeping/IWakeupArbiter.cs` & `WakeupArbiter.cs` & `Ticking/WorldTickDriver.cs` | `WakeupArbiter` 支持可选的 `SuppressSoftWakeups()` 作用域句柄（供静默追帧使用）；`WorldTickDriver` 支持可选注入 `Func<DateTimeOffset, CancellationToken, Task>? dueTimerDispatcher`（或 `IKernelTimerDispatcher`）与检查点钩子。 |

#### （二）新建 `src/Avls.Kernel/Storage/` 源码文件规划（13 个文件）
| 序号 | 分层 | 拟建相对路径 (`src/Avls.Kernel/Storage/...`) | 核心公开类型与职责边界 |
| :---: | :---: | :--- | :--- |
| 01 | Layer 1 | `Contracts/IReadOnlyWorldView.cs` | 全局只读状态快照契约：支持按 `(NamespaceId, key)` 泛型读取 `TryGet<T>` / `GetOrDefault<T>`、枚举某命名空间公开键及获取快照版本号 `SnapshotVersion`。 |
| 02 | Layer 1 | `Contracts/IScopedStateMutator.cs` | 绑定单一插件 `NamespaceId` 的写隔离状态修改器契约：`OwnerNamespace`、`Get<T>`、`Set<T>`、`Remove`、`ClearNamespace`。 |
| 03 | Layer 1 | `Contracts/TimerModels.cs` | `ScheduledTimerRequest`、`ScheduledTimerSnapshot` 与 `IKernelTimerScheduler` 契约（注册一次性到期事件、按 ID 取消、按命名空间清理、到期弹出）。 |
| 04 | Layer 1 | `Contracts/RecoveryAndJournalModels.cs` | `WorldTickMode`、`GapRecoveryTier`（`None` / `ShortSilentCatchUp` / `MediumSafeBounded` / `LongTimeCapsule`）、`GapRecoveryOptions`、`GapRecoveryReport`、`EventJournalFilterOptions`。 |
| 05 | Layer 2A | `State/NamespaceStateStore.cs` | 写时复制内存快照状态库 + 内部 `ScopedStateMutator` 实现 + 线程安全脏键变更集（`DrainDirtyMutations`）提取与崩溃回滚能力。 |
| 06 | Layer 2B | `Sqlite/BlindBoxJsonCodec.cs` | 解决 `Dictionary<string, object?>` / `FrozenDictionary` / 标量类型往返无损还原的 `System.Text.Json` 编解码器与安全容错序列化器。 |
| 07 | Layer 2B | `Sqlite/SqliteSchemaMigrator.cs` | 管理 SQLite 连接构建（WAL、同步级别、忙等待超时）与 `kernel_meta`、`namespace_kv`、`active_spans`、`kernel_timers`、`event_journal` 五表的幂等初始化及 `schema_version` 校验。 |
| 08 | Layer 2B | `Sqlite/SqliteCheckpointRepository.cs` | 单写者 `SemaphoreSlim(1, 1)` 保护的原子检查点仓储：单事务批量 Upsert/Delete KV、全量/增量同步 `active_spans` 与 `kernel_timers`、批量追加 `event_journal` 并更新 `kernel_meta`。 |
| 09 | Layer 2C | `Timers/PersistentTimerScheduler.cs` | 基于 `PriorityQueue<string, DateTimeOffset>` 最小堆的持久化定时器引擎：校验 `Owner.OwnsTopic(Topic)`、维护脏增删队列，在 `TickWorldAsync` 中高效弹出所有 `FireSimAt <= now` 的定时器构造 `FactEvent` 广播。 |
| 10 | Layer 2D | `Recovery/GapRecoveryCoordinator.cs` | 启动恢复总编排器：从 SQLite 加载状态/Span/定时器/最后时刻 -> 比较目标东八区时刻计算 $\Delta T$ -> 执行三级停机缺口恢复协议并产出结构化 `GapRecoveryReport`。 |
| 11 | Layer 2D | `Recovery/JsonlGzipJournalArchiver.cs` | 冷热分层归档器：将 `event_journal` 中早于保留天数（默认 7 天）的历史事件流按日流式导出为 `/mnt/data` 下的 `.jsonl.gz` 压缩文件，并在事务内安全裁剪热库记录，同时支持触发 `VACUUM INTO` 热备快照。 |
| 12 | Layer 3 | `StorageKernelOptions.cs` | 统一存储配置记录：支持文件数据库路径（如 `runtime/kernel_core.sqlite3`）或内存共享库（测试专用 `Data Source=...;Mode=Memory;Cache=Shared`）、冷归档目录、`EventJournalFilterOptions` 与 `GapRecoveryOptions`。 |
| 13 | Layer 3 | `StorageKernelSubsystem.cs` | 存储子系统组合根门面：一键连接 `EventKernelSubsystem`（自动订阅总线收集需归档的 `FactEvent`、挂载 `WorldTicker` 定时器与检查点回调、提供 `InitializeAndRecoverAsync` 与优雅停机冲刷）。 |

---

## 4. 核心 C# 契约设计与定稿 SQLite 表结构（DDL）

### 4.1 命名空间写隔离与全局只读快照契约（`State`）

```csharp
namespace Avls.Kernel.Storage.Contracts;

/// <summary>
/// 面向全系统插件、工具门控谓词与 Prompt 编译器开放的零锁内存只读世界状态快照视图。
/// </summary>
public interface IReadOnlyWorldView
{
    /// <summary>获取当前内存状态快照的单调递增世代版本号。</summary>
    long SnapshotVersion { get; }

    /// <summary>判断指定命名空间下是否存在给定的状态键。</summary>
    bool ContainsKey(NamespaceId ns, string key);

    /// <summary>尝试按指定类型读取目标命名空间下的状态值（零磁盘 I/O）。</summary>
    bool TryGet<T>(NamespaceId ns, string key, out T? value);

    /// <summary>读取目标命名空间下的状态值；若键不存在则返回指定的默认值。</summary>
    T? GetOrDefault<T>(NamespaceId ns, string key, T? defaultValue = default);

    /// <summary>列出指定命名空间当前已存储的全部状态键名集合。</summary>
    IReadOnlyCollection<string> GetKeys(NamespaceId ns);
}

/// <summary>
/// 在插件加载期由内核注入给单个插件的专属写隔离修改器（物理绑定唯一 OwnerNamespace，无法触碰其他命名空间）。
/// </summary>
public interface IScopedStateMutator
{
    /// <summary>获取本修改器唯一绑定的插件命名空间标识。</summary>
    NamespaceId OwnerNamespace { get; }

    /// <summary>读取本命名空间下的当前状态值（支持立即可见未刷盘的本命名空间最新写入）。</summary>
    T? GetOrDefault<T>(string key, T? defaultValue = default);

    /// <summary>写入或覆写本命名空间下的结构化状态值（序列化为不可变 JsonElement 并标记脏键待检查点原子落盘）。</summary>
    void Set<T>(string key, T value);

    /// <summary>移除本命名空间下的指定状态键（标记墓碑待检查点事务同步删除 SQLite 行）。</summary>
    bool Remove(string key);
}
```

### 4.2 持久化定时器契约（`Timers`）

```csharp
namespace Avls.Kernel.Storage.Contracts;

/// <summary>
/// 插件向微内核注册一次性未来模拟时刻触发事件的请求包（强制校验 Owner.OwnsTopic(Topic)）。
/// </summary>
public sealed record ScheduledTimerRequest
{
    public required NamespaceId Owner { get; init; }
    public required DateTimeOffset FireSimAt { get; init; }
    public required string Topic { get; init; }
    public WakeupLevel WakeupLevel { get; init; } = WakeupLevel.SoftWakeup;
    public double Urgency { get; init; } = 0.70;
    public bool IsVisibleToAi { get; init; } = true;
    public string AiSummary { get; init; } = string.Empty;
    public IReadOnlyCollection<string>? SemanticTags { get; init; }
    public IReadOnlyDictionary<string, object?>? Payload { get; init; }
    public string? TimerId { get; init; } // 可选幂等业务键（如 "schedule:morning_alarm"），同名覆盖更新
}

public interface IKernelTimerScheduler
{
    int PendingTimerCount { get; }
    ScheduledTimerSnapshot Schedule(ScheduledTimerRequest request);
    bool Cancel(NamespaceId callerNamespace, string timerId); // 严格校验 callerNamespace == timer.Owner！
    IReadOnlyList<ScheduledTimerSnapshot> GetPendingTimers(NamespaceId? filterNamespace = null);
}
```

### 4.3 补全后的微内核核心库 `kernel_core.sqlite3` 建表 DDL

```sql
-- PRAGMA 初始化（每次打开连接执行）
PRAGMA journal_mode = WAL;
PRAGMA synchronous = NORMAL;
PRAGMA foreign_keys = ON;
PRAGMA busy_timeout = 5000;

-- 1. 内核时钟锚点与运行元数据表
CREATE TABLE IF NOT EXISTS kernel_meta (
    key         TEXT PRIMARY KEY,   -- schema_version | last_tick_sim_at | clock_scale | total_checkpoints
    value_json  TEXT NOT NULL,
    updated_at  TEXT NOT NULL       -- ISO-8601 UTC 物理落盘时间戳
);

-- 2. 插件唯一命名空间状态 KV 表
CREATE TABLE IF NOT EXISTS namespace_kv (
    namespace   TEXT NOT NULL,
    key         TEXT NOT NULL,
    value_json  TEXT NOT NULL,
    updated_at  TEXT NOT NULL,
    PRIMARY KEY (namespace, key)
);

-- 3. 持续进程槽（Span）运行态持久化表（重启无缝续接工时/睡眠/行程）
CREATE TABLE IF NOT EXISTS active_spans (
    mutex_group              TEXT PRIMARY KEY,
    span_id                  TEXT NOT NULL UNIQUE,
    owner_ns                 TEXT NOT NULL,
    span_type                TEXT NOT NULL,
    display_title            TEXT NOT NULL,
    started_sim_at           TEXT NOT NULL,    -- ISO-8601 Roundtrip ("O") 保留 +08:00 偏移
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

-- 4a. 内核一次性持久化定时器表（已补全唤醒头元数据）
CREATE TABLE IF NOT EXISTS kernel_timers (
    timer_id           TEXT PRIMARY KEY,
    owner_ns           TEXT NOT NULL,
    fire_sim_at        TEXT NOT NULL,          -- ISO-8601 统一转东八区固定偏移格式以支持索引精确排序
    topic              TEXT NOT NULL,
    wakeup_level       TEXT NOT NULL,
    urgency            REAL NOT NULL,
    is_visible_to_ai   INTEGER NOT NULL,
    ai_summary         TEXT NOT NULL,
    semantic_tags_json TEXT NOT NULL,
    payload_json       TEXT NOT NULL
);
CREATE INDEX IF NOT EXISTS idx_kernel_timers_fire ON kernel_timers(fire_sim_at);

-- 4b. 事件因果审计流水表（热库默认保留高价值可见/控制事件，超期压缩归档至 /mnt/data）
CREATE TABLE IF NOT EXISTS event_journal (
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
CREATE INDEX IF NOT EXISTS idx_event_journal_sim_time ON event_journal(sim_time);
```

---

## 5. 核心运行与恢复时序推演

### 5.1 常态运行单帧检查点原子落盘时序

```mermaid
sequenceDiagram
    autonumber
    participant Host as 宿主脉冲循环
    participant Tick as WorldTickDriver
    participant Tmr as PersistentTimerScheduler
    participant Bus as BlindFactEventBus
    participant Span as SpanManager
    participant Store as NamespaceStateStore
    participant Repo as SqliteCheckpointRepository (WAL)

    Host->>Tick: TickWorldAsync(1.0m)
    Tick->>Tmr: 1. 弹出所有 FireSimAt <= Clock.Now 的到期定时器
    loop 存在到期定时器
        Tmr->>Bus: PublishAsync(到期 FactEvent) -> 插件回调可能写 Mutator
    end
    Tick->>Bus: 2. PublishAsync(kernel.world.tick) -> 各插件算术演化写 Mutator (内存脏标记)
    Tick->>Span: 3. AdvanceTimeAsync(1.0m) -> 脉冲推进 / 自然完成唤醒
    Tick->>Repo: 4. FlushCheckpointAsync() [单事务 BEGIN IMMEDIATE]
    Repo->>Store: 提取脏 KV 变更集与最新快照
    Repo->>Repo: 单事务批量写入 namespace_kv + active_spans + kernel_timers + event_journal + last_tick_sim_at
    Repo-->>Tick: COMMIT 原子落盘完成 (< 1ms NVMe)
```

---

## 6. 主控 + 轻量 `flash` 子代理研发拆分与验收计划

遵循本仓已确立的工程纪律（主控 Agent 负责契约冻结、M1 钩子扩展、并发事务审查与 `-warnaserror` 集成验收；子代理选用 `Model: "flash"` 在互斥文件白名单内并行实现组件、单元测试与同步开发文档 `docs/dev/storage_and_recovery_dev_doc.md`）：

| 实施批次 | 负责角色 | 模块与交付物范围 | 核心验收测试用例 |
| :---: | :---: | :--- | :--- |
| **Phase 2.1**<br/>契约与 M1 钩子 | **主控 Agent** | 1. `Avls.Kernel.csproj` 引入 `Microsoft.Data.Sqlite`；<br/>2. 落地 `Storage/Contracts/*.cs` 全部接口与模型；<br/>3. 完成 `ISimulationClock.Reanchor`、`SpanManager.RestoreSpans`、`WakeupArbiter` 抑制门控与 `WorldTickDriver` 钩子扩展。 | 既有 34 个 M1 单元测试零修改 100% 原地通过。 |
| **Phase 2.2**<br/>状态库、定时器与 SQLite 引擎 | **子 Agent A / B**<br/>*(`flash`)* | • **切片 A**：`NamespaceStateStore.cs` + `PersistentTimerScheduler.cs`；<br/>• **切片 B**：`BlindBoxJsonCodec.cs` + `SqliteSchemaMigrator.cs` + `SqliteCheckpointRepository.cs`。 | 1. 写隔离测试（`ScopedStateMutator` 仅能改自身前缀，快照零锁并发读）；<br/>2. 定时器越权取消抛异常、同名 `TimerId` 幂等覆盖、到期精确触发；<br/>3. SQLite WAL 单事务崩溃回滚一致性与 `OpaqueContext` 标量类型无损往返还原。 |
| **Phase 2.3**<br/>停机恢复、冷归档与顶层门面 | **主控 / 子 Agent C**<br/>*(`flash`)* | `GapRecoveryCoordinator.cs` + `JsonlGzipJournalArchiver.cs` + `StorageKernelOptions.cs` + `StorageKernelSubsystem.cs`。 | 1. **跨重启脉冲守恒 E2E 测试**：上班至 95m 销毁重建内核 -> 验证 `RestoreSpans` 不重发 `SpanStarted` 且跑完剩余 145m 精确结算 240m；<br/>2. **三级停机缺口仿真测试**：分别模拟停机 `8m`（短缺口静默追帧）、`3h`（中缺口结算睡眠 Span + 安全恢复唤醒）、`36h`（长休眠时间胶囊对齐）；<br/>3. **冷盘归档测试**：超期 `event_journal` 导出 `.jsonl.gz` 并裁剪热库行。 |
| **Phase 2.4**<br/>测试收口与同步活体文档 | **子 Agent D (`flash`) + 主控收口** | 撰写 `docs/dev/storage_and_recovery_dev_doc.md`，更新根 `README.md` 里程碑表，主控执行 `dotnet test -warnaserror` 零警告验收。 | 全仓 `0 Warning / 0 Error`，新增约 20+ 项确定性持久化与恢复测试全部在毫秒级通过。 |

---

## 7. 启动编码前待确认的 3 个关键设计取舍

1. **持久化定时器模式（一次性 vs 内置周期重复）**：
   - 方案拟定内核 `kernel_timers` **仅提供纯粹的“一次性绝对模拟时间戳触发（One-Shot）”**（支持传固定业务 `TimerId` 幂等覆盖与按 ID 取消），像“工作日每天早八点闹钟、每月 10 号发工资”这类带日历语义的周期规则完全交由 `schedule` / `economy` 插件在触发回调时注册下一轮时间戳。这样内核保持零日历业务复杂度——是否认可？
2. **`event_journal` 热库记录粒度**：
   - 为避免每分钟的静默 `kernel.world.tick` 与 `kernel.span.pulse` 塞满磁盘（每天约 2880 条纯心跳），方案拟默认**仅持久化带状态/因果意义的事件**（所有 `IsVisibleToAi == true`、所有 `WakeupLevel != None`、以及 `SpanStarted / SpanCompleted / SpanInterrupted / IntentCommitted / TurnCompleted / Recovery*`，可通过配置开关开启全量脉冲调试记录）——是否符合你的审计预期？
3. **冷数据归档压缩格式**：
   - 在 .NET 9 基础类库（BCL）中原生内置了高性能 `GZipStream` 与 `BrotliStream`（无需引入第三方原生 C 库即可跨平台运行在 Windows 与 `192.168.31.109` Linux `linux-x64` 上）。冷盘归档文件采用标准 **`.jsonl.gz`（GZip 压缩 JSON Lines）** 是否合适？
