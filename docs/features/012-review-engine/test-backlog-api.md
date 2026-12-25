# Review engine server: test backlog (first slice)

Owner: the server track of the first slice. Tests deferred under the slice's testing budget, and spec
or corpus questions found while implementing. Each row says what to test and why it is not done yet.

## Verified live against GitHub (2026-11-23)

`ReviewLiveGitHubTests` (opt-in, then `scripts/review-live-github.ps1`, now the `review-live-github`
command) ran on the scratch PR #52 with the real GitHub adapter signed in as the `antiphon-review` app,
with the decision model, reviewer and verifier scripted. These now work on real GitHub:

- **Sign-in:** installation tokens.
- **Intake:** reads the PR, its files and its diff.
- **Statuses:** `antiphon/review` walks pending through each stage to failure or success.
- **Review:** an inline review comment and its thread URL.
- **Replies:** a dismissal replied in the thread, and the thread resolved (G-12).
- **Refresh.**
- **Polling:** a poll pass, and an `/antiphon review <steer>` comment from the owner. It queues a
  round, and the bot answers on the PR.
- **Approval:** the bot approves a PR its owner opened.

The run found two bugs that the fakes hid:

- **Per-review comment listing:** GitHub's listing sends `line: null` and stores the body with CRLF,
  so posted comments never mapped to their findings. The adapter now also matches by body.
- **Branch update:** REST `update-branch` merges, so keeping the PR up to date put a merge commit on
  the author's branch. The adapter now rebases over GraphQL (`Review:CodeHosts:Hosts:<id>:UpdateMethod`,
  default `rebase`).

### Real reviews from the standalone instance (2026-11-23)

`scripts/review-standalone.ps1` (now the `review-standalone` command) ran a review-only server on the
laptop. It had no session runner, used the app, polled the repo, and ran reviewers, verifier and
decisions through one-shot `claude -p` (section 7.7). Polling picked up three real PRs, #53, #54 and
#55; #52 was skipped by its label. Each was reviewed end to end:

- **Decisions:** Haiku classified each PR (category `test`, blast radius 1-2) and selected 3-4 seed
  checks, for about $0.002 per call.
- **Reviewers:** Opus reviewed each group in a worktree of a repo mirror, about $0.06 to $0.38
  api-equivalent per group.
- **Verify:** Haiku disproved a finding on #54, which was dropped.
- **Routing:** #53 and #55 were bot-approved. #54 opened a human gate because SEED-0003 requires a
  human.
- **Branch updates:** with keepUpToDate, approved PRs were rebased onto a moved master over GraphQL,
  with no merge commit, and the approval was carried forward.

The run found four bugs that the scripted tests could not:

- **Reviewer killed after each pass:** the scoped `IReviewAgentRunner` factory let every executor
  scope dispose the singleton claude -p runner, cancelling its reviewer when the pass ended.
  `SelectedReviewAgentRunner` now selects the runner instead.
- **Rebase widened the delta:** after a rebase, delta reviewed `since...head`, which included
  master's commits: 58 files for a 5-file PR. A moved base now reviews the whole change.
- **Rebase head not reported:** GitHub answers `updatePullRequestBranch` before the rebase lands. The
  adapter now waits up to 20 s for the new head, so the rebase is base-only.
- **Poller raced the walk:** a poll pass during that wait refreshed the running run as a push. The
  poller now skips running runs.

Still not live: delegation reviewers on session runners (G-1, G-2, G-6, G-7) and verifier seats (G-11).
Those need the desktop instance; the claude -p transport covers the standalone case.

### Operator commands

The live check, the standalone instance and the desktop setup are `antiphon-scripts` commands
(`scripts/antiphon <command>`, or `scripts\antiphon.cmd <command>` on Windows); the PowerShell
scripts went in unit 42 of `docs/superpowers/plans/2026-11-22-remaining-ps1-to-csharp.md`. Each reads
the `antiphon-review` app from Bitwarden (`BW_SESSION` or `~/.bw-session`).

- `review-live-github --pr <n>`: runs `ReviewLiveGitHubTests` against a scratch PR labelled
  `antiphon:live-check`, with the app in the test run's environment only. Without that environment
  the class skips.
