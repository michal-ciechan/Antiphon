# CARD-2775: rebased runner work-folder copies (2026-12-27)

Read-only. No source change and no deletion. Code citations are this checkout `523937e7988c90000f8970af629fe311dfd54683` unless a line is marked as the running server `746d22b4e9ce137f221df0728e0d6b0e5e4abde9`. That running commit has the same signing check and the same absence from composition.

## Outcome

The comparison in `CardWorktreeMirrorCleanupService` is true, and on the shipped multi-runner settings it would refuse every rebased mirror. That refusal is not what leaves folders on disk. The service is not composed, no live runner advertises `completedCardWorkspaceV1`, and the copies on this runner are open workspace-slot quarantines. Retention does not take those directories, and its execute switch is off.

Recommendation: **leave** the service. Repairing the two settings reads does not delete anything. Removing the service does not delete anything either.

## 1. The comparison, and what each host configures

True. A rebased publication is the only path that signs. `CardWorktreeMirrorCleanupService.cs:81-82` refuses with `landing_authority_unavailable` unless `PhoneHomeRunner:Enabled` is true, `PhoneHomeRunner:AllowedRunnerId` equals `binding.RunnerId`, and `PhoneHomeRunner:SharedSecret` is non-empty. Line 90 then signs with that same singleton secret: `CompletedCardWorkspaceLandingAuthority.Sign(command, publication.Id, phoneHome.Value.SharedSecret)`.

`rebased` is `publication.RebasedSourceSha` set and different from the inspected HEAD (`CardWorktreeMirrorCleanupService.cs:80`). A contained publication (rebased SHA absent or equal to HEAD) does not take this branch.

The class defaults are `AllowedRunnerId = "grok-linux"` and `SharedSecret = ""` (`PhoneHomeRunnerSettings.cs:8` and `:50`). When `PhoneHomeRunner:Runners` is non-empty, that map is the only remote configuration and the singleton keys are ignored (`PhoneHomeRunnerSettings.cs:184-187`, `PhoneHomeRunnerCatalog.Resolve` at `:217-234`). The directory logs that and stores each map entry's own secret (`PhoneHomeRunnerDirectory.cs:76-81` and `AuthenticateSecret` at `:327-333`). Startup validation of a map requires `PhoneHomeRunner:Runners:<id>:SharedSecret` and does not require the singleton secret (`PhoneHomeRunnerSettings.cs:289-293` and `:427-428`). The cleanup service never calls the catalogue.

Shipped files, setting names only:

| Host | File | What it sets |
|---|---|---|
| server2 server | `docker-compose.server2-server.yml:55-84` | `PhoneHomeRunner__Enabled=true`. Map keys `server2` and `desktop-win`. Each has its own `SharedSecret` env name (`PHONE_HOME_SHARED_SECRET`, `PHONE_HOME_DESKTOP_WIN_SHARED_SECRET`), `CallbackOrigin`, `HostWorkspaceRoot`, `RunnerWorkspace`, `RunnerRepository`, `MaxCapacity`, child homes. No `PhoneHomeRunner__AllowedRunnerId`. No singleton `PhoneHomeRunner__SharedSecret`. |
| server2 server | same file `:111-112` | `RunnerWorktreeRetention__Enabled=true`, `RunnerWorktreeRetention__Execute=false`. |
| checked-in server defaults | `server/appsettings.json:65-67` | `PhoneHomeRunner.Enabled=false`. The singleton id and secret stay at the class defaults. |
| checked-in retention defaults | `server/appsettings.json:259-273` | `RunnerWorktreeRetention.Enabled=true`, `Execute=false`, `Runners=["server2"]`, `MinTerminalHours=12`, `WorktreeRoot=/work/worktrees`. |
| server2 runner | `docker-compose.server2-runner.yml:52-66` | `PhoneHome__Enabled=true`, `PhoneHome__RunnerId=server2`, `PhoneHome__SecretPath` (a file path), `PhoneHome__AllowedCwd=/work`. Slot enablement is an env override defaulting false (`:65`). |
| desktop-win runner example | `scripts/phone-home.phase1.example.json` | `runnerId` `desktop-win`. No secret field. |
| canary runner | `docker-compose.runner-grok.yml:12-14` | `PhoneHome__RunnerId=grok-linux`, `PhoneHome__SecretPath`. This is the id the cleanup service still defaults to. |

The running catalogue is not the server2 compose map. `GET /api/session-runners` on `https://antiphon.desktop.codeperf.net` (server version `746d22b4e9ce137f221df0728e0d6b0e5e4abde9`) lists `desktop` (windows, available, occupied 2/2), `server2` (linux, available, occupied 6/10) and `server2-temp` (linux, unavailable). `GET /api/session-runners/desktop-win/status` is 404 `not_found`. `GET /api/session-runners/desktop/status` in the same pass returned `available=false` and a null platform, so the catalogue row and the status probe disagree; the folders behind `desktop` were not visible from this runner.

