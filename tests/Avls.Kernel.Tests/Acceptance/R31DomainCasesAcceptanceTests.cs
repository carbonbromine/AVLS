// ============================================================================
// 模块分层：Test - R31-L01 至 R31-L04 领域场景验收测试（Avls.Kernel.Tests.Acceptance）
// 文件职责：端到端验收 Case A（健康私有回调与主观知识门控动态 ICU）、Case B（职业迁移与
//           动态写作及调度过时消费拒绝）、Case C（五领域协作与脚本化 LLM 外部闭环）及
//           R31-L04 零入侵 Fishing 插件动态发现与调用闭环。
// ============================================================================

using System.Reflection;
using System.Text.Json;
using Avls.Hosting;
using Avls.Kernel.Foundation.Primitives;
using Avls.Kernel.Foundation.State;
using Avls.Kernel.Foundation.Transactions;
using Avls.Kernel.Runtime.Dispatch;
using Avls.Kernel.Runtime.Execution;
using Avls.LifeCorePrototype;

namespace Avls.Kernel.Tests.Acceptance;

/// <summary>
/// 针对 AVLS Kernel R3.1 四大综合领域验收用例（R31-L01 至 R31-L04）的端到端验收测试套件。
/// </summary>
public sealed class R31DomainCasesAcceptanceTests
{
    private static LogicalInstant Time0900 => new(TimeSpan.FromHours(9).Ticks);

