# CARD-2090 - Docker init for the server2 build-slot broker and test launchers

Plan base `1821bdf9290e42996d0e6342e78c9b1fada5b774`. The card's revision 1 and the [launcher investigation](../../investigations/2026-12-06-card-2090-server2-test-hosts-run-as-pid-1-add-init-true-to-the-runner-and-build-slot-containers.md) establish the scope. The intended result is an explicit init for the shared Compose broker, a portable regression test for the tracked declarations, and a verified launch path for any surviving copy of the one-off test command.

## Ground truth

| Card assumption | What the checkout and retained evidence establish |
| --- | --- |
| Five placement tests went red because the test host was PID 1. | Confirmed for Merge batch `b8aaa188`. A raw `docker run --entrypoint /bin/bash` ended with `exec setpriv ... dotnet exec`. Four native fixture children refused a parent PID of 1 before connecting. The fifth test wrote literal parent PID 1 into an attestation whose parent was already 1. The saved same-image and same-assembly comparison went from 0/5 to 5/5 with `--init`. The five failures have a direct PID-identity explanation. Orphan reaping is a separate availability benefit. [Comparison](../../investigations/2026-11-26-why-missed-master-reds-77ba2e55.md#placement-handshake) |
| Standing and temporary server2 runner declarations need init. | `docker-compose.server2-runner.yml` already sets `services.session-runner.init: true`. The temp project composes that file with `docker-compose.server2-runner.temp.yml`, which inherits the setting. The nested `docker-compose.test.yml` also sets `services.tests.init: true`. The effective state of live containers requires inspection on the relevant daemon. |
| The build-slot container runs tests and builds as PID 1. | `services.build-slots` omits init and launches `dotnet Antiphon.SessionRunner.dll` as uid/gid 1654 with `SessionRunner__BuildSlotsOnly=true`. `src/Antiphon.SessionRunner/Program.cs` maps health and broker routes and returns from this branch before session registrations. `scripts/lib/Antiphon.Nightly/BuildSlot.cs` and `tools/Antiphon.Checkpoints/Execution/RowRunner.cs` launch work as children of the lease holder. The broker change gives the broker its own init and leaves the raw batch fix with the launch owner. |
| The checkpoint tool or a current batch generator needs a source fix. | C590's normal test rows run inside a configured runner and spawn their test host as a child. Tracked Windmill nightly and RC jobs bridge to native Windows qualification. The historical direct row has no tracked generator identified in the investigation. The current invocation and its owner remain open. |
| The broker can be activated when old is redeployed. | The broker is shared across the standing and temp projects. `scripts/c590-remote.sh` calls `ensure_build_slots_broker` from both `deploy-temp` and the `deploy-parent` path of `redeploy-old`; the former can recreate the broker before old is drained. Temp uses the broker's network alias. The gate for the shared lease authority belongs before the first phase that reconciles it. |

## Decisions

- **D-1. Set `init: true` on `build-slots` in `docker-compose.server2-runner.yml`.** One base-file edit covers the shared broker. Its pinned image already supplies the present entrypoint and healthcheck, and Docker injects the init at container creation. The setting needs a Compose recreate, with no new broker image or image-pin change. The normal rollout may still build the runner image for the rollout SHA. A stop/start of the existing container retains its creation settings. Putting the field only in the temp overlay misses the broker created by `compose_host --profile broker`.
- **D-2. Add one source invariant for the Compose contract.** It produces a deterministic red for the missing field on the broker and verifies declarations that feed both runner projects and the dedicated test service without Docker. The alternative PID-1 self-check would diagnose the raw launcher at runtime but could never witness this broker declaration. A fixture Skip would mask the launch failure. A second runtime guard is deferred since the confirmed one-off correction is a launch flag, and there is no identified maintained raw launcher to wire it into.
- **D-3. Give any reusable raw launch command to its execution owner.** The Merge/qualification launcher owner traces the exact Docker invocation. If the launcher is current and external, the owner of that host script, Windmill job or row generator adds `--init` to the actual `docker run`, before the image name. The one-off invocation needs no image rebuild or rollout and has restart designation **none**. If the retained command was hand-authored, the Merge/qualification operator owns the corrected recipe for reuse. Evidence of a current tracked generator changes the file inventory and needs a follow-up design for that owner.
- **D-4. Activate as a RUNNER change during the next CARD-0934 staged rollout.** The operator or orchestrator includes it in the landed rollout SHA. `deploy-temp` is the first broker reconciliation, and `redeploy-old` checks the same broker again. Use the existing staged controls and keep other work moving per the rollout runbook. A standalone live Compose recreate would bypass the shared-lease and rollout gates. [Staged rollout](../../docker-stack.md#staged-server2-rolling-rollout-card-0934)
- **D-5. Use the portable Unit lane for the Compose guard.** The Linux daemon and placement fixture matter for the operator's optional raw-launch confirmation. The source witness executes on either OS. The Plan dispatch did not fold TestDesign into the stage, so TestDesign will finalize checkpoint timing and handoff.

## Implementation slices

| Slice | Files | Test and expected outcome |
| --- | --- | --- |
| S1 - witness | New `tests/Antiphon.Tests.Invariants/ComposeTestHostInitInvariantTests.cs` in namespace `Antiphon.Tests.Invariants`. | Write `Test_and_build_services_require_docker_init` first. Commit the witness and run CP-1 against the pre-fix Compose. Expect one failed result with `C2090_COMPOSE_INIT_REQUIRED docker-compose.server2-runner.yml services.build-slots.init` and expected `true`, observed missing. |
| S2 - smallest fix | `docker-compose.server2-runner.yml`, one field on `services.build-slots`. | Commit the fix and run CP-2. Expect one pass, zero failures and zero skips. |
| Ops - confirm and activate | Current raw launcher and live deployment, using the owner steps below. | Retain the invocation provenance, pre/post init evidence, broker health and a real lease smoke. A historical only launcher records that disposition. |

Use `DockerStackDocuments.Read` and the existing YamlDotNet dependency, as used by `EvidencePolicyWorkflowTests` in the same project. Read three Compose documents once in the method. Resolve real `services` mappings and require boolean `true` for base `session-runner`, base `build-slots` and nested `tests`. Reject missing required services, malformed shapes and false or string values. In the temp overlay, require its `session-runner` mapping and accept absent `init` as inheritance or an explicit boolean `true`. The current overlay has no broker override. A new overlay service requires classification before the test can pass. Include file, service, field and observed state in a failure, including on absent keys, so lookup exceptions cannot obscure the cause.

The exception allow-list in the guarded files is base `state-init` (one-shot state/ownership setup). Neither the temp overlay nor `docker-compose.test.yml` has an exempt service. The guard scopes its census to these three launch definitions. Other tracked stacks provide runtime services or dependencies such as Postgres, Redpanda, Postgres drill, staging DB and the delivery-only `antiphon`, `session-runner` and `observer` fixture services. Their image build stages and service processes host no selected test/build driver in the inventory. The historical raw command and standalone smoke probes are outside Compose and need their own launch flags. [Launcher inventory](../../investigations/2026-12-06-card-2090-server2-test-hosts-run-as-pid-1-add-init-true-to-the-runner-and-build-slot-containers.md#launchers-that-run-or-can-host-managed-tests)

Tag the new class `[Category("Unit")]` and `[Category("RepositoryInvariant")]`. SDK default compilation includes it in the existing `invariants` suite of `tests/test-execution-policy.json`. Confirm the project-scoped category admission with the owner read `scripts/antiphon impacted-classes --repository-invariants --json` on the witness commit and confirm its compiled class/method and categories through checkpoint/qualification evidence. The nightly/rc planner partitions the invariant category using the namespace and compiled discovery. It requires exactly one owning declared group, and marks the invariant chunk always dirty. Use that existing discovery path. Cost ownership is `refresh-nightly-class-costs` from measured TRX and then `export-expected-duration-roster` when the normal owner refreshes costs. No manual entry in historical checkpoint/candidate rosters and no new suite, taxonomy, exemption, or historical retirement are needed. The source audit requires executable plan class operands to have declarations, so carry this plan to land with its S1 test. Keep the Plan tip on its task branch until the witness is included.

**Existing tests affected.** No existing test source changes. No migrations, public DTOs/routes, operation labels, remote script functions or statement budgets are touched. The test file matches the `test-fixture-cleanup` row in the [CARD-1782 table](../../../tests/impacted-classes.json). The `test-lane-category` row's glob is scoped to `tests/Antiphon.Tests`, but its census reads the standalone invariants project as well. Lane, cleanup, CARD-2082 and plan selection are named qualification checks below under the [standing verification scope](../../orchestration-loop.md#standing-operating-rules).

## Operator and launcher-owner checks

1. Before rollout, run this on the host daemon with the deployed project and the temp project, then repeat after `deploy-temp` and `redeploy-old` as appropriate. Record container ID, image, selected inspect fields, health, and the actual namespace PID 1. The shared broker should only appear under the standing Compose project. A retired temp or an already removed batch has no container to inspect. A null `HostConfig.Init` requires the namespace observation because daemon defaults can supply init.

   ```sh
   fmt='{{.Name}} init={{json .HostConfig.Init}} pidMode={{json .HostConfig.PidMode}} hostPid={{.State.Pid}} image={{.Image}} path={{.Path}}'
   for project in antiphon-runner antiphon-runner-temp; do
     for service in session-runner build-slots; do
       docker ps -aq --filter "label=com.docker.compose.project=$project" \
         --filter "label=com.docker.compose.service=$service" |
         while read -r cid; do docker inspect --format "$fmt" "$cid"; done
     done
   done
   docker exec "$runner_id" cat /proc/1/comm
   docker top "$runner_id" -eo pid,ppid,comm
   docker exec "$broker_id" cat /proc/1/comm
   docker top "$broker_id" -eo pid,ppid,comm
   docker inspect --format '{{.State.Health.Status}}' "$broker_id"
   docker exec "$broker_id" curl -fsS --max-time 10 http://127.0.0.1:8080/build-slots |
     jq '{occupied, budget, waiters: (.waiters | length)}'
   ```

2. Verify the broker's existing pin and coordinate an idle lease window before `deploy-temp` reconciles it. Check fresh `occupied=0` and zero waiters and keep new clients off the broker during the recreate window. An idle sample by itself cannot exclude a concurrent acquire. The broker keeps lease and waiter state in memory. A recreate can drop a lease while the client process keeps building and its next renewal receives 404. If the shared lease window cannot be secured, defer activation to the next staffed rollout window. Follow the runbook's old-runner ID/start-time check, host-load hold, temp smoke/canary, drain and idle gates, `redeploy-old`, old smoke, drain-temp and retirement. Before either broker reconciliation, check occupancy for any pending recreate. Keep the image pin and rollback image available through the existing rollout procedure.

3. Verify the recreated broker reports `init=true`, namespace PID 1 is `docker-init`, and the original dotnet entrypoint is a child. Its existing healthcheck probes `/build-slots` with a 10-second command timeout. The rollout helper waits up to about 150 seconds for a healthy broker. Check broker health and a granted/released harmless command from the existing lease client in the active runner lane, for example `scripts/antiphon build-slot --label c2090-broker-smoke -- true`. Count a grant and release only if the receipt shows both and the listing returns to idle for the smoke. Docker init now forwards Docker's stop signal and reports the child status. Use the normal recreate's broker stop/exit events and startup health evidence to check for forced kill, restart loop, unexpected exit or lost health. A failed health or lease check is a rollout stop condition. Use the runbook's reviewed rollback path at that gate. A normal hit on the local HTTP healthcheck alone does not prove client admission.

4. The Merge/qualification launcher owner should look up the original `b8aaa188` row command and the latest comparable Linux batch invocation. Start from `/work/merge-evidence/task-b8aaa188/master/rows/` and Debug's `/work/evidence/task-39c60e5b/samples/handshake-2/` and `/work/evidence/task-39c60e5b/with-init/handshake-1/` on the evidence-owning host. These directories were absent in this workspace. Trace the caller of the exact `docker run` to a tracked command, host script, Windmill job/workspace, or an ad hoc invocation. The lease holder is the execution owner only if its command log shows it constructing that container. Record the owning team/role, source path or job ID and revision, daemon, image digest, and redacted launch shape. An external owner changes its own source. If the old command was ad hoc, record that it has no reusable generator and retain the corrected command shape for later uses. [Retained comparison](../../investigations/2026-11-26-why-missed-master-reds-77ba2e55.md#placement-handshake)

   For any surviving raw launch, capture its ID while alive on the daemon that created it. For a nested Compose test service, inspect on the runner's nested daemon. The outer runner's PID 1 cannot attest to either nested container.

   ```sh
   docker exec "$runner_id" docker ps -aq --filter label=com.docker.compose.service=tests
   docker exec "$runner_id" docker inspect --format "$fmt" "$nested_test_id"
   docker exec "$runner_id" docker exec "$nested_test_id" cat /proc/1/comm
   docker inspect --format "$fmt" "$batch_row_id"
   docker exec "$batch_row_id" cat /proc/1/comm
   ```

   For a raw nested row, prefix the last two calls with `docker exec "$runner_id"`. If the launch owner needs fresh acceptance evidence for a changed external invocation, select only the five methods in the stored same-image replay on a Linux fixture-capable lane, with documented image/assembly identity and the existing slot gate. Confirm the native fixture is present, init is PID 1, the test host is a child and all five identities pass. Use the stored 0/5 as the historical red. Missing a live ID after `--rm` is expected for a historical row. Retain the redacted command log and the original/replay receipts.

The open operator scheduling decision is which normal rollout window can accommodate the short shared-broker lease gap. The execution owner's open fact is whether a reusable raw invocation still exists and where it lives. Neither prevents the repo witness and Compose fix from proceeding.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards). The ordinary build graph is `Antiphon.Tests.Invariants` -> `Antiphon.Tests.Support.Core`, `Antiphon.Nightly`, `Antiphon.Checkpoints` and their normal dependencies. This is repo tooling in the portable `Unit` / `RepositoryInvariant` batch. Neither the production image build nor the main server test project is needed by the witness. Qualification already builds the main downstream test host for the category and historical-discovery guards.

| Phase | Provisional ordinary budget and basis |
| --- | --- |
| Slot admission | 3 minutes per row, recorded separately. A comparable unloaded queue sample was 0 s, n=1 at the source below. Exit 4 leaves the row not run. |
| Cold build | Estimate 6 minutes per SHA. Proxy is one 349.5 s build including launcher on Linux x86-64, source `42282645ab2134d6242e18aa6c9e7fc9baa97f03`, server2 load 35.88/30.95/25.41 with six MSBuild nodes, run `card-2295-testdesign-42282645`. That predecessor build included both test projects and is a proxy for this narrower graph. |
| TUnit start, discovery and assembly setup | Allow 30 s per invocation provisionally. A no-build invocation of the same invariants project for the cleanup guard took 12.821 s total, n=1 at that source and host. The checkpoint assembly shares its own temp sweep and selection recording once per run. |
| Witness body and cleanup | Estimate under 1 s for three tracked-file reads plus YAML parse and in-memory assertions. There are no test-specific processes, containers, DB calls, data prep, AppHost startup, migrations, snapshots or clones. Parsed documents are local to the one case and disposed with ordinary file readers. Allow up to 5 s of host/report/lease teardown in the estimate and record the actual separately. |
| Whole ordinary row | Estimate 7 minutes including build, excluding admission. Start with a 13-minute `--row-timeout` per row (approximately 2x the conservative proxy wall). No per-test deadline is added to the in-process body. The red plus green batch is estimated at 14 minutes excluding slot wait. Use a new source-bound cold output for each SHA. |

The proxy evidence is a small set of observations and provides no measured p95 for this selection. Acquire the witness's first timings from its single red and single green rows. Use later routine qualification receipts for additional per-platform samples, target at least five exact resolved cases per platform before using the sample for a measured nearest-rank p95, and keep CARD-2090's limits provisional until then. Size subsequent execution/phase timeouts near 2x observed p95. Do not widen a failed budget to get green. Any selection/batch/run expected or observed beyond 30 minutes goes to Debug with exact selector, phase and load evidence. The qualification guard estimates below are test-driver time estimates on already built hosts. The same predecessor measured 30.646 s for the exact lane census method and 28.987 s for the exact plan-selection method; separate C2082 discovery timings are unknown. [Predecessor timings](2026-12-05-card-2295-owned-process-handle-for-test-fixtures-plan.md#s1-performance-evidence)

Keep fresh TRX, build and console logs, row receipt, and supplied timing root under ignored `.antiphon/c2090-checkpoints/`. Record source, lane/host, load, category, exact method, grant/wait, build, discovery, fixture start, filesystem/parse time when observable, test body, report/teardown and any unexplained remainder. Record unavailable phases as unknown and absent infrastructure setup as inapplicable. Keep normal qualification timing artifacts for the guard group. The external replay's five successful Linux methods took 0.058-0.209 s each at `77ba2e55239dcbbf9e14e9b25e8d1b754e2ee994`, load 40.36. That is an across-method range, with no per-method or launch p95. If repeated for the external change, share the image, assembly and test host startup for all five, preserve its current native fixture and cancellation bounds, and record container start, readiness, fixture connection, body, exit and cleanup separately. The rollout's live stop/readiness bounds are the existing operator runbook's and are separate from Code.

### Checkpoints

Lane for both rows: portable Unit / RepositoryInvariant (`invariants`). Dispatch against live `GET /api/runner-defaults` and `GET /api/session-runners`; both were available on 2026-12-06 with defaults resolved and an eligible Linux and Windows lane. Omit `--runner` and `--platform` for these portable task rows. Use `--platform Linux` only for any separately dispatched external native replay. Read eligibility again at dispatch.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
| --- | --- | --- | --- | --- | --- | --- | ---: | ---: |
| CP-1 | S1 | `tests/Antiphon.Tests.Invariants -> bin-c2090-red/` | compose-init-red | `/*/Antiphon.Tests.Invariants/ComposeTestHostInitInvariantTests/Test_and_build_services_require_docker_init` | V-1 | 1 executed, 1 failed at C2090_COMPOSE_INIT_REQUIRED for build-slots.init, 0 skipped | 1 | 7 |
| CP-2 | S2 | `tests/Antiphon.Tests.Invariants -> bin-c2090-green/` | compose-init-green | `/*/Antiphon.Tests.Invariants/ComposeTestHostInitInvariantTests/*` | V-1 | 1 executed, 1 passed, 0 failed/skipped | 1 | 7 |

V-1 observes the selected Compose service mappings before and after the field change. Exit 1 plus the named failed result is the expected CP-1 witness. A compile error, missing test result, or service exception does not satisfy it. Build scope is CP-1 and CP-2. Run the red row independently of the green row. Use the standalone row form if plan-owned launch returns HTTP 422. Use distinct outputs, committed HEAD, and the checkout's normal build-slot gate. For example, for CP-1:

```sh
scripts/antiphon checkpoints row --name CP-1 --project tests/Antiphon.Tests.Invariants \
  --output-path bin-c2090-red/ \
  --filter '/*/Antiphon.Tests.Invariants/ComposeTestHostInitInvariantTests/Test_and_build_services_require_docker_init' \
  --min-executed 1 --expect ComposeTestHostInitInvariantTests.Test_and_build_services_require_docker_init \
  --results-root .antiphon/c2090-checkpoints --timing-root .antiphon/c2090-checkpoints/timing \
  --expected-source-sha "$(git rev-parse HEAD)" --slot-wait-minutes 3 --row-timeout 13m
```

Use the CP-2 output and filter for green. Preserve the unedited CHECKPOINT lines and verify each result and source SHA in fresh TRX and receipt. Check class/method names against the roster once S1 exists. The task selectors use exact class and method segments with no OR expansion.

### Qualification guard rows

These rows identify checks for the next normal Windows Full rc qualification. They are not additional Code, Review or Merge runs under the 2026-11-30 operator policy. The two CARD-2082 cases cover invariant classification and historical binding respectively. Use the suite's already built host and normal phase budgets. Exact selections and counts here identify the guard witnesses within those regular groups.

| Check | Lane and project | Exact filter | Expected executed / passed | Estimated driver time |
| --- | --- | --- | ---: | --- |
| Lane category | Windows Full invariant prefix, `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Invariants/TestLaneCategoryGuardTests/every_test_class_is_tagged_unit_xor_integration` | 1 / 1 | ~1 min |
| Fixture cleanup | Windows Full invariant prefix, `tests/Antiphon.Tests.Invariants` | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/Git_fixtures_use_read_only_safe_directory_cleanup` | 1 / 1 | ~1 min |
| CARD-2082 classification and ownership | Windows Full invariant prefix, `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/C2082_Repository_readers_belong_to_the_invariant_namespace` | 1 / 1 | ~3 min, provisional |
| CARD-2082 historical binding | Windows Full invariant prefix, `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Invariants/HistoricalCheckpointCaseSelectionTests/C2082_Historical_rows_keep_their_expanded_cases` | 1 / 1 | ~3 min, provisional |
| Plan selection | Windows Full invariant prefix, `tests/Antiphon.Tests` | `/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/Plan_checkpoint_rows_select_declared_test_classes_or_are_retired` | 1 / 1 | ~1 min |

Match all listed identities in the qualification's results with zero skips. Source declarations at the Plan pin expose one class per exact project/namespace selector and one method per selector. Keep exact method filters if splitting execution becomes necessary. If a later plan combines operands, use the documented parenthesized trailing-star OR form for every operand, escape table pipes, and check suffix collisions against the then-current roster. [Combined filters](../../testing-and-build.md#combined-class-filters-card-0403)

## Out of scope

Native fixture semantics, forced skips, pty/runner custody changes, global test-host PID policies, Dockerfile changes, other service init settings, production server restarts, live Docker mutations from Code, new rollout phases, forced lease revocation, and broad verification or mutant runs. Code's only production diff is the shared broker Compose setting.
