// ============================================================================
// 模块分层：Test - Layer 1 Transactions 验收测试与 Spike 反例（Avls.Kernel.Tests.Transactions）
// 文件职责：使用本地最小桩实现 ITransactionDispatcher 与 IWorkSerialIssuer，直接验证
//           SP01（跨所有者原子协作与毒化）、SP02/G02（有界嵌套候选与上下文逃逸/跨线程防护）、
//           R01/G01（WorkId 防 ABA 与 OrderSequence 无空洞回滚）、R03/G03/SP04（Local 与 Full 候选校验及全局最终约束）、
//           局部状态版本前提冲突、checked 极值溢出反例以及全部单事务预算上限。
// ============================================================================

using System.Collections.Immutable;
using Avls.Kernel.Primitives;
using Avls.Kernel.State;
using Avls.Kernel.Transactions;

namespace Avls.Kernel.Tests.Transactions;

/// <summary>
/// 针对 <c>TransactionSession</c> 与 <see cref="TransactionContext"/> 的 L1.1 单元测试与 Spike 反例集。
/// </summary>
public sealed class TransactionSessionSpikeTests
{
    private static readonly NamespaceId TestNs = new("test.tx");

    #region 最小本地测试桩

    private sealed class MonotonicSerialIssuer : IWorkSerialIssuer
    {
        private long _lastSerial;

        public MonotonicSerialIssuer(long initialLastSerial = 0)
        {
            _lastSerial = initialLastSerial;
        }

        public long LastIssued => _lastSerial;

        public long IssueNextSerial()
        {
            var next = checked(_lastSerial + 1);
            _lastSerial = next;
            return next;
        }
    }

    private sealed class StubTransactionDispatcher : ITransactionDispatcher
    {
        private readonly Dictionary<OperationToken, (
            ParticipantId Target,
            HashSet<ParticipantId>? AllowedCallers,
            Func<TransactionContext, object?, (bool Accepted, object? FrozenResult, RejectionReason? Rejection)> Handler)> _operations = [];

        private readonly Dictionary<OperationToken, (
            HashSet<ParticipantId>? AllowedCallers,
            CommandRejectionDisposition DefaultDisposition,
            bool AllowManualWhenBlocked)> _deferredCommands = [];

        private readonly Dictionary<int, (
            ParticipantId Issuer,
            NamespaceId Ns,
            SymbolName Name,
            ValueSlotIsolation Isolation)> _facts = [];

        private readonly Dictionary<int, Func<IReadOnlyStateView, object?, object?>> _queries = [];

        public Func<ImmutableSortedSet<int>, TransactionValidationView, ImmutableArray<DerivedWorkSpec>>? StateChangeEvaluator { get; set; }

        public int StateChangeEvaluationCount { get; private set; }

        public void RegisterOperation(
            OperationToken operation,
            Func<TransactionContext, object?, (bool Accepted, object? FrozenResult, RejectionReason? Rejection)> handler,
            params ParticipantId[] allowedCallers)
        {
            var set = allowedCallers.Length == 0 ? null : new HashSet<ParticipantId>(allowedCallers);
            _operations[operation] = (operation.TargetParticipant, set, handler);
        }

        public void RegisterDeferredCommand(
            OperationToken command,
            CommandRejectionDisposition defaultDisposition = CommandRejectionDisposition.BlockForRecovery,
            bool allowManualWhenBlocked = false,
            params ParticipantId[] allowedCallers)
        {
            var set = allowedCallers.Length == 0 ? null : new HashSet<ParticipantId>(allowedCallers);
            _deferredCommands[command] = (set, defaultDisposition, allowManualWhenBlocked);
        }

        public void RegisterFact(int factKeyIndex, ParticipantId issuer, SymbolName name, ValueSlotIsolation isolation)
        {
            _facts[factKeyIndex] = (issuer, TestNs, name, isolation);
        }

        public void RegisterQuery(int queryKeyIndex, Func<IReadOnlyStateView, object?, object?> handler)
        {
            _queries[queryKeyIndex] = handler;
        }

        public bool InvokeParticipant(
            OperationToken operation,
            ParticipantId caller,
            object? frozenRequest,
            Func<ParticipantId, Func<TransactionContext, (bool Accepted, object? FrozenResult, RejectionReason? Rejection)>, (bool Accepted, object? FrozenResult, RejectionReason? Rejection)> runInChildFrame,
            out object? frozenResult,
            out RejectionReason? rejection)
        {
            if (!_operations.TryGetValue(operation, out var entry))
            {
                throw new InvalidOperationException($"Unregistered operation '{operation}'.");
            }

            if (entry.AllowedCallers is not null && !entry.AllowedCallers.Contains(caller))
            {
                throw new UnauthorizedAccessException($"Participant '{caller}' cannot invoke '{operation}'.");
            }

            var outcome = runInChildFrame(entry.Target, ctx => entry.Handler(ctx, frozenRequest));
            frozenResult = outcome.FrozenResult;
            rejection = outcome.Rejection;
            return outcome.Accepted;
        }

        public void AuthorizeDeferredCommand(
            OperationToken command,
            ParticipantId caller,
            out CommandRejectionDisposition defaultDisposition,
            out bool allowManualWhenBlocked)
        {
            if (!_deferredCommands.TryGetValue(command, out var entry))
            {
                throw new InvalidOperationException($"Unregistered deferred command '{command}'.");
            }

            if (entry.AllowedCallers is not null && !entry.AllowedCallers.Contains(caller))
            {
                throw new UnauthorizedAccessException($"Participant '{caller}' cannot defer '{command}'.");
            }

            defaultDisposition = entry.DefaultDisposition;
            allowManualWhenBlocked = entry.AllowManualWhenBlocked;
        }

        public void AuthorizeFact(
            int factKeyIndex,
            ParticipantId issuer,
            out NamespaceId ns,
            out SymbolName name,
            out ValueSlotIsolation isolation)
        {
            if (!_facts.TryGetValue(factKeyIndex, out var entry))
            {
                throw new InvalidOperationException($"Unregistered fact index {factKeyIndex}.");
            }

            if (!entry.Issuer.Equals(issuer))
            {
                throw new UnauthorizedAccessException($"Participant '{issuer}' cannot issue fact #{factKeyIndex}.");
            }

            ns = entry.Ns;
            name = entry.Name;
            isolation = entry.Isolation;
        }

        public object? ExecuteQuery(int queryKeyIndex, IReadOnlyStateView view, object? frozenRequest)
        {
            if (!_queries.TryGetValue(queryKeyIndex, out var handler))
            {
                throw new InvalidOperationException($"Unregistered query index {queryKeyIndex}.");
            }

            return handler(view, frozenRequest);
        }

        public ImmutableArray<DerivedWorkSpec> EvaluateStateChangeRules(
            ImmutableSortedSet<int> writtenSlots,
            TransactionValidationView view)
        {
            StateChangeEvaluationCount++;
            return StateChangeEvaluator is null
                ? ImmutableArray<DerivedWorkSpec>.Empty
                : StateChangeEvaluator(writtenSlots, view);
        }
    }

    private sealed class ThreeOwnerHarness
    {
        public ThreeOwnerHarness(
            int initialA = 10,
            int initialB = 20,
            int initialC = 30,
            bool initializeUninitSlot = false,
            long initialRevision = 0,
            long initialInstant = 100,
            long initialOrderSeq = 0,
            long initialSerial = 0,
            PendingWorkIndex? initialPendingWork = null,
            Guid? runtimeGuid = null)
        {
            RuntimeId = new RuntimeId(runtimeGuid ?? Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee"));
            Scope = new RuntimeScopeToken(RuntimeId);

            OwnerA = new OwnerId(Scope, 1, TestNs, new SymbolName("owner-a"));
            OwnerB = new OwnerId(Scope, 2, TestNs, new SymbolName("owner-b"));
            OwnerC = new OwnerId(Scope, 3, TestNs, new SymbolName("owner-c"));

            ParticipantA = new ParticipantId(Scope, 1, TestNs, new SymbolName("part-a"));
            ParticipantB = new ParticipantId(Scope, 2, TestNs, new SymbolName("part-b"));
            ParticipantC = new ParticipantId(Scope, 3, TestNs, new SymbolName("part-c"));

            KeyA = new StateKey<int>(Scope, 0, OwnerA, new SymbolName("val-a"), ValueStorageMode.Direct, allowNull: false);
            KeyB = new StateKey<int>(Scope, 1, OwnerB, new SymbolName("val-b"), ValueStorageMode.Direct, allowNull: false);
            KeyC = new StateKey<int>(Scope, 2, OwnerC, new SymbolName("val-c"), ValueStorageMode.Direct, allowNull: false);
            UninitKeyA = new StateKey<int>(Scope, 3, OwnerA, new SymbolName("uninit-a"), ValueStorageMode.Direct, allowNull: false);

            var intIsolation = ValueSlotIsolation<int>.CreateDirect();
            Registry = new StateRegistry(
                Scope,
                [
                    new StateSlotDescriptor(KeyA.Id, ParticipantA, intIsolation, allowedReaders: null),
                    new StateSlotDescriptor(KeyB.Id, ParticipantB, intIsolation, allowedReaders: null),
                    new StateSlotDescriptor(KeyC.Id, ParticipantC, intIsolation, allowedReaders: null),
                    new StateSlotDescriptor(UninitKeyA.Id, ParticipantA, intIsolation, allowedReaders: null),
                ],
                ImmutableDictionary<OwnerId, ParticipantId>.Empty
                    .Add(OwnerA, ParticipantA)
                    .Add(OwnerB, ParticipantB)
                    .Add(OwnerC, ParticipantC));

            var rev = new Revision(initialRevision);
            var store = new StateStore(Registry, ImmutableDictionary<int, StateCell>.Empty)
                .WithWrite(KeyA, initialA, rev, writer: null)
                .WithWrite(KeyB, initialB, rev, writer: null)
                .WithWrite(KeyC, initialC, rev, writer: null);

            if (initializeUninitSlot)
            {
                store = store.WithWrite(UninitKeyA, 0, rev, writer: null);
            }

            InitialRoot = new CommitRoot(
                Scope,
                new LogicalInstant(initialInstant),
                rev,
                currentMicrostep: 0,
                sameInstantWorkCount: 0,
                lastOrderSequence: initialOrderSeq,
                store,
                initialPendingWork ?? PendingWorkIndex.Empty,
                ImmutableArray<CommittedFact>.Empty,
                lastCommit: null);

            OpA = new OperationToken(Scope, 0, TestNs, new SymbolName("op-a"), ParticipantA);
            OpB = new OperationToken(Scope, 1, TestNs, new SymbolName("op-b"), ParticipantB);
            OpC = new OperationToken(Scope, 2, TestNs, new SymbolName("op-c"), ParticipantC);
            CmdTimer = new OperationToken(Scope, 3, TestNs, new SymbolName("cmd-timer"), ParticipantA);

            Dispatcher = new StubTransactionDispatcher();
            Dispatcher.RegisterDeferredCommand(CmdTimer);
            Dispatcher.RegisterFact(0, ParticipantB, new SymbolName("fact-b"), ValueSlotIsolation<string>.CreateDirect());
            Dispatcher.RegisterFact(1, ParticipantA, new SymbolName("fact-a"), ValueSlotIsolation<string>.CreateDirect());
            Dispatcher.RegisterFact(2, ParticipantA, new SymbolName("fact-list"), ValueSlotIsolation<List<string>>.CreateCodec(new JsonValueCodec<List<string>>()));

            SerialIssuer = new MonotonicSerialIssuer(initialSerial);
        }

        public RuntimeId RuntimeId { get; }
        public RuntimeScopeToken Scope { get; }
        public OwnerId OwnerA { get; }
        public OwnerId OwnerB { get; }
        public OwnerId OwnerC { get; }
        public ParticipantId ParticipantA { get; }
        public ParticipantId ParticipantB { get; }
        public ParticipantId ParticipantC { get; }
        public StateKey<int> KeyA { get; }
        public StateKey<int> KeyB { get; }
        public StateKey<int> KeyC { get; }
        public StateKey<int> UninitKeyA { get; }
        public StateRegistry Registry { get; }
        public CommitRoot InitialRoot { get; }
        public OperationToken OpA { get; }
        public OperationToken OpB { get; }
        public OperationToken OpC { get; }
        public OperationToken CmdTimer { get; }
        public StubTransactionDispatcher Dispatcher { get; }
        public MonotonicSerialIssuer SerialIssuer { get; }

        public static TransactionLimits DefaultLimits => new(
            MaxParticipantCallDepth: 8,
            MaxCandidateDepth: 4,
            MaxCandidateAttemptsPerTransaction: 16,
            MaxPendingWork: 64,
            MaxDerivedWorkPerTransaction: 16,
            MaxFactsPerTransaction: 16);

        public TransactionSession CreateSession(
            CommitRoot? beforeRoot = null,
            LogicalInstant? effectiveInstant = null,
            long baseMicrostep = 0,
            ImmutableArray<FinalConstraintEntry> finalConstraints = default,
            TransactionLimits? limits = null,
            WorkId? causeWorkId = null)
        {
            var root = beforeRoot ?? InitialRoot;
            return new TransactionSession(
                root,
                effectiveInstant ?? root.Now,
                baseMicrostep,
                causeWorkId,
                Dispatcher,
                SerialIssuer,
                finalConstraints.IsDefault ? ImmutableArray<FinalConstraintEntry>.Empty : finalConstraints,
                limits ?? DefaultLimits);
        }
    }

