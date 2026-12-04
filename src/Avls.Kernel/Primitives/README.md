# Layer 0 — Primitives

完整契约参见 [Layer 0 规格说明](../../../docs/architecture/layer0_spec.md)。

## LogicalInstant
逻辑时间轴上的不可变坐标，采用有符号 64 位整数，单位为 100 ns（与 TimeSpan 的 Tick 一致）。坐标范围为 long.MinValue 至 long.MaxValue，相对于零点约为负 29227 年至正 29227 年。坐标差不一定能表示为 TimeSpan；运算显式 checked，溢出时抛出 OverflowException。原语不提供时钟、日历或运行时推进策略。

## NamespaceId
不可变强类型命名空间值对象，仅用于名称组织及确定性 Ordinal 排序，不表达身份、权限或所有权。默认值未初始化，IsValid 为 false，访问 Value 会抛出异常。

## SymbolName
独立于 NamespaceId 的不可变强类型机器可读符号名，采用相同命名文法和默认值语义，不提供两者之间的隐式或显式转换。

## SymbolRules
内部纯校验辅助类，不属于公开 API。NamespaceId 与 SymbolName 共用 ASCII 分段文法：每段匹配 `[a-z][a-z0-9_-]*`，以点分隔，总长 1–128 字符；不执行静默规范化。

## Revision
不可变非负提交版本值对象（0 至 long.MaxValue，默认值为零）。用于比较提交顺序，不提供递增算术、全局计数器或作用域归属；版本分配与运行时作用域由上层负责。
