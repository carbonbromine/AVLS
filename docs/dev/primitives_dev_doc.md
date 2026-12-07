# Foundation.Primitives 模块开发手册（K0）

- **模块路径**：`src/Avls.Kernel/Foundation/Primitives/`
- **命名空间**：`Avls.Kernel.Foundation.Primitives`
- **所属层级**：K0（`Atomic Foundation`）
- **状态**：Kernel R3.1 已实现并通过 Release 零警告编译（`-warnaserror`）

---

## 1. 模块定位与真实子组件依赖图

`Foundation.Primitives` 是 `Avls.Kernel` 最底层的纯基础值层，承载唯一模拟时间坐标、正半开逻辑区间、单调提交版本、ASCII 分段符号标识、实例作用域令牌、领域权威身份（`OwnerId`）、外部授权主体与统一调用主体（`ExternalPrincipalId` / `CallerPrincipal`）、防 ABA 调度标识（`WorkId` / `WorkOrderKey`）、非泛型事务窄标识（`TransactionToken`）以及公共能力导出与只读查询原语（`ExportId` / `QueryToken` / `CapabilityOperationKind` / `CapabilityAccessModes`）。本模块**仅依赖 .NET BCL**，对上层 `State`、`Transactions` 及 K1 模块零反向引用。

```mermaid
flowchart TD
    subgraph BCL[".NET Base Class Library"]
        B1["System.Int128 / TimeSpan / CultureInfo / RuntimeHelpers / System.Text.Json.Serialization"]
    end
    subgraph FP["Avls.Kernel.Foundation.Primitives"]
        SR["SymbolRules"]
        NS["NamespaceId"]
        SN["SymbolName"]
        RI["RuntimeId / RuntimeScopeToken / OwnerId"]
        PI["ExternalPrincipalId / CallerPrincipal / CallerPrincipalKind"]
        CI["ExportId / QueryToken / CapabilityOperationKind / CapabilityAccessModes"]
        LI["LogicalInstant"]
        LV["LogicalInterval"]
        RV["Revision"]
        WI["WorkId / WorkOrderKey"]
        TT["TransactionToken / TransactionPermissions / RejectionPolicy"]
        KPI["KernelProvenImmutableAttribute"]
        UN["Unit"]

        NS --> SR
        SN --> SR
        RI --> SR
        RI --> NS
        RI --> SN
        RI --> KPI
        PI --> RI
        PI --> NS
        PI --> SN
        PI --> KPI
        CI --> RI
        CI --> NS
        CI --> SN
        CI --> KPI
        LV --> LI
        WI --> RI
        WI --> LI
        WI --> KPI
        TT --> RI
        TT --> NS
        TT --> SN
        TT --> KPI
        UN --> KPI
    end
    FP --> BCL
```

---

## 2. 核心类型、枚举与字段不变式字典

