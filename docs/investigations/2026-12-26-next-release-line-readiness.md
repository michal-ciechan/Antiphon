# Next release line: readiness of master

Measured `origin/master` `649be71340739084e143c5503ee862218615671c` on 2026-12-26, after `git fetch origin master`. The brief named `474fb94320772f4966f36c4d68b5dd8b8c1170f2`. That commit is an ancestor. Seventeen commits landed after it: CARD-2745, CARD-2746, and `649be71340` regenerating `tests/derived-impact-index.json`. Another land before the cut moves this tip; re-check project files and the index against whatever `origin/master` is then.

Last release: `origin/rc/2026-12-23` = `de5b80e9ff731394c948eeeda396e0285486cf7e`. Range `de5b80e9ff..origin/master` is 315 commits on master. `git rev-list --left-right --count de5b80e9ff...origin/master` is `1 315`. The one rc-only commit is `de5b80e9ff` `test(rc): AssertSummary accepts LF and CRLF restart output (CARD-2741)`. The same patch is already on master as `4e876b69738c2ce4619f5c569c2b03047671c54b`. Both `git patch-id --stable` values are `5a0107af48a02ccb5b2a1c53a10f120c0f968dbe`. Do not cherry-pick `de5b80e9ff`.

`de5b80e9ff` is not an ancestor of master (`git merge-base --is-ancestor` exits 1). The merge-base is `4cc0a91cf320b7b677d77c533fafc8270ecf9273` (`test(rc) moved class with unchanged fixture UIDs refused at carry membership, CARD-2741`), and that commit is an ancestor. Diff stat of the range: 576 files, +62351 / −43980.

No product code was changed. `land-graph-precheck`, the derived-impact generator, `ExpectedPlatformSkipClosureTests`, and `dotnet ef` were not run. The host is busy and this brief forbids a loop that waits for a quiet machine.

## Verdict

At `649be71340` the derived impact index and the land-graph records are fresh by the file set those checks hash. Two migrations are additive and ordered. Review coverage carry-over ships on with the server. CARD-2140 direct slots stay off. The cut still waits on the Windows list below, and Impact's `-BaselineSha` is the merge-base, not the rc tip.

## 1. Windows list before the cut

These changed in `de5b80e9ff..649be71340` and were not part of the green rc. Run them on the Windows desktop before the cut. They take `C:\Antiphon\verification\native-run.lock`, so they cannot overlap the Windows cut or the Impact run.

