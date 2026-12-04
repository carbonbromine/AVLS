## LogicalInstant
只读时间轴模拟结构。核心是一个long存储的64位整数，代表当前时间轴的tick数，每一tick默认为100ns（方便与TimeSpan兼容，且模拟精度很高，可以覆盖29227年）
## NamespaceId
是一个不可变的强类型命名空间值对象，底层封装经过严格 ASCII 分段文法校验的字符串（[a-z][a-z0-9_-]* 以 . 分隔，1–128 字符，无静默规范化）。它仅用于名称分组、防冲突与确定性 Ordinal 排序，不表达身份、权限、保留字或资源归属；未初始化默认值（default）标记为 IsValid == false，访问 Value 会抛出异常以防止误用。
## Revision
是一个不可变的非负整数提交版本值对象（0 ~ long.MaxValue，default == Zero，负值抛 ArgumentOutOfRangeException）。它用于标识和比较状态提交顺序、区分同一 LogicalInstant 下的多次快照以及支撑上层乐观并发校验；本身不提供 ++/Next() 递增算术，也不维护全局计数器或作用域归属，分配策略与所属范围完全由上层（L1）负责。