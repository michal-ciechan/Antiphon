# CARD-2911 · Build before the desktop server stops

**Prioritize the Linux cutover (CARD-1744). Defer this change.** After [cutover](../../docker-stack.md#production-server-on-the-server2-host-card-1744) Compose replaces the image and the [Linux gate](../../docker-stack.md#linux-server-sha-restart-gate-card-1745) verifies it. The desktop task and watchdog stay disabled. Only rollback benefits. CARD-1744 remains in Review, blocked by CARD-1406. Confirm the restore and single-worker evidence and schedule the window first.

Ten more restarts would save about **24 minutes of outage** after one migration (9 × 158.6 s). Compile costs remain. If cutover slips, weigh the remaining restarts against maintaining two launch paths through the [Aspire upgrade](2026-12-31-card-2900-aspire-upgrade-plan.md).

## Ground truth

Master `b4e1b966b3b8c6fe73b25c0462c70ffdef8de5f5`. CARD-2911 has zero revisions. No earlier 2911 branch or patch found. The older 2907 branch `feat/card-task-5a250253` is patch-equivalent to work already on master.

| Assumption | What runs |
|---|---|
| Prebuild landed | `git log -S Build` shows `f8f904492b` added it and `fe8ec351e6` removed it. Live Windows locks cause MSB3027. A failed build can already have replaced a late-loaded DLL. No retry in place. |
| Moving the PowerShell build suffices | The shim calls `AppHostRestart.cs`. Shutdown precedes Task Scheduler → `AppHostAutostart.cs` → `DevAspire.cs` → detached `run-apphost`. Even dev `--no-build` skips only restore and npm. The wrapper stamps, builds and runs from native output. |
| Copying AppHost isolates both | Aspire 9.3 generates project paths from `Antiphon.AppHost.csproj`. `Program.cs` walks four parents for the root and uses `AddProject<Projects.Antiphon_Server>`. DCP can still start the checkout server. |
| The runner must move too | No SessionRunner project reference. `DaemonSupervisor.cs` builds after its own stop and runs the exe directly. Its own rebuild gap remains after cutover. Measure separately. Preserve 17204, detached sessions, fake gateway and external Postgres. |
| Health proves the bundle | Restart checks loaded API SHA, bounded final HEAD and client HTTP 200. `client/scripts/serve.mjs` can preview old dist after failure. The watcher retains its initial SHA. |

[One boot](../../investigations/2027-01-01-profile2-server.md) at `28b79c703d` recorded 302 s shutdown to listen, 305 s to logged health. Use the brief's 304 s user gap. Deduct 158.6 s for build. Separately, a CARD-2907 npm cache hit and CARD-2921 deferred warmup (`69ecb0873e`) might save 61.7 + 32.9 s. Lower estimates assume both savings without overlap. Neither scenario is measured.

## Decisions

**D-1. Defer by default.** If funded, migrate once after shutdown. Use independent copies. Hardlinks alias live bytes, custom MSBuild outputs are forbidden and a separate checkout needs another cold build.

**D-2. Keep Task Scheduler.** A direct child inherits the caller's PATH and dies with its Windows Job. Preserve developer `dev-aspire` and its project resource.

**D-3. Leave client preparation after stop.** Protect serving dist and node_modules. Preserve Node resolution, install reuse, mode switching, preview, proxy and Storybook.

**D-4. Keep current, previous verified and one candidate.** Require explicit rollback because migrations can make automatic downgrade unsafe.

## Slices if approved

**S1 · Isolate both processes after stop (about 304 or 209 s plus copy, CP-1 and CP-2).** In `scripts/lib/Antiphon.Nightly/`, share `AppHostRelease.cs` between restart and logon via `AppHostAutostart.cs` and `DevAspire.cs`. Build the AppHost graph once under a slot with `-p:SourceRevisionId=<HEAD>`. Copy both native runtime trees separately to ignored `.antiphon/apphost/<sha>-<nonce>/{host,server}`. Include executables, dependencies, runtime configs, native assets, shipped overlay and portable PDBs. Exclude local secrets and logs. Verify both assembly stamps and required files before marking ready.

The detached wrapper runs the copied host exe at Normal with the existing HTTP profile environment, dashboard URLs and explicit checkout root. Keep the build reference in the csproj. In `Antiphon.AppHost/Program.cs`, scheduled production uses `AddExecutable` for the copied Server exe. Keep both canonical project working directories for configuration and logs. Share endpoint, Development, connection, broker, runner, PTY, telemetry and client discovery/wait wiring. Preserve DCP/dashboard discovery, workspace roots, PID and lock paths. Record both process identities on verified launch, including cold logon.

**S2 · Prepare before stop (about 145 or 51 s, CP-3 and CP-4).** After task, worktree, phone-home, lock and SHA admission, `AppHostRestart.cs` uses `AppHostPlatform.cs` to match both image paths and process starts to one verified release. A known legacy stack or cold start uses S1. Refuse ambiguous live ownership. Stop-only and preview bypass preparation.

Under the restart lock, stage before POST, kill or log rotation. Log generation, SHA, bytes and timings separately. Slot, build, space, copy or identity failure leaves the old stack serving (zero outage). Bound preparation within lock freshness. Reject HEAD drift before shutdown because the canonical checkout can advance during build. Stage an atomic request containing release ID, SHA and restart-lock PID/timestamp. Arm only after ports clear. `schtasks /Run` carries no payload. Autostart consumes once under the launch lock. Reject incomplete, stale or mismatched requests. Skip restore and build for prepared launches.

Preserve graceful then forced cleanup, fresh PID, dashboard, health, API SHA, bounded final HEAD and exit 3 refusal, 4 DCP timeout and 5 unverified identity. Keep the lock on 4/5 or uncertain launch. In `client/vite.config.ts` stamp built HTML from the same `gitSha()` as `__ANTIPHON_SHA__`. Require client 200 and matching built revision before promoting a candidate. Keep the dev probe. Verify `land-v2` at activation.

**Rollback.** Update [the runbook](../../apphost-runbook.md). Follow CARD-1744 rollback if Linux is active. Confirm schema compatibility and restore the matching checkout. In S2, `restart-apphost --reuse-release <id>` accepts only the retained previous ID matching HEAD, follows the same gates and rebuilds its client. Pre-migration reversal uses the old stop-first path.

## Known issues

Admit exact owned directories once, rejecting links and escapes. Refuse insufficient space for native growth, one full copy and host headroom. Measure peak/free GiB before enabling S2. Under lock, `AppHostRelease` clears idle abandoned attempts before staging and prunes superseded copies after promotion. Skip retained, pending, linked, session-referenced and unknown files. Report blocked cleanup. Outside changes after admission are unsupported and can mix bytes.

## Performance budget

[Standards](../../testing-and-build.md#performance-standards). CP-1/4 (Nightly) use private `AppHostWorld` files and clock for waits. New cases under 1 s, zero children on either OS. Keep loopback coverage. [Scripts proxy](2026-12-22-card-2153-test-project-dependencies-plan.md#performance-budget) on Linux, n=11, load 12–36, tail `a822398c3b`, build plus row p95 111.4 s. Allow 4 min. Other limits provisionally double estimates until five comparable receipts give nearest-rank p95. One build per project/SHA/lane, one test host per filter. CP-3 shares install and TS/lint (150 s), one Vitest file (30 s), one Git call per config load. CP-2 needs one DCP launch. Allow 210 s compile and 30 s to start, exercise and stop two disposable Windows exe fixtures. Use assembly-local process limiter. CP-5/6 allow 1 min compile each plus 60/120 s in-process scans. No DB, migration, clone or container setup.

Keep ignored checkpoint TRX and timings by SHA, host/load, case and group. Separate slot, build, discovery, setup, IO, HTTP, child starts, body and cleanup. Record unknowns. Budget green Linux 20 min and Windows 4 min separately, excluding slot waits and index regeneration. Debug any run over 30 min. Wait in ≤5 min steps.

### Checkpoints

For TestDesign. Linux except CP-2 Windows. Add `AppHostReleaseWindowsTests` and `AppHostReleaseTests` under `tests/Antiphon.Tests.Scripts/Scripts/`. Commit and push failing behavioral tests before fixes. Run affected direct rows red then green, serially with `checkpoints run --rows … --expected-source-sha <HEAD>` and this plan. Rows acquire slots. Before final rows run `scripts/antiphon build-slot --label index -- scripts/antiphon regenerate-derived-impact-index` and commit any delta. Require full fresh rosters with zero failures or skips. CP-7 runs once with analyzers on.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | TimeoutMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---|---|---|---|---|
| CP-1 | S1 | tests/Antiphon.Desktop.Tests | launch | `/*/*/(DevAspireTests*)\|(AppHostWatchdogTests*)/*` | Cold launch, dev unchanged | all pass | 42 | 2 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-3 | S2 | n/a | client | `scripts/antiphon test-client --lint-path client/vite.config.ts src/viteProxyConfig.test.ts` | HTML and JS agree, proxies | 7 pass | n/a | 3 | 6 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-5 | S2 | tests/Antiphon.Tests.Invariants | guards | `/*/*/(AppHostBrokerSourceGuardTests*)\|(CustomBuildOutputGuardTests*)\|(DerivedImpactIndexInvariantTests*)\|(DockerStackDocumentationTests*)\|(StandingPipelinePolicyDocumentationTests*)/*` | RepositoryInvariant | all pass | 79 | 2 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-6 | S2 | tests/Antiphon.Tests.Release | selection | `/*/*/IncrementalSelectionSoundnessInvariantTests/*` | RepositoryInvariant | both pass | 2 | 3 | 6 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-7 | S2 | n/a | solution | `dotnet build Antiphon.sln -p:RunAnalyzers=true -maxcpucount:$ANTIPHON_BUILD_SLOT_MAXCPUCOUNT -nodeReuse:false` | Full graph | exit 0 | n/a | 8 | 16 | true | TUNIT_DISABLE_JSON_REPORT=true |

### Pending checkpoints for the proposed AppHost release tests

Move CP-2 and CP-4 into the Checkpoints table when TestDesign adds their test classes. Both rows are required before rollout.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | TimeoutMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---|---|---|---|---|
| CP-2 | S1 | tests/Antiphon.Tests.Scripts | native | `/*/*/AppHostReleaseWindowsTests/*` | A stays locked and loads A after B builds | all pass | 1 | 4 | 8 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-4 | S2 | tests/Antiphon.Tests.Scripts | switch | `/*/*/(AppHostRestartTests*)\|(AppHostRestartTaskHandoffTests*)\|(AppHostReleaseTests*)/*` | Order, failed prep, stale handoff/client, rollback, pruning | all pass | 49 | 2 | 4 | true | TUNIT_DISABLE_JSON_REPORT=true |

**Existing tests affected**

[CARD-1782](../../../tests/impacted-classes.json) selects `apphost-graceful-stop` and `nightly-live-lane`. Recompute on the actual diff for rc. No migration, public API, operation label, remote script or statement budget change. No existing Windows filter surfaced.

Before rollout allow 15 min in one isolated Windows guest with private DB, broker and runner. Bootstrap A, fail B while A serves, switch successfully, close caller Job, verify both image paths, dashboard, API and client SHAs, runner and detached child survival, then roll back. Record shutdown to listen, health and client ready separately. Never exercise the production task in tests.
