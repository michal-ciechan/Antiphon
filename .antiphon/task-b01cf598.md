# CARD-2764 retirement audit • Code b01cf598 • Final verification

**Code complete, ready for Review.** V-1 through V-3 and R-1 through R-2 passed. The original selection passed 761/761 across successful rows. The census follow-up passed 25/25, all within the earlier selection. The original merge check found two inherited integration conflicts. No deployment, landing, live retirement or volume changes. Restart none.

## Ownership and scope

- Original Code task and landing owner `b01cf598-32ee-482f-b707-cee4abaa98c6`, branch `feat/card-task-b01cf598`, runner worktree `/work/worktrees/ws-25-d10`.
- Base `919bdc45a0ffb2222b10d544b18ba3452988d62f` includes the supplied CARD-2759 and CARD-2763 work.
- Plan `docs/superpowers/plans/2026-12-26-card-2764-tmp-audit-plan.md`. This evidence supplement is `.antiphon/task-b01cf598.md`. Local raw receipts are under `.antiphon/checkpoints/<run>/`, with TRX in `rows/<CP>/run.trx` and per-case timing JSONL below `rows/<CP>/phase/`. Generated files remain ignored.
- Original implementation `fed07dbaf8cd73454cfe811e4f08339746919851`. Original recovery tested `01c9914df5342feb2312b08ed417417e9e5d133b`. The census follow-up tested `7b25726145eaff39d48e0e7451173016d508188e`. The later report-only change carries no new test claim.
- V2 implementation in `scripts/c1008-content-audit.sh`, `scripts/c590-remote.sh` and `scripts/c1008-retirement.sh`. Contract in `docs/docker-stack.md`. Integration support in `scripts/fixtures/c1008-fake-docker.sh` and `scripts/fixtures/c1609-wrapper-v2-cases.mjs`. Tests and roster in `tests/Antiphon.Tests/Scripts/{VolumeRetirementContentTests,VolumeRetirementPublicationFixture,WindowsUnitSkipRoster}.cs`. No project, solution, analyzer, migration or service change.

## V-3 manual acceptance

The caller supplied the read-only server2 census from 22:22Z on 26 December. The volume named in the original brief did not exist. The actual volume was antiphon-runner-temp_runner-tmp. The census completed without errors and found four regular files matching claude-1654/bash-edit-diff/#/HEAD. There was no .git file or directory. No extra test-repository exception was needed for these results.

The listing groups names and selects HEAD and .git only. It does not show siblings such as objects or refs. The assembled preview reproduced the caller's lone-file scenario at four valid cache paths. On the actual mount the existing snapshot directory listing must prove that HEAD is the only entry. Any sibling still requires the complete synthetic snapshot checks. A symlink or an unclassified store refuses. Only the caller ran the census. No actual volume contents or production preview were accessed here.

## Decisions and limits

- A single physical NUL-delimited discovery pass per v2 tmp inventory or audit collects Git candidates, helper evidence, hooks and links. It keeps the device boundary, scratch tmpfs and audit deadline. A walk error refuses. Proof still reads individual repositories. A missing work volume gets a read-only empty tmpfs while tmp is audited.
- A gitfile needs a verified matching admin and checkout. A missing or ambiguous binding refuses, including a dangling pointer in an otherwise empty directory. A recognized standalone checkout or bare store enters the common local and publication proof. Display paths use `/tmp/`. Relative proof keys use `./tmp/` to avoid collisions with work. Unrepresentable origin keys refuse.
- The only added test path is `/tmp/c1545-projects-<32 lowercase hex>/repository with spaces`. See `tests/Antiphon.Tests.Scripts/Scripts/RcProjectSelectionTests.cs` (Repo, line 930) and `tests/Antiphon.Tests/Scripts/Nightly/NightlyFixture.cs` (system temp plus GUID in N format). It must pass the CARD-2759 standalone clean layout and complete raw Fixture author and committer history checks. Configured remotes take the normal proof path. No generic test-output component or checkout prefix under tmp is sufficient. Other code such as `IncrementalSelectionSoundnessTests.cs` (c1836-replay, line 976) uses other roots. Those have no new waiver. The exact Claude snapshot exception remains separate.
- During the same apply, only confirmed tmp removal retires its local origin bindings. The final gate checks live work bindings and renews the complete proof. Unsupported outside writes to the owned paths can invalidate an observation. No extra per-write scans were added. A separate resume following interruption between tmp and work removal may still refuse with `RecycleResumeMismatch` if the original receipt inventory included now-absent tmp records. The exact receipt comparison stays in force. The dual-repository wrapper covers uninterrupted removal. No crash test with this specific topology was run.
- No Windows branch of the tmp proof. The Linux Bash, mount and symlink witnesses ran natively. `WindowsUnitSkipRoster.NativeSourceOnly` adds `Tmp_orphan_with_uncommitted_content_refuses_retirement` (1), `Tmp_repository_needs_its_own_publication_proof` (4), `Tmp_fixture_waiver_requires_location_and_local_proof` (5), all under VolumeRetirementContentTests with VolumeRetirementNativeLinuxReason. No new Windows run or roster exception for other cases.

