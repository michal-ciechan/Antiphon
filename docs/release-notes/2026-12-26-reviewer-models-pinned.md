# Reviewer tiers pin full model ids (GitHub #392)

`Review:Agents:Cli:Models` and `Review:Agents:Cli:DefaultModel` now default to full model ids:

| Tier | Before | Now |
|---|---|---|
| `cheap` | `haiku` | `claude-haiku-5-5` |
| `standard` (and `DefaultModel`) | `sonnet` | `claude-sonnet-5-6` |
| `deep` | `opus` | `claude-opus-5-6` |

These are the models the pinned Claude Code 2.1.354 already resolved the aliases to, so an instance on that pin runs the same
models as before. A later CLI pin bump no longer moves the reviewers to new models: the ids change only in a commit that says so
in a note like this one. Under the aliases, the bump from 2.1.327 to 2.1.354 moved reviewers from the 5.5 to the 5.6 models with
nothing in the release notes, and one team measured about 1.6x the eval cost.

- The reviewer cache key carries the model, so the first run after upgrading misses the reviewer cache once (`cli.model sonnet ->
  claude-sonnet-5-6`), as any CLI pin bump already did.
- To keep following the CLI's aliases, set the tiers to `haiku`, `sonnet` and `opus`. The effective configuration
  (`models.cliTierModels`) shows each tier's model, with `pinned: false` for an alias.
- Add price rows for the 5.6 models to `Review:Providers:claude-cli:Prices` if the instance prices from a table, keyed by the
  full id. A row keyed by an alias (`sonnet`) matched a reviewer call through the requested model; the tiers now request
  `claude-sonnet-5-6`, so such a row no longer matches, and the group plan's estimate reads unknown for that tier. A call priced
  by the CLI's own figure for a model with no row now carries an `unpriced-model:` warning, and the eval pricing block names the
  model in the table label.
