# ReviewPoller debounce repair

Round 2 starts at `8724a76aad814be50690ca9526b15f4dfeefb477`. Review `edf8792e` found that an accepted 50-day debounce exceeds the .NET timer range. A wait failure leaves a pending entry that prevents future workers from starting.

The redesign starts at `d383ddc344f64263d8051c95ab374581b8cbee05`. Review `695402c7` found that a replacement with an 11-second debounce can leave the worker asleep until the previous seven-day slice ends. S1 adds that production-path witness. S2 keeps one worker per run, including while a claimed refresh is firing. Admission updates the pending request and signals the worker under the gate. The worker re-reads the deadline after either signal or timer expiry. A failed registration logs a warning and waits up to one real second before retrying, with admission able to interrupt the backoff. The change requires a server restart on activation.

The previous repair's V-1, V-2, V-3 and R-1 receipts remain historical evidence. Its original CP-1 targeted five failing cases and budgeted 11 minutes. The redesign's CP-1 targets the new failure against the unchanged production source.

S3 strengthened the dispatcher witness after the first S2 run. The rule assigned the eight-day delay to all changed files because the resolver takes the shortest per-file delay. The test observed the seven-day and 11-second timer registrations before advancing fake time. The S3 CP-8 run covered all 18 cases of the polling API class.

Redesign Review round 2 starts at `e7576ec3188d3f02381d16307c47c16f1a824d4e`. A poll that sees an overdue replacement must give it to the existing worker, even when the previous request is firing. Replacements update the pending deadline during registration backoff. The worker resumes timer registration after one second and reads the latest deadline. A Kafka enqueue rejected after shutdown leaves the message uncommitted and exits the consume loop. CARD-2306 and CARD-2307 track the earlier webhook revalidation and durable deadline findings.

Redesign Review round 3 starts at `a64d3a61906811e416f47995b939a1dae25b4ed3`. The rule for polls reaching debounce admission is that any pending request reflects the latest observed head. Closed admission during a Kafka fallback poll also stops consumption before the commit, after the repository pass records its per-PR error. CARD-2307 owns the first-offset restart case.

The fire-time validation slice starts at `041a6b45f62d8e17bf0e21acbcdb76fe4255f3bc` after Review `f060837c`. A delayed refresh may use only the head it captured, after matching it against the authoritative PR read inside the repository gate. Drop a mismatch and let the replacement's admission control its deadline. Retry a failed validation read once after the existing one-second backoff, then leave reconciliation to admit it again. A replacement admitted during backoff takes precedence. The same check closes CARD-2306 by keeping a claimed webhook from refreshing a replacement early. The server needs a restart on activation.

## Poll interleavings

| Worker state | B overdue | B within debounce | Poll sees A again |
|---|---|---|---|
| No entry | Refresh inline | Start a timed worker | Refresh inline if overdue, otherwise start a timed worker |
| A pending | Replace A with due B | Replace A with timed B | Keep A's deadline |
| A firing | Queue due B on the same worker | Queue timed B on the same worker | Overdue A drops conflicting pending work. A within debounce gets a pending request if one for A is absent. |
| A firing with B pending | Keep B's deadline | Keep B's deadline | Overdue A clears B. A within debounce replaces B with timed A. |

A third distinct head C replaces unclaimed B using C's due time. The integration witnesses inspect the settled run's subject head, exact iteration count and ordered persisted heads.

## Verification design

