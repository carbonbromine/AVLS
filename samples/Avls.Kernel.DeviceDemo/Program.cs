// ============================================================================
// 模块分层：Sample - 非人生设备控制参考应用（Avls.Kernel.DeviceDemo）
// 文件职责：独立控制台参考示例，严格仅引用 Avls.Kernel 公开 L0/L1 API，依次运行并校验
//           §9.1 基线自主轨迹（T=0..24）、§9.2 迟到外部结果局部版本前提与幂等拒绝、
//           以及 §9.3 纯装配层磨损扩展轨迹对比；任一断言失败即抛出异常以触发非零退出码。
// ============================================================================

using System.Globalization;
using Avls.Kernel.Messaging;
using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.Scheduling;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.DeviceDemo;

/// <summary>
/// 独立非人生设备控制参考应用入口类。
/// </summary>
public static class Program
{
    private enum DeviceMode
    {
        Idle = 0,
        Cooling = 1,
        Processing = 2,
    }

    private readonly record struct ModeChangedFactPayload(
        LogicalInstant Instant,
        DeviceMode From,
        DeviceMode To,
        string Reason);

    private readonly record struct ResumeAttemptFactPayload(
        LogicalInstant Instant,
        int RequestedAllocation);

    private readonly record struct ModeTransitionRequest(
        DeviceMode TargetMode,
        string Reason);

    private readonly record struct DiagnosticResultPayload(
        string RequestId,
        int Generation,
        string Summary);

    private readonly record struct MaintenanceFactPayload(
        LogicalInstant Instant,
        int WearUnits,
        string Kind);

    private sealed class DiagnosticRequestState
    {
        public string? RequestId { get; set; }
        public int Generation { get; set; }
        public bool IsPending { get; set; }
        public bool IsSettled { get; set; }
        public string? LastSummary { get; set; }
        public List<string> Notes { get; set; } = [];
    }

    private readonly record struct DemoSummary(
        int Temperature,
        int Output,
        DeviceMode Mode,
        int Allocation,
        int Capacity,
        int? WearUnits,
        Revision Revision);

    private sealed class DemoApp : IDisposable
    {
        private readonly List<WorkId> _rejectedTimers = [];
        private int _provisionalTimerExecutions;

        private DemoApp(
            KernelRuntime runtime,
            StateKey<int> temperatureKey,
            StateKey<DeviceMode> modeKey,
            StateKey<int> outputKey,
            StateKey<int> capacityKey,
            StateKey<int> allocationKey,
            StateKey<DiagnosticRequestState> diagnosticKey,
            StateKey<int>? wearKey,
            CommandKey<int> setCapacityCmd,
            CommandKey<string> issueDiagnosticCmd,
            CommandKey<DiagnosticResultPayload> submitDiagnosticResultCmd)
        {
            Runtime = runtime;
            TemperatureKey = temperatureKey;
            ModeKey = modeKey;
            OutputKey = outputKey;
            CapacityKey = capacityKey;
            AllocationKey = allocationKey;
            DiagnosticKey = diagnosticKey;
            WearKey = wearKey;
            SetCapacityCmd = setCapacityCmd;
            IssueDiagnosticCmd = issueDiagnosticCmd;
            SubmitDiagnosticResultCmd = submitDiagnosticResultCmd;
        }

        public KernelRuntime Runtime { get; }
        public StateKey<int> TemperatureKey { get; }
        public StateKey<DeviceMode> ModeKey { get; }
        public StateKey<int> OutputKey { get; }
        public StateKey<int> CapacityKey { get; }
        public StateKey<int> AllocationKey { get; }
        public StateKey<DiagnosticRequestState> DiagnosticKey { get; }
        public StateKey<int>? WearKey { get; }
        public CommandKey<int> SetCapacityCmd { get; }
        public CommandKey<string> IssueDiagnosticCmd { get; }
        public CommandKey<DiagnosticResultPayload> SubmitDiagnosticResultCmd { get; }
        public IReadOnlyList<WorkId> RejectedTimers => _rejectedTimers;
        public int ProvisionalTimerExecutions => _provisionalTimerExecutions;

