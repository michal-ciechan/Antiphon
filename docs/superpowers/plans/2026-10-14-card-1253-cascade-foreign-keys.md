# CARD-1253 remaining cascade foreign keys

Original Code/landing owner: f3a5b136-0402-405d-88cd-4b3875b5d366.
Base: c637b74eea51bb88cf0d2137c05672692ab909dc (fast-forward from assigned 2a64db19bea886657526100ff92a6af4aad2f67f).
Round: Final. Restart: server after landing; no restart during Code.

## Implementation

S1: Commit tests first. Real PostgreSQL fixtures exercise both project force-delete and
board delete, with another project and sibling board, and a failure after card deletion.
Run CP-1 against unchanged production code to establish the guarded defects.

S2: Explicitly delete nudges selected by doomed comment IDs and decision questions selected
by doomed session IDs before those parents, within the existing caller transaction. Preserve
force-delete safeguards, history, FK definitions and error propagation. Run final CP-1/2/4.

The Done cleanup executors remain unregistered. Activating them requires coordinating
deletion with in-flight recovery records; activation is outside this task.

## Verification design

V-1: `Nudge_audit_comments_are_deleted_only_with_their_board_or_project` (2 cases): literal
absence and survivor-body/FK assertions; destination session deliberately belongs elsewhere.
V-2: `Decision_questions_are_deleted_by_session_even_when_the_task_belongs_elsewhere`
(2 cases): absence and preserved answers, with a task in another project.
V-3: `Later_failure_restores_nudges_or_questions_and_all_parents` (4 cases): exact injected
failure after card deletion; fresh context proves dependents, parents and owner links restored.
V-4: `Restrictive_task_history_survives_while_card_cleanup_is_removed` (2 cases): actual
restrictive rows survive with their task, while card cleanup endpoint/target/generation/revision
are removed in order. `Restrictive_foreign_key_inventory_requires_an_explicit_deletion_probe`
compares the EF model against a hand-written 15-link inventory.
R-1: Full `ProjectDeletionTests` (20), including existing workflow refusal, last-board workflow
preservation, confirmation, agent detachment, session and CARD-1244 cleanup/rollback cases.
R-2: Full `BoardProjectArchiveApiTests` (2) and `CardFilePrivacyOwnershipAcceptanceTests` (16).
R-3: Deferred disclosure: the proposed bounded whole Unit follow-up is not run, per the
caller's closing scope clarification. It is outside this task's remaining verification and
is not a passing result. The earlier broad CP-3 attempt and its timeout remain recorded below.
No further whole Unit run or wait is authorized on this loaded host. No full assembly run.
R-4: Full `SessionStateWarmupTests` (16) and `CardFileBoardLookupTests` (45), discovered by
the delete-path caller audit: committed/rolled-back session projection and board lookup invalidation.
Manual M-1: inspect the complete model snapshot for every Restrict/NoAction link into Card,
CardComment, CardRevision, AgentSession, AgentTask, Board and Project. Confirm the runtime
inventory matches it. M-2: evidence-policy diff, pushed-ref equality, clean tree, merge-tree.

### Foreign-key audit