- `review-standalone`: the review-only server and its client on this machine; `--stop` stops them.
- `review-github-setup`: the app and the review settings into the desktop server's user-secrets;
  `--dry-run` prints them with the key redacted.

## ABF parser (`server/Application/Review/Abf/`)

| # | Test later | Why |
|---|---|---|
| A-1 | A wrapped document whose body holds a bare fence line that equals the wrapper's closer (for example a lone ```` ``` ```` opening a code block inside a ```` ``` ````-wrapped document). Today the wrapper's closer wins and ends the document. | Spec 2 says the wrapped document ends at the first closer "not inside a fence opened within the document"; a bare opener line is not inside a fence, so this follows the spec, but the result surprises a model that fences code inside a fenced document. Spec question for ABF-6. |
| A-2 | A `decision-response` choice/score answer with a value and confidence but no option rows. | Spec 7.3 read literally: every option is `missing-option` (probability 0), the sum is 0, so `bad-value` and the answer is refused. Implemented literally; confirm this is intended before seats answer in ABF. |
| A-3 | `missing-answer` line number. | The spec does not say where it is reported. The parser uses the header line. |
| A-4 | `unknown-record` / `unknown-key` at `info` for a newer minor (`review-findings/1.3` read by a 1.0 consumer). | Implemented; no corpus case. |
| A-5 | `unsupported-syntax` (`@abf 2 ...`), `wrong-type`, `missing-document`. | Implemented; no corpus case. `wrong-type` is reported at the last header line, which the spec does not fix. |
| A-6 | Row repairs: `bad-row` (unclosed quote in a non-last column) and `missing-column`. | Implemented; `missing-column` carries the first missing column as its name and both drop the row from canonical JSON as well as typed JSON. The spec says "the row is dropped" without saying which form. |
| A-7 | An unexpected row in a known record with no columns is kept in canonical JSON as a string. | Spec 3.5 says the row is dropped, spec 4 says canonical JSON keeps everything; the parser keeps the string in canonical and drops it from typed. |
| A-8 | `completion-request` `expect` naming a request type is `bad-value`; `seed-candidates` `missing-provenance`, `missing-trigger`, `bug-commit == fix-commit`, `unknown-check`. | Implemented; no corpus case. |
| A-9 | `review-findings` with an assignment: `missing-check`, `unknown-check`; `duplicate-check`, `dangling-finding`, `check-status-mismatch`. | Implemented; the corpus has no assignment context and no case for the warnings. `check-status-mismatch` is skipped when the `checks` record is missing, so `invalid/004` reports only the missing record. |
| A-10 | Question counts above the LiteLLM limits (more than 128 questions, 255 choices, 10 levels). | No diagnostic code is defined for them; the adapter splits work. Not validated. |
| A-11 | The legacy generic profile (`--- name ---` other than the two known blocks) with fields, repeated keys and a heading inside a closed fence. | Only `legacy/008`'s empty `separator` block covers it. |
| A-12 | A TypeScript-port parity run over the same corpus. | Client track. |

## Workflow graph (`server/Application/Review/Workflows/`)

| # | Test later | Why |
|---|---|---|
| W-1 | A gate with `autoDecision` but no `autoRetries` fails (`gate-auto-retries`); a gate with neither breaks cycles. | Design 3.2 says "a missing or unbounded value fails validation"; the default workflow's gates declare neither, so the validator reads "missing" as "an automatic decision with no bound". Design question. |
| W-2 | Section overlap, unknown section member, fan-out `policy` (`quorum:n`), join `from`. | Implemented, untested. |
| W-3 | `WorkflowGraphDto` round trip: GET default, POST it back to validate, expect no diagnostics. Includes `params` arriving as `JsonElement`. | Covered only for an invalid graph over HTTP. |
| W-4 | `BackEdges()` marks DFS back edges as well as every `maxIterations` edge. | Untested beyond one edge. |
| W-5 | YAML loader errors (`WorkflowYamlException`): bad arrows, a label on the last endpoint, a non-integer `maxIterations`. | Untested. |

## Decision model (`DecisionChain`, `JevSystemOneClient`)

