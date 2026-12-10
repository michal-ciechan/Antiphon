# CARD-2187 User-set code-host login (slice 1)

Plan date: 2026-12-10. Planning base `06d0378ad0e666143dc58b9ee6f07f88174c3f8b`, which is `origin/master` at this check. Investigation `e8392abc781a18708117506ba1bef1fa19e6651f` (`docs/investigations/2026-12-10-card-2187-identity-login-mapping.md`). GitHub #97 is open (`enhancement`, `status:review`); this plan does not comment, label, or close it. No production code in this dispatch.

This plan is slice 1 only. TestDesign adopts the closed `### Checkpoints` table unless a suffix collision appears. Card platform is Any. `GET /api/runner-defaults` and `GET /api/session-runners` from this runner mirror both refused the connection on `127.0.0.1:17202`. Omit `--runner`. Omit `--platform`.

## Ground truth

Citations are this base.

| Premise | What the code does | Implication |
|---|---|---|
| Steps 2–5 of the chain are on master. | `ReviewIdentityMapper.Map` (`ReviewIdentityMapper.cs:60-95`) returns the first of override (`:110-113`), resolver (`:116-151`), declarative rule (`:154-166`), then the trimmed identity. Source strings are `override`, `resolver`, `rule`, `identity`. | Slice 1 inserts one step in front of that chain. It does not rebuild the resolver, the rule, or the cache bound. |
| The mapper is a synchronous singleton. | `AddSingleton<ReviewIdentityMapper>` (`AntiphonComposition.cs:1525`). `Map` is not async. The only production caller is the scoped viewer factory (`AntiphonComposition.cs:1586-1593`), which calls `ReviewViewer.Resolve` (`ReviewViewer.cs:64`). | A scoped `AppDbContext` cannot be injected into the mapper. The request path stays a memory read. |
| The cache is consulted before the override. | `Map` returns a live cache entry at `ReviewIdentityMapper.cs:70-72`, then calls `Override`. | A user login read after that cache would lose to a cached override for `CacheMinutes` (default 10). The user step is read before the cache. |
| `GET /api/review-me` is already flat. | `ReviewViewerDto.Identity` and `LoginSource` (`ReviewDtos.cs:586-591`). `ToDto` copies them (`ReviewViewer.cs:106`). Client type `reviewEngine.ts:975-983`. | Do not introduce the issue's nested `logins.{host}` on this DTO. |
| The API map omits those fields. | `docs/antiphon-api.md:1575` lists `{ login, displayName, teams, maySaveInstanceWorkflow, traceViewerUrl? }`. `docs/features/012-review-engine/api.md:514` does not name `identity` or `loginSource`. | Slice 1 updates both rows. |
| There is no `/api/me/identities`. | No route, type, or store. The per-viewer neighbor is deck preference only: `ReviewUserPreference` keyed by the already-mapped login (`ReviewUserPreference.cs:8-13`, `ReviewUserPreferenceStore` at `ReviewDeckStore.cs:242-259`), `PUT /api/review-preferences` (`ReviewRunEndpoints.cs:624-626`). | That key is the answer this slice is computing. It is the wrong key. |
| GitHub sign-in and a BYOA key skip the mapper. | Sign-in returns `code-host sign-in` (`ReviewViewer.cs:56-58`). A key returns `ByoaAuth.LoginSource` (`"byoa key"`, `ByoaAuth.cs:53`) at `ReviewViewer.cs:46-53`. | Those two viewers can read the facts and cannot store a login. |
| The profile does not show the source. | `UserMenu.tsx:37-75` reads `GET /api/review-auth/status` only. Nothing in `client/` reads `loginSource`. | The menu reads `GET /api/review-me` and shows `identity` and `loginSource`. |
| An unlisted `/api` route is refused to a BYOA key. | `ByoaRouteScopes` (`ByoaRouteScopes.cs:22-31`). Sign-in is already denied (`:41`). `GET /api/review-me` is `reviews.read` (`:136`). | The new routes are explicit deny rows, same group as sign-in. |
| The server migrates before it listens. | `Database.Migrate()` at `server/Program.cs:265`, then the host starts. | The new table is applied by the server restart that loads the new process. |

