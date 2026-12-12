# Runtime.Scheduling 开发手册（Kernel R4，K1）

源码位于 `src/Avls.Kernel/Runtime/Scheduling/`。本层只选择正时间边界并定义回调契约，执行和发布由 [Execution](execution_dev_doc.md) 完成。

## 1. 组件依赖

```mermaid
flowchart TD
    BoundaryPlanner --> CommitRoot
    BoundaryPlanner --> RegisteredPredictor
    RegisteredPredictor --> BoundaryPredictor
    BoundaryPredictor --> PredictionCandidate
    PredictionCandidate --> TransactionHandle
    PredictionCandidate --> EncodedValue
    BoundaryPlanner --> ScopedReadOnlyStateView
    BoundaryPlanner --> TransactionRegistry
    BoundaryPlanner --> BoundarySelectionResult
    BoundarySelectionResult --> ValidatedPredictionAction
    IntervalEvolutionHandler --> TransactionContext
    BoundaryCoordinationHandler --> TransactionContext
```

## 2. 字段与不变量

| 类型 | 职责 |
|---|---|
| `PredictionCandidate` | `At`、`Handle`、`Args` 与可选 `RejectionPolicyOverride`。仅是本轮计划，不占永久工作表或工作号。 |
| `RegisteredPredictor` | 固定预测器所有者。该身份决定状态读权及目标调用资格。 |
| `ValidatedPredictionAction` | 保留 `PredictorOwner`、`Handle`、`Args` 与 `EffectiveRejectionPolicy`，不保存先前的可用性。 |
| `BoundarySelectionResult` | `Selected` 时给出唯一边界和稳定有序的同刻动作。失败时目标回到原时刻，动作列表为空。 |
| `IntervalEvolutionHandler` | 每个正区间读取 Before，写入草稿。不同演化器不能利用调用顺序改变积分初值。 |
| `BoundaryCoordinationHandler` | 演化和预测动作结束后读取最新草稿，执行末端协调。 |

## 3. 规划算法、顺序与故障

1. 当前时刻到期的工作由 Execution 先按 FIFO 处理。需要正向推进时，从当前提交根取得未来工作最早到期时刻，与目标取最小值作为 horizon。没有未来工作时使用目标。
2. 对每个预测器按注册顺序建立受限只读视图，在受保护的线程作用域内枚举所有候选，包括延迟迭代器。即使已发现更早边界，也必须检查其余候选。离开回调立即吊销视图。
3. 每个候选必须满足 `now < at <= horizon`、有效同实例句柄和 Predict 触发权限。跨所有者调用须显式导出和授予 Predict，目标默认策略与候选有效策略均须为 Consumable。组可见性不能替代显式预测授权。规划时检查参数长度和绑定验证器，非法候选使整轮规划失败。
4. 最早时刻变小时清空旧集合，同刻按预测器注册序及返回序追加。无候选时推进至 horizon。计划仅在本次步骤有效，提前提交的安排或状态变化会让后续步骤全量重算。
5. Execution 在同一草稿内依次演化、复核每个预测动作、执行末端协调和最终约束。已公开的预测在演化后动态不可用时，Consumable 安全跳过，MustSucceed 使整条边界失败。谓词异常、输出违规或已执行的预测动作拒绝均不能提交半个边界。到期同刻工作随后单独结算。

规划仅由单驱动线程调用，不持有下一轮的状态引用。设 N 为工作数，P 为预测器数，C 为候选数，排除回调和内容验证后，时间为 O(log N + P + C)，额外保留空间与同刻候选峰值成正比。内核不引入固定采样间隔或真实时钟。

## 4. 接口与失败矩阵

| 入口 | 正常结果 | 失败 |
|---|---|---|
| `RegisterPrediction(owner, predictor)` | 按注册次序追加 | 越域身份、空回调或构建后修改被拒绝 |
| `PredictionCandidate.Create(at, handle, args, rejectionPolicyOverride)` | 建立候选，等待统一规划 | 默认句柄、空引用或非法策略在选择阶段判为非法 |
| `BoundaryPredictor(state, now, horizon)` | 返回有限序列，允许空集合 | 返回空引用、枚举抛错、作用域违规、越权或内容非法均阻断推进 |
| `RegisterEvolution(owner, handler)` | 每个正区间执行一次 | 零长操作不执行。异常或非法写入回滚整条边界 |
| `RegisterBoundaryCoordination(owner, handler)` | 在最新草稿上协调 | 故障时状态、时间和待执行安排全部保留在旧根 |

## 5. 依赖核查

`PredictionCandidate.cs` 只引用 Primitives。`BoundaryPlanner.cs` 通过 Dispatch 的同一事务注册表检查权限及参数，不加载应用模型，不引用 Execution。模型求解和连续阈值声明在 Framework。突发离散写入由业务事务立即协调，不能靠未来预测弥补。

## 6. 可编译示例

下面的动作在第 3 刻度执行。即使目标是第 10 刻度，仍会先提交内部边界。

```csharp
using System;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Execution;
using Avls.Kernel.Runtime.Scheduling;

var b = new KernelRuntimeBuilder();
var owner = b.RegisterOwner(new("demo"), new("plant"));
var key = b.RegisterState(owner, new("flag"), EncodedValue.CopyFrom([0]), new(v => v.Length == 1));
var cross = b.RegisterTransaction(owner, new("demo"), new("cross"), (ctx, x) =>
{
    ctx.Write(key, x);
    return x;
}, TransactionPermissions.Predictable, new(RejectionPolicy.MustSucceed, v => v.Length == 1, v => v.Length == 1));
var at = new LogicalInstant(3);
b.RegisterPrediction(owner, (_, now, horizon) =>
    now < at && at <= horizon ? [PredictionCandidate.Create(at, cross, EncodedValue.CopyFrom([1]))] : []);
using var rt = b.Build();
var advance = rt.AdvanceTo(new LogicalInstant(10));
if (advance.Commits.Count != 2 || advance.Commits[0].Instant != at) throw new InvalidOperationException();
```

## 7. 测试映射

| 文件 | 测试 | 反例 |
|---|---|---|
| `tests/Avls.Kernel.Tests/Runtime/Scheduling/BoundaryPlannerTests.cs` | `SelectNextBoundary_HorizonCalculation_ShouldEqualMinOfTargetAndEarliestScheduledWork` | 目标与更早工作 |
| 同上 | `SelectNextBoundary_RepredictsFromLatestRootAndPreservesCoincidentOrder` | 当前版本改变、同刻稳定顺序 |
| 同上 | F14、F24 | 后置非法候选、跨实例、时间越界、长度与内容、验证器抛错、预测视图逃逸 |
| `Runtime/Dispatch/CapabilityExportAuthQueryR31Tests.cs` | R31-A05 | 私有跨主体拒绝、演化后公开动作不可用 |
| `Runtime/Dispatch/EncodedContractTests.cs` | V04、P03 | 缓冲区复用、同所有者预测的两种失败策略 |
| `Runtime/Execution/RuntimeExecutionTests.cs` | F11–F13、F15–F16 | 实际提交边界、重预测、时间单调与故障恢复 |

## 8. 版本演进

R3 引入全量重预测、正区间演化与非短路候选验证。R3.1 增加跨所有者授权和动态跳过。2026-12-13 的 R4 用唯一句柄和字节参数替换类型信息及临时导出描述符，公开预测的同所有者自调用也必须在演化后接受动态检查。
