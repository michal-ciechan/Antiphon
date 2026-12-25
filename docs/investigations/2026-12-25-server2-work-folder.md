# What fills /work on server2 (2026-12-25)

Task 709b7698, Investigate, read-only. No card id on the task. Nothing was deleted, moved, fetched into this note's measurements, or committed except this file. Observations 2026-12-25 17:19Z–17:35Z from inside `antiphon-runner-session-runner-1`. `df -hT` at the start: one ext4 LV, 902G size, 488G used, 378G free, 57%, mounted at `/work`, `/tmp`, and `/state`.

## Outcome

`/work` is 288,549,343,232 bytes (268.74 GiB). `/work/worktrees` is 270,422,839,296 bytes (251.85 GiB), 21 slot directories and no `task-<8hex>` mirrors. `/work/retained` is 15,798,587,392 bytes (14.71 GiB) across 1,939 task folders. The volume's other 180 GiB of `df` usage is not in these three mounts and was not walked.

`RunnerWorktreeRetention:Execute=false` does not explain this tree. That switch only retires `/work/worktrees/task-<8hex>` mirrors, and there are none. The bytes are phone-home slot directories, including 10 open quarantines still on disk.

## Sizes and times

| Path | Bytes | GiB | Walk | Clock (UTC) |
|---|---:|---:|---|---|
| `/work` | 288,549,343,232 | 268.74 | `du -xhd0` | 17:35:26–17:35:42 (16s, warm) |
| `/work/worktrees` | 270,422,839,296 | 251.85 | `du -xhd1` | 17:19:18–17:19:31 (13s, after the parent walk) |
| `/work/retained` | 15,798,587,392 | 14.71 | `du -xhd1 --block-size=1` | 17:19:51–17:19:53 (2s) |
| `/work/repos` | 942,116,864 | 0.88 | `du -xhd1 --block-size=1` | inside 17:26:50–17:27:10 |
| `/tmp` | 20,389,523,456 | 18.99 | `du -xhd1` | 17:21:51–17:22:36 (45s) |
| `/state` | 21,939,281,920 | 20.43 | `du -xhd1 --block-size=1` | inside 17:26:50–17:27:10 |

The cold `du -xhd1 /work` completed before the timed recount and printed the same shape: worktrees 252G, retained 15G, repos 897M, debug-evidence 736M, evidence 516M, review-evidence 113M, merge-evidence 37M, code-evidence 18M, workspace-bindings 8.6M, test-evidence 5.6M, workspace-slots 512K, cache 612K, worktrees-retiring 4K. No walk was stopped at 15 minutes.

`/tmp` above 100M: `claude-1654` 8.2G, `f25f2eb8-vVD0tXYN` 2.4G, `antiphon-36404b5a-s1-MMedzmA0` 1.1G, `node-compile-cache` 1017M, `a8521b38-PBXvwJwF` 851M, `aslot-a2367661` 705M, `aslot-6c153093` 407M, plus several `antiphon-*-master` / `*-base` clones of 333–356M. `/state`: session-runner 10,124,718,080; codex 6,641,119,232; grok 2,778,959,872; claude 2,182,131,712; runner-logs 197,939,200; logs 8,445,952.

The git object store is `/work/repos/antiphon` (942,112,768 bytes). Slot directories are linked worktrees of that repo. Their size is working-tree files, not objects.

## Slot directories

Ledger `/work/workspace-slots/ledger.json` (518,759 bytes, mtime 17:32Z): 35 slots, 6 Leased, 5 Free, 24 Retired. 192 quarantine rows, 11 open, recorded 178,241,609,211 bytes (166.00 GiB). One open row, `ws-06-d16` (12.93 GiB recorded), is absent. The 10 present quarantines are 10 of the 21 directories.

Disk bytes are `du`. Ledger bytes are the row's `Bytes`. Git is `GIT_OPTIONAL_LOCKS=0` with `--no-optional-locks`: `rev-parse`, `symbolic-ref`, `rev-list --count HEAD --not --remotes=origin`, `diff-index`, `diff-files`, `ls-files --others --exclude-standard`. Index mtimes did not change. "On origin" means contained in `refs/remotes/origin/*` in this repo, not a new `ls-remote`.

