# CARD-2893 GitHub issue creation

Base `8664a49c23e7130746303f47baae7f581daf6d09`. The invariant is one GitHub issue per card across interrupted and overlapping explicit syncs. Use GitHub's existing card GUID marker. All GitHub traffic in verification goes to an in-process fake.

## Verification design

- V-1 covers a failed link save followed by a capped list or a 502 on page 2. Verify one remote issue before and after the failed listing, one suppression notice, and relinking on the next complete run. CP-1 is the pre-fix witness.
- V-2 covers fresh exports on an incomplete run and recovery on the next complete run.
- V-3 covers a pending create, recovery of a marked closed issue, and fail-closed behavior while the marker is missing or lookup fails.
- V-4 covers a global sync overlapping the board button on the same board.
- R-1 covers YAML activation, existing orphan markers, linked-issue state and comments, and the read-only tick.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Environment |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Server.TrackerSync.Tests` | pre-fix | `/*/*/TrackerBidirectionalSyncTests/An_incomplete_list_does_not_create_a_second_issue_after_a_lost_link_save` | V-1 | 2 assertion failures on duplicate issue | 2 | 8 | TUNIT_DISABLE_JSON_REPORT=true |
