# Why the CARD-0277 S1 lane-category failure escaped verification

The S1 Review and Merge each ran only `HostedPumpCancellationGuardTests` under the November 30 minimal-testing policy. The sibling `TestLaneCategoryGuardTests`, which reads source from several test projects, was outside both selections. Code task `ea836779` found the failure on master at `19884028b91f4657d8a293c1437e8321db148484`.

The lane census interpreted the raw string's `public sealed class TelegramChannelAdapter` as a class in the test assembly. Its scan continued past the end of the string and attributed a later `[Test]` to that apparent class, which had no lane attribute. The fixture now interpolates its declaration so the source census sees the real test class and the pump guard receives the same historical snippet, including the catch at line 16.

## Verification design

V-1 checks the Unit xor Integration invariant on the pinned base and repaired commit. V-2 checks the ten pump cases, including the historical exit and the repository scan's zero unexplained exits and eight matched allowances. V-3 checks Git fixture cleanup in the same source tree. R-1 compares the reconstructed fixture before and after interpolation for byte equality.

These portable rows exercise three test classes in two owning assemblies. The lane census needs the larger `Antiphon.Tests` build. The two invariant-project rows share one build. The estimated green run costs 14 minutes before slot waits, with no full-assembly selections.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1 | `tests/Antiphon.Tests -> bin-ec388027-lane/` | lane-category | `/*/Antiphon.Tests.Invariants/TestLaneCategoryGuardTests/every_test_class_is_tagged_unit_xor_integration` | V-1 | 1 passed, 0 failed/skipped | 1 | 8 |
| CP-2 | S1 | `tests/Antiphon.Tests.Invariants -> bin-ec388027-pump/` | hosted-pump | `/*/Antiphon.Tests.Invariants/HostedPumpCancellationGuardTests/*` | V-2 | 10 passed, 0 failed/skipped | 10 | 4 |
| CP-3 | S1 | `CP-2` | fixture-cleanup | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | V-3 | 1 passed, 0 failed/skipped | 1 | 2 |
