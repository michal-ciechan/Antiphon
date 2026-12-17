# CARD-2590 slice B repair after Review c5071fb7

The original task-2f29b055 plan covers CP-1 through CP-5. Review used CP-6 through CP-14. This repair covers the two Git contract classes directly affected by the three findings. V-2 requires one hardened root query per removal, with the outer index unable to authorize deletion of an inner checkout. R-1 requires refusal before mutation, retention of a staged file and its repository during preview and removal, and successful fixture teardown. V-1 and V-3 concern unchanged write and report paths.

## Performance budget

Each row uses a separate build and one combined filter. Allow three minutes for build and a minute for the tests as provisional Linux estimates. Record the two samples, slot waits, phase times and test durations in the checkpoint reports and TRX. Unobserved phases are unknown. No new timeout or shared service. Each destructive case needs a fresh, independently owned tree. Exercise both Git directory and Git file layouts.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-15 | S1 | `tests/Antiphon.Tests.Checkpoints.Contracts -> bin-c2590-repair-red/` | git-red | `/*/*/(CheckpointAdmissionGitContractTests*)\|(SafeDeleteTrackedPathDifferentialTests*)/*` | V-2 R-1 | nested repositories admitted, stale query count and spelling fixture teardown fail | 15 | 4 |
| CP-16 | S2 | `tests/Antiphon.Tests.Checkpoints.Contracts -> bin-c2590-repair-green/` | git-green | `/*/*/(CheckpointAdmissionGitContractTests*)\|(SafeDeleteTrackedPathDifferentialTests*)/*` | V-2 R-1 | all listed, 0 failed | 15 | 4 |
