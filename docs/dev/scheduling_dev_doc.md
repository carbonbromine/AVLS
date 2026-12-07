# Runtime.Scheduling 模块开发手册（K1）

- **模块路径**：`src/Avls.Kernel/Runtime/Scheduling/`
- **命名空间**：`Avls.Kernel.Runtime.Scheduling`
- **所属层级**：K1（`Simulation Runtime`）
- **状态**：M2 已实现并通过 Release 零警告编译（`-warnaserror`）

---

## 1. 模块定位与真实子组件依赖图

`Runtime.Scheduling` 负责正时间推进前的边界规划与调度委托定义：定义纯边界预测委托 `BoundaryPredictor`、正区间演化委托 `IntervalEvolutionHandler`、可选末端协调委托 `BoundaryCoordinationHandler`、预测候选值对象 `PredictionCandidate`，以及执行全量重算与非短路候选校验的 `BoundaryPlanner`。本模块仅依赖 K0（`Primitives`、`State`、`Transactions`）、`Runtime.Dispatch` 与 BCL，对 `Runtime.Execution` 零反向依赖。

```mermaid
flowchart TD
    subgraph K0_D[K0 & Runtime.Dispatch]
        PR[Primitives: LogicalInstant / LogicalInterval / TransactionToken]
        ST[State: IReadOnlyStateView]
        TR[Transactions: CommitRoot / ScopedReadOnlyStateView / TransactionContext]
        DP[Dispatch: TransactionHandle / TransactionRegistry]
    end
    subgraph RS[Avls.Kernel.Runtime.Scheduling]
        PC[PredictionCandidate]
        SD[SchedulingDelegates: BoundaryPredictor / IntervalEvolutionHandler / BoundaryCoordinationHandler]
        BP[BoundaryPlanner / ValidatedPredictionAction / BoundarySelectionResult]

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
| `BoundaryPredictor` | 公共委托 | `(IReadOnlyStateView state, LogicalInstant now, LogicalInstant horizon) -> IEnumerable<PredictionCandidate>` | 纯只读；每轮使用独立 `ScopedReadOnlyStateView(owner, threadId)`，返回后立即吊销 |
| `IntervalEvolutionHandler` | 公共委托 | `(TransactionContext context, LogicalInterval interval) -> void` | 每次正区间 `[From, To)` 恰调用一次，应读取 `Before` 计算增量 |
| `BoundaryCoordinationHandler` | 公共委托 | `(TransactionContext context, LogicalInterval interval) -> void` | 可选末端协调阶段（依 D05），在演化与同刻预测动作之后运行 |
| `BoundaryPlanner` | `internal sealed`；`_scope`、`_transactionRegistry`、`_predictors` | `horizon = min(target, earliestScheduledWork)`；全量评估全部预测器与全部候选，无提前短路 | 任意预测器异常、返回 `null`、视图越权/逃逸或非法候选均返回 `BoundarySelectionKind.Faulted` |
| `ValidatedPredictionAction` | `internal sealed record` | `Token`、已冻结 `FrozenArgs`、`EffectiveRejectionPolicy` | 仅存放已校验且入参冻结完毕的同刻预测动作 |

---

## 3. 核心算法、线程安全与复杂度

- **全量非短路边界选择算法（`BoundaryPlanner.SelectNextBoundary`）**：
  1. **视野上限计算**：查询 `beforeRoot.PendingWork.TryPeekEarliest`，取 `horizon = min(target, earliestPending.DueAt)`。
  2. **无预测器快路**：若 `_predictors.Count == 0`，直接返回 `Selected(horizon, [])`。
  3. **逐预测器受限只读重算**：按装配注册顺序遍历全部 `RegisteredPredictor`，每次构造独立的 `ScopedReadOnlyStateView(owner, currentThreadId, onViolation)` 传入 `Predictor(view, now, horizon)`；视图必须在 `finally` 块中 `Invalidate()` 吊销。
  4. **全量候选验证（F14 防掩盖）**：即使先前已找到较早候选时刻，仍强制枚举并校验完每个预测器返回的**全部** `PredictionCandidate`（包含 `IsValid`、同运行作用域、`TransactionPermissions.Predictable`、精确 `TArgs` 类型、`At > Now && At <= horizon` 及 `TryValidateAndFreezePredictionArgs` 参数冻结）。任意一条违规即刻返回 `Faulted`。
  5. **同刻确定性归并（D03）**：维护当前最早时刻 `earliestAt`；若 `candidate.At == earliestAt`，追加至 `coincidentActions`，保持 `(predictorRegistrationOrder, returnOrder)` 确定性序。
- **并发安全性**：`BoundaryPlanner` 仅在单逻辑驱动者步进期间访问不可变 `CommitRoot` 与冻结注册表；全模块零可变静态字段。
- **时间与空间复杂度**：设预测器数量为 `P`、总候选数为 `C`，每轮规划为 `O(log N + P + C)`（含对 `PendingWorkIndex` 队首的 `O(log N)` 窥视及全部候选的参数冻结）。

---

## 4. 公开接口与返回/异常矩阵

| 公开入口 / 行为 | 正常行为 | 故障 / 违规语义 | 说明 |
|---|---|---|---|
| `PredictionCandidate.Create<TArgs, TResult>` | 构造值对象，保存原始参数与静态类型 | 若传入 `default` 句柄，`IsValid` 为 `false`，由 `BoundaryPlanner` 在规划期拦截报 `Faulted` | 候选自身构造不抛异常，统一由规划器做全量裁决 |
| `BoundaryPredictor` 返回 `null` 或抛异常 | — | 整轮边界规划返回 `Faulted`，`Now` 保持不变 | 禁止越过失败预测时刻推进 |
| `BoundaryPredictor` 候选 `At <= Now` 或 `At > horizon` | — | 返回 `Faulted`，阻止零时长死循环或越界跳过已安排工作 | 满足 F14 |
| `BoundaryPredictor` 保存视图并在返回后调用 | — | `ScopedReadOnlyStateView` 已失效，触发 `InvalidOperationException` 并记作故障 | 满足 F24 |

---

## 5. 语义失明与层级依赖自检

- **源码路径**：`src/Avls.Kernel/Runtime/Scheduling/*.cs`（共 3 个 `.cs` 文件）。
- **依赖验证**：仅引入 `Avls.Kernel.Foundation.Primitives`、`Avls.Kernel.Foundation.State`、`Avls.Kernel.Foundation.Transactions`、`Avls.Kernel.Runtime.Dispatch` 与 BCL；零引用 `Runtime.Execution`。
- **静态自检**：无固定采样网格、无微步优先级、无预测缓存/依赖图、无可变静态字段、无墙钟或业务领域词汇。

---

## 6. 最小可编译接入示例

以下示例展示如何向 `KernelRuntimeBuilder` 注册一个纯预测器与一个正区间演化回调（使用 M2 真实 API）：

```csharp
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using Avls.Kernel.Runtime.Scheduling;

static void ConfigureScheduling(
    KernelRuntimeBuilder builder,
    OwnerId owner,
    StateKey<long> levelKey,
    TransactionHandle<Unit, Unit> onThreshold)
{
    builder.RegisterEvolution(owner, (ctx, interval) =>
    {
        var before = ctx.ReadBefore(levelKey);
        ctx.Write(levelKey, before + interval.Duration.Ticks);
    });

    builder.RegisterPrediction(owner, (state, now, horizon) =>
    {
        var current = state.Read(levelKey);
        var eta = now + TimeSpan.FromTicks(100);
        if (current < 100 && eta > now && eta <= horizon)
        {
            return [PredictionCandidate.Create(eta, onThreshold, Unit.Value)];
        }

        return [];
    });
}
```

---

## 7. 测试覆盖矩阵（M2 状态）

| 覆盖目标 | 对应验收编号 | 测试落地位置（由测试编写者同步维护） | 当前证据状态 |
|---|---|---|---|
| `09:00 -> 09:10` 预测与安排交错边界 | F11 | `tests/Avls.Kernel.Tests/Runtime/Scheduling/BoundaryPlannerTests.cs` | 已实现并通过 `dotnet test` |
| 状态变化后重算预测、旧候选失效 | F12 | `tests/Avls.Kernel.Tests/Runtime/Scheduling/BoundaryPlannerTests.cs` | 已实现并通过 `dotnet test` |
| 同刻预测固定顺序、不短路拦截后段非法候选（`<= Now`、`> horizon`、错 `TArgs`、跨实例句柄） | F13 / F14 | `tests/Avls.Kernel.Tests/Runtime/Scheduling/BoundaryPlannerTests.cs` | 已实现并通过 `dotnet test` |
| 只读视图无写能力、失效逃逸与越权读取故障 | F24 | `tests/Avls.Kernel.Tests/Runtime/Scheduling/BoundaryPlannerTests.cs` | 已实现并通过 `dotnet test` |

---

## 8. 版本演进记录

- **2026-12-07（M2 / P2）**：按 R3 全新实现 `Runtime.Scheduling` 3 个核心文件；移除 R2 固定采样网格与微步触发器，建立基于 `horizon = min(target, earliestWork)` 的全量重算与非短路候选校验机制。
