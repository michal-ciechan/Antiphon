# Why the wrong-alias replay timed out on Windows

## Introducing commit and card

CARD-2076 added the replay witness in
`ba9cd458b34f5fa7068cfadbfa119f39da294cc7`. Commit
`35e6a14c3a2897fc9909b608288c18d5ffce4509` set the method's TUnit limit to
13 seconds using five Linux calibration samples. Their provisional upper
sample was 6.458 seconds.

Windows restart run `c8c85af1` at `3ecb45aa0c8458dfab95e1ff30b726fdc6348967`
reported a 13.59-second result for
`IncrementalSelectionSoundnessTests.ArchivedWrongAliasWinnerUsesTheReplayScorerAndLeavesAnOpenRepair`
in `antiphon/ordinary-all-group-128`. The supplied timeout diagnostic gives a
13-second deadline and task status `RanToCompletion`. The original TRX stays on
the desktop. The prior restart pin was
`a62c131c663e7b15d6bbdcc757e367a4a557247e` (run `29c42b61`). The prior
individual execution or carry receipt was unavailable here. Both `git log`
and `git diff` between the pins were empty for the witness, its fixture,
the graph producer and the replay and miss-scoring paths. The evidence points
to a timing flake. Windows process and filesystem costs were unmeasured.

## Review evidence

- Review `9c3d5d74` recorded Full scope and returned the change to Code
  after CP-4 timed out on the predecessor combined replay fixture.
- Review `6c753207` recorded Interim scope and 55 passing CP-2 and CP-4
  timing executions. It returned the change to Code for a land-pin failure.
- Review `b77a4f86` recorded Interim scope, 5/5 in CP-4, and passing rows
  for the touched and named affected classes. It returned two deadlines
  to Code. The handoff placed the archived alias method in the named affected
  classes. The individual receipt for that broader row was unavailable here.
- Code `f76050cb` reported 5/5 in CP-4 after moving fixture commits in
  process. Merge `6b588fd1` recorded a passing 5/5 CP-4 row and operator
  authorization to publish. The card's retained tasks do not show a subsequent
  Final/Full approval on that published topic tip.

[CARD-2076 checkpoints](../superpowers/plans/2026-11-26-card-2076-proven-subtraction-plan.md) · [Code handoff](../superpowers/reviews/2026-11-26-card-2076-code-handoff.md)

## Outside the selection

This is an ordinary Unit test in
`tests/Antiphon.Tests/Scripts/IncrementalSelectionSoundnessTests.cs`. The
portable CP-4 filter
`/*/*/IncrementalSelectionSoundnessTests/ProvenSubtractionReplay*`
selects five sibling methods. The archived wrong-alias method starts with
`ArchivedWrongAliasWinner`, so that checkpoint omits it. The broader Review
handoff included the method, and the separate 17-method Linux calibration
confirmed the replay assertions and supplied its provisional budget. The
available pre-land records have no loaded Windows timing for the method.

## Cheapest pre-land check

A candidate CARD-1782 mapping is
`scripts/lib/Antiphon.Nightly/RcSelectionReplay.cs`,
`scripts/lib/Antiphon.Nightly/RcSelectionMiss.cs`, and
`tests/Antiphon.Tests/Scripts/ProvenReplayWorld.cs` →
`/*/*/IncrementalSelectionSoundnessTests/*`. The narrow method selection is
`/*/Antiphon.Tests.Scripts/IncrementalSelectionSoundnessTests/ArchivedWrongAliasWinnerUsesTheReplayScorerAndLeavesAnOpenRepair`.
An exact native run during an already scheduled Windows qualification can
check the budget with representative host contention.

## Measurement and repair

The exact method passed 11 of 11 Linux runs. TRX durations in execution
order, in seconds, were 6.858, 5.693, 9.458, 9.425, 5.655, 5.047, 12.823,
7.777, 8.404, 8.244 and 9.970. The median was 8.244 seconds and the
provisional nearest-rank p95 was the 12.823-second maximum. The pre-fix
runs reused a prewarmed binary with matching PDB document hashes for the
test and its fixture, and all tracked documents in the scorer assembly.
The binary differed from the checkout in 22 test documents outside this
selection. The post-fix check used the task's fresh build.

In the 12.823-second sample, setup took 11.230 seconds, including 4.630
seconds to produce six pinned graphs, 3.883 seconds to emit reference
assemblies, 0.508 seconds to pin compiler inputs, 0.434 seconds for in-process
Git commits and 0.328 seconds for two external `dotnet` case probes.
The remaining 1.656 seconds in the phase recorder included input copies,
two production scorer calls, assertions and cleanup. Graph generation and
scoring together issued 104 Git commands in each of the ten traced runs.
The fixture uses a scratch repository and performs no database or container
setup.

The repair reuses the pinned commit and both graph variants on unchanged alias
attempts. It still scores five distinct attempts and checks the archived
carry of a failed chunk, the repaired execution of that chunk, and the two
immutable miss records with open repair dispositions. A distinct commit
introduces the failure and another reverts it. The repaired verdict must
specifically report `insufficient:no-proof-carry-opportunity`.

Endpoint reuse alone hit the existing deadline on Linux in 13.179 seconds
at one-minute load 31.53–36.08 on 24 visible CPUs. The token was canceled
as the second graph finished. Fixture setup took 13.126 seconds before either
scorer call. Pinning the compiler inputs took 3.314 seconds, emitting the
first reference took 3.836 seconds, and the second in-process commit took
1.959 seconds. The failed run preserves a lower bound on the time that
full execution would have taken.

The 26-second limit rounds up twice the provisional Linux p95 of
12.823 seconds from the full pre-fix executions. The Windows 13.59-second
failure and the Linux cancellation after endpoint reuse establish that
13 seconds can expire before the work finishes. One additional incremental
build was needed after that red run to verify the calibrated deadline.
The next Windows rc run can measure the new fixture in its normal chunk.

The exact test passed on Linux in 10.413 seconds at
`46ab48ae30f4d594bd464318b377bb8feb5ef9`. At one-minute load 37.74–31.41,
setup took 6.188 seconds, including 1.543 seconds to produce three graphs.
Git starts fell from 104 in each traced baseline run to 69. The passed
test executed both production scorer calls and the open-repair assertions.
The final test and scorer assemblies matched their tracked PDB sources.

Short process-heavy deadlines remain sensitive to host contention. The
nearest sibling limits are 9 seconds for
`ProvenSubtractionReplayRejectsInvalidArtifactsAndCohorts` and 18 seconds
for `ProvenSubtractionReplayResolvesGateAndFailureDebt`. There are no other
10–15 second deadlines in this class.

## Exemption

None. Group 81 had a similar timing symptom involving phone-home dispatch.
This incident concerns graph generation and scorer process costs.
