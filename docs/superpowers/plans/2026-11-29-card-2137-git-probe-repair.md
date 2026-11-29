# CARD-2137 Git probe round 1 repair

Cached misses serve discovery and readiness. Custody and mutation prerequisites require fresh Git answers. Refresh must supersede any earlier in-flight miss for the same filesystem path.

Windows rows each use a clean detached checkout, a separate output removed with that checkout, one host lease, and a 45-minute row timeout. Validate green receipts against the exact source SHA and Windows host, and retain red assertions and raw receipts as ignored evidence.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | refresh witnesses | `tests/Antiphon.Tests -> bin-c2137-CP-1/` | refresh-red | `/*/*/GitWorkspaceRepositoryProbeTests/C2137_*` | Late probe and alias invalidation, case-distinct paths | Two intended failures and one case-distinct pass | 3 | 9 |
