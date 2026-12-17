# Windows custody receipt publication

In rc run `9a770974`, the runner read `producer-receipt.json` while the host
was publishing it. The host closes the flushed temporary file before renaming
it. Windows can expose the final name while the rename still holds DELETE
access. Both the poll and the immutable replay comparison must allow that
access while continuing to exclude writers.

## Verification design

* V-1 holds the receipt open through the real store's read and identical
  replay. Only Windows requests DELETE access with `DeleteOnClose` and
  verifies that an ordinary read fails with sharing violation 32. Other
  platforms exercise concurrent reading. Both cases require the original
  bytes. The existing conflicting replay must still fail integrity validation.
* R-1 checks both runner crash scenarios on Windows, including importing the
  producer receipt after both processes have exited. Run CP-2 with
  `--repeat 3 --min-executed 3` and check both methods in every repetition.

## Performance budget

Allow roughly two minutes per store build and run, four for runner recovery.
These are estimates. The failing rc poll took 3.055 seconds, with no p95
available for the new cases. They use isolated temporary files and start no
processes. Recovery uses the existing isolated runners and process limiter.
Keep the existing timeouts and record build, wait and test times in the
checkpoint receipts and TRX under `.antiphon/85749831-checkpoints/`.

### Checkpoints

Run CP-1 first on the witness commit (expect two sharing violations), then
on the fix with fresh output. Run CP-2 only on the fix.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| CP-1 | S1 | `tests/Antiphon.PtyHost.Tests -> bin-85749831-store/` | store | `/*/*/VerificationCustodyStoreTests/*` | V-1 | all cases pass after fix | 22 | 2 | true |
| CP-2 | S2 | `tests/Antiphon.SessionRunner.Tests -> bin-85749831-crash/` | crash | `/*/*/RunnerCustodyCrashTests/*` | R-1 | both methods pass three times | 3 | 4 | true |