## Verification decisions

- **V-1 passed.** The assembled preview refused the modified orphan with its admin moved away, named the checkout and removed nothing. Dirty standalone scratch prevented Ready beside valid tool snapshots. Removing only that scratch from the fixture preserved the original snapshot controls.
- **V-2 passed.** Preview refused an unpublished tip, proved the published object for normal, bare and absent-work cases and required the specific origin request. The real wrapper required both work and tmp proofs and all expected removals in the simulated host.
- **V-3 passed.** All five fixture cases passed. Only the exact clean location and local history qualified. Dirt, foreign identity, wrong ancestor and symlink refused. The census comparison, four-cache preview, negative controls and discovery benchmark passed.
- **R-1 passed in split rows.** Content, wrapper, publication, host proof, apply, close, receipt, policy and parallel invariant coverage ran. The original CP-6 timed out. Recovery covered all 28 receipt methods exactly once plus all 30 apply and close cases. The caller acknowledged the two long batches.
- **R-2 passed for the requested scope.** `scripts/antiphon impacted-classes --range 919bdc45a0ffb2222b10d544b18ba3452988d62f..HEAD --json` gave five matching kinds. Native Linux roster closure (C1210), test-lane-category and policy, layering, mechanical contract and TaskPlatformGuidanceTests ran in CP-3. Remote-scripts ran all five exact method operands in CP-8. Spawn-limit-rosters ran the three ProcessSpawnLimitTests classes in CP-7/10/11 plus CheckpointLaneCensusTests in CP-12. Test-fixture-cleanup ran in CP-9. No owed or cap-skipped entries or Windows filters. Scope follows the brief's named classes, closed rows and glob matches. The 55 derived suggestions are a different set. No full assembly, Unit lane or rc run.
- No PC IDs or variants in the plan. No mutant run, red/restore/green cycle, bound pack or candidate. All SourceLanding Mutation work stays with the caller. No positive control claimed from ordinary red or green. No review commissioned here. The next stage is Review.

## Checkpoints and failures

Each command used `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-26-card-2764-tmp-audit-plan.md --expected-source-sha <committed HEAD>` with the selection below. Inspected fresh TRX definitions and results by test ID against each intended class, method operand, and parameter row. No empty operand. The unstarted rows and missing TRX receive no credit. All credited rows have clean source and verified build provenance. The first Final run's aggregate build provenance is unknown because CP-11/12 were skipped. Keep that original verdict.

| Run | Selection | Result |
|---|---|---|
| 20261226-201532-c17d | red, CP-1 | 11 failed of 11. Eight assertion failures. Three publication cases hit a missing previous host proof in the fixture. |
| 20261226-202233-0de9 | proof-red, CP-1b | All four publication cases failed assertions after the fixture refused a missing previous proof safely. |
| 20261226-203707-7f6f | green, CP-2 through CP-12 at b36778d | CP-2 94/94, CP-3 347/347, CP-4 12/12, CP-5 61/62, CP-6 deadline, CP-7 154/154, CP-8 5/5, CP-9 22/23, CP-10 2/2. CP-11/12 unstarted. |
| 20261226-213541-d03c | CP-5,CP-6a,CP-6b,CP-6c,CP-9,CP-11,CP-12 | 62/62, 30/30, 13/13, 15/15, 23/23, 1/1, 3/3. |
| 20261226-222228-28dd | CP-13 | 1/1 failed before the fix. The assembled preview returned exit 2 and reason=evidence-name when exit 0 was required. |
| 20261226-222925-89db | CP-14,CP-9 | 2/2 content cases and 23/23 documentation and cleanup cases passed. |

The pre-fix implementation admitted dirty or unproved tmp content, omitted the private origin proof, and treated the bare store as evidence by name. The initial harness exceptions are excluded from defect evidence. The wrapper extension was committed before the fix and exercised in CP-4. The pre-fix red selection used the content witnesses.

