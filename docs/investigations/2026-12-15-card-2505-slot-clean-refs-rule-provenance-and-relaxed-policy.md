# Slot-clean `refs` rule: where it came from, and a relaxed policy (CARD-2505)

Investigate task 57ceb619, 2026-12-15. Read-only on the hosts. Sources: git history, task records and reports
(`GET /api/agent-tasks/{id}`, `scripts/antiphon delegate status`), the board, the ledger snapshot
`.antiphon/evidence-d4ac4e89/ledger-20261215T0813Z.json` (43 rows), two live server2 ledger reads
(08:50Z and 08:55Z), and a read-only census of the live slots. Harness, fixtures and raw results are outside git in
`.antiphon/evidence-57ceb619/` (`ab_harness.py`, `build_fixtures.sh`, `census.sh`, `result-*.json`, `census-live.txt`).

## Verdict

**Confirmed provenance.** A lone child named `refs` became a protected repository in commit `4b70ce64a`
("Quarantine workspace paths with unproved Git object custody", 2026-11-30 07:13Z). It came from repair task
`c9ee1e20` (Custom, Codex High) on CARD-2126, the automatic retention slice. No Plan, TestDesign or Review
asked for `refs`. Review round 4 (`ba0a5077`) found one case: a standalone Git object store used as an alternate was
deleted. **The orchestrator's repair brief for `c9ee1e20` widened that finding into a name list that includes `refs`**.
Code implemented the list as written. No Review ever read the repair, and the Merge (`a362d084`) landed it under the
2026-11-30 land-quicker rule.

**The rule duplicates the slot custody check for every quarantine it has produced.** All 12 `protected_repository`
ledger rows (157 GiB) had already passed the slot custody checks that run before the clean. The only loss the name
rule guards against that nothing else covers is a *nested* repository or object store inside an ignored tree. A
positive repository signature plus a nested custody check covers that, and the A/B below shows it deletes all
build/package output and still quarantines unpushed nested work.

**New, urgent.** The deployed strict rule will degrade the pool again (inference from the strict port applied to a live
census; details in "Live slots").

## 1. Provenance

| Step | Commit / task | What it required |
|---|---|---|
| CARD-2126 Code (no Plan/TestDesign) | `ac678e37` brief | "never `.git` of a live repo"; Linux slot clean was still `git clean -ffdx` |
| Review r1 `2921d4a1` (2026-11-29) | finding 2 | slot cleanup runs `git clean -ffdx` "without equivalent proof for nested repositories or mounts" |
| Review r2 `6310cfce` | finding 1 | `checkout --force` erased an ignored nested repository |
| r2 repair `05417965` | `ec605ddad` 11-29 18:00 | bare repo = `HEAD` + `objects`/`commondir` among candidates |
| Review r3 `4ae20356` | finding 1 | split bare repo: tracked `bare/HEAD`, ignored `bare/objects` deleted |
| r3 repair `05417965` | `60bfaf3a7` 11-29 23:58 | adds `protectRepositoriesUnder`; a directory is a repo when it has `.git`/`commondir`, or **`HEAD`+(`objects` or `refs`)**, or `objects`+`refs`. A lone `refs` did **not** trigger. |
| Review r4 `ba0a5077` (11-30, round 4 of a 3-round cap) | finding 1 | "Git alternate deleted ... a standalone object store passes. **Preserve Git object stores whose ownership cannot be proved**" |
| Orchestrator repair brief `c9ee1e20` | goal text | "treat ANY directory tree that LOOKS LIKE a git object store (... **a `refs` directory**; an `info/alternates` or `commondir`/`gitdir` file; a `packed-refs`; **any `*.git` directory**) as UNPROVEN OWNERSHIP => PRESERVE the whole slot"; "when a guard would be complicated, NARROW what the deleter is allowed to delete instead of adding a smarter guard" |
| r4 repair Code `c9ee1e20` | **`4b70ce64a`** 11-30 07:13 | `HasEntry("objects") \|\| HasEntry("refs") \|\| HasEntry("packed-refs")` and the matching entry-name list; comment "Keep objects/refs names outright so cleanup does not need to interpret their layout" |
| same task | `b1de9977d` 07:43 | moves `refs` under `!registration` (empty `refs` in a worktree registration) |
| Merge `a362d084` → `d7492a47b` 11-30 17:28 | no Review of `c9ee1e20` | landed under "MERGE VERY QUICKLY TO MASTER" |
| Refactor `e44b10378` 12-04 | | file moved to `src/Antiphon.SessionRunner.Abstractions/` (current `:205-249`) |