| Link | Ordinary probe | Expected classification |
|---|---|---|
| ExpectationNudge.AuditCommentId -> CardComment | V-1, V-3 | newly fixed |
| AgentTaskDecisionQuestion.AgentSessionId -> AgentSession | V-2, V-3 | newly fixed |
| AgentTask.ParentTaskId -> AgentTask | V-4 child parent retained | parent task survives |
| AgentTaskDispatchWarningIntent.TaskId -> AgentTask | V-4 warning retained | parent task survives |
| AgentTaskLandRequest.TaskId -> AgentTask | V-4 request retained | parent task survives |
| AgentTaskLanding.TaskId -> AgentTask | V-4 landing retained | parent task survives |
| Board.ProjectId -> Project | V-1/V-2/V-4 and R-1 | handled by cascade order |
| CardWorktreeCleanup.CardId -> Card | V-4 and R-1 CARD-1244 | handled by cascade order |
| CardWorktreeCleanup.DoneRevisionId -> CardRevision | V-4 and R-1 CARD-1244 | handled by cascade order |
| CardWorktreeCleanupTarget.TaskId -> AgentTask | V-4 and R-1 CARD-1244 | target deleted, task survives |
| TaskWorktreeMirrorBinding.TaskId -> AgentTask | V-4 binding retained | parent task survives |
| TaskWorktreeRetirement.TaskId -> AgentTask | V-4 retirement retained | parent task survives |
| VerificationExecution.TaskId -> AgentTask | V-4 execution retained | parent task survives |
| WorktreeCleanupAttempt.TaskId -> AgentTask | V-4 attempt retained | parent task survives |
| Workflow.ProjectId -> Project | R-1 workflow refusal/last-board preservation | cannot delete referenced project through these services |

All 15 are Restrict; no explicit NoAction link targets these parents. The scan also inspected
all other target links, which are Cascade or SetNull (no omitted default-delete links).

### Pending positive controls

Mutation owns deliberate mutants, red/restore/green and missing-control discovery.
PC-1: omit/misorder nudge deletion, V-1 (board and project variants).
PC-2: broaden nudge selection, V-1 (sibling and other-project variants).
PC-3: omit/misorder question deletion, V-2 (board and project variants).
PC-4: select questions by task ownership, V-2 cross-project task variant.
PC-5: broaden question selection, V-2 (sibling and other-project variants).
PC-6: move dependent deletion outside caller transaction, V-3 (nudge/question x board/project).
PC-7: delete surviving task/history, V-4 (board and project variants).
PC-8: omit cleanup leaf ordering, V-4 endpoint/target/generation variants.
PC-9: remove workflow safeguard, R-1 force-delete workflow refusal variant.
All pending SourceLanding Mutation; candidate artifacts belong under docs/superpowers/mutations/.

### Cost

One build per committed source group, shared by all its rows. Expected 8 minutes for red S1,
14 minutes for the scoped final S2 rows, plus authoring, receipts and review preparation.
The historical Unit attempt is disclosed below, not queued again. No repetition after green.
The checkpoint tool bootstrap is the only planned unlisted build and takes a build slot.

### Repair F1 (Review 3407870c)

Repair Code task: bb848929-c0b9-4862-94fe-b1929ed9c255; original landing owner unchanged.
Production baseline: 0cf2d997e138996a9f5af3644b0072c562a74785.
V-5: `Holding_nudge_refuses_delete_preserves_composer_and_allows_audited_release`
(board/project x Attempting/Uncertain/Unconfirmed, 6 cases) exercises the real HTTP routes,
409 code/detail, retained graph and real queue gate, then operator release audit and successful delete.
V-6: `Nonholding_nudge_allows_delete_while_another_board_hold_survives`
(board/project x None/Confirmed/Refused/Submitted/Released, 10 cases) covers successful scoped
deletion while an unrelated audit board still holds the surviving session.
R-5: Full `ExpectationDirectDeliveryTests` and `ExpectationHoldReleaseEndpointTests`
exercise the shared holding-state predicate used by queue, release and deletion.

| Behaviour | Named test | What it asserts |
|---|---|---|
| Delete refuses an audit nudge holding a surviving session | Holding_nudge_refuses_delete_preserves_composer_and_allows_audited_release | Both routes return 409 with release route; graph and composer hold survive; audited operator release permits deletion |
| Terminal nudge deletion remains scoped | Nonholding_nudge_allows_delete_while_another_board_hold_survives | Five non-holding states delete; a different board's hold remains effective |

PC-10 pending: omit refusal or omit one holding state, V-5 (board/project x three states: 6 variants).
PC-11 pending: broaden blocker outside doomed comments, V-6 (board/project: 2 variants).
PC-12 pending: treat Released as holding, V-5 release-followed-by-delete (board/project: 2 variants).
PC-13 pending: move refusal after a destructive statement, V-5 (board/project: 2 variants); the command interceptor requires zero non-query SQL before refusal.
PC-1..PC-13 remain pending SourceLanding Mutation, including missing-control discovery.

