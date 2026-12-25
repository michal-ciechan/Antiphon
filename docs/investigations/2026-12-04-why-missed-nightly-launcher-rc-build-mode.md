# Why group 134 missed the nightly launcher build-mode default

Windows qualification run `3c54c928` for `rc/2026-12-07.16` at
`70943277ed84e4fa5304ba0636aa6185e44905e3` reported one failure in
`antiphon-ordinary-all-group-134`. The whole-options launcher assertion expected
`RcBuildMode` to be null and received `"clean"`.

## Introducing commit/card

The uncarded rc selected-build S1 commit
`f50e290dd292f64b845bdd0b646bb1371525725f` made qualification bind its effective
build mode before launching the child. It passes that value through
`ANTIPHON_RC_BUILD_MODE`. The PowerShell wrapper defaults its parameter from the
variable and forwards it when present. With an empty value, the wrapper omits the
flag and the run core resolves the absent mode to `clean`. An explicit
`-RcBuildMode selected` overrides the inherited value in the wrapper.
[Release gate](../release-gates.md#opt-in-rc-impact-build-scope)

## Approving reviews

Full-scope Review `f260ee1d-ce8f-4490-9f54-2f60c1a2203c` executed four cases and
Full-scope round 2 `1b358431-d851-4a1d-89a0-9c7885d8ba44` executed seven cases
under CP-1, `/*/Antiphon.Tests.Scripts/NightlyPrerequisiteTests/*`. Both reviews
reported changes required for other findings. Merge
`dfca42aa-8300-4399-8dfb-490bf72d6aee` recorded publication at
`e300592ed1d450ed83c789b7933df3923cdd0cda`. The records show no approving Review
for that publication.
[S1 plan and checkpoints](../superpowers/plans/2026-12-03-card-0000-rc-invariant-incremental-build-plan.md#checkpoints)

## Outside the selection

CP-1 exercises build preparation in `NightlyPrerequisiteTests`. The Windows
ordinary lane runs the separate Integration class
`tests/Antiphon.Tests/Scripts/Nightly/AntiphonCliLauncherTests.cs`, which
drives real PowerShell and checks the arguments sent to the nightly CLI. Its
full-options assertion inherited the qualification process environment and
compared it to direct parser output constructed without a build-mode flag.

## Cheapest pre-land check

`scripts/nightly-run.ps1` → `/*/Antiphon.Tests.Scripts.Nightly/AntiphonCliLauncherTests/*`

## Exemption

None.
