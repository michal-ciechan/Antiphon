# CARD-2188 point 4: generic OIDC sign-in (S3 activation)

## Outcome

S1 (core) and S2 (boundaries) are on `origin/master`. S2 landed as `74ad19e13b01da6080730d816246cae5713b90ea` plus the index commit `61d8759577e960cb9caccf8a5216b791e9f9393a`. `Mode=Oidc` still fails startup, `IsKnown` accepts only blank, `None` and `GitHub`, and nothing OIDC is registered in DI. This plan is S3, the activation slice. It is the one slice that may make `Mode=Oidc` boot, and the gate, the endpoints, composition, the viewer, the status DTO value, the user menu and the docs all land in the same commit as the `IsKnown` change.

The default stays off. `Mode` defaults to `None`. Nothing here turns OIDC on unless an operator sets `Review:Auth:Mode=Oidc` and the startup checks pass.

Complexity is **large**. One slice, two commits (`S3-red`, `S3`). No migration. No new route. No edit to `ReviewIdentityMapper`. TestDesign is folded into this plan. Code executes the closed `### Checkpoints` table.

Master read for this plan: `a01cb5ae71ed150f3af5396f9d3b6d1e9c87ce6b` (`origin/master`, 2026-12-13). The assigned base is `63a383cebb41e3ec7b8d856159012c00d86e0e1d`. The 7 commits between them are CARD-2338 S3 (review-layer drift) and the CARD-2154 plan. Neither touches the auth, OIDC, gate, viewer, BYOA, realtime, composition-auth or client auth paths. The `getting-started.md` hunks they add are at lines 3118–3208 (layer docs), not section 7.1.

In flight: I found no other branch touching these files. The runner mirror's remote-tracking refs are partial (`missing object` on `for-each-ref`), so this is from `origin/master` history and the board card only. CARD-2188 is in the Review column, revision 20. CARD-2225 (trusted-proxy resolver extension, landed `fd63f2c178`) and team-home `PersonMiddleware` (landed) are the nearest neighbours. Both are already on master. S3 must keep `PersonMiddleware.cs:54–56`.

Platform: `GET /api/runner-defaults` answers `globalRunnerId: server2` (operator 2026-09-26: default all work to server2). `GET /api/session-runners` lists `desktop` (windows) and server2. Every checkpoint row runs on the default lane (server2, Linux). No row needs Windows. Checkpoints omit `--runner` and `--platform`.

## Ground truth

| Card or parent plan assumes | What the code does at `a01cb5ae71` | Verdict |
|---|---|---|
| S3 adds `Oidc` to `IsKnown` and `Problem()`. | [ReviewAuthSettings.cs](../../../server/Application/Settings/ReviewAuthSettings.cs) `IsKnown` 16–17 is blank, `None` or `GitHub`. `Problem()` 122–137 returns `Review:Auth:Mode '{Mode}' is not None or GitHub.` at 125. `IsOidc` 88–89 exists and nothing in startup reads it. | S3 changes these, in the `S3` commit only. |
| Gate treats `IsOidc` like `IsGitHub`. | [ReviewSignInGateMiddleware.cs](../../../server/Api/Middleware/ReviewSignInGateMiddleware.cs) 31 is `IsGitHub` only. A session must also carry `AllReposClaim` at 37–39, or a route without `RepositoryReviewEndpoint` metadata is a masked 404. | Switch to `SignInRequired`. Every OIDC session carries `AllReposClaim` (D-6). |
| Viewer ignores the header in OIDC mode. | [ReviewViewer.cs](../../../server/Application/Review/ReviewViewer.cs) `HeaderViewerLogin` 48, `MapHeaderAsync` 63, `Resolve` 86 and 93 test `IsGitHub`. `CurrentUserMiddleware.cs:60` reaches the header only through `MapHeaderAsync`. | Switch all four to `SignInRequired`. The session arm reports `LoginSource` `OIDC sign-in`. |
| Composition resolves the OIDC secret key. | [AntiphonComposition.cs](../../../server/Composition/AntiphonComposition.cs) 155–156 copies `Configuration[ClientSecretConfigKey]` (default `Review:Secrets:GitHubOAuthClientSecret`) into `ClientSecret` whatever the mode. | Hazard: in OIDC mode that would send the GitHub secret to the OIDC token endpoint. D-4 picks the key by mode. |
| `OnValidatePrincipal` rejects a foreign-issuer session. | 208–213 rejects only while `IsGitHub` and only on GitHub's API issuer. In any other mode it accepts every ticket the key ring opens. | D-7 adds an OIDC arm and rejects a GitHub ticket in OIDC mode. |
| Status DTO and BYOA drawer learn OIDC. | [ReviewAuthEndpoints.cs](../../../server/Api/Endpoints/ReviewAuthEndpoints.cs) 44–52 and [ByoaEndpoints.cs](../../../server/Api/Endpoints/ByoaEndpoints.cs) 151 pass `IsGitHub` as "sign-in on" to `ByoaAuth.ResolveMode`. The DTO's `Mode` is a string, so `Oidc` is a value change, not a shape change. | Switch to `SignInRequired`. Status mode becomes `Oidc`. |
| BYOA keys stay issuer-bound. | [ByoaKeyAuthenticationHandler.cs](../../../server/Api/Byoa/ByoaKeyAuthenticationHandler.cs) 37 and `ByoaEndpoints.cs:92` pass an issuer only while `IsGitHub`. `ByoaKeyService.AuthenticateAsync` 205 refuses a mismatch only when the current issuer is non-null. | Hazard: in OIDC mode a key made in None mode (no issuer) would authenticate with no repo limit. D-8 sets the OIDC issuer. |
| Repo grants use `GetLoginPermissionAsync`. | [ReviewSignIn.cs](../../../server/Application/Review/ReviewSignIn.cs) 39–42 returns a permission string, not a `CodeHostRepositoryIdentity`. The gate's repo claims are identity keys (`{issuer}|{id}`, `ICodeHost.cs:267–270`). | No per-repo session grant in S3. D-6. |
| The gate's task-token routes are safe in OIDC mode. | The gate admits any 64-hex `X-Antiphon-Task-Token` on the pack route (`ReviewSignInGateMiddleware.cs:57–64`). [ReviewReadScope.cs](../../../server/Application/Review/ReviewReadScope.cs) 66 checks the token only while `IsGitHub`. Otherwise it reads the pack at instance scope for the default viewer. | Hazard: a forged token would read any context pack once OIDC boots. Switch 15, 66 and 77 to `SignInRequired`. |
| The realtime hub and event bus need an OIDC arm. | `EventBus.cs:33,40` and `AntiphonHub.cs:90,99` mask groups for restricted principals while `IsGitHub`. | Leave them alone (D-9). In OIDC mode no restricted principal can exist. |
| Header permission checks are GitHub-only. | `ReviewService.cs:3021`, `ReviewPromptChangeService.cs:397` and `ReviewTriggerEndpoints.cs:378` skip their login-permission checks only while `IsGitHub`. | Leave them alone. In OIDC mode they check the linked login with the instance token, so they are the per-repo check for OIDC (D-6). |
| The S2 types are composed in a fixed order. | [OidcActivation.cs](../../../server/Application/Review/OidcActivation.cs) 31–36: `ClaimAttempt` (unprotect, then consume), `CompleteAsync`, `LoginFor`, `TryCreate`. [OidcActivationStore.cs](../../../server/Infrastructure/Review/OidcActivationStore.cs) has the protector and the file store. Neither is registered. | S3 composes them in that order (D-3) and registers them (D-10). |
| The public client constructor dials only allowed answers. | [OidcSignInClient.cs](../../../server/Infrastructure/Review/OidcSignInClient.cs) 41–48: `SocketsHttpHandler` with `ConnectCallback = OidcEgressHandler.ConnectAllowedAsync`, `UseProxy = false`, redirects off, and `DnsOidcAddressResolver`. | Register the public constructor. Tests swap in the internal 6-argument constructor with a fake handler. |
| The S2 store wants a directory beside the key ring. | `OidcConsumedAttemptStore(string directory)` 71. S2 D-12 says `Mode=Oidc` without `KeyRingPath` is an S3 startup refusal. | D-5 requires `KeyRingPath`. The store directory is `<KeyRingPath>/oidc-attempts`. |
| The OIDC viewer cannot save a login. | [ReviewViewerIdentityService.cs](../../../server/Application/Review/ReviewViewerIdentityService.cs) 74–75 allows edits only for `user`, `override`, `resolver`, `extension`, `rule` and `identity`. | `OIDC sign-in` is not in the list, so a save is refused. No edit. The host test checks it. |
| The client treats any non-GitHub mode as signed out. | [UserMenu.tsx](../../../client/src/shared/UserMenu.tsx) 103 `data.mode !== 'GitHub'`, label 132 `Signed in with GitHub`. [reviewAuth.ts](../../../client/src/api/reviewAuth.ts) 5 `'None' \| 'GitHub'`. The 401 redirect in `client.ts:105–128` does not depend on the mode. | Menu and type learn `Oidc`. |
| Docs say OIDC is not built. | [getting-started.md](../../features/012-review-engine/getting-started.md) 1689–1691. `api.md` 531, 534. `antiphon-api.md` 1656. `ops-http.md` 488. `014-byoa/reference.md` 158. | Update in the `S3` commit (Docs). |
| Two landed tests assert the mode cannot boot. | `OidcSignInCoreTests.Mode_oidc_is_still_an_unknown_mode` (416–421) and `OidcActivationBoundaryTests.Oidc_mode_still_fails_startup` (369–375) both assert `is not None or GitHub`. | Both go red when `IsKnown` changes. The `S3` commit rewrites and renames them (see Existing tests affected). |