| ID | Witness |
|---|---|
| V-1 | The real worker uses the injected clock and refreshes once at the deadline for 50 days, a stored 100-day duration, and legacy `int.MaxValue`. The initial and following timer slices stay within seven days. |
| V-2 | Timer registration failures log warnings and preserve the accepted request. Same-head reconciliation keeps its deadline. Replacements admitted during the first or a later failed registration keep their own deadline. A refresh failure releases the run for a later same-head retry. |
| V-3 | The real API accepts 60 days, rejects one second over with 422 and preserves the prior value. Legacy stored values remain readable. Both rule and path-rule settings are covered. |
| V-4 | Dispatcher and review API show an eight-day debounce replaced after one second by an 11-second debounce. The replacement starts exactly one new round at second 12, and advancing through the original seven-day slice leaves the round count fixed. |
| V-5 | Earlier and later replacements wake the same worker and cancel its old timer. A new admission during firing waits for that worker even if the first refresh fails. Dispose and StopAsync cancel the wait, clear ownership and prevent stale refreshes. |
| V-6 | A single poll hands an overdue replacement to the existing worker during a pending or firing refresh. An overdue poll that returns to firing A drops pending B. The witnesses verify the settled run's head, iteration count and ordered persisted heads as well as the worker's intake reads. |
| V-7 | Three failed registrations each receive 50 rapid replacements in fake time. Attempts and warnings stay bounded by the real retry interval, and only the final replacement runs at its deadline. |
| V-8 | The Kafka message handler commits an admitted enqueue. After StopAsync, both direct rejection and rejection during an enrolled repo's missing-head fallback poll exit before commit with the canceled owning token. An ordinary poll still reports the per-PR error. |
| V-9 | After polling queues B and the PR returns to the persisted A, the same-head poll fast path leaves the original head, gate and iteration intact through B's deadline. |
| V-10 | The dispatcher admits B under the repository gate while the claimed callback for A is waiting. The original head and iteration count hold until B's 11-second deadline, when exactly one B iteration is persisted. |
| V-11 | The poll and webhook callbacks never write during a failed validation read. One retry waits at least a second, uses the current head if the read recovers, and releases the worker if the read fails again. |
| V-12 | Matching heads fire once. The A → B → A → B sequence through polling retains one deadline and writes one B iteration. |
| R-1 | The hosted-pump census rejects unsafe owning-token exits and accounts for every fingerprinted allowance. |
| R-2 | The named fixture, lane and plan-selection guards pass. The plan-selection class includes the C2082 namespace witness. |
| R-3 | The backend contract snapshots remain valid. |
| R-4 | The statement-budget method selected by the dispatcher path glob preserves the measured delegation statement counts. |

The direct classes use a fake clock and shared PostgreSQL web fixtures. The guards cover the owning cancellation token, fixture cleanup, lane categories and checkpoint class selection. The statement-budget method uses the shared database fixture and per-case clones. The contract snapshots exercise the shared application fixture. The round-2 groups budget 11 minutes for the initial witnesses, 9 for the corrected overdue-head witness and 23 for the final rows, with slot waits recorded separately. The full Unit lane runs in nightly and rc. The worker and its shutdown path are portable. The brief supplies no positive-control IDs.

Use standalone checkpoint rows with fresh isolated build outputs in each slice. Reuse only the same slice's verified output for CP-4, CP-5, CP-6 and CP-8. For CP-6, set `platformOptions__resultDirectory` to an absolute path in the task's ignored evidence root for the nested test discovery. CP-6's first run passed six tests but the nested discovery created an unsealed TestResults directory in the compiled output, so the checkpoint rejected its provenance. On Linux, set `Review__Auth__KeyRingPath` to an owner-only test scratch folder for the web fixture. The existing authenticated-cookie case needs a key ring and the default Linux configuration has no platform-protected key.

Round 3 uses CP-15 before the fixes and replays the final selections CP-2 through CP-8, CP-12 and CP-14 on the fixed source. CP-8 builds the integration project for that replay. CP-2, CP-5, CP-6, CP-12 and CP-14 reuse that verified build, with CP-3 and CP-7 building their own projects and CP-4 reusing CP-3. The provisional budgets are 11 minutes for CP-15 and 23 minutes across the final selections, excluding slot wait. The earlier red rows retain their historical source and outcomes.

