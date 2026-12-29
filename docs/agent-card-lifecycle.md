# Agent Card Lifecycle

CARD-0667's dormant terminal-seat integration does not settle a Blocked task or move its
card. With automatic release explicitly enabled, a completed remote worktree report can
relinquish its physical seat only through fresh conditional evidence. Its report, branch,
workspace and question remain. Answering a confirmed released attempt queues a new attempt
with retained context; it does not promise native provider conversation resume. Local and
deliberately warm Shared replies retain their existing same-session behavior.

Blocked stays open for the card. It is outside MaxOpenTasks and the role gate, which
count only Queued, Dispatched and Working, and it still occupies a runner seat
(CARD-1083). A Blocked session keeps its runner seat until parking releases it. The
operator-visible rows are SeatIdle for a live Blocked seat (orphan=false, with its park field), SlotOrphan for a seat with no live session or owner task, and attention key runner-seat-release:.
Parking is dormant: BlockedTaskParking:Enabled defaults to false and does not by itself
free the seat.

A ceiling hold (CARD-1610 S2) stays Working and consumes every existing open/in-flight
slot. It has a separate ceilingHold projection and exclusive typed Reply; it is not a
Blocked question. Continue/Extend record a finite bound without sending a delegate prompt
or moving the report watermark. At 720 elapsed minutes an ordinary decision refuses;
authenticated operator Extend or existing Cancel remains available. An unanswered hold
never grants automatic release. S2 requires S3's notices and successor fencing before land.

CARD-1610 S3 keeps a Failed outcome unchanged when a later complete report arrives. Its
original caller receives a distinct triage note with next=decide and superseder facts; no
stage, card transition or landing is inferred from the quoted report. A previously held
task may settle normally, but a newer same-card/role task since its dispatch forces a
decision and blocks automatic handoff admission. A different role alone is not a conflict.
Notice delivery remains WhenIdle and requires a complete correlated UserPrompt; an unknown
or reused recipient keeps visible debt and is never replaced with another recipient.

An accepted Reply changes a live Blocked task to Working; it does not itself free the runner seat. Use `continue` only for a Blocked question with standing authority; `refine` returns 409 on Blocked. While parking is disabled, do not assume an automatic release deadline.

An attributable provider usage-limit API error blocks its delegated task with
`SubscriptionQuotaExceeded` (CARD-0719). It keeps the session and worktree and leaves
`CompletedAt` null. The failure reason names the parsed reset and padded hold deadline
when known. Hold expiry alone does not resume the task: the orchestrator explicitly
chooses a replacement provider and re-dispatches. A Manual hold retains its source
and deadline when automatic evidence arrives.

Antiphon tracks two related but separate states:

- **Card status** is the board workflow location: `Backlog`, `InProgress`, `Review`, `Done`, `NeedsDecision`, or `Canceled`.
- **Agent session status** is the runtime process state: `Starting`, `Running`, `Stopping`, `Stopped`, or `Failed`.

`CardWorkflowRun` is a third state axis: one open run per card snapshots the selected
`PipelineDefinitionRevision`. A board's pipeline pointer outranks its project's default;
without either pointer the code-owned Standard pipeline applies. Queue assignment only
assigns a card and does not create a run. The first card-bound stage task creates the run
in the next rollout slice. A run's stage pointer follows tasks, and its status mirrors
stage activity; a card's board column remains its own state.

| Card state | CardWorkflowRunStatus | Meaning |
|---|---|---|
| Backlog / InProgress / Review | Queued or Running | A stage task may advance the run. |
| Done | Completed | The run has finished. |
| Canceled / archived | Canceled | The run was stopped with the card. |

## Status Rules

Moving or spawning a card into the board's active column moves the card to `InProgress` and claims it for an agent session.

When a queued agent attempt completes successfully, the card moves from `InProgress` to the board's `Review` column. This applies to both interactive card launches and orchestrated launches.

Orchestrator reconciliation also applies the same transition for already-claimed active cards whose latest run attempt is `Succeeded`. This repairs cards that completed before this lifecycle rule existed.