## Decisions

- **D-1. Activation lands in one commit and stays off by default.** The `S3` commit adds `Oidc` to `IsKnown` together with the gate, viewer, composition, endpoints, read scope, BYOA issuer, menu and docs. `Mode` keeps its default `None`. The `S3-red` commit does not change `IsKnown`, `Problem()`, the gate, or any registration.
  Rejected: flipping `IsKnown` in the red commit so the host tests can boot. Landing replays the series onto master, so master history would contain a commit where OIDC boots with an open `/api`.
  Rejected: a feature flag beside `Mode`. `Mode` already is the switch, and a second switch is a second way to be half on.
- **D-2. One predicate for "sign-in is on".** Add `ReviewAuthSettings.SignInRequired => IsGitHub || IsOidc` (`[JsonIgnore]`). The call sites that mean "a session is required, the header is not an authenticator" switch to it: the gate (31), `ReviewViewer` (48, 63, 86, 93), `ReviewReadScope` (15, 66, 77), status (44–52), `ByoaEndpoints.cs:151`, `DataProtectionKeyRing.cs:129` and the `Program.cs:516` startup log line.
  Rejected: calling `OidcSignInPrecedence.Decide` inside `ReviewViewer.Resolve`, as the S1 plan suggested. `Resolve` builds a whole viewer (BYOA key id, repos, display name) and the precedence function returns only a source and a login. Copying one Boolean through one named property is easier to review than two functions that have to agree. `OidcSignInPrecedence` stays as the S1 tested rule. U-19 and U-20 pin the same order on `Resolve`.
- **D-3. The callback order is the S2 order, in one Application function.** `OidcCallbackFlow.CompleteAsync` (new, `server/Application/Review/OidcCallbackFlow.cs`) runs these steps, and the endpoint only handles cookies and HTML:
  1. `OidcActivation.ClaimAttempt`. Null gives reason `state-expired`. No `CompleteAsync`, so no token POST.
  2. `IOidcSignIn.CompleteAsync`. A failed result passes its S1 reason through.
  3. `OidcAccountLink.LoginFor`. Null gives `no-login`.
  4. `OidcSignInGrant.Decide` (D-6). Refused gives `no-access`.
  5. `OidcSessionAdmission.TryCreate`, then add `AllReposClaim` `true`. Null gives `admission-refused`.
  Success is reason `signed-in` with the principal and the attempt's return path. A consumed attempt stays consumed whatever happens after step 1.
  Rejected: putting this in the endpoint. Api would then own the order, and a Unit test could not prove "no token POST before consumption" without a web host.
- **D-4. The secret is read by mode.** Add `ReviewAuthSettings.ResolveClientSecret(Func<string, string?> read)`. When `ClientSecret` is empty it reads `OidcClientSecretConfigKey` in OIDC mode and `ClientSecretConfigKey` otherwise. It never falls back from one key to the other. Composition 154–156 calls it. The value stays `[JsonIgnore]` and is never logged.
  Rejected: leaving 155–156 and adding a second line for OIDC. The GitHub line would run first and fill `ClientSecret` with the GitHub secret.
- **D-5. Startup refuses an OIDC configuration that cannot fail closed.** `Problem()` for OIDC returns, in this order, the first of these exact sentences:
  - `Review:Auth:Mode is Oidc but Review:Auth:Authority is not set.`
  - `Review:Auth:Mode is Oidc but Review:Auth:ClientId is not set.`
  - `Review:Auth:Mode is Oidc but the client secret ({OidcClientSecretConfigKey}) is not set.`
  - `Review:Auth:Mode is Oidc but Review:Auth:KeyRingPath is not set; consumed sign-in attempts must survive a restart.`
  - `Review:Auth:OidcBindings[{i}] needs an Issuer, a Subject and a Login.`
  - The existing RequiredRepoPermission rank sentence.
  - `Review:Auth:Mode is Oidc and RequiredRepoPermission is '{value}', but OIDC sign-in does not read repo access: list Review:Auth:AllowedLogins or set RequiredRepoPermission to none.` This applies when `ChecksRepoAccess` is true and `AllowedLogins` is empty.
  - The existing SessionHours sentence.

  The unknown-mode sentence becomes `Review:Auth:Mode '{Mode}' is not None, GitHub or Oidc.` The provider URI, scope and login-claim rules live in Application, because `Settings` is in the Core layer and cannot reference `Application/Review`. `OidcConfigurationProblem.CheckStartup(auth, secret)` is the S1 `Check` minus the callback comparison, and `Check` calls it first. The new `ReviewAuthStartup.Problem(ReviewAuthSettings)` is `auth.Problem() ?? (auth.IsOidc && CheckStartup(...) is { } code ? $"Review:Auth is Oidc but its provider settings are refused ({code}): Authority must be https (http only on localhost or 127.0.0.1), Scopes must not include offline_access, and LoginClaim must not be the e-mail claim." : null)`. Composition validates with `ReviewAuthStartup.Problem(s.Auth) is null` and updates the static failure message to name Oidc.
  Rejected: copying the provider URI rule into Core. Two copies of the same rule drift apart.
  Rejected: refusing `RequiredRepoPermission` only at sign-in time. Every sign-in would get "No access" with no hint at startup.
- **D-6. OIDC sessions are all-repos, and only for an allowed or explicitly unchecked login.** `OidcSignInGrant.Decide(auth, linkedLogin)` (new, Application) allows the sign-in when the login is non-null and either `auth.IsAllowedLogin(login)` or `!auth.ChecksRepoAccess`. It then returns `AllRepos = true`. Otherwise it refuses. `HeaderViewerRequiredRepoPermission` stays the per-decision check: `ReviewService.cs:3021` tests `IsGitHub`, so in OIDC mode it checks the linked login with the instance token, the same as for a header viewer.
  Rejected: per-repo session grants through `GetLoginPermissionAsync`. It returns no repository identity, the gate's repo claims are identity keys, and adding one means changing the `IReviewRepoAccess` port. That is a separate slice if it is ever wanted.
  Rejected: admitting every linked login. `RequiredRepoPermission` defaults to `write`, and silently ignoring it would be a grant the operator did not choose. The D-5 startup sentence makes them choose.
- **D-7. A session ticket must match the mode.** `ReviewSessionValidation.Accepts(ReviewAuthSettings auth, ClaimsPrincipal? principal)` (new, Application) is the body of `OnValidatePrincipal`:
  - GitHub mode: the issuer claim equals `Issuer().AbsoluteUri`. This is today's rule.
  - OIDC mode: the issuer claim passes `OidcAccountLink.SameIssuer(auth.Authority, …)` and `NameIdentifier` is non-empty.
  - None mode: true, which is today's behaviour. No viewer reads the session in None mode.

  A GitHub ticket is refused in OIDC mode, an OIDC ticket is refused in GitHub mode, and an OIDC ticket from a previous authority is refused.
- **D-8. BYOA keys are bound to the OIDC authority.** Add `ReviewAuthSettings.SessionIssuer()`. It returns `Issuer().AbsoluteUri` in GitHub mode, the authority without one trailing slash in OIDC mode, and null otherwise. `ByoaKeyAuthenticationHandler.cs:37` and `ByoaEndpoints.cs:92` call it. A key made in None mode (null issuer) or in GitHub mode is refused in OIDC mode with `byoa_key_issuer_mismatch`. That is the same rule GitHub mode already applies. An authority longer than `ByoaKey.IssuerMaxLength` is truncated when the key is made and then never matches, so the key fails closed.
- **D-9. The realtime hub and event bus keep `IsGitHub`.** Their masking exists for principals limited to some repos. In OIDC mode every session is all-repos (D-6). A key from another issuer is refused (D-8). A key made in OIDC mode copies the viewer's null repo set. So no restricted principal reaches the hub, and `/hubs` is behind the gate. Changing the group routing without such a principal would be an untested edit.
  Rejected: switching them for symmetry. If per-repo OIDC grants ever land, that slice switches them and brings its witness.
