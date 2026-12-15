# server2 workspace slot pool degraded again: the rc30 pre-run cold reset (CARD-2440)

Investigate task d4ac4e89, 2026-12-15. Read-only on the hosts. Evidence: a server2 runner ledger snapshot taken
2026-12-15 08:13:16Z (file mtime 08:00:23Z, before sibling release task c159b77f changed anything), kept outside
git at `.antiphon/evidence-d4ac4e89/ledger-20261215T0813Z.json` (sha256 prefix `cb27cec9215aa768`). Server log
`C:\src\Antiphon\server\logs\antiphon-20261215.log`. Read-only `find` inside the quarantined directories. Board
cards and task reports.

## Verdict

**Confirmed.** The rc30 cut's pre-run `workspace-slots cold-reset --all-runners` (task 8ead02e3, request
`09c26acf`, 2026-12-15 03:17:57Z) ran the Linux no-follow clean over the slots' `node_modules/` and `bin/`
trees. That clean refuses any directory with a child named `refs` as "protected_repository"
(`RunnerWorkspaceNoFollowDelete.cs:205-237`). Real npm and SDK output always has such a directory:
`client/node_modules/ajv/lib/refs` and `tests/*/bin/Debug/net9.0/refs`, which PreserveCompilationContext writes for
projects that reference MVC.Testing. Six slots were quarantined in 36 minutes. Two older entries were already open,
so the count reached 5 > `MaxQuarantinedDirectories` 4 at 03:44:56Z. From then on every lease was refused
(`RunnerWorkspaceSlotPool.cs:126-131`). This is the defect in CARD-2420 (guard too broad) and CARD-2440 (cold reset
quarantines). CARD-2440 predicted on 2026-12-13 that "the next rc cut will probably degrade the pool again". The
CARD-2420 fix was written on 2026-12-12. Review sent it back to Code the same day, and no follow-up was dispatched.

It is a different cause from the November custody/lingering stalls (CARD-2061) and from CARD-1961's `bin-<card>`
residue. CARD-2368 fixed one producer, checkpoint builds, by renaming `refs` to `compilation-references`. Its plan
(D-2) accepted that direct native builds keep `refs`. It never considered `node_modules`.

## Timeline (ledger `quarantinedDirectories`, UTC)

| at | slot / dir | class / reason | error | trigger |
|---|---|---|---|---|
| 12-12 17:04:12 | runner container start | | | server2 runner image `45a97f99ef44` (2026-12-06, contains the 2026-11-29 guard `60bfaf3a7`) |
| 12-12 17:08:04 | ws-07-d2 | filesystem/reset | protected_repository: Debug/net9.0 | first server2 row of this kind, 4 minutes after the image change |
| 12-13 14:32-14:34 | ws-03-d7, ws-06-d4, ws-09-d2 | filesystem/cold-reset | ajv/lib, Debug/net9.0 | rc29 cold reset `d8ca8761` (14:32:06) |
| 12-13 15:00, 22:35 | ws-11-d2, ws-08 | filesystem/reset | ajv/lib, Debug/net9.0 | ws-11: cold mode at release (the `node_modules` path proves it); ws-08: mode not proven |
| 12-13 21:46 - 12-14 00:28 | (all of the above) | closed Pushed | | manual releases (b2c7346b and others) |
| 12-14 19:42:34 | ws-07-d3 (`221864e0`) | filesystem/reset | clean: lingering: scan incomplete | CARD-2403 class; open 1 |
| 12-14 21:29:06 | ws-11-d4 (`0eb08952`) | custody/unpushed | commit 0f176688 not on origin | real custody; open 2 |
| 12-15 03:17:57 | all slots | | | **rc30 cold reset `09c26acf`**: Free slots reset at once, Leased slots get `coldResetPending` |
| 03:18:23 | ws-13 | filesystem/cold-reset | protected_repository: Debug/net9.0 | open 3 |
| 03:18:51 | ws-16 | filesystem/cold-reset | protected_repository: Debug/net9.0 | open 4 |
| 03:44:56 | ws-11-d5 (`cdd1967b`) | filesystem/reset | protected_repository: ajv/lib | **open 5 > 4: pool degraded** |
| 03:46:05 | server log | | | first `workspace_slot_pool_degraded` refusal (task 6d7f1adc) |
| 03:48:07, 03:48:14, 03:54:22 | ws-03-d8, ws-09-d4, ws-06-d5 | filesystem/reset | ajv/lib, Debug/net9.0, ajv/lib | open 8 |
| 04:00:47 | server log | | | first HeldAged **Error** (6d7f1adc, generic `class=remoteprep`) |
| 08:12:11 | server log | | | latest refusal: 72 log lines, 4 tasks (6d7f1adc x22, 5c336ae9 x21, 7d6475bb x18, d6984786 x11) |

The four `reset` rows at 03:44-03:54 ran in cold mode. Their error names `ajv/lib` under `node_modules/`, which is
on the keep-list and is skipped by a warm clean (`RunnerWorkspaceSlotPool.cs:983`). Release goes cold when
`ColdResetPending` is set (`:546`), and those four slots still carry pending request `09c26acf` in the snapshot.
The open entries hold 116.1 GiB.

