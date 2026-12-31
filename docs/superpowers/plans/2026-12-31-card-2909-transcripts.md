# CARD-2909 phone-home transcript transport

Base `ce1ac46fe6e6f72f88f1769260cfb260e3715445`. The Code brief and card supply the design.
The hub publishes UTF-8 once. Negotiate a transcript array with a WebSocket subprotocol
and offer per-message deflate without context takeover. Admit consecutive ready records
only, up to 32 KiB per bundle, 64 records and 10 ms of gathering. Send an oversized
individual record under the existing message limit. Keep the window and recovery per record.

- V-1 measures 1,024 fixed synthetic prompts through the hub, sender and in-memory WebSocket.
  Compare wire bytes, messages, managed sender allocations and ready-to-drained delay before and after.
  Decode the actual output, including escaped text. A legacy connection retains individual frames.
- V-2 exercises Kestrel negotiation, compression, ordered leases and exact credit.
- R-1 covers a partial credit window, interleaving, cancellation, durable prompt catch-up,
  replay and queue bounds. Keep existing scheduler and receipt decisions.
- R-2 covers repository and policy guards, the derived index, one solution build with analyzers,
  evidence-diff and merge-tree. Resolve matching table globs at the final commit.

New cases use no child processes. They use the existing scripted runner, a loopback handshake
and prefilled memory streams. The measurement excludes fixture setup and receiver decoding.
CP-1 selects only the new cases before the fix. CP-2 repeats those cases with their class.
The remaining Final rows share builds by project. Run serially. The three controls are pending
separate SourceLanding Mutation. PC-1 disables grouping in C2909_ready_burst_wire_cost_order_and_rollout.
PC-2 disables deflate acceptance in C2909_negotiated_compressed_bundle_returns_credit_for_each_prompt.
PC-3 removes per-row credit for additional records in C2909_window_splits_ready_rows_before_a_barrier.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | Red | tests/Antiphon.Server.PhoneHome.Tests | red | `/*/*/PhoneHomeBackpressureTests/C2909_*` | V-1, V-2, R-1 | Missing negotiation and bundles | 4 | 5 |
| CP-2 | Final | tests/Antiphon.Server.PhoneHome.Tests | wire | `/*/*/PhoneHomeBackpressureTests/*` | V-1, V-2, R-1 | All cases green | 3 | 5 |
| CP-3 | Final | tests/Antiphon.Server.PhoneHome.Tests | server-invariants | `/*/*.Invariants/*/*` | R-2 | All green | 1 | 1 |
| CP-4 | Final | tests/Antiphon.SessionRunner.Tests | runner | `/*/*/(SessionRunnerEventHubTests*)\|(PhoneHomeConnectionServiceTests*)\|(Card1619RunnerExitTests*)/*` | R-1 | Three classes green | 5 | 3 |
| CP-5 | Final | tests/Antiphon.SessionRunner.Tests | runner-invariants | `/*/*.Invariants/*/*` | R-2 | All green | 2 | 1 |
| CP-6 | Final | tests/Antiphon.Tests | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-2 | All nine classes | 9 | 6 |
| CP-7 | Final | tests/Antiphon.Tests.Invariants | repository | `/*/*.Invariants/*/*` | R-2 | All green | 1 | 4 |
| CP-8 | Final | tests/Antiphon.Tests.Scripts | derived | `/*/*/DerivedImpactIndexTests/*` | R-2 | All green | 1 | 5 |
| CP-9 | Final | tests/Antiphon.E2E | contracts | `/*/*/ContractSnapshotTests/*` | R-2 | Endpoint contracts | 5 | 10 |
