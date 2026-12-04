# Layer 1 Execution Report — integrated implementation / review candidate

## Historical L1.1 checkpoint

The following historical stage evidence is retained verbatim except for this section label. Current integrated evidence and acceptance assessment follow below.

### Baseline & workspace
- Remote L0 baseline: kernel-redesign/layer0 at ec68cdc71b9e8bde583e106a5e995133041b5613.
- Development branch: kernel-redesign/layer1. Current verified source checkpoint: 028469e84910493075d4f223aea084c068a7cb6e.
- SDK: .NET 9.0.321 on GitHub-hosted Linux, Release, nullable / warnings-as-errors / XML docs unchanged. No local checkout; local sandbox DNS/SDK unavailable. Actual checkout, build, inventory and diff checks run in GitHub Actions.
- Original branch's recursive tree checked (not truncated): no legacy/Life Core source or project. CI verifies no L0 production primitive changes against the L0 baseline.
- L0-F01–F04: 289ccbb scoped composition tests to L0, removing assembly-wide exact type/BCL/file assertions; reference and token checks remain supplementary, not proof of complete dependency closure or immutable graphs.
- L0-F06: b135763 corrected Primitives README and link. CI #1 found preexisting compilation failures in two L0 tests; 8300bc0, b74626b explicitly use Enumerable.Reverse, retain assertions. L0-F07 CI #4: 185 passing, zero warnings/errors, all workflow steps successful.
- L0-F05: supplied L1 guide text archived in dd9851e. Original architecture baseline, L0 guide and historical handoff not found in accessible Project/Library search or repository tree; not reconstructed. Five-module architecture supplement recorded in stage spec; original documents remain missing.

## Architecture & implementation
| Module | Files | Current contracts | Dependencies |
|---|---|---|---|
| State | State/OwnedState.cs | Internal typed definitions, frozen cells, runtime-scoped Owner, Snapshot | L0/BCL |
| Transactions | Transactions/TransactionSession.cs | Internal Before/Current, checked writes, one-level candidates, ordered constraints, restricted frames | State/L0/BCL |
| Runtime | Runtime/RuntimeCore.cs | Internal single writer, static config, atomic root publication | Transactions/State/L0/BCL |
| Messaging | Not implemented | — | — |
| Scheduling | Not implemented | — | — |

