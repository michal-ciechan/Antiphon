# CARD-2678 | Admit disjoint volumes in the Linux disk census

Antiphon board, revision 3, 2026-12-23. Base `ae8d1757b6614bcae0be48ec56564143c3e6763f` includes the [native investigation](../../investigations/2026-12-23-card-2678-disk-census-default-run-refuses-on-the-server2-mount-layout.md). CARD-2269 landed at `4e25b71ac1f71ab86e4dd52840ddc343e7c2bda8`, the last change to the three scoped files.

**Success means reaching the bounded walk on the observed layout.** A complete fixture must account for its bytes exactly once. A live walk can still encounter unknown names, unreadable content or a cap and legitimately return 1. Live totals and completeness remain unknown.

## Ground truth

| Card assumption | What the checkout and native evidence show | Consequence |
|---|---|---|
| Default and explicit roots should measure the same populations. | `scripts/lib/Antiphon.Scripts/DiskCensusCommand.cs:26-35,79-80` uses `/work` and `/tmp`. `DiskCensus.cs:109-112,194-201` checks temp against seven children of work, then rejects a mount exactly at temp. Both invocations stopped with `cause=mount`. | Work is a container for populations. Only temp and present evidence directories are measured. |
| Avoiding the mount point might suffice. | `DirectoryRoot` tracks the last mount along each path. At `DiskCensus.cs:204-227` any same-device pair under different mounts fails even with different inodes. `/tmp/.dotnet` produced seven overlap refusals. | Fix both decisions together. Removing just the first check still measures zero bytes. |
| Device 253:0 means the trees may overlap. | `LinuxDiskCensusIo` (lines 165-206) has drive names and no-follow device/inode, without filesystem roots. Mountinfo fields 3–5 show the same device and two separate volume directories ending in `_work/_data` and `_runner-tmp/_data`, mounted at `/work` and `/tmp`. | A bind of an ancestor also gives distinct mount IDs and can give distinct population inodes. Compare the directories exposed by those mounts. |
| Existing tests protect the refusal. | `Card2269DiskCensusCommandTests.cs:311-325,435-469,517-530,634-705` covers aliases, nesting, unknown mount flags and plain siblings. Review CP-5 passed 14/14 with no positive volume pair. Native Debug equality refused and private siblings gave 3 + 7 bytes. | Keep these assertions and add independent successes for the two failure sites. |
| The failed defaults leave usage unknown. | Admission precedes every list. `DiskCensusCommand.Execute:100-117` withholds all stdout on any incomplete result. All five native calls omitted proof and had empty stdout, including the private success. | Check report, exit, totals and calls independently of stdout. |

## Decisions

**D-1. Supplement the existing mount flags once at admission.** Keep `lstat`, the cached drive-name set for boundary detection (including same-device binds) and the existing component cache. Drive names cannot supply filesystem roots. Add `IEnumerable<string> ReadMountInfo()` to the internal `DiskCensusIo` seam. The Linux adapter streams `/proc/self/mountinfo`. Feed the same small parser raw lines from the fake. Keep Linux parsing beside the adapter in `DiskCensusCommand.cs` and the admission decision in `DiskCensus.Classify`. Only the adapter and this test double implement the seam. No new service, shell command, dependency or public contract.

Read the supplemental file at most once per classification when temp itself is a mount or the same device spans different containing mounts. Resolve both required mount points in one pass. Keep the ordinary same-mount path cheap. The drive flags still protect descent even when a mount lacks usable root metadata. Put inventory I/O under the existing admission exception handling, including deferring the constructor's drive read until first use. An I/O failure must reach the incomplete report. Do not retry or substitute a guessed path.

- Split mountinfo fields before decoding. Use the exact, deepest component mount identified along each path, including an explicit `/` record where applicable. Match decoded field 5 to that point and field 3 to the observed Linux `st_dev` major/minor (e.g. raw 64768 is 253:0). Field 4 is the absolute directory within that filesystem. Mount ID, source name and volume-name patterns cannot prove disjointness.
- Decode mountinfo path escapes once (including `\040` and `\134`). Reject ambiguous or unsafe needed data, including duplicate/stacked matches, malformed escapes, controls, noncanonical paths, missing records, device disagreement or a conflicting deeper mount. Never treat an unreadable or unparseable inventory as empty. Never open, resolve on the host or print the backing names. Keep only the needed mappings. No per-entry mountinfo scans.

