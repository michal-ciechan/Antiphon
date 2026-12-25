# CARD-2291 checkpoint owner candidate controls

These controls are pending SourceLanding Mutation. The candidate is unbound.
Use the exact witness method for each control and restore the source before
collecting its green result.

| ID | Variant | Witness method |
|---|---|---|
| PC-1 | Use launch identity as the pinned task even after a verified assignment. | `CheckpointTaskOwnershipTests/starter_pins_only_the_authoritative_assignment` |
| PC-2 | Stop after the first transient response. Exercise timeout, HTTP 500 and connection reset as separate variants. | `CheckpointTaskOwnershipTests/starter_pins_only_the_authoritative_assignment` |
| PC-3 | Admit an unbound standing session after timeouts, or fall back to the environment after an authorization denial. Exercise both variants. | `CheckpointTaskOwnershipTests/starter_pins_only_the_authoritative_assignment` |
| PC-4 | Admit a credential after its assignment is authoritatively ended. | `CheckpointTaskOwnershipTests/starter_pins_only_the_authoritative_assignment` |
| PC-5 | Allow the executor to adopt the successor task or newer attempt. Exercise both variants. | `CheckpointTaskOwnershipTests/executor_stops_when_its_pinned_assignment_is_replaced` |
| PC-6 | Send the ambient launch owner in a manifest lease acquire. | `BuildSlotClientTests/lease_posts_the_pinned_manifest_owner` |
| PC-7 | Allow a caller-supplied task or session selector to determine the response. | `AgentTaskAssignmentEndpointTests/Another_tasks_credential_cannot_select_the_target_assignment` |
| PC-8 | Treat an unrecognized delegation credential as a harmless unassigned session. | `AgentTaskAssignmentEndpointTests/Forged_task_credential_is_refused` |