CP-5 failed `Selector_fixture_own_gitdir_file_stays_in_full_audit` at the control stage, 64,530 ms against 11,000 ms. It passed unchanged in recovery. Cause unassigned. CP-9 failed `DockerStackDocumentationTests.Main_volume_recycling_is_scripted_only` on missing contract wording. The documentation restored the statement. CP-6 ran for 36 minutes and left 56 journal completions without a TRX. Owner reads failed with 502s/timeouts before CP-11 and CP-12, resulting in exit 10. No ownership bypass. Recovery preflight rejected a mismatched After group and later a missing trailing wildcard on union operands. Both manifest fixes preceded any recovery testing. No widened timeout or weakened assertion. No repeated proof after green.

The census reply reopened Code. CP-13 used the existing native Linux snapshot method. CP-14 ran that method and Evidence_names_and_filesystem_shapes_fail_closed. The preview admitted four lone cache HEAD files alongside the original snapshots. It refused the wrong tool path and the incomplete store with objects and refs. CP-9 covered the updated Docker contract. These 25 cases overlap the original successful selection. No changes to timeouts, assertions, roster or class counts were needed for this follow-up.

## Costs and R11

**Census follow-up.** The four files were written directly. Two extra refusal previews shared the same host and seed. The modified snapshot method took 137.699s with 37 measured direct Bash starts, up four from the earlier matrix. Setup and teardown took 10ms and 269ms. The adjacent evidence method took 20.013s with three direct Bash and four Node starts. Full descendant counts remain unknown. The product fix uses the already-populated snapshot entry map and adds no child process or filesystem pass. There are no new waits, global locks or Windows branches. The index tool ran on the changed test source at 7b25726 under build-slot label card2764-census-index, slot=granted waited=98s, held 47s. The index remained unchanged with zero compiler warnings or errors.

- **1, 10.** CP-2 timing records show three direct Bash starts for the orphan (2.749 s). Its seed invokes ten Git commands and the second Bash invokes git worktree add. The five local fixture cases use two direct Bash starts each (74–319 ms per case). Their seed invokes rm and six Git commands. Each publication vector uses two direct Bash starts and two direct Git starts, plus one Git start for the bare clone or private commit if applicable, with ten other Git commands inside the seed. Published 13.622 s, absent work 19.139 s, unpublished 5.389 s, bare 30.264 s. The existing snapshot matrix recorded 33 direct Bash starts in 89.435 s. The real wrapper recorded four Node and one Bash start in 183.205 s. Child timings include launcher children, Git internals, coordinator, helpers and cleanup. Full descendant counts are unknown because the phase recorder sees direct launches only. These are native Linux cases. Windows has no equivalent execution cost in this roster. Extrapolating only from direct starts would undercount Git launchers. ProcessSpawnLimit is one per assembly, appropriate for the real child trees. PTY ran separately.
- **2–4.** No app host, database or actual Docker daemon setup per case. Fixture-owned files and fresh Git state isolate the local mutation, index, admin and origin proofs. Setup/teardown phases for the new vectors were 3–9 ms and 5–48 ms respectively, excluding seed commands in the test body. One published seed per vector and one extra bare clone only where needed, consistent with the plan. The other cases use direct moves, writes and a symlink. The wrapper copies its existing clone in process. Five minimal fixture vectors avoid replaying the whole host for local decisions.
- **5–6.** No new sleeps, retries, waits, fake clocks or command-text assertions. Assertions require the decision, object, request, absence of removals or final wrapper results. Actual CLI behavior is the integration boundary.
- **7–9.** The physical walk emits candidate lists for the diagnostic and proof phases. A lookup matches registered tmp pointers. No ordinary-file subprocess or per-checkout rediscovery of the whole volume. Existing local layout, status, history, publication and live effect checks retain their separate purposes. No new global lock. The initial long group was split by cost without changing assertions or deadlines.
- **11–12.** Native project outputs, shared builds within each group and one build at a time. Recovery reused its main build across CP-5 and CP-6a/b/c. No cross-source build claim. CP-3 matched 59 invariant classes, including the named guards. CP-5 matched 29 host and 33 publication cases. CP-6a matched 15 apply and 15 close cases. CP-6b's Journal prefix intentionally includes three methods. CP-6b plus CP-6c matched all 28 source methods without overlap. CP-7 matched 45/5/2/12/90 cases in filter order. CP-8 matched one per operand. CP-9 matched 1 cleanup and 22 documentation cases. All other rows had a single intended class.

**R1 timing evidence acknowledged by the caller.** Debian 12, 24 cores. Initial Final run 20261226-203707-7f6f at b36778d, 56m54s, observed load 23.93/26.66/26.32. CP-6 reached 36m. Recovery 20261226-213541-d03c at 01c9914, 39m38s, load sample 34.45/23.37/24.22. CP-6b spent 1,210s in tests, including Journal_intents_and_partial_resume_are_exact 289.679s, Manual_attestation_is_exact_and_cannot_waive_findings 244.191s and Manual_attestation_public_entry_preserves_all_guards 176.306s. CP-6c spent 697s in tests. No sub-delegation by Code. The caller took the timings for follow-up.

