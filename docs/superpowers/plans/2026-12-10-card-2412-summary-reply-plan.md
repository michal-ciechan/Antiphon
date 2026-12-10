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

Reply intent is disabled. The failing assertion on current behaviour is:

```csharp
events.Count.ShouldBe(1);
```

After S2 the same test also asserts `events[0].FindingId == finding.Id`, `ActorLogin` is `author`, `Text` contains `the dependency this PR adds needs the new version`, `Action` is `ReviewFindingAction.Reply`, and `finding.Status` stays `Open`.

The red run is an unlisted `scripts/antiphon build-slot` of that one method. Report it with the reason "red witness before the fix". The closed checkpoint row below is the green run.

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

Do not edit `ReviewThreadSync.cs`, `ReviewFixVerifier.cs`, `ReviewPoller.cs`, `ReviewGateSummary.cs`, `ReviewLayer*`, `ReviewIdentity*`, `CliProfile*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*`, `PhoneHome*`, or `HostStats*`.

`LocalGitCodeHost` and the test fakes keep the interface default. They do not gain a throwing method.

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
| `Bot_command_stranger_and_older_comment_record_nothing` | The posting login, association `NONE` who is not the PR author, and a comment timestamp before `CreatedAt` record nothing. A `/antiphon recheck` line followed by `F8: fixed in abc1234` still records the F8 statement. |
| `One_comment_that_names_two_findings_records_both` | One comment with `F2:` and `F8:` records two events. |
| `A_second_apply_does_not_record_the_same_statement_again` | The same comment applied twice leaves one event. |
| `Summary_list_tells_the_author_to_answer_with_the_finding_key` | A summary-only render contains the hint line before `Listed here only:` and uses the finding key when it is the only one. An inline-only render does not contain the hint. |
| `ParseSubmittedReview_keeps_a_submitted_body_and_skips_pending_and_empty` | `GitHubCodeHost.ParseSubmittedReview` on a JSON object. |

The summary test builds the walk the way `ReviewSummaryDetailsTests.Walk` does and calls `ReviewSummaryRenderer.Render`. No database and no code host.

## Performance budget

The new class matches `ReviewReplyIntentsTests`: one in-memory finding list, a fake decision delegate, no database, no code host, no clock wait, and no process start. There is no measured p95 for this class. The 12-minute row estimate is provisional (test-performance standard R5). It covers one `tests/Antiphon.Tests` compile plus the class. The case phase budget is 30 seconds. A case phase over 30 seconds is a defect, not a reason to raise the estimate. Do not add a `[Timeout]`.

No fixture is shared or started. Each test builds its own findings. The fake model is a local delegate. Phases that do not exist (container, migration, HTTP, CLI) stay absent, not zero. The checkpoint TRX and the row's phase lines are the recording. Slot wait is unknown until the row runs and is reported separately from the case phase.

The production reads this adds are one `GetPullRequestAsync`, the existing conversation-comment listing, and one paged review listing, all on the sync that already lists threads. The unit tests do not call them. `ParseSubmittedReview` is given a JSON string.

Category is server. No new project. The row is under 30 minutes, so it does not need a Debug task. The green CP-1 receipt replaces this provisional estimate. If that receipt's case-phase p95 is over 15 seconds, file a follow-up rather than widening the row.

## Verification design

Test-design confirms this table. It does not reopen D-1 through D-8.

Coverage: V-1 is the red witness (a named PR comment becomes one reply). V-2 is the fast-path fix and the dispute status. V-3 is a submitted review body. V-4 is title and `path:line` binding. V-5 is the single ambiguous decision call. R-1 is bot, stranger, stale comment, and command-line splitting. R-2 is two keys, idempotency, and the empty or pending review. R-3 is the summary hint and the unchanged inline-only body. R-4 is `ReviewSummaryDetailsTests`, the existing exact summary bodies.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Tests -> bin-c2412-replies/` | summary-replies | `/*/*/(ReviewConversationRepliesTests*)\|(ReviewSummaryDetailsTests*)/*` | V-1, V-2, V-3, V-4, V-5, R-1, R-2, R-3, R-4 | all listed, 0 failed | 19 | 12 |

`Min` is 12 new methods plus the 7 existing methods in `ReviewSummaryDetailsTests`. No `[Arguments]`. `ReviewConversationRepliesTests` and `ReviewSummaryDetailsTests` have no suffix collision with another class. The output directory does not contain `ref` or `runtimes`. Platform is Any. Linux and Windows share the 12-minute estimate because the row starts no process and no database.

### Cost

Ordinary Code floor is 12 minutes, the sum of `EstimatedMinutes`. Authoring on top of that is about 45 minutes. `--expect-about` for the Code dispatch is 57 minutes.

## Mutation pack

Method-scoped, on the bound pack, after the green CP-1. Each cycle uses one `--treenode-filter "/*/*/ReviewConversationRepliesTests/ExactMethod"`, confirms that assertion fails, then restores before the next cycle.

| PC | Mutation | Method | Failing assertion |
|---|---|---|---|
| PC-1 | `Bind` ignores whole-token finding keys. | `Pr_comment_that_names_a_summary_only_finding_is_recorded` | `events.Count.ShouldBe(1)` |
| PC-2 | The `Fixed` status assignment does not set `WillFix`. | `Fixed_sentence_in_a_pr_comment_is_will_fix_on_the_fast_path` | `finding.Status.ShouldBe(ReviewFindingStatus.WillFix)` |
| PC-3 | The `Dispute` status assignment does not set `Disputed`. | `By_design_in_a_pr_comment_disputes_the_finding` | `finding.Status.ShouldBe(ReviewFindingStatus.Disputed)` |
| PC-4 | An ambiguous title binds the first candidate and skips the decision call. | `Ambiguous_title_is_one_decision_call_and_none_records_nothing` | `events.Count.ShouldBe(0)` when the model answers `none` |
| PC-5 | The posting identity is recorded. | `Bot_command_stranger_and_older_comment_record_nothing` | the bot comment contributes no event |
| PC-6 | `Findings` does not insert `AnswerHint`. | `Summary_list_tells_the_author_to_answer_with_the_finding_key` | the body does not contain the hint |

## Restart and migration

No migration, no new configuration, no client rebuild, and no session-runner restart. The review engine runs in the server process. Landing this on master does not load it. The next server process that starts on the commit is the activation. No fleet host is pinned.

## Overlap

CARD-2410, CARD-2411, and CARD-2413 are planning finding, gate, and fix-check code at the same time. Serialise Code with this slice only when one of those tasks edits a file in the S2 table. The methods this slice edits are listed there. `ReviewFixVerifier.cs`, `ReviewThreadSync.cs`, and `ReviewGateSummary.cs` are not in that table.
