# CARD-2248 — A Start retry during failed launch cleanup returns 200 and drops its prompt

**Reproduced on master `838c22611bcf65b7258976dfaf32d1e3f9c90ea4`.** Start returned the failed agent's details and discarded the retry. Only a second POST after cleanup delivered the prompt. Fetched master `88f6619bffd3d09311c4d264b1607f18bda99dbc` had no intervening server changes. The Antiphon card has no terminal verdict. Its only revision is the 2026-12-23 Investigate move.

## HTTP and PostgreSQL observations

At docs commit `648f10b8ced323f2e87c743314e9adb289afa0bb`, a temporary TestServer probe mapped `AgentEndpoints` with fresh request scopes. After fake adapter readiness failed, the CP-1 interceptor below paused the `WorkspaceUseReservations` UPDATE. GET showed Failed. Both POSTs to `/api/agents/{id}/start` carried the same two lines. Session `e2eb5b8b-147b-4bad-886b-6c4a38eace77`, 2026-12-23 UTC, yielded these observations.

| Observation | HTTP | AgentSessions status and StartedAt | Launch owned | Queue rows | UserPrompt rows |
|---|---|---|---|---:|---:|
| V-1 · Release paused | 200, same pointer | Failed 11:52:28.269114 | Yes | 0 | 0 |
| V-1 · Cleanup settled, before resend | — | Failed 11:52:28.269114 | No | 0 | 0 |
| V-2 · Resent after release | 200 | Running 11:52:30.252542 | No, settled | 1 | 1 |

The replacement adapter saw zero writes before resend, then one paste and Enter. Message `6532cfd3-e1f5-4b15-82a3-d4c25f82d763` was Sent/Delivered in one attempt. The sole `UserPrompt` at 11:52:31.038399 matched both lines exactly. The fixture simulates provider receipts in PostgreSQL (`tests/Antiphon.Tests/Application/AgentSessionLaunchFailureTests.cs:4288-4296`).

Linux run `7f8bf031-0918-41d9-8022-017dbcc65415` (`boundary.trx:65-76`) passed 7/7 in 137.6 s. The probe asserted the observed 200 alongside readiness retry, kill/disposal, fullness and three uncertain Input controls. Earlier runs passed 0/1 (10 s probe timeout), 3/4 and 6/7 (5 s idle wait expired after resend). Both latter runs captured the same loss. The final run added logging and ran readiness retry first with unchanged timeouts. Timing variation remains unexplained. The probe and TRX are gitignored.

## How the retry disappears

1. The singleton launch queue registers the session before the worker runs (`server/Composition/AntiphonComposition.cs:994`, `server/Application/Services/AgentSessionLaunchQueue.cs:55-69,204-207`). On readiness failure the worker preserves the agent's session pointer, marks both rows Failed and commits. It then awaits workspace release before unregistering or publishing AgentChanged (`server/Application/Services/AgentSessionService.cs:467-474,501-504,537-551,976-993`).
2. Release uses another scope and awaits database I/O (`server/Infrastructure/Data/WorkspaceReservationJournal.cs:183-184,200-212`). A client can read the failure independently of the event. Agent detail polls every five seconds (`client/src/api/agents.ts:583-595`).
3. For an ordinary agent without a hold, Failed is outside the live set. The queue still owns the pointed-to session. Start returns the detail immediately. Fresh and selecting different history already conflict (`server/Application/Services/AgentControlService.cs:26-27,235-246,1522-1527`). The return bypasses prompt extraction, reservation and launch handoff (`:328,356-359,590-606,936-939`), so the worker never queues this body (`AgentSessionService.cs:762-768`). The endpoint wraps that return in HTTP 200 (`server/Api/Endpoints/AgentEndpoints.cs:142-149`). The documented prompt no-op covers a **live** session (`server/Application/Dtos/AgentDtos.cs:467-477`).

## Stored evidence and history

Task `39d6fb23` recorded CP-1 at its test-only commit (`AgentSessionLaunchFailureTests.cs:1858-1861,1890-1923,1959-1969`). The prompt retry returned without throwing, failing the expected conflict assertion.

```text
CHECKPOINT CP-1 commit=6640f85376b8c6b0089b9ac0ad7acd5880783bfb build=ok filter=/*/Antiphon.Tests.Application/AgentSessionLaunchFailureTests/Standing_start_preserves_the_retry_prompt_while_failed_launch_cleanup_owns_the_session executed=1 passed=0 failed=1 skipped=0 trx=/work/worktrees/ws-12/.antiphon/checkpoints/20261204-233045-c26b/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=6640f85376b8c6b0089b9ac0ad7acd5880783bfb sourceState=clean buildSource=verified sourceMode=head
```

The window predates CARD-0311 S7. At CARD-0664 commit `32b6edabb2529fcc2551bb95fadfde605ff549a8` (2026-09-25), `AgentSessionService.cs:385,413-422` already committed before release, `AgentSessionLaunchQueue.cs:49-55,75-80,144` unregistered on completion and `AgentControlService.cs:180-181,267` already returned before reading the prompt.

S7 releases before optional diagnostics, after cleanup. Its existing test pauses the later lookup (`tests/Antiphon.Tests/Application/AgentSessionLaunchFailureTests.cs:1944-1954,1994-2024`). CARD-2584 releases in the worker's finally before task completion (`AgentSessionLaunchQueue.cs:113-121`). CARD-1892 protects uncertain Input after readiness (`AgentSessionService.cs:792-798`, `docs/session-runtime-invariants.md:27-34`). None reaches this earlier return.

CARD-2292's 2026-12-05 update records the parked attempt at `fd1856808b32d42504a5145576c43699e34ddc64`, absent from master. Review `429d6368` found a supervisor race that could persist a continuity hold and a policy retry that could omit a file change. See that tip's verification rows in `docs/superpowers/plans/2026-12-04-card-2248-standing-start-cleanup.md:44-53,63-71`. CARD-2288 tracks a crash **after** acceptance.

Production frequency and actual lost bodies are unknown. Ownership changes between liveness reads or at reservation (`AgentControlService.cs:237,272-276,603-606`) were outside this reproduction.

## Not done, noted

The card proposes a retryable 409 for prompt-bearing Start during terminal ownership, preserving cleanup order. Activation would require a server restart only. No runner rollout.
