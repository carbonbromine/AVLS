# K4 / A4：AVLS M1 V2 完整集成验收报告

基线：`main` 分支从已提交的 K0/A0 逐包推进至 A3（`7ebc779`），本包补齐纯内核重放/非人生设备验收与全栈集成验收。严格重建 `dotnet build Avls.sln -t:Rebuild -warnaserror`（0 警告、0 错误）与全量测试 `dotnet test Avls.sln --no-build` 实测 **168 项通过**（`Avls.Runtime.Tests` 63 / `Avls.Life.Core.Tests` 71 / `Avls.Kernel.Tests` 34），0 失败、0 跳过；双端确定性重放测试连续 3 轮复跑均通过（`REPLAY_3X=OK`）。

新增验收测试：
- [RuntimeReplayAndDeviceAcceptanceTests.cs](../../tests/Avls.Runtime.Tests/RuntimeReplayAndDeviceAcceptanceTests.cs)（纯内核 K13 / K14 / A20，零 Life Core 引用）
- [IntegrationAcceptanceTests.cs](../../tests/Avls.Life.Core.Tests/IntegrationAcceptanceTests.cs)（全栈 A06–A07 / A18–A19 / T01 / T03–T05 / T07 / T12–T13 / §12.2 诊断）

## 依赖方向实测（`dotnet list <csproj> reference`）

| 项目 | 实际项目引用 | 裁决 |
|---|---|---|
| `src/Avls.Kernel` | 无（0 个项目引用） | 通过：零领域/Legacy/模型 SDK 依赖 |
| `src/Avls.Life.Core` | `../Avls.Kernel/Avls.Kernel.csproj` | 通过：严格单向引用 Kernel |
| `tests/Avls.Runtime.Tests` | `../../src/Avls.Kernel/Avls.Kernel.csproj` | 通过：空宿主与非人生设备独立运行 |
| `tests/Avls.Life.Core.Tests` | `../../src/Avls.Life.Core/Avls.Life.Core.csproj` | 通过：不引入 Legacy 或模型 SDK |
| `src/Avls.Legacy.M1` | `../Avls.Kernel/Avls.Kernel.csproj` | 过渡隔离：不被任何 V2 模块或测试引用 |
| `tests/Avls.Kernel.Tests` | `../../src/Avls.Legacy.M1/Avls.Legacy.M1.csproj` | 保留 34 项历史回归源码原样通过 |

## 遗留工程（`Avls.Legacy.M1`）处置决定

