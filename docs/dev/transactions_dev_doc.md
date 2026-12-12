# Foundation.Transactions 开发手册（Kernel R4，K0）

本模块位于 `src/Avls.Kernel/Foundation/Transactions/`，负责单次原子根的生命周期。注册、工作接纳及根的对外发布属于 K1。

## 1. 模块和组件

```mermaid
flowchart TD
    TransactionContext --> TransactionSession
    TransactionSession --> TransactionDraft
    TransactionSession --> CommitRoot
    TransactionSession --> IWorkSerialIssuer
    TransactionSession --> ICallbackScopeTracker
    TransactionSession --> ITransactionDispatcher
    TransactionSession --> FinalConstraintEntry
    FinalConstraintEntry --> TransactionValidationView
    TransactionValidationView --> ScopedReadOnlyStateView
    TransactionDraft --> PendingWorkIndex
    PendingWorkIndex --> PendingWorkEntry
    CommitRoot --> PendingWorkIndex
    CommitRoot --> StateStore
    TransactionDraft --> StateStore
    ScopedReadOnlyStateView --> StateStore
```

## 2. 核心类型与字段

| 类型 | 生命周期与约束 |
|---|---|
| `CommitRoot` | 不可变的时间、版本、状态、待执行工作、排序号和同刻计数组合。旧根从不原地修改。 |
| `TransactionDraft` | 单会话持有。`BeforeState` 固定，`CurrentState` 与 `CurrentPendingWork` 在写入时替换引用。 |
| `TransactionSession.ExecutionFrame` | 当前所有者、直接调用者、调用深度和活跃标记。子帧或只读回调执行时暂停父帧。 |
| `WorkIssuer` | `Principal` 是真实签发主体，`Origin` 只记录根请求来源，不能据此放行。 |
| `PendingWorkEntry` | 事务句柄和已验证的不可变 `Args`，另含 `WorkId`、排序键、策略、起因及是否属于同刻执行。 |
| `PendingWorkIndex` | 按工作号与排序键的双索引。两者数量一致，取消物理删除两侧条目。 |
| `TransactionValidationView` | 约束的 Before、Current 和 `ImmutableSortedSet<StateHandle>` 写入清单。受限约束看不到未授权状态名称。 |
| `CommitRecord` | 记录版本、时刻、来源、可选工作和事务句柄、裁决及诊断，绝不保留业务返回对象。 |

## 3. 帧、故障与资源

1. 进入事务前分叉草稿并记录唯一执行线程。嵌套调用共享同一会话。被调者以自己的 Owner 写入，直接调用者取上一帧 Owner。外部来源经原始工作传播。跨线程、暂停或已退出的帧禁止继续使用。
2. `ExecuteInFrame` 检查深度并暂停父帧，通过 `ICallbackScopeTracker` 登记同线程重入处理。退出时弹出跟踪器，失效当前帧并恢复父帧。`RunReadOnly` 在查询、发现与门控期间暂停写权，避免回调借用闭包中的上下文。
3. `StageSchedule` 先校验时间、容量、排序号和拒绝策略覆盖权，再通过 `ITransactionDispatcher.ValidateSchedule` 核验授权、参数及动态可用性。只有通过后才发行工作号。回滚可以撤销草稿内排序号，已发出的工作号永不回收。
4. `FinalizeRoot` 先处理不可逆投毒，再检查拒绝。可消费的工作拒绝只在旧根上删掉该项，版本和同刻计数各加一。新安排和状态变更全部丢弃。必要工作拒绝或协议故障保留旧根及阻塞工作。
5. 无拒绝时逐项执行最终约束。每项都有独立的线程受限视图，离开立即失效。指定 `reader` 的约束仅看到授权状态及写入清单。全局约束只应在可信装配端配置。约束成功并确认所有计数未溢出后才返回可发布的新根。

草稿分叉只复制引用，成本 O(1)。双索引增删 O(log N)，不留墓碑。按所有者过滤写入集的成本取决于本次写入的不同槽位数。长时间持有不可变快照会延长旧树节点的存活时间。

