# PostgreSQL migration baseline

Before starting the squashed build against an existing database, run Antiphon from commit
`197eba7d5` or a later build containing the complete 243-migration legacy chain. Its tip is
`20261128054109_AddReviewNodeExecutionWarnings`. Apply the same upgrade to restored pre-squash
backups before starting the squashed build.

The squashed build records its baseline on databases with the full legacy history and preserves
the old entries for rollback. A database with a partial history stops before migrating or
seeding and names the minimum version to run first.

See [Baseline and legacy chain](../database-migrations.md#baseline-and-legacy-chain).
