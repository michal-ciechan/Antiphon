# Linux recovery for the 2026-12-20 portable cut

`CP-merge-subset-antiphon.tests.checkpoints` passed all 38 cases with 0 failures and 0 skips at `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0`. Run `20261221-065034-0f8b` executed once on native Linux in 150.135 seconds. It covered 28 confinement ledger cases and 10 receipt safety cases.

The runner imported the unchanged one-row table and used strict admission hashing, strict source verification and analyzers. Both the build and test received slots. The run, receipt validation, evidence guard and extracted pack validation each exited 0. The original refusal in `da8b1f16` remains recorded. All 20 temporarily staged caches were restored with matching filesystem identities.

| Evidence | Value |
|---|---|
| Archive | `/work/evidence/0282e5e2/recovery-transfer.tar.gz` |
| Size | 117,749 bytes |
| SHA-256 | `07c3b3836e95fdd39072fd9b0f253cf68913eebb46cf70dd96e457da25463773` |
| Sidecar | `/work/evidence/0282e5e2/recovery-transfer.tar.gz.sha256` |
| Receipt and report | `transfer/receipts/20261221-065034-0f8b/report.json` and `report.md` |
| TRX | `transfer/receipts/20261221-065034-0f8b/rows/CP-merge-subset-antiphon.tests.checkpoints/run.trx` |
| File checksums | `transfer/SHA256SUMS` |

The archive retains the original CHECKPOINT line and build provenance. All 30 file checksums verified after extraction.
