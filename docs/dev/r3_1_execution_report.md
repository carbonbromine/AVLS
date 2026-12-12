> **历史基线，已由 [Kernel R4 与 Framework V1](../architecture/kernel_r4_architecture.md) 替代。** 旧存储、泛型句柄、默认读权、结构化执行链、项目依赖及示例只对应当时的源码。当前接口见 [迁移指南](../dev/r4_migration.md)。

# AVLS Kernel R3.1 实施与验收执行报告

- **版本**：Kernel R3.1 / v1.0 实施验收
- **日期**：2026-12-08
- **基线提交 SHA**：`c7d30a6e7a4eda66cb7a477b54dc9bbe358ad9fc`（`kernel_r3_design`）
- **环境与 SDK**：Windows 10.0.22631 (x64)，`.NET SDK 9.0.311`（根 `global.json` 固定 `9.0.100` / `latestFeature`），Runtime `.NET 9.0.13`
- **构建配置**：`Release`、`Nullable=enable`、`GenerateDocumentationFile=true`、`TreatWarningsAsErrors=true`（`-warnaserror`）

---

## 1. 核心架构升级与改动清单

1. **宿主拆分与排他窄驱动租约（`R31-F01` / `R31-D01`）**：
   - 新增独立生产程序集 `src/Avls.Hosting/Avls.Hosting.csproj`（仅引用 `Avls.Kernel.csproj`，零第三方包，零反向依赖）。
   - 将 `BoundedKernelHost` 与宿主专属预算 `BoundedKernelHostOptions` 迁出 `Avls.Kernel`；内核通过排他窄租约 `KernelDriverLease`（含 `PreparedWorkRequest`、`DriverStepResult`、`TryClearFault`、`GrantExtraSameInstantWork`）向宿主开放最小驱动契约，禁止暴露 `CommitRoot`/`TransactionSession`/`TransactionRegistry`。
2. **安全点即时接纳与异步推进双预算（`R31-F02`、`R31-F03` / `R31-D02`、`R31-D03`）**：
   - `BoundedKernelHost.RunSingleSliceUnderGate()` 在每次 `Step` 完成后立即检测外部输入队列，一旦非空立即让渡至下一安全点接纳，杜绝跨越 32 步的逻辑时间延迟，同时每切片至少保障一次步进机会以维持双向公平。
   - `AdvanceToAsync(target, maxSteps, maxCommits, ct)` 全程受总步数（默认 1024）与总提交记录数（默认 2048）双预算约束；触达预算时在安全点收尾并保持 `Commits` 连续无缺口，抵达目标且无到期工作优先返回 `Completed`。
3. **回调重入投毒与无关线程竞争隔离（`R31-F04`）**：
   - `KernelRuntime` 通过实例级 `ICallbackScopeTracker`（零可变静态字段）追踪当前线程活跃回调栈（事务、演化、预测、约束、查询、可用性谓词）：同线程回调内重入驱动立即投毒当前作用域并抛出异常（即使被 `catch` 也不得提交污染草稿）；无关线程并发竞争仅在竞争线程抛出 `InvalidOperationException`，绝不毒化合法驱动线程事务。
4. **统一能力导出、静态授权、动态可用性与只读查询（`R31-T01`–`T07`、`R31-A01`–`A08`、`R31-E01`–`E04`）**：
   - K0 新增 `ExternalPrincipalId`、`CallerPrincipal`、`ExportId`、`QueryToken`、`CapabilityOperationKind`、`CapabilityAccessModes`，升级 `WorkIssuer` 保留真实 `Principal`/`Origin`/`IsPublicPath`/`ExportId`，`TransactionContext` 暴露 `Origin`/`Caller`/`Owner`。
   - K1 Dispatch 新增 `StructuredPayload`、`StructuredSchema`（严格校验类型/必填/未知字段/枚举/范围/长度/null）、`IStructuredCodec<T>`、`ExportRegistrationOptions`、`ExportDescriptor`、`AvailabilityPredicate`、`QueryHandle`/`QueryContext` 与统一 `CapabilityCatalog`；默认私有不导出，`RegisterTransaction` 强制显式声明触发权限位（取消默认 `All`）；外部客户端仅持有不具备管理/快照权限的受限 `RuntimeClient`；`Cancel(client, workId)` 与 `CancelAsAdmin(workId)` 分离。
   - K1 Scheduling `BoundaryPlanner` 与 `StepExecutor` 接入预测器所有者鉴权、跨所有者公开预测安全跳过（`R31-D08`）以及待处理工作执行前 `Current` 动态可用性复核。
