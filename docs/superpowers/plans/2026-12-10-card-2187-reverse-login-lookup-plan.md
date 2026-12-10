# CARD-2187 Reverse login lookup (slice 2)

Plan date: 2026-12-10. Planning base `cd01c8c87261ffa585b17937a78a5d3a61777e8b`, which is this branch tip and `origin/master` at the slice-1 land. Slice 1 landed as `3357c3587458d72eb8de44f264189326dd35d6a5` on that master (`ReviewViewerIdentities`, the catalog, `ReviewIdentityMapper.Map` reads the catalog first). GitHub #97 stays open. This plan does not comment, label, or close it. No production code in this dispatch.

This plan is slice 2 only. TestDesign adopts the closed `### Checkpoints` table unless a suffix collision appears. Card platform is Any. `GET /api/runner-defaults` and `GET /api/session-runners` from this runner mirror both refused the connection on `127.0.0.1:17202`. Omit `--runner`. Omit `--platform`.

## Ground truth

Citations are this base.

| Premise | What the code does | Implication |
|---|---|---|
| `Map` is one direction. | `ReviewIdentityMapper.Map` (`ReviewIdentityMapper.cs:80-119`) returns the first of catalog (`:89-90`), cache (`:92-96`), override (`:134-137`), resolver (`:140-176`), rule (`:179-190`), then the trimmed identity. There is no `Lookup`. | Slice 2 adds the reverse read. It does not change `Map`'s order, the cache bound, or resolver failure handling. |
| The catalog is a memory snapshot. | `TryGet` / `Set` / `Remove` (`ReviewViewerIdentityCatalog.cs:34-62`) share one dictionary. `ReloadOnce` (`:105-132`) swaps it only when the generation is unchanged. `RefreshInterval` is 10 seconds (`:18`). A failed read keeps the snapshot and logs the exception type only (`:113-119`). The store lowercases identity and host (`ReviewViewerIdentityStore.cs:43-44`). `Login` keeps typed casing. The key comparer is ordinal ignore-case (`:135-147`). | Reverse of a saved login reads that snapshot. It does not query SQL and it does not add a second dictionary. |
| The table key is identity and host. | `ReviewViewerIdentities` primary key `(Identity, Host)` (`ReviewEngineModel.cs:323-330`). `Login` is `varchar(200)`, not unique. | Two identities may save one login. No index on login. This slice adds no migration. |
| Overrides are identity to login. | `ReviewIdentitySettings.Overrides` (`ReviewIdentitySettings.cs:13`) is an outer dictionary with `StringComparer.OrdinalIgnoreCase`. The inner host dictionary's comparer is whatever built it. `Override` (`ReviewIdentityMapper.cs:134-137`) uses `TryGetValue` on both and trims a non-whitespace login. | Reverse iterates the entries and compares host and login with ordinal ignore-case itself, so the inner comparer does not decide. |
| The rule loses information except for prefix and suffix. | `Rule` (`:179-190`) lowercases, then `Replace` (ordinal), then a regex, then concatenates prefix and suffix. `IsConfigured` (`ReviewIdentitySettings.cs:49-50`) is true when any of those is set. `{ ".": "-" }` maps both `first.last` and `first-last` to `first-last`. Lowercase maps `Ann` and `ann` to `ann`. | Only a prefix and/or suffix, with no lowercase, no replace, and no pattern, is inverted. Anything else is `unknown` and adds no identity. |
| The resolver is identity to login. | `Resolve` (`:151-153`) calls `GET {ResolverUrl}?identity=&host=` and reads `login`. A failure is uncached (`:107-113`). The forward cache is keyed by identity (`:49`). | There is no reverse query. Lookup does not call HTTP and does not invert `_cache`. |
| Owners, assignment, and the gate notification already hold GitHub logins. | `ReviewService.AssignAsync` (`ReviewService.cs:2533-2568`) stores `login.Trim()` and reads `Viewers` only by that login (`:2564`). `ToDto(ReviewSubject)` (`:3134-3138`) copies `OwnerUsers` into `ReviewOwnerDto("User", name)`. `GetQueueAsync` (`:2488-2490`) compares `viewer.Login`, which `Map` already produced. `AskService.GateAsk` (`AskService.cs:292-348`) puts `AssigneeLogin` (`:297-298`), owner users (`:301`), and `Viewers` keys (`:305-307`) on the ask as recipients. `IsRecipient` (`:153`) is what allows `ActAsync`, and a gate action is `ReviewService.DecideAsync` as that viewer (`AskService.cs:21-22`). `ReviewOutboxCapture` (`ReviewOutboxCapture.cs:160-170`) publishes `review.gate.assigned` with `AssigneeLogin` only (`kafka-events.md:77`). | The smallest consumer that holds all three and is not `ReviewService` is `GateAsk`. It records identities and does not add recipients. The other three call sites stay as they are. |
| The current viewer is not a reverse lookup. | `ReviewViewer.Resolve` (`ReviewViewer.cs:83-84`) tries `Viewers` by the mapped login, then by the raw identity, for this request only. `HeaderViewerLogin` (`:46-54`) is forward. | `ReviewViewer.cs` and `CurrentUserMiddleware.cs` are free after CARD-2188 and this slice does not edit them. |
| `AskService` is constructed without a mapper. | Primary constructor (`AskService.cs:27-33`). Registered at `AntiphonComposition.cs:983`. `ScheduleEventTriggerTests` registers it (`ScheduleEventTriggerTests.cs:269-272`) and does not register `ReviewIdentityMapper`. The mapper is a singleton at `AntiphonComposition.cs:1532`. | The new parameter is last and defaults to null, so that test host still builds. Production injects the singleton because it is registered. |

