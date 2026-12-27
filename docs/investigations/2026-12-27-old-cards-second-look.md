# Old backlog cards, second look (2026-12-27)

Task 38f4bbed. Read-only against `origin/master` `faa0283402ca184daa57c5c022acfff0b7b8c0f8`. No product change, no card write, no land.

The Antiphon Backlog list was 336 cards, `truncated=false`. Left out before ranking: 43 cards whose `externalIssue.trackerKind` is `GitHubIssues`, CARD-2139 (label `gh-62`), CARD-1786 (post-land retrospective), and CARD-2796 through CARD-2801. CARD-2784, CARD-2788, CARD-2794 and CARD-2795 were not on this Backlog list. The twelve cards in `docs/investigations/2026-12-27-task-25ba704b-stuck-agent-cards.md` were also absent from it. No Backlog card had an assigned agent, a workflow run, or an owner session. A set `startedAt` is an earlier start, not a card in progress.

The fifteen are the oldest Backlog cards whose subject is agents that stick or die, dispatch and queue, work folders and disk, memory, build size and speed, or releases and rollout. One-off red tests and coverage follow-ups were not counted, even when a word in the description matched.

## Verdicts

| Card | Created | Verdict | How bad today | Size |
|---|---|---|---|---|
| CARD-0376 | 2026-09-04 | OPEN | An operator sees nothing during a retry storm | small |
| CARD-0619 | 2026-09-23 | OPEN | A refused dispatch names no field | small |
| CARD-0644 | 2026-09-23 | PARTLY | Dispatch default is done; a worktree restart still needs the override | small |
| CARD-0663 | 2026-09-24 | OPEN | A desktop restart that loses the bind keeps the lock | medium |
| CARD-0669 | 2026-09-24 | PARTLY | Each land still keeps a verify directory | medium |
| CARD-0670 | 2026-09-24 | PARTLY | Runner mirrors of finished tasks can be retained; an open card's desktop worktree still needs an explicit release | medium |
| CARD-0673 | 2026-09-24 | NOT WORTH IT | New builds cannot create the `bin-<tag>` trees the card is about | — |
| CARD-0674 | 2026-09-24 | OPEN | One configured host, then the desktop; no fill, weight, load or readiness retry | large |
| CARD-0720 | 2026-09-25 | OPEN | A board delete can drop a session created in the gap, and leave it cached | small |
| CARD-0732 | 2026-09-25 | OPEN | A full Unit selection still starts PostgreSQL | medium |
| CARD-0733 | 2026-09-25 | PARTLY | Ordinary probes are built once; one inspect path still builds | small |
| CARD-0734 | 2026-09-25 | SOLVED | The per-assertion `pwsh` class is gone | — |
| CARD-0736 | 2026-09-25 | OPEN | Four tests each insert 377,000 rows | small |
| CARD-0745 | 2026-09-26 | OPEN | The 95–176 s split was not redone; the clock is still speed 5 | small |
| CARD-0765 | 2026-09-26 | PARTLY | Stop refuses a reused pid; `hold --parent` does not | small |

## CARD-0376 — OPEN

Grok `retry_state` is still not emitted. `GrokTranscriptNormalizer` says so (`src/Antiphon.SessionRunner/GrokTranscriptNormalizer.cs:46-51`) and `FromRetryState` returns an empty part list (`:484-505`). `Retrying_retry_state_rows_emit_nothing` pins that (`tests/Antiphon.SessionRunner.Tests/GrokTranscriptTailerTests.cs:829`). The retry count is kept for the TurnEnd suffix. A stub per retry is called out there as something that would park a healthy session.

How bad: silence until the turn ends. Smallest repair: one progress note on the first `retrying` row. Size small. Files: `GrokTranscriptNormalizer.cs`, `GrokTranscriptTailerTests.cs`.

## CARD-0619 — OPEN

`ValidationException` still uses the message "One or more validation errors occurred." for the constructors dispatch actually throws (`server/Application/Exceptions/ValidationException.cs:10-27`). The start-ref refusal uses that three-argument constructor (`server/Application/Services/AgentTaskService.cs:850-853`). `DispatchFailureDetail` returns `ex.Message` and does not read `Errors` (`server/Infrastructure/Data/AgentTaskDispatcherStore.cs:333-343`). CARD-0666 added an optional message overload (`ValidationException.cs:30-40`) and the start-ref path does not use it.