    #endregion

    #region SP01：跨所有者原子协作与毒化（F01 / F05）

    /// <summary>
    /// SP01 / F01 / F05：验证参与者 A 在单次事务内同步调用 B 时，双方共享草稿、
    /// <c>Current</c> 立即反映 B 的写入而 <c>Before</c> 保持不变，返回后调用方身份恢复为 A 并整体原子提交。
    /// </summary>
    [Fact]
    public void Sp01_CrossOwnerInvocation_SharesCurrentPreservesBeforeAndRestoresCaller()
    {
        var h = new ThreeOwnerHarness(initialA: 10, initialB: 20);
        h.Dispatcher.RegisterOperation(
            h.OpB,
            (bCtx, req) =>
            {
                Assert.Equal(h.ParticipantB, bCtx.Participant);
                Assert.Equal(2, bCtx.CallDepth);
                Assert.Equal(10, bCtx.ReadBefore(h.KeyA));
                Assert.Equal(15, bCtx.ReadCurrent(h.KeyA));
                Assert.Equal(20, bCtx.ReadBefore(h.KeyB));

                var delta = Assert.IsType<int>(req);
                bCtx.Write(h.KeyB, 20 + delta);
                return (true, 999, null);
            },
            h.ParticipantA);

        var session = h.CreateSession();
        session.ExecuteTopLevel(
            h.ParticipantA,
            aCtx =>
            {
                Assert.Equal(h.ParticipantA, aCtx.Participant);
                Assert.Equal(1, aCtx.CallDepth);
                aCtx.Write(h.KeyA, 15);

                var ok = aCtx.InvokeInternal(h.OpB, frozenRequest: 79, out var frozenRes, out var rejection);
                Assert.True(ok);
                Assert.Null(rejection);
                Assert.Equal(999, frozenRes);

                // 身份恢复为 A；Current 可见 B 的写入，Before 保持基线。
                Assert.Equal(h.ParticipantA, aCtx.Participant);
                Assert.Equal(1, aCtx.CallDepth);
                Assert.Equal(99, aCtx.ReadCurrent(h.KeyB));
                Assert.Equal(20, aCtx.ReadBefore(h.KeyB));
                Assert.Equal(Revision.Zero, aCtx.GetBeforeRevision(h.KeyB));
                Assert.Equal(new Revision(1), aCtx.GetCurrentRevision(h.KeyB));

                aCtx.Write(h.KeyA, 100);
                return Unit.Value;
            });

        var result = session.FinalizeRoot(CommitKind.WorkExecution, nextCurrentMicrostep: 0, nextSameInstantWorkCount: 1);
        Assert.Equal(TransactionOutcome.Committed, result.Outcome);
        Assert.NotNull(result.NextRoot);
        Assert.NotNull(result.Record);
        Assert.Equal(new Revision(1), result.NextRoot.Revision);
        Assert.Equal(100, result.NextRoot.State.Read(h.KeyA));
        Assert.Equal(99, result.NextRoot.State.Read(h.KeyB));
        Assert.Equal(new[] { h.KeyA.Id, h.KeyB.Id }, result.Record.WrittenStates.ToArray());

        // 旧提交根未被修改。
        Assert.Equal(10, h.InitialRoot.State.Read(h.KeyA));
        Assert.Equal(20, h.InitialRoot.State.Read(h.KeyB));
    }

    /// <summary>
    /// SP01 / F05：验证被调参与者 B 抛出异常后，活动帧仍准确恢复为调用方 A，
    /// 且会话已被首个异常毒化，即使 A 捕获异常也无法继续写入或提交。
    /// </summary>
    [Fact]
    public void Sp01_ChildInvocationThrowing_RestoresCallerFrameAndPoisonsSession()
    {
        var h = new ThreeOwnerHarness(initialA: 10, initialB: 20);
        var boom = new InvalidOperationException("participant-b-boom");
        h.Dispatcher.RegisterOperation(
            h.OpB,
            (bCtx, _) =>
            {
                bCtx.Write(h.KeyB, 77);
                throw boom;
            },
            h.ParticipantA);

        var session = h.CreateSession();
        session.ExecuteTopLevel(
            h.ParticipantA,
            aCtx =>
            {
                aCtx.Write(h.KeyA, 11);
                var caught = Assert.Throws<InvalidOperationException>(() =>
                    aCtx.InvokeInternal(h.OpB, null, out _, out _));
                Assert.Same(boom, caught);

                // 活动帧已恢复为 A：此时访问抛出的应是“已毒化”而非“帧失配”（InnerException 精确指向 boom）。
                Assert.Equal(h.ParticipantA, aCtx.Participant);
                var poisonedReadEx = Assert.Throws<InvalidOperationException>(() => aCtx.ReadCurrent(h.KeyA));
                Assert.Same(boom, poisonedReadEx.InnerException);
                return Unit.Value;
            });

        var result = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
        Assert.Equal(TransactionOutcome.Faulted, result.Outcome);
        Assert.Null(result.NextRoot);
        Assert.Same(boom, result.Fault);
        Assert.Equal(10, h.InitialRoot.State.Read(h.KeyA));
        Assert.Equal(20, h.InitialRoot.State.Read(h.KeyB));
    }

    /// <summary>
    /// SP01 / F01：验证参与者 A 直接写入 B 的状态键时抛出 <see cref="UnauthorizedAccessException"/> 并毒化会话，
    /// 即使 A 捕获该异常并正常返回，<c>FinalizeRoot</c> 仍强制回滚为 <see cref="TransactionOutcome.Faulted"/>。
    /// </summary>
    [Fact]
    public void Sp01_CrossOwnerDirectWrite_ThrowsUnauthorizedAndPoisonsEvenWhenCaught()
    {
        var h = new ThreeOwnerHarness(initialA: 10, initialB: 20);
        var session = h.CreateSession();
        UnauthorizedAccessException? caught = null;

        session.ExecuteTopLevel(
            h.ParticipantA,
            aCtx =>
            {
                aCtx.Write(h.KeyA, 42);
                caught = Assert.Throws<UnauthorizedAccessException>(() => aCtx.Write(h.KeyB, 99));

                // 会话已毒化，后续合法写入亦被阻止。
                var afterPoison = Assert.Throws<InvalidOperationException>(() => aCtx.Write(h.KeyA, 43));
                Assert.Same(caught, afterPoison.InnerException);
                return CommandResult.Accept();
            });

        Assert.NotNull(caught);
        Assert.Same(caught, session.PoisonFault);

        var result = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
        Assert.Equal(TransactionOutcome.Faulted, result.Outcome);
        Assert.Null(result.NextRoot);
        Assert.Null(result.Record);
        Assert.Same(caught, result.Fault);
        Assert.Equal(10, h.InitialRoot.State.Read(h.KeyA));
        Assert.Equal(20, h.InitialRoot.State.Read(h.KeyB));
    }

    #endregion

    #region SP02 / G02：有界嵌套候选与上下文/线程逃逸防护（R02 / F03）

    /// <summary>
    /// SP02 / G02 / R02：验证多层嵌套候选：A 外层候选调用 B，B 内层候选 1 失败（含写入、延迟工作、取消、事实与排序序号），
    /// 内层候选 2 成功并合并至外层，最终仅保留内层候选 2 的变更且 <c>OrderSequence</c> 无空洞。
    /// </summary>
    [Fact]
    public void Sp02_NestedCandidates_InnerRejectThenInnerAccept_MergesOnlyAcceptedInner()
    {
        var h = new ThreeOwnerHarness(initialA: 10, initialB: 20, initialOrderSeq: 1, initialSerial: 1);
        var existingWorkId = new WorkId(h.Scope, 1);
        var existingEntry = new PendingWorkEntry(
            existingWorkId,
            h.CmdTimer,
            frozenPayload: "pre-existing",
            new WorkOrderKey(new LogicalInstant(500), 0, 1),
            causeWorkId: null,
            WorkIssuer.FromParticipant(h.ParticipantB),
            ImmutableArray<StatePrecondition>.Empty,
            CommandRejectionDisposition.BlockForRecovery,
            allowManualExecutionWhenBlocked: false);
        var baseRoot = new CommitRoot(
            h.Scope,
            h.InitialRoot.Now,
            h.InitialRoot.Revision,
            0,
            0,
            lastOrderSequence: 1,
            h.InitialRoot.State,
            PendingWorkIndex.Empty.AddActive(existingEntry),
            ImmutableArray<CommittedFact>.Empty,
            null);

        WorkId timer1 = default;
        WorkId timer2 = default;

        h.Dispatcher.RegisterOperation(
            h.OpB,
            (bCtx, _) =>
            {
                Assert.Equal(1, bCtx.CandidateDepth);
                Assert.True(bCtx.IsCandidateScope);

                var attempt1 = bCtx.TryCandidate<int>(
                    CandidateValidationMode.Local,
                    inner1 =>
                    {
                        Assert.Equal(2, inner1.CandidateDepth);
                        inner1.Write(h.KeyB, 111);
                        timer1 = inner1.DeferInternal(h.CmdTimer, "t1", new LogicalInstant(200), default);
                        Assert.True(inner1.CancelWork(existingWorkId));
                        inner1.RecordFactInternal(0, "inner1-fact");
                        return ParticipantResult<int>.Reject("b.try1_failed", "first plan rejected");
                    });

                Assert.True(attempt1.IsRejected);
                Assert.Throws<InvalidOperationException>(() => _ = attempt1.Value);
                Assert.Equal(20, bCtx.ReadCurrent(h.KeyB));

                var attempt2 = bCtx.TryCandidate<int>(
                    CandidateValidationMode.Local,
                    inner2 =>
                    {
                        Assert.Equal(2, inner2.CandidateDepth);
                        inner2.Write(h.KeyB, 222);
                        timer2 = inner2.DeferInternal(h.CmdTimer, "t2", new LogicalInstant(300), default);
                        // inner1 的取消已完整回滚，因此 inner2 仍能成功取消 existingWorkId。
                        Assert.True(inner2.CancelWork(existingWorkId));
                        inner2.RecordFactInternal(0, "inner2-fact");
                        return ParticipantResult<int>.Accept(222);
                    });

                Assert.True(attempt2.IsAccepted);
                Assert.Equal(222, attempt2.Value);
                Assert.Equal(222, bCtx.ReadCurrent(h.KeyB));
                return (true, attempt2.Value, null);
            },
            h.ParticipantA);

        var session = h.CreateSession(beforeRoot: baseRoot);
        session.ExecuteTopLevel(
            h.ParticipantA,
            aCtx =>
            {
                var outer = aCtx.TryCandidate(
                    CandidateValidationMode.Local,
                    outerCtx =>
                    {
                        Assert.Equal(1, outerCtx.CandidateDepth);
                        outerCtx.Write(h.KeyA, 50);
                        var ok = outerCtx.InvokeInternal(h.OpB, null, out var res, out _);
                        Assert.True(ok);
                        Assert.Equal(222, res);
                        return ParticipantResult.Accept();
                    });

                Assert.True(outer.IsAccepted);
                Assert.Equal(50, aCtx.ReadCurrent(h.KeyA));
                Assert.Equal(222, aCtx.ReadCurrent(h.KeyB));
                return Unit.Value;
            });

        var build = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
        Assert.Equal(TransactionOutcome.Committed, build.Outcome);
        Assert.NotNull(build.NextRoot);
        Assert.NotNull(build.Record);

        Assert.Equal(50, build.NextRoot.State.Read(h.KeyA));
        Assert.Equal(222, build.NextRoot.State.Read(h.KeyB));
        Assert.NotEqual(timer1, timer2);
        Assert.True(timer2.IssuanceSerial > timer1.IssuanceSerial);

        Assert.Equal(new[] { timer2 }, build.Record.ScheduledWorkIds.ToArray());
        Assert.Equal(new[] { existingWorkId }, build.Record.CancelledWorkIds.ToArray());
        Assert.False(build.NextRoot.PendingWork.TryGetActive(existingWorkId, out _));
        Assert.True(build.NextRoot.PendingWork.TryGetActive(timer2, out var timer2Entry));
        Assert.Equal(2, timer2Entry.OrderKey.OrderSequence);
        Assert.Equal(2, build.NextRoot.LastOrderSequence);

        var committedFact = Assert.Single(build.Record.Facts);
        Assert.Equal(new FactCoordinate(h.RuntimeId, new Revision(1), 0), committedFact.Coordinate);
        Assert.Equal("inner2-fact", committedFact.ReadPayload<string>());
    }