**D-2. Compare measured directories in filesystem coordinates.** Keep the visible, ordinal, component-boundary equality/ancestry test in both directions before any listing. Keep directory-only component checks, nonzero population inodes and the single set of `(Device, Inode)` across temp and every present evidence root. An identity collision always vetoes, even if a mapping claims separation.

1. Replace the unconditional `tempMount == temp` refusal with a requirement for a valid mapping at that point. A missing or ambiguous mounted-temp mapping still gives `mount`. A separately mounted temp on another device also needs that mapping. Distinct devices need no backing-path comparison.
2. For the same device under different mounts, replace the blanket veto with a comparison of the two projected **population** paths. Project by appending the component suffix below field 5 to field 4, with one separator. An exact mount has empty suffix. Handle `/` as ancestor of every absolute path. Project work once, then append each present evidence name. Reuse the component-aware overlap predicate for equality and either direction of nesting. A missing comparison proof or overlap gives `overlapping_populations` for the affected root. Keep the existing `IOException` / `UnauthorizedAccessException` reports for read failures.
3. For example, `/tmp/sub` on a bind of `/data/work/debug-evidence` projects to `/data/work/debug-evidence/sub` and overlaps Debug even with a different inode. A bind of `/data/work/debug-evidence-other` is a sibling. Comparing only the two mount roots, comparing raw string prefixes or trusting different inodes would misclassify these cases. The projection is for comparison only. Walk and match proof using the original paths.

**D-3. Preserve the traversal boundary.** Allow the explicit temp starting point and a separate work mount. Keep refusing an individually mounted or device-changing evidence child under work (`DiskCensus.cs:215-216`). It would cross a boundary below the selected work root and require broadening the evidence policy. A missing optional child stays empty. Finish all admission before any `ListChildren` or holder probe. Invalid, linked or unreadable roots, aliases and overlap mean exit 1, `complete=false`, zero total bytes and zero stdout bytes.

Leave `ConsiderPopulation`, `Tree.Visit`, eligibility, proof, holder logic and writers intact. Links and bind/device crossings inside a candidate still refuse that candidate without descent. They can coexist with a complete run and a safe sibling. Preserve 100,000 raw and 10,000 matching direct children per population, 100,000 walked entries per candidate and depth 16. Debug and retained remain report-only. No delete, move, retention call or new write. The caller's optional report file remains the only census output file.

