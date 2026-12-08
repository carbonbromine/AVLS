# Runtime.Dispatch 模块开发手册（K1）

- **模块路径**：`src/Avls.Kernel/Runtime/Dispatch/`
- **命名空间**：`Avls.Kernel.Runtime.Dispatch`
- **所属层级**：K1（`Simulation Runtime`）
- **状态**：Kernel R3.1 已实现并通过 Release 零警告编译（`-warnaserror`）

---

## 1. 模块定位与真实子组件依赖图

`Runtime.Dispatch` 是 K1 层的统一能力注册、鉴权、结构化桥接与分派核心。在 R3.1 中，本模块在保留强类型事务定义与跨帧双向隔离的基础上，进一步承接**显式公共能力导出与静态授权目录（`CapabilityCatalog`）**、**一等公民只读查询（`QueryHandle<TArgs, TResult>` / `QueryContext`）**、**动态可用性谓词（`AvailabilityPredicate`）**以及**基于 .NET BCL `System.Text.Json` 的厂商无关有界结构化载荷与 Schema 强校验（`StructuredPayload` / `StructuredSchema` / `IStructuredCodec<T>`）**，使强类型调用与动态公共导出共用完全一致的静态授权 + 动态可用性裁决路径。本模块仅依赖 K0（`Primitives`、`State`、`Transactions`）与 BCL，绝不依赖 `Scheduling` 或 `Execution`。

```mermaid
flowchart TD
    subgraph K0["K0: Primitives / State / Transactions"]
        PR["Primitives: OwnerId / CallerPrincipal / ExportId / QueryToken / TransactionToken / CapabilityAccessModes"]
        VI["State: IReadOnlyStateView / ValueSlotIsolation&lt;T&gt;"]
        TX["Transactions: TransactionSession / TransactionContext / ScopedReadOnlyStateView / ITransactionDispatcher / ICallbackScopeTracker"]
    end
    subgraph RD["Avls.Kernel.Runtime.Dispatch"]
        SC["StructuredContracts: StructuredPayload / StructuredPayloadLimits / StructuredSchema / IStructuredCodec&lt;T&gt; / UnitStructuredCodec / DelegateStructuredCodec&lt;T&gt;"]
        EC["ExportContracts: ExportVisibility / AvailabilityContext / AvailabilityPredicate / ExportRegistrationOptions / ExportDescriptor / CapabilityCatalogSnapshot / Receipts"]
        QC["QueryContracts: QueryHandle&lt;TArgs, TResult&gt; / QueryContext / QueryDefinition"]
        TH["TransactionHandle&lt;TArgs, TResult&gt;"]
        TD["TransactionDefinition / TransactionDefinition&lt;TArgs, TResult&gt;"]
        CC["CapabilityCatalog / ExportEntry / AuthorizationStatus / AvailabilityEvaluation"]
        TR["TransactionRegistry : ITransactionDispatcher"]
        DE["DispatchExtensions: Invoke / TryInvokeExport / InvokeExport / Schedule / ScheduleExport / Query / QueryExport / DiscoverExports"]

        EC --> SC
        QC --> SC
        QC --> VI
        QC --> TX
        TH --> PR
        TD --> SC
        TD --> VI
        TD --> TX
        CC --> EC
        CC --> QC
        CC --> TD
        TR --> CC
        TR --> TD
        TR --> TH
        DE --> TR
        DE --> TH
        DE --> QC
        DE --> EC
        DE --> SC
    end
    RD --> K0
```

---

## 2. 核心类型、枚举与字段不变式字典