**Other commands.** The explicitly requested index tool ran under `scripts/antiphon build-slot --label card2764-index -- scripts/antiphon regenerate-derived-impact-index` on fed07db, slot=granted waited=18s, held 34s. Zero compile warnings or errors, index unchanged. The manual requested discovery benchmark ran under `scripts/antiphon build-slot --label card2764-100k -- perl .antiphon/c2764/measure.pl` on the same SHA. Initial preparation stopped for a missing unused Time::HiRes dependency before measuring, slot=granted waited=9s. With that import removed, slot=granted waited=0s. The gate warned that non-dotnet wrappers do not receive the dotnet CPU cap directly. No other build or test driver. The benchmark used 100 directories of 1,000 empty files, plus one .git pointer at 100/.git. It sourced the actual c1609_scan_volume function and checked that the sole find invocation returned the expected candidate. Setup about 3s. One warm walk **0.153674s**, excluding setup, cleanup and Git proof. No extrapolated fleet time.

Shell syntax and diff whitespace checks passed. `scripts/antiphon evidence-diff --base 919bdc45a0ffb2222b10d544b18ba3452988d62f` passed through 01c9914 with 8 commits, 0 violations. After fetching master at 83ef68735b5bb658e7fc2efc764f63ff75db2991, `git merge-tree --write-tree origin/master HEAD` and the same check against the untouched task base both exited 1 for `scripts/lib/Antiphon.LiveLane/LiveLaneInputDigest.cs` and `tests/test-execution-policy.json`. This task changes neither file. Preserve the merge gate for the Merge owner.

## Pushed slices before this supplement

- c5d566a09058d1112395b8cfd2fda303f8080403 test: expose unproved tmp checkouts in assembled retirement previews (CARD-2764)
- 6e0bf89ae7345cc3b9c86424f0822fdaf5f5a859 test: refuse a control request before the first host proof instead of dereferencing null
- a2b3bcedaecf6b2eaeda485e5e81202488ba47e3 test: require the final retirement gate after a published tmp clone is removed
- fed07dbaf8cd73454cfe811e4f08339746919851 Audit physical tmp checkouts and require their own live retirement proofs (CARD-2764)
- b36778d01dd51293e45ce2f5714c3f1773df5bdf Record Final retirement, invariant and matched impact rows for CARD-2764
- 2dc1e667fdb9c13fef220e62177254224d32fddf Restore the registered tmp contract and split the timed-out receipt row by measured cost
- c3bf0f565b062c6fd3e8451ca32735356cd0f9e5 Keep the replacement receipt rows on one checkpoint build group
- 01c9914df5342feb2312b08ed417417e9e5d133b Use validated TUnit union operands and share the recovery build with CP-5
- 7d1fb90e294eaf860bdef843111782a10e1497b7 Initial verification supplement pending the census
- 8d722c5cc3f26c7d952326a1f408b86e52ebdbbe Reproduce the lone HEAD refusal with four cache remnants
- 7b25726145eaff39d48e0e7451173016d508188e Allow a lone regular HEAD only in the exact temp edit cache directory

## Original checkpoint lines and phase timings

```text
run: 20261226-201532-c17d   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-201532-c17d/manifest.resolved.yaml
commit: c5d566a09058d1112395b8cfd2fda303f8080403  branch: feat/card-task-b01cf598  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: c5d566a09058d1112395b8cfd2fda303f8080403 state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-1 commit=c5d566a09058d1112395b8cfd2fda303f8080403 build=ok filter=/*/*/VolumeRetirementContentTests/(Tmp_*)|(Claude_bash_edit_diff_snapshots_are_disposable_tool_scratch*) executed=11 passed=0 failed=11 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-201532-c17d/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=c5d566a09058d1112395b8cfd2fda303f8080403 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1 waited=0s executed=105.100s wall=105.110s
PHASES CP-1 slotWait=21s build=233.5741381s startup=6.7516262s testsWall=93.2634446s teardown=1.035901s hostWall=101.0509718s
BUDGET wall=363.680s execution=342.649s admissionOnly=21.030s
unlisted: none (the tool ran no other build or test command)
wall: 6m03s  sequential-equivalent: 1m45s  builds: 1  max-concurrent-builds: 1  rows: 0 green 1 red 0 skipped
evidence: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-201532-c17d/report.md
verdict: RED exit=1
```

