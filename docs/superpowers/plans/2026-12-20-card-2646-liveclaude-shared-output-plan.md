# CARD-2646 — Stage LiveClaude once in Windows checkpoint builds

**Goal.** Eliminate the LiveClaude build that can overwrite
`Microsoft.EntityFrameworkCore.Relational.dll` in the root of the Antiphon.Tests
checkpoint output. Keep the runnable copy in `live-claude-tests/`, the six-test
discovery contract and all strict source and output checks. One Code slice
includes verification design.

## Evidence and ground truth

Fetched `origin/master` at `29a6b276d2831617f65cad9f3c0d7537245c3a6b`.
The reference and staging pair introduced in
`3802191516b69309c46c65d633117a498785ddaf` is still present.
A repository search for `Antiphon.LiveClaude.Tests.csproj` in build definitions
found one consuming project. No intervening fix removes its root build.

The Antiphon card and `scripts/antiphon delegate status cf5b74d9` are the
incident sources. The investigator reports no commit or push. The named
remote branch was absent, so the desktop investigation Markdown and original
Windows logs were unavailable here. These log references come from the card.
Paths below start at the respective run under `.antiphon/checkpoints/`.

| Windows run and pin | Observation |
|---|---|
| `20261220-115131-9c37` at `9b7b18c4b9572a0b4bd47ee6f3d01ab4c99bccf7` | `builds/bin-cut-9d-tests/build.log:84`, .NET Host 26880, 427 s producer, ten rows prevented. Run `20261220-104519-2920` built this pin successfully. |
| `20261220-141729-8842` at `30fe756015923cd935f474a19a2e76cfd18cff8f` | `builds/bin-cut-1ed-tests/build.log:400–411`, .NET Host 60596, 507 s producer, ten rows prevented. MSB3026 retries exhausted, then MSB3027 and MSB3021. |

| Card premise or inference | What the code establishes at the base |
|---|---|
| Fresh output names should isolate the copies. | Each producer owns a fresh directory. Within a producer, `tools/Antiphon.Checkpoints/BuildConfinement.cs:91–99,293–311,614–646` gives the entire graph one absolute `OutputPath`, with artifacts underneath. Head and strict mode use the same rewrite. Strict mode adds the source proof. |
| The reference is private, so LiveClaude only writes to its stage. | `tests/Antiphon.Tests/Antiphon.Tests.csproj:125–127,161,174` requests an ordinary project build as well as staging. `ReferenceOutputAssembly=false` and `Private=false` limit consumption. The SDK still builds the reference. Both projects directly request Relational 9.0.21 at consumer line 33 and `tests/Antiphon.LiveClaude.Tests/Antiphon.LiveClaude.Tests.csproj:20–25`. |
| The failed copy is needed for discovery. | `tests/Shared/StagedHelpers.targets:19–37` compares the producer directory with the consumer output. When shared it explicitly builds the helper again with its own `OutDir`, `BuildProjectReferences=false` and the existing OutDir removal for dependencies. Other layouts copy from the producer's separate output. `tests/Antiphon.Tests/Scripts/LiveLaneInventoryTests.cs:38–55` consumes only the staged DLL. |
| The holder's role or a package mismatch is known. | Windows named two .NET Host PIDs. Neither the role nor the reason for the open handle is established. The common defect is a redundant writer to the exact destination in both incidents. CARD-1367's Linux apphost collision and CARD-2645's ledger reads are separate. |

**Failure mechanism.** In the resolved .NET SDK 10.0.405,
`Microsoft.Common.CurrentVersion.targets:1597–1627,1667–1676,2085–2093,2151–2166`
turns configured references into the command-line build list, defaulting
`BuildReference` to true. The first LiveClaude build reaches
`_CopyFilesMarkedCopyLocal` at lines 5085–5105 with the consumer root as
`OutDir`. A locked destination can defeat that copy before the consumer ever
reaches staging. Removing this invocation eliminates that writer. The consumer
still needs its own Relational DLL.

All five LiveClaude references (project lines 27–31) have other build paths.
Antiphon.Tests directly builds Server, SessionRunner and Messaging.Client.Testing
at lines 91, 109 and 134. SessionRunner references Agents.Pty and
SessionRunner.Contracts at `src/Antiphon.SessionRunner/Antiphon.SessionRunner.csproj:38–39`.
The staged build can keep using these outputs.

## Decisions

