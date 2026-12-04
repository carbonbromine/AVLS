# `Avls.Kernel.State` 模块活体开发手册

- **模块分层**：Layer 1 — State（`Avls.Kernel.State`）
- **源码目录**：`src/Avls.Kernel/State/`（共 7 个手写 `.cs` 文件）
- **对应验收测试**：`tests/Avls.Kernel.Tests/State/ValueIsolationAndIdentityTests.cs`（辅以 `Runtime`、`Scenarios` 交叉验证）
- **基线版本**：`2026-12-05` · 分支 `kernel-redesign/layer1-r2` · 起点基线 `ec68cdc`（`Avls.Kernel`，`.NET 9` / `C# 13`）
- **规范依据**：`docs/dev/coding_and_comment_standards.md` §6（G12 门禁）、`docs/architecture/layer1_decisions.md`（ADR-03、ADR-06 FIX-09）

> 本文档为随源码同步演进的 8 要素活体开发手册，所有类型名、成员签名、字段不变式、复杂度与测试方法均严格核对当前源码。

---

## 1. 模块定位与真实子组件依赖图

### 1.1 模块定位与职责边界

`Avls.Kernel.State` 是 Layer 1 最底层的状态存储与身份隔离基础层，仅向上游依赖冻结的 Layer 0 原语层（`Avls.Kernel.Primitives`），为 `Transactions`、`Messaging`、`Scheduling` 与 `Runtime` 提供四项核心能力：

1. **不可伪造的运行实例作用域与身份句柄**：区分仅作名称分组的 Layer 0 `NamespaceId` 与运行时签发的能力句柄 `OwnerId`、`ParticipantId`、`StateKey<T>`、`StateKeyId`，通过私有引用对象 `RuntimeScopeToken` 的引用相等（`object.ReferenceEquals`）实现跨实例 100% 隔离（即使两次确定性重放配置完全相同的 `RuntimeId`）。
2. **双路径值隔离（R07）**：
   - `Direct` 路径：通过 `DirectValueSafety` 在注册期执行一次性、无可变静态缓存的保守递归字段图不可变证明，拒绝未证明类型，**绝不静默降级为 JSON 序列化**。
   - `Codec` 路径：通过 `IValueCodec<T>`（内置 `JsonValueCodec<T>` 与 `DelegateValueCodec<T>`）在写入时编码并防御性复制为运行时独占 `byte[]`，在读取时仅暴露 `ReadOnlySpan<byte>` 并每次物化全新独立实例。
3. **冻结槽位注册表与最小权限边界**：`StateRegistry` 冻结所有 `StateSlotDescriptor` 与 `OwnerId -> ParticipantId` 唯一权威写者映射，提供按稠密槽位索引 `SlotIndex` 的 `O(1)` 元数据解析、准确 CLR 类型校验、唯一写者校验与可选读取白名单校验。
4. **持久化不可变状态存储与外部只读快照**：`StateStore` 基于 `ImmutableDictionary<int, StateCell>` 结构共享，支持 `O(1)` 事务/候选草稿派生、每槽位独立 `LastWriteRevision` 追踪及 `HasValue` 空值/缺失区分；`StateSnapshot` 实现 `IReadOnlyStateView`，向外部提供无锁不可变只读视图。

**非职责声明**：本模块不持有并发写者锁，不管理事务帧/候选草稿/毒化机制，不发布提交根，不建立全局序列化注册表或通用反射克隆器，也不执行任何领域规则、持久化 I/O 或墙钟读取。

### 1.2 源文件清单

| 文件路径 | 核心类型 | 访问级别 | 职责摘要 |
|---|---|---|---|
| [KernelProvenImmutableAttribute.cs](../../src/Avls.Kernel/State/KernelProvenImmutableAttribute.cs) | `KernelProvenImmutableAttribute` | `internal` | 仅限 `Avls.Kernel` 内部审计通过的只读值类型标注 |
| [RuntimeIdentity.cs](../../src/Avls.Kernel/State/RuntimeIdentity.cs) | `RuntimeScopeToken`, `RuntimeId`, `OwnerId`, `ParticipantId` | `internal` / `public` | 运行实例独占引用令牌与身份句柄 |
| [StateKey.cs](../../src/Avls.Kernel/State/StateKey.cs) | `StateKeyId`, `StateKey<T>`, `StatePrecondition` | `public` | 非泛型/强类型状态键与局部乐观并发版本前提 |
| [ValueIsolation.cs](../../src/Avls.Kernel/State/ValueIsolation.cs) | `ValueStorageMode`, `IValueCodec<T>`, `JsonValueCodec<T>`, `DelegateValueCodec<T>`, `DirectValueSafety`, `ValueSlotIsolation`, `ValueSlotIsolation<T>` | `public` / `internal` | 双路径值隔离、保守静态图证明与防御性字节缓冲 |
| [StateRegistry.cs](../../src/Avls.Kernel/State/StateRegistry.cs) | `StateSlotDescriptor`, `StateRegistry` | `internal` | 冻结槽位元数据表与唯一写者/读者白名单校验 |
| [StateStore.cs](../../src/Avls.Kernel/State/StateStore.cs) | `StateCell`, `StateStore` | `internal` | 基于持久化不可变字典的状态存储与写时冻结 |
| [StateSnapshot.cs](../../src/Avls.Kernel/State/StateSnapshot.cs) | `IReadOnlyStateView`, `StateSnapshot` | `public` | 只读状态视图契约与外部无锁不可变快照 |

### 1.3 真实子组件依赖图（Mermaid）

> 注：为避免 Mermaid 将尖括号解析为 HTML 标签，图中泛型参数以圆括号标注，如 `StateKey (T)` 对应 `StateKey<T>`，`IValueCodec (T)` 对应 `IValueCodec<T>`，`ValueSlotIsolation (T)` 对应 `ValueSlotIsolation<T>`。

