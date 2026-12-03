# A3：脚本化认知协调与 K3 执行租约集成

基线 main @ 9d6421d。[Life Core §8](../life_attention_design_proposal.md#8-感知注意力与-llm-三层执行)、[K3 执行组](m1_k3_execution_dev_doc.md)、[D4](m1_v2_contract.md)。不引入真实 LLM、网络 I/O 或后台轮询线程；使用可注入的脚本化执行器与 K3 `RuntimeExecutionQueue` 租约验证完整边界。

## 冻结契约

- **单一可信生命协调权威**：`CognitionModule` 要求与 `LifeActivityModule`、`PerceptionModule`、`AttentionModule` 共享同一个宿主绑定的可信协调者 `NamespaceId`（各自独占状态键 `a1.scene` / `a2.observations` / `a2b.state` / `a3.cognition` 与命令前缀 `a1.*` / `a2.*` / `a2b.*` / `a3.*`），而所有客观感知来源（`body`、`mail`、`calendar` 等）与基线/修饰器来源继续严格隔离在各自 `NamespaceId`。这样无需放宽 Kernel 命名空间隔离，即可在**单一原子事务**内联合提交观察交付、注意反馈、认知资源申请/释放与前景转交。
- **四阶段边界分离**：
  1. **入队（`Enqueue`）**：支持合并 1..N 条触发原因（外源 `StimulusId+SourceRevision` 或内源 `MotivationId+SourceRevision`），保留完整稳定引用；按活跃/排队触发键去重并受队列容量与单飞约束。**入队不创建 `Observation`，不申请认知资源，不暂停当前活动。**
  2. **领取与封帧（`Claim`）**：先在最新已提交快照复核能力状态（`!Incapacitated`）、可选上下文与触发项有效性。若全部触发项已撤回/过期/被新版本覆盖，则直接转为 `CancelledStale`，**不伪造 `Observation`、不占资源、不暂停当前活动**（T11）。有效时在同一事务内通过 `PerceptionModule.TryObserve` 交付真实观察、通过 `LifeActivityModule` 暂停当前前景（仅记录本次被中断的特定活动，不挂载历史 `Paused` 活动）、创建临时认知 `Operation` 占用 `ForegroundResource` 与认知维度、记录 `CognitionRequested` 预算，并组装**主观 `CognitionFrame`**（仅含当次交付观察、触发动机、有界近期已注意历史、可恢复候选、活跃目标与可用动作列表，绝不注入全知世界快照或原始事实日志）。
  3. **异步执行与世界推进**：脚本化执行器在 K3 `RuntimeExecutionLease` 保护下于协调器事务外运行；逻辑时钟持续推进、客观消息可撤回、硬失能可立即生效，绝不因等待模型冻结世界（A16、T14）。
  4. **结果回流与重验（`DeliverResult` / `AbortTurn`）**：K3 `CompleteAsync` 直接投递预注册命令 `a3.cognition-result`。若该回合已被硬失能或中止清理，命令直接拒绝（`ResultRejected`）且快照不变（T14）。若回合仍活跃但触发刺激已失效或动作前置/资源冲突不满足，则**原子释放认知 `Operation` 且拒绝执行过时动作**（标记 `ActionRejected`、记录 `BehaviorIntention` 拒绝结果、不修改业务未读，A16）。若动作有效：
     - `SwitchActivity`：在同一 `OperationPlan` 内完成认知 `Operation` 并启动目标活动，原被中断活动直接保持 `Paused`（或按授权 `Degrade` / `Replace`），**零瞬时恢复、零双前景占用**（T05），按策略登记 `ResumeIntention`（A02 短回复条件 `AutoResume`；A03 长聊天留在前景不恢复看剧）。
     - `ContinuePrevious`：完成认知 `Operation` 并仅恢复本次被中断的特定活动（若仍合法且有资源），可选登记 `DismissedContinue` 反馈（T04、T08）。
     - `TakeLeave`：完成认知 `Operation`、结算并结束在岗 `Context`、按策略保持工作活动 `Paused` 或显式取消 `Abandoned`，同时**完整保留独立 `LifeGoalRecord` 工作目标**（T10）。
     - `AbandonActivity` / `NoOp`：显式放弃指定活动或仅结束认知释放资源（A01），不无条件恢复全部 `Paused` 活动。
  - **异常、超时与取消（`AbortTurn`）**：释放 K3 租约与认知 `Operation` 资源，不伪造 `Observation` 或 `Acknowledged`，不改写业务未读状态，不自动恢复全部暂停活动（A17）。
- **硬失能优先路径（`ApplyIncapacity`）**：可信硬约束不等待模型返回，在同一事务内置 `Incapacitated = true`、立即失败指定受影响活动与活跃认知 `Operation`、将排队/活跃认知回合标为 `Invalidated`，同时保持无关客观设备（如独立播放器）继续运行（T09、T14）。`RestoreCapability` 仅解除失能标记，不自动批量复工。
- **显式有界等待（T02）**：`LifeActivityModule` 补充 `StartPending` / `ActivatePending` / `CancelPending` / `Abandon`；仅显式允许等待的请求可创建 `Created` + `OperationStatus.Pending`（零资源占用、带到期定时器与复核键），前置失效或到期自动取消，无幽灵占用。

## A3 验收

[认知契约](../../src/Avls.Life.Core/Cognition/CognitionContracts.cs)、[认知命令](../../src/Avls.Life.Core/Cognition/CognitionCommands.cs)、[认知协调模块](../../src/Avls.Life.Core/Cognition/CognitionModule.cs)、[脚本化宿主桥](../../src/Avls.Life.Core/Cognition/ScriptedCognitionHost.cs)、[A1 认知转交与等待原语](../../src/Avls.Life.Core/Activities/LifeActivityModule.Cognition.cs)、[A3 验收测试](../../tests/Avls.Life.Core.Tests/CognitionModuleTests.cs)。Kernel 零改动，无任何模型 SDK 或网络依赖。

| 预期 | 验证结果 |
|---|---|
| A01 / A02 / A03 看剧与回复 | 短回复经认知原子转交并登记 `AutoResume`，完成后恢复原 `drama` `OperationId` 且无重复创建；长聊天结束后认知回合收口，前景保持 `long_chat` 不自动恢复看剧；可经认知显式 `AbandonActivity` 放弃暂停看剧。 |
| T05 / T06 原子前景转交 | 入队不造观察、不暂停工作、同版去重；领取暂停 `code` 并由临时认知 `Operation` 独占前景；`Cognition -> BrowsePhone` 在单次 revision 递增内完成，期间零 `life.activity.resumed` 事实、零双前景；下班（`WorkShift` 到期）后自动恢复被拒。 |
| A16 延迟撤回与有界重规划 | 认知等待期间世界时钟推进 20 秒、独立播放器照常累计、消息撤回；迟到回复动作拒绝执行（`ActionRejected / stimulus_no_longer_active`），认知资源原子释放，业务 `unread=true` 与未确认观察保持不变；`MaxReplansPerSession=1` 严格封顶。 |
| A17 异常与租约超时 | 脚本执行器抛异常及 K3 `LeaseTimeout` 到期均释放物理槽（`RetainsSlot == false`）与认知前景资源，不伪造 `Acknowledged` 或已读，不无条件恢复 `code` 或无关历史暂停的 `paused_book`。 |
| T08 / T10 剧烈腹痛与请假 | `Severe` 腹痛刺激本身不自动 `Cancel` 工作；自主决策清晰分离为继续工作（登记忽略反馈）、暂休（原子转交保留 `code` 进度）、请假（两种分支：`WorkShift` 结算结束，`code` 保持暂停或显式取消，独立播放器继续，独立工作目标 `ship-m1` 保持 `Active` 且保留进度备注）。 |
| T11 排队期刺激消失 | 刺激在领取前撤回时取消请求（`CancelledStale`），释放 K3 租约，`ReadHistory` 保持为空（零伪造观察），工作未暂停；多原因合并仅交付仍有效的刺激；主观封帧不泄漏未注意并发刺激。 |
| T14 失能与迟到结果 | `ApplyIncapacity` 不等待在途执行器，立即失败 `code` 与认知 `Operation`、释放全部前景资源、作废排队与活跃回合，保持独立播放器运行；失能期拒绝新入队；执行器无视取消提交迟到结果返回 `ResultRejected` 且快照逐引用不变。 |
| T02 显式 Pending 等待 | `StartPending` 创建 `Created / Pending` 且零资源占用；前景空闲后可激活；离开要求地点、TTL 到期以及与 `Context.Due` 完全重合的同步边界均干净取消，与 K2 `OperationLedger` 自动到期无状态漂移。 |

严格重建 `dotnet build Avls.sln -t:Rebuild -warnaserror`（0 警告、0 错误）与全量测试 `dotnet test Avls.sln --no-build` 实测 **162 项通过**（Runtime 62 / Life Core 66 / Legacy 34），0 失败/跳过。
