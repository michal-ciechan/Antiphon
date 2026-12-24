# Why missed: release-cut resume fixture predates CARD-2301 chunk custody

rc qualification run 0c6601c5 (candidate rc-2026-12-23-66d8be764b17, pin 66d8be764b1712847543e94032723c8d3cf53ef2),
Impact group 119, Windows desktop: `ReleaseCutTests.C2082_Admitted_cut_binds_the_nightly_tests_process` failed at
`resumed.Tested` with `chunk-writer-admission: chunk-writer-custody-unproven`. Debug task f0bef6d2.

## Cause

The test is red on every platform and at any load since CARD-2301 landed. The same failure shows on Linux at the pin
(1/1 failed, 4 s). The 100% CPU, the landing build beside the Impact run and the host's native-run lock played no part.

The fixture breaks an incremental cut by throwing from the launcher before messaging writes a TRX. It then resumes the
same run and attempt in the same log root. CARD-2301's `ChunkAttempt.Begin` finds the unsealed messaging attempt that
the throw left. It may retire that attempt only when the writer used a private job (`privateJob`) and the writer
process is gone, absent or reused, or the host has rebooted since. The fixture failed both conditions:

1. Its `RecordingLauncher` was not an `OwnedLauncher`, so `privateJob` was false. Custody could never be proven.
2. Every tests hop ran as the same fake process (pid 4242, same start time), so the earlier writer still looked alive.

A second fixture gap was hidden behind the first. The fixture wrote TRX files with no `Times` and no `ResultSummary`.
CARD-2301's `ChunkEvidenceResolver` reads such a file as `trx-result-open`. The resume could therefore not reuse the
invariant chunk that was already journaled, and it ran that chunk a second time (`executed` was
[GuardTests, MessagingTests], expected [MessagingTests]).

The `partial-selection missing tui,...` line is expected. The fixture selects only the antiphon and messaging suites, so
every passing run of this test has that line as well. It is not a second cause.

## Product verdict

There is no product fault. In production `NightlyHost` always uses `CustodyLauncher(WatchedLauncher, OwnedLauncher)`, so
`privateJob` is true. Each cut runs its tests hop in a new process, so after an interruption the earlier writer is
absent and the attempt is retired. Refusing is correct when custody really cannot be proven: the writer is alive, it
had no private job, or it ran on another host. `C2301_Unproven_attempt_refuses_before_launch` pins that refusal.
Until this fix no test exercised the positive retirement path.

## Fix

- cf7446bf4b451e18d724be9101d5b8523c1045af replaces the type test in `ChunkAttempt` with
  `INightlyLauncher.UsesPrivateJob`. The default is false. `OwnedLauncher` answers true, and `CustodyLauncher` returns
  its owned launcher's answer. Production values are unchanged. `RecordingLauncher` gets a settable twin.
- 80adb0a9dd9baa5df2362d24af8a5bf748e8ea86 updates the fixture. It declares private-job custody, retires the
  interrupted process before the resume (new pid on the same host and boot), and closes each TRX as a test host does.

Controls on the fixed build: with `UsesPrivateJob` false, or with the same pid on resume, the test is red with
`chunk-writer-custody-unproven`. Without the closed TRX the invariant chunk is re-executed.

## Other tests with the same weakness

None found. These classes were run on Linux at the fix and are green: ReleaseCutTests 10/10, NightlyChunkRunnerTests
19/19, NightlyTestsParityTests 3/3 (1 skipped), RcStoppedRunSeedTests 31/31, RcRunEvidenceTests 12/12,
C2607ImpactReleaseTests 6/6 and ChangeAwareReleaseTests 4/4. RcManifestIntegrationTests is 5/6 red on the runner mirror.
The same 5 are red at the pin, with `prerequisite-failed:npm install`: the test reads the real checkout's
`client/node_modules`, which the mirror does not have. That is a different cause and not part of this fix.

## Introducing commit/card

introducing commit/card: ac6ba7020a39808284b815e5dcf725cdae9c0831 (CARD-2301). That commit added `ChunkAttempt` and
`ChunkEvidenceResolver`. The repair is fd2b140ee86eef87a07fb6d08d56091b2bc14ad6. Both reached master in merge
de0148c95cbedaa60bf29b194e7f3ec8cbe575d7 on 2026-12-22.

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- the reviewed repair f1e12cd37 had a Clean Final/Full review (evidence 3dd9a084-4e73-49cf-8626-e9e94c10f581) over a
  52-test selection. ReleaseCutTests is red at any load, so it cannot have been in that selection. S1 Review 70000c8d
  (round 1) ran the plan's CP-2 rows only.

## Outside the selection

why the failing test was outside that selection (lane/category/path): Impact lane, `[Category("Integration")]`,
tests/Antiphon.Tests/Scripts/ReleaseCutTests.cs. CARD-2301 did not change this class. It only reaches `ChunkAttempt`
through `ReleaseCut -> NightlyRun -> NightlyTests -> NightlyChunkRunner`. Under the land-quicker rule Code and Review
run only new or changed classes, so nothing before rc ran it.

## Cheapest pre-land check

the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782:

`scripts/lib/Antiphon.Nightly/{ChunkAttempt,ChunkEvidenceResolver,StoppedSeedFiles,RcIncrementalCut}.cs` -> `/*/*/ReleaseCutTests/C2082_Admitted_cut_binds_the_nightly_tests_process`

## Exemption

same cause as an already written note: none
