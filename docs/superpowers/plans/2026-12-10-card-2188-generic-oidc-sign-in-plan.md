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

### S2. Wiring, UI, and docs (named, not planned here)

S2 is the commit that may make `Mode=Oidc` boot, and it must land the gate in that same commit. Call sites that still mean "sign-in is on" only for GitHub:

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

TestDesign refines this section. It does not reopen D-1 through D-13. The file has one `### Checkpoints` heading, the table below. The 37 red methods are the proof that the stub is not the implementation. The 4 green methods are the proof that None and GitHub startup text did not move.

### Proves it works now

The recipe is the red-witness section. Classification of all 41 methods: Unit, one executed result each.

- V-1 through V-37 are the 37 red methods, in the table order above. V-1 is `Preferred_username_is_mapped_before_it_becomes_the_login`.
- V-38 `Mode_oidc_is_still_an_unknown_mode`, V-39 `GitHub_without_a_client_id_keeps_its_problem_text`, V-40 `Default_mode_is_none_and_has_no_problem`, V-41 `Local_return_url_rejects_an_off_site_target`. These pass on both commits.

### Guards the regression

- R-1 is V-38, V-39, and V-40. They pin `Problem()` at `ReviewAuthSettings.cs:104` and the GitHub client-id sentence at 108.
- R-2 is V-41. It pins `LocalReturnUrl` at `ReviewAuthEndpoints.cs:147-151`.
- `ReviewSignInApiTests` is not a row. S1 does not change the GitHub routes.

### Mutation pack

Method-scoped, on the fix commit, after CP-2 is green. Not checkpoint rows. One `--treenode-filter "/*/*/OidcSignInCoreTests/<method>"` per cycle, then restore. Zero tests or a build failure is not a red. Code does not run this pack.

| PC | Mutant | Test that must go red |
|---|---|---|
| PC-1 | Skip `Map` and use the raw claim | `Saved_user_login_wins_over_the_claim` |
| PC-2 | Accept a mismatched state | `State_mismatch_does_not_call_the_token_endpoint` |
| PC-3 | Skip the nonce compare | `Nonce_mismatch_refuses_the_id_token` |
| PC-4 | Omit `code_verifier` | `Token_post_sends_the_s256_verifier` |
| PC-5 | Skip the issuer check | `Issuer_mismatch_refuses_the_id_token` |
| PC-6 | Skip the audience check | `Audience_mismatch_refuses_the_id_token` |
| PC-7 | Allow `alg=none` | `Alg_none_is_refused` |
| PC-8 | Accept a bad signature | `Bad_signature_refuses_the_id_token` |
| PC-9 | Do not refresh an unknown `kid` | `Rotated_kid_is_accepted_after_one_refresh` |
| PC-10 | Treat a discovery failure as the default viewer | `Discovery_http_failure_fails_closed` |
| PC-11 | Let the header win over the session | `Oidc_session_beats_the_viewer_header` |
| PC-12 | Set HttpOnly false | `State_cookie_is_httponly_lax_and_secure` |
| PC-13 | Copy the access token onto the result | `Success_result_does_not_contain_the_access_token` |
| PC-14 | Accept a 184-character login claim | `Login_claim_of_184_characters_does_not_call_map` |
| PC-15 | Accept a 40-character mapped login | `Mapped_login_of_40_characters_is_refused` |
| PC-16 | Keep the existing session | `Callback_replaces_any_existing_session` |
| PC-17 | Redirect logout at the provider | `Logout_clears_the_session_and_has_no_redirect` |
| PC-18 | Allow an http authority that is not loopback | `Http_authority_off_loopback_is_a_configuration_problem` |

### Checkpoints

Closed list. One build per row. `After` differs, so the rows do not share a build. Each build is a fresh `bin-<name>/` ending in a forward slash. Neither path contains `ref`. `Min` 41 is the executed-result floor. Failed tests count as executed. `EstimatedMinutes` 14 is the provisional wall for the build plus these methods.

The filter is `/*/*/OidcSignInCoreTests/*`. There is no OR. `-Expect` token is `OidcSignInCoreTests`.

CP-1's primary first failing assertion is `result.Login.ShouldBe("first-last")` in `Preferred_username_is_mapped_before_it_becomes_the_login`. The other 36 red methods fail first at the assertions in the red-witness table. V-38 through V-41 pass on CP-1. CP-2 is the same 41 results, 0 failed.

Code runs one invocation per commit. Head mode. Omit `--runner` and `--platform`. The tool takes its own build slot. Do not wrap it in `build-slot`. Exit 75 means wait. Exit 4 means the row did not run: report it, and do not retry unleased or with `--no-slot`.

`dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-10-card-2188-generic-oidc-sign-in-plan.md --after S1-red --expected-source-sha <test-commit sha>`

and the same command with `--after S1` on the fix commit. Direct `dotnet build` stays on native `bin/` and `obj/` and does not pass `OutputPath`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S1-red | `tests/Antiphon.Tests -> bin-c2188-oidc-red/` | oidc-red | `/*/*/OidcSignInCoreTests/*` | V-1 through V-41 | 41 executed, 4 passed, 37 failed, 0 skipped, exit 1; first failure result.Login.ShouldBe("first-last") | 41 | 14 |
| CP-2 | S1 | `tests/Antiphon.Tests -> bin-c2188-oidc/` | oidc-green | `/*/*/OidcSignInCoreTests/*` | V-1 through V-41 | 41 executed, 41 passed, 0 failed, 0 skipped, exit 0 | 41 | 14 |

## Restart and migration

S1 has no migration and no `Down`. A running server does not need a restart for S1, because `Mode=Oidc` still fails `Problem()` and the new types have no production caller. S2 is configuration only. Activating it needs a process restart so the new mode, the secret key, and the gate are the ones the process validated at startup. Still no migration.

## Rebase

Code and repair tasks rebase onto `origin/master` and never merge `origin/master` into the task branch (D-13). Do that before the first edit. This branch was cut at `cd01c8c87261ffa585b17937a78a5d3a61777e8b`. Rebase again if `ReviewAuthSettings.cs` or `ReviewAuthEndpoints.cs` changes before S1 lands. A merge commit in the branch is a land-gate refusal.
