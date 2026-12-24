# CARD-2368 Linux admission companion: Antiphon.SessionRunner.Tests

Rows are exactly the filters `RcImpactCredit.Companion("Antiphon.SessionRunner.Tests")` (scripts/lib/Antiphon.Nightly/RcImpactCredit.cs) required at 2568fee814df65c759a74197d8dcbaf70227ff3b. Before each use, re-read `Companion()` at the new pin and update rows and counts if they changed. Usage: [README.md](README.md).

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
| --- | --- | --- | --- | --- | --- | --- | ---: | ---: | --- |
| CP-1 | S0 | `tests/Antiphon.SessionRunner.Tests -> bin-c2368-sr/` | c2368-companion | `/*/*/(C0824WorkspaceSlotResetTests*)\|(C0824WorkspaceSlotRehomeTests*)/*` | CARD-2368 reset/rehome | 84 executed and passed, 0 skipped | 84 | 12 | TUNIT_MAX_PARALLEL_TESTS=8 |
| CP-2 | S0 | CP-1 | c2368-companion | `/*/*/C0824WorkspaceSlotCustodyTests/C0824_UnpushedTipQuarantines` | CARD-2368 custody | 1 executed and passed, 0 skipped | 1 | 3 | TUNIT_MAX_PARALLEL_TESTS=8 |
| CP-3 | S0 | CP-1 | c2368-companion | `/*/*/C0824WorkspaceSlotCustodyTests/C0824_UnpushedReflogOnlyCommitQuarantines` | CARD-2368 custody | 1 executed and passed, 0 skipped | 1 | 3 | TUNIT_MAX_PARALLEL_TESTS=8 |
| CP-4 | S0 | CP-1 | c2368-companion | `/*/*/C0824WorkspaceSlotProcessScanTests/C0824_CwdHolderDefersThenQuarantines` | CARD-2368 holder probe | 1 executed and passed, 0 skipped | 1 | 3 | TUNIT_MAX_PARALLEL_TESTS=8 |
