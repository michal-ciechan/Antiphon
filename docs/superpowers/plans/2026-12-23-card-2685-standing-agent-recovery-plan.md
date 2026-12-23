# CARD-2685 · Start a new conversation on the same standing agent when its native file is missing

**An ordinary manual Start opens a new conversation on the same agent record when its current conversation is held because the provider file is missing.** Never-attempted Pending input moves to the new conversation once, in order. Input whose delivery is uncertain stays on the old conversation as it is. It is not resent, not deleted, and it no longer blocks the Start. The response, the incident and one alert say that this is a new conversation, and why. There is no backup, no restore, no second agent record and no schema change.

**Replanned 2026-12-23** (S2 and S3 only) after an operator decision: *"Fine to let go conversations after 30 days, we should be able to successfully start new ones if existing missing."* The earlier S2/S3 were a successor-link migration, a reason-bound recovery request, an actor audit, retention exemptions for linked history and a client confirmation flow. They are dropped below. Each drop says what breaks without it. S1 is unchanged and is in review on `feat/card-task-90cad5c3`. Its status under the new goal is under [S1 status](#s1-status-under-the-new-goal).

Basis • [CARD-2683 part B](../../investigations/2026-12-23-card-2683-standing-agent-recovery-detect-failed-always-on-agents-recover-without-a-second-record-back-up-native-conversations-hotfix-activation.md#b--same-agent-recovery-and-authority), the [standing-agent runbook](../../incident-runbook-standing-agent-recovery.md) (CARD-2684, merged into this branch from `origin/master` at `2dec467139fd217584dbcb82e860ffb615760757`) and code at that merge. Line links are to this branch.

## Ground truth

| The card or the old plan assumed | What the code does | Consequence |
|---|---|---|
| A missing native file needs a replacement agent. | [Manual Fresh](../../../server/Application/Services/AgentControlService.cs#L770) already creates a new session ID stamped to the same agent. It keeps the agent's model, schedules and bindings, and [AcceptAsync](../../../server/Application/Services/AgentControlService.cs#L947) moves the pointer. | Reuse Fresh. No new record and no new route. |
| A plain Start on a held agent can start it. | [Start refuses any held agent](../../../server/Application/Services/AgentControlService.cs#L238) with 409 `standing_continuity_held` unless the body says fresh, select or retry. The [same check runs under the reservation](../../../server/Application/Services/AgentControlService.cs#L637). The UI Start button sends `{remoteControl, fresh:false}` ([AgentCliModal.tsx](../../../client/src/features/agents/AgentCliModal.tsx#L41)), so it gets the 409 today. | S2 changes both checks for one hold reason only. Once the server changes, the client needs no change. |
| "Missing" may mean temporarily unreadable or on another runner. | The hold is placed only when a **resume of the same session ID** fails and the provider says the conversation does not exist: Claude's `No conversation found with session ID:` or Herdr's native-missing problem type. A failure classified as infrastructure is excluded ([AgentSessionService.cs#L830-L846](../../../server/Application/Services/AgentSessionService.cs#L830)). Runner unreachable, transport loss and Grok storage I/O all go to the ordinary retry ladder and never to this hold. A resume launches on the session's **own recorded runner** (`session.RunnerId`, [AgentSessionService.cs#L588](../../../server/Application/Services/AgentSessionService.cs#L588)). The agent's current binding is not used, so a moved binding cannot make a file look missing. The supervisor then [holds rather than retrying](../../../server/Application/Services/AgentSupervisorService.cs#L316). | The hold already is the "confirmed missing" evidence. S2 adds no second probe. The remaining false positive is a provider home that is mis-pointed on the right runner (Known issues). |
| Automatic Fresh already covers this. | The supervisor's bounded automatic Fresh [excludes `ContinuityUnavailable`](../../../server/Application/Services/StandingRestartEscalationPolicy.cs#L23). It is spent once per episode and has its own alert and refusal ladder ([AgentSupervisorService.cs#L566-L620](../../../server/Application/Services/AgentSupervisorService.cs#L566)). | D-1 keeps this unchanged. |
| Pending input moves exactly once and in order. | [The switch query](../../../server/Infrastructure/Data/AgentControlStore.cs#L130) orders non-rules Pending by Sequence, then ID. AcceptAsync reparents those same rows with consecutive target sequences in the reservation transaction, under the source and target queue locks. The commit happens before enqueue. | Already true. S2 keeps it and only changes which rows block. |
| An uncertain Sent row blocks Fresh. | [The switch veto](../../../server/Application/Services/AgentControlService.cs#L689) refuses 409 `standing_resume_delivery_pending` for any unresolved Sent row (attempts > 0, null verdict) and for any Pending row that is not never-attempted. The only disposition is the operator-only [abandon route](../../../server/Application/Services/SessionMessageQueueService.Abandon.cs#L16). On 2026-12-23 row 515 blocked the school-revision agent this way, and the workaround was a second agent ([runbook §3](../../incident-runbook-standing-agent-recovery.md#3-worked-example-2026-12-23)). | S2 lifts the veto **only** for a native-missing hold on the current pointer. Other switches keep it. |
| The uncertain row stays visible. | `GET /api/sessions/{id}/messages` lists Sent rows with null verdict and attempts > 0 as `deliveryUnconfirmed: true` ([SessionMessageQueueStore.Queue.cs#L448](../../../server/Infrastructure/Data/SessionMessageQueueStore.Queue.cs#L448)). Queue retention removes Sent and Canceled rows 30 days after `CreatedAt` ([DataRetentionStore.cs#L156](../../../server/Infrastructure/Data/DataRetentionStore.cs#L156)). That is independent of which conversation is current, unless S1 lands. | The row stays readable against the old session until ordinary retention, which matches the operator's 30 days. The one-time notice carries its ID. |
| The owner can be told. | There is no owner-addressed channel. Alerts persist and route by channel `alertMinSeverity` ([ChannelAlertRouter.cs](../../../server/Application/Services/ChannelAlertRouter.cs)). The supervisor already raises one deduplicated alert per incident ([AgentSupervisorService.cs#L779](../../../server/Application/Services/AgentSupervisorService.cs#L779)). `AgentControlService` holds an optional `IServiceScopeFactory`. | One alert keyed on the new incident ID, raised after commit. Routing to zero channels is an existing gap (Known issues). |
| The Start response can say what happened. | Start returns `AgentDetailDto` ([AgentEndpoints.cs#L142](../../../server/Api/Endpoints/AgentEndpoints.cs#L142)). It has no notice field. [ContractSnapshotTests](../../../tests/Antiphon.E2E/ContractSnapshotTests.cs) does not snapshot agent detail. | Add one optional trailing `StartNotice`, null except on this path. |

## Decisions

### D-1 · One ordinary manual Start, not automatic supervision

The new conversation is opened by a manual `POST /api/agents/{id}/start`, either `{}` or `{"fresh":true}`, while the supervision state holds `NativeSessionMissing` on the agent's current `persistentSessionId`. The UI Start button, the recovery panel's "Start fresh" and orchestrators all reach it unchanged. The supervisor keeps holding. An AlwaysOn agent with a missing file stays down, with its existing attention item, until somebody presses Start.

**How this avoids a temporary or wrong-runner miss.** The admission evidence is the existing hold. It exists only after a resume of that exact ID ran on the session's own runner and the provider reported the conversation absent, with infrastructure failures excluded (see the ground truth). S2 re-reads the hold under the reservation lock and requires the reason and the current pointer to match. A hold cleared by a retry, moved to another session or replaced by another reason does not qualify. If someone suspects a transient cause, `{"retryContinuity":true}` remains the same-ID path. The old session row is kept and is still selectable with `resumeSessionId` if the file comes back.

**Rejected: automatic Fresh when the file is confirmed missing.** The classification is a text match on the provider's own output. A provider home mis-pointed fleet-wide (an image or environment change on a runner) prints the same text. Automatic recovery would then open new conversations for every affected AlwaysOn agent and move their Pending input before anyone looks. It would also need changes to `CanReserve`, the spent-once allowance, the refusal and alert ladder, and the supervisor tests. A manual Start costs one click and still meets "start must succeed".

**Rejected: a reason- or episode-bound recovery request (old D-2).** The server decides from its own locked state, so there is no caller consent to bind. A stale client cannot pick the wrong episode because it supplies none.

### D-2 · Uncertain input stays behind, does not block and is not resent

On this path only, the switch veto is lifted. In the reservation, partition the source queue once with the existing queries:

* **Moves:** never-attempted, non-rules Pending (`StandingQueueSwitchPolicy.NeverAttempted`), in the existing Sequence/ID order, through the existing AcceptAsync loop. The existing ownership proof for a non-empty move still runs (`standing_resume_not_owned` / `owner_unproven`). Producer-bound rows move exactly as manual Fresh moves them today.
* **Stays on the old session, untouched:** every unresolved Sent row, and every Pending row with any delivery evidence. Its old conversation can never confirm it. Moving it would resend it into a conversation that never saw the original. Leaving its fields alone keeps the evidence honest: status, attempts, verdict, baseline and generation stay as they are. Nothing is cancelled, deleted or typed. A row with attempts still Pending is at rest on a dead session. Typing needs a live adapter for that session, and only a later `resumeSessionId` of the old conversation would try it again, in its own conversation.

All other switches keep the veto unchanged: selection of another ID, Fresh on any other hold or with no hold, and supervised automatic Fresh. **Rejected:** lifting it for every Fresh. That would discard the CARD-1591/C466 protection where history is intact.

**Abandon route.** `POST /api/sessions/{id}/messages/{messageId}/abandon` stays operator-only and unchanged. It is no longer a precondition for this Start. It remains the operator's optional way to record a disposition for a left-behind row: it becomes Canceled with a null verdict and an audit. It is still required before other switches. Pending `DELETE` is unchanged. **Destructive fence releases stay operator-only.** Start never releases a workspace reservation. The launch worker still refuses an overlapping fence after commit (`workspace_reserved`).

### D-3 · Say it once, plainly

Build one notice string in the reservation, for example:

> New conversation `<C>` on this agent: the provider could not find conversation `<B>` (NativeSessionMissing, held `<heldAt:O>`). Moved `<n>` pending message(s) in order. Left on `<B>`, not resent and not deleted: unconfirmed `[<ids>]`.

The list part reads `none` when nothing is left behind. Use it three times:

1. **Response.** `AgentDetailDto.StartNotice` (new optional trailing `string?`, default null) is set only by this Start.
2. **Incident.** Append the notice to the existing `StandingFreshSelected` incident text, in the same transaction, clipped to `AgentIncident.MessageMaxLength`. Keep the prefix `Accepted explicit fresh conversation: B -> C; launch queued.` Kind and Info severity are unchanged. Because the incident commits with the switch, there is exactly one per accepted switch.
3. **Owner.** After the reservation commits and the queue locks are released, raise one Warning `AlertRaise` with `Source: "agent-control"`, `Title: "StandingNativeMissingNewConversation"`, the notice as `Detail`, the agent and new session IDs, and `DedupKey: "agent-control:native-missing:{agentId:N}:{incidentId:N}"`. Resolve `IAlertService` from the existing `_scopeFactory` and skip it when absent, as [AgentSessionLaunchQueue](../../../server/Application/Services/AgentSessionLaunchQueue.cs#L176) does. A replayed Start finds the agent live or launch-owned and the hold cleared, so it writes nothing and raises nothing. That is the "once".

If the notice is clipped, the full left-behind list is still in `GET /api/sessions/{B}/messages`. No new incident kind, enum value, audit row or table.

### D-4 · Card work still settles first

On this path a queued or current card refuses with the existing `standing_resume_card_work_pending`, before any spawn, and the hold is unchanged. Today `{"fresh":true}` with a card spawns the card. That moves the pointer to the card session and does not clear the hold ([runbook §2 table](../../incident-runbook-standing-agent-recovery.md#2-decide)). That would leave the agent with no plain conversation and a stale hold. **Rejected:** letting plain Start spawn the card.

### D-5 · Defaults stated for this plan

* **D-5a.** No client change. The existing buttons now succeed. Rendering `startNotice` in the UI is optional follow-up work.
* **D-5b.** No in-flight-work or runner-liveness check is added to this path. Manual Fresh does not have those checks today. The held source is terminal, and the launch worker owns overlap.
* **D-5c.** No actor attribution. Start has none today. The incident and the alert carry agent, old, new, reason, time, count and IDs.
* **D-5d.** S1 is not needed for this goal (next section). **Decided 2026-12-23 (TestDesign brief): S1 is dropped and will not land.** `feat/card-task-90cad5c3` is not landed; PC-1, CP-1 and CP-2 are withdrawn and S2 is verified without it.

### Dropped from the old S2/S3, and what breaks without each

| Dropped | What breaks without it | Verdict |
|---|---|---|
| `AgentSession.SupersededBySessionId` migration (old S2) | No durable B→C link once the incident is pruned. The incident text and the alert carry B→C. | Acceptable under the 30-day decision. |
| Linked-history retention exemption | B's transcript expires at the ordinary 7 days, its row at 90 days and its queue rows at 30 days. | That is the operator's decision. |
| Stamping an unstamped legacy source | An unstamped legacy B can drop out of `GET /api/agents/{id}/sessions` once the pointer moves. It stays readable by the ID in the notice. | Acceptable. Today's manual Fresh behaves the same. |
| `recovery` request object, reason, hold-instant binding, actor resolution | Nothing. The server decides from locked state (D-1). | Removed. |
| `ToolInvocation` audit row | No permanent record beyond incident and alert retention. | Acceptable. |
| `CanTransfer` producer filter on this path | Producer-bound never-attempted Pending moves exactly as manual Fresh moves it today. | Unchanged behaviour. |
| In-flight, runner-liveness and admission additions (old D-3) | Same as manual Fresh today (D-5b). | Unchanged behaviour. |
| Client reason/confirmation flow and its three tests | None once the server accepts a plain Start. | Removed (D-5a). |
| Lost-enqueue, race and receipt witnesses (old V-9 to V-11) | The commit-before-enqueue gap is unchanged existing behaviour. Existing switch concurrency tests cover it. | Not re-tested here. |

## S1 status under the new goal

S1 (`C2685_KeepUncertain`, retention of an unresolved Sent attempt on the **current** standing conversation) **is not needed for this goal.** Its reason was that retention could silently delete the blocker and so silently unblock Fresh. On the native-missing path the blocker is gone. After the switch the old session is no longer current, so S1 would not protect the left-behind row anyway.

* **Without S1:** an unconfirmed Sent row older than 30 days on the current conversation can be pruned before anyone presses Start. The notice then does not list it. For the switches that keep the veto, retention could remove a blocker. Both match "fine to let go after 30 days".
* **With S1:** such a row survives until a Start, so the notice names it. It then ages out normally on the old session.
* S1 does not interact with S2 (different files: `DataRetentionStore`/`DataRetentionService` versus `AgentControlService`). **Recommendation:** close S1 without landing. **Accepted (D-5d): S1 will not land.** This plan leaves S1's text, rows and control as they were.

## Landable slices

Land in order. Each code slice is a pushed failing witness, then a pushed repair. Land only the green pair. This dispatch writes the plan and a runbook note only.

### S1 · Preserve the blocker (dropped by D-5d, will not land; text kept for history)

* **S1-red / V-1.** In `tests/Antiphon.Server.DataRetention.Tests/Application/DataRetentionServiceTests.cs` add `C2685_KeepUncertain`. With the real prune pass and an aged current standing session, seed a 40-day-old unkeyed System Sent attempt and old Pending, confirmed, zero-attempt and operator-canceled controls. Expect the uncertain ID to disappear on base. Verify a stamped and a pointer-only current agent, a non-standing control, then normal pruning after disposition.
* **S1-green.** Change only the eligibility in `server/Infrastructure/Data/DataRetentionStore.cs` and document the exclusion in `server/Application/Services/DataRetentionService.cs`. Keep resolved and unrelated cleanup working.

### S2 · Native-missing Start opens a new conversation

* **S2-red.** Add `tests/Antiphon.Tests/Application/C2685NativeMissingStartTests.cs` (namespace `Antiphon.Tests.Application`). Use `StandingRecoveryFixture` with `SeedAsync(held: true)`. That fixture holds `NativeSessionMissing` on B, which is the current pointer. Register a recording `IAlertService` through the fixture's `configureServices`. Read `StartNotice` by reflection or JSON so red compiles. Methods:
  * `C2685_NativeMissingStart` with `[Arguments("plain")]` and `[Arguments("fresh")]`. Seed on B: unresolved Sent 515 (System, attempts 1, baseline 0, null verdict); one Pending row with attempts 1; three never-attempted Pending rows at sequences 662, 524 and 523, inserted in that order with IDs independent of sort order; one rules-refresh row. Send `new()` or `new(Fresh: true)`. Base: plain gives 409 `standing_continuity_held`, and fresh gives 409 `standing_resume_delivery_pending`. Expect:
    * the same agent, with a new pointer C distinct from A and B;
    * the hold cleared;
    * on C, the three rows in source order [523, 524, 662] with the same IDs and bodies;
    * 515 and the attempted Pending row byte-identical on B;
    * no input typed for 515;
    * `StartNotice` naming C, B, `NativeSessionMissing`, count 3, 515 and the attempted Pending ID;
    * one `StandingFreshSelected` incident that keeps the old prefix and contains the notice;
    * exactly one recorded alert with that dedup key;
    * a second plain Start that adds no session, incident or alert.
  * `C2685_OnlyNativeMissingLifts`. Each case is a separate seed, all with 515 on the source. All pass on base. They are the scope witnesses for the controls:
    1. Fresh with no hold gives 409 `standing_resume_delivery_pending`.
    2. Fresh with the hold moved to A while the pointer is B: refused with `standing_resume_delivery_pending`.
    3. Plain Start with the hold moved to A while the pointer is B: refused with `standing_continuity_held`.
    4. Fresh with the reason rewritten to `RepeatedResumeFailure` on B gives 409 `standing_resume_delivery_pending`.
    5. `StartAsync(new(), automatic: true)` on the native hold gives 409 `standing_continuity_held`.

    Each refusal leaves zero new sessions, an unchanged pointer, an unchanged hold, 515 unchanged and no alert.
  * `C2685_NativeMissingCardRefuses`. Native hold with an assigned, queued card. A plain Start gives 409 `standing_resume_card_work_pending`. Base gives `standing_continuity_held`. Also expect zero spawn entries (the TestDesign seam), an unchanged hold and no new session.
* **S2-green.** Make these changes:
  * `server/Application/Services/AgentControlService.cs`:
    * In `StartCoreAsync`, a manual request (`!automatic && !request.CapacityRecovery && compactionRecoveryId is null`) that is plain or `Fresh` takes the native-missing path when the observed hold has reason `NativeSessionMissing` and `ContinuitySessionId` equals the current pointer. That path passes `fresh: true` and a `nativeMissing` flag into `StartInteractiveSessionAsync`. Add the flag to the card refusal at L330.
    * In the reservation, require the locked `intent` to still match. A plain request that no longer matches gets 409 `standing_resume_current_changed`. A `Fresh` request that no longer matches falls back to the ordinary Fresh rules.
    * When the locked state matches, skip only the delivery veto: move the never-attempted rows and leave the rest.
    * Build the notice and append it to the incident in `AcceptAsync`. After the queue locks are released, raise the alert and return `dto with { StartNotice = notice }`.
  * `server/Application/Dtos/AgentDtos.cs`: add the trailing `string? StartNotice = null` to `AgentDetailDto`.
  * In the same green commit, apply the R-1 edits.

  No store, entity, migration, endpoint or client change. Respect the [architecture boundaries](../../architecture-principles.md): the alert goes through the existing interface, and there is no new service.

### S3 · Documentation of the shipped behaviour (text only, no checkpoint)

After S2-green, in the same Code task:

* Update `docs/antiphon-api.md` (start route: the native-missing plain Start, and `startNotice`).
* Update `docs/ops-http.md` (standing-continuity paragraph).
* Update `docs/session-runtime-invariants.md` (Standing conversation continuity: the veto exception and the left-behind rows).
* Replace the **Pending CARD-2685 S2** notes in `docs/incident-runbook-standing-agent-recovery.md` with final text, recording the landed S2 SHA for the activation check.

Review reads the text against the S2 diff.

## Existing tests affected

**R-1 (edit in S2-green; contract change, not loosening).**

* `StandingContinuityRecoveryTests.Missing_native_target_holds_after_one_resume_without_create`: its last line expects a plain Start on the native hold to throw `standing_continuity_held`. Replace that line with the new contract: the plain Start is accepted, and its `PersistentSessionId` is neither A nor B. Keep every hold-placement assertion above it.
* `StandingSessionQueueSwitchTests.Any_prior_delivery_evidence_refuses_switch_and_fresh`: its fresh arm seeds the native hold. Seed `held: !fresh`, so Fresh proves the veto with no hold. For the fresh arm, assert `ContinuityHeldAt` is null; the selection arm keeps not-null. All nine evidence stamps and the other assertions stay.

**R-2 (run unchanged in CP-3/CP-4).**

* `StandingContinuityRecoveryTests.Held_retry_selection_and_fresh_have_separate_accepted_decisions` (3 results): its Fresh on the native hold takes the new path. The incident prefix is kept, so it stays green.
* `StandingSessionQueueSwitchTests.A_corrupt_current_pointer_cannot_transfer_another_owners_pending_input` (2 results): the native hold plus a foreign-stamped B with Pending input still refuses with `standing_resume_not_owned`.

Adjacent rc readers stay unchanged:

* `StandingSessionSelectionTests`
* `StandingSessionSwitchConcurrencyTests`
* `StandingSessionQueueSwitchTests` (rest)
* `StandingRestartEscalationTests`
* `StandingSessionRecoveryHttpTests`
* `StandingContinuityAttentionTests`
* `SessionQueueAbandonTests`
* `AgentSessionLaunchFailureTests`
* `AgentSupervisionTests`
* `StandingSessionRecovery.test.tsx`

[CARD-1782 impacted classes](../../../tests/impacted-classes.json): the `contracts` glob `server/**/Dtos/**` selects `ContractSnapshotTests`. Agent detail is not among its fixtures, so no snapshot update is expected. It stays an rc reader. `input-delivery-uncertainty` on `AgentControlService.cs` selects the abandon and switch-concurrency classes already listed, plus its other members, as rc readers under [standing rule 8](../../orchestration-loop.md#standing-operating-rules). No migration, route, operation label, remote script function or statement budget changes.

## Positive controls

One isolated production change per guard. These are pending post-land [Mutation controls](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451). TestDesign binds each to a site, case and assertion. Code and ordinary Review never run them. There are 9 controls, down from 28.

| Guard / PC | Witness method | Single compiling change → expected failure |
|---|---|---|
| ~~PC-1 · Uncertain retention (S1)~~ withdrawn with S1 (D-5d) | — | — |
| PC-2 · Plain Start succeeds (G-1) | `C2685_NativeMissingStart` (plain) | Restore the held refusal for a plain request on this hold → 409 `standing_continuity_held` instead of 200. |
| PC-3 · Manual only (G-2) | `C2685_OnlyNativeMissingLifts` (automatic case) | Drop `!automatic` from the routing condition → the automatic Start creates C. |
| PC-4 · Veto lifted only for native-missing on the pointer (G-3) | `C2685_OnlyNativeMissingLifts` (no-hold and RepeatedResumeFailure cases) | Skip the delivery veto for every manual Fresh → those Fresh requests return 200. |
| PC-5 · Uncertain rows stay behind (G-4) | `C2685_NativeMissingStart` (fresh) | Add the unresolved Sent IDs to the moved set → 515 is on C, not B. |
| PC-6 · Order (G-5) | `C2685_NativeMissingStart` (plain) | Iterate the moved rows in reverse in AcceptAsync → C order is [662, 524, 523]. |
| PC-7 · Card first (G-6) | `C2685_NativeMissingCardRefuses` | Remove the native-missing flag from the L330 card refusal → spawn is entered and the code differs. |
| PC-8 · Notice names what stayed (G-7) | `C2685_NativeMissingStart` (plain) | Build the notice without the left-behind IDs → `StartNotice` and the incident lack 515. |
| PC-9 · Owner told once (G-8) | `C2685_NativeMissingStart` (plain) | Skip the post-commit alert raise → recorded alerts 0 instead of 1. |

Use `/*/*/C2685NativeMissingStartTests/<Method>` (PC-1: `/*/*/DataRetentionServiceTests/C2685_KeepUncertain`), one method per cycle. A plain method segment selects both `[Arguments]` cases. TestDesign either names the case whose assertion must fail or splits the arguments. On a bound pack, prove one baseline pass, one failure at the stated assertion after a forced build, then restore the exact bytes and rebuild for one pass. A compile error, fixture error, timeout or unrelated red earns no credit. Use local inherited processes only.

## Performance budget

Apply [testing and build](../../testing-and-build.md#performance-standards) and [the performance standards](../../test-performance-standards.md). All rows use **Any**: `GET /api/runner-defaults` (revision 2, global `server2`) and `GET /api/session-runners` listed Linux and Windows lanes. There is no OS dependency, so omit `--runner` and `--platform`.

| Rows · category | Typical row, including its one build | Execution cap | Separate slot / hard wall |
|---|---|---|---|
| ~~CP-1, 2 · retention (S1)~~ withdrawn (D-5d) | 10 min. Build 470 s, discovery 12, DB 15, migrate/template 15, seed 8, bodies 45, cleanup 15. | 29 min | 7 / 36 min |
| CP-3, 4 · Antiphon.Tests, 11 results | 10 min. Build 470 s, discovery 12, DB 15, migrate/template 15, clone/seed 8, bodies 60 (11 short service cases, one fake launch each, two to three seconds warm), cleanup 15. | 29 min | 7 / 36 min |

* **Basis.** The [server proxy](2026-12-23-card-2269-evidence-and-scratch-retention-plan.md#performance-budget) covers 352 clean verified Linux Antiphon.Tests rows with 1–16 results, December 14–22, Debian 12, 24 cores, load 2.06–61.81. Median pair 568.7 s, pair p95 859.8 s. Twice p95, rounded up, is 29 min. This selection, its forced builds and Windows have no measured p95 of their own. Record red and green, then up to three comparable routine rc samples per OS under CARD-2685/1404, and recalibrate. Add no blanket test timeout. Keep existing fixture waits. Any selection or run projected or observed over 30 min goes to Debug with filter, SHA and timings.
* **Shared setup.** One PostgreSQL instance and template per run. One `StandingRecoveryFixture` per case with isolated synthetic IDs, which is the existing pattern. A fake adapter replaces the provider. Zero real product, provider or CLI processes per case on either OS. The launcher, build, driver and test host count once per row.
* **Evidence.** Keep membership, SHA, OS, host load, slot waits, TRX, phase journal, build identity and the unedited CHECKPOINT lines under ignored `.antiphon/checkpoints/<run-id>/`.

### Cost

* **Code floor 58 min** for S2 (CP-3 29 + CP-4 29). Typical is about 20 min. CP-1/CP-2 (58 min) belong to S1's own branch and are not re-run by S2's Code. S3 is text only.
* **Mutation floor 296 min** after D-5d: 8 PCs (PC-2 to PC-9) × (3 phases × 12 min + 1 min edit/restore). The old floor was 943 min. **Combined floor 354 min**, down from 1,101, before authoring, binding and waits. No batching savings assumed. Measured detail is under [Verification design · Cost](#cost-1).

### Checkpoint commands

The closed list is the single table under [Verification design · Checkpoints](#checkpoints): CP-3 and CP-4 only. CP-1/CP-2 are withdrawn with S1 (D-5d); the old CP-3 to CP-8 are retired with the old S2/S3.

Import once per checkout with `scripts/antiphon checkpoints import --plan docs/superpowers/plans/2026-12-23-card-2685-standing-agent-recovery-plan.md --out .antiphon/c2685.yaml`. Then run each row, for example CP-3:

```sh
scripts/antiphon checkpoints run .antiphon/c2685.yaml --rows CP-3 \
  --expected-source-sha "$(git rev-parse HEAD)" --total-timeout 29m \
  --hard-wall-timeout 36m --total-timeout-override-reason "CARD-2685 one row at twice proxy p95"
```

* Use native output, one build per row and one exact filter per build.
* Use head-mode provenance, with no reuse across commits.
* On exit 75, run `scripts/antiphon checkpoints wait <run-id>` until the run completes. Exit 4 means the row did not run. Never retry without a slot.
* A red row needs its stated failures and no others.
* The importer (re-validated by TestDesign: 2 rows, exit 0) warns of an 87-minute derived timeout for every row. Use the explicit 29-minute caps above.

## Activation

**This task is plan and runbook text only. No product code, no activation, no change to live agents or messages.**

S2 is server-only: no migration, runner deployment or client build. After Review and landing:

1. Confirm the qualified rc contains the post-rebase S2 commit.
2. Restart the server through the canonical path.
3. Confirm `GET /api/version` reports that full SHA and `land-v2`.
4. Before relying on it, read a held agent's `supervision` and confirm a plain Start contract only on an isolated fixture of that build, never on a live agent.

An older server returns no `startNotice` and keeps refusing the plain Start with `standing_continuity_held`. That is the visible "not active" signal. S3 records the S2 SHA in the runbook.

A real recovery of the 2026-12-23 agent (`0713b081…`) is a separate authorized action. First stop or retire `school-revision-2` (`4b0550da…`), which runs the same assignment, so two agents never work it. Then:

* A plain Start would open C.
* 523, 524 and 662 move only if they are never-attempted.
* 515 stays on `d1880154…` with `deliveryUnconfirmed`.
* Verify the outcome with [runbook §4](../../incident-runbook-standing-agent-recovery.md#4-verify-it-is-really-running).

Rollback: stop using the path and revert S2. Nothing is persisted that an older server cannot read.

## Known issues

* **Same text, wrong home.** If a runner's provider home is mis-pointed (environment or image change), the CLI prints the same "not found" text, and the hold looks confirmed. A manual Start then opens a new conversation while the old file still exists elsewhere. Mitigation: it takes one deliberate Start per agent, B is kept and is selectable with `resumeSessionId`, and `retryContinuity` remains. S2 adds no second probe: under the [threat model](../../project-context.md#threat-model-operator-decision-2026-11-29) a repeated filesystem probe leaves the same race and adds complexity (CARD-2590).
* **Alert routing.** The alert persists even when no channel has a matching `alertMinSeverity`, but it is then delivered nowhere ([runbook §1](../../incident-runbook-standing-agent-recovery.md#1-recognise-it)). Delivery is separate alert-routing work. If the process dies between commit and raise, the alert is lost and the incident remains. There is no outbox.
* **Left-behind rows age out.** Ordinary 30-day queue retention removes them from the old session, from `CreatedAt`. An already old row can go at the next sweep after the switch. The notice keeps its ID for the incident and alert lifetime.
* **Commit-to-enqueue gap.** Unchanged existing behaviour. A durable Starting session with no worker needs existing reconciliation.
* **Waiting sessions.** This adds no session that waits for input and no seat timer. With parking disabled there is no automatic release deadline for a waiting session (CARD-1083). The held source is terminal.
* **Grok on PtyHost.** A missing Grok native session on PtyHost is not classified `ContinuityUnavailable` (Claude text or Herdr problem type only), so this path does not apply there. That is unchanged.

**Next stage** · TestDesign appends the verification design for S2 against this table: fixture seams for spawn observation and the recording alert sink, the case for each PC, and the red counts.

## Withdrawn S1 verification (D-5d; from TestDesign at `a2c3d8a1a93f73e103c8810853766ccbbf2f38f7`, not run)

* **V-1 · CP-1/2, PostgreSQL.** Use unique markers and the real 30-day queue sweep. On separate stamped and pointer-only current agents, set 515 to System, Sent, one charged attempt, baseline zero, null verdict, age 40 days. No independent producer or runtime protection. Compare the retained IDs and check the evidence is unchanged. Expected results:
  * Base deletes 515.
  * Old Pending survives.
  * Old confirmed, zero-attempt Sent and operator-canceled siblings are pruned, as is a charged row on a non-standing control.
  * Include an eligible sibling in the same session so deletion runs.
  * After a recorded disposition, the next pass may remove 515.
* **PC-1.** Remove only the current standing-attempt exclusion in `DataRetentionStore.EligibleQueueRows`. Use the aged unkeyed stamped case beside a prunable row. 515 present: true → false.

The old verification appendix for the earlier S2/S3 (V-2 to V-12, PC-2 to PC-28 recipes, delivery inventory) is withdrawn with those slices.

## Verification design (S2 only, TestDesign 2026-12-23)

Appended to the plan at `ff5de03e4b811cc0462f809a7af47f0debed3073`. The fix design above is unchanged. **D-5d is final: S1 is dropped and will not land.** PC-1, CP-1, CP-2 and V-1 are withdrawn and nothing below depends on S1. Without S1, an unconfirmed Sent row older than 30 days can be pruned before a Start; the notice then does not list it. That matches the operator's 30-day decision.

### Inspection

* `StandingRecoveryFixture.cs` (whole), `AgentControlServiceFixture.BuildHarness` (whole) | `configureServices` runs last, so a test `IAlertService` singleton reaches `AgentControlService._scopeFactory` and the launch queue. `StartAsync` has no `automatic` argument → seam S-A. Zero real child processes: `FakeAgentProtocolAdapter`, `FakeWorktreeManager`, `FakeSessionRunnerClient`.
* `AgentControlService.cs` L190-L430 (`StartCoreAsync`), L590-L760 (reservation, veto), L947-L1022 (`AcceptAsync`, incident), L1541-L1585 (`ResolveStartCardAsync`) | L238 preflight held refusal → G-1/PC-2. Routing condition (new) → G-2/PC-3. L637 locked held check and L689 veto → G-3/PC-4, G-4/PC-5. L951 move loop → G-5/PC-6. L330 card refusal → G-6/PC-7. Incident at L1009 and the new notice → G-7/PC-8. Post-commit alert (new) → G-8/PC-9.
* `AgentControlStore.cs` L130-L139 | Switch order is Sequence then ID; unresolved Sent is `Sent`, null verdict, attempts > 0. The rules-refresh row (`RulesRefreshKey` set) is never in the moved set.
* `StandingQueueSwitchPolicy.NeverAttempted` | Any one of the eight evidence fields makes a Pending row stay behind (V-3 attempted row).
* `CardService.SpawnAsync` L1572-L1604 | Its first durable write moves a card from an inactive column into the first active one, before definition or launch work → seam S-C, no production hook.
* `IAlertService.cs`, `AgentSessionLaunchQueue.cs` L170-L185 | The launch queue also raises alerts (Source `launch`) once an `IAlertService` is registered, so the witnesses filter `Source == "agent-control"`.
* `StandingSessionSelectionTests.SeedCard`, `StandingSessionQueueSwitchTests.Any_prior_delivery_evidence_refuses_switch_and_fresh`, `StandingContinuityRecoveryTests` L65-L141 | The card seed, the row-snapshot idiom (`CurrentValues` to JSON) and the R-1/R-2 bodies. Roster: R methods give 1 + 1 + 3 + 2 = 7 results. `C2685` has no other match under `tests/Antiphon.Tests`.
* Runbook §3 | Real incident: AlwaysOn ClaudeCode agent, Failed, held `NativeSessionMissing`. Sequence 515 is Sent with `deliveryUnconfirmed`, 1 attempt, last 2025-10-25T04:56:35Z. Sequences 523, 524 and 662 are Pending with 0 attempts → V-2.

### Fixture seams (Code adds them in the S2-red commit)

* **S-A.** `StandingRecoveryFixture.StartAsync(StartAgentRequest request, bool automatic = false)` forwards `automatic` to `AgentControlService.StartAsync(agentId, request, default, automatic)`. The optional parameter leaves current callers unchanged.
* **S-B.** Private nested `RecordingAlerts : IAlertService` in `C2685NativeMissingStartTests`: a lock-guarded `List<AlertRaise>` with a `Raised` snapshot. It is registered with `new StandingRecoveryFixture(s => s.AddSingleton<IAlertService>(alerts), adapters)`. Assertions read only `Raised.Where(a => a.Source == "agent-control")`.
* **S-C spawn entries.** `SeedQueuedCardAsync(f)` calls `StandingSessionSelectionTests.SeedCard(db, f.Root)` (inactive `Ready` column, order 0). It adds one column on that board: `Doing`, `IsActive = true`, `ColumnOrder = 1`, `StateKey = "in-progress"`. It sets `AssignedAgentId = f.Agent.Id` and `AgentQueuePosition = 1`, then returns `(cardId, readyColumnId)`. **Spawn entries** = 1 if the card's `BoardColumnId` is no longer `readyColumnId`, else 0.
* **S-D.** `Notice(AgentDetailDto d)` = `JsonSerializer.SerializeToElement(d)` property `StartNotice` as a string, or null when absent. This compiles on base.
* **S-E.** `Snapshot(db, row)` is the `CurrentValues`-to-JSON idiom from `Any_prior_delivery_evidence_refuses_switch_and_fresh`, taken after insert and reload.
* The class is `[Category("Integration")] [NotInParallel]`, like its siblings. No production seam is added.

### Delivery inventory

* **D-A · owner alert (new).** Producer: `AgentControlService`, after the reservation commits and the queue locks are released. Destination: `IAlertService.RaiseAsync`. Persistence boundary: inside the alert service. There is no outbox, and a crash between commit and raise loses the alert (Known issues, accepted). Recovery: none; the committed incident is the durable record. Receipt by durable identity: `DedupKey = agent-control:native-missing:{agentId:N}:{incidentId:N}`, joined to the committed incident row. **Declared substitute:** S-B replaces the existing, unchanged persistence and router. A replayed Start is the "already eligible" case: V-2 step 9 shows no second alert. Positive control: PC-9.
* **D-B · moved Pending into C (existing mechanism, new admission).** Producer: the `AcceptAsync` reparent loop. Destination: C's queue, typed after launch by the unchanged `SessionMessageQueueService`. Persistence boundary: reservation commit before enqueue. Recovery: the existing queue drain on C. Receipt here: the same row IDs on C with consecutive sequences in source order. **Declared substitute:** this design asserts no UserPrompt transcript, because typing is unchanged. The transcript-confirmed delivery after a switch is `StandingSessionQueueSwitchTests.Only_unattempted_messages_move_atomically_and_keep_order_and_routing`, an rc reader. Positive controls: PC-6 (order) and PC-5 (no uncertain row enters).
* **D-C · left-behind rows (non-delivery).** The guarantee is that 515 is never typed into C and never deleted. Evidence: the B snapshot is unchanged and the C adapter `Inputs` lacks its body. Positive control: PC-5.

### Proves it works now

All rows run on PostgreSQL in Antiphon.Tests (integration layer), through the real `AgentControlService` reached by `StandingRecoveryFixture.StartAsync`, with a fake provider. Reachability is the production `StartCoreAsync` → `StartInteractiveSessionAsync` → reservation → `AcceptAsync`, with no bypass.

* **V-2 · real incident, plain Start** | `C2685_NativeMissingStart("plain")` | Recipe: adapters `c` and `spare`, S-B, `SeedAsync(held: true)`. Then set the agent `AlwaysOn = true` and `Status = Failed`, and B `Status = Failed` with `RestartFailureKind = ContinuityUnavailable`. Rows on B:
  * 515: `Origin = System`, `Sent`, sequence 515, attempts 1, baseline 0, `LastDeliveryStartedAt` and `SentAt` 2025-10-25T04:56:35Z, null verdict.
  * Three never-attempted Pending rows at sequences 662, 524 and 523, inserted in that order. Take three new GUIDs, sort them by `ToString("D")` ordinal (PostgreSQL uuid order) and give the smallest to 662, so ID order is the reverse of sequence order.

  Request `new()`. Assert in this order (the order fixes where each PC fails):
  1. Start returns without an exception, then `IdleAsync`.
  2. `detail.Id == Agent.Id`; one agent with this working directory; pointer C ∉ {A, B}; `c.StartedSessionId == C` and `c.StartedArgs` has no `--resume`.
  3. The supervision row has `ContinuityHeldAt`, `ContinuitySessionId` and `ContinuityReason` all null.
  4. The 515 snapshot on B is unchanged; `c.Inputs` and `spare.Inputs` lack its body.
  5. Non-rules rows on C ordered by `Sequence`: IDs exactly [523, 524, 662] with their bodies. Each of those IDs occurs once in the table. B has no never-attempted Pending row left.
  6. The notice (S-D) contains C:D, B:D, `NativeSessionMissing`, `Moved 3` and 515's ID:D.
  7. Exactly one `StandingFreshSelected` incident for the agent. Its `SessionId` is C, its message starts with `Accepted explicit fresh conversation: {B:D} -> {C:D}; launch queued.`, it contains the notice, and its severity is Info.
  8. Exactly one agent-control alert: `Warning`, title `StandingNativeMissingNewConversation`, `DedupKey` built from the step-7 incident ID, `Detail ==` notice, `AgentId` the agent, `SessionId` C.
  9. A second `StartAsync(new())` returns with a null notice. Session, incident and agent-control alert counts are unchanged, and `spare.Started` is false.

  Oracle: base gives 409 `standing_continuity_held` at step 1 (red). Classification: new witness, red then green.
* **V-3 · Fresh, wider seed** | `C2685_NativeMissingStart("fresh")` | Same recipe as V-2, plus two rows on B: an attempted Pending row (sequence 600, attempts 1) and a rules-refresh Pending row (sequence 700, `RulesRefreshKey = "c2685-rules"`). Request `new(Fresh: true)`. Same steps, but step 4 also snapshots the attempted and rules rows, and step 6 also requires the attempted row's ID. Oracle: base gives 409 `standing_resume_delivery_pending` at step 1. Classification: new witness, red then green.
* **V-4 · scope** | `C2685_OnlyNativeMissingLifts` (one result; five fresh fixtures in sequence, each with 515 on B and one adapter) | Cases in this order:
  1. `held: false`, Fresh → `standing_resume_delivery_pending`.
  2. Held, then `ContinuitySessionId = A`, Fresh → `standing_resume_delivery_pending`.
  3. As case 2, plain → `standing_continuity_held`.
  4. Held, then `ContinuityReason = RepeatedResumeFailure`, Fresh → `standing_resume_delivery_pending`.
  5. Held, `StartAsync(new(), automatic: true)` → `standing_continuity_held`.

  For each case, assert the `ConflictException` code with the case number in the message. Then: session count 2, pointer B, the supervision hold triple equal to its pre-start values, the 515 snapshot unchanged, zero agent-control alerts and `adapter.Started` false. Oracle: green on base and green after S2. Classification: scope witness and the PC-3/PC-4 detector.
* **V-5 · card first** | `C2685_NativeMissingCardRefuses` | Recipe: S-B, `SeedAsync(held: true)`, S-C. Capture any exception from `StartAsync(new())`. Assert in this order:
  1. Spawn entries are 0.
  2. The exception is a `ConflictException` with code `standing_resume_card_work_pending`.
  3. The hold triple is unchanged (B, `NativeSessionMissing`).
  4. Session count 2, pointer B, `adapter.Started` false, zero agent-control alerts.

  Oracle: base gives `standing_continuity_held` at step 2 (red). Classification: new witness, red then green.

### Guards the regression

* **R-1** | The plan's edits in the S2-green commit. In `Missing_native_target_holds_after_one_resume_without_create`, the last line becomes: the plain Start is accepted, and `PersistentSessionId` is neither A nor B. In `Any_prior_delivery_evidence_refuses_switch_and_fresh`, seed `held: !fresh`; the fresh arm asserts `ContinuityHeldAt` null, the selection arm not-null. The nine stamps stay. The decisive assertion of the second test stays the `standing_resume_delivery_pending` code for Fresh with no hold: the existing veto.
* **R-2** | Unchanged. `Held_retry_selection_and_fresh_have_separate_accepted_decisions` (3) still finds the incident prefix. `A_corrupt_current_pointer_cannot_transfer_another_owners_pending_input` (2) still gets `standing_resume_not_owned` on the native-missing path. That is the existing ownership proof for a non-empty move.

### Guard inventory

* G-1: D-1, a manual plain Start on a `NativeSessionMissing` hold for the current pointer is admitted (L238 no longer refuses it) | PC-2
* G-2: D-1, only manual requests take the path (`!automatic && !CapacityRecovery && compactionRecoveryId is null`) | PC-3
* G-3: D-2, the veto is lifted only when the locked hold has reason `NativeSessionMissing` **and** `ContinuitySessionId ==` pointer | PC-4
* G-4: D-2, unresolved Sent and attempted Pending rows stay on B untouched and are not typed | PC-5
* G-5: D-2/ground truth, moved rows keep Sequence/ID order with consecutive target sequences | PC-6
* G-6: D-4, queued or current card work refuses on this path before any spawn | PC-7
* G-7: D-3, the notice lists every left-behind ID | PC-8
* G-8: D-3, one owner alert per accepted switch, raised after commit | PC-9

Existing guards that S2 does not change are outside this inventory, with their existing controls: the ownership proof (R-2), the card re-check under the lock (L640), the launch worker's `workspace_reserved` fence and the CARD-1591/C466 veto for other switches (R-1 second test, V-4).

**Complexity flags (CARD-2590, not guards and not PCs).**
* The preflight read of the hold is routing only. The locked read in the reservation is the one guard. Code should write the predicate once (one private static helper used by both sites), so that PC-4 is one edit.
* Code must not add a third hold read in `AcceptAsync`, before the alert, or on the second Start. "Once" comes from the cleared hold and the existing live/launch-owned check.

### Positive controls

Each control runs post-land in Mutation on a bound pack. Each is one cycle: baseline pass, forced build with the defect, red at the stated assertion, restore the exact bytes, rebuild, green. Filter `/*/*/C2685NativeMissingStartTests/<Method>`; the plain segment runs both `[Arguments]` cases. "Credited" is the case whose red counts. A compile error, fixture error, timeout or red at another assertion earns no credit.

* PC-2: break G-1 by restoring the base L238 condition (the held refusal for any plain request). Expect `C2685_NativeMissingStart`, credited `plain`, red at V-2 step 1 with `ConflictException` `standing_continuity_held`. `fresh` stays green.
* PC-3: break G-2 by dropping `!automatic` from the routing condition. Expect `C2685_OnlyNativeMissingLifts` red at case 5: no exception, or a code other than `standing_continuity_held`. Cases 1-4 stay green.
* PC-4: break G-3 by making the native-missing predicate `ContinuityHeldAt is not null`, dropping the reason and pointer clauses wherever the predicate is used. Expect `C2685_OnlyNativeMissingLifts` red at case 2 (Fresh with the hold on A returns instead of `standing_resume_delivery_pending`). Case 1 stays green. This replaces the plan's broader "skip the veto for every manual Fresh" defect, which case 1 would also catch, because it exercises both clauses of the real predicate.
* PC-5: break G-4 by adding the unresolved Sent rows to the moved set on this path. Expect `C2685_NativeMissingStart`, credited `fresh` (`plain` also red), red at step 4: the 515 snapshot differs because its `AgentSessionId` is C.
* PC-6: break G-5 by iterating the moved rows in reverse in the `AcceptAsync` loop (`Enumerable.Reverse(pending)`). Expect `C2685_NativeMissingStart`, credited `plain` (`fresh` also red), red at step 5: C order is [662, 524, 523].
* PC-7: break G-6 by removing the native-missing flag from the L330 card refusal. Expect `C2685_NativeMissingCardRefuses` red at V-5 step 1: spawn entries are 1.
* PC-8: break G-7 by building the notice with an empty left-behind list. Expect `C2685_NativeMissingStart`, credited `plain` (`fresh` also red), red at step 6: the notice lacks 515's ID.
* PC-9: break G-8 by removing the post-commit `RaiseAsync` call. Expect `C2685_NativeMissingStart`, credited `plain` (`fresh` also red), red at step 8: zero agent-control alerts instead of one.

All eight touch `AgentControlService.cs`, so none can be batched under git-common's rule that batched mutations touch different files and methods. The cycles run one at a time.

### Out of scope

* The text of the `standing_resume_current_changed` mismatch branch (a plain request whose locked hold no longer matches). It needs a race between preflight and lock, which the plan drops (old V-9 to V-11). Its safety half is the locked predicate, which PC-4 controls.
* Alert persistence, routing and delivery to channels: existing code, and the zero-channel gap is in Known issues.
* Transcript-confirmed typing on C: unchanged mechanism; rc reader named under D-B.
* Retention of left-behind rows: ordinary 30 days, with S1 dropped.
* The client: no change (D-5a).
* S3 documentation: text only, judged by Review against the S2 diff.

### Existing tests affected

* R-1 as above (two methods, edited in S2-green), and R-2 run unchanged.
* `StandingRecoveryFixture.StartAsync` gains an optional parameter. These callers compile unchanged: `StandingSessionSelectionTests`, `StandingSessionQueueSwitchTests`, `StandingContinuityRecoveryTests`, `StandingSessionSwitchConcurrencyTests` (all partials) and `HerdrPaneDisposalApplicationTests`. They are rc readers.
* CARD-1782: public DTO `AgentDetailDto` (`contracts` glob `server/**/Dtos/**`) selects `ContractSnapshotTests`. Agent detail is not snapshotted, so no update is expected (rc reader). `input-delivery-uncertainty` on `AgentControlService.cs` selects the abandon and switch classes the plan lists (rc readers).
* Migrations, routes, operation labels, remote script functions and statement budgets: none.

### Checkpoints

Closed list, one isolated build and one exact filter per row, in order, after pushing the named SHA. The union is the ordinary scope for Code: 4 new results plus 7 R results. Confirm the roster in each TRX: 11 results, and an extra match is a selection error. No skips. TRX per row under ignored `.antiphon/checkpoints/<run-id>/`. Total timeout per single-row run: the formula max(30, 2 × 29 + 10) = 68 min is replaced by `--total-timeout 29m` with `totalTimeoutOverrideReason` "CARD-2685 one row at twice proxy p95" and hard wall 36 min (Performance budget).

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-3 | S2-red | `tests/Antiphon.Tests -> bin-c2685-start-red/` | any-start-red | `/*/Antiphon.Tests.Application/*/(C2685_*)\|(Missing_native_target_holds_after_one_resume_without_create*)\|(Any_prior_delivery_evidence_refuses_switch_and_fresh*)\|(Held_retry_selection_and_fresh_have_separate_accepted_decisions*)\|(A_corrupt_current_pointer_cannot_transfer_another_owners_pending_input*)` | V-2, V-3, V-4, V-5, R-1, R-2 | 11 executed: 3 failed (`C2685_NativeMissingStart` ×2 at step 1, `C2685_NativeMissingCardRefuses` at step 2), 8 passed | 11 | 29 |
| CP-4 | S2-green | `tests/Antiphon.Tests -> bin-c2685-start-green/` | any-start-green | `/*/Antiphon.Tests.Application/*/(C2685_*)\|(Missing_native_target_holds_after_one_resume_without_create*)\|(Any_prior_delivery_evidence_refuses_switch_and_fresh*)\|(Held_retry_selection_and_fresh_have_separate_accepted_decisions*)\|(A_corrupt_current_pointer_cannot_transfer_another_owners_pending_input*)` | V-2, V-3, V-4, V-5, R-1, R-2 | 11 passed, 0 failed | 11 | 29 |

CP-3 is red with exactly those 3 failures and 8 passes. `C2685_OnlyNativeMissingLifts` and all R methods pass on base, because the R-1 edits land with green. CP-4 is 11 passed.

### Cost

* **Ordinary V/R floor (Code) = 58 min** (CP-3 29 + CP-4 29). Typical is about 10 min per row: build 470 s, discovery 12 s, DB and template 30 s, bodies about 25 s (V-2/V-3 about 3 s each with one fake launch; V-4 five harnesses at about 1 s; V-5 about 1 s; R about 15 s), cleanup 15 s. About 20 min for both rows.
* **PC floor (Mutation) = 296 min**: 8 PCs × (3 build+run phases × 12 min + 1 min edit/restore). Typical is about 8 × 31 = 248 min. Zero batching savings, because all PCs edit one file. Compared with the plan's 9 PCs (333 min), 37 min are saved by withdrawing PC-1 (D-5d). Compared with the old 28 PCs, 647 min are saved.
* **R10.** Setup and code under test start 0 child processes per test on either OS. The provider, runner and worktree are fakes, and the database is the shared in-process Npgsql client. Windows equals Linux apart from the build. The build, driver and test host count once per row. No seam or budget gap.
* **R11.**
  1. 0 children per case; Windows cost is the same.
  2. One PostgreSQL template per run. The in-process harness is rebuilt per case (well under 1 s); this is the existing pattern.
  3. State is seeded directly as rows; no history is replayed.
  4. The smallest fixture is 4 rows (V-2) plus 2 (V-3).
  5. No product deadline is on the path. The launch wait is the event-driven `WaitForIdleAsync` (15 s cap, no sleep or poll).
  6. Every decision is ours, so fakes are used; no CLI contract is involved.
  7. Preflight and lock both read the hold, for routing and for the guard; no result can be shared across the lock (complexity flag).
  8. No new scans: the two existing indexed queue queries run once.
  9. `[NotInParallel]` like its siblings: shared launch queue and template.
  10. No process spawns, so no `ProcessSpawnLimit` use beyond the assembly default.
  11. Two cold builds for Code (one per row, head-mode, no reuse across commits). Three per PC for Mutation.

Handoff: guards=8, mapped=8, missing=0, duplicate PC maps=0. Mutation runs PC-2 to PC-9 (8 controls). Floors: Code 58 min, Mutation 296 min.