按 [D1](m1_v2_contract.md#d1依赖与迁移) 暂保留 `Avls.Legacy.M1` 与 `Avls.Kernel.Tests`（34/34 原样通过）作为只读历史对照，不向其投入新功能，也不发布兼容 SDK；待 M2 存储/恢复契约落地且确认无旧对照需求后在独立清理提交中移除。

## Kernel 验收矩阵（K01–K15）

| 编号 | 要求摘要 | 实测用例 | 状态 |
|---|---|---|---|
| K01 | 空宿主无 Life Core/模型 SDK 启动、推进、关闭 | `RuntimeCoordinatorTests.EmptyKernelHost_CanStartAdvanceAndClose_WithoutDomainOrModel` | 通过 |
| K02 | Kernel 零反向引用，抽象 API 无人体语义 | `DependencyBoundaryTests.KernelAssembly_ReferencesNoAvlsModuleLifeCoreOrModelSdk`、`KernelProject_DeclaresNoProjectOrPackageReferences` | 通过 |
| K03 | 边界与定时器稳定排序，迟到输入不改写过去 | `RuntimeBoundaryTests.Advance_SplitsAtDueTimes_UsesT0StateAndStableOrder`、`Timer_CancelAndReplaceAtSameBoundary_DoesNotConsumeReplacementEarly` | 通过 |
| K04 | 事务中途失败：状态/任务/资源/outbox 全回滚 | `RuntimeCommandTests.Command_FailureAfterMultipleWrites_RollsBackAllChanges`、`OperationLedgerTests.WholeBoundary_RollsBackLegallyStagedLedgerAfterLaterFailure` | 通过 |
| K05 | 缺失必需处理器拒绝；可选 veto 无监听放行 | `RuntimeCommandTests.Command_DistinguishesMissingHandlerFromAbsentOrDenyingVeto` | 通过 |
| K06 | 回调重入、嵌套提交及故障不死锁，队列有界 | `RuntimeCommandTests.Command_ReentrantSubmitDoesNotEnqueue_AndEscapedDraftCannotWrite`、`RuntimeBoundaryTests.Outbox_PublishesAfterSnapshot_ContainsFaultsAndBoundsObserverCommands` | 通过 |
| K07 | 多资源申请失败无半占用，原任务不终结 | `OperationLedgerTests.Plan_ConflictAfterSeveralStagedWrites_AbortsWholeBoundary` | 通过 |
| K08 | 降容与释放原子提交，无超额，非法方案拒绝 | `OperationLedgerTests.Ledger_RejectsOverflowAndIllegalShrink_AcceptsCombinedFinalState` | 通过 |
| K09 | Pending 不执行，Paused 保留进度，原 ID 恢复 | `OperationLedgerTests.Pending_WaitIsExplicit_DoesNotAllocate_ExpiresOrActivates`、`DevicePipeline_AgreesOnParallelPauseResumeAndSeparateDurations` | 通过 |
| K10 | 过期 revision 拒绝，并发无负数或超额 | `RuntimeCommandTests.Command_RejectsStaleRevisionAndConflictingId_ButReplaysExactSuccess`、`RuntimeCoordinatorTests.ConcurrentAdvanceToSameInstant_PublishesExactlyOneRevision` | 通过 |
| K11 | 异步超时/取消/迟到，逻辑钟继续，租约释放 | `RuntimeExecutionTests.RevokedLease_DropsLateOutput_ButContinuesCountingPhysicalSlot`、`Result_ValidatesAgainstLatestDomainState_NotLeasedSnapshot` | 通过 |
| K12 | 深层载荷不可变；来源身份宿主绑定 | `RuntimeCommandTests.Command_DerivesOwnerFromBoundClient_NotPayloadAndNotCommandName`、`Command_CoordinatesTimeAndPublishesImmutableVersionedState` | 通过 |
| K13 | 同输入/逻辑时间/配置/种子与记录外部结果可重放 | `RuntimeReplayAndDeviceAcceptanceTests.NonLifeDeviceReplay_WithTimersResourcesAndRecordedExecution_IsBitIdentical`、`RuntimeBoundaryTests.Advance_ReplaysSameTrace_IndependentOfIntervalRegistrationEnumeration` | 通过 |
| K14 | 非人生设备调度复用同一通用 API | `RuntimeReplayAndDeviceAcceptanceTests.NonLifeDeviceReplay_WithTimersResourcesAndRecordedExecution_IsBitIdentical`、`OperationLedgerTests.DeviceHandover_ResumeRevalidatesCapacityWithoutImplicitPreemption` | 通过 |
| K15 | 检查点恢复与幂等 outbox | 属 **M2 后续**（见 [契约](m1_v2_contract.md#顺序文件所有权与验收)），M1 不提前引入 SQLite/持久化 | M2 待办 |

## Life Core 验收矩阵（A01–A20）

| 编号 | 要求摘要 | 实测用例 | 状态 |
|---|---|---|---|
| A01 | 看剧→临时工作：保留原 ID/进度，可恢复或放弃 | `CognitionModuleTests.DramaInterruptions_CoverResumeOrAbandon_ShortReplyAutoResume_AndLongChat` | 通过 |
| A02 | 短回复后条件 AutoResume，不重复创建 | `CognitionModuleTests.DramaInterruptions_CoverResumeOrAbandon_ShortReplyAutoResume_AndLongChat`、`ActivityTransitionTests.CodingReplyAndResume_KeepOriginalOperationAndIndependentWorkingContext` | 通过 |
| A03 | 长聊天持续占前景，认知结束不恢复看剧 | `CognitionModuleTests.DramaInterruptions_CoverResumeOrAbandon_ShortReplyAutoResume_AndLongChat` | 通过 |
| A04 | 编程+背景音乐并行，背景不默认夺前景 | `ActivityModuleTests.ContextAndPlayback_DoNotFollowProgrammingLifecycle`、`ActivityTransitionTests.FiniteAllocation_UsesForegroundThenStableBackgroundOrderWithoutBackendPreemption` | 通过 |
| A05 | 冲突前景/资源不可同时满额占有 | `ActivityModuleTests.CompetingStart_CannotLeakActivityOrDisturbCurrentFocus`、`ActivityTransitionTests.Replace_IsAtomic_WhenOnlyNewBackgroundFallbackFits` | 通过 |
| A06 | 在岗摸鱼 10 分，在岗增 10 分，暂停编程产出增 0 | `IntegrationAcceptanceTests.EndToEndFatigueBreakRecoveryLoop_AndExplainableDiagnostics`、`CognitionModuleTests.CognitionToPhoneHandoff_IsAtomicWithZeroTransientResume_AndRespectsOffShift` | 通过 |
| A07 | 走神/恢复保留原上下文，可选降级恢复成本生效 | `IntegrationAcceptanceTests.EndToEndFatigueBreakRecoveryLoop_AndExplainableDiagnostics`、`ActivityTransitionTests.ApprovedDegrade_RunsBothWithoutCreditingNewRateBeforeBoundary` | 通过 |
| A08 | 未注意轻微疼痛消退不入观察或历史 | `PerceptionModuleTests.UnnoticedStimulus_LeavesNoObservation_WhileNoticedHistorySurvivesWithdrawal` | 通过 |
| A09 | 未读消息独立保留，屏障下降后重新仲裁 | `PerceptionModuleTests.NotificationAwareness_IsOrthogonalToIndependentUnreadState`、`AttentionModuleTests.DynamicBarrierDrop_TriggersUnreadNotification_WithHysteresisAndDwell` | 通过 |
| A10 | 稳定 ID 去重更新单条，旧版不复活撤销刺激 | `PerceptionModuleTests.StableIdDedup_AndMonotonicWatermark_PreventStaleResurrection` | 通过 |
| A11 | 降容与降级/暂停同事务提交，无超配 | `ActivityTransitionTests.CapacityDrop_DegradesThenPausesAtomically_AndIncreaseDoesNotAutoresume`、`CapacityDrop_RejectsWhenRequiredModeCannotPauseOrDegrade` | 通过 |
| A12 | Q 不变 B 下降跨界，迟滞与驻留/冷却防抖 | `AttentionModuleTests.DynamicBarrierDrop_TriggersUnreadNotification_WithHysteresisAndDwell` | 通过 |
| A13 | 空闲低紧迫高吸引获选，无固定 .65 死区 | `AttentionModuleTests.IdleLowUrgencyHighAttraction_WinsWithoutFixedPointSixFiveDeadzone` | 通过 |
| A14 | 困倦削弱外源响应，内源独立，硬约束不等待仲裁 | `AttentionModuleTests.SevereFatigue_DampsExternalResponsiveness_KeepsInternalSeparate_AndHardConstraintBypasses` | 通过 |
| A15 | 无外部事件内部机会触发，受间隔与预算约束 | `AttentionModuleTests.InternalOpportunity_TriggersWithoutExternalStimuli_UnderIntervalAndBudgetCaps` | 通过 |
| A16 | LLM 延迟+消息撤回，世界继续，过时动作拒绝 | `CognitionModuleTests.MessageWithdrawnDuringLatency_RejectsStaleAction_ReleasesResources_AndBoundsReplan` | 通过 |
| A17 | 认知异常/超时释放租约与资源，不伪造已读/恢复 | `CognitionModuleTests.CognitionFaultAndTimeout_ReleaseLeaseAndResources_WithoutFakeAckOrBlanketResume` | 通过 |
| A18 | 同 seed/输入/记录决策全栈逐字节可重放 | `IntegrationAcceptanceTests.DeterministicReplay_SameSeedAndInputs_ProducesIdenticalFullStackTrace` | 通过 |
| A19 | 7 天（168 小时）快进有界、零僵尸、零超配、零过期观察 | `IntegrationAcceptanceTests.SevenDayVirtualFastForward_RemainsStrictlyBoundedAndConservesResources` | 通过 |
| A20 | 空内核与非人生设备例不依赖 Life Core | `DependencyBoundaryTests.RuntimeTestsProject_ReferencesOnlyKernel`、`RuntimeReplayAndDeviceAcceptanceTests.NonLifeDeviceReplay_WithTimersResourcesAndRecordedExecution_IsBitIdentical` | 通过 |

## 状态转换专项验收矩阵（T01–T14）

| 编号 | 要求摘要 | 实测用例 | 状态 |
|---|---|---|---|
| T01 | 未破障内部动机无 Pending/Running 任务 | `AttentionModuleTests.EightyMinuteTestProfile_CrossesExactlyAtMinuteEighty_WithNoTaskSideEffects`、`IntegrationAcceptanceTests.EndToEndFatigueBreakRecoveryLoop_AndExplainableDiagnostics` | 通过 |
| T02 | 显式 Pending 零资源占位，前置失效/到期撤销 | `CognitionModuleTests.ExplicitPendingActivity_HoldsZeroResources_ActivatesOrCancelsOnInvalidation` | 通过 |
| T03 | 资源冲突 Reject，原任务与进度不变 | `IntegrationAcceptanceTests.CompetingRevisionAndFailedHandoff_LeaveZeroPartialMutationOrLedgerDrift`、`ActivityModuleTests.CompetingStart_CannotLeakActivityOrDisturbCurrentFocus` | 通过 |
| T04 | 破障后决定继续工作：无摸鱼任务，旧版去重抑制 | `AttentionModuleTests.Feedback_DismissedContinueAndSatisfied_StopSpamUntilGenuineReintensification`、`IntegrationAcceptanceTests.EndToEndFatigueBreakRecoveryLoop_AndExplainableDiagnostics` | 通过 |
| T05 | 认知→手机原子转交：零瞬时恢复、零双前景 | `CognitionModuleTests.CognitionToPhoneHandoff_IsAtomicWithZeroTransientResume_AndRespectsOffShift` | 通过 |
| T06 | 摸鱼结束有效意图自动恢复，下班不得自动恢复 | `CognitionModuleTests.CognitionToPhoneHandoff_IsAtomicWithZeroTransientResume_AndRespectsOffShift` | 通过 |
| T07 | 摸鱼后满足反馈防立刻打断，真实增强可重评 | `AttentionModuleTests.Feedback_DismissedContinueAndSatisfied_StopSpamUntilGenuineReintensification`、`IntegrationAcceptanceTests.EndToEndFatigueBreakRecoveryLoop_AndExplainableDiagnostics` | 通过 |
| T08 | 剧烈疼痛仍可自主决策，继续/暂休/请假分离 | `CognitionModuleTests.SeverePain_SupportsContinueRestAndLeave_WhilePreservingWorkGoal` | 通过 |
| T09 | 硬失能不等待 LLM，受影响停止，无关设备继续 | `CognitionModuleTests.IncapacityDuringCognition_InvalidatesImmediately_AndRejectsLateResult`、`ActivityTransitionTests.HardLocationConstraint_DoesNotTouchIndependentPlayback` | 通过 |
| T10 | 请假结算在岗 Context、暂停/取消 Code、保留工作目标 | `CognitionModuleTests.SeverePain_SupportsContinueRestAndLeave_WhilePreservingWorkGoal`（`keepCodePausedOnLeave = true/false` 双分支） | 通过 |
| T11 | 排队期刺激消失：领取前取消，不伪造新观察 | `CognitionModuleTests.StimulusVanishesBeforeClaim_CancelsWithoutObservation_AndCoalescingFiltersStale` | 通过 |
| T12 | 多暂停活动选择性恢复，不强制 LIFO | `IntegrationAcceptanceTests.MultiplePausedActivities_RecoverSelectivelyWithoutForcedLifo` | 通过 |
| T13 | 计划故障/竞争版本无部分暂停与账本漂移 | `IntegrationAcceptanceTests.CompetingRevisionAndFailedHandoff_LeaveZeroPartialMutationOrLedgerDrift` | 通过 |
| T14 | 失能后迟到 LLM 结果拒绝，租约与资源回收 | `CognitionModuleTests.IncapacityDuringCognition_InvalidatesImmediately_AndRejectsLateResult` | 通过 |

## 已知边界与 M2 待办

- 所有默认权重（`AttentionProfile.Default`）、80 分钟线性 profile 与认知资源档位均为可替换原型标定，非人体实验常数。
- M1 不接入真实 LLM SDK / 网络调用、不引入 SQLite 检查点持久化（K15）、热替换插件权限治理或全局优化器。
- 当前会话仅暴露 DeepSeek 子 Agent 路由，无可用 Gemini 路由；按目标约束全程由主 Agent 完成，未以 DeepSeek 替代 Gemini。
