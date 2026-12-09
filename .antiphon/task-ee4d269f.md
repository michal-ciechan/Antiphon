# RC 25 pre-cut gate, second sweep

PIN-NOT-READY 7 invariant failures, 2 red checkpoint rows

Tested `a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24` on server2-temp Linux. The deployed rc24 base `2657344218a2402456c7b37f0eb5fea6742b76a1` is 204 commits behind this pin. The range covers review workflow, evals and persistence, actionable asks and chat delivery, board search and review revisions, credentials and TUI launch parity, Linux checkpoint output and slot custody, the Git project rename, Windows AppHost lifetime, phone-home recovery, and the rc24 watched-source fixture repair.

| Gate | Planned | Executed | Passed | Failed | Skipped |
|---|---:|---:|---:|---:|---:|
| CRLF invariants (17 chunks) | 637 | 637 | 630 | 7 | 0 |
| Named checkpoints (accepted receipts) | — | 346 | 346 | 0 | 0 |

## Invariant failures and LF controls

The exact failing methods were selected against the same SHA in the LF worktree. Both parameter cases of the digest test were selected by their shared method filter.

| Failed method | LF executed | LF passed | LF failed | LF skipped | Classification |
|---|---:|---:|---:|---:|---|
| `Lookalike_attribute_identity_is_rejected` | 1 | 0 | 1 | 0 | general, same assertion text |
| `Marker_pin_and_origin_are_enforced` | 1 | 0 | 1 | 0 | general, same assertion text |
| `New_exclusion_without_marker_fails` | 1 | 0 | 1 | 0 | general, same assertion text |
| `Shipped_legacy_digest_is_pinned_across_checkout_line_endings` | 2 | 0 | 2 | 0 | general, same assertion text |
| `committed_index_matches_the_builder` | 1 | 0 | 1 | 0 | general, same assertion text (raw TRX) |
| `Policy_rows_require_pinned_attribute` | 1 | 0 | 1 | 0 | general, same assertion text |

The CARD-2379 change `9d0522340fe68f755838544aa33f9edc62e2133f` added the `DesktopAppHostProcessLifetimeTests` Linux exclusion after the legacy digest was updated at `9bc9de03446886e1d565514f06c81d453d8220aa`. The observed digest is `76f22e6dc981f42dfb1476189e51af65f80b4c514a0f489cc38a960c2107e577`. The witness pins `7333b1f52b20d232a5c697c7a4c419c002df430ea37b0b1c9bbc6c9cdda84380`.

The impact index builder emitted 2,062,787 bytes with SHA-256 `d2258ffdc32f9b5db8b8305951579d923abbd154a5775962ed09b5399c6d9a86`. The committed file contains 2,061,013 bytes with SHA-256 `2d665f82b9dee8ca08feef64b0dcf81a59fb00ad47f800cf5a3d378cbf6989fc`. Differences include the desktop lifetime test in `windowsOnly`, new TUI conversion and checkpoint parity edges, and changed capped-path memberships.

The LF replay generated an 18,563,278-byte TRX. The checkpoint parser rejected it at the MaxCharactersInDocument limit and exited 2, while its source and build provenance remained verified. Direct inspection confirmed the exact method identity, one executed failure, and identical CRLF assertion text in the [raw LF TRX](/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/lf-controls/LF-antiphon-DerivedImpactIndexInvariantTests-committed_index_matches_the_builder-20261209-050627-9351/run.trx).

### antiphon/invariant-invariant-all-group-1

