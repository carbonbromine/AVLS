# Layer 1 — staged architecture decisions (L1.1)

Status: provisional, subject to the guide and independent architectural review.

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