## Decisions

- **D-1. New table `ReviewViewerIdentities`, not a column on `ReviewUserPreferences`.** One row per identity per host. Columns: `Identity` varchar(200), `Host` varchar(32), `Login` varchar(200), `UpdatedAt` timestamptz. Primary key `(Identity, Host)`. The store writes `Identity` and `Host` as trim + `ToLowerInvariant()`, so the case-sensitive unique key is enough and `First.Last` updates the `first.last` row. `Login` keeps the typed casing. Additive: a new table only, no change to an existing table, no backfill. The previous server ignores the table. `Down` drops this table. Scaffold name `AddReviewViewerIdentities`. The id must sort after `20261210083750_AddSessionCompactionFacts`. No new file under `tests/Antiphon.Migrations.Tests`.
- **D-2. A singleton catalog, read before the cache.** `IReviewViewerIdentityCatalog.TryGet(identity, host)` lives in `ReviewIdentityMapper.cs`. `ReviewIdentityMapper` gains an optional last constructor argument `IReviewViewerIdentityCatalog? catalog = null`, so every current caller keeps compiling. `Map` trims the identity, resolves the host as it does today, and on an empty identity returns `("", "identity")` without asking the catalog. Otherwise `TryGet` hits return `new ReviewMappedLogin(login, "user")` and do not read or write `_cache`. A miss falls through to today's cache, override, resolver, rule, and identity. Source `user` is never cached: a clear must see the override on the next call, including an override cached before the user login was set. Lookup comparer is ordinal ignore-case on both parts of the key.
- **D-3. The catalog is filled from the table without a database call on `Map`.** `ReviewViewerIdentityCatalog` is a singleton `IHostedService`. `StartAsync` loads every row after startup migration. It then reloads every 10 seconds (`RefreshInterval`, a constant, not a setting) so a second process converges. `PUT` saves, then `Set` or `Remove` on the catalog. The reload captures a generation, reads, and swaps only if the generation is unchanged, so a reload that started before `Set` cannot drop it. A failed reload leaves the previous snapshot and is logged without row contents.
- **D-4. `GET` and `PUT /api/me/identities` are the viewer's own rows.** No identity field in the body. The key is `viewer.Identity`. Host omitted means `Review:Identity:DefaultHost` (`github` unless configured otherwise). Slice 1 accepts only host `github` (ignore-case). Any other host, including a changed default, is 400 `identity_host_unsupported`.

  `GET` returns 200 `{ identity, canEdit, items: [{ host, login, updatedAt }] }` and `Cache-Control: no-store`. `items` is empty when this identity has no row.

  `PUT` body `{ host?, login? }`. 200 with the same document. `login` null, missing, or whitespace clears the row. A non-empty login is trimmed and must match `^[A-Za-z0-9]([A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}$` (GitHub: 1 to 39 characters, letters, digits, hyphens, no leading, trailing, or doubled hyphen). Anything else is 400 `identity_login_invalid` via `BadRequestException`, the same status `PUT /api/review-preferences` uses. Request size limit 4 KB, same as that route. Both routes use `.AllowRepositoryReview()`.
