# `Avls.Kernel.Scheduling` 模块开发手册

- **模块分层**：Layer 1 - Scheduling（`Avls.Kernel.Scheduling`）
- **源码目录**：`src/Avls.Kernel/Scheduling/`（5 个手写 `.cs` 文件）
- **测试目录**：`tests/Avls.Kernel.Tests/Scheduling/SchedulingAndBoundaryPlannerTests.cs`
- **对应规范**：`docs/dev/coding_and_comment_standards.md` §6（G12 八要素活体开发手册）
- **架构决策参考**：`docs/architecture/layer1_decisions.md`（ADR-02、ADR-05、ADR-06 FIX-05/FIX-06、ADR-08）
- **版本基线**：`2026-12-05` · 分支 `kernel-redesign/layer1-r2` · 起始基线 `ec68cdc`（当前分支父提交 `a354b37`）

---

## 1. 模块定位与真实子组件依赖图

### 1.1 模块职责边界

`Avls.Kernel.Scheduling` 是 Layer 1 中语义失明、纯只读的**逻辑时间区间与推进边界规划层**，负责回答“在当前权威提交根 `CommitRoot` 与外部推进目标 `target` 之间，下一个严格正时长半开逻辑区间 `[Start, End)` 应停在哪里、由哪些来源重合触发、以及哪些离散边界协调器应当被激活（R05）”。

本模块严格遵守以下职责边界：

- **负责**：
  1. 定义严格正时长半开逻辑区间 `LogicalInterval` 及零异常、`Int128` 防溢出的非负时间差计算 `TryComputeNonNegativeSpan`。
  2. 定义不可伪造的边界来源句柄 `BoundarySourceId`、来源值对象 `BoundarySource`、来源类别 `BoundarySourceKind` 及重合来源归因对象 `BoundaryInfo`。
  3. 定义不可变的声明式选择性触发器 `BoundaryTrigger`（R05），支持按语义边界、来源类别、特定网格/预测源句柄、特定到期操作及扁平化 `AnyOf` 析取精准筛选协调器。
  4. 定义三类时间推进公开回调委托：`BoundaryPredictionProvider`、`IntervalEvolutionHandler`、`BoundaryCoordinatorHandler`，以及对应的冻结内部注册条目（含 `Int128` 固定采样网格求值 `FixedSamplingGridEntry`）。
  5. 提供冻结不可变的 `BoundaryPlanner`，综合 `CommitRoot.PendingWork`、固定采样网格、预测提供者与目标时刻，无副作用地选定最早合法边界并完成确定性归因。
- **不负责**：
  1. **不持有第二可变调度权威**，不维护运行期定时器队列；所有已安排工作均直接从 `CommitRoot.PendingWork` 只读窥视。
  2. **不直接打开或提交事务**，也不直接调用区间演化器或边界协调器（执行与根发布由 `Avls.Kernel.Runtime.RuntimeStepExecutor` 统一协调）。
  3. **不读取墙钟/日历/时区/随机数/外部 I/O**，不包含任何 L2/L3 或 Life Core 领域概念。
  4. **零依赖 `Avls.Kernel.Messaging` 与 `Avls.Kernel.Runtime`**，保持 `Avls.Kernel` 严格无环命名空间 DAG。

### 1.2 源码文件清单

| 文件路径 | 核心类型 / 枚举 / 委托 | 职责摘要 |
|---|---|---|
| `src/Avls.Kernel/Scheduling/LogicalInterval.cs` | `LogicalInterval` | 严格正时长半开区间 `[Start, End)` 与 `Int128` 防溢出 `TryComputeNonNegativeSpan` |
| `src/Avls.Kernel/Scheduling/BoundarySources.cs` | `BoundarySourceKind`、`BoundarySourceId`、`BoundarySource`、`BoundaryInfo` | 边界来源分类、作用域绑定句柄、重合来源值对象与归因容器 |
| `src/Avls.Kernel/Scheduling/BoundaryTrigger.cs` | `BoundaryTrigger`（内含私有 `TriggerKind`） | R05 声明式选择性触发器、去重与扁平化析取、作用域校验 |
| `src/Avls.Kernel/Scheduling/SchedulingDelegates.cs` | `BoundaryPredictionProvider`、`IntervalEvolutionHandler`、`BoundaryCoordinatorHandler`；内部 `FixedSamplingGridEntry`、`PredictionProviderEntry`、`IntervalEvolverEntry`、`BoundaryCoordinatorEntry` | 公开回调委托契约与装配期冻结调度条目（含 `Int128` 向下取整采样网格） |
| `src/Avls.Kernel/Scheduling/BoundaryPlanner.cs` | 内部 `BoundarySelectionStatus`、`BoundarySelectionResult`、`BoundaryPlanner` | 冻结预排序规划器与无副作用下一边界选择算法 |

### 1.3 真实子组件与跨层依赖图

下图同时体现编译期命名空间依赖方向（实线箭头）与运行期主要调用方向（标注动作）：

```mermaid
flowchart TD
    subgraph RT["Avls.Kernel.Runtime (上游调用方)"]
        RB["RuntimeBuilder"]
        KR["KernelRuntime"]
        RSE["RuntimeStepExecutor"]
    end

    subgraph SCH["Avls.Kernel.Scheduling (本模块)"]
        BP["BoundaryPlanner (internal)"]
        BSR["BoundarySelectionResult / BoundarySelectionStatus (internal)"]
        FSG["FixedSamplingGridEntry (internal)"]
        PPE["PredictionProviderEntry (internal)"]
        IEE["IntervalEvolverEntry (internal)"]
        BCE["BoundaryCoordinatorEntry (internal)"]
        DEL["BoundaryPredictionProvider / IntervalEvolutionHandler / BoundaryCoordinatorHandler"]
        BT["BoundaryTrigger"]
        BI["BoundaryInfo"]
        BS["BoundarySource / BoundarySourceId / BoundarySourceKind"]
        LI["LogicalInterval"]
    end

    subgraph TX["Avls.Kernel.Transactions"]
        CR["CommitRoot / PendingWorkIndex"]
        SRSV["ScopedReadOnlyStateView (internal)"]
        OT["OperationToken"]
        TC["TransactionContext / ParticipantResult"]
    end

    subgraph ST["Avls.Kernel.State"]
        RST["RuntimeScopeToken (internal) / RuntimeId"]
        PID["ParticipantId"]
        IRO["IReadOnlyStateView"]
        KPI["KernelProvenImmutableAttribute"]
    end

    subgraph PR["Avls.Kernel.Primitives"]
        LINST["LogicalInstant / NamespaceId / SymbolName"]
    end

    RB -->|"注册并校验 ValidateScope / 构造冻结"| BP
    RB -->|"签发句柄与条目"| FSG
    RB -->|"签发句柄与条目"| PPE
    RB -->|"构造条目"| IEE
    RB -->|"构造条目"| BCE
    RB -->|"ValidateScope"| BT

    KR -->|"预检 TryComputeNonNegativeSpan"| LI
    KR -->|"SelectNextBoundary"| BP
    RSE -->|"遍历 Evolvers 与 Coordinators"| BP
    RSE -->|"Trigger.Matches"| BT
    RSE -->|"读取 Interval / Sources / ToDiagnosticTags"| BI

    BP --> BSR
    BP --> FSG
    BP --> PPE
    BP --> IEE
    BP --> BCE
    BP --> BI
    BP --> LI
    BP -->|"只读窥视 / 前缀收集"| CR
    BP -->|"颁发临时只读视图"| SRSV

    BCE --> BT
    BCE --> DEL
    IEE --> DEL
    PPE --> DEL
    FSG --> BS
    PPE --> BS
    BT --> BI
    BT --> BS
    BT --> OT
    BT --> RST
    BI --> LI
    BI --> BS
    BS --> OT
    BS --> RST
    BS --> KPI
    BS --> LINST
    LI --> LINST
    LI --> KPI
    DEL --> IRO
    DEL --> TC
    IEE --> PID
    BCE --> PID
```

