# CARD-2154 — review thread verdicts and resolve, remainder

Plan date: 2026-12-13. Card CARD-2154 (Antiphon board, GitHub #66). Stage: Plan. The brief required closed checkpoint rows, named methods, mutation recipes, and a performance budget. It did not fold TestDesign and it did not say `next: code`. Defaults below are the conservative fail-closed set the brief asked for. They differ from the card's "reply on every thread, and resolve when the author has approved since," which stays available by turning settings on.

Ground truth was read on `origin/master` `74c7652470314d44b809816d15304eb7ad8161c8`, which is this branch tip. The investigate audit is commit `eee5fb72e0ea6fcf9bd2e79cba6a9d723a782f2b` on `feat/card-task-2323e96d` (not an ancestor of master). The GitHub issue page was not re-read (unauthenticated API rate limit). The card body is the acceptance source.

The audit's two product slices are four plan slices so a red commit and its green commit have different `After` tokens. Audit slice 1 (citation, unclear reply, summary lines, people-versus-bots) is S1 red then S2 green. Audit slice 2 (automatic verdicts, approved-since, outdated reply) is S3 red then S4 green. S4 waits on the in-flight review named below.

No input-waiting session is added. Parking stays disabled, so nothing here sets a release deadline (CARD-1083). Checkpoints name no host and no platform. Placement follows `GET /api/runner-defaults` at dispatch. Omit `--runner` and `--platform`.

This plan commit does not land. Publication of the markdown is the caller's land of the pushed task branch.

## Decisions

- **D-1. `Review:Policy:OthersReplyAudience` is `off`, `bots`, or `all`. Default `bots`.** A reply is posted only when `ReplyToOthersThreads` is true and the audience allows the author. `ReplyToOthersThreads` stays default true. The pair of defaults replies to bots and not to people. `off` posts no replies even when `ReplyToOthersThreads` is true. `all` is the card's reply-on-everyone, and it is not the default. The validator refuses any other string, including empty. A bot is a login equal to `ReviewWalk.BotLogin` or a login that ends with `[bot]` (ordinal), the same rule as the private `ReviewFixVerifier.IsBot` (`ReviewFixVerifier.cs:741-743`). The author is the text after `external:` on `CheckId` (`ReviewThreadSync.cs:139`). No `external:` prefix means a person, so the bots default does not reply. This changes shipped reconcile: an install that reconciles today with the default true stops receiving replies on human threads until the audience is `all`. Bot threads still get replies.
  Rejected: reading `ReplyToOthersThreads` as the audience by itself; a bool that cannot refuse an invalid value; shipping `all` so today's human replies stay.
- **D-2. An unclear reply is only a mid-band answer.** `0.2 <= p < 0.8` (`OpenAt` is 0.2, `AddressedAt` is 0.8, `ReviewThreadVerdicts.cs:20-21`). Same audience gate as D-1. Never resolve. A missing chain, a thrown decision, a refused answer, or no answer posts nothing (`ReviewThreadVerdicts.cs:70-81` already posts nothing).
  Rejected: posting "unclear" when the chain fails.
- **D-3. Resolve only with a citation.** `FilePath` is non-empty, `LineStart` is an int, the file text at the head is non-null, and the line is in `1..length` after `ReplaceLineEndings("\n")`. `ResolveOthersThreads` stays default false. When it is true, a missing citation does not resolve. A reply may still be posted without a line. Today a confident yes resolves on probability alone when the flag is on (`ReviewThreadVerdicts.cs:85-94`).
  Rejected: resolving on `p >= 0.8` alone.
- **D-4. `Review:Policy:ResolveOthersOnAuthorApproval` default false.** When true, and the citation in D-3 exists, and `p >= 0.8`, resolve even if `ResolveOthersThreads` is false, if that thread's author has an `APPROVED` review whose `SubmittedAt` is strictly after `finding.CreatedAt`. Equal times do not count. A later approval counts. Login match strips a trailing `[bot]` the way `ReviewThreadSync.Bare` does (`ReviewThreadSync.cs:232-236`), ordinal ignore case. A list that throws `CodeHostException`, an empty list, or a missing `external:` author does not resolve on this rule. `ResolveOthersThreads` can still resolve when a citation exists and this flag is off.
  Rejected: shipping the flag on.
- **D-5. `Review:Policy:AutoThreadVerdicts` default false.** Reconcile always passes `threadVerdicts: true` (`ReviewService.cs:1709`), and this flag does not turn that off. When the flag is false, merge/close finish keeps today's call (`ReviewService.cs:739` passes the default `threadVerdicts: false`) and the new workflow node skips with no decision call. When the flag is true, line 739 passes `threadVerdicts: true` and `replyStillPresent: false` (Antiphon's own "still present" replies stay reconcile-only), and the node calls `ApplyAsync` once. Dry runs never call the model and never post: reconcile already 409s (`ReviewService.cs:1700-1701`); finish and the node skip when `run.DryRun`. Default spend is zero new decision calls. Flag on: one batched call per re-review iteration and one on merge/close, on `ThreadVerdictChain` (stays `decisions-default`), not one call per thread. The first iteration skips with no call.
  Rejected: defaulting the flag on; calling from `ReviewFixVerifySteps.FixVerifyAsync` (it returns on the first iteration and when fix-verify is disabled, `ReviewFixVerifySteps.cs:26-31`); one decision per thread.
