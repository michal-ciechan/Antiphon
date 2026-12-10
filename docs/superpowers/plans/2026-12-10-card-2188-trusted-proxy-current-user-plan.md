# CARD-2188 point 5: trusted-proxy login on ICurrentUser

## Problem and evidence

CARD-2188 point 5 is open. Points 1, 2, 3 and 6 are already on `origin/master` `ba90ad7de1faa7b6e40fec6928bef4841cd18fce`. This plan does not redo them. The investigation is `docs/investigations/2026-12-10-card-2188-trusted-proxy-identity.md` at `98013c60cbe9373fdd467ad84375454dd87b93c3` on `feat/card-task-c2910f20`. This plan re-read the stamp, the viewer, and the two audit call sites on this branch, which is that same master tip.

GitHub [#96](https://github.com/michal-ciechan/Antiphon/issues/96) was read from the public issue page. No comment, label, or close. The owner comment of 2026-11-30 says item 5 is unbuilt: actions outside the review engine still run as the fixed default user. The card `644be362-c15a-44a9-9ae5-29b7b0feec93` is InProgress on board Antiphon and repeats that sentence. getting-started says the same at `docs/features/012-review-engine/getting-started.md:1671-1672`.

Complexity is **small**. One slice. No migration, no route, no new principal, no settings key. TestDesign is the next stage. This plan's `### Checkpoints` table is the closed row list TestDesign wraps. There is one slice.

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

- `Header_disabled_keeps_seeded_admin`. `AllowViewerHeader = false`, header `first.last`, rule would map. `UserName` is `admin`, `UserId` is the admin id.
- `GitHub_mode_keeps_seeded_admin`. `AllowViewerHeader = true`, `Auth.Mode = GitHub`, header `first.last`, rule would add a suffix. `UserName` is `admin`.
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

## Checkpoints

The closed rows are the one `### Checkpoints` table. TestDesign adds the verification design around this table and does not add a second `### Checkpoints` heading. Red and green are different commits, so they do not share a build. `Min` is the executed count. Failed tests count as executed. The class filter is the parenthesized form. Neither class name is a prefix of the other.

### Checkpoints

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Tests -> bin-c2188-red/` | proxy-red | `/*/*/(TrustedProxyCurrentUserTests*)\|(ReviewTrustedProxyViewerTests*)/*` | four stamp assertions red; four admin controls and the viewer class green | 16 executed, 12 passed, 4 failed, 0 skipped, exit 1 | 16 | 14 |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c2188/` | proxy-green | `/*/*/(TrustedProxyCurrentUserTests*)\|(ReviewTrustedProxyViewerTests*)/*` | mapped login stamped; admin id, length cap, and viewer predicate stay | 16 executed, 16 passed, 0 failed, 0 skipped, exit 0 | 16 | 14 |

CP-1's four failed tests are `Header_rule_stamps_mapped_login_and_keeps_admin_id`, `Header_override_stamps_mapped_login_and_keeps_admin_id`, `Custom_viewer_header_name_stamps_mapped_login`, and `Mapped_login_at_the_abandon_limit_is_stamped`. The primary first failing assertion is `who.UserName.ShouldBe("first-last")` in the rule method. A green CP-1 is a stub and does not count. A zero-test TRX is not a red witness.

Code runs one invocation per commit:

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-10-card-2188-trusted-proxy-current-user-plan.md --after S1-red --expected-source-sha <test-commit sha>`

and the same command with `--after S1` on the fix commit. Head mode. Omit `--runner` and `--platform`. The tool takes its own build slot. Do not wrap it in `build-slot`. Exit 75 means wait. Exit 4 means the row did not run: report it, and do not retry unleased or with `--no-slot`.

Direct `dotnet build` stays on native `bin/` and `obj/` and does not pass `OutputPath`. The paths above are the row outputs, each ending in a forward slash.

## Mutation pack

Method-scoped, on the fix commit, after CP-2 is green. Not checkpoint rows. One `--treenode-filter` per cycle, then restore before the next. The class filter above is not a mutation filter.

| PC | Mutation | Filter | Expected red assertion |
|---|---|---|---|
| PC-1 | `HeaderViewerLogin` returns the trimmed header and does not call `Map` | `/*/*/TrustedProxyCurrentUserTests/Header_rule_stamps_mapped_login_and_keeps_admin_id` | `UserName` is `first.last`, not `first-last` |
| PC-2 | Proxy stamp uses `Guid.NewGuid()` as `UserId` | `/*/*/TrustedProxyCurrentUserTests/Header_rule_stamps_mapped_login_and_keeps_admin_id` | `UserId` is not `DefaultAdminId` |
| PC-3 | Drop the `AllowViewerHeader` conjunct | `/*/*/TrustedProxyCurrentUserTests/Header_disabled_keeps_seeded_admin` | `UserName` is `first-last` |
| PC-4 | Drop the `!Auth.IsGitHub` conjunct | `/*/*/TrustedProxyCurrentUserTests/GitHub_mode_keeps_seeded_admin` | `UserName` is the mapped header |
| PC-5 | Always read `X-Review-Viewer`, ignore `ViewerHeaderName` | `/*/*/TrustedProxyCurrentUserTests/Custom_viewer_header_name_stamps_mapped_login` | `UserName` is `someone-else` |
| PC-6 | Adopt the login with no length cap | `/*/*/TrustedProxyCurrentUserTests/Mapped_login_past_the_abandon_limit_keeps_seeded_admin` | `UserName` is 184 `a`s |

Zero tests or a build failure is not a red PC. Restore every mutation before the green re-run of that same method.

## Out of scope

- Point 4, generic OIDC sign-in.
- Creating `Users` rows, changing `ICurrentUser`, or moving `CurrentUserMiddleware` in the pipeline.
- `SessionEndpoints.cs`, the abandon length check, `ReleaseAuthor`, review gate permission, BYOA scopes, pin principal, and CLI-profile audit.
- Stamping `DefaultViewerLogin`, the display-name header, or the email header onto `ICurrentUser`.
- A character filter beyond `Trim` and the 183 cap. The proxy strip remains the trust boundary.
- The two integration tests that pin `admin` for a request with no viewer header.

## Rebase

Code and repair tasks rebase onto `origin/master` and never merge `origin/master` into the task branch (D-9). Do that before the first edit. This branch was cut at `ba90ad7de1faa7b6e40fec6928bef4841cd18fce`, which was `origin/master` when the plan was written. Rebase again if `CurrentUserMiddleware.cs` or `ReviewViewer.Resolve` changes before S1 lands. A merge commit in the branch is a land-gate refusal.
