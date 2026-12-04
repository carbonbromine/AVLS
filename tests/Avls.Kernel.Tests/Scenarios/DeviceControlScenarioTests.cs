// ============================================================================
// 模块分层：Test - Layer 1 参考场景验收测试（Avls.Kernel.Tests.Scenarios）
// 文件职责：验证指导 §9.1 基线自主轨迹、F11 分段推进等价性、F12 确定性重放与跨文化一致性、
//           §9.2/F13/SP05 迟到外部结果局部版本前提与幂等拒绝，以及 §9.3/F14 磨损扩展证明。
// ============================================================================

using System.Globalization;
using System.Text;
using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Tests.Scenarios;

/// <summary>
/// 针对非人生设备控制（Device Control）参考应用的 Layer 1 端到端场景验收测试。
/// </summary>
public sealed class DeviceControlScenarioTests
{
    private static readonly RuntimeId FixedReplayRuntimeId =
        new(new Guid("11111111-2222-3333-4444-555555555555"));

    /// <summary>
    /// 验证 §9.1 基线自主轨迹：仅提交 T=12 与 T=18 两条外部容量命令并单次推进至 T=24，
    /// 运行时自主完成 T=10 过热冷却、T=15 候选回退、T=18 R06 自动恢复与 T=23 再次过热，
    /// 且 T=15 被拒候选零事实泄漏、逃逸 <see cref="WorkId"/> 满足 R01 防 ABA 语义。
    /// </summary>
    [Fact]
    public void BaselineAutonomousTrajectory_MatchesReferenceSpecification()
    {
        using var model = DeviceControlModel.Create();

        var admit12 = model.Runtime.SubmitCommand(model.SetCapacityCommand, 50, DeviceControlModel.Minute(12));
        var admit18 = model.Runtime.SubmitCommand(model.SetCapacityCommand, 100, DeviceControlModel.Minute(18));
        Assert.True(admit12.IsAdmitted);
        Assert.True(admit18.IsAdmitted);

        var receipt = model.Runtime.AdvanceTo(DeviceControlModel.Minute(24));

        Assert.Equal(AdvanceStatus.Completed, receipt.Status);
        Assert.Equal(DeviceControlModel.Minute(24), receipt.EndInstant);
        Assert.Equal(RuntimeStatus.Running, model.Runtime.Status);

        var finalState = model.ReadState();
        Assert.Equal(38, finalState.Temperature);
        Assert.Equal(45, finalState.Output);
        Assert.Equal(DeviceMode.Cooling, finalState.Mode);
        Assert.Equal(20, finalState.Allocation);
        Assert.Equal(100, finalState.Capacity);

        // 核对关键决策时刻 10、15、18、23 的模式切换事实及因果原因。
        var modeFacts = receipt.Commits
            .SelectMany(c => c.Facts.Select(f => (c.Instant, Fact: f)))
            .Where(x => x.Fact.Name.Value == "mode_changed")
            .Select(x => (x.Instant, Payload: x.Fact.ReadPayload<ModeChangedPayload>()))
            .ToList();

        Assert.Equal(4, modeFacts.Count);
        Assert.Equal((DeviceControlModel.Minute(10), DeviceMode.Processing, DeviceMode.Cooling, "overheat"),
            (modeFacts[0].Instant, modeFacts[0].Payload.From, modeFacts[0].Payload.To, modeFacts[0].Payload.Reason));
        Assert.Equal((DeviceControlModel.Minute(15), DeviceMode.Cooling, DeviceMode.Idle, "resume_fallback_idle"),
            (modeFacts[1].Instant, modeFacts[1].Payload.From, modeFacts[1].Payload.To, modeFacts[1].Payload.Reason));
        Assert.Equal((DeviceControlModel.Minute(18), DeviceMode.Idle, DeviceMode.Processing, "resume_accepted"),
            (modeFacts[2].Instant, modeFacts[2].Payload.From, modeFacts[2].Payload.To, modeFacts[2].Payload.Reason));
        Assert.Equal((DeviceControlModel.Minute(23), DeviceMode.Processing, DeviceMode.Cooling, "overheat"),
            (modeFacts[3].Instant, modeFacts[3].Payload.From, modeFacts[3].Payload.To, modeFacts[3].Payload.Reason));

        // 核对 T=15 被拒候选零 ResumeAttemptCandidateFact 泄漏（而 T=18 成功候选正常提交了 1 条）。
        var resumeAttemptFacts = receipt.Commits
            .SelectMany(c => c.Facts.Select(f => (c.Instant, Fact: f)))
            .Where(x => x.Fact.Name.Value == "resume_attempt_candidate")
            .ToList();
        Assert.DoesNotContain(resumeAttemptFacts, x => x.Instant == DeviceControlModel.Minute(15));
        var acceptedAttempt = Assert.Single(resumeAttemptFacts);
        Assert.Equal(DeviceControlModel.Minute(18), acceptedAttempt.Instant);
        Assert.Equal(80, acceptedAttempt.Fact.ReadPayload<ResumeAttemptPayload>().RequestedAllocation);

        // 核对临时占位定时器从未泄漏执行，且 T=15 逃逸 WorkId 彻底失效（不会误取消后续有效工作）。
        Assert.Equal(0, model.ProvisionalTimerExecutionCount);
        var escapedWorkId = Assert.Single(model.RejectedProvisionalTimers);
        Assert.True(escapedWorkId.IsValid);

        var extCancel = model.Runtime.CancelExternalWork(escapedWorkId);
        Assert.Equal(ExternalCancelStatus.NotFoundOrAlreadySettled, extCancel.Status);

        var schedReceipt = model.Runtime.SubmitCommand(model.ScheduleDeviceTimerCommand, DeviceControlModel.Minute(30));
        Assert.True(schedReceipt.IsAdmitted);
        var probeReceipt = model.Runtime.SubmitCommand(model.ProbeCancelWorkCommand, new CancelWorkProbePayload(escapedWorkId));
        Assert.True(probeReceipt.IsAdmitted);

        var probeAdvance = model.Runtime.AdvanceTo(DeviceControlModel.Minute(24));
        Assert.Equal(AdvanceStatus.Completed, probeAdvance.Status);

        var validTimerId = model.LastScheduledDeviceTimerId;
        Assert.NotNull(validTimerId);
        Assert.NotEqual(escapedWorkId, validTimerId.Value);

        var probeFact = probeAdvance.Commits
            .SelectMany(c => c.Facts)
            .Single(f => f.Name.Value == "cancel_work_probe")
            .ReadPayload<CancelWorkProbeResult>();
        Assert.Equal(escapedWorkId, probeFact.TargetWorkId);
        Assert.False(probeFact.Cancelled);
        Assert.Contains(model.Runtime.GetPendingWorkSnapshot(), w => w.Id.Equals(validTimerId.Value));
    }