> **依赖自洽要点**：`Avls.Kernel.Messaging` 不在本模块依赖图中出现；`Scheduling` 与 `Messaging` 彼此零编译依赖，仅在 `Avls.Kernel.Runtime` 汇合。

---

## 2. 核心类型、枚举、字段不变式字典

### 2.1 公开值对象、类与枚举

| 类型与修饰符 | 成员 / 字段 | C# 类型 | 可读/写边界 | 合法值 / 默认值 / 不变式 | 溢出与失效语义 |
|---|---|---|---|---|---|
| `LogicalInterval`（`[KernelProvenImmutable] public readonly record struct`） | `Start` | `LogicalInstant` | 公开只读 | 构造器强制 `End > Start`；`default` 为 `LogicalInstant.Zero` | `default` 时长为 `TimeSpan.Zero`，**不构成**有效演化区间；调度器仅传递显式构造实例 |
| `LogicalInterval` | `End` | `LogicalInstant` | 公开只读 | 构造器强制 `End > Start` | `end <= start` 抛 `ArgumentException` |
| `LogicalInterval` | `Duration` | `TimeSpan` | 公开只读 | `End - Start`，有效实例严格 `> TimeSpan.Zero` 且 `<= TimeSpan.MaxValue` | 差值 `> long.MaxValue` 刻度时构造器经 `checked` 减法抛 `OverflowException`（如 `[long.MinValue, 0)`） |
| `BoundarySourceKind`（`public enum`） | `TargetTruncation` / `ScheduledWork` / `Prediction` / `SamplingGrid` | `int` 底层枚举 | 公开常量 | `0` / `1` / `2` / `3`；`default` 为 `TargetTruncation (0)` | 仅 `Prediction (2)` 与 `SamplingGrid (3)` 可签发 `BoundarySourceId` |
| `BoundarySourceId`（`[KernelProvenImmutable] public readonly record struct : IComparable<BoundarySourceId>`） | `Scope` | `RuntimeScopeToken?` | `internal readonly` 字段 | 有效句柄非 `null`；`default` 为 `null` | 跨实例即使 `RuntimeId` 相同，`ReferenceEquals(Scope, other.Scope)` 仍为 `false`（FIX-09） |
| `BoundarySourceId` | `Index` | `int` | `internal readonly` 字段 | 运行实例内跨 `SamplingGrid` 与 `Prediction` 共享的稠密非负注册索引（`>= 0`） | 负值在内部构造器抛 `ArgumentOutOfRangeException` |
| `BoundarySourceId` | `RuntimeId` | `RuntimeId` | 公开计算只读 | `Scope?.Id ?? default` | 未初始化返回 `default(RuntimeId)` |
| `BoundarySourceId` | `Kind` | `BoundarySourceKind` | 公开只读 | 有效句柄恒为 `Prediction` 或 `SamplingGrid` | 内部构造器拒绝 `TargetTruncation` / `ScheduledWork`（抛 `ArgumentException`） |
| `BoundarySourceId` | `Namespace` / `Name` | `NamespaceId` / `SymbolName` | 公开只读 | 必须满足 `IsValid == true`；仅用于诊断与分组，**不授予权限** | 内部构造器拒绝未初始化名称（抛 `ArgumentException`） |
| `BoundarySourceId` | `IsValid` | `bool` | 公开计算只读 | `Scope is not null && Index >= 0 && Kind is Prediction or SamplingGrid` | `default(BoundarySourceId).IsValid == false`；`ToString()` 返回 `"<uninitialized-boundary-source>"` |
| `BoundarySource`（`[KernelProvenImmutable] public readonly record struct`） | `Kind` | `BoundarySourceKind` | 公开只读 | `0..3`；`default` 等价于 `TargetTruncation()` | 私有构造器确保标签联合字段严格配对 |
| `BoundarySource` | `SourceId` | `BoundarySourceId?` | 公开只读 | 仅 `Kind` 为 `Prediction` 或 `SamplingGrid` 时非 `null` 且有效，其余为 `null` | 工厂方法校验 `id.IsValid && id.Kind == targetKind`，否则抛 `ArgumentException` |
| `BoundarySource` | `DueOperation` | `OperationToken?` | 公开只读 | 仅 `Kind == ScheduledWork` 时非 `null` 且有效，其余为 `null` | `ScheduledWork(op)` 校验 `op.IsValid`，否则抛 `ArgumentException` |
| `BoundaryInfo`（`public sealed class`） | `Interval` | `LogicalInterval` | 公开只读 | 严格正时长半开区间 `[root.Now, earliest)` | 仅由 `BoundaryPlanner` 内部构造，完全不可变 |
| `BoundaryInfo` | `Sources` | `ImmutableArray<BoundarySource>` | 公开只读 | 若传入 `default` 则规范化为 `Empty`；按确定性四段顺序排列（见 §3.2） | 完整保留同刻全部重合来源，不丢失归因 |
| `BoundaryInfo` | `IsTargetReached` | `bool` | 公开只读 | 当且仅当 `Interval.End == target` 时为 `true` | 与 `IsPureTruncation` 独立：语义边界恰落在 `target` 时 `IsTargetReached == true` 且 `IsPureTruncation == false` |
| `BoundaryInfo` | `IsPureTruncation` | `bool` | 公开只读 | `!hasSemanticSource`；仅在无网格、无预测、无到期工作命中终点时为 `true` | 为 `true` 时 `BoundaryTrigger.AnySemanticBoundary` 返回 `false` |
| `BoundaryTrigger`（`public sealed class`） | `AllBoundaries` / `AnySemanticBoundary` / `AnyScheduledWork` / `AnyPrediction` / `AnySamplingGrid` | `static BoundaryTrigger` | 公开只读单例 | 预构建不可变单例，无任何可变字段 | 零分配复用；已在 `ArchitectureBoundaryTests` 不可变静态白名单内 |
| `BoundaryTrigger` | `_triggerKind` | 私有 `TriggerKind` | 私有只读 | `All(0)` / `AnySemantic(1)` / `Kind(2)` / `Sources(3)` / `DueOperations(4)` / `CompositeAnyOf(5)` | 外部不可继承（`sealed`） |
| `BoundaryTrigger` | `_kindFilter` | `BoundarySourceKind` | 私有只读 | 仅 `_triggerKind == Kind` 时有效 | 其余分支为 `default` |
| `BoundaryTrigger` | `_sources` / `_operations` / `_children` | `ImmutableArray<...>` | 私有只读 | 构造时规范化 `IsDefault -> Empty`；`_sources` 与 `_operations` 保序去重；`_children` 扁平化至深度 1 且保留全部叶子 | `AnyOf` **故意不因包含 `AllBoundaries` 而折叠丢弃其他叶子**，确保 `ValidateScope` 不会漏检跨实例句柄 |

> **关于 `BoundarySourceId.Equals` 与 `CompareTo` 的精确差异**：
> `Equals`（`BoundarySources.cs:151-155`）基于 `ReferenceEquals(Scope, other.Scope)`，因此两个**不同**运行实例即使配置了相同的 `RuntimeId`、相同的 `Kind` 与 `Index`，其句柄 `Equals` 仍为 `false`（且 `GetHashCode` 使用 `RuntimeHelpers.GetHashCode(Scope!)`）。`CompareTo`（`BoundarySources.cs:169-194`）用于稳定全序排列，依次比较有效性（无效排前）、`RuntimeId`、`Kind`、`Index`；同一运行实例内 `CompareTo == 0` 与 `Equals == true` 完全等价，跨实例比较时不应以 `CompareTo == 0` 替代 `Equals` 或 `BelongsTo`。

