# CARD-2369 · Workspace quarantine recheck excludes verified-disposable non-lingering entries

**Confirmed historically and already fixed. Recommend closing CARD-2369.** Master `97e819f2a5d09cecbd19de73d0b6b3e9ec033c4d` and the deployed server2 runner both select eligible filesystem resets. No new code, server restart or runner rollout is needed for this card.

## Why the five rows were skipped

Antiphon CARD-2368 and the December 8 note on CARD-2061 identify the December 7 rc23 server2-temp incident. Five `filesystem/reset` rows recorded `clean: protected_repository`. At 23:04:19 UTC the runner reported five open directories against a limit of four and refused task `5fa4bdaf`.

On image `45a97f99ef4438523e20cafa1e1e716235cf133a`, release recorded reset failures but saved a settled generation only for `custody/lingering`. Maintenance required both that generation and that exact class/reason. **Zero of five** could reach the Git checks, irrespective of `ScheduledExecute` (`src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs:125–130,557–560,1246–1247,1405–1411`, hereafter Pool). The historical rows establish exclusion. They cannot prove all five would have passed disposal.

## What landed

- CARD-2403 `988948a6426fbc0c69e039f371dbeba7f2ff19c2` covered incomplete scans. CARD-2440 `d1e8fb4a4906bf7774125e7c2fb6f6962e8a7915` covered settled `clean: ` refusals and free-slot cold clean failures. CARD-2541 `766366ec2e679b3f69209aa651cbedd4e6ee6619` included abandoned lease-time resets and separated `AutoReleaseVerifiedQuarantines` (default true) from `ScheduledExecute`. These filesystem cases exclude errors naming a PID. Dirty, unpushed and nested custody rows stay outside the selector (master Pool:814–821,1669–1674,1886–1925,1965–1966,2496–2498 and `PhoneHomeWorkspaceSlotSettings.cs:24–31`).
- Startup and subsequent slot operations, throttled to 15 minutes, check up to four rows per pass, least recently checked first (`RunnerWorkspaceSlotExecutor.cs:113–124`, Pool:30,1927–1933,2684–2688). The runner checks inactive path, registration, slot and directory generation, plus task and lease for settled rows. It requires a complete empty holder scan, fresh origin heads within a 15-second fetch budget, published history, clean tracked state and nested repository proof (Pool:1112–1125,1449–1497,1968–2064,2146–2166).
- Refusal records `LastAutoCheckAt` and `automatic: <reason>` on the open row. Successful removal records `Pushed`, time, outcome and a `QuarantineAutoReleased` attention entry (Pool:1873–1884,1950–1961).

## December 23 on server2

The runner **did recheck** all three filesystem rows. Counts below join zero-based `/work/workspace-slots/ledger.json` rows to `/state/runner-logs/session-runner-20261223.log:615–21501`. All 68 results were `origin_unavailable`. Debug `ceb2b013`, transcript `4cbe0b27-c52a-4781-a54b-bc933cd7b833` #19, shows the holds before manual `Pushed` releases (#45, #48, #50).

| Row | Directory ID | Settled generation | Checks | Manual closure UTC |
|---|---|---:|---:|---|
| 155 | `dacfb50d19ea` | 496 | 28 | 07:54:33 |
| 156 | `0977c8f1eb7d` | 132 | 28 | 07:54:22 |
| 157 | `9675b2d67e35` | 38 | 12 | 07:53:27 |

At 07:44:52, **8/100** open directories coincided with **89,638,514,688 free bytes below the 96,801,251,737-byte floor** (log:21568, Pool:281–300,404). Debug `41b76192`, transcript `c5e9f9f7-bc9e-4e03-a625-56e65f210941` #38, #42, #47, #56, found 54 refs missing 49 objects, reproduced fetch exit 128 on an isolated copy and verified a successful refresh after repair. The live mirror went from 49 missing tips to zero. The cause of object loss and the exact failure behind each individual refusal remain unknown.

Debug `41b76192` separately released three nested custody rows after publication checks (#68, #70, #72, #74). At 10:43 UTC, `GET /api/session-runners/server2/status` reported `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0` (that build's Pool:1733–1775,1808–1809,1854–1878). The catalogue reported 2/100. Ledger rows 152 and 159 remained open for unpublished work. No eligible row had demonstrated live automatic closure since repair. That observation belongs with CARD-2541.

## Linux verification

On the master SHA above, two build-slot runs of `tests/Antiphon.SessionRunner.Tests` passed **63/63**, zero failures or skips. `C0824WorkspaceSlotRehomeTests` (36, lines 248–344,509–576) covered cold and settled refusal then release, failed refresh and hidden tracked edits. `C2541QuarantineAutoReleaseTests` (19, lines 40–198,203–281,404–422) covered the default switch, preserved unpublished and nested work, and a PID row left open without a check. `C0824WorkspaceSlotResetTests/C2403_*` (8, lines 1239–1420) covered incomplete scans and disabled release. These tests used isolated fixtures. This investigation changed no live state.