    /// <summary>
    /// 验证供给容量下调导致当前模式违反配额约束时，同一原子事务内同步协作降级设备模式。
    /// </summary>
    [Fact]
    public void SetCapacity_WhenBelowCurrentModeRequirement_DowngradesAtomically()
    {
        using var model = DeviceControlModel.Create();

        // Processing(80) -> Capacity=40 -> Cooling(20)
        Assert.True(model.Runtime.SubmitCommand(model.SetCapacityCommand, 40).IsAdmitted);
        var step1 = model.Runtime.AdvanceTo(DeviceControlModel.Minute(0));
        Assert.Equal(AdvanceStatus.Completed, step1.Status);
        var s1 = model.ReadState();
        Assert.Equal(DeviceMode.Cooling, s1.Mode);
        Assert.Equal(20, s1.Allocation);
        Assert.Equal(40, s1.Capacity);

        // Cooling(20) -> Capacity=10 -> Idle(0)
        Assert.True(model.Runtime.SubmitCommand(model.SetCapacityCommand, 10).IsAdmitted);
        var step2 = model.Runtime.AdvanceTo(DeviceControlModel.Minute(0));
        Assert.Equal(AdvanceStatus.Completed, step2.Status);
        var s2 = model.ReadState();
        Assert.Equal(DeviceMode.Idle, s2.Mode);
        Assert.Equal(0, s2.Allocation);
        Assert.Equal(10, s2.Capacity);

        // 独立实例验证 Processing(80) -> Capacity=5 -> 直接降级 Idle(0)
        using var directIdleModel = DeviceControlModel.Create();
        Assert.True(directIdleModel.Runtime.SubmitCommand(directIdleModel.SetCapacityCommand, 5).IsAdmitted);
        var step3 = directIdleModel.Runtime.AdvanceTo(DeviceControlModel.Minute(0));
        Assert.Equal(AdvanceStatus.Completed, step3.Status);
        var s3 = directIdleModel.ReadState();
        Assert.Equal(DeviceMode.Idle, s3.Mode);
        Assert.Equal(0, s3.Allocation);
        Assert.Equal(5, s3.Capacity);
    }

