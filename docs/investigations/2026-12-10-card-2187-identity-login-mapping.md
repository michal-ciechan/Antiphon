# CARD-2187 identity-to-code-host login mapping against master

2026-12-10 UTC. Board `8988ca03-7414-47ad-b0b6-51556c701703`. Card `42346c89-af4d-4955-bed5-1436da32ddbc`, column InProgress (not Backlog), High/Normal, rank 7, external [GitHub #97](https://github.com/michal-ciechan/Antiphon/issues/97) (open, labels `enhancement`, `status:review`). Compared to `origin/master` `06d0378ad0e666143dc58b9ee6f07f88174c3f8b` after `git fetch origin master`. This checkout is that commit. No product build or test was run. `gh` is not installed here; the issue text is the card body, and the public issue page supplied the activity notes.

**Partial. Do not close Done.** Steps 2–5 of the chain are on master. User-set logins, profile display of the source, reverse mapping, the C# script rule, and the admin view are open. The 2026-12-01 note on #97 still matches this tree.

## Acceptance points

| Point | Verdict | Evidence |
| --- | --- | --- |
| 1. User-set login: `GET`/`PUT /api/me/identities`, optional verification | **Open** | No route, type, or store. `git grep` of `origin/master` for `me/identities` in `*.cs`, `*.ts`, `*.tsx`, `*.md` is empty. The existing per-viewer preference is deck generation only (`server/Application/Review/Deck/ReviewDeckService.cs:809–825`, `PUT /api/review-preferences` at `server/Api/Endpoints/ReviewRunEndpoints.cs:624–626`). |
| 2. Explicit overrides (`Review:Identity:Overrides`) | **Met** | Config dictionary, first step that can answer. `server/Application/Settings/ReviewIdentitySettings.cs:12–13`, `server/Application/Review/ReviewIdentityMapper.cs:110–113`. Bound at `server/Application/Settings/ReviewDecisionSettings.cs:581–582`. Witness: `tests/Antiphon.Tests/Review/ReviewIdentityMapperTests.cs:55–73` (`first.last` → `flast-gh`, source `override`, no resolver call). Landed in `8b90f53b9656d0b17438e875bf8ea52da6a71188` (2026-11-30). A database alias table is the alternative the card allowed; config satisfies the step. Adding an override in the UI is point 8. |
| 3. External resolver URL | **Met** | `ReviewIdentitySettings.ResolverUrl` / `ResolverToken` / `ResolverTimeoutSeconds` (`ReviewIdentitySettings.cs:15–25`). `GET {url}?identity=&host=` with a bearer, 404 and a 200 without `login` fall through, other failures are logged without the URL or token and are not cached (`ReviewIdentityMapper.cs:116–151`). Timeout is capped at 5s (`:38–42`, `:125–126`). Cache is per identity and host, `CacheMinutes` default 10, at most 4096 entries, cleared on settings change (`:30`, `:68–94`, `:97–108`). HttpClient `review-identity-resolver` is registered and the mapper is the viewer resolver (`server/Composition/AntiphonComposition.cs:1503`, `:1525`, `:1586–1591`). Witnesses: `ReviewIdentityMapperTests.cs:80–115` (failure, 30s backoff, then a cached answer), `:118–138` (5xx keeps the last good resolver answer), `:142–157`, `:160–176`, `:180–194`, `:197–211`. Hardening commit `f4b97101e84f5e630ae1a3e4adc6542ee5a22d45` (2026-12-01, CARD-2195, ancestor of this master). Residual, not a missing step: the body fields `displayName`, `email`, and `teams` are never read (only `login`, `:138–142`); there is no retry setting. A dead resolver waits `ResolverFailureBackoff` (30s, `:36`) instead. |
| 4a. Declarative default rule | **Met** | `ReviewIdentityRule`: lowercase, literal replace, regex, prefix, suffix (`ReviewIdentitySettings.cs:33–50`, `ReviewIdentityMapper.cs:154–166`). Witness: `ReviewIdentityMapperTests.cs:71` (`Ann.Lee` → `ann-lee` after a resolver 404). |
| 4b. Optional C# script hook `string Map(string identity, string host)` | **Open** | No script type on `ReviewIdentityRule`. `git grep` of `origin/master` for `CSharpScript` in `*.cs` is empty. `Review:ScriptExtensionsEnabled` (`AntiphonComposition.cs:1511–1515`) is the review-check script backend, not this hook. Docs still say the script is not built (`docs/features/012-review-engine/getting-started.md:1634–1635`). |
| 5. Fallback: identity unchanged | **Met** | Empty settings return the trimmed identity with source `identity` (`ReviewIdentityMapper.cs:65–66`, `:89`, `:92`). Witness: `ReviewIdentityMapperTests.cs:75–76`. |
| 6a. `GET /api/review-me` shows identity, login, and source | **Met** | Flat fields, not the card's nested `logins.{host}`. `ReviewViewerDto.Identity` and `LoginSource` (`server/Application/Review/ReviewDtos.cs:586–591`). `ReviewViewer.ToDto` (`ReviewViewer.cs:106`). `GetViewer` (`ReviewService.cs:95–99`). Route `ReviewRunEndpoints.cs:615`. Header and default viewers are mapped (`ReviewViewer.cs:60–76`). GitHub sign-in skips the mapper and reports `code-host sign-in` (`:56–58`). Client type: `client/src/api/reviewEngine.ts:975–983`. Witnesses: `ReviewIdentityMapperTests.cs:249–262`; `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.HeaderPermission.cs:151`. `docs/antiphon-api.md:1575` still omits `identity` and `loginSource`. |
| 6b. Same facts on the user's profile | **Open** | Nothing in `client/` reads `loginSource`. `client/src/shared/UserMenu.tsx:37–75` shows GitHub auth-status login and display name only. No profile page sets a code-host login. |
| 7. Reverse map (code-host login → identity) for owners, assignment, notifications | **Open** | `ReviewIdentityMapper.Map` is identity → login only (`ReviewIdentityMapper.cs:60`). Author refusal and the Mine queue compare `viewer.Login` after that forward map (`ReviewService.cs:2849`, `:2489`). Owners stay code-host logins and teams (`server/Application/Settings/ReviewOwnerSettings.cs:3–35`). No login-to-identity lookup. |
| 8. Admin view of identities seen, resolved logins, source, and a way to add an override | **Open** | No admin route or page. Overrides are configuration only (point 2). |
| 9. Tests: precedence, caching, resolver failure, script sandbox | **Met** for the landed chain. **Open** for the script sandbox | Precedence, cache, failure, timeout, and the viewer DTO are the tests cited above. There is no sandbox to test. |

Forward use of the mapped login is in place for the author check and the Mine queue, so a deployment can stop rewriting `X-Review-Viewer` when `Review:Identity` is set (`getting-started.md:1614–1635` and `:1642`). That does not close the card: the chain's first step and the four items the issue comment left open are still absent.

Trusted-proxy permission checks use the mapped login (`2ade3b53cc63186cad78a4d904431c46e30c6f59`, getting-started `:1643–1645`). That is GitHub #96 behavior sitting on this mapper, not a new #97 step.

## Remaining gap

Files for the open points: `server/Application/Review/ReviewIdentityMapper.cs`, `server/Application/Settings/ReviewIdentitySettings.cs`, `server/Application/Review/ReviewViewer.cs`, `server/Application/Review/ReviewDtos.cs`, `server/Api/Endpoints/ReviewRunEndpoints.cs`, a new per-viewer identity store (the deck preference store is the neighbor, not the store), `client/src/shared/UserMenu.tsx`, `client/src/api/reviewEngine.ts`, `tests/Antiphon.Tests/Review/ReviewIdentityMapperTests.cs`, and `docs/features/012-review-engine/getting-started.md` plus `docs/antiphon-api.md`.

No overlap with the named in-flight families. The open edits do not belong in `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, or `HostStats*`. `ReviewLayer*` is bundle merge and drift. `ReviewCliProfiles.cs` / `CliProfile*` is one-shot reviewer launch, not a person's code-host login.

## Not done, noted

Plan, then code user-set `GET`/`PUT /api/me/identities` ahead of overrides and show `identity` plus `loginSource` in the user menu; leave reverse lookup, the admin view, and the off-by-default script sandbox as later slices of that plan.

## Uncertainties

- Tests were not executed; the witnesses are the committed assertions.
- Live agent-task ownership of `ReviewIdentityMapper.cs` was not enumerated. The gap's files are disjoint from the named in-flight families.
- The public issue page did not render the original markdown body; the card body is that text, and the activity note of 2026-12-01 was readable.
