// ============================================================================
// 模块分层：Test - Layer 1 嵌套协作与事务内可靠记录验收测试（Avls.Kernel.Tests.Scenarios）
// 文件职责：严格使用公开 L0/L1 API 验证指导 §10.2 三参与者嵌套协作参考场景（G01–G05，
//           覆盖 R01 防 ABA、R02 嵌套候选、R03 Local/Full 校验、R04 强类型隔离返回值、
//           R06 多键合并派生）以及 §6.5/G10 事务内可靠发件箱扩展原型与非阻塞慢读者。
// ============================================================================

using System.Globalization;
using Avls.Kernel.Messaging;
using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Tests.Scenarios;

/// <summary>
/// 针对 G01–G05 嵌套三参与者协作（§10.2）与 G10 事务内可靠记录扩展（§6.5）的验收测试。
/// </summary>
public sealed class NestedCollaborationAndOutboxTests
{
    /// <summary>
    /// 同步调用 <c>Allocator.PlanAndAdjust</c> 时使用的可变聚合请求（通过 <see cref="JsonValueCodec{T}"/> 隔离）。
    /// </summary>
    public sealed class AllocationRequest
    {
        /// <summary>获取或设置目标总预算上限。</summary>
        public int NewBudget { get; set; }

        /// <summary>获取或设置当前协调者持有量。</summary>
        public int CurrentReconcilerHeld { get; set; }

        /// <summary>获取或设置可变标签列表，用于验证请求隔离。</summary>
        public List<string> Tags { get; set; } = [];
    }

    /// <summary>
    /// <c>Allocator.PlanAndAdjust</c> 返回的多字段可变聚合建议（通过 <see cref="JsonValueCodec{T}"/> 隔离，对应 R04）。
    /// </summary>
    public sealed class AllocationProposal
    {
        /// <summary>获取或设置分配者调整后的保留量。</summary>
        public int NewReserved { get; set; }

        /// <summary>获取或设置建议协调者调整到的目标持有量。</summary>
        public int TargetReconcilerHold { get; set; }

        /// <summary>获取或设置内层成功候选安排的有效定时器发行序号。</summary>
        public long AcceptedTimerSerial { get; set; }

        /// <summary>获取或设置可变步骤列表，用于验证调用方篡改返回值不会污染权威状态或事实。</summary>
        public List<string> Steps { get; set; } = [];
    }

    /// <summary>
    /// R06 状态变化路由规则派发给 <c>AuditObserver</c> 的审计命令载荷。
    /// </summary>
    /// <param name="ReservedBefore">提交前分配者保留量。</param>
    /// <param name="ReservedAfter">提交后分配者保留量。</param>
    /// <param name="HeldBefore">提交前协调者持有量。</param>
    /// <param name="HeldAfter">提交后协调者持有量。</param>
    public readonly record struct AuditPayload(
        int ReservedBefore,
        int ReservedAfter,
        int HeldBefore,
        int HeldAfter);

    /// <summary>
    /// 指示 <c>Planner</c> 执行预算缩减协作命令的模式参数。
    /// </summary>
    /// <param name="NewBudget">目标新预算。</param>
    /// <param name="AbortOuterCandidate">是否在内部候选合并后主动拒绝外层候选以验证级联回滚。</param>
    /// <param name="VerifyFullRejectedFirst">是否先试探仅调 <c>Allocator</c> 的 <see cref="CandidateValidationMode.Full"/> 候选。</param>
    public readonly record struct ReduceBudgetCommandPayload(
        int NewBudget,
        bool AbortOuterCandidate,
        bool VerifyFullRejectedFirst);

    /// <summary>
    /// 记录定时器取消探针结果的事实载荷。
    /// </summary>
    /// <param name="WorkId">目标工作身份。</param>
    /// <param name="Cancelled">是否取消成功。</param>
    public readonly record struct TimerCancelProbePayload(WorkId WorkId, bool Cancelled);

    /// <summary>
    /// 表示事务内可靠发件箱中的单条待投递记录（G10）。
    /// </summary>
    public sealed class OutboxRecord
    {
        /// <summary>获取或设置单调递增的记录序号。</summary>
        public long RecordId { get; set; }

        /// <summary>获取或设置业务主题名。</summary>
        public string Topic { get; set; } = string.Empty;

        /// <summary>获取或设置业务载荷文本。</summary>
        public string Payload { get; set; } = string.Empty;

        /// <summary>获取或设置记录生成时的逻辑时刻刻度。</summary>
        public long CreatedAtTicks { get; set; }
    }

    /// <summary>
    /// 表示由独立 <c>outbox</c> 所有者持有的有界可靠发件箱聚合状态（通过 <see cref="JsonValueCodec{T}"/> 隔离）。
    /// </summary>
    public sealed class OutboxQueueState
    {
        /// <summary>获取或设置发件箱允许保留的最大未确认记录数。</summary>
        public int MaxCapacity { get; set; }

        /// <summary>获取或设置下一条待分配记录前的最后序号。</summary>
        public long LastRecordId { get; set; }

        /// <summary>获取或设置按生成顺序排列的待确认记录列表。</summary>
        public List<OutboxRecord> PendingRecords { get; set; } = [];
    }

    /// <summary>
    /// 表示发件箱入队同步参与者操作请求。
    /// </summary>
    /// <param name="Topic">记录主题。</param>
    /// <param name="Payload">记录载荷。</param>
    public readonly record struct OutboxEnqueueRequest(string Topic, string Payload);

    /// <summary>
    /// 表示领域下单命令载荷。
    /// </summary>
    /// <param name="OrderCode">订单业务编号。</param>
    /// <param name="BlockOnFull">当发件箱满载时是否返回阻塞处置（否则终态拒绝结算）。</param>
    public readonly record struct RecordOrderPayload(string OrderCode, bool BlockOnFull);