    /// <summary>
    /// R31-L01（Case A）：验证健康私有回调（OnSeriousIllness / OnRecovered / OnMedicineExpired）永不暴露、
    /// 第三方 Work 泄漏句柄尝试 Invoke / Schedule / Prediction 全部被阻断并投毒故障、09:05 单次原子边界提交
    /// 无倒算工作进度、未确诊前 Emergency 与 Cognition 主观 ICU 可见性分离、确诊后同一 ExportId 开放、
    /// 临床请求不瞬间痊愈、私有康复移除容量影响并隐藏 ICU、迟到 ICU 干净拒绝，以及同根 Recover+RequestICU 整根回滚。
    /// </summary>
    [Fact]
    public void R31_L01_CaseA_HealthPrivateCallbacksDynamicIcuLeakedHandlesAndSameRootRollback_ShouldPass()
    {
        using CaseAHealthScenario scenario = CaseAHealthScenarioFactory.Create(initialInstant: Time0900);
        KernelRuntime runtime = scenario.Runtime;

        int initialTxCount = runtime.TransactionDefinitionCount;
        int initialQueryCount = runtime.QueryDefinitionCount;
        int initialExportCount = runtime.ExportCount;

        // 1. 09:00 目录发现与只读查询：无 ICU、无就医、无容量影响接口、无私有回调，且零 Revision 递增。
        Revision rev0900 = runtime.Revision;
        CapabilityCatalogSnapshot cog0900 = scenario.CognitionClient.Discover();
        Assert.Equal(rev0900, runtime.Revision);

        string[] cogNames0900 = cog0900.Exports.Select(e => e.Name).ToArray();
        Assert.Contains("health.take_medicine", cogNames0900);
        Assert.Contains("health.get_known_conditions", cogNames0900);
        Assert.DoesNotContain("health.request_icu", cogNames0900);
        Assert.DoesNotContain("health.go_to_hospital", cogNames0900);
        Assert.DoesNotContain("attention.apply_capacity_effect", cogNames0900);
        Assert.DoesNotContain(cogNames0900, n => n.Contains("serious", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(cogNames0900, n => n.Contains("recover", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(cogNames0900, n => n.Contains("expired", StringComparison.OrdinalIgnoreCase));

        StructuredQueryReceipt known0900 = scenario.CognitionClient.QueryExport("health.get_known_conditions", StructuredPayload.EmptyObject);
        Assert.Equal(QueryStatus.Succeeded, known0900.Status);
        Assert.Equal(rev0900, runtime.Revision);
        Assert.NotNull(known0900.Result);
        using (JsonDocument doc = known0900.Result.ParseDocument())
        {
            Assert.False(doc.RootElement.GetProperty("knownSevere").GetBoolean());
        }

        // 2. 未授权第三方 Work 持有泄漏句柄尝试 Invoke / Schedule / 越权 Invoke 容量接口，全部阻断并投毒故障且不破坏 Before 根！
        Assert.DoesNotContain(
            scenario.WorkClient.Discover().Exports,
            e => !e.Owner.Equals(scenario.WorkClient.Principal.Owner));

        ExecuteReceipt<Unit> leakedInvoke = runtime.Execute(scenario.WorkClient, scenario.WorkLeakedInvokeTx, Unit.Value);
        Assert.Equal(ExecuteStatus.Faulted, leakedInvoke.Status);
        Assert.Equal(RuntimeStatus.Faulted, runtime.Status);
        Assert.Equal(CaseAHealthSeverity.Normal, runtime.GetSnapshot().Read(scenario.HealthKey).Severity);
        Assert.True(runtime.TryClearFault(out _));
        Assert.NotNull(leakedInvoke.WorkId);
        Assert.Equal(CancelStatus.Cancelled, runtime.CancelAsAdmin(leakedInvoke.WorkId.Value).Status);

        // 外部直接 Schedule 私有 OnMedicineExpired 也被拒绝且不进入待处理表。
        AdmissionReceipt leakedExtSchedule = runtime.Schedule(
            scenario.WorkClient,
            scenario.OnMedicineExpiredPrivateTx,
            Unit.Value,
            Time0900 + TimeSpan.FromMinutes(1));
        Assert.Equal(AdmissionStatus.Rejected, leakedExtSchedule.Status);
        Assert.Empty(runtime.GetPendingWorkSnapshot());

        // 事务内 Schedule 私有 OnMedicineExpired 即使捕获异常仍投毒并故障，恢复后取消故障工作项。
        ExecuteReceipt<Unit> leakedTxSchedule = runtime.Execute(scenario.WorkClient, scenario.WorkLeakedScheduleTx, Unit.Value);
        Assert.Equal(ExecuteStatus.Faulted, leakedTxSchedule.Status);
        Assert.Equal(RuntimeStatus.Faulted, runtime.Status);
        Assert.True(runtime.TryClearFault(out _));
        Assert.NotNull(leakedTxSchedule.WorkId);
        Assert.Equal(CancelStatus.Cancelled, runtime.CancelAsAdmin(leakedTxSchedule.WorkId.Value).Status);

        // 事务内越权 Invoke 仅授予 Health 的 attention.apply_capacity_effect 同样投毒故障。
        ExecuteReceipt<Unit> leakedAttInvoke = runtime.Execute(scenario.WorkClient, scenario.WorkLeakedAttentionEffectTx, Unit.Value);
        Assert.Equal(ExecuteStatus.Faulted, leakedAttInvoke.Status);
        Assert.Equal(RuntimeStatus.Faulted, runtime.Status);
        Assert.Equal(100.0, runtime.GetSnapshot().Read(scenario.AttentionKey).EffectiveCapacity, precision: 6);
        Assert.True(runtime.TryClearFault(out _));
        Assert.NotNull(leakedAttInvoke.WorkId);
        Assert.Equal(CancelStatus.Cancelled, runtime.CancelAsAdmin(leakedAttInvoke.WorkId.Value).Status);

        // 独立构建含恶意 Work 预测器的实例，验证未授权第三方跨所有者预测私有 OnSeriousIllness 立即阻断并故障！
        using (CaseAHealthScenario roguePredScenario = CaseAHealthScenarioFactory.Create(Time0900, enableRogueWorkPredictor: true))
        {
            AdvanceReceipt rogueAdv = roguePredScenario.Runtime.AdvanceTo(Time0900 + TimeSpan.FromMinutes(2));
            Assert.Equal(ExecutionStopReason.Faulted, rogueAdv.StopReason);
            Assert.Equal(RuntimeStatus.Faulted, roguePredScenario.Runtime.Status);
            Assert.Equal(Time0900, roguePredScenario.Runtime.Now);
        }

        // 3. 清理故障后通过正常业务推进至 09:05（注意先清空前面测试失败残留待处理项：使用全新干净世界推进主轨迹确保 09:05 单提交精确断言）。
        using CaseAHealthScenario mainScenario = CaseAHealthScenarioFactory.Create(initialInstant: Time0900);
        KernelRuntime mainRuntime = mainScenario.Runtime;

        var t0905 = Time0900 + TimeSpan.FromMinutes(5);
        AdvanceReceipt adv0905 = mainRuntime.AdvanceTo(t0905);
        Assert.Equal(ExecutionStopReason.Completed, adv0905.StopReason);
        Assert.Equal(t0905, adv0905.EndNow);
        CommitRecord boundary0905 = Assert.Single(adv0905.Commits);
        Assert.Equal(CommitSource.TimeBoundary, boundary0905.Source);

        // 单次原子边界提交结果：Health=50、Severity=Severe、KnownSevere=false、ExecCap=40、Work 暂停且完整保留 5.0 进度无倒算！
        StateSnapshot snap0905 = mainRuntime.GetSnapshot();
        CaseAHealthState h0905 = snap0905.Read(mainScenario.HealthKey);
        CaseAAttentionState att0905 = snap0905.Read(mainScenario.AttentionKey);
        CaseAPerceptionState per0905 = snap0905.Read(mainScenario.PerceptionKey);
        CaseAWorkState work0905 = snap0905.Read(mainScenario.WorkKey);

        Assert.Equal(50.0, h0905.HealthValue, precision: 6);
        Assert.Equal(CaseAHealthSeverity.Severe, h0905.Severity);
        Assert.False(h0905.KnownSevere);
        Assert.Equal(40.0, att0905.EffectiveCapacity, precision: 6);
        Assert.Equal(0.0, att0905.WorkAllocated, precision: 6);
        Assert.True(work0905.IsPaused);
        Assert.Equal(5.0, work0905.Progress, precision: 6);
        Assert.Equal(1, per0905.DiscomfortSignalCount);

        // 4. 09:05 重病但未知（KnownSevere=false）：Emergency 可见 health.request_icu，而 Cognition 绝对不可见且不可调用！
        ExportDescriptor emgIcuDesc = Assert.Single(
            mainScenario.EmergencyClient.Discover().Exports,
            e => e.Name == "health.request_icu");
        Assert.Equal(mainScenario.RequestIcuExportId, emgIcuDesc.Id);

        Assert.DoesNotContain(mainScenario.CognitionClient.Discover().Exports, e => e.Name == "health.request_icu");
        Assert.DoesNotContain(mainScenario.CognitionClient.Discover().Exports, e => e.Name == "health.go_to_hospital");

        StructuredQueryReceipt cogKnown0905 = mainScenario.CognitionClient.QueryExport("health.get_known_conditions", StructuredPayload.EmptyObject);
        Assert.Equal(QueryStatus.Succeeded, cogKnown0905.Status);
        Assert.NotNull(cogKnown0905.Result);
        using (JsonDocument doc = cogKnown0905.Result.ParseDocument())
        {
            Assert.False(doc.RootElement.GetProperty("knownSevere").GetBoolean());
            Assert.False(doc.RootElement.TryGetProperty("severity", out _));
        }

        StructuredExecuteReceipt cogBlockedIcu = mainRuntime.ExecuteExport(
            mainScenario.CognitionClient,
            "health.request_icu",
            StructuredPayload.EmptyObject);
        Assert.Equal(ExecuteStatus.Rejected, cogBlockedIcu.Status);
        Assert.Equal(RuntimeStatus.Running, mainRuntime.Status);

        // 5. 确诊 KnownSevere=true 后，Cognition 立即看到 health.request_icu 与 health.go_to_hospital，定义数与 ExportId 不变！
        StructuredExecuteReceipt confirmReceipt = mainRuntime.ExecuteExport(
            mainScenario.EmergencyClient,
            "health.confirm_diagnosis",
            StructuredPayload.EmptyObject);
        Assert.Equal(ExecuteStatus.Committed, confirmReceipt.Status);

        ExportDescriptor cogIcuDesc = Assert.Single(
            mainScenario.CognitionClient.Discover().Exports,
            e => e.Name == "health.request_icu");
        Assert.Equal(emgIcuDesc.Id, cogIcuDesc.Id);
        Assert.Contains(mainScenario.CognitionClient.Discover().Exports, e => e.Name == "health.go_to_hospital");
        Assert.Equal(initialTxCount, mainRuntime.TransactionDefinitionCount);
        Assert.Equal(initialQueryCount, mainRuntime.QueryDefinitionCount);
        Assert.Equal(initialExportCount, mainRuntime.ExportCount);

        // 6. 同根反例（先在 Severe && KnownSevere 状态测试）：同根先 Invoke OnRecovered 再 InvokeExport(health.request_icu)，
        //    第二步在 Current 上判定不可用并拒绝，必须整根回滚第一步（仍为 Severe、KnownSevere=true、ExecCap=40）！
        ExecuteReceipt<Unit> sameRootReject = mainRuntime.Execute(
            mainScenario.HealthClient,
            mainScenario.HealthRecoverThenRequestIcuTx,
            Unit.Value);
        Assert.Equal(ExecuteStatus.Rejected, sameRootReject.Status);
        Assert.Equal(RuntimeStatus.Running, mainRuntime.Status);

        StateSnapshot snapAfterRollback = mainRuntime.GetSnapshot();
        Assert.Equal(CaseAHealthSeverity.Severe, snapAfterRollback.Read(mainScenario.HealthKey).Severity);
        Assert.True(snapAfterRollback.Read(mainScenario.HealthKey).KnownSevere);
        Assert.Equal(0, snapAfterRollback.Read(mainScenario.HealthKey).IcuRequestCount);
        Assert.Equal(40.0, snapAfterRollback.Read(mainScenario.AttentionKey).EffectiveCapacity, precision: 6);

        // 7. 合法模型/Cognition 选择 health.request_icu -> 创建临床 ICU 请求并启动恢复速率，但绝不瞬间痊愈！
        StructuredExecuteReceipt icuReceipt = mainRuntime.ExecuteExport(
            mainScenario.CognitionClient,
            cogIcuDesc.Id,
            StructuredPayload.EmptyObject);
        Assert.Equal(ExecuteStatus.Committed, icuReceipt.Status);

        CaseAHealthState hAfterIcu = mainRuntime.GetSnapshot().Read(mainScenario.HealthKey);
        Assert.Equal(1, hAfterIcu.IcuRequestCount);
        Assert.True(hAfterIcu.IsInIcuTreatment);
        Assert.Equal(CaseAHealthSeverity.Severe, hAfterIcu.Severity);
        Assert.Equal(50.0, hAfterIcu.HealthValue, precision: 6);

        // 8. 推进至 09:12（09:11 Health 达 80.0 触发私有 OnRecovered）：移除容量影响、关闭 ICU，且 Work 仍不倒算。
        AdvanceReceipt advRecover = mainRuntime.AdvanceTo(Time0900 + TimeSpan.FromMinutes(12));
        Assert.Equal(ExecutionStopReason.Completed, advRecover.StopReason);

        StateSnapshot snapRecovered = mainRuntime.GetSnapshot();
        Assert.Equal(CaseAHealthSeverity.Normal, snapRecovered.Read(mainScenario.HealthKey).Severity);
        Assert.False(snapRecovered.Read(mainScenario.HealthKey).KnownSevere);
        Assert.Equal(100.0, snapRecovered.Read(mainScenario.AttentionKey).EffectiveCapacity, precision: 6);
        Assert.DoesNotContain(mainScenario.CognitionClient.Discover().Exports, e => e.Name == "health.request_icu");
        Assert.DoesNotContain(mainScenario.EmergencyClient.Discover().Exports, e => e.Name == "health.request_icu");

        // 9. 康复后过时的 ICU 调用必须干净拒绝，不进入故障态，且 IcuRequestCount 不变。
        StructuredExecuteReceipt staleIcuCall = mainRuntime.ExecuteExport(
            mainScenario.CognitionClient,
            cogIcuDesc.Id,
            StructuredPayload.EmptyObject);
        Assert.Equal(ExecuteStatus.Rejected, staleIcuCall.Status);
        Assert.Equal(RuntimeStatus.Running, mainRuntime.Status);
        Assert.Equal(1, mainRuntime.GetSnapshot().Read(mainScenario.HealthKey).IcuRequestCount);
    }

    /// <summary>
    /// R31-L02（Case B）：完整验证职业迁移 9 步轨迹（初始待业目录、接受作家暴露写作且定义数不变、
    /// 同事务 AcceptJob+WriteNovel 成功、09:00 规划器调度 10:00 写作、09:30 辞职隐藏写作、
    /// 10:00 调度任务复核 Current 干净消费拒绝不故障、过时模型写作拒绝、切换程序员显示 WriteCode 隐藏写作、
    /// 重回作家恢复同一 ExportId 且过期认知请求不复活），并验证同根 Resign->WriteNovel 回滚与授权/可用性正交性。
    /// </summary>
    [Fact]
    public void R31_L02_CaseB_WorkProfessionTransitionsScheduledObsolescenceRollbackAndOrthogonality_ShouldPass()
    {
        using CaseBWorkScenario scenario = CaseBWorkScenarioFactory.Create(initialInstant: Time0900);
        KernelRuntime runtime = scenario.Runtime;

        int initialTxCount = runtime.TransactionDefinitionCount;
        int initialExportCount = runtime.ExportCount;

        // 步骤 1：初始待业目录不含 WriteNovel / SubmitManuscript / WriteCode；记录 N 与 ExportId。
        CapabilityCatalogSnapshot initialCatalog = scenario.ModelClient.Discover();
        string[] initialNames = initialCatalog.Exports.Select(e => e.Name).ToArray();
        Assert.Contains("work.find_job", initialNames);
        Assert.Contains("work.accept_job", initialNames);
        Assert.Contains("work.get_pending_tasks", initialNames);
        Assert.DoesNotContain("work.write_novel", initialNames);
        Assert.DoesNotContain("work.submit_manuscript", initialNames);
        Assert.DoesNotContain("work.write_code", initialNames);
        Assert.True(scenario.WriteNovelExportId.IsValid);

        // 授权 vs 可用性正交性（维度 1）：Planner 拥有静态授权，但待业状态下因动态不可用而无法发现/调用。
        Assert.DoesNotContain(scenario.PlannerClient.Discover().Exports, e => e.Name == "work.write_novel");
        Assert.Equal(
            ExecuteStatus.Rejected,
            runtime.ExecuteExport(scenario.PlannerClient, scenario.WriteNovelExportId, StructuredPayload.FromJson("{\"chapterTitle\":\"TooEarly\"}")).Status);

        // 步骤 3（提前从待业验证同事务正向联动）：同根 AcceptJob(Writer) + WriteNovel 在同一事务草稿中原子成功！
        ExecuteReceipt<Unit> atomicAcceptAndWrite = runtime.Execute(
            scenario.WorkOwnerClient,
            scenario.AcceptWriterThenWriteNovelTx,
            Unit.Value);
        Assert.Equal(ExecuteStatus.Committed, atomicAcceptAndWrite.Status);
        Assert.Equal(WorkProfession.Writer, runtime.GetSnapshot().Read(scenario.WorkKey).Profession);
        Assert.Equal(1, runtime.GetSnapshot().Read(scenario.WorkKey).NovelsWritten);

        // 先辞职回到待业以按顺序执行步骤 2 单独 AcceptJob(Writer) 暴露验证。
        Assert.Equal(
            ExecuteStatus.Committed,
            runtime.ExecuteExport(scenario.ModelClient, "work.resign", StructuredPayload.EmptyObject).Status);
        Assert.Equal(WorkProfession.Unemployed, runtime.GetSnapshot().Read(scenario.WorkKey).Profession);

        // 步骤 2：AcceptJob(Writer) 暴露 WriteNovel 与 SubmitManuscript，定义总数 N 与导出数保持恒定。
        Assert.Equal(
            ExecuteStatus.Committed,
            runtime.ExecuteExport(scenario.ModelClient, "work.accept_job", StructuredPayload.FromJson("{\"targetProfession\":\"Writer\"}")).Status);

        CapabilityCatalogSnapshot writerCatalog = scenario.ModelClient.Discover();
        ExportDescriptor writeNovelDesc1 = Assert.Single(writerCatalog.Exports, e => e.Name == "work.write_novel");
        Assert.Equal(scenario.WriteNovelExportId, writeNovelDesc1.Id);
        Assert.Contains(writerCatalog.Exports, e => e.Name == "work.submit_manuscript");
        Assert.DoesNotContain(writerCatalog.Exports, e => e.Name == "work.write_code");
        Assert.Equal(initialTxCount, runtime.TransactionDefinitionCount);
        Assert.Equal(initialExportCount, runtime.ExportCount);

        // 授权 vs 可用性正交性（维度 2）：此时 WriteNovel 动态可用，但仅具只读授权的 Observer 依然不可发现且不可调用！
        ExportDescriptor obsOnly = Assert.Single(scenario.ReadOnlyObserverClient.Discover().Exports);
        Assert.Equal("work.get_pending_tasks", obsOnly.Name);
        Assert.Equal(
            ExecuteStatus.Rejected,
            runtime.ExecuteExport(scenario.ReadOnlyObserverClient, writeNovelDesc1.Id, StructuredPayload.FromJson("{\"chapterTitle\":\"Unauthorized\"}")).Status);

        // 同根回滚反例：在 Writer 状态下执行 Resign -> WriteNovel，第二步在 Current 不可用拒绝并整根回滚 Resign！
        ExecuteReceipt<Unit> resignThenWriteRollback = runtime.Execute(
            scenario.WorkOwnerClient,
            scenario.ResignThenWriteNovelTx,
            Unit.Value);
        Assert.Equal(ExecuteStatus.Rejected, resignThenWriteRollback.Status);
        Assert.Equal(RuntimeStatus.Running, runtime.Status);
        Assert.Equal(WorkProfession.Writer, runtime.GetSnapshot().Read(scenario.WorkKey).Profession);
        Assert.Equal(1, runtime.GetSnapshot().Read(scenario.WorkKey).NovelsWritten);

        // 步骤 4：09:00 已授权规划器安排 10:00 WriteNovel，并生成一条作家认知请求（有效期 15 分钟）。
        AdmissionReceipt sched1000 = runtime.ScheduleExport(
            scenario.PlannerClient,
            writeNovelDesc1.Id,
            StructuredPayload.FromJson("{\"chapterTitle\":\"Scheduled-1000\"}"),
            Time0900 + TimeSpan.FromMinutes(60));
        Assert.Equal(AdmissionStatus.Accepted, sched1000.Status);

        ExecuteReceipt<int> cogReqCreated = runtime.Execute(
            scenario.WorkOwnerClient,
            scenario.CreateCognitiveRequestTx,
            TimeSpan.FromMinutes(15));
        Assert.Equal(ExecuteStatus.Committed, cogReqCreated.Status);

        // 步骤 5：推进至 09:30（认知请求已于 09:15 过期）并辞职 -> 写作能力立刻从目录隐藏。
        Assert.Equal(ExecutionStopReason.Completed, runtime.AdvanceTo(Time0900 + TimeSpan.FromMinutes(30)).StopReason);
        Assert.Equal(
            ExecuteStatus.Committed,
            runtime.ExecuteExport(scenario.ModelClient, "work.resign", StructuredPayload.EmptyObject).Status);
        Assert.DoesNotContain(scenario.ModelClient.Discover().Exports, e => e.Name == "work.write_novel");
        Assert.DoesNotContain(scenario.ModelClient.Discover().Exports, e => e.Name == "work.submit_manuscript");

        // 步骤 6：推进至 10:00 -> 已调度 WriteNovel 复核 Current 判定不可用，干净消费拒绝且不进入故障态！
        AdvanceReceipt adv1000 = runtime.AdvanceTo(Time0900 + TimeSpan.FromMinutes(60));
        Assert.Equal(ExecutionStopReason.Completed, adv1000.StopReason);
        Assert.Equal(RuntimeStatus.Running, runtime.Status);
        Assert.Contains(
            adv1000.Commits,
            c => c.Source == CommitSource.RejectionSettlement && c.Rejection?.Code == "CAPABILITY_UNAVAILABLE");
        Assert.Equal(1, runtime.GetSnapshot().Read(scenario.WorkKey).NovelsWritten);

        // 步骤 7：过时的外部模型 WriteNovel 调用干净拒绝，不故障。
        StructuredExecuteReceipt staleModelWrite = runtime.ExecuteExport(
            scenario.ModelClient,
            writeNovelDesc1.Id,
            StructuredPayload.FromJson("{\"chapterTitle\":\"StaleModelCall\"}"));
        Assert.Equal(ExecuteStatus.Rejected, staleModelWrite.Status);
        Assert.Equal(RuntimeStatus.Running, runtime.Status);

        // 步骤 8：AcceptJob(Programmer) 暴露 WriteCode，同时写作能力继续保持隐藏。
        Assert.Equal(
            ExecuteStatus.Committed,
            runtime.ExecuteExport(scenario.ModelClient, "work.accept_job", StructuredPayload.FromJson("{\"targetProfession\":\"Programmer\"}")).Status);

        string[] progNames = scenario.ModelClient.Discover().Exports.Select(e => e.Name).ToArray();
        Assert.Contains("work.write_code", progNames);
        Assert.DoesNotContain("work.write_novel", progNames);
        Assert.DoesNotContain("work.submit_manuscript", progNames);

        Assert.Equal(
            ExecuteStatus.Committed,
            runtime.ExecuteExport(scenario.ModelClient, "work.write_code", StructuredPayload.FromJson("{\"moduleName\":\"Kernel.Dispatch\"}")).Status);
        Assert.Equal(1, runtime.GetSnapshot().Read(scenario.WorkKey).CodeCommits);

        // 步骤 9：重新成为 Writer 恢复完全相同的 ExportId，而此前已过期的认知请求保持 Expired 绝不复活！
        Assert.Equal(
            ExecuteStatus.Committed,
            runtime.ExecuteExport(scenario.ModelClient, "work.resign", StructuredPayload.EmptyObject).Status);
        Assert.Equal(
            ExecuteStatus.Committed,
            runtime.ExecuteExport(scenario.ModelClient, "work.accept_job", StructuredPayload.FromJson("{\"targetProfession\":\"Writer\"}")).Status);

        ExportDescriptor writeNovelDesc2 = Assert.Single(
            scenario.ModelClient.Discover().Exports,
            e => e.Name == "work.write_novel");
        Assert.Equal(writeNovelDesc1.Id, writeNovelDesc2.Id);
        Assert.Equal(initialTxCount, runtime.TransactionDefinitionCount);
        Assert.Equal(initialExportCount, runtime.ExportCount);

        StructuredQueryReceipt tasksQuery = scenario.ReadOnlyObserverClient.QueryExport("work.get_pending_tasks", StructuredPayload.EmptyObject);
        Assert.Equal(QueryStatus.Succeeded, tasksQuery.Status);
        Assert.NotNull(tasksQuery.Result);
        using (JsonDocument doc = tasksQuery.Result.ParseDocument())
        {
            Assert.Equal("Writer", doc.RootElement.GetProperty("profession").GetString());
            Assert.Equal(0, doc.RootElement.GetProperty("activeCognitiveRequests").GetInt32());
            Assert.Equal(1, doc.RootElement.GetProperty("expiredCognitiveRequests").GetInt32());
        }
    }

    /// <summary>
    /// R31-L03（Case C）：通过 <see cref="BoundedKernelHost"/> 驱动 5 领域完整 09:00–09:25 轨迹与外部脚本化 LLM 闭环，
    /// 验证严格客户端隔离、09:02 封路绕行、09:05 单次原子边界提交、零 Revision 外部观测、09:07 逾期与 Travel 独立演进、
    /// 09:08 闭站升代次、09:09 过时/错代次/未授权/伪造主体/畸形载荷拒绝、09:10 Stop B 到达先于同刻超时兜底及 3 km 诊所路线、
    /// 09:16 抵达诊所启动恢复模型而非瞬移痊愈、09:22 康复关闭 ICU 且不自动恢复 Work，以及无关变化不误拒与重复回包幂等。
    /// </summary>
    [Fact]
    public async Task R31_L03_CaseC_FiveDomainTimelineScriptedLlmExternalLoopAndAllValidationGuards_ShouldPass()
    {
        // 0. 反射验证 ScriptedLlmAdapter 仅持有 RuntimeClient，绝不持有 KernelRuntime / StateSnapshot / KernelDriverLease。
        FieldInfo[] adapterFields = typeof(ScriptedLlmAdapter).GetFields(BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        Assert.Single(adapterFields);
        Assert.Equal(typeof(RuntimeClient), adapterFields[0].FieldType);
        Assert.DoesNotContain(adapterFields, f =>
            f.FieldType == typeof(KernelRuntime) ||
            f.FieldType == typeof(StateSnapshot) ||
            f.FieldType == typeof(KernelDriverLease) ||
            f.FieldType == typeof(BoundedKernelHost));

        using CaseCFiveDomainScenario scenario = CaseCFiveDomainFactory.Create(initialInstant: Time0900);
        using var host = new BoundedKernelHost(scenario.Runtime, autoDrive: true);

        // 在 09:00 仅通过宿主标准 Schedule 入口装载世界与工作定时事件，之后全程由 Step/AdvanceTo 与外部脚本化响应推进。
        Assert.Equal(AdmissionStatus.Accepted, (await host.SubmitScheduleAsync(
            scenario.WorldClient, scenario.WorldRoadClosureTx, Unit.Value, Time0900 + TimeSpan.FromMinutes(2))).Status);
        Assert.Equal(AdmissionStatus.Accepted, (await host.SubmitScheduleAsync(
            scenario.WorkClient, scenario.WorkDeadlineTx, Unit.Value, Time0900 + TimeSpan.FromMinutes(7))).Status);
        Assert.Equal(AdmissionStatus.Accepted, (await host.SubmitScheduleAsync(
            scenario.WorldClient, scenario.WorldCloseStopATx, Unit.Value, Time0900 + TimeSpan.FromMinutes(8))).Status);

        // 1. 09:00 外部 LLM 目录发现：Writer 可见、ICU 隐藏、私有回调与 attention.apply_capacity_effect 隐藏，零 Revision 递增。
        Revision rev0900 = host.GetSnapshot().Revision;
        string[] names0900 = scenario.LlmAdapter.DiscoverCapabilities().Exports.Select(e => e.Name).ToArray();
        Assert.Equal(rev0900, host.GetSnapshot().Revision);
        Assert.Contains("work.write_novel", names0900);
        Assert.Contains("travel.request_exit_at", names0900);
        Assert.Contains("cognition.submit_decision", names0900);
        Assert.DoesNotContain("health.request_icu", names0900);
        Assert.DoesNotContain("attention.apply_capacity_effect", names0900);
        Assert.DoesNotContain(names0900, n => n.Contains("private", StringComparison.OrdinalIgnoreCase));

        // 2. 推进至 09:02：道路封闭 -> Before 积分 Health=56、Work=2、Moved=2km，随后切换绕行 12 km @ 0.5 km/min。
        AdvanceReceipt adv0902 = await host.AdvanceToAsync(Time0900 + TimeSpan.FromMinutes(2));
        Assert.Equal(ExecutionStopReason.Completed, adv0902.StopReason);

        StateSnapshot snap0902 = host.GetSnapshot();
        Assert.Equal(56.0, snap0902.Read(scenario.HealthKey).HealthValue, precision: 6);
        Assert.Equal(2.0, snap0902.Read(scenario.WorkKey).Progress, precision: 6);
        Assert.True(snap0902.Read(scenario.WorldKey).RoadClosed);
        Assert.Equal(2.0, snap0902.Read(scenario.TravelKey).MovedKm, precision: 6);
        Assert.Equal(12.0, snap0902.Read(scenario.TravelKey).RemainingKm, precision: 6);
        Assert.Equal(0.5, snap0902.Read(scenario.TravelKey).SpeedKmPerMin, precision: 6);

        // 3. 推进至 09:05：单一原子边界提交！Health=50、Work=5（无倒算）、Travel=10.5km、ExecCap=40、Work 暂停、R1(09:10 超时)、ICU 开放。
        AdvanceReceipt adv0905 = await host.AdvanceToAsync(Time0900 + TimeSpan.FromMinutes(5));
        Assert.Equal(ExecutionStopReason.Completed, adv0905.StopReason);
        CommitRecord atomic0905 = Assert.Single(adv0905.Commits);
        Assert.Equal(CommitSource.TimeBoundary, atomic0905.Source);

        StateSnapshot snap0905 = host.GetSnapshot();
        Assert.Equal(50.0, snap0905.Read(scenario.HealthKey).HealthValue, precision: 6);
        Assert.Equal(CaseAHealthSeverity.Severe, snap0905.Read(scenario.HealthKey).Severity);
        Assert.True(snap0905.Read(scenario.HealthKey).KnownSevere);
        Assert.Equal(5.0, snap0905.Read(scenario.WorkKey).Progress, precision: 6);
        Assert.Equal(10.5, snap0905.Read(scenario.TravelKey).RemainingKm, precision: 6);
        Assert.Equal(40.0, snap0905.Read(scenario.AttentionKey).EffectiveCapacity.Executive, precision: 6);
        Assert.Equal(ActivityMode.Paused, snap0905.Read(scenario.AttentionKey).Activities["work"].Mode);
        CaseCCognitiveRequest r1 = Assert.Single(snap0905.Read(scenario.CognitionKey).Requests);
        Assert.Equal(1, r1.RequestId);
        Assert.Equal(CognitiveRequestStatus.Pending, r1.Status);
        Assert.Equal(Time0900 + TimeSpan.FromMinutes(10), r1.ExpiresAt);

        // 4. 09:05 外部脚本化 LLM 通过授权 Query/Discover 观测 R1、Travel 路线与 Work 截止时间（严格零 Revision 递增！）。
        Revision revBeforeLlmObserve = host.GetSnapshot().Revision;
        Assert.Contains(scenario.LlmAdapter.DiscoverCapabilities().Exports, e => e.Name == "health.request_icu");
        var (obsReqs, obsRoute, obsWork) = scenario.LlmAdapter.ObserveWorldContext();
        Assert.Equal(revBeforeLlmObserve, host.GetSnapshot().Revision);

        Assert.Single(obsReqs.PendingRequests);
        Assert.Equal(1, obsReqs.PendingRequests[0].RequestId);
        Assert.Equal(1, obsRoute.RouteGeneration);
        Assert.Contains("StopA", obsRoute.AvailableStops);
        Assert.Equal(5.0, obsWork.Progress, precision: 6);
        Assert.Equal((Time0900 + TimeSpan.FromMinutes(7)).Ticks, obsWork.DeadlineTicks);

        // 5. 推进至 09:07：Work 逾期（进度停在 5.0），而 Travel 不受 Work 暂停影响继续演进至 9.5 km！
        AdvanceReceipt adv0907 = await host.AdvanceToAsync(Time0900 + TimeSpan.FromMinutes(7));
        Assert.Equal(ExecutionStopReason.Completed, adv0907.StopReason);
        StateSnapshot snap0907 = host.GetSnapshot();
        Assert.True(snap0907.Read(scenario.WorkKey).IsOverdue);
        Assert.Equal(5.0, snap0907.Read(scenario.WorkKey).Progress, precision: 6);
        Assert.Equal(9.5, snap0907.Read(scenario.TravelKey).RemainingKm, precision: 6);

        // 6. 推进至 09:08：World 关闭 Stop A -> RouteGeneration 1->2，Stop B 距离 1 km（预测 09:10 到站）。
        AdvanceReceipt adv0908 = await host.AdvanceToAsync(Time0900 + TimeSpan.FromMinutes(8));
        Assert.Equal(ExecutionStopReason.Completed, adv0908.StopReason);
        CaseCTravelState travel0908 = host.GetSnapshot().Read(scenario.TravelKey);
        Assert.Equal(2, travel0908.RouteGeneration);
        Assert.DoesNotContain("StopA", travel0908.AvailableStops);
        Assert.Contains("StopB", travel0908.AvailableStops);
        Assert.Equal("StopB", travel0908.NextStop);
        Assert.Equal(1.0, travel0908.DistanceToNextStopKm!.Value, precision: 6);

        // 7. 推进至 09:09：宿主经 BoundedKernelHost 提交脚本化 LLM 的 R1 过时决策 travel.request_exit_at(StopA) 及全套负面校验。
        Assert.Equal(ExecutionStopReason.Completed, (await host.AdvanceToAsync(Time0900 + TimeSpan.FromMinutes(9))).StopReason);

        // 7a. 过时路线决策（Generation=1 / StopA 已关）：干净拒绝，R1 保持 Pending。
        StructuredPayload staleStopADecision = scenario.LlmAdapter.BuildDecisionPayload(
            requestId: 1,
            expectedRouteGeneration: 1,
            responseKey: "llm-r1-stale-stopA",
            actionName: "travel.request_exit_at",
            targetStop: "StopA");
        StructuredExecuteReceipt staleStopAReceipt = await host.SubmitExecuteExportAsync(
            scenario.LlmAdapter.Client,
            "cognition.submit_decision",
            staleStopADecision);
        Assert.Equal(ExecuteStatus.Rejected, staleStopAReceipt.Status);
        Assert.NotNull(staleStopAReceipt.Rejection);
        Assert.Equal("STALE_ROUTE_GENERATION", staleStopAReceipt.Rejection.Code);

        // 7b. 即便改填新代次 Generation=2 但仍请求已关闭站点 StopA，亦被 Travel 站点可用性干净拒绝。
        StructuredPayload closedStopADecision = scenario.LlmAdapter.BuildDecisionPayload(
            requestId: 1,
            expectedRouteGeneration: 2,
            responseKey: "llm-r1-closed-stopA",
            actionName: "travel.request_exit_at",
            targetStop: "StopA");
        StructuredExecuteReceipt closedStopAReceipt = await host.SubmitExecuteExportAsync(
            scenario.LlmAdapter.Client,
            "cognition.submit_decision",
            closedStopADecision);
        Assert.Equal(ExecuteStatus.Rejected, closedStopAReceipt.Status);

        // 7c. 错误代次（Generation=99）干净拒绝。
        StructuredExecuteReceipt wrongGenReceipt = await host.SubmitExecuteExportAsync(
            scenario.LlmAdapter.Client,
            "cognition.submit_decision",
            scenario.LlmAdapter.BuildDecisionPayload(1, expectedRouteGeneration: 99, "llm-r1-wrong-gen", "ack"));
        Assert.Equal(ExecuteStatus.Rejected, wrongGenReceipt.Status);

        // 7d. 未授权工具（直接调用 attention.apply_capacity_effect 或经决策请求调用未授权工具）全部拒绝。
        StructuredExecuteReceipt unauthDirect = await host.SubmitExecuteExportAsync(
            scenario.LlmAdapter.Client,
            "attention.apply_capacity_effect",
            StructuredPayload.FromJson("{\"effectKey\":\"spoof\",\"executiveDelta\":999,\"auditoryDelta\":0,\"locomotionDelta\":0}"));
        Assert.Equal(ExecuteStatus.Rejected, unauthDirect.Status);

        StructuredExecuteReceipt unauthViaDecision = await host.SubmitExecuteExportAsync(
            scenario.LlmAdapter.Client,
            "cognition.submit_decision",
            scenario.LlmAdapter.BuildDecisionPayload(1, expectedRouteGeneration: 2, "llm-r1-unauth-tool", "attention.apply_capacity_effect"));
        Assert.Equal(ExecuteStatus.Rejected, unauthViaDecision.Status);

        // 7e. 伪造所有者属性（额外未知字段 claimedOwner）与畸形结构化参数均被 Schema 拦截拒绝。
        StructuredExecuteReceipt spoofedOwnerReceipt = await host.SubmitExecuteExportAsync(
            scenario.LlmAdapter.Client,
            "cognition.submit_decision",
            StructuredPayload.FromJson("{\"requestId\":1,\"expectedRouteGeneration\":2,\"responseKey\":\"spoof\",\"actionName\":\"ack\",\"claimedOwner\":\"health\"}"));
        Assert.Equal(ExecuteStatus.Rejected, spoofedOwnerReceipt.Status);

        StructuredExecuteReceipt invalidArgsReceipt = await host.SubmitExecuteExportAsync(
            scenario.LlmAdapter.Client,
            "cognition.submit_decision",
            StructuredPayload.FromJson("{\"requestId\":\"not-an-int\",\"expectedRouteGeneration\":2}"));
        Assert.Equal(ExecuteStatus.Rejected, invalidArgsReceipt.Status);

        Assert.Equal(RuntimeStatus.Running, host.Status);
        Assert.Equal(CognitiveRequestStatus.Pending, host.GetSnapshot().Read(scenario.CognitionKey).Requests[0].Status);

        // 8. 推进至 09:10：Stop B 到站预测先执行（CommitSource.TimeBoundary），紧接着同刻 Cognition 超时兜底执行（CommitSource.ScheduledWork）！
        AdvanceReceipt adv0910 = await host.AdvanceToAsync(Time0900 + TimeSpan.FromMinutes(10));
        Assert.Equal(ExecutionStopReason.Completed, adv0910.StopReason);
        Assert.Equal(2, adv0910.Commits.Count);
        Assert.Equal(CommitSource.TimeBoundary, adv0910.Commits[0].Source);
        Assert.Equal(Time0900 + TimeSpan.FromMinutes(10), adv0910.Commits[0].Instant);
        Assert.Equal(CommitSource.ScheduledWork, adv0910.Commits[1].Source);
        Assert.Equal(Time0900 + TimeSpan.FromMinutes(10), adv0910.Commits[1].Instant);

        StateSnapshot snap0910 = host.GetSnapshot();
        CaseCTravelState travel0910 = snap0910.Read(scenario.TravelKey);
        CaseCCognitionState cog0910 = snap0910.Read(scenario.CognitionKey);
        CaseCHealthState health0910 = snap0910.Read(scenario.HealthKey);

        Assert.Equal(Time0900 + TimeSpan.FromMinutes(10), travel0910.StopBArrivedAt);
        Assert.Single(cog0910.TimeoutAuditLog);
        Assert.Contains("location=StopB:stopB_already_arrived=True", cog0910.TimeoutAuditLog[0], StringComparison.Ordinal);
        Assert.Equal(CognitiveRequestStatus.TimedOutFallback, cog0910.Requests[0].Status);
        Assert.Equal(1, cog0910.FallbackCount);

        // 确定性兜底创建临床请求并启动 3 km @ 0.5 km/min 真实路程（严禁瞬移到诊所！）。
        Assert.Equal(1, health0910.IcuRequestCount);
        Assert.Equal(TravelPhase.EnRouteToClinic, travel0910.Phase);
        Assert.Equal("EnRouteToClinic", travel0910.Location);
        Assert.Equal("Clinic", travel0910.Destination);
        Assert.Equal(3.0, travel0910.RemainingKm, precision: 6);
        Assert.Equal(0.5, travel0910.SpeedKmPerMin, precision: 6);

        // 过期响应验证：09:10 超时兜底后再提交 R1 决策必须干净拒绝 REQUEST_EXPIRED。
        StructuredExecuteReceipt expiredR1Receipt = await host.SubmitExecuteExportAsync(
            scenario.LlmAdapter.Client,
            "cognition.submit_decision",
            scenario.LlmAdapter.BuildDecisionPayload(1, expectedRouteGeneration: 2, "llm-r1-late", "ack"));
        Assert.Equal(ExecuteStatus.Rejected, expiredR1Receipt.Status);
        Assert.NotNull(expiredR1Receipt.Rejection);
        Assert.Equal("REQUEST_EXPIRED", expiredR1Receipt.Rejection.Code);

        // 9. 推进至 09:16：Travel 自主预测抵达诊所 -> 更新位置与活动并启动恢复模型（绝不瞬间把 Health 设为 100！）。
        AdvanceReceipt adv0916 = await host.AdvanceToAsync(Time0900 + TimeSpan.FromMinutes(16));
        Assert.Equal(ExecutionStopReason.Completed, adv0916.StopReason);

        StateSnapshot snap0916 = host.GetSnapshot();
        CaseCTravelState travel0916 = snap0916.Read(scenario.TravelKey);
        CaseCHealthState health0916 = snap0916.Read(scenario.HealthKey);
        CaseCAttentionBehaviorState att0916 = snap0916.Read(scenario.AttentionKey);

        Assert.Equal(TravelPhase.ArrivedAtClinic, travel0916.Phase);
        Assert.Equal("Clinic", travel0916.Location);
        Assert.Equal(Time0900 + TimeSpan.FromMinutes(16), travel0916.ClinicArrivedAt);
        Assert.Equal(ActivityMode.Completed, att0916.Activities["commute"].Mode);
        Assert.Equal(ActivityMode.Active, att0916.Activities["clinic_treatment"].Mode);
        Assert.True(health0916.IsRecoveringAtClinic);
        Assert.Equal(50.0, health0916.HealthValue, precision: 6);
        Assert.NotEqual(100.0, health0916.HealthValue);

        // 10. 推进至 09:25：09:22 康复预测触发 -> 移除容量影响、关闭 ICU；Work 绝不被内核自动恢复！
        AdvanceReceipt adv0925 = await host.AdvanceToAsync(Time0900 + TimeSpan.FromMinutes(25));
        Assert.Equal(ExecutionStopReason.Completed, adv0925.StopReason);

        StateSnapshot snap0925 = host.GetSnapshot();
        CaseCHealthState health0925 = snap0925.Read(scenario.HealthKey);
        CaseCAttentionBehaviorState att0925 = snap0925.Read(scenario.AttentionKey);

        Assert.Equal(CaseAHealthSeverity.Normal, health0925.Severity);
        Assert.Equal(Time0900 + TimeSpan.FromMinutes(22), health0925.RecoveredAt);
        Assert.Equal(100.0, att0925.EffectiveCapacity.Executive, precision: 6);
        Assert.DoesNotContain(scenario.LlmAdapter.DiscoverCapabilities().Exports, e => e.Name == "health.request_icu");
        Assert.Equal(ActivityMode.Paused, att0925.Activities["work"].Mode);
        Assert.Equal(0.0, att0925.Activities["work"].Allocated.Executive, precision: 6);
        Assert.Equal(5.0, snap0925.Read(scenario.WorkKey).Progress, precision: 6);

        // 11. 验证无关状态变化绝不使合法决策失效，以及同一 ResponseKey 重复提交保持幂等。
        Assert.Equal(ExecuteStatus.Committed, (await host.SubmitExecuteAsync(
            scenario.PerceptionClient, scenario.SubmitAdvisoryStimulusTx, "post-recovery-check")).Status);
        Assert.Equal(ExecuteStatus.Committed, (await host.SubmitExecuteAsync(
            scenario.WorldClient, scenario.WorldAmbientWeatherTx, Unit.Value)).Status);
        Assert.Equal(1, host.GetSnapshot().Read(scenario.WorldKey).AmbientWeatherTick);

        StructuredPayload validR2Decision = scenario.LlmAdapter.BuildDecisionPayload(
            requestId: 2,
            expectedRouteGeneration: 2,
            responseKey: "llm-r2-valid",
            actionName: "ack");

        StructuredExecuteReceipt r2First = await host.SubmitExecuteExportAsync(
            scenario.LlmAdapter.Client,
            "cognition.submit_decision",
            validR2Decision);
        Assert.Equal(ExecuteStatus.Committed, r2First.Status);
        Assert.NotNull(r2First.Result);
        Assert.Contains("accepted:ack", r2First.Result.RawJson, StringComparison.Ordinal);

        StructuredExecuteReceipt r2Duplicate = await host.SubmitExecuteExportAsync(
            scenario.LlmAdapter.Client,
            "cognition.submit_decision",
            validR2Decision);
        Assert.Equal(ExecuteStatus.Committed, r2Duplicate.Status);
        Assert.NotNull(r2Duplicate.Result);
        Assert.Contains("duplicate-idempotent", r2Duplicate.Result.RawJson, StringComparison.Ordinal);

        await host.CloseAsync();
    }

    /// <summary>
    /// R31-L04（插件可扩展性）：在不修改 Kernel、Health、Work、Travel、World 或 Cognition 任何分支的前提下
    /// 外挂独立 <c>FishingPlugin</c>，验证其能力通过完全相同的通用目录动态发现、条件显隐、结构化调用与只读查询。
    /// </summary>
    [Fact]
    public async Task R31_L04_FishingPlugin_ShouldBeDiscoverableAndInvocableViaSameGenericCatalogWithoutCoreChanges()
    {
        using CaseCFiveDomainScenario scenario = CaseCFiveDomainFactory.Create(
            initialInstant: Time0900,
            pluginInstallers: [FishingPlugin.Install]);

        int txCount = scenario.Runtime.TransactionDefinitionCount;
        int exportCount = scenario.Runtime.ExportCount;

        using var host = new BoundedKernelHost(scenario.Runtime, autoDrive: true);

        // 1. 初始未到达河边：通用目录可见 fishing.arrive_at_river 与 fishing.get_status，动态隐藏 fishing.cast_line。
        string[] initialExports = scenario.LlmAdapter.DiscoverCapabilities().Exports.Select(e => e.Name).ToArray();
        Assert.Contains("fishing.arrive_at_river", initialExports);
        Assert.Contains("fishing.get_status", initialExports);
        Assert.DoesNotContain("fishing.cast_line", initialExports);

        // 未到河边时尝试抛竿被干净拒绝且不故障。
        StructuredExecuteReceipt earlyCast = await host.SubmitExecuteExportAsync(
            scenario.LlmAdapter.Client,
            "fishing.cast_line",
            StructuredPayload.EmptyObject);
        Assert.Equal(ExecuteStatus.Rejected, earlyCast.Status);
        Assert.Equal(RuntimeStatus.Running, host.Status);

        // 2. 通过通用导出入口抵达河边 -> fishing.cast_line 动态暴露，定义数与导出数恒定不变。
        StructuredExecuteReceipt arriveReceipt = await host.SubmitExecuteExportAsync(
            scenario.LlmAdapter.Client,
            "fishing.arrive_at_river",
            StructuredPayload.EmptyObject);
        Assert.Equal(ExecuteStatus.Committed, arriveReceipt.Status);

        ExportDescriptor castDesc = Assert.Single(
            scenario.LlmAdapter.DiscoverCapabilities().Exports,
            e => e.Name == "fishing.cast_line");
        Assert.Equal(txCount, scenario.Runtime.TransactionDefinitionCount);
        Assert.Equal(exportCount, scenario.Runtime.ExportCount);

        // 3. 通过通用导出执行抛竿并通过只读查询读取最新状态（查询零版本号递增）。
        StructuredExecuteReceipt castReceipt = await host.SubmitExecuteExportAsync(
            scenario.LlmAdapter.Client,
            castDesc.Id,
            StructuredPayload.EmptyObject);
        Assert.Equal(ExecuteStatus.Committed, castReceipt.Status);
        Assert.NotNull(castReceipt.Result);
        using (JsonDocument resDoc = castReceipt.Result.ParseDocument())
        {
            Assert.Equal(1, resDoc.RootElement.GetProperty("fishCaught").GetInt32());
        }

        Revision revBeforeQuery = host.GetSnapshot().Revision;
        StructuredQueryReceipt statusQuery = scenario.LlmAdapter.Client.QueryExport("fishing.get_status", StructuredPayload.EmptyObject);
        Assert.Equal(QueryStatus.Succeeded, statusQuery.Status);
        Assert.Equal(revBeforeQuery, host.GetSnapshot().Revision);
        Assert.NotNull(statusQuery.Result);
        using (JsonDocument statusDoc = statusQuery.Result.ParseDocument())
        {
            Assert.True(statusDoc.RootElement.GetProperty("hasRod").GetBoolean());
            Assert.True(statusDoc.RootElement.GetProperty("isAtRiver").GetBoolean());
            Assert.Equal(1, statusDoc.RootElement.GetProperty("fishCaught").GetInt32());
        }

        await host.CloseAsync();
    }
}