- **D-5. Who may write.** `canEdit` is true only when `LoginSource` is `user`, `override`, `resolver`, `rule`, or `identity`. `code-host sign-in` makes `PUT` 409 `identity_login_from_code_host` (`ConflictException`) and `GET` returns `canEdit: false` with empty `items`. `byoa key` makes `PUT` 403 `identity_login_not_for_byoa` (`ForbiddenException`) and the same read-only `GET`. The route table also denies both methods to every key (D-9), so a key never reaches the handler.
- **D-6. No live verification in this slice.** The issue marks verification optional (GitHub OAuth, or a code posted from that account). A self-claimed login is trusted the way `Review:Identity:Overrides` and `X-Review-Viewer` are trusted: the proxy strips a client-supplied viewer header (`getting-started.md:1660-1662`). When `HeaderViewerRequiredRepoPermission` is on, GitHub is asked about the claimed login, which checks that login's permission and does not check that this identity owns it. That limit is written into the getting-started paragraph. It is not a second slice.
- **D-7. The user menu is the profile.** `UserMenu.tsx:37-75` calls `useReviewMe` (`useReview.ts:130`). Both branches show `identity` and `loginSource` when `GET /api/review-me` has them (`data-testid` `user-menu-identity`, `user-menu-login-source`). When `login` differs from `identity`, also show the mapped login (`user-menu-mapped-login`). When `GET /api/me/identities` says `canEdit`, the fallback branch shows one input prefilled from `items[0].login` (`user-menu-identity-login`) and Save (`user-menu-identity-save`). Save `PUT`s `{ login }` (empty sends null) and invalidates `reviewEngineKeys.me` and the identities query. The GitHub branch has no input. If either request has no data yet, the menu that exists today still opens. No new page.
- **D-8. `GET /api/review-me` stays the flat document already shipped.** Docs gain `identity` and `loginSource` (`user`, `override`, `resolver`, `rule`, `identity`, `code-host sign-in`, `byoa key`). The client union at `reviewEngine.ts:983` gains `'user'`. Getting-started's chain (`getting-started.md:1617-1626`) gains the user step as step 1 and drops "a login set by each user" from the not-built sentence at `:1634-1635`.
- **D-9. BYOA deny rows.** Next to the sign-in deny block (`ByoaRouteScopes.cs:41`), add `GET` and `PUT` `/api/me/identities` with `Denied: true` and the existing out-of-reach note. An unmapped route would already fail closed; the rows make the refusal the same one as sign-in. `ByoaGuideTests.Every_route_the_scope_table_names_is_registered` skips denied rows, so the deny does not require a guide mention. Do not add the route to a BYOA guide.
- **D-10. Activation is a server restart.** The process that owns the database restarts, applies the migration, and starts the catalog loader. Session runners do not restart. No new setting.

Rejected: storing the login on `ReviewUserPreferences` (the key is the mapped login). A JSON file or an in-memory-only dictionary (the per-user stores that exist are Postgres tables, and a restart would forget the login). Making `Map` async and opening `AppDbContext` on the viewer factory (the factory is synchronous and the mapper is a singleton). Caching source `user`. Nesting `logins.{host}` on `ReviewViewerDto`. A new profile page. Verifying the login with GitHub on `PUT`. Editing `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewLayer*`, or `CliProfile*`.

## Architecture

Not a new project and not a layer crossing. The mapping owner stays `ReviewIdentityMapper`. The EF store implements `IReviewViewerIdentityStore` in Infrastructure. The entity is `ReviewViewerIdentity` in Domain. The endpoint stays on `ReviewRunEndpoints`.

Deletion test for the catalog seam: it exists because `Map` is synchronous on a singleton and the store is scoped. If the seam were removed, the only production caller (`AntiphonComposition.cs:1586-1593`) would have to pass the login in, and that factory has no database. The seam stays. Callers of `Map` in production: that factory only. Tests construct the mapper directly and pass null, which is today's behavior.

## What this plan does not change

The resolver, the declarative rule, the cache bound, resolver failure handling (CARD-2195), `ReviewViewerDto`'s shape, GitHub sign-in's skip of the mapper, and the author check and Mine queue (they already compare `viewer.Login` after `Map`). No session waits for input, so this plan adds no release deadline (CARD-1083).

## Slices

### S1 — user-set login, consulted before overrides, and the menu