> **`BoundarySource.ToDiagnosticTag()` 稳定输出格式**（`BoundarySources.cs:308-317`，`CultureInfo.InvariantCulture`）：
> - `TargetTruncation` → `"target"`
> - `ScheduledWork` → `"work:{op.Namespace}/{op.Name}@{op.TargetParticipant.Token}"`（无效回退 `"work:<invalid>"`）
> - `SamplingGrid` → `"grid:{id.Namespace}/{id.Name}#{id.Index}"`（无效回退 `"grid:<invalid>"`）
> - `Prediction` → `"prediction:{id.Namespace}/{id.Name}#{id.Index}"`（无效回退 `"prediction:<invalid>"`）

### 2.2 公开委托契约

| 委托名 | 签名 | 执行约束与生命周期 |
|---|---|---|
| `BoundaryPredictionProvider` | `delegate LogicalInstant? BoundaryPredictionProvider(IReadOnlyStateView state, LogicalInstant horizon)` | 纯函数、只读、短时同步、确定性；`state` 仅在本次同步调用期间有效，返回后 `finally` 中立即失效（逃逸访问抛 `InvalidOperationException`）。返回值必须为 `null` 或严格满足 `state.Instant < t <= horizon` |
| `IntervalEvolutionHandler` | `delegate ParticipantResult IntervalEvolutionHandler(TransactionContext context, LogicalInterval interval, BoundaryInfo boundary)` | 同步执行于边界事务阶段 A；`context.CurrentInstant == interval.End`；写入仅作用于私有草稿 |
| `BoundaryCoordinatorHandler` | `delegate ParticipantResult BoundaryCoordinatorHandler(TransactionContext context, BoundaryInfo boundary)` | 同步执行于边界事务阶段 B（R05）；仅当 `Trigger.Matches(boundary) == true` 时才被调用；`context.CurrentInstant == boundary.Interval.End` |

### 2.3 内部调度条目与规划结果

| 内部类型 | 核心成员 | 合法值与排序/不变式 |
|---|---|---|
| `BoundarySelectionStatus` | `Selected(0)`、`InvalidPrediction(1)`、`ProviderFaulted(2)`、`SpanOverflow(3)` | 规划失败时不修改任何 `CommitRoot` |
| `BoundarySelectionResult` | `Status`、`Boundary`、`FaultingSource`、`Exception`、`Diagnostic` | `Status == Selected` 时 `Boundary` 非空、其余为 `null`；`InvalidPrediction` / `ProviderFaulted` 时 `FaultingSource` 非空；`ProviderFaulted` 时 `Exception` 非空 |
| `FixedSamplingGridEntry` | `Id`、`Anchor`、`Interval` | `Id.IsValid && Id.Kind == SamplingGrid`；`Interval > TimeSpan.Zero`；网格点集合为 `Anchor + k * Interval (k ∈ ℤ)` |
| `PredictionProviderEntry` | `Id`、`Order`、`RegistrationIndex`、`Handler` | `Id.IsValid && Id.Kind == Prediction`；`RegistrationIndex >= 0`；`Handler != null` |
| `IntervalEvolverEntry` | `Order`、`RegistrationIndex`、`Name`、`Participant`、`Handler` | `RegistrationIndex >= 0`；`Name.IsValid`、`Participant.IsValid`；`Handler != null` |
| `BoundaryCoordinatorEntry` | `Order`、`RegistrationIndex`、`Name`、`Participant`、`Trigger`、`Handler` | `RegistrationIndex >= 0`；`Name.IsValid`、`Participant.IsValid`；`Trigger != null`、`Handler != null` |
| `BoundaryPlanner` | `Empty`、`_grids`、`_predictions`、`Evolvers`、`Coordinators` | 构造期经 `NormalizeAndSort` 拒绝空元素并预排序：`_grids` 按 `Id.Index` 升序；`_predictions`、`Evolvers`、`Coordinators` 按 `(Order, RegistrationIndex)` 升序 |

---

## 3. 核心算法、并发线程安全、生命周期、回滚与复杂度

### 3.1 `Int128` 固定采样网格算法（FIX-06 / F11）

定义在 `src/Avls.Kernel/Scheduling/SchedulingDelegates.cs:108-140` 的 `FixedSamplingGridEntry.ComputeNext(now, horizon)` 负责求解满足 `now < g <= horizon` 且 `g = Anchor + k * Interval (k ∈ ℤ)` 的最小网格点 `g`：

1. **空区间短路**：若 `horizon <= now`，半开区间 `(now, horizon]` 为空，直接返回 `null`。
2. **宽整数差值防溢出**：将 `diff = (Int128)now.Ticks - (Int128)Anchor.Ticks` 与 `step = (Int128)Interval.Ticks`（构造期保证 `step > 0`）提升至 .NET 9 内置 `Int128`。即使 `now = long.MaxValue`、`Anchor = long.MinValue`，`diff` 仍精确落在 `[-2^64 + 1, 2^64 - 1]` 内，绝不触发 `Int64` 减法溢出。
3. **数学向下取整除法**：C# 的 `/` 运算符对负数**向零截断**（例如 `(-5) / 10 == 0` 而非 `-1`），会令 `now < Anchor` 时错过 `0` 号网格点。算法先计算 `q = diff / step`、`r = diff % step`，当 `r < 0` 时执行 `q -= 1`，得到严格数学向下取整商：
   - `q = floor((now - Anchor) / step)`
   - 统一保证 `q * step <= diff < (q + 1) * step` 在正坐标、负坐标、正/负相位锚点下全部成立。
4. **下一严格大于 `now` 的网格点与上界检验**：令 `nextTicks = (Int128)Anchor.Ticks + (q + 1) * step`。由于 `now.Ticks < nextTicks <= now.Ticks + step < 2^64`，`Int128` 绝不会溢出；若 `nextTicks > long.MaxValue`，说明不存在可由 `LogicalInstant` 表示的后续网格点，返回 `null`。
5. **截断判断**：若 `candidate = new LogicalInstant((long)nextTicks) <= horizon` 则返回 `candidate`，否则返回 `null`。
6. **非重锚定不变式（F11）**：`Anchor` 在装配期冻结后永不更改，因此单次 `AdvanceTo(30)` 与分段 `AdvanceTo(3 -> 7 -> 10 -> 14 -> 22 -> 29 -> 30)` 命中完全相同的网格刻点 `{10, 20, 30}`，绝不因调用方分段截断而产生相位漂移。

同理，`LogicalInterval.TryComputeNonNegativeSpan`（`LogicalInterval.cs:76-105`）也在 `Int128` 域中计算 `diff = (Int128)end.Ticks - (Int128)start.Ticks`，在 `end < start` 或 `diff > long.MaxValue` 时返回 `false` 与文化无关诊断文本，避免依赖异常控制流。

### 3.2 固定 `horizon = target` 边界规划算法（FIX-05）

定义在 `src/Avls.Kernel/Scheduling/BoundaryPlanner.cs:133-308` 的 `BoundaryPlanner.SelectNextBoundary(root, target)` 严格只读、无副作用：