```text
run: 20261226-202233-0de9   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-202233-0de9/manifest.resolved.yaml
commit: 6e0bf89ae7345cc3b9c86424f0822fdaf5f5a859  branch: feat/card-task-b01cf598  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 6e0bf89ae7345cc3b9c86424f0822fdaf5f5a859 state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-1b commit=6e0bf89ae7345cc3b9c86424f0822fdaf5f5a859 build=ok filter=/*/*/VolumeRetirementContentTests/Tmp_repository_needs_its_own_publication_proof* executed=4 passed=0 failed=4 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-202233-0de9/rows/CP-1b/run.trx slot=granted waited=0s dirty=0 source=6e0bf89ae7345cc3b9c86424f0822fdaf5f5a859 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-1b waited=0s executed=104.213s wall=104.221s
PHASES CP-1b slotWait=107s build=136.3491453s startup=14.0521787s testsWall=84.1634117s teardown=1.2518643s hostWall=99.4674535s
BUDGET wall=352.719s execution=245.612s admissionOnly=107.107s
unlisted: none (the tool ran no other build or test command)
wall: 5m52s  sequential-equivalent: 1m44s  builds: 2  max-concurrent-builds: 1  rows: 0 green 1 red 0 skipped
evidence: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-202233-0de9/report.md
verdict: RED exit=1
```

