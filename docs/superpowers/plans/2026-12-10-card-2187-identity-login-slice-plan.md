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
| `tests/Antiphon.Tests/Review/ReviewViewerIdentityServiceTests.cs` | New. Seven methods. `[Category("Unit")]`. |
| `tests/Antiphon.Tests/Review/ReviewViewerIdentityCatalogTests.cs` | New. Two methods. `[Category("Unit")]`. |
| `tests/Antiphon.Tests/Review/ReviewViewerIdentityApiTests.cs` | New. Three methods. `[Category("Integration")]`. Own `AntiphonWebAppFactory` subclass with `AllowViewerHeader` and `DefaultViewerLogin` `ops`. Not `ReviewEndToEndApiTests.Factory`. `[ClassDataSource(..., Shared = SharedType.PerClass)]`, one factory and one clone for the class. |
| `tests/Antiphon.Server.Persistence.Tests/Migrations/ReviewViewerIdentitySchemaTests.cs` | New. One method. `[Category("Integration")]`. Namespace `Antiphon.Tests.Migrations`. |

Mapper tests, all on `ReviewIdentityMapperTests`. The catalog fake records whether `TryGet` was called.

- `A_user_set_login_beats_an_override`. Override `first.last` / `github` = `flast-gh`. Resolver URL set, handler would return `from-resolver`. Catalog returns `flast-mine`. The first assertion is `mapper.Map("first.last").ShouldBe(new ReviewMappedLogin("flast-mine", "user"))`. Resolver `Calls` stays empty and is the second assertion.
- `A_cleared_user_login_uses_the_override`. Same override. First `Map` caches `flast-gh` / `override`. Catalog then answers `flast-mine`; `Map` is `user`. Catalog then misses; `Map` is `flast-gh` / `override` with no resolver call.
- `An_empty_identity_does_not_read_a_user_login`. Catalog would answer. The first assertion is `Map("   ")` equals `("", "identity")`. The second is that `TryGet` was not called.
- `A_user_login_matches_ignoring_case`. Catalog stored under `first.last` / `github`. No override and no rule. `Map("First.Last")` is `flast-mine` / `user`. A case-sensitive miss is `("First.Last", "identity")`.

Service tests:

- `A_valid_github_login_is_stored_and_published`. Viewer identity `First.Last`, source `identity`. `PUT` `{ login: "flast-mine" }` upserts host `github` and login `flast-mine`, then the catalog `TryGet("FIRST.LAST", "GitHub")` is `flast-mine`. Response `canEdit` true, one item.
- `An_empty_login_clears_the_row`. A stored row, then `{ login: "  " }`, deletes it and `TryGet` misses. `{ }` does the same.
- `A_login_with_a_dot_is_refused`. `{ login: "first.last" }` throws `BadRequestException` with code `identity_login_invalid`. The store is not written. Also `"-ab"`, `"ab-"`, `"a--b"`, and a 40-character login.
- `A_code_host_sign_in_cannot_store_a_login`. Source `code-host sign-in` throws `ConflictException` code `identity_login_from_code_host`. `GET` has `canEdit` false and empty `items`.
- `A_byoa_viewer_cannot_store_a_login`. Source `byoa key` throws `ForbiddenException` code `identity_login_not_for_byoa`.
- `A_byoa_key_is_kept_off_the_route`. `ByoaRouteScopes.Resolve("GET", "/api/me/identities").Denied` and the same for `PUT` are true. `Mapped` is also true. An unmatched `/api` path is `Mapped` false and `Denied` false (`ByoaRouteScopes.cs:258-259`), so the assertion is the explicit deny, not merely fail-closed.
- `An_unsupported_host_is_refused`. `{ host: "gitlab", login: "flast-mine" }` throws `BadRequestException` code `identity_host_unsupported` and the store is not written. The same call with the host omitted, while `Review:Identity:DefaultHost` is `gitlab`, throws that same code.

Catalog tests, `ReviewViewerIdentityCatalogTests`, namespace `Antiphon.Tests.Review`. The hosted loop calls one synchronous reload iteration. Tests call that iteration. They do not wait `RefreshInterval`. A fake store returns rows or throws. `Set` bumps the generation the in-flight iteration captured.

- `A_reload_that_started_before_set_does_not_drop_it`. The read returns `first.last` / `github` / `flast-old`. After that read and before the swap, `Set` publishes `flast-new`. `TryGet("FIRST.LAST", "GitHub")` is `flast-new`.
- `A_failed_reload_keeps_the_previous_snapshot`. `Set` has published `flast-mine`. The reload read throws. `TryGet` is still `flast-mine`. The log line has no login text.

