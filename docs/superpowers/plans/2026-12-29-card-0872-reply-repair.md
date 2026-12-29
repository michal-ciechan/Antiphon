# CARD-0872 review repair

[Original plan](2026-12-29-runner-faults.md), Review 3d93667a, base
7b968f16611601ce40bbea300099851528f2d4ec. This repair covers D-1 and D-2 only.
The earlier V-1 and V-3 and their manual work remain on the reviewed base.

## Verification design

* V-2. Only known reads and subscription acknowledgement keep the connect deadline through the reply. A change waits for caller cancellation. Check a seven-second body reply through the queue, runner HTTP mapping and a native peer. Flush twice and count the actual body requests and the submitted prompt. Exercise unknown methods, lost replies, explicit cancellation and a silent peer at the runner's 30-second write budget. Preserve unknown input across phone-home.
* V-2 also replaces the old path-mode refusal. Verify a 0600 socket under a 0775 directory and through a link, the kernel user and process generation, and refusal before writing to a different user. The latter needs a root Unix test host with nobody and Perl.
* R-1. Retain the client, event, peer, placement, launch, status, close, disposal and skip checks. Use local peers only. Run the same transport and queue filters on Windows and macOS when available.
* R-2. Keep the policy, contract, platform and layer guards and the dispatcher impact class.

## Cost and controls

Reuse the isolated database clone and in-process HTTP fixture. The delayed reply costs seven seconds after the request signal. Other deadlines use fake time. The new tests start no external processes except one Unix cross-user listener when privileged. Guarded live disposal is compile-only. No PC rows. Use --analyzers for Final. CP-4 includes CP-2 and CP-14 includes CP-13.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-2 | Red | tests/Antiphon.Herdr.Tests | transport-red | `/*/*/HerdrTransportTests/(C872_*)\|(C801_ConnectedPeerIdentity*)` | V-2 | Read and change deadlines, directory compatibility and peer generation | 6 | 3 |
| CP-13 | Red | tests/Antiphon.Tests | queue-red | `/*/*/HerdrQueueReplyTests/*` | V-2 | Queue and phone-home evidence | 2 | 5 |
| CP-4 | Final | tests/Antiphon.Herdr.Tests | transport | `/*/*/(HerdrTransportTests*)\|(HerdrClientTests*)\|(HerdrClientSurfaceTests*)\|(C2456HerdrProfileTests*)\|(HerdrEventPumpTests*)\|(FakeHerdrServerListenerTests*)/*` | V-2, R-1 | Six client and peer classes including CP-2 | 6 | 4 |
| CP-14 | Final | tests/Antiphon.Tests | queue | `/*/*/HerdrQueueReplyTests/*` | V-2 | One typing and unknown input | 2 | 5 |
| CP-7 | Final | CP-14 | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)/*` | R-2 | Nine guards | 9 | 4 |
| CP-8 | Final | CP-14 | roster | `/*/*/WindowsUnitPlatformAdmissionInvariantTests/C1210_Roster_closure_matches_source_gates` | R-1, R-2 | Native skip roster closure | 1 | 2 |
| CP-9 | Final | tests/Antiphon.Tests.Invariants | skips | `/*/*/(PlatformSkipGuardTests*)\|(TestFixtureCleanupGuardTests*)/*` | R-1, R-2 | Skip counts and fixture cleanup | 2 | 3 |
| CP-15 | Final | CP-4 | callers | `/*/*/(HerdrStatusPushTests*)\|(HerdrLaunchShapeTests*)\|(HerdrNamedTabPlacementTests*)\|(HerdrAttachTests*)\|(HerdrPaneChildKillTests*)\|(HerdrPaneDisposalServiceTests*)\|(HerdrContractTests*)/*` | R-1 | Changing callers and cleanup (real target gated) | 7 | 4 |
| CP-16 | Final | tests/Antiphon.SessionRunner.Tests | dispatcher | `/*/*/C0824WorkspaceSlotCustodyTests/*` | R-2 | Dispatcher mutation lock impact | 1 | 4 |