    /// <summary>
    /// SP02 / G02 / R02：验证外层候选拒绝时，已合并进外层的内层候选写入、延迟工作、取消、事实及 <c>OrderSequence</c> 全部整体回滚。
    /// </summary>
    [Fact]
    public void Sp02_OuterCandidateReject_RollsBackAcceptedInnerCandidateCompletely()
    {
        var h = new ThreeOwnerHarness(initialA: 10, initialB: 20, initialOrderSeq: 1, initialSerial: 1);
        var existingWorkId = new WorkId(h.Scope, 1);
        var existingEntry = new PendingWorkEntry(
            existingWorkId,
            h.CmdTimer,
            frozenPayload: "keep-me",
            new WorkOrderKey(new LogicalInstant(500), 0, 1),
            causeWorkId: null,
            WorkIssuer.FromParticipant(h.ParticipantB),
            ImmutableArray<StatePrecondition>.Empty,
            CommandRejectionDisposition.BlockForRecovery,
            allowManualExecutionWhenBlocked: false);
        var baseRoot = new CommitRoot(
            h.Scope,
            h.InitialRoot.Now,
            h.InitialRoot.Revision,
            0,
            0,
            lastOrderSequence: 1,
            h.InitialRoot.State,
            PendingWorkIndex.Empty.AddActive(existingEntry),
            ImmutableArray<CommittedFact>.Empty,
            null);

        WorkId innerTimer = default;
        WorkId rootTimer = default;

        h.Dispatcher.RegisterOperation(
            h.OpB,
            (bCtx, _) =>
            {
                var inner = bCtx.TryCandidate(
                    CandidateValidationMode.Local,
                    innerCtx =>
                    {
                        innerCtx.Write(h.KeyB, 222);
                        innerTimer = innerCtx.DeferInternal(h.CmdTimer, "inner", new LogicalInstant(250), default);
                        Assert.True(innerCtx.CancelWork(existingWorkId));
                        innerCtx.RecordFactInternal(0, "inner-fact");
                        return ParticipantResult.Accept();
                    });
                Assert.True(inner.IsAccepted);
                return (true, null, null);
            },
            h.ParticipantA);

        var session = h.CreateSession(beforeRoot: baseRoot);
        session.ExecuteTopLevel(
            h.ParticipantA,
            aCtx =>
            {
                var outer = aCtx.TryCandidate(
                    CandidateValidationMode.Local,
                    outerCtx =>
                    {
                        outerCtx.Write(h.KeyA, 50);
                        Assert.True(outerCtx.InvokeInternal(h.OpB, null, out _, out _));
                        Assert.Equal(222, outerCtx.ReadCurrent(h.KeyB));
                        return ParticipantResult.Reject("a.outer_abort", "outer candidate aborted");
                    });

                Assert.True(outer.IsRejected);
                Assert.Equal("a.outer_abort", outer.Rejection.GetValueOrDefault().Code);
                Assert.Equal(10, aCtx.ReadCurrent(h.KeyA));
                Assert.Equal(20, aCtx.ReadCurrent(h.KeyB));

                // 在根作用域安排新工作：OrderSequence 必须无空洞接续 2，IssuanceSerial 必须大于 innerTimer。
                rootTimer = aCtx.DeferInternal(h.CmdTimer, "root", new LogicalInstant(300), default);
                Assert.False(aCtx.CancelWork(innerTimer));
                return Unit.Value;
            });

        var build = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
        Assert.Equal(TransactionOutcome.Committed, build.Outcome);
        Assert.NotNull(build.NextRoot);
        Assert.NotNull(build.Record);

        Assert.Equal(10, build.NextRoot.State.Read(h.KeyA));
        Assert.Equal(20, build.NextRoot.State.Read(h.KeyB));
        Assert.Empty(build.Record.WrittenStates);
        Assert.Empty(build.Record.CancelledWorkIds);
        Assert.Empty(build.Record.Facts);
        Assert.Equal(new[] { rootTimer }, build.Record.ScheduledWorkIds.ToArray());
        Assert.True(build.NextRoot.PendingWork.TryGetActive(existingWorkId, out _));
        Assert.True(build.NextRoot.PendingWork.TryGetActive(rootTimer, out var rootEntry));
        Assert.Equal(2, rootEntry.OrderKey.OrderSequence);
        Assert.True(rootTimer.IssuanceSerial > innerTimer.IssuanceSerial);
    }

    /// <summary>
    /// R04 / R07：验证 <c>TryCandidate&lt;TResult&gt;</c> 对未提供编解码器的可变返回类型直接拒绝并毒化，
    /// 提供 <see cref="JsonValueCodec{T}"/> 时对返回值进行冻结与重新物化隔离。
    /// </summary>
    [Fact]
    public void TryCandidate_EnforcesReturnValueIsolation()
    {
        // 1. 缺少 codec 返回 List<string> -> 抛出 InvalidOperationException 并毒化。
        var h1 = new ThreeOwnerHarness();
        var s1 = h1.CreateSession();
        s1.ExecuteTopLevel(
            h1.ParticipantA,
            ctx =>
            {
                Assert.Throws<InvalidOperationException>(() =>
                    ctx.TryCandidate(
                        CandidateValidationMode.Local,
                        _ => ParticipantResult<List<string>>.Accept(["unsafe"])));
                return Unit.Value;
            });
        Assert.Equal(TransactionOutcome.Faulted, s1.FinalizeRoot(CommitKind.WorkExecution, 0, 1).Outcome);

        // 2. 提供 JsonValueCodec<List<string>> -> 候选内部保留引用被修改不影响返回副本。
        var h2 = new ThreeOwnerHarness();
        var s2 = h2.CreateSession();
        var codec = new JsonValueCodec<List<string>>();
        List<string>? leaked = null;
        s2.ExecuteTopLevel(
            h2.ParticipantA,
            ctx =>
            {
                var res = ctx.TryCandidate(
                    CandidateValidationMode.Local,
                    _ =>
                    {
                        leaked = ["plan-a"];
                        return ParticipantResult<List<string>>.Accept(leaked);
                    },
                    resultCodec: codec);

                Assert.True(res.IsAccepted);
                Assert.NotNull(leaked);
                Assert.NotSame(leaked, res.Value);
                leaked.Add("tampered");
                Assert.Equal(new[] { "plan-a" }, res.Value);
                return Unit.Value;
            });
        Assert.Equal(TransactionOutcome.Committed, s2.FinalizeRoot(CommitKind.WorkExecution, 0, 1).Outcome);
    }

    /// <summary>
    /// G02 / R02：验证超出独立 <c>MaxCandidateDepth</c> 上限时抛出 <see cref="TransactionBudgetExceededException"/>
    /// 并毒化会话（<see cref="TransactionOutcome.BudgetExhausted"/>）。
    /// </summary>
    [Fact]
    public void G02_MaxCandidateDepthExceeded_ThrowsBudgetExceptionAndPoisonsSession()
    {
        var h = new ThreeOwnerHarness();
        var limits = ThreeOwnerHarness.DefaultLimits with
        {
            MaxCandidateDepth = 2,
            MaxCandidateAttemptsPerTransaction = 100,
        };
        var session = h.CreateSession(limits: limits);
        TransactionBudgetExceededException? caught = null;

        session.ExecuteTopLevel(
            h.ParticipantA,
            rootCtx =>
            {
                var outerEx = Assert.Throws<InvalidOperationException>(() =>
                    rootCtx.TryCandidate(
                        CandidateValidationMode.Local,
                        d1 =>
                        {
                            d1.TryCandidate(
                                CandidateValidationMode.Local,
                                d2 =>
                                {
                                    caught = Assert.Throws<TransactionBudgetExceededException>(() =>
                                        d2.TryCandidate(CandidateValidationMode.Local, _ => ParticipantResult.Accept()));
                                    return ParticipantResult.Accept();
                                });
                            return ParticipantResult.Accept();
                        }));
                Assert.Same(caught, outerEx.InnerException);
                return Unit.Value;
            });

        Assert.NotNull(caught);
        Assert.Equal("MaxCandidateDepth", caught.BudgetKind);
        Assert.Equal(2, caught.Limit);

        var build = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
        Assert.Equal(TransactionOutcome.BudgetExhausted, build.Outcome);
        Assert.Null(build.NextRoot);
        Assert.Same(caught, build.Fault);
    }

    /// <summary>
    /// G02 / R02：验证 <c>MaxCandidateAttemptsPerTransaction</c> 跨被拒候选累计（不随回滚重置），
    /// 即使嵌套深度仅为 1，超出总尝试次数仍返回 <see cref="TransactionOutcome.BudgetExhausted"/>。
    /// </summary>
    [Fact]
    public void G02_MaxCandidateAttempts_CountsAcrossRejectedDepthOneCandidates()
    {
        var h = new ThreeOwnerHarness();
        var limits = ThreeOwnerHarness.DefaultLimits with
        {
            MaxCandidateDepth = 4,
            MaxCandidateAttemptsPerTransaction = 3,
        };
        var session = h.CreateSession(limits: limits);
        TransactionBudgetExceededException? caught = null;

        session.ExecuteTopLevel(
            h.ParticipantA,
            ctx =>
            {
                for (var i = 0; i < 3; i++)
                {
                    var attempt = ctx.TryCandidate(
                        CandidateValidationMode.Local,
                        child =>
                        {
                            child.Write(h.KeyA, i + 100);
                            return ParticipantResult.Reject("try.again", $"attempt {i}");
                        });
                    Assert.True(attempt.IsRejected);
                }

                caught = Assert.Throws<TransactionBudgetExceededException>(() =>
                    ctx.TryCandidate(CandidateValidationMode.Local, _ => ParticipantResult.Accept()));
                return Unit.Value;
            });

        Assert.NotNull(caught);
        Assert.Equal("MaxCandidateAttemptsPerTransaction", caught.BudgetKind);
        Assert.Equal(3, caught.Limit);

        var build = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
        Assert.Equal(TransactionOutcome.BudgetExhausted, build.Outcome);
        Assert.Null(build.NextRoot);
    }

    /// <summary>
    /// G02：验证在子候选活跃期间通过捕获的父 <see cref="TransactionContext"/> 执行读或写，
    /// 均立即抛出 <see cref="InvalidOperationException"/> 并毒化顶层事务。
    /// </summary>
    /// <param name="writeAttempt">为 <see langword="true"/> 时测试非法写入；为 <see langword="false"/> 时测试非法读取。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void G02_CapturedParentContextDuringChildCandidate_ThrowsAndPoisons(bool writeAttempt)
    {
        var h = new ThreeOwnerHarness();
        var session = h.CreateSession();
        InvalidOperationException? innerEscape = null;

        session.ExecuteTopLevel(
            h.ParticipantA,
            parentCtx =>
            {
                var propagated = Assert.Throws<InvalidOperationException>(() =>
                    parentCtx.TryCandidate(
                        CandidateValidationMode.Local,
                        childCtx =>
                        {
                            innerEscape = Assert.Throws<InvalidOperationException>(() =>
                            {
                                if (writeAttempt)
                                {
                                    parentCtx.Write(h.KeyA, 999);
                                }
                                else
                                {
                                    _ = parentCtx.ReadCurrent(h.KeyA);
                                }
                            });

                            return ParticipantResult.Reject("hide.fault", "must not mask poison");
                        }));
                Assert.Same(innerEscape, propagated.InnerException);
                return Unit.Value;
            });

        Assert.NotNull(innerEscape);
        var build = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
        Assert.Equal(TransactionOutcome.Faulted, build.Outcome);
        Assert.Same(innerEscape, build.Fault);
    }