```mermaid
flowchart TD
    subgraph L0["Layer 0: Avls.Kernel.Primitives"]
        Prim["LogicalInstant / Revision / NamespaceId / SymbolName"]
    end

    subgraph L1State["Layer 1: Avls.Kernel.State"]
        Attr["KernelProvenImmutableAttribute (internal)"]
        Scope["RuntimeScopeToken (internal)"]
        RId["RuntimeId"]
        OId["OwnerId"]
        PId["ParticipantId"]
        SKeyId["StateKeyId"]
        SKey["StateKey (T)"]
        SPre["StatePrecondition"]
        Mode["ValueStorageMode"]
        CodecIf["IValueCodec (T)"]
        JsonC["JsonValueCodec (T)"]
        DelC["DelegateValueCodec (T)"]
        Safety["DirectValueSafety"]
        IsoBase["ValueSlotIsolation (internal)"]
        IsoT["ValueSlotIsolation (T) (internal)"]
        Desc["StateSlotDescriptor (internal)"]
        Reg["StateRegistry (internal)"]
        Cell["StateCell (internal)"]
        Store["StateStore (internal)"]
        ViewIf["IReadOnlyStateView"]
        Snap["StateSnapshot"]
    end

    subgraph Callers["上层调用方 (仅向下依赖 State)"]
        Tx["Avls.Kernel.Transactions"]
        Msg["Avls.Kernel.Messaging"]
        Sched["Avls.Kernel.Scheduling"]
        Rt["Avls.Kernel.Runtime (RuntimeBuilder / KernelRuntime)"]
    end

    Scope --> RId
    OId --> Scope
    OId --> Prim
    PId --> Scope
    PId --> Prim
    SKeyId --> Scope
    SKeyId --> OId
    SKeyId --> Mode
    SKeyId --> Prim
    SKey --> Scope
    SKey --> OId
    SKey --> Mode
    SKey --> SKeyId
    SKey --> Prim
    SPre --> SKeyId
    SPre --> Prim

    JsonC -.->|"实现"| CodecIf
    DelC -.->|"实现"| CodecIf
    Safety --> Attr
    Safety --> Prim
    IsoBase --> Mode
    IsoT -.->|"继承"| IsoBase
    IsoT --> CodecIf
    IsoT --> Safety

    Desc --> SKeyId
    Desc --> PId
    Desc --> IsoBase
    Reg --> Scope
    Reg --> Desc
    Reg --> OId
    Reg --> PId
    Reg --> SKey
    Reg --> IsoT

    Cell --> Prim
    Store --> Reg
    Store --> Cell
    Store --> SKey
    Store --> SKeyId
    Store --> PId
    Store --> IsoT

    ViewIf --> RId
    ViewIf --> SKey
    ViewIf --> SKeyId
    ViewIf --> Prim
    Snap -.->|"实现"| ViewIf
    Snap --> Store

    Rt -->|"装配签发与暴露快照"| Reg
    Rt --> Store
    Rt --> Snap
    Tx -->|"草稿读写与前提校验"| Store
    Tx --> ViewIf
    Tx --> SPre
    Msg -->|"载荷/结果/事实隔离"| IsoT
    Msg --> ViewIf
    Sched -->|"预测只读视图"| ViewIf
```

---

## 2. 核心类型、枚举、字段不变式字典

### 2.1 枚举与标记特性

| 类型 | 声明 | 成员 / 值 | 语义与不变式 |
|---|---|---|---|
| `ValueStorageMode` | `public enum ValueStorageMode` | `Direct = 0`、`Codec = 1` | 标识状态项、消息载荷、参与者结果或事实记录的值隔离路径；`default(ValueStorageMode)` 为 `Direct` |
| `KernelProvenImmutableAttribute` | `internal sealed class KernelProvenImmutableAttribute : Attribute` | `[AttributeUsage(AttributeTargets.Struct, Inherited = false, AllowMultiple = false)]` | 仅对 `Avls.Kernel` 自身程序集的只读 `struct` 生效（`DirectValueSafety` 同时校验 `type.IsValueType && type.Assembly == typeof(DirectValueSafety).Assembly`），外部程序集无法伪造或绕过 |

**全程序集标注 `[KernelProvenImmutable]` 的只读值类型清单（共 21 个，经源码核对）**：
- `State`（6）：`RuntimeId`、`OwnerId`、`ParticipantId`、`StateKeyId`、`StateKey<T>`、`StatePrecondition`
- `Transactions`（11）：`FactCoordinate`、`RejectionReason`、`ValidationResult`、`Unit`、`ParticipantResult`、`CandidateResult`、`CommandResult`、`WorkId`、`WorkOrderKey`、`OperationToken`、`WorkIssuer`
- `Messaging`（1）：`StateChangeRuleId`（注：`QueryKey`、`CommandKey`、`ParticipantOperation`、`FactKey` 持有 `ValueSlotIsolation<T>` 引用，**刻意不标注**）
- `Scheduling`（3）：`BoundarySourceId`、`BoundarySource`、`LogicalInterval`

### 2.2 身份与作用域类型（`RuntimeIdentity.cs`）

| 类型 | C# 声明 | 关键字段 / 属性 | 读写边界 | 合法值与默认值 | 等价性 / 排序 / 失效语义 |
|---|---|---|---|---|---|
| `RuntimeScopeToken` | `internal sealed class` | `internal RuntimeId Id { get; }` | 构造期只读 | `id.IsValid == true`，否则抛 `ArgumentException` | 无自定义 `Equals`，按引用相等（`ReferenceEquals`）区分不同运行实例，即使 `Id` 相同 |
| `RuntimeId` | `public readonly record struct : IComparable<RuntimeId>` | `public Guid Value { get; }`、`public bool IsValid` | 全只读 | 构造器禁止 `Guid.Empty`（抛 `ArgumentException`）；`default` 时 `Value == Guid.Empty`、`IsValid == false` | `Value.CompareTo`；`ToString()` 有效时为 `"D"` 格式（`InvariantCulture`），无效返回 `"<uninitialized>"`；本身**不授予**写权限 |
| `OwnerId` | `public readonly record struct : IComparable<OwnerId>` | `internal readonly RuntimeScopeToken? Scope`、`public long Token { get; }`、`public NamespaceId Namespace { get; }`、`public SymbolName Name { get; }`、`public RuntimeId RuntimeId`、`public bool IsValid` | 仅 `internal` 构造（由 `RuntimeBuilder.RegisterOwner` 签发），对外全只读 | 有效时 `Scope != null && Token > 0`（从 1 起 `checked` 单调递增）；`default` 时 `Scope == null`、`Token == 0`、`IsValid == false` | `Equals` 校验 `ReferenceEquals(Scope, other.Scope) && Token == other.Token`；`GetHashCode` 结合 `RuntimeHelpers.GetHashCode(Scope)` 与 `Token`。**注意**：`CompareTo` 比较 `(RuntimeId, Token)`，因此两重放实例若 `RuntimeId` 与 `Token` 均相同，`Equals` 为 `false` 但 `CompareTo` 返回 `0`（未初始化排最前） |
| `ParticipantId` | `public readonly record struct : IComparable<ParticipantId>` | 同 `OwnerId` 结构（`Scope`、`Token`、`Namespace`、`Name`、`RuntimeId`、`IsValid`） | 仅 `internal` 构造（由 `RuntimeBuilder.RegisterParticipant` 签发），对外全只读 | 有效时 `Scope != null && Token > 0`（从 1 起 `checked` 单调递增）；`default` 时 `IsValid == false` | 同 `OwnerId`；单个参与者可独占拥有 `0..N` 个 `OwnerId`，禁止多个参与者共享同一 `OwnerId` 写入权 |

