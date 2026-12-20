# CARD-2623 Holder probe exits 1 'scan incomplete' when a thread exits during the scan

Planning base `0b0d7aeab0dcbad34b83ec750e08b6afbbf60c0b` (equal to `origin/master` at the check, 2026-12-20). Line numbers are at that commit.

## Recheck: the defect is still on master

`docker/session-runner-grok/antiphon-workspace-holder-probe.c` has one commit, `838d95234d` (the CARD-1677 introduction). CARD-2403 (`283825ed83`, `50ed007caa`) changed only the C# caller. It records `budgetMs`, `exit`, `timedOut` and `stderr`, which is why the incident row reads `exit=1 timedOut=false stderr=`. No ref on origin changed the `.c` file after 2026-12-15 (`git log --remotes --since=2026-12-15 -- <file>` is empty). CARD-2537, 2619, 2631, 2635 and 2546 (landed) and CARD-2625, 2626, 2627 and 2630 (in flight) do not touch the probe. CARD-2627 covers how the runner classifies an incomplete result, and it names this card as the probe's root cause. The two cards do not overlap.

## Root cause (measured)

`antiphon-workspace-holder-probe.c:87-88`:

```c
int cwd = observe(task, "cwd", path, length);
if (cwd < 0 && !cannot_hold(task)) *complete = false;
```

Every other read in the probe treats `ENOENT`/`ESRCH` as gone (`gone()`, `:27`). The `cwd` read ignores errno. A failed read is accepted only if `cannot_hold` sees the thread as `Z`, `X`, a kernel thread, or no longer has a `stat` file. In the kernel's `do_exit`, `exit_fs()` sets `task->fs = NULL` well before `exit_notify()` sets `EXIT_ZOMBIE`. The final `fput` work (`exit_task_work`) runs between those two steps. During that window, readlink of `/proc/<pid>/task/<tid>/cwd` returns `ENOENT` (`proc_cwd_link`), and `stat` still shows `R` or `S`. The probe calls that incomplete and exits 1. Thread churn causes this on any host, for example .NET thread-pool threads retiring.

Reproduced on server2, 2026-12-20, in nested Docker (`mcr.microsoft.com/dotnet/aspnet:9.0` + gcc, root in the container, default caps). The probe was instrumented to print `__LINE__` and errno at each `complete = false`. It ran 300 times against an empty directory while a churn program kept four processes creating and joining 16 short threads and forking short children:

| Build | Runs | exit 0 | exit 1 | Failure sites |
|---|---:|---:|---:|---|
| base `:88` | 300 | 239 | 61 | 74 × `L88 errno=2` and nothing else |
| `:88` with `!gone(errno)` | 1500 | 1500 | 0 | none |

The other candidate sites never fired in 1,800 runs. Those are `readdir` `ENOENT` on a dead task's `task/` or `fd/` directory (`:100`, `:123`) and `EACCES` from a task reaped between lookup and access check (`:105`). The fix below does not touch them. The new stderr line makes any future occurrence diagnosable.

## Ground truth

| Card assumes | Code / measurement | Implication |
|---|---|---|
| Exit 1 means a readlinkat/readdir failed with an errno other than ENOENT/ESRCH. | Partly wrong. `:88` drops the errno, so a `cwd` `ENOENT` counts as incomplete unless `stat` already shows `Z`/`X`. The measured failures are all `cwd` `ENOENT`. | Fix the errno handling at `:88`. |
| Or the probe did not see its observer pid. | The observer is the runner's own pid (`WorkspaceSlotSeams.cs:152`, `Environment.ProcessId`), and the runner is alive for the whole scan. This never appeared in the repro. | No change. The new stderr line names it if it ever happens (`site=observer`). |
| A race with a process exiting. | Confirmed. The exiting unit is a thread, between `exit_fs` and `EXIT_ZOMBIE`. | Count that read as gone. |
| The pid and errno behind an incomplete scan are not logged. | The probe writes nothing to stderr. CARD-2403 already carries stderr, bounded to 200 characters with CR/LF folded, into the quarantine detail (`RunnerWorkspaceSlotPool.cs:1052-1062`) and the warning (`:1044`). | Write one stderr line from the probe. No C# change. |
| Effect: a clean directory quarantined as filesystem/reset. | The CARD-2403 reset retry (2 extra scans) narrows this but does not close it under churn, and CARD-2627 shows the custody/lingering path too. | Removing the false exit 1 at the source helps both paths. |

