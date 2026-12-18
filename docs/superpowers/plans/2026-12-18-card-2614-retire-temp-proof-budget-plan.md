# CARD-2614 · Retire-temp proof budget plan

Use the [full plan and checkpoint outline](2026-12-18-retire-temp-proof-budget-plan.md) for TestDesign and Code. Append the verification design and checkpoint manifest there.

## Ground truth

| Assumption | Finding at `b3a3214b559e973b4a22c1fa8096b1f431f2da56` |
|---|---|
| Each mandatory renewal can use the host's 600 s read window. | The desktop subtracts prior proofs and live controls. Apply had only 268.7 s left at the first delete gate. |
| The existing 26,000 s ceiling limits every reply. | The poll loop can start synchronous work within the limit and send the result after expiry. |

## Decisions

Follow [D-1 through D-4](2026-12-18-retire-temp-proof-budget-plan.md#decisions). Limit each proof to 600 s within the existing invocation ceiling. A larger shared pool still lets earlier gates starve later ones. Keep fresh controls because a publisher can withdraw a required ref between effects.

## Slices

1. Drive the old accounting with the injected clock in `C1609Coordinator.cs`. Reproduce the exhausted allowance in `RetirementOriginControlTests` and cover the host ledger in `VolumeRetirementReceiptTests`.
2. Change only coordinator timing and `docs/docker-stack.md`. Run the [closed selection](2026-12-18-retire-temp-proof-budget-plan.md#checkpoint-outline-for-testdesign). [Existing coverage and CARD-1782](2026-12-18-retire-temp-proof-budget-plan.md#existing-tests-affected) stay with their owning lanes.

## Performance budget

The [measurements and phase budgets](2026-12-18-retire-temp-proof-budget-plan.md#performance-budget) give 11 min red and 14 min green with one build per SHA and shared green output. The paired execution target of 28 min is about twice the 826.71 s proxy p95. Account for admission separately.
