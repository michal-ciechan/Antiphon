# CARD-2452 — resolve other reviewers' outdated threads

Plan date: 2026-12-14. Card CARD-2452 (Antiphon board, follow-up of CARD-2154 / GitHub #66). Stage: Plan. The brief asked for one product change, closed checkpoint rows, red-before-green witnesses, guards mapped to positive controls, and the doc rows. It did not fold TestDesign into this dispatch.

Ground truth was read on `origin/master` `f07b520e00344250aacf80b7bff539d6c22000d5`, which is this branch tip. CARD-2154 is an ancestor (`57deaab945`). No production path resolves an outdated thread. `GET /api/runner-defaults` and `GET /api/session-runners` were not reachable from this runner (connection refused on port 17202). The checkpoints are portable Unit tests. Omit `--runner` and `--platform`.

Two plan slices, one product change. S1 adds the failing tests. S2 makes them pass and edits the three docs. Separate `After` tokens are required so the red row and the green row bind to different commits. No new setting, no migration, no route, no workflow-node edit.

No input-waiting session is added. Parking stays disabled, so nothing here sets a release deadline (CARD-1083). This plan commit does not land. Publication of the markdown is the caller's land of the pushed task branch.

`ReviewThreadVerdicts` stays the owner of the verdict rule. `ReviewFindingSync` stays the owner of the host write. No new seam, so the deletion test does not apply. Application still does not parse GitHub JSON.

## Decisions

- **D-1. The same two flags, both still default false.** On a verdict pass, resolve an external finding whose status is already `Outdated` when `ResolveOthersThreads` is true, or when `ResolveOthersOnAuthorApproval` is true and that thread's author has an `APPROVED` review with `SubmittedAt` strictly after `finding.CreatedAt`. Login match, the bare `[bot]` strip, one list read per pass, and a `CodeHostException` that skips only the approval rule are the existing `ApprovedSinceAsync` (`ReviewThreadVerdicts.cs:153-172`). `ResolveOthersThreads` short-circuits that read, as it does for an addressed thread. No model call. Under both defaults the current reply-only behaviour is unchanged.
  Rejected: a new setting; defaulting either flag on; resolving every outdated thread.
- **D-2. "Outdated" is the finding status, already set from GraphQL `isOutdated`.** The verdict pass does not re-read the host. `FollowState` sets `Outdated` only for an external finding that is still open (`Open`, `WillFix`, or `Disputed`) when `CodeHostReviewThread.IsOutdated` is true (`ReviewThreadSync.cs:300-304`). That flag is GraphQL `reviewThread.isOutdated === true` (`GitHubCodeHost.cs:710`). The thread query already selects `id isResolved isOutdated path line originalLine` (`GitHubCodeHost.cs:586-591`). It does not select `position`. A null `line` is not the signal; the stored line is `line ?? originalLine` (`GitHubCodeHost.cs:711`). REST `position` appears only as a comment-matching fallback when a review is posted (`GitHubCodeHost.cs:529`) and is not an outdated signal. A thread that is both resolved and outdated becomes `Accepted` on the resolved arm (`ReviewThreadSync.cs:293-297`) and is not a verdict candidate. An empty `FilePath` stays out of the outdated set (`ReviewThreadVerdicts.cs:53-54`).
  Rejected: treating REST `position: null` as outdated; adding a GraphQL field; resolving from `FollowState`.
- **D-3. An outdated resolve does not need a D-3 citation.** CARD-2154 D-3 still gates an addressed resolve. For an outdated finding the resolve boolean ignores `Citation`. The stored sentence still includes ` at {file}:{line}` when `Citation` is non-null and omits it when the file is missing or the line is past the end. A missing citation still resolves when a D-1 gate is on.
  Rejected: requiring the line to exist at the head. The thread is outdated because that code is gone; a line-count check would refuse the case this card is for.
- **D-4. Audience decides the sentence. A resolve whose audience forbids the sentence resolves only.** One event per outdated thread. Text is the existing sentence. Action is `Fixed` when a D-1 gate resolves, otherwise `Reply`. `reply` is `resolve || Replies(policy, finding)`, so a resolve is `Pending` when `ExternalCommentId` is set (finding sync only posts and resolves `Pending` events). Finding sync then:
  - Audience allows (`Replies` true): today's order, reply first, then resolve. `ReplyText` for a bot `Fixed` posts `Fixed.` plus a blank line plus the sentence (`ReviewFindingSync.cs:126-138`). The event's stored `Text` stays the sentence, so the `Outdated at ` prefix check still sees it.
  - Audience forbids and the event is a bot `Fixed` whose text starts with `Outdated at `: do not call `ReplyToThreadAsync`. Call `ResolveThreadAsync` when the host can resolve threads and a thread id or comment id is present. Same unavailable/rate-limit retry and same rejection failure as the reply path.
  The addressed path is unchanged, including `reply: resolve || replies` for a `Looks addressed` event. The new branch matches only the outdated prefix.
  Rejected: posting the sentence to an author the audience excludes; a resolve-only host call from `ApplyAsync` (that would skip finding sync's audit wrapper); a new column or a migration to remember the audience.
- **D-5. Once per thread, including a later flag change.** The outdated set still skips a finding that already has a bot event whose text starts with `Outdated at ` (`ReviewThreadVerdicts.cs:39-40`, `218-219`), whatever that event's sync state. A pass that resolved sets status `Fixed`, and a later pass loads `Outdated` only (`ReviewThreadVerdictSteps.cs:38-39`). Turning a flag on after the note exists does not resolve that thread and does not post a second sentence.
  Rejected: a second pass that resolves threads already given the note.
- **D-6. Wording.** The stored sentence is unchanged: `Outdated at {ReviewIntake.Short(head)}` plus ` at {file}:{line}` when cited, plus `: the thread's code is gone at the head (Antiphon's check).` The verdict name stays `outdated`. Its detail stays `another reviewer's thread` plus ` at {file}:{line}` when cited, and gains `, resolved` only when this pass resolved. `ReviewFinishCheck.Summary` already prints that detail on the key line (`ReviewFinishCheck.cs:40-43`) and needs no edit. `ReviewThreadVerdictSteps.Describe` stays a count by verdict name (`1 outdated` includes resolved ones). The node output list carries the detail.
  Rejected: a new verdict name. It would drop out of the existing `outdated` count.
- **D-7. Dry run and the audited host stay as they are.** A dry run never reaches `ApplyAsync`: reconcile throws `review_reconcile_not_applicable` (`ReviewService.cs:1633-1634`), merge/close passes `threadVerdicts` only when `AutoThreadVerdicts && !run.DryRun` (`ReviewService.cs:719`), and the `thread-verdicts` node returns the dry-run skip sentence (`ReviewThreadVerdictSteps.cs:34-35`). `ApplyAsync` gains no dry-run parameter. The host write stays inside `ReviewFindingSync`, which already calls `router.AuditWrites` before `ReplyToThreadAsync` and `ResolveThreadAsync` (`ReviewFindingSync.cs:73-84`). A resolve-only sync records `thread_resolved` and does not record `thread_reply_posted` when the audit wrapper is installed (`ReviewAuditedCodeHost.cs:87-92`). The unit fixture builds the router without a scope, so `AuditWrites` returns the inner host (`CodeHostRouter.cs:67-71`); that fixture proves the calls, not the outbox row.
  Rejected: calling `ResolveThreadAsync` from the verdict pass; a new dry-run branch inside `ApplyAsync`.
- **D-8. The sync path stays quiet, and nothing new is asked of the model.** `FollowState` still sets `Outdated` and posts nothing. The outdated set is still built before the decision call, and an outdated-only pass still returns without `DecideAsync` (`ReviewThreadVerdicts.cs:69-70`).

Settings that stay off: `ResolveOthersThreads`, `ResolveOthersOnAuthorApproval`, `AutoThreadVerdicts`. `ReplyToOthersThreads` stays true. `OthersReplyAudience` stays `bots`. `ThreadVerdictChain` stays `decisions-default`. No repo overlay (CARD-2154 D-9).

## Ground truth

| What the card assumes | What master does |
|---|---|
| An outdated thread is resolved when `ResolveOthersThreads` is on, or when the author approved strictly after the thread | The outdated loop posts the sentence and never sets `Fixed` (`ReviewThreadVerdicts.cs:60-67`). The resolve boolean at `:114-115` applies only to open threads the model judged, and only with a citation. |
| Resolving does not need a file:line citation | `Citation` is computed for the sentence (`:62`) and is not consulted for a resolve on this path, because there is no resolve. |
| The audience rule for the sentence is decided and tested | `Event` is called with `reply: Replies(...)` (`:65`). A forbidden audience stores a `NotApplicable` note and posts nothing. A resolve is not in this picture. An addressed resolve forces the post (`:117`, `reply: resolve \|\| replies`). |
| The reply is once | A second pass skips a finding that already has a bot `Outdated at ` event (`:53-54`, `:218-219`). |
| GitHub `isOutdated` or a null `position` is the definition, and the GraphQL fields are or are not already read | `isOutdated`, `path`, `line`, and `originalLine` are already read (`:586-591`, `:708-711`). `position` is not a thread field here. The verdict pass sees only `ReviewFindingStatus.Outdated`. |
| Defaults do not change | `Outdated_external_thread_is_replied_and_not_resolved_under_the_default` pins sync silence, one bot reply, no human `Pending` reply, no `Fixed`, no model call, and no second reply (`ReviewThreadRulesTests.cs:267-306`). |

Already on master, and left as they are: the three dry-run gates in D-7; `ReviewDryRunCodeHost.ResolveThreadAsync` recording a `resolve` write (`ReviewDryRunCodeHost.cs:107-110`) without being reached from this path; finding sync's reply-then-resolve order for every other `Fixed` event; the addressed citation rule; `FollowState`.

## Overlap

| Plan | Shared surface | This card |
|---|---|---|
| CARD-2418 `docs/superpowers/plans/2026-12-14-card-2418-shipped-range-resolvers-plan.md` | `ReviewShippedChanges`, intake delta, `GitHubCodeHost` compare/workflow reads, `getting-started.md` around the shipped paragraph (`:2606`) and the detection sentence. It says not to edit `ReviewThreadVerdicts` or `ReviewThreadSync`. | Do not edit `GitHubCodeHost`, `ReviewShippedChanges`, `ReviewIntakeSteps`, or the shipped-range sentences. The settings edit is the thread-verdict row at `getting-started.md:1914`. |
| CARD-2424 `docs/superpowers/plans/2026-12-14-card-2424-custom-command-node-plan.md` | `getting-started.md:4756` and `:5054`, `api.md:41` (the `NodeKind` list), `ReviewWorkflowSteps` for the command kind. It does not edit `ReviewThreadVerdicts`. Its `api.md` hunk is the kind list, not the reconcile row. | Do not edit the command-node sentences, the `NodeKind` line, `pr-review.yaml`, or `ReviewWorkflowSteps`. The `api.md` edit is the reconcile row at `:448`. `antiphon-api.md` reconcile row at `:1620` is not in that plan's edit list. |

`ReviewFindingSync.cs` is not on either plan's edit list. The new branch is the outdated-prefix arm only.

## S1 — red witnesses

Add two methods to `ReviewThreadRulesTests` and one to `ReviewFindingSyncUnitTests`. No `[Arguments]`. Both classes are `[Category("Unit")]`. The red commit does not edit production. Tests compile against today's types and fail at the named assertion.

Shared recipe for the two rules methods, the same one the default test uses (`ReviewThreadRulesTests.cs:267-306`): external flag, `CheckId` `external:<login>`, non-empty path except the empty-path step, `ExternalCommentId`, `ExternalThreadId`, `ReviewThreadSync.Apply` with `IsOutdated: true` before any verdict call, a `ScriptedDecisions` chain, head `cccccccccccccccccccccccccccccccccccccccc`, `readAtHead` returning a four-line file unless a step says otherwise. "Pending" means bot actor and `SyncState` `Pending`. A fresh finding per step. `CreatedAt` for the approval method is `T = Now.AddMinutes(-5)` (the `External` helper's stamp). Approvals are `CodeHostApproval` values and a call counter; a null delegate reads none. The chain's request list is asserted empty on the steps that say so.

`Outdated_threads_resolve_for_a_bot_and_a_person_when_resolve_others_is_on`, asserted in this order:

| Step | Oracle | At S1 |
|---|---|---|
| 1 | Sync of the bot `coderabbit[bot]` and the person `erin`, both `IsOutdated`, adds no event. Both statuses are `Outdated`. | Passes |
| 2 | A third external finding with `FilePath` `""`, status set to `Outdated`, is passed to `ApplyAsync` with `ResolveOthersThreads` true. It gains no event and stays `Outdated`. | Passes |
| 3 | `ResolveOthersThreads` true, default audience, file present. Bot and person are both `Fixed`, each with one `Pending` event whose text starts with `Outdated at {Short(head)}` and whose action is `Fixed`. The chain received no request. | Fails. Today neither status is `Fixed`. This is the red witness. |
| 4 | Same policy, `readAtHead` returns null. The finding is still `Fixed`. The event text starts with `Outdated at ` and does not contain ` at src/Lease.cs:`. | Reached once step 3 passes |
| 5 | The verdict for that finding is `outdated` and the detail ends with `, resolved`. | Reached once step 3 passes |
| 6 | Set that finding's status back to `Outdated` and call `ApplyAsync` again. The event count is unchanged. | Reached once step 3 passes |

`Outdated_thread_resolves_on_the_authors_later_approval`, asserted in this order. Author `coderabbit[bot]`. `ResolveOthersThreads` stays false except step 8.

| Step | Oracle | At S1 |
|---|---|---|
| 1 | Flag false, approval by `coderabbit` at `T+1` minute. Not `Fixed`. The approval source was not called. | Passes |
| 2 | Flag true, same approval. `Fixed`, and the source was called once. | Fails. Today the status stays `Outdated` and the source is not called. This is the red witness. |
| 3 | Flag true, approval at exactly `T`. Not `Fixed`. | Reached once step 2 passes |
| 4 | Flag true, approval at `T−1` minute. Not `Fixed`. | Reached once step 2 passes |
| 5 | Flag true, the only approval is by `dana` at `T+1`. Not `Fixed`. | Reached once step 2 passes |
| 6 | Flag true, the source throws `CodeHostException`. `ApplyAsync` returns. Not `Fixed`. | Reached once step 2 passes |
| 7 | Flag true, `LineStart` null, approval at `T+1`. `Fixed`. | Reached once step 2 passes |
| 8 | Both flags true, approval at `T+1`. `Fixed`. The source's call count is unchanged across this step. | Reached once step 2 passes |
| 9 | The chain received no request across the method. | Reached once step 2 passes |

`Outdated_resolve_posts_the_sentence_only_when_the_audience_allows` on `ReviewFindingSyncUnitTests`. Build the router the way `ReviewActivationEvalTests` does: `ScriptedCodeHost`, `ReviewCodeHostSettings.ApplyDefaults()`, `new CodeHostRouter(new ICodeHost[] { host }, Options.Create(hosts))` with no scope factory. `host.Open(1, "t", "erin", "abc", "def", [], "")` before sync, and the subject is GitHub `acme/widgets` PR 1, so `Of` finds that PR. The event is constructed directly (this test does not call `ApplyAsync`): bot actor, action `Fixed`, `Pending`, text `Outdated at abcdefg at src/Lease.cs:4: the thread's code is gone at the head (Antiphon's check).`, `ExternalCommentId` and `ExternalThreadId` set. Two syncs, each with its own finding and a fresh opened PR if the lists would otherwise mix. Asserted in this order:

| Step | Oracle | At S1 |
|---|---|---|
| 1 | Author `erin`, default policy (`bots`). `Replies` is empty. `Resolved` contains the thread id. | Fails. Today sync posts `Fixed.` plus the sentence. This is the red witness. The fixture must get as far as the reply list; a throw from `Of` or from a missing host is not the witness. |
| 2 | Author `coderabbit[bot]`, same default policy. `Replies` has one body that starts with `Fixed.` and contains `Outdated at `. `Resolved` contains the thread id. | Passes today, reached once step 1 passes |

The default method is not edited. It is in the checkpoint filter so the green commit proves it still passes.

CP-1 at this commit: 4 executed; the two new rules methods and the sync method failed; `Outdated_external_thread_is_replied_and_not_resolved_under_the_default` passed. The checkpoint tool exits non-zero on failed tests. That exit, with those three failed names, is the witness. Do not rerun CP-1 after S2.

## S2 — resolve on the verdict pass

- `ReviewThreadVerdicts.ApplyAsync` — in the outdated loop, compute `Replies` and the D-1 resolve boolean (no citation). One `Event`: action `Fixed` when resolving, otherwise `Reply`; `reply: resolve || Replies`. On resolve, set status `Fixed` and `UpdatedAt`. Verdict detail gains `, resolved` only then. Do not add outdated findings to the decision questions. Do not change the addressed branch.
- `ReviewFindingSync.SyncAsync` — after the existing empty-reply guard, the D-4 resolve-only arm: bot `Fixed`, text starts with `ReviewThreadVerdicts.OutdatedPrefix`, and `Replies` of the same policy object already used for `TrustAuthorFixed` is false. Then `ResolveThreadAsync` only, through the `AuditWrites` binding already built for the event. A host that cannot resolve threads, or a finding with no thread id and no comment id, marks the event `NotApplicable` and posts nothing. Unavailable and rate-limit stay `Pending`. Any other `CodeHostException` is `Failed`. Every other event keeps reply-then-resolve.
- Docs, in this commit, the sentences under Docs.

Do not edit `ReviewThreadSync`, `ReviewThreadVerdictSteps`, `ReviewService`, `GitHubCodeHost`, `ReviewFinishCheck`, `ReviewDryRunCodeHost`, `ReviewAuditedCodeHost`, the workflow yaml, or the settings defaults.

CP-2 at this commit: the same filter, 4 executed, 0 failed.

## Verification design

TestDesign freezes this section. It may rename a method only to avoid a suffix collision, and it may move an assertion that the red run shows is fixture setup rather than the named witness. It does not reopen D-1 through D-8.

Code runs the closed table, one `--after` invocation per slice, from the assigned worktree, with `--expected-source-sha` set to that slice's commit. CP-1 is expected to exit non-zero with exactly the three failed names. Exit 0 on CP-1 is not red. A passing row with zero executed tests is a stub. Review's green receipt is CP-2. CP-1 is not rerun at the green SHA.

Restart impact: none in this task. A master land is not activation.

### Security

| Item | Result |
|---|---|
| Route, DTO, authz | None. Reconcile stays the existing route. |
| Fail closed | Both resolve flags stay false. An unknown audience still refuses startup. A missing `external:` author, an empty approval list, and a thrown approval list do not resolve. |
| Reply body | The stored sentence is a short SHA, a path, a line, and fixed words. The comment body is not copied into it. No token. |
| Host write | Only a `Pending` bot event, posted or resolved by finding sync under `AuditWrites`. `ApplyAsync` does not call the host. A dry run never creates the event. |
| Threat model | No new read of another signed-in user's data. Read-side isolation is unchanged. |

### Docs

Edited in S2, when the behaviour they describe lands:

| File | Row | Say |
|---|---|---|
| `docs/features/012-review-engine/getting-started.md` | The `ResolveOthersOnAuthorApproval`, `AutoThreadVerdicts` row (`:1914`) | Replace the sentence that an outdated thread gets one reply and no resolve. An outdated thread gets one `Outdated at` reply on a verdict pass when the audience allows, with no model call. It is resolved without a file:line citation when `ResolveOthersThreads` is on, or when `ResolveOthersOnAuthorApproval` is on and the author approved strictly after the thread. When the audience does not allow the author, that resolve posts no reply and still resolves the thread. It happens once per thread. The thread sync stays quiet. Both flags stay off. |
| `docs/features/012-review-engine/api.md` | Reconcile row (`:448`) | Replace the sentence that an outdated thread is never resolved. Same rule, including reconcile, merge/close, and later pushes with `AutoThreadVerdicts` (default off). |
| `docs/antiphon-api.md` | Reconcile row (`:1620`) | Replace `never a resolve` with the same rule. |

Leave the addressed-thread citation sentence on the previous settings row (`getting-started.md:1913`) as it is. That sentence is the open-thread rule.

### Proves it works now

| Id | Behaviour | Witness |
|---|---|---|
| V-1 | Bot and person outdated threads resolve when `ResolveOthersThreads` is on, one `Pending` `Fixed` event each, no model call | Rules method, step 3 |
| V-2 | A missing file still resolves, and the sentence has no file:line | Rules method, step 4 |
| V-3 | Author approval after the thread resolves when that flag is on; the list is read once | Approval method, step 2 |
| V-4 | No citation still resolves on the approval rule | Approval method, step 7 |
| V-5 | `ResolveOthersThreads` does not also read approvals | Approval method, step 8 |
| V-6 | Verdict detail ends with `, resolved` | Rules method, step 5 |
| V-7 | A forbidden audience resolves the thread and posts no body | Sync method, step 1 |
| V-8 | An allowed audience posts `Fixed.` plus the sentence, then the thread is resolved | Sync method, step 2 |

### Guards the regression

| Id | Behaviour | Witness |
|---|---|---|
| R-1 | Defaults: sync posts nothing, one bot reply, no person `Pending` reply, no `Fixed`, no model call, no second event | Existing default method. Not edited. |
| R-2 | Empty path is not resolved | Rules method, step 2 |
| R-3 | Flag off does not resolve and does not read approvals | Approval method, step 1 |
| R-4 | Approval at the thread's time, or before it, does not resolve | Approval method, steps 3 and 4 |
| R-5 | Another reviewer's approval does not resolve | Approval method, step 5 |
| R-6 | A thrown approval list does not resolve | Approval method, step 6 |
| R-7 | A second pass adds no event | Rules method, step 6, and the default method's second call |
| R-8 | The sync path still posts nothing before the verdict pass | Rules method, step 1 |

### Positive controls

Each guard has one mutant. A build or fixture error is not a red. Mutation is SourceLanding after land, method-scoped, and is not a checkpoint row. Filters: `/*/*/ReviewThreadRulesTests/<method>` and `/*/*/ReviewFindingSyncUnitTests/Outdated_resolve_posts_the_sentence_only_when_the_audience_allows`. Two mutants in one file run in different rounds. A sync mutant and a verdict mutant may share a round (different files, different oracle methods). The twelve verdict mutants set the round count.

| PC | Guard | Mutant | Oracle fails |
|---|---|---|---|
| PC-1 | R-1 | Resolve every outdated finding, ignoring both flags (`ReviewThreadVerdicts.cs`) | Default method: a finding is `Fixed` |
| PC-2 | V-1 | Never resolve an outdated finding | Rules method, step 3: bot status is not `Fixed` |
| PC-3 | V-1 | Pass `reply: Replies` for the outdated event, dropping `resolve` | Rules method, step 3: the person's event is not `Pending` |
| PC-4 | V-2 | Require a citation on the outdated resolve | Rules method, step 4: not `Fixed` |
| PC-5 | V-1 | Add outdated findings to the decision questions | Rules method, step 3: a request exists |
| PC-6 | R-7 | Drop the "already has an outdated reply" filter | Default method: the second pass adds an event |
| PC-7 | R-3 | Apply the approval rule when its flag is false | Approval method, step 1: `Fixed` |
| PC-8 | R-4 | Compare approval time with `>=` | Approval method, step 3: `Fixed` |
| PC-9 | R-4 | Compare approval time with `!=` | Approval method, step 4: `Fixed`. Step 3 still passes under this mutant. |
| PC-10 | R-5 | Ignore the login when matching approvals | Approval method, step 5: `Fixed` |
| PC-11 | R-6 | Treat a thrown approval list as approved | Approval method, step 6: `Fixed` |
| PC-12 | V-6 | Omit `, resolved` from the detail | Rules method, step 5 |
| PC-13 | V-7 | The resolve-only arm also calls `ReplyToThreadAsync` (`ReviewFindingSync.cs`) | Sync method, step 1: `Replies` is not empty |
| PC-14 | V-7 | The resolve-only arm does not call `ResolveThreadAsync` | Sync method, step 1: `Resolved` misses the thread |
| PC-15 | V-8 | An allowed outdated `Fixed` skips `ReplyToThreadAsync` | Sync method, step 2: `Replies` is empty |
| PC-16 | V-8 | An allowed outdated `Fixed` skips `ResolveThreadAsync` | Sync method, step 2: `Resolved` misses the thread |
| PC-17 | R-2 | Drop the empty-`FilePath` filter | Rules method, step 2: the empty-path finding gains an event |
| PC-18 | R-8 | `FollowState` adds the outdated reply (`ReviewThreadSync.cs`) | Rules method, step 1: an event exists. Inherited from CARD-2154 PC-21. This card does not edit that method. Run it only if a hunk touches `ReviewThreadSync.cs`. |

CARD-2154 PC-20's "resolve the outdated finding with its reply" mutant is now the D-1 behaviour when a flag is on. The default method remains the witness that the flags-off path does not resolve. Do not treat a green default method plus a resolving flagged test as a failed PC-20.

### Out of scope

- Backfilling a resolve onto a thread that already has an `Outdated at ` note.
- Changing the addressed citation rule, the addressed `reply: resolve \|\| replies` post, or `ReplyText` for any event that does not start with `Outdated at `.
- A host that can resolve threads and cannot reply to them. The existing sync gate requires `CanReplyToThreads` before either arm (`ReviewFindingSync.cs:59`). GitHub sets both.
- Editing `FollowState`, the workflow node, the dry-run gates, `GitHubCodeHost`, or the GraphQL selection.
- Per-repo overrides of these settings.
- Call-order instrumentation beyond the two scripted lists. Reply-then-resolve for an allowed audience is the existing two statements; the sync test pins that both happen. It does not pin their order with a third log.

### Existing tests affected

CARD-1782: no migration, public DTO, route, operation label, remote-script function, or statement budget. `scripts/antiphon impacted-classes` is not a Code obligation for this diff under the land-quicker rule. The two existing `ReviewFindingSyncUnitTests` methods stay out of the filter: the no-pending method never enters the loop, and the no-host method marks `NotApplicable` before the new arm. If either goes red, Code reports an unlisted run and confirms it at the base commit.

| Existing test | Change | Row |
|---|---|---|
| `ReviewThreadRulesTests.Outdated_external_thread_is_replied_and_not_resolved_under_the_default` | None. Stays green at both commits. | CP-1, CP-2 |
| `ReviewFindingSyncUnitTests` (the two current methods) | None | Not in the table |

### Checkpoints

One isolated build and one exact filter per row. No per-test `[Timeout]`. None of these methods has `[Arguments]`. Failed tests count as executed. Pipes in the filter are escaped. `ReviewThreadRulesTests` and `ReviewFindingSyncUnitTests` are each the only class with that prefix. The four method operands do not collide: `Outdated_threads_resolve_for_a_bot_and_a_person_when_resolve_others_is_on` and `Outdated_thread_resolves_on_the_authors_later_approval` diverge at `threads` versus `thread_`, and the other two operands are the full existing name and the full sync name.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2452-s1/` | s1-red | `/*/Antiphon.Tests.Review/(ReviewThreadRulesTests*)\|(ReviewFindingSyncUnitTests*)/(Outdated_external_thread_is_replied_and_not_resolved_under_the_default*)\|(Outdated_threads_resolve_for_a_bot_and_a_person_when_resolve_others_is_on*)\|(Outdated_thread_resolves_on_the_authors_later_approval*)\|(Outdated_resolve_posts_the_sentence_only_when_the_audience_allows*)` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, V-8, R-1, R-2, R-3, R-4, R-5, R-6, R-7, R-8 | 4 executed; 3 failed (the bot-and-person method, the approval method, the sync method); the default method passed | 4 | 14 | false |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2452-s2/` | s2-green | `/*/Antiphon.Tests.Review/(ReviewThreadRulesTests*)\|(ReviewFindingSyncUnitTests*)/(Outdated_external_thread_is_replied_and_not_resolved_under_the_default*)\|(Outdated_threads_resolve_for_a_bot_and_a_person_when_resolve_others_is_on*)\|(Outdated_thread_resolves_on_the_authors_later_approval*)\|(Outdated_resolve_posts_the_sentence_only_when_the_audience_allows*)` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, V-8, R-1, R-2, R-3, R-4, R-5, R-6, R-7, R-8 | 4 executed, 0 failed | 4 | 14 | false |
| CP-3 | S3 | `tests/Antiphon.Tests -> bin-c2452-r2red/` | s3-red | `/*/Antiphon.Tests.Review/ReviewFindingSyncUnitTests/Own_fix_check_outdated_confirmation_is_still_posted_under_the_default_audience` | R-9 | 1 executed, 1 failed (no reply posted: the resolve-only arm took Antiphon's own fix-check confirmation) | 1 | 14 | false |
| CP-4 | S4 | `tests/Antiphon.Tests -> bin-c2452-r2/` | s4-green | `/*/Antiphon.Tests.Review/ReviewFindingSyncUnitTests/Own_fix_check_outdated_confirmation_is_still_posted_under_the_default_audience` | R-9 | 1 executed, 0 failed | 1 | 14 | false |

Review 18d5bdc5 D-1 repair (round 2): S3 is the witness commit, S4 the fix. R-9: Antiphon's own fix-check confirmation (`ReviewFixVerifier`, a bot `Fixed` whose text also starts with `Outdated at `) on a non-external finding is still posted under the default audience, then the thread is resolved. The reply-free resolve is taken only for an external finding whose bot `Fixed` text is the exact outdated-thread sentence (`ReviewThreadVerdicts.IsOutdatedThreadSentence`). CP-4 shares one build with a CP-2 rerun at S4 (CP-2 filter, `--no-build`), which must stay 4 executed, 0 failed.

Code runs, per slice:

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-14-card-2452-outdated-thread-resolve-plan.md --after S<n> --expected-source-sha <slice sha>`

Then `wait` until the exit is not 75. The tool takes the build slot. A direct build stays on native `bin/` and `obj/` and does not pass `OutputPath`. No `--runner` and no `--platform`.

### Cost

Sibling measurement, CARD-2154, 2026-12-13, server2 Linux, slot wait 0: `ReviewConversationRepliesTests` and `ReviewThreadRulesTests` together were 22 executed in 8.4 s. The census cold `Antiphon.Tests` build p90 is 784 s (`docs/investigations/2026-11-30-dev-loop-speed.md`, n=105). An incremental rebuild after touching `ReviewThreadVerdicts.cs` was 246 s on that plan.

This row is 4 in-process methods: findings, a dictionary read, a scripted decision chain, a scripted host, no database, no child process. Body time is on the order of that 8.4 s sample, not a new measurement. `EstimatedMinutes` 14 is the cold-build allowance CARD-2154 used so that `3 × EstimatedMinutes` stays at 42, under the 45-minute advisory. Twice the 784 s cold wall would be about 26 minutes and would push the derived row timeout past the advisory, so it is not the estimate. The derived row timeout is `max(15, 3 × 14)` = 42 minutes. No per-test `[Timeout]`: twice a few seconds of body is below a useful attribute, and the row ceiling covers the build.

Ordinary floor (Code) is 28 minutes: 14 + 14, one invocation per slice. Each slice's derived total is `max(30, 2×14+10)` = 38 minutes. Neither slice's estimate exceeds 30 minutes. A single invocation of both rows would derive a larger total. Code does not do that.

PC floor (Mutation, after land): 18 variants, 36 phases, all on `Antiphon.Tests`. A phase is about 5 minutes (the 246 s incremental sample plus the body). Twelve rounds, because the verdict file has twelve mutants and a sync mutant may share a round. The first phase is the 14-minute cold build. Batched: 14 + 12 × 10 = 134 minutes (each round is one mutant build and one restore build). Serial would be 14 + 35 × 5 = 189 minutes.

Total: Code 28 + Mutation 134 (batched) = 162 minutes, before slot wait.

R10. The new tests start no child process. Setup is in-memory. No shared Postgres, no AppHost, no migration, no network. The scripted host is in process. No per-test setup owner beyond the test method. No assertion depends on host speed. No seam or budget gap returns this to Plan.

## Performance budget

Phases, kept separate from slot wait: one cold or incremental build per slice (the 14-minute allowance; census p90 784 s), discovery and the four test bodies (sibling sample 8.4 s for 22 methods; this row is 4), no container start, no data preparation, no migration, no snapshot, teardown is the test process. Recording is the checkpoint TRX for that row. The row timeout is 42 minutes, derived as above, and is the allowance that covers the cold build. There is no per-test `[Timeout]`. A row or a slice over 30 minutes is a Debug task with the TRX. Slot wait is reported and is not part of the 14 minutes.

## Mutation pack

The positive-control table is the pack: 18 variants. Mutation runs after land as SourceLanding, method-scoped, and is not a checkpoint row. A build or fixture error is not a red.
