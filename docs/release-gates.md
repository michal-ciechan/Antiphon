# Release gates: Interim rounds, RC profile and published releases

Owner document for CARD-0599. It covers the credit split between the nightly master lane
and the release-candidate lane, the RC coverage profile including automated E2E, release
versions and GitHub Releases, major-version upgrades, and the dormant Interim activation
configuration.

> **Deployment status.** Annotated tags `v2026.10.15.1` (peels to
> `067b47e2dc903247f1a7c8aa539032cc4266e4ad`) and `v2026.10.15.2` (peels to
> `6ca859d006b0a3cac9a88dc6bd551c37e98b2217`) exist. Both are historical direct finals in
> the legacy CalVer spelling; do not invent `-rc.K` parents for them. New tags use the
> semantic version spelling in [Release versions](#release-versions). The Windmill RC job is not registered, its
> schedule stays disabled, and the scheduled lane is not qualified. There is no
> qualification receipt and no Interim pilot. `InterimVerification.Enabled` ships
> `false`. CARD-0599's operating acceptance stays open until the S5 and S6 receipts
> exist. Do not treat a checked-in definition file as registration evidence.

Related owners: [testing and build](testing-and-build.md), [nightly watchdog](nightly-watchdog.md),
[orchestration loop](orchestration-loop.md), [Windmill definitions](../scripts/windmill/README.md),
[HTTP operations](ops-http.md), [AppHost runbook](apphost-runbook.md).

## The release line

The release line is a long-lived `rc/YYYY-MM-DD` branch. The current line is
`rc/2026-10-18` (it succeeded `rc/2026-10-15` on 2026-10-18). Bug and test fixes for code already on that line land on it.
Features and refactors, including CARD-1311, are master-only. Every rc-line land
is merged to master with a merge commit created by the Merge role.

Releases are cut from the rc line. `scripts\antiphon.cmd publish-release` writes
`vMAJOR.YYYYMMDD.PATCH-rc.K` and a GitHub pre-release. `scripts\antiphon.cmd promote-release`
writes the final `vMAJOR.YYYYMMDD.PATCH` at that same peeled SHA (see
[Release versions](#release-versions); tags cut before 2026-12-01 are the legacy
`vYYYY.MM.DD.N-rc.K` / `vYYYY.MM.DD.N`). Tags are immutable:
they are never deleted or moved. Legacy `release/rc-YYYYMMDDTHHMMSSZ` refs remain
valid until a later card removes them. New cuts do not allocate a stamp.

AppHost and server2 run the current rc tip, never master. A feature release from
master is at most once per UTC day, and only after the current rc line is fully
fixed and those hosts are running that tip. This card does not implement that gate.

Change-aware heavy TUI selection is CARD-1313 on master. The rc profile, the
credit split, the nine-suite roster, and the rule that RC green is not master
readiness stay as written below.

### Merging the rc line into master (Merge role)

The rc-to-master merge, and the merge of a reviewed fix branch into the rc line, is a
`Merge`-role Worktree task, not a `land`. What that task needs: dispatch it with `--start-ref` at
the **target's** current tip (the master tip for an rc-to-master merge; the rc tip when a fix
branch is merged into the rc line), have it `git merge` the source on its own assigned task
branch, and have it publish with `git push origin HEAD:refs/heads/<target>`. That push is a
fast-forward because the task branch began at the target tip and the merge commit descends from
it. The flow starts at the target tip, not at the Code branch's tip, so that the result
fast-forwards the target; a Merge task never starts from the source side. The 2026-10-19 cycle's worked
examples: `feat/card-task-5d75d6f6` started at master, merged `df6b422c71b0` and master
fast-forwarded to `d5dec9555bd726ad11bb30073c1733d6b3e7bb0e`; `feat/card-task-a7accc73` started
at the rc tip `df6b422c71b0`, merged the reviewed smoke-pin branch `feat/card-task-c8c9f3c5`, and
`rc/2026-10-18` fast-forwarded to `81cfb267a0af5c0ddb65e8b238af355067bee9cc`.

Ordinary task `land` can preserve an existing approved two-parent merge whose first
parent is current remote master (CARD-2605). It creates no merge and grants no new
push authority. The [landing rules](orchestration-loop.md#reviewed-merge-publication)
require evidence at the merge itself for evidence-backed publication. A target advance
that leaves this verified merge unpublished requires a fresh request. The rc integration
procedure above remains in force.

For a move on master during verification or publication, follow the
[one-advance rule for Merge attempts](orchestration-loop.md#merge-master-moves-card-2086).

## Two lanes, two kinds of credit

Master remains the integration branch for features, and its scheduled readiness
contract is unchanged. The rc lane tests one pinned SHA of the long-lived
`rc/YYYY-MM-DD` line; a legacy stamp ref remains valid. The two lanes earn
**different credit** and write **different files**.

| | master lane | RC lane |
|---|---|---|
| Profile | `nightly` | `rc` |
| Trigger | `scheduled` | `rc` |
| Ref | `master` / `origin/master` | `rc/YYYY-MM-DD` (legacy `release/rc-YYYYMMDDTHHMMSSZ` still accepted) |
| Credit kind | `master-scheduled` | `rc-release` |
| Green written to | `C:\Antiphon\nightly\last-complete-green.json` | `C:\Antiphon\releases\candidates\<candidate-id>\complete-green.json` |
| Earns | master daily readiness (Interim admission) | permission to publish one release |

The decision lives in `ReleaseGateCredit.Verdict` (`scripts/lib/Antiphon.Nightly/ReleaseGateCredit.cs`): the run core
asks it which credit kind a run earns and writes green to that kind's store only, so a master green never earns
release credit and an RC green never backs into master readiness. Both kinds require:

- `coverageComplete`, `testsPassed` and `reportDelivered` as **real booleans** - a JSON
  `"true"` string earns nothing;
- `exitCode` 0, a non-empty `runId` and a non-empty `policyHash`.

`rc-release` additionally requires a valid candidate ref, a full 40-hex `sha`, an
`expectedSha` equal to it, and a candidate id. Any other profile/trigger/ref combination
earns **nothing**; there is no default kind and unknown combinations fail closed.

Consequences that are deliberate, not incidental:

- **RC green never substitutes for master readiness.** A green SHA on the rc line,
  including an older stamp candidate, says nothing about master. An RC success cannot
  repair a failed, missing, stale or overdue scheduled master run.
- **RC failure does not revoke a healthy master green.** It blocks that release only.
- An RC run refuses to start against the master state root at all, and an RC run leaves
  `last-run.json`, `last-complete-green.json`, `last-monitor.json` and
  `interim-qualification-receipt.json` byte-identical.
- The once-nightly London due-date / 08:00 readiness model and the watchdog timing model
  are unchanged.

### Impact qualification and human publication (CARD-2607)

Use explicit Impact for the long-lived rc line, including its numeric suffix.
The shared launcher still defaults to Full. An Impact intent alone has
`executionEvidence=false`. The Windows executor must finish successfully
with complete coverage of the selection, a delivered report, and zero exits.
Diagnostic, partial, no-report and Incremental runs (including fallback) cannot
supply Impact credit. The Full ledger and card readback apply to Full only.

1. Journal the live tip with `scripts\antiphon.cmd release-candidate --ref <rc-line> --release-root <root>`.
   Check the returned candidate ID and full SHA against the exact remote ref.
   Keep the checkout clean at that pin and use private rc state and log roots.
   Then, before anything else, check the generated files on that pin (CARD-2706):
   `scripts\antiphon.cmd qualification-invariant-preflight --merge --expected-source-sha <pin>`
   from the candidate checkout root (`scripts/antiphon` on sh). It takes a few minutes and
   includes `DerivedImpactIndexInvariantTests`. Any failure or missing proof refuses the pin at
   once: no selection, no launch. Repair it on the rc line (for a stale
   `tests/derived-impact-index.json`, run `scripts/antiphon regenerate-derived-impact-index`
   and commit the index), then journal the new pin. Release attempt 11 failed 30 minutes into its
   Linux half on a stale index that this check names in minutes.
   **Before the cuts start**, complete both [pin prerequisites](#before-the-cuts-card-2872)
   on every new pin, including repairs.
2. For the first cut save `impacted-classes --range <base>..<new> --release-uncapped --json`
   from the candidate checkout as UTF-8 JSON. Supply `-SelectionMode Impact -BaselineSha <base>
   -ImpactSelectionPath <file>`. The base must be a proper ancestor. No passes carry into this run.
3. After a fix, keep the source directory and journal the new pin. Run
   `qualification-plan-restart --stopped-run-directory <old-log> --old-sha <old> --new-sha <new>
   --repo <checkout> --output-directory <empty>`, adding `--carry <previous>\restart-carry.json`
   for inherited passes. Supply `--release-root <root>` for logs outside the candidate directory. Preserve selection, carry and seed bytes. Copy the printed
   `LAUNCH -SelectionMode Impact -ImpactSelectionPath <out>\restart-selection.json
   -PriorFailuresPath <seed> -PriorFailuresDigest <sha256> -AcceptCrossCandidateSeed
   -SeedSourceCandidateId <source>` arguments into the supervisor's `nightlyArguments`
   for `nightly-run.ps1`. The cut wrapper lacks the seed arguments.
4. Include `-Ref <rc-line> -Profile rc -Trigger rc -ExpectedSha <new> -RunId <runId>
   -ReleaseRoot <root> -StateRoot <state> -LogRoot <logs>`. Keep the native lock
   and supervisor procedure. Only the operator may stop the live run. Preserve
   `<logs>\timing-<runId>`, the original run directory, dispatch schedule, discovery,
   logs, TRX and client JSON through promotion. Every pinned suite is prepared.
   Failures run first, followed by owed work including unfinished, affected and new
   groups. Both process suites run. Incomplete selection runs whole within Impact.
   Each inherited pass needs its original execution and all intervening skips.
5. Under `<root>\candidates\<id>\attempts\<runId>` retain the selection, attempt,
   bound inputs and `impact-run.json`. Stage the Linux packs below. A late pack
   leaves Windows success intact. The human can preview that exact attempt with
   `scripts\antiphon.cmd publish-release --candidate-id <id> --impact-run <runId>
   --release-root <root> --checkout-root <checkout> --what-if`. Preview writes
   nothing. Verify the pin, scope and distinct executed and carried counts before
   separately authorizing publication without `--what-if`. With a credited
   `complete-green.json` the run option is optional. A cut never publishes Impact.
   Promotion requires separate human authorization and repeats admission even
   when the final already exists. Both operations recheck the live head.

An old advisory Full label (for example run `55030320`) needs the exact original
terminal state or matching supervisor copy staged as `impact-run.json`, its
`launch-record.json`, original selection and attempt, seed, carry and logs.
Name the run explicitly. Keep its false bit intact. On refusal restore the
missing original or qualify again with Impact. Never patch a green. A new
tip needs new Windows and Linux evidence.

### Before the cuts (CARD-2872)

After journalling and the early generated-file check, run **all RepositoryInvariant
rows** on the pin. From the pinned Windows checkout run
`scripts\antiphon.cmd qualification-invariant-preflight --expected-source-sha <pin>`.
Omit `--merge` for this sweep. Keep the strict report and resolve every failed
or outstanding row, including native Windows rows, before starting either cut.

Build the pin's images once from a checkout that has its Git object. Use
`scripts\antiphon.cmd release-image-proof --sha <pin> --context <docker-context> --output "<root>\candidates\<id>"`
on Windows or `scripts/antiphon release-image-proof --sha <pin> --context <docker-context> --output "<root>/candidates/<id>"`
on Linux. See [the build and probe](docker-stack.md#release-image-proof-card-2872).
Keep `release-image-proof.json` directly in the candidate folder. To reuse an earlier
green build, copy that file unchanged to the new candidate. The built SHA stays in
the receipt. The full invariant sweep still belongs to the new pin.

Both the supervisor and `release-cut` enter the same RC run core. Before it writes
`Started`, a new run refuses with exit 3 and a `release-image-proof-` reason.
For `missing`, stage the receipt. For `tree-mismatch:<path>`, rebuild on the new pin.
For `red:<step>`, fix the reported failure and rebuild. For `invalid`, `digest`,
`images-incomplete` or `check-missing:<name>`, recover the intact original or rebuild.
Keep the pin available locally for the Git comparison. Existing runs, their
self-update hops and publication of prior results retain their original evidence
rules. The Linux packs below are still required for Impact credit.

## Serialising the two lanes

Native work is expensive and must never overlap. Both entrypoints acquire one shared
verification lock at `C:\Antiphon\verification\native-run.lock` (overridable with
`-CoordinationRoot`, which the tests use for a private root) in the same order, before any
clone, build or test. Owner identity is PID + process start + run id + continuation id, and
it is carried across the self-reexec hop so a hop proves inheritance rather than stealing.

A live owner is **never** stolen on age. On contention a scheduled RC writes a
`deferred-busy` attempt, returns non-green and waits for its next slot; there is no retry
queue. The master schedule keeps its existing missed-run and readiness consequences - an RC
is never killed to make master green. Assembly-local `ParallelLimiter<ProcessSpawnLimit>`
limiters are per test project and are **not** cross-process locks; this file is.

Stage CARD-2368 evidence under `candidates/<id>/linux/` for Impact admission.
Keep `holder.json` with `sha`, probe `path` and `sha256`. Since 2026-12-21 checkpoint
builds use the standard `bin/` and `obj/`, so no `fallback.json` layout evaluation is kept.
Under each of `Antiphon.Tests/` and `Antiphon.SessionRunner.Tests/` retain
`discovery.json` with `sha` and the expanded `cases` array of `Class.Method(args)`
(simple class, omit empty parentheses, spaces and quotes). Put each original
strict pack in its own child directory with `report.json` and `rows/<CP-id>/run.trx`.
Use one pack and one shared build per project with the exact separate rows
in the CARD-2368 checklist. Strict test receipts now include `trxSha256` in the
CHECKPOINT line. Regenerate older companion packs that lack it at the tested pin.
Keep the original Linux paths in the report when copying the pack.
Retain all files required by pack verification. Prepare the checkpoint tool
under a build slot before admission. The gate runs the prebuilt tool's
`validate --evidence <report.json> --expected-source-sha <sha> --verify-pack`
and checks the actual Linux identities including every Reset and Rehome
argument. The historical 63 passes are not a fixed count.

### Opt-in rc Impact build scope

**Keep selected mode disabled** pending the [same-pin Windows comparison (W-1)](superpowers/plans/2026-12-23-card-2271-rc-selected-build-evidence-plan.md#native-windows-acceptance-before-any-enablement).
Leave `ANTIPHON_RC_BUILD_MODE` unset or set it to `clean`. An empty value also
selects the whole solution. Only the separately commissioned comparison
attempt may set `ANTIPHON_RC_BUILD_MODE=selected` in its process environment.
The supervisor binds the mode for the detached launch and the nightly tests
hop. Unknown values refuse at binding. Full qualification builds the whole solution.

The selected build writes `rc-preparation.slnf` under the run log directory.
Its roots come from every native suite the pinned policy and effective suite
selection can prepare, including suites later omitted by Impact carry.
After excluding non-required manual suites, selected Impact requires a
matching assembly and project for every host, including required manual E2E.
Only `client` and `scripts` have separate dispatch paths. Missing or invalid
host metadata stops preparation with `unresolved-suite-host:<id>` before
writing the filter or building either target.
MSBuild resolves the project references and the existing build-only helper
targets. The client and script preparation paths still apply. Selected Impact
requires every native root to have an enabled Debug build mapping before it
can build either the filter or the full solution under Debug Any CPU. A
missing or disabled root stops preparation even when its old host is still
on disk. When the mappings are valid but the filter is unavailable, the run
records the reason and builds the whole solution.

Selected Impact checks the pinned source for Git index flags that can hide
tracked edits. After the build, it validates each required DLL and its runtime
files, then uses that DLL with `dotnet exec` for discovery and execution.
Suite discovery and dispatch keep their existing order and filters.

Use `rc-build-prerequisite.json` to inspect the requested and effective modes,
pin, policy hash, planned roots, executable, exact argv and result. Join that
record to the existing setup, build and per-suite planning phases and to
`dispatch-schedule.json` in the same run. A source or required-host proof
failure after the build stops discovery. If an optimization-only failure
needs a whole-solution retry, retain its logs and start a fresh run at the same pin
with `ANTIPHON_RC_BUILD_MODE=clean` after the previous native owner releases
its lock. The new launch takes its own build slot. `clean` names the build's
scope, not its outputs: the sync keeps every `bin/` and `obj/`, so it builds
warm. To build from nothing, delete the checkout's `bin/` and `obj/` folders
first.

For W-1, run clean and selected Impact attempts serially on native Windows
at the same pin with identical baseline, policy, suites, selection, seed and
carry inputs. Compare the detached handoff, MSBuild closure, staged helpers,
discovered UIDs, planned manifests and ordered dispatch entries. Apply the
Impact evidence checks above. A whole-solution fallback leaves W-1 open.

## Inspecting and stopping a qualification

The repository provides a read-only observer. Populate every variable from the
specific launch record; do not select the newest directory or infer the state root
from the candidate. Run on the **execution host**: PID observations on copied state
describe the wrong host. The operator command
`scripts\antiphon.cmd qualification-stop` performs that kill order (the
supervisor tree, then the recorded launch-child driver only when that driver
outlived the tree) and step 4's stale-lock move in the same call. A driver
already gone after the supervisor tree kill was ended as a descendant and is
not a failed stop. It is Windows-only and requires `--confirm`. Without
`--confirm` it prints the planned pids, identities and lock action and kills
nothing. Manual steps 3 and 4 remain the proof when the command refuses.
Agents do not point it at a live qualification.

The owed native Windows stop, which Linux does not discharge, records four facts
the offline witnesses cannot: taskkill /T /F exit code when one descendant fails
(the reason is taskkill-exit-N, the stop stays exit 3, and the lock is kept); a
commandLine record checked against Win32_Process.CommandLine from the same source
a future producer must use; a reused or unknown observation after a kill, which
is an immediate incomplete stop rather than the census; and a run of the compiled
command itself (`qualification-stop`, which replaced the PowerShell stop scripts).
No current producer writes commandLine. A record without one keeps the pid and
start-time check.

```powershell
scripts\antiphon.cmd rc-qualification-status --candidate-id $candidateId --run-id $runId `
    --state-root $stateRoot --coordination-root $coordinationRoot --release-root $releaseRoot
```

`--release-root` is optional; when supplied it reads only the selected
`candidates/<candidateId>/candidate.json`. An in-process host calls
`Antiphon.Nightly.RcQualificationStatus.Observe` for the same object. The other four inputs
are required and nonblank (`scripts/antiphon rc-qualification-status ...` on sh). The
observer reads only `last-run.json`, `run.lock`, `native-run.lock` and that optional
journal, with a 1 MiB limit per record. It rejects linked/reparse paths and ancestors.
Each `inputs` entry reports its literal path and `ok`, `missing`, `malformed`,
`unreadable`, `unsupported-path` or `changed` outcome (`not-requested` for an omitted
journal root). Changed file identity/length/write-time during a read is incomplete.
These are independent snapshots, not an atomic filesystem transaction; concurrent
same-account writers are outside a diagnostic reader's authority.

`state` contains recorded identity, phase and timestamps, nullable exits and actual
boolean coverage/test/report flags. An early blank `sha` can use `expectedSha`.
`lastActivityAt` is a recorded transition, **not a continuous heartbeat**; its age
does not prove a hang or supply an ETA. The batch ETA is the one line from
`scripts/antiphon watch-qual` when `--timing-root` is passed (`scripts/antiphon
qualification-eta --timing-root <dir>` prints it once). This status reader
does not walk a timing root, and lastActivityAt does not supply an ETA.

`qualification-eta`, `watch-qual` and the operator's `antiphon status` use the
same sequential forecast, for Windows Full and Impact runs. Each call recalculates
it from the run as it is then. It prices the unfinished entries in
`dispatch-schedule.json` from the elapsed times of earlier runs: the complete previous
run first, then up to eight others, newest first, stopped ones included. A `group-N`
name can hold other classes in the next run, so a time counts only when
`groups-planned-<suite>.json` shows the same classes and at least nine tenths of the
same tests. Otherwise the chunk's classes are priced from the chunks that held them.
The client suite is timed from its `client-all.timing.json`. The mean time between
chunks in this run is added for each one left. The matched
live/previous duration ratio is damped toward 1 early in the run. From 20
effective matches, P95 includes the observed uncertainty in that ratio.
Until then, the estimate is provisional. Unpriced work is named in an
`UNVERIFIED` line and the known portion is marked as a lower bound. The default
timing root locates the run by the full run ID. For copied logs, pass
`--run-log-dir` and optionally `--previous-run-log-dir` to `qualification-eta`.
The current and previous logs should be from comparable sequential runs.

`ownerObservation` distinguishes `alive`
(matching PID and start), `absent` (definitive PID not found), `reused` (different
start), and `unknown` (invalid identity or inaccessible probe). `alive` describes
only the recorded owner, never the supervisor tree. An unrelated shared lock stays
visible as `other-run`; it is not this run's liveness. Missing candidate journals
do not hide direct diagnostic runs. `identityMismatches` names contradictions.
Exit **0** means a coherent observation, including a recorded failed run; **2**
means invalid inputs or an incomplete/contradictory observation. Neither exit,
`observationComplete`, nor an absent owner grants release credit or cleanup authority.

Manual emergency stop and stale shared-lock recovery:

1. **Identify and preserve.** Obtain candidate, full SHA, run ID, exact state,
   coordination and checkout paths, and supervisor PID/start/script from launch
   evidence. Run the observer on that host. Preserve exact state and lock bytes and
   a restricted local process inventory under the operator's evidence root. Keep
   command lines and credentials private. If launch identity is incomplete, stop
   this procedure and collect evidence; do not guess a supervisor from a lock PID.
2. **Prove the tree.** Use `Get-CimInstance Win32_Process` and creation times to trace
   the recorded nightly lock owner through its wrapper/build-slot ancestors to the
   launch-record supervisor. Check candidate/run/checkout arguments at the nightly
   hop, creation order and descendant membership. A script name, path substring,
   cached PID or heartbeat alone is insufficient. Reused PID, missing ancestry,
   inaccessible identity or an unrelated child aborts the stop. Never kill all
   `pwsh`, `dotnet`, `conhost`, runners, or processes under a shared root.
3. **Stop the verified supervisor tree.** With exclusive operational control of this
   launch, reobserve supervisor PID/start immediately before the explicit command:
   `taskkill /PID $verifiedSupervisorPid /T /F`. Abort if the generation changed.
   This manual command is not an atomic ownership API. Never substitute the native
   lock owner's PID for the supervisor. Bound the subsequent census to **30 seconds**,
   checking every previously observed identity and any remaining candidate/run
   descendants. Timeout, unknown identity, surviving child or incomplete census
   means incomplete stop: retain locks. Do not repeat a kill against a reused PID.
   The command's exit code alone proves nothing.
4. **Clear only a proven stale shared lock.** This step also applies after an
   independently established owner exit. Prove the owner generation and this run's
   children are gone; retain unknown/reused identities for investigation. Serialize
   recovery with all other operators and hold new native starts through existing
   launch owners for this short window. Without that exclusive hold, abort cleanup.
   Re-read the exact `native-run.lock` identity and bytes against the preserved copy.
   Foreign run, changed file, malformed record or live/unknown owner aborts cleanup.
   Move only that exact file with
   `Move-Item -LiteralPath $nativeLockPath -Destination $uniqueEvidencePath`, using a
   **nonexisting destination on the same volume**, without `-Force`, recursion or
   wildcards. Keep the moved file as the receipt; verify its bytes against the
   preserved copy and verify the original path is absent before releasing the hold.
   The operational hold is essential: unchecked read/delete is not compare-and-swap.
   Failure retains evidence and does not authorize retry against a different lock.
   `ReleaseGateNativeLock.Enter` (`scripts/lib/Antiphon.Nightly/ReleaseGateNativeLock.cs`) intentionally does not auto-reclaim stale locks.
5. **Record before any separately intended restart.** Keep stop time, reason,
   identities, before/after observations and retained lock path. Do not rewrite
   `last-run.json`, green files, journals or reports to manufacture a terminal
   result. `run.lock` has distinct existing reclaim rules; never delete both lock
   files as a pair. A later qualification is a new attempt with a new identity.
   Do not use `release-cut.ps1` as a diagnostic restart: it publishes on green.

## The RC coverage profile

`tests/test-execution-policy.json` is schema **v4**. It retains the v3 project
dispositions and selection catalog, and keeps `defaultSuites` as the compatible
nightly default alongside `profiles`:

- `profiles.nightly.requiredSuites` - seven suites. E2E and `markdown-pdf` stay out, and
  `OptIn` / `Explicit` still excludes exactly as before. **The default nightly lane is
  unchanged.**
- `profiles.rc.requiredSuites` - those seven **plus `e2e` and `markdown-pdf`**: `antiphon`,
  `session-runner`, `pty-host`, `agents-pty`, `messaging`, `client`, `scripts`,
  `e2e`, and `markdown-pdf`.

The selected profile is authoritative for required suites. An unknown profile name, or `rc`
asked of a schema-v1 policy, is a hard refusal rather than a silent fallback.
The whole policy, profile dispositions and exclusions included, is covered by `policyHash`;
a stale hash refuses.

`rc` means the full **automated Windows profile**: all Unit, Integration and Slow cases
eligible for this host, the native suites, disposable-broker messaging, client
build/lint/Vitest, the script census and automated E2E. It is *not* every test on every
platform. Explicitly outside it, each with a reason and an owner recorded in the policy:
live provider and headed canaries, separately approved distiller tests, QEMU SourceLanding
controls (CARD-0490) and Linux-only lanes (CARD-0590).

Schema v4 allows an exclusion's optional scalar `platform` to be `windows` or
`linux`; omission keeps its all-platform meaning. Values, reasons and owners are
validated before filtering, and platform participates in the existing policy hash.
Frozen release authority always resolves exclusions for **Windows**, both when
created and when validated from its pinned policy blob, regardless of coordinator OS.

The executor resolves its host OS once and applies that host's exclusions before
native selection and census. Linux `rc` execution is a platform diagnostic:
`coverageComplete=false`, `coverageScope=PlatformDiagnostic`, and reason
`windows-rc-obligations-outstanding` persist in summary and run state even if every
selected case passes. It cannot advance candidate or master green files or earn
release/readiness credit. Unknown host platforms refuse before build/test commands.

All **70** LandDelivery cases remain required on Windows: 53 in
`AgentTaskLandDeliveryE2ETests`, 12 in `DispatchBaseWarningDeliveryE2ETests`, and 5 in
`WorktreeRetirementDeliveryE2ETests`. Their three CARD-1323 exclusions apply only to
Linux because their fixture requires Windows ConPTY/native FakeGrok. These counts
describe the required roster, not an execution receipt. Linux results do not discharge
any Windows obligation; there is no cross-host receipt merger or new profile.

**Linux workspace slot layout and custody (CARD-2368)** is an owner-run companion to Windows
Impact and Full, required from the first rc carrying CARD-2368. Windows excludes the native classes it
needs, so a Windows skip earns no credit. For each candidate tip the rc owner dispatches the Linux
worktree task lane with `--platform Linux --start-ref <full rc SHA>` (no `--runner`; re-read runner
defaults and availability first), requires the started HEAD to equal that SHA and a clean worktree
before and after, and records the receipts before accepting, tagging, promoting or rolling out the
tip. The rows, each from fresh TRX with strict source proof, zero failed, skipped or missing cases
and the image-installed holder observer at `/usr/local/lib/antiphon-workspace-holder-probe`:

- One Antiphon.Tests checkpoint build, one TRX each for `/*/*/C2368CheckpointSlotLayoutTests/C2368_CheckpointOutputReleasesAndReusesSlot`,
  `/*/*/C2368CheckpointSlotLayoutTests/C2368_ReferenceFolderIsATrackedLinuxDefault`,
  `/*/*/C2368CheckpointSlotLayoutTests/C2368_TrackedReferenceFolderReachesSdk` and the guarded MVC smoke
  `/*/*/HealthEndpointTests/C495_VersionAdvertisesLandV2` on the same build (`--no-build`). Since 2026-12-21 the
  fallback projection, command-line folder and warm cache-path witnesses and the leased fallback evaluation are retired.
- One SessionRunner.Tests build: `/*/*/(C0824WorkspaceSlotResetTests*)|(C0824WorkspaceSlotRehomeTests*)/*`
  (84 results at 2568fee814: 48 Reset, 36 Rehome; the gate expands the roster from source), then one TRX each for
  `C0824WorkspaceSlotCustodyTests/C0824_UnpushedTipQuarantines`,
  `C0824WorkspaceSlotCustodyTests/C0824_UnpushedReflogOnlyCommitQuarantines` and
  `C0824WorkspaceSlotProcessScanTests/C0824_CwdHolderDefersThenQuarantines`.

The cut's Linux half runs the four Antiphon.Tests rows as `CP-cut-companion-*` rows of `impacted-classes --merge-subset`, from the same list (CARD-2691), so a broken row is red before Windows Impact. That early run grants no credit and does not replace this companion.

The first complete companion is 63 executed and passed. A receipt on an older or rebased SHA, a
skipped platform row or a missing roster entry has no credit. Rosters, oracles and costs:
[the CARD-2368 plan](superpowers/plans/2026-12-08-card-2368-checkpoint-output-layout-plan.md#native-linux-rc-companion-and-rollout).

The three Linux-native SessionRunner classes `UnixPtyArgvAdmissionTests`
(CARD-0863), `AgentPinPublicationTests` and `AgentPinWorkspaceStoreTests`
(both CARD-0262) have Windows-only RC exclusions of the whole class. Every
`[Test]` in those classes remains required on Linux. The named cases,
including the CARD-2729 pin and credential lock methods, are a floor:
admission cannot drop one, and a later `[Test]` in the same class is a
further obligation. The witness does not pin a case total (CARD-2730).
Their Linux checkpoint manifests and separate Windows native obligations
are unchanged. `ReleaseGatePlatformTests.LinuxSessionRunnerAdmission` checks
the source roster, both platform censuses and launch plans, and frozen
Windows authority.
A runtime skip alone leaves required coverage incomplete, so this admission belongs
in the profile policy. These exclusions are dispositions, not execution receipts.

CARD-1415 keeps two Windows-only, method-scoped `antiphon` rows for cases that skip by design
there, because a launched skip leaves the census incomplete:
`C1213_RemoteSourceLandingKeepsLegacyIdentity` (POSIX runner paths) and
`a_git_timeout_fails_one_task_not_the_tick` (the sh hook does not delay `git worktree add` under
Git for Windows). Their sibling `C1213_SourceLandingKeepsLegacyIdentity` stays required. Since
CARD-1425 the nine CARD-1281 producer-pack cases (five `AdvisoryChangePolicyTests` correction cases
and `C1281_B1Authorization`, `C1281_B1ReceiptImport`, `C1281_B1CorrectionTransaction`,
`C1281_WiredRoundtrip` in `PipelineSpeedCorrectionTests`) run from the deterministic in-test
`C1281ProducerPackFixture`, whose inventory digest is pinned, and are required on every platform.
`ReleaseGatePlatformTests.C1415_SkipExclusions` checks the shipped rows and that the pack cases
are launched on both platforms.

CARD-1811 adds one Linux-only, method-scoped row, now in suite `operator-cli`, for
`CapabilityScriptTests.issue_does_not_print_the_token_and_dpapi_round_trips`: it reads a
Windows DPAPI (`ProtectedData`, CurrentUser) blob and skips off Windows. It stays required on
Windows; its sibling `error_paths_never_contain_the_token` stays required on both platforms.
`C1811_Dpapi_case_is_windows_required_and_linux_excluded` pins the row and the Linux skip. A
class-level `[SupportedOSPlatform("windows")]` is a CA1416 analyzer contract only, never a
runtime gate.

CARD-1814 adds one Linux-only, method-scoped row, now in suite `operator-cli`, for the five
`DelegateScriptCapabilityTests` methods that call `WriteBlob` (`ProtectedData` CurrentUser)
and skip off Windows. They stay required on Windows.
`missing_capability_file_does_not_advise_AllowedRoots` never reads a blob and stays required
on both platforms. `C1814_Dpapi_cases_are_windows_required_and_linux_excluded` pins the row
and the Linux skips. The audit found no other test class that calls `ProtectedData`.

Rows whose reason starts with `Linux-only by construction:` are Windows-only exclusions for
tests whose skip is a POSIX mechanism (FIFOs, statx, `/proc`, setsid, unshare, Unix modes, or
POSIX sh). Linux keeps those cases required. Skips the qualification inventory treats as
Windows obligations (junctions, case-sensitivity, CARD-1199 unverified Windows behavior, and
opt-in) stay required and have no exclusion row.
The original CARD-1199 census had 35 checkpoint identities and zero runtime skips
after S-A, S-B1, S-B2, S-C1 and S-C2 removed their runtime gates. CARD-2006 added
two portable tests that inspect generated project definitions to count SDK fixtures.
All 37 checkpoint identities are required on both platforms with no policy exclusions.
`CheckpointAssemblyGuardTests.C1199_compiled_roster_is_the_required_one` (Antiphon.Tests.AssemblyCensus)
compares the compiled S/T roster with that required set, and
`ReleaseGatePlatformTests.C1199_WindowsRequiredRoster` checks that no policy row
excludes one of them on either platform. It also checks that a NotExecuted result for any of the 37 prevents completeness.
Native Windows verification remains owed for those slices and S-F; removing gates
and passing Linux checks do not grant Windows Full credit. S-F requires final
source-bound receipts and CP-46's independently built evaluator, exact `approved`
log line and evaluator SHA-256.
S-F-cost requires S3 admission on its target base and complete successful native
Windows S/T/O class-cost samples before Windows Full credit.
R-2 junction and custody qualification stays pending/required.
`ReleaseGatePlatformTests.LinuxOnlyWindowsExclusionPolicy` checks the shipped
rows and that those obligation gaps still leave coverage incomplete. Since CARD-1686
it keeps no list of its own: it derives the census from the prefixed policy rows and
the `[NativeLinuxOnly]` markers under each suite's project directory, and fails on a
marker without a row or a row without a marker. Roslyn parses candidate sources
as portable .NET 9 Release, C# 13, with all native platforms enabled on every host.
The first syntax error, even after the last marker, gives `lexer-failure` with the
physical file, line and diagnostic ID. Only complete declarations before that line
can count. Explicit `#error` and `#warning` messages do not affect syntax validity.

The trimmed line must start with `[NativeLinuxOnly(` and the attribute must be
alone in a complete one-line list on a class, record, struct or method. An unsupported
owner gives `marker-unparsed`. Other whole-word uses of `NativeLinuxOnly` or
`NativeLinuxOnlyAttribute`, including second uses, literals and trailing comments,
give `marker-noncanonical`. Exceptions cover comment-only lines beginning with
`//`, leading block comments and their star-prefixed continuations up to the first
`*/`, and specific reference forms in the exact files listed in
`tests/Antiphon.Tests.Scripts/Scripts/LinuxOnlyCensus.cs`. A block comment cannot supply a key.

A genuine marker inside disabled text such as `#if false` still counts. The census
first lexes all conditional arms together with a non-branching directive at each
possible directive line. If a comment or string hides one, the file fails and
only complete declarations before the first conditional can count. The census
then parses a separate view for each enclosing sequence of conditional arms
containing a disabled marker word. A broken view fails and cannot override the
original parse. A type marker must stay with its type name. A marked method can
sit inside a conditional, but the whole method must stay in the marker's arm.
Even an unrelated earlier `#endif` on the path to the method prevents attribution
because an alternative arm could have changed its enclosing types.
An unresolved arm, ambiguous declaration or 257th distinct requested path gives
`unsupported-conditional-marker` with the file and physical line.
The selection set `release-gate.platform` runs
`ReleaseGatePlatformTests` when the policy, the census (`LinuxOnlyCensus.cs`) or a narrowly routed marker
file changes; any other marker file has no rule and selects Full. The compiled
marker witness is `NativeLinuxPolicyWitnessTests` in each of the four suites.

#### CARD-1613 marker migration and maintenance

The [CARD-1613 plan](superpowers/plans/2026-10-29-card-1613-pinned-linux-skip-reflection-plan.md)
replaces that source-only verdict with compiled marker witnesses.

At migration, compare frozen pre-S1 and annotated S2 source once, retaining the ignored
audit inputs and receipt. Whole-file/helper digests belong only to that migration audit.
Permanent Unit witnesses compare compiled pinned markers with frozen reasons for migrated
signatures; they never digest live inventory files. Unrelated portable test edits require
no baseline refresh.

- A new non-legacy exclusion needs a reviewed Windows policy row, the exact pinned marker
  with a nonempty reason on every selected node, and passing reverse-coverage/policy checks
  in all four suites. It has no historical Windows reason and needs no migration-baseline
  entry. New tests under a marked class follow the same rule.
- An intentional reason change for a migrated signature updates the effective marker,
  retained runtime gate and frozen reason/hash in one reviewed commit. Record the owning
  card, affected signatures and exact old/new reasons. Run the four witnesses, R-14 reason
  variants, and any affected C1210/C1050 native check with its deliberately updated oracle.
  Keep original migration receipts historical; never regenerate the baseline during tests.
- A rename/removal of a migrated signature needs a reviewed identity mapping/removal in
  the same change. Missing identities otherwise fail; do not silently prune the baseline.
- A legacy exclusion change supplies a record-level before/after diff, owning card and
  reason. Confirm that none of the 45 witnessed identities moves into legacy, then update
  the reviewed legacy records and literal canonical digest together with policyHash.
  Run R-13 refusal variants, four suite witnesses and policy/census checks. The initial
  88-record count permits separately reviewed maintenance; a new reason/owner does not
  make an exclusion legacy. Never derive the expected digest from live policy at runtime
  or approve a mismatch with a hash-only edit.

The default/full `verify-dev-stack` smoke belongs on the Windows Aspire desktop:
its `antiphon-postgres` check concerns that desktop stack, not an isolated runner
database. Non-Windows full invocations, including `-SkipBrowser`, refuse with
`desktop-platform-required` before AppHost imports, jobs, Docker/network operations
or HTTP. `-ProbeListeningPorts` remains a separate portable listener-only probe;
explicit `-SimpleMode` retains its compose-stack behavior. Neither probe earns RC
coverage or substitutes for the Windows obligations above.

CARD-1545 assigns `LiveLaneIsolationTests.StartupArgvMatchesProductionApplyOff`
to its separately commissioned producer/context/consumer parity workflow on both
platforms. Run `scripts/antiphon live-lane-isolation-rows --checkpoint-tool <compiled-tool-path>`
with an owned portable context and a source/run/build-bound PTY producer capture
receipt; the consumer requires its exact method filter. Other methods in the class
remain required by RC. The method-only exclusion is no execution credit.

CARD-1605 assigns `AgentReportStoreLoadTests.Store_samples_record_normal_and_contended_phases`
to its separately commissioned load measurement on both platforms. Commission the
exact method on native Linux with `ANTIPHON_REPORT_STORE_MEASUREMENTS=1` and retain
normal and contended phase samples. Enabling the variable on Windows cannot run
its Linux executable. The method-only exclusion is no execution credit.

### OptIn is not exclusion in a profile lane

CARD-1561 assigns the 27 named `CardWorktreeMirrorCleanupTests` methods to the
Linux phone-home lane through a Windows-only method exclusion. Linux keeps them
required; separate Windows handle qualification remains an owed native obligation.
Future methods in that class remain required unless explicitly classified.

CARD-1566 assigns `RunnerGrokAdapterReadyTestsPty.C1011_real_fresh_worktree_ready_and_one_turn`
to its separately commissioned headed WQ-3 live-provider workflow. Its sibling
methods remain required. TUnit diagnostic export exposes metadata categories but
does not expose this method's `[Explicit]` execution attribute; the RC disposition
therefore names the method and its manual owner rather than inferring spend
authorization from an absent category. Neither exclusion is a pass receipt.

In the `rc` profile, `OptIn` alone does **not** exclude a discovery node. Only a declared
`profiles.rc.exclusions` row - class, or class plus named methods - excludes, and every row
must carry a `reason` and an `owner` or the policy refuses to load. Raw discovery categories
are preserved on the node and reported; they no longer decide.

The consequence is the point: a new or unclassified case **stays required** and fails the
coverage census rather than silently inheriting manual status. `Get-NightlyDiscoveryCensus`
gives every UID exactly one disposition and emits required/excluded counts plus a digest that
becomes a manifest artifact. A required skip, a missing UID, a duplicate chunk membership, a
missing TRX, an unknown outcome, **zero executed required cases** or stale evidence all block
release. A zero-required-UID run is never green in a profile lane.

### Automated E2E execution

`e2e` is a runnable suite disposition for `Profile=rc`; the nightly lane continues to leave
it out. Native ownership is derived from the suite definition (project + assembly), so `e2e`
serialises and produces TRX, discovery and execution diagnostics like every other native
suite, rather than needing a second hard-coded id list.

Before any E2E chunk runs: the client install, build and lint at the pinned SHA, the E2E project build,
`playwright.ps1 install chromium` from the generated script, and a client bundle present.
A missing browser, unavailable Docker, stale bundle, fixture failure or unavailable owned
runner is **red or incomplete, never a skip**.

E2E uses the existing `AntiphonAppFixture`, `PlaywrightFixture` and `IsolatedSessionRunner`:
the app's runner endpoint is its own loopback random port, never production 17204; the
database is disposable; scratch repos are owned. Headed and live environment variables stay
cleared, as do inherited task tokens, production API overrides and distiller approval paths.
Normal E2E must not reach a live broker or an authenticated provider to satisfy coverage.

Replaces the earlier claim that `-Suites e2e` runs E2E: it did not. `nightly-tests-impl.ps1`
skipped `mode=manual` unconditionally and `$NightlyNativeGroups` omitted E2E, so the
selection was accepted and then dropped. Use `-Profile rc`.

### The gate accepted for rc/2026-10-18 (CARD-1350)

`rc/2026-10-18` was accepted at `df6b422c71b0828b4bd7f855a86e2a51d1987e79` on a narrower standard
than `rc-release` complete-green, because no Windows rc run has yet produced that receipt. The
standard, recorded here so the next line is judged the same way: the frozen Linux CARD-1287
roster green on server2 (373 classes, 4,528 executed and passed, none failed or skipped;
[Linux final](investigations/2026-10-19-rc-linux-final.md) on `feat/card-task-aaee7f74`), plus
every Windows rc-profile suite that completes to a TRX: session-runner, pty-host, agents-pty,
messaging, client, scripts and markdown-pdf, with each red classified inherited from
`rc/2026-10-15` or flake and none new ([final Windows re-gate](investigations/2026-10-19-rc-regate.md)
on `feat/card-task-999f7534`; [new-red classification](investigations/2026-10-19-rc-windows-new-reds.md)
on `feat/card-task-90dcf4ee`). The Windows `antiphon` and `e2e` suites are **known-incomplete**
and were not required: `ProcessSpawnLimit.Limit == 1` serialises the 356 class-level limiter
classes of `Antiphon.Tests` through one lane, so the suite admits about 46 UIDs a minute and a
60-, 90- or 120-minute watchdog kills it long before its roughly 12,000-method census ends
([live reds](investigations/2026-10-19-rc-windows-live-reds.md) on `feat/card-task-93971d09`);
the serial `AgentTaskLandDeliveryE2ETests` class alone fills the e2e window
([hangs](investigations/2026-10-19-rc-windows-hangs.md) on `feat/card-task-5b8ad483`). The
watchdog values and their reasons are in [testing and build](testing-and-build.md#nightly).
Acceptance on this standard is the operator's CARD-1350 decision: it earns no `rc-release` credit
and authorises no `publish-release`; publication still needs the full automated Windows
profile.

## Startup-path rc picks

Apply the [OS witness contract](testing-and-build.md#os-branch-witnesses) to
changes affecting the AppHost/dev-aspire/restart/build-slot path, its libraries
or reviewed startup dependencies. Document/test-only changes may record not
applicable with their actual changed-path census. These steps supplement the
reviewed rc integration procedure; they do not grant merge/publication authority.

1. Before rc publication, record the current rc ref/tip, last healthy running SHA,
   reviewed source SHA and prerequisite chain. Prepare the reviewed **exact integration candidate**.
   On native Windows at that candidate, verify a clean checkout, expected SHA,
   native OS, PowerShell version and resolved real `dotnet`. Record the probe's
   sanitized output, UTC time, source SHA, OS/runtime, absent opt-out state, slot
   grant/release and child exit. Keep its receipt in Review evidence or an
   exact-candidate attachment before pick authorization; an older master receipt
   does not qualify a changed candidate and does not relabel the original Review.
2. In that checkout, run this fresh native PowerShell process. It removes only
   the process opt-out and refuses inherited test shims; USER/MACHINE stay intact.

   ```powershell
   pwsh -NoProfile -Command {
       $ErrorActionPreference = 'Stop'
       if (-not $IsWindows) { throw 'native Windows required' }
       foreach ($name in @('C589_SLOT_SHIM', 'ANTIPHON_APPHOST_TEST_SEAMS')) {
           if ([Environment]::GetEnvironmentVariable($name, 'Process')) { throw "test seam present: $name" }
       }
       [Environment]::SetEnvironmentVariable('ANTIPHON_BUILD_MEMORY_POLICY_OPTOUT', [NullString]::Value, 'Process')
       if ([Environment]::GetEnvironmentVariables('Process').Contains('ANTIPHON_BUILD_MEMORY_POLICY_OPTOUT')) { throw 'opt-out must be absent' }
       $dotnet = Get-Command dotnet -CommandType Application -ErrorAction Stop
       & ./scripts/build-slot.ps1 -Label rc-native-probe -- $dotnet.Source --version
       exit $LASTEXITCODE
   }
   ```

   Absence is a key-presence assertion, not empty-string equality. Do not dump
   the environment. The wrapper owns the slot: do not nest it inside a slot-owning
   checkpoint. Unavailable, timeout or unleased probes are unqualified; never
   retry outside the gate. This cheap native probe crosses the build-driver
   boundary; it does not prove restore, build or healthy startup.
3. After pushing rc, read back the remote tip and advance the clean canonical
   checkout through the existing rc procedure. Verify it equals the published
   SHA. Repeat the native probe there, then run the **restart rehearsal**: use
   the same fresh-process block above, replacing label `rc-native-probe` with
   `rc-restart-rehearsal` and arguments `--version` with `restore Antiphon.AppHost`.
   The underlying restore-only substep is:

   ```powershell
   pwsh -NoProfile -File scripts/build-slot.ps1 -Label rc-restart-rehearsal -- dotnet restore Antiphon.AppHost
   ```

   The fresh wrapper and its absent opt-out assertion remain required. This does
   not stop AppHost, run npm, create another launcher or waive the canonical
   checkout guard. `restart-apphost --stop-only --what-if` only previews stop;
   it cannot satisfy rehearsal. Bare `--what-if` is refused. Do not run
   `dev-aspire` just to rehearse its restore substep.
4. Activate only after rehearsal passes, from an independent owning shell under
   the [restart runbook](apphost-runbook.md#first-start-and-apphost-restart), both
   locks and the Job Object caveat. Require restart exit 0, health and
   `/api/version` equal to the intended rc SHA. Record publication, rehearsal
   and activation separately; a healthy old process is not activation.
5. If startup fails, preserve the error/logs, mark the pick unactivated and
   commission Debug. Use the [forward revert recipe](apphost-runbook.md#failed-startup-path-pick)
   only when source attribution supports it. An infrastructure timeout alone
   does not justify reverting unrelated source.

CARD-1525's temporary USER opt-out is incident cleanup owned by its repair task.
That owner removes it only after repaired rc source and required restarts are
verified. A probe with opt-out `1` cannot count as native policy coverage.

## One-fix server hotfix from the running SHA (CARD-2687)

Use this when one reviewed server fix must reach production without the rest of
master or the advanced rc. The running commit **R** becomes the sole parent of a
normal rc candidate **H** that carries exactly the landed fix **F**. The small part
is the source difference; the rc evidence still covers the actual candidate. No
step here grants activation, publication or release authority.

**Operator decision D-1 (2026-12-23).** When the current rc has advanced past R,
the release owner may cut a separate `rc/YYYY-MM-DD.N` line from R for this
emergency, preserving the advanced ref and its evidence. That line is qualified
like any rc: the full Impact and Linux evidence below, with no reduced selection.
**Tagging, publishing and promoting stay human-only.** Record the displaced line
and the return plan in the incident. Never deploy a task ref, an unqualified or
private hotfix line, master or an old tag, and never rewind a ref. Every other
refusal stands: a migration or other excluded change in the difference, a contract
change needing a runner rollout, or a running SHA that cannot be verified.

Scope (D-2): the desktop AppHost is the sole production writer with the verified
host PostgreSQL service. Refuse an unknown writer, a transition or topology B.
Under B leave desktop maintenance intact and follow
[production deployment](docker-stack.md#production-server-on-the-server2-host-card-1744).
A host deployment with a sidecar needs its own approval. Restart autonomy and the
[rolling runner gates](docker-stack.md#staged-server2-rolling-rollout-card-0934) are unchanged.

Keep one incident record: UTC, actor, card, reviewed source and review IDs, full
SHAs, original and selected refs, command outcomes, evidence locations, recovery
owner and next-rc owner. Keep generated evidence private and out of Git. Never copy
credentials, dump contents or environment files to it. Stop at the first failed or
unknown gate. Record **prepared**, **published to rc**, **qualified**, **activated**,
**recovered** and **reconciled** separately.

### The source check

```text
scripts/antiphon hotfix-check --repository <local-repo> --running <R> --fix <F> --candidate <H>
```

It only reads and compares: one `git diff-tree` of F and one of H in an explicit
local repository with complete objects, three full lowercase 40-hex IDs. It never
restarts, snapshots, pushes, tags or changes an rc. F must have exactly one parent;
H's sole parent must be R; the raw bodies must be identical (every path, mode and
old and new blob); every record must be `M` with mode `100644` on both sides and
different blobs, in a direct C# file of `server/Application/Services/` or
`server/Application/Interfaces/`, or a direct `*Store.cs` of
`server/Infrastructure/Data/`. Exit 0 prints one `hotfix-check: ok` line with R, F,
F's parent, H, the count and the paths, scope `source-equality`. Exit 1 prints one
`hotfix-check: refused reason=<reason>` line (`git-unverifiable`, `identity`,
`fix-parent`, `candidate-parent`, `difference`, `framing`, `edit`, `scope`); exit 2
is usage. A pass proves source equality only: never review, database identity,
runtime compatibility or activation. Review owns semantic changes hidden behind
admitted names.

### 1. Establish the incident and build the candidate

1. **Orchestrator and deployment owner** identify the production endpoint, single
   writer, database and current release line from the deployment record and exact
   remote ref. Record fresh `GET /health` 200 and `GET /api/version` with full
   `version` **R** and `land-v2`, the last healthy release receipt, canonical branch
   and clean HEAD equal to R. Confirm the old build and database belong together.
   Unavailable, dirty, ambiguous or untraceable builds go to recovery. Never infer R
   from a runner, a branch name or the latest tag.
2. **Fix owner and independent Final reviewer** identify F, the exact landed
   production commit on master, from the review and post-land receipt. Check
   `git merge-base --is-ancestor <F> origin/master`, review its single-parent diff
   and prerequisite chain against R. Require a bug in existing code, the original
   red/green evidence and a safe, discriminating feature probe with expected old and
   new observations, and name an isolated test or reproduction usable on the picked
   build. Refuse missing prerequisites, bundled work, any schema, EF model,
   migration, DDL, backfill, persisted-format or irreversible write change, public or
   wire contract change, runner capability or rollout dependency, client, gateway,
   configuration, build or startup-path change. Inspect behavior even inside
   admitted files. Route startup picks through [startup-path rc picks](#startup-path-rc-picks)
   and all excluded changes through ordinary integration.
3. **Release owner** records the D-1 choice (fast-forward of the current line at R,
   or a separate cut from R), the exact rc destination and expected old tip R or a
   new unoccupied name, and coordinates with the active qualification owner.
   **Orchestrator** assigns an isolated worktree with `--start-ref <R>`. **Pick
   author** runs `git cherry-pick -x <F>` once, commits via that pick and pushes only
   the assigned task ref. Record HEAD **H**. A conflict, empty pick, local amendment,
   extra prerequisite or second commit ends this attempt. Never merge the source
   branch. A busy target or an already deployed fix calls for triage, not a new pick.
4. **Reviewer** runs `hotfix-check` from a trusted tools checkout containing
   CARD-2687 against a local repository containing R, F and H (the old server need
   not contain the helper). Record the tools SHA, the result line, the full reviewed
   diff, the prerequisite verdict and independent approval of H. Verify the fix on
   the candidate with the named reproduction and a protected negative case. When the
   tests live only on master, use a separately owned test-only replay on R and H or
   an external behavioral probe, and label any replay SHA separately. Never add the
   tests or tooling to H or transfer replay credit to H.

### 2. Publish and qualify that same commit

1. An **explicitly commissioned Merge** owns the named target. For an existing line
   start at its current tip R and use `git merge --ff-only <H>`. For the authorized
   new cut use H as the cut pin from R. Observe
   [Merge verification](orchestration-loop.md#merge-verification-is-short-2026-11-18)
   and the [strict cut receipts](orchestration-loop.md#rc-cut-receipts). If gates
   require further tracked changes, repairs or unavailable tooling on this pin,
   leave the one-fix path. No suppressed checks, synthetic merge commit or
   incidental index refresh in H.
2. Only that Merge publishes the exact pin, fast-forward or new ref only, with
   `git push origin HEAD:refs/heads/<rc-line>`, and confirms it with
   `git ls-remote origin refs/heads/<rc-line>`. Stop for movement, collision,
   ambiguity or divergence. Never force, rebase a reviewed pin, or use an ordinary
   master land for the rc port.
3. **Qualification owner** follows
   [Impact](#impact-qualification-and-human-publication-card-2607) and the
   [rc operating procedure](../.claude/skills/antiphon-rc-qualification/SKILL.md):
   journal `release-candidate --ref <rc-line> --release-root <root>` at H with the
   candidate's own checkout and scripts. Only the human may stop an active
   qualification; wait for its lock. For a fresh line use
   `impacted-classes --range <R>..<H> --release-uncapped --json` with first-cut
   Impact and no carry, only if R is an admissible baseline per the ordinary Impact
   rules; otherwise use the approved earlier ancestor covering all owed work, or
   refuse. For an eligible
   same-line repair use the restart planner, prior failures first and only validated
   carry. Never import a later or divergent run.
4. Require the matching journal, run ID, full pin, completed Windows execution,
   coverage, report delivery, successful exits and the
   [Linux packs](#serialising-the-two-lanes). The **human release owner** inspects
   `publish-release --candidate-id <id> --impact-run <run> --release-root <root> --checkout-root <checkout> --what-if`
   and confirms admission and current rc designation at H. No write-mode publisher
   here. Red, missing proof, a moved pin or pending native work leaves R serving.
   Preserve the run and route failures to Debug; only a new qualified pin can
   replace this one.

### 3. Snapshot, build and activate

1. **Operator** opens the window. Any failed check refuses the window:
   1. Open an independent native Windows PowerShell session outside agent Job
      Objects, then `Set-Location C:\src\Antiphon` (the canonical main checkout,
      never a linked worktree).
   2. Confirm the rollback owner has an independent shell, the old source, the
      receipts and an authorized way to recover even if the API cannot dispatch. If
      recovery depends solely on this server staying up, refuse the window.
   3. Follow [restart ownership](orchestration-loop.md#orchestrator-operational-autonomy-restart-rollout).
      Confirm no queued or active land and no conflicting maintenance.
   4. Exclude concurrent deployments and database maintenance: the deployment and
      database owners confirm none is running or due in the window. Record their names.
   5. `Test-Path logs\apphost.restart.lock` and `Test-Path logs\apphost.launch.lock`
      both print `False`.
   6. `Test-Path C:\Antiphon\runner\phone-home.json` prints `False` (no phase-2
      phone-home config).
   7. `git status --porcelain` prints nothing (no half-reset tree or unowned change).
   8. `git rev-parse HEAD` and `(Invoke-RestMethod 'http://localhost:17202/api/version').version`
      both print R.
   9. `git ls-remote origin refs/heads/<rc-line>` prints H.
   10. Record runner identity and eligibility, the baseline for step 3.5:
       `Invoke-RestMethod 'http://localhost:17202/api/session-runners' | ConvertTo-Json -Depth 8`,
       then `scripts\antiphon.cmd runner-drain status --runner-id <runnerId>` for each
       phone-home runner (`runnerStoreId`, `buildVersion`, `dispatchEligible`,
       `acceptingNewWork`), then `(Invoke-RestMethod 'http://localhost:17204/capabilities').build.commitSha`
       for the desktop runner.
2. **Database operator** proves the snapshot source is the database the AppHost
   uses, then snapshots it. Run each command alone at R and inspect its result. Any
   discrepancy stops before the checkout changes:
   1. `$null -eq [Environment]::GetEnvironmentVariable('ConnectionStrings__DefaultConnection','User')`
      and the same with `'Machine'` both print `True` (nothing overrides the
      AppHost user secret).
   2. `scripts\antiphon.cmd deploy-local --report`, with no `--pg-container`
      override. Require exit 0 and `DEPLOY VERDICT: ok`. This proves the AppHost
      user secret's endpoint is published by `antiphon-server2-postgres-postgres-1`
      on the verified `antiphon-server2` SSH Docker context. The admitted delta
      leaves the migration tree identical at H.
   3. Read the AppHost database name, never the password, and record it as `<verified-db>`:

      ```powershell
      $b = [System.Data.Common.DbConnectionStringBuilder]::new(); $b.ConnectionString = (Get-Content "$env:APPDATA\Microsoft\UserSecrets\aspire-antiphon-apphost\secrets.json" -Raw | ConvertFrom-Json).'ConnectionStrings:DefaultConnection'; $b['Database']
      ```

   4. Pick `<window-dir>`: unused, owner-private, under an existing approved backup
      parent, outside sync and source.
   5. Preview, and require `step source: target=server2 container=antiphon-server2-postgres-postgres-1 context=antiphon-server2`
      and `-d <verified-db>` in the `step dump` line:

      ```powershell
      scripts\antiphon.cmd postgres-snapshot --target server2 --plain --database <verified-db> --destination <window-dir> --what-if
      ```

   6. Snapshot. Require exit 0, one fresh `antiphon-<utc>.dump` and a matching
      `snapshot-status.json`:

      ```powershell
      scripts\antiphon.cmd postgres-snapshot --target server2 --plain --database <verified-db> --destination <window-dir> --execute
      ```

   7. Drill. Require exit 0 and a scratch-only restore of that dump with matching
      bytes and a plausible table count:

      ```powershell
      scripts\antiphon.cmd postgres-snapshot --target server2 --plain --database <verified-db> --destination <window-dir> --restore-drill --execute
      ```

   `server2` is the snapshot tool's database target. Never default to desktop,
   supply `--container` or copy a plain dump to a sync service. No live restore.
3. **Build owner** proves AppHost builds on native Windows at H while R still
   serves: reuse an equivalent exact-pin qualification build receipt, or in a clean
   isolated build checkout at H run
   `scripts\antiphon.cmd build-slot --label hotfix-apphost -- dotnet build Antiphon.AppHost "-p:SourceRevisionId=<H>"`.
   Never start that copy.
4. **Operator or authorized orchestrator** follows the
   [canonical runbook](apphost-runbook.md#first-start-and-apphost-restart): fetch the
   named rc ref, advance the clean local tracking branch by fast-forward only (or the
   operator selects the approved new tracking line at H without moving any existing
   ref), require canonical HEAD H and run
   `scripts\antiphon.cmd restart-apphost --expected-server-sha <H>` with defaults.
   No master pull, reset, detached task checkout, worktree override, copied
   binaries, second launcher, nested slot or `--no-build`.
5. **Deployment owner** requires exit 0, dashboard and client, fresh health 200,
   canonical HEAD and production `/api/version.version` both exactly H, `land-v2`,
   `verify-dev-stack --skip-browser`, authenticated service access, runner identity
   and eligibility unchanged from the step 3.1 baseline, and the agreed feature
   result, then `deploy-local --report` again with unchanged history. A healthy predecessor, a descendant or an accepted
   request alone cannot pass. Use only an approved canary for live evidence; never
   start or replace a person's conversation as a test.

### 4. Recover and reconcile

- **Before shutdown** a refusal withholds activation and leaves the old service
  serving; resolve the rc disposition with the release owner. **After an attempted
  restart** record the actual service identity and handle exits as in
  [AppHost locks and exits](apphost-runbook.md#apphost-locks-and-exits). No blind
  retry, lock deletion or automatic revert on an infrastructure timeout.
- **Checkout already at H, restart refused before shutdown.** Step 3.4 moved
  canonical HEAD to H but R still serves, so any relaunch would start H without the
  step 3.5 gates. The operator, in the canonical checkout, under the
  [maintenance procedure](apphost-runbook.md#scheduled-tasks-and-deliberate-downtime):
  1. Record the mismatch in the incident: `git rev-parse HEAD` (H) and
     `(Invoke-RestMethod 'http://localhost:17202/api/version').version` (R).
  2. `scripts\antiphon.cmd set-apphost-maintenance` (stops watchdog relaunch).
  3. `Disable-ScheduledTask -TaskName 'Antiphon AppHost'` (stops logon relaunch).
  4. Record a restart hold in the incident and tell every orchestrator: no
     `restart-apphost` until the release owner lifts it.
  5. When the window resumes at step 3.4 or recovery ends, run
     `Enable-ScheduledTask -TaskName 'Antiphon AppHost'`, then
     `scripts\antiphon.cmd set-apphost-maintenance --clear`, and lift the hold.
- **H does not start and the server is down.** Nothing that needs this server can
  run (dispatch, recovery tasks, receipts):
  1. The independent recovery owner from step 3.1 takes over from their own shell.
  2. Record the restart exit code, `Invoke-WebRequest 'http://localhost:17202/health'`
     and the recorded last healthy pin R with its release receipt.
  3. Apply steps 2 to 4 of the case above so nothing relaunches H.
  4. Follow the attributable-regression recovery below from that shell; K's
     tree must equal R's.
  5. Missing authority, inability to qualify or unavailable server-dependent checks
     require operator incident recovery. Record what is missing. Never invent a
     receipt for a check that did not run.
- **Attributable regression.** Follow [forward recovery](apphost-runbook.md#failed-startup-path-pick):
  a separate recovery task at the unchanged tip H runs `git revert --no-edit <H>`,
  gets independent review and requires the result **K** to have sole parent H and
  `git diff --exit-code <R> <K> --` to be empty. Publish K through an authorized
  Merge, qualify it afresh and repeat the database and restart gates at K. No
  history reset, tag movement, EF Down or database rewind; a data incident needs a
  separate human restore decision.
- **Release owner and Merge** track R, F, H, any K and the displaced rc through the
  next cut and follow [rc-to-master integration](#merging-the-rc-line-into-master-merge-role)
  with a real merge commit. Never cherry-pick an already present fix twice. Before
  the next rc can supersede H require an ancestry or reviewed equivalent-diff
  record, the regression test and its negative control passing there, normal
  qualification and verified activation.

## Release versions

Release tags are semantic versions `vMAJOR.MINOR.PATCH[-rc.K]` (operator steer, 2026-12-01).
Only MINOR is a date:

| Part | Meaning |
|---|---|
| MAJOR | A positive integer from the repository-root file `version.json` (`{ "major": 1 }`), bumped only on demand for a breaking change. The first major is `1`. |
| MINOR | The UTC cut date as `YYYYMMDD`, for example `20261201`. It is a plain SemVer integer, so dates order numerically. |
| PATCH | A counter per MAJOR and MINOR from `0` (the old daily `N`): the first release cut on a UTC date is `0`, the next `1`, and the next date starts at `0` again. |
| `-rc.K` | Pre-release `K` of that PATCH, a positive integer. Promotion drops it. |

Examples: `v1.20261201.0-rc.1`, `v1.20261201.0-rc.2`, final `v1.20261201.0`, then
`v1.20261201.1-rc.1` the same day and `v1.20261202.0-rc.1` the next. SemVer precedence
orders them `v1.20261201.0-rc.2 < v1.20261201.0 < v1.20261201.1-rc.1 < v1.20261202.0-rc.1 < v2.20260105.0`.

A two-part tag (`v1.20261201`) is never produced: SemVer needs all three parts, so the
first release of a date is `.0`. The parser refuses a two-part tag (`tag-shape`), because
it would be a second spelling of the `.0` release.

**Legacy tags.** Tags cut before the change (`v2026.10.15.1`, `v2026.10.15.2`) keep the
CalVer spelling `vYYYY.MM.DD.N[-rc.K]`. They still parse, they are never renamed, and
they order before every semantic version: read `vYYYY.MM.DD.N` as `0.YYYYMMDD.N`.
`ReleaseGateTags.Compare` implements this order. A legacy tag occupies no PATCH of a
semantic version on the same date, and a legacy pre-release promotes to its legacy final.

**The major file.** The current major is `version.json` at the repository root, exactly
`{ "major": N }` with one key and a positive integer. The publisher reads it from the
tested commit (`git cat-file blob <sha>:version.json`), never from the working tree, so a
candidate is tagged with the major its own source declares. A commit without the file
refuses `version-file-missing`; any other content (another or misspelt key, a string, zero,
extra keys) refuses `version-file-malformed`. Both refusals happen before a tag is reserved.
There is no default major. A bump is a one-line commit to `version.json`, made by the
operator together with that major's release note (next section); nothing bumps it
automatically. The name sits beside `global.json`; the repository uses no versioning tool
that also claims `version.json`. The file is owned in `scripts/lib/rc-input-owners.json` as a
forced-full root, so a major bump qualifies the whole rc input set.

## Major versions and upgrades

**Contract.** Before upgrading to a new MAJOR, run the **highest release of the previous
major** at least once against every existing installation: each database, and each
restored backup you may start later. That release applies every migration and one-time
data conversion the previous major still carries. The new major may delete them.

Each major's release note (under `docs/release-notes/`) names the minimum version to run
first, for example "before `v2.*`, run `v1.20270310.2`". Minor and patch releases within a
major need no such step. The first precedent is the migration baseline
([release note](release-notes/2026-11-28-ef-migration-baseline.md),
[Baseline and legacy chain](database-migrations.md#baseline-and-legacy-chain)): the squashed
build refuses a partial migration history and names the minimum version to run first.

**Startup enforcement (CARD-2206).** On a major bump, set
[DatabaseRelease.MinimumVersion](../server/Infrastructure/Data/DatabaseRelease.cs)
to the exact final tag in the release note in the same commit as `version.json`.
The minimum for major 1 is `null`, which admits unstamped databases. Startup uses the
release gate's full tag order, including the patch and any rc suffix. An existing
installation without a stamp counts as major 0. On an empty database the first
tagged start records `installing <tag>` with the new migration history. If
interrupted, restart that exact release to finish the installation. Only a
completed tag can meet the minimum for a later major.
For an older installation, `database-release-too-old` names the required release.
Run that release once and verify its [database stamp](database-migrations.md#baseline-and-legacy-chain)
before trying the upgrade again.

For a release build, supply the exact tag for the source SHA. Pass
`--build-arg RELEASE_TAG=v1.20261225.0` alongside `SOURCE_REVISION` for the server
image, or `-p:InformationalVersion=v1.20261225.0+<sha>` alongside
`-p:SourceRevisionId=<sha>` for a direct publish. These are examples. The server
checks the major against the embedded root `version.json`. A checkout, a SHA-only
build or a tag for another major skips the release check and stamp. Never infer a
release from a branch name or an ancestor tag.

### Removed in the next major

Run the last release of the current major (`v1.*`) first. These one-time conversions, and
the deprecated configuration aliases, run in that release and are deleted in the next major:

| Conversion | Where it runs | Why it is not an EF migration | Card |
|---|---|---|---|
| `AgentTuiSecretMigrator` (`server/Application/Services/AgentTuiSecretMigrator.cs`) converts the TUI secrets of profiles in `ManagedEnvironment` mode into global API keys | Server startup (`server/Program.cs`), after database seeding on every start | It decrypts and re-encrypts with the application's DataProtection keys, which a migration cannot reach | CARD-0114, CARD-2243 |
| `AgentTuiProfileImporter`'s agent backfill (`BackfillAgentsAsync` in `server/Application/Services/AgentTuiProfileImporter.cs`) gives agents created before TUI profiles (`TuiProfileId` null) the installation default profile and maps their legacy model level. The profile import itself stays: it is first-run setup for fresh installs | Server startup (`server/Program.cs`), on every start when `ImportProfilesOnStartup` is set | The default profile and the legacy model mapping come from configuration and the runner catalog, which a migration cannot read | feature 011 |
| `DataProtectionSettingsBinder` (`server/Application/Settings/DataProtectionSettings.cs`) reads the deprecated configuration keys `AgentTui:KeyRingPath` and `AgentTui:KeyProtection:*` (env `AgentTui__KeyRingPath`, `AgentTui__KeyProtection__*`) as aliases of `DataProtection:KeyRingPath` and `DataProtection:KeyProtection:*`. Removing it retires the old keys; a machine still setting them must switch to the `DataProtection` names first | Server startup (`AddAntiphonCore` in `server/Composition/AntiphonComposition.cs`), on every start; each old key in use logs one warning | It is a configuration rename, not data: the values live in host env files and `appsettings.*.json` the repo does not own (docs/agent-credentials.md, Key ring settings) | operator steer 2026-12-01 |
| `RunnerDefaultSettingsService`'s legacy import (`EnsureInitializedAsync` in `server/Application/Services/RunnerDefaultSettingsService.cs`) copies the legacy `Delegation:DefaultRunnerId` key into runner-default revision 1. Removing it also retires the key; fresh installs start with no global default | Lazily, on first use, once per database | The value lives in configuration, not in the database | CARD-0710 |

Add an entry here when a new one-time conversion needs the running application, and
delete the code and its entry when the next major is cut.

### Activating legacy TUI secret conversion

The server restart activates the conversion using the installation's Data Protection
ring. This change adds no EF migration. Before first activating on a database with
pending profiles, pause ordinary writes, stop the previous server writer, and take a
coordinated protected snapshot of the database and its ring. Start one server writer
on the new build. Verify the expected SHA at `/api/version`, `/health`, the pending
count at `/metrics/agent-tui`, and the bounded startup conversion and refusal records.
Resolve pending profiles before retiring the legacy stores in the next major.

During the write pause, rolling back requires stopping the new writer and restoring
the matching pre-conversion database and key-ring snapshots before starting the previous
binary. The previous binary cannot resolve global-qualified references. After ordinary
writes resume, prefer roll-forward repair. A later rollback requires the deployment owner's
recovery procedure to preserve and reconcile intervening writes before restoring a snapshot.
See [key custody](agent-credentials.md#5-key-custody).

## Cutting, testing and publishing a candidate

| Script | Job |
|---|---|
| `scripts\antiphon.cmd release-candidate --ref <ref>` | Journal an existing `rc/YYYY-MM-DD` tip, or keep today's create-only push for a legacy stamp ref. An omitted `--ref` refuses. |
| `scripts\antiphon.cmd release-image-proof --sha <pin> --context <docker-context> --output <candidate-folder>` | Build and probe all four images [before the cuts](#before-the-cuts-card-2872). |
| `scripts/release-cut.ps1` (`scripts\antiphon.cmd release-cut --ref <rc/YYYY-MM-DD>`) | The lane entrypoint: journal the named rc ref, run the `rc` profile on it and publish only on RC complete-green. The script is the launcher Windmill starts; the lane is the `release-cut` command, which runs the candidate, the rc run and the publisher in one process. |
| `scripts\antiphon.cmd publish-release --candidate-id <id> [--impact-run <runId>] [--what-if]` | On a long-lived id, write `vMAJOR.YYYYMMDD.PATCH-rc.K` and a GitHub pre-release at the tested SHA. A legacy stamp id still publishes a final tag directly. |
| `scripts\antiphon.cmd promote-release --tag <vMAJOR.YYYYMMDD.PATCH-rc.K> --candidate-id <id> [--what-if]` | Write final `vMAJOR.YYYYMMDD.PATCH` at the same peeled SHA. It does not delete the pre-release tag. A legacy `vYYYY.MM.DD.N-rc.K` promotes to `vYYYY.MM.DD.N`. |
| `scripts\antiphon.cmd release-status` | Is the running build a published release? Read-only. |
| `scripts\antiphon.cmd register-release-gates` | Idempotent Windmill registration front door. |

`release-candidate`, `publish-release`, `promote-release`, `release-status` and `register-release-gates` are commands of
`antiphon-scripts` (`scripts/antiphon` from sh); the release gate is C# in `scripts/lib/Antiphon.Nightly`
(`ReleaseCandidate.cs`, `ReleasePublish.cs`, `ReleasePromote.cs` and their host `ReleaseGateHost.cs`, over
`ReleaseGateRemote.cs`, `ReleaseGateJournal.cs` and `ReleaseGateTags.cs`). The lane is `ReleaseCut.cs` (the `release-cut`
command): `scripts/release-cut.ps1` keeps its parameters for Windmill and passes them to the command as kebab-case flags
(`-Ref` is `--ref`, `-SkipPublish` is `--skip-publish`); it refuses a `-SeamsPath` (exit 3, `seams-path-unsupported`) and an
explicitly blank `-ReleaseRoot`, `-CoordinationRoot`, `-RemoteUrl` or `-Repository` (exit 2). The command prints its
`[release-cut]` lines (with the candidate's, the run's and the publisher's), then one JSON record (`candidateId`, `ref`,
`sha`, `scheduleSlot`, `windmillJobId`, `tested`, `published`, `tag`, `refusal`, `exitCode`, then `selection` once an
attempt is sealed); its exit code is the record's.

The candidate prints its `[release-candidate]` lines, then one JSON line (`candidateId`, `ref`, `sha`, `pushed`, `resumed`,
`refusal`, `exitCode`); it exits 0 when journalled (or with `--what-if`), 1 on a clone, fetch, push or SHA failure, 3 on a
refusal. The publisher and promoter flags are the old scripts' parameters in kebab case (`--release-root`,
`--checkout-root`, `--repository`, `--expected-policy-hash`, `--required-suites a,b`, `--antiphon-api-url`); the commands
read `ANTIPHON_API` when `--antiphon-api-url` is not given, and `ANTIPHON_RELEASE_GATE_TEST_MODE`. Exit 0 published,
promoted, resumed or `--what-if`; 1 a remote write (or the promotion's journal record) failed; 2 usage; 3 refused. Both
print their `[publish-release]` or `[promote-release]` lines, then one JSON line.

**Cut.** The release ref is `rc/YYYY-MM-DD`, with an optional `refs/heads/` prefix.
The first step on a new pin is the generated-file check of the
[Impact procedure](#impact-qualification-and-human-publication-card-2607), step 1; a red check
refuses the pin before any test run.
A legacy stamp `release/rc-YYYYMMDDTHHMMSSZ` remains valid. `release/current` and any
other shape refuse. The full SHA is pinned **once** and written to the candidate journal
before any remote update. There is no force push, and tags are never deleted or moved.
A long-lived ref must already exist on the remote; the cut journals that tip and does
not create the branch. An omitted ref refuses `rc-ref-required`. A stamp ref keeps
today's create-only push: an existing remote stamp at a different SHA is a hard refusal,
there is no repair commit on that stamp, and the same journal/ref/SHA is an idempotent
resume. A lost push response is resolved by re-reading the remote rather than pushing
again under a new identity. The producer clone must be owned: the canonical checkout, a
linked worktree and an unmarked clone are all refused.

**Test.** `nightly-run.ps1 -Profile rc -Trigger rc -Ref <candidate> -ExpectedSha <sha>` runs
against `C:\Antiphon\releases\checkout` and the candidate's private state root. `-Profile`,
`-ExpectedSha`, `-CandidateId`, `-ReleaseRoot` and `-CoordinationRoot` survive the
wrapper -> core -> self-reexec -> tests hops. Before tests and again before publication, the
checkout HEAD, candidate journal and remote ref are compared to the pinned SHA. A moved
ref fails that run (`remote-candidate-moved`) and is never retested under the old candidate
id. The long-lived line may move after a successful tag; the next SHA is a new candidate id.

The nightly bootstrap sets `core.longpaths=true` in its owned clone before reset and
cleanup (and during a new clone). Windows' `LongPathsEnabled` alone does not opt Git
into long fixture paths. Its `git clean -fdx` excludes the root
`.antiphon-nightly-owned` and `.antiphon-release-owned` files, preserving their bytes
for the self-reexec and later ownership checks. It also keeps `/bin-launcher/`, every
`bin/` and `obj/` directory outside `node_modules`, and `/client/node_modules/` whole, so
the next `dotnet build` and client install are warm; every other untracked or ignored file
is removed. An unmarked existing clone still
refuses; do not mark an arbitrary clone to bypass that check. Recovery of a proven
release checkout must retain the failed run's evidence and verify its origin and
exact HEAD. The documented `-NoSync` hop can run a separately prepared, cleaned,
marked checkout at the pinned SHA; recheck the remote and candidate journal before
commissioning it. A durable bootstrap repair also needs to reach the rc line before
ordinary syncing runs use that line's script.

A `-NoSync` hop does not set `core.longpaths`. The `qualification-launch` command, the `-NoSync`
branch of `nightly-run.ps1`, and `qualification-preflight` refuse reason
`longpaths-not-enabled` unless `git config --local --get core.longpaths` is `true`.
The fix command is `git -C <checkout> config --local core.longpaths true`.
The `release-candidate` command passes `-c core.longpaths=true` on `git clone`. The worktree
guard passes the same override on `worktree add` and `worktree remove` and keeps
git's own text in the failure.

**Fix.** A bug or test fix for code already on the rc line lands on that line. A feature
or refactor stays master-only. The failed run's evidence is kept. The line's new tip is
tested from scratch under the rc profile. A partial run or a green under a different
policy is never reused.

**Publish.** Only on RC complete-green, and only after the gate re-validates the candidate
journal, profile/policy hash, every required suite result, report delivery and the remote
candidate SHA. Diagnostic, `-NoReport` and seam-driven runs are refused outright. For a
long-lived candidate id the reserved name is `vMAJOR.YYYYMMDD.PATCH-rc.K` (`N` below is
PATCH), dated by the
publisher's UTC clock sampled once per attempt. The branch-derived candidate id
and `cutUtc` remain unchanged. Fresh remote tag inventory and journal reservations
jointly occupy numbers; a remote final closes its `N`, including hand-published
and lightweight finals. While the UTC day
matches, the next new SHA on that day uses the same `N` and the next `K`. After a final
tag exists for that `N`, or the UTC day changes, the next pre-release starts the next free
`N` at `K=1`; the first `N` of a day is `0`. The same candidate/SHA reuses its reservation across midnight and
refuses conflicts without renumbering. Numbers are counted per MAJOR and date: a legacy
`vYYYY.MM.DD.N` tag on the same date occupies no PATCH. A legacy stamp id still uses its
stamp date for a final `vMAJOR.YYYYMMDD.PATCH` and publishes it directly, without
`--prerelease`.

The pre-release sequence, each transition journalled **before** the next begins:

1. reserve `vMAJOR.YYYYMMDD.PATCH-rc.K` in the publication journal
2. create the local annotated tag at that SHA
3. push that tag alone, never with `--force`
4. verify the peeled remote target equals the tested SHA
5. `gh release create <tag> --verify-tag --draft --prerelease --notes-file <file>`
6. upload `release-manifest.json` and the sanitized verification summary
7. read tag and asset digests back
8. publish the draft, then persist the release id and URL

`scripts\antiphon.cmd promote-release` then writes `vMAJOR.YYYYMMDD.PATCH` at that same peeled SHA. It
replays the Impact proof and checks the published digests for Impact. For Full it
revalidates the pinned authority, Full ledger, source-tree hashes and release-card
readback on every attempt, including an already-matching final. Its explicit
`--repository` and `--antiphon-api-url` inputs follow the publisher's defaults.
The authority checks two source-tree digests, `lib/Antiphon.Nightly` and
`../src/Antiphon.IO.WriteBehind`, relative to `scripts/`. The first includes the
publisher and promoter. The shared tag parser `lib/ReleaseGateTag.cs` sits outside
both trees and has no separate authority key. Candidates cut before the parser
moved still verify against the same two keys. Extra entries for deleted scripts
in older records are ignored.
Do not insert a new digest into old evidence. Promotion
refuses when the final tag already exists at another SHA, when the pre-release tag is
missing, or when the peel is not a full 40-hex SHA. It does not delete the pre-release
tag or its GitHub pre-release, and it does not restart anything.

Promotion requires one published reservation with the exact candidate id, full
SHA and pre-release tag, nonempty release id/URL, and no conflicting recorded
final. A missing, malformed, duplicate, mismatched or unpublished reservation
refuses before either tag creation or same-final success. Recording revalidates
the tuple, atomically writes the final name, and reads the row back. A post-push
recording failure returns `promotion-journal-write-failed` and reports the
verified remote tag without claiming completed promotion. A retry validates
authority and reservation again, then records the same final without another
tag write. Direct tags without a supported peel refuse `tag-peel`.

These changes are master-only. An rc checkout needs a separately commissioned,
reviewed backport before its release entrypoints can use them; master landing
does not update running rc tooling or qualify the release workflow.

A retry resumes the same journal. Same tag/SHA/manifest is success or recovery; any mismatch
is a hard refusal. A tag with no published release stays **pending**, not released, and so
does a draft missing its assets. Tags are never deleted or moved, and another release's
evidence is never overwritten. After an ambiguous timeout, remote state is re-read before
another write; a crash after publication but before local acknowledgement recovers the
existing release id rather than allocating another `N`.

The manifest carries only allowlisted fields - schema version, repository, tag, candidate
ref and full SHA, native run and Windmill job/slot ids, UTC start/end, policy/profile/script
hashes, build and bundle hashes, per-suite discovered/required/executed/passed/failed/
skipped/excluded counts, exclusion reasons, summary digest and build-reported capabilities.
Capabilities are read from the candidate's own isolated server identity probe, never from the
production server and never from a copied constant. Raw logs, credentials, hostnames and
transcripts never reach a public asset.

Release notes name the commits since the prior published tag, card references where present,
test counts, profile and exclusions, evidence identities and the previous release. The first
release says there is no earlier release.

## RC admission counters (CARD-1891)

Historical carry admission is inert. A sealed TRX is eligible only when `total`, `executed` and `passed` equal the case count, and when `failed`, `error`, `timeout`, `aborted`, `notExecuted`, `inconclusive`, `passedButRunAborted` and `disconnected` are each the text `0`. A missing attribute is not zero. The reason is `admission-trx-counters`. Each result outcome must still be `Passed`. A planner pass label is not admission evidence.

## Tag and promotion backing (CARD-1820 S5, decision D-5)

A human tag or promotion is backed only by an answer from `Antiphon.Nightly.RcTagBacking.Test` over an admission envelope chain (`antiphon-rc-tag-chain-v1`):

- `full`: the tagged SHA itself has an admitted all-executed Windows Full. Carried count is zero, there is no open failure and no shadow discrepancy, and the run is not a seed. The exact Full has no seven-day age limit. Its completed time is required. A null `anchorCompletedAtUtc` answers `not-backed(full-time-unknown)`. A completed time later than the document's `utcNow` by more than `RcTagBacking.ExactFullClockSkew` answers `not-backed(full-time-in-future)`. That skew is the named constant `ExactFullClockSkewMinutes` (5). A completed time at that bound, or inside it, stays `full`. The clock is the document field `utcNow`, not the host clock.
- `chain-to-full(anchor, age)` is compiled off. `RcTagBacking.ChainFormEnabled` is a compile-time constant false until a CARD-1836 D-8 producer of trusted shadow cuts exists, so the chain form stays off until that producer lands. A chain of carried or shadow runs that bottoms out in an admitted all-executed Windows Full, with every link admitted, no shadow discrepancy and no open failure, an ancestor anchor, and an anchor age strictly under 7 days, answers `not-backed(chain-form-disabled-until-trusted-cuts)` when at least two distinct trusted-cut records are present. It does not answer `chain-to-full`. Age greater than or equal to 7 days is `chain-older-than-seven-days`, the same bound as the coded `full-anchor-expired` predicate. A chain anchor with a null completed time answers `not-backed(anchor-time-unknown)`. A chain anchor completed after the document `utcNow` answers `not-backed(anchor-in-future)`, with no skew. Fewer than two distinct trusted-cut runIds answers `not-backed(shadow-trust-absent)`. The document integer `trustedShadowCuts` is ignored. Trust, once that producer exists, is the `trustedCuts` list (`runId`, `cutSha`, `admitted`, `executedSamples`) counted by distinct `runId`; the same cut listed twice counts once. `utcNow` is read from the document and is not the host clock.
- `not-backed(reason)`: every other chain. A missing origin is `missing-link`. A carry that never reaches a Full is `carry-without-anchor`. A seed used as the anchor is `seed-is-not-credit`; seeds never give credit. An anchor SHA that is not on the tagged SHA's parent path is `anchor-not-ancestor`. A malformed document, including a thrown reader error, is `chain-invalid`. The public entry does not throw for that input. Nested input at depth 10000 and depth 100000 answers `chain-invalid`. Timestamps are a closed ISO-8601 UTC set ending in `Z` (`yyyy-MM-ddTHH:mm:ssZ`, with a fractional part of 1 to 7 digits). Date-less, offset and local forms are `chain-invalid` on every timestamp field, including an exact Full. Callers compare `RcTagBackingResult.Kind` (`RcTagBackingKind`: `Full`, `ChainToFull`, `NotBacked`) with the enum. `Answer` is the display string. `not-backed(full-time-in-future)` and `not-backed(full-time-unknown)` contain the letters `full` and are refusals. The result constructor and the `Chain`, `Full`, and `NotBacked` factories are internal. Only `RcTagBacking.Test` builds an answer.

The result's `gateCredit` is always false. An envelope that claims `gateCredit=true` is `not-backed(gate-credit-claimed)`. Ledger-basis success stays publication-ineligible (CARD-1836 D-6). No tag, publish, or promote entrypoint calls this rule. There is no PowerShell launcher: nothing calls it yet. The chain is the already-admitted envelope record; this rule does not re-open evidence bundles or grant gate credit.

## Release identity is not local activation

`/api/version.version` remains the built SHA and `capabilities` remain feature probes; no new
web route and no change to NuGet or SDK assembly versioning. `scripts\antiphon.cmd
release-status [--release-root <dir>] [--version-url <url>] [--sha <sha>]` looks the running SHA
up by **exact** match against published release manifests and prints one JSON line with one of:

- `released` plus the matched tag and URL,
- `unreleased integration build`,
- `unknown` when publication or version data is unavailable (no version answer, an answer
  without a version, or no publication journal).

An ancestor tag, or simply the newest release, is never reported as a newer running SHA's
identity. Creating a release never restarts AppHost or the runner and never checks a tag out
in the main worktree. AppHost and server2 run the current `rc/YYYY-MM-DD` rc tip, never
master. A master-only land is not a restart of those hosts, and this card does not add a
deploy-script guard that probes the tip before a feature release. The rc tip may sit ahead
of the latest tag after a later fix lands. If an operator later deploys a release, require
`/api/version` SHA equality to that tag's peeled SHA and the intended capabilities, using the
[canonical restart runbook](apphost-runbook.md). A server2 runner upgrade that carries the
rc tip follows the staged rolling rollout and keeps dispatching:
[continuous dispatch](docker-stack.md#continuous-dispatch-during-rollout).

## GitHub Actions is not a release prerequisite

Neither candidate admission nor publication depends on Actions being green; they depend on
this profile's fresh native evidence. CARD-0610 owns Actions repair, and the missing CI
signal is stated in initial release notes and qualification. That separation does **not**
waive an overlapping defect: the same client lint failure that reddens CI also reddens this
harness, and it blocks qualification and release until it is repaired on the branch
that owns that code. There is no
baseline-red waiver, retry loop or exclusion created solely to get past a failure. Linux
coverage stays owned by CARD-0590 / CARD-0605.

### Cross-SHA warm parity witness (CARD-2378)

The CARD-2378 cross-SHA warm parity witness is a test only for now:
`CheckpointCrossShaParityTests.C2378_Warm_candidate_agrees_with_the_fresh_oracle` in
`tests/Antiphon.Tests.Checkpoints.Contracts` (the `checkpoint-contracts` suite, which rc Full runs). No CI job
runs it as an rc companion and no CI parity status
is published. It is not a release prerequisite and does not change Windows Full coverage or
publication authority, and no lane earns warm-adoption credit from it yet. The publication gate
is deferred to a follow-up card (follow-up: bind producer-side TRX and report.json digests in the
checkpoint step, then verify those exact bytes).

## Registration (operator-run, S5/S6)

`scripts\antiphon.cmd register-release-gates` (`scripts/antiphon register-release-gates` from sh;
`scripts/lib/Antiphon.Nightly/ReleaseGateRegistration.cs`, which replaced
`register-release-gates.ps1`) is preview-only by default and writes nothing. It takes an
untracked `--profile <json>` with `windmillBaseUrl`, `workspace` (must be `mc`), `tokenFile`,
`repositoryPath` and `projectId`; an inline token, password or secret in that profile is
refused. The token is read from the operator-placed file only for `--apply`, is sent only in the
Authorization header and is never printed, logged or embedded in a script payload, and this
command creates no token. Exit 0 done, 1 a write or readback failed, 2 usage, 3 refused.

```powershell
scripts\antiphon.cmd register-release-gates --profile C:\Antiphon\nightly\release-gates-deploy.json
scripts\antiphon.cmd register-release-gates --profile C:\Antiphon\nightly\release-gates-deploy.json --apply
scripts\antiphon.cmd register-release-gates --profile C:\Antiphon\nightly\release-gates-deploy.json --apply --enable-schedule readiness
```

Registration uses the installed Windmill HTTP API, never a database write. Scripts are
created and read back by hash and content; schedules are always **created disabled**, and
`--enable-schedule <nightly|readiness|rc>` (which requires `--apply`) turns on exactly one. An
idempotent reapply discovers the existing objects, preserves an already-enabled matching
schedule and refuses cron/timezone drift; disabling is always explicit and never an accident
of the disabled creation payload. Enable `nightly` after its manual green and `rc` after RC
qualification. Qualification records the before/after/readback of each command, including a
second apply proving no duplicates.

Trigger provenance is derived from the runner's own schedule context (`WM_SCHEDULE_PATH`
matching the expected schedule path); otherwise the wrapper passes `manual`. An API caller's
`trigger` string cannot manufacture scheduled credit, and a missing schedule context refuses
scheduled credit rather than defaulting to it. RC uses `trigger=rc` plus separate
invocation-source, job and slot fields; there is no master-credit alias.

Planned schedules: master `0 30 0 * * *`, readiness `0 */30 * * * *`, RC
`0 30 8,16 * * *` - all `Europe/London`. Two RC cuts a day are *attempts*, not a guarantee
of two successful releases.

Secret placement, interactive Telegram login and authorization for live notices remain the
operator's, as the [custody rule](nightly-watchdog.md#custody) requires. A Code or Review
delegate does not run these commands against the live workspace.

## Interim verification rounds

`server/appsettings.json` now ships the section explicitly:

```json
"InterimVerification": {
  "Enabled": false,
  "CanonicalRepositoryPath": null,
  "ProjectId": null,
  "StateRoot": null,
  "MonitorFreshMinutes": 60,
  "MaxFileBytes": 65536
}
```

`FullOnly` remains the card default. After qualification the deployed server gets the real
values, through the existing `antiphon-server` user-secrets store under the actual AppHost
service account, or the corresponding `InterimVerification__...` environment on a deployment
without user secrets:

```json
"InterimVerification": {
  "Enabled": true,
  "CanonicalRepositoryPath": "C:\\src\\Antiphon",
  "ProjectId": "<actual Antiphon project GUID>",
  "StateRoot": "C:\\Antiphon\\nightly",
  "MonitorFreshMinutes": 60,
  "MaxFileBytes": 65536
}
```

`Antiphon.AppHost/Program.cs` launches the server as Development but does **not** forward an
arbitrary AppHost configuration section, so putting these values only in AppHost appsettings
does not activate the server. Verify effective behaviour with a real pilot admission and
refusal plus recorded deployment identity. Resolve the project through the board/project API,
not a hard-coded GUID and not the board id; validate the configured canonical path against
the task's repository identity before opt-in; keep Windows backslashes. The configured
canonical path is the qualified repository, not the isolated nightly clone.

### What Interim actually saves

The shipped Interim profile reduces **repeated repair-round verification**. It does not
reduce the final ordinary verification required to land a change, and it is not a weaker
landing policy.

- First rounds are Final. A Clean Final baseline is established first.
- An Interim round selects cumulative changed cases since that baseline (earlier repair cases
  included), unresolved-finding tests and named adjacent smoke, and records every deferred ID.
  Deferred IDs are never marked passed.
- Affected-class ordinary V/R stay in per-task Final: the plan's closed checkpoint rows, the touched and named classes, the batched guards (policy sweep, mechanical contract, TaskPlatformGuidanceTests, layering rows), evidence-diff, merge-tree, and the red/green plus mutant evidence. The whole Unit lane is owned by the nightly backstop and the rc qualification run, not by per-task Final; a failure there gets a Debug task under the rc run-group repair loop.
- Unbounded shared or native impact stays Final.
- Unnamed broad integration/native work and automated E2E run periodically on RCs; a named
  ordinary check is never silently reclassified as "covered by the RC".
- The land latch is unchanged: an exact-SHA Final / Full Review still precedes land.

No claim that activating Interim moves all affected Slow or native tests from Final Review to
the RC gate is valid. Product savings measured so far: **zero minutes, zero dollars**. A plan
and unactivated receipts prove no saving. S5 records comparable Interim and Final
command-correlated costs at one committed source; broader opt-in is a later evidence-based
decision.

### Required before `Enabled=true`

| Artifact | Required content |
|---|---|
| `docs/investigations/<date>-card-0487-nightly-qualification.md` | Accepted CARD-0545 S6 result; deployed code, script/policy hashes, manual full unattended green, later real scheduled full unattended green, all seven suite counts, job/native-run correlation, notification and outage/recovery receipts. |
| `C:\Antiphon\nightly\watchdog-deploy.json` + operator watchdog env/session | Qualifying independent host, correct instance, reachable snapshot; custody local, secrets never committed. |
| `C:\Antiphon\nightly\readiness-config.json` | Expected script/policy hashes, watchdog URL/instance, canonical repository and actual project. |
| `C:\Antiphon\nightly\interim-qualification-receipt.json` | Schema 1; canonical repository/project; committed qualification artifact path and full commit; policy/script hashes; manualRunId, scheduledRunId, scheduledJobId; non-empty recipientEvidenceIds and outageRecoveryEvidenceIds; watchdogInstanceId. |
| `last-complete-green.json` + `last-monitor.json` under the same root | Real scheduled master green for the valid London due day; fresh Healthy/ReadyForDeferral booleans; matching repository/project/hash/native-run/job/watchdog identities. Freshness stays 0-60 minutes; future timestamps rejected. |
| `docs/investigations/<date>-card-0544-verification-pilot.md` | Baseline/subject/selection/card revision, admission and refusal evidence, deferred cases actually run in Final, exact-SHA land, rollback check, measured costs. |
| `docs/investigations/<date>-card-0599-release-gate-qualification.md` | Registration readbacks, full automated RC roster and counts including E2E, two real schedule-slot observations, published tag/release/manifest, exact-SHA status lookup, all exclusions and limits. |

Commit the qualification document **before** writing its full commit SHA into the trusted
receipt. Do not bootstrap readiness by forging `Healthy=true`, accepting a send
acknowledgement as a receipt, or substituting a scheduled RC for the scheduled master
acceptance run.

### Workspace slots before an rc run (CARD-0824 S1)

One slot is cold per rc run, not the whole pool (operator, 2026-12-26). The first Linux qualification task of the run is
created with `scripts/antiphon delegate create --cold-workspace`: its lease removes the native build output of the slot it
gets, so the candidate restores, builds and passes there from empty output. It must be the first one, before any other Linux
task of the run builds. Its brief makes this the first command, before the first `scripts/antiphon` call or build:

```bash
git status --porcelain --ignored | grep -cE '(^!! |/)(bin|obj|node_modules|dist)/$'
```

The task reports the number. `0` proves that the slot was cold; any other number means that it was not, and the proof is
missing for this run. This can happen without an error: while the runner's qualification lock file exists, a cold lease
stays warm and the reset waits. Record the task's id and the number with the run. The other slots keep their output. The
run therefore no longer proves that results from them owe nothing to an old `bin/`, `obj/` or `node_modules/`. When such
residue is suspected in a slot, reset that slot with
`scripts\antiphon.cmd workspace-slots cold-reset --runner <id> --slot <ws-nn> --reason "<why>"`.
One request resets exactly one slot; a list of slots or all of them is refused. Resetting every slot before each run
held the runner's workspace lock for 1 to 13 minutes in December 2026 and made the next build in every slot cold. The
Windows Full run uses its own candidate directory.

A drain alone still permits a reset. The request goes directly to the named runner and reports any failure.

Before the run, read `workspaceSlotPool` in `GET /api/session-runners`. `cold-reset` also prints it: one
`runner=<id> quarantined=<n> open=<open>/<limit>[ degraded]` line for its runner
(CARD-2503), after the reset; `open=unknown` means the row
carries no observation yet and does not change the exit. `quarantined` above 0 or `degraded` is a
stop: do not start the run, record the lines and triage. Once a slot that printed `pending` has released, re-read
`workspaceSlotPool` in `GET /api/session-runners` and the `WorkspaceSlotPoolDegraded` attention item (until the server
carries the observation, watch lease refusals that report `workspace_slot_pool_degraded`). Custody stays unchanged: let the
automatic recheck release what it can, use `workspace-slots release --disposition Pushed` only for published residue, and
never `AcceptLoss` or `Removed` for uncertain work.

## Failure handling and rollback

- **Failed RC:** retain evidence and the incident, publish nothing, fix on the rc line when the defect is in code already there (master-only when it is a feature or refactor), then retest that tip.
- **Failed publication after green:** resume the same journal. Never change tested source.
- **Lost master readiness:** Interim admission and queued launch fail closed; existing owner
  latches persist and require Final. RC green cannot restore eligibility.
- **Rollback:** set pilot policies `FullOnly`, `Enabled=false`, and disable RC scheduling and
  publication. Keep the master and readiness jobs and the watchdog running for evidence.
  Preserve tags, releases, candidate journals and qualification receipts - rollback is never
  destructive.
- **Changed script, profile or hash:** an old qualification does not silently apply. Requalify
  identity and readiness before further Interim admission. Old releases keep their original
  manifest.
- RC job failure is visible in Windmill and in a dedicated `release-gate` board incident. The
  independent watchdog continues to monitor **master only**; there is no independent RC
  scheduler-outage notification. An RC incident can never update or close a master nightly
  incident, and a reporting failure is a failed job with a local durable record, not green.

## Advisory project batches (CARD-1545 first slice)

`scripts\antiphon.cmd select-rc-project-batches --baseline-sha <full sha> --candidate-sha <full sha>`
reads committed files and `tests/rc-project-categories.json`. Its JSON manifest
contains both ProjectReference graphs, direct references, transitive downstream
projects, linked Compile/content inputs, categories and proposed whole-test-project batches.
Use `--output-path <new file>` to retain an intent without overwriting an older one (`--repository-root <dir>` reads another checkout).
The release selection intent records the same data as `projectProposal` when a
baseline and a non-Full request are present. This adds no test execution.

The first slice keeps mixed projects whole. Server/git operations and shared
Claude/Codex/pty projects carry all their categories; no handler extraction or
per-method discovery is implied. Conditional references are conservatively unioned.
Literal imports are traversed without executing MSBuild. Unknown categories,
paths, missing TUnit batch dispositions, unresolved imports/references, cycles and shared build/scripts/policy inputs
fall back to Full. Client and script inputs also fall back to Full.

`mode=Scoped` describes a shadow proposal only: `effectiveMode=Full`,
`coverageScope=Full`, `gateCredit=false`, `executionEvidence=false`. This historical shadow mode executes the full profile. Explicit Impact uses the separate procedure above. This manifest is not a
qualification receipt, unchanged-project proof, or permission to reuse old groups.
Admission of scoped gate credit and shadow/full comparison qualification remain
future CARD-1545 slices; the next full RC run is unchanged.

The advisory inventory separately lists harness-only TUnit executables with reasons.
A TUnit project absent from both the batch list and those dispositions forces Full
and is retained in the proposed full batch list. Literal and wildcard content,
resources and additional files participate in consumer ownership, including files
copied from another project. This inventory does not amend the qualification policy.
