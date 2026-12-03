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

## Review artifact route documentation

GitHub #110 added the node artifact aliases in `deb1a993ce2c425efeffd60f0f323130fc9e356a` and the ZIP endpoint in `e1e57a6e897a2b4ee7f479c624e85d826ef83aaa`. Their API table rows landed later in `16be49cd55a47b72a54edc56ffc90d2de6c9fbdd`, after the pin for rc thirteen (`0d35e335`). The compile-only Merge ran no route documentation check, and `ReviewEngineRouteDocumentationTests` was in ordinary group 98, outside the pre-cut invariant sweep. The class replay at `6d629de7c36a20cd260f349cadfaa08733edef6f` found a new instance of the same gap. `POST /api/review-runs/{id}/events/replay` from `dcdff47bdefdc72118240e375409ce48e15e540b` had no route table row. Add `/*/Antiphon.Tests.Application/ReviewEngineRouteDocumentationTests/*` from `Antiphon.Tests` to the whole-invariant sweep's class list. The guard starts the test host and compares its registered routes against both API tables, so `server/Api/Endpoints/Review*Endpoints.cs` and the two API documents are also direct inputs for impact selection.

## Script-model spawn lane overlap

Pre-cut sweep `609130a6` at `2592ccc824f04dd85f71396fff02b23b4704f893` found both probes failed after entering the lane 1.8424047 seconds apart. The isolated replay on the same build satisfied the one-second assertion and missed the scheduling delay seen under sweep load. Both probes had met while holding their permits in the sweep. The test now uses that rendezvous as its overlap witness, with the existing 120-second watchdog bounding a missing peer.
