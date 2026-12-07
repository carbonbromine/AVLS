# Foundation.Transactions 模块开发手册（K0）

- **模块路径**：`src/Avls.Kernel/Foundation/Transactions/`
- **命名空间**：`Avls.Kernel.Foundation.Transactions`
- **所属层级**：K0（`Atomic Foundation`）
- **状态**：M1 已实现并通过 Release 零警告编译（`-warnaserror`）

---

## 1. 模块定位与真实子组件依赖图

`Foundation.Transactions` 是统一原子变更管理器，负责维护全局不可变提交根 `CommitRoot`、无墓碑待处理工作双索引 `PendingWorkIndex`、单事务私有草稿 `TransactionDraft`、调用帧与线程防逃逸的 `TransactionContext` / `TransactionSession`、以及受限只读对比视图 `TransactionValidationView`。本模块仅依赖 `Foundation.Primitives`、`Foundation.State` 与 BCL，绝不依赖 K1（通过 `ITransactionDispatcher` 接口反向解耦）。

```mermaid
flowchart TD
    subgraph K0_Base[Foundation.Primitives & Foundation.State]
        PR[Primitives: LogicalInstant / Revision / OwnerId / WorkId / WorkOrderKey / TransactionToken]
        ST[State: StateKey / StateStore / IReadOnlyStateView]
    end
    subgraph FT[Avls.Kernel.Foundation.Transactions]
        OC[Outcomes / RejectionReason / CommitRecord]
        PW[PendingWorkIndex / PendingWorkEntry / PendingWorkDescriptor]
        CR[CommitRoot]
        TD[TransactionDraft]
        SV[ScopedReadOnlyStateView]
        VV[TransactionValidationView / FinalConstraintEntry]
        TC[TransactionContext]
        TS[TransactionSession / IWorkSerialIssuer / ITransactionDispatcher]

        PW --> OC
        CR --> PW
        CR --> OC
        TD --> CR
        VV --> SV
        TS --> TD
        TS --> VV
        TS --> TC
        TC --> TS
    end
    FT --> K0_Base
```

---

## 2. 核心类型、枚举与字段不变式字典

| 类型 | 类别 / 关键字段 | 合法值与核心不变式 | 权限与生命周期边界 |
|---|---|---|---|
| `WorkIssuerKind` / `WorkIssuer` | `enum` / `readonly record struct` | `External(0)`、`Owner(1)`、`Prediction(2)` | 仅当 `Kind == Owner` 时 `Owner` 承载签发者权限 |
| `TransactionOutcome` | `enum` | `Committed(0)`、`Rejected(1)`、`Faulted(2)` | 标识单次提交尝试最终结果 |
| `CommitSource` | `enum` | `Initial`、`Admission`、`Execute`、`ScheduledWork`、`TimeBoundary`、`Cancel`、`RejectionSettlement` | 精确记录每次根版本推进的来源 |
| `PendingWorkIndex` | `internal sealed`；`_byId` + `_ordered` | 持久不可变双索引；`Count == _byId.Count == _ordered.Count`；`TryRemove` 物理删除两端节点，零墓碑 | `VerifyConsistency` 检验双向键一致 |
| `CommitRoot` | `internal sealed` | 不可变聚合 `Now`、`Revision`、`State`、`PendingWork`、`OrderSequence`、`SameInstantWorkCount`、`LastCommitRecord` | 只有整根成功构造后才由 K1 运行时原子替换 |
| `TransactionDraft` | `internal sealed` | 由单一 `TransactionSession` 独占的暂存草稿，含 `BeforeState`、`CurrentState`、`CurrentPendingWork`、`Now`、`LastOrderSequence`、`WrittenKeys` | 拒绝或故障时整草稿丢弃，`BeforeRoot` 不受丝毫影响 |
| `ScopedReadOnlyStateView` | `internal sealed : IReadOnlyStateView` | 绑定 `_ownerThreadId` 与 `_invalidated` 开关；每次读写验证活动状态及读权限 | 任何失效、跨线程或越权读取在抛出前立即回调 `_onViolation` 投毒 |
| `TransactionValidationView` | `public sealed` | 仅暴露 `Before`、`Current`、`WrittenKeys`、`HasWritten<T>` | 零写入、零调度、零子调用能力 |
| `TransactionContext` | `public sealed` | 绑定 `_session` 与 `_frame`；每次访问先检验未终结、同线程与 `_frame.IsActive` | 除有效作用域缺失 `WorkId` 的 `Cancel` 返回 `false` 及 `Reject` 外，所有错误均先 `Poison` 再抛出 |
| `TransactionSession` | `internal sealed` | 帧栈 `_frames`（受 `MaxInvokeDepth` 约束）、`_poisonFault`、`_rejection`、`_finalized` | `FinalizeRoot` 严格执行 `_poisonFault > _rejection > FinalConstraints` 优先级 |

---

## 3. 核心算法、并发安全与回滚/复杂度

- **单草稿多帧切换与防逃逸**：
  - `ExecuteInFrame(owner, action)` 进入子帧前将父帧 `IsActive = false`，压入子帧并校验 `_frames.Count < MaxInvokeDepth`；退出时在 `finally` 失效子帧并恢复父帧。
  - 若业务代码捕获子帧或 `TransactionContext` 并于失效后或跨线程调用，因会话仍在运行中，`ValidateActiveFrameAndThread` 立即调用 `_session.Poison(ex)`，使顶层事务最终必走回滚。