| 类型 | 类别 / 关键字段 | 合法值与核心不变式 | 读写与伪造边界 |
|---|---|---|---|
| `LogicalInstant` | `readonly record struct`；`long Ticks` | 100ns 有符号刻度，`Zero == default`；所有 `+`、`-` 显式使用 `checked`，越界抛 `OverflowException` | 全公开只读值对象，不读取任何墙钟；带 `[JsonConstructor]` |
| `LogicalInterval` | `readonly record struct`；`Start`、`End`、`Duration` | 构造强制 `End > Start`，`Duration = End - Start > TimeSpan.Zero`；`TryComputeNonNegativeSpan` 使用 `Int128` 防止极值差溢出 | 公开只读值对象；零长度推进不构造该类型；带 `[JsonConstructor]` |
| `Revision` | `readonly record struct`；`long Value` | `0 <= Value <= long.MaxValue`，`Zero == default`；不提供 `Next()` 或自增运算符 | 公开只读值对象；版本递增由 K0 根提交控制；带 `[JsonConstructor]` |
| `NamespaceId` / `SymbolName` / `RuntimeId` | `readonly record struct`；`string? _value` | `segment ('.' segment)*`，`segment := [a-z][a-z0-9_-]*`，长度 `1..128`；`default` 时 `IsValid == false` | 公开值对象，三者类型相互独立，不提供跨类型隐式转换；名称仅作符号标识，不授予权限 |
| `RuntimeScopeToken` | `internal sealed class`；`RuntimeId` | 引用相等性决定所属运行实例，构造函数要求 `RuntimeId.IsValid == true` | 仅 `internal`，外部插件无法构造或伪造 |
| `OwnerId` | `readonly record struct`；`Scope`、`Token`、`Namespace`、`Name` | `IsValid` 要求 `Scope != null && Token > 0 && Namespace.IsValid && Name.IsValid && Scope.RuntimeId.IsValid`；合并原所有者与调用参与者为单一权威身份 | 构造函数 `internal`，仅由装配器签发；`Equals` 校验 `ReferenceEquals(Scope, other.Scope)` |
| `ExternalPrincipalId` | `readonly record struct`；`Scope`、`Token`、`Namespace`、`Name` | `IsValid` 要求 `Scope != null && Token > 0 && Namespace.IsValid && Name.IsValid && Scope.RuntimeId.IsValid`；用于区分不同外部调用主体（宿主客户端/模型适配器/观测者） | 构造函数 `internal`，仅由 `KernelRuntimeBuilder.RegisterExternalPrincipal` 签发；不可伪造，防止外部参数自报 `OwnerId` |
| `CallerPrincipalKind` | `enum` | `None(0)`、`Owner(1)`、`External(2)`、`RuntimeAdmin(3)` | `RuntimeAdmin` 仅限内核内部/受信装配层构造，绝不可由普通外部客户端自报 |
| `CallerPrincipal` | `readonly record struct`；`Scope`、`Kind`、`Owner`、`ExternalPrincipal` | 统一调用主体，承载执行帧 `Caller` / `Origin`、`WorkIssuer.Principal` 及静态 `GrantAccess` 目标；`IsValid` 校验内部作用域与对应子身份完全一致 | 仅可通过 `FromOwner(OwnerId)`、`FromExternal(ExternalPrincipalId)` 或内部 `CreateAdmin(scope)` 构造；不包含隐式权限继承语义 |
| `CapabilityOperationKind` | `enum` | `Command(0)`（事务型命令）、`Query(1)`（纯只读查询） | 仅做运行层读写性质区分，不包含任何业务领域分类 |
| `CapabilityAccessModes` | `[Flags] enum` | `None(0)`、`Execute(1)`、`Invoke(2)`、`Schedule(4)`、`Predict(8)`、`Query(16)`、`AllCommandModes(15)` | 静态授权与目标定义声明的入口标志取交集；查询不参与调度或预测入口 |
| `ExportId` | `readonly record struct`；`Scope`、`ExportIndex`、`PublicName`、`Kind` | `ExportIndex >= 0`、`!string.IsNullOrWhiteSpace(PublicName)`、`Scope != null`；与内部定义注册索引解耦 | 构造函数与 `Scope`/`ExportIndex` 为 `internal`；持有 `ExportId` 不等于拥有调用权限，执行时须经统一静态与动态鉴权 |
| `QueryToken` | `readonly record struct`；`Scope`、`RegistrationIndex`、`Owner`、`Namespace`、`Name`、`ArgsType`、`ResultType` | 与 `TransactionToken` 对称的非泛型只读查询窄标识；`RegistrationIndex >= 0`、`Owner.Scope == Scope` | 构造函数与 `Scope`/`RegistrationIndex` 为 `internal`，不携带委托实现，保持 K0 零反向依赖 K1 |
| `WorkId` | `readonly record struct`；`Scope`、`IssuanceSerial` | `IsValid` 要求 `Scope != null && IssuanceSerial > 0`；单调发行永不复用（防 ABA） | 构造函数 `internal`；不参与同刻执行顺序比较 |
| `WorkOrderKey` | `readonly record struct`；`DueAt`、`OrderSequence` | 构造强制 `OrderSequence > 0`；全序为 `DueAt` 升序、同刻 `OrderSequence` 升序（无微步层级） | 公开只读值对象；`OrderSequence` 仅随提交根生效 |
| `TransactionPermissions` | `[Flags] enum` | `None(0)`、`ExternalExecutable(1)`、`InternalInvokable(2)`、`Schedulable(4)`、`Predictable(8)`、`All(15)` | 装配期**必须显式声明**并写入 `TransactionToken`（R3.1 取消隐式默认 `All`） |
| `RejectionPolicy` | `enum` | `MustSucceed(0)`、`Consumable(1)` | 声明式策略，不由异常类型猜测 |
| `TransactionToken` | `readonly record struct`；`Scope`、`RegistrationIndex`、`Owner`、`Namespace`、`Name`、`Permissions`、`DefaultRejectionPolicy`、`ArgsType`、`ResultType` | `RegistrationIndex >= 0`，`Owner.Scope == Scope`，`ArgsType != null`，`ResultType != null` | 构造函数与 `Scope`/`RegistrationIndex` 为 `internal`，解耦 K0 与 K1 Dispatch |
| `KernelProvenImmutableAttribute` | `internal sealed class : Attribute` | 仅标注经过审查的不可变内核值类型 | `internal`，禁止外部类型伪造 |
| `Unit` | `readonly record struct`；`Unit.Value` | 单一零载荷值 `default(Unit)` | 公开不可变值对象，供无载荷命令与查询使用 |

