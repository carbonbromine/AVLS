# K2：通用 Operation 与资源账本

基线 `main @ 9b97031`；[D3 冻结约束](m1_v2_contract.md#d3operation-与-resourcek2-开工门禁)。K2 不定义注意力、前景、人格、感知、默认任务、自动抢占、领域结算或恢复策略。

## 接口与事务边界（开工冻结）

- `OperationId` = (Owner, Key)，与领域 ActivityId 分离；`ResourceId` = (Owner, Scope, Key)，必须预注册；不可变值可查询而非能力凭证。`RuntimeTransaction.ApplyPlan(OperationPlan)` 校验一份完整计划；`RuntimeSnapshot` 提供真实已提交任务、容量及持有量。
- 计划原子包含注册、改容量、创建、生命周期转换、有效进度增量、分配变化。把合法草稿挂到原有 RuntimeDraft，时间、领域 JSON、Operation、资源和事实只发布一次。非法计划返回原因与涉及的 ID，并拒绝该边界：即使处理器误报 true，已经暂存的领域状态和事实也不能漏提交。计划者先读取快照拟定完整计划；冲突时以新命令 ID 重新规划，不在一个事务中盲试已拒绝计划。
- 宿主可显式向某协调者授予对某 Owner 已创建任务或已注册资源的重分配权限；默认只有拥有者能变更。普通模块只能用自身命名空间注册资源/创建任务；计划需要同时获任务与资源的相应权限。授权不允许跨命名空间改写领域状态；终结释放账本占用无需再逐资源授权。
- 资源占用和容量用非负 long 刻度，注册时声明类型、单位和每单位刻度。独占 0/1，离散每单位一刻度，连续单位可量化；申请/降容必须传匹配单位。最终状态逐项从剩余额度扣减，避免累加溢出。负值、未知资源、Pending/终态持有、超配全拒绝。
- 开始默认为 Running，只有提供带理由、重评键和有效期的等待说明才接受 Pending；Pending 不能拥有资源，不自动争取启动。Activate 只在未到期时执行。Advance 也切分在 Pending 截止点；到期默认 Cancelled（技术原因 wait_expired），保留原 ID 不复活，并在同边界到期回调前可从草稿观察到。
- 暂停仅 Running 且可暂停；每项既有分配逐项明确保留原量或缩减/释放，已暂停时不可新增或增加分配。恢复仅 Paused，重新走最终资源合法性验证。不定义哪些资源应保留；领域计划决定。Complete 仅 Running，必须由获权处理器明确确认，若登记数值完成目标还须达标；Cancel/Fault 只能用于非终态，记录原因。所有终态自动释放资源，禁止同 ID 重建或恢复。
- 快照记录 StartedAt、EndedAt、逻辑 ActiveDuration、最后变更 revision、逻辑时刻、原因和命令 ID；自启动的自然时长可从同一已提交时间推导。ActiveDuration 只按 t0 Running 的逻辑区间积算；工作量是可选的定单位非负增量，不能由 elapsed 推导。进度只允许给本计划开始前即 Running 的任务；先累计再完成/暂停，可正确保存边界产出。

## 预期验收

验收使用抽象设备和资源，不引入人体政策：多资源冲突无半占用；未授权跨 Owner 变化不生效；过期/重复/终态行为、暂停保留/释放、复用原 ID 的恢复；合法降容需联合释放（包含最大 long 溢出反例）；领域 JSON、任务、资源、事实在错误、取消及非法计划下整批回滚。K07–K10/K14、K04 的任务资源联合部分。

## 实现与复验

[标识与授权](../../src/Avls.Kernel/Operations/RuntimeIdentifiers.cs) · [任务生命周期](../../src/Avls.Kernel/Operations/OperationModel.cs) · [计划和容量契约](../../src/Avls.Kernel/Operations/OperationPlan.cs) · [最终态验证](../../src/Avls.Kernel/Operations/OperationLedger.cs) · [事务入口](../../src/Avls.Kernel/Hosting/RuntimeTransaction.Operations.cs)。账本没有单独提交入口；协调器读同一快照、写同一草稿。运行时快照可 FindOperation、FindResource、GetAllocations 和 GetWallDuration。所有拒绝计划通过命令返回 Rejected（code 为 plan_ + 裁决名），不增加版本，也不入幂等成功窗口。

| 设计点 | 非人生设备的实测覆盖 |
|---|---|
| K07 多资源申请、原任务不自动结束 | 独占和共享同时申请，冲突导致新任务未创建、无半占用；恢复争用保持原任务暂停，另一任务仍运行，显式交接计划才同时换位。 |
| K08 合法降容 | 从最大 long 降到 4，只改容量失败；联合改分配 1 + 3 成功；最大 long 再申请 1 不发生溢出绕过；负数、错误单位、独占容量 2 失败。 |
| K09 生命周期与有效时间 | Pending 不执行/不持有，到期切时间边界后终态；激活后才计时。暂停保留一项、释放一项；暂停期不能加量/加进度；Resume 用原 ID；正常完成、故障与取消分开，终态释放且不可复用。进度区分单位、时长，额外测试整数溢出。 |
| K10、K12 版本与身份 | 沿用 K1 过期全局版本/幂等门禁；未显式授权不能跨所有者改单，授权者也不能替别人创建任务或写领域状态。 |
| K04、K14 | 设备场景实际并行/暂停/恢复；有效计划之后异常或取消，状态、任务、资源及通知全回滚；故意忽略非法计划回执也不能漏提交。 |

复现：[OperationLedgerTests.cs](../../tests/Avls.Runtime.Tests/OperationLedgerTests.cs)。实测 dotnet build Avls.sln -t:Rebuild -warnaserror 与 dotnet test Avls.sln --no-build 均退出 0、0 警告/错误；全量 113 项通过（Runtime 52 / Life Core 27 / Legacy 34），无失败或跳过。按 K2 验收范围，未引入任何 Life Core 项目引用或人类资源默认值。

## 范围限制

- 进度是单个可选累加度量；计时与外部完成由领域或可信模块明确安排。暂停后继续持有的其他模块的资源仍需要双方管理权或明确协调者；终结的自动归还无需双方再授权。按完整最终态验证，不在内核中试探调度策略。
- 任务终态保留记录和标识以防复活；M1 不做跨进程恢复、审计历史逐出或资源删除。A1 管理 ActivityId → OperationId 关联、需求和焦点；K3 另做异步租约，不能持写队列跨 I/O。
