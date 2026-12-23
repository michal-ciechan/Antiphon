# Why the repository guards missed the smaller-builds project moves

Linux portable run `af7cbab9` at `5582c50b7dcf994c42601ccadf9f669132fa1ef3` found four failures in `CP-invariants-tests`. All four reproduced individually at `b163a47447ad5b4e610ad8eae4baba111b94a62e`.

## Introducing commits

The [smaller builds plan](../superpowers/plans/2026-12-15-smaller-builds-project-split.md) records the moves.

| Step | Commit | Missed binding |
| --- | --- | --- |
| 5a | `788c82463cd8e9211338f1b66632c7ee5092cea1` | The deferred HostCleanup method kept its name but changed assembly. |
| 5b | `8ae22dfd7ed04b6e4a0a764f14631b200261e167` | The retained instruction defaults test moved to Core and changed class. Discovery and the execution attribute comparison still looked in the main assembly. |
| 5g | `277ef35c0768109bfbb823f03b6e3894b7102535` | Four ApiKeys classes supply 90 of the 91 historical CARD-1610 CP-51 cases. Their new project was absent from both historical discovery and the live gate scanner. |

## Approving reviews

The commits and plan record the extractions and case counts. They do not identify approving Review tasks, Full or Interim scope, or executed filters. Those details remain unverified.

## Outside the selection

The affected `RepositoryInvariant` tests still compile in `Antiphon.Tests`. Listing or running the destination projects alone cannot check which assemblies those guards discover or which source directories the gate scanner reads. The name-based bindings compile even when the target moves.

## Cheapest pre-land check

For moves from `tests/Antiphon.Tests/**`, use the destination paths to select these classes in `Antiphon.Tests`.

- `tests/Antiphon.HostCleanup.Tests/Infrastructure/HostCleanupCheckpointExtractionTests.cs` and `tests/Antiphon.Server.Core.Tests/Application/PolicyRefreshContractTests.cs` → `/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/*`
- `tests/Antiphon.Server.ApiKeys.Tests/ApiKeys/*.cs` → `/*/Antiphon.Tests.Invariants/HistoricalCheckpointCaseSelectionTests/*` and `/*/Antiphon.Tests.Invariants/LiveLaneGateScanInvariantTests/*`

## Exemption

None for the compiled owner moves. The [earlier catalog drift](2026-12-03-why-missed-three-invariants-red-after-slice-lands.md#card-0278-managed-home-catalog-drift) also involved a stale catalog. Here the scanner needed to follow the moved diagnostic before regenerating the file.