    /// <summary>
    /// 封装 §10.2 三参与者 + 独立审计观察者装配夹具（严格公开 API）。
    /// </summary>
    private sealed class ThreeParticipantFixture : IDisposable
    {
        private ThreeParticipantFixture(
            KernelRuntime runtime,
            StateKey<int> budgetKey,
            StateKey<int> reservedKey,
            StateKey<int> heldKey,
            StateKey<int> auditCountKey,
            StateKey<AllocationProposal> lastProposalKey,
            CommandKey<ReduceBudgetCommandPayload> reduceBudgetCmd,
            CommandKey<ReduceBudgetCommandPayload> probeFullOnlyCmd,
            CommandKey<WorkId> cancelAllocatorTimerCmd,
            CommandKey<string> scheduleAllocatorTimerCmd,
            StateChangeRuleId auditRuleId)
        {
            Runtime = runtime;
            BudgetKey = budgetKey;
            ReservedKey = reservedKey;
            HeldKey = heldKey;
            AuditCountKey = auditCountKey;
            LastProposalKey = lastProposalKey;
            ReduceBudgetCmd = reduceBudgetCmd;
            ProbeFullOnlyCmd = probeFullOnlyCmd;
            CancelAllocatorTimerCmd = cancelAllocatorTimerCmd;
            ScheduleAllocatorTimerCmd = scheduleAllocatorTimerCmd;
            AuditRuleId = auditRuleId;
        }

        public KernelRuntime Runtime { get; }
        public StateKey<int> BudgetKey { get; }
        public StateKey<int> ReservedKey { get; }
        public StateKey<int> HeldKey { get; }
        public StateKey<int> AuditCountKey { get; }
        public StateKey<AllocationProposal> LastProposalKey { get; }
        public CommandKey<ReduceBudgetCommandPayload> ReduceBudgetCmd { get; }
        public CommandKey<ReduceBudgetCommandPayload> ProbeFullOnlyCmd { get; }
        public CommandKey<WorkId> CancelAllocatorTimerCmd { get; }
        public CommandKey<string> ScheduleAllocatorTimerCmd { get; }
        public StateChangeRuleId AuditRuleId { get; }

        // 非权威测试观测字段（绝不被领域逻辑读取）。
        public WorkId? RejectedTimerA { get; private set; }
        public WorkId? AcceptedTimerB { get; private set; }
        public WorkId? LastExtraTimer { get; private set; }
        public RejectionReason? IntermediateFullRejection { get; private set; }
        public bool OuterCandidateWasRejected { get; private set; }