| # | Test later | Why |
|---|---|---|
| D-1 | Timeouts: a provider slower than `TimeoutSeconds` is skipped as `timeout`, and caller cancellation is not reported as a timeout. | Needs a fake handler that waits; cheap but cut for budget. |
| D-2 | 5xx and transport failures fall back (`unavailable`); a non-JSON body or missing `answers` falls back (`schema-failure`). | Implemented, untested. |
| D-3 | `ProxyManagedRetry`: a 429 skips straight to the next entry with no backoff retry. | Implemented, untested. |
| D-4 | `typesafe-native` and `openrouter-systemone` default endpoints; `litellm-passthrough` path `/typesafe/v1/systemone`. | Only `litellm-systemone` and an explicit `typesafe-native` base URL are covered. |
| D-5 | Answer-shape tolerance: noul as a bare number, `p_yes`, `value: yes`; choice with only `probabilities`. | OQ-2 is open until the first live call; replace these with the sanitised live fixture then. |
| D-6 | The API key never appears in logs or exception messages. | Review-by-inspection only so far. |

## Review API (`ReviewService`, `/api/review-*`)

| # | Test later | Why |
|---|---|---|
| R-1 | 404 for unknown run, finding and gate ids; 409 for a decision on a decided gate, a response on a closed run, `NotABlocker` on a non-blocker, `Dismiss`/`Defer` on an open blocker; 422 for a dismiss with no reason category and a batch naming a finding of another run. | Implemented, not covered by the one workflow test. |
| R-2 | `assign` with no login picks a code owner who is neither the author nor anyone who passed, and 409s when nobody is eligible; `pass` excludes the passer from the next pick. | Implemented with code owners as the pool (no team membership yet). |
| R-3 | Queue scopes `Mine`, `Teams`, `All`; SLA state thresholds. | `Teams` has no membership data yet and returns every team-owned open gate. Working-hours ageing uses a Mon-Fri 09:00-17:00 UTC calendar until `work_calendar` exists. |
| R-4 | KPIs from seeded data: in review, waiting on humans, average rounds, cost today, cost per accepted finding, model usage. | Computed from the DB; asserted only loosely over HTTP. |
| R-5 | `ReviewRunChanged` published once per mutation, with the run id. | Needs a factory subclass with a recording `IEventBus`. |
| R-6 | `POST /api/review-runs/demo` is 404 when `Review:DemoSeedEnabled` is false. | The test host runs in Development, where the default is on. |
| R-7 | Migration up/down on a predecessor clone: `Down` throws (additive rule). | Run the migration and model classes before review. |
| R-8 | Viewer resolution (v0.1): `Review:DefaultViewerLogin`, the `X-Review-Viewer` header honoured only with `Review:AllowViewerHeader`, `Review:Viewers` display names and teams; the author's own gate shows `viewerCanDecide: false` and a decision is 403. | Implemented; only the default viewer is exercised over HTTP. |
| R-9 | `costActualUsd` / `costEstimatedUsd` split by cost basis; `costUsd` is their sum. | Computed from node executions; not asserted. |
| R-10 | `GET /api/review-workflows/revisions/{id}` for an unknown id (404) and the get-or-create race on the revision hash. | Only the happy path is covered. |
| R-11 | Queue `Mine` includes unassigned gates of the viewer's teams; `slaWorkingMinutes` is the breach budget (480). | Implemented, untested. |
| R-12 | Single `POST /api/review-findings/{id}/responses` and `POST /api/review-gates/{id}/pass` persist their new event/pass rows. Both once failed because a child with a client-set Guid added only through a navigation is treated as existing by EF (UPDATE of 0 rows, 500); fixed by adding through the context. | The batch route is covered by the workflow test; these two are not. |

## Code hosts (`ICodeHost`, `GitHubCodeHost`, `LocalGitCodeHost`, `CodeHostRouter`)