- **投毒优先与可消费拒绝结算（D08）**：
  1. 若 `_poisonFault != null`：无论是否调用过 `Reject` 或策略是否为 `Consumable`，`FinalizeRoot` 均返回 `TransactionOutcome.Faulted` 并原样保留 `BeforeRoot`。
  2. 若 `_poisonFault == null && _rejection != null`：
     - `Consumable` 且存在 `workId`：完全丢弃 `Draft` 业务变更，基于 `BeforeRoot` 仅物理移除该 `workId`，同时使 `Revision + 1`、`SameInstantWorkCount + 1`，产出 `CommitSource.RejectionSettlement` 根。
     - `MustSucceed`：保留 `BeforeRoot` 与待处理工作，返回 `TransactionOutcome.Faulted`。
  3. 均无错误：构造受限 `TransactionValidationView` 运行所有 `FinalConstraintEntry`，并在 `finally` 立即使 `Before`/`Current` 视图失效；通过后原子构建新 `CommitRoot`。
- **取消权限与防 ABA（F08）**：
  - 默认或跨实例 `WorkId` 直接投毒并抛 `ArgumentException`；
  - 本运行实例内已回滚、已取消或已消费的 `WorkId` 在索引中不存在时，干净返回 `false`（不投毒、不抛异常）；
  - 存在于索引中但当前帧 `Owner` 既非工作签发者（`WorkIssuerKind.Owner`）也非目标事务定义所有者时，投毒并抛 `UnauthorizedAccessException`。
- **复杂度**：`PendingWorkIndex` 增/删/查为 `O(log N)`，`TryPeekEarliest` 为 `O(1)`~`O(log N)`，草稿分叉为 `O(1)`。

---

## 4. 公开接口与返回/异常矩阵

| 接口 / 成员 | 正常返回 | 抛出前是否投毒 | 异常 / 结算语义 |
|---|---|---|---|
| `ReadBefore<T>` / `TryReadBefore<T>` / `Read<T>` / `TryRead<T>` | 隔离值（或 `TryRead` 无槽位返回 `false`） | 是 | 跨实例/默认键 `ArgumentException`；越权 `UnauthorizedAccessException`；失效/跨线程/编解码失败 `InvalidOperationException` |
| `Write<T>(key, value)` | 更新草稿 `CurrentState` 并记录 `WrittenKeys` | 是 | 非所有者写 `UnauthorizedAccessException`；跨实例键 `ArgumentException`；空值/编码失败 `InvalidOperationException` |
| `Cancel(workId)` | 存在且授权返回 `true`；有效作用域不存在返回 `false` | 仅异常路径投毒 | 默认/跨实例 `WorkId` 投毒抛 `ArgumentException`；无权限投毒抛 `UnauthorizedAccessException` |
| `Reject(code, message)` | 不正常返回（始终抛出中断） | 空 `code` 投毒；合法拒绝不投毒 | 合法拒绝先设置 `_session.MarkRejected` 再抛 `TransactionRejectedException` |
| `TransactionValidationView.HasWritten<T>` | `bool` | 触发视图 `_onViolation` | 非法/跨实例键 `ArgumentException`；视图失效/跨线程 `InvalidOperationException` |

---

## 5. 语义失明与层级依赖自检

- **源码路径**：`src/Avls.Kernel/Foundation/Transactions/*.cs`（共 8 个 `.cs` 文件）。
- **依赖验证**：仅引用 `Avls.Kernel.Foundation.Primitives`、`Avls.Kernel.Foundation.State` 与 BCL；通过 `ITransactionDispatcher` 与 `IWorkSerialIssuer` 接口解耦 K1，零引用 `Runtime.Dispatch`、`Runtime.Scheduling`、`Runtime.Execution`。
- **静态自检**：无可变静态字段，无任何领域/人生/设备词汇或墙钟调用。

---

## 6. 最小可编译接入示例

以下示例展示事务回调内部典型的读写、校验与显式业务拒绝用法（入口由 K1 注册并触发）：

```csharp
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;

void TransferStep(TransactionContext ctx, StateKey<int> counterKey, int delta)
{
    var before = ctx.ReadBefore(counterKey);
    var current = ctx.Read(counterKey);
    if (current + delta < 0)
    {
        ctx.Reject("insufficient", $"Current={current}, Before={before}");
    }

    ctx.Write(counterKey, current + delta);
}
```

---

## 7. 测试覆盖矩阵（M1 状态）

| 覆盖目标 | 对应验收编号 | 测试落地位置（由测试编写者同步维护） | 当前证据状态 |
|---|---|---|---|
| `PendingWorkIndex` 增删、物理清除零墓碑、`VerifyConsistency`、FIFO 顺序 | F08 / F09 / F10 | `tests/Avls.Kernel.Tests/Foundation/Transactions/PendingWorkIndexTests.cs` | 已实现并通过 `dotnet test` |
| 跨实例拒绝、多 Owner `Invoke` 帧切换、越权/逃逸/跨线程投毒 | F01 / F02 / F03 | `tests/Avls.Kernel.Tests/Foundation/Transactions/TransactionSessionTests.cs` | 已实现并通过 `dotnet test` |
| 约束失败回滚、中间非法态修复、防 ABA 取消、溢出及只读视图投毒 | F06 / F07 / F08 / F23 / F24 | `tests/Avls.Kernel.Tests/Foundation/Transactions/TransactionSessionTests.cs` | 已实现并通过 `dotnet test` |

---

## 8. 版本演进记录

- **2026-12-07（M1 / P1）**：按 R3 全新实现 `Foundation.Transactions` 8 个文件：取消嵌套候选局部回退与状态变化路由机制；移除工作索引中的阻塞双队列与取消墓碑；引入 `_poisonFault` 严格覆盖业务拒绝的结算模型与线程/帧防逃逸保护。