| Class or method | Where | Why it is on this list |
|---|---|---|
| `ReadThroughFileSystemTests` | `tests/Antiphon.IO.ReadThrough.Tests/ReadThroughFileSystemTests.cs:16` and `:109` | Root is `C:\data` on Windows. `Lines_are_split_from_the_kept_text_as_File_ReadAllLines_splits_them` writes `one\r\ntwo\nthree\rfour\n\nsix\n` and expects six lines. |
| `C2140_List_and_inspect_read_the_desktop_ledger_once` | `tests/Antiphon.Tests/Scripts/C2140WorkspaceSlotsDesktopVerbsTests.cs:29` | Output is compared after `\r\n` is folded to `\n` (`:34` and `:40`). The expected text contains `path=C:/slots/...`. |
| `DesktopSlotProvisionTests` | `tests/Antiphon.Tests/Scripts/DesktopSlotProvisionTests.cs:25` and `:377` | Drive-letter arguments (`C:\src\Antiphon`, `C:\Antiphon\slots`). `:56` normalizes `C:/Antiphon/worktrees/../slots/./a/`. `:377` expects the refusal text to end in `\n`. `:340` and `:660` branch on Windows. |
| `C2140DesktopWorkspaceSlotRouteTests` | `tests/Antiphon.Tests/Application/C2140DesktopWorkspaceSlotRouteTests.cs:19` | New desktop slot route class. |
| `EvaluationBudgetDerivationUsesTwiceMeasuredP95AndWindowsFloor` | `tests/Antiphon.Tests/Application/LandGraphEvaluationScriptTests.cs:294` | `:325` expects pass 120 on Windows and 88 elsewhere. `:326` is the matching copy budget. |
| `AgentTaskLandSourceFreshnessRealGitTests` | `tests/Antiphon.Server.LandProtocol.Tests/Application/AgentTaskLandSourceFreshnessRealGitTests.cs:435` | Real git. `File.SetUnixFileMode` runs only when the host is not Windows. |
| `This_process_has_an_identity_and_its_loopback_listener_an_owner` | `tests/Antiphon.Tests/Scripts/RunnerRestartOsTests.cs:595` | `:605` compares the process path, ignore case, on Windows. `:611` looks the process up by name only on Windows, then the test binds a loopback listener and expects that owner. Other hosts return at `:612`. |
| `ExitedSessionRetentionTests` | `tests/Antiphon.SessionRunner.Tests/ExitedSessionRetentionTests.cs:91` and `:171` | New. `:91` waits `QuietPollCap` plus 500 ms. `QuietPollCap` is 2 seconds (`src/Antiphon.SessionRunner/TranscriptTailer.cs:49`). `:171` writes an explicit `\r\n` line. |
| `ExitedTranscriptReleaseTests` | `tests/Antiphon.SessionRunner.Tests/ExitedTranscriptReleaseTests.cs:22` and `:363` | New (CARD-2745). `Patience` is 60 seconds of wall clock around a fake-time pump. `:233` skips on macOS only, so Windows runs it. `:215` throws a synthetic sharing `IOException`; that string is not an OS message. |
| `CandidateProbeRetentionTests` | `tests/Antiphon.SessionRunner.Tests/CandidateProbeRetentionTests.cs:20` and `:241` | New. `Patience` is 20 seconds of wall clock. |
| `CheckoutWarmup` callers | `tests/Antiphon.Tests/TestHelpers/CheckoutWarmup.cs:95` | `git ls-files` has a 30 second wall clock. Callers changed in the range: `CheckoutWarmupTests`, `EfLambdaClockGuardTests`, `ExpectedDurationSyncTests`, `PlanCheckpointClassSelectionGuardTests`. |
| `C0440_a_link_inside_a_project_path_does_not_lead_out_of_it` | `tests/Antiphon.Tests/Application/DelegationUnitTests.cs:268` | On a privilege failure, `:280` calls `Skip.Test` from inside `catch (UnauthorizedAccessException or IOException)`. Windows symlink creation often needs that privilege. |
| CARD-2737 rolling neighbours | `tests/Antiphon.Tests/Application/PhoneHomeRollingRunnerTests.cs`, `PhoneHomeRollingRunnerDrainTests.cs`, `PhoneHomeRollingRunnerRetireTests.cs` | Changed after the green rc. `ec173da67b` waits for the launch frame. These are the load-sensitive budgets. |

`QualificationRestartTests` already ran on the green rc. Its CRLF fix is the patch-identical pair above. It is not on this list.

Leave these off the Windows run. `tests/test-execution-policy.json` excludes them, so a Windows run only skips:

- `AgentPinPublicationTests`, the whole class (`:693`). The new `C2729_Credential_read_lock_is_released_while_a_forked_child_holds_a_descriptor_copy` uses `/proc/self/fd` and libc `flock`.
- `LinuxProcFileTests.Reaped_stat_read_is_an_exited_slot_process` (`:1258`).
- `ProcStatVanishedReadTests.Reaped_between_open_and_read_is_the_missing_file` and `Live_start_token_still_reads` (the exclusion that starts at `:1586`).

The other methods of those two classes inject exceptions and still run on Windows. They are new and low risk; they are not must-run.

`DeliveryFailurePageTests` (CARD-2746) is new server integration with a fake clock and Antiphon's own alert titles. It is not an OS-text, path, or line-ending test. The Impact run covers it if selection names it. It is not on the pre-cut list.

Policy files also changed in the range (`tests/test-execution-policy.json`, `tests/test-selection-policy.json`, `tests/expected-duration-roster.json`, `tests/slow-tests-allowlist.txt`). They change which tests the Windows run selects.

## 2. Platform skips

`tests/expected-platform-skips.json` gained one row, at `:349`–`:353`: platform `linux`, test `Antiphon.Tests.Scripts.Nightly.NightlyTestsRunTests.C487_G044`, reason prefix `C487 G044 launches through the owned launcher, which requires Windows native custody.` `tests/Antiphon.Tests/Scripts/WindowsUnitSkipRoster.cs` has no diff in the range. No new `SkipOnLinux` call was added.

`tests/Antiphon.Tests.Invariants/ExpectedPlatformSkipClosureTests.cs` is new in the range (`Every_windows_skip_a_release_reads_has_its_roster_row` calls `WindowsSkipRoster.Problems`). It was not executed. Its reader walks `tests/**/*.cs` and ignores a skip inside a lambda or a `try` that has a `catch`. A `NativeLinuxOnly` method is already excluded by `tests/test-execution-policy.json`, so the closure does not require a windows JSON row for the three exclusions above.

The skip the reader does not see, and which can fire on Windows, is `DelegationUnitTests.cs:280`. There is no row for that test name in `tests/expected-platform-skips.json`. If the desktop account cannot create a directory link, the pre-cut run of that method records an unrostered skip.