    /// <summary>
    /// 验证 F11 分段推进等价性：单次推进至 T=24 与 1 分钟、3 分钟、7 分钟及不规则分段推进
    /// 产生完全一致的最终权威状态与语义事实序列，且纯截断边界不触发任何离散决策事实。
    /// </summary>
    [Fact]
    public void SegmentedAdvanceEquivalence_SingleVsUniformAndIrregularSplits()
    {
        var singleRun = RunWithSplits([24]);
        long[] oneMinSplits = Enumerable.Range(1, 24).Select(i => (long)i).ToArray();
        long[] threeMinSplits = [3, 6, 9, 12, 15, 18, 21, 24];
        long[] sevenMinSplits = [7, 14, 21, 24];
        long[] irregularSplits = [4, 10, 11, 15, 17, 20, 24];

        foreach (var splits in new[] { oneMinSplits, threeMinSplits, sevenMinSplits, irregularSplits })
        {
            var segmented = RunWithSplits(splits);

            Assert.Equal(38, segmented.FinalState.Temperature);
            Assert.Equal(45, segmented.FinalState.Output);
            Assert.Equal(DeviceMode.Cooling, segmented.FinalState.Mode);
            Assert.Equal(20, segmented.FinalState.Allocation);
            Assert.Equal(100, segmented.FinalState.Capacity);

            Assert.Equal(singleRun.FinalState.Temperature, segmented.FinalState.Temperature);
            Assert.Equal(singleRun.FinalState.Output, segmented.FinalState.Output);
            Assert.Equal(singleRun.FinalState.Mode, segmented.FinalState.Mode);
            Assert.Equal(singleRun.FinalState.Allocation, segmented.FinalState.Allocation);
            Assert.Equal(singleRun.FinalState.Capacity, segmented.FinalState.Capacity);
            Assert.Equal(singleRun.SemanticFacts, segmented.SemanticFacts);

            // 额外纯目标截断提交允许合法递增 Revision，但自身不得产生任何模式切换或决策事实。
            var pureTruncations = segmented.Commits.Where(c => c.IsPureTruncationBoundary).ToList();
            Assert.NotEmpty(pureTruncations);
            Assert.All(pureTruncations, commit =>
            {
                Assert.Equal(CommitKind.TimeAdvance, commit.Kind);
                Assert.Empty(commit.Facts);
            });
        }

        var oneMinRun = RunWithSplits(oneMinSplits);
        Assert.True(oneMinRun.FinalState.Revision > singleRun.FinalState.Revision);
    }

    /// <summary>
    /// 验证 F12 确定性重放：两个独立运行实例在相同固定 <see cref="RuntimeId"/>、配置、接纳顺序与推进分段下，
    /// 产生逐字节完全一致的提交轨迹。
    /// </summary>
    [Fact]
    public void DeterministicReplay_IdenticalInputsProduceByteIdenticalTrajectory()
    {
        var traceA = CaptureCanonicalBaselineTrace(FixedReplayRuntimeId);
        var traceB = CaptureCanonicalBaselineTrace(FixedReplayRuntimeId);

        Assert.Equal(Encoding.UTF8.GetBytes(traceA), Encoding.UTF8.GetBytes(traceB));
        Assert.NotEmpty(traceA);
    }

