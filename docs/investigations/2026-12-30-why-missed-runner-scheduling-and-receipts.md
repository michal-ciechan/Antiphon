# Why the runner timing and custody failures were missed

Task `afbc9b0c` found four failures on Linux at
`886848cee520617220d77cbe670f5cad3fd7d460`. Debug `9b0c029b` reproduced them
with temporary delays. Separate tests found two ways for a real saved receipt
to be missed during Linux recovery.

## Introducing commit/card

- CARD-1514 added the thread test in `f09330720303fce092d0803a69062bae1ce9c484`.
  Commit `65335feea5d635d9068119d5f73ee69581fb3254` required more than 15 ms
  of CPU in 60 ms of wall time.
- CARD-2786 added the brief gate hold in `360e9e0a5a45e865d9f997f6a339bd9a50ac183f`.
  CARD-2791 added the custody row in `483ca3ed13aa241fc35eb804af0d5bce3c4f9491`
  and the 100 ms saved-receipt test in `9f0156b12b1790c1e00189ef6c21393d183a8827`.
- CARD-1614 introduced dead-host recovery in `b87b705f272aec5ad397f44a2307e1e8177fe030`
  and limited it to explicit seals in `6f20dbbcd9d83a001ce7563654ccfea3491976b8`.
  The CARD-2791 timeout fix looked for the producer after cancellation. A broken
  pipe on an explicit seal could still go straight to recovery. The host could
  also publish between the last read and the observation of its exit.

## Approving reviews

The [earlier sampler investigation](2026-11-10-why-missed-sr%20profile16%20C1514%20sampler%20overhead.md)
records Windows runs of the two original CPU tests and mentions round two
Review `2cef094f`. It does not establish that review's scope or executed selection.
The [later native custody investigation](2026-11-26-why-missed-lost-host-release-live-descendant.md)
records Full Review `1e8ee5d5` of CARD-2067 running
`/*/*/(LinuxRunnerCustodyLifecycleTests*)|(Card1619LinuxCustodyStopIntentTests*)/*`.
That was a separate identity change. No approving Full or Interim selections for
the introducing commits could be verified from the retained reports.

## Outside the selection

All paths below are under `tests/Antiphon.SessionRunner.Tests/`. Selecting the
original tests alone could pass whenever their assumed schedule happened to hold.

- Unit, `C1514SamplerTickCpuTests.cs`. Sleeping 90 ms inside the spin window left
  0.053 ms of thread CPU and zero iterations. The test now sizes the spin with
  independent OS thread accounting, keeping the floor and conversion checks.
- Integration, `BusySessionGateTests.cs`. A 5.5 s delay **after admission** failed
  all six answers at line 73. This reproduced the two reported timeouts without
  consuming the two-second admission budget. The old 300 ms sleep also relied
  on a timely continuation. The test now observes pending dispatch and releases
  immediately. The 12 s guard covers only completion, about twice the 5.82 s
  longest delayed case in this small CARD-2786 sample.
- Integration, same class. A 350 ms pause after arming the timer but before
  collection prevented the probe from running in all five variants. The sealed
  dead-host case reported `released_unknown` without any producer file. The
  fixture now advances the runner clock by 40 s after publication. All 12 delayed
  cases passed with the changes, including zero kills in all five receipt cases.
  A full runner run at `954dd4f271cf846919ca85c9d3cfe6d0ded05ee4` then exposed a
  five-second test guard on the publication signal. All five cases timed out
  before the clock advance (5.99 to 7.36 s total). The probe now advances the
  clock itself. A single 15 s deadlock guard covers the dispatch, provisionally
  twice the longest observed case in that CARD-2791 sample.
- Unit, `RunnerCustodyReleaseTests.cs`, covered pipe failure without a receipt.
  The CARD-2791 test saved inside the probe before waiting for cancellation.
  Neither exercised publication followed by pipe failure or publication during
  the liveness check. Three new Integration cases failed on the original product
  at `92ff20095878f80bdec5fa9b68286fbb8a4ef3f3`. Recovery now checks the original
  producer bytes after observing liveness, before returning a live-host refusal
  or attempting a kill. Only the normal validation and acceptance path can
  promote the receipt.

## Cheapest pre-land check

- `src/Antiphon.SessionRunner/HostStatsSamplerService.cs` → `/*/*/C1514SamplerTickCpuTests/*`
- `src/Antiphon.SessionRunner/SessionRunnerRuntime*.cs` → `/*/*/BusySessionGateTests/*`
- `src/Antiphon.SessionRunner/RunnerCustodyLedger.cs` → `/*/*/BusySessionGateTests/*`

## Exemption

None. The previous investigations cover sampler wall charging and native host
teardown. This failure concerns fixture scheduling and the order of publication
and recovery.