## Decisions

- **D-1. Count a `cwd` read that fails with `ENOENT`/`ESRCH` as gone.** At `:87-88`, save errno right after `observe` and mark the scan incomplete only when `!gone(error) && !cannot_hold(task)`. Why: `proc_cwd_link` returns `ENOENT` only when the thread has dropped its `fs` (exiting) or the task is gone. Either way it cannot pin the directory through its cwd. Its descriptors and the other threads are still scanned separately. Recommended. Rejected:
  - Retry the whole walk inside the probe. It hides other failures and competes with `alarm(4)`.
  - Treat `PF_EXITING` as `cannot_hold`. An exiting thread can still hold descriptors before `exit_files`, so this would skip a successful match.
  - Also change `:100`/`:123`/`:105` now. They have zero measured occurrences, and CARD-2590 says keep it simple. The D-2 line makes them diagnosable, and they become a follow-up card if they show up.
- **D-2. On a non-zero incomplete exit, write one stderr line naming the first failure.** Format: `holder-probe: incomplete site=<site> pid=<pid> tid=<tid> errno=<n> failures=<count>`. The sites are `proc-list`, `process`, `task-list`, `task`, `cwd`, `fd-dir`, `fd-list`, `fd`, `stdout` and `observer`. For `observer`, use `pid=<observer> tid=0 errno=0`. Numbers only. Never a link target, a command line or a path. That keeps the probe's contract (`:17`, "never a proc link or command line"), and the line stays under CARD-2403's 200-character bound. Stdout keeps exactly the `pid c|f` lines, so the C# parser (`WorkspaceSlotSeams.cs:169-178`) is unchanged. Implementation: replace each `complete = false` with a small `note(site, pid, tid, error)` that records the first failure and counts all of them. Pass `pid` and `tid` into `scan_thread`. Recommended. Rejected: one line per failure (unbounded, and CARD-2403 truncates it anyway), and naming the process (`comm`/argv leaks; the C# side already resolves holder argv0).
- **D-3. The witness is a real-kernel race harness in nested Docker, run as a checkpoint command row.** Server2 has no host C compiler. Nested Docker (legacy builder 27.5.1) can build with gcc in about 40 s cold. Recommended. Rejected:
  - A fault-injection build that redefines `readlinkat`/`readdir`. It is deterministic, but it simulates the errno instead of the kernel's behavior, and it is more code.
  - A TUnit test against `/usr/local/lib/antiphon-workspace-holder-probe`. That tests the deployed image and cannot go red to green on a branch.
  - Statistics alone: the base fails at about 20% per run. 300 runs make a false green on the base about 0.8^300, which is effectively zero.
- **D-4. Harness location.** Add `docker/session-runner-grok/holder-probe-race.Dockerfile` (the name is not `Dockerfile`, so `SourceRevisionStampContractTests.PackagingSurfaces` does not enumerate it), `holder-probe-race.sh` and `holder-probe-race-helper.c`, built with context `docker/session-runner-grok`. The production `Dockerfile` and image are unchanged, and the image build does not run the harness. Rejected: a stage in the main `Dockerfile`. `CustodyHelperContractTests` parses its stages, and the legacy builder builds every earlier stage for `--target`. Add `docker/session-runner-grok/holder-probe-race.Dockerfile text eol=lf` to `.gitattributes`, as for the main Dockerfile at `:65`. `*.sh` is already LF (`:13`).
- **D-5. No C# change and no new retry in `RunnerWorkspaceSlotPool`.** CARD-2403's retry and observation stay as they are. CARD-2627 owns classification and recheck.
- **D-6. Documentation.** Add one sentence after the probe paragraph in `docs/docker-stack.md` (`:1203-1210`): a `cwd` read that fails because the thread has exited counts as gone, and an incomplete exit writes one stderr line (site, pid, tid, errno, count) that appears in the quarantine detail.
- **D-7. Activation is the next runner image.** The fix reaches server2 only through the staged runner rollout (`docs/docker-stack.md#staged-server2-rolling-rollout-card-0934`). A master land is not activation, and this card restarts nothing.

