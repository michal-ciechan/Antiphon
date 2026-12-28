# Seven old cards (2026-12-28)

Base `3f3ee53ecc448728b14e89f9854d489837f68a6e`, Linux (server2). No product change. All probes were local, uncommitted and restored.

| Card | Verdict | Smallest repair |
|---|---|---|
| CARD-0114 | true, but smaller than written; no live profile uses it | retire the last writer, about -90 client lines and 5-10 server lines |
| CARD-0602 | true; close | none |
| CARD-0739 | one class settled, two classes true | 1 line for ChannelBridge; split one class for CheckNoteDeliveryHandoff |
| CARD-0873 | true for a killed test run; the normal exit is settled | 1-5 lines at the end of a build-slot lease |
| CARD-1030 | settled; close | none |
| CARD-1080 | settled; close | none, the test exists |
| CARD-1334 | settled in code; needs one Windows run, then close | none |

## CARD-0114: true, but smaller than written

The importer part is done: `3209549318` (2026-12-01) writes global API keys. The census of 2026-12-26 still calls it missing. One writer of the old store is left, the "Antiphon-managed secrets" option in the profile window: `client/src/features/settings/AgentTuiProfileModal.tsx:260` and `:281-330`. Because of it these stay in the tree:

- the converter that runs at every server start (`server/Program.cs:304-306`)
- `AgentTuiSecretMigrator.cs`, `AgentTuiSecretIdempotencyCache.cs`, the protector and the store
- two secret routes and the table

Live check, names and modes only: 4 profiles, all `WrapperManaged`, 0 stored secrets.

- **Cost today:** nothing for users. Developers maintain a second secret store and screen that nobody uses, and a profile saved in that mode is silently converted at the next start.
- **Smallest repair:** remove the option and its editor (about -90 lines), stop offering `ManagedEnvironment` at `AgentTuiRunnerCatalog.cs:68,100`, and refuse it for new revisions beside `AgentTuiProfileService.cs:2045`. Keep the enum value, as the operator decided on 2026-08-21. Deleting the rest (about 1,100 server lines and a migration that drops the table) is a second step.
- **Tests:** the profile window's client tests, `AgentTuiProfileServiceTests`, `AgentTuiProfilePolicyTests`, `AgentTuiApiTests`. No Windows class.
- **Evidence:** code reading and the live check. No test was run.

## CARD-0602: true, close it

The fixture is still a stub. Run today on the built program:

- `serve --cut body-before-enter --anything` prints `serve` and exits 0 after 0.1 s.
- `observe --identity <file containing {}>` exits 0. It only checks that the file exists (`tests/Antiphon.DockerStack.Fixture/Program.cs:17-32,66-70`).

`case_receipt` in `scripts/c590-remote.sh` (about `:11049-11066`) always ends in `FixtureServeExited` or `ReceiptFlowNotArmed`, so CP-40 to CP-54 cannot pass by design. The plan's commands also name a script whose job has moved to a C# command (`cd1e94ccbe`, `f6d8605bc8`).

- **Cost today:** nothing. No ordinary run uses these cases, and anyone who starts one gets a red result.
- **Why close:** a real fixture needs hundreds of lines and a Docker lane, and it has had no real commit since CARD-0590 in September. CP-19 to CP-36 are ordinary test classes.
- **Optional later:** delete the 15 cases, the fixture project and `docker-compose.delivery-fixture.yml`. The barrier, database and observation tests use classes of that project, so they would go too.
- **Not run:** the Docker cases themselves.

## CARD-0739: one class settled, two true

| Class | Tests | Now | With the probe |
|---|---|---:|---:|
| `VerificationRoundDeliveryTests` | 74/74 | 94 s | settled by `befaebe51d` (CARD-2819) |
| `ChannelBridgeTests` | 44/44 in each run | 139 s | 68 s and 71 s |
| `CheckNoteDeliveryHandoffTests` | 30/30 in each run | 271 s | 112 s |

**ChannelBridge.** The probe was one line: `ChannelBridgeTests.cs:1127` registers `QueueTestClock.Advancing(5)` instead of `TimeProvider.System`. The sum of the test times fell from 115 s to 42-46 s. About 23 tests went from about 4 s to about 1 s, because they wait out the 3 s transcript confirmation.

**CheckNoteDeliveryHandoff.** A test clock is not the main lever here.

- Three methods (four cases) start a whole second test host and take about 167 of 249 s. In one run the child used a full core for about 20 s before its first scan. About 6 s of that is the host start. I did not identify the rest; building the database model is likely.
- Removing `[NotInParallel("MessageQueue")]` alone gains nothing, because `ProcessSpawnLimit` is also 1. The 271 s was measured that way. The unchanged class took 353 s earlier, when the host was busier.
- The 112 s used `GitProcessSpawnLimit`. Its own rules forbid that lane for tests that start a dotnet child, and `ProcessSpawnLimitTests.cs:70` lists this class for the strict lane. So the probe shows that the tests can run side by side, but it is not the repair.

- **Cost today:** about 7 minutes of serial test time each time both classes run.
- **Smallest repair:** the one ChannelBridge line. Then move the three child-starting methods to their own class on the strict lane and take both serial attributes off the other 26 cases. That is about 20 changed lines plus the moved code, the roster line and the slow-test list. Expected time about 170 s, by calculation, not measured. First check that the 26 cases really start no process.
- **Tests:** the two classes and `ProcessSpawnLimitTests`. **Windows classes:** `ChannelBridgeTests`, `CheckNoteDeliveryHandoffTests` and the new class.
- **Not proven:** that the 26 cases can run beside the other classes with the `MessageQueue` key. Each has its own schema, but only this class was run.