### 2.3 状态键与局部前提（`StateKey.cs`）

| 类型 | C# 声明 | 关键字段 / 属性 | 读写边界 | 合法值与默认值 | 等价性 / 排序 / 失效语义 |
|---|---|---|---|---|---|
| `StateKeyId` | `public readonly record struct : IComparable<StateKeyId>` | `internal readonly RuntimeScopeToken? Scope`、`internal readonly int SlotIndex`、`public RuntimeId RuntimeId`、`public OwnerId Owner`、`public SymbolName Name`、`public Type? ValueType`、`public ValueStorageMode StorageMode`、`public bool IsValid` | 仅 `internal` 构造，对外通过 `StateKey<T>.Id` 派生 | 有效时 `Scope != null && SlotIndex >= 0 && ValueType != null`；`default` 时 `SlotIndex == 0`、`Scope == null`、`ValueType == null`、`IsValid == false` | `Equals` 校验 `ReferenceEquals(Scope, other.Scope) && SlotIndex == other.SlotIndex && IsValid == other.IsValid`；`CompareTo` 按 `(RuntimeId, SlotIndex)` 升序，未初始化排最前 |
| `StateKey<T>` | `public readonly record struct` | `internal readonly RuntimeScopeToken? Scope`、`internal readonly int SlotIndex`、`public RuntimeId RuntimeId`、`public OwnerId Owner`、`public SymbolName Name`、`public ValueStorageMode StorageMode`、`public bool AllowNull`、`public bool IsValid`、`public StateKeyId Id` | 仅 `internal` 构造（由 `RuntimeBuilder.Register*State` 签发） | 有效时 `Scope != null && SlotIndex >= 0`；`default` 时 `IsValid == false`、`Id == default`、`AllowNull == false` | `Equals` 校验 `ReferenceEquals(Scope, other.Scope) && SlotIndex == other.SlotIndex && IsValid == other.IsValid`；持有键**不授予**写入权 |
| `StatePrecondition` | `public readonly record struct` | `public StateKeyId Key { get; }`、`public Revision ExpectedRevision { get; }` | 公开构造器，全只读 | 构造器要求 `key.IsValid == true`（否则抛 `ArgumentException`）；`default(StatePrecondition)` 的 `Key.IsValid == false`，在进入运行时/事务校验时被拒 | 仅要求 `Before` 快照中 `Key` 的 `LastWriteRevision == ExpectedRevision`；不匹配按 `Conflict` 拒绝 |

### 2.4 值隔离、注册表、存储与快照

| 类型 | C# 声明 | 关键字段 / 属性 | 读写边界 | 合法值与默认值 / 不变式 |
|---|---|---|---|---|
| `JsonValueCodec<T>` | `public sealed class : IValueCodec<T>` | `private readonly JsonSerializerOptions _options` | 构造期只读 | 构造时复制 `options`（为 `null` 则新建默认选项）并调用 `MakeReadOnly(populateMissingResolver: true)`，防外部后续篡改选项 |
| `DelegateValueCodec<T>` | `public sealed class : IValueCodec<T>` | `private readonly Func<T, byte[]> _encode`、`private readonly Func<byte[], T> _decode` | 构造期只读 | 构造时均禁止 `null`（抛 `ArgumentNullException`）；`Decode` 前调用 `data.ToArray()` 隔离内部缓冲 |
| `DirectValueSafety` | `public static class` | `private static readonly ImmutableHashSet<Type> WhitelistedTypes` | 静态不可变 | 包含 26 个密封 BCL / L0 类型（**刻意不含 `DateTime` / `DateTimeOffset`**）；**无任何可变静态缓存** |
| `ValueSlotIsolation` / `ValueSlotIsolation<T>` | `internal abstract class` / `internal sealed class` | `_codec`（`IValueCodec<T>?`）、`_allowNull`（`bool`）、`ValueType`、`Mode`、`AllowNull` | 构造期只读 | `_codec == null` 等价于 `Direct`；`CreateDirect` 强制执行 `DirectValueSafety.EnsureDeeplyImmutable(typeof(T))`；`CreateCodec` 禁止 `codec == null` |
| `StateSlotDescriptor` | `internal sealed class` | `KeyId`、`WriterParticipant`、`Isolation`、`AllowedReaders`（`ImmutableHashSet<ParticipantId>?`） | `Build()` 后冻结只读 | `AllowedReaders == null` 允许同实例全部可信参与者读；非 `null` 时仅允许 `WriterParticipant` 自身及集合内参与者读 |
| `StateRegistry` | `internal sealed class` | `Scope`、`_slots`（`ImmutableArray<StateSlotDescriptor>`）、`_ownerWriters`（`ImmutableDictionary<OwnerId, ParticipantId>`） | `Build()` 后冻结只读 | `_slots[i].KeyId.SlotIndex == i` 稠密连续；每个 `OwnerId` 恰好映射唯一 `ParticipantId` |
| `StateCell` | `internal readonly record struct` | `StoredValue`（`object?`）、`LastWriteRevision`（`Revision`）、`HasValue`（`bool`） | 全只读 | `HasValue == false` 表示未赋值缺失；`HasValue == true && StoredValue == null` 仅在 `AllowNull == true` 时合法 |
| `StateStore` | `internal sealed class` | `Registry`、`_cells`（`ImmutableDictionary<int, StateCell>`）、`Scope` | 写时返回新实例（持久化不可变） | 键为 `SlotIndex`；显式写入（含同值写入）始终将 `LastWriteRevision` 设为 `writeRevision` 且 `HasValue = true` |
| `StateSnapshot` | `public sealed class : IReadOnlyStateView` | `_store`、`RuntimeId`、`Instant`、`Revision`、`ActivePendingWorkCount`、`BlockedWorkCount` | 全只读 | 绑定到固定已提交 `CommitRoot`；读取传 `reader: null`（不受参与者内部读白名单限制） |

