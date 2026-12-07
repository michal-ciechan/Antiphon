# RC 24 pre-cut gate

Tested 9926fff57e7506560174c212436e07b1883a3115. PIN-NOT-READY invariant failures and transcript-index downgrade failures.

Evidence directory `/work/test-evidence/task-c9ce42d7`. The scratch checkout used `core.autocrlf=true`. `AGENTS.md` was 24,129 bytes, under the 24,576-byte cap. Removed /work/test-evidence/task-c9ce42d7/crlf. Freed 20946575360 bytes of allocated blocks, excluding objects linked outside the clone.

The range from the RC 23 pin contains 196 commits. Areas include review engine and client UI layers, card question flows, persistence ownership ports, transcript seek and index migration, capability and delegate custody, API 404 handling, fixture teardown, checkpoint tooling and the three RC 23 repairs. The full oneline range is in `rc23-to-pin.log`.

## Failures and LF classification

- Legacy exclusion digest. Commit 174a0800121323d75725f2219d845299e8c7db4b added the CARD-2125 Linux exclusion for `OperatorTokenFileTests.Windows_credential_reader_requires_a_fixed_local_volume`. The legacy canonicalizer includes that row. The policy hash was resealed, but the legacy digest stayed at `1ced02ec0f68a90b158d4e5360ccf79bbb180b4cce7abb8d4485cac0d5adb0a7` while the tests computed `e98768aee4ba1fd790dd50640b2f4e906549d9435e036526054a1ad66538d207`.
- Transcript plan selections. The two guards report the same ten unresolved filters, CP-3 through CP-12, from the plan at `docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md`.
- Derived impact index. The checked-in `tests/derived-impact-index.json` differs from the builder output in the invariant assertion.
- Transcript migration. Eight of 16 cases failed on LF. Seven failed applied-ledger assertions and one failed catalog equality after downgrading. The tests hard-code `20261207020000_AddReviewRunConfigBundles`, while the fixture clones the immediate predecessor, now `20261207024951_AddReviewPromptChangeRequests`. Downgrading to the hard-coded ID also rolls back that intervening review migration.

- general — `/*/Antiphon.Tests.Invariants/NativeLinuxPolicyWitnessMutationTests/Shipped_legacy_digest_is_pinned_across_checkout_line_endings`. LF evidence `/work/test-evidence/task-c9ce42d7/LF/RC24-LF-01`.
- general — `/*/Antiphon.Tests.Invariants/NativeLinuxPolicyWitnessMutationTests/New_exclusion_without_marker_fails`. LF evidence `/work/test-evidence/task-c9ce42d7/LF/RC24-LF-02`.
- general — `/*/Antiphon.Tests.Invariants/NativeLinuxPolicyWitnessMutationTests/Lookalike_attribute_identity_is_rejected`. LF evidence `/work/test-evidence/task-c9ce42d7/LF/RC24-LF-03`.
- general — `/*/Antiphon.Tests.Invariants/NativeLinuxPolicyWitnessMutationTests/Marker_pin_and_origin_are_enforced`. LF evidence `/work/test-evidence/task-c9ce42d7/LF/RC24-LF-04`.
- general — `/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/Plan_checkpoint_rows_select_declared_test_classes_or_are_retired`. LF evidence `/work/test-evidence/task-c9ce42d7/C/RC24-05`.
- general — `/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/C2082_Repository_readers_belong_to_the_invariant_namespace`. LF evidence `/work/test-evidence/task-c9ce42d7/C/RC24-06`.
- general — `/*/Antiphon.Tests.Invariants/DerivedImpactIndexInvariantTests/committed_index_matches_the_builder`. LF evidence `/work/test-evidence/task-c9ce42d7/LF/RC24-LF-07`. TUnit console and direct raw TRX inspection both record 1 executed and 1 failed at the same committed-index equality assertion. The checkpoint parser refused the 17,742,494-byte TRX at its 16 MiB XML limit. The exact log and unbounded-local-trx-summary.log are retained.
- general — `/*/Antiphon.TestSupport.Invariants/NativeLinuxPolicyWitnessTests/Policy_rows_require_pinned_attribute`. LF evidence `/work/test-evidence/task-c9ce42d7/LF/RC24-LF-08`.
- Part C RC24-05 — PlanCheckpointClassSelectionGuardTests, exit 1. Evidence `/work/test-evidence/task-c9ce42d7/C/RC24-05`.
- Part C RC24-06 — PlanCheckpointClassSelectionGuardTests.C2082_Repository_readers_belong_to_the_invariant_namespace, exit 1. Evidence `/work/test-evidence/task-c9ce42d7/C/RC24-06`.
- Part C RC24-16 — EffectiveTranscriptTimestampMigrationTests, exit 1. Evidence `/work/test-evidence/task-c9ce42d7/C/RC24-16`.

