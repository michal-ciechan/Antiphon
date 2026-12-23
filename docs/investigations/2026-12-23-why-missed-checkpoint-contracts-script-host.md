# Why the Contracts build lost its bounded reader host

## Introducing commit/card

CARD-2153 commit `5fb42ae93a3777ffd4b2e61cd3adc3030f94c12f` removed the
ScriptHarnessHost build reference and staging item from Checkpoints.Contracts.
Its dependency test treated both as forbidden. The plan counted direct callers
and missed the call through `scripts/test-checkpoint-bounded-readers.mjs`.
Node resolves the host relative to the loaded Checkpoints DLL in the Contracts
output. Each test project stages its own helpers through `tests/Shared/StagedHelpers.targets`.

## Approving reviews

Final/Full Review `5e989676` ran two Unit methods in `20261222-113946-78da`.

- `/*/Antiphon.Tests.Checkpoints/CheckpointContractDependencyTests/Contracts_keep_only_the_required_hosts`
- `/*/Antiphon.Tests.Scripts/ScriptProjectDependencyTests/Scripts_build_without_the_land_graph_auditor`

## Outside the selection

Neither method launched the Linux FIFO probe. The previous rc tip
`48fcd5ec169a81ac6fb1fa2f7075ad08b95087ff` still had both declarations.
The December 23 portable plans for attempts 2 and 3 omitted the class.
Attempts 4 and 5 selected it but stopped at the land graph and file ceiling
respectively, before Contracts ran. Attempt 6 reached the class on Linux.
Windows excludes this Unit class under the checkpoint-contracts policy in
`tests/test-execution-policy.json`, consistent with its `NativeLinuxOnly` attribute.

## Cheapest pre-land check

`tests/Antiphon.Tests.Checkpoints.Contracts/Antiphon.Tests.Checkpoints.Contracts.csproj`
→ `/*/*/CheckpointContractDependencyTests/*`

The corrected test checks both build-only declarations even on a warm checkout.
For a clean Linux execution check, run `/*/*/CheckpointBoundedReaderTests/*`
in the same project. At the failing revision, `scripts/antiphon impacted-classes`
for the project file alone selected neither class.

## Exemption

None.