    /// <summary>
    /// 验证 F12 外部接纳顺序敏感性：改变同刻两条外部命令的接纳顺序会产生确定性不同的最终状态，
    /// 且重复执行新顺序依然完全一致。
    /// </summary>
    [Fact]
    public void DeterministicReplay_DifferentAdmissionOrderProducesExpectedDifferentTrajectory()
    {
        var orderAB = RunSameInstantCapacityPair(10, 100);
        var orderBA1 = RunSameInstantCapacityPair(100, 10);
        var orderBA2 = RunSameInstantCapacityPair(100, 10);

        // 先 10 后 100：降级 Idle 后再升至 100，R06 自动派生同刻恢复评估 -> 最终回到 Processing(80)
        Assert.Equal(100, orderAB.State.Capacity);
        Assert.Equal(DeviceMode.Processing, orderAB.State.Mode);
        Assert.Equal(80, orderAB.State.Allocation);

        // 先 100 后 10：最终停留在 Idle(0), Capacity=10
        Assert.Equal(10, orderBA1.State.Capacity);
        Assert.Equal(DeviceMode.Idle, orderBA1.State.Mode);
        Assert.Equal(0, orderBA1.State.Allocation);

        Assert.NotEqual(orderAB.Trace, orderBA1.Trace);
        Assert.Equal(orderBA1.Trace, orderBA2.Trace);
    }

    /// <summary>
    /// 验证 F12 跨文化确定性：在 <c>tr-TR</c> 与 <c>fr-FR</c> 线程文化下运行基线轨迹，
    /// 输出与 <see cref="CultureInfo.InvariantCulture"/> 完全逐字节一致。
    /// </summary>
    [Fact]
    public void DeterministicReplay_AcrossTurkishAndFrenchCultures_YieldsIdenticalOutput()
    {
        var originalCulture = CultureInfo.CurrentCulture;
        var originalUiCulture = CultureInfo.CurrentUICulture;

        try
        {
            CultureInfo.CurrentCulture = CultureInfo.InvariantCulture;
            CultureInfo.CurrentUICulture = CultureInfo.InvariantCulture;
            var invariantTrace = CaptureCanonicalBaselineTrace(FixedReplayRuntimeId);

            foreach (var cultureName in new[] { "tr-TR", "fr-FR" })
            {
                var culture = CultureInfo.GetCultureInfo(cultureName);
                CultureInfo.CurrentCulture = culture;
                CultureInfo.CurrentUICulture = culture;

                var localizedTrace = CaptureCanonicalBaselineTrace(FixedReplayRuntimeId);
                Assert.Equal(invariantTrace, localizedTrace);
            }
        }
        finally
        {
            CultureInfo.CurrentCulture = originalCulture;
            CultureInfo.CurrentUICulture = originalUiCulture;
        }
    }

