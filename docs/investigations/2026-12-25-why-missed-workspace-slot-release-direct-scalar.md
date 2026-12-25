# Why missed: WorkspaceSlotReleaseHostedService._direct tripped the C2495 scalar guard

Windows release run f97c799e (rc/2026-12-23 at `6b8fcd0f48d5866b084e93deb6539fef304314ee`), group `server-apisettings-all`:
`SettingOverridesApiTests.C2495_no_long_lived_reader_keeps_a_copy_of_the_delegation_or_supervision_settings`
(`tests/Antiphon.Server.ApiSettings.Tests/Api/SettingOverridesApiTests.cs` line 318) reported
`WorkspaceSlotReleaseHostedService._direct keeps a readonly Boolean`. The test reflects over the server assemblies, so it is
red on every platform. It reproduced on Linux at the pin `464fe96516` (39 tests, 1 failed).

## Introducing commit/card

introducing commit/card: e79e336a77735395df00b33b01209e355c2f6ca7 (CARD-2140 S3a). It added
`private readonly bool _direct = registry?.IsService(typeof(IDirectWorkspaceSlotClient)) == true;` to the hosted service
(`server/Application/Services/WorkspaceSlotReleaseService.cs`). The service is a singleton and takes `IOptions<DelegationSettings>`,
so the guard checks it. It reached master in the reviewed merge b42f174a12 (2026-12-24). The guard has been in place since
1b36a33122 (CARD-2495, 2026-12-15).

The field is not a setting. It records whether the container registers `IDirectWorkspaceSlotClient`. That registration is
unconditional (`server/Composition/AntiphonComposition.cs`, `AddTransient<IDirectWorkspaceSlotClient>`) and fixed for the
instance's life. `Delegation:WorkspaceSlotsEnabled` is still read from `settings.Value` on every pass. The fix (task 71ff71d5)
names the field in `scalarExempt` with that reason and leaves product code unchanged.

## Approving reviews

approving review(s) with scope (Full/Interim) and the selection they actually ran:

- 705619e1 and f3e137cb, both clean (named in merge b42f174a12). Under the land-quicker rule each ran only the changed
  classes of the slot release area. Neither ran `SettingOverridesApiTests`.

## Outside the selection

why the failing test was outside that selection (lane/category/path): the guard finds the classes it checks by reflection
and names only a few of them by type. At b42f174a12, `tests/derived-impact-index.json` mapped
`server/Application/Services/WorkspaceSlotReleaseService.cs` to ten classes that name the release types. `SettingOverridesApiTests`
was not one of them, and `tests/impacted-classes.json` has no kind for it. So no land selection that touches a settings reader
ever selects the guard. It runs only in the rc `server-apisettings-all` group. The `typeof(WorkspaceSlotReleaseHostedService)` in
the new exemption makes the regenerated index list `SettingOverridesApiTests` for this one file, but not for any other reader.

## Cheapest pre-land check

the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782:

`server/**/*.cs`, `src/Antiphon.Server.*/**/*.cs` -> `/*/Antiphon.Tests.Api/SettingOverridesApiTests/C2495_*`

The method takes about 1.3 s after the host is built, and it is the only check that covers a new readonly scalar in any
long-lived settings reader.

## Exemption

`WorkspaceSlotReleaseHostedService._direct`: a registration fact, not a copy of a live setting (see above).
