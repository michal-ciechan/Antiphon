# Why missed: the Windows restart inherited a reduced PATH

Run `74e1a80b` started with a five-directory PATH. A read of the live supervisor's
process environment showed dotnet, the per-user Microsoft PowerShell App Execution
Alias directory, Git, Node.js, and Docker. The launch child inherited the same
value. The packaged PowerShell and live test host each had the same PATH with
the alias directory also present at the front. The machine PATH includes the regular PowerShell
installation at `C:\Program Files\PowerShell\7\` and the Windows system directory.
Both entries were missing in the test host.

The group 5 TRX records 20 failures in `RunnerProcessProbeTests`. The installed
PowerShell resolver refused the alias. In the exception-path test it threw
`FileNotFoundException` while constructing the request, before the probe could
raise the expected `ApplicationException`. The scheduled group 125 test
`ScriptHarnessWindowsOwnershipTests.App_execution_alias_is_refused_before_launch`
also resolves PowerShell from the ambient PATH.

In group 3 the lingering-host fixture requested bare `cmd.exe`. The pty-host log
shows Win32 error 2 trying to start `cmd.exe` under the test scratch directory.
The client observed the pipe close during `LaunchAsync`, before attach, capture,
or cleanup. The fixture now uses the absolute Windows system shell path.

## Introducing commit/card

- Cut task `74e1a80b` supplied a reduced set of tool paths when the detached
  starter initially could not find dotnet. This was launch configuration.
- CARD-1020 commit `014a71aaedca50597b1b15220adbe456babc167e` introduced the
  fixture's reliance on ambient PATH to find `cmd.exe`.

## Approving reviews

The cut task's land-graph and checkout preflight preceded the detached launch.
The CARD-1020 plan included the disposal class in its native Windows CP-3.
The original approving Review's identity and exact execution are unavailable in
the retained records consulted for this repair.

## Outside the selection

The launch environment was outside source verification. The previous Windows
Impact run `c9402bd1` passed the disposal class (8/8) and runner probe class
(33/33). The previous launch records do not retain PATH. Those passes establish
that the earlier test host could resolve the required executables.

## Cheapest pre-land check

`tests/Antiphon.Tests/Agents/DirectSessionRunnerClientDisposalTests.cs` →
`/*/*/DirectSessionRunnerClientDisposalTests/*` using the supervisor's PATH.

At launch, verify the detached starter's PATH can resolve the regular
`pwsh.exe` and includes the Windows system directory before starting the
qualification workload.

## Exemption

None. The [manifest exit settle incident](2026-12-01-why-missed-owned-pty-host-exit-settle.md)
was a separate failure during cleanup.