    /// <summary>
    /// 验证 §9.2 / F13 / SP05 迟到外部结果处理：
    /// 场景 A：无关状态更新推高全局 Revision 后，局部前提仍匹配的迟到结果被接受；
    /// 场景 B：目标局部版本变化或请求代际更新后，迟到结果按 <see cref="CommandRejectionDisposition.SettleAndConsume"/> 拒绝且无陈旧覆盖；
    /// 场景 C：已结算请求的重复迟到结果由领域规则幂等拒绝且零状态变更。
    /// </summary>
    [Fact]
    public void LateExternalResult_HandlesUnrelatedRevisionsStalePreconditionsAndDuplicates()
    {
        using var model = DeviceControlModel.Create();

        // === 场景 A：发起 diag-1，随后无关 Thermal/Device/Supply 变更推高全局 Revision ===
        Assert.True(model.Runtime.SubmitCommand(model.IssueDiagnosticCommand, new DiagnosticIssuePayload("diag-1")).IsAdmitted);
        Assert.Equal(AdvanceStatus.Completed, model.Runtime.AdvanceTo(DeviceControlModel.Minute(0)).Status);

        var snapAtIssue = model.Runtime.GetSnapshot();
        var globalRevAtIssue = snapAtIssue.Revision;
        var diagRev1 = snapAtIssue.GetLastWriteRevision(model.DiagnosticStateKey);
        var modeRev1 = snapAtIssue.GetLastWriteRevision(model.ModeKey);

        Assert.True(model.Runtime.SubmitCommand(model.SetCapacityCommand, 90, DeviceControlModel.Minute(1)).IsAdmitted);
        Assert.True(model.Runtime.SubmitCommand(model.SetCapacityCommand, 95, DeviceControlModel.Minute(2)).IsAdmitted);
        Assert.Equal(AdvanceStatus.Completed, model.Runtime.AdvanceTo(DeviceControlModel.Minute(3)).Status);

        var snapBeforeLate = model.Runtime.GetSnapshot();
        Assert.True(snapBeforeLate.Revision > globalRevAtIssue);
        Assert.Equal(26, snapBeforeLate.Read(model.TemperatureKey));
        Assert.Equal(9, snapBeforeLate.Read(model.OutputKey));
        Assert.Equal(95, snapBeforeLate.Read(model.CapacityKey));
        Assert.Equal(diagRev1, snapBeforeLate.GetLastWriteRevision(model.DiagnosticStateKey));
        Assert.Equal(modeRev1, snapBeforeLate.GetLastWriteRevision(model.ModeKey));

        var lateAdmitA = model.Runtime.SubmitCommand(
            model.SubmitDiagnosticResultCommand,
            new DiagnosticResultPayload("diag-1", 1, "healthy-after-unrelated-writes"),
            preconditions:
            [
                new StatePrecondition(model.DiagnosticStateKey.Id, diagRev1),
                new StatePrecondition(model.ModeKey.Id, modeRev1),
            ]);
        Assert.True(lateAdmitA.IsAdmitted);

        var advA = model.Runtime.AdvanceTo(DeviceControlModel.Minute(3));
        Assert.Equal(AdvanceStatus.Completed, advA.Status);
        var commitA = Assert.Single(advA.Commits);
        Assert.Equal(CommitKind.WorkExecution, commitA.Kind);

        var settledA = model.Runtime.GetSnapshot().Read(model.DiagnosticStateKey);
        Assert.True(settledA.IsSettled);
        Assert.False(settledA.IsPending);
        Assert.Equal("healthy-after-unrelated-writes", settledA.LastSummary);

        // 验证 Codec 隔离：篡改外部读出的可变 Notes 列表不影响权威快照。
        settledA.Notes.Add("external-tamper");
        Assert.DoesNotContain("external-tamper", model.Runtime.GetSnapshot().Read(model.DiagnosticStateKey).Notes);

        // === 场景 B1：目标局部版本变化（T=10 过热切换 Mode）导致 StatePrecondition 冲突并终态结算 ===
        Assert.True(model.Runtime.SubmitCommand(model.IssueDiagnosticCommand, new DiagnosticIssuePayload("diag-2")).IsAdmitted);
        Assert.Equal(AdvanceStatus.Completed, model.Runtime.AdvanceTo(DeviceControlModel.Minute(3)).Status);

        var snapIssue2 = model.Runtime.GetSnapshot();
        var diagRev2 = snapIssue2.GetLastWriteRevision(model.DiagnosticStateKey);
        var modeRevBeforeOverheat = snapIssue2.GetLastWriteRevision(model.ModeKey);

        Assert.Equal(AdvanceStatus.Completed, model.Runtime.AdvanceTo(DeviceControlModel.Minute(10)).Status);
        var snapAt10 = model.Runtime.GetSnapshot();
        Assert.Equal(DeviceMode.Cooling, snapAt10.Read(model.ModeKey));
        Assert.True(snapAt10.GetLastWriteRevision(model.ModeKey) > modeRevBeforeOverheat);

        var stalePrecondAdmit = model.Runtime.SubmitCommand(
            model.SubmitDiagnosticResultCommand,
            new DiagnosticResultPayload("diag-2", 2, "stale-mode-result"),
            preconditions:
            [
                new StatePrecondition(model.DiagnosticStateKey.Id, diagRev2),
                new StatePrecondition(model.ModeKey.Id, modeRevBeforeOverheat),
            ]);
        Assert.True(stalePrecondAdmit.IsAdmitted);

        var advB1 = model.Runtime.AdvanceTo(DeviceControlModel.Minute(10));
        Assert.Equal(AdvanceStatus.Completed, advB1.Status);
        Assert.Equal(RuntimeStatus.Running, model.Runtime.Status);
        var commitB1 = Assert.Single(advB1.Commits);
        Assert.Equal(CommitKind.WorkRejectionSettlement, commitB1.Kind);
        Assert.Equal(RejectionCategory.PreconditionConflict, commitB1.Rejection!.Value.Category);
        Assert.Contains(stalePrecondAdmit.WorkId!.Value, commitB1.ConsumedWorkIds);
        Assert.Empty(commitB1.WrittenStates);

        var stateAfterB1 = model.Runtime.GetSnapshot().Read(model.DiagnosticStateKey);
        Assert.Equal("diag-2", stateAfterB1.RequestId);
        Assert.True(stateAfterB1.IsPending);
        Assert.Null(stateAfterB1.LastSummary);

        // === 场景 B2：新请求 diag-3 提升代际后，旧代际 diag-2 结果被领域规则拒绝 ===
        Assert.True(model.Runtime.SubmitCommand(model.IssueDiagnosticCommand, new DiagnosticIssuePayload("diag-3")).IsAdmitted);
        Assert.Equal(AdvanceStatus.Completed, model.Runtime.AdvanceTo(DeviceControlModel.Minute(10)).Status);
        var diagRev3 = model.Runtime.GetSnapshot().GetLastWriteRevision(model.DiagnosticStateKey);

        var staleGenAdmit = model.Runtime.SubmitCommand(
            model.SubmitDiagnosticResultCommand,
            new DiagnosticResultPayload("diag-2", 2, "stale-gen-result"));
        Assert.True(staleGenAdmit.IsAdmitted);

        var advB2 = model.Runtime.AdvanceTo(DeviceControlModel.Minute(10));
        Assert.Equal(AdvanceStatus.Completed, advB2.Status);
        var commitB2 = Assert.Single(advB2.Commits);
        Assert.Equal(CommitKind.WorkRejectionSettlement, commitB2.Kind);
        Assert.Equal("maintenance.stale_generation", commitB2.Rejection!.Value.Code);
        Assert.Equal(diagRev3, model.Runtime.GetSnapshot().GetLastWriteRevision(model.DiagnosticStateKey));

        // === 场景 C：diag-3 正常结算后，重复迟到结果幂等拒绝且零状态变更 ===
        Assert.True(model.Runtime.SubmitCommand(
            model.SubmitDiagnosticResultCommand,
            new DiagnosticResultPayload("diag-3", 3, "authoritative-gen3")).IsAdmitted);
        Assert.Equal(AdvanceStatus.Completed, model.Runtime.AdvanceTo(DeviceControlModel.Minute(10)).Status);

        var revAfterGen3Settle = model.Runtime.GetSnapshot().GetLastWriteRevision(model.DiagnosticStateKey);

        var dupAdmit = model.Runtime.SubmitCommand(
            model.SubmitDiagnosticResultCommand,
            new DiagnosticResultPayload("diag-3", 3, "duplicate-should-not-overwrite"),
            preconditions: [new StatePrecondition(model.DiagnosticStateKey.Id, revAfterGen3Settle)]);
        Assert.True(dupAdmit.IsAdmitted);

        var advC = model.Runtime.AdvanceTo(DeviceControlModel.Minute(10));
        Assert.Equal(AdvanceStatus.Completed, advC.Status);
        var commitC = Assert.Single(advC.Commits);
        Assert.Equal(CommitKind.WorkRejectionSettlement, commitC.Kind);
        Assert.Equal("maintenance.duplicate_result", commitC.Rejection!.Value.Code);
        Assert.Empty(commitC.WrittenStates);

        var finalDiagSnap = model.Runtime.GetSnapshot();
        Assert.Equal(revAfterGen3Settle, finalDiagSnap.GetLastWriteRevision(model.DiagnosticStateKey));
        Assert.Equal("authoritative-gen3", finalDiagSnap.Read(model.DiagnosticStateKey).LastSummary);
    }