        public static DemoApp Build(bool enableWearExtension)
        {
            var fixedId = enableWearExtension
                ? new RuntimeId(new Guid("aaaa0000-0000-0000-0000-000000000002"))
                : new RuntimeId(new Guid("aaaa0000-0000-0000-0000-000000000001"));

            var builder = new RuntimeBuilder(new RuntimeOptions { RuntimeId = fixedId });

            var thermalNs = new NamespaceId("sample.thermal");
            var deviceNs = new NamespaceId("sample.device");
            var supplyNs = new NamespaceId("sample.supply");
            var maintenanceNs = new NamespaceId("sample.maintenance");
            var wearNs = new NamespaceId("sample.wear");

            var thermalP = builder.RegisterParticipant(thermalNs, new SymbolName("thermal"));
            var deviceP = builder.RegisterParticipant(deviceNs, new SymbolName("device"));
            var supplyP = builder.RegisterParticipant(supplyNs, new SymbolName("supply"));
            var maintenanceP = builder.RegisterParticipant(maintenanceNs, new SymbolName("maintenance"));

            var thermalOwner = builder.RegisterOwner(thermalNs, new SymbolName("thermal"), thermalP);
            var deviceOwner = builder.RegisterOwner(deviceNs, new SymbolName("device"), deviceP);
            var supplyOwner = builder.RegisterOwner(supplyNs, new SymbolName("supply"), supplyP);
            var maintenanceOwner = builder.RegisterOwner(maintenanceNs, new SymbolName("maintenance"), maintenanceP);

            ParticipantId? wearP = null;
            StateKey<int>? wearKey = null;
            if (enableWearExtension)
            {
                wearP = builder.RegisterParticipant(wearNs, new SymbolName("wear"));
                var wearOwner = builder.RegisterOwner(wearNs, new SymbolName("wear"), wearP.Value);
                wearKey = builder.RegisterDirectState(wearOwner, new SymbolName("wear_units"), 0);
            }

            var tempKey = builder.RegisterDirectState(thermalOwner, new SymbolName("temperature"), 20);
            var modeKey = builder.RegisterDirectState(deviceOwner, new SymbolName("mode"), DeviceMode.Processing);
            var outputKey = builder.RegisterDirectState(deviceOwner, new SymbolName("output"), 0);
            var capacityKey = builder.RegisterDirectState(supplyOwner, new SymbolName("capacity"), 100);
            var allocationKey = builder.RegisterDirectState(supplyOwner, new SymbolName("allocation"), 80);
            var diagnosticKey = builder.RegisterCodecState(
                maintenanceOwner,
                new SymbolName("diagnostic"),
                new JsonValueCodec<DiagnosticRequestState>(),
                new DiagnosticRequestState());

            builder.RegisterFinalConstraint(
                new SymbolName("power_balance"),
                view =>
                {
                    var mode = view.Current.Read(modeKey);
                    var capacity = view.Current.Read(capacityKey);
                    var allocation = view.Current.Read(allocationKey);
                    var required = RequiredAllocation(mode);
                    if (allocation != required)
                    {
                        return ValidationResult.Reject("constraint.mode_alloc", "Mode and allocation disagree.");
                    }

                    if (allocation > capacity)
                    {
                        return ValidationResult.Reject("constraint.over_capacity", "Allocation exceeds capacity.");
                    }

                    return ValidationResult.Valid;
                });

            var modeChangedFact = builder.RegisterFact<ModeChangedFactPayload>(deviceNs, new SymbolName("mode_changed"), deviceP);
            var resumeAttemptFact = builder.RegisterFact<ResumeAttemptFactPayload>(deviceNs, new SymbolName("resume_attempt_candidate"), deviceP);

            var setAllocationOp = builder.RegisterParticipantOperation<int, int>(
                supplyNs,
                new SymbolName("set_allocation"),
                supplyP,
                (ctx, alloc) =>
                {
                    ctx.Write(allocationKey, alloc);
                    return ParticipantResult<int>.Accept(alloc);
                },
                allowedCallers: [deviceP]);

            ParticipantId[] modeCallers = enableWearExtension ? [supplyP, wearP!.Value] : [supplyP];
            var transitionModeOp = builder.RegisterParticipantOperation<ModeTransitionRequest, DeviceMode>(
                deviceNs,
                new SymbolName("transition_mode"),
                deviceP,
                (ctx, req) =>
                {
                    var prev = ctx.ReadCurrent(modeKey);
                    ctx.Write(modeKey, req.TargetMode);
                    var required = RequiredAllocation(req.TargetMode);
                    if (ctx.ReadCurrent(allocationKey) != required)
                    {
                        var r = ctx.Invoke(setAllocationOp, required);
                        if (r.IsRejected)
                        {
                            return ParticipantResult<DeviceMode>.Reject(r.Rejection!.Value);
                        }
                    }

                    ctx.RecordFact(modeChangedFact, new ModeChangedFactPayload(ctx.CurrentInstant, prev, req.TargetMode, req.Reason));
                    return ParticipantResult<DeviceMode>.Accept(req.TargetMode);
                },
                allowedCallers: modeCallers);

            DemoApp? appRef = null;

            var provisionalTimerCmd = builder.RegisterCommand<Unit>(
                deviceNs,
                new SymbolName("provisional_timer"),
                deviceP,
                (_, _) =>
                {
                    if (appRef is not null)
                    {
                        appRef._provisionalTimerExecutions++;
                    }

                    return CommandResult.Accept();
                },
                allowExternalSubmission: false,
                allowedDeferredCallers: [deviceP]);

            ParticipantId[] resumeCallers = enableWearExtension ? [deviceP, wearP!.Value] : [deviceP];
            var evaluateResumeCmd = builder.RegisterCommand<Unit>(
                deviceNs,
                new SymbolName("evaluate_resume"),
                deviceP,
                (ctx, _) =>
                {
                    var beforeMode = ctx.ReadCurrent(modeKey);
                    if (beforeMode == DeviceMode.Processing)
                    {
                        return CommandResult.Accept();
                    }

                    WorkId? timerId = null;
                    var cand1 = ctx.TryCandidate(
                        CandidateValidationMode.Full,
                        c =>
                        {
                            c.Write(modeKey, DeviceMode.Processing);
                            var a = c.Invoke(setAllocationOp, 80);
                            if (a.IsRejected)
                            {
                                return ParticipantResult.Reject(a.Rejection!.Value);
                            }

                            c.RecordFact(resumeAttemptFact, new ResumeAttemptFactPayload(c.CurrentInstant, 80));
                            timerId = c.Defer(provisionalTimerCmd, Unit.Value, c.CurrentInstant + TimeSpan.FromMinutes(1));
                            return ParticipantResult.Accept();
                        });

                    if (cand1.IsAccepted)
                    {
                        if (timerId.HasValue)
                        {
                            ctx.CancelWork(timerId.Value);
                        }

                        ctx.RecordFact(modeChangedFact, new ModeChangedFactPayload(ctx.CurrentInstant, beforeMode, DeviceMode.Processing, "resume_accepted"));
                        return CommandResult.Accept();
                    }

                    if (timerId.HasValue && appRef is not null)
                    {
                        appRef._rejectedTimers.Add(timerId.Value);
                    }

                    var cand2 = ctx.TryCandidate(
                        CandidateValidationMode.Full,
                        c =>
                        {
                            c.Write(modeKey, DeviceMode.Idle);
                            var rel = c.Invoke(setAllocationOp, 0);
                            if (rel.IsRejected)
                            {
                                return ParticipantResult.Reject(rel.Rejection!.Value);
                            }

                            c.RecordFact(modeChangedFact, new ModeChangedFactPayload(ctx.CurrentInstant, beforeMode, DeviceMode.Idle, "resume_fallback_idle"));
                            return ParticipantResult.Accept();
                        });

                    return cand2.IsAccepted ? CommandResult.Accept() : CommandResult.Reject(cand2.Rejection!.Value);
                },
                allowExternalSubmission: false,
                allowedDeferredCallers: resumeCallers);

            var setCapacityCmd = builder.RegisterCommand<int>(
                supplyNs,
                new SymbolName("set_capacity"),
                supplyP,
                (ctx, newCapacity) =>
                {
                    if (newCapacity < 0)
                    {
                        return CommandResult.RejectAndSettle("supply.invalid_capacity", "Capacity must be >= 0.");
                    }

                    ctx.Write(capacityKey, newCapacity);
                    var mode = ctx.ReadCurrent(modeKey);
                    if (mode == DeviceMode.Processing && newCapacity < 80)
                    {
                        var target = newCapacity >= 20 ? DeviceMode.Cooling : DeviceMode.Idle;
                        ctx.Write(allocationKey, RequiredAllocation(target));
                        var t = ctx.Invoke(transitionModeOp, new ModeTransitionRequest(target, "capacity_downgrade"));
                        if (t.IsRejected)
                        {
                            return CommandResult.Reject(t.Rejection!.Value);
                        }
                    }
                    else if (mode == DeviceMode.Cooling && newCapacity < 20)
                    {
                        ctx.Write(allocationKey, 0);
                        var t = ctx.Invoke(transitionModeOp, new ModeTransitionRequest(DeviceMode.Idle, "capacity_downgrade"));
                        if (t.IsRejected)
                        {
                            return CommandResult.Reject(t.Rejection!.Value);
                        }
                    }

                    return CommandResult.Accept();
                },
                allowExternalSubmission: true,
                defaultRejectionDisposition: CommandRejectionDisposition.SettleAndConsume);

            var issueDiagnosticCmd = builder.RegisterCommand<string>(
                maintenanceNs,
                new SymbolName("issue_diagnostic"),
                maintenanceP,
                (ctx, requestId) =>
                {
                    var state = ctx.ReadCurrent(diagnosticKey);
                    state.RequestId = requestId;
                    state.Generation = checked(state.Generation + 1);
                    state.IsPending = true;
                    state.IsSettled = false;
                    state.LastSummary = null;
                    state.Notes.Add(string.Create(CultureInfo.InvariantCulture, $"issued:{requestId}:g{state.Generation}"));
                    ctx.Write(diagnosticKey, state);
                    return CommandResult.Accept();
                },
                allowExternalSubmission: true);

            var submitDiagnosticResultCmd = builder.RegisterCommand<DiagnosticResultPayload>(
                maintenanceNs,
                new SymbolName("submit_diagnostic_result"),
                maintenanceP,
                (ctx, payload) =>
                {
                    var state = ctx.ReadCurrent(diagnosticKey);
                    var match = string.Equals(state.RequestId, payload.RequestId, StringComparison.Ordinal)
                        && state.Generation == payload.Generation;

                    if (match && state.IsSettled && !state.IsPending)
                    {
                        return CommandResult.RejectAndSettle("maintenance.duplicate_result", "Duplicate late result ignored.");
                    }

                    if (!state.IsPending || !match)
                    {
                        return CommandResult.RejectAndSettle("maintenance.stale_generation", "Stale generation ignored.");
                    }

                    state.IsPending = false;
                    state.IsSettled = true;
                    state.LastSummary = payload.Summary;
                    state.Notes.Add(string.Create(CultureInfo.InvariantCulture, $"settled:{payload.RequestId}:{payload.Summary}"));
                    ctx.Write(diagnosticKey, state);
                    return CommandResult.Accept();
                },
                allowExternalSubmission: true,
                defaultRejectionDisposition: CommandRejectionDisposition.SettleAndConsume);

            builder.RegisterStateChangeRule(
                new SymbolName("capacity_increased_resume"),
                [capacityKey.Id],
                evaluateResumeCmd,
                (TransactionValidationView view, out Unit payload) =>
                {
                    if (view.Current.Read(capacityKey) > view.Before.Read(capacityKey)
                        && view.Before.Read(modeKey) == DeviceMode.Idle)
                    {
                        payload = Unit.Value;
                        return true;
                    }

                    payload = default;
                    return false;
                });

            builder.RegisterIntervalEvolver(
                new SymbolName("thermal_evolution"),
                thermalP,
                (ctx, interval, _) =>
                {
                    var minutes = GetWholeMinutes(interval);
                    var mode = ctx.ReadBefore(modeKey);
                    var temp = ctx.ReadBefore(tempKey);
                    if (mode == DeviceMode.Processing)
                    {
                        ctx.Write(tempKey, checked(temp + 2 * minutes));
                    }
                    else if (mode == DeviceMode.Cooling)
                    {
                        ctx.Write(tempKey, checked(temp - 2 * minutes));
                    }

                    return ParticipantResult.Accept();
                });

            builder.RegisterIntervalEvolver(
                new SymbolName("device_evolution"),
                deviceP,
                (ctx, interval, _) =>
                {
                    var minutes = GetWholeMinutes(interval);
                    if (ctx.ReadBefore(modeKey) == DeviceMode.Processing)
                    {
                        ctx.Write(outputKey, checked(ctx.ReadBefore(outputKey) + 3 * minutes));
                    }

                    return ParticipantResult.Accept();
                });

            var overheatSource = builder.RegisterPredictionProvider(
                thermalNs,
                new SymbolName("overheat"),
                (state, horizon) =>
                {
                    var temp = state.Read(tempKey);
                    if (state.Read(modeKey) == DeviceMode.Processing && temp < 40)
                    {
                        var hit = state.Instant + TimeSpan.FromMinutes((40 - temp + 1) / 2);
                        return hit <= horizon ? hit : null;
                    }

                    return null;
                });

            builder.RegisterBoundaryCoordinator(
                new SymbolName("overheat_response"),
                deviceP,
                BoundaryTrigger.OnSources(overheatSource),
                (ctx, _) =>
                {
                    var prev = ctx.ReadCurrent(modeKey);
                    ctx.Write(modeKey, DeviceMode.Cooling);
                    var a = ctx.Invoke(setAllocationOp, 20);
                    if (a.IsRejected)
                    {
                        return ParticipantResult.Reject(a.Rejection!.Value);
                    }

                    ctx.RecordFact(modeChangedFact, new ModeChangedFactPayload(ctx.CurrentInstant, prev, DeviceMode.Cooling, "overheat"));
                    ctx.Defer(evaluateResumeCmd, Unit.Value, ctx.CurrentInstant + TimeSpan.FromMinutes(5));
                    return ParticipantResult.Accept();
                });

            if (enableWearExtension)
            {
                var wp = wearP!.Value;
                var wk = wearKey!.Value;
                var maintFact = builder.RegisterFact<MaintenanceFactPayload>(wearNs, new SymbolName("maintenance_triggered"), wp);

                var completeMaintCmd = builder.RegisterCommand<Unit>(
                    wearNs,
                    new SymbolName("complete_maintenance"),
                    wp,
                    (ctx, _) =>
                    {
                        ctx.Write(wk, 0);
                        ctx.RecordFact(maintFact, new MaintenanceFactPayload(ctx.CurrentInstant, 0, "completed"));
                        ctx.Defer(evaluateResumeCmd, Unit.Value);
                        return CommandResult.Accept();
                    },
                    allowExternalSubmission: false,
                    allowedDeferredCallers: [wp]);

                builder.RegisterIntervalEvolver(
                    new SymbolName("wear_evolution"),
                    wp,
                    (ctx, interval, _) =>
                    {
                        var minutes = GetWholeMinutes(interval);
                        if (ctx.ReadBefore(modeKey) == DeviceMode.Processing)
                        {
                            ctx.Write(wk, checked(ctx.ReadBefore(wk) + minutes));
                        }

                        return ParticipantResult.Accept();
                    });

                var wearLimitSource = builder.RegisterPredictionProvider(
                    wearNs,
                    new SymbolName("wear_limit"),
                    (state, horizon) =>
                    {
                        var wear = state.Read(wk);
                        if (state.Read(modeKey) == DeviceMode.Processing && wear < 12)
                        {
                            var hit = state.Instant + TimeSpan.FromMinutes(12 - wear);
                            return hit <= horizon ? hit : null;
                        }

                        return null;
                    });

                builder.RegisterBoundaryCoordinator(
                    new SymbolName("wear_maintenance"),
                    wp,
                    BoundaryTrigger.OnSources(wearLimitSource),
                    (ctx, _) =>
                    {
                        var wear = ctx.ReadCurrent(wk);
                        var t = ctx.Invoke(transitionModeOp, new ModeTransitionRequest(DeviceMode.Idle, "wear_maintenance"));
                        if (t.IsRejected)
                        {
                            return ParticipantResult.Reject(t.Rejection!.Value);
                        }

                        ctx.RecordFact(maintFact, new MaintenanceFactPayload(ctx.CurrentInstant, wear, "triggered"));
                        ctx.Defer(completeMaintCmd, Unit.Value, ctx.CurrentInstant + TimeSpan.FromMinutes(2));
                        return ParticipantResult.Accept();
                    },
                    order: 10);
            }

            var runtime = builder.Build();
            appRef = new DemoApp(
                runtime,
                tempKey,
                modeKey,
                outputKey,
                capacityKey,
                allocationKey,
                diagnosticKey,
                wearKey,
                setCapacityCmd,
                issueDiagnosticCmd,
                submitDiagnosticResultCmd);
            return appRef;
        }

