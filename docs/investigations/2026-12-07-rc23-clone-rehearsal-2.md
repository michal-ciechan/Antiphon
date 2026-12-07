# rc23 clone rehearsal, part 2

**Production window remains closed pending the clone, rollback and smoke receipts.** Production stays on `5c0883bf203d122fdc7d4556e79087af2a683669`. The compared rc ref is `rc/2026-12-07.23` at `45a97f99ef4438523e20cafa1e1e716235cf133a`.

| Step | Result | Evidence |
|---|---|---|
| Production read-only preflight | PASS | Desktop `/health` returned 200 and `/api/version` returned the old SHA. The server2 PostgreSQL production container was attached to `antiphon-server2-postgres_pgdata` and held 242 migration IDs. Before inventories were captured. |
| Archive identity and isolated restore | PASS | `antiphon-20261207T085301Z.dump`, 1,097,157,270 bytes, SHA-256 `abdeb6078ff421c4f59bebc84bc6cc2c2e73accee18743e366be6fab013ae3e1`. Stream and restore took 603.149 s. The clone held the exact 242-ID legacy set, 36,645 `AgentTasks` and 5,515,707 `TranscriptEntries`. |
| Exact-pin native probe and AppHost restore | REQUIRED, PASS | The old-to-rc23 delta changes `BuildSlot.cs` and `NativeProcessOwner.cs` and adds `NativeProcessOwner.BuildSlot.cs`. Native Windows 10.0.19045 and PowerShell 7.7.0 ran fresh-process probe and restore with the process opt-out absent, two granted and released leases, and both child exits 0. |
| Qualification observation | COMPLETE, FAILED | Impact run `eec4ac16` completed at 06:35:23 UTC with failed tests and complete coverage. It earns zero release credit. |
| Linux image builds and application starts | IN PROGRESS | Server2 has granted the stepping-stone image build its own lease. |

[Activation runbook](2026-12-07-rc23-activation-runbook.md#2-human-only--approve-the-window-and-bind-the-exact-pin-clone-rehearsal) · [Part 1 rehearsal](2026-12-07-rc23-clone-rehearsal.md)