`find -name refs` in each quarantined directory from today (ws-13, ws-16, ws-11-d5, ws-03-d8, ws-09-d4, ws-06-d5)
found `tests/Antiphon.Tests/bin/Debug/net9.0/refs` and `tests/Antiphon.DockerStack.Fixture/bin/Debug/net9.0/refs`
in all of them. Three also have `client/node_modules/ajv/lib/refs`. The relative path in the error comes from the
inventory root: the walk reports the directory that holds the `refs` entry (`RunnerWorkspaceNoFollowDelete.cs:293`).

Quarantine causes in the whole ledger (43 rows): custody/lingering, residue and unpushed rows until 2026-12-06.
There are no `protected_repository` rows before 2026-12-12 17:08, when the image upgrade took effect. After that,
12 of the 17 rows are `protected_repository`.

## Q2: same root as before?

- **2026-12-06 (memory) and the November rows (CARD-2061):** custody/lingering and unpushed. A different cause, and
  the pre-2026-11-29 runner image did not have this guard.
- **CARD-1961** (`bin-<card>` residue rejected by the keep-list): a different cause.
- **CARD-2368** (server2-temp, 2026-12-08): the same guard, triggered by checkpoint output. Its fix, `1a266bacd`, is on
  master, rc29 and rc30. It only changes the checkpoint tool's Linux command line. Native `dotnet build` and
  `npm ci` are out of scope (plan D-2).
- **CARD-2420** (Review): the exact defect. Fix `c65079e9b` (`feat/card-task-07e26040`, 2026-12-12 12:07Z) exempts
  `refs` under `node_modules`, `bin`, `obj` and `Debug|Release/net*`. Review 07e26040 found it **Not Clean**: the
  matcher splits the *absolute* path, so a slot root under a `bin` segment exempts everything. The CP-1 receipt
  also failed validation. It returned `next: code` on 2026-12-12 and no round-2 Code task followed. **Not on master
  and not in any rc.**
- **CARD-2403** (scan-incomplete auto-release, `988948a64`): on master, rc29 and rc30, but **not in the server2
  runner image** (`45a97f99e`, 2026-12-06), so the ws-07 row stays open. Whether it would auto-close with
  `PhoneHome__WorkspaceSlots__ScheduledExecute=false` (the server2 environment) is UNVERIFIED.
- **CARD-2451** (Backlog): ws-01, 02, 04, 05 and 10 have been Leased since 2026-11-18 to 11-23 by tasks that are
  Canceled or Succeeded. That takes 5 of 14 base slots and feeds the `disk_budget` refusals seen
  2026-12-14 00:00-07:08Z and 2026-12-15 00:45-01:08Z. This makes the pool smaller but did not cause today's
  degradation.

## Q3: why it was invisible for about 4.5 hours

- The runner keeps its own `attention` list and the quarantine count in `ledger.json`. The server never reads them:
  nothing under `server/` reads `QuarantinedDirectories` or slot attention keys.
- `/api/session-runners` for server2 at 08:16Z showed `available:true, dispatchEligible:true, capacity:10,
  occupied:0`. The runner projection has no pool field, and the pipeline route computes `remaining` from seats.
- The only signals were per task. `RemoteWorkspacePreparer.cs:352-360` writes a `Held` event carrying the exact
  code, plus a WRN log line. The dispatcher's aged-hold escalation fired a WRN after 300 s and an **ERR after 900 s**
  for each of the four tasks (first ERR 04:00:47Z). Its reason is the generic
  `remote workspace preparation ... failed N time(s)`, with no `workspace_slot_pool_degraded`, so the attention feed
  (`AttentionService.cs:1399-1426`) showed four stuck tasks and no runner-level cause. CARD-2061 (in Review since
  late November) proposes the count, the limit and an alert at `limit - 1`. It has not landed.
- No push or Telegram alert exists for runner pool health. Whether an orchestrator read the attention feed in the
  window is not in evidence.
- The rc30 cut report saw the failure and misread it: "ws-13 and ws-16 were already quarantined". Its own cold reset
  had quarantined them. `workspace-slots cold-reset` exits 0 whatever the slot outcomes
  (`scripts/lib/Antiphon.Nightly/WorkspaceSlots.cs`: `failed` is set only on an HTTP failure). The other four
  quarantines came 27-36 minutes later, when leased slots released, after the cut task had reported.
- `docs/incident-runbook-server2-dispatch.md` section 2 says that no release route exists. That stopped being true
  with CARD-1960. The runbook names only the `bin-<card>` and lingering causes.

## Q4: why the rc cuts and rc runs did not find it