        public DemoSummary ReadSummary()
        {
            var s = Runtime.GetSnapshot();
            return new DemoSummary(
                s.Read(TemperatureKey),
                s.Read(OutputKey),
                s.Read(ModeKey),
                s.Read(AllocationKey),
                s.Read(CapacityKey),
                WearKey.HasValue ? s.Read(WearKey.Value) : null,
                s.Revision);
        }

        public void Dispose() => Runtime.Dispose();
    }

    /// <summary>
    /// 执行三组非人生参考场景演示并校验全部确定性不变量。
    /// </summary>
    /// <returns>全部校验通过时返回 <c>0</c>。</returns>
    public static int Main()
    {
        Console.WriteLine("=== AVLS Kernel Layer 1 - DeviceDemo (Non-Life Reference Sample) ===");

        var (baseline24, baseline25Temp) = RunBaselineScenario();
        RunLateExternalResultScenario();
        var (wear24, wear25Temp) = RunWearExtensionScenario();

        Console.WriteLine();
        Console.WriteLine("[Comparison Summary @ T=24m]");
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  Baseline : Temp={baseline24.Temperature}, Output={baseline24.Output}, Mode={baseline24.Mode}, Alloc={baseline24.Allocation}, Cap={baseline24.Capacity}, Wear=N/A (T=25m Temp={baseline25Temp})"));
        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  Wear Ext : Temp={wear24.Temperature}, Output={wear24.Output}, Mode={wear24.Mode}, Alloc={wear24.Allocation}, Cap={wear24.Capacity}, Wear={wear24.WearUnits} (T=25m Temp={wear25Temp})"));
        Console.WriteLine("ALL CHECKS PASSED.");
        return 0;
    }