```text
failed Shipped_legacy_digest_is_pinned_across_checkout_line_endings(␊) (198ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: NativeLinuxWindowsReasonAudit.Sha256Utf8(legacy.Payload)
      should be
  "7333b1f52b20d232a5c697c7a4c419c002df430ea37b0b1c9bbc6c9cdda84380"
      but was
  "76f22e6dc981f42dfb1476189e51af65f80b4c514a0f489cc38a960c2107e577"
      difference
  Difference     |       |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |
                 |      \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/
  Index          | ...  1    2    3    4    5    6    7    8    9    10   11   12   13   14   15   16   17   18   19   20   21   ...
  Expected Value | ...  3    3    3    b    1    f    5    2    b    2    0    d    2    3    2    a    5    c    6    9    7    ...
  Actual Value   | ...  6    f    2    2    e    6    d    c    9    8    1    f    4    2    d    f    b    1    4    7    6    ...
  Expected Code  | ...  51   51   51   98   49   102  53   50   98   50   48   100  50   51   50   97   53   99   54   57   55   ...
  Actual Code    | ...  54   102  50   50   101  54   100  99   57   56   49   102  52   50   100  102  98   49   52   55   54   ...

  Difference     |       |    |    |    |    |    |    |    |    |    |    |    |    |    |         |    |    |    |    |    |
                 |      \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/       \|/  \|/  \|/  \|/  \|/  \|/
  Index          | ...  22   23   24   25   26   27   28   29   30   31   32   33   34   35   36   37   38   39   40   41   42   ...
  Expected Value | ...  c    7    a    4    c    4    1    9    c    0    0    2    d    f    4    3    0    e    a    3    7    ...
  Actual Value   | ...  1    8    9    e    5    1    a    f    6    5    f    8    0    b    4    c    5    1    4    a    0    ...
  Expected Code  | ...  99   55   97   52   99   52   49   57   99   48   48   50   100  102  52   51   48   101  97   51   55   ...
  Actual Code    | ...  49   56   57   101  53   49   97   102  54   53   102  56   48   98   52   99   53   49   52   97   48   ...

  Difference     |       |    |    |    |         |    |    |    |    |    |    |         |    |    |    |    |    |    |    |
                 |      \|/  \|/  \|/  \|/       \|/  \|/  \|/  \|/  \|/  \|/  \|/       \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/
  Index          | ...  43   44   45   46   47   48   49   50   51   52   53   54   55   56   57   58   59   60   61   62   63
  Expected Value | ...  b    0    b    1    c    9    b    b    c    6    c    9    c    d    d    a    8    4    3    8    0
  Actual Value   | ...  f    4    8    9    c    c    3    8    a    9    6    0    c    2    1    0    7    e    5    7    7
  Expected Code  | ...  98   48   98   49   99   57   98   98   99   54   99   57   99   100  100  97   56   52   51   56   48
  Actual Code    | ...  102  52   56   57   99   99   51   56   97   57   54   48   99   50   49   48   55   101  53   55   55
    at Antiphon.Tests.Invariants.NativeLinuxPolicyWitnessMutationTests.Shipped_legacy_digest_is_pinned_across_checkout_line_endings(String lineEnding) in /work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/crlf/tests/Antiphon.Tests/Invariants/NativeLinuxPolicyWitnessMutationTests.cs:43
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
  Standard output
    ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Invariants.NativeLinuxPolicyWitnessMutationTests.1.1.Shipped_legacy_digest_is_pinned_across_checkout_line_endings(System.String).1.1.0

failed Shipped_legacy_digest_is_pinned_across_checkout_line_endings(␍␊) (201ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: NativeLinuxWindowsReasonAudit.Sha256Utf8(legacy.Payload)
      should be
  "7333b1f52b20d232a5c697c7a4c419c002df430ea37b0b1c9bbc6c9cdda84380"
      but was
  "76f22e6dc981f42dfb1476189e51af65f80b4c514a0f489cc38a960c2107e577"
      difference
  Difference     |       |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |    |
                 |      \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/
  Index          | ...  1    2    3    4    5    6    7    8    9    10   11   12   13   14   15   16   17   18   19   20   21   ...
  Expected Value | ...  3    3    3    b    1    f    5    2    b    2    0    d    2    3    2    a    5    c    6    9    7    ...
  Actual Value   | ...  6    f    2    2    e    6    d    c    9    8    1    f    4    2    d    f    b    1    4    7    6    ...
  Expected Code  | ...  51   51   51   98   49   102  53   50   98   50   48   100  50   51   50   97   53   99   54   57   55   ...
  Actual Code    | ...  54   102  50   50   101  54   100  99   57   56   49   102  52   50   100  102  98   49   52   55   54   ...

  Difference     |       |    |    |    |    |    |    |    |    |    |    |    |    |    |         |    |    |    |    |    |
                 |      \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/       \|/  \|/  \|/  \|/  \|/  \|/
  Index          | ...  22   23   24   25   26   27   28   29   30   31   32   33   34   35   36   37   38   39   40   41   42   ...
  Expected Value | ...  c    7    a    4    c    4    1    9    c    0    0    2    d    f    4    3    0    e    a    3    7    ...
  Actual Value   | ...  1    8    9    e    5    1    a    f    6    5    f    8    0    b    4    c    5    1    4    a    0    ...
  Expected Code  | ...  99   55   97   52   99   52   49   57   99   48   48   50   100  102  52   51   48   101  97   51   55   ...
  Actual Code    | ...  49   56   57   101  53   49   97   102  54   53   102  56   48   98   52   99   53   49   52   97   48   ...

  Difference     |       |    |    |    |         |    |    |    |    |    |    |         |    |    |    |    |    |    |    |
                 |      \|/  \|/  \|/  \|/       \|/  \|/  \|/  \|/  \|/  \|/  \|/       \|/  \|/  \|/  \|/  \|/  \|/  \|/  \|/
  Index          | ...  43   44   45   46   47   48   49   50   51   52   53   54   55   56   57   58   59   60   61   62   63
  Expected Value | ...  b    0    b    1    c    9    b    b    c    6    c    9    c    d    d    a    8    4    3    8    0
  Actual Value   | ...  f    4    8    9    c    c    3    8    a    9    6    0    c    2    1    0    7    e    5    7    7
  Expected Code  | ...  98   48   98   49   99   57   98   98   99   54   99   57   99   100  100  97   56   52   51   56   48
  Actual Code    | ...  102  52   56   57   99   99   51   56   97   57   54   48   99   50   49   48   55   101  53   55   55
    at Antiphon.Tests.Invariants.NativeLinuxPolicyWitnessMutationTests.Shipped_legacy_digest_is_pinned_across_checkout_line_endings(String lineEnding) in /work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/crlf/tests/Antiphon.Tests/Invariants/NativeLinuxPolicyWitnessMutationTests.cs:43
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
  Standard output
    ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Invariants.NativeLinuxPolicyWitnessMutationTests.1.1.Shipped_legacy_digest_is_pinned_across_checkout_line_endings(System.String).2.1.0

failed New_exclusion_without_marker_fails (9s 002ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: report.Diagnostics.Any(item => item.Code == code && (fragment.Length == 0 || item.ToString().Contains(fragment, StringComparison.Ordinal)))
      should be
  False
      but was
  True

  Additional Info:
      legacy-digest-mismatch suite=antiphon row= concrete= declaring= signature= 76f22e6dc981f42dfb1476189e51af65f80b4c514a0f489cc38a960c2107e577
  missing-marker suite=antiphon row=UngatedNew concrete=UngatedNew declaring=UngatedNew signature=Run()
    at Antiphon.Tests.Invariants.NativeLinuxPolicyWitnessMutationTests.Lacks(InspectionReport report, String code, String fragment) in /work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/crlf/tests/Antiphon.Tests/Invariants/NativeLinuxPolicyWitnessMutationTests.cs:584
    at Antiphon.Tests.Invariants.NativeLinuxPolicyWitnessMutationTests.New_exclusion_without_marker_fails() in /work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/crlf/tests/Antiphon.Tests/Invariants/NativeLinuxPolicyWitnessMutationTests.cs:170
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
    ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Invariants.NativeLinuxPolicyWitnessMutationTests.1.1.New_exclusion_without_marker_fails.1.1.0

failed Lookalike_attribute_identity_is_rejected (9s 179ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: real.Success
      should be
  True
      but was
  False

  Additional Info:
      legacy-digest-mismatch suite=antiphon row= concrete= declaring= signature= 76f22e6dc981f42dfb1476189e51af65f80b4c514a0f489cc38a960c2107e577
    at Antiphon.Tests.Invariants.NativeLinuxPolicyWitnessMutationTests.Lookalike_attribute_identity_is_rejected() in /work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/crlf/tests/Antiphon.Tests/Invariants/NativeLinuxPolicyWitnessMutationTests.cs:130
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
    ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Invariants.NativeLinuxPolicyWitnessMutationTests.1.1.Lookalike_attribute_identity_is_rejected.1.1.0

failed Marker_pin_and_origin_are_enforced (9s 304ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: matched.Success
      should be
  True
      but was
  False

  Additional Info:
      legacy-digest-mismatch suite=antiphon row= concrete= declaring= signature= 76f22e6dc981f42dfb1476189e51af65f80b4c514a0f489cc38a960c2107e577
    at Antiphon.Tests.Invariants.NativeLinuxPolicyWitnessMutationTests.Marker_pin_and_origin_are_enforced() in /work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/crlf/tests/Antiphon.Tests/Invariants/NativeLinuxPolicyWitnessMutationTests.cs:271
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
    ANTIPHON_TEST_PHASE_ID Antiphon.Tests.Invariants.NativeLinuxPolicyWitnessMutationTests.1.1.Marker_pin_and_origin_are_enforced.1.1.0
```