---

## 3. 核心算法、并发线程安全、生命周期、回滚与复杂度

### 3.1 `DirectValueSafety` 保守静态图不可变证明算法（R07）

`DirectValueSafety.TryVerifyDeeplyImmutable(Type type, out string failureReason)` 在单次调用内新建局部 `HashSet<Type> visiting`（当前 DFS 递归栈）与 `HashSet<Type> verified`（已证明集合），按以下 7 步因果顺序递归判定（`src/Avls.Kernel/State/ValueIsolation.cs` L262–443）：

```mermaid
flowchart TD
    Start["VerifyRecursive(type, path)"] --> S1{"在 verified 或 visiting 中?"}
    S1 -- "是" --> Accept["返回 true (防止密封只读引用环栈溢出)"]
    S1 -- "否" --> S2{"白名单 / Enum / 本程序集 KernelProvenImmutable?"}
    S2 -- "是" --> MarkOk["加入 verified 并返回 true"]
    S2 -- "否" --> S3{"指针/ByRef/ref-struct/开放泛型/nint/nuint/数组/委托/接口/object/ValueType/Enum?"}
    S3 -- "是" --> Reject["返回 false + 精确字段路径"]
    S3 -- "否" --> S4{"Nullable (T) 或 ImmutableArray (T)?"}
    S4 -- "是" --> Unwrap["递归验证底层元素类型"]
    S4 -- "否" --> S5{"StructLayout Explicit?"}
    S5 -- "是" --> Reject
    S5 -- "否" --> S6{"IsValueType?"}
    S6 -- "是" --> CheckRo["须标注 IsReadOnlyAttribute 且全部实例字段 IsInitOnly 并递归通过"]
    S6 -- "否" --> CheckSealed["须 IsSealed 且基类链至 object 无 Explicit 且全部实例字段 IsInitOnly 并递归通过"]
    Unwrap --> Res{"递归全部通过?"}
    CheckRo --> Res
    CheckSealed --> Res
    Res -- "是" --> MarkOk
    Res -- "否" --> Reject
```

**关键设计原因（Why）**：
- **为何放行 `visiting` 中的环路节点**：只有通过 `IsSealed`（或 `readonly struct`）校验的节点才会被压入 `visiting`；环路上任意节点若包含非 `initonly` 或可变同行字段（如 `CyclicWithMutablePeerA -> CyclicWithMutablePeerB.Counter`），DFS 在展开该字段时仍会立刻返回 `false` 并沿调用栈拒绝整张图。
- **为何放行 `ImmutableArray<T>` 但拒绝 `ImmutableDictionary<K,V>` / `ImmutableList<T>` / `ImmutableHashSet<T>`**：`ImmutableArray<T>` 仅封装私有 `T[]` 且无外部比较器接口，当 `T` 经递归证明为值类型或 `sealed` 不可变类时，在安全托管 C# 下无数组协变风险；而后三者内部持有 `IEqualityComparer` / `IComparer` 接口引用或非只读字段，运行期可注入带可变状态的自定义比较器，因此在第 7 步被自动保守拒绝（引导改用 `IValueCodec<T>`）。
- **为何拒绝 `LayoutKind.Explicit`**：防止通过 `[FieldOffset(0)]` 将引用字段与整型重叠伪造别名。
- **为何不包含 `DateTime` / `DateTimeOffset`**：白名单精确包含 26 个类型（`bool`, `byte`, `sbyte`, `short`, `ushort`, `int`, `uint`, `long`, `ulong`, `char`, `float`, `double`, `decimal`, `Half`, `Int128`, `UInt128`, `string`, `Guid`, `TimeSpan`, `Rune`, `Index`, `Range`, `LogicalInstant`, `NamespaceId`, `Revision`, `SymbolName`），刻意排除墙钟类型，引导权威状态使用 `LogicalInstant` 与 `TimeSpan`。

### 3.2 `ValueSlotIsolation<T>` 冻结与物化路径（R07）

| 阶段 | `value / stored == null` | `Direct` 路径（`_codec == null`） | `Codec` 路径（`_codec != null`） |
|---|---|---|---|
| `Freeze(T value)` | `_allowNull == false` 抛 `ArgumentNullException`；`_allowNull == true` 返回 `null` | 直接返回 `value`（值类型装箱为 `object`，零编码字节分配） | 调用 `_codec.Encode(value)`；若返回 `null` 抛 `InvalidOperationException`；**立即分配新 `byte[encoded.Length]` 并 `Buffer.BlockCopy`** 防止有缺陷的 codec 复用共享数组 |
| `Materialize(object? stored)` | `_allowNull == false` 抛 `InvalidOperationException`；`_allowNull == true` 返回 `default!` | 直接 `(T)stored` 拆箱/转型返回（零编解码分配） | 转为 `byte[]`，仅传入 `ownedBytes.AsSpan()`（`ReadOnlySpan<byte>`）给 `_codec.Decode`；若返回 `null` 且 `!_allowNull` 抛 `InvalidOperationException` |

### 3.3 `StateStore.WithWrite` 因果顺序与回滚语义

1. 调用 `Registry.Resolve(key, out var isolation)` 验证作用域、槽位边界与准确 CLR 类型 `T`；
2. 若 `writer.HasValue`，校验 `descriptor.WriterParticipant.Equals(writer.Value)`，否则抛 `UnauthorizedAccessException`；
3. 先调用 `isolation.Freeze(value)` 完成空值检查、编码与防御性复制——任何异常发生在新节点插入之前，原 `StateStore` 毫发无损；
4. 调用 `_cells.SetItem(key.SlotIndex, new StateCell(frozen, writeRevision, HasValue: true))` 返回全新 `StateStore`。

