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
| CP-1 | S2 | `tests/Antiphon.SessionRunner.Tests -> bin-c2626-runner/` | runner | `/*/*/(C2626ReleaseAcksExitedHostTests*)\|(RunnerCapacityCountTests*)/*` | V-1, V-2, R-1 | all 6 (2 C2626 + 4 R-1), 0 failed/skipped | 6 | 6 |
| CP-2 | S2 | `tests/Antiphon.Tests -> bin-c2626-tests/` | bundles | `/*/*/(InstructionBundleTests*)\|(ScopedVerificationInstructionTests*)/(each_stage_bundle_is_ascii_and_under_the_size_cap*)\|(C487_G141*)\|(C2626_*)\|(the_worst_case_composition_measured_sits_far_under_the_budget*)` | V-3, R-2 | all 9 (6 cap cases + C487_G141 + V-3 + argv), 0 failed/skipped | 9 | 14 |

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
  `EstimatedMinutes` is 6 (build p95 about 2.5 min plus run about 0.5 min, times 2). CP-2 is 14 (build about 6.5 min p95, from
  CARD-2618's measurement, plus run under 0.5 min, times 2). Row deadlines are derived as `max(15, 3*est)`: 18 and 42 min. The run total
  is `max(30, 2*(6+14)+10)` = 50 min. Nothing is expected over 30 min. TestDesign or Code replaces the CP-2 estimate with a measured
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