```mermaid
flowchart TD
    S0["入口校验: target > root.Now (否则抛 ArgumentException)"]
    S1{"TryComputeNonNegativeSpan(root.Now, target)"}
    ERR_SPAN["返回 SpanOverflow (Diagnostic = spanError)"]
    S2["earliest = target"]
    S3["O(log N) 窥视 PendingWork.TryPeekEarliestActive; 若 now < t < earliest 则更新 earliest"]
    S4["按注册序求值全部 FixedSamplingGridEntry.ComputeNext(now, target), 缓存并更新 earliest"]
    S5["按 (Order, RegistrationIndex) 求值全部 PredictionProviderEntry, 统一传入固定 horizon = target"]
    S5V["颁发独立 ScopedReadOnlyStateView, finally 立即 Invalidate()"]
    ERR_FAULT{"回调抛异常?"}
    RET_FAULT["返回 ProviderFaulted (FaultingSource + Exception)"]
    ERR_RANGE{"predicted 非空且 (predicted <= now 或 predicted > target)?"}
    RET_INV["返回 InvalidPrediction (FaultingSource, 绝不静默截断)"]
    S6["按四段确定性顺序收集 earliest 重合来源: SamplingGrid -> Prediction -> ScheduledWork -> TargetTruncation"]
    S7["isPureTruncation = !hasSemanticSource; isTargetReached = (earliest == target)"]
    S8["构造 LogicalInterval(now, earliest) 与 BoundaryInfo, 返回 Selected"]

    S0 --> S1
    S1 -->|"false"| ERR_SPAN
    S1 -->|"true"| S2
    S2 --> S3 --> S4 --> S5 --> S5V --> ERR_FAULT
    ERR_FAULT -->|"是"| RET_FAULT
    ERR_FAULT -->|"否"| ERR_RANGE
    ERR_RANGE -->|"是"| RET_INV
    ERR_RANGE -->|"否, 合法则更新 earliest"| S6
    S6 --> S7 --> S8
```

**为何必须固定 `horizon = target` 而不在循环中收缩为 `earliest`（ADR-06 FIX-05）**：
假设调用方执行 `AdvanceTo(20)`，存在定时器或更早提供者命中 `T = 5`，而预测提供者 `P1` 正确预测其阈值在 `T = 10`（严格满足 `now < 10 <= 20`）。若在循环中途把 `horizon` 收缩为当前 `earliest = 5`，则 `P1` 返回 `10` 会被误判为 `> horizon` 进而触发 `InvalidPrediction` 假故障，导致模型合法性错误地依赖注册顺序或无关定时器/网格。固定传入 `horizon = target` 后，所有提供者都在统一的 `(root.Now, target]` 契约下校验合法性，再统一取 `min` 得到 `earliest = 5`；只有真正返回 `<= root.Now` 或 `> target` 的违规提供者才会被判定为 `InvalidPrediction`。

**确定性重合来源归因顺序（`BoundaryInfo.Sources`）**：
1. **`SamplingGrid`**：按 `BoundarySourceId.Index` 升序（注册序）收集所有 `gridCandidates[i] == earliest` 的网格。
2. **`Prediction`**：按 `(Order, RegistrationIndex)` 升序收集所有 `predictionCandidates[i] == earliest` 的预测源。
3. **`ScheduledWork`**：调用 `root.PendingWork.CollectDueOperationsAtEarliest(earliest)`，仅扫描有序树中 `EffectiveAt == earliest` 的前缀节点并按 `WorkOrderKey` 首次出现顺序去重。
4. **`TargetTruncation`**：当且仅当 `earliest == target` 时附加于末尾。

> 若前 3 类语义来源至少命中 1 项，则 `hasSemanticSource = true`，因此 `IsPureTruncation = false`——即便此时 `earliest == target`（`IsTargetReached = true`），语义边界也绝不会被误判为纯截断边界。

### 3.3 R05 选择性触发匹配（`BoundaryTrigger`）

`BoundaryTrigger` 通过声明式过滤将未匹配协调器直接拦截在派发循环之外：

- **去重策略**：`OnSources` 与 `OnDueOperations` 在输入数组长度 `<= 8` 时使用线性 `builder.Contains` 避免 `HashSet` 堆分配；长度 `> 8` 时自动切换为 `HashSet` 保序去重。
- **扁平化析取（`AnyOf`）**：展平任意嵌套深度的 `CompositeAnyOf` 为单层 `_children` 数组（若仅剩 1 个叶子则直接返回该叶子），保证 `Matches` 与 `ValidateScope` 的递归深度恒为 **O(1)**（最多 1 层组合）。同时故意保留全部叶子节点（不做 `AllBoundaries` 吸收折叠），防止嵌套 `AnyOf(AllBoundaries, OnSources(foreignGrid))` 绕过跨实例句柄校验。
- **匹配语义**：
  - `AllBoundaries` → 恒 `true`（含纯截断边界）。
  - `AnySemanticBoundary` → `!boundary.IsPureTruncation`。
  - `AnyScheduledWork` / `AnyPrediction` / `AnySamplingGrid` → `boundary.HasKind(_kindFilter)`。
  - `OnSources(...)` → 任一 `source` 满足 `boundary.HasSource(source)`。
  - `OnDueOperations(...)` → 任一 `op` 满足 `boundary.HasDueOperation(op)`。
  - `AnyOf(...)` → 任一 `child` 满足 `child.Matches(boundary)`（短路求值）。

### 3.4 二阶段边界事务与跨层协作

虽然 `Scheduling` 本身不执行回调，但它的冻结输出直接驱动 `RuntimeStepExecutor.ExecuteBoundaryAdvance`（`src/Avls.Kernel/Runtime/RuntimeStepExecutor.cs:594-720`）与 `KernelRuntime.AdvanceTo` 的两阶段因果推进：

```mermaid
flowchart LR
    subgraph P1["阶段 1: 单一原子边界事务 (CommitKind.TimeAdvance, baseMicrostep = 0)"]
        A["阶段 A: 全部 IntervalEvolverEntry 按 (Order, RegistrationIndex) 执行"]
        B["阶段 B: 遍历 BoundaryCoordinatorEntry - Trigger.Matches 为 false 时跳过零派发"]
        C["阶段 C: FinalizeRoot - 先全部全局最终约束, 再 R06 状态变化路由"]
        PUB["原子 PublishRoot: Now = End, CurrentMicrostep = 0, SameInstantWorkCount = 0; 成功后更新遥测计数"]
        A --> B --> C --> PUB
    end

    subgraph P2["阶段 2: 抵达时刻 End 的离散工作排空"]
        M0["既有到期工作 (microstep = 0), 按 OrderSequence 升序逐项独立事务提交"]
        M1["边界与工作派生的同刻后续 (microstep = 1), 不抢占 microstep = 0"]
        M0 --> M1
    end

    RB["任一阶段拒绝 / 预算耗尽 / 异常 / 毒化 -> 整体丢弃草稿, CommitRoot 与边界遥测计数零变更"]

    PUB --> M0
    A -.->|"Reject / Fault"| RB
    B -.->|"Reject / Fault"| RB
    C -.->|"Reject / Fault"| RB
```

- **微步骤不抢占规则**：边界事务以 `effectiveInstant = boundary.Interval.End`、`baseMicrostep = 0` 开启 `TransactionSession`。边界内通过 `ctx.Defer(..., effectiveAt: null | End)` 或 R06 规则派生的同刻后续工作自动获得 `microstep = checked(0 + 1) = 1`，严格排在原本已定于 `End` 的 `microstep = 0` 到期工作之后。
- **未匹配协调器零派发**：在 `RuntimeStepExecutor.ExecuteBoundaryAdvance`（第 650–656 行）中，若 `coordinator.Trigger.Matches(boundary)` 返回 `false`，直接 `localSkipped++` 并 `continue`，不会调用 `session.ExecuteTopLevel` 也不会触发委托。
- **遥测仅在提交后更新**：`localDispatches`、`localSkipped`、`TotalBoundariesExecuted` 与 `SourceTriggerCounts` 仅在 `_publishRoot` 成功后累加；边界事务被拒绝或故障回滚时不会污染统计。

### 3.5 并发线程安全、生命周期与回滚语义