### antiphon/invariant-invariant-all-group-2

The unabridged `committed_index_matches_the_builder` assertion prints both JSON files as byte arrays. The full output is in [console.log](/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/antiphon-invariant-invariant-all-group-2/console.log) and [run.trx](/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/antiphon-invariant-invariant-all-group-2/run.trx). Console SHA-256 is `fc6236e87b514fe1c5a06eb453e0d8d47b8ebfbd94a921087c68dba7155c1f97`.

### antiphon/invariant-invariant-all-group-3

```text
failed Policy_rows_require_pinned_attribute (3s 359ms)
  TUnit.Engine.Exceptions.TestFailedException: [Test Failure] ShouldAssertException: report.Success
      should be
  True
      but was
  False

  Additional Info:
      legacy-digest-mismatch suite=antiphon row= concrete= declaring= signature= 76f22e6dc981f42dfb1476189e51af65f80b4c514a0f489cc38a960c2107e577
    at Antiphon.TestSupport.Invariants.NativeLinuxPolicyWitnessTests.Policy_rows_require_pinned_attribute() in /work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/crlf/tests/Shared/NativeLinuxPolicyWitnessTests.cs:16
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
    ANTIPHON_TEST_PHASE_ID Antiphon.TestSupport.Invariants.NativeLinuxPolicyWitnessTests.1.1.Policy_rows_require_pinned_attribute.1.1.0
```