API tests. Each test uses its own identity and its own override key, so a parallel run inside the class does not share a row. The header is `X-Review-Viewer`.

- `A_saved_login_beats_the_override_and_a_clear_restores_it`. Viewer `c2187.first`. Override `c2187.first` / `github` = `flast-gh`. `PUT` `{ login: "flast-mine" }` is 200. `GET /api/review-me` has login `flast-mine` and `loginSource` `user`. `GET /api/me/identities` has that item and `canEdit` true. That identities response, and the empty one after the clear, send `Cache-Control: no-store`. The header assertion is last. `PUT` `{ login: null }` then review-me is `flast-gh` / `override` and `items` is empty.
- `A_login_with_a_dot_is_refused_and_the_override_stands`. Viewer `c2187.second`. Override `c2187.second` / `github` = `flast-gh`. `PUT` `{ login: "first.last" }` is 400 and the problem code is `identity_login_invalid`. review-me stays `flast-gh` / `override`.
- `Another_viewers_identity_is_not_visible`. Viewer `c2187.third` saves `flast-mine`. `GET /api/me/identities` with `X-Review-Viewer: c2187.other` has identity `c2187.other` first, then empty `items`, then `Cache-Control: no-store`.

Schema test `Review_viewer_identities_round_trip_and_collapse_case`. After the isolated schema migrates, the applied ids contain `_AddReviewViewerIdentities`. The column query is the concatenation `table_name || ':' || column_name || ':' || data_type || ':' || is_nullable` used by `ReviewStoredCredentialSchemaTests`, and it contains `ReviewViewerIdentities:Identity:character varying:NO`, `ReviewViewerIdentities:Host:character varying:NO`, `ReviewViewerIdentities:Login:character varying:NO`, and `ReviewViewerIdentities:UpdatedAt:timestamp with time zone:NO`. Upsert through the store: `First.Last` / `GitHub` / `flast-mine`, then `first.last` / `github` / `flast-two`. One row remains, identity `first.last`, host `github`, login `flast-two`. Delete removes it. After that round trip, and without executing `Down`, `IMigrationsAssembly` for the id ending `_AddReviewViewerIdentities` has `DownOperations` equal to one `DropTableOperation` whose name is `ReviewViewerIdentities`.

Client tests in `UserMenu.test.tsx`, `forceReviewApiMode('http')` the way `ReviewCheckPage.test.tsx:77` does, MSW, `renderWithProviders`.

- `the header menu shows the identity and the source`. Auth status `{ mode: 'None', signedIn: false }`. review-me `{ login: 'flast-mine', identity: 'first.last', loginSource: 'user', displayName: null, teams: [] }`. Identities `{ identity: 'first.last', canEdit: true, items: [{ host: 'github', login: 'flast-mine', updatedAt: '2026-12-10T00:00:00Z' }] }`. Open `user-menu`. The three test ids show `first.last`, `user`, and `flast-mine`.
- `a GitHub sign-in shows the source and no editor`. Auth status `{ mode: 'GitHub', signedIn: true, login: 'flast', displayName: 'F Last' }`. review-me `{ login: 'flast', identity: 'flast', loginSource: 'code-host sign-in', displayName: 'F Last', teams: [] }`. Identities `canEdit: false`, empty `items`. The menu shows `flast` and `code-host sign-in`. `user-menu-identity-login` is absent.
- `save sends the typed login`. The first fixture. Replace the input with `flast-other` and click `user-menu-identity-save`. The PUT body is `{ login: 'flast-other' }`.

Red witness, committed in S1 commit 1, run before commit 2. Unlisted because the checkpoint `Expect` column has no expected-failure value for TUnit. Reason: that red witness. Native `bin/` and `obj/`. No `-o`, `--output`, or `OutputPath`.