The fire-time slice uses CP-16 against the witness commit and the existing Final rows against the fix. CP-8 includes seven new cases (31 expected). CP-8 builds the integration project once at `bin-bc7139f0-green/`. CP-3 and CP-7 build isolated outputs at `bin-bc7139f0-invariants/` and `bin-bc7139f0-contracts/`. The reuse groups follow the round-three replay. The direct debounce paths, repository gate and retry use the same production code on every supported OS. No shared impact requires a full assembly. CP-16 took 16 minutes on the runner, excluding slot wait. The earlier 23-minute Final estimate is provisional on a loaded host.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-f1146f83-red2/` | shorter-deadline-witness | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/Shorter_debounce_replaces_an_armed_week_slice_and_refreshes_once` | V-4 | one failure because the second round is missing at fake second 12 | 1 | 11 |
| CP-2 | S6 | `tests/Antiphon.Tests -> bin-ee1d6af6-green/` | direct-classes | `/*/Antiphon.Tests.Review/(ReviewPollerDebounceTests*)\|(ReviewTriggerPolicyApiTests*)/*` | V-1, V-2, V-3, V-5, V-7 | both classes, 0 failed or skipped | 23 | 7 |
| CP-3 | S6 | `tests/Antiphon.Tests.Invariants -> bin-ee1d6af6-invariants/` | hosted-pump-census | `/*/Antiphon.Tests.Invariants/HostedPumpCancellationGuardTests/*` | R-1 | all 10 cases pass and all 10 allowances are consumed | 10 | 2 |
| CP-4 | S6 | CP-3 | fixture-cleanup | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | R-2 | class passes | 1 | 1 |
| CP-5 | S6 | CP-2 | test-lane-categories | `/*/Antiphon.Tests.Invariants/TestLaneCategoryGuardTests/*` | R-2 | class passes | 2 | 1 |
| CP-6 | S6 | CP-2 | plan-class-selection | `/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/*` | R-2 | class and C2082 method pass | 6 | 1 |
| CP-7 | S6 | `tests/Antiphon.E2E -> bin-ee1d6af6-contracts/` | contract-snapshots | `/*/Antiphon.E2E/ContractSnapshotTests/*` | R-3 | all 6 cases, 0 failed or skipped | 6 | 4 |
| CP-8 | S6 | CP-2 | polling-api-triggers | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/*` | V-4, V-6, V-8 through V-12, longer replacement through the dispatcher | 22 cases in round 2, 24 in round 3, 31 in the fire-time slice | 31 | 3 |
| CP-9 | S4 | `tests/Antiphon.Tests -> bin-ee1d6af6-red/` | overdue-head-witness | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/Polling_an_overdue_head_during_another_debounce_refreshes_each_required_round_once` | V-6 diagnostic | 3 failed because the assertion read parked rounds before the executor advanced them | 3 | 9 |
| CP-10 | S4 | CP-9 | registration-bound-witness | `/*/Antiphon.Tests.Review/ReviewPollerDebounceTests/Rapid_replacements_do_not_accelerate_registration_attempts_or_warnings` | V-7 | retry interval assertion fails | 1 | 1 |
| CP-11 | S4 | CP-9 | shutdown-commit-witness | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/Kafka_leaves_the_offset_uncommitted_when_the_poller_has_stopped` | V-8 | uncommitted offset assertion fails | 1 | 1 |
| CP-12 | S6 | CP-2 | kafka-consumer | `/*/Antiphon.Tests.Review/ReviewKafkaTriggerTests/*` | V-8, Kafka decoding and dispatch | all cases pass | 20 | 1 |
| CP-13 | S5 | `tests/Antiphon.Tests -> bin-ee1d6af6-red-head2/` | corrected-overdue-head-witness | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/Polling_an_overdue_head_during_another_debounce_refreshes_each_required_round_once` | V-6 | both replacement cases fail the intake order assertion and the same-head case passes | 3 | 9 |
| CP-14 | S6 | CP-2 | dispatch-statement-budgets | `/*/Antiphon.Tests.Application/DelegationDispatchRecoveryBoundaryTests/C1149_C1150_Statement_budgets` | R-4 | all 14 statement-budget cases pass | 14 | 3 |
| CP-15 | S7 | `tests/Antiphon.Tests -> bin-c7119600a-red3/` | round-three-witnesses | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/(Polling_an_overdue_head_during_another_debounce_refreshes_each_required_round_once*)\|(Kafka_leaves_the_offset_uncommitted_when_the_poller_has_stopped*)` | V-6, V-8 | superseded head produces an extra iteration and a rejected Kafka fallback commits | 6 | 11 |
| CP-16 | S10 | `tests/Antiphon.Tests -> bin-bc7139f0-red-witness/` | fire-time-validation | `/*/Antiphon.Tests.Review/ReviewPollingApiTests/Fire_time_*` | V-9, V-10, V-11, V-12 | five stale-refresh or missing-retry assertion failures and two matching-head passes | 7 | 16 |