| # | Test later | Why |
|---|---|---|
| C-1 | `LocalGitCodeHost` over a fixture repo: base/head refs resolve to SHAs, title and description from the head commit, `--name-status`/`--numstat -z` parsing with a rename, a binary file and a deletion; a ref starting with `-` is `InvalidRequest`. | Implemented; needs a git fixture on the git spawn lane. Only the GitHub adapter is unit tested. |
| C-2 | `CodeHostRouter`: a repo row naming a host of the other kind is `InvalidRequest`; a local repo with no path is `NotConfigured`; an unknown host id; a GitHub repo with no row uses `github`. | Implemented, untested. |
| C-3 | Intake errors over HTTP: PR 404 is a 404, a bad token is 503 `review_code_host_rejected`, a rate limit is 503 `review_code_host_rate_limited`, a local repo without a path is 422. | Mapping in `CodeHostRouter.ToHttp`; not exercised. |
| C-4 | GitHub diff too large (406) during categorise: the state carries the file list and a note instead of failing the node. | Implemented; no fake for it. |
| C-5 | `CodeHostResponseCache` bounds: past 512 entries it starts again, and a body over 4M characters is not kept. | Implemented, untested. |
| C-6 | The token never appears in a log line or an exception message. | One assertion on a 401 message only. |
| C-7 | A PR with more than 3000 files stops at 30 pages; compare lists at most 300 files on a recheck. | GitHub limits; not modelled by the fake. |

## Intake, Refresh and the executor (`ReviewService`, `ReviewWorkflowExecutor`)

| # | Test later | Why |
|---|---|---|
| E-1 | Refresh with a moved head: a new iteration with trigger `push`, the next round, pinned SHAs, the intake summary noting the move; the executor's delta is `incremental` since the previous head. | Covered only by reading; the one integration test stops after the first iteration. |
| E-2 | Refresh on a failed run with an unchanged head starts a `recheck` iteration in the same round; on a demo run (no pinned head) it only re-announces. | Implemented, untested. |
| E-3 | Delta falls back to the whole change when the previous head is unreachable (compare 404 after a force push) and says so in the summary. | Implemented, untested. |
| E-4 | Categorise with no configured provider (the default settings) fails the node with the chain's reason and the run becomes Failed; a chain whose every entry refuses a question fails with the question names and still records tokens and cost. | Loud-failure path; not exercised. |
| E-5 | A later iteration only raises the blast radius and adds categories. | Design choice; untested. |
| E-6 | Lease: two executors on one database never walk the same run (the conditional claim); a Running run whose `UpdatedAt` is older than `LeaseSeconds` is taken over; shutdown hands the node back as Pending and the run as Queued. | Needs two hosts on one schema or a direct executor harness. |
| E-7 | A Refresh that lands while a walk is running: the walk marks its running node Skipped (`superseded by iteration N`) and stops without overwriting the run. | Race; needs a blocking fake code host. GitHub #328 covers the neighbours: a status change during a step puts the node back to Pending and the resumed walk runs it again (`C328_a_step_interrupted_by_a_status_change_runs_again_when_the_walk_resumes`), and a refresh that read the parked run before a recheck took its wait does not re-queue the round (`C328_a_refresh_that_read_the_parked_run_before_a_recheck_took_its_wait_does_not_requeue_the_round`). |
| E-8 | Another-round on a run that came through a code host: the executor runs the pending intake for the new iteration. | Implemented; the demo run in `ReviewWorkflowApiTests` has no pinned head, so it is (correctly) never claimed. |
| E-9 | `ReviewRunChanged` once per node transition (Running, then Succeeded/Failed) and once at the stop point. | Needs a recording `IEventBus` (see R-5). |
| E-10 | Duplicate manual intake for a PR that already has an active run. | Today a second run is created; the design wants one run per subject (3.2). Decide 409 or return the existing run. |
| E-11 | Migration `AddReviewEngine` (the single review migration, which now also carries the iteration SHA columns) Down throws, and the tip-rewind fixtures (`MigrationTestDatabase.DetachHostLoadAsync` callers) need the review-engine tables detached before they rewind. | `tests/Antiphon.Tests/TestHelpers` is outside this track. |

## The whole workflow (`ReviewWorkflowExecutor`, `server/Application/Review/Execution/`)