```text
scripts/antiphon build-slot --label c2187-identity-red -- dotnet run --project tests/Antiphon.Tests '-p:UseAppHost=false' -- --treenode-filter "/*/*/ReviewIdentityMapperTests/A_user_set_login_beats_an_override"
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

`ReviewIdentityMapperTests` has eight `[Test]` methods at this base and no `[Arguments]`. `AppDbContextModelTests` has ten `[Test]` methods. `Legacy_optional_columns_remain_nullable` has twelve `[Arguments]` rows, so the class executes 21 results (9 unparameterized methods plus those 12). `ReviewTrustedProxyViewerTests` has six `[Test]` methods and constructs the mapper without the new argument. It stays green because the parameter is optional.

Under the 2026-11-30 rule, Code runs the checkpoint table, not the migrations lane and not `ContractSnapshotTests`. The persistence row includes `AppDbContextModelTests` because `Current_model_matches_migration_snapshot` is the check that the scaffolded snapshot matches the model (`AppDbContextModelTests.cs:18-22`). Code still runs `scripts/antiphon impacted-classes --path <touched paths> --json` and quotes the kinds it returns.

Suffix check at this base: the only class ending in `ReviewIdentityMapperTests` is that class. `ReviewViewerIdentityServiceTests`, `ReviewViewerIdentityCatalogTests`, `ReviewViewerIdentityApiTests`, and `ReviewViewerIdentitySchemaTests` are new names.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards). No duration here is a measured p95. There is no timing sample for these classes at `06d0378ad0e666143dc58b9ee6f07f88174c3f8b`. The figures are provisional. The first green receipt replaces them. A row whose wall time exceeds 30 minutes is a Debug timing task with the receipt. It is not a reason to rerun unleased or to widen a timeout.

Selection is 12 mapper methods (8 existing plus 4 new), 7 service methods, 2 catalog methods, 3 API methods, 21 model results, 1 schema method, and 3 Vitest tests. Projects: `tests/Antiphon.Tests`, `tests/Antiphon.Server.Persistence.Tests`, and the client via `scripts/antiphon test-client`. No messaging batch and no git batch. `Antiphon.Tests` and `Antiphon.Agents.Pty.Tests` are not paired in this table.

Phases. CP-1 has no container, no migration, and no host. Its cost is the `Antiphon.Tests` build; the 21 methods are in-memory. CP-2 starts one `AntiphonWebAppFactory` for the class and one `TestDbFixture` clone. CP-3 is the persistence project build and in-memory model checks (`NewContext`, no database). CP-4 is one clone and a handful of queries. CP-5 is typecheck, lint of `client/src/shared`, then Vitest. `npm ci` is once per worktree when `client/node_modules` is missing, reported separately, and is not part of `EstimatedMinutes`. Build and slot wait are recorded apart from the test body. Unavailable phases stay unknown, not zero. Recording is the checkpoint TRX, the tool's phase lines, and for CP-5 `logs/client-tests.log` (`CLIENT TESTS EXIT CODE`).

Timeouts. Add no `[Timeout]` and no per-file Vitest override. The client budget stays `testTimeout: 20_000` in `client/vite.config.ts`. Do not pass `--row-timeout`. Do not emit `totalTimeoutMinutes`. The importer's 15-minute floor and 3× estimate are CARD-1720 facts, not this budget.

`EstimatedMinutes` is provisional wall clock including the build when the row builds. CP-1 uses 12 because a filtered `Antiphon.Tests` build is the cost. CP-2 uses 15 for one web factory and one clone. CP-3 uses 8 for the persistence build. CP-4 uses 8 for the clone. CP-5 uses 6, the nearest client shape (CARD-2388 CP-1). None is over 30 minutes. The column sum is the ordinary Code floor: 49 minutes. A Code dispatch's `--expect-about` is that floor plus authoring. Authoring for this one slice is about 90 minutes, so `--expect-about` is 139 minutes.

R10. CP-1, CP-3, and CP-5 start no child process beyond the test host and Vitest. CP-2 and CP-4 use the existing PostgreSQL fixture. No headed browser and no real GitHub call.

## Verification design

Closed list. One `### Checkpoints` table. Run each row once through `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-10-card-2187-identity-login-slice-plan.md --expected-source-sha <committed HEAD> --rows CP-n`, after S1 commit 4. Head mode. The checkpoint tool takes its own slot; do not wrap that command in `build-slot`. Start a row only when the one-minute load is below 16. A row already admitted keeps running if the load later rises. Exit 75 means wait. Exit 4 means the row did not run. A red row is fixed and that same row is rerun. The unlisted red command above is the only command outside the table, and only at S1 commit 1. On this Linux runner that command keeps `'-p:UseAppHost=false'`. Direct builds use native `bin/` and `obj/`. Checkpoint builds use `bin-c2187-identity/` and `bin-c2187-model/`, each ending in a forward slash.

Classification. Mapper, service, catalog, and `AppDbContextModelTests` are `Unit`. API and schema tests are `Integration`. None are `Slow`. The client row is Vitest. No new `[Timeout]`.

### Inspection

