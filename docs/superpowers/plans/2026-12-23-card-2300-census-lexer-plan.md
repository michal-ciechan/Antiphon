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

## Verification design

### Inspection

Read against `44ef16258def98e8111b7edbebe0b15d3b6815d3`. S1's new methods are proposals. The parked `LinuxOnlyCensusLexerTests` and `ReadMarkers` at `583052b703a53a2064a53d9978f18ed0c85220d3` supplied examples of diagnostics and the two ways a green result could be wrong. No dependency on that checkout.

| Bodies read | Boundary and proof |
|---|---|
| [Run, LineStates, RawHoleLost](../../../tests/Antiphon.Tests/Scripts/LinuxOnlyCensus.cs), rc 21 slot source at 683–708 and S1's fourteen loss sites | Text admission, lexical state and hit ownership → V-1–4, V-9. Original versus disabled text → V-5–8. Sorted methods, suite remap and both directions of comparison → V-2, R-1–3. |
| [Both direct callers, CensusRoot, Fx, policy/catalog helpers, Spellings and FailClosed](../../../tests/Antiphon.Tests/Scripts/ReleaseGatePlatformTests.Census.cs), main partial's Integration category and CoverageControl, [NightlyCaseRows and SameSet](../../../tests/Antiphon.Tests/Scripts/Nightly/NightlyPlanCases.cs) | V-9 and R-1 share a method. R-2 checks ordinal bags and all 64 rows. R-3 retains the roster precondition and six checks. The CLR roster sibling does not call Run. |
| [NightlyFixture.Create, PathOf and Dispose](../../../tests/Antiphon.Tests/Scripts/Nightly/NightlyFixture.cs), ExecutionPolicy.Parse, both infrastructure files and their rc rows, NightlyExpectedSkips.SourceGaps and NightlyTestSources.ExpectedSkipSourceGaps | Private trees for V-1–9 and R-1–2. R-3 reads the actual checkout and catalog. No host fixture or subprocess. |
| [Release policy](../../release-gates.md#L479), the impact rule and both investigations above | Review the paragraph against D-1–3, especially comments and inactive markers. D-4 remains separate. |

### Delivery inventory

Zero changed asynchronous deliveries or recovery guards. Run synchronously reads local files and returns LinuxOnlyCensusResult to its caller. The captured inventory is test evidence. There is no producer queue, durable recipient, transcript, substitute transport or delivery PC.

### Proves it works now

**Common oracle.** Exercise Run through public test methods. Use a private child root per input, a single suite `fixture` with project `tests/Fixture.csproj` and file P = `tests/LexerCases.cs` unless specified. Give fixture rows platform windows, owner CARD-2300 and the S1 reason prefix. Pass a null catalog for isolated lexical cases. Expand NLO in synthetic fragments only. Use the real policy slices for the slot and R-1. Never derive expected identities or diagnostics from the reader, another parse or the returned rows.

In the cases below M and U mean one-line declarations `[NLO("x")] class MarkedTests { }` and its UnlistedTests twin. K = `fixture|MarkedTests|` and U's key is `fixture|UnlistedTests|`. Default to just row K. Compare **all** row keys, marker keys, marker paths, ordered problems and Ok. Require zero extra entries, including duplicates. A clean single M means [K], [P], no problems and true. A failure means false even with complete row coverage. Keep physical lines one-based. Collect named internal rows through the last input before failing with each actual and expected difference. Preserve multiplicity when sorting unordered identities. Compare the reader's emitted order wherever D-2/D-3 specifies order.

| ID | Layer and method | Decisive outcome |
|---|---|---|
| V-1 | Unit · `LinuxOnlyCensusLexerTests.FindsLaterMarker` | Nine distinct argument labels in S1 order. Each expression followed by M returns the clean single-M result. Old red at exactly 3, 4, 5, 6, 8, 9, with a noncanonical line and a missing K. The old raw/regular pass is case 7. |
| V-2 | Unit · `LinuxOnlyCensusLexerTests.Rc21MethodAndNeighbours` | Use the exact S1 expression after an empty-string operand. Give the slot its original relative path and only the CARD-2061 method row. Require that full method key and path. A separate one-file method row for Neighbours covers After,Before,Last. The flat twin and nested twin must each have that exact sorted triple. S1 retains only Before on the nested twin. |
| V-3 | Unit · `LinuxOnlyCensusLexerTests.LiteralBoundaries` | Apply the S1 literal matrix, including the two other real loss sites, to a later M. Separately assert the valid R-2 twins below and the syntax ownership cases below. Require a literal lookalike to leave K outstanding. |
| V-4 | Unit · `LinuxOnlyCensusLexerTests.FirstPhysicalFailure` | Require the first exact physical diagnostic, complete prefix only, and any missing-row error second. Exercise damage both before and after a real marker. |
| V-5 | Unit · `LinuxOnlyCensusLexerTests.OriginalMustParse` | For the two S1 originals require [K], [P] and just lexer-failure on P at 6/CS1525 and 3/CS1525 respectively. The first may never report line 4. The second may never pass by picking the clean alternative. |
| V-6 | Unit · `LinuxOnlyCensusLexerTests.DormantArms` | Both parked failures must expose K and U's key, one P and exactly marker-without-row for U. Also require clean complete coverage with both rows. |
| V-7 | Unit · `LinuxOnlyCensusLexerTests.ConditionalBoundaries` | Active and dormant real markers survive. Disabled literal and comment lookalikes produce exactly the noncanonical line then the outstanding row with no keys or files. |
| V-8 | Unit · `LinuxOnlyCensusLexerTests.UnresolvedIsAnError` | A malformed projection yields its diagnostic. An ambiguous or changed target and the first excess path yield the named conditional refusal. Never infer an owner from recovery. |
| V-9 | Integration · `ReleaseGatePlatformTests.C2300_CensusCorpus` | Map S1's 14 sources in table order to tests/F01.cs … tests/F14.cs in a single fixture suite. Append a newline and a marked Corpus01 … Corpus14 respectively. Assert the exact 14 class keys, 14 rows, 14 paths, true and no problems. On S1 report the missing key and path against each source, plus its noncanonical and missing-row errors. |

**V-3 ownership cases.** Put M on line 2 inside an active multiline raw string in a class field. Expect only `marker-noncanonical:P:2` then `row-without-marker:fixture|MarkedTests|`, with no marker keys or files. Give record Outer a marked nested struct Inner in one case and mark only its method RunInner in another. Keep the inner and outer headers at the same indent. Require the Inner type key and Inner/RunInner respectively, with no outer hit. Also mark the record alone. Use a matching row each time. Use three separate inputs without rows. Put a canonical list on a field, a list with NLO first and Test second on a class, and a list breaking after the opening parenthesis on a class. Put the opener on line 2 each time. Expect only `marker-unparsed:P:2` for the field, only `marker-noncanonical:P:2` for either bad list and no keys. These are syntactically valid C# inputs.

**V-4 diagnostics.** On line 1 put either M or `// NLO` so even a file with no complete marker passes the name prefilter. Line 2 is `#line 700 "other.cs"`. Start a broken class field on line 3 with the following endings. Use an independent unclosed comment for CS1035. Write LF without BOM and CRLF with UTF-8 BOM variants directly, with no final newline.

| Ending from line 3 | Exact first error on P, line 3 |
|---|---|
| `string V = "open` or `string V = @"open` in the class | CS1010 or CS1039 respectively |
| `string V = """` and a further content line without closing quotes | CS8997 at the opener |
| `/* open` | CS1035 |
| `string V = $"{123` or S1's illegal raw format | CS8076 |

Require `lexer-failure:P:3:<id>` with P expanded. With M, keep [K] and [P] and nothing else. Without M expect no hit or file and append `row-without-marker:fixture|MarkedTests|`. Also put `class Bad { string X = ; }` at 3, another error at 4 and M at 5. Expect only 3/CS1525 and the outstanding row. Move the marker to line 2 immediately before the broken class named MarkedTests in a separate case, replacing the line directive. Even that earlier attribute cannot credit an incomplete declaration. This separates the first-error rule from parser recovery and the suffix cutoff.

**V-5–7 conditional inputs.** Use D-2's fixed .NET 9 Release, C# 13, native platforms all on every host. The syntax-error arm in V-5 distinguishes a missing NET9_0_OR_GREATER even when the separate guarded #error in V-7 is ignored. In V-7 include a clean M with broken, unmarked text under `#if DEBUG || WINDOWS || !RELEASE || !NET9_0 || !ANTIPHON_NATIVE_LINUX || !ANTIPHON_NATIVE_WINDOWS || !ANTIPHON_NATIVE_MACOS`. Require the same clean M with active #error and #warning lines at 1 and 2 respectively, and separately after each of S1's two disabled hazards. These are parse-only cases.

Use the following two **separate files in separate runs** of V-6's fixture. Replace M and U by the declarations above. In each require `marker-without-row:fixture|UnlistedTests|` as the entire problem list. The legal placeholder rules out a syntax error in an earlier arm. A global false-to-true rewrite picks that placeholder in both cases.

```csharp
M
#if false
#if false
class Spare { }
#else
U
#endif
#endif
```

```csharp
M
#if false
class Spare { }
#elif false
U
#endif
```

- Give both sides rows for `#if true` with M and an else with U. For a mixed-symbol case use `#if A` with U, `#elif !B && C` with marked FirstTests and SecondTests on separate lines, and an else with M. All three symbols are undefined. Require exactly those four covered keys in source order and P once. The short A changes projected offsets. Include a CRLF+BOM copy. Check a conditional method inside an unconditional class with just its method row.
- For replay detection add a noncanonical use `class Noise { string S = "NLO"; }` on line 1 before the mixed case. Expect the same four keys and only `marker-noncanonical:P:1`, once. Class and method aggregation alone can conceal duplicate hits.
- For V-7 start `#if WINDOWS` at 1, open a block comment or a class field's multiline raw string at 2, put M at 3, close at 4, end the conditional and declare an unmarked MarkedTests. Require `marker-noncanonical:P:3` then `row-without-marker:fixture|MarkedTests|`. A genuine M alone inside `#if false` satisfies K. A disabled unfinished quote with no word must not affect a later M.

**V-8 refusal cases.** Use no rows for the negatives to isolate the refusal. Require empty keys and files, false and exactly the specified problem. Each sequence begins at line 1. Each semantically unresolved name is legal syntax.

| Input | Problem on P |
|---|---|
| `#if false`, `class Broken { string V = ; }`, M, `#endif` | lexer-failure at 2/CS1525. Only the projection sees the broken class. |
| Marker list alone, `#if WINDOWS` choosing class A or class B, then `#endif`. Repeat wrapped in `#if false`. Also select the opening class header and brace in either arm, with a shared marked method after the endif. | unsupported-conditional-marker at the list, line 1, 2 or 6 respectively. Neither a Release choice nor a projected choice proves the owner. |
| `#if false`, `class C { const string X = """`, `#if true`, M, `#endif`, `"""; }`, `#endif` | unsupported-conditional-marker at 4. Both parses are clean. The inner directives turn into raw content when the outer arm opens. This tests changed structure before trivia classification. |
| 257 separate three-line groups, each `#if false`, one distinct marked class on one line, `#endif` | unsupported-conditional-marker at 770 (3 × 257 − 1). Fail before projecting any group. |

At 256 groups give every class its own matching row and put an extra `// NLO` in one of those arms. Require all 256 keys, P once and true. This distinguishes paths from occurrences. Add nine unrelated undefined symbols in a marker-free conditional ahead of a single dormant M and require clean K. No elapsed-time assertion for branching.

### Guards the regression

| ID | Integration method | Equality and red witness |
|---|---|---|
| R-1 | `ReleaseGatePlatformTests.C2300_CensusCorpus` | Collect the second root even when V-9 fails. Require S1's two unmodified infrastructure paths and both exact shipped method keys, covering all three methods, with no extra rows or problems. Rejecting every file containing a literal false condition loses both keys. Cutting off hits after nested interpolation instead loses all 14 V-9 suffixes and leaves this pair green. |
| R-2 | `ReleaseGatePlatformTests.C1686_LinuxOnlyCensus` | Preserve ShouldAllPass(64), all seven spelling rows, all 45 FailClosed inputs and original controls on exclusions, paths, methods, split coverage, comments, references, physical separators and routing. Only the three rows below change verdict. The old walker must fail exactly those three. |
| R-3 | `ReleaseGatePlatformTests.LinuxOnlyWindowsExclusionPolicy` | Keep ShouldAllPass(6). Capture all three arrays in original order from that same result under ANTIPHON_C2300_INVENTORY=1 only. Require complete, identical CP-3 and CP-6 arrays including multiplicity, and zero problems on both. At this base expect 112 rows, 108 keys, 110 paths. Removing the slot method hit breaks C1323 markers-and-rows-agree. Even swapping two paths with counts unchanged must fail the receipt comparison. |

For R-2 use the original Z path `tests/Antiphon.Tests/ZetaTests.cs`. Compare exact problem bags as follows.

- `interpolation-hole-unlexable` loses the line-8 noncanonical error. Require `marker-noncanonical:{Z}:7` and `marker-without-row:antiphon|ZetaTests|N` together. Losing state inside the verbatim indexer again drops N.
- `nested-block-comment` requires only `lexer-failure:{Z}:6:CS1519`. The valid multiplication twin from S1 in V-3 must still give just `marker-noncanonical:{Z}:6`. Treating C# block comments as nesting hides that use.
- `dollar-run` requires only `lexer-failure:{Z}:5:CS9009` and the existing strict under-five-second check around Run. Sorting equal offsets by ID yields CS1519. V-3's quoted 131,072 dollars must still yield just `marker-without-row:antiphon|ZetaTests|M`. Use the antiphon suite and no Zeta row for both valid twins.

S1 requires failures at the stated assertions, including V-4 and V-5. Record already-green internal controls too, especially the literal-false real attributes in V-6 that the old text walk can see. A generic failure or a count alone cannot establish either blocker. Missing or truncated inventory output, a wrong case, a skip, a discovery error or a build failure invalidates the relevant proof. S2 requires all 19 executions green and the inventory comparison.

### Guard inventory

Count the reader's integrity and work bounds and its handoff to policy comparison. Count a shared rule once across spelling, line-ending and branch variants. The table names the decisive witness for each. **guards=31, mapped=31, missing=0, duplicate PC maps=0.**

| Guard | Plan boundary | Witness | Control |
|---|---|---|---|
| G-1 | D-1 · Valid interpolation cannot end the marker scan | V-1, V-9 | PC-1 |
| G-2 | D-1 · A method retains its own identifier | V-2 | PC-2 |
| G-3 | D-2 · Fixed portable Release symbols determine the active arm | V-5 | PC-3 |
| G-4 | D-2 · An original error is fatal even after the last hit and without agreement across alternatives | V-5 | PC-4 |
| G-5 | D-2 · Explicit directive messages do not invalidate syntax | V-7 | PC-5 |
| G-6 | D-2 · First error uses physical source order and line | V-4 | PC-6 |
| G-7 | D-2 · Unclosed raw literal points to its opening token | V-4 | PC-7 |
| G-8 | D-2 · Tied diagnostics preserve Roslyn order | R-2 | PC-8 |
| G-9 | D-2 · Independently complete prefix survives | V-4 | PC-9 |
| G-10 | D-2 · No suffix hits from recovered code | V-4 | PC-10 |
| G-11 | D-2 · An earlier list cannot credit an incomplete declaration | V-4 | PC-11 |
| G-12 | D-3 · Exact opener and one complete attribute per single-line list | V-3, R-2 | PC-12 |
| G-13 | D-3 · Account for the remaining whole words on a hit line | R-2 | PC-13 |
| G-14 | D-3 · Reference forms require an exact exemption path | R-2 | PC-14 |
| G-15 | D-3 · Limit comment exemptions to the permitted lines and spans | V-3, V-7, R-2 | PC-15 |
| G-16 | D-3 · Literal text cannot be credited or silently exempted | V-3, V-7 | PC-16 |
| G-17 | D-3 · Unsupported owner gives an explicit problem | V-3 | PC-17 |
| G-18 | D-3 · Syntax selects the direct enclosing type | V-3 | PC-18 |
| G-19 | D-3 · Disabled text without candidates has no authority | V-7, R-1 | PC-19 |
| G-20 | D-3.1 · Follow enclosing arms through an inactive nested else | V-6 | PC-20 |
| G-21 | D-3.1 · Earlier siblings must yield to the selected elif | V-6 | PC-21 |
| G-22 | D-3.2 · Resolve every candidate on a shared path | V-6 | PC-22 |
| G-23 | D-3.1 · Locate the same line and column after condition length changes | V-6 | PC-23 |
| G-24 | D-3.2 · Credit each occurrence once, only in its own view | V-6 | PC-24 |
| G-25 | D-3.2 · Malformed requested view fails explicitly | V-8 | PC-25 |
| G-26 | D-3.2 · Lost, changed or still inactive target cannot be guessed | V-8 | PC-26 |
| G-27 | D-3.2 · No cross-arm declaration binding, including on the original | V-8 | PC-27 |
| G-28 | D-3.3 · Bound distinct requested paths before parsing views | V-8 | PC-28 |
| G-29 | D-3 · A discovered class needs a covering row | V-6 | PC-29 |
| G-30 | D-1 · An unmatched class row remains outstanding | V-7 | PC-30 |
| G-31 | D-1 · The shipped slot source must reach the method-row comparison | R-3 | PC-31 |

### Positive controls

Execution status for every recipe is **binding required after Code**. Each PC has one variant `a`. All are `higher-tier-required`, reason `binding-missing`. The only mutation file is `tests/Antiphon.Tests/Scripts/LinuxOnlyCensus.cs`. Edit the indicated decision in ReadMarkers or its local helpers, or Run for the policy controls. Keep tests, fixtures and other checks intact. At confirmed landing O/L, the [binder](../../mechanical-pc-contract.md) resolves reviewed C, symbols, unique byte edits, hashes, exact commands and rebuilt outputs, expanded cases, full internal failure sets and assertion sites. No mechanical execution from prose.

The table binds literal method identities. For PC-1 only, execute `/*/*/LinuxOnlyCensusLexerTests/FindsLaterMarker*` to include all nine argument rows. Inspect each label in the fresh TRX. For every other row use its literal filter unchanged.

Require the stated difference at the assertion or in the aggregate ShouldAllPass failure. A companion outside the bound failure set must remain green.

| ID | Compiling defect and reachable input | Detecting filter | Decisive red |
|---|---|---|---|
| PC-1 | Stop collecting hits at the first interpolated string expression. All nine put M after it, including the three S1 passes. | `/*/*/LinuxOnlyCensusLexerTests/FindsLaterMarker` | All nine marker-key comparisons go from [K] to empty, with an outstanding K. |
| PC-2 | Substitute the owner's identifier for the method identifier. The slot has a method row only. | `/*/*/LinuxOnlyCensusLexerTests/Rc21MethodAndNeighbours` | Slot method list changes from the single C2061 method to C0824WorkspaceSlotServerTests. Both triples also collapse to Neighbours. |
| PC-3 | Omit NET9_0_OR_GREATER from the options. There is no marker in the broken arm to trigger projection. | `/*/*/LinuxOnlyCensusLexerTests/OriginalMustParse` | Project-symbol case loses 3/CS1525 and turns true with K retained. The two-arm case still fails at 6. |
| PC-4 | Intersect original errors by ID and offset with a second parse adding WINDOWS. Keep the original hits. | `/*/*/LinuxOnlyCensusLexerTests/OriginalMustParse` | 6/CS1525 disappears because the other error is at 4. The marked prefix alone makes Ok true. The project-symbol failure stays. |
| PC-5 | Include CS1029 in syntax errors. Put the active #error at line 1 before M. | `/*/*/LinuxOnlyCensusLexerTests/ConditionalBoundaries` | Clean result gains 1/CS1029. The guarded inactive #error still passes. |
| PC-6 | Report the diagnostic's mapped line. The valid line directive precedes the broken field. | `/*/*/LinuxOnlyCensusLexerTests/FirstPhysicalFailure` | Regular truncation reports 700/CS1010 instead of 3/CS1010 on both encodings. |
| PC-7 | Use the EOF line directly for CS8997. Keep the extra raw content line. | `/*/*/LinuxOnlyCensusLexerTests/FirstPhysicalFailure` | Raw opener 3 becomes 4 with the same ID. |
| PC-8 | Order diagnostic ties by ascending ID. Both errors start at the dollar run. | `/*/*/ReleaseGatePlatformTests/C1686_LinuxOnlyCensus` | c1686-dollar-run-is-linear gets 5/CS1519 instead of 5/CS9009. Timing failure earns no credit. |
| PC-9 | Clear collected hits for the file on syntax error. M ends on line 1. | `/*/*/LinuxOnlyCensusLexerTests/FirstPhysicalFailure` | Marked regular case loses K and P and adds the outstanding row after 3/CS1010. |
| PC-10 | Let complete declarations after the first erroneous line through while retaining the diagnostic. | `/*/*/LinuxOnlyCensusLexerTests/FirstPhysicalFailure` | Two-error input credits M at 5 and loses the outstanding row. 3/CS1525 remains. |
| PC-11 | Use only list position for the cutoff, ignoring whether the owning declaration is complete before it. | `/*/*/LinuxOnlyCensusLexerTests/FirstPhysicalFailure` | Early list at 2 now credits the broken MarkedTests at 3. Empty keys become [K]. |
| PC-12 | Accept the first attribute of a multi-attribute list when it has the exact opener. Test comes second. | `/*/*/LinuxOnlyCensusLexerTests/LiteralBoundaries` | First-position NLO at 2 gives a class hit instead of only marker-noncanonical. |
| PC-13 | Stop scanning the line after accepting its first list. The second use is on the same physical line. | `/*/*/ReleaseGatePlatformTests/C1686_LinuxOnlyCensus` | second-use-on-marker-line loses the line-3 noncanonical error while ZetaTests still lacks a row. |
| PC-14 | Extend reference exemptions to all of tests/Shared/. OtherWitness.cs contains only allowed reference shapes. | `/*/*/ReleaseGatePlatformTests/C1686_LinuxOnlyCensus` | reflection-outside-exempt-file loses both noncanonical lines 3 and 4. |
| PC-15 | Exempt every line wholly inside a leading block, including an unstarred interior. | `/*/*/LinuxOnlyCensusLexerTests/ConditionalBoundaries` | Projected Windows comment loses the error at 3. The outstanding K alone is insufficient. |
| PC-16 | Skip all whole words inside multiline raw string tokens. The projected literal has no comment. | `/*/*/LinuxOnlyCensusLexerTests/ConditionalBoundaries` | Raw lookalike loses the error at 3 and keeps only the outstanding K. |
| PC-17 | Ignore a parsed list attached to a field. No policy row can produce a secondary error. | `/*/*/LinuxOnlyCensusLexerTests/LiteralBoundaries` | Field case loses marker-unparsed at 2 and becomes true. |
| PC-18 | Bind methods to the outermost containing type. No class marker masks the inner method. | `/*/*/LinuxOnlyCensusLexerTests/LiteralBoundaries` | Method RunInner moves from Inner to Outer in the exact key. |
| PC-19 | Skip files with any literal-false arm before collecting hits. Both infrastructure files contain one, the 14 corpus inputs do not. | `/*/*/ReleaseGatePlatformTests/C2300_CensusCorpus` | R-1 alone loses both paths and its three method identities. V-9 stays complete. |
| PC-20 | Activate every false test along the nested path, including the inner condition before the wanted else. | `/*/*/LinuxOnlyCensusLexerTests/DormantArms` | Nested case loses U's key. The placeholder wins and the target at 6 stays disabled. Even a loud refusal fails the exact key check. |
| PC-21 | Force the preceding if true when selecting the literal-false elif. | `/*/*/LinuxOnlyCensusLexerTests/DormantArms` | Sibling case loses U's key at 5. The unchanged target check may refuse but cannot supply the key. |
| PC-22 | Keep only the first pending occurrence per arm during grouping. The two marked classes share one elif. | `/*/*/LinuxOnlyCensusLexerTests/DormantArms` | SecondTests disappears from the four-key comparison. FirstTests remains. |
| PC-23 | Look up the projected attribute using the original absolute offset. Selecting A replaces one character by four. | `/*/*/LinuxOnlyCensusLexerTests/DormantArms` | Mixed case loses U at column zero, including on CRLF. An unchanged-offset lookup lands before the list. |
| PC-24 | Append the original active problems once more per requested path after final deduplication. Noise precedes both requested paths. | `/*/*/LinuxOnlyCensusLexerTests/DormantArms` | Noise problem count at line 1 goes from one to three despite identical four keys. |
| PC-25 | Treat the malformed view as fully accounted for with no hits or problems. Original is clean and the bad arm has no row. | `/*/*/LinuxOnlyCensusLexerTests/UnresolvedIsAnError` | Broken arm loses 2/CS1525 and turns true. |
| PC-26 | Treat a lost enclosing directive as a resolved exemption. The outer projection swallowed the inner pair in a raw literal. | `/*/*/LinuxOnlyCensusLexerTests/UnresolvedIsAnError` | Changed structure loses unsupported-conditional-marker at 4. No syntax error can substitute. |
| PC-27 | Accept the selected syntax parent despite a directive splitting the list from its declaration. Both alternatives parse. | `/*/*/LinuxOnlyCensusLexerTests/UnresolvedIsAnError` | Original and wrapped cases invent B and report marker-without-row instead of refusal at 1 and 2. |
| PC-28 | Increase the distinct-path limit to 257. There is one candidate per arm and no other fault. | `/*/*/LinuxOnlyCensusLexerTests/UnresolvedIsAnError` | Refusal at 770 disappears and the 257 class keys are credited. The 256-path case stays green. |
| PC-29 | In Run omit class markers from the missing-row comparison while keeping the returned keys. | `/*/*/LinuxOnlyCensusLexerTests/DormantArms` | Both parked cases keep K and U but lose the sole marker-without-row and become true. |
| PC-30 | In Run omit unmatched class rows from rowsWithoutMarkers. K has no matching type or method hit. | `/*/*/LinuxOnlyCensusLexerTests/ConditionalBoundaries` | Each disabled lookalike retains its line-3 noncanonical error but loses row-without-marker for K. |
| PC-31 | Add the exact shipped slot source path to the fixture exclusion prefixes. The roster and real CARD-2061 row remain. | `/*/*/ReleaseGatePlatformTests/LinuxOnlyWindowsExclusionPolicy` | C1323 markers-and-rows-agree gains row-without-marker for the full V-2 slot method key. The other five assertions must pass. |

**Execution and evidence.** Code runs ordinary V/R only. Review judges S1 and S2 together, including the unexecuted recipes. Post-land SourceLanding Mutation runs all 31 and checks for missing controls. Every variant touches the same reader, so run separately, locally, in the supplied snapshot. Use [the checkpoint phase contract](../../testing-and-build.md#mutation-stage-positive-control-execution-card-0451) and one leased rebuild of tests/Antiphon.Tests per phase. Baseline green → break and observe the named red → restore exact bytes even after failure → rebuild and rerun green. Require fresh loaded output, CHECKPOINT line, report, build log, TRX, assertion detail and restoration record in the assigned external evidence root per attempt and phase. No snapshot commit, push or external execution.

Driver exits must be 0/1/0. PC-1 has Min 9, passes 9/0/9 and failures 0/9/0. Every other PC has Min 1, passes 1/0/1 and failures 0/1/0. No skips, wrong identities, extra failures or missing cases. A surviving or masked mutant, build or fixture failure, timeout or stale output cannot count as a red. Bind and resolve any such gap separately.

### Out of scope

D-4 owns the **separate** impact-selection follow-up. Leave selector rules, pre-cut execution, compiled native witnesses, platform obligations, the slot workaround and deployment alone. Unchanged attribution, routing, coverage simulation and reader-independent policy checks remain regression controls under R-2/3. No new guards in those components. A source parse cannot establish semantic alias resolution or every build configuration. Flag repeat admission, Git calls or hashes to detect outside writes on owned paths as unnecessary complexity under CARD-2590. The risk is recorded under Known issues.

### Existing tests affected

The [CARD-1782 lookup above](#existing-tests-affected) names ReleaseGatePlatformTests, TestFixtureCleanupGuardTests, TestLaneCategoryGuardTests, CapacityRecoveryServiceUnitTests, LiveLaneReceiptTests and RunnerRetireServiceUnitTests. Only the new LinuxOnlyCensusLexerTests and three methods in the changed ReleaseGatePlatformTests are direct. The 14 sources and two infrastructure files are data. No migration, public DTO or route, operation label, remote script function or statement budget is affected.

### Cost

**Ordinary V/R floor (Code) = 60 min** across two independent invocations, 30 for S1 and 30 for S2. **PC floor (Mutation) = 744.6 min. Combined = 804.6 min.** These sums exclude admission, cold tooling, authoring, binding, discovery of additional controls, reporting and reruns. They are scheduling allowances across distinct invocations. Never run all six rows together.

The original **24 min** is a reasonable typical allowance. The [352-pair Linux sample](#performance-budget) gives 568.7 s median build plus first driver. Adding 21 s and 33 s for two focused drivers gives 622.7 s per SHA, 20.8 min for two. Rounding each charge separately gives (10 + 1 + 1) × 2 = 24. The table now budgets twice the sum of the build p95 where applicable and the focused driver allowance, rounded up to whole minutes per row.

| Selection | Build and driver proxy, seconds | EstimatedMinutes per row | Driver limit |
|---|---|---:|---:|
| CP-1/4 · 16 Unit cases | 782.4 build p95 + 12 launch + 8 body including fixtures + 1 teardown | 27 | 1 min |
| CP-2/5 · corpus and C1686 | shared build + 12 launch + 2 prep + 3 corpus + 2 C1686 + 1 cleanup + 1 settlement | 1 | 1 min |
| CP-3/6 · shipped policy | shared build + 12 launch + 20 roster and census + 1 teardown | 2 | 2 min |

The focused driver projections use the retained 10.12–12.95 s lexer hosts, 17.02 s platform host, 19.57 s policy observation and subsecond corpus probe above. The broader 140.6 s driver p95 includes unrelated tests. There is no measured p95 yet for these new methods, warm outputs, forced rebuilds or Windows. TestDesign's initial Linux import took 154 s wall including 65 s reported for building the checkpoint tool. Allow 2.6 min separately on a cold mirror.

**PC cost by detecting filter.** Use the [69 single-row Linux observations](2026-12-23-card-2269-evidence-and-scratch-retention-plan.md#cost), Dec 14–22, load 3.47–43.29, median build 438 s, median pair 530.4 s, pair p95 901.8 s at `79cd2a31988b676d4f27883e6081f48aa9bec238`. The 31 cycles require 93 phases. Each cycle pays three independent builds and exact-method drivers plus 1 min for edit, restore and evidence checks. Round each cycle up to 0.1 min. Allow the larger cohort's 29 min execution and 7 min admission per phase. No PC reuse savings.

| Filters above | Cycles | Baseline, mutant and restored per phase | Cycle | Subtotal |
|---|---:|---:|---:|---:|
| Controls PC-1–30 · eight Unit methods, C1686 and corpus | 30 | 438 + 21 s | 24.0 min | 720 min |
| Control PC-31 · exact shipped method | 1 | 438 + 33 s | 24.6 min | 24.6 min |

**[R10 and R11](../../test-performance-standards.md#r10-cheap-seams)**

- **1–4.** Every selected case starts 0/0/0 children in setup, Run and cleanup on both platforms, including launcher descendants. Windows adds 0 s at 0.6 s/start. Count build, driver and TUnit start outside the cases. Share immutable policy inputs and parse options per host. Keep mutable roots private. Write one small source per lexical input directly. Only the cap pair needs 256/257 paths. Retain the two dollar stress inputs. V-9 needs the actual 14 source contexts (695,398 bytes here), R-1 its two files and R-3 the shipped checkout. No Git history, service, DB or broker setup.
- **5–8.** No product deadline, clock, sleep or polling. Retain the inherited five-second regression ceiling. Real local files and Roslyn exercise the decision in process. No CLI contract or command-string checks. Share one read, original tree and candidate inventory per file. Reuse R-3's result for the evidence. Review must confirm one view per distinct requested path, one hit per original position and the early cap in the code. Aggregated keys alone cannot prove those internal counts. Parsing once per word or rescanning the inventory in each view risks quadratic growth. Full view parsing costs up to file length × distinct requested paths, capped at 256. Never enumerate symbol permutations.
- **9–12.** Independent inputs may overlap with separate roots, counters and results. No child or mutable shared service needs a new limiter. Two native builds at distinct committed SHAs, at most one cold in this worktree. Each serves three exact drivers. Four avoided builds save about **29.2 min** at 438 s each. No separate Unit shard, wider category or extra class is needed. Both direct callers, the reproducer and all regressions have a row.
- **Gaps and timing.** No missing seam. Treat estimates as provisional under CARD-2300/CARD-1404. Retain the performance budget's per-case and phase evidence for red, green and the next three routine observations per available OS. Include slot, build, launch, per-file I/O, parsing, comparison, disposal and reporting. Label unsplit spans unknown and unexplained wall as remainder. No timing-only reruns. For any selection, batch, row or run expected or observed over 30 min, send the exact filter, SHA, host/load, timing and run ID to Debug before repeating. This includes any proposed combined battery.

### Checkpoints

Keep the six rows in the portable Any lane with live defaults. Import once in the assigned worktree. In the ignored YAML set `build.slotWaitMinutes` to 7, `timeouts.rowMinutes` to 27 for the build and the six `timeoutMinutes` to 1, 1, 2, 1, 1, 2 in order. Replace the importer's provisional 81/15/15 defaults on both slices. The two 81-minute advisories come from tripling estimates that include a build. Splitting a 16-case driver cannot reduce that shared compile.

```sh
scripts/antiphon checkpoints import --plan docs/superpowers/plans/2026-12-23-card-2300-census-lexer-plan.md --out .antiphon/checkpoints/c2300.yaml
```

Run once per committed and pushed group, changing S1 to S2 only after the fix. Use native bin/obj and head proof. Output labels identify build receipts. The selected default total is `max(30, 2 × 30 + 10) = 70` minutes per group (130 for all six). The `totalTimeoutOverrideReason` below accounts for one shared build and measured paired p95. Twice 859.8 s rounds up to 29 min of execution and twice 210 s allows 7 min of admission within 36 min wall. [Bare numbers mean seconds](../../../tools/Antiphon.Checkpoints/Program.cs#L721-L758). Keep the minute suffixes.

```sh
scripts/antiphon checkpoints run .antiphon/checkpoints/c2300.yaml --after S1 \
  --expected-source-sha "$(git rev-parse HEAD)" --total-timeout 29m \
  --total-timeout-override-reason "CARD-2300 shared build, pair p95 859.8 seconds" \
  --hard-wall-timeout 36m
```

Wait on the same run through exit 75. Exit 4 means unrun. Require fresh TRX per row, verified build provenance, unedited CHECKPOINT lines, failure details and separate run IDs for the two SHAs. Preserve S1's expected red report including CP-3. Match exactly 16 + 2 + 1 results per SHA. The OR prefixes must match only C1686 and C2300. The exact policy filter excludes `LinuxOnlyWindowsExclusionPolicy_uses_CLR_nested_and_generic_roster_identities`. Internal rows never inflate Min.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-c2300-red/` | any-lexer-red | `/*/Antiphon.Tests.Scripts/LinuxOnlyCensusLexerTests/*` | V-1–8 | 16 executed, S1 assertion failures, 0 skipped | 16 | 27 | |
| CP-2 | S1 | CP-1 | any-corpus-red | `/*/Antiphon.Tests.Scripts/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(C2300_CensusCorpus*)` | V-9, R-1, R-2 | 2 assertion failures, 0 skipped | 2 | 1 | |
| CP-3 | S1 | CP-1 | any-shipped-base | `/*/Antiphon.Tests.Scripts/ReleaseGatePlatformTests/LinuxOnlyWindowsExclusionPolicy` | R-3 | 1 passed, 0 failed or skipped | 1 | 2 | ANTIPHON_C2300_INVENTORY=1 |
| CP-4 | S2 | `tests/Antiphon.Tests -> bin-c2300-green/` | any-lexer-green | `/*/Antiphon.Tests.Scripts/LinuxOnlyCensusLexerTests/*` | V-1–8 | 16 passed, 0 failed or skipped | 16 | 27 | |
| CP-5 | S2 | CP-4 | any-corpus-green | `/*/Antiphon.Tests.Scripts/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(C2300_CensusCorpus*)` | V-9, R-1, R-2 | 2 passed, 0 failed or skipped | 2 | 1 | |
| CP-6 | S2 | CP-4 | any-shipped-green | `/*/Antiphon.Tests.Scripts/ReleaseGatePlatformTests/LinuxOnlyWindowsExclusionPolicy` | R-3 | 1 passed, 0 failed or skipped | 1 | 2 | ANTIPHON_C2300_INVENTORY=1 |
