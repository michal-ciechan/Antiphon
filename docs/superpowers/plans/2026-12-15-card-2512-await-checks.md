# CARD-2512: await required status checks before bot approval

Card: CARD-2512 (GitHub #282). Code task 0234f7a8, branch `feat/card-task-0234f7a8`, base `86cd723521f6828a17b581c9bf209f8d7b9b01d6`.
No Plan stage ran; this file is the Code stage's own plan and checkpoint list.

## Design (minimal slice)

- **Code host read.** `ICodeHost.GetChecksAsync(target, baseRef, sha)` (default null: the host cannot read checks). GitHub reads
  `commits/{sha}/check-runs` and `commits/{sha}/status` (first page, latest per name) and `branches/{base}` (its
  `protection.required_status_checks` `contexts` and `checks[].context`; readable without admin rights). A check run is pending until
  `completed`; `success`, `neutral` and `skipped` pass; any other conclusion fails. A status `error` or `failure` fails.
- **Policy** (`Review:Policy`, per repo under `Repos`, and in policy layers as camelCase keys; every key is left out of the policy
  tree while unset, so no policy hash moves): `WaitForChecks` `required` (default) | `all` | `off`; `FailedChecksBlock` (default
  true); `RequiredChecks` (replaces the protection list, for repos without protection); `IgnoreChecks`; `ChecksTimeoutMinutes`
  (default 120). The validator refuses an unknown mode and a timeout below 1.
- **Gate** (`ReviewChecksGate.Evaluate`, pure). Antiphon's own statuses (`antiphon/*`) and `IgnoreChecks` never count. A required
  check missing from the head is pending; a name reported twice takes its worst state. Outcome `failed` (a failed awaited check and
  `FailedChecksBlock`), else `pending`, else `green`. No readable checks, or `off`: `green` with `Read: false` (CI stays not checked,
  as before). Summary `CI: 3/4 passed, lint failed; required check failed: lint (<link>)`.
- **Graph.** `needs-human-approval[no] -> await-checks` (code, `AwaitChecks`, outputs green, pending, failed, timed-out);
  `await-checks[green] -> bot-approve -> merge-gate`; `await-checks[pending|failed|timed-out] -> checks-wait` (wait on `checks`,
  `push`, `close`); `checks-wait[checks] -> await-checks`; `checks-wait[push] -> intake` (maxIterations 20). Timed out, the run
  reports the checks still pending and stays parked without approving; a check that then finishes, or a push, moves it on (no route
  to `await-fixes`, so an overlay that removes `await-fixes` stays valid). The step posts `antiphon/approval` pending ("Waiting on CI: build") or failure ("Required check failed: lint").
  The human-approval path is unchanged (deferred: the card's "or the merge gate" for human approvals).
- **Events, no poll.** `check_run`/`check_suite` `completed` and `status` map to a refresh of the tracked run: by the payload's PR
  number when listed, else by the head SHA (fork PRs, statuses). `antiphon/*` statuses are ignored at mapping. A check event never
  starts a run or records a decision for an untracked PR. Intake reloads the trigger snapshot so heads stay current. The refresh
  completes a parked `checks` wait when the head's check state differs from what `await-checks` last recorded, or the pending
  timeout passed; otherwise the run stays parked.
- **Bot approval.** Drops `ci-green` from not-checked when this iteration's verdict was read and green; refuses on a failed,
  pending or timed-out verdict (defence for custom graphs).

Deferred to follow-ups (not in this slice): run-page chip and summary-comment check state, Kafka event-stream check fields,
rulesets (only classic branch protection is read), human-path await.

## Slices

- S1 (red): tests plus the API skeleton with the gate, wake, GitHub read and event mapping stubbed. Commit `e9599f5d71cab0606aadd53320610ac423b0c70f`.
- S2 (green): the implementation, the default graph and the operator-guide example that mirrors it.
- Merge of origin/master 415b894cba (`1a4e119b4c769f6f2c24bb0ddfb3c657ba8ca791`, conflict in ReviewPolicySettingsValidator.cs kept both sides) and the regenerated derived impact index (`e5b9b589e98676826b33c98d7a13d9975447c2c2`).
- S3 (red `3399be0b46153499c4d1dffa5ec889189f2a51e4`, then the fix): CP-6 at e5b9b589 showed that `await-checks[timed-out] -> await-fixes` makes an overlay that removes `await-fixes` invalid (the topology tests fell back to the default graph); timed-out now stays at `checks-wait`. The simple-change sequence pin takes ten entries.

### Checkpoints

One isolated build per After group and one exact filter per row. `Min` is the TUnit executed count.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | RED | `tests/Antiphon.Tests -> bin-c2512-red/` | red | `/*/*/(C2512ReviewChecksGateTests*)\|(GitHubCodeHostTests*)\|(ReviewPollingApiTests*)/C2512_*` | V-1..V-7 | red at S1 | 12 | 8 | false |
| CP-2 | RED | CP-1 | red-graph | `/*/*/(ReviewWorkflowValidatorTests*)\|(ReviewWorkflowApiTests*)/(The_default_pr_review_workflow_loads_and_is_valid*)\|(C62S3_*)` | V-8 | red at S1 | 2 | 2 | false |
| CP-3 | S2 | `tests/Antiphon.Tests -> bin-c2512-tests/` | gate | `/*/*/C2512ReviewChecksGateTests/*` | V-1, V-2, V-3, V-4 | 0 failed | 9 | 2 | false |
| CP-4 | S2 | CP-3 | github | `/*/*/GitHubCodeHostTests/*` | V-5, R-1 | 0 failed | 28 | 2 | false |
| CP-5 | S2 | CP-3 | polling | `/*/*/ReviewPollingApiTests/*` | V-6, V-7, R-2 | 0 failed | 29 | 15 | false |
| CP-6 | S2 | CP-3 | e2e | `/*/*/ReviewEndToEndApiTests/*` | R-3 | 0 failed | 150 | 30 | false |
| CP-7 | S2 | CP-3 | graph | `/*/*/(ReviewWorkflowValidatorTests*)\|(ReviewWorkflowApiTests*)\|(ReviewWorkflowOverlayTests*)\|(ReviewWorkflowOverlayReMergeTests*)/*` | V-8, R-4 | 0 failed | 81 | 3 | false |
| CP-8 | S2 | CP-3 | consumers | `/*/*/(ReviewKafkaTriggerTests*)\|(ReviewPolicyLayeringTests*)\|(ReviewExecutorApiTests*)\|(ReviewEvalCaseFormatTests*)\|(C2272HistoricalLocalEvalTests*)/*` | R-5 | 0 failed | 40 | 10 | false |
| CP-9 | S2 | CP-3 | guards | `/*/*/(C1729LayeringGuardTests*)\|(TaskPlatformGuidanceTests*)\|(TestLaneCategoryGuardTests*)/*` | R-6 | 0 failed | 3 | 4 | false |
| CP-10 | S2 | CP-3 | budgets | `/*/*/DelegationDispatchRecoveryBoundaryTests/C1149_C1150_Statement_budgets` | R-6 | 0 failed | 1 | 3 | false |
| CP-11 | S2 | CP-3 | invariants | `/*/*/*/*[Category=RepositoryInvariant]` | R-6 | 0 failed | 1 | 10 | false |
| CP-12 | GI | `tests/Antiphon.Tests.Invariants -> bin-c2512-inv/` | invariants-inv | `/*/*/*/*[Category=RepositoryInvariant]` | R-6 | 0 failed | 1 | 5 | false |

- V-1: `C2512_a_running_required_build_is_pending_and_a_passed_one_is_green` (protection-required build pending, then green; a missing required check is pending).
- V-2: `C2512_a_failed_required_check_blocks_and_names_the_check_with_its_link`, `C2512_off_and_unreadable_checks_pass_but_stay_not_checked` (validator refusals too).
- V-3: `C2512_antiphon_own_statuses_are_never_awaited_even_when_required_or_waiting_on_all`, `C2512_policy_required_checks_cover_a_repo_without_branch_protection`.
- V-4: `C2512_the_wait_wakes_only_when_the_check_state_changed_or_the_timeout_passed`, `C2512_pending_time_counts_from_the_first_pending_read_after_the_last_settled_one`, `C2512_check_events_map_to_a_refresh_and_antiphon_own_statuses_are_ignored`, `C2512_a_check_event_without_a_pr_number_reaches_the_tracked_run_at_its_head`.
- V-5: `GitHubCodeHostTests.C2512_checks_read_runs_statuses_and_the_base_branch_protection`.
- V-6 (acceptance 1, 3, 4): `ReviewPollingApiTests.C2512_a_clean_review_waits_on_the_running_required_build_and_a_check_run_event_approves_it` (real dispatcher, service and executor; `ListOpenPullRequests` throws, so no poll).
- V-7 (acceptance 2, 5): `ReviewPollingApiTests.C2512_a_failed_policy_required_check_holds_approval_names_the_check_and_a_status_event_releases_it`.
- V-8: the default graph has the new nodes and edges and stays valid; the step catalogue lists the `checks` wait event.
- R-1..R-5: the touched classes and the default graph's consumers stay green (pinned bot-path sequences gain `await-checks green`; `C2110_worked_example...` compares the operator-guide example with the default graph).
- R-6: the `tests/impacted-classes.json` rows this diff matches (`scripts/antiphon impacted-classes --range 86cd723521..HEAD`: layering-guard, statement-budgets via `ReviewTriggerDispatcher.cs`, test-lane-category, test-fixture-cleanup) and the brief's batched guards (TaskPlatformGuidanceTests, the RepositoryInvariant category of both touched test projects).

## Positive controls pending for Mutation

- PC-1: `ReviewChecksGate.IsOwn` returns false: V-3 and V-6 go red (own `antiphon/review` failure holds approval).
- PC-2: `Evaluate` ignores `FailedChecksBlock`/failed state (failed -> green): V-2 and V-7 go red.
- PC-3: a missing required check judged success instead of pending: V-1 goes red.
- PC-4: `Wake` returns a reason when the state is unchanged: V-4 goes red.
- PC-5: the refresh hook in `ReviewService.RefreshAsync` removed: V-6 and V-7 time out at `AtGate`.
- PC-6: `RelevantRuns` head lookup removed: V-7 (status event with no PR number) goes red, and V-4's routing case.
- PC-7: `GitHubCodeHost.CheckRunState` treats `timed_out` as success, or the branch `checks[].context` list is not read: V-5 goes red.
- PC-8: `BotApproveAsync` keeps `ci-green` in not-checked after a green read: V-6 goes red.

Code runs `dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-15-card-2512-await-checks.md --after RED --expected-source-sha <S1 head>` (red), then `--after S2` and `--after GI` at the S2 head.
