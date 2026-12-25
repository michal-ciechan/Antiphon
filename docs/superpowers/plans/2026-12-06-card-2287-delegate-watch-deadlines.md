# CARD-2287 delegate watch deadlines

Base `b09cefd43ffaed55325d73d0939612022d99884c`. The Code brief and the
CARD-2275 investigation define this slice. The exclusive state lock covers
loading, observing, and saving state. A timed-out lock open must leave state
untouched and issue zero HTTP requests. Untimed sharing failures still exit 5.
Finite ID and state reads must observe the watch deadline even when it exceeds
the timer's maximum interval.

- V-1. A stalled lock open returns exit 4 before the open finishes, with
  zero HTTP requests and no state file written.
- V-2. A 100-day watch cancels stalled ID and state input reads at its
  deadline. The ID read witnesses the pre-fix loss of cancellation in their
  shared deadline helper.
- V-3. Replacing a regular lock pathname with a FIFO at open is refused before
  loading state or reaching HTTP. Validate the acquired handle.
- V-4. Refuse a linked lock leaf at open, with a real existing or dangling target
  outside the state directory. Keep the target unchanged and issue zero HTTP calls.
- V-5. For a finite watch, retry live lock contention with bounded backoff. A
  release before expiry allows polling. A holder that outlasts the deadline yields
  exit 4 and zero HTTP calls. An untimed watch still fails immediately with exit 5.
- V-6. Dispose a successful lock acquisition returned by a worker after the watch
  has already exited 4. A subsequent watch can acquire the same lock and poll.
- V-7. Select the no-follow flag for Linux x64 and Arm64 and macOS x64 and
  Arm64 from their kernel ABIs. Refuse unlisted OS and architecture pairs.
  An unsupported architecture exits 5, names the architecture, makes zero
  HTTP requests, and creates neither the lock nor the state file.
- R-1. The watch class preserves input validation, state transitions,
  ordinary contention, and timeout output.
- R-2. The watch endpoint preserves its four existing behaviors.
- R-3. The lane category guard preserves the test classification invariant.
- R-4. The fixture cleanup guard checks test source for unsafe Git fixture
  cleanup.
- R-5. Check the full base-to-tip evidence diff and a clean merge tree.
- R-6. Check the SHA-bound OS declaration. Native Windows input and startup
  verification remains an rc obligation. The CLI uses the same runner and
  server APIs and requires no restart.
- R-7. The `nightly-live-lane` impacted row matches the Nightly implementation
  and selects its two offline integration classes.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S1 | `tests/Antiphon.Tests.Scripts -> bin-c2287-red/` | red | `/*/Antiphon.Tests.Scripts/DelegateWatchScriptTests/(Stalled_lock_open_times_out_before_state_or_http)\|(Hundred_day_deadline_cancels_a_stalled_input_read)` | V-1, V-2 | Both methods executed, 3 failed, 0 skipped. The state argument failed in fixture setup and has no red credit. | 3 | 5 | true |