**D-4. Ship through the checkout.** `Program.cs:395` dispatches to this [cached CLI](../../testing-and-build.md#the-cli-entry-cached-launcher). Its input identity includes both files. Use the updated checkout on the next invocation. No server restart, runner image rollout, retention change or disk-pressure configuration change. Reject a host-specific exception or a privileged mount experiment.

## Slices and witnesses

### S1. Commit the failing witnesses first

Change only `tests/Antiphon.Tests.Scripts/Scripts/Card2269DiskCensusCommandTests.cs`. Extend `Run` with an optional work root and `CensusIo` with configurable device, inode, exact mount flags and a raw line source. The fake can declare `ReadMountInfo()` before the interface does. The old classifier ignores it and sees the existing flags and identities. This keeps the tests-only commit compilable without a stub or a second implementation of the proof. Use fresh worlds, the fixed clock, recorded calls/probes, separate writers and unchanged before/after snapshots including the new fixture data.

Add six ordinary `[Test]` methods. Use internal case loops with labelled assertions and fresh fixtures. Each admission veto uses `RefusedBeforeTraversal` with the affected population and cause. Pair refusal cases with an admitted control differing in the decisive fact. Preserve the existing two argument cases and all earlier assertions.

| ID and proposed method | Witness and decisive observation |
|---|---|
| V-1 `C2678_mounted_defaults` | Supply the two recorded mount mappings and device 253:0 throughout the mounted trees, unique inodes, all seven children, a fresh 3-byte temp clone and a 7-byte Debug task. No proof. Require exit 0, `complete=true`, eight population summaries and one list per root, `too_young`, `report_only`, total 10, no probes or stdout. Old result is `mount`. Include a valid different-device temp control. |
| V-2 `C2678_mounted_descendant` | Move temp below its mount as in `/tmp/.dotnet`. Keep all seven work children and exact bytes. Old result is seven overlap refusals. Include a non-default mount pair with an escaped space/backslash, a deeper mount and a prefix sibling. Require the same successful accounting. |
| R-1 `C2678_backing_overlap` | With distinct visible paths and mount IDs, arrange equal backing paths, then nesting in each direction with distinct inodes. Hold the two field 4 values fixed and change the suffix from a sibling to a descendant. Include a filesystem root at `/`, a same-inode alias despite disjoint-looking mappings, and two evidence aliases. Require `overlapping_populations` before the walk on each conflict. The old exact-mount veto masks the real cause. |
| R-2 `C2678_mount_uncertainty` | Starting from the admitted pair, independently drop a needed record on each side, duplicate a point, mismatch the device, supply invalid root/escape data, or throw during enumeration. Assert D-1/D-2 causes and no partial output. Exercise the unproved below-mount case too. A read fault must surface as an I/O refusal. |
| R-3 `C2678_population_guards` | With valid volume evidence, vary only the bad root. Cover visible equality and both nesting directions including Debug/retained, a symlink ancestor or leaf, zero inode, non-directory, unreadable root and a mounted or device-changing evidence directory. Pin the exact offending population and cause. A missing optional directory alone succeeds. |
| R-4 `C2678_walk_boundaries` | In the admitted volume pair place a symlink back to an ancestor, a same-device bind back to it or a different-device child beside a proved old clear sibling. Require `refused:symlink` or `refused:mount`, no listing through the offending entry, no second visit to the ancestor, no bytes from the blocked subtree and only the sibling probed and printed with LF. A scaled walk cap breach or late unknown blanks even that line and returns 1. |

Push S1 and run CP-1. Require assertion reds at both V sites on the unchanged product. For R cases distinguish an already-correct veto from a wrong cause, unreachable walk or failing control. Record actual failures. No deliberate weakening of a guard to manufacture red. Build errors, bad fixtures and zero discovery give no evidence.

### S2. Commit the admission fix

Implement D-1 in `scripts/lib/Antiphon.Scripts/DiskCensusCommand.cs` and the I/O seam in `scripts/lib/Antiphon.Scripts/DiskCensus.cs`. Implement D-2 and D-3 in the latter's root admission block. Remove both superseded blanket decisions. Keep the exact S1 oracles. Push and rerun CP-1 on this SHA. Require all 20 results, no skips, failures or extras. TestDesign will append the guard inventory and method-scoped controls for separate post-land Mutation.

## Existing tests affected

The [CARD-1782 lookup](../../testing-and-build.md#impacted-classes-card-1782) over the three scoped paths returned derived `Card2269DiskCensusCommandTests` and `test-fixture-cleanup` → `TestFixtureCleanupGuardTests`, with no Windows filters. Only the former changes and runs here. Leave the invariant class to rc and reconcile the final range. No migrations, public DTOs/routes, operation labels, remote script functions or statement budgets change.

## Known issues

- A mount change or a path replacement after admission can invalidate the snapshot. Concurrent activity can also change totals or yield a late incomplete walk. Under the [ownership model](../../project-context.md#threat-model-operator-decision-2026-11-29), outside replacement of owned paths is unsupported. Repeating root stats, inventory scans or hashes per entry adds complexity and cannot give an atomic snapshot. Keep normal first-time child checks.
- The [operator guide](../../docker-stack.md#runner-temp-sweep-card-1677-s2-card-2126) at lines 1506–1520 describes the old blanket refusals. Flag that paragraph for a Docs correction at landing. The card names only the three code/test paths. The synthetic byte counts establish no live usage or permission to clean up.

## Performance budget

Follow [performance standards](../../testing-and-build.md#performance-standards). Scripts / Unit, one portable class in `Antiphon.Tests.Scripts` per SHA. The project links both sources and stages `Antiphon.Scripts`, which references Nightly, LiveLane and CliLauncher. No graph change, service or slow component to split. Broader downstream consumers stay in rc.

**Measurements.** Read retained generation `report.json` files dated Dec 14–23 UTC on Debian 12, 24 cores. Take the first qualifying row per run/build in this project, clean head and verified sources for both, analyzers off, both slots granted, 1–20 passes, zero failures, skips and reruns. Rank the sum of build and driver `executedSeconds` per pair separately from their summed waits. Exclude unrelated rows' elapsed time. Seconds below use nearest ranks.

| Sample | n · load | Median pair | Build / driver / pair / wait p95 | Pair p95 run · row · SHA |
|---|---|---|---|---|
| Scripts proxy | 29 · 5.62–48.41 | 63.0 | 102.8 / 34.7 / 112.25 / 135 | `20261221-204431-f60b` CP-3 `51e7b3d6c09735eb1220af3af4a428bb5732d4e8` |
| Same class, earlier 12–14 cases, provisional | 6 · 17.96–38.72 | 52.5 | 80.3 / 20.2 / 87.15 / 90 | `20261223-024053-3bfe` CP-5 `b630d2ffc469889e5b2e215fb91bbfd34ff26f37` |

Review `20261223-060913-2159` CP-5 at `ebe49b9606b4d56615078a51ce57fc485ddca2f6` (load 22.97) ran 14/14 in 64.5 s wall, with 49.6 s build execution, 11.1 s driver and no wait. Expect about one minute per row/batch/run, two minutes across red and green before queueing. Budget **4 min per pass** (ceil 2 × 112.25 s), **8 min** across the two committed versions. Override the import defaults with a 4 min row and total execution cap, plus 5 min admission margin (ceil 2 × 135 s) under a 9 min hard wall per run. Exit 4 is a slot refusal. Any selection, batch or run expected or observed above 30 minutes goes to Debug with timings before repetition.

- Share build, discovery, host and assembly setup once per pass. No cross-SHA reuse of a verified build. Same-class observed startup / test wall / teardown upper samples are 11.63 / 0.12 / 1.11 s. Allow 12 s startup, 1 s setup, under 1 s per ordinary case, 2 s for the existing 52,667-name case and 2 s teardown. Keep driver overhead separate. No container, readiness, DB, migrations, seed, clone, web host or live runner.
- Isolated in-memory cases can run concurrently. Zero child starts per test in setup, product and teardown on Linux and Windows, no limiter change, sleeps, live mounts, HTTP, real holder or CLI. Use `FakeTimeProvider` for age. The existing source guard reads three local files. Record I/O where available under the row deadline. No new product or per-test timeout.
- Retain ignored `.antiphon/checkpoints/<run-id>/` report, logs, fresh `rows/CP-1/run.trx` and available [phase timings](../../testing-and-build.md#opt-in-per-test-phase-timing-card-1514). Record SHA, OS/load, filter, membership, per-case durations, wait, build, discovery, fixture, body, external I/O, teardown and wall separately. Mark missing spans unknown and keep remainder. New-method and Windows costs are provisional under CARD-2678/1404. Record both passes and collect up to 20 comparable ordinary successes per lane over 14 days, excluding reds from p95. Revisit at about twice measured p95. No timing-only reruns.

### Checkpoints

One closed row covers both slices. Use the **Any** lane with no runner or platform pin. The fixtures model Linux without depending on a host mount layout. `GET /api/runner-defaults` revision 2 and `GET /api/session-runners` showed eligible Linux and Windows lanes. The exact class has one declaration, 13 current methods with one two-case expansion, plus six proposed methods. No suffix alternatives. TestDesign should keep this single table with its verification section and revalidate import.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests.Scripts -> bin-c2678-census/` | census-volumes | `/*/Antiphon.Tests.Scripts/Card2269DiskCensusCommandTests/*` | V-1, V-2, R-1, R-2, R-3, R-4 | 20 executed, 0 failed | 20 | 4 |

Validate import once. Run the second command in the assigned worktree at committed S1, then again at committed S2. The table states the green target. The build label identifies the receipt. Use native warm outputs.

```sh
plan=docs/superpowers/plans/2026-12-23-card-2678-disk-census-mounted-volumes-plan.md
scripts/antiphon build-slot --label c2678-import -- scripts/antiphon checkpoints import --plan "$plan" --out .antiphon/card2678-plan-import.yaml
scripts/antiphon checkpoints run --plan "$plan" --rows CP-1 \
  --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 4m --total-timeout 4m \
  --total-timeout-override-reason "CARD-2678 single Scripts row at twice paired p95" \
  --hard-wall-timeout 9m
```

On exit 75 wait on that run to completion. Retain both tested SHAs, exact CHECKPOINT lines, slot and build provenance, first failures and actual method/argument rosters from TRX. No other ordinary builds, native census of live populations or mutation runs in Code.
