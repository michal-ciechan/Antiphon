# CARD-2590 slice B repair after Review 0f621d6a

V-2 and R-1 require independent ledger operations to protect files staged since the preceding pass. Count one tracked-path lookup per operation through the native answerer. Seal the output before introducing a symlink at the index, let the link age past the cache threshold, preview, stage the payload with Git, verify the staged path and link, then preview and remove. Require refusal before and after staging for the link, admission only before staging for a regular index, and preservation of the directory and bytes in both cases.

Only the changed Git admission class runs in this repair. The earlier CP-1 through CP-25 and the original V-1 and V-3 write and report checks remain historical. No mutation runs.

## Performance budget

Provisional Linux budget per row is three minutes for the isolated build and one minute for the tests, excluding slot wait. Collect both samples in the checkpoint reports and TRX, with unavailable phases unknown. Each variant needs a separate disposable repository for destructive removal and four fixture Git calls. The linked variant waits 2.2 seconds to exercise the filesystem change-time rule. Keep existing deadlines and the class Git limiter.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-26 | S1 | `tests/Antiphon.Tests.Checkpoints.Contracts -> bin-c2590-index-link-red/` | link-red | `/*/*/CheckpointAdmissionGitContractTests/Direct_ledger_protects_a_file_staged_between_index_checks` | V-2 R-1 | linked index permits deletion, regular index protects the file | 2 | 4 |
| CP-27 | S2 | `tests/Antiphon.Tests.Checkpoints.Contracts -> bin-c2590-index-link-green/` | link-green | `/*/*/CheckpointAdmissionGitContractTests/*` | V-2 R-1 | both index cases and existing contracts pass | 11 | 4 |
