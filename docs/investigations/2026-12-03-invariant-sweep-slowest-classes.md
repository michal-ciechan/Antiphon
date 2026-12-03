# Slow repository invariant classes on server2

Sharing Roslyn fixture inputs, reusing the checkpoint coverage index, and confining the Git
witness to its added tree reduced isolated wall time in all three changed classes. The two
whole-invariant sweeps in the brief took 22–26 minutes including build and test drivers.
Their ranking uses summed case durations, which include overlapping cases.

## Where the time goes

| Class | Cases | Expensive work at the baseline |
| --- | ---: | --- |
| `NativeLinuxPolicyWitnessMutationTests` | 12 | Eleven methods, including two line-ending cases, collectively create 21 Roslyn fixture compilations. Each builds a new set of references from the host's trusted-platform assembly list. Several compile identical fixture source under different names and repeatedly read and parse the shipped policy. The slowest cases exercise several different policy inputs and inspect the emitted fixture assemblies in process. |
| `PlanCoverageBindingInvariantTests` | 3 | Two tests call `CoverageCommand.Run` six times in total. The determinism case binds two real plans twice each. Each supported checkpoint row walks its project, reparses the candidate source and looks up the classes of every candidate file for each operand. Those lookups scan the index's full tree list and revisit the matching syntax tree. The major project has 2,381 tracked C# files at the baseline. The command already memoizes file bytes within one invocation. Each first verified read starts a dedicated I/O thread, so fresh commands still pay the read cost. The third case checks two project files for literal linked-source includes. |
| `GitRepositoryProbeBoundaryTests` | 2 | The tests share one Roslyn compilation of the server tree and linked source. Each then walks all syntax trees and resolves candidate symbols with Roslyn. The witness adds one tree and repeats the checkout scan. This class runs zero Git commands. |
| `LiveLaneInventoryInvariantTests` | 4 | Three cases each reread and scan the source of six test projects, then classify gates against rc exclusions. The full matrix also checks three isolated scratch inputs. The other case launches the staged live-Claude assembly for compiled test discovery and validates the resulting roster. |


## Linux profiles

| Class | Passed before / after | Summed case seconds before → after | Wall seconds before → after | Host load at launch, 1 min before → after |
| --- | ---: | ---: | ---: | ---: |
| `NativeLinuxPolicyWitnessMutationTests` | 12 / 12 | 97.53 → 24.24 | 26.71 → 12.37 | 23.71 → 24.41 |
| `PlanCoverageBindingInvariantTests` | 3 / 3 | 303.20 → 80.58 | 314.78 → 86.93 | 28.26 → 38.35 |
| `GitRepositoryProbeBoundaryTests` | 2 / 2 | 108.51 → 34.29 | 77.14 → 34.68 | 23.78 → 22.07 |
| `LiveLaneInventoryInvariantTests` | 4 baseline | 34.63 baseline | 22.88 baseline | 28.08 baseline |

Server2 runner `bf7f80348d1b`, Linux x64, .NET 9.0.23, TUnit 1.44.0.
Baseline source `65ad5a7c18504d7dbd41d5749ae0e2ea0eac5665`. Plan and Git
were measured after the fixes at `c2604a9c408846bd55913d13b412ae32e3186783`.
Native policy's final sample is from `2c5ec31e250ea2b83a6bfa880b5b20cd384232ad`.
TRX records show zero failures or skips and match the before and after case names for each changed class.

Each measured revision used one build-slot build of `tests/Antiphon.Tests` with
`-p:UseAppHost=false`. That build also builds `Antiphon.Tests.Invariants`. Plan
coverage ran in that project, and the other three ran in `Antiphon.Tests`.
Each class had a separate build-slot invocation of `dotnet run --no-build` with the
exact filter `/*/*/<class>/*`. Wall time starts at driver launch and includes
test-host startup, discovery, execution and report writing. It excludes build and
slot admission. Baseline test-slot waits in table order were 165, 495, 375 and
90 seconds. The three final comparison samples had zero slot wait. Baseline
build time was 13m 52s. The successful optimized builds took 4m 43s and 3m 31s,
respectively.

These are single samples on a shared host. Test phases overlap, and the isolated
wall differences cannot be added to predict the savings for an rc chunk. Use
comparable rc history before deriving a timeout from p95. [Timeout audit](../timeout-audit.md)

### Timed phases

- Native policy's first pass shared fixtures and kept the previous broad assembly
  references. It measured 105.58 summed seconds, 25.61 wall and a 9.65-second case
  window. Host load at launch was 35.07. The final minimal-reference pass recorded
  one 24 ms metadata-reference setup, one 7 ms policy read, 16 fixture emits at
  14.98 summed seconds and 39 policy inspections at 2.37 summed seconds. The
  case window fell from 10.80 seconds at baseline to 3.04 seconds. The follow-up
  build initially failed with CS0229 on an ambiguous `Assembly` reference, then
  compiled and passed after qualifying the runtime facade lookup.
- Plan coverage's determinism case fell from 255.90 to 56.50 seconds and the
  advisory-method case fell from 47.24 to 24.02 seconds. Seven in-process
  coverage calls, including the rejected scratch plan, accounted for 80.31
  seconds in the optimized case journal. That span combines filesystem and
  Roslyn work. The separate costs are unknown.