Interactive launches keep the successful session attached and running after the card enters `Review`. This lets a reviewer send follow-up comments to the same agent session from the diff review UI.

Orchestrated launches stop and release the successful session after moving the card to `Review`. They do not schedule a continuation after success because the next step is human review.

Failed launches release the claim and leave the card in its current workflow column. Retry scheduling remains an orchestrator concern.

Moving a card to a terminal column while a session is active stops the session and clears the claim.

Closing a card (Done or Canceled), `scripts/antiphon card close`, or archiving it also settles the delegated tasks bound to it (CARD-0738). A task that has not started — Queued, Blocked, or Dispatched whose own brief queue row is still Pending, or that has no brief and no turn prompt since dispatch — is canceled. The reason names the card and carries the card's close or archive reason. A task that has started (Working, or Dispatched whose brief was Sent, or whose transcript shows a turn prompt when no brief row exists) is not stopped: it gets one Warning event and one `CardClosedWhileWorking` attention row, and a human cancels it or reopens the card. "Started" is that brief row, then the transcript, never the task status. Reopening the card resurrects nothing; retry still exists. `POST /api/agent-tasks/closed-card-sweep` lists open tasks whose card is already terminal or archived and cancels them only when `apply` is true. A task created after the close, including a post-Done Mutation, is left alone.

The sweep still leaves a task created after the close uncanceled, including a post-Done `Mutation`. `CreateAsync` (ordinary create and a new handoff child) returns 409 `card_implementation_closed` for `Code`, `Custom`, `Debug`, `Docs`, `Merge`, `Commit`, and `Deploy` when the resolved card is Done, Canceled, or archived. That resolution includes an explicit card, the first `CARD-nnnn` in the title, the caller parent's card, and a follow-up's card. Unbound creates stay admitted. `CreateMergeTaskAsync` and `CreateCommitTaskAsync` copy the parent card and do not apply this refusal.

On an ordinary create, `card_implementation_closed` and `card_admission_changed` are decided before the capacity preview and before BaseTask git errors (`worktree_base_*`). A closed card that is also at capacity returns `card_implementation_closed`. SourceLanding makes the decision inside the card transaction before the open-gate capacity check and Git inspection. A new handoff child also makes the decision inside the card transaction. Its host-capacity check (`handoff_capacity_held`) and the fallback capacity check used when `DelegationOpenGate` is absent can refuse first. The injected open gate and Git inspection come after the card decision.

## Blocked by another card (CARD-0100)

A card is held when it has a `BlockedBy` relationship whose blocker is open. A blocker is resolved
when it is archived or its status is `Done` or `Canceled`; any other status, including one the
server does not know, keeps it open. The rows persist: the hold is computed at read time by
`CardBlockers`, the one helper behind the API `resolved` flag and the three pickup reads below.

| Behaviour | Named test | What it asserts |
|---|---|---|
| The orchestrator tick (`OrchestratorService.LoadEligibleCandidatesAsync`) skips a held card in an active column and dispatches it on a later tick once the blocker is `Done`. | `OrchestratorServiceIntegrationTests.PollTick_skips_a_card_with_an_open_blocker_and_dispatches_after_the_blocker_closes` | First tick: zero sessions for the card, no owner, adapter not started. After the blocker moves to the Done column: one session for the card, none for the blocker. |
| The pipeline snapshot (`GET /api/agent-tasks/pipeline`) leaves a held Backlog card out of `investigateBacklog.total` and `items`, counts it in `blocked` and lists it in `blockedItems` with `blockedBy` (open blocker identifiers, top five by rank). A card whose only blocker is `Done` stays a candidate. With nothing held, `blocked` and `blockedItems` are omitted from the JSON. | `AgentTaskPipelineStatusTests.C100_investigate_backlog_omits_blocked_cards_and_lists_them_as_blocked` | `total` 2 with items cards 1 and 3; `blocked` 1; the single blocked item is card 2 with `blockedBy` `["CARD-0001"]`; an empty backlog DTO serializes as `{"total":0,"items":[]}`. |
| The expectation watchdog's `EligibleBacklog` (`ExpectationSnapshotReader.ReadBacklogAsync`) leaves a held Backlog card out; a `Done` or archived blocker releases it; the open blocker itself stays eligible. | `ExpectationSnapshotTests.C100_Backlog_candidates_exclude_cards_with_an_open_blocker` | `EligibleBacklog` 4; the candidate ids are the eligible card, the two released cards and the open blocker. |
| The resolved set is archived, `Done` or `Canceled`; reopening or unarchiving the blocker re-opens it without a write. | `CardRelationshipApiTests.Resolved_follows_the_blockers_Done_Canceled_archived_state_and_reopen` | The API `resolved` flag over each transition. A `Canceled` blocker and a reopened blocker at pickup are not covered by a test. |
| Explicit task creation (`POST /api/agent-tasks`, `scripts/antiphon delegate`) on a held card is not refused (OD-3); the hold is a pull rule only. | none | Not covered by a test; no task-creation line changed. |
| A held card raises no attention item and pushes nothing to an external tracker. | none | Not covered by a test. |

