# CARD-2271 — Evidence for selected rc Impact builds

**Keep selected mode disabled.** Leave `ANTIPHON_RC_BUILD_MODE` unset or `clean`. Empty still means clean, and unknown values still refuse. Landing these two fixes gives no permission to enable the optimization. Native Windows acceptance W-1 remains outstanding.

Plan base `588338e69ed75a0095692a49519ca9f8d768dda3` includes the [investigation](../../investigations/2026-12-23-card-2271-rc-selected-build-mode-four-evidence-integrity-gaps-to-close-before-it-is-ever-enabled.md) on `93e2e745aed1ba5e036fe4f31998ed21f9182329`. Antiphon card `3600d3e8-da64-486c-97c5-d76f069084a3`. TestDesign follows separately. It should put the single checkpoint table below at the end of its verification design and refine the costs.

## Ground truth

The counts below belong to the investigation pin. At `ba296189a7474b67865caabbe439722dfc591226`, master added `server-dataretention`, bringing rc to 55 required suites including 53 native hosts. The four filter targets and the two dispatch branches are unchanged. Derive the roster from the candidate policy for both fixtures and W-1. Never freeze the historical counts in an assertion.

| Card assumption | What the checkout does | Consequence |
|---|---|---|
| Every required native suite reaches root validation | The [rc policy](../../../tests/test-execution-policy.json) requires 51 `native-dotnet` suites, manual `e2e`, `client` and `scripts`. [SuiteIsNative](../../../scripts/lib/Antiphon.Nightly/NightlyTestsPlan.cs#L568) needs both project and assembly or one of six legacy IDs. The project census checks no assembly. [Plan](../../../scripts/lib/Antiphon.Nightly/RcPrerequisiteBuild.cs#L56) admits a solution fallback for an unclassified suite. | Removing one assembly at a time admitted 46 of 52 host suites, including E2E. Missing `server-git.assembly` hid even a disabled Debug mapping. |
| A passing chunk proves native execution | [Prepare](../../../scripts/lib/Antiphon.Nightly/NightlySuiteRunner.cs#L245) skips native discovery and the planned manifest if classification fails. [Chunk dispatch](../../../scripts/lib/Antiphon.Nightly/NightlyChunkRunner.cs#L471) has special branches only for client and scripts. Everything else can reach the label-based EXE lookup at line 558. Native TRX checks depend on `IsNative`. | The simulated fresh log and zero exit yielded a passing `server-git` chunk without discovery or TRX. [CARD-2607](../../../scripts/lib/Antiphon.Nightly/RcImpactCredit.cs#L270) independently blocks release credit when evidence is missing. Keep that gate intact. |
| Binding the outer DLL covers both audits | [C1050](../../../tests/Antiphon.Tests/Scripts/C1008PlatformContractTests.cs#L120) launches two children through one helper. [C1210](../../../tests/Antiphon.Tests/Scripts/WindowsUnitPlatformAdmissionTests.cs#L352) launches one. Both select the adjacent `Antiphon.Tests.exe` and record the parent DLL hash and MVID. The [stamp](../../../tools/Antiphon.Checkpoints/Evidence/SourceRunGuard.cs#L157) lists DLL paths, lengths and write times. | A stale EXE can precede admission because sync preserves `bin/`. The child's command must identify the same DLL as the evidence. |
| Two further findings require repeated proofs | No supported concurrent writer was found for post-admission output substitution or late hidden source edits. | See Known issues. |

## Decisions

**D-1. Admit roots by dispatch path.** In `RcPrerequisiteBuild.Plan`, keep the manual/non-required exclusion first. Include a suite in `roots` if the existing predicate succeeds **or** if `rcImpact` is true and its ID is neither `client` nor `scripts` (ordinal, ignore case, as in dispatch). This uses the effective preparation set even when carry or class selection eliminates every execution chunk.

Every host candidate now reaches the existing canonical `tests/<assembly>/<assembly>.csproj` check. A blank or missing field, path-like assembly or mismatched pair raises `NightlyRefusal("unresolved-suite-host:" + id)`. Keep the enabled Debug Any CPU mapping, project and host checks. A malformed sole candidate cannot take the empty-root fallback. Stop before writing the filter or launching either .NET build.

This one change closes both the filter and full-solution paths within selected Impact. Preserve legitimate filter-unavailable and preparation fallbacks after validation, client/lint and script census behavior, non-Impact fallback and clean mode. [NightlyTests.Run](../../../scripts/lib/Antiphon.Nightly/NightlyTests.cs#L492) already turns a planning refusal into a failed build phase. Extending the legacy list would miss future suites. Testing only `native-dotnet` misses E2E. Changing the shared classifier would affect ordinary nightly discovery and scheduling. Adding a second check in dispatch would be too late.

**D-2. Launch the current test assembly directly.** In both audit implementations take the absolute DLL path from the declaring test type's `Assembly.Location`. Require a usable DLL at launch admission. Remove both adjacent EXE lookups and their existence requirements. Use a shell-free `ProcessStartInfo` for `dotnet`, prefix its `ArgumentList` with two separate values, `exec` and that exact path, then append the unchanged TUnit arguments. No reconstructed bin path, quoted command string, EXE fallback or rebuild. A missing DLL, failed start or missing/invalid child result fails the audit.

Record `executable = psi.FileName` and `argv = psi.ArgumentList.ToArray()` in `child.json` from the object passed to `Process.Start`. Use the same assembly path for `assemblyPath` and SHA-256 and that module's MVID. Keep each audit's existing source/stamp handling, worker/repeat/nonce stripping, dead runner, working directory, cancellation, drain, cleanup, logs, raw TRX digest, counters and exact reason checks.

Update C1210's `LaunchSpec`, `PrepareChildLaunch`, `ValidateLaunch` and negative vector together from apphost presence to DLL presence. Preserve the separate source verification vector. The stamp cannot establish EXE identity. Explicit DLL selection avoids a new apphost proof, child handshake or launcher abstraction.

**D-3. Keep activation separate.** No policy, environment default, launcher switch, cache, receipt schema or release-credit change. No AppHost restart, session-runner restart or rollout. The next owned [qualification supervisor](../../../scripts/lib/Antiphon.Nightly/QualificationSupervisor.cs#L515) stages its CLI and binds its mode at launch.

## Slices

Commit and push the compiling witnesses for both slices first. Obtain red evidence on that commit before fixing the corresponding path. Keep separate fix commits and collect green on their common tip. All test paths below are under `tests/Antiphon.Tests/Scripts/`.

1. **S1 — selected preparation.** Add one non-parameterized test `NightlyPrerequisiteTests.Selected_build_refuses_incomplete_native_metadata` in `NightlyPrerequisiteTests.cs`. Reuse `CheckImpactBuild`'s `NightlyTestsWorld`, retained selection attempt, scratch policy and recording launcher. Remove only `server-git.assembly`, leaving project, label and process group intact. Recompute the fixture's policy hash with `ExecutionPolicy.HashOf`. Select `server-git` alongside a healthy root, with an old host and its Debug mapping disabled. The current planner admits a solution build. Require `unresolved-suite-host:server-git` in the reasons, nonzero exit, `testsPassed=false`, `coverageComplete=false`, no .NET build, filter, discovery, dispatch schedule or test launch. Prior npm preparation may run. A policy hash, census or selection refusal cannot satisfy the test.

   In the same test use small direct `Plan` cases for an enabled mapping with a missing assembly as the only root, whitespace, missing project, and required manual E2E. Exercise a valid nonlegacy root and the manual non-required exclusion as controls. Use the existing positive fallback, disabled mapping, default/invalid mode and stale outer apphost tests unchanged. Fix only [RcPrerequisiteBuild.cs](../../../scripts/lib/Antiphon.Nightly/RcPrerequisiteBuild.cs) per D-1. Clarify the refusal and disabled status in [release-gates.md](../../release-gates.md#opt-in-rc-impact-build-scope).
2. **S2 — Windows audits.** In `C1008PlatformContractTests.cs` and `WindowsUnitPlatformAdmissionTests.cs`, first assert the actual launch target at the existing process boundary, independently of the value chosen by the launcher. Require the dotnet host and `exec` of the declaring module's exact location as one path argument. All three Windows methods must fail against the current EXE choice before starting that child. A missing fixture, compile failure or Linux skip proves nothing. Apply D-2 and correct the obsolete C1050 apphost requirement in [testing-and-build.md](../../testing-and-build.md#L27). Keep the existing portable C1210 negative audit as a regression row for the changed launch vector.

For each green Windows method retain the emitted `child.json`, copied build stamp, stdout, stderr and `raw.trx` from the fresh GUID directory printed by the audit (`.antiphon/c1050-audit/` by default or `.antiphon/c1210-audit/`). Require the recorded host and argv to agree with the actual launch, including the filter and results root. Match the DLL path to the stamped output, SHA-256 and MVID to that assembly, and raw TRX digest to the child result. C1050's [stamp helper](../../../tests/Antiphon.Tests/Scripts/OuterRowBuildStamp.cs) can return a present but mismatched record. Require verified build provenance for checkpoint credit. A reported DLL next to an EXE launch remains red.

**Existing tests affected.** The [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) on the four proposed C# paths selected `nightly-live-lane` (LiveLaneRunnerTests, NightlyCoreGoldenTests), `test-fixture-cleanup` (TestFixtureCleanupGuardTests) and `test-lane-category` (TestLaneCategoryGuardTests). No migration, public DTO/route, operation label, remote script function or statement budget changes. Broader derived readers and invariant classes stay with rc. Keep `NightlyTestsPlanTests`' ordinary EXE preference, `OuterRowBuildStampTests`, `WindowsUnitPlatformAdmissionInvariantTests`, skip rosters and policy pins unchanged.

## Known issues

[CARD-2590 sole ownership](../../project-context.md#threat-model-operator-decision-2026-11-29) excludes both outside writes. A replacement DLL, deps or runtimeconfig file after admission could invalidate the host evidence. A hidden tracked edit after the last source observation could escape a final chunk or discovery-only summary. Repeated hashing, Git probes after cleanup or before publication and extra process starts would add unnecessary complexity. Neither race belongs to implementation, verification or mutation scope.

## Native Windows acceptance before any enablement

| Gate | Lane and timing | Required retained comparison |
|---|---|---|
| W-1 | Native Windows desktop, separately commissioned after the fixes. Pending even if CP-3 through CP-5 pass. | Two serialized, supervised **Impact** attempts, clean and selected, on exactly the same fixed candidate SHA. Preserve identical baseline, policy, effective suites, selection, seed and carry inputs. Use distinct owned run IDs/logs and the existing native lock and build admission. Only the comparison attempt may request selected in its process environment. |

Follow the [Impact owner](../../release-gates.md#impact-qualification-and-human-publication-card-2607) and [build scope](../../release-gates.md#opt-in-rc-impact-build-scope).

1. Retain launch records, detached mode handoff through the tests hop, actual argv and selected `rc-build-prerequisite.json` showing an effective filtered build. Exercise long and spaced paths through `rc-preparation.slnf`, the solution and projects.
2. Compare evaluated MSBuild closure for all preparation roots, staged helpers, launched hosts, DLLs and runtime companions, discovery UIDs, planned manifests and ordered `dispatch-schedule.json` entries. Reconcile executed and carried work separately.
3. Retain raw results, timing, summaries, delivered report and complete zero-exit execution evidence. A fallback, mismatched pin or inputs, missing evidence or unexplained difference leaves W-1 open. This is a qualification gate outside ordinary Code checkpoints. No activation, promotion or publication is authorized.

## Performance budget

Apply the [performance standards](../../testing-and-build.md#performance-standards). These are scripts Integration (CP-1) and Unit (CP-2 through CP-5) in `tests/Antiphon.Tests`, which references Nightly and Checkpoints directly and stages the Scripts CLI. Nightly feeds Scripts and supervised qualification. No dependency or category changes. Downstream qualification belongs to W-1 and normal rc.

| Basis | Measurement and provisional allowance |
|---|---|
| Portable | [CARD-2605 cohort](2026-12-21-card-2605-two-parent-merge-publication-plan.md#measurements-and-bounds), Dec 18–21, Debian 12, 24 CPUs, load 2.61–56.01, analyzers off. Build n=301 median/p95 472/775 s, 6–12-result driver n=91 81/148 s, paired 548/877 s (`5c6aae3a5840d11c6b3de877b9db83ac82b5050b`). Build/row admission p95 60/120 s. Retained run `20261217-162857-5b2b` CP-24, `960eeae484bc43ba16b2430844c986d5bc519bca`, load 21.02, reports 2.97 s over the seven prerequisite tests inside a green 220-result row. Overall report red. Timing only. |
| Windows | [Build sample](../../investigations/2026-11-30-dev-loop-speed.md#L44) at `14f6931eb47b828e6b8f81d5f9af2283c12ef1bd`, 4 nodes, load unknown, 11 s restore, 491 s cold, 190 s analyzer-off test edit. [CARD-2593](2026-12-18-card-2593-land-git-reads-plan.md#performance-budget) observed 1,468 s cold on 8 CPUs at 73% busy. [CARD-2082](2026-11-26-card-2082-class-timing.md#L270) at `2fd61b643ea4231fa732cd4969b5284d43b33f39`, load unknown, Windows C1050 class total/longest 33.22/23.73 s, C1210 72.08/24.45 s. Partial second run at `0cfc4ac1ffb41f5af159a0c1db423fe119950267` saw C1210 82.16/28.54 s. These are historical class samples, with no comparable Windows p95. |

* Budget one native-output build per SHA per lane, 8 min portable and 9 min Windows typical. Allow 2 min per driver including 45 s host/discovery, 10 s fixture and file setup, 10 s total prerequisite bodies (new case about 1 s), or 30 s for each individual audit including child, 10 s teardown and remaining time for reporting. No container, service readiness, web host, migrations or DB clone. Use isolated scratch worlds and GUID evidence directories. One assembly host per filter, existing width-one `ProcessSpawnLimit` for spawning cases.
* The new metadata case and portable vectors have zero setup/body/cleanup children. Existing hidden-index coverage needs real Git for flag semantics, up to 3 template starts once, 3 setup calls, 6 toggle/status calls and 15 product Git calls, no cleanup child. Allow up to three processes per Windows Git invocation and roughly 0.6 s per start on slow Windows. Each Windows audit needs one real dotnet child for the same-build TRX, no shell or rebuild, zero extra setup or teardown starts on the normal in-process source path. Count launcher, build and host starts separately and record any Git fallback. No new product deadline, sleeps or time-dependent verdicts. Keep existing fixture clocks and cancellation.
* Per pass allow 12 min portable and 15 min Windows, 27 min total across two independent runs, 54 min for red and green before admission. Charge a separate slot wait per lease (45 min existing bound). Target about twice measured p95, 26 min for build and 5 min for test execution. Use the shared build/row override of 26 min and record driver time separately. Treat the Windows allowance, inherited 5 min child and 600 s class guards and shared timeout headroom as provisional under CARD-2271/CARD-1404. No timeout increase. Collect exact per-lane red, green and next three comparable routine samples before recalibrating. Route any expected or observed selection, batch or run over 30 min, including W-1, to Debug with timing evidence.
* Retain ignored `.antiphon/checkpoints/<run-id>/` reports, build and driver logs, fresh TRX, phase timings and audit directories. Join SHA, host, OS/load, group, category, roster, per-test durations, admission, build, startup/discovery, setup, body, teardown and filesystem/process spans. Keep nested time separate from wall, unobserved phases unknown and remainder visible.
* W-1 needs its own selection budget before scheduling. The [earlier Windows run](2026-12-03-card-0000-rc-invariant-incremental-build-plan.md#performance-budget) at `0e239f211bb6e0cd616dd42119f7d1f680ab3597` took 647 s just to first host (97 s client, 495 s build, 55 s to host). Charge setup once per attempt plus the actual planned groups. No full-run p95 or assumed savings.

## Verification design

**Status at TestDesign.** Inspected Plan tip `5f0bd261a3e57c9220c9873283199407c0ac17ed`. All five ordinary rows await Code. CP-3 through CP-5 require native Windows. [W-1](#native-windows-acceptance-before-any-enablement) remains a separate pending same-pin comparison even after five greens. **Keep selected mode disabled.** Use the fixture's private variable map for selected cases.

### Inspection

| Bodies read | Boundary and coverage |
|---|---|
| [NightlyPrerequisiteTests](../../../tests/Antiphon.Tests/Scripts/NightlyPrerequisiteTests.cs), including all seven tests and `CheckImpactBuild`, [NpmWorld and SelectionFixture](../../../tests/Antiphon.Tests/Scripts/Nightly/NightlyTestsRunTests.cs#L631), [NightlyTestsWorld](../../../tests/Antiphon.Tests/Scripts/Nightly/NightlyTestsWorld.cs), `NightlyFixture.NewOwnedClone`, `FakeGit`, `RecordingLauncher.Run` | V-1, R-1. Read and hash a scratch policy, pass the project census and retained Impact attempt, then observe the real planning decision, launch history and summary. |
| [NightlyTests.Run](../../../scripts/lib/Antiphon.Nightly/NightlyTests.cs#L492), `NightlyPolicy.TestProjectUniverse`, `SuiteIsNative`, [Plan and BindHosts](../../../scripts/lib/Antiphon.Nightly/RcPrerequisiteBuild.cs#L56), `NightlySuiteRunner.Prepare`, `RcImpactSelection.SelectChunks`, `NightlyChunkRunner.RunChunk` | V-1, R-1. Classification can miss a host before the solution mapping check. Preparation precedes chunk pruning. The two special dispatch branches explain the candidate set. |
| [Both C1050 callers, RunWindowsAuditAsync and Audit](../../../tests/Antiphon.Tests/Scripts/C1008PlatformContractTests.cs), `RemoteScriptContractTests.C849_Deploy_ordering_contract_is_pinned`, `C1008WrapperFixture.Run` | V-2, V-3, R-3, R-4. One launch implementation, two distinct filters and result multisets. |
| [C1210 Windows method, Audit, negative document, launch and stamp vectors](../../../tests/Antiphon.Tests/Scripts/WindowsUnitPlatformAdmissionTests.cs), [WindowsUnitSkipRoster](../../../tests/Antiphon.Tests/Scripts/WindowsUnitSkipRoster.cs), `DirectoryLink.TryCreate` | V-4, R-2, R-5. Separate missing-DLL and unverifiable-source cases. Two file-link results depend on Windows privileges. |
| [OuterRowBuildStamp](../../../tests/Antiphon.Tests/Scripts/OuterRowBuildStamp.cs), `OuterRowBuildStampTests`, [CheckpointBuildBinding.Check / BuiltAssemblies](../../../tools/Antiphon.Checkpoints/Evidence/SourceRunGuard.cs#L109), `SourceSnapshot.CaptureHead`, `SourceGitReads.ReadHeadTwice` | R-3 through R-5. A present stamp alone cannot establish provenance. It inventories DLLs by relative path, length and UTC write ticks. Preserve the original verification rules. |

### Delivery inventory

Zero new or changed asynchronous deliveries. No queue, session input, outbox, persistent retry or recovery path changes. The parent starts and joins a local child. Evidence is the fresh result set in the launch's own GUID directory. V-1 substitutes recording launches, tool probes and source responses for external work. R-2 uses constructed documents and local stamp files. V-2 through V-4 require real children. No delivery controls apply.

### Proves it works now

| ID | Layer and exact witness in `Antiphon.Tests.Scripts` | Expected observation |
|---|---|---|
| V-1 | Integration, CP-1, `NightlyPrerequisiteTests.Selected_build_refuses_incomplete_native_metadata` | Fail selected Impact at BUILD for `unresolved-suite-host:server-git` before either .NET target. The same method checks the direct planner cases below. |
| V-2 | Windows Unit, CP-3, `C1008PlatformContractTests.C1050_Windows_remote_outcomes_are_exact` | Launch the current DLL with RemoteFilter. Child total 15, 14 native skips and one portable pass. |
| V-3 | Windows Unit, CP-4, `C1008PlatformContractTests.C1050_Windows_rolling_outcomes_are_exact` | Same binding with RollingFilter. Child total 8, four native skips and four portable passes. |
| V-4 | Windows Unit, CP-5, `WindowsUnitPlatformAdmissionTests.C1210_Windows_linux_only_outcomes_are_exact` | Same binding with ChildFilter. Child total 107, 70 native skips, 4 portable plus 31 storage passes and two conditional results. For k conditional passes require 35+k executed and passed, 72−k skipped. |

**V-1 through the caller.** Run this case first. Use one `NpmWorld` and the existing `CheckImpactBuild` option and probe wiring. Retain the digest-bound `release-uncapped` class for `antiphon` alone. Select `antiphon`, `server-git` and `client` for preparation. Keep the stub projects. Remove only the Git assembly field in the scratch JSON, set `policyHash` with `ExecutionPolicy.HashOf` and retain the label, project and process group. In the scratch solution drop just that project's enabled Debug Build.0 line, checking one match. Leave the old nonempty DLL and companions there. Supply the matching SHA and clean status/index answers. Let npm succeed. Have the recorder return a controlled nonzero result if a .NET build leaks through, so no real build or invented successful dispatch is needed.

On the witness commit the old predicate loses the Git root, takes the solution fallback and records a build. **Assert the exact reason in `result.Reasons` first.** That assertion must fail even when the leaking build failed. After S1 require exit 1 and `summary.json` with `outcome=BUILD`. Require the specific reason, selected IDs, new policy hash, `testsPassed=false` and `coverageComplete=false` in both result and summary. Check no filtered or solution build, discovery, test launch, `rc-preparation.slnf`, build receipt or dispatch schedule. Inspect structured launches including EXE targets. Partial selection and the Linux diagnostic already make coverage incomplete, so a false flag alone proves little.

**V-1 direct cases.** Use the enabled scratch solution and policy objects with independent field values and fresh log paths. Hold the solution fixed across these calls. The missing-project case must enter `Plan` directly because the full caller can reject it at project census. Check the exact `NightlyRefusal.Message` and absence of a filter on each refusal.

| Case | Inputs and oracle |
|---|---|
| Sole, blank, project | Only `server-git`, respectively omitted assembly, whitespace assembly, or valid assembly with missing project. Each refuses `unresolved-suite-host:server-git`. A path-like assembly and mismatched pair also retain this canonical-pair refusal. |
| Manual | Required manual `e2e` with no assembly refuses `unresolved-suite-host:e2e`. Omit it from required suites with a valid selected Git root beside it and require just that root in the filter. |
| Fallback order | Malformed Git root with an unknown preparation requirement still refuses the host. Restore the valid pair and require the solution fallback `unresolved-preparation-suite:server-git` with that root. |
| Dispatch exceptions and scope | With valid Git metadata, add `client` and `scripts`. Only Git is a host. Repeat with `ClIeNt` and `ScRiPtS`, checking root membership alone to preserve existing script census and fallback behavior. With `rcImpact=false` and only malformed nonlegacy Git metadata, retain `selected-build-requires-rc-impact` and no native root. |

**Windows launch evidence.** In the compiling witness compare the actual `ProcessStartInfo` against an independent expected host and `typeof(<declaring test class>).Assembly.Location`. The current adjacent EXE must fail the host assertion in each method before any child starts. After S2 require shell-free `dotnet`, separate `exec` and exact absolute DLL tokens, then the unaltered TUnit filter, TRX, results-directory and output arguments. A joined, quoted, relative or different DLL token fails. Use the literal expected selection for that caller and its fresh root.

For mutation reachability inspect the finished command **before C1210's clean-source assertion**. The GUID path can be chosen in memory. Check the actual target first. For the receipt, capture `psi.FileName` and `psi.ArgumentList.ToArray()` from that object, compare the captured values to the same independent expectation and serialize them unchanged into `child.json`. No later command edits or replacement start object. Keep source, stamp, environment and DLL checks before the actual start. A dirty mutant would otherwise fail at `source.DirtyFiles` regardless of the command. Do not bypass that check.

For each green retain the [S2 artifacts](#slices) with the outer run ID, row and SHA. Reconcile serialized executable, argument boundaries, filter, output directory, PID, exit and DLL path against the launch. Resolve the stamped DLL relative to the project and match its output identity, assembly SHA-256 and module MVID, copy digest and raw TRX digest. Require clean checkpoint provenance and `buildSource=verified`. The existing child auditors must join each result to its definition, enforce exact identity, multiplicity, result-local skip reason and counters, zero failures and exit 0. Only the two named capability results may vary. A stale or absent receipt, missing stamp, failed start or Linux skip gives no Windows credit.

### Guards the regression

| ID | Witness and decisive failure |
|---|---|
| R-1 | CP-1. A malformed sole root falling back, a required manual host skipped or a fallback preceding validation fails V-1. In `Selected_build_uses_preparation_roots`, losing an unexecuted root changes the two-project filter, losing valid fallback changes the clean target/reason, accepting absent output loses the missing-DLL refusal. Keep default, empty, clean and invalid mode controls. Bypassing mapping admission loses `unresolved-solution-root` in `Selected_build_refuses_disabled_root_with_old_host`. Preferring the adjacent EXE breaks the two DLL launches in `Selected_discovery_and_execution_use_validated_dll_with_stale_apphost`. Keep `Selected_source_proof_refuses_hidden_test_edits`, `C487_PrerequisiteGate`, `C487_PrerequisiteSettle` and `C1391_LintGate` unchanged. |
| R-2 | CP-2, `WindowsUnitPlatformAdmissionTests.C1210_Audit_rejects_empty_or_incomplete_outcomes`. Exercise `PrepareChildLaunch` through `ValidateLaunch` with (DLL, source) true/true accepted, false/true rejected for DLL, true/false rejected for source. Require the corresponding label from each throw. Keep the environmental, source-record and damaged-TRX vectors. This is a passing control on the witness SHA using the old apphost vector. Update the vector with S2. |
| R-3 | CP-3, V-2. Selecting the EXE while reporting the parent DLL fails the actual host comparison. Losing either extra resume identity fails the remote multiset. |
| R-4 | CP-4, V-3. Substituting a different DLL fails the path comparison even with correct host and filter. Missing wrapper passes fail the rolling multiset. |
| R-5 | CP-5, V-4. A reconstructed target or truncated recorded argv fails command binding. Wrong reason, duplicated storage row or unexpected skip fails the child audit. |

On the pushed witness SHA require CP-1 **7 passed and only V-1 failed**, CP-2 **1 passed**, CP-3 through CP-5 **one named host failure each**, no outer skips. Preserve separate receipts. On the common fixed SHA require **12 passed**, zero failures or skips across the two invocations. No extra TUnit results for internal cases or child rows.

### Guard inventory

The ledger covers D-1's changed admission decision and D-2's two launch implementations and evidence. Entries sharing a method protect different decisions. Both C1050 callers use the same guards. Retained checks outside these changes keep their existing coverage.

| Guard | Plan boundary and invariant | Control |
|---|---|---|
| G-1 | S1 D-1 includes an unclassified host in mixed preparation even without a selected chunk. | PC-1 |
| G-2 | S1 D-1 includes the only candidate before the empty-root fallback. | PC-2 |
| G-3 | S1 D-1 cannot discard a candidate for missing project metadata. | PC-3 |
| G-4 | S1 D-1 includes a required manual host outside the native-dotnet group. | PC-4 |
| G-5 | S1 D-1 validates metadata before an uncertain preparation fallback. | PC-5 |
| G-6 | S1 D-1 keeps the client and scripts dispatch exceptions case-insensitive. | PC-6 |
| G-7 | S1 D-1 excludes non-required manual suites first. | PC-7 |
| G-8 | S1 D-1 limits the additional candidates to selected Impact. | PC-8 |
| G-9 | S2 D-2 C1050 requires a usable DLL. | PC-9 |
| G-10 | S2 D-2 C1050 starts the dotnet host directly. | PC-10 |
| G-11 | S2 D-2 C1050 passes exec and the declaring module as separate arguments. | PC-11 |
| G-12 | S2 D-2 C1050 records the actual executable and argv. | PC-12 |
| G-13 | S2 D-2 C1210 requires DLL presence through the launch spec. | PC-13 |
| G-14 | S2 D-2 C1210 keeps source verification independent of DLL presence. | PC-14 |
| G-15 | S2 D-2 C1210 starts the dotnet host directly. | PC-15 |
| G-16 | S2 D-2 C1210 passes exec and the declaring module as separate arguments. | PC-16 |
| G-17 | S2 D-2 C1210 records the actual executable and argv. | PC-17 |

**guards=17, mapped=17, missing=0, duplicate PC maps=0.** One variant per control, 17 cycles. D-3 changes no runtime guard.

### Positive controls

**Binding required after Code** for every recipe. All are `higher-tier-required` (`binding-missing`). Bind at confirmed operation O and landed L under the [mechanical PC contract](../../mechanical-pc-contract.md). Record reviewed C, plan revision, exact file, symbol and unique literal edit, raw and mutant hashes, allowed path, build/restore commands, platform, filter, expected assertion and output identities in the external pack. Confirm the final assertion order and labels at binding. A line number or unbound recipe gives no execution authority.

Use these exact single-result filters for every phase in `tests/Antiphon.Tests`. The case column below refers to one of these methods. Change the executing logic only. Keep fixtures, expected values and filters intact.

| Case | Method-only filter | Logic under mutation |
|---|---|---|
| V-1 | `/*/*/NightlyPrerequisiteTests/Selected_build_refuses_incomplete_native_metadata` | `scripts/lib/Antiphon.Nightly/RcPrerequisiteBuild.cs`, Plan |
| V-2 | `/*/*/C1008PlatformContractTests/C1050_Windows_remote_outcomes_are_exact` | `C1008PlatformContractTests.cs`, RunWindowsAuditAsync |
| V-3 | `/*/*/C1008PlatformContractTests/C1050_Windows_rolling_outcomes_are_exact` | Same C1050 helper, rolling caller |
| R-2 | `/*/*/WindowsUnitPlatformAdmissionTests/C1210_Audit_rejects_empty_or_incomplete_outcomes` | `WindowsUnitPlatformAdmissionTests.cs`, launch spec preparation and validation |
| V-4 | `/*/*/WindowsUnitPlatformAdmissionTests/C1210_Windows_linux_only_outcomes_are_exact` | Same C1210 file, live child command |

| Recipe / variant | Case | Compiling defect at the guard | Reachability and sole acceptable red |
|---|---|---|---|
| PC-1/a | V-1 mixed | Restore the old `SuiteIsNative`-only test. | Healthy root and missing Git assembly admit the solution build. The first reason assertion lacks `unresolved-suite-host:server-git`. |
| PC-2/a | V-1 sole | Require `selectedSuites.Length > 1` on the added branch. | Mixed still refuses. The enabled sole case returns `no-native-preparation-roots` instead of throwing for Git. |
| PC-3/a | V-1 project | Require a nonblank `suite.Project` on the added branch. | Assembly-only omissions still refuse. Direct missing-project case returns a fallback, failing the Git throw assertion. |
| PC-4/a | V-1 manual | Restrict the new branch to `suite.ProcessGroup == "native-dotnet"`. | Git still reaches validation. Required manual E2E has group `e2e` and no assembly. The expected E2E refusal disappears. |
| PC-5/a | V-1 fallback order | Move the `uncertainSuite` return before the root validation loop. | The unknown requirement alone sets uncertainty on the broken root. The planner returns the preparation fallback where the Git refusal is required. |
| PC-6/a | V-1 exceptions | Make the new scripts exclusion ordinal case-sensitive. | Lowercase cases pass. Mixed-case `ScRiPtS` has no host pair. Expect the positive plan's no-throw assertion red on `unresolved-suite-host:ScRiPtS`. |
| PC-7/a | V-1 manual | Remove the manual/non-required continue. | The required case still refuses. Non-required broken E2E now throws `unresolved-suite-host:e2e` at the valid Git-only plan's no-throw assertion. |
| PC-8/a | V-1 scope | Drop the `rcImpact` condition on the added branch. | With Impact off the fallback reason survives, but its expected empty root array contains Git. |
| PC-9/a | V-2 | Resolve the C1050 admission path to `assembly.Location + ".missing"` before its existence check. | Real DLL present, sibling absent. The usable-DLL assertion gets false before the target comparison. Never move the real output. |
| PC-10/a | V-2 | Set the start object's FileName to the adjacent EXE path, leaving DLL admission intact. | The host assertion sees the EXE instead of dotnet before start. No EXE needs to exist. |
| PC-11/a | V-3 | Supply only the DLL basename as argument 1 after exec. | Host and DLL existence still pass. The rolling prefix assertion sees a relative token instead of the absolute location. |
| PC-12/a | V-2 | Set the executable field captured for the receipt to the adjacent EXE path only. | The real dotnet command passes. Receipt host assertion sees EXE versus dotnet. |
| PC-13/a | R-2 | Remove the DLL-presence rejection in ValidateLaunch. | With verified source and scrubbed environment the missing-DLL vector returns normally. Its labelled expected throw fails. |
| PC-14/a | R-2 | Feed the DLL-present bit to both presence and source fields in PrepareChildLaunch. | Missing DLL still fails first. The first unverified stamp with a present DLL is accepted. The source-stamp expected throw fails. |
| PC-15/a | V-4 | Restore the adjacent EXE as the actual FileName only. | Native Windows enters the method. Host assertion sees EXE versus dotnet before source admission. |
| PC-16/a | V-4 | Collapse the two prefix elements into one argument containing exec, a space and the path. | Host is correct. The prefix comparison sees one joined token instead of separate exec and path. |
| PC-17/a | V-4 | Capture `psi.ArgumentList.Skip(2).ToArray()` for the receipt only. | Actual command passes. Recorded argv starts at the filter flag instead of exec, failing the receipt argv assertion before source admission. |

Code runs V/R only. Ordinary Review judges the diff, evidence and pending controls. After confirmed publication, **Mutation runs all 17** on a bound native Windows SourceLanding snapshot so the portable and Windows methods can share one custody record. Use [foreground method-scoped rows](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451) with local inherited children only. For each variant force a green baseline, apply the defect and rebuild for red, restore exactly and force a fresh green build. Use Min 1. Each phase must execute exactly the named method once, exits 0/1/0, passes 1/0/1, failures 0/1/0 and zero skips. Require only the named assertion failure. The stable dirty mutant uses a diagnostic head-mode row without an expected SHA. Keep clean L proof on baseline and restore. A source refusal, build error, bad fixture, stale output, skipped host, missing TRX or incidental failure earns no red. Retain separate fresh phase reports, logs, TRX, audit artifacts, output identities, backup hashes and restoration record in the assigned external evidence root. Await cleanup and verify HEAD=L and restored tracked/index bytes. Never commit or push from that snapshot.

### Out of scope

- [CARD-2590](#known-issues) excludes external replacement of admitted DLL/runtime files and hidden tracked edits after source observation. Repeated hashes, Git probes or publication checks for these races add complexity. Neither is a guard or mutation target.
- W-1 remains pending outside ordinary verification. A simulated planner, child result, passing checkpoint set or clean fallback cannot establish Windows MSBuild equivalence. No mode enablement, change to release credit, rollout or publication.
- Existing source-proof, mapping, outer-host, child environment, cleanup and TRX implementations retain regression coverage. This card does not recommission their historical mutation suites or assert a new child handshake.

### Existing tests affected

Only `NightlyPrerequisiteTests`, `C1008PlatformContractTests` and `WindowsUnitPlatformAdmissionTests` change. Preserve the CARD-1782 results in [Slices](#slices) for `LiveLaneRunnerTests`, `NightlyCoreGoldenTests`, `TestFixtureCleanupGuardTests` and `TestLaneCategoryGuardTests` on normal rc. No affected migration, public DTO, route, operation label, remote script function or statement budget.

### Cost

These provisional [R5](../../test-performance-standards.md) estimates refine the [performance budget](#performance-budget). Keep the typical 12 and 15 active minutes per lane distinct from the more conservative checkpoint floors. No new product deadlines.

**Measured proxies.** Recomputed nearest ranks (sorted seconds at ceiling of 0.95 × n) from retained `/work/retained/*/*/.antiphon/checkpoints/<run-id>/report.json`, Dec 22 through Dec 23 before 16:00 UTC. Deduplicate by run ID. Use successful clean head runs with analyzers off on Debian 12, 24 cores, load 2.84–42.86. Select granted verified `tests/Antiphon.Tests` builds and green verified rows without skips or reruns. Pair within run by build ID. Use `executedSeconds`, excluding admission. Rows can share a build so these are size proxies.

| Population | n | Median / p95 seconds | p95 run |
|---|---:|---:|---|
| Build | 105 | 245.48 / 556.57 | `20261223-045846-aa96`, `1290749891900a62746bf37d11cc5f55ed8917c1` |
| 6–10 results, build plus driver | 21 | 413.50 / 697.22 | `20261223-113432-5993` CP-2, `81b03ec29b4e9fa15b77db3b6ed916187abbc1e1` |
| Single-result driver | 65 | 46.25 / 71.99 | `20261223-005405-9134` CP-48, `0184d11ec2c6dccb12f3f31021bd755d10eb64b4` |
| Single-result driver less testsWallSeconds | 65 | 33.43 / 56.53 | `20261222-181623-1476` CP-1, `df868211e8b5963e54e453478573426ba4ee2cf7` |

For native body time, take [CARD-2082's Windows B and partial F columns](2026-11-26-card-2082-class-timing.md) for runs `b8cbfb24` and `1fe763a9`. For each observed `Antiphon.Tests.Scripts.` class with 4–12 passes and zero failures/skips, use its longest case once per run. B alone has 77 observations, p95 24.44 s. Including F gives 91, rank 87 **24.45 s**. Ambient load unknown. The three observed C1050/C1210 class maxima are 23.73, 24.45 and 28.54 s. Allow **30 s** per audit including the child. These are class maxima from historical runs. Exact Windows method, driver and build p95 remain unknown.

- **Code ordinary V/R floor 55 min** = CP-1 24 + CP-2 3 portable, CP-3 22 + CP-4 3 + CP-5 3 Windows. Round twice 697.22 and 71.99 seconds up for the portable rows. For Windows use 56.53 s driver overhead plus 30 s body, adding 556.57 s build once, then double and round up. This cross-platform estimate covers the 502 s desktop restore plus cold sample. The 1,468 s busy desktop build could consume almost the entire 26 min build allowance. Keep both samples visible. Two SHA passes budget **110 min**, typical **54 min**. Three reused builds save about **26 typical minutes per pass** at 8 + 9 + 9. Charge launcher bootstrap and queues separately.
- **Bounds.** Admission p95 90 s build, 85 s for 6–10 results, 30 s for singles. Each lease remains bounded at 45 min subject to the wall. The default `max(30, 2 × sum + 10)` gives 64 portable, 66 Windows, 120 for the unused union. Retain the original lane totals of 34 and 40 via the CLI override reasons below. The estimates already double the proxies. Hard wall defaults to 79/85 min. The common 26 min build/row limit matches twice the older 775 s build p95. It exceeds the driver targets of 5 min (6–10 result driver p95 129.54 s) and 3 min (singles) because the override controls both phases. Track that coupling under CARD-1720 and the inherited 300 s child and 600 s class headroom under CARD-2271/1404. Preserve red timings apart from green, then collect the next three comparable routine samples per lane with the phases and identities above before recalibration.
- **Post-land Mutation floor 1,394 min** on Windows. V-1 × 8, V-2 × 3, V-3 × 1, R-2 × 2 and V-4 × 3. Charge 27 min per forced build and exact driver including setup (24.47 min loaded cold build plus up to 2 min driver rounded up). Each of 17 cycles costs 27 baseline + 27 red + 1 patch and restore + 27 green = 82 min, 51 distinct builds. Zero assumed reuse across edits. **Combined floors 1,449 min**, or **1,504 min** including the witness pass, before authoring, binding, discovery, reporting, tooling or admission. These are sums of separate invocations. Any selection, batch or run forecast or observed over 30 min needs Debug with filter, run ID, SHA, host/load and phase timings, including W-1. No W-1 execution or savings credited.

**[R10](../../test-performance-standards.md#r10-cheap-seams) and [R11](../../test-performance-standards.md#testdesign)**

| Cases | Setup / body / teardown starts and cost |
|---|---|
| V-1 | **0 / 1 / 0** on the full fixture, zero for each direct case. Correction to the initial estimate above. [GitIgnoredDirectories](../../../scripts/lib/Antiphon.Nightly/NightlyPolicy.cs#L135) starts Git directly once for the stub .git, outside RecordingLauncher. Allow one Linux start within the 1 s body estimate or up to three processes and 1.8 s on Windows. Keep this one real census in the caller witness. The direct cases avoid repeating it. |
| CP-1 companions | The same census applies per successful entry to project enumeration (seven `CheckImpactBuild` calls plus one disabled and one stale case, one npm gate and two lint runs). The invalid mode exits earlier. The settle fixture substitutes its tests hop. The separate real index test needs the template's three Git calls once, one Linux index refresh on copy, three setup calls, then six flag/status and fifteen source calls, zero cleanup children. Allow up to 27 Windows Git invocations including cold setup, 81 launcher processes or 48.6 s at 0.6 s each. Record actuals separately from measured wall. |
| R-2 | **0 / 0 / 0** both platforms. Local documents, stamp files and environment maps. |
| V-2, V-3, V-4 each | Normally **0 / 1 / 0** Windows, one real dotnet child (~0.6 s start within 30 s), zero children on pre-start red. Linux skips give no comparison. Remote ordering is a file read, rolling wrappers run in process, skipped Linux contracts start nothing and Windows link fixtures use native APIs. No nested build or shell. [Source capture](../../../tools/Antiphon.Checkpoints.GitOperations/SourceGitReads.cs#L21) normally stays in process. A Git fallback costs 10 calls, up to 15 if the second reading declines, at most 45 Windows launcher processes (~27 s) for that capture. Record any such setup separately. |

- **R11 1–4.** Count the driver, build, dotnet run and outer host separately from the table. Share the build and Git template. One scratch world, minimal project stubs for the real census, one stale host set, one retained class, direct field variations and one GUID result directory per actual child suffice. No history replay, server, DB, broker or container setup.
- **R11 5–8.** No new product clock or timing verdict. Keep the fixture clock, immediate fake responses, cancellation and exit/drain signals. Observe preparation intent through the existing launcher. The process target and token boundaries are the actual Windows contract, so run that same assembly here. Compare structured arguments, never rendered command text. Reuse the start object, policy inputs and stamp. Avoid a per-suite census. Existing list membership in project checks and result-to-definition scans can approach four times the work if both lists double. Keep fixed small variants and unchanged child rosters.
- **R11 9–12.** Isolated direct cases could run independently but need no extra hosts. Keep serial rows, existing width-one assembly process limiter for real Git and nested TUnit, and distinct scratch/evidence roots. One build per platform per SHA, at most two cold per pass. Reuse CP-1 for CP-2 and CP-3 for CP-4/5. The class and four exact methods cover both callers, vectors and all direct changes. No broader Unit shard or new seam needed. Track unknown phase detail, census process time and cold Windows uncertainty in the calibration above.

### Checkpoints

TestDesign imported five serial rows and two builds. Cold checkpoint tool bootstrap took 48 s inside a 49 s lease with zero wait. Import warns about derived 72 and 66 min timeouts for CP-1 and CP-3 because it triples estimates that already include the builds. Use the 26 min override and the lane-specific `totalTimeoutOverrideReason` values below. Splitting either row would retain the same build cost. Import checks the manifest only.

Both runner GETs succeeded at Plan (defaults revision 2, Linux and Windows eligible). Refresh `/api/runner-defaults` and `/api/session-runners` at dispatch. Leave portable work unpinned. The orchestrator places **CP-3, CP-4, CP-5 and W-1 on the native Windows desktop** with `--platform Windows`. Omit `--runner`. Never run the whole table on Linux.

* Portable — `scripts/antiphon checkpoints run --plan <plan> --rows CP-1,CP-2 --expected-source-sha <full-HEAD> --row-timeout 26m --total-timeout 34m --total-timeout-override-reason "CARD-2271 portable estimates already include twice measured proxy p95"`
* Windows — `scripts\antiphon.cmd checkpoints run --plan <plan> --rows CP-3,CP-4,CP-5 --expected-source-sha <full-HEAD> --row-timeout 26m --total-timeout 40m --total-timeout-override-reason "CARD-2271 Windows estimates already include twice proxy costs"`

Use the same committed source on both lanes. For red use the same selections on the witness SHA, retain the intended assertion failures and treat CP-2 as a control. Wait through exit 75, report slot timeout separately and preserve unedited CHECKPOINT lines and actual identities. No builds shared across OS or source changes.

The seven existing CP-1 methods and one new method count as eight results. Check each row's fresh `rows/<CP>/run.trx` for the exact identities. The remote resume prefix covers three methods. Child identities, assertion counts and internal cases never increase outer Min. The `bin-*` names identify builds. Use standard `bin/` and `obj/` and a matching verified build record for reuse.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1-S2 | `tests/Antiphon.Tests -> bin-c2271-portable/` | portable-prerequisites | `/*/Antiphon.Tests.Scripts/NightlyPrerequisiteTests/*` | V-1, R-1 | 8 passed, 0 failed or skipped | 8 | 24 | true |
| CP-2 | S1-S2 | CP-1 | portable-launch-vectors | `/*/Antiphon.Tests.Scripts/WindowsUnitPlatformAdmissionTests/C1210_Audit_rejects_empty_or_incomplete_outcomes` | R-2 | 1 passed, 0 failed or skipped | 1 | 3 | true |
| CP-3 | S2 | `tests/Antiphon.Tests -> bin-c2271-windows/` | windows-remote | `/*/Antiphon.Tests.Scripts/C1008PlatformContractTests/C1050_Windows_remote_outcomes_are_exact` | V-2, R-3 | 1 passed, 0 failed or skipped | 1 | 22 | true |
| CP-4 | S2 | CP-3 | windows-rolling | `/*/Antiphon.Tests.Scripts/C1008PlatformContractTests/C1050_Windows_rolling_outcomes_are_exact` | V-3, R-4 | 1 passed, 0 failed or skipped | 1 | 3 | true |
| CP-5 | S2 | CP-3 | windows-linux-only | `/*/Antiphon.Tests.Scripts/WindowsUnitPlatformAdmissionTests/C1210_Windows_linux_only_outcomes_are_exact` | V-4, R-5 | 1 passed, 0 failed or skipped | 1 | 3 | true |