Neither the compose map nor the live catalogue sets the singleton id or secret. On the compose map, `AllowedRunnerId` stays `grok-linux` and `SharedSecret` stays empty, so a rebased binding for `server2` or `desktop-win` hits `landing_authority_unavailable`. The same check is at line 81 of the running server commit.

The service does not run. `server/Composition/AntiphonComposition.cs` registers `CardWorktreeCleanupService` (`:629`) and `ICardWorktreeMirrorCleanupStore` (`:806`) and does not register `CardWorktreeMirrorCleanupService`. The only production `new` of that class is its own file. `C1032_RecoveryInertServerComposition` (`tests/Antiphon.Tests/Application/CardWorktreeMirrorCleanupTests.Recovery.cs:279-308`) asserts `GetService<CardWorktreeMirrorCleanupService>()` is null and that a residue sweep with `WorktreeResidue:Execute=true` issues zero mirror commands. `CardWorktreeCleanupService.DiscoverAsync` (`CardWorktreeCleanupService.cs:51`), which is what would insert `mirror:<bindingId>` endpoints (`:151-161`), has no caller under `server/`. `CardWorktreeCleanupExecutor` is constructed only in tests.

The runner side is also unwired. `SessionRunnerRuntime.CompletedCardWorkspace` stays null unless a test assigns it (`SessionRunnerRuntime.cs:266-276`). `Program.cs` never assigns it, on this HEAD or on `746d22b4e9`. `completedCardWorkspaceV1` is advertised only when that property is set (`PhoneHomeRuntimeAdapter.cs:88-89`, `SessionRunnerRuntime.cs:919-921`). The live feature lists confirm it: `server2` has `workspaceRetentionV1`, `workspaceSlotV1`, `workspacePublishV1` and `workspaceBranchRefsV1`, and does not have `completedCardWorkspaceV1`. `desktop` has none of those four. `server2-temp` advertises retention and slots while unavailable.

## 2. What a repaired service would delete, and what the runner checks

"Repaired" here means the server signs with `PhoneHomeRunner:Runners:<binding.RunnerId>:SharedSecret` instead of the singleton. That change alone still deletes nothing, because nothing calls `TryAsync` and the live runners answer the operation as unsupported (`PhoneHomeCommandDispatcher.cs:356-360`). The set below is the set the method would select if it were called and the runner handler were installed with that same secret as `landingMapKey`.

Selection. One already-discovered `CardWorktreeCleanupEndpoint` (`TryAsync` takes `endpointId`, `CardWorktreeMirrorCleanupService.cs:31-33`). Discovery, when something calls it, adds one endpoint per `TaskWorktreeMirrorBinding` of a task on a Done card (`CardWorktreeCleanupService.cs:128-161`). The endpoint path is `binding.WorktreePath`, not a scan of `ws-*`.

Server checks before any delete (`CardWorktreeMirrorCleanupService.cs`):

- Residue policy, preview, and retry time (`:35-38`). `WorktreeResidue.MinSettledMinutes` is 120 (`server/appsettings.json:239`).
- Binding, runner id, and live runner store must match (`:39-42`, again at send `:205-206`).
- Card still Done on the same done revision; task Succeeded, Failed, or Canceled; settled; task snapshot equals the binding (branch, paths, attempt); not SourceLanding, repair, Mutation, or a non-worktree; no exclusion (`EligibilityAsync` `:150-164`).
- Unreleased ref-only slot: `DesktopWorkspaceKind.RefOnly` with `RemoteWorkspaceSlotId` set and `RemoteWorkspaceSlotReleasedAt` null returns `slot_managed` (`:165-166`, repeated at send `:208-209`).
- No pending land and no active landing without a confirmed publication (`:171-173`).
- `AgentId` must be null; no live task consumer, live session owner, or overlapping reservation (`:174-179`).
- Runner inspection must match the binding HEAD and ref. A reason other than `evidence_requires_admission` refuses (`:59-62`). Task-report paths in ignored content refuse (`:65-66`).
- Destination fingerprint must match the binding repository identity (`:67-70`).
- Rebased proof requires the signature inputs above. Contained proof does not.

Runner inspection, before it will accept removal (`RunnerCompletedCardWorkspaceRemoval.cs:12-73`): the directory exists; worktree, git dir, and common dir are not links; one non-locked, non-prunable registration; no merge/rebase/cherry-pick/revert/bisect markers or lock files; not sparse; not shallow; no skip-worktree or assume-unchanged flags; no submodule; no nested repository, link, or case-ambiguous name; staged index matches HEAD; no untracked non-ignored file (`dirty_source`). Ignored paths: Protected or Evidence holds the tree; Disposable is allowed (`:68-72`, classifier in `RunnerWorkspaceIgnoredContent.cs:35-47`).

