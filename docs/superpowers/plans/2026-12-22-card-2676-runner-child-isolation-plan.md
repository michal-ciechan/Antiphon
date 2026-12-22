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

### Checkpoints

Any lane, unpinned. Only the new class, no prefix collisions. Run `scripts/antiphon checkpoints run --plan <this-plan> --expected-source-sha <full-HEAD> --row-timeout 6m --total-timeout 7m --hard-wall-timeout 17m --total-timeout-override-reason CARD-2676-single-row`. Verify the four fresh TRX outcomes and expected assertion failures on red.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.SessionRunner.Tests -> bin-c2676/` | portable-isolation | `/*/Antiphon.SessionRunner.Tests/RunnerChildIsolationTests/*` | V-1, R-1 | 4 passed, 0 failed or skipped | 4 | 2 |