- **线程安全与不可变性**：`LogicalInterval`、`BoundarySourceId`、`BoundarySource`、`BoundaryInfo`、`BoundaryTrigger`、`BoundaryPlanner` 及四个 `*Entry` 类型在构造完成后全部深度不可变，无任何可变实例或静态字段；多线程并发读取完全安全。
- **单写者执行前提**：`BoundaryPlanner.SelectNextBoundary` 仅由 `KernelRuntime` 的单逻辑写者调用。每次调用预测提供者均新建 `ScopedReadOnlyStateView`（`ownerThreadId = Environment.CurrentManagedThreadId`、`reader: null`、`onViolation: null`），并在 `finally` 中调用 `view.Invalidate()`；若回调将其缓存逃逸或跨线程读取，将立即抛出 `InvalidOperationException`。
- **生命周期**：
  1. 装配期：通过 `RuntimeBuilder.RegisterFixedGrid` / `RegisterPredictionProvider` / `RegisterIntervalEvolver` / `RegisterBoundaryCoordinator` 签发句柄并执行 `trigger.ValidateScope(_scope)`。
  2. 冻结期：`RuntimeBuilder.Build()` 构造并预排序唯一 `BoundaryPlanner` 实例，此后不可增删修改。
  3. 运行期：每个正时长边界重算所有网格与预测提供者（当前不做增量失效缓存，保证零陈旧预测风险）。
- **回滚语义**：
  - 规划失败（`SpanOverflow`、`InvalidPrediction`、`ProviderFaulted`）发生在开启 `TransactionSession` 之前，原 `CommitRoot` 与序号计数器纹丝不动。
  - 边界事务阶段 A/B/C 被拒绝、超预算或故障时，私有 `TransactionDraft` 整体丢弃，`Now`、`Revision`、`State`、`PendingWork`、`LatestFacts` 及 `LastOrderSequence` 均保持推进前值；**例外**：事务内已通过 `ctx.Defer` 签发的 `WorkId.IssuanceSerial` 遵循 R01 永不回收复用。

### 3.6 时间与空间复杂度

记号：`G` = 固定采样网格数，`P` = 预测提供者数，`N` = 当前活跃待处理工作数，`K` = 恰好在 `earliest` 到期的工作项数，`K_u` = 其中去重后的操作数，`S` = `BoundaryInfo.Sources.Length`，`E` = 演化器数，`C` = 协调器数，`T_pred` = 单次预测回调耗时。

| 操作 | 时间复杂度 | 空间复杂度 | 备注 |
|---|---|---|---|
| `new LogicalInterval(start, end)` | O(1) | O(1) | `checked` 刻度减法 |
| `LogicalInterval.TryComputeNonNegativeSpan` | O(1) | O(1) | `Int128` 减法，零异常分配（成功路径） |
| `FixedSamplingGridEntry.ComputeNext` | O(1) | O(1) | `Int128` 除余与向下取整 |
| `new BoundaryPlanner(...)` | O(G log G + P log P + E log E + C log C) | O(G + P + E + C) | 仅装配冻结执行一次 |
| `BoundaryPlanner.SelectNextBoundary` | O(log N + G + P · T_pred + K log N) | O(G + P + S + K_u) | 正常 `AdvanceTo` 已排空 `<= now` 工作，前缀扫描仅遍历 `K` 条到期项；`_byId[id]` 为 `ImmutableDictionary` 查找 O(log N) |
| `BoundaryTrigger.OnSources` / `OnDueOperations` | `len <= 8`: O(len^2)（最多 64 次比较）；`len > 8`: O(len) 期望 | O(len) | `len <= 8` 零 `HashSet` 分配 |
| `BoundaryTrigger.AnyOf` | O(L)（`L` 为展平后总叶子数） | O(L) | 树深度恒 `<= 1` |
| `BoundaryTrigger.Matches` | `All`/`AnySemantic`: O(1)；`Kind`: O(S)；`Sources`/`DueOperations`: O(\|filter\| · S)；`AnyOf`: O(∑ 子项) | O(1) | 短路求值 |
| `BoundaryInfo.HasSource` / `HasKind` / `HasDueOperation` | O(S) | O(1) | 线性扫描小规模 `ImmutableArray` |
| `BoundaryInfo.ToDiagnosticTags` | O(S) | O(S) | 生成 `CommitRecord.BoundarySourceTags` |

---

## 4. 公开接口签名及返回/异常/拒绝/故障矩阵

### 4.1 公开接口签名汇总

```csharp
// LogicalInterval.cs
public readonly record struct LogicalInterval
{
    public LogicalInterval(LogicalInstant start, LogicalInstant end);
    public LogicalInstant Start { get; }
    public LogicalInstant End { get; }
    public TimeSpan Duration { get; }
    public static bool TryComputeNonNegativeSpan(LogicalInstant start, LogicalInstant end, out TimeSpan span, out string error);
    public override string ToString();
}

// BoundarySources.cs
public enum BoundarySourceKind { TargetTruncation = 0, ScheduledWork = 1, Prediction = 2, SamplingGrid = 3 }

public readonly record struct BoundarySourceId : IComparable<BoundarySourceId>
{
    public RuntimeId RuntimeId { get; }
    public BoundarySourceKind Kind { get; }
    public NamespaceId Namespace { get; }
    public SymbolName Name { get; }
    public bool IsValid { get; }
    public bool Equals(BoundarySourceId other);
    public override int GetHashCode();
    public int CompareTo(BoundarySourceId other);
    public override string ToString();
}

public readonly record struct BoundarySource
{
    public BoundarySourceKind Kind { get; }
    public BoundarySourceId? SourceId { get; }
    public OperationToken? DueOperation { get; }
    public static BoundarySource TargetTruncation();
    public static BoundarySource ScheduledWork(OperationToken operation);
    public static BoundarySource Prediction(BoundarySourceId id);
    public static BoundarySource SamplingGrid(BoundarySourceId id);
    public string ToDiagnosticTag();
    public override string ToString();
}

public sealed class BoundaryInfo
{
    public LogicalInterval Interval { get; }
    public ImmutableArray<BoundarySource> Sources { get; }
    public bool IsTargetReached { get; }
    public bool IsPureTruncation { get; }
    public bool HasSource(BoundarySourceId sourceId);
    public bool HasKind(BoundarySourceKind kind);
    public bool HasDueOperation(OperationToken operation);
    public ImmutableArray<string> ToDiagnosticTags();
}

// BoundaryTrigger.cs
public sealed class BoundaryTrigger
{
    public static BoundaryTrigger AllBoundaries { get; }
    public static BoundaryTrigger AnySemanticBoundary { get; }
    public static BoundaryTrigger AnyScheduledWork { get; }
    public static BoundaryTrigger AnyPrediction { get; }
    public static BoundaryTrigger AnySamplingGrid { get; }
    public static BoundaryTrigger OnSources(params BoundarySourceId[] sources);
    public static BoundaryTrigger OnDueOperations(params OperationToken[] operations);
    public static BoundaryTrigger AnyOf(params BoundaryTrigger[] triggers);
    public bool Matches(BoundaryInfo boundary);
}

// SchedulingDelegates.cs
public delegate LogicalInstant? BoundaryPredictionProvider(IReadOnlyStateView state, LogicalInstant horizon);
public delegate ParticipantResult IntervalEvolutionHandler(TransactionContext context, LogicalInterval interval, BoundaryInfo boundary);
public delegate ParticipantResult BoundaryCoordinatorHandler(TransactionContext context, BoundaryInfo boundary);
```

> 配套装配入口位于 `Avls.Kernel.Runtime.RuntimeBuilder`：`RegisterFixedGrid`、`RegisterPredictionProvider`、`RegisterIntervalEvolver`、`RegisterBoundaryCoordinator`（详见 `docs/dev/runtime_dev_doc.md` §4）。