- **D-6. Outdated external threads stay quiet on the sync path.** `FollowState` still sets `Outdated` and posts nothing (`ReviewThreadSync.cs:297-301`). During a verdict pass only, post the outdated reply when the audience allows, and resolve only under D-3 and D-4. No model call. Defaults: a bot outdated thread can get one reply on an explicit reconcile; a human thread does not; nothing is resolved.
  Rejected: resolving every outdated thread; writing the reply from `FollowState` on every refresh.
- **D-7. Approval data is a new host method.** Do not change `ParseSubmittedReview` or `ListSubmittedReviewsAsync` (empty bodies stay dropped, CARD-2412, `GitHubCodeHost.cs:1231-1250`). Add `CodeHostApproval(string Login, DateTime SubmittedAt)`, `ListApprovalsAsync` with a default empty list beside `ListSubmittedReviewsAsync` (`ICodeHost.cs:192-193`), and `ParseApproval` beside `ParseSubmittedReview`. `ParseApproval` keeps state `APPROVED` with an empty body, requires a non-empty login, and requires a parseable `submitted_at` or else `created_at`. Anything else, including a missing time, returns null. Do not substitute `DateTime.MinValue`. `ListApprovalsAsync` pages the same `GET pulls/{n}/reviews` loop as `ListSubmittedReviewsAsync` (`GitHubCodeHost.cs:1132-1151`) and keeps `ParseApproval` hits. Call it only when D-4's flag is on, once per `ApplyAsync`, not per thread. Every wrapper that holds an inner `ICodeHost` forwards the method. A default empty implementation on a wrapper hides the inner host.
  Rejected: teaching `ParseSubmittedReview` to keep empty bodies; using `CodeHostReviewState` (`ICodeHost.cs:317`), which has no timestamp.
- **D-8. One imported checkpoint table.** `PlanTableImporter.ExtractSection` keeps the first heading that is exactly `### Checkpoints` and stops at the next `## ` or `### ` (`PlanTableImporter.cs:459-474`). Slice sections name their CP ids and do not use that heading. The table under Verification design is the closed list.
  Rejected: one heading per slice (the importer would drop every table after the first).
- **D-9. These four settings stay instance-only.** `ForRepo` member-clones and then overlays named repo fields (`ReviewPolicySettings.cs:393-443`). `ReplyToOthersThreads`, `ResolveOthersThreads`, and `ThreadVerdictChain` are not in that list and are not on `ReviewRepoPolicySettings`. The three new settings are not added there.
  Rejected: per-repo nullable overrides.

Settings that stay off, or that stop reaching people: `ResolveOthersThreads` false, `ResolveOthersOnAuthorApproval` false, `AutoThreadVerdicts` false, `OthersReplyAudience` `bots`. `ReplyToOthersThreads` stays true and no longer means everyone. `FinishModelCheck` and `FinishComment` stay false. `ThreadVerdictChain` stays `decisions-default`.

Reply text, preserving the existing reconcile prefix:

| Verdict | Text |
|---|---|
| Addressed | `Looks addressed at {ReviewIntake.Short(head)} at {file}:{line} (Antiphon's check, p={p:0.00}).` |
| Still open | `Still open at {ReviewIntake.Short(head)} at {file}:{line} (Antiphon's check, p={p:0.00}).` |
| Unclear | `Could not decide at {ReviewIntake.Short(head)} at {file}:{line} (Antiphon's check, p={p:0.00}).` |
| Outdated | `Outdated at {ReviewIntake.Short(head)} at {file}:{line}: the thread's code is gone at the head (Antiphon's check).` |

When the citation is missing, omit ` at {file}:{line}` and do not resolve. `RepeatKey` stays the text with the probability normalized (`ReviewThreadVerdicts.cs:33`). The summary keeps the sentence `Other reviewers' threads (GitHub #66): N addressed, N not addressed, N unclear` (`ReviewFinishCheck.cs:32`) and adds a per-key line for `fixed`, `outdated`, `addressed`, `not-addressed`, and `unclear`. An addressed detail includes `file:line` when the citation exists.

