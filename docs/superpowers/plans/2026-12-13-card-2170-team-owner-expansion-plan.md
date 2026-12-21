# CARD-2170 — expand an owner team when the token allows

Plan date: 2026-12-13. Card CARD-2170 (Antiphon board, GitHub #75). Stage: Plan, with verification folded in (the brief asked for a closed `### Checkpoints` table, the refusal test as a named method, and mutation recipes).

One product slice, two commits: the red witness, then the assignment change. `scripts/antiphon card get CARD-2170 --board Antiphon` on this run still shows Backlog, importance High, two revisions, external #75. The description is still the original "not built" text. Wanted item 4 is this slice: expand `@org/team` through the GitHub teams API when the token allows; otherwise keep the handle and use `Review:Viewers`. Wanted item 5's missing case is the token-refusal test. Items 1–3 are already on master (the investigate note). Ground truth was read on `origin/master` `e7d2d87789872a8c7701d4647deb06459d6095c2`. That tip is the same commit as this branch. The investigate note `17de53faabc41899a7f317753f93cac31cb00b76` (branch `feat/card-task-335cc002`) was written against `c9089224cf46eb96d91ed902000a761e8b54ff66`. `git diff` of that commit to this master changes none of `ReviewService.cs`, `ReviewCodeOwners.cs`, or `ReviewEndToEndApiTests.Owners.cs`. The getting-started diff in between is the CARD-2225 identity resolver and layer-lock wording. It does not describe team expansion. Points 1–3 of that note remain met. Points 4 and 5 remain open.

No input-waiting session is added. Nothing here changes what releases a session. No `--runner` and no `--platform`. The checkpoint lane is the existing Integration class on `tests/Antiphon.Tests`.

## Decisions

- **D-1. A synced `TeamMembership` row is not "the token allowed."** Random assignment of an `@org/team` owner (`ReviewTriggerSnapshot.NormalizeTeam` accepts it) calls `ICodeHost.ListTeamMembersAsync` when `CanReadTeamMembership` is true. Only a returned list expands that team. `Synced == true` with no override is not added before the call and is not unioned with the list. `OverrideInclude` and `OverrideExclude` are not applied on this path either. They stay on the queue's viewer membership (GitHub #235, design 12), which this slice does not change.
  Rejected: treating any effective row as success and skipping the live call. A revoked token would keep assigning from the snapshot and would never take the refusal path. Rejected: on refusal, falling back to those rows. That expands after a refused call. Rejected: on success, unioning the rows with the list. A person who left the team would stay eligible.
- **D-2. Refusal and failure use the viewer pool. An empty list does not.** For one `@org/team`:
  - A non-null list is success. Those logins are the team's pool. An empty list is a successful read of nobody, so `Review:Viewers` of that team are not added.
  - `null` (the interface default, `ICodeHost.cs` lines 33–35), `CanReadTeamMembership == false`, `CodeHostRouter.Resolve` throwing `CodeHostException` or `InvalidOperationException`, and any `CodeHostException` from the list call are not success. GitHub maps 401 and 403 to `CodeHostFailureKind.Rejected` and a spent 403 or 429 to `RateLimited` (`GitHubCodeHost.cs` lines 1492–1497). Transport failures and timeouts are already `CodeHostException` (`Unavailable`). All of those kinds, including `NotFound` and `Unsupported`, take the viewer pool.
  - The viewer pool is `Review:Viewers` whose `Teams` contain that owner team, matched the way `AssignAsync` matches them today (`ReviewService.cs` lines 2967–2969): trim a leading `@`, ordinal ignore case.
  - The run's stored owner handle is not removed or rewritten. Intake still records `@org/team`.
  - User owners stay eligible on every path. The author and anyone who passed stay excluded, including when the API lists them. A passed login is the gate's `Passes` set, as today.
  - When nobody remains, the existing `ConflictException` (`review_no_eligible_reviewer`) is the result. That is the loud empty outcome. The call still returns no assignee and does not clear the gate.
  - `OperationCanceledException` while the request token is cancelled propagates. It is not a viewer fallback.
  - Log a warning with the team slug and the exception, the same shape as `SetViewerTeamsAsync` (`ReviewService.cs` lines 193–196). Do not log a token.
  Rejected: treating an empty list as refusal (a token that worked would still assign configured viewers who are not members). Rejected: failing the HTTP assign with 500 on a 403 (the card says to pick from `Review:Viewers`). Rejected: catching cancellation and assigning anyway.
- **D-3. A team token that is not `org/slug` is not asked.** `NormalizeTeam` returns null for `@payments` and for any other shape. That token keeps today's rule: matching `Review:Viewers` plus effective `TeamMembership` rows for its slug (`IsEffective`: include override, or synced with no exclude). There is no teams call to accept or refuse. Catalog owners stay on that rule.
  Rejected: dropping #235 for every owner token so that only a live list can add a member. Catalog teams have no org to ask.
- **D-4. Each owner team is independent.** One refused `@org/team` contributes its viewer pool only. Another team on the same subject whose list succeeds contributes that list only. A non-`org/slug` token uses D-3. User owners are added once. Explicit `{ login }` does not call the teams API and does not change.
- **D-5. The fallback switch stays.** Do not edit `ReviewCodeOwners.ResolveFallbackAsync` (`ReviewCodeOwners.cs` lines 197–259) or the CODEOWNERS matcher. CARD-2225 owns that method. S2 landed in `fd63f2c178`; S3 is still outstanding. `git diff` of `ReviewCodeOwners.cs` for this card is empty. Do not change `SetViewerTeamsAsync`, `TeamSyncHostedService`, ask recipients, or `Team.AutoAssign` / `TeamMembership.AutoAssign` (design 12; `AssignAsync` does not read them today).
  Rejected: expanding members inside owner resolution. The stored handle would change, and the edit would land in CARD-2225's method.
- **D-6. The new private method sits on `ReviewService`, next to `AssignAsync`.** `CodeHostRouter` is already a constructor parameter (`ReviewService.cs` line 36). No new type, project, or interface method. The scripted host gains a test hook only.
  Rejected: a new application service. One caller, the existing `ListTeamMembersAsync` seam.

## Ground truth

| What the card still needs | What `origin/master` `e7d2d877` does |
|---|---|
| On random assign, expand `@org/team` through the teams API when the token allows | `AssignAsync` (`ReviewService.cs` lines 2944–2978) never calls `ListTeamMembersAsync`. Its summary still says team members come later (lines 2940–2942). Candidates are user owners, `Review:Viewers` whose teams match, and effective `TeamMembership` rows (lines 2959–2974). |
| When the token refuses, keep the handle and pick from `Review:Viewers` | A 401/403 is not a branch. The handle already stays, because assign does not rewrite `OwnerTeams`. The pick still includes synced rows, so a refusal cannot select the viewer pool alone. |
| The token-refusal acceptance test | Absent. The nearest assign test is `Assign_at_random_picks_a_viewer_of_the_owner_team_and_never_the_author` (`ReviewEndToEndApiTests.Owners.cs` lines 139–180): capability stays false, no membership row, no list call. `C2408_A_thrown_team_membership_read_keeps_the_every_owner_team_fallback` throws from `IsTeamMemberAsync` on the runs list, not from a member list on assign. |
| CODEOWNERS, ordered fallbacks, and the recorded source | Met, per the investigate note. Unchanged on this master. `ResolveFallbackAsync` is out of scope (D-5). |

`GitHubCodeHost.ListTeamMembersAsync` (`GitHubCodeHost.cs` lines 212–238) already lists `orgs/{org}/teams/{slug}/members`. `TeamSyncHostedService.SyncOnceAsync` (lines 112–118) uses it when `TeamHome:TeamSync:Organization` is set. That sync is not an assignment-time read. `ScriptedCodeHost` does not implement `ListTeamMembersAsync`, so the interface default returns null. Its `CanReadTeamMembership` stays false (`ReviewEndToEndFakes.cs` lines 20–23). `TeamMembership.TeamKey` is the slug (`Team.cs` lines 40–46), which is what the current query compares.

Existing tests affected: the two new methods below, and the existing assign method as a regression (capability false, no rows, still picks the non-author viewer). No migration, public DTO, route, operation label, remote-script function, or statement budget. Impacted-classes (CARD-1782): none. `tests/impacted-classes.json` has no `ReviewService` or `ReviewEndToEndApiTests` glob.

Not structural. The call uses `ICodeHost.ListTeamMembersAsync`, which already exists. No new project and no layer crossing. Preserved: explicit login, intake's stored owners, the runs-list membership read, and the capability-false viewer pick the existing test covers.

## Slices

### S1 — red witness, committed before the fix

Production `AssignAsync` stays as it is. The witness has to compile and fail on an assertion.

- `tests/Antiphon.Tests/Review/ReviewEndToEndFakes.cs`. On `ScriptedCodeHost`, add `TeamListCalls` (public get, private set), `TeamListFailure` (`Exception`), `TeamList` (`Func<string, string, IReadOnlyList<CodeHostTeamMember>?>`), `ResetTeamList()`, and an implementation of `ListTeamMembersAsync`. The method increments `TeamListCalls`, throws `TeamListFailure` when set, otherwise returns `TeamList` or null. Null with no failure matches today's default. `ResetAsync` in `ReviewEndToEndApiTests.cs` calls `ResetTeamList()`. Do not reset `Capabilities` there; other tests restore that themselves.
- `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.Owners.cs`. Two methods. Follow the existing assign test: `Decisions.Offline = true`, fixed fallback `["@acme/<slug>"]`, mutate `settings.Owners` and `settings.Viewers` on the live options object, restore both plus `Capabilities` and `ResetTeamList()` in `finally`. PR numbers 21741–21744 (21701 and 21702 are already opened on this shared host). `RefuseReusedNumbers` is on.

**`A_refused_team_list_keeps_the_owner_handle_and_picks_a_viewer`** (the named refusal test).

- Phase A, PR 21741, owner `@acme/refuse-team`, author `dana`. Viewers: `erin` on `acme/refuse-team`. No `TeamMembership` row. `CanReadTeamMembership = true`. `TeamListFailure = new CodeHostException(CodeHostFailureKind.Rejected, "team list refused")`. One `POST /api/review-gates/{id}/assign` with `{}`.
  - First assertion, and the one that fails on this master: the call delta is 1. Received 0, because `AssignAsync` never calls the hook. `Shouldly` stops there. Do not assert the assignee before the call count: today the only candidate is `erin`, so that assertion would pass.
  - After the count, on the green commit: status 200, `assigneeLogin` is `erin`, and `GET /api/review-runs/{id}` `subject.owners` is exactly `[("Team", "@acme/refuse-team")]`.
- Phase B, PR 21742, same owner shape `@acme/fail-team`, author `dana`. Viewers: `dana` only, on that team. Insert one `TeamMembership` through `AppDbContext` (`Id`, `TeamKey = "fail-team"`, `Login = "frank"`, `Synced = true`, `Override = null`, `Role = "member"`, `CreatedAt` and `UpdatedAt` set) and delete that id in `finally`. `TeamListFailure` is `CodeHostException(CodeHostFailureKind.Unavailable, "team list failed")`. Capability stays true.
  - Green: status 409, body contains `review_no_eligible_reviewer`, the call delta is 1, and the run's owners are still `[("Team", "@acme/fail-team")]`. Frank is not the assignee. This is deterministic: the current query would return 200 `frank`. It is not reached on the red commit, because phase A fails first.

**`An_allowed_team_list_picks_a_member_the_viewers_list_does_not_name`.**

- Phase A, PR 21743, owner `@acme/allow-team`, author `dana`. Viewer `erin` on that team. No membership row. Capability true. `TeamList` returns one member, `gail` / `member`. No failure.
  - First failing assertion on this master: status 200 and `assigneeLogin` is `gail`. Received `erin` (she is the only candidate today). Assert that before the call count.
  - Then the call delta is 1, and owners stay `[("Team", "@acme/allow-team")]`.
- Phase B, PR 21744, owner `@acme/empty-team`, same viewer `erin`. `TeamList` returns an empty list, not null.
  - Green: 409 `review_no_eligible_reviewer`, call delta 1, owners still the team. Not reached on the red commit.

A red commit whose row exits 0 is a stub. The red witness is exit 1, both methods failed, on the two assertions named above.

### S2 — the assignment change

- `server/Application/Review/ReviewService.cs`. Replace the candidate block in `AssignAsync` (lines 2958–2975) and the summary comment (lines 2940–2942) with D-1 through D-4. One private method next to `AssignAsync`. Do not edit `ReviewCodeOwners.cs`.
- Docs, in the same commit:
  - `docs/features/012-review-engine/getting-started.md` line 42. Replace the sentence that says assign counts a team owner only through `Review:Viewers`. Say that an `@org/team` is listed when the host can, an empty list adds nobody from that team, and a refused or failed list keeps the handle and uses `Review:Viewers`. A team token without an org stays on viewers plus effective membership rows.
  - Same file, section 7.6, the assign paragraph at lines 1804–1806. Same rule, including user owners, the author, passes, and `review_no_eligible_reviewer`.
  - Same file, the not-built bullet at line 4893. Delete the expansion clause. Leave `Gate queues by team.` This slice does not change `GetQueueAsync`.
  - `docs/features/012-review-engine/api.md` line 459 and `docs/antiphon-api.md` line 1627. The route body stays `{ login? }`. The omit sentence names the list-or-viewers rule instead of "an eligible user code owner" only.

Touch no other production file.

## Verification design

- **V-1.** `A_refused_team_list_keeps_the_owner_handle_and_picks_a_viewer`. Red assertion: list-call delta 1, received 0. Green: phase A assigns `erin` and keeps `@acme/refuse-team`; phase B returns 409 `review_no_eligible_reviewer` and does not assign `frank`.
- **V-2.** `An_allowed_team_list_picks_a_member_the_viewers_list_does_not_name`. Red assertion: `assigneeLogin` is `gail`, received `erin`. Green: phase A assigns `gail` and keeps the handle; phase B's empty list returns 409 and does not assign `erin`.
- **R-1.** `Assign_at_random_picks_a_viewer_of_the_owner_team_and_never_the_author` stays green. Capability remains false, so D-2 does not call, and the only non-author viewer is still `erin`.

No `[Arguments]` rows. The four new PR numbers and the three method names were checked on this tree: the names are unused, and each `*` operand names one method. `Assign_at_random_picks_a_viewer_of_the_owner_team_and_never_the_author` has no longer sibling. TUnit 1.44 rejects a slash inside a parenthesized expression, so the class stays outside the parentheses.

Closed list. One build and one filter per row. Run each row once through `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-13-card-2170-team-owner-expansion-plan.md --expected-source-sha <committed HEAD> --rows CP-n`, after that row's `After` commit. CP-1 runs at the S1 commit only. Exit 1 is the witness. Re-running it at the S2 SHA would go green and would no longer match this Expect. A CP-2 failure is fixed and CP-2 is re-run. Review's green receipt is CP-2. Start a row only when that host's one-minute load is under the build-admission line in `docs/testing-and-build.md`. The checkpoint tool adds `UseAppHost=false` on Linux. Do not pass `-o`, `--output`, or `OutputPath`.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2170-red/` | c2170-assign-red | `/*/*/ReviewEndToEndApiTests/(A_refused_team_list_keeps_the_owner_handle_and_picks_a_viewer*)|(An_allowed_team_list_picks_a_member_the_viewers_list_does_not_name*)` | V-1, V-2 | 2 executed, 0 passed, 2 failed, 0 skipped, exit 1; refusal call delta received 0; allow assignee received erin | 2 | 12 | true |
| CP-2 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2170-green/` | c2170-assign-green | `/*/*/ReviewEndToEndApiTests/(A_refused_team_list_keeps_the_owner_handle_and_picks_a_viewer*)|(An_allowed_team_list_picks_a_member_the_viewers_list_does_not_name*)|(Assign_at_random_picks_a_viewer_of_the_owner_team_and_never_the_author*)` | V-1, V-2, R-1 | 3 executed, 3 passed, 0 failed, 0 skipped, exit 0 | 3 | 14 | true |

`Min` is the TUnit executed-test count (one result per method, no arguments). `EstimatedMinutes` is wall clock. The rows do not share a build: they are different commits.

### Cost

Ordinary floor is 12 + 14 = 26 minutes. No row, selection, or run is over 30 minutes. No Debug task unless a row's wall exceeds 30 minutes.

## Performance budget

Selection is the two rows above. Category: Integration, project `tests/Antiphon.Tests`. No messaging, pty, or git-operations project. No downstream batch beyond this server change and these tests.

This dispatch did not measure a p95. The figures are provisional. The nearest shape is CARD-2184 CP-4 (12 minutes, one `ReviewEndToEndApiTests` method, its own build) and CARD-2225 CP-2 (5 minutes, one method of this class, build reused). CP-1 pays one `Antiphon.Tests` build plus two methods. CP-2 pays a second build, because the server change invalidates the red output, plus the same two methods and the existing assign method. The build is most of each row. The collection plan is the first CP-1 TRX: record per-test duration there. If that wall exceeds 12 minutes, report the measured minutes in the Code report. Do not raise the column to absorb a hang, and do not add a retry.

Phases, once per row, not per test: build-slot wait (printed on the CHECKPOINT line, not part of the 26 minute floor), compile, the assembly `TestDbFixture` container (once for the filtered run), one `AntiphonWebAppFactory` boot. The class fixture is `[ClassDataSource<Factory>(Shared = SharedType.PerClass)]` (`ReviewEndToEndApiTests.cs` line 27). The factory clones one schema (~100–300 ms, `AntiphonWebAppFactory` lines 41–59) and boots one host. `[Before(Test)] ResetAsync` clears caches and the new team-list hook. It does not boot another host. The new tests must not construct a factory. Each phase uses `Decisions.Offline = true` and `WaitForGateAsync`, the same path as the existing assign test. No GitHub HTTP. Postgres is the test container. The scripted host is in-process.

No new `[Timeout]`. The wait helper's `StepTimeout` stays 60 seconds (`ReviewEndToEndApiTests.cs` line 30). An offline walk to the merge gate is well under 30 seconds; 60 seconds is already more than twice that. A per-method override is refused. The importer's row deadline stays the tool floor (`EstimatedMinutes` 12 and 14 stay under the 15 minute advisory). Slot wait is separate from that floor.

`[NotInParallel("ReviewEndToEnd")]` stays. Both rows are `Serial` so nothing else builds beside them. R10: no process start per test, no real CLI, no assertion on wall-clock speed. The single assign per phase is deterministic (one candidate, or a 409), so the tests do not loop.

Recording: the row's `report.json`, `run.trx`, and CHECKPOINT line. Per-test duration comes from that TRX. Fixture and container time are unknown until the row records them; do not write them as zero.

## Mutation recipes

SourceLanding, after Review. Not part of the checkpoint table. All three controls edit `ReviewService.AssignAsync` (or the private method it calls). They touch one file, so they run one at a time, restored between them. Do not edit `ReviewCodeOwners.ResolveFallbackAsync`. Each red and each green is a fresh build through the slot, then:

`scripts/antiphon build-slot --label <pc> -- dotnet run --project tests/Antiphon.Tests -p:UseAppHost=false -- --treenode-filter '/*/*/ReviewEndToEndApiTests/<ExactMethod>'`

A compile error, a fixture throw, or zero executed tests is not a positive-control red. Baseline and restored: exit 0, executed 1, passed 1, failed 0. Mutant: exit 1, executed 1, passed 0, failed 1, and the failed assertion is the one named here.

- **PC-1, refusal still uses synced rows.** On the `CodeHostException` path, also add effective `TeamMembership` logins for that slug (the query at `ReviewService.cs` lines 2963–2966). Filter: `A_refused_team_list_keeps_the_owner_handle_and_picks_a_viewer`. Phase A can still assign `erin`. Phase B then returns 200 `frank` instead of 409. The failed assertion is the 409. Restore. Green: phase B is 409, exit 0.
- **PC-2, a successful list is ignored.** Treat a non-null list as the viewer pool and do not add its logins. Filter: `An_allowed_team_list_picks_a_member_the_viewers_list_does_not_name`. Red: `assigneeLogin` received `erin`, expected `gail`. Restore. Green: received `gail`, exit 0.
- **PC-3, a refusal drops the handle.** After the viewer assignee is chosen, clear the subject's `OwnerTeams` and save. Filter: the refusal method. Red: `subject.owners` is no longer `[("Team", "@acme/refuse-team")]`. The assignee can still be `erin`. Restore. Green: the team handle remains, exit 0.
