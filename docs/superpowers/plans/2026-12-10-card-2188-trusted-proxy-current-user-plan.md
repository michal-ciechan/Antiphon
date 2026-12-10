# CARD-2188 point 5: trusted-proxy login on ICurrentUser

## Problem and evidence

CARD-2188 point 5 is open. Points 1, 2, 3 and 6 are already on `origin/master` `ba90ad7de1faa7b6e40fec6928bef4841cd18fce`. This plan does not redo them. The investigation is `docs/investigations/2026-12-10-card-2188-trusted-proxy-identity.md` at `98013c60cbe9373fdd467ad84375454dd87b93c3` on `feat/card-task-c2910f20`. This plan re-read the stamp, the viewer, and the two audit call sites on this branch, which is that same master tip.

GitHub [#96](https://github.com/michal-ciechan/Antiphon/issues/96) was read from the public issue page. No comment, label, or close. The owner comment of 2026-11-30 says item 5 is unbuilt: actions outside the review engine still run as the fixed default user. The card `644be362-c15a-44a9-9ae5-29b7b0feec93` is InProgress on board Antiphon and repeats that sentence. getting-started says the same at `docs/features/012-review-engine/getting-started.md:1671-1672`.

Complexity is **small**. One slice. No migration, no route, no new principal, no settings key. Verification design below adopts this plan's one `### Checkpoints` table. There is one slice.

This is not a structural change. `ICurrentUser` stays the request user. `CurrentUserMiddleware` stays the only writer of `HttpContext.Items["CurrentUser"]`.

`GET /api/runner-defaults` and `GET /api/session-runners` were not read. This worktree's `127.0.0.1:17202` refused the connection. The plan does not name a fleet host. Checkpoints omit `--runner` and `--platform`. The card platform is Any.

## Follow-up, not this plan

Point 4, generic OIDC sign-in, is a separate **large** slice. `Review:Auth:Mode` is `None` or `GitHub` only (`ReviewAuthModes` in [ReviewAuthSettings.cs](../../../server/Application/Settings/ReviewAuthSettings.cs) 6–16; `Mode` at 29–30). A new mode needs an issuer, a client, and the claim used as the login, then the existing `ReviewIdentityMapper`, plus startup validation, the login route, the cookie session, and a test surface beside GitHub sign-in. Do not plan or edit it here.

## Ground truth

| Claim | What the code does | Verdict |
|---|---|---|
| Every request's `ICurrentUser` is the seeded admin id and the name `admin`. | [CurrentUserMiddleware.cs](../../../server/Api/Middleware/CurrentUserMiddleware.cs) `DefaultAdminId` / `DefaultAdminUserName` at 19–20. `InvokeAsync` always constructs `DefaultCurrentUser` with those two values at 35. The DI factory only reads `Items["CurrentUser"]` ([AntiphonComposition.cs](../../../server/Composition/AntiphonComposition.cs) 630–636). No other assignment exists under `server/`. | Open. This is the slice. |
| The trusted-proxy header already becomes the review viewer, after `Review:Identity`. | [ReviewViewer.cs](../../../server/Application/Review/ReviewViewer.cs) `Resolve` 60–65: when `AllowViewerHeader` is on, GitHub sign-in is off, and the header is non-whitespace, the trimmed header is `Map`'d. Login is `mapped.Login`. The factory passes `ICurrentUser.UserName` only as the fallback ([AntiphonComposition.cs](../../../server/Composition/AntiphonComposition.cs) 1587–1591). | Correct for review. This slice reads that same predicate. It does not change `Resolve`'s login. |
| BYOA and GitHub sign-in win over the header inside `Resolve`. | Early returns at 46–54 and 56–58. | Keep. The middleware runs before either principal exists, so it cannot see them. See D-4. |
| Operator release and abandon record `ICurrentUser.UserName` and do not decide from it. | [SessionEndpoints.cs](../../../server/Api/Endpoints/SessionEndpoints.cs) 212–215 and 224–227 build `"{UserName} (operator token)"` after `OperatorCredential.Require`. Neither file needs an edit. | The recorded string changes when the stamp changes. Authorization stays the token. |
| Abandon rejects an actor string longer than 200 characters. | [SessionMessageQueueService.Abandon.cs](../../../server/Application/Services/SessionMessageQueueService.Abandon.cs) 20–21. The suffix `" (operator token)"` is 17 characters, so a `UserName` longer than 183 makes a valid operator-token abandon throw. | The stamp must refuse that length (D-3). |
| `UserId` is a real `Users` row on the paths that store it. | Seeded admin is `Users` id `a0000000-0000-0000-0000-000000000001`, name `admin` ([AppDbContext.cs](../../../server/Infrastructure/Data/AppDbContext.cs) 765–773). `GateDecision.DecidedBy` is a required FK ([AppDbContext.cs](../../../server/Infrastructure/Data/AppDbContext.cs) 974–977; writers [GateEndpoints.cs](../../../server/Api/Endpoints/GateEndpoints.cs) 50 and 101). `AuditRecord.UserId` is an FK ([AppDbContext.cs](../../../server/Infrastructure/Data/AppDbContext.cs) 1048–1051; writer [AgentTuiProfileService.cs](../../../server/Application/Services/AgentTuiProfileService.cs) 1899). Pin reconcile uses `PinPrincipal.Operator(user.UserId)` ([AgentPinnedInstructionEndpoints.cs](../../../server/Api/Endpoints/AgentPinnedInstructionEndpoints.cs) 89). | `UserId` stays `DefaultAdminId`. A new id with no row fails those writes or becomes a new principal. |
| Two tests pin the recorded name `admin`. | [ExpectationHoldReleaseEndpointTests.cs](../../../tests/Antiphon.Tests/Api/ExpectationHoldReleaseEndpointTests.cs) 66–72 (`Released by admin (operator token)`, author `operator:admin (operator token)`, event detail). [SessionQueueAbandonTests.cs](../../../tests/Antiphon.Tests/Api/SessionQueueAbandonTests.cs) 93 (`admin (operator token)`). | Stay as written. Neither request sends the viewer header. See Existing tests. |

## Decisions

- D-1. One slice, S1. On a request the trusted-proxy header authenticates, `ICurrentUser.UserName` becomes the mapped login (`ReviewIdentityMapper.Map` of the trimmed header, the same login `ReviewViewer.Resolve` would use). `UserId` stays `CurrentUserMiddleware.DefaultAdminId`. `IpAddress` stays the remote address. Every other request keeps `DefaultAdminUserName` (`admin`). Rejected: inventing a `Users` row per proxy identity. That is a migration, a unique `UserName` of max 100, and a new principal on `DecidedBy` and pin reconcile. Rejected: `Guid.Empty` or a hash. `GateDecision.DecidedBy` and `AuditRecord.UserId` are FKs to `Users`. Rejected: stamping the raw header. Point 5 is the identity the review engine already resolved. Rejected: stamping `DefaultViewerLogin`, the display-name header, the email header, or the GitHub login. Those are not the trusted-proxy header.
- D-2. One predicate, on `ReviewViewer`. Add `HeaderViewerLogin(ReviewSettings, string? header, ReviewIdentityMapper?)`. It returns null unless `AllowViewerHeader` is on, `Auth.IsGitHub` is false, and the header is non-whitespace. Otherwise it returns `mapper.Map(header.Trim()).Login`, or the trimmed header when `mapper` is null (the same null-mapper branch as `Resolve` at 64). An empty login returns null. `Resolve` uses this predicate for the header branch at 60–62 and for `fromHeader` at 69, so the two copies cannot drift. `Resolve`'s login, display name, email, teams, and early returns stay. Rejected: copying the Boolean into the middleware only. The next edit of one copy would stamp a different person than the review UI shows.
- D-3. The middleware adopts that login only when it is non-empty and its length is at most 183. Otherwise it keeps `admin`. 183 is `200 - " (operator token)".Length`, from abandon's `abandonedBy.Length > 200` check. A longer mapped login would turn a token-authorized abandon into `ValidationException`. `ExpectationHoldAudit.ReleaseAuthor` already truncates the comment author to 200; that truncation is not the cap. The review viewer keeps the full login. A mapped login longer than 183 therefore disagrees with `ReviewViewer.Login` and records `admin`. Rejected: truncating to 183. Two long identities would share one audit prefix. Rejected: writing the long name and letting abandon fail. That is a new refusal of an already-authorized operator action.
- D-4. `CurrentUserMiddleware` stays where it is, before `UseAuthentication` and `ByoaKeyMiddleware` ([Program.cs](../../../server/Program.cs) 190–197). It does not read `HttpContext.User`. The principal is not there yet. GitHub mode is excluded by `!Auth.IsGitHub`, which does not need the cookie. A request that also carries a BYOA key still gets the mapped header on `ICurrentUser` while `ReviewViewer` stays the key owner. That split is the recorded name only. BYOA scopes, the operator token, and `UserId` do not change. Rejected: moving the middleware to after `ByoaKeyMiddleware`. Authentication failures would lose the `UserName` log property, and BYOA does not read `ICurrentUser`.
- D-5. Options and the mapper are resolved with `GetService` from the request, not constructor injection. A host that does not register `IOptions<ReviewSettings>` keeps `admin`. That is today's `ReleaseHost` ([ExpectationHoldReleaseEndpointTests.cs](../../../tests/Antiphon.Tests/Api/ExpectationHoldReleaseEndpointTests.cs) 241–251). The middleware does not re-derive the Development default of `AllowViewerHeader`; composition already did ([AntiphonComposition.cs](../../../server/Composition/AntiphonComposition.cs) 152). Header name is `ViewerHeaderName` when set, otherwise `ReviewViewer.HeaderName`, matching the factory at 1589.
- D-6. The header grants no rights. Operator release and abandon still require the operator token. Review gate permission still uses `ReviewViewer` and `HeaderViewerRequiredRepoPermission`. Pin principal, gate `DecidedBy`, and CLI-profile audit `userId` stay the seeded admin id, so those files are not edited and their attribution does not change. What changes is the recorded name: `SessionEndpoints` audit strings, and the Serilog `UserName` property. A client who can send the header, because the deployment did not strip it, can choose that recorded text within 183 characters. The text is not an authorization input. The deployment trust boundary in getting-started (strip the header at the proxy, restrict ingress to the proxy) stays the boundary.
- D-7. `Map` stays the existing mapper. The first uncached identity can block on the resolver for up to `ReviewIdentityMapper.MaxResolverTimeout` (5 seconds), now on any request that carries the header, not only when something resolves `ReviewViewer`. The cache then hits. No new timeout, no new catch. Tests set no `ResolverUrl` and no `IHttpClientFactory`.
- D-8. No new session that waits for input. Parking stays disabled (CARD-1083). This slice adds no release deadline. Activation is a server restart. No migration, no client bundle, no runner binary, no settings change.
- D-9. Code rebases the task branch onto `origin/master` and never merges `origin/master` into the branch. This plan branch is fast-forward-only from `ba90ad7de1faa7b6e40fec6928bef4841cd18fce` and is not rebased here.

### Operator defaults

No operator choice is required to dispatch TestDesign. The defaults above are D-1 through D-9.

## Slices

### S1. Stamp the mapped proxy login, keep the admin id

Red commit first (`S1-red`). Production behavior is unchanged. The new test class is the only file. The four red methods fail at an assertion. The four controls pass.

Fix commit (`S1`):

- [CurrentUserMiddleware.cs](../../../server/Api/Middleware/CurrentUserMiddleware.cs) `InvokeAsync` 28–45. After the IP log and before the `DefaultCurrentUser` at 35, apply D-1, D-3, and D-5. Update the class comment at 6–8 so it no longer says every request is the hardcoded admin. Add the public const `MaxRecordedProxyNameLength = 183`.
- [ReviewViewer.cs](../../../server/Application/Review/ReviewViewer.cs). Add `HeaderViewerLogin` (D-2). `Resolve` 60–69 calls it for the header decision and still maps that same raw header itself. Do not pass `fallbackLogin` into the helper. Do not take a `ClaimsPrincipal`.
- [getting-started.md](../../features/012-review-engine/getting-started.md) 1671–1672. Replace the clause that says non-review actions still run as the default user. Keep the generic OIDC sentence as not built (point 4). State that a header-authenticated request records the mapped login on `ICurrentUser.UserName`, that `UserId` stays the seeded admin, and that the header grants no rights.
- [antiphon-api.md](../../antiphon-api.md) 14–16. Same fact: `UserId` stays `a0000000-0000-0000-0000-000000000001`; `UserName` is `admin` unless this header path stamps the mapped login.

Do not edit `SessionEndpoints.cs`, `ReviewIdentityMapper.cs`, `ReviewService.cs`, `ReviewLayer*`, `CliProfile*`, `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, or `HostStats*`.

#### Red witness

New class `tests/Antiphon.Tests/Api/TrustedProxyCurrentUserTests.cs`, namespace `Antiphon.Tests.Api`, `[Category("Unit")]`. No `[Category("Integration")]`, no `[NotInParallel]`, no Postgres.

Each test builds one `WebApplication` with `UseTestServer`, environment `Testing`, logging cleared, `IOptions<ReviewSettings>` and `IOptionsMonitor<ReviewSettings>` around that test's settings, `ReviewIdentityMapper` with `NullLogger` and no HTTP client, the production `ICurrentUser` factory shape (read `Items["CurrentUser"]` or throw), and `UseMiddleware<CurrentUserMiddleware>`. `GET /who` returns the resolved `UserId` and `UserName`. A missing options registration is not this host: the controls that need "no review services" are the existing release host, which is not in this class.

`Header_rule_stamps_mapped_login_and_keeps_admin_id`:

- `AllowViewerHeader = true`. Rule `Replace["."] = "-"`. No `ResolverUrl`.
- Header `X-Review-Viewer: first.last`.
- Arrange: the response status is 200. That passes on this base.
- The first failing assertion on this base is:

```csharp
who.UserName.ShouldBe("first-last");
```

Today the stamp at line 35 returns `admin`. The same test then asserts `who.UserId` equals `CurrentUserMiddleware.DefaultAdminId`. That second assertion passes on this base and must stay after the name assertion. A red run whose first failure is the status check, or a red run with zero tests, is a stub.

The other three red methods fail the same way (observed name is `admin`). They are separate methods so a failure of the first does not hide them:

- `Header_override_stamps_mapped_login_and_keeps_admin_id`. Overrides `first.last` / `github` = `flast`. No rule. Header `first.last`. First failing assertion: `who.UserName.ShouldBe("flast")`, then the admin id. A fix that only applies the `.` to `-` rule stays red here.
- `Custom_viewer_header_name_stamps_mapped_login`. `ViewerHeaderName = "X-Proxy-User"`. Send `X-Proxy-User: first.last` and also `X-Review-Viewer: someone.else`, with the same `.` to `-` rule. First failing assertion: `who.UserName.ShouldBe("first-last")`. A fix that always reads `X-Review-Viewer` returns `someone-else` after the fix and is still red. On this base both headers are ignored, so the observed name is `admin`.
- `Mapped_login_at_the_abandon_limit_is_stamped`. No rule. Header value is `'a'` repeated 183 times. The test hardcodes 183. It does not read `MaxRecordedProxyNameLength` to build the string. First failing assertion: `who.UserName.ShouldBe(new string('a', 183))`, then the admin id.

Controls, green on this base and green after S1:

- `Header_disabled_keeps_seeded_admin`. `AllowViewerHeader = false`, header `first.last`, `Replace["."] = "-"`. `UserName` is `admin`, `UserId` is the admin id.
- `GitHub_mode_keeps_seeded_admin`. `AllowViewerHeader = true`, `Auth.Mode = GitHub`, header `first.last`, rule suffix `-mapped` (mapped login `first.last-mapped`). `UserName` is `admin`.
- `Missing_header_and_default_viewer_keep_seeded_admin`. Three requests on one host whose settings have `AllowViewerHeader = true` and `DefaultViewerLogin = "ops"`: no viewer header; header value `"   "`; no header again. Each `UserName` is `admin`, not `ops`. One executed test.
- `Mapped_login_past_the_abandon_limit_keeps_seeded_admin`. Header value is `'a'` repeated 184 times. `UserName` is `admin`. This is what makes a missing cap fail after the fix.

No `[Arguments]` rows. The eight method names were checked as prefixes of each other: none is a prefix of another, so a later method-scoped mutation filter cannot collide.

#### Existing tests that pin `admin`

They stay byte-for-byte, and they are not checkpoint rows.

| Test | Why the assertion stays `admin` |
|---|---|
| `ExpectationHoldReleaseEndpointTests.C650_Release_without_the_operator_token_is_refused_and_releases_nothing` | `ReleaseHost` does not register review settings and does not send a viewer header (247–274). D-5 keeps that host on `admin`. The three assertions at 66–72 stay the no-header pin. The class is Integration, `NotInParallel("MessageQueue")`, and uses the expectation fixture's Postgres. |
| `SessionQueueAbandonTests.Abandon_requires_operator_and_reason_and_is_idempotently_audited` | The client does not send a viewer header. An absent header stays `admin` even when `AllowViewerHeader` is on. The summary assertion at 93 stays. The class is Integration and shares `MessageQueue`. |

`SessionEndpoints` interpolates `UserName` with no other branch. The new class is the witness that the string those lines already write will be the mapped login. Do not add a header case to either integration class in this slice.

## Existing tests affected

No migration, public DTO, route, operation label, remote script, or statement budget changes. No OS branch.

[tests/impacted-classes.json](../../../tests/impacted-classes.json) (CARD-1782). No row matches `CurrentUserMiddleware.cs` or `ReviewViewer.cs`. None.

`ReviewTrustedProxyViewerTests` is in the checkpoint because S1 edits the predicate `Resolve` already tests (display name, email, GitHub sign-in, unmapped viewers key). Those six methods are unchanged and green on both commits. `An_unknown_required_header_permission_is_a_settings_problem` has three `[Arguments]` rows. The class executes 8 results.

## Performance budget

No test was executed for this plan. The reading is `ba90ad7de1faa7b6e40fec6928bef4841cd18fce` on this Linux worktree. There is no measured p95 for the eight new methods. The figures are provisional. [docs/investigations/2026-11-30-dev-loop-speed.md](../../investigations/2026-11-30-dev-loop-speed.md) measured granted `Antiphon.Tests` checkpoint builds at median 507 seconds and p90 784 seconds (n=105). That census is not this SHA and is not a p95 of these methods. Each closed row uses `EstimatedMinutes` 14, which covers 784 seconds plus that census's startup. Two times 784 seconds is 26.2 minutes. The importer's row ceiling is `max(15, 3 * EstimatedMinutes)` = 42 minutes, wider than the R5 formula. CARD-1404 owns that gap. Do not add an explicit row timeout above that derivation. Do not set a lower `--total-timeout`. No `totalTimeoutOverrideReason`.

A selection, row, batch, or run observed over 30 minutes gets a Debug task with that timing. Each checkpoint invocation is one row. Fourteen minutes is under that line, so no Debug task is owed on the estimate. The two rows are two commits. Code runs one `--after` per invocation. A whole-table invocation on one tree is impossible: the red commit and the fix commit are not one tree.

Case time is not the 14 minutes. The build is. Each test starts one in-process TestServer. There is no AppHost, no Postgres, no container, no git, no phone-home, and no resolver HTTP. A fresh host per test is the isolation, because `ReviewSettings` is fixed when the host starts. That host is not the shared-setup case R3 reserves for a database or AppHost.

Selection: the two classes in the checkpoint filter. Project: `tests/Antiphon.Tests`. Category: Unit. The new class has no extra category. `ReviewTrustedProxyViewerTests` is Unit.

Phases, all provisional:

| Phase | Owner |
|---|---|
| Container, schema, seed | None |
| Body | In-process TestServer. `Map` runs the rule or the override table. No resolver call |
| Teardown | Host dispose |
| Build and slot wait | Outside the case budget. The checkpoint row reports them separately (CARD-1531). Output paths are `bin-c2188-red/` and `bin-c2188/` |

Recording: each row's `report.json` and TRX under its results root (gitignored). Membership is the eight new methods plus the eight existing viewer results. External calls: none. Unavailable phases stay unknown. Build time and build-slot wait are reported apart from case time.

The same census reports `Antiphon.Tests` slot-wait median 45 seconds and p90 421 seconds. Slot wait stays outside `EstimatedMinutes`. Exit 4 is reported and is not retried unleased.

### Cost

Ordinary Code floor is 28 minutes, the sum of `EstimatedMinutes`. `--expect-about` for a Code dispatch is that sum plus authoring time. `checkpoints: docs/superpowers/plans/2026-12-10-card-2188-trusted-proxy-current-user-plan.md@<full plan commit sha> section "### Checkpoints"`.

## Verification design

Appended by TestDesign. The fix decisions D-1 through D-9 and the S1 file list are unchanged. This section is the ordinary scope. The file has one `### Checkpoints` heading, the table at the end of this section. TestDesign ran zero builds, zero tests, and zero positive controls.

The trusted-proxy header only changes the recorded name, never an authorization decision. `ICurrentUser.UserId` stays `CurrentUserMiddleware.DefaultAdminId` (`a0000000-0000-0000-0000-000000000001`). `OperatorCredential.Require` runs in `SessionEndpoints` at 212–213 and 224–225 before either method interpolates `UserName` at 214 and 227, and `Require` is not passed the header or the name. A spoofed oversized header, 184 `a`s, which is more than 183, leaves the name `admin` (V-8). A spoofed empty header leaves the name `admin` (V-7): the absent header and the whitespace value `"   "`. `""` is the same `IsNullOrWhiteSpace` rejection as `"   "`. Neither request adopts `DefaultViewerLogin`.

### Inspection

- `CurrentUserMiddleware.cs` (64 lines). `DefaultAdminId` and `DefaultAdminUserName` at 19–20. `InvokeAsync` 28–45 always constructs `DefaultCurrentUser` at 35. No header read. | V-1 through V-8. The class comment at 6–8 is the S1 text edit, not a row.
- `ReviewViewer.Resolve` 41–77. Header branch 60–62. `fromHeader` 69. BYOA return 46–54. GitHub return 56–58. `HeaderViewerLogin` is absent on this tip. `Map` of an empty trimmed identity returns an empty login (`ReviewIdentityMapper.Map` 65–66). | V-1, V-5, V-6, V-7, R-1. Display name, email, and teams stay on R-1.
- `AntiphonComposition.cs` 630–636 reads `Items["CurrentUser"]`. The review factory at 1587–1594 passes `ICurrentUser.UserName` only as `Resolve`'s fallback, and it chooses `ViewerHeaderName` or `ReviewViewer.HeaderName` at 1589. | V-3. The factory is not edited.
- `Program.cs` 190–197. `CurrentUserMiddleware` is before `UseAuthentication` and `ByoaKeyMiddleware`. | Exclusion. D-4. The pipeline is not moved.
- `SessionEndpoints.cs` 202–228 and `SessionMessageQueueService.Abandon.cs` 20–21 (`abandonedBy.Length > 200`). The suffix `" (operator token)"` is 17 characters, so 183 is the longest name that still abandons. | V-4, V-8, G-2, G-6. These files are not edited.
- `ExpectationHoldReleaseEndpointTests` 33–73 and `ReleaseHost` 237–274. Integration, `NotInParallel("MessageQueue")`, Postgres. The host does not register `IOptions<ReviewSettings>` and `PostAsync` sends no viewer header. Assertions at 66–72 pin `admin`. | R-2. Not a row.
- `SessionQueueAbandonTests` 23–98. Integration, `NotInParallel("MessageQueue")`. The abandon client sends no viewer header. The summary assertion at 93 pins `admin (operator token)`. | R-2. Not a row.
- `ReviewTrustedProxyViewerTests` (109 lines), `[Category("Unit")]`. Six methods. `An_unknown_required_header_permission_is_a_settings_problem` has three `[Arguments]` rows, so the class executes 8 results. No `[Category("Slow")]`. | R-1.
- `tests/impacted-classes.json`. No row matches `CurrentUserMiddleware.cs` or `ReviewViewer.cs`. | Exclusion. CARD-1782 none.
- `docs/testing-and-build.md` checkpoint schema (columns, parenthesized OR, fresh `bin-<name>/` at the build-output paragraph) and `docs/test-performance-standards.md` R10. | The checkpoint table and Cost.

### Delivery inventory

No new or changed asynchronous delivery. No queue, no outbox, no session input, and no `UserPrompt` transcript. Producer: `CurrentUserMiddleware` writes `HttpContext.Items["CurrentUser"]` for one request. Destination: the scoped `ICurrentUser` factory, then any reader of `UserName` (`SessionEndpoints` audit strings and the Serilog `UserName` property). Persistence boundary: the request scope only. A later request stamps again. There is no crash recovery and no enqueue to fail.

Observable receipt for this slice is `GET /who` returning `UserId` and `UserName` from that same `Items` key. The substitute is declared: an in-process `UseTestServer` host, not an audit row and not Postgres. The two integration tests remain the no-header audit recipients. A header-bearing audit row is not added. `SessionEndpoints` interpolates `UserName` with no other branch, so the `/who` name is the string those lines already write. Busy, already-eligible, and enqueue-failure cases do not apply.

### Proves it works now

Shared recipe for V-1 through V-8. New class `tests/Antiphon.Tests/Api/TrustedProxyCurrentUserTests.cs`, namespace `Antiphon.Tests.Api`, `[Category("Unit")]`. No `[Category("Integration")]`, no `[Category("Slow")]`, no `[NotInParallel]`, no Postgres. Each test builds one `WebApplication` with `UseTestServer`, environment `Testing`, logging cleared, `IOptions<ReviewSettings>` and `IOptionsMonitor<ReviewSettings>` for that test's settings, `ReviewIdentityMapper` with `NullLogger` and no HTTP client, the production factory shape (read `Items["CurrentUser"]` or throw), and `UseMiddleware<CurrentUserMiddleware>`. `GET /who` returns `UserId` and `UserName`. No `ResolverUrl`. The 183 and 184 tests hardcode those lengths and do not read `MaxRecordedProxyNameLength`.

Reachability: the middleware runs, then `/who` reads the item. Status 200 is arrange and passes on this base. The first failing assertion of each red method is the name assertion below. A throw, a status failure, or zero tests is not the witness. Classification of all eight: Unit. One executed result each. No `[Arguments]`.

- V-1: `Header_rule_stamps_mapped_login_and_keeps_admin_id`. Variant: `AllowViewerHeader` true, `Replace["."] = "-"`, header `X-Review-Viewer: first.last`. Case: one request. Oracle: `who.UserName.ShouldBe("first-last")`, then `who.UserId` equals `DefaultAdminId`. Unfixed red at the name assertion, actual `admin`. The id assertion passes on this base and stays after the name assertion.
- V-2: `Header_override_stamps_mapped_login_and_keeps_admin_id`. Variant: override `first.last` / `github` = `flast`, no rule, header `first.last`. Case: one request. Oracle: `who.UserName.ShouldBe("flast")`, then the admin id. Unfixed red at the name assertion, actual `admin`. A fix that only applies the `.` to `-` rule stays red here.
- V-3: `Custom_viewer_header_name_stamps_mapped_login`. Variant: `ViewerHeaderName = "X-Proxy-User"`, the same `.` to `-` rule, `X-Proxy-User: first.last` and `X-Review-Viewer: someone.else`. Case: one request. Oracle: `who.UserName.ShouldBe("first-last")`. Unfixed red, actual `admin`. After the fix, a middleware that always reads `X-Review-Viewer` returns `someone-else` and stays red.
- V-4: `Mapped_login_at_the_abandon_limit_is_stamped`. Variant: no rule, header of `a` repeated 183 times. Case: one request. Oracle: `who.UserName.ShouldBe(new string('a', 183))`, then the admin id. Unfixed red at the name assertion, actual `admin`.
- V-5: `Header_disabled_keeps_seeded_admin`. Variant: `AllowViewerHeader` false, header `first.last`, `Replace["."] = "-"`. Case: one request. Oracle: `UserName` is `admin` and `UserId` is the admin id. Unfixed green. This is the disabled-header control.
- V-6: `GitHub_mode_keeps_seeded_admin`. Variant: `AllowViewerHeader` true, `Auth.Mode = GitHub`, header `first.last`, rule suffix `-mapped` (mapped login `first.last-mapped`). Case: one request. Oracle: `UserName` is `admin`. Unfixed green.
- V-7: `Missing_header_and_default_viewer_keep_seeded_admin`. Variant: `AllowViewerHeader` true and `DefaultViewerLogin = "ops"`. Case: three requests on one host, one executed test: no viewer header; header `"   "`; no header again. Oracle: each `UserName` is `admin`, not `ops`. Unfixed green. This is the empty-header spoof.
- V-8: `Mapped_login_past_the_abandon_limit_keeps_seeded_admin`. Variant: header of `a` repeated 184 times. Case: one request. Oracle: `UserName` is `admin`. Unfixed green. This is the oversized spoof. A missing cap fails here after the fix.

The eight method names are not prefixes of one another. `Header_rule_`, `Header_override_`, and `Header_disabled_` differ after the shared stem. `Mapped_login_at_` and `Mapped_login_past_` differ after the shared stem.

### Guards the regression

- R-1: `ReviewTrustedProxyViewerTests` stays unedited and green on both commits. 8 executed results, 0 failed. Decisive assertions already in the file: `The_viewers_entry_is_found_by_the_unmapped_name_when_the_mapped_login_has_none` expects login `first-last`; `GitHub_sign_in_ignores_the_proxy_headers_and_is_never_mapped` expects login `Dev`; `Display_name_and_email_headers_count_only_for_a_header_named_viewer` expects the header display name and email only for a header-named viewer. Classification: Unit, not Slow.
- R-2: the two no-header controls stay byte-for-byte and are not checkpoint rows. `ExpectationHoldReleaseEndpointTests.C650_Release_without_the_operator_token_is_refused_and_releases_nothing` keeps the three `admin` assertions at 66–72. `SessionQueueAbandonTests.Abandon_requires_operator_and_reason_and_is_idempotently_audited` keeps `audit.Summary.ShouldContain("admin (operator token)")` at 93. Classification: Integration, not Slow. A missing token is still refused. The recorded name stays `admin` because neither request sends the viewer header.

### Guard inventory

Seven safety-critical stamp guards. Each maps to one PC. Display name, email, and teams are R-1 inside both rows, not an eighth control: this slice does not decide from them. The operator-token check is not a new guard. `Require` does not read the header, and S1 does not edit `SessionEndpoints.cs`. G-2 is the authorization pin this slice does own: the id used for `DecidedBy`, pin reconcile, and CLI-profile audit stays the seeded admin.

| ID | Decision and guard | V/R | Control |
|---|---|---|---|
| G-1 | D-1, D-2. The recorded name is `Map` of the trimmed header, the same login `Resolve` would use. The raw header is not the name. | V-1 | PC-1 |
| G-2 | D-1, D-6. A header that stamps a name still uses `DefaultAdminId`. The header does not become a principal. | V-1, and the id assertion on V-2 and V-4 | PC-2 |
| G-3 | D-2. `AllowViewerHeader` false keeps `admin` even when the rule would map `first.last` to `first-last`. | V-5 | PC-3 |
| G-4 | D-2, D-4. GitHub mode keeps `admin`. The header is not mapped onto `ICurrentUser`. | V-6 | PC-4 |
| G-5 | D-5. Only `ViewerHeaderName` is read. A second `X-Review-Viewer` value does not become the name. | V-3 | PC-5 |
| G-6 | D-3, D-6. A mapped login longer than 183 stays `admin`, so a token-authorized abandon is not turned into `ValidationException`. | V-8 | PC-6 |
| G-7 | D-1, D-2, D-6. An empty or whitespace header stays `admin` and does not adopt `DefaultViewerLogin`. | V-7 | PC-7 |

guards=7, mapped=7, missing=0, duplicate PC maps=0.

### Positive controls

Code runs V/R only. Review judges this pack before land. SourceLanding Mutation runs it after land, on the fix commit, after CP-2 is green. One compiling defect, one method, one `--treenode-filter`, then restore before the next. The checkpoint class filter is not a mutation filter. Zero tests or a build failure is not red. Post-land cycle: break, red, restore, green.

These payloads are unbound. `HeaderViewerLogin`, the middleware branch, and `TrustedProxyCurrentUserTests` do not exist at `6cd1ada8345a2e98e871214c17f56d3f0ade7654`. Binding required after Code. Classification of every row: `higher-tier-required`, reason `binding-missing`, until the binder records file, span, preimage, and the assertion text at the landed sources.

Deleting only `IsNullOrWhiteSpace` is not PC-7. Trim of `"   "` is empty, and D-3 still refuses an empty login, so V-7 stays green. PC-7 writes the raw header when the helper returns null and the header is non-null.

| PC | Compiling defect | Exact method and red assertion |
|---|---|---|
| PC-1 | Break G-1. `HeaderViewerLogin` returns the trimmed header and does not call `Map`. | `Header_rule_stamps_mapped_login_and_keeps_admin_id`. `who.UserName.ShouldBe("first-last")`, actual `first.last`. |
| PC-2 | Break G-2. The proxy stamp uses `Guid.NewGuid()` as `UserId`. | `Header_rule_stamps_mapped_login_and_keeps_admin_id`. `UserId` is not `DefaultAdminId`. |
| PC-3 | Break G-3. Drop the `AllowViewerHeader` conjunct. | `Header_disabled_keeps_seeded_admin`. `UserName` is `first-last`. |
| PC-4 | Break G-4. Drop the `!Auth.IsGitHub` conjunct. | `GitHub_mode_keeps_seeded_admin`. `UserName` is `first.last-mapped`. |
| PC-5 | Break G-5. Always read `X-Review-Viewer` and ignore `ViewerHeaderName`. | `Custom_viewer_header_name_stamps_mapped_login`. `UserName` is `someone-else`. |
| PC-6 | Break G-6. Adopt the login with no length cap. | `Mapped_login_past_the_abandon_limit_keeps_seeded_admin`. `UserName` is 184 `a`s. |
| PC-7 | Break G-7. When `HeaderViewerLogin` returns null and the header is non-null, set `UserName` to the raw header. | `Missing_header_and_default_viewer_keep_seeded_admin`. The whitespace request's `who.UserName.ShouldBe("admin")`, actual `"   "`. The no-header request stays `admin`. |

| PC | Filter |
|---|---|
| PC-1 | `/*/*/TrustedProxyCurrentUserTests/Header_rule_stamps_mapped_login_and_keeps_admin_id` |
| PC-2 | `/*/*/TrustedProxyCurrentUserTests/Header_rule_stamps_mapped_login_and_keeps_admin_id` |
| PC-3 | `/*/*/TrustedProxyCurrentUserTests/Header_disabled_keeps_seeded_admin` |
| PC-4 | `/*/*/TrustedProxyCurrentUserTests/GitHub_mode_keeps_seeded_admin` |
| PC-5 | `/*/*/TrustedProxyCurrentUserTests/Custom_viewer_header_name_stamps_mapped_login` |
| PC-6 | `/*/*/TrustedProxyCurrentUserTests/Mapped_login_past_the_abandon_limit_keeps_seeded_admin` |
| PC-7 | `/*/*/TrustedProxyCurrentUserTests/Missing_header_and_default_viewer_keep_seeded_admin` |

### Out of scope

- Point 4, generic OIDC sign-in.
- Creating `Users` rows, changing `ICurrentUser`, or moving `CurrentUserMiddleware` in the pipeline.
- `SessionEndpoints.cs`, the abandon length check, `ReleaseAuthor`, review gate permission, BYOA scopes, pin principal, and CLI-profile audit. The header is not an input to those decisions.
- Stamping `DefaultViewerLogin`, the display-name header, or the email header onto `ICurrentUser`. V-7 pins that `ops` is not the name. R-1 pins display name and email on `ReviewViewer`.
- A character filter beyond `Trim` and the 183 cap. The proxy strip remains the trust boundary.
- A header case on either integration class. Both stay no-header controls (R-2).
- `IpAddress`. D-1 keeps the remote address. No test reads it. It is not an authorization input.
- An empty login produced by `Map` from a non-whitespace header. No planned header maps to empty. The empty spoof is V-7.

### Existing tests affected

No migration, public DTO, route, operation label, remote script, or statement budget. CARD-1782: none.

The two tests that pin `admin` stay as no-header controls. They are not checkpoint rows.

| Test | Classification | Why the assertion stays `admin` |
|---|---|---|
| `ExpectationHoldReleaseEndpointTests.C650_Release_without_the_operator_token_is_refused_and_releases_nothing` | Integration, not Slow | `ReleaseHost` does not register review settings and does not send a viewer header. The three assertions at 66–72 stay. |
| `SessionQueueAbandonTests.Abandon_requires_operator_and_reason_and_is_idempotently_audited` | Integration, not Slow | The client does not send a viewer header. The summary assertion at 93 stays. |

`ReviewTrustedProxyViewerTests` is Unit, not Slow, and is in both rows because S1 extracts the predicate `Resolve` already tests. Its six methods are not edited.

### Cost

- Ordinary V/R floor (Code) = 14 + 14 = **28 minutes** estimated. That is the sum of `EstimatedMinutes`. It is not a measured p95 of these methods. The plan's census (median 507 seconds, p90 784 seconds, n=105) is the build, not the case. Slot wait stays outside the 28.
- PC floor (Mutation) = 7 controls × 2 sides × 14 minutes = **196 minutes** estimated. Each side re-leases its own build. Incremental time was not measured, so each side uses the same 14-minute build figure. Code does not pay this floor.
- Total = 28 + 196 = **224 minutes** estimated.
- Method-scoped filters save test time only. Fifteen other results are in-process and well under a second each, so one side saves under a minute against the 16-result filter, about 14 minutes across 14 sides. Build time is not saved. A mutant loop re-leases per build.
- R10. Process starts per new test, setup and code under test: 0. No git, dotnet, shell, Postgres, AppHost, or resolver HTTP. V-7 uses one host and three requests, still in process. `ReviewTrustedProxyViewerTests` starts nothing. Pass or fail does not depend on host speed. `MaxResolverTimeout` is not in play. No seam or budget gap. Do not route back to Plan.
- Per invocation the two commits cannot share a run. One row's derived total allowance is `max(30, 2 * 14 + 10)` = 38 minutes. The derived row timeout is `max(15, 3 * 14)` = 42 minutes. No `totalTimeoutOverrideReason`. No `--row-timeout` and no lower `--total-timeout`.

### Checkpoints

Closed list. One build per row. `After` differs (`S1-red` and `S1`), so the importer refuses a reused build, and the rows do not share one. Each build is a fresh `bin-<name>/` ending in a forward slash. Neither path contains `ref`. `Min` 16 is the executed-result floor. Failed tests count as executed. `EstimatedMinutes` 14 is the adopted provisional wall for the build plus these methods.

The filter, copied as the tool argument, is `/*/*/(TrustedProxyCurrentUserTests*)|(ReviewTrustedProxyViewerTests*)/*`. Both operands have a trailing `*`. The pipe is escaped in the table. Neither class name is a prefix of the other. `TrustedProxyCurrentUserTests` is absent until S1-red, so CP-1's 16 results are that commit's eight new methods plus the viewer's eight. A zero-test TRX is not a red witness. A green CP-1 is a stub.

CP-1's four failures are V-1, V-2, V-3, and V-4. The primary first failing assertion is `who.UserName.ShouldBe("first-last")` in `Header_rule_stamps_mapped_login_and_keeps_admin_id`. The other three fail first at `ShouldBe("flast")`, `ShouldBe("first-last")`, and `ShouldBe(new string('a', 183))`. V-5, V-6, V-7, V-8, and R-1 pass on CP-1. CP-2 is those same 16 results, 0 failed.

Code runs one invocation per commit. Head mode. Omit `--runner` and `--platform`. The tool takes its own build slot. Do not wrap it in `build-slot`. Exit 75 means wait. Exit 4 means the row did not run: report it, and do not retry unleased or with `--no-slot`.

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-10-card-2188-trusted-proxy-current-user-plan.md --after S1-red --expected-source-sha <test-commit sha>`

and the same command with `--after S1` on the fix commit. Direct `dotnet build` stays on native `bin/` and `obj/` and does not pass `OutputPath`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Tests -> bin-c2188-red/` | proxy-red | `/*/*/(TrustedProxyCurrentUserTests*)\|(ReviewTrustedProxyViewerTests*)/*` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, V-8, R-1 | 16 executed, 12 passed, 4 failed, 0 skipped, exit 1; first failure who.UserName.ShouldBe("first-last") | 16 | 14 |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c2188/` | proxy-green | `/*/*/(TrustedProxyCurrentUserTests*)\|(ReviewTrustedProxyViewerTests*)/*` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, V-8, R-1 | 16 executed, 16 passed, 0 failed, 0 skipped, exit 0 | 16 | 14 |

## Mutation pack

The controls, filters, and red assertions are the Positive controls table above. Method-scoped, on the fix commit, after CP-2 is green. Not checkpoint rows. One filter per cycle, then restore. Zero tests or a build failure is not a red PC. Binding required after Code. Code does not run this pack.

## Rebase

Code and repair tasks rebase onto `origin/master` and never merge `origin/master` into the task branch (D-9). Do that before the first edit. This branch was cut at `ba90ad7de1faa7b6e40fec6928bef4841cd18fce`, which was `origin/master` when the plan was written. Rebase again if `CurrentUserMiddleware.cs` or `ReviewViewer.Resolve` changes before S1 lands. A merge commit in the branch is a land-gate refusal.