- **D-10. DI registrations.** All singletons, all lazy, and resolved only on an OIDC branch:
  - `IOidcAddressResolver` → `DnsOidcAddressResolver`.
  - `IOidcSignIn` → `new OidcSignInClient(review.Auth, review.Auth.ClientSecret, review.PublicBaseUrl, mapper)`, the public constructor with the egress handler.
  - `IOidcAttemptProtector` → `new OidcAttemptProtector(ReviewSignInProtection.Provider, TimeProvider)`.
  - `IOidcAttemptConsumption` → `new OidcConsumedAttemptStore(Path.Combine(KeyRingPath.Trim(), "oidc-attempts"))`. The factory throws `InvalidOperationException("Review:Auth:KeyRingPath is required for OIDC sign-in.")` when the path is blank, which startup already refuses.

  None and GitHub modes never resolve them. Nothing is registered conditionally, so tests can replace each with `RemoveAll` + `AddSingleton`.
  The consumed-attempt file grows by one 65-byte line per sign-in and is read whole on each callback. At 10 000 sign-ins that is 650 KB. Pruning (states older than the 10-minute envelope) is a follow-up, named under Out of scope, and does not block S3.
- **D-11. Routes and HTML.** The same four routes branch on mode. GitHub branches are unchanged byte for byte. None still answers the 404 "Sign-in is off" page.
  - `login`: checks the return path with `LocalReturnUrl`, then calls `OidcActivation.BeginAsync` with the request origin `{scheme}://{host}`. A null location gives a 502 page `Sign-in unavailable` that names the reason code only. Otherwise it protects the attempt, appends cookie `antiphon.review.oidc-state` with the attributes from `OidcStateCookie.Describe(request.IsHttps, PublicBaseUrl)`, and redirects.
  - `callback`: reads and deletes that cookie, runs `OidcCallbackFlow`, and on success calls `SignInAsync(ReviewViewer.AuthScheme, principal, IsPersistent)` and redirects to `LocalReturnUrl(returnPath)`. Status by reason: `state-expired` 400 `Sign-in expired`; `cancelled` 400 `Sign-in cancelled`; `no-login`, `no-access`, `admission-refused` 403 `No access` with `Cache-Control: no-store`; every other reason 502 `Sign-in failed`.
  - The page message is a fixed sentence plus the reason code. A code outside the closed S1/S3 set renders as `failed`. The provider's `error` text, a claim value and any token never reach the page or the log. The log line is `OIDC sign-in refused: {Reason}`, and on success `Signed in {Login} with OIDC`.
  - `logout`: `SignOutAsync` and the page `You are signed out of Antiphon. Your identity provider session is unchanged.` No `Location`. No end-session redirect.
  - `status`: mode `Oidc`.

  The callback issues a fresh ticket with one `SignInAsync`. There is no server-side session store, so nothing else needs revoking, and the new cookie value replaces the old one.
  Rejected: `SignOutAsync` then `SignInAsync`, as the S1 plan said. That writes two `Set-Cookie` headers for the same name in one response and relies on their order.
  An OIDC deployment under a non-empty `PathBase` is unsupported. The callback is the origin plus `/api/review-auth/callback`, the S1 `CallbackUri` rule.
- **D-12. The host tests are added in the fix commit.** `ReviewOidcSignInApiTests` cannot boot on `S3-red`, because `ValidateOnStart` refuses `Mode=Oidc` there (D-1). A fixture failure is not a red witness. Its red evidence comes from the method-scoped Mutation controls PC-1, PC-5, PC-21–PC-24, PC-26–PC-28. Every pure rule those host tests rely on has a Unit witness that is red on `S3-red`.
  Rejected: adding the class to `S3-red` with `[Skip]`. A skipped result is `row_failed`, and a skipped test proves nothing.
- **D-13. No migration, no restart for S3 to land.** No session waits for input, so no park deadline (CARD-1083). A running server does not change until an operator sets `Mode=Oidc` and restarts. Turning OIDC on is configuration plus a restart, so the mode, the secret, the gate and the consumption directory are what startup checked.
- **D-14. Branch.** This plan branch is fast-forward-only from `63a383cebb41e3ec7b8d856159012c00d86e0e1d`. Code works on its assigned branch under its own contract. Landing rebases.

### Operator defaults

No operator choice is needed to dispatch Code. D-1 to D-14 are the defaults. Each one below fails closed and can be loosened later:

- D-6: all-repos sessions only for `AllowedLogins` or `RequiredRepoPermission=none`. No per-repo session grants.
- D-9: hub and event bus unchanged.
- D-11: no provider logout redirect.
- `TrustLoginClaim`: false, from S2. Unbound subjects get no login.

### Architecture

Three new Application types, each because the endpoint must not own the rule:

- `OidcCallbackFlow`. If it were deleted, the endpoint would hold the claim, exchange, link, grant and admit order. A Unit test could not then show that nothing is exchanged before consumption. The production caller is the callback endpoint.
- `OidcSignInGrant`. If it were deleted, the flow would inline a permission rule that differs from GitHub's `ReviewSignInService.DecideAsync`, and the startup check would have nothing to agree with. The production caller is the flow.
- `ReviewSessionValidation`. If it were deleted, the cookie validator in composition would keep a mode switch nobody can unit test. The production caller is `OnValidatePrincipal`.
- `ReviewAuthStartup`. A thin join of Core `Problem()` and Application `CheckStartup`. The production caller is the composition validator.

All four live in `server/Application/Review` and reference only Application and Core types. That is allowed by [layers.txt](../../../tests/Antiphon.Tests/Layering/layers.txt) (`Application -> Core, Persistence, Herdr`). Endpoints and composition are Host and may name Infrastructure. No Infrastructure file gains a reference to a new Application type, so [allowlist.txt](../../../tests/Antiphon.Tests/Layering/allowlist.txt) does not change. If Code finds one is needed, add it under `# slice CARD-2188` with a one-line reason.

## Exact behaviour (S3)

`ReviewAuthModes.IsKnown` accepts blank, `None`, `GitHub` and `Oidc`, case-insensitive, trimmed. `SignInRequired`, `SessionIssuer()`, `ResolveClientSecret` and `Problem()` behave as D-2, D-8, D-4 and D-5 describe.

`OidcCallbackFlow.CompleteAsync(ReviewAuthSettings auth, IOidcSignIn client, IOidcAttemptProtector protector, IOidcAttemptConsumption consumption, string? statePayload, string requestOrigin, string? code, string? state, string? error, CancellationToken ct)` returns `OidcCallbackOutcome(ClaimsPrincipal? Principal, string? ReturnPath, string Reason)`:

- `Principal` is non-null only when `Reason` is `signed-in`.
- `ReturnPath` is the attempt's path, or null when step 1 failed. The endpoint re-checks it with `LocalReturnUrl`.
- `ToString()` returns the type name only.

The principal comes from `OidcSessionAdmission.TryCreate` plus `AllReposClaim` `true`. It has authentication type `ReviewSignIn`, name = linked login, `NameIdentifier` = subject, the issuer claim and an optional display name. No claim value contains an access token, a refresh token, the raw id_token, the code, the verifier or the client secret.

`OidcSignInGrant.Decide(ReviewAuthSettings auth, string? login)` returns a `ReviewSignInDecision`: `(true, true, [])` when allowed, `(false, false, [])` when refused.

`ReviewSessionValidation.Accepts` is D-7. `ReviewViewer.Resolve` in OIDC mode, with a `ReviewSignIn` principal, returns `LoginSource` `OIDC sign-in`. The BYOA arm still wins first. Without a session the header is not read, and the default viewer is returned.

`ReviewReadScope.GetContextPackAsync` in OIDC mode takes the task-token path (`TaskContextPackAsync`) whenever a token is given, as GitHub mode does.

The client's `ReviewAuthMode` is `'None' | 'GitHub' | 'Oidc'`. `UserMenu` shows the signed-in branch for `GitHub` and `Oidc`. The label is `Signed in with GitHub` or `Signed in with OIDC`, and `TbBrandGithub` appears only for GitHub. The `aria-label` stays `Signed in as {login}`.

## Fail-closed rules

