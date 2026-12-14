# Database setting overrides

GitHub #264. Any configuration key the server reads can be overridden from the database, without editing appsettings or
environment variables.

## How it works

- Overrides live in the `SettingOverrides` table (scope `server`, key, value), with every change in
  `SettingOverrideRevisions` (who, when, why). A cleared override stays as a tombstone row, so a key's history is one thread.
- The server adds the database as its **last** configuration source, so an override beats appsettings, environment
  variables and the command line. It reads the rows through its own database context once the migrations have run, before
  seeding and before any hosted service starts, so a restart-only key read when its service is built takes the override.
- The rows are reread every `Settings:DatabaseOverrides:PollSeconds` seconds (default 5) and after every API write. A
  changed set raises the configuration reload token, so options monitors see it at once. A failed read keeps the last
  good set and shows in the catalog's `error`.
- `Settings:DatabaseOverrides:Enabled` (default `true`) turns the layer off. It, `ConnectionStrings:*` and `Postgres:*` are
  read before the layer loads, so they cannot be overridden.
- Secrets are never stored or shown. A key segment ending in password, passphrase, secret, token, apikey, privatekey,
  signingkey, sharedkey, credential or connectionstring, or named `Pat`/ending in `Pat`, is a secret. `MaxTokens` or
  `TokenBudget` are not.

## Live or restart

A key is **live** when every reader takes it per use from an options monitor; the catalog lists these sections in
`SettingKeys.LiveSections` (today `Resilience` and `Review:Credentials`, each checked reader by reader). Every other key
applies at the next restart: the catalog marks it `pendingRestart` when its value now differs from the value the process
started with (`runningValue`). Sections move to the live list as their readers are converted.

## API (operators only)

| Route | What it does |
|---|---|
| `GET /api/settings/catalog` | Every key any source sets: `value`, `runningValue`, `secret`, `source` (`database`, the appsettings file name, `environment`, `command line`, `memory`, `default`), `live`, `pendingRestart`, `override` and `refused`. |
| `PUT /api/settings/overrides` | `{key, value, reason}`. Refused: a secret or bootstrap key, a spelling other than configuration's, a section, or a value of another kind than the current one (flag, whole number, number, time span). |
| `DELETE /api/settings/overrides?key=&reason=` | Clears the override; 404 when there is none. |
| `GET /api/settings/overrides/history?key=` | The key's revisions, newest first. |

An operator has instance scope, is a workflow editor (or the list is empty) and is not using a repository-scoped BYOA key.

## Not yet

- The Settings page in the client, and checking a value with the section's own options validation before it is saved.
- Runner overrides pushed over phone-home (`SessionRunner:*`, for one runner or all).
- Code defaults of keys no source sets: the catalog lists only keys some source sets, plus overrides.
- Keys read while the server composes its services (before the database is read) take no override, and the catalog cannot
  tell them apart yet.
