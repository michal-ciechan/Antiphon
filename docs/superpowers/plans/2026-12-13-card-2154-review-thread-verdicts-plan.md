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

Shared recipe (TestDesign freeze). Every external finding carries flag `external`, `CheckId` `external:<login>`, a non-empty `FilePath`, `ExternalCommentId` and `ExternalThreadId`, and status `Open`. Without `ExternalCommentId` the event is always `NotApplicable` (`ReviewThreadVerdicts.cs:123`) and a "no reply" oracle is vacuous. "A reply" means a bot event with `SyncState` `Pending`. `ReviewFindingSync` posts only `Pending` events (`ReviewFindingSync.cs:56`). "No reply" means no `Pending` event on that finding. A `NotApplicable` note is allowed. "Resolves" means status `Fixed` plus a `Fixed` event. Read the file through a dictionary-backed `readAtHead`. Head is a 40-hex SHA. Each `ApplyAsync` call gets a fresh `ScriptedDecisions` answer set; an unscripted question is refused (`ReviewEndToEndFakes.cs:703`). These tests start no process and no database.

| Method | Witness |
|---|---|
| `Addressed_reply_cites_the_file_and_line` | Red. Author `coderabbit[bot]`, `p=0.9`, `ResolveOthersThreads` true, `LineStart` 3, the file has five lines. The `Fixed` event text starts with `Looks addressed at {Short(head)} at {file}:3 ` and the finding resolves. |
| `Addressed_without_a_line_does_not_resolve` | Red. `p=0.9`, `ResolveOthersThreads` true, author `coderabbit[bot]`. Three calls, asserted in this order: `LineStart` null; `LineStart` one past the last line after `ReplaceLineEndings("\n")`; `readAtHead` returns null. None resolves, and none has a `Fixed` event. Today the first call resolves. |
| `Unclear_band_replies_and_does_not_resolve` | Red. Author `coderabbit[bot]`, `p=0.5`, `ResolveOthersThreads` true. Assert first that one `Pending` reply starts with `Could not decide at`. Then assert status `Open` and no `Fixed` event. Today it posts nothing. |
| `Missing_decision_chain_posts_no_reply` | Guard. Passes today (`chain` null, `ReviewThreadVerdicts.cs:42-43`). Author `coderabbit[bot]`. No event of any kind, verdict `unclear`. |
| `Human_thread_gets_no_reply_under_the_bots_default` | Red. Default settings. Three cases, asserted in this order: author `erin` at `p=0.1`; author `erin` at `p=0.5`; flag `external` with `CheckId` `erin` (no `external:` prefix) at `p=0.1`. None has a `Pending` event. Today the first case posts the still-open reply. |
| `Bot_thread_still_open_reply_cites_the_file_and_line` | Red on the citation. Author `coderabbit[bot]`, `p=0.1`, `LineStart` 3. One `Pending` reply starts with `Still open at {Short(head)} at {file}:3 `. A reply exists today and lacks file:line. |
| `Refused_answer_posts_no_reply` | Guard. Passes today (`ReviewThreadVerdicts.cs:70-81`). Author `coderabbit[bot]`. Two calls, asserted in this order: the question is unscripted (refused); then `ScriptedDecisions.Offline` is true, so `DecideAsync` throws `DecisionChainException`. Neither call adds an event. |
| `Summary_lists_fixed_outdated_and_other_reviewer_verdicts_by_key` | Red. A report with one of each verdict (`fixed`, `outdated`, `addressed` with a `file:line` detail, `not-addressed`, `unclear`). Assert first that each key is on its own line with its verdict name. Then assert that the GitHub #66 count sentence is still present, `1 addressed, 1 not addressed, 1 unclear`. Today the other-reviewer keys are counts only. |

CP-1 at this commit: 8 executed; the six red methods failed; `Missing_decision_chain_posts_no_reply` and `Refused_answer_posts_no_reply` passed. The checkpoint tool exits failed-tests when any test fails (`RowRunner.cs:538-540`). That non-zero exit, with those six `FAILED` names, is the witness. Do not rerun CP-1 after S2.

## S2 — citation, audience, unclear reply, summary lines

