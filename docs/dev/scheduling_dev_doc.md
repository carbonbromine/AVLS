# Runtime.Scheduling 模块开发手册（K1）

- **模块路径**：`src/Avls.Kernel/Runtime/Scheduling/`
- **命名空间**：`Avls.Kernel.Runtime.Scheduling`
- **所属层级**：K1（`Simulation Runtime`）
- **状态**：Kernel R3.1 已实现并通过 Release 零警告编译（`-warnaserror`）

---

## 1. 模块定位与真实子组件依赖图

`Runtime.Scheduling` 负责正时间推进前的边界规划与调度委托定义：定义纯边界预测委托 `BoundaryPredictor`、正区间演化委托 `IntervalEvolutionHandler`、可选末端协调委托 `BoundaryCoordinationHandler`、预测候选值对象 `PredictionCandidate`，以及执行全量重算、预测器所有者鉴权（R31-A05）、重入投毒防线（R31-F04）与非短路候选校验的 `BoundaryPlanner`。本模块仅依赖 K0（`Primitives`、`State`、`Transactions`）、`Runtime.Dispatch` 与 BCL，对 `Runtime.Execution` 零反向依赖。

```mermaid
flowchart TD
    subgraph K0_D["K0 & Runtime.Dispatch"]
        PR["Primitives: LogicalInstant / LogicalInterval / OwnerId / TransactionToken / CapabilityAccessModes"]
        ST["State: IReadOnlyStateView"]
        TR["Transactions: CommitRoot / ScopedReadOnlyStateView / TransactionContext / ICallbackScopeTracker"]
        DP["Dispatch: TransactionHandle / TransactionRegistry / ExportEntry"]
    end
    subgraph RS["Avls.Kernel.Runtime.Scheduling"]
        PC["PredictionCandidate"]
        SD["SchedulingDelegates: BoundaryPredictor / IntervalEvolutionHandler / BoundaryCoordinationHandler / Registered*"]
        BP["BoundaryPlanner / ValidatedPredictionAction / BoundarySelectionResult"]

        PC --> DP
        PC --> PR
        SD --> PC
        SD --> ST
        SD --> TR
        BP --> PC
        BP --> SD
        BP --> DP
        BP --> TR
    end
    RS --> K0_D
```

---

## 2. 核心类型、枚举与字段不变式字典

| 类型 | 类别 / 关键字段 | 合法值与核心不变式 | 读写与生命周期边界 |
|---|---|---|---|
| `PredictionCandidate` | `public readonly struct`；`At`、`Token`、`RawArgs`、`ProvidedArgsType`、`RejectionPolicyOverride`、`_handleTypeValid` | 仅通过 `PredictionCandidate.Create<TArgs, TResult>(...)` 构造；`IsValid` 要求句柄与泛型参数匹配 | 仅作单轮边界临时候选，绝不进入永久 `PendingWorkIndex` |
| `BoundaryPredictor` | 公共委托 | `(IReadOnlyStateView state, LogicalInstant now, LogicalInstant horizon) -> IEnumerable<PredictionCandidate>` | 纯只读；每轮使用独立 `ScopedReadOnlyStateView(owner, threadId)` 并压入 `ICallbackScopeTracker` 重入防线，返回后立即弹出并吊销 |
| `IntervalEvolutionHandler` | 公共委托 | `(TransactionContext context, LogicalInterval interval) -> void` | 每次正区间 `[From, To)` 恰调用一次，应读取 `Before` 计算增量 |
| `BoundaryCoordinationHandler` | 公共委托 | `(TransactionContext context, LogicalInterval interval) -> void` | 可选末端协调阶段（依 D05），在演化与同刻预测动作之后运行 |
| `BoundaryPlanner` | `internal sealed`；`_scope`、`_transactionRegistry`、`_predictors`、`_callbackScopeTracker` | `horizon = min(target, earliestScheduledWork)`；全量评估全部预测器与全部候选，无提前短路 | 任意预测器异常、返回 `null`、视图越权/逃逸、同线程重入、未授权候选或非法参数均返回 `BoundarySelectionKind.Faulted` |
| `ValidatedPredictionAction` | `internal sealed record` | `PredictorOwner`、`Token`、`FrozenArgs`、`EffectiveRejectionPolicy`、`IsPublicCrossOwner`、`ExportEntry` | 记录预测器真实所有者及跨所有者公开预测标记，供 `StepExecutor` 在边界内执行与可用性复核 |

---

## 3. 核心算法、线程安全与复杂度