    /// <summary>
    /// 验证 §9.3 / F14 磨损扩展证明：在不修改任何 Layer 0 / Layer 1 生产代码的前提下，
    /// 仅在装配层挂载第五个独立所有者 <c>wear</c>，在相同外部输入下于 T=20 自主触发维护，
    /// 显著改变 T=24（及 T=25）运行轨迹。
    /// </summary>
    [Fact]
    public void WearExtension_TriggersAutonomousMaintenanceAtMinute20_WithoutKernelChanges()
    {
        using var baseline = DeviceControlModel.Create(enableWearExtension: false);
        using var extended = DeviceControlModel.Create(enableWearExtension: true);

        Assert.False(baseline.HasWearExtension);
        Assert.True(extended.HasWearExtension);
        Assert.NotNull(extended.WearUnitsKey);

        foreach (var model in new[] { baseline, extended })
        {
            Assert.True(model.Runtime.SubmitCommand(model.SetCapacityCommand, 50, DeviceControlModel.Minute(12)).IsAdmitted);
            Assert.True(model.Runtime.SubmitCommand(model.SetCapacityCommand, 100, DeviceControlModel.Minute(18)).IsAdmitted);
        }

        var baseReceipt24 = baseline.Runtime.AdvanceTo(DeviceControlModel.Minute(24));
        var extReceipt24 = extended.Runtime.AdvanceTo(DeviceControlModel.Minute(24));

        Assert.Equal(AdvanceStatus.Completed, baseReceipt24.Status);
        Assert.Equal(AdvanceStatus.Completed, extReceipt24.Status);

        var base24 = baseline.ReadState();
        var ext24 = extended.ReadState();

        // 基线 T=24：Temp=38, Output=45, Cooling(20)
        Assert.Equal(38, base24.Temperature);
        Assert.Equal(45, base24.Output);
        Assert.Equal(DeviceMode.Cooling, base24.Mode);
        Assert.Equal(20, base24.Allocation);
        Assert.Null(base24.WearUnits);

        // 磨损扩展 T=24：[0,10) 10min + [18,20) 2min -> T=20 Wear=12 维护 2min -> T=22 复位 0 并恢复加工 -> [22,24) +2min
        Assert.Equal(38, ext24.Temperature);
        Assert.Equal(42, ext24.Output);
        Assert.Equal(DeviceMode.Processing, ext24.Mode);
        Assert.Equal(80, ext24.Allocation);
        Assert.Equal(2, ext24.WearUnits);

        var maintFacts = extReceipt24.Commits
            .SelectMany(c => c.Facts)
            .Where(f => f.Name.Value == "maintenance_triggered")
            .Select(f => f.ReadPayload<MaintenanceEventPayload>())
            .ToList();

        Assert.Equal(2, maintFacts.Count);
        Assert.Equal(new MaintenanceEventPayload(DeviceControlModel.Minute(20), 12, "triggered"), maintFacts[0]);
        Assert.Equal(new MaintenanceEventPayload(DeviceControlModel.Minute(22), 0, "completed"), maintFacts[1]);

        // T=20 维护推迟了第二次过热，扩展轨迹在 T=23 无 overheat 事实；继续推进至 T=25 时温度也明显分叉。
        var extOverheats = extReceipt24.Commits
            .SelectMany(c => c.Facts)
            .Where(f => f.Name.Value == "mode_changed")
            .Select(f => f.ReadPayload<ModeChangedPayload>())
            .Where(p => p.Reason == "overheat")
            .ToList();
        Assert.Single(extOverheats);
        Assert.Equal(DeviceControlModel.Minute(10), extOverheats[0].Instant);

        Assert.Equal(AdvanceStatus.Completed, baseline.Runtime.AdvanceTo(DeviceControlModel.Minute(25)).Status);
        Assert.Equal(AdvanceStatus.Completed, extended.Runtime.AdvanceTo(DeviceControlModel.Minute(25)).Status);
        Assert.Equal(36, baseline.ReadState().Temperature);
        Assert.Equal(40, extended.ReadState().Temperature);
        Assert.Equal(3, extended.ReadState().WearUnits);
    }