| Path | GiB | Ledger class | Git |
|---|---:|---|---|
| ws-06-d15 | 30.53 | filesystem/reset, automatic `unproven_content` (`clean: changed_since_inventory: esbuild/bin/esbuild`) | detached `66d8be76`, ahead 0, clean |
| ws-16-d14 | 29.60 | filesystem/reset, error `lingering: pid=2554 argv0=find`. Pid 2554 is dead. Not auto-recheckable | detached `6d2c10fe`, ahead 0, clean |
| ws-25-d7 | 21.94 | filesystem/reset, same esbuild `unproven_content` | detached `f824f5f1`, ahead 0, clean |
| ws-29-d5 | 22.28 | custody/nested_unknown | detached `39adf4bc`, ahead 0. Nested `.antiphon/r76ae/repo` HEAD `5ac8870f` ahead 1, 270,336 bytes |
| ws-30-d2 | 13.98 | custody/unpushed, commit `d10d17c8` not on origin | branch `feat/card-task-0866aa4e-r2` tip `0e2aadee` ahead 0, clean. `d10d17c8` is not an ancestor of HEAD; one reflog hit. Subject: Merge into `feat/card-task-0866aa4e` (2026-12-25 09:57Z) |
| ws-06-d17 | 13.72 | custody/unpushed, `f63e9440` | branch `feat/card-task-359ea86b` tip `84bd84d2` ahead 0, clean. `f63e9440` reflog only. Subject: revert(C2737) (2026-12-25 11:19Z) |
| ws-21-d13 | 14.35 | Leased `e1f9be33` | `feat/card-task-e1f9be33` ahead 0, clean |
| ws-25-d9 | 14.04 | Leased `673aab6e` | ahead 0, clean |
| ws-29-d7 | 13.95 | Leased `b3b7329e` | ahead 0. Staged and unstaged: `NightlyDispatch.cs`, `QualificationRestart.cs`, `RcImpactCredit.cs`, `RcImpactSelection.cs`, `StoppedSeedFiles.cs` |
| ws-33-d2 | 13.22 | Free | detached `d93b32ab` ahead 0, clean |
| ws-29-d6 | 7.80 | custody/unpushed, `3b88c4d4` | tip `464fe965` ahead 0, clean. `3b88c4d4` reflog only. Subject: Merge into `feat/card-task-3fb93d1d` (2026-12-25 08:41Z) |
| ws-26-d7 | 7.94 | Leased this task | `feat/card-task-709b7698` at `978e6c9e`, ahead 0, clean |
| ws-31 | 6.97 | Free | detached `978e6c9e` ahead 0, clean |
| ws-32-d2 | 6.94 | Free | same tip, ahead 0, clean |
| ws-30-d3 | 6.44 | Leased `0015d55a` | ahead 0, clean |
| ws-34-d2 | 6.44 | Free | detached `d93b32ab` ahead 0, clean |
| ws-25-d8 | 6.75 | custody/unpushed, `a7ceaecd` | tip `466065eb` ahead 0, clean. `a7ceaecd` reflog only. Subject: `TEMP local probe (not pushed)` (2026-12-24 20:17Z) |
| ws-06-d18 | 6.27 | Leased `9ccc5e0d` | ahead 0, clean |
| ws-21-d12 | 5.83 | custody/lingering, automatic `holders` | ahead 0, clean. Pid 26878 alive: `dotnet` `Antiphon.ChannelOutbound.P…`, cwd this tree's `tests/Antiphon.Tests/bin/Debug/net9.0` |
| ws-28-d6 | 2.56 | custody/nested_unpushed | detached `39adf4bc` ahead 0. Nested `.antiphon/bench/empty` HEAD `1f9f79a9` ahead 1, 176,128 bytes, not an object of the main repo |
| ws-35 | 0.29 | Free | detached `c1ed585e` ahead 0, clean. No `tests/*/bin` |

Those four SHAs (`d10d17c8`, `f63e9440`, `3b88c4d4`, `a7ceaecd`) are commits in `/work/repos/antiphon` and are contained in zero `refs/remotes/origin` branches (`git branch -r --contains`, 17:29Z–17:33Z).

### Where the large slot's bytes are

`ws-06-d15` (30.53 GiB): `tests` 27G, `server` 2.8G, `src` 739M, `client` 476M. `tests/Antiphon.Tests` is 10G, of which `bin/Debug/net9.0` is 9.8G, mostly copied `ref-*-census` outputs (about 100M–857M each) and probe directories, not source.