Runner removal proof (`RunnerCompletedCardWorkspaceRemoval.cs:111-139`): destination fingerprint and ref must match; a rebased proof must verify the HMAC with the runner's single `landingMapKey` (`CompletedCardWorkspaceLandingAuthority.Verify`, `:18-25`) and the rebased SHA must be an ancestor of the observed target tip from `ls-remote`. The original HEAD is not required to be an ancestor when the proof kind is Rebased (`:132-138`). A contained proof requires the HEAD and the preserved SHA to be ancestors, and rejects a rebased SHA. Then `RemoveAsync` (`RunnerCompletedCardWorkspaceRemoval.S5.cs:52-180`) rechecks proof and ownership, records a set-aside, renames the directory aside, deletes the recorded git registration, and deletes the set-aside. It does not delete the branch. The server records `BranchRemoved = false` (`CardWorktreeMirrorCleanupService.cs:227`).

The remover that does run today is a different method. `RemoteWorkspaceService.RemoveMirrorAsync` (`:1538-1582`) sends `WorkspaceRemove`, skips an unreleased slot, and `RunnerWorkspaceService.RemoveAsync` (`:562-612`) refuses a `ws-*` leaf, refuses a dirty status, and when a published SHA is supplied requires `merge-base --is-ancestor HEAD <published>`. A rebased HEAD is not an ancestor of the rebased commit, so that call returns `UnpublishedWork` and leaves the directory (`:600-603`). Callers: drain rebind passes `WorktreeBaseSha` (`AgentTaskDispatcher.cs:1361`); retirement passes no SHA and the service fills `PublishedShaForRemoval` (`TaskWorktreeRetirementService.cs:788`, `RemoteWorkspaceService.cs:1586-1593`).

`RunnerWorkspaceRetention` is the composed Linux cleaner (`Program.cs:86-98`, advertised as `workspaceRetentionV1`). It selects only a direct child `task-<8 hex>` of the worktree root whose leaf names the task (`RunnerWorkspaceRetention.cs:234-239`). A `ws-*` leaf or a ledger slot path is `slot_managed` (`:235-236` and `:257-259`). Before `git worktree remove` (never `--force`) it requires a clean status including untracked files (`:308-313`), `rev-list HEAD --not --remotes=origin` equal to 0 (`:316-320`), the task branch present on live origin and containing HEAD (`:356-365`), no holder process (`:367-381`), and no ignored secret. The server sends a candidate only when the task is terminal for `MinTerminalHours`, has no pending land, no sync debt, no live session, and no unreleased slot (`RunnerWorktreeRetentionService.cs:850-891`). Shipped `Execute` is false, so a tick records `would_remove` and does not delete. The allow-list is `server2` only. The Windows runner never constructs `RunnerWorkspaceRetention` (`Program.cs:93`).

## 3. Work not on GitHub that a repaired, actually running service could remove

These sequences are what the checks above allow through. They do not run today.

1. Exact pre-rebase commits that are not on the target ref. Sequence: the mirror HEAD is the original commit; a confirmed publication has a different `RebasedSourceSha` that is an ancestor of the destination tip (`PublicationAsync`, `CardWorktreeMirrorCleanupService.cs:183-199`); the server signs; the runner checks ancestry of the rebased SHA only (`RunnerCompletedCardWorkspaceRemoval.cs:132-138`); S5 deletes the worktree directory and its git registration. If the task branch is already gone, those original SHAs need not be on GitHub. The rebased patch on the target remains. This service does not delete the branch (`BranchRemoved = false`).

2. Gitignored files the classifier calls disposable. Sequence: a path matches `**/bin/**`, `**/obj/**`, `**/node_modules/**`, `**/dist/**`, `.antiphon/inbox/*.md`, or the other globs in `RunnerWorkspaceIgnoredContent.cs:26-30`; inspection does not hold; S5 deletes the file with the tree. A gitignored path that matches none of those, and is not an evidence path, is Protected (`:47`) and the inspection holds (`RunnerCompletedCardWorkspaceRemoval.cs:71-72`), so the tree stays. Protected also includes `**/.claude/**`, `**/*.local.json`, `**/.antiphon/report.md`, `**/.antiphon/deliverables/**`, and `IgnoredSecretFloor.Patterns` (`RunnerWorkspaceIgnoredContent.cs:19-24`).

