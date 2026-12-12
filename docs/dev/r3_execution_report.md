> **历史基线，已由 [Kernel R4 与 Framework V1](../architecture/kernel_r4_architecture.md) 替代。** 旧存储、泛型句柄、默认读权、结构化执行链、项目依赖及示例只对应当时的源码。当前接口见 [迁移指南](../dev/r4_migration.md)。

# AVLS Kernel R3 完整研发与验收执行报告

- **报告日期**：2026-12-07
- **目标分支**：`kernel_r3_design`
- **基线提交 SHA**：`4b3001db238c1b9d37d6102fbef7b2a3ce7927d0` *(当前工作区为待提交的 R3 完整交付树)*
- **运行环境**：`Microsoft Windows 10.0.22631`，`.NET SDK 9.0.311`（由根 `global.json` 锁定 `9.0.100` / `latestFeature`），`.NET 9.0.13` 运行时，16 核 CPU，`ServerGC=False`
- **远程 CI 说明**：`.github/workflows/build-and-test.yml` 已按 R3 更新，但在本地交付阶段远程 GitHub Actions **未运行（`NOT RUN`）**；全部规范 CI 校验步骤均已在本地完整执行通过。

---

## 1. 基线核验与环境固定（P0）

在改动任何生产源码前，对基线 `4b3001db238c1b9d37d6102fbef7b2a3ce7927d0` 执行了完整实测：

- **分支与工作区**：`kernel_r3_design`，基线工作区干净（`nothing to commit, working tree clean`）。
- **已安装 SDK**：`8.0.413`、`9.0.311`；创建仓库根目录 `global.json`（`"version": "9.0.100", "rollForward": "latestFeature"`）锁定 `.NET 9` SDK。
- **基线构建与测试**（R2 删除前基线）：`dotnet restore Avls.sln`、`dotnet build Avls.sln -c Release --no-restore -warnaserror`（0 warnings / 0 errors）、`dotnet test Avls.sln -c Release --no-build --no-restore`（364/364 通过）。
- **R3 全局编译约束**（`Directory.Build.props`）：`net9.0`、`LangVersion=latest`、`ImplicitUsings=enable`、`Nullable=enable`、`TreatWarningsAsErrors=true`、`GenerateDocumentationFile=true`。

---

## 2. 架构边界与 R2 淘汰/复用清单

### 2.1 R3 两层六职责与依赖边界

`Avls.Kernel` 保持**单一生产程序集**（零 `ProjectReference`、零 `PackageReference`，仅依赖 .NET BCL）和**彻底语义失明**：

- **K0（`Foundation`）**：`Primitives`（11 文件）→ `State`（6 文件）→ `Transactions`（8 文件）
- **K1（`Runtime`）**：`Dispatch`（4 文件）→ `Scheduling`（3 文件）→ `Execution`（7 文件，含 `BoundedKernelHost`）
- **零侵入边界自检**：
  - `Avls.Kernel` 内零可变静态字段（反射测试验证）。
  - 源码剥离注释/字符串静态扫描及编译程序集 IL/反射分析确认：无业务插件、`Health`/`Work`/`Sports`/`Attention`/`Behavior`/`Cognition`/`Activity`/`Resources`/`LLM` 领域类型；无通用 `EventBus`、无全局 Tick/脉冲广播、无墙钟（`DateTime.Now`/`DateTimeOffset.Now`/`TimeProvider`）、无随机/I/O/网络依赖；无从现有开源项目复制核心逻辑或引入第三方核心库。

### 2.2 旧 R2 / L0–L3 删除与复用清单（Git 历史完整保留）