    /// <summary>
    /// G02：验证在子参与者调用、局部候选校验器、全局最终约束与事务内只读查询活跃期间，
    /// 访问捕获的父 <see cref="TransactionContext"/> 均抛出 <see cref="InvalidOperationException"/> 并毒化会话。
    /// </summary>
    [Fact]
    public void G02_CapturedContextDuringChildInvocationValidatorOrQuery_ThrowsAndPoisons()
    {
        // 1. 子参与者调用期间访问父上下文。
        {
            var h = new ThreeOwnerHarness();
            TransactionContext? capturedParent = null;
            h.Dispatcher.RegisterOperation(
                h.OpB,
                (_, _) =>
                {
                    Assert.NotNull(capturedParent);
                    Assert.Throws<InvalidOperationException>(() => capturedParent.Write(h.KeyA, 55));
                    return (true, null, null);
                },
                h.ParticipantA);

            var session = h.CreateSession();
            session.ExecuteTopLevel(
                h.ParticipantA,
                aCtx =>
                {
                    capturedParent = aCtx;
                    Assert.Throws<InvalidOperationException>(() => aCtx.InvokeInternal(h.OpB, null, out _, out _));
                    return Unit.Value;
                });
            Assert.Equal(TransactionOutcome.Faulted, session.FinalizeRoot(CommitKind.WorkExecution, 0, 1).Outcome);
        }

        // 2. 局部候选校验器期间访问父上下文。
        {
            var h = new ThreeOwnerHarness();
            var session = h.CreateSession();
            session.ExecuteTopLevel(
                h.ParticipantA,
                aCtx =>
                {
                    Assert.Throws<InvalidOperationException>(() =>
                        aCtx.TryCandidate(
                            CandidateValidationMode.Local,
                            child =>
                            {
                                child.Write(h.KeyA, 12);
                                return ParticipantResult.Accept();
                            },
                            localValidator: view =>
                            {
                                Assert.Throws<InvalidOperationException>(() => _ = aCtx.ReadBefore(h.KeyA));
                                return ValidationResult.Valid;
                            }));
                    return Unit.Value;
                });
            Assert.Equal(TransactionOutcome.Faulted, session.FinalizeRoot(CommitKind.WorkExecution, 0, 1).Outcome);
        }

        // 3. 全局最终约束（FinalizeRoot 阶段）期间访问捕获的上下文。
        {
            var h = new ThreeOwnerHarness();
            TransactionContext? capturedRoot = null;
            var constraint = new FinalConstraintEntry(
                0,
                0,
                new SymbolName("escape-check"),
                view =>
                {
                    Assert.NotNull(capturedRoot);
                    Assert.Throws<InvalidOperationException>(() => _ = capturedRoot.ReadCurrent(h.KeyA));
                    return ValidationResult.Valid;
                });

            var session = h.CreateSession(finalConstraints: [constraint]);
            session.ExecuteTopLevel(
                h.ParticipantA,
                aCtx =>
                {
                    capturedRoot = aCtx;
                    aCtx.Write(h.KeyA, 15);
                    return Unit.Value;
                });
            Assert.Equal(TransactionOutcome.Faulted, session.FinalizeRoot(CommitKind.WorkExecution, 0, 1).Outcome);
        }

        // 4. 事务内只读查询期间访问暂停的活动上下文。
        {
            var h = new ThreeOwnerHarness();
            TransactionContext? capturedRoot = null;
            h.Dispatcher.RegisterQuery(
                0,
                (view, _) =>
                {
                    Assert.Equal(15, view.Read(h.KeyA));
                    Assert.NotNull(capturedRoot);
                    Assert.Throws<InvalidOperationException>(() => capturedRoot.Write(h.KeyA, 999));
                    return 15;
                });

            var session = h.CreateSession();
            session.ExecuteTopLevel(
                h.ParticipantA,
                aCtx =>
                {
                    capturedRoot = aCtx;
                    aCtx.Write(h.KeyA, 15);
                    _ = aCtx.QueryInternal(0, useCurrent: true, frozenRequest: null);
                    return Unit.Value;
                });
            Assert.NotNull(session.PoisonFault);
            Assert.Equal(TransactionOutcome.Faulted, session.FinalizeRoot(CommitKind.WorkExecution, 0, 1).Outcome);
        }
    }

    /// <summary>
    /// G02：验证会话结束后访问已过期的 <see cref="TransactionContext"/>，
    /// 以及子候选结束后在父作用域访问已过期的子 <see cref="TransactionContext"/>，均抛出 <see cref="InvalidOperationException"/>。
    /// </summary>
    [Fact]
    public void G02_ExpiredContextAfterCandidateOrSessionEnds_ThrowsInvalidOperationException()
    {
        var h = new ThreeOwnerHarness();
        TransactionContext? expiredRoot = null;
        var session = h.CreateSession();
        var dummyWork = new WorkId(h.Scope, 99);

        session.ExecuteTopLevel(
            h.ParticipantA,
            ctx =>
            {
                expiredRoot = ctx;
                ctx.Write(h.KeyA, 12);
                return Unit.Value;
            });

        var committed = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
        Assert.Equal(TransactionOutcome.Committed, committed.Outcome);
        Assert.NotNull(expiredRoot);

        Assert.Throws<InvalidOperationException>(() => _ = expiredRoot.ReadBefore(h.KeyA));
        Assert.Throws<InvalidOperationException>(() => _ = expiredRoot.ReadCurrent(h.KeyA));
        Assert.Throws<InvalidOperationException>(() => expiredRoot.Write(h.KeyA, 13));
        Assert.Throws<InvalidOperationException>(() => _ = expiredRoot.CancelWork(dummyWork));
        Assert.Throws<InvalidOperationException>(() =>
            _ = expiredRoot.TryCandidate(CandidateValidationMode.Local, _ => ParticipantResult.Accept()));

        // 子候选退出后继续访问逃逸的子上下文会毒化父会话。
        var session2 = h.CreateSession();
        session2.ExecuteTopLevel(
            h.ParticipantA,
            parentCtx =>
            {
                TransactionContext? escapedChild = null;
                var res = parentCtx.TryCandidate(
                    CandidateValidationMode.Local,
                    childCtx =>
                    {
                        escapedChild = childCtx;
                        return ParticipantResult.Accept();
                    });
                Assert.True(res.IsAccepted);
                Assert.NotNull(escapedChild);
                Assert.Throws<InvalidOperationException>(() => _ = escapedChild.ReadCurrent(h.KeyA));
                return Unit.Value;
            });
        Assert.Equal(TransactionOutcome.Faulted, session2.FinalizeRoot(CommitKind.WorkExecution, 0, 1).Outcome);
    }

    /// <summary>
    /// G02：验证从其他托管线程访问 <see cref="TransactionContext"/> 时立即抛出 <see cref="InvalidOperationException"/> 并毒化会话。
    /// </summary>
    /// <param name="writeAttempt">为 <see langword="true"/> 时测试跨线程写入；为 <see langword="false"/> 时测试跨线程读取。</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void G02_CrossThreadContextAccess_ThrowsAndPoisonsSession(bool writeAttempt)
    {
        var h = new ThreeOwnerHarness();
        var session = h.CreateSession();
        Exception? remoteException = null;

        session.ExecuteTopLevel(
            h.ParticipantA,
            ctx =>
            {
                ctx.Write(h.KeyA, 33);
                var worker = new Thread(() =>
                {
                    try
                    {
                        if (writeAttempt)
                        {
                            ctx.Write(h.KeyA, 44);
                        }
                        else
                        {
                            _ = ctx.ReadCurrent(h.KeyA);
                        }
                    }
                    catch (Exception ex)
                    {
                        remoteException = ex;
                    }
                });
                worker.Start();
                worker.Join();
                return Unit.Value;
            });

        var invalidOp = Assert.IsType<InvalidOperationException>(remoteException);
        Assert.Same(invalidOp, session.PoisonFault);

        var build = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
        Assert.Equal(TransactionOutcome.Faulted, build.Outcome);
        Assert.Null(build.NextRoot);
        Assert.Same(invalidOp, build.Fault);
    }

    /// <summary>
    /// G02 / F03：验证直接 <c>Invoke</c> 返回拒绝后，当前草稿立即进入不可提交的拒绝态：
    /// 忽略拒绝继续修改会毒化并抛出异常；不修改直接接受也无法提交（候选内则自动回滚为拒绝）。
    /// </summary>
    [Fact]
    public void G02_DirectRejectedInvoke_MarksDraftRejectedAndPreventsCommit()
    {
        var reason = new RejectionReason(RejectionCategory.RuleViolation, "b.denied", "denied by B");

        // 1. 忽略拒绝并尝试继续写入 -> 抛 InvalidOperationException 并毒化为 Faulted。
        {
            var h = new ThreeOwnerHarness(initialA: 10, initialB: 20);
            h.Dispatcher.RegisterOperation(
                h.OpB,
                (bCtx, _) =>
                {
                    bCtx.Write(h.KeyB, 77);
                    return (false, null, reason);
                },
                h.ParticipantA);

            var session = h.CreateSession();
            session.ExecuteTopLevel(
                h.ParticipantA,
                aCtx =>
                {
                    var ok = aCtx.InvokeInternal(h.OpB, null, out _, out var rej);
                    Assert.False(ok);
                    Assert.Equal(reason, rej);
                    Assert.True(session.IsRootRejected);

                    Assert.Throws<InvalidOperationException>(() => aCtx.Write(h.KeyA, 88));
                    return Unit.Value;
                });
            Assert.Equal(TransactionOutcome.Faulted, session.FinalizeRoot(CommitKind.WorkExecution, 0, 1).Outcome);
        }

        // 2. 忽略拒绝但不继续写入、假装返回接受 -> FinalizeRoot 仍返回 Rejected，B 的局部写入不生效。
        {
            var h = new ThreeOwnerHarness(initialA: 10, initialB: 20);
            h.Dispatcher.RegisterOperation(
                h.OpB,
                (bCtx, _) =>
                {
                    bCtx.Write(h.KeyB, 77);
                    return (false, null, reason);
                },
                h.ParticipantA);

            var session = h.CreateSession();
            session.ExecuteTopLevel(
                h.ParticipantA,
                aCtx =>
                {
                    Assert.False(aCtx.InvokeInternal(h.OpB, null, out _, out _));
                    return CommandResult.Accept();
                });

            var build = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
            Assert.Equal(TransactionOutcome.Rejected, build.Outcome);
            Assert.Equal(reason, build.Rejection);
            Assert.Null(build.NextRoot);
            Assert.Equal(20, h.InitialRoot.State.Read(h.KeyB));
        }

        // 3. 在 TryCandidate 内忽略直接 Invoke 的拒绝并返回 Accept -> TryCandidate 强制回滚并返回 Rejected。
        {
            var h = new ThreeOwnerHarness(initialA: 10, initialB: 20);
            h.Dispatcher.RegisterOperation(
                h.OpB,
                (bCtx, _) =>
                {
                    bCtx.Write(h.KeyB, 77);
                    return (false, null, reason);
                },
                h.ParticipantA);

            var session = h.CreateSession();
            session.ExecuteTopLevel(
                h.ParticipantA,
                aCtx =>
                {
                    var cand = aCtx.TryCandidate(
                        CandidateValidationMode.Local,
                        child =>
                        {
                            Assert.False(child.InvokeInternal(h.OpB, null, out _, out _));
                            return ParticipantResult.Accept();
                        });
                    Assert.True(cand.IsRejected);
                    Assert.Equal(reason, cand.Rejection);
                    Assert.Equal(20, aCtx.ReadCurrent(h.KeyB));
                    return Unit.Value;
                });

            var build = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
            Assert.Equal(TransactionOutcome.Committed, build.Outcome);
            Assert.NotNull(build.NextRoot);
            Assert.Equal(20, build.NextRoot.State.Read(h.KeyB));
        }
    }

    #endregion

    #region R01 / G01：WorkId 防 ABA 与取消权限

