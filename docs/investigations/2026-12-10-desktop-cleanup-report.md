# Desktop cleanup, 2026-12-10

Task 1d33362c (Custom), run under the operator's 2026-12-10 instruction "Clean things up". It follows the read-only census `docs/investigations/2026-12-10-desktop-disk-census.md` (branch `feat/card-task-d49acaac` at 667ae7750). Work ran 2026-12-10 08:24-08:35Z on the desktop. The 48-hour cutoff was taken at each check, about 2026-12-08T08:30Z.

## Result

| | Value |
|---|---|
| Free space on C: before (08:24:37Z) | 564,101,566,464 bytes (525.36 GiB) |
| Free space on C: after (08:34:31Z) | 577,335,455,744 bytes (537.69 GiB) |
| Free-space gain | 13,233,889,280 bytes (12.32 GiB) |
| Worktrees removed | 11, total 13,987,567,435 bytes (13.03 GiB) |
| Stale build output removed | 1 directory, 261,403,162 bytes (0.24 GiB) |
| File bytes removed in all | 14,248,970,597 bytes (13.27 GiB) |
| Eligible worktrees skipped | 2 (5.12 GiB) |

The free-space gain is about 1 GB smaller than the sum of the removed file lengths. Live builds and runs were writing to C: during the same 10 minutes, and file lengths are not the same as allocated clusters. The 40 GB stop limit was not reached: the eligible list ran out first.

## Method

The list was rebuilt from scratch rather than taken from the census. Every directory under `C:\Antiphon\worktrees` (225 in all) was checked. A worktree was removed only if every check below passed. Each check ran again, one directory at a time, right before that directory was removed.

1. **Path.** The leaf matches `^card-task-[0-9a-f]{8}(-rc)?$`, the parent is exactly `C:\Antiphon\worktrees`, `[IO.Path]::GetFullPath` equals the literal string, and the path is a directory and not a reparse point.
2. **Task.** The first line of `scripts/antiphon delegate status <id>` shows Succeeded, Failed or Canceled, and `GET /api/agent-tasks/<id>` gives the same status. `completedAt` is more than 48 h ago. No live task (Queued, Dispatched, Working or Blocked, fleet-wide) has the directory as its `worktreePath` or `workingDirectory`.
3. **Age.** No file or directory in the tree, reparse points excluded, was written in the last 48 h.
4. **Git.** `git status --porcelain` is empty and HEAD is unchanged since the scan. After `git fetch origin` in the owning repository, HEAD is contained in a remote branch that `git ls-remote` confirms still exists, or is an ancestor of `origin/master`. The owning repository comes from the gitdir pointer in the worktree's `.git` file.
5. **Holders.** `handle.exe` is not installed and the session is not elevated. Two checks covered this:
   - Read checks. Each process's current directory was read from its PEB, and its command line and executable path were checked. This worked for 269 of 463 processes. Of the 194 that could not be read, most are services. Three are elevated `grok` sessions; `~\.grok\active_sessions.json` puts them in `C:\Users\lndco` (two) and `C:\src\school-revision`. One is a session-0 `python.exe` service.
   - **Rename probe**, the deciding check. Just before removal, each directory was renamed to `<leaf>.holdprobe-1d33362c` and back with `[IO.Directory]::Move`. Windows refuses that rename when any process has the directory as its current directory or has a file under it open. The probe was added beyond the brief, which listed `handle.exe`, process cwd and Restart Manager as holder checks, because those cannot see the unreadable processes.
6. **Removal.** A registered worktree was removed with `git -C <owning repo> worktree remove <dir>` (no `--force`). An orphan was removed with `Remove-Item -LiteralPath <dir> -Recurse -Force`, and only after its contents were shown to match a pushed commit. Afterwards the path was confirmed gone.

**The orphan content check** (`card-task-c490e425`). Its gitdir admin directory `C:\src\Antiphon\.git\worktrees\card-task-c490e425` no longer exists, so `git status` cannot run in it. The check built a throwaway index in the session scratchpad with `GIT_INDEX_FILE=<tmp> git --git-dir=C:/src/Antiphon/.git --work-tree=<dir> read-tree <sha>`, then ran `update-index --refresh`, `diff-files` and `ls-files --others --exclude-standard`. The SHA was the task branch tip `origin/feat/card-task-c490e425` = `5e9514d0`. The result was 0 modified or deleted files and 0 untracked, unignored files, so the directory is exactly that pushed commit plus ignored build output. The main repository's own index and HEAD were not touched.

## Removed

### A. Worktrees (11)

