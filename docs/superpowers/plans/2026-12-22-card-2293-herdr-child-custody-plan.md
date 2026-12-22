# CARD-2293 — Keep a launched Herdr child in custody until its exit is proved

**Scope.** Fix orphan handling and unconfirmed stops in the session runner. A surviving child must remain discoverable across two restarts. A different process at the same PID must survive untouched. Keep the existing session, active sidecar, workspace claim and seat until the recorded generation can be resolved. Activation affects the runner only.

**Status on 2026-12-22.** The Antiphon card has one revision, the Plan dispatch. The project-scoped task list including checks, filtered by `cardIdentifier == CARD-2293`, has only Plan `0e4832d3`. Debug `2d6d49a9` and Review `0b05e725` were unbound. The rejected tip `071a0b93eb71613b1210170ae0a821a1ff0305cb` is absent from the assigned master base `3a1e9a0d8c3865e0394073df569719f84321fe68`. Do not pick that patch.

**Diagnostic prerequisite.** Batch `7a7ec390` landed the separate lookup diagnostics through `56ed02394eef5e17dcf3257833a2886bb75a5e79`. Windows rc21 task `cd046dd0` at `d40e7ac19f98b238a42537e2fda3967c5cf26597` reports the named Grok rerun passed (group 72, 175/175). No failure trace establishes the cause of rc20. Keep the card's implementation hold until the owner accepts independent repair of the demonstrated custody defect or the diagnostics settle causation. Do not repeat the diagnostics work or claim an rc20 fix.

## Ground truth

Paths below use `H` for `src/Antiphon.SessionRunner.Herdr`, `R` for `src/Antiphon.SessionRunner` and `T` for `tests/Antiphon.Herdr.Tests`.

| Card assumption | Assigned master | Consequence |
|---|---|---|
| Startup and pending adoption have a common orphan decision | `H/HerdrRunnerBackend.cs:448–605` shares the bar, but repeats the Linux-only retention test on missing pane, missing foreground child and exception. Unavailable uses a Boolean probe. | Windows can retire on failure. The next startup scans active sidecars only. Preserve the blank-pane skip, retiring-workspace hold and positive `pane.get`, PID and `pane.read` checks. |
| An issued stop waits up to one second | `R/SessionRunnerRuntime.cs:2131–2156` ignores `expectedStart` on Windows and returns success on issuance. Only Linux waits. `Program.cs:249` awaits serial adoption under workspace census and pane leases. | Extending that wait to Windows would charge startup once per orphan. |
| Fixing the bar covers Stop | `H/HerdrSessionState.cs:161–307` serves the pump, verified GET and pending Stop. `R/SessionRunnerRuntime.RunnerSession.cs:1879–2005` handles Stop racing adoption and the running vanish sweep. `H/HerdrPaneChild.cs:1118–1235` duplicates the PID kill for foreign occupants (P8) and raises exit even on a failed pane RPC. | All can end custody independently. Slot release trusts `HasExited`. A failed bar must never stamp verification. |
| PID liveness proves ownership | `src/Antiphon.SessionRunner.Abstractions/ProcessLivenessProbe.cs:33–61` tolerates two minutes and treats access failures as alive. `H/HerdrPaneSidecar.cs` already stores nullable exact `ChildStartedAtUtc`, separate from launch time and accepted generation. | No schema change. PID presence, launch proximity and an exception supply no kill authority. |
| Uncertainty eventually clears | The default sweep is 5 seconds. `SessionReconciliationService.cs:455–492` raises an incident after 5 minutes by default. It performs no recovery. | Provide independent absence evidence and a safe operator action. |

## Decisions

**D-1. One Herdr decision, one handle per attempt.** Put the rule in internal `H/HerdrChildCustody.cs`. Inject platform, clock and the OS handle opener through the existing internal `H/HerdrClient.cs` construction seam alongside its process table. Carry the same dependency into pending state and pane children. Keep fake handles instance-local. Removing this seam would split identity, stop and confirmation between backend, session and pane child and prevent Linux from exercising the Windows path.

