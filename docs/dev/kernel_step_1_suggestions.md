# Kernel Step 1 Suggestion：EventKernelSubsystem 职责纯化与装配简化建议

> **提案状态**：已应用并验收完成（2026-12-02）  
> **涉及模块**：`Avls.Kernel` (`src/Avls.Kernel/Events/Ticking/`、`EventKernelSubsystem.cs`、`EventKernelOptions.cs`、`Contracts/FactEvent.cs`) 及配套测试 `tests/Avls.Kernel.Tests`  
> **关联文档**：[`docs/dev/event_system_dev_doc.md`](./event_system_dev_doc.md)

---

## 背景与核心定位确认

`EventKernelSubsystem` 的设计定位是**事件微内核子系统的顶层门面聚合根与生命周期容器（Facade & Composition Root）**：
- 它的服务对象是上层宿主（`Avls.Host`）、内核内部跨子系统流转与插件引导器（而非直接作为业务插件 SDK 暴露）；
- 它应严格聚焦于**组件装配、回环接线（`SetWakeupSink`）、统一只读门面暴露、故障审计汇集与逆序生命周期释放（`Dispose`）**，保持职责干净、边界纯粹，避免混入运行期核心编排逻辑或过度膨胀的构造入口。

---

## 建议 1：将 `TickWorldAsync` 从 `EventKernelSubsystem` 剥离为独立世界时间推进驱动器

### 1.1 现状问题
在当前 [`EventKernelSubsystem.cs`](../../src/Avls.Legacy.M1/Events/EventKernelSubsystem.cs) 中：
- 约 90% 的代码为构造/工厂装配、组件属性暴露、故障队列查询与 `Dispose()` 资源托管；
- 唯独末尾包含运行期核心驱动方法 `TickWorldAsync(double deltaMinutes, CancellationToken)`（负责拨动 `ManualSimulationClock` -> 发布 `kernel.world.tick` -> 推进 `SpanManager.AdvanceTimeAsync`）。
- 将“静态装配容器”与“动态世界推进编排引擎”混在同一个类里，违背单一职责原则（SRP）；未来接入持久化定时闹钟表（`Storage`）与停机时间缺口恢复（`GapRecoveryPolicy`）时，还会进一步把 `EventKernelSubsystem` 推向上帝类（God Class）。

### 1.2 优化方案
1. **抽取独立世界推进驱动器**：
   - 新增专门的抽象接口与实现类（建议命名：`IWorldTickDriver` / `WorldTickDriver`，或 `IWorldSimulationStepper`），放在 `Avls.Kernel.Events`（或独立时间推进子目录）下；
   - 仅注入最小必要依赖：`(ISimulationClock clock, IFactEventBus factBus, ISpanManager spanManager)`；
   - 承接 `WorldTickDeltaMinutesPayloadKey = "delta_minutes"` 常量与 `TickWorldAsync(double deltaMinutes, CancellationToken)` 方法，完整保留现有的三步严格因果顺序：
     1. 若 `Clock is ManualSimulationClock` 则先 `Advance` 对齐时钟；
     2. 广播静默 `kernel.world.tick` 驱动插件后台算术演化；
     3. 调用 `SpanManager.AdvanceTimeAsync` 结算持续进程脉冲与自然完工唤醒。
2. **门面类回归纯净**：
   - `EventKernelSubsystem` 移除 `TickWorldAsync` 方法与 `WorldTickDeltaMinutesPayloadKey` 常量；
   - 在装配阶段实例化 `WorldTickDriver`，通过只读属性（如 `public IWorldTickDriver WorldTicker { get; }`）挂在门面上统一暴露；
   - 未来扩展“定时闹钟扫描”“宕机追帧恢复”时全部演进在驱动器内部，完全不污染 `EventKernelSubsystem`。

### 1.3 变更影响点
- `src/Avls.Kernel/Events/`：新增 `IWorldTickDriver.cs`、`WorldTickDriver.cs`（或合并单文件视代码量而定），精简 `EventKernelSubsystem.cs`；
- `tests/Avls.Kernel.Tests/`：将 `kernel.TickWorldAsync(...)` 迁移为 `kernel.WorldTicker.TickWorldAsync(...)`（并补充针对 `WorldTickDriver` 的独立单元测试）；
- `docs/dev/event_system_dev_doc.md`：同步更新分层架构图、文件清单与 API 字典。

---

## 建议 2：大幅简化 `EventKernelSubsystem` 的构造函数与静态工厂重载

### 2.1 现状问题
当前 [`EventKernelSubsystem.cs`](../../src/Avls.Legacy.M1/Events/EventKernelSubsystem.cs) 共存在 **3 个构造函数 + 3 个静态工厂 = 6 个创建入口**：
1. 8 参公开全显式构造函数；
2. 3 必填 + 4 可选参数的半自动装配构造函数；
3. 9 参 `private` 内部构造函数（多一个 `recordedFaults` 参数）；
4. `CreateDefault(ISimulationClock?, EventKernelOptions?)`；
5. `CreateDefault(clock, debounceWindow, maxBatchWait, monitorOptions, inboxOptions, namespaceWeights, faultObserver)`（与第 4 个存在大段重复装配代码）；
6. `CreateWithBusFactories(...)`。

