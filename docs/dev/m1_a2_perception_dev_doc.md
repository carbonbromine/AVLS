# A2：活跃刺激、观察与注意力竞争

基线 main @ 79a0dfa。[Life Core §6–8](../life_attention_design_proposal.md#6-感知模型事实刺激主观体验)、[D4](m1_v2_contract.md)。分 A2a 活跃刺激／真实观察边界与 A2b 动态竞争／动机；各自验收，均不启动外部认知服务。

## A2a 冻结契约

- 每个客观来源是一个可信宿主绑定的 NamespaceId，拥有自己的固定刺激 schema、容量与状态键；内容命令中不允许设置 Source 或任意唤醒分值。成熟内容插件的真实权限治理不在 M1。注册表从已提交状态读取，不扫描 Fact 或积压通知。
- 持续／通知／义务由 (Source, Kind, Reference) 生成稳定身份；瞬时事件附第一次上报的 sourceRevision，不以同一版本/ID重建。每个来源使用跨其所有信号的**单调输入版本**（生产者生态须合并成单一版本流；不能用互不相关的对象局部版本直接替代），即使没有活跃刺激也保留版本水位。已过期或撤回的旧版本永远不能复活，无需无限逐 ID 墓碑。重复同一命令由协调器有界幂等；旧／重复 sourceRevision 使用不同 command ID 时拒绝且没有新事实。确认来源元数据使用 UTC 逻辑边界和受控档位，不由业务声明最终 Q/B/K。
- TTL 由一次性定时器在精确逻辑边界清理，查询也独立过滤已过期状态。来源主动撤回记录更高版本；迟到但已过期的新报告只推进水位，不产生可见刺激。瞬时信号必须给 TTL，义务有 deadline，事实与业务对象的未读、已错过状态独立。硬能力丧失不通过普通高强度报告触发，仍由 A1 的可信环境入口处理。
- Observation 是由感知协调身份在实际注意交付时生成的独立历史（有界 FIFO），必须与当前有效刺激 ID 和来源版本匹配；重复不能伪造体验。进入候选或请求入队不产生观察；意识状态不修改消息已读。已感知后撤回可保留“曾经注意”的历史，而未注意且消失的刺激不会成为历史或新观察。A3 以明确交付执行此边界；一次认知的行为结果还须重新校验。

## A2a 验收

[感知契约](../../src/Avls.Life.Core/Perception/PerceptionContracts.cs)、[感知命令](../../src/Avls.Life.Core/Perception/PerceptionCommands.cs)、[注册表与观察模块](../../src/Avls.Life.Core/Perception/PerceptionModule.cs)、[A2a 验收测试](../../tests/Avls.Life.Core.Tests/PerceptionModuleTests.cs)。Kernel 零改动。

| 预期 | 验证结果 |
|---|---|
| A08 未注意消失不入观察 | 未注意的轻微疼痛撤回、瞬时声响在精确 TTL 边界过期后均从 `ReadCurrent` 移除，`ReadHistory` 保持为空，迟到 `ObserveDelivered` 拒绝且快照不变；已注意后撤回保留观察历史并允许确认。 |
| A09 意识与未读正交 | 通知经 `ObserveDelivered` / `Acknowledge` 并过期消退后，独立业务命名空间下的 `unread=true` 保持不变。 |
| A10 稳定 ID 与单调水位 | 同一持续刺激多次采样更新单条记录、保留 `CreatedAt` 并刷新 `UpdatedAt`；同 command ID 重放返回原版本且无新事实，复用 command ID 改载荷返回 `Conflict`；旧/重复 `sourceRevision`、撤回/过期后的旧版重报及迟到已过期报告均不复活或生成可见刺激。 |
| 瞬时与义务边界 | 瞬时刺激必填 TTL 并按首次版本区分发生标识；义务必填 deadline 且按 UTC 规范化封顶 `expires`，到期或被过期版本覆盖均发布 `stimulus.deadline-reached`。 |
| 权威隔离与有界内存 | 角色重叠、重复来源、外部声明 `Internal`、越界上限均在构造期拒绝；来源越权上报或伪造观察被拒；`MaxActive` 满容拒绝新项且不推水位、允许原地更新；观察历史 FIFO 严格有界；`Severe` 上报不会自动打断 A1 活动。 |

严格重建 `dotnet build Avls.sln -t:Rebuild -warnaserror`（0 警告、0 错误）与全量测试 `dotnet test Avls.sln --no-build` 实测 **143 项通过**（Runtime 62 / Life Core 47 / Legacy 34），0 失败/跳过。

## A2b 待冻结

按小数基准表实现 Q、动态 B 与 K；疲劳为同一领域输入的派生影响，分别调节屏障及外部响应；迟滞、作用域与生命周期可核对。疲劳/无聊等内部信号是候选，不产生活动或行为承诺。采用有界单次评分和计划提示；运行时状态与行为协调在 A3 连接。