## Risks

- **Custody (main risk).** A wrong "gone" could miss a real holder. D-1 accepts only `ENOENT`/`ESRCH` from the `cwd` link. For a live thread with an `fs`, `proc_cwd_link` cannot return `ENOENT`, and a deleted cwd reads as `"<path> (deleted)"`, which still matches (`:79-81`). H-2 below proves that a live but unreadable thread (`EACCES`) still exits 1, and H-3 proves that a cwd holder is still reported.
- **Availability.** This is the reason for the card: false quarantines use up the pool limit of 4. It is fixed only after the image rollout.
- **Secrets.** The stderr line carries numbers only (D-2).
- Authorization and data integrity: none.
- No session waits for input, so there is no release deadline to state.

## Slices

One code slice after the witness commit.

| Slice | Files | Outcome |
|---|---|---|
| S0 (witness, red) | `docker/session-runner-grok/holder-probe-race.Dockerfile`, `holder-probe-race.sh`, `holder-probe-race-helper.c`, `.gitattributes` | CP-1 runs and exits non-zero on the unchanged probe: `FAIL H-1` (incomplete count > 0) and `FAIL H-2` (empty stderr), `PASS H-3`. Commit and push before S1. |
| S1 (fix, green) | `docker/session-runner-grok/antiphon-workspace-holder-probe.c` (D-1, D-2), `docs/docker-stack.md` (D-6) | Same CP-1 exits 0 with `PASS H-1`, `PASS H-2`, `PASS H-3`. |

