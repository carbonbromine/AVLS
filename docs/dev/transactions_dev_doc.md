# Foundation.Transactions 模块开发手册（K0）

- **模块路径**：`src/Avls.Kernel/Foundation/Transactions/`
- **命名空间**：`Avls.Kernel.Foundation.Transactions`
- **所属层级**：K0（`Atomic Foundation`）
- **状态**：Kernel R3.1 已实现并通过 Release 零警告编译（`-warnaserror`）

---

## 1. 模块定位与真实子组件依赖图

`Foundation.Transactions` 是统一原子变更管理器，负责维护全局不可变提交根 `CommitRoot`、无墓碑待处理工作双索引 `PendingWorkIndex`、单事务私有草稿 `TransactionDraft`、承载 `Origin`/`Caller`/`Owner` 三身份执行帧与线程防逃逸的 `TransactionContext` / `TransactionSession`、以及受限只读对比视图 `TransactionValidationView`。本模块仅依赖 `Foundation.Primitives`、`Foundation.State` 与 BCL，绝不依赖 K1（通过 `IWorkSerialIssuer`、`ITransactionDispatcher` 与 `ICallbackScopeTracker` 三个内部接口反向解耦）。

```mermaid
flowchart TD
    subgraph K0_Base["Foundation.Primitives & Foundation.State"]
        PR["Primitives: LogicalInstant / Revision / OwnerId / CallerPrincipal / ExportId / WorkId / WorkOrderKey / TransactionToken"]
        ST["State: StateKey / StateStore / IReadOnlyStateView"]
    end
    subgraph FT["Avls.Kernel.Foundation.Transactions"]
        OC["Outcomes: WorkIssuer / RejectionReason / CommitRecord / TransactionRejectedException"]
        PW["PendingWorkIndex / PendingWorkEntry / PendingWorkDescriptor"]
        CR["CommitRoot"]
        TD["TransactionDraft"]
        SV["ScopedReadOnlyStateView"]
        VV["TransactionValidationView / FinalConstraintEntry"]
        TC["TransactionContext (Owner / Caller / Origin)"]
        TS["TransactionSession / IWorkSerialIssuer / ICallbackScopeTracker / ITransactionDispatcher"]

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
| `WorkIssuerKind` | `enum` | `External(0)`、`Owner(1)`、`Prediction(2)` | 标识待处理工作签发入口来源 |
| `WorkIssuer` | `readonly record struct`；`Kind`、`Principal`、`Origin`、`IsPublicPath`、`ExportId`、计算属性 `Owner` | `Principal` 记录真实签发主体（`CallerPrincipal`）；`Origin` 仅作审计溯源不构成权限继承；`IsPublicPath` 标示执行时须复核公共动态可用性；`ExportId` 记录公共导出标识 | `Owner` 在 `Principal.Kind == Owner` 时返回 `Principal.Owner`，否则返回 `default(OwnerId)` |
| `TransactionOutcome` | `enum` | `Committed(0)`、`Rejected(1)`、`Faulted(2)` | 标识单次提交尝试最终结果 |
| `CommitSource` | `enum` | `Initial`、`Admission`、`Execute`、`ScheduledWork`、`TimeBoundary`、`Cancel`、`RejectionSettlement` | 精确记录每次根版本推进的来源 |
| `PendingWorkEntry` / `PendingWorkDescriptor` | `internal sealed` / `public sealed record` | 内部条目额外保存 `IsImmediateExecute` 与 `EncodeStructuredResult`（指示结算成功时是否需编码结构化返回值）；公开摘要不暴露冻结参数载荷 | 对外仅暴露只读摘要，保护入参隔离边界 |
| `PendingWorkIndex` | `internal sealed`；`_byId` + `_ordered` | 持久不可变双索引；`Count == _byId.Count == _ordered.Count`；`TryRemove` 物理删除两端节点，零墓碑 | `VerifyConsistency` 检验双向键一致 |
| `CommitRoot` | `internal sealed` | 不可变聚合 `Now`、`Revision`、`State`、`PendingWork`、`OrderSequence`、`SameInstantWorkCount`、`LastCommitRecord` | 只有整根成功构造后才由 K1 运行时原子替换 |
| `TransactionDraft` | `internal sealed` | 由单一 `TransactionSession` 独占的暂存草稿，含 `BeforeState`、`CurrentState`、`CurrentPendingWork`、`Now`、`LastOrderSequence`、`WrittenKeys` | 拒绝或故障时整草稿丢弃，`BeforeRoot` 不受丝毫影响 |
| `ScopedReadOnlyStateView` | `internal sealed : IReadOnlyStateView` | 绑定 `_ownerThreadId` 与 `_invalidated` 开关；每次读写验证活动状态及读权限 | 任何失效、跨线程或越权读取在抛出前立即回调 `_onViolation` 投毒 |
| `TransactionValidationView` | `public sealed` | 仅暴露 `Before`、`Current`、`WrittenKeys`、`HasWritten<T>` | 零写入、零调度、零子调用能力 |
| `TransactionContext` | `public sealed` | 绑定 `_session` 与 `_frame`；公开 `Owner`（当前帧写权主体）、`Caller`（直接调用主体）、`Origin`（顶层根触发主体）、`BeforeNow`、`Now`、`BaseRevision`、`PendingRevision`、`CallDepth` | 每次访问先检验未终结、同线程与 `_frame.IsActive`；除有效作用域缺失 `WorkId` 的 `Cancel` 返回 `false` 及 `Reject` 外，所有错误均先 `Poison` 再抛出 |
| `ICallbackScopeTracker` | `internal interface` | `PushScope(Action<Exception>)` / `PopScope()` | 由 K1 `KernelRuntime` 实现，在进入/退出执行帧、约束、查询、预测与可用性回调时按线程栈登记重入投毒防线（R31-F04），避免 K0 反向依赖 K1 |
| `TransactionSession` | `internal sealed` | 帧栈 `_frames`（每帧记录 `Owner`、`Caller`、`CallDepth`、`IsActive`，受 `MaxInvokeDepth` 约束）、`Origin`、`_poisonFault`、`_rejection`、`_finalized` | `FinalizeRoot` 严格执行 `_poisonFault > _rejection > FinalConstraints` 优先级；进出执行帧与最终约束均配对调用 `_callbackScopeTracker` |

---

## 3. 核心算法、并发安全与回滚/复杂度

- **`Origin` / `Caller` / `Owner` 三身份执行帧切换与无隐式权限继承（R31-D10）**：
  - `TransactionSession` 在构造时固定顶层根触发主体 `Origin`（仅用于审计溯源，**绝不参与权限放行**）。
  - `ExecuteInFrame(owner, action, caller)` 进入子帧前暂停父帧（`parentFrame.IsActive = false`），校验 `_frames.Count < MaxInvokeDepth`；若未显式指定 `caller`，嵌套帧自动以 `CallerPrincipal.FromOwner(parentFrame.Owner)` 作为直接调用主体。
  - 进入回调前通过 `_callbackScopeTracker?.PushScope(Poison)` 登记当前线程活跃回调防线，在 `finally` 中必执行 `PopScope()`、失效子帧并恢复父帧。即使同线程业务代码尝试重入 `KernelRuntime` 驱动方法并 `catch` 异常，会话也已被不可逆投毒（R31-F04）。
- **暂存调度 `StageSchedule` 权限与公共可用性防线**：
  - 严格校验 `dueAt >= Draft.Now`、`CurrentPendingWork.Count < MaxPendingWork`、`OrderSequence < long.MaxValue`。
  - **跨所有者策略覆盖禁令**：若 `rejectionPolicyOverride.HasValue && !token.Owner.Equals(issuerOwner)`，立即投毒并抛出 `UnauthorizedAccessException`，防止外部或跨所有者将 `Consumable` 能力篡改为会触发停机的 `MustSucceed`。
  - 调用 `ITransactionDispatcher.ValidateAndFreezeArgsForSchedule` 执行统一静态授权与当前草稿动态可用性评估；若公共能力当前不可用，标记 `CAPABILITY_UNAVAILABLE` 普通业务拒绝并抛出 `TransactionRejectedException`（不作为系统故障投毒）。
- **投毒优先与可消费拒绝结算（D08）**：
  1. 若 `_poisonFault != null`：无论是否调用过 `Reject` 或策略是否为 `Consumable`，`FinalizeRoot` 均返回 `TransactionOutcome.Faulted` 并原样保留 `BeforeRoot`。
  2. 若 `_poisonFault == null && _rejection != null`：
     - `Consumable` 且存在 `workId`：完全丢弃 `Draft` 业务变更，基于 `BeforeRoot` 仅物理移除该 `workId`，同时使 `Revision + 1`、`SameInstantWorkCount + 1`，产出 `CommitSource.RejectionSettlement` 根。
     - `MustSucceed`：保留 `BeforeRoot` 与待处理工作，返回 `TransactionOutcome.Faulted`。
  3. 均无错误：在 `_callbackScopeTracker.PushScope(Poison)` 保护下构造受限 `TransactionValidationView` 运行所有 `FinalConstraintEntry`，并在 `finally` 立即使 `Before`/`Current` 视图失效；通过后原子构建新 `CommitRoot`。
- **取消权限与防 ABA（F08）**：
  - 默认或跨实例 `WorkId` 直接投毒并抛 `ArgumentException`；
  - 本运行实例内已回滚、已取消或已消费的 `WorkId` 在索引中不存在时，干净返回 `false`（不投毒、不抛异常）；
  - 存在于索引中时，仅当 `entry.Issuer.Principal.Equals(CallerPrincipal.FromOwner(_frame.Owner))`（原签发者）或 `entry.Transaction.Owner.Equals(_frame.Owner)`（目标事务所有者）时允许物理移除；否则投毒并抛 `UnauthorizedAccessException`。
- **复杂度**：`PendingWorkIndex` 增/删/查为 `O(log N)`，`TryPeekEarliest` 为 `O(1)`~`O(log N)`，草稿分叉为 `O(1)`。

---

## 4. 公开接口与返回/异常矩阵

| 接口 / 成员 | 正常返回 | 抛出前是否投毒 | 异常 / 结算语义 |
|---|---|---|---|
| `Owner` / `Caller` / `Origin` / `Now` / `BeforeNow` / `BaseRevision` / `PendingRevision` / `CallDepth` | 当前活动帧对应元数据 | 失效或跨线程访问时投毒 | 终结后或跨线程/失效帧访问抛 `InvalidOperationException` |
| `ReadBefore<T>` / `TryReadBefore<T>` / `Read<T>` / `TryRead<T>` | 隔离值（或 `TryRead` 无槽位返回 `false`） | 是 | 跨实例/默认键 `ArgumentException`；越权 `UnauthorizedAccessException`；失效/跨线程/编解码失败 `InvalidOperationException` |
| `Write<T>(key, value)` | 更新草稿 `CurrentState` 并记录 `WrittenKeys` | 是 | 非所有者写 `UnauthorizedAccessException`；跨实例键 `ArgumentException`；空值/编码失败 `InvalidOperationException` |
| `Cancel(workId)` | 存在且授权返回 `true`；有效作用域不存在返回 `false` | 仅异常路径投毒 | 默认/跨实例 `WorkId` 投毒抛 `ArgumentException`；既非签发主体又非目标所有者时投毒抛 `UnauthorizedAccessException` |
| `Reject(code, message)` | 不正常返回（始终抛出中断） | 空 `code` 投毒；合法拒绝不投毒 | 合法拒绝先设置 `_session.MarkRejected` 再抛 `TransactionRejectedException` |
| `TransactionValidationView.HasWritten<T>` | `bool` | 触发视图 `_onViolation` | 非法/跨实例键 `ArgumentException`；视图失效/跨线程 `InvalidOperationException` |

---

## 5. 语义失明与层级依赖自检

- **源码路径**：`src/Avls.Kernel/Foundation/Transactions/*.cs`（共 8 个 `.cs` 文件）。
- **依赖验证**：仅引用 `Avls.Kernel.Foundation.Primitives`、`Avls.Kernel.Foundation.State` 与 BCL；通过 `ITransactionDispatcher`、`IWorkSerialIssuer` 与 `ICallbackScopeTracker` 解耦 K1，零引用 `Runtime.Dispatch`、`Runtime.Scheduling`、`Runtime.Execution`。
- **静态自检**：无可变静态字段，无任何领域/人生/设备词汇或墙钟调用。

---

## 6. 最小可编译接入示例

以下示例展示 R3.1 事务回调内部读取三身份帧上下文（`Owner` / `Caller` / `Origin`）、状态读写与显式业务拒绝的典型用法：

```csharp
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;

void TransferStep(TransactionContext ctx, StateKey<int> balanceKey, int delta)
{
    OwnerId frameOwner = ctx.Owner;
    CallerPrincipal directCaller = ctx.Caller;
    CallerPrincipal rootOrigin = ctx.Origin;

    var before = ctx.ReadBefore(balanceKey);
    var current = ctx.Read(balanceKey);
    if (current + delta < 0)
    {
        ctx.Reject("insufficient", $"Owner={frameOwner}, Caller={directCaller}, Origin={rootOrigin}, Before={before}");
    }

    ctx.Write(balanceKey, current + delta);
}
```

---

## 7. 测试覆盖矩阵

| 覆盖目标 | 对应验收编号 | 实际测试落地位置 | 当前证据状态 |
|---|---|---|---|
| `PendingWorkIndex` 增删、物理清除零墓碑、`VerifyConsistency`、FIFO 顺序 | F08 / F09 / F10 | `tests/Avls.Kernel.Tests/Foundation/Transactions/PendingWorkIndexTests.cs` | 已实现并通过 `dotnet test` |
| 跨实例拒绝、多 Owner `Invoke` 帧切换、越权/逃逸/跨线程投毒 | F01 / F02 / F03 | `tests/Avls.Kernel.Tests/Foundation/Transactions/TransactionSessionTests.cs` | 已实现并通过 `dotnet test` |
| 约束失败回滚、中间非法态修复、防 ABA 取消、溢出及只读视图投毒 | F06 / F07 / F08 / F23 / F24 | `tests/Avls.Kernel.Tests/Foundation/Transactions/TransactionSessionTests.cs` | 已实现并通过 `dotnet test` |
| `Origin`/`Caller`/`Owner` 传播、跨所有者拒绝策略覆盖禁令、`ICallbackScopeTracker` 重入投毒 | R31-D10 / R31-F04 | `DispatchTests.cs` & `RuntimeExecutionTests.cs` | 随 R3.1 扩展套件验证 |

---

## 8. 版本演进记录

- **2026-12-07（R3 M1 / P1）**：全新实现 `Foundation.Transactions` 8 个文件，取消嵌套候选与状态变化路由，引入 `_poisonFault > _rejection` 裁决模型与防逃逸保护。
- **2026-12-07（R3.1 升级）**：
  1. 升级 `WorkIssuer` 以承载 `CallerPrincipal Principal`、`CallerPrincipal Origin`、`bool IsPublicPath` 与 `ExportId? ExportId`，保留 `Owner` 兼容只读属性；
  2. 在 `TransactionContext` 与 `TransactionSession.ExecutionFrame` 上引入完整的 `Origin` / `Caller` / `Owner` 三身份模型；
  3. 新增 `ICallbackScopeTracker` 内部接口并在执行帧与最终约束阶段挂接线程级重入投毒防线（R31-F04）；
  4. `StageSchedule` 禁止跨所有者覆盖 `RejectionPolicy`，并对接公共路径动态可用性复核与结构化结果编码标记 `PendingWorkEntry.EncodeStructuredResult`。
