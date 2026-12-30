# Windows index custody after restart, 30 December 2026

## Release

Run 0f06bca6 failed one of 337 LandPublication tests. The restart case ran
18:55:09.410–18:55:28.859 UTC. Its Git lookup during recovery ran
18:55:28.562–.568 and teardown started at .686. The TRX contains no tree signal
or reap line. The trace rules out exhausting the two-second reap allowance.
It does not identify the precise return path.

On this desktop a diagnostic rerun captured an IOException deferral with the
child lock held and the journal retained after the crash worker reported exit.
Startup deliberately leaves a busy repository alone. The release-only test
waits for the worker handle to signal and the child lock to become free before
calling recovery once. All six cases passed on the unchanged 30c product.
Production at da3bc3e5b5 launched the SDK directly without an index journal.
30c can recover an ordinary interrupted invocation. Losing the gate as well
can still leave a writer, a risk already present on the earlier product.

## Master candidate and outstanding failure

The new Windows test kills the recorded gate after the worker dies while the
driver waits on its child. With only the release synchronization, recovery
removed the journal and admitted a writer with the driver alive. Giving the
gate a private kill-on-close job alone still left the leaf alive at recovery
return. The next change duplicates the journal lock into the waiting gate for
inheritance by the SDK tree. On this version only the worker's landing lock
should be free before startup.

At d4c1e5f95ef680c306bcd4200763c2cdf0b5541d the Windows build succeeded.
The standalone forced run timed out in the slot queue. The class run passed
six of seven. The forced case retained one journal after about two seconds.
No new lease was proved in that run. The assertion preceded the saved child
and leaf observations, so the remaining holder is unknown. Identify that
holder before changing cleanup. Keep the fence on uncertain exit.

After release, run the exact forced method in LandIndexCustodyTests, then
the class five times, twice with four owned BelowNormal busy loops. Run
AgentTaskLandPublicationTests and LandGeneratedArtifactTests once, plus
the affected repository admission and journal recovery tests. This candidate
still needs repair, Windows proof and review before landing. The generated
index must be refreshed on the target because master added LandAuditToolResolverTests
beside the new NativeWindowsGate dependency.