5. **纵向案例 A–D、七份八要素开发手册与 CI 对齐**：
   - 升级 `Avls.DeviceSimulation`（L06 + 案例 D `R31-L05`）与 `Avls.LifeCorePrototype`（L01–L05 + 案例 A/B/C 与零侵入 `FishingPlugin`）。
   - 新增 `docs/dev/hosting_dev_doc.md`，同步更新其余 6 份模块手册、`coding_and_comment_standards.md`（v0.4）、`kernel_r3_architecture.md`、`adr_r3_decisions.md`（补充 `R31-D01`–`R31-D11`）、`README.md`、`docs/README.md` 与 `.github/workflows/build-and-test.yml`。

---

## 2. 实测构建、测试、样例与依赖门禁摘要

| 验证项 | 执行命令 | 结果 |
|---|---|---|
| 还原 | `dotnet restore Avls.sln` | exit `0` |
| Release 零警告构建 | `dotnet build Avls.sln -c Release --no-restore -warnaserror` | exit `0`（**0 警告，0 错误**） |
| 全量测试套件 | `dotnet test Avls.sln -c Release --no-build --no-restore` | exit `0`（**109 / 109 PASS**，0 失败，0 跳过） |
| 并发压力 3 轮复测 | `HostFairnessAndConcurrencyTests` + `HostAndReentrancyR31Tests` × 3 | 连续 3 轮 **11 / 11 PASS** |
| 非人生样例运行 | `dotnet run --project samples/Avls.DeviceSimulation -c Release --no-build` | exit `0`（L06 + Case D 全通过） |
| Life Core 样例运行 | `dotnet run --project samples/Avls.LifeCorePrototype -c Release --no-build` | exit `0`（L01–L05 + Case A/B/C/Fishing 全通过） |
| XML 与工程规范门禁 | `StandardsAndXmlGateTests` + `ArchitectureBoundaryTests` | **PASS**（74 手写 `.cs`，1,389 条中文 XML 成员注释，7 份八要素手册，`git diff --check` exit `0`） |
| 依赖隔离 | `Avls.Kernel` 零项目/包引用；`Avls.Hosting` 与 `Avls.DeviceSimulation` 仅引用 `Avls.Kernel` | **PASS**（自动化反射与 csproj 校验通过） |

---

## 3. R3.1 强制验收矩阵（R31-F / T / A / E / L / P）

