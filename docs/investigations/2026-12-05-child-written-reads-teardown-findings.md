# Child-written reads teardown findings for CARD-2295

Final Review `b080b77b` found two process-ownership blockers at `9d3610722defe04a6e4b5bbe3b53d03ca282eb88`. The orchestrator removed both teardown repairs and their dedicated witnesses from the child-written reads slice. The rc twenty group 70 failure, `Committed_failure_reaches_parent_after_worker_death`, involves the separate `scans.txt` read in `CheckCompactionFixture` and `CrashWorkerProcess`.

## LandingGitTests can kill a replacement process tree

Review locations at the reviewed tip are the C1076 capture and the teardown fallback. [LandingGitTests.cs:777](https://github.com/michal-ciechan/Antiphon/blob/9d3610722defe04a6e4b5bbe3b53d03ca282eb88/tests/Antiphon.Tests/Infrastructure/LandingGitTests.cs#L777) · [LandingGitTests.cs:957](https://github.com/michal-ciechan/Antiphon/blob/9d3610722defe04a6e4b5bbe3b53d03ca282eb88/tests/Antiphon.Tests/Infrastructure/LandingGitTests.cs#L957)

1. The slow-push fixture writes the pre-push holder's PID to `holder.pid`. The push times out and kills its process tree before C1076 first calls `ReadHolderIdentityAsync`.
2. If the OS has already reassigned that PID, the capture reads the unrelated process's start time. If the PID is still vacant, the capture returns null and teardown can reread the PID file after reassignment.
3. The pre-kill start-time check then matches the replacement identity adopted by cleanup, and cleanup can kill that process's entire tree.

The passing C448 witness covered capture before cancellation. Review called for establishing ownership while the holder is known to be alive, using an already-owned handle or declining the kill when capture is missing, and proving that an unrelated process survives the missing-identity path.

## PtyHostFakeHost can report success without publishing the PID

Review located the publication command at line 35 of the reviewed tip. [PtyHostFakeHost.cs:35](https://github.com/michal-ciechan/Antiphon/blob/9d3610722defe04a6e4b5bbe3b53d03ca282eb88/tests/Antiphon.SessionRunner.Tests/PtyHostFakeHost.cs#L35)

1. The launcher starts a 60-second child and writes its PID to `fake-host.pid.tmp`. The expected `fake-host.pid` path is an empty directory.
2. POSIX `mv` treats the directory as a container, places the temporary file inside it, and returns success.
3. The launcher prints the PID and exits zero. The child keeps running and file-based teardown has no PID file at the expected path.

The removed witness created a nested directory that forced `mv` to return an error. Review called for an exact-target rename that rejects a directory destination and an empty-directory witness that checks for failure, no PID on stdout, and a reaped child.

## Carried candidates

The following locations are also from the reviewed tip. Each cleanup uses a PID from `fake-host.pid` without a previously captured start identity. If the original child exits and that PID is reassigned before cleanup opens it, the PID alone cannot establish ownership.

- The fresh-launch test reads the PID in `finally` and opens it for termination. [Card1653FreshLaunchIdentityTests.cs:127](https://github.com/michal-ciechan/Antiphon/blob/9d3610722defe04a6e4b5bbe3b53d03ca282eb88/tests/Antiphon.SessionRunner.Tests/Card1653FreshLaunchIdentityTests.cs#L127)
- The socket-directory test passes the PID to `KillBestEffort` and blocks on the asynchronous file read. [Card1653SocketDirTests.cs:657](https://github.com/michal-ciechan/Antiphon/blob/9d3610722defe04a6e4b5bbe3b53d03ca282eb88/tests/Antiphon.SessionRunner.Tests/Card1653SocketDirTests.cs#L657)
