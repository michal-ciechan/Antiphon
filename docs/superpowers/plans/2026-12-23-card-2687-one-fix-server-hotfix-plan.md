# CARD-2687 · Activate one reviewed server fix on the running build

**Recommendation.** Make the running commit the sole parent of a normal rc candidate. Add one read-only Git comparison to the scripts CLI and one procedure to the release runbook. Use existing release, database and startup tools for everything else. The small part is the source difference. The rc evidence still has to cover the actual candidate.

Design base `27d445035e6533df3e4cc900bf1ffd28c1616424` · [investigation D](../../investigations/2026-12-23-card-2683-standing-agent-recovery-detect-failed-always-on-agents-recover-without-a-second-record-back-up-native-conversations-hotfix-activation.md#d--scope-of-the-desktop-activation). No activation authority comes with this plan.

## Ground truth

| Assumption | What the repository establishes | Consequence |
|---|---|---|
| Taking the master tip takes just the correction | From the former server `f7201d37f7ac3a994164026e3bc4c2aa92e5abd0` through fix `57052eadbd9ff55a99efa608947a87915aea3ea4` I counted 435 commits, including `AddReviewFindingEventSyncFailure`, `AddWorkspaceDiskAlertStates` and a model snapshot change. The report's observed build `ba296189a7474b67865caabbe439722dfc591226` is 439 ahead. | Use the live SHA at incident time. These are historical inputs only. There is no evidence here that either migration ran or that a backup was taken. |
| All 435 commits are prerequisites | The fix modifies only `IAgentSessionStore.cs`, `AgentSessionService.cs` and `AgentSessionStore.cs`. Their preimages match the former server exactly. Its parent `73e0f750268a2e57f6dc39c1f284cc56d8f8d705` changes only `WorktreeRetirementRaceTests.cs`. | The production commit is a plausible pick. The regression tests are a separate commit. A textual match alone proves neither compatibility nor execution of those tests. |
| A branch from the running build can go live | The investigated rc tip was 412 commits beyond that build. [The release line](../../release-gates.md#the-release-line) requires the current rc tip. [ReleaseGateCredit](../../../scripts/lib/Antiphon.Nightly/ReleaseGateCredit.cs#L55) accepts a positive numeric suffix. [ReleaseCandidate](../../../scripts/lib/Antiphon.Nightly/ReleaseCandidate.cs#L234) journals an existing line and refuses a missing one. | A different base needs the release owner's D-1 cut, approved 2026-12-23. Branch syntax alone confers no authority. |
| No migration in the pick means startup cannot migrate | [Program](../../../server/Program.cs#L262) records a legacy baseline, migrates, seeds and performs other startup work. [DeployLocal](../../../scripts/lib/Antiphon.Nightly/DeployLocal.cs#L154) in report mode skips restart and checks pending and unknown database-only IDs, allowing known legacy history. | Check both the entire source delta and the actual target history. Review data compatibility separately. |
| Any successful backup command suffices | [Snapshot](../../../scripts/lib/Antiphon.Nightly/PostgresSnapshotRun.cs#L34) defaults to preview and desktop. The remote target requires plain mode. [The drill](../../../scripts/lib/Antiphon.Nightly/PostgresSnapshotRun.cs#L443) takes the newest matching dump. [Status writing](../../../scripts/lib/Antiphon.Nightly/PostgresSnapshotRun.cs#L568) can fail independently of dump success. | Require a fresh target-bound status and use one private destination for this window. |
| Expected SHA selects source and restarts the fleet | [AppHostRestart](../../../scripts/lib/Antiphon.Nightly/AppHostRestart.cs#L252) checks canonical HEAD before stopping. [DevAspire](../../../scripts/lib/Antiphon.Nightly/DevAspire.cs#L435) builds with `SourceRevisionId`. The runner survives. [Linux restart](../../docker-stack.md#linux-server-sha-restart-gate-card-1745) cannot install another image. [Production compose](../../../scripts/lib/Antiphon.Nightly/Server2ServerDeploy.cs#L414) builds the whole project including its sidecar. | Move the clean canonical checkout deliberately. Confirm the actual writer. A runner rollout or control-plane move has a different owner. |

## Decisions

- **D-1 · Resolved yes (operator, 2026-12-23).** When the current rc has advanced past the running SHA, the release owner cuts a separate `rc/YYYY-MM-DD.N` line from the running SHA for this emergency, preserving the advanced ref and its evidence. That line is qualified like any rc: the full Impact and Linux evidence of section 2, with no reduced selection. Tagging, publishing and promoting stay human-only. Record the displaced line and the return plan in the incident. Never deploy a task ref, an unqualified or private hotfix line, master or an old tag. Never rewind a ref. Every other refusal stands: a migration or other excluded change in the difference, a contract change needing a runner rollout, or a running SHA that cannot be verified. The investigation's 412-commit gap is why this matters.
- **D-2 · Limit the first procedure to the incident topology.** Desktop AppHost is the sole production writer with the verified host PostgreSQL service (A2). Refuse an unknown writer, a transition or topology B. Under B leave desktop maintenance intact and follow [production deployment](../../docker-stack.md#production-server-on-the-server2-host-card-1744). A host deployment with a sidecar needs its own approval. No change to restart autonomy or the [rolling runner gates](../../docker-stack.md#staged-server2-rolling-rollout-card-0934).
- **D-3 · Accept one clean, reviewed production commit.** Require exact before **and** after Git blobs for every changed path. This deliberately rejects a clean contextual pick onto different preimages. A path list misses extra edits within a file. Patch IDs can ignore whitespace. A new deployment service, mutable receipt store or auto-rollback would duplicate existing authorities. Keep the proof read-only and separate from release approval.
- **D-4 · Require exact-pin rc admission before switching.** Use the ordinary Windows Impact and Linux evidence and a human preview. This conservative requirement belongs to this procedure. Existing rules distinguish activation from publishing a release. No change to master readiness, qualification credit, release frequency, tags, publishing or promotion.

## Runbook to implement

Use one incident record with UTC, actor, card, reviewed source and review IDs, full SHAs, original and selected refs, command outcomes, evidence locations, recovery owner and next-rc owner. Keep generated evidence private and out of Git. Never copy credentials, dump contents or environment files to the record. Stop at the first failed or unknown gate. Record **prepared**, **published to rc**, **qualified**, **activated**, **recovered** and **reconciled** separately as applicable.

### 1. Establish the incident and build the candidate

1. **Orchestrator and deployment owner** identify the production endpoint, single writer, database and current release line from the deployment record and exact remote ref. Record fresh `GET /health` 200 and `GET /api/version` with full `version` **R** and `land-v2`, the last healthy release receipt, canonical branch and clean HEAD equal to R. Confirm the old build and database belong together. Unavailable, dirty, ambiguous or untraceable builds go to recovery. Never infer R from a runner, a branch name or the latest tag.
2. **Fix owner and independent Final reviewer** identify **F**, the exact landed production commit on master, from the review and post-land receipt. Check `git merge-base --is-ancestor <F> origin/master`, review its single-parent diff and prerequisite chain against R. Require a bug in existing code, the original red/green evidence and a safe, discriminating feature probe with expected old and new observations. Name an isolated test or reproduction usable on the picked build. Refuse missing prerequisites, bundled work, any schema, EF model, migration, DDL, backfill, persisted-format or irreversible write change, public or wire contract change, runner capability or rollout dependency, client, gateway, configuration, build or startup-path change. Inspect behavior even inside admitted files. Route startup picks through [native probes and restore rehearsal](../../release-gates.md#startup-path-rc-picks) and all excluded changes through ordinary integration.
3. **Release owner** records the D-1 choice (fast-forward of the current line at R, or a separate cut from R), the exact rc destination and expected old tip R or a new unoccupied name. Coordinate with the active qualification owner. **Orchestrator** assigns an isolated worktree with `--start-ref <R>`. Its assigned branch starts at R. **Pick author** runs `git cherry-pick -x <F>` once, commits via that pick and pushes only the assigned task ref. Record HEAD **H**. Conflict, empty pick, local amendment, extra prerequisite or any second commit ends this attempt. Never merge the source branch. A busy target or already deployed fix calls for triage, not a new pick.
4. **Reviewer** runs the proposed check below from a trusted tools checkout containing CARD-2687 against a local repository containing R, F and H. The old server need not contain this helper. Record tools SHA, the successful comparison, full reviewed diff, prerequisite verdict and independent approval of H. Verify the fix on the candidate with the named reproduction and protected negative case. When tests live only on master, use a separately owned test-only replay on R and H or an external behavioral probe. Label any replay SHA separately. Never add the tests or tooling to H, transfer its replay credit to H or assume changed-area selection discovered absent tests.

### 2. Publish and qualify that same commit

1. **Explicitly commissioned Merge** owns the named target. For an existing line start at its current tip R and use `git merge --ff-only <H>` on the assigned branch. For the authorized new cut use H as the cut pin from R. Observe [Merge verification](../../orchestration-loop.md#merge-verification-is-short-2026-11-18) including graph, index, evidence-diff, compilation and source scans, and [strict cut receipts](../../orchestration-loop.md#rc-cut-receipts) for the cut. Count valid overlaps once. If gates require additional tracked changes, repairs or unavailable tooling on this pin, leave the one-fix path. No suppressed checks, synthetic merge commit or incidental index refresh in H.
2. Only the authorized Merge publishes that exact pin, fast-forward or new ref only, with `git push origin HEAD:refs/heads/<rc-line>`. Confirm with `git ls-remote origin refs/heads/<rc-line>`. Stop for movement, collision, ambiguity or divergence. Never force, rebase a reviewed pin, or use ordinary master land for the rc port.
3. **Qualification owner** follows [Impact](../../release-gates.md#impact-qualification-and-human-publication-card-2607) and the [rc operating procedure](../../../.claude/skills/antiphon-rc-qualification/SKILL.md). Journal `release-candidate --ref <rc-line> --release-root <root>` at H. Use the candidate's own checkout and scripts, preflight, workspace-slot checks, private roots, instrumentation and native lock. Only the human may stop an active qualification. Wait for that lock. For a fresh line use `impacted-classes --range <R>..<H> --release-uncapped --json` with first-cut Impact, no carry, only if R is an admissible baseline. Otherwise use the approved earlier ancestor covering all owed work or refuse. For an eligible same-line repair use the restart planner, prior failures first and only validated carry. Never import a later or divergent run. Run incomplete selections whole within Impact.
4. Require the matching journal, run ID, full pin, completed Windows execution, coverage, report delivery, successful exits and [CARD-2368 Linux packs](../../release-gates.md#serialising-the-two-lanes). **Human release owner** inspects `publish-release --candidate-id <id> --impact-run <run> --release-root <root> --checkout-root <checkout> --what-if` and confirms admission and current rc designation at H. No write-mode publisher here. Red, missing proof, a moved pin or pending native work leaves R serving. Preserve the run and route failures to Debug. Only a new qualified pin can replace this one.

### 3. Snapshot, build and activate

1. **Operator** opens a window from an independent native Windows PowerShell session outside agent Job Objects. Confirm the rollback owner has an independent shell, the old source, receipts and an authorized way to recover even if the API cannot dispatch. If recovery depends solely on this server staying up, refuse the window. Follow [restart ownership](../../orchestration-loop.md#orchestrator-operational-autonomy-restart-rollout). No queued or active land, half-reset tree, conflicting maintenance, phase-2 phone-home config, active restart or launch lock. At handoff require the remote selected tip still H and the healthy old canonical build still R. Exclude concurrent deployments and database maintenance. Record runner identity and eligibility. A linked worktree or unowned change stops the window.
2. **Database operator** uses `scripts\antiphon.cmd deploy-local --report` at R, with no container override. Require exit 0 and `DEPLOY VERDICT: ok`. The admitted delta leaves the migration tree identical at H. Confirm the resolved AppHost endpoint, database and verified SSH Docker context are the snapshot source. Use an unused owner-private destination under an existing approved backup parent, outside sync and source. Preview with `--what-if`, then run the following commands individually. Inspect each result before proceeding.

   ```powershell
   scripts\antiphon.cmd postgres-snapshot --target server2 --plain --database <verified-db> --destination <window-dir> --execute
   scripts\antiphon.cmd postgres-snapshot --target server2 --plain --database <verified-db> --destination <window-dir> --restore-drill --execute
   ```

   Here `server2` is the snapshot tool's database target enum. Never default to desktop, supply `--container` or copy a plain dump to a sync service. Require actual execution, exit 0, one fresh `antiphon-<utc>.dump` and matching `snapshot-status.json` (target, UTC, exit, positive bytes above the minimum, table count, usable SHA-256 prefix). Record the private locator and metadata. Require the labelled scratch-only drill to restore that dump, matching bytes, positive plausible public-table count and successful cleanup. No live restore. Any discrepancy stops before changing the checkout.
3. **Build owner** proves AppHost builds on native Windows at H while R still serves. Reuse an equivalent exact-pin build receipt from qualification. If missing, in a clean isolated build checkout at H run `scripts\antiphon.cmd build-slot --label hotfix-apphost -- dotnet build Antiphon.AppHost "-p:SourceRevisionId=<H>"` in native output. Record slot, SHA, exit and elapsed time. A refusal or build failure leaves R untouched. Never start that copy.
4. **Operator or authorized orchestrator** follows the [canonical runbook](../../apphost-runbook.md#first-start-and-apphost-restart). Fetch the named rc ref. Advance the clean local tracking rc branch by fast-forward only, or have the operator select the approved new tracking line at H without moving any existing ref. Preserve the original branch and user files. No master pull, reset, detached task checkout or worktree override. Require canonical HEAD H. Run `scripts\antiphon.cmd restart-apphost --expected-server-sha <H>` with defaults. The restart owns the leased restore and stamped production build. No copied binaries, second launcher, nested slot or `--no-build`.
5. **Deployment owner** requires exit 0, dashboard and client, fresh health 200, canonical HEAD and fresh production `/api/version.version` both exactly H, `land-v2`, `verify-dev-stack --skip-browser`, authenticated service access, intact runner eligibility and the agreed feature result. Inspect registered children, land state and startup logs. Run `deploy-local --report` after startup and require unchanged history because startup itself can write. Record desired and observed SHAs and feature evidence. A healthy predecessor, a descendant or an accepted request alone cannot pass. For the example, demonstrate unrelated fencing no longer vetoes admission while a real overlap still refuses in an isolated fixture. Use only an approved canary for live evidence. Do not start or replace a person's conversation as a test.

### 4. Recover and reconcile

- **Before shutdown**, a refusal means withhold activation. Preserve the old healthy service and resolve the rc disposition with the release owner. If the canonical ref was already selected, record the mismatch and prevent unintended relaunch under the operator's [maintenance procedure](../../apphost-runbook.md#scheduled-tasks-and-deliberate-downtime). **After an attempted restart**, record actual service identity. On exit 3 inspect both locks and ownership. On 1 or 4 diagnose launch, Docker and child state. On 5 preserve the retained lock and running child. On any other failure, unknown version, failed capability or failed canary, withhold success, retain logs and involve Debug. No blind retry, lock deletion or automatic revert on an infrastructure timeout.
- **Attributable regression.** Follow [forward recovery](../../apphost-runbook.md#failed-startup-path-pick). The release owner commissions a separate recovery task at the unchanged current tip H. Run `git revert --no-edit <H>`, get independent review and require the resulting commit **K** to have sole parent H and `git diff --exit-code <R> <K> --` to be empty. If the line moved, stop for ordinary integration. Publish through authorized Merge and qualify K afresh, including the runbook's native probe and restore rehearsal. Preserve failed evidence, repeat the applicable database and canonical restart gates at K, then prove K, old behavior and service health. During an outage use the independent recovery owner and recorded last healthy pin. Missing authority, inability to qualify or unavailable server-dependent checks require operator incident recovery, never invented receipts. No history reset, tag movement, EF Down or database rewind. A data incident requires a separate human restore decision accounting for writes since the dump.
- **Release owner and Merge** track R, F, H, any K and the displaced rc in the incident through the next cut. Follow [rc-to-master integration](../../release-gates.md#merging-the-rc-line-into-master-merge-role) with a real merge commit from the current master tip, even when F already landed. Check the result retains subsequent master fixes and the intended behavior. For any continuing line lacking the correction, use a reviewed dependency-checked port. Never cherry-pick an already present fix twice. Before the next rc can supersede H require an ancestry or reviewed equivalent-diff record, the regression test and its negative control passing there, normal qualification and verified activation. An ancestor alone can have been reverted. After K carry the rollback disposition to master and block reintroduction until a reviewed replacement passes. Keep the incident open for missing evidence.

## Small command and slices

```text
scripts/antiphon hotfix-check --repository <local-repo> --running <R> --fix <F> --candidate <H>
```

**S1 · Commit and push the failing witnesses.** Add `tests/Antiphon.Tests.Scripts/Scripts/Card2687HotfixCheckTests.cs` and link `scripts/lib/Antiphon.Scripts/HotfixCheckCommand.cs` in [the Scripts test project](../../../tests/Antiphon.Tests.Scripts/Antiphon.Tests.Scripts.csproj) like DiskCensusCommand. For the new entry point supply only a compiling, unregistered fail-closed shell returning `unavailable` with no proof. Exercise its real command boundary with a writer and a read delegate taking a repository and commit. Require precise verdicts below. Run CP-1. The acceptance and refusal assertions must fail for missing behavior. Compilation failure, exceptions from fixture setup and zero discovery do not count.

**S2 · Implement and document, commit and push, rerun CP-1.** Register the command and usage in [Program.cs](../../../scripts/lib/Antiphon.Scripts/Program.cs#L141). Keep the comparison in the one new file. Use [NightlyArgs](../../../scripts/lib/Antiphon.Nightly/NightlyArgs.cs) for required flags. No execute switch, network, worktree edits, deploy action, DB access or new dependencies.

- Require an explicit local repository with complete objects and three full lowercase 40-hex IDs. Read F and H once each through [TestSelectionGit.Run](../../../scripts/lib/Antiphon.Nightly/TestSelectionGit.cs#L64). Use `git diff-tree -r -z --raw --no-abbrev --no-renames --no-ext-diff --no-textconv --ignore-submodules=none --pretty=format:%H%x20%P <id> --` with the format as one literal argument. The first line identifies the requested commit and exactly one parent. H's parent must be R. Missing output, roots, merges, failed or undecodable reads and malformed records refuse. On the historical F this exact read produced the expected parent followed by three regular-file edits.
- Require identical nonempty raw bodies by ordinal comparison. Validate the common body once. Consume every NUL-terminated header/path pair. Permit only `M` with old and new mode `100644` and full, different blob IDs. Admit direct C# files in `server/Application/Services/`, `server/Application/Interfaces/` or direct `*Store.cs` files in `server/Infrastructure/Data/`. Use ordinal literal directories and simple ASCII identifier stems. All else refuses, including additions, deletions, renames, links, migrations, snapshots, model files outside this set and runner contracts. Review owns semantic changes hidden behind allowed names.
- On success emit one comparison result with R, F, F's parent, H, count and paths. State its scope as source equality only. Usage exits 2. Unverifiable Git, shape, scope or difference exits 1 with a stable reason and no success record. Never print blobs, raw stderr or credentials. Add the procedure above under `docs/release-gates.md` with a pointer from `docs/apphost-runbook.md`. Retain the canonical restart and rollback procedures there. Review registration and the live-operation boundaries in the diff.

## Guards and positive controls

One exact method per row in `Card2687HotfixCheckTests`. Use the production reader in V-1. In one [NightlyFixture-style repository](../../../tests/Antiphon.Tests.Scripts/Scripts/RcProjectSelectionTests.cs#L899), create R, a source parent carrying an unrelated migration, F changing the three example paths, and H branching from R with exactly those edits. Use libgit2 in process. Also feed a sibling of H with an extra migration. Other methods supply synthetic Git responses through the same parser with private writers. Keep variants inside methods. Assert exit, reason and absence of success on each refusal.

| Guard | Method and decisive observation | Positive control after landing |
|---|---|---|
| G-1 · proof identity | V-1 `ExactServerPick` returns 0, names the correct four IDs and three paths. Extra migration on the sibling gives difference. | PC-1 substitute F for H in the result. The candidate ID assertion fails. |
| G-2 · explicit pins | R-1 `RequiresFullPins` rejects short, missing, repeated or malformed input before any read. | PC-2 permit a 39-digit R. The zero-read assertion fails. |
| G-3 · trustworthy observations | R-2 `BindsBothReads` rejects a returned foreign SHA, read failure or timeout without proof. | PC-3 ignore the returned F identity. A foreign header with otherwise equal data passes. |
| G-4 · one source commit | R-3 `SingleSourceParent` refuses root or two-parent F. | PC-4 take only the first source parent. The two-parent case passes. |
| G-5 · direct child | R-4 `OnlyChildOfRunning` refuses an intermediate parent or second parent on H. | PC-5 accept any sole parent. The intervening-commit case passes. |
| G-6 · complete delta | R-5 `MatchesAllBlobs` refuses an extra or missing row, altered old or new blob, path or mode. | PC-6 compare only the first pair. A second-file edit passes. |
| G-7 · complete framing | R-6 `CompleteRecords` rejects equal empty, odd or unterminated bodies. | PC-7 accept an absent final NUL. The truncated pair passes. |
| G-8 · ordinary edits | R-7 `RegularEditsOnly` refuses equal non-modifications, link or mode changes. | PC-8 allow 100755 as a new mode. The executable change passes. |
| G-9 · closed scope | R-8 `ServerFilesOnly` rejects equal deltas editing a migration, snapshot, model, runner, DTO, route, startup file or disguised path. | PC-9 admit `server/Migrations/` as a fourth directory. The matching migration edit passes. |

Nine guards, nine distinct controls. TestDesign should bind each compiling change to its assertion and append the formal verification design. Mutation alone runs the bound post-land baseline, red and restored green with `/*/*/Card2687HotfixCheckTests/<exact-method>`. No production mutations.

**Runbook controls for Review.** Walk a successful synthetic record through sections 1–4. Remove or change one fact at a time and require the indicated stop. These are paper exercises for existing owners, separate from code mutation.

| Step | Alteration and expected stop |
|---|---|
| Admission | Version differs from canonical HEAD, a second writer exists or a separate D-1 line is not cut from R → no pick. Remove Final approval, a prerequisite or introduce a runner requirement inside an allowed service → no publication even with matching blobs. |
| Qualification | Change the remote pin or remove a strict receipt, Windows result or Linux pack → no credit or activation. A live native owner means wait. |
| Database | Introduce a pending ID, preview-only success, stale status, wrong target or failed drill → leave the checkout and old process alone. |
| Build and restart | Supply a failed build, linked checkout, active lock, land in progress or wrong expected SHA → withhold shutdown. Give health 200 with the wrong loaded SHA, missing capability or a failed feature probe → withhold activation. |
| Recovery and return | Substitute an unrelated timeout or a changed revert tree → no revert publication. Present a later candidate containing F followed by a revert → the missing behavior blocks reconciliation. |

## Existing tests affected

No changes to migrations, public DTOs/routes, operation labels, remote script functions or statement budgets. The [CARD-1782 table](../../../tests/impacted-classes.json) lookup on the six planned paths selected `solution-test-project-membership` and `test-fixture-cleanup` (`TestProjectSolutionMembershipTests`, `TestFixtureCleanupGuardTests`), no Windows filters. Preserve derived consumers including `ReleaseBranchModelDocumentationTests`, `DockerStackDocumentationTests`, `CliEntryTests`, `CliLauncherTests` and `Card2269DiskCensusCommandTests`. No existing assertion changes. Reconcile the actual range for rc. [Standing rule 8](../../orchestration-loop.md#standing-operating-rules) limits Code to the new class.

## Performance budget

[Performance standards](../../testing-and-build.md#performance-standards) apply. Scripts / Integration, portable **Any**. Runner defaults revision 2 and the session catalogue showed eligible Linux and Windows lanes. Inherit placement. Native production work is separately owned. The test project links the command and references Nightly. The CLI already references Nightly, LiveLane and CliLauncher. No new project edge or slow service. Wider consumers stay with rc.

- **Measurement.** [CARD-2678 retained Scripts sample](2026-12-23-card-2678-disk-census-mounted-volumes-plan.md#performance-budget), Dec 14–23, 29 verified 1–20 pass rows on 24-core Debian 12, load 5.62–48.41, analyzers off. Median build/driver pair 63 s. Nearest-rank build, driver, paired and wait p95s were 102.8, 34.7, 112.25 and 135 s. Paired rank 28 was CP-3, `20261221-204431-f60b`, `51e7b3d6c09735eb1220af3af4a428bb5732d4e8`. Proxy only. Under CARD-2687/1404 collect both passes and up to 20 comparable routine green samples per OS over 14 days. Reprice at twice observed p95. No timing-only runs.
- **Phases.** Expect 65–80 s per row, batch and run, roughly 2–3 min for both versions before waits. Allow 50 s build, 12 s discovery and host, 1 s repository setup, under 1 s per in-memory test, 1 s Linux or 8 s Windows for V-1 Git, 2 s cleanup and remaining driver overhead. One build and host per SHA. One tiny real fixture, no Docker, readiness, web host, DB, migration, restore or live runner. Normal methods own their data. A single pass over each difference scales with its bytes.
- **Starts and bounds.** V-1 alone exercises Git's real output framing in the Scripts test project. Setup/body/teardown starts are 0/4/0 on Linux and up to 0/12/0 with Git for Windows launchers (about 7.2 s at 0.6 s each). Use the assembly-local `ParallelLimiter<GitProcessSpawnLimit>` for fixture-only Git. Others start 0/0/0. Use the existing 30 s read ceiling including output drain. Inject read failure directly. No new timer, sleep, CLI text assertion or host-speed verdict. Pure assertions share no mutable state.
- **Evidence.** Keep ignored `.antiphon/checkpoints/<run-id>/` reports, build logs, fresh TRX, phase journals and unedited CHECKPOINT lines. Record SHA, lane, category, host/load, exact membership, waits, build, discovery, fixture I/O, process spans, body, teardown and wall separately. Mark unknown spans and remainder. Keep real snapshot, scratch, build, restart and health timings in the operator record. No new operational timeouts. Any selection, batch or run expected or observed above 30 min requires Debug with run identity and timings.

Cost and the closed checkpoint list are in [Verification design](#verification-design) below.

## Known issues

The helper cannot attest review, database identity, runtime compatibility or activation. Missing evidence means stop. A snapshot cannot preserve later writes. Forward recovery costs another qualification and restart. [Outside writers](../../project-context.md#threat-model-operator-decision-2026-11-29) replacing owned files after admission are unsupported. Rechecking owned files per step adds complexity. The named rc publisher, canonical land process, watchdog and startup migration code can change shared state across handoffs. Those observations and the post-restart checks have distinct owners and purposes.

## Activation

Landing CARD-2687 makes the helper available on the next CLI invocation from an updated tools checkout. **No server or runner restart, migration, release, snapshot or deployment for this card.** A future operator-owned rehearsal must retain both activation and recovery receipts before the procedure can be called proven in service.

## Verification design

Appended by TestDesign at Plan tip `ce80b7ff3ddc97b22a78f112591c9a8b1df685ee`. The fix design above stands. This section fixes the oracles, the guard-to-control binding and the one checkpoint.

### Inspection

| Bodies read | Boundary and coverage |
|---|---|
| This plan, S1–S2 and the guard table | Nine guards G-1…G-9, one method each (V-1, R-1…R-8). One refinement below: PC-6 names a prefix comparison instead of "first pair", because the plan's single ordinal body comparison has no pair loop to break. |
| `TestSelectionGit.cs:64–102` | `Run` throws `TestSelectionRefusal` for a timeout, a disallowed exit, more than 16 MiB or undecodable output. `diff-tree` is not a `Fixed` read, so every call starts git and nothing is cached across reads. R-2 injects that exception through the read delegate. |
| `RcProjectSelectionTests.cs:897–978` (`Repo`) | The nearest fixture: `NightlyFixture` root with spaces, libgit2 `Repository.Init`, `core.autocrlf=false`, `Put`/`Commit`/`Checkout`, disposal of both. V-1 reuses this shape. No CLI replay in setup. |
| `Card2269DiskCensusCommandTests.cs:1–80` and `DiskCensusCommand.cs:119–190` | The model for an in-process command boundary: `Execute` with writers and injected delegates, exit code returned, no process. |
| `Antiphon.Tests.Scripts.csproj:60–61,106–110` | Link pattern for the new command file. `GitProcessSpawnLimit`, `ProcessSpawnLimit` and the libgit2 config isolation hook are already linked. |
| Real `git diff-tree` on F `57052eadbd…` with the plan's exact arguments | Output is `<F> <parent>` LF, then per path `:100644 100644 <old> <new> M` NUL `<path>` NUL. The body is everything after the first LF. Synthetic responses below use this framing byte for byte. |

### Delivery inventory

Zero asynchronous deliveries. `Execute` returns an exit code and writes synchronously to two caller-owned writers. No queue, persistence, recovery or session input. Substitutes: the synthetic read delegate replaces git for R-1…R-8. V-1 uses the production reader against a real repository.

### Command contract the tests pin

`HotfixCheckCommand.Execute(string[] args, TextWriter output, TextWriter error, Func<string, string, string> read)` returns the exit code. `read(repository, commit)` returns raw `diff-tree` stdout or throws `TestSelectionRefusal`. The production reader is the S1-visible `HotfixCheckCommand.ReadCommit`, which calls `TestSelectionGit.Run` with the plan's arguments. Names may change in Code if the tests change with them.

- **Success, exit 0.** `output` gets exactly one line: `hotfix-check: ok running=<R> fix=<F> fix-parent=<P> candidate=<H> count=<n> scope=source-equality paths=<p1>;<p2>;…` in git order. `error` stays empty.
- **Refusal.** `output` stays empty (the "no success" assertion). `error` gets one line `hotfix-check: refused reason=<reason>`. Usage exits 2 with `usage`. Everything else exits 1 with one of: `git-unverifiable` (read threw, empty output or no header line), `identity` (header commit differs from the request), `fix-parent` (F has zero or two parents), `candidate-parent` (H has other than exactly one parent, or it is not R), `difference` (bodies differ by ordinal comparison), `framing` (empty body, unterminated or odd fields, malformed record header), `edit` (status other than `M`, a mode other than `100644`→`100644`, or equal old and new blobs), `scope` (path outside the admitted set: a direct child of `server/Application/Services/` or `server/Application/Interfaces/` whose stem matches `^[A-Za-z][A-Za-z0-9_]*$` plus `.cs`, or such a direct child of `server/Infrastructure/Data/` ending `Store.cs`; ordinal comparison).
- **Check order**, so each case's first failing fact is reproducible: arguments → read F → F header → read H → H header → body equality → framing → edit shape → scope. Each refusal case keeps every earlier check passing.

Each method asserts, in this order: read log (where it is decisive), exit, reason, empty `output`. The S1 shell returns 1 with `reason=unavailable` and does no reads. So every V/R method is red at S1 on exit or reason, never at setup, compile or discovery.

### Proves it works now

- V-1: an exact pick on real Git objects passes and a sibling carrying an extra edit does not | Scripts / Integration, real git through `ReadCommit` | `Card2687HotfixCheckTests.ExactServerPick` | Fixture: R (three example files plus `server/Migrations/.gitkeep`); P = R + `server/Migrations/20261201000000_Unrelated.cs`; F = P editing `server/Application/Interfaces/IAgentSessionStore.cs`, `server/Application/Services/AgentSessionService.cs` and `server/Infrastructure/Data/AgentSessionStore.cs`; H = checkout R + the same three contents, parent R. Expect exit 0, then `running=R fix=F fix-parent=P candidate=H count=3` and the three paths in that order. Second case: S = checkout R + the same three edits + added `server/Migrations/20261202000000_Extra.cs`, one commit, parent R. Expect exit 1, `difference`, empty output. **S1 red:** exit 1 instead of 0. Mark this method with `[ParallelLimiter<GitProcessSpawnLimit>]`.

### Guards the regression

All use the synthetic delegate, which records `(repository, commit)` and returns a scripted response. `Valid()` builds an F/H pair: F header `<F> <P>`, H header `<H> <R>`, one shared two-record body editing `server/Application/Services/AgentSessionService.cs` and `server/Infrastructure/Data/AgentSessionStore.cs`. Each case changes one fact. IDs are fixed literal 40-hex strings.

- R-1: malformed pins reach Git | `RequiresFullPins` | Cases: missing `--candidate`, missing `--repository`, `--fix` repeated, unknown flag, 39-hex R, 41-hex R, uppercase F, non-hex H. Each: read log empty first, then exit 2, `usage`, empty output. **S1 red:** exit 1 instead of 2.
- R-2: a foreign or failed observation becomes proof | `BindsBothReads` | Control: `Valid()` gives exit 0 and read log exactly `[(repo,F),(repo,H)]`. Then F header names a foreign commit (body still equal) → `identity`. H header names a foreign commit → `identity`. F read throws `TestSelectionRefusal("git-read-failed:diff-tree:128")` → `git-unverifiable`, read log `[F]`. H read throws the timeout form (`…:-1`) → `git-unverifiable`. F returns empty → `git-unverifiable`. **S1 red:** control exit 1 instead of 0.
- R-3: a root or merge fix is accepted | `SingleSourceParent` | F header `<F> ` (no parent), then `<F> <P> <P2>`; both with the valid body. Expect `fix-parent`. **S1 red:** reason `unavailable`.
- R-4: a candidate not directly on R is accepted | `OnlyChildOfRunning` | H header `<H> <X>` with X ≠ R, then `<H> <R> <X>`. Expect `candidate-parent`. **S1 red:** reason.
- R-5: a partial delta is accepted | `MatchesAllBlobs` | Order: H body = F body + one more admitted record (`server/Application/Services/AdvisoryChangePolicy.cs`); H body missing its second record; H's second record with a different new blob; with a different old blob; a different path; a different new mode. Expect `difference` each. **S1 red:** reason.
- R-6: an incomplete body is parsed as complete | `CompleteRecords` | Both bodies equal in each case: empty; header NUL with no path; last path without its final NUL; header with a 39-hex blob. Expect `framing`. **S1 red:** reason.
- R-7: a non-edit passes | `RegularEditsOnly` | Equal bodies with status `A`, `D`, `T`; modes `100644 100755`, `120000 120000`; old blob equal to new blob. Expect `edit`. **S1 red:** reason.
- R-8: a path outside the server set passes | `ServerFilesOnly` | Equal one-record edits of `server/Migrations/AppDbContextModelSnapshot.cs` (first), `server/Migrations/20261128220532_Baseline.cs`, `server/Domain/Agents/RunnerBindingInvalidation.cs`, `src/Antiphon.SessionRunner/Program.cs`, `src/Antiphon.SessionRunner.Contracts/ProcessStopIntentDto.cs`, `server/Api/Endpoints/AfterMergeEndpoints.cs`, `server/Program.cs`, `server/Infrastructure/Data/AppDbContext.cs`, then disguised: `server/Application/Services/Sub/X.cs`, `server/application/services/X.cs`, `server/Application/Services/../../Migrations/X.cs`, `server/Infrastructure/Data/Migrations/XStore.cs`, `server/Application/Services/X Y.cs`, `server/Application/Services/X.cs.orig`. Expect `scope`. Neighbour: `server/Infrastructure/Data/AgentSessionStore.cs` alone passes. **S1 red:** reason.

### Guard inventory

| Guard | Plan ref and safety-critical invariant | Control |
|---|---|---|
| G-1 | D-3 · the success record names exactly R, F, F's parent and H | PC-1 |
| G-2 | S2 · only explicit full lowercase pins reach Git | PC-2 |
| G-3 | S2 · each read is bound to the requested commit; a failed read never yields proof | PC-3 |
| G-4 | D-3 · F has exactly one parent | PC-4 |
| G-5 | D-3 · H's sole parent is R | PC-5 |
| G-6 | D-3 · the whole raw bodies are ordinally equal | PC-6 |
| G-7 | S2 · every NUL-terminated header/path pair is consumed and complete | PC-7 |
| G-8 | D-3 · only `M` 100644→100644 with different full blobs | PC-8 |
| G-9 | D-2/D-3 · only the closed server path set | PC-9 |

The plan's runbook paper exercises belong to Review and the operator. They are not code guards and get no PC.

### Positive controls

**9 guards, 9 mapped, 0 missing, 0 duplicate PC maps.** One variant `v1` per row. All are **binding required after Code**: bind literal payloads, source sites and assertion order at the confirmed landing. Every defect is in `scripts/lib/Antiphon.Scripts/HotfixCheckCommand.cs` only. No fixture edits.

| PC | Compiling production defect | Filter | Expected red |
|---|---|---|---|
| PC-1 | Write F's ID in the `candidate=` field of the success line. | `/*/*/Card2687HotfixCheckTests/ExactServerPick` | `candidate=` assertion: expected H, got F. |
| PC-2 | Pin pattern accepts 39 or 40 lowercase hex (`{39,40}`). | `/*/*/Card2687HotfixCheckTests/RequiresFullPins` | 39-hex R case: read log expected empty, has two reads. |
| PC-3 | Header check skips the commit-ID comparison and keeps the parent parse. | `/*/*/Card2687HotfixCheckTests/BindsBothReads` | Foreign F case: exit expected 1, got 0. |
| PC-4 | Take the first parent when one or more are present instead of requiring exactly one. | `/*/*/Card2687HotfixCheckTests/SingleSourceParent` | Two-parent case (root still refuses): exit expected 1, got 0. |
| PC-5 | Require one parent on H but drop the `== R` comparison. | `/*/*/Card2687HotfixCheckTests/OnlyChildOfRunning` | First case (parent X): exit expected 1, got 0. |
| PC-6 | Compare only F's length: `string.CompareOrdinal(h, 0, f, 0, f.Length) == 0`. | `/*/*/Card2687HotfixCheckTests/MatchesAllBlobs` | First case (extra admitted record on H): exit expected 1, got 0. |
| PC-7 | When the final path has no NUL, take the rest of the body as the path. | `/*/*/Card2687HotfixCheckTests/CompleteRecords` | Unterminated case: exit expected 1, got 0. |
| PC-8 | Accept new mode `100644` or `100755`. | `/*/*/Card2687HotfixCheckTests/RegularEditsOnly` | `100644 100755` case: exit expected 1, got 0. |
| PC-9 | Add `server/Migrations/` as a fourth admitted directory for direct `.cs` files. | `/*/*/Card2687HotfixCheckTests/ServerFilesOnly` | First case, `AppDbContextModelSnapshot.cs`: exit expected 1, got 0. |

Code runs ordinary V/R. Review judges the evidence and the pending recipes before land. Post-land Mutation runs **all nine** on the bound snapshot, one exact method filter each, Min 1: forced build and green baseline, break and rebuild for the named red, restore exact bytes and rebuild for green. Require exits 0/1/0 and passed 1/0/1 with one executed each time and no skips. Setup, compile, selector or a different failing assertion earn no red credit.

### Out of scope

- The runbook (sections 1–4) is operator procedure, not code. Review walks its paper controls. No snapshot, build, restart, rc cut or qualification runs here.
- Hidden semantic changes behind admitted paths are Review's (plan S2). The tests prove source equality and shape only.
- Review checks in the diff that `Program.cs` registers the command and that writers carry only IDs, counts, paths and reasons (no blobs, raw stderr or credentials). Not safety-critical here (high-trust environment), so no guard.
- A recheck of the repository between the F and H reads is complexity under CARD-2590. Outside writes to the local repository are unsupported.

### Existing tests affected

None changed. The plan's CARD-1782 lookup stands (`TestProjectSolutionMembershipTests`, `TestFixtureCleanupGuardTests`); leave both and the derived consumers to rc. V-1's fixture disposes the libgit2 repository and the `NightlyFixture` like `Repo`. No migrations, public DTOs/routes, operation labels, remote script functions or statement budgets.

### Checkpoints

One closed row covers S1 (red) and S2 (green), one leased build and one exact class filter each, native outputs. **Any** lane, as the plan inherits. The class does not exist yet; check the nine names in each fresh TRX. Internal case loops add no results.

totalTimeoutMinutes: 6
totalTimeoutOverrideReason: CARD-2687 single Scripts row at twice the Windows-inclusive proxy pair p95 of about 152 seconds, rounded up.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests.Scripts -> bin-c2687-hotfix/` | any-hotfix | `/*/Antiphon.Tests.Scripts/Card2687HotfixCheckTests/*` | V-1, R-1, R-2, R-3, R-4, R-5, R-6, R-7, R-8 | 9 passed, 0 failed or skipped | 9 | 6 |

```sh
plan=docs/superpowers/plans/2026-12-23-card-2687-one-fix-server-hotfix-plan.md
scripts/antiphon build-slot --label c2687-import -- scripts/antiphon checkpoints import --plan "$plan" --out .antiphon/card2687-plan-import.yaml
scripts/antiphon checkpoints run --plan "$plan" --rows CP-1 \
  --expected-source-sha "$(git rev-parse HEAD)" --row-timeout 6m --total-timeout 6m \
  --total-timeout-override-reason "CARD-2687 one Scripts row at twice Windows-inclusive proxy p95" --hard-wall-timeout 11m
```

At S1 the row is expected red: 9 executed, 9 failed, each on exit or reason. At S2: 9 passed. On exit 75 run `scripts/antiphon checkpoints wait <run-id>` to completion. Exit 4 means no slot and no execution. Code and Review keep evidence-diff and a clean merge-tree.

### Cost

- **Measured proxies.** Linux: the plan's CARD-2678 Scripts sample, 29 verified pairs on 24-core Debian 12, median pair 63 s, p95 build 102.8 s, driver 34.7 s, pair 112.25 s, admission wait 135 s. Windows: one desktop run `20261223-190545-8852` (8 cores, Windows 10 19045, analyzers off) gave single-method Scripts drivers of 29.2, 31.5 and 41.7 s; its build was a different project and is not used. Windows pair proxy = 102.8 + 41.7 + 7.2 (V-1 Git) ≈ 152 s. Provisional, n=3; the plan's CARD-1404 collection reprices it.
- **Ordinary V/R floor (Code) = 6 min** (2 × 152 s rounded up), **12 min** with the S1 red run. Admission headroom 5 min (2 × 135 s) gives an 11 min hard wall. Typical Linux ≈ 63 s per pass.
- **PC floor (Mutation) = 171 min**: 9 cycles × (3 × 6 min + 1 min handling). Typical Linux proxy 9 × (3 × 63 s + 60 s) ≈ 37 min. **Combined floor 177 min**, 183 with S1 red, excluding waits, authoring, binding and reporting.
- **Import checked** (TestDesign, 2026-12-23). Tool built in 32 s under a build slot (0 s wait, 33 s held). One build, one row, Min 9, estimate 6, imported row timeout 18. `WARNING refused: checkpoint-total-below-derived` (6 below derived 22); with the reason it exits 0 and records `explicitTotalMinutes: 6`. Keep the run command's overrides. Import validates the manifest only.
- **Savings.** One class row instead of a build per method saves eight build/driver pairs per pass, about 8.4 min at the Linux median.
- **R10/R11.** Process starts setup/product/teardown: V-1 0/4/0 on Linux (two reads per case), up to 0/12/0 with Git for Windows launchers, about 7.2 s at 0.6 s each. R-1…R-8 0/0/0. Fixture state comes from libgit2 in process: four commits plus one sibling, four tiny files. No history replay, no Docker, database, host or clock; no product deadline beyond `TestSelectionGit`'s 30 s read ceiling, which V-1's tiny reads cannot approach. Work is one ordinal comparison and one linear pass per body, so doubling input doubles work. Synthetic methods share no mutable state and run in parallel; only V-1 takes `GitProcessSpawnLimit` because it starts git. One cold build per row, warm on S2. No seam or budget gap.