How bad: the operator cannot see which selector was refused. Smallest repair: put `Errors` into that detail string. Size small. Files: `AgentTaskDispatcherStore.cs`, `ValidationException.cs`.

## CARD-0644 — PARTLY

A fresh task with no workspace and no agent id is a Worktree (`AgentTaskService.EffectiveRequestedWorkspace`, `server/Application/Services/AgentTaskService.cs:2782-2794`). That landed in `1a251b2d286be5b23991a77a49b7aaa696b19a4a` (CARD-0644 S1) and `a9b86001d8610d28dab6e7d7e7927abbe243e3ad` (the retired-worktree continuation).

`scripts/restart-apphost.ps1:24` and `:39` still pass `--allow-worktree` only when `-AllowWorktree` is set. `AppHostWorktreeGuardTests` still expects "re-run with --allow-worktree." (`tests/Antiphon.Desktop.Tests/Scripts/AppHostWorktreeGuardTests.cs:107`).

How bad: the shared-checkout queue the card described is not the default anymore. A restart from a linked worktree is still refused. Smallest repair: leave the guard; it is the standing protection for the shared stack. Size small, and not worth removing.

## CARD-0663 — OPEN

No script handles "address already in use". When the dashboard is up and the backend never becomes healthy, `AppHostRestart` reports that and keeps the restart lock (`scripts/lib/Antiphon.Nightly/AppHostRestart.cs:648-656`). The only "address already in use" hit in this tree is an E2E fixture (`tests/Antiphon.E2E/Fixtures/IsolatedSessionRunner.cs:250`).

How bad: a desktop restart can fail once and then refuse a blind retry. The production server is the server2 host. Smallest repair: retry the server bind a bounded number of times inside the same restart, without starting a second AppHost. Size medium. Files: `AppHostRestart.cs`.

## CARD-0669 — PARTLY

CARD-1432 deletes that task's superseded `refs/antiphon/land` and `refs/antiphon/progress` refs while the land lease is held (`server/Application/Services/LandRefRetention.cs:8-16`), in `6cd9317a01413fd9949ca24a4041c208c2fcb4df` and `ee62ec013619883b17ab129666043ae951078e7e`. The verifier still creates `antiphon-land-verify-<guid>` and the comment says unique outputs are retained (`server/Application/Services/AgentTaskLandService.cs:2143-2146`). `RunnerTempSweep` registers that name as an age family (`src/Antiphon.SessionRunner/RunnerTempSweep.cs:96-98`). That is not a lock-free delete tied to the land becoming terminal, and this tree has no per-land git-spawn count. `docs/host-cleanup.md:145` still names this card as the owner of verify retention.

How bad: verify directories still accumulate; the ref half of the original pile is deleted at land time. Smallest repair: delete that land's verify directory when the land is terminal, without taking the repository lease. Size medium. Files: `AgentTaskLandService.cs`.

## CARD-0670 — PARTLY

Runner mirrors of finished tasks, any role, are eligible after `MinTerminalHours` (default 12) when the report is kept and nothing live owns the path (`server/Application/Services/RunnerWorktreeRetentionService.cs:15-21`, CARD-1677). Desktop retirement of a settled worktree task refuses Mutation only, and still requires a release row (`server/Application/Services/TaskWorktreeRetirementService.cs:354-363`). Card-done cleanup creates that row when the card is Done (`server/Application/Services/CardWorktreeCleanupExecutor.cs:145-162`). An Investigate or Review task whose card stays open does not go through that path. `docs/host-cleanup.md:141` still lists this card pending for that explicit release. The September count of about 188 worktrees was not remeasured.

How bad: runner disk is covered; desktop worktrees of tasks that never land can still sit for the life of the card. Smallest repair: after the retention window, create the release for a terminal non-Code worktree whose report is already stored, in small batches, without the repository lease. Size medium. Files: `TaskWorktreeRetirementService.cs`.

