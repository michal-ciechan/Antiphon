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

## Verification design

### Inspection

| Bodies read at the Plan tip | Boundary and coverage |
|---|---|
| `DiskCensusCommand.cs:31–117,165–227` and `Program.cs:394–395` | V-1/V-2 supply the default values or explicit paths to Execute. R-2 covers inventory failure, R-4 the final stdout gate. Inspect lazy drive discovery, lstat fields and the mountinfo stream in Review. Execute bypasses native acquisition and argv. |
| `DiskCensus.cs:142–236` and `238–374` | DirectoryRoot and Classify admit the whole set before enumeration (V-1/V-2, R-1–R-3). ConsiderPopulation and Tree.Visit make the independent decisions inside the walk (R-4). |
| All 13 tests in `Card2269DiskCensusCommandTests.cs`, especially 327–381, 407–469 and 472–564, plus Run, Veto, RefusedBeforeTraversal and CensusIo | Keep the existing limit, alias, missing proof, holder, report-only and late failure oracles. Run already checks raw stdout on exit 1 before returning to the test. The two overlap arguments are Debug and retained. |
| `Antiphon.Tests.Scripts.csproj:29–63` and `DelegateScriptRunner.RepoRoot` | The Unit assembly compiles both census files. The existing source check walks up to the solution and reads three files. No script execution. |

### Delivery inventory

Zero new or changed asynchronous deliveries. Execute returns the exit code and writes to the two caller-owned writers synchronously. There is no queue, persistence, recovery or session input. The in-memory tree, raw mountinfo lines, fixed clock and recorded holder delegate replace host I/O, time and the probe process. Use the production parser, classifier and writer.

### Proves it works now

