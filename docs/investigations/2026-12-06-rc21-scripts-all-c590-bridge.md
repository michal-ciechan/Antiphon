# Why the rc21 C590 bridge parity failure escaped

Windows qualification run `cd046dd0` at `d40e7ac19f98b238a42537e2fda3967c5cf26597` failed one of 752 tests in `antiphon-scripts-all`. `Every_captured_bridge_case_runs_the_same_in_the_command` diverged only on `manual-with-token`. The recorded PowerShell result had exit 0 and an empty diagnosis. The C# replay returned exit 2 with `RemoteTransportFailed` and recorded `failure-reason=drain` at `C1609Coordinator.cs`. The copied `retire-temp-runner/c590-result.json` still showed acceptance and exit 0.

## What the two hosts exercised

`manual-with-token` replays an exiting fake SSH child with no stdout, stderr or protocol exchanges. Its command runs through `C590BridgeWorld.ScriptedDuplex` in the test process. The PowerShell capture used separate fake executables. In the C# fixture, closing a pipe signalled a task and queued the continuation that completed `ReadAsync`. The fake child could publish exit before the coordinator could observe EOF. On this path, the coordinator emits `drain` after two seconds of post-exit polling without finishing both streams. This identifies the fixture timing dependency behind the reported refusal. The report contains no Windows thread scheduling trace. [Captured scenario](../../tests/Antiphon.Tests.Scripts/Scripts/C590BridgeCaptures.cs) · [Bridge fixture](../../tests/Antiphon.Tests/Scripts/C590BridgeWorld.cs) · [Coordinator](../../scripts/lib/Antiphon.Nightly/C1609Coordinator.cs)

The exact class on pinned Linux built and failed 1 of 1 in 9.0 seconds. Its command returned exit 1 with `verify-docker-stack: ManualRetirementAuthority` and made zero transport calls. The fixture had converted the fake token file's separators for the write but left a backslash in `ANTIPHON_OPERATOR_TOKEN_FILE`. Linux therefore checked a different path and never reached the coordinator. The replay now expands both paths using the native separator. [Capture replay](../../tests/Antiphon.Tests.Scripts/Scripts/C590BridgeCaptureTests.cs)

The Linux EOF witness at `537fb710cad728829f4c3b42730e474230d00821` holds the fake pipe lock across EOF to prevent its queued continuation from reacquiring that lock. It failed 1 of 1 because the read task was still incomplete. The fixture now completes pending reads directly when it writes data or closes a stream, so an empty stream exposes EOF before the child publishes exit. Both changes are in the replay fixture. No server or runner restart is required.

## Why missed and what to check next

The previous restart plan listed `antiphon-scripts-all` as `UNRUN`. This was the chunk's first Windows execution in that qualification sequence. The PowerShell capture recorded the expected result, and the parity assertion did not control when the fake EOF continuation ran. The pinned Linux replay was also blocked by its token path before it could exercise the Windows failure path.

When restarting a Windows qualification with `antiphon-scripts-all` still `UNRUN`, run the exact `C590BridgeCaptureTests` class from the qualification build before later chunks. In the next Windows rc cut, the EOF witness and the parity replay should both pass. For `manual-with-token`, parity requires exit 0, empty `DIAGNOSIS`, `transport-exit=0` with empty failure fields, and an accepted result with exit 0.