## CARD-0873: true when the test run is killed

Settled for a normal exit and a failing test: `014a71aaed` (CARD-1020) and `88c1a9f481` make `DirectSessionRunnerClient` end every host under its own folder when it is disposed. A normal run of `CodexProviderEndpointProjectionTests` passed 1/1 and left nothing behind.

Reproduced for a killed run: I killed my own test host in the middle of that test. Its detached `Antiphon.PtyHost` and the `fakecodex` child were still alive more than 100 s later, past the 72 s linger, which only starts when the child ends. I then ended both and removed their folder.

Two older leaks are live on server2, each with a `fakecodex` child. I did not touch them:

| Host / child | Started | Folder | Task |
|---|---|---|---|
| 2727 / 2778 | 02:24 | `/tmp/aslot-1c8decd6` | 97807808 (Succeeded) |
| 27001 / 27204 | 09:57 | `/tmp/aslot-672892f1` | 5c9da6de (Succeeded) |

`Antiphon.Tests` has no sweep for this. `PtyHostLeakSweep` is only in `Antiphon.SessionRunner.Tests` and only works on Windows.

- **Cost today:** every killed run leaves two processes for hours until somebody ends them by hand. On Windows they can also hold files.
- **Smallest repair (Linux):** `scripts/lib/LeaseTempDirectory.cs` already has `KillUsers`, which ends every process started with the lease's temp folder, but only calls it when the lease owner is terminated. Calling it in `LeaseTempHandle.Dispose` (`:282-288`) too is 1-5 lines. Both leaked hosts carry such a folder.
- **Check first:** this would also end a compiler or MSBuild server started inside the lease. If that slows later builds, limit it to `Antiphon.PtyHost` and its children.
- **Limits:** not every lease has its own temp folder (mine had plain `/tmp`), and Windows leases never do. Windows would need a sweep at the start of `Antiphon.Tests`, about 30-60 lines.
- **Tests:** one case in `C1981LeaseTempDriverTests`: a detached child is gone after an ordinary dispose. **Windows classes, only for the sweep:** `SessionMessageQueueGrokPtyIntegrationTests`, `GrokDelegateEndToEndTests`, `CodexProviderEndpointProjectionTests`.

## CARD-1030: settled, close it

CARD-1050 made these tests Linux-only (`225af44388`, `67e91ed212`, both 2026-10-05). All 12 named tests in `tests/Antiphon.ServerStack.Tests/Scripts/RemoteScriptContractTests.cs` call `C1008HostFixture.RequireNativeLinux()` first, and `C1008PlatformContractTests.cs:64,97` guards that. The closing note of CARD-1050 records a Windows review in which each of its 16 tests was skipped by name with that reason.

- **Cost today:** nothing, except that CARD-1010 still counts as blocked by it.
- **Not run:** Windows. Optional check: `/*/*/RemoteScriptContractTests/C1008_Recycle*`, all skipped.

## CARD-1080: settled, close it

The test the card asks for exists. `SeatDesktopJoinTests.cs:185-273` checks all seven task statuses: the four open ones own a seat, the three finished ones do not. `GhostSeatReleaseTests` and `TerminalRunnerSeatReleaseTests` cover the release after the grace. Run today: `SeatDesktopJoinTests` and `SeatOccupancyProjectionTests`, 21/21 passed. The release tests were read, not run.

Live check: on server2 all 6 occupied seats had an open task. On the desktop 3 of 10 had one, and the other 7 belong to always-on agents. No finished task held a seat.

- **Cost today:** nothing. CARD-1719, CARD-2767 and CARD-2808 did the work.
- **One part no longer applies:** the card wants a Blocked task to lose its seat. The operator's rule is now that a waiting session keeps it while parking is off.

## CARD-1334: settled in code, needs one Windows run

`daf376b0184e3104e8f4a27d277f39524d46089c` (2026-10-26) starts the missing worker: `GrokDelegateEndToEndTests.PumpTranscriptAsync` (about `:1085-1104`) runs `SessionRuntimeActionHostedService` and stops it at the end.

On Linux all 6 tests skip ("ConPTY only on Windows"), so they prove nothing here. I found no Windows result with pass or fail. CARD-2819 lists the class at 6 tests in 2.5 minutes, which hints that nothing waits out its 60 s limit.

- **Cost today:** nothing known.
- **Run on Windows, once:** `/*/*/GrokDelegateEndToEndTests/*`. If 6/6 pass, close the card.

## Order by gain per line

1. **CARD-0739, ChannelBridge:** 1 line, about 70 s less per run, measured twice.
2. **CARD-0873, Linux:** 1-5 lines plus a test, no more leaked hosts from leases with their own temp folder.
3. **CARD-0739, CheckNoteDeliveryHandoff:** about 20 lines plus moved code, about 100 s less per run (calculated).
4. **CARD-0114, last writer:** about 100 lines, mostly deleted; opens the way to delete about 1,100 more.
5. **No lines:** close CARD-1030, CARD-1080 and CARD-0602; close CARD-1334 after its Windows run.

Times come from a shared, busy host, so they are indicative.