## Decisions

- **D-1. `Lookup` sits on `ReviewIdentityMapper` and returns a list.** `ReviewLoginIdentity(string Identity, string Source)` and `ReviewLoginLookup(IReadOnlyList<ReviewLoginIdentity> Identities, string Rule, string Resolver)` live next to `ReviewMappedLogin`. `Lookup(string login, string? host = null)` trims the login and resolves the host the way `Map` does (`:83-84`): a blank host is `DefaultHost`. Source strings stay `user`, `override`, `rule`, `identity`. `Rule` is `matched`, `none`, or `unknown`. `Resolver` is `not-queryable` on every result in this slice. An empty login returns `Identities` empty, `Rule` `none`, `Resolver` `not-queryable`, and does not read the catalog. Rejected: one winner. Two identities for one login are a real row pair. Rejected: a new HTTP route. S3 is the admin view.
- **D-2. Which sources invert.** The catalog is invertible: every snapshot row whose trimmed login and host match ordinal ignore-case. Overrides are invertible: every entry whose trimmed login and host match ordinal ignore-case, skipping a whitespace login. A rule inverts only when `Lowercase` is false, `Replace` is empty, `Pattern` is null or empty, and `Prefix` or `Suffix` is non-empty. The login must start with the prefix and end with the suffix, ordinal, and the remainder must be non-empty (`login.Length > prefix.Length + suffix.Length`). The remainder is the identity, source `rule`, and `Rule` is `matched`. A login that does not wear that prefix and suffix is `Rule` `none` from the rule (no row). `Lowercase`, any `Replace`, or any `Pattern` sets `Rule` to `unknown` and adds no row. The resolver is not queryable: Lookup does not call `Resolve`, does not read `_cache`, and does not add a row whose source is `resolver`. Rejected: swapping `.` and `-`. `first.last` and `first-last` collide. Rejected: returning the lowercased login as the identity. That invents case. Rejected: calling `GET {url}?login=`. The resolver contract is identity to login.
- **D-3. The unchanged identity is included only when the forward chain would say so.** After the rows above, add `(trimmed login, "identity")` only when `ResolverUrl` is null or whitespace, `Rule` is not `unknown`, no catalog or override row maps that same identity to a different login, the invertible rule does not map it to a different login, and the list does not already contain that identity ordinal ignore-case. Otherwise omit it. When the rule is `unknown` or a resolver URL is set, the fallback would be a guess, so it is omitted. Dedup keeps the earlier source.
- **D-4. Order is the list, not a pick.** `user` rows first, ordered by ordinal of the stored identity key; then `override` rows not already present, ordered by ordinal of the configured key; then the `rule` row when matched and not already present; then the fallback when D-3 includes it. Callers that need one person read the list only when `Count` is 1. Lookup itself does not drop the rest.
- **D-5. Case and trim match the catalog.** The query login is trimmed. Comparison of login and of host is ordinal ignore-case. The catalog returns the stored identity key (the store has already lowercased it). The stored login is trimmed before compare. An empty stored login matches nothing. Host `gitlab` does not answer a lookup whose host is `github`.
- **D-6. No reverse cache.** Lookup does not read or write `_cache`. Catalog hits follow `Set`, `Remove`, and the generation-guarded reload that already exist. A `Set` or `Remove` is visible to the next `Lookup` on that process. A reload that started before `Set` does not drop it (`ReloadOnce` `:126-130`). A failed reload leaves the previous snapshot, so the previous reverse hit remains, and the existing log line stays free of the login. Override and rule reads use `CurrentValue` on each call, so a settings change is visible without waiting `CacheMinutes`. `OnChange` (`ReviewIdentityMapper.cs:77`) still clears only the forward cache. Rejected: a second dictionary keyed by login. It can drift from the snapshot `TryGet` already uses.
- **D-7. Store down is an empty user source, not a throw.** Lookup never calls `IReviewViewerIdentityStore`. The catalog already swallows a failed `LoadAll`. A process whose snapshot is still empty returns no `user` rows. `GateAsk` still opens the ask for the GitHub login. The visible failure is the catalog's existing warning. There is no new health flag and no new log of the login.
- **D-8. No migration and no index.** Reverse does not query `ReviewViewerIdentities` by login. The primary key stays `(Identity, Host)`. An index on `(Host, Login)` would not be unique (D-4) and would lock writes to that table while it is built, for a query this slice does not run. No `Up`, no `Down`, no snapshot edit, no file under `tests/Antiphon.Migrations.Tests`. Revisit the index only in a slice that queries SQL by login.
- **D-9. The first consumer is `AskService.GateAsk`.** It already receives the assignee login, the owner users, and the team-member keys, and it is the notification those three become. `ReviewIdentityMapper? identities = null` is the last constructor parameter. Null leaves today's ask. Production passes the singleton. For the assignee login when it is non-whitespace, then for each owner user not equal to that assignee (ordinal ignore-case), call `Lookup` with host omitted. Team slugs and `Viewers` keys are not looked up: a team slug is not a login, and a viewer key is not a code-host owner login. Recipients (`:297-307`) and `widenTo` (`:315-318`) are built exactly as today, before the lookup result is used, and the result is not appended to either. When at least one looked-up login has a row, the body gains one trailing paragraph, `GitHub logins and the identities that map to them (this does not add a recipient):`, then one line per such login. The line is the full Lookup list in D-4 order, including source `identity` when D-3 includes it. Assignee first, then owner users in list order. A login that has a user row and an override, with the fallback included, is `flast-gh: first.last (user), bea.kim (override), flast-gh (identity)`. The data dictionary gains `loginIdentities`, the same logins as `flast-gh=first.last:user,bea.kim:override,flast-gh:identity` joined by `;` in that order. When every lookup is empty, the paragraph and the key are absent. Rejected: adding the identity as a recipient or to `widenTo`. That makes `IsRecipient` true and lets `ActAsync` decide the gate as that string. A reverse match grants no ask, no decision, and no permission. Rejected: editing `ReviewService.AssignAsync`, `ToDto(ReviewSubject)`, or `GetQueueAsync`. CARD-2410, CARD-2412, and CARD-2164 have Code on `ReviewService.cs`. Those methods are named below and stay unchanged. Rejected: putting identities on `review.gate.assigned`. That interceptor has no mapper, and `kafka-events.md:77` is a published field list.
- **D-10. Activation is the new server process, with no migration.** Session runners do not restart. No new setting. No hosted service. The catalog loader already running is the one Lookup reads.

