# Layer 1 Execution Report — L1.1 staged / INCOMPLETE

## Baseline & workspace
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