        public static ThreeParticipantFixture Create()
        {
            var builder = new RuntimeBuilder();
            var plannerNs = new NamespaceId("collab.planner");
            var allocatorNs = new NamespaceId("collab.allocator");
            var reconcilerNs = new NamespaceId("collab.reconciler");
            var auditNs = new NamespaceId("collab.audit");

            var plannerP = builder.RegisterParticipant(plannerNs, new SymbolName("planner"));
            var allocatorP = builder.RegisterParticipant(allocatorNs, new SymbolName("allocator"));
            var reconcilerP = builder.RegisterParticipant(reconcilerNs, new SymbolName("reconciler"));
            var auditP = builder.RegisterParticipant(auditNs, new SymbolName("audit_observer"));

            var plannerOwner = builder.RegisterOwner(plannerNs, new SymbolName("planner"), plannerP);
            var allocatorOwner = builder.RegisterOwner(allocatorNs, new SymbolName("allocator"), allocatorP);
            var reconcilerOwner = builder.RegisterOwner(reconcilerNs, new SymbolName("reconciler"), reconcilerP);
            var auditOwner = builder.RegisterOwner(auditNs, new SymbolName("audit_observer"), auditP);

            var requestCodec = new JsonValueCodec<AllocationRequest>();
            var proposalCodec = new JsonValueCodec<AllocationProposal>();

            var budgetKey = builder.RegisterDirectState(plannerOwner, new SymbolName("budget"), 100);
            var reservedKey = builder.RegisterDirectState(allocatorOwner, new SymbolName("reserved"), 50);
            var heldKey = builder.RegisterDirectState(reconcilerOwner, new SymbolName("held"), 50);
            var auditCountKey = builder.RegisterDirectState(auditOwner, new SymbolName("observed_count"), 0);
            var lastProposalKey = builder.RegisterCodecState(
                allocatorOwner,
                new SymbolName("last_proposal"),
                proposalCodec,
                new AllocationProposal());

            // 全局最终约束：Allocator.Reserved + Reconciler.Held <= Planner.Budget
            builder.RegisterFinalConstraint(
                new SymbolName("budget_sum_invariant"),
                view =>
                {
                    var budget = view.Current.Read(budgetKey);
                    var reserved = view.Current.Read(reservedKey);
                    var held = view.Current.Read(heldKey);
                    var sum = checked(reserved + held);
                    if (sum > budget)
                    {
                        return ValidationResult.Reject(
                            "constraint.budget_exceeded",
                            string.Create(
                                CultureInfo.InvariantCulture,
                                $"Reserved ({reserved}) + Held ({held}) = {sum} exceeds Budget ({budget})."));
                    }

                    return ValidationResult.Valid;
                });

            var rejectedInnerFact = builder.RegisterFact<string>(allocatorNs, new SymbolName("inner_rejected"), allocatorP);
            var acceptedProposalFact = builder.RegisterFact<AllocationProposal>(
                allocatorNs,
                new SymbolName("proposal_staged"),
                allocatorP,
                proposalCodec);
            var cancelProbeFact = builder.RegisterFact<TimerCancelProbePayload>(
                allocatorNs,
                new SymbolName("timer_cancel_probe"),
                allocatorP);
            var auditRecordedFact = builder.RegisterFact<AuditPayload>(
                auditNs,
                new SymbolName("audit_recorded"),
                auditP);

            ThreeParticipantFixture? fixture = null;

            var allocatorTimerCmd = builder.RegisterCommand<string>(
                allocatorNs,
                new SymbolName("allocator_timer"),
                allocatorP,
                (_, _) => CommandResult.Accept(),
                allowExternalSubmission: false,
                allowedDeferredCallers: [allocatorP]);

            // R04 强类型隔离参与者操作：Allocator.PlanAndAdjust
            var planAndAdjustOp = builder.RegisterParticipantOperation<AllocationRequest, AllocationProposal>(
                allocatorNs,
                new SymbolName("plan_and_adjust"),
                allocatorP,
                (ctx, req) =>
                {
                    // 在局部篡改收到的可变请求标签，确保不影响调用方原对象。
                    req.Tags.Add("allocator-local-tag");

                    // 内层候选 1（Local + 局部校验器）：尝试 Reserved=45，暂存 timerA 与事实，随后被局部校验拒绝。
                    WorkId? timerA = null;
                    var inner1 = ctx.TryCandidate(
                        CandidateValidationMode.Local,
                        c =>
                        {
                            c.Write(reservedKey, 45);
                            timerA = c.Defer(
                                allocatorTimerCmd,
                                "rejected-timer-a",
                                c.CurrentInstant + TimeSpan.FromMinutes(10));
                            c.RecordFact(rejectedInnerFact, "inner-candidate-1-should-rollback");
                            return ParticipantResult.Accept();
                        },
                        localValidator: v => v.Current.Read(reservedKey) <= 35
                            ? ValidationResult.Valid
                            : ValidationResult.Reject("allocator.reserved_above_target", "Reserved 45 exceeds local target 35."));

                    if (!inner1.IsRejected)
                    {
                        return ParticipantResult<AllocationProposal>.Reject("allocator.unexpected", "Inner candidate 1 must reject.");
                    }

                    if (fixture is not null && timerA.HasValue)
                    {
                        fixture.RejectedTimerA = timerA.Value;
                    }

                    // 内层候选 2（Local）：将 Reserved 降至 35，安排 timerB，返回多字段可变聚合 AllocationProposal。
                    WorkId? timerB = null;
                    var inner2 = ctx.TryCandidate(
                        CandidateValidationMode.Local,
                        c =>
                        {
                            c.Write(reservedKey, 35);
                            timerB = c.Defer(
                                allocatorTimerCmd,
                                "accepted-timer-b",
                                c.CurrentInstant + TimeSpan.FromMinutes(20));

                            var targetHold = checked(req.NewBudget - 35);
                            var proposal = new AllocationProposal
                            {
                                NewReserved = 35,
                                TargetReconcilerHold = targetHold,
                                AcceptedTimerSerial = timerB.Value.IssuanceSerial,
                                Steps = ["reduce-reserved-to-35", string.Create(CultureInfo.InvariantCulture, $"request-hold-{targetHold}")],
                            };

                            c.Write(lastProposalKey, proposal);
                            c.RecordFact(acceptedProposalFact, proposal);
                            return ParticipantResult<AllocationProposal>.Accept(proposal);
                        },
                        resultCodec: proposalCodec,
                        localValidator: v => v.Current.Read(reservedKey) == 35
                            ? ValidationResult.Valid
                            : ValidationResult.Reject("allocator.invalid_reserved", "Expected reserved == 35."));

                    if (inner2.IsRejected)
                    {
                        return ParticipantResult<AllocationProposal>.Reject(inner2.Rejection!.Value);
                    }

                    if (fixture is not null && timerB.HasValue)
                    {
                        fixture.AcceptedTimerB = timerB.Value;
                    }

                    return ParticipantResult<AllocationProposal>.Accept(inner2.Value);
                },
                allowedCallers: [plannerP],
                requestCodec: requestCodec,
                resultCodec: proposalCodec);

            var adjustHoldOp = builder.RegisterParticipantOperation<int, int>(
                reconcilerNs,
                new SymbolName("adjust_hold"),
                reconcilerP,
                (ctx, targetHold) =>
                {
                    if (targetHold < 0)
                    {
                        return ParticipantResult<int>.Reject("reconciler.negative_hold", "Held cannot be negative.");
                    }

                    ctx.Write(heldKey, targetHold);
                    return ParticipantResult<int>.Accept(targetHold);
                },
                allowedCallers: [plannerP]);

            var probeFullOnlyCmd = builder.RegisterCommand<ReduceBudgetCommandPayload>(
                plannerNs,
                new SymbolName("probe_full_only"),
                plannerP,
                (ctx, payload) =>
                {
                    // 在中间态（仅降低 Budget 与 Reserved，尚未调 Reconciler：35 + 50 = 85 > 60）使用 Full 校验 -> 必须拒绝。
                    var fullCand = ctx.TryCandidate(
                        CandidateValidationMode.Full,
                        c =>
                        {
                            c.Write(budgetKey, payload.NewBudget);
                            var res = c.Invoke(planAndAdjustOp, new AllocationRequest
                            {
                                NewBudget = payload.NewBudget,
                                CurrentReconcilerHeld = c.ReadCurrent(heldKey),
                                Tags = ["full-probe"],
                            });
                            return res.IsAccepted
                                ? ParticipantResult.Accept()
                                : ParticipantResult.Reject(res.Rejection!.Value);
                        });

                    if (fixture is not null)
                    {
                        fixture.IntermediateFullRejection = fullCand.Rejection;
                    }

                    return fullCand.IsRejected
                        ? CommandResult.Accept()
                        : CommandResult.RejectAndSettle("test.expected_full_rejection", "Intermediate Full candidate should have rejected.");
                },
                allowExternalSubmission: true);

            var reduceBudgetCmd = builder.RegisterCommand<ReduceBudgetCommandPayload>(
                plannerNs,
                new SymbolName("reduce_budget"),
                plannerP,
                (ctx, payload) =>
                {
                    if (payload.VerifyFullRejectedFirst)
                    {
                        var fullAttempt = ctx.TryCandidate(
                            CandidateValidationMode.Full,
                            c =>
                            {
                                c.Write(budgetKey, payload.NewBudget);
                                var r = c.Invoke(planAndAdjustOp, new AllocationRequest
                                {
                                    NewBudget = payload.NewBudget,
                                    CurrentReconcilerHeld = c.ReadCurrent(heldKey),
                                    Tags = ["full-check"],
                                });
                                return r.IsAccepted
                                    ? ParticipantResult.Accept()
                                    : ParticipantResult.Reject(r.Rejection!.Value);
                            });

                        if (fixture is not null)
                        {
                            fixture.IntermediateFullRejection = fullAttempt.Rejection;
                        }

                        if (!fullAttempt.IsRejected)
                        {
                            return CommandResult.RejectAndSettle("planner.full_should_reject", "Expected Full mode rejection.");
                        }
                    }

                    // 外层候选采用 Local 模式（允许协作中途 35 + 50 > 60 暂不满足全局约束）。
                    var request = new AllocationRequest
                    {
                        NewBudget = payload.NewBudget,
                        CurrentReconcilerHeld = ctx.ReadCurrent(heldKey),
                        Tags = ["planner-root"],
                    };

                    var outer = ctx.TryCandidate(
                        CandidateValidationMode.Local,
                        outerCtx =>
                        {
                            outerCtx.Write(budgetKey, payload.NewBudget);
                            var allocRes = outerCtx.Invoke(planAndAdjustOp, request);
                            if (allocRes.IsRejected)
                            {
                                return ParticipantResult<AllocationProposal>.Reject(allocRes.Rejection!.Value);
                            }

                            if (payload.AbortOuterCandidate)
                            {
                                return ParticipantResult<AllocationProposal>.Reject(
                                    "planner.outer_aborted",
                                    "Explicit outer candidate rejection to verify nested rollback.");
                            }

                            return ParticipantResult<AllocationProposal>.Accept(allocRes.Value);
                        },
                        resultCodec: proposalCodec);

                    // 验证被调方对请求 Tags 的修改未回流污染调用方原请求对象。
                    if (request.Tags.Count != 1 || request.Tags[0] != "planner-root")
                    {
                        return CommandResult.RejectAndSettle("isolation.request_mutated", "Request object was unexpectedly mutated.");
                    }

                    if (outer.IsRejected)
                    {
                        if (fixture is not null)
                        {
                            fixture.OuterCandidateWasRejected = true;
                        }

                        return CommandResult.Accept();
                    }

                    // 故意篡改返回聚合 AllocationProposal 的可变列表，验证不会污染已写入的状态与暂存事实。
                    var proposal = outer.Value;
                    proposal.Steps.Add("planner-tampered-step");

                    // 使用强类型建议中的 TargetReconcilerHold（25）同步调 Reconciler 使总和 35 + 25 = 60 <= 60。
                    var recRes = ctx.Invoke(adjustHoldOp, proposal.TargetReconcilerHold);
                    return recRes.IsAccepted
                        ? CommandResult.Accept()
                        : CommandResult.Reject(recRes.Rejection!.Value);
                },
                allowExternalSubmission: true);

            var cancelTimerCmd = builder.RegisterCommand<WorkId>(
                allocatorNs,
                new SymbolName("cancel_allocator_timer"),
                allocatorP,
                (ctx, targetId) =>
                {
                    var cancelled = ctx.CancelWork(targetId);
                    ctx.RecordFact(cancelProbeFact, new TimerCancelProbePayload(targetId, cancelled));
                    return CommandResult.Accept();
                },
                allowExternalSubmission: true);

            var scheduleTimerCmd = builder.RegisterCommand<string>(
                allocatorNs,
                new SymbolName("schedule_allocator_timer"),
                allocatorP,
                (ctx, label) =>
                {
                    var id = ctx.Defer(allocatorTimerCmd, label, ctx.CurrentInstant + TimeSpan.FromMinutes(30));
                    if (fixture is not null)
                    {
                        fixture.LastExtraTimer = id;
                    }

                    return CommandResult.Accept();
                },
                allowExternalSubmission: true);

            // 第 4 个独立参与者 AuditObserver：完全通过 R06 状态变化规则挂载，无需修改 Planner！
            var recordAuditCmd = builder.RegisterCommand<AuditPayload>(
                auditNs,
                new SymbolName("record_audit"),
                auditP,
                (ctx, payload) =>
                {
                    var prev = ctx.ReadBefore(auditCountKey);
                    ctx.Write(auditCountKey, checked(prev + 1));
                    ctx.RecordFact(auditRecordedFact, payload);
                    return CommandResult.Accept();
                },
                allowExternalSubmission: false);

            var auditRuleId = builder.RegisterStateChangeRule(
                new SymbolName("audit_reserved_and_held_changes"),
                [reservedKey.Id, heldKey.Id],
                recordAuditCmd,
                (TransactionValidationView view, out AuditPayload payload) =>
                {
                    payload = new AuditPayload(
                        view.Before.Read(reservedKey),
                        view.Current.Read(reservedKey),
                        view.Before.Read(heldKey),
                        view.Current.Read(heldKey));
                    return true;
                });

            var runtime = builder.Build();
            fixture = new ThreeParticipantFixture(
                runtime,
                budgetKey,
                reservedKey,
                heldKey,
                auditCountKey,
                lastProposalKey,
                reduceBudgetCmd,
                probeFullOnlyCmd,
                cancelTimerCmd,
                scheduleTimerCmd,
                auditRuleId);
            return fixture;
        }