    private static (DemoSummary At24, int TempAt25) RunBaselineScenario()
    {
        using var app = DemoApp.Build(enableWearExtension: false);
        Ensure(app.Runtime.SubmitCommand(app.SetCapacityCmd, 50, Min(12)).IsAdmitted, "Failed to admit SetCapacity(50) @ T=12.");
        Ensure(app.Runtime.SubmitCommand(app.SetCapacityCmd, 100, Min(18)).IsAdmitted, "Failed to admit SetCapacity(100) @ T=18.");

        var receipt = app.Runtime.AdvanceTo(Min(24));
        Ensure(receipt.Status == AdvanceStatus.Completed, $"Expected Completed, got {receipt.Status}.");

        var at24 = app.ReadSummary();
        Ensure(at24.Temperature == 38, $"Expected Temp=38, got {at24.Temperature}.");
        Ensure(at24.Output == 45, $"Expected Output=45, got {at24.Output}.");
        Ensure(at24.Mode == DeviceMode.Cooling, $"Expected Mode=Cooling, got {at24.Mode}.");
        Ensure(at24.Allocation == 20, $"Expected Alloc=20, got {at24.Allocation}.");
        Ensure(at24.Capacity == 100, $"Expected Cap=100, got {at24.Capacity}.");

        var modeFacts = receipt.Commits
            .SelectMany(c => c.Facts)
            .Where(f => f.Name.Value == "mode_changed")
            .Select(f => f.ReadPayload<ModeChangedFactPayload>())
            .ToList();
        var decisionMinutes = modeFacts.Select(f => f.Instant.Ticks / TimeSpan.TicksPerMinute).ToArray();
        Ensure(Enumerable.SequenceEqual(decisionMinutes, new long[] { 10L, 15L, 18L, 23L }), "Unexpected baseline decision instants.");

        var leakedT15Fact = receipt.Commits
            .Where(c => c.Instant == Min(15))
            .SelectMany(c => c.Facts)
            .Any(f => f.Name.Value == "resume_attempt_candidate");
        Ensure(!leakedT15Fact, "Rejected T=15 candidate leaked resume_attempt_candidate fact.");
        Ensure(app.ProvisionalTimerExecutions == 0, "Provisional timer unexpectedly executed.");
        Ensure(app.RejectedTimers.Count == 1, "Expected 1 rejected provisional timer WorkId.");
        Ensure(
            app.Runtime.CancelExternalWork(app.RejectedTimers[0]).Status == ExternalCancelStatus.NotFoundOrAlreadySettled,
            "Escaped rejected WorkId must not be cancellable.");

        Console.WriteLine();
        Console.WriteLine("[1/3] §9.1 Baseline Autonomous Trajectory (T=0..24m)");
        foreach (var mf in modeFacts)
        {
            var m = mf.Instant.Ticks / TimeSpan.TicksPerMinute;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  T={m,2}m : {mf.From} -> {mf.To} ({mf.Reason})"));
        }

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  Final @ T=24m : Temp={at24.Temperature}, Output={at24.Output}, Mode={at24.Mode}, Alloc={at24.Allocation}, Cap={at24.Capacity}, Rev={at24.Revision}"));

        Ensure(app.Runtime.AdvanceTo(Min(25)).Status == AdvanceStatus.Completed, "Failed advancing baseline to T=25.");
        return (at24, app.ReadSummary().Temperature);
    }

