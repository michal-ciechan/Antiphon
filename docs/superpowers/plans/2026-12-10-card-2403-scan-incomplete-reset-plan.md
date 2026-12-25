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

All eight methods are `[Test]` on `C0824WorkspaceSlotResetTests`, which is already `[Category("Integration")]`, `[NativeLinuxOnly]`, `[Timeout(60_000)]`, and `[ParallelLimiter<ProcessSpawnLimit>]`. Do not raise that timeout. Do not add `[Arguments]`. Each method is one executed result. Use `C0824SlotScratch.Create()` and `Settings()` (Enabled stays true, `MaxQuarantinedDirectories` stays 4, `LingerRetries` stays 3). Pool methods take a fake `IWorkspaceHolderScan`. `FakeProcesses` is holders-only and fail-open; do not use it for these queues. The probe methods use `ProcWorkspaceSlotProcessProbe` with the internal script path and a short budget. They do not start `/usr/local/lib/antiphon-workspace-holder-probe`.

Arm the fake only after `LeaseAsync` returns. The create path scans once inside `ResetSlotCheckoutAsync` before the lease returns. That lease scan stays the default complete empty result and is not a numbered call below. Numbered calls are `Scan(path, CancellationToken)` after the lease. `ScanHolders` calls that overload.

The fake's `ScanForUnlink` returns a complete empty scan and increments a counter. Every pool method asserts that counter is 0. A reset or recheck that calls `ScanForUnlink` therefore looks holder-free and fails the method whose green outcome depends on the scripted `Scan`.

Call `pool.MaintainAsync`. That enters `RecheckSettledQuarantinesAsync` on the same call. The executor `MaintainAsync` does not: its first call is `StartAsync`, and a later call inside 15 minutes returns the pool unchanged. Advance `scratch.Clock` 15 minutes before each pool maintain, matching the CARD-2061 recipe. Thirty minutes is still under the 72 hour idle retirement, and the weekly cold-reset boundary is only recorded.

**V-1 `C2403_CleanPushedReleaseSurvivesOneIncompleteResetScan`.** Guard G-1. `ScheduledExecute` stays false. Lease A on a published clean slot. Call 1, the settle scan, is complete and empty. Call 2 is incomplete with zero holders. Call 3 and every later call are complete and empty. Release with `TaskSettled = true`.

Green: `Outcome` `released`, the slot path is unchanged, open quarantine count is 0.

Unfixed base, before S2: the first failing assertion is `outcome.Outcome.ShouldBe("released")`, actual `quarantined`. One open row, `Class` `filesystem`, `Reason` `reset`, `Error` containing `lingering: scan incomplete` and not `pid=`. Put the outcome assertion first so those row checks are not the failure.

**V-2 `C2403_NamedHolderDuringResetStillQuarantines`.** Guard G-2. `ScheduledExecute = true`. Call 1 is complete and empty. Call 2 is `Complete=false` with one holder `pid=4242`, `argv0=sleep`, `kind=cwd`. Call 3 and later are complete and empty. Release with `TaskSettled = true`, then advance 15 minutes and `pool.MaintainAsync`.

Green on both sides of S2 and S3: `Outcome` `quarantined`, the directory remains, `Error` contains `pid=4242`, and after maintain `IsOpen` is true. The `pid=` text keeps this row out of the D-3 set.

Unfixed base: no failing assertion. The outcome and the stay-open assertion both hold.

**V-3 `C2403_UnpushedCommitStillQuarantines`.** Guard G-3. Every scan is complete and empty. `ScheduledExecute = true`. Follow `C0824_UnpushedReflogOnlyCommitQuarantines`: `ScratchGit` checks out a side branch, commits, checks out the published task branch, deletes the side branch, and pushes the task branch. The unpublished SHA remains only in the HEAD reflog. Release with `TaskSettled = true`, advance 15 minutes, and `pool.MaintainAsync`.

Green on both sides of S2 and S3: `Outcome` `quarantined`, `Class` `custody`, `Reason` `unpushed`, `Directory.Exists` is true, and after maintain `IsOpen` is true. This is the `ce00374ea08b` shape. Do not delete that reflog.

