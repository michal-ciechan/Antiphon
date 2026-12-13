# CARD-2170 — Resolve code owners at intake

**Not done.** On `origin/master` `c9089224cf46eb96d91ed902000a761e8b54ff66`, intake already reads CODEOWNERS, applies ordered catalog/fixed/extension fallbacks, and shows the source. Expanding `@org/team` through the GitHub teams API when the token allows, and the acceptance test for a refused token, are not on that tree. The card stays Backlog. The next stage is Plan for one small slice that leaves the landed fallback switch alone.

## Evidence baseline

- Fetched `origin/master` is `c9089224cf46eb96d91ed902000a761e8b54ff66`. Every path below is that tree. No build and no test run.
- `GET /api/cards/CARD-2170?boardId=8988ca03-7414-47ad-b0b6-51556c701703` (the read `scripts/antiphon card get` makes; this worktree has no published CLI, and the brief forbade a build) returned Backlog, card `c368427c-54f3-4b14-a2ff-93dbbfe34e98`, label `enhancement`, revision count 2, updated `2026-12-13T08:21:18.433578Z`. Relationships are empty. Revision 1 (`2026-11-30T18:13:51Z`, Move) recorded the external tracker closing. Revision 2 (`2026-11-30T21:00:01Z`, Reopen) recorded `External tracker reopened; superseded local completion at 2026-11-30T18:13:51.3363920Z`. The description is still the original "not built" text.
- Public GitHub issue [#75](https://github.com/michal-ciechan/Antiphon/issues/75) is open, label `status:review`. It was closed by `d64b698ccef4232017bb7b09672a4aafff2b1687` and reopened the same day for test review ("Close once it has been tested"). Later commits on the issue are `6fec095bf2444f5765946232ee205a671b890953`, `3e8ae91f94d3a6225d1efd2f023a0632e015a97d`, and merge `60053f35db74f6d4e84dc91e657928250d3e02c2`. No comment was posted.
- In-flight Antiphon project tasks (`projectId=d4ea7ae9-e769-474b-95b9-aa25fbc1303f`, status Dispatched/Working/Blocked/Queued) were 14 rows: rc cuts, Aspire probes, ingress, secret conversion, a runner-reset plan, this investigation, and an Astra check. None name `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewService.cs` (`RefreshAsync` / `RequestRoundAsync` / `DecideAsync` / `SyncThreadsAsync`), `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`, or `ReviewCheck` / `ReviewCheckParser` / `FileConventions` / `ReviewCatalogue`.
- CARD-2225 is in Review. Its owner-extension path is already on this master (`21779a7b918c8b2074396e222af86c64181442e3`).

## Acceptance

### 1. CODEOWNERS at the base SHA — met

`d64b698ccef4232017bb7b09672a4aafff2b1687` (message: intake reads CODEOWNERS at the base SHA). Locations are `.github/CODEOWNERS`, `CODEOWNERS`, `docs/CODEOWNERS` (`server/Application/Review/ReviewCodeOwners.cs:32`). The last matching rule wins (`:60-69`). `docs/*` covers only the files directly in that folder (`:108-110`), fixed by `3e8ae91f94d3a6225d1efd2f023a0632e015a97d`. Intake calls `ResolveAsync` with the pull request base SHA (`server/Application/Review/ReviewIntake.cs:93-96`) and stores teams and users on the subject (`:126-129`). A new gate's team is still `OwnerTeams.FirstOrDefault()` (`server/Application/Review/Execution/ReviewDecideSteps.cs:473`).

Tests: `The_last_matching_line_wins_and_a_line_without_owners_clears` (`tests/Antiphon.Tests/Review/ReviewCodeOwnersTests.cs:81-94`); `A_root_or_docs_CODEOWNERS_alone_is_read` and `The_first_CODEOWNERS_found_decides_even_when_it_matches_nothing` (`tests/Antiphon.Tests/Review/ReviewCodeOwnersTests.cs:495-518`, added by `6fec095bf2444f5765946232ee205a671b890953`).

### 2. Ordered fallbacks, per instance and per repo — met

`Review:Owners:Fallbacks` is tried in order after a missing or non-matching CODEOWNERS file (`server/Application/Review/ReviewCodeOwners.cs:197-216,219-225`). A repo list replaces the instance list (`server/Application/Settings/ReviewOwnerSettings.cs:14-31`). Shipped sources are `catalog` (`catalog-info.yaml` `spec.owner`), `fixed` (`Review:Owners:Repos:<owner/name>:Owners`), and `extension:<name>` (`21779a7b918c8b2074396e222af86c64181442e3`, `ReviewCodeOwners.cs:228-246`). Documented at `docs/features/012-review-engine/getting-started.md:1784-1802`.

`CODEOWNERS_wins_then_fallbacks_in_order_and_the_source_says_why` and `A_repo_fallback_order_replaces_the_instance_order` (`tests/Antiphon.Tests/Review/ReviewCodeOwnersTests.cs:431-479`). End-to-end intake of an extension fallback: `Intake_records_fallback_owners_and_their_source_on_the_run` (`tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.Owners.cs:23-114`).

The card's "for example" also names repo write/admin teams, repo admins, and requested reviewers. Those are not fallback kinds. `d64b698` and section 7.6 treat catalog, fixed, and (later) extension as the source list. Empty fallbacks say why instead of resolving an admin automatically (`ReviewCodeOwners.cs:251-252`).

### 3. Record the source and show it — met

Intake output stores `OwnersSource` (`server/Application/Review/ReviewIntake.cs:55,139,171-175`). The summary line is `Owners: … (source)` or `Owners: none (source)` (`:130`). The run DTO copies it (`server/Application/Review/ReviewDtos.cs:44`, `server/Application/Review/ReviewService.cs:3577`). The header shows `from {ownersSource}` beside chips, and `none: {source}` when the list is empty (`client/src/features/review/run/RunHeader.tsx:344-352`, `client/src/features/review/components/OwnerChips.tsx:40-44`). Bare "none resolved" remains only when no source was recorded (`OwnerChips.tsx:43`).

### 4. Expand `@org/team` when the token allows — open

`d64b698ccef4232017bb7b09672a4aafff2b1687` says "Expanding `@org/team` through the GitHub teams API is not built." The same sentence is still in the not-built list (`docs/features/012-review-engine/getting-started.md:4880`, blame `d64b698`). Stored owners stay the handle (`ReviewCodeOwners.Split`, `ReviewCodeOwners.cs:113-128`). Random assignment uses `Review:Viewers` teams (`server/Application/Review/ReviewService.cs:2959-2974`) and, since `25addb277c26d42318eb5ad75d2387101f42d025` (GitHub #235), rows already in `TeamMemberships`. That sync runs only when `TeamHome:TeamSync:Organization` is set (`server/Infrastructure/Orchestration/TeamSyncHostedService.cs:22-23,100-118`) and does not ask the token at assignment time. A refused token is not a branch in owner resolution. `AssignAsync`'s own summary still says team members come later (`ReviewService.cs:2941-2942`). Section 7.6 still says assignment counts a team only through `Review:Viewers` (`getting-started.md:1800-1802`), which is staler than the #235 lines and does not describe a refusal.

The runs list does ask `IsTeamMemberAsync` for the current viewer (`ReviewService.cs:156-201`, `server/Application/Review/ReviewTriggerSnapshot.Teams.cs:62-72`, `baf71da14379`). That answers "is this viewer in the team", cached six hours. It does not expand the handle into members.

### 5. Acceptance tests — open on the last case

Present, from `6fec095` and `d64b698`: CODEOWNERS match, no match, no file with a fallback, and nothing configured (`ReviewCodeOwnersTests.cs:414-461`); viewer-of-the-owner-team assignment that skips the author (`ReviewEndToEndApiTests.Owners.cs:134-180`).

Absent: "team expansion refused by the token." The nearest tests are a happy-path membership read (`tests/Antiphon.Tests/Review/GitHubCodeHostTests.cs:633-650`) and a thrown membership read on the runs list (`ReviewEndToEndApiTests.RunSections.cs:103-151`, CARD-2408). No test seeds `TeamMembership` and assigns a gate. No test shows a 403 from the teams API leaving the handle in place and the assignee chosen from `Review:Viewers`.

## Remaining gap

One slice. When random assignment sees an `@org/team` owner, ask the GitHub teams API if the token allows, and on refusal keep the handle and use `Review:Viewers` only. Add the refusal test the card names. Do not change `ReviewCodeOwners.ResolveFallbackAsync` (CARD-2225's extension switch at `ReviewCodeOwners.cs:205-248`) or the CODEOWNERS matcher.

Not done, noted: whether #235's already-synced `TeamMembership` rows should count as "the token allowed" without a second live call is the plan's choice; the refusal test is required either way.

## Uncertainties

- The three unused fallback examples in the card text were not treated as acceptance by `d64b698` or by section 7.6. They are not the open gap above.
- No production run was re-read. The mechanism is the source and the tests on this master, plus the issue timeline.
- `getting-started.md:42` repeats the `Review:Viewers`-only assignment sentence and also describes the runs-list membership read. It was not used as proof that point 4 is open; line 4880 and the `d64b698` message were.