What the same checks keep: staged or untracked non-ignored files (`dirty_source`); a HEAD that is not the publication's `OriginalSourceSha` (no rebased signature, then contained ancestry fails); a live session, a live task consumer, or an overlapping reservation; an unreleased ref-only slot; a task that is not terminal or not settled; an unconfirmed landing.

Retention would also keep a clean tree whose task branch is absent on origin (`BranchAbsentOnOrigin`, `RunnerWorkspaceRetention.cs:356-357`). The mirror service would not, once the rebased proof verifies. That is the gap between the two deleters, and it is dormant.

## 4. Is the service still needed?

No, not for the folders that exist, and not as a switch to flip.

Slots are the live server2 model (`workspaceSlotV1` on the running runner; this checkout is `/work/worktrees/ws-25-d11`). Quarantine locks the old directory and leaves it in place, then the slot id moves to a new `ws-NN-dK` (`RunnerWorkspaceSlotPool.cs:1838-1846`). Both the mirror service (`slot_managed`) and retention (`SlotManaged`) refuse those leaves. `workspaceRetentionV1` is real on server2 and is the composed cleaner for legacy `task-*` mirrors, but it does not see slot directories, it does not run on the Windows host, and shipped `Execute` is false. There is no `task-*` directory on this runner's worktree root.

Removing the service would delete a caller-less type and the tests that pin it (`CardWorktreeMirrorCleanupTests` plus `CardWorktreeMirrorCleanupTests.Recovery`, 28 `[Test]` methods, including `C1032_RecoveryInertServerComposition` and `C1032_AdmissionBoundRebaseProof`). It would not remove a directory. Repairing lines 81-90 without also composing the service and installing the runner handler would not remove a directory, and composing it is the change `C1032_RecoveryInertServerComposition` exists to forbid. The card text says the same: a repair turns on deletions that do not happen today.

## 5. What was counted

Read on 2026-12-27 from this runner. No preview and no execute route was posted. `POST /api/agent-tasks/worktree-residue/runner-retention/{runnerId}/preview` writes a run row, so it was left uncalled. There is no list route for past runs; only `GET /api/agent-tasks/worktree-residue/runs/{runId}`.

`/work/worktrees` has 15 directories and 6 files, `du -x -s -B 1M` = 48078 MiB. No `task-*` directory. `/work/worktrees-retiring` is empty (4 KiB). The 15 directories are slot leaves. Eleven match the ledger's current path (6 Leased, 5 Free). Four are older generations.

`/work/workspace-slots/ledger.json` (633973 bytes): 35 slots (24 Retired, 6 Leased, 5 Free), 207 quarantine records, 201 closed, 6 open. Open recorded bytes sum to 46010795411, which matches `workspaceSlotPool.quarantinedBytes` on the live `server2` catalogue row (`openQuarantines=6`, `maxQuarantinedDirectories=100`, `freeBytes=555981971456`, `floorBytes=96801251737`). Open rows:

| Slot | Reason | Leaf | Recorded bytes | Directory |
|---|---|---|---|---|
| ws-06 | reset | ws-06-d16 | 13887261745 | absent |
| ws-26 | cold-reset | ws-26-d7 | 8306020184 | absent |
| ws-30 | nested_unpushed | ws-30-d3 | 5907776690 | present, 5828 MiB |
| ws-21 | unpushed | ws-21-d14 | 7625784003 | present, 7485 MiB |
| ws-25 | nested_limit | ws-25-d10 | 3977450179 | present, 3967 MiB |
| ws-06 | nested_limit | ws-06-d19 | 6306502610 | present, 6221 MiB |

The four present leftovers are 23501 MiB. The two absent open records are still counted by the runner. Not seen from here: the desktop work folders (`C:\Antiphon\runner\work` in the compose entry, and whatever the live `desktop` runner uses), `server2-temp`'s disk, and any quarantine whose path is not a direct child that still exists. `desktop-win` is not a live runner id.

## Not done, noted

A later design that wants these six open quarantines removed has to go through the slot pool's own release, which already closed 201 of 207 records, not through `CardWorktreeMirrorCleanupService`.

## Recommendation

Leave it. The bug is a dormant two-line read of the wrong settings. The tests that already cover the single-runner signature path are `C1032_AdmissionBoundRebaseProof` and the receipt witnesses in `CardWorktreeMirrorCleanupTests`; the test that keeps the service out of the process is `C1032_RecoveryInertServerComposition`. A repair that only changes lines 81-90 needs one new map-shaped test (second runner's secret verifies, the other runner's secret and the empty singleton do not) and still deletes nothing until composition and the runner handler change, which that inert-composition test currently forbids. Removing the service is a deletion of those 28 tests plus the type, and it does not touch the 6 open quarantines or the 23501 MiB still on disk.
