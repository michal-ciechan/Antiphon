# Why the review-run open-identity migration test went red

`04247d40f0d47645c9b7ee95098a69e35a7e2890` introduced the failure on December 3, 2026.
The checkout's remote-tracking reflog observed that commit on master at 01:55:13 UTC.
The change added nullable `CliName` and `CliVersion` columns to `ReviewNodeExecutions` in
`20261203013701_AddReviewCliProfiles` and mapped them in the current EF model.
`c6b58040` reported the failure in its CARD-0290 verification and on its pinned base.
The exact witness also failed on master at `e3ebfe25de9a4c47864c4331983739a20a7537c1`.

The test applies `20261130123310_EnforceOneOpenReviewRunPerPullRequest` to seeded data
and then loads its audit nodes at that schema. EF generated a `SELECT` for the entire
current `ReviewNodeExecution` entity, including `r."CliName"`. PostgreSQL raised
`42703` during the audit query after the migration applied. The historical migration
does not reference either CLI column. The December 1 repair `82fc09f899` already
projected the run fields for the same reason and left the other readbacks exposed
to later model additions.

The CLI-profile commit changed two direct test classes for reviewer behavior. The
standing Code and Review scope at that commit covered direct classes, and Merge
tested conflict classes after compiling. The master CI workflow ran client,
Messaging, PtyHost and SessionRunner checks. The historical migration witness
belonged to the broader nightly and rc suite, so that selection was outside the
pre-publication checks. The exact gate receipts for the introducing commit were
unavailable for this investigation.
[Master CI](../../.github/workflows/ci.yml) · [Standing rules](../orchestration-loop.md#standing-operating-rules) · [Migration testing policy](../database-migrations.md#migration-testing-policy-2026-11-28)

The repair projects fields used by the existing assertions, keeping every readback
on columns available at its target. It changes test code only. Reverting the test
repair requires no database action. The historical migration still refuses to
reverse duplicate and legacy closures through `Down`.