## 3. Derived impact index and land-graph records

Index. `649be71340739084e143c5503ee862218615671c` is `chore: regenerate the derived impact index for the merge batch` and it is the tip. The diff from `474fb94320` adds `DeliveryFailurePageTests` and `ExitedTranscriptReleaseTests`. Nothing after that commit changes a test file or the builder allowlist (`Antiphon.sln`, `Directory.Build.targets`, `Directory.Build.props`, `global.json`). `DerivedImpactIndexBuilder` hashes tracked C# test references plus that allowlist. The index is fresh at this tip by that construction. The generator was not re-run. Preflight refuses a stale `tests/derived-impact-index.json` (`docs/release-gates.md:122` and `:127`).

Land-graph. The records on the tip were last written by `978e6c9e085fcc73bc2bf6dbf7e5e3742422a938` (2026-12-25 16:11:54 Z, `chore: refresh land-graph records for the landing batch`). Manifest digest `DD83916DD15F6B6BF660E36FA5D1D6C25B69E441E3B8414A5C7CB2A5DD3BACE0`, count 177. Evaluation carries the same digest, SDK `10.0.405`, and blob `1d14883f943a71030e94feb31f247ace6ddf590e`. `pins.txt` is 46 lines. An earlier refresh, `4a4a59f457`, is an ancestor of this one and is not the tip's record.

`980921f421` (2026-12-25 12:18:25 Z, CARD-2730) added `PackageReference Microsoft.CodeAnalysis.CSharp` and a `Compile` of `DeclaredTestNames.cs` to `tests/Antiphon.GitInProcess.Tests`, `tests/Antiphon.Resilience.Tests`, and `tests/Antiphon.Server.Git.Tests`. That commit is an ancestor of `978e6c9e08`. From `978e6c9e08` to `649be71340`, no `*.csproj`, `*.props`, `*.targets`, `*.sln`, or `Directory.Build.*` file changed. `LandGraphPrecheck` hashes those definition files. The manifest matches this tip by that construction. `scripts/antiphon land-graph-precheck --check` was not run, so this is not a tool pass. Pins for those three projects are not a separate question: the refresh is after the project edit, and no definition file moved later.

If a later land touches a test, the allowlist, or a project file, regenerate the index and refresh the land-graph records before the pin. The cut's generated-file check refuses a stale record (`docs/release-gates.md:1113`). Do not pass `-Update` except on that refresh path.

## 4. Migrations

The rc pin already has migrations through `20261224145957_ReviewReplyIntentJudge`. Two migrations follow, timestamp order, both additive. `dotnet ef` was not run.

1. `server/Migrations/20261224185416_AgentTaskOwnWorktree.cs:14`. `AddColumn<bool> OwnWorktree` on `AgentTasks`, `nullable: false`, `defaultValue: false`. Down drops the column. The property is `server/Domain/Entities/AgentTask.cs:303`.
2. `server/Migrations/20261225135543_QueueResumesPromptSequence.cs:14`. `AddColumn<long> ResumesPromptSequence` on `SessionQueuedMessages`, `bigint`, `nullable: true`. Down drops the column.

`AppDbContextModelSnapshot.cs:1284` records `OwnWorktree` as `.HasColumnType("boolean")` and does not call `.HasDefaultValue(false)`. The migration does pass `defaultValue: false`. Other bool columns in the same snapshot do set the default. That difference was not put through `dotnet ef`.

`MigrationDesignerSlimming.KeepNewest` is 2 (`scripts/lib/Antiphon.Nightly/MigrationDesignerSlimming.cs:34`). The two designers before these, `20261224133512_ReviewEvalReplyRuns` and `20261224145957_ReviewReplyIntentJudge`, carry the slim marker. The two newest designers keep `BuildTargetModel`. That is the expected slim state.

Server deploy applies both. They do not depend on a runner image.

## 5. Runner rollout and order

Server and runner images for the landed slices roll independently. Migrations are server database only.

Server deploy carries:

- The two migrations.
- CARD-2742's landed files, `SessionMessageQueueService` and its expectations. The plan at `docs/superpowers/plans/2026-12-25-card-2742-typed-brief-recovery-plan.md:221` says S1 needs a runner deploy and, until then, the runner's guard keeps refusing safely. S1 did not land (`e9cc99d809` ledgered the deferred rows). This cut does not need a new runner for the landed 2742 slices.
- CARD-2746. New `server/Application/Services/DeliveryFailurePage.cs` and the lost-delivery pages on `SessionMessageQueueService`. No migration and no settings flag. A missed delivery pages once when no automatic retry is owed. It ships when the server ships.

