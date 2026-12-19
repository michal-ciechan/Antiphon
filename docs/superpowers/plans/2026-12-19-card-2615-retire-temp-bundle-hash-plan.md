# CARD-2615 · Retire-temp bundle hashing

Use the [implementation plan and closed checkpoint outline](2026-12-19-retire-temp-bundle-hash-plan.md) for TestDesign and Code. Append verification and the manifest there.

## Ground truth

| Card assumption | Finding at `799c614a9a2e2997bf3af8cd9abc69bb04d92d49` |
|---|---|
| Two repos share a bundle. | One graph produces two separately uploaded files. |
| Control repeats the hash. | The desktop hashes the graph once at creation and both files during set construction and again during control. |

## Decisions

Follow [D-1 through D-3](2026-12-19-retire-temp-bundle-hash-plan.md#decisions). Only a known copy inherits the writer's digest. Binding each file separately preserves change detection. Sharing a repository verdict could miss a withdrawn ref.

## Slices

1. Add the control clock in `C1609Coordinator.cs` and `C1609HostProof.cs`. Reproduce the timeout in `RetirementOriginControlTests.cs`.
2. Bind the files in those two production files and document the receipt in `docs/docker-stack.md`. Run [CP-2](2026-12-19-retire-temp-bundle-hash-plan.md#closed-checkpoint-outline-for-testdesign) including all eight CARD-2614 cases. See [existing coverage and CARD-1782](2026-12-19-retire-temp-bundle-hash-plan.md#existing-tests-affected).

## Performance budget

The [phase budgets and measurements](2026-12-19-retire-temp-bundle-hash-plan.md#performance-budget) allow 11 min red and 14 min green. Use one build per SHA and one shared native fixture. The 28 min paired execution target is about twice the 831 s proxy p95. Account for admission separately.
