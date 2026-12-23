# CARD-1081 — Blocked task age, report classification and role ceilings

23 December 2026 · Plan · Antiphon board · Any platform

**Pause the role ceiling during Blocked.** Keep the minutes used before the question. Show the current block's own age at 60 and 360 minutes even when it holds no seat. Tell a caller when the delegate already reported completion and when a runner still needs a correlated report.

This is a projection and deadline change. Keep settlement, sync recovery, parking, task status transitions and scheduled Check eligibility intact. TestDesign follows separately.

## Ground truth

Base `2a799bef58352d3980296b25bbca85f85482a80f`. CARD-1081 revision 1 dispatched 2feaa86a, revision 2 added labels. The old branch has no unapplied change. See row 1081 in the separate triage evidence at `172fae5ce73b842bd33bc2fd1b6f8a744b9bf753:docs/investigations/2026-12-22-card-1033-triage-inprogress-column-old-cards.md`. The [CARD-1077 retrospective](../../investigations/2026-10-05-card-1077-blocked-seat-retrospective.md#2-quantification) counted 63 lease-busy episodes in the historical sample.

Paths in this table use `server/Application/Services/` unless qualified.

| Card premise | What runs at this base | Consequence |
|---|---|---|
| A completed runner report blocks on a busy lease. | `SettlementSyncDebtPolicy.Classify/BlockReason` and `AgentTaskReplyService.cs:1187–1199,1237–1248,1298–1336` can settle a correlated report with Pending debt. Refusal, unverified progress, admission expiry and the debt switch still leave some tasks Blocked. Bind-refusal recovery at 1685–1746 has **no correlated report**. | Classify only current Blocked tasks. Pending alone proves neither a block nor completion. Leave CARD-1082/1802 recovery and its debt rows alone. |
| The feed and task say Question. | `AttentionService.GetAsync/BuildBlockedAsync/ClassifyBlocked` splits governed routing out, then emits Critical `BlockedQuestion` even for sync. `BlockedContextBuilder.Classify` duplicates the fallback for detail and `ContinueWithAuthorityAsync`. `BlockedTaskNotifier`, `AwayDigestProjection`, `NeedsMeService` and the Home question lookup select by **kind**. | Changing a headline or severity alone would still page a human. Use distinct feed kinds and one classifier. |
| The verdict distinguishes a finished report. | `DelegationReportFormatter.TryReadReportVerdict` strips the token before `AgentTaskReplyService.ClassifyReportAsync`. Both done and blocked can be Marked. A Reply can retain Result, evidence and handoff, then write `Delegate asked: …` in a new Blocked event (CARD-1503). `ReportSettlementEvidence` stores event ID and attempt, without a verdict. The October code at `a099ac3d375ca3926e879363ecfce07f59cc9c5e` had RemoteSync and the same verdict suffix but no ReportSettlement. | Use the current event. Keep a narrow legacy read path. Never infer done from Marked, NextStage, a quoted token or body punctuation. |
| Blocked has no clock. | `Infrastructure/Data/AttentionStore.Feed.cs:70–74,93–98` under `server/` selects Blocked non-specialists and reads Blocked **and Conflicted**. The feed already dates its row, falling back to dispatch. CARD-1079 SeatIdle and CARD-1803 escalation depend on occupancy or missing delivery. `AgentTaskDispatcherStore.Queries.cs:574–578,658–665` selects Dispatched/Working for both deadline and Check. | Reuse the event read for a seat-independent age condition. No new poller, Check or automatic action. |
| Reply can fail a task one second after a long wait. | `AnswerAsync` changes live Blocked to Working, keeps DispatchedAt and writes Replied. `TaskDeadlinePolicy.EvaluateAsync` uses wall age for ceiling and as a phase cap. `CeilingHoldFacts.Rearm/DescribeAsync` compute wall age again. `AgentTaskResumeClock.ActiveSince` is a latest-turn clock. | The charge bug remains. Resetting at Reply would grant a new full budget. CARD-1610 now holds confirmed Working tasks, can fail confirmed idle tasks and defers on uncertain observations. Preserve that split. |

## Decisions

### D-1. Classify the current block once

Make `BlockedContextBuilder` own a pure current-block description (kind, event identity/time, sync reason, observed origin SHA and report state). Feed, detail and standing-authority Continue use it. Remove `AttentionService.ClassifyBlocked` and the separate max/type/detail picks. Keeping two classifiers would let the feed suppress a question while Continue still answers it. Keep the existing history and round count used by Reply.

Use the latest Blocked or Conflicted by UTC `At`, then ID as a deterministic tie-breaker. Use the same ordering in all three store projections. Discard events before this dispatch for current evidence. For an undispatched task respect the last requeue boundary (Retried, Escalated or Rerouted) and allow a genuine pre-dispatch block. Historical rounds remain available. Fetch the event ID in `AttentionBlockEventRow` and as an internal, non-wire member of `AgentTaskEventDto`. Include those requeue markers and just the runner-sync Warning candidates alongside block events in the feed's existing batch. Detail and Continue already have the timeline. Keep markers and warnings out of the block count, latest-block choice and age.

Apply these rows top to bottom. Leave the list-governed routing group and pre-dispatch inspection headline/actions in their existing paths. Give routing tasks the age test **before** grouping.

| Current evidence | Detail kind | Feed treatment |
|---|---|---|
| `SubscriptionQuotaExceeded`, else latest Conflicted, else ordinal cost prefix, else ordinal routing prefix | Respectively SubscriptionQuota, MergeConflict, CostCeiling, RoutingExhausted | Preserve existing conditions, titles, keys and actions, including quota alias, merge child and routing grouping. |
| Latest Blocked carries the server's asked prefix, legacy question detail, explicit blocked verdict, question heuristic or unmarked waiting | Question | Critical BlockedQuestion with existing question extraction, including the retained question after Reply. A stale sync fact cannot win. |
| Current Blocked is the server's bind-refusal recovery record beginning `Blocked: bind refusal recovery cannot confirm the runner's pushed commit (` | RunnerSync | State **correlated report missing**. Keep the recovery instruction to obtain a fresh full report. Never say completed, even if a retained file contains a done token. |
| Current Blocked is a successful report candidate with a sync block reason as defined below | RunnerSync | Say **report completed** for done or **unmarked report retained** for the server's unmarked-success fallback. |
| Current Blocked is a done report without attributable sync evidence | ReportCompleted | Report completed, settlement still blocked, inspect the task. |
| Everything else, including missing events, token-only or unmarked turns retaining a prior report | Question | Keep the conservative existing fallback and special inspection handling. Do not suppress a possible question based on old evidence. |

Use the invariant boundaries of `DescribeReported` with ordinal matching. A done event starts with `Delegate reported `, has the character count and ` characters`, and ends exactly in ` (verdict: done).` including the period. Allow the writer's optional final-message count clause and locale-specific number separators. The blocked suffix wins for a blocked verdict. For unmarked success require the same report form, the writer's no-closing-line suffix and UnmarkedAfterNudge, or the plain count form and FinalMessageMissing. Never search free text for the word done. A retained-token event starts with `Turn ended`, even when it mentions a done verdict.

Use the following data in order.

1. The server's `Runner sync <state>: <reason>. …` Warning for the **same task and exact block timestamp** names the effective reason. Accept one unambiguous reason code from the fixed prefix through the first period. Restrict the state to the writer's lower-case sync states. Ignore unrelated warnings and prose. This handles the Code path without a progress service and the case where the actual progress refusal differs from the lease observation. For bind refusal use the code up to the first `;` in its own event, with `reason unknown` for the no-SHA prose case.
2. Read the stored `CompletionProgressEvidenceJson` through `TaskProgressJson`. Require `RemoteSync.Attempt == task.Attempt` and, when present, `ReportSettlement` matching both attempt and selected event ID. A mismatched record supplies neither reason nor SHA. For older data without that identity require a current report event and same-attempt remote evidence. Bind refusal can use its current recovery observation at `RecoveredAt == event.At`. With no warning use the effective reason from `SettlementSyncDebtPolicy.BlockReason` over the stored state, reason, confirmed SHA and progress assessment. Reuse its pure rule for Pending, unverified progress and refusals. Never run preparation or debt classification again.
3. Display `RemoteSync.ObservedSha` only for a full `GitObjectId` on the exact `refs/heads/<RemoteWorkspaceService.OwnedBranch(task)>`. Label it as the observed origin tip. A missing branch, a tip equal to the recorded dispatch base (`TaskProgressJson.TryReadBaseline(task.ProgressBaselineJson)?.Primary.LocalSha`) or NoPushedProgress gives `pushed SHA unknown`. Never promote a claimed, mirror, baseline or desktop SHA to proof of a push. Missing or malformed JSON removes its evidence only. A current same-time sync warning can still establish RunnerSync. No extra Git, transcript, filesystem or runner probe.

### D-2. Make sync and completion visible without soliciting an answer

Append `BlockedKind.RunnerSync = 5` and `ReportCompleted = 6`. Append `AttentionKind.BlockedRunnerSync = 72`, `BlockedReportCompleted = 73` and `BlockedAged = 74` after CardPublicationReview at this base. Preserve existing values and take the next free append slots if master advances. No new route, action or stored status.

| Primary feed kind | Severity | Example title |
|---|---|---|
| BlockedRunnerSync | Warning for proven occupancy, Info otherwise | Runner sync blocked · runner_sync_dirty · origin `<full SHA>` · seat `<runner>/<session>` |
| BlockedReportCompleted | Info, including with a seat | Report completed · settlement blocked · pushed SHA unknown · seat unknown |
| BlockedQuestion for an actual question | Critical regardless of age or seat | Keep task title and the existing human-answer headline |

For both new primary rows include the task title, report state, reason, full observed tip or explicit unknown and seat in Headline as above. Truncate the task title first if space is tight. Include the supporting facts and observation time in bounded Evidence. Use task/session/agent/card IDs where present, `SinceUtc` from the block, original cost and only OpenDrawer. Give them keys `blocked-sync:{taskId:N}:{eventId:N}` and `blocked-report:{taskId:N}:{eventId:N}`. No duplicate BlockedQuestion. Existing SeatIdle, orphan, quota, sync-debt and caller-delivery conditions retain their own rules.

Read `SeatOccupancyState.Current` once for the blocked and seat projections at the feed's `now`. Use the existing two-minute freshness window and CARD-1079 seat classification. With SeatWatch enabled, require a listed runner host, sample generated at or after this block and no later than now, matching runner, task, attempt and session, an occupying IdleBlocked seat and no conflicting observation. Index by that identity once. An explicit matching non-occupying observation reads `seat not occupied`. Missing, stale, mismatched, unavailable, disabled or ambiguous evidence reads `seat unknown`. Neither absence nor an AgentSessionId proves occupancy or release. The feed stays available without the sampler.

Detail reuses the existing text slots. Put the factual summary in `blocked.question`, the recovery guidance in context and leave `result` intact and readable in the drawer. Set question-only `reason` to null and `canContinue` false for both new kinds. Continue returns the existing 409 `not_a_question` even with authority.

* For bind refusal with no correlated report, preserve existing live or confirmed-park answerability. For other RunnerSync cases allow this only if the effective reason is **not** `runner_sync_lease_busy` and the server's Decide handoff starts with `Runner sync blocked (<same reason>):`. Show the prerequisite repair or admission wait and label manual input **Request fresh report**.
* Otherwise, including ReportCompleted, set `canAnswer=false` and explain why. Hide the answer form and generic Retry suggestion. The [standing sync rule](../../orchestration-loop.md#standing-operating-rules) supersedes historical instructions to reply solely for lease contention. Keep the ordinary Reply endpoint, round, delivery and park guards unchanged.

### D-3. Age the task independently

Add positive integer `Delegation:BlockedWarningMinutes` and `Delegation:BlockedErrorMinutes` with defaults **60** and **360**. Follow DispatchHeld's existing startup validator, requiring Error strictly above Warning. These values leave a gap between a routine short answer and a forgotten wait. They are independent of the 30/180 SeatIdle settings.

Evaluate every current non-specialist Blocked task once per feed read, including questions, sync, completed, pre-dispatch, quota, routing and merge conflict. Use the current Blocked event or its Conflicted equivalent. If none is trustworthy, retain the primary row's legacy display fallback but never synthesize an age from creation, dispatch, CompletedAt, a Check, a warning or seat idle time. Future stamps have age zero.

With `age = max(0, nowUtc - block.At)`, emit **one additional** BlockedAged row at age ≥ Warning, promoted in place to Error at age ≥ Error. Compare full durations before formatting whole minutes. Keep `SinceUtc = block.At`, `blocked-aged:{taskId:N}:{eventId:N}`, task identity, kind, age, crossed threshold and “role ceiling paused while Blocked”. OpenDrawer only. This deliberate second condition preserves a Critical question and its answer actions. A severity floor filters after the census. Both kinds contribute to Open, neither adds a card decision. No 24-hour cutoff, persisted incident or ping. Leaving Blocked removes both conditions on the next read. A later block gets its own event and age.

### D-4. Charge elapsed time outside Blocked

Use the existing event ledger and `IX_AgentTaskEvents_AgentTaskId_At`. A new counter would require migration, backfill and a writer on the Reply path. Counting through the wait would penalize an unanswered question. Moving DispatchedAt would also corrupt dispatch identity, delivery and cost windows.

* For each current dispatch, take only its events in `[DispatchedAt, now]`, ordered by At then ID. Open a pause on Blocked or Conflicted. Repeated entries while paused, including a merge helper restating Conflicted, do not add overlapping time. Close on the first accepted blocked-answer Replied. Recognize `BlockedQuestion.IsBlockedAnswer` including legacy text, stripping the one optional `BlockedNote.RepliedContinuePrefix` before matching. Ignore overlay replies, checks, warnings, refinements, stray closes and negative intervals. A released-seat acceptance pending requeue keeps the task Blocked. Its next attempt has a new dispatch and starts at zero. Never transfer paused time across attempts.
* For open tasks charge `max(0, now - DispatchedAt - sum(closed pauses))`. Pair complete intervals only. Missing or inconsistent history earns no invented credit. While status is Blocked the sweep and scheduled Checks still skip it. Suppress active deadline previews on a Blocked detail probe. Model 94914cdf with a synthetic dispatch at 13:45Z, block 14:45Z, Reply next day 19:17:08Z and sweep 19:17:09Z. That gives **60m01s charged** and **28h32m08s paused**. The 240-minute ceiling still has 179m59s. A prior genuine breach stays a breach.
* Give `TaskDeadlinePolicy` one elapsed calculation shared with `CeilingHoldFacts`. Keep raw wall age for the cheap early-out and phase cap. Use charged time for ceiling fraction, 80% preview, breach, held decision, 720-minute cap, caller Continue/Extend and authenticated operator extension. Preserve the resolved bound including short Review, requested and rearmed values. A Working ceiling hold continues to count. Preserve boot detection, heartbeat, provider waits, phase precedence, API recovery, generation and transcript checks. Leave PastExpectedIdle and the Check/completion header's latest-turn clock alone.
* Append the paused duration and explicit exclusion policy to the ceiling verdict summary, idle failure, Held event and hold guidance. Retain the existing `N-minute ceiling for role …` phrase. Derive any boot summary's ceiling crossing from the same bound and charged time. A live check or Overdue preview consumes the same verdict. A ceiling still causes no kill, retry or escalation.

Add one narrow, cancellable `ITaskDeadlineStore` batch read for task ID, event ID, type, time and just the reply discriminator needed above. Filter to resumed candidates (current dispatch and RepliedAtSequence or current RepliedAt), never load InputBody. No extra query for an empty set. Group once per open sweep and open attention pass. Use the same reader with a singleton for standalone checks, detail and the typed decision store. Pass the computed pause to the policy and hold description. Reuse it within the same task snapshot. If the existing post-pull or locked reload sees a changed revision, a concurrent accepted Reply may have added a pause. Discard that evaluation and let the next sweep use the new facts. Keep the existing attempt/session and concurrency fences. No cross-tick cache, per-event query or new background job.

## Known issues

* This changes no waiting session. With parking disabled there is **no automatic release deadline**. With the existing gates enabled only proven publication and conditional release can park a seat. Reply can resume work, and explicit cancellation or normal settlement retains its existing release path. Neither age threshold frees a seat. See [CARD-1083](../../session-runtime-invariants.md).
* Event wording is a compatibility contract for old rows. Keep fixtures from the historical and current writers. An additional Conflicted event can refresh the displayed latest conflict age, while the continuous pause counts once. Independent feed reads can straddle a Reply or a sample refresh. The next projection replaces the old view.
* Scope ends at attention, task detail, Continue eligibility and the ceiling. `BuildParentNoteAsync` still uses `BlockedNote.IsQuestionBlock` (blank FailureReason) and can include question wording in a separate settlement note. Preserve frozen note content, CARD-1082 repair and card-level Home policy.
* An outside writer can invalidate an admitted worktree or receipt. Such writes are [unsupported](../../project-context.md#threat-model-operator-decision-2026-11-29). Check owned paths once at admission. Repeated Git, hash or path checks would add unnecessary complexity.

## Implementation slices

Use two committed slice groups, tests first and then the implementation. Push each meaningful commit. Build once per server SHA and use the exact same roster for green. No production edits in this Plan task.

### S1 — Failing examples

Two new classes under `tests/Antiphon.Tests/Application/`, namespace `Antiphon.Tests.Application`, Integration. One TUnit result per method below. Seed the minimum persisted facts directly. Use existing GET service calls, `TaskCeilingHarness`, `InMemoryTaskDeadlineStore` and fake time. Assert new kinds via serialized names or `ToString()`, bind settings through configuration, and keep red tests independent of new symbols. Each method needs a failure on the old behavior.

| ID | Class and method | Required observation |
|---|---|---|
| V-1 | `C1081BlockedProjectionTests.SyncReport` | Historical done + lease busy and current refused sync with a full own-ref tip. Feed, detail and Continue agree. Only a matching occupying seat raises Warning. Verify unknown and non-occupying cases, title, actions and no question notification candidate. |
| V-2 | `C1081BlockedProjectionTests.ReportEvidence` | Generic done is Info. Cover stale/malformed evidence, wrong ref or attempt, effective progress warning without RemoteSync, unmarked successful candidate, unconfirmed bind recovery and terminal Pending debt. A fresh asked event after Reply wins over retained done. |
| V-3 | `C1081BlockedProjectionTests.AgeThresholds` | At one tick below and exactly 60/360 min, promotion keeps the key and question. Include no seat, old and future timestamps, missing event, routing group, conflict, specialist, severity filtering, removal on Reply and a new round. |
| V-4 | `C1081BlockedProjectionTests.ConfiguredAge` | Custom 2/5 minutes via the existing options registration. Reject nonpositive, equal and reversed values. Preserve quota, cost and inspection handling. |
| V-5 | `C1081BlockedCeilingTests.ResumeAfterLongBlock` | Actual live Reply using the 94914cdf timeline above. Sweep a second later sees no failure or hold. No stop, new attempt, dispatch rewrite or scheduled Check while Blocked. |
| V-6 | `C1081BlockedCeilingTests.MultipleRounds` | Preserve prior work across ordinary, legacy and authority replies. Exclude overlays, duplicate openings, incomplete pairs and previous attempts. Check exact preview and breach boundaries against the same charged elapsed value. |
| V-7 | `C1081BlockedCeilingTests.HoldAndRearm` | Working after a long block reaches the charged bound. Assert Held text, hold DTO, typed rearm, cap and operator extension. A genuinely overdue phase still wins and boot remains detection only. |
| V-8 | `C1081BlockedCeilingTests.IdleAfterPause` | At a real charged breach the confirmed idle path still fails with the pause stated. Uncertain observation defers. Include Reply during pull and avoid reusing obsolete pause facts. |
| V-9 | `client/src/features/attention/attentionVisuals.test.ts` and `client/src/features/delegations/BlockedQuestionCard.test.tsx` | Two Vitest cases named `C1081_visuals` and `C1081_drawer`. Assert three drawable kinds, target, age/key and buckets, readable retained report, no human-answer controls for completed-only, explicit recovery and genuine question controls. Use typed wire fixtures compatible with the pre-change unions for red. |

### S2 — Implement and document

Paths here are relative to `server/` except where the repository root is explicit.

| Work | Files | Direct tests |
|---|---|---|
| Shared evidence and classification, delete the duplicate classifier | `Application/Dtos/AgentTaskDtos.cs`, `Application/Services/BlockedContextBuilder.cs`, `Application/Interfaces/IAttentionStore.cs`, `Infrastructure/Data/{AgentTaskStore,AgentTaskReplyStore,AttentionStore.Feed}.cs`. Preserve the existing Continue caller in `Application/Services/AgentTaskReplyService.cs`. | V-1, V-2 |
| Blocked projections, key, seat and age handling | `Application/Dtos/AttentionDtos.cs`, `Application/Services/AttentionService.cs` and `AttentionService.Seats.cs`, `Application/Settings/DelegationSettings.cs` including validator. Reuse `DelegationSettingsRegistration`. | V-1–4 |
| Pause query and elapsed calculation | `Application/Interfaces/{ITaskDeadlineStore,IAgentTaskCeilingDecisionStore}.cs`, `Infrastructure/Data/{TaskDeadlineStore,AgentTaskCeilingDecisionStore}.cs`, `Application/Services/TaskDeadlinePolicy.cs`, `tests/Antiphon.Tests/TestHelpers/Ports/InMemoryTaskDeadlineStore.cs` from repository root. Keep EF in Persistence. | V-5–8 |
| Apply charged time everywhere it decides a role deadline | Under `Application/Services/`, `AgentTaskDispatcher.cs`, `AgentTaskDispatcher.CeilingHold.cs`, `CeilingHoldFacts.cs`, `AgentTaskReplyService.CeilingHold.cs`, `AttentionService.cs` including `BootStallItem`, `DelegateCheckProbe.cs`. Reuse `ICeilingHoldFactsStore.Deadlines` in task detail. | V-5–8 |
| Client and operating contract | From repository root, `client/src/api/{agentTasks,attention}.ts`, `client/src/features/attention/attentionVisuals.ts` and its test's kind list, `client/src/features/delegations/BlockedQuestionCard.tsx` in both variants. Update `docs/ops-http.md`, `docs/session-runtime-invariants.md` ceiling section and the outdated general deadline sentence in `docs/orchestration-loop.md` §4. | V-9, V-1–8 |

The store addition keeps one interval rule for sweep, preview, Check, hold and typed Reply. Removing it would duplicate the event query or let policy depend on EF. Search `server/`, `tests/` and `client/src/` again for `ClassifyBlocked`, `BlockedContextBuilder.Classify`, `TaskDeadlinePolicy.EvaluateAsync` and `CeilingHoldFacts.Rearm` at review. Expect no old classifier and no independent dispatch subtraction for a ceiling. Preserve the unchanged phase arithmetic.

## Existing tests affected

[CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) against proposed paths in [the impact table](../../../tests/impacted-classes.json) selects `contracts` → `ContractSnapshotTests`, `attention-action-contract` → `UnmarkedWaitingContractTests`, and `statement-budgets` → `DelegationDispatchRecoveryBoundaryTests/C1149_C1150_Statement_budgets`. No migration, new route, operation label or remote script change. Keep existing statement budgets and serialized timeline shape. Re-resolve the actual range for rc, including layering, dispatcher composition and indirect dependencies. These are impact references outside the ordinary roster.

Preserve `AttentionServiceTests`, `AgentTaskDetailBlockedContextTests`, `BlockedReplyReportRetentionTests.Question_after_reply_is_the_question_on_every_surface`, `RunnerTaskSettlementTests` (especially C1113 and C1082), `BlockedTaskNotifierTests`, `BlockedSeatEscalationNotifierTests`, `SeatOccupancyAttentionTests`, `TaskDeadlinePolicyTests`, `AgentTaskOverdueDeadlineTests`, `TaskCeilingHoldTests` and `TaskCeilingControlTests`. Check assertions selecting a single row by task ID for an aged seed. Preserve the primary assertion by kind and check the new age row separately if one is affected. No broad test invocation.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards) and [R1–R11](../../test-performance-standards.md). No product build or test during Plan. Four independent Code invocations. Typical charge is 10 + 3 + 10 + 3 = **26 minutes**, excluding admission. One cold server build at most on the same worktree, then native incremental reuse at the green SHA. The two server classes share the same build and test host per SHA.

* **Server Integration, CP-1/3.** `Antiphon.Tests` → Server → linked Core and Persistence, with existing runner contracts, GitOperations and tooling references. No graph changes. Wider consumers and contract/E2E checks stay with rc. [CARD-2605 measurements](2026-12-21-card-2605-two-parent-merge-publication-plan.md#measurements-and-bounds), Dec 18–21, Debian 12, 24 CPUs, load 2.61–56.01, analyzers off. Build p95 774.51 s (301). Driver p95 148.49 s and paired p95 877.47 s (91 green 6–12-result rows, median pair 547.74 s, p95 run `20261220-005420-72c5`, `5c6aae3a5840d11c6b3de877b9db83ac82b5050b`). Build/driver slot waits p95 60/120 s. Allow 26 min shared row/build limit, driver target 5 min, execution cap 30 min and wall 36 min with admission.
* **Server phases.** Allow 8 min build and 120 s driver. Share TestDbFixture PostgreSQL once per session, 10 s container/readiness and 15 s migration/template. Allow 20 s discovery, 15 s schema clones and seed, 35 s bodies (≤1 s in memory, 2–5 s warm integration, 12 s first), 10 s teardown and 15 s driver overhead. Isolate each database case by schema. No AppHost, web host, fresh-start subject, Git CLI, real runner, model or channel. Use fake time and the harness pull seam for all thresholds, pauses and races. No sleeps or timing assertions.
* **Client Vitest, CP-2/4.** [CARD-2601 measurements](2026-12-18-card-2601-plan.md#performance-budget), Debian 12, 24 CPUs, load 4.3–61.8, 24 gated commands with median 91 s and p95 193 s (`20261217-015609-d8b9`, `0cc1296c5b20cd9cb5f18d6a4a28b0fcfeb54963`). Admission p95 390 s. Allow 7 min execution and 20 min wall. Budget 40 s dependency setup, 110 s typecheck/lint, 25 s transforms and jsdom, <1 s per case and 3 s cleanup. Shared module setup, isolated renders with mocked API. No DB phases.
* **Measurement.** Zero child starts per test in setup, product and teardown on both OSes. Count launchers, build and host once per row, about 6–8 client tool/worker starts (up to 5 s on slow Windows). Treat estimates and phase splits as provisional under CARD-1081/1404. The measured proxies above justify roughly 2× p95 limits. The runner couples build and row overrides. Keep existing per-test guards. Collect red, green and up to three comparable rc observations per OS without extra runs. TestDesign refines the costs. Retain per-case names, category, SHA, host/load, driver, slot waits, phases, TRX, Vitest log and bounded DB, file, HTTP and process spans under ignored `.antiphon/checkpoints/<run-id>/`. Record unknown phases and remainder separately. For any selection, row, batch or run forecast or observed above 30 min, send timings to the orchestrator for Debug before repetition.

### Checkpoints

Proposed closed roster for **TestDesign** to finalize with its verification design. All rows use the Any lane. The runner defaults and session-runner catalogue were read. No host pin or OS flag. The two class prefixes and the `C1081_` client names have no collisions at base. Confirm the exact fresh TRX and verbose client names. Run from pushed clean HEAD, one foreground invocation per row. CP-1 and CP-2 expect assertion failures. Empty selection, build, fixture, typecheck or lint failure is never red evidence. For green substitute CP-3 and CP-4 respectively.

```sh
plan=docs/superpowers/plans/2026-12-23-card-1081-blocked-task-clock-plan.md
scripts/antiphon checkpoints run --plan "$plan" --rows CP-1 --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 26m --total-timeout 30m --hard-wall-timeout 36m
scripts/antiphon checkpoints run --plan "$plan" --rows CP-2 --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 7m --total-timeout 7m --hard-wall-timeout 20m --total-timeout-override-reason "CARD-1081 one client row at twice measured proxy p95"
```

Rows take their own build slots. On exit 75 continue `scripts/antiphon checkpoints wait --run <run-id>` to terminal. Exit 4 means unrun. Preserve each unedited CHECKPOINT line and client exit footer. TestDesign must preserve the test counts or update this table and costs together.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c1081-red/` | blocked-server-red | `/*/Antiphon.Tests.Application/(C1081BlockedProjectionTests*)\|(C1081BlockedCeilingTests*)/*` | V-1–8 | 8 executed, 8 intended assertion failures, 0 skipped | 8 | 10 |
| CP-2 | S1 | n/a | blocked-client-red | `pwsh -NoProfile -File scripts/test-client.ps1 -TypecheckProject client/tsconfig.app.json -LintPath client/src/features src/features/attention/attentionVisuals.test.ts src/features/delegations/BlockedQuestionCard.test.tsx -t C1081_ --reporter=verbose` | V-9 | 2 selected, 2 intended assertion failures, exit 1 | n/a | 3 |
| CP-3 | S2 | `tests/Antiphon.Tests -> bin-c1081-green/` | blocked-server-green | `/*/Antiphon.Tests.Application/(C1081BlockedProjectionTests*)\|(C1081BlockedCeilingTests*)/*` | V-1–8 | same 8 passed, 0 failed or skipped | 8 | 10 |
| CP-4 | S2 | n/a | blocked-client-green | `pwsh -NoProfile -File scripts/test-client.ps1 -TypecheckProject client/tsconfig.app.json -LintPath client/src/features src/features/attention/attentionVisuals.test.ts src/features/delegations/BlockedQuestionCard.test.tsx -t C1081_ --reporter=verbose` | V-9 | same 2 selected and passed, exit 0 | n/a | 3 |