Existing tests affected under [CARD-1782](../../testing-and-build.md#impacted-classes-card-1782): none expected. No migration, public DTO or route, operation label, remote script function or statement budget changes. `tests/derived-impact-index.json` lists no reader of the probe `.c`. Code runs `scripts/antiphon impacted-classes --path docker/session-runner-grok/antiphon-workspace-holder-probe.c,docs/docker-stack.md,.gitattributes --json`. For any class it returns, Code adds only the directly reading method(s) as an extra row and says so. It does not run whole hub suites.

## Verification design

The harness is witness-first. Code commits S0 and runs CP-1 at the S0 commit, which must exit non-zero with the red lines above. Then Code commits S1 and runs the same CP-1, which must be green. Code reports both runs, the SHA each one verified, and the PASS/FAIL lines. Before the first run, validate the table with `scripts/antiphon checkpoints import --plan <this plan>`. A row that exits 0 on the S0 commit is not red, and Code stops and reports it.

### Harness

**`holder-probe-race.Dockerfile`**

- `FROM mcr.microsoft.com/dotnet/aspnet:9.0`, the same base as the production `custody-placement-build` stage.
- `apt-get install gcc libc6-dev`.
- `COPY antiphon-workspace-holder-probe.c holder-probe-race-helper.c holder-probe-race.sh`.
- Compile the probe with the exact production line: `-std=c11 -O2 -Wall -Wextra -Werror -D_FORTIFY_SOURCE=2 -fstack-protector-strong -fPIE -pie -Wl,-z,relro,-z,now`. A warning in the fix then fails the build exactly as the image build would.
- Compile the helper with `-O2 -pthread`.
- `CMD ["sh", "/holder-probe-race.sh"]`.

**`holder-probe-race-helper.c`** has three modes, chosen by argv[1]:

- `churn`: four forked children loop creating and joining 16 threads that sleep 0-200 µs, while the parent loops fork, `usleep` and `_exit` for short-lived children.
- `nondumpable <ready-file>`: `prctl(PR_SET_DUMPABLE, 0)`, `chdir("/")`, create the ready file, `pause()`.
- `cwd <dir>`: `chdir(dir)`, `pause()`.

**`holder-probe-race.sh`** runs as root in the container. It has default Docker caps and no `CAP_SYS_PTRACE`. It does `mkdir /scan` and runs three cases:

| Case | Setup | Assertion | Base (S0) | Fixed (S1) |
|---|---|---|---|---|
| H-1 churn | Start `churn`, sleep 1 s, run `probe /scan $$ 0` 300 times, check `kill -0` on churn, kill it. | Every run exits 0 with empty stdout, and churn was still alive at the end. Print `exit1=<n>`. | FAIL, about 60 exit 1 | PASS, 0 |
| H-2 unreadable live thread | Start `nondumpable <ready-file>` as pid H. Wait, with a 5 s bound, for the ready file, which the helper creates only after `prctl` and `chdir`. Run the probe once. | Exit 1, empty stdout, and stderr is exactly one line matching `^holder-probe: incomplete site=cwd pid=H tid=H errno=13 failures=[1-9][0-9]*$`. | FAIL, stderr empty | PASS |
| H-3 cwd holder | Start `cwd /scan` as pid C. Run the probe once. | Exit 0, stdout exactly `C c`, stderr empty. | PASS (guard) | PASS |

The script prints `PASS H-n` or `FAIL H-n <detail>` for each case and exits 1 if any case failed. The observer argument is the script's own pid (`$$`), which stays alive.

H-2 guards against a fix that also swallows `EACCES` (that would exit 0), and against a diagnostic that leaks text. H-3 guards against stdout pollution, which the C# parser would treat as incomplete, and against a lost holder.
### Checkpoints

Lane: server2 (Linux, nested Docker). Do not run on Windows. The row is a command row, so `Min` is `n/a` and `Build` is `n/a`. The row takes its own build slot.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---:|---|
| CP-1 | S1 | n/a | probe-race | `docker build -q -t antiphon-holder-probe-race -f docker/session-runner-grok/holder-probe-race.Dockerfile docker/session-runner-grok && docker run --rm antiphon-holder-probe-race` | H-1, H-2, H-3 | PASS H-1, PASS H-2, PASS H-3; exit 0 (red at S0: FAIL H-1, FAIL H-2, PASS H-3; exit 1) | n/a | 3 | true |

`Serial` is true because H-1 is a timing race. Overlapping rows add load that only makes the base fail more, but serial keeps the green run's evidence clean.

## Performance budget

- **Selection.** One command row (CP-1). No TUnit project, and no `Antiphon.Tests` or `Antiphon.SessionRunner.Tests` build. Projects downstream of the change: none, because the C file is not part of any .NET project.
- **Measured** on server2, 2026-12-20, at base `0b0d7aeab0`, with the host running other tasks:
  - Cold `docker build --no-cache` (apt gcc + compile + 50 probe runs): 40.6 s.
  - Warm rebuild with a cached apt layer, compile, and 300 instrumented runs under churn: 4.9 s.
  - The same with 1,500 runs: 8.1 s. That is about 4 ms per probe run under churn.
- **Phase budgets.**
  - Image build: cold about 45 s (apt download), warm under 10 s. The apt layer caches across runs, and editing the `.c` reruns only the compile.
  - Container start: about 1 s.
  - H-1: about 1 s of churn warm-up plus 300 runs × about 5 ms, so under 5 s.
  - H-2 and H-3: under 1 s each, plus the bounded 5 s ready wait.
  - Teardown: `docker run --rm` exit.
  - Build-slot wait is reported separately.
- **Process starts.** H-1 starts 1 churn helper, its 4 workers, continuous short forks, and 300 probe execs. H-2 and H-3 each start 1 helper and 1 probe. Windows is not applicable: the row is server2-only.
- **Timeouts.** Each probe keeps its native `alarm(4)`. The ready wait is 5 s. The row deadline is derived by the checkpoint tool from `EstimatedMinutes` = 3. That is about 2× the cold p95 of about 60 s, rounded up to whole minutes. `checkpoints import` derives a 15 minute row deadline (the tool minimum) and imports the table cleanly (1 row, `isCommand: true`, checked at planning). No product deadline is exercised, so there is no fake clock. No per-test timeout attribute applies.
- **Shared setup.** The image build is the once-per-row setup. Cases run sequentially in one container and isolate by pid. No database and no testcontainer.
- **Recording.** The row console in the checkpoint run folder holds the PASS/FAIL lines and `exit1=<n>`. Generated evidence stays ignored.
- Nothing is expected to run over 30 minutes. If anything does, it gets a Debug card.

Planning-time check of the H-2/H-3 premise on the unchanged probe, in the same nested-Docker image: H-2 gave `exit=1`, empty stdout, empty stderr, so it is red only on the stderr line. H-3 gave `exit=0`, stdout `13 c`, empty stderr.
