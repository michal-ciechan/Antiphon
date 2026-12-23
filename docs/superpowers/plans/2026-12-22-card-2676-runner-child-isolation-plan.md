# CARD-2676 — Isolate real runner test children

One test-only slice. The desktop anchor deletion remains unattributed. Preserve production precedence and fail-closed evidence handling.

## Ground truth

| Card premise | At `040de996570f1ad9ee47d686da8ee58d8b11a293` |
|---|---|
| Persisted paths can win. | [Program.cs](../../../src/Antiphon.SessionRunner/Program.cs#L13) adds [RunnerSettingOverridesSource](../../../src/Antiphon.SessionRunner/RunnerSettingOverrides.cs#L35) last. It defaults on and reads `setting-overrides.json` beside `PhoneHome:StoreIdPath`. [RunnerRefusal](../../../src/Antiphon.SessionRunner.Contracts/SettingOverrideRules.cs#L63) permits both paths and protects the disable switch. |
| All three examples bind both directories. | Only E2E does, via environment. LocalHttpRunner and Grok pass just the log path. [ResolvedPtyHostDir](../../../src/Antiphon.SessionRunner.Abstractions/SessionRunnerSettings.cs#L108) defaults to `pty-hosts` beneath it only when unset. |
| Three examples need isolation. | Searching `tests/**/*.cs` for runner apphost, DLL and log-key launches found seven, including the broker whose early return follows override loading. |

## Decisions

**D-1.** Share `tests/Shared/RunnerChildDirectories.cs` to avoid seven copies of this rule. Replace individual bindings with `ApplyTo(startInfo)` appending `--Settings:DatabaseOverrides:Enabled false`, `--PhoneHome:Enabled false` (local children) and absolute `--SessionRunner:SessionLogPath` and `--SessionRunner:PtyHostDir` values last in `ArgumentList`, after any DLL. Environment alone loses to persisted values. A production ban would break legitimate overrides.

**D-2.** Call `Create(fixtureRoot, logPath, ptyHostDir)` once before target creation, seeding or launch. Normalize against the independent fixture root with `Path.GetFullPath`. Allow equality or descendants. Reject rooted or parent escapes from `Path.GetRelativePath`, existing links/reparse points from root down and inspection errors except missing tails. Reuse admitted paths throughout.

## Slices

**S1.** Commit and push V-1/R-1 with the existing LocalHttpRunner binding extracted unchanged. Run CP-1, then implement D-1/D-2, commit, push and repeat. Link the helper in each named test project's `.csproj` under `tests/`.

- `Antiphon.SessionRunner.Tests/LocalHttpRunner.cs` takes the root separately from `settings.SessionLogPath` and `settings.ResolvedPtyHostDir`. Pass `logRoot` from `RunnerSessionGenerationTests.cs`. Expose `CustodyFixture._root` in `RunnerCustodyTests.cs` for `RunnerCustodyCrashTests.cs` and reuse its `runtime` ledger across restarts. `Antiphon.Tests` and `Antiphon.Tests.Tui` also compile LocalHttpRunner by link.
- Use the existing root and its `pty-hosts` child in `GrokRulesHttpAcceptanceTests.cs`, `C1514HostLoadNativeOverheadTests.cs`, `BuildSlotEndpointTests.cs` and `Antiphon.Agents.Codex.Tests/CodexCommandLengthHttpAcceptanceTests.cs`. Keep `hosts` in `RunnerStartupReadinessTests.cs`.
- `Antiphon.E2E/Fixtures/IsolatedSessionRunner.cs` admits `RunDirectory/logs` and `RunDirectory/pty-hosts` before the bind-retry loop. Preserve ports, backend, Serilog and teardown.

**Existing tests affected.** Inspect all seven callers for bypasses. [CARD-1782](../../../tests/impacted-classes.json) matches fixture cleanup, solution membership, land graph audit and E2E roster guards. No migration, public DTO/route, operation label, remote script or statement budget changes.

## Known issues

[Unsupported outside replacement](../../project-context.md#threat-model-operator-decision-2026-11-29) could redirect later writes. No per-write rechecks. E2E's existing crash sweep looks under `logs/pty-hosts` while launch uses `pty-hosts`. Cleanup scope stays unchanged.

## Performance budget

One portable runner Integration batch per SHA. In 54 retained Dec 14–21 verified, analyzers-off SessionRunner test builds with a green 1–12-result row (24-core Debian 12, load 4.91–49.02), nearest-rank p95 was 175 s build, 23 s driver, 187 s combined and 285 s admission. Combined sample `20261219-031208-911f` CP-4 at `79cd2a31988b676d4f27883e6081f48aa9bec238`. Use these proxies until five comparable green samples per OS under CARD-2676, then refine limits near twice measured p95.

Allow 2 min/pass, 4 min red plus green excluding queue. Budget 90 s build, 15 s discovery, 1 s seed, 3 s readiness, 1 s HTTP, 1 s teardown. V-1 needs one fresh runner for startup precedence (~0.6 s Windows spawn overhead). Provisional 10 s readiness/HTTP deadline, existing 15 s shutdown cap. R-1 under 1 s each. No other starts, DB, migrations, clones, containers or product deadlines. Retain TRX roster, phase and call durations, SHA, load, slot and build separately under `.antiphon/checkpoints/<run-id>/`. Debug any selection over 30 min.

## Verification design

Add `tests/Antiphon.SessionRunner.Tests/RunnerChildIsolationTests.cs` with `ParallelLimiter<ProcessSpawnLimit>`. Downstream E2E and manual Codex runs stay outside CP-1.

- **V-1 (1).** Give LocalHttpRunner child-only environment input and the readiness fixture's `dotnet Antiphon.SessionRunner.dll` fallback off Windows. Use disposable siblings `run`, `state`, `ambient` and `production`. Set `PhoneHome__StoreIdPath` to the absolute `state/runner-store-id`, `Settings__DatabaseOverrides__Enabled=true` and both `SessionRunner__` paths into `ambient`. Disable phone-home and point the CLI probe at a missing fixture executable.
- Seed marker bytes and `state/setting-overrides.json` with a digest and `values` mapping both colon keys into `production`. First prove the enabled `RunnerSettingOverridesSource.AddTo` selects both persisted paths over fixture arguments in process.
- Preseed `RunnerCustodyLedger` under `run/logs/verification-custody` and an exited manifest via `RunnerStartupDiagnosticsTests.SeedTerminal` under `run/pty-hosts`. Require random-loopback `/capabilities` to return that store ID and `/sessions` only that exited session. After disposal require unchanged decoy trees and markers. Expect wrong identity or session on red. No interactive session or live paths.
- **R-1 (3).** Without spawning, reject a same-prefix log sibling, PTY `..` escape and `DirectoryLink` to a sibling with a missing leaf before target creation. Include root-equal logs and a nested PTY directory as a passing control.

### Inspection

Read at `f89970023e01053366182c85cddaa624676380f2`. The new class and helper have no bodies yet.

| Bodies read | Boundary and verification |
|---|---|
| `Program`, `RunnerSettingOverridesSource.AddTo`, provider `Load`, `SettingOverrideRules.RunnerRefusal`, `RunnerSettingOverridesTests` | V-1 proves the enabled source still wins before exercising the local opt-out. Loading precedes the broker return. |
| `SessionRunnerSettings`, `SessionRunnerRuntime` constructor, adoption and `DescribeCapabilities`, `RunnerCustodyLedger`, `VerificationCustodyStore`, `RunnerStartupDiagnosticsTests.SeedTerminal` | V-1 reads the log store identity and adopted PTY identity separately. The HTTP store ID is available even without an advertised custody backend. |
| `LocalHttpRunner` constructor, start and disposal, `RunnerSessionGenerationTests`, `RunnerCustodyCrashTests`, `RunnerCustodyTests.CustodyFixture` | V-1 and R-1 exercise the actual preparation path. Check independent root provenance, default PTY resolution and the same admitted runtime directories on both crash restarts. |
| `GrokRulesHttpAcceptanceTests`, `CodexCommandLengthHttpAcceptanceTests`, `BuildSlotEndpointTests`, `C1514HostLoadNativeOverheadTests` and `C1514HostLoadFixture` | Inspect S1 for root-equal logs and explicit PTY child per private root, including each sampler. Preserve the DLL position and broker mode. R-1 covers the shared policy. |
| `RunnerStartupReadinessTests`, `IsolatedSessionRunner` and its teardown tests | Check admission before the readiness seed and outside the E2E retry loop. Keep `hosts` and E2E's sibling layout respectively. V-1 exercises the latter shape. |
| `TestSessionLogRoot`, `DirectoryLink`, `ProcessSpawnLimitTests`, `CodexCliVersionProbe.Resolve`, `RunnerAbsenceEvidenceStore.Inspect` | R-1 uses the linked native fixture. V-1 needs no live PTY, provider CLI or evidence repair. |

At each of the seven launch sites trace the independent root through one admission to the first target effect and the final `ApplyTo`. Check the same helper is compiled in all five S1 projects, including both links of LocalHttpRunner. This is a diff inspection. CP-1 runs one representative launcher and cannot detect a disconnected caller elsewhere.

### Delivery inventory

No changed queue, durable dispatch, recovery worker or session input. Configuration passes to a local process at start. The persisted override file is a fixture input. Real loopback reads after startup adoption give the two recipient identities. The exited manifest substitutes for a live PTY. No prompt, enqueue or crash-delivery claim.

### Proves it works now

**V-1** · Integration · `RunnerChildIsolationTests.C2676_ChildUsesFixtureStores`

1. In one private temp tree keep `run` as the **only** admitted root. Under each of `ambient` and `production` create `logs` and `pty-hosts` with distinct ordinary marker bytes. Leave their custody stores and manifests absent. Serialize the two absolute production paths as `SessionRunner:SessionLogPath` and `SessionRunner:PtyHostDir` under `values` with digest `c2676`. Record relative entry names, types and file bytes for both decoys and the override file.
2. In a fresh `ConfigurationManager` set the fixture store-id path and enabled switch, then add the intended run paths with `AddCommandLine`. Call the real `AddTo` last. Require the exact source file, digest and **both production paths**. This control catches an unreadable or ineffective seed and a production ban. Never copy this resolved configuration into the child.
3. Prepare LocalHttpRunner. Replace conflicting inherited settings only in its `ProcessStartInfo.Environment`, including listener and logging overrides. Set `SessionRunner__SessionLogPath` and `SessionRunner__PtyHostDir` to the ambient pair and use the state path and true database switch above. Set `PhoneHome__Enabled=false`, private capacity and temp paths, full runner mode, Herdr and host sampling off, and `SessionRunner__CodexCliVersion__Executable` to an absolute nonexistent file with resolution cwd under `run`. Leave both path arguments and the override opt-out to the binding under test.
4. After admission, seed the **intended** paths independently of emitted arguments. Save `RunnerCustodyLedger.Store.StoreId` and the GUID returned by `SeedTerminal`. Use `run/pty-hosts/manifests`, distinct from the log-derived default. Start that prepared child once. Await its listening signal on `127.0.0.1:0`, require a positive port other than 17204 and read both successful HTTP responses. Always stop, join and drain before comparing the decoys or cleaning scratch.
5. Capture all observations, then assert in order. At `fixture-store` require the nonempty seeded ID in `RunnerCapabilitiesDto.RunnerStoreId`. At `fixture-session` require exactly one tuple `(seededSessionId, "Exited", 17)` from the session list. At `decoys-intact` require the original tree and byte snapshots including the override file. Ignore timestamps.

### Guards the regression

**R-1** · Three parameterless in-process methods in the same class. Use LocalHttpRunner's synchronous preparation through directory admission and start-info construction. Stop before `Process.Start` even on red. Start with an empty `run` in a unique disposable parent that contains every escape. Assert the specific admission refusal before checking effects. A later directory creation error cannot satisfy it.

| Witness | Input and decisive result |
|---|---|
| `RunnerChildIsolationTests.C2676_LogSibling` | With root `run`, supply absent `run-other/logs` and valid `run/hosts`. Require log rejection at `log-outside` and no new directory. This defeats a bare string prefix or deriving the root from the log setting. Then run the passing control below. |
| `RunnerChildIsolationTests.C2676_PtyEscape` | With valid absent `run/logs`, pass the unnormalized PTY path `run/../outside/hosts`. Require rejection at `pty-outside`, then both targets absent at `before-write`. The valid log directory exposes eager construction even if PTY rejection still fires. |
| `RunnerChildIsolationTests.C2676_LinkedPath` | Create `run/bridge` pointing at a real sibling with a marker. Use `run/bridge/missing` as PTY with absent `run/logs`. Require rejection at `linked-parent`, no log or sibling leaf and intact marker. Also reject the bridge as the final directory and as the supplied root with both paths beneath it. Dispose the link before tree cleanup. A null `DirectoryLink.TryCreate` is a fixture failure. Include the inspection fault below. |

For the passing control use root-equal logs and `run/unused/../nested/hosts` with a missing tail. Apply the admitted pair to a fresh `ProcessStartInfo` containing earlier conflicting paths and both switches true. Parse the resulting options with `AddCommandLine` in memory. Require phone-home false at `local-only`, overrides false and both exact absolute normalized paths at `admitted-paths`. Never launch this phone-home control or assert command text.

For the inspection fault use a normal existing root with one oversized PTY component (1,024 ASCII characters, as in `LiveFixtureTextTests.Transcript_pump_propagates_permanent_io_errors`). Require successful lexical normalization and a non-missing IO error at attribute inspection. At `inspection-error` require `Create` to refuse before any creation. A missing parent, normalization failure or unsupported filesystem that never produces the fault gives no credit. No permissions race or elevated-user assumption.

### Guard inventory

| Guard | Shared safety invariant | Control |
|---|---|---|
| G-1 | D-1 disables the last persisted provider despite inherited enablement | PC-1 |
| G-2 | D-1 binds the admitted log store over ambient settings | PC-2 |
| G-3 | D-1 independently binds the admitted PTY directory | PC-3 |
| G-4 | D-1 keeps local phone-home off even after an earlier enable | PC-4 |
| G-5 | D-2 confines the resolved log path to the independent root | PC-5 |
| G-6 | D-2 confines the resolved PTY path to that root | PC-6 |
| G-7 | D-2 refuses reparse points from the root through existing components | PC-7 |
| G-8 | D-2 tolerates only missing tails during inspection | PC-8 |
| G-9 | D-2 admits both paths before the first target write or launch | PC-9 |
| G-10 | D-2 uses the normalized result for launch, including paths containing parent segments | PC-10 |

### Positive controls

**10 guards, 10 mapped, 0 missing, 0 duplicate PC maps.** Each row has one variant A and one parameterless case. All are `higher-tier-required` (`binding-missing`), **binding required after Code**. At confirmed operation O and landed L bind the unique compiling edit, preimage, payload hashes, phase commands, case and assertion per the [mechanical contract](../../mechanical-pc-contract.md). Change only `tests/Shared/RunnerChildDirectories.cs` except PC-9 in `tests/Antiphon.SessionRunner.Tests/LocalHttpRunner.cs`. Keep the witness and product unchanged.

| PC | Compiling defect and reachability | Detecting filter | Only acceptable red |
|---|---|---|---|
| PC-1 | Omit only the database switch pair. The child's true input enables the proven last provider over both pins. | `/*/*/RunnerChildIsolationTests/C2676_ChildUsesFixtureStores` | `fixture-store` gets the newly created production decoy ID instead of the seeded ID. |
| PC-2 | Omit only the log pair. Overrides stay off, ambient logs win and the real PTY seed remains reachable. | `/*/*/RunnerChildIsolationTests/C2676_ChildUsesFixtureStores` | `fixture-store` gets the ambient decoy ID. |
| PC-3 | Omit only the PTY pair. Ambient PTY has no manifest and the log ID still matches. | `/*/*/RunnerChildIsolationTests/C2676_ChildUsesFixtureStores` | `fixture-session` gets an empty list instead of the single tuple. |
| PC-4 | Omit only the phone-home pair. The sibling refusal still passes, then the dry configuration retains true. | `/*/*/RunnerChildIsolationTests/C2676_LogSibling` | `local-only` true instead of false. |
| PC-5 | Admit the normalized log without its containment test. The sibling has no links and PTY is valid. | `/*/*/RunnerChildIsolationTests/C2676_LogSibling` | `log-outside` preparation succeeds. |
| PC-6 | Admit the normalized PTY without its containment test. Logs are valid and the escaped tail is missing. | `/*/*/RunnerChildIsolationTests/C2676_PtyEscape` | `pty-outside` preparation succeeds. |
| PC-7 | Ignore the reparse flag during the walk. The bridge is lexically inside and its missing child ends inspection. | `/*/*/RunnerChildIsolationTests/C2676_LinkedPath` | `linked-parent` preparation succeeds. |
| PC-8 | Treat all IO exceptions from attribute reads as missing. Keep the link refusal intact. The oversized component is immediately under an existing root. | `/*/*/RunnerChildIsolationTests/C2676_LinkedPath` | `inspection-error` returns an admitted pair on the non-missing fault. |
| PC-9 | Move log creation using the supplied log path ahead of pair admission. PTY still refuses. | `/*/*/RunnerChildIsolationTests/C2676_PtyEscape` | `before-write` finds `run/logs` present. |
| PC-10 | Keep validation but store the raw PTY input in the returned pair. The dry case passes containment and both switches. | `/*/*/RunnerChildIsolationTests/C2676_LogSibling` | `admitted-paths` retains `unused/..` instead of the canonical path. |

For PC-1, PC-2 and ordinary red, include the decoy whose `logs/verification-custody/store.json` contains the observed `storeId` in the `fixture-store` diagnostic. Use the captured bytes so the observer cannot create a ledger.

Code runs ordinary V/R. Review judges evidence and recipes. Post-land SourceLanding Mutation runs **all ten** separately with the [method-only driver](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451), CP-1 project and Min 1. For each, rebuild for baseline green, break and rebuild for red, restore exact bytes and rebuild for green. Require verified loaded outputs, exits 0/1/0, one executed per phase, 0/1/0 failures and zero skips or companions. Keep fresh TRX, logs, reports and restoration evidence per phase in the assigned external root. Use local inherited children only. Never commit or push from the snapshot.

### Out of scope

No attribution of the desktop deletion, live paths, production configuration changes, evidence repair or E2E crash-sweep changes. `RunnerAbsenceEvidenceTests` and `RunnerAbsenceEvidenceRuntimeTests` retain the fail-closed contract. Inspect the rooted relative-result branch for different Windows volumes, which a single disposable volume cannot exercise. Rechecking owned paths after admission, per seed, retry or write adds complexity under CARD-2590.

### Existing tests affected

The S1 launcher and custody classes above change wiring only. Preserve `RunnerSettingOverridesTests`, `IsolatedSessionRunnerTeardownTests`, `TestAppHostPathTests` and the assembly limiter. The [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) on the planned paths names `TestFixtureCleanupGuardTests`, `TestProjectSolutionMembershipTests`, `LandGraphAuditProjectInstanceTests` and `C1514LandingSplitBudgetTests.C1584_E2EExpandedBudget`. These and derived consumers stay with rc. No migration, public DTO/route, operation label, remote script function or statement budget changes.

### Checkpoints

Any lane, unpinned. Commit and push the four witnesses with the real preparation extraction, child-only inputs and portable executable choice. For red expose the same `Create` and `ApplyTo` surface with the old unchecked paths and log-only binding. CP-1 must execute four and fail four at `fixture-store` (production decoy, empty sessions), `log-outside`, `pty-outside` and `linked-parent` (unsafe preparations accepted). Build, readiness, fixture, timeout, discovery or skip failures give no red credit. Commit and push S1, then repeat unchanged for four passes.

```sh
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-22-card-2676-runner-child-isolation-plan.md --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 6m --hard-wall-timeout 17m --max-wait 570s
```

On exit 75 repeat `scripts/antiphon checkpoints wait --run <id> --expected-source-sha <same-sha> --max-wait 570s` through completion. Exit 4 means unrun. Keep unedited CHECKPOINT lines and each fresh `.antiphon/checkpoints/<run-id>/rows/CP-1/run.trx` with the clean SHA, verified build, report and logs. Match all four method identities exactly. One native build per SHA, analyzers off, no Unit shards.

totalTimeoutMinutes: 7
totalTimeoutOverrideReason: CARD-2676-single-row uses one build plus one short driver at twice the retained combined p95, rounded up.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.SessionRunner.Tests -> bin-c2676/` | portable-isolation | `/*/Antiphon.SessionRunner.Tests/RunnerChildIsolationTests/*` | V-1, R-1 | 4 passed, 0 failed or skipped | 4 | 6 |

### Cost

- **Code floor 6 min** per CP-1, **12 min** budgeted for red plus green. Keep the [performance budget](#performance-budget) estimate of 2 min typical per pass. From its 54 Linux proxies, twice 187 s is 374 s, about 6 min. The 6 min build/row override also covers twice 175 s build. The explicit 7 min charged cap replaces the derived 30 min. The 17 min wall leaves 10 min admission headroom (twice 285 s rounded up). Keep admission separate.
- **Mutation floor 70 min** at the provisional typical rate. Each listed filter costs 2 min baseline + 2 min mutant + 1 min edit/restore + 2 min restored, including forced builds and driver setup each phase. Ten independent cycles, 30 builds, nine runner starts. **Combined floors 76 min**, or 82 min with Code red. Allow 5 more minutes for discovery and reporting, excluding authoring, binding and waits. Route any selection, batch or run forecast or observed over 30 min to Debug with timing and run identity.
- **[R10 and R11](../../test-performance-standards.md#r10-cheap-seams), 1–4.** Setup/body/teardown starts are 0/1/0 for V-1, 0/0/0 for each R-1 including the native junction. One Windows apphost (~0.6 s spawn) or one Unix dotnet hosting the DLL (within 3 s startup). Missing CLI resolution stops before spawn. No PTY, shell, Git or provider descendants. One startup per run is the subject. Seed one ledger, one terminal manifest and one override file directly. No shared infrastructure to recreate.
- **5–8.** Await listening, the two HTTP results and process exit. No product clock, sleep or speed assertion. Use the provisional 10 s readiness/HTTP budget and existing 15 s shutdown cap. Keep R-1 in process under 1 s each. Share admitted paths and captured results. One component walk per path and one comparison of each tiny tree, linear in depth and bytes. No command-string oracle or missing process seam.
- **9–12.** Private roots, ports and child environments permit independent cases. Keep the assembly-local width-one limiter for the real child. The single class shares one build per SHA, at most one cold build, saving three 90 s builds per pass (9 min over both) against separate builds per method. The SessionRunner test project references SessionRunner, CustodyTestChild and FakeLlmApi. Record the project graph and S1 linked consumers with the Integration roster. Wider launcher and downstream builds stay outside CP-1.
- Retain test, host/load, OS, SHA, group, slot, build, discovery, wall and teardown timings with the receipts. Use existing TestTiming labels or TestTrace spans for file work, spawn, readiness, each HTTP call, exit and drain. Bound asynchronous calls with cancellation and preserve cleanup on failure. Report unmeasured phases as unknown and remainder separately. New methods, forced rebuilds and Windows timings are provisional. Refine on the first five comparable green receipts per OS under CARD-2676.