`du -xhd0` of `tests/*/bin` and `tests/*/obj` (17:34:38–17:34:40):

| Group | Test bin+obj |
|---|---:|
| Free ws-31, ws-32-d2, ws-33-d2, ws-34-d2 | 28.83 GiB |
| ws-06-d15, ws-16-d14, ws-25-d7 | 73.23 GiB |
| Together | 102.06 GiB |

## What /work/retained is

It is slot evidence, not a mirror graveyard. `RunnerWorkspaceSlotPool.RetainedRoot` is `<AllowedRoot>/retained` (`src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs:81`). `RetainEvidence` (`:1714`) runs on a clean settled release (`:889`) and again before a verified quarantine removal (`:2240`). It copies only `.antiphon/reports/*.md`, `.antiphon/task-*.md`, and `.antiphon/checkpoints/*/report.md|json` into `/work/retained/<task N>/<lease generation>/`, stopping at 25 MiB per file and 256 MiB per task (`PhoneHomeWorkspaceSlotSettings.cs:46-48`). `AcceptLoss` writes patches under `/work/retained/quarantine/<dirId>/` (`:2441`).

Directory mtime, all of it December 2026 (birth time is not available: `find -printf %w` is unsupported here). Oldest folder `0b021e8b…` 2026-12-05 17:03Z, newest `42fe41fc…` 2026-12-25 17:10Z. 1,941 directory children, 14.71 GiB.

| Age (mtime) | Folders | GiB |
|---|---:|---:|
| 0–1 day | 146 | 1.23 |
| 1–7 days | 888 | 6.10 |
| 7–14 days | 615 | 5.32 |
| 14–30 days | 292 | 2.06 |
| older | 0 | 0 |

| Size | Folders | GiB |
|---|---:|---:|
| 1–10 MiB | 1,890 | 12.24 |
| 10–50 MiB | 42 | 1.06 |
| 50–256 MiB | 6 | 0.40 |
| 1 GiB and up | 1 | 1.01 |

Plus `quarantine` 10,342,400 bytes (mtime 2026-12-20) and `quarantine-14301b318e51-verified-canary` 8,192 bytes. Three loose files from 2026-12-14, 3.5–37 KiB: `routing-before-claude-codex-2026-12-14.json`, `routing-after-claude-codex-2026-12-14.json`, `routing-revert-claude-codex-2026-12-14.sh`. Their contents were not read.

Sample of 20 folders (oldest, newest, six largest, and a spread across mtime): no `.git` and no `HEAD` down to depth 4. A normal generation, `42fe41fc…/11`, is hundreds of `.antiphon/task-*.md` files (about 4–34 KiB each). Those copies are the reports the filter names. They are not commits.

The 1.01 GiB folder `09d46cb1…` is not that filter. 1,075,535,872 bytes of it is `quarantine-ws-11-d2/.antiphon/checkpoint-obj`. The sibling `checkpoints` directory is 4,419,584 bytes. `RetainEvidence` would not create a `quarantine-ws-*` child or copy `checkpoint-obj`.

### Sample of 20 versus "nowhere else"

The 20 retained folders hold no commits and no uncommitted git files. The unique git state on this volume is elsewhere:

- Four main-repo commits above, reachable from the quarantined worktree reflog, not from HEAD and not from any origin ref.
- Two nested repositories, 270,336 and 176,128 bytes, each one commit ahead of origin, inside `ws-29-d5` and `ws-28-d6`.
- Uncommitted edits on leased `ws-29-d7`, five files under `scripts/lib/Antiphon.Nightly/`.

The retained task markdown may be the only on-disk copy of a report after the slot was wiped. This pass did not compare them to task rows in the database.

## Why nothing deletes it

Two switches, both false, and a third path that refuses.

