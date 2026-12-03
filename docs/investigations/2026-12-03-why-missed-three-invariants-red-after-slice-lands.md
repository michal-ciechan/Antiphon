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
