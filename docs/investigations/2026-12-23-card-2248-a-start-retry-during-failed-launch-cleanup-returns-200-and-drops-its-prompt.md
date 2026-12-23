# CARD-2248 — A Start retry during failed launch cleanup returns 200 and drops its prompt

**Confirmed on master `838c22611bcf65b7258976dfaf32d1e3f9c90ea4`.** An ordinary cardless Start can see a committed failure and return the old agent details without accepting the prompt. The server retains no copy of that retry. The Antiphon card has no terminal verdict. Its only revision is the 2026-12-23 Investigate move.

## How the retry disappears

1. The singleton launch queue registers the session before the worker runs (`server/Composition/AntiphonComposition.cs:994`, `server/Application/Services/AgentSessionLaunchQueue.cs:55-69,204-207`). On readiness failure the worker preserves the agent's session pointer, marks both rows Failed and commits. It then awaits workspace release before unregistering or publishing AgentChanged (`server/Application/Services/AgentSessionService.cs:467-474,501-504,537-551,976-993`).
2. Release uses another scope and awaits database I/O (`server/Infrastructure/Data/WorkspaceReservationJournal.cs:183-184,200-212`). A client can read the failure independently of the event. Agent detail polls every five seconds (`client/src/api/agents.ts:583-595`).
3. For an ordinary agent without a hold, Failed is outside the live set. The queue still owns the pointed-to session. Start returns the detail immediately. Fresh and selecting different history already conflict (`server/Application/Services/AgentControlService.cs:26-27,235-246,1522-1527`). The return bypasses prompt extraction, reservation and launch handoff (`:328,356-359,590-606,936-939`), so the worker never queues this body (`AgentSessionService.cs:762-768`). The endpoint wraps that return in HTTP 200 (`server/Api/Endpoints/AgentEndpoints.cs:142-149`). The documented prompt no-op covers a **live** session (`server/Application/Dtos/AgentDtos.cs:467-477`).

## Stored evidence and history

Task `39d6fb23` recorded the following failure. At its test-only commit, `tests/Antiphon.Tests/Application/AgentSessionLaunchFailureTests.cs:1890-1923,1959-1969` paused PostgreSQL's reservation update. Another context saw Failed and an active reservation. The queue still owned the generation. The first prompt-bearing retry returned without throwing. Execution stopped there, before the later transcript assertions.

```text
CHECKPOINT CP-1 commit=6640f85376b8c6b0089b9ac0ad7acd5880783bfb build=ok filter=/*/Antiphon.Tests.Application/AgentSessionLaunchFailureTests/Standing_start_preserves_the_retry_prompt_while_failed_launch_cleanup_owns_the_session executed=1 passed=0 failed=1 skipped=0 trx=/work/worktrees/ws-12/.antiphon/checkpoints/20261204-233045-c26b/rows/CP-1/run.trx slot=granted waited=0s dirty=0 source=6640f85376b8c6b0089b9ac0ad7acd5880783bfb sourceState=clean buildSource=verified sourceMode=head
```

The window predates CARD-0311 S7. At CARD-0664 commit `32b6edabb2529fcc2551bb95fadfde605ff549a8` (2026-09-25), `AgentSessionService.cs:385,413-422` already committed before release, `AgentSessionLaunchQueue.cs:49-55,75-80,144` unregistered on completion and `AgentControlService.cs:180-181,267` already returned before reading the prompt.

S7 releases before optional diagnostics, after cleanup. Its existing test pauses the later lookup (`tests/Antiphon.Tests/Application/AgentSessionLaunchFailureTests.cs:1944-1954,1994-2024`). CARD-2584 releases in the worker's finally before task completion (`AgentSessionLaunchQueue.cs:113-121`). CARD-1892 protects uncertain Input after readiness (`docs/session-runtime-invariants.md:27-34`). None reaches this earlier return.

CARD-2292's 2026-12-05 update records the parked attempt at `fd1856808b32d42504a5145576c43699e34ddc64`, absent from master. Review `429d6368` found a supervisor race that persisted a continuity hold and a policy retry that could omit a file change. CARD-2288 separately tracks a crash **after** acceptance. Production frequency and actual lost bodies are unknown.

## Not done, noted

The card proposes a retryable 409 for prompt-bearing Start during terminal ownership, preserving cleanup order. Activation would require a server restart only. No runner rollout.