| Body | Boundary |
|---|---|
| `ReviewIdentityMapper.cs:60-95`, cache `:70-72`, `Override` `:110-113`, constructor `:49-58` | V-1, V-2, V-3, V-4, R-1, PC-1, PC-2, PC-4, PC-5. Red witness confirmed below. |
| `ReviewIdentitySettings.cs:10-13` | Default host `github`. Override lookup is already ordinal ignore-case. |
| `ReviewViewer.cs:46-64` | BYOA returns before `Map` with source `byoa key`. Code-host sign-in returns before `Map`. The header path calls `Map`. V-7. |
| `ByoaRouteScopes.cs:36-41`, `:136`, `:239-259` | No rule matches `/api/me/identities`. An unmatched `/api` path is `Mapped` false and `Denied` false. V-5, PC-8. |
| `ByoaGuideTests.cs:95-110` | `Every_route_the_scope_table_names_is_registered` skips `Denied` rows. Excluded from the table. |
| `ReviewEngineModel.cs:312-318` | Preference entity stays keyed by login. The new entity is configured beside it. R-2, V-8. |
| `AppDbContextModelTests.cs:18-94` | Ten `[Test]` methods. Twelve `[Arguments]` on `Legacy_optional_columns_remain_nullable`. R-2 floor is 21 results. |
| `LegacyMigrationChain.cs:33-36`, `Program.cs:264-265` | Rollback conclusion below. Not a V row. |
| `layers.txt:19-21` and `:27`, `C1729LayeringGuardTests` | Placement exclusion below. |
| `SessionTranscriptSummaryMigrationInvariantTests` | Reads the summary entity and the baseline only. Excluded. |
| `ContractSnapshotTests` | No `review-me` snapshot. Excluded. |
| `UserMenu.tsx:37-75`, `reviewEngine.ts:983`, `fakeReviewApi.ts:364-368` | V-9. The menu does not read `review-me` today. The union has no `'user'`. |
| `ReviewStoredCredentialSchemaTests.cs:30-35`, `20261210083750_AddSessionCompactionFacts.cs:68-72` | Column concatenation and a `Down` that is one `DropTable`. V-8, PC-13. |
| `ReviewIdentityMapperTests` (eight methods), `ReviewTrustedProxyViewerTests` (six) | R-1 covers the mapper class. The proxy class is excluded. |

Red witness, confirmed. `Map("first.last")` with override `first.last` / `github` = `flast-gh` returns `ReviewMappedLogin { Login = flast-gh, Source = override }` while the catalog is stored and unread. `Override` returns before `Resolve`, so the resolver `Calls` list stays empty on that red commit too. The expected value stays `new ReviewMappedLogin("flast-mine", "user")`. The `ShouldBe` is the first assertion so the red witness fails there.

### Delivery inventory

No message queue, no session input, and no Sent or ack. Two in-process paths replace a queue.

The request path: `PUT /api/me/identities` writes the row, then `Set` or `Remove` on the catalog. The recipient is the next `GET /api/review-me` for that same `X-Review-Viewer` identity. V-7 is that producer-to-recipient proof on the real host. The durable identity is the viewer header. The receipt is `login` plus `loginSource` on that response. A second `PUT` while a row exists is the already-eligible case (the schema double upsert and the API clear). There is no enqueue.

The reload path: `StartAsync` and the 10-second iteration read the store and swap the snapshot. V-6 drives one iteration with a fake store. That fake is the declared substitute for a second process. The in-flight iteration against `Set` is the busy case. A store read that throws is the crash case. V-6 requires the previous snapshot to remain and the log to omit the login. A missing `TryGet` after that iteration is missing recipient evidence.

### Migration and rollback

The model snapshot is `AppDbContextModelTests.Current_model_matches_migration_snapshot` (`HasPendingModelChanges` is false). That method is one of the 21 results in CP-3. The scaffolded migration, designer, and `AppDbContextModelSnapshot.cs` stay together. The id sorts after `20261210083750_AddSessionCompactionFacts`. Do not hand-write the migration. Do not add a file under `tests/Antiphon.Migrations.Tests`.

`Down` drops only `ReviewViewerIdentities`. It does not throw. A throw fails every test that rewinds a tip clone past this id. Production never runs `Down`. V-8 reads `DownOperations` and does not execute them. The nearest generated shape is `AddSessionCompactionFacts`, whose `Down` is one `DropTable` of the table that `Up` created.

A rollback to the previous build leaves the new table in place. `EnsureBaselineRecorded` returns as soon as the baseline id is already in `__EFMigrationsHistory` (`LegacyMigrationChain.cs:33-36`), so a later id does not raise `legacy-chain-incomplete`. `Database.Migrate` (`Program.cs:265`) applies only migrations that are in the old assembly and absent from history. It does not unapply `AddReviewViewerIdentities`. The old model has no `ReviewViewerIdentity` entity, so the old process does not read or drop the table. The old build ignores it. No test in this slice boots the old assembly. That conclusion is from those two methods.

