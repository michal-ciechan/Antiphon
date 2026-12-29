# CARD-0829 safe adoption cleanup

A surviving manifest is discovery evidence. Only a process with the recorded generation, boot, PID namespace where applicable, host executable and session argument can receive a forced stop. Preserve the proof across adoption and refuse to upgrade a legacy record from today's PID. Keep peer refusal, workspace holds and verification custody independent. Round 1 repair (a18bbc7b) holds live unproven hosts and retries them. The round 2 repair (4add599a) and round 3 correction use the following table for unbound sessions. Workspace conflicts and verification custody retain their own fences.

| Held host | Sweep | Stop | Explicit release | Relaunch | Next runner start |
|---|---|---|---|---|---|
| Proven alive and ours | Retry attach | Stop host and agent | Stop both and drop row | Refuse | Attach or hold |
| Gone or proven change of start, boot or PID namespace | Free id and seat, publish exit once | Record absence | Drop row | Allow after exit | Record exit, remove manifest |
| Only the image path differs | Retry attach | Require matching image and stop proof | Same as stop | Refuse | Attach or hold |
| Proof unavailable | Retry adoption | Explain hold | Explain hold | Refuse | Retry or hold |
| Unreadable manifest | Read again, apply this table | Explain hold | Clear unreadable record | Refuse until cleared | Read again or hold |

A successful adoption keeps the original agent. Even a proven host that rejects status or repeatedly requests resync survives adoption. Only a requested stop or release may use the manifest identity, or for 746d22b4e9 the kernel peer on the session socket with matching host executable and session argument. A silent socket can prove its peer without a greeting. A greeting that contradicts the legacy instance rules out that shortcut. A failed stop retains the seat and explains recovery. An unreadable row reports the PID as unknown. Terminal history does not occupy capacity. Replaced files from outside writers are unsupported.

## Cost of a held row

Each unbound hold retains its session id, manifest and **one runner seat**. It blocks a relaunch of that id. If running and held rows fill the runner, phone-home refuses new launches there with a capacity error. There is **no maximum hold time**. The default sweep interval and the deadline for one attach attempt are each five seconds. Neither limits retries. Host linger starts after agent exit.

The next successful attach returns the same seat to useful work. It becomes free on observed exit or proven PID reuse, a verified stop or release that ends the session, or explicit release of an unreadable record. For a legacy host with a lost socket, restore the matching socket or have the owner verify and end that specific host independently. The next sweep can then observe its exit. A PID from a manifest alone cannot authorize a stop.

**Observed on Linux.** Review 628bb23b saw 18 holds in 421 adoptions of a flooding agent. Sixteen recovered after one sweep and none ended the agent. On the reviewed code removing a running host's program folder caused a false exit and freed its seat while both processes lived. A frozen host kept its seat after an unsuccessful stop in both formats.

**Unknown.** The sample gives no production hold rate, time to recovery for the other two holds, or worst-case dispatch delay. Native Windows results remain due.

## Verification

- V-1 and R-1 exercise a missing socket with a live foreign PID inside the two-minute window and no workspace gate. Require survival, no issued intent, a warning, a retained active manifest, a held row and no exit. D-1 rejects relaunch until observed death. CARD-2861 starts three greetings together, returns despite one silent peer and recovers it on the next sweep.
- V-2 and R-2 use the real host through a failing status reply. Only an explicit stop ends the matching host. A different boot, generation or PID namespace frees the id without signalling anyone. Missing start, missing identity, a different image or a different session preserve the hold. D-2 verifies a different peer cannot authorize a legacy kill or remove the manifest on timeout. With a blocked agent both a proven legacy host without the stop socket and a current host must end along with their agent.
- Round 3 tests remove the running Linux host's private program folder between runners. Adoption must retain the original host, agent and manifest. The Linux kernel's ` (deleted)` marker must still allow a proven stop. With SIGSTOP confirmed in /proc, a generation stop must end both processes for current and legacy records without waiting for a frozen parent to reap first. Windows exercises a stale recorded path and both generation stops without SIGSTOP. Each case owns one fresh launch under the existing process limiter and 30-second hang guard.
- V-3 and R-3 preserve Enforce peer refusal and proven-host failure. Use a real host for explicit stops, including a blocked legacy agent. Drive four resync replies through the attach loop. Check sweep recovery and explicit release of unreadable records, generation fencing, relaunch, and the row and incident messages. Check the production manifest writer, every forced stop and the pending and exited cleanup paths by inspection. Windows repeats CP-2 on its native apphost and pipe, with its own process creation timestamp, boot and command-line reader.
- R-4 covers the Final policy, mechanical, platform and layer checks, plus matching impact rows. Check the diff, provenance and merge tree. No migration or mutation controls are assigned.

