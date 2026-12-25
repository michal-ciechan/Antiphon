# Why three invariants escaped slice verification

Windows rc run `42b64602` at `f8b06df900d6687762faa1f9664ea58d5cca2d84` stopped after its first invariant chunk with 262 passed and three failed. The same three methods failed on that source pin on Linux.

## Introducing commits and cards

| Card | Source change |
| --- | --- |
| CARD-0275 | `af2975862164f93672b38e4c62844a285c680a63` prepended the server-test platform exclusions. `7ba7247a3e9f7fc87e47bff37d486f7beff30440` removed the redundant Linux-only case and its exclusion. The surviving Windows-test exclusion became the first rc row, where the fixture expected an E2E canary reason. |
| CARD-0271 | Plan `d5f3817779414617d983b371dce617daae820788` landed with the S1 reader and declared CP-2 for the later attention sweep. |
| CARD-0277 | Plan `a5ee0d5dbee6fb66047f8e063c1409e2067c6fd6` landed with the S1 pump guard and declared CP-3 and CP-4 for the later host-stats and Herdr changes. |
| CARD-0280 | Plan `5448b071a53881c5e7468240bf3d266a4ee0425a` landed with the S1 queue harness guard and declared CP-2 for the later construction guard. |

## Approving reviews

The published batch used the November 30 compile-only Merge rule. Reviews were scoped to direct slice classes. The CARD-0277 S1 write-up records `HostedPumpCancellationGuardTests` as its Review selection. The card-scoped Review outcome queries returned no rows for these four cards, so exact approving task IDs, Full or Interim scope, and the other executed selectors could not be verified. [CARD-0277 S1 write-up](2026-12-03-why-missed-lane-category-red-after-pump-guard.md)

## Outside the selection

The failed methods are in the `Antiphon.Tests` repository-invariant lane. `NativeLinuxPolicyWitnessMutationTests.New_exclusion_without_marker_fails` exposed the fixture's dependence on the first row's reason. Both `PlanCheckpointClassSelectionGuardTests` methods exposed the same four absent declarations. `C2082_Repository_readers_belong_to_the_invariant_namespace` reached the checkpoint audit after its reader-designation assertions passed.

The retirement ledger records the four exact operands on the partial master tree and preserves their checkpoint filters for later slices. Remove each corresponding ledger entry in the change that lands its class. The audit rejects retirements that resolve again.

## Cheapest pre-land check

These mappings identify the affected invariant classes for impact lookup and rc verification.

- `tests/test-execution-policy.json` → `/*/Antiphon.Tests.Invariants/NativeLinuxPolicyWitnessMutationTests/*`
- `docs/superpowers/plans/*.md` → `/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/*`

## Exemption

None.

## Recurrence after CARD-0278 S1

CARD-0278 S1 landed the plan with CP-5 targeting `CodexHerdrNonceTests`, which is scheduled for S4. The missing retirement entry repeated the failure repaired in `0e239f211bb6e0cd616dd42119f7d1f680ab3597`. Direct slice tests and the compile-only Merge left the checkpoint class audit to rc qualification.

Add the exact retirement when a plan lands ahead of its test class. Remove the entry in the same change that adds the class. After each batch of lands, commission a Debug or Test task pinned to the new master tip to run the full `Antiphon.Tests.Invariants` project and `PlanCheckpointClassSelectionGuardTests` before cutting the rc. The checkpoint guard runs in `Antiphon.Tests`, so the post-land task needs both selections.

## CARD-0278 managed-home catalog drift

Pre-cut sweep `d25a59ee` ran 708 repository invariants across 11 projects at master `7b9d59eea1fec9fb2267cd88738c48fe59984fae`. It passed 706 and caught two failures from the same stale catalog. `LiveLaneGateScanInvariantTests.CommittedCatalogIsWhatTheScannerWrites` found the first mismatch at line 1953 of `tests/live-lanes.json`. `LiveLaneInventoryInvariantTests.EveryLiveGateHasDisposition` reported unmapped gates. The scanner found 172 gates and the catalog had 163 rows. Both assertions still failed at master `df686aeacbcbe777cb7f2cd884c631694f7d0d65`.

The managed-home changes starting at `765a962a222635b93a5856f76a19e813e90301ac` introduced nine scanned `FakeLlmApiSelfTests` methods without refreshing the catalog. The first mismatch was the retained-home witness from `3d0c513047a851274a61a72985c0142a330c87d6`. These portable fixture self-tests exercise `RealCliStub` helpers without launching a CLI. The generator assigns them the same `diagnostic` disposition as the existing fixture rows, which keeps them required by rc. The fixture tests and a compile-only Merge cannot detect missing catalog rows.