| ID | 状态 | 关联测试方法与验证证据 |
|---|---|---|
| **R31-F01** | **PASS** | `HostAndReentrancyR31Tests.R31_F01_KernelHostingSplitExclusiveLeaseAndClientIsolation_ShouldBeEnforced`、`ArchitectureBoundaryTests.*`（核验零反向依赖、排他租约与受限客户端隔离） |
| **R31-F02** | **PASS** | `HostAndReentrancyR31Tests.R31_F02_SafepointImmediateIngressAdmissionAndBidirectionalFairness_ShouldAdmitRightAfterStep1`（确定性阻塞 Step 1，验证外部 `Execute` 在 `Now == t1` 紧邻安全点接纳而非跨越 32 步） |
| **R31-F03** | **PASS** | `HostAndReentrancyR31Tests.R31_F03_BoundedAsyncAdvanceDualBudgetsAndContiguousReceipts_ShouldHold`（验证 `maxSteps`/`maxCommits` 双预算、`Commits` 连续性、剩余工作保留与 `Completed` 优先判定） |
| **R31-F04** | **PASS** | `HostAndReentrancyR31Tests.R31_F04_*`、`RuntimeExecutionTests.F18_RejectionSettlementCancelAndPreconditionPrecedence_ShouldHold`（验证事务/预测/约束/查询/可用性重入投毒回滚，及无关线程竞争不毒化驱动） |
| **R31-T01** | **PASS** | `CapabilityExportAuthQueryR31Tests.R31_T01_T02_SingleDefinitionAtomicWrapperDefaultPrivateAndFreezeGuards_ShouldHold` |
| **R31-T02** | **PASS** | `CapabilityExportAuthQueryR31Tests.R31_T01_T02_SingleDefinitionAtomicWrapperDefaultPrivateAndFreezeGuards_ShouldHold` |
| **R31-T03** | **PASS** | `CapabilityExportAuthQueryR31Tests.R31_T03_T04_T05_MetadataIsolationMultiPrincipalDiscoveryAndDynamicStability_ShouldHold` |
| **R31-T04** | **PASS** | `CapabilityExportAuthQueryR31Tests.R31_T03_T04_T05_MetadataIsolationMultiPrincipalDiscoveryAndDynamicStability_ShouldHold` |
| **R31-T05** | **PASS** | `CapabilityExportAuthQueryR31Tests.R31_T03_T04_T05_MetadataIsolationMultiPrincipalDiscoveryAndDynamicStability_ShouldHold` |
| **R31-T06** | **PASS** | `CapabilityExportAuthQueryR31Tests.R31_T06_TypedVsStructuredEquivalenceAndStrictSchemaValidationBeforeHandler_ShouldHold` |
| **R31-T07** | **PASS** | `CapabilityExportAuthQueryR31Tests.R31_T07_ExternalAndInTransactionQueryIsolationAndGuards_ShouldHold` |
| **R31-A01** | **PASS** | `CapabilityExportAuthQueryR31Tests.R31_A01_A02_A03_TriggerPermissionIntersectionLeakedHandleAndVisibilityRules_ShouldHold` |
| **R31-A02** | **PASS** | `CapabilityExportAuthQueryR31Tests.R31_A01_A02_A03_TriggerPermissionIntersectionLeakedHandleAndVisibilityRules_ShouldHold` |
| **R31-A03** | **PASS** | `CapabilityExportAuthQueryR31Tests.R31_A01_A02_A03_TriggerPermissionIntersectionLeakedHandleAndVisibilityRules_ShouldHold` |
| **R31-A04** | **PASS** | `CapabilityExportAuthQueryR31Tests.R31_A04_ChainedInvokeFrameProvenanceAndCrossRuntimeRejection_ShouldHold` |
| **R31-A05** | **PASS** | `CapabilityExportAuthQueryR31Tests.R31_A05_PredictorAuthCrossOwnerSafeSkipScheduleAndCancelGuards_ShouldHold` |
| **R31-A06** | **PASS** | `CapabilityExportAuthQueryR31Tests.R31_A06_A07_A08_NoToctouInternalUnaffectedPoisonOverridesRejectionAndOverrideGuard_ShouldHold` |
| **R31-A07** | **PASS** | `CapabilityExportAuthQueryR31Tests.R31_A06_A07_A08_NoToctouInternalUnaffectedPoisonOverridesRejectionAndOverrideGuard_ShouldHold` |
| **R31-A08** | **PASS** | `CapabilityExportAuthQueryR31Tests.R31_A06_A07_A08_NoToctouInternalUnaffectedPoisonOverridesRejectionAndOverrideGuard_ShouldHold` |
| **R31-E01** | **PASS** | `CapabilityExportAuthQueryR31Tests.R31_E01_E02_ExternalPrincipalEndToEndAndResultCodecFailureRollback_ShouldHold` |
| **R31-E02** | **PASS** | `CapabilityExportAuthQueryR31Tests.R31_E01_E02_ExternalPrincipalEndToEndAndResultCodecFailureRollback_ShouldHold` |
| **R31-E03** | **PASS** | `R31DomainCasesAcceptanceTests.R31_L03_CaseC_FiveDomainTimelineScriptedLlmExternalLoopAndAllValidationGuards_ShouldPass` |
| **R31-E04** | **PASS** | `R31DomainCasesAcceptanceTests.R31_L03_CaseC_FiveDomainTimelineScriptedLlmExternalLoopAndAllValidationGuards_ShouldPass` |
| **R31-L01** | **PASS** | `R31DomainCasesAcceptanceTests.R31_L01_CaseA_HealthPrivateCallbacksDynamicIcuSubjectiveIsolationAndRollback_ShouldPass` |
| **R31-L02** | **PASS** | `R31DomainCasesAcceptanceTests.R31_L02_CaseB_WorkProfessionTransitionsScheduledObsolescenceRollbackAndOrthogonality_ShouldPass` |
| **R31-L03** | **PASS** | `R31DomainCasesAcceptanceTests.R31_L03_CaseC_FiveDomainTimelineScriptedLlmExternalLoopAndAllValidationGuards_ShouldPass` |
| **R31-L04** | **PASS** | `R31DomainCasesAcceptanceTests.R31_L04_FishingPlugin_ShouldBeDiscoverableAndInvocableViaSameGenericCatalogWithoutCoreChanges` |
| **R31-L05** | **PASS** | `DeviceSimulationAcceptanceTests.R31_L05_CaseD_DeviceDynamicAvailabilityPrivateCallbacksAndDualPrincipalIsolation_ShouldPass` |
| **R31-P01** | **PASS** | `MultiScaleAndOracleTests.R31_P01_MultiScaleCatalogDiscoveryAndQuery_ShouldMatchOracleAndReportMetrics`（`N=16/128/512`）与 `L07_*` |