问题在于：
- 两个 `CreateDefault` 重复编写了几乎相同的组件初始化与接线逻辑，后续新增组件（如上面的 `WorldTickDriver`）时极易漏改其中一条路径；
- 公开构造函数 2 与工厂方法职责重叠，且只在传入 `BlindFactEventBus` 时隐式接线，增加了调用方的理解成本。

### 2.2 优化方案
1. **收敛构造函数**：
   - 仅保留 **1 个公开全量 DI 构造函数**（接收全部核心组件接口，适用于外部 DI 容器与全量 Mock 单元测试）以及 **1 个内部/私有委托构造**（仅供工厂注入内部 `recordedFaults` 队列）；
   - 移除 3 必填 + 4 可选参数的半自动公开构造函数，避免“部分传参、部分隐式 new”的模糊装配语义。
2. **统一 `CreateDefault` 单一真值装配路径**：
   - 收敛为唯一核心静态工厂：`CreateDefault(ISimulationClock? clock = null, EventKernelOptions? options = null)`；
   - 删去散装 7 参数的 `CreateDefault` 重载（若为了单元测试极简调用，可在 `EventKernelOptions` 上提供静态预设，例如 `EventKernelOptions.DeterministicTest` 或 `EventKernelOptions.WithZeroDebounce()`，统一复用同一份装配代码）；
   - 将 `EventKernelOptions` 补齐 `SchmittMonitorOptions` / `CognitiveInboxOptions` 映射，消除两套配置并存。
3. **保留自定义总线扩展点（单一入口）**：
   - `CreateWithBusFactories(...)` 内部改为统一消费 `EventKernelOptions` 并委派到精简后的核心构造路径，专门服务于装饰器总线或自定义 `IFactEventBus` / `IIntentHookBus` 场景。

---

## 附注：面向后续 M2（`Hosting/`）的权限边界备忘

- 本次重构确立 `EventKernelSubsystem` 为**宿主与内核内部使用的顶层门面**，后续开发 `Hosting/` 层时，业务插件应通过引导器注入受限的 `IPluginContext`（绑定自身 `NamespaceId`），**不可直接持有 `EventKernelSubsystem`**，以免暴露 `WorldTicker`、`ICognitiveInbox`、`UrgencyCalibrator.SetNamespaceWeight` 与 `Dispose`。
- 届时建议顺带将 `ISpanManager` 在 `IPluginContext` 层裁剪为插件侧窄接口（仅暴露查询、启动、优雅早退），将 `AdvanceTimeAsync`、`SuspendForDecisionAsync`、`PreemptHardAsync` 严格收归内核内部使用。

---

## 本轮更新实施验收清单

- [x] 拆分 `IWorldTickDriver` / `WorldTickDriver`，从 `EventKernelSubsystem` 移除 `TickWorldAsync` 与 `WorldTickDeltaMinutesPayloadKey`
- [x] 收敛 `EventKernelSubsystem` 构造函数与 `CreateDefault` 工厂重载，消除重复装配代码
- [x] 在 `EventKernelOptions` 补充确定性测试快捷预设（替代散装参数重载）
- [x] 迁移 `tests/Avls.Kernel.Tests` 调用点并补齐 `WorldTickDriver` 单元测试
- [x] 执行 `dotnet build -warnaserror` 与 `dotnet test` 验证零警告全绿通过
- [x] 同步更新 `docs/dev/event_system_dev_doc.md` 分层图、文件表与 API 说明

> **实施落地补充说明（2026-12-02）**：
> - `IWorldTickDriver` / `WorldTickDriver` 落地于独立子目录 `src/Avls.Kernel/Events/Ticking/`，内部引入 `SemaphoreSlim(1, 1)` 单步推进串行门控以防止多线程并发调用时出现跳帧或时钟/脉冲乱序，并实现 `IDisposable` 纳入 `EventKernelSubsystem.Dispose()` 逆序释放链；
> - 标准载荷键常量已下沉至 Layer 1 `FactEvent.cs` 的 `KernelTopics.WorldTickDeltaMinutesPayloadKey = "delta_minutes"`（`WorldTickDriver.DeltaMinutesPayloadKey` 直接引用该常量）；
> - `EventKernelSubsystem` 公开 DI 构造函数中的 `WakeupArbiter` 参数与公开属性同步升级为接口 `IWakeupArbiter`，`CreateDefault` 与 `CreateWithBusFactories` 统一经内部单一真值装配函数 `AssembleCore(...)` 构建。
