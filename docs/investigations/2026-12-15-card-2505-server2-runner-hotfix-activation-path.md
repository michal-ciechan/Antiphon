# CARD-2505: getting the slot-clean fix into the server2 runner image now

Investigate task 2ddb10d0, 2026-12-15 (read-only; nothing was deployed, restarted or released).
Base `origin/master` `af3def3667a60d115d7821ce29a348cc8b18b642`.

## Outcome

**The brief's premise is out of date. There is no live rc30 run to protect.** Run `de89498e` (pin
`e1d5757982cf`, `rc/2026-12-07.30`) stopped at 2026-12-15T03:45:49Z with exit 1 at the repository-invariant gate.
Only 15 TRX were written, and no qualification process is running. The failure is fixed on master by `7b35d840f`.

The cheapest correct path is a **reviewed rc port onto `rc/2026-12-07.30`**: rc30 tip + `7b35d840f` + the CARD-2505
range. Then run the documented staged server2 rolling rollout at that new rc tip. This is option (b) made
policy-compliant: the result is an rc tip, not a side branch. Both picks apply cleanly. The rollout moves only the
runner. The server and its database are not touched. The fix serves new work about 45 minutes after `deploy-temp`
starts, whatever the drain time.

## Evidence

### Live state, read at about 12:35Z

| Item | Observation |
|---|---|
| Desktop server `GET /api/version` | `4468872feabb63ae8d788108e3eec4e89580c5de`. The canonical `C:\src\Antiphon` is on `master` at the same SHA. It is an ancestor of the rc30 tip. |
| `server2` status | `buildVersion=45a97f99ef44` (the rc23 tip, 2026-12-06), `acceptingNewWork=true`, `sessions=2`, `runnerSessions=2`, `queuedTasks=2`. Codex CLI 0.170.0. |
| `server2-temp` status | `retiredAt=2026-12-13T13:11:33Z`, offline, `sessions=0`, `queuedTasks=0`. Last `retire-temp` receipt: `c727770d67c6c6dc`, exit 0, 2026-12-13 21:49. |
| rc30 run `de89498e` | `C:\Antiphon\releases\state-de89498e\last-run.json`: `phase=final`, `exitCode=1`, `lastActivityAt=03:45:49Z`. Console: `repository-invariant-failed:session-runner/invariant-invariant-all-group-1`. The TRX shows 44 tests, 1 failed: `WindowsShellGuardAuditTests.Every_command_interpreter_literal_is_behind_a_windows_guard`, from two unreviewed `cmd.exe` literals in `HerdrPaneProcessCensusTests.cs:43,125`. No qualification, watch-qual or nightly process exists. |
| Fix for that failure | `7b35d840f` (master, 11:51Z). It is one test file with 5 insertions, and it is not on rc30. |

### (1) What the server2 runner image is built from

- `scripts/antiphon deploy-server2 --rolling --sha <40-hex> --phase <p>` takes an explicit SHA
  (`Server2RollingDeploy.cs:120-121`). The SHA may be left blank only for `retire-temp` (`:562-580`). Nothing in the
  driver or the bridge checks that the SHA is an rc tip, is on master, or equals the canonical HEAD.
- On the host, `ensure_checkout` (`scripts/c590-remote.sh:143-157`) runs
  `git fetch --filter=blob:none origin "$SHA"`, then `checkout --detach` and `reset --hard`. It refuses with
  `CheckoutShaMismatch`. So any SHA that is pushed to GitHub can be deployed.
- `build_server2_images` (`c590-remote.sh:1419-1431`) builds `antiphon-server2/session-testing:<sha12>` from
  `docker/session-runner-grok/Dockerfile` (it publishes only SessionRunner, PtyHost and FakeGrok, at `Dockerfile:39-41`).
  It also builds `antiphon-server2/server:<sha12>` for state-init, from the same checkout.
- The deploy tooling itself (`c590-remote.sh` and the bridge) is copied from the checkout that runs the CLI
  (`C590Bridge.cs:259,582`). The runner checkout's tracking branch is hard-coded to `master` (`C590Bridge.cs:482`,
  `Server2RollingDeploy.cs:1103`).

### (2) Policy: which SHA may be rolled

- `docs/docker-stack.md:5-7`: "The SHA deployed to AppHost and server2 is the current `rc/YYYY-MM-DD` tip, never
  master." The same rule appears in `docs/release-gates.md:38` and `:882`, and in `docs/orchestration-loop.md:420`
  and standing rule 7 (`:686`).
- `docs/docker-stack.md:21-23`, a rollout precondition: the running server's `/health` and `/api/version` must match
  that rc tip.
