# CARD-2126 round-one retention repair

Reviewed source `10acf593b84321761aa15ae84f86b30c26ac9910`. Round one review `2921d4a1`.

## Verification design

All destructive test cases use private fixture directories. CP-1 qualifies the options binder,
the scheduled request mode and the runner disposition on the same fixture. Run its pre-fix case
first, then rerun it after changing the shipped configuration.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | tests/Antiphon.Tests -> bin-c2126-r1-s1/ | shipped-sweep | /*/*/C1677TempSweepServerTests/Shipped_temp_sweep_previews_then_explicit_execute_removes_only_eligible_files | R1 | all listed, 0 failed | 1 | 12 | true |
