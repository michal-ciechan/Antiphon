# CARD-2301 · Restart planner can carry a failed chunk as passed when a stale pass sits in the log root

Confirmed on `origin/master` at `b09cefd43ffaed55325d73d0939612022d99884c`. The stopped-run seed exporter trusts the top-level TRX for a suite and chunk, so a later failure in an attempt-specific directory can disappear from the next Impact selection. The current seed exporter, restart planner, and Impact selector are unchanged from the master commit `dc173a27f9022d51ac95846c06a72d5132aa2a0d` used for the recorded reproduction.

## Recorded reproduction

The retained evidence from Investigate `ab0b8395` is under `/tmp/antiphon-card-2301-ab0b8395/.antiphon-c2301-evidence-v2/`. In `mixed/`, `owner.json` and `groups-planned-antiphon.json` bind run `mixed`, candidate `rc-fixture`, SHA `cd46a99ef55361b3300c7d8ad4fd62f0342e483f`, and plan attempt `2`. The only planned chunk is `antiphon/g-one`, with test ID `g-one` for `Fixture.ReaderTests.Read`. The recorded plan used a complete empty impact selection and no `--carry` input.

| TRX path relative to the stopped run | Result for `g-one` | Finish on 2026-12-06 UTC |
|---|---|---|
| `antiphon-g-one.trx` | Passed | `00:42:39.472Z` |
| `.watch-qual-verdicts/9b71223166e443f29ab85bfd8e54b7b0/antiphon-g-one.trx` | Failed | `00:47:39.472Z` |

The saved `mixed-plan/restart-summary.txt` printed:

```text
COUNTS failed=0 unrun=0 impacted-passed=0 skipped-passed=1 carried=0
ESTIMATE run=0 chunks 0.00:00:00 (0 from the stopped run's TRX, 0 at its mean 60 s)
```

Its seed has zero `failedTests`, its `restart.run` is empty, and both `restart.skip` and the output `restart-carry.json` contain `antiphon/g-one` with `passedSha` equal to the stopped run pin. The saved `root-failure-plan/restart-summary.txt` control selected one failed chunk when the current failure occupied the root pathname. The saved `pass-then-crash-plan/restart-summary.txt` credited the old pass when a later launch had timing evidence and produced no TRX. The original fixture and runnable recipe are in Investigate `ab0b8395` at commit `80dcd9e6a1247d0f1120d0973a00e4abf4bb21d1`.

## Mechanism on master