        public void Dispose() => Runtime.Dispose();
    }

    /// <summary>
    /// 验证 R03 / G03：在多参与者协作的中间态（<c>Reserved=35 + Held=50 = 85 &gt; Budget=60</c>）
    /// 对单个参与者使用 <see cref="CandidateValidationMode.Full"/> 会被全局最终约束拒绝并完整回滚。
    /// </summary>
    [Fact]
    public void NestedCollaboration_FullCandidateOnIntermediateState_IsRejected()
    {
        using var fixture = ThreeParticipantFixture.Create();

        Assert.True(fixture.Runtime.SubmitCommand(
            fixture.ProbeFullOnlyCmd,
            new ReduceBudgetCommandPayload(60, AbortOuterCandidate: false, VerifyFullRejectedFirst: false)).IsAdmitted);

        var adv = fixture.Runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.Equal(AdvanceStatus.Completed, adv.Status);
        Assert.NotNull(fixture.IntermediateFullRejection);
        Assert.Equal(RejectionCategory.ConstraintViolation, fixture.IntermediateFullRejection.Value.Category);
        Assert.Equal("constraint.budget_exceeded", fixture.IntermediateFullRejection.Value.Code);

        var snap = fixture.Runtime.GetSnapshot();
        Assert.Equal(100, snap.Read(fixture.BudgetKey));
        Assert.Equal(50, snap.Read(fixture.ReservedKey));
        Assert.Equal(50, snap.Read(fixture.HeldKey));
        Assert.Equal(0, snap.Read(fixture.AuditCountKey));
        Assert.Empty(fixture.Runtime.GetPendingWorkSnapshot());
    }

