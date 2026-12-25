# CARD-2143 — Card-file mutation can proceed without its repository lease (root resolved once)

**Confirmed on 2026-12-23. Keep open for Plan.** With another caller holding the repository lease, one simulated Git timeout let sync delete one file and write two in a stable checkout. No outside writer was needed.

Fetched `origin/master` at `29d5afd4cded88d830438c16666adbc2b19ea742`. Only `tests/derived-impact-index.json` differs from the probed tree `0732632d29d11c326b499a6d2e9d09c5e855e6b5`. No superseding fix found. Antiphon card `a3fea0dc-50ec-453b-87d8-625fc0572f14` had no verdict and one revision, the dispatch move. Review `2e8de77f` finding 2 and Code `d5bb407c` row 2 record the inherited gap. The original draft survives at `2c11785bcce2967c59413c163119e2394930867a:docs/superpowers/plans/2026-11-29-card-2137-inherited-custody-hazards.md:12-19`.

## Why the lease can be missing

- `server/Application/Services/CardTaskFilePolicy.cs:11-15,25-49` takes the project gate and leases roots resolved from the project path and optional new path. Board sync passes no new path. If lookup returns null or throws a non-cancellation exception, sync holds only the project gate. `GitWorkspaceService.cs:119-123,1302-1317` maps a Git timeout to exit code −1 and then null.
- `CardTaskFileService.cs:86-103` then reads the board. `CardTaskFilePolicy.cs:169-197,221-223` prefers the board pin and checks worktree membership (`GitWorkspaceService.cs:101-105`). That boolean cannot establish which root the caller holds. `CardTaskFileService.cs:113-143,161-175` proceeds from inspection to pinning, cleanup and publication without binding the target to a held root. The project and repository keys are independent (`CardTaskFileSyncGate.cs:37-48`). Service filenames here are relative to `server/Application/Services/`.

## Verification observations

Windows probe `3741c9d5`, build slot granted, 499 s, scratch run `antiphon-c2143-3741c9d5-xttlqhav.jnz`. Called the built server's `SyncBoardAsync` with in-memory rows, real gate, Git and filesystem, AutoCommit off. One opted-in board pinned to `child` below a repository, one public card, `docs/cards/lease/old.md` and ignore rules `/docs/cards/*` plus `!/docs/cards/lease/`. Held the parent gate across every call except the first. Timeout rows injected only the first `rev-parse --show-toplevel` result `(-1, "", "timeout")`. Late rows initialized the parent in `FindBoardAsync`, after the lookup missed.

| Probe | First lookup | Sync result | Files left in the board directory |
|---|---|---|---|
| Available | target | 2 written, 1 deleted | CARD-0001-demo.md, INDEX.md |
| Busy | target | `card_file_sync_running` | old.md |
| Timeout | −1 | 2 written, 1 deleted | CARD-0001-demo.md, INDEX.md |
| Project in another repository | other root | 2 written, 1 deleted | CARD-0001-demo.md, INDEX.md |
| Late init only | 128 | `git_error`, 0 written, 0 deleted | old.md |
| Late init with empty initial commit | 128 | 2 written, 1 deleted | CARD-0001-demo.md, INDEX.md |
| Timeout, dry run | −1 | projected 2 writes, 1 deletion | old.md |

Probe transcript for the stable checkout

```text
timeout: held=True git=top=-1,inside=true,inside=true status=ok written=2 deleted=1 commit=autocommit_disabled files=CARD-0001-demo.md,INDEX.md
```

CARD-2137 initializes **before** sync (`tests/Antiphon.Tests/Application/CardTaskFileServiceTests.cs:579-604`). A late init alone has no HEAD, so `server/Infrastructure/Git/CardFileRepository.cs:67-69` rejects inspection. Outside changes during ownership are unsupported under CARD-2590 (`docs/project-context.md:19`). The different pin was seeded. Ordinary path changes drain and clear pins (`ProjectService.cs:145-168`). Production pin divergence, timeout frequency and actual incidents remain unknown.

The server owns the singleton gate and hosted sync (`server/Composition/AntiphonComposition.cs:1037-1052,2054`, `server/Infrastructure/Orchestration/CardTaskFileSyncHostedService.cs:73-75`). No restart for this report or a master-only land. A future change takes effect on server activation with the updated rc, with no runner rollout (`docs/orchestration-loop.md:712`).

## Not done, noted

At admission, require the lease for the effective board target, including its pin, before the first mutation or decline the sync. No per-file Git rechecks.