- `docs/release-gates.md:24-26` and `orchestration-loop.md:692` (rule 9): bug fixes for code already on the rc line go
  to master **and** to the rc line, as "a reviewed cherry-pick that makes a new rc tip". The strict name rule and the
  slot clean are on rc30, so CARD-2505 qualifies. The Merge-role procedure is in `release-gates.md:46-61`.
- No code gate enforces any of this, so there is no RepositoryInvariant or qualified-line check in the deploy path.
  The block is documentary only. No document requires a green qualification before a server2 runner roll. The
  qualification gates release tags. The "no rc pushes while a run is healthy" rule does not apply, because no run is live.
- Rolling a bare master SHA (`af3def3`) or a non-rc side branch breaks the "never master" rule. Making the picks an
  rc tip removes the conflict.

### (3) Runner-only scope, live sessions, stuck and leaked slots

- `deploy-server2` deploys the phone-home runner only, not the server or Postgres (`docker-stack.md` section
  "What `scripts/antiphon deploy-server2` deploys"). Compose for the runner and temp projects
  (`docker-compose.server2-runner*.yml`) has not changed since `45a97f99`, and `BUILD_SLOTS_SHA12` is pinned in
  `stack.env` (`c590-remote.sh:1020-1024`). So the build-slots broker should not be recreated. Still run the gate-1
  broker probe as documented.
- **Protocol skew.** From the server's SHA `4468872f` to master, nothing changed in `src/Antiphon.SessionRunner.Contracts`
  or `src/Antiphon.PtyHost.Protocol`. An rc30-based runner matches the server's contract. The current rc23 runner is
  older and still works against it.
- **This is not a small delta.** Any rc30-based image moves the runner from rc23 to rc30: 1157 commits, 34 files in
  the runner closure, and Codex CLI `0.170.0` → `0.177.4` (`docker/session-runner-grok/Dockerfile`, CARD-2437). That
  holds for options (a), (b) and master alike. It also carries CARD-2403 (`988948a64`, already on rc30). The smoke
  `codex --version` and the canary gates are the protection.
- **Live sessions.** They stay on the standing runner. `drain-old --wait-idle-minutes 240` waits for them. New work
  is redirected to temp (on the new image) as soon as `drain-old` sets `redirectTo=server2-temp`
  (`Server2RollingDeploy.cs:1319-1338`). At the 4-hour cap the operator's CARD-0934 authorization allows
  `runner-slots release` of the remaining server2 seats (`docker-stack.md` gate 5; exception in
  `orchestration-loop.md:85-90`).
- **ws-07, ws-08 and ws-12 (CARD-2509).** They stay stuck through `drain-old`. At `redeploy-old` the standing runner
  restarts and `StartAsync` → `RecoverAsync(null)` runs `SettleAsync` for every `Leasing` or `Releasing` slot
  (`RunnerWorkspaceSlotPool.cs` on master, at `RecoverAsync`). That check now uses the new nested-custody clean. A
  slot with no holder, no unpushed commit and no dirt resets to Free. Anything else quarantines and re-homes. The
  ledger survives because default `redeploy-old` keeps the main `work` volume.
- **The 5 leaked leases (CARD-2451) are not fixed by the roll.** `RecoverAsync(null)` keeps every `Leased` slot, and
  the refusal is server-side (Held `settlement_sync_episode_changed` debts in `WorkspaceSlotReleaseService`). They
  need the CARD-2451 fix or an operator route.
- **Expected but unverified.** Existing settled quarantines that hold only pushed, clean content may be removed by
  the new disposal path (`DisposeScheduledWorktreeAsync`, relaxed by CARD-2505 D-1).

### (4) Ordered commands, stop gates, duration and rollback

Prerequisite: a Merge-role task (Worktree, `--start-ref` = the rc30 tip `e1d5757982cf62f547ceef8ea1b301609dea5102`)
does the following:

- Cherry-picks `7b35d840f`, then `669a0c128^..af3def366` (`669a0c128 38d2fa085 b4c539375 1557cf4e2 8c4f24fed
  c2bce2f1f e4d4b4045 6c6651aa1 af3def366`). Both apply cleanly onto `e1d575798`, checked with
  `git merge-tree --write-tree`.
- Runs one warm build of `Antiphon.SessionRunner` and the tests.
- Runs the direct classes on Linux (server2): `C0824WorkspaceSlotResetTests`, `C0824WorkspaceSlotRehomeTests`,
  `C0824WorkspaceSlotOverflowTests` and `C1722GitTimeoutBudgetTests`, plus `WindowsShellGuardAuditTests`.
- Pushes `HEAD:refs/heads/rc/2026-12-07.30`. Call the result `R`.

CARD-2506 (`832d0fff2..f3aac6ab3`) is **not needed** in the image. Once CARD-2505 removes the name rule, the rename
is repository content only, and master-based tasks already carry it. It also changes `Antiphon.sln`.