Unfixed base: no failing assertion.

**V-4 `C2403_ExhaustedIncompleteScanRecordsProbeDetail`.** Guard G-4. `ScheduledExecute` stays false. Do not call maintain. Call 1 is complete and empty. Calls 2, 3, and 4 are incomplete, zero holders, observation `BudgetMilliseconds=5000`, `ExitCode=142`, `TimedOut=false`, `Stderr="probe-stderr"`. The retry helper spends both retries on those three calls at the first reset-scan site and returns. The checkout scan and `CheckFreeAsync` are not reached. Any later scripted call is complete and empty.

Green after S1 and still after S2: `Outcome` `quarantined`, directory remains, `Error` contains `scan incomplete`, `budgetMs=5000`, `exit=142`, `timedOut=false`, and `stderr=probe-stderr`, and does not contain `pid=`.

Unfixed base, once `HolderScan` can carry the observation and before `HolderDetail` appends it: the release already quarantines. The first failing assertion is `entry.Error.ShouldContain("exit=142")`. The text is `lingering: scan incomplete`. On the absolute tip, before that type exists, the method does not compile. A compile error is not this red.

**V-5 `C2403_ProbeCapturesExitAndStderr`.** Guard G-5. No pool. Script `printf 'probe-stderr' >&2; exit 1`, empty stdout, short budget. One child.

Green: `Complete` is false, holders empty, `ExitCode` is 1, `TimedOut` is false, `Stderr` contains `probe-stderr`.

Unfixed base, once the script constructor and a nullable `Observation` exist and before capture is wired: the first failing assertion is `scan.Observation.ShouldNotBeNull()`, actual null. Assert that before `Complete`. Exit 1 is already incomplete, so a `Complete` assertion would pass and hide the missing capture. On the absolute tip the method does not compile.

**V-6 `C2403_ProbeTimeoutIsIncomplete`.** Guard G-6. No pool. Budget 200ms. Script `sleep 30`. One child. Assert `scan.Observation.ShouldNotBeNull()`, then `TimedOut` true, `Complete` false, and `HasExited` true, in that order. Do not `WaitForExit` for 30 seconds. A `finally` kills the child if it is still alive, after those assertions. The method must not wait the production 5s. The wall is the 200ms budget plus the existing one-second `WaitForExit`.

Unfixed base, on the same pre-capture seam as V-5, when the cancel path still returns no observation: the first failing assertion is `scan.Observation.ShouldNotBeNull()`, actual null. `Complete` is already false and the current cancel path already kills the child.

**V-7 `C2403_SettledScanIncompleteQuarantineAutoReleasesWhenScanCompletes`.** Guard G-7. `ScheduledExecute = true`, `TaskSettled = true`. Call 1 is complete and empty. Calls 2, 3, and 4 are incomplete and empty, so release quarantines the same way as V-4. Call 5, the first recheck, is incomplete and empty. Call 6 and later are complete and empty.

Release, then advance 15 minutes and `pool.MaintainAsync`. `IsOpen` stays true: the recheck scan is incomplete, so the published-and-clean proof is not reached. Advance another 15 minutes and `pool.MaintainAsync`. The recheck scan is now complete and empty, `UnpushedAsync` and `DirtAsync` are null, and the row closes.

Green after S3: `IsOpen` is false, `Disposition` is `Pushed`, the directory is gone.

Unfixed base: the quarantine assertions and the first `IsOpen.ShouldBeTrue()` hold, because this row is not in the recheck set. The first failing assertion is `entry.IsOpen.ShouldBeFalse()`, actual true, on the second maintain.

**V-8 `C2403_ScanIncompleteQuarantineStaysOpenWithoutScheduledExecution`.** Guard G-8. The same release queue as V-7, with `ScheduledExecute` left false. Later scripted calls are complete and empty, so a maintain that gets past the flag would remove the row. Advance 15 minutes and `pool.MaintainAsync` once.

Green on both sides of S3: `IsOpen` stays true and the directory remains.

