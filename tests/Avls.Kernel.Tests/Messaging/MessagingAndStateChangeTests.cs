// ============================================================================
// 模块分层：Test - Layer 1 Messaging 验收测试（Avls.Kernel.Tests.Messaging）
// 文件职责：验证五类消息语义（Query、Command、ParticipantOperation、Defer、RecordFact）、
//           R04/G04 强类型同步参与者调用链与可变 Codec 双向隔离、直接拒绝与候选试探隔离、
//           重复注册与最小权限/跨实例/默认值毒化防护，以及 R06/G05 静态状态变化路由规则。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Messaging;
using Avls.Kernel.Primitives;
using Avls.Kernel.Runtime;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Tests.Messaging;

/// <summary>
/// 针对 <c>Avls.Kernel.Messaging</c> 五类消息语义、R04/G04 强类型参与者协作与 R06/G05 状态变化路由的验收测试。
/// </summary>
public sealed class MessagingAndStateChangeTests
{
    private static readonly NamespaceId TestNs = new("test.messaging");
    private static readonly NamespaceId AlphaNs = new("mod.alpha");
    private static readonly NamespaceId BetaNs = new("mod.beta");
    private static readonly NamespaceId GammaNs = new("mod.gamma");
    private static readonly NamespaceId ObserverNs = new("mod.observer");

    private readonly record struct ProposalStep(
        string Stage,
        int AllocatedUnits,
        int RemainingBudget,
        ImmutableArray<string> Trail);

    private sealed class MutableEnvelope
    {
        public string Label { get; set; } = string.Empty;
        public int Amount { get; set; }
        public List<string> Tags { get; set; } = [];
    }

    private sealed class MutableProposal
    {
        public string PlanCode { get; set; } = string.Empty;
        public int ApprovedAmount { get; set; }
        public List<string> Steps { get; set; } = [];
    }

    private sealed class MutableFactPayload
    {
        public string EventTag { get; set; } = string.Empty;
        public List<int> Values { get; set; } = [];
    }

    /// <summary>
    /// 验证五类消息语义端到端协同：外部/事务内只读查询（含 Codec 隔离与 Before/Current 区分）、
    /// 顶层命令、同步参与者调用、延迟命令（同刻下一微步与未来时刻）及事实记录。
    /// </summary>
    [Fact]
    public void FiveMessageSemantics_EndToEnd_QueryCommandInvokeDeferAndRecordFact()
    {
        var envelopeCodec = new JsonValueCodec<MutableEnvelope>();
        var factCodec = new JsonValueCodec<MutableFactPayload>();

        var builder = new RuntimeBuilder();
        var pA = builder.RegisterParticipant(AlphaNs, new SymbolName("actor_a"));
        var pB = builder.RegisterParticipant(BetaNs, new SymbolName("actor_b"));
        var ownA = builder.RegisterOwner(AlphaNs, new SymbolName("state_a"), pA);
        var ownB = builder.RegisterOwner(BetaNs, new SymbolName("state_b"), pB);

        var counterA = builder.RegisterDirectState(ownA, new SymbolName("counter"), 10);
        var counterB = builder.RegisterDirectState(ownB, new SymbolName("counter"), 100);
        var logState = builder.RegisterDirectState(ownA, new SymbolName("log"), string.Empty);

        var sumQuery = builder.RegisterQuery<MutableEnvelope, MutableEnvelope>(
            TestNs,
            new SymbolName("sum_query"),
            (view, req) =>
            {
                var total = view.Read(counterA) + view.Read(counterB) + req.Amount;
                req.Tags.Add("mutated-inside-query");
                return new MutableEnvelope
                {
                    Label = $"{req.Label}:{total}",
                    Amount = total,
                    Tags = [.. req.Tags],
                };
            },
            requestCodec: envelopeCodec,
            resultCodec: envelopeCodec);

        var factA = builder.RegisterFact<MutableFactPayload>(
            AlphaNs,
            new SymbolName("step_done"),
            pA,
            payloadCodec: factCodec);

        var addBOp = builder.RegisterParticipantOperation<int, int>(
            BetaNs,
            new SymbolName("add_b"),
            pB,
            (ctx, delta) =>
            {
                var updated = ctx.ReadCurrent(counterB) + delta;
                ctx.Write(counterB, updated);
                return ParticipantResult<int>.Accept(updated);
            },
            allowedCallers: [pA]);

        var executionTrace = new List<(string Name, LogicalInstant Instant)>();

        var followUpCmd = builder.RegisterCommand<string>(
            AlphaNs,
            new SymbolName("follow_up"),
            pA,
            (ctx, tag) =>
            {
                executionTrace.Add((tag, ctx.CurrentInstant));
                ctx.Write(logState, ctx.ReadCurrent(logState) + tag + ";");
                return CommandResult.Accept();
            },
            allowExternalSubmission: false,
            allowedDeferredCallers: [pA]);

        int? observedBefore = null;
        int? observedCurrent = null;
        WorkId sameInstantDeferredId = default;
        WorkId futureDeferredId = default;

        var startCmd = builder.RegisterCommand<int>(
            AlphaNs,
            new SymbolName("start"),
            pA,
            (ctx, delta) =>
            {
                ctx.Write(counterA, ctx.ReadBefore(counterA) + delta);

                // QueryBefore 应读取提交基线（10 + 100 + 1 = 111），不受草稿写入影响。
                var reqBefore = new MutableEnvelope { Label = "before", Amount = 1, Tags = ["orig"] };
                var resBefore = ctx.QueryBefore(sumQuery, reqBefore);
                observedBefore = resBefore.Amount;
                Assert.Equal<string>(new[] { "orig" }, reqBefore.Tags);

                // 通过 Invoke 同步更新参与者 B，再通过 QueryCurrent 观察最新联合草稿。
                var invokeRes = ctx.Invoke(addBOp, 20);
                Assert.True(invokeRes.IsAccepted);
                Assert.Equal(120, invokeRes.Value);

                var resCurrent = ctx.QueryCurrent(sumQuery, new MutableEnvelope { Label = "curr", Amount = 2 });
                observedCurrent = resCurrent.Amount;

                // 延迟安排一条同刻后续命令（microstep + 1）与一条未来时刻命令（T=50）。
                sameInstantDeferredId = ctx.Defer(followUpCmd, "same_instant");
                futureDeferredId = ctx.Defer(followUpCmd, "future_50", effectiveAt: new LogicalInstant(50));

                // 暂存可变事实并在暂存后立即原地篡改原对象，验证已冻结事实不受影响。
                var payload = new MutableFactPayload { EventTag = "started", Values = [1, 2] };
                ctx.RecordFact(factA, payload);
                payload.EventTag = "corrupted";
                payload.Values.Add(999);

                return CommandResult.Accept();
            });

        using var runtime = builder.Build();

        // 外部只读查询（验证请求/结果隔离，且不递增版本号）。
        var extReq = new MutableEnvelope { Label = "ext", Amount = 5, Tags = ["caller"] };
        var extRes = runtime.ExecuteQuery(sumQuery, extReq);
        Assert.Equal(115, extRes.Amount);
        Assert.Equal<string>(new[] { "caller" }, extReq.Tags);
        Assert.Equal(Revision.Zero, runtime.GetSnapshot().Revision);

        var admission = runtime.SubmitCommand(startCmd, 7);
        Assert.True(admission.IsAdmitted);

        // 先推进到 T=0，仅执行 start 与同刻 follow_up，不执行 T=50。
        var adv0 = runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.Equal(AdvanceStatus.Completed, adv0.Status);
        Assert.Equal(111, observedBefore);
        Assert.Equal(139, observedCurrent); // (10 + 7) + (100 + 20) + 2
        Assert.True(sameInstantDeferredId.IsValid);
        Assert.True(futureDeferredId.IsValid);
        Assert.Equal(2, adv0.Commits.Length);
        Assert.Single(executionTrace);
        Assert.Equal(("same_instant", LogicalInstant.Zero), executionTrace[0]);

        var startCommit = adv0.Commits[0];
        var committedFact = Assert.Single(startCommit.Facts);
        Assert.Equal(new FactCoordinate(runtime.Id, startCommit.Revision, 0), committedFact.Coordinate);
        var readFact1 = committedFact.ReadPayload<MutableFactPayload>();
        Assert.Equal("started", readFact1.EventTag);
        Assert.Equal<int>(new[] { 1, 2 }, readFact1.Values);
        readFact1.Values.Add(777);
        var readFact2 = committedFact.ReadPayload<MutableFactPayload>();
        Assert.Equal<int>(new[] { 1, 2 }, readFact2.Values);

        // 推进到 T=50 执行未来命令。
        var adv50 = runtime.AdvanceTo(new LogicalInstant(50));
        Assert.Equal(AdvanceStatus.Completed, adv50.Status);
        Assert.Equal(2, executionTrace.Count);
        Assert.Equal(("future_50", new LogicalInstant(50)), executionTrace[1]);

        var snap = runtime.GetSnapshot();
        Assert.Equal(17, snap.Read(counterA));
        Assert.Equal(120, snap.Read(counterB));
        Assert.Equal("same_instant;future_50;", snap.Read(logState));
    }