**回滚机制**：由于 `StateStore` 与 `StateCell` 完全不可变且通过持久化树结构共享，候选撤销与事务回滚只需丢弃新 `StateStore` 引用，**零撤销日志、零复制恢复、O(1) 回滚**；历史 `StateSnapshot` 持有的旧 `StateStore` 永不受后续写入影响。

### 3.4 并发线程安全与生命周期

- **装配期（`RuntimeBuilder`）**：单线程顺序注册，尚未发布 `StateRegistry` 与初始 `StateStore`；调用 `Build()` 后永久冻结。
- **运行期只读**：`RuntimeScopeToken`、`StateRegistry`、`StateSlotDescriptor`、`StateStore`、`StateSnapshot`、`DirectValueSafety`、`JsonValueCodec<T>`（`_options` 已 `MakeReadOnly`）均为完全不可变类型，**任意多线程无锁并发读取安全**。
- **运行期写入**：`StateStore.WithWrite` 本身是纯函数（无就地变更）；权威根替换由 `KernelRuntime` 单逻辑写者通过 `Volatile.Write` 原子发布。
- **快照生命周期**：运行时不永久缓存历史 `StateSnapshot`；由调用方显式持有并由 GC 按需回收。实例 `Close()` 后，最后一份已提交快照仍保持只读可用。

### 3.5 时间与空间复杂度

设 $S$ 为已注册状态槽位数，$M$ 为已赋值槽位数（$M \le S$），$V_T, E_T$ 为类型 $T$ 可达字段图的顶点数与边数，$B$ 为单个 Codec 值的编码字节长度：

| 操作 | 时间复杂度 | 空间 / 分配特征 |
|---|---|---|
| `DirectValueSafety.TryVerifyDeeplyImmutable(T)` | $O(V_T + E_T)$（仅注册期执行一次） | 临时 `visiting` / `verified` 集合，零静态常驻内存 |
| `StateRegistry.Resolve` / `ResolveId` / `GetByIndex` | $O(1)$ | 零分配（`ImmutableArray` 索引访问） |
| `StateStore` 草稿分叉 / 候选回滚 | $O(1)$ | 零分配（引用共享） |
| `StateStore.TryRead` / `Read`（Direct） | $O(\log M)$（`ImmutableDictionary` 查找） | 零编码分配（`object` 拆箱/转型） |
| `StateStore.TryRead` / `Read`（Codec） | $O(\log M) + T_{\text{decode}}(B)$ | 物化全新对象图；`DelegateValueCodec` 额外复制 $O(B)$ `byte[]` |
| `StateStore.TryGetLastWriteRevision` | $O(\log M)$ | **零解码分配**（不触发 `Materialize`） |
| `StateStore.WithWrite`（Direct） | $O(\log M)$ | 沿持久化树路径分配 $O(\log M)$ 节点（值类型装箱 1 次） |
| `StateStore.WithWrite`（Codec） | $O(\log M) + T_{\text{encode}}(B) + O(B)$ | 编码输出 + 防御性复制 $O(B)$ 独占 `byte[]` + $O(\log M)$ 树节点 |

---

## 4. 公开接口签名及返回 / 异常 / 拒绝 / 故障矩阵

> 分类约定：**正常返回**（含值或状态）、**幂等空操作/缺失返回**（不抛异常、不改状态）、**前置条件失败**（参数/配置/句柄校验错误）、**正常拒绝**（本层无业务拒绝，局部版本冲突在 `Transactions` 结算）、**运行故障**（权限违规、类型不匹配、编解码损坏、临时视图失效）。

### 4.1 身份与键公开 API

| 类型与签名 | 正常返回 | 前置条件失败 / 异常 |
|---|---|---|
| `new RuntimeId(Guid value)` | 有效 `RuntimeId` | `value == Guid.Empty` → `ArgumentException` |
| `RuntimeId.CompareTo(RuntimeId other)` / `ToString()` | 整数比较结果 / `"D"` 或 `"<uninitialized>"` | 无 |
| `OwnerId.Equals(OwnerId)` / `GetHashCode()` / `CompareTo(OwnerId)` / `ToString()` | 跨实例永不相等；无效返回 `"<uninitialized-owner>"` | 无（仅 `RuntimeBuilder.RegisterOwner` 可签发有效值） |
| `ParticipantId.Equals(ParticipantId)` / `GetHashCode()` / `CompareTo(ParticipantId)` / `ToString()` | 跨实例永不相等；无效返回 `"<uninitialized-participant>"` | 无（仅 `RuntimeBuilder.RegisterParticipant` 可签发有效值） |
| `StateKeyId.Equals(StateKeyId)` / `GetHashCode()` / `CompareTo(StateKeyId)` / `ToString()` | 按 `(Scope ref, SlotIndex, IsValid)` 判等；无效返回 `"<uninitialized-state-key>"` | 无 |
| `StateKey<T>.Id` / `Equals(StateKey<T>)` / `GetHashCode()` / `ToString()` | 有效返回对应 `StateKeyId`，无效返回 `default` | 无 |
| `new StatePrecondition(StateKeyId key, Revision expectedRevision)` | 不可变局部版本前提 | `!key.IsValid` → `ArgumentException` |

### 4.2 值隔离与编解码公开 API

| 类型与签名 | 正常返回 / 幂等 | 前置条件失败 | 运行故障 |
|---|---|---|---|
| `bool DirectValueSafety.TryVerifyDeeplyImmutable(Type type, out string failureReason)` | 证明通过返回 `true`（`failureReason = ""`）；不通过返回 `false` 并附精确字段路径（不抛异常） | `type == null` → `ArgumentNullException` | 无 |
| `void DirectValueSafety.EnsureDeeplyImmutable(Type type)` | 证明通过静默返回 | `type == null` → `ArgumentNullException`；未证明 → `InvalidOperationException`（含字段路径与 `IValueCodec<T>` 提示） | 无 |
| `byte[] IValueCodec<T>.Encode(T value)` | 非空确定性 `byte[]` | — | 内核调用时若返回 `null` → `InvalidOperationException` |
| `T IValueCodec<T>.Decode(ReadOnlySpan<byte> data)` | 全新独立 `T` 实例 | — | 内核调用时若返回 `null` 且 `!allowNull` → `InvalidOperationException` |
| `new JsonValueCodec<T>(JsonSerializerOptions? options = null)` | 复制并冻结选项的编解码器 | 无 | 无 |
| `JsonValueCodec<T>.Encode(T value)` | 新分配 UTF-8 JSON `byte[]` | — | `JsonException` / `NotSupportedException`（如循环引用）包装为 `InvalidOperationException` |
| `JsonValueCodec<T>.Decode(ReadOnlySpan<byte> data)` | 全新反序列化实例 | — | 非法 JSON、不支持类型或解码出 `null` → `InvalidOperationException` |
| `new DelegateValueCodec<T>(Func<T, byte[]> encode, Func<byte[], T> decode)` | 委托包装编解码器 | `encode == null` 或 `decode == null` → `ArgumentNullException` | 委托自身异常原样向上传播 |

