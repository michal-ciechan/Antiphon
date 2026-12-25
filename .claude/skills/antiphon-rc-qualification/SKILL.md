---
name: antiphon-rc-qualification
description: Observe a Windows Impact rc qualification, route failures to Linux fixers, integrate repairs, and prepare the next candidate without disturbing the live run. Use for the rc qualification operating loop, not publishing or promoting releases.
---

# Antiphon rc qualification

Run commands from the repository root. This is the rc-specific operating procedure;
[antiphon-orchestrator](../antiphon-orchestrator/SKILL.md) and
[antiphon-delegate](../antiphon-delegate/SKILL.md) own general dispatch mechanics.
Read [orchestration](../../../docs/orchestration-loop.md),
[release gates](../../../docs/release-gates.md), and
[testing and build](../../../docs/testing-and-build.md) before operating.
These instructions record the operator's 2026-10-31 rc workflow; read live operating
instructions and scoped effective settings before dispatch. Never change a budget to
make the target fit. Existing prerequisite, startup-probe and release gates still apply.

### OPERATOR DIRECTION overrides for rc qualification

These directions override the cited standing rules in
`docs/orchestration-loop.md` for this rc qualification workflow:

- **2026-10-23**: "rc fixes direct to rc, no review"; **2026-10-30**:
  "RC is the quick-merge line: keep testing minimal". Test-only and other Debug
  repairs follow this direction instead of standing rule 9's reviewed cherry-pick.
  Product/dispatcher/watchdog changes still require the Review in step 4.
- **2026-10-31**: the Debug cap of 4 is a hard create refusal. Custom is the
  sanctioned workaround for small fixes when Debug is full, instead of raising
  the cap under standing rules 1/2. Effective host/project limits still apply.
- **2026-10-31**: stopping the live qualification run is the operator's decision
  (human-only), overriding standing rule 10's abandoned-run stop autonomy here.

## Numbered operating procedure

1. **Journal and observe the pinned Windows Impact run.** Record the full candidate SHA,
   rc branch, run ID and exact paths supplied by its owner. The layout is
   `C:\Antiphon\releases\candidates\rc-<date>-<sha12>\logs\<run>`,
   `C:\Antiphon\releases\state-<id>\last-run.json`, and
   `C:\Antiphon\releases\task-<id>\supervisor-heartbeat.json`.
   A private supervisor heartbeat can contain `utc`, `runId`, `supervisorPid`,
   `trx`, and `hangSuspected`. The repository writer uses `observedAtUtc` instead
   of `utc` and can omit run/process identities; the watcher accepts either.
   A transient missing heartbeat can occur during writer replacement; observe
   the next poll before diagnosing it. Windows chunks run strictly serially under one native lock.
   The run uses its own candidate directory; pushing to rc does not change its
   source. Logs and state are observations, never permission to stop the supervisor
   or clear the lock. Use `scripts\antiphon.cmd rc-qualification-status --candidate-id <id>
   --run-id <id> --state-root <dir> --coordination-root <dir> [--release-root <dir>]` for a
   coherent read-only status when its required identities are available.

