# CARD-0517: landed task branches orphan their remote ref (investigation, 2026-12-24)

Task 4d7560a1 (Investigate). Tree: `origin/master` 6fc25c5871. Production server: `GET /api/version` = ba296189a7.

## Verdict

**Already satisfied in code, by CARD-0824 S2. Close CARD-0517 as superseded.** Origin branch deletion after a
confirmed land exists on master and in the running server, but it ships off. Turning it on is an operator
rollout step that CARD-0824 owns. It does not need a new fix.

## Evidence

- `server/Application/Services/PublishedBranchDeletionService.cs:17-29`: a Hangfire sweep
  (`antiphon:published-branch-deletion`, every 15 min) deletes a schema-3, confirmed-published land's
  `feat/card-task-*` / `feat/card-<n>-<stage>-*` origin branch with `--force-with-lease=<ref>:<SourceRemoteSha>`.
  It removes runner refs first and the desktop tracking ref after. Landed 2026-11-03 as f95e7e03d7 and 99747e3fd8
  (CARD-0824 S2 and its review repair), then ported in 28ebc2c346 (CARD-1729).
- `server/Application/Services/PublishedBranchDeletionPolicy.cs:24-48`: the eligibility rules (flag,
  `HasPublication`, cutoff, schema 3, delegate-branch name, source identity, 24 h delay, runner allow-list).
  `LandOperationFactory.cs:102` creates every new land as schema 3, so current lands qualify.
- Tests: `tests/Antiphon.Tests/Application/C0824PublishedBranchDeletionTests.cs`,
  `PublishedBranchDeletionServiceUnitTests.cs`, `PublishedBranchDeletionDependentsUnitTests.cs`.
- Enable order and drain checklist: `docs/orchestration-loop.md` "Origin branch deletion after a confirmed
  land (CARD-0824 S2)" (around line 3214).
- `ba296189a7` contains 99747e3fd8, so production already runs the code.

## Live facts (2026-12-24)

- `GET /api/settings/catalog`: `Landing:DeleteSourceBranchAfterPublication=False` (default, `live:false`, so it
  needs a server restart), `SourceBranchDeletionAfterUtc=null`, `SourceBranchDeleteDelayMinutes=1440`,
  `MaxSourceBranchDeletionsPerRun=25`, `SourceBranchDeletionDryRun=False`. No overrides are set.
- `GET /api/session-runners`: `server2` advertises `workspaceRetentionV1` and `workspaceBranchRefsV1`.
  `desktop` and `server2-temp` advertise neither.
- `git ls-remote origin 'refs/heads/feat/*'` returns 10,694 branches: 10,688 `feat/card-task-*`, 4
  `feat/card-<n>-<stage>-*` and 2 others. The card's example `feat/card-task-604d1c73` no longer exists on
  origin. The accumulation the card describes is real and continues while the flag is off.

## Remaining gaps (not CARD-0517 scope)

1. **Enablement** follows the CARD-0824 enable order (operator):
   - each listed runner has retention active and passes the drain checklist;
   - a windows-native CP-12/CP-15 run is green;
   - set the cutoff to the enable time;
   - optionally run a dry-run pass;
   - do a one-land canary.

   The flag is not live, so turning it on needs a **server restart** (job registration). A runner volume joins
   only through `SourceBranchDeletionRunnerIds`, a live setting. Before then, a desktop runner without
   `workspaceBranchRefsV1` defers any branch it held.
2. **Historical backlog.** By design (Q-3 null cutoff) the sweep never deletes branches landed before the cutoff.
   The ~10.7k existing branches need a separate operator-approved bulk prune if they should go. That would be
   a new card, not a fix to this one.

## Verification rows (for enablement, not a code change)

The existing S2 rows are CP-12/CP-15 of `docs/superpowers/plans/2026-11-02-card-0824-S2-test-design.md`. Classes:
`C0824PublishedBranchDeletionTests`, `PublishedBranchDeletionServiceUnitTests`,
`PublishedBranchDeletionDependentsUnitTests`. I ran no tests, because no code changed.

## Not done, noted

- Fix idea: no code. The operator runs the CARD-0824 enable order, then decides on a backlog prune card.
