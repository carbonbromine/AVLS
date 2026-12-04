# AVLS Kernel · Layer 0 (`Avls.Kernel.Primitives`) 规格说明

- **状态**：已实现并完成独立验收（任务 `D2-L0`，分支 `kernel-redesign/layer0`）
- **程序集 / 命名空间**：`Avls.Kernel` / `Avls.Kernel.Primitives`
- **目标框架**：`net9.0`（仅依赖 .NET BCL `System.Runtime`，无项目引用与第三方 NuGet 依赖）
- **参考依据**：
  - 执行契约：[Layer 0 开发指导](../dev/layer0_development_guide.md)（v0.1，原任务书已归档）
  - 架构基线：[原总体架构](kernel_architecture_baseline.md) 与 [L1 R2 增补](kernel_architecture_addendum_l1_r2.md)（原文件已恢复）
  - 历史参考：[原始交接](../history/AVLS_Kernel_Redesign_Handoff.md)（非冻结 API 规格）

> 本文仅描述当前 Layer 0 已实际落地的公开契约、边界行为与明确非目标；不代表 L1–L3 或整个 Kernel 的最终 API 规格。

---

## 1. 层级定位与不可变原则

1. **彻底语义失明**：Layer 0 不包含任何人类、AI、身体、注意力、认知、情绪、生活时间或运行时生命周期概念；甚至不感知运行时如何启动、运行或关闭。
2. **零外部依赖**：仅依赖 .NET BCL（编译后 `Assembly.GetReferencedAssemblies()` 仅含 `System.Runtime`）。
3. **纯不可变值语义**：四个公开类型均为 `public readonly record struct`，采用显式构造函数与只读 `get` 属性，**无公开可变字段、无 `set`/`init` 访问器**，`with` 表达式无法构造非法状态。
4. **类型独立与开放组合**：无跨类型隐式或显式转换，无统一 ID 基类或统一 `IIdentifiable` 接口。上层可直接组合 L0 原语与 `Guid`、`string` 等 BCL 类型。
5. **文化环境独立**：名称比较与哈希使用 Ordinal 语义；数值格式化使用 `CultureInfo.InvariantCulture`。
6. **无全局可变状态与副作用**：不持有可变静态字段，不访问系统时钟、随机数、文件系统、网络或线程调度。
7. **诊断性 `ToString()`**：当前 `ToString()` 仅用于稳定诊断输出，不定义持久化 wire format 或序列化协议。

---

## 2. 共享命名文法（内部 `SymbolRules`）

`NamespaceId` 与 `SymbolName` 共享内部纯校验类 `internal static class SymbolRules`（无公开扩展点、无正则、无缓存、无配置接口）：

```text
name    := segment ('.' segment)*
segment := [a-z] [a-z0-9_-]*
总长度  := 1..128 个 ASCII 字符（含分隔点）
```

规则细节：
- 每段必须以 ASCII 小写字母（`'a'..'z'`）开头；后续字符允许 `'a'..'z'`、`'0'..'9'`、`'_'`、`'-'`。
- 允许单字符段（如 `a`）、末尾连字符/下划线（如 `a-`、`a_`）及连续连字符/下划线（如 `a--b`），不附加文法未声明的限制。
- 不限制分段数量，仅受总长度 1–128 约束。
- **拒绝**：空字符串、前后/内部空白、大写字母、非 ASCII/Unicode 字符（含土耳其 `ı`/`İ`、组合重音、全角字符、非 ASCII 数字）、数字/下划线/连字符开头的段、空段（`..`）、前后分隔点（`.a`、`a.`）、换行符（`\n`、`\r`、尾部换行）、嵌入 NUL（`\0`）、其他标点符号以及长度超过 128 的字符串。
- **禁止静默规范化**：不执行 `Trim()`、大小写转换或 Unicode 归一化。
- **无保留名称策略**：`kernel`、`system` 等均为普通合法语法名称，不具备特殊权限或标识位。

---

## 3. 公开原语契约

### 3.1 `NamespaceId`

用于组织分段符号名称，**不表达**调用身份、授权、模块实例、状态归属或资源所有权。