    /// <summary>
    /// 验证分支 A（R01 / R02 / G01 / G02）：当外层候选拒绝时，已合并的内层候选 2 的写入、
    /// 事实、<see cref="WorkOrderKey.OrderSequence"/> 与 <c>acceptedTimerB</c> 全部级联回滚，
    /// 且 <c>rejectedTimerA</c> 与 <c>acceptedTimerB</c> 的发行序号均永久作废，永不误取消后续新工作。
    /// </summary>
    [Fact]
    public void NestedCollaboration_OuterCandidateRejection_CascadesRollbackAndInvalidatesAllWorkIds()
    {
        using var fixture = ThreeParticipantFixture.Create();

        var admit = fixture.Runtime.SubmitCommand(
            fixture.ReduceBudgetCmd,
            new ReduceBudgetCommandPayload(60, AbortOuterCandidate: true, VerifyFullRejectedFirst: false));
        Assert.True(admit.IsAdmitted);

        var diagBefore = fixture.Runtime.GetDiagnostics();
        var adv = fixture.Runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.Equal(AdvanceStatus.Completed, adv.Status);
        Assert.True(fixture.OuterCandidateWasRejected);

        var diagAfter = fixture.Runtime.GetDiagnostics();
        // OrderSequence 严格回滚（无空洞）；IssuanceSerial 不可逆递增 2（timerA + timerB 均作废）。
        Assert.Equal(diagBefore.LastOrderSequence, diagAfter.LastOrderSequence);
        Assert.Equal(diagBefore.LastWorkIssuanceSerial + 2, diagAfter.LastWorkIssuanceSerial);

        var snap = fixture.Runtime.GetSnapshot();
        Assert.Equal(100, snap.Read(fixture.BudgetKey));
        Assert.Equal(50, snap.Read(fixture.ReservedKey));
        Assert.Equal(50, snap.Read(fixture.HeldKey));
        Assert.Equal(0, snap.Read(fixture.AuditCountKey));
        Assert.Empty(fixture.Runtime.GetPendingWorkSnapshot());
        Assert.All(adv.Commits, c => Assert.Empty(c.Facts));

        var timerA = fixture.RejectedTimerA!.Value;
        var timerB = fixture.AcceptedTimerB!.Value;
        Assert.True(timerB.IssuanceSerial > timerA.IssuanceSerial);

        // 安排新有效定时器 timerC，验证用逃逸的 timerA / timerB 均返回 false 且不伤害 timerC。
        Assert.True(fixture.Runtime.SubmitCommand(fixture.ScheduleAllocatorTimerCmd, "valid-timer-c").IsAdmitted);
        Assert.True(fixture.Runtime.SubmitCommand(fixture.CancelAllocatorTimerCmd, timerA).IsAdmitted);
        Assert.True(fixture.Runtime.SubmitCommand(fixture.CancelAllocatorTimerCmd, timerB).IsAdmitted);

        var probeAdv = fixture.Runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.Equal(AdvanceStatus.Completed, probeAdv.Status);

        var timerC = fixture.LastExtraTimer!.Value;
        Assert.True(timerC.IssuanceSerial > timerB.IssuanceSerial);

        var probes = probeAdv.Commits
            .SelectMany(c => c.Facts)
            .Where(f => f.Name.Value == "timer_cancel_probe")
            .Select(f => f.ReadPayload<TimerCancelProbePayload>())
            .ToList();
        Assert.Equal(2, probes.Count);
        Assert.All(probes, p => Assert.False(p.Cancelled));
        Assert.Contains(fixture.Runtime.GetPendingWorkSnapshot(), w => w.Id.Equals(timerC));
    }