Commit order on `feat/card-task-6a9ec558`. Checkpoints run at the S1 tip, after commit 4.

1. **Red.** Add `IReviewViewerIdentityCatalog` and the optional constructor parameter. Store the reference. Do not read it in `Map`. Add `A_user_set_login_beats_an_override` to `ReviewIdentityMapperTests`. Commit this before the read. The red command is unlisted (below) because a TUnit `Expect` cannot record an expected failure.
2. **Mapper.** Read the catalog before the cache, as D-2. The red test goes green. Add the other three mapper tests.
3. **Store, routes, server tests.** Entity, `ReviewEngineModel` configuration beside `ReviewUserPreference` (`ReviewEngineModel.cs:312-318`), scaffolded migration, store, catalog hosted service, service, the two routes, the two BYOA deny rows, composition registration next to the mapper singleton (`AntiphonComposition.cs:1525`). Service tests and `ReviewViewerIdentityApiTests`. Schema test.
4. **Menu and docs.** `UserMenu.tsx`, `ReviewApi` (`reviewEngine.ts` interface, `httpReviewApi` at `:1550`, fake `getMe` neighbor at `fakeReviewApi.ts:1237` and the viewer at `:364-368`), getting-started, `docs/antiphon-api.md:1575`, `docs/features/012-review-engine/api.md:514`.

Files:

| File | Change |
|---|---|
| `server/Application/Review/ReviewIdentityMapper.cs` | Interface, optional catalog, user step before the cache at `:68-72`. Class comment `:15-22` names `user` first. |
| `server/Application/Review/ReviewViewerIdentityCatalog.cs` | New singleton loader, `Set`, `Remove`, generation swap. |
| `server/Application/Review/ReviewViewerIdentityService.cs` | New. Validation, clear, refusals, DTOs. |
| `server/Application/Interfaces/IReviewViewerIdentityStore.cs` | New. Find, upsert, delete, load-all. |
| `server/Infrastructure/Data/ReviewViewerIdentityStore.cs` | New. |
| `server/Domain/Entities/ReviewViewerIdentity.cs` | New. |
| `server/Infrastructure/Data/ReviewEngineModel.cs` | `DbSet` and the key, beside `:312-318`. |
| `server/Migrations/<id>_AddReviewViewerIdentities.cs` plus designer and snapshot | Scaffolded. Do not hand-write the migration. |
| `server/Api/Endpoints/ReviewRunEndpoints.cs` | `GET` and `PUT` next to review-me (`:615-626`). |
| `server/Application/Core/ByoaRouteScopes.cs` | Two deny rows next to `:41`. |
| `server/Composition/AntiphonComposition.cs` | Singleton catalog, hosted service, scoped store and service. The mapper constructor receives the catalog. |
| `server/Application/Settings/ReviewIdentitySettings.cs` | Comment at `:4-6` names the user step first. No new setting. |
| `client/src/shared/UserMenu.tsx` | D-7, inside `:37-75` and both menus. |
| `client/src/shared/UserMenu.test.tsx` | New. |
| `client/src/api/reviewEngine.ts` | `'user'` on the union (`:983`). `getIdentities` and `putIdentity` on the interface and on `httpReviewApi`. |
| `client/src/features/review/fake/fakeReviewApi.ts` | Viewer gains `identity: login` and `loginSource: 'identity'` (`:364-368`). `getIdentities` returns `canEdit: false` and empty `items`. `putIdentity` returns that same document and stores nothing. |
| `docs/antiphon-api.md` | The review-me cell at `:1575`, plus the two new rows. |
| `docs/features/012-review-engine/getting-started.md` | Chain at `:1617-1635`. |
| `docs/features/012-review-engine/api.md` | The review-me paragraph at `:514`, plus the two routes. |
| `tests/Antiphon.Tests/Review/ReviewIdentityMapperTests.cs` | Four methods. |
| `tests/Antiphon.Tests/Review/ReviewViewerIdentityServiceTests.cs` | New. Six methods. `[Category("Unit")]`. |
| `tests/Antiphon.Tests/Review/ReviewViewerIdentityApiTests.cs` | New. Three methods. `[Category("Integration")]`. Own `AntiphonWebAppFactory` subclass with `AllowViewerHeader` and `DefaultViewerLogin` `ops`. Not `ReviewEndToEndApiTests.Factory`. |
| `tests/Antiphon.Server.Persistence.Tests/Migrations/ReviewViewerIdentitySchemaTests.cs` | New. One method. `[Category("Integration")]`. Namespace `Antiphon.Tests.Migrations`. |

