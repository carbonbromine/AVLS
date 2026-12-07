# Runtime.Dispatch 模块开发手册（K1）

- **模块路径**：`src/Avls.Kernel/Runtime/Dispatch/`
- **命名空间**：`Avls.Kernel.Runtime.Dispatch`
- **所属层级**：K1（`Simulation Runtime`）
- **状态**：M1 已实现并通过 Release 零警告编译（`-warnaserror`）

---

## 1. 模块定位与真实子组件依赖图

`Runtime.Dispatch` 是 K1 层的受控事务回调注册与分派器，负责装配期事务定义注册（`TransactionRegistry`）、强类型句柄签发（`TransactionHandle<TArgs, TResult>`）、入参与返回值的双向跨帧深度隔离（`TransactionDefinition<TArgs, TResult>`）以及上下文扩展调用入口 `Invoke` 与 `Schedule`（`DispatchExtensions`）。本模块仅依赖 K0（`Primitives`、`State`、`Transactions`）与 BCL，绝不依赖 `Scheduling` 或 `Execution`。

```mermaid
flowchart TD
    subgraph K0[K0: Primitives / State / Transactions]
        TT[TransactionToken / TransactionPermissions / RejectionPolicy]
        VI[ValueSlotIsolation&lt;T&gt;]
        TS[TransactionSession / TransactionContext / ITransactionDispatcher]
    end
    subgraph RD[Avls.Kernel.Runtime.Dispatch]
        TH[TransactionHandle&lt;TArgs, TResult&gt;]
        TD[TransactionDefinition / TransactionDefinition&lt;TArgs, TResult&gt;]
        TR[TransactionRegistry : ITransactionDispatcher]
        DE[DispatchExtensions: Invoke / Schedule]

        TH --> TT
        TD --> VI
        TD --> TS
        TR --> TD
        TR --> TH
        DE --> TH
        DE --> TS
    end
    RD --> K0
```

---

## 2. 核心类型、枚举与字段不变式字典

| 类型 | 类别 / 关键字段 | 合法值与核心不变式 | 读写与权限边界 |
|---|---|---|---|
| `TransactionHandle<TArgs, TResult>` | `readonly record struct`；`TransactionToken Token` | `IsValid` 校验 `Token.IsValid && Token.ArgsType == typeof(TArgs) && Token.ResultType == typeof(TResult)` | 仅由 `TransactionRegistry` 构造签发；`Token` 对外部程序集 `internal` |
| `TransactionDefinition` / `<TArgs, TResult>` | `internal abstract` / `internal sealed` | 封装 `Token`、同步 `_handler`、`_argsIsolation` 与 `_resultIsolation`（装配期已校验不可变性或编解码器） | 不允许异步等待；同步执行后立即冻结返回值再出帧物化 |
| `TransactionRegistry` | `internal sealed : ITransactionDispatcher` | 保证 `(Owner, Namespace, Name)` 唯一；`Freeze()` 后只读；解析时核对 `Scope`、索引、精确泛型类型与 `TransactionPermissions` | 通过 `ITransactionDispatcher` 向 `TransactionSession` 暴露内部 `Invoke` 与 `Schedule` 参数冻结 |
| `DispatchExtensions` | `public static class` | 提供 `Invoke<TArgs, TResult>` 与 `Schedule<TArgs, TResult>` | 入口先检验 `context` 活动帧与线程归属，随后校验句柄作用域，任何非法立即先 `Poison` 再抛出 |

---

## 3. 核心算法、双向隔离与复杂度

- **同步联合调用 `InvokeInSession<TArgs, TResult>` 三阶段隔离（修复 R2 返回值隔离漏洞）**：
  1. **入帧前冻结入参**：`_argsIsolation.Freeze(args)`，将外部可变对象编码并防御性拷贝；若入参包含未隔离引用或编码异常，立即 `session.Poison(ex)` 后抛出。
  2. **子帧内执行并冻结返回值**：通过 `session.ExecuteInFrame(Token.Owner, ...)` 暂停调用者帧并进入被调用 `Owner` 帧；物化独立入参副本 `_argsIsolation.Materialize(frozenArgs)`，运行 `_handler(ctx, isolatedArgs)`，并在**仍在受控会话内**调用 `_resultIsolation.Freeze(rawResult)`。
  3. **出帧后物化返回值**：退出子帧并恢复调用者帧后，调用 `_resultIsolation.Materialize(frozenResult)`；若 `Decode` 抛出异常或返回非法 `null`（F05），立即 `session.Poison(ex)` 再抛出，确保即便调用方在业务代码中 `catch` 该异常，整笔顶层事务（含被调用方写入与已暂存调度）仍完整回滚。
- **外部与预测统一复用**：`ExecuteFrozenInSession` 供后续 `Execution` 与 `Scheduling` 执行已冻结入参的工作或预测回调，返回隔离物化后的 `TResult` 对象供 `ExecuteReceipt<TResult>` 使用。
- **复杂度**：`TryResolve` 通过连续数组索引 `_definitions[token.RegistrationIndex]` 定位，为 `O(1)` 时间、`O(1)` 空间，无字典哈希遍历不确定性。

---

## 4. 公开接口与返回/异常矩阵