    /// <summary>
    /// R04 / G04：验证强类型 <see cref="ParticipantOperation{TRequest, TResult}"/> 在三步调用链
    /// <c>A -&gt; B -&gt; C</c> 中返回多字段结构化计划结果，无需共享临时状态槽位，且调用深度严格递增。
    /// </summary>
    [Fact]
    public void ParticipantInvocation_ThreeStepChain_ReturnsStructuredProposal()
    {
        var builder = new RuntimeBuilder();
        var pA = builder.RegisterParticipant(AlphaNs, new SymbolName("a"));
        var pB = builder.RegisterParticipant(BetaNs, new SymbolName("b"));
        var pC = builder.RegisterParticipant(GammaNs, new SymbolName("c"));

        var ownA = builder.RegisterOwner(AlphaNs, new SymbolName("own_a"), pA);
        var ownB = builder.RegisterOwner(BetaNs, new SymbolName("own_b"), pB);
        var ownC = builder.RegisterOwner(GammaNs, new SymbolName("own_c"), pC);

        var finalPlanState = builder.RegisterUninitializedDirectState<ProposalStep>(ownA, new SymbolName("final_plan"));
        var reservedB = builder.RegisterDirectState(ownB, new SymbolName("reserved"), 0);
        var reservedC = builder.RegisterDirectState(ownC, new SymbolName("reserved"), 0);

        var observedDepths = new List<(string Who, int Depth)>();

        var opC = builder.RegisterParticipantOperation<ProposalStep, ProposalStep>(
            GammaNs,
            new SymbolName("reserve_c"),
            pC,
            (ctx, req) =>
            {
                observedDepths.Add(("C", ctx.CallDepth));
                const int grantC = 15;
                ctx.Write(reservedC, ctx.ReadCurrent(reservedC) + grantC);
                return ParticipantResult<ProposalStep>.Accept(new ProposalStep(
                    "C",
                    req.AllocatedUnits + grantC,
                    req.RemainingBudget - grantC,
                    req.Trail.Add("C:+15")));
            },
            allowedCallers: [pB]);

        var opB = builder.RegisterParticipantOperation<ProposalStep, ProposalStep>(
            BetaNs,
            new SymbolName("reserve_b"),
            pB,
            (ctx, req) =>
            {
                observedDepths.Add(("B", ctx.CallDepth));
                const int grantB = 25;
                ctx.Write(reservedB, ctx.ReadCurrent(reservedB) + grantB);
                var toC = new ProposalStep(
                    "B",
                    req.AllocatedUnits + grantB,
                    req.RemainingBudget - grantB,
                    req.Trail.Add("B:+25"));
                var fromC = ctx.Invoke(opC, toC);
                Assert.True(fromC.IsAccepted);
                return ParticipantResult<ProposalStep>.Accept(fromC.Value with
                {
                    Stage = "B->C",
                    Trail = fromC.Value.Trail.Add("B:ack"),
                });
            },
            allowedCallers: [pA]);

        var cmdA = builder.RegisterCommand<int>(
            AlphaNs,
            new SymbolName("plan"),
            pA,
            (ctx, budget) =>
            {
                observedDepths.Add(("A", ctx.CallDepth));
                var seed = new ProposalStep("A", 0, budget, ImmutableArray.Create("A:init"));
                var proposal = ctx.Invoke(opB, seed);
                Assert.True(proposal.IsAccepted);
                ctx.Write(finalPlanState, proposal.Value with { Stage = "committed" });
                return CommandResult.Accept();
            });

        using var runtime = builder.Build();
        runtime.SubmitCommand(cmdA, 100);
        var receipt = runtime.AdvanceTo(LogicalInstant.Zero);

        Assert.Equal(AdvanceStatus.Completed, receipt.Status);
        Assert.Equal<(string, int)>(new[] { ("A", 1), ("B", 2), ("C", 3) }, observedDepths);

        var snap = runtime.GetSnapshot();
        Assert.Equal(25, snap.Read(reservedB));
        Assert.Equal(15, snap.Read(reservedC));
        var finalPlan = snap.Read(finalPlanState);
        Assert.Equal("committed", finalPlan.Stage);
        Assert.Equal(40, finalPlan.AllocatedUnits);
        Assert.Equal(60, finalPlan.RemainingBudget);
        Assert.Equal<string>(new[] { "A:init", "B:+25", "C:+15", "B:ack" }, finalPlan.Trail);
    }

    /// <summary>
    /// R04 / G04：验证可变 Codec 请求与可变 Codec 返回值在被调方返回后篡改及调用方接收后篡改时，
    /// 均不会污染调用方原请求、草稿状态、已提交快照或后续读取。
    /// </summary>
    [Fact]
    public void ParticipantInvocation_MutableCodecRequestAndResult_MutatedAfterBoundary_RemainsIsolated()
    {
        var reqCodec = new JsonValueCodec<MutableEnvelope>();
        var resCodec = new JsonValueCodec<MutableProposal>();

        var builder = new RuntimeBuilder();
        var pA = builder.RegisterParticipant(AlphaNs, new SymbolName("caller"));
        var pB = builder.RegisterParticipant(BetaNs, new SymbolName("callee"));
        var ownA = builder.RegisterOwner(AlphaNs, new SymbolName("own_a"), pA);
        var ownB = builder.RegisterOwner(BetaNs, new SymbolName("own_b"), pB);

        var storedPlanA = builder.RegisterUninitializedCodecState(ownA, new SymbolName("plan"), resCodec);
        var storedReqB = builder.RegisterUninitializedCodecState(ownB, new SymbolName("last_req"), reqCodec);

        MutableEnvelope? calleeCapturedRequest = null;
        MutableProposal? calleeCapturedResult = null;

        var proposeOp = builder.RegisterParticipantOperation<MutableEnvelope, MutableProposal>(
            BetaNs,
            new SymbolName("propose"),
            pB,
            (ctx, req) =>
            {
                ctx.Write(storedReqB, req);
                calleeCapturedRequest = req;
                // 被调方原地篡改收到的请求对象。
                req.Label = "tampered-by-callee";
                req.Amount = -999;
                req.Tags.Add("callee-tag");

                var proposal = new MutableProposal
                {
                    PlanCode = "PLAN-42",
                    ApprovedAmount = 42,
                    Steps = ["s1", "s2"],
                };
                calleeCapturedResult = proposal;
                return ParticipantResult<MutableProposal>.Accept(proposal);
            },
            allowedCallers: [pA],
            requestCodec: reqCodec,
            resultCodec: resCodec);

        var runCmd = builder.RegisterCommand<Unit>(
            AlphaNs,
            new SymbolName("run"),
            pA,
            (ctx, _) =>
            {
                var request = new MutableEnvelope
                {
                    Label = "clean-req",
                    Amount = 42,
                    Tags = ["t1"],
                };

                var result = ctx.Invoke(proposeOp, request);
                Assert.True(result.IsAccepted);

                // 被调方对入参副本的修改不得影响调用方原对象。
                Assert.Equal("clean-req", request.Label);
                Assert.Equal(42, request.Amount);
                Assert.Equal<string>(new[] { "t1" }, request.Tags);

                // 模拟被调方在返回后通过保留的引用篡改其返回对象与请求对象。
                Assert.NotNull(calleeCapturedResult);
                Assert.NotNull(calleeCapturedRequest);
                calleeCapturedResult!.PlanCode = "CORRUPTED-BY-CALLEE";
                calleeCapturedResult.ApprovedAmount = -1;
                calleeCapturedResult.Steps.Add("evil-callee");
                calleeCapturedRequest!.Tags.Add("evil-req");

                var callerView = result.Value;
                Assert.Equal("PLAN-42", callerView.PlanCode);
                Assert.Equal(42, callerView.ApprovedAmount);
                Assert.Equal<string>(new[] { "s1", "s2" }, callerView.Steps);

                ctx.Write(storedPlanA, callerView);

                // 调用方写入后原地篡改收到的结果对象。
                callerView.PlanCode = "CORRUPTED-BY-CALLER";
                callerView.ApprovedAmount = -2;
                callerView.Steps.Add("evil-caller");

                // 再次从当前草稿读取必须保持干净。
                var draftPlan = ctx.ReadCurrent(storedPlanA);
                Assert.Equal("PLAN-42", draftPlan.PlanCode);
                Assert.Equal(42, draftPlan.ApprovedAmount);
                Assert.Equal<string>(new[] { "s1", "s2" }, draftPlan.Steps);

                return CommandResult.Accept();
            });

        using var runtime = builder.Build();
        runtime.SubmitCommand(runCmd, Unit.Value);
        var receipt = runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.Equal(AdvanceStatus.Completed, receipt.Status);

        var snap = runtime.GetSnapshot();
        var committedPlan = snap.Read(storedPlanA);
        Assert.Equal("PLAN-42", committedPlan.PlanCode);
        Assert.Equal(42, committedPlan.ApprovedAmount);
        Assert.Equal<string>(new[] { "s1", "s2" }, committedPlan.Steps);

        // 外部读者修改快照返回值后，再次读取快照仍保持隔离。
        committedPlan.Steps.Add("evil-reader");
        Assert.Equal<string>(new[] { "s1", "s2" }, snap.Read(storedPlanA).Steps);

        var committedReq = snap.Read(storedReqB);
        Assert.Equal("clean-req", committedReq.Label);
        Assert.Equal(42, committedReq.Amount);
        Assert.Equal<string>(new[] { "t1" }, committedReq.Tags);
    }

