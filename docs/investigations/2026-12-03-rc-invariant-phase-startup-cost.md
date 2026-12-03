# RC invariant phase startup cost

The first invariant chunk finished 13m 31s after the run started. The solution build took about 8m 15s (61%). The 265-test host took 2m 43s (20%). The run spent 10m 47s reaching that host.

## Windows timing evidence

Operator transcript for Windows run `a10509e6`, candidate `rc-2026-12-07.12`, pin `0e239f211bb6e0cd616dd42119f7d1f680ab3597`. The operator inspected `C:\Antiphon\releases\candidates\rc-2026-12-07.12-0e239f211bb6\logs\2026-12-03-0730-a10509e6`. The runner mirror has no access to that directory.

| UTC | Recorded event |
|---|---|
| 07:30:50–51 | Supervisor and run start |
| 07:31:16 | npm ci finished |
| 07:31:42 | npm build finished |
| 07:32:27 | Client lint finished |
| 07:40:42 | `dotnet-build.log` finished, about 3,000 warnings and zero errors |
| 07:41:11–07:41:38 | Observed discovery sequence before the first test host |
| 07:41:38–07:44:21 | First chunk TRX `Times` start and finish, 265 tests and 283s summed duration |
| 07:44:22 | `antiphon/invariant-all-group-1` finished |

Run `42b64602` on rc.11 was aborted 13m 30s after start (06:41:56 to 06:55:26 UTC). The abort provides elapsed time only.

The code runs the client prerequisites and `dotnet build Antiphon.sln -c Debug --nologo` before handing off to Full, Impact or Incremental dispatch. [NightlyTests.cs:350](../../scripts/lib/Antiphon.Nightly/NightlyTests.cs#L350), [NightlyTests.cs:418](../../scripts/lib/Antiphon.Nightly/NightlyTests.cs#L418), [NightlyTests.cs:519](../../scripts/lib/Antiphon.Nightly/NightlyTests.cs#L519)
