# CARD-2295 owned process handles for test fixtures

## Problem

The Git and fake PTY-host fixtures can signal an unrelated process or leave a
fixture child running. The reader-only repair deliberately left the teardown
repairs out. This plan also covers the two carried readers whose transcripts or
manifests can still change during observation.

The source baseline is `e95fc43857411b2411f12e02f527d3d44bdc8ce6`. The board
history records one content revision on December 5 adding the teardown and
reader findings. The focused Git history and source checks below found the
defects on that pin. GitHub's issue search for the child-written fixture,
PtyHostFakeHost and C1076 returned zero matches. The two retained branch tips
were available as Git objects. The pinned master's tree includes the
[teardown investigation](../../investigations/2026-12-05-child-written-reads-teardown-findings.md)
and the subtractive commit `d4fdb3fd5749d5e940fc3e0bfc2cd2ba9000dd4c`. The
earlier `c31802b05307261aea58bb1d1fe8f35cbd1dc0b4` carries the confirmed
shared-reader repair. The attempted landing guard in `515c04b496ef0ce5413094ad0139a919c49f9db1`
and fake-host cleanup in `9d3610722defe04a6e4b5bbe3b53d03ca282eb88` are
evidence for the redesign.

## Root cause

The teardown paths derive ownership from a mutable observation made after the launch boundary. The C1076 hook writes its own PID and then starts a sleeper ([LandingGitTests.cs:757](../../../tests/Antiphon.Tests/Infrastructure/LandingGitTests.cs#L757), :759–761), the push can time out and kill before cleanup (:766–767), and the journal path and `finally` call the same PID-file teardown (:775–789), which checks existence, reads an integer, opens today's occupant and kills its tree (:930–939). The related fixtures repeat those reads and writes, as mapped below. The earlier patch moved some captures but still acquired identity after the kill and could reread on a miss (reviewed `9d3610722d`, :777 and :957). The fake launcher starts a leaf, writes a PID and reports success without a checked publish ([PtyHostFakeHost.cs:29](../../../tests/Antiphon.SessionRunner.Tests/PtyHostFakeHost.cs#L29), :31–35). Its earlier `mv` could report success inside a directory. The fresh-launch observer and teardown read the marker then reopen the PID ([Card1653FreshLaunchIdentityTests.cs:76](../../../tests/Antiphon.SessionRunner.Tests/Card1653FreshLaunchIdentityTests.cs#L76), :76–89). The socket-directory fixture does the same at :246–255, :366–377 and :500–507, through the blocking reader and kill helpers ([Card1653SocketDirTests.cs:655](../../../tests/Antiphon.SessionRunner.Tests/Card1653SocketDirTests.cs#L655), :655–674). The carried readers have the corresponding publication-boundary problem. Claude appends while the canary derives settings and prompt counts from every line through EOF ([ClaudeRemoteControlAtStartupCanaryTests.cs:177](../../../tests/Antiphon.LiveClaude.Tests/ClaudeRemoteControlAtStartupCanaryTests.cs#L177), :177–201, launch at :204–208). The host writes a temporary JSON manifest and replaces the destination ([PtyHostManifest.cs:53](../../../src/Antiphon.PtyHost.Protocol/PtyHostManifest.cs#L53), :53–73), while test custody opens the destination with default sharing ([TestOwnedPtyHost.cs:353](../../../tests/Antiphon.Tests/TestHelpers/TestOwnedPtyHost.cs#L353), :353–357) in the capture and retry path (:104–169).

## Ground truth

All line numbers here refer to the pinned master unless a different revision is named.

| Card premise | What the code does | consequence for the design |
|---|---|---|
| C1076 should own the holder before budget kill | `LandingGitTests.cs:757–789,921–940`. Git owns the actual push and its journal. The test discovers the hook shell by file in two cleanup paths. A shell PID may also name a different process from the leaf retaining the redirected pipes. | Bind exactly the process that holds the pipes. Preserve the real Git push, the two-second product budget and the second push proving journal release. |
| The rest of the PID-file helper can share the correction | `LandingGitTests.cs:810–856,875–915,1090–1140,1459–1503,1522–1569,1590–1638` use the same teardown. Producers and the late capture are at :1676–1705, :1727–1734, :1742–1748, :1767–1793, :1807–1814, :1844–1856 and :1882–1889. Outside holders are already started by the test at :1941–1953 but cleanup throws away the owned `Process` and opens a PID read at :1386–1405 and :1409–1417. The consumers are at :1163–1186, :1205–1226 and :1332–1378 (also called from the four modes at :1236–1322). | Retain a handle at each producer. Preserve reparenting, inherited pipes, native root/parent death and the owned-versus-stranger marker cases. |
| Fake-host launch can say success without a PID file | Pinned master uses unchecked shell redirection at `PtyHostFakeHost.cs:29–35`. At `9d3610722d`, :35 used `mv` and only cleaned up after nonzero. The old witness used a nested obstruction and missed the empty-directory success. `PtyHostLauncher.cs:103–119,168–185` requires exit zero and a positive first stdout PID. | Publish exactly once at the resolved file path before emitting success. Direct failure evidence must use an empty directory. |
| Two C1653 test classes reacquire a fake PID | Fresh launch :76–89 observes and kills by file PID. Socket directory :246–255, :366–377, :500–507 and :655–674 read it for successful- and rejected-spawn paths. The class also uses DTO PIDs for real-host adoption and default-directory launches at :309–317, :435–443 and :475–477. | Migrate all fake-host consumers together. The real-host DTO paths have a separate launch/custody boundary and remain a CARD-2295 follow-up. |
| The live Claude canary still parses an unfinished record | `ClaudeRemoteControlAtStartupCanaryTests.cs:190–201` uses reciprocal sharing already. `StreamReader.ReadLine` returns the EOF fragment. `LiveFixtureText.cs:28–43` already recognizes LF-terminated records, including CRLF. The three canaries and their shared control also read live settings markers. | Reuse the complete-line selection for both transcript decisions. Preserve real parse failures for terminated records. |
| The teardown manifest reader can contend with the writer | `TestOwnedPtyHost.cs:24–35,104–169,353–357` already has an injected reader, retry and confirmed-dead settle behavior. The default open lacks read/write/delete sharing. `DirectSessionRunnerClient.cs:126–134` constructs that owner for the runtime. | Fix the snapshot open while preserving manifest attribution, missing, permanent error and confirmed-dead outcomes. |
| A file-level guard would cover every child-written read | The card records 4,127 candidates, 3,546 without writer attribution and at least 215 allowlisted files. The retained branch contains verified `LiveFixtureText` and record readers, and its attempted process predicates are incomplete. | This release covers the named producers and readers. Track the cross-repository spawn-path invariant and remaining migrations on CARD-2295. |

## Decisions

- **D-1. Make the launch boundary the only place that can bind a fixture child.**
  The authority is a retained native process handle with immutable PID and
  creation identity. A PID file is publish-once evidence. Reopening a PID at
  cleanup, reading start time after a timeout and checking identity immediately
  before a numeric kill all leave a race. A repository journal or transaction
  would serialize records while still leaving the process lookup exposed.
- **D-2. Keep C1076 and C1653 on their real entry points.** Use the staged
  `Antiphon.CustodyTestChild` apphost for a cooperative leaf, with the existing
  hook or intermediary responsible for launching it. Git retains the actual
  pre-push descendant and inherited-pipe behavior. The runner receives a real
  fake host PID only after admission and still attempts its own refusal cleanup.
  An in-process fake push or a fake host started before calling the runner
  would drop obligations those tests were written to prove.
- **D-3. Publish with an exact-path, no-replace filesystem operation.** An
  existing directory, regular file or link loses the same way. A preflight
  directory predicate followed by plain `mv` leaves both a race and the POSIX
  directory-as-container behavior. Use a restricted child-written path value at
  the migrated spawn sites. Construct it under the fixture root, expose the
  string only to the writer's launch arguments, expose shared snapshot reads
  to tests, and have cleanup accept the handle alone.
- **D-4. Reuse the bounded shared text reader and the existing classifiers.**
  Preserve `LiveFixtureText`'s reciprocal share flags, complete-line semantics,
  and permanent failure propagation. Preserve the manifest's owning-session
  checks and its existing retry and settle decisions. Catching every transcript
  parse failure or using a manifest reader that collapses denial into absence
  would hide broken evidence.
- **D-5. Use a test-side seam for deterministic interleavings.** Keep one
  parameterised lifecycle test with explicit handoff barriers and a process
  backend that can represent reuse without waiting for the OS to recycle a PID.
  Run each native integration at its normal entry point. Keep the proposed
  repo-wide guard separate. A namespace-only Roslyn rule would need writer
  attribution for shell arguments and environment, and a one-off Windows
  detection sweep only observes exercised writers. TestDesign is a separate
  stage for this plan.

## Atomic design

Add test-only `OwnedFixtureProcess` and `FixtureProcessOwner` in
`tests/Shared/OwnedFixtureProcess.cs`. Each fixture allocates a one-use,
current-user-only control endpoint with a unique launch nonce before it starts
anything. Use the staged apphost's new holder mode. The actual leaf sends its
own PID and native creation identity and then parks at the launch handshake.
The test owner opens a terminate-and-wait handle while the leaf is parked.
Windows retains a `SafeProcessHandle` with creation FILETIME from that handle,
and Linux retains a `pidfd` and the kernel start token from
[`LinuxProcessIdentity`](../../../src/Antiphon.SessionRunner.Contracts/LinuxProcessIdentity.cs)
including the boot ID. Read the Linux token while the same leaf is live.
On Linux without pidfd, retain the original procfs stat descriptor and use
the challenged connection to request cooperative exit. The PID and start
token verify the admitted generation and the descriptor verifies exit.
This path sends no numeric PID signal. After
acquiring the handle and reading the identity, send a fresh challenge down the
original stream. Accept only the response from that connection echoing the
nonce, challenge and its own identity. A process that died before a numeric
open cannot answer a challenge sent after that open, even if the same integer
was assigned to another process. The leaf stays blocked until the owner
acknowledges admission. Reject every mismatched or incomplete exchange, close
the candidate handle and report the launch failure.

The one winning bind is a lock-protected transition of the launch slot from
`Pending` to `Owned(handle, identity)` after the exchange. Cancellation and
teardown take the same lock. If they close a pending slot first, the late
binder disposes its candidate and the leaf exits on explicit abort, owner
disconnect or its bounded startup deadline. A duplicate leaves the original
record in place and closes its candidate. If bind wins first, all teardown
callers get the same stop-and-wait task. The first caller requests termination
using the pinned native handle (Windows `TerminateProcess`, Linux
`pidfd_send_signal`) and waits on the same handle. An observed prior exit
completes the wait without signalling. Callers arriving later await the same
outcome. If the stop or wait fails, report that failure with the original
identity and leave the fixture evidence available. Keep hold-until-owner-EOF
and a hard lifetime cap in the cooperating leaf as a backstop. Bound
admission, the control exchange and stop/wait separately. Cleanup uses its
own deadline even when the test token is already cancelled. Test-owned
children with an actual parent are joined by that parent. For detached Git
descendants, wait on the pinned native identity for exit and allow the OS
parent to reap. This helper stops a particular process. Each fixture that
creates several relevant processes retains a handle per process and lets the
existing product tree and journal logic run in the test.

Add `ChildWrittenPath` in `tests/Shared/ChildWrittenPath.cs` for the migrated
markers. Write and close a unique sibling temporary file, then perform one
exact-target no-replace rename on the same filesystem (Linux
`renameat2(RENAME_NOREPLACE)` in the test apphost). Failed rename leaves any
existing destination intact. The launcher deletes only the sibling it
created, requests stop through the original owner and waits for its owned
child to exit. On launcher/owner disconnect the cooperative leaf exits and
its launcher joins it. Only a successful rename may send the numeric PID
on launcher stdout and exit zero. A launcher that needs to report a
publication failure has a separate per-launch control connection to the
same owner. It requests the owner's stop-and-wait outcome and then joins
its direct child. The child's original handshake connection stays with
the child and remains the owner-death signal. Any later stdout or launcher failure is
reported and joined through the retained handle even if the diagnostic marker
was already committed. Legacy files are never inputs to process ownership.
The Git fixture can omit PID files used solely for teardown. If a shell or
assertion still requires a readiness marker, expose the write-once marker
only after the fixture's required state is ready, with the same shared
reader and no teardown authority.

## Verification design

The process interleavings below are cases of one method,
`OwnedFixtureProcessTests.Spawn_and_cleanup_follow_the_owned_generation` in
`Antiphon.Tests`. S1 adds G1–G6 and S3 adds P1–P5 through the same owner and
test apphost publication path. Use explicit barriers at hello, handle capture,
challenge, publication and stop; order actors before releasing those barriers.
A fake kernel resolves the same integer to two distinguishable generations
and records which handle was signalled. It also models an observed exit.
Keep the real Linux fake-host empty-directory witness at its launcher entry
point, and the two native C1076 passes at the real Git entry point. A test
using a real unrelated process may use only a fixture-owned decoy. A missing
adapter or an unreachable barrier is a setup failure. An assertion on the
wrong handle, false success, orphaned child or inconsistent outcome is red.

| Case | State before | Concurrent actor or cut | Expected result |
|---|---|---|---|
| G1 | Old holder gone, pending launch, stale number visible | Budget kill wins before bind and the number is already reused | No handle published and zero signals to the replacement. |
| G2 | First bind misses because the holder exited | Replacement appears before `finally` or a second cleanup | Close pending slot and decline. No second lookup or signal. |
| G3 | Original leaf sent hello but has yet to answer the challenge | Original exits between hello and native open, and open sees the replacement | Close the candidate. The original stream cannot answer the fresh challenge. |
| G4 | Owned handle published | Product or natural exit happens first and the number is reused | Observe original exit through the retained handle. Replacement survives. |
| G5 | Original is still live and owned | Budget path and `finally` request stop concurrently | Terminate the original once, join it once, then observe journal release. Both callers see the same result. |
| G6 | Candidate handle exists, slot pending | Cancel closes the slot before bind; a duplicate registration also arrives | Dispose each uncommitted handle. Unadmitted leaf exits; no PID-based fallback. |
| P1 | Fake child admitted, final path is an empty directory | Fake intermediary attempts publication | Nonzero, no PID line, owned child exited and direct parent reaped it; directory stays empty. |
| P2 | Final path is a regular file or link created before rename | Publisher and existing destination contend | No overwrite or stdout PID. The loser reaps its child and removes only its own temp entry. |
| P3 | Two writers target one absent name with different fixture handles | Both close their temp files before rename | One exact commit and one PID on the winning launch's stdout. The losing child is joined. |
| P4 | Fake marker published and runner can reject the fresh peer | Original exits, then fresh-launch or socket-directory cleanup races a repeated request | Assertions and cleanup observe the original handle. Neither the prior PID marker nor a replacement supplies authority. |
| P5 | Fake launch admitted or in startup but success line is unavailable | Cancel/disconnect or failure after rename before stdout | No successful launch result, child exits within the cleanup bound, and an already committed marker is diagnostic. |

Reader cuts are local data fixtures. Run `Manifest_open_shares_the_writer_and_preserves_outcomes`
in `TestOwnedPtyHostPolicyTests` with four cases (complete snapshot, transient
replace contention then complete, missing, permanent failure). The first case
uses the default read path, observes its exact sharing flags and reads a
complete replacement without giving its parse result any new authority.
Run `Startup_transcript_uses_only_complete_records` in
`ClaudeStartupTranscriptReaderTests` with four cases (unterminated invalid
tail, valid but unterminated last record, completed tail including CRLF,
malformed terminated row). Feed both prompt counts and settings types from
the same parser. Use a real temporary file with the append cut controlled by
the test. Preserve an honest permanent error.

Tests commit a red witness at the predecessor before its corresponding repair.
Where a legacy method has no test seam, introduce only the seam and preserve
its behavior in the red commit. G1 red must describe a recorded signal to
the wrong fake identity or a kill of a separately fixture-owned decoy and
must use the existing cleanup decision. P1 red observes the actual old
launcher exit/stdout and the still-live owned child, with a test-owned
cleanup fallback for that red run alone. No test needs real PID reuse,
a source mutant, an actual Claude run or a production runner.

### Inspection

| Bodies read | Boundary and evidence |
|---|---|
| `LandingGitTests.C1076_RunOptionsBudgetKillsASlowPushAndClearsItsJournal`, both cleanup calls and the shared `KillHolder` body | Hook launch, timeout, marker lookup, cleanup and journal release. V-2, V-3, R-1. |
| `ScratchGitRepo` setup/disposal, `LandingGit.ExecuteAsync` budget/drain, staged `CustodyTestChild` entry point | Real Git and OS process lifetime for V-2 and V-3. Fake table models the race for R-1 through R-6. |
| `OwnedFixtureProcessTests.Spawn_and_cleanup_follow_the_owned_generation`, fake process table and owned temporary-root fixture | One real marker, two fake generations of PID 123, independent exit and signal records. R-1 and the live-holder control for V-1. |
| `TestLaneCategoryGuardTests`, `TestFixtureCleanupGuardTests`, `PlanCheckpointClassSelectionGuardTests` and class-cost/roster projection | Unit lane, fixture scratch disposal, plan selector resolution and measured roster provenance. See S1 performance evidence. |

### Delivery inventory

S1 changes fixture-local IPC and termination. There is no application queue,
session input or delivery migration. The table identifies the fixture
observation that completes each exchange.

| Producer | Destination | Persistence boundary | Recovery and receipt |
|---|---|---|---|
| Real Git hook leaf | Test owner on the per-launch connection | Owner's one-use slot retains the native handle with PID and creation identity after the authenticated round trip | A pending, duplicate, malformed, disconnected or late exchange releases uncommitted custody. CP-2 covers the cuts. CP-3 and CP-4 require the originally admitted leaf's identity while it holds the inherited streams. A connection or PID marker alone is insufficient. |
| Fixture teardown and product timeout | Original holder and the Git journal | One stop-and-wait result is shared by cleanup callers. Git already persists its process journal. | Observe exit through the same handle, then an empty journal and a successful real push. CP-2 distinguishes signal, exit, cleanup failure and duplicate stop. CP-3 and CP-4 observe the native holder and journal. Fake table evidence substitutes only for PID reuse and ordered races. |

### Proves it works now

- **V-1** | Fixture-owned generation that survives timeout is signalled once.
  Fake process table, CP-2. The live-holder arm of CP-1 checks one signal to
  the PID and start time captured at spawn and observes that holder exit.
  CP-2 additionally exercises the fixture owner path, joins
  through the retained handle and verifies the same result for both callers.
- **V-2** | Real Git on native Linux. CP-3. Require the admitted leaf and
  pinned process exit, `git_timeout` under the existing two-second push
  budget and elapsed assertion, empty journal, then successful second push.
- **V-3** | Real Git-for-Windows on native Windows. CP-4. Same oracle,
  with the staged Windows apphost and live FILETIME from the retained handle.

### Guards the regression

| ID | Case and decisive assertion |
|---|---|
| R-1 | G1, timeout kills PID 123/start 100, then the fake table installs PID 123/start 200 before the marker read. CP-1 goes red at the signal ledger, identifying start 200. CP-2 requires zero opens/signals to the replacement, replacement still live and no handle published. |
| R-2 | G2, first bind hits the vacant PID and exits through the normal refusal. Install a replacement before the ordinary `finally` cleanup. The terminal slot and zero further opens/signals prove refusal is sticky. |
| R-3 | G3, after hello and before open, replace the table entry. Release the handle-open gate. The original stream cannot complete the fresh challenge, candidate disposes, and no handle is admitted. Exercise reply mismatches on the same admission path. |
| R-4 | G4, bind the original while alive, then publish its observed exit and reuse the number. Exit observation must identify the retained handle and leave the replacement live with zero signals. |
| R-5 | G5, keep the original alive and suspend the first stop/wait after it starts. Let the second caller enter through the other cleanup route. Require exactly one original-generation signal and wait and a shared outcome. Verify stop/wait failure reports the same identity and remains bounded after caller cancellation within this row. |
| R-6 | G6, close the pending slot while a candidate is parked at the bind cut. Release the cut and observe candidate disposal and leaf exit. Independently race a duplicate admission against the existing winner and require the original retained handle and disposal of the loser. Exercise abort, disconnect and deadline on the leaf termination path. |

### Guard inventory

| Guard | S1 plan boundary | Positive control |
|---|---|---|
| G-1 | D-1, missing custody cannot authorize a PID-file target | PC-1 |
| G-2 | D-1, a first lookup miss closes the slot for all cleanup callers | PC-2 |
| G-3 | Atomic design, candidate must complete the fresh challenge on the original peer with the matching nonce, challenge and identity | PC-3 |
| G-4 | D-1, an owned generation uses its pinned handle for exit and signal | PC-4 |
| G-5 | Atomic design, concurrent cleanup shares a single stop and wait | PC-5 |
| G-6 | Atomic design, cancellation wins against a late bind and disposes the candidate | PC-6 |
| G-7 | Atomic design, a duplicate cannot displace the winner and must dispose its candidate | PC-7 |
| G-8 | Atomic design, abort, owner disconnect and the lifetime deadlines release the leaf | PC-8 |
| G-9 | Atomic design, independent bounded stop/wait propagates failure with the original identity | PC-9 |
| G-10 | D-2, native timeout success requires a real admitted pipe holder | PC-10 |

### Positive controls

For PC-1 through PC-9 the exact target is
`OwnedFixtureProcessTests.Spawn_and_cleanup_follow_the_owned_generation`.
`CP-2` executes all six expanded cases. Each mutation must fail the named
case and assertion, and the restored method must execute all six green.
PC-10 targets only
`LandingGitTests.C1076_RunOptionsBudgetKillsASlowPushAndClearsItsJournal`.
Use a native Linux runner qualified for CP-3. Each variant gets its own
red/restore/green cycle. Bind the source file, exact compilable edit, case
and assertion text to the Code SHA after implementation. Until then, the
controls describe recipes and expected assertion sites.

| Control | Compiling defect and reachability | Required assertion failure |
|---|---|---|
| PC-1 | Re-enable marker-to-current-occupant fallback when the slot has no handle. G1 leaves the stale file in place and installs start 200 before cleanup. | R-1 signal ledger contains the replacement. |
| PC-2 | Keep a first bind miss retryable and perform a numeric retry during repeated cleanup. G2 installs start 200 only after the first miss returns. | R-2 second-open ledger or replacement survival fails. |
| PC-3 | As separate variants, skip the fresh reply, compare a replayed challenge, or omit the nonce or generation check. G3 drives the normal handshake. For the no-reply variant, let the original reach a successful handle open and then exit before replying, so the earlier identity check can pass. For the other variants, supply a reply where only the targeted field differs. | R-3 rejects publication and requires candidate disposal. The bad reply must reach the validation being removed. |
| PC-4 | Re-resolve the PID for exit/termination instead of using the retained handle. G4 swaps the numeric slot after admission. | R-4 attributes exit to the wrong generation or records a replacement signal. |
| PC-5 | Start a second stop-and-wait task after the first stop reaches its barrier. G5 holds that first operation while the second caller enters. | R-5 signal/wait cardinality or shared outcome fails. |
| PC-6 | Publish the candidate even when cancellation closed the slot. G6 releases the candidate after the cancellation call completed. | R-6 closed-slot or late-candidate disposal assertion fails. |
| PC-7 | Allow a second valid registration to replace the first. G6 first installs a winner, then releases a separately acquired candidate. | R-6 original-winner identity or losing-candidate disposal assertion fails. |
| PC-8 | In separate variants omit explicit abort, ignore owner EOF, omit pending startup expiry or omit the admitted hard lifetime cap. G6 drives only the event for that variant using a controlled deadline or closed peer. | R-6 bounded leaf exit fails with the other events held. An outer test timeout is a harness failure. |
| PC-9 | As separate variants link cleanup to the already-cancelled caller token, ignore the cleanup deadline or turn a stop/wait failure into success. G5 holds the backend at stop/wait and controls cancellation, deadline and a reported failure. | R-5 requires the original-generation stop/exit attempt or checks the bounded shared failure with that identity. An outer test timeout is a harness failure. |
| PC-10 | Replace the admitted helper invocation with an ordinary sleeping hook entry so the real push still hits its budget with inherited output open. | V-2 fails at the explicit admitted-leaf oracle. A missing executable or early Git exit is setup failure. |

S1 guard coverage is 10 mapped of 10, zero missing and zero duplicate
mappings. Code implements and runs the V/R checkpoints. Review judges the
control recipes and Code binds their payloads before handoff. Mutation runs
all 18 variants after land, with a clean method-scoped run after each restore.
The naturally failing predecessor witness is separate from those cycles.

### Out of scope

S2–S5 keep their existing design and filters. No actual PID recycling,
production runner, live provider or real unrelated process is needed for S1.

### Existing tests affected

`LandingGitTests.C1076_RunOptionsBudgetKillsASlowPushAndClearsItsJournal`
retains the real Git behavior and assertions. TestDesign also selects the
three named lane, cleanup and class-selection census methods. There are no
CARD-1782 migration, public DTO/route, operation-label, remote script
function or statement-budget classes for S1.

### Fake-host verification for dispatch S2 (plan S3)

#### Inspection

| Bodies read | Boundaries |
|---|---|
| `PtyHostFakeHost.WriteFakeHostSource`, `FakePeer.ServeAsync`, `PtyHostLauncher.BeginReads` and `AwaitPidAsync` | Actual intermediary spawn, exact-path publication, stdout disposition and peer reachability. V-4, V-5 and R-7–R-11. |
| `Card1653FreshLaunchIdentityTests` and the socket class's `Unsafe_directory_fails_the_launch_before_spawn`, `Fresh_launch_refuses_a_foreign_peer_before_hello`, `Unresolvable_socket_dir_setting_fails_the_launch_closed`, `FakeHostSettings` and `KillPidFile` | Owned child at launch, observed refusal exit, no spawn and fake PID-file authority. V-6 and R-12. The real-host DTO `KillBestEffort` callers have separate custody. |
| `FixtureHolderConnection.AcceptAsync`, `FixtureProcessOwner.BindAsync` and `StopAsync`, `FixtureProcessHandles`, `OwnedFixtureHolderChild.RunAsync`, `ShortSocketRoot` and `CopyCustodyChild` | Real challenged leaf, bounded cleanup using a pinned generation, fixture-only process and staging. V-4 and R-7, R-8, R-11–R-13. |
| `TestLaneCategoryGuardTests.every_test_class_is_tagged_unit_xor_integration`, `TestFixtureCleanupGuardTests.Git_fixtures_use_read_only_safe_directory_cleanup` and `PlanCheckpointClassSelectionGuardTests` selectors used below | TestDesign selects the repository censuses separately from ordinary Code verification. The changed class retains Integration, NativeLinuxOnly and its assembly-local process limiter. |

#### Delivery inventory

| Producer | Destination | Persistence boundary | Recovery and receipt |
|---|---|---|---|
| Cooperating child | Fixture owner | The one-use admission slot retains PID, birth identity and process handle after challenge | Use the real named pipe. R-13 releases cancelled or disconnected attempts before success. Repeated/late admission stays covered by landed G2, G3 and G6. Observe the admitted generation and its release using the held handle. |
| Intermediary publisher | PID marker reader and the launcher's stdout reader | A closed sibling commits atomically at the exact marker path. Stdout PID becomes eligible after that commit. | V-4 requires both the complete marker and a matching stdout PID from the actual intermediary. R-7–R-10 require no success line from the losing attempt and preserved destination. |
| Failed or abandoned intermediary/owner | Original leaf and its direct launcher parent | Original owner records bounded stop-and-wait. The direct parent joins its original child. | R-7, R-8, R-10, R-11 and R-13 require real child exit and direct join by generation. A stop request, owner reply or parent exit alone cannot pass. Keep the post-commit marker as diagnostic evidence only. |
| Runtime refusal | Actual fake host and fake peer | No durable application write is introduced. | V-6 observes the original fake host exit before the fixture stop and observes peer closure with the preserved frame assertions. Unsafe settings leave the owner unadmitted. |

There is no application queue, durable session input or transcript delivery
in this slice. The named-pipe rendezvous is exercised directly, including
cancel and disconnect. CP-7 runs the generated intermediary directly to
observe its whole stdout and actual exit; the three existing fresh-launch
cases still use the shadow-copy and runtime path. CP-7 replaces only the
sleep asset with the staged S1 cooperative leaf, to obtain generation-bound
observation and teardown even on a failing predecessor. CP-8 must use the
repaired, staged native launcher for the publication cases and keep the
runtime entry point for fresh-launch and socket-reader cases.

#### Proves it works now

| ID | Layer and method | Expected |
|---|---|---|
| V-4 | Native Linux intermediary. `Card1653FreshLaunchIdentityTests.Pid_publication_reports_the_live_child_at_the_exact_path`, CP-7 and CP-8. | Complete marker bytes and sole stdout line match the live admitted child. The marker is at the exact path with no leftover sibling. CP-8 samples absence at a barrier after sibling close and before commit, then observes the complete marker after releasing it. |
| V-5 | Native Linux intermediary. `Card1653FreshLaunchIdentityTests.Only_one_launcher_publishes_to_the_same_path`, CP-8. | Independently admitted leaves race after both siblings close. The exact marker names the sole successful launch's live generation. The loser has no PID output and its direct parent joins it. |
| V-6 | Runtime on native Linux. `Card1653FreshLaunchIdentityTests.Fresh_launch_refuses_an_unproven_hello_before_Launch`, CP-8. | Keep the peer assertions for all three hello shapes and observe original child exit before fixture cleanup. |
| V-6 | Runtime on native Linux. `Card1653SocketDirTests.Fresh_launch_refuses_a_foreign_peer_before_hello`, CP-8. | Keep the peer assertions and observe original child exit before fixture cleanup. |
| V-6 | Runtime on native Linux. `Card1653SocketDirTests.Unsafe_directory_fails_the_launch_before_spawn`, CP-8. | Require zero launcher starts and zero admissions, with the existing socket, manifest and runtime assertions. |
| V-6 | Runtime on native Linux. `Card1653SocketDirTests.Unresolvable_socket_dir_setting_fails_the_launch_closed`, CP-8. | Require zero launcher starts and zero admissions, with the existing socket, manifest and runtime assertions. |

#### Guards the regression

| ID | Case, reachability and decisive assertion |
|---|---|
| R-7 | `Card1653FreshLaunchIdentityTests.Pid_publication_write_failure_releases_the_child`. Relocate the launcher source and remove only the marker parent so publication hits ENOENT even when privileged. If the new launcher preflights the parent, remove it after admission at the pre-write barrier. Require original child exit before fixture teardown, nonzero launcher exit, empty stdout and no marker. In Code also require the parent's direct join. |
| R-8 | `Card1653FreshLaunchIdentityTests.Pid_publication_fails_for_an_empty_directory` (P1). Create the empty directory at the exact marker before real launch. Require nonzero exit, empty stdout, original child exit and direct join; the directory remains empty. |
| R-9 | `Card1653FreshLaunchIdentityTests.Pid_publication_preserves_an_existing_destination` (P2), regular and symlink variants. Put a sentinel at the destination (or behind its link) before commit. Require original destination shape and contents, no PID output, losing child joined and no owned sibling remaining. |
| R-10 | `Card1653FreshLaunchIdentityTests.Only_one_launcher_publishes_to_the_same_path` (P3). Pause both native intermediary invocations after their own sibling writes close. Release them against the same initially absent name. Two wins, a full or partial losing marker, or a surviving/unjoined losing child fails. |
| R-11 | `Card1653FreshLaunchIdentityTests.Abandoned_pid_publication_releases_the_child` (P5), stdout failure variant. Gate after verified exact commit, then fault the actual success write. The original child exits and is joined, no success is reported, and the committed marker remains diagnostic. |
| R-12 | `Card1653FreshLaunchIdentityTests.Fresh_launch_refuses_an_unproven_hello_before_Launch`, `Fresh_launch_refuses_a_foreign_peer_before_hello`, and both no-spawn socket cases (P4). Preserve peer checks. After original-generation refusal exit, remove or replace the PID marker before repeated cleanup. Require zero cleanup opens/signals from the replacement marker and no admission for rejected settings. Use the S1 PID-lookup guard around the fixture cleanup or the existing generation backend double for reuse, and bind it to both readers. |
| R-13 | `Card1653FreshLaunchIdentityTests.Abandoned_pid_publication_releases_the_child` (P5), cancellation and disconnect variants. At controlled live-child cuts, cancel or close the launcher's separate control connection independently. Keep the leaf's challenged connection open in the launcher-disconnect case. Require release of the original generation, no success, and direct join within the cleanup bound. Drive one cut while admission is pending and the other after admission before commit. An outer timeout is setup failure. |

Round 2 extends R-7 with `Pid_publication_denied_write_joins_the_child`.
Run the actual publisher as an unprivileged Linux user against a non-writable
marker directory. Require empty stdout, nonzero exit and a direct join receipt
identifying the original generation. The missing-parent case remains separate.
`Losing_publication_control_after_stdout_keeps_the_child_owned` extends R-11:
the reader closes the control connection after consuming the PID line and
before the publisher sends `Published`. Require exit zero, exact marker and
stdout PID, and a still-live admitted child.

Round 2 replaces the R-12 placeholder PID with a live fixture-owned decoy.
Both reader cases observe the original generation exit, install the decoy's
PID in the marker, and check that the decoy survives after the reader's
`finally` and fixture disposal. Both no-spawn cases check the launcher script's
entry record after the rejected launch and disposal settle.
`Launcher_entry_is_counted_even_when_it_exits_before_connecting` proves that
the record captures entry even when the shell exits before control admission.

For R-7/R-8/R-9/R-10/R-11/R-13, capture any extra exit observer while
the challenged generation is still held. A zombie shows exit but does
not prove a direct join. Bind the actual parent wait result to the same
identity and confirm it with the retained observer before test-owned
fallback can affect the result. The predecessor shell has no parent-join
receipt; its two red cases use survival as the decisive early oracle.

Round 3 uses the actual launcher stdout read and its observed exit to decide
custody. The native publisher control pipe coordinates cuts. It carries no
publication receipt. The disposition table lives beside `PtyHostFakeHost.Decide`.
The runtime fixture observes the existing `PtyHostLauncher.BeginReads` task
through a scoped callback so it shares the runner's read. The direct fixture
reads the same stdout pipe for its disposition and exact transcript assertions.

| ID | CP-8 witness | Required outcome |
|---|---|---|
| R-14 | `Losing_publication_control_before_stdout_stops_and_joins_the_child` | After Report, the publisher drops control and closes stdout without writing the PID. The owner stops the admitted generation and the publisher joins it before fallback. |
| R-15 | `Losing_publication_control_after_stdout_keeps_the_child_owned`, disconnect and expiry variants | At both cuts the reader has received the exact PID. The same admitted generation stays live through control loss or deadline and the publisher exits zero. |
| R-16 | `Stop_ack_timeout_still_joins_the_original_child` | The owner withholds its acknowledgement and leaves the original generation live. The publisher uses its direct child for recovery, reaps it before the cut is released and records the join. |
| R-17 | Both fresh-launch refusal readers, watchdog variants | The reader is waiting at the publication barrier when the 100 ms watchdog expires. Cancellation reaches the runtime read and the fixture joins its direct decoy while the barrier is still held. Normal refusal variants keep the live-decoy assertions. |
| R-18 | `Nonzero_exit_after_the_pid_line_fails_publication` | The reader observes the exact PID while the original generation lives. The publisher exits nonzero after writing stdout. The owner reports the contradiction and the test verifies the original generation was reaped. |

#### Guard inventory

G-11 through G-23 each map to the PC on their row below.

#### Positive controls

These are compiling defect recipes for the Code-bound paths. The method
in each row is in `Card1653FreshLaunchIdentityTests` unless given a full
class name. Fixture/discovery failures and timeouts are unqualified.
Code binds the exact file, compilable edit, case, filter and assertion
text after the fix exists. Review judges reachability. Testing policy v2
keeps source mutation out of this TestDesign and ordinary Code and Review.
A separately commissioned post-land Mutation stage would run each
method-scoped break/red/restore/green cycle.

| PC | Guard | Exact target, compiling defect, reachability and required red |
|---|---|---|
| PC-11 | G-11, D-3 failed write must trigger cleanup | `Card1653FreshLaunchIdentityTests.Pid_publication_write_failure_releases_the_child`, missing parent. Return from the checked write failure without calling stop/wait. The child is already admitted. The original child-exit assertion fails. |
| PC-12 | G-12, D-3 exact path rejects a directory | `Card1653FreshLaunchIdentityTests.Pid_publication_fails_for_an_empty_directory`. Replace the exact-target publish with a directory-as-container move. The empty directory lets that move complete. The nonzero/empty-stdout/original-exit outcome fails, and the directory contains the transferred sibling. |
| PC-13 | G-13, D-3 destination content and shape survive a collision | `Card1653FreshLaunchIdentityTests.Pid_publication_preserves_an_existing_destination`, separate regular and link variants. Allow same-name replacement on each independently seeded destination. The sentinel bytes or link shape assertion fails. |
| PC-14 | G-14, D-3 a complete closed sibling is the sole public commit | `Card1653FreshLaunchIdentityTests.Pid_publication_reports_the_live_child_at_the_exact_path`. Write a prefix directly at the destination before the pre-commit barrier and finish the record afterwards. The held-barrier snapshot sees a public entry prematurely. |
| PC-15 | G-15, D-3 concurrent attempts cannot both publish | `Card1653FreshLaunchIdentityTests.Only_one_launcher_publishes_to_the_same_path`. Allow a replacement in the otherwise identical rename after both closed siblings reach the gate. The exact one-winner assertion fails. |
| PC-16 | G-16, D-3 no stdout success before the rename | `Card1653FreshLaunchIdentityTests.Pid_publication_fails_for_an_empty_directory`. Emit the PID before checking publication, preserve the normal nonzero exit and cleanup. The raw stdout outcome fails. |
| PC-17 | G-17, Atomic design requires the direct parent to join | `Card1653FreshLaunchIdentityTests.Pid_publication_fails_for_an_empty_directory`. Keep stop/exit observation and skip the direct child wait. The original generation has exited, but its parent-join evidence fails. |
| PC-18 | G-18, D-3 failure removes only its private sibling | `Card1653FreshLaunchIdentityTests.Pid_publication_preserves_an_existing_destination`, regular variant. Omit removal of the caller-created sibling after the collision. The fixture directory enumeration finds it. |
| PC-19 | G-19, D-1 both consumers retain birth identity | Separate variants on `Card1653FreshLaunchIdentityTests.Fresh_launch_refuses_an_unproven_hello_before_Launch` and `Card1653SocketDirTests.Fresh_launch_refuses_a_foreign_peer_before_hello`. Restore the prior marker-to-PID cleanup in the selected reader's `finally`. Its marker contains the fixture-owned decoy's PID. The decoy-survival assertion fails after reader teardown. |
| PC-20 | G-20, D-2 runtime refusal must cause exit before fixture fallback | `Card1653FreshLaunchIdentityTests.Fresh_launch_refuses_an_unproven_hello_before_Launch`. Stage a leaf whose executable name fails the runtime's refusal cleanup name check but completes admission and publication. The native held-generation exit oracle expires while the leaf is still live. |
| PC-21 | G-21, D-2 pre-spawn refusal remains authoritative | Separate variants on `Card1653SocketDirTests.Unsafe_directory_fails_the_launch_before_spawn` and `Card1653SocketDirTests.Unresolvable_socket_dir_setting_fails_the_launch_closed`. Launch the cooperating fixture before each directory refusal. The settled launcher-entry record has one entry. |
| PC-22 | G-22, Atomic design recovers after cancellation or disconnect | `Card1653FreshLaunchIdentityTests.Abandoned_pid_publication_releases_the_child`. Separately suppress the cancel release before admission or disconnect recovery after admission, holding other release triggers. The original-generation bounded exit assertion fails. |
| PC-23 | G-23, D-3 recovery after committed publish and failed stdout | `Card1653FreshLaunchIdentityTests.Abandoned_pid_publication_releases_the_child`, stdout-failure variant. Return on the injected post-commit output fault before stopping the holder. The committed marker is present but the original child-exit/join assertion fails. |

Guards 13, mapped 13, missing 0, duplicate PC maps 0. The recipes describe
17 variants. Two real predecessor failures in CP-7 qualify R-7 and R-8.
This dispatch ran zero source mutation cycles.

#### Out of scope

The two C1653 classes are the ordinary slice. Real-host DTO PID cleanup,
remaining Git holders, manifest and transcript paths are separate work.
The shell fixture has no Windows twin. Both classes already carry native
Linux restrictions. Code
qualifies the Linux apphost naming, native exact rename and actual owner
backend. No Windows run or PowerShell 5.1 script change is required for this
slice. Restart designation is none.

#### Existing tests affected

The two C1653 classes retain their existing peer and no-spawn assertions.
No CARD-1782 migration, public DTO/route, operation label, remote script
function or statement-budget class is affected.

#### Code handoff

Use the S3 fake-host fix design and the witness commit identified below.
Stage the fixture-only named Linux apphost and dependency closure despite
`UseAppHost=false`, preserving the runner's real process-name check and
redirected child stdio. Drive the actual intermediary from both migrated
consumers. Rebind the three publication tests to the native launcher,
including the real parent join oracle and pre-commit held snapshot. Add the
two existing-destination cases, one concurrent winner case and three
abandonment cases named above. Bind P4 in the existing tests while retaining
the real refusal exit before fixture cleanup. Remove the fake-host
`KillPidFile` path. The marker remains diagnostic and both consumers retain
the original owner. Keep exit evidence available after the owner releases
its termination handle. Report exact CP-8 TRX
membership (14 fresh-launch, 29 socket after Round 2), build/source provenance, native
backend, and direct join and recovery evidence. CP-7 is predecessor evidence.
Use the single-row launcher with the committed Code SHA while the
current-assignment route still returns HTTP 422. Review gets the bound PC
recipes and ordinary green receipt. The Code command below runs after
committing the repair and expanded witnesses.

```sh
scripts/antiphon checkpoints row --name CP-8 --project tests/Antiphon.SessionRunner.Tests \
  --output-path bin-c2295-pty/ \
  --filter '/*/Antiphon.SessionRunner.Tests/(Card1653FreshLaunchIdentityTests*)|(Card1653SocketDirTests*)/*' \
  --min-executed 49 --expect Card1653FreshLaunchIdentityTests,Card1653SocketDirTests \
  --results-root .antiphon/c2295-fake-host-code \
  --expected-source-sha "$(git rev-parse HEAD)" --slot-wait-minutes 5
```

#### Cost

CP-7 ran once at witness commit `1dbe142a230fd13242a1ef6aee16ca65fce22f7a`
on server2 (Debian 12, Linux 4.15 x64, 24 reported CPUs, .NET SDK
10.0.404). The source-bound row `CP-7-20261206-062101-5915` took 103.03 s
from row start, with slot granted at 0 s wait and 6 MSBuild nodes.
MSBuild reported 64.12 s including its inner native host build, host startup
3.98 s, case execution 2.28 s, test-host teardown 0.38 s and total test host
6.64 s. The 32.27 s difference between row wall and MSBuild plus host is
driver overhead and other uninstrumented time. The separately printed
checkpoint-tool bootstrap was 39 s. The six per-case TRX durations sum to
2.229 s (max 0.921 s). The missing-parent, empty-directory and healthy
publication cases took 0.320 s, 0.237 s and 0.239 s. Launch, publication and
holder stop/join subphases are unknown. No database, web host or live provider
starts in this row.

CP-7 recorded 6 executed, 4 passed, 2 failed and 0 skipped. The predecessor
reported `the owned child survived` with exit 0 and PID output for an
absent marker parent (`Directory nonexistent`). An empty marker directory
also gave exit 0, a PID line and `childAlive=True` with `Is a directory`.
This source uses unchecked shell redirection. The directory-as-container
`mv` result is evidence from the earlier reviewed revision. The happy
case and the three existing peer-refusal cases passed. Retain the red TRX
and receipt at `.antiphon/c2295-fake-host-red/CP-7-20261206-062101-5915/`.

- Ordinary estimated V/R floor is 9 min across the two exact selectors
  (4 min historical CP-7, 5 min Code CP-8). These are provisional single
  sample bounds, with twice the measured CP-7 wall rounded to 4 min.
  CP-8 allows 150 s before doubling for the native helper staging and
  the enlarged roster. A representative repaired p95 is still owed.
  Keep the five-second invoking launch budget, the landed two-second holder
  admission/cleanup bounds and the existing ten-second class watchdog until
  repaired measurements are available. The selected Code plan derives a
  30 min execution allowance and 15 min row watchdog. The direct launcher's
  slot wait cap is 5 min, separately from execution. Preserve the product
  readiness deadline.
- Mutation stage cost charged by policy for this dispatch and ordinary Code
  is 0 min. For a later commissioned run, 17 variants on the exact methods
  above at 0.2 min per execution and two executions per variant give a
  6.8 min test floor. Allow 34 incremental builds at 1.25 min and 0.5 min
  per apply/restore pair, for 57.8 min estimated for the optional cycles.
  These estimates exclude build-slot admission and need first-cycle
  recalibration. Decode evidence per test method, never per full class.
- Combined ordinary estimate is 9 min including its row builds. The measured
  0.65 min one-time tool bootstrap brings it to 9.65 min when needed.
  A separately commissioned full PC pack would raise that to 67.45 min.
  CP-8 folds the draft publish-matrix row into the same native repaired
  build, removing one separate build and its draft 7 min row budget.

#### TestDesign census and roster evidence

All four requested guards passed on
`1ade2ad5713e10ed149c77b2fb76f619bbabcf5e`. One slot-held native-output
build of `Antiphon.Tests` built both census hosts in 397.80 s. The
`Antiphon.Tests` driver took 115.32 s for three passes and the
`Antiphon.Tests.Invariants` driver took 11.36 s for one pass. All three
leases were granted at 0 s wait. These guard drivers were requested for
TestDesign and are outside CP-8. TRX case durations were:

| Exact method | Result and case duration |
|---|---|
| `TestLaneCategoryGuardTests.every_test_class_is_tagged_unit_xor_integration` | pass, 33.466 s |
| `PlanCheckpointClassSelectionGuardTests.Plan_checkpoint_rows_select_declared_test_classes_or_are_retired` | pass, 13.379 s |
| `PlanCheckpointClassSelectionGuardTests.C2082_Repository_readers_belong_to_the_invariant_namespace` | pass, 106.325 s |
| `TestFixtureCleanupGuardTests.Git_fixtures_use_read_only_safe_directory_cleanup` | pass, 7.502 s |

The requested census work measured 524.48 s including its shared build.
TestDesign measured 666.51 s total across the census, predecessor row and
tool bootstrap. The native probe on the fixture's temporary filesystem
published to an absent path and got `EEXIST` for an empty-directory
collision while preserving both entries. A self-only `pidfd_open` probe
returned `ENOSYS`, so the witness used the S1 procfs/control backend.
The guard TRX, logs and native probe are under
`.antiphon/c2295-fake-host-guards/`.

`refresh-nightly-class-costs` and `export-expected-duration-roster` pinned
the Linux predecessor sample at six nodes and 2.2 s in the ignored
`.antiphon/c2295-fake-host-red/` evidence root. The canonical 774-class
Windows projection exported byte-for-byte. The canonical cost file has no
entry for either Linux-only class. Its owner tool cannot add a Linux sample
to that Windows ledger without a canonical row. The repaired class
measurements remain due from CP-8.

## Slices

Each Code slice lands with its own direct witness and compatible tests. S1
can land first and addresses the reported Git bug on its own. S2 and S3 can
land independently after S1. S4 can land independently at any point. S5
uses the shared snapshot reader from S4 and can land after it. Only affected
methods and classes below enter Code verification. The existing
[impacted-classes table](../../testing-and-build.md#impacted-classes-card-1782)
has no mandatory migration, public DTO/route, operation-label, remote
script-function or statement-budget row for these test-only changes.

1. **S1 — C1076 pre-push holder and the common owner.** Add the shared owner
   source, apphost holder mode (`tests/Antiphon.CustodyTestChild/Program.cs`
   and a focused companion file), and
   `tests/Antiphon.Tests/TestHelpers/OwnedFixtureProcessTests.cs`. Wire
   `tests/Antiphon.Tests/Antiphon.Tests.csproj` through its existing
   `custody-child` staging. In `LandingGitTests.cs` make the real hook launch
   a cooperating leaf in its normal descendant path with inherited redirected
   streams, including Git-for-Windows. Start listening before starting the
   push. Require evidence of the admitted leaf or fail the fixture. Check
   `git_timeout`, teardown and journal clearance before the successful push.
   Avoid assuming a sleeper's shell and pipe holder are the same process.
   Preserve the original budget. Keep the apphost one-shot and free of extra
   per-test shell/process polling commands. On Linux the Git hook can use
   the staged DLL via the resolved `dotnet` host because Git places no
   requirement on the leaf's image name. Use the staged Windows apphost
   for the Git-for-Windows hook.
2. **S2 — remaining LandingGit holders.** Migrate all remaining callers of
   `KillHolder` in `LandingGitTests.cs`, then delete the helper. Move the registration to the acquired process on the detached,
   normal-exit, update-ref and parent-death paths. Put it on the root before
   closing output streams in the living-root case. In the late-holder case,
   bind the root and leaf separately and feed their frozen identities into
   the injected snapshot and wait callback. For the outside holder, bind
   the child in `OutsideHolderGit.StartProcess`, retain its identity for the
   synthetic environment classifiers and use the ready event only once its
   redirected descriptors are open. Begin cleanup custody before any setup
   assertion that can throw so a partially initialized test releases what
   it has already started. Keep the ownership marker and recovery outcomes.
3. **S3 — fake host publication and consumers.** In
   `tests/Antiphon.SessionRunner.Tests/PtyHostFakeHost.cs`, stage a launcher
   using the existing `custody-child` apphost and deps closure. The build
   already stages the helper payload in
   `Antiphon.SessionRunner.Tests.csproj`. Its Linux checkpoint defaults to
   `UseAppHost=false`. Extend helper-only staging with the existing native
   PtyHost staging pattern so the named Linux apphost and its matching
   runtime files are available under an isolated path. Keep the executable identity that
   the runner's ordinary refusal cleanup recognizes and redirect the leaf's
   inherited stdio before publication. The launcher retains its direct
   child for joining; the fixture owner is the only termination requester.
   Link the shared ownership and path files and add the publish subcommand
   to the fixture apphost. Pass the same owner through
   `Card1653FreshLaunchIdentityTests.cs` and `Card1653SocketDirTests.cs`.
   Keep their peer and no-spawn assertions. Observe actual runner-triggered
   exit before test-owned cleanup can mask a failure. Add
   `Pid_publication_fails_for_an_empty_directory` to the fresh-launch class
   against the actual intermediary. Use the prior witness's known fixture
   root, but require no PID line, unchanged directory and joined child
   within the deadline. Remove `KillPidFile`. Preserve the existing Linux
   class restrictions.
4. **S4 — manifest snapshot.** Use the shared read/write/delete open in
   `tests/Antiphon.Tests/TestHelpers/TestOwnedPtyHost.cs` and retain its
   synchronous read seam and total settle behavior. Extract the synchronous
   snapshot entry point from the same open policy in `LiveFixtureText.cs`
   so the synchronous path has no async block. If the TUI project lacks a
   reference to the shared helper, link `LiveFixtureText.cs` into its
   project as the SessionRunner, LiveClaude and Codex projects do. Add the
   four reader cases to
   `tests/Antiphon.Tests.Tui/Agents/TestOwnedPtyHostIdentityTests.cs`.
5. **S5 — live Claude transcript snapshot.** Extract the canary's existing
   `ReadTypes` into
   `tests/Antiphon.LiveClaude.Tests/ClaudeStartupTranscriptReader.cs` and
   link that file into `Antiphon.Tests.csproj` for the synthetic cases in
   `tests/Antiphon.Tests/TestHelpers/ClaudeStartupTranscriptReaderTests.cs`.
   Use the same shared complete-record splitter for sync and async snapshots
   and drive the extraction through the canary's existing prompt and
   settings readers. The aggregate build already compiles and stages the
   LiveClaude project. Keep its admitted roster, PTY lifecycle, and shared
   startup control intact. No provider session needed for Code.

### Checkpoint placement

The build project and exact selection are part of each row. Min is the expected
executed count at plan time. TestDesign must pin the final roster and measured
budget. TUnit prefix OR operands below have been checked against the pinned
roster, including the C1076/C448 method prefixes and the C1653 class names.
Use the fresh TRX to confirm membership and reject any unexpected suffix
match. Normal Code admission uses one isolated build per row, the checkpoint
runner with `--expected-source-sha` set to committed HEAD, and the named OS
when it matters. Wait through exit 75 for the terminal result. Use the effective
fleet defaults and omit host pinning. The runner defaults and catalogue were
read during planning and showed eligible Linux and Windows lanes. Keep the
Linux and Windows build-and-run groups separately bound. Choose the portable
lane through defaults. Run no neighboring class or release guard. The importer
accepts one table with a fixed header, so each slice's red and green groups
appear in that table and their lanes are mapped here.

| Slice | Red lane | Green lane |
|---|---|---|
| S1 | CP-1 native Linux | CP-2, CP-3 native Linux with pidfd, CP-14 native Linux without pidfd, CP-4 native Windows |
| S2 in this plan, remaining Git holders | Pending CP-5 | Pending CP-6 |
| S3 in this plan, fake host (dispatch S2) | CP-7 native Linux | CP-8 native Linux |
| S4, manifest | Pending CP-10 | Pending CP-11 |
| S5, transcript | Pending CP-12 | Pending CP-13 |

Select the applicable row IDs with `--rows`.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-1 | S1 witness | `tests/Antiphon.Tests -> bin-c2295-git-red/` | git-witness | `/*/*/OwnedFixtureProcessTests/Spawn_and_cleanup_follow_the_owned_generation` | R-1 and live-holder control | 2 executed, G1 fails on replacement signal, live-holder control passes | 2 | 13 | true | |
| CP-2 | S1 repair | `tests/Antiphon.Tests -> bin-c2295-git-linux/` | git-linux | `/*/*/OwnedFixtureProcessTests/Spawn_and_cleanup_follow_the_owned_generation` | V-1, R-1–R-6 | 6 passed, 0 failed or skipped | 6 | 13 | true | |
| CP-3 | S1 repair | CP-2 | hook-linux | `/*/*/LandingGitTests/C1076_RunOptionsBudgetKillsASlowPushAndClearsItsJournal` | V-2 | 1 passed, 0 failed or skipped | 1 | 1 | true | ANTIPHON_C2295_EXPECT_HOLDER_BACKEND=linux-pidfd |
| CP-4 | S1 repair | `tests/Antiphon.Tests -> bin-c2295-hook-win/` | hook-windows | `/*/*/LandingGitTests/C1076_RunOptionsBudgetKillsASlowPushAndClearsItsJournal` | V-3 | 1 passed, 0 failed or skipped | 1 | 10 | true | |
| CP-7 | Fake-host witness | `tests/Antiphon.SessionRunner.Tests -> bin-c2295-pty-red/` | fake-host-witness | `/*/Antiphon.SessionRunner.Tests/Card1653FreshLaunchIdentityTests/*` | V-4 predecessor, R-7, R-8 | 6 executed, 4 passed, 2 failed on child survival, 0 skipped | 6 | 4 | true | |
| CP-8 | Fake-host repair | `tests/Antiphon.SessionRunner.Tests -> bin-c2295-pty/` | fake-host | `/*/Antiphon.SessionRunner.Tests/(Card1653FreshLaunchIdentityTests*)\|(Card1653SocketDirTests*)/*` | V-4–V-6, R-7–R-18 | 19 fresh-launch and 30 socket cases passed, 0 failed or skipped | 49 | 5 | true | |
| CP-14 | S1 repair | CP-2 | hook-linux-fallback | `/*/*/LandingGitTests/C1076_RunOptionsBudgetKillsASlowPushAndClearsItsJournal` | V-2 fallback | 1 passed on Linux without pidfd, 0 failed or skipped | 1 | 1 | true | ANTIPHON_C2295_EXPECT_HOLDER_BACKEND=linux-procfs/control |

CP-4 needs its own Windows build. The table importer reports an advisory
duplicate-build warning because CP-2 has the same project and commit group.
Build reuse is valid within the CP-2 and CP-3 native Linux run.

Existing `ParallelLimiter<ProcessSpawnLimit>` coverage stays assembly-local.
The real Git class keeps its `GitProcessSpawnLimit`. The process-starting
matrix uses the project-local process limiter. Keep these rows, and any
`Antiphon.Agents.Pty.Tests` or FakeClaude run, sequential on a shared host.

### Pending checkpoints outside this dispatch

The dispatch labels the fake-host scope S2. The fix design calls this scope
S3. CP-7 and CP-8 retain their original plan IDs. Remaining Git holders,
manifest, and transcript each need dedicated witnesses and executable rows.
Repository census coverage runs in the rc invariant chunks.

- Pending CP-5 and CP-6 cover the C1076 detached-pipe witness (1 case) and
  the changed C1076/C448 methods (12 cases). The previous Linux estimates
  were 7 and 9 min. CP-5 selects
  `C1076_BudgetKillDoesNotWaitOutADetachedPipeHolder`. CP-6 also includes
  `C1076_NormalExitWaitsForADetachedPipeHolderPastTheBudget`,
  `C1076_UpdateRefsCancellationKeepsJournalUntilStdoutHolderExits`,
  `C1076_StrangerPipeHolderDoesNotKeepTheJournal`,
  `C1076_OwnedPipeHolderOutsideTheTreeKeepsTheJournal`,
  `C1076_UnreadableEnvironOfALaterProcessKeepsTheJournal`,
  `C1076_UnreadableEnvironOfAnEarlierProcessDoesNotKeepTheJournal`,
  `C1076_LateJobAssignmentWithNoMembersKeepsTheJournal`,
  `C1076_JobAssignedBeforeSpawnWithNoMembersReleasesTheJournal`,
  `C448_ParentDeathGrandchildDoesNotKeepTheJournal`,
  `C448_JournalStaysWhileTheRootLives` and
  `C448_LateInTreeHolderIsKilledAndTheJournalIsRemoved` in `LandingGitTests`.
- Draft CP-9 selected the P1–P5 additions to the separate ownership matrix.
  CP-8 places those publication cuts in the Linux fake-host test assembly
  and shares its repaired build. G1–G6 retain their landed coverage in CP-2.
- Pending CP-10 and CP-11 cover the manifest replacement cut (4 cases)
  and `TestOwnedPtyHostPolicyTests` (36 cases). The previous native
  Windows estimates were 5 min each.
- Pending CP-12 and CP-13 cover the transcript fragment cut (4 cases)
  and `ClaudeStartupTranscriptReaderTests` (4 cases). The previous portable
  estimates were 7 min each. Bind the selectors once that class exists.

## Performance budget

S1 TestDesign measured the exact predecessor tests and named census methods.
Ordinary implementation tests select the direct rows above. The test-side
dependency graph is `Antiphon.Tests` → server Git and
staged CustodyTestChild/LiveClaude, `Antiphon.SessionRunner.Tests` → runner,
PtyHost launcher and staged CustodyTestChild, and `Antiphon.Tests.Tui` →
linked teardown support. This covers the Git, shared PTY runner and Claude
startup reader categories. The checkpoint builds compile those dependency
closures and rc covers the wider existing roster.

| Work | Provisional body and setup budget | Row and slice wall estimate excluding admission |
|---|---|---|
| Git ownership matrix and real push | Two predecessor cuts sum to 0.137 s. Linux C1076 took 2.402 s with a 2.179 s timed push. Historical Windows C1076 took 11 s with a 4.12 s push including kill/drain. The new hook admission must occur within the existing 2 s budget. | 13 + 13 + 1 min Linux split across predecessor and repair. 10 min Windows on its own lane. All estimates remain provisional. |
| Other LandingGit holders | One scratch repo per real fixture, ordinarily one shell and one designated leaf per stand-in, plus existing Git invocations. Share immutable Git template/staged apphost per build. Existing detached holders include deliberate waits. Provisional estimate 90 s aggregate for 12 selected methods. | 7 min red and 9 min green, 16 min total. |
| Fake hosts and publish matrix | Reuse staged assets and copy once per isolated root. Each real invocation starts one intermediary and one leaf. Use barriers with the leaf lifetime as a safety cap. The 40-case CP-8 includes the native publication cuts and both migrated consumers. | 4 min red and 5 min green, 9 min total. The draft 7 min publish-matrix build was folded into CP-8. |
| Manifest and transcript | File setup/read/parse/teardown under 1 s per new case, supplied through memory or a private temp root. No real host or provider start in either new reader witness. | 5 + 5 min S4, 7 + 7 min S5. |

Sources are the [C448/C1076 Windows group-111 investigation](../../investigations/2026-10-30-c448-lease-child-record-debug.md#refinement-qualification-group-111),
the [loaded native Linux C1653 timing](2026-11-03-card-1653-S2-test-design.md#performance-budget)
(S1 referenced p95 2.78 s, build p95 135 s), and the measured 288 s
`LandingGitTests` class aggregate in
[`expected-duration-roster.json`](../../../tests/Shared/expected-duration-roster.json).
The last entry lacks host, OS and run identity. The Git Windows point is one
historical datapoint, and the C1653 measurements predate this fixture.
There is no comparable measured p95 for the proposed changes. CARD-2295
owns the provisional estimates and collection: collect per-phase samples
during the first ordinary red/green receipts, then update p95 from the next
comparable affected rc receipts (up to three cuts initially). Keep sample
size, source SHA, host/platform, run ID and load. Apply approximately twice
the measured p95 to new per-operation, per-test and per-row execution limits.
Avoid extending a product deadline to get a fixture green. Label any
remaining small sample provisional and record any exception with its
measurement and tracking card.

Record build, slot admission, discovery and row execution separately.
Provisional requested admission cap is 5 min per build/row driver,
independent of execution. Initial new operation bounds are 1 s for the
in-process parser witnesses, the existing invoking test's remaining
readiness window for a child handshake (up to 2 s for C1076 and the
existing 5 s C1653 readiness window for fake launch), and 2 s for stop/wait
after cancellation, to be refined from native data. A C1076 child that never
registers must fail the fixture even if the push times out as expected.
Keep native runtime, product timeout, and ordinary wait/stop semantics.
Size the first row watchdogs from the isolated build and per-row estimates
plus actual checkpoint-tool floors. TestDesign must report the effective
finite bounds and use a split dispatch when aggregate budget derivation
exceeds the standard. Capture fixture preparation, child launch, admission,
readiness, IO snapshot/publish, body, stop/exit, and teardown through existing
timing and TRX. There is no container startup, database migration,
seed/clone/snapshot or web-host startup for these selections. Report an
unavailable phase as unknown and any unattributed time as remainder.
Fresh child identity per true launch is required by the behavior under test.

### S1 performance evidence

TestDesign measured the predecessor on server2, Linux x86-64, kernel
`4.15.0-213-generic`, .NET SDK `10.0.404`, Git `2.47.3`, source
`42282645ab2134d6242e18aa6c9e7fc9baa97f03`. Run ID
`card-2295-testdesign-42282645`. Build admission was 0 s with six MSBuild
nodes. Host load near build start was 35.88/30.95/25.41 (1/5/15 min,
24 reported CPUs). The single native-output build took 349.5 s including
its launcher. It built both test assemblies used below. Each no-build
driver used a slot and had 0 s of observed queue wait.

| Direct TestDesign selection | Executed / passed / failed / skipped | Measured driver wall and case/phase evidence |
|---|---:|---|
| CP-1 exact witness method, Unit | 2 / 1 / 1 / 0 | 12.803 s wall, TUnit 7.096 s. Live control 0.027 s, replacement arm 0.111 s. Fake table starts zero processes. |
| CP-3 exact C1076 method at predecessor, Integration | 1 / 1 / 0 / 0 | 10.633 s wall, TUnit 7.565 s, TRX case 2.402 s. Discovery 2.379 s, scratch-repo creation 0.103 s and disposal 0.004 s. Timed push 2.179 s, with the pre-push hook start confirmed in Git Trace2. The run recorded 14 top-level Git starts. |
| `TestLaneCategoryGuardTests.every_test_class_is_tagged_unit_xor_integration` | 1 / 1 / 0 / 0 | 30.646 s wall. |
| `PlanCheckpointClassSelectionGuardTests.Plan_checkpoint_rows_select_declared_test_classes_or_are_retired` | 1 / 0 / 1 / 0 | 28.987 s wall. Only CP-12 and CP-13 lacked the future S5 class `ClaudeStartupTranscriptReaderTests`. |
| `TestFixtureCleanupGuardTests.Git_fixtures_use_read_only_safe_directory_cleanup` (in `Antiphon.Tests.Invariants`) | 1 / 1 / 0 / 0 | 12.821 s wall. |
| Exact class-selection guard against Plan base `1bceafa374d4b0609e30be0db39ea2eb57562d55` | 1 / 0 / 1 / 0 | 15.136 s wall. The source census on an archive of the base reproduced CP-12 and CP-13 and also reported CP-1, CP-2 and CP-9. The guard body was unchanged and used the already-built host. |

The predecessor witness called the existing PID-file decision through an
injected lookup. The assertion reported
`cleanup killed the unrelated process ProcessIdentity { Pid = 123, StartTime = 200 } after the push timed out`.
The live control passed with exactly one signal to start time 100.
CP-1 is historical predecessor evidence. Code runs CP-2 through CP-4 on
the repaired source. It binds G1 through G6 to the actual owner with
ordered native-backend doubles and verifies each affected branch.
The S5 guard failure already exists in the Plan base. S1 defers CP-12 and
CP-13 to the separate S5 table until S5 adds their class.

The TRX and timing evidence are under `.antiphon/c2295-testdesign/`.
Per-case discovery for the fake test and fixture-only handoff, stop and
join phases are unknown on this run. Treat uninstrumented elapsed time
as remainder. These buckets need no database, container, web host, schema
migration or provider session. Code should record the hook, hello, bind,
budget expiry, exit, journal clear and second push separately. Measure
delivery of the fresh challenge within the budget on both native OSes.

The owner commands `refresh-nightly-class-costs` and
`export-expected-duration-roster` generated the local Linux price and
duration projection from the two method TRX files. They pinned two witness
nodes at 0.1 s total and one C1076 sample at 2.4 s. These are TRX result
duration sums rounded by the owner tool. The C1076 sample covers one
method, and the six-case repaired matrix still needs its own TRX. The
canonical Windows projection reproduced byte-for-byte at 774 classes.
The refresher can add a new canonical class from a Windows TRX. From
Linux it can only attach an alternate sample to a class with a Windows
row already present. Collect a native Windows matrix TRX in qualification
before refreshing the canonical pair. The isolated Linux sample is
sufficient for the provisional S1 checkpoint costs.

On this runner a self-only capability probe returned `ENOSYS` from
`pidfd_open`. On its test temp filesystem,
`renameat2(RENAME_NOREPLACE)` published to an absent basename and refused
an existing empty directory with `EEXIST` while preserving both entries.
CP-3 needs a Linux runner with `pidfd_open`, `pidfd_send_signal` and a
pollable exit handle, and the repaired path must verify them there.
S3 also needs the rename probe on the filesystem it actually uses. The
Windows CP-4 still needs a native build and real Git-for-Windows run
showing the staged apphost was admitted before the two-second budget and
retained the redirected pipe shape. Observe exit through its original
process handle before journal clearance and the successful retry.
Review the per-phase Windows receipt before using it as a timing sample.

CP-1 and CP-2 provisionally allow 13 min each including build, about twice
the one loaded Linux build plus witness launch. CP-3 uses CP-2's Linux
build and allows 1 min for the extra driver, based on the 10.633 s
predecessor run. CP-4 keeps the provisional 10 min Windows build-and-run
estimate until comparable native evidence is available. The existing
60 s C1076 method timeout is a predecessor watchdog. Retain it for the
first native receipts and revisit under CARD-2295 after up to three
comparable cuts. The two-second product budget stays fixed.
The importer derives execution allowances of 36 min for CP-1, 38 min for
CP-2 plus CP-3, and 30 min for CP-4. Row watchdogs are 39, 39, 15 and
30 min respectively. The default 45 min slot allowance applies per
acquisition for a Markdown plan. Direct TestDesign test drivers used a
5 min slot allowance. Keep CP-1 and the two repaired lanes as separate
runs for both source binding and the ordinary performance budget.

### Cost

- **Ordinary V/R floor.** CP-1 exact ownership method 13 min (historical),
  CP-2 same exact method 13 min, CP-3 and CP-4 exact C1076 method 1 min
  and 10 min. Total estimated 37 min for S1, of which 24 min is repaired
  Code verification. TestDesign's shared build plus its two witness
  drivers measured 372.9 s. The three guard drivers and base replay add
  87.6 s of measured wall, excluding archive and evidence processing.
- **Mutation floor.** PC-1 through PC-9 have 17 variants on the exact
  CP-2 method. Allow 0.25 min per method execution and two executions
  per variant. PC-10 has one variant on the exact CP-3 method, allowing
  0.5 min per execution. Test execution floor is 9.5 min. Budget
  108 min for 36 provisional incremental builds at 3 min each,
  9 min for applying/restoring the changes and 1 min for evidence and
  reporting. Total estimated Mutation cost is 127.5 min, excluding slot
  admission. Measure the first red/restore/green cycle and recalibrate
  before grouping cycles. Each batch should stay under the 30 min
  ordinary-run cap. Keep controls sharing the same method sequential.
- **Combined estimated floor.** 151.5 min after the historical witness,
  or 164.5 min including the historical row. CP-3's reuse removes one
  isolated Linux build (349.5 s measured once) and approximately 12 min
  from the rounded ordinary row estimates. There are no charged
  product-stack setup phases.

Keep fresh TRX, expected membership, checkpoint report and phase evidence
under the default ignored results root. Report counts and the commit bound
to each receipt. Under the
[performance standards](../../testing-and-build.md#performance-standards),
any projected or observed selection, row, batch or run above 30 minutes
goes to Debug with the selection, timing, SHA and host/load. Split by lane
and slice. Ordinary Code rows and Review stay narrow.

## Migration, compatibility and activation

| Slices | Compatibility and restart |
|---|---|
| S1–S2 | Test-only startup control exchange and test fixture binary. Keep the legacy hook fixture format within an already running test. Fresh runs use new temporary directories. No service restart or schema/API change. |
| S3 | Fixture-only control handshake and exact-path marker; production intermediary stdout stays a single integer on success. Existing running tests finish with their own launcher and read paths. No service restart or protocol migration. |
| S4–S5 | Read-only fixture snapshot behavior. Each running test continues with the assembly it already loaded. No service restart, schema/API change or data backfill. |

No Antiphon session starts or changes its obligation to wait for input in this
work. The fixture handshake is bounded. Its owning test admits or aborts it,
and disconnect or the applicable startup deadline releases an unadmitted
leaf. Product sessions already in flight are outside this activation.

## Risks and outstanding decisions

- Prove the Windows hook apphost keeps the real Git-for-Windows descendant
  and redirected-pipe shape inside the existing two-second product budget.
  Prove the Linux host name and runtime refusal checks still recognize the
  fake leaf. If those shapes cannot be reproduced with the staged apphost,
  report launch/handshake and process-topology evidence to the orchestrator
  for a fixture implementation decision. Substituting an easier test or
  widening the product budget needs the orchestrator's decision.
- CP-3 requires native Linux pidfd support. CP-14 exercises the cooperative
  procfs and control-connection fallback on Linux without pidfd. S3 still
  requires the exact no-replace rename probe on its fixture filesystem.
- CARD-2295 retains the broad output-path invariant (including the proposed
  synthetic `File.ReadAllText` guard witness), unclassified reader inventory,
  and migrations of FakeClaude, FakeGrok, CrashWorker and other spawn families.
  The real-host DTO fallback in C1653 and wider `TestOwnedPtyHost` adoption
  authority also stay there. The orchestrator decides whether to commission
  that wider guard and custody migration after this parked teardown slice.
  Production Git process ownership, PTY protocol, recovery policy and
  qualification infrastructure are outside this plan.
