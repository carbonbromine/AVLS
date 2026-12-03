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

## A2b 冻结契约

- **独立 `AttentionState` 与单写权威**：注意力状态属于个体而非任何 `Operation` 或 `Span`。权威生理/心理输入 `SubjectiveBaseline`（含单一 `Fatigue` 真值、投入 `E`、稳定性 `G`、基础响应性、无聊、目标压力、睡眠/不可响应标志）由宿主绑定的 `bodyOwner` 命名空间写入，注意力模块不另存一份冲突疲劳值；修饰器由各自注册的 `modifierSources` 在自有命名空间按 `(Owner, Key)` upsert，重复键覆盖而非无限叠加，带精确 TTL 定时器与按源/按维度/总和限幅。
- **确定性 `decimal` 标尺（无 `.65` 固定前置死区）**：`StimulusIntensity` 按 `0 / 0.20 / 0.50 / 0.80 / 1.00` 映射。`Q_i = clip(w_u*U + w_s*S + w_r*Rel + w_a*Attr + w_n*N - w_h*H, 0, 1)`，正权重非负且精确之和为 `1`，缺失维度用显式默认值而不重新归一。外源响应增益 `R_ext = clip(baseR - slope*F + mod, minExt, 1)` 与内源增益 `R_int` 分离，`Q'_i = clip(R*Q_i, 0, 1)`；有焦点屏障 `B = clip(b0 + bE*E + bG*G - bF*F + mod, floor, ceiling)` 与空闲屏障独立。`D_i = Q'_i - B - K_i`。
- **迟滞、驻留、冷却与预算**：初次进入竞争需 `D_i >= 0`，已在竞争中保留至 `D_i < -h`（默认 `h = 0.05`）；最短焦点驻留、单候选冷却、内部自主认知最小间隔、每源每轮上限、每轮总上限与滑动窗口认知预算联合防抖防风暴。可信紧急规则（由核心 `StimulusScoringRule` 声明，不能由业务上报载荷伪造）可绕过普通冷却、驻留与睡眠常规抑制；硬能力丧失仍走 A1 `Invalidate`。
- **内部动机与满足反馈**：内部动机复用 A0 `MotivationSignal`，仅作竞争候选，绝不创建 `Activity`、`Operation`、`BehaviorIntention` 或 `Observation`，也不修改业务未读状态。提供 `RecordFeedback`（继续工作忽略、休息/行动满足、认知预算记账），避免未变化旧刺激每帧重复打断，同时允许更高强度/新版本真实重评。
- **三层执行与可解释归因**：`NeedDecisionTier` 区分 `PreAttentive` / `AttentionSelection` / `ExplicitCognition`；`Evaluate` 与无副作用 `PreviewEvaluate` 产出完整 `Q` 分解、`B` 分解、修饰器明细、`K`、`D`、派生目标容量 `DerivedCapacities`（供 A1 原子 `SetCapacity` 使用）与淘汰/选中原因。

## A2b 验收

[标定配置与规则](../../src/Avls.Life.Core/Attention/AttentionProfile.cs)、[状态与归因契约](../../src/Avls.Life.Core/Attention/AttentionContracts.cs)、[注意力命令](../../src/Avls.Life.Core/Attention/AttentionCommands.cs)、[注意力竞争模块](../../src/Avls.Life.Core/Attention/AttentionModule.cs)、[A2b 验收测试](../../tests/Avls.Life.Core.Tests/AttentionModuleTests.cs)。Kernel 零改动，无模型 SDK 引用。

| 预期 | 验证结果 |
|---|---|
| A09 / A12 动态屏障与迟滞 | 同一未读通知在 `Q = 0.52` 不变、屏障 `B` 由 `0.58` 降至 `0.44` 时跨界（`D = +0.02`）；2 分钟最短焦点驻留抑制普通通知，可信紧急警报绕行获选；`B` 轻微回升至 `-0.05 <= D < 0` 时迟滞维持竞争，跌破 `-0.05` 后退出竞争集合。 |
| A13 空闲无 `.65` 死区 | 空闲基础屏障 `0.05` 独立于有焦点屏障；低紧迫高吸引刺激（`U = 0`、`Q = 0.340 < 0.65`）获选（`D = +0.290`）。缺失维度按显式默认值 `0` 计入（`0.25 * 0.50 = 0.125`），不重归一通胀。 |
| A14 单源疲劳与硬约束 | 单一权威 `Fatigue` 从 `0.10` 升至 `0.90` 同步削弱屏障（`-bF*F`）、外源响应增益（`0.93 -> 0.37`）与派生目标容量（执行维度 `55`，可直接交给 A1 `SetCapacity` 原子降级），抑制普通外源通知；内源增益保持独立（`1.00`）；睡眠标志抑制常规候选；A1 `Invalidate` 硬约束不等待仲裁立即生效。 |
| A15 内部自主机会与预算 | 无任何外部刺激时，内部动机可触发 `SelectedForCognition`；单轮与跨轮受 `InternalOpportunityInterval`（10 分）及滑动窗口预算（30 分内 2 次）约束，窗口滑出后恢复名额。 |
| T01 80 分钟测试 profile | 精确 `decimal` 复现 `B=.80-.003t`、`Q=.22+.005t`、`K=.06`：`t=79` 得 `D=-0.008` 未跨界，`t=80` 得 `D=0.000` 跨界；全程无 `BrowsePhone` 任务、无 Pending 占位、无伪造观察。 |
| T04 / T07 忽略与满足反馈 | `DismissedContinue` 增加习惯化并抑制未变化旧版本；`Satisfied` 抑制同级或更低强度的重采样而不立刻打断复工；更高强度（`Severe`）新版本真实突破抑制重新竞争。 |
| 修饰器治理与防刷屏 | 重复 `(Owner, Key)` 覆盖不堆叠；单源限幅与跨源总限幅顺序无关生效；容量修饰拒绝小数；TTL 精确到期与自有键撤回有效。10 条低分通知独立评分不累计破障；单源每轮上限防止挤占他源；`PreAttentive` 与 `AttentionSelection` 均不消耗显式认知预算；基线与动机来源水位拒绝陈旧版本与跨源劫持。 |

严格重建 `dotnet build Avls.sln -t:Rebuild -warnaserror`（0 警告、0 错误）与全量测试 `dotnet test Avls.sln --no-build` 实测 **152 项通过**（Runtime 62 / Life Core 56 / Legacy 34），0 失败/跳过。`AttentionProfile.Default` 与 80 分钟 profile 均为可替换原型标定，非人体实验常数。