```text
run: 20261226-203707-7f6f   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-203707-7f6f/manifest.resolved.yaml
commit: b36778d01dd51293e45ce2f5714c3f1773df5bdf  branch: feat/card-task-b01cf598  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: b36778d01dd51293e45ce2f5714c3f1773df5bdf state=clean buildSource=unknown sourceMode=head
CHECKPOINT CP-3 commit=b36778d01dd51293e45ce2f5714c3f1773df5bdf build=reused filter=/*/*.Invariants/*/* executed=347 passed=347 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-203707-7f6f/rows/CP-3/run.trx slot=granted waited=29s dirty=0 source=b36778d01dd51293e45ce2f5714c3f1773df5bdf sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-3 waited=29s executed=48.547s wall=77.611s
PHASES CP-3 slotWait=65s build=26.6938142s startup=7.592276s testsWall=36.2590861s teardown=1.2773321s hostWall=45.128694s
CHECKPOINT CP-4 commit=b36778d01dd51293e45ce2f5714c3f1773df5bdf build=reused filter=/*/*/VolumeRetirementWrapperTests/* executed=12 passed=12 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-203707-7f6f/rows/CP-4/run.trx slot=granted waited=47s dirty=0 source=b36778d01dd51293e45ce2f5714c3f1773df5bdf sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-4 waited=47s executed=204.639s wall=251.669s
PHASES CP-4 slotWait=47s build=0s startup=8.8748946s testsWall=189.5379332s teardown=1.4009385s hostWall=199.8137662s
CHECKPOINT CP-2 commit=b36778d01dd51293e45ce2f5714c3f1773df5bdf build=ok filter=/*/*/VolumeRetirementContentTests/* executed=94 passed=94 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-203707-7f6f/rows/CP-2/run.trx slot=granted waited=0s dirty=0 source=b36778d01dd51293e45ce2f5714c3f1773df5bdf sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-2 waited=0s executed=1183.736s wall=1183.754s
PHASES CP-2 slotWait=0s build=0s startup=11.5699808s testsWall=1166.0681487s teardown=0.9277258s hostWall=1178.5658549s
CHECKPOINT CP-5 commit=b36778d01dd51293e45ce2f5714c3f1773df5bdf build=reused filter=/*/*/(VolumeRetirementHostProofTests*)|(VolumeRetirementPublicationTests*)/* executed=62 passed=61 failed=1 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-203707-7f6f/rows/CP-5/run.trx slot=granted waited=0s dirty=0 source=b36778d01dd51293e45ce2f5714c3f1773df5bdf sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-5 waited=0s executed=871.304s wall=871.309s
PHASES CP-5 slotWait=0s build=0s startup=14.248677s testsWall=850.328594s teardown=1.2887329s hostWall=865.8660038s
CHECKPOINT CP-7 commit=b36778d01dd51293e45ce2f5714c3f1773df5bdf build=reused filter=/*/*/(TestClassificationPolicyTests*)|(SlowTestRegistryMergeTests*)|(SlowTestTripwireTests*)|(TestFixtureCleanupAnalyzerTests*)|(ProcessSpawnLimitTests*)/* executed=154 passed=154 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-203707-7f6f/rows/CP-7/run.trx slot=granted waited=0s dirty=0 source=b36778d01dd51293e45ce2f5714c3f1773df5bdf sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-7 waited=0s executed=140.735s wall=140.745s
PHASES CP-7 slotWait=0s build=0s startup=8.2906782s testsWall=126.240873s teardown=0.9742633s hostWall=135.5058144s
CHECKPOINT CP-8 commit=b36778d01dd51293e45ce2f5714c3f1773df5bdf build=reused filter=/*/*/RemoteScriptContractTests/(C0995_Deploy_temp_checks_host_absence_before_checkout*)|(C1105_Deploy_parent_orders_checkout_and_boot_files_before_recycle*)|(C849_Deploy_ordering_contract_is_pinned*)|(C849_Deploy_temp_names_saved_import_when_seed_is_missing*)|(C849_Deploy_temp_observes_inaccessible_docker_mountpoints_with_sudo*) executed=5 passed=5 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-203707-7f6f/rows/CP-8/run.trx slot=granted waited=0s dirty=0 source=b36778d01dd51293e45ce2f5714c3f1773df5bdf sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-8 waited=0s executed=17.717s wall=18.151s
PHASES CP-8 slotWait=0s build=0s startup=7.8269223s testsWall=4.5689565s teardown=1.6489757s hostWall=14.0448544s
CHECKPOINT CP-9 commit=b36778d01dd51293e45ce2f5714c3f1773df5bdf build=ok filter=/*/*/(TestFixtureCleanupGuardTests*)|(DockerStackDocumentationTests*)/* executed=23 passed=22 failed=1 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-203707-7f6f/rows/CP-9/run.trx slot=granted waited=185s dirty=0 source=b36778d01dd51293e45ce2f5714c3f1773df5bdf sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-9 waited=185s executed=13.417s wall=198.713s
PHASES CP-9 slotWait=202s build=10.0823872s startup=6.0897947s testsWall=0.8701401s teardown=1.1786283s hostWall=8.138563s
CHECKPOINT CP-10 commit=b36778d01dd51293e45ce2f5714c3f1773df5bdf build=ok filter=/*/*/ProcessSpawnLimitTests/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-203707-7f6f/rows/CP-10/run.trx slot=granted waited=112s dirty=0 source=b36778d01dd51293e45ce2f5714c3f1773df5bdf sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-10 waited=112s executed=13.692s wall=125.785s
PHASES CP-10 slotWait=164s build=28.427579s startup=4.329614s testsWall=0.3290918s teardown=1.0057346s hostWall=5.6644403s
CHECKPOINT CP-6 commit=b36778d01dd51293e45ce2f5714c3f1773df5bdf build=reused filter=/*/*/(VolumeRetirementReceiptTests*)|(VolumeRetirementApplyGateTests*)|(VolumeRetirementCloseExemptionTests*)/* executed=n/a passed=n/a failed=n/a skipped=n/a trx=n/a timeout=36m slot=granted waited=0s dirty=0 source=b36778d01dd51293e45ce2f5714c3f1773df5bdf sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-6 waited=0s executed=2163.194s wall=2163.197s reason=row-deadline-exceeded
CHECKPOINT CP-11 commit=b36778d01dd51293e45ce2f5714c3f1773df5bdf build=n/a filter=/*/*/ProcessSpawnLimitTests/* executed=n/a passed=n/a failed=n/a skipped=n/a trx=n/a slot=skipped waited=0s dirty=0 source=b36778d01dd51293e45ce2f5714c3f1773df5bdf sourceState=clean buildSource=unknown sourceMode=head
CHECKPOINT CP-12 commit=b36778d01dd51293e45ce2f5714c3f1773df5bdf build=n/a filter=/*/*/CheckpointLaneCensusTests/* executed=n/a passed=n/a failed=n/a skipped=n/a trx=n/a slot=skipped waited=0s dirty=0 source=b36778d01dd51293e45ce2f5714c3f1773df5bdf sourceState=clean buildSource=unknown sourceMode=head
BUDGET wall=3414.682s execution=3378.637s admissionOnly=36.045s
unlisted: none (the tool ran no other build or test command)
wall: 56m54s  sequential-equivalent: 83m50s  builds: 7  max-concurrent-builds: 1  rows: 6 green 5 red 0 skipped
evidence: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-203707-7f6f/report.md
verdict: RED exit=10 reason=owner-unverified
```