## Named checkpoint failures

The 20 test hosts reported 353 executed and 353 passed. Eighteen source-bound receipts credited 346 passes. C11 and C12 returned exit 2 after their test hosts reported 6/6 and 1/1 passed, respectively. Both retained raw TRX but the checkpoint receipts credited zero cases and marked build provenance mismatched. An empty `TestResults` directory appeared during C11, outside the sealed replay ledger. After both rows settled, I preserved that exact directory under the evidence root before later rows reused the build. The C11 and C12 receipts retain their original refusals.

### C11-PlanCheckpointClassSelectionGuardTests, exit 2

```text
BUILD SLOT operation=probe status=200 reason=enabled maxcpucount=6 elapsed=0s
BUILD SLOT granted lease=7dd5bdff-9379-4ce5-acd3-983a861a3a1e label="C11-PlanCheckpointClassSelectionGuardTests@tests/Antiphon.Tests" waited=0s maxcpucount=6
MSBUILD PROPERTY RunAnalyzers=false
MSBUILD PROPERTY UseAppHost=false
MSBUILD PROPERTY RefAssembliesFolderName=compilation-references
MSBUILD PROPERTY ArtifactsPath=/work/worktrees/ws-05-d4/tests/Antiphon.Tests/bin-rc25-ee4d269f-main/artifacts
MSBUILD PROPERTY UseArtifactsOutput=true

████████╗██╗   ██╗███╗   ██╗██╗████████╗
╚══██╔══╝██║   ██║████╗  ██║██║╚══██╔══╝
   ██║   ██║   ██║██╔██╗ ██║██║   ██║
   ██║   ██║   ██║██║╚██╗██║██║   ██║
   ██║   ╚██████╔╝██║ ╚████║██║   ██║
   ╚═╝    ╚═════╝ ╚═╝  ╚═══╝╚═╝   ╚═╝

   TUnit v1.44.0.0 | 64-bit | Debian GNU/Linux 12 (bookworm) | linux-x64 | .NET 9.0.23 | Microsoft Testing Platform v2.2.2

   Engine Mode: SourceGenerated

HTML test report written to: /work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C11-PlanCheckpointClassSelectionGuardTests-20261209-044649-66d5/Antiphon.Tests-linux-net9.0-report.html

  In process file artifacts produced:
    - /work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C11-PlanCheckpointClassSelectionGuardTests-20261209-044649-66d5/Antiphon.Tests-linux-net9.0-report.html
    - /work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C11-PlanCheckpointClassSelectionGuardTests-20261209-044649-66d5/run.trx

Test run summary: Passed! - /work/worktrees/ws-05-d4/tests/Antiphon.Tests/bin-rc25-ee4d269f-main/Antiphon.Tests.dll (net9.0|x64)
  total: 6
  failed: 0
  succeeded: 6
  skipped: 0
  duration: 1m 15s 768ms
refused: output_custody_unverified: /work/worktrees/ws-05-d4/tests/Antiphon.Tests/bin-rc25-ee4d269f-main/TestResults reason=entry-skipped
BUILD SLOT released lease=7dd5bdff-9379-4ce5-acd3-983a861a3a1e label="C11-PlanCheckpointClassSelectionGuardTests@tests/Antiphon.Tests"
CHECKPOINT C11-PlanCheckpointClassSelectionGuardTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/* executed=0 passed=0 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C11-PlanCheckpointClassSelectionGuardTests-20261209-044649-66d5/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=mismatch sourceMode=head
ANALYZERS off (inner-loop default: RunAnalyzers=false; --analyzers keeps them)
CHECKPOINT C11-PlanCheckpointClassSelectionGuardTests EXIT CODE: 2
```


### C12-C2082-reader-namespace, exit 2

