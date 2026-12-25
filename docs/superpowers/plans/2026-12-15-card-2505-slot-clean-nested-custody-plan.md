# CARD-2505 Linux slot clean: positive nested-repository signature plus nested custody

Plan task 11be29d9, 2026-12-15. Base `origin/master` 253ec5ff8 (re-checked at plan time). Source: the investigation
`docs/investigations/2026-12-15-card-2505-slot-clean-refs-rule-provenance-and-relaxed-policy.md` (commit
57fbb6464c, branch feat/card-task-57ceb619) and card CARD-2505. This fixes an availability outage: build and package
output named `refs`, `objects` or `*.Git` quarantines server2 slots and degrades the pool. Keep the change small.

Operator decisions (2026-12-15), binding:

- Delete Git repositories too when they are pushed and clean. All task work is committed and pushed by task end.
- Remove every name rule: `refs`, `packed-refs`, `objects`, `*.git`, `commondir`, `gitdir`, pack extensions and
  `info/alternates`.
- A real nested repository is one of these: a `.git` directory holding `HEAD`, a `gitdir:` file, or a `HEAD` file
  plus an `objects` directory (bare).
- For each nested repository, check unpushed commits and uncommitted changes. Unpushed, dirty or unreadable
  quarantines. Pushed and clean deletes.
- Keep the symlink, mount, holder, containment and slot-custody protections.
- A standalone object store used as an alternate (Review r4 `ba0a5077`) is deleted. There is no relaxed+store variant.
- The clean never deletes a remote branch.
- Supersedes Code f464ec2b, which is canceled. Reuse its witness commits. CARD-2506 (rename
  `tools/Antiphon.Checkpoints.Git`) is separate and out of scope.

## Ground truth

| Card / investigation assumes | Code at 253ec5ff8 |
|---|---|
| Name rule in `RunnerWorkspaceNoFollowDelete` :205-249 | `RequireNoLinuxGitEntry` :205-214 (names), `RequireNoLinuxGitMetadata` :216-239 (`fstatat` probes), `RequireNoLinuxRepositoryAncestors` :189-203 (both, from the candidate up to the slot root, plus the containment refusal `unproven_content` when a parent leaves the root). All three run only when a caller passes `protectRepositoriesUnder`. |
| Slot clean in `CleanSlotAsync` :961-1033 | Confirmed. Linux only. `Protected` (any `.git` segment) is used twice: on status paths (:983, an unsafe-path check) and as `refuseEntry` on inventory and delete (:1000, :1022). The ancestor rule runs at :997 and in the file-unlink confirm at :1027. |
| Other callers (:1647-1752) | `DisposeScheduledWorktreeAsync` (idle retirement and settled-quarantine auto-removal) inventories and deletes the **whole worktree** with `protectRepositoriesUnder: owned.Path` (:1699, :1724), and the admin directory with `registration: true` (:1711, :1731, :1752). The quarantine-restart path deletes a recorded registration with `registration: true` (:1647). |
| Quarantine shape `custody/nested-*` | A clean refusal today is the string `clean: <reason>: <path>`. Release quarantines it as `filesystem/reset` (:558). Cold reset uses `filesystem/cold-reset` (:2017). Disposal returns the bare `Refusal.Reason` as `automatic: <reason>`. Nothing in `src`, `scripts` or `client` parses `protected_repository`. |
| Git in a nested repo needs pinned safe options | `RunnerWorkspaceService.InspectionGitAsync` (:906, environment :1139-1176) already runs an isolated child. It sets no system or global config, `core.fsmonitor=false`, a null `core.hooksPath` and attributes file, no lazy fetch, no replace objects, `submodule.recurse=false`, and `GIT_OPTIONAL_LOCKS=0` for every child (:1181). It strips `GIT_DIR`/`GIT_WORK_TREE` from the inherited environment. Reuse it. |
| `git -C <dir>` finds the nested repo | Unsafe for bare signatures. Git only accepts a bare directory that has `HEAD`, `objects` **and** `refs`. Without `refs`, discovery walks up and reads the **outer slot repository**. So custody must pass explicit `--git-dir` (and `--work-tree`). `--git-dir=<d>/.git` follows a `gitdir:` file. |
| Tests to flip are in `C0824WorkspaceSlotResetTests` | Also: `C0824WorkspaceSlotRehomeTests.C2126_Settled_quarantine_requires_execution_and_preserves_nested_repository` expects `automatic: protected_repository` (:204). `C1722GitTimeoutBudgetTests.Budget_table_covers_every_git_method` requires one `[Arguments]` row per Git test method of both classes. Renames and new methods must update it, or the class fails. The `[Explicit]` rc-only `Antiphon.Tests/Infrastructure/C2368CheckpointSlotLayoutTests.C2368_FallbackProjectPathReleasesAndReusesSlot` expects the legacy `Antiphon.Server.Git` cases to refuse `protected_repository` (:89). |
| Existing split-bare and ignored-bare witnesses stay quarantined | Not under the operator rule as written. `C2126_Release_preserves_split_bare_repository` keeps only an **unreferenced** loose object. `C2126_Ignored_bare_repository_is_preserved` keeps a plain file in a bare directory with no refs. Neither has an unpushed commit, so the relaxed rule deletes both. Their fixtures gain a real unpushed ref (D-9). |
| f464ec2b witnesses | `923623afd` (warm witness: package/SDK refs, nested checkout, bare repo) and `63c6cecd0` (real npm and SDK refs through direct and pending cold resets, slot root under `bin`, adds `C0824SlotScratch.Create(parentSegment)`) are test-only and not on master. `faead098f` is the superseded fix. Do not take it. |
| Remote branches | The clean never touches a remote. The release deletes only runner-local `refs/heads/<b>` and `refs/remotes/origin/<b>` (:631-634). This plan adds no ref delete. |