```text
run: 20261226-213541-d03c   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-213541-d03c/manifest.resolved.yaml
commit: 01c9914df5342feb2312b08ed417417e9e5d133b  branch: feat/card-task-b01cf598  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 01c9914df5342feb2312b08ed417417e9e5d133b state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-6a commit=01c9914df5342feb2312b08ed417417e9e5d133b build=reused filter=/*/*/(VolumeRetirementApplyGateTests*)|(VolumeRetirementCloseExemptionTests*)/* executed=30 passed=30 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-213541-d03c/rows/CP-6a/run.trx slot=granted waited=0s dirty=0 source=01c9914df5342feb2312b08ed417417e9e5d133b sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-6a waited=0s executed=435.999s wall=436.033s
PHASES CP-6a slotWait=0s build=30.3921954s startup=10.2800239s testsWall=413.9686545s teardown=1.4220425s hostWall=425.6707211s
CHECKPOINT CP-9 commit=01c9914df5342feb2312b08ed417417e9e5d133b build=ok filter=/*/*/(TestFixtureCleanupGuardTests*)|(DockerStackDocumentationTests*)/* executed=23 passed=23 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-213541-d03c/rows/CP-9/run.trx slot=granted waited=125s dirty=0 source=01c9914df5342feb2312b08ed417417e9e5d133b sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-9 waited=125s executed=13.970s wall=139.108s
PHASES CP-9 slotWait=125s build=11.9012585s startup=5.9710908s testsWall=0.5778784s teardown=1.6935768s hostWall=8.2425458s
CHECKPOINT CP-5 commit=01c9914df5342feb2312b08ed417417e9e5d133b build=ok filter=/*/*/(VolumeRetirementHostProofTests*)|(VolumeRetirementPublicationTests*)/* executed=62 passed=62 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-213541-d03c/rows/CP-5/run.trx slot=granted waited=0s dirty=0 source=01c9914df5342feb2312b08ed417417e9e5d133b sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-5 waited=0s executed=1033.904s wall=1033.920s
PHASES CP-5 slotWait=0s build=0s startup=8.3259558s testsWall=1015.9857148s teardown=1.2954311s hostWall=1025.6071016s
CHECKPOINT CP-11 commit=01c9914df5342feb2312b08ed417417e9e5d133b build=ok filter=/*/*/ProcessSpawnLimitTests/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-213541-d03c/rows/CP-11/run.trx slot=granted waited=51s dirty=0 source=01c9914df5342feb2312b08ed417417e9e5d133b sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-11 waited=51s executed=8.558s wall=59.599s
PHASES CP-11 slotWait=51s build=12.4678256s startup=3.5207829s testsWall=0.0118042s teardown=0.4637887s hostWall=3.9963755s
CHECKPOINT CP-12 commit=01c9914df5342feb2312b08ed417417e9e5d133b build=ok filter=/*/*/CheckpointLaneCensusTests/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-213541-d03c/rows/CP-12/run.trx slot=granted waited=8s dirty=0 source=01c9914df5342feb2312b08ed417417e9e5d133b sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-12 waited=8s executed=18.430s wall=26.497s
PHASES CP-12 slotWait=8s build=38.9092236s startup=4.444557s testsWall=6.9660341s teardown=0.7005726s hostWall=12.1111638s
CHECKPOINT CP-6c commit=01c9914df5342feb2312b08ed417417e9e5d133b build=reused filter=/*/*/VolumeRetirementReceiptTests/(Preview_receipt_is_required_and_consumed*)|(Receipt_shape_custody_and_digest_are_strict*)|(Freshness_and_policy_version_are_rechecked*)|(Changed_content_and_remote_proof_refuse*)|(Every_delete_rechecks_full_live_guards*)|(Late_ready_fence_refusal_invalidates_apply_admission*)|(Failed_refused_persist_refuses_active_lifecycle_apply*)|(One_repository_measured_control_fits_the_host_fence*)|(Control_observation_older_than_the_host_fence_refuses*)|(Resume_refuses_an_unconsumed_ready_receipt*)|(Resume_refuses_a_preview_lifecycle_even_with_a_consumed_receipt*)|(Resume_refuses_a_live_apply_owner*)|(Resume_refuses_a_different_operation_lifecycle*)|(Missing_lifecycle_has_a_distinct_refusal*)|(C2614_Refused_gate_preserves_intents*) executed=15 passed=15 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-213541-d03c/rows/CP-6c/run.trx slot=granted waited=28s dirty=0 source=01c9914df5342feb2312b08ed417417e9e5d133b sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-6c waited=28s executed=718.373s wall=746.422s
PHASES CP-6c slotWait=28s build=0s startup=12.971102s testsWall=697.4508554s teardown=1.6468423s hostWall=712.0687998s
CHECKPOINT CP-6b commit=01c9914df5342feb2312b08ed417417e9e5d133b build=reused filter=/*/*/VolumeRetirementReceiptTests/(Proof_directory_custody_matches_the_applying_account*)|(Volume_incarnation_and_operation_are_bound*)|(Legacy_receipts_are_history_only*)|(Manual_attestation_is_exact_and_cannot_waive_findings*)|(Manual_attestation_public_entry_preserves_all_guards*)|(Journal_intents_and_partial_resume_are_exact*)|(Lock_order_excludes_supported_writers*)|(Ready_publication_requires_file_and_directory_durability*)|(Large_ready_rendering_precedes_the_unchanged_final_fence*)|(Sigkill_apply_resumes_through_public_entry*)|(Sigkill_legacy_apply_resumes_from_its_bound_admission*) executed=13 passed=13 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-213541-d03c/rows/CP-6b/run.trx slot=granted waited=11s dirty=0 source=01c9914df5342feb2312b08ed417417e9e5d133b sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-6b waited=11s executed=1235.509s wall=1246.650s
PHASES CP-6b slotWait=11s build=0s startup=17.4385945s testsWall=1210.4376895s teardown=0.9990158s hostWall=1228.8752999s
BUDGET wall=2378.535s execution=2319.450s admissionOnly=59.085s
unlisted: none (the tool ran no other build or test command)
wall: 39m38s  sequential-equivalent: 61m28s  builds: 8  max-concurrent-builds: 1  rows: 7 green 0 red 0 skipped
evidence: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-213541-d03c/report.md
verdict: GREEN exit=0
```