```text
BUILD SLOT operation=probe status=200 reason=enabled maxcpucount=6 elapsed=0s
BUILD SLOT granted lease=cc6479a8-e1ec-4a82-8708-baefa1287b84 label="C12-C2082-reader-namespace@tests/Antiphon.Tests" waited=0s maxcpucount=6
MSBUILD PROPERTY RunAnalyzers=false
MSBUILD PROPERTY UseAppHost=false
MSBUILD PROPERTY RefAssembliesFolderName=compilation-references
MSBUILD PROPERTY ArtifactsPath=/work/worktrees/ws-05-d4/tests/Antiphon.Tests/bin-rc25-ee4d269f-main/artifacts
MSBUILD PROPERTY UseArtifactsOutput=true

████████╗██╗   ██╗███╗   ██╗██╗████████╗
╚══██╔══╝██║   ██║████╗  ██║██║╚══██╔══╝
   ██║   ██║   ██║██╔██╗ ██║██║   ██║
   ██║   ██║   ██║██║╚██╗██║██║   ██║
   ██║   ╚██████╔╝██║ ╚████║██║   ██║
   ╚═╝    ╚═════╝ ╚═╝  ╚═══╝╚═╝   ╚═╝

   TUnit v1.44.0.0 | 64-bit | Debian GNU/Linux 12 (bookworm) | linux-x64 | .NET 9.0.23 | Microsoft Testing Platform v2.2.2

   Engine Mode: SourceGenerated

HTML test report written to: /work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C12-C2082-reader-namespace-20261209-044903-b7f7/Antiphon.Tests-linux-net9.0-report.html

  In process file artifacts produced:
    - /work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C12-C2082-reader-namespace-20261209-044903-b7f7/Antiphon.Tests-linux-net9.0-report.html
    - /work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C12-C2082-reader-namespace-20261209-044903-b7f7/run.trx

Test run summary: Passed! - /work/worktrees/ws-05-d4/tests/Antiphon.Tests/bin-rc25-ee4d269f-main/Antiphon.Tests.dll (net9.0|x64)
  total: 1
  failed: 0
  succeeded: 1
  skipped: 0
  duration: 1m 12s 544ms
refused: output_custody_unverified: /work/worktrees/ws-05-d4/tests/Antiphon.Tests/bin-rc25-ee4d269f-main/TestResults reason=entry-skipped
BUILD SLOT released lease=cc6479a8-e1ec-4a82-8708-baefa1287b84 label="C12-C2082-reader-namespace@tests/Antiphon.Tests"
CHECKPOINT C12-C2082-reader-namespace commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/C2082_Repository_readers_belong_to_the_invariant_namespace executed=0 passed=0 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C12-C2082-reader-namespace-20261209-044903-b7f7/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=mismatch sourceMode=head
ANALYZERS off (inner-loop default: RunAnalyzers=false; --analyzers keeps them)
CHECKPOINT C12-C2082-reader-namespace EXIT CODE: 2
```

## Client and solution

| Command | Exit |
|---|---:|
| `npm ci` | 0 |
| `npm run build` | 0 |
| `npm run lint` | 0 |
| `dotnet build Antiphon.sln --nologo` | 0 (1 warnings, 0 errors) |

The CRLF checkout used `core.autocrlf=true` and the repository’s tracked EOL attributes. `AGENTS.md` measured 24,129 bytes against the 24,576-byte cap. The solution built both test assemblies once in their native output directories and produced `Antiphon.Server.Git.dll` under `src/Antiphon.Server.GitOperations`.

## CRLF invariant counts

Fresh Linux discovery ran against the two CRLF test assemblies. The Windows RC policy, checked-in class costs, and production planner generated the chunk filters. Each chunk ran under build-slot. The TRX counters and diagnostic UIDs were checked against the plan.

| Suite | Chunk | Planned | Executed | Passed | Failed | Skipped | Exit | UID roster |
|---|---|---:|---:|---:|---:|---:|---:|---|
| antiphon | invariant-invariant-all-group-1 | 266 | 266 | 261 | 5 | 0 | 2 | Match |
| antiphon | invariant-invariant-all-group-2 | 44 | 44 | 43 | 1 | 0 | 2 | Match |
| antiphon | invariant-invariant-all-group-3 | 4 | 4 | 3 | 1 | 0 | 2 | Match |
| antiphon | invariant-invariant-all-profile-47 | 1 | 1 | 1 | 0 | 0 | 0 | Match |
| antiphon | invariant-invariant-all-profile-48 | 5 | 5 | 5 | 0 | 0 | 0 | Match |
| antiphon | invariant-invariant-all-profile-49 | 6 | 6 | 6 | 0 | 0 | 0 | Match |
| antiphon | invariant-invariant-all-profile-50 | 13 | 13 | 13 | 0 | 0 | 0 | Match |
| antiphon | invariant-invariant-all-profile-51 | 3 | 3 | 3 | 0 | 0 | 0 | Match |
| antiphon | invariant-invariant-all-profile-52 | 1 | 1 | 1 | 0 | 0 | 0 | Match |
| antiphon | invariant-invariant-all-profile-53 | 1 | 1 | 1 | 0 | 0 | 0 | Match |
| antiphon | invariant-invariant-all-profile-54 | 1 | 1 | 1 | 0 | 0 | 0 | Match |
| antiphon | invariant-invariant-all-profile-55 | 1 | 1 | 1 | 0 | 0 | 0 | Match |
| antiphon | invariant-invariant-all-profile-56 | 1 | 1 | 1 | 0 | 0 | 0 | Match |
| antiphon | invariant-invariant-all-profile-57 | 1 | 1 | 1 | 0 | 0 | 0 | Match |
| invariants | invariant-invariant-all-group-1 | 234 | 234 | 234 | 0 | 0 | 0 | Match |
| invariants | invariant-invariant-all-group-2 | 41 | 41 | 41 | 0 | 0 | 0 | Match |
| invariants | invariant-invariant-all-group-3 | 14 | 14 | 14 | 0 | 0 | 0 | Match |

