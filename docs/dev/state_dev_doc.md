# Foundation.State 模块开发手册（K0）

- **模块路径**：`src/Avls.Kernel/Foundation/State/`
- **命名空间**：`Avls.Kernel.Foundation.State`
- **所属层级**：K0（`Atomic Foundation`）
- **状态**：M1 已实现并通过 Release 零警告编译（`-warnaserror`）

---

## 1. 模块定位与真实子组件依赖图

`Foundation.State` 是权威变量管理器，负责装配期状态槽位注册、唯一写权限（`OwnerId`）、可选读取白名单（`AllowedReaders`）、跨边界双向深度隔离（`DirectValueSafety` + `IValueCodec<T>`）以及不可变持久存储 `StateStore` 与无锁并发快照 `StateSnapshot`。本模块仅依赖 `Foundation.Primitives` 与 BCL。

```mermaid
flowchart TD
    subgraph FP[Foundation.Primitives]
        P1[RuntimeScopeToken / OwnerId / SymbolName / Revision]
    end
    subgraph FS[Avls.Kernel.Foundation.State]
        VI[ValueIsolation / DirectValueSafety / IValueCodec]
        SK[StateKey&lt;T&gt; / StateKeyId]
        SR[StateRegistry / StateDescriptor]
        SS[StateStore / StateCell]
        RV[IReadOnlyStateView]
        SN[StateSnapshot]

        SR --> SK
        SR --> VI
        SR --> SS
        SS --> SR
        SS --> SK
        SN --> RV
        SN --> SS
    end
    FS --> FP
```

---

## 2. 核心类型、枚举与字段不变式字典

| 类型 | 类别 / 关键字段 | 合法值与核心不变式 | 读写与隔离边界 |
|---|---|---|---|
| `ValueStorageMode` | `enum` | `Direct(0)`、`Codec(1)` | 注册期随 `StateKey<T>` 绑定确定 |
| `IValueCodec<T>` | 公共接口 | `Encode(T)` 返回非空 `byte[]`；`Decode(ReadOnlySpan<byte>)` 每次物化全新实例 | 编码结果入库时立即拷贝为新数组；解码仅见只读 `ReadOnlySpan<byte>` |
| `DirectValueSafety` | `internal static`；`WhitelistedTypes` | 不可变静态集合；保守白名单 + 递归检验 `sealed class`（全 `initonly` 字段）与 `readonly struct`（非 `Explicit` 布局）；显式拒绝数组、接口、委托、`object`、指针、`nint`、`ImmutableDictionary`/`ImmutableList` | 发现任何不确定字段即拒绝并要求显式 `IValueCodec<T>` |
| `ValueSlotIsolation<T>` | `internal sealed` | `Codec` 模式下 `Freeze` 防御性拷贝 `byte[]`；`Materialize` 通过 `AsSpan()` 解码；当 `AllowNull == false` 时，入参或解码返回 `null` 均抛 `InvalidOperationException` | 双向保护状态槽位、事务入参 `TArgs` 与返回值 `TResult` |
| `StateKeyId` / `StateKey<T>` | `readonly record struct` | 绑定 `Scope`、`SlotIndex >= 0`、`Owner`、`Name`、`StorageMode`、`AllowNull` | `internal` 构造，仅由 `StateRegistry` 签发；`Equals` 校验 `ReferenceEquals(Scope, other.Scope)` |
| `StateDescriptor` | `internal sealed` | 记录槽位唯一写权威 `Owner` 与 `ImmutableHashSet<OwnerId>? AllowedReaders`；当 `AllowedReaders != null` 时，`Owner` 始终被显式加入集合 | `CanRead(null)` 为 `true`（供可信快照与全根最终约束观察）；`CanRead(OwnerId)` 按作用域和白名单校验 |
| `StateRegistry` | `internal sealed` | 装配期保证 `(Owner, Name)` 唯一；`FreezeAndCreateInitialStore()` 后不可再注册并生成 `Revision.Zero` 的初始 `StateStore` | 冻结后只读解析，校验作用域、槽位下标、泛型类型与元数据完全一致 |
| `StateStore` | `internal sealed`；`ImmutableDictionary<int, StateCell>` | 持久不可变映射；`Write` 仅接受 `writer == descriptor.Owner` 且返回新 `StateStore`，不修改旧实例 | 每次 `Read`/`TryRead` 均通过隔离器物化独立副本 |
| `IReadOnlyStateView` | 公共只读接口 | 暴露 `RuntimeId`、`Now`、`Revision`、`Read`、`TryRead`、`GetLastWriteRevision`，无任何写方法 | 统一 `StateSnapshot` 与受限视图 `ScopedReadOnlyStateView` |
| `StateSnapshot` | `public sealed : IReadOnlyStateView` | 绑定单个已提交根的不可变 `StateStore` | 线程安全、无锁跨线程读取，永不被后续提交改变 |

---

## 3. 核心算法、并发线程安全与复杂度

- **双向隔离与防泄漏**：
  - `Codec` 模式在 `Freeze` 时执行 `Buffer.BlockCopy` 复制独立字节数组，防止实现者保留同一 `byte[]` 引用后从外部篡改已提交状态；在 `Materialize` 时仅向 `Decode` 传递 `ReadOnlySpan<byte>`，阻止解码方直接获取底层字节数组。
  - `DirectValueSafety` 先拒绝指针、`nint`/`nuint`、数组、接口、委托与 `object`，再特判 `Nullable<T>` 与 `ImmutableArray<T>`，对其余类型递归验证全字段均为 `IsInitOnly` 且满足不可变要求，同时通过 `visiting` 集合防止自引用递归类型无限递归。