| 公开入口 | 正常返回 | 抛出前是否投毒 | 失败与权限矩阵 |
|---|---|---|---|
| `DispatchExtensions.Invoke<TArgs, TResult>` | 深度隔离后的 `TResult` | 是（`TransactionRejectedException` 保持拒绝标志） | `context == null` 抛 `ArgumentNullException`；默认/跨实例/类型不匹配句柄抛 `ArgumentException`；缺 `InternalInvokable` 权限抛 `UnauthorizedAccessException`；超 `MaxInvokeDepth`、跨线程、失效帧或入参/返回值编解码异常抛 `InvalidOperationException`；被调方调用 `Reject` 抛 `TransactionRejectedException` |
| `DispatchExtensions.Schedule<TArgs, TResult>` | 永不复用的 `WorkId` | 是 | 默认/跨实例句柄抛 `ArgumentException`；缺 `Schedulable` 权限抛 `UnauthorizedAccessException`；`dueAt < context.Now` 抛 `ArgumentOutOfRangeException`；超 `MaxPendingWork` 或参数冻结失败抛 `InvalidOperationException`；序号溢出抛 `OverflowException` |
| `TransactionHandle<TArgs, TResult>` 属性 | 元数据只读属性 | 无 | 未初始化实例 `IsValid == false`，`RuntimeId` 返回默认值 |

---

## 5. 语义失明与层级依赖自检

- **源码路径**：`src/Avls.Kernel/Runtime/Dispatch/*.cs`（共 4 个 `.cs` 文件）。
- **依赖验证**：仅引用 `Avls.Kernel.Foundation.Primitives`、`Avls.Kernel.Foundation.State`、`Avls.Kernel.Foundation.Transactions` 与 BCL；零引用 `Runtime.Scheduling` 或 `Runtime.Execution`。
- **静态自检**：无通用事件总线、无状态变化路由、无可变静态字段、无墙钟或业务领域词汇。

---

## 6. 最小可编译接入示例

以下示例展示在一个已注册事务处理函数内部，通过 `Invoke` 与 `Schedule` 组织同步联合修改及延迟独立工作（句柄由 M2 的 `KernelRuntimeBuilder.RegisterTransaction` 签发）：

```csharp
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;

int CoordinateHandlers(
    TransactionContext ctx,
    TransactionHandle<int, int> subHandler,
    TransactionHandle<int, Unit> followUpHandler,
    int input)
{
    var adjusted = ctx.Invoke(subHandler, input);
    ctx.Schedule(followUpHandler, adjusted, ctx.Now + TimeSpan.FromMinutes(5));
    return adjusted;
}
```

---

## 7. 测试覆盖矩阵（M1–M4 已验证）

| 覆盖目标 | 对应验收编号 | 实际测试位置与方法 | 当前证据状态 |
|---|---|---|---|
| 同句柄多实例复用、参数隔离与取消仅移除目标实例 | F09 | `tests/Avls.Kernel.Tests/Runtime/Dispatch/DispatchTests.cs` (`F09_SingleHandleMultipleInstances_CancelOnePreservesDefinitionAndSiblings`) | 已实现并通过 `dotnet test` |
| 四类入口权限标志、注册防重、冻结拒写与非法句柄/类型校验 | F03 / 权限 | `tests/Avls.Kernel.Tests/Runtime/Dispatch/DispatchTests.cs` (`DispatchPermissionsAndRegistryGuards_ShouldEnforceExactPermissionsAndSignatures`) | 已实现并通过 `dotnet test` |
| `MustSucceed` / `Consumable` 拒绝结算与投毒绝对优先原则 | F18 | `tests/Avls.Kernel.Tests/Runtime/Dispatch/DispatchTests.cs` (`RejectionPoliciesAndPoisonPrecedence_ShouldDistinguishFaultVsRejectionSettlement`) | 已实现并通过 `dotnet test` |
| `Schedule(dueAt < Now)` 投毒拒绝与同刻 `dueAt == Now` 入表 | 调度前提 | `tests/Avls.Kernel.Tests/Runtime/Dispatch/DispatchTests.cs` (`Schedule_PastDueAt_ShouldPoisonAndThrowWhileSameInstantSucceeds`) | 已实现并通过 `dotnet test` |
| 跨实例句柄拒绝、多 Owner `Invoke` 帧切换、返回值编解码异常回滚及深层调用上限 | F01 / F02 / F04 / F05 / F17 / F23 | 交叉覆盖于 `tests/Avls.Kernel.Tests/Foundation/Transactions/TransactionSessionTests.cs` 与 `tests/Avls.Kernel.Tests/Foundation/State/StateIsolationTests.cs` | 已实现并通过 `dotnet test` |

---

## 8. 版本演进记录

- **2026-12-07（M1 / P1）**：新建 `Runtime.Dispatch` 替代旧 `Messaging`；移除状态变化路由（R06）与五类消息路由复杂度，统一为静态注册句柄、同步 `Invoke`（补齐入参/返回值双向隔离）与 `Schedule` 扩展入口。
- **2026-12-07（M4 文档同步）**：对齐 §7 测试覆盖矩阵至 `DispatchTests.cs` 实际 4 个测试方法及 `TransactionSessionTests.cs` / `StateIsolationTests.cs` 交叉覆盖项。