| Rule | Where | Witness |
|---|---|---|
| Default mode is None; nothing OIDC runs | `ReviewAuthSettings.Mode`, lazy DI | U-1 |
| No principal on a missing issuer | `LoginFor` and `TryCreate` refuse a blank issuer; flow gives `no-login` | U-14 |
| No principal on a foreign issuer, from a result or a cookie | `TryCreate` issuer compare; `ReviewSessionValidation` | U-14, U-11, H-8 |
| No principal on an audience failure | S1 result fails; the flow passes `audience-mismatch` through | U-13, H-11 |
| No principal for a non-Replace action | `TryCreate`; flow gives `admission-refused` | U-13 |
| No principal for an unlinked login, even with `RequiredRepoPermission=none` | `LoginFor`; flow gives `no-login` | U-15, H-7 |
| Never read e-mail | `LoginFor` takes no e-mail; `CheckStartup` refuses an e-mail login claim | U-16, U-4 |
| No token exchange before single-use consumption | flow step 1 | U-12, H-4, H-5, H-6 |
| Header is not an authenticator in OIDC mode | `ReviewViewer` 48, 63, 93 | U-18, H-3 |
| `/api` and `/hubs` closed without a session | gate 31 | H-2 |
| Forged task token reads nothing | `ReviewReadScope` 66 | U-21 |
| GitHub secret never sent to the OIDC provider | `ResolveClientSecret` | U-7 |
| A key from another sign-in is refused | `SessionIssuer()` | U-9, H-12 |
| Repo permission the mode cannot check refuses startup | `Problem()` | U-6 |
| Restart keeps consumption | `KeyRingPath` required; store under it | U-3, H-4 (file location) |
| Provider text, tokens and secret never rendered | endpoint page map | H-11 |
| Logout has no provider redirect | endpoint | H-9 |

## Slice S3

### Commits

- `S3-red`:
  - the Unit class `OidcActivationModeTests`;
  - the client test added to `UserMenu.test.tsx`;
  - compiling stubs (below);
  - the client type widened to `'None' | 'GitHub' | 'Oidc'` so the client test type-checks;
  - the retired-selection ledger edit that deletes the CP-1 and CP-3 `OidcActivationModeTests` entries.

  No change to `IsKnown`, `Problem()`, the gate, the viewer, composition, endpoints, read scope, BYOA, the menu logic or docs.
- `S3`: the behaviour above, plus:
  - the new `ReviewOidcSignInApiTests` class and the `OidcTestProvider` fixture helper;
  - the two rewritten S1/S2 methods;
  - the docs;
  - the ledger edit that deletes the CP-4 `ReviewOidcSignInApiTests` entry.

Red-commit stubs, so every Unit method compiles and fails at an assertion, not by throwing:

- `ReviewAuthSettings.SignInRequired` returns `IsGitHub`.
- `ReviewAuthSettings.SessionIssuer()` returns `IsGitHub ? Issuer().AbsoluteUri : null`.
- `ReviewAuthSettings.ResolveClientSecret(read)` keeps today's behaviour: when `ClientSecret` is empty it reads `ClientSecretConfigKey`, whatever the mode.
- `OidcConfigurationProblem.CheckStartup` returns null. `Check` is unchanged in the red commit.
- `ReviewAuthStartup.Problem(auth)` returns `auth.Problem()`.
- `OidcSignInGrant.Decide` returns `(true, true, [])` for every input.
- `ReviewSessionValidation.Accepts` is today's rule: in GitHub mode compare the GitHub issuer, otherwise true.
- `OidcCallbackFlow.CompleteAsync` returns `(null, null, "not-implemented")`, and calls no protector, consumption or client method.
- `OidcCallbackOutcome` is the final record.

### Files (fix commit)

| File | Change |
|---|---|
| [ReviewAuthSettings.cs](../../../server/Application/Settings/ReviewAuthSettings.cs) | `IsKnown` adds `Oidc`; `SignInRequired`; `SessionIssuer()`; `ResolveClientSecret`; `Problem()` per D-5; `Mode` doc comment names Oidc. Default `Mode` stays `None`. |
| [OidcSignIn.cs](../../../server/Application/Review/OidcSignIn.cs) | `OidcConfigurationProblem.CheckStartup`; `Check` calls it first. No other change. |
| `server/Application/Review/OidcCallbackFlow.cs` (new) | `OidcCallbackFlow`, `OidcCallbackOutcome`, `OidcSignInGrant`, `ReviewSessionValidation`, `ReviewAuthStartup`. |
| [ReviewViewer.cs](../../../server/Application/Review/ReviewViewer.cs) | 48, 63, 86, 93 use `SignInRequired`; session arm `LoginSource` is `OIDC sign-in` in OIDC mode, `code-host sign-in` in GitHub mode. |
| [ReviewReadScope.cs](../../../server/Application/Review/ReviewReadScope.cs) | 15, 66, 77 use `SignInRequired`. |
| [ReviewSignInGateMiddleware.cs](../../../server/Api/Middleware/ReviewSignInGateMiddleware.cs) | 31 uses `SignInRequired`; summary names OIDC. Open paths unchanged. |
| [ReviewAuthEndpoints.cs](../../../server/Api/Endpoints/ReviewAuthEndpoints.cs) | OIDC branches per D-11; GitHub branches unchanged; status uses `SignInRequired` and reports `Oidc`. |
| [ByoaEndpoints.cs](../../../server/Api/Endpoints/ByoaEndpoints.cs) | 92 `auth.SessionIssuer()`; 151 `SignInRequired`. |
| [ByoaKeyAuthenticationHandler.cs](../../../server/Api/Byoa/ByoaKeyAuthenticationHandler.cs) | 37 `settings.Auth.SessionIssuer()`. |
| [AntiphonComposition.cs](../../../server/Composition/AntiphonComposition.cs) | 154–157 `ResolveClientSecret` + `ReviewAuthStartup.Problem` + message; 208–213 `ReviewSessionValidation.Accepts`; D-10 registrations beside 1676–1680. |
| [DataProtectionKeyRing.cs](../../../server/Infrastructure/Security/DataProtectionKeyRing.cs) | 129 `auth.SignInRequired`. |
| [Program.cs](../../../server/Program.cs) | 516 adds an OIDC line: `Review sign-in: OIDC (issuer {Authority}, client {ClientId}); {Bindings} binding(s), trust login claim {Trust}, {Permission} or {AllowedCount} allowed login(s)`. No secret. |
| [reviewAuth.ts](../../../client/src/api/reviewAuth.ts) | type (red commit), doc comment (fix commit). |
| [UserMenu.tsx](../../../client/src/shared/UserMenu.tsx) | signed-in branch for `Oidc`, label, icon. |
| `tests/Antiphon.Tests/Review/OidcActivationModeTests.cs` (red commit) | Unit class. |
| `tests/Antiphon.Tests/Review/ReviewOidcSignInApiTests.cs` (new) | Integration host class. |
| `tests/Antiphon.Tests/Review/OidcTestProvider.cs` (new) | In-process fake IdP for the host class: discovery, JWKS, token endpoint, RS256 signing with one lazily created key, request recorder, token POST counter. Not a test class. |
| `tests/Antiphon.Tests/Review/OidcSignInCoreTests.cs`, `OidcActivationBoundaryTests.cs` | One method each, rewritten (Existing tests affected). |
| `client/src/shared/UserMenu.test.tsx` | One test added (red commit). |
| [checkpoint-retired-selections.json](../../../tests/checkpoint-retired-selections.json) | Delete this plan's entries in the commit that adds each class. |
| Docs | See Docs to update. |

Do not edit:

- server: `ReviewIdentityMapper.cs`, `ReviewViewerIdentityService.cs`, `OidcActivation.cs`, `OidcActivationStore.cs`, `OidcSignInClient.cs`, `PersonMiddleware.cs`, `CurrentUserMiddleware.cs`, `EventBus.cs`, `AntiphonHub.cs`, `ReviewService.cs`, `ReviewPromptChangeService.cs`, `ReviewTriggerEndpoints.cs`, `ReviewSignIn.cs`, `GitHubSignIn.cs`, `ByoaAuth.cs`;
- tests and client: `ReviewSignInApiTests*.cs`, `client.ts`, `gatewaySession.ts`.

### Unit witness: `OidcActivationModeTests`

`tests/Antiphon.Tests/Review/OidcActivationModeTests.cs`, namespace `Antiphon.Tests.Review`, `[Category("Unit")]`. No Integration, no Slow, no `[NotInParallel]`, no Postgres, no `[Arguments]`, no extra timeout. No socket, no DNS, no file I/O except U-3's nested temp directory string, which is never created. Fakes are in-process: `FakeSignIn : IOidcSignIn` with call counters, `FakeProtector`, `CountingConsumption`, and the existing `InMemoryReviewStore` for U-21. Principals are built with `OidcSessionAdmission.TryCreate` and `ReviewSignInService.Principal`.

`Bound_login_becomes_an_all_repos_session_principal` (U-17) is the primary witness. Its setup:

- settings: authority `https://idp.example`, client `review-ui`, binding `(https://idp.example, sub-octo, octocat)`, `AllowedLogins` `["octocat"]`;
- the fake client returns success with `Login` `raw-claim`, `Subject` `sub-octo`, `Issuer` `https://idp.example`, `Replace`, `DisplayName` ` Octo Cat `.

The first failing assertion on `S3-red` is:

```csharp
outcome.Principal?.Identity?.Name.ShouldBe("octocat");
```

The stub returns a null principal. The method then asserts:

- reason `signed-in`, authentication type `ReviewSignIn`;
- `NameIdentifier` `sub-octo`, issuer claim `https://idp.example`, `AllReposClaim` `true`, display name `Octo Cat`;
- no claim value contains `access-token-sentinel`, `test-client-secret`, `code-sentinel` or `verifier-sentinel`;
- `ReturnPath` `/review`;
- consumption was called once and the client once.

| U | Method | First failing assertion on `S3-red` | Then |
|---|---|---|---|
| U-1 | `Oidc_is_a_known_mode_and_the_default_stays_none` | `ReviewAuthModes.IsKnown(ReviewAuthModes.Oidc).ShouldBeTrue()` | `IsKnown(" oidc ")` true; `new ReviewAuthSettings().Mode` is `None`, its `Problem()` null, `SignInRequired` false. |
| U-2 | `Unknown_mode_names_all_three_modes` | `new ReviewAuthSettings { Mode = "Saml" }.Problem().ShouldBe("Review:Auth:Mode 'Saml' is not None, GitHub or Oidc.")` | — |
| U-3 | `Oidc_startup_requires_authority_client_id_secret_and_key_ring` | a full valid OIDC tuple: `Problem().ShouldBeNull()` | each of the four D-5 sentences, exact, with one field removed at a time. |
| U-4 | `Oidc_startup_refuses_unusable_authority_scopes_and_login_claim` | `ReviewAuthStartup.Problem(valid with Authority "http://127.0.0.1:9")` is null | `http://idp.example`, scope `offline_access` and `LoginClaim` `email` are each non-null and contain `provider settings are refused`. |
| U-5 | `Oidc_startup_refuses_an_incomplete_binding` | binding 0 without a subject: `Problem().ShouldBe("Review:Auth:OidcBindings[0] needs an Issuer, a Subject and a Login.")` | blank issuer and blank login arms give the same sentence. |
| U-6 | `Oidc_startup_refuses_a_repo_permission_it_cannot_check` | default `RequiredRepoPermission` (`write`), no allowed logins: exact D-5 sentence with `'write'` | `none` gives null; `AllowedLogins ["octocat"]` gives null. |
| U-7 | `Oidc_secret_comes_only_from_the_oidc_key` | OIDC mode, config with both keys: `ClientSecret.ShouldBe("test-client-secret")` | OIDC with only the GitHub key present gives null; GitHub mode reads `github-secret-sentinel`. |
| U-8 | `Sign_in_required_covers_github_and_oidc_only` | `new ReviewAuthSettings { Mode = "Oidc" }.SignInRequired.ShouldBeTrue()` | GitHub true, None false, blank false. |
| U-9 | `Session_issuer_is_the_configured_authority_in_oidc_mode` | OIDC `https://idp.example/`: `SessionIssuer().ShouldBe("https://idp.example")` | GitHub `https://api.github.com/`; None null. |
| U-10 | `Grant_admits_an_allowed_login_or_permission_none_only` | `write`, not allowed: `Decide(auth, "octocat").Allowed.ShouldBeFalse()` | allowed login gives (true, true); `none` gives (true, true); null login refused in both. |
| U-11 | `Session_validation_rejects_a_foreign_issuer_in_oidc_mode` | OIDC mode, principal issuer `https://other.example`: `Accepts(...).ShouldBeFalse()` | GitHub principal false; missing issuer false; blank subject false; `https://idp.example/` true; GitHub mode: OIDC principal false, GitHub principal true; None true. |
| U-12 | `Unclaimed_attempt_stops_before_the_token_exchange` | protector returns null: `outcome.Reason.ShouldBe("state-expired")` | client calls 0, consume calls 0; then protector ok, consume false: reason `state-expired`, client calls 0. |
| U-13 | `Failed_or_keep_results_do_not_become_a_session` | client returns failure `audience-mismatch`: `outcome.Reason.ShouldBe("audience-mismatch")` | principal null, consume calls 1; success with `Keep`: reason `admission-refused`, principal null. |
| U-14 | `Missing_or_foreign_issuer_results_do_not_become_a_session` | success with `Issuer` `""`: `outcome.Reason.ShouldBe("no-login")` | foreign issuer, bound subject: `no-login`; foreign issuer with `TrustLoginClaim` true, claim `stranger` and `RequiredRepoPermission` `none`: `admission-refused`; principal null in all. |
| U-15 | `Unlinked_login_gets_no_session_even_with_permission_none` | no bindings, trust off, `RequiredRepoPermission` `none`: `outcome.Reason.ShouldBe("no-login")` | principal null. |
| U-16 | `Email_never_selects_the_login` | `Email` `octocat`, subject `sub-x`, binding `sub-octo -> octocat`: `outcome.Reason.ShouldBe("no-login")` | with trust on, claim `someone` and `RequiredRepoPermission` `none`: principal name `someone`, never `octocat`. |
| U-17 | `Bound_login_becomes_an_all_repos_session_principal` | see above | see above |
| U-18 | `Header_viewer_is_not_an_authenticator_in_oidc_mode` | OIDC, `AllowViewerHeader` true: `ReviewViewer.HeaderViewerLogin(settings, "boss").ShouldBeNull()` | `MapHeaderAsync` null; `Resolve(settings, "boss", "admin")` login `ops` (the default viewer). |
| U-19 | `Oidc_session_principal_resolves_as_oidc_sign_in` | OIDC, header `boss`, OIDC principal: `viewer.LoginSource.ShouldBe("OIDC sign-in")` | login `octocat`, `RepositoryKeys` null. |
| U-20 | `Byoa_key_still_beats_the_oidc_session` | — (green on both) | OIDC mode, BYOA principal: `LoginSource` `byoa key`. |
| U-21 | `Forged_task_token_reads_no_context_pack_in_oidc_mode` | `InMemoryReviewStore` with one run and pack, no task: `(await reads.GetContextPackAsync(defaultViewer, run, 1, "g", new string('a', 64), ct)).ShouldBeNull()` | GitHub mode returns null too; None mode with no token returns the pack (control). |
| U-22 | `GitHub_problem_text_and_predicates_are_unchanged` | — (green on both) | GitHub without client id keeps `Review:Auth:Mode is GitHub but Review:Auth:ClientId is not set.`; valid GitHub problem null; `SignInRequired` true; `SessionIssuer()` `https://api.github.com/`. |

That is 22 methods: 20 red on `S3-red`, and 2 green on both (U-20, U-22). No method name is a prefix of another. `OidcActivationModeTests` is not a prefix of any existing test class, and no existing class name is a prefix of it.

### Host witness: `ReviewOidcSignInApiTests` (fix commit, D-12)

`tests/Antiphon.Tests/Review/ReviewOidcSignInApiTests.cs`, namespace `Antiphon.Tests.Review`, attributes:

- `[Category("Integration")]`;
- `[NotInParallel("ReviewEndToEnd")]`;
- `[ClassDataSource<ReviewOidcSignInApiTests.Factory>(Shared = SharedType.PerClass)]`.

`Factory : AntiphonWebAppFactory` copies `ReviewSignInApiTests.Factory`'s messaging, Kafka, executor, polling and event-bus overrides. It sets:

- `Mode` `Oidc`, `Authority` `https://idp.example`, `ClientId` `review-ui`, `ClientSecret` `test-client-secret`;
- `KeyRingPath` a per-class temp directory;
- `AllowedLogins` `["octocat", "hubot"]`;
- bindings `(https://idp.example, sub-octo, octocat)` and `(https://idp.example, sub-hubot, hubot)`;
- `AllowViewerHeader` true, `DefaultViewerLogin` `ops`, `PublicBaseUrl` null.

It replaces two services:

- `IOidcSignIn`: the real `OidcSignInClient`, built with the internal 6-argument constructor over `OidcTestProvider.Handler`;
- `IOidcAddressResolver`: a fake that answers `203.0.113.10`.

The real `OidcAttemptProtector`, `OidcConsumedAttemptStore`, cookie handler, gate and viewer run unchanged. The real host's guard against the production runner applies. Clients are created with `AllowAutoRedirect = false` and cookies handled. `[Before(Test)]` resets the provider's scripted subject and counters. Each method uses a fresh state, so consumption lines never collide.