| 类型 | 类别 / 关键字段 | 合法值与核心不变式 | 读写与权限边界 |
|---|---|---|---|
| `StructuredPayloadLimits` | `public sealed record` | `MaxBytes=65536`、`MaxDepth=16`、`MaxPropertiesPerObject=64`、`MaxArrayLength=128`、`MaxStringLength=4096`（均须 `> 0`） | 防止畸形或超大 JSON 载荷耗尽内存与栈空间 |
| `StructuredPayload` | `public sealed class`；`string RawJson` | 深度不可变，内部仅保存经 `JsonDocument` 解析、禁止注释/尾随逗号/重复键并满足全部物理边界的规范化 JSON 文本；内置 `EmptyObject`（`"{}"`） | 标注 `[KernelProvenImmutable]`；每次 `ParseDocument()` 产出独立只读文档 |
| `StructuredValueKind` / `StructuredPropertySchema` / `StructuredSchema` | `enum` / `sealed record` / `public sealed class` | 支持 `Object`、`String`、`Integer`、`Number`、`Boolean`、`Array`、`Null`；默认 `AllowAdditionalProperties = false` 严格拦截未知字段；定义最大嵌套深度 8、最多 64 属性、64 枚举值、说明最长 256 字符 | 动态调用与查询解码前实际执行类型、必填、额外字段、枚举白名单、区间、长度与可空验证；支持 `ToJsonSchemaString()` |
| `IStructuredCodec<T>` / `UnitStructuredCodec` / `DelegateStructuredCodec<T>` | `public interface` / `public sealed class` | `TryDecode(JsonElement, out T, out string)` 与 `Encode(T) -> StructuredPayload` | 仅在装配期显式注册，严禁基于调用方类型名或反射动态激活；`Unit` 自动回落至 `UnitStructuredCodec.Instance` |
| `ExportVisibility` | `enum` | `ExplicitGrantsOnly(0)`（默认最小权限）、`RuntimeOwners(1)`（允许同实例注册 `OwnerId` 在非 `Predict` 常规入口访问） | 任何可见性均**绝不自动授权** `ExternalPrincipalId` 或跨所有者 `Predict` |
| `AvailabilityContext` / `AvailabilityPredicate` | `readonly record struct` / `public delegate` | `(IReadOnlyStateView state, AvailabilityContext context) -> bool`；`context` 含 `Caller`、`RequestedMode`、`ExportId`、`Now`、`Revision` | `state` 绑定到能力提供者 `Owner`，回调结束后立即 `Invalidate()`；返回 `false` 为普通不可用，抛异常/越权/重入视为插件协议违规 |
| `ExportRegistrationOptions` | `public sealed record` | `required PublicName`（1..128 ASCII、全局不区分大小写唯一防冲突、精确匹配查找）、`required Description`（1..512）、`required InputSchema`、可选 `OutputSchema`、`Visibility`、`Availability`、`ContractVersion`（<=32）、`Metadata`（<=32 项，键 <=64，值 <=256） | 描述与元数据仅作发现与诊断，绝不参与鉴权 |
| `ExportDescriptor` / `CapabilityCatalogSnapshot` | `public sealed record` | 不可变 DTO，不暴露内部句柄/委托；`AllowedModes` 为针对本次调用主体在当前状态下已通过静态授权与动态可用性的入口模式子集；`Exports` 按固定注册序排列 | `Discover` / `TryResolveExportDescriptor` 在单一一致状态视图上计算 |
| `ExportInvokeStatus` / `StructuredInvokeReceipt` | `enum` / `sealed record` | `Succeeded(0)`、`NotFound(1)`、`Unauthorized(2)`、`NotAvailable(3)`、`InvalidInput(4)` | `TryInvokeExport` 负状态不投毒事务；未导出私有定义统一归为 `NotFound` 避免信息泄漏 |
| `QueryStatus` / `QueryReceipt<TResult>` / `StructuredQueryReceipt` | `enum` / `sealed record` | `Succeeded(0)`、`NotFound(1)`、`Unauthorized(2)`、`NotAvailable(3)`、`InvalidInput(4)`、`Faulted(5)` | 零提交、零时间推进、零同刻预算消耗；双向隔离入参与结果 |
| `QueryHandle<TArgs, TResult>` / `QueryContext` | `readonly record struct` / `public sealed class` | `QueryHandle` 封装 `QueryToken`，验证泛型签名匹配；`QueryContext` 仅暴露 `Read`/`TryRead`/`GetLastWriteRevision` 及 `RuntimeId`/`Owner`/`Caller`/`Now`/`Revision` | 绑定发起线程与活动作用域，退出回调立即失效；零写/调度/重入能力 |
| `TransactionHandle<TArgs, TResult>` / `TransactionDefinition` | `readonly record struct` / `internal abstract` | 封装 `Token`、同步 `_handler`、双向 `ValueSlotIsolation<T>` 及可选 `IStructuredCodec<T>` | 每个命令或查询定义至多创建一个公共导出 |
| `CapabilityCatalog` / `TransactionRegistry` | `internal sealed` | 统一持有命令、查询、导出与静态 `_grants[(ExportId, CallerPrincipal)]`；`Freeze()` 后不可变更 | 全入口共享 `AuthorizeCommandStatic` / `AuthorizeQueryStatic` / `EvaluateAvailability` |

