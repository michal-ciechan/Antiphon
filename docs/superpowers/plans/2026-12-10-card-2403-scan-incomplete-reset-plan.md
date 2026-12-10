# CARD-2403 Incomplete holder scan must not stall a clean pushed reset

Planning base `4170e7165a64ec1c6509231a3ff36ecd42f94fd1`. `origin/master` at the check was `ce76b7378` (`fix(CARD-2402): seed skipDangerousModePermissionPrompt on the armed check settings file`). `git diff` of `RunnerWorkspaceSlotPool.cs`, `WorkspaceSlotSeams.cs`, and `docker/session-runner-grok/antiphon-workspace-holder-probe.c` between this base and that tip is empty. Line numbers below are this worktree and that tip.

No open Review card already makes a clean pushed reset survive `lingering: scan incomplete`. CARD-2061 (Review) auto-releases only `custody` / `lingering` rows that carry `SettledLeaseGeneration`. CARD-2369 (Backlog) asks whether any other quarantine reason can be proved disposable. This plan does not decide that question. Plan `1d996717` is the landed CARD-2368 plan (`docs/superpowers/plans/2026-12-08-card-2368-checkpoint-output-layout-plan.md` at `a51d3079edc2d9a6bdd409c0ef5a8837c0474dec`). Its rejected shape stays rejected.

## Ground truth

| Premise | What the code does | Implication |
|---|---|---|
| Four of the five server2-temp rows were `filesystem` / `reset` with detail `lingering: scan incomplete` or `clean: lingering: scan incomplete`. The tasks had succeeded. A later manual scan found 0 holders, a clean tree, and HEAD on origin. | `SettleAsync` scans once (`RunnerWorkspaceSlotPool.cs:496`). An incomplete result there defers, then quarantines as `custody` / `lingering` (`:503`). The incident class is the later scan. After unpushed (`:520`) and dirt (`:526`) have both returned null, `ResetForFreeAsync` scans again (`:616-618`) and `ResetSlotCheckoutAsync` scans after the clean (`:661-663`). `CleanSlotAsync` scans once per deleted candidate (`:966-968`) and prefixes the same text with `clean: ` (`:992`). Any of those strings is stored as `filesystem` / `reset` (`:557-560`). | The witness arms its incomplete result only after `LeaseAsync` returns, and only on the reset scans. The first release scan stays complete. A failure of that first scan is the existing deferral, not this bug. |
| The ledger says only `scan incomplete`. Budget, exit, and stderr are not recorded. | `HolderDetail` (`:877-884`) appends the words and any named holders. `ProcWorkspaceSlotProcessProbe.ObserveWithCapabilities` (`WorkspaceSlotSeams.cs:130-182`) sets `Complete` from `ExitCode == 0`, redirects stdout only, and on the 5s cancel or a start failure returns `HolderScan(false, [])` with no exit and no stderr. | The quarantine text and one runner warning must carry budget, exit, timeout, and bounded stderr. |
| The likely production exit is the probe's own alarm, and the running container cannot tell. | `antiphon-workspace-holder-probe.c:148` calls `alarm(4)` with no handler, so SIGALRM terminates the walk. A finished incomplete walk returns 1 (`:178`). Bad arguments or a procfs check return 2 (`:143-154`). The C# budget is 5s (`WorkspaceSlotSeams.cs:99`), so the alarm fires first. Node's `close` reports SIGALRM as a signal with a null code; the witness uses `System.Diagnostics.Process.ExitCode`, which on Unix is 128 plus the signal number. SIGALRM is 14, so the expected integer is 142. Stderr of that death is empty. The probe's contract is still one `pid c` or `pid f` line on stdout. | Record the integer. Do not change the C file or the image in this card. A later card can raise `alarm(4)` and the 5s budget together only after a log shows 142 on a walk that a longer budget would finish. |
| A complete empty scan is the holder-free proof. An incomplete scan is not. | `HolderScan` (`WorkspaceSlotSeams.cs:27-30`) means every visible process was observed or proved unable to hold the path. The pool comment at `:869-875` says an incomplete scan is lingering. `IWorkspaceSlotProcessProbe` alone stays fail-open; production uses the probe that implements `IWorkspaceHolderScan`. | A retry may spend extra attempts only while the result is incomplete and names zero holders. The attempt that proceeds must be complete and empty. |
| Manual `Pushed` refuses unpublished or dirty work and then force-removes the worktree. It does not rescan holders. | `ReleaseQuarantineAsync` (`:1374-1378`) calls `UnpushedAsync` and `DirtAsync`. `ce00374ea08b` is `custody` / `unpushed` because reflog `84d97287` is on no origin ref (`UnpushedAsync` keeps reflog SHAs). | Automatic removal uses that same pair, plus a complete empty scan, and only for the scan-incomplete `filesystem` / `reset` shape. The unpushed row stays open. |
| CARD-2061 maintenance does not see these rows. | `SettledLeaseGeneration` is set only for `custody` / `lingering` (`:1289-1290`). `RecheckSettledQuarantinesAsync` (`:1450-1452`) filters on that pair. Removal also requires `ScheduledExecute` (`:1499`), which defaults false (`PhoneHomeWorkspaceSlotSettings.cs:28`, `docker-compose.server2-runner.yml` default false). | The reset retry is the fix that runs while the flag is false. The narrow recheck stays behind the flag. |
| Five open rows refuse every new lease. | Admission counts open rows and refuses when the count is greater than `MaxQuarantinedDirectories` (`:126-130`). The default is 4 (`PhoneHomeWorkspaceSlotSettings.cs:24`). | Do not raise the limit. One avoided quarantine, or one later `Pushed` close, is what restores admission. |

