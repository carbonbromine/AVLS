# A1：Life Core 活动、情境与原子分配

基线 main @ aa50340。[Life Core §3–5](../life_attention_design_proposal.md#3-情境活动与任务) 与 [D3/D4](m1_v2_contract.md)。分为 A1a 基础接入和 A1b 分配、切换、恢复；各自严格测试后提交，不把 A1a 当完整 A1。

- LifeActivityModule 注册领域命令与区间处理器。由宿主显式初始化，五维容量和唯一前景资源只在 Life Core 注册。内核不存在这些默认资源，也不判断活动语义。
- 域内不可变快照保存 Context、活动身份/定义、独立恢复意图和 ActivityId → OperationId 关联。实际执行时长、有效工作量、分配和当前前景归 K2；快照的焦点从唯一前景资源的实际持有导出，不持久化第二份焦点。Context 与 Operation 生命周期不同；上下班等情境边界用一次性定时器，任务终止不会结束 Context。
- A1a：注册固定需求表，显式初始化/打开与结束情境、可行则开始、正常完成。Ongoing 必有实际起点，工作量按 t0 模式和已提交分配积算；采用每逻辑 tick 的整数样例速率，避免不同推进切片引入浮点漂移。完成需显式确认，有目标时由账本检查；不会因拥有任务而默认累计领域工作。情境结束只终止绑定且不再有效的活动，不影响其他活动或设备。
- A1b：有效且已批准的输入才启动切换；前景优先、稳定后台顺序与有限 profile 降级，允许共存、暂停、放弃与拒绝，装配显式硬约束。恢复按独立意图、绑定情境、地点、期限、最新意图、资源重验，不能由租约结束泛化成自动恢复所有暂停者。上下文与进度不随恢复换新 ID。未批准的刺激、观察、认知与真实模型不属于 A1。

验收使用编程／会话／播放拆分等可重复轨迹；不宣称 profile 数字是人体校准。先验证领域状态和 Kernel 计划共同提交，再做更复杂的注意力竞争。

## A1a 验收

[活动模块](../../src/Avls.Life.Core/Activities/LifeActivityModule.cs)、[定义与模式](../../src/Avls.Life.Core/Activities/ActivityDefinition.cs)、[接入命令](../../src/Avls.Life.Core/Activities/LifeActivityCommands.cs)、[实际测试](../../tests/Avls.Life.Core.Tests/ActivityModuleTests.cs)。宿主装配模块的 Commands 与 Interval，再以绑定入口显式 Initialize；未初始化时没有默认地点、资源、任务或人物。

- 编程完成后在岗情境仍存在，播放器还持有自己的设备资源；前景从账本推导，旧视图保持不变。
- 当两个活动争用前景时，第二个任务与领域记录都不创建，不改原快照，也不发送失败事实；过期版本被拒。
- 情境计时器在准确逻辑边界结束绑定活动，进度只计入此前区间。显式结束取消原定时器；地点不符或无上下文不能启动受限活动。

实测严格构建和全量测试退出 0，0 警告/错误；127 项通过（Runtime 62 / Life Core 31 / Legacy 34）。A1a 不宣称完成模式降级、策略恢复或硬约束变化。