## Performance budget

CP-1 and CP-2 use the runner assembly's one-wide process limit. Each destructive case needs a fresh process under its own root. A stand-in takes one start. A real launch starts an intermediary, host and shell plus the Windows console backend, about 2.4 seconds of Windows start cost at the R11 estimate. The fake peer runs in process. The real absent socket uses the five-second product deadline. The silent peer exercises the real two-second grace and bounded vanish observation. No extra fixture sleeps, external services or database. Allow 30 seconds per new case as a provisional hang guard for startup, stop and cleanup on a loaded host. No prior p95 for this selection. Capture launch and adoption phases and fresh TRX durations. One build per project per source, with analyzers enabled on the final runner row. Row allowances below include compilation, separate from slot wait. Windows repeats the runner selection on an isolated host. CP-3 includes the native pty fixture impact.

The repair adds two real blocked agents (one terminal fill and one backpressured input each), one detached host with failed status and three disposable stand-ins behind in-process greetings. Each case owns its destructive state. The concurrent greeting barrier and the real five-second adoption budget replace a startup sleep. The last repair uses the same process limit and owned roots. One failed conversation or one direct manifest sets up each hold. Four resync frames exhaust the product loop without timing a flood. The incident test uses the existing isolated database and fake clock. CP-2 and CP-5 share the runner build and CP-3 and CP-7 share the server build, with analyzers on for Final.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | TimeoutMinutes |
|---|---|---|---|---|---|---|---:|---:|---:|
| CP-1 | Red | tests/Antiphon.SessionRunner.Tests | red | `/*/*/(PtyHostAdoptionStopTests*)\|(Card1653PeerCheckTests*)/*` | V-1, V-2, R-1, R-2 | Held stops, stale holds and destructive adoption fail | 14 | 3 | 15 |
| CP-2 | Final | tests/Antiphon.SessionRunner.Tests | final | `/*/*/(PtyHostAdoptionStopTests*)\|(Card1653PeerCheckTests*)\|(C1677TempFamilyRegistryTests*)/*` | V-1, V-2, V-3, R-1, R-2, R-3, R-4 | Pass | 14 | 4 | 15 |
| CP-3 | Final | tests/Antiphon.Tests | guards | `/*/*/(TestClassificationPolicyTests*)\|(TestClassificationGuardTests*)\|(SlowTestRegistryMergeTests*)\|(SlowTestTripwireTests*)\|(NativeLinuxPolicyWitnessTests*)\|(TestLaneCategoryGuardTests*)\|(MechanicalPcContractTests*)\|(TaskPlatformGuidanceTests*)\|(C1729LayeringGuardTests*)\|(Card1277PtyHostFixtureTests*)\|(TestTimingOperationLabelTests*)/*` | R-4 | Pass | 11 | 6 | 15 |
| CP-4 | Final | tests/Antiphon.Tests.Invariants | guards | `/*/*/TestFixtureCleanupGuardTests/*` | R-4 | Pass | 1 | 2 | 15 |
| CP-5 | Final | tests/Antiphon.SessionRunner.Tests | final | `/*/*/(Card1653RefusalRetainsHostTests*)\|(PtyHostAdoptionTests*)\|(C2626ReleaseAcksExitedHostTests*)\|(Card1636AdoptionIdentityTests*)\|(RunnerStartupDiagnosticsTests*)/*` | V-3, R-3 | Pass | 5 | 3 | 15 |
| CP-6 | Red | tests/Antiphon.Tests | red | `/*/*/SessionReconciliationServiceTests/Pty_identity_unproven_pending_row_is_held_and_raises_the_pending_incident` | V-3, R-3 | Wrong recovery advice fails | 2 | 5 | 15 |
| CP-7 | Final | tests/Antiphon.Tests | guards | `/*/*/SessionReconciliationServiceTests/*` | V-3, R-3 | Pass | 2 | 3 | 15 |
| CP-8 | RedLegacy | tests/Antiphon.SessionRunner.Tests | legacy | `/*/*/PtyHostAdoptionStopTests/A_legacy_peer_that_named_a_different_instance_cannot_be_stopped_by_pid` | V-2, R-2 | Contradicted instance survives stop | 1 | 2 | 15 |
