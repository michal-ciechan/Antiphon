# CARD-2301 F1. Restart credit after a green TRX and a timed-out process

## Why the planner missed it

The defect entered master with the restart planner on 2026-11-30 at
`c093103365e4dbacafc6c9d47a83ebf993e73802` (16:53 UTC), six days before
this investigation. Blame at the assigned master pin traces both the failure
lookup and the completed-to-pass rule to that commit. The stopped seed
exporter identifies failed test results in the TRX. The planner credited a
complete TRX when that list contained no failure for the chunk. It used the
timing sidecar for duration and the summary prefix for run identity, so a
timeout between TRX completion and process exit never reached the decision.
[Classifier](../../scripts/lib/Antiphon.Nightly/QualificationRestart.cs) ·
[Stopped seed reader](../../scripts/lib/Antiphon.Nightly/StoppedSeedFiles.cs)

The compiled runner already wrote this outcome when the planner was introduced.
Its terminal timing record uses the suite and chunk key and can keep
`completedAt` empty on timeout. The writer emits `lastPhase=timeout` with
`why=completed-but-hung` when tests finish before the process is killed. The
closed run summary records that same chunk as `FAIL`. The executed phase
manifest can carry a cumulative `testsPassed=false` from an earlier chunk.
Per-chunk summary results and timing supply the terminal verdict for this fix.
[Timing writer](../../scripts/lib/Antiphon.Nightly/QualificationTiming.cs) ·
[Chunk runner](../../scripts/lib/Antiphon.Nightly/NightlyChunkRunner.cs)

## Reproduction and verification

The new witness lets a recording test host write a complete TRX and makes its
owner report a timeout after completion. It runs the production chunk runner,
timing writer, planned and executed manifest writers, and closed-summary writer.
The compiled planner at master `acc6d847bc9fb795b4782db5bb3e72252ea043e4`
credited the chunk and the Impact selector scheduled zero executions.

```text
COUNTS failed=0 unrun=0 impacted-passed=0 skipped-passed=1 carried=0
ESTIMATE run=0 chunks 0.00:00:00 (0 from the stopped run's TRX, 0 at its mean 2 s)
Impact selected 0 executions for antiphon/g-target
```

The planner now checks terminal evidence before pass or carry credit. A timing
file with conflicting chunk identity withholds credit and adds a reason to the
operator's summary. A later successful rerun gets pass credit when its rooted
TRX completes, the current timing record has no terminal failure, and the
last attributable row for the same key in the closed summary is `pass`.
[Witnesses](../../tests/Antiphon.Tests.Scripts/Scripts/QualificationRestartTests.cs)

The fixed restart class passed all 15 cases. Compiled master and fixed planner
outputs matched across both parked legacy fixtures, the checked-in stopped-seed
fixture, a normal complete run, and a failed chunk followed by an unrelated
passing chunk. Selection and carry matched byte for byte as written. For the
seed, summary and stdout comparison, the seed's export timestamp and the two
hashes derived from it were aligned. In the cumulative-manifest case the later
chunk's manifest row had `testsPassed=false` and `exitCode=0`, its closed summary
row was `pass`, and both planners produced `failed=1` and `skipped-passed=1`.

## Historical exposure

The November 9 Windows run `dce78ee0a35a4b08be30d8e0e8ef0295` recorded
`session-runner/all-group-4` with 119 passed, zero not executed and a completed
TRX, followed by the 1,801-second launch watchdog and a `FAIL` row. The
November 27 Full run `419ed669` recorded another completed-but-hung failure
in `antiphon/profile-2353`. Both runs predate the planner. A later Impact
restart could have dropped such a failure if the source had a green TRX for
the affected chunk and the impact range missed its class. The checked-in
history does not establish a post-introduction skip of a real affected chunk.
[Group-4 failure](2026-11-10-why-missed-session-runner-group4-post-completion-hang.md#failure) ·
[Run 419ed669](2026-11-30-continuous-master-rc-impact-flow.md#b-run-419ed669-as-the-baseline)

On the desktop, the following read-only PowerShell scan reports run-root
sidecars with a completed green TRX and timeout, with closure and chunk verdict
where present. Add any custom log roots to `$runLogRoots`. A historical dropped
failure requires a matching saved `restart-selection.json` whose
`sourceRunId` names the run and whose `restart.skip` includes the reported
suite and chunk.

```powershell
$runLogRoots = @('C:\Antiphon\nightly\logs')
$runLogRoots += Get-ChildItem -LiteralPath 'C:\Antiphon\releases\candidates' -Directory |
    ForEach-Object { Join-Path $_.FullName 'logs' }

foreach ($root in $runLogRoots) {
    if (-not (Test-Path -LiteralPath $root -PathType Container)) { continue }
    Get-ChildItem -LiteralPath $root -Recurse -File -Filter '*.timing.json' |
        ForEach-Object {
            $sidecar = $_
            $stem = $sidecar.Name -replace '\.timing\.json$', ''
            $trx = Join-Path $sidecar.DirectoryName ($stem + '.trx')
            if (-not (Test-Path -LiteralPath $trx -PathType Leaf)) { return }
            try {
                $timing = Get-Content -LiteralPath $sidecar.FullName -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
                if ($timing.lastPhase -ne 'timeout' -and $timing.why -notin @('timeout', 'completed-but-hung')) { return }
                [xml]$report = Get-Content -LiteralPath $trx -Raw -ErrorAction Stop
                $result = $report.SelectSingleNode("//*[local-name()='ResultSummary']")
                if (-not $result) { return }
                $counts = $result.SelectSingleNode("*[local-name()='Counters']")
                $times = $report.SelectSingleNode("//*[local-name()='Times']")
                if ($result.outcome -notin @('Completed', 'Passed') -or
                    [int]$counts.executed -le 0 -or [int]$counts.total -ne [int]$counts.executed -or
                    [int]$counts.failed -ne 0 -or [int]$counts.notExecuted -ne 0 -or -not $times.finish) { return }
                $closed = $null
                $summaryPath = Join-Path $sidecar.DirectoryName 'summary.json'
                if (Test-Path -LiteralPath $summaryPath -PathType Leaf) {
                    try {
                        $closed = Get-Content -LiteralPath $summaryPath -Raw -ErrorAction Stop | ConvertFrom-Json -ErrorAction Stop
                    } catch {
                        Write-Warning ("Unclosed or unreadable summary " + $summaryPath)
                    }
                }
                $chunkRow = $closed.suites | Where-Object {
                    "$($_.id)-$($_.chunk)" -eq $stem
                } | Select-Object -Last 1
                [pscustomobject]@{
                    RunDirectory = $sidecar.DirectoryName
                    RunId = $closed.runId
                    ChunkKey = $stem
                    TrxFinished = $times.finish
                    LastPhaseUtc = $timing.lastPhaseUtc
                    TimingPhase = $timing.lastPhase
                    TimingReason = $timing.why
                    SummaryClosedAt = $closed.completedAt
                    SummaryResult = $chunkRow.result
                }
            } catch {
                Write-Warning ("Unreadable evidence for " + $sidecar.FullName + " (" + $_.Exception.GetType().Name + ")")
            }
        }
}
```

Keep the completed-hang case in the restart planner's production-writer
witnesses. Future changes to timing, summary or pass-credit rules should verify
the eventual Impact execution count from the same written artifacts.