- **Windows Full cannot see it.** On Windows `CleanSlotAsync` runs `git clean -ffdx` (`RunnerWorkspaceSlotPool.cs:964-968`).
  The guard is Linux-only. `C0824WorkspaceSlotResetTests` and `C0824WorkspaceSlotRehomeTests` are excluded on
  Windows (`tests/test-execution-policy.json`, "Linux-only by construction"). `C0824WorkspaceSlotColdResetTests` is
  not excluded, so it runs on Windows through the git-clean branch.
- **The Linux tests never use real output.** `C0824WorkspaceSlotColdResetTests.cs:20` plants
  `src/P/bin/Debug/a.dll` and `node_modules/x/i`, which have no `refs` directory. `C2368_LegacyRefsStayProtected`
  *asserts* that `bin-c2368/refs` is refused. No test anywhere puts an `npm ci` tree or an MVC.Testing build through
  a cold reset.
- **The owed CARD-2368 Linux companion would not have caught it.** Its roster (`docs/release-gates.md` "Linux
  workspace slot layout and custody") is checkpoint-layout witnesses, the Reset/Rehome classes on scratch slots and
  three custody cases. It has no cold-reset row and no realistic tree. On rc30 it would most likely be green, because
  the CARD-2368 producer fix is present, while production quarantines. That last point is inference: the
  companion was not run for this investigation.
- **The rc procedure is itself the trigger.** `docs/release-gates.md` ("Workspace slots before an rc run") and the
  rc-qualification skill require the all-runner cold reset before every rc run. No step afterwards re-reads the open
  count. rc29 and rc30 each caused a stall.

## Recommended fixes, ranked

1. **Root cause: CARD-2420 round 2 (Code, S).** In `RunnerWorkspaceNoFollowDelete.cs`, classify `refs` as build or
   package output only on path segments strictly below `protectRepositoriesUnder`. A `.git` entry, `objects`,
   `packed-refs` and `refs` outside `node_modules`, `bin`, `obj` and `Debug|Release/net*` stay protected. Add the
   Review's witness (a slot root under a `bin` segment, where `bin-c2368/refs/heads/keep` is still quarantined). Then
   land and **roll the server2 runner image**: the fix lives in the runner and activates only through the image.
   The same rollout brings CARD-2403 to server2.
2. **Stop the rc procedure causing the outage: CARD-2503 (S).** Until (1) is in the server2 image, skip or limit the
   pre-run cold reset in `docs/release-gates.md` and in `.claude/skills/antiphon-rc-qualification/SKILL.md`. Make
   `WorkspaceSlots.cs` cold-reset exit non-zero and print `open=<n>/<limit>` on any `quarantined` outcome. Re-check
   the ledger after the pending leased resets.
3. **Detection: CARD-2061 (Review, M).** Project the open count and the limit into `/api/session-runners` and the
   pipeline `hosts` entry. Carry `workspace_slot_pool_degraded` into the dispatcher hold reason. Raise one
   deduplicated runner-level attention item at `limit - 1`.
4. **Qualification coverage: CARD-2504 (M).** Add a Linux witness with a real `npm ci` tree and an MVC.Testing
   native build through a warm release with a pending cold reset and through a direct cold reset. Add
   `C0824WorkspaceSlotColdResetTests` and the new witness to the companion roster.
5. **Safe automatic release: CARD-2369 (Backlog, M).** Recheck open `filesystem/reset|cold-reset` rows when the lease
   is settled, the branch or HEAD is reachable on freshly fetched origin, the tree is clean with no stash, and the
   holder scan is complete and empty. Then close them `Pushed` with an audit outcome (the same checks as
   `ReleaseQuarantineAsync` "Pushed"). Uncertain rows stay open. It needs `ScheduledExecute` or its own switch; server2
   runs with `ScheduledExecute=false`.
6. **Orchestrator pre-dispatch check (S, procedure).** Before dispatching to server2, and after every rc cut, read the
   ledger open count (the runbook section 2 `jq` one-liner). At 4 or more, release verified-`Pushed` rows first. Until
   (3) lands, this is the only reliable signal.
7. **Leaked leases: CARD-2451 (Backlog).** Release the five November leases so the pool and disk budget get their
   headroom back.

Immediate operational mitigation (no code): release the verified-`Pushed` rows. This is sibling c159b77f's task.
ws-11-d4 (`0eb08952`, unpushed 0f176688) must stay open or be handled `AcceptLoss` after its owner confirms. The
runbook's fallback, `Delegation:WorkspaceSlotRoles=none` (per-task mirrors), also restores dispatch at once.

## Remaining uncertainty

- Whether CARD-2403 would have auto-closed the ws-07 row with `ScheduledExecute=false` is not checked.
- Whether the CARD-2368 companion was ever run on rc29 or rc30 is not checked. It is reported as owed.
- The 2026-12-12 server2-temp incident in CARD-2420 (00:59-02:09Z) only coincides with the rc28 cold reset
  `3f5e0e15` (01:02:10Z). Its first row came before that reset, so the warm path (an ignored non-keep-list
  `bin-*`) also triggers it.

## Not done, noted

Fix idea, one line: CARD-2420 round 2, then a server2 runner image rollout, with the rc pre-run cold reset suspended
until then.