## Decisions

- **D-1. Relax all three non-registration callers.** These are the release clean, the cold reset (both
  `CleanSlotAsync`), and `DisposeScheduledWorktreeAsync` (idle retirement and settled-quarantine auto-removal).
  Reason: the same name rule refuses the same `bin/Debug/net9.0/refs` trees at disposal (`automatic:
  protected_repository`), so the open rows would still need the manual `Pushed` procedure. Rejected: clean only.
- **D-2. Registration disposal keeps its own checks** (`registration: true`, :1647, :1711, :1731, :1752). A Git admin
  directory has a known layout and holds no build output. Rejected: unifying it (risk without benefit).
- **D-3. Signatures, exactly.** All are read from the no-follow inventory entries, relative to the inventory root.
  - Work tree at `D`: an entry `D/.git` that is either a directory with an entry `D/.git/HEAD`, or a non-directory
    (regular `gitdir:` file or a link). A malformed `.git` file still counts, so its custody fails and it quarantines.
  - Bare at `D`: a non-directory entry `D/HEAD` and a directory entry `D/objects`. A `HEAD` whose parent is named
    `.git` is skipped, because the work-tree signature covers it.
  - The slot's own `.git` (root-relative `.git` in the whole-worktree disposal inventory) is excluded. Slot custody
    already ran for it. A bare signature at the slot root itself is excluded for the same reason.
  - A `.git` directory without `HEAD`, a lone `refs`, `packed-refs`, `objects`, `*.git`/`*.Git` name, pack file or
    `info/alternates` is not a signature. It is deleted.
- **D-4. Detect on the inventory and run custody between the inventory and the delete.** `DeleteOwnedAsync` already
  re-inventories (`ValidateRemainingAsync`) and refuses any entry that is not in the inventory or has changed (identity,
  size, write stamp). So a repository that appears, or a commit made after custody, refuses `changed_since_inventory`
  and quarantines.
  - Ancestors between a candidate and the slot root are probed for the same signatures with no-follow leaf reads
    (`ReadLinuxLeaf`/`IsLinuxEntryAbsent`).
  - A file candidate's unlink confirm re-probes its ancestors. It refuses when a signature is present that custody did
    not pass.
  - Rejected: custody before the inventory, because the window between them is unpinned. Rejected: keeping the name
    rules in the walker as a tripwire, because the operator decided to remove them.