    /// <summary>
    /// R01 / G01：验证被拒候选安排的 <c>timerA</c> 不会复用 <see cref="WorkId"/>，
    /// 父作用域后续安排的 <c>timerB</c> 拥有严格更大的 <c>IssuanceSerial</c>、未受污染的 <c>OrderSequence == 1</c>，
    /// 且使用旧句柄 <c>CancelWork(timerA)</c> 返回 <see langword="false"/> 而不影响 <c>timerB</c>。
    /// </summary>
    [Fact]
    public void R01_RejectedCandidateWorkId_CannotCancelSubsequentWorkAndLeavesNoOrderSequenceGap()
    {
        var h = new ThreeOwnerHarness(initialOrderSeq: 0, initialSerial: 0);
        var session = h.CreateSession();
        WorkId timerA = default;
        WorkId timerB = default;

        session.ExecuteTopLevel(
            h.ParticipantA,
            ctx =>
            {
                var cand = ctx.TryCandidate(
                    CandidateValidationMode.Local,
                    child =>
                    {
                        timerA = child.DeferInternal(h.CmdTimer, "from-rejected", new LogicalInstant(200), default);
                        return ParticipantResult.Reject("cand.abort", "discard timerA");
                    });

                Assert.True(cand.IsRejected);
                timerB = ctx.DeferInternal(h.CmdTimer, "from-parent", new LogicalInstant(200), default);

                Assert.NotEqual(timerA, timerB);
                Assert.Equal(1, timerA.IssuanceSerial);
                Assert.Equal(2, timerB.IssuanceSerial);
                Assert.True(timerB.IssuanceSerial > timerA.IssuanceSerial);

                // 逃逸句柄无法误取消新工作。
                Assert.False(ctx.CancelWork(timerA));
                return Unit.Value;
            });

        var build = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
        Assert.Equal(TransactionOutcome.Committed, build.Outcome);
        Assert.NotNull(build.NextRoot);
        Assert.NotNull(build.Record);

        Assert.Equal(1, build.NextRoot.PendingWork.ActiveCount);
        Assert.True(build.NextRoot.PendingWork.TryGetActive(timerB, out var entryB));
        Assert.Equal(1, entryB.OrderKey.OrderSequence);
        Assert.Equal(1, build.NextRoot.LastOrderSequence);
        Assert.Empty(build.Record.CancelledWorkIds);
        Assert.Equal(new[] { timerB }, build.Record.ScheduledWorkIds.ToArray());
    }

    /// <summary>
    /// R01 / G01：验证外层候选拒绝会使已接受内层候选通过返回值传出的 <see cref="WorkId"/> 永久失效，
    /// 无法误取消根作用域随后新安排的工作项，且新工作仍获得未受污染的 <c>OrderSequence == 1</c>。
    /// </summary>
    [Fact]
    public void R01_OuterCandidateRejection_InvalidatesWorkIdIssuedByAcceptedInnerCandidate()
    {
        var h = new ThreeOwnerHarness(initialOrderSeq: 0, initialSerial: 0);
        var session = h.CreateSession();
        WorkId innerAcceptedWork = default;
        WorkId rootWork = default;

        session.ExecuteTopLevel(
            h.ParticipantA,
            ctx =>
            {
                var outer = ctx.TryCandidate(
                    CandidateValidationMode.Local,
                    outerCtx =>
                    {
                        var inner = outerCtx.TryCandidate(
                            CandidateValidationMode.Local,
                            innerCtx =>
                            {
                                var id = innerCtx.DeferInternal(h.CmdTimer, "inner-accepted", new LogicalInstant(200), default);
                                return ParticipantResult<WorkId>.Accept(id);
                            });

                        Assert.True(inner.IsAccepted);
                        innerAcceptedWork = inner.Value;
                        return ParticipantResult.Reject("outer.failed", "outer rejects after inner accept");
                    });

                Assert.True(outer.IsRejected);
                rootWork = ctx.DeferInternal(h.CmdTimer, "root-replacement", new LogicalInstant(200), default);

                Assert.NotEqual(innerAcceptedWork, rootWork);
                Assert.Equal(1, innerAcceptedWork.IssuanceSerial);
                Assert.Equal(2, rootWork.IssuanceSerial);
                Assert.False(ctx.CancelWork(innerAcceptedWork));
                return Unit.Value;
            });

        var build = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
        Assert.Equal(TransactionOutcome.Committed, build.Outcome);
        Assert.NotNull(build.NextRoot);
        Assert.Equal(1, build.NextRoot.PendingWork.ActiveCount);
        Assert.True(build.NextRoot.PendingWork.TryGetActive(rootWork, out var entry));
        Assert.Equal(1, entry.OrderKey.OrderSequence);
    }

    /// <summary>
    /// R01 / G01：验证顶层事务故障后在同一发行器上重试时签发严格更大的 <see cref="WorkId"/>，
    /// 故障事务逃逸的旧句柄无法取消重试事务安排的新工作，且语义排序序号仍为 1。
    /// </summary>
    [Fact]
    public void R01_FaultedTopLevelWorkId_CannotCancelRetryWork()
    {
        var h = new ThreeOwnerHarness(initialOrderSeq: 0, initialSerial: 0);
        WorkId faultedWork = default;

        // 第一次尝试：安排工作后抛异常故障回滚。
        var session1 = h.CreateSession();
        Assert.Throws<InvalidOperationException>(() =>
            session1.ExecuteTopLevel<Unit>(
                h.ParticipantA,
                ctx =>
                {
                    faultedWork = ctx.DeferInternal(h.CmdTimer, "attempt-1", new LogicalInstant(200), default);
                    throw new InvalidOperationException("transient-fault");
                }));
        var faultBuild = session1.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
        Assert.Equal(TransactionOutcome.Faulted, faultBuild.Outcome);
        Assert.Equal(1, h.SerialIssuer.LastIssued);

        // 第二次重试：从同一未提交基线根出发，共享单调 WorkId 发行器。
        WorkId retryWork = default;
        var session2 = h.CreateSession(beforeRoot: h.InitialRoot);
        session2.ExecuteTopLevel(
            h.ParticipantA,
            ctx =>
            {
                retryWork = ctx.DeferInternal(h.CmdTimer, "attempt-2", new LogicalInstant(200), default);
                Assert.NotEqual(faultedWork, retryWork);
                Assert.True(retryWork.IssuanceSerial > faultedWork.IssuanceSerial);
                Assert.False(ctx.CancelWork(faultedWork));
                return Unit.Value;
            });

        var retryBuild = session2.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
        Assert.Equal(TransactionOutcome.Committed, retryBuild.Outcome);
        Assert.NotNull(retryBuild.NextRoot);
        Assert.True(retryBuild.NextRoot.PendingWork.TryGetActive(retryWork, out var retryEntry));
        Assert.Equal(1, retryEntry.OrderKey.OrderSequence);
    }

    /// <summary>
    /// R01 / G01：验证未授权参与者取消他人工作、取消外部工作或规则派生工作均抛出 <see cref="UnauthorizedAccessException"/> 并毒化；
    /// 取消已阻塞工作返回 <see langword="false"/>；传入 <see langword="default"/> 或跨实例同 <see cref="RuntimeId"/> 的 <see cref="WorkId"/>
    /// 抛出 <see cref="InvalidOperationException"/> 并毒化。
    /// </summary>
    [Fact]
    public void R01_CancelWork_EnforcesIssuerOwnershipAndRejectsDefaultOrForeignWorkIds()
    {
        // 1. 参与者 B 尝试取消参与者 A 发行的活跃工作 -> UnauthorizedAccessException + 毒化。
        {
            var h = new ThreeOwnerHarness();
            WorkId workByA = default;
            h.Dispatcher.RegisterOperation(
                h.OpB,
                (bCtx, _) =>
                {
                    Assert.Throws<UnauthorizedAccessException>(() => bCtx.CancelWork(workByA));
                    return (true, null, null);
                },
                h.ParticipantA);

            var session = h.CreateSession();
            session.ExecuteTopLevel(
                h.ParticipantA,
                aCtx =>
                {
                    workByA = aCtx.DeferInternal(h.CmdTimer, "a-work", new LogicalInstant(200), default);
                    Assert.Throws<InvalidOperationException>(() => aCtx.InvokeInternal(h.OpB, null, out _, out _));
                    return Unit.Value;
                });
            Assert.Equal(TransactionOutcome.Faulted, session.FinalizeRoot(CommitKind.WorkExecution, 0, 1).Outcome);
        }

        // 2. 尝试取消外部发行或规则派生的工作 -> UnauthorizedAccessException + 毒化。
        foreach (var nonParticipantIssuer in new[] { WorkIssuer.External, WorkIssuer.FromStateChangeRule(0) })
        {
            var h = new ThreeOwnerHarness(initialOrderSeq: 1, initialSerial: 1);
            var id = new WorkId(h.Scope, 1);
            var index = PendingWorkIndex.Empty.AddActive(new PendingWorkEntry(
                id,
                h.CmdTimer,
                null,
                new WorkOrderKey(new LogicalInstant(200), 0, 1),
                null,
                nonParticipantIssuer,
                ImmutableArray<StatePrecondition>.Empty,
                CommandRejectionDisposition.BlockForRecovery,
                false));
            var root = new CommitRoot(h.Scope, h.InitialRoot.Now, Revision.Zero, 0, 0, 1, h.InitialRoot.State, index, ImmutableArray<CommittedFact>.Empty, null);

            var session = h.CreateSession(beforeRoot: root);
            session.ExecuteTopLevel(
                h.ParticipantA,
                ctx =>
                {
                    Assert.Throws<UnauthorizedAccessException>(() => ctx.CancelWork(id));
                    return Unit.Value;
                });
            Assert.Equal(TransactionOutcome.Faulted, session.FinalizeRoot(CommitKind.WorkExecution, 0, 1).Outcome);
        }

        // 3. 取消已处于阻塞集合的工作返回 false（不毒化）。
        {
            var h = new ThreeOwnerHarness(initialOrderSeq: 1, initialSerial: 1);
            var blockedId = new WorkId(h.Scope, 1);
            var index = PendingWorkIndex.Empty
                .AddActive(new PendingWorkEntry(
                    blockedId,
                    h.CmdTimer,
                    null,
                    new WorkOrderKey(new LogicalInstant(200), 0, 1),
                    null,
                    WorkIssuer.FromParticipant(h.ParticipantA),
                    ImmutableArray<StatePrecondition>.Empty,
                    CommandRejectionDisposition.BlockForRecovery,
                    false))
                .MoveActiveToBlocked(blockedId, new WorkFailureInfo("Fault", "err", "msg", null, Revision.Zero, h.InitialRoot.Now, 1));
            var root = new CommitRoot(h.Scope, h.InitialRoot.Now, Revision.Zero, 0, 0, 1, h.InitialRoot.State, index, ImmutableArray<CommittedFact>.Empty, null);

            var session = h.CreateSession(beforeRoot: root);
            session.ExecuteTopLevel(
                h.ParticipantA,
                ctx =>
                {
                    Assert.False(ctx.CancelWork(blockedId));
                    return Unit.Value;
                });
            Assert.Equal(TransactionOutcome.Committed, session.FinalizeRoot(CommitKind.WorkExecution, 0, 1).Outcome);
        }

        // 4. default WorkId -> InvalidOperationException + 毒化。
        {
            var h = new ThreeOwnerHarness();
            var session = h.CreateSession();
            session.ExecuteTopLevel(
                h.ParticipantA,
                ctx =>
                {
                    Assert.Throws<InvalidOperationException>(() => ctx.CancelWork(default));
                    return Unit.Value;
                });
            Assert.Equal(TransactionOutcome.Faulted, session.FinalizeRoot(CommitKind.WorkExecution, 0, 1).Outcome);
        }

        // 5. 跨运行实例（相同 RuntimeId）WorkId -> InvalidOperationException + 毒化。
        {
            var h = new ThreeOwnerHarness();
            var foreignScope = new RuntimeScopeToken(h.RuntimeId);
            var foreignWorkId = new WorkId(foreignScope, 1);
            var session = h.CreateSession();
            session.ExecuteTopLevel(
                h.ParticipantA,
                ctx =>
                {
                    Assert.Throws<InvalidOperationException>(() => ctx.CancelWork(foreignWorkId));
                    return Unit.Value;
                });
            Assert.Equal(TransactionOutcome.Faulted, session.FinalizeRoot(CommitKind.WorkExecution, 0, 1).Outcome);
        }
    }

    #endregion

    #region R03 / G03 / SP04：Local 与 Full 候选校验及全局最终约束（F04）