| CP-2 | S2 | `tests/Antiphon.Tests.Scripts -> bin-c2287-watch-final/` | green | `/*/Antiphon.Tests.Scripts/DelegateWatchScriptTests/*` | V-1, V-2, V-3, R-1 | 23 passed, 0 failed or skipped on Linux | 23 | 5 | true |
| CP-3 | S2 | `tests/Antiphon.Tests -> bin-c2287-server/` | green | `/*/Antiphon.Tests.Api/DelegateWatchDeliveryTests/*` | R-2 | 4 passed, 0 failed or skipped | 4 | 12 | true |
| CP-4 | S2 | CP-3 | green | `/*/Antiphon.Tests.Invariants/TestLaneCategoryGuardTests/*` | R-3 | 2 passed, 0 failed or skipped | 2 | 2 | true |
| CP-5 | S2 | `tests/Antiphon.Tests.Invariants -> bin-c2287-invariants/` | green | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | R-4 | 1 passed, 0 failed or skipped | 1 | 4 | true |
| CP-6 | S2 | CP-3 | green | `/*/Antiphon.Tests.Scripts/(LiveLaneRunnerTests)\|(NightlyCoreGoldenTests)/*` | R-7 | Both classes executed, 0 failed or skipped | 37 | 2 | true |
| CP-7 | S1b | `tests/Antiphon.Tests.Scripts -> bin-c2287-lock-red/` | red | `/*/Antiphon.Tests.Scripts/DelegateWatchScriptTests/Refuses_a_fifo_replaced_at_lock_open` | V-3 | 1 failed, 0 skipped on Linux | 1 | 5 | true |
| CP-8 | S3a | `tests/Antiphon.Tests.Scripts -> bin-c2287-round2-red-build/` | red | `/*/Antiphon.Tests.Scripts/DelegateWatchScriptTests/(Refuses_a_lock_symlink_without_touching_its_target)\|(Timed_watch_waits_for_a_live_lock_holder)` | V-4, V-5 | 4 failed, 0 skipped on Linux, with round-one production code | 4 | 5 | true |
| CP-9 | S3b | `tests/Antiphon.Tests.Scripts -> bin-c2287-round2-green/` | green | `/*/Antiphon.Tests.Scripts/DelegateWatchScriptTests/*` | V-1 through V-6, R-1 | 28 passed, 0 failed or skipped on Linux | 28 | 5 | true |
| CP-10 | S4a | `tests/Antiphon.Tests.Scripts -> bin-c2287-round3-red/` | red | `/*/Antiphon.Tests.Scripts/DelegateWatchScriptTests/(Selects_the_posix_lock_no_follow_flag_by_abi)\|(Refuses_an_unlisted_posix_lock_abi)\|(Refuses_an_unlisted_lock_architecture_before_creating_files_or_polling)` | V-7 | 5 passed, 10 assertion failures, 0 skipped on Linux | 15 | 5 | true |
| CP-11 | S4b | `tests/Antiphon.Tests.Scripts -> bin-c2287-round3-green/` | green | `/*/Antiphon.Tests.Scripts/DelegateWatchScriptTests/*` | V-1 through V-7, R-1 | 43 passed, 0 failed or skipped on Linux | 43 | 5 | true |
| CP-12 | S4b | CP-3 | green | `/*/Antiphon.Tests.Invariants/TestLaneCategoryGuardTests/*` | R-3 | 2 passed, 0 failed or skipped | 2 | 2 | true |
| CP-13 | S4b | `tests/Antiphon.Tests.Invariants -> bin-c2287-round3-invariants/` | green | `/*/Antiphon.Tests.Invariants/TestFixtureCleanupGuardTests/*` | R-4 | 1 passed, 0 failed or skipped | 1 | 4 | true |

The single-row checkpoint command runs each entry with the committed source SHA.
The assigned server's plan route returns HTTP 422. Use CP-3's verified build for
CP-4 and CP-6. The named server classes justify one Antiphon.Tests assembly build. The
cleanup guard reads tracked source and builds in the smaller Invariants project.
Use the rc Windows row for the real disk-read case
`Combines_space_comma_and_file_inputs_and_deduplicates_canonical_ids` and the
real lock case `Busy_or_corrupt_state_file_is_refused_without_overwriting_it`.

Review round two starts at `688cfd4c9786a2c307c4978411cab329f161836f`.
CP-8 witnesses the two defects reported by Review `76b0c005`. CP-9 adds the late
completion witness and reruns the previous watch cases. CP-1, CP-2 and CP-7 keep
their original outcomes. Use the native Windows rc row for the linked lock,
including both target cases on a host that can create file symlinks, and for
timed contention and late disposal. macOS needs the same native lock witnesses.

Review round three starts at `26250f7281a97ed291758558e59c347a9355a5bb`.
CP-10 witnesses the allowlist defect reported by Review `2bc07407`. CP-11
retains all 28 watch cases and adds the new ABI cases. The ABI table is tested
portably, with native Linux x64 execution in CP-11. Native Linux Arm64,
Windows and macOS runs remain pending. Use the exact method
`Refuses_a_lock_symlink_without_touching_its_target` to verify the lock on
those platforms.

## Performance budget

Round two budgets five minutes each for CP-8 and CP-9 including an isolated
build per source revision. The lock cases use per-test temporary paths and an
in-process fake HTTP callback. The contention and deadline tests advance a fake
clock and start no child processes. Retain checkpoint TRX, phase records and
slot wait separately. Estimates are provisional pending the round-two receipts.

Round three budgets five minutes per Scripts checkpoint, twelve minutes for
one server assembly build and the endpoint class, two minutes each to reuse
that build for the lane guard and offline impact classes, and four minutes
for the fixture cleanup guard in its smaller project. The estimates are
provisional. The ABI tests use temporary files and a fake HTTP callback and
need no shared services.
