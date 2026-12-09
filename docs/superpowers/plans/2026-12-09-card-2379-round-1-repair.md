# CARD-2379 AppHost review repair

Base for this repair is `be13ee5ca020ae294ae98d91078871714a8dbf5e`.

- V-1 Public ingress must return the version API response. SPA HTML and a proxy error both fail verification. An ingress-only outage stays warning-only in watchdog.
- V-2 The final source admission read must finish within the remaining startup window. Expiry yields exit 5 and preserves the restart lock.
- V-3 The restart verdict uses the latest backend health observation while awaiting the client.
- V-4 Install preflight verifies the selected AppHost launchers and helper before any Docker or task changes.
- V-5 A native Windows test starts the production client registration under a long PATH on isolated ports, then stops the test AppHost and observes listener and process cleanup.
- R-1 Exercise the other classes named by the AppHost graceful-stop impact row. The selected shutdown and resume cases use the existing isolated database fixture.
- R-2 Check the two Linux-platform census methods and live-lane classes selected by the execution-policy and nightly source globs.
- R-3 Check solution project membership after adding the native fixture dependencies. The whole Unit lane runs in nightly and rc.
- R-4 Check fixture cleanup and test lane classification for the changed C# test sources.

No positive controls are defined in the repair brief. Mutation owns control discovery and the zero-PC disposition.

CP-3 uses native Windows, the production Aspire client resource factory, and the real serve shim. Its fixture checks the assigned port before the shim can fall back to a desktop port. The fixture supplies the Vite HTTP listener and watcher. The Git deadline witness runs the production Git helper against a child owned by the fixture.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---|---|
| CP-1 | Red | tests/Antiphon.Tests.Scripts -> bin-c2379-red-scripts/ | Scripts | `/*/*/(DesktopAppHostIngressTests*)\|(AppHostRestartTests*)/*` | V-1, V-2, V-3 | DesktopAppHostIngressTests, AppHostRestartTests | 2 | 4 |
| CP-2 | Red | tests/Antiphon.Tests -> bin-c2379-red-install/ | Scripts | `/*/*/AutostartInstallTests/*` | V-4 | AutostartInstallTests | 1 | 8 |
| CP-3 | Green | tests/Antiphon.Tests.Scripts -> bin-c2379-green-scripts3/ | Scripts | `/*/*/(DesktopAppHostIngressTests*)\|(AppHostRestartTests*)\|(DesktopAppHostProcessLifetimeTests*)\|(VerifyDevStackSmokeTests*)\|(AppHostCommonTests*)/*` | V-1, V-2, V-3, V-5 | DesktopAppHostIngressTests, AppHostRestartTests, DesktopAppHostProcessLifetimeTests, VerifyDevStackSmokeTests, AppHostCommonTests | 5 | 4 |
| CP-4 | Green | tests/Antiphon.Tests -> bin-c2379-green-install2/ | Scripts | `/*/*/(AutostartInstallTests*)\|(AppHostWatchdogTests*)/*` | V-4 | AutostartInstallTests, AppHostWatchdogTests | 2 | 8 |
| CP-5 | Green | CP-4 | AppHost | `/*/*/(OperatorShutdownEndpointTests*)\|(PhoneHomeRestartResumeTests*)/*` | R-1 | OperatorShutdownEndpointTests, PhoneHomeRestartResumeTests | 2 | 2 |
| CP-6 | Green | CP-4 | Scripts | `/*/*/AntiphonCliLauncherTests/Registered_task_actions_run_the_cli_command_and_return_its_exit_code` | V-4 | AntiphonCliLauncherTests.Registered_task_actions_run_the_cli_command_and_return_its_exit_code | 1 | 2 |
| CP-7 | Green | CP-4 | Policy | `/*/*/(LiveLaneRunnerTests*)\|(NightlyCoreGoldenTests*)/*` | R-2 | LiveLaneRunnerTests, NightlyCoreGoldenTests | 2 | 2 |
| CP-8 | Green | CP-4 | Policy | `/*/*/ReleaseGatePlatformTests/C1686_LinuxOnlyCensus` | R-2 | ReleaseGatePlatformTests.C1686_LinuxOnlyCensus | 1 | 2 |
| CP-9 | Green | tests/Antiphon.Tests.Invariants -> bin-c2379-green-invariants/ | Policy | `/*/*/(TestProjectSolutionMembershipTests*)\|(TestFixtureCleanupGuardTests*)/*` | R-3, R-4 | TestProjectSolutionMembershipTests, TestFixtureCleanupGuardTests | 2 | 2 |
| CP-10 | Green | CP-4 | Policy | `/*/*/ReleaseGatePlatformTests/LinuxOnlyWindowsExclusionPolicy` | R-2 | ReleaseGatePlatformTests.LinuxOnlyWindowsExclusionPolicy | 1 | 2 |
| CP-11 | Green | CP-4 | Policy | `/*/*/TestLaneCategoryGuardTests/*` | R-4 | TestLaneCategoryGuardTests | 1 | 2 |
