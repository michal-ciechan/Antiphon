# CARD-2626 plan: the runner's session-stop release leaves childless PtyHosts, and Review scratch dirties its slot

Task a4cc7cc1 (Plan), base `fabd6746225c54fb2d741a899ebbeb3f4a00d115` (origin/master when this plan was written; the only later
master commit, `0b45743036`, changes docs only). Lane: server2 (Linux). `GET /api/runner-defaults` reports
`globalRunnerId=server2`, so `--runner` and `--platform` are omitted. KISS (CARD-2590): one Code slice.

## Outcome of the recheck

The card describes three symptoms. Current master already fixes one of them, and the other two remain:

| # | Symptom (card) | State on master `fabd674622` | This plan |
|---|---|---|---|
| A | A launch fails with "In-flight request limit reached". The PtyHost and its claude child stay in the slot, and the slot opens a custody/lingering quarantine | **Fixed on master** by CARD-2584 (`775aa7a660` fix, `482d570753` witness) and CARD-2618 (`8fb23c7148` bounded retry). Production is still on `rc/2026-12-17` @ `8f8c2f3ad` (`GET /api/version`, checked 2026-12-20 02:10Z), which has no CARD-2584 commit. Every incident on 2026-12-19 (eight or more) ran on that rc | No code. Porting to rc is human-only (D-1) |
| B | Review scratch under `.antiphon/review/**` is untracked and makes the slot's `git status` non-empty | **Open.** `.gitignore:61-63` ignores `.antiphon/*` but un-ignores `.antiphon/review/` (the tracked review layer, GitHub #154). Settle-time `DirtAsync` (`RunnerWorkspaceSlotPool.cs:647-650`) then quarantines the slot as custody/**dirty**. The brief's "custody/lingering" is wrong for this symptom | S1 (instruction line, D-4) |
| C | 101 childless detached PtyHosts build up in the runner container | **Open, root cause found (below), same code on master and rc.** At 02:05Z on 2026-12-20 this container had 110 detached hosts: 103 childless, 7.0 GiB RSS, oldest 24.1 h | S1 (runner fix, D-2) |

Symptom C does not open quarantines: those hosts run with cwd `/app`, and their child has exited. It costs memory and pids
(availability). It is in scope because the brief names it.

## Root cause

### C: the session-stop release disposes the runner session before the exit ack is sent (verified live and in code)

Live evidence, read-only, from the server2 runner container on 2026-12-20 at about 02:05Z:

- All 103 childless hosts have the same host-log tail (`/tmp/antiphon-pty-hosts/logs/<session>.log`): `Child exited (code 0,
  signal 9, reason KilledByRequest); lingering for runner ack`, then `Runner disconnected` about 40 ms later, and **no**
  `Host exiting: shutdown ack from runner`.
- All 103 session ids appear in `/state/session-runner/slot-releases.jsonl` with `"reason":"session-stop","killed":true`.
- Only 8 manifests remain in `/tmp/antiphon-pty-hosts/manifests`, so nothing will ever re-adopt these hosts.
- Across all 1,152 host logs that still exist: 621 KilledByRequest exits were acked, 376 ended by `linger TTL expired without
  runner ack` (24 h), and 132 have no ack yet (103 of them still running). All 16 ProcessExited exits were acked.
  So the leak follows a race and is not systematic: about 45% of kills lose it.

Code path (master = rc for these lines):

1. Every server stop of a remote session goes through `PhoneHomeRunnerClient.KillAsync`, which calls `ReleaseSlotAsync(sessionId,
   "session-stop")` (`server/Infrastructure/Agents/SessionRunner/PhoneHomeRunnerClient.cs:833-834`). On the runner this becomes
   `SessionRunnerRuntime.ReleaseSlotUnderGateAsync` (`src/Antiphon.SessionRunner/SessionRunnerRuntime.cs:1664-1695`, with a 5 s
   timeout from `PhoneHomeRuntimeAdapter.cs:192-193`).
2. That method kills the child (`:1667-1681`). The host reports `Exited`, and `RunnerSession.HandleExited` schedules the ack
   asynchronously: `_ = Task.Run(ShutdownHostAsync)` (`SessionRunnerRuntime.RunnerSession.cs:2150`).
3. Without waiting for that ack, the release removes the session (`:1686`), deletes the manifest (`ForgetDurableSession`, `:1688`,
   `:1715-1719`) and calls `session.DisposeAsync()` (`:1694`). `DisposeAsync` sets `_client = null` and disposes the pipe
   (`SessionRunnerRuntime.RunnerSession.cs:2068-2075`). By design it never kills or acks (pty-host split).
4. When the dispose wins, `ShutdownHostAsync` finds `_client` null and returns (`:2266-2268`), or its send fails on the disposed
   pipe and is logged at Debug (`:2276-2281`). The host never gets `Shutdown` (`HostSession.Shutdown`,
   `src/Antiphon.PtyHost/HostSession.cs:499-504`), so it lingers for the full `--linger-hours 24` (`HostSession.cs:633-641`).
   Its manifest is gone, so a runner restart cannot adopt it either.