## Importance and urgency

Cards store two named axes; a single `priority` number is not an API field (a request that still sends it is a 400).

- **Importance** (`Low | Normal | High | Critical`, default `Normal`) is a human rating and does not drift. `Critical` is reserved for work that changes how everything else gets done or is actively costing us.
- **Urgency** (`Normal | Soon | Now`, default `Normal`) is a human rating of the cost of delay. An optional `dueAt` escalates *effective* urgency: a date within 14 days implies `Soon`, within 3 days or already passed implies `Now`. There is no automatic decay. `urgentSince` is set when urgency rises above `Normal` and cleared when it returns, so the Home rail can show how long a card has been rated urgent.
- **Rank** is derived at read time: `rank = 13 − (3·importance + 2·effectiveUrgency)`, lower sorts first. Board columns, orchestrator dispatch, the Home *Up next* rail and the `docs/cards/` index all sort by this. Ties break by `position` (placed cards first, dense `1..n` inside the cell; null = unplaced, last), then `dueAt` (earliest first, null last), then `CreatedAt`.
- **Position** (CARD-0098) is a stored ordinal inside the current (column, rank cell) only. It carries no tier information. Anything that changes the card's column or axes (`Importance` / `Urgency`) clears it; a `dueAt` change does not. Dispatch (`LoadEligibleCandidatesAsync`) reads the same key as the board. Write it with `PATCH /api/cards/{id}/position` or `scripts/antiphon card reorder`.
- **Quadrant** is the Eisenhower cell for grouping, not the sort key: important = `High` or `Critical`; urgent = effective urgency ≠ `Normal`. The four cells are `DoFirst`, `Schedule`, `Clear` and `Someday`. Rank is not monotone across those bands.

- **Importance carries a provenance** (`Auto | Human`, CARD-0327). The tracker sync writes `importance` on an import-origin card only while provenance is `Auto` (an explicit `priority:*` label wins; absent one, an operator-authored issue defaults `High`, else `Normal`); any explicit content edit that sets `importance` makes it `Human`, and a `Human` card is never touched by the sync again. A non-operator-authored import-origin card that is still `Auto` and still in Backlog is `needsHumanReview` — shown as a `review` chip and an attention row — and is cleared only by a human rating it (an explicit `Normal` counts), moving it out of Backlog, or archiving it.

Blocking is its own signal (CARD-0100) and does not feed urgency. The board shows an importance chip for `Critical`/`High`/`Low` only and an urgency badge when effective urgency is not `Normal`; the undifferentiated default is unbadged.

## Delegated work — cards move themselves (CARD-0040)

Everything above is the **card-spawn path**: a card that owns an agent session (`Card.OwnerSessionId`),
moved by `SpawnAsync` and by `CardLifecycleTransitions.TryMoveToReview`, with `system` as the actor on
the revision. Most work on this deployment is not that shape — it is a **delegated task**, and until
CARD-0040 a task had no link to a card at all, so a card whose work ran as a delegate sat in whatever
column a human last dragged it to.

