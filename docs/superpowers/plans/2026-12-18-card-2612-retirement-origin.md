# CARD-2612 retirement origin controls

Each final control request needs one current advertisement per distinct approved URL. The desktop times for attempts 4 and 5 were 8,061 and 8,058 ms in total. In both, the second lookup exhausted the remainder of the 8,000 ms window.

## Implementation

- S1 adds `tests/Antiphon.Tests/Scripts/RetirementOriginControlTests.cs`. Run CP-1 before the repair with `--clean-on-red`.
- S2 scopes parsed advertisements to one control nonce in `C1609Coordinator.cs`. Key by exact URL. In `C1609HostProof.cs`, retain each repository's approval, binding, bundle hash, expected refs and comparison. The existing moved-head graph verification still needs its independent post-fetch check because a publisher can change a ref during the fetch. Leave the standalone live check, renewal, budgets and host fences intact.
- Run both rows at S2. CP-2 is the stage's required `nightly-live-lane` glob match for `scripts/lib/Antiphon.Nightly/**`. No whole lane. Estimates are provisional for one cold Windows build and one reuse. Record slot wait, wall time and TRX durations separately. The direct class uses temporary files and the in-process bridge fixture. One case expires the real minimum three-second window.

## Verification design

| ID | Test in RetirementOriginControlTests | Observable outcome |
|---|---|---|
| V-1 | `Shared_origin_is_queried_once_even_with_another_origin_between_repositories` | Two exact URLs differing in case, three proofs, two Git queries and one Ready control response. |
| V-2 | `Next_control_reads_again_and_refuses_a_ref_withdrawn_only_from_the_second_proof` | A fresh read for the next control detects a deletion required only by repo 2. Only the first control receives a response. |
| R-1 | `Reuse_still_checks_the_second_repository` | Wrong repo and wrong bundle variants each refuse with the matching proof step and no response. |
| R-2 | `Proof_stale_late_live_read_cannot_answer_ready` | A late successful Git result still exits 2 at the control deadline and sends no response. Check the unchanged host path from missing response to `RecycleGitAuditUnknown reason=proof-stale`. |
| R-3 | CP-2 | Live lane runner and nightly core goldens stay green. |

The orchestrator owns live preview and token apply after landing. Mutation owns positive control discovery. This repair assigns no mutants.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2612/` | retirement-origins | `/*/*/RetirementOriginControlTests/*` | V-1, V-2, R-1, R-2 | all listed, 0 failed | 5 | 6 |
| CP-2 | S1 | CP-1 | nightly-glob | `/*/*/(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-3 | all listed, 0 failed | 37 | 1 |
