# Runner transport, disposable Grok and standing recovery

[Investigation](../../investigations/2026-12-28-old-cards-b.md). Work from 4e338daf3d1846d6006841f5dba1918be3354aa3. Use the production clients, synthetic homes and owned local peers only.

## Verification design

* V-1 (CARD-0878). Remove the Linux skip. Observe the exact FakeClaude diagnostic on the runner snapshot consumed by the server. Require the persisted missing-session hold on the same ID, no new history and no retry. Review 73486072 observed 4/20 misses in the former ClaudeCode/PtyHost/false row. Budget 30 Linux cases of CP-1 with `--repeat 30` to expose exit versus snapshot ordering, one fresh host child and provider per trial. If all pass, retain only regression coverage. If reproduced, locate the loss before changing production.
* V-2 (CARD-0872). A connected silent peer must fail the call as unavailable while caller cancellation still cancels. Bind the Unix peer to its effective user and process generation before sending. Reject unsafe socket locations. Bound the subscription acknowledgement and keep event reads caller-owned.
* V-3 (CARD-0857). A disposable Grok child must discover only its own workspace and home. Compare synthetic project and home markers with Grok 1.0.41 offline configuration discovery. No model, sign-in store or normal agent change.
* R-1. Retain client response, event, identity and continuity assertions and check the Linux skip census.
* R-2. Run the policy, mechanical contract, platform and layering guards plus affected rows.

## Cost and controls

One small home and workspace per launch. Use the existing process limiter and isolated database schema, the launch queue idle signal and simulated supervisor clock. Use real local socket I/O and cancellation to observe the deadline. No sleep to arrange a race. Estimate 1.2 s of Windows process start cost per native recovery case plus database setup. Keep Grok marker assertions in process and check the installed CLI separately with synthetic configuration. Reuse one analyzer build per final project. No bound PC plan. Candidate controls are loss of the output text, removal of the request deadline or peer check, and use of the caller's project for disposable discovery.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | Reproduce | tests/Antiphon.Tests | recovery | `/*/*/HerdrAlwaysOnChannelParityTests/Standing_claude_ptyhost_native_wire_missing_target_never_creates` | V-1 | Review flake probe | 1 | 12 |
| CP-2 | Red | tests/Antiphon.Herdr.Tests | transport-red | `/*/*/HerdrTransportTests/(C872_*)\|(C801_ConnectedPeerIdentity*)` | V-2 | Silent response, unsafe paths and kernel generation | 6 | 3 |
| CP-3 | Red | tests/Antiphon.Tests | grok-red | `/*/*/GrokStartupSizeTests/C857_*` | V-3 | Capture discovery roots | 2 | 4 |
| CP-4 | Final | tests/Antiphon.Herdr.Tests | transport | `/*/*/(HerdrTransportTests*)\|(HerdrClientTests*)\|(HerdrClientSurfaceTests*)\|(C2456HerdrProfileTests*)\|(HerdrEventPumpTests*)\|(FakeHerdrServerListenerTests*)/*` | V-2, R-1 | Six client and peer classes including CP-2 | 6 | 4 |
| CP-5 | Final | tests/Antiphon.Tests | capture | `/*/*/GrokStartupSizeTests/*` | V-3 | Both CP-3 arms and size fixtures | 2 | 5 |
| CP-6 | Final | CP-5 | recovery | `/*/*/HerdrAlwaysOnChannelParityTests/*` | V-1, R-1 | Standing recovery and adjacent smoke | 1 | 5 |
| CP-7 | Final | CP-5 | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-2 | Nine guards | 9 | 4 |
| CP-8 | Final | CP-5 | roster | `/*/*/WindowsUnitPlatformAdmissionInvariantTests/C1210_Roster_closure_matches_source_gates` | R-1, R-2 | Native skip roster closure | 1 | 2 |
| CP-9 | Final | tests/Antiphon.Tests.Invariants | skips | `/*/*/(PlatformSkipGuardTests*)\|(TestFixtureCleanupGuardTests*)/*` | R-1, R-2 | Skip counts and fixture cleanup | 2 | 3 |
| CP-10 | Final | tests/Antiphon.SessionRunner.Tests | owner | `/*/*/C1677TempSweepNativeTests/Production_owner_seam_reads_each_entrys_own_uid` | R-1 | No-follow owner lookup on Linux | 1 | 3 |
| CP-11 | Final | tests/Antiphon.Agents.Pty.Tests | canary | `/*/*/DisposableGrokTests/*` | V-3 | Stub and native path remain intact | 1 | 3 |
| CP-12 | Impact | tests/Antiphon.Tests.Scripts | live-inventory | `/*/*/LiveLaneInventoryInvariantTests/(EveryLiveGateHasDisposition*)\|(ExplicitGatesAreNeverFullRequired*)` | R-2 | Live gate inventory selection from added or removed fixture calls | 2 | 4 |

Run the Final group with `--analyzers`. CP-4 and CP-5 include every red case.
The live and headed canary methods are compile-only. Do not run them for this task.
The offline manual check uses only synthetic configuration with an empty child environment,
the installed CLI's configuration inspector and no model request. Confirm the project marker
is visible in the parent and missing under the disposable Git root, the home marker remains,
and imported MCPs are disabled. The historical Windows pair has no known attribution.