Workflow node `thread-verdicts`, `run: ThreadVerdicts`, `onFailure: continue`, inserted on the intake edge so `pr-review.yaml:46` becomes `intake -> delta -> fix-verify -> thread-verdicts -> conventions -> regex-checks -> simple-change`. Add the node id to `sections.intake.nodes` (`pr-review.yaml:11`). Register the step beside FixVerify (`ReviewWorkflowSteps.cs:72`) and add `"ThreadVerdicts"` to the Intake arm (`ReviewWorkflowExecutor.cs:860`). The same edge in `docs/features/012-review-engine/examples/pr-review-with-overview.yaml:72` is updated with the product yaml. A repo `.antiphon/review/workflow.yaml` that replaces the intake edge does not gain the node. Merge and close do not depend on the yaml. No test currently pins that edge string.

Skip sentences, fixed, no decision call:

- Auto off: `Other reviewers' threads are not judged on a push (Review:Policy:AutoThreadVerdicts is off). Reconcile still judges them.`
- First iteration: `The first iteration: other reviewers' threads are judged on a later push, or by reconcile.`
- Dry run: `A dry run does not judge other reviewers' threads.`

Not a new layer. `ReviewThreadVerdicts` remains the owner. `ICodeHost` gains one method with a default empty list. Application does not parse GitHub JSON. `ParseApproval` stays on `GitHubCodeHost`. No new project and no new dependency direction. Wrappers that must forward, because each holds an inner host: `ReviewDryRunCodeHost` (`ReviewDryRunCodeHost.cs:88-89` already forwards the review list), `ReviewAuditedCodeHost` (`ReviewAuditedCodeHost.cs:70-71`), and the test wrapper `ListingFails` (`ReviewFixVerifierTests.cs:819`). `GitHubCodeHost` implements the method. `ScriptedCodeHost` (`ReviewEndToEndFakes.cs:518`) implements it so a test can script approvals. `LocalGitCodeHost`, `FakeCodeHost`, and `FakeLocalHost` are leaves and may keep the default empty list.

## Ground truth

| What the card still needs | What master does |
|---|---|
| A verdict on other reviewers' threads when a PR merges or closes, and again after a reviewed push | Only reconcile calls `ReviewThreadVerdicts.ApplyAsync` (`ReviewService.cs:1973-1978`). Merge/close finish calls `FinishCheckAsync` with the defaults (`ReviewService.cs:739`). A push starts the next iteration at intake (`ReviewService.cs:893-905`) and never calls the verdict type. |
| Reply on people's threads versus only bots' | `ReplyToOthersThreads` default true replies to every author (`ReviewPolicySettings.cs:286`, `ReviewThreadVerdicts.cs:100-101`). There is no audience setting. |
| Resolve when the author has approved since the thread | No such rule. `ListSubmittedReviewsAsync` drops empty bodies (`ICodeHost.cs:189-193`, `GitHubCodeHost.cs:1237`). `CodeHostReviewState` is login and state only (`ICodeHost.cs:317`). `CodeHostSubmittedReview.SubmittedAt` exists (`ICodeHost.cs:425`) and is never filled for an empty-body approval. |
| Replies carry file:line, unclear threads get a reply, resolve needs a citation | Addressed and still-open replies have the short SHA and the probability, not file:line (`ReviewThreadVerdicts.cs:89-101`). The not-addressed detail already has `{file}:{line}` (`:102`) and the posted reply does not. Mid-band stores `unclear` and posts nothing (`:104-107`). Resolve on `p >= 0.8` does not read the line (`:87-94`). |
| Outdated external threads get a reply and, when the gates allow, a resolve | `FollowState` sets `Outdated` and returns (`ReviewThreadSync.cs:297-301`). |
| The finish summary lists each other-reviewer verdict by key | `Summary()` lists per-key detail only for `still-present` (`ReviewFinishCheck.cs:26-27`). Other reviewers are one count sentence (`:28-32`). |

Already on master, and left as they are: `POST /api/review-runs/{id}/reconcile` (`ReviewRunEndpoints` maps it; `ReviewService.ReconcileAsync` at `1696-1728`); one batched decision per pass; bands 0.8 and 0.2; replies once per head via `RepeatKey`; `ResolveOthersThreads` default false; dry-run reconcile 409; external findings use flag `external` and check `external:<login>` (`ReviewThreadSync.cs:29-30,139`).

In-flight, fetched with this plan:

| Branch | Tip | Overlap |
|---|---|---|
| `origin/feat/card-task-8adb644d` | `e7aed0bd2164885cf053d4d824233812e394dffb` | `ReviewService.cs` hunks at 2941, 2959, and 2987 only. Also `getting-started.md` near 1805 and 4893, `api.md` at 459, `antiphon-api.md` at 1629, `ReviewEndToEndFakes.cs` at 55, `ReviewEndToEndApiTests.cs` at 89, `ReviewEndToEndApiTests.Owners.cs`. |
| `origin/feat/card-task-f8a1ac8b` | `9ca72bef29aa9ae92bb7937eea4207dcf282679e` | `getting-started.md` near 3111 and 3174. Review layer files. Not the three target types. |
| `origin/feat/card-task-09d46cb1` | `426f8a4f99ad744d295314ea22b906bba6489f7d` | No `ReviewService`, `ICodeHost`, or `ReviewThreadSync`. |

`ICodeHost.cs` and `ReviewThreadSync.cs` have no hunk on those three branches. S1 and S2 do not edit `ReviewService.cs`, `ICodeHost.cs`, `GitHubCodeHost.cs`, `ReviewThreadSync.cs`, `ReviewEndToEndFakes.cs`, `api.md`, or `antiphon-api.md`. S2's doc edit is the settings row at `getting-started.md:1847`, which is not the 8adb or f8a1 hunk. S4 edits line 739, the fakes file, and the two API docs, and it starts after `feat/card-task-8adb644d` has landed. If that branch is still open, confine the `ReviewService` edit to the `FinishCheckAsync` call at line 739, add `ListApprovalsAsync` on `ScriptedCodeHost` away from the insert at line 55, and apply the API sentences after that branch lands. New e2e methods go in `ReviewEndToEndApiTests.ThreadVerdicts.cs`, not in `ReviewEndToEndApiTests.cs`.

## S1 — red witnesses for audit slice 1

New class `ReviewThreadVerdictTests` in namespace `Antiphon.Tests.Review`, file `tests/Antiphon.Tests/Review/ReviewThreadVerdictTests.cs`. Eight `[Test]` methods, no `[Arguments]`. Build `DecisionChain` as `new DecisionChain([model], Options.Create(settings), TimeProvider.System, NullLogger<DecisionChain>.Instance)` with `ScriptedDecisions`, the way `ReviewFixVerifierTests` does. Call `ReviewThreadVerdicts.ApplyAsync` and, for the summary, construct a `ReviewFinishReport`.

The red commit adds the class and deletes every ledger entry for it (see Verification). It does not implement citation, the audience, the unclear reply, or the summary lines. Tests compile against today's types and fail at runtime, except the two guards.

| Method | Witness |
|---|---|
| `Addressed_reply_cites_the_file_and_line` | Red. `p=0.9`, `ResolveOthersThreads` true, file text contains the line. The reply contains ` at {file}:{line} ` and the finding resolves. |
| `Addressed_without_a_line_does_not_resolve` | Red. `p=0.9`, `ResolveOthersThreads` true, `LineStart` null. Today this resolves. It must not. |
| `Unclear_band_replies_and_does_not_resolve` | Red. `p=0.5` posts the unclear sentence and does not resolve. Today it posts nothing. |
| `Missing_decision_chain_posts_no_reply` | Guard. Passes today (`chain` null, `ReviewThreadVerdicts.cs:42-43`). |
| `Human_thread_gets_no_reply_under_the_bots_default` | Red. Author login `erin`, default settings, `p=0.1`. Today the still-open reply is posted. No reply is posted. |
| `Bot_thread_still_open_reply_cites_the_file_and_line` | Red on the citation. Author `coderabbit[bot]`, `p=0.1`. A reply exists today and lacks file:line. |
| `Refused_answer_posts_no_reply` | Guard. Passes today (`ReviewThreadVerdicts.cs:78-81`). |
| `Summary_lists_fixed_outdated_and_other_reviewer_verdicts_by_key` | Red. A report with one of each verdict includes each key on its own line, and still includes the GitHub #66 count sentence. Today the other-reviewer keys are counts only. |

CP-1 at this commit: 8 executed; the six red methods failed; `Missing_decision_chain_posts_no_reply` and `Refused_answer_posts_no_reply` passed. The checkpoint tool exits failed-tests when any test fails (`RowRunner.cs:538-540`). That non-zero exit, with those six `FAILED` names, is the witness. Do not rerun CP-1 after S2.

## S2 — citation, audience, unclear reply, summary lines