On Windows pin a fresh local `Process.SafeHandle` **before** reading creation time. Keep that same disposable process for the exact UTC tick comparison, existing tree stop and exit observation. No second PID lookup to signal or credit exit. The .NET 9 [handle cache](https://github.com/dotnet/runtime/blob/v9.0.0/src/libraries/System.Diagnostics.Process/src/System/Diagnostics/Process.cs#L1108-L1126), [Windows handle use](https://github.com/dotnet/runtime/blob/v9.0.0/src/libraries/System.Diagnostics.Process/src/System/Diagnostics/Process.Windows.cs#L696-L724) and [tree stop](https://github.com/dotnet/runtime/blob/v9.0.0/src/libraries/System.Diagnostics.Process/src/System/Diagnostics/Process.Win32.cs#L343-L370) support retaining tree semantics without a new native tree walker. Dispose on every path, including cancellation.

| Evidence for a launched sidecar with a recorded PID | Action |
|---|---|
| Exact match, alive (`Owned`) | Only a confirmed orphan or explicit Stop permits a stop. Reachability loss alone never does. A healthy bar permits adoption. |
| `StopIssued`, failed stop, wait expired or interrupted | Keep custody. Issuance proves no exit. Propagate caller cancellation. Do not replace the owner, publish exit, delete or write last-pane. |
| `ExitConfirmed` on the handle, or independently proved absence | Finish once for that generation. Preserve existing exit reasons and retirement versus plain deletion for the caller. |
| `IdentityMismatch` against exact recorded creation | Old child absent. Never kill, close over, adopt or credit the replacement. Resolve as gone, with no invented stop success, signal or exit code. |
| `Unreadable`, including legacy missing exact start with PID present | No destructive action. Never learn identity from the suspect PID alone or use the microsecond-normalized session token as a process time. |

Keep attached panes detach-only. Preserve the existing handling of launch-pending records, absent child IDs and healthy R1 adoption. A missing or foreign child forbids blind `pane.close`. Keep the verified close path for the owned pane. Treat an RPC fault as uncertainty and propagate cancellation before orphan handling. Confirmed restart and live-bar exits retire to last-pane. Confirmed pending Stop and P8 use `PaneLeftOpen` and plain deletion.

Linux retains boot ID plus start ticks, stop intents, the CARD-1621 upgrade and its existing two observations on the orphan path. A first negative followed by alive or uncertain retains the launched row. The OS can change between reads. Do not widen Linux signal attribution to Windows or change the generic pty-host probe.

**D-2. Reuse the sweep.** At startup register unresolved orphans as `Starting` with `Pending=HerdrUnreachable` and the active sidecar before HTTP admission. Resolve already-proved absence immediately. Defer orphan stops needing observation to the next sweep, including Linux R3/R5. This intentionally moves their final exit past startup. No new worker, detached task or per-child startup wait.

On retry evaluate the current pane under the existing workspace → pane order. Admit the current operation and issue a permitted stop while serialized. Release both leases before waiting. Spend at most **one second total** on exit waits per sweep, using one monotonic deadline from the first wait. Later rows can take a zero-time observation and stay held. Direct Stop uses the lesser of its remaining bound and one second. Coalesce an in-flight stop on that owner. On return reacquire in order and commit only if the registry still points to the same session, accepted generation, pane, child identity and expected pending/live state. For legacy null generations require the same session and captured binding. Discard a stale completion. Adoption, concurrent Stop and relaunch are supported writers during that gap. Serialize sidecar retirement with the winning transition before exposing exit to a new launch.

**D-3. Recover without a force-release timer.** Pending input stays deferred. For failed live verification retain the existing child and sidecar, suppress verification and writes to the unverified pane, and revisit it on the same sweep. Recover a matching, readable pane in place without duplicating the child or subscription. While held, the workspace ownership callbacks in `HerdrRunnerBackend` must retain that generation even if the generic probe returns false.

For unreadable Windows identities, take one lazy `IHerdrProcessTable.Snapshot()` (`H/HerdrPaneProcessCensus.cs`) per sweep for the captured candidates. Only a complete snapshot missing the recorded PID proves absence. Presence or a failed census leaves the hold. Log session, generation and reason on transition. Document restoring process-query access and retrying generation-bound Stop, or ending an independently identified child through its original console and letting the census confirm absence. Never kill a bare PID or remove the sidecar manually. The alert grants no release authority. This changes no human-input session or parking deadline.

## Slices

1. **S1 — red.** In `T/HerdrAdoptionSweepTests.cs` and `T/HerdrPaneChildKillTests.cs`, add deterministic fake-handle cases and only the injection plumbing needed to exercise today's decisions. Seed real dummy fixtures with their exact start, keep deliberate legacy records distinct and route synthetic PIDs only to fakes. Commit and push before CP-1. Require behavioral failures on the old decisions. A compile failure or real stop of an unowned process is unacceptable.
2. **S2 — green.** Implement D-1 through D-3 in `H/HerdrChildCustody.cs`, `H/HerdrClient.cs`, `H/HerdrRunnerBackend.cs`, `H/HerdrSessionState.cs` and `H/HerdrPaneChild.cs`. Move pending Stop coordination behind `H/IHerdrRunnerSessionState.cs`. If adoption wins the pane lease, continue through live Stop. Remove the Boolean kill forwarders in `H/IHerdrRunnerHost.cs`, `H/IHerdrRunnerSession.cs`, `R/SessionRunnerRuntime.HerdrHost.cs` and `R/SessionRunnerRuntime.RunnerSession.cs`. Supply the existing Linux intent store on the session port and wire it on pending creation. Exclude a held live child from the generic vanish verdict. In `R/SessionRunnerRuntime.cs` preserve `exit-unconfirmed` while held and distinguish already gone from killed for generation Stop. Update [Herdr operator guidance](../../herdr-sessions.md) and [runtime invariants](../../session-runtime-invariants.md). Commit and push before green.

Bounded caller check in `src/Antiphon.SessionRunner*` found three Herdr calls through `KillPidBestEffort` plus the private P8 copy. Delete those paths after migration and repeat the symbol search for remaining Herdr bypasses. The runtime helper still serves `StopOwnedProcess` and host adoption. Respect the [four ports](../../herdr-sessions.md#herdr-boundary-in-the-session-runner-slice-7), with no allowlist growth.

## Existing tests affected

R3/R5 should assert pending first, then the original proved exit after an explicit sweep. R6 and the foreign shell, Node and PaneLeftOpen fixtures must still prove actual owned-child exit. Keep the public test method names used by `HerdrPaneDisposalStopRegressionTests`. Preserve R1/R2/R4/R7–R9, R20/R21, the adoption-wins race, `Card1619LinuxStopIntentTests` and `HerdrAdoptionEmptyPaneIdTests` contracts. [CARD-1782](../../../tests/impacted-classes.json) maps the runner session partial to `temp-family-registry` (`C1677TempFamilyRegistryTests`). No migrations, public DTOs/routes, operation labels, remote script functions or statement budgets change. No guard or neighbouring class in Code.

## TestDesign handoff

Separate TestDesign is required for identity and lease races. Refine these proof obligations and the provisional counts before Code. The 12 new results below are allocated 4, 2, 4, 1 and 1 respectively.

- **V-1** Missing pane, omitted PID and bar fault survive a second restart. Failed Stop after registration retains seat, sidecar and deferred input. Release refuses. Later proof gives one exit or one adoption.
- **V-2** Fake Windows handle tracks identity through stop and observation. Cover reuse inside the tolerance, denied reads, legacy identity, failed and incomplete census, recovery by absence and restored access. No action on a replacement.
- **V-3** Pump and verified GET, P8 and failed pane RPC retain custody on failure. No foreign close, false stamp or premature file mutation.
- **V-4** Two slow children, one shared deadline. Gate observation and prove lease availability, cancellation cleanup and stale completion after adoption or generation replacement. No elapsed-time race assertions.
- **R-1** Linux negative → alive, attached detach and successful native stops retain their specified outcomes.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | EstimatedMinutesWindows |
|---|---|---|---|---|---|---|---:|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Herdr.Tests -> bin-c2293-portable/` | portable | `/*/Antiphon.SessionRunner.Tests/(HerdrAdoptionSweepTests*)\|(HerdrPaneChildKillTests*)/*` | V-1 V-2 V-3 V-4 R-1 | both classes, intended red then all pass, no skips | 40 | 2 | 3 |
| CP-2 | S2 | `tests/Antiphon.Herdr.Tests -> bin-c2293-native/` | windows | `/*/Antiphon.SessionRunner.Tests/HerdrAdoptionSweepTests/(R3_os_alive_orphan*)\|(R6_kill_on_pending*)` | V-1 R-1 | both owned dummy stops pass natively, no skips | 2 | 3 | 3 |

Run CP-1 on S1 and rerun that row on S2. Use the portable lane with injected Windows behavior. Select CP-2 separately on native Windows at the same S2 SHA, using the real handle adapter. The opt-in `herdr` suite is outside default rc. Both class prefixes and both method prefixes have unique matches at base. Preserve that in discovery and verify fresh TRX membership. CP-1 projects 22 + 6 existing and 12 new executions. Use `scripts/antiphon checkpoints run --plan <this-plan> --rows <CP-id> --expected-source-sha <committed-HEAD>` in head mode per lane with the limits below. Runner defaults revision 2 and the runner catalogue were read. No host pin.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards). One manual Herdr integration batch per row builds the test project through the runner and Herdr projects. Review `0b05e725` recorded 52 s for 26 adoption results on Linux at the parked SHA above, load unknown. That single sample covers a different roster. There is **no measured p95** for these selections. Budgets are provisional under CARD-1404.

- CP-1 Linux 120 s (80 build, 5 discovery, 10 setup, 20 body, 5 teardown). Windows allow 180 s (120/10/15/25/10), including CP-2's cold build ceiling. Ordinary red + green + native estimate 7 minutes excluding admission. One build per committed source and lane. No AppHost, DB, migrations, container, clone or live provider.
- New cases target ≤1 s each, 2 s watchdog, zero subprocesses. Seed isolated sidecars and use in-process fakes, barriers and `FakeTimeProvider`. Reconstruct a runtime only to witness restart. Reuse the fake endpoint within a scenario. Existing real-stop cases each start one owned shell or Node in setup, none in product or teardown. Nine direct starts across CP-1, two in CP-2, allow ~0.6 s/start on Windows. Keep the existing assembly limiter of one. Target ≤5 s per native case, preserve bounded fixture cleanup.
- Provisional Linux limits are `--row-timeout 4m --total-timeout 4m --hard-wall-timeout 9m`. Windows uses `--row-timeout 6m --total-timeout 6m --hard-wall-timeout 11m`. Add `--total-timeout-override-reason CARD-2293-single-row` for these short, isolated runs. Budget 5 minutes separately for admission. The wall cap bounds the default 45-minute slot wait. Report actual queue time separately.
- Under ignored `.antiphon/checkpoints/<run-id>/` retain report, TRX, membership, build and per-case timing. Use CARD-1514 phase spans for setup, fake RPCs, handle open/stop/wait, publication and cleanup, recording external call bounds and unmeasured remainder.
- TestDesign should refine from available timings. Collect the first five comparable green samples per lane from normal runs, recording SHA and load. Replace estimates with about twice measured p95 for bounds once representative. Report missing samples. Any selection, batch or run expected or observed over 30 minutes needs Debug with timing and run identity.

## Known issues

An inaccessible live legacy PID can hold a seat indefinitely until independent evidence arrives. Startup may show pending for another sweep interval. A Windows fake cannot prove native handle behavior. Uncoordinated replacement of task-owned files is [unsupported](../../project-context.md#threat-model-operator-decision-2026-11-29). Check paths once at admission. No per-write path checks, hashes or process launches.
