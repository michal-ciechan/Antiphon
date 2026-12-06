# CARD-2295 fake-host publication controls

This candidate binds G-11 through G-23 to the S3 implementation and CP-8.
All 13 controls and 17 variants are pending SourceLanding Mutation. The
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
two for destination shape, three for abandonment and three for fresh
identity refusal. Each socket method has one case.

The publisher is
`tests/Antiphon.CustodyTestChild/FakePtyHostPublisher.cs`. The exact rename
and sibling disposal are in `tests/Shared/ChildWrittenPath.cs`. The owner
and integrated fixture are in
`tests/Antiphon.SessionRunner.Tests/PtyHostFakeHost.cs`.

| Control and variant | Method | Compiling source edit and reachability | Required red |
|---|---|---|---|
| PC-11 missing parent | `Pid_publication_write_failure_releases_the_child` | In the publisher's catch, set `reported = true` only for `DirectoryNotFoundException` before returning 1. This bypasses `StopAndJoinAsync` in the publisher's outer `finally`. The admitted child is live when the exact sibling write hits the absent parent. | `the original child must exit before fixture fallback`. The owner samples the live holder at the unexpected control EOF before fallback. |
| PC-12 empty directory | `Pid_publication_fails_for_an_empty_directory` | In `Publication.Commit` pass `Directory.Exists(destination) ? Path.Combine(destination, Path.GetFileName(sibling)) : destination` as the new path to `RenameAt2`. The empty directory can receive the sibling. | The required nonzero launcher exit fails. |
| PC-13 regular | `Pid_publication_preserves_an_existing_destination` | In `Publication.Commit` replace the final argument of `RenameAt2` with `File.Exists(destination) && new FileInfo(destination).LinkTarget is null ? 0u : renameNoReplace`. | The sentinel-content assertion sees a PID line in the regular case. |
| PC-13 symlink | `Pid_publication_preserves_an_existing_destination` | In `Publication.Commit` replace the final argument of `RenameAt2` with `new FileInfo(destination).LinkTarget is not null ? 0u : renameNoReplace`. | The link-target assertion sees a regular file in the symlink case. |
| PC-14 pre-commit visibility | `Pid_publication_reports_the_live_child_at_the_exact_path` | After `WriteSiblingAsync` insert `await File.WriteAllTextAsync(destination, pidLine[..1], launch.Token);` before sending `Prepared`. Replace `publication.Commit();` with `await File.WriteAllTextAsync(destination, pidLine, launch.Token);`. | `the PID marker became visible before commit`. |
| PC-15 two winners | `Only_one_launcher_publishes_to_the_same_path` | In `Publication.Commit` use `0u` as the final `RenameAt2` argument and remove the unused local constant. Both closed siblings reach the real gate before either proceeds. | `exactly one fake launcher published the shared marker` reports two winners. |
| PC-16 early stdout | `Pid_publication_fails_for_an_empty_directory` | Insert `if (Directory.Exists(destination)) WritePid(pidLine);` immediately before `publication.Commit();`. The checked rename and recovery still run. | `only a successful exact publication can print a PID`. |
| PC-17 skip direct join | `Pid_publication_fails_for_an_empty_directory` | In `StopAndJoinAsync`, remove its `finally` block with the direct `child.WaitForExitAsync` and receipt. Preserve the owner stop request and acknowledgement. | `the direct parent must report its actual child wait`. |
| PC-18 retained sibling | `Pid_publication_preserves_an_existing_destination` | In `Publication.Dispose` guard the existing delete with `!_committed && new FileInfo(destination).LinkTarget is not null`. The regular destination still collides. | The marker directory contains the loser's private sibling as well as the sentinel. |
| PC-19 fresh identity reader | `Fresh_launch_refuses_an_unproven_hello_before_Launch` | At the start of the runtime `finally`, parse the marker with `int.TryParse(await File.ReadAllTextAsync(fixture.Marker), out var pid)` and, only when `pid == replacement.Pid`, run `using var host = Process.GetProcessById(pid); host.Kill();`. Keep `runtime.DisposeAsync()`. The reader has replaced the marker with the fixture-owned decoy after observing original exit. | `reader teardown must leave the fixture-owned decoy alive`. |
| PC-19 socket reader | `Card1653SocketDirTests/Fresh_launch_refuses_a_foreign_peer_before_hello` | Apply the same marker-to-PID cleanup only in this reader's runtime `finally` and select this reader alone. The live controlled replacement is installed after refusal exit. | `reader teardown must leave the fixture-owned decoy alive`. |
| PC-20 live child after refusal | `Fresh_launch_refuses_an_unproven_hello_before_Launch` | In the fixture replace `NativeHost = "fakePtyHost.exe"` with `NativeHost = "fixturePeer.exe"`. Its real apphost, admission and publication still work. The runtime's refusal cleanup name check rejects it. | `a refused fresh launch tears down the host it spawned`. |
| PC-21 unsafe directory | `Card1653SocketDirTests/Unsafe_directory_fails_the_launch_before_spawn` | In this method's `try` before the runtime start add `using var launchDeadline = new CancellationTokenSource(FixturePublicationProtocol.LaunchBudget);` and `await new PtyHostLauncher(new ShadowCopyStore(Path.Combine(root, "unexpected-shadow")), settings.PtyHostSourceDir).LaunchDetachedAsync(sessionId, settings.PtyHostManifestDir, ct: launchDeadline.Token);`. | `AssertUnspawned` observes one launcher start. |
| PC-21 unresolvable setting | `Card1653SocketDirTests/Unresolvable_socket_dir_setting_fails_the_launch_closed` | Add the same real launch in this method's `try` before the runtime start. | `AssertUnspawned` observes one launcher start. |
| PC-22 cancel | `Abandoned_pid_publication_releases_the_child` | In the owner's `catch (PublicationEnded end)`, guard `await ReleaseHolderAsync(admission, accepting);` with `if (_cut != Cut.BeforeAdmission)`. The pending holder stays on its independent connection. | The child exit/join assertion fails or the joined child's exit code identifies startup expiry instead of cancellation release. |
| PC-22 disconnect | `Abandoned_pid_publication_releases_the_child` | In the same catch guard the release with `if (!_expectDisconnect)`. Leave the challenged connection open when the publisher drops its separate control channel. | `the original child must exit before fixture fallback`. |
| PC-23 stdout failure | `Abandoned_pid_publication_releases_the_child` | In the publisher's catch, set `reported = true` only for `Win32Exception { NativeErrorCode: 9 }` before returning 1. The stdout write fails on the closed descriptor after commit and the publisher's outer `finally` bypasses stop/join. | `the original child must exit before fixture fallback`. The committed marker is already recorded at the barrier. |