Mapper tests, all on `ReviewIdentityMapperTests`. The catalog fake records whether `TryGet` was called.

- `A_user_set_login_beats_an_override`. Override `first.last` / `github` = `flast-gh`. Resolver URL set, handler would return `from-resolver`. Catalog returns `flast-mine`. Assertion: `mapper.Map("first.last").ShouldBe(new ReviewMappedLogin("flast-mine", "user"))`. Resolver `Calls` stays empty.
- `A_cleared_user_login_uses_the_override`. Same override. First `Map` caches `flast-gh` / `override`. Catalog then answers `flast-mine`; `Map` is `user`. Catalog then misses; `Map` is `flast-gh` / `override` with no resolver call.
- `An_empty_identity_does_not_read_a_user_login`. Catalog would answer. `Map("   ")` is `("", "identity")` and `TryGet` was not called.
- `A_user_login_matches_ignoring_case`. Catalog stored under `first.last` / `github`. `Map("First.Last")` is `flast-mine` / `user`.

Service tests:

- `A_valid_github_login_is_stored_and_published`. Viewer identity `First.Last`, source `identity`. `PUT` `{ login: "flast-mine" }` upserts host `github` and login `flast-mine`, then the catalog `TryGet("FIRST.LAST", "GitHub")` is `flast-mine`. Response `canEdit` true, one item.
- `An_empty_login_clears_the_row`. A stored row, then `{ login: "  " }`, deletes it and `TryGet` misses. `{ }` does the same.
- `A_login_with_a_dot_is_refused`. `{ login: "first.last" }` throws `BadRequestException` with code `identity_login_invalid`. The store is not written. Also `"-ab"`, `"ab-"`, `"a--b"`, and a 40-character login.
- `A_code_host_sign_in_cannot_store_a_login`. Source `code-host sign-in` throws `ConflictException` code `identity_login_from_code_host`. `GET` has `canEdit` false and empty `items`.
- `A_byoa_viewer_cannot_store_a_login`. Source `byoa key` throws `ForbiddenException` code `identity_login_not_for_byoa`.
- `A_byoa_key_is_kept_off_the_route`. `ByoaRouteScopes.Resolve("GET", "/api/me/identities").Denied` and the same for `PUT` are true.

API tests. Each test uses its own identity and its own override key, so a parallel run inside the class does not share a row. The header is `X-Review-Viewer`.

- `A_saved_login_beats_the_override_and_a_clear_restores_it`. Viewer `c2187.first`. Override `c2187.first` / `github` = `flast-gh`. `PUT` `{ login: "flast-mine" }` is 200. `GET /api/review-me` has login `flast-mine` and `loginSource` `user`. `GET /api/me/identities` has that item and `canEdit` true. `PUT` `{ login: null }` then review-me is `flast-gh` / `override` and `items` is empty.
- `A_login_with_a_dot_is_refused_and_the_override_stands`. Viewer `c2187.second`. Override `c2187.second` / `github` = `flast-gh`. `PUT` `{ login: "first.last" }` is 400 and the problem code is `identity_login_invalid`. review-me stays `flast-gh` / `override`.
- `Another_viewers_identity_is_not_visible`. Viewer `c2187.third` saves `flast-mine`. `GET /api/me/identities` with `X-Review-Viewer: c2187.other` has identity `c2187.other` and empty `items`.

