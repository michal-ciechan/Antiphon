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
* R-1 checks runner adoption and import after both processes have exited.
  The first CP-2 ran two cases three times. All six passed, but the tool
  enforces `--min-executed 3` per repetition and rejected the row. Keep
  the original import case and also hold DELETE access during import by the
  replacement runner. Run the expanded class with `--repeat 3 --min-executed 3`
  and verify all three cases in every repetition.
* R-2 checks the fixture cleanup rule selected by the `tests/**/*.cs` glob.

## Performance budget

Allow roughly two minutes per store build and run, four for runner recovery
and two for the fixture cleanup guard.
These are estimates. The failing rc poll took 3.055 seconds, with no p95
available for the new cases. They use isolated temporary files and start no
processes. Recovery uses the existing isolated runners and process limiter.
Keep the existing timeouts and record build, wait and test times in the
checkpoint receipts and TRX under `.antiphon/85749831-checkpoints/`.

### Checkpoints

Run CP-1 first on the witness commit (expect two sharing violations), then
on the fix with fresh output. Run CP-2 after the fix and repeat the failed
row with the expanded import test in S3.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
| --- | --- | --- | --- | --- | --- | --- | --- | --- | --- |
| CP-1 | S1 | `tests/Antiphon.PtyHost.Tests -> bin-85749831-store/` | store | `/*/*/VerificationCustodyStoreTests/*` | V-1 | all cases pass after fix | 22 | 2 | true |
| CP-2 | S3 | `tests/Antiphon.SessionRunner.Tests -> bin-85749831-crash2/` | crash | `/*/*/RunnerCustodyCrashTests/*` | R-1 | three cases pass three times | 3 | 4 | true |
| CP-3 | S3 | `tests/Antiphon.Tests.Invariants -> bin-85749831-cleanup/` | cleanup | `/*/*/(TestFixtureCleanupGuardTests*)/*` | R-2 | one pass | 1 | 2 | true |