- **D-5. Nested custody uses `InspectionGitAsync` with explicit `--git-dir`.**
  - Work tree: `--git-dir=<abs D>/.git --work-tree=<abs D>`. Bare: `--git-dir=<abs D>`.
  - The working directory is the slot path. Never use `-C` discovery (see Ground truth).
  - No fetch in the nested repository. That avoids network, credentials and unbounded time. Its own remote-tracking
    refs decide "pushed". A stale tracking ref can call a commit pushed after a force-push removed it from the remote.
    That is accepted under the operator rule.
  - Rejected: `SlotGitAsync`, because it reads the nested repository's config and could run an fsmonitor or filter.
- **D-6. Custody commands.**
  - All signatures: `rev-list --max-count=1 --all --not --remotes`. `--all` includes `HEAD`, branches, tags and
    `refs/stash`. A commit reachable only from the reflog is not custody.
  - Work trees also run `status --porcelain=v1 -z --untracked-files=all --ignore-submodules=none`. The nested
    repository's ignored files are not dirt, matching the outer clean.
  - A non-zero exit, a `PhoneHomeAdmissionException` (timeout), or an IO exception gives `nested_unknown`.
  - Non-empty rev-list output gives `nested_unpushed`. Non-empty status output gives `nested_dirty`.
  - A nested repository with commits and no remote is unpushed. An empty repository with a clean status deletes.
  - Results are cached per absolute repository directory within one clean or disposal.
- **D-7. Quarantine shape: class `custody`.** Reasons are `nested_unpushed`, `nested_dirty`, `nested_unknown` and
  `nested_limit`. The detail is `<reason>: <slot-relative repo dir>[ commit <sha>|<bounded stderr>]`.
  - `CleanSlotAsync` returns that string without the `clean: ` prefix.
  - The release site (:558) and the cold reset (:2017) map a `nested_` prefix to `custody/<reason>`. Every other
    string keeps `filesystem/reset` or `filesystem/cold-reset`.
  - Disposal returns `<reason>`, so the outcome reads `automatic: nested_dirty`.
  - Rejected: keeping `filesystem/reset`, because it hides at-risk work among filesystem refusals.
- **D-8. Bound.** At most 16 distinct nested repositories per clean or disposal. A 17th gives `nested_limit`
  quarantine before any custody runs. Real build and package trees have none (investigation census: 0 in 220
  candidates).
- **D-9. Unreferenced objects and standalone stores are deleted** (operator F5).
  - The alternate tests invert, along with the legacy refs test.
  - The two bare witnesses keep their names. Their fixtures gain an unpushed ref (`commit-tree` plus `update-ref
    refs/heads/main`), so they stay real quarantine witnesses with reason `nested_unpushed`.
- **D-10. Walker change is minimal.**
  - In `RunnerWorkspaceNoFollowDelete`, `RequireNoLinuxGitEntry` and `RequireNoLinuxGitMetadata` return at once unless
    `registration` is true. The registration `refs` empty-directory rule (:324-328) is unchanged.
  - `RequireNoLinuxRepositoryAncestors` is renamed `RequireInsideWorktree`. It keeps only the parent-chain containment
    refusal (`unproven_content` when a parent leaves the root), with no metadata probes.
  - `protectRepositoriesUnder` keeps its other jobs: that containment check and the root `.git`-last delete order.
  - `CleanSlotAsync` drops `refuseEntry: Protected` from inventory and delete, and keeps the status-path `.git`
    segment refusal.
  - Windows is unchanged (`git clean`).
