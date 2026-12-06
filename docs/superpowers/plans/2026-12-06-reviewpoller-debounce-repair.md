# ReviewPoller debounce repair

Round 2 starts at `8724a76aad814be50690ca9526b15f4dfeefb477`. Review `edf8792e` found that an accepted 50-day debounce exceeds the .NET timer range. A wait failure leaves a pending entry that prevents future workers from starting.

The redesign starts at `d383ddc344f64263d8051c95ab374581b8cbee05`. Review `695402c7` found that a replacement with an 11-second debounce can leave the worker asleep until the previous seven-day slice ends. S1 adds that production-path witness. S2 keeps one worker per run, including while a claimed refresh is firing. Admission updates the pending request and signals the worker under the gate. The worker re-reads the deadline after either signal or timer expiry. A failed registration logs a warning and waits up to one real second before retrying, with admission able to interrupt the backoff. The change requires a server restart on activation.

The previous repair's V-1, V-2, V-3 and R-1 receipts remain historical evidence. Its original CP-1 targeted five failing cases and budgeted 11 minutes. The redesign's CP-1 targets the new failure against the unchanged production source.

S3 strengthens the dispatcher witness after the first S2 run. The rule now assigns the eight-day delay to all changed files because the resolver takes the shortest per-file delay. The test observes the seven-day and 11-second timer registrations before advancing fake time. CP-8 covers all 18 cases belonging to the polling API class.

## Verification design

| ID | Witness |
|---|---|
| V-1 | The real worker uses the injected clock and refreshes once at the deadline for 50 days, a stored 100-day duration, and legacy `int.MaxValue`. The initial and following timer slices stay within seven days. |
| V-2 | Timer registration failures log warnings and preserve the accepted request. Same-head reconciliation keeps its deadline. Replacements admitted during the first or a later failed registration keep their own deadline. A refresh failure releases the run for a later same-head retry. |
| V-3 | The real API accepts 60 days, rejects one second over with 422 and preserves the prior value. Legacy stored values remain readable. Both rule and path-rule settings are covered. |
| V-4 | Dispatcher and review API show an eight-day debounce replaced after one second by an 11-second debounce. The replacement starts exactly one new round at second 12, and advancing through the original seven-day slice leaves the round count fixed. |
| V-5 | Earlier and later replacements wake the same worker and cancel its old timer. A new admission during firing waits for that worker even if the first refresh fails. Dispose and StopAsync cancel the wait, clear ownership and prevent stale refreshes. |
| R-1 | The hosted-pump census rejects unsafe owning-token exits and accounts for every fingerprinted allowance. |
| R-2 | The named fixture, lane and plan-selection guards pass. The plan-selection class includes the C2082 namespace witness. |
| R-3 | The backend contract snapshots remain valid. |

The direct classes use a fake clock and shared PostgreSQL web fixtures. The guards cover the owning cancellation token, fixture cleanup, lane categories and checkpoint class selection. The contract snapshots exercise the shared application fixture. The closed rows budget 30 minutes for four builds and their tests, with slot waits recorded separately. The full Unit lane runs in nightly and rc. The worker and its shutdown path are portable. The brief supplies no positive-control IDs.

Use standalone checkpoint rows with fresh isolated build outputs in each slice. Reuse only the same slice's verified output for CP-4, CP-5, CP-6 and CP-8. For CP-6, set `platformOptions__resultDirectory` to an absolute path in the task's ignored evidence root for the nested test discovery. CP-6's first run passed six tests but the nested discovery created an unsealed TestResults directory in the compiled output, so the checkpoint rejected its provenance. On Linux, set `Review__Auth__KeyRingPath` to an owner-only test scratch folder for the web fixture. The existing authenticated-cookie case needs a key ring and the default Linux configuration has no platform-protected key.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-f1146f83-red2/` | shorter-deadline-witness | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/Shorter_debounce_replaces_an_armed_week_slice_and_refreshes_once` | V-4 | one failure because the second round is missing at fake second 12 | 1 | 11 |
| CP-2 | S3 | `tests/Antiphon.Tests -> bin-f1146f83-green2/` | direct-classes | `/*/Antiphon.Tests.Review/(ReviewPollerDebounceTests*)\|(ReviewTriggerPolicyApiTests*)/*` | V-1, V-2, V-3, V-5 | both classes, 0 failed or skipped | 22 | 7 |
| CP-3 | S3 | `tests/Antiphon.Tests.Invariants -> bin-f1146f83-invariants2/` | hosted-pump-census | `/*/Antiphon.Tests.Invariants/HostedPumpCancellationGuardTests/*` | R-1 | all 10 cases pass and all 10 allowances are consumed | 10 | 2 |
| CP-4 | S3 | CP-3 | fixture-cleanup | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | R-2 | class passes | 1 | 1 |
| CP-5 | S3 | CP-2 | test-lane-categories | `/*/Antiphon.Tests.Invariants/TestLaneCategoryGuardTests/*` | R-2 | class passes | 2 | 1 |
| CP-6 | S3 | CP-2 | plan-class-selection | `/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/*` | R-2 | class and C2082 method pass | 6 | 1 |
| CP-7 | S3 | `tests/Antiphon.E2E -> bin-f1146f83-contracts2/` | contract-snapshots | `/*/Antiphon.E2E/ContractSnapshotTests/*` | R-3 | all 6 cases, 0 failed or skipped | 6 | 4 |
| CP-8 | S3 | CP-2 | polling-api-triggers | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/*` | V-4, longer replacement through the dispatcher | all 18 cases including the shorter-deadline witness pass | 18 | 3 |
