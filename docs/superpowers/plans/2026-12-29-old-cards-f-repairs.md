# Startup, temp rollout and parked attention repairs

Baseline `d065151830e76bff03f3b4fcdb759e2fafb8578a`. The [investigation](../../investigations/2026-12-28-old-cards-f.md) records the original observations.

- V-1 proves PostgreSQL accepts the rewritten connection and honors JIT suppression when a short switch takes `--` as its argument. It also covers the fail-safe for an unrecognized switch.
- V-2 proves the deploy wrapper refuses invalid saved temp settings before any drain mutation or cache seed.
- V-3 proves the server counts Critical parked rows beyond the loaded page and the client uses that count in both existing badges.
- R-1 runs the named integration classes, the matched impact rows and the brief's guard batch. The Unit lane runs in nightly and rc. No full-assembly run is planned, and no affected invariant needs an unbounded class selection.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | Red | tests/Antiphon.Tests | postgres | `/*/*/PostgresJitPolicyTests/option_argument_that_looks_like_a_terminator_keeps_startup_working` | V-1 | PostgreSQL startup and JIT policy | 2 | 5 | |
| CP-2 | Red | tests/Antiphon.Tests | postgres | `/*/*/PostgresJitPolicyTestsSetup/suppress_leaves_unrecognized_switches_unchanged` | V-1 | Preserve unrecognized switches | 1 | 1 | |