### 4.2 返回 / 异常 / 拒绝 / 背压 / 故障矩阵

| 类别 | 触发入口与场景 | 返回值 / 异常 | 对 `CommitRoot` 与遥测的影响 |
|---|---|---|---|
| **幂等 / 无副作用空操作** | `LogicalInterval.TryComputeNonNegativeSpan(t, t, ...)` | 返回 `true`，`span = TimeSpan.Zero`，`error = ""` | 无副作用 |
| **幂等 / 无副作用空操作** | `BoundaryInfo.HasSource(default)` / `HasDueOperation(default)` / 未命中 | 返回 `false` | 无副作用 |
| **幂等 / 无副作用空操作** | `BoundaryTrigger.Matches(boundary)` 未匹配（如纯截断遇 `AnySemanticBoundary`） | 返回 `false`；协调器跳过不调用 | `TotalCoordinatorSkipped` 仅在边界提交成功后累加 |
| **幂等 / 无副作用空操作** | `BoundaryInfo.ToDiagnosticTags()` 当 `Sources.IsEmpty` | 返回 `ImmutableArray<string>.Empty` | 零分配 |
| **幂等 / 无副作用空操作** | 预测提供者返回 `null` 或 `FixedSamplingGridEntry.ComputeNext` 在 `(now, horizon]` 无网格点 | 返回 `null`（不产生候选边界） | 无副作用 |
| **前置条件失败（契约异常）** | `new LogicalInterval(start, end)` 当 `end <= start` | 抛 `ArgumentException` | 未构造对象 |
| **前置条件失败（契约异常）** | `new LogicalInterval(start, end)` 当 `end - start > TimeSpan.MaxValue` | 抛 `OverflowException` | 未构造对象 |
| **前置条件失败（契约异常）** | `BoundarySource.ScheduledWork(default)` / `Prediction(wrongOrInvalid)` / `SamplingGrid(wrongOrInvalid)` | 抛 `ArgumentException` | 未构造对象 |
| **前置条件失败（契约异常）** | `BoundaryTrigger.OnSources` / `OnDueOperations` / `AnyOf` 传入 `null` | 抛 `ArgumentNullException` | 未构造对象 |
| **前置条件失败（契约异常）** | `BoundaryTrigger.OnSources` / `OnDueOperations` / `AnyOf` 传入空数组、无效句柄或 `null` 子元素 | 抛 `ArgumentException` | 未构造对象 |
| **前置条件失败（契约异常）** | `BoundaryTrigger.Matches(null!)` | 抛 `ArgumentNullException` | 无副作用 |
| **前置条件失败（契约异常）** | `RuntimeBuilder.RegisterFixedGrid` 当 `interval <= TimeSpan.Zero` | 抛 `ArgumentOutOfRangeException` | 未注册 |
| **前置条件失败（契约异常）** | `RuntimeBuilder.RegisterFixedGrid` / `RegisterPredictionProvider` 重复 `(Kind, Ns, Name)` | 抛 `InvalidOperationException` | 未注册 |
| **前置条件失败（契约异常）** | `RuntimeBuilder.RegisterBoundaryCoordinator` 传入未初始化或跨实例句柄（含嵌套 `AnyOf` 内部叶子） | `ValidateScope` 抛 `InvalidOperationException` | 未注册 |
| **非法推进目标** | `TryComputeNonNegativeSpan(now, target)` 返回 `false`（`target < now` 或跨度 `> TimeSpan.MaxValue`） | 规划器返回 `SpanOverflow`；`AdvanceTo` 返回 `AdvanceStatus.InvalidTarget` | 根与版本完全不变，无 `CommitRecord` |
| **正常业务拒绝** | `IntervalEvolutionHandler` / `BoundaryCoordinatorHandler` 返回 `ParticipantResult.Reject(...)`，或全局最终约束返回 `ValidationResult.Reject(...)` | `AdvanceTo` 返回 `AdvanceStatus.Rejected`（携带 `RejectionReason`） | 整体回滚私有草稿，根与边界遥测计数完全不变（已发行 `WorkId` 序号不回收） |
| **背压 / 预算耗尽** | 边界事务内 `Defer` / `RecordFact` / `TryCandidate` / `Invoke` 触发单事务预算，或达到 `MaxBoundariesPerAdvance` | `AdvanceTo` 返回 `AdvanceStatus.BudgetExhausted`（事务内超限附带 `boundary.budget_exhausted` 或 `budget.{BudgetKind}`） | 触发该步草稿完整回滚；先前已提交边界保留 |
| **运行 / 模型故障** | 预测提供者返回 `t <= root.Now` 或 `t > target` | `BoundarySelectionStatus.InvalidPrediction` → `AdvanceTo` 返回 `AdvanceStatus.Faulted`（`Failure.Code = "scheduling.invalid_prediction"`） | 绝不静默截断；原根完全不变，不进入 `RuntimeStatus.Faulted` |
| **运行 / 模型故障** | 预测提供者抛出未处理异常 | `BoundarySelectionStatus.ProviderFaulted` → `AdvanceTo` 返回 `AdvanceStatus.Faulted`（`Failure.Code = "scheduling.provider_fault"`） | 临时视图已失效；原根完全不变 |
| **运行 / 模型故障** | 演化器 / 协调器抛异常或会话毒化（越权、跨线程、逃逸帧、数值溢出） | `AdvanceTo` 返回 `AdvanceStatus.Faulted`（`Failure.Code = "boundary.fault"` 或 `"numeric.overflow"`） | 整体丢弃草稿；原根与边界遥测计数不变 |
| **运行 / 模型故障** | 边界事务启动时 `Revision == long.MaxValue` | 捕获 `OverflowException` → `RuntimeStatus.Faulted`，`AdvanceTo` 返回 `AdvanceStatus.Faulted`（`Failure.Code = "runtime.revision_overflow"`） | 保留原 `CommitRoot` 逐字段不变 |
| **运行 / 视图逃逸** | 在 `BoundaryPredictionProvider` 返回后或跨线程访问捕获的 `IReadOnlyStateView` | 抛 `InvalidOperationException` | 只读视图已失效，无法读取 |

---

## 5. 语义失明与层级依赖自检

### 5.1 编译期依赖核查（实测源码 `using` 清单）

| 源文件 | 全部 `using` 指令 | 是否引用 `Messaging` / `Runtime` |
|---|---|---|
| `src/Avls.Kernel/Scheduling/LogicalInterval.cs` | `System.Globalization`、`Avls.Kernel.Primitives`、`Avls.Kernel.State` | 否 |
| `src/Avls.Kernel/Scheduling/BoundarySources.cs` | `System.Collections.Immutable`、`System.Globalization`、`System.Runtime.CompilerServices`、`Avls.Kernel.Primitives`、`Avls.Kernel.State`、`Avls.Kernel.Transactions` | 否 |
| `src/Avls.Kernel/Scheduling/BoundaryTrigger.cs` | `System.Collections.Immutable`、`System.Globalization`、`Avls.Kernel.State`、`Avls.Kernel.Transactions` | 否 |
| `src/Avls.Kernel/Scheduling/SchedulingDelegates.cs` | `Avls.Kernel.Primitives`、`Avls.Kernel.State`、`Avls.Kernel.Transactions` | 否 |
| `src/Avls.Kernel/Scheduling/BoundaryPlanner.cs` | `System.Collections.Immutable`、`System.Globalization`、`Avls.Kernel.Primitives`、`Avls.Kernel.Transactions` | 否 |