| 组件 / 目录 | 处置方式 | R3 演进与依据 |
|---|---|---|
| `src/Avls.Kernel/Primitives/*`（5 个 `.cs`） | **复用并迁移** | 迁入 `Foundation/Primitives/`，保留 `checked` 算术与 ASCII 文法，追加 `[JsonConstructor]` 以支持 `JsonValueCodec<T>` 往返不归零；删除旧 `Primitives/README.md` 与目录 |
| `ValueIsolation` / `StateStore` / `StateSnapshot` | **精简与重构** | 迁入 `Foundation/State/`；改用单一 `OwnerId` 写权与可选 `AllowedReaders`；修复 R2 缺口，使状态槽位、入参 `TArgs` 与返回值 `TResult` 均受双向隔离保护 |
| `PendingWorkIndex` / `CommitHistoryBuffer` | **简化与修复** | 迁入 `Foundation/Transactions/` 与 `Runtime/Execution/`；移除 `Microstep` 排序维与 `OrderedBlocked` 双队列；`TryRemove` 物理清除无墓碑；`HasGap` 显式检测历史缺口 |
| `src/Avls.Kernel/Messaging/*`（含 R06 `StateChangeRule`） | **永久删除** | 属于 DEFER 列表；R3 统一为显式 `Dispatch.Invoke` / `Schedule` 与纯计划（ADR-D06） |
| `ParticipantId`、`TryInvokeCandidate` 嵌套候选、`FixedSamplingGrid` | **永久删除** | 合并为唯一 `OwnerId`（D01）；取消局部嵌套回退与固定采样网格，改为单草稿同步 `Invoke`、全量预测与正区间演化（D03、D04、D06） |
| 多写者 `IngressCoordinator` | **永久删除并替换** | 替换为单逻辑驱动者 `KernelRuntime` + 内核外物理有界链表宿主 `BoundedKernelHost`（D02） |
| `samples/Avls.Kernel.DeviceDemo/`、`tests/` R2 测试、旧 L0–L3 文档与 `docs/history/` | **工作区删除** | 替换为 R3 两个独立参考样例、86 项 R3 测试用例、R3 架构/ADR 文档与六份八要素模块手册 |

---

## 3. 规范构建、测试、样例与依赖实测摘要

| 检查项 | 实际执行命令 | 退出码 | 实测结果摘要 |
|---|---|---|---|
| SDK 版本锁定 | `dotnet --version` | `0` | `9.0.311`（受 `global.json` 约束） |
| 方案还原 | `dotnet restore Avls.sln` | `0` | 全部 4 个项目还原成功 |
| Release 零警告构建 | `dotnet build Avls.sln -c Release --no-restore -warnaserror` | `0` | `0 个警告`、`0 个错误`（`0.94s`） |
| 全量测试集 | `dotnet test Avls.sln -c Release --no-build --no-restore --logger "console;verbosity=normal"` | `0` | `测试总数: 86`，`通过数: 86`，`失败数: 0`（`0.6472s`，含 `CloseAsync_ConcurrentWithCancellationToken_ShouldNeverDeadlockAcrossAutoAndManualDrive(autoDrive: False/True)`） |
| 非人生设备参考样例 | `dotnet run --project samples/Avls.DeviceSimulation/Avls.DeviceSimulation.csproj -c Release --no-build --no-restore` | `0` | `[Avls.DeviceSimulation] Stop=Completed, Now=09:00:00, Rev=9, Commits=7, Temp=75.0C, Mode=Processing, Power=800/1000W, Processed=388.8, Maint=1, Wear=388.8 (Alerts=1)` |
| 最小 LC 原型参考样例 | `dotnet run --project samples/Avls.LifeCorePrototype/Avls.LifeCorePrototype.csproj -c Release --no-build --no-restore` | `0` | `[Avls.LifeCorePrototype] Stop=Completed, Now=10:00:00, Health=20.0, EffCap=40, WorkProgress=50.0, WorkMode=Paused, CogRequests=1, Fallbacks=1` / `[Sports Plugin] Status=Committed, EffCap=25` |
| 内核零引用检查 | `dotnet msbuild src/Avls.Kernel/Avls.Kernel.csproj -nologo -p:Configuration=Release -getItem:ProjectReference -getItem:PackageReference` | `0` | `"ProjectReference": []`，`"PackageReference": []` |
| 设备样例隔离检查 | `dotnet msbuild samples/Avls.DeviceSimulation/Avls.DeviceSimulation.csproj -nologo -p:Configuration=Release -getItem:ProjectReference -getItem:PackageReference` | `0` | 仅引用 `..\..\src\Avls.Kernel\Avls.Kernel.csproj`，`"PackageReference": []` |
| 远程 GitHub Actions CI | `.github/workflows/build-and-test.yml` | — | **NOT RUN**（本地不推远端，未触发远程 Runner） |

---

## 4. 功能与纵向验收矩阵（F01–F24 / L01–L07）

