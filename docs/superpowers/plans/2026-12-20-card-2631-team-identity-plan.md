# CARD-2631 plan: queue and run-section membership use the chip team rule

Card: CARD-2631. Base: `origin/master` at `37ea06f98fdf65cff5cdab0da70d3a6fcdd42b4e` (2026-12-20). This worktree's HEAD `3cf04fa825f99e6e099717c26bb34b0ca24e6fb6` is an ancestor. `git diff 3cf04fa82 origin/master` is empty for `ReviewQueuePage.tsx`, `runSectionModel.ts`, `reviewFormat.ts`, `OwnerChips.tsx`, and the three test files this plan names, so the line numbers below are master's.

Lane: client Vitest. `GET /api/runner-defaults` (revision 2) and `GET /api/session-runners` (3 runners) were read this session. Omit `--runner` and `--platform`. No OS pin.

The defect is still present. Nothing after CARD-2532 (`a093d6c6d`) routes these two comparisons through `sameTeam`.

## Ground truth

| Card says | Code on `37ea06f98` | Status |
|---|---|---|
| Queue membership is a raw `includes` | `client/src/features/review/ReviewQueuePage.tsx:93`: `gate.teamKey !== null && viewer.teams.includes(gate.teamKey)`. That flag is `notMeAllowed` at `:94` and disables Not me at `:172`. | Gap. This plan. |
| `teamMatches` takes the last path segment and does not trim or fold whitespace | `client/src/features/review/runs/runSectionModel.ts:57-65`. `same` strips one leading `@` and lower-cases. No `trim`, no whitespace-to-`-`. The fallback at `:114` calls it only when `run.viewerTeams` is null and `viewer.teams` is non-empty. | Gap. This plan. |
| The shared rule is only used by the chips | `reviewFormat.ts:152-166` `teamIdentity` / `sameTeam` (trim, one leading `@`, lower case, whitespace runs to `-`, bare slug versus `org/slug`). The only production caller is `OwnerChips.tsx:73`. | Rule exists. Callers are the gap. |
| Live runs list | `ReviewService.SetViewerTeamsAsync` (`ReviewService.cs:191-229`) sets `ViewerTeams` on every runs-list summary that waits on a person and has a team owner. `sectionRuns` then uses that list and does not call `teamMatches`. The server match lower-cases and takes a last segment; `NormalizeTeam` (`ReviewTriggerSnapshot.Teams.cs:284-289`) returns null when a part is not `org/slug` of letters, digits, `-` and `_`. "Payments Core" does not match configured `payments-core` there. | Live section placement is the server's. Out of this slice (D-5). |
| Not me is server-enforced team membership | `PassAsync` (`ReviewService.cs:3789-3806`) records the pass for `viewer.Login`. It does not compare teams. `POST /api/review-gates/{id}/pass` is `AllowRepositoryReview`. | The button is an affordance. Changing it does not grant a new server right. |

`fakeReviewApi.ts:1174` repeats the raw `includes` for the fake Mine/Teams filter. Page witnesses stub `/api/review-queue`, so that line is not on the path (D-3).

## Root cause

`ReviewQueuePage.tsx:93` and `runSectionModel.ts:61-65` each keep a private comparison. `sameTeam` already implements the chip rule. A display name (`Payments Core`), surrounding whitespace, or `@acme/payments-core` versus `payments-core` fails `includes`. `teamMatches('Payments Core', 'payments-core')` and `teamMatches('  @org/platform ', 'platform')` are false. `teamMatches('platform', '@org/platform')` is false while `sameTeam` is true, so the fallback still disagrees with the chips in that direction.

## Decisions

- **D-1 (recommended): the queue calls `sameTeam`.** `inTeam` becomes `gate.teamKey !== null && viewer.teams.some((t) => sameTeam(t, gate.teamKey))`. Add `sameTeam` to the existing `reviewFormat` import (`ReviewQueuePage.tsx:31`). `notMeAllowed` stays `mine || (assignee is null && inTeam)`. Chip text and the disabled reason stay raw.
  - *Rejected:* a new normaliser. `teamIdentity` / `sameTeam` are the shared rule.
  - *Rejected:* a server check inside `PassAsync`. That would be a new authorization policy. Today any repository-review viewer can pass.