2. **Arm three bounded watchers and re-arm about every 30 minutes.** Run each as a
   Monitor task with `timeout_ms: 1800000` in the orchestrator's
   Monitor facility (not a new native test task). Helpers finish before that timeout.
   Monitor is a watcher facility, not a `scripts/antiphon delegate create --role` value. If the current
   client has no Monitor facility, report that limitation rather than starting an
   unowned background process. Keep watcher state in an orchestrator-owned scratch
   directory outside the candidate, qualification state, and supervisor directories.
   Reuse that state when re-arming; never write into the observed live run.
   The repository watchers below REPLACE any private watcher copies; re-arm
   these checked-in commands instead of retaining a divergent private version.

   ```powershell
   scripts\antiphon.cmd watch-tasks --project-id '<project-guid>' --state-file '<owned-scratch>\tasks.json'
   # Or use --board-id <board-guid>; never enumerate the whole fleet implicitly.
   scripts\antiphon.cmd watch-qual --log-dir '<candidate>\logs\<run>' --state-file '<owned-scratch>\qual.seen.txt' --heartbeat '<task-dir>\supervisor-heartbeat.json'
   # Add --timing-root '<timing-root>' for one batch ETA line per poll.
   scripts\antiphon.cmd watch-master --from '<observed-master-full-sha>' --repository '<repo-root>'
   # On sh: scripts/antiphon watch-tasks|watch-qual|watch-master ...
   ```

   `watch-tasks` baselines existing terminal/Blocked tasks on the first successful
   poll, then reports status changes across re-arms, including re-Blocked and
   re-Failed after Working. Legacy seen-pair state gets one explicit fresh baseline.
   `watch-qual` reports
   `FAILURES` per completed TRX, parse errors, suspected hangs, stale/missing heartbeats
   and run completion; with `--timing-root` each poll also prints the read-only `ETA`
   line (`scripts\antiphon.cmd qualification-eta --timing-root '<timing-root>'` prints it
   once). Every progress message to the operator, the hourly one included, gives the ETA
   from a fresh call and what it moved from. Never repeat the launch estimate. Read each task's full report after an event; a watcher line
   is a prompt to investigate, not a verdict. Heartbeat stalls are a detection and
   decision state, never automatic stop authority. `watch-master` observes the
   remote master ref with `git ls-remote`, without fetching or changing a checkout.
   All four watchers are `antiphon-scripts` commands (`WatchTasks.cs`, `WatchQual.cs`,
   `WatchMaster.cs` and `TrxFailures.cs`), tested in process by `OrchestrationWatcherTests`
   and `WatchQualTests` with synthetic files and stubs only.