Then, with `$sha = R`, from the canonical checkout (`ANTIPHON_API=http://localhost:17202`):

1. `scripts/antiphon deploy-server2 --rolling --sha $sha --phase check-census`, then `--phase check-host-jq`.
2. `scripts/antiphon verify-card0849-caches --case Fixture --sha $sha` and `--case Inventory --sha $sha`.
3. Broker probe (gate 1), then `--phase deploy-temp`. Before and after, the standing container ID and start time
   must be unchanged. Stop on `TempVolumesRetained`, `OldRunnerRedirectNotEligible` or a temp failure, with old left
   accepting.
4. Smoke `server2-temp`: `runner-drain status`, the ssh `codex --version`, `pwsh` and `dotnet` block, then a
   `Plan` canary with `--runner server2-temp`. A failure blocks the handoff.
5. `--phase drain-old --wait-idle-minutes 240`. **From here all new work runs the fix.** Roll back with
   `runner-drain clear --runner-id server2`.
6. `--phase redeploy-old` once the counters are zero. ws-07, ws-08 and ws-12 settle here.
7. Smoke `server2`, a canary with `--runner server2`, and `verify-card0849-caches --case Both --sha $sha`. On failure,
   `runner-drain drain --runner-id server2 --redirect-to server2-temp`.
8. `--phase drain-temp --wait-idle-minutes 240`.
9. `--phase retire-temp --dry-run`, then the apply within 900 s with
   `ANTIPHON_VOLUME_RETIREMENT_APPLY=enabled-<op>` and `--retirement-proof <op>`. Stop only on
   `RecycleUnpublishedWork`, `RecycleWorktreeDirty` or `registry-missing`.

**Duration.** These estimates come from the last rollout receipts in `C:\src\Antiphon\.antiphon\rolling-server2\`
for `45a97f99`:

- `deploy-temp` took about 13 minutes, including the image build (`c727c849be38f4b0`: 12:14→12:27 on 12-07).
- `redeploy-old` took about 15 minutes (`c7272766a080629c`: 16:51→17:06 on 12-12).
- Setup plus smoke and canary on each side add about 20 minutes each.
- So the fix serves new work at about +45 minutes, or about 1.5 hours including the Merge port.
- The standing runner is fixed after its drain (0 to 240 minutes) plus about 35 minutes.
- `drain-temp` and `retire-temp` run after that and do not delay the fix. The last cycle's retire took several
  attempts over about 8 hours.

**Rollback** at each gate is as listed above. After `redeploy-old`, there is no image rollback phase. Redeploy a
previous SHA through the same phases. The `45a97f99` image is retained only while its tag is live or kept
(`retire_superseded_server2_images`, `c590-remote.sh:1076-1100`). The server is never touched, so there is no DB
rollback.

### (5) Options compared

| Option | Image delta | Policy | Cost | Verdict |
|---|---|---|---|---|
| (a) Cut rc31 from master now, roll at the rc31 tip | rc30 + CARD-2505 + CARD-2500 (`Agents.Pty`) + CARD-2506 | Compliant. The precondition (server at the rc tip) needs an AppHost move across **5 new migrations** (`server/Migrations/20261214233114`…`20261215035957`) and a large review-engine client and server delta, which needs a DB snapshot first. | A full Windows run either way, about 10-11 h. rc30's run must be redone anyway. | Heavier activation, because it couples the hotfix to a server migration. |
| **(b) rc30 port (recommended)** | rc30 + CARD-2505 (+ a test-only invariant fix) | Compliant (rule 9). The server delta `4468872f`→R is client UI, tests and runner files only, with no migrations. | The Merge port plus the rollout above. Requalifying rc30 is optional and separate. | Smallest correct change. Fastest within policy. |
| (c) Roll master `af3def3` directly | Same as (a) for the runner | Breaks "never master". Needs an operator waiver. | Same rollout time as (b), without the port. | Do not use unless the operator waives the rule. |

## Remaining uncertainties

- The rc30-based runner content (34 files, Codex 0.177.4) has not been proven as a Linux production image. The
  smoke gates and both canaries are the first proof.
- The precondition at `docker-stack.md:21-23` (server at the rc tip) stays unmet unless AppHost is moved to R. The
  server's code is identical apart from the client UI and runner libraries. Record it as a disclosed deviation, or
  restart AppHost onto R. Moving the canonical checkout (on `master`) to an rc-only commit is outside this
  investigation.
- Whether the new disposal path removes existing quarantines automatically was not tested.
- Memory notes a pending CARD-2420: skip the pre-run cold reset on the next rc cut until the image has rolled.

## Not done, noted

- Fix idea: make `deploy-server2` refuse a `--sha` that is not the tip of an `rc/*` ref (a cheap guard for the
  documentary rule).
