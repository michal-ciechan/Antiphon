# Semantic release versions and the major-version upgrade rule

Release tags are now semantic versions `vMAJOR.YYYYMMDD.PATCH[-rc.K]`. MINOR is the UTC cut
date, PATCH counts the releases cut on that date from `0`, and MAJOR comes from the
repository-root `version.json` (`{ "major": 1 }`), which changes only when the operator bumps
it for a breaking change. The first major is `1`: the first tag cut on 2026-12-02 would be
`v1.20261202.0-rc.1`, promoted to `v1.20261202.0`. A two-part tag such as `v1.20261202` is
never produced or accepted.

The legacy tags `v2026.10.15.1` and `v2026.10.15.2` keep their names. They order before every
semantic version, as if they were `0.20261015.1` and `0.20261015.2`.

Before upgrading to a new major, run the last release of the previous major once against
each existing database and restored backup. Each major's release note names that minimum
version. The `v2` release note will name the last `v1` release, which still runs
`AgentTuiSecretMigrator`; `v2` deletes it (CARD-0114). A startup check that refuses a
database last run by a too-old major is CARD-2206; until it lands, this note is the contract.

See [Release versions](../release-gates.md#release-versions) and
[Major versions and upgrades](../release-gates.md#major-versions-and-upgrades).
