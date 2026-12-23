# CARD-2248 — Refuse a Start prompt while the failed launch still owns the session

**One change to Start admission.** When a caller sees Failed and resubmits work while cleanup still owns the current session, answer **409 `standing_start_cleanup_pending`**. The caller keeps the body. After cleanup, one explicit resend to an otherwise eligible, idle agent must produce exactly one complete multiline `UserPrompt`. Restart designation **server**.

Base `68cf67ff480bc579089cbb7eb798fdcd864a4f37` adds only the [investigation](../../investigations/2026-12-23-card-2248-a-start-retry-during-failed-launch-cleanup-returns-200-and-drops-its-prompt.md) over `88f6619bffd3d09311c4d264b1607f18bda99dbc`. Use this tree. The parked repair at `fd1856808b32d42504a5145576c43699e34ddc64` is evidence only.

## Ground truth

| Card assumption | What the code and evidence show |
|---|---|
| A caller can see Failed before cleanup ends. | [LaunchInteractiveAsync](../../../server/Application/Services/AgentSessionService.cs#L467) retains the pointer, records failure and commits before awaiting release at lines 537–543. [WorkspaceReservationJournal](../../../server/Infrastructure/Data/WorkspaceReservationJournal.cs#L183) uses another scope and saves the ended reservation. [Polling](../../../client/src/api/agents.ts#L583) can beat AgentChanged. The order already existed at `32b6edabb2529fcc2551bb95fadfde605ff549a8`, before CARD-0311 S7. |
| Launch ownership means there is a live session. | [AgentControlService](../../../server/Application/Services/AgentControlService.cs#L235) treats Starting, Running and Stopping as live. [Owns](../../../server/Application/Services/AgentSessionLaunchQueue.cs#L55) tests dictionary membership by session ID. The registration outlives the Failed commit. The dictionary records ownership independently of PostgreSQL. |
| Start success acknowledges the prompt. | Lines 245–246 return detail before line 328 extracts the body. [The route](../../../server/Api/Endpoints/AgentEndpoints.cs#L142) wraps that return in 200. The investigation observed the same Failed generation, zero queued messages and zero prompts even after release. Only a subsequent POST advanced the generation and delivered both lines. The [DTO](../../../server/Application/Dtos/AgentDtos.cs#L467) documents a live no-op. |
| A nearby fix may cover this interval. | S7 releases readiness ownership **after** workspace cleanup and before publication and optional fullness enrichment. Other paths retain the worker's exact-owner release in [TrackLaunch](../../../server/Application/Services/AgentSessionLaunchQueue.cs#L113) before task completion (CARD-2584). [CARD-1892](../../session-runtime-invariants.md#input-uncertainty-card-1892) governs uncertain Input after readiness. None changes this return. |

## Decisions

**D-1. Decide once where Start already checks ownership.** In `server/Application/Services/AgentControlService.cs`, replace the two lines at `StartCoreAsync` 245–246. Preserve the guard and surrounding checks.

```csharp
if (!alreadyLive && Guid.TryParse(agent.PersistentSessionId, out var pendingId) && _launchQueue.Owns(pendingId))
{
    if (!string.IsNullOrWhiteSpace(request.Prompt))
        throw new ConflictException(
            "The previous launch is still settling. No prompt was accepted. Retry Start after cleanup.",
            "standing_start_cleanup_pending");
    return await _agentService.GetByIdAsync(agent.Id, ct);
}
```

The positive ownership observation fixes the response for a nonblank body. No await, second lookup or handoff can change it, even if the worker unregisters before the response reaches the caller. The predicate matches the existing prompt normalization. It deliberately uses the guard's non-live classification, which also covers Stopped and conservatively covers a Created or absent row with a still-registered pointer. Do not add a Failed-only query or assume a particular provider or generation. A release before the observation leaves the existing Start flow in charge.

**D-2. Keep contract precedence.** Validation, specialist restrictions, existing continuity and Herdr holds, explicit Herdr acknowledgement, and Fresh/different-history conflicts keep their places. A prompt on ordinary Start, explicit current-ID Resume or RetryContinuity reaching this branch conflicts. A mixed request containing a prompt and policy text conflicts because of the prompt. Omitted, null and whitespace-only prompts retain detail success here, including promptless recovery. Live Start stays idempotent. The ordinary card-work 422 still applies when that validation is reached. Do not resolve cards early.

[ExceptionMiddleware](../../../server/Api/Middleware/ExceptionMiddleware.cs#L61) supplies `application/problem+json`, status, detail, trace ID and code. Keep the detail static and free of user text. Document this specific code in [the Start API entry](../../antiphon-api.md#L483). The caller retains and resubmits the original request after cleanup if still eligible. If another launch is live, use the existing session message action for work. No automatic replay, timer, Retry-After header, new response field or reclassification of unrelated conflicts.

**D-3. Preserve cleanup and acceptance.** Moving release ahead of workspace cleanup would let the old session-scoped cleanup overlap a new generation. Waiting in the request or saving a body for later creates cancellation and replay obligations. Reject both. Keep the singleton queue, worker, reservation transaction, recovery and lock order intact. No additional state, helper service, queue claim, polling loop or schema change. This follows [single ownership and locality](../../architecture-principles.md).

## What excludes the two Review races

Review `429d6368` found both by inspection despite 182 passing cases. The guarantee below is for the request that meets D-1. A later POST is a new admission.

| Parked failure | Why this refusal cannot produce it | Evidence to retain |
|---|---|---|
| The supervisor resumes the same conversation after the second liveness read. An active target at lookup becomes a durable TargetIncompatible hold and clears NextRestartAt. A later runner observation can report the wrong target code. | The throw precedes the second read at line 272, [FindResumableSessionAsync](../../../server/Application/Services/AgentControlService.cs#L1121), its catch at 1151 and runner enumeration at 575. There is no continuation into any of them. A supervisor winning immediately afterwards cannot send this request through `standing_resume_target_active` or `standing_continuity_held`. A [supervisor tick](../../../server/Application/Services/AgentSupervisorService.cs#L187) observing ownership already defers. Its ordinary request has no prompt. | Seed an unheld PtyHost agent with a non-null restart time. Require the same schedule, no new hold or hold incident, no launch and the original generation while paused. The existing [Herdr observation](../../../server/Application/Services/HerdrSupervisionStateService.cs#L20) can save bookkeeping before this branch. Do not assert zero SQL writes. |
| A stopped policy retry formats bundle drift, then launch composition also sees a changed AGENTS.md. The new stamps hide the file change missing from the note and incident. | D-1 exits before composition at line 462, note selection at 515 and stamp writes at 736. It creates no pending policy retry. [RelaunchAsync](../../../server/Application/Services/PolicyRefreshService.cs#L359) passes only PolicyRefreshDelta as input, with no Prompt. The [sweep selects Running](../../../server/Infrastructure/Data/PolicyRefreshStore.cs#L15). No stopped-session sweep, retry note, kill or refresh incident is introduced. | Check both persisted stamps and policy incident counts across refusal. Inspect the unchanged automatic callers. Do not treat a policy delta as an operator prompt or import the parked pending-result contract. |

## Known issues

The two observations of liveness and ownership are separate. If the first read saw a live session and the second sees failure, Start can bypass D-1. After release a new POST can also race a supervisor in preflight or recovery taking ownership at reservation or between commit and enqueue. The later same-ID return at [lines 603–606](../../../server/Application/Services/AgentControlService.cs#L603) and `TryAdd` at enqueue still exist. The normal policy relaunch can still sample a delta before composition. These schedules are outside the reproduced window.

Keep those repairs separate. A preflight repair needs its own red at a supervisor win **before** target lookup and with a runner reporting the winner, then no hold, intact winner, Stop and one complete prompt on resend. A policy repair needs its own red with a file change between sweep and composition, then a note and incident matching the committed stamps with one kill. Neither schedule can witness the owned-branch change. CARD-2292 retains stopped-policy and remote-control arm work. CARD-2288 covers a crash **after** cardless acceptance and before durable input. No exactly-once guarantee across crashes or multiple accepted requests. No session starts waiting for input on a 409.

Outside writes to a run's owned paths are [unsupported](../../project-context.md#threat-model-operator-decision-2026-11-29) and may invalidate evidence. Use normal admission once. No repeated path, hash or Git checks.

## Slices and red evidence

One review unit with two separately pushed commits. Only Start's response to the existing ownership decision changes. Each step has one checkpoint on its own committed HEAD.

### S1 — Reproduce the HTTP loss on the unmodified server

Add one test, `AgentSessionLaunchFailureTests.C2248_Cleanup_rejects_prompt_then_retry_delivers_once`, and only its local setup in [tests/Antiphon.Tests/Application/AgentSessionLaunchFailureTests.cs](../../../tests/Antiphon.Tests/Application/AgentSessionLaunchFailureTests.cs#L1944).

1. Use the existing `LaunchFixture`, `QueueAdapterFactory`, fake Claude registration and `WireDelivery` on the second adapter. Use an isolated template clone and the existing connection-string overload, supplying the two-adapter factory via fixture DI. Register the real workspace journal, admission and `IWorkspaceUseAdmissionStore` as at lines 768–779. The historical test at `6640f85376b8c6b0089b9ac0ad7acd5880783bfb` predates that store. Use one in-process TestServer with `MapAgentEndpoints` and `ExceptionMiddleware`. Forward each request to a fresh fixture scope sharing its singleton launch queue. No production Program, runner or supervisor loop.
2. Seed a cardless AlwaysOn Claude session with its physical standing owner, no preamble and remote control off. Insert one completed `TurnEnd` with `end_turn` and zero `UserPrompt` rows as in the S7 test. This gives [transcript confirmation](../../../server/Application/Services/SessionMessageQueueService.cs#L4224) an observable sequence floor without the empty-history timestamp fallback. Set a future restart time and record persisted values. Enqueue through the real queue and make readiness return false. Pause once before the journal saves this session's Launch reservation changing from active to released, using an EF interceptor and `PauseBarrier`. A new observer must see the Failed commit, same pointer and StartedAt, readiness reason, exact generation still owned, original reservation still active and one failed-adapter generation kill followed by disposal. A pause during optional diagnostics is too late.
3. **V-1, R-1.** POST `/api/agents/{id}/start` with `{"prompt":"Retry the standing launch.\nKeep the complete second line."}` while release is blocked. Require **409** with Problem Details status 409, exact code from D-1 and retry guidance. Require unchanged pointer, generation, Failed status and reason, ownership and reservation, unchanged restart time and stamps, no hold or new hold/refresh incident, no second start, no input, zero session queue rows and zero session `UserPrompt` rows. Also send the same prompt with `resumeSessionId` equal to the current ID and separately with `retryContinuity:true`. Capture all three statuses before comparing them with `[409, 409, 409]`. Read the error code only on a problem response.
4. **R-2.** While held, `{}` and a whitespace-only prompt still return 200 with the same pointer. Fresh and switching history retain 409 `standing_resume_current_active`. Release in a `finally`, join the worker and verify the old reservation inactive and ownership gone. Still no queued input or prompt before the explicit resend.
5. **V-2.** Resend the original JSON once. Require 200, same session ID, strictly newer persisted StartedAt matching the replacement adapter, Running after queue settlement, and one Sent/Delivered message with the whole body, one attempt and that generation. Inspect **all** session `UserPrompt` rows after settlement. Require exactly one, with ordinal equality to both original lines including the LF, created at or after the new StartedAt and with sequence above the recorded `LastDeliveryBaselineSequence`. Repeat Start while live and require 200 with the same generation, message and sole prompt. Cross-check one bracketed paste and a separate Enter. `WireDelivery` models the provider transcript from submitted input. A screen, Sent flag, matching substring or row count filtered to expected text cannot prove delivery. Release every barrier and join outstanding work even on failure.

**CP-1 must go red.** Record the held owner, unchanged Failed generation and zero-delivery facts before the 409 assertion. Expect `[200, 200, 200]` with the old detail on the test-only commit. This is the single defective decision. V-2 and compatibility checks are controls. Require fresh failure evidence on the test-only SHA. The earlier investigation, fixture errors, timeouts, wrong conflicts and empty discovery cannot substitute.

### S2 — Refuse the prompt and document the caller action

Apply D-1 in `AgentControlService.cs` and D-2 in `docs/antiphon-api.md`. CP-2 repeats the exact test unchanged. Require all phases through V-2 and the live no-op control. Review the two commits together. No edits to supervisor, policy, session worker, launch queue, shared test harness, client, endpoint or DTO.

### Existing tests affected

[Impacted classes (CARD-1782)](../../testing-and-build.md#impacted-classes-card-1782) and [the table](../../../tests/impacted-classes.json#L768) select `input-delivery-uncertainty`, `layering-guard`, `test-fixture-cleanup` and `test-lane-category` for the proposed paths. The Start route gains one error outcome, witnessed over HTTP in S1. No route signature, DTO or contract snapshot change. The contracts row names `ContractSnapshotTests` if those paths change. No migrations, operation labels, remote script functions or statement budget changes.

Leave existing expectations intact in `AgentSessionLaunchFailureTests.Standing_start_retries_readiness_failure_during_enrichment` (after ownership release), `AgentControlServiceIntegrationTests` (live and card work), `StandingSessionSelectionTests` (history conflicts), `StandingSessionSwitchConcurrencyTests.Delayed_fresh_enqueue_cannot_launch_over_a_later_resumed_generation` (promptless Stop/Resume) and `PolicyRefreshServiceTests`. These and the wider reader list stay with rc under the [standing rules](../../orchestration-loop.md#standing-operating-rules).

## Performance budget

[Performance standards](../../testing-and-build.md#performance-standards) apply to both rows. **Any**, portable Server Integration / Slow, PostgreSQL 16. GET `/api/runner-defaults` revision 2 and GET `/api/session-runners` on December 23 confirmed an eligible default and eligible Linux and Windows platforms. Use default placement. `Antiphon.Tests` references `Antiphon.Server` with Core, Persistence, Migrations and runner integrations, and uses existing test support. No dependency change. Downstream consumers stay in rc.

- **Measured proxies.** [CARD-2269 cohort](2026-12-23-card-2269-evidence-and-scratch-retention-plan.md#performance-budget), December 14–22, 352 verified analyzer-off Linux Antiphon.Tests pairs with 1–16 results, Debian 12, 24 cores, load 2.06–61.81. Median paired execution 568.7 s. Nearest-rank p95 build 782.4 s, driver 140.6 s, paired 859.8 s and separate combined admission 210 s. Paired reference `20261219-150330-04ec` CP-2 at `532bea52b91f02b13071ffedaee39f314d7b328d`. The [investigation](../../investigations/2026-12-23-card-2248-a-start-retry-during-failed-launch-cleanup-returns-200-and-drops-its-prompt.md) measured a related seven-case Linux run at 137.6 s, including about 2.77 s between the original generation and receipt. Preserve the earlier 10 s timeout and two 5 s idle expirations as failures. Neither observation supplies a new-method p95.
- **Each row and batch** allows 470 s build, 15 s discovery and host, 30 s container/readiness, 35 s template migration or restore, 1 s clone, 4 s fixture seed and TestServer, 10 s body, 25 s teardown and 10 s other overhead. About 600 s per invocation, 15 s in the case plus teardown, **20 min** for red and green before admission. One native build and one test host per SHA, no cross-SHA reuse. Share assembly DB startup and template, one disposable clone, one harness and one HTTP host across all requests. No per-request startup. Zero CLI, Git, shell, runner or provider child starts per case in setup, product and teardown on Linux and Windows. Count launchers and container preparation separately per run.
- **Bounds.** Use a provisional 20 s case watchdog after fixture preparation, twice the 10 s body allowance. Keep cold setup outside that interval as in `UnavailableReadinessFixture`. Pass cancellation through HTTP, database and barrier waits. Use the [clock-aware idle join](../../../server/Application/Services/AgentSessionLaunchQueue.cs#L277) with a stationary test clock and the case token, plus independently bounded cleanup on cancellation. Keep the bridge's delivery clock contract. No product deadline is exercised. Use signals, immediate fake readiness and submission receipts, never sleeps, ordering dependence or widened product timeouts. Bound teardown separately at 50 s for a 25 s allowance. Pin build 27 min, driver 5 min, charged execution 29 min and admission 7 min, rounded up from twice the respective cohort p95s. The first import also spent 45 s bootstrapping the checkpoint tool outside these rows. Hard wall 36 min. New case and Windows estimates remain provisional under CARD-2248 / CARD-1563.
- Keep ignored `.antiphon/checkpoints/<run-id>/` reports, TRX, phase journals and build logs. Record SHA, OS, load, exact membership, queue wait, build, discovery, fixture phases, each HTTP and database wait, adapter events, filesystem and disposal spans, outcomes and unattributed time. Use [the timeout audit](../../timeout-audit.md) on up to 20 comparable routine successes per filter and platform within 14 days. Recalibrate to about twice measured p95, excluding reds. No timing-only repeats. Send any forecast or actual selection, batch, row or run over 30 min to Debug with timings.

## Activation

**Server only.** Plan and master publication require no restart. Follow [CARD-0495](../../orchestration-loop.md#0-what-the-orchestrator-may-read-and-what-it-must-send-out). Verify the rebased landing identity and reviewed rc inclusion in the canonical checkout. When the qualified rc tip is due, the activation owner restarts only the server if needed. Record expected and observed full SHA and `land-v2` via authenticated GET `/api/version`. Probe the deployed Start path on an isolated disposable canary with a confirmed held failed launch, then check the 409, zero acceptance and one complete transcript receipt on resend. Never force a failure on an operator session. If that boundary cannot be observed, record the feature probe as outstanding. Health alone gives no behavior evidence. No runner rollout, client build, migration or settings change.

## TestDesign handoff

Append the verification design and control mapping here. Move the single checkpoint table under that section. Bind the complete transcript assertions to the actual input and accepted generation. Keep the scope to D-1.

### Checkpoints

Both rows use the **Any** lane and the same new non-parameterized method. The base contains one class declaration and no matching method or suffix. Each row closes its own pushed commit.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2248-red/` | any-cleanup-red | `/*/Antiphon.Tests.Application/AgentSessionLaunchFailureTests/C2248_Cleanup_rejects_prompt_then_retry_delivers_once` | V-1, R-1 | 1 executed, 1 failure at 200 instead of 409, 0 skipped | 1 | 10 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2248-green/` | any-cleanup-green | `/*/Antiphon.Tests.Application/AgentSessionLaunchFailureTests/C2248_Cleanup_rejects_prompt_then_retry_delivers_once` | V-1, V-2, R-1, R-2 | 1 passed, 0 failed or skipped | 1 | 10 |

Import with `scripts/antiphon checkpoints import --plan docs/superpowers/plans/2026-12-23-card-2248-start-retry-during-cleanup-plan.md --out .antiphon/c2248-plan.yaml`. In that ignored manifest pin `timeouts.rowMinutes` to 27, each row's `timeoutMinutes` to 5 and `build.slotWaitMinutes` to 7. These pins replace the imported 30 min row default and separate the driver from the build. Use native output. Run only the selected row in the assigned worktree.

```sh
scripts/antiphon checkpoints run .antiphon/c2248-plan.yaml --rows "$row" \
  --expected-source-sha "$(git rev-parse HEAD)" --total-timeout 29m \
  --total-timeout-override-reason "CARD-2248 one paired build and driver at twice 859.8 seconds" \
  --hard-wall-timeout 36m
```

Set `row` to CP-1 or CP-2. Continue `wait` through exit 75. Exit 4 means unrun. Preserve unedited CHECKPOINT lines, clean source and verified build provenance, actual timings and fresh TRX method identities. No unlisted builds or tests.
