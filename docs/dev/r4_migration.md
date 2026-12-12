# 从 R3.1 迁移至 Kernel R4 与 Framework V1

基线 `fe9c585`。这是破坏性迁移。旧程序集、已缓存句柄、业务类型序列化器和针对旧入口的客户端都应重新编译。仓库没有持久化恢复协议，不承诺旧快照可直接载入。

## 1. 选取接入层

|原使用方式|迁移后的接口|迁移时要检查的条件|
|---|---|---|
|`StateKey<T>` 和泛型注册|`RegisterState(owner,name,initialValue,new(validator))` 返回 StateHandle。插件使用 `StateRef.Define`|所有者默认独占，其他插件显式 GrantRead。每次 Get 获得新的解码图，修改后必须 Set。|
|Direct Value 或 IValueCodec|`EncodedValue.CopyFrom`、`ToArray`、`CopyTo`|默认每值 65536 字节。只允许无需内容约束的二进制协议显式选择 AnyBytes。SDK 由契约自动绑定。|
|TransactionToken、QueryToken 和泛型句柄|Primitives 下 TransactionHandle、QueryHandle|按实例作用域和注册索引定位，禁止用名称或静态字段缓存真实句柄。|
|`RegisterTool`、手写 Args/Schema 与导出编号|`RegisterTransaction / RegisterQuery` 后对同一 Handle 执行 `Export` 和 `GrantAccess`。插件使用 [Transaction]、[Query]、[Export]、[AvailableWhen]|公开须有说明及公开参数描述。触发模式各自授权，持有句柄不会授权。|
|ExecuteExport、ScheduleExport、InvokeExport、QueryExport|`Execute / Schedule / Invoke / Query` 统一使用句柄和编码值|同所有者也检查动态可用性。原先有意豁免的逻辑应显式拆为私有动作。|
|双提交、双等待者和双结果|`SubmitExecuteAsync / SubmitScheduleAsync`，单个 ExecuteReceipt 和 QueryReceipt|先读状态，检查 HasResult。接纳工作号与实际结算分开，嵌套结果暂定。|
|依赖发现时的公共工具名称|应用只分发 `CapabilityClient`，`Discover` 返回带版本与模式的协议。`ExecuteJsonAsync / QueryJson` 由绑定客户端调用|发现后可用性可变化，模型不能指定身份。参数是 JSON 对象，无参传 `{}`，成功 void 的结果是 JSON null。|
|自行驱动每分钟采样|应用选择手动、实时、加速时钟，插件声明 `Linear / Model / Predict`|求解首个交叉 tick，演化从 Before 读取，离散写入在事务内主动协调。|

原始二进制接入见 [DeviceWire](../../samples/Avls.DeviceSimulation/DeviceWire.cs) 和 [Execution](execution_dev_doc.md)。业务插件参见 [SDK](framework_dev_doc.md)、[生成器诊断](framework_generators_dev_doc.md) 与 [生命原型](life_examples.md)。

## 2. 退出的旧文件

以下为 `git diff --no-renames --diff-filter=D --name-only fe9c585 6b82e43` 的全部旧路径。表中重命名也按旧路径列出。

|旧路径|去向|
|---|---|
|samples/Avls.LifeCorePrototype/R31CaseAHealthScenario.cs|由 Health、Attention、Work、Perception 插件及 LifeScenarios 组合|
|samples/Avls.LifeCorePrototype/R31StructuredCodecs.cs|删除手填契约，由生成器产生参数绑定|
|src/Avls.Kernel/Foundation/Primitives/KernelProvenImmutableAttribute.cs|删除业务不可变白名单|
|src/Avls.Kernel/Foundation/Primitives/TransactionToken.cs|改名为同目录 TransactionHandle.cs，统一基础身份|
|src/Avls.Kernel/Foundation/State/StateKey.cs|改用 StateHandle.cs|
|src/Avls.Kernel/Foundation/State/ValueIsolation.cs|删除双存储和 codec 机制，改由 EncodedValue 持有字节|
|src/Avls.Kernel/Runtime/Dispatch/StructuredContracts.cs|删除内核 JSON 桥，框架按具体类型声明生成协议|
|src/Avls.Kernel/Runtime/Dispatch/TransactionHandle.cs|删除重复包装，直接使用 Primitives 身份|

