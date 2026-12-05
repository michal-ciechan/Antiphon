# CARD-2291 checkpoint owner candidate controls

These controls are pending SourceLanding Mutation. The candidate is unbound.
Use the exact witness method for each control and restore the source before
collecting its green result.

| ID | Variant | Witness method |
|---|---|---|
| PC-1 | Use launch identity as the pinned task even after a verified assignment. | `CheckpointTaskOwnershipTests/starter_pins_only_the_authoritative_assignment` |
| PC-2 | Stop after the first transient response. Exercise timeout, HTTP 500 and connection reset as separate variants. | `CheckpointTaskOwnershipTests/starter_pins_only_the_authoritative_assignment` |
| PC-3 | Admit an unbound standing session after timeouts, or fall back to the environment after an authorization denial. Exercise both variants. | `CheckpointTaskOwnershipTests/starter_pins_only_the_authoritative_assignment` |
| PC-4 | Admit the pinned terminal owner without checking its liveness. | `CheckpointTaskOwnershipTests/starter_pins_only_the_authoritative_assignment` |
| PC-5 | Resolve the current assignment again in the detached executor. | `CheckpointTaskOwnershipTests/owner_token_is_used_only_in_the_http_header` |
| PC-6 | Send the ambient launch owner in a manifest lease acquire. | `BuildSlotClientTests/lease_posts_the_pinned_manifest_owner` |