    private static (DeviceStateSummary FinalState, List<CommitRecord> Commits, List<string> SemanticFacts) RunWithSplits(
        long[] targetMinutes)
    {
        using var model = DeviceControlModel.Create();
        Assert.True(model.Runtime.SubmitCommand(model.SetCapacityCommand, 50, DeviceControlModel.Minute(12)).IsAdmitted);
        Assert.True(model.Runtime.SubmitCommand(model.SetCapacityCommand, 100, DeviceControlModel.Minute(18)).IsAdmitted);

        var allCommits = new List<CommitRecord>();
        foreach (var minute in targetMinutes)
        {
            var r = model.Runtime.AdvanceTo(DeviceControlModel.Minute(minute));
            Assert.Equal(AdvanceStatus.Completed, r.Status);
            allCommits.AddRange(r.Commits);
        }

        var facts = allCommits
            .SelectMany(c => c.Facts.Select(f => FormatSemanticFact(c.Instant, f)))
            .ToList();

        return (model.ReadState(), allCommits, facts);
    }

    private static string CaptureCanonicalBaselineTrace(RuntimeId runtimeId)
    {
        var options = new RuntimeOptions { RuntimeId = runtimeId };
        using var model = DeviceControlModel.Create(options);

        var commits = new List<CommitRecord>();
        var a1 = model.Runtime.SubmitCommand(model.SetCapacityCommand, 50, DeviceControlModel.Minute(12));
        var a2 = model.Runtime.SubmitCommand(model.SetCapacityCommand, 100, DeviceControlModel.Minute(18));
        commits.Add(a1.Commit!);
        commits.Add(a2.Commit!);

        var adv = model.Runtime.AdvanceTo(DeviceControlModel.Minute(24));
        Assert.Equal(AdvanceStatus.Completed, adv.Status);
        commits.AddRange(adv.Commits);

        return FormatCommitTrace(commits);
    }