The fix already exists in the runner as a primitive: `RunnerSession.EnsureExitedHostGoneAsync(bound, ct)`
(`SessionRunnerRuntime.RunnerSession.cs:2174-2213`, CARD-0050) acks first, waits within the bound, and then performs one
verified kill (`KillHostIfStillOurs`, which checks the Linux start time, `:2237-2258`). The relaunch path already uses it
(`SessionRunnerRuntime.cs:739`). The release path does not call it.

### B: Review scratch in the tracked review layer directory

On 2026-12-19, Review 7e92a752 wrote its checkpoint plan extracts and replay output to `.antiphon/review/cp1-replay/`,
`cp1-replay2/`, `r7e92a752-plan.md` and `r7e92a752-receipt-plan.md`. Every other `.antiphon/<x>` path is ignored
(`.gitignore:61`). `.antiphon/review/` is un-ignored on purpose (`.gitignore:62-63`), because the review engine reads an open set of
layer files under it (`ReviewBundle.RepoRoot`, `server/Application/Review/Layers/ReviewBundle.cs:50`: `policy.yaml`, `checks/`,
`prompts/`, `paths/<name>/`, `categorise.json`, `workflow.yaml`, ...). The runner's settled release refuses any untracked path
(`DirtAsync`, `RunnerWorkspaceSlotPool.cs:647-650`), and so does the operator Pushed release (`:1088-1093`, keep-list). This happened
once (quarantine `decce6f7e2e6`). Reviews 1cd8ea55 and 75de633b settled clean in the same window. So the card's "every Review slot"
overstates it: only a Review that picks that directory for its scratch is affected.

### A: why master does not leak (for the record)

`AgentSessionService.CommitLaunchFailureAsync` (`server/Application/Services/AgentSessionService.cs:976-998`) records the
`pending:kill-generation:` intent **before** the first kill RPC. `WorkspaceSlotReleaseStore.SessionHoldsSeatAsync`
(`server/Infrastructure/Data/WorkspaceSlotReleaseStore.cs:103-111`) holds the slot while that intent is pending, and the
runner-slot job retries the kill every 2 min. The witness is `PhoneHomeLaunchTransportTests.C2584_Refused_cleanup_survives_another_refusal_and_releases_the_workspace`.
CARD-2618 then retries the pre-send refusal itself (`AgentSessionService.cs:655`, `PhoneHomeTransportLoss.IsRequestRefusedBeforeSend`).
Brief item (2), "kill the PtyHost child tree on a failed launch", is therefore met on master. Linger starts only after the child
exits (`HostSession.cs:588`), so the linger flag is not what kept claude alive.

## Ground truth: card and brief versus code