## CARD-0673 — NOT WORTH IT

The card is Codex being blocked from deleting `bin-<tag>` review output. A build whose output is not the project's own `bin/` is an error (`Directory.Build.targets:50-53`, `AntiphonRefuseCustomBuildOutput`), committed in `95d96c9870c35d7be12141255c8e474b6ae1363b`. The allowed exceptions are launcher, land-audit, land-verify and pty-host paths, not `bin-<tag>`. Native `bin/` and `obj/` are the worktree output (CARD-1629, `docs/testing-and-build.md` "Native output for direct builds"). No `scripts/clean-build-output.ps1` exists. New review builds do not create the directories the approval policy was refusing to delete. Later disk pressure is CARD-1895, which is newer than this fifteen.

## CARD-0674 — OPEN

Placement of a task that names no runner is still one create-time default host (`server/Application/Services/DefaultRunnerRoutingPolicy.cs:41-46`). The reason constants are eligibility, draining and retirement (`:49-62`). There is no weight, no fill-then-overflow, no CPU admission and no readiness-timeout retry onto another host. CARD-0654's per-host budget is a cap, not this placement.

How bad: a full preferred host holds work instead of sending it to the next host, and a launch that never becomes ready stays there. Smallest repair: fill the preferred host to its budget, then overflow by weight. Size large. Files: `DefaultRunnerRoutingPolicy.cs` and its tests.

## CARD-0720 — OPEN

Cascade delete still reads session ids twice and holds gates only for the ids that matched (`server/Application/Services/SessionStateDeletion.cs:57-67`). `SessionStateDeletionStore.SessionIdsAsync` is an unlocked select (`server/Infrastructure/Data/SessionStateDeletionStore.cs:8-17`). There is no `FOR UPDATE` on the board or card.

How bad: only while a board is being deleted and a session is created on it in that gap. Smallest repair: lock the board and card rows in that second read. Size small. Files: `SessionStateDeletion.cs`, `SessionStateDeletionStore.cs`.

## CARD-0732 — OPEN

`TestDbFixture.InitializeAsync` starts PostgreSQL when the selected tests reach the store (`tests/Antiphon.Tests/TestHelpers/TestDbFixture.cs:28-34`, `SharedStoreWarmup.SelectionNeedsSharedStore`). These Unit classes do: `CommitOnSettleModelTests.cs:13-19`, `RemoteExecutableLaunchTests.cs:27` and `:174`, `ReviewReplyDispatcherTests.cs:21` and `:352`, `HangfireDurableStorageTests.cs:21` and `:364`, `PostgresJitPolicyTests.cs:14` and `:237`, `TestDbClonePoolTests.cs:8`, `TestDbFixtureLifecycleTests.cs:176`. The guide still says the full Unit lane is not a zero-database run (`docs/testing-and-build.md:1622`). `SessionDeliveryProfileTests` is not in this tree.

How bad: every full Unit selection pays container startup before the first test. Smallest repair: move the product classes to Integration and keep the fixture tests on a lifecycle that the Unit scan does not treat as the shared store. Size medium. Files: those seven test files.

## CARD-0733 — PARTLY

Ordinary classification probes are one build per class (`ClassificationProbeSession`, `tests/Antiphon.Tests/TestHelpers/TestClassificationPolicyTests.cs:1063-1068`), from `b6e40159c1061f32b0389ae930ea500bb2e2a927` (CARD-1864). `C487_G065` still builds a fresh probe because it reads the directory before deletion (`:237-249`).

How bad: one method still compiles a throwaway project on the process limiter. Smallest repair: share that build too, or stop the class holding the limiter for it. Size small. Files: `TestClassificationPolicyTests.cs`.

## CARD-0734 — SOLVED

`RunCheckpointScriptTests` and `Invoke-C585Runner` are not in this tree. `ProcessSpawnLimitTests.cs:73` says the class was deleted and the cases run in process (`RowVerbTests`). `PlanCheckpointClassSelectionGuardTests.cs:13-15` names that deletion as CARD-2071 unit 20, commit `3937ffdb7f4502c1b08bcb97c83e805fd4f10b55` (`refactor(checkpoints): delete run-checkpoint.ps1's libraries, drivers and verifiers; their cases run in process`). The per-assertion `pwsh` process is gone.

