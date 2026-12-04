# Layer 1 Runtime Foundation — 阶段规格（L1.1，未冻结）

本文件描述已实现的内部纵向原型，并非完整公开 API。行为目标以 [开发指导](../dev/layer1_development_guide.md) 为准。总体架构基线原文未获得，本文件不替代该原文。

## 职责与依赖

依据指导 §1，L1 包含 State、Transactions、Messaging、Scheduling、Runtime Coordination 五职责域。Runtime Coordination 是唯一根发布者；L2/L3/Life Core 不属于本轮。当前实现：
- State -> Primitives + BCL：OwnedState.cs。
- Transactions -> State + Primitives + BCL：TransactionSession.cs。
- Runtime -> State + Transactions + Primitives + BCL：RuntimeCore.cs。
- Messaging / Scheduling 尚未实现。根目前只覆盖状态、时间坐标、版本与运行身份；未来 pending work、序号、必要事实必须并入同一提交协议。

## 当前内部契约

配置一次性封闭。RegisterOwner 产生运行实例作用域的引用身份；重复 namespace 合法。RegisterJson 明确选择 JSON codec；Register 接受一对可信 encode/decode 函数。重复局部名称（包括异类型）、外部 Owner、无效名称、null 值拒绝；写入时必须已注册且可物化。配置关闭后不接受注册。当前 Owner 同时作为内部 spike 调用帧身份；L1.2 必须引入独立参与者身份与注册操作，支持一个参与者持有多个 Owner。不得将现有直接委托调用暴露为公开 API。

状态保存独占 byte[]，构造和物化均复制边界字节。Snapshot 仅指向不可变字典的旧根；字典值不暴露底层字节。codec 是可信配置，必须保证值语义、确定性、无副作用和无可变对象别名；通用 JSON 不保证所有任意 CLR 对象无损，注册者必须显式选择适用类型。尚未实现读取投影、公开外部查询与运行作用域版本令牌。

事务在 RuntimeCore 内部同步串行执行，Snapshot 通过 Volatile.Read 获取，成功由 Volatile.Write 一次发布。Before 固定，Current 读草稿，绑定上下文只在活跃同步调用帧有效；越权、异常和深度超限标记事务 Faulted，即使内部捕获也不可提交。正常拒绝标记整个当前草稿 Rejected；可通过显式 TryCandidate 隔离一级候选。子草稿成功后合并状态，失败后丢弃；候选校验与最终校验均按注册顺序执行完整约束。初始根亦执行约束。约束只获得活跃期只读视图。

Revision 初始 0；显式写入即使值相同也算写入，成功根变更增加 1；无变更命令不递增；溢出失败且不回绕。状态项保存最后写入版本。逻辑时刻在 L1.1 固定，不提供推进。当前尚无独立接纳、工作结算、取消、冲突、预算耗尽、重放或关闭。

## 内部测试示例

见 StateTransactionSpikeTests.JointCommitAndScopedIdentity；装配配置、注册两个独立 Owner、允许协作、创建 RuntimeCore、执行一次联合事务并读取新旧 Snapshot。该入口只供内部 spike，不是未来应用公开 API。

## 未完成边界

L1.2–L1.5 尚未完成。任何包含工作队列、消息、时间、事实的 Fxx 条目不得因状态子项通过而整体标 PASS。详见执行报告。