**Which stage required it.** No stage *design* required it. Review asked for unproven object stores to be preserved.
The **orchestrator's repair brief** named `refs`, `packed-refs` and `*.git` as signals on their own. Code made that
literal. The earlier note `2026-12-12-why-missed-layering-guard-and-slot-quarantine.md` §B.1 attributes the rule to
`b1de9977d`. That commit only exempted registrations. `4b70ce64a` introduced the lone-`refs` trigger.

**What produced the over-strictness (process, CARD-2507).** Four things combined. The orchestrator wrote a
data-loss lens and a fail-closed rule ("ANYTHING UNPROVEN ... IS PRESERVED ... NARROW what the deleter is allowed to
delete") with no false-positive cost. Every witness was positive: a fixture that must survive. None ran real `npm ci`
or `dotnet build` output, or the repository's own project names. The card went through four Review rounds and then
landed with no Review of the repair. The `*.git` suffix rule has already cost one rename: CARD-2368 renamed
`Antiphon.Server.Git` to `Antiphon.Server.GitOperations` (`C2368CheckpointSlotLayoutTests.cs:35-36`).

## 2. Threat model and redundancy

| Loss | Covered elsewhere? | Where |
|---|---|---|
| Unpushed commits on the slot's own branch/HEAD | Yes: quarantine `custody/unpushed` | `RunnerWorkspaceSlotPool.cs:521` (`UnpushedAsync` :1090-1150: reflog since lease, HEAD, branch tip vs freshly fetched origin); cold path `PreflightFreeAsync` :862 |
| Uncommitted tracked or untracked (non-ignored) changes | Yes: `custody/dirty` | `:527` `DirtAsync`; `CheckFreeAsync` :944 |
| Stash | Not at risk: `refs/stash` lives in the common gitdir, which the slot clean never deletes | git linked-worktree layout |
| Live process in the slot | Yes: holder scan before and at each unlink | `:494`, `RequireNoHolder` in `CleanSlotAsync` |
| Wrong root / outside the slot | Yes: ownership proof, parent-chain directory check, unsafe-path refusal | `:488`, `:985-995` |
| Symlink / junction / mount escape, TOCTOU | Yes: no-follow fds, `CheckMount`, identity revalidation | `RunnerWorkspaceNoFollowDelete` Walk/DeleteOwned |
| Unreadable file | Yes: readable no-follow descriptor (r4 finding 2) | `ReadLinuxLeaf(requireReadableRegular)` |
| Remote branches | Never touched by the clean. The release deletes only runner-local `refs/heads/<b>` and `refs/remotes/origin/<b>` after the unpushed check | `:631-634`; remote deletes only in `LandingGit.cs:1905`, `GitService.cs:310` |
| **Nested repo / object store inside an ignored tree** | **No**: slot custody checks only the slot's repository | the name rule is the only guard today |

So the `refs` heuristic is redundant for the slot itself, and a blunt instrument for the one gap it fills.

## 3. Relaxed policy (operator rule: all work committed and pushed by task end)

1. Unchanged: slot custody before the clean, the holder, no-follow, mount, identity, readable-descriptor and
   containment checks, and the refusal of the slot's own `.git` pointer.
2. Remove every name heuristic from the slot clean (`refs`, `objects`, `packed-refs`, `commondir`, `gitdir`,
   `*.git`, pack extensions, `info/alternates`).
3. Positive nested-repository signature, inside the candidate or between it and the slot root: a `.git` directory
   holding `HEAD`, a `gitdir:` file, or `HEAD` file + `objects` directory (bare). For each, nested custody:
   `git -c core.fsmonitor=false [--git-dir|-C] <d> rev-list --all --not --remotes --max-count=1`, plus
   `status --porcelain` for a work tree. Unpushed, dirty or unreadable → quarantine `custody/nested-*`. Pushed and
   clean → delete.
4. Operator decision: a standalone object store (Review r4). **Relaxed** deletes it. **Relaxed+store** keeps a
   positive store signature (`objects/` holding `pack/` or a two-hex fan-out dir). No Antiphon flow puts an alternate
   inside a slot, and the signature fired on no real tree below.
5. An explicit operator cold reset uses the same rule. Custody still runs first (`CleanColdSlotAsync` :1998).

## 4. A/B: strict (master) vs interim (f464ec2b `faead098f`) vs relaxed

The harness ports the name decisions. Strict reproduces the ledger's exact error strings (`ajv/lib`, `Debug/net9.0`),
which checks the port against the deployed rule.

**(a) Real trees, canonical checkout `4468872fe`, 220 ignored build/package candidates (61,292 entries walked):**

| | delete | quarantine | quarantined candidates |
|---|---:|---:|---|
| strict | 216 | 4 | `client/node_modules` (ajv/lib), `tests/Antiphon.E2E/bin` (Debug/net9.0), `tests/Antiphon.Tests/bin-compaction` (`.`), `tests/Antiphon.DockerStack.Fixture/bin-compaction` (`.`) |
| interim | 218 | 2 | both `bin-compaction` (a custom-OutputPath build writes `refs` at the output root, 263 files) |
| relaxed / +store | 220 | 0 | none. No real `objects`, pack file or `*.git` name in `client/node_modules` |

**(b) Fixtures (real git):**

| Case | strict | interim | relaxed | relaxed+store |
|---|---|---|---|---|
| F1 nested repo, 1 commit unpushed | Q | Q | **Q** nested-unpushed | Q |
| F2 nested repo, fully pushed | Q | Q | **delete** | delete |
| F3 nested repo, no remote | Q | Q | **Q** nested-unpushed | Q |
| F4 r3 split bare repo (`bare/objects` ignored) | Q | Q | **Q** (parent is bare repo, unpushed) | Q |
| F5 r4 alternate store used by an external tag | Q | Q | delete (decision) | **Q** object_store |
| F6 legacy `bin-c2368/refs` | Q | Q | delete | delete |
| F7 slot root under `bin`, `bin-c2368/refs/heads/keep` | Q | Q | delete | delete |
| F8a `bin/Debug/net9.0/refs` | Q | delete | delete | delete |
| F8b `node_modules/ajv/lib/refs` | Q | delete | delete | delete |
| F9 clean linked worktree of a pushed repo | Q | Q | delete | delete |
| F10 npm package with a plain `lib/objects/` | Q | **Q** | delete | delete |
| F11 `.antiphon/checkpoint-obj/.../Antiphon.Checkpoints.Git` | Q | **Q** | delete | delete |
| F11b `bin-launcher/.../obj/Antiphon.Checkpoints.Git` | Q | **Q** | delete | delete |

**(c) Ledger snapshot (43 rows):** 31 rows are custody or residue (lingering 16, dirty 5, unpushed 4, keep-list
residue 4, scan incomplete 2). They are decided before the clean, so all three policies keep them quarantined. That
includes `ws-11-d4` (`0eb08952`, unpushed `0f176688`). The 12 `clean: protected_repository` rows
(`Debug/net9.0` x7, `ajv/lib` x5, 12-12 to 12-15, 157.4 GiB) become releases under interim and relaxed. Each passed
slot custody first. Each was later released `Pushed` by operator procedure after a clean/HEAD-on-origin check. For
the interim column, only the six 12-15 rows are census-proven to hold nothing but `refs` (the d4ac4e89 `find -name refs`).
`*.Git` and `objects` names were not searched there, so for the 12-12 and 12-13 rows interim is inferred from the
first hit. **Relaxed deletes every build/package/pushed tree and quarantines F1, F3, F4 and the four custody/unpushed
rows.**

## Live slots (read 2026-12-15 08:50-08:56Z): an urgent prediction

All 8 rows from 08:13Z were closed by c159b77f (08:26-08:27Z; open 0). The read-only census of ignored candidates in
the 14 live slots found:

- `tests/*/bin/Debug/net9.0/refs` in ws-01-d4, ws-02-d5, ws-05, ws-08-d6, ws-10-d2, ws-12 and ws-13-d2. All of
  these except ws-13-d2 carry `coldResetPending` (09c26acf, d8ca8761 or the November f283c0b2/776ac01a). **ws-08 and
  ws-12 were `Releasing` at 08:55Z.**
- `Antiphon.Checkpoints.Git` under `.antiphon/checkpoint-obj/` and `bin-launcher/` in ws-13-d2 and ws-16-d2. These
  are not keep-list paths, so even a **warm** release trips the `*.git` suffix rule. `tools/Antiphon.Checkpoints.Git`
  came with `5ba1a2434` (2026-12-15 01:11Z). It is not in rc30 `e1d575798`. It regresses CARD-2368's rename (CARD-2506).

Under the deployed runner image (strict), that is up to 8 quarantines as these slots release, against a limit of 4.
The interim f464ec2b would still quarantine ws-13-d2 and ws-16-d2. This is inference from the port. No release was
observed for it.

## 5. Recommendation

- **Replace f464ec2b rather than land it as the interim.** Its exemption misses `bin-<label>/refs`
  (real `bin-compaction`), `*.Git` directories (live ws-13-d2/ws-16-d2) and `objects` names. Every runner fix needs a
  server2 image roll, so an interim saves no activation time. Reuse its witness commit `63c6cecd0` (real npm/SDK trees
  through cold resets) and invert its slot-root-under-bin assertion.
- **CARD-2505 (Plan → Code, size M):** `RunnerWorkspaceNoFollowDelete.cs` drops the name lists for the slot-clean
  caller (`registration: true` admin-dir disposal keeps its own checks). `RunnerWorkspaceSlotPool.CleanSlotAsync`
  (:961-1033) swaps `protectRepositoriesUnder`/`RequireNoLinuxRepositoryAncestors` for signature detection plus
  nested custody, and removes the nested `.git` `refuseEntry` once custody passed. Plan should decide whether the
  quarantine-disposal and idle-retirement callers (:1647-1752) adopt the same rule. Tests (Linux-only
  `C0824WorkspaceSlotResetTests`): add F1, F2, F4, F8, F11 and bin-`<label>`/refs. Invert
  `C2368_LegacyRefsStayProtected` and the `C2368` alternate fan-out case (:540-581). Keep or invert
  `C2126_Release_preserves_standalone_git_alternate_used_by_an_external_tag` per the F5 decision. Then roll the
  server2 runner image.
- **CARD-2506 now (size XS, no image roll):** rename `tools/Antiphon.Checkpoints.Git` the way CARD-2368 renamed
  `Antiphon.Server.Git`. It works on the running image as soon as slot tasks branch from it.
- Until the image rolls, follow the CARD-2440 note: release verified-`Pushed` rows and skip the rc pre-run cold reset (CARD-2503).

## Remaining uncertainty

- Which orchestrator session wrote the `c9ee1e20`/`ba0a5077` briefs. The tasks are top-level, `createdBy` is null.
- Whether ws-08/ws-12 quarantined after 08:55Z: not observed.
- Running git in a nested repository reads that repository's config. The Plan must pin safe options (fsmonitor off,
  no hooks run by `rev-list`, ownership).
- The harness models only the name decisions. The holder, mount and readable-descriptor rules are unchanged and were not run.

## Not done, noted

Fix idea, one line: CARD-2505 relaxed clean (signature + nested custody) plus the CARD-2506 rename, then the server2
runner image roll.
