# CARD-2248 standing Start during failed launch cleanup

Base `9187b163ad460880cb72ba5b93b95f4c77e39376`. Restart designation is server.

The interactive launch queue owns the session until workspace cleanup settles. A Start carrying a nonblank prompt or policy refresh note, explicitly resuming a conversation, or requesting Retry after repair must receive a retryable conflict if it encounters ownership of the terminal session. The caller can submit the same request after the registration is released. The error path does not accept a generation or write a queue message. Preserve idempotent Start for live sessions and ordinary Start without launch input or explicit recovery intent.

### Ordinary verification

| ID | Acceptance | Evidence |
|---|---|---|
| V-1 | With a real failed launch committed and its PostgreSQL workspace release paused, Start with a prompt or policy refresh note, explicit same-conversation Resume, and Retry after repair must return 409 `standing_start_cleanup_pending` without changing the generation or queuing/typing input. | CP-1 reproduces the false success before the fix. CP-2 exercises the conflicts after the fix. |
| V-2 | Cleanup kills and disposes the failed generation, then releases its workspace reservation and launch registration. Resubmitting the same request advances the generation and yields exactly one complete multiline `UserPrompt` in its transcript. | CP-2 |
| V-3 | The existing interactive launch and readiness-enrichment retry behavior still passes. | CP-2 |
| R-1 | Trace the public Start endpoint and its error mapping, including same-conversation Resume, Retry continuity, Fresh, and direct recovery siblings. Check both launch ownership decisions in the interactive Start path. | Source inspection |
| R-2 | Check platform-dependent launch branches. | The change is to shared launch admission before any provider or OS-specific process launch. |

### Performance budget

The witness reuses the launch failure class and its shared PostgreSQL fixture. A barrier in the existing journal write holds just the failed release, with a `finally` that releases it and joins the launch queue. The 10-second test budget matches the adjacent readiness retry witness. Estimates include the checkpoint build and are provisional, using the CARD-0311 S7 class budget as the reference. Checkpoint receipts record actual build, test and slot time. The whole Unit lane is nightly/rc.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | Witness | `tests/Antiphon.Tests -> bin-c2248-witness-repair/` | standing-start-red | `/*/Antiphon.Tests.Application/AgentSessionLaunchFailureTests/Standing_start_preserves_the_retry_prompt_while_failed_launch_cleanup_owns_the_session` | V-1 | one failure at the expected conflict assertion on the test-only commit | 1 | 11 |
| CP-2 | Fix | `tests/Antiphon.Tests -> bin-c2248-fix/` | standing-start-green | `/*/Antiphon.Tests.Application/AgentSessionLaunchFailureTests/*` | V-1, V-2, V-3 | direct class, 0 failed | 86 | 13 |

### Pending positive control

PC-1, pending SourceLanding Mutation. Restore the idempotent return for prompt-bearing requests in the early terminal-owner check. The exact CP-1 method must fail because Start completes successfully while cleanup still owns the session. Restore the guard and require that same method to pass. This plan is unbound to a landed SHA.