The repository-invariant sweep is the pre-cut gate. Run it against the intended master cut SHA after the lands are in, including invariants that still run in `Antiphon.Tests` and the other owning projects. Hold the cut on any failure and run the sweep on the repaired tip.

## Script-model spawn lane overlap

Pre-cut sweep `609130a6` at `2592ccc824f04dd85f71396fff02b23b4704f893` found both probes failed after entering the lane 1.8424047 seconds apart. The isolated replay on the same build satisfied the one-second assertion and missed the scheduling delay seen under sweep load. Both probes had met while holding their permits in the sweep. The test now uses that rendezvous as its overlap witness, with the existing 120-second watchdog bounding a missing peer.

## Lane category guard read a diff fixture as source

Review fix-verification commit `42fbbc12e625e3eac979c732e14d402fd8523ff4` landed a raw-string diff fixture containing the context line `public class LeaseTests { }`. The lane category guard read that line as a class declaration and counted a later real `[Test]` as one of its members. The land had no lane category guard run, so post-land verification task `48941c9d` caught the false positive on master.

## Linux-only evaluator in a Windows rc chunk

Windows rc run `0d35e335` scheduled `EvaluationBudgetRefusesSlowDotnet` alone in `antiphon/ordinary-all-profile-940`. The test had skipped on Windows since October 29, and the expected-skip roster already matched its reason. The Windows planner uses the execution policy to decide which methods to schedule. One sibling already had a Windows exclusion, so the profile split the remaining methods into individual launches. The evaluator's only result was `NotExecuted`, and Microsoft.Testing.Platform returned exit 8. The roster census could verify the skip text while the test still lacked a Windows exclusion. The Linux-only marker and method-level exclusion now put the evaluator under the existing marker-to-policy census, and the roster invariant checks that the evaluator is excluded on Windows and stays required on Linux.

## CARD-0317 checkpoint selections and Review pump exits

Pre-cut sweep `b28af5fa` at `e22e4585a343c17697a5dc0ade77957c63a06152` passed 1,346 of 1,349 invariant tests. CARD-0317's plan landed with executable checkpoint rows for four later slices whose test classes did not exist yet, which two checkpoint-audit methods flagged. Two Review engine commits also landed cancellation catches without the pump guard's catch-specific proof. The transcript catch only ends the final sweep after the periodic loop has exited, and the OTLP catch only ends a bounded send after logging a drop. The sweep caught both gaps before the rc cut.

## Review test projects missing from the execution policy

Review changes #103, #106, #107 and #110 introduced five standalone test projects in `3b1d9414f9`, `5a0f9c9649`, `a7a48b76de`, `5464c059d0` and `7409164867`. The projects were in `Antiphon.sln`. The sweep `b28af5fa` checked solution membership, while the execution-policy census ran in the qualification prerequisite and in a scripts integration test outside the invariant selection. Windows rc run `64c811df` at `ad6f0774ab09744ca50daa3ad2a40d94a5ccea48` therefore refused all five unmatched projects before discovery or summary publication. `TestProjectSolutionMembershipTests` now calls the same policy census in the Linux pre-cut sweep. The impact lookup selects that class for `Antiphon.sln`, `tests/**/*.csproj` and `tests/test-execution-policy.json` changes.

## Compiled probe model could not name an internal EF entity

Review #106 commit `c6097fe9cf652a467e19be4fc19955ec588aa638` mapped the internal `ReviewConfigObservation` CLR type. The Review audit and schema tests exercised runtime EF. The probe model bake generated `typeof(ReviewConfigObservation)` in a separate assembly, where Roslyn rejected it with `CS0122`. MSBuild reported the bake failure as a warning, so a compile-only Merge could pass. The invariant chunks did not run `ChannelOutboundProbeModelTests`, an ordinary integration class. Windows rc `08b77c70` at `03e34e9af84532b5d7e87039e5b86458c0b9b305` first reported the missing or mismatched stage in group 98. A Linux build at the same pin logged the Roslyn error, and the exact test failed against staged key `8109c2b20508c527` while the staged probe assemblies computed `4429a310877b37f4`. The probe generator now resolves non-public type literals by assembly-qualified name and still compares the compiled and runtime models before publishing the stage. For EF mapping changes, the direct bake witness is `ChannelOutboundProbeModelTests.Probe_publishes_a_compiled_model_matching_its_runtime_model`.