Debug `5858a2b2` is the evidence for the five dir ids, the four `Pushed` releases, and the reflog commit on `ce00374ea08b`. This plan does not release a directory and does not copy evidence.

## Decisions

- **D-1. Record the probe result on the scan and in the quarantine text.** Add optional `HolderScanObservation` on `HolderScan`: `BudgetMilliseconds`, `ExitCode` (`int?`), `TimedOut`, and `Stderr` bounded to 200 characters with CR/LF turned into spaces. `new HolderScan(complete, holders)` keeps compiling. `HolderDetail` appends, only when the scan is incomplete and an observation is present: `budgetMs=<n> exit=<int|none> timedOut=<true|false> stderr=<text>`. `ObserveWithCapabilities` redirects stderr, fills the observation from the exit or from the 5s cancel, and on `Win32Exception` / `IOException` / `UnauthorizedAccessException` sets `exit=none` and puts the exception type and bounded message in stderr. The pool logs one warning per incomplete reset scan with those four fields. The production observer path stays `/usr/local/lib/antiphon-workspace-holder-probe`. An internal constructor argument lets a test point at a script. The default argument keeps today's path.
- **D-2. Retry an incomplete zero-holder scan twice inside one reset, then still quarantine.** `ResetIncompleteScanRetries` is 2, beside `QuarantineChecksPerPass`. One counter is created in `SettleAsync` and passed through `ResetForFreeAsync`, `ResetSlotCheckoutAsync`, `CleanSlotAsync`'s `RequireNoHolder`, and the two post-reset `CheckFreeAsync` calls at `:549` and `:553`. A complete scan, or a scan that names any holder, returns immediately. An incomplete zero-holder scan spends one retry. When the counter is spent, the last incomplete result is the quarantine detail, including the D-1 tokens. Lease preflight, cold-reset preflight, and the CARD-2061 removal scans stay single-shot. The first `SettleAsync` scan at `:496` stays single-shot, so today's defer-then-`custody`/`lingering` path is unchanged.
- **D-3. Auto-release only a settled scan-incomplete filesystem reset, with the manual Pushed proof plus a complete empty scan.** On quarantine, set `SettledLeaseGeneration` when `SettledRelease` is true, the class is `filesystem`, the reason is `reset`, the error contains `scan incomplete`, and the error does not contain `pid=`. Extend the recheck filter with that same shape. Leave the `custody` / `lingering` arm as it is. The removal path is the existing one: ownership, one complete empty scan, the 15s origin fetch, `UnpushedAsync` null, `DirtAsync` null, evidence retention, then disposition `Pushed` and `workspace_slot_quarantine_auto_released`. `ScheduledExecute` false still returns `scheduled_execution_disabled` and leaves the directory. A named holder, an unpushed reflog, dirt, a failed fetch, or an incomplete recheck scan leaves it open.
- **D-4. Do not repeat the parked widening.** Do not treat an incomplete scan as empty. Do not call `ScanForUnlink`. Do not change `RunnerWorkspaceNoFollowDelete`, `protected_repository`, the keep-list, checkpoint output names, or the CARD-2368 producer. Do not edit `antiphon-workspace-holder-probe.c`. Do not raise `MaxQuarantinedDirectories`. Do not drop reflog SHAs from `UnpushedAsync`. Do not bypass `ScheduledExecute`. Do not auto-release `custody` / `unpushed`, `custody` / `dirty`, checkout failure, `protected_repository`, or a reset whose detail names a `pid=`. Those are CARD-2369 or a later image card, not this one. The rejected branches named by CARD-2368 D-8 (`feat/card-task-5d560c38`, `feat/card-task-47c6f936`, `feat/card-task-038a9281`) stay references.