## 3. 基线到当前的实测映射

基线 109 个测试用例分属 94 个方法。下表依据两次 TRX 的 TestMethod 类名、方法名和数据行数量生成。保留原名指相同测试入口，内部已按新契约迁移。理论测试的数据行合并列示。旧二进制隔离和授权语义的变化单列说明。

|基线类与方法|用例数|当前方法（同类）与调整|
|---|---:|---|
|`ArchitectureBoundaryTests.CompiledAssembly_LayerDagAndBclOnlyDependencies_ShouldBeEnforced`|1|原名保留|
|`ArchitectureBoundaryTests.CompiledAssembly_ZeroMutableStaticFields_ShouldBeEnforced`|1|原名保留|
|`ArchitectureBoundaryTests.SourceFiles_SemanticBlindnessPurityAndNoPragmas_ShouldBeEnforced`|1|原名保留|
|`ArchitectureBoundaryTests.SourceFiles_StrictSixLayerAcyclicDag_ShouldBeRespected`|1|原名保留|
|`BoundaryPlannerTests.F14_InvalidCandidates_EarlierValidCandidateMustNeverMaskLaterInvalidCandidate`|1|原名保留|
|`BoundaryPlannerTests.F24_PredictorView_ShouldEnforceAllowedReadersAndInvalidateAfterCallback`|1|原名保留|
|`BoundaryPlannerTests.SelectNextBoundary_HorizonCalculation_ShouldEqualMinOfTargetAndEarliestScheduledWork`|1|原名保留|
|`BoundaryPlannerTests.SelectNextBoundary_RepredictsFromLatestRootAndPreservesCoincidentOrder`|1|原名保留|
|`CapabilityExportAuthQueryR31Tests.R31_A01_A02_A03_TriggerPermissionIntersectionLeakedHandleAndVisibilityRules_ShouldHold`|1|原名保留|
|`CapabilityExportAuthQueryR31Tests.R31_A04_ChainedInvokeFrameProvenanceAndCrossRuntimeRejection_ShouldHold`|1|原名保留|
|`CapabilityExportAuthQueryR31Tests.R31_A05_PredictionAuthCrossOwnerSafeSkipScheduleDoubleCheckAndCancelAuth_ShouldHold`|1|原名保留|
|`CapabilityExportAuthQueryR31Tests.R31_A06_A07_A08_NoToctouInternalUnaffectedPoisonOverridesRejectionAndOverrideGuard_ShouldHold`|1|`R31_A06_A07_A08_NoToctouOwnerGatedPoisonOverridesRejectionAndOverrideGuard_ShouldHold`。同一所有者按公开门控复核，保留故障优先和策略覆盖检查|
|`CapabilityExportAuthQueryR31Tests.R31_E01_E02_ExternalPrincipalEndToEndAndResultCodecFailureRollback_ShouldHold`|1|原名保留|
|`CapabilityExportAuthQueryR31Tests.R31_T01_T02_SingleDefinitionAtomicWrapperDefaultPrivateAndFreezeGuards_ShouldHold`|1|`R31_T01_T02_SingleDefinitionDefaultPrivateAndFreezeGuards_ShouldHold`。同一注册定义，冻结及公开边界|
|`CapabilityExportAuthQueryR31Tests.R31_T03_T04_T05_MetadataIsolationMultiPrincipalDiscoveryAndDynamicAvailability_ShouldHold`|1|`R31_T03_T04_T05_MultiPrincipalDiscoveryAndDynamicAvailability_ShouldHold`。目录元数据与多主体动态可见性，契约另见 GeneratorTests|
|`CapabilityExportAuthQueryR31Tests.R31_T06_TypedVsStructuredEquivalenceAndStrictSchemaValidationBeforeHandler_ShouldHold`|1|`R31_T06_OneContractRejectsMalformedInputsBeforeHandler`。统一前置拒绝、无业务执行，严格 JSON 由 AssemblyTests、GeneratorTests 共同验证|
|`CapabilityExportAuthQueryR31Tests.R31_T07_ExternalAndInTransactionQueries_ShouldBeIsolatedConcurrentAndReadOnly`|1|原名保留|
|`DeviceSimulationAcceptanceTests.L06_DeviceSimulationAssemblyAndProject_ShouldReferenceOnlyAvlsKernelAndBcl`|1|原名保留|
|`DeviceSimulationAcceptanceTests.L06_WithWearExtension_ShouldAutonomouslyTriggerWearLimitWithoutModifyingCoreLogic`|1|原名保留|
|`DeviceSimulationAcceptanceTests.L06_WithoutWearExtension_ShouldRunThermalPredictionConsumableDiagMaintenanceAndPowerCap`|1|原名保留|
|`DeviceSimulationAcceptanceTests.R31_L05_CaseD_DeviceDynamicAvailabilityPrivateCallbacksAndDualPrincipalIsolation_ShouldPass`|1|原名保留|
|`DispatchTests.DispatchPermissionsAndRegistryGuards_ShouldEnforceExactPermissionsAndSignatures`|1|原名保留|
|`DispatchTests.F09_SingleHandleMultipleInstances_CancelOnePreservesDefinitionAndSiblings`|1|原名保留|
|`DispatchTests.RejectionPoliciesAndPoisonPrecedence_ShouldDistinguishFaultVsRejectionSettlement`|1|原名保留|
|`DispatchTests.Schedule_PastDueAt_ShouldPoisonAndThrowWhileSameInstantSucceeds`|1|原名保留|
|`HostAndReentrancyR31Tests.R31_F01_KernelHostingSplitExclusiveLeaseAndClientBoundary_ShouldBeEnforced`|1|原名保留|
|`HostAndReentrancyR31Tests.R31_F02_SafepointImmediateIngressAdmissionAndBidirectionalFairness_ShouldAdmitRightAfterStep1`|1|原名保留|
|`HostAndReentrancyR31Tests.R31_F03_AdvanceToAsyncDualBudgets_ShouldBoundStepsAndCommitsWithContiguousReceipts`|1|原名保留|
|`HostAndReentrancyR31Tests.R31_F04_ReadOnlyCallbacksReentrancy_ShouldNeverBeSwallowed`|1|原名保留|
|`HostAndReentrancyR31Tests.R31_F04_TransactionReentrancyPoisonsAndRollsBackWhileUnrelatedThreadContentionDoesNot`|1|原名保留|
|`HostFairnessAndConcurrencyTests.CloseAsync_ConcurrentWithCancellationToken_ShouldNeverDeadlockAcrossAutoAndManualDrive`|2|原名保留|
|`HostFairnessAndConcurrencyTests.F10_BusyHostExecute_ShouldRespectFifoAndIsolateResult`|1|原名保留|
|`HostFairnessAndConcurrencyTests.F19_BidirectionalFairnessAndNoHeadOfLineBlocking_ShouldProgressBothStreams`|1|原名保留|
|`HostFairnessAndConcurrencyTests.F19_CloseAsyncMidStep_ShouldFailQueuedAndCompleteInFlightWaitersAsClosed`|1|原名保留|
|`HostFairnessAndConcurrencyTests.F20_BlockedDriver10000SubmitCancelCycles_ShouldNeverExceedQueueCapacityOrLeakNodes`|1|原名保留|
|`LifeCoreAcceptanceTests.L01_PredictedAndExternalInjury_ShouldUseSameLcContractWithoutBackCalculation`|1|原名保留|
|`LifeCoreAcceptanceTests.L02_AddSportsPluginAndMergeDualCapacityEffects_ShouldNotModifyCoreBranches`|1|原名保留|
|`LifeCoreAcceptanceTests.L03_ShortagePlanSufficientResourceSevereStimulusAndZeroCognitiveCapacity_ShouldBehaveDeterministically`|1|原名保留|
|`LifeCoreAcceptanceTests.L04_ParallelWorkAndMusicLifecycle_ShouldStayConsistentAndKernelHasZeroActivityTypes`|1|原名保留|
|`LifeCoreAcceptanceTests.L05_SimulatedExternalAsyncLlm_ShouldNotBlockWorldAndHandleIdempotencyTimeoutAndStaleGeneration`|1|原名保留|
|`MultiScaleAndOracleTests.L07_MixedPendingWorkScale_ShouldMatchIndependentSortingOracle`|5|原名保留|
|`MultiScaleAndOracleTests.L07_SevenDayMultiScaleSimulation_ShouldCompleteDeterministicallyAndReportMetrics`|1|原名保留|
|`MultiScaleAndOracleTests.R31_P01_MultiScaleCatalogDiscoveryAndQuery_ShouldMatchOracleAndReportMetrics`|3|原名保留|
|`PendingWorkIndexTests.PendingWorkIndex_DuplicateAndForeignScopeGuards_ShouldThrowAndPreserveAbaSafety`|1|原名保留|
|`PendingWorkIndexTests.PendingWorkIndex_OutOfOrderInsertions_ShouldMaintainStrictFifoOrderByDueAtAndSequence`|1|原名保留|
|`PendingWorkIndexTests.PendingWorkIndex_TryRemove_ShouldPhysicallyDeleteWithoutTombstones`|1|原名保留|
|`PrimitivesTests.LogicalInstant_OverflowBoundaries_ShouldThrowOverflowExceptionEvenInUncheckedContext`|1|原名保留|
|`PrimitivesTests.LogicalInstant_ZeroArithmeticComparisonAndFormatting_ShouldBeDeterministic`|1|原名保留|
|`PrimitivesTests.LogicalInterval_InvalidOrOverflowingBounds_ShouldThrow`|1|原名保留|
|`PrimitivesTests.LogicalInterval_PositiveHalfOpenSpan_ShouldExposeStartEndDurationAndContains`|1|原名保留|
|`PrimitivesTests.LogicalInterval_TryComputeNonNegativeSpan_ShouldHandleInt128ExtremeSpansSafely`|1|原名保留|
|`PrimitivesTests.R31IdentityPrimitives_ScopeIsolationValidationAndOrdering_ShouldRespectContract`|1|原名保留|
|`PrimitivesTests.Revision_NonNegativeOrderingAndNoNextMethod_ShouldBeEnforced`|1|原名保留|
|`PrimitivesTests.RuntimeIdentityAndWorkId_ScopeTokenIsolation_ShouldRejectCrossRuntimeEquality`|1|原名保留|
|`PrimitivesTests.SymbolPrimitives_DefaultsParsingAndTypeIndependence_ShouldRespectContract`|1|原名保留|
|`PrimitivesTests.SymbolPrimitives_InvalidGrammar_ShouldBeRejected`|9|原名保留|
|`PrimitivesTests.SymbolPrimitives_NullAndMaxLengthBounds_ShouldBeEnforced`|1|原名保留|
|`PrimitivesTests.TransactionTokenAndUnit_MetadataAndValidation_ShouldRespectContract`|1|`TransactionHandleAndUnit_MetadataAndValidation_ShouldRespectContract`。基础身份替换|
|`PrimitivesTests.WorkOrderKey_FifoTotalOrderAndValidation_ShouldBeDeterministic`|1|原名保留|
|`R31DomainCasesAcceptanceTests.R31_L01_CaseA_HealthPrivateCallbacksDynamicIcuLeakedHandlesAndSameRootRollback_ShouldPass`|1|原名保留|
|`R31DomainCasesAcceptanceTests.R31_L02_CaseB_WorkProfessionTransitionsScheduledObsolescenceRollbackAndOrthogonality_ShouldPass`|1|原名保留|
|`R31DomainCasesAcceptanceTests.R31_L03_CaseC_FiveDomainTimelineScriptedLlmExternalLoopAndAllValidationGuards_ShouldPass`|1|原名保留|
|`R31DomainCasesAcceptanceTests.R31_L04_FishingPlugin_ShouldBeDiscoverableAndInvocableViaSameGenericCatalogWithoutCoreChanges`|1|原名保留|
|`ReceiptContinuityAndFaultTests.F21_InterleavedHostAdvanceToAsync_ShouldPreserveContiguousCommitsAndReportHistoryGaps`|1|原名保留|
|`ReceiptContinuityAndFaultTests.HostFaultedLifecycle_TargetPreconditionAndTryClearFaultRecovery_ShouldBehaveConsistently`|1|原名保留|
|`RuntimeExecutionTests.F10_IdleAndBusyExecuteWithSameInstantSchedule_ShouldPreserveFifoAndIsolateReturnValue`|1|原名保留|
|`RuntimeExecutionTests.F11_PredictionAndScheduleInsideAdvanceWindow_ShouldVisitExactThreePositiveIntervals`|1|原名保留|
|`RuntimeExecutionTests.F12_StalePredictionInvalidatedByScheduleAndExecute_ShouldRepredictAndNeverFireOldBoundary`|1|原名保留|
|`RuntimeExecutionTests.F13_CoincidentPredictionsScheduledAndDerivedWork_ShouldExecuteInExactSixPhaseOrder`|1|原名保留|
|`RuntimeExecutionTests.F15_ZeroLengthOperationsAndLinearPiecewiseEquivalence_ShouldHold`|1|原名保留|
|`RuntimeExecutionTests.F16_BoundaryFailureAt0901_ShouldFaultAt0900NeverSkipAndSupportClearFaultUntilClosed`|1|原名保留|
|`RuntimeExecutionTests.F17_SameInstantWorkBudgetAndInvokeDepth_ShouldEnforceLimitsAndPreserveAcrossAdvances`|1|原名保留|
|`RuntimeExecutionTests.F18_RejectionSettlementCancelAndPreconditionPrecedence_ShouldHold`|1|原名保留|
|`RuntimeExecutionTests.F22_TwoIndependentRuntimesWithIdenticalInputs_ShouldProduceIdenticalTrajectory`|1|原名保留|
|`RuntimeExecutionTests.F23AndF24_ClosedBoundsHistoryGapBuilderGuardsAndConcurrentDriverGuard_ShouldHold`|1|原名保留|
|`StandardsAndXmlGateTests.BuildBaselineAndSixModuleDevDocs_ShouldSatisfyEightElementGate`|1|`BuildBaselineAndNineModuleDevDocs_ShouldSatisfyEightElementGate`。九份手册与实际 XML|
|`StandardsAndXmlGateTests.GeneratedXmlDocumentation_KernelAndSamples_ShouldContainCompleteChineseSummaries`|1|原名保留|
|`StandardsAndXmlGateTests.SourceFiles_ChineseLayeredHeadersAndBannedConstructs_ShouldPassGate`|1|原名保留|
|`StateIsolationTests.CodecIsolation_DefensiveCopyAndFreshDecode_ShouldPreventSharedBufferOrInstanceMutation`|1|`V01_V02_CopyFromAndCopyTo_NeverAlias`。复制与独立图，另见 GeneratorTests 的 SharedSource|
|`StateIsolationTests.DirectValueSafety_AllowedVsRejectedTypes_ShouldBeConservativelyEnforced`|1|`EncodedOnly_NoBackingBufferOrObjectStorage`。反射检查无对象槽和后备数组泄露，另见 Z01|
|`StateIsolationTests.JsonAndDelegateCodecs_RoundTripAndNullGuards_ShouldBehaveCorrectly`|1|`V05_V06_EmptyBinaryNullAndMissingResult_AreDistinct`。空值与非法值分离，JSON 验证迁至框架|
|`StateIsolationTests.JsonValueCodec_PrimitiveStructsRoundTrip_ShouldPreserveNonZeroValues`|1|`BinaryPrimitiveRoundTrip_PreservesNonZeroTimeAndVersion`。原始二进制非零时间与版本|
|`StateIsolationTests.StateRegistry_AllowNullAndRegistrationRules_ShouldBeEnforced`|1|`StateRegistry_ValidationAndRegistrationRules_ShouldBeEnforced`。注册、初值验证与身份限制|
|`StateIsolationTests.StateStoreAndSnapshot_AllowedReadersAndSnapshotImmutability_ShouldHold`|1|原名保留|
|`TransactionSessionTests.F01_CrossRuntimeIdentitiesWithIdenticalNames_ShouldPoisonAndMutateZeroState`|1|原名保留|
|`TransactionSessionTests.F02_MultiOwnerInvokeJointWrite_ShouldCommitAtomicallyAndRestoreCallerFrame`|1|原名保留|
|`TransactionSessionTests.F03_UnauthorizedWriteEscapedContextAndCrossThread_ShouldPoisonEvenWhenCaught`|1|原名保留|
|`TransactionSessionTests.F04_MutableStateArgReturnAndSnapshot_ShouldBeIsolatedAndMutableRefStructRejected`|1|`F04_MutableStateArgReturnAndSnapshot_ShouldBeIsolatedByEncodedValues`。改为可安全编码的可变对象，另见 AssemblyTests 和 GeneratorTests 的列表隔离|
|`TransactionSessionTests.F05_CalleeMutatesAndSchedules_ResultCodecThrowsCaughtByCaller_ShouldRollbackAll`|1|原名保留|
|`TransactionSessionTests.F06_FinalConstraintFailure_ShouldRollbackWritesSchedulesAndCancels`|1|原名保留|
|`TransactionSessionTests.F07_TemporaryInvalidIntermediateStateRepairedViaInvoke_ShouldPassConstraintAndCommit`|1|原名保留|
|`TransactionSessionTests.F08_WorkIdFromRolledBackTransaction_ShouldNeverReuseAndCancelReturnsFalseCleanly`|1|原名保留|
|`TransactionSessionTests.F23_NumericAndBudgetOverflows_ShouldFailCleanlyWithoutWraparound`|1|原名保留|
|`TransactionSessionTests.F24_ValidationView_ShouldBeStrictlyReadOnlyAndPoisonOnViolationOrEscape`|1|原名保留|