`RunnerWorktreeRetention:Execute` is false in `server/appsettings.json:261` and `docker-compose.server2-server.yml:112`. It was set true on 2026-11-03 by `2921957643` ("on-by-default flip"; the doc called that an operator decision) and in the CARD-1775 compose. Commit `87889c07eef3954af3f402c4404273dc073590cd` (2026-11-29, "Keep scheduled Linux mirror retention in dry-run by default") flipped the C# default, appsettings, the compose env, and the production contract test. The settings comment says "CARD-2126 ships in dry-run" (`tests/Antiphon.Server.Settings.Tests/Application/C1677RetentionSettingsTests.cs:21`). `docs/docker-stack.md` now says `Execute=true` is an operator opt-in and `Execute=false` records `would_remove`. The commit message has no further reason. Enabled stays true, cron `*/30`, runners `server2`, so the job still dry-runs. That job only moves `task-<8hex>` mirrors (`docs/docker-stack.md` "Runner worktree retention"). It never touches slots, `/work/retained`, `/work/repos`, or `/tmp`.

`/work/retained/<32 hex>` is a candidate of the temp sweep's evidence lane (`RunnerEvidenceRetention.cs:18-19`), minimum age `EvidenceRetentionDays` (7, `Program.cs:102`, applied at `RunnerEvidenceRetention.cs:140-141`) and only when the owner is terminal. `TempSweep:Execute` is false (`appsettings.json:276`). Dry-run records the row and deletes nothing. `FileSystemEvidenceRetention` separately says retained copies are never deleted by that copier (`server/Infrastructure/Git/FileSystemEvidenceRetention.cs:20`). 7.38 GiB of retained folders have mtime older than 7 days, so age alone is not what is keeping them.

Open slot quarantines stay because `AutoReleaseVerifiedQuarantines` (default true, `PhoneHomeWorkspaceSlotSettings.cs:31`) still rechecks custody. `IsRecheckableReset` (`RunnerWorkspaceSlotPool.cs:2084`) accepts a filesystem/reset only when the error is an incomplete scan that names no pid, or a `clean:` refusal that names no pid. A stored `pid=` does not qualify, so `ws-16-d14` is not retried even though pid 2554 is dead. The two esbuild resets are rechecked and come back `unproven_content`. Unpushed, nested, and the live holder are kept on purpose (`:2098-2114`). `RemovalAuthorized` (`:2159`) uses that auto-release flag for quarantines. `ScheduledExecute` (cold reset and idle retirement) is a different switch and is not what removes an open quarantine.

## Safe shrink

Not done, noted: nothing was removed.

Rule: do not `rm` a slot directory. Free-slot build output goes through the existing slot trim. A quarantine goes through quarantine release after a publication recheck. A retained task folder goes through the temp-sweep evidence lane. Preserve a commit that is not on origin before the worktree that reflogs it is removed.

| Candidate | GiB | Rule | Risk |
|---|---:|---|---|
| Test `bin`+`obj` on the four Free slots that have them | 28.83 | Free, clean, HEAD already in `refs/remotes/origin` | Next build is cold. ws-35 has nothing in that shape |
| The three clean quarantines ws-06-d15, ws-16-d14, ws-25-d7, whole directories | 82.09 | Same git facts. 73.23 GiB of that is the test `bin`+`obj` above the table's method. Release, not `rm`. ws-16-d14 will not auto-retry until the stored pid error is no longer what the recheck reads | Two already fail the automatic clean because `esbuild/bin/esbuild` changes during the scan. Hand `rm` skips the holder and identity checks |
| Retained folders with mtime older than 7 days, excluding `09d46cb1…/quarantine-ws-11-d2` | 7.38 minus that folder's share of the age bucket | Temp sweep evidence lane. `RunnerWorktreeRetention:Execute` does not delete these | Reports in the copy may be the only on-disk copy. The 1.00 GiB `checkpoint-obj` looks regenerable; the 4.2 MiB `checkpoints` beside it does not |
| Turning mirror `Execute` on | 0 today | There is no `task-*` mirror | Would start retiring future mirrors, which is a separate decision |

Do not add the 42.26 GiB reflog quarantines, the 24.84 GiB nested quarantines, or the 5.83 GiB live `ws-21-d12` to that list until `d10d17c8`, `f63e9440`, `3b88c4d4`, `a7ceaecd`, `5ac8870f`, and `1f9f79a9` have a ref that is not the worktree being removed, and pid 26878 is gone. Leased slots stay, including the dirty `ws-29-d7`.

## Not done, noted

No deletion, no `Execute` change, and no live `ls-remote`. Origin containment is the remote-tracking refs already in `/work/repos/antiphon`.