---

## 3. 核心算法、统一鉴权、双向隔离与复杂度

- **统一静态授权算法（`CapabilityCatalog.AuthorizeCommandStatic` / `AuthorizeQueryStatic`）**：
  1. 校验 `caller.IsValid && ReferenceEquals(caller.Scope, _scope)`。
  2. 对命令，映射 `requestedMode` 至 `TransactionPermissions` 并校验 `(definition.Token.Permissions & requiredTrigger) == requiredTrigger`；任何 `GrantAccess` 都不能越过定义自身未开放的触发入口。
  3. **所有者自身调用**：
     - 内部强类型路径（`explicitPublicPath == false`）：直接放行，不受公共导出与动态可用性限制；
     - 显式公共导出路径（`explicitPublicPath == true`，如 `InvokeExport`/`ExecuteExport`/`ScheduleExport`/`QueryExport`）：要求目标已导出，且仍须评估 `AvailabilityPredicate`。
  4. **非所有者主体（其他 `OwnerId` 或 `ExternalPrincipalId`）**：
     - 目标必须已显式导出（防止泄露句柄越权调用私有定义，满足 R31-A02）；
     - 校验 `HasStaticExportGrant`：若 `caller.Kind == Owner && entry.Visibility == RuntimeOwners && mode != CapabilityAccessModes.Predict` 自动放行，否则必须命中 `_grants[(entry.Id, caller)]` 对应位；
     - 标记 `shouldEvaluateAvailability = true`，执行期必须复核动态可用性。
- **动态可用性防 TOCTOU 与故障区分（R31-D07）**：
  - `EvaluateAvailability` 为提供者 `Owner` 构造线程受限 `ScopedReadOnlyStateView`，并压入 `ICallbackScopeTracker` 重入防线；退出时必 `PopScope()` + `Invalidate()`。
  - 返回 `false` 仅表示普通不可用（事务内 `TryInvokeExport` 返回 `NotAvailable`，`Invoke`/`Schedule` 走 `CAPABILITY_UNAVAILABLE` 普通拒绝，`Query` 返回 `NotAvailable`）；
  - 谓词抛出异常、越权读取、视图逃逸或同线程重入均置 `IsProtocolViolation = true`，绝不折算为 `false`，事务内直接 `session.Poison(ex)`，发现/查询直接报错或返回 `Faulted`。
- **同步联合调用与结构化编码回滚（R31-E02）**：
  - `InvokeInSession<TArgs, TResult>` 保持三阶段双向隔离：入帧前冻结入参 → 切换至被调 `Owner` 执行帧并传播真实 `caller`、物化入参、执行并冻结返回值 → 恢复父帧后物化返回值副本（失败立即投毒）。
  - `InvokeExportInSession` 先校验导出存在性、静态授权、Schema 与解码冻结，再基于 `session.Draft.CurrentState` 评估动态可用性；执行 `ExecuteFrozenInSession` 后调用 `EncodeStructuredResult`——若在已修改草稿状态后编码抛异常，立即 `session.Poison(ex)` 强制回滚整根事务。