Rejected besides the items above: editing `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewFixVerifier`, `ReviewThreadSync`, or `ICodeHost`. Nesting identities onto `ReviewOwnerDto` or `ReviewViewerDto`. Caching source `user` on the forward path. A SQL `WHERE Login = ?`.

## Architecture

Not a new project and not a layer crossing. The mapping owner stays `ReviewIdentityMapper`. `FindByLogin` is a method on `IReviewViewerIdentityCatalog` because that interface is the snapshot the singleton is allowed to read. The ask records the result and does not become a second mapper.

Deletion test for `FindByLogin`: it exists because Lookup is synchronous on the singleton and the snapshot is the catalog's. If the method were removed, Lookup would open the store, which this singleton cannot, or keep a private copy that drifts from `TryGet`. The method stays. Production callers of `Map` stay the viewer factory and `HeaderViewerLogin`. Production caller of `Lookup`: `GateAsk` only.

## What this plan does not change

`Map`, the forward cache, resolver backoff, `ReviewViewer.Resolve`, `HeaderViewerLogin`, `AssignAsync`, `GetQueueAsync`, `ToDto(ReviewSubject)`, the outbox gate payload, recipient selection, and `widenTo`. No session waits for input, so this plan adds no release deadline (CARD-1083). S3 and S4 stay later slices.

## Slices

### S2 — reverse lookup, recorded on the gate ask

Commit order on `feat/card-task-3dc78f8b`. Checkpoints run at the S2 tip, after commit 3.

1. **Red.** Add the two records and `Lookup`, which returns an empty identity list, `Rule` `none`, and `Resolver` `not-queryable` for every input, including a login the catalog has. Add `FindByLogin` to `IReviewViewerIdentityCatalog`. The real catalog and both test fakes return an empty list. `Lookup` does not call `FindByLogin`. Add `A_saved_login_reverses_to_its_identity`. Commit this before the read. The red command is unlisted (below) because a TUnit `Expect` cannot record an expected failure.
2. **Lookup.** `FindByLogin` scans the snapshot. `Lookup` implements D-1 through D-6. The red test goes green. Add the other seven mapper tests and `A_failed_reload_keeps_a_reverse_hit`.
3. **Gate ask and docs.** The optional constructor parameter, `GateAsk` as D-9, `ReviewGateAskIdentityTests`, getting-started, and the one sentence in the asks design.

Files:

| File | Change |
|---|---|
| `server/Application/Review/ReviewIdentityMapper.cs` | Records, `Lookup`, class comment at `:31-41` names the reverse read. `FindByLogin` on the interface at `:19-29`. |
| `server/Application/Review/ReviewViewerIdentityCatalog.cs` | `FindByLogin` scans `_snapshot` under the same lock as `TryGet`. Ordinal sort of the stored identity. No second dictionary. |
| `server/Application/Services/AskService.cs` | Last parameter `ReviewIdentityMapper? identities = null`. `GateAsk` only (`:292-348`). |
| `docs/features/012-review-engine/getting-started.md` | After the chain (`:1626-1636`). New prose: Lookup returns every identity in source order `user`, `override`, `rule`, `identity`. A saved row and an override are invertible. A prefix and/or suffix rule, with no lowercase, no replace, and no pattern, is invertible. Lowercase, Replace, or a regex is `unknown` and adds no identity. The resolver is not queryable and is not called. Lookup reads the catalog snapshot: a save is visible on the next call, and a failed reload keeps the previous hit. A reverse match does not grant a recipient, a decision, or a permission. A review-gate ask records the identities and still addresses the GitHub login. The not-built sentence becomes `Not built yet: a C# script rule, and an admin view of the identities seen.` |
| `docs/features/015-actionable-asks/design.md` | One sentence at the widening bullet (`:294`): recipients and `widenTo` stay the GitHub logins; `loginIdentities` records a reverse hit and adds nobody. |
| `tests/Antiphon.Tests/Review/ReviewIdentityMapperTests.cs` | Eight methods. The two fakes gain `FindByLogin` returning empty. |
| `tests/Antiphon.Tests/Review/ReviewViewerIdentityCatalogTests.cs` | One method. |
| `tests/Antiphon.Tests/Review/ReviewGateAskIdentityTests.cs` | New. One method. `[Category("Unit")]`. Namespace `Antiphon.Tests.Review`. |

Mapper tests, all on `ReviewIdentityMapperTests`. The resolver double is the existing handler. It must not be called by `Lookup`.

- `A_saved_login_reverses_to_its_identity`. No override, no rule, no resolver URL. Catalog `Set("first.last", "github", "flast-mine")` and `Set("other.person", "gitlab", "flast-mine")`. D-3 includes the trimmed login because nothing maps the identity `FLAST-MINE` to a different login. The first assertion is `mapper.Lookup("  FLAST-MINE  ").Identities.ShouldBe([new ReviewLoginIdentity("first.last", "user"), new ReviewLoginIdentity("FLAST-MINE", "identity")])`. The gitlab row is absent. Then `Rule` is `none`, `Resolver` is `not-queryable`, and resolver `Calls` is empty.
- `Two_identities_for_one_login_stay_a_list`. `Set("zoe.ng", "github", "shared")`, `Set("ann.lee", "github", "shared")`, override `bea.kim` / `github` = `shared`. `Lookup("shared").Identities` is exactly `(ann.lee, user)`, `(zoe.ng, user)`, `(bea.kim, override)`, `(shared, identity)`, in that order. `Rule` is `none`.
- `A_removed_login_is_absent_and_a_set_replaces_it`. `Set` `first.last` / `github` / `flast-old`. `Lookup("flast-old")` contains `(first.last, user)`. `Set` the same identity to `flast-new`. `Lookup("flast-old")` does not contain source `user`. `Lookup("flast-new")` contains `(first.last, user)`. `Remove("first.last", "github")`. `Lookup("flast-new")` does not contain `(first.last, user)`.
- `An_override_reverses_ignoring_case`. Override `first.last` / `github` = `flast-gh`. `Lookup("  Flast-Gh  ").Identities` contains `(first.last, override)`. `Change` the monitor so that override is gone. The next `Lookup("flast-gh")` does not contain `(first.last, override)`.
- `A_prefix_suffix_rule_reverses_and_a_lossy_rule_is_unknown`. Rule prefix `gh-` only. `Lookup("gh-flast")` is exactly `(flast, rule)` and `Rule` is `matched`. Then a rule whose only setting is `Replace` `"."` to `"-"`. `Lookup("first-last").Rule` is `unknown` and no row has source `rule`. The same for `Lowercase` true, and for `Pattern` `\.` with replacement `-`. Resolver `Calls` stays empty.
- `A_resolver_is_not_queried`. `ResolverUrl` set, handler would return `{"login":"flast-gh"}`. `Map("first.last")` may cache that answer. `Lookup("flast-gh").Identities` is empty, `Resolver` is `not-queryable`, and `Calls` has no `login=` query. The cache is not an identity.
- `An_empty_login_does_not_read_identities`. Catalog `Set("first.last", "github", "flast-mine")`. `Lookup("   ").Identities` is empty and `Rule` is `none`. A counting `FindByLogin` on the fake stays at 0. The first assertion is the empty list.
- `The_unmapped_login_is_that_identity`. No catalog row, no override, no rule, no resolver URL. `Lookup("flast-gh").Identities` is exactly `(flast-gh, identity)`. An override of identity `flast-gh` / `github` to login `other-login` makes `Lookup("flast-gh")` contain neither source `override` nor source `identity`, because that identity maps to a different login and the override's login is `other-login`. `Lookup("other-login")` is `(flast-gh, override)` then `(other-login, identity)`. A `Lowercase` rule makes `Lookup("flast-gh").Rule` `unknown` and the list contain no source `identity`.