| # | Card / brief assumes | Code / evidence | Consequence |
|---|---|---|---|
| G-1 | A failed launch leaves claude alive on master | CARD-2584 durable kill intent plus slot hold; CARD-2618 retry | No master change. D-1 is human-only |
| G-2 | `--linger-hours 24` keeps claude alive | Linger arms only after the child exits (`HostSession.cs:569-588`) | Linger is not the failed-launch cause. It *is* why a childless host survives 24 h (symptom C) |
| G-3 | The 101 childless hosts come from failed launches | All 103 are `session-stop` releases with `KilledByRequest` and no ack: ordinary stops, mostly successful tasks (for example b14666bc Merge Succeeded, c7a98374 Debug Canceled) | Root cause C is the release/ack race, not launch failure |
| G-4 | Review scratch opens custody/**lingering** quarantines | It opens custody/**dirty** (`RunnerWorkspaceSlotPool.cs:649`) | B is a dirt problem, not a holder problem |
| G-5 | Every Review slot is a dirty-quarantine candidate | One incident in the evidence. Reviews that write scratch to any other `.antiphon/<x>` are ignored and clean | Narrow fix: tell Review where scratch goes (D-4) |
| G-6 | The automatic recheck could self-heal lingering rows if ScheduledExecute were on | `scheduled_execution_disabled` (`RunnerWorkspaceSlotPool.cs:1791`). A lingering row with a live holder fails the recheck anyway | Not this card. CARD-2541 item 1 owns activation (D-5) |
| G-7 | Childless hosts hold slots | Their cwd is `/app`, not a slot, and the child has exited | Availability only (memory and pids), not custody |

## Decisions

- **D-1 (human-only, recorded, not planned): port CARD-2584 and CARD-2618 to the production rc, or cut the next rc from master.**
  That is the only change that stops the quarantine stream on server2 (symptom A). Rc publication is the operator's. Until then
  the verified quarantine release by a desktop Custom stays the workaround.
- **D-2 (recommended): the session-stop release acks the exited host before it forgets the session.** In
  `ReleaseSlotUnderGateAsync`, after `ct.ThrowIfCancellationRequested()` (`:1683`) and before `RetainReleasedCheckout`, `TryRemove`,
  `ForgetDurableSession` and `DisposeAsync`, add `if (session is not null && session.VerificationBinding is null) await
  session.EnsureExitedHostGoneAsync(timeout, ct);`. Exit is already verified at that point (`:1678-1680`, or the session entered
  the method exited), so the ack ("fate recorded") is true. The call never throws for non-custody sessions, and its kill
  escalation is identity-checked. Rejected alternatives:
  (a) ack in `RunnerSession.DisposeAsync`: runner shutdown also disposes, and an exited host must then keep lingering so the next
  runner can adopt it and report the exit;
  (b) capture `_client` before `Task.Run` in `HandleExited`: the release still disposes that client underneath the send;
  (c) a shorter `--linger-hours`: this only shrinks the leak, keeps the race, and shortens the legitimate adoption window;
  (d) a sweep that kills manifest-less childless hosts: that would be a second kill authority that guesses ownership
  (`docs/session-runtime-invariants.md:735`: the orphan flag alone never authorizes a kill).
- **D-3 (recommended): no cleanup code for the existing hosts.** Each one exits within 24 h of its child's exit (linger TTL), and
  none holds a slot. After the fix is deployed, no new ones appear. An operator may stop them earlier by hand. No verb is added.
- **D-4 (recommended): one instruction line in `server/Bundles/stage-review.md`, and its cap goes from 2,600 to 2,700.**
  Exact line, appended after the `Use the checkpoint tool ...` line:
  `Scratch (plan extracts, replays, receipts) goes under an ignored .antiphon/<name>/, never .antiphon/review/ (tracked layer).`
  (124 chars. The bundle is 2,581 chars today, so it becomes 2,706. Code may shorten the wording to fit 2,700, but must keep
  both path tokens.) Rejected alternatives:
  (a) exclude `.antiphon/review/**` from the dirty check: untracked review-layer files can be real unpublished work from a Code
  task, and custody must not discard what it cannot prove disposable (data integrity);
  (b) narrow `.gitignore` to an allow-list of layer files: the layer format is open (`ReviewBundle.RepoRoot + "/" + ...`), so a new
  layer file would be silently ignored and never committed;
  (c) role-aware custody (Review leases skip dirt): the runner pool has no task role, and this would widen custody rules;
  (d) do nothing: it costs nothing, but every recurrence needs a desktop Custom to delete files by hand before release.
- **D-5 (recommended): ScheduledExecute on server2 is not changed here.** CARD-2541 item 1 owns that activation (an operator
  setting). It would not have cleared any incident in this card, because each one had a live holder or untracked files.
- **D-6 (default): out of scope.** CARD-2627 and CARD-2623 (probe `scan incomplete` quarantines), CARD-2624 (reset recheck
  linkage), CARD-2509, CARD-2549 and CARD-2628 (slots stuck Releasing or Leasing), and verification-custody sessions in the
  release path (excluded by the `VerificationBinding is null` guard; their own `ObserveCustodyThenShutdownAsync` is unchanged).

## Slices

One Code task: S1 is the red commit, S2 the green commit. Not structural: no new type, project or dependency edge
(`docs/architecture-principles.md` is not engaged). No migration, DTO, route, operation label, remote script function or
statement budget change. No session that waits for input is added or changed, so the CARD-1083 checklist does not apply.

### S1: red (tests plus a test seam, no behaviour change)

- `src/Antiphon.SessionRunner/SessionRunnerRuntime.RunnerSession.cs`: add the test seam `internal Func<Task>? ExitAckForTest { get; set; }`
  and await it inside the `HandleExited` ack task before `ShutdownHostAsync` (`:2150`). Production leaves it null. The real race
  is non-deterministic (it hit 45% live), so a witness can only be red reliably if it holds the exit handler's ack.
- New `tests/Antiphon.SessionRunner.Tests/C2626ReleaseAcksExitedHostTests.cs` (`[NotInParallel("SessionLiveness")]`,
  `[ParallelLimiter<ProcessSpawnLimit>]`, same harness as `RunnerSessionGenerationTests`: a real `SessionRunnerRuntime`, a real PtyHost,
  `TestSessionTeardown.CaptureHost` / `AssertHostGoneAsync` / `KillHost`), with V-1 and V-2.
- `tests/Antiphon.Tests/Application/InstructionBundleTests.cs`: add V-3 `C2626_review_bundle_keeps_scratch_out_of_the_tracked_review_layer`.

Commit and push. Run `CP-1-red` and `CP-2-red` at the S1 commit.

### S2: fix

- `src/Antiphon.SessionRunner/SessionRunnerRuntime.cs` `ReleaseSlotUnderGateAsync`: the D-2 call. Update the method's doc comment
  (`:1641-1647`) to say that the released host is acked (or killed after verification) before the record is dropped.
- `server/Bundles/stage-review.md`: the D-4 line.
- `tests/Antiphon.Tests/Application/InstructionBundleTests.cs` (`each_stage_bundle_is_ascii_and_under_the_size_cap`, `:934`) and
  `tests/Antiphon.Tests/Invariants/ScopedVerificationInstructionTests.cs` (`C487_G141`, `:137`): change the StageReview cap from 2,600
  to 2,700 and add a `CARD-2626` reason to each comment.
- `docs/session-runtime-invariants.md`: one sentence appended to the pty-host split bullet (`:1627`): "A session-stop slot release acks the
  exited host (`EnsureExitedHostGoneAsync`, bounded by the release timeout) before it forgets the session and deletes the manifest.
  Otherwise the host lingers for 24 h with no manifest (CARD-2626)."

Commit and push. Run CP-1 and CP-2.

## Existing tests affected

| Test | Effect | Required |
|---|---|---|
| `InstructionBundleTests.each_stage_bundle_is_ascii_and_under_the_size_cap(stage-review)` | Cap 2,600 to 2,700 | Changed, in CP-2 |
| `ScopedVerificationInstructionTests.C487_G141` | Same cap | Changed, in CP-2 |
| `InstructionBundleTests.the_worst_case_composition_measured_sits_far_under_the_budget` | About 125 more composed chars for Review. The worst case is a larger bundle (stage-test-design, 10,000 cap) | Green, in CP-2 |
| `RunnerCapacityCountTests` (4) | Their releases use stub children (`_hostPid <= 0`), so `EnsureExitedHostGoneAsync` returns at once | Green, in CP-1 |
| `LinuxRunnerCustodyLifecycleTests` | Verification-bound sessions are excluded by the guard | Unaffected |
| `tests/derived-impact-index.json` | A new test file | The land regenerates it (`chore(land)`) |

No CARD-1782 impacted-classes table entry applies: there is no migration, public DTO or route, operation label, remote script
function or statement budget change.

## Verification design

### Proves it works now (red at S1)

- **V-1** `C2626ReleaseAcksExitedHostTests.C2626_session_stop_release_acks_the_host_when_the_exit_handler_ack_is_late`.
  The runtime uses `PtyHostLingerHours = 1`, so the TTL cannot end the host inside the test, and `CpuWatchdogEnabled = false`.
  Start `TestShell.InteractiveArgs` and capture the host. Set `runtime.SessionForTests(id).ExitAckForTest` to wait on a held
  `TaskCompletionSource`. Call `await runtime.ReleaseSlotAsync(id, "session-stop", 5 s, ct)`.
  **Decisive:** `TestSessionTeardown.AssertHostGoneAsync(host, 5 s)` passes, and the host log
  (`<PtyHostLogDir>/<id:N>.log`) contains `Host exiting: shutdown ack from runner`. That second check proves the ack path and rules
  out the kill escalation. **Red today:** the host is still alive after 5 s (it lingers: the release disposed the client while
  the exit handler's ack was held). In `finally`, release the gate and `KillHost(host)` as a best effort.
- **V-2** `C2626_release_after_a_separate_kill_acks_the_exited_host`. Same world and seam, but call
  `runtime.KillAsync(id, 5 s, ct)` first. The session is now exited, so the release skips its own kill (the entry branch
  `session.HasExited`). Then call `ReleaseSlotAsync(id, "session-stop", ...)`. **Decisive:** the host is gone within 5 s, with the ack
  line. **Red today:** the host lingers. This pins the D-2 call's placement outside the `!session.HasExited` block.
- **V-3** `InstructionBundleTests.C2626_review_bundle_keeps_scratch_out_of_the_tracked_review_layer`.
  `InstructionBundles.TextOf(StageReview)` contains `.antiphon/review/` and `ignored .antiphon/<name>/`, and `Compose(AgentTaskRole.Review)`
  contains the same line. **Red today:** the line is absent.

### Guards the regression

- **R-1** `RunnerCapacityCountTests` (4): release still keeps custody when the kill throws or times out, and still forgets an
  adopted dead host. These are green at base (measured, below).
- **R-2** The bundle size and ASCII guard (6 cases), `C487_G141`, and the argv worst-case guard stay green with the new cap.

### Guard inventory and positive controls (post-land Mutation, method-scoped)

| Guard | PC | Mutation | Expected red |
|---|---|---|---|
| G-1 the release acks before forgetting | PC-1 | Delete the D-2 call | V-1 and V-2 (host alive after 5 s) |
| G-2 the ack also covers an already-exited session | PC-2 | Move the D-2 call inside `if (session is not null && !session.HasExited)` | V-2 only |
| G-3 the Review scratch line | PC-3 | Delete the D-4 line from `stage-review.md` | V-3 |

PC-1 and PC-3 touch different files and tests, so they can be batched in one build. PC-2 needs its own build.

### Checkpoints

Lane: server2 (Linux). Two builds, one per test project. The filters were checked against the roster at `fabd674622`: no class
starts with `C2626ReleaseAcksExitedHostTests`, `RunnerCapacityCountTests`, `InstructionBundleTests` or
`ScopedVerificationInstructionTests` followed by more characters, and no method starts with `C487_G141` followed by more
characters. The CP-1 filter matched the 4 R-1 tests at base (C2626 does not exist yet).

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2 | `tests/Antiphon.SessionRunner.Tests -> bin-c2626-runner/` | runner | `/*/*/(C2626ReleaseAcksExitedHostTests*)\|(RunnerCapacityCountTests*)\|(Card1653RefusalRetainsHostTests*)/(C2626_*)\|(C2584_*)\|(Dead_host_adoption*)\|(Release_keeps_custody*)\|(Released_identity_row_relaunch*)` | V-1, V-2, V-4, R-1, R-3 | all 8 (3 C2626 + 4 R-1 + 1 R-3), 0 failed/skipped | 8 | 6 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2626-tests/` | bundles | `/*/*/(InstructionBundleTests*)\|(ScopedVerificationInstructionTests*)\|(TaskPlatformGuidanceTests*)/(each_stage_bundle_is_ascii_and_under_the_size_cap*)\|(C487_G141*)\|(C2626_*)\|(the_worst_case_composition_measured_sits_far_under_the_budget*)\|(Stage_bundles_leave*)\|(Stage_guidance_omits*)\|(Orchestration_guidance_keeps*)\|(Review_guidance_*)` | V-3, R-2, R-4 | all 14 (6 cap cases + C487_G141 + V-3 + argv + 5 TaskPlatformGuidanceTests), 0 failed/skipped | 14 | 18 |

