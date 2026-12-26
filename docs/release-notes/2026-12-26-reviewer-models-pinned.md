# Reviewer tiers pin full model ids (GitHub #392)

`Review:Agents:Cli:Models` and `Review:Agents:Cli:DefaultModel` now default to full model ids:

| Tier | Before | Now |
|---|---|---|
| `cheap` | `haiku` | `claude-haiku-5-5` |
| `standard` (and `DefaultModel`) | `sonnet` | `claude-sonnet-5-5` |
| `deep` | `opus` | `claude-opus-5-5` |

An alias resolves to whatever the installed Claude Code maps it to for the signed-in account. With the bump from 2.1.327 to 2.1.354
one team's reviewers moved from the 5.5 to the 5.6 models with nothing in the settings or the release notes, at about 1.6x the eval
cost. On 2026-12-26 the same 2.1.354 still resolved `sonnet` and `opus` to the 5.5 models for another account. The pin alone does
not say which model an alias runs.

The defaults are the 5.5 models every instance reviewed with before 2.1.354. A later CLI pin bump no longer moves the reviewers: the
ids change only in a commit that says so in a note like this one.

- An instance whose aliases had moved to 5.6 goes back to the 5.5 models. For the 5.6 models, set the tiers to
  `claude-sonnet-5-6` and `claude-opus-5-6` (both answered a real call on 2026-12-26).
- The reviewer cache key carries the model, so the first run after upgrading misses the reviewer cache once (`cli.model sonnet ->
  claude-sonnet-5-5`), as any CLI pin bump already did.
- To keep following the CLI's aliases, set the tiers to `haiku`, `sonnet` and `opus`. The effective configuration
  (`models.cliTierModels`) shows each tier's model, with `pinned: false` for an alias.
- Key price rows in `Review:Providers:claude-cli:Prices` by the full id. A row keyed by an alias (`sonnet`) matched a reviewer call
  through the requested model; the tiers now request `claude-sonnet-5-5`, so such a row no longer matches, and the group plan's
  estimate reads unknown for that tier. A call priced by the CLI's own figure for a model with no row now carries an
  `unpriced-model:` warning, and the eval pricing block names the model in the table label.
