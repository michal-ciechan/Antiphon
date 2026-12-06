# CARD-2295 fake-host publication controls

This candidate binds PC-11 through PC-28 to the S3 implementation and CP-8.
All 18 controls and 25 variants are pending SourceLanding Mutation. The
ordinary Code stage uses the native predecessor and repaired rows. No
control has been applied.

The filter namespace is `Antiphon.SessionRunner.Tests`. Each method in the
table is a literal method filter of the form
`/*/Antiphon.SessionRunner.Tests/<class>/<method>`. The class is
`Card1653FreshLaunchIdentityTests` except the socket variants identified
below. A method filter runs every case of that method. Use the condition in
each variant to change only its specified branch and confirm the expected
result by TRX case. Retain method filters on restore as well. Required counts
are one each for missing parent, directory, exact path and concurrent launch,
two for destination shape, three for abandonment, four for fresh identity
refusal, two for foreign-peer refusal and two for the post-stdout cut. The
other methods have one case each.

The publisher is
`tests/Antiphon.CustodyTestChild/FakePtyHostPublisher.cs`. The exact rename
and sibling disposal are in `tests/Shared/ChildWrittenPath.cs`. The owner
and integrated fixture are in
`tests/Antiphon.SessionRunner.Tests/PtyHostFakeHost.cs`.