Whole-history empty-to-tip and tip-to-tip live in `WholeMigrationHistoryTests` and are the nightly and rc migrations lane. This migration adds a table and transforms no existing rows, so it gets no predecessor data test. `MigrationWindowGuardTests` will name the id while it is inside the recent window. There is no per-migration test in `Antiphon.Migrations.Tests` to delete when it leaves the window.

### Test recipe

Categories are on the classes above. CP-1 constructs the mapper and the catalog in process. The resolver double is the existing `HttpMessageHandler`. It opens no socket. Catalog tests call the reload iteration once. They do not wait 10 seconds and they do not start PostgreSQL. CP-2 shares one factory and one clone for the class. Each test uses its own viewer identity and its own override key. CP-3 calls `NewContext` and does not open a database. CP-4 takes one isolated clone. CP-5 uses `forceReviewApiMode('http')`, MSW, and `renderWithProviders`. It starts no browser.

Arrangements inside one method count as one executed result. `Min` counts TUnit results, including each `[Arguments]` row, and does not count assertions.

These payloads are unbound: **binding required after Code**. Every positive control is `higher-tier-required` with reason `binding-missing`. Bind file, context, preimage, and the assertion text at the landed sources. Local inherited phases only.

### Proves it works now

- V-1 | `A_user_set_login_beats_an_override` | unit. First assertion `ShouldBe(new ReviewMappedLogin("flast-mine", "user"))`. Second: resolver `Calls` is empty.
- V-2 | `A_cleared_user_login_uses_the_override` | unit. After the catalog miss, `Map` is `("flast-gh", "override")` and the resolver was not called. The user hit that preceded the miss is not what the clear returns.
- V-3 | `An_empty_identity_does_not_read_a_user_login` | unit. First assertion `("", "identity")`. Second: `TryGet` was not called.
- V-4 | `A_user_login_matches_ignoring_case` | unit. `Map("First.Last")` is `("flast-mine", "user")`. A miss would be `("First.Last", "identity")`.
- V-5 | the seven service methods | unit. Store and `TryGet("FIRST.LAST", "GitHub")` return `flast-mine` with `canEdit` true. Whitespace and `{}` delete the row. A dotted login, `"-ab"`, `"ab-"`, `"a--b"`, and a 40-character login throw `identity_login_invalid` and do not write. Code-host throws `identity_login_from_code_host`. A BYOA viewer throws `identity_login_not_for_byoa`. Both route methods are `Mapped` and `Denied`. Host `gitlab`, and an omitted host while the default host is `gitlab`, throw `identity_host_unsupported` and do not write.
- V-6 | the two catalog methods | unit. A reload that read `flast-old` before `Set` of `flast-new` leaves `TryGet("FIRST.LAST", "GitHub")` at `flast-new`. A read that throws leaves `flast-mine` in place and logs no login text.
- V-7 | the three API methods | integration. `PUT` makes the next review-me `flast-mine` / `user`. `PUT` null restores `flast-gh` / `override` and empty items. A dotted login is 400 `identity_login_invalid` and review-me stays on the override. Viewer `c2187.other` sees identity `c2187.other` and empty items. Both identities responses send `Cache-Control: no-store`.
- V-8 | `Review_viewer_identities_round_trip_and_collapse_case` | integration. Applied ids contain the new suffix. The four column rows match the concatenation above. Two casings are one row, `first.last` / `github` / `flast-two`. Delete removes it. `DownOperations` is one `DropTableOperation` named `ReviewViewerIdentities`.
- V-9 | the three Vitest tests | client. The menu shows `first.last`, `user`, and `flast-mine`. GitHub sign-in shows `flast` and `code-host sign-in` and has no `user-menu-identity-login`. Save sends `{ login: 'flast-other' }`.

### Guards the regression

- R-1 | The eight existing mapper methods still pass with the catalog argument omitted. CP-1.
- R-2 | `Current_model_matches_migration_snapshot` is false for pending model changes, and the other 20 model results stay green. CP-3. Floor 21.

`canEdit` for sources `user`, `override`, `resolver`, and `rule` is the same predicate as the tested source `identity`. A mutant that drops `identity` fails V-5's `canEdit` true. Those four sources are not separate guards. If Code splits the predicate per source, binding adds one variant per branch before Mutation.

### Guard inventory