- **D-1.** Filter one configured reference in the consumer, after
  `AssignProjectConfiguration` and before the SDK splits the list for building.
  Leave the literal `ProjectReference` and `StagedHelper` intact. Restore,
  `BuildConfinement.cs:759–765,816–836` and static inventory still see the
  same graph. Deleting the reference risks missing assets on a cold build.
  A `ProjectReference Remove` in the project would fail
  `tools/Antiphon.Checkpoints/ProjectWriteRoots.cs:132–140` because it lacks
  an Include. An imported removal also presents an empty Include to
  `scripts/lib/Antiphon.Nightly/RcProjectSelection.cs:337–342,434–442`.
- **D-2.** Match the checkpoint layout on either OS. A rooted path alone also
  matches per-project artifacts builds. Keep ordinary builds, independent
  LiveClaude builds and the common staging target unchanged. Do not move
  outputs, change package pins, suppress copy errors, serialize the graph,
  raise retry counts, inspect or kill holders, or change proof or receipt rules.
- **D-3.** Use the existing reviewed SDK removal mechanism for one literal
  subtraction. `tools/Antiphon.LandGraphAudit.Core/LandGraphPrecheck.cs:247–251,266,1659–1695,2096–2098`
  otherwise refuses the new item type and also rejects arbitrary
  `BuildReference` metadata. Keep the general item and metadata lists closed.
  The separate exact target pin still covers the entire target, including its
  condition (`tools/Antiphon.LandGraphAudit/TargetPins.cs:19–45,142–145,200–201`).
