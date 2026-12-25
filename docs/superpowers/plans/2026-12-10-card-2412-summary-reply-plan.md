# CARD-2412 · Record PR comments that name a summary-only finding

GitHub [#229](https://github.com/michal-ciechan/Antiphon/issues/229) and CARD-2412 are the same bug. Inspected fetched `origin/master` at `9c870a16acf9dbb41c32d95253d597012ca2b03f`. The bug is still present. This plan does not add a session that waits for input.

## Ground truth

| What the card assumes | What `9c870a16` does |
|---|---|
| An author's answer is recorded only when it is a reply in that finding's review thread. | `ReviewThreadSync.Apply` (`server/Application/Review/ReviewThreadSync.cs:62-119`) records a reply only when the thread's first comment id is a finding's `ExternalCommentId`. A summary-only finding has no thread and no `ExternalCommentId`, so it is never selected. |
| Top-level PR comments are read only for `/antiphon` commands. | `ReviewPoller.HandleCommentsAsync` (`server/Application/Review/ReviewPoller.cs:398-437`) lists conversation comments and continues unless `ReviewCommand.Parse` (`ReviewPoller.cs:942-964`) returns a command. No other method under `server/Application/Review` calls `ListConversationCommentsAsync`. |
| The fix check's "Thread replies" come from the finding's events. | `ReviewFixVerifier.Evidence` (`server/Application/Review/ReviewFixVerifier.cs:493-497`) copies the last five non-bot events that have text. It does not read the code host. A recorded reply event is already the fix-check input. |
| A dispute is a reply whose action is Dispute. | The same `Apply` loop (`ReviewThreadSync.cs:94-97`) sets `WillFix` on `Fixed` while the finding is `Open`, and `Disputed` on `Dispute` while it is `Open` or `WillFix`. Gates and fix-verify already treat `Disputed` as still open. |
| A PR with only summary-only findings has no threads. | `ReviewService.SyncThreadsAsync` (`server/Application/Review/ReviewService.cs:1967-1968`) returns before it loads findings when `threads.Count == 0`. A thread-list failure (`:1962-1964`) returns even earlier. |
| Review bodies are a separate GitHub resource from issue comments. | `ICodeHost` can post a review and can list threads. It has no method that returns submitted review bodies. |
| The next fix check runs after a refresh or a poller sync. | `RefreshAsync` calls `SyncThreadsAsync` (`ReviewService.cs:693`) before it queues the next iteration (`:834-858`). The poller calls `SyncRunThreadsAsync` (`ReviewPoller.cs:365`). `ReviewFixVerifySteps.FixVerifyAsync` then loads stored events. It does not sync. |

Existing tests affected under the CARD-1782 categories (migrations, public DTOs and routes, operation labels, remote script functions, statement budgets): none.

`ReviewSummaryDetailsTests` pins the summary body with `ShouldEndWith` on the last finding line (`tests/Antiphon.Tests/Review/ReviewSummaryDetailsTests.cs:52` and `:56`). The hint in this plan is inserted before `Listed here only:`, so those endings stay valid. The checkpoint still runs that class because the renderer is the body those tests pin.

## Decisions

| ID | Decision and reason | Rejected |
|---|---|---|
| D-1 | Ingest in `ReviewService.SyncThreadsAsync`, beside thread sync. Refresh and the poller already call it before the next fix check, and it saves with the run. | Reading answers inside `HandleCommentsAsync`. That path skips every non-command, and a reconcile or refresh would still miss them. |
| D-2 | Add `ICodeHost.ListSubmittedReviewsAsync`, defaulting to an empty list, implemented on `GitHubCodeHost` as `GET pulls/{n}/reviews`. Forward it on `ReviewAuditedCodeHost` and `ReviewDryRunCodeHost`. A default on those wrappers would hide the inner host. | Parsing review bodies out of `FindWriteAsync`. That walk exists to find our own writes, and it stops at the first match. |
| D-3 | Bind a statement with no model when it names exactly the findings it should: every whole-token finding key (`F8` does not match `F80`; longer keys win), else exactly one title of at least 16 characters, else exactly one `path:line` equal to a finding's repo-relative path and `LineStart`. Several keys in one statement produce one event per key. Zero names produce nothing. A title or `path:line` that matches two or more findings, and no key, is the only ambiguous case. | A model call for every comment. The seen answers name the finding; a paraphrase that names nothing is out of the card. Key-only would miss a comment that quotes the title or `path:line` and not `F8`. |
| D-4 | One batched decision call maps only the ambiguous statements. Question names are `map_1`, `map_2`, … Choices are those statements' candidate keys plus `none`. The chain is the existing `ReviewReplyIntentSettings.Chain`. At most 10 statements per request. A refusal, a missing answer, or a chain failure records nothing for that statement. | Folding mapping into reply-intent classification. That would fork the reply-intent prompt. Guessing the first candidate when the model is off would attach the answer to the wrong finding. |
| D-5 | After binding, classify each bound statement with `ReviewReplyIntents.ClassifyAsync`, `Stamp`, and `Signal`, using a synthetic `CodeHostThreadComment` whose id is `pr-comment:{hostId}:{findingKey}` or `pr-review:{hostId}:{findingKey}`. Copy the two status assignments from `ReviewThreadSync.cs:94-97`. Do not edit `ReviewThreadSync` or `ReviewFixVerifier`. | A shared recorder extracted from `ReviewThreadSync`. The parallel finding, gate, and fix-check cards need that file left alone, and the two assignments are the whole status effect. |
| D-6 | Accept a comment or review when its author is the PR author (`GetPullRequestAsync`) or `author_association` is `OWNER`, `MEMBER`, or `COLLABORATOR`, and the author is not the posting identity (`ReviewThreadSync.IsPostingIdentity`). If the pull-request read fails, keep the association rule and do not treat `NONE` or `CONTRIBUTOR` as the author. Skip a statement whose timestamp is before that finding's `CreatedAt`. The first recorded body wins; a later edit of the same host id is not reclassified. | A cursor at the current round's start. A gap that spans the round boundary would drop the answer the next fix check needs. Accepting every commenter would record drive-by comments. Reclassifying edits can flap `WillFix` and `Disputed`. |
| D-7 | When `threads` is empty, or the thread list throws, still ingest comments and review bodies after a successful posting-login read. A posting-login failure returns without recording, as today: an unknown bot must not be stored as a person. A comment-list or review-list failure leaves the findings unchanged and does not discard thread events already added. | Returning at `ReviewService.cs:1967` before ingest. That is the summary-only PR. |
| D-8 | Tell the author in the publish summary, not in the gate comment. When the summary-only group is non-empty, `ReviewSummaryRenderer.Findings` inserts one line immediately before `Listed here only:`: `Answer a finding with no inline thread in a PR comment as \`F8: <answer>\`.` If the group has one finding, use that finding's key instead of the literal `F8`. | `ReviewGateSummary.DefaultBody`. That file is the gate surface the parallel cards are planning, and the hint would sit apart from the finding text. A custom template that does not render the findings slot does not get the line. |

No new policy setting. No schema change. No project-reference change. The new type stays in `server/Application/Review` beside `ReviewThreadSync`.

## Behaviour change

A later PR conversation comment, or a submitted review body (`COMMENTED`, `CHANGES_REQUESTED`, or `APPROVED`; empty and `PENDING` skipped), from the PR author or a trusted reviewer, is split into statements on blank lines and on a line that starts with `F<digits>:`. Each statement that names one of the run's non-external findings becomes one reply event on that finding.

The event text is the statement plus a marker `(pr comment {hostId} {findingKey})` or `(pr review {hostId} {findingKey})`. The marker is not the thread marker `(code host comment …)`, so thread-comment backfill does not treat it as a thread reply. `ImportedCommentId` stores the synthetic id. A second sync that sees the same marker records nothing.

Classification matches a thread reply. A short sentence such as `F8: fixed in abc1234` takes the regex fast path: action `Fixed`, finding `Open` becomes `WillFix`, and a `reply-intent` learn signal is stored. `F8: by design` becomes action `Dispute` and status `Disputed`. The seen F8 prose, which does not say fixed or by design, stays action `Reply` and status `Open` when the model is off, and is asked through the existing reply-intent batch when the model is on.

`ReviewFixVerifier.Evidence` then copies that event into the block it labels `Thread replies:`. Dispute handling is the status assignment above. Neither consumer gets a new parameter.

The publish summary, when it lists at least one summary-only finding, gains the one answer line from D-8. `getting-started.md`'s `SummaryOnlyDetails` cell gains one sentence after "With `ProxyAnchor` on, most such findings become threads instead."

## Slices

### S1 — red witness

Add `tests/Antiphon.Tests/Review/ReviewConversationRepliesTests.cs` and compiling stubs: `ApplyAsync` records nothing, `AnswerHint` returns null, and `ParseSubmittedReview` returns null. Commit that and run the class once. Every test that expects a recorded event, the hint line, or a parsed review fails, including `Bot_command_stranger_and_older_comment_record_nothing` because the `F8:` statement after `/antiphon recheck` must be recorded. Do not land this commit by itself.

The witness is `Pr_comment_that_names_a_summary_only_finding_is_recorded`. It builds an `F8` finding with no `ExternalCommentId`, title `unrelated package bump on a reference that is still declared twice`, path `src/App.csproj`, line 12, and this comment from `author` / `OWNER` after the finding's `CreatedAt`:

`F8: the dependency this PR adds needs the new version, and the duplicate entries are gone.`

The same run has a second finding, key `F80`, with a different title. Reply intent is disabled. On the S1 stub `ApplyAsync` records nothing, so the executed test fails at:

```csharp
events.Count.ShouldBe(1);
```

The actual value is 0. A compile error after the stubs exist, a throw before that line, or zero executed tests is not this witness.

After S2 the same test also asserts the single event's `FindingId` is the F8 finding (not F80), `ActorLogin` is `author`, `Text` contains `the dependency this PR adds needs the new version` and `(pr comment `, `Text` does not contain `code host comment`, `Action` is `ReviewFindingAction.Reply`, and `finding.Status` stays `Open`.

The red run is an unlisted `scripts/antiphon build-slot` of that one method, native `bin/` and `obj/`, with no `-o`, `--output`, or `OutputPath`. Report it with the reason "red witness before the fix". The closed checkpoint rows below are the green runs.

### S2 — ingest

| File | Method | Change |
|---|---|---|
| `server/Application/Review/ReviewConversationReplies.cs` | `Statements`, `Bind`, `MapAsync`, `ApplyAsync`, `AnswerHint` | New. Pure bind and apply as D-3 through D-6 and D-8. |
| `server/Application/Review/ReviewService.cs` | `SyncThreadsAsync` only | Call `ApplyAsync` under D-7. No other method in this file. |
| `server/Application/Interfaces/ICodeHost.cs` | `ListSubmittedReviewsAsync` | New default, returns an empty list. New record `CodeHostSubmittedReview` next to `CodeHostConversationComment`. |
| `server/Infrastructure/Review/GitHubCodeHost.cs` | `ListSubmittedReviewsAsync`, `ParseSubmittedReview` | Page `GET pulls/{n}/reviews`. Public static parser, same shape as `ParseConversationComment`. |
| `server/Application/Review/ReviewAuditedCodeHost.cs` | `ListSubmittedReviewsAsync` | Forward to the inner host. |
| `server/Application/Review/ReviewDryRunCodeHost.cs` | `ListSubmittedReviewsAsync` | Forward to the inner host. |
| `server/Application/Review/Execution/ReviewSummaryRenderer.cs` | `Findings` | Insert `AnswerHint` immediately before the `Listed here only:` label when that group is non-empty. |
| `docs/features/012-review-engine/getting-started.md` | `SummaryOnlyDetails` cell | One sentence, as in Behaviour change. |
| `tests/Antiphon.Tests/Review/ReviewConversationRepliesTests.cs` | the roster below | Replace the stub expectations with the green assertions. |
| `tests/Antiphon.Tests/Review/ReviewConversationReplySyncTests.cs` | the two methods in the sync roster | Call `SyncThreadsAsync` on an inserted `AwaitingFixes` run. |
| `tests/Antiphon.Tests/Review/ReviewEndToEndFakes.cs` | `ScriptedCodeHost` hooks | Optional failure hooks. Unset, they keep today's answer. |

Do not edit `ReviewThreadSync.cs`, `ReviewFixVerifier.cs`, `ReviewPoller.cs`, `ReviewGateSummary.cs`, `ReviewLayer*`, `ReviewIdentity*`, `CliProfile*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*`, `PhoneHome*`, or `HostStats*`.

`LocalGitCodeHost` and the test fakes keep the interface default. `ScriptedCodeHost` grows optional failure hooks for the thread list, the posting login, the pull request, the comment list, and the review list. An unset hook keeps today's answer.

Roster in `ReviewConversationRepliesTests`, each one `[Test]`, no `[Arguments]`:

| Method | Asserts |
|---|---|
| `Pr_comment_that_names_a_summary_only_finding_is_recorded` | The red witness above. |
| `Fixed_sentence_in_a_pr_comment_is_will_fix_on_the_fast_path` | `F8: fixed in abc1234`, model enabled but not called, action `Fixed`, status `WillFix`, one learn signal, classifier `regex`. |
| `By_design_in_a_pr_comment_disputes_the_finding` | `F8: by design` sets action `Dispute` and status `Disputed`. |
| `Submitted_review_body_that_names_the_finding_is_recorded` | A submitted review body `F2: added exhaustive producer/consumer parity coverage (fixed in abc1234)` records one `Fixed` event. A `PENDING` review and an empty body record nothing. |
| `Unique_title_binds_without_a_decision_call` | The comment quotes the title and not the key. No decision request. One event. |
| `Unique_file_and_line_binds_without_a_decision_call` | The comment quotes `src/App.csproj:12` and not the key. No decision request. One event. |
| `Ambiguous_title_is_one_decision_call_and_none_records_nothing` | Two findings share a match by title. One `map_1` question whose choices are the two keys and `none`. The answer `none` records nothing. A second call that answers `F8` records one event on F8. |
| `Bot_command_stranger_and_older_comment_record_nothing` | The posting login, including the `[bot]` form, records nothing. Association `NONE` who is not the known PR author records nothing. A comment timestamp before `CreatedAt` records nothing. A trusted comment whose body names no key, no title of at least 16 characters, and no `path:line` records nothing. A `/antiphon recheck` line followed by `F8: fixed in abc1234` records only that F8 statement. |
| `One_comment_that_names_two_findings_records_both` | One comment with `F2:` and `F8:` records two events. |
| `A_second_apply_does_not_record_the_same_statement_again` | The same comment applied twice leaves one event. |
| `Summary_list_tells_the_author_to_answer_with_the_finding_key` | A summary-only render contains the hint line before `Listed here only:` and uses the finding key when it is the only one. An inline-only render does not contain the hint. |
| `ParseSubmittedReview_keeps_a_submitted_body_and_skips_pending_and_empty` | `GitHubCodeHost.ParseSubmittedReview` on a JSON object. |

The summary test builds the walk the way `ReviewSummaryDetailsTests.Walk` does and calls `ReviewSummaryRenderer.Render`. No database and no code host.

`ReviewConversationReplySyncTests` is the call-site class. It is Integration, not Slow, and it is not part of the 12 unit methods. Two `[Test]` methods, no `[Arguments]`:

| Method | Asserts |
|---|---|
| `Empty_thread_list_still_records_the_named_comment` | `SyncThreadsAsync` on an `AwaitingFixes` run whose thread list is empty records the F8 comment. The same method then repeats with `ListReviewThreadsAsync` throwing `CodeHostException` and records it again. A call where `GetPostingLoginAsync` throws leaves no new event. A call where `GetPullRequestAsync` throws records an `OWNER` comment and leaves a `NONE` comment and a `CONTRIBUTOR` comment unrecorded. |
| `Review_list_failure_keeps_the_thread_reply` | Thread sync has already added one reply. `ListSubmittedReviewsAsync` throwing `CodeHostException` leaves that reply in place and adds no review event. A comment-list throw does the same for a comment event. |

Commit this class before editing `SyncThreadsAsync`. Run `Empty_thread_list_still_records_the_named_comment` once, unlisted, and expect it red at `events.Count.ShouldBe(1)` with actual 0. Reason: "D-7 still returns when the thread list is empty". The failure method is green on today's code because today's method never lists reviews; its red is PC-23 after the call exists.

## Performance budget

The new class matches `ReviewReplyIntentsTests`: one in-memory finding list, a fake decision delegate, no database, no code host, no clock wait, and no process start. There is no measured p95 for this class. The 12-minute row estimate is provisional (test-performance standard R5). It covers one `tests/Antiphon.Tests` compile plus the class. The case phase budget is 30 seconds. A case phase over 30 seconds is a defect, not a reason to raise the estimate. Do not add a `[Timeout]`.

No fixture is shared or started for `ReviewConversationRepliesTests`. Each of those tests builds its own findings. The fake model is a local delegate. Phases that do not exist for that class (container, migration, HTTP, CLI) stay absent, not zero. The checkpoint TRX and the row's phase lines are the recording. Slot wait is unknown until the row runs and is reported separately from the case phase. The sync class uses one shared web-factory fixture per run.

The production reads this adds are one `GetPullRequestAsync`, the existing conversation-comment listing, and one paged review listing, all on the sync that already lists threads. The unit tests do not call them. `ParseSubmittedReview` is given a JSON string.

Category is server. No new project. The row is under 30 minutes, so it does not need a Debug task. The green CP-1 receipt replaces this provisional estimate. If that receipt's case-phase p95 is over 15 seconds, file a follow-up rather than widening the row. CP-2 is the factory row in the verification cost. Its 12 minutes are provisional in the same way. Its case phase has the same 30-second defect line. Host startup is fixture time, not case time.

## Verification design

This section is the closed verification. It does not reopen D-1 through D-8.

### Inspection

| Bodies and fixture read | Boundary |
|---|---|
| `ReviewService.SyncThreadsAsync` (`ReviewService.cs` 1947-1988) | A thread-list failure returns at the catch. An empty thread list returns at `threads.Count == 0` before the posting-login read and before findings load. V-6, R-4, PC-19, PC-20, PC-21, PC-22, PC-23 reach this method. |
| `ReviewThreadSync.Apply` (62-119), `IsPostingIdentity` (219), `Marker` (196) | Status assignments at 94-97 are copied by D-5. The new marker is `(pr comment …)` or `(pr review …)`, not `(code host comment …)`. This file is not edited. |
| `ReviewSummaryRenderer.Findings` (255-261) | The summary-only label is `Listed here only:`. V-7 and PC-18 insert the hint on the line before it. |
| `ReviewSummaryDetailsTests` | Seven `[Test]` methods, `[Category("Unit")]`. Two of them pin the summary with `ShouldEndWith` on the last finding line (`:52`, `:56`). R-3. |
| `ReviewReplyIntentsTests` | Nearest unit fixture: in-memory findings, a fake decision delegate, no database, no code host. The new unit class matches it. |
| `ReviewEndToEndApiTests.ThreadSync` and `ScriptedCodeHost` | Nearest caller of thread sync. It waits out the workflow. The sync class does not use it. It uses a per-class `AntiphonWebAppFactory` of the same kind as `ReviewRunIntakeApiTests.Factory`, inserts an `AwaitingFixes` run, calls `SyncThreadsAsync`, saves, and re-reads. |
| `GitHubCodeHost.ParseConversationComment` (1094-1107) | Shape for `ParseSubmittedReview`. V-3's parser case. |
| `ICodeHost` | No submitted-review listing today. `ListConversationCommentsAsync` is the conversation read. `ReviewPoller.HandleCommentsAsync` stays command-only (D-1) and is excluded. |

### Delivery inventory

No new queue, bus, or session input. The producer is `ReviewConversationReplies.ApplyAsync`, called from `SyncThreadsAsync` after a successful posting-login read. The destination is a `ReviewFindingEvent` on that finding, saved by the existing caller (`RefreshAsync`, reconcile, or the poller). Recovery is the marker: a second sync of the same host id adds nothing. A comment-list or review-list failure leaves thread events already added on the context and adds no comment or review event.

The unit class's substitute recipient is the event list passed to the same `addEvent` callback `ReviewThreadSync` uses. The sync class's recipient is the row re-read after `SaveChanges` on that context. `ReviewFixVerifier.Evidence` already copies the last five non-bot event texts and is not executed here; a stored event is the fix-check input. There is no UserPrompt transcript. Busy, already-eligible, and enqueue-failure queue cases do not apply. The list-failure case is the crash stand-in, and PC-23 is its control.

### Proves it works now

| ID | Recipe, variant, reachability | Oracle and classification |
|---|---|---|
| V-1 | `Pr_comment_that_names_a_summary_only_finding_is_recorded`. The S1 witness: F8 with no `ExternalCommentId`, plus F80, and the OWNER comment after `CreatedAt`. Calls `ApplyAsync` with reply intent off. | `events.Count.ShouldBe(1)`. The event's finding is F8, the actor is `author`, the action is `Reply`, the status stays `Open`, and the text contains the sentence and `(pr comment `. **Baseline red** at the count, actual 0. Unit. |
| V-2 | `Fixed_sentence_in_a_pr_comment_is_will_fix_on_the_fast_path` and `By_design_in_a_pr_comment_disputes_the_finding`. Model enabled. Bodies `F8: fixed in abc1234` and `F8: by design`. | Fixed: action `Fixed`, status `WillFix`, one `reply-intent` signal, classifier `regex`, model not called. Dispute: action `Dispute`, status `Disputed`. **Baseline red** at the status. Unit. |
| V-3 | `Submitted_review_body_that_names_the_finding_is_recorded` and `ParseSubmittedReview_keeps_a_submitted_body_and_skips_pending_and_empty`. Review body `F2: added exhaustive producer/consumer parity coverage (fixed in abc1234)` in state `COMMENTED`. Variants: `CHANGES_REQUESTED`, `APPROVED`, `PENDING`, empty body. | One `Fixed` event whose text contains `(pr review `. `PENDING` and an empty body add nothing. The parser keeps a submitted JSON body and returns null for pending and empty. **Baseline red** at the recorded event and at the parser returning null from the stub. Unit. |
| V-4 | `Unique_title_binds_without_a_decision_call` quotes the 16-character title and not the key. `Unique_file_and_line_binds_without_a_decision_call` quotes `src/App.csproj:12` and not the key. | One event. The decision delegate's request list is empty. **Baseline red** at the count. Unit. |
| V-5 | `Ambiguous_title_is_one_decision_call_and_none_records_nothing`. Two findings share a title of at least 16 characters. The comment has that title and no key. One call answers `none`; a later call answers `F8`. A `path:line` that matches two findings is the same `map_1` question (choices are the candidate keys plus `none`), so it is not a second test. | One request, question `map_1`. `none` leaves zero events. `F8` leaves one event on F8. **Baseline red** when `F8` should record. Unit. |
| V-6 | `Empty_thread_list_still_records_the_named_comment`. Real `SyncThreadsAsync` on an inserted `AwaitingFixes` run with a PR number, not dry, not queued. First arrangement: thread list empty. Second: `ListReviewThreadsAsync` throws `CodeHostException`. | Each arrangement saves one F8 reply event. **Baseline red** at `events.Count.ShouldBe(1)`, actual 0, before the `SyncThreadsAsync` edit. Integration. |
| V-7 | `Summary_list_tells_the_author_to_answer_with_the_finding_key`. Renders through `ReviewSummaryRenderer.Render` the way `ReviewSummaryDetailsTests.Walk` does. One summary-only finding, then several, then inline only. | The hint line is immediately before `Listed here only:`. Several findings use the literal `F8`. One finding uses that finding's key. An inline-only body has no hint line. **Baseline red** while `AnswerHint` returns null. Unit. |

### Guards the regression

| ID | Recipe and variant | Oracle and classification |
|---|---|---|
| R-1 | `Bot_command_stranger_and_older_comment_record_nothing`. Variants, each a separate comment on one apply: posting login `acme-reviewer[bot]`; `NONE` who is not the known PR author; timestamp before `CreatedAt`; OWNER body `thanks, looks good`; a `/antiphon recheck` line and then `F8: fixed in abc1234`. | The first four comments add no event. The command comment adds one event, the F8 statement, action `Fixed`. **Baseline red** at that F8 event, because the stub records nothing. Unit. |
| R-2 | `One_comment_that_names_two_findings_records_both` and `A_second_apply_does_not_record_the_same_statement_again`. One comment carries `F2:` and `F8:`. The witness comment is applied twice. `Submitted_review_body_that_names_the_finding_is_recorded` also holds the pending and empty variants. | Two events for two keys. The second apply leaves one event. Pending and empty add none. **Baseline red** at the two-key count. The second apply is green on the stub (zero, then zero) and its red is PC-15. Unit. |
| R-3 | The hint method's inline-only render, plus all seven `ReviewSummaryDetailsTests` methods. | The inline-only body has no hint. The existing summaries still end on the last finding line. **Baseline green** for the seven. The hint method is red until `AnswerHint` returns the line. Unit. |
| R-4 | `Review_list_failure_keeps_the_thread_reply`. An inline finding whose thread reply `ReviewThreadSync` already added. Arrangement one: `ListSubmittedReviewsAsync` throws. Arrangement two: `ListConversationCommentsAsync` throws. Both listings share one handler. | The method returns. After save, the thread reply is the only event. No `(pr review ` event and no `(pr comment ` event. **Baseline green** before the new listing exists. Red is PC-23. Integration. |
| R-5 | The empty-thread method's later arrangements. `GetPostingLoginAsync` throws. `GetPullRequestAsync` throws, then one `OWNER` comment and one `NONE` comment and one `CONTRIBUTOR` comment. | A login failure saves no new event. A failed pull-request read saves the `OWNER` comment only. **Baseline:** the login arrangement is green today because the empty return happens first. The OWNER-on-failed-read arrangement is red today (actual 0). Integration. |

### Guard inventory

| ID | Decision and guard | Control |
|---|---|---|
| G-1 | D-3. A whole-token finding key becomes one reply. | PC-1 |
| G-2 | D-3. `F8` does not bind `F80`. | PC-2 |
| G-3 | D-3. A statement that names nothing records nothing. | PC-3 |
| G-4 | D-4. An ambiguous title or `path:line` is one decision call, and `none` records nothing. | PC-4 |
| G-5 | D-5. `Fixed` sets `WillFix` while the finding is `Open`. | PC-5 |
| G-6 | D-5. `Dispute` sets `Disputed` while the finding is `Open` or `WillFix`. | PC-6 |
| G-7 | D-6. The posting identity, including the `[bot]` form, is not recorded. | PC-7 |
| G-8 | D-6. Association `NONE` who is not the known PR author is not recorded. | PC-8 |
| G-9 | D-6. A comment timestamp before the finding's `CreatedAt` is not recorded. | PC-9 |
| G-10 | D-6. A command line leaves the following `F8:` statement to be recorded. | PC-10 |
| G-11 | D-2. A submitted review body is a reply with the review marker. | PC-11 |
| G-12 | D-3. One title of at least 16 characters binds with no decision call. | PC-12 |
| G-13 | D-3. One `path:line` binds with no decision call. | PC-13 |
| G-14 | D-3. Two keys in one comment record two events. | PC-14 |
| G-15 | D-6. The same host id records one event. | PC-15 |
| G-16 | D-5. Action `Reply` leaves status `Open`. | PC-16 |
| G-17 | D-5. The stored marker is not a thread-reply marker. | PC-17 |
| G-18 | D-8. The publish summary carries the answer hint before `Listed here only:`. | PC-18 |
| G-19 | D-7. An empty thread list still ingests after a successful posting-login read. | PC-19 |
| G-20 | D-7. A thread-list exception still ingests after a successful posting-login read. | PC-20 |
| G-21 | D-7. A posting-login failure records nothing. | PC-21 |
| G-22 | D-6. A failed pull-request read keeps the association rule. | PC-22 |
| G-23 | D-7. A comment-list or review-list failure keeps thread events and adds none. | PC-23 |

guards=23, mapped=23, missing=0, duplicate PC maps=0.

### Positive controls

Code runs V/R. Mutation runs these after the green rows, one compiling defect at a time, on a bound pack. Each cycle is one `--treenode-filter`, then restore before the next. A zero-test run or a build error is not red. The bot method and the empty-thread method hold several controls; the named assertion is the one that fails, and the earlier arrangements in that method still pass under that defect.

| PC | Compiling defect | Exact method and red assertion |
|---|---|---|
| PC-1 | G-1. `Bind` ignores whole-token finding keys. | `Pr_comment_that_names_a_summary_only_finding_is_recorded`. `events.Count.ShouldBe(1)` actual 0. |
| PC-2 | G-2. A key binds the longer key when it is a prefix of that key, so `F8:` selects F80. | Same method. `events.Single().FindingId.ShouldBe(f8.Id)` actual F80's id. |
| PC-3 | G-3. A statement with no name binds the run's summary finding. | `Bot_command_stranger_and_older_comment_record_nothing`. The `thanks, looks good` comment has an event. |
| PC-4 | G-4. An ambiguous title or `path:line` binds the first candidate and skips the decision call. | `Ambiguous_title_is_one_decision_call_and_none_records_nothing`. `events.Count.ShouldBe(0)` when the model answers `none`, actual 1. |
| PC-5 | G-5. The `Fixed` assignment does not set `WillFix`. | `Fixed_sentence_in_a_pr_comment_is_will_fix_on_the_fast_path`. `finding.Status.ShouldBe(ReviewFindingStatus.WillFix)`. |
| PC-6 | G-6. The `Dispute` assignment does not set `Disputed`. | `By_design_in_a_pr_comment_disputes_the_finding`. `finding.Status.ShouldBe(ReviewFindingStatus.Disputed)`. |
| PC-7 | G-7. Skip `IsPostingIdentity`. | `Bot_command_stranger_and_older_comment_record_nothing`. The posting-login comment has an event. |
| PC-8 | G-8. Accept association `NONE`. | Same method. The `NONE` comment has an event. |
| PC-9 | G-9. Skip the `CreatedAt` check. | Same method. The older comment has an event. |
| PC-10 | G-10. Stop splitting at a command line. | Same method. The `F8:` statement after `/antiphon recheck` has no event. |
| PC-11 | G-11. Skip submitted review bodies. | `Submitted_review_body_that_names_the_finding_is_recorded`. The `COMMENTED` body adds no event. |
| PC-12 | G-12. Send a unique title to the model and record nothing unless it answers. | `Unique_title_binds_without_a_decision_call`. One event and an empty request list; actual is zero events or one request. |
| PC-13 | G-13. Do not compare `path:line`. | `Unique_file_and_line_binds_without_a_decision_call`. `events.Count.ShouldBe(1)` actual 0. |
| PC-14 | G-14. Record only the first key. | `One_comment_that_names_two_findings_records_both`. `events.Count.ShouldBe(2)` actual 1. |
| PC-15 | G-15. Ignore the host-id marker. | `A_second_apply_does_not_record_the_same_statement_again`. `events.Count.ShouldBe(1)` actual 2. |
| PC-16 | G-16. Set `WillFix` on every recorded reply. | `Pr_comment_that_names_a_summary_only_finding_is_recorded`. `finding.Status.ShouldBe(ReviewFindingStatus.Open)` actual `WillFix`. |
| PC-17 | G-17. Store `ReviewThreadSync.Marker`. | Same method. The text contains `(pr comment ` and does not contain `code host comment`. |
| PC-18 | G-18. `Findings` does not insert `AnswerHint`. | `Summary_list_tells_the_author_to_answer_with_the_finding_key`. The body contains `Answer a finding with no inline thread` before `Listed here only:`. |
| PC-19 | G-19. Restore `if (threads.Count == 0) return` before ingest. | `Empty_thread_list_still_records_the_named_comment`, first arrangement. `events.Count.ShouldBe(1)` actual 0. |
| PC-20 | G-20. Restore the thread-list catch that returns before ingest. | Same method, second arrangement. `events.Count.ShouldBe(1)` actual 0. |
| PC-21 | G-21. Continue ingest when `GetPostingLoginAsync` throws. | Same method, login arrangement. The finding has a new event; the assertion is that it has none. |
| PC-22 | G-22. When `GetPullRequestAsync` throws, accept every association. | Same method, pull-request arrangement. The `NONE` comment has an event. |
| PC-23 | G-23. Let the shared listing exception leave `SyncThreadsAsync` before save. A mutant that breaks only one of the two listings is not this control. | `Review_list_failure_keeps_the_thread_reply`. After save the thread reply is gone. |

| PC | Filter |
|---|---|
| PC-1, PC-2, PC-16, PC-17 | `/*/*/ReviewConversationRepliesTests/Pr_comment_that_names_a_summary_only_finding_is_recorded` |
| PC-3, PC-7, PC-8, PC-9, PC-10 | `/*/*/ReviewConversationRepliesTests/Bot_command_stranger_and_older_comment_record_nothing` |
| PC-4 | `/*/*/ReviewConversationRepliesTests/Ambiguous_title_is_one_decision_call_and_none_records_nothing` |
| PC-5 | `/*/*/ReviewConversationRepliesTests/Fixed_sentence_in_a_pr_comment_is_will_fix_on_the_fast_path` |
| PC-6 | `/*/*/ReviewConversationRepliesTests/By_design_in_a_pr_comment_disputes_the_finding` |
| PC-11 | `/*/*/ReviewConversationRepliesTests/Submitted_review_body_that_names_the_finding_is_recorded` |
| PC-12 | `/*/*/ReviewConversationRepliesTests/Unique_title_binds_without_a_decision_call` |
| PC-13 | `/*/*/ReviewConversationRepliesTests/Unique_file_and_line_binds_without_a_decision_call` |
| PC-14 | `/*/*/ReviewConversationRepliesTests/One_comment_that_names_two_findings_records_both` |
| PC-15 | `/*/*/ReviewConversationRepliesTests/A_second_apply_does_not_record_the_same_statement_again` |
| PC-18 | `/*/*/ReviewConversationRepliesTests/Summary_list_tells_the_author_to_answer_with_the_finding_key` |
| PC-19, PC-20, PC-21, PC-22 | `/*/*/ReviewConversationReplySyncTests/Empty_thread_list_still_records_the_named_comment` |
| PC-23 | `/*/*/ReviewConversationReplySyncTests/Review_list_failure_keeps_the_thread_reply` |

### Out of scope

- Queued, Running, dry-run, and null-PR returns inside `SyncThreadsAsync` stay as they are. The sync fixture is `AwaitingFixes` with a PR number. Review reads those four returns.
- `ReviewThreadSync.cs`, `ReviewFixVerifier.cs`, `ReviewPoller.cs`, and `ReviewGateSummary.cs` stay unedited. The fix check is not run. The stored event is its input.
- A paraphrase that names no key, title, or `path:line` stays unrecorded (D-3). That is the unnamed-comment case, not a model call.
- An ambiguous `path:line` is the same one `map_1` call as an ambiguous title. A second model test is not in the roster.
- The full review workflow, a client rebuild, a migration, and a session-runner restart. `getting-started.md`'s one sentence has no checkpoint row. Review reads it.

### Existing tests affected

None for the CARD-1782 categories: no migration, public DTO or route, operation label, remote script function, or statement budget. `ReviewSummaryDetailsTests` is in CP-1 and its methods are not edited. Command-only conversation comments in `ReviewPollingApiTests`, `ReviewSignInApiTests`, and `ReviewTriggerPolicyApiTests` name no finding, so the new ingest leaves them unrecorded. Those classes are outside the closed table.

### Checkpoints

One table. No red row: a checkpoint `Expect` cannot record an expected failure. The S1 witness and the empty-thread witness are unlisted `scripts/antiphon build-slot` runs on native `bin/` and `obj/`, with no `-o`, `--output`, or `OutputPath`. Each reports its reason. A build failure, a throw before the assertion, or zero tests is not red.

S1, after the stub commit, one method:

`scripts/antiphon build-slot --label c2412-red -- dotnet run --project tests/Antiphon.Tests -- --treenode-filter '/*/*/ReviewConversationRepliesTests/Pr_comment_that_names_a_summary_only_finding_is_recorded'`

Expect 1 executed, 1 failed, 0 skipped. The failure is `events.Count.ShouldBe(1)` with actual 0. Reason: `red witness before the fix`.

Before the `SyncThreadsAsync` edit, after `ReviewConversationReplySyncTests` compiles:

`scripts/antiphon build-slot --label c2412-red-sync -- dotnet run --project tests/Antiphon.Tests -- --treenode-filter '/*/*/ReviewConversationReplySyncTests/Empty_thread_list_still_records_the_named_comment'`

Expect 1 executed, 1 failed, 0 skipped, at the same assertion with actual 0. Reason: `D-7 still returns when the thread list is empty`. Exit 4 means that witness did not run.

`ReviewConversationRepliesTests` is `[Category("Unit")]`. `ReviewConversationReplySyncTests` is `[Category("Integration")]`, `[NotInParallel("c2412-reply-sync")]`, `[ParallelLimiter<ProcessSpawnLimit>]`, with a class factory shared for the class. Neither is Slow. No `[Timeout]`. No `[Arguments]`. `ReviewSummaryDetailsTests` stays Unit. CP-1's class filter does not match `ReviewConversationReplySyncTests`. `bin-c2412-replies/` has no `ref` and no `runtimes` substring. Platform is Any. Linux and Windows share both estimates. No `EstimatedMinutesWindows` column. No `totalTimeoutMinutes` line: the derived allowance is `max(30, 2*24+10)` = 58 minutes. Each row's derived timeout is `max(15, 3*12)` = 36 minutes.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Tests -> bin-c2412-replies/` | summary-replies | `/*/Antiphon.Tests.Review/(ReviewConversationRepliesTests*)\|(ReviewSummaryDetailsTests*)/*` | V-1, V-2, V-3, V-4, V-5, V-7, R-1, R-2, R-3 | all listed, 0 failed | 19 | 12 |
| CP-2 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2412-replies-rw-cp-2/` | summary-reply-sync | `/*/Antiphon.Tests.Review/ReviewConversationReplySyncTests/*` | V-6, R-4, R-5 | all listed, 0 failed | 2 | 12 |

CP-1 `Min` is the 12 new unit methods plus the 7 methods in `ReviewSummaryDetailsTests`. CP-2 `Min` is the two sync methods. CP-2 reuses `bin-c2412-replies/` and writes a fresh results directory. Head mode, `--expected-source-sha` the committed HEAD.

```sh
scripts/antiphon checkpoints row --name CP-1 --project tests/Antiphon.Tests --output-path bin-c2412-replies/ --filter '/*/Antiphon.Tests.Review/(ReviewConversationRepliesTests*)|(ReviewSummaryDetailsTests*)/*' --expect ReviewConversationRepliesTests,ReviewSummaryDetailsTests --min-executed 19 --results-root .antiphon/c2412-checkpoints/cp1 --expected-source-sha "$(git rev-parse HEAD)"
scripts/antiphon checkpoints row --name CP-2 --project tests/Antiphon.Tests --output-path bin-c2412-replies/ --filter '/*/Antiphon.Tests.Review/ReviewConversationReplySyncTests/*' --expect ReviewConversationReplySyncTests --min-executed 2 --no-build --results-root .antiphon/c2412-checkpoints/cp2 --expected-source-sha "$(git rev-parse HEAD)"
```

### Cost

- Ordinary V/R floor (Code) = 12 + 12 = **24 minutes estimated**. CP-1 is one cold `tests/Antiphon.Tests` compile plus the unit class and `ReviewSummaryDetailsTests`. CP-2 reuses that build. Its 12 minutes are the shared web-factory start plus two cases, provisional under R5 (no measured p95; the green receipt replaces it). Slot wait is outside both figures. A case phase over 30 seconds is a defect.
- Unlisted red witnesses, outside the floor: the unit method, provisional 12 minutes (native compile plus one method); the empty-thread method, provisional 12 minutes when it rebuilds. A `--no-build` reuse of that same native output drops the second compile and leaves the host start. Neither is a checkpoint row.
- PC floor (Mutation) = **112 minutes estimated**, unmeasured. Eighteen unit controls, each a red side and a green side at about 2 minutes of incremental build, are 72 minutes. Five sync controls (PC-19 through PC-23) at about 4 minutes a side are 40 minutes. Code does not pay this floor. Code pays the 24 minute ordinary floor. The combined total is 136 minutes estimated.
- Authoring on top of the floor is about 65 minutes. `--expect-about` for the Code dispatch is 89 minutes.
- CP-2's reused build saves a second cold compile of `tests/Antiphon.Tests`. That compile is the bulk of CP-1's 12 minutes, about 8 minutes unmeasured. The saved figure is that 8, not zero.
- R10. `ReviewConversationRepliesTests` and `ReviewSummaryDetailsTests` start no child process: findings and the decision delegate are in memory, and `ParseSubmittedReview` reads a string. The sync class starts no git and no dotnet child. `AntiphonWebAppFactory` hosts in process. The database container is one start per CP-2 run, shared by both methods, the same fixture `ReviewRunIntakeApiTests` already uses. No seam is missing, so this does not go back to Plan.

## Mutation pack

The controls and the exact filters are the positive-control tables above. Method-scoped, after the green rows. Code does not run them. Restore every defect before the next cycle.

## Restart and migration

No migration, no new configuration, no client rebuild, and no session-runner restart. The review engine runs in the server process. Landing this on master does not load it. The next server process that starts on the commit is the activation. No fleet host is pinned.

## Overlap

CARD-2410, CARD-2411, and CARD-2413 are planning finding, gate, and fix-check code at the same time. Serialise Code with this slice only when one of those tasks edits a file in the S2 table, including `ReviewEndToEndFakes.cs`. The methods this slice edits are listed there. `ReviewFixVerifier.cs`, `ReviewThreadSync.cs`, and `ReviewGateSummary.cs` are not in that table.
