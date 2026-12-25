# CARD-2368 Linux admission evidence: rc/2026-12-23 attempt 15

- Pin (candidate SHA): `6b8fcd0f48d5866b084e93deb6539fef304314ee`
- Producer: Antiphon task 5a641f6e (Custom), server2 runner mirror `/work/worktrees/ws-06-d16`, Debian GNU/Linux 12 (bookworm), 24 cores, dotnet 10.0.405
- Plans: `docs/rc-cut-plan/linux-admission/plan-antiphon-tests.md`, `plan-sessionrunner-tests.md`, `discovery.js` at the pin. Rows re-checked against `RcImpactCredit.Companion()` at the pin: they match (4 + 87 cases).
- Mode: `--strict-source`, `TUNIT_MAX_PARALLEL_TESTS=8`, every row through the host build slot (checkpoint tool), one build per pack.
- Stage: copy the `linux/` folder of this archive verbatim to `candidates\<candidate>\linux` on the desktop. `INDEX.md` and `SHA256SUMS` sit beside `linux/`, not inside it.

## Layout

```text
linux/holder.json                                   probe sha256 69e24871a00d1070b67ad408d755e13a8964e2cc785bc25b75aad59e43919a90
linux/Antiphon.Tests/discovery.json                 4 cases
linux/Antiphon.Tests/20261225-002327-f7dd/          strict pack, GREEN exit 0
linux/Antiphon.SessionRunner.Tests/discovery.json   87 cases (48 Reset, 36 Rehome, 2 Custody, 1 ProcessScan)
linux/Antiphon.SessionRunner.Tests/20261225-003026-6848/   strict pack, GREEN exit 0
SHA256SUMS                                          sha256 of every file under linux/
```

## Antiphon.Tests pack 20261225-002327-f7dd (00:23:32Z to 00:30:15Z, wall 6m43s)

Build `bin-c2368-at` (tests/Antiphon.Tests): ok, 276.0 s.

| CP | Filter | Executed | Passed | Failed | Skipped | Row wall |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| CP-1 | `/*/*/C2368CheckpointSlotLayoutTests/C2368_CheckpointOutputReleasesAndReusesSlot` | 1 | 1 | 0 | 0 | 47.7 s |
| CP-2 | `/*/*/C2368CheckpointSlotLayoutTests/C2368_ReferenceFolderIsATrackedLinuxDefault` | 1 | 1 | 0 | 0 | 17.7 s |
| CP-3 | `/*/*/C2368CheckpointSlotLayoutTests/C2368_TrackedReferenceFolderReachesSdk` | 1 | 1 | 0 | 0 | 29.8 s |
| CP-4 | `/*/*/HealthEndpointTests/C495_VersionAdvertisesLandV2` | 1 | 1 | 0 | 0 | 75.4 s |

## Antiphon.SessionRunner.Tests pack 20261225-003026-6848 (00:30:31Z to 00:31:39Z, wall 1m07s)

Build `bin-c2368-sr` (tests/Antiphon.SessionRunner.Tests): ok, 24.9 s.

| CP | Filter | Executed | Passed | Failed | Skipped | Row wall |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| CP-1 | `/*/*/(C0824WorkspaceSlotResetTests*)\|(C0824WorkspaceSlotRehomeTests*)/*` | 84 | 84 | 0 | 0 | 35.9 s |
| CP-2 | `/*/*/C0824WorkspaceSlotCustodyTests/C0824_UnpushedTipQuarantines` | 1 | 1 | 0 | 0 | 11.9 s |
| CP-3 | `/*/*/C0824WorkspaceSlotCustodyTests/C0824_UnpushedReflogOnlyCommitQuarantines` | 1 | 1 | 0 | 0 | 7.4 s |
| CP-4 | `/*/*/C0824WorkspaceSlotProcessScanTests/C0824_CwdHolderDefersThenQuarantines` | 1 | 1 | 0 | 0 | 10.1 s |

## Checks done

- `checkpoints validate --evidence <report.json> --expected-source-sha 6b8fcd0f48d5866b084e93deb6539fef304314ee --verify-pack`: `CHECKPOINT SOURCE VALID ... rows=4 sourceMode=strict`, exit 0, for both packs, on the originals and again on the staged copies (byte-identical to the originals, `diff -r`).
- The TRX cases, normalised as `RcImpactCredit.Case()` does, equal `discovery.json` for both projects (4 = 4, 87 = 87), every outcome Passed.
- Each project folder holds exactly one pack directory. The original Linux paths in `report.json` are kept.
- Secret scan of every staged file: no credentials, tokens or keys found (one case-insensitive `AKIA` hit was base64 image data in a TUnit HTML report; the only `Token=` strings are assembly `PublicKeyToken`s).
- Load (1-min / 5-min) before packs: 3.13 / 3.29 before Antiphon.Tests, 10.78 / 14.57 before SessionRunner.Tests. Both below 15; no wait needed.