### 4.3 `IReadOnlyStateView` 与 `StateSnapshot` 公开 API

| 签名 | 正常返回 | 缺失 / 幂等空操作 | 前置条件 / 运行故障 |
|---|---|---|---|
| `RuntimeId` / `Instant` / `Revision` | 绑定坐标属性 | 幂等无副作用 | 无 |
| `StateSnapshot.ActivePendingWorkCount` / `BlockedWorkCount` | 该根活跃/阻塞工作计数 | 幂等无副作用 | 无 |
| `T Read<T>(StateKey<T> key)` | 隔离后的值（`AllowNull == true` 且显式写 `null` 时返回 `null`） | — | `default`/跨实例/越界/类型不匹配/临时视图失效 → `InvalidOperationException`；未赋初值 → `KeyNotFoundException`；受限视图越权读 → `UnauthorizedAccessException`；Codec 解码失败 → `InvalidOperationException` |
| `bool TryRead<T>(StateKey<T> key, out T value)` | 已赋值返回 `true`（含显式 `null`） | 未赋初值返回 `false`，`value = default` | 同上（**不抛** `KeyNotFoundException`） |
| `bool TryRead<T>(StateKey<T> key, out T value, out Revision lastWriteRevision)` | 已赋值返回 `true` 并输出最后写入版本 | 未赋初值返回 `false`，`value = default`，`lastWriteRevision = Revision.Zero` | 同上（**不抛** `KeyNotFoundException`） |
| `Revision GetLastWriteRevision<T>(StateKey<T> key)` | 最后写入版本（零 Codec 解码） | — | `default`/跨实例/越界/类型不匹配/临时视图失效 → `InvalidOperationException`；未赋初值 → `KeyNotFoundException`；受限视图越权 → `UnauthorizedAccessException` |
| `bool TryGetLastWriteRevision(StateKeyId key, out Revision revision)` | 已赋值返回 `true` 并输出版本（零解码） | 未赋初值返回 `false`，`revision = Revision.Zero` | `default`/跨实例/越界/类型不匹配/临时视图失效 → `InvalidOperationException`；受限视图越权 → `UnauthorizedAccessException` |

> **说明**：`StateSnapshot` 内部调用 `StateStore` 时传入 `reader: null`，因此外部只读快照不抛 `UnauthorizedAccessException`；事务内受限视图（`ScopedReadOnlyStateView` / `TransactionContext`）传入当前 `ParticipantId`，会严格执行 `AllowedReaders` 白名单校验。

---

## 5. 语义失明与层级依赖自检

| 检查项 | 预期契约 | 实际源码路径与核验证据 |
|---|---|---|
| **层级依赖 DAG** | 仅允许引用 `Avls.Kernel.Primitives` 与安全 BCL；零引用 `Transactions`、`Messaging`、`Scheduling`、`Runtime` 及任何 L2/L3/领域程序集 | 全目录 7 个 `.cs` 文件实际 `using` 仅含：`System.Collections.Immutable`、`System.Globalization`、`System.Reflection`、`System.Runtime.CompilerServices`、`System.Text`、`System.Text.Json`、`Avls.Kernel.Primitives` |
| **项目引用** | `Avls.Kernel.csproj` 无任何 `<ProjectReference>` 或第三方 `<PackageReference>` | `src/Avls.Kernel/Avls.Kernel.csproj`（L1–L9，仅 `net9.0` SDK） |
| **零可变静态状态** | 不得维护静态可变缓存或跨实例全局计数器 | 全目录仅 1 个静态字段：`DirectValueSafety.WhitelistedTypes`（`private static readonly ImmutableHashSet<Type>`，`ValueIsolation.cs:200`）；`DirectValueSafety` 不缓存历史验证结果 |
| **时间与纯度红线** | 零 `DateTime.Now`、`DateTimeOffset.Now`、`TimeProvider`、`System.Random`、`System.IO`、`System.Net` | `WhitelistedTypes` 甚至刻意排除 `DateTime`/`DateTimeOffset`；由 `ArchitectureBoundaryTests.ProductionKernelSources_ContainZeroForbiddenSemanticOrImpureTokens` 守护 |
| **语义失明** | 不含任何人生模块名、设备演示名或旧架构符号（`OwnsTopic`、`ISimulationClock` 等） | 全部类型仅表达通用状态槽位、所有者/参与者句柄与双路径隔离；`NamespaceId` 仅用于诊断与分组，不参与任何授权判断 |
| **告警抑制红线** | 零 `#pragma warning disable`、零 `NoWarn` | `Directory.Build.props` 开启 `TreatWarningsAsErrors=true`、`GenerateDocumentationFile=true`、`Nullable=enable` |

---

## 6. 最小可编译接入示例

以下示例严格使用 `RuntimeBuilder`、`KernelRuntime` 与 `Avls.Kernel.State` 当前公开 API（符合 `.NET 9` / `C# 13`、`Nullable=enable`、`TreatWarningsAsErrors=true`、`GenerateDocumentationFile=true`）：