Catalog test `A_failed_reload_keeps_a_reverse_hit`, on `ReviewViewerIdentityCatalogTests`. `Set` has published `first.last` / `github` / `flast-mine`. The reload read throws. `FindByLogin("flast-mine", "github")` is `first.last`. The log line has no login text. The test calls `ReloadOnce(store)` and does not wait `RefreshInterval`.

Gate-ask test `A_gate_ask_records_identities_and_does_not_add_recipients`. Build `AskService` with a null store, a null service provider, `Options.Create` of empty `AskSettings` and a `ReviewSettings`, `TimeProvider.System`, a null logger, and a mapper whose catalog `Set` is `first.last` / `github` / `flast-gh` (the login the ask addresses). Candidate: assignee `flast-gh`, author `author-gh`, owner users `erin`, no team, repo `acme/widgets`, PR `7`, title `Lease`, empty reasons, `StartedBy` null. `GateAsk` recipients are exactly `flast-gh` with reason `assigned to the gate`. `widenTo` is `erin`. D-3 also appends `(flast-gh, identity)`. Data `loginIdentities` is `flast-gh=first.last:user,flast-gh:identity`. The body contains `first.last (user)` and `flast-gh (identity)`. `first.last` is not a recipient and is not in `widenTo`. A second call with no assignee and owner users `flast-gh` has recipient `flast-gh` (reason `code owner`) and the same `loginIdentities`, and does not add `first.last`.

Red witness, committed in S2 commit 1, run before commit 2. Unlisted because the checkpoint `Expect` column has no expected-failure value for TUnit. Reason: that red witness. Native `bin/` and `obj/`. No `-o`, `--output`, or `OutputPath`.

```text
scripts/antiphon build-slot --label c2187-reverse-red -- dotnet run --project tests/Antiphon.Tests '-p:UseAppHost=false' -- --treenode-filter "/*/*/ReviewIdentityMapperTests/A_saved_login_reverses_to_its_identity"
```

Exact failing assertion:

```csharp
mapper.Lookup("  FLAST-MINE  ").Identities.ShouldBe([
    new ReviewLoginIdentity("first.last", "user"),
    new ReviewLoginIdentity("FLAST-MINE", "identity")]);
```

Actual on that commit: `Identities` is empty. `FindByLogin` returns empty and `Lookup` does not call it. The catalog `Set` has the row. Resolver `Calls` is empty on that commit too, so the failure is the `ShouldBe`. This witness is the stub, not a run against master: master has no `Lookup`.

### Later slices (not planned here)

- **S3. Admin view.** Identities seen, resolved logins, source, and a way to add an override. Overrides are configuration only (`ReviewIdentitySettings.cs:12-13`). The owner DTO (`ReviewService.ToDto(ReviewSubject)`, `:3134-3138`) is the place a later slice can show identities beside owner logins. Medium.
- **S4. C# script rule.** Off by default, `string Map(string identity, string host)`, sandboxed. A script rule is not invertible; Lookup would report `unknown` for it the way it reports `unknown` for a regex. Large.

`ReviewService.AssignAsync` (`:2533-2568`) still resolves `AssigneeDisplayName` from `Viewers` by the GitHub login only (`:2564`). `GetQueueAsync` (`:2488-2490`) still matches `viewer.Login`. `ReviewOutboxCapture` (`:160-170`) still publishes the assignee login alone. A later slice that is free to edit those files calls this same `Lookup` and still must not grant a right from a match.

## Existing tests affected

