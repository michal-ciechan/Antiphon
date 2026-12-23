# CARD-2245 · Log Check confirmation once after the verdict commits

For an identifiable Check, emit the existing Information event once per queue ID when the queue saves a successful verdict backed by a complete matching `UserPrompt`. A refused save emits zero. Preserve what the queue delivers, which match it diagnoses and when it retries or suppresses input.

[Investigation and nine observations](../../investigations/2026-12-23-card-2245-check-delivery-confirmation-event-missed-in-two-paths-can-duplicate-on-a-failed-save.md) · Antiphon card `329f1c49-9943-4071-a897-6a08a4e899d6` · Plan base `55a256ea9ce1cf615312bd9f3b74850b057a4bf7`. TestDesign follows separately. Refine the witnesses and costs here and retain one checkpoint table.

## Ground truth

Line references use [SessionMessageQueueService.cs](../../../server/Application/Services/SessionMessageQueueService.cs) at the plan base. Q means `QueuedUserPrompt` and U means `UserPrompt`. A number after either kind is the stored sequence.

| Card assumption | What the code does | Consequence |
|---|---|---|
| A Check has a queue ID and task identity. | [RunCheckAsync](../../../server/Application/Services/AgentTaskCheckService.cs#L236) queues WhenIdle with Check origin, source task and `check:{id:N}`. [Durable publication](../../../server/Application/Services/SessionMessageQueueService.CheckPublication.cs#L33) commits before flushing. Lines 4170–4183 also accept a parseable key alone. | Enqueue, timeline and suppression logs have different meanings. Count only the task-specific queue confirmation. |
| Earlier Q can hide U. | [Store queries](../../../server/Infrastructure/Data/SessionMessageQueueStore.Queue.cs#L391) materialize sequence-ordered lists above the sequence floor or at/after the timestamp floor. [Candidate policy](../../../server/Infrastructure/Data/SessionMessageQueueStore.Queue.cs#L479) can also admit a qualifying ToolResult. Both loops at 4914 and 5101 return the first complete match, otherwise the first identity match or None. | The original kind and text are correct for diagnostics. A complete U later in this same list is invisible to the reporter. |
| Existing successes already log. | The inline and Enter-only paths report after saving at 3110 and 3839. The poll at 4695–4702 carries only the selected kind. `AcceptedByCompleteUserPrompt` at 4167 actually checks `ConfirmedBy == Transcript`, including Q. | Q can still yield Delivered and release spill bytes. Tightening this predicate to U would change delivery. |
| Send Now and spill recovery miss the event. | `SendNowAsync` first tries late recovery at 1743. A new Pending row bypasses it and saves Delivered at 1875. `ReconcileDeliveredSpillsLockedAsync` at 3184–3225 proves the whole submitted wire from [U-only rows](../../../server/Infrastructure/Data/SessionMessageQueueStore.Queue.cs#L328), clears retained bytes and saves LateConfirmed. Neither reports. | Two successful verdict saves need the same reporter. Screen delivery alone supplies no U. |
| A failed late save can log twice. | `LateConfirmAttemptedMessagesAsync` logs the Check at 3390 inside the loop, before the batch [SaveAsync](../../../server/Infrastructure/Data/SessionMessageQueueStore.cs#L73) at 3402. A fresh flush reads the unchanged Pending row. | The observed counts were 1 then 2 on one ID, one charged attempt, zero new submissions. Move just the task-specific event. |
| Every Check path needs coverage. | The singleton [queue](../../../server/Composition/AntiphonComposition.cs#L1347) holds its session lock through verdict saves. Pending, interrupted, grace and attempted Send Now recovery reuse the late helper. Mode.Now has no queue ID. The immediate overlay insert at 1166 has neither Check identity field. Refinement keys and [Codex delegation pointers](../../../server/Application/Services/SessionMessageQueueService.CodexPointers.cs#L26) have their own contracts. | Five reporting sites suffice. No extra publication, watchdog, pointer, overlay or grace reporter. |

## Decisions

**D-1. Separate the selected match from evidence for the log.** Replace the two identical in-memory loops with one private selector over the existing `TranscriptCandidateRow` list. Keep both queries, their floor and kind filters, `fullInline`, and `TranscriptConfirm.Classify` unchanged. Retain the first identity-only fallback until the first complete match. Preserve that complete match, including its text and kind. If it is U, return immediately with `HasCompleteUserPrompt = true`. Otherwise examine only later U candidates with the same classifier until one is complete or the list ends. Set the bit on the original selection only if a complete U was found. With no complete match return the original fallback or None with the bit clear.

Carry the bit through the private `TranscriptConfirm` and `DeliveryOutcome` on the complete transcript branch of `WaitForTranscriptConfirmAsync`. Preserve `TranscriptKind`, `ConfirmedBy`, all other outcome fields and the existing diagnostic arguments. Default false for screen, failure and absent evidence. Late recovery consumes the match directly. Only the Check reporter consumes the extra evidence. Preferring U, accepting any U by kind, concatenating partials or doing another read could change the selection or claim unrelated evidence. The extra work is at most one pass over remaining U records, with no sort, second query, poll or wait.

**D-2. Use one reporter and the existing save boundaries.** Give `LogCheckTranscriptConfirmation` the evidence bit in place of the selected kind. Require positive evidence, Check origin, `RequiresTextMatch(message.Body)` and the existing `SourceTaskId` then `TryParseCheckConversationKey` fallback. Keep level, template and fields unchanged, using `TranscriptKinds.UserPrompt` for the event’s `TranscriptKind`. A generic late message uses `MessageId` and the selected kind and keeps its existing timing. Do not emit from matching, enqueue, attempt claim, a catch or a finally block.

| Verdict owner | Immediately after its existing successful awaited save |
|---|---|
| `DeliverNextLockedAsync` | Use the outcome evidence for each stamped row. Keep completion receipts, stamp eligibility, boot watch and spill release as they are. |
| `EnterOnlyConfirmLockedAsync` | Pass the same evidence for each completed member. Preserve the original attempt and no-retype rule. |
| `SendNowAsync` | Report for `message` in the direct Delivered arm before leaving the lock. A handled prior attempt returns through the late helper alone. |
| `LateConfirmAttemptedMessagesAsync` | Delete the in-loop Check call. Collect only rows promoted on this pass with complete U evidence in a local list. After the existing channel union and single successful save, report each collected row with that evidence. Keep the generic diagnostic, truncation, counts and ID lists intact. |
| `ReconcileDeliveredSpillsLockedAsync` | Collect the rows actually released alongside the existing IDs. Only those rows have passed the complete U test. Report them after the shared save, before returning counts. Never report all owed rows. |

**D-3. Use the durable transition for uniqueness.** Each pass processes a row once, even if several records match. A thrown or canceled save discards the local batch. The next scope may confirm the same ID without typing. A Sent row with a saved verdict no longer qualifies for Pending or interrupted recovery. A screen-delivered spill remains owed until the successful release clears its bytes and changes its verdict, removing it from [spill discovery](../../../server/Application/Services/QueueAttention.cs#L47). Per-task deduplication would suppress distinct Checks. A process cache, persistent marker, outbox, extra transaction or retry would introduce new state or failure modes for a diagnostic.

**D-4. Keep the change local.** The service owns match selection and the existing structured log. The store owns filtering. Keep EF, DI, DTOs, API, settings, receipts, terminal protocol and runner untouched. A shared service or event bus would add a boundary for a private observation. Review the five sites and both selector callers against the base, including the absence of any new branch on the bit in delivery or failure handling.

## Slices

1. **S1 · Tests only.** Add `tests/Antiphon.Tests/Application/CheckNoteDeliveryHandoffTests.Confirmation.cs` to the existing partial class. Add the ten `C2245_` methods below and local capture/fault helpers. In [CheckNoteDeliveryHandoffTests.cs](../../../tests/Antiphon.Tests/Application/CheckNoteDeliveryHandoffTests.cs#L693) retain the ordinary digest assertions and add event assertions to the existing Enter-only case. Use only existing APIs. Commit and push before CP-1. Require all six distinct expected failures on unchanged product code and six passing controls. Fix any fixture or roster problem first.
2. **S2 · Logging only.** Change `server/Application/Services/SessionMessageQueueService.cs` per D-1 through D-4. Commit the evidence propagation and all five post-save calls together, then push before CP-2. Require the identical 12 results green with unchanged assertions. Preserve both receipts and run `scripts/antiphon evidence-diff --base <assigned-code-base>` in Code and Review.

## Witnesses for TestDesign

Use isolated PostgreSQL, the real queue and [BridgeQueueHarness](../../../tests/Antiphon.Tests.Support/TestHelpers/BridgeQueueHarness.cs#L661). Inject [RecordingLogger](../../../tests/Antiphon.Tests/TestHelpers/RecordingLogger.cs) through the fixture. Snapshot under the entries lock. Count the existing Information template by queue ID before checking task, session, exact U kind and rendered confirmation. Reject unexpected IDs and duplicate entries. Inspect inline Debug separately by session and baseline and generic late Information by message ID. A Q diagnostic and U Check event must coexist for a mixed success.

Use distinct identifiable single-line bodies longer than 70 characters. For sequence cases seed TurnEnd 1. Enqueue WhenIdle Checks with source task and key, or use `SeedPendingMessageAsync` with one attempt, baseline 1 and a parseable Check key for V-3 and V-6. Override the fake adapter’s awaited `OnSubmitted` to persist the specified records before the first poll. Use `InsertTranscriptEntryAsync` with explicit harness timestamps for the empty baseline. The batch helper sets CreatedAt only. End each simulated turn with an unstamped TurnEnd (`end_turn`), including the directly seeded late cases, so the working gate admits the flush.

Read back actual transcript order, status, verdict, floor, attempt count and wire in fresh contexts. Count actual submissions independently. Check the unchanged behavior before the decisive event assertion.

| ID and method | Input and behavior required on both SHAs | Observed → required cumulative events |
|---|---|---|
| R-1 · existing ordinary digest | TurnEnd 1, U2. Real Check, original whole body, Sent/Delivered, one attempt and submission. | 1 → 1 |
| R-2 · `C2245_QueuedOnly` | Q2 only. Delivered once, diagnostic Q. | 0 → 0 |
| R-3 · `C2245_PartialUserPrompt` | Complete Q2 then only the first 70 characters of U3. Delivered once, diagnostic Q. | 0 → 0 |
| V-1 · `C2245_MixedSequence` | Baseline 1, Q2 then complete U3. Delivered once, diagnostic Q. | 0 → 1 |
| V-2 · `C2245_MixedTimestamp` | Empty baseline, Q1 then U2 both timestamped after attempt start. Null sequence floor, Delivered once, diagnostic Q. | 0 → 1 |
| V-3 · `C2245_MixedLate` | Seed attempted Pending with floor 1 and key-only identity. Flush with Q2 then U3. Sent/LateConfirmed, generic diagnostic Q, one attempt, zero input. | 0 → 1 |
| V-4 · `C2245_SendNow` | Queue without auto-flush, Pending with zero attempts. Call `SendNowAsync` on that ID. U2, Sent/Delivered, one attempt and submission. | 0 → 1 |
| V-5 · `C2245_SpillReceipt` | Empty transcript then complete U1 of the captured wire. Sent/Delivered with bytes retained, then LateConfirmed with bytes released. One submission total. | [0, 0] → [0, 1] |
| V-6 · `C2245_FailedSaveRetry` | One attempted Pending Check with U2. Fail its first late verdict save. Pending/null in a fresh read, then Sent/LateConfirmed on fresh flush. Same ID, floor, generation, one attempt, zero new submissions. | [1, 2] → [0, 1] |

For V-5 use [DeliveredSpillFixture](../../../tests/Antiphon.Tests.Support/TestHelpers/DeliveredSpillFixture.cs#L101). Enqueue Check with `deliverIfIdle: false`, persist task ID and key before flushing, then use `CaptureScreenAsync`, `PublishAsync`, flush and `ReleasedAsync` with `NoInput`. The receipt is for the submitted wire. The separate legacy original-note receipt contract stays intact.

For V-6 attach a test-local `SaveChangesInterceptor` through `ConfigureDbContext`. Arm after seeding. In `SavingChangesAsync` throw once for that modified ID changing to LateConfirmed. Require the injected exception and one hit. Record the first event count without aborting the test, then retry `FlushSessionAsync` with the same logger and U2. **Assert the pair together** so red demonstrates both emissions. A further flush must leave the total at one on green.

For successful paths identify the changing verdict and queue ID in `SavingChangesAsync`. Snapshot its event count in the matching `SavedChangesAsync` callback before control returns to the queue. Verify the callback ran, zero events at that boundary and the expected count after return. Keep attempt saves out of this observation.

### Behavior controls

- **R-4 · existing Enter-only digest.** Preserve the swallowed-submit Pending row, no initial event and no prompt. On recovery require no additional body write, one whole U, one submission, Delivered and one event. Keep the original correlation checks.
- **R-5 · `C2245_Superseded`.** Use `SeedCheckedDelegateAsync`, queue an untyped Check without auto-flush, settle that task and persist its matching `CompletionNoteQueuedAt` stamp. Flush the idle caller. Require Canceled and zero attempts, writes, submissions and confirmations. Leave the earlier `RunCheckAsync` suppression decision and missing-completion banner untouched.
- **R-6 · `C2245_NoComposerEvidence`.** Use a fresh supported Claude fake, no transcript, ordinary short single-line Check above the text threshold and `EchoTypedInputToScreen = false`. Within the pre-first-turn grace require body, one Esc and retype, no Enter, no submission, Pending with NoComposerEvidence, null floor, retained start, refunded attempt, no kill and no confirmation. Keep the failure, overlay and grace code unchanged. This synthetic case cannot reconstruct the October screen.
- In V-3 include distinct attempted neighbors in the same save with their own evidence, one Q-only Check, one non-Check with U and one Check without resolvable task identity with U. Verify their late verdicts and zero Check events. Use separate bodies and read by ID. Repeat the successful flush to exclude replay. These are assertions inside V-3, not extra TUnit results.

## Existing tests affected

Only `CheckNoteDeliveryHandoffTests` changes. Preserve [AgentTaskCheckSweepTests](../../../tests/Antiphon.Tests/Application/AgentTaskCheckSweepTests.cs#L635) suppression, cancellation and fallback, [SessionMessageQueueDeliveryVerificationTests](../../../tests/Antiphon.Server.SessionQueue.Tests/Application/SessionMessageQueueDeliveryVerificationTests.cs#L1655) refund, overlay, truncation and grace, and [SessionMessageQueueDeliveredSpillRecoveryTests](../../../tests/Antiphon.Server.SessionQueue.Tests/Application/SessionMessageQueueDeliveredSpillRecoveryTests.cs#L397) atomic release. No changed expectations in those suites.

The [CARD-1782 table](../../../tests/impacted-classes.json) and derived index via `scripts/antiphon impacted-classes --path` on the three proposed paths returned 38 classes, a capped queue-service path with 129 owed and two Windows filters. Keep the wider queue, input uncertainty, real CLI, Pty, E2E, layering, fixture and category coverage with rc. No migration, public DTO/route, operation label, remote script function or statement budget changes.

## Known issues

A U arriving in a later poll after an ordinary Q-only verdict is outside this repair. No added polling or retrospective scan. Exactly once here covers the queue’s normal serialized transitions and failed-save retries. A process loss between commit and logging or loss at the sink can still drop a log. Production frequency and the October composer cause remain unknown. This change adds no session waiting for input.

## Activation

Server restart only when the containing rc needs it. No runner rollout, client rebuild or migration. Follow the [activation check](../../orchestration-loop.md#L433). Record the post-land receipt SHA, verify inclusion in the canonical current rc checkout and record its full tip. A master-only land leaves activation pending. Compare `GET /api/version` before and after any required restart. Use the active topology’s [canonical restart](../../apphost-runbook.md) or [Linux server gate](../../docker-stack.md#linux-server-sha-restart-gate-card-1745) with the expected rc SHA. Respect lock and image refusals. Verify health, matching server build and `land-v2`.

On that build observe an authorized Pending Check sent via Send Now or another naturally occurring repaired path. Correlate the committed `SessionQueuedMessages` row by ID with a complete U past its attempt floor in `GET /api/sessions/{id}/transcript?since=0` and exactly one [server log](../../logs.md) event with the same queue, task and session IDs. The [queue list](../../../server/Infrastructure/Data/SessionMessageQueueStore.Queue.cs#L448) omits completed rows, so disappearance alone proves nothing. Check the next sweep for no duplicate or new submission. Record the observed path and counts. If evidence is unavailable, report the feature probe pending. Keep injected save failures in the isolated tests.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards) and [R1–R11](../../test-performance-standards.md). CP-1 and CP-2 each use the **Any** lane, server Integration / Slow, Docker and PostgreSQL. The December 23 reads of `GET /api/runner-defaults` (revision 2) and `GET /api/session-runners` showed an available Linux default and available Windows capacity. Resolve placement at dispatch, with neither runner nor platform pinned. `Antiphon.Tests` references Server and Tests.Support, using the current Core, Persistence and runner contracts. No dependency change. The focused methods avoid the other partials’ restart and crash-worker costs. Leave downstream qualification to rc.

### Measurements and cost

- **Direct evidence.** Investigate task `220d048e-7132-45ac-aacc-eba516dea55f` on Linux at `838c22611bcf65b7258976dfaf32d1e3f9c90ea4` ran the nine-case probe once. Normalized session `b2147f6e-1050-4b3d-839c-988467429130`, entries 48–49, spans 11:41:35.056 to 11:46:48.013 UTC on December 23, **312.96 s** including tool and build, 0 s slot wait, CPU cap 6. Load and phase breakdown unavailable. That temporary Tests.Support probe used a smaller project. [CARD-0728](../../investigations/2026-09-25-card-0728-test-duration.md#slowest-classes-by-sum-of-per-method-medians) recorded 98 s summed medians for 18 handoff methods across 133 Linux observations, about 5.5 s per method. Neither sample establishes this filter’s p95.
- **Checkpoint proxy.** [CARD-2605](2026-12-21-card-2605-two-parent-merge-publication-plan.md#measurements-and-bounds), December 18–21, Debian 12, 24 logical CPUs, load 2.61–56.01, analyzers off. 301 successful `Antiphon.Tests` builds had median/p95 471.61/774.51 s. The 91 green 6–12-result drivers measured 80.56/148.49 s and their build-plus-driver pairs 547.74/877.47 s, nearest rank. Paired p95 run `20261220-005420-72c5` at `5c6aae3a5840d11c6b3de877b9db83ac82b5050b`, load 34.33. Build/driver admission p95 60/120 s separately.
- **Per Linux row and run.** Allow 480 s build and 120 s driver, **10 min**. Two different committed inputs cost **20 min** before admission. Native incremental reuse on the second build may save time. No reuse of a receipt across SHAs. For each driver allow 15 s discovery, 5 s container, 5 s readiness, 15 s migration or snapshot restore and template, 12 s clone/seed, 48 s bodies, 10 s teardown, 10 s overhead. Budget each of the nine ordinary or seeded cases at 3 s body, R-4, R-6 and V-5 at 7 s each, plus about 1 s per clone/seed and shared overhead. No web host or AppHost. Charge cold CLI/tool bootstrap separately.
- **Windows comparison.** [CARD-2593](2026-12-18-card-2593-land-git-reads-plan.md#performance-budget), `9e4996ee8e2c7fc22e9681c70e0bc5f1ddb09541`, Windows x64, 8 CPUs, 73% busy. One cold build took 1,468.21 s, five different integration cases used a 74 s driver. Provisionally allow 25 min build and 2 min driver with the same fixture split, **27 min per independent run**. No Windows or new-method p95 yet. No separate Windows run required.
- **Deadlines.** On Linux use 26 min for the coupled build/row limit and 30 min execution for the one-row invocation, rounding up twice 774.51 and 877.47 s. Report a driver above 5 min (twice 148.49 s). The tool couples the build and driver override, so the longer shared guard is provisional under CARD-2245/1720. Use 36 min hard wall including admission. On Windows use 49 min coupled, 54 min execution and 60 min wall pending calibration, roughly twice the cold sample and row forecast. These explicit values supersede the importer’s 3× estimates. Each lease has a separate 45 min acquisition cap subject to the wall. No new test timeout or product budget change. Any selection, row, batch or run expected or observed over 30 min goes to the orchestrator for Debug with timing, SHA, filter, load and run ID before repeating.

### Setup, waits and recording

Share [TestDbFixture](../../../tests/Antiphon.Tests/TestHelpers/TestDbFixture.cs) startup, model and migrated template once per test session. Clone one disposable database per method with independent logger, context, adapter and fault state. Fresh reads and fresh flush scopes reuse that database. Keep `NotInParallel("MessageQueue")` and the assembly’s `ParallelLimiter<ProcessSpawnLimit>`. No overlapping Pty suite. Count build, host and any Docker or template helper descendants once per run. New queue cases start 0/0/0 children in setup/product/teardown on either OS. The two existing real digest cases may make one repository discovery call each in `DelegateCheckProbe.GatherGitAsync` on a shared workspace. Allow 0/1/0 starts per such case on Linux and up to 0/3/0 including Windows launchers, up to 1.8 s at 0.6 s/start. Record actuals. Keep interpreter, real terminal, broker and network services out.

No racing sleeps. The awaited fake submission writes matching records before polling begins. Use harness UTC and its admitted advancing clock for timed paths. Keep the fixture’s 1 s evidence, 3 s transcript and 1 s re-Enter settings. V-5 uses the spill fixture’s scaled clock. R-4 and R-6 deliberately exhaust compressed windows. Release on observed state or the existing bounded waits, with no pass/fail assertion on elapsed host time.

Keep ignored `.antiphon/checkpoints/<run-id>/` receipts, build and console logs, fresh TRX and [timings](../../testing-and-build.md#opt-in-per-test-phase-timing-card-1514). Set `ANTIPHON_TEST_TIMING_ROOT` to a fresh absolute ignored directory per run. Record SHA, OS, load, group, category, case durations, waits, phases, counts and individual DB, filesystem and process spans with existing command, cancellation and phase limits. Mark missing splits unknown. No external HTTP in the test body. Separate overlapping spans, admission, bootstrap and expected reds. Plan’s first import reported 71 s to build the checkpoint tool. Under CARD-2245/1404 collect matching green observations by filter and OS for 14 days or 20 successes from ordinary runs, whichever comes first. Recalculate toward twice measured p95 without extra runs to fill the sample.

## Checkpoint instructions for TestDesign

Only the existing methods `A_digest_note_reaches_an_already_eligible_recipient_as_one_whole_prompt` and `A_digest_note_reaches_an_already_eligible_recipient_whole_after_enter_only_recovery` match the digest prefix across the three class partials. No base method matches `C2245_`. Require those two plus exactly the ten named new methods, one result each. Verify actual executed identities in TRX. A count alone, build/fixture error, skipped result or unrelated failure cannot establish red.

Import with `scripts/antiphon checkpoints import --plan "$plan" --out .antiphon/c2245-plan.yaml`. For Code set `row=CP-1` after S1 and `row=CP-2` after S2. Run once per pushed clean HEAD in the assigned checkout. On Windows substitute the three deadlines above. The build cells identify isolated checkpoint builds, with native `bin/` and `obj/` output.

```sh
plan=docs/superpowers/plans/2026-12-23-card-2245-check-delivery-confirmation-plan.md
scripts/antiphon checkpoints run --plan "$plan" --rows "$row" --expected-source-sha "$(git rev-parse HEAD)" \
  --row-timeout 26m --total-timeout 30m --hard-wall-timeout 36m \
  --total-timeout-override-reason "CARD-2245 one row per SHA using twice the measured build and paired cost"
```

Rows take their own slots. Continue `scripts/antiphon checkpoints wait --run <id>` on exit 75 through completion. Exit 4 means unrun. Keep the unedited CHECKPOINT lines, full tested SHAs, build provenance, counts and failure details. No other ordinary rows.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | EstimatedMinutesWindows |
|---|---|---|---|---|---|---|---:|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2245-red/` | check-red | `/*/Antiphon.Tests.Application/CheckNoteDeliveryHandoffTests/(C2245_*)\|(A_digest_note_reaches_an_already_eligible_recipient*)` | V-1–V-6, R-1–R-6 | 12 executed, 6 named event failures, 6 controls passed, 0 skipped | 12 | 10 | 27 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2245-green/` | check-green | `/*/Antiphon.Tests.Application/CheckNoteDeliveryHandoffTests/(C2245_*)\|(A_digest_note_reaches_an_already_eligible_recipient*)` | V-1–V-6, R-1–R-6 | Same 12 passed, 0 failed or skipped | 12 | 10 | 27 |