**The link.** `AgentTask.CardId`, resolved once at creation in this order:

1. an explicit `--card` on `scripts/antiphon delegate` (`CARD-0040`, `card-40`, `#40`, `40`, or the guid) —
   a value that resolves to no card is a **422**, never a silent no-binding;
2. the parent task's card, the followed-up task's card, or the conflicted task's card for an
   auto-spawned Merge task;
3. the **first** `CARD-nnnn` in the title — which is why the house habit of leading a brief's title
   with the identifier is worth keeping. A title naming several cards binds the first and records a
   `Warning` event naming the rest.

`Role = Check` rows never bind: a check-in interpretation is about a task, not a card. Identifiers are
unique per **board**, not globally, so resolution walks the narrowest scope that answers — the boards
this caller demonstrably works, then the boards of projects whose checkout contains the task's
repository, then every board — and demands uniqueness inside it. Ambiguity binds nothing and says
which boards collided; unbound is never an error, the task simply runs and the card does not move.

**The transitions.** `CardWorkTransitionService` sweeps every 60 s (`CardTransitions:IntervalSeconds`)
over durable rows only — no session status, no transcript, no runner:

| Evidence | From | To |
|---|---|---|
| a bound task is `Dispatched` / `Working` / `Blocked` | Backlog, Review | **In Progress** |
| the newest event is a task settling `Succeeded`, and nothing is open | Backlog, In Progress | **Review** |
| the newest dated settlement is `Failed` or `Canceled` and no work is pending or open | In Progress | **Backlog** |

A successful settlement can take a Backlog card straight to Review. A failed or canceled
attempt leaves Backlog and Review in place. The sweep defers a tie between success and failure.
Check, Distill, Diagnose and GitHub review pickups are excluded throughout.

For a return to Backlog, even an unstamped Dispatched, Working or Blocked task vetoes the move.
Queued work also vetoes return without triggering a dispatch move. The writer locks the card
against task admission and requires the scanned version, In Progress status and same winning
task, outcome and completion time. A standard Backlog move clears the active hold, preserves
assignment and queue position, and starts no session. The card change is broadcast after commit.
Existing eligible cards return on the next enabled sweep.

**The last word wins, and a human move is a fact.** The sweep acts only when the evidence timestamp is
NEWER than the card's latest `Move`/`Reopen` revision (`UpdatedAt` for a card with no history). Drag a
card out of Review with a reason and nothing overrides you; the next dispatch is newer and moves it
again, which is correct. The same rule is what makes the sweep idempotent — its own `Move` row becomes
the new last word.

**The two paths never touch the same card.** The sweep skips any card with `OwnerSessionId != null`,
which is exactly the population the card-spawn path above owns. It also skips archived cards and
anything in `NeedsDecision`, `Done` or `Canceled`. The actor on its revisions is **`card-transitions`**,
deliberately not `system` — that name already means the RunAttempt path.

An automated move calls `ApplyColumnMove` directly (like `ReopenAsync`, unlike `MoveAsync`), so it is
structurally incapable of spawning. It sets `AutoDispatchHeldAt` on every active landing so the
orchestrator tick cannot start a card session on top of the delegate, and dequeues on a Review landing
so a finished card never sits at an agent's queue head (the CARD-0001 respawn loop).

**Stale is detection, not repair.** A card In Progress past `CardTransitions:StaleAfterDays` (7) with
no open bound task, no live session and no owning card session becomes a Warning
`AttentionKind.CardStalled` row in `GET /api/attention`, naming the last bound task's outcome. Nothing
un-stalls it automatically — move it, or start something.