    /// <summary>
    /// R03 / G03 / SP04：A 将总容量从 100 降至 50（此时 B=40、C=40 总和 80 &gt; 50），
    /// B 使用 <see cref="CandidateValidationMode.Local"/> 降至 25（总和 65 &gt; 50 仍全局非法）成功合并；
    /// 随后 C 降至 25（总和 50 &lt;= 50），顶层 <c>FinalizeRoot</c> 原子提交。
    /// </summary>
    [Fact]
    public void Sp04_LocalCandidateAllowsTemporaryGlobalViolationThenCommitsWhenRebalanced()
    {
        var h = new ThreeOwnerHarness(initialA: 100, initialB: 40, initialC: 40);
        var capConstraint = CreateCapacityConstraint(h);
        TransactionSession.ValidateInitialState(h.InitialRoot, [capConstraint]);

        h.Dispatcher.RegisterOperation(
            h.OpB,
            (bCtx, _) =>
            {
                var local = bCtx.TryCandidate(
                    CandidateValidationMode.Local,
                    child =>
                    {
                        child.Write(h.KeyB, 25);
                        return ParticipantResult.Accept();
                    },
                    localValidator: v => v.Current.Read(h.KeyB) >= 0
                        ? ValidationResult.Valid
                        : ValidationResult.Reject("b.negative", "B cannot be negative"));

                Assert.True(local.IsAccepted);
                return (true, null, null);
            },
            h.ParticipantA);

        h.Dispatcher.RegisterOperation(
            h.OpC,
            (cCtx, _) =>
            {
                cCtx.Write(h.KeyC, 25);
                return (true, null, null);
            },
            h.ParticipantA);

        var session = h.CreateSession(finalConstraints: [capConstraint]);
        session.ExecuteTopLevel(
            h.ParticipantA,
            aCtx =>
            {
                aCtx.Write(h.KeyA, 50);
                Assert.True(aCtx.InvokeInternal(h.OpB, null, out _, out _));
                Assert.Equal(25, aCtx.ReadCurrent(h.KeyB));
                Assert.True(aCtx.InvokeInternal(h.OpC, null, out _, out _));
                return Unit.Value;
            });

        var build = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
        Assert.Equal(TransactionOutcome.Committed, build.Outcome);
        Assert.NotNull(build.NextRoot);
        Assert.Equal(50, build.NextRoot.State.Read(h.KeyA));
        Assert.Equal(25, build.NextRoot.State.Read(h.KeyB));
        Assert.Equal(25, build.NextRoot.State.Read(h.KeyC));
    }

    /// <summary>
    /// R03 / G03 / SP04：在相同的中间态（cap=50, B=40, C=40）下，B 使用 <see cref="CandidateValidationMode.Full"/>
    /// 降至 25 会被全局最终约束立即拒绝并回滚，从而允许 B 回退到降至 10 的合法方案。
    /// </summary>
    [Fact]
    public void Sp04_FullCandidateRejectsTemporaryGlobalViolationAndAllowsFallback()
    {
        var h = new ThreeOwnerHarness(initialA: 100, initialB: 40, initialC: 40);
        var capConstraint = CreateCapacityConstraint(h);

        h.Dispatcher.RegisterOperation(
            h.OpB,
            (bCtx, _) =>
            {
                var first = bCtx.TryCandidate(
                    CandidateValidationMode.Full,
                    child =>
                    {
                        child.Write(h.KeyB, 25);
                        return ParticipantResult.Accept();
                    });

                Assert.True(first.IsRejected);
                Assert.Equal(RejectionCategory.ConstraintViolation, first.Rejection.GetValueOrDefault().Category);
                Assert.Equal("capacity.exceeded", first.Rejection.GetValueOrDefault().Code);
                Assert.Equal(40, bCtx.ReadCurrent(h.KeyB));

                // 回退到满足全局约束的方案（10 + 40 == 50）。
                var fallback = bCtx.TryCandidate(
                    CandidateValidationMode.Full,
                    child =>
                    {
                        child.Write(h.KeyB, 10);
                        return ParticipantResult.Accept();
                    });

                Assert.True(fallback.IsAccepted);
                return (true, null, null);
            },
            h.ParticipantA);

        var session = h.CreateSession(finalConstraints: [capConstraint]);
        session.ExecuteTopLevel(
            h.ParticipantA,
            aCtx =>
            {
                aCtx.Write(h.KeyA, 50);
                Assert.True(aCtx.InvokeInternal(h.OpB, null, out _, out _));
                return Unit.Value;
            });

        var build = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
        Assert.Equal(TransactionOutcome.Committed, build.Outcome);
        Assert.NotNull(build.NextRoot);
        Assert.Equal(50, build.NextRoot.State.Read(h.KeyA));
        Assert.Equal(10, build.NextRoot.State.Read(h.KeyB));
        Assert.Equal(40, build.NextRoot.State.Read(h.KeyC));
    }

    /// <summary>
    /// R03 / G03 / SP04：若 B 的 <see cref="CandidateValidationMode.Local"/> 候选合并后 C 未释放（总和 65 &gt; 50），
    /// 顶层 <c>FinalizeRoot</c> 必须拒绝并整体回滚，且不得触发 R06 状态变化规则求值。
    /// </summary>
    [Fact]
    public void Sp04_UnrebalancedLocalMerge_RejectedAtFinalizeRootAndSkipsStateChangeRules()
    {
        var h = new ThreeOwnerHarness(initialA: 100, initialB: 40, initialC: 40);
        var capConstraint = CreateCapacityConstraint(h);

        h.Dispatcher.RegisterOperation(
            h.OpB,
            (bCtx, _) =>
            {
                var local = bCtx.TryCandidate(
                    CandidateValidationMode.Local,
                    child =>
                    {
                        child.Write(h.KeyB, 25);
                        return ParticipantResult.Accept();
                    });
                Assert.True(local.IsAccepted);
                return (true, null, null);
            },
            h.ParticipantA);

        var session = h.CreateSession(finalConstraints: [capConstraint]);
        session.ExecuteTopLevel(
            h.ParticipantA,
            aCtx =>
            {
                aCtx.Write(h.KeyA, 50);
                Assert.True(aCtx.InvokeInternal(h.OpB, null, out _, out _));
                return Unit.Value;
            });

        var build = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
        Assert.Equal(TransactionOutcome.Rejected, build.Outcome);
        Assert.Equal("capacity.exceeded", build.Rejection.GetValueOrDefault().Code);
        Assert.Null(build.NextRoot);
        Assert.Equal(0, h.Dispatcher.StateChangeEvaluationCount);
        Assert.Equal(100, h.InitialRoot.State.Read(h.KeyA));
        Assert.Equal(40, h.InitialRoot.State.Read(h.KeyB));
        Assert.Equal(40, h.InitialRoot.State.Read(h.KeyC));
    }

    /// <summary>
    /// R03 / F04：验证局部校验器拒绝候选时跳过全局约束且按顺序执行多个全局约束；
    /// 初始状态违反全局最终约束时 <c>ValidateInitialState</c> 抛出 <see cref="InvalidOperationException"/>。
    /// </summary>
    [Fact]
    public void InitialStateConstraintViolation_ThrowsAndLocalValidatorShortCircuitsFullValidation()
    {
        var invalidHarness = new ThreeOwnerHarness(initialA: 50, initialB: 40, initialC: 40);
        var capConstraint = CreateCapacityConstraint(invalidHarness);

        var ex = Assert.Throws<InvalidOperationException>(() =>
            TransactionSession.ValidateInitialState(invalidHarness.InitialRoot, [capConstraint]));
        Assert.Contains("total-capacity", ex.Message, StringComparison.Ordinal);
        Assert.Contains("capacity.exceeded", ex.Message, StringComparison.Ordinal);

        // 局部校验失败时直接回滚，不触发全局约束。
        var validHarness = new ThreeOwnerHarness(initialA: 100, initialB: 40, initialC: 40);
        var finalCalls = 0;
        var countingFinal = new FinalConstraintEntry(
            0,
            0,
            new SymbolName("counting"),
            _ =>
            {
                finalCalls++;
                return ValidationResult.Valid;
            });

        var session = validHarness.CreateSession(finalConstraints: [countingFinal]);
        session.ExecuteTopLevel(
            validHarness.ParticipantA,
            ctx =>
            {
                var cand = ctx.TryCandidate(
                    CandidateValidationMode.Full,
                    child =>
                    {
                        child.Write(validHarness.KeyA, 5);
                        return ParticipantResult.Accept();
                    },
                    localValidator: v =>
                    {
                        Assert.True(v.WasWritten(validHarness.KeyA));
                        Assert.False(v.WasWritten(validHarness.KeyB));
                        Assert.Equal(new[] { validHarness.KeyA.Id }, v.WrittenStates);
                        return ValidationResult.Reject("local.too_small", "capacity below local floor");
                    });
                Assert.True(cand.IsRejected);
                Assert.Equal("local.too_small", cand.Rejection.GetValueOrDefault().Code);
                Assert.Equal(100, ctx.ReadCurrent(validHarness.KeyA));
                return Unit.Value;
            });
        Assert.Equal(0, finalCalls);
        Assert.Equal(TransactionOutcome.Committed, session.FinalizeRoot(CommitKind.WorkExecution, 0, 1).Outcome);
        Assert.Equal(1, finalCalls);

        // 多个全局最终约束按注册序列顺序执行并在首个拒绝处短路。
        var executedOrder = new List<string>();
        var c1 = new FinalConstraintEntry(
            order: 0,
            registrationIndex: 0,
            new SymbolName("first"),
            _ =>
            {
                executedOrder.Add("first");
                return ValidationResult.Reject("c1.fail", "first failed");
            });
        var c2 = new FinalConstraintEntry(
            order: 1,
            registrationIndex: 1,
            new SymbolName("second"),
            _ =>
            {
                executedOrder.Add("second");
                return ValidationResult.Valid;
            });
        var orderSession = validHarness.CreateSession(finalConstraints: [c1, c2]);
        var orderBuild = orderSession.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
        Assert.Equal(TransactionOutcome.Rejected, orderBuild.Outcome);
        Assert.Equal("c1.fail", orderBuild.Rejection.GetValueOrDefault().Code);
        Assert.Equal(new[] { "first" }, executedOrder);
    }

    /// <summary>
    /// R03 / G03：验证逃逸的 <see cref="TransactionValidationView"/> 及其内嵌 <c>Before</c>/<c>Current</c> 视图
    /// 在校验回调返回后立即失效，继续读取将抛出 <see cref="InvalidOperationException"/>（在活跃会话内同时触发毒化）。
    /// </summary>
    [Fact]
    public void EscapedTransactionValidationView_ThrowsAfterValidatorReturnsAndPoisonsLiveSession()
    {
        var h = new ThreeOwnerHarness(initialA: 100, initialB: 40, initialC: 40);
        TransactionValidationView? initView = null;
        IReadOnlyStateView? initBefore = null;
        IReadOnlyStateView? initCurrent = null;

        TransactionSession.ValidateInitialState(
            h.InitialRoot,
            [
                new FinalConstraintEntry(
                    0,
                    0,
                    new SymbolName("capture-init"),
                    v =>
                    {
                        initView = v;
                        initBefore = v.Before;
                        initCurrent = v.Current;
                        Assert.Throws<InvalidOperationException>(() => v.WasWritten(default(StateKey<int>)));
                        return ValidationResult.Valid;
                    }),
            ]);

        Assert.NotNull(initView);
        Assert.NotNull(initBefore);
        Assert.NotNull(initCurrent);
        Assert.Throws<InvalidOperationException>(() => _ = initView.Before);
        Assert.Throws<InvalidOperationException>(() => _ = initView.Current);
        Assert.Throws<InvalidOperationException>(() => _ = initView.WrittenStates);
        Assert.Throws<InvalidOperationException>(() => _ = initView.WasWritten(h.KeyA));
        Assert.Throws<InvalidOperationException>(() => _ = initBefore.Read(h.KeyA));
        Assert.Throws<InvalidOperationException>(() => _ = initCurrent.Read(h.KeyA));

        // 活跃事务中的局部校验视图逃逸访问还会毒化当前会话。
        var session = h.CreateSession();
        session.ExecuteTopLevel(
            h.ParticipantA,
            ctx =>
            {
                TransactionValidationView? escaped = null;
                IReadOnlyStateView? escapedCurrent = null;
                var res = ctx.TryCandidate(
                    CandidateValidationMode.Local,
                    child =>
                    {
                        child.Write(h.KeyA, 90);
                        return ParticipantResult.Accept();
                    },
                    localValidator: v =>
                    {
                        escaped = v;
                        escapedCurrent = v.Current;
                        return ValidationResult.Valid;
                    });
                Assert.True(res.IsAccepted);
                Assert.NotNull(escaped);
                Assert.NotNull(escapedCurrent);

                Assert.Throws<InvalidOperationException>(() => _ = escapedCurrent.Read(h.KeyA));
                Assert.Throws<InvalidOperationException>(() => _ = escaped.WrittenStates);
                return Unit.Value;
            });

        Assert.Equal(TransactionOutcome.Faulted, session.FinalizeRoot(CommitKind.WorkExecution, 0, 1).Outcome);
    }

