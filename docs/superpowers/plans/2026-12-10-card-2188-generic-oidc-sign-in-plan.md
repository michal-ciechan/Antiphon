# CARD-2188 point 4: generic OIDC sign-in (S1 core)

## Outcome

Point 4 is the only open wanted point on CARD-2188. This plan specifies S1, the handler and validation core, behind one Unit class and a fake identity provider. S2 (routes, gate, viewer, UI, docs) is named and is not planned in full. The mode stays unable to boot until S2, so S1 cannot leave `/api` open.

Complexity is **large**. Two named slices. This dispatch plans S1 only. No migration. No production route change. No edit to `ReviewIdentityMapper`.

`GET /api/runner-defaults` and `GET /api/session-runners` were not read. This worktree's `127.0.0.1:17202` refused the connection. The plan does not name a fleet host. Checkpoints omit `--runner` and `--platform`. The card platform is Any.

Master tip read for this plan: `cd01c8c87261ffa585b17937a78a5d3a61777e8b`.

## Ground truth

| Claim | What the code does | Verdict |
|---|---|---|
| `Review:Auth:Mode` allows only None and GitHub. Any other value stops startup. | [ReviewAuthSettings.cs](../../../server/Application/Settings/ReviewAuthSettings.cs) `ReviewAuthModes` 6–16. `IsKnown` 14–15 is whitespace, `None`, or `GitHub`. `Mode` defaults to `None` at 30. `Problem()` 100–116 returns `Review:Auth:Mode '{Mode}' is not None or GitHub.` at 104. Composition validates that at [AntiphonComposition.cs](../../../server/Composition/AntiphonComposition.cs) 157. | Keep for S1. S2 is what adds `Oidc` to `IsKnown`. |
| GitHub sign-in is an authorization-code redirect, then a session cookie. There is no PKCE and no id_token. | [GitHubSignIn.cs](../../../server/Infrastructure/Review/GitHubSignIn.cs) 11–15 asks for no scope. `AuthorizeUrl` 20–26 sends `client_id`, `redirect_uri`, `state`. `ExchangeCodeAsync` 28–51 posts the code and the client secret. The access token is a local in [ReviewAuthEndpoints.cs](../../../server/Api/Endpoints/ReviewAuthEndpoints.cs) 109–126 and is not stored. | Reuse the shape. Do not pretend this flow validates an id_token. |
| The session is the `ReviewSignIn` cookie. | [AntiphonComposition.cs](../../../server/Composition/AntiphonComposition.cs) 168–185: cookie `antiphon.review.session`, HttpOnly, SameSite Lax, sliding. 203–218: sign-in data-protection provider, issuer claim must equal `Auth.Issuer()` while mode is GitHub, `SessionHours`, Secure when `PublicBaseUrl` is https. [ReviewSignInProtection.cs](../../../server/Infrastructure/Review/ReviewSignInProtection.cs) 14–28. | Reuse. Do not add a second scheme. |
| The state cookie is one-time, protected, and local. | [ReviewAuthEndpoints.cs](../../../server/Api/Endpoints/ReviewAuthEndpoints.cs) 33–35 purpose `Antiphon.Review.SignIn.State`, 10 minutes. Append 64–71: HttpOnly, Lax, Secure when the request or `PublicBaseUrl` is https, path `/api/review-auth`. Compare 94–96 is fixed-time. `LocalReturnUrl` 147–151 rejects `//host`, `/\host`, and any non-path. | OIDC gets its own purpose string and the same cookie flags. `LocalReturnUrl` stays the return-path check. |
| A signed-in viewer is the cookie principal. The proxy header is ignored in GitHub mode. BYOA wins over both. | [ReviewViewer.cs](../../../server/Application/Review/ReviewViewer.cs) BYOA return 59–69, GitHub session 71–73, `HeaderViewerLogin` 46–54 returns null when `Auth.IsGitHub`. | S1 does not edit this file. S2 treats `IsOidc` like `IsGitHub`. |
| The gate closes `/api` and `/hubs` only when mode is GitHub. | [ReviewSignInGateMiddleware.cs](../../../server/Api/Middleware/ReviewSignInGateMiddleware.cs) 30. Open paths 24–27: `/api/review-auth`, `/api/version`, `/api/byoa/guides`, plus the BYOA index at 26. A BYOA key or the task-token routes count as a session at 34–40 and 56–63. | S1 does not edit the gate. Accepting mode `Oidc` before this line changes would leave `/api` open. |
| The login claim has to go through `ReviewIdentityMapper.Map`. A saved login wins. | [ReviewIdentityMapper.cs](../../../server/Application/Review/ReviewIdentityMapper.cs) `Map` 80–90 trims, then the catalog (`user`) wins before the cache, override, resolver, and rule. CARD-2187 slice 1 is `3357c3587`. | Call `Map`. Do not edit the mapper. |
| A GitHub login is 1–39 letters, digits, or single hyphens. The recorded proxy name cap is 183. | [ReviewViewerIdentityService.cs](../../../server/Application/Review/ReviewViewerIdentityService.cs) `LoginPattern` 32–36. [CurrentUserMiddleware.cs](../../../server/Api/Middleware/CurrentUserMiddleware.cs) `MaxRecordedProxyNameLength` 33. | Reuse both. Do not add a second pattern. |
| OpenIdConnect and JwtBearer are not already referenced, and they are not in the shared framework on this host. | [Antiphon.Server.csproj](../../../server/Antiphon.Server.csproj) package list 71–97 has neither. `Microsoft.AspNetCore.App` 9.0.23 contains `Microsoft.AspNetCore.Authentication.Cookies.dll` and `Microsoft.AspNetCore.Authentication.OAuth.dll`, and does not contain OpenIdConnect, JwtBearer, or `Microsoft.IdentityModel.Tokens.dll`. | One new package, for token validation only. See D-2. |
| Docs still say OIDC is not built. | [getting-started.md](../../features/012-review-engine/getting-started.md) 1674–1675. | Stays true through S1. S2 replaces it. |
| The status DTO and the UI know only None and GitHub. | [ReviewAuthEndpoints.cs](../../../server/Api/Endpoints/ReviewAuthEndpoints.cs) 44–52. [reviewAuth.ts](../../../client/src/api/reviewAuth.ts) 4–5. | S2. |

## Decisions

- D-1. S1 does not activate the mode. `IsKnown` and `Problem()` stay as they are, so `Mode=Oidc` still fails startup with the sentence at line 104. Rejected: making `Oidc` valid in S1. The gate at `ReviewSignInGateMiddleware.cs:30` is still `IsGitHub` only, so a booting OIDC mode would serve `/api` with no session.
- D-2. Add one package, `Microsoft.IdentityModel.Protocols.OpenIdConnect` version `8.25.0` (NuGet latest stable on 2026-12-10), referenced by the server project. Use it only to retrieve the discovery document and the JWKS and to validate the id_token (signature, issuer, audience, lifetime). Rejected: hand-rolling RSA, ECDSA, and JWK parsing. Rejected: `AddOpenIdConnect` or `AddJwtBearer` as the authentication scheme. Those packages are not referenced today, they are not in the shared framework, and the OpenIdConnect handler would own the scheme and can persist tokens in the cookie. Rejected: linking the Aspire dashboard's private `7.1.2` copy.
- D-3. The browser session stays the existing `ReviewSignIn` cookie. S1's success result says `SessionAction.Replace` and carries no existing principal. S2 calls `SignOutAsync` then `SignInAsync` on `ReviewViewer.AuthScheme`. Rejected: a second cookie name or scheme.
- D-4. The code flow is a sibling of `GitHubSignInClient`, not `OAuthHandler`. Authorize redirect, protected state, token POST, redirects refused. PKCE S256 and a nonce are required, because the GitHub flow has neither. The state purpose is `Antiphon.Review.SignIn.OidcState`, different from the GitHub purpose at `ReviewAuthEndpoints.cs:34`. Rejected: `OAuthHandler`, which signs the user into its own scheme.
- D-5. The login claim (default `preferred_username`) is trimmed. Empty, or longer than 183, fails before `Map`. Otherwise S1 calls `ReviewIdentityMapper.Map` and does not edit that type. The mapped login must match `ReviewViewerIdentityService.LoginPattern`. A miss fails. It is not truncated. Display-name and email claims are trimmed, dropped when empty, longer than 183, or containing a control character, and they grant nothing. Rejected: using the raw claim as the GitHub login. Rejected: cutting a long login to 39 characters.
- D-6. The code, access token, refresh token, and raw id_token are not stored, logged, or put on the success result. The access token is parsed out of the token response and discarded. A refresh token is discarded even if the provider sends one. The code verifier lives only on the state attempt until the callback consumes it. The client secret is sent on the token POST and nowhere else.
- D-7. Discovery, JWKS, or the token endpoint failing, redirecting, exceeding 256 KiB, or presenting more than 8 signing keys returns a failure and no login. There is no fallback to the default viewer and no acceptance of an unverified token. Clock skew is two minutes. An unknown `kid` forces one JWKS refresh and then fails. Allowed signature algorithms are RS256, PS256, and ES256.
- D-8. Precedence is a pure function S2 must call, in this order: an authenticated BYOA key, then a `ReviewSignIn` session while mode is GitHub or OIDC, otherwise unsigned. While mode is OIDC the viewer header is not an authenticator, the same as GitHub mode. The two must not both authenticate. S1 does not edit `ReviewViewer`, the gate, `ByoaAuth`, or `CurrentUserMiddleware`.
- D-9. The redirect URI is computed, never taken from the query. It is `PublicBaseUrl` plus `/api/review-auth/callback` when `PublicBaseUrl` is an absolute http or https origin with no user, path, query, or fragment. Otherwise it is this request's origin plus that path. The token POST sends that same string. `returnUrl` goes through the existing `LocalReturnUrl`. Logout clears the session cookie and has no redirect.
- D-10. `Authority` is the issuer URL. It must be https, except http when the host is `localhost` or `127.0.0.1`. No user info, query, or fragment. The discovery issuer must equal it, aside from one trailing slash. Default scopes are `openid` and `profile`. `openid` is always sent. `offline_access` is rejected. S1 does not call userinfo. A missing login claim fails. Rejected: a userinfo fallback in S1. That keeps a second bearer token alive and is a later slice if a provider cannot put the claim in the id_token.
- D-11. The OIDC client secret is named by `OidcClientSecretConfigKey`, default `Review:Secrets:OidcClientSecret`, not the GitHub key `Review:Secrets:GitHubOAuthClientSecret`. The value is resolved in composition the way the GitHub secret is resolved today (`AntiphonComposition.cs` 154–156), and that wiring is S2. The property is `[JsonIgnore]` once it sits on `ReviewAuthSettings`, same as `ClientSecret` at 39–40. Docs and this plan use the key name and the test sentinel `test-client-secret` only.
- D-12. No migration. No session that waits for input, so no park deadline (CARD-1083). S1 does not change the behavior of a server that can boot. S2 is configuration only and needs a process restart before `Mode=Oidc` is read. No database change, so no `Down`.
- D-13. Code rebases the task branch onto `origin/master` and does not merge `origin/master` into the branch. This plan branch is fast-forward-only from `cd01c8c87261ffa585b17937a78a5d3a61777e8b`.