    /// <summary>
    /// R04 / G04：验证参与者正常拒绝返回结构化 <see cref="RejectionReason"/> 而不抛异常；
    /// 直接调用拒绝会立即将当前草稿标记为拒绝态，即使调用方忽略返回值并返回 Accept 也绝不能提交。
    /// </summary>
    [Fact]
    public void ParticipantInvocation_DirectRejection_MarksDraftRejectedEvenIfCallerIgnoresIt()
    {
        var builder = new RuntimeBuilder();
        var pA = builder.RegisterParticipant(AlphaNs, new SymbolName("a"));
        var pB = builder.RegisterParticipant(BetaNs, new SymbolName("b"));
        var ownA = builder.RegisterOwner(AlphaNs, new SymbolName("own_a"), pA);
        var ownB = builder.RegisterOwner(BetaNs, new SymbolName("own_b"), pB);

        var valA = builder.RegisterDirectState(ownA, new SymbolName("val"), 1);
        var valB = builder.RegisterDirectState(ownB, new SymbolName("val"), 2);

        var expectedReason = new RejectionReason(RejectionCategory.RuleViolation, "quota.insufficient", "Not enough quota.");
        var rejectOp = builder.RegisterParticipantOperation<int, int>(
            BetaNs,
            new SymbolName("reject_op"),
            pB,
            (ctx, amount) =>
            {
                // 被调方在拒绝前写入的局部状态也必须随草稿回滚。
                ctx.Write(valB, amount);
                return ParticipantResult<int>.Reject(expectedReason);
            },
            allowedCallers: [pA]);

        RejectionReason? seenByCaller = null;
        var ignoreRejectionCmd = builder.RegisterCommand<Unit>(
            AlphaNs,
            new SymbolName("ignore_reject"),
            pA,
            (ctx, _) =>
            {
                ctx.Write(valA, 999);
                var res = ctx.Invoke(rejectOp, 888);
                Assert.True(res.IsRejected);
                seenByCaller = res.Rejection;
                Assert.Throws<InvalidOperationException>(() => { var ignored = res.Value; });

                // 刻意忽略拒绝并返回 Accept，内核必须拦截提交并回滚。
                return CommandResult.Accept();
            },
            defaultRejectionDisposition: CommandRejectionDisposition.SettleAndConsume);

        using var runtime = builder.Build();
        runtime.SubmitCommand(ignoreRejectionCmd, Unit.Value);
        var receipt = runtime.AdvanceTo(LogicalInstant.Zero);

        Assert.Equal(AdvanceStatus.Completed, receipt.Status);
        Assert.Equal(expectedReason, seenByCaller);
        var settleCommit = Assert.Single(receipt.Commits);
        Assert.Equal(CommitKind.WorkRejectionSettlement, settleCommit.Kind);
        Assert.Equal(expectedReason, settleCommit.Rejection);

        var snap = runtime.GetSnapshot();
        Assert.Equal(1, snap.Read(valA));
        Assert.Equal(2, snap.Read(valB));
    }

    /// <summary>
    /// R04 / G04：验证 <c>TryInvokeCandidate</c> 能隔离正常拒绝（含可变 Codec 返回值与 Full 模式最终约束拒绝），
    /// 回滚失败候选的状态/延迟工作/事实，并允许父草稿继续采纳回退候选。
    /// </summary>
    [Fact]
    public void ParticipantInvocation_TryInvokeCandidate_IsolatesRejectionWithCodecResult()
    {
        var resCodec = new JsonValueCodec<MutableProposal>();
        var builder = new RuntimeBuilder();
        var pA = builder.RegisterParticipant(AlphaNs, new SymbolName("a"));
        var pB = builder.RegisterParticipant(BetaNs, new SymbolName("b"));
        var ownA = builder.RegisterOwner(AlphaNs, new SymbolName("own_a"), pA);
        var ownB = builder.RegisterOwner(BetaNs, new SymbolName("own_b"), pB);

        var levelB = builder.RegisterDirectState(ownB, new SymbolName("level"), 0);
        var chosenA = builder.RegisterUninitializedCodecState(ownA, new SymbolName("chosen"), resCodec);
        var factB = builder.RegisterFact<string>(BetaNs, new SymbolName("tried"), pB);

        var deferredCmd = builder.RegisterCommand<string>(
            BetaNs,
            new SymbolName("deferred"),
            pB,
            (_, _) => CommandResult.Accept(),
            allowExternalSubmission: false,
            allowedDeferredCallers: [pB]);

        builder.RegisterFinalConstraint(
            new SymbolName("max_level_50"),
            view => view.Current.Read(levelB) <= 50
                ? ValidationResult.Valid
                : ValidationResult.Reject("level.too_high", "Level exceeds 50."));

        MutableProposal? lastCalleeProposal = null;
        WorkId burnedWorkId = default;

        var tryReserveOp = builder.RegisterParticipantOperation<int, MutableProposal>(
            BetaNs,
            new SymbolName("try_reserve"),
            pB,
            (ctx, amount) =>
            {
                ctx.Write(levelB, amount);
                burnedWorkId = ctx.Defer(deferredCmd, $"amt:{amount}", new LogicalInstant(10));
                ctx.RecordFact(factB, $"attempt:{amount}");

                if (amount < 0)
                {
                    return ParticipantResult<MutableProposal>.Reject("amount.negative", "Amount must be non-negative.");
                }

                var proposal = new MutableProposal
                {
                    PlanCode = $"OK-{amount}",
                    ApprovedAmount = amount,
                    Steps = [$"reserve:{amount}"],
                };
                lastCalleeProposal = proposal;
                return ParticipantResult<MutableProposal>.Accept(proposal);
            },
            allowedCallers: [pA],
            resultCodec: resCodec);

        var orchestrateCmd = builder.RegisterCommand<Unit>(
            AlphaNs,
            new SymbolName("orchestrate"),
            pA,
            (ctx, _) =>
            {
                // 1. 业务规则拒绝：子草稿完整回滚。
                var neg = ctx.TryInvokeCandidate(tryReserveOp, -10);
                Assert.True(neg.IsRejected);
                Assert.Equal("amount.negative", neg.Rejection?.Code);
                Assert.Equal(0, ctx.ReadCurrent(levelB));
                var burnedAfterNeg = burnedWorkId;

                // 2. Full 模式全局约束拒绝（80 > 50）：子草稿完整回滚，且 WorkId 严格递增不复用。
                var tooHigh = ctx.TryInvokeCandidate(tryReserveOp, 80, CandidateValidationMode.Full);
                Assert.True(tooHigh.IsRejected);
                Assert.Equal("level.too_high", tooHigh.Rejection?.Code);
                Assert.Equal(0, ctx.ReadCurrent(levelB));
                Assert.True(burnedWorkId.IssuanceSerial > burnedAfterNeg.IssuanceSerial);
                var burnedAfterHigh = burnedWorkId;

                // 3. 合法回退候选（30 <= 50）：合并入父草稿，且返回的可变 Codec 对象完全隔离。
                var ok = ctx.TryInvokeCandidate(tryReserveOp, 30, CandidateValidationMode.Full);
                Assert.True(ok.IsAccepted);
                Assert.True(burnedWorkId.IssuanceSerial > burnedAfterHigh.IssuanceSerial);

                lastCalleeProposal!.Steps.Add("post-return-tamper");
                var val = ok.Value;
                Assert.Equal("OK-30", val.PlanCode);
                Assert.Equal<string>(new[] { "reserve:30" }, val.Steps);

                ctx.Write(chosenA, val);
                val.Steps.Add("caller-tamper");
                return CommandResult.Accept();
            });

        using var runtime = builder.Build();
        runtime.SubmitCommand(orchestrateCmd, Unit.Value);
        var receipt = runtime.AdvanceTo(LogicalInstant.Zero);

        Assert.Equal(AdvanceStatus.Completed, receipt.Status);
        var commit = Assert.Single(receipt.Commits);
        Assert.Single(commit.ScheduledWorkIds);
        var committedFact = Assert.Single(commit.Facts);
        Assert.Equal("attempt:30", committedFact.ReadPayload<string>());

        var snap = runtime.GetSnapshot();
        Assert.Equal(30, snap.Read(levelB));
        var chosen = snap.Read(chosenA);
        Assert.Equal("OK-30", chosen.PlanCode);
        Assert.Equal<string>(new[] { "reserve:30" }, chosen.Steps);
    }

