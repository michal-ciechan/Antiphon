# CARD-2368 Linux admission companion: Antiphon.Tests

Rows are exactly the filters `RcImpactCredit.Companion("Antiphon.Tests")` (scripts/lib/Antiphon.Nightly/RcImpactCredit.cs) required at 2568fee814df65c759a74197d8dcbaf70227ff3b. Before each use, re-read `Companion()` at the new pin and update rows and counts if they changed. Usage: [README.md](README.md).

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
| --- | --- | --- | --- | --- | --- | --- | ---: | ---: | --- |
| CP-1 | S0 | `tests/Antiphon.Tests -> bin-c2368-at/` | c2368-companion | `/*/*/C2368CheckpointSlotLayoutTests/C2368_CheckpointOutputReleasesAndReusesSlot` | CARD-2368 | 1 executed and passed, 0 skipped | 1 | 10 | TUNIT_MAX_PARALLEL_TESTS=8 |
| CP-2 | S0 | CP-1 | c2368-companion | `/*/*/C2368CheckpointSlotLayoutTests/C2368_ReferenceFolderIsATrackedLinuxDefault` | CARD-2368 | 1 executed and passed, 0 skipped | 1 | 3 | TUNIT_MAX_PARALLEL_TESTS=8 |
| CP-3 | S0 | CP-1 | c2368-companion | `/*/*/C2368CheckpointSlotLayoutTests/C2368_TrackedReferenceFolderReachesSdk` | CARD-2368 | 1 executed and passed, 0 skipped | 1 | 5 | TUNIT_MAX_PARALLEL_TESTS=8 |
| CP-4 | S0 | CP-1 | c2368-companion | `/*/*/HealthEndpointTests/C495_VersionAdvertisesLandV2` | CARD-2368 MVC smoke | 1 executed and passed, 0 skipped | 1 | 3 | TUNIT_MAX_PARALLEL_TESTS=8 |