### Operator defaults

No operator choice is required to dispatch TestDesign. The defaults above are D-1 through D-13.

### Architecture

This adds a seam, `IOidcSignIn`, because the callback must not speak HTTP or JWT itself. If the seam were deleted, S2's login and callback actions would absorb discovery, PKCE, and token validation. That is the wrong owner: those are infrastructure, and [project-context.md](../../project-context.md) puts external I/O in `Infrastructure/`. The interface stays in `Application/Review`. The package reference stays in the server project and is used only from `Infrastructure/Review/OidcSignInClient.cs`. S1's only caller is the test. S2's endpoint is the production caller. That is the removal condition for "tests are the only caller."

## Exact behaviour (S1)

`OidcSignInClient.CompleteAsync` takes an `OidcSignInAttempt` (state, nonce, code verifier, expected code challenge, redirect URI, return path) and the callback's `code`, `state`, and `error`. It returns `OidcSignInResult`.

Success carries `Login`, `LoginSource`, `Subject` (the `sub` claim, trimmed, refused over 183), `DisplayName`, `Email`, `Issuer`, and `SessionAction.Replace`. It has no property whose name contains `token`, `secret`, `code`, or `verifier`.

Failure carries a reason code from this closed set and a login of null: `not-implemented` (the red stub only), `state-mismatch`, `nonce-mismatch`, `pkce-mismatch`, `issuer-mismatch`, `audience-mismatch`, `signature-invalid`, `lifetime`, `jwks-bounds`, `discovery-bounds`, `idp-unreachable`, `redirect-refused`, `claim-bounds`, `claim-missing`, `login-invalid`, `scope-rejected`, `configuration`, `cancelled`. The message that accompanies a reason must not contain the client secret, the authorization code, the access token, or the raw id_token.

Order on the callback:

1. A non-empty `error` from the provider is `cancelled`, and the token endpoint is not called.
2. State is compared with `CryptographicOperations.FixedTimeEquals` to the attempt. A miss is `state-mismatch`, and the token endpoint is not called.
3. The token POST sends `grant_type=authorization_code`, `code`, `redirect_uri` equal to the attempt's redirect URI, `client_id`, `client_secret`, and `code_verifier`. The verifier's S256 challenge must equal the challenge that was sent on the authorize URL. A miss is `pkce-mismatch` before the POST.
4. HTTP failures, non-success status, a redirect, a body over 256 KiB, or a non-JSON body are `idp-unreachable` or `redirect-refused`. The body is not logged.
5. The id_token is validated with `JsonWebTokenHandler` and `TokenValidationParameters`: issuer equals the discovery issuer, audience is handled as below, signed, lifetime required, clock skew two minutes, `AlgorithmValidator` allows only RS256, PS256, and ES256. `MapInboundClaims` is false so `preferred_username` is not rewritten.
6. Audience: a single `aud` must equal `ClientId`. When `aud` is an array, `ClientId` must be in it and `azp` must equal `ClientId`. Otherwise `audience-mismatch`.
7. Nonce is fixed-time compared after the signature check. A miss is `nonce-mismatch`.
8. Claims are applied per D-5. `Map` is not called when the raw login claim fails the 183 cap.

Authorize URL, built by `BuildAuthorize`: `response_type=code`, `client_id`, `redirect_uri`, `scope` (openid always included), `state`, `nonce`, `code_challenge`, `code_challenge_method=S256`. No `client_secret`. The challenge is base64url(SHA256(verifier)) with no padding. The verifier and the state and the nonce are each 32 random bytes, base64url, no padding.

Discovery URL is `{authority}/.well-known/openid-configuration` with one trailing slash removed from the authority first. The JSON `issuer` must match the authority aside from one trailing slash. `authorization_endpoint`, `token_endpoint`, and `jwks_uri` must be absolute https URLs, or http on `localhost` or `127.0.0.1`. Automatic redirects are off for both the document retriever and the token client. Cache: one authority, refresh no more often than every 5 minutes, automatic refresh at 1 hour, and do not keep a failed document as a success. On a signature failure whose `kid` was absent, refresh once immediately and retry once. More than 8 keys in the set is `jwks-bounds` and those keys are not used. A key with `use` `enc` is ignored. A missing `kid` is accepted only when exactly one signing key remains.

`OidcConfigurationProblem` returns a problem for a bad authority, a missing client id, a missing secret, an empty login-claim name, a redirect URI that is not the computed callback, or a scope list containing `offline_access` or a scope with a space or a control character. `ReviewAuthSettings.Problem()` does not call it in S1.

`OidcSignInPrecedence.Decide` implements D-8. `OidcStateCookie.Describe` returns HttpOnly true, SameSite Lax, Secure when the request is https or `PublicBaseUrl` starts with `https://`, path `/api/review-auth`, max-age 10 minutes. Lax is required because the provider's callback is a cross-site top-level GET. Strict would drop the state cookie. `OidcLogout.Describe` returns clear-session true and redirect null. `OidcRoutes.OpenPaths` is exactly `/api/review-auth`, `/api/version`, `/api/byoa/guides`, and `/api/byoa`.

Constants: `MaxClaimLength = 183`, and a test asserts it equals `CurrentUserMiddleware.MaxRecordedProxyNameLength`. `ClockSkew = 2 minutes`. `MaxJwksKeys = 8`. `MaxDocumentBytes = 262144`. `HttpTimeout = 10 seconds`.

## Security checklist

| Item | S1 test |
|---|---|
| State | `State_mismatch_does_not_call_the_token_endpoint` |
| Nonce | `Nonce_mismatch_refuses_the_id_token` |
| PKCE S256 | `Token_post_sends_the_s256_verifier` |
| Issuer | `Issuer_mismatch_refuses_the_id_token` |
| Audience | `Audience_mismatch_refuses_the_id_token`, `Multi_audience_without_azp_is_refused` |
| Signature and algorithm | `Bad_signature_refuses_the_id_token`, `Alg_none_is_refused`, `Alg_hs256_is_refused`, `Es256_id_token_is_accepted`, `Ps256_id_token_is_accepted` |
| JWKS rotation and cache bounds | `Unknown_kid_refreshes_once_and_then_refuses`, `Rotated_kid_is_accepted_after_one_refresh`, `Jwks_with_nine_keys_is_refused`, `Discovery_over_256_kib_is_refused` |
| Clock skew | `Token_expired_past_skew_is_refused`, `Token_expired_within_skew_is_accepted` |
| Redirect URI exactness | `Redirect_uri_matches_public_base_url_exactly`, `Local_return_url_rejects_an_off_site_target` |
| Cookie flags | `State_cookie_is_httponly_lax_and_secure` |
| Session fixation | `Callback_replaces_any_existing_session` |
| Logout | `Logout_clears_the_session_and_has_no_redirect` |
| Token not kept | `Success_result_does_not_contain_the_access_token` |
| Claim trim and caps | `Preferred_username_is_mapped_before_it_becomes_the_login`, `Login_claim_of_184_characters_does_not_call_map`, `Mapped_login_of_40_characters_is_refused`, `Blank_login_claim_is_refused`, `Overlong_email_is_dropped_and_login_still_maps` |
| Saved login wins | `Saved_user_login_wins_over_the_claim` |
| Fail closed | `Discovery_http_failure_fails_closed`, `Jwks_http_failure_fails_closed`, `Discovery_redirect_is_refused` |
| Disabled by default, None and GitHub unchanged | `Mode_oidc_is_still_an_unknown_mode`, `GitHub_without_a_client_id_keeps_its_problem_text`, `Default_mode_is_none_and_has_no_problem` |
| Header precedence | `Oidc_session_beats_the_viewer_header`, `Unsigned_oidc_request_does_not_become_the_header_viewer` |
| BYOA unaffected | `Byoa_key_beats_oidc_session_and_the_header` |
| Route scope | `Open_paths_stay_review_auth_version_and_byoa_guides` |
| No refresh-token scope | `Offline_access_scope_is_rejected` |
| Authority | `Http_authority_off_loopback_is_a_configuration_problem` |

## Slices

### S1. Handler and validation core