**The delegated-task sweep stops at Review.** CARD-2667 adds a read-only publication warning
with a suggested close reason or a hold. See [the operator sweep](orchestration-loop.md#7-close-the-card--orchestrator-writes-the-verdict-haiku-executes-it).
CARD-1281 adds a separately gated, explicit
publication close action; it is disabled by default and its routes await S6 registration.
Closing through that action requires a current Final/Full Review, structured confirmed
publication for the implementation Code owner, an immutable acceptance revision and no open
bound task (including Queued). Acceptance and deployment evidence, the explicit empty-category
decision and any same-board pending companion are recorded before close. A fresh acceptance
revision must bind O/L after pre-publication readiness; readiness is metadata while the card
stays Review.

`CardTransitions:PublishedClose` accepts Disabled, Shadow or Enabled. Shadow writes one
`CardCompletionShadowEvent` for the acceptance (proposed close, no expected close and no
adjudicator) and leaves the card in Review. Enablement requires matching
`PublishedClosePolicyRevision` / `PublishedCloseDecisionRevision` and at least 30 distinct
publication events. The cohort is `PublishedCloseShadowObservations` plus adjudicated durable
rows, one per operation. When both exist for an operation they must agree on acceptance,
proposed close, expected close, and adjudicator. Each event still needs its retained
acceptance and publication. The adjudicator must differ from that acceptance's actor by an
ordinal comparison. Any disagreement refuses enablement. Test fixtures do not qualify this
live Q-4 cohort.
The explicit acceptance PUT/GET and complete-published POST authenticate operators or scoped
orchestrators; supplied actor fields confer no authority. They add no new board column or
automatic dispatcher. S6 owns registration and HTTP integration qualification.

The completion transaction locks card, workflow and sorted Review/owner task rows in that
order, rechecks the original token and acceptance/workflow/policy revisions, and commits the
Done move, dequeue, completed workflow run, cleared active-run pointer, and unique close
receipt together. A succeeded Code task on the same card, other than the acceptance owner,
blocks the close until that sibling has its own published landing. A succeeded task in another
role does not. After commit, the close captures the assigned agent's review checkpoint and
pushes a linked external tracker the same way a manual move to Done does. A newer human move
or hold wins through the token fence. CardChanged follows those writes; after a lost response
or event failure, authorized GET returns the durable receipt. Cleanup debt and pending PCs
remain recorded independently.

## Diff Review Comments

Review comments from the card diff include the card identifier, file path, side, and selected line or line range before the comment text. The UI selects a single line from its comment action and extends same-file, same-side selections with Shift-click. If a matching agent session is running, the comment is sent to that session as channel input. If no agent session is running, Antiphon starts a new interactive agent session on the card with the review comment as the launch prompt.

## Review Column

The success transition targets the first board column whose `CardStatus` is `Review`, ordered by `ColumnOrder`. If a board has no review column, or if the card has already reached a terminal column, completion does not move the card.

A `StageOutcome` finding row (CARD-0272 — a land op's own Rebase/Verify/Cleanup rows, a delegate's self-reported `[antiphon-finding:…]` line, or an orchestrator override) is evidence attached to a task and card, never a card move by itself; only the transitions above move a card.


<!-- CARD-0254 preserved source begins -->

## CARD-0254 preserved operational detail

### Preserved Gotcha #2

- **A card's decision question lives on its move/reopen revision and the attention feed — never add a column for it, and never route a decision through the alert sinks.**

### Preserved Gotcha #57

- **A card with a bound task moves ITSELF, and a manual move after the evidence is respected** (CARD-0040): `AgentTask.CardId` is resolved once at creation - an explicit `scripts/antiphon delegate create --card CARD-nnnn` (422 if it names no card), else the parent/follow-up/merge task's card, else the FIRST `CARD-nnnn` in the title, never for `Role = Check`. Identifiers are unique per BOARD, so resolution walks caller-boards -> repo-matched project boards -> every board and binds only on uniqueness inside the scope that answers; ambiguity binds nothing and warns. `CardWorkTransitionService` then sweeps every 60 s over durable rows only (never session or transcript liveness): Backlog/Review -> **In Progress** while a bound task is Dispatched/Working/Blocked, Backlog/InProgress -> **Review** when the newest evidence is a `Succeeded` settle and nothing is open, and InProgress -> **Backlog** after a dated `Failed`/`Canceled` settlement with no success tie or live or queued peer. The return preserves assignment and clears the hold under the admission lock. **The edge trigger protects manual moves** because it acts only when the evidence is NEWER than the card's last Move/Reopen row (`UpdatedAt` with no history), so a human who drags a card back is never overridden, and the sweep is idempotent because its own row becomes the new last word. The actor is `card-transitions`, NOT `system` (that name means the RunAttempt/card-spawn path), and the two paths never collide because the sweep skips every card with `OwnerSessionId != null`. An automated move calls `ApplyColumnMove` directly like `ReopenAsync`, so it cannot spawn; it sets `AutoDispatchHeldAt` on an active landing (CARD-0087) and dequeues on Review (CARD-0001). A card In Progress past `CardTransitions:StaleAfterDays` (7) with nothing open and nothing live becomes a Warning `AttentionKind.CardStalled` row - detection only, nothing un-stalls it (CARD-0153's rule). **Review -> Done is NOT automated** — CARD-0039 shipped the ranking axes; closing a card is still a human move. Pinned by `AgentTaskCardBindingTests`, `CardWorkTransitionServiceTests`, `AttentionServiceTests`.
<!-- CARD-0254 preserved source ends -->

## Card-file publication (CARD-0408)

[Card-file privacy](card-file-privacy.md) owns opt-in settings/status/sync, the
explicit private-notes boundary, private snapshots, revocation and cleanup.
Boards default off and Unknown repository visibility blocks publication. Private
notes do not appear in ordinary DTOs or generated markdown. Outcome and archive
reasons remain public fields on eligible cards. Cleanup pending is independent of
card/session state; disabling the feature freezes existing exports.

## Post-land verification (CARD-0478)

An implementation card may be Done after ordinary V/R, separate Review, confirmed publication,
a durable linked companion obligation and explicit deployment/acceptance conditions. Its close
reason names C/O/L, Review and pending Mutation; it does not claim PC-clean. The ordinary
same-board companion tracks SourceLanding Mutation independently. No new CardStatus is added,
no successful task automatically closes it, and findings never automatically reopen the original.
Use the explicit commissioning/resumption/triage recipe in [orchestration-loop.md](orchestration-loop.md).
Canceled/superseded verification records reason and successor, never Done/Clean. Decisions belong
on existing move/reopen revisions and attention, never an alert sink.

`POST /api/agent-tasks` accepts optional `sourceLandingOperationId` (full GUID), exposed by
`scripts/antiphon delegate create --source-landing`. Only fresh Worker/Mutation/Worktree with a distinct same-board
companion, same authorized repository/project and structured confirmed publication is accepted.
`GET /api/agent-tasks/{id}` exposes sourceLandingOperationId, sourceLandingSha and
verificationCleanupResidue. Same-O Queued/Dispatched/Working/Blocked admission is serialized;
conflict includes the existing task ID. Provider/capacity refusal retains the companion; no fallback.

`POST /api/agent-tasks/{id}/cleanup-verification` (no body), or
`scripts/antiphon delegate cleanup-verification <task-id>`, irreversibly seals terminal sourced task admission
and freezes all accepted generations. It imports exact runner-owned receipt bytes before guarded
removal, returns separate directory/registration/branch facts and residue, and never kills or lands.
Missing/unsupported/unknown custody, live owners, dirty source or unknown outputs retain the tree.
Repeat cleanup through this endpoint after resolving evidence; never force-remove or delete the
external verification/runner ledgers. A restored Failed/Canceled run can clean without changing
its verdict. See [testing-and-build.md](testing-and-build.md#verification-restoration-contract-card-0478).

## Provider input decision (CARD-1518)

A current Claude permission/question dialog raises a diagnostic attention row and
one durable caller note. It does not change the task/card status or add a column.
The caller arranges an authorized decision; any human question belongs on the
existing NeedsDecision move/reopen revision. The original task deadline remains
in force. A Failed task stays terminal and rejects Refine even if its session is
still alive. Preserve its worktree and pending queue before explicit seat recovery
or commissioning a separate replacement attempt.
