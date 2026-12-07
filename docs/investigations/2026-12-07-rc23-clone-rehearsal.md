# rc23 exact-pin clone rehearsal — 2026-12-07

**Window decision: NO-GO pending rehearsal evidence.** The production window remains closed.

| Preflight | Result | Evidence |
|---|---|---|
| Exact target and production identity | PASS | The remote `rc/2026-12-07.23` tip is `45a97f99ef4438523e20cafa1e1e716235cf133a`. Desktop `/health` returned 200 and both version endpoints reported `5c0883bf203d122fdc7d4556e79087af2a683669`. |
| Live ledger and host | PASS | PostgreSQL 16.14 on server2, 7,097,678,871 database bytes. Its 242 IDs match the exact frozen legacy manifest minus `20261128054109_AddReviewNodeExecutionWarnings`. Neither that ID nor the baseline marker is present. The candidate contains 243 frozen IDs and 34 baseline and successor IDs. Server2 had 457,127,030,784 free bytes on the Docker filesystem. |
| Latest verified archive | PASS | `antiphon-20261202T075004Z.dump`, 1,069,525,124 bytes. The configured destination's successful verification receipt reports 153 tables and hash prefix `ca2df39b9b36`, which matches the computed SHA-256 `ca2df39b9b361f300535609d4f764c605c621c9b25d85e5462d6858b00ad3749`. The OneDrive destination lists the same newest file. The archive is roughly five days older than the rehearsal. |
| Qualification observation | PASS | `qualification-observe` returned `completed` for `eec4ac16` at 06:35:23 UTC, native exit 1, `testsPassed=false`, and `coverageComplete=true`. The Impact result earns zero release credit. The runbook records the remote-spill fixture, persistence fixture and PR status regression. |
| Native Windows probe and AppHost restore | REQUIRED | The production-to-candidate diff changes `scripts/lib/Antiphon.Nightly/BuildSlot.cs`, `NativeProcessOwner.cs`, and adds `NativeProcessOwner.BuildSlot.cs`. The three rc-only picks do not change those files. The activation delta still changes the build-slot path. |

Source procedure: [rc23 activation runbook, step 2](2026-12-07-rc23-activation-runbook.md#2-human-only--approve-the-window-and-bind-the-exact-pin-clone-rehearsal).