| Control and variant | Method | Compiling source edit and reachability | Required red |
|---|---|---|---|
| PC-11 missing parent | `Pid_publication_write_failure_releases_the_child` | In the publisher's catch, set `reported = true` only for `DirectoryNotFoundException` before returning 1. This bypasses `StopAndJoinAsync` in the publisher's outer `finally`. The admitted child is live when the exact sibling write hits the absent parent. | `the direct parent must report its actual child wait`. Owner EOF recovery can still stop the leaf. |
| PC-12 empty directory | `Pid_publication_fails_for_an_empty_directory` | In `Publication.Commit` pass `Directory.Exists(destination) ? Path.Combine(destination, Path.GetFileName(sibling)) : destination` as the new path to `RenameAt2`. The empty directory can receive the sibling. | The required nonzero launcher exit fails. |
| PC-13 regular | `Pid_publication_preserves_an_existing_destination` | In `Publication.Commit` replace the final argument of `RenameAt2` with `File.Exists(destination) && new FileInfo(destination).LinkTarget is null ? 0u : renameNoReplace`. | The sentinel-content assertion sees a PID line in the regular case. |
| PC-13 symlink | `Pid_publication_preserves_an_existing_destination` | In `Publication.Commit` replace the final argument of `RenameAt2` with `new FileInfo(destination).LinkTarget is not null ? 0u : renameNoReplace`. | The link-target assertion sees a regular file in the symlink case. |
| PC-14 pre-commit visibility | `Pid_publication_reports_the_live_child_at_the_exact_path` | After `WriteSiblingAsync` insert `await File.WriteAllTextAsync(destination, pidLine[..1], launch.Token);` before sending `Prepared`. Replace `publication.Commit();` with `await File.WriteAllTextAsync(destination, pidLine, launch.Token);`. | `the PID marker became visible before commit`. |
| PC-15 two winners | `Only_one_launcher_publishes_to_the_same_path` | In `Publication.Commit` use `0u` as the final `RenameAt2` argument and remove the unused local constant. Both closed siblings reach the real gate before either proceeds. | `exactly one fake launcher published the shared marker` reports two winners. |
| PC-16 early stdout | `Pid_publication_fails_for_an_empty_directory` | Insert `if (Directory.Exists(destination)) WritePid(pidLine);` immediately before `publication.Commit();`. The checked rename and recovery still run. | `only a successful exact publication can print a PID`. |
| PC-17 skip direct join | `Pid_publication_fails_for_an_empty_directory` | In `StopAndJoinAsync`, remove its `finally` block with the direct `child.WaitForExitAsync` and receipt. Preserve the owner stop request and acknowledgement. | `the direct parent must report its actual child wait`. |
| PC-18 retained sibling | `Pid_publication_preserves_an_existing_destination` | In `Publication.Dispose` guard the existing delete with `!_committed && new FileInfo(destination).LinkTarget is not null`. The regular destination still collides. | The marker directory contains the loser's private sibling as well as the sentinel. |
| PC-19 fresh identity reader | `Fresh_launch_refuses_an_unproven_hello_before_Launch` | At the start of the runtime `finally`, in the ordinary variants (`!expireWatchdog`), parse the marker with `int.TryParse(await File.ReadAllTextAsync(fixture.Marker), out var pid)` and, only when `pid == replacementPid`, run `using var host = Process.GetProcessById(pid); host.Kill();`. Keep `runtime.DisposeAsync()`. The reader has replaced the marker with the fixture-owned decoy after observing original exit. | `reader teardown must leave the fixture-owned decoy alive`. |
| PC-19 socket reader | `Card1653SocketDirTests/Fresh_launch_refuses_a_foreign_peer_before_hello` | Apply the same ordinary-variant marker-to-PID cleanup only in this reader's runtime `finally` and select this reader alone. The live controlled replacement is installed after refusal exit. | `reader teardown must leave the fixture-owned decoy alive`. |
| PC-20 live child after refusal | `Fresh_launch_refuses_an_unproven_hello_before_Launch` | In the fixture replace `NativeHost = "fakePtyHost.exe"` with `NativeHost = "fixturePeer.exe"`. Its real apphost, admission and publication still work. The runtime's refusal cleanup name check rejects it. | `a refused fresh launch tears down the host it spawned`. |
| PC-21 unsafe directory | `Card1653SocketDirTests/Unsafe_directory_fails_the_launch_before_spawn` | In this method's `try` before the runtime start add `using var launchDeadline = new CancellationTokenSource(FixturePublicationProtocol.LaunchBudget);` and `await new PtyHostLauncher(new ShadowCopyStore(Path.Combine(root, "unexpected-shadow")), settings.PtyHostSourceDir).LaunchDetachedAsync(sessionId, settings.PtyHostManifestDir, ct: launchDeadline.Token);`. | `AssertUnspawned` observes one launcher start. |
| PC-21 unresolvable setting | `Card1653SocketDirTests/Unresolvable_socket_dir_setting_fails_the_launch_closed` | Add the same real launch in this method's `try` before the runtime start. | `AssertUnspawned` observes one launcher start. |
| PC-22 cancel | `Abandoned_pid_publication_releases_the_child` | In the disposition cleanup, guard `await ReleaseHolderAsync(admission, accepting);` with `if (_cut != Cut.BeforeAdmission)`. The pending holder stays on its independent connection. | The child exit/join assertion fails or the joined child's exit code identifies startup expiry instead of cancellation release. |
| PC-22 disconnect | `Abandoned_pid_publication_releases_the_child` | In disposition cleanup guard the holder release with `if (_cut != Cut.BeforeCommit || control != ControlState.Eof)`. Leave the challenged connection open when the publisher drops its separate control channel. | `the original child must exit before fixture fallback`. |
| PC-23 stdout failure | `Abandoned_pid_publication_releases_the_child` | In the publisher's catch, set `reported = true` only for `Win32Exception { NativeErrorCode: 9 }` before returning 1. The stdout write fails on the closed descriptor after commit and the publisher's outer `finally` bypasses stop/join. | `the direct parent must report its actual child wait`. Owner EOF recovery can still stop the leaf. The committed marker is already recorded at the barrier. |
| PC-24 EOF before stdout | `Losing_publication_control_before_stdout_stops_and_joins_the_child` | In `Decide`, add `(false, _, ControlState.Eof, _) => Disposition.Keep` before the fallback. The publisher closes stdout and control and waits for the owner to stop the leaf. | The original child must exit and the publisher must record its direct wait. |
| PC-25 EOF after stdout | `Losing_publication_control_after_stdout_keeps_the_child_owned` | Add `(true, _, ControlState.Eof, false) => Disposition.StopAndJoin` as the first arm of `Decide`. Select the explicit disconnect case in the TRX. | Successful publication leaves the admitted child running. |
| PC-25 deadline after stdout | `Losing_publication_control_after_stdout_keeps_the_child_owned` | Add `(true, _, _, true) => Disposition.StopAndJoin` as the first arm. Select the expiry case. | A PID line received by the reader retains the original child after the decision deadline. |
| PC-26 spent acknowledgement token | `Stop_ack_timeout_still_joins_the_original_child` | Pass `acknowledgement.Token` instead of `join.Token` to `child.WaitForExitAsync`. The wait starts while the fixture is holding the live original child, before the direct stop. | The direct wait fails on the cancelled acknowledgement token and does not emit a join receipt. |
| PC-27 fresh identity cancellation | `Fresh_launch_refuses_an_unproven_hello_before_Launch` | Replace the watchdog argument of `runtime.StartAsync` with `CancellationToken.None`. The watchdog fires while the runtime waits on the publisher before commit. | The watchdog case requires an `OperationCanceledException` carrying the watchdog token. |
| PC-27 socket cancellation | `Card1653SocketDirTests/Fresh_launch_refuses_a_foreign_peer_before_hello` | Apply the same token replacement in the socket reader only. | The watchdog case requires an `OperationCanceledException` carrying the watchdog token. |
| PC-27 watchdog-owned teardown | `Fresh_launch_refuses_an_unproven_hello_before_Launch` | Remove the watchdog registration of `stopDecoy.Value` in `AssertReaderTeardownAsync`. Keep the awaited owner cleanup in `finally`. | The watchdog must stop and join the decoy while the reader is waiting. |
| PC-28 contradiction | `Nonzero_exit_after_the_pid_line_fails_publication` | Replace `Disposition.StopAndFail` with `Disposition.Keep` in the nonzero-with-PID arm. The real publisher writes the PID, joins its child, then exits nonzero. | The owner must report the nonzero exit after receipt of the PID. |