Rejected with D-2: a single extra scan that is allowed to proceed while still incomplete. Rejected with D-3: closing every `filesystem` / `reset` row that happens to be clean. The `protected_repository` rows from the December 8 stall are a different refusal and stay on the operator path.

## What this slice does not touch

`docker/session-runner-grok/antiphon-workspace-holder-probe.c`, the Dockerfile `setcap` lines, `RunnerWorkspaceNoFollowDelete`, `WorkspaceSlotContracts` routes and DTOs, `PhoneHomeWorkspaceSlotSettings` defaults, Windows `Incomplete_scan_defers_release` behavior, the CARD-2061 custody proof, and the live ledger. No session waits for input. No migration, public route, operation label, remote script, or statement budget.

## Slices

| Slice | Files and outcome | Direct evidence |
|---|---|---|
| S0, failing witnesses | Add the four pool methods below to `tests/Antiphon.SessionRunner.Tests/C0824WorkspaceSlotResetTests.cs`. No production edit. | The red run below. Commit this slice before S1. |
| S1, observation | `WorkspaceSlotSeams.cs`: the optional observation, stderr and exit capture, the test observer path. `RunnerWorkspaceSlotPool.cs`: `HolderDetail` tokens and the warning. Add the two probe methods and `C2403_ExhaustedIncompleteScanRecordsProbeDetail` in the same test class. | Those three methods fail on the missing tokens or the null observation, then pass once the capture is wired. Commit the failing assertions before that wiring. |
| S2, retry | `RunnerWorkspaceSlotPool.cs`: the private reset helper and the call sites in D-2. | `C2403_CleanPushedReleaseSurvivesOneIncompleteResetScan` goes from quarantined to `released`. The exhausted and named-holder methods stay quarantined. |
| S3, narrow recheck | `RunnerWorkspaceSlotPool.cs`: `SettledLeaseGeneration` and the recheck filter in D-3. No other removal predicate changes. | The auto-release method closes with `Pushed`. The flag-off method stays open. |

