# CARD-2865 unbound candidates

Use the [restart plan](../plans/2026-12-29-card-2865-completion-restart.md). Each candidate runs `/*/*/TaskCompletionRestartTests/Hard_stop_after_commit_recovers_one_prompt` separately. Require the missing committed caller note assertion for the indicated arguments after observed process death. Restore and require all six arguments green before the next candidate.

| ID | Change in TaskCompletionNotification.Applies | Missing note |
|---|---|---|
| PC-1 | Remove Blocked from the status pattern | Blocked with and without a profile |
| PC-2 | Remove Canceled from the status pattern | Canceled |
| PC-3 | Require a profile for Failed and Succeeded only | Unprofiled Failed and Succeeded |