- **D-4.** Prove the duplicate output and its removal on fresh builds. A timed
  lock race cannot supply a reliable red assertion. Under
  [CARD-2590](../../project-context.md#threat-model-operator-decision-2026-11-29)
  outside writers to owned paths are unsupported. Add no repeated scans,
  hashes or process probes. Signed-in read-side observations are notes.

A slot-gated Linux scratch probe used SDK 10.0.405, two project references,
offline restore and `PrepareProjectReferences`. Both references survived in
`@(ProjectReference)` in all five configurations. The SDK build list held both
before the change and only the control after it in the shared layout. Native,
relative and artifacts-only layouts retained both with the change. This checked
item selection only. The Windows build and staged discovery remain to be proved.

## S1 — Remove the root build and preserve staging

Commit and push the witnesses before the fix. Keep each commit unchanged
through its checkpoint.

1. **S1-red.** Change only the two test files under Verification design. Push
   and run CP-1 against the original build definitions and precheck.
2. **S1-green.** Add this target to `tests/Antiphon.Tests/Antiphon.Tests.csproj`
   beside the staging import. Explain why the normal reference must remain
   for restore and why the existing staging build has all five dependencies.

```xml
<Target Name="StageLiveClaudeOnly" AfterTargets="AssignProjectConfiguration"
        Condition="'$(UseArtifactsOutput)' == 'true' and $([System.IO.Path]::IsPathRooted('$(OutputPath)')) and '$([MSBuild]::NormalizeDirectory($(OutDir), artifacts))' == '$([MSBuild]::NormalizeDirectory($(ArtifactsPath)))'">
  <ItemGroup>
    <ProjectReferenceWithConfiguration Remove="..\Antiphon.LiveClaude.Tests\Antiphon.LiveClaude.Tests.csproj" />
  </ItemGroup>
</Target>
```

In the same green commit, add `ProjectReferenceWithConfiguration` to
`SdkRemovalItems` in `tools/Antiphon.LandGraphAudit.Core/LandGraphPrecheck.cs`.
In `TestReviewedSdkRemoval` handle that name separately with typed XML and
ordinal comparisons. Accept only this project, its direct named target with
the indicated hook and layout condition, and its direct ItemGroup's child
with the sole literal Remove attribute above and no children. Keep the
condition on one line in the project and fixture to avoid XML attribute
whitespace differences. Reject other uses, including in the fake-provider
target. Keep the existing four removals,
task-output refusals and target-pin validation intact. Push and run CP-2.

Merge owns the normal [land-graph refresh](../../orchestration-loop.md#land-graph-refresh)
of the new target pin and changed definition records. No bare update of the
checkout, policy changes, hand-edited digests or additional Code runs.

## Existing tests affected

The [CARD-1782 table](../../testing-and-build.md#impacted-classes-card-1782)
and `scripts/antiphon impacted-classes --path` on the four S1 files select
`land-graph-audit-project`, `land-graph-precheck`, `solution-test-project-membership`,
`test-fixture-cleanup` and `test-lane-category`. No Windows-only impact filter.
No migrations, public DTOs or routes, operation labels, remote script functions
or statement budgets change.

| Coverage | Disposition |
|---|---|
| `LiveLaneInventoryInvariantTests`, `LandGraphEvaluationTests` | Two direct methods below. All existing assertions stay. |
| `BuildOutputNestingTests`, `StagedHelperBuildTests`, `LiveLaneProjectIsolationTests` | Helper contents, per-layout staging and project isolation remain unchanged. |
| `LandGraphAuditProjectInstanceTests`, `LandGraphLandRefreshTests`, `TestProjectSolutionMembershipTests` and remaining impact rows | Wider regression coverage belongs to rc. No guard batch in Code. |

## Performance budget

Follow [performance standards](../../testing-and-build.md#performance-standards).
The Windows exact selections have no successful timing sample. The 427 and
507 s failed producers measure lost time. For a size proxy, 54 retained
two-result, green, zero-skip `tests/Antiphon.Tests` rows on Debian 12, 24 cores,
load 4.12–49, runs `20261216-013826-e802` through `20261220-100253-f33c`,
used head mode, analyzers off and granted slots. Join each row to its successful
build by ID. Median paired execution was 608.55 s. Nearest-rank p95 was
832.81 s build, 127.99 s driver and 960.81 s paired, all at
`20261219-204525-7f3c` CP-2, `1d2ec58bb678212c5133e002a679a5af350db586`,
load 30.92. Combined admission p95 was 210 s, separate from execution.

- Each row is its own Windows run and batch. Allow 520 s build, 75 s host
  startup/discovery, 10 s for V-1, 15 s for V-2, 10 s teardown and 30 s
  typical admission, about 11 minutes each. Two distinct source SHAs need
  two builds. Ordinary floor 22 minutes. Keep both methods together per SHA.
- This is the server test build and its staged Claude runner dependency
  closure above, plus the LandGraphAudit.Core consumer. No downstream product
  change. V-1 is Unit/RepositoryInvariant and V-2 is Integration. Share
  assembly setup once and retain `ParallelLimiter<ProcessSpawnLimit>` at one.
  Neither method needs a database, containers, readiness, seeding, migrations,
  snapshots, AppHost, network, credentials or a product clock. No sleeps.
- V-1 spends up to 1 s on file checks and about 9 s on the existing single
  list-only dotnet child. V-2 budgets 3 s for tiny independent committed XML
  fixtures via LibGit2Sharp and 12 s for six in-process prechecks. Each reads
  HEAD through two Git calls (tree and batch blobs), up to 36 processes with
  Windows launchers, about 7.2 s at 0.6 s per call including descendants.
  Linux expects 12 Git processes and under 3 s. No setup or teardown children.
  Keep the existing 160 s discovery and 360 s precheck watchdogs. Add no
  per-test timeout or speed assertion.
- Target about twice p95. Set the shared build/row override to 28 min, track
  the shorter driver target of 256 s separately, and allow 32 min charged
  per run plus 7 min combined admission within 39 min wall. These are
  provisional ceilings under CARD-2646/CARD-1404. Record red, green and
  the next three comparable Windows rc observations for recalibration.
  Any selection, row, batch or run expected or observed above 30 minutes
  goes to Debug with SHA, selection, platform, load, run ID and timings.
- Keep ignored `.antiphon/checkpoints/<run-id>/` report, build log, TRX,
  timings and `.antiphon/live-lane-capture/` diagnostics. Record actual
  roster, categories, host/load, SHA, build, admission, discovery, per-test
  body, fixture preparation, file IO, child spans, teardown and wall time.
  Mark unavailable spans unknown and account for the remainder separately.

## Verification design

**V-1 and R-1.** Extend `ExactCoreRoster` in
`tests/Antiphon.Tests/Invariants/LiveLaneInventoryInvariantTests.cs:15–21`.
Keep the existing list-only discovery and six-identity comparison. Require
the staged DLL, runtimeconfig, deps and Relational DLL and the consumer's
Relational DLL. Assert that the consumer root has no
`Antiphon.LiveClaude.Tests.dll`, reporting the actual root path. CP-1 must
discover the staged roster successfully and fail on the extra root DLL.
CP-2 must preserve the roster and both copies of Relational with only the
staged test assembly. Check the corresponding build log for the LiveClaude
destination. Never delete a root file to satisfy the assertion.

**V-2 and R-2.** Add one parameterless
`LandGraphEvaluationTests.C2646_LiveClaudeRemovalIsScoped` in
`tests/Antiphon.Tests/Application/LandGraphSdkRemovalPolicyTests.cs`.
Use the existing `AuditRepo.CreateAsync` and `RunPrecheckAsync` in update
mode with a scratch manifest and a minimal SDK project at the consumer's
relative path in each temporary repository. Exercise six independent inputs
in one method. Start from the intended literal target in the fixture so it
also exists on red. Five variants change just the owner path, target name,
layout condition, removed project or operation (Include). Each must refuse
with exit 1 naming the item and leave the manifest absent. Last, the exact
case must exit 0 and produce the scratch manifest. On CP-1 the exact case
must fail because the audit reports an unclassified item type
`ProjectReferenceWithConfiguration`. A missing fixture or Git failure earns
no credit. CP-2 must accept only the exact case.

### Positive controls pending

Separate operator-requested Mutation only. Use one exact method per cycle,
restore before the green rerun and keep individual evidence. No PCs in Code
or Review.

| PC | Change | Required red |
|---|---|---|
| PC-1 | Set the new target's condition to false for a fresh shared build | V-1 reports the extra root DLL after successful discovery. |
| PC-2 | Make the new precheck branch refuse the exact removal | V-2 exact input returns 1. |
| PC-3 | Drop just the new removed-project comparison | V-2 admits the wrong project and writes a manifest. |

### Checkpoints

Closed list on **native Windows** for the observed file-sharing behavior.
`GET /api/runner-defaults` and `GET /api/session-runners` showed an eligible
Windows lane and a Linux default. Use the card's Windows placement without
a host pin. Code uses default head mode in its assigned worktree. The next
normal Windows strict rc producer supplies the field check at the integrated
SHA. Confirm the sole staged LiveClaude destination, absence of its root
copy errors and release of the ten dependent rows for scheduling. Record any
other blocker independently. If a copy lock persists, preserve the writer
project, destination, pin, PID and timing from the failing build before
attributing a role to the holder. A task receipt cannot qualify that cut.

Run the following at S1-red, then replace `CP-1` with `CP-2` at S1-green,
resolving HEAD anew. Each row takes its own slot and fresh output. On 75
continue `scripts/antiphon checkpoints wait --run <run-id> --expected-source-sha <sha>`
until terminal before editing. Exit 4 means unrun. Build failure including
MSB3021, timeout, incorrect membership, zero tests, skips or setup errors
cannot substitute for either expected assertion.

```powershell
scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-20-card-2646-liveclaude-shared-output-plan.md --rows CP-1 --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 28m --total-timeout 32m --hard-wall-timeout 39m
```

Both class prefixes resolve to one type each, including the partial
`LandGraphEvaluationTests`. The base has one `ExactCoreRoster` and no
`C2646_LiveClaudeRemovalIsScoped` match. Require exactly these two methods
in each fresh `rows/CP-n/run.trx`. The six fixtures and six discovered
identities add no executed results. Keep both unedited CHECKPOINT lines,
counts, waits and provenance. Report CP-1 as red. For CP-2 require
`dirty=0 sourceState=clean buildSource=verified` with matching full SHA and
`scripts/antiphon checkpoints validate --evidence <report.json> --expected-source-sha <green-sha> --rows CP-2`.
Run `scripts/antiphon evidence-diff --base <Code-base> --head <pushed-tip>`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | S1-red | tests/Antiphon.Tests -> bin-c2646-red/ | windows-before | `/*/*/(LiveLaneInventoryInvariantTests*)\|(LandGraphEvaluationTests*)/(ExactCoreRoster*)\|(C2646_LiveClaudeRemovalIsScoped*)` | V-1, V-2, R-1, R-2 | 2 executed, 2 specified assertion failures, 0 skipped | 2 | 11 |
| CP-2 | S1-green | tests/Antiphon.Tests -> bin-c2646-green/ | windows-after | `/*/*/(LiveLaneInventoryInvariantTests*)\|(LandGraphEvaluationTests*)/(ExactCoreRoster*)\|(C2646_LiveClaudeRemovalIsScoped*)` | V-1, V-2, R-1, R-2 | 2 passed, 0 failed or skipped | 2 | 11 |