Schema test `Review_viewer_identities_round_trip_and_collapse_case`. After the isolated schema migrates, the applied ids contain `_AddReviewViewerIdentities`. `information_schema.columns` contains `ReviewViewerIdentities.Identity:character varying:NO`, `Host`, `Login`, and `UpdatedAt:timestamp with time zone:NO`. Upsert `First.Last` / `GitHub` / `flast-mine`, then upsert `first.last` / `github` / `flast-two`. One row remains, identity `first.last`, host `github`, login `flast-two`. Delete removes it.

Client tests in `UserMenu.test.tsx`, `forceReviewApiMode('http')` the way `ReviewCheckPage.test.tsx:77` does, MSW, `renderWithProviders`.

- `the header menu shows the identity and the source`. Auth status `{ mode: 'None', signedIn: false }`. review-me `{ login: 'flast-mine', identity: 'first.last', loginSource: 'user', displayName: null, teams: [] }`. Identities `{ identity: 'first.last', canEdit: true, items: [{ host: 'github', login: 'flast-mine', updatedAt: '2026-12-10T00:00:00Z' }] }`. Open `user-menu`. The three test ids show `first.last`, `user`, and `flast-mine`.
- `a GitHub sign-in shows the source and no editor`. Auth status `{ mode: 'GitHub', signedIn: true, login: 'flast', displayName: 'F Last' }`. review-me `{ login: 'flast', identity: 'flast', loginSource: 'code-host sign-in', displayName: 'F Last', teams: [] }`. Identities `canEdit: false`, empty `items`. The menu shows `flast` and `code-host sign-in`. `user-menu-identity-login` is absent.
- `save sends the typed login`. The first fixture. Replace the input with `flast-other` and click `user-menu-identity-save`. The PUT body is `{ login: 'flast-other' }`.

Red witness, committed in S1 commit 1, run before commit 2. Unlisted because the checkpoint `Expect` column has no expected-failure value for TUnit. Reason: that red witness. Native `bin/` and `obj/`. No `-o`, `--output`, or `OutputPath`.

```text
scripts/antiphon build-slot --label c2187-identity-red -- dotnet run --project tests/Antiphon.Tests -- --treenode-filter "/*/*/ReviewIdentityMapperTests/A_user_set_login_beats_an_override"
```

Exact failing assertion:

```csharp
mapper.Map("first.last").ShouldBe(new ReviewMappedLogin("flast-mine", "user"));
```

Actual on that commit: `ReviewMappedLogin { Login = flast-gh, Source = override }`. The catalog is stored and not read, and the override at `ReviewIdentityMapper.cs:110-113` still wins.

### Later slices (not planned here)

- **S2. Reverse lookup.** Code-host login back to identity for owners, assignment, and notifications. `Map` is one direction (`ReviewIdentityMapper.cs:60`). Medium.
- **S3. Admin view.** Identities seen, resolved logins, source, and a way to add an override. Overrides are configuration only (`ReviewIdentitySettings.cs:12-13`). Medium.
- **S4. C# script rule.** Off by default, `string Map(string identity, string host)`, sandboxed. No `CSharpScript` in this tree. `Review:ScriptExtensionsEnabled` is the review-check backend (`AntiphonComposition.cs:1511-1515`), not this hook. Large.

## Existing tests affected