- Red runs (not manifest rows) at the S1 commit, each with its own fresh build:
  `CP-1-red`: expect executed=6, passed=4 (R-1), failed=2 (V-1 and V-2 at `AssertHostGoneAsync`).
  `CP-2-red`: expect executed=9, passed=8, failed=1 (V-3).
  A V-n that is green at S1, or that fails at another line (build, fixture, timeout), is not red evidence.
- Run them with `dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-20-card-2626-release-ack-and-review-scratch-plan.md --expected-source-sha <HEAD>`,
  then `wait` until the exit code is not 75.

## Performance budget

Follows [performance standards](../../testing-and-build.md#performance-standards).

- **Selection:** CP-1 is 2 new and 4 existing tests in `Antiphon.SessionRunner.Tests`. CP-2 is 9 in-process cases in `Antiphon.Tests`.
  No downstream project: `Antiphon.SessionRunner` and `Antiphon.PtyHost` compile into the CP-1 build, and `server/Bundles` into the CP-2 build.
- **Measured on server2 at `fabd674622`** (2026-12-20 about 02:10Z, shared host, load average 29 to 38 on 24 cores):
  `Antiphon.SessionRunner.Tests` build 1 min 59 s (slot held 119 s). For the closest real-PtyHost shape (start, kill, host gone),
  `RunnerSessionGenerationTests` C502_V26 and C502_V27 over 3 runs took 2.7, 18.5 and 2.2 s, and 1.3, 3.2 and 1.4 s
  (run wall 4.8, 22.9 and 4.5 s). The R-1 class took 4/4 in 5.5 s (slot held 10 s).
  The `Antiphon.Tests` build was not measured here. The CARD-2618 TestDesign measured 5 min 47 s on server2 under load.
- **Phases per V-1/V-2 case:** PtyHost spawn and launch 0.3 to 1 s, kill 0.1 to 1 s, ack and host exit under 0.1 s, teardown
  0.1 s. There is no container, database or migration.
- **Shared setup:** none new. Each case gets its own runtime and log root (`TestSessionLogRoot.Create`), as in the existing
  harness.
- **Child processes per test (V-1, V-2):** setup 0; product code 2 (the PtyHost and its `/bin/sh` child); teardown 0, or 1 kill
  when it is needed. On Windows the shell is `cmd.exe` under a ConPTY host, with the same count. Expect 1 to 3 s per case on
  Windows. CP-2 cases start 0 processes.
- **Clock:** no product deadline is faked. The bounds are real time: the 5 s release timeout (product default) and a 5 s
  `AssertHostGoneAsync`. The worst observed shape under load was 18.5 s for two host starts, so one host start plus release is
  about 9 s at p95.
- **Timeouts:** per test `[Timeout(40_000)]` for V-1 and V-2: about 2x the 18.5 s observed worst case, rounded up. CP-1
  `EstimatedMinutes` is 6 (build p95 about 2.5 min plus run about 0.5 min, times 2). CP-2 is 18 (isolated cold build measured 8 min 20 s by TestDesign 76105fe2, p95 about 8.5 min,
  plus run under 0.5 min, times 2). Row deadlines are derived as `max(15, 3*est)`: 18 and 54 min. The run total
  is `max(30, 2*(6+18)+10)` = 58 min. Nothing is expected over 30 min. TestDesign 76105fe2 replaced the CP-2 estimate with this measured
  build time.
- **Recording:** checkpoint `report.json` and TRX go under the run folder (ignored). Code reports per-CP counts.

## Risks

- **Availability (the defect itself):** at 02:05Z on 2026-12-20, 103 lingering hosts held 7.0 GiB RSS in the server2 runner container.
  The stream continues on rc until this lands and a runner image carrying it is rolled. Rolling the image is operator work and
  outside this card.
- **Data integrity (the fix):** the ack is sent only after exit is verified (`HasExited`), and the kill escalation is
  identity-checked (`KillHostIfStillOurs`, which matches the Linux start time). The release has always deleted the manifest at
  this point, so no exit evidence is lost that was not already dropped. Verification-custody sessions are excluded.
- **Availability (the fix):** the release now holds the per-session gate for the ack: normally about 1 ms (the acked logs show
  disconnect and ack in the same millisecond), and at most the 5 s release timeout. The phone-home `ReleaseSlot` request
  deadline is 60 s (`PhoneHomeLiveConnection.cs:433`), and the existing kill is at most 5 s, so the worst case is 10 s, well inside it.
- **Authorization and secrets:** none. No new route, verb, credential or kill authority (D-2d rejected).
- **D-4 is an instruction, not enforcement.** A Review can still write to `.antiphon/review/`. Custody then quarantines it as today
  (fail closed). Nothing is lost, and operators keep the copy-off-then-delete release.

## Follow-ups (not this card)

- F-1: the rc port decision (D-1) belongs on the attention feed for the operator.
- F-2: the Custom holder-stop script's `pipefail` flaw (Custom f71cdb84) lives in desktop evidence scripts, not the repo. It is
  worth a runbook note in `docs/incident-runbook-server2-dispatch.md` if those scripts are reused.

## Open decisions for the caller

1. D-1 (operator): port CARD-2584 and CARD-2618 to the production rc, or cut the next rc. This is the only stop for symptom A.
2. D-2 and D-4 as recommended, or tell TestDesign/Code otherwise.

## Verification design (TestDesign 76105fe2)

Appended by TestDesign task 76105fe2 at red tip `38927e471cd747292e7d7b28283e6a37a30383ed` (tests and seam; this plan section is the next commit). The fix design above is unchanged. The binding checkpoint table is
the plan's `### Checkpoints` above (CP-1 min 6, CP-2 min 9; only CP-2's `EstimatedMinutes` moved from 14 to the measured 18).
All runs below are server2 (Linux), load average 11 to 37 on 24 cores, each build and run through `scripts/antiphon build-slot`.