---

## 4. 原 R3 回归基线（F01–F24 / L01–L07）

全部 86 项既有 R3 基线测试（含 `F01–F24`、`L01–L07`、`CloseAsync` 并发竞态回归）均已迁移至 R3.1 严格权限 API 并 **100% PASS**，无任何断言降级（`F18` 重入测试已按 `R31-F04` 升级为投毒回滚语义）。

---

## 5. `R31-P01` 与 `L07` 实测性能指标与已知限制

- **多规模目录发现与查询实测（`R31-P01`，Windows x64 / .NET 9.0.13）**：
  - `Exports = 16`：Phase 1 连续 5 次 `Discover` 耗时 `0.10 ms` / 分配 `35,560 B`；6 次结构化 `QueryExport` 耗时 `0.05 ms` / 分配 `13,528 B`（与独立 Oracle 100% 一致，零 Revision 变更）。
  - `Exports = 128`：Phase 0/1 连续 5 次 `Discover` 耗时 `0.62 ms` / 分配 `268–308 KB`；43 次 `QueryExport` 耗时 `0.16–0.17 ms` / 分配 `94–97 KB`。
  - `Exports = 512`：Phase 0/1 连续 5 次 `Discover` 耗时 `2.31–2.53 ms` / 分配 `1.06–1.22 MB`；171 次 `QueryExport` 耗时 `0.61–0.78 ms` / 分配 `381–384 KB`。
- **已知限制与缩放瓶颈**：
  1. 目录发现按 `R31-D06` 执行全量线性扫描与动态可用性重算（无缓存），大规模导出目录（数百级以上）高频全量 `Discover` 会线性增加 `ScopedReadOnlyStateView` 与 `ExportDescriptor` 分配；后续可按真实 LC 实测评估按需过滤或上层分页，当前不提前优化。
  2. `PendingWorkIndex` 基于 `ImmutableSortedDictionary` 的 `O(log N)` 节点分配及全量重预测（`D04`）仍为高密度调度下的主要开销来源。
  3. 样例中采用确定性脚本决策器验证外部模型循环机制（`R31-D10`），未接入真实外部 LLM 提供商 SDK，不宣称已验证开放式自然语言决策质量。