## 4. 公开接口与失败语义

| 操作 | 正常结果 | 失败或空操作 |
|---|---|---|
| `ReadBefore(key)`、`Read(key)` | 基线或最新草稿字节 | 非法句柄、越权和作用域错误投毒 |
| `Write(key, value)` | 已验证值在本根内立即可见 | 验证失败投毒，捕获异常不能恢复 |
| `Cancel(workId)` | 签发者或目标所有者可移除工作 | 同实例工作不存在返回 false；默认、跨实例或越权投毒 |
| `Reject(code, message)` | 先记录原因再抛 `TransactionRejectedException` | 空白代码投毒，吞掉异常也不能提交 |
| `FailProtocol(message)` | 先投毒再抛 `InvalidOperationException` | 供适配器报告编码等不可消费故障 |
| `HasWritten(key)` | 在约束有效期内检查当前写入集 | 跨实例或失效访问报错，受限集合会过滤不可读槽位 |

## 5. 依赖核查

`TransactionSession.cs` 只声明工作号发行、调度验证、回调保护的窄接口。实现位于上层，K0 不认识注册表和宿主。检查 `PendingWorkIndex.cs` 中的 `Args` 和 `Outcomes.cs` 中的 `WorkIssuer`，不存在区分调用来源的第二套参数或返回值开关。

## 6. 可编译示例

```csharp
using System;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Execution;

var b = new KernelRuntimeBuilder();
var owner = b.RegisterOwner(new("example"), new("counter"));
var key = b.RegisterState(owner, new("value"), EncodedValue.CopyFrom([0]), new(v => v.Length == 1));
b.RegisterConstraint("bounded", v =>
{
    if (v.Current.Read(key).ToArray()[0] > 9) throw new InvalidOperationException();
}, owner);
var set = b.RegisterTransaction(owner, new("example"), new("set"), (ctx, value) =>
{
    ctx.Write(key, value);
    return ctx.ReadBefore(key);
}, TransactionPermissions.ExternalExecutable,
   new(RejectionPolicy.MustSucceed, v => v.Length == 1, v => v.Length == 1));
using var runtime = b.Build();
var result = runtime.Execute(runtime.CreateClient(owner), set, EncodedValue.CopyFrom([3]));
if (!result.HasResult || result.Result?.ToArray()[0] != 0) throw new InvalidOperationException();
```

## 7. 测试映射

测试位于 `tests/Avls.Kernel.Tests/`。

| 文件 | 编号与覆盖 |
|---|---|
| `Foundation/Transactions/PendingWorkIndexTests.cs` | 乱序入表、排序、重复拒绝、物理删除与防 ABA |
| `Foundation/Transactions/TransactionSessionTests.cs` | F01–F03 同名跨实例、联合写、跨线程及父帧暂停 |
| 同上 | F04–F05 可变数据经编码隔离、结果编解码错误被捕获仍回滚 |
| 同上 | F06–F08 最终约束、临时非法态修复和回滚工作号不复用 |
| 同上 | F23–F24 数值溢出、深度、预算、只读视图泄漏 |
| `Runtime/Dispatch/EncodedContractTests.cs` | `T01_T03_OnlyConsumableSettlementSurvives`、C05/C06，拒绝优先级和暂定结果 |
| `Runtime/Dispatch/CapabilityExportAuthQueryR31Tests.cs` | R31-A04 嵌套三身份，A06–A08 越权覆盖和故障优先级 |

## 8. 版本演进

R3 引入不可变单根、草稿与拒绝结算。R3.1 增加三身份模型和线程级回调保护。2026-12-13 的 R4 将工作参数改为 `EncodedValue`，写入清单直接保存状态句柄，去掉公共路径标志，增加受限最终约束和只读回调期间暂停写权。

### R4.1 批量排期与取消

`TransactionSession.StageScheduleBatch` 复用单项的签发者、权限和动态可用性判定。按原根与草稿的差别记录已发布工作的真实取消，约束通过后才交付明细。详见[批量排期、预约取消及可选查询](batch_r41.md)和 `ScheduleBatchR41Tests`。
