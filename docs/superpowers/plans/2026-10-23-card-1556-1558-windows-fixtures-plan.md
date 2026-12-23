# CARD-1556 / CARD-1557 / CARD-1558 fixture repair

Original Code / landing owner: 86740437. Branch `feat/card-task-86740437`.
Base: `877b9ce108e6e2bb4ba81840a99c4dd788302ca4` (origin/master at start).
Read the three live cards and Debug 392d9d33's complete diagnosis from its branch.
Only tests and this plan/report change. Production budgets, validation and assertions
about unknown settings, recovery and delivered branches remain binding.

## Slices

S1 commits portable reproductions before repairs: normalize the real generated
matrix file to CRLF, give the existing notice witness a long real absolute path,
and force windows capabilities on the real Wire.RuntimeSurface backed by
PhoneHomeRuntimeAdapter. The unmodified registration still defaults to linux.
The null platform case retains the adapter's native platform (absence control).
CP-1/CP-2 must fail for the card reasons; controls must execute too.

S2 repairs MatrixLine to remove CR before both byte counting and body comparison;
checks bounded notice omission while requiring every failed/recovered tier in the
delta and complete file; and forwards one capabilities snapshot's platform in
Wire.ReconnectAsync. ParkWireDirectory must report that same platform. All branch
and recovery assertions remain. Commit source and report before final CP-3/CP-4.

## Verification design

The commission explicitly overrides the default Final sweep: NO Unit lane or whole
suite. Run the two affected instructions methods and the full delivery class only.
The unrelated runners-read fault in OrchestratorInstructionsRefreshTests belongs to
CARD-1555 and is outside this selection. No production shared impact is introduced.
One shared test build for the red source group, one shared test build for the final
group. Tool bootstrap is a gated, separately reported build; RC scratch compile is
an explicitly commissioned additional gated build, not an ordinary test selection.
No retries, widened deadlines, skips or deliberate Mutation cycles in Code.

| ID | Guard and ordinary result required |
|---|---|
| V-1 | Four file cases, including all-tier CRLF at the 160 UTF-8 byte boundary; no replacement rune; complete stored body and renderer truncation retain their assertions. |
| V-2 | Four notice cases with long paths: <=700 chars, unknown visible in delivered notice, all affected facts in delta and complete file, no false unset/policy, stable failure deduplicated and recovery revision/candidates complete. |
| V-3 | Real wire initial registration and reconnect for absent/native, explicit windows, explicit linux capabilities; descriptor agrees and List succeeds. |
| R-1 | Real HTTP directory still refuses conflicting linux/windows metadata with 409 and no live connection. |
| R-2 | All three C1213 methods: legacy/current recipient, queue gating, persisted mirror/park/settlement and recovery paths. |
| V-4 | Ordered source commit picks onto `5a126f6fc5ae4e16d803b628716b8f0485a37174` apply and the affected test project compiles in a detached scratch worktree. |
| R-3 | Final receipt validator, complete task-range evidence guard and conflict-free merge-tree against freshly fetched origin/master. |

Native Windows W-1 (four file cases), W-2 (four notice cases), W-3 (full delivery
class) are OWED to the desktop lane. Do not run desktop or claim these passed.
Portable witnesses do not discharge native qualification.

PC inventory for SourceLanding Mutation (all pending): PC-1 retain CR in MatrixLine
(all-tier file method); PC-2 lose an unknown/recovered tier in the complete file or
delta (notice method, failed/recovery variants); PC-3 omit registration platform
(explicit windows wire method); PC-4 accept inconsistent metadata (refusal method).
Mutation owns exact mutant sites, red/restore/green and missing-control discovery.
No PCs executed here. Restart: none.