## 4. 本轮强制场景与复现入口

方法列使用测试类及唯一方法前缀，组合测试核对同一条轨迹的多项性质。可在仓库根执行 `dotnet test Avls.sln -c Release --no-build --no-restore --filter FullyQualifiedName~EncodedContractTests`，替换类名即可定位其余场景。旧 R31 前缀按历史保留，编号与本轮不同。

|本轮编号|测试入口|具体验收点|
|---|---|---|
|V01、V02|StateIsolationTests.V01_V02、StateStoreAndSnapshot、EncodedOnly|修改源和副本，1000 次并行快照读取，无可写后备缓冲区|
|V03|AssemblyTests.SharedSymbolsAndLists、GeneratorTests.GeneratedAssembly|readonly struct 内 List 的注册、写入、读出隔离|
|V04|GeneratorTests.SharedSource、EncodedContractTests.V04|同一列表在 Execute、Schedule、预测后改为 4，实际读取依次为 1、2、3|
|V05、V06|StateIsolationTests.V05_V06、GeneratorTests.GeneratedAssembly、DeviceSimulationAcceptanceTests|空引用、空字节、JSON null、无结果、非 UTF-8 二进制|
|A01、A02|StateIsolationTests.StateStoreAndSnapshot、TransactionSessionTests.F03、AssemblyTests.SharedSymbolsAndLists、R31DomainCasesAcceptanceTests.F01|所有者读写、显式只读、越权写、外部受限感知|
|A03、A04|CapabilityExportAuthQueryR31Tests.R31_A01 与 R31_A06、EncodedContractTests.P03|泄露句柄、默认与跨实例身份、公开门控覆盖所有者|
|A05|CapabilityExportAuthQueryR31Tests.R31_A04|三层帧的 Owner、直接 Caller 和 Origin，独立授权与恢复|
|A06、A07|CapabilityExportAuthQueryR31Tests.R31_A05、R31_A06，R31DomainCasesAcceptanceTests.R31_L02 与 F01|发现后变化、接纳后失效、可消费与必要工作的执行期裁决|
|C01、C02、C03|AssemblyTests.InvalidJson、GeneratorTests.GeneratedAssembly|重复、未知、缺失、错误 null、越界数、枚举、深度与字节限制，嵌套说明和输出 Schema|
|C04|EncodedContractTests.C04、HostAndReentrancyR31Tests.C04|验证器重入或异常、排队前不执行回调、递归控制不等待自身|
|C05、C06|EncodedContractTests.C05_C06、AssemblyTests.ProtocolErrors、StateIsolationTests.StateRegistry|输出和状态非法、嵌套工作、初值和编码异常，整根回滚|
|C07|CapabilityExportAuthQueryR31Tests.R31_T07、EncodedContractTests.C07|并发外部查询与草稿查询、输出错误、深度上限、只读违规|
|T01、T03|EncodedContractTests.T01_T03、TransactionSessionTests.F02、F05、F06、F08，ReceiptContinuityAndFaultTests|暂定结果、拒绝或故障、工作身份不复用与结算记录连续|
|T02|TransactionSessionTests.F03、EncodedContractTests.T02、HostAndReentrancyR31Tests.R31_F04|过期、跨线程、重入与正常竞争的区分|
|P01、P02|ClockTests.TenThresholds、InvalidFirstCrossing，R31DomainCasesAcceptanceTests.F01|十阈值、同刻稳定次序、上下穿、初值等于阈值、相邻 tick 判定|
|P03|RuntimeExecutionTests.F12、EncodedContractTests.P03、CapabilityExportAuthQueryR31Tests.R31_A05|计划插入后重预测、演化后同主及跨主可用性复核|
|P04、P05|R31DomainCasesAcceptanceTests.F01、ClockTests.FakeClock|80→10 突发原子协调与分钟内正边界|
|H01|HostFairnessAndConcurrencyTests.F20、HostAndReentrancyR31Tests.R31_F02 和 R31_F03|万次取消物理回收、下一安全点优先接纳、双总预算|
|H02|HostFairnessAndConcurrencyTests.CloseAsync、F19，RuntimeExecutionTests.F23AndF24|取消关闭竞争、在途等待者与驱动互斥|
|F01、F02、F03|AssemblyTests.InvalidDeclarations、SharedSymbolsAndLists，R31DomainCasesAcceptanceTests.F01 与 CaseA_LeakedNames|循环和缺失依赖、重名、非法授权与版本、四程序集双实例|
|F04、F05|GeneratorTests 全类|真实 Emit 与调用、生成快照、16 项非法声明诊断和不支持的只读属性装配拒绝|
|F06|R31DomainCasesAcceptanceTests.F01、LifeCoreAcceptanceTests.L05|模拟模型等待、过时工具、迟到和重复回包|
|F07|ClockTests.FakeClock、InvalidFirstCrossing|默认一分钟、变速、暂停、预算续推和自动故障传播|
|F08|R31DomainCasesAcceptanceTests.F08、ClockTests.FailedStart、HostFairnessAndConcurrencyTests.F19|停止时外部模型、宿主在途工作可观察，启动失败逆序清理|
|Z01|ArchitectureBoundaryTests、`tools/verify_boundaries.py`|编译依赖、载荷字段、旧 API 禁用、插件直接引用|
|Z02|StandardsAndXmlGateTests、`tools/verify_examples.py`|真实中文 XML、构建约束、九份手册与示例编译执行|

具体领域断言与旧样例中管理员权限测试的归属调整见 [生命原型第 7–8 节](life_examples.md)。