- **项目级依赖**：`src/Avls.Kernel/Avls.Kernel.csproj` 仅面向 `net9.0`，**零 `<ProjectReference>`、零第三方 `<PackageReference>`**；`Directory.Build.props` 全局启用 `Nullable=enable`、`TreatWarningsAsErrors=true`、`GenerateDocumentationFile=true`。
- **静态可变状态**：仅含 `BoundaryPlanner.Empty` 与 `BoundaryTrigger` 的 5 个只读不可变静态单例，全部位于 `ArchitectureBoundaryTests.IsAllowedImmutableStaticFieldType` 白名单内。

### 5.2 语义失明与纯净性证据

- **零墙钟 / 随机数 / I/O / 网络 / 告警抑制**：5 个文件均不含 `DateTime.Now`、`DateTimeOffset.Now`、`TimeProvider`、`System.Random`、`System.IO`、`System.Net`、`#pragma warning disable`、`ISimulationClock`。
- **零 L2 / L3 / Life Core 领域词**：不含 `Avls.Legacy`、`Avls.Life`、`Attention`、`Cognition`、`Emotion`、`Maslow`、`Interoception`、`Body`、`LifeCore`、`ResourcePlan`、`Thermal`、`Cooling`、`DeviceDemo`、`OwnsTopic`。
- **文化无关性**：所有诊断字符串均通过 `string.Create(CultureInfo.InvariantCulture, ...)` 格式化。
- **`Environment.CurrentManagedThreadId` 使用说明**：仅出现在 `BoundaryPlanner.cs:197`，用于向 `ScopedReadOnlyStateView` 绑定当前逻辑写者线程 ID 以阻止跨线程逃逸读取，绝不参与任何边界时刻计算或排序决策。
- **自动化守护**：由 `tests/Avls.Kernel.Tests/Runtime/ArchitectureBoundaryTests.cs` 的 5 项测试（源码词法扫描 + 反射类型图校验 + 禁词扫描 + 零可变静态字段 + Primitives 5 文件冻结）持续强制约束。

---

## 6. 最小可编译接入示例

以下示例严格使用仓库现有公开 API（对应 `Avls.Kernel` 实际签名），演示固定采样网格、边界预测提供者、连续区间演化、R05 选择性边界协调（跳过纯截断边界）以及边界派生同刻 `microstep = 1` 后续工作：

```csharp
using Avls.Kernel.Messaging;
using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.Scheduling;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

public static class SchedulingMinimalExample
{
    public static void Run()
    {
        var ns = new NamespaceId("sample.scheduling");
        var builder = new RuntimeBuilder(new RuntimeOptions
        {
            InitialInstant = LogicalInstant.Zero,
        });

        var actor = builder.RegisterParticipant(ns, new SymbolName("actor"));
        var owner = builder.RegisterOwner(ns, new SymbolName("state_owner"), actor);
        var level = builder.RegisterDirectState(owner, new SymbolName("level"), 0L);
        var sampleHits = builder.RegisterDirectState(owner, new SymbolName("sample_hits"), 0);

        // 1. 注册外部到期命令与内部延迟后续命令。
        var dueCmd = builder.RegisterCommand<Unit>(
            ns,
            new SymbolName("due_event"),
            actor,
            (_, _) => CommandResult.Accept());

        var followUpCmd = builder.RegisterCommand<string>(
            ns,
            new SymbolName("follow_up"),
            actor,
            (_, _) => CommandResult.Accept(),
            allowExternalSubmission: false,
            allowedDeferredCallers: [actor]);

        // 2. 注册锚定 LogicalInstant.Zero、步长 10 ticks 的固定采样网格（分段推进不重锚定）。
        BoundarySourceId grid = builder.RegisterFixedGrid(
            ns,
            new SymbolName("grid_10"),
            anchor: LogicalInstant.Zero,
            interval: TimeSpan.FromTicks(10));

        // 3. 注册纯只读边界预测提供者（level 以 2/tick 增长，预测到达 16 的时刻 T = 8）。
        //    horizon 固定为调用方传入的 target，须返回 null 或满足 (view.Instant, horizon]。
        BoundarySourceId thresholdPred = builder.RegisterPredictionProvider(
            ns,
            new SymbolName("level_reaches_16"),
            (view, horizon) =>
            {
                var current = view.Read(level);
                if (current >= 16)
                {
                    return null;
                }

                var remainingTicks = (16 - current + 1) / 2;
                var predicted = new LogicalInstant(checked(view.Instant.Ticks + remainingTicks));
                return predicted <= horizon ? predicted : null;
            });

        // 4. 注册连续区间权威演化器（每次正时长推进 [Start, End) 均执行）。
        builder.RegisterIntervalEvolver(
            new SymbolName("linear_growth"),
            actor,
            (ctx, interval, _) =>
            {
                var next = checked(ctx.ReadBefore(level) + 2L * interval.Duration.Ticks);
                ctx.Write(level, next);
                return ParticipantResult.Accept();
            });

        // 5. 注册 R05 选择性边界协调器：仅在 grid、thresholdPred 或 dueCmd 命中时调用，纯截断边界直接跳过。
        BoundaryTrigger selectiveTrigger = BoundaryTrigger.AnyOf(
            BoundaryTrigger.OnSources(grid, thresholdPred),
            BoundaryTrigger.OnDueOperations(dueCmd.Token));

        builder.RegisterBoundaryCoordinator(
            new SymbolName("on_semantic_boundary"),
            actor,
            selectiveTrigger,
            (ctx, boundary) =>
            {
                if (boundary.HasSource(grid))
                {
                    ctx.Write(sampleHits, ctx.ReadCurrent(sampleHits) + 1);
                }

                if (boundary.HasSource(thresholdPred))
                {
                    // 边界内同刻 Defer 自动落入 microstep = 1，不抢占既有 microstep = 0 到期工作。
                    ctx.Defer(followUpCmd, "threshold_crossed");
                }

                return ParticipantResult.Accept();
            });

        using KernelRuntime runtime = builder.Build();
        _ = runtime.SubmitCommand(dueCmd, Unit.Value, effectiveAt: new LogicalInstant(15));

        // 分段推进至 T = 4：纯目标截断边界，协调器跳过（TotalCoordinatorSkipped == 1）。
        AdvanceReceipt trunc = runtime.AdvanceTo(new LogicalInstant(4));
        _ = trunc.Commits[0].IsPureTruncationBoundary; // true

        // 继续推进至 T = 20：依次经过 8(prediction)、10(grid)、15(due_event)、20(grid + target)。
        AdvanceReceipt full = runtime.AdvanceTo(new LogicalInstant(20));
        if (full.Status == AdvanceStatus.Completed)
        {
            StateSnapshot snap = runtime.GetSnapshot();
            RuntimeDiagnosticsSnapshot diag = runtime.GetDiagnostics();
            _ = (snap.Read(level), snap.Read(sampleHits), diag.TotalCoordinatorDispatches, diag.TotalCoordinatorSkipped);
        }
    }
}
```

---

## 7. 单元/集成/反例测试覆盖矩阵

> **执行状态声明**：以下映射真实存在的测试类、方法名与行号，已由主控统一执行 `dotnet build -c Release -warnaserror`（0 警告 0 错误）与 `dotnet test`（全量 `364/364` 通过），且 §6 最小示例已实测零警告编译通过；最终 HEAD SHA 与完整证据见 [`layer1_execution_report.md`](./layer1_execution_report.md)。

### 7.1 模块单元测试与反例测试（`tests/Avls.Kernel.Tests/Scheduling/SchedulingAndBoundaryPlannerTests.cs`）

共 **13 个测试方法**（10 个 `[Fact]` + 3 个 `[Theory]` 含 27 组 `[InlineData]`，合计 37 个用例）：

