# CARD-2188 trusted-proxy identity against origin/master

Date: 2026-12-10. Compared on `origin/master` `ba90ad7de1faa7b6e40fec6928bef4841cd18fce` after `git fetch origin master`. Card `644be362-c15a-44a9-9ae5-29b7b0feec93`, board Antiphon, column InProgress, external GitHub #96. `gh` is not installed here; #96 was read from the public issue page. No tests were run and no product code was edited.

Verdict: open. Points 1, 2, 3 and 6 are met on that master tip. Points 4 and 5 are not. The card cannot close Done.

The owner comment on #96 (2026-11-30) already said the same split: headers, the header-viewer repo check, and the proxy docs were on master, with the username mapping tracked on #97, and items 4 and 5 unbuilt. The 2026-12-10 tree still matches that comment.

## Acceptance

### 1. Configurable identity header, plus optional display-name and email headers — met

`2ade3b53cc63186cad78a4d904431c46e30c6f59` (2026-11-30, on master).

- `Review:ViewerHeaderName` defaults to `X-Review-Viewer`; `ViewerDisplayNameHeader` and `ViewerEmailHeader` are optional (`server/Application/Settings/ReviewDecisionSettings.cs:549-556`).
- The request scope reads those three headers and passes them into `ReviewViewer.Resolve` (`server/Composition/AntiphonComposition.cs:1585-1594`).
- The identity header is used only while `AllowViewerHeader` is on and GitHub sign-in is off (`server/Application/Review/ReviewViewer.cs:60-62`). A `Viewers` display name wins over the display-name header (`:70`). Email is taken from the email header for a header-named viewer (`:75`, `:79`).
- The contract is written into `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.HeaderPermission.cs:137-165` (`X-Proxy-User` / `X-Proxy-Name` / `X-Proxy-Email`, and the default header name is ignored once `ViewerHeaderName` names another). Not executed this pass.

### 2. Username-to-login rule and/or alias table, per code host — met

`8b90f53b9656d0b17438e875bf8ea52da6a71188` (2026-11-30, on master). The #96 comment moved the deeper mapping to #97; the original sentence is present.

