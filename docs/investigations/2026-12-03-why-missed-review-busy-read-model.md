# Why the Busy reviewer admission test timed out

Windows Full rc run `0d35e335` failed `antiphon/ordinary-all-group-117` at
`4b91279067fec09fcadc5b69338ac7018cf8f04d`. The Linux rerun at that pin reproduced
`BusyAdmissionRetriesReviewerCreate` in 60.055 seconds. Its last snapshot showed
`review` and `reviewer` running on a retry and retained the reviewer's summary,
`reviewer creation waiting for workspace admission`. The PostgreSQL lock wait
expired and retried repeatedly while the test held the lock.

## Introducing commit

Review issue #109 commit `11ca3c3d57e38388643a724c775e5bb4461c7a3b` introduced the
API projection that presents a waiting child without a task handle as `Pending`.
The executor still persists the reviewer and its fan-out as `Waiting` between
passes and the run as `Queued` for retry. The test waited for the API child to
report `Waiting` before releasing the lock, so the retry could never advance to
task creation during that wait. The projection was present in the rc pin after
the #109 completion commit `5993674c3e6f3af957be7b16d6d04a186fd835f3`.

## Approving reviews and selection

The introducing and completion commits carry no approving Review scope or exact
test receipt in the available repository evidence. The former changed the run
detail projection without changing this `Integration` class. The direct-class
verification policy can miss a projection change when its existing API consumer
test is absent from the selection. The exact class is sufficient on Linux and
would have caught the mismatch before rc qualification.

## Cheapest pre-land check

`server/Application/Review/ReviewService.cs` → `/*/*/ReviewDelegationRunnerApiTests/*`

The fixture now awaits a pass while the lock is held, asserts the `Pending` API
projection and zero tasks, releases the lock, and awaits a second pass that
parks the reviewer with exactly one task. The failed-task test also drives its
pass directly. That test passed at the Linux pin and the Windows failure's last
node is unconfirmed.

## Exemption

None.