```text
run: 20261226-222228-28dd   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-222228-28dd/manifest.resolved.yaml
commit: 8d722c5cc3f26c7d952326a1f408b86e52ebdbbe  branch: feat/card-task-b01cf598  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 8d722c5cc3f26c7d952326a1f408b86e52ebdbbe state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-13 commit=8d722c5cc3f26c7d952326a1f408b86e52ebdbbe build=ok filter=/*/*/VolumeRetirementContentTests/Claude_bash_edit_diff_snapshots_are_disposable_tool_scratch executed=1 passed=0 failed=1 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-222228-28dd/rows/CP-13/run.trx slot=granted waited=0s dirty=0 source=8d722c5cc3f26c7d952326a1f408b86e52ebdbbe sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-13 waited=0s executed=48.519s wall=48.533s
PHASES CP-13 slotWait=148s build=163.6566462s startup=16.7475673s testsWall=23.174954s teardown=1.8918284s hostWall=41.8143494s
BUDGET wall=366.089s execution=217.923s admissionOnly=148.166s
unlisted: none (the tool ran no other build or test command)
wall: 6m06s  sequential-equivalent: 0m48s  builds: 10  max-concurrent-builds: 1  rows: 0 green 1 red 0 skipped
evidence: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-222228-28dd/report.md
verdict: RED exit=1
```

```text
run: 20261226-222925-89db   manifest: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-222925-89db/manifest.resolved.yaml
commit: 7b25726145eaff39d48e0e7451173016d508188e  branch: feat/card-task-b01cf598  worktree: /work/worktrees/ws-25-d10  host: Debian GNU/Linux 12 (bookworm) cores=24
source: 7b25726145eaff39d48e0e7451173016d508188e state=clean buildSource=verified sourceMode=head
CHECKPOINT CP-9 commit=7b25726145eaff39d48e0e7451173016d508188e build=ok filter=/*/*/(TestFixtureCleanupGuardTests*)|(DockerStackDocumentationTests*)/* executed=23 passed=23 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-222925-89db/rows/CP-9/run.trx slot=granted waited=0s dirty=0 source=7b25726145eaff39d48e0e7451173016d508188e sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-9 waited=0s executed=12.546s wall=12.572s
PHASES CP-9 slotWait=0s build=18.5648358s startup=4.8575068s testsWall=1.5058771s teardown=1.1227481s hostWall=7.4861317s
CHECKPOINT CP-14 commit=7b25726145eaff39d48e0e7451173016d508188e build=ok filter=/*/*/VolumeRetirementContentTests/(Claude_bash_edit_diff_snapshots_are_disposable_tool_scratch*)|(Evidence_names_and_filesystem_shapes_fail_closed*) executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-222925-89db/rows/CP-14/run.trx slot=granted waited=0s dirty=0 source=7b25726145eaff39d48e0e7451173016d508188e sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT-TIMING CP-14 waited=0s executed=179.448s wall=179.451s
PHASES CP-14 slotWait=13s build=34.3836445s startup=13.4111159s testsWall=157.8064289s teardown=1.7774499s hostWall=172.9949946s
BUDGET wall=255.954s execution=255.563s admissionOnly=0.391s
unlisted: none (the tool ran no other build or test command)
wall: 4m16s  sequential-equivalent: 3m12s  builds: 10  max-concurrent-builds: 1  rows: 2 green 0 red 0 skipped
evidence: /work/worktrees/ws-25-d10/.antiphon/checkpoints/20261226-222925-89db/report.md
verdict: GREEN exit=0
```