- Git's checkout case fell from 54.25 to 21.97 seconds. In the optimized run it
  spent 0.35 seconds reading server files, 8.54 seconds building the shared
  compilation and 12.98 seconds binding references. The added-tree case fell
  from 54.26 to 12.32 seconds, including 3.39 seconds of semantic binding after
  the shared compilation became available.
- Live Lane's three source-scan cases took 10.76, 7.65 and 7.65 seconds. The roster
  case took 8.57 seconds, of which the roster's own stopwatch attributed 8.54
  seconds to compiled discovery.

Baseline source and compiler subphases were generally uninstrumented. The first
optimized build recorded phase kinds but the operation names were dropped by the
recorder's allowlist. The follow-up added all nine literal names and the final
native sample retained its five labels. The Plan and Git timing figures use the
earlier successful runs, with attribution from their phase kinds and call sites.
Verification used the requested isolated baseline profiles and direct changed
classes under the November 30 v2 policy. The additional guard selections belong
to rc qualification.

The ignored evidence root is `.antiphon/slow-invariants/` with `before/`,
`after/` and `final/` folders containing build logs, launch metadata, TRX
and phase journals. The compiler failure is retained in
`final/build-ambiguous-assembly.log`.

## Changes and proof

- Native policy shares the compiler metadata, shipped policy text and filtered legacy rows for the
  test-host lifetime. Its miniature compilations reference the runtime and TUnit plus the marker or
  fixture dependency when required. It reuses emitted assemblies where the fixture source and references are
  identical, leaving 16 fixture compilations. The checks still inspect each separate policy
  input and both line endings. The existing missing-marker, lookalike-attribute and pin
  cases require the checker to reject invalid inputs.
- Plan coverage keeps the source paths and syntax index once per project and effective linked-source
  selection for a single command. It matches class operands against indexed declarations and
  assembles their sources in the original order. Each independent command takes a fresh
  snapshot and still verifies opened file handles. The historical test compares repeat reports
  byte for byte, preserves the obligation checks and requires a scratch plan with an absent
  class to return exit 2 with the unresolved-class finding.
- The Git guard keeps the full checkout audit. Its escaped-identifier fixture binds against the
  same server declarations and checks only its added file. The checkout check still requires
  existing workspace and worktree discovery symbols to bind. The fixture still requires the
  report to identify the disallowed call and its enclosing method. Syntax paths without any
  candidate names skip semantic-model construction.

The public class and method identities and case counts stay the same. Rejection controls use
fixture inputs. Each host run reports its regression assertions passing.

Source commits in push order

- `43bce5d694cf717447c5ad5bf97bdd90f96d1986` shared native policy fixture setup.
- `c3534f933228aec38f128eb6cd2f132389cebea5` reused checkpoint coverage source indexes.
- `c2604a9c408846bd55913d13b412ae32e3186783` scoped the Git boundary fixture.
- `ed7983305c51afb95631bb9b31e64807ebaae827` retained the profiling labels.
- `6f1ed3fd673986f66e69101fca415f9abe254f70` narrowed native fixture compiler references.
- `2c5ec31e250ea2b83a6bfa880b5b20cd384232ad` qualified the runtime facade lookup.

## Review 0310cbe5 repairs

Coverage now enumerates the project for each checkpoint row. It reuses the parsed syntax
index when the local file membership and effective linked-file selection match. The census
regression test adds `PolicyAddedTests.cs` between two rows and ties the unlisted method
finding to the second row. On the pre-fix source, the command returned clean for that input.

The historical binding test passes one `CoverageCommand` through its timing helper for the
72-obligation checkout plan, the 177-obligation scratch plan and the missing-class rejection.
The determinism test also uses one command for each pair of repeated calls.

## Remaining work

The three Live Lane inventory source checks can share one scan and set of exclusions for the
checkout. The compiled roster case still needs its own discovery evidence.

| Class | Remaining work identified by reading the source |
| --- | --- |
| `WindowsUnitPlatformAdmissionInvariantTests` | It already shares parsed checkout roots. Share a method-by-identity lookup and the reflected Windows-shaped observation across the two callers so they stop retraversing the same roots and assembly metadata. |
| `HistoricalCheckpointCaseSelectionTests` | The one case discovers the main, checkpoint and invariant assemblies and copies the staged split hosts into private roots. Reuse identity lists from the same build when the qualification harness already captured them. Cache plan text across the Linux and Windows importer passes, which still need separate evaluations. |
| `LiveLaneGateScanInvariantTests` | `ScanGates` scans once while writing the catalog and again for the count comparison. `CommittedCatalogIsWhatTheScannerWrites` scans a third time. Share the checkout inventory and keep the byte-for-byte catalog comparison and the scanner's scratch controls. |
| `PlanCheckpointClassSelectionGuardTests` | Two checkout cases independently read the full plan corpus and enumerate declared classes. The repository-reader case also performs the source audit and requires four compiled discovery inventories. Reuse the whole-checkout audit result within the host and reuse compiled inventories only with matching build identity. |