- **D-11. New code lives in a new file** `src/Antiphon.SessionRunner/WorkspaceSlotNestedRepositories.cs` (internal
  static). It holds:
  - `Signatures(IReadOnlyList<Entry> entries, bool skipRoot)`, which returns relative repository directories and their
    kind.
  - `AncestorSignatures(string candidate, string slotRoot)`, using no-follow probes.
  - `CustodyAsync(...)`, which takes the git delegate, so the pool passes `_service.InspectionGitAsync`.

  `RunnerWorkspaceSlotPool.cs` (2347 lines) only calls it. See docs/architecture-principles.md (a focused
  collaborator rather than growing the pool).
- **D-12. Reuse f464ec2b.** Cherry-pick `923623afd` and `63c6cecd0`, then adapt them.
  - The nested-checkout sub-assert expects `nested_dirty`.
  - The bare sub-assert gets an unpushed ref and expects `nested_unpushed`.
  - The slot-root-under-bin witness inverts. Its `bin-c2368/refs/heads/keep` is deleted and the slot releases. Rename
    it `C2505_SlotRootUnderBinDeletesBinLabelRefs`.
- **D-13. Next stage: Code.** The brief folds verification into this plan. No mutants (operator 2026-11-30). The
  positive controls below are for Review to read, not for Code to run.

## Slices

**S1, tests (red).** Commit before any production edit.

1. `git cherry-pick 923623afd 63c6cecd0`. Resolve conflicts in `C0824WorkspaceSlotResetTests.cs` by keeping both
   sides.
2. Adapt them per D-12.
3. In `tests/Antiphon.SessionRunner.Tests/C0824WorkspaceSlotResetTests.cs`:
   - Invert and rename:
     - `C2126_Release_preserves_standalone_git_alternate_used_by_an_external_tag` becomes
       `C2505_StandaloneAlternateStoreIsDeleted`. It asserts `released`, no open quarantine, `nested/` absent, and the
       external tag no longer resolves.
     - `C2368_LegacyArtifactsKeepExternalAlternate(bool)` becomes `C2505_LegacyArtifactsAlternateIsDeleted(bool)`. It
       asserts `released` and `bin-c2368/` absent. With `linkedFanout`, the out-of-slot `fanout-store` directory and
       its object file still exist, because only the link was unlinked (the symlink witness).
     - `C2368_LegacyRefsStayProtected` becomes `C2505_LegacyRefsStoreIsDeleted`. It asserts `released` and
       `bin-c2368/` absent.
   - Change the fixtures of `C2126_Release_preserves_split_bare_repository` and
     `C2126_Ignored_bare_repository_is_preserved` (D-9). Each asserts class `custody`, reason `nested_unpushed`.
   - Assert class `custody`, reason `nested_dirty` in `C2126_Published_checkout_preserves_an_ignored_nested_repository`.
   - Assert error contains `nested_unpushed` in `C2368_NestedGitFilePreservesOnlyCopy`.
   - Add the seven new methods in Verification design.
4. In `tests/Antiphon.SessionRunner.Tests/C0824WorkspaceSlotRehomeTests.cs`:
   - The `(true, true)` case of `C2126_Settled_quarantine_requires_execution_and_preserves_nested_repository` now
     expects `automatic: nested_dirty`.
   - Add `C2505_SettledQuarantineWithBuildGitNamesAutoReleases`.
5. In `tests/Antiphon.SessionRunner.Tests/C1722GitTimeoutBudgetTests.cs`:
   - Rename the three rows (`nameof` of the new names; keep their p95 values).
   - Add 12 rows: the 4 cherry-picked or renamed C2420/C2505 methods, the 7 new reset methods and the 1 new rehome
     method. Use provisional p95 `1.600`, under the comment
     `// CARD-2505: provisional, one Linux sample class (plan 2026-12-15); re-measure in the next CARD-1722 rc.`