- **事务内与外部只读查询（R31-D09）**：
  - 强类型 `ExecuteTypedQueryInView` 与结构化 `ExecuteExportQueryInView` 共用同一引擎：事务内读取 `session.Draft.CurrentState`（可见同事务先前写入），外部经 `RuntimeClient` 读取最新已提交根 `Volatile.Read(ref _currentRoot).State`；均不发布 `CommitRoot`、不递增 `Revision`、不消耗 `SameInstantWorkCount`。
- **复杂度**：
  - 命令与查询解析通过连续数组索引 `O(1)` 定位；
  - 导出名称查找通过大小写不敏感字典 + 精确 Ordinal 复核 `O(1)` 定位；
  - `Discover` 按固定注册序扫描导出表 `O(E · M)`（`E` 为导出数，`M <= 5` 为模式位数），结果顺序完全确定。

---

## 4. 公开接口与返回/异常矩阵

| 公开入口 | 正常返回 | 抛出前是否投毒 | 失败与权限矩阵 |
|---|---|---|---|
| `DispatchExtensions.Invoke<TArgs, TResult>` | 深度隔离后的 `TResult` | 协议/权限错误投毒；公共不可用走业务拒绝 | 默认/跨实例/类型不匹配句柄抛 `ArgumentException`；未授权/私有未导出/缺 `InternalInvokable` 抛 `UnauthorizedAccessException`；跨所有者公共不可用抛 `TransactionRejectedException(CAPABILITY_UNAVAILABLE)`；超 `MaxInvokeDepth`/编解码失败/谓词违规抛 `InvalidOperationException` |
| `DispatchExtensions.TryInvokeExport`（`ExportId` / `string`） | `StructuredInvokeReceipt` | 仅帧失效、谓词违规、处理器异常或结果编码失败时投毒 | 未找到（含私有定义）返回 `NotFound`；未授权返回 `Unauthorized`；Schema/解码失败返回 `InvalidInput`；动态不可用返回 `NotAvailable`（均不投毒）；目标调用 `Reject` 抛出 `TransactionRejectedException` |
| `DispatchExtensions.InvokeExport`（`ExportId` / `string`） | `StructuredPayload` | 遵循 `TryInvokeExport` + `Reject` | 非 `Succeeded` 时调用 `ctx.Reject("EXPORT_<STATUS>", ...)` 拒绝整根事务 |
| `DispatchExtensions.Schedule<TArgs, TResult>` | 永不复用的 `WorkId` | 协议/权限/策略覆盖错误投毒；公共不可用走业务拒绝 | 非所有者覆盖 `rejectionPolicyOverride` 或无权调度抛 `UnauthorizedAccessException`；`dueAt < Now` 抛 `ArgumentOutOfRangeException`；超 `MaxPendingWork` 抛 `InvalidOperationException`；公共不可用抛 `TransactionRejectedException(CAPABILITY_UNAVAILABLE)` |
| `DispatchExtensions.ScheduleExport` | 永不复用的 `WorkId` | 谓词违规/容量/时间违规投毒；静/动态校验不通过走 `Reject` | 校验静态授权、Schema、解码冻结与当前草稿动态可用性后，以 `isPublicPath: true, encodeStructuredResult: true` 暂存 |
| `DispatchExtensions.Query<TArgs, TResult>` / `QueryExport` | `QueryReceipt<TResult>` / `StructuredQueryReceipt` | 仅协议违规（`isProtocolViolation`）投毒 | `NotFound` / `Unauthorized` / `NotAvailable` / `InvalidInput` 干净返回回执不投毒；回调异常/越权/逃逸/重入投毒并抛 `InvalidOperationException` |
| `DispatchExtensions.DiscoverExports` | `CapabilityCatalogSnapshot` | 谓词协议违规投毒 | 在当前草稿 `CurrentState` 上按固定注册序返回当前 `Owner` 已授权且可用的导出描述 |
| `StructuredPayload.FromJson` / `TryFromJson` | `StructuredPayload` / `bool` | 无 | 超出 `StructuredPayloadLimits`、重复键、注释或尾随逗号时抛 `ArgumentException` 或返回 `false` |
| `StructuredSchema.TryValidate` / `ToJsonSchemaString` | `bool` / JSON Schema 文本 | 无 | 严格检查类型、必填字段、未知字段、枚举白名单、数值范围与数组/字符串长度 |