- **并发安全性**：`StateSnapshot` 持有的 `StateStore` 及其 `ImmutableDictionary<int, StateCell>` 完全不可变，支持多线程无锁并发调用 `Read`/`TryRead`/`GetLastWriteRevision`。
- **时间与空间复杂度**：
  - 持久字典读写均为 `O(log N)`（树形不可变映射节点路径拷贝），不复制未修改的状态槽位；隔离物化成本与对应槽位载荷大小线性相关。

---

## 4. 公开接口与返回/异常矩阵

| 接口 / 方法 | 正常返回 | 失败 / 异常行为 | 说明 |
|---|---|---|---|
| `IReadOnlyStateView.Read<T>(key)` | 隔离后的状态值 `T` | 默认/跨实例键抛 `ArgumentException`；越权抛 `UnauthorizedAccessException`；失效视图或解码空值/异常抛 `InvalidOperationException` | 在 `ScopedReadOnlyStateView` 中抛出前先通知故障回调 |
| `IReadOnlyStateView.TryRead<T>(key, out value[, out rev])` | 存在返回 `true`，无槽位单元返回 `false` | 非法键、跨实例键或越权仍严格抛出异常，绝不返回 `false` 掩盖违例 | 保证权限边界不可被 `TryRead` 绕过 |
| `IReadOnlyStateView.GetLastWriteRevision<T>(key)` | 最近写入 `Revision`（初始为 `Zero`） | 非法键抛 `ArgumentException`；越权抛 `UnauthorizedAccessException` | 供领域层检验相关状态版本 |
| `JsonValueCodec<T>` / `DelegateValueCodec<T>` | 往返编码字节或解码对象 | 编解码委托抛出或返回空时由 `ValueSlotIsolation` 截获并抛 `InvalidOperationException` | 供自定义可变对象与集合使用 |

---

## 5. 语义失明与层级依赖自检

- **源码路径**：`src/Avls.Kernel/Foundation/State/*.cs`（共 6 个 `.cs` 文件）。
- **依赖验证**：仅引入 `Avls.Kernel.Foundation.Primitives` 与 BCL（`System.Collections.Immutable`、`System.Reflection`、`System.Runtime.CompilerServices`、`System.Text`、`System.Text.Json`），零依赖 `Transactions` 或 `Runtime.*`。
- **静态自检**：无可变静态字段；`WhitelistedTypes` 为 `ImmutableHashSet<Type>`；零领域术语或墙钟引用。

---

## 6. 最小可编译接入示例

以下示例展示 `JsonValueCodec<T>` 与 `DelegateValueCodec<T>` 的真实构造签名（状态槽位由 M2 的 `KernelRuntimeBuilder.RegisterState` 注册并签发 `StateKey<T>`）：

```csharp
using System.Text.Json;
using Avls.Kernel.Foundation.State;

public sealed class MutableBag { public List<int> Items { get; set; } = []; }

IValueCodec<MutableBag> jsonCodec = new JsonValueCodec<MutableBag>(new JsonSerializerOptions());
IValueCodec<int[]> arrayCodec = new DelegateValueCodec<int[]>(
    arr =>
    {
        var bytes = new byte[arr.Length * sizeof(int)];
        Buffer.BlockCopy(arr, 0, bytes, 0, bytes.Length);
        return bytes;
    },
    span =>
    {
        var result = new int[span.Length / sizeof(int)];
        for (var i = 0; i < result.Length; i++)
        {
            result[i] = BitConverter.ToInt32(span.Slice(i * sizeof(int), sizeof(int)));
        }
        return result;
    });
```

---

## 7. 测试覆盖矩阵（M1 状态）

| 覆盖目标 | 对应验收编号 | 测试落地位置（由测试编写者同步维护） | 当前证据状态 |
|---|---|---|---|
| 可变初值/写入/快照隔离、含可变引用值类型拒收、编解码异常阻断 | F04 | `tests/Avls.Kernel.Tests/Foundation/State/StateIsolationTests.cs` | 已实现并通过 `dotnet test` |
| 跨实例 `StateKey` 拒绝与零变更 | F01 | `tests/Avls.Kernel.Tests/Foundation/State/StateIsolationTests.cs` | 已实现并通过 `dotnet test` |
| `AllowedReaders` 读权限强制与 `TryRead` 不吞越权 | F03 / F24 | `tests/Avls.Kernel.Tests/Foundation/State/StateIsolationTests.cs` | 已实现并通过 `dotnet test` |

---

## 8. 版本演进记录

- **2026-12-07（M1 / P1）**：按 R3 重新实现 `Foundation.State` 全套 6 个文件，以 `OwnerId` 取代 `ParticipantId` 实现唯一写权威与可选 `AllowedReaders` 读白名单；扩展 `DirectValueSafety` 白名单至 `Foundation.Primitives` 与 `Unit`，并支持基于 `ReadOnlySpan<byte>` 的防御性编解码器契约供 `Transactions` 与 `Dispatch` 共用。