6. In `tests/Antiphon.Tests/Infrastructure/C2368CheckpointSlotLayoutTests.cs` (`[Explicit]`, rc only):
   - In `C2368_FallbackProjectPathReleasesAndReusesSlot`, set `Refusal` to `null` for `legacy-project` and
     `legacy-composite`.
   - Delete the `legacyRefusal` local, so no unused-variable warning breaks the build.
   - Keep the refusal branch. It becomes unreachable for these cases.

Commit: `test(slots): CARD-2505 witnesses for nested custody and deleted Git-looking build output (red)`. Push. Run the
red run (Verification design).

**S2, production.**

- `src/Antiphon.SessionRunner.Abstractions/RunnerWorkspaceNoFollowDelete.cs`: D-10.
- `src/Antiphon.SessionRunner/WorkspaceSlotNestedRepositories.cs` (new): D-3, D-6, D-8, D-11.
- `src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs`:
  - In `CleanSlotAsync`: after the inventory loop, collect signatures from each candidate's entries (candidate-relative,
    `skipRoot: false`) and from each candidate's ancestors. Run custody once per repository. Return the first refusal.
    Then run the existing delete loop. The file-unlink confirm is `RequireInsideWorktree` plus the ancestor re-probe.
  - In `DisposeScheduledWorktreeAsync`: after `InventoryAsync(owned.Path, ...)` and the slot `DirtAsync`/`UnpushedAsync`,
    run signatures (`skipRoot: true`) and custody. Return the reason.
  - Add the D-7 mapping at :558 and :2017.

Commit: `fix(slots): CARD-2505 replace the Git name guard with nested repository custody`. Push. Run CP-1.

No other slice. No docs owner describes the name rule (checked `docs/`; the `docker-stack.md` matches are the
unrelated volume-recycle audit). No setting, migration, route, DTO, operation label or remote script changes.

## Verification design

### Fixtures (real git, scratch-local)

Every fixture is built with the `Git(...)` helper in the lease. Commits pass `-c user.name=c2505 -c
user.email=c2505@localhost`. The nested remote is a scratch-local bare `scratch.Root/nested-origin.git` (`init --bare
--initial-branch=main`). A nested repository is created at `lease/nested/repo` with `init --initial-branch=main`, one
commit, `remote add origin <nested-origin>` and `push -q origin main`. `nested/`, `bin-*/` and `.antiphon/` are
ignored by the scratch `.gitignore`. Their warm release reaches the clean because they are not keep-list paths.

### Proves it works now (new and changed methods)

