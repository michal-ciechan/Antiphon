# CARD-2590 slice B verification

The run owns its destinations throughout each pass. Concurrent outside changes after admission are unsupported. Keep the first refusal and child custody checks. A separate pass must observe changes.

- V-1 checks text, byte and first journal writes for one destination lookup before writing, and refusal of initially tracked paths.
- V-2 checks one tracked query per owned root and one digest per file for cleanup and preview. Direct ledger removal must still admit the root.
- V-3 checks that both reports are admitted once before writing either, including replacement.
- R-1 covers refusals, seal-time stat stability, anchored identity, nonrecursive deletion, report readback and persisted reasons.
- Measure the same local write and cleanup operations against both isolated outputs. Use the slot gate and exclude setup from the clock.

S1 groups pre-fix tests. S3 adds a pre-fix Linux filename case after inspecting the root lookup. S2 groups final production commits and includes that case in CP-4. After the OS declaration scanner rejected raw strings elsewhere in the test file, repeat S2 with fresh output IDs and the same selection for the separate partial test file. Each assembly has a separate isolated build. Estimates are provisional for Linux and include build time. Retain phase timings and wait costs from each run. No new timeouts or infrastructure. No assigned positive controls. Discovery belongs to SourceLanding Mutation.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-2590-red/` | custody-red | `/*/*/(HostCleanupCheckpointCustodyTests*)\|(HostCleanupCheckpointReceiptTests*)\|(CheckpointPerEntryRefusalReasonTests*)/*` | V-1 V-2 V-3 R-1 | repeated lookups and reads fail | 29 | 6 |
| CP-2 | S1 | `tests/Antiphon.Tests.Checkpoints -> bin-2590-outputs-red/` | outputs-red | `/*/*/OutputCleanupTests/*` | V-2 R-1 | repeated cleanup checks fail | 46 | 3 |
| CP-3 | S2 | `tests/Antiphon.Tests -> bin-2590-final/` | custody | `/*/*/(HostCleanupCheckpointCustodyTests*)\|(HostCleanupCheckpointReceiptTests*)\|(CheckpointPerEntryRefusalReasonTests*)/*` | V-1 V-2 V-3 R-1 | all listed, 0 failed | 29 | 6 |
| CP-4 | S2 | `tests/Antiphon.Tests.Checkpoints -> bin-2590-outputs-final/` | outputs | `/*/*/OutputCleanupTests/*` | V-2 R-1 | all listed, 0 failed | 46 | 3 |
| CP-5 | S3 | `tests/Antiphon.Tests.Checkpoints -> bin-2590-path-red/` | path-red | `/*/*/OutputCleanupTests/*` | V-2 R-1 | before the cleanup fix, expose literal backslash aliasing as well as duplicate checks | 46 | 3 |