---

## 5. 语义失明与层级依赖自检

- **源码路径**：`src/Avls.Kernel/Runtime/Dispatch/*.cs`（共 **8** 个 `.cs` 文件：`CapabilityCatalog.cs`、`DispatchExtensions.cs`、`ExportContracts.cs`、`QueryContracts.cs`、`StructuredContracts.cs`、`TransactionDefinition.cs`、`TransactionHandle.cs`、`TransactionRegistry.cs`）。
- **依赖验证**：仅引用 `Avls.Kernel.Foundation.Primitives`、`Avls.Kernel.Foundation.State`、`Avls.Kernel.Foundation.Transactions` 与 BCL（含 `System.Text.Json`）；零引用 `Runtime.Scheduling`、`Runtime.Execution` 或任何第三方 NuGet 包。
- **静态自检**：无通用事件总线、无状态变化路由、无 LLM 厂商 SDK 或提示词协议、无反射动态激活、无可变静态字段、无墙钟或业务领域词汇。

---

## 6. 最小可编译接入示例

以下示例演示使用 R3.1 真实 API 注册强类型与导出工具命令、只读查询、动态可用性谓词、静态授权，并在事务内部通过 `TryInvokeExport`、`QueryExport` 与 `DiscoverExports` 协作：

```csharp
using System.Text.Json;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;

var builder = new KernelRuntimeBuilder();
var vaultOwner = builder.RegisterOwner(new NamespaceId("sim.vault"), new SymbolName("ledger"));
var callerOwner = builder.RegisterOwner(new NamespaceId("sim.actor"), new SymbolName("coordinator"));
var balanceKey = builder.RegisterState(vaultOwner, new SymbolName("balance"), 100);
var lockedKey = builder.RegisterState(vaultOwner, new SymbolName("locked"), false);

var intArgsSchema = StructuredSchema.Object([new StructuredPropertySchema("delta", StructuredSchema.Integer(minimum: 1))]);
var intCodec = new DelegateStructuredCodec<int>(
    el => el.TryGetProperty("delta", out var p) && p.TryGetInt32(out var v)
        ? (true, v, string.Empty)
        : (false, 0, "Missing integer 'delta'."),
    v => StructuredPayload.FromJson($"{{\"balance\":{v}}}"));

var (_, depositExport) = builder.RegisterTool<int, int>(
    vaultOwner,
    new NamespaceId("sim.vault"),
    new SymbolName("deposit"),
    (ctx, delta) =>
    {
        var next = ctx.Read(balanceKey) + delta;
        ctx.Write(balanceKey, next);
        return next;
    },
    TransactionPermissions.ExternalExecutable | TransactionPermissions.InternalInvokable,
    new ExportRegistrationOptions
    {
        PublicName = "vault.deposit",
        Description = "增加账本余额",
        InputSchema = intArgsSchema,
        Availability = (state, _) => !state.Read(lockedKey)
    },
    structuredArgsCodec: intCodec,
    structuredResultCodec: intCodec);

var (_, balanceQueryExport) = builder.RegisterQueryTool<Unit, int>(
    vaultOwner,
    new NamespaceId("sim.vault"),
    new SymbolName("get_balance"),
    (qctx, _) => qctx.Read(balanceKey),
    new ExportRegistrationOptions
    {
        PublicName = "vault.balance",
        Description = "查询当前余额",
        InputSchema = StructuredSchema.EmptyObject()
    },
    structuredResultCodec: intCodec);

builder.GrantAccess(depositExport, callerOwner, CapabilityAccessModes.Invoke);
builder.GrantAccess(balanceQueryExport, callerOwner, CapabilityAccessModes.Query);

var coordinatorTx = builder.RegisterTransaction<Unit, int>(
    callerOwner,
    new NamespaceId("sim.actor"),
    new SymbolName("run"),
    (ctx, _) =>
    {
        var catalog = ctx.DiscoverExports();
        var invokeReceipt = ctx.TryInvokeExport("vault.deposit", StructuredPayload.FromJson("{\"delta\":25}"));
        var queryReceipt = ctx.QueryExport(balanceQueryExport, StructuredPayload.EmptyObject);
        return invokeReceipt.Status == ExportInvokeStatus.Succeeded && queryReceipt.Status == QueryStatus.Succeeded
            ? catalog.Exports.Count
            : -1;
    },
    TransactionPermissions.ExternalExecutable);
```