- **全量非短路边界选择与预测器所有者鉴权（`BoundaryPlanner.SelectNextBoundary`）**：
  1. **视野上限计算**：查询 `beforeRoot.PendingWork.TryPeekEarliest`，取 `horizon = min(target, earliestPending.DueAt)`。
  2. **无预测器快路**：若 `_predictors.Count == 0`，直接返回 `Selected(horizon, [])`。
  3. **逐预测器受限只读重算 + 重入防线**：按装配注册顺序遍历全部 `RegisteredPredictor`，每次构造绑定到 `entry.Owner` 与当前线程的 `ScopedReadOnlyStateView`，并调用 `_callbackScopeTracker?.PushScope(ex => violationMessage ??= ex.Message)`；在 `finally` 中必执行 `PopScope()` 与 `scopedView.Invalidate()`，确保预测器即便捕获非法重入异常也无法继续推进（R31-F04）。
  4. **全量候选验证与预测器所有者授权（F14 + R31-A05 + R31-D08）**：
     - 即使先前已发现更早候选，也绝不对后续预测器或候选提前短路；
     - 校验 `IsValid`、同作用域、`At > Now && At <= horizon`；
     - 调用 `_transactionRegistry.TryValidateAndFreezePredictionArgsForOwner(predictorOwner, ...)` 核验：
       - 目标事务开放 `TransactionPermissions.Predictable`；
       - 若 `predictorOwner == target.Owner`（预测器触发自身事务）：直接通过静态鉴权；
       - 若 `predictorOwner != target.Owner`（跨所有者预测）：目标**必须已显式导出**且拥有针对 `CallerPrincipal.FromOwner(predictorOwner)` 的**显式 `CapabilityAccessModes.Predict` 授权**（`ExportVisibility.RuntimeOwners` **不会**自动开放跨所有者 `Predict`）；同时要求目标默认拒绝策略为 `RejectionPolicy.Consumable`，且禁止候选通过 `RejectionPolicyOverride` 覆写为 `MustSucceed`；
       - 冻结并隔离 `RawArgs`。
  5. **同刻确定性归并（D03）**：按 `(predictorRegistrationOrder, returnOrder)` 稳定追加至 `coincidentActions`。
- **与 `StepExecutor` 协同的跨所有者公开预测安全跳过（R31-D08）**：
  - 在时间边界提交会话内，全部 `IntervalEvolutionHandler` 执行完毕之后、执行每一条 `ValidatedPredictionAction` 之前，若 `prediction.IsPublicCrossOwner && prediction.ExportEntry is not null`，`StepExecutor` 基于最新草稿 `CurrentState` 调用 `EvaluateAvailability(..., CapabilityAccessModes.Predict, ...)`：
    - 若可用性谓词发生协议违规（异常/越权/重入），抛异常投毒整条时间边界进入 `Faulted`；
    - 若谓词正常返回 `false`（演化后该跨所有者公开能力已不可用），**安全跳过该预测动作**并在回执诊断中记录跳过说明，绝不把正常不可用升格为整条时间边界故障。
- **并发安全性**：`BoundaryPlanner` 仅在单逻辑驱动者步进期间访问不可变 `CommitRoot` 与冻结注册表；全模块零可变静态字段。
- **时间与空间复杂度**：设预测器数量为 `P`、总候选数为 `C`，每轮规划为 `O(log N + P + C)`。

---

## 4. 公开接口与返回/异常矩阵

| 公开入口 / 行为 | 正常行为 | 故障 / 违规语义 | 说明 |
|---|---|---|---|
| `PredictionCandidate.Create<TArgs, TResult>` | 构造值对象，保存原始参数与静态类型 | 若传入 `default` 句柄，`IsValid == false`，由 `BoundaryPlanner` 拦截报 `Faulted` | 候选自身构造不抛异常，统一由规划器做全量裁决 |
| `BoundaryPredictor` 返回 `null`、抛异常或同线程重入 | — | 整轮边界规划返回 `Faulted`，`Now` 保持不变 | 经 `ICallbackScopeTracker` 拦截，即使捕获异常也必故障 |
| `BoundaryPredictor` 候选 `At <= Now` 或 `At > horizon` | — | 返回 `Faulted`，阻止零时长死循环或越界跳过已安排工作 | 满足 F14 |
| `BoundaryPredictor` 候选指向无权访问的私有/跨所有者事务或非法 `MustSucceed` 覆写 | — | 返回 `Faulted`（R31-A05 / R31-D08） | 跨所有者预测须显式 `GrantAccess(..., Predict)` 且目标为 `Consumable` |
| 跨所有者公开预测在边界演化后动态不可用 | 安全跳过该预测动作，继续提交该时间边界 | 若可用性谓词本身抛异常/越权则仍进 `Faulted` | 满足 R31-D08，避免正常不可用误伤时间边界 |
| `BoundaryPredictor` 保存视图并在返回后调用 | — | `ScopedReadOnlyStateView` 已失效，触发 `InvalidOperationException` 并记作故障 | 满足 F24 |

