# CARD-2406 pack verify ignores the run's own zero-byte cleanup lock

## Decision

`validate --verify-pack` and `guard-evidence` share `EvidenceContentPolicy.RequirePack`. A zero-byte `.terminal-publication.lock` at the pack root is already skipped. The same run directory also keeps a zero-byte `.cleanup.lock` (the tool-copy cleanup gate). That file is `evidence_file_type` today. Skip a zero-byte `.cleanup.lock` at the pack root the same way. A nonempty `.cleanup.lock`, a zero-byte file of any other name, and a file whose extension is outside the admitted set still fail `evidence_file_type`. The admitted extensions stay `.json`, `.jsonl`, `.ndjson`, `.trx`, `.log`, `.md`, `.txt`, `.yaml`, `.yml`, plus `*-report.html`.

Rejected: deleting the lock before verify, and adding `.lock` to the extension set. The lock is the tool's own gate and must stay; a general `.lock` admission would accept foreign locks.

## Ground truth

| Fact | Source |
|---|---|
| Zero-byte `.terminal-publication.lock` is skipped | `EvidenceContentPolicy.RequirePack` |
| The run directory retains `.cleanup.lock` | `ToolCopyCleanup` writes `.cleanup.lock`; investigation 2026-12-03 recorded `evidence_file_type: .cleanup.lock` |
| `--verify-pack` scans the evidence file's directory | `Program.Validate` |

## File slices

- S1 test: `tests/Antiphon.Tests/Checkpoints/CheckpointEvidenceContentTests.cs` method `C2406_zero_byte_cleanup_lock_passes_verify_pack`. That file is compiled by `tests/Antiphon.Tests.Checkpoints` (`Compile Include="../Antiphon.Tests/Checkpoints/**/*.cs"`), not by `tests/Antiphon.Tests`. Red before the policy change.
- S2 fix: `tools/Antiphon.Checkpoints/Evidence/EvidenceContentPolicy.cs` only.

## Performance budget

One isolated build of `tests/Antiphon.Tests.Checkpoints` and one class filter. EstimatedMinutes 15. No repeat. No full assembly.

## Verification design

### Witnesses

| Id | What it proves |
|---|---|
| V-1 | A run directory with a zero-byte `.cleanup.lock` passes `validate --verify-pack`. |
| V-2 | A nonempty `.cleanup.lock`, a zero-byte file of any other name, and an unknown-extension file still fail `evidence_file_type`. |

The red run is this same row at the S1 commit: V-1 fails and V-2 holds. The green run is the row at the S2 commit.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.Tests.Checkpoints -> bin-c2406-green/` | cleanup-lock | `/*/*/CheckpointEvidenceContentTests/*` | V-1, V-2 | 12 passed, 0 failed, 0 skipped | 12 | 15 |