| H | Method | Decisive assertions |
|---|---|---|
| H-1 | `Oidc_round_trip_signs_in_the_bound_login` | `login?returnUrl=/review` gives a 302 to `https://idp.example/authorize…`. The state cookie `Set-Cookie` has `httponly`, `samesite=lax`, `path=/api/review-auth`. The callback with the provider's code for `sub-octo` gives a 302 `Location: /review` and a session cookie. `GET /api/review-me` is login `octocat`, `loginSource` `OIDC sign-in`. Status is `mode` `Oidc`, `signedIn` true, login `octocat`, `gatewayMode` `sign-in`. One token POST. |
| H-2 | `Unsigned_api_and_hub_requests_get_sign_in_required` | `GET /api/review-me` and `POST /hubs/antiphon/negotiate` give 401 with `error` `sign_in_required`. `/api/version` gives 200. Status gives 200 with `signedIn` false, login null. |
| H-3 | `Viewer_header_does_not_authenticate_in_oidc_mode` | `X-Review-Viewer: boss` without a session gives 401. With an `octocat` session and the header, `review-me` is `octocat`. |
| H-4 | `Replayed_callback_is_refused_without_a_second_exchange` | First callback succeeds. Replay of the same state cookie and query gives 400 `Sign-in expired`, no session cookie, token POSTs still 1. `<KeyRingPath>/oidc-attempts/oidc-consumed-attempts.txt` has exactly one line and does not contain the raw state. |
| H-5 | `Racing_callbacks_issue_one_session` | Two concurrent callbacks with one state cookie: exactly one 302 with a session cookie, one 400. Token POSTs 1. |
| H-6 | `Tampered_or_github_purpose_state_is_refused_before_exchange` | A tampered OIDC state cookie, and a payload protected with `Antiphon.Review.SignIn.State`, each give 400. Token POSTs 0. The consumption file is unchanged. |
| H-7 | `Unbound_subject_gets_no_access_page_and_no_session` | The provider signs `sub-unknown` with `preferred_username` `octocat`. The callback gives 403 `No access`, `Cache-Control: no-store`, no session cookie. The consumption file gained one line. |
| H-8 | `Foreign_issuer_session_cookie_is_rejected` | Tickets made with the host's `CookieAuthenticationOptions.TicketDataFormat`. A GitHub principal (issuer `https://api.github.com/`) gives 401 on `review-me`. An OIDC principal for `https://other.example` gives 401. Control: an OIDC principal for `https://idp.example` with `AllReposClaim` gives 200 `octocat`. |
| H-9 | `Logout_clears_the_session_without_a_provider_redirect` | `POST logout` gives 200, no `Location`, and a session cookie expiry. The next `review-me` gives 401. |
| H-10 | `Second_sign_in_replaces_the_existing_session` | Sign in `sub-octo`, then a second round trip on the same client for `sub-hubot`. `review-me` is `hubot`, and the session cookie value changed. |
| H-11 | `Provider_error_and_audience_failure_show_only_a_reason_code` | Callback `error=<b>x</b>sentinel-provider-text` gives 400. The body contains `cancelled` and contains neither `sentinel-provider-text` nor `<b>`. Token POSTs 0. A token with `aud` `other-client` gives 502 with body `audience-mismatch` and no session. No body contains `test-client-secret`, `access-token-sentinel` or the raw id_token. |
| H-12 | `Byoa_key_from_another_sign_in_is_refused` | A key made by the `octocat` OIDC session authenticates (`review-me` `loginSource` `byoa key`). A key seeded through `ByoaKeyService.CreateAsync` with owner issuer null gives 401 `byoa_key_issuer_mismatch`, and so does one with `https://api.github.com/`. |
| H-13 | `Oidc_viewer_cannot_save_a_login` | `GET /api/me/identities` has `canEdit` false. `PUT /api/me/identities` gives 403, and `review-me` is unchanged. |

That is 13 methods, all green after `S3`. No method name is a prefix of another. `ReviewOidcSignInApiTests` is not a prefix of any class, and `ReviewSignInApiTests*` does not match it.

### Client witness

`client/src/shared/UserMenu.test.tsx` gains the test `an OIDC sign-in shows the signed-in menu`. The status is `{ mode: 'Oidc', signedIn: true, login: 'octocat', displayName: 'Octo Cat', gatewayMode: 'sign-in' }`. The first failing assertion on `S3-red` is `await screen.findByRole('button', { name: 'Signed in as octocat' })`, because the red menu still requires `GitHub`. After `S3` it also asserts the label `Signed in with OIDC` and no `Signed in with GitHub`. The file then has 4 tests.

## Existing tests affected

- `OidcSignInCoreTests.Mode_oidc_is_still_an_unknown_mode` becomes `Mode_oidc_without_provider_settings_fails_startup` in the `S3` commit. It asserts:
  - `new ReviewAuthSettings { Mode = "Oidc" }.Problem()` is `Review:Auth:Mode is Oidc but Review:Auth:Authority is not set.`;
  - `IsKnown` is true;
  - `IsOidc` is true.

  This retires S1 V-38 and S1 G-61/PC-61 by design. Mutation must not run S1 PC-61 against `S3` or later source.
- `OidcActivationBoundaryTests.Oidc_mode_still_fails_startup` becomes `Oidc_mode_without_a_key_ring_fails_startup`. It asserts that a full OIDC tuple without `KeyRingPath` gives the D-5 key-ring sentence, `" oidc "` likewise, and that the default `Mode` is `None`. This retires S2 V-19 and S2 G-19/PC-19 by design.
- Both classes keep 59 and 19 methods, so the S1 and S2 `/*/*/<Class>/*` rows still execute their floors. CP-3 here runs both classes at `S3`.
- Migrations, public routes, operation labels, remote script functions and statement budgets: none.
- Public DTO: `ReviewAuthStatusDto.Mode` gains the value `Oidc`, with no shape change. `client.test.ts` and `ReviewEndToEndApiTests.GatewaySession.cs` read the status in None mode and are unchanged.
- [tests/impacted-classes.json](../../../tests/impacted-classes.json) (CARD-1782): no row names any file in the Files table. None.
- `ReviewSignInApiTests` (GitHub HTTP suite, 23 tests, Integration) is not a checkpoint row. Under the 2026-11-30 land-quicker rule, the full class runs in rc qualification. Review reads the `IsGitHub` → `SignInRequired` diff. U-22 pins GitHub's predicates and problem text.

## Docs to update (`S3` commit)

- [getting-started.md](../../features/012-review-engine/getting-started.md):
  - line 41: the Users row says "Sign-in with GitHub or OIDC (section 7.1)".
  - 7.1: add "To turn on OIDC sign-in". It covers:
    - the keys `Review__Auth__Mode=Oidc`, `Review__Auth__Authority`, `Review__Auth__ClientId`, `Review__Secrets__OidcClientSecret=<the client secret>`, `Review__Auth__KeyRingPath` and `Review__Auth__OidcBindings__0__Issuer/Subject/Login`, with no secret value;
    - the callback URL `{PublicBaseUrl}/api/review-auth/callback`;
    - the D-5 startup rules;
    - D-6, who may sign in;
    - that the header and OIDC never both authenticate;
    - that e-mail never links accounts;
    - that `TrustLoginClaim` is off by default and, when on, uses `Review:Identity` mapping (saved logins included);
    - that logout does not sign out of the provider;
    - that BYOA keys made under another sign-in stop working;
    - that a restart is needed;
    - that `PathBase` is unsupported.
  - Replace the "Not built yet" paragraph at 1689–1691.
  - Line 1677 becomes "GitHub and OIDC sign-in skip this check unless … (OIDC: checked per decision)". It states that the per-decision header check applies to OIDC viewers.
  - 7.2 names OIDC.
- [api.md](../../features/012-review-engine/api.md) 531 and 534: mode `'None' | 'GitHub' | 'Oidc'`, and the review-me sentence names OIDC.
- [antiphon-api.md](../../antiphon-api.md) 1656: `Mode is None, GitHub or Oidc`.
- [ops-http.md](../../ops-http.md) 488: name `Oidc`.
- [014-byoa/reference.md](../../features/014-byoa/reference.md) 158: `sign-in` when `Review:Auth:Mode` is `GitHub` or `Oidc`.

## Performance budget

No row was timed for this plan. The reading is `a01cb5ae71` on the server2 Linux lane. The figures are provisional, from the nearest receipts on the same project, cited by the CARD-2154 plan:

- cold `Antiphon.Tests` builds `20261210-171736-2fad` 467.88 s and `20261210-173130-83fb` 555.07 s (n=2, nearest-rank p95 555 s, about 9.3 min);
- one no-build `ReviewEndToEndApiTests` method, an `AntiphonWebAppFactory` host on Postgres like this class, 75.40 s and 141.57 s (n=2, p95 142 s), host startup included.

The client row has no receipt. CARD-2187 CP-5 ran the same three-test file and budgeted 6 minutes. That is a budget, not a measurement.