| 编号 | 输入场景摘要 | 期望状态 / `Now` / `Revision` / `PendingWork` | 实际观察结果 | 关联测试类与方法 | 覆盖生产路径 | 状态 |
|---|---|---|---|---|---|---|
| **F01** | 同 `RuntimeId` 跨实例 `StateKey`/`TransactionHandle`/`WorkId` | 拒绝且投毒；`Now` 不变，`Rev=0`，零状态变更 | 抛出 `ArgumentException` 并投毒，`NewRoot == rootA`，`keyA == 10` | `TransactionSessionTests.F01_CrossRuntimeIdentitiesWithIdenticalNames_ShouldPoisonAndMutateZeroState` | `RuntimeScopeToken`, `StateRegistry`, `TransactionRegistry`, `DispatchExtensions` | **PASS** |
| **F02** | 多 Owner 经 `Invoke` 联合写入 | `Committed`，单根 `Rev=1`，恢复调用帧 `CallDepth=1` | `Committed`，`Rev=1`，`keyA=65`，`keyB=50`，帧栈完整恢复 | `TransactionSessionTests.F02_MultiOwnerInvokeJointWrite_ShouldCommitAtomicallyAndRestoreCallerFrame` | `TransactionSession.ExecuteInFrame`, `TransactionDefinition.InvokeInSession`, `CommitRoot` | **PASS** |
| **F03** | 越权写、未授权读、逃逸上下文、跨线程访问（均被 catch） | 每次违规均投毒；`Faulted`，`BeforeRoot` 未改动 | 全部违例均置 `IsPoisoned=true` 且保持 `BeforeRoot` | `TransactionSessionTests.F03_UnauthorizedWriteEscapedContextAndCrossThread_ShouldPoisonEvenWhenCaught` | `TransactionContext.ValidateActiveFrameAndThread`, `StateStore`, `TransactionSession.Poison` | **PASS** |
| **F04** | 可变初值/写入/入参/返回值/旧快照 + 含可变引用值类型 | 未编码 `MutableRefStruct` 拒收；全部边界隔离 | `InvalidOperationException` 拒收；外部/内部篡改零渗透 | `TransactionSessionTests.F04_MutableStateArgReturnAndSnapshot_ShouldBeIsolatedAndMutableRefStructRejected` (+ `StateIsolationTests`) | `DirectValueSafety`, `ValueSlotIsolation<T>`, `JsonValueCodec<T>`, `StateSnapshot` | **PASS** |
| **F05** | 被调方写入并调度未来工作，返回值编码/解码抛异常被 caller catch | 投毒并整根回滚（含已暂存调度与 `OrderSequence`） | `Encode` 与 `Decode` 异常均触发整根回滚，`PendingWork=0` | `TransactionSessionTests.F05_CalleeMutatesAndSchedules_ResultCodecThrowsCaughtByCaller_ShouldRollbackAll` | `TransactionDefinition.InvokeInSession`, `StageSchedule`, `FinalizeRoot` | **PASS** |
| **F06** | 写入负余额 + 取消旧工作 + 安排新工作，最终约束失败 | 全量回滚，`BeforeRoot` 完整不变 | `Faulted`，`NewRoot == root0`，所有写入/取消/安排还原 | `TransactionSessionTests.F06_FinalConstraintFailure_ShouldRollbackWritesSchedulesAndCancels` | `TransactionSession.FinalizeRoot`, `TransactionDraft`, `FinalConstraintEntry` | **PASS** |
| **F07** | 中间态非法（`40+50!=100`），经 `Invoke` 修复后满足最终约束 | 不提前拒绝中间态；最终约束通过并提交 | `Committed`，`A=40, B=60`，`WrittenKeys` 含 `A` 与 `B` | `TransactionSessionTests.F07_TemporaryInvalidIntermediateStateRepairedViaInvoke_ShouldPassConstraintAndCommit` | `TransactionSession`, `TransactionValidationView` | **PASS** |
| **F08** | 回滚事务中分配过的 `WorkId` 用于后续 `Cancel` | 永不复用；`Cancel` 返回 `false` 且不投毒、不误删 | `IssuanceSerial` 单调不复用；`Cancel` 返回 `false` | `TransactionSessionTests.F08_WorkIdFromRolledBackTransaction_ShouldNeverReuseAndCancelReturnsFalseCleanly` | `WorkId`, `TransactionContext.Cancel`, `PendingWorkIndex` | **PASS** |
| **F09** | 同一 `TransactionHandle` 带不同参数执行/安排 3 次并取消 1 次 | 定义稳定；各实例独立；取消不注销定义或兄弟项 | `w2` 被移除，`w1`/`w3` 与第 4 次复用合计 `80` | `DispatchTests.F09_SingleHandleMultipleInstances_CancelOnePreservesDefinitionAndSiblings` | `TransactionHandle`, `TransactionRegistry`, `DispatchExtensions` | **PASS** |
| **F10** | 空闲 `Execute`、同刻 `Schedule(Now)` 与宿主并发 `Execute` | 不推进时间；FIFO 顺序不抢占；接纳/结算版本分离 | 精确轨迹 `["idle","sched1","sched2","exec"]`，`SettlementRev > AdmissionRev` | `RuntimeExecutionTests.F10_IdleAndBusyExecuteWithSameInstantSchedule_ShouldPreserveFifoAndIsolateReturnValue`, `HostFairnessAndConcurrencyTests.F10_BusyHostExecute_ShouldRespectFifoAndIsolateResult` | `KernelRuntime.Execute`, `StepExecutor.ExecuteDueWork`, `BoundedKernelHost` | **PASS** |
| **F11** | `09:00 -> 09:10`，预测 `09:01`、安排 `09:02` | 3 个正区间 `[09:00,09:01)`, `[09:01,09:02)`, `[09:02,09:10)` | `StepsExecuted=4`，`Commits=4`，`integral=100` | `RuntimeExecutionTests.F11_PredictionAndScheduleInsideAdvanceWindow_ShouldVisitExactThreePositiveIntervals` | `BoundaryPlanner.SelectNextBoundary`, `StepExecutor.ExecuteTimeBoundary` | **PASS** |
| **F12** | 预测 `09:30` 被 `09:10` 安排及 `09:20` `Execute` 失效 | 基于最新根重预测为 `09:15`，旧 `09:30` 永不触发 | `firedBoundaryTag=15` 于 `09:15`，推进至 `09:40` 无误触发 | `RuntimeExecutionTests.F12_StalePredictionInvalidatedByScheduleAndExecute_ShouldRepredictAndNeverFireOldBoundary` (+ `BoundaryPlannerTests`) | `BoundaryPlanner.SelectNextBoundary` | **PASS** |
| **F13** | 同刻两预测 + 边界协调 + 同刻安排 + 派生同刻工作 | `evolver -> pred1 -> pred2 -> coordinator -> scheduled -> derived` | 7 步轨迹与预期完全一致 | `RuntimeExecutionTests.F13_CoincidentPredictionsScheduledAndDerivedWork_ShouldExecuteInExactSixPhaseOrder` | `StepExecutor`, `BoundaryPlanner`, `PendingWorkIndex` | **PASS** |
| **F14** | 合法早候选后跟随非法候选（`<=Now`、`>horizon`、跨实例、错 `TArgs`、空、异常等 10 类） | 绝不提前短路掩盖；返回 `Faulted`，`Now` 不变 | 全部 10 种情况均返回 `BoundarySelectionKind.Faulted` | `BoundaryPlannerTests.F14_InvalidCandidates_EarlierValidCandidateMustNeverMaskLaterInvalidCandidate` | `BoundaryPlanner.ValidateCandidate`, `TransactionRegistry.TryValidateAndFreezePredictionArgs` | **PASS** |
| **F15** | 无预测演化、零时长操作、分段线性等价性（`0->10` vs `0->3->7->10`） | 零时长 `0` 次演化；直接推进与分段推进终值一致 | `zEvoCalls=0`；`valDirect=50 == valSplit=50` | `RuntimeExecutionTests.F15_ZeroLengthOperationsAndLinearPiecewiseEquivalence_ShouldHold` | `StepExecutor.ExecuteStep`, `LogicalInterval` | **PASS** |
| **F16** | `09:01` 边界失败，`09:02` 有安排，目标 `09:10`；恢复与关闭 | 停于 `09:00` 且 `Faulted`；`TryClearFault` 恢复；关闭后不可复活 | `EndNow=09:00`，`schedRan=false`；修复后达 `09:10`；关停返回 `false` | `RuntimeExecutionTests.F16_BoundaryFailureAt0901_ShouldFaultAt0900NeverSkipAndSupportClearFaultUntilClosed` | `KernelRuntime.StepWithoutDriverGuard`, `TryClearFault`, `Close` | **PASS** |
| **F17** | 同刻递归 `Schedule(Now)`（上限 3）、跨 `AdvanceTo`、`GrantExtra(2)`、`MaxInvokeDepth=2` | 达上限返回 `BudgetExhausted` 并跨调用保持；深层 `Invoke` 故障 | 精确停在 `3`，再推进仍 `BudgetExhausted`，授权后跑完 `5` | `RuntimeExecutionTests.F17_SameInstantWorkBudgetAndInvokeDepth_ShouldEnforceLimitsAndPreserveAcrossAdvances` | `StepExecutor.ExecuteDueWork`, `GrantExtraSameInstantWork`, `TransactionSession` | **PASS** |
| **F18** | `Consumable` vs `MustSucceed` 拒绝、投毒覆盖拒绝、`Cancel`、前置优先级 | `Consumable` 提交消费结算根；`MustSucceed` 保留原根与工作 | `DispatchTests` 与 `RuntimeExecutionTests` 全部断言通过 | `RuntimeExecutionTests.F18_RejectionSettlementCancelAndPreconditionPrecedence_ShouldHold`, `DispatchTests.RejectionPoliciesAndPoisonPrecedence...` | `TransactionSession.FinalizeRoot`, `KernelRuntime` | **PASS** |
| **F19** | 宿主公平切片（`2` 接纳/`2` 步）、`MaxPendingWork` 满额 + `Cancel`、步中 `CloseAsync` 及并发取消竞争 | 双向公平推进无队头阻塞；`CloseAsync` 不死锁且完成在途等待者为 `Closed` | 并发重复测试与 `CloseAsync_ConcurrentWithCancellationToken...` (`autoDrive=true/false`) 全绿 | `HostFairnessAndConcurrencyTests.F19_*`, `HostFairnessAndConcurrencyTests.CloseAsync_ConcurrentWithCancellationToken_ShouldNeverDeadlockAcrossAutoAndManualDrive` | `BoundedKernelHost.RunSingleSliceUnderGate`, `CloseAsync`, `CloseCoreAsync` | **PASS** |
| **F20** | 阻塞驱动线程下执行 `200 x 60 = 12,000` 次提交/取消（队列上限 `64`） | `PendingIngressCount <= 64` 恒成立，取消后归零，解阻后正常提交 | `totalCancelled=12,000`，`PendingIngressCount=0`，后续 `Execute=777` | `HostFairnessAndConcurrencyTests.F20_BlockedDriver10000SubmitCancelCycles_ShouldNeverExceedQueueCapacityOrLeakNodes` | `BoundedKernelHost.CancelQueuedRequest`, `LinkedList` O(1) 物理清除 | **PASS** |
| **F21** | `AdvanceToAsync` 期间交错 6 类提交来源 + `CommitHistoryCapacity=3` | `AdvanceReceipt.Commits` 版本连续无缺口；历史缓冲溢出置 `HasGap=true` | 覆盖全部 6 类 `CommitSource` 连续版本；`ReadCommitHistory(1)` 报 `HasGap=true` | `ReceiptContinuityAndFaultTests.F21_InterleavedHostAdvanceToAsync_ShouldPreserveContiguousCommitsAndReportHistoryGaps` | `BoundedKernelHost.ActiveAdvanceRequest`, `CommitHistoryBuffer.ReadFrom` | **PASS** |
| **F22** | 两个独立运行实例采用完全相同配置与输入驱动序列 | 所有状态、`Now`、`Revision`、`PendingWork` 与提交记录完全一致 | 两实例轨迹逐字段相等 | `RuntimeExecutionTests.F22_TwoIndependentRuntimesWithIdenticalInputs_ShouldProduceIdenticalTrajectory` | `KernelRuntime` 确定性全链路 | **PASS** |
| **F23** | `Revision`/`OrderSequence`/`WorkId`/`SameInstantWorkCount` 极值溢出与关闭后写入 | 明确失败或拒绝，绝不整数回绕或污染旧根 | 均安全拒绝或置 `Faulted`/`Closed` | `TransactionSessionTests.F23_*`, `RuntimeExecutionTests.F23AndF24_*` | `TransactionSession`, `KernelRuntime`, `CommitHistoryBuffer` | **PASS** |
| **F24** | 只读视图无写方法、越权读取、视图逃逸与捕获异常 | 零写入口；越权或视图失效即使被 catch 也投毒/故障 | 反射验证与捕获逃逸测试全通过 | `TransactionSessionTests.F24_*`, `BoundaryPlannerTests.F24_*` | `ScopedReadOnlyStateView`, `TransactionValidationView`, `BoundaryPlanner` | **PASS** |
| **L01** | `09:00` 健康 80、容量 100、工作 80 -> `10:00`；外部 `Execute` 相同重伤 | `09:50` 停靠（工作进度 50 无倒算）、`-60` 容量、Work 暂停、认知记录与兜底 | 自主与外部注入路径一致：`WorkProgress=50.0`, `EffCap=40`, `Work=Paused`, `TimedOutFallback` | `LifeCoreAcceptanceTests.L01_PredictedAndExternalInjury_ShouldUseSameLcContractWithoutBackCalculation` | `LifeCorePrototype`, `KernelRuntime`, `StepExecutor` | **PASS** |
| **L02** | 通过 `LifeCorePluginInstaller` 挂载 `Sports`（`-15`）并叠加重伤（`-60`） | 不改内核、`Health`、`Work`、`Attention` 分支；双影响合并为 `25` | `CapacityEffects` 保留双来源键，`EffCap=25`，`Sports=Active(25)`，`Work=Paused` | `LifeCoreAcceptanceTests.L02_AddSportsPluginAndMergeDualCapacityEffects_ShouldNotModifyCoreBranches` | `LifeCorePluginInstaller`, `LifeCorePublicContracts`, `KernelRuntimeBuilder` | **PASS** |
| **L03** | 资源不足、资源充足+严重刺激、`CognitiveCap=0`+严重刺激 | 合法降级计划、刺激独立触发认知请求、零认知容量确定性兜底 | 三分支全部匹配，无资源冲突下认知请求仍产生，`IncapableFallbackCount=1` | `LifeCoreAcceptanceTests.L03_ShortagePlanSufficientResourceSevereStimulusAndZeroCognitiveCapacity_ShouldBehaveDeterministically` | `LifeCorePrototype`, `TransactionSession`, `KernelRuntime` | **PASS** |
| **L04** | 并行 `Work(80)` + `Music(20, target=10)`，降额、完成、显式 `Pause`/`Resume` | `Music` 降级并在 `09:15` 完成；显式暂停保持暂停；显式恢复重新分配 | 全部模式/分配/进度一致；内核零 `Activity` 类型 | `LifeCoreAcceptanceTests.L04_ParallelWorkAndMusicLifecycle_ShouldStayConsistentAndKernelHasZeroActivityTypes` | `LifeCorePrototype`, `BoundaryPlanner`, `KernelRuntime` | **PASS** |
| **L05** | 宿主外模拟异步 LLM：正常响应 + 重复键 + 超时回包 + 过时代次 | 异步期世界正常推进；重复幂等；超时 `request-expired`；过时代次 `stale-generation` | 全部四类响应语义一致；内核零 LLM SDK | `LifeCoreAcceptanceTests.L05_SimulatedExternalAsyncLlm_ShouldNotBlockWorldAndHandleIdempotencyTimeoutAndStaleGeneration` | `BoundedKernelHost`, `JsonValueCodec<T>`, `[JsonConstructor]`, `Consumable` | **PASS** |
| **L06** | `Avls.DeviceSimulation`（关闭/开启磨损扩展）+ 程序集依赖扫描 | 过热降额 `300W`、诊断 `Consumable` 拒绝、维护恢复、磨损降额 `500W`；仅引用 `Avls.Kernel` | 所有设备节点精确匹配；`.csproj` 与反射确认零 LC/业务依赖 | `DeviceSimulationAcceptanceTests.L06_*` (3 项测试) | `Avls.DeviceSimulation`, `KernelRuntime`, `BoundedKernelHost` | **PASS** |
| **L07** | 7 天多尺度（秒/分/时/天）+ `N=1, 64, 256, 1024, 4096`（约 20% 取消 + 回滚干扰） | 7 天顺利完成；工作表快照与出队顺序 100% 匹配独立排序 oracle | 全规模 100% 吻合独立 `(DueAt, OrderSequence)` oracle | `MultiScaleAndOracleTests.L07_*` (6 项测试) | `PendingWorkIndex`, `StepExecutor`, `BoundaryPlanner`, `KernelRuntime` | **PASS** |