    private static (DeviceStateSummary State, string Trace) RunSameInstantCapacityPair(int firstCapacity, int secondCapacity)
    {
        var options = new RuntimeOptions { RuntimeId = FixedReplayRuntimeId };
        using var model = DeviceControlModel.Create(options);

        var commits = new List<CommitRecord>();
        commits.Add(model.Runtime.SubmitCommand(model.SetCapacityCommand, firstCapacity).Commit!);
        commits.Add(model.Runtime.SubmitCommand(model.SetCapacityCommand, secondCapacity).Commit!);

        var adv = model.Runtime.AdvanceTo(DeviceControlModel.Minute(0));
        Assert.Equal(AdvanceStatus.Completed, adv.Status);
        commits.AddRange(adv.Commits);

        return (model.ReadState(), FormatCommitTrace(commits));
    }

    private static string FormatCommitTrace(IEnumerable<CommitRecord> commits)
    {
        var sb = new StringBuilder();
        foreach (var c in commits)
        {
            var written = string.Join(",", c.WrittenStates.Select(s => string.Create(CultureInfo.InvariantCulture, $"{s.Owner.Name}.{s.Name}")));
            var facts = string.Join(";", c.Facts.Select(f => FormatSemanticFact(c.Instant, f)));
            var sources = string.Join(",", c.BoundarySourceTags);
            sb.AppendLine(string.Create(
                CultureInfo.InvariantCulture,
                $"rev={c.Revision}|prev={c.PreviousInstant}|now={c.Instant}|kind={c.Kind}|trunc={c.IsPureTruncationBoundary}|src=[{sources}]|w=[{written}]|f=[{facts}]"));
        }

        return sb.ToString();
    }

    private static string FormatSemanticFact(LogicalInstant instant, CommittedFact fact)
    {
        var payload = fact.Name.Value switch
        {
            "mode_changed" => FormatModeChanged(fact.ReadPayload<ModeChangedPayload>()),
            "resume_attempt_candidate" => string.Create(
                CultureInfo.InvariantCulture,
                $"req={fact.ReadPayload<ResumeAttemptPayload>().RequestedAllocation}"),
            "maintenance_triggered" => FormatMaintenance(fact.ReadPayload<MaintenanceEventPayload>()),
            _ => fact.PayloadType.Name,
        };

        return string.Create(CultureInfo.InvariantCulture, $"{instant.Ticks}:{fact.Namespace}/{fact.Name}:{payload}");
    }

    private static string FormatModeChanged(ModeChangedPayload p) =>
        string.Create(CultureInfo.InvariantCulture, $"{p.From}->{p.To}({p.Reason})");

    private static string FormatMaintenance(MaintenanceEventPayload p) =>
        string.Create(CultureInfo.InvariantCulture, $"{p.Kind}:wear={p.WearUnits}");
}