    private static void RunLateExternalResultScenario()
    {
        using var app = DemoApp.Build(enableWearExtension: false);

        // Case A: 无关状态更新推高全局 Revision 后，目标局部版本未变 -> 迟到结果接受。
        Ensure(app.Runtime.SubmitCommand(app.IssueDiagnosticCmd, "diag-1").IsAdmitted, "Admit diag-1 failed.");
        Ensure(app.Runtime.AdvanceTo(Min(0)).Status == AdvanceStatus.Completed, "Advance diag-1 failed.");
        var issueSnap = app.Runtime.GetSnapshot();
        var diagRev1 = issueSnap.GetLastWriteRevision(app.DiagnosticKey);
        var modeRev1 = issueSnap.GetLastWriteRevision(app.ModeKey);

        Ensure(app.Runtime.SubmitCommand(app.SetCapacityCmd, 90, Min(1)).IsAdmitted, "Admit unrelated SetCapacity failed.");
        Ensure(app.Runtime.AdvanceTo(Min(2)).Status == AdvanceStatus.Completed, "Advance to T=2 failed.");
        Ensure(app.Runtime.GetSnapshot().Revision > issueSnap.Revision, "Expected global revision to advance.");

        Ensure(app.Runtime.SubmitCommand(
            app.SubmitDiagnosticResultCmd,
            new DiagnosticResultPayload("diag-1", 1, "ok"),
            preconditions:
            [
                new StatePrecondition(app.DiagnosticKey.Id, diagRev1),
                new StatePrecondition(app.ModeKey.Id, modeRev1),
            ]).IsAdmitted, "Admit late diag-1 failed.");
        var advA = app.Runtime.AdvanceTo(Min(2));
        Ensure(advA.Commits.Length == 1 && advA.Commits[0].Kind == CommitKind.WorkExecution, "Expected diag-1 accepted.");

        // Case B: 目标局部版本因 T=10 过热切换变化 -> 迟到结果按 SettleAndConsume 拒绝。
        Ensure(app.Runtime.SubmitCommand(app.IssueDiagnosticCmd, "diag-2").IsAdmitted, "Admit diag-2 failed.");
        Ensure(app.Runtime.AdvanceTo(Min(2)).Status == AdvanceStatus.Completed, "Advance diag-2 failed.");
        var modeRevBeforeOverheat = app.Runtime.GetSnapshot().GetLastWriteRevision(app.ModeKey);
        Ensure(app.Runtime.AdvanceTo(Min(10)).Status == AdvanceStatus.Completed, "Advance to T=10 failed.");

        Ensure(app.Runtime.SubmitCommand(
            app.SubmitDiagnosticResultCmd,
            new DiagnosticResultPayload("diag-2", 2, "stale"),
            preconditions: [new StatePrecondition(app.ModeKey.Id, modeRevBeforeOverheat)]).IsAdmitted, "Admit stale diag-2 failed.");
        var advB = app.Runtime.AdvanceTo(Min(10));
        Ensure(
            advB.Commits.Length == 1
            && advB.Commits[0].Kind == CommitKind.WorkRejectionSettlement
            && advB.Commits[0].Rejection?.Category == RejectionCategory.PreconditionConflict,
            "Expected stale precondition rejection settlement.");

        // Case C: 正常结算 diag-2 后，重复迟到结果由领域规则幂等拒绝且零状态变更。
        Ensure(app.Runtime.SubmitCommand(app.SubmitDiagnosticResultCmd, new DiagnosticResultPayload("diag-2", 2, "final-ok")).IsAdmitted, "Admit valid diag-2 failed.");
        Ensure(app.Runtime.AdvanceTo(Min(10)).Status == AdvanceStatus.Completed, "Advance valid diag-2 failed.");
        var settledRev = app.Runtime.GetSnapshot().GetLastWriteRevision(app.DiagnosticKey);

        Ensure(app.Runtime.SubmitCommand(app.SubmitDiagnosticResultCmd, new DiagnosticResultPayload("diag-2", 2, "dup")).IsAdmitted, "Admit dup diag-2 failed.");
        var advC = app.Runtime.AdvanceTo(Min(10));
        Ensure(
            advC.Commits.Length == 1
            && advC.Commits[0].Kind == CommitKind.WorkRejectionSettlement
            && advC.Commits[0].Rejection?.Code == "maintenance.duplicate_result",
            "Expected duplicate result rejection.");
        Ensure(app.Runtime.GetSnapshot().GetLastWriteRevision(app.DiagnosticKey) == settledRev, "Duplicate must not mutate state.");

        Console.WriteLine();
        Console.WriteLine("[2/3] §9.2 Late External Result (SP05 Local Precondition & Idempotency)");
        Console.WriteLine("  Unrelated global revision bump : ACCEPTED (local preconditions matched)");
        Console.WriteLine("  Stale target Mode revision     : REJECTED (SettleAndConsume / PreconditionConflict)");
        Console.WriteLine("  Duplicate already-settled item : REJECTED (SettleAndConsume / maintenance.duplicate_result)");
    }