[CARD-1782](../../testing-and-build.md#impacted-classes-card-1782). A migration selects `migrations` and `persistence-model-checks`. `server/Api/Endpoints/ReviewRunEndpoints.cs` and `client/src/api/**` select `contracts` (`ContractSnapshotTests`). No operation-label catalogue entry: these routes are ordinary review reads and writes, and the preference route is the neighbor. No remote script and no statement budget. No public field is added to `ReviewViewerDto`.

`ReviewIdentityMapperTests` has eight `[Test]` methods at this base and no `[Arguments]`. `AppDbContextModelTests` has ten `[Test]` methods. `ReviewTrustedProxyViewerTests` constructs the mapper without the new argument and stays green because the parameter is optional.

Under the 2026-11-30 rule, Code runs the checkpoint table, not the migrations lane and not `ContractSnapshotTests`. The persistence row includes `AppDbContextModelTests` because `Current_model_matches_migration_snapshot` is the check that the scaffolded snapshot matches the model (`AppDbContextModelTests.cs:18-22`). Code still runs `scripts/antiphon impacted-classes --path <touched paths> --json` and quotes the kinds it returns.

Suffix check at this base: the only class ending in `ReviewIdentityMapperTests` is that class. `ReviewViewerIdentityServiceTests`, `ReviewViewerIdentityApiTests`, and `ReviewViewerIdentitySchemaTests` are new names.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards). No duration here is a measured p95. There is no timing sample for these classes at `06d0378ad0e666143dc58b9ee6f07f88174c3f8b`. The figures are provisional. The first green receipt replaces them. A row whose wall time exceeds 30 minutes is a Debug timing task with the receipt. It is not a reason to rerun unleased or to widen a timeout.

Selection is the new mapper and service methods, the eight existing mapper methods, the three new API methods, the ten model methods, the one schema method, and the three Vitest tests. Projects: `tests/Antiphon.Tests`, `tests/Antiphon.Server.Persistence.Tests`, and the client via `scripts/antiphon test-client`. No messaging batch and no git batch. `Antiphon.Tests` and `Antiphon.Agents.Pty.Tests` are not paired in this table.

Phases. CP-1 has no container, no migration, and no host. Its cost is the `Antiphon.Tests` build; the eighteen methods are in-memory. CP-2 starts one `AntiphonWebAppFactory` for the class and one `TestDbFixture` clone. CP-3 is the persistence project build and in-memory model checks (`NewContext`, no database). CP-4 is one clone and a handful of queries. CP-5 is typecheck, lint of `client/src/shared`, then Vitest. `npm ci` is once per worktree when `client/node_modules` is missing, reported separately, and is not part of `EstimatedMinutes`. Build and slot wait are recorded apart from the test body. Unavailable phases stay unknown, not zero. Recording is the checkpoint TRX, the tool's phase lines, and for CP-5 `logs/client-tests.log` (`CLIENT TESTS EXIT CODE`).

Timeouts. Add no `[Timeout]` and no per-file Vitest override. The client budget stays `testTimeout: 20_000` in `client/vite.config.ts`. Do not pass `--row-timeout`. Do not emit `totalTimeoutMinutes`. The importer's 15-minute floor and 3× estimate are CARD-1720 facts, not this budget.

`EstimatedMinutes` is provisional wall clock including the build when the row builds. CP-1 uses 12 because a filtered `Antiphon.Tests` build is the cost. CP-2 uses 15 for one web factory and one clone. CP-3 uses 8 for the persistence build. CP-4 uses 8 for the clone. CP-5 uses 6, the nearest client shape (CARD-2388 CP-1). None is over 30 minutes. The column sum is the ordinary Code floor: 49 minutes. A Code dispatch's `--expect-about` is that floor plus authoring. Authoring for this one slice is about 90 minutes, so `--expect-about` is 139 minutes.

R10. CP-1, CP-3, and CP-5 start no child process beyond the test host and Vitest. CP-2 and CP-4 use the existing PostgreSQL fixture. No headed browser and no real GitHub call.

## Verification design