    /// <summary>
    /// 验证分支 B（G01–G05 完整链路）：先验证中间态 <see cref="CandidateValidationMode.Full"/> 被拒，
    /// 再以 <see cref="CandidateValidationMode.Local"/> 接受 <c>Allocator</c> 嵌套试探返回的隔离 <see cref="AllocationProposal"/>
    /// （外部篡改不污染状态与事实），由 <c>Reconciler</c> 补平至 <c>35+25=60 &lt;= 60</c> 顶层提交；
    /// 验证 <c>AuditObserver</c> 通过 R06 规则收到恰好 1 条合并后的同刻后续工作（<c>Microstep == 1</c>）；
    /// 验证 <c>Allocator</c> 取消 <c>rejectedTimerA</c> 返回 <see langword="false"/> 且保留 <c>acceptedTimerB</c>，
    /// 随后可成功取消有效的 <c>acceptedTimerB</c>。
    /// </summary>
    [Fact]
    public void NestedCollaboration_LocalOuterCandidateWithReconcilerAndAuditRule_CommitsCleanly()
    {
        using var fixture = ThreeParticipantFixture.Create();

        Assert.True(fixture.Runtime.SubmitCommand(
            fixture.ReduceBudgetCmd,
            new ReduceBudgetCommandPayload(60, AbortOuterCandidate: false, VerifyFullRejectedFirst: true)).IsAdmitted);

        // 仅执行 1 条工作（Planner 的 reduce_budget），以便直接检查 R06 派生工作的 Microstep == 1 与合并计数。
        var step1 = fixture.Runtime.AdvanceTo(
            LogicalInstant.Zero,
            new AdvanceOptions { MaxWorkItemsOverride = 1 });

        Assert.Equal(AdvanceStatus.BudgetExhausted, step1.Status);
        Assert.True(step1.HasPendingDueWork);
        Assert.NotNull(fixture.IntermediateFullRejection);
        Assert.Equal("constraint.budget_exceeded", fixture.IntermediateFullRejection.Value.Code);

        var snapAfterPlanner = fixture.Runtime.GetSnapshot();
        Assert.Equal(60, snapAfterPlanner.Read(fixture.BudgetKey));
        Assert.Equal(35, snapAfterPlanner.Read(fixture.ReservedKey));
        Assert.Equal(25, snapAfterPlanner.Read(fixture.HeldKey));
        Assert.Equal(0, snapAfterPlanner.Read(fixture.AuditCountKey));

        // 确认内层候选 1 的拒绝事实未提交，且调用方篡改 AllocationProposal.Steps 未污染状态与已提交事实。
        var plannerCommit = Assert.Single(step1.Commits);
        Assert.DoesNotContain(plannerCommit.Facts, f => f.Name.Value == "inner_rejected");

        var proposalFact = Assert.Single(plannerCommit.Facts, f => f.Name.Value == "proposal_staged")
            .ReadPayload<AllocationProposal>();
        Assert.Equal(35, proposalFact.NewReserved);
        Assert.Equal(25, proposalFact.TargetReconcilerHold);
        Assert.DoesNotContain("planner-tampered-step", proposalFact.Steps);

        var storedProposal = snapAfterPlanner.Read(fixture.LastProposalKey);
        Assert.DoesNotContain("planner-tampered-step", storedProposal.Steps);
        Assert.Equal(fixture.AcceptedTimerB!.Value.IssuanceSerial, storedProposal.AcceptedTimerSerial);

        // 检查待处理索引：仅有 1 条 R06 合并派生的 record_audit（microstep=1）与 1 条 acceptedTimerB（T=20）。
        var pending = fixture.Runtime.GetPendingWorkSnapshot();
        var auditWork = Assert.Single(pending, w => w.Operation.Name.Value == "record_audit");
        Assert.Equal(LogicalInstant.Zero, auditWork.OrderKey.EffectiveAt);
        Assert.Equal(1L, auditWork.OrderKey.Microstep);
        Assert.Equal(WorkIssuerKind.StateChangeRule, auditWork.Issuer.Kind);
        Assert.Equal(fixture.AuditRuleId.Index, auditWork.Issuer.RuleIndex);

        var rejectedTimerA = fixture.RejectedTimerA!.Value;
        var acceptedTimerB = fixture.AcceptedTimerB!.Value;
        Assert.DoesNotContain(pending, w => w.Id.Equals(rejectedTimerA));
        Assert.Contains(pending, w => w.Id.Equals(acceptedTimerB));

        // 执行同刻微步 1 的 AuditObserver 后续工作。
        var step2 = fixture.Runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.Equal(AdvanceStatus.Completed, step2.Status);
        Assert.Equal(1, fixture.Runtime.GetSnapshot().Read(fixture.AuditCountKey));

        var auditFact = step2.Commits
            .SelectMany(c => c.Facts)
            .Single(f => f.Name.Value == "audit_recorded")
            .ReadPayload<AuditPayload>();
        Assert.Equal(new AuditPayload(50, 35, 50, 25), auditFact);

        // 验证取消 rejectedTimerA 返回 false 且 acceptedTimerB 完好；随后取消 acceptedTimerB 返回 true。
        Assert.True(fixture.Runtime.SubmitCommand(fixture.CancelAllocatorTimerCmd, rejectedTimerA).IsAdmitted);
        var cancelRejectedAdv = fixture.Runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.Equal(AdvanceStatus.Completed, cancelRejectedAdv.Status);

        var cancelAResult = cancelRejectedAdv.Commits
            .SelectMany(c => c.Facts)
            .Single(f => f.Name.Value == "timer_cancel_probe")
            .ReadPayload<TimerCancelProbePayload>();
        Assert.Equal(rejectedTimerA, cancelAResult.WorkId);
        Assert.False(cancelAResult.Cancelled);
        Assert.Contains(fixture.Runtime.GetPendingWorkSnapshot(), w => w.Id.Equals(acceptedTimerB));

        Assert.True(fixture.Runtime.SubmitCommand(fixture.CancelAllocatorTimerCmd, acceptedTimerB).IsAdmitted);
        var cancelAcceptedAdv = fixture.Runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.Equal(AdvanceStatus.Completed, cancelAcceptedAdv.Status);

        var cancelBResult = cancelAcceptedAdv.Commits
            .SelectMany(c => c.Facts)
            .Single(f => f.Name.Value == "timer_cancel_probe")
            .ReadPayload<TimerCancelProbePayload>();
        Assert.Equal(acceptedTimerB, cancelBResult.WorkId);
        Assert.True(cancelBResult.Cancelled);
        Assert.Empty(fixture.Runtime.GetPendingWorkSnapshot());
    }