- `server/Application/Review/ReviewThreadVerdicts.cs` — D-1, D-2, D-3, and the four reply templates except the outdated sentence (that waits for S4). Audience `bots` is the default once the property exists.
- `server/Application/Review/ReviewFinishCheck.cs` — per-key lines in `Summary()` for the five verdict names. Keep the count sentence byte-for-byte in structure: `Other reviewers' threads (GitHub #66): {n} addressed, {n} not addressed, {n} unclear`.
- `server/Application/Settings/ReviewPolicySettings.cs` — `OthersReplyAudience` default `"bots"`, next to `ReplyToOthersThreads` (`:286`). Not on the repo type. Not in the `ForRepo` overlay.
- `server/Application/Review/ReviewPolicySettingsValidator.cs` — `Problems()` refuses an audience other than `off`, `bots`, or `all`.
- `docs/features/012-review-engine/getting-started.md:1847` — the settings row gains `OthersReplyAudience` default `bots`, and says a human thread gets no reply until the audience is `all`.
- `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.ThreadVerdicts.cs` — the existing method's author is `erin` (`:39`). Set `OthersReplyAudience = "all"` for that test and restore it in the `finally` beside `ResolveOthersThreads`. Assertions stay: event text `StartsWith("Looks addressed at bbbbbbb")` (`:55`) and the summary contains `Other reviewers' threads (GitHub #66): 1 addressed, 0 not addressed, 0 unclear` (`:58`). The new citation sits after the short SHA, so the prefix still matches. TestDesign adds recipient evidence after `:58`. Wait with `WaitForFindingAsync` until the external finding's bot `Fixed` event is `Synced`. Then `pr.Replies` holds an entry for comment `950` whose body starts with `Looks addressed at bbbbbbb at src/Lease.cs:3 `, and `pr.Resolved` contains `T9`. Keep the `ScriptedPr` returned by `factory.Host.Open`.
- `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.RefreshRaces.cs` — `Reconciling_twice_at_the_same_head_replies_once_per_thread` counts a `Still open at bbbbbbb` event on the `erin` thread (`:144-169`). Under the bots default that event may not exist. Set `OthersReplyAudience = "all"` for that test and restore it in its `finally`. The count assertion stays at 1.
- `tests/Antiphon.Tests/Review/ReviewThreadVerdictTests.cs` — two guard methods. They need the new property, so they cannot compile before this commit. Their red is Mutation (PC-3, PC-4).
  - `Off_audience_posts_no_reply_even_when_replies_are_on`. `OthersReplyAudience` `off`, `ReplyToOthersThreads` true, `ResolveOthersThreads` false, author `coderabbit[bot]`. Two calls, asserted in this order: `p=0.1`, then `p=0.5`. Neither has a `Pending` event.
  - `Validator_refuses_an_unknown_or_empty_reply_audience`. `ReviewPolicySettingsValidator.Problems` names `OthersReplyAudience` for `everyone`, then for an empty string. Then it returns no audience problem for `off`, `bots`, and `all`.

Do not add the auto flag, the approval flag, `ListApprovalsAsync`, the workflow node, or the outdated reply in this slice.

CP-2 at this commit: the ten methods, 10 executed, 0 failed. CP-3: the two reconcile methods, 2 executed, 0 failed. Run both before S3 adds methods to `ReviewThreadVerdictTests`.

## S3 — red witnesses for audit slice 2

Add five methods to `ReviewThreadVerdictTests` (they are absent from CP-1 and CP-2). Add one method each to the two existing classes. Add two methods to the e2e partial. The red commit adds properties, the parser, and the step only as far as compilation requires, with the old behavior, so the assertions fail at runtime.

Stubs in this commit:

- `ResolveOthersOnAuthorApproval` default false. `AutoThreadVerdicts` default false. Validator leaves the bools alone.
- `ParseApproval` returns null for every input, including an empty-body `APPROVED` review. `ListApprovalsAsync` on `GitHubCodeHost` returns an empty list. The interface default is an empty list. Wrappers are not required to forward until S4, and no production call exists yet.
- Node `thread-verdicts` and step `ThreadVerdicts` that always returns the auto-off skip sentence and never calls `ApplyAsync`.
- `ApplyAsync` gains the approval source as an optional trailing parameter. The S1 and S2 call sites compile unchanged, because CP-6 runs those same methods. The stub ignores it.
- Do not change `ReviewService.cs:739`. Do not change `ParseSubmittedReview`.
- TestDesign moves the example edit into this commit. `docs/features/012-review-engine/examples/pr-review-with-overview.yaml` gains the same node, at the same position in `nodes`, with the same intake edge and the same `sections.intake.nodes` entry as `pr-review.yaml`. `ReviewWorkflowValidatorTests.C2110_worked_example_validates_with_and_without_the_prompt_node` asserts that the stripped example equals the embedded default in nodes (ordered), edges, and sections (`ReviewWorkflowValidatorTests.Publish.cs:176-181`). It goes red in any commit that changes only one of the two files. S4 does not edit either yaml.
- TestDesign: four existing e2e methods pin the executed node order, and the inserted node changes it. Insert `("thread-verdicts", "Skipped", null)` after each `fix-verify` tuple. `A_pr_with_findings_is_fixed_human_approved_kept_up_to_date_and_merged` has two pins, at `ReviewEndToEndApiTests.cs:147` (iteration 1) and `:285` (iteration 2; auto is off). `A_low_risk_clean_pr_is_bot_approved_and_merged_on_the_code_host_while_the_merge_gate_waits` pins at `:325`. `A_release_image_bump_skips_the_model_review_and_is_bot_approved` pins at `ReviewEndToEndApiTests.SimpleChange.cs:50`, and `Take(8)` becomes `Take(9)`. `A_simple_change_still_needs_a_person_when_an_approval_rule_fires` pins at `:107`, and `Take(7)` becomes `Take(8)`. `PersonFixed.cs:74` uses `ShouldContain` and `FixVerify.cs:164` uses `IndexOf`. Neither changes.

Shared recipe for the new unit methods: the S1 recipe, plus an approval source that returns a scripted `CodeHostApproval` list or throws, and counts its calls. `CreatedAt` of the finding is the thread time T.

| Method | Class | Witness |
|---|---|---|
| `Author_approval_after_the_thread_resolves_only_when_that_rule_is_on` | `ReviewThreadVerdictTests` | Red. Author `coderabbit[bot]`. The approval is by `coderabbit` (bare) at T+1 minute. Citation present, `p=0.9`, `ResolveOthersThreads` false. Asserted in this order. (1) The flag is false: no resolve, and zero approval-source calls. (2) The flag is true: the finding resolves, and the source was called once. The stub fails here. (3) The flag is true and `LineStart` is null: no resolve. (4) The flag is true and `p=0.5`: no resolve. Use a fresh finding for each step. |
| `Author_approval_at_or_before_the_thread_does_not_resolve` | `ReviewThreadVerdictTests` | Guard. Flag true, citation present, `p=0.9`, author `coderabbit[bot]`. Asserted in this order: an approval at exactly T, then an approval at T−1 minute. Neither resolves. Passes while the rule is unread. |
| `Another_reviewers_approval_does_not_resolve` | `ReviewThreadVerdictTests` | Guard. Flag true, citation present, `p=0.9`, author `coderabbit[bot]`. The only approval is by `dana`, at T+1 minute. Does not resolve. |
| `Approval_list_failure_does_not_resolve` | `ReviewThreadVerdictTests` | Guard. The approval source throws `CodeHostException`, flag true, citation present, `p=0.9`. Does not resolve, and `ApplyAsync` returns normally. |
| `Thread_verdicts_step_skips_without_a_decision_when_off_first_or_dry_run` | `ReviewThreadVerdictTests` | Guard once the stub step exists. TestDesign renamed it from `..._when_auto_is_off` to cover the three D-5 skips. Build the walk the way `ReviewBaseMovedScopeTests.World` does (`ReviewBaseMovedScopeTests.cs:166-195`). It uses a `ServiceCollection` with `IOptions<ReviewPolicySettings>`, a `CodeHostRouter` over a `ScriptedCodeHost` with `CanReadFiles`, and the scripted `DecisionChain`. Add an `IReviewWalkStore` fake whose `TrackedOpenFindingsWithEventsAsync` returns one open external bot finding and whose `AddFindingEvent` records. Asserted in this order, each with zero scripted requests and no event. (1) Iteration 2, auto off: the auto-off sentence. (2) Iteration 1, no earlier iteration, auto on: the first-iteration sentence. (3) Iteration 2, `Run.DryRun` true, auto on: the dry-run sentence. |
| `Thread_verdicts_step_judges_once_when_auto_is_on` | `ReviewThreadVerdictTests` | Red. The same walk, flag true, iteration 2 with an earlier iteration that has a head, and two open external bot threads. Exactly one scripted request names both `addressed_<key>` questions, and the node succeeds. The stub still skips. |
| `ParseApproval_keeps_an_empty_approved_review_and_its_submitted_time` | `ReviewConversationRepliesTests` | Red. Asserted in this order. (1) Empty body, state `APPROVED`, login and `submitted_at` present: a non-null `CodeHostApproval` with that login and time. The stub fails here. (2) State `CHANGES_REQUESTED`, then `COMMENTED`: null. (3) `APPROVED` with neither `submitted_at` nor `created_at`: null. (4) `APPROVED` with an empty login: null. (5) `APPROVED` with only `created_at`: that time. Do not change `ParseSubmittedReview_keeps_a_submitted_body_and_skips_pending_and_empty`. |
| `ListApprovalsAsync_keeps_only_approved_reviews` | `ReviewConversationRepliesTests` | Red. TestDesign added it. A `GitHubCodeHost` over a recording handler, built the way `GitHubCodeHostTests.cs:195-205` builds one, with a target that carries a captured repository identity. One page of four reviews: `APPROVED` with an empty body by `octocat`, `CHANGES_REQUESTED` by `erin`, `COMMENTED` with a body by `erin`, and `APPROVED` by `dana`. The result is exactly the two approvals, `octocat` and `dana`. The request path is `pulls/{n}/reviews?per_page=…&page=1`. The stub returns an empty list. |
| `Outdated_external_thread_is_replied_and_not_resolved_under_the_default` | `ReviewThreadRulesTests` | Red on the reply. Default settings. Two external findings with comment ids: `coderabbit[bot]` and `erin`. Asserted in this order. (1) `ReviewThreadSync.Apply` with both threads `IsOutdated: true` sets both findings to `Outdated` and adds no event. That covers the sync path. The reply below must not come from `FollowState`. (2) One `ApplyAsync` at the head posts one `Pending` reply on the bot finding that starts with `Outdated at {Short(head)}`. The stub fails here. (3) Neither finding is `Fixed` or has a `Fixed` event. (4) The scripted chain received zero requests. (5) The `erin` finding has no `Pending` event. (6) A second `ApplyAsync` at the same head adds no event. |
| `Merge_finish_does_not_judge_other_threads_when_auto_verdicts_are_off` | `ReviewEndToEndApiTests` | Guard. Default flag. Open a PR, reach `AwaitingFixes`, and import one external thread by `coderabbit[bot]` (comment `950`, unique body text) through refresh. Record `factory.Decisions.Requests.Count`, then merge and wait for `Merged`. No request after that mark names `addressed_<key>` or contains the body text, and the external finding has no bot `Reply` event. Passes today if the test does not require the property to be absent: set nothing, or set the new property false. |
| `Merge_finish_judges_other_threads_when_auto_verdicts_are_on` | `ReviewEndToEndApiTests` | Red. The same setup, with the flag true. Script `addressed_<key>` at 0.9, and set `CanReadFiles` with the final-head file holding line 3. Also keep Antiphon's own published `SEED-0001` finding open, with its anchor still in the final-head file. Asserted in this order. (1) Exactly one request after the mark contains the body text. Line 739 still omits `threadVerdicts: true`, so this fails at S3. (2) `WaitForFindingAsync` sees the external finding's bot `Reply` event `Synced`, and `pr.Replies` holds `950` with a body that starts with `Looks addressed at`. (3) No `pr.Replies` body and no event on the own finding starts with `Still present in`. Restore the flag and the capabilities in `finally`. |

`Merge_finish_does_not_judge_other_threads_when_auto_verdicts_are_off` is not a prefix of `Merge_finish_judges_other_threads_when_auto_verdicts_are_on`. Keep both full names in the filter. `factory.Decisions` is shared by the class (`ReviewEndToEndApiTests.cs:27`), so only requests after the mark count.

CP-4 at this commit: 41 executed (16 + 14 + 11). Failed: the approval-after method, the auto-on step method, `ParseApproval_keeps_an_empty_approved_review_and_its_submitted_time`, `ListApprovalsAsync_keeps_only_approved_reviews`, and `Outdated_external_thread_is_replied_and_not_resolved_under_the_default`. Every other executed name passed. A pre-existing failure is confirmed at the base commit before it is treated as this card's red. CP-5: 2 executed; the auto-on merge method failed; the auto-off merge method passed. Non-zero exits are the witness. CP-8: the four node-order methods, 4 executed, 0 failed. CP-9: the example method, 1 executed, 0 failed.

## S4 — auto verdicts, approvals, outdated reply

Starts after `feat/card-task-8adb644d` has landed, or under the hunk limits in Ground truth.

- `ReviewService.cs:739` — pass `threadVerdicts: PolicyFor(run).ForRepo(...).Policy.AutoThreadVerdicts && !run.DryRun`. Leave `replyStillPresent` false.
- `ReviewThreadVerdicts.ApplyAsync` — when D-4 is on, call `ListApprovalsAsync` once. Resolve on a strictly later approval plus a citation. On `CodeHostException` or an empty list, skip only that rule. Add external findings already in `Outdated` that have no prior outdated reply. Do not ask the model about those. Post D-6's sentence when the audience allows. The early return at `ReviewThreadVerdicts.cs:40-41` must not drop an outdated-only pass. Zero open threads means zero decision calls.
- `GitHubCodeHost.ParseApproval` and `ListApprovalsAsync` — D-7.
- Forward `ListApprovalsAsync` on `ReviewDryRunCodeHost`, `ReviewAuditedCodeHost`, `ListingFails`, and `ScriptedCodeHost`.
- Replace the always-skip step with D-5: skip on flag off, first iteration, or dry run; otherwise one `ApplyAsync`.
- Docs listed under Docs. Keep the reconcile count sentence and the `Looks addressed at` prefix. The example yaml was already updated in S3.

CP-6: the CP-4 filter, 41 executed, 0 failed. CP-7: the two merge methods, 2 executed, 0 failed. CP-10: the two reconcile methods again, 2 executed, 0 failed, because S4 changes `ApplyAsync` on the reconcile path. CP-11: the four node-order methods again, 4 executed, 0 failed, because S4 replaces the step body. If S4 edits either workflow yaml, it also reruns CP-9 at S4 and reports that row as unlisted.

## Verification design

TestDesign froze this section on 2026-12-13 against `origin/master` `a01cb5ae71ed150f3af5396f9d3b6d1e9c87ce6b`. The decisions D-1 to D-9 and the S2 and S4 production bullets are unchanged. TestDesign changed three things. It named every test, recipe, and oracle. It added four test methods (`Another_reviewers_approval_does_not_resolve`, `ListApprovalsAsync_keeps_only_approved_reviews`, and the two S2 guards) and renamed one step method. It moved the example yaml edit from S4 to S3, and added edits or rows for six existing tests the plan missed: `Reconciling_twice…`, the four node-order pins, and `C2110_worked_example…`.

Code runs the closed table below, one `--after` invocation per slice, from the assigned worktree, with `--expected-source-sha` set to that slice's commit. Red rows (CP-1, CP-4, CP-5) are expected to exit non-zero, with exactly the named failures. Exit 0 on a red row is not red. A passing row with zero executed tests is a stub. Review's green receipts are CP-2, CP-3, CP-6, CP-7, CP-8, CP-9, CP-10, and CP-11. CP-1, CP-4, and CP-5 are not rerun at the green SHA.

Restart impact: none in this task. A master land is not activation. The server picks up the node and the settings when it next runs this commit.

### Inspection

| Bodies read | Boundary |
|---|---|
| `ReviewThreadVerdicts.ApplyAsync`, `Event`, `Snippet`, `RepeatKey` (`ReviewThreadVerdicts.cs:35-140`) | External filter: flag, open status, non-empty `FilePath` (`:38-39`). Today `Outdated` is not an open status (`ReviewRoundsPolicy.cs:56-57`), so S4 adds outdated findings explicitly. Null chain, `DecisionChainException`, and a refused answer return before any event (`:42-43`, `:70-73`, `:78-81`). An event is `Pending` only when `reply` is true and `ExternalCommentId` is set (`:123`). Bands are at `:85` and `:98`. Resolve reads no line (`:87-94`). V-1 to V-4, V-10, V-12, R-1. |
| `ReviewFinishReport.Summary` (`ReviewFinishCheck.cs:18-36`); `CheckAsync` still-present reply (`:88-110`) | The count sentence is at `:31-32`. The still-present reply needs `replyStillPresent` and `ExternalCommentId` (`:93`). V-5, V-11. |
| `ReviewService.FinishCheckAsync` (`:1913-2000`); the merge finish call (`:739`); reconcile (`:1709`); `SyncThreadsAsync` (`:2026-2030`) | Merge passes the defaults today. Reconcile passes `threadVerdicts: true`. `FinishCheckAsync` resolves the host with `router.Resolve`, with no audit wrapper (`:1920`). A dry run returns from `SyncThreadsAsync` before any import (`:2028`), so a dry run has no external finding to judge on merge. V-11, R-2. |
| `ReviewFindingSync.SyncAsync` (`ReviewFindingSync.cs:27-90`); `ReviewFindingSyncStore.PendingFindingIdsAsync` | Posts every `Pending` event of a run whose iteration has a head. It does not filter on run status, so merge-finish events are delivered after `Merged`. It resolves the thread on a bot `Fixed` (`ExternalThreadId ?? ExternalCommentId`). A transient failure stays `Pending`. Delivery inventory. |
| `ReviewThreadSync.Apply` import and `FollowState` (`ReviewThreadSync.cs:130-160`, `:285-301`); `Bare` (`:232-236`) | The import sets `CheckId` `external:<login>`, `ExternalCommentId`, `ExternalThreadId`, and `CreatedAt` = the first comment time. `FollowState` sets `Outdated` and adds no event. V-10, G-21. |
| `GitHubCodeHost.ListSubmittedReviewsAsync` and `ParseSubmittedReview` (`GitHubCodeHost.cs:1132-1151`, `:1231-1250`); `GitHubCodeHostTests` handler (`:195-205`) | The paging loop that `ListApprovalsAsync` copies. A handler-backed host is constructible in a unit test. V-9, V-14, R-3. |
| `ReviewFixVerifySteps.FixVerifyAsync` (`:23-31`); `ReviewWalk.Policy`, `Binding`, `Host` (`ReviewWalk.cs:223-262`); `ReviewBaseMovedScopeTests.World` (`:166-195`); `IReviewWalkStore` (`:63`, `:75`) | First-iteration detection by an earlier iteration with a head. A walk with services, a router over `ScriptedCodeHost`, and a store fake reaches a step without a database. `ReviewWalkUnitTests.Walk` passes `null!` services, so it cannot reach the step. V-8. |
| `ReviewEndToEndApiTests` factory (`:25-30`), `ThreadVerdicts.cs`, `RefreshRaces.cs:129-176`, `PersonFixed.cs:115-150`, `ScriptedCodeHost.ReplyToThreadAsync` and `ResolveThreadAsync` (`ReviewEndToEndFakes.cs:387-402`), `ScriptedDecisions` (`:703-730`) | One factory per class, not in parallel. The finding-sync job runs in the host, and `pr.Replies` and `pr.Resolved` are the recipient record. `Decisions.Requests` accumulates across the class's tests. V-11, V-15, R-2, R-5. |
| `ReviewEndToEndApiTests.cs:147`, `:285`, `:325`; `SimpleChange.cs:50`, `:107`; `ReviewWorkflowValidatorTests.Publish.cs:139-182` | The executed node order is pinned, and the overview example must equal the embedded default. R-6, R-7. |

### Delivery inventory

No new queue, no new session input, and no migration. The new producers write into the existing `ReviewFindingEvents` `Pending` path, which the existing `ReviewFindingSync` job delivers.

| Delivery | Producer → destination | Persistence boundary | Recovery | Receipt by durable identity |
|---|---|---|---|---|
| Verdict reply on reconcile (changed text, new audience gate) | `ApplyAsync` from reconcile → `ReplyToThreadAsync(commentId)`, and `ResolveThreadAsync(threadId)` on a bot `Fixed` | The reconcile save of the `Pending` event | Existing: stays `Pending` on a transient host failure. Replies are once per head by `RepeatKey`. | CP-3/CP-10 `Reconcile_judges_…`: the event is `Synced`, `pr.Replies` holds comment `950` with the cited text, and `pr.Resolved` holds `T9`. |
| Verdict reply on merge finish (new producer at `:739`) | `ApplyAsync` from `FinishCheckAsync` → the same | `SaveClaimedAsync(requireUnfinished)` (`ReviewService.cs:745`). A lost claim saves nothing and posts nothing (CARD-2220). | Existing finding-sync retry. | CP-7 `Merge_finish_judges_…`: the bot `Reply` event is `Synced` and `pr.Replies` holds comment `950`. |
| Verdict reply from the `thread-verdicts` node (new producer) | Step → `ApplyAsync` → `walk.Store.AddFindingEvent` → the same | The walk's node save | Existing. | Unit only (`Thread_verdicts_step_judges_once_when_auto_is_on`: the node result and the store record). The substitute for recipient evidence is the merge row above, which delivers the same event shape (`Reply`, `Pending`, `ExternalCommentId`). |
| Outdated reply on a verdict pass (new event kind) | `ApplyAsync` → the same | As its caller | Existing. Once per head. | Unit only: `Outdated_external_thread_…`, a `Pending` event on the bot finding. The same substitute applies. |

Busy, already-eligible, and crash or enqueue-failure cases apply to a waiting caller or a queue insert. Here the sync loop is the existing poller and nothing waits on it. Crash before the save leaves no event. A crash after the save leaves a `Pending` event that the next pass posts. Both are existing behaviour, already covered by the finding-sync tests. The substitute for GitHub is `ScriptedCodeHost`. Negative oracles ("no reply") assert that no `Pending` event exists. That is decisive because the sync posts only `Pending` events (`ReviewFindingSync.cs:56`). The safety-critical delivery guards are the audience and resolve gates G-1 to G-7, G-19, G-20, and G-21. Each has a PC.

### Proves it works now

- V-1: An addressed bot reply cites `file:line`, and the finding resolves under `ResolveOthersThreads`. Unit. `Addressed_reply_cites_the_file_and_line`. CP-2, CP-6.
- V-2: No resolve without a valid line: line missing, line past the end, or file gone. Unit. `Addressed_without_a_line_does_not_resolve`. CP-2, CP-6.
- V-3: A mid-band answer replies `Could not decide at` and does not resolve. Unit. `Unclear_band_replies_and_does_not_resolve`. CP-2, CP-6.
- V-4: Under the bots default, a person gets no reply: a human still-open, a human unclear, or an author with no `external:` prefix. A bot still-open reply cites the line. Unit. `Human_thread_gets_no_reply_under_the_bots_default`, `Bot_thread_still_open_reply_cites_the_file_and_line`. CP-2, CP-6.
- V-5: The summary has per-key lines and keeps the count sentence. Unit. `Summary_lists_fixed_outdated_and_other_reviewer_verdicts_by_key`. CP-2, CP-6.
- V-6: An approval by the author strictly after the thread resolves, only with the flag, with a citation, and at `p >= 0.8`. Unit. `Author_approval_after_the_thread_resolves_only_when_that_rule_is_on`. CP-4 red, CP-6.
- V-7: An approval at or before the thread, or a thrown list, does not resolve. Unit. `Author_approval_at_or_before_the_thread_does_not_resolve`, `Approval_list_failure_does_not_resolve`. CP-4, CP-6.
- V-8: The step skips with no decision when auto is off, on the first iteration, or in a dry run. It judges once, in one batched request, when auto is on. Unit. `Thread_verdicts_step_skips_without_a_decision_when_off_first_or_dry_run`, `Thread_verdicts_step_judges_once_when_auto_is_on`. CP-4, CP-6.
- V-9: `ParseApproval` keeps an empty `APPROVED` review and its time. It rejects other states, a missing time, and an empty login. Unit. `ParseApproval_keeps_an_empty_approved_review_and_its_submitted_time`. CP-4 red, CP-6.
- V-10: On a verdict pass, an outdated bot thread gets one outdated reply. It is not resolved, the model is not asked, and a human outdated thread stays quiet. The sync path stays quiet. Unit. `Outdated_external_thread_is_replied_and_not_resolved_under_the_default`. CP-4 red, CP-6.
- V-11: Merge finish judges other threads only when auto is on, and never posts Antiphon's own still-present reply from that path. E2E. `Merge_finish_does_not_judge_other_threads_when_auto_verdicts_are_off`, `Merge_finish_judges_other_threads_when_auto_verdicts_are_on`. CP-5 red, CP-7.
- V-12: Audience `off` posts nothing. The validator refuses an unknown or empty audience. Unit. `Off_audience_posts_no_reply_even_when_replies_are_on`, `Validator_refuses_an_unknown_or_empty_reply_audience`. CP-2, CP-6.
- V-13: Another reviewer's approval does not resolve. Unit. `Another_reviewers_approval_does_not_resolve`. CP-4, CP-6.
- V-14: `ListApprovalsAsync` returns only `APPROVED` reviews, empty bodies included. Unit, over a recording HTTP handler. `ListApprovalsAsync_keeps_only_approved_reviews`. CP-4 red, CP-6.
- V-15: Recipient receipt. The reconcile reply and resolve, and the merge reply, reach `ScriptedCodeHost` by comment id and thread id. E2E. CP-3, CP-7, CP-10.

### Guards the regression

| ID | Regression | Test and decisive assertion |
|---|---|---|
| R-1 | A missing chain, a refused answer, or a thrown decision posts a reply | `Missing_decision_chain_posts_no_reply`, `Refused_answer_posts_no_reply`: no event. CP-1 (passes at red), CP-2, CP-6. |
| R-2 | Reconcile loses its prefix, its count sentence, or its resolve | `Reconcile_judges_other_reviewers_threads_and_resolves_an_addressed_one`, with audience `all`: `StartsWith("Looks addressed at bbbbbbb")`, the count sentence, and `pr.Resolved` holds `T9`. CP-3, CP-10. |
| R-3 | `ParseSubmittedReview` starts keeping empty bodies (CARD-2412) | `ParseSubmittedReview_keeps_a_submitted_body_and_skips_pending_and_empty`, unchanged. CP-4, CP-6. |
| R-4 | Pre-existing reply and thread rules | The other 12 methods of `ReviewConversationRepliesTests` and the other 10 of `ReviewThreadRulesTests` (measured 22/22 on 2026-12-13). CP-4, CP-6. |
| R-5 | Replies stop being once per head | `Reconciling_twice_at_the_same_head_replies_once_per_thread`, with audience `all`: the count is 1. CP-3, CP-10. |
| R-6 | The pinned executed node order breaks | The four node-order methods, with `thread-verdicts` `Skipped` inserted. CP-8, CP-11. |
| R-7 | The overview example drifts from the embedded default | `ReviewWorkflowValidatorTests.C2110_worked_example_validates_with_and_without_the_prompt_node`, unchanged. CP-9. |

### Guard inventory

| Guard | Plan boundary | PC |
|---|---|---|
| G-1 | D-3. Resolve needs a valid citation: a line, inside the file, and the file present at the head. | PC-1 |
| G-2 | D-1. Under `bots`, a person gets no reply, in any band. A `CheckId` with no `external:` prefix is a person. | PC-2 |
| G-3 | D-1. Audience `off` posts no reply even when `ReplyToOthersThreads` is true. | PC-3 |
| G-4 | D-1. The validator refuses any audience other than `off`, `bots`, or `all`, including empty. | PC-4 |
| G-5 | D-2. A mid-band answer never resolves, and it gets the unclear reply. | PC-5 |
| G-6 | D-2. With no decision chain, nothing is posted. | PC-6 |
| G-7 | D-2. A refused answer or a thrown decision posts nothing. | PC-7 |
| G-8 | Summary. Per-key lines exist, and the GitHub #66 count sentence stays. | PC-8 |
| G-9 | D-4. Only an approval strictly after `CreatedAt` counts. | PC-9 |
| G-10 | D-4. The approval rule applies only when `ResolveOthersOnAuthorApproval` is true. | PC-10 |
| G-11 | D-4. The approval rule still needs the D-3 citation and `p >= 0.8`. | PC-11 |
| G-12 | D-4. Only the thread author's approval counts. | PC-12 |
| G-13 | D-4. A `CodeHostException` from the approval list does not resolve. | PC-13 |
| G-14 | D-7. `ParseApproval` returns non-null only for `APPROVED` with a login and a parseable time. | PC-14 |
| G-15 | D-7. `ListApprovalsAsync` returns only `ParseApproval` hits. | PC-15 |
| G-16 | D-5. The step makes no decision when auto is off, on the first iteration, or in a dry run. | PC-16 |
| G-17 | D-5. One batched decision per pass, not one per thread. | PC-17 |
| G-18 | D-5. Merge finish judges other threads only when auto is on. | PC-18 |
| G-19 | D-5. Merge finish never posts Antiphon's own still-present reply (`replyStillPresent: false`). | PC-19 |
| G-20 | D-6. On a verdict pass, an outdated thread gets no model call and no resolve under the defaults. Only a bot gets the reply, once per head. | PC-20 |
| G-21 | D-6. The sync path (`FollowState`) posts nothing for an outdated external thread. | PC-21 |

21 guards, 21 PCs, none missing, and no PC mapped to two guards. Three guards have no PC, for these reasons. Wrapper forwarding of `ListApprovalsAsync` (`ReviewDryRunCodeHost`, `ReviewAuditedCodeHost`, `ListingFails`) fails closed: a wrapper that does not forward hides approvals, and nothing resolves. Review checks it by reading. D-9 (the settings are not in the `ForRepo` overlay) is configuration shape, not a post, resolve, or spend guard. Review checks it by reading. The merge-path `!run.DryRun` conjunct is unreachable through the product, because a dry run imports no external thread (`ReviewService.cs:2028`) and so has nothing to judge. G-16 covers the dry-run skip at the step, where a store can supply a finding.

### Positive controls

Code runs V/R only. Review judges this design before land. SourceLanding Mutation runs every variant after land, method-scoped:

`--treenode-filter "/*/*/ClassName/ExactTestMethod"`

Each cycle is baseline, one compiling defect, the named red, restore, then a fresh green. Zero tests, a compile error, or an extra failed method is not red. All 41 variants are `higher-tier-required` with reason `binding-missing`. A binding is required after Code, against the landed SHA, per `docs/mechanical-pc-contract.md`. Line numbers here are navigation only. Variants on one method rely on assertion order, so each mutant fails at its own assertion. Code may add words to a new test name, keeps the stem, and checks the roster for a suffix collision.

| PC | Variant | Case | Compiling defect (file) | Reachability | Oracle: red at |
|---|---|---|---|---|---|
| PC-1 | no-line | V-2 | Treat a null `LineStart` as cited (`ReviewThreadVerdicts.cs`). | `p=0.9`, `ResolveOthersThreads` true, `LineStart` null. | `Addressed_without_a_line_does_not_resolve`, first call: resolved. |
| PC-1 | past-end | V-2 | Drop the upper bound of the line check. | Line = length + 1. | Same method, second call: resolved. |
| PC-1 | file-gone | V-2 | Treat null file text as cited. | `readAtHead` returns null. | Same method, third call: resolved. |
| PC-2 | human-still-open | V-4 | Let `bots` allow any author on the still-open band (`ReviewThreadVerdicts.cs`). | `erin`, `p=0.1`. | `Human_thread_gets_no_reply_under_the_bots_default`, first case: a `Pending` event. |
| PC-2 | human-unclear | V-4 | Skip the audience gate on the unclear reply only. | `erin`, `p=0.5`. | Same method, second case. |
| PC-2 | unprefixed-bot | V-4 | Treat a `CheckId` with no `external:` prefix as a bot. | `CheckId` `erin`, `p=0.1`. | Same method, third case. |
| PC-3 | off-still-open | V-12 | Treat `off` as `bots` on the still-open band. | `off`, `ReplyToOthersThreads` true, bot, `p=0.1`. | `Off_audience_posts_no_reply_even_when_replies_are_on`, first call. |
| PC-3 | off-unclear | V-12 | Skip the `off` check on the unclear reply. | `off`, bot, `p=0.5`. | Same method, second call. |
| PC-4 | accept-unknown | V-12 | Accept any non-empty audience (`ReviewPolicySettingsValidator.cs`). | `everyone`. | `Validator_refuses_an_unknown_or_empty_reply_audience`, first assertion. |
| PC-4 | accept-empty | V-12 | Skip the check for an empty string. | `""`. | Same method, second assertion. |
| PC-5 | resolve-unclear | V-3 | Resolve at `p >= OpenAt` when `ResolveOthersThreads` is true (`ReviewThreadVerdicts.cs`). | Bot, `p=0.5`, `ResolveOthersThreads` true. | `Unclear_band_replies_and_does_not_resolve`, the resolve assertion. |
| PC-5 | no-unclear-reply | V-3 | Restore today's silent mid-band. | Same. | Same method, the reply assertion. |
| PC-6 | no-chain-posts | R-1 | In the null-chain branch, add a `Pending` reply per finding (`ReviewThreadVerdicts.cs`). | `chain` null, bot. | `Missing_decision_chain_posts_no_reply`: an event exists. |
| PC-7 | refused-posts | R-1 | Treat a refused answer as `p=0.5` (`ReviewThreadVerdicts.cs`). | An unscripted question. | `Refused_answer_posts_no_reply`, first call: a `Pending` unclear reply. |
| PC-7 | thrown-posts | R-1 | In the `DecisionChainException` catch, add a `Pending` reply per finding. | `Offline` true. | Same method, second call. |
| PC-8 | drop-key-lines | V-5 | `Summary()` omits the per-key lines (`ReviewFinishCheck.cs`). | One verdict of each kind. | `Summary_lists_…_by_key`, the key-line assertion. |
| PC-8 | drop-count-sentence | V-5 | Replace the count sentence with the key lines. | Same. | Same method, the count-sentence assertion. |
| PC-9 | equal-counts | V-7 | Compare with `>=` (`ReviewThreadVerdicts.cs`). | Approval at exactly T. | `Author_approval_at_or_before_the_thread_does_not_resolve`, first assertion. |
| PC-9 | earlier-counts | V-7 | Compare with `!=` instead of `>`. | Approval at T−1 minute. The equal case still passes under this mutant. | Same method, second assertion. |
| PC-10 | ignore-flag | V-6 | Apply the approval rule when the flag is false (`ReviewThreadVerdicts.cs`). | Flag false, approval after, citation, `p=0.9`. | `Author_approval_after_…_rule_is_on`, step (1): resolved. |
| PC-11 | approval-no-line | V-6 | Skip the citation check on the approval rule only. | Flag true, `LineStart` null. | Same method, step (3). |
| PC-11 | approval-mid-band | V-6 | Apply the approval rule at any `p`. | Flag true, `p=0.5`. | Same method, step (4). |
| PC-12 | any-login | V-13 | Ignore the login when matching approvals (`ReviewThreadVerdicts.cs`). | Approval by `dana` only. | `Another_reviewers_approval_does_not_resolve`: resolved. |
| PC-13 | thrown-resolves | V-7 | Treat a `CodeHostException` from the list as approved (`ReviewThreadVerdicts.cs`). | The source throws. | `Approval_list_failure_does_not_resolve`: resolved. |
| PC-14 | drop-empty | V-9 | `ParseApproval` returns null for an empty body (`GitHubCodeHost.cs`). | Empty `APPROVED`. | `ParseApproval_…_submitted_time`, step (1). |
| PC-14 | keep-other-state | V-9 | Drop the `APPROVED` state check. | `CHANGES_REQUESTED`. | Same method, step (2). |
| PC-14 | keep-missing-time | V-9 | Return `DateTime.UtcNow` when both times are missing. | Neither time present. | Same method, step (3). |
| PC-14 | keep-empty-login | V-9 | Drop the login check. | Empty login. | Same method, step (4). |
| PC-15 | keep-all | V-14 | `ListApprovalsAsync` maps every review with a login and time, whatever its state (`GitHubCodeHost.cs`). | One page with mixed states. | `ListApprovalsAsync_keeps_only_approved_reviews`: four results. |
| PC-16 | off-judges | V-8 | Drop the auto-off skip (the new step file). | Iteration 2, auto off. | `Thread_verdicts_step_skips_…_dry_run`, step (1): a request. |
| PC-16 | first-judges | V-8 | Drop the first-iteration skip. | Iteration 1, auto on. | Same method, step (2). |
| PC-16 | dry-judges | V-8 | Drop the dry-run skip. | `DryRun`, iteration 2, auto on. | Same method, step (3). |
| PC-17 | per-thread | V-8 | Call `ApplyAsync` once per external finding (the step file). | Two open bot threads. | `Thread_verdicts_step_judges_once_when_auto_is_on`: two requests. |
| PC-18 | off-judges | V-11 | At `:739`, pass `threadVerdicts: true` whatever the flag (`ReviewService.cs`). | Merge with the flag off and one bot thread. | `Merge_finish_does_not_judge_…_off`: a request after the mark. |
| PC-19 | reply-still-present | V-11 | At `:739`, pass `replyStillPresent: true` (`ReviewService.cs`). | Merge with the flag on and an open, published own finding whose anchor stays. | `Merge_finish_judges_…_on`, step (3): `Still present in`. |
| PC-20 | no-outdated-reply | V-10 | Skip outdated findings on the verdict pass (`ReviewThreadVerdicts.cs`). | An `Outdated` bot finding. | `Outdated_external_thread_…`, step (2). |
| PC-20 | resolve-outdated | V-10 | Resolve the outdated finding with its reply. | Same. | Same method, step (3). |
| PC-20 | ask-outdated | V-10 | Add outdated findings to the decision questions. | Same. | Same method, step (4): a request. |
| PC-20 | human-outdated | V-10 | Skip the audience gate on the outdated reply. | The `erin` outdated finding. | Same method, step (5). |
| PC-20 | repeat-outdated | V-10 | Drop the "no prior outdated reply" filter, and add the outdated event without the repeat check. | A second pass at the same head. | Same method, step (6). |
| PC-21 | sync-posts | G-21 | `FollowState` adds the outdated reply on an outdated external thread (`ReviewThreadSync.cs`). | `ReviewThreadSync.Apply` with `IsOutdated: true`. | `Outdated_external_thread_…`, step (1): an event. |

Filters: PC-1 to PC-13, PC-16, and PC-17 use `/*/*/ReviewThreadVerdictTests/<method>`. PC-14 and PC-15 use `/*/*/ReviewConversationRepliesTests/<method>`. PC-18 and PC-19 use `/*/*/ReviewEndToEndApiTests/<method>`. PC-20 and PC-21 use `/*/*/ReviewThreadRulesTests/Outdated_external_thread_is_replied_and_not_resolved_under_the_default`. Earlier names map as follows: plan PC-1 → PC-1 no-line, PC-2 → PC-2 human-still-open, PC-3 → PC-5 no-unclear-reply, PC-4 → PC-8 drop-key-lines, PC-5 → PC-9 equal-counts, PC-6 → PC-13, PC-7 → PC-18, PC-8 → PC-14 drop-empty, PC-9 → PC-20 no-outdated-reply.

Batching: by file, as `git-common` allows. `ReviewThreadVerdicts.cs` has 25 variants, run one at a time. The step file has 4, `GitHubCodeHost.cs` 5, `ReviewService.cs` 2, `ReviewFinishCheck.cs` 2, the validator 2, and `ReviewThreadSync.cs` 1. Each of those can ride in a round with one `ReviewThreadVerdicts.cs` variant, because they are different files and different methods. Never batch two variants in one file, or two variants whose oracle is the same method. For example, PC-20 and PC-21 are in different files but share a method, so they run in different rounds. The longest file sets the count: 25 rounds.

### Out of scope

- Whether a resolve posts when the audience forbids the reply. Only audience `all` is pinned with a resolve (CP-3). D-1 governs replies and D-3/D-4 govern resolves, and their interaction under `bots` for a person is not decided by the plan. Code keeps today's `reply: resolve || …` shape unless Review asks otherwise.
- Resolving an outdated thread when `ResolveOthersThreads` or the approval flag is on. D-6 says "only under D-3 and D-4", but an outdated thread has no model answer. Only the defaults (no resolve) are pinned.
- The merge-path dry-run conjunct (unreachable; see Guard inventory), wrapper forwarding (fails closed), and D-9 overlay shape.
- Per-repo overrides, repo `workflow.yaml` rewrites, `ParseSubmittedReview`, `FinishModelCheck` and `FinishComment`, replies from `FollowState`, first-iteration judging, and one decision per thread. These are unchanged from the plan.

### Existing tests affected

CARD-1782: `scripts/antiphon impacted-classes --path <the S1–S4 production files>` prints `kinds=` empty. No migration, public DTO, route, operation label, remote-script function, or statement budget is touched. The derived index names about 70 Review classes, with `ICodeHost.cs` owed/capped at 37 and `ReviewPolicySettings.cs` at 32. Under the land-quicker rule those are the rc qualification's job, not Code's. The interface method has a default body, so implementers compile unchanged.

The plan's "No test currently pins that edge string" is true of the edge string. It missed the executed-order pins and the example equality.

| Existing test | Change | Row |
|---|---|---|
| `ReviewEndToEndApiTests.Reconcile_judges_other_reviewers_threads_and_resolves_an_addressed_one` | Audience `all`, plus recipient assertions (S2) | CP-3, CP-10 |
| `ReviewEndToEndApiTests.Reconciling_twice_at_the_same_head_replies_once_per_thread` | Audience `all` (S2) | CP-3, CP-10 |
| `ReviewEndToEndApiTests.A_pr_with_findings_is_fixed_human_approved_kept_up_to_date_and_merged`, `A_low_risk_clean_pr_is_bot_approved_and_merged_on_the_code_host_while_the_merge_gate_waits`, `A_release_image_bump_skips_the_model_review_and_is_bot_approved`, `A_simple_change_still_needs_a_person_when_an_approval_rule_fires` | Insert `("thread-verdicts", "Skipped", null)`; `Take(8)`→`Take(9)`, `Take(7)`→`Take(8)` (S3) | CP-8, CP-11 |
| `ReviewWorkflowValidatorTests.C2110_worked_example_validates_with_and_without_the_prompt_node` | None. The example yaml changes in S3 with `pr-review.yaml`. | CP-9 |
| `ReviewConversationRepliesTests.ParseSubmittedReview_…` and the other R-4 methods | None | CP-4, CP-6 |

If any other test goes red, Code reports it as an unlisted run and confirms it at the base commit before treating it as this card's red.

### Checkpoints

One isolated build and one exact filter per row. CP-3, CP-5, CP-8, and CP-9 reuse their slice's build, with the same `After`. So do CP-7, CP-10, and CP-11. `Min` is the TUnit executed count. None of these methods has `[Arguments]`, and failed tests count as executed. Pipes in a filter are escaped. Rows keep their earlier ids so that the ledger entries stay valid. CP-8 to CP-11 are appended.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2154-s1/` | s1-red | `/*/*/ReviewThreadVerdictTests/*` | V-1, V-2, V-3, V-4, V-5, R-1 | 8 executed; 6 failed (the citation, no-line, unclear, human, bot-citation, and summary methods); the two R-1 methods passed | 8 | 14 | false |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2154-s2/` | s2-green | `/*/*/ReviewThreadVerdictTests/*` | V-1, V-2, V-3, V-4, V-5, V-12, R-1 | 10 executed, 0 failed | 10 | 14 | false |
| CP-3 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2154-s2-rw-cp-3/` | s2-reconcile | `/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/(Reconcile_judges_other_reviewers_threads_and_resolves_an_addressed_one*)|(Reconciling_twice_at_the_same_head_replies_once_per_thread*)` | R-2, R-5, V-15 | 2 executed, 0 failed | 2 | 5 | true |
| CP-4 | S3 | `tests/Antiphon.Tests -> bin-c2154-s3/` | s3-red | `/*/Antiphon.Tests.Review/(ReviewThreadVerdictTests*)\|(ReviewConversationRepliesTests*)\|(ReviewThreadRulesTests*)/*` | V-6, V-7, V-8, V-9, V-10, V-13, V-14, R-1, R-3, R-4 | 41 executed; 5 failed (approval-after, auto-on step, ParseApproval, ListApprovalsAsync, outdated reply); every other name passed | 41 | 14 | false |
| CP-5 | S3 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2154-s3-rw-cp-5/` | s3-finish-red | `/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/(Merge_finish_does_not_judge_other_threads_when_auto_verdicts_are_off*)|(Merge_finish_judges_other_threads_when_auto_verdicts_are_on*)` | V-11 | 2 executed; the auto-on method failed; the auto-off method passed | 2 | 5 | true |
| CP-6 | S4 | `tests/Antiphon.Tests -> bin-c2154-s4/` | s4-green | `/*/Antiphon.Tests.Review/(ReviewThreadVerdictTests*)\|(ReviewConversationRepliesTests*)\|(ReviewThreadRulesTests*)/*` | V-1 to V-10, V-12, V-13, V-14, R-1, R-3, R-4 | 41 executed, 0 failed | 41 | 14 | false |
| CP-7 | S4 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2154-s4-rw-cp-7/` | s4-finish-green | `/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/(Merge_finish_does_not_judge_other_threads_when_auto_verdicts_are_off*)|(Merge_finish_judges_other_threads_when_auto_verdicts_are_on*)` | V-11, V-15 | 2 executed, 0 failed | 2 | 5 | true |
| CP-8 | S3 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2154-s3-rw-cp-8/` | s3-node-order | `/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/(A_pr_with_findings_is_fixed_human_approved_kept_up_to_date_and_merged*)|(A_low_risk_clean_pr_is_bot_approved_and_merged_on_the_code_host_while_the_merge_gate_waits*)|(A_release_image_bump_skips_the_model_review_and_is_bot_approved*)|(A_simple_change_still_needs_a_person_when_an_approval_rule_fires*)` | R-6 | 4 executed, 0 failed | 4 | 5 | true |
| CP-9 | S3 | `CP-4` | s3-example | `/*/Antiphon.Tests.Review/ReviewWorkflowValidatorTests/C2110_worked_example_validates_with_and_without_the_prompt_node` | R-7 | 1 executed, 0 failed | 1 | 1 | false |
| CP-10 | S4 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2154-s4-rw-cp-10/` | s4-reconcile | `/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/(Reconcile_judges_other_reviewers_threads_and_resolves_an_addressed_one*)|(Reconciling_twice_at_the_same_head_replies_once_per_thread*)` | R-2, R-5, V-15 | 2 executed, 0 failed | 2 | 5 | true |
| CP-11 | S4 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2154-s4-rw-cp-11/` | s4-node-order | `/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/(A_pr_with_findings_is_fixed_human_approved_kept_up_to_date_and_merged*)|(A_low_risk_clean_pr_is_bot_approved_and_merged_on_the_code_host_while_the_merge_gate_waits*)|(A_release_image_bump_skips_the_model_review_and_is_bot_approved*)|(A_simple_change_still_needs_a_person_when_an_approval_rule_fires*)` | R-6 | 4 executed, 0 failed | 4 | 5 | true |

Floors: CP-1 is the 8 S1 methods. CP-2 is 8 + 2 S2 guards = 10. CP-4 and CP-6 are 16 (`ReviewThreadVerdictTests`: 10 + 6 S3) + 14 (`ReviewConversationRepliesTests`: 12 measured + 2) + 11 (`ReviewThreadRulesTests`: 10 measured + 1) = 41. The 12 and 10 were measured: 22 executed, 0 failed, on 2026-12-13 at `a01cb5ae71`. The e2e rows are exact method counts. Each of those names was checked to be the only method in `ReviewEndToEndApiTests` with that prefix (`Reconcile_judges…`, `Reconciling_twice…`, and the four node-order names, measured 4/4 green). `Merge_finish` has no current match. `C2110_worked_example…` is unique among the `C2110_*` methods. `ReviewThreadVerdictTests`, `ReviewConversationRepliesTests`, and `ReviewThreadRulesTests` are each the only class with that prefix.

Ledger (`tests/checkpoint-retired-selections.json`), unchanged and consistent. CP-1 and CP-2 have operand `ReviewThreadVerdictTests`. CP-4 and CP-6 have operand `ReviewThreadVerdictTests*`. The S1 commit that adds the class deletes all four entries and the matching clause of the `note`. No other operand is retired. `ReviewConversationRepliesTests`, `ReviewThreadRulesTests`, `ReviewEndToEndApiTests`, and `ReviewWorkflowValidatorTests` resolve today.

Code runs, per slice:

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-13-card-2154-review-thread-verdicts-plan.md --after S<n> --expected-source-sha <slice sha>`

Then `wait` until the exit is not 75. The tool takes the build slot. A direct build stays on native `bin/` and `obj/` and does not pass `OutputPath`. No `--runner` and no `--platform`.

### Cost

Measured on this worktree on 2026-12-13, on server2 Linux, slot wait 0 s on every run:

- Cold native `Antiphon.Tests` build: 495 s held (559 s wall), load 5.2. The census cold p90 is 784 s (`docs/investigations/2026-11-30-dev-loop-speed.md`, n=105).
- Incremental rebuild after touching `ReviewThreadVerdicts.cs` (mtime only): 246 s held, load 28. That is one mutant build.
- `ReviewConversationRepliesTests` and `ReviewThreadRulesTests`: 22 executed in 8.4 s (12 s wall).
- `Reconcile_judges…` together with `A_merge_after_an_unreviewed_push_checks_open_findings_against_the_final_head`: 2 executed in 63 s (70 s wall). Bodies were 2.3 s and 7.8 s. About 50 s is factory start.
- The four node-order methods: 4 executed in 42.8 s (46 s wall). Bodies were 9.2, 1.2, 0.6, and 0.3 s.
- CARD-2225's single-method e2e no-build samples were 75 s and 142 s.

`EstimatedMinutes`: the four building rows are 14, which covers the 784 s cold p90 plus the unit body. Twice the measured cold wall (18.6 minutes) would put `3 × EstimatedMinutes` past the 45-minute advisory. The 14 follows CARD-2436 and the Unit-lane rule. The e2e rows are 5, which is twice the worst single-method sample (142 s → 4.7 minutes), and that also covers twice the 70 s measured pair. CP-9 is 1: one unit method, about 12 s of host start. The derived row ceiling is `max(15, 3 × EstimatedMinutes)` = 42 or 15 minutes. No per-test `[Timeout]`.

Ordinary V/R floor (Code) is 87 minutes: 14 + 14 + 5 + 14 + 5 + 14 + 5 + 5 + 1 + 5 + 5, split over four slice invocations. S1: CP-1 = 14, derived total `max(30, 2×14+10)` = 38. S2: CP-2 + CP-3 = 19, derived 48. S3: CP-4 + CP-5 + CP-8 + CP-9 = 25, derived 60. S4: CP-6 + CP-7 + CP-10 + CP-11 = 29, derived 68. No slice group's estimate exceeds 30 minutes. The expected measured walls are about 10 minutes per slice (one cold build plus 12 s to 2.5 minutes of rows). A single invocation of the whole table would derive 184 minutes. Code does not do that.

PC floor (Mutation, after land): 41 variants, 82 phases (one red and one green each), all on `Antiphon.Tests`. A unit phase is about 5 minutes: the 246 s incremental build plus about 12 s of run, rounded up. An e2e phase is about 6 minutes (246 s + 70 s). The first phase is the 14-minute cold build.

- Serial: 14 + 77 × 5 + 4 × 6 = 423 minutes.
- Batched by file (see Positive controls): 25 rounds, each one mutant build plus one restore build. Two rounds carry an e2e variant. That is 9 (the cold-build extra) + 23 × 10 + 2 × 12 = 263 minutes. That saves 160 minutes.

Each phase's ceiling is 2 × that estimate (10 or 12 minutes), until the first PC receipt replaces the single incremental sample. One lease per build (CARD-1627).

Total: Code 87 + Mutation 263 (batched) = 350 minutes, before slot wait. The serial total is 510 minutes.

R10. New unit tests start zero child processes. They use in-memory findings, a dictionary `readAtHead`, the in-process `ScriptedDecisions` chain, a recording HTTP handler (`ListApprovalsAsync`), and a `ServiceCollection` walk with a store fake. They use no database and no shared Postgres. The e2e rows use the existing `ReviewEndToEndApiTests` factory: one host and one testcontainer schema per class process, about 50 s of start, shared by the methods in a row. The factory refuses the production runner. New e2e methods add no process start beyond that factory. The mutation cost is the `Antiphon.Server` incremental compile (`server/Application/Review/**` builds only inside `Antiphon.Server`), not test setup. No seam or budget gap returns to Plan.

## Performance budget

Superseded by `### Cost` above (measured 2026-12-13). Phases are kept separate from slot wait: build (fresh rows only), discovery, test body, and teardown. A single row, a slice group, or a run over 30 minutes is a Debug task with the TRX.

## Mutation pack

Superseded by `### Guard inventory` and `### Positive controls` above: 21 PCs and 41 variants. The earlier PC-1 to PC-9 map is listed under Positive controls. Mutation runs after land as SourceLanding, method-scoped, and is not a checkpoint row. A build or fixture error is not a red.

## Docs

Edited when the behavior they describe lands:

- S2: `docs/features/012-review-engine/getting-started.md` settings row at line 1847.
- S3 (moved from S4 by TestDesign): `docs/features/012-review-engine/examples/pr-review-with-overview.yaml`, in the same commit as `pr-review.yaml`, so that R-7 stays green.
- S4: `docs/features/012-review-engine/api.md` reconcile row near line 447, and `docs/antiphon-api.md` reconcile row near line 1619. Say the bots default, the citation rule, the approval flag defaulting off, the auto flag defaulting off, and the outdated reply being verdict-pass only.