## Named checkpoint counts

Each selection used a single source-bound checkpoint row with a fresh receipt directory. Each project built into a fresh isolated output once. Later rows reused that same project’s verified output.

| Row | Executed | Passed | Failed | Skipped | Exit |
|---|---:|---:|---:|---:|---:|
| C01-C2368CheckpointSlotLayoutTests | 6 | 6 | 0 | 0 | 0 |
| C02-ReviewEndToEndApiTests | 160 | 160 | 0 | 0 | 0 |
| C03-ReviewSourceWatcherTests | 2 | 2 | 0 | 0 | 0 |
| C04-LandGraphEvaluationTests | 10 | 10 | 0 | 0 | 0 |
| C05-C0824WorkspaceSlotResetTests | 22 | 22 | 0 | 0 | 0 |
| C06-ServerGitAssemblyTests | 3 | 3 | 0 | 0 | 0 |
| C07-ImpactedClassesSelectorTests | 57 | 57 | 0 | 0 | 0 |
| C08-TestLaneCategoryGuardTests | 2 | 2 | 0 | 0 | 0 |
| C09-TestFixtureCleanupGuardTests | 1 | 1 | 0 | 0 | 0 |
| C10-ReleaseGatePlatformTests | 9 | 9 | 0 | 0 | 0 |
| C11-PlanCheckpointClassSelectionGuardTests | 0 | 0 | 0 | 0 | 2 |
| C12-C2082-reader-namespace | 0 | 0 | 0 | 0 | 2 |
| C13-RowVerbTests | 35 | 35 | 0 | 0 | 0 |
| C14-OperatorShutdownEndpointTests | 3 | 3 | 0 | 0 | 0 |
| C15-PhoneHomeRestartResumeTests | 2 | 2 | 0 | 0 | 0 |
| C16-RunnerSlotEndpointTests | 10 | 10 | 0 | 0 | 0 |
| C17-PhoneHomeRecoveryEligibilityTests | 14 | 14 | 0 | 0 | 0 |
| C18-AgentTuiSecretMigrationPolicyTests | 3 | 3 | 0 | 0 | 0 |
| C19-AgentTuiSecretMigratorTests | 6 | 6 | 0 | 0 | 0 |
| C20-CheckpointCrossShaParityTests | 1 | 1 | 0 | 0 | 0 |

The phone-home rows executed 29 and passed 29. The CARD-2243 rows executed 9 and passed 9. The Linux cross-SHA parity witness executed 1 and passed 1.

Linux `dotnet restore tests/Antiphon.Tests.Scripts` exited 0. Windows-specific Aspire packages resolved: 0.

### Land graph read-only dry run, exit 0

