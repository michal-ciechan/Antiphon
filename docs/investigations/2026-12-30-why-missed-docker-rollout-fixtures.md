# Why the Linux Docker fixtures drifted from the rollout script

The early Linux search for 30a found two obsolete injection points and a
missing command in a simulated deploy host.

## Introducing commit/card

CARD-0875 (`7ec7100d6f71b2a6c9d9578eeee5132cf13ee76f`) added
`c849_seed_cleanup` to the main EXIT trap in `scripts/c590-remote.sh`.
Both `c1008-recycle-real-cases.mjs` and `c1609-retirement-real-cases.mjs`
matched part of its former body. CARD-1952
(`7b62d8e44f89f695bd352817403125e7b906a7f4`) also added the read-only
`deploy-temp-runner-settings` preflight before deploying a temp runner.
The C994 fixture bridge rejected it with exit 2.

## Approving reviews

- CARD-0875 Full Review `0bf461a4` ran the [seed contract row CP-5](../superpowers/plans/2026-12-29-five-old-faults.md#checkpoints)
  (12 cases). Its findings concerned other checkpoint tests. Interim
  `1e4a8261` published after running Checkpoints and Contracts.
- CARD-1952 Full Review `38a3b909` ran [all 15 Final rows](../superpowers/plans/2026-12-29-old-cards-f-repairs.md#checkpoints)
  (642 .NET and 74 client cases) and exercised the settings case with
  stubbed Docker and sudo.

## Outside the selection

The shell contract and wrapper cases do not inject the real Docker
Integration/Slow fixtures. Six recycle cases and four retirement cases
stopped before rollout. After the first injection repair, the RD4 redeploy
reached the missing host case. Both injections now require exactly one
top-level trap prefix and preserve the complete trap body. The fake bridge
accepts the preflight alongside its cache stubs. All ten real Docker cases
passed three times under load.

## Cheapest pre-land check

`scripts/c590-remote.sh` → `/*/*/RetiredTempContainerDockerTests/*`,
`/*/*/RollingVolumeRecycleDockerTests/*` and `/*/*/VolumeRetirementDockerTests/*`.
`scripts/lib/Antiphon.Nightly/Server2RollingDeploy.cs` →
`/*/*/RetiredTempContainerDockerTests/C994_Real_retired_temp_lifecycle`
to exercise the RD4 redeploy bridge.

## Exemption

None. Both fixture failures from the same trap edit share this note.
