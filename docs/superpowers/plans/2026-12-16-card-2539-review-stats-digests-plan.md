# CARD-2539 (GitHub #298): review stats digests and stats pages

Base `c7412c7d61ae3929354eb434267f96bfd49ea184` (task branch start; origin/master `bcce4d420f` at dispatch has no #298 change).

## Change

Scheduled daily and weekly team and personal review stats (volume, speed, quality, cost, hot spots, people) with the change from the
previous period, delivered as the #284 chasers deliver, with team and personal stats pages. Owner doc:
`docs/features/012-review-engine/stats-digests.md`.

- `server/Application/Review/Stats/ReviewStats.cs`: the pure rules: config (typed schedules, CARD-0057 D2; org/team layer merge),
  `Problems`, a period's numbers from the #276 cost report's runs plus `ReviewStatsData`, the page link and the message.
- `server/Application/Interfaces/IReviewStatsStore.cs`, `server/Infrastructure/Data/ReviewStatsStore.cs`: findings, gates (with their
  run), first-round end, bot approval time (`Summary` starts `Approved `, as `ReviewHeadRunQueries`), verifier drops (jsonb
  `verified`+`dropped` keys), and the participants of a window.
- `server/Application/Review/Stats/ReviewStatsService.cs`: page reads (viewer scope), the tick (every 5 minutes, 90-minute grace, state
  in `ReviewChaserStates` kinds `stats-tw|td|pw|pd`), the preview and the `review.stats.digest` event. Delivery reuses
  `ReviewChaserService` (two public wrappers added).
- `server/Api/Endpoints/ReviewStatsEndpoints.cs`: `GET /api/review-stats/teams/{org}/{team}`, `GET /api/review-stats/people/{login}`,
  `GET /api/review-stats-digests/preview`.
- `Review:Policy:StatsDigests` settings and validator line; `AskPreference.StatsDigests` (`bool?`) with migration
  `20261216005453_AddStatsDigestPreference` (expand: one nullable column; sorts after master's `20261216001500`); ask preference DTO and
  update request.
- Client: `api/reviewStats.ts`, `features/review/stats/ReviewStatsPage.tsx` (routes `reviews/stats/teams/:org/:team`,
  `reviews/stats/people/:login`), the Inbox opt-in checkbox, a profile link.
- Docs: stats-digests.md, api.md and antiphon-api.md route rows.

Deviation from the issue text: schedules are typed (`Times` + `Days`), not cron, per CARD-0057 D2 and the #284 chasers.

## Verification design

- V-1 (`ReviewStatsTests`): a team week's numbers in every section from runs, gates, findings and run times (excluded author, other
  team's gate, learn proposal left out); a person's own part and team medians; an empty period; the exact weekly message with the change
  from the previous period and the page link; daily leaves out people; typed schedule defaults, layer channel/off; `Problems` per key.
- V-2 (`ReviewEndToEndApiTests.C298_*`): off until configured; preview text and numbers; the team page over the digest's period equals
  the preview's numbers; the cost report's owner-team row has the same PRs, rounds and cost; personal opt-in; the tick sends exactly the
  previewed texts to the team channel and the DM; a slot once; an excluded author empties the period and nothing is sent; the
  `review.stats.digest` event carries the numbers; a late slot is missed.
- V-3 (client `ReviewStatsPage.test.tsx`, `AsksPage.test.tsx`): the page reads `since`/`until` from the link and shows each section
  against the previous period; a person's handled section; an empty period; the Inbox opt-in sends `{ statsDigests: true }`.
- V-4 (`AskStatsDigestPreferenceSchemaTests`): the migrated nullable column round-trips null, true and false.
- R-1: `ReviewChasersTests` and `C284_*` stay green (the chaser service gained two wrappers).
- R-2: `ReviewEngineRouteDocumentationTests` (the three routes documented in both maps), `C1729LayeringGuardTests`.
- R-3 (migrations row): `Antiphon.Migrations.Tests` five classes, persistence model checks (`AppDbContextModelTests`,
  `AskPreferencesSchemaTests`, `AskChatSchemaTests`), `AdditiveMigrationRuleWitnessTests`.
- R-4: `AskActionsTests` (AskService preference update).
- R-5: `rawLoginScan.test.ts`, `PersonProfilePage.test.tsx` (avatars and the profile link).

Red witness (S1-red): the same tests at the plan commit, where the stats entry points throw `NotImplementedException` (the validator's
unset-policy path still returns no problems so the host starts), the page is a heading stub and the Inbox has no opt-in checkbox.

PCs (pending for SourceLanding Mutation, method-scoped):
- PC-1: `ReviewStats.Approval` lets the bot win over a person (swap the order) -> V-1 volume (approvedByPeople) red.
- PC-2: drop the `Excluded` check in `Numbers`' gate filter -> V-1 speed waitingAtEnd/slaBreaches red.
- PC-3: drop `!f.External` from `own` -> V-1 quality findings 7 red.
- PC-4: `SendAsync` sends an empty period -> V-2 `("empty", "")` red.
- PC-5: `OptOut` ignores `OptIn` -> V-2 personal opt-in reason red.
- PC-6: the migration adds the column NOT NULL default false -> V-4 `StatsDigests:boolean:YES` red.
- PC-7: `ShowPeople` true for daily -> V-1 daily section list red.
- PC-8 (repair round 1, Review f93836fc D-1): `ReviewStatsStore`'s first-round filter drops `Iteration >= 1` -> V-5 merged run's first review at the iteration-0 close red.
- PC-9 (repair round 1, D-1): drop the "no gate or wait earlier in the iteration" bound -> V-5 merged run's first review at the branch update after the gate red.
- PC-10 (repair round 1, Review f93836fc D-2): drop `Decision is not null` from `decided` in `ReviewStats.Numbers` -> V-6 gatesDecided 3 red.
- PC-11 (repair round 2, Review c8c58084 D-3): drop the "has a gate or wait step" arm of the ended-round condition -> V-5 merged run (a newer iteration 2, status left Queued) has no first review, red.
- PC-12 (repair round 2, D-3): drop the ended-round condition (back to the lowest iteration >= 1) -> V-7 queued run 10:01 and mid-review run 10:04 red.
- PC-13 (repair round 2, D-3): drop the run-status bound of the "ended there" arm -> V-8 running run 10:04 red.

### Repair round 1 (Review f93836fc)

- D-1: a run's first review is the latest completion (Succeeded, Failed or FailedContinued) among the steps of its lowest iteration
  numbered 1 or more that are not a gate or wait and come before the iteration's first gate or wait (by `Sequence`). Iteration 0 holds the
  close and finish-report/reconcile steps; gates and waits, and the steps after them (branch update, merge), finish when a person decides
  or an event arrives; a reviewer retired by a push or a close is Superseded or Skipped with the retirement time.
- D-2: a gate counts as decided (gatesDecided, the median gate wait, SLA breaches, people) only with a `Decision`; a push's supersede, a
  run close and a settled dispute set `DecidedAt` with none.
- V-5 (`ReviewStatsStoreTests`, Persistence, Postgres): a merged run (first round, a wait, a decided approval gate, a branch update after
  it, a later round, an iteration-0 finish report and close) gives the route's time; an open run with a superseded reviewer and an open
  gate gives its reviewer's time; a gate closed with no decision comes through with an empty decision.
- V-6 (`ReviewStatsTests.A_gate_closed_with_no_decision_is_not_a_human_gate_decided`): superseded, closed and dispute-settled gates are not
  decided, not waiting, not a breach, and leave the period empty; with one real decision only it counts.
- Red witness (S2-red): the two tests at the test commit, against the round-1 store and numbers.

### Repair round 2 (Review c8c58084)

- D-3: the first round is the lowest iteration numbered 1 or more that ran to the end of its round: it has a gate or wait step, or it is
  the run's newest iteration and the run is no longer Queued or Running. An iteration a push or recheck retired before its gate or wait
  (intake only, or reviewers Skipped) is skipped, and its intake, delta and packs times are not a review. The steps counted are, as
  before, those that started before the round's first gate or wait (by `Sequence`; the engine assigns it one at a time per run, and a tie
  with a gate would not exclude a step).
- V-7 (`ReviewStatsStoreTests.C2539_first_review_skips_a_first_round_a_push_retired_while_queued_or_mid_review`): a push while queued
  (iteration 1 intake only) and a push mid-review (iteration 1 reviewer Skipped) each give iteration 2's route time (10:31).
- V-8 (`ReviewStatsStoreTests.C2539_first_review_of_a_round_with_no_gate_or_wait_counts_only_once_the_run_left_it`): a closed run whose
  only round has no gate or wait gives its last step's time; a run still running that round gives none.
- V-5 stays green.
- Red witness (S3-red): the two tests at the test commit, against the round-2 store.

### Checkpoints

One isolated build per project and After group. Server2 (Linux), default runner. Class operands are unique prefixes.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2539-red/` | c2539-red | `/*/*/(ReviewStatsTests*)/*` | red witness V-1 | 5 executed, 5 failed (NotImplementedException) | 5 | 12 |
| CP-2 | S1-red | CP-1 | c2539-red | `/*/*/ReviewEndToEndApiTests/C298_*` | red witness V-2 | 1 executed, 1 failed (500 from the preview) | 1 | 6 |
| CP-3 | S1-red | n/a | c2539-red | `pwsh -NoProfile -File scripts/test-client.ps1 ReviewStatsPage AsksPage` | red witness V-3 | typecheck 0; lint 0; ReviewStatsPage 3 failed, AsksPage 1 failed; row exit 1 | n/a | 5 |
| CP-4 | S1 | `tests/Antiphon.Tests -> bin-c2539-green/` | c2539-green | `/*/*/(ReviewStatsTests*)\|(ReviewChasersTests*)/*` | V-1, R-1 | 10 executed, 0 failed | 10 | 12 |
| CP-5 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2539-green-rw-cp-5/` | c2539-green | `/*/*/ReviewEndToEndApiTests/(C298_*)|(C284_*)` | V-2, R-1 | 2 executed, 0 failed | 2 | 8 |
| CP-6 | S1 | CP-4 | c2539-green | `/*/*/(ReviewEngineRouteDocumentationTests*)\|(C1729LayeringGuardTests*)/*` | R-2 | 0 failed | 10 | 8 |
| CP-7 | S1 | n/a | c2539-green | `pwsh -NoProfile -File scripts/test-client.ps1 ReviewStatsPage AsksPage PersonProfilePage rawLoginScan` | V-3, R-5 | typecheck 0; lint 0; `CLIENT TESTS EXIT CODE: 0`, 4 files, 0 failed | n/a | 5 |
| CP-8 | S1 | `tests/Antiphon.Migrations.Tests -> bin-c2539-mig/` | c2539-green | `/*/*/(BaselineEquivalenceTests*)\|(LegacyMigrationChainTests*)\|(MigrationWindowGuardTests*)\|(ReviewLayerEvidenceMigrationTests*)\|(WholeMigrationHistoryTests*)/*` | R-3 | 0 failed | 20 | 15 |
| CP-9 | S1 | `tests/Antiphon.Server.Persistence.Tests -> bin-c2539-per/` | c2539-green | `/*/*/(AppDbContextModelTests*)\|(AskPreferencesSchemaTests*)\|(AskChatSchemaTests*)\|(AskStatsDigestPreferenceSchemaTests*)/*` | V-4, R-3 | 0 failed | 20 | 12 |
| CP-10 | S1 | `tests/Antiphon.Tests.Invariants -> bin-c2539-inv/` | c2539-green | `/*/*/(AdditiveMigrationRuleWitnessTests*)/*` | R-3 | 0 failed | 5 | 8 |
| CP-11 | S1 | `tests/Antiphon.Server.Core.Tests -> bin-c2539-core/` | c2539-green | `/*/*/(AskActionsTests*)/*` | R-4 | 0 failed | 5 | 8 |
| CP-12 | S2-red | `tests/Antiphon.Server.Persistence.Tests -> bin-c2539-r1red-per/` | c2539-r1-red | `/*/*/(ReviewStatsStoreTests*)/*` | red witness V-5 | 1 executed, 1 failed (first review at the close or the retired reviewer) | 1 | 10 |
| CP-13 | S2-red | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2539-r1red/` | c2539-r1-red | `/*/*/ReviewStatsTests/A_gate_closed_with_no_decision_is_not_a_human_gate_decided` | red witness V-6 | 1 executed, 1 failed (gatesDecided 3) | 1 | 12 |
| CP-14 | S2 | `tests/Antiphon.Server.Persistence.Tests -> bin-c2539-r1-per/` | c2539-r1-green | `/*/*/(ReviewStatsStoreTests*)/*` | V-5 | 1 executed, 0 failed | 1 | 10 |
| CP-15 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2539-r1/` | c2539-r1-green | `/*/*/(ReviewStatsTests*)/*` | V-6, V-1 | 6 executed, 0 failed | 6 | 12 |
| CP-16 | S2 | CP-15 | c2539-r1-green | `/*/*/ReviewEndToEndApiTests/C298_*` | V-2 | 1 executed, 0 failed | 1 | 6 |
| CP-17 | S3-red | `tests/Antiphon.Server.Persistence.Tests -> bin-c2539-r2red-per/` | c2539-r2-red | `/*/*/(ReviewStatsStoreTests*)/*` | red witness V-7, V-8 | 3 executed, 2 failed (iteration 1's intake/packs time; the running run's packs time) | 3 | 10 |
| CP-18 | S3 | `tests/Antiphon.Server.Persistence.Tests -> bin-c2539-r2-per/` | c2539-r2-green | `/*/*/(ReviewStatsStoreTests*)/*` | V-5, V-7, V-8 | 3 executed, 0 failed | 3 | 10 |
| CP-19 | S3 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2539-r2/` | c2539-r2-green | `/*/*/(ReviewStatsTests*)/*` | V-6, V-1 | 6 executed, 0 failed | 6 | 12 |
| CP-20 | S3 | CP-19 | c2539-r2-green | `/*/*/ReviewEndToEndApiTests/C298_*` | V-2 | 1 executed, 0 failed | 1 | 6 |

Deferred to the nightly/rc Unit lane (impacted-classes rows matched by this diff, not run here and not passed): the remaining
`tests/Antiphon.Tests` classes of the review and test-selection rows (for example `ReviewRunQueryTests`, `ReviewQueueSectionServiceTests`,
`ImpactedClassesSelectorTests`), `ProcessSpawnLimitTests` (Pty, SessionRunner, Tests), `ContractSnapshotTests` (E2E),
`InboxConversationMigrationTests` (Messaging), the other persistence store classes of the persistence row, and the 53 owed readers of
`ReviewPolicySettings.cs`.
