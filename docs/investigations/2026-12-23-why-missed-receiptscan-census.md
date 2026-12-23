# Why the ReceiptScan split exceeded the main test output limit

Linux cut run `20261223-024355-ee38`, row `CP-invariants-tests`, stopped at
`BuildOutputNestingTests.Own_output_stays_under_file_ceiling` with 10,198 files.
The maximum passing count is 9,999. A clean build at the same pin still failed
with 10,058 files.

## Introducing commit/card

[Smaller builds step 5v](../superpowers/plans/2026-12-15-smaller-builds-project-split.md#step-5v--land-receipt-scans-and-notification-destinations)
landed as `0fe16dcf952a7efde492412362a29cbc91995237`. The new
[`StagedHelper`](../../tests/Antiphon.Tests/Antiphon.Tests.csproj) uses
`Glob="**/*"` for `ref-receiptscan-census`. The [copy target](../../tests/Shared/StagedHelpers.targets)
copies the split project's entire output for the CARD-2082 compiled roster audit.

Debug task `1ffda405` built `tests/Antiphon.Tests` once per pin on Linux server2
through `scripts/antiphon build-slot` with native Debug output and no existing
project `bin` or `obj`. Counts cover all relative file paths below
`tests/Antiphon.Tests/bin/Debug/net9.0/` before any test ran.

| Commit | Files | Build time | Slot wait |
| --- | ---: | ---: | ---: |
| `2a799bef58352d3980296b25bbca85f85482a80f` | 9,311 | 578.83 s | 15 s |
| `d954d954dc5934509b2721a15aa396679f8c84bb` | 10,058 | 1,336.15 s | 0 s |

The 747 added paths exactly matched the ReceiptScan producer's output. No paths
disappeared. The copy contained 250 top-level files, 342 runtime files, 111
localized resource assemblies, 42 `EmptyFiles` assets and two ConPTY files.
Both main-project MSBuild file lists recorded the same 1,237 output paths.
They omit the custom helper copies, so the comparison used the clean directories.
The single-method run at the newer pin failed at line 57 in 229 ms, with zero skips
and results written outside the directory being counted.

The retained `ws-25-d6` output matched the cut's count after the slot had changed
HEAD. It contained the entire clean set plus one TUnit HTML report and 139 extra
paths in `ref-checkpoint-contracts-census`. Those comprise 58 `script-harness-host`
files and 81 other dependencies consistent with the references removed by
CARD-2153 in `5fb42ae93a3777ffd4b2e61cd3adc3030f94c12f`. The assigned `ws-30`
started with 9,446 files, missing the 747 ReceiptScan paths and retaining 135
extra contracts files. Neither inventory contained checkpoint receipt packs.

## Approving reviews

The commit, plan and Antiphon task listing did not identify an approving Review
for step 5v. Its Full or Interim scope and actual selection remain unverified.
The plan records two 153-case ReceiptScan passes, 49 retained notification
passes and a compiled-owner check before other plan assertions failed.

## Outside the selection

The [file-count assertion](../../tests/Antiphon.Tests/Invariants/BuildOutputNestingTests.cs)
is a Unit and RepositoryInvariant case in the main assembly. The split assembly's
own tests and the roster check do not count the files staged beside the main
host. The six-case Merge preflight also omits this class.

## Cheapest pre-land check

`tests/Antiphon.Tests/Antiphon.Tests.csproj` or `tests/Shared/StagedHelpers.targets`
→ `/*/Antiphon.Tests.Invariants/BuildOutputNestingTests/*` in `tests/Antiphon.Tests`.
At the cut pin, `scripts/antiphon impacted-classes --path tests/Antiphon.Tests/Antiphon.Tests.csproj,tests/Shared/StagedHelpers.targets --json`
selected 36 classes and omitted this one.

## Proposed repair

Change only the ReceiptScan census glob to `*`. Keep the project reference,
isolated discovery and file ceiling. Linux `dotnet exec` discovery found the same
153 distinct test UIDs in the producer and in a scratch copy of its 250
top-level files, including `C1157_RuntimeInvariantNamesTheScannedSession`.
This projects a clean count of 9,561. The project change has not been applied.

For verification use a fresh output or set aside the previous
`ref-receiptscan-census` in the owned main test output before rebuilding.
The copy target skips unchanged files and leaves old subdirectories in place.
Run the ceiling method and
`PlanCheckpointClassSelectionGuardTests.C2082_Repository_readers_belong_to_the_invariant_namespace`
on the repaired build before the next cut.

## Exemption

None. The [previous project moves](2026-12-21-why-missed-split-test-owners.md)
left gaps in owner discovery. This split preserved discovery and copied enough
dependencies to exceed the file limit.