Two commits. `S1-red` is the test class plus compiling stubs that return the failing defaults below. `S1` replaces the stubs with the behaviour above and adds the package reference. Production `IsKnown` and `Problem()` are untouched in both commits.

Red-commit stubs, so the tests compile and then fail an assertion rather than throwing:

- `CompleteAsync` returns `Succeeded=false`, `Login=null`, `Reason=not-implemented`, `SessionAction=Keep`, and does not call the HTTP handler.
- `BuildAuthorize` returns an empty URI.
- `OidcStateCookie.Describe` returns HttpOnly false, SameSite None, Secure false.
- `OidcSignInPrecedence.Decide` returns the header viewer.
- `OidcLogout.Describe` returns clear-session false and redirect `https://idp.example/session-end`.
- `OidcRoutes.OpenPaths` returns an empty list.
- `OidcConfigurationProblem` returns null for every input.
- `MaxClaimLength` is 183 in the red commit, so the cap comparison itself is not the red assertion.

Fix-commit files:

- [ReviewAuthSettings.cs](../../../server/Application/Settings/ReviewAuthSettings.cs). Add `ReviewAuthModes.Oidc = "Oidc"` and `IsOidc`. Do not change `IsKnown` 14–15 or `Problem()` 100–116. Add `Authority`, `Scopes` (default `openid`, `profile`), `LoginClaim` (default `preferred_username`), `EmailClaim`, `DisplayNameClaim`, and `OidcClientSecretConfigKey` (default `Review:Secrets:OidcClientSecret`). The secret value stays on the existing `[JsonIgnore]` `ClientSecret` once S2 resolves the key. S1's client takes the secret as a constructor argument so composition is not edited.
- `server/Application/Review/OidcSignIn.cs`. The records, the interface, the cookie, logout, route, precedence, and configuration functions.
- `server/Infrastructure/Review/OidcSignInClient.cs`. Discovery, PKCE, token POST, and id_token validation.
- [Antiphon.Server.csproj](../../../server/Antiphon.Server.csproj). One `PackageReference` for `Microsoft.IdentityModel.Protocols.OpenIdConnect` version `8.25.0`.
- `tests/Antiphon.Tests/Review/OidcSignInCoreTests.cs`. The red commit adds this file. The fix commit does not weaken it.

Do not edit `ReviewIdentityMapper.cs`, `ReviewService.cs`, `ReviewViewer.cs`, `ReviewAuthEndpoints.cs`, `ReviewSignInGateMiddleware.cs`, `AntiphonComposition.cs`, `CurrentUserMiddleware.cs`, `ByoaAuth.cs`, `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewFixVerifier`, `ReviewThreadSync`, or `ICodeHost`.

#### Red witness

Class `tests/Antiphon.Tests/Review/OidcSignInCoreTests.cs`, namespace `Antiphon.Tests.Review`, `[Category("Unit")]`. No Integration, no Slow, no `[NotInParallel]`, no Postgres, no `[Arguments]`, no extra timeout. One RSA key and one EC key are created lazily for the class and reused. The fake provider is an `HttpMessageHandler` in process. It does not listen on a socket.

`Preferred_username_is_mapped_before_it_becomes_the_login` is the primary witness. Authority `https://idp.example`, client id `review-ui`, secret `test-client-secret`, `PublicBaseUrl` `https://review.example.com`, claim `preferred_username` value ` first.last ` (leading space, so the implementation must trim), identity rule `Replace["."] = "-"`, no resolver, no catalog. The fake provider returns one RS256 id_token. The first failing assertion on the red commit is:

```csharp
result.Login.ShouldBe("first-last");
```

The stub returns null. The same method then asserts `LoginSource` is `rule` and `Subject` is the token's `sub`. A red run that fails to compile, throws before this assertion, or executes zero tests is not the witness.

The other red methods fail first at the assertion named here. They are separate methods so one failure does not hide the next.

| Method | First failing assertion on the stub |
|---|---|
| `Saved_user_login_wins_over_the_claim` | `result.Login.ShouldBe("flast")` with the catalog returning `flast` for `first.last`. A fix that skips `Map` stays red. |
| `State_mismatch_does_not_call_the_token_endpoint` | `result.Reason.ShouldBe("state-mismatch")`, then the handler's token POST count is 0. |
| `Nonce_mismatch_refuses_the_id_token` | `result.Reason.ShouldBe("nonce-mismatch")` |
| `Token_post_sends_the_s256_verifier` | the token form's `code_verifier` hashes to the authorize URL's `code_challenge` |
| `Issuer_mismatch_refuses_the_id_token` | `result.Reason.ShouldBe("issuer-mismatch")` |
| `Audience_mismatch_refuses_the_id_token` | `result.Reason.ShouldBe("audience-mismatch")` |
| `Multi_audience_without_azp_is_refused` | `result.Reason.ShouldBe("audience-mismatch")` |
| `Bad_signature_refuses_the_id_token` | `result.Reason.ShouldBe("signature-invalid")` |
| `Alg_none_is_refused` | `result.Reason.ShouldBe("signature-invalid")` |
| `Alg_hs256_is_refused` | `result.Reason.ShouldBe("signature-invalid")` |
| `Es256_id_token_is_accepted` | `result.Login.ShouldBe("octocat")` |
| `Ps256_id_token_is_accepted` | `result.Login.ShouldBe("octocat")` |
| `Unknown_kid_refreshes_once_and_then_refuses` | `jwksFetches.ShouldBe(2)`, then reason `signature-invalid` |
| `Rotated_kid_is_accepted_after_one_refresh` | `result.Login.ShouldBe("octocat")`, then `jwksFetches` is 2 |
| `Token_expired_past_skew_is_refused` | `result.Reason.ShouldBe("lifetime")` for `exp` three minutes ago |
| `Token_expired_within_skew_is_accepted` | `result.Login.ShouldBe("octocat")` for `exp` ninety seconds ago |
| `Jwks_with_nine_keys_is_refused` | `result.Reason.ShouldBe("jwks-bounds")` |
| `Discovery_over_256_kib_is_refused` | `result.Reason.ShouldBe("discovery-bounds")` |
| `Discovery_http_failure_fails_closed` | `result.Reason.ShouldBe("idp-unreachable")`, then `result.Login` is null and the message does not contain `test-client-secret` |
| `Jwks_http_failure_fails_closed` | `result.Reason.ShouldBe("idp-unreachable")` |
| `Discovery_redirect_is_refused` | `result.Reason.ShouldBe("redirect-refused")`, then the handler saw one request |
| `Redirect_uri_matches_public_base_url_exactly` | the authorize `redirect_uri` equals `https://review.example.com/api/review-auth/callback` |
| `State_cookie_is_httponly_lax_and_secure` | `cookie.HttpOnly.ShouldBeTrue()`, then SameSite Lax, Secure true, path `/api/review-auth`, max-age 10 minutes |
| `Success_result_does_not_contain_the_access_token` | `result.Succeeded.ShouldBeTrue()`, then no public property and no `ToString` contains `access-token-sentinel` |
| `Login_claim_of_184_characters_does_not_call_map` | `result.Reason.ShouldBe("claim-bounds")`, then the catalog was not called. The 184 is hardcoded. |
| `Mapped_login_of_40_characters_is_refused` | `result.Reason.ShouldBe("login-invalid")` for 40 `a`s, then a second sign-in with 39 `a`s succeeds |
| `Blank_login_claim_is_refused` | `result.Reason.ShouldBe("claim-bounds")` |
| `Overlong_email_is_dropped_and_login_still_maps` | `result.Login.ShouldBe("first-last")`, then `Email` is null and `DisplayName` is the trimmed claim |
| `Oidc_session_beats_the_viewer_header` | `decision.Source.ShouldBe("session")` |
| `Unsigned_oidc_request_does_not_become_the_header_viewer` | `decision.Source.ShouldBe("unsigned")` |
| `Byoa_key_beats_oidc_session_and_the_header` | `decision.Source.ShouldBe("byoa key")` |
| `Logout_clears_the_session_and_has_no_redirect` | `logout.ClearSession.ShouldBeTrue()`, then `logout.Redirect` is null |
| `Open_paths_stay_review_auth_version_and_byoa_guides` | the four paths listed under D-9's route rule, and no fifth |
| `Callback_replaces_any_existing_session` | `result.SessionAction.ShouldBe(OidcSessionAction.Replace)`. `CompleteAsync` takes no `ClaimsPrincipal`. |
| `Http_authority_off_loopback_is_a_configuration_problem` | `OidcConfigurationProblem` for `http://idp.example` is non-null, and for `http://127.0.0.1:9` is null |
| `Offline_access_scope_is_rejected` | `OidcConfigurationProblem` for scope `offline_access` is non-null |

Green on the red commit and green after the fix. These call production code that S1 does not change:

- `Mode_oidc_is_still_an_unknown_mode`. `new ReviewAuthSettings { Mode = "Oidc" }.Problem()` contains `is not None or GitHub`.
- `GitHub_without_a_client_id_keeps_its_problem_text`. Mode GitHub, no client id, problem equals `Review:Auth:Mode is GitHub but Review:Auth:ClientId is not set.`
- `Default_mode_is_none_and_has_no_problem`. `new ReviewAuthSettings().Mode` is `None` and `Problem()` is null.
- `Local_return_url_rejects_an_off_site_target`. `ReviewAuthEndpoints.LocalReturnUrl("https://evil.example")`, `"//evil.example"`, and `"/\\evil"` are each `/`.

That is 37 red methods and 4 green methods, 41 executed results, no `[Arguments]`. None of the method names is a prefix of another. The class name `OidcSignInCoreTests` is not a prefix of another test class.

### S2 and S3