### Inspection

- Read: `SessionRunnerRuntime.ReleaseSlotUnderGateAsync` (`:1664-1695`), `RunnerSession.HandleExited` (`:2150`), `KillAsync`
  (`:1873-1917`), `EnsureExitedHostGoneAsync` / `ShutdownHostAsync` / `KillHostIfStillOurs`, `DisposeAsync` (`:2068-2075`), runtime
  `KillAsync` (`SessionRunnerRuntime.cs:1040`), `HostSession.Shutdown` (`:499-504`), `PtyHostServer` exit log (`:77`), `HostLog`
  (append per line), `TestSessionTeardown` (`PtyHostLeakSweep.cs`), `RunnerSessionGenerationTests` (nearest fixture),
  `C1677TempFamilyRegistryTests`, `InstructionBundleTests`, `ScopedVerificationInstructionTests.C487_G141`, `PlanTableImporter`.
  Boundaries: runner release -> pty-host ack (V-1, V-2, R-1); review bundle text -> composed Review prompt (V-3, R-2).
- The `:1998` `Task.Run(ShutdownHostAsync)` (ProcessVanished) is a different exit path and is out of scope.

### Delivery inventory

- **Shutdown ack (runner -> pty-host), changed.** Producer: `ReleaseSlotUnderGateAsync` -> `EnsureExitedHostGoneAsync` ->
  `ShutdownHostAsync` -> `PtyHostClient.ShutdownAsync`. Destination: `HostSession.Shutdown` in the session's own host.
  Persistence boundary: the host deletes its manifest, then the release deletes it too (`ForgetDurableSession`). Recovery: the
  existing bounded, identity-checked kill escalation (`KillHostIfStillOurs`, CARD-0050) inside the release timeout.
  Observable receipt by durable identity: the host pid at its captured start time is gone **and** `<PtyHostLogDir>/<sessionId:N>.log`
  contains `Host exiting: shutdown ack from runner`.
  - Busy (a concurrent ack already in flight and held): V-1 (exit handler ack held by `ExitAckForTest`).
  - Already eligible (session exited before the release): V-2.
  - Crash/enqueue failure (ack not delivered): substitute declared. No permanent test; this is the unchanged CARD-0050 escalation.
    TestDesign ran it as a scratch mutant (ack call removed from `EnsureExitedHostGoneAsync`, D-2 applied): both C2626 tests went
    red at the `ShouldContain(AckLine)` assertion with the host gone (escalation killed it within the bound). That also proves the
    ack-line assertion is load-bearing, so V-1/V-2 cannot be satisfied by a kill.