| Row | Selection | Phases | Estimate | Derivation |
|---|---|---|---|---|
| CP-1 | `OidcActivationModeTests` (22, Unit) | build ~9.3 min, discovery, in-process bodies (sub-second each) | 14 min | above build p95; deadline `max(15, 3*14)` = 42 min (importer default; CARD-1404 owns the gap to R5) |
| CP-2 | `UserMenu.test.tsx` (4) | typecheck, lint, vitest | 6 min | CARD-2187 CP-5 budget; deadline 18 min |
| CP-3 | `OidcActivationModeTests` + `OidcSignInCoreTests` + `OidcActivationBoundaryTests` (22+59+19 = 99, Unit) | build ~9.3 min; S1 RSA/EC keys once per class; S2 key ring once per class | 14 min | as CP-1 |
| CP-4 | `ReviewOidcSignInApiTests` (13, Integration) | no build (reuses CP-3); host startup and schema once per class (≤142 s p95 proxy); 13 bodies of 2–6 HTTP calls each, in-process IdP | 7 min | about 2x the 142 s host proxy plus about 13 × 5 s of bodies; deadline 21 min |
| CP-5 | `UserMenu.test.tsx` (4) | as CP-2 | 6 min | as CP-2 |

Slice groups, each one `--after` invocation: `S3-red` = CP-1 + CP-2 = 20 min, and `S3` = CP-3 + CP-4 + CP-5 = 27 min. Both are under the 30-minute Debug line.

Two candidate rows were folded or dropped to keep `S3` under 30 minutes:

- The S1/S2 classes share CP-3's build and test host.
- The `ReviewSignInApiTests` regression goes to rc qualification under the land-quicker rule.

A row or group observed over 30 minutes gets a Debug task with its receipt timing. No explicit row timeout, no lower `--total-timeout`, no `totalTimeoutOverrideReason`, and no new TUnit `[Timeout]`.

Shared setup:

- One `AntiphonWebAppFactory` per class (`SharedType.PerClass`), with Postgres schema, migration and seed once.
- One RSA key per `OidcTestProvider` instance, created lazily.
- The Unit class shares nothing mutable between methods. Each method builds its own fakes and settings.
- No AppHost, no container start inside a test, no git, no child process (R10: 0 fixture + 0 product child processes per case), no sleeps.
- The real 10-second provider timeout is never armed, because the fake handler answers at once.

Recording: each row's `report.json`, TRX and `console.log` under the checkpoint results root (gitignored). Build time and slot wait are reported apart from case time. Slot wait median 45 s and p90 421 s (dev-loop census) sits outside `EstimatedMinutes`. Exit 4 is reported, never retried unleased. Per-test membership: the 22, 99 and 13 method identities above, checked in fresh TRX. External calls: none. The fake resolver and handler stay in the process, so DNS and HTTP spans are zero.

### Cost

Ordinary Code floor is 47 minutes, the sum of `EstimatedMinutes`, plus authoring time for `--expect-about`. Checkpoint reference: `docs/superpowers/plans/2026-12-13-card-2188-generic-oidc-s3-plan.md@<plan commit sha> section "### Checkpoints"`.

The Mutation floor is about 1260 minutes if the 30 controls run serially with cold builds (30 × 3 phases × about 14 min, with host controls slightly more). The campaign is over 30 minutes. R1 requires a Debug task with timing evidence before Mutation runs it, and this plan does not file that card. Batch only where binding shows distinct files and methods. These pairs touch different files and may share a cycle: PC-1 with PC-11, PC-19 with PC-20, PC-23 with PC-25.

## Verification design