| Guard | Plan invariant | Control |
|---|---|---|
| G-1 | D-2. A catalog hit is returned before the cache and the override, and the resolver is not called. | PC-1 |
| G-2 | D-2. Source `user` is not stored in `_cache`, so a later miss sees the override. | PC-2 |
| G-3 | D-2. An empty identity returns `("", "identity")` and does not adopt a catalog login. | PC-4 |
| G-4 | D-2. Catalog lookup is ordinal ignore-case on identity and host. | PC-5 |
| G-5 | D-4. A non-empty login must match the GitHub shape. A dotted login is not stored. | PC-3 |
| G-6 | D-4 and D-5. Whitespace, missing, and null clear the row. | PC-16 |
| G-7 | D-4. A host other than `github`, including a changed default, is not stored. | PC-15 |
| G-8 | D-5. Source `code-host sign-in` cannot write. | PC-6 |
| G-9 | D-5. Source `byoa key` cannot write. | PC-7 |
| G-10 | D-9. `GET` and `PUT /api/me/identities` are explicit deny rows, `Mapped` and `Denied`. | PC-8 |
| G-11 | D-4. `GET /api/me/identities` returns only the caller's identity. | PC-9 |
| G-12 | D-4. The identities response is `Cache-Control: no-store`. | PC-14 |
| G-13 | D-1. The store lowercases identity and host, so two casings are one row. | PC-10 |
| G-14 | D-3. A reload that started before `Set` does not swap away the `Set`. | PC-11 |
| G-15 | D-3. A failed reload leaves the previous snapshot and does not log the login. | PC-12 |
| G-16 | D-1. `Down` drops only `ReviewViewerIdentities`. | PC-13 |

16 guards, 16 controls, none missing, no control mapped twice. PC-1 and PC-2 edit `Map`. They cannot be batched. The other controls run one at a time as well, including a different file, so a red names one mutant. PC-10 and PC-13 share the schema method and still run as separate cycles.

### Positive controls

Code runs V/R only. Review judges these recipes before land. SourceLanding Mutation runs them after land, method-scoped, one variant at a time, on the landed SHA. Each cycle is a green baseline, a compiling edit, a red run, a restore, and a green run. Zero executed tests, a compile error, or an extra failed assertion is not a red result. Restore every edit.

The filter is `/*/*/<Class>/<method>`. `Antiphon.Tests` controls use `scripts/antiphon build-slot --label c2187-pc-n -- dotnet run --project tests/Antiphon.Tests '-p:UseAppHost=false' -- --treenode-filter "<filter>"`. PC-10 and PC-13 use `tests/Antiphon.Server.Persistence.Tests` in that same shape. Native output. One lease per build. No `-o`, `--output`, or `OutputPath`.

| PC | Variant | Case | Compiling defect | Oracle and reachability |
|---|---|---|---|---|
| PC-1 | v1 | `A_user_set_login_beats_an_override` | Delete the `TryGet` branch so the override runs. | First assertion fails: `ShouldBe(new ReviewMappedLogin("flast-mine", "user"))` was `("flast-gh", "override")`. |
| PC-2 | v1 | `A_cleared_user_login_uses_the_override` | On the user hit, `Store` the `user` answer in `_cache` before returning. | The user hit still passes. After the miss, the result is still `("flast-mine", "user")` instead of `("flast-gh", "override")`. |
| PC-3 | v1 | `A_login_with_a_dot_is_refused` | Accept any non-empty trimmed login and skip the regex. | No `BadRequestException`. The dotted login is stored. The other four shapes share that site. |
| PC-4 | v1 | `An_empty_identity_does_not_read_a_user_login` | Remove the empty-identity return and return the catalog login. | First assertion fails: expected `("", "identity")`, actual the catalog login with source `user`. |
| PC-5 | v1 | `A_user_login_matches_ignoring_case` | Compare the catalog key with ordinal case-sensitive equality. | `Map("First.Last")` is `("First.Last", "identity")` instead of `("flast-mine", "user")`. |
| PC-6 | v1 | `A_code_host_sign_in_cannot_store_a_login` | Treat `code-host sign-in` as allowed to write. | The first assertion, `ConflictException` code `identity_login_from_code_host`, does not throw. |
| PC-7 | v1 | `A_byoa_viewer_cannot_store_a_login` | Treat `byoa key` as allowed to write. | `ForbiddenException` code `identity_login_not_for_byoa` does not throw. |
| PC-8 | v1 | `A_byoa_key_is_kept_off_the_route` | Delete the two deny rows. | `Denied` is false. `Mapped` is false. Fail-closed still refuses `Allows`, and that is not this oracle. |
| PC-9 | v1 | `Another_viewers_identity_is_not_visible` | Return every stored item, ignoring `viewer.Identity`. | Identity `c2187.other` still passes. `items` is not empty. |
| PC-10 | v1 | `Review_viewer_identities_round_trip_and_collapse_case` | Store identity and host without `ToLowerInvariant`. | Column and applied-id assertions still pass. The one-row assertion fails. |
| PC-11 | v1 | `A_reload_that_started_before_set_does_not_drop_it` | Swap the snapshot even when the generation changed. | `TryGet` is `flast-old` instead of `flast-new`. |
| PC-12 | v1 | `A_failed_reload_keeps_the_previous_snapshot` | On a read exception, replace the snapshot with empty. | `TryGet` misses instead of returning `flast-mine`. |
| PC-13 | v1 | `Review_viewer_identities_round_trip_and_collapse_case` | Add `DropTable("ReviewUserPreferences")` to `Down`. | The round trip still passes. `DownOperations` is not one `DropTable` of `ReviewViewerIdentities`. `Down` is not executed. |
| PC-14 | v1 | `A_saved_login_beats_the_override_and_a_clear_restores_it` | Omit `Cache-Control` on the identities responses. | Login, source, and items still pass. The last assertion, `no-store`, fails. |
| PC-15 | v1 | `An_unsupported_host_is_refused` | Accept any host. | `identity_host_unsupported` does not throw, and the gitlab login is stored. The changed-default arrangement shares that site. |
| PC-16 | v1 | `An_empty_login_clears_the_row` | Store a whitespace login instead of deleting the row. | `TryGet` still hits. The `{}` arrangement shares that site. |