    private static FinalConstraintEntry CreateCapacityConstraint(ThreeOwnerHarness h) =>
        new(
            order: 0,
            registrationIndex: 0,
            new SymbolName("total-capacity"),
            view =>
            {
                var cap = view.Current.Read(h.KeyA);
                var sum = view.Current.Read(h.KeyB) + view.Current.Read(h.KeyC);
                return sum <= cap
                    ? ValidationResult.Valid
                    : ValidationResult.Reject("capacity.exceeded", $"Allocated {sum} exceeds capacity {cap}.");
            });

    #endregion

    #region 局部版本前提与数值溢出反例

    /// <summary>
    /// 验证 <see cref="StatePrecondition"/> 匹配目标槽位局部版本时，即使无关所有者状态已变更仍成功提交；
    /// 版本不匹配或目标槽位未初始化时返回 <see cref="TransactionOutcome.Conflict"/>；跨实例前提键触发故障。
    /// </summary>
    [Fact]
    public void StatePrecondition_SucceedsWhenUnrelatedOwnerChangedAndConflictsOnMismatch()
    {
        var h = new ThreeOwnerHarness(initialA: 10, initialB: 20, initialRevision: 0);

        // 仅修改无关所有者 B，将根版本推进到 Revision(1)，而 KeyA 的局部版本仍为 Revision.Zero。
        var storeAfterB = h.InitialRoot.State.WithWrite(h.KeyB, 30, new Revision(1), h.ParticipantB);
        var rootRev1 = new CommitRoot(
            h.Scope,
            h.InitialRoot.Now,
            new Revision(1),
            0,
            0,
            0,
            storeAfterB,
            PendingWorkIndex.Empty,
            ImmutableArray<CommittedFact>.Empty,
            null);

        // 1. KeyA 局部前提仍为 0 -> 尽管全局版本已是 1，依然成功提交。
        var okSession = h.CreateSession(beforeRoot: rootRev1);
        okSession.ExecuteTopLevel(
            h.ParticipantA,
            ctx =>
            {
                ctx.Write(h.KeyA, 11);
                return Unit.Value;
            });
        var okBuild = okSession.FinalizeRoot(
            CommitKind.WorkExecution,
            0,
            1,
            preconditions: [new StatePrecondition(h.KeyA.Id, Revision.Zero)]);
        Assert.Equal(TransactionOutcome.Committed, okBuild.Outcome);
        Assert.NotNull(okBuild.NextRoot);
        Assert.Equal(new Revision(2), okBuild.NextRoot.Revision);
        Assert.Equal(11, okBuild.NextRoot.State.Read(h.KeyA));

        // 2. KeyB 局部前提为过时的 0（实际为 1）-> Conflict。
        var staleSession = h.CreateSession(beforeRoot: rootRev1);
        staleSession.ExecuteTopLevel(
            h.ParticipantA,
            ctx =>
            {
                ctx.Write(h.KeyA, 12);
                return Unit.Value;
            });
        var staleBuild = staleSession.FinalizeRoot(
            CommitKind.WorkExecution,
            0,
            1,
            preconditions: [new StatePrecondition(h.KeyB.Id, Revision.Zero)]);
        Assert.Equal(TransactionOutcome.Conflict, staleBuild.Outcome);
        Assert.Equal(RejectionCategory.PreconditionConflict, staleBuild.Rejection.GetValueOrDefault().Category);
        Assert.Equal("state.precondition_mismatch", staleBuild.Rejection.GetValueOrDefault().Code);
        Assert.Null(staleBuild.NextRoot);

        // 3. 未初始化槽位前提 -> Conflict。
        var missingSession = h.CreateSession(beforeRoot: rootRev1);
        var missingBuild = missingSession.FinalizeRoot(
            CommitKind.WorkExecution,
            0,
            1,
            preconditions: [new StatePrecondition(h.UninitKeyA.Id, Revision.Zero)]);
        Assert.Equal(TransactionOutcome.Conflict, missingBuild.Outcome);

        // 4. 跨实例同 RuntimeId 前提键 -> InvalidOperationException / Faulted。
        var foreignScope = new RuntimeScopeToken(h.RuntimeId);
        var foreignOwner = new OwnerId(foreignScope, 1, TestNs, new SymbolName("owner-a"));
        var foreignKey = new StateKey<int>(foreignScope, 0, foreignOwner, new SymbolName("val-a"), ValueStorageMode.Direct, false);
        var foreignSession = h.CreateSession(beforeRoot: rootRev1);
        var foreignBuild = foreignSession.FinalizeRoot(
            CommitKind.WorkExecution,
            0,
            1,
            preconditions: [new StatePrecondition(foreignKey.Id, Revision.Zero)]);
        Assert.Equal(TransactionOutcome.Faulted, foreignBuild.Outcome);
        Assert.IsType<InvalidOperationException>(foreignBuild.Fault);
    }

    /// <summary>
    /// 验证 <see cref="Revision"/> 达到 <see cref="long.MaxValue"/> 时，
    /// 创建 <c>TransactionSession</c> 立即以 <c>checked</c> 语义抛出 <see cref="OverflowException"/>（绝不回绕）。
    /// </summary>
    [Fact]
    public void RevisionAtMaxValue_ThrowsOverflowExceptionOnSessionCreation()
    {
        var h = new ThreeOwnerHarness(initialRevision: long.MaxValue);
        Assert.Throws<OverflowException>(() => h.CreateSession());
    }

    /// <summary>
    /// 验证 <c>WorkIssuanceSerial == long.MaxValue</c> 与 <c>OrderSequence == long.MaxValue</c> 时：
    /// 不派生工作的事务正常提交，一旦尝试 <c>Defer</c> 则抛出 <see cref="OverflowException"/> 并毒化回滚。
    /// </summary>
    [Fact]
    public void WorkSerialAndOrderSequenceAtMaxValue_CommitWithoutDeferAndOverflowOnDefer()
    {
        // 1. WorkIssuanceSerial == long.MaxValue。
        {
            var h = new ThreeOwnerHarness(initialSerial: long.MaxValue);
            var noDefer = h.CreateSession();
            noDefer.ExecuteTopLevel(h.ParticipantA, ctx => { ctx.Write(h.KeyA, 20); return Unit.Value; });
            Assert.Equal(TransactionOutcome.Committed, noDefer.FinalizeRoot(CommitKind.WorkExecution, 0, 1).Outcome);

            var withDefer = h.CreateSession();
            withDefer.ExecuteTopLevel(
                h.ParticipantA,
                ctx =>
                {
                    Assert.Throws<OverflowException>(() =>
                        ctx.DeferInternal(h.CmdTimer, "overflow", new LogicalInstant(200), default));
                    return Unit.Value;
                });
            var build = withDefer.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
            Assert.Equal(TransactionOutcome.Faulted, build.Outcome);
            Assert.IsType<OverflowException>(build.Fault);
            Assert.Equal(long.MaxValue, h.SerialIssuer.LastIssued);
        }

        // 2. OrderSequence == long.MaxValue。
        {
            var h = new ThreeOwnerHarness(initialOrderSeq: long.MaxValue);
            var noDefer = h.CreateSession();
            noDefer.ExecuteTopLevel(h.ParticipantA, ctx => { ctx.Write(h.KeyA, 21); return Unit.Value; });
            var okBuild = noDefer.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
            Assert.Equal(TransactionOutcome.Committed, okBuild.Outcome);
            Assert.NotNull(okBuild.NextRoot);
            Assert.Equal(long.MaxValue, okBuild.NextRoot.LastOrderSequence);

            var withDefer = h.CreateSession();
            withDefer.ExecuteTopLevel(
                h.ParticipantA,
                ctx =>
                {
                    Assert.Throws<OverflowException>(() =>
                        ctx.DeferInternal(h.CmdTimer, "overflow", new LogicalInstant(200), default));
                    return Unit.Value;
                });
            var build = withDefer.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
            Assert.Equal(TransactionOutcome.Faulted, build.Outcome);
            Assert.IsType<OverflowException>(build.Fault);
        }
    }

    /// <summary>
    /// 验证 <c>BaseMicrostep == long.MaxValue</c> 时：无同刻派生（含仅安排未来时刻工作）可正常提交；
    /// 一旦尝试同刻 <c>Defer</c> 或 R06 同刻派生则立即抛出 <see cref="OverflowException"/>；
    /// 同时验证向过去时刻延迟安排会被拒绝。
    /// </summary>
    [Fact]
    public void BaseMicrostepAtMaxValue_SucceedsWithoutSameInstantDeferAndOverflowsOnSameInstantDefer()
    {
        var h = new ThreeOwnerHarness(initialInstant: 100);

        // 1. 不派生任何工作 -> 成功提交。
        var pureWrite = h.CreateSession(baseMicrostep: long.MaxValue);
        pureWrite.ExecuteTopLevel(h.ParticipantA, ctx => { ctx.Write(h.KeyA, 55); return Unit.Value; });
        Assert.Equal(TransactionOutcome.Committed, pureWrite.FinalizeRoot(CommitKind.WorkExecution, long.MaxValue, 1).Outcome);

        // 2. 安排严格未来时刻（microstep 归零）-> 成功提交。
        var futureDefer = h.CreateSession(baseMicrostep: long.MaxValue);
        WorkId futureId = default;
        futureDefer.ExecuteTopLevel(
            h.ParticipantA,
            ctx =>
            {
                futureId = ctx.DeferInternal(h.CmdTimer, "future", new LogicalInstant(101), default);
                return Unit.Value;
            });
        var futureBuild = futureDefer.FinalizeRoot(CommitKind.WorkExecution, long.MaxValue, 1);
        Assert.Equal(TransactionOutcome.Committed, futureBuild.Outcome);
        Assert.NotNull(futureBuild.NextRoot);
        Assert.True(futureBuild.NextRoot.PendingWork.TryGetActive(futureId, out var futureEntry));
        Assert.Equal(0, futureEntry.OrderKey.Microstep);

        // 3. 尝试同刻派生（effectiveAt == null 或 == now）-> OverflowException + Faulted。
        foreach (LogicalInstant? target in new LogicalInstant?[] { null, new LogicalInstant(100) })
        {
            var sameInstant = h.CreateSession(baseMicrostep: long.MaxValue);
            sameInstant.ExecuteTopLevel(
                h.ParticipantA,
                ctx =>
                {
                    Assert.Throws<OverflowException>(() => ctx.DeferInternal(h.CmdTimer, "same", target, default));
                    return Unit.Value;
                });
            var failBuild = sameInstant.FinalizeRoot(CommitKind.WorkExecution, long.MaxValue, 1);
            Assert.Equal(TransactionOutcome.Faulted, failBuild.Outcome);
            Assert.IsType<OverflowException>(failBuild.Fault);
        }

        // 4. R06 状态变化规则在 BaseMicrostep == long.MaxValue 时派生同刻工作 -> OverflowException + Faulted。
        h.Dispatcher.StateChangeEvaluator = (_, _) =>
        [
            new DerivedWorkSpec(0, h.CmdTimer, "rule-same", CommandRejectionDisposition.BlockForRecovery, false),
        ];
        var ruleOverflow = h.CreateSession(baseMicrostep: long.MaxValue);
        ruleOverflow.ExecuteTopLevel(h.ParticipantA, ctx => { ctx.Write(h.KeyA, 66); return Unit.Value; });
        var ruleBuild = ruleOverflow.FinalizeRoot(CommitKind.WorkExecution, long.MaxValue, 1);
        Assert.Equal(TransactionOutcome.Faulted, ruleBuild.Outcome);
        Assert.IsType<OverflowException>(ruleBuild.Fault);
        h.Dispatcher.StateChangeEvaluator = null;

        // 5. 向过去时刻延迟安排 -> InvalidOperationException + Faulted。
        var pastDefer = h.CreateSession();
        pastDefer.ExecuteTopLevel(
            h.ParticipantA,
            ctx =>
            {
                Assert.Throws<InvalidOperationException>(() =>
                    ctx.DeferInternal(h.CmdTimer, "past", new LogicalInstant(99), default));
                return Unit.Value;
            });
        Assert.Equal(TransactionOutcome.Faulted, pastDefer.FinalizeRoot(CommitKind.WorkExecution, 0, 1).Outcome);
    }

