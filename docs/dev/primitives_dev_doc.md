# Foundation.Primitives 模块开发手册（K0）

- **模块路径**：`src/Avls.Kernel/Foundation/Primitives/`
- **命名空间**：`Avls.Kernel.Foundation.Primitives`
- **所属层级**：K0（`Atomic Foundation`）
- **状态**：M1 已实现并通过 Release 零警告编译（`-warnaserror`）

---

## 1. 模块定位与真实子组件依赖图

`Foundation.Primitives` 是 `Avls.Kernel` 最底层的纯基础值层，承载唯一模拟时间坐标、正半开逻辑区间、单调提交版本、ASCII 分段符号标识、实例作用域令牌、`OwnerId` 权威身份、`WorkId`/`WorkOrderKey` 调度标识与 `TransactionToken` 非泛型窄标识。本模块**仅依赖 .NET BCL**，对上层 `State`、`Transactions` 及 K1 模块零反向引用。

```mermaid
flowchart TD
    subgraph BCL[.NET Base Class Library]
        B1[System.Int128 / TimeSpan / CultureInfo / RuntimeHelpers]
    end
    subgraph FP[Avls.Kernel.Foundation.Primitives]
        SR[SymbolRules]
        NS[NamespaceId]
        SN[SymbolName]
        RI[RuntimeId / RuntimeScopeToken / OwnerId]
        LI[LogicalInstant]
        LV[LogicalInterval]
        RV[Revision]
        WI[WorkId / WorkOrderKey]
        TT[TransactionToken / TransactionPermissions / RejectionPolicy]
        KPI[KernelProvenImmutableAttribute]
        UN[Unit]

        NS --> SR
        SN --> SR
        RI --> SR
        RI --> NS
        RI --> SN
        RI --> KPI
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
| `LogicalInstant` | `readonly record struct`；`long Ticks` | 100ns 有符号刻度，`Zero == default`；所有 `+`、`-` 显式使用 `checked`，越界抛 `OverflowException` | 全公开只读值对象，不读取任何墙钟 |
| `LogicalInterval` | `readonly record struct`；`Start`、`End`、`Duration` | 构造强制 `End > Start`，`Duration = End - Start > TimeSpan.Zero`；`TryComputeNonNegativeSpan` 使用 `Int128` 防止极值差溢出 | 公开只读值对象；零长度推进不构造该类型 |
| `Revision` | `readonly record struct`；`long Value` | `0 <= Value <= long.MaxValue`，`Zero == default`；不提供 `Next()` 或自增运算符 | 公开只读值对象；版本递增量由 K0 根提交控制 |
| `NamespaceId` / `SymbolName` / `RuntimeId` | `readonly record struct`；`string? _value` | `segment ('.' segment)*`，`segment := [a-z][a-z0-9_-]*`，长度 `1..128`；`default` 时 `IsValid == false` | 公开值对象，三者类型相互独立，不提供跨类型隐式转换；名称仅作符号标识，不授予权限 |
| `RuntimeScopeToken` | `internal sealed class`；`RuntimeId` | 引用相等性决定所属运行实例，构造函数要求 `RuntimeId.IsValid == true` | 仅 `internal`，外部插件无法构造或伪造 |
| `OwnerId` | `readonly record struct`；`Scope`、`Token`、`Namespace`、`Name` | `IsValid` 要求 `Scope != null && Token > 0 && Namespace.IsValid && Name.IsValid`；合并原所有者与调用参与者为单一权威身份 | 构造函数 `internal`，仅由装配器签发；`Equals` 校验 `ReferenceEquals(Scope, other.Scope)` |
| `WorkId` | `readonly record struct`；`Scope`、`IssuanceSerial` | `IsValid` 要求 `Scope != null && IssuanceSerial > 0`；单调发行永不复用（防 ABA） | 构造函数 `internal`；不参与同刻执行顺序比较 |
| `WorkOrderKey` | `readonly record struct`；`DueAt`、`OrderSequence` | 构造强制 `OrderSequence > 0`；全序为 `DueAt` 升序、同刻 `OrderSequence` 升序（无微步层级） | 公开只读值对象；`OrderSequence` 仅随提交根生效 |
| `TransactionPermissions` | `[Flags] enum` | `None(0)`、`ExternalExecutable(1)`、`InternalInvokable(2)`、`Schedulable(4)`、`Predictable(8)`、`All(15)` | 装配期固定并写入 `TransactionToken` |
| `RejectionPolicy` | `enum` | `MustSucceed(0)`、`Consumable(1)` | 声明式策略，不由异常类型猜测 |
| `TransactionToken` | `readonly record struct`；`Scope`、`RegistrationIndex`、`Owner`、`Namespace`、`Name`、`Permissions`、`DefaultRejectionPolicy`、`ArgsType`、`ResultType` | `RegistrationIndex >= 0`，`Owner.Scope == Scope`，`ArgsType != null`，`ResultType != null` | 构造函数与 `Scope`/`RegistrationIndex` 为 `internal`，解耦 K0 与 K1 Dispatch |
| `KernelProvenImmutableAttribute` | `internal sealed class : Attribute` | 仅标注经过审查的不可变内核值类型 | `internal`，禁止外部类型伪造 |
| `Unit` | `readonly record struct`；`Unit.Value` | 单一零载荷值 `default(Unit)` | 公开不可变值对象，供无返回值事务使用 |

---

## 3. 核心算法、线程安全与复杂度

- **并发与线程安全**：本层所有公共类型均为不可变 `readonly record struct`（`RuntimeScopeToken` 仅包含只读 `RuntimeId`），且全模块零可变静态字段，天然线程安全。
- **跨实例隔离原理**：所有作用域绑定身份（`OwnerId`、`WorkId`、`TransactionToken`）在 `Equals` 中首先比对 `ReferenceEquals(Scope, other.Scope)`。即使两个独立运行实例传入相同的 `"avls.kernel"` 与注册名称，其身份永不相等。
- **时间与空间复杂度**：
  - `LogicalInstant` / `LogicalInterval` / `Revision` / `WorkOrderKey` 算术与比较均为 `O(1)` 时间、`O(1)` 空间（零堆分配）。
  - `SymbolRules.IsValid` 为单遍字符扫描 `O(L)`（`L <= 128`），零堆分配、无正则表达式回溯风险。

---

## 4. 公开接口与返回/异常矩阵

| 接口 / 成员 | 正常返回 | 前置条件失败 / 异常 | 说明 |
|---|---|---|---|
| `LogicalInstant + / -` | 平移后 `LogicalInstant` 或 `TimeSpan` | 溢出抛 `OverflowException` | 显式 `checked`，不截断、不回绕 |
| `LogicalInterval(start, end)` | 有效半开区间 `[start, end)` | `end <= start` 抛 `ArgumentOutOfRangeException`；差值溢出抛 `OverflowException` | `Contains` 遵循左闭右开 |
| `LogicalInterval.TryComputeNonNegativeSpan` | `true` + 非负 `TimeSpan` | `end < start` 或超出 `TimeSpan.MaxValue` 返回 `false` + 诊断文本 | 使用 `Int128` 安全求差 |
| `NamespaceId` / `SymbolName` / `RuntimeId` 构造 | 有效符号值 | `null` 抛 `ArgumentNullException`；非法文法抛 `ArgumentException` | `TryParse` 非法输入返回 `false` |
| `default(...)` 访问 `.Value` | — | 抛 `InvalidOperationException` | `IsValid` 返回 `false`，`ToString()` 返回 `"<uninitialized>"` |
| `WorkOrderKey(dueAt, orderSequence)` | 有效排序键 | `orderSequence <= 0` 抛 `ArgumentOutOfRangeException` | 保证序号严格为正 |

---

## 5. 语义失明与层级依赖自检

- **源码路径**：`src/Avls.Kernel/Foundation/Primitives/*.cs`（共 11 个 `.cs` 文件）。
- **依赖验证**：仅引入 `System.Diagnostics.CodeAnalysis`、`System.Globalization`、`System.Runtime.CompilerServices`、`System.Text.Json.Serialization`（`[JsonConstructor]` 标注以保证 `LogicalInstant`/`Revision`/`LogicalInterval` 在 `JsonValueCodec<T>` 中安全往返不归零），零引用 `Foundation.State`、`Foundation.Transactions` 或任何 `Runtime.*` 命名空间。
- **语义失明与墙钟检查**：静态扫描确认零 `DateTime.Now`、`DateTimeOffset.Now`、`TimeProvider`、`Random`、`System.IO`、`System.Net` 及任何人生/设备业务词汇；零可变静态字段。

---

## 6. 最小可编译接入示例

以下示例仅使用本模块已编译通过的公开值类型展示时间区间计算与排序键比较（完整运行实例身份由 M2 的 `KernelRuntimeBuilder` 签发）：

```csharp
using Avls.Kernel.Foundation.Primitives;

var t0 = new LogicalInstant(TimeSpan.FromHours(9).Ticks);
var t1 = t0 + TimeSpan.FromMinutes(1);
var interval = new LogicalInterval(t0, t1);

var ns = new NamespaceId("sim.core");
var sym = new SymbolName("step");
var k1 = new WorkOrderKey(t1, 1);
var k2 = new WorkOrderKey(t1, 2);
// k1.CompareTo(k2) < 0，interval.Duration == TimeSpan.FromMinutes(1)
```

---

## 7. 测试覆盖矩阵（M1 状态）

| 覆盖目标 | 对应契约 / 验收点 | 测试落地位置（由测试编写者同步维护） | 当前证据状态 |
|---|---|---|---|
| `LogicalInstant` / `LogicalInterval` 算术与极值溢出 | `checked` 算术、`Int128` 跨度 | `tests/Avls.Kernel.Tests/Foundation/Primitives/PrimitivesTests.cs` | 已实现并通过 `dotnet test` |
| `Revision` / `NamespaceId` / `SymbolName` / `RuntimeId` | 文法校验、默认值语义、独立类型身份 | `tests/Avls.Kernel.Tests/Foundation/Primitives/PrimitivesTests.cs` | 已实现并通过 `dotnet test` |
| `OwnerId` / `WorkId` / `WorkOrderKey` / `TransactionToken` | F01 跨作用域隔离、F08 防 ABA、D03 FIFO 排序 | `PrimitivesTests.cs` & `TransactionSessionTests.cs` | 已实现并通过 `dotnet test` |

---

## 8. 版本演进记录

- **2026-12-07（M1 / P1）**：将旧 `src/Avls.Kernel/Primitives/` 中通过审查的 5 个基础原语迁移至 `src/Avls.Kernel/Foundation/Primitives/` 并对齐 K0 文件头；新增 `LogicalInterval`、`RuntimeIdentity`（合并 `OwnerId`，移除独立参与者双身份）、`WorkIdentity`（移除微步维度）、`TransactionToken`、`KernelProvenImmutableAttribute` 与 `Unit`。
- **2026-12-07（M4 缺陷修复）**：为 `LogicalInstant(long ticks)`、`Revision(long value)`、`LogicalInterval(LogicalInstant start, LogicalInstant end)` 添加 BCL `[JsonConstructor]` 特性，防止 `JsonValueCodec<T>` 反序列化只读结构时静默归零。