S2 is planned in [2026-12-13-card-2188-generic-oidc-s2-plan.md](2026-12-13-card-2188-generic-oidc-s2-plan.md). It adds issuer-scoped linking, single-use state, egress, and session admission. `Mode=Oidc` still fails startup. The call sites below are S3, the activation commit, which lands the gate in that same commit. S3 is not planned in full here. Call sites that still mean "sign-in is on" only for GitHub:

- `ReviewAuthSettings.IsKnown` and `Problem()`, then the composition message at `AntiphonComposition.cs:157`.
- Composition 154–156 resolves `OidcClientSecretConfigKey` when `IsOidc`, and does not log the value. `OnValidatePrincipal` 207–212 also rejects an OIDC session whose issuer claim is not the configured authority.
- `ReviewAuthEndpoints` login, callback, status, and logout branch on `IsOidc`. Status mode string becomes `Oidc`. Logout stays `SignOutAsync` with no identity-provider redirect. Callback uses `SessionAction.Replace`.
- `ReviewSignInGateMiddleware` 30 treats `IsOidc` like `IsGitHub`. The open-path array is not extended.
- `ReviewViewer.HeaderViewerLogin` 48 and `Resolve` 71 treat `IsOidc` like `IsGitHub`, by calling `OidcSignInPrecedence` rather than copying the Boolean.
- `ByoaEndpoints.cs` 148 and `ReviewAuthEndpoints.cs` 50 pass "sign-in on" for OIDC into `ByoaAuth.ResolveMode`, so the drawer reports `sign-in` rather than `header-identity`.
- Repo grants use `IReviewRepoAccess.GetLoginPermissionAsync` (the instance token), not `GetPermissionAsync(GitHubSignInUser)`. There is no GitHub user id. `sub` is the name identifier. `AllowedLogins` and `RequiredRepoPermission` of `none` still mean every repo.
- `client/src/api/reviewAuth.ts` 4–5 and the user-menu copy learn the mode `Oidc`.
- getting-started 1674–1675 describes the mode, the key name, and the rule that the header and OIDC do not both authenticate. The example uses `Review:Secrets:OidcClientSecret` and never a secret value.

S2 does not edit `ReviewIdentityMapper` or `ReviewService.cs`. `CurrentUserMiddleware` needs no edit once `HeaderViewerLogin` ignores OIDC, which keeps `ICurrentUser.UserName` as `admin` in OIDC mode, matching GitHub mode today.

## Existing tests affected

No migration, public DTO, route, operation label, remote script, or statement budget changes in S1. The status DTO stays `None` or `GitHub` until S2.

[tests/impacted-classes.json](../../../tests/impacted-classes.json) (CARD-1782). No row matches `ReviewAuthSettings.cs`, `ReviewAuthEndpoints.cs`, `ReviewViewer.cs`, or `GitHubSignIn.cs`. None.

`ReviewSignInApiTests` is the GitHub HTTP suite. S1 does not change those routes, so it is not a checkpoint row.

## Performance budget

No test was executed for this plan. The reading is `cd01c8c87261ffa585b17937a78a5d3a61777e8b` on this Linux worktree. There is no measured p95 for these 41 methods. The figures are provisional. [docs/investigations/2026-11-30-dev-loop-speed.md](../../investigations/2026-11-30-dev-loop-speed.md) measured granted `Antiphon.Tests` checkpoint builds at median 507 seconds and p90 784 seconds (n=105). That census is not this SHA and is not a p95 of these methods. Each closed row uses `EstimatedMinutes` 14, which covers 784 seconds plus that census's startup. Two times 784 seconds is 26.2 minutes. The importer's row ceiling is `max(15, 3 * EstimatedMinutes)` = 42 minutes, wider than the R5 formula. CARD-1404 owns that gap. Do not add an explicit row timeout above that derivation. Do not set a lower `--total-timeout`. No `totalTimeoutOverrideReason`.

A selection, row, batch, or run observed over 30 minutes gets a Debug task with that timing. Fourteen minutes is under that line, so no Debug task is owed on the estimate. The two rows are two commits. Code runs one `--after` per invocation.

Case time is not the 14 minutes. The build is. Each test is in process: one shared RSA key, one shared EC key, and an `HttpMessageHandler`. No socket, no AppHost, no Postgres, no container, no git, and no child process (R10). A 2048-bit RSA key is created once per class, not once per test. The two tests that need a second key create that key inside the test. The production HTTP timeout of 10 seconds is not armed, because the handler returns or throws immediately. No new test-level timeout attribute.

Selection: `OidcSignInCoreTests` only. Project: `tests/Antiphon.Tests`. Category: Unit. No extra category.

| Phase | Owner |
|---|---|
| Container, schema, seed | None |
| Body | In-process handler and one shared key pair |
| Teardown | None beyond the test |
| Build and slot wait | Outside the case budget. The row reports them separately. Outputs are `bin-c2188-oidc-red/` and `bin-c2188-oidc/` |

Recording: each row's `report.json` and TRX under its results root (gitignored). Membership is the 41 methods. External calls: none. Build time and build-slot wait stay apart from case time.

The same census reports `Antiphon.Tests` slot-wait median 45 seconds and p90 421 seconds. Slot wait stays outside `EstimatedMinutes`. Exit 4 is reported and is not retried unleased.

### Cost

Ordinary Code floor is 28 minutes, the sum of `EstimatedMinutes`. `--expect-about` for a Code dispatch is that sum plus authoring time. `checkpoints: docs/superpowers/plans/2026-12-10-card-2188-generic-oidc-sign-in-plan.md@<plan commit sha> section "### Checkpoints"`.

## Verification design