- Alias table: `Review:Identity:Overrides` is per identity and per host (`server/Application/Settings/ReviewIdentitySettings.cs:9-13`). Lookup is `Overrides[identity][host]` (`server/Application/Review/ReviewIdentityMapper.cs:110-113`).
- Rule: lowercase, then literal replace (the card's `.` to `-` example), then an optional regex, prefix and suffix (`ReviewIdentityMapper.cs:154-165`; settings `ReviewIdentitySettings.cs:33-50`).
- `ReviewViewer.Resolve` maps the header, default viewer, or current-user name before the login is used for gates (`ReviewViewer.cs:63-65`). The header-permission test maps `C2196.Jo.Proxy` to `c2196-jo-proxy` with source `rule` and checks permission on the mapped login (`ReviewEndToEndApiTests.HeaderPermission.cs:140-152`). Not executed this pass.

The declarative rule is one transform, not a different rule per host. `DefaultHost` is `github` (`ReviewIdentitySettings.cs:10`). Two hosts can differ through the alias table. getting-started still lists a user-set login, the reverse mapping, a C# script rule, and an admin view of seen identities as unbuilt (`docs/features/012-review-engine/getting-started.md:1634-1635`). Those are the #97 extras. The #96 "not built yet" sentence does not include them (`:1671-1672`).

### 3. Optional repo-permission check for header-mode viewers — met

Introduced in `2ade3b53cc63186cad78a4d904431c46e30c6f59`, fail-closed in `a95de848c072f0c7d5de468a01f469c210de178f` (2026-12-01, CARD-2196, on master).

- `Review:HeaderViewerRequiredRepoPermission` unset means no check (`ReviewDecisionSettings.cs:558-564`).
- An unknown value, `none` included, fails startup (`server/Composition/AntiphonComposition.cs:157-158`) and refuses every decision (`ReviewDecisionSettings.cs:570-572`, `server/Application/Review/ReviewService.cs:2605-2608`).
- With sign-in off and the setting set, `HeaderPermissionRefusalAsync` asks the code host for `viewer.Login` (the mapped login) and refuses when the rank is below the required rank, when the read fails, or when the host is not GitHub (`ReviewService.cs:2593-2631`). `DecideAsync` returns that as `review_gate_repo_permission` (`:2653-2657`). GitHub sign-in skips this check (`:2603`).
- The permission read prefers GitHub `role_name`, so `maintain` and `triage` stay distinct, and a custom role falls back to the base `permission` (`server/Infrastructure/Review/GitHubCodeHost.cs:1208-1231`). The same witness is in `tests/Antiphon.Tests/Review/GitHubCodeHostTests.cs:351-371`. Not executed this pass.
- The bearer is the host's GitHub App installation token when the app is configured, otherwise the host PAT (`GitHubCodeHost.cs:1355-1365`). That is the instance credential, not the viewer's OAuth token.

### 4. Generic OIDC sign-in mode beside GitHub — open

`Review:Auth:Mode` is `None` or `GitHub` only (`server/Application/Settings/ReviewAuthSettings.cs:8-15`). Any other mode fails startup (`:103-104`). The login route redirects to GitHub (`server/Api/Endpoints/ReviewAuthEndpoints.cs:55-72`). `ReviewAuthSettings.Issuer()` is the GitHub API root (`:84`), not an OIDC issuer. There is no issuer, client, or login-claim setting for a generic identity provider.

`Byoa:Gateway:Mode` `header-identity` (`ReviewAuthEndpoints.cs:46-52`) detects a proxy header. It is not an Antiphon OIDC code flow. getting-started says this mode is not built (`getting-started.md:1671-1672`).

### 5. Same resolved identity for non-review actions — open

`CurrentUserMiddleware` still sets every request's `ICurrentUser` to the seeded admin id and the name `admin` (`server/Api/Middleware/CurrentUserMiddleware.cs:19-20`, `:35`, `:49-51`). The DI registration only reads that item (`AntiphonComposition.cs:630-636`). No other assignment to `HttpContext.Items["CurrentUser"]` exists under `server/`.

The review viewer is a separate scoped object. It receives `ICurrentUser.UserName` only as the fallback when no header and no `DefaultViewerLogin` is set (`AntiphonComposition.cs:1587-1591`). Non-review callers keep the admin name. Two of them record it on operator actions: expectation-hold release and queued-message abandon (`server/Api/Endpoints/SessionEndpoints.cs:208-214` and `:221-227`). getting-started states the same gap (`:1671-1672`).

### 6. "Behind an authenticating proxy" docs — met

`docs/features/012-review-engine/getting-started.md:1637-1662`, from `2ade3b53cc63186cad78a4d904431c46e30c6f59`, with the fail-closed wording from `a95de848c072f0c7d5de468a01f469c210de178f`.

The section names the three header settings and `Review:Identity` (`:1639-1642`), `HeaderViewerRequiredRepoPermission` (`:1643-1659`), stripping a client-sent header at the edge, restricting ingress to the proxy, and sending API clients through the proxy with their bearer token (`:1660-1662`).

`3faed9143f2b144e9b871c492b019e826cb6e56e` (2026-12-09, GitHub #223, on master) added the expired-gateway reload text at `:1663-1669`. That is extra UX, not a stand-in for point 4.

## Remaining gap

Points 4 and 5. They are independent.

Recommended slices:

1. Point 5, small. Change the identity `CurrentUserMiddleware` stamps, and the tests that pin `admin`. The plan has to choose `UserName` (mapped login versus raw header) and `UserId` (there is no user row for a proxy identity). Operator audit strings in `SessionEndpoints` will start recording that name without those files being edited. Do not edit `SessionEndpoints`, phone-home, or CLI-profile sources for this slice.
2. Point 4, large, its own plan. A new `Review:Auth` mode with issuer, client, and the claim used as the login, then the existing `ReviewIdentityMapper`. Separate from slice 1.

Neither slice needs to edit `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `SessionReconciliation*`, `PhoneHome*`, `HostStats*`, `ReviewLayer*`, `CliProfile*`, `ReviewIdentity*`, or the team-resolution methods in `ReviewService.cs` (`:126-159`, queue `:2485-2551`). The landed permission check sits later in that same file (`:2593-2636`) and is already met. Slice 1 changes the `ICurrentUser` value session and CLI-profile code already read, so their recorded actor changes without a source edit in those files.

## Uncertainties

- Behavior was read from source at `ba90ad7de1faa7b6e40fec6928bef4841cd18fce`. The named tests were not run.
- If "per code host" is read as a distinct declarative rule per host, that rule is still one global transform. The alias table is per host. The #97 extras at getting-started `:1634-1635` were not treated as CARD-2188 acceptance.
- The public #96 page shows both `status:backlog` and `status:review` in its event list. The live card column is InProgress. Labels were not used as acceptance.

## Not done, noted

Point 5 can stamp `ICurrentUser.UserName` from the mapped review login; point 4 still needs a real OIDC mode next to GitHub.