| V | Method | Fixture | Expect |
|---|---|---|---|
| V-1 | `C2505_NestedRepositoryWithUnpushedCommitQuarantines` | F1: pushed nested repo, then a second commit not pushed | `quarantined`, class `custody`, reason `nested_unpushed`, error names `nested/repo` and the commit sha. Both commits are still readable in the nested repo. |
| V-2 | `C2505_PushedCleanNestedRepositoryIsDeleted` | F2: pushed nested repo, clean, plus an ignored file inside it | `released`, `nested/` absent, no open quarantine. `nested-origin.git` still has `main` at the pushed sha (the remote is untouched). The slot is leased again at the same path. |
| V-3 | `C2505_NestedRepositoryWithoutRemoteQuarantines` | F3: `init` plus one commit, no remote | `custody`/`nested_unpushed`, commit intact |
| V-4 | `C2505_CleanLinkedWorktreeOfPushedRepositoryIsDeleted` | F9: `scratch.Root/ext` cloned from `nested-origin.git` and pushed. `git -C ext worktree add --detach <lease>/nested/wt HEAD` (a `gitdir:` file). | `released`, `nested/wt` absent, `ext` HEAD and its `main` unchanged |
| V-5 | `C2505_UnreadableNestedRepositoryQuarantines` | `nested/broken/.git` file containing `gitdir: /nonexistent-c2505` plus a data file | `custody`/`nested_unknown`, `.git` file bytes and data file intact |
| V-6 | `C2505_BuildAndPackageGitNamesAreDeleted` | Warm release. Plants `bin-c2505/refs/heads/keep` (sha content), `bin-c2505/packed-refs`, `bin-c2505/Debug/net9.0/refs/System.Runtime.dll`, `bin-c2505/node_modules/ajv/lib/refs/data.json`, `bin-c2505/node_modules/pkg/lib/objects/index.js` (F10), `bin-c2505/cache/x.pack`, `bin-c2505/info/alternates`, `bin-c2505/Foo.git/x`, `bin-c2505/HEAD` (no sibling `objects`), `.antiphon/checkpoint-obj/p/Antiphon.Checkpoints.Git/a.dll` (F11), `bin-launcher/obj/Antiphon.Checkpoints.Git/a.dll` (F11b). Asserts each top is `!!` in status first. | `released`, no quarantine, `bin-c2505/`, `.antiphon/` and `bin-launcher/` absent, slot leased again |
| V-7 | `C2505_NestedCustodyIgnoresRepositoryFsmonitor` | F2 plus `git -C nested/repo config core.fsmonitor <scratch.Root/fsmonitor.sh>`. The script is executable (`File.SetUnixFileMode`) and touches `scratch.Root/fsmonitor-ran`. | `released`, and `fsmonitor-ran` does not exist (custody ran in the isolated child) |
| V-8 | `C2505_SettledQuarantineWithBuildGitNamesAutoReleases` (Rehome) | As `C2126_Settled_quarantine...` with `execute: true` and the holder fault, but plants `tests/P/bin/Debug/net9.0/refs/x.dll` and `bin-launcher/obj/Antiphon.Checkpoints.Git/a.dll` instead of a nested repo. Then `MaintainAsync`. | The quarantine is closed (`IsOpen` false), the worktree is absent, and the outcome is not `automatic: protected_repository` |
| V-9 | `C2505_StandaloneAlternateStoreIsDeleted` | Inverted C2126 alternate (F5) | as S1 |
| V-10 | `C2505_LegacyArtifactsAlternateIsDeleted(false/true)` | Inverted C2368 alternate (cold pending) | as S1 |
| V-11 | `C2505_LegacyRefsStoreIsDeleted` | Inverted C2368 legacy refs (F6) | as S1 |
| V-12 | `C2505_SlotRootUnderBinDeletesBinLabelRefs` | `63c6cecd0`, inverted second half (F7) | both releases `released`, `bin-c2368/` absent |
| V-13 | `C2420_DirectColdResetDeletesPackageAndSdkRefs`, `C2420_PendingColdResetReleaseDeletesPackageAndSdkRefs` | `63c6cecd0` as written (real npm/SDK shapes, F8a/F8b, cold) | as written |
| V-14 | `C2420_BuildOutputRefsCleanWhileRealRepositoriesStayProtected` | `923623afd` adapted (D-12) | build refs warm-clean, nested `nested_dirty`, bare `nested_unpushed` |

### Guards the regression (changed expectations)

- R-1 `C2126_Release_preserves_split_bare_repository` (F4, ancestor signature): the only copy survives, `custody`/`nested_unpushed`.
- R-2 `C2126_Ignored_bare_repository_is_preserved`: the same, with a candidate-root bare signature.
- R-3 `C2126_Published_checkout_preserves_an_ignored_nested_repository`: `custody`/`nested_dirty`.
- R-4 `C2368_NestedGitFilePreservesOnlyCopy`: `nested_unpushed`, gitfile bytes intact.
- R-5 `C2126_Settled_quarantine...(true, true)`: `automatic: nested_dirty`, nested work intact.
- Every other existing method of both classes is unchanged and must stay green: holder, mount, symlinked `logs`,
  unreadable reflog, keep-list, outside-slot and scan-incomplete witnesses.

### Positive controls (for Review to read, not run)