---

## 3. 核心算法、线程安全与复杂度

- **并发与线程安全**：本层所有公共类型均为不可变 `readonly record struct`（`RuntimeScopeToken` 仅包含只读 `RuntimeId`），且全模块零可变静态字段，天然无锁线程安全。
- **跨实例隔离原理**：所有作用域绑定身份（`OwnerId`、`ExternalPrincipalId`、`CallerPrincipal`、`ExportId`、`QueryToken`、`WorkId`、`TransactionToken`）在 `Equals` 中首先比对 `ReferenceEquals(Scope, other.Scope)`。即使两个独立运行实例使用完全相同的 `RuntimeId`、命名空间、名称与注册顺序，其签发的任何身份与句柄均永不相等。
- **主体身份不可伪造性与最小权限**：
  - `ExternalPrincipalId` 与 `OwnerId` 类型隔离，防止外部接口误将领域所有者凭证作为普通参数传入。
  - `CallerPrincipal.FromOwner` / `FromExternal` 校验子身份有效且保留原始 `Scope`；`CreateAdmin` 为 `internal`，外部程序集无法构造 `RuntimeAdmin` 主体。
- **时间与空间复杂度**：
  - `LogicalInstant` / `LogicalInterval` / `Revision` / `WorkOrderKey` / `CallerPrincipal` / `ExportId` 比较与算术均为 `O(1)` 时间、`O(1)` 空间（零堆分配）。
  - `SymbolRules.IsValid` 为单遍 ASCII 扫描 `O(L)`（`L <= 128`），零堆分配、无正则回溯风险。

---

## 4. 公开接口与返回/异常矩阵

| 接口 / 成员 | 正常返回 | 前置条件失败 / 异常 | 说明 |
|---|---|---|---|
| `LogicalInstant + / -` | 平移后 `LogicalInstant` 或 `TimeSpan` | 溢出抛 `OverflowException` | 显式 `checked`，不截断、不回绕 |
| `LogicalInterval(start, end)` | 有效半开区间 `[start, end)` | `end <= start` 抛 `ArgumentOutOfRangeException`；差值溢出抛 `OverflowException` | `Contains` 遵循左闭右开 |
| `LogicalInterval.TryComputeNonNegativeSpan` | `true` + 非负 `TimeSpan` | `end < start` 或超出 `TimeSpan.MaxValue` 返回 `false` + 诊断文本 | 使用 `Int128` 安全求差 |
| `NamespaceId` / `SymbolName` / `RuntimeId` 构造 | 有效符号值 | `null` 抛 `ArgumentNullException`；非法文法抛 `ArgumentException` | `TryParse` 非法输入返回 `false` |
| `CallerPrincipal.FromOwner(owner)` | 绑定同作用域的 `Owner` 主体 | `owner` 未初始化时抛 `ArgumentException` | `Kind == CallerPrincipalKind.Owner` |
| `CallerPrincipal.FromExternal(principal)` | 绑定同作用域的 `External` 主体 | `principal` 未初始化时抛 `ArgumentException` | `Kind == CallerPrincipalKind.External` |
| `default(...)` 访问 `.Value` | — | 抛 `InvalidOperationException` | `IsValid` 返回 `false`，`ToString()` 返回 `"<uninitialized>"` |
| `WorkOrderKey(dueAt, orderSequence)` | 有效排序键 | `orderSequence <= 0` 抛 `ArgumentOutOfRangeException` | 保证序号严格为正 |
| `ExportId` / `QueryToken` / `TransactionToken` 比较 | 确定性全序比较值 | 无异常（未初始化实例排在有效实例之前） | `Equals` 严格检查 `ReferenceEquals(Scope, other.Scope)` |

---

## 5. 语义失明与层级依赖自检