- Session input / UserPrompt transcript: not applicable (no prompt delivery changes).

### Proves it works now

- V-1: release acks the host while the exit handler's ack is held | runner + real PtyHost | `C2626ReleaseAcksExitedHostTests.C2626_session_stop_release_acks_the_host_when_the_exit_handler_ack_is_late` | host gone within 5 s and ack line in host log
- V-2: release after a separate `KillAsync` acks the exited host | runner + real PtyHost | `C2626ReleaseAcksExitedHostTests.C2626_release_after_a_separate_kill_acks_the_exited_host` | same
- V-3: Review bundle names the scratch destination and excludes the tracked layer | in-process | `InstructionBundleTests.C2626_review_bundle_keeps_scratch_out_of_the_tracked_review_layer` | stage text and composed Review contain `ignored .antiphon/<name>/` and `never .antiphon/review/`

Recipe (V-1/V-2): `SessionRunnerSettings { SessionLogPath = TestSessionLogRoot.Create("c2626-release"), PtyHostLingerHours = 1,
CpuWatchdogEnabled = false }`; start `TestShell.ShellPath` + `InteractiveArgs`; `CaptureHost`; set
`runtime.SessionForTests(id).ExitAckForTest = () => held.Task`; (V-2: `runtime.KillAsync(id, 5 s)` and assert `Exited`);
`ReleaseSlotAsync(id, "session-stop", 5 s)`; decisive `AssertHostGoneAsync(host, 5 s)` then `ShouldContain(AckLine)`.
`finally`: release the hold, `KillHost(host)`. Oracle: host process identity (pid + start time) and the host's own log.
Reachability: production `PhoneHomeRunnerClient.KillAsync` -> `ReleaseSlotAsync(sessionId, "session-stop")`. Classification:
real process, no fakes; `[NotInParallel("SessionLiveness")]`, `[ParallelLimiter<ProcessSpawnLimit>]`, `[Timeout(40_000)]`; no sleeps
beyond the 50 ms poll inside `AssertHostGoneAsync`; no Program boot.

