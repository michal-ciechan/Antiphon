# CARD-2888 point 1 — Build slots and host load history

Code owner `69c86f7d`. Base `4c2f6cad3cac300eaaa44d09e1a0b83adca90b47`.

Observe admission transitions on the shared broker and sample the physical host once a minute.
History must report exactly one logical request across polls, the actual grant and release or reap,
and the elapsed queue or hold time. Reads must not sweep or influence admission. The CLI joins
events and host readings only within the same UTC minute and leaves missing values blank.
Bound both streams. Use the configured broker address and the device backing the configured work
mount. Cover the native disk counter choice and nullable first delta.

- **V-1/R-1** Drive the real broker endpoints with a fake clock. Assert busy polls, idempotent
  acquire, wait, explicit release, and the bounded time window.
- **V-2/R-2** Run the compiled CLI against the loopback history route. Assert the GET, CSV escaping,
  alignment and blanks. Inspect the human table using the same input.
- **V-3/R-3** Witness native load and disk sampling on Linux, and check omitted disk configuration.
- **PC-1** Count each poll as a request. Expect the lifecycle sequence assertion to reject it.
- **PC-2** Attach the preceding minute to an event. Expect the CSV metric/blank assertions to reject it.
- **PC-3** Substitute iowait for block-device busy. Expect the disk-counter witness to reject it.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-1 | red and final | `tests/Antiphon.SessionRunner.Tests` | runner-history | `/*/*/BuildSlotHistoryTests/*` | V-1, R-1, V-3, R-3 | Green after fix | 2 | 3 | true | TUNIT_DISABLE_JSON_REPORT=true |
| CP-2 | red and final | `tests/Antiphon.OperatorCli.Tests` | operator-history | `/*/*/BuildSlotHistoryCommandTests/*` | V-2, R-2 | Green after fix | 1 | 3 | true | TUNIT_DISABLE_JSON_REPORT=true |