Use `run --plan <this-path> --rows CP-1,CP-2` after S1 and `--rows CP-3,CP-4`
after S2, always `--expected-source-sha <committed-HEAD> --serial --row-timeout 8m
--total-timeout 16m --max-wait 50s`; continue wait until exit !=75. Estimated cost
is provisional (cold build ~3m, targeted fixture execution ~1-4m); record actuals.
Before each build inventory and remove only task-owned outputs from earlier runs.
Final `validate-checkpoint-receipt.ps1` must pass for both green rows at final tip.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Server.Orchestrator.Tests -> bin-card-1556-orchestrator-cp-1/` | instructions-red | `/*/*/OrchestratorInstructionsRefreshTests/A_failed_chain_read*` | V-1,V-2 red witnesses | 8 executed; all-tier file fails at 161 bytes; notice fails at missing clipped transitions; 0 skipped | 8 | 4 |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c1556-wire/` | wire-red | `/*/*/DelegateBranchDeliveryTests/C1558_*` | V-3,R-1 red/control | 4 executed; windows wire fails HTTP 409; native/linux and mismatch control pass | 4 | 1 |
| CP-3 | S2 | `tests/Antiphon.Tests -> bin-c1556-final/` | fixtures-final | `/*/*/DelegateBranchDeliveryTests*/(C1213_*)\|(C1558_*)` | V-1,V-2,V-3,R-1,R-2 | Combined with CP-3-orchestrator, all 15 passed, 0 failed/skipped; 8 instructions and all 7 delivery cases | 7 | 10 |
| CP-3-orchestrator | S2 | `tests/Antiphon.Server.Orchestrator.Tests -> bin-card-1556-orchestrator-cp-3/` | fixtures-final-orchestrator | `/*/*/OrchestratorInstructionsRefreshTests*/A_failed_chain_read*` | V-1,V-2,V-3,R-1,R-2 | Run all selected orchestrator cases. Apply the combined expectation in CP-3. | 8 | 10 |
| CP-5 | S1c | `tests/Antiphon.Server.Orchestrator.Tests -> bin-card-1556-orchestrator-cp-5/` | notice-base | `/*/*/OrchestratorInstructionsRefreshTests/A_failed_chain_read_notice*` | V-2 precondition attribution | 4 executed at original base; record actual outcome, no inherited claim without execution | 4 | 7 |
| CP-6 | S1c | `tests/Antiphon.Server.Orchestrator.Tests -> bin-card-1556-orchestrator-cp-6/` | notice-eligible-red | `/*/*/OrchestratorInstructionsRefreshTests/A_failed_chain_read*` | V-1,V-2 reachable red | 8 executed; 161-byte all-tier red and clipped notice transition red, 0 skipped | 8 | 7 |

## Red-run precondition correction

Run 20261023-120851-cccf at b3ca71b74aacf1d243abab118709ed9884d97263
proved the CRLF 161-byte failure and windows registration 409, but all four notice
cases stopped at zero submissions before their clipping assertions. Current master
has CARD-0680's guarded Claude writes; these fixtures never enabled the existing
ClaudeDialogFixture. S1c enables it only in CreateReadFailureHarnessAsync, preserving
the guard. CP-5 reruns the original four notices at exact base 877b9ce1; CP-6 runs
the eight portable witnesses with that setup repaired, before the budget repair.
These additional builds are necessary to attribute the precondition failure and
reach the required clipping red. Each uses its own shared build, eight-minute
driver deadline and explicit 16m total budget; run/wait as above.

S1c is master-only: rc 5a126f6fc predates the guarded-write feature and lacks the
ClaudeDialogFixture helper. Omit S1c from the ordered rc picks. The main fixture
repair deliberately has no dependency on S1c; verify its picks and compile on rc.
CP-5 runs from a detached exact-base worktree, reading this committed plan by its
absolute path. CP-6 runs in the assigned worktree. Both use independent owned
outputs and isolated test databases, and every build/test driver is slot-gated.

Final manifest amendment: CP-4 is consolidated into CP-3 with exactly the same
15 expanded cases (both named instructions methods and the entire delivery class).
This removes one measured 66-85 second host startup and another slot acquisition;
it does not defer any ordinary case. Use only `--rows CP-3` for the final run.
The original CP-1/2 and later CP-5/6 manifest versions remain in their receipts.