```text
BUILD SLOT granted lease=f77cc064-24ab-40c4-8c02-4694072bab72 waited=0s maxcpucount=6
BUILD SLOT warning: maxcpucount=6 is not applied to antiphon: a dotnet build inside it runs at the default node count unless it passes -maxcpucount:$ANTIPHON_BUILD_SLOT_MAXCPUCOUNT; lease each build separately, never one lease around a loop
land audit tool: rebuilding (missing)
land audit tool: rebuilt in 13 s
digest=3624903061CC1C8B9073D6F8158D92530229A0501EFEF0D84B6D4D6F3308B152 count=123
member-configuration: src/Antiphon.Agents.Pty.Codex/Antiphon.Agents.Pty.Codex.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Agents.Pty/Antiphon.Agents.Pty.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.GitInProcess/Antiphon.GitInProcess.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Messaging.Client/Antiphon.Messaging.Client.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Messaging.Gateway/Antiphon.Messaging.Gateway.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Messaging.Slack/Antiphon.Messaging.Slack.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Messaging.Telegram/Antiphon.Messaging.Telegram.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Messaging/Antiphon.Messaging.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Observability/Antiphon.Observability.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Postgres/Antiphon.Postgres.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.PtyHost.Client/Antiphon.PtyHost.Client.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.PtyHost/Antiphon.PtyHost.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Resilience/Antiphon.Resilience.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Review.Artifacts.Postgres/Antiphon.Review.Artifacts.Postgres.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Review.Artifacts.S3/Antiphon.Review.Artifacts.S3.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Review.Events.MessagePack/Antiphon.Review.Events.MessagePack.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Review.Extensions.Mcp/Antiphon.Review.Extensions.Mcp.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Review.Extensions.Scripts/Antiphon.Review.Extensions.Scripts.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Review.Splitters.TreeSitter/Antiphon.Review.Splitters.TreeSitter.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Server.Codex/Antiphon.Server.Codex.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Server.Core/Antiphon.Server.Core.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Server.GitOperations/Antiphon.Server.GitOperations.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Server.Herdr/Antiphon.Server.Herdr.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Server.Integrations/Antiphon.Server.Integrations.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Server.Persistence/Antiphon.Server.Persistence.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.Server.Runners/Antiphon.Server.Runners.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.SessionRunner.Abstractions/Antiphon.SessionRunner.Abstractions.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.SessionRunner.Codex/Antiphon.SessionRunner.Codex.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.SessionRunner.Contracts/Antiphon.SessionRunner.Contracts.csproj configuration=Debug platform=AnyCPU
member-configuration: src/Antiphon.SessionRunner.Herdr/Antiphon.SessionRunner.Herdr.csproj configuration=Debug platform=AnyCPU
not-built: docs/investigations/evidence/card-0462/Reproduce.csproj
not-built: scripts/fixtures/nightly/c1375-probe/Probe.csproj
not-built: scripts/fixtures/nightly/c487-probe/Probe.csproj
not-built: tools/Antiphon.NativeLinuxMigrationAudit/Antiphon.NativeLinuxMigrationAudit.csproj
canary=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/antiphon-landgraph-canary-fce349101df0479296d75cae7e144b58
phase=pass2
approved
BUILD SLOT released lease=f77cc064-24ab-40c4-8c02-4694072bab72 held=41s
```

### Source-bound checkpoint receipts

```text
CHECKPOINT C01-C2368CheckpointSlotLayoutTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=ok filter=/*/Antiphon.Tests.Infrastructure/C2368CheckpointSlotLayoutTests/* executed=6 passed=6 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C01-C2368CheckpointSlotLayoutTests-20261209-042404-cd5f/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C02-ReviewEndToEndApiTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Review/ReviewEndToEndApiTests/* executed=160 passed=160 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C02-ReviewEndToEndApiTests-20261209-043345-a4c8/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C03-ReviewSourceWatcherTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Review/ReviewSourceWatcherTests/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C03-ReviewSourceWatcherTests-20261209-043735-9cd3/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C04-LandGraphEvaluationTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Application/LandGraphEvaluationTests/C2368_* executed=10 passed=10 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C04-LandGraphEvaluationTests-20261209-043836-6705/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C05-C0824WorkspaceSlotResetTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=ok filter=/*/Antiphon.SessionRunner.Tests/C0824WorkspaceSlotResetTests/* executed=22 passed=22 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C05-C0824WorkspaceSlotResetTests-20261209-043938-bbaf/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C06-ServerGitAssemblyTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=ok filter=/*/Antiphon.Tests.Infrastructure.Invariants/ServerGitAssemblyTests/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C06-ServerGitAssemblyTests-20261209-044056-a052/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C07-ImpactedClassesSelectorTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Scripts/ImpactedClassesSelectorTests/* executed=57 passed=57 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C07-ImpactedClassesSelectorTests-20261209-044154-9123/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C08-TestLaneCategoryGuardTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Invariants/TestLaneCategoryGuardTests/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C08-TestLaneCategoryGuardTests-20261209-044334-171c/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C09-TestFixtureCleanupGuardTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=ok filter=/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/* executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C09-TestFixtureCleanupGuardTests-20261209-044444-7f60/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C10-ReleaseGatePlatformTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Scripts/ReleaseGatePlatformTests/* executed=9 passed=9 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C10-ReleaseGatePlatformTests-20261209-044540-9503/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C11-PlanCheckpointClassSelectionGuardTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/* executed=0 passed=0 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C11-PlanCheckpointClassSelectionGuardTests-20261209-044649-66d5/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=mismatch sourceMode=head
CHECKPOINT C12-C2082-reader-namespace commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Invariants/PlanCheckpointClassSelectionGuardTests/C2082_Repository_readers_belong_to_the_invariant_namespace executed=0 passed=0 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C12-C2082-reader-namespace-20261209-044903-b7f7/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=mismatch sourceMode=head
CHECKPOINT C13-RowVerbTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=ok filter=/*/Antiphon.Tests.Checkpoints/RowVerbTests/* executed=35 passed=35 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C13-RowVerbTests-20261209-045108-47df/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C14-OperatorShutdownEndpointTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Api/OperatorShutdownEndpointTests/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C14-OperatorShutdownEndpointTests-20261209-045228-316c/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C15-PhoneHomeRestartResumeTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Application/PhoneHomeRestartResumeTests/* executed=2 passed=2 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C15-PhoneHomeRestartResumeTests-20261209-045333-5c83/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C16-RunnerSlotEndpointTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Application/RunnerSlotEndpointTests/* executed=10 passed=10 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C16-RunnerSlotEndpointTests-20261209-045454-6381/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C17-PhoneHomeRecoveryEligibilityTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Application/PhoneHomeRecoveryEligibilityTests/* executed=14 passed=14 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C17-PhoneHomeRecoveryEligibilityTests-20261209-045614-9585/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C18-AgentTuiSecretMigrationPolicyTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.AgentTui/AgentTuiSecretMigrationPolicyTests/* executed=3 passed=3 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C18-AgentTuiSecretMigrationPolicyTests-20261209-045727-1903/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C19-AgentTuiSecretMigratorTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.AgentTui/AgentTuiSecretMigratorTests/* executed=6 passed=6 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C19-AgentTuiSecretMigratorTests-20261209-045840-05cb/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT C20-CheckpointCrossShaParityTests commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Checkpoints/CheckpointCrossShaParityTests/C2378_Warm_candidate_agrees_with_the_fresh_oracle executed=1 passed=1 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/checkpoints/C20-CheckpointCrossShaParityTests-20261209-050045-7ed3/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
```

