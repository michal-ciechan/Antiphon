# CARD-0635 unbound recovery controls

Original Code owner `c511cdc4-554d-4dc1-b259-660a9764fe61`. The [plan](../plans/2026-12-27-card-0635-reviewed-detached-source.md) assigns no PC IDs. Bind only to a confirmed SourceLanding. Each variant needs an assertion failure, exact restoration and a green run of the same method in Antiphon.Tests.

Use `/*/*/AgentTaskLandAdoptionTests/C635_ReviewedRecoveryRequiresCleanDetachedHeadAtUnclaimedOwnerTip` for the following independent variants.

| Change | Expected failure |
|---|---|
| Refuse every detached HEAD | The exact case records a refusal instead of publishing. |
| Omit the comparison with the reviewed SHA | Both local tips behind no longer get the required refusal. |
| Accept a symbolic source ref | The alias case loses its branch mismatch. |
| Ignore another registration holding the source branch | The second checkout loses its refusal. |
| Ignore the active sequencer | The rebase loses its refusal. |
| Accept dirty status | The dirty case loses its refusal. |

Use `/*/*/AgentTaskLandRequestTests/C603_PlainFailedCodeOwnerRefusalNamesReviewedRecovery` for the guidance. Removing the reuse option must fail the Failed or Blocked Code message check.