Use six unparameterized Unit methods in the existing class. For each labelled case build fresh state directly, including all ancestors. Supply complete mountinfo lines by extending the [recorded fields](../../investigations/2026-12-23-card-2678-disk-census-default-run-refuses-on-the-server2-mount-layout.md#native-evidence) with e.g. `rw,relatime - ext4 /dev/example rw`. Use raw device 64768 for 253:0 down to files, UID 1654 and distinct positive directory inodes unless varied. Existing File defaults to device 0, Alias clears the mount flag and Mount replaces the inode. Preserve all unrelated fields when changing one fact. Snapshot inputs including raw records and fault configuration without consuming a lazy stream. Keep call and probe logs separate.

| ID | Method through Run → Execute | Fixture, first assertion and result |
|---|---|---|
| V-1 | `Card2269DiskCensusCommandTests.C2678_mounted_defaults` | Start with the recorded /work and /tmp pair. Require exit 0 first. Reinstating the unconditional exact-temp veto gives 1 with /tmp cause=mount. Repeat with a mapped temp on 8:1 (raw 2049), even reusing a work population's inode number across devices. |
| V-2 | `Card2269DiskCensusCommandTests.C2678_mounted_descendant` | Start with /tmp/.dotnet. Require exit 0 first. Reinstating the same-device different-mount veto gives 1 and seven overlap rows. Also admit the escaped deeper mount below. |

For both, require complete=true, **one list and one summary for each of eight visible populations**, a 3-byte fresh clone refused as too_young, a 7-byte 49-hour Debug task refused as report_only, six empty roots and total bytes=10. Check the visible temp list count first after exit. Omit proof. Expect no probes, empty stdout and no backing names in calls or output. Observe one mountinfo enumeration for the pair. Include a plain same-mount sibling control with no inventory read.

For the second V-2 layout, map /w to /data/work. Encode a shallow point as `/bay\0401` backed by /data/work/debug-evidence and its deeper point as `/bay\0401/temp\134040` backed by /data/work/debug-evidence-other. Flag both. Put temp one component below the inner point, whose decoded last component is the literal `temp\040`. Taking the outer mapping places temp inside Debug. Decoding twice loses the inner point. A bare prefix comparison rejects the safe sibling.

### Guards the regression

Use the same seam. For each admission fault keep a passing neighbour with just the decisive fact repaired. Call RefusedBeforeTraversal with the full `incomplete population=<population> cause=<cause>` line, check the offending set, exit 1, complete=false, zero total, empty raw stdout and **no lists or probes**. A different veto cannot stand in for the intended one. Order the cases as below so the first failing assertion is reproducible.

| ID | Method | Cases and decisive observations |
|---|---|---|
| R-1 | `Card2269DiskCensusCommandTests.C2678_backing_overlap` | Start with disjoint mappings and make temp alias Debug, then retained alias Debug. Expect overlapping_populations at Debug and retained respectively. For projection alone keep distinct identities and only Debug present. Map /work to /data/work and /tmp to /data. Vary temp below /tmp/work between debug-evidence-other (pass), debug-evidence (equal) and debug-evidence/sub (inside). Also expose / as the backing root of exact temp, then a proper non-root ancestor. Each conflict names the visible Debug path. Repeat equality with work at /vol/work on /vol → /data. Separately map /work to `/data/my\040work` and use temp `/tmp/my work/debug-evidence` to require field 4 decoding. |
| R-2 | `Card2269DiskCensusCommandTests.C2678_mount_uncertainty` | A missing exact temp record, including on 8:1 with only a prefix neighbour, gives /tmp cause=mount. Independently duplicate the point with a second ID after both valid records, mismatch field 3, or corrupt a needed root with a relative path, double slash, dot segment, bad escape or escaped control. Expect the same veto. With only Debug present, drop work's mapping, omit the explicit / record for an unmounted work path, or drop temp's containing record below /tmp. A deeper unflagged point on the latter path also conflicts with the observed mount. Each missing comparison gives Debug cause=overlapping_populations. Throw IOException after yielding both valid lines and UnauthorizedAccessException on first read. Expect roots with the exact exception type. |
| R-3 | `Card2269DiskCensusCommandTests.C2678_population_guards` | First use visible temp equal to Debug, below retained and above the populations at /work. Require temp cause=overlapping_populations even if identity would also veto. With disjoint volumes a linked ancestor of a valid temp leaf or zero temp inode gives temp cause=invalid_root. A linked work leaf or a file there gives work cause=invalid_root. A linked, non-directory or zero-inode retained root gives invalid_root at its path. A flagged same-device bind or unflagged device change gives mount there. Stat failure gives roots cause=IOException. Missing retained alone succeeds. For these late faults use a proved, clear 49-hour 3-byte temp candidate and empty peers. |
| R-4 | `Card2269DiskCensusCommandTests.C2678_walk_boundaries` | See the three walk cases below. A resumed blanket refusal prevents even the first sibling from reaching its probe. |

1. List a proved, clear 49-hour 3-byte clone first, then a proved candidate whose only child is a link back to that candidate, a same-device bind back to it or a directory on another device without a mount flag. Give the bind its ancestor's inode and provide a finite 11-byte sentinel behind the blocked entry. Keep other evidence empty. Require exit 0, complete=true, no list through that entry or stat of its payload, one visit to the ancestor, refused:symlink or refused:mount with zero candidate bytes, total 3 and exactly the first visible path probed and printed with one LF. Removing the hazard must let the ordinary directory through.
2. Keep the first sibling at two entries including its root. Give the second two ordinary old files under a walk cap of two, all other limits slack. Require walk count=3 cap=2 at that path.
3. Replace the second candidate with antiphon-new. Require cause=unclassified. For both late failures prove the first path already has an eligible verdict and clear probe, then use Veto for complete=false, exit 1, zero stdout bytes and the specific cause. This distinguishes suppression from an empty eligible set.

### Guard inventory

Count the decision once where cases share a predicate. The PC number in each row owns that guard alone. The two original blanket vetoes are the S1 defects, never safety requirements.

| Guard | Plan and invariant | Control |
|---|---|---|
| G-1 | D-2 · One device/inode set includes temp and every present population | PC-1 |
| G-2 | D-2 · Visible equality or ancestry in either direction vetoes first | PC-2 |
| G-3 | D-2 · Equal projected populations veto even with distinct inodes | PC-3 |
| G-4 | D-2 · A projected temp below evidence vetoes | PC-4 |
| G-5 | D-2 · A projected temp above evidence vetoes, including / | PC-5 |
| G-6 | D-2 · Projection retains the population suffix below the mount | PC-6 |
| G-7 | D-1 · Resolve the exact deepest containing point | PC-7 |
| G-8 | D-1 · Split fields first and decode path escapes once | PC-8 |
| G-9 | D-2 · An exact temp mount needs proof even across devices | PC-9 |
| G-10 | D-2 · Distinct mounts on one device need both mappings | PC-10 |
| G-11 | D-1 · Stacked matches are ambiguous | PC-11 |
| G-12 | D-1 · A conflicting deeper record invalidates the mapping | PC-12 |
| G-13 | D-1 · Field 3 must match the observed device | PC-13 |
| G-14 | D-1 · Needed roots must be absolute and canonical | PC-14 |
| G-15 | D-1 · Malformed path escapes invalidate proof | PC-15 |
| G-16 | D-1 · Decoded controls invalidate proof | PC-16 |
| G-17 | D-1/D-3 · Admission I/O faults produce incomplete reports even after partial reads | PC-17 |
| G-18 | D-2/D-3 · Root components must be directories without following links | PC-18 |
| G-19 | D-2 · Temp has a known inode | PC-19 |
| G-20 | D-3 · Only absent evidence can be skipped as empty | PC-20 |
| G-21 | D-2 · A present evidence directory has a known inode | PC-21 |
| G-22 | D-3 · Evidence roots cannot cross a bind or device boundary | PC-22 |
| G-23 | D-3 · Whole-set admission precedes any walk or probe | PC-23 |
| G-24 | D-3 · Walk refuses links without following them | PC-24 |
| G-25 | D-3 · Walk refuses mount and device crossings before descent | PC-25 |
| G-26 | D-3 · Exhausting the walk budget cannot truncate to success | PC-26 |
| G-27 | D-3 · A late unknown makes the census incomplete | PC-27 |
| G-28 | D-3 · Incompleteness suppresses even previously eligible paths | PC-28 |
| G-29 | D-3 · Debug and retained remain report-only | PC-29 |
| G-30 | D-1/D-2 · Backing paths are comparison data only. Walk, proof and output use visible paths | PC-30 |

### Positive controls

**30 guards, 30 mapped, 0 missing, 0 duplicate PC maps.** Each recipe has one variant `v1`, one case within the selected method and one production defect. All are **binding required after Code**, currently `higher-tier-required` for `binding-missing`. Bind [literal payloads](../../mechanical-pc-contract.md), source identities, selectors, assertion order and outcomes at the confirmed landing. Reconcile any split guard before execution. No fixture edits.

Use Execute → Classify for every case. Apply the defect only at the named site in DiskCensus.cs, except parser edits in DiskCensusCommand.cs and the Execute writer. Keep every other predicate valid in the target case. **False → true** below means Veto's first complete=false assertion instead reads complete=true. A cause change is specified separately when an independent refusal survives.

| PC | Compiling defect and reachable case | Detecting filter | Expected red |
|---|---|---|---|
| PC-1 | Disregard a failed identity insertion when the two mappings are disjoint. Temp and Debug share an inode on 253:0. | `/*/*/Card2269DiskCensusCommandTests/C2678_backing_overlap` | Alias, false → true. |
| PC-2 | Skip only the visible overlap check. Equal temp and Debug still collide by identity on the same mount. | `/*/*/Card2269DiskCensusCommandTests/C2678_population_guards` | Missing population=temp cause=overlapping_populations. The veto instead names /work/debug-evidence. |
| PC-3 | Remove equality from the projected overlap test, keeping strict ancestry. The equal projections have different visible paths and inodes. | `/*/*/Card2269DiskCensusCommandTests/C2678_backing_overlap` | Equal projections, false → true. |
| PC-4 | Drop only the strict temp-below-evidence arm. Keep equality. Use debug-evidence/sub. | `/*/*/Card2269DiskCensusCommandTests/C2678_backing_overlap` | Descendant, false → true. |
| PC-5 | Build the ancestor prefix by always appending a slash. The projected temp / now requires a double slash. | `/*/*/Card2269DiskCensusCommandTests/C2678_backing_overlap` | Filesystem root, false → true. |
| PC-6 | Append Debug directly to work's field 4, losing work below /vol. Earlier exact-work cases keep their empty suffix. | `/*/*/Card2269DiskCensusCommandTests/C2678_backing_overlap` | Below-mount equality, false → true. |
| PC-7 | Keep the first containing mount in DirectoryRoot. The shallow `/bay 1` mapping conflicts with the inner record or projects inside Debug. | `/*/*/Card2269DiskCensusCommandTests/C2678_mounted_descendant` | Deeper pair exit 0 → 1. |
| PC-8 | Decode field 5 a second time. The literal backslash followed by 040 becomes a space and loses the exact match. | `/*/*/Card2269DiskCensusCommandTests/C2678_mounted_descendant` | Escaped pair exit 0 → 1. |
| PC-9 | Waive exact-temp mapping when devices differ. Omit /tmp on 8:1, leaving /tmp-other. No same-device comparison applies. | `/*/*/Card2269DiskCensusCommandTests/C2678_mount_uncertainty` | Unmapped separate device, false → true. |
| PC-10 | Treat an unresolved work mapping as disjoint. Keep /tmp fully proved, same device and only Debug present. | `/*/*/Card2269DiskCensusCommandTests/C2678_mount_uncertainty` | Missing work, false → true. |
| PC-11 | Keep the first matching record on duplicate. The first pair is valid and disjoint. | `/*/*/Card2269DiskCensusCommandTests/C2678_mount_uncertainty` | Stacked /tmp, false → true. |
| PC-12 | Ignore a deeper unflagged record on /tmp/sub/leaf. The flagged /tmp alone gives a safe projection. | `/*/*/Card2269DiskCensusCommandTests/C2678_mount_uncertainty` | Conflicting /tmp/sub, false → true. |
| PC-13 | Match by point alone after parsing field 3. Change only /tmp's major from 253 to 252 in the record. | `/*/*/Card2269DiskCensusCommandTests/C2678_mount_uncertainty` | Device mismatch, false → true. |
| PC-14 | Accept a dot component in an absolute backing root. Use /other/./tmp with no escapes or alias. | `/*/*/Card2269DiskCensusCommandTests/C2678_mount_uncertainty` | Dot segment, false → true. |
| PC-15 | Copy an unknown escape literally. Use the otherwise safe root `/other/a\04x`. | `/*/*/Card2269DiskCensusCommandTests/C2678_mount_uncertainty` | Invalid escape, false → true. |
| PC-16 | Admit an escaped tab as ordinary path text. Use `/other/a\011b`, with no other invalid components. | `/*/*/Card2269DiskCensusCommandTests/C2678_mount_uncertainty` | Control, false → true. |
| PC-17 | In the admission catch skip Incomplete for IOException. Fault on the next iterator step after both good mappings. | `/*/*/Card2269DiskCensusCommandTests/C2678_mount_uncertainty` | Late read fault, false → true. |
| PC-18 | Permit a symlink as an intermediate DirectoryRoot component. Place it above a valid mounted temp leaf so the fake can still stat the leaf. | `/*/*/Card2269DiskCensusCommandTests/C2678_population_guards` | Linked ancestor, false → true. |
| PC-19 | Accept any non-null temp directory regardless of inode. Preserve its device and valid mapping. | `/*/*/Card2269DiskCensusCommandTests/C2678_population_guards` | Zero temp inode, false → true. |
| PC-20 | Skip a symlink at the optional-root absence branch. The other roots are valid. | `/*/*/Card2269DiskCensusCommandTests/C2678_population_guards` | Linked retained, false → true. |
| PC-21 | Drop the evidence zero-inode check. Retained is a plain directory on work's device with the sole zero. | `/*/*/Card2269DiskCensusCommandTests/C2678_population_guards` | Unknown retained identity, false → true. |
| PC-22 | Require both a mount flag and a device change at evidence admission. Retained is flagged with a distinct inode on the same device. | `/*/*/Card2269DiskCensusCommandTests/C2678_population_guards` | Mounted retained, false → true. |
| PC-23 | Run the population block despite incomplete evidence admission. Let linked retained fail last, after admitting temp. | `/*/*/Card2269DiskCensusCommandTests/C2678_population_guards` | RefusedBeforeTraversal expects total bytes=0, observes 3. Exit 1 and empty stdout survive. |
| PC-24 | In Visit enumerate the recorded symlink target once while retaining the refusal. The target is the candidate just listed. | `/*/*/Card2269DiskCensusCommandTests/C2678_walk_boundaries` | Ancestor list count 1 → 2. |
| PC-25 | Require both mount indicators in Visit. The same-device bind alone exposes the finite sentinel, with spare budget and matching UID. | `/*/*/Card2269DiskCensusCommandTests/C2678_walk_boundaries` | Forbidden child list count 0 → 1. |
| PC-26 | Permit one extra walked entry. The second tree has exactly three entries and proof. | `/*/*/Card2269DiskCensusCommandTests/C2678_walk_boundaries` | Walk +1, false → true. |
| PC-27 | Skip Incomplete only for an unclassified temp name. The earlier clone is eligible and the cap is slack. | `/*/*/Card2269DiskCensusCommandTests/C2678_walk_boundaries` | Late unknown, false → true. |
| PC-28 | Emit eligible paths even when Complete is false. The cap case has already queued the first path. | `/*/*/Card2269DiskCensusCommandTests/C2678_walk_boundaries` | Run's exit-1 stdout length 0 → positive before Veto. |
| PC-29 | Mark only retained report-only. The old Debug payload has no owner proof. | `/*/*/Card2269DiskCensusCommandTests/C2678_mounted_defaults` | Debug refused:report_only becomes refused:owner_unproven. |
| PC-30 | Use the projected temp as the path passed to ConsiderPopulation for the admitted default pair. The fake has no children at that backing name. | `/*/*/Card2269DiskCensusCommandTests/C2678_mounted_defaults` | Visible /tmp list count 1 → 0 with exit still 0. |

Code runs ordinary V/R. Review judges the evidence and pending recipes before land. Post-land SourceLanding Mutation runs **all 30** separately on the bound snapshot with [method-only checkpoints](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451). Use the CP-1 project, each literal filter and Min 1. Force a baseline build and green run, break and rebuild for the named red, restore exact bytes and rebuild for green. Require exits 0/1/0, one executed each time, passed 1/0/1, failed 0/1/0, zero skips and no companions. Setup, compile, selector or unintended failures give no red credit. Use local inherited children only. Await each phase. Retain per-attempt fresh reports, TRX, build and loaded output identities, logs, hashes and restoration evidence outside the snapshot. Never commit or push from it.

### Out of scope

- No privileged mount, native adapter execution, live usage estimate, cleanup authority, retention or pressure change. Inspect D-1's deferred drive read inside admission and the raw /proc/self/mountinfo wiring in Review. R-2 exercises the error boundary through the fake. Rechecking owned paths after admission adds complexity under CARD-2590. The race remains documented above.

### Operator guide and activation

**Land the [operator guide correction](../../docker-stack.md#runner-temp-sweep-card-1677-s2-card-2126) with the change** through the accompanying Docs edit. Replace both blanket refusals with the proof requirement and distinguish explicit temp admission from mounted evidence and traversal refusals. Preserve the incomplete-output rule. The updated checkout takes effect on the next CLI invocation. **No restart or runner rollout is needed.**

### Existing tests affected

The [CARD-1782 inventory](#existing-tests-affected) stands. Run only `Card2269DiskCensusCommandTests`, including both original overlap arguments. Leave `TestFixtureCleanupGuardTests` to rc. No migration, public DTO or route, operation label, remote script function or statement budget changes.

### Cost

- **Code ordinary V/R floor 4 min** (one CP-1), **8 min** for S1 red plus S2 green. Recounting the [retained sample](#performance-budget) gives 29 verified build/driver pairs. Median build 47.1 s, driver 11.2 s, pair 63.0 s, pair p95 at rank 28 = 102.82 + 9.43 = 112.25 s. Thus 2 × 112.25 = 224.5 s rounds up to 4 min. The six older class pairs give 87.15 s at rank 6, provisional. Keep 5 min headroom for admission (2 × 135 s rounded up), 9 min hard wall. The importer derives a 15 min row and the default total is max(30, 2 × 4 + 10) = 30 min. Override both as below.
- **Import checked.** One build, one row, Min 20, estimate 4. The importer warns `checkpoint-total-below-derived` because 4 is below the explicit-total threshold of 18. With the reason supplied it exits 0 and records `explicitTotalMinutes: 4`. Keep the command's row override. Import validates the manifest only. Code verifies discovery and execution.
- **Mutation floor 390 min** across 30 separate cycles at 13 min each (3 × 4 for forced builds and drivers including setup, plus 1 for backup, patch and restore). The six method filters cost 2, 2, 5, 9, 7 and 5 cycles respectively in V/R order. **Combined floor 394 min**, or 398 including S1 red. Typical proxy estimate 30 × (3 × 63 s + 60 s) = 124.5 min. Allow another 5 min for discovery and reporting. Exclude authoring, binding and waits. No batching of dependent mutations or reuse across versions. Route any selection, batch or run expected or observed above 30 min to Debug with timings.
- **[R10 and R11](../../test-performance-standards.md#r10-cheap-seams) 1–4.** Each new method, loop case and existing result starts 0/0/0 children in setup/product/teardown, including launchers, on Linux and Windows. At 0.6 s/start the Windows penalty is 0 s. Share one build, discovery and host per pass. Direct state needs two mount lines and two payloads for accounting, one affected evidence root for comparison, two candidates and one sentinel or cap+1 for traversal. No infrastructure setup or history replay.
- **5–8.** Use the frozen FakeTimeProvider and immediate Clear observation. No polling, real CLI, command-text assertions or host-speed deadline. Share component stats and one inventory scan. Avoid rescanning records per entry or summing subtrees again. Work should grow linearly in records and visited nodes up to the caps, apart from the small sorted fixture snapshots.
- **9–12.** Independent methods own trees, writers and logs, sharing only immutable inputs and the unadvanced clock. Normal Unit concurrency, no child or limiter change. One potential cold build, one warm rebuild on changed sources. The exact class is the smallest selection covering the shared fixture and six additions. Sharing saves five extra build/driver pairs per pass compared with building per new method, about 5.25 min at the proxy median. No Unit shards. No missing seam or budget. Keep the phase limits, evidence and provisional Windows/new-case collection above, including forced-build timings when available.

### Checkpoints

One closed row covers both slices. Use the **Any** lane with no runner or platform pin. The fixtures model Linux without depending on a host mount layout. `GET /api/runner-defaults` revision 2 and `GET /api/session-runners` showed eligible Linux and Windows lanes. The exact class has one declaration, 13 current methods with one two-case expansion, plus six proposed methods. No suffix alternatives. Verify 12 single cases + 2 argument results + 6 new single cases = 20 in each fresh TRX. Internal case loops add no results.

totalTimeoutMinutes: 4
totalTimeoutOverrideReason: CARD-2678 single Scripts row at twice paired p95 of 112.25 seconds, rounded up.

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
