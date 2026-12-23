# CARD-2300 — C1323 loses later markers after nested interpolation

**Confirmed on 2026-12-23. Keep open for Plan.** The shipped tree passes. The lexer still reproduces rc 21 group 126. The failing rc pin `d40e7ac19f98b238a42537e2fda3967c5cf26597`, tested HEAD `38ad95b984fceef0b4593afe9fa08a8f14605910` and fetched master `88f6619bffd3d09311c4d264b1607f18bda99dbc` share the same `tests/Antiphon.Tests/Scripts/LinuxOnlyCensus.cs` blob `590c31c636fbb94373713c5a1f6c0b71cf6e6aba`.

## Reproduction

Windows TUnit ran the two existing census methods (2 passed, 0 failed, 0 skipped). The shipped census returned 112 policy rows, 108 marker keys, 110 paths and zero problems. The earlier Linux reproduction is recorded in `docs/investigations/2026-12-05-rc21-group126-c1323-marker.md:3-7`. The source check needs no Windows-specific witness, server restart or runner rollout.

```powershell
scripts\antiphon.exe build-slot --label card-2300-a5 -- dotnet run --project tests/Antiphon.Tests '-p:UseAppHost=false' -- --treenode-filter '/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus)|(LinuxOnlyWindowsExclusionPolicy)'
```

For the replay, I invoked `LineStates` and `Run` in the built test assembly via PowerShell reflection under a build slot. Each isolated root contained only `tests/Antiphon.Tests/Application/C0824WorkspaceSlotServerTests.cs` from the indicated revision. I kept the shipped catalog and just the exclusion at `tests/test-execution-policy.json:1935-1944` in memory. Both files parsed with zero Roslyn syntax errors. The rc file lost state on line 683 and returned these two problems.

```text
marker-noncanonical:tests/Antiphon.Tests/Application/C0824WorkspaceSlotServerTests.cs:706
row-without-marker:antiphon|C0824WorkspaceSlotServerTests|C2061_SettledQuarantineRoundTripWithLinuxHolder
```

Commit `f362cc1cfc5f7ec8733d967fa5ccd52d6edec458` moved the inner interpolation to `recentPhases` (lines 682–684). The same marker at 707 now supplies the key. This is the only source difference between the two slot files.

## Why the marker disappears

In `LinuxOnlyCensus.cs:69-78`, `Hole` accepts plain quoted strings but excludes the inner `$`. The outer token stops at its opening brace. `LineStates` records the first affected token's start line in `LostFrom` (327–354). From there to EOF, every marker word triggers an error before hit collection (150–179). The missing method then fails row comparison (262–278). `ReleaseGatePlatformTests.Census.cs:40-51` reports both symptoms together.

* In a three-method fixture, changing only line 5 from `$"{x:D2}"` to `$"{$"{x:D2}"}"` preserved the line 3 marker and lost both markers at 6 and 8. Only `Before` survived. The flat control returned `After,Before,Last`.
* Of nine syntax-valid expressions before one marker, six lost state. Outer/inner forms were regular/regular, verbatim/regular, regular/verbatim, regular/raw, raw/raw and regular/regular with `new[] { x }[0]:D2`. Flat formatting, a plain quoted separator and raw/regular passed. Raw strings use a separate scan (362–395).
* Running `LineStates` across 4,396 tracked C# files under `tests/` found 16 files with lost state. Fourteen involved nested interpolation, including `tests/Antiphon.SessionRunner.Tests/FakeHerdrServer.cs:1493`. The other two used a verbatim literal (`ReviewEngineRouteDocumentationTests.cs:284`) or escaped identifier (`ReleaseImpactEnvelopeTests.P2Codec.cs:234`). None contained the marker name, so line 135 skips them.

## Prior review and selection limits

Parked tip `583052b703a53a2064a53d9978f18ed0c85220d3` is outside master. Stored Review `e9453abb-81d8-41ec-8ef3-a8823777ebf3` reports 46/46 passed but two false greens. At that tip, `LinuxOnlyCensus.cs:238-269` intersects errors by ID and offset (CS1525 at lines 4 versus 6 disappears) and flips all literal-false conditions together (misses inner `#else` and sibling `#elif false` markers). I did not rerun that branch.

The card's December 6 assumption that no marker file contains literal-false directives is incorrect. Under `tests/Antiphon.Tests/Infrastructure/`, `RcBridgeProbePlatformTests.cs:20,38-40` and `ZombieCensusPlatformTests.cs:23,49,107-109` carry three markers before unrelated disabled code. Both rows passed in isolation (`tests/test-execution-policy.json:2007-2027`). The inactive marker fixture itself requires `marker-without-row` (`ReleaseGatePlatformTests.Census.cs:474-476`).

The current `impacted-classes --range 6ddce9b3..aeb2ae0a --json` still omits the pair. Only changed marker lines or policy edits trigger `linux-only-policy` (`tests/impacted-classes.json:309-323`, `scripts/lib/Antiphon.Nightly/ImpactedClasses.cs:1003-1020`). The historical `--merge-subset` emits the pair. The `--repository-invariants` output lists the pair in `fixedMethods`, but the actual test filter selects `RepositoryInvariant`. This class is `Integration` (`ImpactedClasses.cs:930-951`, `ReleaseGatePlatformTests.cs:23`). Current Review and Merge scope is narrower (`docs/orchestration-loop.md:713-717`). Separate operator-run pre-cut coverage remains unverified.

## Not done, noted

The card's smaller alternative is a file-and-line diagnostic at the first loss of state. Plan owns the scope and verification of any repair or gate change.