## Part A

- npm-ci — exit 0.
- npm-build — exit 0.
- npm-lint — exit 0.
- solution — exit 0, 3033 Warning(s).

## Part B

17/17 chunks and 637/637 planned cases. 628 passed, 9 failed, 0 skipped. Exact executed UID roster matched for 17/17 chunks.

| Suite | Chunk | Planned | Executed | Passed | Failed | Skipped | Exit |
|---|---|---:|---:|---:|---:|---:|---:|
| antiphon | invariant-invariant-all-group-1 | 266 | 266 | 259 | 7 | 0 | 2 |
| antiphon | invariant-invariant-all-group-2 | 44 | 44 | 43 | 1 | 0 | 2 |
| antiphon | invariant-invariant-all-group-3 | 4 | 4 | 3 | 1 | 0 | 2 |
| antiphon | invariant-invariant-all-profile-47 | 1 | 1 | 1 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-48 | 5 | 5 | 5 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-49 | 6 | 6 | 6 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-50 | 13 | 13 | 13 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-51 | 3 | 3 | 3 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-52 | 1 | 1 | 1 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-53 | 1 | 1 | 1 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-54 | 1 | 1 | 1 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-55 | 1 | 1 | 1 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-56 | 1 | 1 | 1 | 0 | 0 | 0 |
| antiphon | invariant-invariant-all-profile-57 | 1 | 1 | 1 | 0 | 0 | 0 |
| invariants | invariant-invariant-all-group-1 | 234 | 234 | 234 | 0 | 0 | 0 |
| invariants | invariant-invariant-all-group-2 | 41 | 41 | 41 | 0 | 0 | 0 |
| invariants | invariant-invariant-all-group-3 | 14 | 14 | 14 | 0 | 0 | 0 |

## Part C

16/16 rows. 107 executed, 96 passed, 11 failed, 0 skipped.

| Row | Exact selection | Executed | Passed | Failed | Skipped | Exit |
|---|---|---:|---:|---:|---:|---:|
| RC24-05 | PlanCheckpointClassSelectionGuardTests | 6 | 4 | 2 | 0 | 1 |
| RC24-06 | PlanCheckpointClassSelectionGuardTests.C2082_Repository_readers_belong_to_the_invariant_namespace | 1 | 0 | 1 | 0 | 1 |
| RC24-16 | EffectiveTranscriptTimestampMigrationTests | 16 | 8 | 8 | 0 | 1 |
| RC24-01 | PhoneHomeTaskDispatchProjectionTests | 18 | 18 | 0 | 0 | 0 |
| RC24-02 | ReviewCliFailureWorkflowTests | 3 | 3 | 0 | 0 | 0 |
| RC24-03 | ReviewOutboxSchemaTests | 6 | 6 | 0 | 0 | 0 |
| RC24-04 | ReleaseGatePlatformTests | 9 | 9 | 0 | 0 | 0 |
| RC24-07 | TestLaneCategoryGuardTests | 2 | 2 | 0 | 0 | 0 |
| RC24-08 | TestFixtureCleanupGuardTests | 1 | 1 | 0 | 0 | 0 |
| RC24-09 | LiveFixtureTextTests | 9 | 9 | 0 | 0 | 0 |
| RC24-10 | HostedPumpCancellationGuardTests | 10 | 10 | 0 | 0 | 0 |
| RC24-11 | C590BridgeCaptureTests | 2 | 2 | 0 | 0 | 0 |
| RC24-12 | WholeMigrationHistoryTests | 4 | 4 | 0 | 0 | 0 |
| RC24-13 | BaselineEquivalenceTests | 6 | 6 | 0 | 0 | 0 |
| RC24-14 | LegacyMigrationChainTests | 11 | 11 | 0 | 0 | 0 |
| RC24-15 | MigrationWindowGuardTests | 3 | 3 | 0 | 0 | 0 |

## Full failure output

### antiphon/invariant-invariant-all-group-1