    private static (DemoSummary At24, int TempAt25) RunWearExtensionScenario()
    {
        using var app = DemoApp.Build(enableWearExtension: true);
        Ensure(app.Runtime.SubmitCommand(app.SetCapacityCmd, 50, Min(12)).IsAdmitted, "Failed to admit SetCapacity(50) @ T=12.");
        Ensure(app.Runtime.SubmitCommand(app.SetCapacityCmd, 100, Min(18)).IsAdmitted, "Failed to admit SetCapacity(100) @ T=18.");

        var receipt = app.Runtime.AdvanceTo(Min(24));
        Ensure(receipt.Status == AdvanceStatus.Completed, $"Expected Completed, got {receipt.Status}.");

        var at24 = app.ReadSummary();
        Ensure(at24.Temperature == 38, $"Expected Wear Temp=38, got {at24.Temperature}.");
        Ensure(at24.Output == 42, $"Expected Wear Output=42, got {at24.Output}.");
        Ensure(at24.Mode == DeviceMode.Processing, $"Expected Wear Mode=Processing, got {at24.Mode}.");
        Ensure(at24.Allocation == 80, $"Expected Wear Alloc=80, got {at24.Allocation}.");
        Ensure(at24.WearUnits == 2, $"Expected WearUnits=2, got {at24.WearUnits}.");

        var maintFacts = receipt.Commits
            .SelectMany(c => c.Facts)
            .Where(f => f.Name.Value == "maintenance_triggered")
            .Select(f => f.ReadPayload<MaintenanceFactPayload>())
            .ToList();
        Ensure(maintFacts.Count == 2, "Expected 2 maintenance events (triggered @ T=20, completed @ T=22).");
        Ensure(maintFacts[0].Instant == Min(20) && maintFacts[0].WearUnits == 12 && maintFacts[0].Kind == "triggered", "Unexpected maintenance trigger event.");
        Ensure(maintFacts[1].Instant == Min(22) && maintFacts[1].WearUnits == 0 && maintFacts[1].Kind == "completed", "Unexpected maintenance completion event.");

        Console.WriteLine();
        Console.WriteLine("[3/3] §9.3 Wear Extension Trajectory (T=0..24m, zero kernel changes)");
        foreach (var mf in maintFacts)
        {
            var m = mf.Instant.Ticks / TimeSpan.TicksPerMinute;
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture, $"  T={m,2}m : maintenance {mf.Kind} (wear={mf.WearUnits})"));
        }

        Console.WriteLine(string.Create(
            CultureInfo.InvariantCulture,
            $"  Final @ T=24m : Temp={at24.Temperature}, Output={at24.Output}, Mode={at24.Mode}, Alloc={at24.Allocation}, Cap={at24.Capacity}, Wear={at24.WearUnits}, Rev={at24.Revision}"));

        Ensure(app.Runtime.AdvanceTo(Min(25)).Status == AdvanceStatus.Completed, "Failed advancing wear model to T=25.");
        var temp25 = app.ReadSummary().Temperature;
        Ensure(temp25 == 40, $"Expected Wear Temp=40 @ T=25, got {temp25}.");
        return (at24, temp25);
    }

    private static LogicalInstant Min(long minutes) => LogicalInstant.Zero + TimeSpan.FromMinutes(minutes);

    private static int RequiredAllocation(DeviceMode mode) => mode switch
    {
        DeviceMode.Processing => 80,
        DeviceMode.Cooling => 20,
        _ => 0,
    };

    private static int GetWholeMinutes(LogicalInterval interval)
    {
        Ensure(interval.Duration.Ticks % TimeSpan.TicksPerMinute == 0, "Expected whole-minute interval.");
        return checked((int)(interval.Duration.Ticks / TimeSpan.TicksPerMinute));
    }

    private static void Ensure(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"DeviceDemo assertion failed: {message}");
        }
    }
}