---

## 5. 语义失明与层级依赖自检

- **源码路径**：`src/Avls.Kernel/Runtime/Scheduling/*.cs`（共 3 个 `.cs` 文件：`BoundaryPlanner.cs`、`PredictionCandidate.cs`、`SchedulingDelegates.cs`）。
- **依赖验证**：仅引入 `Avls.Kernel.Foundation.Primitives`、`Avls.Kernel.Foundation.State`、`Avls.Kernel.Foundation.Transactions`、`Avls.Kernel.Runtime.Dispatch` 与 BCL；零引用 `Runtime.Execution`。
- **静态自检**：无固定采样网格、无微步优先级、无预测缓存/依赖图、无可变静态字段、无墙钟或业务领域词汇。

---

## 6. 最小可编译接入示例

以下示例使用 R3.1 真实 API 注册演化回调、显式声明 `TransactionPermissions.Predictable` 的边界事务以及纯预测器：

```csharp
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using Avls.Kernel.Runtime.Scheduling;

static void ConfigureScheduling(KernelRuntimeBuilder builder)
{
    var owner = builder.RegisterOwner(new NamespaceId("sim.core"), new SymbolName("tank"));
    var levelKey = builder.RegisterState(owner, new SymbolName("level"), 0L);

    var onThreshold = builder.RegisterTransaction<Unit>(
        owner,
        new NamespaceId("sim.core"),
        new SymbolName("on_threshold"),
        (ctx, _) => ctx.Write(levelKey, 100L),
        TransactionPermissions.Predictable);

    builder.RegisterEvolution(owner, (ctx, interval) =>
    {
        var before = ctx.ReadBefore(levelKey);
        ctx.Write(levelKey, before + interval.Duration.Ticks);
    });

    builder.RegisterPrediction(owner, (state, now, horizon) =>
    {
        var current = state.Read(levelKey);
        if (current < 100L)
        {
            var eta = now + TimeSpan.FromTicks(100L - current);
            if (eta > now && eta <= horizon)
            {
                return [PredictionCandidate.Create(eta, onThreshold, Unit.Value)];
            }
        }

        return [];
    });
}
```

---

## 7. 测试覆盖矩阵

| 覆盖目标 | 对应验收编号 | 实际测试落地位置 | 当前证据状态 |
|---|---|---|---|
| `09:00 -> 09:10` 预测与安排交错边界 | F11 | `tests/Avls.Kernel.Tests/Runtime/Scheduling/BoundaryPlannerTests.cs` | 已实现并通过 `dotnet test` |
| 状态变化后重算预测、旧候选失效 | F12 | `tests/Avls.Kernel.Tests/Runtime/Scheduling/BoundaryPlannerTests.cs` | 已实现并通过 `dotnet test` |
| 同刻预测固定顺序、不短路拦截后段非法候选（`<= Now`、`> horizon`、错 `TArgs`、跨实例句柄） | F13 / F14 | `tests/Avls.Kernel.Tests/Runtime/Scheduling/BoundaryPlannerTests.cs` | 已实现并通过 `dotnet test` |
| 只读视图无写能力、失效逃逸与越权读取故障 | F24 | `tests/Avls.Kernel.Tests/Runtime/Scheduling/BoundaryPlannerTests.cs` | 已实现并通过 `dotnet test` |
| 预测器所有者权限校验、跨所有者公开预测 `Consumable` 约束与边界演化后动态不可用安全跳过 | R31-A05 / R31-D08 / R31-F04 | `BoundaryPlannerTests.cs`、`DispatchTests.cs`、`RuntimeExecutionTests.cs` | 随 R3.1 统一鉴权与边界调度测试验证 |

---

## 8. 版本演进记录

- **2026-12-07（R3 M2 / P2）**：全新实现 `Runtime.Scheduling` 3 个核心文件，建立基于 `horizon = min(target, earliestWork)` 的全量重算与非短路候选校验机制。
- **2026-12-07（R3.1 升级）**：
  1. `BoundaryPlanner` 接入 `ICallbackScopeTracker` 线程级重入投毒防线（R31-F04），并升级为调用 `TryValidateAndFreezePredictionArgsForOwner` 执行预测器所有者鉴权（R31-A05）；
  2. `ValidatedPredictionAction` 扩展记录 `PredictorOwner`、`IsPublicCrossOwner` 与 `ExportEntry`，配合 `StepExecutor` 实现跨所有者公开预测的显式 `Predict` Grant、`Consumable` 策略强制与演化后动态不可用安全跳过（R31-D08）。