~~~~text
failed Shipped_legacy_digest_is_pinned_across_checkout_line_endings(␊) (171ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: NativeLinuxWindowsReasonAudit.Sha256Utf8(legacy.Payload)
      should be
  "1ced02ec0f68a90b158d4e5360ccf79bbb180b4cce7abb8d4485cac0d5adb0a7"
      but was
  "e98768aee4ba1fd790dd50640b2f4e906549d9435e036526054a1ad66538d207"
      difference
  Difference     |  |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |         |
                 | \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/       \|/
  Index          | 0    1    2    3    4    5    6    7    8    9    10   11   12   13   14   15   16   17   18   19   20   ...
  Expected Value | 1    c    e    d    0    2    e    c    0    f    6    8    a    9    0    b    1    5    8    d    4    ...
  Actual Value   | e    9    8    7    6    8    a    e    e    4    b    a    1    f    d    7    9    0    d    d    5    ...
  Expected Code  | 49   99   101  100  48   50   101  99   48   102  54   56   97   57   48   98   49   53   56   100  52   ...
  Actual Code    | 101  57   56   55   54   56   97   101  101  52   98   97   49   102  100  55   57   48   100  100  53   ...

  Difference     |       |    |    |    |    |    |    |    |    |    |         |    |    |    |    |    |    |         |    |
                 |      \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/       \|/  \|/  \|/  \|/  \|/  \|/  \|/       \|/  \|/
  Index          | ...  20   21   22   23   24   25   26   27   28   29   30   31   32   33   34   35   36   37   38   39   40   ...
  Expected Value | ...  4    e    5    3    6    0    c    c    f    7    9    b    b    b    1    8    0    b    4    c    c    ...
  Actual Value   | ...  5    0    6    4    0    b    2    f    4    e    9    0    6    5    4    9    d    9    4    3    5    ...
  Expected Code  | ...  52   101  53   51   54   48   99   99   102  55   57   98   98   98   49   56   48   98   52   99   99   ...
  Actual Code    | ...  53   48   54   52   48   98   50   102  52   101  57   48   54   53   52   57   100  57   52   51   53   ...

  Difference     |       |    |    |    |    |    |    |    |    |    |    |         |    |    |         |    |    |    |    |
                 |      \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/       \|/  \|/  \|/       \|/  \|/  \|/  \|/  \|/
  Index          | ...  42   43   44   45   46   47   48   49   50   51   52   53   54   55   56   57   58   59   60   61   62   ...
  Expected Value | ...  7    a    b    b    8    d    4    4    8    5    c    a    c    0    d    5    a    d    b    0    a    ...
  Actual Value   | ...  0    3    6    5    2    6    0    5    4    a    1    a    d    6    6    5    3    8    d    2    0    ...
  Expected Code  | ...  55   97   98   98   56   100  52   52   56   53   99   97   99   48   100  53   97   100  98   48   97   ...
  Actual Code    | ...  48   51   54   53   50   54   48   53   52   97   49   97   100  54   54   53   51   56   100  50   48   ...
    at Antiphon.Tests.Invariants.NativeLinuxPolicyWitnessMutationTests.Shipped_legacy_digest_is_pinned_across_checkout_line_endings(String lineEnding) in /work/test-evidence/task-c9ce42d7/crlf/tests/Antiphon.Tests/Invariants/NativeLinuxPolicyWitnessMutationTests.cs:43
    at InvokeStub_NativeLinuxPolicyWitnessMutationTests.Shipped_legacy_digest_is_pinned_across_checkout_line_endings(Object, Span`1)
    at System.Reflection.MethodBaseInvoker.InvokeWithOneArg(Object obj, BindingFlags invokeAttr, Binder binder, Object[] parameters, CultureInfo culture)
    --- End of stack trace from previous location ---
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
failed Shipped_legacy_digest_is_pinned_across_checkout_line_endings(␍␊) (174ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: NativeLinuxWindowsReasonAudit.Sha256Utf8(legacy.Payload)
      should be
  "1ced02ec0f68a90b158d4e5360ccf79bbb180b4cce7abb8d4485cac0d5adb0a7"
      but was
  "e98768aee4ba1fd790dd50640b2f4e906549d9435e036526054a1ad66538d207"
      difference
  Difference     |  |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |         |
                 | \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/       \|/
  Index          | 0    1    2    3    4    5    6    7    8    9    10   11   12   13   14   15   16   17   18   19   20   ...
  Expected Value | 1    c    e    d    0    2    e    c    0    f    6    8    a    9    0    b    1    5    8    d    4    ...
  Actual Value   | e    9    8    7    6    8    a    e    e    4    b    a    1    f    d    7    9    0    d    d    5    ...
  Expected Code  | 49   99   101  100  48   50   101  99   48   102  54   56   97   57   48   98   49   53   56   100  52   ...
  Actual Code    | 101  57   56   55   54   56   97   101  101  52   98   97   49   102  100  55   57   48   100  100  53   ...

  Difference     |       |    |    |    |    |    |    |    |    |    |         |    |    |    |    |    |    |         |    |
                 |      \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/       \|/  \|/  \|/  \|/  \|/  \|/  \|/       \|/  \|/
  Index          | ...  20   21   22   23   24   25   26   27   28   29   30   31   32   33   34   35   36   37   38   39   40   ...
  Expected Value | ...  4    e    5    3    6    0    c    c    f    7    9    b    b    b    1    8    0    b    4    c    c    ...
  Actual Value   | ...  5    0    6    4    0    b    2    f    4    e    9    0    6    5    4    9    d    9    4    3    5    ...
  Expected Code  | ...  52   101  53   51   54   48   99   99   102  55   57   98   98   98   49   56   48   98   52   99   99   ...
  Actual Code    | ...  53   48   54   52   48   98   50   102  52   101  57   48   54   53   52   57   100  57   52   51   53   ...

  Difference     |       |    |    |    |    |    |    |    |    |    |    |         |    |    |         |    |    |    |    |
                 |      \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/       \|/  \|/  \|/       \|/  \|/  \|/  \|/  \|/
  Index          | ...  42   43   44   45   46   47   48   49   50   51   52   53   54   55   56   57   58   59   60   61   62   ...
  Expected Value | ...  7    a    b    b    8    d    4    4    8    5    c    a    c    0    d    5    a    d    b    0    a    ...
  Actual Value   | ...  0    3    6    5    2    6    0    5    4    a    1    a    d    6    6    5    3    8    d    2    0    ...
  Expected Code  | ...  55   97   98   98   56   100  52   52   56   53   99   97   99   48   100  53   97   100  98   48   97   ...
  Actual Code    | ...  48   51   54   53   50   54   48   53   52   97   49   97   100  54   54   53   51   56   100  50   48   ...
    at Antiphon.Tests.Invariants.NativeLinuxPolicyWitnessMutationTests.Shipped_legacy_digest_is_pinned_across_checkout_line_endings(String lineEnding) in /work/test-evidence/task-c9ce42d7/crlf/tests/Antiphon.Tests/Invariants/NativeLinuxPolicyWitnessMutationTests.cs:43
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeDirectByRefWithFewArgs(Object obj, Span`1 copyOfArgs, BindingFlags invokeAttr)
    --- End of stack trace from previous location ---
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
failed New_exclusion_without_marker_fails (10s 069ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: report.Diagnostics.Any(item => item.Code == code && (fragment.Length == 0 || item.ToString().Contains(fragment, StringComparison.Ordinal)))
      should be
  False
      but was
  True

  Additional Info:
      legacy-digest-mismatch suite=antiphon row= concrete= declaring= signature= e98768aee4ba1fd790dd50640b2f4e906549d9435e036526054a1ad66538d207
  missing-marker suite=antiphon row=UngatedNew concrete=UngatedNew declaring=UngatedNew signature=Run()
    at Antiphon.Tests.Invariants.NativeLinuxPolicyWitnessMutationTests.Lacks(InspectionReport report, String code, String fragment) in /work/test-evidence/task-c9ce42d7/crlf/tests/Antiphon.Tests/Invariants/NativeLinuxPolicyWitnessMutationTests.cs:584
    at Antiphon.Tests.Invariants.NativeLinuxPolicyWitnessMutationTests.New_exclusion_without_marker_fails() in /work/test-evidence/task-c9ce42d7/crlf/tests/Antiphon.Tests/Invariants/NativeLinuxPolicyWitnessMutationTests.cs:170
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
    --- End of stack trace from previous location ---
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
failed Lookalike_attribute_identity_is_rejected (10s 262ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: real.Success
      should be
  True
      but was
  False

  Additional Info:
      legacy-digest-mismatch suite=antiphon row= concrete= declaring= signature= e98768aee4ba1fd790dd50640b2f4e906549d9435e036526054a1ad66538d207
    at Antiphon.Tests.Invariants.NativeLinuxPolicyWitnessMutationTests.Lookalike_attribute_identity_is_rejected() in /work/test-evidence/task-c9ce42d7/crlf/tests/Antiphon.Tests/Invariants/NativeLinuxPolicyWitnessMutationTests.cs:130
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
    --- End of stack trace from previous location ---
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
failed Marker_pin_and_origin_are_enforced (10s 334ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: matched.Success
      should be
  True
      but was
  False

  Additional Info:
      legacy-digest-mismatch suite=antiphon row= concrete= declaring= signature= e98768aee4ba1fd790dd50640b2f4e906549d9435e036526054a1ad66538d207
    at Antiphon.Tests.Invariants.NativeLinuxPolicyWitnessMutationTests.Marker_pin_and_origin_are_enforced() in /work/test-evidence/task-c9ce42d7/crlf/tests/Antiphon.Tests/Invariants/NativeLinuxPolicyWitnessMutationTests.cs:271
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
    --- End of stack trace from previous location ---
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
failed Plan_checkpoint_rows_select_declared_test_classes_or_are_retired (35s 699ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: audit.Unresolved
      should be empty but had
  10
      items and was
  ["docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-3 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-4 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-5 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-6 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-7 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-8 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-9 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-10 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-11 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-12 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)"]

  Additional Info:
      plan checkpoint rows select classes that are not declared under tests/. Repair the row's filter, or list the row in tests/checkpoint-retired-selections.json (plan path -> CP id -> operand) when the row is historical:
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-3 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-4 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-5 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-6 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-7 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-8 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-9 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-10 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-11 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-12 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)
    at Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests.Plan_checkpoint_rows_select_declared_test_classes_or_are_retired() in /work/test-evidence/task-c9ce42d7/crlf/tests/Antiphon.Tests/Invariants/PlanCheckpointClassSelectionGuardTests.cs:231
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
    --- End of stack trace from previous location ---
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
  Standard output
    plans=938 rows=7253 checked=13936 retired=694 skipped=135 unresolved=10 unusedRetirements=0

failed C2082_Repository_readers_belong_to_the_invariant_namespace (38s 554ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: classAudit.Unresolved
      should be empty but had
  10
      items and was
  ["docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-3 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-4 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-5 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-6 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-7 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-8 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-9 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-10 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-11 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-12 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)"]

  Additional Info:
      docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-3 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-4 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-5 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-6 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-7 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-8 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-9 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-10 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-11 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-12 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)
    at Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests.C2082_Repository_readers_belong_to_the_invariant_namespace() in /work/test-evidence/task-c9ce42d7/crlf/tests/Antiphon.Tests/Invariants/PlanCheckpointClassSelectionGuardTests.cs:106
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
    --- End of stack trace from previous location ---
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
~~~~

### antiphon/invariant-invariant-all-group-2

~~~~text
failed committed_index_matches_the_builder (30s 911ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: committed
~~~~

Full original assertion output is in [the retained run log](/work/test-evidence/task-c9ce42d7/B/antiphon-invariant-invariant-all-group-2/run.log).

### antiphon/invariant-invariant-all-group-3

~~~~text
failed Policy_rows_require_pinned_attribute (4s 611ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: report.Success
      should be
  True
      but was
  False

  Additional Info:
      legacy-digest-mismatch suite=antiphon row= concrete= declaring= signature= e98768aee4ba1fd790dd50640b2f4e906549d9435e036526054a1ad66538d207
    at Antiphon.TestSupport.Invariants.NativeLinuxPolicyWitnessTests.Policy_rows_require_pinned_attribute() in /work/test-evidence/task-c9ce42d7/crlf/tests/Shared/NativeLinuxPolicyWitnessTests.cs:16
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
    --- End of stack trace from previous location ---
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
~~~~

### RC24-05

~~~~text
failed Plan_checkpoint_rows_select_declared_test_classes_or_are_retired (12s 512ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: audit.Unresolved
      should be empty but had
  10
      items and was
  ["docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-3 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-4 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-5 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-6 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-7 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-8 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-9 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-10 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-11 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-12 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)"]

  Additional Info:
      plan checkpoint rows select classes that are not declared under tests/. Repair the row's filter, or list the row in tests/checkpoint-retired-selections.json (plan path -> CP id -> operand) when the row is historical:
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-3 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-4 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-5 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-6 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-7 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-8 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-9 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-10 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-11 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-12 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)
    at Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests.Plan_checkpoint_rows_select_declared_test_classes_or_are_retired() in /work/worktrees/ws-06-d4/tests/Antiphon.Tests/Invariants/PlanCheckpointClassSelectionGuardTests.cs:231
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
    --- End of stack trace from previous location ---
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
  Standard output
    ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests.1.1.Plan_checkpoint_rows_select_declared_test_classes_or_are_retired.1.1.0
    plans=938 rows=7253 checked=13936 retired=694 skipped=135 unresolved=10 unusedRetirements=0

failed C2082_Repository_readers_belong_to_the_invariant_namespace (33s 481ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: classAudit.Unresolved
      should be empty but had
  10
      items and was
  ["docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-3 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-4 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-5 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-6 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-7 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-8 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-9 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-10 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-11 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-12 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)"]

  Additional Info:
      docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-3 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-4 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-5 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-6 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-7 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-8 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-9 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-10 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-11 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-12 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)
    at Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests.C2082_Repository_readers_belong_to_the_invariant_namespace() in /work/worktrees/ws-06-d4/tests/Antiphon.Tests/Invariants/PlanCheckpointClassSelectionGuardTests.cs:106
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
    --- End of stack trace from previous location ---
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
  Standard output
    ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests.1.1.C2082_Repository_readers_belong_to_the_invariant_namespace.1.1.0
~~~~

### RC24-06

~~~~text
failed C2082_Repository_readers_belong_to_the_invariant_namespace (28s 295ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: classAudit.Unresolved
      should be empty but had
  10
      items and was
  ["docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-3 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-4 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-5 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-6 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-7 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-8 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-9 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-10 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-11 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)", "docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-12 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)"]

  Additional Info:
      docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-3 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-4 IndexedTranscriptPromptSpanTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-5 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-6 TranscriptSummaryMaintenanceMigrationTests (namespace Antiphon.Migrations.Tests)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-7 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-8 DurableTranscriptSeedTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-9 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-10 DurableTranscriptIngestPreludeTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-11 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)
  docs/superpowers/plans/2026-12-06-card-0000-bound-session-transcript-lookups-plan.md CP-12 DurableTranscriptRecoveryStampTests (namespace Antiphon.Tests.Application)
    at Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests.C2082_Repository_readers_belong_to_the_invariant_namespace() in /work/worktrees/ws-06-d4/tests/Antiphon.Tests/Invariants/PlanCheckpointClassSelectionGuardTests.cs:106
    at System.RuntimeMethodHandle.InvokeMethod(Object target, Void** arguments, Signature sig, Boolean isConstructor)
    at System.Reflection.MethodBaseInvoker.InvokeWithNoArgs(Object obj, BindingFlags invokeAttr)
    --- End of stack trace from previous location ---
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
    at System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw()
    at System.Runtime.CompilerServices.TaskAwaiter.ThrowForNonSuccess(Task task)
    at System.Runtime.CompilerServices.TaskAwaiter.HandleNonSuccessAndDebuggerNotification(Task task, ConfigureAwaitOptions options)
       --- TUnit internals omitted (run with --detailed-stacktrace for full trace) ---
  Standard output
    [CARD-0204] SessionRunner__BaseUrl=http://127.0.0.1:1, Delegation__CheckInterpreterEnabled=false, Delegation__DiagnoseEnabled=false and Delegation__OutputDistillerEnabled=false for every Program boot in this assembly (inherited SessionRunner__BaseUrl='<unset>') - test hosts never launch on the production session-runner.
    [CARD-0298] Hangfire__ServerEnabled=false for every Program boot in this assembly - test hosts never start a Hangfire worker (no WMI census, no production-runner list).
    [CARD-1222] ZombieCensus__Enabled=false for every Program boot in this assembly - ZombieCensus:Enabled true off Windows fails startup validation.
    [CARD-0045] cleared inherited ANTIPHON_PTY_BACKEND='inbox' — pty tests declare their backend; the suite means the same thing whoever launched it.
    ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Invariants.PlanCheckpointClassSelectionGuardTests.1.1.C2082_Repository_readers_belong_to_the_invariant_namespace.1.1.0
~~~~

### RC24-16

~~~~text
failed Exclusive_transcript_lock_bounds_upgrade_and_allows_downgrade(True) (40s 435ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: await db.Database.GetAppliedMigrationsAsync(ct)
failed Wrong_index_identity_survives_upgrade_and_downgrade(True) (41s 732ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: await db.Database.GetAppliedMigrationsAsync(ct)
failed Wrong_index_identity_survives_upgrade_and_downgrade(False) (41s 771ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: await db.Database.GetAppliedMigrationsAsync(ct)
failed Downgrade_preserves_equivalent_replacement_at_the_reserved_name (41s 994ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: await WholeMigrationHistoryTests.CatalogAsync(db, ct)
failed Interrupted_prebuild_survives_upgrade_and_downgrade(operator_transcript_effective_time) (42s 966ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: await db.Database.GetAppliedMigrationsAsync(ct)
failed Interrupted_prebuild_survives_upgrade_and_downgrade(IX_TranscriptEntries_AgentSessionId_EffectiveTimestamp) (43s 028ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: await db.Database.GetAppliedMigrationsAsync(ct)
failed Above_inline_limit_requires_operator_prebuild_and_keeps_it_on_downgrade (43s 458ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: await db.Database.GetAppliedMigrationsAsync(ct)
failed Small_table_migrates_and_downgrades_transactionally_without_changing_rows (46s 255ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: await db.Database.GetAppliedMigrationsAsync(ct)
~~~~

Full original assertion output is in [the retained run log](/work/test-evidence/task-c9ce42d7/C/RC24-16/run.log).

## Checkpoint receipts

~~~~text
CHECKPOINT RC24-01 commit=9926fff57e7506560174c212436e07b1883a3115 build=ok filter=/*/Antiphon.Tests.Application/PhoneHomeTaskDispatchProjectionTests/* executed=18 passed=18 failed=0 skipped=0 trx=/work/test-evidence/task-c9ce42d7/C/RC24-01/receipts/RC24-01-20261207-082003-0d78/run.trx slot=granted waited=0s dirty=0 source=9926fff57e7506560174c212436e07b1883a3115 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT RC24-01 EXIT CODE: 0
CHECKPOINT RC24-02 commit=9926fff57e7506560174c212436e07b1883a3115 build=reused filter=/*/Antiphon.Tests.Review/ReviewCliFailureWorkflowTests/* executed=3 passed=3 failed=0 skipped=0 trx=/work/test-evidence/task-c9ce42d7/C/RC24-02/receipts/RC24-02-20261207-083031-5b79/run.trx slot=granted waited=0s dirty=0 source=9926fff57e7506560174c212436e07b1883a3115 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT RC24-02 EXIT CODE: 0
CHECKPOINT RC24-03 commit=9926fff57e7506560174c212436e07b1883a3115 build=ok filter=/*/Antiphon.Tests.Migrations/ReviewOutboxSchemaTests/* executed=6 passed=6 failed=0 skipped=0 trx=/work/test-evidence/task-c9ce42d7/C/RC24-03/receipts/RC24-03-20261207-083219-198b/run.trx slot=granted waited=0s dirty=0 source=9926fff57e7506560174c212436e07b1883a3115 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT RC24-03 EXIT CODE: 0
CHECKPOINT RC24-04 commit=9926fff57e7506560174c212436e07b1883a3115 build=reused filter=/*/Antiphon.Tests.Scripts/ReleaseGatePlatformTests/* executed=9 passed=9 failed=0 skipped=0 trx=/work/test-evidence/task-c9ce42d7/C/RC24-04/receipts/RC24-04-20261207-083438-80a0/run.trx slot=granted waited=0s dirty=0 source=9926fff57e7506560174c212436e07b1883a3115 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT RC24-04 EXIT CODE: 0
CHECKPOINT RC24-05 commit=9926fff57e7506560174c212436e07b1883a3115 build=reused filter=/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/* executed=6 passed=4 failed=2 skipped=0 trx=/work/test-evidence/task-c9ce42d7/C/RC24-05/receipts/RC24-05-20261207-083604-1d47/run.trx slot=granted waited=0s dirty=0 source=9926fff57e7506560174c212436e07b1883a3115 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT RC24-05 EXIT CODE: 1
CHECKPOINT RC24-06 commit=9926fff57e7506560174c212436e07b1883a3115 build=reused filter=/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/C2082_Repository_readers_belong_to_the_invariant_namespace executed=1 passed=0 failed=1 skipped=0 trx=/work/test-evidence/task-c9ce42d7/C/RC24-06/receipts/RC24-06-20261207-083744-f506/run.trx slot=granted waited=0s dirty=0 source=9926fff57e7506560174c212436e07b1883a3115 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT RC24-06 EXIT CODE: 1
CHECKPOINT RC24-07 commit=9926fff57e7506560174c212436e07b1883a3115 build=reused filter=/*/Antiphon.Tests.Invariants/TestLaneCategoryGuardTests/* executed=2 passed=2 failed=0 skipped=0 trx=/work/test-evidence/task-c9ce42d7/C/RC24-07/receipts/RC24-07-20261207-083905-6907/run.trx slot=granted waited=0s dirty=0 source=9926fff57e7506560174c212436e07b1883a3115 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT RC24-07 EXIT CODE: 0
CHECKPOINT RC24-08 commit=9926fff57e7506560174c212436e07b1883a3115 build=ok filter=/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/* executed=1 passed=1 failed=0 skipped=0 trx=/work/test-evidence/task-c9ce42d7/C/RC24-08/receipts/RC24-08-20261207-084137-9d16/run.trx slot=granted waited=0s dirty=0 source=9926fff57e7506560174c212436e07b1883a3115 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT RC24-08 EXIT CODE: 0
CHECKPOINT RC24-09 commit=9926fff57e7506560174c212436e07b1883a3115 build=reused filter=/*/Antiphon.Tests.TestHelpers/LiveFixtureTextTests/* executed=9 passed=9 failed=0 skipped=0 trx=/work/test-evidence/task-c9ce42d7/C/RC24-09/receipts/RC24-09-20261207-084337-d860/run.trx slot=granted waited=0s dirty=0 source=9926fff57e7506560174c212436e07b1883a3115 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT RC24-09 EXIT CODE: 0
CHECKPOINT RC24-10 commit=9926fff57e7506560174c212436e07b1883a3115 build=reused filter=/*/Antiphon.Tests.Invariants/HostedPumpCancellationGuardTests/* executed=10 passed=10 failed=0 skipped=0 trx=/work/test-evidence/task-c9ce42d7/C/RC24-10/receipts/RC24-10-20261207-084505-c034/run.trx slot=granted waited=0s dirty=0 source=9926fff57e7506560174c212436e07b1883a3115 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT RC24-10 EXIT CODE: 0
CHECKPOINT RC24-11 commit=9926fff57e7506560174c212436e07b1883a3115 build=ok filter=/*/Antiphon.Tests.Scripts/C590BridgeCaptureTests/* executed=2 passed=2 failed=0 skipped=0 trx=/work/test-evidence/task-c9ce42d7/C/RC24-11/receipts/RC24-11-20261207-084520-046f/run.trx slot=granted waited=0s dirty=0 source=9926fff57e7506560174c212436e07b1883a3115 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT RC24-11 EXIT CODE: 0
CHECKPOINT RC24-12 commit=9926fff57e7506560174c212436e07b1883a3115 build=ok filter=/*/Antiphon.Migrations.Tests/WholeMigrationHistoryTests/* executed=4 passed=4 failed=0 skipped=0 trx=/work/test-evidence/task-c9ce42d7/C/RC24-12/receipts/RC24-12-20261207-084641-650a/run.trx slot=granted waited=0s dirty=0 source=9926fff57e7506560174c212436e07b1883a3115 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT RC24-12 EXIT CODE: 0
CHECKPOINT RC24-13 commit=9926fff57e7506560174c212436e07b1883a3115 build=reused filter=/*/Antiphon.Migrations.Tests/BaselineEquivalenceTests/* executed=6 passed=6 failed=0 skipped=0 trx=/work/test-evidence/task-c9ce42d7/C/RC24-13/receipts/RC24-13-20261207-085111-8cfe/run.trx slot=granted waited=0s dirty=0 source=9926fff57e7506560174c212436e07b1883a3115 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT RC24-13 EXIT CODE: 0
CHECKPOINT RC24-14 commit=9926fff57e7506560174c212436e07b1883a3115 build=reused filter=/*/Antiphon.Migrations.Tests/LegacyMigrationChainTests/* executed=11 passed=11 failed=0 skipped=0 trx=/work/test-evidence/task-c9ce42d7/C/RC24-14/receipts/RC24-14-20261207-085245-e407/run.trx slot=granted waited=0s dirty=0 source=9926fff57e7506560174c212436e07b1883a3115 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT RC24-14 EXIT CODE: 0
CHECKPOINT RC24-15 commit=9926fff57e7506560174c212436e07b1883a3115 build=reused filter=/*/Antiphon.Migrations.Tests/MigrationWindowGuardTests/* executed=3 passed=3 failed=0 skipped=0 trx=/work/test-evidence/task-c9ce42d7/C/RC24-15/receipts/RC24-15-20261207-085450-cafb/run.trx slot=granted waited=0s dirty=0 source=9926fff57e7506560174c212436e07b1883a3115 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT RC24-15 EXIT CODE: 0
CHECKPOINT RC24-16 commit=9926fff57e7506560174c212436e07b1883a3115 build=reused filter=/*/Antiphon.Migrations.Tests/EffectiveTranscriptTimestampMigrationTests/* executed=16 passed=8 failed=8 skipped=0 trx=/work/test-evidence/task-c9ce42d7/C/RC24-16/receipts/RC24-16-20261207-085549-d027/run.trx slot=granted waited=0s dirty=0 source=9926fff57e7506560174c212436e07b1883a3115 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT RC24-16 EXIT CODE: 1
~~~~

PIN-NOT-READY invariant failures and transcript-index downgrade failures
