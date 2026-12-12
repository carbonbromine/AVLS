# Runtime.Dispatch 开发手册（Kernel R4，K1）

模块目录为 `src/Avls.Kernel/Runtime/Dispatch/`。执行时只接收绑定到当前实例的事务或查询句柄。按名称和版本解析以及 DTO 处理属于 [Framework](framework_dev_doc.md)。

## 1. 组件与依赖

```mermaid
flowchart TD
    DispatchExtensions --> TransactionContext
    DispatchExtensions --> TransactionRegistry
    TransactionRegistry -.实现.-> ITransactionDispatcher
    TransactionRegistry --> TransactionDefinition
    TransactionRegistry --> QueryDefinition
    TransactionRegistry --> CapabilityCatalog
    TransactionRegistry --> QueryContext
    TransactionRegistry --> TransactionSession
    TransactionDefinition --> CapabilityPolicy
    QueryDefinition --> CapabilityPolicy
    CapabilityCatalog --> CapabilityPolicy
    CapabilityPolicy --> CapabilityExposure
    CapabilityPolicy --> ScopedReadOnlyStateView
    QueryContext --> ScopedReadOnlyStateView
```

## 2. 核心类型与不变量

| 类型 | 职责与约束 |
|---|---|
| `TransactionRegistrationOptions` | 默认拒绝策略、输入验证器、输出验证器必须显式提供。触发权限由注册参数单独指定。 |
| `QueryRegistrationOptions` | 只绑定输入与输出规则，查询不参与工作结算。 |
| `TransactionDefinition`、`QueryDefinition` | 每个定义仅注册一次，包含唯一句柄、同步处理委托、契约选项和策略。 |
| `CapabilityPolicy` | 记录单一定义的触发模式、可选公开声明与逐主体授权。仅冻结前修改。 |
| `CapabilityExposure` | 默认 `ExplicitGrantsOnly`。可选 `RuntimeOwners` 仅覆盖同实例普通所有者的常规入口，跨所有者预测仍须显式授权。 |
| `AvailabilityContext` | 真实 Caller、单一 RequestedMode、Now、Revision。谓词只获得目标提供者有权读取的视图。 |
| `CapabilityCatalogSnapshot.Exports` | 固定导出序的只读投影，单项仅包含事务或查询之一以及当前可用模式。快照不含处理委托。 |
| `InvokeReceipt`、`QueryReceipt` | 显式区分结果存在与否。成功结果为非空的 `EncodedValue`，长度可为零。 |

## 3. 鉴权、动态复核与查询

1. 按调用入口验证句柄的完整注册身份。序号只用来定位，本实例作用域及全部字段都必须一致。默认私有。所有者有定义本身允许的触发模式，其他主体的权限是触发模式与静态授权的交集。外部主体没有组授权。
2. 发现时先做静态筛选，再按入口逐位评估动态谓词。已公开的能力对其所有者也执行门控。返回的句柄只定位目标，不能据此跳过任何后续检查。
3. 宿主准备阶段只读取静态信息。单驱动安全点检查参数内容。调度在接纳与真正执行时检查可用性。同刻 Execute 服从 FIFO，轮到目标时检查可用性。预测先校验权限和输入，待演化后在最新草稿上复核。Invoke 在当前草稿上同步复核。
4. `ExecuteInSession` 切入目标所有者帧，正常返回后立即验证输出。内容错误或验证器异常会使根投毒。失败不能通过捕获异常转为成功提交。
5. 外部查询读取单一已提交根，事务内查询读取当前草稿。嵌套查询复用同一状态版本，以当前查询的所有者为新 Caller，暂停原视图并限制深度。回调退出立即失效。查询不发布根，不改变时间、工作或版本。

冻结后允许并发发现与外部查询。直接查找按序号 O(1)，目录扫描 O(E × M)，E 是导出数，M 最多为五种模式。验证与谓词的运行成本另计，动态结果不缓存。

## 4. 接口与失败矩阵

