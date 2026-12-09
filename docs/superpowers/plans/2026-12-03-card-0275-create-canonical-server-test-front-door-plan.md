# CARD-0275 · Canonical server test command

## Closeout on current master

Recommend closing CARD-0275 as shipped. The Antiphon board still shows Backlog at revision 2. Fetched `origin/master` at `657a6d6f37ea5ca2d3fec99ec952a43fce31ec87` contains the command from `aecaf9944fc0dedcce9edc471eb887aeb53cd31a` and the repairs through `c6e18e5d712b162ff05bd968f9119fbc356926e0`.

| Original requirement | Verified on fetched master |
|---|---|
| Run the incompatible pair from one front door. | `scripts/antiphon test-server` builds and runs `Antiphon.Tests` before `Antiphon.Agents.Pty.Tests`. Each phase takes its own host build slot. Builds use native `bin/` and `obj/`, and the TUnit hosts use `dotnet run --project … --no-build`. Separate invocations of the pair still need caller coordination. [Command](../../../scripts/lib/Antiphon.Scripts/ServerTestsCommand.cs) · [Slot binding](../../../scripts/lib/Antiphon.Scripts/BuildSlotCommands.cs) |
| Document filters, headed settings and exact exit behavior. | The guide covers paired TUnit filters, the Claude headed opt-in, the separate Codex opt-in, process settings and first-nonzero exit precedence. The cleanup repairs stop the sequence when custody is uncertain. Both documented example classes are in their named assemblies, and `scripts/antiphon test-server --help` returned the documented usage with exit 0. [Usage](../../testing-and-build.md#run-both-server-test-projects) · [Contract class](../../../tests/Antiphon.Tests.Scripts/Scripts/ServerTestsCommandTests.cs) |
| Identify moved classes after the dependency split. | The split project is `tests/Antiphon.Server.Integrations.Tests`. Select the owning project when a moved class needs verification. The original front door's contract covers the two named assemblies. [Integrations project](../../../tests/Antiphon.Server.Integrations.Tests/Antiphon.Server.Integrations.Tests.csproj) |
| Guard against a successful exit with zero executed tests. | The ad hoc command forwards the TUnit host's exit and has no independent execution count. Whether the current native host can return 0 on no execution remains unverified. For checkpoint evidence, positive `Min` and a fresh TRX roster check enforce actual execution. [Checkpoint manifest](../../testing-and-build.md#checkpoint-manifest-card-0585) |

The closeout is documentation only, with no new implementation slice, checkpoint rows, affected tests or restart requirement. The existing `AGENTS.md` points to the runbook and is 24,013 bytes against the 24,576-byte invariant. The original checkpoint table records the landed work. On current source, the CP-3 prefix `LinuxOnlyWindowsExclusionPolicy*` selects both the exact method and `LinuxOnlyWindowsExclusionPolicy_uses_CLR_nested_and_generic_roster_identities`. With `C1686_LinuxOnlyCensus`, that accounts for its three intended cases. [Instruction-size guard](../../../tests/Antiphon.Tests.Invariants/AgentContextContractTests.cs) · [CP-3 source](../../../tests/Antiphon.Tests/Scripts/ReleaseGatePlatformTests.Census.cs)

Treat any confirmed false green as a separate integrity issue. If investigated, pin master and start with a compatible lightweight TUnit host. Compare native and wrapper exit status and executed counts for one exact matching case, a valid unmatched filter, and an all-skipped selection. Where project behavior requires a probe, build each affected assembly once through the host gate and keep the two original test hosts serial. Use fresh results, verify case identities and distinguish startup or fixture failures from zero execution. The probe is portable. The live runner defaults and catalogue support using the configured default with the card's Any platform and no host pin.

## Original implementation plan

S1 adds `scripts/antiphon test-server` for ad hoc runs of `Antiphon.Tests` followed by `Antiphon.Agents.Pty.Tests`. It uses a separate build-slot call for each build and each test host and returns the first nonzero result in project order.

## Ground truth

Checked on `origin/master` at `dd34bd6cae52f5743303df5565e0382a8fa16398`. The [investigation](../../investigations/2026-12-03-card-0275-create-canonical-server-test-front-door.md) is carried by `38c830d166245ccd5da36cbaa0b9f158288aac6c`.

| Card assumption | What master does |
|---|---|
| One command should choose and sequence the pair. | The test guide gives callers the order. Checkpoints supports `--serial` within a supplied manifest, and the host broker can grant multiple leases. Both test projects have their own width-one `ProcessSpawnLimit`. CARD-0050 recorded FakeClaude failures with concurrent hosts. [TUnit guidance](../../testing-and-build.md#preserved-gotcha-18) |
| Headed selection and process settings need to be explicit. | `HeadedClaudeGate` and `ClSession` read `ANTIPHON_HEADED_TESTS=1`. `HeadedCodexGate` and `CxSession` read a separate variable. The test assemblies own the `Headed` group and the process limiter attributes. |
| A child failure should reach the caller. | `BuildSlot.Run` returns a single driver's native exit. `BuildSlotCommandLine.AddMaxCpuCount` caps `dotnet build`. Implicit builds in `dotnet run` do not receive the cap. `RowRunner` can report green after a nonzero test-host exit with a passing TRX. |

## Decisions

- **D-0 (closeout).** Close against the shipped command. A replacement verb or preset would duplicate its documented role. Evidence-bearing runs can use the existing checkpoint count and roster contract. Adding the split Integrations assembly or adding count checks to the ad hoc path each needs a distinct requirement.
- **D-1.** Register `test-server [--server-filter <tree> --pty-filter <tree>] [--headed]` and `test-server --help` through the existing cross-platform CLI. Use both filters for focused runs or omit both for the unfiltered pair. Reject a missing partner, a blank value, an unknown flag or a duplicate before acquiring a slot. Forward each filter as one argv token after `-- --treenode-filter` and let TUnit interpret it. A shared filter can miss one assembly and a lone project filter can accidentally run the full other suite.
- **D-2.** Resolve the checkout with `SourceCheckout`. For each project, call the existing slot runner with `dotnet build <project>` and, on success, `dotnet run --project <project> --no-build` with its filter if supplied. Use the native default outputs and matched properties. Wait for a phase and its lease cleanup before the next phase. The capped build and separately leased host avoid the uncapped implicit build and the lease held across multiple builds. A checkpoint manifest would add evidence machinery and use the row aggregate in place of native child status.
- **D-3.** Serialize within one invocation. Callers must keep separate `test-server`, checkpoint and direct invocations of the pair from overlapping on the same host. A lease is capacity admission and the test limiters operate within their own assemblies. A cross-invocation lock would cover only cooperating callers and would add another ownership and cancellation boundary.
- **D-4.** Clear inherited `ANTIPHON_HEADED_TESTS` and `ANTIPHON_CODEX_HEADED_TESTS` in test-host children by default. `--headed` sets only `ANTIPHON_HEADED_TESTS=1` for both test hosts. Codex headed runs use their existing separate opt-in path. Child-only overrides prevent an inherited opt-in from starting live CLI tests. Preserve test-owned eligibility, `[NotInParallel("Headed")]`, width-one `[ParallelLimiter<ProcessSpawnLimit>]` and ordinary process settings such as `TUNIT_MAX_PARALLEL_TESTS`. An assembly-wide parallelism override cannot coordinate two processes.
- **D-5.** Return 0 when both projects succeed, or the first nonzero build, host or slot-wrapper exit. If a build fails, skip that project's host and attempt the other project under its own leases. If both hosts fail, return the server host's code and report both project/phase codes. A slot timeout surfaces as 4 for that phase with no retry. Explicit cancellation takes precedence, returns 130, and starts no further phase after child and lease cleanup. `--help` returns 0 and usage errors return 2. Last-exit and Boolean aggregation would lose the earlier failure or its native code. Keep stdout and stderr attached directly and print each failed project's phase and code without dumping environment.

## Slices

**S1 · Command and usage.** Add `scripts/lib/Antiphon.Scripts/ServerTestsCommand.cs` for argument validation and the ordered sequence using the existing `BuildSlotRunner` delegate. Bind the production runner, checkout root and existing SIGINT/SIGTERM cancellation pattern in `scripts/lib/Antiphon.Scripts/BuildSlotCommands.cs` and register the verb and help in `scripts/lib/Antiphon.Scripts/Program.cs`. Document paired filters, headed eligibility, caller scheduling, per-phase diagnostics, and shell exit behavior in `docs/testing-and-build.md`. For PowerShell, use the generated launcher when passing a filter with a pipe, following the existing bootstrap guidance. Add `tests/Antiphon.Tests.Scripts/Scripts/ServerTestsCommandTests.cs` with the staged CLI witness and link the command sequence into `tests/Antiphon.Tests.Scripts/Antiphon.Tests.Scripts.csproj` for the in-process cases.

**Existing tests affected.** None requiring an existing-test row under the standing narrow-test policy. The S1 test addition matches the fixture-cleanup entry in the [CARD-1782 impacted-classes table](../../testing-and-build.md#impacted-classes-card-1782). That guard belongs to broader verification. S1 changes no migration, public HTTP DTO or route, operation label, remote script function, or statement budget.

**Separate card candidates.** Each is outside the S1 checkpoint roster and needs its own commission.

| Candidate | Direct class and master RED witness |
|---|---|
| Resolve project identity before checking exclusivity in `tools/Antiphon.Checkpoints/Execution/RunScheduler.cs`. The raw path check misses aliases such as `tests/./Antiphon.Agents.Pty.Tests`. | `tests/Antiphon.Tests/Checkpoints/RunSchedulerTests.cs`. At width two, use a gated fake driver with a held normal row and a PTY row named by the dotted path. Assert the PTY row waits for the first row and any build to finish. Master classifies the dotted path as ordinary and admits the overlap. |
| Record the native exit before declaring a row green in `tools/Antiphon.Checkpoints/Execution/RowRunner.cs`. Preserve TRX counts and existing failed-test, roster and evidence verdicts. | `tests/Antiphon.Tests/Checkpoints/RowRunnerTests.cs`. A fake driver writes a passing TRX meeting `Min` and exits 23. Assert a non-green verdict with the native code in its diagnostic. Master reports green. |

**Risks and exclusions.** A concurrent invocation can still reproduce FakeClaude contention. A default call can be long because it selects both suites, so examples for ad hoc targeted work give both filters. Cancellation, explicit build success and literal argv protect against stale output, orphaned work and shell masking. Scope excludes checkpoint scheduler or verdict changes, global locking, suite and limiter changes, nightly/RC wiring, and running either real suite or a live headed canary for S1 verification.

## Verification design

- **R-1 (RED).** Add `ServerTestsCommandTests.Test_server_help_is_available` first. Launch the already staged `antiphon-scripts/Antiphon.Scripts.dll` with literal `test-server --help`, with `ANTIPHON_CLI_CHECK` removed from that child, and require exit 0 and command-specific usage. It compiles before S1 and fails on current master because `Program.Main` returns 2 for the unknown verb. Use one isolated checkpoint build and `/*/*/ServerTestsCommandTests/Test_server_help_is_available`, minimum one. Commit and push this test-only red revision before running it. Capture one executed assertion failure and the checked SHA. The staged CLI launches no tests or broker requests for help. Apply the scripts assembly's `ParallelLimiter<ProcessSpawnLimit>` to the test class for this CLI child.
- **V-1 (GREEN).** In the same class, keep R-1 and use a recording `BuildSlotRunner` for the other nine cases. Two cases assert build/run order, successful build before each `--no-build`, literal per-project filters and explicit default/opt-in child environment. Four unfiltered test-host exit pairs `(0,0)`, `(17,0)`, `(0,23)`, `(17,23)` assert the aggregate, failed-phase diagnostics and omission of filter arguments. One build failure case asserts the own host is skipped and the other project still runs. One cancellation case asserts 130 and no later slot calls. One invalid-arguments case asserts exit 2 and zero slot calls. Assert filter and launcher intent without pinning cosmetic command text or using sleeps.

### Second repair

- **R-2.** A loopback broker records a lease and drops the reply. The staged CLI must exit 1 before starting a driver or reusing the lease. A separate case cancels during a lost reply and checks the same exit.
- **R-3.** On Linux, each staged CLI driver has a private parent distinct from its lease holder. The failed-root and cancellation cases verify exit of a live helper in another session before PTY admission or exit 130.
- **R-4.** A renewable legacy grant with a blank lease ID returns without stopping renewal or sending a DELETE. The test controls the renewal thread's exit.
- **V-2.** Run CP-1 on the repair and verify the R-2 to R-4 witnesses alongside V-1. Run CP-2 for the shared wrapper's legacy contract. Windows rc owes native job startup, failed-root helper cleanup and live cancellation. Each platform skips the other platform's exact native case.

### Final gate repair

The R-3 supervisor assertions now run on Linux in `A_failed_host_leaves_no_live_helper_when_the_pty_phase_starts`. The staged test runs on both platforms. On Linux, CP-1 skips the native Windows cancellation case registered in `WindowsUnitSkipRoster`, and CP-2 skips the two registered Windows PowerShell 5.1 cases. Validate both receipts at the committed repair SHA. CP-3 checks census and marker agreement. CP-4 checks the sealed execution policy and its profile rules. CP-5 checks the compiled native-policy guard and its exclusion digest. The Windows rc still owes real job startup, failed-root cleanup and live cancellation.

### Checkpoints

The original S1 selection was CP-1 with ten intended cases. The repair adds direct checks to CP-1 and names CP-2 for legacy wrapper coverage. Red witnesses R-2 to R-4 share an isolated build and select only their exact methods. Run the closed green rows through the checkpoint tool on the committed repair SHA and inspect fresh TRX identities, counts and platform skips. Leave the native Windows qualification to rc.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests.Scripts -> bin-c0275-s1-r2/` | server-test-command | `/*/*/ServerTestsCommandTests/*` | R-1, V-1, R-2 to R-4, V-2 | Linux: 15 pass, 0 fail, 1 Windows skip. Windows: 16 pass, 0 fail. | 15 | 5 | true |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c0275-slot-r2/` | legacy-build-slot | `/*/*/BuildSlotScriptTests/*` | V-2 | 22 pass, 0 fail, 2 native platform skips | 22 | 8 | true |
| CP-3 | S1 | CP-2 | linux-only-census | `/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(LinuxOnlyWindowsExclusionPolicy*)` | Linux-only census | 3 pass, 0 fail | 3 | 1 | true |
| CP-4 | S1 | CP-2 | execution-policy | `/*/*/(NightlyPolicyTests*)\|(ReleaseGatePolicyTests*)/*` | Execution policy and rc coverage | 10 pass, 0 fail | 10 | 1 | true |
| CP-5 | S1 | CP-2 | compiled-native-policy | `/*/*/NativeLinuxPolicyWitnessTests/*` | Compiled native policy witness | 3 pass, 0 fail | 3 | 1 | true |
| CP-6 | S1 | CP-2 | platform-roster-closure | `/*/*/WindowsUnitPlatformAdmissionInvariantTests/C1210_Roster_closure_matches_source_gates` | Native Linux roster closure | 1 pass, 0 fail | 1 | 1 | true |
| CP-7 | S1 | CP-2 | live-lane-policy | `/*/*/(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | Protected live-lane inputs and nightly fixtures | 37 pass, 0 fail | 37 | 2 | true |
| CP-8 | S1 | `tests/Antiphon.Tests.Invariants -> bin-c0275-fixture-guard/` | fixture-cleanup | `/*/*/TestFixtureCleanupGuardTests/*` | Fixture ownership and cleanup | 1 pass, 0 fail | 1 | 2 | true |
| CP-9 | S1 | CP-2 | test-lane-category | `/*/*/TestLaneCategoryGuardTests/*` | Unit and Integration category census | 1 pass, 0 fail | 1 | 1 | true |

## Performance budget

The closeout required no tests, fixtures or checkpoint builds. Its CLI help check supplies no test p95 or timeout. For a separate investigation, share the native build and record slot admission, build, host startup, test body and teardown separately. Retain fresh TRX or host counts with the exact selection, SHA, platform and host load. Keep initial estimates provisional under CARD-1404 and base any proposed execution deadline on about 2× comparable measured p95. Send a selection expected or observed to exceed 30 minutes to Debug with its timing evidence.

Second repair selections share staged CLI outputs within each row, use a loopback
broker for real phases and keep per-case process isolation. CP-2 builds the
integration assembly and selects the wrapper class. Its eight-minute estimate
is provisional under CARD-1404. Record the checkpoint build and run phase logs
and TRX separately from slot admission.

CP-3 through CP-5 share CP-2's build and add three provisionally estimated minutes for separate test hosts. They read the repository or use scratch fixtures without a database or server startup. Record their host and slot times separately in the same report.

CP-6 through CP-9 cover the declared impact rows for the roster, the live-lane policy pin and the test source edits. CP-8 builds only the server-free invariant project. The other rows reuse CP-2's build. Allow six provisional minutes for this group under CARD-1404, excluding slot admission.

The Scripts Unit row builds the staged Scripts CLI, its existing `Antiphon.Nightly` dependency and the existing Scripts test graph. The only real child per execution of the class is the help witness. The staged build is shared once per row, help gets a private process environment and scratch directory, and recording fakes are fresh per case. The tested pair is represented by fakes. Container, readiness, DB, migrations, clone/restore and web-host phases are inapplicable.

Use a provisional five-minute wall estimate per row (RED and CP-1, ten minutes combined excluding admission and CLI bootstrap). The [Scripts split plan](2026-11-30-sealed-build-reuse-and-test-split.md) projected 45–70 seconds for an incremental test-edit build. This row includes an isolated build, with a working estimate of up to four minutes for build/staging and under one minute for TUnit startup, body and teardown. Expect in-process cases under 100 ms each and the help child in seconds. Comparable measured p95 is unavailable at Plan. Keep the tool's finite defaults, 45 minutes per slot admission, 15 minutes per build/row execution and the derived 30-minute run allowance. These are inherited provisional ceilings under CARD-0275/CARD-1404. S1 adds no per-test timeout or ad hoc execution watchdog. Existing build-slot cancellation and admission bounds cover child ownership and slot waits.

For the two commissioned runs, retain phase durations, separate slot wait and build time, process start/exit/output drain for the one CLI witness, per-case TRX timings and remainder in the ignored checkpoint evidence. Record commit SHA, platform, host/load, group and exact roster. Carry each sample forward as provisional. Use the next comparable qualification or checkpoint observations, up to five additional naturally scheduled receipts, to refine the estimate and set admission and execution limits near 2× their separately measured p95 once comparable history exists. CARD-1404 tracks measured-cost adoption. Any selection expected or observed to exceed 30 minutes goes to Debug with its timings. [Performance standards](../../testing-and-build.md#performance-standards)