1. The planner exports or reads a stopped seed and checks its `sourceSha` against `--old-sha`. The exporter checks the plan's run and source digest, then opens the fixed `<suite>-<chunk>.trx` in the run root. Its orphan scan also admits root files only. The completion gate checks summary, finish, result outcomes and planned count. It neither binds the TRX to the plan attempt or candidate SHA nor compares it with a later attempt's TRX. The root pass meets the completion gate and supplies no failure row. [QualificationRestart.cs:92](../../scripts/lib/Antiphon.Nightly/QualificationRestart.cs#L92) · [StoppedSeedFiles.cs:371](../../scripts/lib/Antiphon.Nightly/StoppedSeedFiles.cs#L371) · [StoppedSeedFiles.cs:406](../../scripts/lib/Antiphon.Nightly/StoppedSeedFiles.cs#L406) · [StoppedSeedFiles.cs:519](../../scripts/lib/Antiphon.Nightly/StoppedSeedFiles.cs#L519) · [StoppedSeedFiles.cs:555](../../scripts/lib/Antiphon.Nightly/StoppedSeedFiles.cs#L555)
2. With no failure row and `completed=true`, the planner marks the unimpacted chunk as passed at `oldSha` and writes it to skip and carry. Impact then skips it by suite and class. The incomplete branch has a separate carry fallback that can also use a matching prior carry for a chunk that started. [QualificationRestart.cs:131](../../scripts/lib/Antiphon.Nightly/QualificationRestart.cs#L131) · [QualificationRestart.cs:177](../../scripts/lib/Antiphon.Nightly/QualificationRestart.cs#L177) · [RcImpactSelection.cs:237](../../scripts/lib/Antiphon.Nightly/RcImpactSelection.cs#L237)
3. The create-only `ProjectTrx` in the card came from CARD-2289 topic commit `d708f1bc333ba01a469b59174d2b5cef9b616ebe`, outside master. It retained the first root copy and left a later result in its private path (`NightlyChunkRunner.cs:964` on reviewed tip `dc4fcefdc792251af59d74f9120ecf82ac52e7f9`). Topic commit `b322952ddc6e676be8fc83478cfd6c17f7a40be2` removed that projection. Master supplies the root pathname directly to the test host. The planner's acceptance of mixed or stale evidence persists. [NightlyChunkRunner.cs:474](../../scripts/lib/Antiphon.Nightly/NightlyChunkRunner.cs#L474) · [NightlyChunkRunner.cs:568](../../scripts/lib/Antiphon.Nightly/NightlyChunkRunner.cs#L568)

Normal Full and Impact runs dispatch each scheduled chunk once and use a directory named for the run. The lower-level `nightly-tests --log-root` accepts an existing evidence directory. An admitted Incremental re-entry also reuses its directory and can launch again after an interruption between TRX creation and the journal append. Native test-host behavior when the target already exists, actual same-root reuse in production, and live races remain unverified. [NightlyDispatch.cs:214](../../scripts/lib/Antiphon.Nightly/NightlyDispatch.cs#L214) · [NightlyDispatch.cs:315](../../scripts/lib/Antiphon.Nightly/NightlyDispatch.cs#L315) · [NightlyRun.cs:515](../../scripts/lib/Antiphon.Nightly/NightlyRun.cs#L515) · [NightlyTests.cs:312](../../scripts/lib/Antiphon.Nightly/NightlyTests.cs#L312) · [RcIncrementalCut.cs:303](../../scripts/lib/Antiphon.Nightly/RcIncrementalCut.cs#L303)

Review `65154fda` and Investigate `ab0b8395` recorded related observations. Closed-history export fell back to the root TRX when the summary had no explicit path and missed the nested failure. The legacy watcher scans immediate children and deduplicates by path. The supervisor heartbeat counted two physical TRXs for the mixed fixture's one chunk. [PriorFailureHistory.cs:477](../../scripts/lib/Antiphon.Nightly/PriorFailureHistory.cs#L477) · [WatchQual.cs:205](../../scripts/lib/Antiphon.Nightly/WatchQual.cs#L205) · [QualificationSupervisor.cs:686](../../scripts/lib/Antiphon.Nightly/QualificationSupervisor.cs#L686) · [QualificationSupervisor.cs:772](../../scripts/lib/Antiphon.Nightly/QualificationSupervisor.cs#L772)

## rc23 attribution

The brief identifies rc23 `eec4ac16` as an Impact restart seeded from rc21 `cd046dd0` and quotes `failed=4 impacted-passed=777 skipped-passed=537 carried=454`. The rc21 run and pin `d40e7ac19f98b238a42537e2fda3967c5cf26597` are independently recorded. The documented planner orders failed and unrun chunks first, adds impacted passes, and skips unimpacted passes. The Windows plan directory `C:\Antiphon\releases\restart-plan-eec4ac16-rc23-pinned` was unavailable on server2, so the actual planner invocation, inputs and quoted counts remain unverified here. [rc21 run evidence](2026-12-05-rc21-group137-pump-exception-type.md#L3) · [Restart contract](../testing-and-build.md#restart-planner-continuous-rc-run)

If the input contained a shadowed failed chunk, `failed` could be understated and `skipped-passed` or `impacted-passed` overstated, depending on impact. A newly credited stale root pass is labeled with `oldSha` and contributes zero to that invocation's `carried` count. It can inflate a later `carried` count when reused from a prior carry file. The quoted totals cannot identify a shadowed attempt. Resolving rc23 attribution requires the saved selection, seed and carry plus rc21's matching run and attempt records and TRXs. [QualificationRestart.cs:131](../../scripts/lib/Antiphon.Nightly/QualificationRestart.cs#L131) · [QualificationRestart.cs:215](../../scripts/lib/Antiphon.Nightly/QualificationRestart.cs#L215)

## Not done, noted

Plan candidate (M) for `Antiphon.Tests.Scripts.QualificationRestartTests`: award pass credit only from the latest proven result for the candidate SHA and exact test identity, keep bound failures failed and rerun ambiguities without falling back to an older or foreign TRX, and use the mixed fixture as one red witness requiring a runnable chunk and empty skip and carry for that identity. [QualificationRestartTests.cs:24](../../tests/Antiphon.Tests.Scripts/Scripts/QualificationRestartTests.cs#L24)