3. **Dispatch immediately on every `FAILURES` line.** First extract the real failure:

   ```powershell
   scripts\antiphon.cmd trx-failures '<completed-chunk.trx>'
   # Several files: trx-failures '<a.trx>' '<b.trx>'; scripts/antiphon trx-failures ... on sh.
   ```

   Capture the test name, exact message, top stack frame, duration, and relevant
   stdout. The helper displays at most 1500 message characters, three stack frames,
   and 2500 stdout characters; consult the exact TRX read-only when truncated detail
   is needed. Never truncate a collapsed string using the original string's length:
   use `$s.Substring(0, [Math]::Min($n, $s.Length))` on the **same** string.
   A previous extraction bug produced a fake `Substring` MethodInvocationException
   and cost 90 minutes; an extraction exception is not a test failure.

   Brief a Linux fixer with the Windows run identity, exact failure evidence,
   Windows hypotheses, sibling exclusions and the following rules. Use Codex High
   (`--kind Codex --level High --runner server2 --worktree`). Debug cap is 4; use Custom
   for this repair when Debug is full, subject to effective host/project limits.
   A failure in the same family as an in-flight Debug is a `refine` of that task,
   not a duplicate dispatch. Resolve the **current remote rc tip** and pass it as
   `--start-ref <full-sha>`; a default master-based worktree can block an rc fixer.

   ```sh
   scripts/antiphon delegate create --role Debug --kind Codex --level High --runner server2 --worktree --start-ref '<current-rc-full-sha>' --title 'rc failure: <family>' --goal-file '<fix-brief.md>'
   ```

   Require RED FIRST through a deterministic Linux witness feeding Windows-shaped
   input: CRLF, backslashes/drive letters, read-only files, running-executable
   deletion, code-page decoding, or missing POSIX tools as relevant. Identify which
   side is wrong (production or fixture) and fix that side. Never weaken a test or
   skip Windows to hide a failure. Keep one red witness plus a narrow green; no
   whole-lane reruns. Record every owed native rerun by test class and exact command,
   to execute only after the live run releases its native lock. A Linux green does
   not discharge Windows evidence. Fixers never run native tests, tags, or land graph `-Update`. Commit and push each repair slice; report full SHAs and counts.

   **Why-missed write-up (CARD-1781).** Every Debug dispatched for a failed rc chunk
   with a new cause also delivers a `WHY-MISSED` section in its done report and a
   committed note `docs/investigations/<date>-why-missed-<cause>.md`, copied from
   `docs/investigations/why-missed-template.md`. Owner:
   [why-missed write-up](../../../docs/orchestration-loop.md#why-missed-write-up-card-1781).
   The section and the note name these five items:
   introducing commit/card;
   approving review(s) with scope (Full/Interim) and the selection they actually ran;
   why the failing test was outside that selection (lane/category/path);
   the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782;
   check it with `scripts/antiphon impacted-classes --path <path,path> --json` (`scripts\antiphon.cmd` on Windows).
   Exemption: same cause as an already written note: link it.
   Same-cause chunks share that one note. The orchestrator aggregates the notes and
   files one Backlog card when a cause repeats.

4. **Integrate repairs through a serial fix pipeline.** Debug fix -> Opus Review
   (`--kind ClaudeCode --level High`) for product/dispatcher/watchdog changes -> Merge.
   Test-only and other Debug repairs go directly to rc under this operator workflow;
   a Debug label never exempts a product-code change from Review. An Interim Review
   cannot approve a land; Final/Full needs the whole affected sweep, with missing
   required native execution kept explicitly incomplete.

   Commission one Merge at a time from the current **target rc tip**. Batch the
   series on its assigned branch, preserving fast-forward-only target publication.
   Use `git cherry <target> <source>` to identify `+` commits and `cherry-pick -x`
   them in dependency order. Skip report-only commits changing only
   `.antiphon/task-*.md` or review-report files; retain `docs/investigations` records.
   State every conflict and resolution. Never restore `_PtyHostNativeProps`.
   Never force-push or widen an allow-list to make a batch land.

   Run the **real** graph evaluator under the build-slot gate on the final tree:

   ```powershell
   scripts/antiphon build-slot --label rc-merge-graph -- scripts/antiphon land-graph-audit --check
   ```

   (The same line from sh; in PowerShell `scripts/antiphon` is the generated `scripts\antiphon.exe`, unit 63.)
   Supply the documented built audit tool (`--tool-path`) when needed; its build also takes a slot and uses an isolated
   OutputPath. When `--check` fails solely because this batch changed a build-definition
   record, the selected digest or count, or a target pin, run
   `scripts\antiphon.cmd land-graph-land-refresh --base <batch-base>` before the land. It
   refreshes once, commits only the land-graph files, re-runs `--check`, and never
   asks. See [land-graph refresh](../../../docs/orchestration-loop.md#land-graph-refresh).
   A bare `-Update` outside that land path stays forbidden. A property or construct
   refusal, a malformed manifest, a refresh outside the batch's own files, and a
   `-Check` that still fails after the refresh stay hard failures. Other failures are
   blockers, never authority to regenerate or widen inputs. Historical context:
   68 definitions, digest `7BDABBA0...`, became 69, `E7C6EDAF...`, when the test-only
   GitFixture project was added; these prefixes are history, not acceptance values.

   After dependent rc landings, commission a **master-port Merge** from the current
   master tip. For the 2026-10-31 chain, CARD-1610 lands first: CARD-1619's migration
   must be re-created after CARD-1610's. The rc-to-master merge-commit exception and
   target publication mechanics belong to `docs/release-gates.md`; do not substitute
   an ordinary rebase land for that merge. For a task using managed landing, the
   orchestrator orders `scripts/antiphon delegate land <task> --expected-source-sha <full-sha>`.
   Confirm publication only with `git ls-remote origin refs/heads/<target>`;
   `watch-master --from <sha>` signals master movement, which must be matched to
   the intended landed SHA (an unrelated advance alone proves nothing).
   Master publication is **not activation**: AppHost and server2 track rc, never
   master. Follow activation gates only when the rc tip changes.

5. **Maintain routing and seats.** Authors, fixers and Merges use Codex High (Sol)
   about as often as Grok; keep Opus (ClaudeCode High) for Review so author and
   reviewer are different companies. Use Astra (`Codex`, `Frontier`) for Plan and
   Investigate. Model tiers are `--level`, never `--kind`. Prefer `--runner server2`;
   reserve desktop work for Windows-native needs or scratchpad access. Aim for
   5 to 7 server2 tasks and refill after every completion, capped by live effective
   settings and seats. Snapshot role caps: Debug 4, Plan 3, Merge 1 (serial).
   Read `GET /api/agent-tasks/pipeline?projectId=<guid>` (or `?unscoped=true` for
   unscoped dispatch) and live orchestrator instructions; lower effective limits
   win. Do not silently reroute a pin, quota or sign-in refusal.

6. **Resolve Blocked and Failed tasks without losing work.** `reply` a genuinely
   Blocked task when standing authority answers its question. Exception: never
   Reply to a complete report blocked only by runner sync; use its pushed branch.
   If the report is missing, request the full report, including its closing token.
   To free a seat, cancel a superseded Blocked task whose work is already pushed:
   `POST /api/agent-tasks/<full-guid>/cancel`. Record its successor and retained SHA;
   cancellation is not permission to kill its session. Reply to Failed is rejected:
   dispatch a verification-only successor at the pushed tip. A task Failed at its
   ceiling can still have a live session; read its transcript before deciding.

7. **Protect human-only boundaries.** A credited Impact cut stops for human handoff. Tags, publish and promote stay human-only.
   Never kill this live qualification's sessions, touch the live qualification supervisor/lock/files, or
   modify anything under `C:\Antiphon` outside explicitly assigned, owned work.
   Do not use `-AllowWorktree` or `--hard` in this workflow. Do not use
   `restart-session-runner --kill-sessions` against this live run: it is not a stale idle session.
   The stale-session grant (older than 24 hours, idle, no Working turn, no live Blocked question
   awaiting an answer in that window, no unpublished work) does not cover a younger, dirty, or
   mid-turn session, or this run. Never delete `antiphon_pgdata` or any state volume; never read
   `GET /api/cards/{id}/private-notes`; never print secrets. No unscoped recursive
   or batch deletion: delegates delete only verified exact literal owned paths.

8. **Prepare a fresh Impact repair after integration.** Once fixes are on rc, record the
   new rc tip and journal a fresh Impact candidate under the release-gate procedure.
   The old candidate keeps its own source; stopping it is the operator's decision,
   not the orchestrator's. No second native owner: wait for release of the native
   lock before running the owed per-fix native command list or a new Impact run.
   Retain test class, exact command, fix SHA and eventual native counts for each
   obligation. Use failed-first ordering and scoped lanes when implemented and
   authorized; do not treat in-progress plans as implemented release credit.

9. **Keep the restart selection, seed digest and carry with the run.** Priority is failures
   first; then the oldest things never run or unfinished (each lane resumes after
   its last passed chunk); then affected lanes only since the last rc run.
   A planner proposes the nodes; a validator disposes before execution. The graph
   plan `docs/superpowers/plans/2026-10-31-qualification-run-graph-plan.md` is **in
   progress on its owning Plan task branch** (resolve branch/SHA from the Plan
   report; it is absent from this skill's master base). The scoped-lane plan is
   `docs/superpowers/plans/2026-10-31-card-1545-rc-scoped-lanes-live-claude-lane-plan.md`,
   in progress on `feat/card-task-5efd30dd` / `feat/card-task-da0479a5`; consult the
   latest Plan report for the authoritative amendment tip. Reference these plans
   in place, never copy them into this skill or assume they have landed.

   Still for the operator to decide, without implied answers:
   - `ANTIPHON_HEADED_TESTS` in Full versus a separate live lane.
   - R-2 junction and symlink rule for CARD-1618.
   - Whether the suite watchdog needs headroom.
   - Scoped live-lane decisions D-3/D-4/D-5/D-6/D-9/D-11: host/account, quota,
     enforcement, external freshness, and receipt signing, as defined by that plan.

### Supervisor launch set (CARD-1667)

Before launch use `scripts\antiphon.cmd release-candidate --ref <rc-line> --release-root <root>`
and verify the exact remote SHA. First, on that pin, run
`scripts\antiphon.cmd qualification-invariant-preflight --merge --expected-source-sha <pin>` from the candidate
checkout root; any failure or missing proof (a stale `tests/derived-impact-index.json` included) refuses the pin at
once, before selection or launch (CARD-2706). Repair on the rc line and journal the new pin.
Follow the [Impact procedure](../../../docs/release-gates.md#impact-qualification-and-human-publication-card-2607).
For a first cut add `-SelectionMode Impact -BaselineSha <base> -ImpactSelectionPath <uncapped-json>`.
After repairs use the printed `LAUNCH` arguments from `qualification-plan-restart`, including
`-ImpactSelectionPath <out>\restart-selection.json -PriorFailuresPath <seed> -PriorFailuresDigest <sha256> -AcceptCrossCandidateSeed -SeedSourceCandidateId <source>`.
Pass the previous `restart-carry.json` to the planner with `--carry` when applicable.
In both cases include `-Ref <rc-line> -ExpectedSha <sha> -Profile rc -Trigger rc -RunId <id> -ReleaseRoot <root>`
and private state and log roots in `nightlyArguments`. Keep the same run ID throughout.

A new Impact run is started with the `antiphon-scripts` qualification commands of the candidate
checkout (`scripts\antiphon.cmd <command>` on Windows, `scripts/antiphon <command>` on sh), never
with a private copy. The launch record (`launch-record.json`) is written into the owned task
directory. Run 7f8e9fd1 lost its supervisor (2026-11-02) because the supervisor shared its
wrapper's console and wrote its log through a `1>` wrapper buffer; the run itself survived.

- Every launch has its own fresh run id: `-RunId <id>` in the launch record's
  `nightlyArguments` and the same value as `qualification-start-supervisor --run-id`. The state root
  (default `C:\Antiphon\nightly`) is shared by every nightly and rc run, so `last-run.json`
  usually holds the previous run's `completedAt`; only the run id tells them apart.
  Include the JSON argument pair `"-ReleaseRoot", "C:\\Antiphon\\releases"` in
  `nightlyArguments` for the standard Windows layout. An omitted or blank root causes
  exit 3 with `rc-release-root-required` in the final JSON's `refusal` field.
- `qualification-launch --config <launch-record.json>` is the supervisor's launch child. It reads
  the record (`checkoutRoot`, `expectedSha`, `nightlyArguments`, optional `buildSlotLabel`),
  refuses (exit 2) a record without `-RunId` or with a run id other than the supervisor's
  (`ANTIPHON_QUALIFICATION_RUN_ID`), refuses (exit 3) while `run.lock` names a live owner or
  cannot be read or parsed (a dead owner is left to nightly-run), refuses a HEAD mismatch, refuses
  (exit 2) `longpaths-not-enabled` unless `git config --local --get core.longpaths` is `true` (fix:
  `git -C <checkout> config --local core.longpaths true`), and runs the checkout's
  `nightly-run.ps1` with PowerShell 7 under a build slot the launch process itself holds (label
  `rc-qualification`, or the record's `buildSlotLabel`; no `build-slot.ps1` child since unit 34;
  `--powershell-path`; the starter resolves `pwsh` on PATH and passes it down). The `run.lock` check is point-in-time: a run that starts
  while the launch waits for a build slot (up to 45 min) makes nightly-run refuse it (exit 3), and
  one that ends in that wait lets it start after.
- `qualification-preflight --checkout-root <checkout>` runs on the checkout before the starter.
  It refuses (exit 2) `longpaths-not-enabled` with the same fix command when local
  `core.longpaths` is not `true`. It does not change the checkout.
- Optionally run `scripts\antiphon.cmd qualification-invariant-preflight --expected-source-sha <full-HEAD>`
  from the candidate checkout root before launch (`scripts/antiphon` on sh). Omit `--merge` for the full
  repository invariant selection; the required `--merge` check above stays first. The command runs strict checkpoints serially with analyzers and
  waits for completion. Windows includes native rows. Other hosts name outstanding Windows IDs
  and exit nonzero when any remain. Keep the generated plan, run ID, report path, SHA, counts,
  exit and all failed or unexecuted IDs. This optional diagnostic grants no cut or qualification
  credit. It never starts qualification, reads or takes `run.lock`, or changes launch state.
- `qualification-start-supervisor --task-root <task-dir> --launch-record <task-dir>\launch-record.json
  --log-root <candidate>\logs --state-root <state-dir> --run-id <id>` copies the built CLI into
  `<task-dir>\cli` and starts `qualification-supervise` from that copy (so the long-lived supervisor
  never holds the checkout's build output) with its **own hidden console** (setsid on Unix) and its
  output in its own files (`supervisor-stdout.log`, `supervisor-stderr.log`), waits for
  `supervisor-identity.json`, writes `start-supervisor.json` and returns (exit 0 supervisor alive,
  1 refused or failed). Run it from the candidate checkout. A console is not a Job Object: run
  e9008ad2 (2026-12-25) died when the launch task's session ended, because its supervisor sat in
  that session's kill-on-close job although `start-supervisor.json` said `"detach":"new-console"`
  and `alive` (CARD-2743). On Windows the starter now reads its own Job Object membership
  (`IsProcessInJob`, then the immediate job's limit flags). In any job (`kill-on-close`; `job`, a
  job whose enclosing jobs of a nested set cannot be read; `unknown`, a failed probe) it starts the
  supervisor through WMI `Win32_Process` Create, which leaves the job, and carries its own
  environment (PATH and everything else the launch needs) once over a current-user named pipe,
  because a `Win32_Process` Create child gets the user's default environment, not the caller's;
  no value goes to a command line, file or log. If that start fails it refuses (exit 1) and prints
  the `Invoke-CimMethod -ClassName Win32_Process -MethodName Create` command that starts the starter
  itself outside the job (that starter then has the user's default environment: check PATH has
  pwsh, dotnet and git first). `start-supervisor.json` records `starterJob`, `supervisorJob` (the
  supervisor's own answer in `supervisor-identity.json` `job`) and `jobProof`: `outside` (the
  supervisor is in no job), `in-job`, `unproven` (no job recorded) or `not-applicable` (Unix).
  Only `jobProof` is the proof; `detach` is how it was started. On Windows exit 0 needs
  `outside`; a supervisor not proven outside is refused with the same command (use a fresh
  task directory and run id: the identity exists). The identity also records `environment`
  (`carried` or `inherited`). It refuses a
  task directory that already has a supervisor identity and a run id that `last-run.json`,
  `run.lock` or the task directory's `own-last-run.json` already names. The observer, starter and
  supervisor read these records with `FileShare.Delete`, so nightly-run's `File.Replace` of
  `last-run.json` is never blocked.
- `qualification-supervise` writes `supervisor.log` one flushed line at a time (START, LAUNCHED,
  PROGRESS, HANG_SUSPECTED, EXIT), `supervisor-heartbeat.json`, `launch-child.json` and finally
  `commission-exit.txt`, and records the run id in the identity and launch-child records. While
  `last-run.json` names its run id it copies it to `own-last-run.json` in the task directory, every
  poll and once more at child exit, because the next run overwrites the shared `last-run.json`. It
  only observes; it never stops anything.
- `qualification-observe --task-root <task-dir> --state-root <state-dir>` credits only the run id
  in `supervisor-identity.json`.
  The observer is read-only. `completedAt` for that run id in `last-run.json`, or in
  `own-last-run.json` once another run has overwritten `last-run.json`, is the end signal, not
  `commission-exit.txt`. A gone supervisor or stale heartbeat while that run still owns
  `run.lock` (run id in `run.lock`, and in `last-run.json` or the copy) is `supervisor-lost-run-alive`
  (exit 0): an observation gap, not a run failure, and no reason to stop or restart the run.
  Exit 3 `run-lost` (its `run.lock` owner gone without `completedAt`) needs investigation.
  Exit 2 is `not-started` (run id not in `run.lock`, `last-run.json` or the copy yet, e.g. the
  build-slot wait), `launch-failed` (`commission-exit.txt` written, the run id in none of them,
  and `last-run.json` still names a run that started before `launch-child.json`; `runLock` and
  `lockRunId` show another run's lock), or `unknown`. Its `supervisorJob` is the supervisor's
  own Job Object state: `none` is outside; `kill-on-close`, `job` or `unknown` means the supervisor
  still sits in a job and ends when that job closes (start a new launch outside it); null is an
  identity from before CARD-2743. `unknown` with reason `state-superseded`
  means `last-run.json` now names a later run and no copy proves completion: the run may have
  started and even finished (e.g. its supervisor died before the end), so read its run directory
  under LogRoot before any relaunch; never treat it as not-started. A nightly-run that exits
  through its error path releases `run.lock` without writing `completedAt`: observe reports `unknown`
  (`run-lock-missing`, exit 2), not `run-lost`; read `last-run.json` `phase` and `exitCode`.
- Offline witnesses: `QualificationSupervisorTests`, `QualificationStopTests` and
  `QualificationJobTests` (C1667, C1507, CARD-2743; in-process, temp roots and fakes; the
  environment pipe is real on every OS). The Windows console detach is recorded in
  `supervisor-identity.json` (`consoleProcessIds` must not contain the starter pid); its native
  witness is still owed. The Job Object leave has one Windows-only native witness,
  `QualificationJobTests.A_starter_in_a_real_kill_on_close_job_leaves_it_or_refuses` (a real
  kill-on-close job, the staged CLI, real `Win32_Process` Create); it is skipped on Linux and
  stays pending until a Windows run records it.
- For a future unexplained death, an operator (elevated, human-only) can enable
  `auditpol /set /subcategory:"Process Termination" /success:enable` on the desktop; Security
  event 4689 then records which process exited, when, and its exit status. It does not say who
  terminated it. Agents never change audit policy, and this is not a recommendation to do so.

### Stopping a recorded qualification (CARD-1507)

`scripts\antiphon.cmd qualification-stop --task-root <task-dir> --coordination-root <dir> --run-id
<id> --reason <text> [--confirm]` is the operator's stop tool. Stopping the live qualification run
stays human-only (2026-10-31). Agents must not aim this command at the live run, its task
directory, or `C:\Antiphon\verification`.

The command is Windows-only and requires `--confirm`. Without `--confirm` it prints a dry run of
the recorded supervisor and driver pids and identities, plus the planned lock action, then
exits 2. Nothing is killed and no file changes. On a non-Windows host, `--confirm` exits 5
before any kill or file change. It reads `TaskRoot\supervisor-identity.json` and
`TaskRoot\launch-child.json`, re-observes each recorded pid and start, and also the command
line when that record has one. It then runs `taskkill /PID <supervisor> /T /F`. A second
`taskkill /PID <driver> /T /F` runs only when that driver outlived the supervisor tree. A
driver already absent after the tree kill was ended as a descendant: the stop continues to
the census and the stale-lock move, and that absence is not a failed stop. A reused or
unknown identity after a kill stays incomplete and the lock is not moved. The native-lock
pid is not a kill target. `native-run.lock` is moved into `TaskRoot\stop-evidence` only when
its owner pid is dead, its run id matches, and its bytes are unchanged. A live, reused,
unknown, foreign, or changed lock is retained. The stop reason is appended to
`TaskRoot\supervisor.log` with quotes and backslashes escaped, so a reason cannot forge the
outcome or lock fields. A log write failure after the kills still prints the JSON result.
The census covers the recorded supervisor and driver. Manual step 3 still checks any
remaining candidate or run descendants the tree walk could not see. The command does not
rewrite `last-run.json` and does not remove `run.lock`. Exit codes: 0 stopped, 2 dry run or
refused, 3 incomplete, 4 lock retained, 5 not Windows.

When the command refuses, the manual steps in `docs/release-gates.md` remain the proof. A native
Windows `taskkill` against a private sleeper tree (live supervisor, driver as its child, dead
lock owner: exit 0, `kills=[supervisor]`, lock moved), and a native run of the command itself,
stay pending. A Linux green does not discharge them.

### Pre-run workspace slot cold reset (CARD-0824 S1)

Before starting a whole rc qualification run, run
`scripts\antiphon.cmd workspace-slots cold-reset --all-runners --reason "rc qualification <rc branch> <sha12>"`
and record the printed request ids with the run identity. It does not wait for leased slots (they
cold-reset at their release) and is a no-op until a runner enables workspace slots.

It ends with one `runner=<id> quarantined=<n> open=<open>/<limit>[ degraded]` line per answering runner
(CARD-2503; `open=unknown` when no observation is published, which never changes the exit). A non-zero exit
with `quarantined` above 0 or `degraded` is a stop: do not start the run, record the lines and triage. After
the `pending` slots release, re-read `workspaceSlotPool` in `GET /api/session-runners` and the
`WorkspaceSlotPoolDegraded` attention item. Custody is unchanged: let the automatic recheck release what it
can, use `release --disposition Pushed` only for published residue, and never `AcceptLoss` or `Removed`
for uncertain work.

## Handoff

Give the human the candidate ID, run ID, pin, credit or refusal, retained log and
timing paths and CARD-2368 packs under `<root>\candidates\<id>\linux`. The human
previews `publish-release --candidate-id <id> --impact-run <runId> --what-if`
with the matching release and checkout roots. Restore missing originals or qualify
a fresh Impact pin if refused. Never alter a green or publish automatically.

Keep run identity, remote rc/master SHAs, active fix families, full pushed SHAs,
publication observations, owed native commands, and open decisions in the caller's
durable record. End stage reports with `--- next stage ---`, `next:`, `handoff:`,
and `artifact:`; never claim a fresh qualification for the old run's SHA.