```csharp
public readonly record struct NamespaceId : IComparable<NamespaceId>
{
    public NamespaceId(string value);
    public string Value { get; }
    public bool IsValid { get; }
    public static bool TryParse(string? value, out NamespaceId result);
    public int CompareTo(NamespaceId other);
    public bool Equals(NamespaceId other);
    public override int GetHashCode();
    public override string ToString();
    // record struct 自动合成：Equals(object?), operator ==, operator !=
}
```

| 操作 / 场景 | 实际行为 |
|---|---|
| `new NamespaceId(null!)` | 抛出 `ArgumentNullException`（`ParamName == "value"`） |
| `new NamespaceId(invalid)`（非 null） | 抛出 `ArgumentException`（`ParamName == "value"`） |
| `TryParse(null 或 invalid, out result)` | 返回 `false`，`result` 置为 `default`，不抛参数校验异常 |
| `default(NamespaceId).IsValid` | 返回 `false`（不抛异常） |
| `default(NamespaceId).Value` | 抛出 `InvalidOperationException` |
| `default(NamespaceId).ToString()` | 返回固定字符串 `"<uninitialized>"` |
| 有效值 `ToString()` | 返回原始合法字符串 |
| `Equals` / `==` / `!=` | `StringComparison.Ordinal`；`default == default` 为 `true`，`default == valid` 为 `false`，不抛异常 |
| `GetHashCode()` | `default` 返回 `0`；有效值使用 `StringComparer.Ordinal.GetHashCode`（不保证跨进程稳定） |
| `CompareTo(other)` | `string.CompareOrdinal`；`default` 等于 `default` 且排在所有有效值之前 |
| 关系运算符 `<, <=, >, >=` | 不提供（按最小契约仅实现 `IComparable<NamespaceId>`） |

旧版 `NamespaceId.Kernel`、`IsKernel`、`CreateForPlugin()`、`OwnsTopic()` 均未迁移，且不提供 `IsParentOf`。

---

### 3.2 `SymbolName`

表示稳定的机器可读符号名。与 `NamespaceId` 拥有完全一致的成员签名、共享命名文法、默认值语义、异常类型、Ordinal 排序与诊断格式，但为**完全独立的强类型**：

- 不提供 `NamespaceId` ↔ `SymbolName` 隐式或显式转换。
- `new NamespaceId("alpha").Equals((object)new SymbolName("alpha"))` 返回 `false`。
- 不强制上层将数字开头的外部 ID、数据库键或自由文本建模为 `SymbolName`。

```csharp
public readonly record struct SymbolName : IComparable<SymbolName>
{
    public SymbolName(string value);
    public string Value { get; }
    public bool IsValid { get; }
    public static bool TryParse(string? value, out SymbolName result);
    public int CompareTo(SymbolName other);
    public bool Equals(SymbolName other);
    public override int GetHashCode();
    public override string ToString();
    // record struct 自动合成：Equals(object?), operator ==, operator !=
}
```

---

### 3.3 `LogicalInstant`

表示逻辑时间轴上的坐标，单位固定为 **100 纳秒**（与 `TimeSpan.Ticks` 一致）。它不是 UTC 时间戳，也不是时钟服务。

```csharp
public readonly record struct LogicalInstant : IComparable<LogicalInstant>
{
    public LogicalInstant(long ticks);
    public long Ticks { get; }
    public static LogicalInstant Zero { get; }
    public int CompareTo(LogicalInstant other);
    public bool Equals(LogicalInstant other);
    public override int GetHashCode();
    public static LogicalInstant operator +(LogicalInstant instant, TimeSpan duration);
    public static LogicalInstant operator -(LogicalInstant instant, TimeSpan duration);
    public static TimeSpan operator -(LogicalInstant left, LogicalInstant right);
    public static bool operator <(LogicalInstant left, LogicalInstant right);
    public static bool operator <=(LogicalInstant left, LogicalInstant right);
    public static bool operator >(LogicalInstant left, LogicalInstant right);
    public static bool operator >=(LogicalInstant left, LogicalInstant right);
    public override string ToString();
    // record struct 自动合成：Equals(object?), operator ==, operator !=
}
```