### LF replay receipts

```text
CHECKPOINT LF-antiphon-NativeLinuxPolicyWitnessMutationTests-Lookalike_attribute_identity_is_rejected commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Invariants/NativeLinuxPolicyWitnessMutationTests/Lookalike_attribute_identity_is_rejected executed=1 passed=0 failed=1 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/lf-controls/LF-antiphon-NativeLinuxPolicyWitnessMutationTests-Lookalike_attribute_identity_is_rejected-20261209-050209-c34b/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT LF-antiphon-NativeLinuxPolicyWitnessMutationTests-Marker_pin_and_origin_are_enforced commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Invariants/NativeLinuxPolicyWitnessMutationTests/Marker_pin_and_origin_are_enforced executed=1 passed=0 failed=1 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/lf-controls/LF-antiphon-NativeLinuxPolicyWitnessMutationTests-Marker_pin_and_origin_are_enforced-20261209-050301-1a8b/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT LF-antiphon-NativeLinuxPolicyWitnessMutationTests-New_exclusion_without_marker_fails commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Invariants/NativeLinuxPolicyWitnessMutationTests/New_exclusion_without_marker_fails executed=1 passed=0 failed=1 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/lf-controls/LF-antiphon-NativeLinuxPolicyWitnessMutationTests-New_exclusion_without_marker_fails-20261209-050419-80db/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT LF-antiphon-NativeLinuxPolicyWitnessMutationTests-Shipped_legacy_digest_is_pinned_across_checkout_line_endings commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Invariants/NativeLinuxPolicyWitnessMutationTests/Shipped_legacy_digest_is_pinned_across_checkout_line_endings executed=2 passed=0 failed=2 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/lf-controls/LF-antiphon-NativeLinuxPolicyWitnessMutationTests-Shipped_legacy_digest_is_pinned_across_checkout_line_endings-20261209-050539-92ee/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT LF-antiphon-DerivedImpactIndexInvariantTests-committed_index_matches_the_builder commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.Tests.Invariants/DerivedImpactIndexInvariantTests/committed_index_matches_the_builder executed=0 passed=0 failed=0 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/lf-controls/LF-antiphon-DerivedImpactIndexInvariantTests-committed_index_matches_the_builder-20261209-050627-9351/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
CHECKPOINT LF-antiphon-NativeLinuxPolicyWitnessTests-Policy_rows_require_pinned_attribute commit=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 build=reused filter=/*/Antiphon.TestSupport.Invariants/NativeLinuxPolicyWitnessTests/Policy_rows_require_pinned_attribute executed=1 passed=0 failed=1 skipped=0 trx=/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/lf-controls/LF-antiphon-NativeLinuxPolicyWitnessTests-Policy_rows_require_pinned_attribute-20261209-050842-92f3/run.trx slot=granted waited=0s dirty=0 source=a891dbc6ea88bd0d34b92aa88e1c9d7a42a67c24 sourceState=clean buildSource=verified sourceMode=head
```

## Evidence

The exact filters, raw diagnostics, TRX, and phase journals are under [rc25-ee4d269f](/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/). The `git log --oneline` comparison is [rc24-to-pin.log](/work/worktrees/ws-05-d4/.antiphon/rc25-ee4d269f/rc24-to-pin.log).