Runner image carries, and reaches a host only with that image:

- CARD-2738. Exited sessions compress the live buffer and the Claude transcript loop sleeps after 30 quiet seconds (`docs/session-runtime-invariants.md:1764`).
- CARD-2745. The same loop, once asleep on a complete file, drops parsed entries and keeps a SHA-256. Readers share one re-parse for 30 seconds (`TranscriptTailer.ReleasedReadHold`, `src/Antiphon.SessionRunner/TranscriptTailer.cs:161`). A terminal snapshot of an exited session does not read the transcript. A missing, short, or different file loses the entries; a sharing violation keeps them and the loop tries again. Herdr pane exits stay as they were: a `Detached` or failed-close exit does not pack the buffer and does not let the loop sleep (`docs/session-runtime-invariants.md` paragraph after `:1764`). The new risk is an outside rewrite of the transcript file while the server is not reading. Claude appends, and its own cleanup is about 30 days.
- CARD-2688. Runner-only hard-link names on cold reset and dead stored holders (`RunnerWorkspaceSlotPool`, `RunnerWorkspaceNoFollowDelete`). No server schema.
- CARD-2695. `docs/docker-stack.md:1290`: the running `antiphon-workspace-holder-probe` binary is the one in the runner image, so the probe reaches a host with the next staged runner rollout.

CARD-2140 is the desktop direct workspace slots, not a server2 rollout (`docs/docker-stack.md` states that beside the probe paragraph). It stays off until a later switch-on. `docs/apphost-runbook.md:226`: switch on runner first, then admission. The first switch-on after the S4 rc is serving needs `scripts/antiphon restart-session-runner --hard` once. A soft restart keeps an old supervisor. `--hard` ends no session. Adopted Claude sessions go deaf until they are stopped and started (CARD-2693). Prerequisite: the serving rc contains CARD-2140 S1–S4, and no native qualification holds the desktop. Leave both halves off for this cut.

`docs/session-runtime-invariants.md` "upgrade the runner first" paging sentence was not added in this range. It is not a new order for this cut.

## 6. Settings that turn something on

`ReviewCoverageSettings` in `server/Application/Settings/ReviewPolicySettings.cs` ships on:

- `CarryOver` defaults to `true` (`:1506`). An incremental remove-only round keeps the coverage of the round it is relative to.
- `FallbackCheck` defaults to `SEED-0001` (`DefaultFallbackCheck`). `none` or empty turns the fallback reviewer off.
- `FallbackTier` defaults to `cheap`.

No appsettings JSON in this range sets those properties. The server deploy turns them on.

These stay off:

- `DirectSlotRunnerSettings` (`scripts/lib/Antiphon.Nightly/DirectSlotRunnerSettings.cs`). Off unless `C:\Antiphon\direct-slots.json` exists and `"enabled"` is true. The template writes `"enabled": false`. `Delegation:DesktopWorkspaceSlotsEnabled` must also be true. `Delegation:WindowsSlotRunnerIds` defaults empty and `Delegation:WindowsSlotRoles` defaults `none`.
- `MasterCiSweepSettings`. An empty repository leaves the sweep off.

## 7. Launch text

The place is the Supervisor launch set in `.claude/skills/antiphon-rc-qualification/SKILL.md` (the section that starts at "Supervisor launch set"). This note proposes the text. The skill file was not edited.

`qualification-start-supervisor` is already required to start through `Win32_Process` Create (skill around `:302`; command comment in `scripts/lib/Antiphon.Scripts/QualificationStartSupervisorCommand.cs`). Usage is `scripts/lib/Antiphon.Nightly/QualificationSupervisor.cs:435`:

`qualification-start-supervisor --task-root <dir> --launch-record <json> --log-root <dir> --state-root <dir> --run-id <id> [--poll-seconds 30] [--progress-minutes 10] [--hang-minutes 20] [--identity-timeout-seconds 60] [--powershell-path <pwsh>]`

Keep that CIM start. The 2026-11-22 note's `start-supervisor.ps1` command is gone. Do not copy it.

```
$starter = 'cmd.exe /c <checkout>\scripts\antiphon.cmd qualification-start-supervisor --task-root <task> --launch-record <task>\launch-record.json --log-root <logs> --state-root <state> --run-id <id>'
Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = $starter }
```

Two sentences are missing from that section. Proposed text, after the invariant preflight and before `qualification-start-supervisor`:

Publish the checkpoint tool in the run checkout before the Windows run and before admission. From the candidate checkout, under a build slot: `scripts\antiphon.cmd build-slot --label rc-checkpoint-tool -- scripts\antiphon.cmd checkpoints --version`. `CheckpointTool.Resolve` publishes into `<checkout>\bin-launcher\antiphon-checkpoints\` and refreshes a stale `current` pointer (`scripts/lib/Antiphon.Nightly/CheckpointTool.cs`). `docs/release-gates.md:192` says to prepare that tool before admission. The skill does not say to do it before the run starts, so a cold `checkpoints` call otherwise builds during the run.

Confirm the checkout the release-candidate clone created already has `.antiphon-nightly-owned` whose JSON `kind` is `nightly-clone` and whose `origin` is the remote that clone used, and that `git config --local --get core.longpaths` is `true`. The clone writes the marker (`scripts/lib/Antiphon.Nightly/NightlyRun.cs:463`). A missing file is `unmarked-clone` (`NightlyRun.cs:1116`). `git clean -fdx` keeps the marker and `bin-launcher/` (`NightlyRun.cs:477`). `-NoSync` does not write the marker and does not set `core.longpaths`. Do not write the marker onto a checkout the release clone did not create.

`qualification-invariant-preflight --merge --expected-source-sha <pin>` stays the first check on the pin (skill, and `docs/release-gates.md:122`). It refuses a stale index before selection.

## Cut

Times from the last line: Windows cut 85 min, Linux cut 100 min, admission 33 min, start 20 min, run 60 to 90 min. Do not wait for a quiet host. Do not publish. Tags, the branch push, and stopping a live run stay with a human. `ANTIPHON_RC_BUILD_MODE` stays unset (`clean`). Do not start a run from this task.

1. Fetch again. If `origin/master` is not `649be71340739084e143c5503ee862218615671c`, repeat the project-file and index checks in section 3 before using the new tip. Run the Windows list in section 1. It holds `C:\Antiphon\verification\native-run.lock` (`docs/release-gates.md:170`). A live owner is never stolen.
2. A human pushes the new line without force: `git push origin <full-sha>:refs/heads/rc/2026-12-26`. Today's date is 2026-12-26 and the last line is `rc/2026-12-23`. `release-candidate` journals an existing ref and refuses an omitted `--ref` (`docs/release-gates.md:1086` and `:1119`). It does not create the branch.
3. From the candidate checkout: `scripts\antiphon.cmd release-candidate --ref rc/2026-12-26 --release-root <root>`. Check the candidate id and the full SHA. Then `scripts\antiphon.cmd qualification-invariant-preflight --merge --expected-source-sha <pin>`. A few minutes. A stale index or land-graph record refuses the pin.
4. Save `impacted-classes --range 4cc0a91cf320b7b677d77c533fafc8270ecf9273..<new> --release-uncapped --json`. The first run uses `-SelectionMode Impact -BaselineSha 4cc0a91cf320b7b677d77c533fafc8270ecf9273 -ImpactSelectionPath <file>`. The base must be a proper ancestor (`docs/release-gates.md:132`). `de5b80e9ff` is refused. No passes carry into the first run.
5. Publish the checkpoint tool and confirm the marker, as section 7 says, before `qualification-start-supervisor`.
6. Windows cut (85 min) and the Linux server2 packs (100 min, CARD-2368) can run at the same time. The Linux packs do not take the desktop native lock. Admission (33 min) starts after the slower of the two. Then start (20 min) and the run (60 to 90 min). Wall clock after the pre-cut list, when the two cuts start together: max(85, 100) + 33 + 20 + 60..90, about 213 to 243 minutes. A Linux pack run on the desktop queues on the same lock and the times add.
7. Leave CARD-2140 off for the whole of that window. Coverage carry-over is already on once the server of this pin is deployed. Deploy of the server and of the runner image can proceed beside qualification; they are not the cut. Do not publish from the cut.

## Not done, noted

The skill was not edited, `DelegationUnitTests.cs:280` was not given a roster row, and neither the index generator nor `land-graph-precheck --check` was executed.

## Uncertainties

- `origin/master` can move before the cut. This note is `649be71340739084e143c5503ee862218615671c`.
- The OwnWorktree snapshot has no `HasDefaultValue` while the migration sets `defaultValue: false`. Not confirmed with `dotnet ef`.
- Freshness of the index and the land-graph manifest is the file set those tools hash, not a run of the tools.
- CARD-2745 and CARD-2746 were read from the commits and `docs/session-runtime-invariants.md`. Their board cards were not opened. The earlier search for CARD-2745 against the board returned no card text; the commits since `474fb94320` are the text used here.