Existing tests affected under [CARD-1782](../../testing-and-build.md#impacted-classes-card-1782): none expected. `tests/impacted-classes.json` does not list `RunnerWorkspaceSlotPool.cs` against this reset class. `HolderScan`'s new parameter is optional, so `C0824WindowsSlotHolderTests` still constructs `HolderScan(bool, holders)`. Code re-runs `scripts/antiphon impacted-classes --path src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs,src/Antiphon.SessionRunner/WorkspaceSlotSeams.cs,tests/Antiphon.SessionRunner.Tests/C0824WorkspaceSlotResetTests.cs --json` and adds a checkpoint row only if that command returns one. The 25 existing `[Test]` methods on the reset class stay as they are and are not in CP-1.

This is not a new shared seam. The rule stays on the reset owner. Preserved behavior: an incomplete scan is still not holder-free, a named holder still quarantines, and an unpushed reflog still quarantines as `custody` / `unpushed`.

## Witnesses

All eight methods are `[Test]` on `C0824WorkspaceSlotResetTests`, which is already `[NativeLinuxOnly]`, `[Timeout(60_000)]`, and `[ParallelLimiter<ProcessSpawnLimit>]`. Do not raise that timeout. Use `C0824SlotScratch.Create()` and a fake `IWorkspaceHolderScan` for the pool methods. The probe methods use `ProcWorkspaceSlotProcessProbe` with a script path and a short budget. They do not start `/usr/local/lib/antiphon-workspace-holder-probe`.

Arm the fake only after `LeaseAsync` returns. The create path scans once inside `ResetSlotCheckoutAsync` (`:661`) before the lease returns. Counting from pool construction makes the settle scan look like a reset scan and turns this bug into the old deferral.

**V-1 `C2403_CleanPushedReleaseSurvivesOneIncompleteResetScan`.** Lease A on a published clean slot. After lease, scan 1 is complete and empty. Scan 2 is incomplete, zero holders. Scan 3 and later are complete and empty. Release with `TaskSettled = true`.

Green: outcome `released`, the slot path is unchanged, open quarantine count is 0.

Red, on S0 before S2: outcome `quarantined`. One open row, `Class` `filesystem`, `Reason` `reset`, `Error` containing `lingering: scan incomplete`, not containing `pid=`. The failing assertion is `Outcome.ShouldBe("released")`.

**V-2 `C2403_NamedHolderDuringResetStillQuarantines`.** Same arming. Scan 1 complete and empty. Scan 2 returns one holder `pid=4242`, `argv0=sleep`, `kind=cwd`. Green on both sides of S2: outcome `quarantined`, the directory remains, `Error` contains `pid=4242`. A retry that ignores a named holder fails this.

**V-3 `C2403_UnpushedCommitStillQuarantines`.** All scans complete and empty. Follow `C0824_UnpushedReflogOnlyCommitQuarantines`: commit on a side branch, check out the published task branch, delete the side branch, and push the task branch so the unpublished SHA remains only in the HEAD reflog. Release. Green on both sides of S2 and S3: outcome `quarantined`, `Reason` `unpushed`, the directory remains. This is the `ce00374ea08b` shape. Do not delete that reflog and do not drop reflog SHAs from `UnpushedAsync`.

**V-4 `C2403_ExhaustedIncompleteScanRecordsProbeDetail`.** After lease, scan 1 is complete and empty. Scans 2, 3, and 4 are incomplete, zero holders, observation `BudgetMilliseconds=5000`, `ExitCode=142`, `TimedOut=false`, `Stderr="probe-stderr"`. Later scans are complete and empty.

Green after S1 and still after S2: outcome `quarantined`, directory remains, `Error` contains `scan incomplete`, `budgetMs=5000`, `exit=142`, `timedOut=false`, and `stderr=probe-stderr`, and does not contain `pid=`.

Red, once the observation type exists and before `HolderDetail` appends it: the same release quarantines, and `Error.ShouldContain("exit=142")` fails because the text is only `lingering: scan incomplete`.

**V-5 `C2403_ProbeCapturesExitAndStderr`.** Script prints `probe-stderr` to stderr and exits 1. `Scan` is incomplete, `ExitCode` is 1, `TimedOut` is false, `Stderr` contains `probe-stderr`, holders are empty. Red before the capture: `Observation` is null.

**V-6 `C2403_ProbeTimeoutIsIncomplete`.** Budget 200ms. Script `sleep 30`. `Scan` is incomplete, `TimedOut` is true, and the child has exited. Do not leave the sleep running. This method must not wait the production 5s.

**V-7 `C2403_SettledScanIncompleteQuarantineAutoReleasesWhenScanCompletes`.** `ScheduledExecute=true`, `TaskSettled=true`. After lease, scan 1 complete and empty; scans 2, 3, and 4 incomplete and empty; later scans complete and empty. Release quarantines. Advance the fixture clock 15 minutes and `MaintainAsync`. Green after S3: the row is closed, `Disposition` `Pushed`, the directory is gone. Red on S0: `IsOpen` stays true. The failing assertion is `IsOpen.ShouldBeFalse()`.

**V-8 `C2403_ScanIncompleteQuarantineStaysOpenWithoutScheduledExecution`.** The same quarantine with `ScheduledExecute` left false. After the clock advance and `MaintainAsync`, the row stays open. Green on both sides of S3. Removing the flag check fails it once S3 exists.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards) and [R5](../../test-performance-standards.md#rules). No duration here is a measured p95. The reset class comment records n=5 Linux per-case p95 at or under 5.200s and a 60s timeout (`C0824WorkspaceSlotResetTests.cs:12-16`). The CARD-2368 plan's Linux Reset runs of 64.2s, 84.6s, and 97.3s were whole-class build-plus-run anchors.

Each pool method is one scratch lease or release on the existing per-process git template. The two probe methods start one short child each. No database, AppHost, browser, or extra compiler. Provisional execution for the eight methods is under a minute. CP-1 `EstimatedMinutes` is 12, covering one cold `tests/Antiphon.SessionRunner.Tests` build plus those methods. An estimate of 12 stays at or under 15, so the derived row timeout `max(15, 3 * 12)` is 36 minutes and stays under the 45-minute advisory. Do not pass `--row-timeout`. Slot wait is separate. Record build, slot wait, and test time apart. If the first cold build exceeds 15 minutes, stop and raise `EstimatedMinutes` from that sample to about twice the build. A row over 30 minutes is a Debug timing task. The production 5s probe budget and the 4s alarm are not test durations.

## Verification design

V-1 through V-8 are the methods above. R-1: the retry helper is used only at the D-2 sites. R-2: the settle scan at `:496` is still one call. R-3: `ScheduledExecute` false does not remove. R-4: the 25 existing reset methods are not edited. There is no positive-control execution in Code.

The stated red run, after the S0 commit and before any production edit: `scripts/antiphon build-slot --label c2403-red -- dotnet run --project tests/Antiphon.SessionRunner.Tests -- --treenode-filter '/*/*/C0824WorkspaceSlotResetTests/(C2403_CleanPushedReleaseSurvivesOneIncompleteResetScan*)|(C2403_SettledScanIncompleteQuarantineAutoReleasesWhenScanCompletes*)'`. Native output. No `--output` and no `OutputPath`. Expect 2 executed, 2 failed, 0 skipped. V-1 fails on `Outcome.ShouldBe("released")` with actual `quarantined`. V-7 fails on `IsOpen.ShouldBeFalse()` with actual true. A build failure, a throw, or zero tests is not red. This run is unlisted because the checkpoint `Expect` column cannot record an expected failure. The reason is those two assertions.

### Checkpoints

One row. Native Linux. The class skips on any other OS, so a Windows run does not satisfy `Min`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.SessionRunner.Tests -> bin-c2403/ | scan-incomplete | `/*/*/C0824WorkspaceSlotResetTests/(C2403_CleanPushedReleaseSurvivesOneIncompleteResetScan*)\|(C2403_NamedHolderDuringResetStillQuarantines*)\|(C2403_UnpushedCommitStillQuarantines*)\|(C2403_ExhaustedIncompleteScanRecordsProbeDetail*)\|(C2403_ProbeCapturesExitAndStderr*)\|(C2403_ProbeTimeoutIsIncomplete*)\|(C2403_SettledScanIncompleteQuarantineAutoReleasesWhenScanCompletes*)\|(C2403_ScanIncompleteQuarantineStaysOpenWithoutScheduledExecution*)` | V-1 through V-8 | all listed, 0 failed | 8 | 12 | true |

The eight prefixes match only these methods. No other method starts with `C2403_`. Quote the filter as one argument. Inspect the fresh TRX for eight executed names and zero failed. `--list-tests` is not the receipt.

## Mutation pack

Code does not run these. Each positive control is one method on the committed green tip, then restored.

| PC | Mutant | Red witness | Filter |
|---|---|---|---|
| PC-1 | Return the first reset scan and ignore the retry counter. | V-1 quarantines instead of `released`. | `/*/*/C0824WorkspaceSlotResetTests/C2403_CleanPushedReleaseSurvivesOneIncompleteResetScan` |
| PC-2 | Treat an incomplete reset scan as complete. | V-4's directory is removed or the outcome is `released`. | `/*/*/C0824WorkspaceSlotResetTests/C2403_ExhaustedIncompleteScanRecordsProbeDetail` |
| PC-3 | Leave `exit=` and `stderr=` out of `HolderDetail`. | V-4 does not contain `exit=142`. | `/*/*/C0824WorkspaceSlotResetTests/C2403_ExhaustedIncompleteScanRecordsProbeDetail` |
| PC-4 | Select every open quarantine in the recheck, or skip `UnpushedAsync`. | V-3's directory is removed. | `/*/*/C0824WorkspaceSlotResetTests/C2403_UnpushedCommitStillQuarantines` |
| PC-5 | Drop the `ScheduledExecute` return. | V-8 closes. | `/*/*/C0824WorkspaceSlotResetTests/C2403_ScanIncompleteQuarantineStaysOpenWithoutScheduledExecution` |

A zero-test run or a build error is not red. Restore every mutant before the next one.

## Placement

`GET /api/runner-defaults` returned revision 2, `globalRunnerId` `server2`, and an empty `kindDefaults`. `GET /api/session-runners` returned desktop (windows, accepting), server2 (linux, draining), and server2-temp (linux, accepting). Omit `--runner`. Omit `--platform`. The card is Any. The checkpoint lane is Native Linux because the class carries `[NativeLinuxOnly]` and skips elsewhere. Do not pass `--platform Any`.

## Restart and activation

This is a SessionRunner change. The running pool does not pick it up from a source land. Activation needs a session-runner restart on the Linux runners that host workspace slots, after the image already contains today's probe binary. This plan does not restart anything, does not change a setting, and does not require an AppHost restart. A master land is not activation. Existing open rows stay on the CARD-1960 `Pushed` procedure until a restarted runner with `ScheduledExecute` true runs the D-3 recheck.

## Complexity

One optional field, one private retry helper, and a narrower disjunct on the existing recheck. Eight test methods. No new type beyond the observation record, and no new project, route, migration, or setting.
