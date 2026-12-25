# CARD-2270 · Coverage command caches project XML so a newly linked test between rows can be omitted

**Confirmed on 2026-12-23.** At `origin/master` and worktree base `95bba0b43df923f75d8920bf5df1f9eb0e8c66f5`, coverage returned clean after an existing project gained a link before CP-2. The public CLI on the same final files identified the missing method at CP-2.

Antiphon card `b16ca26c-c680-42ec-924a-619997a92dbb` has only the dispatch move (revision 1) and no closing verdict. No superseding fix found. `tools/Antiphon.Checkpoints/Coverage/CoverageCommand.cs` is identical to review 90d52fad's source `80539d1ac504027379e2a2e2928042f32c052435`. The XML cache predates parsed-index reuse (same file at `43bce5d694cf717447c5ad5bf97bdd90f96d1986`, lines 18, 76, 99–103, 159).

## Reproduction and verification rows

Task 13ba56ab, Windows, leased Debug build of `tools/Antiphon.Checkpoints` (61 warnings, 0 errors). A PowerShell probe invoked the compiled `Run` overload via reflection. It used the two rows and `beforeCheckpoint` callback from `tests/Antiphon.Tests/Checkpoints/PlanCoverageCensusTests.cs:235–253`. That case adds a local file. Lines 208–212 start with a link already present.

With `selectedClassCensus: true`, only `PolicyExistingTests.Listed` was listed. CP-1 selected `/*/*/PolicyExistingTests/*` in `tests/Sample`. CP-2 reused that build with `/*/*/Policy*/*`. In the first two cases, `tests/Other/PolicyAddedTests.cs` already existed under the fixture root. Before CP-2 only `Sample.csproj` changed, from `<Project />` to `<Project><ItemGroup><Compile Include="../Other/PolicyAddedTests.cs" /></ItemGroup></Project>`.

| Change before CP-2 | Unchanged baseline | Same run | Fresh run on final files |
|---|---|---|---|
| Existing project, both files explicit | 0 | **0 clean** | 1 CP-2 mismatch |
| Same edit, only local file explicit | 0 | **0 clean** | 2 `INPUT_INVALID`, linked source requires explicit scope or tests |
| Add local file instead | 0 | 1 CP-2 mismatch | 1 CP-2 mismatch |
| Create project with link, both files explicit | 0 | 1 CP-2 mismatch | 1 CP-2 mismatch |

Transcript excerpts from the first case, then independent `dotnet exec` replay with both `--tests` paths.

```text
before CP-1 projectBytes=11 localCs=1
before CP-2 projectBytes=92 localCs=1
explicit during exit=0
PLAN-COVERAGE-END obligations=1 matched=1 missing=0 unmapped=0 pcIssues=0 pcAdvisories=0 result=clean reachability=unproven
COVERAGE code=CLASS_CENSUS_MISMATCH planLine=14 planColumn=3 id=CP-2 test="One.PolicyAddedTests.Unlisted" name="" testPath="tests/Other/PolicyAddedTests.cs" testLine=1 detail="selected method absent from checklist"
public CLI exit=1
```

## Why the method disappears

- `CoverageCommand.cs:22,54–56,79–90,178–205` walks local paths and enumerates projects per row. The XML parser gets text from `Read` (110–120), which reads each canonical path once per invocation. CP-2 parses CP-1's empty project.
- With the same local paths and empty links, `ProjectSourceIndex.Select` (162–174) returns the old index. Explicit paths enter the source list (32–38), but the census selects declarations from that project's index (92, `ClassCensusSelection.cs:30–47,62–67`). The local class still satisfies `Policy*`. The unseen link also bypasses the explicit-scope check (93–104).

The owning test filter is `/*/Antiphon.Tests.Checkpoints/PlanCoverageCensusTests/*` in `tests/Antiphon.Tests.Checkpoints` (its project file, line 36). No TUnit run. Frequency in real plans is unknown. This probe covers literal links and stable C# contents.

No server restart or runner rollout is needed. The checkout's CLI invokes coverage directly (`tools/Antiphon.Checkpoints/Program.cs:118–122`, `docs/testing-and-build.md:1650–1656`).

## Not done, noted

Read each project's current XML through the confined reader per row, retaining parsed-index reuse for unchanged membership.
