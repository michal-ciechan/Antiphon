# Audit rc against master and plan the new rc cut

**No RC content needs a master port.** `origin/rc/2026-12-16` is `e41c1e8d1f0f75fd664fe87dfcdf0aebdebd2939`. `origin/master` is `b11603ef36e2f8a8ecd9f100ed47832d3985606b`. Source audit GO. Publication and launch depend on exact-pin checks and Windows owner verification. Task `0a7e298e` is project-scoped with `cardId=null`.

## RC audit

`git fetch origin` failed with `fatal: object 71554a7f4dbba44a0351679a71ec1479d413c8f2 not found`. A targeted `git fetch --no-tags origin '+refs/heads/master:refs/remotes/origin/master' '+refs/heads/rc/2026-12-16:refs/remotes/origin/rc/2026-12-16'` succeeded. `git ls-remote` confirmed both pins. The previous local RC tracking tip `64dd138bc8ebd278a3a109c36a5e33d272416233` is their merge base. `git log --oneline origin/master..origin/rc/2026-12-16` counted 17 commits. `git cherry -v origin/master origin/rc/2026-12-16` returned 15 `-` and two `+`.

| `+` commit | Author and UTC author date | Content on master |
|---|---|---|
| `962cf3f3bc4695ea676d5c916a2aee52a82f9e45` docs(review): match cost and context map paths to registered routes | antiphon-server2-runner, 2026-12-16 10:27:25 | Yes. The original `d6f6f85959b1ec3cfd8a620ee9985043f945d977` is an ancestor. The feature API has `{view}` and the why-missed note matches byte for byte. The operator guide retains all corrected paths and extends GET map prose for #305. [Feature API](../features/012-review-engine/api.md#L519) · [Operator guide](../ops-http.md#L486) |
| `e41c1e8d1f0f75fd664fe87dfcdf0aebdebd2939` chore(rc): refresh generated derived impact index after rc port cherry-picks | Mike Ciechan, 2026-12-16 21:08:35 | Superseded by master-generated `b5a2cba9bd1806a81feda7ae66a4dfc5917c4919`. The commit touches only the generated index. The native exact-pin byte comparison remains a cut gate. [Index invariant](../../tests/Antiphon.Tests/Invariants/DerivedImpactIndexInvariantTests.cs#L27) |

`git diff --stat origin/master origin/rc/2026-12-16` reported 748 entries, 2,031 insertions and 204,440 deletions in the master-to-RC direction. `git merge-tree --write-tree origin/master origin/rc/2026-12-16` returned 1, tree `0f5f97e06bd6012aed7816b61422a280c1457c12`, with five conflicts. Per-path comparisons confirmed:

- `client/src/test/fixtures/contract/ask-preferences.json` retains RC's `chasers` and adds `statsDigests` on master (`2c1ffc3237`).
- `docs/ops-http.md` retains the route corrections and adds #305 (`cd431aab7e`).
- `scripts/lib/nightly-class-costs.json` and `tests/Antiphon.Tests/Invariants/C1514LandingSplitBudgetTests.cs` contain the RC witness cost row and census on master, plus CARD-2547's settings E2E row (`047606c551`). Master expects 206 total and 199 required versus 205 and 198 on RC. The source roster and expected-duration roster match that change.
- `tests/derived-impact-index.json` is generated against the newer master input. The two other overlapping test fixtures use `AppDbContext.MigrationsAssembly`, which resolves to `Antiphon.Server.Migrations` on master. RC uses the older `Antiphon.Server.Persistence` assembly string. [Assembly constant](../../server/Infrastructure/Data/AppDbContext.cs#L14)

## Cut and launch

1. Operator publishes `refs/heads/rc/2026-12-17`. `git ls-remote origin refs/heads/master refs/heads/rc/2026-12-17 'refs/heads/rc/2026-12-17.*' 'refs/tags/v1.20261217.*'` showed only master. December 16's line does not consume December 17's suffix. The candidate ID at this SHA is `rc-2026-12-17-b11603ef36e2`. The first available same-day pre-release tag is provisionally `v1.20261217.0-rc.1`, reserved only after green using the publisher's UTC date and remote plus journal inventory. [Branch and candidate validation](../../scripts/lib/Antiphon.Nightly/ReleaseGateCredit.cs#L61) · [Major](../../version.json#L1) · [Tag allocation](../release-gates.md#L780)
2. Pin fresh published master in a clean verification checkout. Before publication, run the derived-index invariant and exact-SHA strict Windows/portable cut rows. Obtain selectors with `scripts/antiphon impacted-classes --merge-subset --range <previous-rc-sha>..<pin> --json`; execute the manifest with `scripts/antiphon checkpoints run --plan <plan.md> --expected-source-sha <pin> --strict-source`. Include the leased land-graph check, affected startup-path native probe, and client/install/lint/build and context gates used in the previous launch. Re-fetch master and confirm the SHA and branch absence. On the operator's release credentials, run `git push origin b11603ef36e2f8a8ecd9f100ed47832d3985606b:refs/heads/rc/2026-12-17` and confirm with `git ls-remote origin refs/heads/rc/2026-12-17`. If master moved, verify the new pin before publishing. [Pre-cut index gate](../orchestration-loop.md#L753) · [Cut rows](../orchestration-loop.md#L875) · [Native probe](../release-gates.md#L545)
3. Current `GIT-COMMON` says “Use only the assigned branch” and gives `git push origin HEAD:refs/heads/<branch>`. The Merge release docs describe existing-target fast-forwards and historical cut preparation. Neither the generic Merge role nor Custom, Code or Deploy carries a grant to create a new remote RC ref. The server's `merge_branch_needs_merge_role` diagnostic presents the existing-target flow. Merge's master-change preview requires a clean worktree and a clean or allowlisted `merge-tree`; it applies to master integration. Task records `0a0974a5`, `e8be3f6a` and `c687ef0e` show agents stopping at the assigned-ref contract before pushing. `575950b9` had a clean preview but needed a fresh master-based branch. `24d9e9fa` previously created the old line, `260d5a12` advanced it then hit a red invariant, and `9a770974` advanced it and launched. Those successful historical pushes establish precedent, while the later records establish current delegate behavior. Use Merge for cut verification and an operator or separately granted publication contract for the ref write. `release-candidate` and `release-cut` require an existing long-lived remote RC ref (`rc-ref-missing`). [Git contract](../../server/Bundles/Fragments/git-common.md#L1) · [Server diagnostic](../../server/Application/Services/AgentTaskLandingProtocol.cs#L1327) · [Merge preview](../orchestration-loop.md#L826) · [Candidate refusal](../../scripts/lib/Antiphon.Nightly/ReleaseCandidate.cs#L231)
4. On native Windows, verify the previous run and lock owners are gone. Task `0a0974a5` records run `9a770974`'s supervisor exit at 02:51Z. Verify terminal state and PID/start identities with the Windows observer and check the shared `C:\Antiphon\verification\native-run.lock` and private `run.lock` before starting. Keep the prior run's state and TRX evidence. Skip the workspace-slot cold reset, including server2, under the brief's CARD-2420 r2 hold. The prior cut also skipped it under its then-current hold. The normal skill cold-reset step is conditional here. No production DB snapshot or host restart appears in the Full qualification launch procedure. Run the leased restore rehearsal in the pinned release clone as authorized for `9a770974`; the canonical rehearsal stays before activation. The private `C:/Users/lndco/AppData/Local/Temp/claude/s/329949310833/scratchpad/launchRun.md` was unavailable in the Linux mirror. Its retained task references require the interactive Windows PATH and verification in both supervisor and executing test host. Any prior ref, SHA, candidate ID, run ID, roots or rerun selection must be refreshed. [Native owner rules](../release-gates.md#L97) · [Qualification skill](../../.claude/skills/antiphon-rc-qualification/SKILL.md#L244) · [Restore rehearsal](../release-gates.md#L584)
5. Journal the ref with `scripts\antiphon.cmd release-candidate --ref rc/2026-12-17 --release-root C:\Antiphon\releases --checkout-root <owned-checkout>` and verify the journal SHA. In the clean owned clone, fetch and check out the exact pin, set local `core.longpaths=true`, then run `scripts\antiphon.cmd qualification-preflight --checkout-root <owned-checkout>`. Create a fresh owned `launch-record.json` with `checkoutRoot`, `expectedSha` and `nightlyArguments`; use `-Profile rc -Trigger rc -Ref rc/2026-12-17 -ExpectedSha <pin> -CandidateId rc-2026-12-17-b11603ef36e2 -RunId <fresh-id> -CheckoutRoot <owned-checkout> -StateRoot <private-state> -LogRoot <candidate-logs> -ReleaseRoot C:\Antiphon\releases -CoordinationRoot C:\Antiphon\verification -SelectionMode Full -NoSync`. Full uses the automated Windows profile and clean build mode. `git merge-base --is-ancestor origin/rc/2026-12-16 origin/master` returned 1, so `qualification-plan-restart` would refuse `restart-not-descendant` for this pair. Use the standard Full path with failed-first ordering when a validated ordering seed is available. [Restart ancestry check](../../scripts/lib/Antiphon.Nightly/QualificationRestart.cs#L74) · [Nightly arguments](../../scripts/nightly-run.ps1#L96)
6. From the exact candidate checkout and interactive Windows environment, launch via `Win32_Process.Create` with `cmd.exe /c <checkout>\scripts\antiphon.cmd qualification-start-supervisor --task-root <task-root> --launch-record <launch-record.json> --log-root <candidate-logs> --state-root <private-state> --run-id <fresh-id>`. The supervisor calls `qualification-launch --config <launch-record.json>`, which leases the slot and runs `nightly-run.ps1`. The older `scripts/qualification/*.ps1` scripts were replaced. Verify the identity and executing test host with `scripts\antiphon.cmd qualification-observe --task-root <task-root> --state-root <private-state>`. Observe failures and timing with `scripts\antiphon.cmd watch-qual --log-dir <candidate-logs>\<run> --state-file <owned-scratch>\qual.seen.txt --heartbeat <task-root>\supervisor-heartbeat.json --timing-root <timing-root>`. Keep tag, publish, promote and activation for their own authorizations. [Supervisor launch and observation](../../.claude/skills/antiphon-rc-qualification/SKILL.md#L246) · [Launch implementation](../../scripts/lib/Antiphon.Nightly/QualificationLaunch.cs#L132) · [Watcher syntax](../../scripts/lib/Antiphon.Nightly/WatchQual.cs#L37)

## Go / no-go evidence

Master is 233 commits beyond the RC pin by reachable-set difference. The appendix classifies all by changed paths. The two immediate qualification fixes are present. `698918270d` and `8dbb273c49` add custody tests, and `1e6295034a` changes the product reader to share delete access during receipt publication. `b1496e069b`, `e29d498cad`, `dc5e0bf703`, `f46d1d2048` and `b11603ef36` change the ReviewTriggers test and its investigation note. Master also includes Review server/client changes, nine migrations, settings and build/qualification tooling, so this is a substantially newer qualification candidate. Two product-touching red scaffolds inspected (`13f4a0ce0a`, `9c44213518`) have subsequent fixes (`2a022f4bf1`, `b5a539222c`). No half-landed series was identified in the source checks. This audit ran no build or tests.

The scoped `GET /api/agent-tasks?projectId=d4ea7ae9-e769-474b-95b9-aa25fbc1303f&landPending=true` returned one row, `16c27625-1e36-4d5d-a740-e1cba4e6f2db`, whose detail says `NeedsResolution` and `publication=Unconfirmed`. `358e4939-68a5-45d9-a70c-92dc747e5d4f` is queued, with no managed land request or publication. Neither was an observed active publication at the queried instant. Recheck master immediately before the actual cut. Desktop locks, the private launch brief, native cut gate results and remote tag reservations remain unverified here. [List query](../../server/Api/Endpoints/AgentTaskEndpoints.cs#L92)

## Not done, noted

Release-ref publication and Windows qualification are the operator handoff. The exact-pin gates establish cut readiness.

## Audit transcript

<details>
<summary>All 17 RC commits with patch equivalence</summary>

```text
- d40fb57bb7a50acdfd271772aa6465531b45c2e0 fix(tests): C62S4 next-round test expects the #291 round number after a push on a round that reviewed nothing
- 0c44ca74adba8ecc293258206fd630a71d3316a8 test(e2e): CARD-2548 witness that the shared E2E host reads no user-secrets store (red)
- 28eee28f21ecad75e67611fa801240746807a46e fix(e2e): CARD-2548 the E2E host drops the machine's user-secrets store
- 0cfa8009a374f50f0d38f7d5395678329d61d359 fix(contracts): CARD-2548 ask-preferences fixture carries GitHub #284's chasers field
- 67af1517ae46e7fe6460ae80e2b985698eb4db25 test(queue): reproduce receipt fixture accepting FakeClaude's banner before composer paint
- f2c39bf4952732acbdd3e6aa3d7877ff7e4bfd8d test(queue): wait for guarded Claude input readiness before receipt scenarios
+ 962cf3f3bc4695ea676d5c916a2aee52a82f9e45 docs(review): match cost and context map paths to registered routes
- dc93c7566abcfac2d07023374f370307b87180b4 test(CARD-0410): separate first-request routing from the consumer identity budget
- 09081068747207594507151febfa3da5bb157f7b docs(CARD-1781): record group 94 first-request timings and original coverage
- a4a382a0ea5be82bd8cce79f434310e7ec50f390 test(g91): expose global sweep writes to an unclaimed session fixture
- f067e368e50e263916b7dd93c8315c3ec098b452 fix(tests): isolate direct investigation sweeps from global candidate discovery
- 260706a9957db7471e1792463fb971597ac062cc test(rc): calibrate gate and repair replay deadlines for cold graph setup
- 98637542f91f25057f05abd035cf9bc7dabff763 Isolate attention story counts from shared host activity
- 96d1713be9de0b401faa43ac6c36943fa3d370b7 test(review): check author and approver through their accessible profile links
- bc49baaf6cc0cf8a8985e7b4b672514fdca404da fix: pin CARD-2548's user-secrets E2E witness on the C1584 roster and cost row
- 50ed6cd9da19bb34ee1c2b14ee08791c9bc4c4ad fix(observability): await host logger flush before asserting sink disposal
+ e41c1e8d1f0f75fd664fe87dfcdf0aebdebd2939 chore(rc): refresh generated derived impact index after rc port cherry-picks
```

</details>

<details>
<summary>All 24 paths touched by the RC-only commits relative to the common base</summary>

```text
M	client/src/test/fixtures/contract/ask-preferences.json
M	docs/features/012-review-engine/api.md
A	docs/investigations/2026-12-16-why-missed-consumer-identity-first-request.md
A	docs/investigations/2026-12-16-why-missed-group-91-investigation-sweep.md
A	docs/investigations/2026-12-16-why-missed-review-avatar.md
A	docs/investigations/2026-12-16-why-missed-review-costs-route.md
A	docs/investigations/2026-12-16-why-missed-startup-logger-disposal.md
M	docs/ops-http.md
M	scripts/fixtures/nightly/c1584-e2e-source-roster.txt
M	scripts/lib/nightly-class-costs.json
M	server/Infrastructure/Logging/HostLoggerLifetime.cs
M	tests/Antiphon.E2E/ContractSnapshotTests.cs
M	tests/Antiphon.E2E/Contracts/PageStoriesContract.cs
M	tests/Antiphon.E2E/Fixtures/AntiphonAppFixture.cs
M	tests/Antiphon.E2E/ReviewEngineE2ETests.cs
M	tests/Antiphon.Observability.Tests/LiveStartupIntegrationTests.cs
M	tests/Antiphon.Tests/Application/ChannelConsumerIdentityEndpointTests.cs
M	tests/Antiphon.Tests/Application/OrchestratorInvestigationSweepTests.cs
M	tests/Antiphon.Tests/Application/SessionQueueReceiptPlumbingTests.cs
M	tests/Antiphon.Tests/Invariants/C1514LandingSplitBudgetTests.cs
M	tests/Antiphon.Tests/Review/ReviewWorkflowScopedSaveApiTests.NextRound.cs
M	tests/Antiphon.Tests/Scripts/IncrementalSelectionSoundnessTests.cs
M	tests/Shared/expected-duration-roster.json
M	tests/derived-impact-index.json
```

</details>

<details>
<summary>All 748 endpoint file differences and their disposition</summary>

This is the master-to-RC name/status direction. For example, a deletion here usually denotes a path added on master. Renames include both paths.

```text
Master newer	D	.antiphon/task-397424dd-plan.md
Master newer	D	.antiphon/task-718fb219-plan.md
Master newer	D	.antiphon/task-c24a9bf8-plan.md
Master newer	M	.claude/skills/antiphon-run/SKILL.md
Master newer	M	Antiphon.sln
Master newer	M	client/src/App.tsx
Master newer	M	client/src/api/asks.ts
Master newer	M	client/src/api/people.ts
Master newer	M	client/src/api/reviewEngine.ts
Master newer	M	client/src/api/reviewEvals.ts
Master newer	D	client/src/api/reviewStats.ts
Master newer	M	client/src/api/settingOverrides.ts
Master newer	M	client/src/features/asks/AsksPage.test.tsx
Master newer	M	client/src/features/asks/AsksPage.tsx
Master newer	M	client/src/features/people/PersonProfilePage.tsx
Master newer	M	client/src/features/review/ReviewQueuePage.tsx
Master newer	M	client/src/features/review/ReviewRunPage.tsx
Master newer	M	client/src/features/review/ReviewRunsPage.tsx
Master newer	M	client/src/features/review/components/GateAssignment.tsx
Master newer	D	client/src/features/review/components/PeopleDisplaySetting.tsx
Master newer	M	client/src/features/review/components/PersonChip.tsx
Master newer	D	client/src/features/review/components/QueuePositionBadge.test.tsx
Master newer	D	client/src/features/review/components/QueuePositionBadge.tsx
Master newer	M	client/src/features/review/components/RunHealthBadge.tsx
Master newer	D	client/src/features/review/components/queuePosition.ts
Master newer	M	client/src/features/review/deck/DeckBlocks.tsx
Master newer	D	client/src/features/review/deck/DeckCoverage.tsx
Master newer	M	client/src/features/review/deck/DeckShell.test.tsx
Master newer	M	client/src/features/review/deck/DeckShell.tsx
Master newer	M	client/src/features/review/deck/DeckStandalonePage.test.tsx
Master newer	M	client/src/features/review/deck/DeckStandalonePage.tsx
Master newer	M	client/src/features/review/deck/DeckTab.test.tsx
Master newer	M	client/src/features/review/deck/DeckTab.tsx
Master newer	M	client/src/features/review/deck/DeckView.tsx
Master newer	M	client/src/features/review/deck/FlowDiagram.tsx
Master newer	M	client/src/features/review/deck/deckApi.ts
Master newer	D	client/src/features/review/deck/deckCoverageSummary.ts
Master newer	D	client/src/features/review/deck/deckDisplay.test.tsx
Master newer	M	client/src/features/review/deck/flowLayout.ts
Master newer	M	client/src/features/review/fake/fakeReviewApi.ts
Master newer	M	client/src/features/review/reviewMeta.ts
Master newer	D	client/src/features/review/run/DiffCoveragePanel.tsx
Master newer	D	client/src/features/review/run/GatePanel.test.tsx
Master newer	M	client/src/features/review/run/GatePanel.tsx
Master newer	M	client/src/features/review/run/LookupsTab.test.tsx
Master newer	M	client/src/features/review/run/LookupsTab.tsx
Master newer	D	client/src/features/review/run/PendingRoundTimer.test.tsx
Master newer	D	client/src/features/review/run/PendingRoundTimer.tsx
Master newer	M	client/src/features/review/run/RunHeader.tsx
Master newer	D	client/src/features/review/run/RunPause.test.tsx
Master newer	D	client/src/features/review/run/RunPauseControls.tsx
Master newer	D	client/src/features/review/run/diffCoverageFormat.ts
Master newer	M	client/src/features/review/run/findings/FindingDetail.tsx
Master newer	M	client/src/features/review/run/findings/FindingsTab.test.tsx
Master newer	D	client/src/features/review/run/pendingRound.ts
Master newer	D	client/src/features/review/run/runPause.ts
Master newer	M	client/src/features/review/run/trace/TraceTab.test.tsx
Master newer	M	client/src/features/review/run/trace/TraceTab.tsx
Master newer	M	client/src/features/review/run/trace/TraceWaterfall.tsx
Master newer	M	client/src/features/review/runs/PollingStrip.tsx
Master newer	M	client/src/features/review/runs/RunSections.tsx
Master newer	M	client/src/features/review/runs/RunsTable.tsx
Master newer	M	client/src/features/review/runs/TriggerText.test.tsx
Master newer	D	client/src/features/review/stats/CodeHostStats.test.tsx
Master newer	D	client/src/features/review/stats/CodeHostStats.tsx
Master newer	D	client/src/features/review/stats/ReviewStatsPage.test.tsx
Master newer	D	client/src/features/review/stats/ReviewStatsPage.tsx
Master newer	D	client/src/features/review/stats/StatsTrend.tsx
Master newer	D	client/src/features/review/stats/trendBuckets.ts
Master newer	D	client/src/features/review/triggers/CapBanner.test.tsx
Master newer	D	client/src/features/review/triggers/CapBanner.tsx
Master newer	M	client/src/features/review/triggers/ReviewReposPage.tsx
Master newer	M	client/src/features/review/triggers/ReviewTriggerPages.tsx
Master newer	M	client/src/features/review/triggers/ReviewTriggers.test.tsx
Master newer	M	client/src/features/review/triggers/RunTriggerDetails.tsx
Master newer	M	client/src/features/review/triggers/TriggerRuleEditor.tsx
Master newer	D	client/src/features/review/triggers/capText.ts
Master newer	M	client/src/features/review/useReview.ts
Master newer	M	client/src/features/settings/ConfigurationSettingsTab.test.tsx
Master newer	M	client/src/features/settings/ConfigurationSettingsTab.tsx
Master newer	D	client/src/features/settings/SettingListRowModal.tsx
Master newer	M	client/src/features/trace-viewer/TraceViewer.tsx
Master newer	D	client/src/features/trace-viewer/useSpanCollapse.ts
Master newer	M	client/src/shared/people/UserAvatar.tsx
Master newer	D	client/src/shared/people/peopleDisplay.test.tsx
Master newer	D	client/src/shared/people/peopleDisplay.ts
Master newer	D	client/src/shared/people/usePeopleDisplay.ts
Conflict (master version retained)	M	client/src/test/fixtures/contract/ask-preferences.json
Master newer	M	client/src/test/mocks/handlers.ts
Master newer	M	docs/agent-steering-log.md
Master newer	M	docs/antiphon-api.md
Master newer	M	docs/bootstrap.md
Master newer	M	docs/client-url-state.md
Master newer	M	docs/database-migrations.md
Master newer	M	docs/features/012-review-engine/api.md
Master newer	M	docs/features/012-review-engine/chasers.md
Master newer	M	docs/features/012-review-engine/design.md
Master newer	M	docs/features/012-review-engine/getting-started.md
Master newer	M	docs/features/012-review-engine/queue-filters.md
Master newer	M	docs/features/012-review-engine/queue-sections.md
Master newer	M	docs/features/012-review-engine/required-checks.md
Master newer	D	docs/features/012-review-engine/stats-digests.md
Master newer	M	docs/features/012-review-engine/test-backlog-api.md
Master newer	M	docs/features/012-review-engine/trigger-opt-in.md
Master newer	M	docs/features/017-team-home/design.md
Master newer	D	docs/investigations/2026-12-17-custody-receipt-publication.md
Master newer	D	docs/investigations/2026-12-17-why-missed-review-trigger-editor-timeout.md
Conflict (master version retained)	M	docs/ops-http.md
Master newer	D	docs/release-notes/2026-12-15-await-checks-fail-closed.md
Master newer	M	docs/settings-overrides.md
Master newer	M	docs/specs/block-format/v1.md
Master newer	M	docs/superpowers/plans/2026-12-15-smaller-builds-project-split.md
Master newer	D	docs/superpowers/plans/2026-12-16-card-2539-review-stats-digests-plan.md
Master newer	D	docs/superpowers/plans/2026-12-16-card-2554-pause-refresh.md
Master newer	D	docs/superpowers/plans/2026-12-16-card-2555-review-pause.md
Master newer	D	docs/superpowers/plans/2026-12-16-card-2556-review-stats-plan.md
Master newer	D	docs/superpowers/plans/2026-12-16-card-2557-branch-checks.md
Master newer	D	docs/superpowers/plans/2026-12-16-card-2561-deck-availability.md
Master newer	D	docs/superpowers/plans/2026-12-16-card-2569-deck-repair-checkpoints.md
Master newer	D	docs/superpowers/plans/2026-12-16-card-2574-code-host-callers.md
Master newer	D	docs/superpowers/plans/2026-12-16-card-2574-code-host-metrics.md
Master newer	D	docs/superpowers/plans/2026-12-17-card-2555-review-pause-repair.md
Master newer	D	docs/superpowers/plans/2026-12-17-card-2574-code-host-report.md
Master newer	M	docs/testing-and-build.md
Master newer	M	scripts/fixtures/nightly/c1584-e2e-source-roster.txt
Master newer	M	scripts/fixtures/nightly/tests-regression/docker-preflight.json
Master newer	M	scripts/fixtures/nightly/tests-regression/failed-first.json
Master newer	M	scripts/fixtures/nightly/tests-regression/failure.json
Master newer	M	scripts/fixtures/nightly/tests-regression/pass.json
Master newer	M	scripts/fixtures/nightly/tests-regression/prerequisite-gate.json
Master newer	M	scripts/fixtures/nightly/tests-regression/production-discovery.json
Master newer	M	scripts/fixtures/nightly/tests-regression/rc-profile.json
Master newer	M	scripts/fixtures/nightly/tests-regression/selection-attempt.json
Master newer	M	scripts/fixtures/nightly/tests-regression/selection-whatif.json
Master newer	M	scripts/fixtures/nightly/tests-regression/stopped-seed.json
Master newer	M	scripts/fixtures/nightly/tests-regression/toolchain-floor.json
Master newer	M	scripts/lib/Antiphon.LiveLane/LiveLaneInputDigest.cs
Master newer	M	scripts/lib/Antiphon.Nightly/DispatchSchedule.cs
Master newer	M	scripts/lib/Antiphon.Nightly/PriorFailureHistory.cs
Master newer	M	scripts/lib/Antiphon.Nightly/RcBoundary.cs
Master newer	M	scripts/lib/Antiphon.Nightly/ReleaseAuthority.cs
Conflict (master version retained)	M	scripts/lib/nightly-class-costs.json
Master newer	M	scripts/lib/rc-input-owners.json
Master newer	M	server/Antiphon.Server.csproj
Master newer	M	server/Api/Endpoints/ReviewRunEndpoints.cs
Master newer	D	server/Api/Endpoints/ReviewStatsEndpoints.cs
Master newer	M	server/Api/Endpoints/ReviewTriggerEndpoints.cs
Master newer	M	server/Api/Endpoints/SettingOverrideEndpoints.cs
Master newer	D	server/Api/Endpoints/StoreEndpoints.cs
Master newer	D	server/Application/Core/AgentTaskTokens.cs
Master newer	M	server/Application/Core/AntiphonDataPaths.cs
Master newer	M	server/Application/Core/AskActions.cs
Master newer	M	server/Application/Core/ByoaRouteScopes.cs
Master newer	M	server/Application/Core/ReviewTriggerPolicy.cs
Master newer	M	server/Application/Dtos/AskDtos.cs
Master newer	M	server/Application/Flows/FlowService.cs
Master newer	M	server/Application/Interfaces/IClaudeCli.cs
Master newer	M	server/Application/Interfaces/ICodeHost.cs
Master newer	D	server/Application/Interfaces/ILocalStore.cs
Master newer	D	server/Application/Interfaces/IReviewAgentAnswerStore.cs
Master newer	M	server/Application/Interfaces/IReviewAgentRunner.cs
Master newer	D	server/Application/Interfaces/IReviewCapNoticeStore.cs
Master newer	M	server/Application/Interfaces/IReviewContextReadStore.cs
Master newer	M	server/Application/Interfaces/IReviewDeckStore.cs
Master newer	M	server/Application/Interfaces/IReviewEvalStore.cs
Master newer	M	server/Application/Interfaces/IReviewPollingStore.cs
Master newer	M	server/Application/Interfaces/IReviewServiceStore.cs
Master newer	D	server/Application/Interfaces/IReviewStatsStore.cs
Master newer	M	server/Application/Interfaces/IReviewStore.cs
Master newer	M	server/Application/Interfaces/IReviewTriggerStore.cs
Master newer	M	server/Application/Interfaces/IReviewWorkflowExecutorStore.cs
Master newer	M	server/Application/Interfaces/ISettingOverrideStore.cs
Master newer	D	server/Application/Review/AgentTaskReviewGateway.cs
Master newer	D	server/Application/Review/Cache/ReviewEngineVersion.cs
Master newer	M	server/Application/Review/Cache/ReviewModelCacheScope.cs
Master newer	D	server/Application/Review/Caps/ReviewCapService.cs
Master newer	D	server/Application/Review/Caps/ReviewCaps.cs
Master newer	M	server/Application/Review/Chasers/ReviewChaserService.cs
Master newer	M	server/Application/Review/Chasers/ReviewChasers.cs
Master newer	M	server/Application/Review/CliReviewAgentRunner.cs
Master newer	D	server/Application/Review/CodeHostCallContext.cs
Master newer	M	server/Application/Review/Deck/ReviewDeckBuilder.cs
Master newer	D	server/Application/Review/Deck/ReviewDeckDiff.cs
Master newer	D	server/Application/Review/Deck/ReviewDeckFinding.cs
Master newer	M	server/Application/Review/Deck/ReviewDeckHtml.cs
Master newer	M	server/Application/Review/Deck/ReviewDeckHunksBuilder.cs
Master newer	D	server/Application/Review/Deck/ReviewDeckImages.cs
Master newer	M	server/Application/Review/Deck/ReviewDeckIncremental.cs
Master newer	M	server/Application/Review/Deck/ReviewDeckKinds.cs
Master newer	M	server/Application/Review/Deck/ReviewDeckModel.cs
Master newer	M	server/Application/Review/Deck/ReviewDeckMulti.cs
Master newer	D	server/Application/Review/Deck/ReviewDeckOutline.cs
Master newer	M	server/Application/Review/Deck/ReviewDeckPrompts.cs
Master newer	D	server/Application/Review/Deck/ReviewDeckQuestions.cs
Master newer	D	server/Application/Review/Deck/ReviewDeckReadFirst.cs
Master newer	D	server/Application/Review/Deck/ReviewDeckReadiness.cs
Master newer	M	server/Application/Review/Deck/ReviewDeckSchema.cs
Master newer	D	server/Application/Review/Deck/ReviewDeckService.Finding.cs
Master newer	M	server/Application/Review/Deck/ReviewDeckService.cs
Master newer	M	server/Application/Review/Deck/ReviewDeckSteps.cs
Master newer	M	server/Application/Review/Deck/ReviewDeckTestPlan.cs
Master newer	M	server/Application/Review/Execution/ReviewChecksWait.cs
Master newer	M	server/Application/Review/Execution/ReviewContextPlanSteps.cs
Master newer	M	server/Application/Review/Execution/ReviewContextPrefetch.cs
Master newer	M	server/Application/Review/Execution/ReviewContextReadRecorder.cs
Master newer	M	server/Application/Review/Execution/ReviewDecideSteps.cs
Master newer	D	server/Application/Review/Execution/ReviewDiffCoverage.cs
Master newer	M	server/Application/Review/Execution/ReviewFixVerifySteps.cs
Master newer	D	server/Application/Review/Execution/ReviewGateChecks.cs
Master newer	M	server/Application/Review/Execution/ReviewIntakeSteps.cs
Master newer	M	server/Application/Review/Execution/ReviewReviewSteps.cs
Master newer	M	server/Application/Review/Execution/ReviewSelectionSteps.cs
Master newer	M	server/Application/Review/Execution/ReviewSummaryRenderer.cs
Master newer	M	server/Application/Review/Execution/ReviewWalk.cs
Master newer	D	server/Application/Review/IReviewFlowCommands.cs
Master newer	D	server/Application/Review/Layers/ReviewBundlePolicies.cs
Master newer	M	server/Application/Review/Layers/ReviewLayerEvidenceRecovery.cs
Master newer	M	server/Application/Review/Layers/ReviewLayerResolver.cs
Master newer	M	server/Application/Review/ReviewArtifactSweeper.cs
Master newer	M	server/Application/Review/ReviewAuditedCodeHost.cs
Master newer	M	server/Application/Review/ReviewBehindNotice.cs
Master newer	M	server/Application/Review/ReviewCodeHostWriteReconciler.cs
Master newer	M	server/Application/Review/ReviewCodeOwners.cs
Master newer	M	server/Application/Review/ReviewContextMap.cs
Master newer	M	server/Application/Review/ReviewCredentialResolver.cs
Master newer	M	server/Application/Review/ReviewCrossCheckDedupe.cs
Master newer	M	server/Application/Review/ReviewDiffAnchors.cs
Master newer	D	server/Application/Review/ReviewDiffSources.cs
Master newer	M	server/Application/Review/ReviewDiffWindow.cs
Master newer	M	server/Application/Review/ReviewDryRunCodeHost.cs
Master newer	M	server/Application/Review/ReviewDtos.cs
Master newer	D	server/Application/Review/ReviewEvalCachePreview.cs
Master newer	M	server/Application/Review/ReviewEvalService.cs
Master newer	M	server/Application/Review/ReviewEvalVariants.cs
Master newer	M	server/Application/Review/ReviewFileClassifier.cs
Master newer	M	server/Application/Review/ReviewFileConventions.cs
Master newer	M	server/Application/Review/ReviewFindingPlacementView.cs
Master newer	M	server/Application/Review/ReviewFixVerifier.cs
Master newer	M	server/Application/Review/ReviewIntake.cs
Master newer	D	server/Application/Review/ReviewKafkaOffsets.cs
Master newer	M	server/Application/Review/ReviewKafkaTriggerConsumer.cs
Master newer	D	server/Application/Review/ReviewOutline.cs
Master newer	M	server/Application/Review/ReviewPackDiff.cs
Master newer	D	server/Application/Review/ReviewPackShards.cs
Master newer	D	server/Application/Review/ReviewPauseExpiryWorker.cs
Master newer	D	server/Application/Review/ReviewPendingRounds.cs
Master newer	M	server/Application/Review/ReviewPolicyLayering.cs
Master newer	M	server/Application/Review/ReviewPolicySettingsValidator.cs
Master newer	D	server/Application/Review/ReviewPoller.Pause.cs
Master newer	M	server/Application/Review/ReviewPoller.PolicyCommands.cs
Master newer	M	server/Application/Review/ReviewPoller.TriggerEvents.cs
Master newer	M	server/Application/Review/ReviewPoller.cs
Master newer	M	server/Application/Review/ReviewQueueFilterService.cs
Master newer	M	server/Application/Review/ReviewQueueSectionService.cs
Master newer	M	server/Application/Review/ReviewReadScope.cs
Master newer	D	server/Application/Review/ReviewRefreshQueue.cs
Master newer	M	server/Application/Review/ReviewRegexChecks.cs
Master newer	D	server/Application/Review/ReviewRepositoryLock.cs
Master newer	M	server/Application/Review/ReviewRunOverrides.cs
Master newer	M	server/Application/Review/ReviewRunQuery.cs
Master newer	D	server/Application/Review/ReviewRunQueue.cs
Master newer	M	server/Application/Review/ReviewRunUrl.cs
Master newer	M	server/Application/Review/ReviewService.cs
Master newer	M	server/Application/Review/ReviewTaskGateway.cs
Master newer	D	server/Application/Review/ReviewTriggerAlerts.cs
Master newer	M	server/Application/Review/ReviewTriggerBudgets.cs
Master newer	M	server/Application/Review/ReviewTriggerDispatcher.cs
Master newer	D	server/Application/Review/ReviewTriggerMetrics.cs
Master newer	M	server/Application/Review/ReviewTriggerRepoFile.cs
Master newer	M	server/Application/Review/ReviewTriggerResolver.cs
Master newer	M	server/Application/Review/ReviewTriggerSnapshot.Files.cs
Master newer	M	server/Application/Review/ReviewTriggerSnapshot.Teams.cs
Master newer	M	server/Application/Review/ReviewTriggerSnapshot.cs
Master newer	M	server/Application/Review/ReviewViewer.cs
Master newer	M	server/Application/Review/ReviewViewerLayerRows.cs
Master newer	M	server/Application/Review/ReviewWebhookEvents.cs
Master newer	M	server/Application/Review/ReviewWorkflowExecutor.cs
Master newer	D	server/Application/Review/Stats/CodeHostCallStats.cs
Master newer	D	server/Application/Review/Stats/ReviewStats.cs
Master newer	D	server/Application/Review/Stats/ReviewStatsService.cs
Master newer	M	server/Application/Services/AgentTaskService.cs
Master newer	R100	server/Application/Core/AntiphonVersion.cs	server/Application/Services/AntiphonVersion.cs
Master newer	M	server/Application/Services/AskService.cs
Master newer	R100	server/Application/Core/DelegationCost.cs	server/Application/Services/DelegationCost.cs
Master newer	R100	server/Application/Core/DelegationUsageRollup.cs	server/Application/Services/DelegationUsageRollup.cs
Master newer	R100	server/Application/Core/DiagnosticsRedactor.cs	server/Application/Services/DiagnosticsRedactor.cs
Master newer	M	server/Application/Services/LandVerificationBuildGraph.evaluation.txt
Master newer	M	server/Application/Services/LandVerificationBuildGraph.manifest.txt
Master newer	M	server/Application/Services/PersonProfiles.cs
Master newer	R100	server/Application/Core/ReviewEvidence.cs	server/Application/Services/ReviewEvidence.cs
Master newer	R100	server/Application/Core/SafeYaml.cs	server/Application/Services/SafeYaml.cs
Master newer	R100	server/Application/Core/ScheduleRecurrence.cs	server/Application/Services/ScheduleRecurrence.cs
Master newer	M	server/Application/Settings/PeopleAvatarSettings.cs
Master newer	M	server/Application/Settings/ReviewContextPlanSettings.cs
Master newer	M	server/Application/Settings/ReviewCredentialSettings.cs
Master newer	M	server/Application/Settings/ReviewFileSettings.cs
Master newer	M	server/Application/Settings/ReviewLayerSettings.cs
Master newer	M	server/Application/Settings/ReviewPolicySettings.cs
Master newer	M	server/Application/Settings/ReviewPollingSettings.cs
Master newer	M	server/Application/Settings/ReviewTriggerSettings.cs
Master newer	D	server/Application/Settings/StoreSettings.cs
Master newer	M	server/Composition/AntiphonComposition.cs
Master newer	M	server/Composition/ObservabilityComposition.cs
Master newer	M	server/Domain/Entities/AskChat.cs
Master newer	D	server/Domain/Entities/ReviewAgentAnswer.cs
Master newer	D	server/Domain/Entities/ReviewCapNotice.cs
Master newer	M	server/Domain/Entities/ReviewDeck.cs
Master newer	M	server/Domain/Entities/ReviewEngine.cs
Master newer	M	server/Domain/Entities/ReviewUserPreference.cs
Master newer	M	server/Infrastructure/Configuration/DatabaseSettings.cs
Master newer	M	server/Infrastructure/Configuration/SettingsValidation.cs
Master newer	M	server/Infrastructure/Data/AppDbContext.cs
Master newer	D	server/Infrastructure/Data/ReviewAgentAnswerStore.cs
Master newer	D	server/Infrastructure/Data/ReviewCapNoticeStore.cs
Master newer	M	server/Infrastructure/Data/ReviewContextReadStore.cs
Master newer	M	server/Infrastructure/Data/ReviewDeckStore.cs
Master newer	M	server/Infrastructure/Data/ReviewEngineModel.cs
Master newer	M	server/Infrastructure/Data/ReviewEvalStore.cs
Master newer	M	server/Infrastructure/Data/ReviewPollingStore.cs
Master newer	M	server/Infrastructure/Data/ReviewServiceStore.cs
Master newer	D	server/Infrastructure/Data/ReviewStatsStore.cs
Master newer	M	server/Infrastructure/Data/ReviewStore.cs
Master newer	M	server/Infrastructure/Data/ReviewTriggerStore.Overrides.cs
Master newer	M	server/Infrastructure/Data/ReviewTriggerStore.cs
Master newer	M	server/Infrastructure/Data/ReviewWorkflowExecutorStore.cs
Master newer	M	server/Infrastructure/Data/SettingOverrideStore.cs
Master newer	M	server/Infrastructure/Review/ClaudeCliProcess.cs
Master newer	M	server/Infrastructure/Review/GitHubCodeHost.cs
Master newer	M	server/Infrastructure/Review/ReviewKafkaEventPublisher.cs
Master newer	D	server/Infrastructure/Store/LocalStore.cs
Master newer	D	server/Infrastructure/Store/LocalStoreSweeper.cs
Master newer	D	server/Migrations/20261216005453_AddStatsDigestPreference.Designer.cs
Master newer	D	server/Migrations/20261216005453_AddStatsDigestPreference.cs
Master newer	D	server/Migrations/20261216113203_AddPauseUntilAndBehindCommits.Designer.cs
Master newer	D	server/Migrations/20261216113203_AddPauseUntilAndBehindCommits.cs
Master newer	D	server/Migrations/20261216155409_AddContextReadCited.Designer.cs
Master newer	D	server/Migrations/20261216155409_AddContextReadCited.cs
Master newer	D	server/Migrations/20261216161443_AddRunEngineVersion.Designer.cs
Master newer	D	server/Migrations/20261216161443_AddRunEngineVersion.cs
Master newer	D	server/Migrations/20261216164858_AddReviewCapNotices.Designer.cs
Master newer	D	server/Migrations/20261216164858_AddReviewCapNotices.cs
Master newer	D	server/Migrations/20261216183507_AddReviewRunPendingRound.Designer.cs
Master newer	D	server/Migrations/20261216183507_AddReviewRunPendingRound.cs
Master newer	D	server/Migrations/20261216210451_AddReviewPeopleDisplay.Designer.cs
Master newer	D	server/Migrations/20261216210451_AddReviewPeopleDisplay.cs
Master newer	D	server/Migrations/20261216220640_AddReviewAgentAnswers.Designer.cs
Master newer	D	server/Migrations/20261216220640_AddReviewAgentAnswers.cs
Master newer	D	server/Migrations/20261217045516_ReviewDeckFindingKey.Designer.cs
Master newer	D	server/Migrations/20261217045516_ReviewDeckFindingKey.cs
Master newer	M	server/Migrations/AppDbContextModelSnapshot.cs
Master newer	M	server/Program.cs
Master newer	M	src/Antiphon.HostCleanup/Checkpoints/CheckpointNativeIo.cs
Master newer	M	src/Antiphon.HostCleanup/Checkpoints/ICheckpointCleanupIo.cs
Master newer	M	src/Antiphon.HostCleanup/Checkpoints/SafeDelete.cs
Master newer	M	src/Antiphon.HostCleanup/Checkpoints/SafeWrite.cs
Master newer	M	src/Antiphon.PtyHost.Protocol/VerificationCustodyStore.cs
Master newer	M	src/Antiphon.Server.Core/Antiphon.Server.Core.csproj
Master newer	M	src/Antiphon.Server.Integrations/Antiphon.Server.Integrations.csproj
Master newer	D	src/Antiphon.Server.Migrations/Antiphon.Server.Migrations.csproj
Master newer	M	src/Antiphon.Server.Persistence/Antiphon.Server.Persistence.csproj
Master newer	D	src/Antiphon.Server.Review/Antiphon.Server.Review.csproj
Master newer	M	src/Antiphon.Server.Runners/Antiphon.Server.Runners.csproj
Master newer	D	tests/Antiphon.E2E/ConfigurationSettingsE2ETests.cs
Master newer	M	tests/Antiphon.E2E/Fixtures/AntiphonAppFixture.cs
Master newer	M	tests/Antiphon.Migrations.Tests/MigrationDatabase.cs
Master newer	M	tests/Antiphon.PtyHost.Tests/VerificationCustodyStoreTests.cs
Master newer	M	tests/Antiphon.ScriptHarnessHost/CheckpointProbes.cs
Master newer	M	tests/Antiphon.Server.Persistence.Tests/Infrastructure/Phase9ReviewWorkflowExecutorStoreTests.cs
Master newer	D	tests/Antiphon.Server.Persistence.Tests/Infrastructure/ReviewStatsStoreTests.cs
Master newer	M	tests/Antiphon.Server.Persistence.Tests/Migrations/AppDbContextModelTests.cs
Master newer	D	tests/Antiphon.Server.Persistence.Tests/Migrations/AskStatsDigestPreferenceSchemaTests.cs
Master newer	D	tests/Antiphon.Server.Persistence.Tests/Migrations/ReviewAgentAnswersSchemaTests.cs
Master newer	D	tests/Antiphon.Server.Persistence.Tests/Migrations/ReviewCapNoticeSchemaTests.cs
Master newer	M	tests/Antiphon.Server.Persistence.Tests/Migrations/ReviewContextReadSchemaTests.cs
Master newer	M	tests/Antiphon.Server.Persistence.Tests/Migrations/SessionTranscriptSummaryMigrationInvariantTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Antiphon.Server.Review.Tests.csproj
Master newer	D	tests/Antiphon.Server.Review.Tests/AssemblyHooks.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewAgentAnswerRecoveryTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewBundlePoliciesTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewCapsTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewDeckDiffTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewDeckDisplayTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewDeckFindingTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewDeckImagesTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewDeckOutlineTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewDeckQuestionsTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewDiffSourceTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewEngineVersionTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewEvalCachePreviewTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewFixEvidenceTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewGateChecksTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewPackShardTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewPackSizeTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewPackSummarisedClassTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewPauseWordingTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewPendingRoundsTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewPeopleDisplayTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewRefreshWorkersTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewReviewerRowsTests.cs
Master newer	D	tests/Antiphon.Server.Review.Tests/Review/ReviewTriggerAlertsTests.cs
Master newer	M	tests/Antiphon.SessionRunner.Tests/RunnerCustodyCrashTests.cs
Master newer	M	tests/Antiphon.Tests.Checkpoints.Contracts/Checkpoints/CheckpointLargeStampTests.cs
Master newer	M	tests/Antiphon.Tests.Support.Core/Antiphon.Tests.Support.Core.csproj
Master newer	M	tests/Antiphon.Tests.Support.Persistence/Antiphon.Tests.Support.Persistence.csproj
Master newer	M	tests/Antiphon.Tests.Tui/AgentTui/AgentTuiDiscoveryTests.cs
Master newer	M	tests/Antiphon.Tests/AgentTui/AgentTuiApiTests.cs
Master newer	M	tests/Antiphon.Tests/Agents/RealCliStubBServerHarness.cs
Master newer	M	tests/Antiphon.Tests/Api/SettingOverridesApiTests.cs
Master newer	M	tests/Antiphon.Tests/ApiKeys/ApiKeyApiTests.cs
Master newer	M	tests/Antiphon.Tests/Application/AgentAttachHerdrTests.cs
Master newer	M	tests/Antiphon.Tests/Application/AgentChannelServiceIntegrationTests.cs
Master newer	M	tests/Antiphon.Tests/Application/AgentPinnedInstructionServiceTests.cs
Master newer	M	tests/Antiphon.Tests/Application/AgentSessionRuntimeTests.Persist.cs
Master newer	M	tests/Antiphon.Tests/Application/AgentSessionRuntimeTests.cs
Master newer	M	tests/Antiphon.Tests/Application/AgentSessionServiceIntegrationTests.cs
Master newer	M	tests/Antiphon.Tests/Application/AgentStartRecoveryTests.cs
Master newer	M	tests/Antiphon.Tests/Application/AgentSupervisionTests.cs
Master newer	M	tests/Antiphon.Tests/Application/AgentTaskLandNotificationRecoveryTests.H5.cs
Master newer	M	tests/Antiphon.Tests/Application/AlertPersistencePostgresTests.cs
Master newer	M	tests/Antiphon.Tests/Application/BoardServiceIntegrationTests.cs
Master newer	M	tests/Antiphon.Tests/Application/BootWedgeRelaunchParityTests.cs
Master newer	M	tests/Antiphon.Tests/Application/CardCorrectionIntegrationTests.cs
Master newer	M	tests/Antiphon.Tests/Application/CardDiagnosisSweepTests.cs
Master newer	M	tests/Antiphon.Tests/Application/CardReviewServiceIntegrationTests.cs
Master newer	M	tests/Antiphon.Tests/Application/CardWorkTransitionServiceTests.cs
Master newer	M	tests/Antiphon.Tests/Application/ChannelBridgeTests.cs
Master newer	M	tests/Antiphon.Tests/Application/ClaudeCredentialProbeDispatcherTests.cs
Master newer	M	tests/Antiphon.Tests/Application/DelegateCheckProbeTests.cs
Master newer	M	tests/Antiphon.Tests/Application/DelegationBriefCeilingPtyTests.cs
Master newer	M	tests/Antiphon.Tests/Application/ExternalTrackerSyncIdentifierTests.cs
Master newer	M	tests/Antiphon.Tests/Application/GrokCredentialProbeDispatcherTests.cs
Master newer	M	tests/Antiphon.Tests/Application/GrokDelegateEndToEndTests.cs
Master newer	M	tests/Antiphon.Tests/Application/GrokRulesLiveMappedDispatchTests.cs
Master newer	M	tests/Antiphon.Tests/Application/GrokSignInRuntimeTests.cs
Master newer	M	tests/Antiphon.Tests/Application/HealthEndpointTests.cs
Master newer	M	tests/Antiphon.Tests/Application/HerdrAlwaysOnChannelParityTests.cs
Master newer	M	tests/Antiphon.Tests/Application/HomeTaskServiceIntegrationTests.cs
Master newer	M	tests/Antiphon.Tests/Application/MultiRunnerRecoveryTests.cs
Master newer	M	tests/Antiphon.Tests/Application/OrchestratorServiceIntegrationTests.cs
Master newer	M	tests/Antiphon.Tests/Application/OrchestratorStateProjectionTests.cs
Master newer	M	tests/Antiphon.Tests/Application/OrchestratorTrackerCadenceTests.cs
Master newer	M	tests/Antiphon.Tests/Application/ParkedMessageSweepServiceTests.cs
Master newer	M	tests/Antiphon.Tests/Application/PhoneHomeMirrorJoinTests.cs
Master newer	M	tests/Antiphon.Tests/Application/PhoneHomeStandingLaunchTests.cs
Master newer	M	tests/Antiphon.Tests/Application/PhoneHomeTaskDispatchProjectionTests.cs
Master newer	M	tests/Antiphon.Tests/Application/PoolProviderProjectionStampTests.cs
Master newer	M	tests/Antiphon.Tests/Application/ProjectReadinessBatchTests.cs
Master newer	M	tests/Antiphon.Tests/Application/QueuedInputWatchdogTests.cs
Master newer	M	tests/Antiphon.Tests/Application/RemoteExecutableLaunchTests.cs
Master newer	M	tests/Antiphon.Tests/Application/ReviewLoopTests.cs
Master newer	M	tests/Antiphon.Tests/Application/ReviewReplyDispatcherTests.cs
Master newer	M	tests/Antiphon.Tests/Application/RolePolicyInvalidValuesCreateTests.cs
Master newer	M	tests/Antiphon.Tests/Application/RolePolicyToolBundleDispatchTests.cs
Master newer	M	tests/Antiphon.Tests/Application/RunAttemptStallDetectorTests.cs
Master newer	M	tests/Antiphon.Tests/Application/RunnerAlarmHostedServiceTests.cs
Master newer	M	tests/Antiphon.Tests/Application/RunnerDefaultTests.cs
Master newer	M	tests/Antiphon.Tests/Application/RunnerGrokCredentialProbeDispatcherTests.cs
Master newer	M	tests/Antiphon.Tests/Application/ScheduleCardActionTests.cs
Master newer	M	tests/Antiphon.Tests/Application/ScheduleEventTriggerTests.cs
Master newer	M	tests/Antiphon.Tests/Application/ScheduleSweepTests.cs
Master newer	M	tests/Antiphon.Tests/Application/SessionGenerationExitTests.cs
Master newer	M	tests/Antiphon.Tests/Application/SessionHealthTests.cs
Master newer	M	tests/Antiphon.Tests/Application/SessionMessageQueueGrokPtyIntegrationTests.cs
Master newer	M	tests/Antiphon.Tests/Application/SessionMessageQueuePtyIntegrationTests.cs
Master newer	M	tests/Antiphon.Tests/Application/SessionMessageQueueServiceTests.cs
Master newer	M	tests/Antiphon.Tests/Application/SessionQueueReceiptPlumbingTests.cs
Master newer	M	tests/Antiphon.Tests/Application/SessionReconciliationServiceTests.cs
Master newer	M	tests/Antiphon.Tests/Application/SessionStateCacheReadTests.cs
Master newer	M	tests/Antiphon.Tests/Application/SessionTerminationSourcePersistenceTests.cs
Master newer	M	tests/Antiphon.Tests/Application/TaskPlatformDispatchTests.cs
Master newer	M	tests/Antiphon.Tests/Application/WatchdogServiceTests.cs
Master newer	M	tests/Antiphon.Tests/Checkpoints/BaselineComparerTests.cs
Master newer	M	tests/Antiphon.Tests/Checkpoints/CheckpointCleanSourceFixture.cs
Master newer	M	tests/Antiphon.Tests/Checkpoints/CheckpointCleanSourceTests.cs
Master newer	M	tests/Antiphon.Tests/Checkpoints/CheckpointReceiptSafetyTests.cs
Master newer	M	tests/Antiphon.Tests/Checkpoints/CheckpointSelectedOutputTests.cs
Master newer	M	tests/Antiphon.Tests/Checkpoints/CheckpointSourceExecutionTests.cs
Master newer	M	tests/Antiphon.Tests/Checkpoints/CheckpointTaskOwnershipTests.cs
Master newer	M	tests/Antiphon.Tests/Checkpoints/CheckpointTempRootSweep.cs
Master newer	M	tests/Antiphon.Tests/Checkpoints/CheckpointTempScopeTests.cs
Master newer	M	tests/Antiphon.Tests/Checkpoints/CheckpointTestScope.cs
Master newer	M	tests/Antiphon.Tests/Checkpoints/CheckpointWarmBuildTests.cs
Master newer	M	tests/Antiphon.Tests/Checkpoints/PlanCoverageBindingTests.cs
Master newer	M	tests/Antiphon.Tests/Checkpoints/PlanCoverageCensusTests.cs
Master newer	M	tests/Antiphon.Tests/Checkpoints/TimingJournalTests.cs
Master newer	D	tests/Antiphon.Tests/Infrastructure/LocalStoreTests.cs
Master newer	M	tests/Antiphon.Tests/Infrastructure/PostgresJitPolicyTests.cs
Master newer	M	tests/Antiphon.Tests/Infrastructure/RunnerSettingsPushTests.cs
Conflict (master version retained)	M	tests/Antiphon.Tests/Invariants/C1514LandingSplitBudgetTests.cs
Master newer	M	tests/Antiphon.Tests/Invariants/C1729LayeringGuardTests.cs
Master newer	M	tests/Antiphon.Tests/Invariants/TestLaneCategoryGuardTests.cs
Master newer	M	tests/Antiphon.Tests/Layering/LayeringGuardEngine.cs
Master newer	M	tests/Antiphon.Tests/Layering/allowlist.txt
Master newer	M	tests/Antiphon.Tests/Layering/layers.txt
Master newer	M	tests/Antiphon.Tests/ProcessSpawnLimitTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/AbfRecommendationTests.cs	tests/Antiphon.Tests/Review/AbfRecommendationTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/AgentTaskReviewGatewayUnitTests.cs	tests/Antiphon.Tests/Review/AgentTaskReviewGatewayUnitTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ApiReviewAgentRunnerTests.cs	tests/Antiphon.Tests/Review/ApiReviewAgentRunnerTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/Card2180NodeVerdictProjectionTests.cs	tests/Antiphon.Tests/Review/Card2180NodeVerdictProjectionTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/CardGrillUpstreamWatchTests.cs	tests/Antiphon.Tests/Review/CardGrillUpstreamWatchTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ClaudeCliCostBasisTests.cs	tests/Antiphon.Tests/Review/ClaudeCliCostBasisTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ClaudeCliFailureTests.cs	tests/Antiphon.Tests/Review/ClaudeCliFailureTests.cs
Master newer	R087	tests/Antiphon.Server.Review.Tests/Review/ClaudeCliTransportTests.cs	tests/Antiphon.Tests/Review/ClaudeCliTransportTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/DbWorkflowOverlayLedgerUnitTests.cs	tests/Antiphon.Tests/Review/DbWorkflowOverlayLedgerUnitTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/DecisionChainTests.cs	tests/Antiphon.Tests/Review/DecisionChainTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/DecisionErrorReasonTests.cs	tests/Antiphon.Tests/Review/DecisionErrorReasonTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/DelegationReviewAgentRunnerUnitTests.cs	tests/Antiphon.Tests/Review/DelegationReviewAgentRunnerUnitTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/FileReviewArtifactStoreTests.cs	tests/Antiphon.Tests/Review/FileReviewArtifactStoreTests.cs
Master newer	D	tests/Antiphon.Tests/Review/GitHubCodeHostTests.Reporting.cs
Master newer	M	tests/Antiphon.Tests/Review/GitHubCodeHostTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/GitHubThreadResolutionTests.cs	tests/Antiphon.Tests/Review/GitHubThreadResolutionTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/NodeDecisionCallsTests.cs	tests/Antiphon.Tests/Review/NodeDecisionCallsTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/OidcSignInCoreTests.cs	tests/Antiphon.Tests/Review/OidcSignInCoreTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewApprovalBarTests.cs	tests/Antiphon.Tests/Review/ReviewApprovalBarTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewApprovalDetailTests.cs	tests/Antiphon.Tests/Review/ReviewApprovalDetailTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewApprovalRationaleTests.cs	tests/Antiphon.Tests/Review/ReviewApprovalRationaleTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewArtifactPrunerLinkTests.cs	tests/Antiphon.Tests/Review/ReviewArtifactPrunerLinkTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewArtifactPrunerTests.cs	tests/Antiphon.Tests/Review/ReviewArtifactPrunerTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewBackgroundLiveSettingsTests.cs	tests/Antiphon.Tests/Review/ReviewBackgroundLiveSettingsTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewBaseMovedScopeTests.cs	tests/Antiphon.Tests/Review/ReviewBaseMovedScopeTests.cs
Master newer	R097	tests/Antiphon.Server.Review.Tests/Review/ReviewBehindNoticeTests.cs	tests/Antiphon.Tests/Review/ReviewBehindNoticeTests.cs
Master newer	M	tests/Antiphon.Tests/Review/ReviewBotRoundLimitGateHoldTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewCallCapTests.cs	tests/Antiphon.Tests/Review/ReviewCallCapTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewCarryForwardTests.cs	tests/Antiphon.Tests/Review/ReviewCarryForwardTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewCategorisationTests.cs	tests/Antiphon.Tests/Review/ReviewCategorisationTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewCategoriseSamplingTests.cs	tests/Antiphon.Tests/Review/ReviewCategoriseSamplingTests.cs
Master newer	R066	tests/Antiphon.Server.Review.Tests/Review/ReviewChasersTests.cs	tests/Antiphon.Tests/Review/ReviewChasersTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewCheckCatalogueInstanceTests.cs	tests/Antiphon.Tests/Review/ReviewCheckCatalogueInstanceTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewCheckLayersTests.cs	tests/Antiphon.Tests/Review/ReviewCheckLayersTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewCheckLinksTests.cs	tests/Antiphon.Tests/Review/ReviewCheckLinksTests.cs
Master newer	R053	tests/Antiphon.Server.Review.Tests/Review/ReviewChecksWaitTests.cs	tests/Antiphon.Tests/Review/ReviewChecksWaitTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewCliProfileProcessTests.cs	tests/Antiphon.Tests/Review/ReviewCliProfileProcessTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewCliProfileTests.cs	tests/Antiphon.Tests/Review/ReviewCliProfileTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewCliTranscriptTests.cs	tests/Antiphon.Tests/Review/ReviewCliTranscriptTests.cs
Master newer	R089	tests/Antiphon.Server.Review.Tests/Review/ReviewCodeOwnersTests.cs	tests/Antiphon.Tests/Review/ReviewCodeOwnersTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewCommandAdmissionTests.cs	tests/Antiphon.Tests/Review/ReviewCommandAdmissionTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewCommandNodeTests.cs	tests/Antiphon.Tests/Review/ReviewCommandNodeTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewConfigBaselineTests.cs	tests/Antiphon.Tests/Review/ReviewConfigBaselineTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewContextMapTests.cs	tests/Antiphon.Tests/Review/ReviewContextMapTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewContextPlanTests.cs	tests/Antiphon.Tests/Review/ReviewContextPlanTests.cs
Master newer	R073	tests/Antiphon.Server.Review.Tests/Review/ReviewContextPrefetchTests.cs	tests/Antiphon.Tests/Review/ReviewContextPrefetchTests.cs
Master newer	D	tests/Antiphon.Tests/Review/ReviewContextReplayTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewConversationRepliesTests.cs	tests/Antiphon.Tests/Review/ReviewConversationRepliesTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewCostFooterTests.cs	tests/Antiphon.Tests/Review/ReviewCostFooterTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewCostReportTests.cs	tests/Antiphon.Tests/Review/ReviewCostReportTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewCostSummaryTests.cs	tests/Antiphon.Tests/Review/ReviewCostSummaryTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewCredentialHotReloadTests.cs	tests/Antiphon.Tests/Review/ReviewCredentialHotReloadTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewCredentialProfileTests.cs	tests/Antiphon.Tests/Review/ReviewCredentialProfileTests.cs
Master newer	R085	tests/Antiphon.Server.Review.Tests/Review/ReviewCrossCheckDedupeTests.cs	tests/Antiphon.Tests/Review/ReviewCrossCheckDedupeTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewDeckEvalTests.cs	tests/Antiphon.Tests/Review/ReviewDeckEvalTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewDeckGenerationTests.cs	tests/Antiphon.Tests/Review/ReviewDeckGenerationTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewDeckKindsTests.cs	tests/Antiphon.Tests/Review/ReviewDeckKindsTests.cs
Master newer	R071	tests/Antiphon.Server.Review.Tests/Review/ReviewDeckPromptTests.cs	tests/Antiphon.Tests/Review/ReviewDeckPromptTests.cs
Master newer	D	tests/Antiphon.Tests/Review/ReviewDeckSlideTests.cs
Master newer	R096	tests/Antiphon.Server.Review.Tests/Review/ReviewDeckTests.cs	tests/Antiphon.Tests/Review/ReviewDeckTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewDeltaReviewedHeadTests.cs	tests/Antiphon.Tests/Review/ReviewDeltaReviewedHeadTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewDependencyGraphTests.cs	tests/Antiphon.Tests/Review/ReviewDependencyGraphTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewDependencyRestoreSandboxTests.cs	tests/Antiphon.Tests/Review/ReviewDependencyRestoreSandboxTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewDependencyRestoreTests.cs	tests/Antiphon.Tests/Review/ReviewDependencyRestoreTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewDiffWindowTests.cs	tests/Antiphon.Tests/Review/ReviewDiffWindowTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewDisputesTests.cs	tests/Antiphon.Tests/Review/ReviewDisputesTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewDryRunStatusParseTests.cs	tests/Antiphon.Tests/Review/ReviewDryRunStatusParseTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewEffectiveConfigTests.cs	tests/Antiphon.Tests/Review/ReviewEffectiveConfigTests.cs
Master newer	M	tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.Chasers.cs
Master newer	M	tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.Deck.cs
Master newer	D	tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.DeckFinding.cs
Master newer	M	tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.DeckIncremental.cs
Master newer	M	tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.DeckKinds.cs
Master newer	M	tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.DeckLazy.cs
Master newer	D	tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.DeckReadiness.cs
Master newer	D	tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.DiffCoverage.cs
Master newer	D	tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.EvalCachePreview.cs
Master newer	D	tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.GateChecks.cs
Master newer	D	tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.Interrupted.cs
Master newer	D	tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.PeopleDisplay.cs
Master newer	M	tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.Publish.cs
Master newer	M	tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.RefreshRaces.cs
Master newer	D	tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.RefusedDiff.cs
Master newer	D	tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.StatsDigests.cs
Master newer	D	tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.StatsPeriods.cs
Master newer	M	tests/Antiphon.Tests/Review/ReviewEndToEndFakes.cs
Master newer	M	tests/Antiphon.Tests/Review/ReviewEvalBudgetTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewEvalCaseFormatTests.cs	tests/Antiphon.Tests/Review/ReviewEvalCaseFormatTests.cs
Master newer	R098	tests/Antiphon.Server.Review.Tests/Review/ReviewEvalCaseSnapshotTests.cs	tests/Antiphon.Tests/Review/ReviewEvalCaseSnapshotTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewEvalImportTests.cs	tests/Antiphon.Tests/Review/ReviewEvalImportTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewEvalPinnedHeadTests.cs	tests/Antiphon.Tests/Review/ReviewEvalPinnedHeadTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewEvalServiceUnitTests.cs	tests/Antiphon.Tests/Review/ReviewEvalServiceUnitTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewExtensionTests.cs	tests/Antiphon.Tests/Review/ReviewExtensionTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewExternalTwinsTests.cs	tests/Antiphon.Tests/Review/ReviewExternalTwinsTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewFactsBlockTests.cs	tests/Antiphon.Tests/Review/ReviewFactsBlockTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewFileAndArtifactLiveSettingsTests.cs	tests/Antiphon.Tests/Review/ReviewFileAndArtifactLiveSettingsTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewFileClassifierTests.cs	tests/Antiphon.Tests/Review/ReviewFileClassifierTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewFileConventionsTests.cs	tests/Antiphon.Tests/Review/ReviewFileConventionsTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewFinalPromptCacheHitTests.cs	tests/Antiphon.Tests/Review/ReviewFinalPromptCacheHitTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewFinalPromptServiceUnitTests.cs	tests/Antiphon.Tests/Review/ReviewFinalPromptServiceUnitTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewFinalPromptTests.cs	tests/Antiphon.Tests/Review/ReviewFinalPromptTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewFindingPlacementViewTests.cs	tests/Antiphon.Tests/Review/ReviewFindingPlacementViewTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewFindingSyncUnitTests.cs	tests/Antiphon.Tests/Review/ReviewFindingSyncUnitTests.cs
Master newer	R095	tests/Antiphon.Server.Review.Tests/Review/ReviewFixVerifierTests.cs	tests/Antiphon.Tests/Review/ReviewFixVerifierTests.cs
Master newer	M	tests/Antiphon.Tests/Review/ReviewGateAskIdentityDeliveryTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewGateReasonsTests.cs	tests/Antiphon.Tests/Review/ReviewGateReasonsTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewGateSummaryTests.cs	tests/Antiphon.Tests/Review/ReviewGateSummaryTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewGuardTests.cs	tests/Antiphon.Tests/Review/ReviewGuardTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewHeadRunRuleTests.cs	tests/Antiphon.Tests/Review/ReviewHeadRunRuleTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewIdentityMapperTests.cs	tests/Antiphon.Tests/Review/ReviewIdentityMapperTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewImageRevisionReaderTests.cs	tests/Antiphon.Tests/Review/ReviewImageRevisionReaderTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewIntakeGitTests.cs	tests/Antiphon.Tests/Review/ReviewIntakeGitTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewIntakeResolutionServiceUnitTests.cs	tests/Antiphon.Tests/Review/ReviewIntakeResolutionServiceUnitTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewIntakeResolverTests.cs	tests/Antiphon.Tests/Review/ReviewIntakeResolverTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewIntakeTextParserTests.cs	tests/Antiphon.Tests/Review/ReviewIntakeTextParserTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewKafkaTriggerTests.cs	tests/Antiphon.Tests/Review/ReviewKafkaTriggerTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewLayerBundleTests.cs	tests/Antiphon.Tests/Review/ReviewLayerBundleTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewLayerCandidateEvalTests.cs	tests/Antiphon.Tests/Review/ReviewLayerCandidateEvalTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewLayerDriftTests.Keyed.cs	tests/Antiphon.Tests/Review/ReviewLayerDriftTests.Keyed.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewLayerDriftTests.cs	tests/Antiphon.Tests/Review/ReviewLayerDriftTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewLayerReMergeTests.Evidence.cs	tests/Antiphon.Tests/Review/ReviewLayerReMergeTests.Evidence.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewLayerReMergeTests.Gate.cs	tests/Antiphon.Tests/Review/ReviewLayerReMergeTests.Gate.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewLayerReMergeTests.cs	tests/Antiphon.Tests/Review/ReviewLayerReMergeTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewLayerSelectionTests.cs	tests/Antiphon.Tests/Review/ReviewLayerSelectionTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewLearnBackfillServiceUnitTests.cs	tests/Antiphon.Tests/Review/ReviewLearnBackfillServiceUnitTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewLearnEvalServiceUnitTests.cs	tests/Antiphon.Tests/Review/ReviewLearnEvalServiceUnitTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewLearnEvalTests.cs	tests/Antiphon.Tests/Review/ReviewLearnEvalTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewLearnProposalTests.cs	tests/Antiphon.Tests/Review/ReviewLearnProposalTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewLearnSafeEnablementTests.cs	tests/Antiphon.Tests/Review/ReviewLearnSafeEnablementTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewLearnSelfLearningTests.cs	tests/Antiphon.Tests/Review/ReviewLearnSelfLearningTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewLearnServiceUnitTests.cs	tests/Antiphon.Tests/Review/ReviewLearnServiceUnitTests.cs
Master newer	M	tests/Antiphon.Tests/Review/ReviewMirrorCheckoutTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewModelCacheExplainerUnitTests.cs	tests/Antiphon.Tests/Review/ReviewModelCacheExplainerUnitTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewModelCacheManifestTests.cs	tests/Antiphon.Tests/Review/ReviewModelCacheManifestTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewModelCacheTests.cs	tests/Antiphon.Tests/Review/ReviewModelCacheTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewModelPricingTests.cs	tests/Antiphon.Tests/Review/ReviewModelPricingTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewModelRoutingTests.cs	tests/Antiphon.Tests/Review/ReviewModelRoutingTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewOpenGateDtoTests.cs	tests/Antiphon.Tests/Review/ReviewOpenGateDtoTests.cs
Master newer	R075	tests/Antiphon.Server.Review.Tests/Review/ReviewPackDiffTests.cs	tests/Antiphon.Tests/Review/ReviewPackDiffTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewPackageSourcesTests.cs	tests/Antiphon.Tests/Review/ReviewPackageSourcesTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewParsedDataProducerTests.cs	tests/Antiphon.Tests/Review/ReviewParsedDataProducerTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewPolicyBundleEditTests.cs	tests/Antiphon.Tests/Review/ReviewPolicyBundleEditTests.cs
Master newer	R091	tests/Antiphon.Server.Review.Tests/Review/ReviewPolicyLayeringTests.cs	tests/Antiphon.Tests/Review/ReviewPolicyLayeringTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewPolicyPathLabelTests.cs	tests/Antiphon.Tests/Review/ReviewPolicyPathLabelTests.cs
Master newer	D	tests/Antiphon.Tests/Review/ReviewPollingApiTests.CapNotices.cs
Master newer	M	tests/Antiphon.Tests/Review/ReviewPollingApiTests.Checks.cs
Master newer	D	tests/Antiphon.Tests/Review/ReviewPollingApiTests.Pause.cs
Master newer	D	tests/Antiphon.Tests/Review/ReviewPollingApiTests.PauseUntil.cs
Master newer	D	tests/Antiphon.Tests/Review/ReviewPollingApiTests.PendingRound.cs
Master newer	D	tests/Antiphon.Tests/Review/ReviewPollingApiTests.RefreshWorkers.cs
Master newer	M	tests/Antiphon.Tests/Review/ReviewPollingApiTests.RoundMissed.cs
Master newer	M	tests/Antiphon.Tests/Review/ReviewPollingApiTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewPromptChangeServiceUnitTests.cs	tests/Antiphon.Tests/Review/ReviewPromptChangeServiceUnitTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewPromptInputTests.cs	tests/Antiphon.Tests/Review/ReviewPromptInputTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewPromptNodeTests.Chain.cs	tests/Antiphon.Tests/Review/ReviewPromptNodeTests.Chain.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewPromptNodeTests.cs	tests/Antiphon.Tests/Review/ReviewPromptNodeTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewPromptOutputSchemaTests.cs	tests/Antiphon.Tests/Review/ReviewPromptOutputSchemaTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewPromptPatchTests.cs	tests/Antiphon.Tests/Review/ReviewPromptPatchTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewPromptPrefixCacheTests.cs	tests/Antiphon.Tests/Review/ReviewPromptPrefixCacheTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewProxyAnchorTests.cs	tests/Antiphon.Tests/Review/ReviewProxyAnchorTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewPublishSummaryTests.cs	tests/Antiphon.Tests/Review/ReviewPublishSummaryTests.cs
Master newer	R068	tests/Antiphon.Server.Review.Tests/Review/ReviewQueueFilterServiceTests.cs	tests/Antiphon.Tests/Review/ReviewQueueFilterServiceTests.cs
Master newer	R098	tests/Antiphon.Server.Review.Tests/Review/ReviewQueueSectionServiceTests.cs	tests/Antiphon.Tests/Review/ReviewQueueSectionServiceTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewReadScopeTests.cs	tests/Antiphon.Tests/Review/ReviewReadScopeTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewRegexCheckTests.cs	tests/Antiphon.Tests/Review/ReviewRegexCheckTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewReplyDeferralTests.cs	tests/Antiphon.Tests/Review/ReviewReplyDeferralTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewRepoPolicyTests.cs	tests/Antiphon.Tests/Review/ReviewRepoPolicyTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewReviewerInstructionsTests.cs	tests/Antiphon.Tests/Review/ReviewReviewerInstructionsTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewReviewerSessionTests.cs	tests/Antiphon.Tests/Review/ReviewReviewerSessionTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewReviewerSlotsTests.cs	tests/Antiphon.Tests/Review/ReviewReviewerSlotsTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewRiskTierTests.cs	tests/Antiphon.Tests/Review/ReviewRiskTierTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewRoutedGroupingTests.cs	tests/Antiphon.Tests/Review/ReviewRoutedGroupingTests.cs
Master newer	R094	tests/Antiphon.Server.Review.Tests/Review/ReviewRunQueryTests.cs	tests/Antiphon.Tests/Review/ReviewRunQueryTests.cs
Master newer	D	tests/Antiphon.Tests/Review/ReviewRunQueueTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewRunSectionsTests.cs	tests/Antiphon.Tests/Review/ReviewRunSectionsTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewShadowCheckTests.cs	tests/Antiphon.Tests/Review/ReviewShadowCheckTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewShippedChangesTests.cs	tests/Antiphon.Tests/Review/ReviewShippedChangesTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewShippedDeltaDetectionTests.cs	tests/Antiphon.Tests/Review/ReviewShippedDeltaDetectionTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewShippedLinksTests.cs	tests/Antiphon.Tests/Review/ReviewShippedLinksTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewShippedRangeSelectionTests.cs	tests/Antiphon.Tests/Review/ReviewShippedRangeSelectionTests.cs
Master newer	M	tests/Antiphon.Tests/Review/ReviewSignInApiTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewSimpleChangeTests.cs	tests/Antiphon.Tests/Review/ReviewSimpleChangeTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewSizeTests.cs	tests/Antiphon.Tests/Review/ReviewSizeTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewSourceConversionTests.cs	tests/Antiphon.Tests/Review/ReviewSourceConversionTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewSourceWatcherTests.cs	tests/Antiphon.Tests/Review/ReviewSourceWatcherTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewStateTemplateTests.cs	tests/Antiphon.Tests/Review/ReviewStateTemplateTests.cs
Master newer	D	tests/Antiphon.Tests/Review/ReviewStatsTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewStoredCredentialTests.cs	tests/Antiphon.Tests/Review/ReviewStoredCredentialTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewSummaryDetailsTests.cs	tests/Antiphon.Tests/Review/ReviewSummaryDetailsTests.cs
Master newer	R099	tests/Antiphon.Server.Review.Tests/Review/ReviewSummaryLayoutTests.cs	tests/Antiphon.Tests/Review/ReviewSummaryLayoutTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewSupersededUsageTests.cs	tests/Antiphon.Tests/Review/ReviewSupersededUsageTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewThreadRulesTests.cs	tests/Antiphon.Tests/Review/ReviewThreadRulesTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewThreadVerdictTests.cs	tests/Antiphon.Tests/Review/ReviewThreadVerdictTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewTraceCostTests.cs	tests/Antiphon.Tests/Review/ReviewTraceCostTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewTraceDiffMapperTests.cs	tests/Antiphon.Tests/Review/ReviewTraceDiffMapperTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewTraceExportTests.cs	tests/Antiphon.Tests/Review/ReviewTraceExportTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewTraceOtlpExporterTests.cs	tests/Antiphon.Tests/Review/ReviewTraceOtlpExporterTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewTracePropagationTests.cs	tests/Antiphon.Tests/Review/ReviewTracePropagationTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewTraceSessionSpansTests.cs	tests/Antiphon.Tests/Review/ReviewTraceSessionSpansTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewTraceViewerSettingsTests.cs	tests/Antiphon.Tests/Review/ReviewTraceViewerSettingsTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewTranscriptLookupsTests.cs	tests/Antiphon.Tests/Review/ReviewTranscriptLookupsTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewTranscriptReadsTests.cs	tests/Antiphon.Tests/Review/ReviewTranscriptReadsTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewTriggerAuthorTests.cs	tests/Antiphon.Tests/Review/ReviewTriggerAuthorTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewTriggerOwnerPositionTests.cs	tests/Antiphon.Tests/Review/ReviewTriggerOwnerPositionTests.cs
Master newer	M	tests/Antiphon.Tests/Review/ReviewTriggerPolicyApiTests.Budgets.cs
Master newer	M	tests/Antiphon.Tests/Review/ReviewTriggerPolicyApiTests.cs
Master newer	R084	tests/Antiphon.Server.Review.Tests/Review/ReviewTriggerResolverTests.cs	tests/Antiphon.Tests/Review/ReviewTriggerResolverTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewTriggerSizeGuardTests.cs	tests/Antiphon.Tests/Review/ReviewTriggerSizeGuardTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewTriggerSpendBudgetTests.cs	tests/Antiphon.Tests/Review/ReviewTriggerSpendBudgetTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewTrustedProxyViewerTests.cs	tests/Antiphon.Tests/Review/ReviewTrustedProxyViewerTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewUnreviewedChangeTests.cs	tests/Antiphon.Tests/Review/ReviewUnreviewedChangeTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewVerificationTests.cs	tests/Antiphon.Tests/Review/ReviewVerificationTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewVerifyUnitsTests.cs	tests/Antiphon.Tests/Review/ReviewVerifyUnitsTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewViewerIdentityCatalogTests.cs	tests/Antiphon.Tests/Review/ReviewViewerIdentityCatalogTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewViewerIdentityServiceTests.cs	tests/Antiphon.Tests/Review/ReviewViewerIdentityServiceTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewWalkUnitTests.cs	tests/Antiphon.Tests/Review/ReviewWalkUnitTests.cs
Master newer	R098	tests/Antiphon.Server.Review.Tests/Review/ReviewWorkflowExecutorUnitTests.cs	tests/Antiphon.Tests/Review/ReviewWorkflowExecutorUnitTests.cs
Master newer	R098	tests/Antiphon.Server.Review.Tests/Review/ReviewWorkflowOverlayReMergeTests.cs	tests/Antiphon.Tests/Review/ReviewWorkflowOverlayReMergeTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewWorkflowOverlayTests.cs	tests/Antiphon.Tests/Review/ReviewWorkflowOverlayTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewWorkflowRoutingTests.cs	tests/Antiphon.Tests/Review/ReviewWorkflowRoutingTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewWorkflowValidatorTests.Publish.cs	tests/Antiphon.Tests/Review/ReviewWorkflowValidatorTests.Publish.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ReviewWorkflowValidatorTests.cs	tests/Antiphon.Tests/Review/ReviewWorkflowValidatorTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/SafeYamlTests.cs	tests/Antiphon.Tests/Review/SafeYamlTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/ScriptedCodeHostTests.cs	tests/Antiphon.Tests/Review/ScriptedCodeHostTests.cs
Master newer	R100	tests/Antiphon.Server.Review.Tests/Review/TranscriptTraceContentTests.cs	tests/Antiphon.Tests/Review/TranscriptTraceContentTests.cs
Master newer	M	tests/Antiphon.Tests/Scripts/RcBoundaryChunkIdTests.cs
Master newer	D	tests/Antiphon.Tests/Scripts/RcExpectedSkipHistoryTests.cs
Master newer	M	tests/Antiphon.Tests/Scripts/ReleaseGateFixture.cs
Master newer	M	tests/Antiphon.Tests/Scripts/ReleaseGatePlatformTests.cs
Master newer	M	tests/Antiphon.Tests/Scripts/TestSelectionCatalogTests.cs
Master newer	M	tests/Antiphon.Tests/TeamHome/FlowApiTests.cs
Master newer	M	tests/Antiphon.Tests/TestHelpers/AgentControlServiceFixture.cs
Master newer	M	tests/Antiphon.Tests/TestHelpers/AntiphonWebAppFactory.cs
Master newer	M	tests/Antiphon.Tests/TestHelpers/BridgeQueueHarness.cs
Master newer	M	tests/Antiphon.Tests/TestHelpers/CheckCompactionCrashWorker.cs
Master newer	M	tests/Antiphon.Tests/TestHelpers/PhoneHomeTestHost.cs
Master newer	M	tests/Antiphon.Tests/TestHelpers/Ports/InMemoryReviewStore.cs
Master newer	M	tests/Antiphon.Tests/TestHelpers/RemoteControlPtyLane.cs
Master newer	M	tests/Antiphon.Tests/TestHelpers/RemoteWorkspacePreparerFixture.cs
Master newer	M	tests/Antiphon.Tests/TestHelpers/SessionStateTestFixture.cs
Master newer	M	tests/Antiphon.Tests/TestHelpers/TestDbFixtureLifecycle.cs
Master newer	M	tests/Antiphon.Tests/TestHelpers/TestMigrationFingerprint.cs
Master newer	M	tests/Antiphon.Tests/TestHelpers/TestMigrationFingerprintTests.cs
Master newer	M	tests/Antiphon.Tests/TestHelpers/TranscriptHotPathFixture.cs
Master newer	M	tests/Shared/expected-duration-roster.json
Conflict (master version retained)	M	tests/derived-impact-index.json
Master newer	M	tests/rc-project-categories.json
Master newer	M	tests/test-execution-policy.json
Master newer	M	tests/test-selection-policy.json
Master newer	M	tools/Antiphon.Checkpoints/CheckpointApp.cs
Master newer	M	tools/Antiphon.Checkpoints/Commands/InspectTempCommand.cs
Master newer	M	tools/Antiphon.Checkpoints/Coverage/TestAssertionIndex.cs
Master newer	M	tools/Antiphon.Checkpoints/Program.cs
```

</details>

### Master commit census

Each entry represents a commit reachable from master outside the RC pin. This includes master commits patch-equivalent to RC cherry-picks. The path-based classification treats test changes with accompanying narrative as test only. A commit touching a product path is product or mixed even if its subject says test.

<details>
<summary>Test only (95)</summary>

```text
b11603ef36e2f8a8ecd9f100ed47832d3985606b test(review): restore accessible path editor button checks
f46d1d2048d3363d2f076920f689606c0f5e4c27 test(review): separate path previews from validation and removal
dc5e0bf703396658442d72df1bc5a84b93ba945a test(review): dispatch the path editor events under test directly
e29d498caddca2fba1ffe1823a4e8174054ddd72 test(review): settle path editor queries and reuse scoped controls
b1496e069b96321177a5761a7f2e86cad6a51c39 test(review): avoid per-character renders in path entry scenario
8dbb273c496b843551cda6fafad08f2b018d2420 Cover restarted runner import with a publication handle still open
698918270d555596f3b1c732000a9d74cec4087a Reproduce custody receipt sharing violations during Windows publication
a2ff13100411651e03b5a772e6c157e391fe7096 test(checkpoints): pin the listed tree check's enumeration options
aa2b58e02c72d3e4254640327db9aa2f282f145b test(checkpoints): one root per census test, a fresh folder per world
964d793217a0d97e1aa1863f4486db286265e4e1 test(checkpoints): classify teardown entries from the directory listing
8e0a50ab71ea51b6d3628f1d6397b4834b53a38a test(review): race unenrolled polling against manual catch-up (CARD-2555 D2)
548a4225f75375f528343b16f6a2195beef94b5c test(review): give chronologically ordered cap refusals distinct fake timestamps (CARD-2555 R-1)
019fb85c263d8fc93c8d658a985d6440f36ea43e test(review): match the complete paused status to its outbox write ID (CARD-2555 D1)
85000027a21471337de0abffd44ae314780e364c test(review): require failed Resume to preserve the pause and hold pushes (CARD-2555 D1)
dbd2a7f1deff3aef7347f413d7c730340d582623 test(review): require a single counted behind notice through replacement pushes and catch-up (CARD-2555)
15c14e6179871550e23cb3968122bdaf2c6600de test(review): require queue menu reasons, refusal and badge refresh for both roles (CARD-2555)
f7bbac50c5d1dafa1d636e9ca34fdef0d16795bf test(review): capture ignored Resume reasons and missing confirmation (CARD-2555)
50adab551876e23f85d02881d8138e807d49ee20 test(review): cover screenshot sends in code host history (CARD-2574)
37a4a580f3a1e8e9d214347adc78ad68aa845acb test(review): require an empty denial for unsigned code host reports by default (CARD-2574)
826c259bf93227bc091d2e873da191ea7e3ee804 test(review): specify bounded GitHub operator reporting and exported percentiles (CARD-2574)
da4604707f7feecac3cd17a4602bfdfdb3cf1997 test(checkpoints): review fixes for round 33 child cuts
ee5c30b498c13b574c59df89b98da07e51b813e6 test(checkpoints): skip-worktree head-row refusal through the in-memory git
dd94d7c72f520250b71371a58bfc10b04e4db0c5 test(checkpoints): fixture host/git snapshots in CheckpointSourceExecutionTests
bf399dd51a26aab570567e84e911aa156dba969a test(checkpoints): run the blank-identity receipt cases in process
f22394a8885bb2f7db9e041ac544842648fc393b test(team-home): the plan test's cleanup waits out the dispatcher's landing.lock
117f3f7f0783b6c2ab8fee22003c78805738c428 test(checkpoints): report TimingJournal child failures instead of aborting
37486be8deec3a22173f37649b58a847d087d7a0 test(checkpoints): run the TimingJournal cross-process children on the staged dotnet host
086661e1d9a1653fce89d756cc29c5dac3899f85 test(checkpoints): say the WarmBuild priority is run-wide, bounded by the git limiter
91739ea70fcc0227a1347de081db9a68f4bce833 test(checkpoints): dispatch CheckpointWarmBuildTests first in the git lane
83720b0de627f94a7f479fbe1296859db39de23f test(review): require safe GitHub caller and delivery attribution (CARD-2574)
6bd761251f7562582b43cb61140b9ce5fc6d92a8 test(review): use expression-tree compatible decision checks after CS8122 (CARD-2561)
d58635cfab3cdc6ff2301636fbdd632fa77f706b test(review): exercise deck opens and historical writes after simple waits end (CARD-2561)
c155048b7f5c5cb147b6c6d548bad552881775ce test(review): distinguish a completed downstream bypass from required and pending paths (2561 F4)
2ba7360ffd34caa8529da273c97d82451e39b927 test(review): reproduce next-round slide graph drift and unusable legacy hits (2561 F3)
6f8f85085ae8db3b59d824e8d840917239e678a3 test(review): expose stale selection during a mounted same-head round (2561 F2)
b8fdab21639c090a2c705f76442a2f55acc4ccdf fix(review): close owned dry runs in teardown and seed complete simple decisions (2561 F1)
6a7879d2a57197c703d0fa2b8c0904cfb47f205d test(review): reproduce lost per-kind retry and delayed navigation (2561 F5)
a393d9a0434a7d87f167cf75325ee19fea167410 test(review): distinguish selected simple routes that still require decisions (2561 F4)
f05cc97844f55f9c6a65e4f7af9ebbdf7aa1efd9 test(review): catch premature slide, workflow and automatic deck writes (2561 F3)
0963023c84d289a63f00aa15a48c56bdf7aaa9dc test(review): expose implicit same-head deck selection during recheck (2561 F2)
485a2a424f01b36935261aed8fef1b8dd6e599d3 test(review): pin reclaimable simple-change output alongside the two recovery regressions (2561 F1)
16d75f4aefbbc8bfab3886a1e366682a3726ff0e test(checkpoints): allocate checkpoint test roots one level below the drive root on Windows
3e3c998a1d519de3e029a44a464d9618857bdded test(review): reproduce listener, clock and uncached 304 defects (CARD-2574 D-1/D-2)
9240af114c750245c0ff570c274f39adf115d451 test(review): specify per-call GitHub HTTP measurements before instrumentation (CARD-2574)
09d08f475fba1aaa7aa04deb4ab8abdceb99aaaf CARD-2554 Guard the optional ReviewService poller and preceding constructor parameters
966b309eeafc7ef620d6bbc9b0516efb42705a11 CARD-2554 cover dry runs, overlapping Sync and pause replacement before repair
4ac0575dd46687595b0c97d98b4b3e4844779ef7 CARD-2554 Cover paused refreshes, claimed commands and approval status on master before fixes
f8777e20e1d4b662c4c66beaa17e1592249680dd test(settings): expose row overwrites from padded scopes and unsafe indices (CARD-2547)
047606c551e1954134dce0d18d366500a6c56514 test(settings): register the row E2E and reconcile the CARD-2548 gap in its exact roster (CARD-2547)
9cc5b60ea2c7504f82763944fd705a7a89b58257 test(settings): require atomic list row creation and removal in Configuration (CARD-2547)
15f32aaf69293e80c6d86525c773cbedb0f91d1d CARD-2569 Reproduce slide staleness, Git path collisions and coverage crowding out story inputs
272a11a422ca6f1af876045cf76aac6a1e41c9a5 test(CARD-2569): expose lost production hunks, missing deck coverage and ignored diff budgets
d7eed973635bc9317c152c5fa16216047a278bda fix: pin CARD-2548's user-secrets E2E witness on the C1584 roster and cost row
943d66ba69647a0043ba98e8ac62cb9ab8ed80da test(nightly): reproduce tolerated exit 8 in dispatch and failure history (CARD-2538)
756ff745616025a591a38bd8806cb28fbfeac78c test(review): check author and approver through their accessible profile links
2c1ffc323737ef2b6ff4bf5dcba94b5031c15a07 Capture the default stats digest preference in the Inbox story
1fb3fda96ed16bc34120a22b7d0c90c9ee9c0146 Isolate attention story counts from shared host activity
3246a7dc846fc18b95e1a80e54d9d999a761f5d6 fix(tests): tag ReviewPauseWordingTests Unit (GitHub #297)
c5e5e829f0dbcd2bf787bb87b36ccb3e1ce33f57 test(review): GitHub #306 - a ruleset-only branch behind a protection 404 has a complete required list
1367641b36044ecd28670294c4a2eae9860eceef fix(tests): GH300 gate-checks test reads a branch protection with no required check
07e9b037786df3299be257f291b9d55d6e839497 test(CARD-2553): require personal chasers to respect synced team scope (#304)
14954cf886de8201c6b6b8cd0d6636a0b9639339 test(review): run replay coverage in the assembly with both planner and database access
80eb6552eab04a6127c513109335118f7bfad505 test(review): reproduce inflated context evidence from local replays (CARD-2552)
5a396e5b83b24d621a1e9d0d9bb8d04f0d20a35a test(review): reproduce shard and package prompt span failures (#309)
3c1ae51a396451f8a9674af3bbdc56f2bc70ca7e test(client): cover run trace collapse in shared URLs before changing local state (CARD-2478)
e113838cb15b3a9136c8beae55f3f75573d79d15 test(CARD-2557): exercise branch check recovery and default wait before the fix
171afcf8b95340a8a359a853026a3d17541fd7ff test(review): isolate stats seeds after red run showed shared recipient leakage
baac1dbc2d0d2b20d5c02b59bcef87fc0349a12b test(review): pin missing stats digest behaviour before CARD-2556 fixes
d937bd58f4b853537f14c07481eabb2a98952282 test(rc): calibrate gate and repair replay deadlines for cold graph setup
826fed994178450a5dcffc9b4f5ed4b6866c32b0 fix(tests): isolate direct investigation sweeps from global candidate discovery
84b9ce0619b2eab1ad5e09f7a0a1f5e097733e2f test(g91): expose global sweep writes to an unclaimed session fixture
5e54c52f7f94c391563c57a81a0a1fe4b0aba1de test(CARD-0410): separate first-request routing from the consumer identity budget
4385c0649d126eda15dd589a53bd89335f6e2368 test(queue): wait for guarded Claude input readiness before receipt scenarios
e5a9ed653af739f817cfd3772e39333247f80ad0 test(queue): reproduce receipt fixture accepting FakeClaude's banner before composer paint
48d2f8a2e9045a16a8cb8d529a3e2543715b93a2 test(CARD-2534): the ci-green API test waits for the saved bot-approve summary, not only the scripted approval (race)
9bfdd887d9360f6887dc53708230dc40590cc1d7 test(CARD-2534): all mode with only ignored RequiredChecks: a failed reported build fails, a passed one stays unknown
7fc3de1247d705e4ced97d5770052580b82c7722 test(CARD-2534): red: ignored-only RequiredChecks, refused checks read, ruleset 403 and ci-green witnesses (Review 40574444 D-1..D-4)
65f6af11fb5b88c9d550bd300450958443bb50e2 test: the C284 chaser test reads its own team's digest, not every digest on the channel
555fd92c84d7a1e5261b24842a861869715582c0 fix(contracts): CARD-2548 ask-preferences fixture carries GitHub #284's chasers field
7024b3bd5e3c4a4ada9fa980a180671f30427574 fix(e2e): CARD-2548 the E2E host drops the machine's user-secrets store
72c4d7f5b5bed3047bbd9c1f087e9d13b0ac62a3 test(e2e): CARD-2548 witness that the shared E2E host reads no user-secrets store (red)
fbed2c2a68bbd6fe2237dee5c4a744cd87859b3e test(CARD-2540): scoped 404 rows join the sign-in masked-writes test (sign-in off is instance scope); seeded PR runs are tracked on their PR
e8a04ed6922d4b12370407ba38b1636ab059da17 test(CARD-2540): red tests compile (no optional-argument call in the key-scope update expression)
5c7729730e598a4fe6c00dbe9388115a15c1ddb5 test(CARD-2540): review D-1/D-2 red: a hostile pause reason must be inert in the pause comment and the behind notice; refusal contract (409 dry/finished/no PR, 400 over 500, scoped 404, empty reason)
2e97f33e7c45f8d1d0d131ea8a7c067c9259af51 test(CARD-2540): pause and resume automatic re-review from the run page (red: no pause/resume routes, no paused field, no UI)
31737aa2e61194890a07ab7f3b9a96214a74ec67 test(checkpoints): the scope's tree check also collects the journals and read-only entries
17449c878083927c90454474d120e4cbb78d833e test(CARD-2539): repair round 2 red witnesses - first review skips a round a push retired (Review c8c58084 D-3)
ea9f2cc9856f246e3cb7cffa67ec59da4c02c6ef test(CARD-2539): repair round 1 red witnesses - first review from the first real round, gates closed with no decision (Review f93836fc D-1, D-2)
fb0bc8b89032b375dde2d6cbff1d39521c9f93ae test(checkpoints): receipt validator matrices call ReceiptQualification per case, keep the verb per family
638d1f40d74bc151856c9ea6efe258bd10d0a13a test(checkpoints): one listing for the scope's journal search and read-only pass
d4d4b8d7e5db568b194f59aeaffbd46f280a1281 test(CARD-2543): a colliding batch stores none of its keys, over 100 keys and a null item are refused (null item red)
634a37f8fad3e26a587630575fa67e857ca56f9c test(CARD-2543): a list row with several required fields is written and cleared as one batch (red)
490301a053358aca0fc1483edfe99f2f408cd7f2 fix(tests): C62S4 next-round test expects the #291 round number after a push on a round that reviewed nothing
357168d24f315e8c559d6b838349c11649a45dc5 test(checkpoints): move the two child-free tool-lane classes off the tool lane
05e018b91e86555e3b7d56fccc856113e480130f test(checkpoints): CheckpointSourceExecutionTests leaves the strict lane; its shared-checkout marker was stale
```

</details>

<details>
<summary>Product or mixed (104)</summary>

```text
1e6295034a9efd1d8b81a1a525fd2699dc04aa5e Share delete access when reading published custody files and comparing immutable replays
b7f6d35d0767742d527f45b9a72afe673251728d fix(review): serialize unenrolled reconciliation with manual rounds (CARD-2555 D2)
9fdb6ddccda889eccc84e0b74ab697c9e6b0dae6 fix(review): order manual and executor catch-up with repository notice edits (CARD-2555 D2)
d266a5ca264c6c8ef4866524323fa3326f45e869 fix(review): validate reasons and commit policy changes with their decisions (CARD-2555 D1)
263affc3f13ab562a21e78e5a4c60ea3ece55623 test(review): hold a behind PATCH across a manual round and verify the next episode (CARD-2555 D2)
25a156579ed586952c778dccb2056b712313aeca feat(review): update one behind notice with the current head and comparison count (CARD-2555)
2f136ba694c43b5275d52782231d6a6bb1856dc8 feat(review): share pause and resume dialogs through each PR queue row menu (CARD-2555)
cd24f11081ce12c5853fa0dfc63f5b697298a794 feat(review): record optional Resume reasons and quote them safely on PRs (CARD-2555)
d58803e5eeb364c5046cbbd5c73cc31651e95d77 fix(review): pass call statistics to the GitHub screenshot read (CARD-2574)
2364a399114dc947faaa587fe6dcb8c4cb3392af fix(review): require an authenticated operator for code host history (CARD-2574)
bf4dbd0612c7c6a3f682562ae1b68d84f96f98e2 feat(review): report recent GitHub calls, timings and correlation to operators (CARD-2574)
a73f36ffd41fc7b92929a428ec46476c071e9391 PR deck: deck.questions and deck.findingsChip; check questions labelled "check" (GitHub #316)
d9f4f29de846839ee04b87a128ab6d9c7fbbf52a PR deck: a deck for one finding (GitHub #317)
59e585fcce7105c1087d35ba3e57033aaef3ec51 Deck: chips, node labels, test rows, Read first and summary labels fixed (#318)
c8b09a4744a57b648f1d28f97bc0db90db61361e Review triggers: per-PR comment reads, an alert when triggers fall behind, and timings (#321)
149f94bf337c887883d78998b470006b837e29ce Store: the sweeper stops only on its own stopping token (#323)
6310b3fbdb41f34c94fe1a5c9e367f5fd94c1bde Review triggers: refresh each affected PR on its own worker, not inside the consumer (#322)
c3a8ba1e05cba0cdbd7c7bb79c9de9eae9b7b9dd Store: an on-disk store for cached remote data, first used for CODEOWNERS (#323)
bbce728b8bfce0067daa79279c238b0c66b5c6cc Review: a late push event for the head the run already took holds no round (#308)
1a67ea659f6eb931dc48cb24958d27133d45b6db Deck: the PR body's before/after screenshots as image blocks (#315)
65596e636601e48b6ba7d9b87290acef043cb580 Deck: a layer sets a per-PR deck's slides and order, with a story slide (#314)
51a16abca1c21957b036b2d6964db15dee328e7b Deck: a layer's slide file reaches the outline, write and regenerate calls (#313)
3a0a7dd439b26535c19e378afa43a4bbb8d17abb feat(review): attribute GitHub calls to callers and correlate runs and deliveries (CARD-2574)
62b41a28392799f4cf65f0a10bb41304670ab13c fix(review): keep bypassed deck inputs optional when a simple route stops (CARD-2561)
655b1b0c604a32a0b633b299c2f35e0cf305a04f fix(review): follow persisted downstream outcomes before exploring undecided paths (2561 F4)
307a68e4bca5ba6b6e8e38abad3fbe396dbb402e fix(review): pin deck workflows for historical writes and skip unusable cache entries (2561 F3)
56105a374fa25e0a7dcc3631be88479cdcbe1c83 fix(review): refresh mounted deck readiness on run changes and isolate rounds (2561 F2)
2b91d1913ac4d4d159bceee513bc2af9125eaaf4 fix(review): isolate slide readiness from effective prompt lookup for CARD-2569 compatibility (2561 F3)
8b99eb11cd734968229c37e5c71d3c95272e92b0 fix(review): reset deck attempts on navigation and isolate late callbacks (2561 F5)
f12a252ba5607a4d2f2a33c2b5608bcb5bb7375f fix(review): gate slide writes, workflow generation and publish cache reads on readiness (2561 F3)
c3e64a79c402b26dc456db477617eb5f9368c7b9 fix(review): withhold pending current IDs and require explicit history selection (2561 F2)
af6d3da305d8bf3e2268af2e631f9c1c379f2906 fix(review): determine omitted decisions from the pinned simple route (2561 F4)
7f9ff87327023b853f218fc474356c2caee40571 fix(review): refuse per-PR deck opens and generation until decisions are ready (CARD-2561)
68cd327f2f3db64ab1a6eb3eb35a060612e318e5 Review triggers: list a cap's skipped PRs in a stable order on a timestamp tie (GitHub #303 follow-up)
fe6afd38ce2ae7e533e75a02e4256643863eb670 Fix check evidence follows moved code, ranks test hunks first for test gaps, and escalates with more (GitHub #326)
fdf1cf81659bfdb869cfdc8e6874f112b671bfd1 Fix check: the PR summary shows what the round's reviewers did; disagreeing groups never close a finding (GitHub #325)
4981b66392d77c55f48623bf612a10d5574a6792 Review engine: the semantic same-defect fold stays in one file; a tie keeps the assigned check's finding (GitHub #332)
1480b02eb7d67fece7b56c6a584c392f0db356eb fix(review): count zero downloaded bytes for every GitHub 304 (CARD-2574 D-2)
eaafe74f900bd2cce433574c6174e300cf5c977d fix(review): isolate GitHub HTTP outcomes from metric failures (CARD-2574 D-1)
1194cdec15d293c2052f7ae5dd4f0b14ceadb0e9 feat(review): measure GitHub HTTP calls, latency and body bytes by safe route (CARD-2574)
66cf508e84141d46c2aa866a2f1da8ef3cef3fff Review engine: summarised classes stay counted in reviewer packs when the diff fits (GitHub #331)
d943767a6f39a3e9c07a3d3e9b21365b35618e7c Review engine: save a reviewer's answer before its records; /health/live (GitHub #330)
1dbc849dc4ef4930c74bf5bac48e7d361829d8d9 People display: avatar, avatar + initials or full names by room, per viewer (GitHub #329)
38edfd83d75f9bff6f15a589d0badb67193b697a Review engine: an interrupted step runs again; a stale refresh no longer re-queues a walking run (GitHub #328)
7a752985fbfa3fe4454aa6917fca09ddf74bb4ea CARD-2554 target the live review after PR commands and lock Sync before intake
0fe65342585d3d784d9f263ff4837d162de4b370 CARD-2554 Enforce PR update policy on refresh and publish claimed pause replies with the existing approval status
13374e982ccaa73a238eb06500086f0d26e16bd1 fix(settings): match server scope trimming and increment list indices exactly (CARD-2547)
bcbfd4aa08525f97b3aedca96590835e4a5aa7c9 feat(settings): create and clear a list row in one validated override batch (CARD-2547)
43c6408eae54f7abb1a9ce212be2600acb331485 Large PRs: coverage-first pack diff, outlines for added files, pack tiers, per-group coverage (GitHub #327)
7ca8d86be160c71830ea5792b8a4d840257ef22f PR deck: a slide written from part of the diff says so (GitHub #311 leftover)
8d421bbf7662cb9dc8eada8cd07ebff7667d5182 Review caps: instance-wide warning defaults; profiles list their warnings (GitHub #303 follow-up)
5fad50cc8ec53db20cdea0925393c62d2acb38c6 Review latest changes at a human gate decides it as Another round (GitHub #310)
d7f7f9ce01e138a49ee0ef8d9c800c7059dc4d3a Review triggers: keep the debounced round on the run, show when it starts, cap it, re-arm it on restart (GitHub #308)
1c0c76efe12e5609bb8602299b074b1c38aad04a feat(review): GitHub #304 leftovers - a layer switches its members' personal digest; previews name the key that decided
c0d457fadb1c2d5d397c1a5abfbd2b297562556e CARD-2569 D3 Keep coverage out of slide and incremental model inputs before budgeting
749d4c916e59cc925ff3a87247f17c722c64707c CARD-2569 D2 Parse Git paths only in file preambles and retain repeated sections
83cbb520c2654deec3985105ed6a8a1346bdfda5 CARD-2569 D1 Require the effective prompt version for slide details
bc8ff5966bb39378151a6e968d52d5c14ed4d839 fix(CARD-2569): keep PromptVersionOf unambiguous for LINQ projections
9c66a4d1c5e0623391cf1a8ac54cb4a320d9e650 fix(CARD-2569): rank per-PR deck diffs and record coverage for each selection
62674a39354e4d0496de60f4478c9ae7d84026ea fix(observability): await host logger flush before asserting sink disposal
ca81b89c633acd4a88e693d4ea29927798c8c6c1 fix(review): GitHub #294 follow-up - engine version from the engine's content, without a csproj property
861c1345868fffda86485824df320ce8f1be01e8 feat(review): GitHub #303 - notify operators when an automatic-review cap is reached, warn before it, reset after
42b2d326e931aa91d49a121866bb1aee9ef6f3e8 feat(review): GitHub #294 follow-up - the eval cache preview counts runs of another engine build as misses
3ef3abc8e87464d5f13fa73e39b40cccdddabb4e feat(review): GitHub #275 follow-up - prefetch evidence "used" and a per-variant group cap
c0fed76e4ed6255abafc708412bd9ee82d628863 feat(review): GitHub #298 leftovers - trend charts on the stats pages; the personal digest links the profile
d68bc6f414b1c68948fa70d33299d7940e5e9e59 fix(review): GitHub #297 follow-up - the refused-round test expects the paused status; doc comment back on its method
aa291ec542e103ff1505f20ccb82c0f58fa3a43d fix(review): GitHub #299/#306 - a branch summary also proves no protection-required check; checks keys are approval gates
1c47c472043ffde110cdbeb0d4f1018826297206 feat(review): GitHub #297 leftovers - auto-resume time, paused:true, a paused commit status, Pause/Resume on queue rows, new-commit count
1d8198c002281531d069c0c84fe4405eef407cad fix(CARD-2553): scope personal review chasers to selected teams (#304)
cd431aab7e1282283ffe4afdc8e6733862b36fe5 fix(review): count unnumbered replays by canonical repository and pinned commit pair (CARD-2552)
bc4e37d2a68282e796c7c475120b39bb9c646a6e fix(review): keep diff shards in pack order and read older prompt spans safely (#309)
b662f6cd2a605b630d778921d84ee61d2a435e04 client: share collapsed run trace spans in the URL across tree and waterfall (CARD-2478)
9ce1df2cc1ee33ab26f9c7fcb5d0de3d408e04d3 fix(CARD-2557): recover hidden GitHub protection checks from a protected branch
58135b0469141cec05c789fade24c8330c160fb3 feat(review): show zero caps and comparable changes across digest and stats page (CARD-2556)
db1eb5789ffdc4c003a91a2216ad41bec47870aa fix(review): resolve schedule caps and team activity, classify host approvals and human misses (CARD-2556)
4bc568eea92bf1e596bd3c1da604f8f892d1870a fix(CARD-2534): RequiredChecks naming only ignored checks does not declare the required list; docs: the checks timeout needs a refresh (Review 40574444 D-1, D-5)
2a022f4bf105453638972ff517e3a9315ffd0adf fix(CARD-2534): await-checks fails closed when checks or branch protection cannot be read
13f4a0ce0a5b92a170011fc52212e66f860b3722 test(CARD-2534): red: an unknown checks result or required list never passes await-checks
543b29c2927cea8b85053b20e69d7b84bd0987f4 chore: refresh land-graph records for the landing batch
55f417e3d053e3be9350eb2b8bc26e62dcf735f0 build: the review engine gets its own assembly, Antiphon.Server.Review
d2497696638315a62d78d96df101511e6157ae93 fix(review): CARD-2540 review D-1: the typed pause reason is inert in the pause comment and the behind notice (one line, no mention, no hidden marker, fenced code span); stored reason unchanged
ca504df0ea23089568cfd9d19db8802c892d83fd fix(review): CARD-2540 move pause helpers out of the component file (react-refresh lint)
8f6ffa954c2051a3ae8b8d50a7d7226e6561ae9f feat(review): CARD-2540 run page pause/resume with a reason, paused banner, Review latest changes, Sync from code host; paused badge in queue and runs list
242135f8823ed16f7da04321170955c9f84691b0 feat(review): CARD-2540 pause and resume automatic re-review per PR from the API; run JSON carries paused, the behind notice names the pause
64e42b5db840ea6ad83eb68eeece8104fd22823d perf(checkpoints): one read answers the link check for a missing name and the drive root
8c547a6ecf810fcb9b27616522c98b3b6455fde1 fix(CARD-2539): first review from the lowest round that ran to its end; skip a round a push retired (Review c8c58084 D-3)
b8d75d21114b8c2558589d34a1f9e6d39527bf5c fix(CARD-2539): first review from the first real round before its gate; only gates with a decision count as decided (Review f93836fc D-1, D-2)
b5a539222c66b20cee8a4600d3ee40232b65f65b feat(CARD-2539): review stats digests - scheduled daily and weekly team and personal stats with stats pages (GitHub #298)
9c442135182620ed016275ffa911a37b59f9d8a6 test(CARD-2539): review stats digests and stats pages - witnesses, plan and red scaffold (GitHub #298)
b7172b1162d5dee1b7fdc0edd44a58aeb6eeb4c1 chore: refresh land-graph records for the landing batch
4d33a5cdef421e6cab55dda73f3cb469431c784f test: Antiphon.Server.Review.Tests, the review engine tests that need no web host or database, leave Antiphon.Tests
0c01b3d229ae75c30bf9037b0400d54f8a2a59c9 test(checkpoints): review fixes for the one-read existence check and the scope listing
18150cc3e4ae5ffa9d0f2fde3a4f425bbed51352 perf(checkpoints): one attribute read per ancestor in SafeDelete's owner walk
1b4713d67912f08b38a27971127b4e614351e63f chore: refresh land-graph records for the landing batch
3a902920fbe3363035e6962ae2bb44391183b736 build: the EF migrations get their own assembly, Antiphon.Server.Migrations, so a data-layer edit stops recompiling 1.3M lines
6f9f2b39487d2861197039aa04fd26214e0eb4ab fix(CARD-2543): a null item in a batch write is refused with 400, not 500
a9b838367dc48076252d3940c08d56fc58f01097 fix(CARD-2543): batch write of setting overrides, validated once with every key applied
fc0e769bc7715261377b9114aa06252d09b93388 GitHub #300: a run at a person's gate reads its required checks, so the badge, clean: and the team chaser see it
4dca66852f68da818e4e845e545392ad73a969bb GitHub #302: queueFilters, queueSections and chasers in an org or team bundle layer are read
a4110b15c4b32c8078723c448e50341a1f1ca6de GitHub #296: a refused diff is rebuilt from the file patches, warned about, and findings without diff text say so
af949c5ee6d3bae184c35ee9e502fa031110fd88 GitHub #295 (2/2): share the diff out among the reviewer groups, full-diff policy key, and diff coverage on the run
a9c0d01a4efe3451215325b3e4bd80cf497a8f97 GitHub #295 (1/n): diff fallback to compare and the git mirror; every file over the budget shows all its hunk headers
8a0012de7b9cb3218b3211f37ee67a0706ccf4a6 GitHub #294: evals re-sample only named nodes (modelCacheRefresh) and preview the cache before starting
e087dd05328e2822820be5304b5de08cd65be8ed GitHub #293: each queued run shows its place in the executor's queue and what it waits for
```

</details>

<details>
<summary>Build/qualification tooling (11)</summary>

```text
7d8704147cbe2356c1d603dd789222135a7d9d4e perf(checkpoints): coverage const-field aliases walk the trees once per index
b12b9deb37e51b9a61a6f178e65da510df6c1e32 test(review): include the deck model evaluation reader in Final (2561 F3)
c6dde9264ca827d8ba3a5d405e5ef475628ac211 test(review): bind the remaining deck readiness regressions and Final coverage (2561)
a4add7d0c85895441b913de5b53ec9a4cfbe1b1c test(review): include impacted readers of the updated API contract (2561)
e0b7e28ad2ed1f4766902f1afd935c4cee718046 test(review): bind the Final repair selections to the five regressions (2561)
480f17d249aa999ee4242915ef76be8c9e4c4ba6 test(review): resolve deck lint target from checkout root (CARD-2561)
0d1f7fe8b594f7853f19bef091701a5817914a22 test(review): reproduce early PR deck writes and missing retry actions (CARD-2561)
64c5266829be5f68cee7da59bc46e725bfe5366a test(checkpoints): the shallow root override gets the same protected ACL and checks; review fixes
f5da76b877fe21b267370f2bd5eba7cb901a4e63 fix(nightly): honor tolerated exit 8 when ordering closed runs (CARD-2538)
36fc4fc182a5987f48509bce7d89efd8d2f14784 refactor(checkpoints): the validate verb's verdict is Program.ValidateVerdict, shared with the validator tables
5a044646db763efe5590c0e93959b6fc0b7f1b92 test(checkpoints): total-timeout overrides call the executor's deciding function; fixture git init in process
```

</details>

<details>
<summary>Docs/generated only (23)</summary>

```text
b5a2cba9bd1806a81feda7ae66a4dfc5917c4919 chore: regenerate the derived impact index
2905220be04db0b092b1632568f9b6f078e269b2 chore: regenerate the derived impact index for the teardown link guard
35d731ebf828c71b1e4b55ffeb0ff9bb55df23d4 test(review): include #322 polling and refresh worker coverage in CARD-2555 checkpoints
e2f2de20a1f81f4c4d07b60982499aa8cc0d6cbe chore: regenerate the derived impact index for the in-memory skip-worktree row
8065f1ab63bad9708ff9306f083b5bc2600f04d9 chore: regenerate the derived impact index for the shallow checkpoint test root tests
efec8dff89250caa321951f2250c8eca3d07f269 CARD-2554 Regenerate the derived impact index for the integrated review tests
178ab930ebcfdceaf6a60718fc77ddf2add2b205 chore(land): regenerate the derived impact index
d509afadcbd765239f3b0958c880c0685113d9df chore: regenerate the derived impact index after rebasing #304/#308/#310 onto CARD-2569
8c9b3fe40e19d424adbf0377561714f45fe120a4 CARD-2569 Record the reproducible Final repair checks for round two
cf2596516891f34d57968ee79d5c470cc39df412 chore: regenerate the derived impact index after rebasing on master
47787e71c2ef4a877f7077a64b9deab5215ac349 chore: regenerate the derived impact index after rebasing the #297-#299/#306 batch
33fa6b512954be1c1f4cfbc3f1d9d6e1838fd97f docs: smaller builds step 3b - the review tests reference Antiphon.Server.Review, not the server
f58053645c982beccf81218dc1d3d7d1f91fb717 test(CARD-2557): use distinct build names per checkpoint project after plan validation refused shared names
a1fc1058354978a035d1e1e2be54bc0c89ef05a1 docs(CARD-1781): record group 94 first-request timings and original coverage
d6f6f85959b1ec3cfd8a620ee9985043f945d977 docs(review): match cost and context map paths to registered routes
f6507b1934cffdf96fc9d88a59d2f114e7b6b8d6 chore(land): regenerate the derived impact index
baf222e18a802d51369d4457fc264bef7b205b33 chore: regenerate the derived impact index after rebasing the review engine split onto CARD-2548
f91d535a5b44aae6f5c288bd9613d4c2274f1db7 chore: regenerate derived impact index after rebase
1aeea16be0a6b40e3af52a3962545b42eda0011f chore(land): regenerate the derived impact index
bba5fc1b629ef64595ec861b837400a41f156b6e chore: regenerate the derived impact index for the in-process fixture git init
4757bf99535b7b579f8a2e63e16ae5a799531a2e chore: regenerate the derived impact index for the one-read existence contract
99fb43530cba1066682d0e8f295d623891deb534 chore: regenerate the derived impact index after rebasing the migrations split onto CARD-2543
29908cf87d48302964f96281673c6fd989c132b4 chore(CARD-2543): regenerate the derived impact index (SettingOverridesApiTests now reads AppDbContext)
```

</details>