    /// <summary>
    /// 验证 G10 事务内可靠发件箱扩展原型（§6.5）：
    /// 连续多次提交且中间零外部轮询时不丢任何记录（即使 <see cref="KernelRuntime.GetLatestFacts"/> 仅保留末次提交）；
    /// 满载时可干净拒绝或阻塞而不丢记录、不产生半提交；显式确认后原子移除并支持阻塞恢复重试。
    /// </summary>
    [Fact]
    public void OutboxExtension_AtomicReliableRecordsAcrossUnpolledCommitsCapacityAndAck()
    {
        var (runtime, orderCountKey, outboxKey, recordOrderCmd, ackCmd) = BuildOutboxRuntime(maxCapacity: 3);
        using (runtime)
        {
            // 连续提交 3 笔订单并在单次 AdvanceTo 中完成全部提交（中间零外部轮询）。
            Assert.True(runtime.SubmitCommand(recordOrderCmd, new RecordOrderPayload("ord-1", false)).IsAdmitted);
            Assert.True(runtime.SubmitCommand(recordOrderCmd, new RecordOrderPayload("ord-2", false)).IsAdmitted);
            Assert.True(runtime.SubmitCommand(recordOrderCmd, new RecordOrderPayload("ord-3", false)).IsAdmitted);

            var batch = runtime.AdvanceTo(LogicalInstant.Zero);
            Assert.Equal(AdvanceStatus.Completed, batch.Status);
            Assert.Equal(3, batch.Commits.Length);

            // GetLatestFacts() 仅保留最后一次提交的 1 条事实（R10 便捷投影语义），但 Outbox 完整保留全部 3 条。
            var latestFacts = runtime.GetLatestFacts();
            var latest = Assert.Single(latestFacts);
            Assert.Equal("ord-3", latest.ReadPayload<string>());

            var snap = runtime.GetSnapshot();
            Assert.Equal(3, snap.Read(orderCountKey));
            var outbox = snap.Read(outboxKey);
            Assert.Equal(new long[] { 1L, 2L, 3L }, outbox.PendingRecords.Select(r => r.RecordId).ToArray());
            Assert.Equal(new[] { "ord-1", "ord-2", "ord-3" }, outbox.PendingRecords.Select(r => r.Payload).ToArray());

            // 满载测试 1：SettleAndConsume 拒绝，Domain.OrderCount 与 Outbox 同步回滚，零记录丢失。
            Assert.True(runtime.SubmitCommand(recordOrderCmd, new RecordOrderPayload("ord-4-reject", false)).IsAdmitted);
            var fullReject = runtime.AdvanceTo(LogicalInstant.Zero);
            Assert.Equal(AdvanceStatus.Completed, fullReject.Status);
            var rejectCommit = Assert.Single(fullReject.Commits);
            Assert.Equal(CommitKind.WorkRejectionSettlement, rejectCommit.Kind);
            Assert.Equal(RejectionCategory.CapacityExceeded, rejectCommit.Rejection!.Value.Category);
            Assert.Equal("outbox.capacity_exceeded", rejectCommit.Rejection!.Value.Code);
            Assert.Equal(3, runtime.GetSnapshot().Read(orderCountKey));
            Assert.Equal(3, runtime.GetSnapshot().Read(outboxKey).PendingRecords.Count);

            // 满载测试 2：BlockForRecovery 阻塞，人工执行 Ack 腾出槽位后再重试阻塞订单成功。
            var blockedAdmit = runtime.SubmitCommand(recordOrderCmd, new RecordOrderPayload("ord-4-block", true));
            Assert.True(blockedAdmit.IsAdmitted);
            var fullBlock = runtime.AdvanceTo(LogicalInstant.Zero);
            Assert.Equal(AdvanceStatus.Blocked, fullBlock.Status);
            Assert.Equal(RuntimeStatus.Blocked, runtime.Status);
            Assert.Equal(3, runtime.GetSnapshot().Read(orderCountKey));

            var ack1Admit = runtime.SubmitCommand(ackCmd, 1L);
            Assert.True(ack1Admit.IsAdmitted);
            var manualAck = runtime.ExecuteManualCommandWhenBlocked(ack1Admit.WorkId!.Value);
            Assert.Equal(RecoveryStatus.Succeeded, manualAck.Status);
            Assert.Equal(new long[] { 2L, 3L }, runtime.GetSnapshot().Read(outboxKey).PendingRecords.Select(r => r.RecordId).ToArray());

            var retry = runtime.RetryBlockedWork(blockedAdmit.WorkId!.Value);
            Assert.Equal(RecoveryStatus.Succeeded, retry.Status);
            Assert.Equal(RuntimeStatus.Running, runtime.Status);

            var afterRetry = runtime.GetSnapshot();
            Assert.Equal(4, afterRetry.Read(orderCountKey));
            Assert.Equal(new long[] { 2L, 3L, 4L }, afterRetry.Read(outboxKey).PendingRecords.Select(r => r.RecordId).ToArray());
            Assert.Equal("ord-4-block", afterRetry.Read(outboxKey).PendingRecords[^1].Payload);

            // 重复确认已移除记录 1 应干净拒绝，不影响剩余记录。
            Assert.True(runtime.SubmitCommand(ackCmd, 1L).IsAdmitted);
            var dupAck = runtime.AdvanceTo(LogicalInstant.Zero);
            Assert.Equal(AdvanceStatus.Completed, dupAck.Status);
            Assert.Equal(CommitKind.WorkRejectionSettlement, Assert.Single(dupAck.Commits).Kind);
            Assert.Equal(3, runtime.GetSnapshot().Read(outboxKey).PendingRecords.Count);
        }
    }