| 接口 | 正常行为 | 前置失败或协议故障 |
|---|---|---|
| `RegisterTransaction(owner, ns, name, handler, permissions, options)` | 返回唯一事务句柄 | 重名、非法权限、空回调或已冻结均拒绝，无半注册 |
| `RegisterQuery(owner, ns, name, handler, options)` | 返回查询句柄 | 同种符号冲突、缺验证器或冻结后拒绝 |
| `Export(handle, exposure)`、`GrantAccess(handle, grantee, modes)` | 同一策略附加公开规则、累积显式授权 | 重复导出、未公开即授权、跨实例、无效模式或种类冲突抛异常 |
| `Discover(modeFilter)` | 返回当时可用的句柄及模式 | 合法空结果与谓词违规分开，后者抛错 |
| `ctx.Invoke(handle, args)` | `Succeeded` 只表示暂定成功 | 公开能力可返回 `Unauthorized`、`InvalidInput`、`NotAvailable`。非法句柄、私有越权或回调故障投毒。业务拒绝传播到根 |
| `ctx.Schedule(handle, args, dueAt, rejectionPolicyOverride)` | 草稿登记工作并返回 WorkId | 动态不可用触发拒绝。越权、越界或内容违规投毒 |
| `QueryContext.FailProtocol(message)` | 适配器通知查询的只读视图标记故障 | 始终抛出 `InvalidOperationException`。即使处理器捕获并返回合法字节，查询仍失败 |
| `client.Query(handle, args)`、`ctx.Query(handle, args)` | `Succeeded` 和读取版本 | `NotFound`、`Unauthorized`、`InvalidInput`、`NotAvailable` 无执行。输出和作用域违规使外部查询 `Faulted`，事务内投毒 |

## 5. 依赖核查

`CapabilityCatalog.cs` 只遍历公开策略，不能独立执行目标。`TransactionRegistry.cs` 统一校验纯回调，不加载业务类型。`DispatchExtensions.cs` 只从当前执行帧提取 Caller，外部主体不能在事务内自行传入。源码依赖 K0，未反向引用 Scheduling、Execution 或宿主。

## 6. 可编译示例

```csharp
using System;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Execution;

var b = new KernelRuntimeBuilder();
var owner = b.RegisterOwner(new("demo"), new("provider"));
var caller = b.RegisterExternalPrincipal(new("demo"), new("consumer"));
var echo = b.RegisterTransaction(owner, new("demo"), new("echo"), (_, bytes) => bytes,
    TransactionPermissions.ExternalExecutable, new(RejectionPolicy.Consumable,
        v => v.Length == 2, v => v.Length == 2));
b.Export(echo, new());
b.GrantAccess(echo, CallerPrincipal.FromExternal(caller), CapabilityAccessModes.Execute);
using var rt = b.Build();
var client = rt.CreateClient(caller);
var offered = client.Discover(CapabilityAccessModes.Execute).Exports[0];
if (offered.Transaction is not { } handle) throw new InvalidOperationException();
var receipt = rt.Execute(client, handle, EncodedValue.CopyFrom([0xff, 0xfe]));
if (receipt.Status != ExecuteStatus.Committed) throw new InvalidOperationException();
```

## 7. 测试与迁移映射

下列文件均位于 `tests/Avls.Kernel.Tests/Runtime/Dispatch/`。

| 类 | 方法或编号 | 重点 |
|---|---|---|
| `DispatchTests` | F09、`DispatchPermissionsAndRegistryGuards_ShouldEnforceExactPermissionsAndSignatures` | 取消兄弟任务隔离，缺失验证器拒绝，空模式与组合模式不可触发 |
| 同上 | `RejectionPoliciesAndPoisonPrecedence_ShouldDistinguishFaultVsRejectionSettlement`、`Schedule_PastDueAt_ShouldPoisonAndThrowWhileSameInstantSucceeds` | 必要、消费、协议故障和时间前提 |
| `CapabilityExportAuthQueryR31Tests` | R31-T01–T05 | 单一注册、冻结、发现模式、不同主体、多轮门控和不可变目录 |
| 同上 | `R31_T06_OneContractRejectsMalformedInputsBeforeHandler` | 旧双入口等价性迁为同句柄多主体共享输入校验，类型、枚举和长度反例。JSON 规则由 Framework 套件验证 |
| 同上 | R31-T07、R31-A01–A08 | 并发查询和草稿读取、泄漏句柄、真实来源、预测授权、取消、同所有者不可绕过可用性 |
| 同上 | R31-E01–E02 | 真实宿主接纳、查询及写入后输出编码失败回滚 |
| `EncodedContractTests` | C04–C07、T01、T03 | 验证器重入、嵌套故障、查询深度、只读协议故障、约束访问过期帧与暂定结果 |

## 8. 版本演进

R3.1 以独立导出身份承载结构化调用。2026-12-13 的 R4 删除导出执行分支、公共名称查找、Schema、业务 Codec 和泛型定义。调用者应保存真实句柄并显式处理暂定回执。若提供者需要不受公开门控的内部动作，应在装配时注册独立的私有业务动作，绝不能复用旧入口绕过检查。

补充回归 `T02_CapturedQueryAfterReturn_PoisonsActiveCaller`。嵌套查询结束后借用过期视图时，既阻止读取，又通过当前线程的回调栈记录外层违规。单独修改已关闭查询的局部标志会错误放行提交。