| 测试方法名 | 行号 | 类型 / 用例数 | 关联编号 | 覆盖契约 / 反例证据 |
|---|---|---|---|---|
| `LogicalInterval_EnforcesStrictPositiveOrderAndExactDuration` | L29 | `[Fact]` | — | 正时长/跨零/`TimeSpan.MaxValue` 精确构造；拒绝零时长、负时长（`ArgumentException`）与 `Int64` 溢出跨度（`OverflowException`） |
| `LogicalInterval_TryComputeNonNegativeSpan_HandlesValidNegativeAndOverflowCleanly` | L55 | `[Fact]` | — | 零跨度、正跨度、最大跨度无异常返回 `true`；负跨度与 `[long.MinValue, 0]` / `[long.MinValue, long.MaxValue]` 返回 `false` 且诊断非空 |
| `FixedSamplingGridEntry_ComputeNext_HandlesPositiveNegativeAndShiftedAnchors` | L111 | `[Theory]` (20) | FIX-06 | 正坐标、负坐标、正/负非零相位锚点、截断上界与 `horizon <= now` 下的数学向下取整除法 |
| `FixedSamplingGridEntry_ExtremeInt64Coordinates_NeverOverflows` | L132 | `[Fact]` | FIX-06 | `long.MinValue` / `long.MaxValue` 跨端坐标与 `TimeSpan.MaxValue` 超大步长零溢出；拒绝 `<= 0` 步长（`ArgumentOutOfRangeException`） |
| `FixedSamplingGrid_SegmentedAdvanceTo_DoesNotReanchor` | L172 | `[Fact]` | F11 | 单次 `AdvanceTo(30)` 与 7 段不规则分段推进命中完全相同网格点 `{10, 20, 30}` 及 `SourceTriggerCounts` |
| `CoincidingBoundarySources_AllRecordedInDeterministicOrder_AndNotPureTruncation` | L221 | `[Fact]` | SP03 / F08 / R05 | 网格、预测（逆注册 `order`）、外部输入与定时器同刻重合：`Sources` 严格按 `SamplingGrid -> Prediction -> ScheduledWork -> TargetTruncation` 排列、`IsPureTruncation == false`、与 `CommitRecord.BoundarySourceTags` 一致 |
| `PureTruncationBoundary_SetsIsPureTruncation_AndSkipsSemanticAndSourceCoordinators` | L306 | `[Fact]` | R05 / G06 | 纯目标截断仅派发 `AllBoundaries`，跳过其余 6 类语义/来源/操作协调器；核对 `TotalCoordinatorDispatches == 1`、`TotalCoordinatorSkipped == 6`、`BoundarySourceTags == ["target"]` |
| `TwoPhaseBoundaryAndMicrosteps_ExecutesInStrictDeterministicOrderWithoutPreemption` | L396 | `[Fact]` | F08 / F09 / R05 | 严格验证 `evolver -> coordinator -> final constraint -> work(microstep=0) -> follow_up(microstep=1)`，边界派生与工作派生均不抢占剩余 `microstep = 0` 工作 |
| `CancelledScheduledWork_BeforeBoundary_PreventsBoundaryAndExecution` | L509 | `[Fact]` | — | 边界前取消外部工作与参与者延迟定时器后，两者既不形成语义边界也不执行，最终退化为纯截断边界 |
| `PredictionProvider_FixedHorizonEqualsTarget_SelectsEarlierTimerWithoutFalseFault` | L568 | `[Fact]` | FIX-05 | `target = 20` 且存在 `T = 5` 定时器时，提供者始终收到 `horizon = 20`，返回 `T = 10` 不误报假故障，依次经过 `5 -> 10 -> 20` |
| `PredictionProvider_InvalidOrThrowing_ReturnsFaultedWithoutMutatingRoot` | L619 | `[Theory]` (4) | R05 | 反例：`equal_now` / `before_now` / `after_target`（`scheduling.invalid_prediction`）与 `throws`（`scheduling.provider_fault`）均返回 `Faulted`、提交根零变更、逃逸 `IReadOnlyStateView` 访问抛 `InvalidOperationException` |
| `BoundaryAdvance_RejectionAtAnyStage_RollsBackCompletely` | L679 | `[Theory]` (3) | — | 反例：`evolver` / `coordinator` / `constraint` 任一阶段拒绝均整体回滚状态、延迟工作与事实，提交根与边界遥测计数零变更 |
| `BoundaryTrigger_ScopeValidationAndMatching_WorksAccurately` | L741 | `[Fact]` | R05 / FIX-09 | 反例：空数组、无效句柄、`null` 子项、同 `RuntimeId` 跨实例句柄（直接与嵌套 `AnyOf`）均拒绝；验证 `OnDueOperations`、`OnSources` 与展平 `AnyOf` 精确命中 |

### 7.2 跨模块集成与架构守护测试

| 测试类与文件 | 代表测试方法 | 关联编号 | 覆盖重点 |
|---|---|---|---|
| `ArchitectureBoundaryTests`（`tests/Avls.Kernel.Tests/Runtime/ArchitectureBoundaryTests.cs`） | `SourceFiles_FollowStrictAcyclicNamespaceDependencyDag`、`CompiledAssemblyTypes_FollowStrictAcyclicNamespaceDependencyDag`、`ProductionKernelSources_ContainZeroForbiddenSemanticOrImpureTokens`、`KernelAssembly_HasZeroMutableStaticFields` | G11 / ADR-02 | `Scheduling` 零引用 `Messaging`/`Runtime`、零禁词、零可变静态字段 |
| `MultiScaleAndLoadVerificationTests`（`tests/Avls.Kernel.Tests/Scenarios/MultiScaleAndLoadVerificationTests.cs`） | `MultiScaleSelectiveBoundary_OneFullLogicalHour_SkipsUnmatchedCoordinators`、`IntervalEvolvers_CommutativeIndependentVsCoupledJoint_BehaveDeterministically` | G06 / R05 | 1 逻辑小时多尺度（1s/1m/1h）网格与半秒纯截断分段等价性；低频协调器仅派发 1 次而非 3600 次 |
| `DeviceControlScenarioTests`（`tests/Avls.Kernel.Tests/Scenarios/DeviceControlScenarioTests.cs`） | `SegmentedAdvanceEquivalence_SingleVsUniformAndIrregularSplits`、`BaselineAutonomousTrajectory_MatchesReferenceSpecification` | F08 / F11 | 参考应用单次推进与均匀/不规则分段推进轨迹等价性 |

---

## 8. 版本演进记录

| 日期 | 分支 / 基线 | 变化原因 | 影响范围 | 相对 L1 R1 的迁移与兼容说明 |
|---|---|---|---|---|
| `2026-12-05` | `kernel-redesign/layer1-r2` · 基线 `ec68cdc`（分支父提交 `a354b37`） | Layer 1 第二轮独立重开发（`D2-L1-R2`）：落地 R05 声明式选择性边界协调、消除预测 `horizon` 收缩假故障（FIX-05）与网格 `Int64` 截断/溢出（FIX-06）、巩固无环命名空间 DAG（ADR-02）与同 `RuntimeId` 作用域隔离（FIX-09） | 新增并冻结 `src/Avls.Kernel/Scheduling/` 全部 5 个生产文件及 `tests/Avls.Kernel.Tests/Scheduling/SchedulingAndBoundaryPlannerTests.cs`；同步建立本八要素活体手册 | **不兼容旧时钟/旧全量回调**：移除旧 `ISimulationClock` / `ManualSimulationClock` 概念；边界协调器必须显式传入 `BoundaryTrigger`（若需兼容每边界必调语义，显式使用 `BoundaryTrigger.AllBoundaries`）；预测提供者须遵循固定 `horizon = target` 的 `(state.Instant, horizon]` 严格契约（越界即 `Faulted`，不再静默截断）；`BoundarySourceId` 仅能由 `RuntimeBuilder` 签发且禁止跨实例复用 |
