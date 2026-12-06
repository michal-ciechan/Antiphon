# ReviewPoller debounce repair

Round 2 starts at `8724a76aad814be50690ca9526b15f4dfeefb477`. Review `edf8792e` found that an accepted 50-day debounce exceeds the .NET timer range. A wait failure leaves a pending entry that prevents future workers from starting.

The redesign starts at `d383ddc344f64263d8051c95ab374581b8cbee05`. Review `695402c7` found that a replacement with an 11-second debounce can leave the worker asleep until the previous seven-day slice ends. S1 adds that production-path witness. S2 changes worker ownership and wakeup while retaining the 60-day API write ceiling and legacy stored durations. The change requires a server restart on activation.

The previous repair's V-1, V-2, V-3 and R-1 receipts remain historical evidence. Its original CP-1 targeted five failing cases and budgeted 11 minutes. The redesign's CP-1 targets the new failure against the unchanged production source.

## Verification design

| ID | Witness |
|---|---|
| V-1 | The real worker uses the injected clock and refreshes once after an accepted 50-day delay and after a legacy `int.MaxValue` delay. Each timer stays within seven days. |
| V-2 | An injected timer registration failure prevents the first refresh. A later same-head reconciliation can queue a new worker and refresh once. |
| V-3 | The real API accepts 60 days, rejects one second over with 422 and preserves the prior value. Legacy stored values remain readable. Both rule and path-rule settings are covered. |
| V-4 | Dispatcher and review API show an eight-day debounce replaced after one second by an 11-second debounce. The replacement starts exactly one new round at second 12, and advancing through the original seven-day slice leaves the round count fixed. |
| R-1 | The hosted-pump census rejects unsafe owning-token exits and accounts for every fingerprinted allowance. |
| R-2 | The named fixture, lane and plan-selection guards pass. The plan-selection class includes the C2082 namespace witness. |
| R-3 | The `contracts` impact row selects the backend contract snapshot class. Existing response snapshots remain valid. |

The direct classes use a fake clock and the shared PostgreSQL web fixture, respectively. The remaining rows cover the named source and discovery guards and the impacted HTTP contract class. Estimated cost is 27 minutes over two committed slices, including four builds. The full Unit lane runs in nightly and rc. No operating-system branch or startup path changes. The brief supplies no positive-control IDs.

On Linux, set `Review__Auth__KeyRingPath` to an owner-only test scratch folder for CP-2. The existing authenticated-cookie case needs a key ring and the default Linux configuration has no platform-protected key.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-f1146f83-red2/` | shorter-deadline-witness | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/Shorter_debounce_replaces_an_armed_week_slice_and_refreshes_once` | V-4 | one failure because the second round is missing at fake second 12 | 1 | 11 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-652816f2-green/` | direct-classes | `/*/Antiphon.Tests.Review/(ReviewPollerDebounceTests*)\|(ReviewTriggerPolicyApiTests*)/*` | V-1, V-2, V-3 | both classes, 0 failed or skipped | 11 | 7 |
| CP-3 | S2 | `tests/Antiphon.Tests.Invariants -> bin-652816f2-invariants/` | hosted-pump-census | `/*/Antiphon.Tests.Invariants/HostedPumpCancellationGuardTests/*` | R-1 | all 10 cases, 0 failed or skipped | 10 | 2 |
| CP-4 | S2 | CP-3 | fixture-cleanup | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | R-2 | class passes | 1 | 1 |
| CP-5 | S2 | CP-2 | test-lane-categories | `/*/Antiphon.Tests.Invariants/TestLaneCategoryGuardTests/*` | R-2 | class passes | 2 | 1 |
| CP-6 | S2 | CP-2 | plan-class-selection | `/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/*` | R-2 | class and C2082 method pass | 6 | 1 |
| CP-7 | S2 | `tests/Antiphon.E2E -> bin-652816f2-contracts/` | contract-snapshots | `/*/Antiphon.E2E/ContractSnapshotTests/*` | R-3 | all 6 cases, 0 failed or skipped | 6 | 4 |
