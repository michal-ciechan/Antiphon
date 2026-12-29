# CARD-2862 delegate parity positive controls

Unbound candidates for the [follow-up plan](../plans/2026-12-29-card-2862-delegate-parity.md).
SourceLanding Mutation records the expected red, restores the edited source and
runs the identical method filter green. The test must execute in each variant.

| Control | Mutation | Project | Method filter | Expected red |
|---|---|---|---|---|
| PC-4 | Omit both task and session IDs from the checkpoint binding classifier. | tests/Antiphon.Tests.Checkpoints | `/*/*/ProcessDriverTests/C0825_checkpoint_children_strip_inherited_runner_configuration` | The build environment still contains the two IDs. |
| PC-5 | Let the diagnostic sink exception escape before launching the child. | tests/Antiphon.Tests.Scripts | `/*/*/BuildSlotScriptTests/C2862_failed_diagnostic_preserves_the_child_exit` | The full and disposed variants return 1 instead of 23. The closed-descriptor variant fails the no-throw assertion. |
| PC-6 | Restore the type-only A2A warning. | tests/Antiphon.SessionRunner.Tests | `/*/*/GrokA2AEndpointTests/An_exception_stores_failed_and_allows_the_next_turn` | All four arguments lose the exception message assertion. |
| PC-7 | Remove the prompt redaction from the message field. | tests/Antiphon.SessionRunner.Tests | `/*/*/GrokA2AEndpointTests/An_exception_stores_failed_and_allows_the_next_turn` | The routing argument fails the synthetic prompt absence assertion. |
