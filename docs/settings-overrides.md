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
`SettingKeys.LiveSections` (today `Resilience`, `Review:Credentials`, `Review:Policy`, `Schedules`, the review engine's knobs, eight orchestration sections and
`People:Avatars`, `Retention` and `Projects`, each checked reader by reader). Every other key applies at the next restart: the catalog marks it `pendingRestart` when its value now differs from
the value the process started with (`runningValue`). Sections move to the live list as their readers are converted.

Slice 4 converts a section without touching its readers when they already read `IOptions<T>.Value` per use:
`AddLiveOptions<T>()` (in `SettingOverridesComposition`) serves `IOptions<T>.Value` from the options monitor
(`LiveOptions<T>`). A reload that fails the section's validation keeps the last valid value and logs the failure once; the
API refuses such an override before storing it, so only a row written straight to the table or a hand-edited settings file
meets this. Such a row never throws out of the reload (an options monitor rebuilds its value inside the reload callback):
the rows stay applied, every listener runs, and the reload service logs the error (`DatabaseSettingsProvider.ListenerError`). A value that cannot bind at all
(`Enabled=yes`, `PollSeconds=5s`; the API stores it when no other source sets the key, because only a validator or a typed
source value catches it) is handled the same way (CARD-2493): the last valid value stays in use and the failure is logged once,
and with no valid value yet (the first read after a start) the section's defaults apply, so a hosted loop that reads its
settings every tick keeps running and takes the next valid value. A key inside a live section
that is still read once is listed in `SettingKeys.RestartKeys`:

- `Review:Policy`: every reader reads the policy per use (the run's stored layered policy still wins for a run that has one).
- `Schedules`: the sweep reads `Enabled` and `SweepSeconds` every tick, the fire and command workers always run (nothing is
  claimed while schedules are off), and the schedule service is built per request. `Schedules:CommandWorkers` needs a
  restart: the worker count is fixed when the command worker starts.
- The review engine's knobs (slice 5): `Review:Agents` (including `Transport`: the scoped runner picks it per run),
  `Review:Reviewers`, `Review:ContextSelection`, `Review:ContextPlan`, `Review:Decisions`, `Review:Completions`,
  `Review:ModelCache` and `Review:Intake`. Every reader takes `.Value` per call; none copies a value into a field.
  `Review:ContextSelection:Splitters:TreeSitterEnabled` needs a restart: it decides at startup whether the tree-sitter splitter
  is registered.
- The command node's keys in the root `Review` section: `Review:CommandNodesEnabled`, `Review:CommandIsolation` and
  `Review:CommandTimeoutSeconds` (the step and the runner read them from the options monitor).
- The review background services (CARD-2493): `Review:Executor` (`Enabled`, `PollSeconds` and `LeaseSeconds` every tick),
  `Review:Polling` (`Enabled` and the interval every tick; while off the poller looks again every 30 seconds),
  `Review:Triggers` (the Kafka consumer reads its settings before each connection and on every consume tick: on starts it
  within 30 seconds, off stops it, and a change to the broker, topic, group, security or the SASL credentials behind their keys
  reconnects it; the timing keys are read where they are used and never reconnect it) and `Review:Trace:Otlp` (`Enabled` and
  `PollSeconds` every tick, the rest every scan). Each loop keeps running while its service is off. Restart keys:
  `Review:Trace:Otlp:StartupLookbackMinutes` (read once, by the first scan) and `Review:Triggers:Defaults` (the trigger rule
  defaults are still served from the plain options cache).
- The orchestration sections whose readers take `.Value` per call, per scope or per job run (CARD-2495):
  `BlockedTaskParking`, `WorkspaceAdmission`, `Attention`, `ExpectationWatchdog` (the directives, read on each job run),
  `Watchdog` (the rules and cooldown, read on each scan) and `Landing` (the verifier, build-slot gate and land protocol read
  per land; the branch deletion sweep reads its monitor per run). Restart keys: `Attention:SeatWatchEnabled` and
  `Attention:OccupancySampleIntervalSeconds` (the occupancy loop returns at startup while off and builds its timer once),
  `ExpectationWatchdog:Enabled` (the Hangfire job is registered at startup only while on; off still applies at once, because
  the job checks it each run), `Watchdog:Enabled` and
  `Watchdog:ScanIntervalMs` (the scan loop returns at startup while off and builds its timer once; off still applies at once,
  because each scan checks it), and `Landing:DeleteSourceBranchAfterPublication`, `Landing:SourceBranchDeletionJobId` and
  `Landing:SourceBranchDeletionCron` (the deletion job is registered at startup only while deletion is on; off still applies
  at once through the service's monitor read). `StaleWorkingTranscript` stays restart-only: its recovery singleton copies the
  settings at construction and its loop reads them once. `ExpectationWatchdog:Timing` is live since slice 2: the timing service is
  resolved per scope from the live options, as the job and the status service already read it.
- `Delegation` and `Supervision` (CARD-2495 slice 2; the reader-by-reader audit is
  `docs/superpowers/plans/2026-12-15-card-2495-s2-delegation-supervision-live-plan.md`): the scoped services copy the value per
  scope, and the singletons, hosted loops and session adapters keep the options and read them per use (a guard test,
  `C2495_no_long_lived_reader_keeps_a_copy_of_the_delegation_or_supervision_settings`, refuses a long-lived copy, a value the
  sections compute such as `PtyDeliveryCeilings`, and a readonly `int`, `long`, `double`, `bool` or `TimeSpan` field unless it is
  named with its reason; it cannot see a mutable scalar, a string, or a value folded into another object such as a timer period
  or a channel capacity, so those stay a review item). The pty delivery ceilings (`Delegation:BriefInlineMaxBytes`,
  `ReplyInlineMaxChars`, `PtySingleChunkBytes` and the `ModernPty*` and `UnixPty*` keys) apply at the next read on every backend:
  `PtyDeliveryProfile` caches only the runner probe verdict and builds the ceilings from the live options each time. Restart keys:
  `Delegation:Enabled` (the dispatcher, check worker and land sweep loops return at startup while off; off still applies at
  once to every per-use reader), `Delegation:PollIntervalSeconds`, `Delegation:CheckEnabled`, `Delegation:CheckInterpreterEnabled`
  (the interpreter is provisioned once, at startup), `Delegation:LandSweepSeconds`, `Delegation:DiagnoseEnabled`,
  `Delegation:DiagnoseSweepEnabled`, `Delegation:DiagnoseSweepMinutes`, `Delegation:OutputDistillerEnabled`,
  `Delegation:OutputDistillerQueueCapacity` (the channel is bounded once), `Supervision:Enabled`, `Supervision:TickSeconds`,
  `Supervision:ServerOutageCatchUpMinutes` (the boot clock), `Supervision:AppHostWatchdogState:Enabled` and `PollSeconds`, and
  `Supervision:RcWatch` / `Supervision:RcModalWatch` `Enabled` and `ProbeIntervalSeconds` (the session health loop sizes its
  timer from them once; each tick still checks the switches). `Delegation:MaxOpenTasks` and `Delegation:RolePolicy` also seed the
  dispatch concurrency document once, when the database has none; that import is not repeated at a restart either.
- `Review:Files` and the `Review:Artifacts` limits (CARD-2494): the file classifier the review steps resolve is rebuilt when
  `Review:Files` changes (a change that fails its validation keeps the last good classifier), and the file, S3 and Postgres
  artifact stores and the pruner read `MaxBytes`, `RetentionDays`, `MaxTotalBytes` and `LowSpaceFreeBytes` per use. Restart
  keys: `Review:Artifacts:Store`, `Path` and `S3` (the store and its client are composed once), `SweepEnabled` and `Prune`
  (whether the sweeper and the pruner run, and the pruner's interval, are decided at startup) and `ExcludePullRequestText`
  (the agent runners take their copy when they are built).
- `People:Avatars` (GitHub #290): the avatar style (`Style`: `Icon`, or `IconWithAlias` for the alias as a small badge),
  `UploadsNeedApproval`, `MaxUploadBytes`, `MaxUploadPixels`, `ServiceAccountIcon` and `Display` (GitHub #329: the people display
  for viewers who have not chosen: `avatar`, `letters`, `full` or `auto`) are read per request (the avatar config, profile,
  upload and first-sight assignment), so every key applies at once.
- Restart-only, by design for now: the other root `Review` keys (sign-in, cookie, key ring, layers and sources are read when the
  server composes its services), and every other section.

A guard test (CARD-2496, `SettingOverridesApiTests`) fails when a section registered with `AddLiveOptions` is missing from
`SettingKeys.LiveSections`, or a listed section is served from the plain options cache; the listed sections whose readers take
`IOptionsMonitor<T>` directly (`Resilience`, `Review:Credentials`, the command node keys) are named in the test with that reason.

## Runner overrides

An override can be stored for the runners instead of the server: scope `runner:*` for every runner, or `runner:<runner id>`
for one, which beats `runner:*` key by key. The server pushes each connected phone-home runner its whole set over the
`ApplySettings` phone-home operation when it connects and whenever the set changes (checked every
`Settings:DatabaseOverrides:PollSeconds` and right after a runner-scope write). The runner writes the set to
`setting-overrides.json` beside `PhoneHome:StoreIdPath` before applying it, so after a restart it starts with the last set
even before the server reconnects. The set is the runner's last configuration source.

- **Live on a runner:** `SessionRunner:Herdr:AllowUnverifiedProtocol` and `SessionRunner:Herdr:MinProtocol`
  (`SettingOverrideRules.RunnerLiveKeys`; the herdr client reads them from the options monitor on every connect). Every
  other key applies at the runner's next restart, and the runner names those keys in `pendingRestart`.
- **Refused on a runner:** secrets (the same rule as the server), and keys that are read before a push could apply or
  that would cut the runner off from the server: `PhoneHome`, `Kestrel`, `Urls`, `ConnectionStrings`,
  `Settings:DatabaseOverrides` and `SessionRunner:BuildSlotsOnly`. The API refuses them on write; the runner refuses them
  again, and drops them from its stored file, if one gets there.
- The server cannot see a runner's configuration, so a runner key is not checked for spelling or kind; GET
  `/api/settings/runners` shows what each runner applied, refused and still needs a restart for.
- A runner without the `settingOverridesV1` capability (older, or `Settings:DatabaseOverrides:Enabled=false` in its own
  configuration) is listed as unsupported and asked again each pass.

## Checked before it is stored

A server write (set or clear) is first checked against the settings' own options validation: every options type with a
registered validator (`IValidateOptions<T>`: validator classes, `Validate(...)`, data annotations) is built through its
own options factory without and with the candidate, and the write is refused (400) for each failure the candidate adds,
named `Type: failure`. The candidate is seen only by the checking call (an async-local overlay in the database provider,
`DatabaseSettingsProvider.Trial`): no reload token is raised and no other request or options monitor sees it. A setting
that was already failing does not block an unrelated key. Runner keys are checked by the runner rules only.

## The Settings page

Settings > Configuration (`/settings?tab=configuration`) lists the catalog (filter `?q=`, `?overridden=1` for overridden
keys only): each key's value (secrets hidden), source, live or restart, and the running value while a restart is pending,
with Override, Clear and History. The scope picker (`?scope=runner:*` or `runner:<id>`) shows that scope's overrides and,
per runner, what it applied, refused and waits to restart for. A refused save shows the server's message as is.

Use **Add list row** to create a row in the selected scope. Enter the list path without an index, such as
`Review:Policy:QueueFilters`, then enter each field name and value. For example, set `Name` to `Hide bots` and
`Query` to `-author:*[bot]`. The editor shows the next index after the highest one in the full scope, starting at
zero for an empty list. For runners it can see only the overrides in that scope. **Create row** submits all fields
and the optional reason together. If validation fails, the editor keeps your values and shows the server's problems.

Use **Override** (or **Change** on runners) to edit one field. **Remove row** on an overridden field lists every
key in that row, including fields hidden by the filter. Confirming clears the row's overrides in one batch.
Values supplied by other configuration sources remain in effect. Other rows keep their indices.

## API (operators only)

| Route | What it does |
|---|---|
| `GET /api/settings/catalog` | Every key any source sets and every key of a bound settings section (see [Code defaults](#code-defaults)): `value`, `runningValue`, `secret`, `source` (`database`, the appsettings file name, `environment`, `command line`, `memory`, `default`), `live`, `pendingRestart`, `override` and `refused`. |
| `PUT /api/settings/overrides` | `{key, value, reason, scope}`; `scope` is `server` (the default), `runner:*` or `runner:<id>`. Server keys are refused when secret or bootstrap, spelled other than configuration spells them, a section, or a value of another kind than the current one (flag, whole number, number, time span); runner keys by the runner rules above. Answers the catalog entry (server) or the runner view (runner scopes, after pushing). |
| `PUT /api/settings/overrides` (batch, CARD-2543) | `{overrides: [{key, value}, ...], reason, scope}` instead of `key`/`value` (giving both is 400): at most 100 keys of one scope, none twice, and no null item (each is 400). A list row whose fields are only valid together (`Review:Policy:QueueFilters:<n>:Name` and `:Query`, a guard's `Path` and its bound) cannot be written one key at a time, because each single write leaves the row incomplete and fails the settings' own validation; a batch checks every key as a single write would, runs that validation once with all of them applied, and stores them in one transaction (all or none). A null `value` clears the key, so removing a row is a batch of clears; a clear of a key with no override is skipped, and a batch that changes nothing is 404. Answers the catalog entry of each key in the batch's order (server) or the runner view (runner scopes). |
| `DELETE /api/settings/overrides?key=&scope=&reason=` | Clears the override; 404 when there is none. Clearing one field of a list row that the row needs is refused; clear the whole row with a batch. |
| `GET /api/settings/overrides/history?key=&scope=` | The key's revisions, newest first. |
| `GET /api/settings/runners` | The runner-scope overrides, and per runner pushed: `connected`, `supported`, `digest`, `count`, `pushedAt`, `applied`, `refused`, `pendingRestart`, `error`. |

An operator has instance scope, is a workflow editor (or the list is empty) and is not using a repository-scoped BYOA key.

## Code defaults

CARD-2497: the catalog lists every key of a bound settings section, not only the keys some source sets. A section is bound
when an options type is registered with `Configure<T>(section)` or `AddOptions<T>().Bind(section)`
(`SettingsCatalog.BoundSections`). A key no source sets shows its code default, the value a fresh instance of the options type
holds, with the source `default`; it is also the key's `runningValue`, so an override of a restart-only default key is
`pendingRestart`. The keys follow the binder's rules: a public property with a public setter whose type converts from a
string (a `[ConfigurationKeyName]` renames it), and the keys of a nested settings class (set, or get-only and not null).
Collections and dictionaries have no default keys; a key with no default value is listed with no value. Secret defaults are
hidden like any other secret. A section read straight from configuration (`GetSection(...).Get<T>()`) is not bound and lists
only the keys some source sets.

CARD-2499:

- **Only sections the binder fills.** A section counts only when the binder's configure action is registered for the same
  options type and name as its change token source. The framework also watches `Logging` for `LoggerFilterOptions` and the
  configuration root for `HostFilteringOptions`, but its own configure actions fill those, so keys such as `Logging:MinLevel` or
  `AllowEmptyHosts` are not listed with the source `default` (nothing reads them). A section our own code fills by hand beside its
  own change token source (`RefOnlyDesktop`, and `WorktreeLegacyRelease`, whose source watches the root) lists only the keys some
  source sets.
- **Defaults after PostConfigure.** The code default is the fresh instance after the options type's `PostConfigure` actions for
  that options name (`PostConfigure`, `PostConfigureAll`, `AddOptions<T>().PostConfigure`), read once when the catalog is
  built at startup, after the database overrides are read. So `Review:DemoSeedEnabled` and `Review:AllowViewerHeader`, which
  follow the environment when no source sets them, show `True` in Development and `False` elsewhere, as the server runs, and an
  override stored later is `pendingRestart` against that value. A `PostConfigure` registered as a type or factory, and a
  `Configure` action in code, are not run: such a key still shows the plain code default. A `PostConfigure` that throws is
  logged and its section keeps the defaults it had.
- **Failures are logged.** When the change token source's configuration field cannot be found (a framework upgrade), or reading the
  defaults throws, the server logs one warning and the catalog lists only the keys a source sets. A failed read is tried again on
  the next catalog read.

## Not yet

- Keys read while the server composes its services (before the database is read) take no override, and the catalog cannot
  tell them apart yet.