Covered: `ReviewEndToEndApiTests` (a human path with findings, a fix, an approval gate, a base move
and a branch update; a bot path), `ReviewExecutorApiTests` (no project maps the repo: the real
reviewer runner fails the fan-out loudly), `ReviewRoundsPolicyTests` and `ReviewCheckParserTests`. E-1 and E-8 are now covered by the
human path.

| # | Test later | Why |
|---|---|---|
| X-1 | `route[bot-round-limit]`: three bot-only rounds with findings open the `human-review` gate with the limit as its reason; a response or gate decision resets the counter. | The counter and route are unit tested; the gate path over HTTP is not. |
| X-2 | An edge past `maxIterations` (`await-fixes[push]` a 21st time, `base-drift[affected]` an 11th) opens its overflow gate with the limit in its reasons. | Implemented in `FollowAsync`; needs 20 scripted pushes. |
| X-3 | `base-drift[affected]`: an overlapping base change asks `base_change_affects_pr`, at or above 0.35 starts a `base-moved` iteration in the same round with the rebase steer in every pack and `antiphon/approval` back to pending. | Implemented; the human path covers only the no-overlap branch. |
| X-4 | `base-moved` with `keepUpToDate: false` (`unchanged`/`moved` from the reviewed base) and `behind` (tip equals the reviewed base, merge base older). | Unit-testable once the step takes a branch state; only `moved` and `unchanged` run end to end. |
| X-5 | `await-fixes[base-moved] -> record-drift -> await-fixes`: a base move while fixes are awaited is recorded, the run parks again, and the next push's delta notes the drift. The drift re-check inside delta (design 4.2 step 1) is not implemented. | Refresh only raises `base-moved` when the wait listens for it; untested. |
| X-6 | `await-fixes[update-requested] -> update-branch[open] -> await-fixes` (the author's opt-in, D-19). | No API raises `update-requested` yet (see the contract proposals in the report). |
| X-7 | `await-merge[push]`: a push after approval starts a new round; the new head has no `antiphon/approval` status, so the approval is revoked by construction. | Implemented; untested. |
| X-8 | Refresh while parked at a gate with a moved head closes the gate (Done, no decision, a `superseded:` reason) and skips its node. That supersede does not apply to the bot-round-limit `human-review` gate, which stays open (CARD-2410). | Implemented in `SupersedeGatesAsync`; untested. |
| X-9 | A PR closed (not merged) on the code host ends the run Closed from any parked node. | Merged is covered; Closed shares the code path. |
| X-10 | Verify: a disproved finding (p < 0.5) is dropped and recorded; a bypass finding is kept; a refused answer keeps it; a wrong request id fails the node; no chain configured is Skipped with the reason and findings pass through. | The scripted verifier holds everything; the skip path runs only by reading. |
| X-11 | Reviewer answer that does not parse: one retry, then the child fails with the error codes; a `Pending` answer parks the child Waiting with its handle and the run queued, then completes on a later pass. | The scripted reviewer always answers valid ABF at once. The `Pending` path is now covered by `ReviewDelegationRunnerApiTests`; the retry is not (G-6). GitHub #367: a failed child no longer fails the fan-out while another group answered; `ReviewEndToEndApiTests.FailedReviewer` covers the retry of a failed call, the run going on with the other groups and the approval gate. |
| X-12 | Collate: duplicates across groups keep the most severe and merge flags; a duplicate of an open finding is dropped as such; an anchor outside the diff resolves through `ReadFileAsync` and is summary-only; an unresolvable anchor is dropped. | Anchors are unit tested; the dedupe paths are not. |
| X-13 | Select: more than 128 candidates split across calls; a refused `applies` is included; the round bar drops a check whose severity cannot clear it (a nit check in round 2) unless it is a bypass check. | Implemented; the seed set is 7 checks. |
| X-14 | Check catalogue: the instance folder (`Review:InstanceChecksPath`) and the repo's `.antiphon/review/checks/` at the base SHA (a repo check overrides an instance check by id); a file that does not parse is skipped and named in the select summary; the seed set is used only when both are empty. | Only the seed set runs end to end; the scripted host reads no files. |
| X-15 | Needs human approval rules one by one: categories, `reversal_after_months`, a `requiresHuman` check (SEED-0003), a large PR, two conceded disputes, an unverified high-severity check; the yes stays sticky in later rounds. | Only the external-contract rule runs end to end. |
| X-16 | Bot approval refusals: an open blocker, an open finding above the bar, a head moved since the review; each fails the node with its reason. | Implemented; untested. |
| X-17 | Finding sync: a transient code-host failure keeps the response Pending for the next pass; a rejected one is Failed; a local host or a summary-only finding is NotApplicable; Dismiss, NotABlocker and Defer resolve the thread when the host can. | WillFix and the bot's Fixed are covered. |
| X-18 | Context packs: the prefix hash is identical across an iteration's packs; the ledger has one row per changed file with `included` false past the diff budget; a re-run replaces the iteration's packs and ledger. | Implemented; only the outstanding-findings text is asserted. |
| X-19 | `GitHubCodeHost` writes over a fake handler: the review body and `RIGHT`-side comments, the comment ids read back from `reviews/{id}/comments`, a status description cut to 140 characters, `update-branch` with `expected_head_sha`, compare's `base_commit`, `merge_base_commit` and `behind_by`, a 404 raw file read as null. | Implemented; the existing GitHub tests cover reads only. |
| X-20 | `LocalGitCodeHost` compare, branch state, `ls-tree` and `show` over a fixture repo; every write is `Unsupported`. | Needs the git spawn lane (see C-1). |
| X-21 | The execution tables and columns (node executions, context packs, pack ledger, code-host thread links) are part of `AddReviewEngine`, whose `Down` throws; the tip-rewind fixtures detach them too. | Same gap as E-11. |
| X-22 | Lease takeover in the middle of a fan-out: a second executor resumes the Waiting fan-out without re-running finished reviewers. | Needs two executors on one schema (E-6). |

## Reviewers, completions and thread resolution (`DelegationReviewAgentRunner`, `ICompletionModel`s, GitHub GraphQL)

Covered: `ReviewDelegationRunnerApiTests` (the real runner under the executor with the delegation
seam scripted: a read-only Review task in a worktree at the head, the node parked Waiting with the
task id, completed from the task's report; a failed task fails the node), `CompletionModelTests`
(the OpenAI-compatible adapter's request, answer, usage, cost header and error kinds; a 429 falling
back to the Anthropic Messages adapter in a chain; the default chain; the delegate seat and its
deadline cancel) and `GitHubThreadResolutionTests` (thread ids read at publish, the mutation, a
comment id mapped across pages, GraphQL error kinds, the endpoint).

| # | Test later | Why |
|---|---|---|
| G-1 | `AgentTaskReviewGateway` against the real `AgentTaskService` on a fixture repo: the created row is Worker/Review, Worktree, `WorktreeBaseRequestedRef` = head, `CommitOnSettle` Never, project from the caller, no parent and no reply routing; `StartRefAvailability` finds the head locally after the PR fetch. | Needs a git fixture repo in `Delegation:AllowedRoots` and a host whose dispatcher does not race the test; the seam is scripted instead. |
| G-2 | `StartRefAvailability.TryFetchPullRequestHeadAsync` over a fixture origin with `refs/pull/<n>/head`: a fetch under the repository lease, a head already present (no fetch), a moved PR (the ref lacks the SHA), no origin, a busy lease past the network deadline. | Needs the git spawn lane (see C-1). |
| G-3 | Reviewer timeout: a task older than `Review:Agents:TimeoutMinutes` is cancelled and the node fails; a Blocked task is cancelled and fails with its question; a deleted task fails. | Implemented; needs a controllable clock or a seeded `CreatedAt` in the scripted seam. |
| G-4 | A pack over `InlinePackMaxChars`: the brief carries the `GET /api/review-runs/{id}/packs/...` pointer (group key escaped) and stays under the 20,000-character goal limit; the route 404s for an unknown group. | Only the inlined pack and the route's happy path run. |
| G-5 | Project mapping: a `Review:Agents:Repos` row by id and by name, a row's `LocalPath` overriding the project's, two projects matching one repo (fails and names both), an archived project ignored, a local subject matched by `LocalRepositoryPath`. | URL forms are unit tested; the rest run only by reading. |
| G-6 | The parse-failure retry with the real runner: the second attempt dispatches a new task (attempt 2) and the first task's report is discarded. | The fan-out retry is generic; with the delegation runner it costs a second agent run, so the brief may want the parse errors. Decide whether to pass them. |
| G-7 | A remote runner reviewer (`Review:Agents:Runner` = server2): the task's mirror has the PR head, and `ANTIPHON_API` from the runner reaches the pack route. | Needs server2; the brief's pointer assumes the runner can call the server. |
| G-8 | Anthropic adapter alone: `refusal` and `max_tokens` stop reasons are schema failures (the chain moves on), `AuthScheme: bearer`, a base URL ending in `/v1`, 529 rate limited, the price table when no usage is returned. | One fallback path covers the happy mapping. |
| G-9 | OpenAI adapter: content as an array of parts, `finish_reason: length`, `MaxOutputTokens` sent as `max_tokens`, the price table when the proxy sends no cost header. | Implemented, untested. |
| G-10 | Verify through a real chat model: the `decision-response/1.0` template in the instructions is answered in ABF by Luna/Haiku over LiteLLM and parsed; record a sanitised fixture. | Needs the first live call from work (like OQ-2 for Jev). |
| G-11 | The delegate seat under the executor: verify blocks the walk for up to the entry's `TimeoutSeconds` (240, under the 300 s lease); a slower seat times out and the chain moves on. Making verify park like the reviewer node is the follow-up if seats become the default. | Bounded synchronous wait by design for now. |
| G-12 | Finding sync with a finding posted before thread ids were recorded: the resolve passes the comment id and GitHub maps it; a GraphQL `FORBIDDEN` (token without pull-request write) marks the response Failed after the reply posted. | The mapping is unit tested on the adapter; the sync path with GitHub is not. |
| G-13 | GraphQL thread listing on a PR with more than 1,000 threads stops at 10 pages and the thread is reported not found. | Limit not modelled. |

## One-shot `claude -p` transport (`CliReviewAgentRunner`, `ClaudeCliProcess`, `claude-cli` models, design 7.7)

Covered: `ClaudeCliTransportTests` over a fake `IClaudeCli` (decision answers mapped as Jev's
through a chain whose `claude-cli` provider has no key; a fenced answer; a missing answer and a
value outside the list refused for that question only; no JSON as a schema failure; the CLI result
parsed for text, model, tokens and cost; an `is_error` result and a non-zero exit carrying the
CLI's text; the argument lists; the reviewer runner Pending then Completed with its usage, the pack
inline past `InlinePackMaxChars`, the tier's model, the worktree added at the head and removed
after a success and a failure, the failure surfacing on the poll, and an unknown handle reported
lost) and `ClaudeCliLiveTests` (opt-in, `ANTIPHON_LIVE_CLAUDE_CLI=1`: one haiku decision call
through the real CLI on the local sign-in).

| # | Test later | Why |
|---|---|---|
| L-1 | `ClaudeCliProcess` against a fake `claude` executable: the prompt arrives on stdin as UTF-8, stdout and stderr are captured, a run past its timeout has its whole process tree killed (a grandchild too), and caller cancellation kills it and is not reported as a timeout. | Needs a fixture executable on the process-spawn lane; the wrapper is exercised live only through the opt-in decision call. |
| L-2 | `GitReviewCheckout` over a fixture origin with `refs/pull/<n>/head`: a head already present (no fetch), a fetched head, a moved PR (the ref lacks the SHA), two groups of one PR fetching at once (the per-repo gate), and `worktree remove --force` plus `prune` leaving no `.git/worktrees` entry. | Needs the git spawn lane (see C-1, G-2). |
| L-3 | The CLI reviewer under the real executor: Program.cs registers `CliReviewAgentRunner` when `Review:Agents:Transport` is `cli`, the node parks Waiting with a `cli:` handle and completes on a later pass, and an unknown `Transport` value stops startup. | The runner is unit tested over fakes; the registration switch runs only by reading. |
| L-4 | `Review:Agents:Cli:MaxParallel`: with 2, a third reviewer waits for a slot; a server shutdown stops running reviewers, kills their processes and fails their polls with "Refresh". | Needs a blocking fake and a disposable runner per case. |
| L-5 | `ClaudeCliCompletionModel` alone: the prompt (instructions, then each input fenced under its name, then the expectation), no tools, and the provider's `TimeoutSeconds`. | `ClaudeCliFailureTests` covers rejection for missing sign-in and exhausted-chain diagnostics for other CLI exits. Both models share the classification and scratch-folder path. |
| L-6 | A real reviewer and verifier through the CLI on a scratch PR (opus or sonnet reviewer, haiku verifier), recording the answer shapes as sanitised fixtures. | Spends subscription quota on long calls; the opt-in test covers one haiku decision only. |

## Polling and manual rounds (`ReviewPoller`, `ReviewService.RequestRoundAsync`)

Covered: `ReviewPollingApiTests` (passes driven directly over the scripted code host with the real
executor: an open PR gets an `opened` run while a skip-labelled PR and a draft do not; an unchanged
pass refreshes nothing; a push is refreshed into a `push` iteration; a COLLABORATOR's
`/antiphon review focus on X` completes `await-fixes` with `recheck`, the steer reaches the packs, the
comment gets `eyes` and one reply; a NONE user's `/antiphon recheck` is ignored; the same comments on
the next pass and on a new poller (a restart) are not acted on again; a closed PR finishes the run;
`GET /api/review-polling` reports the last pass) and `GitHubCodeHostTests` (the open-PR listing over
two pages with labels and drafts, the comment listing keeping PR comments only, the conversation
reply and the `eyes` reaction).

| # | Test later | Why |
|---|---|---|
| P-1 | `POST /api/review-runs/{id}/rounds` refusals: 409 `review_run_at_gate` at a gate for a comment command (GitHub #310: a person's request decides an open human gate as Another round, or gets 403 when they may not decide it), `review_run_finished` on a merged or closed run, `review_run_busy` while queued or running, `review_run_not_walked` on demo data, 422 for a steer over 4,000 characters. | Implemented; the workflow test only drives the wait path. |
| P-2 | A round on an approved run (`await-merge`): the wait is skipped as superseded, a `recheck` iteration starts at the same head in the same round, `antiphon/approval` goes back to pending, and the next round approves again. Also a failed run (same as Refresh's recheck) and a head that moved meanwhile (round + 1). | Implemented; needs a bot-approved run first, which roughly doubles the test's walk time. |
| P-3 | `/antiphon review` on a PR with no run (trigger `comment:<id>`, steer on round 1), on a PR whose only run is closed (a new run), and on a closed PR (reply only). `/antiphon recheck` with text after it (no steer). | The starting path shares `CreateRunAsync` with the poller's own start; only the round path runs. |
| P-4 | A refused command is answered once: the reply's hidden `<!-- antiphon:comment:<id> -->` tag stops a new poller from replying again after a restart. A transient failure (503) is retried on the next pass and the cursor holds at that comment. | The scripted host does not list its own replies. |
| P-5 | One repo failing (a 403 or a rate limit from the listing) records its error in the pass and the next repo still runs; a local repo is reported as unsupported. | One configured repo in the test. |
| P-6 | Filters: `BaseBranches`, `RequireLabel`, `IncludeDrafts: true`, explicit `SkipLabels` replacing the default. `IntervalSeconds` below 30 is raised to 30. | `Matches` is a pure function; only the defaults run. |
| P-7 | The timer: with `Enabled: true` a pass runs at start and every interval, a failing pass is logged and the loop goes on, and `POST /api/review-polling/poll` waits for a running pass instead of overlapping it (90 s budget). | Needs a fake `TimeProvider` driving `Task.Delay`; the test calls the pass directly by request. |
| P-8 | A queued run is not refreshed by a pass (its intake will pin the current head), so a slow executor cannot get two `push` iterations for one push. | The race needs a stalled executor. |
| P-9 | Client: the polling strip (off, every N minutes, last pass ok or failed with the repos in the tooltip, "Check GitHub now" disabled with no repos) and the round modal (the 409 detail shown in place, the form reset on reopen). | Vitest skipped by request; tsc and eslint only. |