16 variants. Each baseline and each restored phase: 1 executed, 1 passed, 0 failed, 0 skipped, exit 0. Each mutant phase: 1 executed, 0 passed, 1 failed, 0 skipped, exit 1, at the assertion named for that variant.

### Out of scope

S2 reverse lookup, S3 admin view, and S4 script rule. GitHub OAuth or a posted code that proves the caller owns the login (D-6). A nested `logins.{host}` document on `ReviewViewerDto`. A new profile page. Editing `RunnerTerminalSession`, `AgentSessionService`, `AgentTaskDispatcher`, `PhoneHome`, `HostStats`, `ReviewLayer`, or `CliProfile`. A live GitHub call. A headed browser. Booting the previous server binary. Executing `Down` against the isolated schema. The nightly migrations lane: `WholeMigrationHistoryTests`, `MigrationWindowGuardTests`, `BaselineEquivalenceTests`, `LegacyMigrationChainTests`, and `RunnerDefaultMigrationTests`.

### Existing tests affected

[CARD-1782](../../testing-and-build.md#impacted-classes-card-1782). `server/Migrations/**`, `server/Infrastructure/Data/**`, and `server/Domain/**` select `migrations` and `persistence-model-checks`. `server/Api/Endpoints/ReviewRunEndpoints.cs` and `client/src/api/**` select `contracts`. No operation-label entry: these routes are ordinary review reads and writes, and `PUT /api/review-preferences` is the neighbor. No remote script and no statement budget. No public field is added to `ReviewViewerDto`. `identity` and `loginSource` are already on that DTO.

In the checkpoint table: `ReviewIdentityMapperTests`, `ReviewViewerIdentityServiceTests`, `ReviewViewerIdentityCatalogTests`, `ReviewViewerIdentityApiTests`, `AppDbContextModelTests`, `ReviewViewerIdentitySchemaTests`, and `UserMenu.test.tsx`.

Selected by the globs and not in the table. Code quotes `scripts/antiphon impacted-classes --path <touched paths> --json` and does not run these under the 2026-11-30 rule:

- `WholeMigrationHistoryTests`, `MigrationWindowGuardTests`, `BaselineEquivalenceTests`, `LegacyMigrationChainTests`, `RunnerDefaultMigrationTests`. The migrations lane. Ordinary Code does not run it.
- `SessionTranscriptSummaryMigrationInvariantTests`. Persistence-model glob. Its two methods do not read `ReviewViewerIdentities`.
- `ContractSnapshotTests`. Opt-in E2E. No fixture reads `GET /api/review-me` or `/api/me/identities`.
- `ByoaGuideTests`. `Every_route_the_scope_table_names_is_registered` ignores `Denied` rows, so the new rows do not require a guide mention or a registered-route hit. `Every_route_a_guide_names_is_registered` is unchanged because the guide does not name the route.
- `C1729LayeringGuardTests`. The historical layering batch is not ordinary scope. New files stay on existing rules: `server/Application/Review/**` is Application, `server/Application/Interfaces/**` and `server/Domain/**` are Core, `server/Infrastructure/Data/**` and `server/Migrations/**` are Persistence, `server/Api/**` and `server/Composition/**` are Host. Application may name Core and Persistence. Persistence may name Core. Core may name nothing outside Core, so `IReviewViewerIdentityStore` must not name the catalog or the service. The catalog interface stays in `ReviewIdentityMapper.cs`.
- `ReviewTrustedProxyViewerTests`. Six methods. Both mapper constructors omit the new argument. CP-1 already compiles that optional argument. This class is not in the filter.
- `AdditiveMigrationRuleWitnessTests`. Pins the written rule. This slice does not edit those sentences.

### Cost

Ordinary Code floor is the table sum: 12 + 15 + 8 + 8 + 6 = 49 minutes. No row is over 30 minutes. No Debug task. No measured p95. The first green receipt replaces the provisional minutes. Derived total is `max(30, 2 * 49 + 10)` = 108 minutes. No `totalTimeoutOverrideReason`. Do not emit `totalTimeoutMinutes`. The importer's per-row deadline `max(15, 3 * EstimatedMinutes)` is a CARD-1720 fact: 36, 45, 24, 24, and 18 minutes. It is not a budget this plan sets.

R10. CP-1 starts 0 child processes per test (in-process handler, fake store, no timer, no database). CP-2 starts one host and one PostgreSQL clone for the class, and 0 git, dotnet, or shell processes per test. CP-3 starts 0. CP-4 uses the one clone and its queries, and 0 git or shell processes per test. CP-5 starts Vitest, typecheck, and lint, and 0 browser processes. `npm ci` is outside `EstimatedMinutes` when `client/node_modules` is missing. No real GitHub CLI. No assertion on command text. Nothing in the new tests passes or fails by host speed. The 10-second refresh is not waited on. That is the seam this plan already describes. A catalog that can be tested only by sleeping is a seam gap and returns to Plan.

The S1 red witness is one extra native `build-slot` of the single mapper method, provisional 12 minutes, unlisted with the reason above. It is not part of the 49.

Positive-control floor. No measured phase p95. A unit phase is build-dominated, provisional 10 minutes. An API phase reuses the CP-2 shape, provisional 15 minutes. A schema phase reuses the CP-4 shape, provisional 8 minutes. Twelve unit controls (PC-1, PC-2, PC-3, PC-4, PC-5, PC-6, PC-7, PC-8, PC-11, PC-12, PC-15, PC-16) times 3 phases times 10 minutes = 360. Two API controls (PC-9, PC-14) times 3 times 15 = 90. Two schema controls (PC-10, PC-13) times 3 times 8 = 48. PC floor = 498 minutes. Each phase runs one method instead of `Antiphon.Tests` (about 25.5 minutes), so the twelve unit controls skip about 12 * 3 * 25.5 = 918 minutes of assembly tests. The build is not skipped. One build at a time. Exit 4 ends that phase as not run.

Code floor 49 minutes. S1 witness 12 minutes. PC floor 498 minutes. Total verification time 559 minutes before authoring and before slot queue time. Authoring stays about 90 minutes, so `--expect-about` for Code stays 139 minutes. All 16 variants run at Mutation. guards=16, mapped=16, missing=0, duplicate PC maps=0.

### Checkpoints

Vitest paths are relative to `client/`. `--typecheck-project` is `client/tsconfig.app.json` (it includes `src`, so the API and fake edits are typechecked). `--lint-path` is one path, so lint is `client/src/shared`. Flags are `--flag value`. CP-1 `Min` is 21: 12 mapper methods, 7 service methods, and 2 catalog methods, with no `[Arguments]`. CP-3 `Min` is 21 results, not 10 methods. CP-2 reuses the CP-1 build. CP-4 reuses the CP-3 build. Both reused builds share `After` S1.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | S1 | tests/Antiphon.Tests -> bin-c2187-identity/ | user-login-unit | `/*/Antiphon.Tests.Review/(ReviewIdentityMapperTests*)\|(ReviewViewerIdentityServiceTests*)\|(ReviewViewerIdentityCatalogTests*)/*` | V-1, V-2, V-3, V-4, V-5, V-6, R-1 | all listed, 0 failed | 21 | 12 | true |
| CP-2 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2187-identity-rw-cp-2/` | user-login-api | `/*/*/ReviewViewerIdentityApiTests/*` | V-7 | all listed, 0 failed | 3 | 15 | true |
| CP-3 | S1 | tests/Antiphon.Server.Persistence.Tests -> bin-c2187-model/ | identity-model | `/*/*/AppDbContextModelTests/*` | R-2 | all listed, 0 failed | 21 | 8 | true |
| CP-4 | S1 | CP-3 | identity-schema | `/*/*/ReviewViewerIdentitySchemaTests/*` | V-8 | all listed, 0 failed | 1 | 8 | true |
| CP-5 | S1 | n/a | user-menu | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/shared src/shared/UserMenu.test.tsx` | V-9 | `CLIENT TESTS EXIT CODE: 0`; 3 passed, 0 failed | n/a | 6 | true |