    /// <summary>
    /// 验证 G10 非阻塞隔离：外部慢读者线程暂停持有历史 <see cref="StateSnapshot"/> 与
    /// <see cref="CommitHistoryPage"/> 时，不会阻塞单逻辑写者持续提交，且旧快照内容保持恒定不变。
    /// </summary>
    [Fact]
    public async Task OutboxExtension_SlowExternalReader_DoesNotBlockSingleWriterCommits()
    {
        var (runtime, orderCountKey, outboxKey, recordOrderCmd, ackCmd) = BuildOutboxRuntime(maxCapacity: 64);
        using (runtime)
        {
            Assert.True(runtime.SubmitCommand(recordOrderCmd, new RecordOrderPayload("seed-order", false)).IsAdmitted);
            Assert.Equal(AdvanceStatus.Completed, runtime.AdvanceTo(LogicalInstant.Zero).Status);

            using var readerAcquired = new ManualResetEventSlim(false);
            using var releaseReader = new ManualResetEventSlim(false);

            StateSnapshot? heldSnapshot = null;
            CommitHistoryPage? heldHistory = null;
            int? countSeenAfterResume = null;
            int? outboxCountSeenAfterResume = null;

            var readerTask = Task.Run(() =>
            {
                heldSnapshot = runtime.GetSnapshot();
                heldHistory = runtime.ReadCommitHistory(new Revision(1));
                readerAcquired.Set();

                // 模拟外部慢消费者在处理快照期间长时间停顿。
                Assert.True(releaseReader.Wait(TimeSpan.FromSeconds(10)));

                countSeenAfterResume = heldSnapshot.Read(orderCountKey);
                outboxCountSeenAfterResume = heldSnapshot.Read(outboxKey).PendingRecords.Count;
            });

            Assert.True(readerAcquired.Wait(TimeSpan.FromSeconds(5)));

            // 写者线程在慢读者暂停期间连续完成 20 笔下单与 10 笔确认提交，应无阻塞快速完成。
            for (var i = 1; i <= 20; i++)
            {
                var code = string.Create(CultureInfo.InvariantCulture, $"order-{i}");
                Assert.True(runtime.SubmitCommand(recordOrderCmd, new RecordOrderPayload(code, false)).IsAdmitted);
                Assert.Equal(AdvanceStatus.Completed, runtime.AdvanceTo(LogicalInstant.Zero).Status);
            }

            for (long id = 2; id <= 11; id++)
            {
                Assert.True(runtime.SubmitCommand(ackCmd, id).IsAdmitted);
                Assert.Equal(AdvanceStatus.Completed, runtime.AdvanceTo(LogicalInstant.Zero).Status);
            }

            var currentSnap = runtime.GetSnapshot();
            Assert.Equal(21, currentSnap.Read(orderCountKey));
            Assert.Equal(11, currentSnap.Read(outboxKey).PendingRecords.Count);

            releaseReader.Set();
            await readerTask.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.NotNull(heldSnapshot);
            Assert.NotNull(heldHistory);
            Assert.True(currentSnap.Revision > heldSnapshot!.Revision);
            Assert.Equal(1, countSeenAfterResume);
            Assert.Equal(1, outboxCountSeenAfterResume);
        }
    }

    private static (
        KernelRuntime Runtime,
        StateKey<int> OrderCountKey,
        StateKey<OutboxQueueState> OutboxKey,
        CommandKey<RecordOrderPayload> RecordOrderCmd,
        CommandKey<long> AckCmd)
        BuildOutboxRuntime(int maxCapacity)
    {
        var builder = new RuntimeBuilder(new RuntimeOptions { CommitHistoryCapacity = 16 });
        var domainNs = new NamespaceId("ext.domain");
        var outboxNs = new NamespaceId("ext.outbox");

        var domainP = builder.RegisterParticipant(domainNs, new SymbolName("orders"));
        var outboxP = builder.RegisterParticipant(outboxNs, new SymbolName("outbox"));

        var domainOwner = builder.RegisterOwner(domainNs, new SymbolName("orders"), domainP);
        var outboxOwner = builder.RegisterOwner(outboxNs, new SymbolName("outbox"), outboxP);

        var orderCountKey = builder.RegisterDirectState(domainOwner, new SymbolName("order_count"), 0);
        var outboxKey = builder.RegisterCodecState(
            outboxOwner,
            new SymbolName("queue"),
            new JsonValueCodec<OutboxQueueState>(),
            new OutboxQueueState { MaxCapacity = maxCapacity });

        var orderCreatedFact = builder.RegisterFact<string>(domainNs, new SymbolName("order_created"), domainP);

        var enqueueOp = builder.RegisterParticipantOperation<OutboxEnqueueRequest, long>(
            outboxNs,
            new SymbolName("enqueue"),
            outboxP,
            (ctx, req) =>
            {
                var state = ctx.ReadCurrent(outboxKey);
                if (state.PendingRecords.Count >= state.MaxCapacity)
                {
                    return ParticipantResult<long>.Reject(new RejectionReason(
                        RejectionCategory.CapacityExceeded,
                        "outbox.capacity_exceeded",
                        string.Create(CultureInfo.InvariantCulture, $"Outbox reached max capacity {state.MaxCapacity}.")));
                }

                var nextId = checked(state.LastRecordId + 1);
                state.LastRecordId = nextId;
                state.PendingRecords.Add(new OutboxRecord
                {
                    RecordId = nextId,
                    Topic = req.Topic,
                    Payload = req.Payload,
                    CreatedAtTicks = ctx.CurrentInstant.Ticks,
                });

                ctx.Write(outboxKey, state);
                return ParticipantResult<long>.Accept(nextId);
            },
            allowedCallers: [domainP]);

        var recordOrderCmd = builder.RegisterCommand<RecordOrderPayload>(
            domainNs,
            new SymbolName("record_order"),
            domainP,
            (ctx, payload) =>
            {
                var current = ctx.ReadCurrent(orderCountKey);
                ctx.Write(orderCountKey, checked(current + 1));

                var enqueueRes = ctx.Invoke(enqueueOp, new OutboxEnqueueRequest("orders.created", payload.OrderCode));
                if (enqueueRes.IsRejected)
                {
                    return payload.BlockOnFull
                        ? CommandResult.RejectAndBlock(enqueueRes.Rejection!.Value)
                        : CommandResult.RejectAndSettle(enqueueRes.Rejection!.Value);
                }

                ctx.RecordFact(orderCreatedFact, payload.OrderCode);
                return CommandResult.Accept();
            },
            allowExternalSubmission: true,
            defaultRejectionDisposition: CommandRejectionDisposition.SettleAndConsume);

        var ackCmd = builder.RegisterCommand<long>(
            outboxNs,
            new SymbolName("acknowledge"),
            outboxP,
            (ctx, recordId) =>
            {
                var state = ctx.ReadCurrent(outboxKey);
                var idx = state.PendingRecords.FindIndex(r => r.RecordId == recordId);
                if (idx < 0)
                {
                    return CommandResult.RejectAndSettle(
                        "outbox.record_not_found",
                        string.Create(CultureInfo.InvariantCulture, $"Outbox record {recordId} not found."));
                }

                state.PendingRecords.RemoveAt(idx);
                ctx.Write(outboxKey, state);
                return CommandResult.Accept();
            },
            allowExternalSubmission: true,
            defaultRejectionDisposition: CommandRejectionDisposition.SettleAndConsume,
            allowManualExecutionWhenBlocked: true);

        return (builder.Build(), orderCountKey, outboxKey, recordOrderCmd, ackCmd);
    }
}