    #endregion

    #region 调用深度 / 派生工作 / 事实 / 待处理容量预算

    /// <summary>
    /// 验证超出 <c>MaxParticipantCallDepth</c> 时抛出 <see cref="TransactionBudgetExceededException"/>
    /// 并返回 <see cref="TransactionOutcome.BudgetExhausted"/>。
    /// </summary>
    [Fact]
    public void Budget_MaxParticipantCallDepthExceeded_ReturnsBudgetExhausted()
    {
        var h = new ThreeOwnerHarness();
        h.Dispatcher.RegisterOperation(
            h.OpB,
            (bCtx, req) =>
            {
                bCtx.InvokeInternal(h.OpA, null, out _, out _);
                return (true, null, null);
            });
        h.Dispatcher.RegisterOperation(
            h.OpA,
            (aCtx, req) =>
            {
                aCtx.InvokeInternal(h.OpB, null, out _, out _);
                return (true, null, null);
            });

        var limits = ThreeOwnerHarness.DefaultLimits with { MaxParticipantCallDepth = 3 };
        var session = h.CreateSession(limits: limits);
        var ex = Assert.Throws<TransactionBudgetExceededException>(() =>
            session.ExecuteTopLevel(
                h.ParticipantA,
                aCtx => aCtx.InvokeInternal(h.OpB, null, out _, out _)));

        Assert.Equal("MaxParticipantCallDepth", ex.BudgetKind);
        Assert.Equal(3, ex.Limit);

        var build = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
        Assert.Equal(TransactionOutcome.BudgetExhausted, build.Outcome);
        Assert.Null(build.NextRoot);
    }

    /// <summary>
    /// 验证超出 <c>MaxDerivedWorkPerTransaction</c>（包括直接 <c>Defer</c> 与 R06 状态变化规则派生）
    /// 均返回 <see cref="TransactionOutcome.BudgetExhausted"/> 且不静默丢弃派生工作；
    /// 同时验证被拒候选内的派生计数会随草稿回滚。
    /// </summary>
    [Fact]
    public void Budget_MaxDerivedWorkPerTransactionExceeded_ReturnsBudgetExhausted()
    {
        var limits = ThreeOwnerHarness.DefaultLimits with { MaxDerivedWorkPerTransaction = 2 };

        // 1. 直接 Defer 超限（先验证被拒候选的派生计数会回滚）。
        {
            var h = new ThreeOwnerHarness();
            var session = h.CreateSession(limits: limits);
            session.ExecuteTopLevel(
                h.ParticipantA,
                ctx =>
                {
                    var rejected = ctx.TryCandidate(
                        CandidateValidationMode.Local,
                        child =>
                        {
                            child.DeferInternal(h.CmdTimer, "r1", new LogicalInstant(200), default);
                            child.DeferInternal(h.CmdTimer, "r2", new LogicalInstant(200), default);
                            return ParticipantResult.Reject("abort", "rollback derived count");
                        });
                    Assert.True(rejected.IsRejected);

                    ctx.DeferInternal(h.CmdTimer, "ok1", new LogicalInstant(200), default);
                    ctx.DeferInternal(h.CmdTimer, "ok2", new LogicalInstant(200), default);
                    var ex = Assert.Throws<TransactionBudgetExceededException>(() =>
                        ctx.DeferInternal(h.CmdTimer, "over", new LogicalInstant(200), default));
                    Assert.Equal("MaxDerivedWorkPerTransaction", ex.BudgetKind);
                    Assert.Equal(2, ex.Limit);
                    return Unit.Value;
                });
            Assert.Equal(TransactionOutcome.BudgetExhausted, session.FinalizeRoot(CommitKind.WorkExecution, 0, 1).Outcome);
        }

        // 2. R06 状态变化规则导致总派生数超限 -> 整个事务回滚为 BudgetExhausted。
        {
            var h = new ThreeOwnerHarness();
            h.Dispatcher.StateChangeEvaluator = (_, _) =>
            [
                new DerivedWorkSpec(0, h.CmdTimer, "d1", CommandRejectionDisposition.BlockForRecovery, false),
                new DerivedWorkSpec(1, h.CmdTimer, "d2", CommandRejectionDisposition.BlockForRecovery, false),
            ];

            var session = h.CreateSession(limits: limits);
            session.ExecuteTopLevel(
                h.ParticipantA,
                ctx =>
                {
                    ctx.Write(h.KeyA, 99);
                    ctx.DeferInternal(h.CmdTimer, "manual-1", new LogicalInstant(200), default);
                    return Unit.Value;
                });

            var build = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
            Assert.Equal(TransactionOutcome.BudgetExhausted, build.Outcome);
            Assert.Null(build.NextRoot);
            var budgetEx = Assert.IsType<TransactionBudgetExceededException>(build.Fault);
            Assert.Equal("MaxDerivedWorkPerTransaction", budgetEx.BudgetKind);
        }
    }

    /// <summary>
    /// 验证超出 <c>MaxFactsPerTransaction</c> 返回 <see cref="TransactionOutcome.BudgetExhausted"/>，
    /// 并验证已提交 <see cref="CommittedFact"/> 的 Codec 载荷读取相互隔离。
    /// </summary>
    [Fact]
    public void Budget_MaxFactsPerTransactionExceeded_AndCommittedFactPayloadIsolation()
    {
        var limits = ThreeOwnerHarness.DefaultLimits with { MaxFactsPerTransaction = 2 };

        // 1. 超限返回 BudgetExhausted。
        {
            var h = new ThreeOwnerHarness();
            var session = h.CreateSession(limits: limits);
            session.ExecuteTopLevel(
                h.ParticipantA,
                ctx =>
                {
                    ctx.RecordFactInternal(1, "f1");
                    ctx.RecordFactInternal(1, "f2");
                    var ex = Assert.Throws<TransactionBudgetExceededException>(() => ctx.RecordFactInternal(1, "f3"));
                    Assert.Equal("MaxFactsPerTransaction", ex.BudgetKind);
                    Assert.Equal(2, ex.Limit);
                    return Unit.Value;
                });
            Assert.Equal(TransactionOutcome.BudgetExhausted, session.FinalizeRoot(CommitKind.WorkExecution, 0, 1).Outcome);
        }

        // 2. 合法数量提交后，Codec 事实载荷每次读取均为独立实例且类型不匹配干净拒绝。
        {
            var h = new ThreeOwnerHarness();
            var listIsolation = ValueSlotIsolation<List<string>>.CreateCodec(new JsonValueCodec<List<string>>());
            var original = new List<string> { "event-1" };
            var frozen = listIsolation.Freeze(original);
            original.Add("mutated-after-freeze");

            var session = h.CreateSession(limits: limits);
            session.ExecuteTopLevel(
                h.ParticipantA,
                ctx =>
                {
                    ctx.RecordFactInternal(2, frozen);
                    return Unit.Value;
                });

            var build = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
            Assert.Equal(TransactionOutcome.Committed, build.Outcome);
            Assert.NotNull(build.Record);
            var fact = Assert.Single(build.Record.Facts);

            var read1 = fact.ReadPayload<List<string>>();
            Assert.Equal(new[] { "event-1" }, read1);
            read1.Add("consumer-mutation");

            Assert.True(fact.TryReadPayload<List<string>>(out var read2));
            Assert.Equal(new[] { "event-1" }, read2);
            Assert.False(fact.TryReadPayload<int>(out _));
            Assert.Throws<InvalidOperationException>(() => fact.ReadPayload<int>());
        }
    }

    /// <summary>
    /// 验证 <c>MaxPendingWork</c> 同时计入活跃项与阻塞项（<c>TotalCount</c>），
    /// 无论由直接 <c>Defer</c> 还是由 R06 状态变化规则触及上限，均返回 <see cref="TransactionOutcome.BudgetExhausted"/>。
    /// </summary>
    [Fact]
    public void Budget_MaxPendingWorkIncludesBlockedItems_AndReturnsBudgetExhausted()
    {
        var limits = ThreeOwnerHarness.DefaultLimits with { MaxPendingWork = 3 };

        static CommitRoot BuildRootWithOneActiveAndOneBlocked(ThreeOwnerHarness h)
        {
            var activeId = new WorkId(h.Scope, 1);
            var blockedId = new WorkId(h.Scope, 2);
            var index = PendingWorkIndex.Empty
                .AddActive(new PendingWorkEntry(
                    activeId,
                    h.CmdTimer,
                    null,
                    new WorkOrderKey(new LogicalInstant(200), 0, 1),
                    null,
                    WorkIssuer.FromParticipant(h.ParticipantA),
                    ImmutableArray<StatePrecondition>.Empty,
                    CommandRejectionDisposition.BlockForRecovery,
                    false))
                .AddActive(new PendingWorkEntry(
                    blockedId,
                    h.CmdTimer,
                    null,
                    new WorkOrderKey(new LogicalInstant(200), 0, 2),
                    null,
                    WorkIssuer.FromParticipant(h.ParticipantA),
                    ImmutableArray<StatePrecondition>.Empty,
                    CommandRejectionDisposition.BlockForRecovery,
                    false))
                .MoveActiveToBlocked(blockedId, new WorkFailureInfo("Fault", "err", "blocked", null, Revision.Zero, h.InitialRoot.Now, 1));

            return new CommitRoot(h.Scope, h.InitialRoot.Now, Revision.Zero, 0, 0, 2, h.InitialRoot.State, index, ImmutableArray<CommittedFact>.Empty, null);
        }

        // 1. 直接 Defer 触及上限（1 active + 1 blocked + 1 defer = 3 满载，第 2 次 defer 超限）。
        {
            var h = new ThreeOwnerHarness(initialOrderSeq: 2, initialSerial: 2);
            var root = BuildRootWithOneActiveAndOneBlocked(h);
            var session = h.CreateSession(beforeRoot: root, limits: limits);
            session.ExecuteTopLevel(
                h.ParticipantA,
                ctx =>
                {
                    ctx.DeferInternal(h.CmdTimer, "fits", new LogicalInstant(300), default);
                    var ex = Assert.Throws<TransactionBudgetExceededException>(() =>
                        ctx.DeferInternal(h.CmdTimer, "overflow", new LogicalInstant(300), default));
                    Assert.Equal("MaxPendingWork", ex.BudgetKind);
                    Assert.Equal(3, ex.Limit);
                    return Unit.Value;
                });

            var build = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
            Assert.Equal(TransactionOutcome.BudgetExhausted, build.Outcome);
            Assert.Null(build.NextRoot);
        }

        // 2. R06 状态变化规则派生触及上限 -> 写入整体回滚为 BudgetExhausted。
        {
            var h = new ThreeOwnerHarness(initialOrderSeq: 2, initialSerial: 2);
            var root = BuildRootWithOneActiveAndOneBlocked(h);
            h.Dispatcher.StateChangeEvaluator = (_, _) =>
            [
                new DerivedWorkSpec(0, h.CmdTimer, "r1", CommandRejectionDisposition.BlockForRecovery, false),
                new DerivedWorkSpec(1, h.CmdTimer, "r2", CommandRejectionDisposition.BlockForRecovery, false),
            ];

            var session = h.CreateSession(beforeRoot: root, limits: limits);
            session.ExecuteTopLevel(
                h.ParticipantA,
                ctx =>
                {
                    ctx.Write(h.KeyA, 777);
                    return Unit.Value;
                });

            var build = session.FinalizeRoot(CommitKind.WorkExecution, 0, 1);
            Assert.Equal(TransactionOutcome.BudgetExhausted, build.Outcome);
            Assert.Null(build.NextRoot);
            var budgetEx = Assert.IsType<TransactionBudgetExceededException>(build.Fault);
            Assert.Equal("MaxPendingWork", budgetEx.BudgetKind);
            Assert.Equal(10, root.State.Read(h.KeyA));
        }
    }

    #endregion
}