```csharp
using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Examples;

/// <summary>
/// 演示 <c>Avls.Kernel.State</c> 双路径值隔离、空值区分、同命名空间多所有者与局部版本前提的最小示例。
/// </summary>
public static class StateMinimalExample
{
    private sealed class MutableProfile
    {
        public string Label { get; set; } = string.Empty;
        public List<string> Tags { get; set; } = [];
    }

    /// <summary>
    /// 装配并运行包含 Direct、可空未初始化 Direct 与 Codec 状态的最小运行实例。
    /// </summary>
    public static void Run()
    {
        // 1. 静态证明：MutableProfile 含可变 List<string>，被 Direct 路径保守拒绝。
        var isDirectSafe = DirectValueSafety.TryVerifyDeeplyImmutable(typeof(MutableProfile), out var reason);
        if (isDirectSafe || string.IsNullOrEmpty(reason))
        {
            throw new InvalidOperationException("Expected MutableProfile to fail Direct immutability proof.");
        }

        // 2. 装配运行实例：同命名空间、同符号名的两个 Owner 获得不同的单调 Token。
        var ns = new NamespaceId("demo.state");
        var options = new RuntimeOptions
        {
            RuntimeId = new RuntimeId(Guid.Parse("10000000-0000-0000-0000-000000000001")),
            InitialInstant = LogicalInstant.Zero,
        };
        var builder = new RuntimeBuilder(options);

        var writerA = builder.RegisterParticipant(ns, new SymbolName("worker"));
        var readerB = builder.RegisterParticipant(ns, new SymbolName("observer"));
        var ownerA1 = builder.RegisterOwner(ns, new SymbolName("bucket"), writerA);
        var ownerA2 = builder.RegisterOwner(ns, new SymbolName("bucket"), writerA);
        if (ownerA1.Equals(ownerA2))
        {
            throw new InvalidOperationException("Distinct owners must have distinct tokens.");
        }

        // 3. 注册 Direct 状态（带读取白名单）、可空未初始化 Direct 状态与 JsonValueCodec 状态。
        var counterKey = builder.RegisterDirectState(
            ownerA1,
            new SymbolName("counter"),
            initialValue: 10,
            allowNull: false,
            allowedReaders: [readerB]);

        var noteKey = builder.RegisterUninitializedDirectState<string?>(
            ownerA2,
            new SymbolName("note"),
            allowNull: true);

        var profileCodec = new JsonValueCodec<MutableProfile>();
        var seedProfile = new MutableProfile { Label = "init", Tags = ["v0"] };
        var profileKey = builder.RegisterCodecState(
            ownerA1,
            new SymbolName("profile"),
            profileCodec,
            seedProfile);

        // 注册后篡改原始对象，不影响已冻结的初态。
        seedProfile.Tags.Add("tampered-after-register");

        var updateCmd = builder.RegisterCommand<int>(
            ns,
            new SymbolName("update"),
            writerA,
            (ctx, delta) =>
            {
                ctx.Write(counterKey, ctx.ReadBefore(counterKey) + delta);
                ctx.Write(noteKey, null); // 显式写入 null，区别于未初始化缺失。

                var profile = ctx.ReadCurrent(profileKey);
                profile.Label = "updated";
                profile.Tags.Add("v1");
                ctx.Write(profileKey, profile);
                return CommandResult.Accept();
            });

        using var runtime = builder.Build();

        // 4. 读取初始快照并构造局部状态版本前提。
        var snap0 = runtime.GetSnapshot();
        var noteExists0 = snap0.TryRead(noteKey, out _); // false（未赋值）
        var precondition = new StatePrecondition(counterKey.Id, snap0.GetLastWriteRevision(counterKey));

        var admission = runtime.SubmitCommand(updateCmd, 5, preconditions: [precondition]);
        if (!admission.IsAdmitted)
        {
            throw new InvalidOperationException($"Admission failed: {admission.Status}");
        }

        var advance = runtime.AdvanceTo(LogicalInstant.Zero);
        if (advance.Status != AdvanceStatus.Completed)
        {
            throw new InvalidOperationException($"Advance failed: {advance.Status}");
        }

        // 5. 验证快照隔离、显式 null 与历史快照不可变性。
        var snap1 = runtime.GetSnapshot();
        var noteExists1 = snap1.TryRead(noteKey, out var noteVal1, out var noteRev1);
        var readProfile = snap1.Read(profileKey);
        readProfile.Tags.Add("tampered-after-read");

        var readProfileAgain = snap1.Read(profileKey);
        if (noteExists0
            || !noteExists1
            || noteVal1 is not null
            || noteRev1 != snap1.Revision
            || snap0.Read(counterKey) != 10
            || snap1.Read(counterKey) != 15
            || readProfileAgain.Tags.Count != 2)
        {
            throw new InvalidOperationException("State isolation invariant check failed.");
        }
    }
}
```

---

## 7. 单元 / 集成 / 反例测试覆盖矩阵

> **执行状态说明**：以下列出仓库中实际通过主控统一构建与测试的测试类与测试方法名（`Avls.sln` Release `-warnaserror` 0 警告 0 错误，全量 `364/364` 通过，§6 最小示例零警告编译通过；最终 HEAD SHA 与完整日志见 [`layer1_execution_report.md`](./layer1_execution_report.md)）。

### 7.1 专属单元测试与反例（`tests/Avls.Kernel.Tests/State/ValueIsolationAndIdentityTests.cs`，共 14 个 `[Fact]`）