## CARD-0736 — OPEN

Four methods each call `TranscriptHotPathFixture.CreateAsync(large: true)` (`tests/Antiphon.Tests/Application/TranscriptHotPathQueryTests.cs:17`, `:42`, `:58`, `:83`). The class is Integration, Slow, and not parallel with itself (`:9-12`). The card's measurement was a clone plus 377,000 rows and `ANALYZE` on every method.

How bad: the class pays that seed four times whenever a stage runs it. Smallest repair: seed the large table once per class. Size small. Files: `TranscriptHotPathQueryTests.cs`, `TranscriptHotPathFixture.cs`.

## CARD-0745 — OPEN

The class is still speed 5 (`tests/Antiphon.Server.SessionQueue.Tests/Application/SessionMessageQueueDeliveryVerificationTests.cs:33`). A later comment scales only the confirm deadline so the re-press window stays three real seconds (`:35-38`). No investigation in `docs/investigations/` records a per-method split of the old 95–176 s bodies. This pass did not remeasure.

How bad: unknown until timed again. Smallest repair: a per-method timing, not a code change. Size small. Files: that test class.

## CARD-0765 — PARTLY

`stop` refuses `ReusedPid` and `Unknown` before it kills (`tools/Antiphon.Checkpoints/Program.cs:364-367`) and kills only `AliveSame` (`:408-417`). `ProcessControl.StopAndWait` checks the same verdict before `Kill` (`tools/Antiphon.Checkpoints/Cleanup/ProcessControl.cs:12-15`). That identity landed with CARD-0804/0805 in `5521497764e9e43294964a70ffe1e831e0169ffc` and `633936418e084d92a9e011c6f9b267d843d8fe33`. `hold --parent` still treats any live pid as the parent (`Program.cs:168-183`, `ParentAlive`).

How bad: a recycled parent pid can keep a build-slot lease until the broker limit. It does not kill a stranger's tree. Smallest repair: compare the parent's start time in `ParentAlive`. Size small. Files: `tools/Antiphon.Checkpoints/Program.cs`.

## Best six to build next

These six are the open or partial cards above that still change behaviour. They do not share files, so they can run side by side.

1. CARD-0674. One host still takes every unnamed task. `DefaultRunnerRoutingPolicy.cs`.
2. CARD-0732. The Unit lane still starts PostgreSQL. The seven test files named above.
3. CARD-0670. Desktop worktrees of tasks that never land still wait for an explicit release. `TaskWorktreeRetirementService.cs`.
4. CARD-0669. Each land still retains `antiphon-land-verify-<guid>`. `AgentTaskLandService.cs`.
5. CARD-0736. Four full 377,000-row seeds. `TranscriptHotPathQueryTests.cs` and `TranscriptHotPathFixture.cs`.
6. CARD-0765. `hold --parent` still ignores start time. `tools/Antiphon.Checkpoints/Program.cs`.

CARD-0644's remaining override, CARD-0376's per-retry stub, and CARD-0673 are not in this list. CARD-0619, CARD-0663, CARD-0720, CARD-0733 and CARD-0745 are real and smaller, or not remeasured.

Newer Backlog cards in the same themes were not judged. The next by age after this fifteen include CARD-0774, CARD-0775, CARD-0809, CARD-0812, CARD-0829, CARD-0831, CARD-0875 and CARD-0935.

## Not done, noted

No product change. Each repair line above is a note for a later task, not a design.

## Uncertainties

- Verdicts are from this tree at `faa0283402ca184daa57c5c022acfff0b7b8c0f8`. The September worktree count, the land-verify directory count, and the CARD-0745 durations were not remeasured.
- `RunnerTempSweep` can delete an old `antiphon-land-verify-*` name when a sweep request sets an age. This pass did not read whether that execute switch is on in production. The verifier still creates and retains a new directory per land.
- `TestDbClonePoolTests` and `TestDbFixtureLifecycleTests` call a lifecycle method. They are in the Unit scan that decides to start the shared store; a fake lifecycle in some methods was not separated out.