Repair S1 runs CP-1 red against unchanged production, then repair S2 reruns CP-1 plus
CP-2/CP-4/CP-5 after implementation and the requested master merge. One test-project build
per committed source group; a second build is necessary for red/green source separation.
R-3 remains deferred under the explicit repair brief. R-4 retained for cumulative coverage.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Tests -> bin-1147dfb0/` | cascade-fks | `/*/*/(ProjectCascadeForeignKeyTests*)/*` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, V-8 | 41 cases, 0 failed/skipped; S1 first run intentionally red | 41 | 8 |
| CP-2 | S2 | CP-1 | deletion-regressions | `/*/*/(ProjectDeletionTests*)\|(CardFilePrivacyOwnershipAcceptanceTests*)/*` | R-1, R-2 | Combined with CP-2-cards, all 38 cases, 0 failed/skipped | 36 | 3 |
| CP-2-cards | S2 | `tests/Antiphon.Server.Cards.Tests -> bin-cards-cp-2/` | deletion-regressions-cards | `/*/*/BoardProjectArchiveApiTests*/*` | R-1, R-2 | Run the selected card and board cases. Apply the combined expectation in CP-2. | 2 | 3 |
| CP-4 | S2 | CP-1 | deletion-consumers | `/*/*/(SessionStateWarmupTests*)\|(CardFileBoardLookupTests*)/*` | R-4 | all 61 cases, 0 failed/skipped | 61 | 3 |
| CP-5 | S2 | CP-1 | expectation-hold-regressions | `/*/*/(ExpectationDirectDeliveryTests*)\|(ExpectationHoldReleaseEndpointTests*)/*` | R-5 | 18 cases, 0 failed/skipped | 18 | 4 |

S1 runs CP-1 by explicit row selection before the S2 implementation; S2 reruns the same row
and runs CP-2/CP-4 once. Outputs from red S1 are removed before the final fresh build.

CP-3 is retained as historical evidence, outside the executable checkpoint table: its original
whole Unit filter was `/*/*/*/*[Category=Unit]`, with a 7-minute estimate and unchanged
21-minute deadline. Removing its executable row does not change its recorded timeout or receipts.

## Code outcome (2026-10-14)

Implementation SHA: `44fb572e67122b18847378a4f733b0560209b323`. V-1 through V-4 and
R-1/R-2/R-4 passed: 110 integration cases, zero failures/skips. The eight new failure
cases were red on unchanged production before the fix. All 15 audit links have live
probes; no further restrictive-FK deletion blocker was found.

R-3 bounded follow-up: NOT RUN, DEFERRED by the caller; not a completion gate for this
scoped handoff. The earlier CP-3 attempt reached its unchanged 21-minute deadline without a terminal TRX.
Its partial log contains 19 failures and 37 Windows-only skip messages. A focused base
probe at `c637b74eea51bb88cf0d2137c05672692ab909dc` executed all 19 failed methods and
reproduced all 19 failures. The initial base filter selected zero tests; the documented
method-prefix wildcard repair reused that build. Both attempts are retained as unlisted,
necessary failure-triage evidence. The 19 failures are inherited; the 37 Windows-only skips
remain unqualified. The Unit timeout itself was not repeated at base.

CP-1/CP-2/CP-4 clean receipts validated at the implementation SHA. The entire selection
does not qualify as clean whole Unit evidence. The caller explicitly closed further Unit
work as out of scope. V-1 through V-4 and R-1/R-2/R-4 are the completed ordinary verification
for this handoff; next is Review with R-3 deferred and its historical evidence disclosed.
No timeout or assertion was loosened. All PC-1 through PC-9 variants remain pending for
SourceLanding Mutation. Original landing owner remains `f3a5b136-0402-405d-88cd-4b3875b5d366`.

Full report, unedited checkpoint lines, per-class counts, native skip roster and pending
PC variants: `.antiphon/task-f3a5b136.md`.

## F1 repair outcome (Code bb848929)

Tested source: 571f40fbfdfeda1dd49d658db409c35e833193a0, after merging fetched master
666c75d9fa1f64dde6fabcaf69b99c834cd3c951. V-5's six state/entry-point cases failed at
HTTP 409 assertions on production baseline 0cf2d997e (tests-only commit ec09bd5c2).
CP-1/CP-2/CP-4/CP-5 then passed 27/38/61/18 cases: 144 passed, zero failed/skipped.
The four-row receipt validated with clean source and verified build provenance.
V-1..V-6, R-1/R-2/R-4/R-5 and M-1/M-2 are complete for the commissioned scope.
R-3 remains NOT RUN / DEFERRED under the explicit repair brief. PC-1..PC-13 remain
pending SourceLanding Mutation. No deliberate mutation ran; next is Review.

An initial green-source run was stopped during its build because a blank line excluded
CP-5 from the imported table; zero tests ran. The corrected import selected four rows.
Full counts, aborted-build disclosure, bootstrap reasons, receipt paths and unedited
CHECKPOINT lines are in .antiphon/task-bb848929.md. Restart: server after landing.

## Repair F1/F2 (Review 3d019d19, Code 1147dfb0)

V-7: `Nudge_inserted_and_claimed_after_hold_check_refuses_delete_and_preserves_hold`
(board/project, 2 cases) schedules a separate committed comment/nudge insert and Attempting
claim after the initial check, before the dependent delete. It asserts HTTP 409, restored
parents and audit, retained Attempting row and the real surviving composer's hold.
V-8: `Holding_state_without_a_current_destination_generation_allows_delete`
(board/project x three holding states x stale generation/missing session, 12 cases) asserts
the release route has no eligible hold (empty IDs or 404), followed by successful scoped deletion.
V-5 retains the six current-generation refusal/release/deletion cases.
R-5 retains the full direct-delivery and release endpoint classes for the shared filter.

The final nudge DELETE returns its removed rows for a current-generation hold check within
the caller transaction. A raced holding row triggers the existing 409 and rollback. The
initial locked check retains V-5's before-write refusal for existing holding rows. The shared
filter combines the holding-state expression, destination existence and normalized generation.

S1: CP-1 on tests-only production baseline b452f633d (expect V-7/V-8 red).
S2: CP-1/CP-2/CP-4/CP-5 after repair and the fetched-master merge, one shared build.
Use row-timeout 40m and total-timeout 150m as commissioned, serial rows, no keep-outputs.
R-3 remains deferred. No full assembly run or proof repetition is planned.
PC-14 pending: omit returned-row hold check, V-7 board/project variants.
PC-15 pending: omit destination existence or generation matching, V-8's 12 variants.
PC-1..PC-15 await SourceLanding Mutation; no deliberate mutants in Code.

### F1/F2 repair outcome (Code 1147dfb0)

V-7's two race cases and V-8's twelve stale/missing-destination cases failed at the intended
HTTP assertions on tests-only SHA 3189e5f0f774f92e39a1de81777c9a783dd2722c, whose production
code matches b452f633d. The existing 27 cascade cases passed at that baseline.
After repair and the fetched-master merge, tested SHA 67b9c85724a73752e32411c2d0e385475a031036
passed CP-1/CP-2/CP-4/CP-5 with 41/38/61/18 cases (158 total), zero failures/skips.
Both receipt validators returned VALID with clean source and verified build provenance.
V-1..V-8, R-1/R-2/R-4/R-5 and the manual FK audit passed. R-3 remains NOT RUN / DEFERRED.
PC-1..PC-15 remain pending SourceLanding Mutation. Full counts, publication checks and
unedited receipt lines are in .antiphon/task-1147dfb0.md. Next: Review; restart: server after landing.