---

## 5. L07 多尺度性能实测与诚实瓶颈分析

测试环境：`Microsoft Windows 10.0.22631`，`.NET 9.0.13`，16 核，`ServerGC=False`（未预设绝对吞吐目标，仅如实测量）：

- **7 天连续多尺度模拟（`L07_SevenDayMultiScaleSimulation_ShouldCompleteDeterministicallyAndReportMetrics`）**：
  - 总步数 `Steps = 848`，提交数 `Commits = 848`，最终版本 `FinalRev = 1254`，区间演化调用 `EvoCalls = 442`，全量预测调用 `PredCalls = 442`，预测触发 `PredTriggers = 62`，耗时 `9.16 ms`，托管分配 `2,268,488 B`。
- **混合待处理工作规模与独立排序 Oracle 一致性（`L07_MixedPendingWorkScale_ShouldMatchIndependentSortingOracle`）**：

| 规模 `N` | 保留工作数 | 取消数 | 入队耗时 (ms) | 入队分配 (B) | 出队总步数 | 排空耗时 (ms) | 排空分配 (B) | Oracle 一致性 |
|---|---|---|---|---|---|---|---|---|
| `1` | `1` | `0` | `0.15` | `9,352` | `3` | `0.01` | `4,736` | 100% 匹配 |
| `64` | `51` | `13` | `0.36` | `192,264` | `66` | `0.20` | `149,664` | 100% 匹配 |
| `256` | `205` | `51` | `26.91` | `833,688` | `260` | `3.90` | `648,312` | 100% 匹配 |
| `1024` | `819` | `205` | `5.78` | `3,656,568` | `1,054` | `6.55` | `2,805,480` | 100% 匹配 |
| `4096` | `3277` | `819` | `30.38` | `16,036,416` | `4,206` | `19.36` | `12,153,888` | 100% 匹配 |