- **D-2 (recommended): `teamMatches` returns `sameTeam`.** Replace the body with `return sameTeam(owner, viewerTeam)` and import `sameTeam` from `../reviewFormat`. Update the comment at `:60`. Leave the login `same` helper (`:57-58`) alone.
  - *Rejected:* `teamIdentity` plus the old last-segment test. That adds trim and whitespace folding and still returns false for `teamMatches('platform', '@org/platform')`, so the fallback keeps a second rule.
- **D-3 (recommended): one new test file. Do not edit `OwnerChips.tsx` or `fakeReviewApi.ts`. `reviewFormat.ts` changes only by the blank guard below.**
  - *Amended (repair task fdf2d1fb, round-1 Review eeb10dc0 B-1):* `sameTeam` returns false when either normalized identity is empty: `if (!x || !y) return false` after `teamIdentity`. `''`, `'   '` and `'@'` normalize to `''`, so two blank ids never name the same team, and `''` never matches `'acme/'` through the `endsWith('/' + x)` branch. Without the guard, routing `teamMatches` through `sameTeam` made `teamMatches('', '')` true where the old `same` helper rejected empty values, and the queue enabled Not me for a `'   '` gate team against a viewer team `''`. As a side effect, OwnerChips no longer hides a blank owner chip as the gate team.
  - *Rejected:* teaching the fake filter the same rule. The queue witness stubs the HTTP queue. The fake is stories and tests.
- **D-4 (recommended): one slice, two commits.** Commit the failing tests, run CP-1, then commit the two call sites and run CP-2.
  - *Rejected:* tests that start green. The brief requires red before green.
- **D-5 (recommended): do not change `SetViewerTeamsAsync` or `NormalizeTeam`.** The card names the two client comparisons. The live runs list follows `ViewerTeams` whenever the server sets it, so this slice does not move production section placement for a viewer who has configured teams. A display-name owner can still land outside "my teams" on that server path. That is a follow-up, not this slice.
  - *Rejected:* folding display names on the server here. That is a second identity used for section membership and team-member lookup, and it is a larger change than the two call sites.

## Slice

### S1, commit 1 (red)

New `client/src/features/review/C2631TeamMembership.test.tsx`. Eight `it` calls, no `it.each`. Production code unchanged, so the file typechecks and lints, and fails on assertions.

Helpers, redeclared in the file (do not export them from `QueueRowOwners.test.tsx` or `runSectionModel.test.ts`):

- A local `run(id, teams: string[])` with `status: 'AtGate'`, `waitingOn: 'Humans'`, `subject.authorLogin: 'dana'`, `subject.owners` those team names as `kind: 'Team'`, and no `viewerTeams`. Shape as `runSectionModel.test.ts:19-33`.
- `renderQueue(teams, teamKey)` as `QueueRowOwners.test.tsx:85-97`, with two changes: `/api/review-me` returns `{ login: 'lee', displayName: 'Lee', teams }`, and the edited gate sets `assigneeLogin: null`, `assigneeDisplayName: null`, `status: 'Unassigned'`, `teamKey`. Run 612's author is `asmith`, so Lee is not the author and Not me renders. Oracle: `within(row).getByRole('button', { name: 'Not me' })`.

| Id | Test | Assertion, which fails on `37ea06f98` |
|---|---|---|
| V-1 | `C2631_teamMatches_display_name_matches_slug` | `teamMatches('Payments Core', 'payments-core')` is true |
| V-2 | `C2631_teamMatches_folds_surrounding_whitespace` | `teamMatches('  @org/platform ', 'platform')` is true |
| V-3 | `C2631_teamMatches_bare_owner_matches_an_org_viewer_team` | `teamMatches('platform', '@org/platform')` is true |
| V-4 | `C2631_section_fallback_puts_a_display_name_owner_with_the_viewer` | `sectionRuns([run('a', ['Payments Core'])], { login: 'lee', teams: ['payments-core'] })` has `teams` `['Payments Core']` and `otherTeams` `[]` |
| V-5 | `C2631_queue_not_me_enables_for_a_display_name` | `renderQueue(['Payments Core'], 'payments-core')` button is enabled |
| V-6 | `C2631_queue_not_me_enables_when_the_gate_team_has_whitespace` | `renderQueue(['payments-core'], ' payments-core ')` button is enabled |
| V-7 | `C2631_queue_not_me_enables_for_an_org_qualified_gate` | `renderQueue(['payments-core'], '@acme/payments-core')` button is enabled |
| V-8 | `C2631_different_teams_stay_apart` | Already true. `teamMatches('payments-core', 'payments-core-eu')` is false. `teamMatches('@acme/payments', '@other/payments')` is false. `renderQueue(['payments-core'], 'payments-core-eu')` button is disabled and its `title` is `Not in your team`. |
| V-9 | `C2631_blank_team_ids_never_match` | Repair S2 (B-1). Fails on `874ca0826`. `teamMatches` is false both ways for `('', '')`, `('   ', '')`, `('@', '')`, `('', 'acme/')` and `('@', '   ')`. `renderQueue([''], '   ')` button is disabled and its `title` is `Not in your team`. |