CARD-2188 point 4, S3, at `a01cb5ae71`. Authentication bypass, takeover, unsafe outbound requests and credential exposure are blockers under the [threat model](../../project-context.md#threat-model-operator-decision-2026-11-29). Read-side visibility between authenticated colleagues is advisory. TestDesign is folded into this plan. A separate test-design stage is not required.

### Proves it works now

U-1–U-22, H-1–H-13 and the client test, as tabled above. Code executes only the `### Checkpoints` rows. Each refusal method asserts its first failing assertion, then the rest of its row. Unit fakes record calls independently of the production code, and no fake supplies a verdict that the production function should reach. Host methods use the real OIDC client and JWT validator, the real protector, the store, the cookie handler, the gate and the viewer. The IdP is the only fake, plus the resolver for `BeginAsync`.

### Guards the regression

- R-1 (U-1, U-2, U-22). Default None. GitHub problem text and predicates unchanged. The unknown-mode sentence names three modes.
- R-2 (U-3–U-7). OIDC startup refuses missing authority, client, secret or key ring, a bad binding, an uncheckable repo permission and a bad provider URI, scope or claim. The secret is read only from the OIDC key.
- R-3 (U-10–U-17, H-4–H-8). Nothing is exchanged before consumption. No session on a failed, Keep, foreign-issuer, missing-issuer or unlinked result, or a refused grant. Foreign tickets are rejected.
- R-4 (U-8, U-18–U-21, H-2, H-3). The gate closes `/api` and `/hubs`. The header is not an authenticator. BYOA still wins. A forged task token reads nothing.
- R-5 (U-9, H-12, H-13). BYOA keys are bound to the OIDC authority. The OIDC viewer cannot save a login.
- R-6 (H-1, H-9–H-11, client). The real round trip, logout without a provider redirect, replacement on a second sign-in, reason-code-only pages, and the menu shows OIDC as signed in.

### Guard inventory and positive controls (Mutation recipes)

Each row is one guard and one positive control (PC-n). After land, Mutation binds each control to the source SHA, the exact edit site and the executed method. It runs: baseline green, apply the compiling defect, require the named assertion red, restore exactly, rerun green. TUnit filters are `/*/*/<Class>/<ExactMethod>` with Min 1. The client control runs the exact client row command. An equivalent mutant, a compile error, a fixture failure, an earlier unexpected assertion or zero executed tests leaves the guard unverified.

| PC | Guard | Compiling defect (file) | Witness | Required red oracle |
|---|---|---|---|---|
| PC-1 | D-1/D-2 gate closes `/api` in OIDC mode | gate 31 back to `IsGitHub` (`ReviewSignInGateMiddleware.cs`) | `ReviewOidcSignInApiTests/Unsigned_api_and_hub_requests_get_sign_in_required` | `review-me` status is not 401 |
| PC-2 | D-2 header helper ignores OIDC | `HeaderViewerLogin` back to `IsGitHub` (`ReviewViewer.cs`) | `OidcActivationModeTests/Header_viewer_is_not_an_authenticator_in_oidc_mode` | `HeaderViewerLogin` is `boss` |
| PC-3 | D-2 session arm accepts OIDC | `Resolve` session arm back to `IsGitHub` (`ReviewViewer.cs`) | `OidcActivationModeTests/Oidc_session_principal_resolves_as_oidc_sign_in` | `LoginSource` is not `OIDC sign-in` |
| PC-4 | D-3 claim before exchange | flow uses `protector.Unprotect` and skips `TryConsume` (`OidcCallbackFlow.cs`) | `OidcActivationModeTests/Unclaimed_attempt_stops_before_the_token_exchange` | client calls 1 in the consume-false arm |
| PC-5 | D-10 consumption survives within the host | register `IOidcAttemptConsumption` transient over a new temp directory per resolution (`AntiphonComposition.cs`) | `ReviewOidcSignInApiTests/Replayed_callback_is_refused_without_a_second_exchange` | replay is not 400 or token POSTs are 2 |
| PC-6 | D-3 failed result keeps its reason | flow maps a failed result to reason `signed-in` with a null principal (`OidcCallbackFlow.cs`) | `OidcActivationModeTests/Failed_or_keep_results_do_not_become_a_session` | reason is not `audience-mismatch` |
| PC-7 | D-3 unlinked login | flow falls back to `result.Login` when `LoginFor` is null (`OidcCallbackFlow.cs`) | `OidcActivationModeTests/Unlinked_login_gets_no_session_even_with_permission_none` | reason is not `no-login` |
| PC-8 | D-6 grant | `OidcSignInGrant.Decide` ignores `ChecksRepoAccess` (`OidcCallbackFlow.cs`) | `OidcActivationModeTests/Grant_admits_an_allowed_login_or_permission_none_only` | `write`, not-allowed arm is allowed |
| PC-9 | D-7 foreign OIDC issuer | `Accepts` OIDC arm returns true (`OidcCallbackFlow.cs`) | `OidcActivationModeTests/Session_validation_rejects_a_foreign_issuer_in_oidc_mode` | `https://other.example` arm is true |
| PC-10 | D-7 GitHub ticket in OIDC mode | `Accepts` OIDC arm also accepts GitHub's issuer (`OidcCallbackFlow.cs`) | same method | GitHub-principal arm is true |
| PC-11 | D-4 secret key by mode | `ResolveClientSecret` reads `ClientSecretConfigKey` in OIDC mode (`ReviewAuthSettings.cs`) | `OidcActivationModeTests/Oidc_secret_comes_only_from_the_oidc_key` | `ClientSecret` is `github-secret-sentinel` or null |
| PC-12 | D-5 authority required | drop the Authority sentence (`ReviewAuthSettings.cs`) | `OidcActivationModeTests/Oidc_startup_requires_authority_client_id_secret_and_key_ring` | missing-authority arm is not the sentence |
| PC-13 | D-5 key ring required | drop the KeyRingPath sentence (`ReviewAuthSettings.cs`) | same method | key-ring arm is not the sentence |
| PC-14 | D-5 uncheckable permission | drop the RequiredRepoPermission/AllowedLogins sentence (`ReviewAuthSettings.cs`) | `OidcActivationModeTests/Oidc_startup_refuses_a_repo_permission_it_cannot_check` | sentence missing |
| PC-15 | D-5 bindings | drop binding validation (`ReviewAuthSettings.cs`) | `OidcActivationModeTests/Oidc_startup_refuses_an_incomplete_binding` | sentence missing |
| PC-16 | D-5 provider rules at startup | `ReviewAuthStartup.Problem` skips `CheckStartup` (`OidcCallbackFlow.cs`) | `OidcActivationModeTests/Oidc_startup_refuses_unusable_authority_scopes_and_login_claim` | `http://idp.example` arm is null |
| PC-17 | D-1 mode is known | `IsKnown` without `Oidc` (`ReviewAuthSettings.cs`) | `OidcActivationModeTests/Oidc_is_a_known_mode_and_the_default_stays_none` | first assertion false |
| PC-18 | D-1 default off | default `Mode = ReviewAuthModes.Oidc` (`ReviewAuthSettings.cs`) | same method | default `Mode` is not `None` |
| PC-19 | D-8 BYOA issuer | `SessionIssuer()` null in OIDC mode (`ReviewAuthSettings.cs`) | `OidcActivationModeTests/Session_issuer_is_the_configured_authority_in_oidc_mode` | value is null |
| PC-20 | forged task token | `ReviewReadScope` 66 back to `IsGitHub` (`ReviewReadScope.cs`) | `OidcActivationModeTests/Forged_task_token_reads_no_context_pack_in_oidc_mode` | pack returned |
| PC-21 | D-11 replace on second sign-in | callback skips `SignInAsync` when the request is already authenticated (`ReviewAuthEndpoints.cs`) | `ReviewOidcSignInApiTests/Second_sign_in_replaces_the_existing_session` | `review-me` is `octocat` |
| PC-22 | D-11 provider text never rendered | cancelled page includes the provider `error` text (`ReviewAuthEndpoints.cs`) | `ReviewOidcSignInApiTests/Provider_error_and_audience_failure_show_only_a_reason_code` | body contains `sentinel-provider-text` |
| PC-23 | D-11 local logout | logout returns `Results.Redirect("https://idp.example/end-session")` (`ReviewAuthEndpoints.cs`) | `ReviewOidcSignInApiTests/Logout_clears_the_session_without_a_provider_redirect` | `Location` present |
| PC-24 | status reports Oidc | status mode string from `IsGitHub` only (`ReviewAuthEndpoints.cs`) | `ReviewOidcSignInApiTests/Oidc_round_trip_signs_in_the_bound_login` | status `mode` is not `Oidc` |
| PC-25 | menu shows OIDC signed in | `UserMenu.tsx` back to `data.mode !== 'GitHub'` | client row CP-5 command | `an OIDC sign-in shows the signed-in menu` fails |
| PC-26 | state cookie HttpOnly and path | endpoint appends the OIDC state cookie with `HttpOnly = false` (`ReviewAuthEndpoints.cs`) | `ReviewOidcSignInApiTests/Oidc_round_trip_signs_in_the_bound_login` | `httponly` missing |
| PC-27 | D-7 wired into the cookie handler | `OnValidatePrincipal` keeps only the GitHub check (`AntiphonComposition.cs`) | `ReviewOidcSignInApiTests/Foreign_issuer_session_cookie_is_rejected` | GitHub-principal arm is 200 |
| PC-28 | D-8 wired into key auth | handler 37 passes null issuer (`ByoaKeyAuthenticationHandler.cs`) | `ReviewOidcSignInApiTests/Byoa_key_from_another_sign_in_is_refused` | null-issuer key authenticates |
| PC-29 | BYOA still wins in OIDC mode | `Resolve` BYOA arm also requires `!settings.Auth.SignInRequired` (`ReviewViewer.cs`) | `OidcActivationModeTests/Byoa_key_still_beats_the_oidc_session` | `LoginSource` is not `byoa key` |
| PC-30 | D-2 GitHub stays sign-in-on | `SignInRequired` returns `IsOidc` only (`ReviewAuthSettings.cs`) | `OidcActivationModeTests/GitHub_problem_text_and_predicates_are_unchanged` | GitHub `SignInRequired` is false |

30 guards, 30 controls, no duplicate witness assertion. PC-12/PC-13 share one method with different arms, and so do PC-9/PC-10, PC-17/PC-18 and PC-24/PC-26. Each control is valid only when its named arm is the first failure. U-20 and U-22 are green on `S3-red`. PC-29 and PC-30 are their red evidence. S1 PC-61 and S2 PC-19 are retired by D-1 (see Existing tests affected).

### Out of scope

- Per-repo OIDC session grants and the `IReviewRepoAccess` identity change (D-6).
- Hub and event-bus masking for OIDC (D-9).
- Pruning the consumed-attempt file (D-10). Follow-up: prune hashes older than the 10-minute envelope, which needs a timestamp column in the file format.
- Userinfo, refresh tokens, `offline_access`, provider logout, PathBase deployments.
- Card point 5, `ICurrentUser` for non-review actions in OIDC mode. OIDC keeps `admin`, as GitHub mode does today.

### What stays disabled

- Default `Mode` is `None`. No OIDC service is resolved unless `Mode=Oidc`.
- `TrustLoginClaim` defaults to false. `OidcBindings` defaults to empty.
- With the D-5 checks, a deployment that sets only `Mode=Oidc` does not start.

### Checkpoints

Closed list. One build per build-owning row, one exact filter per row. Lane: server2 default (Linux). No `--runner`, no `--platform`.

Run `dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-13-card-2188-generic-oidc-s3-plan.md --after S3-red --expected-source-sha <committed-HEAD>`. Repeat with `--after S3` on the committed fix. Head mode, with the tool's own build slot. Await completion until the exit is not 75. Report exit 4 as an unavailable slot. Keep each row's fresh TRX, receipt and unedited CHECKPOINT line.

What each row must show:

- CP-1: the 20 named red methods fail by assertion, including U-17's `octocat` against null. The tool may exit 1 for this intentional red row. Check the 22 identities in fresh TRX.
- CP-2: only the new test fails.
- CP-3: the 99 identities pass, including the two renamed S1/S2 methods.
- CP-4: reuses CP-3's build and `After`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---:|---:|---|
| CP-1 | S3-red | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2188-oidc-s3-red/` | oidc-s3-red | `/*/*/OidcActivationModeTests/*` | U-1–U-22, R-1–R-5 | 22 executed, 2 passed (U-20, U-22), 20 intentional assertion failures, 0 skipped, row exit 1 | 22 | 14 | true |
| CP-2 | S3-red | n/a | oidc-s3-menu-red | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/shared src/shared/UserMenu.test.tsx` | R-6 (menu) | exit 1; 4 tests; 3 passed; `an OIDC sign-in shows the signed-in menu` failed at `Signed in as octocat`; typecheck and lint pass | n/a | 6 | true |
| CP-3 | S3 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2188-oidc-s3/` | oidc-s3-unit | `/*/*/(OidcActivationModeTests*)|(OidcSignInCoreTests*)|(OidcActivationBoundaryTests*)/*` | U-1–U-22, R-1–R-5, S1/S2 regression | 99 executed (22 + 59 + 19), 99 passed, 0 failed/skipped, row exit 0 | 99 | 14 | true |
| CP-4 | S3 | `CP-3` | oidc-s3-host | `/*/*/ReviewOidcSignInApiTests/*` | H-1–H-13, R-3–R-6 | 13 executed, 13 passed, 0 failed/skipped, row exit 0 | 13 | 7 | true |
| CP-5 | S3 | n/a | oidc-s3-menu | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/shared src/shared/UserMenu.test.tsx` | R-6 (menu) | `CLIENT TESTS EXIT CODE: 0`; 4 passed, 0 failed | n/a | 6 | true |

Suffix check for CP-3: the class set under `tests/` contains no other class whose name starts with `OidcActivationModeTests`, `OidcSignInCoreTests` or `OidcActivationBoundaryTests`. `OidcTestProvider` does not match. Code re-checks this in the CP-3 TRX by class identity.

## Restart and migration

S3 has no migration and no `Down`. Landing changes nothing on a running server until an operator sets `Review:Auth:Mode=Oidc` with the D-5 settings and restarts. A server in `None` or `GitHub` mode behaves as before. The only differences on a GitHub server are the unknown-mode sentence and the `SignInRequired` substitution, which equals `IsGitHub` there. The consumption file first appears under `<KeyRingPath>/oidc-attempts/` after the first real OIDC callback.

## Session waiting for input

Not applicable. S3 adds no session that waits for input.