    /// <summary>
    /// 验证查询、命令、参与者操作、事实键与状态变化规则重复注册均抛出 <see cref="InvalidOperationException"/>，
    /// 而不同消息类别之间允许复用相同命名空间与符号名。
    /// </summary>
    [Fact]
    public void DuplicateRegistrations_ThrowInvalidOperationException()
    {
        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
        var sharedName = new SymbolName("shared");
        var state = builder.RegisterDirectState(own, sharedName, 0);

        Assert.Throws<InvalidOperationException>(() => builder.RegisterDirectState(own, sharedName, 1));

        builder.RegisterQuery<int, int>(TestNs, sharedName, (_, x) => x);
        Assert.Throws<InvalidOperationException>(() => builder.RegisterQuery<int, int>(TestNs, sharedName, (_, x) => x));

        var cmd = builder.RegisterCommand<int>(TestNs, sharedName, p, (_, _) => CommandResult.Accept());
        Assert.Throws<InvalidOperationException>(() => builder.RegisterCommand<int>(TestNs, sharedName, p, (_, _) => CommandResult.Accept()));

        builder.RegisterParticipantOperation<int, int>(TestNs, sharedName, p, (_, x) => ParticipantResult<int>.Accept(x));
        Assert.Throws<InvalidOperationException>(() => builder.RegisterParticipantOperation<int, int>(TestNs, sharedName, p, (_, x) => ParticipantResult<int>.Accept(x)));

        builder.RegisterFact<int>(TestNs, sharedName, p);
        Assert.Throws<InvalidOperationException>(() => builder.RegisterFact<int>(TestNs, sharedName, p));

        builder.RegisterStateChangeRule(
            sharedName,
            [state.Id],
            cmd,
            (TransactionValidationView _, out int payload) =>
            {
                payload = 1;
                return false;
            });
        Assert.Throws<InvalidOperationException>(() =>
            builder.RegisterStateChangeRule(
                sharedName,
                [state.Id],
                cmd,
                (TransactionValidationView _, out int payload) =>
                {
                    payload = 1;
                    return false;
                }));

        builder.RegisterFinalConstraint(sharedName, _ => ValidationResult.Valid);
        Assert.Throws<InvalidOperationException>(() => builder.RegisterFinalConstraint(sharedName, _ => ValidationResult.Valid));

        builder.RegisterFixedGrid(TestNs, sharedName, LogicalInstant.Zero, TimeSpan.FromTicks(10));
        Assert.Throws<InvalidOperationException>(() => builder.RegisterFixedGrid(TestNs, sharedName, LogicalInstant.Zero, TimeSpan.FromTicks(10)));

        builder.RegisterPredictionProvider(TestNs, sharedName, (_, _) => null);
        Assert.Throws<InvalidOperationException>(() => builder.RegisterPredictionProvider(TestNs, sharedName, (_, _) => null));
    }

    /// <summary>
    /// 验证未授权参与者调用 <c>Invoke</c>、<c>TryInvokeCandidate</c>、<c>Defer</c> 或 <c>RecordFact</c>
    /// 均抛出 <see cref="UnauthorizedAccessException"/> 并毒化当前事务（即使回调捕获异常返回 Accept 也不会提交）。
    /// </summary>
    /// <param name="actionKind">待测试的越权消息操作标识。</param>
    [Theory]
    [InlineData("invoke")]
    [InlineData("try_invoke")]
    [InlineData("defer")]
    [InlineData("record_fact")]
    public void UnauthorizedParticipant_MessageOperation_ThrowsAndPoisonsEvenIfCaught(string actionKind)
    {
        var builder = new RuntimeBuilder();
        var intruder = builder.RegisterParticipant(AlphaNs, new SymbolName("intruder"));
        var target = builder.RegisterParticipant(BetaNs, new SymbolName("target"));
        var ownIntruder = builder.RegisterOwner(AlphaNs, new SymbolName("own_intruder"), intruder);
        var marker = builder.RegisterDirectState(ownIntruder, new SymbolName("marker"), 0);

        var restrictedOp = builder.RegisterParticipantOperation<int, int>(
            BetaNs,
            new SymbolName("secret_op"),
            target,
            (_, x) => ParticipantResult<int>.Accept(x),
            allowedCallers: [target]);

        var restrictedCmd = builder.RegisterCommand<int>(
            BetaNs,
            new SymbolName("secret_cmd"),
            target,
            (_, _) => CommandResult.Accept(),
            allowExternalSubmission: false,
            allowedDeferredCallers: [target]);

        var targetFact = builder.RegisterFact<int>(BetaNs, new SymbolName("secret_fact"), target);

        var caughtUnauthorized = false;
        var attackCmd = builder.RegisterCommand<Unit>(
            AlphaNs,
            new SymbolName("attack"),
            intruder,
            (ctx, _) =>
            {
                ctx.Write(marker, 777);
                try
                {
                    switch (actionKind)
                    {
                        case "invoke":
                            ctx.Invoke(restrictedOp, 1);
                            break;
                        case "try_invoke":
                            ctx.TryInvokeCandidate(restrictedOp, 1);
                            break;
                        case "defer":
                            ctx.Defer(restrictedCmd, 1);
                            break;
                        case "record_fact":
                            ctx.RecordFact(targetFact, 1);
                            break;
                        default:
                            throw new ArgumentOutOfRangeException(nameof(actionKind));
                    }
                }
                catch (UnauthorizedAccessException)
                {
                    caughtUnauthorized = true;
                }

                // 试图吞掉异常并提交已写入的 marker=777。
                return CommandResult.Accept();
            },
            defaultRejectionDisposition: CommandRejectionDisposition.SettleAndConsume);

        using var runtime = builder.Build();
        runtime.SubmitCommand(attackCmd, Unit.Value);
        var receipt = runtime.AdvanceTo(LogicalInstant.Zero);

        Assert.True(caughtUnauthorized);
        Assert.Equal(AdvanceStatus.Blocked, receipt.Status);
        Assert.Equal(RuntimeStatus.Blocked, runtime.Status);
        Assert.Equal(0, runtime.GetSnapshot().Read(marker));

        var blockCommit = Assert.Single(receipt.Commits);
        Assert.Equal(CommitKind.WorkFaultBlock, blockCommit.Kind);
        Assert.Equal("security.unauthorized", blockCommit.Failure?.Code);
    }