Commit: `CARD-2631 S1 red: queue and teamMatches witnesses for sameTeam`. Then CP-1.

### S1, commit 2 (green)

- `ReviewQueuePage.tsx:31,93` per D-1.
- `runSectionModel.ts:60-65` per D-2. `sectionRuns` `:114` stays a call to `teamMatches`.

Commit: `CARD-2631 S1 green: queue Not me and teamMatches use sameTeam`. Then CP-2.

### S2, repair (round-1 Review B-1)

- Commit 1 (red): V-9 in `C2631TeamMembership.test.tsx`. Then CP-3.
- Commit 2 (green): the blank guard in `sameTeam` per amended D-3. Then CP-2.

## Existing tests affected

None by contract: no migration, public DTO or route, operation label, remote script function, or statement budget. Impacted-classes table (CARD-1782): none.

These stay green and run in CP-2, unchanged: `runSectionModel.test.ts` (12), `QueueRowOwners.test.tsx` (10), `C2532TeamIdentity.test.tsx` (5). The existing `teamMatches` test (`matches a full or short team name, with or without @`) stays true under `sameTeam`.

## Performance budget

Per [docs/testing-and-build.md](../../testing-and-build.md#performance-standards) and [docs/test-performance-standards.md](../../test-performance-standards.md). No new measurement this session. Proxy: CARD-2532's client budget, a warm single-file `test-client` at 16.8 s (2026-10-21) and CARD-2440's cold typecheck plus lint at 95 s (`ade0867cf`). This row is the same shape: one Vitest process, no DB, no AppHost, no extra CLI per test.

| Batch | Budget | Phases |
|---|---|---|
| CP-1, one new file, 8 tests | 8 min, about 2x a cold 4 min proxy | typecheck plus lint 95 s cold or about 12 s warm, transform under 15 s, three queue renders under 2 s each, pure cases under 50 ms, cleanup under 5 s |
| CP-2, four files, 35 tests | 6 min when the client cache is warm, 8 min cap | same phases; the extra files add renders already paid by those suites |

No sleeps. Do not raise the Vitest 20 s timeout. No row over 30 min. Record SHA, host, and verbose output under the checkpoint run's ignored evidence. `test-client` does not take a build slot; the checkpoint row does. One row, one lease.

### Cost

Ordinary Code floor is 14 minutes (8 + 6). `--expect-about` is that floor plus about 25 minutes of authoring: 40.

### Checkpoints

Closed list. One invocation per row, after that commit:

`scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-20-card-2631-team-identity-plan.md --rows CP-n --expected-source-sha <that commit>`

Wait while the exit is 75. Exit 4 means the row did not run.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | n/a | c2631-red | `pwsh -NoProfile -File scripts/test-client.ps1 src/features/review/C2631TeamMembership.test.tsx --reporter=verbose` | V-1..V-8 | 8 tests: V-1..V-7 failed on assertions, V-8 passed, 0 skipped; typecheck and lint clean; test-client exit non-zero | n/a | 8 |
| CP-2 | S2-green | n/a | c2631-green | `pwsh -NoProfile -File scripts/test-client.ps1 src/features/review/C2631TeamMembership.test.tsx src/features/review/runs/runSectionModel.test.ts src/features/review/QueueRowOwners.test.tsx src/features/review/components/C2532TeamIdentity.test.tsx --reporter=verbose` | V-1..V-9, existing teamMatches, GH287, C2532 | 36 passed (9 + 12 + 10 + 5), 0 failed, 0 skipped | n/a | 6 |
| CP-3 | S2-red | n/a | c2631-repair-red | `pwsh -NoProfile -File scripts/test-client.ps1 src/features/review/C2631TeamMembership.test.tsx --reporter=verbose` | V-9 red, V-1..V-8 | 9 tests: V-9 failed on an assertion, V-1..V-8 passed, 0 skipped; typecheck and lint clean; test-client exit non-zero | n/a | 8 |

Code amendment (task c5b84ca6): the row commands were `scripts/antiphon test-client ...`. On a Windows host the checkpoint tool starts a command row through cmd.exe, which cannot resolve `scripts/antiphon` (run 20261220-041634-9192: `'scripts' is not recognized`, exit 1, no tests executed). The rows now use the platform-neutral launcher `pwsh -NoProfile -File scripts/test-client.ps1` with the same files and flags.

CP-1's non-zero exit is the expected red. Do not edit the tests to make CP-1 exit 0. Run CP-2 only after the green commit. The checkpoint tool records CP-1 as a failed row; the Code report quotes this Expect and the CHECKPOINT line.

## Verification design

### Proves it works now

- V-1: display name versus slug on `teamMatches` | unit | CP-2 `C2631_teamMatches_display_name_matches_slug`
- V-2: surrounding whitespace | unit | CP-2 `C2631_teamMatches_folds_surrounding_whitespace`
- V-3: bare owner versus org-qualified viewer team (forces `sameTeam`, not last-segment-after-fold) | unit | CP-2 `C2631_teamMatches_bare_owner_matches_an_org_viewer_team`
- V-4: `sectionRuns` fallback uses that result | unit | CP-2 `C2631_section_fallback_puts_a_display_name_owner_with_the_viewer`
- V-5: queue Not me for a display-name team | component | CP-2 `C2631_queue_not_me_enables_for_a_display_name`
- V-6: queue Not me when `teamKey` has surrounding whitespace | component | CP-2 `C2631_queue_not_me_enables_when_the_gate_team_has_whitespace`
- V-7: queue Not me for `@acme/payments-core` versus `payments-core` | component | CP-2 `C2631_queue_not_me_enables_for_an_org_qualified_gate`

### Guards the regression

- V-8: a different slug stays disabled, and two org-qualified names with the same last segment stay different | CP-2 `C2631_different_teams_stay_apart`
- V-9: blank team ids (empty, whitespace, a bare `@`) never match each other or `org/`, in `teamMatches` and in the queue Not me | CP-3 red, CP-2 `C2631_blank_team_ids_never_match`
- Existing `teamMatches` short-name cases, GH287 queue rows, and the C2532 chip table | CP-2, the three existing files

V-8 passes on today's code. It is the guard, not a witness of the missing behavior. A matcher that enables every non-null `teamKey`, or that compares last segments of both sides, fails it.

### Positive controls

Mutate only the two lines this slice adds. Do not mutate `sameTeam`; CARD-2532 already covers that function. One Vitest `-t` at a time, then restore.

- PC-1: put the old `teamMatches` body back. V-1, V-2, V-3, and V-4 fail.
- PC-2: restore `viewer.teams.includes(gate.teamKey)`. V-5, V-6, and V-7 fail.
- PC-3: compare `teamIdentity` strings only, in the queue `some`. V-5 and V-6 stay green. V-7 fails.
- PC-4: remove the blank guard `if (!x || !y) return false` from `sameTeam`. V-9 fails.

### Out of scope

- `SetViewerTeamsAsync` and `NormalizeTeam` (D-5).
- `PassAsync` team enforcement (D-1).
- `fakeReviewApi.ts:1174` (D-3).
- `OwnerChips`, chip text, author actions, and the assigned-to-someone-else branch of `notMeAllowed`.
- Login comparison in `runSectionModel.ts` `same`.
- E2E. No new route.

## Risks

- **Authorization (affordance only).** Not me becomes enabled when `sameTeam` says the viewer is on the gate team, including a display name, surrounding whitespace, and a bare slug versus `org/slug`. `PassAsync` already accepts the post from any repository-review viewer, so this does not add a server capability. It can offer the button in cases where the old `includes` hid it. V-8 keeps a different team disabled.
- **Display grouping on the fallback only.** `teamMatches('platform', '@org/platform')` becomes true. Production runs that carry `viewerTeams` do not use this function (ground-truth table). The live display-name gap on the server path remains.
- Data integrity, availability, custody, secrets: none. No session waits for input. No second check of an owned path (CARD-2590).