| PC | Mutation | Must turn red |
|---|---|---|
| PC-1 | Custody skips `rev-list` (always pushed) | V-1, V-3, R-1, R-2, R-4 |
| PC-2 | Custody skips `status` | R-3, R-5, V-14 |
| PC-3 | `-C`/`SlotGitAsync` instead of explicit `--git-dir` on the inspection child | V-7 (marker created), R-1 (outer repo read) |
| PC-4 | Name rules left active for non-registration | V-6, V-8 to V-12 |
| PC-5 | Unknown custody result treated as clean | V-5 |

### Red run (stated, unlisted)

After the S1 commit, before S2, on Native Linux, with native output:

`scripts/antiphon build-slot --label c2505-red -- dotnet run --project tests/Antiphon.SessionRunner.Tests -- --treenode-filter '/*/*/(C0824WorkspaceSlotResetTests*)|(C0824WorkspaceSlotRehomeTests*)|(C1722GitTimeoutBudgetTests*)/*'`

Expect 224 executed, **exactly 21 failed**, the rest passed:

- Reset (19): V-1 to V-7, V-9 (1), V-10 (2), V-11, V-12, V-13 (2), V-14, and R-1 to R-4.
- Rehome (2): V-8 and R-5.

A build failure, a throw in setup or zero tests is not red. This run is unlisted because the checkpoint `Expect`
column cannot record expected failures. It is the only unlisted run.

### Existing tests affected (CARD-1782)

- `scripts/antiphon impacted-classes --path src/Antiphon.SessionRunner/RunnerWorkspaceSlotPool.cs,src/Antiphon.SessionRunner.Abstractions/RunnerWorkspaceNoFollowDelete.cs --json`
  returned these classes, all in `tests/Antiphon.SessionRunner.Tests` (file-level derived index):
  `C0824WindowsSlotHolderTests`, `C0824WorkspaceSlotCustodyTests`, `C0824WorkspaceSlotProcessScanTests`,
  `C0824WorkspaceSlotRehomeTests`, `C0824WorkspaceSlotResetTests`, `C1817RunnerRepositoryMaintenanceTests` and
  `CodexSubscriptionUsageProbeTests`.
- Under the 2026-11-30 land-quicker rule, Code runs only the directly changed classes: Reset, Rehome and C1722 (CP-1).
  The rc runs the rest.
- `C2368CheckpointSlotLayoutTests` is `[Explicit]` and rc-only. Its compile is the Merge warm build.
- No migration, public DTO, route, operation label, remote script function or statement budget.

### Checkpoints

One row. Native Linux. The two slot classes carry `[NativeLinuxOnly]` and skip elsewhere, so a Windows run does not
meet `Min`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | S2 | tests/Antiphon.SessionRunner.Tests -> bin-c2505/ | slot-clean | `/*/*/(C0824WorkspaceSlotResetTests*)\|(C0824WorkspaceSlotRehomeTests*)\|(C1722GitTimeoutBudgetTests*)/*` | V-1 to V-14, R-1 to R-5, D-1 filter witness, C1722 budget table | all listed, 0 failed | 228 | 12 | true |

- **Min arithmetic:**
  - Reset is 45: 34 existing cases (3 renamed), 4 from f464ec2b and 7 new.
  - Rehome is 33: 32 existing and 1 new.
  - C1722 is 146: 132 existing rows plus 12 new rows, plus `Budget_table_covers_every_git_method` and
    `Pure_retention_methods_keep_their_original_budget`.
  - Review c19d28dd D-1 repair (Debug 17d8943f) adds 4: Reset gains `C2505_NestedCustodyNeverRunsRepositoryFilters`
    (3 cases: gitattributes, info-attributes, submodule), so Reset is 48, and C1722 gains its budget row, so C1722 is
    147. Total 228.
  - If Code's count differs, it states the corrected arithmetic. It never lowers `Min` to fit a run.
