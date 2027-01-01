# rc/2027-01-01 · Release credit plan

**Fresh Impact from `96099a5b5e` runs all ~392 groups with zero carry. Reserve 10–12 h on Windows after launch.** No single omission saves a group. Plan only, no cut or ref.

## Decisions

**D-1.** Use `git merge-base 28b79c703d origin/master`, B = `96099a5b5ed1ce902e18bcafec36cbff9e5e5dfe` (31a). [CARD-2607 steps 2–4](../../release-gates.md#impact-qualification-and-human-publication-card-2607) require a proper ancestor and zero carry on a first cut. B needs no green. A later base risks omissions. A synthetic merge changes the pin. Full saves no time and Incremental earns no credit.

**D-2.** Use [both strict cut lanes](../../orchestration-loop.md#rc-cut-receipts) before the ref. Allow **4–5½ h pin to start** plus exceptional queues or repairs. 31b deferred Windows cut rows beyond invariants and launched during Linux work. `RcImpactCredit.Admit` needs the Linux admission packs at credit and reads neither cut report. Repeating that exception needs an explicit operator order. With it, budget **40–75 min from pin** including mandatory gates and Linux cut companions.

## Ground truth

Linux rehearsal on fetched M = `de88082de9dce727cc83f02eb05d4c1bbdd81ff2`. The unchanged selector at `eafc975b1e` read M’s export. Replay checked M’s Git blobs.

| Proposed base | Classes / explicit suites / reasons | Actual replay and cost |
|---|---:|---|
| Credited 31c `28b79c703d` | 1,855 / 32 / 51 | REFUSED impact-ancestry |
| Original 31b `ca59dbae43` | 1,857 / 32 / 51 | Same refusal. Repair ports have different SHAs |
| Common ancestor B | 1,860 / 32 / 52 | ACCEPTED. Linux 66 rows / 191 min, Windows 71 / 243 |
| Older `886848cee5` | 2,404 / 60 / 185 | ACCEPTED. Same run, larger cuts at 68 / 233 and 76 / 287 |

`QualificationReplay.cs:39–45` and `RcImpactCredit.cs:390–405,451–459` also explain why the 12 executed + 380 carried in `d9cff55d` cannot seed January. Restart binds the source candidate to the same line even with `-AcceptCrossCandidateSeed`.

**Whole suites.** `complete=false` overrides the 32 names in `wholeSuites`. `RcImpactSelection.FromDocument/SelectChunks` runs **all 99** in `tests/test-execution-policy.json` under `profiles.rc.requiredSuites` (everything except codex and herdr, with OS exclusions). Discovery and `dispatch-schedule.json` settle the group count.

### If the pin changes

| Pin or change | Effect and action |
|---|---|
| Starting `eafc975b1e` | 29 explicit suites, 48 unmapped paths already force Whole. Keep the subsequent land repairs. |
| First joint landing M | CARD-2923's SessionRunner.Tests.csproj alone forces Whole, as do 51 unmapped paths including PhoneHomeTraffic.cs. Largest class source is AppDbContext.cs (2896/2919), 987 owed. Diagnostic omission drops 485 distinct classes, zero groups. |
| Second batch `7f08785a` | Adding all proposed paths to M with `--file-list` gives 36 explicit suites, 56 reasons. Screen reads touch SessionRunnerContracts.cs (584 owed). Omitting Git cache, project list or home changes still leaves Whole. |
| Actual evening tip | Recompute ancestry, both plans, uncapped JSON and replay at the new SHA. Reprice if complete or policy changes. Rebind every pin proof. Never launch from a path simulation. |

**Since 31c.** Same commands, new inputs. Policy `fb772ac1→d090d78c`, live digest `21a3da38→f35b48b1`, nine new SpecialistToolPolicyTests exclusions in live-lanes.json. Land graph still 212 records, `2DBDD8A8→27C5EFF8` at `d30b69ccad`. CARD-2902/2901 (`4fd8ebc23b`) already applied to 31c. Shared helpers, deletions and uncertain owners can force whole suites. Carry needs unique proven cases. Fresh and carried results bind diagnostic UIDs to TRX writer IDs.

**Existing tests affected.** Keep [CARD-1782](../../../tests/impacted-classes.json) migrations, DTO/route snapshots, timing labels and C1149/C1150 statement budgets. No remote script kind matched. No new Windows-only class. Keep native E2E, lease, checkpoint and TUI rows.

<div style="break-after: page"></div>

## Cut and admission orders

Confirm the UTC feature window, prior line active and fixed on both hosts, native lock free and scoped capacity. Check runner defaults and session runners. Stop on quarantine or degradation. Model orders via `scripts/antiphon delegate status <id>`. Use `scripts/antiphon delegate create --role <role> --kind <kind> --level <level> --worktree --platform <OS> --start-ref <full-pin> --no-commit --goal-file <order>` plus the cold flag on order 1 only.

| Order | Model and lane | Work |
|---|---|---|
| 1 · `68c6e677` | Merge, Codex Frontier, Linux, `--cold-workspace` | First Linux lease. Before bootstrap record task ID and zero from `git status --porcelain --ignored \| grep -cE '(^!! \|/)(bin\|obj\|node_modules\|dist)/$'`. |
| 2 · `7d82fd30` | Custom, Codex Frontier, Windows | Clean owned nightly clone with correct origin at pin. Prepare gates, Windows cut and launch. |
| 3 · `410ca11f` | Merge, Grok High, Linux | Independent admission slot after cold witness and early check. Run alongside preparation. |

PowerShell 7 from each pin root. Set `$B` above and `$M` to the chosen full SHA. Verify HEAD and clean source. Set `$a` to `./scripts/antiphon` or on Windows `.\scripts\antiphon.cmd` then `.\scripts\antiphon.exe` after bootstrap. Check every exit. On checkpoint 75 repeat `& $a checkpoints wait --run $runId`, on 4 stop. Never pipe a run or wait.

**Windows prerequisites.** Journal existing lines first. A new ref must pass cut gates before creation, so stage at its predicted ID (`ReleaseCandidate.cs:231–261`). Require the seven merge cases before selection, then [CARD-2872](../../release-gates.md#before-the-cuts-card-2872) before either cut. All 22 invariant rows and four image proofs must pass. A separate builder can overlap images with the sweep.

```powershell
$C=$PWD.Path
$R='C:\Antiphon\releases'
$line='rc/2027-01-01'
$id='rc-2027-01-01-'+$M.Substring(0,12)
$P="$R\candidates\$id"
git config --local core.longpaths true
& $a qualification-preflight --checkout-root $C
& $a qualification-invariant-preflight --merge --expected-source-sha $M
& $a qualification-invariant-preflight --expected-source-sha $M
& $a release-image-proof --sha $M --context (docker context show) --output $P
```

**Both cut lanes in parallel.** Linux sets `TUNIT_MAX_PARALLEL_TESTS=8` and `TUNIT_DISABLE_JSON_REPORT=true` before drivers (31b lost receipts to a 42 MB attachment). Use `$os` linux or windows and fresh ignored prefix `$f`. Keep compiled discovery with expanded UIDs. Linux also runs `& $a build-slot --label graph -- $a land-graph-audit --check` and `& $a evidence-diff --base $B`. Require A5 (`ReleaseGatePlatformTests`, three cases). No graph update at cut.

```powershell
& $a impacted-classes --merge-subset --range "$B..$M" --json > "$f.json"
& $a merge-subset-plan --range "$B..$M" --platform $os > "$f.md"
& $a build-slot --label import -- $a checkpoints import --plan "$f.md" --out "$f.yaml"
& $a checkpoints run "$f.yaml" --strict-source --analyzers --expected-source-sha $M --rows $ids
& $a checkpoints validate --evidence $report --expected-source-sha $M --verify-pack
```

Before import sort rows longest first per group. Run the last pair for Antiphon.Tests then the rest, `$ids` their comma lists (8+58 Linux, 6+65 Windows). Validate invariants with `--rows $row --required-invariant-cases $inventory`, add `--require-windows-host` for native rows. Map all 63+5 filters. Preserve valid projects. Allow one recovery of uncovered IDs per failed group.

On the matching Linux build cover the new FIFO and socket cases separately with `scripts/antiphon build-slot --label sweep -- dotnet run --project tests/Antiphon.SessionRunner.Tests --no-build -- --treenode-filter "/*/*/(C1677TempSweepNativeTests*)|(C2915TempSweepBudgetTests*)/*"`.

**Linux admission.** Follow [the pack recipe](../../rc-cut-plan/linux-admission/README.md). For `$n` antiphon-tests then sessionrunner-tests run `& $a checkpoints run --plan docs/rc-cut-plan/linux-admission/plan-$n.md --strict-source --expected-source-sha $M`, validate as above. Match TRX against `node docs/rc-cut-plan/linux-admission/discovery.js . $M $project` (4+87, zero skips). Stage holder.json, both discovery.json files and one original strict pack per project unchanged in `$P\linux`. The four Linux cut companion rows earn no admission credit.

<div style="break-after: page"></div>

## Windows start and final credit

**After green cuts** the authorized owner verifies absence with `git ls-remote origin refs/heads/rc/2027-01-01`, creates via `git push origin "${M}:refs/heads/rc/2027-01-01"` and confirms the remote SHA. Stop on mismatch. Require matching journal ID and SHA. Use private space-free paths, PowerShell 7 first, Windows TEMP/TMP, private instructions, fresh client/dist, `ANTIPHON_E2E_PAGE_BUILD=never`, clean build mode and no `ANTIPHON_EVIDENCE_MAX_FILE_MIB` in any child.

```powershell
& $a release-candidate --ref $line --release-root $R
& $a build-slot --label admission -- $a checkpoints --version
$u=[guid]::NewGuid().ToString('N')
$t="$R\task-$u"
$s="$R\state-$u"
$l="$P\logs"
New-Item -ItemType Directory -Path $t,$s
& $a impacted-classes --range "$B..$M" --release-uncapped --json > "$t\impact.json"
& $a qualification-replay-impact --selection "$t\impact.json" --baseline-sha $B --expected-source-sha $M
if ($LASTEXITCODE) { throw "Impact replay refused" }
# Rehearse RcImpactCredit.Admit in isolation as in task-cut31a. Keep simulated results separate.
$v=@('-NoSync','-CheckoutRoot',$C,'-Ref',$line,'-ExpectedSha',$M,'-CandidateId',$id,
 '-Profile','rc','-Trigger','rc','-RunId',$u,'-ReleaseRoot',$R,'-StateRoot',$s,'-LogRoot',$l,
 '-SelectionMode','Impact','-BaselineSha',$B,'-ImpactSelectionPath',"$t\impact.json")
@{checkoutRoot=$C;expectedSha=$M;nightlyArguments=$v} | ConvertTo-Json > "$t\launch-record.json"
$x="cmd.exe /d /c $C\scripts\antiphon.cmd qualification-start-supervisor --task-root $t " +
 "--launch-record $t\launch-record.json --log-root $l --state-root $s --run-id $u"
Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{CommandLine=$x;CurrentDirectory=$C}
& $a qualification-observe --task-root $t --state-root $s
& $a qualification-eta --timing-root "$l\timing-$u"
```

Check Create returned 0, supervisor, owner and nightly-tests outside the caller job, first host inside its job. Follow [the watchers](../../../.claude/skills/antiphon-rc-qualification/SKILL.md). Require matching completed run, complete coverage, tests and report true, zero exits, unchanged live SHA, `gateCredit=true`, `rc-release` and `$P\complete-green.json`. Keep attempts, Linux packs and logs through promotion.

**Human preview**, including late packs, uses `& $a publish-release --candidate-id $id --impact-run $u --release-root $R --checkout-root $C --what-if`. Never patch green. For same-line repairs repeat pin gates and [step 3](../../release-gates.md#impact-qualification-and-human-publication-card-2607) with previous carry if inherited. Replay the plan and use printed LAUNCH arguments as in `d9cff55d`.

## Performance budget

Windows `7d82fd30` at 31b ran 17:09:30–02:59:06 UTC (launch report and `d9cff55d` brief), **589.6 min, 90.2 s/group** including overhead. Delivery / Protocol / Publication / Cleanup occupied 353 / 858 / 665 / 997 s (47m53s total, TRX at `8e375d26b5`). Linux 31c cut groups took 152 + 1,472 s, packs 175 + 83 s. Allow 40–75 min gates (31b warm preparation ~36 min) plus 200–243 serial Windows row-minutes depending on overlap.

No new tests or timeouts. Share builds and fixtures per project, isolate schemas. Keep summary.json, schedules, TRX and `timing-$u` per-case spans for queue, build, discovery, readiness, migrations/clone, host, IO, child processes, body and teardown. One run gives no reliable p95. Use ~2× measured p95 for future limits. Commission CARD-1514 Debug for work over 30 min.

## Known issues

Watch 31b’s ClaudeEffortPromptTests timer rounding and HostedServiceStartTimingTests worker readiness, repaired by `12663002f7` and `08cb23b099`. Keep 31b's 60 GB disk and 7 GB RAM targets, one native owner, no wait for quiet.

CARD-0612 added diff-tree, which fake Git refused. Ordinary selection on `7c85c00269..1ee8134c53` named AgentTaskLandApprovalRecoveryTests but narrow lands missed the reported 243 reds. Keep `c61c631487` and the separate CARD-2919 watermark fix `491f680843`. Confirm all four land projects at the final pin. Route reds immediately. Only the operator may stop a live run.