| 测试方法名 | 源码行 | 类型 | 关联编号 | 检验内容与证据要点 |
|---|---|---|---|---|
| `DirectValueSafety_AcceptsProvenImmutableTypes` | L294 | Fact | R07 / G07 | 验证 55 项覆盖全量白名单标量、L0 原语、枚举、`Nullable<T>`、`ImmutableArray<T>`、内核身份值类型、只读结构体、init-only 密封记录与只读循环密封类全部通过证明 |
| `DirectValueSafety_RejectsMutableOrUnprovenTypesWithFieldPathDiagnostics` | L342 | Fact | R07 / G07 | 验证 26 类反例（`object`、数组、`List<T>`、`Dictionary`、接口、委托、`nint`/`nuint`、非 `readonly` 结构体、含可变引用结构体、`LayoutKind.Explicit`、非密封记录、`ImmutableDictionary`/`ImmutableList`、含可变对端循环类、开放泛型、`Span<T>`、指针、`by-ref`）均被拒绝并输出精确字段路径 |
| `ValueSlotIsolation_CreateDirect_RejectsMutableTypeWithoutSilentFallback` | L366 | Fact | R07 / G07 | 验证 `CreateDirect()` 拒绝 `List<string>`，绝不静默降级为 JSON |
| `JsonValueCodec_IsolatesMutationsOnOriginalAndReturnedAggregates` | L378 | Fact | F02 / G07 | 写后篡改原始嵌套集合/数组与读后篡改返回实例均不污染权威存储、二次读取及 `StateSnapshot` |
| `JsonValueCodec_SnapshotsSerializerOptionsDefensively` | L427 | Fact | F02 / G07 | 构造后修改外部 `JsonSerializerOptions` 不影响 `Encode` 确定性字节输出 |
| `DelegateValueCodec_IsolatesAggregatesAndDecodeByteArrayMutation` | L446 | Fact | F02 / G07 | 验证二进制委托编解码隔离原始/返回对象，且解码回调原地破坏传入 `byte[]` 不影响内部缓冲 |
| `ReusingBufferCodec_CannotCorruptRuntimeOwnedBuffer` | L522 | Fact | F02 / G07 | 模拟复用共享 `byte[]` 并破坏缓冲的缺陷 codec，验证写入期防御性复制保护已存储字节 |
| `CodecFailures_ThrowInvalidOperationExceptionCleanly` | L568 | Fact | F02 / G07 | 覆盖 `Encode` 返回 `null`、`Decode` 返回 `null`、JSON 循环引用、非法 JSON、委托抛异常及构造 `null` 参数 |
| `AllowNullPolicy_RejectsNullByDefaultAndDistinguishesMissingFromExplicitNull` | L614 | Fact | F02 / G07 | 验证 `allowNull: false` 抛 `ArgumentNullException`；`allowNull: true` 严格区分缺失（`TryRead == false`）与显式 `null`（`TryRead == true`） |
| `TwoRuntimesWithIdenticalRuntimeId_RejectEachOthersHandles` | L682 | Fact | F01 | 相同 `RuntimeId`（重放场景）的两实例通过 `RuntimeScopeToken` 互不相等并互相拒绝所有句柄 |
| `DistinctOwnersWithSameNamespaceAndName_HaveDistinctTokensAndIsolatedState` | L732 | Fact | F01 | 同实例、同 `NamespaceId`、同 `SymbolName` 的两 `OwnerId` 拥有独立 `Token` 与隔离写权 |
| `DefaultHandlesAndMismatchedSlotTypes_FailCleanlyEverywhere` | L776 | Fact | F01 | 覆盖 `default` 的 `RuntimeId`/`OwnerId`/`ParticipantId`/`StateKey<T>`/`StateKeyId`/`StatePrecondition` 及同索引错类型键 |
| `ReadWhitelist_EnforcesAuthorizedReadersWhileAllowingWriterAndSnapshot` | L828 | Fact | F01 | 验证 `AllowedReaders` 拒绝越权参与者，始终放行权威写者、`AllowedReaders == null` 开放槽位与外部 `StateSnapshot` |
| `SameValueWrite_BumpsLastWriteRevisionAndPreservesHistoricalSnapshot` | L887 | Fact | F01 | 验证显式同值写入仍递增 `LastWriteRevision`，且历史 `StateSnapshot` 保持旧值与旧版本 |

### 7.2 跨模块集成与负载验证交叉引用

| 测试类 | 测试方法名 | 源码行 | 关联编号 | 验证侧重点 |
|---|---|---|---|---|
| `ArchitectureBoundaryTests` | `SourceFiles_FollowStrictAcyclicNamespaceDependencyDag` / `CompiledAssemblyTypes_FollowStrictAcyclicNamespaceDependencyDag` | L77 / L125 | F15 | `State` 仅依赖 `Primitives` |
| `ArchitectureBoundaryTests` | `ProductionKernelSources_ContainZeroForbiddenSemanticOrImpureTokens` / `KernelAssembly_HasZeroMutableStaticFields` | L216 / L250 | F15 | 语义失明与零可变静态字段 |
| `RuntimeLifecycleAndConcurrencyTests` | `TwoRuntimes_WithIdenticalRuntimeIdAndNamespace_AreCompletelyIsolated` | L85 | F01 | 端到端双实例隔离 |
| `RuntimeLifecycleAndConcurrencyTests` | `ConcurrentSnapshotReaders_AlwaysObserveAtomicCoupledState` | L1232 | F02 | 多线程无锁读者始终观察原子耦合状态 |
| `MultiScaleAndLoadVerificationTests` | `ValueIsolationLoadComparison_DirectVsJsonVsBinaryCodec_R07` | L163 | R07 / G07 | `1,000` / `10,000` 次 Direct vs JSON vs 二进制 Codec 量化负载对比与全路径隔离 |

---

## 8. 版本演进记录

| 日期 | 分支 / 提交基线 | 变化原因 | 影响范围 | 相对 L1 R1 的迁移与兼容说明 |
|---|---|---|---|---|
| `2026-12-05` | 分支 `kernel-redesign/layer1-r2` · 起点基线 `ec68cdc`（含前置 L0 收口 `a354b37`） | 执行 Layer 1 第二轮独立重开发（`D2-L1-R2`），落地 R07 双路径值隔离、FIX-09 跨实例 `RuntimeScopeToken` 引用隔离与 G12 同步活体文档 | `src/Avls.Kernel/State/` 全部 7 个文件与 `ValueIsolationAndIdentityTests.cs` | 1. 相对 L1 R1 全量编码读写，新增 `Direct` 直接值路径（由 `DirectValueSafety` 保守证明）与 `Codec` 独占字节缓冲路径，避免标量/只读结构体的全量序列化开销。<br>2. 明确拒绝 `ImmutableDictionary`/`ImmutableList`/`ImmutableHashSet` 与 `LayoutKind.Explicit` 进入 `Direct` 路径，须迁移为显式 `IValueCodec<T>` 或改用 `ImmutableArray<T>`。<br>3. 所有句柄等价性由 `RuntimeScopeToken` 引用相等守卫，修复同 `RuntimeId` 重放实例间的跨实例句柄误用风险。<br>4. 废除旧版 `OwnsTopic` 及共享 Owner 写入权，严格执行“一 `OwnerId` 绑定唯一权威 `ParticipantId`”，`NamespaceId` 仅作分组名称。<br>5. 保持 `Avls.Kernel.Primitives`（Layer 0）冻结不变，无破坏性修改。 |