关键边界与算术语义：
- **取值范围**：`long.MinValue` 至 `long.MaxValue` 全部有符号刻度（含负值）；`default(LogicalInstant)` 与 `LogicalInstant.Zero`（刻度 `0`）等价。负坐标仅表示相对于原点的位置，不代表运行时允许时间倒流。
- **显式 `checked` 算术**：`+`、`- TimeSpan`、`- LogicalInstant` 均在运算符内部使用 `checked(...)`，**不受调用方 `unchecked` 上下文影响**；溢出时抛出 `OverflowException`，不截断、不饱和、不回绕。
- **直接减法（不对 `duration` 取负）**：`instant - duration` 执行 `checked(instant.Ticks - duration.Ticks)`，因此 `new LogicalInstant(long.MinValue) - TimeSpan.MinValue` 合法返回 `LogicalInstant.Zero`，而 `LogicalInstant.Zero - TimeSpan.MinValue` 抛出 `OverflowException`。
- **差值语义**：`left - right` 返回 `TimeSpan.FromTicks(checked(left.Ticks - right.Ticks))`，允许负差值（如 `5 - 10 = -5 ticks`）。
- **比较语义**：`CompareTo` 委托 `long.CompareTo`（不通过相减实现，极值比较无溢出）。
- **格式化**：`Ticks.ToString(CultureInfo.InvariantCulture)`，纯十进制整数（ASCII 负号，无日期、时区、千分位或单位后缀）。
- **时间轴身份**：仅同一逻辑时间轴内的比较与求差有意义；Layer 0 不包含 `TimelineId` 或 `ClockId`，由上层按需组合。

---

### 3.4 `Revision`

表示非负整数提交版本号。

```csharp
public readonly record struct Revision : IComparable<Revision>
{
    public Revision(long value);
    public long Value { get; }
    public static Revision Zero { get; }
    public int CompareTo(Revision other);
    public bool Equals(Revision other);
    public override int GetHashCode();
    public static bool operator <(Revision left, Revision right);
    public static bool operator <=(Revision left, Revision right);
    public static bool operator >(Revision left, Revision right);
    public static bool operator >=(Revision left, Revision right);
    public override string ToString();
    // record struct 自动合成：Equals(object?), operator ==, operator !=
}
```

关键边界与语义：
- **取值范围**：`0` 至 `long.MaxValue`（含两端）；传入负值抛出 `ArgumentOutOfRangeException`（`ParamName == "value"`，携带 `ActualValue`）。
- **默认值**：`default(Revision)` 与 `Revision.Zero`（值 `0`）等价，无未初始化特殊负值。
- **比较与格式化**：`CompareTo` 使用 `long.CompareTo`；`ToString()` 使用 `CultureInfo.InvariantCulture` 十进制整数。
- **无递增算术**：不提供 `++`、`Next()`、`+`、`-` 或全局版本计数器；递增策略与作用域归属（如不同 Runtime 的提交序列）由上层负责。

---

## 4. 明确非目标与暂缓事项

以下内容在本阶段明确**不进入** Layer 0：

- `QualifiedName`（上层自行组合 `NamespaceId` 与 `SymbolName`）
- `EntityId`、`Id<T>`、`IIdentifiable`、`BaseId` 等统一实体/ID 框架
- `ModuleId`、`OwnerId`、`ScopeId`、权限凭据与命名空间归属校验
- `LogicalDuration`、`LogicalInterval`、`IClock`、真实时间 `TimeProvider` 封装与默认时区
- `CorrelationId`、`CommandId`、`ExecutionId`、`SequenceId`
- `Quantity`、`Unit`、`Priority`、`Result<T>`、全局错误码
- 全局 ID / `Revision` 生成器
- 持久化协议、JSON Converter、序列化器与 Schema 注册表
- L1–L3 实现（State、Transactions、Messaging、Scheduling、Runtime Services、Hosting）
- Life Core、业务插件与旧 M1/M1 V2 兼容层
