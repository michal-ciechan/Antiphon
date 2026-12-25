# Why missed: E2E fixture inherits the desktop disk alarm's drive root

rc qualification run 0c6601c5 (pin 66d8be764b1712847543e94032723c8d3cf53ef2), group
`e2e-ordinary-all-group-10`, Windows desktop:
`AntiphonAppFixtureHostPathTests.Every_windows_path_setting_resolves_inside_the_fixture_workspace`
failed at line 39 with `WorkspaceDiskAlarm:Runners:desktop=C:\`.

The server never opens that path. It is a label matched against the disks a runner reports. The
E2E fixture's runner reports its own drive, so on the desktop the test server would hold Worktree
dispatch and raise disk alerts from the real `C:` free space. The value cannot move into the fixture
workspace, because the validator accepts only a Linux path or a drive root. The fixture now sets
`WorkspaceDiskAlarm:Enabled=false`. The guard exempts `WorkspaceDiskAlarm:Runners:*` only while that
switch reads false. `Test_server_takes_no_disk_reading_from_a_reported_real_drive` seeds a low-space
`C:\` sample for `desktop` and asserts that the test server takes no reading from it. Before the fix
it took a hold reading.

The same gap applies to code defaults. CARD-2711 (not landed) defaults
`RepositoryGitMaintenance:Repositories` to `C:\src\Antiphon` on Windows, in code only. The
appsettings scan cannot see it. The guard now also requires the switches in
`CodeDefaultHostPathSwitches` to read false. Every test host that boots the real Program switches the
job off.

## Introducing commit/card

introducing commit/card: c4f05139a5aaa7a2454221e1cba09e98746f88d5 (CARD-2639)

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- 86375ba7, scope Full (Final), selection CP-1..CP-8 of `docs/superpowers/plans/2026-12-20-card-2639-desktop-disk-floor-plan.md`
  (`C2639DesktopDiskFloorTests`, `C1677DiskAlarmTests`, host-stats polling, policy guards, dispatcher and
  notifications, statement budgets, fixture and composition guards, timing-label impact). No E2E class.

## Outside the selection

why the failing test was outside that selection (lane/category/path): E2E lane, category `OptIn`,
`tests/Antiphon.E2E/Fixtures/AntiphonAppFixtureHostPathTests.cs`. It reads `server/appsettings.json`.
The plan's path globs mapped `server/appsettings.json` to no E2E class. The test also runs red on
Linux, so a server2 run would have caught it.

## Cheapest pre-land check

the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782:

`server/appsettings.json` -> `/*/*/AntiphonAppFixtureHostPathTests/*` (Antiphon.E2E; runs on Linux, about 2 minutes)

## Exemption

same cause as an already written note: none
