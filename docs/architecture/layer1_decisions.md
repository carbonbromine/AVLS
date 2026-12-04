# Layer 1 — architecture decisions (integrated implementation)

Status: D01–D05 preserve the L1.1 historical decisions; D06–D10 describe the subsequent implementation. Provisional, subject to the guide and independent architectural review.

## D01 — Frozen typed state values
Choose a typed state definition with explicit lossless codec and runtime-owned copied bytes. Use immutable dictionaries for root cells; do not expose reference-valued state directly or assume readonly record implies deep immutability. JSON is explicit opt-in; custom trusted encode/decode can use other formats. Encoding/decoding purity and deep isolation of decoded objects remain a trusted contract, not a malicious-code sandbox. Costs: encoding and allocation at every write/read, to be measured. A validated immutable fast path can be investigated later without changing semantics.

## D02 — Runtime-scoped capabilities
Use reference identity for runtime, owners and definitions, with a stable registration ordinal for owners. Namespace is a label, not an authority. Reject unknown, null and foreign handles. The L1.1 frame uses Owner directly as a trusted internal spike; separate participant identity, multi-owner ownership and operation registration are required before exposing extension APIs.

## D03 — One-level candidate drafts
Use persistent immutable cell maps to share the parent baseline; candidate writes produce new maps. Only successful candidates merge. A caught permission or unexpected exception poisons the session; normal candidate rejection does not poison the parent. Initial and final constraints are rechecked. Rejected alternatives must eventually discard the complete commit delta, not only state. Scheduling and message parts are not yet implemented.

## D04 — Publication
Use a synchronous monitor gate for the sole writer and volatile root replacement for concurrent readers. Do not publish per-owner state separately. This is not a preemptive executor. Arbitrary trusted callbacks must remain short, synchronous, and avoid waiting for same-runtime work. The next stage must add admission/work/facts and later logical time to the same root.

## D05 — Reproducible development
CI initially selected .NET 11 despite installing .NET 9; global.json selects the latest stable .NET 9 feature band. Two preexisting L0 test calls to array Reverse failed under the initial SDK; explicit Enumerable.Reverse keeps the assertions intact. L0 sources are unchanged and CI checks their stability against the original baseline.

## Evidence
SP01/SP02/SP04 test-first commit: 5b40113 (CI #6 failed compilation because contracts were absent; not a behavioral failure). First implementation 8d319b9: CI #7, 189 passing. Extended counterexamples and explicit codec / initial constraint checks: 028469e, CI #8, 196 passing. See execution report. Full F01–F16 acceptance, memory/performance observation, replay and reference scenario remain open.

## D06 — Separate participant identity and registered routing
The L1.1 Owner-as-frame prototype is superseded by runtime-issued Participant identities, multiple Owners per Participant, explicit Allow grants and registered typed operations with External/Participant/Deferred flags. Retain direct delegate invocation only as internal spike support. This avoids authorization by namespace or caller-supplied owner. Grants currently target participants rather than individual operations; route flags and trusted configuration limit exposure. Future finer-grained grants need a real counterexample before adding complexity. Queries use isolated JSON request/result and fixed read views.

## D07 — One root for work, time, state and facts
Extend D03/D04 to a CommitRoot containing the pending map, checked sequence, microstep, latest facts and latest terminal settlement. Admission is itself a root publication; consumption, state writes, new work and cancellations publish together on success. A rejected candidate discards the full draft including sequence allocation. Default fault preserves work and blocks time; explicit retry or authorized settlement is required. Normal terminal rejection is opt-in, local-version conflicts settle separately. No second scheduler/dispatcher or automatic retry. Retention is bounded by configured work/fact/receipt limits and caller-held snapshots; persistent history and external delivery are not implemented. WorkId is a coordinate, not a capability; issuer checks enforce cancellation. Codecs and trusted callback side effects remain a contract rather than a security sandbox.

## D08 — Boundary planner and half-open evolution
Use ordered (instant, microstep, sequence), not dictionary or thread order. Pure boundary selection takes the minimum of target, due work, fixed-origin grid and valid predicted instant. Preserve coincident reasons, use Int128 for grid arithmetic, validate checked durations. Evolution and mandatory coordination share one boundary transaction; ordinary due work executes afterwards. Caller cutoff carries a distinct reason: callbacks must not make extra decisions merely because a driver splits time. No automatic adaptive integration; a model that cannot predict boundaries must declare a suitable grid. SP03 and device trajectory in CI #22 demonstrate the ordering and integer segmented behavior, not universal numerical equivalence.

## D09 — Bounded synchronous driver and replay
One monitor gate, bounded ingress, explicit AdvanceTo batches, safe-boundary cancellation. Avoid background threads and async transaction lifetimes. Same-instant budgets reset on an explicit new drive, never through internal auto-continuation. Concurrent admissions record actual serialized order; replay must use that order. Local version preconditions allow unrelated owner changes while preventing stale results; no generic external execution or cross-process exactly-once. A long callback cannot be safely preempted; callers must honor the synchronous trusted contract. Last block/recovery diagnostics are separate from the domain root. Pending selection currently sorts the map each time; optimize only with evidence while preserving ordering.

## D10 — Extension and measured cost
CI #22 at 7417251c3ba4566f19320f57ff1352409817138e ran the sample and all 220 tests using .NET 9.0.321. Baseline T=24: temperature 38, output 45, Cooling, allocation 20, capacity 100. Optional Wear changes the trajectory using public registration, prediction, evolution, constraints and participant invocation; extension commit changes sample/test files only. Extended T=24: temperature 38, output 42, Processing, allocation 80, capacity 100, two maintenance actions. The 10,000-work loop finished in 107 ms with peak pending=1 and final pending=0; 43,111,248 allocated bytes for the run, 672,040 allocated bytes for 1,000 nested reads. These are one runner's observed values, not throughput guarantees. No production L2 or life-specific logic introduced.

Remaining engineering concerns: verify full F01–F16 against actual test assertions, assess codec cost with broader workloads, richer deterministic trace export, fine-grained access policy if a real use case requires it, and independent architect review. The original architecture baseline/L0 guide/handoff are not available in the repository evidence; preserve that limitation rather than reconstructing history.