[CARD-1782](../../testing-and-build.md#impacted-classes-card-1782). No migration, so not `migrations` and not `persistence-model-checks`. No endpoint and no client API type, so not `contracts`. No operation-label catalogue entry. No remote script and no statement budget. No public field is added to `ReviewViewerDto` or `ReviewOwnerDto`.

At this base the derived index maps `ReviewIdentityMapper.cs` to `ReviewIdentityMapperTests` and `ReviewTrustedProxyViewerTests`, and `AskService.cs` to `CardGrillApiTests`, `ReviewEndToEndApiTests`, and `ScheduleEventTriggerTests`. `ReviewViewerIdentityCatalog.cs` is not a path in that index. Code still runs `scripts/antiphon impacted-classes --path <touched paths> --json` and quotes the kinds it returns. Under the 2026-11-30 rule, Code runs the checkpoint table, not those other classes.

`ReviewIdentityMapperTests` has twelve `[Test]` methods and no `[Arguments]`. `ReviewViewerIdentityCatalogTests` has two. `ReviewTrustedProxyViewerTests` constructs the mapper with no catalog. It stays green because the catalog argument stays optional and the new interface method is on the catalog, which that class does not implement. `ScheduleEventTriggerTests` stays green because the new `AskService` parameter defaults to null.

Suffix check at this base: the only classes ending in `ReviewIdentityMapperTests` and `ReviewViewerIdentityCatalogTests` are those classes. `ReviewGateAskIdentityTests` is a new name.

## Performance budget

Apply [performance standards](../../testing-and-build.md#performance-standards). No duration here is a measured p95. There is no timing sample for these classes at `cd01c8c87261ffa585b17937a78a5d3a61777e8b`. The figure is provisional. The first green receipt replaces it. A row whose wall time exceeds 30 minutes is a Debug timing task with the receipt. It is not a reason to rerun unleased or to widen a timeout.

Selection is 20 mapper methods (12 existing plus 8 new), 3 catalog methods (2 existing plus 1 new), and 1 gate-ask method. Project: `tests/Antiphon.Tests` only. No messaging batch, no git batch, and no `Antiphon.Agents.Pty.Tests`.

Phases. CP-1 has no container, no migration, and no host. Its cost is the `Antiphon.Tests` build. The 24 methods are in-memory. The catalog test calls `ReloadOnce` once and does not wait 10 seconds. `GateAsk` does not open a store. Build and slot wait are recorded apart from the test body. Unavailable phases stay unknown, not zero. Recording is the checkpoint TRX and the tool's phase lines.

Timeouts. Add no `[Timeout]`. Do not pass `--row-timeout`. Do not emit `totalTimeoutMinutes`. The importer's 15-minute floor and 3× estimate are CARD-1720 facts, not this budget.

`EstimatedMinutes` is provisional wall clock including the build. CP-1 uses 12 because a filtered `Antiphon.Tests` build is the cost. It is not over 30 minutes. The column sum is the ordinary Code floor: 12 minutes. A Code dispatch's `--expect-about` is that floor plus authoring. Authoring for this slice is about 70 minutes, so `--expect-about` is 82 minutes.

R10. CP-1 starts no child process beyond the test host. The resolver double is an in-process `HttpMessageHandler`. It opens no socket. No PostgreSQL, no headed browser, and no real GitHub call.

## Verification design

Closed list. One `### Checkpoints` table. TestDesign adopts it unless a suffix collision appears. Run the row once through `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-10-card-2187-reverse-login-lookup-plan.md --expected-source-sha <committed HEAD> --rows CP-1`, after S2 commit 3. Head mode. The checkpoint tool takes its own slot; do not wrap that command in `build-slot`. Start the row only when the one-minute load is below 16. A row already admitted keeps running if the load later rises. Exit 75 means wait. Exit 4 means the row did not run. A red row is fixed and that same row is rerun. The unlisted red command above is the only command outside the table, and only at S2 commit 1. On this Linux runner that command keeps `'-p:UseAppHost=false'`. Direct builds use native `bin/` and `obj/`. The checkpoint build uses `bin-c2187-reverse/`, ending in a forward slash.

Classification. All three classes are `Unit`. None are `Integration` or `Slow`. No new `[Timeout]`.

### Inspection

| Body | Boundary |
|---|---|
| `ReviewIdentityMapper.cs:80-119`, `Override` `:134-137`, `Resolve` `:140-176`, `Rule` `:179-190` | V-1 through V-8. `Map` is unchanged. Red witness is the stub in commit 1. |
| `ReviewViewerIdentityCatalog.cs:34-62`, `ReloadOnce` `:105-132` | V-9. One snapshot. |
| `AskService.cs:292-318` and `IsRecipient` `:153` | V-10. Recipients stay the GitHub logins. |
| `ReviewService.cs:2488-2490`, `:2533-2568`, `:3134-3138` | Not edited. Named so a later slice can call `Lookup`. |
| `ReviewOutboxCapture.cs:160-170`, `kafka-events.md:77` | Not edited. The published event stays assignee login only. |
| `ReviewViewer.cs:46-54` and `:83-84` | Forward only. Not edited. |
| `ScheduleEventTriggerTests.cs:269-272` | Builds `AskService` with no mapper. The default null parameter keeps it green. Excluded from the table. |
| `ReviewTrustedProxyViewerTests` | No catalog. Excluded. CP-1 compiles the mapper. |

### Proves it works now

- V-1 | `A_saved_login_reverses_to_its_identity` | unit. First assertion the two-row list `(first.last, user)` then `(FLAST-MINE, identity)`. The gitlab row is absent. `Rule` is `none`. Resolver `Calls` is empty.
- V-2 | `Two_identities_for_one_login_stay_a_list` | unit. The list is the two user rows in ordinal order, then the override, then `(shared, identity)`.
- V-3 | `A_removed_login_is_absent_and_a_set_replaces_it` | unit. Replacing the saved login drops the old login's `user` row. `Remove` drops the new one.
- V-4 | `An_override_reverses_ignoring_case` | unit. `Flast-Gh` finds `(first.last, override)`. After the settings change, that row is gone on the next call.
- V-5 | `A_prefix_suffix_rule_reverses_and_a_lossy_rule_is_unknown` | unit. `gh-flast` is `(flast, rule)` and `matched`. Replace, lowercase, and a regex are `unknown` with no `rule` row.
- V-6 | `A_resolver_is_not_queried` | unit. After a forward resolver hit, `Lookup` is empty, `not-queryable`, and sends no `login=` query.
- V-7 | `An_empty_login_does_not_read_identities` | unit. First assertion an empty list. `FindByLogin` was not called.
- V-8 | `The_unmapped_login_is_that_identity` | unit. With nothing configured, the only row is `(flast-gh, identity)`. An override of that identity to login `other-login` omits both `override` and `identity` on `Lookup("flast-gh")`, and `Lookup("other-login")` is `(flast-gh, override)` then `(other-login, identity)`. A lowercase rule omits source `identity` on `Lookup("flast-gh")`.
- V-9 | `A_failed_reload_keeps_a_reverse_hit` | unit. After the thrown read, `FindByLogin("flast-mine", "github")` is `first.last` and the log has no login text.
- V-10 | `A_gate_ask_records_identities_and_does_not_add_recipients` | unit. `loginIdentities` is `flast-gh=first.last:user,flast-gh:identity`. Recipients and `widenTo` do not gain `first.last`. The body names `first.last (user)` and `flast-gh (identity)`.

### Guards the regression

- R-1 | The twelve existing mapper methods still pass. CP-1.
- R-2 | The two existing catalog methods still pass. CP-1.

### Guard inventory

| Guard | Plan invariant | Control |
|---|---|---|
| G-1 | D-2 and D-5. A catalog hit for this host is returned, and the other host is not. | PC-1 |
| G-2 | D-4. Two user identities and an override stay a list in that order. | PC-2 |
| G-3 | D-6. `Remove` drops the user row. A cached user answer must not survive. | PC-3 |
| G-4 | D-2 and D-5. Override login match is ordinal ignore-case. | PC-4 |
| G-5 | D-6. An override change is visible on the next `Lookup`. | PC-5 |
| G-6 | D-2. A replace, lowercase, or regex rule is `unknown` and adds no identity. | PC-6 |
| G-7 | D-2. A prefix-only rule strips the prefix. | PC-7 |
| G-8 | D-2. The resolver is not called and the forward cache is not inverted. | PC-8 |
| G-9 | D-1. An empty login does not adopt a catalog identity. | PC-9 |
| G-10 | D-3. The fallback identity is present only when the chain would say `identity`, and is absent when a resolver URL is set or the rule is `unknown`. | PC-10 |
| G-11 | D-6 and D-7. A failed reload keeps the reverse hit and does not log the login. | PC-11 |
| G-12 | D-9. The gate ask records the identity and does not add it as a recipient or to `widenTo`. | PC-12 |

12 guards, 12 controls, none missing, no control mapped twice. Each control edits `Lookup`, `FindByLogin`, or `GateAsk`. They run one at a time, so a red names one mutant.

### Positive controls

Code runs V/R only. Review judges these recipes before land. SourceLanding Mutation runs them after land, method-scoped, one variant at a time, on the landed SHA. Each cycle is a green baseline, a compiling edit, a red run, a restore, and a green run. Zero executed tests, a compile error, or an extra failed assertion is not a red result. Restore every edit.

The filter is `/*/*/<Class>/<method>`. Every control uses `scripts/antiphon build-slot --label c2187-pc-n -- dotnet run --project tests/Antiphon.Tests '-p:UseAppHost=false' -- --treenode-filter "<filter>"`. Native output. One lease per build. No `-o`, `--output`, or `OutputPath`.

| PC | Variant | Case | Compiling defect | Oracle and reachability |
|---|---|---|---|---|
| PC-1 | v1 | `A_saved_login_reverses_to_its_identity` | Do not call `FindByLogin`. | First assertion fails: expected `(first.last, user)` then `(FLAST-MINE, identity)`, actual empty. A list that also contains `other.person` fails the same `ShouldBe`. |
| PC-2 | v1 | `Two_identities_for_one_login_stay_a_list` | Return only the first user identity. | The list is missing `zoe.ng` and `bea.kim`. |
| PC-3 | v1 | `A_removed_login_is_absent_and_a_set_replaces_it` | Remember the last user row in a field `Remove` does not clear. | After `Remove`, `Lookup("flast-new")` still contains `(first.last, user)`. |
| PC-4 | v1 | `An_override_reverses_ignoring_case` | Compare the override login with ordinal case-sensitive equality. | `Lookup("  Flast-Gh  ")` does not contain `(first.last, override)`. |
| PC-5 | v1 | `An_override_reverses_ignoring_case` | Store the override rows in `_cache` and return them on the next `Lookup`. | After `Change` clears the override, the row is still present. |
| PC-6 | v1 | `A_prefix_suffix_rule_reverses_and_a_lossy_rule_is_unknown` | Invert `Replace` by swapping the characters, and set `Rule` to `matched`. | `Lookup("first-last")` has a `rule` row. `unknown` was required. The prefix arrangement is a different branch. |
| PC-7 | v1 | `A_prefix_suffix_rule_reverses_and_a_lossy_rule_is_unknown` | Do not strip the prefix. Treat the rule as `none`. | `Lookup("gh-flast")` is not `(flast, rule)`. |
| PC-8 | v1 | `A_resolver_is_not_queried` | If `_cache` has an answer whose login matches, return that identity with source `resolver`. | `Identities` is not empty. The no-`login=` assertion is the second check. |
| PC-9 | v1 | `An_empty_login_does_not_read_identities` | Drop the empty return and return the catalog row. | First assertion fails: the list contains `(first.last, user)`. |
| PC-10 | v1 | `The_unmapped_login_is_that_identity` | Always append source `identity`, including when `ResolverUrl` is set or `Rule` is `unknown`. | The lowercase arrangement contains source `identity`. The unmapped arrangement still passes. |
| PC-11 | v1 | `A_failed_reload_keeps_a_reverse_hit` | On a read exception, replace the snapshot with empty. | `FindByLogin` is empty instead of `first.last`. |
| PC-12 | v1 | `A_gate_ask_records_identities_and_does_not_add_recipients` | Append each identity as a recipient. | `loginIdentities` still passes. Recipients contain `first.last`. |

12 variants. Each baseline and each restored phase: 1 executed, 1 passed, 0 failed, 0 skipped, exit 0. Each mutant phase: 1 executed, 0 passed, 1 failed, 0 skipped, exit 1, at the assertion named for that variant.

### Out of scope

S3 admin view and S4 script rule. `ReviewService.AssignAsync`, `GetQueueAsync`, and `ToDto(ReviewSubject)`. `ReviewOutboxCapture` and `kafka-events.md`. `ReviewViewer.cs` and `CurrentUserMiddleware.cs`. A SQL index. A new route. Granting `IsRecipient` or a gate decision from a reverse match. Editing `RunnerTerminalSession`, `AgentSessionService`, `AgentTaskDispatcher`, `PhoneHome`, `HostStats`, `ReviewFixVerifier`, `ReviewThreadSync`, or `ICodeHost`. A live GitHub call. A headed browser.

### Existing tests affected

Same boundary as the section above. In the checkpoint table: `ReviewIdentityMapperTests`, `ReviewViewerIdentityCatalogTests`, and `ReviewGateAskIdentityTests`.

Selected by the index and not in the table. Code quotes `scripts/antiphon impacted-classes --path <touched paths> --json` and does not run these under the 2026-11-30 rule:

- `ReviewTrustedProxyViewerTests`. Six methods. No catalog. The new interface method is not on this class.
- `CardGrillApiTests` and `ReviewEndToEndApiTests`. They open asks through the host. With no saved login, `loginIdentities` is absent and the body paragraph is absent, so today's fixtures stay on today's shape. They are not the unit proof.
- `ScheduleEventTriggerTests`. Resolves `AskService` without a mapper. The default parameter is the compatibility. The class is not in the filter.

### Cost

Ordinary Code floor is the table sum: 12 minutes. No row is over 30 minutes. No Debug task. No measured p95. The first green receipt replaces the provisional minutes. Derived total is `max(30, 2 * 12 + 10)` = 34 minutes. No `totalTimeoutOverrideReason`. Do not emit `totalTimeoutMinutes`. The importer's per-row deadline `max(15, 3 * EstimatedMinutes)` is a CARD-1720 fact: 36 minutes. It is not a budget this plan sets.

R10. CP-1 starts 0 child processes per test. No git, dotnet, or shell process inside a test. No real GitHub CLI. Nothing in the new tests passes or fails by host speed. The 10-second refresh is not waited on.

The S2 red witness is one extra native `build-slot` of the single mapper method, provisional 12 minutes, unlisted with the reason above. It is not part of the 12.

Positive-control floor. No measured phase p95. A unit phase is build-dominated, provisional 10 minutes. Twelve controls times 3 phases times 10 minutes = 360. PC floor = 360 minutes. Each phase runs one method instead of `Antiphon.Tests` (about 25.5 minutes), so the twelve controls skip about 12 * 3 * 25.5 = 918 minutes of assembly tests. The build is not skipped. One build at a time. Exit 4 ends that phase as not run.

Code floor 12 minutes. S2 witness 12 minutes. PC floor 360 minutes. Total verification time 384 minutes before authoring and before slot queue time. Authoring stays about 70 minutes, so `--expect-about` for Code stays 82 minutes. All 12 variants run at Mutation. guards=12, mapped=12, missing=0, duplicate PC maps=0.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | S2 | tests/Antiphon.Tests -> bin-c2187-reverse/ | reverse-login-unit | `/*/Antiphon.Tests.Review/(ReviewIdentityMapperTests*)\|(ReviewViewerIdentityCatalogTests*)\|(ReviewGateAskIdentityTests*)/*` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, V-8, V-9, V-10, R-1, R-2 | all listed, 0 failed | 24 | 12 | true |