- **真实瓶颈与限制说明**：
  1. **`ImmutableSortedDictionary` + `ImmutableDictionary` 双持久树节点分配**：每次 `Schedule`/`Cancel`/到期工作出队均执行两棵持久化平衡树 `O(log N)` 路径拷贝（在 `N=4096` 规模下入队分配约 16 MB、排空分配约 12.1 MB），这是以内存换不可变快照与 O(1) 草稿分叉的显式权衡。
  2. **`SnapshotDescriptors()` 全表投影复制**：每次调用 `GetPendingWorkSnapshot()` 会按序遍历 `_ordered` 并构造新的 `List<PendingWorkDescriptor>`；在高频巡检大队列场景应控制快照导出频率（注：内核内部单步调度使用 `TryPeekEarliest` 而非全表快照，宿主仅在需要检测同刻内部取消时按需读取）。
  3. **首版全量重算预测（D04）**：每轮正时间推进遍历所有已注册 `BoundaryPredictor`；当预测器数量显著增长时，可按实测瓶颈再评估是否引入增量失效机制。

---

## 6. 工程规范、中文注释与文档门禁总结（`StandardsAndXmlGateTests`）

- **手写源码中文横幅与禁忌扫描**：覆盖全部 **58** 个手写 `.cs` 文件（`src=40`、`tests=14`、`samples=4`），100% 以 `// ============`、`// 模块分层：`、`// 文件职责：` 开头；零 `Thread.Sleep`、零 `Task.Delay`、零 `#pragma warning disable`、`src/` 与 `samples/` 零无意义 `null!`。
- **生成 XML 中文文档全覆盖**：`Avls.Kernel.xml`（**534** 成员）、`Avls.DeviceSimulation.xml`（**44** 成员）、`Avls.LifeCorePrototype.xml`（**116** 成员），合计 **694** 个公共/受保护成员均具备完整中文 `<summary>` 及适用标签，零空标签或 `TODO` 占位。
- **八要素同步开发手册（No Dev-Doc, No Merge）**：全部 6 份模块手册（`primitives_dev_doc.md`、`state_dev_doc.md`、`transactions_dev_doc.md`、`dispatch_dev_doc.md`、`scheduling_dev_doc.md`、`execution_dev_doc.md`）均已与最终源码对齐并通过结构化检查。