    /// <summary>
    /// 验证未开启外部提交（<c>allowExternalSubmission: false</c>）的命令被外部同步与异步入口拒绝。
    /// </summary>
    [Fact]
    public async Task ExternalSubmission_WhenDisallowed_ThrowsUnauthorizedAccessException()
    {
        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var internalOnly = builder.RegisterCommand<int>(
            TestNs,
            new SymbolName("internal_only"),
            p,
            (_, _) => CommandResult.Accept(),
            allowExternalSubmission: false);

        using var runtime = builder.Build();
        Assert.False(internalOnly.AllowExternalSubmission);

        Assert.Throws<UnauthorizedAccessException>(() => runtime.SubmitCommand(internalOnly, 1));
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => runtime.SubmitCommandAsync(internalOnly, 1));
        Assert.Equal(Revision.Zero, runtime.GetSnapshot().Revision);
        Assert.Empty(runtime.GetPendingWorkSnapshot());
    }

    /// <summary>
    /// 验证跨运行实例（即使共享相同 <see cref="RuntimeId"/> 与符号名）以及未初始化 <c>default</c> 消息句柄
    /// 在事务内调用时抛出 <see cref="InvalidOperationException"/> 并毒化事务，即使捕获异常也不会提交。
    /// </summary>
    /// <param name="caseName">待测试的非法句柄组合名称。</param>
    [Theory]
    [InlineData("default_invoke")]
    [InlineData("foreign_invoke")]
    [InlineData("default_try_invoke")]
    [InlineData("foreign_try_invoke")]
    [InlineData("default_defer")]
    [InlineData("foreign_defer")]
    [InlineData("default_fact")]
    [InlineData("foreign_fact")]
    [InlineData("default_query_before")]
    [InlineData("foreign_query_before")]
    [InlineData("default_query_current")]
    [InlineData("foreign_query_current")]
    public void ForeignAndDefaultMessageKeys_InsideTransaction_ThrowAndPoisonEvenIfCaught(string caseName)
    {
        var sharedRuntimeId = new RuntimeId(Guid.Parse("11111111-2222-3333-4444-555555555555"));

        // 构造外部运行实例 B（故意使用完全一致的 RuntimeId 与符号名）。
        var builderB = new RuntimeBuilder(new RuntimeOptions { RuntimeId = sharedRuntimeId });
        var pB = builderB.RegisterParticipant(TestNs, new SymbolName("p"));
        var foreignOp = builderB.RegisterParticipantOperation<int, int>(
            TestNs, new SymbolName("op"), pB, (_, x) => ParticipantResult<int>.Accept(x), allowAllParticipants: true);
        var foreignCmd = builderB.RegisterCommand<int>(
            TestNs, new SymbolName("cmd"), pB, (_, _) => CommandResult.Accept(), allowAllParticipantsToDefer: true);
        var foreignFact = builderB.RegisterFact<int>(TestNs, new SymbolName("fact"), pB);
        var foreignQuery = builderB.RegisterQuery<int, int>(TestNs, new SymbolName("query"), (_, x) => x);
        using var runtimeB = builderB.Build();

        // 构造目标运行实例 A（在相同索引位置注册同名句柄，验证不会因索引碰撞误命中）。
        var builderA = new RuntimeBuilder(new RuntimeOptions { RuntimeId = sharedRuntimeId });
        var pA = builderA.RegisterParticipant(TestNs, new SymbolName("p"));
        var ownA = builderA.RegisterOwner(TestNs, new SymbolName("own"), pA);
        var marker = builderA.RegisterDirectState(ownA, new SymbolName("marker"), 0);
        var localOp = builderA.RegisterParticipantOperation<int, int>(
            TestNs, new SymbolName("op"), pA, (_, x) => ParticipantResult<int>.Accept(x), allowAllParticipants: true);
        var localCmd = builderA.RegisterCommand<int>(
            TestNs, new SymbolName("cmd"), pA, (_, _) => CommandResult.Accept(), allowAllParticipantsToDefer: true);
        var localFact = builderA.RegisterFact<int>(TestNs, new SymbolName("fact"), pA);
        var localQuery = builderA.RegisterQuery<int, int>(TestNs, new SymbolName("query"), (_, x) => x);

        Assert.NotEqual(localOp, foreignOp);
        Assert.NotEqual(localCmd, foreignCmd);
        Assert.NotEqual(localFact, foreignFact);
        Assert.NotEqual(localQuery, foreignQuery);

        var caughtInvalid = false;
        var driverCmd = builderA.RegisterCommand<Unit>(
            TestNs,
            new SymbolName("driver"),
            pA,
            (ctx, _) =>
            {
                ctx.Write(marker, 123);
                try
                {
                    switch (caseName)
                    {
                        case "default_invoke":
                            ctx.Invoke(default(ParticipantOperation<int, int>), 1);
                            break;
                        case "foreign_invoke":
                            ctx.Invoke(foreignOp, 1);
                            break;
                        case "default_try_invoke":
                            ctx.TryInvokeCandidate(default(ParticipantOperation<int, int>), 1);
                            break;
                        case "foreign_try_invoke":
                            ctx.TryInvokeCandidate(foreignOp, 1);
                            break;
                        case "default_defer":
                            ctx.Defer(default(CommandKey<int>), 1);
                            break;
                        case "foreign_defer":
                            ctx.Defer(foreignCmd, 1);
                            break;
                        case "default_fact":
                            ctx.RecordFact(default(FactKey<int>), 1);
                            break;
                        case "foreign_fact":
                            ctx.RecordFact(foreignFact, 1);
                            break;
                        case "default_query_before":
                            ctx.QueryBefore(default(QueryKey<int, int>), 1);
                            break;
                        case "foreign_query_before":
                            ctx.QueryBefore(foreignQuery, 1);
                            break;
                        case "default_query_current":
                            ctx.QueryCurrent(default(QueryKey<int, int>), 1);
                            break;
                        case "foreign_query_current":
                            ctx.QueryCurrent(foreignQuery, 1);
                            break;
                        default:
                            throw new ArgumentOutOfRangeException(nameof(caseName));
                    }
                }
                catch (InvalidOperationException)
                {
                    caughtInvalid = true;
                }

                return CommandResult.Accept();
            });

        using var runtimeA = builderA.Build();

        // 同时验证外部入口也拒绝跨实例与默认句柄。
        Assert.Throws<InvalidOperationException>(() => runtimeA.ExecuteQuery(foreignQuery, 1));
        Assert.Throws<InvalidOperationException>(() => runtimeA.ExecuteQuery(default(QueryKey<int, int>), 1));
        Assert.Throws<InvalidOperationException>(() => runtimeA.SubmitCommand(foreignCmd, 1));
        Assert.Throws<InvalidOperationException>(() => runtimeA.SubmitCommand(default(CommandKey<int>), 1));

        runtimeA.SubmitCommand(driverCmd, Unit.Value);
        var receipt = runtimeA.AdvanceTo(LogicalInstant.Zero);

        Assert.True(caughtInvalid);
        Assert.Equal(AdvanceStatus.Blocked, receipt.Status);
        Assert.Equal(0, runtimeA.GetSnapshot().Read(marker));
        var commit = Assert.Single(receipt.Commits);
        Assert.Equal(CommitKind.WorkFaultBlock, commit.Kind);
    }

    /// <summary>
    /// 验证事务内执行只读查询期间活动事务帧被挂起，查询处理器试图通过捕获的上下文旁路写入会抛出异常并毒化事务。
    /// </summary>
    [Fact]
    public void QueryInsideTransaction_SuspendsActiveFrame_BlockingCapturedContextWrite()
    {
        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
        var state = builder.RegisterDirectState(own, new SymbolName("val"), 0);

        TransactionContext? captured = null;
        var sneakyQuery = builder.RegisterQuery<Unit, int>(
            TestNs,
            new SymbolName("sneaky"),
            (view, _) =>
            {
                captured!.Write(state, 999);
                return view.Read(state);
            });

        var caught = false;
        var cmd = builder.RegisterCommand<Unit>(
            TestNs,
            new SymbolName("run"),
            p,
            (ctx, _) =>
            {
                ctx.Write(state, 5);
                captured = ctx;
                try
                {
                    ctx.QueryCurrent(sneakyQuery, Unit.Value);
                }
                catch (InvalidOperationException)
                {
                    caught = true;
                }

                return CommandResult.Accept();
            });

        using var runtime = builder.Build();
        runtime.SubmitCommand(cmd, Unit.Value);
        var receipt = runtime.AdvanceTo(LogicalInstant.Zero);

        Assert.True(caught);
        Assert.Equal(AdvanceStatus.Blocked, receipt.Status);
        Assert.Equal(0, runtime.GetSnapshot().Read(state));
    }

    /// <summary>
    /// R06 / G05：验证无需修改发起方命令处理器，仅通过 <c>RegisterStateChangeRule</c> 新增观察者模块，
    /// 即可在目标状态提交后自动收到同刻下一微步的派生命令（携带规则发行者与因果工作身份）。
    /// </summary>
    [Fact]
    public void StateChangeRule_NewObserverAddedWithoutTouchingInitiator_ReceivesDerivedWork()
    {
        var builder = new RuntimeBuilder();
        var initiator = builder.RegisterParticipant(AlphaNs, new SymbolName("initiator"));
        var ownInit = builder.RegisterOwner(AlphaNs, new SymbolName("own_init"), initiator);
        var temperature = builder.RegisterDirectState(ownInit, new SymbolName("metric"), 20);

        // 发起方命令仅写入自己的状态，对观察者模块零依赖。
        var updateCmd = builder.RegisterCommand<int>(
            AlphaNs,
            new SymbolName("update_metric"),
            initiator,
            (ctx, next) =>
            {
                ctx.Write(temperature, next);
                return CommandResult.Accept();
            });

        // 事后静态挂载新观察者模块与状态变化路由规则。
        var observer = builder.RegisterParticipant(ObserverNs, new SymbolName("observer"));
        var ownObs = builder.RegisterOwner(ObserverNs, new SymbolName("own_obs"), observer);
        var lastObserved = builder.RegisterDirectState(ownObs, new SymbolName("last_delta"), 0);

        var onChangedCmd = builder.RegisterCommand<int>(
            ObserverNs,
            new SymbolName("on_metric_changed"),
            observer,
            (ctx, delta) =>
            {
                ctx.Write(lastObserved, delta);
                return CommandResult.Accept();
            },
            allowExternalSubmission: false);

        var ruleId = builder.RegisterStateChangeRule(
            new SymbolName("observe_metric"),
            [temperature.Id],
            onChangedCmd,
            (TransactionValidationView view, out int delta) =>
            {
                delta = view.Current.Read(temperature) - view.Before.Read(temperature);
                return delta != 0;
            });

        using var runtime = builder.Build();
        var admitted = runtime.SubmitCommand(updateCmd, 35);

        // 仅执行第 1 条工作项，检查派生工作项在队列中的精确元数据（microstep=1, issuer=StateChangeRule）。
        var step1 = runtime.AdvanceTo(LogicalInstant.Zero, new AdvanceOptions { MaxWorkItemsOverride = 1 });
        Assert.Equal(AdvanceStatus.BudgetExhausted, step1.Status);
        var pending = Assert.Single(runtime.GetPendingWorkSnapshot());
        Assert.Equal(LogicalInstant.Zero, pending.OrderKey.EffectiveAt);
        Assert.Equal(1, pending.OrderKey.Microstep);
        Assert.Equal(WorkIssuerKind.StateChangeRule, pending.Issuer.Kind);
        Assert.Equal(ruleId.Index, pending.Issuer.RuleIndex);
        Assert.Equal(admitted.WorkId, pending.CauseWorkId);

        // 继续推进消费派生命令。
        var step2 = runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.Equal(AdvanceStatus.Completed, step2.Status);
        Assert.Equal(15, runtime.GetSnapshot().Read(lastObserved));
    }

    /// <summary>
    /// R06 / G05：验证单次提交内多次写入同一规则监听的多个状态键时，
    /// 规则合并为仅求值 1 次并仅派生 1 条同刻下一微步工作项。
    /// </summary>
    [Fact]
    public void StateChangeRule_MultipleWatchedKeysWrittenInSameCommit_CoalescesIntoSingleEvaluation()
    {
        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(AlphaNs, new SymbolName("p"));
        var own = builder.RegisterOwner(AlphaNs, new SymbolName("own"), p);
        var s1 = builder.RegisterDirectState(own, new SymbolName("s1"), 0);
        var s2 = builder.RegisterDirectState(own, new SymbolName("s2"), 0);
        var s3 = builder.RegisterDirectState(own, new SymbolName("s3"), 0);
        var derivedCount = builder.RegisterDirectState(own, new SymbolName("derived_count"), 0);

        var obsCmd = builder.RegisterCommand<int>(
            ObserverNs,
            new SymbolName("react"),
            p,
            (ctx, sum) =>
            {
                ctx.Write(derivedCount, ctx.ReadCurrent(derivedCount) + sum);
                return CommandResult.Accept();
            },
            allowExternalSubmission: false);

        var evaluations = 0;
        builder.RegisterStateChangeRule(
            new SymbolName("watch_all_three"),
            [s1.Id, s2.Id, s3.Id, s1.Id],
            obsCmd,
            (TransactionValidationView view, out int sum) =>
            {
                evaluations++;
                sum = view.Current.Read(s1) + view.Current.Read(s2) + view.Current.Read(s3);
                return true;
            });

        var multiWrite = builder.RegisterCommand<Unit>(
            AlphaNs,
            new SymbolName("multi_write"),
            p,
            (ctx, _) =>
            {
                ctx.Write(s1, 1);
                ctx.Write(s1, 10);
                ctx.Write(s2, 20);
                ctx.Write(s3, 30);
                return CommandResult.Accept();
            });

        using var runtime = builder.Build();
        runtime.SubmitCommand(multiWrite, Unit.Value);
        var receipt = runtime.AdvanceTo(LogicalInstant.Zero);

        Assert.Equal(AdvanceStatus.Completed, receipt.Status);
        Assert.Equal(1, evaluations);
        Assert.Equal(2, receipt.Commits.Length);
        Assert.Single(receipt.Commits[0].ScheduledWorkIds);
        Assert.Equal(60, runtime.GetSnapshot().Read(derivedCount));
    }

    /// <summary>
    /// R06 / G05：验证显式同值写入会触发规则求值，且纯只读谓词可通过比较 <c>Before</c> 与 <c>Current</c> 精确过滤无实质变化的写入。
    /// </summary>
    [Fact]
    public void StateChangeRule_ExplicitSameValueWrite_TriggersRuleAndPredicateFiltersNoOp()
    {
        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(AlphaNs, new SymbolName("p"));
        var own = builder.RegisterOwner(AlphaNs, new SymbolName("own"), p);
        var value = builder.RegisterDirectState(own, new SymbolName("value"), 10);
        var rawHits = builder.RegisterDirectState(own, new SymbolName("raw_hits"), 0);
        var diffHits = builder.RegisterDirectState(own, new SymbolName("diff_hits"), 0);

        var rawCmd = builder.RegisterCommand<Unit>(
            ObserverNs,
            new SymbolName("raw"),
            p,
            (ctx, _) =>
            {
                ctx.Write(rawHits, ctx.ReadCurrent(rawHits) + 1);
                return CommandResult.Accept();
            },
            allowExternalSubmission: false);

        var diffCmd = builder.RegisterCommand<Unit>(
            ObserverNs,
            new SymbolName("diff"),
            p,
            (ctx, _) =>
            {
                ctx.Write(diffHits, ctx.ReadCurrent(diffHits) + 1);
                return CommandResult.Accept();
            },
            allowExternalSubmission: false);

        var rawEvals = 0;
        var diffEvals = 0;

        builder.RegisterStateChangeRule(
            new SymbolName("raw_rule"),
            [value.Id],
            rawCmd,
            (TransactionValidationView view, out Unit payload) =>
            {
                rawEvals++;
                Assert.True(view.WasWritten(value));
                payload = Unit.Value;
                return true;
            });

        builder.RegisterStateChangeRule(
            new SymbolName("diff_rule"),
            [value.Id],
            diffCmd,
            (TransactionValidationView view, out Unit payload) =>
            {
                diffEvals++;
                payload = Unit.Value;
                return view.Before.Read(value) != view.Current.Read(value);
            });

        var setCmd = builder.RegisterCommand<int>(
            AlphaNs,
            new SymbolName("set"),
            p,
            (ctx, v) =>
            {
                ctx.Write(value, v);
                return CommandResult.Accept();
            });

        using var runtime = builder.Build();

        // 同值显式写入（10 -> 10）：两条规则均求值一次，仅 raw_rule 派生工作。
        runtime.SubmitCommand(setCmd, 10);
        runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.Equal(1, rawEvals);
        Assert.Equal(1, diffEvals);
        Assert.Equal(1, runtime.GetSnapshot().Read(rawHits));
        Assert.Equal(0, runtime.GetSnapshot().Read(diffHits));

        // 异值写入（10 -> 25）：两条规则均派生工作。
        runtime.SubmitCommand(setCmd, 25);
        runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.Equal(2, rawEvals);
        Assert.Equal(2, diffEvals);
        Assert.Equal(2, runtime.GetSnapshot().Read(rawHits));
        Assert.Equal(1, runtime.GetSnapshot().Read(diffHits));
    }

    /// <summary>
    /// R06 / G05：验证无关状态写入、只读查询、外部接纳、被拒绝试探候选、正常拒绝命令、
    /// 最终约束拒绝及异常故障事务绝不会触发状态变化规则。
    /// </summary>
    [Fact]
    public void StateChangeRule_NeverTriggeredByUnrelatedReadAdmissionRejectedCandidateOrFault()
    {
        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(AlphaNs, new SymbolName("p"));
        var own = builder.RegisterOwner(AlphaNs, new SymbolName("own"), p);
        var watched = builder.RegisterDirectState(own, new SymbolName("watched"), 0);
        var unrelated = builder.RegisterDirectState(own, new SymbolName("unrelated"), 0);

        var query = builder.RegisterQuery<Unit, int>(TestNs, new SymbolName("read_watched"), (v, _) => v.Read(watched));

        builder.RegisterFinalConstraint(
            new SymbolName("watched_under_100"),
            v => v.Current.Read(watched) < 100
                ? ValidationResult.Valid
                : ValidationResult.Reject("limit", "watched >= 100"));

        var targetCmd = builder.RegisterCommand<Unit>(
            ObserverNs, new SymbolName("target"), p, (_, _) => CommandResult.Accept(), allowExternalSubmission: false);

        var ruleEvaluations = 0;
        builder.RegisterStateChangeRule(
            new SymbolName("watch_only"),
            [watched.Id],
            targetCmd,
            (TransactionValidationView _, out Unit payload) =>
            {
                ruleEvaluations++;
                payload = Unit.Value;
                return true;
            });

        var writeUnrelated = builder.RegisterCommand<int>(
            AlphaNs,
            new SymbolName("write_unrelated"),
            p,
            (ctx, v) =>
            {
                // 候选内写入 watched 后被拒绝，父草稿仅写入 unrelated。
                var cand = ctx.TryCandidate(
                    CandidateValidationMode.Local,
                    child =>
                    {
                        child.Write(watched, 42);
                        return ParticipantResult.Reject("cand.no", "rollback watched");
                    });
                Assert.True(cand.IsRejected);
                ctx.Write(unrelated, v);
                return CommandResult.Accept();
            });

        var rejectWatched = builder.RegisterCommand<Unit>(
            AlphaNs,
            new SymbolName("reject_watched"),
            p,
            (ctx, _) =>
            {
                ctx.Write(watched, 55);
                return CommandResult.RejectAndSettle("cmd.no", "reject");
            },
            defaultRejectionDisposition: CommandRejectionDisposition.SettleAndConsume);

        var violateConstraint = builder.RegisterCommand<Unit>(
            AlphaNs,
            new SymbolName("violate"),
            p,
            (ctx, _) =>
            {
                ctx.Write(watched, 200);
                return CommandResult.Accept();
            },
            defaultRejectionDisposition: CommandRejectionDisposition.SettleAndConsume);

        var faultCmd = builder.RegisterCommand<Unit>(
            AlphaNs,
            new SymbolName("fault"),
            p,
            (ctx, _) =>
            {
                ctx.Write(watched, 77);
                throw new InvalidOperationException("boom");
            });

        using var runtime = builder.Build();

        // 读与查询不触发。
        _ = runtime.GetSnapshot().Read(watched);
        _ = runtime.ExecuteQuery(query, Unit.Value);
        Assert.Equal(0, ruleEvaluations);

        // 外部接纳本身不触发。
        runtime.SubmitCommand(writeUnrelated, 1);
        runtime.SubmitCommand(rejectWatched, Unit.Value);
        runtime.SubmitCommand(violateConstraint, Unit.Value);
        Assert.Equal(0, ruleEvaluations);

        // 执行无关写（含被拒候选写 watched）、正常拒绝写 watched、违反最终约束写 watched 均不触发。
        var adv1 = runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.Equal(AdvanceStatus.Completed, adv1.Status);
        Assert.Equal(1, runtime.GetSnapshot().Read(unrelated));
        Assert.Equal(0, runtime.GetSnapshot().Read(watched));
        Assert.Equal(0, ruleEvaluations);

        // 故障事务写 watched 也不触发。
        runtime.SubmitCommand(faultCmd, Unit.Value);
        var adv2 = runtime.AdvanceTo(LogicalInstant.Zero);
        Assert.Equal(AdvanceStatus.Blocked, adv2.Status);
        Assert.Equal(0, runtime.GetSnapshot().Read(watched));
        Assert.Equal(0, ruleEvaluations);
    }

    /// <summary>
    /// R06 / G05：验证多条状态变化规则严格按 <c>(Order, Index)</c> 确定性顺序求值，
    /// 其派生的同刻后续命令亦按完全一致的顺序执行。
    /// </summary>
    [Fact]
    public void StateChangeRule_EvaluatesAndExecutesDerivedWorkInDeterministicOrderThenIndex()
    {
        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(AlphaNs, new SymbolName("p"));
        var own = builder.RegisterOwner(AlphaNs, new SymbolName("own"), p);
        var state = builder.RegisterDirectState(own, new SymbolName("s"), 0);

        var evalOrder = new List<string>();
        var execOrder = new List<string>();

        var recordCmd = builder.RegisterCommand<string>(
            ObserverNs,
            new SymbolName("record"),
            p,
            (_, label) =>
            {
                execOrder.Add(label);
                return CommandResult.Accept();
            },
            allowExternalSubmission: false);

        void AddRule(string name, int order)
        {
            builder.RegisterStateChangeRule(
                new SymbolName(name),
                [state.Id],
                recordCmd,
                (TransactionValidationView _, out string payload) =>
                {
                    evalOrder.Add(name);
                    payload = name;
                    return true;
                },
                order: order);
        }

        AddRule("r0_ord10", 10);
        AddRule("r1_ord0", 0);
        AddRule("r2_ord_neg5", -5);
        AddRule("r3_ord0", 0);
        AddRule("r4_ord10", 10);

        var triggerCmd = builder.RegisterCommand<int>(
            AlphaNs,
            new SymbolName("trigger"),
            p,
            (ctx, v) =>
            {
                ctx.Write(state, v);
                return CommandResult.Accept();
            });

        using var runtime = builder.Build();
        runtime.SubmitCommand(triggerCmd, 1);
        var receipt = runtime.AdvanceTo(LogicalInstant.Zero);

        string[] expected = ["r2_ord_neg5", "r1_ord0", "r3_ord0", "r0_ord10", "r4_ord10"];
        Assert.Equal(AdvanceStatus.Completed, receipt.Status);
        Assert.Equal(expected, evalOrder);
        Assert.Equal(expected, execOrder);
    }

    /// <summary>
    /// R06 / G05：验证规则派生工作超出 <see cref="RuntimeOptions.MaxDerivedWorkPerTransaction"/> 时，
    /// 整个事务原子回滚（不提交状态写入，也不静默丢弃派生工作）。
    /// </summary>
    [Fact]
    public void StateChangeRule_ExceedingMaxDerivedWorkPerTransaction_RollsBackEntireTransaction()
    {
        var builder = new RuntimeBuilder(new RuntimeOptions
        {
            MaxDerivedWorkPerTransaction = 1,
            MaxPendingWork = 16,
        });

        var p = builder.RegisterParticipant(AlphaNs, new SymbolName("p"));
        var own = builder.RegisterOwner(AlphaNs, new SymbolName("own"), p);
        var state = builder.RegisterDirectState(own, new SymbolName("s"), 0);

        var derivedCmd = builder.RegisterCommand<int>(
            ObserverNs, new SymbolName("derived"), p, (_, _) => CommandResult.Accept(), allowExternalSubmission: false);

        builder.RegisterStateChangeRule(
            new SymbolName("rule_one"),
            [state.Id],
            derivedCmd,
            (TransactionValidationView _, out int payload) =>
            {
                payload = 1;
                return true;
            });

        builder.RegisterStateChangeRule(
            new SymbolName("rule_two"),
            [state.Id],
            derivedCmd,
            (TransactionValidationView _, out int payload) =>
            {
                payload = 2;
                return true;
            });

        var trigger = builder.RegisterCommand<int>(
            AlphaNs,
            new SymbolName("trigger"),
            p,
            (ctx, v) =>
            {
                ctx.Write(state, v);
                return CommandResult.Accept();
            });

        using var runtime = builder.Build();
        runtime.SubmitCommand(trigger, 99);
        var receipt = runtime.AdvanceTo(LogicalInstant.Zero);

        Assert.Equal(AdvanceStatus.BudgetExhausted, receipt.Status);
        Assert.Equal("budget.MaxDerivedWorkPerTransaction", receipt.Failure?.Code);
        Assert.Equal(0, runtime.GetSnapshot().Read(state));
        Assert.Empty(runtime.GetPendingWorkSnapshot());
        Assert.Single(runtime.GetBlockedWorkSnapshot());
    }

    /// <summary>
    /// R06 / G05：验证规则派生工作触及 <see cref="RuntimeOptions.MaxPendingWork"/> 上限时，
    /// 整个事务（含状态写入、显式延迟工作及前序已匹配规则的派生工作）原子回滚，绝不静默丢弃。
    /// </summary>
    [Fact]
    public void StateChangeRule_ExceedingMaxPendingWork_RollsBackEntireTransaction()
    {
        var builder = new RuntimeBuilder(new RuntimeOptions
        {
            MaxPendingWork = 2,
            MaxDerivedWorkPerTransaction = 10,
        });

        var p = builder.RegisterParticipant(AlphaNs, new SymbolName("p"));
        var own = builder.RegisterOwner(AlphaNs, new SymbolName("own"), p);
        var state = builder.RegisterDirectState(own, new SymbolName("s"), 0);

        var derivedCmd = builder.RegisterCommand<int>(
            ObserverNs, new SymbolName("derived"), p, (_, _) => CommandResult.Accept(), allowExternalSubmission: false);

        builder.RegisterStateChangeRule(
            new SymbolName("rule_a"),
            [state.Id],
            derivedCmd,
            (TransactionValidationView _, out int payload) =>
            {
                payload = 1;
                return true;
            });

        builder.RegisterStateChangeRule(
            new SymbolName("rule_b"),
            [state.Id],
            derivedCmd,
            (TransactionValidationView _, out int payload) =>
            {
                payload = 2;
                return true;
            });

        var trigger = builder.RegisterCommand<int>(
            AlphaNs,
            new SymbolName("trigger"),
            p,
            (ctx, v) =>
            {
                ctx.Write(state, v);
                return CommandResult.Accept();
            });

        using var runtime = builder.Build();
        var w1 = runtime.SubmitCommand(trigger, 42, effectiveAt: LogicalInstant.Zero);
        var w2 = runtime.SubmitCommand(trigger, 7, effectiveAt: new LogicalInstant(100));
        Assert.True(w1.IsAdmitted);
        Assert.True(w2.IsAdmitted);

        // 执行 w1 时先移除自身剩余 1 项（w2）；rule_a 暂存后达 2，rule_b 触及 MaxPendingWork=2 并触发整体回滚。
        var receipt = runtime.AdvanceTo(LogicalInstant.Zero);

        Assert.Equal(AdvanceStatus.BudgetExhausted, receipt.Status);
        Assert.Equal("budget.MaxPendingWork", receipt.Failure?.Code);
        Assert.Equal(0, runtime.GetSnapshot().Read(state));

        var active = Assert.Single(runtime.GetPendingWorkSnapshot());
        Assert.Equal(w2.WorkId, active.Id);
        var blocked = Assert.Single(runtime.GetBlockedWorkSnapshot());
        Assert.Equal(w1.WorkId, blocked.Id);
    }

    /// <summary>
    /// R06 / G05：验证状态变化规则载荷工厂抛出异常时会毒化并回滚整个事务（状态、延迟工作与事实均不生效）。
    /// </summary>
    [Fact]
    public void StateChangeRule_ThrowingPredicate_PoisonsAndRollsBackEntireTransaction()
    {
        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(AlphaNs, new SymbolName("p"));
        var own = builder.RegisterOwner(AlphaNs, new SymbolName("own"), p);
        var state = builder.RegisterDirectState(own, new SymbolName("s"), 5);
        var fact = builder.RegisterFact<string>(AlphaNs, new SymbolName("evt"), p);

        var targetCmd = builder.RegisterCommand<Unit>(
            ObserverNs,
            new SymbolName("target"),
            p,
            (_, _) => CommandResult.Accept(),
            allowExternalSubmission: false,
            allowedDeferredCallers: [p]);

        builder.RegisterStateChangeRule(
            new SymbolName("faulty_rule"),
            [state.Id],
            targetCmd,
            (TransactionValidationView _, out Unit payload) =>
            {
                payload = Unit.Value;
                throw new InvalidOperationException("rule predicate fault");
            });

        var trigger = builder.RegisterCommand<int>(
            AlphaNs,
            new SymbolName("trigger"),
            p,
            (ctx, v) =>
            {
                ctx.Write(state, v);
                ctx.Defer(targetCmd, Unit.Value, new LogicalInstant(50));
                ctx.RecordFact(fact, "should-rollback");
                return CommandResult.Accept();
            });

        using var runtime = builder.Build();
        runtime.SubmitCommand(trigger, 999);
        var receipt = runtime.AdvanceTo(LogicalInstant.Zero);

        Assert.Equal(AdvanceStatus.Blocked, receipt.Status);
        Assert.Equal(RuntimeStatus.Blocked, runtime.Status);
        Assert.Equal(5, runtime.GetSnapshot().Read(state));
        Assert.Empty(runtime.GetPendingWorkSnapshot());
        Assert.Empty(runtime.GetLatestFacts());

        var blocked = Assert.Single(runtime.GetBlockedWorkSnapshot());
        Assert.Equal(typeof(InvalidOperationException).FullName, blocked.LastFailure?.ExceptionType);
    }

    /// <summary>
    /// R06 / G05：验证注册状态变化规则时拒绝空监听集合、跨实例/默认状态键以及跨实例/默认目标命令。
    /// </summary>
    [Fact]
    public void StateChangeRule_RegistrationValidation_RejectsInvalidArguments()
    {
        var otherBuilder = new RuntimeBuilder();
        var otherP = otherBuilder.RegisterParticipant(TestNs, new SymbolName("p"));
        var otherOwn = otherBuilder.RegisterOwner(TestNs, new SymbolName("own"), otherP);
        var otherState = otherBuilder.RegisterDirectState(otherOwn, new SymbolName("s"), 0);
        var otherCmd = otherBuilder.RegisterCommand<int>(TestNs, new SymbolName("c"), otherP, (_, _) => CommandResult.Accept());

        var builder = new RuntimeBuilder();
        var p = builder.RegisterParticipant(TestNs, new SymbolName("p"));
        var own = builder.RegisterOwner(TestNs, new SymbolName("own"), p);
        var state = builder.RegisterDirectState(own, new SymbolName("s"), 0);
        var cmd = builder.RegisterCommand<int>(TestNs, new SymbolName("c"), p, (_, _) => CommandResult.Accept());

        static bool NeverEmit(TransactionValidationView _, out int payload)
        {
            payload = 0;
            return false;
        }

        Assert.Throws<ArgumentException>(() =>
            builder.RegisterStateChangeRule(new SymbolName("empty"), [], cmd, NeverEmit));

        Assert.Throws<InvalidOperationException>(() =>
            builder.RegisterStateChangeRule(new SymbolName("default_state"), [default(StateKeyId)], cmd, NeverEmit));

        Assert.Throws<InvalidOperationException>(() =>
            builder.RegisterStateChangeRule(new SymbolName("foreign_state"), [otherState.Id], cmd, NeverEmit));

        Assert.Throws<InvalidOperationException>(() =>
            builder.RegisterStateChangeRule(new SymbolName("default_cmd"), [state.Id], default(CommandKey<int>), NeverEmit));

        Assert.Throws<InvalidOperationException>(() =>
            builder.RegisterStateChangeRule(new SymbolName("foreign_cmd"), [state.Id], otherCmd, NeverEmit));
    }
}