| Path | Bytes | Files | Task | Status | Completed (UTC) | Newest file (UTC) | HEAD | Contained in | How removed |
|---|---:|---:|---|---|---|---|---|---|---|
| `C:\Antiphon\worktrees\card-task-0726e42d` | 5,388,577,687 | 6,191 | 0726e42d | Canceled | 2026-10-10 09:59 | 2026-10-05 23:23 | `fb06b0ae3caa06ce28d16757a9ad1d6472b49eca` | `origin/feat/card-task-0726e42d` | `git -C C:\src\markdown-package worktree remove` |
| `C:\Antiphon\worktrees\card-task-f9b2fba6` | 5,207,474,437 | 21,332 | f9b2fba6 | Succeeded | 2026-12-08 07:21 | 2026-12-08 07:21 | `d33225b9385cb2a9027b17c644ee57ad88ab645e` | `origin/feat/card-task-52b99a38`, `-5fa4bdaf`, `-7e418f3b`, `-a81d5203` | `git -C C:\src\Antiphon worktree remove` |
| `C:\Antiphon\worktrees\card-task-a6fe70f2` | 1,578,476,147 | 4,634 | a6fe70f2 | Succeeded | 2026-10-05 23:08 | 2026-10-05 23:07 | `fbca3189e6cdf9d833da2d1a88f1d2ad083afd5b` | `origin/feat/card-task-a6fe70f2`; ancestor of `origin/master` | `git -C C:\src\markdown-package worktree remove` |
| `C:\Antiphon\worktrees\card-task-c490e425` | 1,294,635,972 | 43,893 | c490e425 | Succeeded | 2026-10-29 11:52 | 2026-10-31 10:23 | `5e9514d0253aad1ee3a14a5b2766fb39702bd824` (content-verified, orphan) | `origin/feat/card-task-c490e425` (+4 other feat branches) | `Remove-Item -LiteralPath -Recurse -Force` (orphan: not registered, admin dir gone) |
| `C:\Antiphon\worktrees\card-task-f84036d4` | 258,211,269 | 13,719 | f84036d4 | Succeeded | 2026-12-07 23:07 | 2026-12-07 21:50 | `2657344218a2402456c7b37f0eb5fea6742b76a1` | `origin/rc/2026-12-07.24` to `.27`, 5 feat branches, `origin/track-compaction-facts` | `git -C C:\src\Antiphon worktree remove` |
| `C:\Antiphon\worktrees\card-task-1893101c` | 71,183,780 | 1,580 | 1893101c | Succeeded | 2026-10-05 20:35 | 2026-10-05 20:33 | `1d08ff42db131d7385695be792b487e797f0667a` | `origin/master` (ancestor) | `git -C C:\src\markdown-package worktree remove` |
| `C:\Antiphon\worktrees\card-task-e6f03caf` | 71,183,387 | 1,580 | e6f03caf | Succeeded | 2026-10-05 08:49 | 2026-10-05 08:48 | `1d08ff42db131d7385695be792b487e797f0667a` | `origin/feat/card-task-e6f03caf`; ancestor of `origin/master` | `git -C C:\src\markdown-package worktree remove` |
| `C:\Antiphon\worktrees\card-task-cf18faac` | 70,879,169 | 1,576 | cf18faac | Succeeded | 2026-10-05 23:38 | 2026-10-05 23:35 | `fbca3189e6cdf9d833da2d1a88f1d2ad083afd5b` | `origin/master` (ancestor) | `git -C C:\src\markdown-package worktree remove` |
| `C:\Antiphon\worktrees\card-task-18d59e3e` | 34,657,488 | 1,243 | 18d59e3e | Succeeded | 2026-10-04 22:18 | 2026-10-04 22:18 | `ea77c7dbbf78e3afa7d711b8aced3f7e5590fe77` | `origin/feat/card-task-18d59e3e`; ancestor of `origin/master` | `git -C C:\src\markdown-package worktree remove` |
| `C:\Antiphon\worktrees\card-task-704c7117` | 6,381,944 | 363 | 704c7117 | Succeeded | 2026-09-11 15:47 | 2026-09-11 15:46 | `ea970d249cb7ff22e434774181d05bb4af2ae583` | `origin/salvage/card-task-704c7117` | `git -C C:\src\markdown-package worktree remove` |
| `C:\Antiphon\worktrees\card-task-66eec4dd` | 5,906,155 | 360 | 66eec4dd | Succeeded | 2026-09-11 15:53 | 2026-09-11 15:52 | `3ab4e4fa022d921fb0534a9fad88d1419a02c670` | `origin/salvage/card-task-66eec4dd` | `git -C C:\src\markdown-package worktree remove` |

Every row passed the rename probe, and no row had a readable holder. The local `feat/card-task-*` branches were left in place, since `git worktree remove` does not delete branches.