## Verification
| Checkpoint | CI | Actual result |
|---|---|---|
| aed0879 | [#1](https://github.com/carbonbromine/AVLS/actions/runs/47366632251) | Restore success; build failed CS0023 in two preexisting tests; test NOT RUN |
| b74626b | [#3](https://github.com/carbonbromine/AVLS/actions/runs/47366825224) | Build 0 warnings/errors, 185 passing, full workflow success; SDK selected 11.0.100 despite net9.0 target |
| 893a85f | [#4](https://github.com/carbonbromine/AVLS/actions/runs/47367108130) | .NET 9.0.321, build 0 warnings/errors, 185 passing, full workflow success |
| 5b40113 | [#6](https://github.com/carbonbromine/AVLS/actions/runs/47367325377) | Expected test-first compilation failure CS0234, missing production namespaces; behavior NOT RUN |
| 8d319b9 | [#7](https://github.com/carbonbromine/AVLS/actions/runs/47367550144) | Build 0 warnings/errors, 189 passing, compile inventory/diff/primitive stability steps successful |
| 028469e | [#8](https://github.com/carbonbromine/AVLS/actions/runs/47367956291) | .NET 9.0.321; all steps completed success (restore, build, test, msbuild inventory, git diff/check, L0 source stability); 196 passing, zero build warnings/errors |

Test class: Avls.Kernel.Tests.Transactions.StateTransactionSpikeTests.
| Fxx | Stage evidence | Scope |
|---|---|---|
| F01 | JointCommitAndScopedIdentity, CaughtPermissionViolationPoisonsDraft, ForeignAndDuplicateHandlesAreRejected PASS | State/Owner spike; separate participant identities and registered operations pending |
| F02 | MutableAggregateIsIsolated, ConcurrentReaderSeesOnlyCommittedRoot PASS | Nested state and concurrent snapshots; payload/facts pending |
| F03 | CandidateRollbackAndConstraint, FaultedCandidateCannotBeIgnored PASS | State only; schedule/sequence/facts not yet tested |
| F04 | CandidateRollbackAndConstraint, FinalConstraintsRecheckCandidateAndInitialState PASS | Initial/final constraints and state rollback; integrated root effects pending |
| F05 | SuspendedAndEscapedFramesAreRejected, UnauthorizedAndRecursiveInvocationsFault PASS | Internal frames; production message route pending |
| F06 | NOT RUN | Messaging |
| F07 | UnauthorizedAndRecursiveInvocationsFault PASS (synchronous depth only) | Same-instant budget NOT RUN |
| F08–F09 | NOT RUN | Scheduling |
| F10 | RevisionsAreCheckedAndNoOpDoesNotPublish PASS (state revision, no-op, max overflow) | Same-time admission/consumption pending |
| F11–F14 | NOT RUN | Time segmentation/replay/late results/extension |
| F15 | L0 regression and primitive stability PASS | Empty full runtime and domain scenario NOT RUN |
| F16 | NOT RUN | Work lifecycle |

This is not full F01–F16 acceptance. No scenario trace, memory/performance measurement, completed L1 public API, or independent review yet. Test-first red checkpoint was a compilation failure, not a behavioral red test. The only tested root effects are state changes. Constraints/codecs are trusted synchronous code; arbitrary callback termination is not guaranteed. Direct Owner/delegate calls are internal spike affordances and must be replaced by bound operation routing before public API. Next: L1.2 messaging and shared pending-work/fact root, then L1.3–L1.5. Final PR not created until actual completion.

---

## Integrated implementation and final counterexample review

### Source checkpoint and engineering scope

- Latest verified code checkpoint: 3f9a5c01eb030c9a956f18bdd620f31502b727b9, CI [#30](https://github.com/carbonbromine/AVLS/actions/runs/47376709613).
- Same L0 baseline ec68cdc71b9e8bde583e106a5e995133041b5613, no changes to primitive production sources. All verification runs are actual GitHub-hosted Linux checkouts; the conversational sandbox is not a local .NET/Git development environment.
- All five L1 production responsibilities are present in Avls.Kernel: State/OwnedState.cs, Transactions/{CommitData,TransactionSession}.cs, Messaging/MessageRouter.cs, Scheduling/BoundaryPlanner.cs, Runtime/RuntimeCore.cs. No L2/L3 or Life Core implementation. The independently runnable DeviceDemo references the public kernel API; Wear changes only sample/test files.
- Current public contracts, dependency directions, authorization, time ordering, failure/budget/retention behavior and usage are described in [Layer 1 spec](../architecture/layer1_spec.md); decisions D06–D10 supersede the incomplete L1.1 prototype decisions.
- Original architecture baseline, L0 development guide and handoff originals remain unavailable; not fabricated. Supplied L1 guide archived. This is a review candidate, not independent chief-architect acceptance.

### Actual CI verification

| Source checkpoint | Evidence | Tests | Build warnings/errors | Workflow |
|---|---|---:|---|---|
| 7417251c3ba4566f19320f57ff1352409817138e | [#22](https://github.com/carbonbromine/AVLS/actions/runs/47372422072) | 220/220 | 0/0 | success |
| 5fc3f3756116b48eba389865352d88bbb0c52432 | [#23](https://github.com/carbonbromine/AVLS/actions/runs/47375757877) | 225/225 | 0/0 | success |
| 15dde5e698a9691bad26a1bcb9bc95242a513f95 | [#26](https://github.com/carbonbromine/AVLS/actions/runs/47376186542) | 228/228 | 0/0 | success |
| ed5dd3bbe5185bd21a369c8c94a9974c9ee1036a | [#28](https://github.com/carbonbromine/AVLS/actions/runs/47376318842) | 230/230 | 0/0 | success |
| 3f9a5c01eb030c9a956f18bdd620f31502b727b9 | [#30](https://github.com/carbonbromine/AVLS/actions/runs/47376709613) | 231/231 | 0/0 | success |

CI #30 completed all named steps successfully: environment and Git baseline inventory, dotnet restore, Release build -warnaserror, test with console/TRX logger, independent sample execution, msbuild Compile/ProjectReference/PackageReference inventory, git diff checks and L0 primitive stability, test artifact upload. Build/test/sample commands ran successfully (exit 0 as represented by CI step success). No failed or skipped tests reported. CI logs and TRX are the evidence, not this prose. .NET SDK 9.0.321. Final documentation-only commits may have distinct SHAs and separate CI runs; use the PR/head workflow for final exact-SHA verification.

### Acceptance matrix — tested scenarios and remaining coverage limits

Classes abbreviated ST=StateTransactionSpikeTests, M=MessagingSpikeTests, S=SchedulingSpikeTests, R=RuntimeLifecycleTests, D=DeviceScenarioTests, C=FinalCounterexampleTests. All listed test methods run at the #30 checkpoint. PASS means the listed assertions passed, not formal proof of every possible scenario. PARTIAL denotes a guide subcase not independently exercised or evidenced.

| ID | Evidence / actual test | Result and scope |
|---|---|---|
| F01 | ST.JointCommitAndScopedIdentity, CaughtPermissionViolationPoisonsDraft, ForeignAndDuplicateHandlesAreRejected; M.JointCommandCommitsStateFactsAndDeferredWorkTogether; C.JointConstraintCandidateAndCancellationAreAtomic | PASS for joint changes, same names, cross-runtime/null state handles and permission poisoning; registered participant routing separately exercised |
| F02 | ST.MutableAggregateIsIsolated, ConcurrentReaderSeesOnlyCommittedRoot; M.JointCommandCommitsStateFactsAndDeferredWorkTogether; C.FactsAreDetachedAcrossCommitAndRead | PASS for nested state, historical snapshots, concurrent publication, input/deferred payload and facts; trusted custom codec purity is a contract, not universally verified |
| F03 | ST.CandidateRollbackAndConstraint, FaultedCandidateCannotBeIgnored; M.CandidateDiscardsEntireDelta; C.JointConstraintCandidateAndCancellationAreAtomic | PASS for joint state, schedule/cancel, fact/sequence rollback, alternate candidate and parent fault |
| F04 | ST.FinalConstraintsRecheckCandidateAndInitialState; C.FinalConstraintRejectionDoesNotAdvanceTime, JointConstraintCandidateAndCancellationAreAtomic | PASS for initial/final/candidate constraints and whole time root rollback; read-only constraint view enforced by scoped API |
| F05 | ST.SuspendedAndEscapedFramesAreRejected, UnauthorizedAndRecursiveInvocationsFault; M.JointCommandCommitsStateFactsAndDeferredWorkTogether, QueriesDistinguishBeforeCurrentAndCommitted, ExternalQueryCannotReenterWriter; C.CaughtWriterReentryCannotPublish | PASS for scoped calls, Before/Current, read-only queries, unauthorized, expired frames, depth and caught writer reentry |
| F06 | M.JointCommandCommitsStateFactsAndDeferredWorkTogether, FaultLeavesNecessaryWorkPending; C.FactsAreDetachedAcrossCommitAndRead | PASS for work/state/fact atomicity, payload isolation and exactly-once successful internal consumption within process |
| F07 | ST.UnauthorizedAndRecursiveInvocationsFault; R.SameInstantBudgetRequiresExplicitContinuation | PASS for bounded synchronous and same-time feedback; explicit next drive renews budget |
| F08 | S.PredictionAndBoundaryCoordinationPrecedeOrdinaryWork; C.JointConstraintCandidateAndCancellationAreAtomic; D.BaselineAutonomousTrajectory | PASS for coincident prediction/input/timer, phase order, microsteps and successful timer cancellation |
| F09 | S.PredictionAndBoundaryCoordinationPrecedeOrdinaryWork, InvalidPredictionDoesNotAdvance, EvolutionFaultRollsBackWholeBoundary; C.FinalConstraintRejectionDoesNotAdvanceTime | PASS for boundary atomicity, invalid prediction and failed evolution/constraint without time movement |
| F10 | ST.RevisionsAreCheckedAndNoOpDoesNotPublish; M.QueriesDistinguishBeforeCurrentAndCommitted; R.CancellationAndClosePreserveCommittedHistory | PASS for explicit writes, query/no-op and checked revision, distinct same-time root transitions |
| F11 | S.SegmentedAdvancePreservesIntegerModelAndGridDecisions; D.SegmentedTrajectoryPreservesDomainResults | PASS for tested integer models, anchored grid and distinct revision counts; no general nonlinear equivalence claim |
| F12 | D.ReplayIsCultureIndependentForSameDrive; C.ConcurrentAdmissionsReplayRecordedOrder | PASS for normalized replay, actual concurrent acceptance order and changed order |
| F13 | R.LocalPreconditionsAcceptUnrelatedChangesAndRejectStaleResults; C.DiagnosticGenerationRejectsLateAndDuplicateResults | PASS for unrelated changes, expired generation, repeated result and local preconditions; domain owns result deduplication |
| F14 | D.WearModuleChangesTrajectoryThroughPublicExtensions; extension commit 7417251 | PASS for independently added domain module, no production kernel change in extension commit |
| F15 | C.EmptyRuntimeIsIndependent; D.BaselineAutonomousTrajectory; L0 regression and CI compile inventory | PASS for empty/full runtime, independent instances, rejected unknown route and close; original legacy absence verified in earlier tree review |
| F16 | R.TerminalRejectionAndExplicitFaultSettlement, RetryRetainsWorkIdentityAndConsumesExactlyOnce, CancellationAndClosePreserveCommittedHistory, BoundedIngressReturnsBackpressureBeforeAcceptance, PendingCapacityFaultRetainsOriginalWork, SameInstantBudgetRequiresExplicitContinuation; C.BoundaryBudgetPreservesActualProgress, SchedulingOffsetOverflowRetainsAcceptedInput; C.NecessaryTimerFailureBlocksTimeAndPreservesWork | PASS for listed lifecycle cases, including isolated necessary internal timer rejection, fault, blocked time and explicit settlement/retry |

Extra engineering evidence: C.SequenceOverflowRollsBackDraft and C.SchedulingOffsetOverflowRetainsAcceptedInput verify checked overflow without partial effects; S.InvalidTimeSpanIsRejectedBeforeAnyCommit and ST.RevisionsAreCheckedAndNoOpDoesNotPublish cover signed span/revision extremes. Deterministic Barrier/TaskCompletionSource tests cover concurrent acceptance and readers; no reliance on sleeps. Some full cross-product combinations of invalid operation types, cancellation permissions and stale constraints are not independently exhaustive. Direct test-only transaction entry and internal overflow fixture are not public APIs.

### Scenario traces (CI #28 actual sample stdout)

Baseline T=24: temperature=38, output=45, mode=Cooling, allocation=20, capacity=100, revision=11. Decision times 10 Cooling, 15 Idle, 18 Processing, 23 Cooling. The driver only admits supply inputs and advances; reference model owns coordination. D.SegmentedTrajectoryPreservesDomainResults validates a different target partition, and replay uses en-US/tr-TR cultures with identical normalized trace.

Wear T=24: temperature=38, output=42, mode=Processing, allocation=80, capacity=100, maintenance=2, revision=15. Decisions: 6 Idle, 8 Processing, 12 Cooling, 17 Idle, 18 Processing, 20 Idle, 22 Processing. Extension commit changes Program.cs, WearExtension.cs and DeviceScenarioTests.cs, no production source.

Long-run: work=10000, count=10000, peak pending=1, final pending=0, batches=79, elapsed_ms=54, allocated_bytes=43111248; 1000 nested reads allocated 672040 bytes, elapsed stopwatch ticks=972383. One runner/one simple workload, no general performance claim. The 10,000-work alternative satisfies the guide's long-run minimum; seven-day logical duration was not separately benchmarked.

### Self-review / limitations

- All six L1 source files inspected; single root publication, separate participant authorization, copied frozen values, immutable candidate delta, ordered scheduling, explicit bounded driver. No concrete separate scheduler/message writer. Source inventory and L0 diff gate passed.
- Codec losslessness/purity, deterministic callback behavior and correct interpretation of boundary reasons are trusted module contracts. Runtime cannot preempt arbitrary synchronous plugin code or sandbox malicious same-process code. No persistence, external delivery or generic execution, no automatic adaptive numerical solver, no L2/L3 or Life Core.
- Pending work selection sorts the current map each time; long-run peak=1 is not a large-queue scalability test. Trace receipts and latest-root facts are not a permanent event log. Fine-grained access grants are per participant with route flags; further restrictions require real counterexamples.
- L0-F05 source-original availability limitation remains. Phase red evidence from early implementation was a compile-red checkpoint, not proof that every later test was observed failing before implementation. The later audit tests are regression counterexamples. F16 timer-specific isolated test passed in CI #30; no claim of unqualified full independent acceptance.

### Handoff

Review the latest source SHA and its CI from the PR. The primary implementation is present and integrated sample runs. Source-original availability and independent chief-architect review are open; do not merge or freeze L1 solely because this report exists. No implementation of L2 or attention plugin in this phase.