- **源码路径**：`src/Avls.Kernel/Foundation/Primitives/*.cs`（共 **13** 个 `.cs` 文件：在 R3 11 个文件基础上新增 `CapabilityIdentity.cs` 与 `PrincipalIdentity.cs`）。
- **依赖验证**：仅引入 `System.Diagnostics.CodeAnalysis`、`System.Globalization`、`System.Runtime.CompilerServices`、`System.Text.Json.Serialization`，零引用 `Foundation.State`、`Foundation.Transactions` 或任何 `Runtime.*` 命名空间。
- **语义失明与墙钟检查**：`ArchitectureBoundaryTests` 静态与反射验证确认零 `DateTime.Now`、`DateTimeOffset.Now`、`TimeProvider`、`Random`、`System.IO`、`System.Net` 及任何人生/设备业务词汇；零可变静态字段。

---

## 6. 最小可编译接入示例

以下示例使用 R3.1 真实公开原语演示逻辑时间区间、排序键、外部主体装配与统一 `CallerPrincipal` 构造：

```csharp
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Runtime.Execution;

var t0 = new LogicalInstant(TimeSpan.FromHours(9).Ticks);
var t1 = t0 + TimeSpan.FromMinutes(1);
var interval = new LogicalInterval(t0, t1);

var k1 = new WorkOrderKey(t1, 1);
var k2 = new WorkOrderKey(t1, 2);

var builder = new KernelRuntimeBuilder();
var owner = builder.RegisterOwner(new NamespaceId("sim.core"), new SymbolName("device"));
var ext = builder.RegisterExternalPrincipal(new NamespaceId("ext.host"), new SymbolName("operator"));

CallerPrincipal ownerPrincipal = CallerPrincipal.FromOwner(owner);
CallerPrincipal externalPrincipal = CallerPrincipal.FromExternal(ext);
CapabilityAccessModes commandModes = CapabilityAccessModes.Execute | CapabilityAccessModes.Schedule;
// k1.CompareTo(k2) < 0, interval.Duration == TimeSpan.FromMinutes(1),
// ownerPrincipal.Kind == CallerPrincipalKind.Owner, externalPrincipal.Kind == CallerPrincipalKind.External
```

---

## 7. 测试覆盖矩阵

| 覆盖目标 | 对应契约 / 验收点 | 实际测试落地位置 | 当前证据状态 |
|---|---|---|---|
| `LogicalInstant` / `LogicalInterval` 算术与极值溢出 | `checked` 算术、`Int128` 跨度 | `tests/Avls.Kernel.Tests/Foundation/Primitives/PrimitivesTests.cs` | 已实现并通过 `dotnet test` |
| `Revision` / `NamespaceId` / `SymbolName` / `RuntimeId` | 文法校验、默认值语义、独立类型身份 | `tests/Avls.Kernel.Tests/Foundation/Primitives/PrimitivesTests.cs` | 已实现并通过 `dotnet test` |
| `OwnerId` / `WorkId` / `WorkOrderKey` / `TransactionToken` | F01 跨作用域隔离、F08 防 ABA、D03 FIFO 排序 | `PrimitivesTests.cs` & `TransactionSessionTests.cs` | 已实现并通过 `dotnet test` |
| `ExternalPrincipalId` / `CallerPrincipal` / `ExportId` / `QueryToken` / `CapabilityAccessModes` | R31-D04 外部主体绑定、R31-D05 显式权限、R31-D09 查询原语 | `DispatchTests.cs`、`RuntimeExecutionTests.cs`、`ArchitectureBoundaryTests.cs` | 随 R3.1 统一鉴权与能力目录套件验证 |

---

## 8. 版本演进记录

- **2026-12-07（R3 M1 / P1）**：建立 `src/Avls.Kernel/Foundation/Primitives/` 11 个基础原语文件，合并单一 `OwnerId`、移除微步维度、引入 `LogicalInterval` 与 `TransactionToken`。
- **2026-12-07（R3 M4 修复）**：为 `LogicalInstant`、`Revision`、`LogicalInterval` 标注 BCL `[JsonConstructor]`，确保 `JsonValueCodec<T>` 反序列化往返不归零。
- **2026-12-07（R3.1 升级）**：新增 `PrincipalIdentity.cs`（`ExternalPrincipalId`、`CallerPrincipal`、`CallerPrincipalKind`）与 `CapabilityIdentity.cs`（`ExportId`、`QueryToken`、`CapabilityOperationKind`、`CapabilityAccessModes`），为统一鉴权、执行帧 `Origin`/`Caller`/`Owner` 溯源、显式公共能力导出与一等公民只读查询提供不可伪造的 K0 原语支持；迁移影响：零破坏性修改既有值类型语义，所有外部身份需通过 `RegisterExternalPrincipal` / `CallerPrincipal` 构造。
