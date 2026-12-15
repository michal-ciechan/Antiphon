# Task 7b4e115b: server2 disk cleanup (2026-12-15)

Run from inside the server2 runner container as uid 1654 (`app`). There was no ssh key for the host, so the host's own Docker daemon and production stack were not reachable or touched.

Rules used for "finished": the API had 7 non-terminal tasks (`/api/agent-tasks/summary`), all created at or after 2026-12-15T09:27Z. Cutoff was 2026-12-14T22:10Z: anything with any write after that was kept. Each path was checked again just before deletion: expected parent, leaf pattern, not a symlink, full path equal to the string, uid `app`, top mtime and newest content before the cutoff, and no cwd/fd/mmap holder in a fresh `/proc` walk. Registered worktrees went through `git worktree remove` (no `--force`, except one where the untracked files were archived first). Everything else used `pwsh Remove-Item -LiteralPath` from a literal list. Every evidence owner was looked up through `GET /api/agent-tasks/<8hex>`. Paths named by an open task's brief (146 hex ids, CARD-2498/2499/2505) were protected.

## df (the six mounts below are one LV, 968,012,517,376 bytes)

| When | Used | Avail | Use% |
|---|---:|---:|---:|
| Before, 10:02Z | 464,015,491,072 | 464,596,373,504 | 50% |
| After, 11:21Z | 332,018,003,968 | 596,593,860,608 | 36% |

Same numbers for `/`, `/tmp`, `/work`, `/state`, `/var/lib/docker`, `/home/app/.nuget/packages`. Net change: -132.0 GB. Other activity overlapped this run: a sibling task released quarantines, and live slot ws-06-d6 grew to 46 GB.

## Freed by category

| Category | Count | Bytes |
|---|---:|---:|
| /tmp registered review/baseline worktrees (`git worktree remove`) | 17 | 53.64 GB |
| /tmp other leftovers (review evidence, c2060 tars, aslot leases, SDK 6-char dirs, c487-reg, rcspeed, json dumps) | 7,317 | 18.95 GB |
| /tmp parents emptied by worktree removal | 6 | 0.02 GB |
| /tmp/claude-1654 finished-session scratch (781 session dirs, 138 card-scratch dirs/files) + 1 registered basewt | 920 | 8.95 GB |
| /work evidence registered worktrees (code/debug/review evidence, receipt-10141fba probes) | 15 | 35.36 GB |
| /work/worktrees non-slot registered worktrees (c2130-r3, ws-06-d3-c2133, ws-06-d3-c2135, ws-06-d4-master-319e4fca) | 4 | 8.40 GB |
| /work evidence dirs >20 MB, terminal owners | 23 | 1.79 GB |
| Nested Docker: 7 stopped/created containers (no `-v`) + 9 images (c2060-review, dangling, c2126-holder x2, card0418-browser, 3 old antiphon-test-pg, c1609 audit) | 16 | ~6.25 GB (images 7.455 GB to 1.437 GB) |
| **Total** | | **~133.4 GB** |

Before removing a worktree, any HEAD not on a remote was saved as a bundle under `/work/evidence/task-7b4e115b-disk-cleanup/bundles/`: six bundles, all verified. The untracked c2301 evidence was copied to `.../c2301-untracked/`. The deletion logs, lists, script and df files are in `.../logs/`.

## Skipped, with reasons

- Workspace-slot ledger, every `ws-*` slot directory, and open quarantines (ws-13-d3, ws-03-d9, ws-16-d3, ws-18, ws-03-d10): excluded by the brief. The runner has no supported build-output clean command (`workspace-slots` verbs are only `cold-reset` and `release`).
- `c5c76-linux.riiiKN` (470 MB): owner not identified.
- Evidence dirs under 20 MB: kept as small records.
- `/work/retained` (5.4 GB): runtime slot-wipe retention store.
- `/state` (13.9 GB): live runner state.
- `/home/app/.npm/_cacache` (2.2 GB): 231 files written in the last 12h.
- `/home/app/.nuget/packages` (5.4 GB): live builds use it. nuget-scratch is preserved by design.
- Docker volumes: never touched. Kept base images (postgres:16, postgres:16-alpine, redpanda, ryuk, debian) and the two newest test-pg tags.
- /tmp entries written in the last 12h (astra-catalog-probe x3, 38 others), 143 with young or foreign content, 4 files owned by another uid (`evidence-clean.*`, `c159-*.sh`), hidden entries, `antiphon-pty-hosts`, `node-compile-cache`, `dotnet-tools`, `bash-edit-diff`, live-session scratch (66).
- 4 dead aslot dirs (`aslot-33cc2a89`, `-8b428460`, `-1660298c`, `-71d1b4a4`): each holds a non-UTF-8 test filename that pwsh could not delete. A few KB.
- About 30,300 zero-byte CLR debug FIFOs and diagnostic sockets: no bytes to free.
- Claude session `eb869eea` (ws-03-d3): its mtime was refreshed by the basewt removal. Small.

## Five biggest remaining consumers (visible from the container)

1. `/work/worktrees/ws-06-d6`: 46.1 GB. Slot leased to live task 1ed9933b, running checkpoint CP-5.
2. `/state`: 13.9 GB (runner state).
3. `/work/worktrees/ws-11-d6`: 11.0 GB (slot Free).
4. `/work/worktrees/ws-08-d6`: 11.0 GB (Releasing; owner b7ac7cc1 Canceled).
5. `/work/worktrees/ws-12`: 10.9 GB (Releasing; owner 4db3d599 Succeeded).

About 180 GB of the 332 GB in use is not visible from this container (host Docker and other containers on the same LV). Reclaiming it needs host access.

Slots still leased to tasks that finished weeks ago, which the verified release path could reclaim: ws-01-d4 (22a5524a Canceled 11-19), ws-02-d5 (ad2981cf Canceled 11-27), ws-04-d4 (7f6ea695 Canceled 11-27), ws-05 (6b77bb66 Succeeded 11-22, 2.9 GB), ws-10-d2 (11268aff Canceled 11-27).