### B. Stale build output (1)

| Path | Bytes | Files | Newest file (UTC) | Owner | How removed |
|---|---:|---:|---|---|---|
| `C:\src\Antiphon\tests\Antiphon.Tests\bin` | 261,403,162 | 1,217 | 2026-07-16 20:56 | Default build output of `Antiphon.Tests` in the main checkout. Git ignores it (`check-ignore`), it holds 0 tracked files and contains no reparse points. | Rename probe, then `Remove-Item -LiteralPath -Recurse -Force`, done 08:34:17Z |

## Skipped

### Eligible by status and age but skipped (2)

| Path | Bytes | Task | Reason |
|---|---:|---|---|
| `C:\Antiphon\worktrees\card-task-e3922461` | 3,600,836,071 | e3922461, Succeeded 2026-10-05, markdown-package, HEAD `db190172` on `origin/feat/card-task-e3922461`, clean | **Held.** The rename probe failed with "Access to the path is denied", so some process has the directory or a file under it open. No readable process has it as its cwd, on its command line or among its loaded modules, so the holder is one of the unreadable (elevated or service) processes. It was not retried. The directory is untouched at its original path. An elevated `handle.exe` run, or a retry after a logoff or reboot, would settle it. |
| `C:\Antiphon\worktrees\card-task-a7b2b64a-rc` | 1,715,148,715 (12,278 files) | a7b2b64a, Succeeded 2026-10-23 (Debug, "Unmatched projects fix continuation on desktop") | **HEAD cannot be confirmed as pushed.** This is an orphan: it is not registered, and its admin dir `C:\src\Antiphon\.git\worktrees\card-task-a7b2b64a-rc` is gone, so its HEAD cannot be read. The task report says the rc picks prepared in it (`136145f6`, `d47b1812`, `069470f6`) were **not pushed**. `git branch -r --contains` finds no remote branch for `069470f6` or `136145f6`. The task's registered path is `card-task-a7b2b64a` (no `-rc`), and its newest file (2026-11-01) is later than the task's completion. The evidence bundle the report cites, `C:\Antiphon\evidence\task-a7b2b64a`, still exists. |

Both byte figures are file lengths. The one for `a7b2b64a-rc` comes from the 08:25Z scan pass, since no removal-time recount was made for it.

### Not eligible (rest of `C:\Antiphon\worktrees`)

| Reason | Dirs |
|---|---:|
| Task completed less than 48 h ago | 184 |
| Task not terminal: Blocked | 5 |
| Task not terminal: Queued | 5 |
| Task not terminal: Dispatched (this task, 1d33362c) | 1 |
| Referenced by a live task: `card-task-5f12aed8`, Dispatched at list time and Succeeded at 08:26Z, so it is also younger than 48 h | 1 |
| No task id. Out of scope or unowned: ten `.card-task-*.removing-*` (owned by the guarded removal path), `.c2379-baseline-3e1e0da1` (baseline of Blocked 3e1e0da1), `.antiphon`, `.antiphon-test-evidence`, `.retained`, `card-CARD-0004`, `land` | 16 |

Nothing outside the two classes in scope was touched. That includes `.git` directories, `land-verify`, `C:\Antiphon\releases`, evidence, rolling-server2, Docker and the main checkout's own files.

## Bytes freed per class

| Class | Items | Bytes | GiB |
|---|---:|---:|---:|
| A. Finished-task worktrees (registered, `git worktree remove`) | 10 | 12,692,931,463 | 11.82 |
| A. Finished-task worktree (orphan, `Remove-Item`) | 1 | 1,294,635,972 | 1.21 |
| B. Stale `tests\Antiphon.Tests\bin` | 1 | 261,403,162 | 0.24 |
| **Total** | **12** | **14,248,970,597** | **13.27** |

## Notes for follow-up

- **More becomes eligible soon.** Per the census, tasks completed on 2026-12-08 hold about 9.4 GB and pass 48 h during 2026-12-10. Tasks completed on 2026-12-09 hold about 40.9 GB, including `card-task-aa1e3e1a` at 10.25 GB, and pass 48 h on 2026-12-11. Rerunning this procedure on 2026-12-11 after about 08:30Z should free more than any other single step.
- **Holder detection needs elevation.** Without elevation or `handle.exe`, about 40% of processes cannot be read. The rename probe is a dependable substitute, but it cannot name the holder (see `card-task-e3922461`).
- **Desktop cleanup does not run for settled tasks.** All of the removed worktrees belonged to settled tasks whose desktop cleanup had never started. The census reported the same (`cleanup: NotStarted`).

--- next stage ---
next: none
handoff: none
artifact: docs/investigations/2026-12-10-desktop-cleanup-report.md