Closed list. One row per build and filter. Run each row once through `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-10-card-2187-identity-login-slice-plan.md --expected-source-sha <committed HEAD> --rows CP-n`, after S1 commit 4. A red row is fixed and that same row is rerun. The unlisted red command above is the only command outside the table, and only at S1 commit 1. Direct builds use native output. Checkpoint builds use the isolated directories below, each ending in a forward slash.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | S1 | tests/Antiphon.Tests -> bin-c2187-identity/ | user-login-unit | `/*/Antiphon.Tests.Review/(ReviewIdentityMapperTests*)\|(ReviewViewerIdentityServiceTests*)/*` | V-1, V-2, R-1 | all listed, 0 failed | 18 | 12 | true |
| CP-2 | S1 | CP-1 | user-login-api | `/*/*/ReviewViewerIdentityApiTests/*` | V-3 | all listed, 0 failed | 3 | 15 | true |
| CP-3 | S1 | tests/Antiphon.Server.Persistence.Tests -> bin-c2187-model/ | identity-model | `/*/*/AppDbContextModelTests/*` | R-2 | all listed, 0 failed | 10 | 8 | true |
| CP-4 | S1 | CP-3 | identity-schema | `/*/*/ReviewViewerIdentitySchemaTests/*` | V-4 | all listed, 0 failed | 1 | 8 | true |
| CP-5 | S1 | n/a | user-menu | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/shared src/shared/UserMenu.test.tsx` | V-5 | `CLIENT TESTS EXIT CODE: 0`; 3 passed, 0 failed | n/a | 6 | true |

Vitest paths are relative to `client/`. `--typecheck-project` is the app project (`client/tsconfig.app.json` includes `src`, so the API and fake edits are typechecked). `--lint-path` is one path, so lint is `client/src/shared` (the menu and its test). Flags are `--flag value`.

Coverage:

- **V-1.** A catalog login beats an override, is not cached, ignores an empty identity, and matches ignore-case. Red assertion is the `ShouldBe` quoted above.
- **V-2.** The service stores, clears, refuses a dotted login, refuses code-host sign-in, refuses a BYOA viewer, and the route table denies both methods.
- **V-3.** Through the host, `PUT` changes the next `GET /api/review-me`, a clear restores the override, a dotted login does not, and another identity does not see the row.
- **V-4.** The new table round-trips and two casings are one row.
- **V-5.** The menu shows identity and loginSource, GitHub sign-in has no editor, and Save sends the typed login.
- **R-1.** The eight existing mapper tests still pass with a null catalog.
- **R-2.** The EF snapshot matches the model after the scaffold.

### Cost

Ordinary floor is 12 + 15 + 8 + 8 + 6 = 49 minutes. No row is over 30 minutes. No Debug task.

## Mutation pack

SourceLanding, after Review. Not part of the checkpoint table. Method-scoped. One at a time, restored between them. A build or fixture failure is not a red. Each red and each green is one `scripts/antiphon build-slot` around `dotnet run --project tests/Antiphon.Tests -- --treenode-filter "<filter>"`, native output.

- **PC-1, catalog skipped.** In `ReviewIdentityMapper.Map`, delete the `TryGet` branch so the override runs. Filter `/*/*/ReviewIdentityMapperTests/A_user_set_login_beats_an_override`. Red: `ShouldBe(new ReviewMappedLogin("flast-mine", "user"))` was `("flast-gh", "override")`. Restore. Green: that record, exit 0.
- **PC-2, user answer cached.** On the user hit, `Store` the `user` answer in `_cache` before returning. Filter `/*/*/ReviewIdentityMapperTests/A_cleared_user_login_uses_the_override`. Red: after the clear, the result is still `("flast-mine", "user")` instead of `("flast-gh", "override")`. Restore. Green: the override record, exit 0.
- **PC-3, shape check skipped.** In the service, accept any non-empty trimmed login and skip the regex. Filter `/*/*/ReviewViewerIdentityServiceTests/A_login_with_a_dot_is_refused`. Red: no `BadRequestException`, the dotted login is stored. Restore. Green: code `identity_login_invalid`, exit 0.

PC-1 and PC-2 edit the same method, so they cannot be batched. PC-3 is a different file and still runs alone.