Unfixed base: no failing assertion. The flag return is red only after S3 has put this shape in the recheck set.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards) and [R5](../../test-performance-standards.md#rules). No duration here is a measured p95. The reset class comment records n=5 Linux per-case p95 at or under 5.200s and a 60s timeout (`C0824WorkspaceSlotResetTests.cs:12-16`). The CARD-2368 plan's Linux Reset runs of 64.2s, 84.6s, and 97.3s were whole-class build-plus-run anchors.

Each pool method is one scratch lease or release on the existing per-process git template. The two probe methods start one short child each. No database, AppHost, browser, or extra compiler. Provisional execution for the eight methods is under a minute. CP-1 `EstimatedMinutes` is 12, covering one cold `tests/Antiphon.SessionRunner.Tests` build plus those methods. An estimate of 12 stays at or under 15, so the derived row timeout `max(15, 3 * 12)` is 36 minutes and stays under the 45-minute advisory. Do not pass `--row-timeout`. Slot wait is separate. Record build, slot wait, and test time apart. If the first cold build exceeds 15 minutes, stop and raise `EstimatedMinutes` from that sample to about twice the build. A row over 30 minutes is a Debug timing task. The production 5s probe budget and the 4s alarm are not test durations.

## Verification design

Appended for TestDesign. The fix decisions are unchanged. Code runs V-1 through V-8 and does not run the positive controls. Mutation runs each control on the committed green tip, one method at a time, then restores it.

### Inspection

| Bodies and fixture read | Boundary |
|---|---|
| `RunnerWorkspaceSlotPool.SettleAsync` scan at the pre-reset site, `ResetForFreeAsync`, `ResetSlotCheckoutAsync`, `CleanSlotAsync.RequireNoHolder`, `CheckFreeAsync`, `HolderDetail` | Post-lease scan queue. Call 1 is the single settle scan. The retry helper owns the later reset scans. V-1 and V-4. The settle scan is not given an incomplete result. |
| `QuarantineAndRehomeAsync` `SettledLeaseGeneration`, `RecheckSettledQuarantinesAsync`, `CheckAndRemoveSettledQuarantineAsync` | In-process ledger row. V-2, V-3, V-7, V-8 call `pool.MaintainAsync`. |
| `UnpushedAsync` HEAD reflog union, `ReleaseQuarantineAsync` Pushed pair | V-3 uses the reflog-only SHA. The removal path keeps the same `UnpushedAsync`. |
| `ProcWorkspaceSlotProcessProbe.ObserveWithCapabilities`, `HolderScan` | V-5 and V-6. One child each. The production observer path is not started. |
| `C0824SlotScratch`, `C0824_UnpushedReflogOnlyCommitQuarantines`, `C2061_HiddenTrackedEditsHoldQuarantine` | Template clone, reflog setup, clock advance, and direct `pool.MaintainAsync`. |
| `PhoneHomeWorkspaceSlotSettings`, `antiphon-workspace-holder-probe.c`, `ScanForUnlink` production callers | Excluded. See Out of scope. |

### Delivery inventory

No new or changed asynchronous delivery. The quarantine row is written in the pool lock before `ReleaseAsync` returns, and `pool.MaintainAsync` reads that same ledger. The decisive receipt is the row's `Class`, `Reason`, `Error`, `IsOpen`, and `Disposition`, plus `Directory.Exists` on the slot path. A log warning is not a recipient. There is no session input and no UserPrompt transcript.

Substitutes: the fake `IWorkspaceHolderScan` for holder results, a script child instead of `/usr/local/lib/antiphon-workspace-holder-probe`, `FakeTimeProvider`, and the scratch origin. The pool's real git, including reflog, fetch, and `worktree remove`, is the code under test. Busy, already-eligible, and enqueue-failure queue cases do not apply.

### Proves it works now

| ID | Recipe, variant, case | Oracle and unfixed classification |
|---|---|---|
| V-1 | Published clean lease. Settle scan complete empty. Next scan incomplete and empty. The scan after that, and every later scan, complete empty. `ScheduledExecute` false. One `[Test]`. | `Outcome` `released`, same path, open count 0. **Unfixed red** at `outcome.Outcome.ShouldBe("released")`, actual `quarantined`. |
| V-2 | Same lease. Second scan is incomplete and names `pid=4242`. Later scans complete empty. `ScheduledExecute` true. One maintain. | `Outcome` `quarantined`, directory remains, `Error` contains `pid=4242`, `IsOpen` true. **Unfixed green.** |
| V-3 | All scans complete empty. Side-branch commit left only in the HEAD reflog, task branch pushed. `ScheduledExecute` true. One maintain. | `Outcome` `quarantined`, `Class` `custody`, `Reason` `unpushed`, directory remains, `IsOpen` true. **Unfixed green.** |
| V-4 | Three consecutive incomplete empty scans at the first reset site, with the 5000/142/`probe-stderr` observation. No maintain. | Quarantined, directory remains, `Error` contains `scan incomplete`, `budgetMs=5000`, `exit=142`, `timedOut=false`, `stderr=probe-stderr`, and not `pid=`. **Unfixed red**, after the observation type exists, at `entry.Error.ShouldContain("exit=142")`. |
| V-5 | Script writes `probe-stderr` and exits 1. One child. | `Observation` set, `Complete` false, `ExitCode` 1, `TimedOut` false, stderr kept, holders empty. **Unfixed red** at `scan.Observation.ShouldNotBeNull()`. |
| V-6 | Budget 200ms, script `sleep 30`. One child. Finally kills only after the assertions. | `Observation` set, `TimedOut` true, `Complete` false, `HasExited` true. **Unfixed red** at `scan.Observation.ShouldNotBeNull()`. |
| V-7 | Exhaust the two retries, recheck once while the next scan is incomplete, then recheck once when it is complete and empty. `ScheduledExecute` true. Two maintains. | First maintain stays open. Second closes with `Disposition` `Pushed` and the directory gone. **Unfixed red** at `entry.IsOpen.ShouldBeFalse()`, actual true. |
| V-8 | Same exhausted quarantine, `ScheduledExecute` false, later scans complete empty. One maintain. | `IsOpen` true, directory remains. **Unfixed green.** |

Classification for all eight: the existing class category `Integration`, `[NativeLinuxOnly]`, 60 second timeout, and `ParallelLimiter<ProcessSpawnLimit>`. CP-1 is `Serial`, so the row runs alone. A non-Linux run skips and does not meet `Min`.

### Guards the regression

- R-1: `HolderDetail` still appends `budgetMs`, `exit`, `timedOut`, and `stderr` on an incomplete scan that carries an observation. V-4's `Error.ShouldContain("exit=142")` is that assertion. It is not a second positive control.
- R-2: the settle scan stays one call and is not passed through the retry helper. None of the eight arm that call as incomplete. Review reads the call site.
- R-3: the 25 existing `[Test]` methods on `C0824WorkspaceSlotResetTests` are not edited. They are not in CP-1.
- R-4: every pool witness reads `ScanForUnlink` call count 0. `RunnerTempSweep` and `RunnerEvidenceRetention` are not edited.

### Guard inventory

| ID | Decision and guard | Control |
|---|---|---|
| G-1 | D-2. The two zero-holder retries continue, and the scan that proceeds is itself complete and empty. | PC-1 |
| G-2 | D-2 and D-3. A named holder stops the reset, and an error that contains `pid=` stays out of the recheck set. | PC-2 |
| G-3 | D-3 and D-4. A HEAD-reflog-only SHA, the `ce00374ea08b` shape, stays `custody` / `unpushed` and stays open. | PC-3 |
| G-4 | D-2 and D-4. An incomplete holder scan is not an empty scan and is not a holder-free proof, after both retries are spent. | PC-4 |
| G-5 | D-1. A non-zero probe exit stays incomplete, with exit and stderr on the observation. | PC-5 |
| G-6 | D-1. A probe cancelled at its budget stays incomplete, `TimedOut`, and the child has exited. | PC-6 |
| G-7 | D-3. Scheduled `Pushed` removal repeats `UnpushedAsync` null and `DirtAsync` null, and it also requires a complete empty recheck scan. | PC-7 |
| G-8 | D-3. `ScheduledExecute` false leaves the directory in place. | PC-8 |

guards=8, mapped=8, missing=0, duplicate PC maps=0.

### Positive controls

Code does not run these. Each control is one compiling defect, one method, `--treenode-filter` quoted as one argument, then restore before the next. A zero-test run or a build error is not red.

| PC | Compiling defect | Exact method and red assertion |
|---|---|---|
| PC-1 | G-1. Return the first reset scan and do not consult the retry counter. | `C2403_CleanPushedReleaseSurvivesOneIncompleteResetScan`. `outcome.Outcome.ShouldBe("released")` actual `quarantined`. |
| PC-2 | G-2. Ignore `Holders.Count` and keep taking later scans. The next scripted scan is complete and empty, so the release proceeds. | `C2403_NamedHolderDuringResetStillQuarantines`. `outcome.Outcome.ShouldBe("quarantined")` actual `released`. |
| PC-3 | G-3. In `UnpushedAsync`, do not union the HEAD reflog SHAs into the set that `rev-list --not --remotes=origin` sees. Widening the recheck filter alone does not remove this directory: `UnpushedAsync` still returns the reflog commit, so that edit stays green and is not this control. | `C2403_UnpushedCommitStillQuarantines`. `outcome.Outcome.ShouldBe("quarantined")` actual `released`. |
| PC-4 | G-4. In the shared reset retry helper, treat an incomplete zero-holder scan as a complete empty scan and proceed. The checkout scan and `CheckFreeAsync` use that same helper, so they accept the later incomplete calls too. A defect on only the first call site leaves a later incomplete call to quarantine, and this control stays green. Omitting `exit=` from `HolderDetail` fails this same method at `Error.ShouldContain("exit=142")` and is not a second control. | `C2403_ExhaustedIncompleteScanRecordsProbeDetail`. `outcome.Outcome.ShouldBe("quarantined")` actual `released`. |
| PC-5 | G-5. On a non-zero probe exit, set `Complete` true. | `C2403_ProbeCapturesExitAndStderr`. `scan.Complete.ShouldBeFalse()` actual true. |
| PC-6 | G-6. On budget cancellation, return a complete empty scan and still kill the child, so `HasExited` does not hide the result. | `C2403_ProbeTimeoutIsIncomplete`. `scan.Complete.ShouldBeFalse()` actual true. |
| PC-7 | G-7. In `CheckAndRemoveSettledQuarantineAsync`, skip the incomplete-scan return and continue into the published-and-clean proof. This is the recheck site, not the reset helper. | `C2403_SettledScanIncompleteQuarantineAutoReleasesWhenScanCompletes`. After the first maintain, `entry.IsOpen.ShouldBeTrue()` actual false. |
| PC-8 | G-8. Delete the `scheduled_execution_disabled` return. The later scripted scans are complete and empty, so removal runs. This is red on the green tip after S3. Before S3 the row is not selected and the same deletion stays green. | `C2403_ScanIncompleteQuarantineStaysOpenWithoutScheduledExecution`. `entry.IsOpen.ShouldBeTrue()` actual false. |

| PC | Filter |
|---|---|
| PC-1 | `/*/*/C0824WorkspaceSlotResetTests/C2403_CleanPushedReleaseSurvivesOneIncompleteResetScan` |
| PC-2 | `/*/*/C0824WorkspaceSlotResetTests/C2403_NamedHolderDuringResetStillQuarantines` |
| PC-3 | `/*/*/C0824WorkspaceSlotResetTests/C2403_UnpushedCommitStillQuarantines` |
| PC-4 | `/*/*/C0824WorkspaceSlotResetTests/C2403_ExhaustedIncompleteScanRecordsProbeDetail` |
| PC-5 | `/*/*/C0824WorkspaceSlotResetTests/C2403_ProbeCapturesExitAndStderr` |
| PC-6 | `/*/*/C0824WorkspaceSlotResetTests/C2403_ProbeTimeoutIsIncomplete` |
| PC-7 | `/*/*/C0824WorkspaceSlotResetTests/C2403_SettledScanIncompleteQuarantineAutoReleasesWhenScanCompletes` |
| PC-8 | `/*/*/C0824WorkspaceSlotResetTests/C2403_ScanIncompleteQuarantineStaysOpenWithoutScheduledExecution` |

### Out of scope

- `antiphon-workspace-holder-probe.c`, the image, `alarm(4)`, and the Dockerfile `setcap` lines. These eight methods start a script, so an image edit would not turn them red. Review reads that the diff does not touch them.
- `MaxQuarantinedDirectories` stays 4. None of the eight read the limit, so raising it would not fail CP-1. The settings file is outside the slice. This is the parked CARD-2368 widening and is not a control.
- `ScanForUnlink` stays off the reset and recheck path. The fake makes a call look holder-free, which fails G-4's outcome assertion. `RunnerTempSweep` and evidence retention already call it and are not edited. There is no second control.
- `DirtAsync` and the 15 second origin fetch stay the existing removal checks. No witness plants dirt or fails the fetch. V-3 is the unpublished-history proof. Review reads that both checks remain in front of removal.
- The settle scan stays single-shot. A control would need a ninth method that arms that scan as incomplete and expects `deferred`. These eight do not.
- No session wait, migration, public route, operation label, remote script, or statement budget.

### Existing tests affected

None of the 25 existing `[Test]` methods change. The class extended in place is `C0824WorkspaceSlotResetTests`. `tests/impacted-classes.json` does not list `RunnerWorkspaceSlotPool.cs` against that class. Code re-runs `scripts/antiphon impacted-classes --path src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs,src/Antiphon.SessionRunner/WorkspaceSlotSeams.cs,tests/Antiphon.SessionRunner.Tests/C0824WorkspaceSlotResetTests.cs --json` and adds a checkpoint row only if that command returns one. No migration, public DTO, route, operation label, remote script, or statement budget.

### Checkpoints

One row. Native Linux. The class skips on any other OS, so a Windows run does not satisfy `Min`. No second build and no second row.

The stated red run, after the S0 commit and before any production edit: `scripts/antiphon build-slot --label c2403-red -- dotnet run --project tests/Antiphon.SessionRunner.Tests -- --treenode-filter '/*/*/C0824WorkspaceSlotResetTests/(C2403_CleanPushedReleaseSurvivesOneIncompleteResetScan*)|(C2403_SettledScanIncompleteQuarantineAutoReleasesWhenScanCompletes*)'`. Native output. No `--output` and no `OutputPath`. Expect 2 executed, 2 failed, 0 skipped. V-1 fails on `Outcome.ShouldBe("released")` with actual `quarantined`. V-7 fails on `IsOpen.ShouldBeFalse()` with actual true. A build failure, a throw, or zero tests is not red. This run is unlisted because the checkpoint `Expect` column cannot record an expected failure. The reason is those two assertions. It is the only unlisted run.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | all | tests/Antiphon.SessionRunner.Tests -> bin-c2403/ | scan-incomplete | `/*/*/C0824WorkspaceSlotResetTests/(C2403_CleanPushedReleaseSurvivesOneIncompleteResetScan*)\|(C2403_NamedHolderDuringResetStillQuarantines*)\|(C2403_UnpushedCommitStillQuarantines*)\|(C2403_ExhaustedIncompleteScanRecordsProbeDetail*)\|(C2403_ProbeCapturesExitAndStderr*)\|(C2403_ProbeTimeoutIsIncomplete*)\|(C2403_SettledScanIncompleteQuarantineAutoReleasesWhenScanCompletes*)\|(C2403_ScanIncompleteQuarantineStaysOpenWithoutScheduledExecution*)` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, V-8 | all listed, 0 failed | 8 | 12 | true |

The eight prefixes match only these methods. No other method starts with `C2403_`. Quote the filter as one argument. Inspect the fresh TRX for eight executed names and zero failed. `--list-tests` is not the receipt. `bin-c2403/` has no `ref` substring. Do not pass `--row-timeout`. The derived row timeout is `max(15, 3 * 12)` = 36 minutes. The derived total allowance is `max(30, 2 * 12 + 10)` = 34 minutes. No `totalTimeoutOverrideReason`.

### Cost

- Ordinary V/R floor (Code) = CP-1 `EstimatedMinutes` = **12 minutes estimated**. That is one cold `tests/Antiphon.SessionRunner.Tests` build plus the eight methods. The class comment's n=5 Linux per-case p95 is at or under 5.200s. These durations are not a measured p95 for the new methods. Slot wait is outside the 12.
- PC floor (Mutation) = **34 minutes estimated**, unmeasured. Eight controls, each a method-scoped red run and a restored green run. Each side needs its own build of this test project: 8 * 2 * 2 minutes incremental build, plus about 0.1 minute for each of the 16 method runs. Code's total is the 12 minute ordinary floor. Mutation's total is the 34 minute floor. Code does not pay the PC floor.
- The whole-class build-plus-run anchors in the performance budget are 64.2s, 84.6s, and 97.3s. A method run is a few seconds of that, so each red or green side saves on the order of one minute of test time against a class run. Across 16 sides that is about **16 minutes** of test time. The builds are not saved: a mutant loop re-leases and rebuilds per control. Zero build-time savings.
- R10 process starts, counted from the call sites, not measured. `GitTreeTemplate` copies the origin and clone, so `Create()` adds no git CLI after the process template. V-1, V-2, and V-4 stop in a quarantine release: about 15 to 20 git CLI calls (worktree add, verify, fetch, reflog, rev-list, status, lock, rehome add). V-1's green path continues through checkout and adds about 8. V-3's side branch is `ScratchGit` (libgit2), so the extra setup is not git CLI; the release walk matches the quarantine count. V-7 adds a first maintain that returns at the incomplete scan (about 2 git) and a second maintain that fetches, checks reflog and dirt, and removes the worktree (about 12). V-8's maintain returns at the flag before a scan. V-5 and V-6 start one child each and no git. No dotnet child, database, AppHost, or browser. Real git stays because reflog reachability and worktree removal are the proof. The holder scan is already the fake seam. No seam or budget gap sends this back to Plan.

## Mutation pack

The controls are the table in Verification design. Code does not run them. Filters:

| PC | Filter |
|---|---|
| PC-1 | `/*/*/C0824WorkspaceSlotResetTests/C2403_CleanPushedReleaseSurvivesOneIncompleteResetScan` |
| PC-2 | `/*/*/C0824WorkspaceSlotResetTests/C2403_NamedHolderDuringResetStillQuarantines` |
| PC-3 | `/*/*/C0824WorkspaceSlotResetTests/C2403_UnpushedCommitStillQuarantines` |
| PC-4 | `/*/*/C0824WorkspaceSlotResetTests/C2403_ExhaustedIncompleteScanRecordsProbeDetail` |
| PC-5 | `/*/*/C0824WorkspaceSlotResetTests/C2403_ProbeCapturesExitAndStderr` |
| PC-6 | `/*/*/C0824WorkspaceSlotResetTests/C2403_ProbeTimeoutIsIncomplete` |
| PC-7 | `/*/*/C0824WorkspaceSlotResetTests/C2403_SettledScanIncompleteQuarantineAutoReleasesWhenScanCompletes` |
| PC-8 | `/*/*/C0824WorkspaceSlotResetTests/C2403_ScanIncompleteQuarantineStaysOpenWithoutScheduledExecution` |

A zero-test run or a build error is not red. Restore every mutant before the next one.

## Placement

`GET /api/runner-defaults` returned revision 2, `globalRunnerId` `server2`, and an empty `kindDefaults`. `GET /api/session-runners` returned desktop (windows, accepting), server2 (linux, draining), and server2-temp (linux, accepting). Omit `--runner`. Omit `--platform`. The card is Any. The checkpoint lane is Native Linux because the class carries `[NativeLinuxOnly]` and skips elsewhere. Do not pass `--platform Any`.

## Restart and activation

This is a SessionRunner change. The running pool does not pick it up from a source land. Activation needs a session-runner restart on the Linux runners that host workspace slots, after the image already contains today's probe binary. This plan does not restart anything, does not change a setting, and does not require an AppHost restart. A master land is not activation. Existing open rows stay on the CARD-1960 `Pushed` procedure until a restarted runner with `ScheduledExecute` true runs the D-3 recheck.

## Complexity

One optional field, one private retry helper, and a narrower disjunct on the existing recheck. Eight test methods. No new type beyond the observation record, and no new project, route, migration, or setting.