- `server/Application/Review/ReviewThreadVerdicts.cs` — D-1, D-2, D-3, and the four reply templates except the outdated sentence (that waits for S4). Audience `bots` is the default once the property exists.
- `server/Application/Review/ReviewFinishCheck.cs` — per-key lines in `Summary()` for the five verdict names. Keep the count sentence byte-for-byte in structure: `Other reviewers' threads (GitHub #66): {n} addressed, {n} not addressed, {n} unclear`.
- `server/Application/Settings/ReviewPolicySettings.cs` — `OthersReplyAudience` default `"bots"`, next to `ReplyToOthersThreads` (`:286`). Not on the repo type. Not in the `ForRepo` overlay.
- `server/Application/Review/ReviewPolicySettingsValidator.cs` — `Problems()` refuses an audience other than `off`, `bots`, or `all`.
- `docs/features/012-review-engine/getting-started.md:1847` — the settings row gains `OthersReplyAudience` default `bots`, and says a human thread gets no reply until the audience is `all`.
- `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.ThreadVerdicts.cs` — the existing method's author is `erin` (`:39`). Set `OthersReplyAudience = "all"` for that test and restore it in the `finally` beside `ResolveOthersThreads`. Assertions stay: event text `StartsWith("Looks addressed at bbbbbbb")` (`:55`) and the summary contains `Other reviewers' threads (GitHub #66): 1 addressed, 0 not addressed, 0 unclear` (`:58`). The new citation sits after the short SHA, so the prefix still matches.

Do not add the auto flag, the approval flag, `ListApprovalsAsync`, the workflow node, or the outdated reply in this slice.

CP-2 at this commit: the same eight methods, 8 executed, 0 failed. CP-3: the one reconcile method, 1 executed, 0 failed. Run both before S3 adds methods to `ReviewThreadVerdictTests`.

## S3 — red witnesses for audit slice 2

Add five methods to `ReviewThreadVerdictTests` (they are absent from CP-1 and CP-2). Add one method each to the two existing classes. Add two methods to the e2e partial. The red commit adds properties, the parser, and the step only as far as compilation requires, with the old behavior, so the assertions fail at runtime.

Stubs in this commit:

- `ResolveOthersOnAuthorApproval` default false. `AutoThreadVerdicts` default false. Validator leaves the bools alone.
- `ParseApproval` returns null for every input, including an empty-body `APPROVED` review. `ListApprovalsAsync` on `GitHubCodeHost` returns an empty list. The interface default is an empty list. Wrappers are not required to forward until S4, and no production call exists yet.
- Node `thread-verdicts` and step `ThreadVerdicts` that always returns the auto-off skip sentence and never calls `ApplyAsync`.
- Do not change `ReviewService.cs:739`. Do not change `ParseSubmittedReview`.

| Method | Class | Witness |
|---|---|---|
| `Author_approval_after_the_thread_resolves_only_when_that_rule_is_on` | `ReviewThreadVerdictTests` | Red. Flag set true, approval `SubmittedAt` after `CreatedAt`, citation present, `p=0.9`, `ResolveOthersThreads` false. Must resolve. The stub does not. |
| `Author_approval_at_or_before_the_thread_does_not_resolve` | `ReviewThreadVerdictTests` | Guard. Approval time equal to `CreatedAt`, flag true. Does not resolve. Passes while the rule is unread. |
| `Approval_list_failure_does_not_resolve` | `ReviewThreadVerdictTests` | Guard. The host throws `CodeHostException`, flag true, citation present, `p=0.9`. Does not resolve. |
| `Thread_verdicts_step_skips_without_a_decision_when_auto_is_off` | `ReviewThreadVerdictTests` | Guard once the stub step exists. Build the walk the way `ReviewWalkUnitTests.Walk` does (`ReviewWalkUnitTests.cs:66-71`), iteration greater than 1, not a dry run. Assert the skip sentence and zero scripted-chain requests. |
| `Thread_verdicts_step_judges_once_when_auto_is_on` | `ReviewThreadVerdictTests` | Red. Flag true, one external open bot thread, a previous iteration. One `ApplyAsync` and one decision. The stub still skips. |
| `ParseApproval_keeps_an_empty_approved_review_and_its_submitted_time` | `ReviewConversationRepliesTests` | Red. Empty body, state `APPROVED`, login and `submitted_at` present. Expect non-null `CodeHostApproval` with that login and time. The stub returns null. Do not change `ParseSubmittedReview_keeps_a_submitted_body_and_skips_pending_and_empty`. |
| `Outdated_external_thread_is_replied_and_not_resolved_under_the_default` | `ReviewThreadRulesTests` | Red on the reply. The finding is already `Outdated` (do not assert this from `FollowState` alone). A verdict pass with the bots default posts the outdated sentence for a `[bot]` author and does not resolve. |
| `Merge_finish_does_not_judge_other_threads_when_auto_verdicts_are_off` | `ReviewEndToEndApiTests` | Guard. Default flag. Merge finish makes no other-thread decision. Passes today if the test does not require the property to be absent: set nothing, or set the new property false. |
| `Merge_finish_judges_other_threads_when_auto_verdicts_are_on` | `ReviewEndToEndApiTests` | Red. Set the flag true. Line 739 still omits `threadVerdicts: true`, so no other-thread decision is made. |

`Merge_finish_does_not_judge_other_threads_when_auto_verdicts_are_off` is not a prefix of `Merge_finish_judges_other_threads_when_auto_verdicts_are_on`. Keep both full names in the filter.

CP-4 at this commit: 37 executed (13 + 13 + 11). Failed: the approval-after method, the auto-on step method, `ParseApproval_keeps_an_empty_approved_review_and_its_submitted_time`, and `Outdated_external_thread_is_replied_and_not_resolved_under_the_default`. Every other executed name passed. A pre-existing failure is confirmed at the base commit before it is treated as this card's red. CP-5: 2 executed; the auto-on merge method failed; the auto-off merge method passed. Non-zero exits are the witness.

## S4 — auto verdicts, approvals, outdated reply

Starts after `feat/card-task-8adb644d` has landed, or under the hunk limits in Ground truth.

- `ReviewService.cs:739` — pass `threadVerdicts: PolicyFor(run).ForRepo(...).Policy.AutoThreadVerdicts && !run.DryRun`. Leave `replyStillPresent` false.
- `ReviewThreadVerdicts.ApplyAsync` — when D-4 is on, call `ListApprovalsAsync` once. Resolve on a strictly later approval plus a citation. On `CodeHostException` or an empty list, skip only that rule. Add external findings already in `Outdated` that have no prior outdated reply. Do not ask the model about those. Post D-6's sentence when the audience allows. The early return at `ReviewThreadVerdicts.cs:40-41` must not drop an outdated-only pass. Zero open threads means zero decision calls.
- `GitHubCodeHost.ParseApproval` and `ListApprovalsAsync` — D-7.
- Forward `ListApprovalsAsync` on `ReviewDryRunCodeHost`, `ReviewAuditedCodeHost`, `ListingFails`, and `ScriptedCodeHost`.
- Replace the always-skip step with D-5: skip on flag off, first iteration, or dry run; otherwise one `ApplyAsync`.
- Docs listed under Docs. Keep the reconcile count sentence and the `Looks addressed at` prefix.

CP-6: the CP-4 filter, 37 executed, 0 failed. CP-7: the two merge methods, 2 executed, 0 failed. If S4 changes the reconcile prefix or the count sentence, rerun the exact reconcile method as well; the templates above are written so that rerun stays green.

## Verification design

V-1 citation on an addressed bot reply and resolve when `ResolveOthersThreads` is on. V-2 no resolve without a line. V-3 mid-band reply, no resolve. V-4 human author, bots default, no reply. V-5 summary per-key lines plus the count sentence. V-6 approval strictly after the thread resolves only with the flag. V-7 approval at or before, and a thrown list, do not resolve. V-8 the step skips with no decision when auto is off, and judges once when auto is on and the iteration is not the first. V-9 `ParseApproval` keeps an empty `APPROVED` body and its time. V-10 outdated bot thread gets the outdated reply on a verdict pass and is not resolved under the defaults. V-11 merge finish judges other threads only when auto is on, and never posts Antiphon's own still-present reply from that path.

R-1 `Missing_decision_chain_posts_no_reply` and `Refused_answer_posts_no_reply`. R-2 `Reconcile_judges_other_reviewers_threads_and_resolves_an_addressed_one` stays green with the prefix and the count sentence, with the audience set to `all` in that test. R-3 `ParseSubmittedReview_keeps_a_submitted_body_and_skips_pending_and_empty` stays green. R-4 the pre-existing methods of `ReviewConversationRepliesTests` (12) and `ReviewThreadRulesTests` (10) stay green. Both classes have no `[Arguments]`.

`Min` counts TUnit results. The eight S1 methods are one each. After S3, `ReviewThreadVerdictTests` is 13, `ReviewConversationRepliesTests` is 13, `ReviewThreadRulesTests` is 11, total 37. The two merge methods are one each.

The tool derives roster tokens from the filter (`PlanTableImporter.RosterTokens`). The Expect column is the witness a person checks. A red row's non-zero exit is expected. Review's green receipts are CP-2, CP-3, CP-6, and CP-7. CP-1, CP-4, and CP-5 are not re-run at the green SHA.

Ledger, committed with this plan, in `tests/checkpoint-retired-selections.json`: CP-1 and CP-2 operand `ReviewThreadVerdictTests`; CP-4 and CP-6 operand `ReviewThreadVerdictTests*`. The class-selection guard reads segment index 3 (`PlanCheckpointClassSelectionGuardTests.cs:367`). Do not retire `ReviewConversationRepliesTests*`, `ReviewThreadRulesTests*`, or `ReviewEndToEndApiTests`. The S1 commit that adds `ReviewThreadVerdictTests` deletes all four ledger entries in that same commit. Leaving CP-4 or CP-6 behind fails the guard once the class exists.

Run:

`scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-13-card-2154-review-thread-verdicts-plan.md --expected-source-sha <committed HEAD> --rows CP-n`

One row group per slice. Native output. The row adds `UseAppHost=false` on Linux. No `-o`, `--output`, or `OutputPath` on a hand-run build. A checkpoint row takes its own build slot.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2154-s1/` | s1-red | `/*/*/ReviewThreadVerdictTests/*` | V-1, V-2, V-3, V-4, V-5, R-1 | 8 executed; 6 failed (the citation, no-line, unclear, human, bot-citation, and summary methods); the two R-1 methods passed | 8 | 14 | true |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2154-s2/` | s2-green | `/*/*/ReviewThreadVerdictTests/*` | V-1, V-2, V-3, V-4, V-5, R-1 | 8 executed, 0 failed | 8 | 14 | true |
| CP-3 | S2 | `CP-2` | s2-reconcile | `/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/Reconcile_judges_other_reviewers_threads_and_resolves_an_addressed_one` | R-2 | 1 executed, 0 failed | 1 | 6 | true |
| CP-4 | S3 | `tests/Antiphon.Tests -> bin-c2154-s3/` | s3-red | `/*/Antiphon.Tests.Review/(ReviewThreadVerdictTests*)\|(ReviewConversationRepliesTests*)\|(ReviewThreadRulesTests*)/*` | V-6, V-7, V-8, V-9, V-10, R-1, R-3, R-4 | 37 executed; 4 failed (approval-after, auto-on step, ParseApproval, outdated reply); every other name passed | 37 | 14 | true |
| CP-5 | S3 | `CP-4` | s3-finish-red | `/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/(Merge_finish_does_not_judge_other_threads_when_auto_verdicts_are_off*)\|(Merge_finish_judges_other_threads_when_auto_verdicts_are_on*)` | V-11 | 2 executed; the auto-on method failed; the auto-off method passed | 2 | 8 | true |
| CP-6 | S4 | `tests/Antiphon.Tests -> bin-c2154-s4/` | s4-green | `/*/Antiphon.Tests.Review/(ReviewThreadVerdictTests*)\|(ReviewConversationRepliesTests*)\|(ReviewThreadRulesTests*)/*` | V-6, V-7, V-8, V-9, V-10, R-1, R-3, R-4 | 37 executed, 0 failed | 37 | 14 | true |
| CP-7 | S4 | `CP-6` | s4-finish-green | `/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/(Merge_finish_does_not_judge_other_threads_when_auto_verdicts_are_off*)\|(Merge_finish_judges_other_threads_when_auto_verdicts_are_on*)` | V-11 | 2 executed, 0 failed | 2 | 8 | true |

CP-1 and CP-2 run only while the class has eight methods. CP-3 reuses CP-2's output. CP-5 reuses CP-4. CP-7 reuses CP-6. Same `After` on each reuse. No `--runner`. No `--platform`.

## Performance budget

No row was timed in this session. Cold `Antiphon.Tests` build walls from CARD-2225 receipts, same project, different selection: `20261210-171736-2fad` 467.88 s and `20261210-173130-83fb` 555.07 s (n=2, nearest-rank p95 555 s, about 9.3 min). The warmer 254.40 s sample in `20261210-172843-89ad` is excluded from that p95. One no-build `ReviewEndToEndApiTests` method in CARD-2225 CP-2 was 75.40 s (`20261211-023913-4836`) and 141.57 s (`20261212-004952-22e7`), p95 142 s, n=2. These estimates are provisional.

Build-inclusive rows (CP-1, CP-2, CP-4, CP-6) are 14 minutes, above that build p95 and under the 30 minute Debug line. The derived row deadline is `max(15, 3 * EstimatedMinutes)` = 42 minutes. CP-3 is 6 minutes (about 2x the 142 s sample, one method, build reused). CP-5 and CP-7 are 8 minutes for two methods in one host. Deadline 18 and 24 minutes. No custom TUnit timeout. Unit bodies are in-process fakes and should be sub-second; the e2e body is the factory, and 2x the 142 s sample still sits inside the row deadline.

Phases, kept separate from slot wait: build (only the fresh rows), assembly discovery, test body, teardown. Unit rows start no container, no migration, and no production runner. One `DecisionChain` per test. E2E uses the existing `ReviewEndToEndApiTests` factory, one host and schema per class process, and refuses the production runner. Record the first red and green wall per row and revise toward 2x measured p95. A single row or a slice group over 30 minutes is a Debug task. Slice groups are CP-1 (14), CP-2+CP-3 (20), CP-4+CP-5 (22), CP-6+CP-7 (22). The seven-row sum is 78 minutes and is not one selection.

Mutation is not part of that sum. Nine method-scoped controls, about 12 minutes each when serial, about 108 minutes. PC-4, PC-7, and PC-8 touch different files and may share one cycle. The `ReviewThreadVerdicts.cs` controls stay serial. No code-checkpoint row exceeds 30 minutes.

## Mutation pack

SourceLanding, after Review. Method-scoped. Not a checkpoint row. Each red is one test failing for the reason named here. Restore before the green run. A build or fixture error is not a red.

| PC | File | Mutant | Red test |
|---|---|---|---|
| PC-1 | `ReviewThreadVerdicts.cs` | A missing line still resolves. | `Addressed_without_a_line_does_not_resolve` |
| PC-2 | `ReviewThreadVerdicts.cs` | A human author gets a reply while the audience is `bots`. | `Human_thread_gets_no_reply_under_the_bots_default` |
| PC-3 | `ReviewThreadVerdicts.cs` | A mid-band answer posts no reply. | `Unclear_band_replies_and_does_not_resolve` |
| PC-4 | `ReviewFinishCheck.cs` | `Summary()` drops the per-key lines and keeps the count sentence. | `Summary_lists_fixed_outdated_and_other_reviewer_verdicts_by_key` |
| PC-5 | `ReviewThreadVerdicts.cs` | An approval at or before `CreatedAt` counts as after. | `Author_approval_at_or_before_the_thread_does_not_resolve` |
| PC-6 | `ReviewThreadVerdicts.cs` | A thrown approval list still resolves on D-4. | `Approval_list_failure_does_not_resolve` |
| PC-7 | `ReviewService.cs` | `AutoThreadVerdicts` false still passes `threadVerdicts: true` at line 739. | `Merge_finish_does_not_judge_other_threads_when_auto_verdicts_are_off` |
| PC-8 | `GitHubCodeHost.cs` | `ParseApproval` returns null for an empty `APPROVED` body. | `ParseApproval_keeps_an_empty_approved_review_and_its_submitted_time` |
| PC-9 | `ReviewThreadVerdicts.cs` | An outdated bot thread gets no reply on the verdict pass. | `Outdated_external_thread_is_replied_and_not_resolved_under_the_default` |

PC-1, PC-2, PC-3, PC-5, PC-6, and PC-9 share `ReviewThreadVerdicts.cs` and run one at a time. PC-4, PC-7, and PC-8 may batch: different files, different methods, each test named exactly. Filter shape `/*/*/ClassName/ExactTestMethod`.

## Docs

Edited when the behavior they describe lands:

- S2: `docs/features/012-review-engine/getting-started.md` settings row at line 1847.
- S4: `docs/features/012-review-engine/api.md` reconcile row near line 447, and `docs/antiphon-api.md` reconcile row near line 1619. Say the bots default, the citation rule, the approval flag defaulting off, the auto flag defaulting off, and the outdated reply being verdict-pass only.
- S4: `docs/features/012-review-engine/examples/pr-review-with-overview.yaml` intake edge, so the example matches `pr-review.yaml`.

## Existing tests affected

Direct new class `ReviewThreadVerdictTests`. Direct new methods on `ReviewConversationRepliesTests`, `ReviewThreadRulesTests`, and `ReviewEndToEndApiTests` (partial `ReviewEndToEndApiTests.ThreadVerdicts.cs` only). The existing reconcile method is updated to set the audience to `all` and is re-run as CP-3. No migration, public DTO, route, operation label, remote-script function, or statement-budget change. CARD-1782 impacted-classes for these paths: none. `tests/impacted-classes.json` has no glob for `ICodeHost`, `ReviewService`, `GitHubCodeHost`, `ReviewPolicy`, or `pr-review.yaml`.

## Out of scope

Per-repo overrides of the four thread settings. Rewriting a repo's `.antiphon/review/workflow.yaml`. Changing `ParseSubmittedReview`. Turning `FinishModelCheck` or `FinishComment` on. Replying from `FollowState` on every poll. Judging threads on the first iteration. One decision call per thread.