### Guards the regression

- R-1: release keeps custody when the kill throws / times out, forgets an adopted dead host, C2584 generation kill | `RunnerCapacityCountTests` (4/4 green at red tip and with the scratch fix)
- R-2: stage bundle size/ASCII (6 cases), `C487_G141`, argv worst case | caps change 2,600 -> 2,700 in S2 (8/8 green at red tip; 9/9 with scratch S2)

### Guard inventory

- G-1: D-2, the release acks the exited host before forgetting it | PC-1
- G-2: D-2 placement outside `if (session is not null && !session.HasExited)` (already-exited session) | PC-2
- G-3: D-4, the Review scratch line | PC-3
- Not safety-critical, no PC: the `VerificationBinding is null` exclusion. Removing it fails closed (custody sessions then throw
  `verification_custody_session_fenced` or wait on their own custody shutdown, and the release keeps custody), so no data-integrity
  or isolation property depends on it. guards=3, mapped=3, missing=0, duplicate PC maps=0.

### Positive controls

- PC-1: delete the D-2 call in `ReleaseSlotUnderGateAsync`; expect `C2626_session_stop_release_acks_the_host_when_the_exit_handler_ack_is_late` and `C2626_release_after_a_separate_kill_acks_the_exited_host` red at `TestSessionTeardown.AssertHostGoneAsync` ("outlived the test's teardown by 5s"). (= today's red, measured at the red tip.)
- PC-2: move the D-2 call inside the `!session.HasExited` block (after the still-live throw); expect only `C2626_release_after_a_separate_kill_acks_the_exited_host` red at `AssertHostGoneAsync`. **Measured by TestDesign as a scratch mutant: V-1 passed (1.6 s), V-2 red (6.1 s) at that assertion.**
- PC-3: delete the D-4 line from `server/Bundles/stage-review.md`; expect `C2626_review_bundle_keeps_scratch_out_of_the_tracked_review_layer` red at `ShouldContain("ignored .antiphon/<name>/")` (= today's red).
- Post-land Mutation: break/red/restore/green, method-scoped `--treenode-filter "/*/*/C2626ReleaseAcksExitedHostTests/<method>"` and
  `/*/*/InstructionBundleTests/C2626_review_bundle_keeps_scratch_out_of_the_tracked_review_layer`. PC-1 and PC-3 are different files
  and projects and can batch; PC-2 needs its own runner build. Code runs V/R only. Review judges pre-land.

### Production surface Code must add (S2)

1. `src/Antiphon.SessionRunner/SessionRunnerRuntime.cs` `ReleaseSlotUnderGateAsync`, directly after `ct.ThrowIfCancellationRequested();`
   and before `RetainReleasedCheckout`: `if (session is not null && session.VerificationBinding is null) await session.EnsureExitedHostGoneAsync(timeout, ct);`
   plus the doc-comment sentence (plan S2). This exact placement was applied as a scratch change: CP-1 filter 6/6 green.
2. `server/Bundles/stage-review.md`, new line 4 (after the `Use the checkpoint tool ...` line), exactly:
   `Put scratch (extracts, replays, receipts) in an ignored .antiphon/<name>/, never .antiphon/review/ (tracked layer).`
   (115 chars; the file becomes 2,697 bytes, under 2,700. The plan's 124-char wording gives 2,706 and fails the new cap.)
3. Caps: `InstructionBundleTests.each_stage_bundle_is_ascii_and_under_the_size_cap` `2_600` -> `2_700`, and
   `ScopedVerificationInstructionTests.cs:137` literal `2600` -> `2700` (no underscore there), each with a `CARD-2626` reason comment.
4. `docs/session-runtime-invariants.md` sentence (plan S2).
   Scratch S2 (items 1-3) was applied, built and run, then reverted; nothing of it is committed.

### Red slice contents (this branch)

- `SessionRunnerRuntime.RunnerSession.cs`: `ExitAckForTest` seam; the exit handler now runs `AckExitedHostAsync` (awaits the seam
  when set, then `ShutdownHostAsync`). Null in production: no behaviour change.
- `C2626ReleaseAcksExitedHostTests.cs` (V-1, V-2); `InstructionBundleTests.C2626_...` (V-3).
- Test log-root prefix `c2626-release` registered in `TestSessionLogRoot.KnownPrefixes` (`PtyHostLeakSweep.cs`) **and** the
  `pty-test-root` alternation in `src/Antiphon.SessionRunner/RunnerTempSweep.cs` (V-48b pins them equal; an unregistered prefix
  throws `Unknown pty-host test root prefix`, which was the first fake red).
- `tests/derived-impact-index.json` regenerated (`scripts/antiphon regenerate-derived-impact-index`; it also absorbs master's CARD-2463 class).

### Measured

| What | Result |
|---|---|
| `Antiphon.SessionRunner.Tests` build (worktree native output) | 40 s first, 27-31 s incremental (slot wait up to 120 s) |
| `Antiphon.Tests` build, cold (first build in this worktree) | **8 min 20 s** (slot held 501 s, load 18-29) |
| `Antiphon.Tests` build, incremental after a bundle + test edit | 3 min 46 s (load 11-28) |
| CP-1 filter at red tip | executed 6, passed 4 (R-1), failed 2 (V-1 7.8 s, V-2 6.2 s, both at `AssertHostGoneAsync` "outlived ... by 5s"); run 15 s |
| CP-1 filter + `C1677TempFamilyRegistryTests` with scratch D-2 | 9/9 green; V-1 1.4 s, V-2 2.2 s; run 4.6 s |
| CP-2 filter at red tip | executed 9, passed 8, failed 1 (V-3 at `ShouldContain("ignored .antiphon/<name>/")`); run 19 s |
| CP-2 filter with scratch S2 | 9/9 green; run 9 s |
| PC-2 scratch | V-1 green, V-2 red at `AssertHostGoneAsync` |
| Ack-line scratch (no ack in `EnsureExitedHostGoneAsync`) | V-1, V-2 red at `ShouldContain(AckLine)` |

### Out of scope

- D-1 rc port of CARD-2584/CARD-2618 (human-only, not planned). D-3 cleanup of existing hosts, D-5 ScheduledExecute, D-6 items.
- Windows run of V-1/V-2 (server2 lane; the harness is cross-platform, as `RunnerSessionGenerationTests`).

### Existing tests affected

- `C1677TempFamilyRegistryTests` (3): changed input (`pty-test-root` alternation + `KnownPrefixes`) in the red slice; 3/3 green.
  S2 does not touch it, so it is not in CP-1.
- `InstructionBundleTests.each_stage_bundle_is_ascii_and_under_the_size_cap`, `ScopedVerificationInstructionTests.C487_G141`: cap edits in S2 (CP-2).
- CARD-1782 classes: none (no migration, public DTO/route, operation label, remote script function or statement budget).

### Checkpoints (binding rows)

The `### Checkpoints` table above binds (CP-1 min 6 est 6, CP-2 min 9 est 18; total `max(30, 2*24+10)` = 58 min). Both filters were
executed verbatim at the red tip (6 and 9 executed). Red runs at the S1 commit: `CP-1-red` 6/4/2, `CP-2-red` 9/8/1 (measured).
`checkpoints import --plan` accepts the table (2 rows); its only warning is advisory: CP-2's derived row timeout 54 min exceeds
the 45 min advisory threshold. Kept at 18 (2x the measured cold build p95); one 9-case row is not worth splitting.

### Cost

- Ordinary V/R floor (Code) = 6 + 18 = 24 EstimatedMinutes; measured about 1.5 min (CP-1: build <= 2 min + 15 s) + 9 min
  (CP-2: cold isolated build 8 min 20 s + 19 s).
- PC floor (Mutation), estimated from the measurements: PC-1 + PC-3 batched (runner build 0.5-2 min, Antiphon.Tests incremental
  build about 4 min, red runs under 1 min, restore + both rebuilds about 5 min, green under 1 min) about 12 min; PC-2 (two runner
  builds and two runs) about 3 min. Total including V/R about 25 min wall, plus slot waits.
- R10 cheap seams: the `ExitAckForTest` seam makes the race deterministic without sleeps or retries; V-3/R-2 are in-process string
  checks. Process starts per V-1/V-2 test: setup 0, product 2 (PtyHost + `/bin/sh`), teardown 0-1. No seam or budget gap.

Handoff: guards=3, mapped=3, missing=0, duplicate PC maps=0; PC-1..PC-3 all run post-land by Mutation; ordinary floor 24 min estimated.

## Round 2 repair (Review 6b921d11)

- **D-1 (custody).** `IsOurLiveHost` gates both `HostProcessStillAlive` and `KillHostIfStillOurs` on every OS: the pid must be a
  live PtyHost-named process whose start time equals the start time this runner recorded (`SessionGeneration.Equal`). The recorded
  start is taken at launch (every OS), at adoption after the peer proves itself (Linux as before; other OSes now read it too, unknown
  on a read failure), or from the manifest for a pending-conflict row. An adopted-exited record records none. Outcomes:
  same process -> ack, wait, then the verified kill inside the bound; dead process or already gone -> `GetProcessById`/`HasExited`
  says gone, no kill; reused pid -> start time differs, treated as gone, no wait and no kill; unknown start time -> never ours, no
  wait and no kill (ack only, when a client exists); permission denied reading the start time -> the read throws, caught as gone, no kill.
- **V-4** `C2626_release_of_an_adopted_dead_record_spares_a_live_host_that_reused_its_pid`: an adopted-dead manifest names a live
  victim host's pid; the session-stop release must leave the victim live at its start time and return in under 2 s.
  Red at `1192c4ec4` (3 run, 2 passed, 1 failed at `c2626-d1-victim-killed`); green after the fix.
- **R-3** `Card1653RefusalRetainsHostTests.Released_identity_row_relaunch_never_kills_a_recycled_host_pid` (existing, Linux): a
  recorded start time that differs from the live process's is never killed. Added to CP-1.
- **D-2.** The Review scratch line is shortened to 85 characters (stage-review 2,666); `TaskPlatformGuidanceTests` stage-review
  headroom cap 2,580 -> 2,680 (**R-4**, the whole class, 5 tests, in CP-2; the file's second class `RunnerDefaultGuidanceTests` reads no cap and is not selected).
- Non-blocking N-1..N-4 are untouched.