---

## 7. 测试覆盖矩阵

| 覆盖目标 | 对应验收编号 | 实际测试位置与方法 | 当前证据状态 |
|---|---|---|---|
| 同句柄多实例复用、参数隔离与取消仅移除目标实例 | F09 | `tests/Avls.Kernel.Tests/Runtime/Dispatch/DispatchTests.cs` (`F09_SingleHandleMultipleInstances_CancelOnePreservesDefinitionAndSiblings`) | 已实现并通过 `dotnet test` |
| 四类入口权限标志、注册防重、冻结拒写与非法句柄/类型校验 | F03 / R31-D05 | `tests/Avls.Kernel.Tests/Runtime/Dispatch/DispatchTests.cs` (`DispatchPermissionsAndRegistryGuards_ShouldEnforceExactPermissionsAndSignatures`) | 已实现并通过 `dotnet test` |
| `MustSucceed` / `Consumable` 拒绝结算与投毒绝对优先原则 | F18 | `tests/Avls.Kernel.Tests/Runtime/Dispatch/DispatchTests.cs` (`RejectionPoliciesAndPoisonPrecedence_ShouldDistinguishFaultVsRejectionSettlement`) | 已实现并通过 `dotnet test` |
| `Schedule(dueAt < Now)` 投毒拒绝与同刻 `dueAt == Now` 入表 | 调度前提 | `tests/Avls.Kernel.Tests/Runtime/Dispatch/DispatchTests.cs` (`Schedule_PastDueAt_ShouldPoisonAndThrowWhileSameInstantSucceeds`) | 已实现并通过 `dotnet test` |
| 显式导出、静态授权、动态可用性（防 TOCTOU 与谓词违规）、结构化 Schema/编解码与只读查询 | R31-D05–D09 / R31-A02 / R31-E02 | `DispatchTests.cs`、`RuntimeExecutionTests.cs`、`LifeCoreAcceptanceTests.cs` | 随 R3.1 统一能力与查询测试验证 |

---

## 8. 版本演进记录

- **2026-12-07（R3 M1 / P1）**：新建 `Runtime.Dispatch` 替代旧 `Messaging`，统一为静态注册句柄、同步 `Invoke` 与 `Schedule` 扩展入口。
- **2026-12-07（R3 M4）**：对齐测试覆盖矩阵至 `DispatchTests.cs`。
- **2026-12-07（R3.1 升级）**：
  1. 新增 `StructuredContracts.cs`、`ExportContracts.cs`、`QueryContracts.cs` 与 `CapabilityCatalog.cs`（模块由 4 个文件扩展至 8 个文件）；
  2. 引入默认私有 + 显式单导出 + 统一静态授权（`ExportVisibility`、`GrantAccess`）+ 动态可用性谓词（`AvailabilityPredicate`）；
  3. 引入一等公民只读查询（`QueryHandle<TArgs, TResult>`、`QueryContext`）与基于 BCL `System.Text.Json` 的有界 `StructuredPayload` / `StructuredSchema` / `IStructuredCodec<T>`；
  4. `DispatchExtensions` 新增 `TryInvokeExport`、`InvokeExport`、`ScheduleExport`、`Query`、`QueryExport`、`DiscoverExports`；
  5. **迁移说明**：跨所有者 `Invoke` / `Schedule` 现要求目标已显式导出且对调用方授权（否则即使持有泄露句柄也会被统一鉴权拒绝，满足 R31-A02）。
