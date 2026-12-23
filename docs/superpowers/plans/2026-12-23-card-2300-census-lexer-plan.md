# CARD-2300 · Keep the Linux-only marker census exact after nested interpolation

Plan at `6a8d2ed983128d636b329debca26f2b532b05a2f` (Investigate). Leave the slot workaround in place. Change only the in-process source reader in the test project, its direct witnesses and the corresponding paragraph in the release guide. One review covers both commits. TestDesign follows separately.

## Ground truth

Read the [current investigation](../../investigations/2026-12-23-card-2300-c1323-census-lexer-loses-state-at-a-nested-interpolated-string-and-misreports-later-markers.md), [rc 21 replay](../../investigations/2026-12-05-rc21-group126-c1323-marker.md), CARD-2300 on the Antiphon board and the stored reviews below. Retrieve a review with `scripts/antiphon delegate status <id>`.

| Assumption | Observed behaviour and consequence |
|---|---|
| The repair in batch 93 covered the parser. | `f362cc1cfc5f7ec8733d967fa5ccd52d6edec458` hoisted `recentPhases`. [LinuxOnlyCensus.cs](../../../tests/Antiphon.Tests/Scripts/LinuxOnlyCensus.cs) still has blob `590c31c636fbb94373713c5a1f6c0b71cf6e6aba` from rc 21. `Hole` stops at the inner dollar. `RawHoleLost` separately guesses the raw terminator. `LostFrom` at 683 rejects the marker at 706 and loses its method row at [policy lines 1935–44](../../../tests/test-execution-policy.json#L1935). The workaround moves it to 707. |
| Nine other files trigger this. | Replaying the checkout's `LineStates` on all 4,396 tracked test C# files found 16 losses. Fourteen involve nesting. The others are a verbatim literal and an escaped identifier. The `Contains(Name)` prefilter currently skips all 14. Moving a marker below any of them exposes the issue. |
| Passing the two shipped tests proves the lexer. | Investigate saw 2/2 on Windows and 112 rows, 108 keys, 110 paths, zero problems. [C1686](../../../tests/Antiphon.Tests/Scripts/ReleaseGatePlatformTests.Census.cs#L180) checks 64 internal rows including seven spellings and 45 fail-closed cases. One expects loss at a now-supported hole. Two inputs are malformed C#. See S1 for the exact reconciliation. |
| The parked implementation can land with a small tweak. | Review `0ccc423d` found unfinished disabled text hiding an active marker and a supposedly valid raw format with CS8076. `189451ee` found a disabled comment supplying a key and a false CS1029 on a .NET 9 guard. `e9453abb` saw **46/46 pass** on `583052b703a53a2064a53d9978f18ed0c85220d3` while both integrity defects below survived. That branch is outside master. Reuse its fixture ideas without importing the old branch. |
| Rejecting files with literal conditions is safe. | Of 118 files containing the name, one is in the excluded probe. The remaining 117 parse cleanly under D-2. None contains a disabled marker word today. Two have active markers above unrelated `#if false`, and `C1514HostLoadNativeOverheadTests.cs` has calibration guards. C1686's `inactive-if` also **requires** a dormant key. The [release guide](../../release-gates.md#L479) incorrectly says a block-comment marker counts. The executable contract rejects it. |
| The ordinary selector already catches this. | The diff from `6ddce9b3` to `aeb2ae0a` leaves the marker line untouched. The [linux-only-policy rule](../../../tests/impacted-classes.json#L309) looks at changed lines and policy paths. The historical merge subset emits the pair, but `RepositoryInvariant` excludes this Integration class. Separate operator pre-cut coverage is unverified. |

## Decisions

**D-1. Give Roslyn the lexical state.** The [project](../../../tests/Antiphon.Tests/Antiphon.Tests.csproj#L28) already references Microsoft.CodeAnalysis.CSharp 5.9.0. Parse the original `SourceText` with `CSharpSyntaxTree.ParseText` inside a private `ReadMarkers` in `LinuxOnlyCensus.cs`. The compiler owns interpolation depth, braces, alignment, format clauses, comment trivia, quote and dollar runs, char escapes and physical line endings. A wider hole regex or a hand-built second lexer would repeat the raw format and inactive-text mistakes. A diagnostic alone would still reject the valid rc file.

Keep `Run`, `LinuxOnlyCensusResult`, the name prefilter, exclusions, exact exempt paths and reference forms, suite remap, row aggregation, comparison and catalog routing. Read once per admitted file. Replace only the line-state and declaration walk with ordered (source position, type, optional method) hits and problems. Remove `Hole`, token/raw helpers, `LineStates`, `LostFrom`, modes, manual line splitting and superseded declaration/indent regexes. A tracked C# caller search found only this file uses those helpers. `ReleaseGatePlatformTests.Census.cs` owns the calls to `Run` and the main partial also uses `Prefix`. No new shared service, project, package or fallback parser.

**D-2. Require a clean original parse before a file can pass.** Use one supported, deterministic configuration for source validity, the repository's portable Release `net9.0` (C# 13, default native platforms all). Keep the parse options immutable and local. Use the build and framework constants returned by the following one-time planning query. They include `NET9_0_OR_GREATER` and omit `WINDOWS` on every host. No MSBuild or child invocation in the reader.

```sh
scripts/antiphon build-slot --label c2300-defines -- dotnet msbuild tests/Antiphon.Tests/Antiphon.Tests.csproj -nologo -t:AddImplicitDefineConstants -getProperty:TargetFramework,DefineConstants,LangVersion,AntiphonNativePlatforms -p:Configuration=Release
```

Check syntax-tree error diagnostics, excluding explicit `#error`/`#warning` messages (CS1029/CS1030), which say nothing about lexical structure. No binding or compilation. Use the opening token for an EOF-reported unclosed raw literal. Sort stably by physical source offset. Keep Roslyn order for ties, since the bare dollar run has CS9009 and CS1519 at the very same span. Emit `lexer-failure:<relative-path>:<physical-1-based-line>:<id>` even for damage **after** the last marker. Keep only independently complete declarations before the first bad line. Never infer a hit from skipped tokens, missing syntax or text at or beyond that line. Put the cause ahead of secondary row differences. Do not turn the suffix into a list of noncanonical markers.

**Blocker 1 cannot pass.** Success requires the original Release tree to pass. A projected branch can never establish validity or erase a failure. In the two-broken-arms fixture the original reports CS1525 at 6 even though the other arm fails at 4. The project-symbol fixture fails at 3. There is no intersection of diagnostics by position or ID and no search for an accidentally clean non-target assignment. This deliberately rejects a broken Release tree even if Debug parses.

**D-3. Account for every marker word, including disabled text.** Make one ordered inventory of the existing whole-word tokens on physical lines. Use Roslyn's actual tokens and trivia at those locations. A line can supply a hit only at the trimmed canonical opener `[NativeLinuxOnly(` with a complete, single, unqualified matching attribute in its own one-line list. Read type or directly owning type and method from its syntax parents. Preserve class, record and struct handling. Keep scanning the remainder for a second use. Enforce the current comment-line, leading block with star continuation, mid-line close, literal and exempt-reference rules. In particular, a line in a multiline literal or block comment cannot supply a hit. Ordinary comment lines and allowed references can be exempt. All other spellings give `marker-noncanonical` and an unsupported owner gives `marker-unparsed`, with path and line. Reject ambiguous binding on both original and projected lines with `unsupported-conditional-marker:<path>:<line>`. For example, a directive between the list and identifier that chooses alternative declarations, or an owner header confined to a sibling arm, cannot pick the key. An unconditional type may contain a conditional method. Deduplicate hits by original position and order findings deterministically.

For a word in `DisabledTextTrivia`, neither discard nor credit the text. Only these files need extra work.

1. Walk Roslyn's structured conditional directives in source order, including inactive nested directives. Group pending lines by their enclosing sequence of arms. For each distinct sequence make **one** temporary in-memory view of the original text. At each enclosing group make earlier siblings false and the selected `#if` or `#elif` true. For `#else` make every prior test in that group false. Leave other groups alone. Change only condition spans, preserving line endings. Address the unchanged candidate by physical line and column in that view, and retain its original offset for the result.
2. Apply the same syntax and marker rules to that view, **only for its pending lines**. Require the intended arm active and the candidate accounted for as a real attribute, permitted use or explicit problem. Reject malformed views with the first lexical diagnostic. If the path cannot be identified, changes structure, remains disabled or splits binding ambiguously across arms, return `unsupported-conditional-marker:<path>:<line>` with no guessed hit. Check only the selected enclosing directives and target locations, without rescanning every word in each view.
3. Bound work by distinct requested paths, never permutations of unrelated symbols. Before making views, fail at the 257th distinct path with the named conditional error. This preserves the parked 2⁸ parse budget (10.741 s for 256 configurations over 8,884 lines in Review `e9453abb`) while allowing files with many unrelated symbols. No pass with pending words. No retries, global literal substitution, project evaluation or hand evaluation of boolean expressions.

**Blocker 2 cannot pass.** An outer false arm with an inner else requires **true, false**. A sibling false elif requires **false, true**. Both views produced `MarkedTests` and `UnlistedTests` without syntax errors on the retained Review inputs. Only the formerly disabled occurrence is added. The ordinary comparison must report exactly `marker-without-row:fixture|UnlistedTests|` in each. An unresolved occurrence is itself a failure. Unrelated disabled text without a marker word never needs parsing, so it cannot hide a later active marker.

**D-4. Separate impact policy from lexical correctness.** Include the exact shipped method in this change's green evidence. Leave the selector and release process unchanged under [standing rule 8](../../orchestration-loop.md#standing-operating-rules). A separate selection card should test both revisions of changed test C# files (including delete/rename), reproduce the batch-91 miss and a marker-free control in `ImpactedClassesSelectorTests`, and verify an actual pre-cut receipt for the exact policy method. Changing a lookup alone cannot make Review, Merge or pre-cut run it. No restart, rollout, platform exclusion or Windows-specific proof.

## Slices

### S1 · Commit and push the witnesses first

Use `tests/Antiphon.Tests/Scripts/` throughout. Exercise `LinuxOnlyCensus.Run` end to end. Build tiny roots with `NightlyFixture` and a shared immutable fixture policy. Spell synthetic markers as `NLO` and expand only synthetic text at runtime, keeping the reader and its witnesses out of their own inventory. Keep real source text unchanged apart from the stated suffix. Submit one red commit with no reader edits.

**New `LinuxOnlyCensusLexerTests.cs` (Unit).** Nine distinct `FindsLaterMarker` argument rows plus seven non-parameterized tests below give 16 TUnit executions. Use named internal rows for the remaining tables, collecting failures through the entire matrix. Assert exact problems, keys, paths and `Ok` against authored expectations. A syntax error is never a positive nested-string fixture.

**V-1.** In `class Holder { string S(int x) => EXPRESSION; }` followed by a canonical class with a matching row, require just its key and file and zero problems. These expressions all parsed cleanly with Roslyn 5.9. The old walker loses six. The three passes discriminate the regression.

| Outer / inner | Expression | Old walker |
|---|---|---|
| Flat format | `$"{x:D2}"` | keeps |
| Quoted separator | `$"{string.Join(", ", x)}"` | keeps |
| Regular / regular | `$"{$"{x:D2}"}"` | loses |
| Verbatim / regular | `$@"{$"{x:D2}"}"` | loses |
| Regular / verbatim | `$"{$@"{x:D2}"}"` | loses |
| Regular / raw | `$"{$"""{x:D2}"""}"` | loses |
| Raw / regular | `$$"""{{ $"{x:D2}" }}"""` | keeps |
| Raw / raw | `$$"""{{ $"""{x:D2}""" }}"""` | loses |
| Nested initializer and format | `$"{$"{new[] { x }[0]:D2}"}"` | loses |

| Test | Required outcome |
|---|---|
| V-2 `Rc21MethodAndNeighbours` | Embed the exact `phases` expression below from `d40e7ac19f98b238a42537e2fda3967c5cf26597` line 683 before the canonical `C2061_SettledQuarantineRoundTripWithLinuxHolder` method in a minimal slot class. Require its exact suite, class, method and path. Also compare the flat and nested three-method fixtures with markers at 3, 6, 8. Both yield `After,Before,Last`. Use the shipped `antiphon` suite and slot row for the rc case. |
| V-3 `LiteralBoundaries` | Exercise both verbatim prefix orders, escaped braces and quotes, multiline raw strings with variable dollar/quote counts, deeper nesting, comment and char delimiters in holes, alignment, ternary and legal raw `{{n,6:000}}`. Include `D[@"k"]`, the verbatim argument in `ReviewEngineRouteDocumentationTests.cs:284`, `@class` from `ReleaseImpactEnvelopeTests.P2Codec.cs:234` and the two valid C1686 controls below. A later marker survives. Literal marker text never supplies a key. |
| V-4 `FirstPhysicalFailure` | Truncated regular, verbatim, raw, block comment, open hole and the round-one illegal `$$"""{{n,6:"items"}}"""` (CS8076). Pin file, first physical line and ID on LF and CRLF+BOM, with and without a prior marker, EOF without newline and a misleading `#line`. Require failure even when the prefix already satisfies its row. |
| V-5 `OriginalMustParse` | Recreate both Review `e9453abb` inputs. Line 1 marks `MarkedTests`. Line 2 opens `class Broken {`, lines 3–7 are `#if WINDOWS`, `string Win = ;`, `#else`, `string Unix = ;`, `#endif`, then close. Separately use `#if NET9_0_OR_GREATER` around `class Broken { string Value = ; }` on line 3. Assert D-2's two failures and the retained prefix. |
| V-6 `DormantArms` | Build the two D-3 shapes with a legal placeholder in the earlier branch and the unlisted class in the target. Assert both keys, one file and the precise missing-row failure each time. Cover `#if true` with a dormant else, mixed symbols, multiple candidates in one arm, and matching rows for both sides without duplicate hits. |
| V-7 `ConditionalBoundaries` | Preserve a later marker after an unfinished disabled quote, and after `#if !NET9_0_OR_GREATER` guarding `#error`. The round-two `#if WINDOWS` block-comment lookalike and disabled multiline string give no hits or files, a noncanonical problem and the outstanding row. Retain the simple inactive marker. |
| V-8 `UnresolvedIsAnError` | Place a word beyond broken code in a dormant arm. Require the view's exact diagnostic, no guessed key. A conditional split between a marker and two alternative owners and the first candidate past the path bound must give the named conditional failure. Use small generated arms with one candidate each for the bound. |

```csharp
+ $"phases=[{string.Join(", ", phases.TakeLast(8).Select(item => $"{item.At:O} {item.Phase}"))}], "
```

**V-9. `ReleaseGatePlatformTests.Census.cs` (Integration).** Add `C2300_CensusCorpus`. Use all 14 full files below, under `tests/` at the plan SHA. Use the numbers to locate the first loss at this base. Keep assertions independent of line shifts. Place one copy of each under the same private fixture suite, with a newline and a uniquely named canonical class appended at EOF. Supply 14 corresponding class rows. Require all 14 exact keys, 14 files and no problems in one census. Record every missing identity on red. Never invoke these tests, change the originals, replace substrings in them or fetch history at test time.

| Under tests/ | First loss |
|---|---:|
| `Antiphon.Agents.Pty.Tests/GrokSubmitWhileWorkingCanaryTests.cs` | 274 |
| `Antiphon.Server.Review.Tests/Review/ReviewCommandAdmissionTests.cs` | 75 |
| `Antiphon.Server.Review.Tests/Review/SafeYamlTests.cs` | 29 |
| `Antiphon.Server.ReviewWeb.Tests/Review/ReviewEndToEndApiTests.DeckKinds.cs` | 361 |
| `Antiphon.Server.ReviewWeb.Tests/Review/ReviewPollingApiTests.DeliveryRepairs.cs` | 120 |
| `Antiphon.Server.ReviewWeb.Tests/Review/ReviewPollingApiTests.DisputedGate.cs` | 108 |
| `Antiphon.Server.ReviewWeb.Tests/Review/ReviewPollingApiTests.SummaryRecovery.cs` | 64 |
| `Antiphon.SessionRunner.Tests/FakeHerdrServer.cs` | 1493 |
| `Antiphon.Tests/Application/AgentSupervisionTests.cs` | 814 |
| `Antiphon.Tests/Application/AgentTaskReplyIntegrationTests.cs` | 2341 |
| `Antiphon.Tests/Application/DelegationWorktreeMergeBranchLandTests.cs` | 123 |
| `Antiphon.Tests/TestHelpers/BootStallWorld.cs` | 445 |
| `Antiphon.Tests/TestHelpers/StandingBootWatchFixture.cs` | 276 |
| `Antiphon.Tests/TestHelpers/TurnEndGapDeliveryHarness.cs` | 391 |

**R-1.** In that same corpus method, check both unmodified `Antiphon.Tests/Infrastructure/` sources together in a second isolated root against just their [shipped rows](../../../tests/test-execution-policy.json#L2007). Collect this result even on red. Require two paths, two keys, zero problems and the exact three methods.

- `RcBridgeProbePlatformTests` has `Linux_probe_does_not_report_a_measured_zero` at marker 20, before lines 38–40.
- `ZombieCensusPlatformTests` has `Enabled_true_off_windows_is_rejected` and `Linux_registration_is_not_the_wmi_census` at markers 23 and 49, before lines 107–109.

**R-2.** Keep every original input and all 64 checks in `C1686_LinuxOnlyCensus`. Keep exact sets, including line-end variants, references, comments, second uses, policy coverage and routing. Reconcile only these three expectations in the red commit. Each remains a hard assertion.

- `interpolation-hole-unlexable` really parses. Keep the line 7 noncanonical failure. Line 8 now supplies `marker-without-row:antiphon|ZetaTests|N` instead of a spurious second noncanonical failure.
- `nested-block-comment` contains a stray multiplication operator. Require the original input to fail at line 6 with CS1519. Also retain the exact line-6 noncanonical check in V-3 on a valid twin with `int x = 2 /* outer /* inner */` then `* 3; [NLO("y")] public void M() { }`. This preserves the first-close check independently of parser recovery.
- `dollar-run` puts 131,072 bare dollars on line 5. Keep the same input and strict five-second ceiling. Require CS9009 there (first of CS9009 and CS1519). In V-3 keep the later `marker-without-row:antiphon|ZetaTests|M` assertion on the same-length run inside a legal string. A syntax error cannot certify a later declaration.

**R-3.** For the shipped census, include the ordered arrays of row keys, marker keys and paths in the existing test's captured output for these checkpoints only (a row environment flag). Read them from the existing call. Keep all six assertions. No rescan or second inventory in source.

Run CP-1 through CP-3 on committed S1. Require assertion failures on the six V-1 losses, V-2, all 14 V-9 losses, the revised R-2 rows and invalid syntax that currently slips through. Some controls, including CP-3, R-1 and dormant markers already visible to the original line reader, should stay green. A build, fixture, zero-discovery or unrelated failure is invalid red evidence.

### S2 · Replace the walk and prove the shipped result

Implement D-1 through D-3 together in `LinuxOnlyCensus.cs`. Correct the source-census paragraph in `docs/release-gates.md` around lines 479–494 to match the lexical boundaries, conditional policy and loud failure. Keep the compiled witness, native obligations and selection contract intact. Commit and push, then run CP-4 through CP-6 at that SHA. Require 19/19 passes with no skips and identical shipped inventories from CP-3 and CP-6. Expect 112/108/110 and zero problems at this base. Compare to S1 if the base advances. Report any difference by identity. Review the two commits together, with at most the new direct class re-executed by Review.

## Existing tests affected

[Impact lookup, CARD-1782](../../testing-and-build.md#impacted-classes-card-1782) · [table](../../../tests/impacted-classes.json). The prospective three C# paths selected `test-fixture-cleanup` and `test-lane-category`, including `ReleaseGatePlatformTests`, `TestFixtureCleanupGuardTests`, `TestLaneCategoryGuardTests`, `CapacityRecoveryServiceUnitTests`, `LiveLaneReceiptTests` and `RunnerRetireServiceUnitTests`. No Windows filters. R-1 through R-3 are the direct Integration coverage. Keep `NativeLinuxPolicyWitnessTests` and selector guards for normal rc. No migration, public DTO/route, operation label, remote script function or statement budget changes. Merge owns derived-index regeneration.

## Known issues

- The pre-cut gap in D-4 remains. A master land alone gives no pre-cut assurance.
- This is a source census of the existing whole-word contract. It cannot resolve aliases semantically or prove all target builds. Refresh the fixed profile when the test TFM or build symbols change. A conditional that needs a different owner in different builds fails closed. Move a corpus path with its source and retain its minimal witness if the example disappears.
- The run owns its fixture roots. Admit paths once before writing, reuse the same text in memory and use the existing disposal helper. An [unsupported outside writer](../../project-context.md#threat-model-operator-decision-2026-11-29) can invalidate a read or replace a fixture after admission. No covered writer warrants repeated Git, hash or path checks.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards) and [R1–R11](../../test-performance-standards.md). One portable release-policy batch per SHA in `tests/Antiphon.Tests`, Unit plus Integration. The existing project references Nightly directly, and Roslyn is a package already in that host. No tracked project references this test project. No downstream service, runner, messaging, database or Git lane. The 14 files are input data only.

**Measurements.** Seconds, Linux, provisional for this change.

- [CARD-2269 cohort](2026-12-23-card-2269-evidence-and-scratch-retention-plan.md#performance-budget) on Debian 12, 24 cores, load 2.06–61.81, 352 verified Antiphon.Tests pairs, Dec 14–22. Median build plus driver 568.7. Nearest-rank p95 build 782.4, driver 140.6, pair 859.8, admission 210. Pair p95 run `20261219-150330-04ec` CP-2 at `532bea52b91f02b13071ffedaee39f314d7b328d`. Use this as a project proxy predating native warm outputs.
- Retained Dec 6 receipts at the parked SHA above, same platform. `CP-2300-R3-LEXER` Code and Review (n=2, loads 19.52 and 31.26) ran 46 cases in 0.934/0.509 body wall, hosts 12.95/10.12. `CP-2300-R3-PLATFORM` (n=1, load 14.79) host 17.02, C1686 0.918 and policy 6.746 in TRX. Review `189451ee` records a slower 19.57 policy case. The new methods have no measured p95 yet.
- Plan probe on source at the Investigate SHA under a slot, load 12.51, n=1, Roslyn 5.9 and D-2 symbols. The timed comparison used a warm test DLL with unknown commit metadata. The 4,396-file scan and confirmation of all nine probes and 14 appended cases used the lexer extracted directly from this checkout. Reading, parsing and enumerating attributes took 2.501 for 117 files (110 with attributes) and 0.414 for the 14 appended sources including the old walker comparison. Both targeted dormant views were clean. These probes exclude TUnit startup and row comparison. Tool bootstrap separately observed 44 s for checkpoints.

**Phase allowances.** One build per SHA, about 9 min plus drivers. Allow 12 s per host for launch/discovery, 1 s teardown and report settlement separately. CP-1/4 allow up to 1 s per small case, 5 s for the bound table, 8 s aggregate body. CP-2/5 allow 2 s to prepare private trees, 3 s for the corpus, 2 s for C1686 plus its existing under-5 s stress check, 1 s disposal. CP-3/6 allow 20 s including roster checks, tree reads, parsing and comparison. Share policy and parse metadata once per host. Test roots and mutable results are private. No startup of containers, DB/readiness, migrations, snapshot/restore, clone, service host, HTTP or CLI. Zero children per test across setup, code and cleanup on Linux and Windows. Build and TUnit launchers are outside tests. No product deadlines, sleeps, fake clock or new process limiter.

**Bounds.** In the ignored imported YAML set `build.slotWaitMinutes` to 7, `timeouts.rowMinutes` to 27 for build, and the individual `timeoutMinutes` to 1 for fixture and corpus drivers and 2 for the shipped driver. These replace the importer defaults. Build and admission round up twice their respective p95. Driver limits round twice the focused host budgets to whole minutes. Allow 29 min charged per SHA (twice paired p95 rounded up, sharing one build), 36 min hard wall including admission. Exit 4 means unrun. No new per-test timeout. Preserve the inherited CARD-1711 five-second complexity guard. The old 64k case took 12.9 s and the fixed walk took milliseconds. This is a regression threshold, independent of driver cancellation. Windows, new cases and branch-bound timing remain provisional under CARD-2300/CARD-1404. Refine against red, green and the next three routine observations per available OS without timing-only reruns. Any expected or observed run, selection or batch over 30 min needs Debug with timing evidence before repeating.

Retain ignored `.antiphon/checkpoints/<run-id>/` report, TRX, build log, captured output and phase journals. Record SHA, platform, load, group/roster, actual per-case durations, slot, build, host, setup, reads/writes, parsing, comparison, disposal and remainder. Use existing timing support or local elapsed counters for fixture I/O under the driver's finite deadline. Report unknown spans as unknown, keep failures and unedited CHECKPOINT lines. Do not add operation labels.

### Cost

Estimated ordinary floor **24 minutes**, 12 red and 12 green, excluding admission, one-time tooling, authoring and reruns. One build in each group with two reuses. Code runs no mutations or wider guards. TestDesign owns verification design, control selection and separate cost refinement.

### Checkpoints

Portable **Any** lane throughout. Both eligible OS families were available at planning time. Use live defaults without runner or platform flags. Import with `scripts/antiphon checkpoints import --plan <plan.md> --out .antiphon/checkpoints/c2300.yaml`, apply the budget pins above, then run the following once per committed group, first S1 then S2. Replace the slice and SHA for each run. Wait through exit 75. Output labels are import syntax. Use native bin/obj and head proof.

```sh
scripts/antiphon checkpoints run .antiphon/checkpoints/c2300.yaml --after S1 --expected-source-sha "$(git rev-parse HEAD)" --total-timeout 29 --total-timeout-override-reason "CARD-2300 shared build, pair p95 859.8 seconds" --hard-wall-timeout 36
```

The checked method prefixes select only C1686 and the proposed corpus method. Keep the policy method exact because its prefix also matches `LinuxOnlyWindowsExclusionPolicy_uses_CLR_nested_and_generic_roster_identities`. Compare exact TRX identities and argument rows. Internal rows never inflate Min.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2300-red/` | any-lexer-red | `/*/Antiphon.Tests.Scripts/LinuxOnlyCensusLexerTests/*` | V-1–8 | 16 executed, S1 assertion failures, 0 skipped | 16 | 10 | |
| CP-2 | S1 | CP-1 | any-corpus-red | `/*/Antiphon.Tests.Scripts/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(C2300_CensusCorpus*)` | V-9, R-1, R-2 | 2 assertion failures, 0 skipped | 2 | 1 | |
| CP-3 | S1 | CP-1 | any-shipped-base | `/*/Antiphon.Tests.Scripts/ReleaseGatePlatformTests/LinuxOnlyWindowsExclusionPolicy` | R-3 | 1 passed, 0 failed or skipped | 1 | 1 | ANTIPHON_C2300_INVENTORY=1 |
| CP-4 | S2 | `tests/Antiphon.Tests -> bin-c2300-green/` | any-lexer-green | `/*/Antiphon.Tests.Scripts/LinuxOnlyCensusLexerTests/*` | V-1–8 | 16 passed, 0 failed or skipped | 16 | 10 | |
| CP-5 | S2 | CP-4 | any-corpus-green | `/*/Antiphon.Tests.Scripts/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(C2300_CensusCorpus*)` | V-9, R-1, R-2 | 2 passed, 0 failed or skipped | 2 | 1 | |
| CP-6 | S2 | CP-4 | any-shipped-green | `/*/Antiphon.Tests.Scripts/ReleaseGatePlatformTests/LinuxOnlyWindowsExclusionPolicy` | R-3 | 1 passed, 0 failed or skipped | 1 | 1 | ANTIPHON_C2300_INVENTORY=1 |
