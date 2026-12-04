# Avls.Kernel.Primitives（Layer 0）

本目录实现 AVLS 内核 **Layer 0（Primitives）** 的四个公开不可变值对象与一个内部校验辅助类，零上层依赖、零第三方依赖、彻底语义失明。完整公开契约、默认值语义、异常边界与非目标请以正式规格文档 [docs/architecture/layer0_spec.md](../../../docs/architecture/layer0_spec.md) 为准。

## LogicalInstant

不可变逻辑时间轴坐标值对象（`public readonly record struct`），底层以有符号 64 位整数 `long` 表示 100 纳秒刻度（与 `TimeSpan.Ticks` 单位一致）。

- **取值范围**：允许 `long.MinValue`（`-9,223,372,036,854,775,808` ticks，约 `-29,227.7` 年）至 `long.MaxValue`（`+9,223,372,036,854,775,807` ticks，约 `+29,227.7` 年）的全部有符号刻度，全轴总跨度约 **58,455.4 年**（负坐标仅表示相对原点的位置，不代表单时间轴正常运行允许倒退；单个 `TimeSpan` 可表示的最大正差值为 `long.MaxValue` ticks，约 `29,227.7` 年）。
- **默认值**：`default(LogicalInstant)` 与 `LogicalInstant.Zero`（刻度 `0`）等价。
- **算术与比较**：`+`、`- TimeSpan`、`- LogicalInstant` 均在内部显式采用 `checked` 运算，溢出抛出 `OverflowException`，不截断、不回绕；`CompareTo` 直接委托 `long.CompareTo`，极值比较无溢出。
- **边界**：不包含时钟源、日历映射、时区或时间轴身份。

## NamespaceId

不可变的强类型分段命名空间值对象（`public readonly record struct`），底层封装经 `SymbolRules` 严格校验的 ASCII 字符串（`segment ('.' segment)*`，其中 `segment := [a-z][a-z0-9_-]*`，总长度 1–128 字符，无静默裁剪、大小写转换或 Unicode 归一化）。

- **定位**：仅用于名称分组、防冲突与文化无关的 `Ordinal` 排序，**不表达**身份、权限、保留字或资源归属权（`kernel`、`system` 仅为普通合法名称）。
- **默认值**：`default(NamespaceId)` 标记为 `IsValid == false`，访问 `Value` 抛出 `InvalidOperationException`，`ToString()` 返回 `"<uninitialized>"`，在 `CompareTo` 中排在所有有效值之前。

## SymbolName

不可变的强类型机器可读符号名值对象（`public readonly record struct`），与 `NamespaceId` 共享完全相同的 ASCII 分段命名文法、默认值语义、异常类型、`Ordinal` 排序与诊断格式，但两者为**完全独立的类型身份**：

- 不提供 `NamespaceId` 与 `SymbolName` 之间的隐式或显式类型转换。
- `new NamespaceId("alpha").Equals((object)new SymbolName("alpha"))` 返回 `false`。
- 仅适用于符合符号文法的稳定机器可读名称，不强制上层将任意外部键、数字开头 ID 或自由文本建模为 `SymbolName`。

## Revision

不可变的非负整数提交版本值对象（`public readonly record struct`），有效范围为 `0` 至 `long.MaxValue`（负值抛出 `ArgumentOutOfRangeException`）。

- **默认值**：`default(Revision)` 与 `Revision.Zero`（值 `0`）等价，无未初始化特殊负值。
- **边界**：用于标识和比较提交顺序、区分同一 `LogicalInstant` 下的多次快照及支撑乐观并发校验；本身不提供 `++`、`Next()` 等递增算术，也不维护全局计数器或作用域归属，分配策略与所属范围完全由上层（Layer 1）负责。

## SymbolRules（internal）

`internal static class SymbolRules`，供 `NamespaceId` 与 `SymbolName` 共享的纯 ASCII 字符扫描校验辅助类：

- 无公开扩展点、无正则表达式、无静态缓存或可变状态、无配置接口。
- 提供 `IsValid` 与 `Validate` 两个内部入口及未初始化诊断显示常量 `UninitializedDisplay`（`"<uninitialized>"`）。
- 显式拒绝 `null`、空串、超长（`> 128`）、空白、大写字母、非 ASCII/Unicode 字符、控制字符（含 `\0`/`\r`/`\n`）、空段（`..`）、首尾分隔点（`.a`/`a.`）及非 `[a-z]` 开头分段。
