# CARD-2368 Linux admission evidence: rc/2026-12-23 attempt 13

- Pin (candidate SHA): `66d8be764b1712847543e94032723c8d3cf53ef2`
- Producer: Antiphon task 2adba30d (Custom), server2 runner mirror `/work/worktrees/ws-21-d11`, Debian GNU/Linux 12 (bookworm), 24 cores, dotnet 10.0.405
- Plans: `docs/rc-cut-plan/linux-admission/plan-antiphon-tests.md`, `plan-sessionrunner-tests.md`, `discovery.js` at the pin. Rows re-checked against `RcImpactCredit.Companion()` at the pin: they match (4 + 87 cases).
- Mode: `--strict-source`, `TUNIT_MAX_PARALLEL_TESTS=8`, every row through the host build slot (checkpoint tool), one build per pack.
- Stage: copy the `linux/` folder of this archive verbatim to `candidates\<candidate>\linux` on the desktop. `INDEX.md` and `SHA256SUMS` sit beside `linux/`, not inside it.

## Layout

```text
linux/holder.json                                   probe sha256 69e24871a00d1070b67ad408d755e13a8964e2cc785bc25b75aad59e43919a90
linux/Antiphon.Tests/discovery.json                 4 cases
linux/Antiphon.Tests/20261224-123614-d2b2/          strict pack, GREEN exit 0
linux/Antiphon.SessionRunner.Tests/discovery.json   87 cases (48 Reset, 36 Rehome, 2 Custody, 1 ProcessScan)
linux/Antiphon.SessionRunner.Tests/20261224-134419-77d7/   strict pack, GREEN exit 0
SHA256SUMS                                          sha256 of every file under linux/
```

## Antiphon.Tests pack 20261224-123614-d2b2 (12:36:23Z to 12:58:33Z, wall 22m10s)

Build `bin-c2368-at` (tests/Antiphon.Tests): ok, 1136.6 s (cold build on a loaded host).

| CP | Filter | Executed | Passed | Failed | Skipped | Row wall |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| CP-1 | `/*/*/C2368CheckpointSlotLayoutTests/C2368_CheckpointOutputReleasesAndReusesSlot` | 1 | 1 | 0 | 0 | 110.3 s |
| CP-2 | `/*/*/C2368CheckpointSlotLayoutTests/C2368_ReferenceFolderIsATrackedLinuxDefault` | 1 | 1 | 0 | 0 | 44.6 s |
| CP-3 | `/*/*/C2368CheckpointSlotLayoutTests/C2368_TrackedReferenceFolderReachesSdk` | 1 | 1 | 0 | 0 | 21.6 s |
| CP-4 | `/*/*/HealthEndpointTests/C495_VersionAdvertisesLandV2` | 1 | 1 | 0 | 0 | 118.6 s |

## Antiphon.SessionRunner.Tests pack 20261224-134419-77d7 (13:44:27Z to 13:45:53Z, wall 1m26s)

Build `bin-c2368-sr` (tests/Antiphon.SessionRunner.Tests): ok, 43.8 s.

| CP | Filter | Executed | Passed | Failed | Skipped | Row wall |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| CP-1 | `/*/*/(C0824WorkspaceSlotResetTests*)\|(C0824WorkspaceSlotRehomeTests*)/*` | 84 | 84 | 0 | 0 | 38.5 s |
| CP-2 | `/*/*/C0824WorkspaceSlotCustodyTests/C0824_UnpushedTipQuarantines` | 1 | 1 | 0 | 0 | 13.5 s |
| CP-3 | `/*/*/C0824WorkspaceSlotCustodyTests/C0824_UnpushedReflogOnlyCommitQuarantines` | 1 | 1 | 0 | 0 | 7.5 s |
| CP-4 | `/*/*/C0824WorkspaceSlotProcessScanTests/C0824_CwdHolderDefersThenQuarantines` | 1 | 1 | 0 | 0 | 12.5 s |

## Checks done

- `checkpoints validate --evidence <report.json> --expected-source-sha 66d8be764b1712847543e94032723c8d3cf53ef2 --verify-pack`: `CHECKPOINT SOURCE VALID ... rows=4 sourceMode=strict`, exit 0, for both packs, on the originals and again on the staged copies (byte-identical to the originals).
- The TRX cases, normalised as `RcImpactCredit.Case()` does, equal `discovery.json` for both projects (4 = 4, 87 = 87), every outcome Passed.
- Each project folder holds exactly one pack directory. The original Linux paths in `report.json` are kept.
- Secret scan of every staged file: no credentials, tokens or keys found.
- Load before packs: 4.74 / 14.9 before Antiphon.Tests. Before SessionRunner the 1-minute and 5-minute loads stayed above 15 for the whole 45-minute wait (23.09 / 21.17 at 13:44Z), so that pack started after the wait cap.