- **Suffix check:** no other class in the assembly starts with `C0824WorkspaceSlotResetTests`,
  `C0824WorkspaceSlotRehomeTests` or `C1722GitTimeoutBudgetTests` (roster: ColdReset, Custody, NativeRehome, Overflow,
  ProcessScan, TimeoutBudget, RoleGate, RoleSettings, Server).
- **Running it:**
  - Quote the filter as one argument.
  - Inspect the fresh TRX for 224 executed and 0 failed. `--list-tests` is not the receipt.
  - `bin-c2505/` has no `ref` substring.
  - Do not pass `--row-timeout`. The derived row timeout is `max(15, 3*12)` = 36 minutes.

## Performance budget

Per docs/testing-and-build.md#performance-standards and docs/test-performance-standards.md.

- **Measured anchors.** The class comments give an n=5 Linux per-case p95 of at most 5.200 s for Reset and 2.665 s for
  Rehome. The largest row is a 7.437 s first-in-run warmup. Whole-class build-plus-run anchors from CARD-2403 are
  64.2 s, 84.6 s and 97.3 s for Reset.
- **New methods.** Each is one scratch lease and release, plus 3 to 8 extra git CLI calls (nested init, commit, push,
  and one or two custody children). The provisional estimate is at most 2 s each, under the class `[Timeout(60_000)]`
  Git floor: `max(60 s, 2*p95)`. No new per-method timeout.
- **Phases.** One cold `Antiphon.SessionRunner.Tests` build (about 5 to 8 min on loaded server2), then about 80 git
  cases (about 2 to 4 min), then 146 pure C1722 cases (under 1 s).
- **Estimate.** `EstimatedMinutes` 12. Slot wait is separate. Record build, slot wait and test time apart.
- **Shared setup.** `GitTreeTemplate` already copies origin and clone per scratch. The new nested remote is one
  `init --bare` per method, and nothing extra is shared.
- **Thresholds.** If the cold build alone exceeds 15 minutes, raise `EstimatedMinutes` to about twice the sample and
  say so. A row over 30 minutes is a Debug timing task.
- **Production cost.** Nested custody adds 0 git spawns on real build and package trees (no signatures there). It adds
  at most 2 per nested repository and at most 32 per clean (D-8), each under the service git timeout.

## Placement

- `GET /api/runner-defaults`: revision 2, `globalRunnerId` `server2`, empty `kindDefaults`.
- `GET /api/session-runners`: desktop (windows, accepting) and server2 (linux).
- Omit `--runner` and `--platform`. The card platform is Linux.
- **The checkpoint lane is Native Linux.** CP-1 and the red run must run on a Linux runner. The Windows desktop skips
  the slot classes.

## Rollout and activation

This changes the SessionRunner, which runs in the server2 runner container image. A master land is not activation.

1. Land on master. Per the standing rule, an rc fix goes to the rc line too: the orchestrator decides the port, since
   hosts track the rc tip.
2. **Roll the server2 runner image** through the staged rollout (docs/docker-stack.md: temp beside old, smoke and
   canary, drain old, upgrade, drain temp).
3. Verify on the rolled runner:
   - A `coldResetPending` slot holding `tests/*/bin/Debug/net9.0/refs` releases `released`, not
     `protected_repository`.
   - A slot holding `.antiphon/checkpoint-obj/.../Antiphon.Checkpoints.Git` warm-releases.
4. Until the roll, keep the CARD-2440 note: release verified-`Pushed` rows by procedure, skip the rc pre-run cold reset
   (CARD-2503), and check the quarantine count after every cut.
5. Once the restarted runner has `ScheduledExecute` true, the open `protected_repository` rows auto-release through D-1.
6. No AppHost restart, setting or migration.

Session waits for input: this plan adds or changes none.

## Complexity

- One new internal static file of about 120 lines.
- Two guard functions gated to `registration`, and one rename.
- Two call-site insertions and a two-line class mapping in the pool.
- About 9 test methods new or reshaped, three renamed, and 15 C1722 row edits.
- No new project, route, setting, migration or contract.