CARD-2188 point 4, at base `3ee5997bf5d0f4d27d5487d96ccfd5326d4f540c`. The Antiphon board confirms the optional issuer/client/login-claim mode. S1 proves the disabled core and its results. The activation requirements below belong to S2 and require evidence before that mode can boot. Authentication bypass, takeover, unsafe outbound requests and credential exposure are blockers under the [threat model](../../project-context.md#threat-model-operator-decision-2026-11-29). Read-side visibility between authenticated colleagues is advisory. The assigned branch contract governs this task and supersedes the historical rebase instructions for this branch.

The adopted 41-method roster above supplies the original witness names and timing proxy. The closed TestDesign roster below includes those methods and 18 additional witnesses at the same production boundaries.

### Inspection

| Bodies read | Boundary and evidence |
|---|---|
| `ReviewAuthSettings.Problem/IsKnown`, `AntiphonComposition` startup options and `Program` authentication/middleware order | Production startup depends on `Problem()` with `ValidateOnStart`. V-38–V-40/R-1 exercise the settings and Review inspects the real registration, middleware order, unchanged routes and absence of an OIDC caller. S1's mode remains invalid. |
| `ReviewAuthEndpoints` login, callback, logout, `CallbackUrl`, `LocalReturnUrl` and encoded `Page`; `GitHubSignInClient` | GitHub cookie protection and OAuth exchange remain separate. Its callback derives an origin differently, so V-23, V-44 and V-55 reach the new OIDC computation. Only V-41/R-2 call the existing return-path implementation. |
| `ReviewSignInProtection`, composition's app-wide ring configuration and Review cookie options, `ReviewSignInGateMiddleware`, `ReviewViewer.Resolve/HeaderViewerLogin`, `CurrentUserMiddleware` | Explicit sign-in ring and application name when configured, server ring otherwise. Existing cookie validates the GitHub issuer and carries session grants. V-24, V-30–V-35/R-7 cover core policy outputs. Actual protection, key rollover, cookie issuance, gate, browser session and BYOA wiring require S2 evidence. The 183 cap comes from the landed trusted-proxy slice. |
| `ReviewIdentityMapper.Map`, `ReviewViewerIdentityService.LoginPattern` and catalog lookup | Saved login takes precedence over overrides, resolver and rules. V-1–V-2, V-26–V-29, V-54/R-8 use the real mapper and a recording catalog; V-53 covers the OIDC subject. S2 owns issuer-scoped identity and grant assignment. |
| `ReviewSignInApiTests` state, logout and return URL tests, `NewClient`, `Factory` and `FakeGitHubSignIn`; `ReviewIdentityMapperTests` recording catalog and log sink; `DataProtectionKeyRingTests` | Nearest existing GitHub fixture follows the real routes, handles cookies and has a private key ring. It replaces `IGitHubSignIn`, so it cannot attest OIDC transport/validation. S1 uses a smaller in-process fixture. No existing auth test is changed. |
| `ReviewSourceDrafts.Request/DraftAsync`, `ReviewSourceWatcher` draft and re-merge admission, `ReviewSourcePins` projection and decisions, `ReviewSourcePinStore`, `ReviewIntakeResolutionService`, `ReviewLayerSettings`, `ReviewLayerReMerge.DraftAsync/GateFor` and agent request/parse | Reviewed for overlap, excluded from S1 auth rows. `ReviewSourceConversionTests` and its scripted completion test one draft per upstream move in the live watcher. `ReviewEndToEndApiTests.SourcePins` covers explicit decision and history. The intake resolver describes changes without creating a run or pin. |
| Base `ReviewService.SelectIntakeRevisionAsync/EnsureEffectiveRevisionAsync`; CARD-2164 reachable S1 and repairs through `ad1443be064f62f1daee30da6d445f99b410407e` | The base resolves the overlay at intake; CARD-2164 passes the gate's result from effective-revision selection to layer stacking. In `ReviewWorkflowOverlayReMerge`, `IntakeAsync` reuses the pin, `Decide` validates the proposal and `AcceptAsync` rechecks the current base and guards. Read its `ReviewWorkflowOverlayReMergeTests.Harness` and overlay API witnesses. The available repair compares locked nodes, gate nodes, and gate-edge identity for both proposed and mechanical paths and rechecks at accept. The abbreviated `1b34b069` did not resolve locally or from advertised refs. The overlap assessment is against the stated reachable tip and needs rechecking if the exact repair differs. |

#### Conversion and overlay boundary

- The instance operator can change `Review:Layers:MergeMinConfidence` (default **0.80**) in trusted configuration. For bundle re-merges the configured org/team bundle maintainer with write authority over that layer's designated `layer.yaml` may set its own `merge.minConfidence`. Server-configured org/team overrides also apply, with the narrowest valid setting winning. An upstream source, draft body or model answer cannot set the bar. The instance overlay uses the global setting. The watched-source conversion draft still requires a person's pin decision.
- Below-bar layer proposals remain gated with the confidence, effective bar, its source and reason in the draft. The CARD-2164 instance overlay equivalent must keep the same durable `Pending` ledger identity with a confidence reason, null `NewHash` and the last good graph used by intake. The reachable `Decide` compares the bar but does not add a below-bar reason of its own. Its initial conflict text alone is insufficient evidence of that reason. Leave this check with CARD-2164.
- Upstream text belongs in completion input, and returned model text is a proposal. In CARD-2164 verification, keep the same input hashes and trusted settings while varying a source-file instruction that asks to override the verdict. Use the existing scripted completion seam, feed an otherwise plausible proposal that asks to bypass the gate, and require unchanged gate outcome, the structured reason, no accepted pin and unchanged effective graph. Include valid input at the bar as a positive arm and a fresh intake service over the same ledger for the restart arm. Assert one outcome per source/config/from/to identity on same-input repeats, no second model call and no activation of a pending proposal. Pin acceptance independently revalidates revision and graph. The watcher draft witness is in-memory deduplication. It does not prove a durable overlay restart or general model prompt-injection resistance.
- Exact CARD-2188 S1/CARD-2164 changed-file intersection at the inspected tip is empty. The S1 auth files do not overlap the nine files in the CARD-2164 branch delta. The named OIDC S2 inventory shares `server/Composition/AntiphonComposition.cs` (auth options versus overlay DI) and `docs/features/012-review-engine/getting-started.md` (sign-in versus overlay documentation). `ReviewService.cs` and `ReviewWorkflowOverlayReMerge.cs` belong to CARD-2164. S1 references the trusted-proxy cap and reads `ReviewViewer.cs`; shared OIDC S2/trusted-proxy edits are in `server/Application/Review/ReviewViewer.cs`. The trusted-proxy S1 is already present at this base. Run OIDC S1 independently, land CARD-2164 with its repair before OIDC S2 touches their shared files, then take S2 from that result.

### Delivery inventory

S1 has synchronous HTTP request/response operations with the configured IdP and returns a core result to its caller. There are zero new or changed queued deliveries, durable recipients, or session inputs. The fake handler proves the request destination and that the response reached the validator. A successful fresh core result proves the synchronous receipt. It substitutes for provider I/O only. Cookie issuance and the receiving browser are S2 boundaries.

CARD-2164 is outside this delivery inventory. Its accepted overlay pin is persisted with the outbox event by `ReviewOutboxCapture`; the existing dispatcher publishes and recovers the outbox for downstream consumers by durable identity. The inspected overlay test's outbox-row observation establishes persistence only. Recipient evidence for busy, already eligible and enqueue/publish failure recovery belongs to CARD-2164. S1's auth result and an outbox row cannot stand in for that evidence.

### Proves it works now

Recipe `OidcSignInCoreTests` in `tests/Antiphon.Tests/Review/OidcSignInCoreTests.cs`, namespace `Antiphon.Tests.Review`. All methods below are Windows-neutral TUnit Unit tests with one result each. Use the real OIDC client, JWT validator, login mapper and settings/descriptor entry points. Script discovery, JWKS and token responses in a per-case `HttpMessageHandler` with an independent request recorder. Build a valid reference transaction first and vary the listed input only. Fixture identity/time/claim sentinels are local. Share signing material per run, use independent tokens and caches per case, and close streams/clients on teardown. Do not let a recorder supply conclusions that the production validator should reach. For rejection cases use a valid signed or otherwise matched control through the same entry point, as applicable. Unless the row says otherwise, every callback refusal asserts unsuccessful result, null login, no Replace action, the stated reason, and no unexpected next request. For rows with multiple arms, use one method and separate named assertions per arm with no argument expansion.

V-1–V-41 use the actual methods and decisive assertions in the S1 red witness. Their assignments are explicit below; the assertion mapping is part of the selection.

| V | Method | Case, reachability and decisive evidence |
|---|---|---|
| V-1 | `Preferred_username_is_mapped_before_it_becomes_the_login` | Signed RS256, raw padded username and real rule resolve to `first-last`, rule source and issued subject. First stub failure is the login assertion. |
| V-2 | `Saved_user_login_wins_over_the_claim` | Same signed claim reaches the catalog; saved `flast` wins. |
| V-3 | `State_mismatch_does_not_call_the_token_endpoint` | Unmatched state returns state-mismatch with 0 token POSTs. |
| V-4 | `Nonce_mismatch_refuses_the_id_token` | A correctly signed token for a different nonce reaches nonce-mismatch. |
| V-5 | `Token_post_sends_the_s256_verifier` | Actual captured form has the verifier matching the authorize challenge, correct synthetic secret and standard grant/client/code fields; callback succeeds. Discovery and JWKS request URLs, headers and bodies contain no credential sentinel. |
| V-6 | `Issuer_mismatch_refuses_the_id_token` | Valid metadata and signing key, distinct token issuer; issuer-mismatch. |
| V-7 | `Audience_mismatch_refuses_the_id_token` | Correct issuer/key, wrong single audience; audience-mismatch. |
| V-8 | `Multi_audience_without_azp_is_refused` | Correct client in the array with missing and wrong `azp` arms; audience-mismatch in each. |
| V-9 | `Bad_signature_refuses_the_id_token` | Otherwise valid token signed with unrelated fixture material; signature-invalid. |
| V-10 | `Alg_none_is_refused` | Unsigned JWT fixture from the token endpoint; signature-invalid. |
| V-11 | `Alg_hs256_is_refused` | Standard symmetric JWT fixture against the asymmetric-key provider profile and a separate validly signed token using an asymmetric algorithm outside the allowlist. Require signature-invalid in both arms. Retain inspection of the actual validator allowlist and key-type checks. |
| V-12 | `Es256_id_token_is_accepted` | Validator uses the advertised public EC fixture key; login `octocat`. |
| V-13 | `Ps256_id_token_is_accepted` | Validator uses the advertised public RSA fixture key; login `octocat`. |
| V-14 | `Unknown_kid_refreshes_once_and_then_refuses` | Two JWKS fetches total, then signature-invalid; parallel requests are not needed to prove this budget. |
| V-15 | `Rotated_kid_is_accepted_after_one_refresh` | First set lacks the key, refreshed set contains it; successful login and exactly two JWKS fetches. |
| V-16 | `Token_expired_past_skew_is_refused` | `exp` three minutes before the reference time; lifetime. |
| V-17 | `Token_expired_within_skew_is_accepted` | `exp` 90 seconds before the reference time; login succeeds. |
| V-18 | `Jwks_with_nine_keys_is_refused` | Matching signing key among nine would otherwise work; jwks-bounds without using the set. |
| V-19 | `Discovery_over_256_kib_is_refused` | Oversize discovery is refused before using its endpoints; discovery-bounds. |
| V-20 | `Discovery_http_failure_fails_closed` | Discovery non-success reaches idp-unreachable, no fallback viewer; no secret in message. |
| V-21 | `Jwks_http_failure_fails_closed` | Valid discovery and failing JWKS reach idp-unreachable without accepting an unverified token. |
| V-22 | `Discovery_redirect_is_refused` | Redirect status maps to redirect-refused; one request and no follow-up. |
| V-23 | `Redirect_uri_matches_public_base_url_exactly` | Authorize query has the exact configured public origin plus callback, independent of the request origin. |
| V-24 | `State_cookie_is_httponly_lax_and_secure` | Descriptor flags hold for public HTTPS with internal HTTP, direct HTTPS, and local HTTP. Assert HttpOnly, Lax, Secure matrix, exact path and 10-minute max-age. |
| V-25 | `Success_result_does_not_contain_the_access_token` | Successful callback with all fixture credentials present upstream. Assert the planned result shape, and that public values, JSON and `ToString()` omit access/refresh/raw ID tokens, code, verifier and client secret. On the settings path, the serialized instance carries the OIDC key name and omits the synthetic secret value. |
| V-26 | `Login_claim_of_184_characters_does_not_call_map` | Literal 184 fails claim-bounds with zero catalog calls; compare the production cap to `CurrentUserMiddleware.MaxRecordedProxyNameLength`. |
| V-27 | `Mapped_login_of_40_characters_is_refused` | 40 letters yield login-invalid and 39 succeed through the real mapping path. Include an invalid non-length form. |
| V-28 | `Blank_login_claim_is_refused` | Signed, padded blank login fails claim-bounds. A missing login fails closed as well, even with an otherwise usable email. |
| V-29 | `Overlong_email_is_dropped_and_login_still_maps` | Valid core result with trimmed display name, identical login and null overlong email. Add control-character and blank metadata arms. |
| V-30 | `Oidc_session_beats_the_viewer_header` | Conflicting inputs to real precedence return the session identity. |
| V-31 | `Unsigned_oidc_request_does_not_become_the_header_viewer` | Header alone or unauthenticated BYOA input yields unsigned; a principal outside sign-in mode does not win. |
| V-32 | `Byoa_key_beats_oidc_session_and_the_header` | All inputs present with distinct values; authenticated BYOA wins. |
| V-33 | `Logout_clears_the_session_and_has_no_redirect` | Real logout descriptor requests clear and returns no location. |
| V-34 | `Open_paths_stay_review_auth_version_and_byoa_guides` | Exact equality to four planned paths; extra, missing and overbroad scope all fail. |
| V-35 | `Callback_replaces_any_existing_session` | Successful callback returns Replace and only a fresh identity. Inspect that its input/result does not carry the previous principal. |
| V-36 | `Http_authority_off_loopback_is_a_configuration_problem` | Configuration refuses non-loopback HTTP and accepts both planned loopback forms with the same other inputs. |
| V-37 | `Offline_access_scope_is_rejected` | Valid settings with the forbidden scope produce a problem. |
| V-38 | `Mode_oidc_is_still_an_unknown_mode` | Actual OIDC settings fail `Problem()`; `IsKnown` is false and `IsOidc` describes the setting. The initial stub commit may expose the name/predicate while keeping startup rejection. |
| V-39 | `GitHub_without_a_client_id_keeps_its_problem_text` | Exact existing problem sentence using GitHub settings. |
| V-40 | `Default_mode_is_none_and_has_no_problem` | Default is None with no problem. |
| V-41 | `Local_return_url_rejects_an_off_site_target` | Real shared validator replaces absolute and ambiguous off-site forms and paths with controls with `/`. Local path/query round-trips intact. |

These additional methods close gaps in the first witness roster. Each must reach its decisive assertion on the compiling stub; fixtures must record absent requests without null dereferences. For a new refusal arm the primary red assertion is the expected typed reason, or the expected diagnostic when testing settings. For a positive arm assert success or a required descriptor field first.

| V | Method | Case, reachability and decisive evidence |
|---|---|---|
| V-42 | `Authorize_binds_distinct_attempts_and_required_scopes` | Build two attempts through the production entry point. Assert different state/nonce/verifier, each decodes to 32 random bytes with unpadded base64url encoding, query values match their attempt and independently calculated S256, response type is code, default openid/profile and custom-scope openid are present, and authorize URI has no credentials. Assert identifier/encoding and query invariants, never a specific random draw. |
| V-43 | `Pkce_mismatch_stops_before_token_post` | Supply a different fixture verifier for a captured challenge and keep state/code valid. Expect pkce-mismatch and zero token POSTs. |
| V-44 | `Token_post_uses_the_exact_authorize_redirect_uri` | Compare decoded URI strings from authorize and actual request form, including request-origin fallback. A purported callback URI different from the computed URI fails configuration. |
| V-45 | `Discovery_issuer_must_match_configured_authority` | Serve mismatched documented issuer and a token valid for that documented issuer. Refuse before token use; matching discovery differing only by a trailing slash reaches the success arm. |
| V-46 | `Advertised_endpoints_must_use_an_allowed_scheme` | Independently vary authorization, JWKS and token metadata with a relative or disallowed-scheme URI. Assert no authorize URI or outbound hop to the denied destination and no completed login; valid absolute and loopback fixture controls. |
| V-47 | `Redirects_are_refused_at_jwks_and_token_boundaries` | Valid discovery and 3xx at one downstream endpoint at a time. Assert redirect-refused, initial request observed and no request to `Location`. Inspect production redirect configuration as well as the handler result. |
| V-48 | `Streaming_body_limits_cover_discovery_jwks_and_token` | Serve bounded valid JSON at or under 262144 bytes, then oversize JSON via a lengthless chunking stream, independently for every boundary. Assert failed outcome, read termination at the limit plus overflow detection, disposal and no progression past the failing phase. |
| V-49 | `Provider_deadlines_cancel_all_three_requests` | Verify ten-second budget at the real production transport configuration for discovery, JWKS and token, including the body-read phase. A controlled handler or body stream waits for the propagated token. Advance a controllable deadline where the transport permits it, or assert its actual configured policy and drive caller cancellation after the request/body barrier. Assert failure and observed cancellation without downstream request or login. Caller cancellation alone earns propagation credit only. Bind the timeout control to the actual production owner after Code. |
| V-50 | `Required_lifetime_claims_and_future_nbf_are_checked` | Signed tokens without `exp`, with `nbf` beyond skew and a positive `nbf` inside skew. Require lifetime failure in the first two and success in the third. Use a fixed validation clock when exposed, or one captured UTC reference with fixture times clear of the boundaries and no sleeps. |
| V-51 | `Key_usage_and_missing_key_id_hold_the_boundary` | Only encryption-designated key refuses even if it could verify; no-`kid` token succeeds with one eligible key and fails with two. Distinct eligible public keys ensure a signature-based guess cannot masquerade as uniqueness. |
| V-52 | `Provider_errors_fail_closed_without_revealing_payloads` | Callback cancel with provider-supplied text makes zero token calls. Token non-success, malformed response, missing ID token or transport failure leaves no login. Record outgoing destinations, messages and structured logs/exceptions if produced. Use a sentinel in bodies and exception messages and require absence outside the intended token form. A separately missing code arm must fail closed with zero token POSTs. |
| V-53 | `Subject_is_required_and_bounded` | Valid signed fixture, separate absent, blank, 184-character and valid trimmed subject arms; invalid subject yields no accepted identity. The normal result preserves independently asserted issuer and subject. |
| V-54 | `Email_and_display_claims_cannot_choose_the_login` | Distinct display name, email and configured login. Verified and unverified email markers with the same login cannot change the mapper input, result login or source. Missing login refuses both arms. Use no grant store in this core fixture. |
| V-55 | `Configuration_rejects_invalid_inputs_and_callback_origins` | Known-good tuple and one-field changes for bad authority, user info/query/fragment, absent client ID/secret, empty login-claim name and invalid scope syntax. Public-origin path/query/fragment/user info forms take the same request-origin fallback as an unset public URL. Validate the actual authorize builder's output and configuration refusal for a mismatched callback URI. |
| V-56 | `Failed_metadata_is_not_reused_as_success` | A failed initial request cannot mint a login or populate the success cache. Retry after the configured policy allows it and observe fresh metadata and success. A new client simulates restart, fetches its own configuration and accepts only a new validated transaction. Cache hits on repeat valid operations keep issuer and key set isolated to the configured authority. |
| V-57 | `Metadata_refresh_cadence_is_bounded` | Observe real cache policy at five-minute minimum and one-hour automatic refresh, using its configured options or a controlled clock. Assert fetch counts for two ordinary fresh operations and preserve the separate one-refresh recovery for a key miss (V-14/V-15). A request count with no policy or time observation is insufficient. |
| V-58 | `State_and_token_from_other_attempts_fail_binding` | Two successful controls with distinct authorize attempts, then a crossed-state case and a correctly signed crossed-nonce case. Require zero token POSTs for crossed state and refusal at nonce for the second. Fresh accepted transaction and request counts establish reachability. This covers transaction binding, while one-time consumption of a whole previously valid callback belongs to S2. |
| V-59 | `Multi_audience_with_matching_azp_is_accepted` | Eligible multiple audiences, signed token and matching client `azp` produce login. Include a wrong-client-only array arm with matching `azp`, which must reach audience-mismatch. |

### Guards the regression

- R-1 (V-38–V-40). OIDC mode still fails real production settings validation; None and the GitHub client-ID diagnostic stay compatible.
- R-2 (V-23, V-41, V-44, V-55). Return-path validator and exact authorize/exchange callback URI reject origin drift.
- R-3 (V-3–V-5, V-42–V-43, V-58). State and verifier rejection precede exchange; nonce remains bound to the signed response.
- R-4 (V-6–V-17, V-45, V-50–V-51, V-59). Issuer, audience, signature, allowed algorithms, key selection and skew checks never yield a successful identity on a rejected case.
- R-5 (V-18–V-22, V-36, V-46–V-49, V-52, V-56–V-57). Metadata and exchange have bounded transport, failure and refresh behavior. Instrument request and read counts at each boundary.
- R-6 (V-25, V-42, V-52, V-55). Credentials leave only via the token form; refused cases and success projection expose none of the credential sentinels. Inspect composition's existing `JsonIgnore` boundary.
- R-7 (V-24, V-30–V-35). Core descriptors retain session replacement, logout, safe cookie attributes, gate scope and BYOA precedence.
- R-8 (V-1–V-2, V-26–V-29, V-53–V-54). Accepted identity uses the configured signed claim and real mapper. Email, display name and invalid subject never alter the selected login. S2 must prove persistence, principal and UI consequences separately.

### Guard inventory and positive controls

Each row assigns one guard and one distinct required positive control. Each witness is the exact method named under its V ID. After Code, bind this design to the source SHA, the actual production file/member and the decisive TRX assertion. Use a small compiling change at that boundary. Where overlapping library and application checks would mask a mutant, bind a minimal effective defect that breaks the named invariant while retaining unrelated checks. Exercise the artificial fault only in the isolated fixture. An equivalent mutant, missing method, failing setup, compile error, earlier unexpected assertion or zero executed tests leaves the guard unverified.

| Guard and plan reference | PC | Compiling defect | Exact witness and required red oracle |
|---|---|---|---|
| G-1 D-5 real saved login selection | PC-1 | Bypass mapping in the successful claim projection | V-2 saved login differs from the required `flast`. |
| G-2 D-4 state checked before exchange | PC-2 | Let the mismatch proceed | V-3 state-mismatch reason assertion fails. |
| G-3 D-4 signed response bound to nonce | PC-3 | Ignore the nonce result | V-4 nonce-mismatch assertion fails. |
| G-4 D-4 verifier sent in POST | PC-4 | Remove the verifier form member | V-5 captured verifier/challenge assertion fails. |
| G-5 D-7 signed token issuer | PC-5 | Ignore token issuer validation | V-6 issuer-mismatch assertion fails. |
| G-6 D-7 single audience | PC-6 | Accept an unrelated single audience | V-7 audience-mismatch assertion fails. |
| G-7 D-7 unsigned token refusal | PC-7 | Permit an unsigned token to pass the signature policy | V-10 signature-invalid assertion fails. |
| G-8 D-7 valid signature from trusted key | PC-8 | Disregard signature verification failure | V-9 signature-invalid assertion fails. |
| G-9 D-7 recover on signing-key rotation | PC-9 | Suppress the forced refresh on unknown key | V-15 login assertion fails. |
| G-10 D-7 discovery failure has no viewer | PC-10 | Convert discovery failure to a successful fallback | V-20 failure and null login assertions fail. |
| G-11 D-8 authenticated session beats header | PC-11 | Select the header ahead of the valid session | V-30 session source assertion fails. |
| G-12 D-4 state cookie HttpOnly | PC-12 | Set HttpOnly false | V-24 HttpOnly assertion fails. |
| G-13 D-6 success result omits credentials | PC-13 | Retain the fixture access token in a public result value | V-25 serialized result sentinel absence assertion fails. |
| G-14 D-5 raw login cap before mapping | PC-14 | Permit length 184 at the mapper boundary | V-26 claim-bounds or zero catalog calls assertion fails. |
| G-15 D-5 mapped login pattern and size | PC-15 | Remove the mapped login validator | V-27 login-invalid assertion fails for the invalid arm. |
| G-16 D-3 fresh session replaces prior session | PC-16 | Return Keep for a successful callback | V-35 Replace assertion fails. |
| G-17 D-9 logout stays local | PC-17 | Set a provider logout redirect | V-33 null redirect assertion fails. |
| G-18 D-10 authority transport policy | PC-18 | Accept non-loopback HTTP authority | V-36 invalid-configuration assertion fails. |
| G-19 D-4 verifier/challenge mismatch before exchange | PC-19 | Ignore a mismatch at the exchange boundary | V-43 pkce-mismatch reason assertion fails. |
| G-20 callback step 6 multi-audience authorized party | PC-20 | Accept an array with no matching authorized party | V-8 audience-mismatch assertion fails. |
| G-21 callback step 6 multi-audience membership | PC-21 | Treat matching authorized party as sufficient for the array | V-59 wrong-array audience-mismatch assertion fails. |
| G-22 D-7 asymmetric algorithm/key policy | PC-22 | Weaken the effective policy to accept the fixture's symmetric mode | V-11 signature-invalid assertion fails. Select signing material under the fixture's custody during binding. |
| G-23 D-7 expiration enforced beyond skew | PC-23 | Bypass past-expiration failure | V-16 lifetime assertion fails. |
| G-24 D-7 two-minute skew accepts the allowed interval | PC-24 | Remove skew allowance | V-17 successful login assertion fails. |
| G-25 D-7 expiration required | PC-25 | Treat an absent expiration as valid | V-50 missing-exp lifetime assertion fails. |
| G-26 D-7 not-before enforced | PC-26 | Ignore future not-before time | V-50 future-nbf lifetime assertion fails. |
| G-27 D-7 one forced key refresh budget | PC-27 | Remove the retry stop after the second key set | V-14 exact fetch-count assertion fails. Keep a finite mutant path. |
| G-28 D-7 JWKS key-count cap | PC-28 | Permit one more signing key than planned | V-18 jwks-bounds assertion fails. |
| G-29 D-7 discovery byte cap | PC-29 | Lift the discovery cap above the finite oversize fixture | V-19 discovery-bounds assertion fails. |
| G-30 D-7 JWKS streaming cap | PC-30 | Skip JWKS stream overflow detection | V-48 JWKS refusal/read count assertion fails. |
| G-31 D-7 token streaming cap | PC-31 | Skip token stream overflow detection | V-48 token refusal/read count assertion fails. |
| G-32 D-10 discovery issuer bound to authority | PC-32 | Allow unrelated discovery issuer | V-45 mismatch refusal assertion fails. |
| G-33 D-10 advertised endpoint URI policy | PC-33 | Omit authorization/JWKS/token endpoint policy at the shared validation boundary | V-46 denial or zero forbidden-hop assertion fails. |
| G-34 D-7 discovery refuses redirects | PC-34 | Treat a discovery redirect as a permitted follow-up | V-22 redirect reason or single-request assertion fails. |
| G-35 D-7 JWKS refuses redirects | PC-35 | Treat a JWKS redirect as a permitted follow-up | V-47 JWKS redirect reason or no follow-up assertion fails. |
| G-36 D-7 token refuses redirects and credential forwarding | PC-36 | Treat a token redirect as a permitted follow-up | V-47 token redirect reason or no follow-up assertion fails. |
| G-37 exact S1 behavior, bounded HTTP deadline and cancellation | PC-37 | Remove the common deadline from the production transport configuration or the request/body path it governs | V-49 ten-second policy or observed cancellation assertion fails. If distinct production timeout owners exist, name and map a separate control per owner when binding. |
| G-38 D-7 JWKS failure refuses login | PC-38 | Allow the flow to proceed as trusted when keys fail to load | V-21 idp-unreachable or unsuccessful result assertion fails. |
| G-39 callback step 4 token failures refuse login | PC-39 | Let a failing token response reach the success projection | V-52 non-success result assertion fails. |
| G-40 callback step 1 provider cancellation stops exchange | PC-40 | Continue the callback after provider cancellation | V-52 cancelled or zero calls assertion fails. |
| G-41 D-7 failed metadata never populates success cache | PC-41 | Cache the first failing outcome as reusable metadata | V-56 recovered fresh fetch/success assertion fails. |
| G-42 D-7 ordinary refresh throttled | PC-42 | Remove the five-minute refresh interval | V-57 configured minimum or controlled fetch count assertion fails. |
| G-43 D-7 automatic refresh ceiling | PC-43 | Change the one-hour automatic refresh to a longer period | V-57 configured interval or controlled due-fetch assertion fails. |
| G-44 exact S1 behavior, encryption key exclusion | PC-44 | Admit encryption-designated keys to validation | V-51 encryption-key-only refusal assertion fails. |
| G-45 exact S1 behavior, missing key ID requires unique eligible key | PC-45 | Select a key for a no-ID token with multiple eligible keys | V-51 ambiguous-key refusal assertion fails. |
| G-46 D-9 canonical callback origin | PC-46 | Allow a public URL with an extra component to supply the callback | V-55 invalid-public-origin fallback assertion fails. |
| G-47 D-9 authorize uses configured callback origin | PC-47 | Prefer request origin for a valid configured public origin | V-23 exact URI assertion fails. |
| G-48 D-9 exchange reuses authorize callback | PC-48 | Substitute a different URI at the token POST | V-44 exact equality assertion fails. |
| G-49 D-9 local return path only | PC-49 | Relax the shared local-path boundary | V-41 root-fallback assertion fails on the affected arm. |
| G-50 D-4 state cookie Secure behind HTTPS | PC-50 | Drop the configured public HTTPS branch from the Secure calculation | V-24 public-HTTPS/internal-HTTP Secure assertion fails. |
| G-51 D-4 state cookie works with the callback's navigation | PC-51 | Change SameSite to Strict | V-24 Lax assertion fails. |
| G-52 D-4 state cookie limited path | PC-52 | Broaden the cookie path | V-24 exact path assertion fails. |
| G-53 D-8 header cannot authenticate | PC-53 | Return the header identity for an unsigned OIDC request | V-31 unsigned assertion fails. |
| G-54 D-8 BYOA precedence | PC-54 | Prefer the session over the authenticated key | V-32 BYOA source assertion fails. |
| G-55 D-9 logout requests cookie clear | PC-55 | Keep the session in the logout descriptor | V-33 clear assertion fails. |
| G-56 D-8 exact route exception scope | PC-56 | Add a protected path to the exception set | V-34 exact route set assertion fails. |
| G-57 D-10 forbidden scope | PC-57 | Accept offline access scope | V-37 configuration-refusal assertion fails. |
| G-58 D-5 email is metadata | PC-58 | Let email supply the mapper identity on the missing-login branch | V-54 missing-login refusal assertion fails. |
| G-59 D-5 unsafe metadata removed | PC-59 | Preserve the over-limit metadata value | V-29 null email assertion fails. |
| G-60 exact S1 behavior, required bounded subject | PC-60 | Permit an absent or over-limit subject in the success result | V-53 invalid-subject refusal assertion fails. |
| G-61 D-1 OIDC cannot boot in S1 | PC-61 | Admit OIDC to existing startup-mode validation | V-38 `Problem()` startup refusal assertion fails. |
| G-62 D-4 fresh state | PC-62 | Substitute a fixed fixture-independent state at creation | V-42 two-attempt distinct-state assertion fails. |
| G-63 D-6 secret excluded from authorize URI | PC-63 | Include the client secret in the authorize query | V-42 credential absence assertion fails. |
| G-64 D-6 failure text safe | PC-64 | Forward provider response/exception text to the outward result | V-52 sentinel absence assertion fails. |
| G-65 D-10 valid client settings and callback URI required | PC-65 | Remove the OIDC configuration gate | V-55 invalid tuple assertion fails. |
| G-66 D-7 exact asymmetric algorithm allowlist | PC-66 | Permit a valid fixture signature algorithm outside the allowlist | V-11 unlisted-asymmetric-algorithm signature-invalid assertion fails. |
| G-67 D-4 freshly generated nonce | PC-67 | Repeat the same nonce across authorize attempts | V-42 distinct-nonce assertion fails. |
| G-68 D-4 freshly generated verifier | PC-68 | Repeat the same verifier across authorize attempts | V-42 distinct-verifier assertion fails. |
| G-69 D-4 authorize declares S256 | PC-69 | Omit the S256 method field from authorize | V-42 explicit S256 query value assertion fails. |
| G-70 callback step 3 no exchange without a code | PC-70 | Exchange a missing callback code | V-52 missing-code zero token POST assertion fails. |
| G-71 D-4 ten-minute state cookie lifetime | PC-71 | Prolong the state-cookie descriptor lifetime | V-24 exact max-age assertion fails. |
| G-72 D-11 settings serialization excludes client secret | PC-72 | Expose the secret value in serialized auth settings | V-25 serialized settings sentinel absence assertion fails. |
| G-73 D-6 only token POST receives client secret | PC-73 | Copy the secret to discovery request metadata | V-5 discovery request sentinel absence assertion fails. |
| G-74 D-4 cryptographic verifier challenge | PC-74 | Replace the challenge calculation with a different transform | V-42 independently calculated S256 challenge equality assertion fails. |

S1 design tally is 74 guards, 74 mapped controls, zero missing or duplicate mappings. Review verifies actual production ownership, separate library checks, real handler settings, negative-path reachability and precise bound test identities. Review inspects the fixed-time compare call sites and cryptographic RNG directly without measuring timing or inferring entropy from a small sample. If Code discovers distinct production guard branches hidden by a shared contract in the table, update the map and count before handing it off. After Code, bind every control to its exact edit site, source SHA and executed method. Each PC runs after land in Mutation with exact filter `/*/*/OidcSignInCoreTests/ExactMethod`, Min 1 and the matching roster identity. Run baseline green, then the intended assertion red, restore the source exactly and rerun green. Preserve separate receipts and TRX identities for each phase. Code executes ordinary V/R only. Review judges guard reachability before land. A fixture that fakes an already validated token, successful login or final guard verdict cannot substitute for these witnesses.

### Out of scope

- S1 has no activation, public route/DTO, client entry point, database dependency, migration, `Down`, app restart, script operation, provider network or GitHub write. GitHub access for this task is read-only. No comment, label or close.
- Trusted-proxy behavior, conversion, pin approval, overlay re-merge, outbox delivery and their repairs remain with their owners. The overlap findings above do not add their test assemblies or scripts to S1.
- S2 must bind the following activation-blocking cases to separate methods, guard-to-PC maps and its own checkpoints. They are outside the S1 counts. A descriptor assertion, test-handler response or a server log cannot prove an end-to-end result.

| S2 boundary | Required evidence before activation |
|---|---|
| Protected state, nonce, verifier, purpose and replay | In-process web host with the production Data Protection purpose and deterministic IdP. Valid browser completes once. Missing, tampered, expired, cross-browser and wrong-purpose envelopes fail before exchange. Reuse the already accepted callback and then repeat with a fresh fixture code bound to the consumed attempt. Race two callbacks and simulate restart after acceptance over the same private key ring. Only one can issue a session; trace durable consumption or other production ownership of replay prevention. Current S1 attempt comparison, a fake IdP's code counter and cookie deletion alone do not establish consumption. Give the acceptance, expiry, purpose and replay barriers distinct positive controls. |
| Browser origin and outbound SSRF | Use the real callback origin through approved reverse-proxy/forwarded-header configuration and verify the actual Location/POST. Reject untrusted origins. Allocate an explicit trusted IdP endpoint and egress policy covering the configured authority and discovered endpoints, private/link-local classes, DNS/address changes and redirects; preserve the deliberate local fake-IdP exception in testing. Test with a controlled resolver/connection recorder, proving zero outbound connection to each denied destination and positive local fixture traffic. A permitted URL scheme or a scripted 3xx proves only the respective S1 control. Bind a separate positive control to each origin or outbound policy barrier, plus actual runtime redirect behavior. |
| Account linking and grant computation | Real principal/catalog and repo-grant boundary. Same `sub` from two fixture issuers and different subjects presenting the same email or login must not silently share an identity, catalog binding or write grant. Verified and unverified email are display metadata under the current plan. Require an authorized binding for any intentional link, keep login-claim trust explicit and reject a foreign issuer cookie. Exercise one allowed and one denied review write, plus BYOA precedence. Bind separate controls to issuer scoping, email/link trust and grant assignment. The existing mapper's raw identity catalog key does not establish issuer-scoped linking. |
| Session fixation and logout | Actual browser cookie round-trip on `ReviewViewer.AuthScheme`. Establish an old session, complete as a different identity and observe a fresh cookie whose authenticated protected request contains only the new principal/grants. Logout clears the browser cookie, has no provider redirect, and the next protected request returns 401. Enabled OIDC serves protected API/hub paths only to eligible principals, covering restart and wrong-issuer cookies. Give fixation, logout, gate and cookie issuance/attributes separate controls. |
| Errors and presentation | Record real response Location, headers, rendered HTML, captured log/error sink and browser DOM. Use synthetic markup-like display/email/provider-error text. Assert visible literal text without a parsed element or handler, no credential sentinel, and unsigned protected requests on failure. Use an exact `scripts/antiphon test-client <selected-file>` row for a changed renderer and a route result for callback HTML. Bind separate controls for rendering and secret/error redaction. |

### Existing tests affected

None changed. No CARD-1782 mapped class, migration, public DTO/route, operation label, remote script function or statement budget changes in S1. The neighboring `ReviewSignInApiTests`, `ReviewTrustedProxyViewerTests`, `ReviewIdentityMapperTests` and key-ring tests were inspected for fixture and contract ownership. Their existing selections remain outside the S1 checkpoints.

### Cost

- Code floor **28 minutes** (two 14-minute rows, same 59-method filter, distinct committed sources). Budget is provisional and build-dominated. Allow about 13.5 minutes build/setup and up to 0.5 minute test-host/fixture/body time per row, with queue wait separate. The historical build census in the performance budget is a proxy. Record fresh CP-1/CP-2 build, slot wait, startup, per-test wall and HTTP boundary timing on CARD-2188. Use those receipts to refine the R5 target of about 2× p95 after enough comparable runs; CARD-1404 owns the existing importer calibration gap. An actual run over 30 minutes gets the R1 Debug handoff. Separate slice invocations derive 38 minutes each; whole table derivation is 66 minutes. There is no timeout override.
- Mutation floor **3108 estimated minutes** on serial cold builds (74 controls × 3 method-filtered phases × 14 minutes). Total **3136 minutes** before queue wait and authoring, including the Code build/setup above, ordinary V/R and PC baseline/red/restored green. The estimate uses the same historical build proxy, with build/setup included in each phase. Measure the first independent method-bound cycle separately and report actual build/setup, fixture and case times. The cumulative campaign exceeds 30 minutes and must be budgeted and tracked under R1 before it is run. Batch only after binding proves distinct files and methods. Most controls share the client. The estimate assumes zero parallel or batching savings.
- R10 count per case **0 fixture child processes + 0 product child processes**. The run starts one test host per row; share test keys and fixture setup in process. No sockets, AppHost, database, provider login, external CLI, sleeps or human waits. Compared with separate red/green builds per method, grouping 59 cases per source avoids 116 Code builds (provisional 1566 minutes of build/setup at 13.5 minutes each). Exact method selection avoids paying unrelated test-body time per PC. Depend on deterministic clocks/configuration observations and capture fixture phase timing separately from build time.

### Checkpoints

Closed ordinary scope. The 37 historical red methods plus V-42–V-59 are 55 red methods on the compiling stub. V-38–V-41 pass in both rows. On CP-1 confirm all 55 named failures by assertion, including V-1's `expected first-last, actual null` decisive witness. The tool can return exit 1 for the intentional red row. Check the 59 executed method identities and failure reasons in fresh TRX. On CP-2 all 59 pass. These two rows use one isolated build each and cover the whole S1 Unit class at the two required source points. Further shards would duplicate builds or cost a second test-host invocation for the same class. Both rows are Windows-neutral. The code-only class is new, so exact discovery and coverage binding remain for Code.

Run `dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-10-card-2188-generic-oidc-sign-in-plan.md --after S1-red --expected-source-sha <committed-HEAD>` and repeat with `--after S1` on the committed fix. Use head mode and the tool's own build slot. Await completion on exit 75, and report an exit 4 as unavailable slot. Retain each row's fresh TRX, receipt and unedited CHECKPOINT line. The row filter selects just the class and `Min` is the executed-result floor. No client row is needed for S1.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2188-oidc-red/` | oidc-red | `/*/*/OidcSignInCoreTests/*` | V-1–V-59, R-1–R-8 | 59 executed, 4 passed, 55 intentional assertion failures, 0 skipped, row exit 1 | 59 | 14 |
| CP-2 | S1 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2188-oidc/` | oidc-green | `/*/*/OidcSignInCoreTests/*` | V-1–V-59, R-1–R-8 | 59 executed, 59 passed, 0 failed/skipped, row exit 0 | 59 | 14 |

## Restart and migration

S1 has no migration and no `Down`. A running server does not need a restart for S1, because `Mode=Oidc` still fails `Problem()` and the new types have no production caller. S2 is configuration only. Activating it needs a process restart so the new mode, the secret key, and the gate are the ones the process validated at startup. Still no migration.

## Rebase

Code and repair tasks rebase onto `origin/master` and never merge `origin/master` into the task branch (D-13). Do that before the first edit. This branch was cut at `cd01c8c87261ffa585b17937a78a5d3a61777e8b`. Rebase again if `ReviewAuthSettings.cs` or `ReviewAuthEndpoints.cs` changes before S1 lands. A merge commit in the branch is a land-gate refusal.
