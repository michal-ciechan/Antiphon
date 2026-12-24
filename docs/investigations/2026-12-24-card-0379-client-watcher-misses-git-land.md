# CARD-0379: the client build watcher misses git-driven changes

Date: 2026-12-24. Stage: Investigate (task 7399a285). Tree: `5bd99cf939`.

## Verdict

The bug is still open on master. No later card fixed it. CARD-0216 (`d9c2c7735f`), `8401e6d4ae`, unit 32 (`9421d7e8be`) and `f77ff01835` each changed `client/scripts/serve.mjs` or the `client-mode` command. None of them changed how the watcher detects file changes.

The confirmed mechanism: `vite build --watch` (Vite 8.0.0 on Rolldown 1.0.0-rc.9, the versions pinned in `client/package-lock.json`) watches each module file with a native OS watch tied to that file. Git checkout, merge and reset write a changed file by unlinking it and creating a new one, so the file gets a new inode. The first such replacement fires one rebuild. After that, the watch still points at the dead inode, so the watcher never sees another change to that file for the rest of the process's life. Ordinary editor saves write in place and keep working, which is why the gap was easy to miss.

## Where it lives

- `client/scripts/serve.mjs:58-68`: in built mode the shim spawns one long-lived `vite build --watch` with `ANTIPHON_VITE_KEEP_OUTDIR=1`. Nothing restarts it until the mode changes or the AppHost restarts.
- `client/vite.config.ts:84-87`: the watcher-only config sets `emptyOutDir` and nothing else. It sets no `build.watch` options, so Rolldown uses native events.
- Vite 8 `dist/node/chunks/node.js:32761-32772` and `:12398-12404`: Vite passes only `build.watch.chokidar.usePolling` and `.interval` to Rolldown's `watch.watcher`. A `build.watch.watcher` key is overwritten.
- `client/vite.config.ts:7-13,92`: `__ANTIPHON_SHA__` comes from `git rev-parse HEAD` when the config loads. The watcher loads it once, so even a rebuild that does fire stamps the old SHA. The SHA appears in `X-Antiphon-Client-Sha` (diagnostics only, `server/Application/Services/DiagnosticsBundleService.cs:26`) and the BYOA drawer's "UI build" line (`client/src/features/byoa/ByoaDrawer.tsx:64`). `client-mode --rebuild` (`serve.mjs:248-275`) runs a fresh `vite build` and picks up the correct SHA.
- The docs tell readers to trust the watcher: AGENTS.md:45, `docs/bootstrap.md:317-319` and `:705-710`, and `docs/apphost-runbook.md:215-217`.

## Reproduction (server2, Linux 4.15, git 2.47.3, node 22.24.0)

I used a scratch git repo with `index.html`, `src/main.js` importing `src/a.js`, and the config `{ build: { emptyOutDir: false } }`. Vite 8.0.0 was installed fresh in the scratchpad (the shared worktree `node_modules` lack the Linux Rolldown binding). The run was `NODE_ENV=production vite build --watch`. I waited 3 s after each step, then counted `built in` lines and grepped the newest bundle.

| Step | Native watcher (control) | `build.watch.chokidar: { usePolling: true, interval: 300 }` |
|---|---|---|
| initial | 1 build, `v1` | 1 build, `v1` |
| `git merge --ff-only` to v2 (edits `a.js`) | 2 builds, `v2` | 2, `v2` |
| `git merge --ff-only` to v3 (edits `a.js`, adds `b.js`) | **2, still `v2`** | 3, `v3NEWFILE` |
| `git reset --hard` to v1 | **2, still `v2`** | 4, `v1` |
| replace by `mv tmp a.js` | **2, still `v2`** | 5 |
| in-place `echo > a.js` | **2, still `v2`** | 6 |

I also isolated the write pattern with the native watcher. Two in-place writes gave two rebuilds. The first rename-replace (new inode) gave one rebuild. After that, a second rename-replace, an in-place write and an unlink-and-create gave none. The result was deterministic across three runs.

## Uncertainties

- **Windows is not reproduced.** The 17203 watcher runs on the desktop AppHost, on Windows. Rolldown's notify backend there uses ReadDirectoryChangesW, not inotify, and server2 cannot run that. The incident (no rebuild for 100 s, 20 polls at 5 s) fits this mechanism if the changed importer had already been replaced earlier in the same AppHost lifetime. A CARD-0301 land touching `OrchestratorPage.tsx` after earlier lands is likely. Running the table above on the desktop with the client's own `node_modules` would settle it. The polling option checks files by `stat`, not by OS events, so it should behave the same on both platforms.
- I did not measure the polling cost on the desktop. The production client graph has about 729 non-test source files under `client/src`.
- Production on server2 builds the client into the image (`Dockerfile:19-23,95`), so it has no watcher. This affects only the desktop AppHost on 17203, which is still production until the CARD-1744 window and the rollback path after it.

## Smallest correct fix

The fix is two parts in one Code slice:

1. In `client/vite.config.ts`, inside the existing `ANTIPHON_VITE_KEEP_OUTDIR` branch (so only the watcher changes, not `npm run build`, dev or tests), add `build.watch = { chokidar: { usePolling: true, interval: 1000 } }`.
2. Correct the docs at AGENTS.md:45, `docs/bootstrap.md:317-319,705-710` and `docs/apphost-runbook.md:215-217`. The watcher still bakes the startup SHA, so after a git-driven client change run `scripts/antiphon client-mode --rebuild` before you trust 17203 or its "UI build" SHA.

An alternative without polling is to keep part 2 as the only change and make `--rebuild` the documented step. That is docs-only, but it leaves `--status`'s `lastBuildAt` misleading.

## Verification rows (for the plan)

- CP-1 (server2, no build slot needed beyond node): a node script that runs the real `client/` watcher config with `ANTIPHON_VITE_KEEP_OUTDIR=1` in a scratch detached worktree. It moves the checkout twice with `git merge --ff-only` and `git reset --hard`, each changing the same `.tsx` file. It requires a rebuild with the new content after each move. It is red at base after step 1 and green with the fix.
- CP-2 (scope-guard): `vite build` with no env var leaves `build.watch` unset. The existing `ClientModeTests` class runs unchanged.
- CP-3 (desktop, live, operator lane): after the AppHost restart, pull two successive client-only commits into the desktop checkout without restarting. `client-mode --status` `lastBuildAt` must move both times. Record the node process CPU at idle with polling enabled.

## Restart and rollout

- The change is read when `serve.mjs` spawns `vite build --watch`. It takes effect on the next AppHost restart (`scripts/antiphon restart-apphost`) or a `client-mode --mode dev` then `--mode built` round trip.
- No session runner restart is needed, and there is no server2 rollout. The Docker image has no watcher.

## Not done, noted

- I did not reproduce on Windows. See Uncertainties for what would settle it.
- Fix idea for the stale SHA in watcher rebuilds: read `__ANTIPHON_SHA__` from a per-build plugin hook instead of at config load. This is optional, because the SHA is used only for diagnostics and display.
