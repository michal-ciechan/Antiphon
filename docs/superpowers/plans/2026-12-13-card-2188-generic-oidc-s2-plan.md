# CARD-2188 point 4: generic OIDC sign-in (S2 boundaries)

## Outcome

S1 is on `origin/master` at `622f7ac798e631034ecd91f4d3b7ad9e8b232fc3`. The core validates an id_token and `Mode=Oidc` still fails startup. This plan is S2: issuer-scoped account linking, single-use state, egress, and the session-admission cookie checks. The UI stays on S3. S2 does not make the mode boot.

Complexity is **large**. Three named slices. S1 has landed. This dispatch plans S2 only. S3 is the activation commit and gets its own plan before any code flips `IsKnown`. No migration. No production route change. No edit to `ReviewIdentityMapper`.

`GET /api/runner-defaults` and `GET /api/session-runners` were not read. This worktree's `127.0.0.1:17202` refused the connection. The plan does not name a fleet host. Checkpoints omit `--runner` and `--platform`. The card platform is Any.

Master checked for this plan: the assigned base `c9089224cf46eb96d91ed902000a761e8b54ff66` (this worktree HEAD). `origin/master` was `0cabb33b6caa12648013ad8cebddce2bfa0f57b2`. The diff of the OIDC, sign-in, gate, viewer, composition-auth, client auth, and getting-started paths between those two SHAs is empty. Nothing in those paths is already done beyond S1 and the notes in the ground-truth table.

The S1 review text is not in this tree. The owes this plan implements are the five the brief names, read against the activation table in the S1 plan: issuer-scoped account linking, single-use state, egress controls, cookies, and UI. UI is S3. The other four are S2.

## Ground truth

| Claim | What the code does | Verdict |
|---|---|---|
| `Mode=Oidc` is not a known mode. Startup still stops. | [ReviewAuthSettings.cs](../../../server/Application/Settings/ReviewAuthSettings.cs) `IsKnown` 16–17 is whitespace, `None`, or `GitHub`. `Problem()` 115–116 returns `Review:Auth:Mode '{Mode}' is not None or GitHub.` `IsOidc` 80 is true for that string and is not consulted by `IsKnown`. | Keep through S2. S3 is the only commit that may add `Oidc` to `IsKnown`, and only together with the gate. |
| The client maps `preferred_username` through `ReviewIdentityMapper` and returns that login. | [OidcSignInClient.cs](../../../server/Infrastructure/Review/OidcSignInClient.cs) `ValidateAsync` 221–245 calls `Map(login, "github")`. Audience failure is `audience-mismatch` at 202–205 and again at 216–217. | Do not change this. S1's 59 methods own it. Linking is a separate type. |
| The caller, not the client, owns one-time use of the attempt. | [OidcSignIn.cs](../../../server/Application/Review/OidcSignIn.cs) `CompleteAsync` summary 15. Nothing in the server writes a consumed-state record. | S2 adds that record. Cookie deletion is not it. |
| GitHub's callback deletes the state cookie and does not record consumption. | [ReviewAuthEndpoints.cs](../../../server/Api/Endpoints/ReviewAuthEndpoints.cs) 82–83 delete `antiphon.review.signin`. Purpose 34 is `Antiphon.Review.SignIn.State`. Two overlapping callbacks can both unprotect before either delete. | Leave this file for S3. OIDC gets its own purpose, `OidcStateCookie.Purpose` (`Antiphon.Review.SignIn.OidcState`, [OidcSignIn.cs](../../../server/Application/Review/OidcSignIn.cs) 57). |
| Discovery and the token POST do not check the resolved address. Redirects are refused. The handler does not disable the proxy. | [OidcSignInClient.cs](../../../server/Infrastructure/Review/OidcSignInClient.cs) production handler 40–44 sets `AllowAutoRedirect = false` and does not set `UseProxy`. `FetchAsync` 383–395 sends the discovered URI and refuses a 3xx. `TryProviderUri` allows any https host. | S2 wraps the production handler. The internal constructor the S1 tests use stays unwrapped. |
| A session is admitted only for GitHub, and only when the issuer claim equals GitHub's API issuer. | [AntiphonComposition.cs](../../../server/Composition/AntiphonComposition.cs) `OnValidatePrincipal` 208–213. The gate is `IsGitHub` only at [ReviewSignInGateMiddleware.cs](../../../server/Api/Middleware/ReviewSignInGateMiddleware.cs) 30. [ReviewViewer.cs](../../../server/Application/Review/ReviewViewer.cs) `HeaderViewerLogin` 48 and `Resolve` 71 ignore the header only when `IsGitHub`. | S2 adds the pure admission function. S2 does not edit these three files. |
| The identity catalog key is the raw identity string plus a host, not an issuer and subject. | [ReviewIdentityMapper.cs](../../../server/Application/Review/ReviewIdentityMapper.cs) `Map` 80–90. | Do not edit the mapper. Bindings are a different key. |
| The status DTO and the menu know only None and GitHub. Docs still say OIDC is not built. | [reviewAuth.ts](../../../client/src/api/reviewAuth.ts) 4–5. [UserMenu.tsx](../../../client/src/shared/UserMenu.tsx) 103 treats any mode other than `GitHub` as signed out. [getting-started.md](../../features/012-review-engine/getting-started.md) 1676–1677. | S3. Shipping the mode without that menu check would show a signed-in person as signed out. |
| One call site already names OIDC. | [PersonMiddleware.cs](../../../server/Api/Middleware/PersonMiddleware.cs) 54–56 returns `OIDC sign-in` when `IsOidc` and the session scheme match. That commit is team-home `25addb277c26d42318eb5ad75d2387101f42d025`, not the OIDC core. The branch cannot run while startup rejects the mode. | Leave it. S3 must not drop it. |
| There is no private-address policy to reuse. | Sign-in HTTP handlers set `AllowAutoRedirect = false`. `UseProxy = false` appears on unrelated clients ([AntiphonComposition.cs](../../../server/Composition/AntiphonComposition.cs) 585). No type classifies RFC1918, link-local, or a DNS answer. | New policy, used only by the OIDC production handler. |

## Decisions

- D-1. S2 does not activate the mode. `IsKnown` and `Problem()` stay as they are. Rejected: adding `Oidc` to `IsKnown` in S2. The gate at `ReviewSignInGateMiddleware.cs:30` is still `IsGitHub` only, so a booting OIDC mode would serve `/api` with no session.
- D-2. Split S3 off. S2 is linking, single-use state, egress, and admission. S3 is the one commit that may make `Mode=Oidc` boot, and that commit also lands the gate, the endpoints, composition, the status DTO, the user menu, and the getting-started paragraph. Rejected: one slice that does all five owes and the mode flip. That commit would mix a startup change with a new store, a DNS policy, and a client render. Rejected: shipping the UI in S2 while the mode still cannot boot. The menu has nothing to show, and the activation commit is where the `mode !== 'GitHub'` check has to move.
- D-3. Single-use state is a file of SHA-256 hex lines beside the sign-in key ring, not a table and not the cookie delete. The file stores the hash of the state value only. The raw state, the verifier, the code, and the secret are not written. An exclusive file lock makes the check-and-append one critical section. A new store object on the same directory, after the first is disposed, still refuses the hash. Rejected: an in-memory set. A restart would sign the same attempt in again. Rejected: a migration. The key ring directory is already the restart store for these cookies.
- D-4. The OIDC protector purpose is `OidcStateCookie.Purpose`. The GitHub purpose does not unprotect an OIDC attempt, and the OIDC purpose does not unprotect a GitHub cookie. Lifetime is 10 minutes, the same value `OidcStateCookie.Describe` already returns. Unprotect failure does not consume. A successful unprotect that then fails admission still consumes. Rejected: reusing `Antiphon.Review.SignIn.State`.
- D-5. Account linking is `OidcAccountLink`, not a new `Map` key. A binding is an issuer, a subject, and a login. Issuer comparison ignores one trailing slash and is ordinal. Subject comparison is ordinal. Email is never an input. Two issuers do not share a subject. Two subjects do not share a login. `TrustLoginClaim` defaults to false. While it is false, an unbound subject gets no login and no grant, including when `RequiredRepoPermission` is `none`. Rejected: passing `issuer + subject` through `ReviewIdentityMapper.Map`. The dot-to-hyphen rule would rewrite the issuer, and S1 forbids editing the mapper. Rejected: trusting `preferred_username` by default. That is the silent shared grant the review refused. Rejected: letting `RequiredRepoPermission=none` admit every subject at the issuer. That gives every subject every repo.
- D-6. When `TrustLoginClaim` is true, the login is the S1 mapped claim and the grants for that login are read later by S3 through `IReviewRepoAccess.GetLoginPermissionAsync`. The session name identifier is still the subject. S2's pure function returns that login only when the flag is true and a binding did not already match. The default flag is false, so the S2 tests do not call the mapper.
- D-7. Egress runs in the production handler before any send. Every DNS answer must be a public unicast address. One private, shared, link-local, loopback, multicast, or unspecified answer refuses the whole set, including IPv4-mapped forms of those. An empty answer refuses. The URL host `localhost` or `127.0.0.1` may resolve to loopback. A name that is not that host may not. Each request resolves again. The connect uses only the addresses just allowed. `UseProxy` is false and `AllowAutoRedirect` stays false. A refusal reason is `egress-refused` and the message is that code only. Rejected: checking only the URL text. A public name can resolve to `10.0.0.0/8` or `169.254.169.254`. Rejected: following a redirect and checking the second host. The code and the secret would be sent to the redirect target. S1 already refuses the 3xx.
- D-8. The S1 internal client constructor stays unwrapped, so the 59 S1 methods keep their fake handler and do not resolve DNS. The public constructor chains to a new internal constructor that wraps its inner handler with the policy. S2 tests call that wrapping constructor with a fake resolver and a recording inner handler. Rejected: adding the resolver to `FetchAsync` unconditionally. `OidcSignInCoreTests` would resolve `idp.example`.
- D-9. Admission is pure. `TryCreate` returns a principal only when the result succeeded, `SessionAction` is `Replace`, the issuer and the subject are non-empty, and the issuer matches the configured authority aside from one trailing slash. The authentication type is `ReviewViewer.AuthScheme`. The name identifier is the subject. The issuer claim is `ReviewViewer.IssuerClaim`. A failed result, including `audience-mismatch`, returns null and does not sign in. No claim value contains the access token, the code, the verifier, or the secret. Rejected: a second cookie scheme.
- D-10. No migration. No session that waits for input, so no park deadline (CARD-1083). S2 does not change the behavior of a server that can boot. Activating S3 needs a process restart so the mode, the secret, the gate, and the consumption directory are the ones validated at startup.
- D-11. Code rebases the task branch onto `origin/master` and does not merge `origin/master` into the branch. This plan branch is fast-forward-only from `c9089224cf46eb96d91ed902000a761e8b54ff66`.
- D-12. `KeyRingPath` empty is an S3 startup refusal, not an S2 `Problem()` change. S2 tests pass an explicit directory. S3's plan refuses `Mode=Oidc` without `Review:Auth:KeyRingPath`, because a null path would keep consumption in memory and the restart arm would pass in tests and fail on a real restart.

### Operator defaults

No operator choice is required to review or to dispatch Code for S2. The defaults above are D-1 through D-12. `TrustLoginClaim` stays false unless an operator sets it later. That set is S3 configuration and is not an S2 code branch beyond the default.

### Architecture

Three seams, each because the endpoint must not own the work:

- `IOidcAttemptProtector` and `IOidcAttemptConsumption`. If they were deleted, S3's callback would unprotect and remember state itself. The contract is a purpose-scoped envelope and a restart-stable consume. The production caller is S3's callback. Until that commit, the tests are the only caller. Removal waits on that caller.
- `OidcAccountLink`. If it were deleted, the callback would pass the login claim to the mapper and treat the result as the GitHub login. That is the sharing rule this slice exists to stop. S3's callback is the production caller.
- `OidcEgressPolicy`, applied by the wrapping constructor. If it were deleted, `OidcSignInClient` would connect to whatever host discovery named. The public constructor is the production caller. The S1 constructor is not.

The policy and the admission and link types stay in `Application/Review`. DNS, the socket handler, and the data-protection file stay in `Infrastructure/Review`. That matches [project-context.md](../../project-context.md): external I/O is infrastructure. `OidcSignInClient` already references `IOidcSignIn`. The new application types it names get one allowlist line each, the same shape as the existing `OidcSignInClient` lines in [allowlist.txt](../../../tests/Antiphon.Tests/Layering/allowlist.txt).

## Exact behaviour (S2)

`OidcActivation.Begin` takes the authority, the secret, and a request origin. An empty or whitespace authority, or any authority `OidcConfigurationProblem.Check` rejects, returns no location and does not call the name resolver. A usable authority returns the client's authorize location and may resolve.

`OidcAttemptProtector.Protect` writes the attempt as six newline-separated fields (state, nonce, verifier, challenge, redirect, return path) through `ITimeLimitedDataProtector` with purpose `OidcStateCookie.Purpose` and lifetime 10 minutes. A field that contains a newline is refused. `Unprotect` of a tampered payload, an expired payload, or a payload protected for `Antiphon.Review.SignIn.State` returns null.

`OidcConsumedAttemptStore.TryConsume` hashes the state with SHA-256, encodes lowercase hex, and appends that line under an exclusive lock if it is not already in the file. The file name is `oidc-consumed-attempts.txt` in the directory the test or, later, S3 supplies. The second call, a concurrent loser, and a new store on the same directory all return false. The file bytes do not contain the raw state or the verifier.

`OidcEgressPolicy.Allow` is the address rule in D-7. `OidcSignInClient`'s wrapping constructor resolves, refuses with `egress-refused` before `SendAsync` when `Allow` is false, and does not follow a redirect. The recording inner handler sees no request in a refused case.

`OidcAccountLink.LoginFor` is the rule in D-5 and D-6. A binding whose login fails `ReviewViewerIdentityService.LoginPattern` is ignored. Empty issuer or empty subject on the token side returns null.

`OidcSessionAdmission.TryCreate` is the rule in D-9. It takes the configured authority, the sign-in result, and the linked login. A null linked login returns null even when the token validated, unless `TrustLoginClaim` is true and D-6 returned a login. The principal carries no token.

Order a later callback must use, so the types fit together:

1. Unprotect. Null stops the callback. No consume and no token POST.
2. `TryConsume`. False stops the callback. No token POST.
3. `CompleteAsync`.
4. `TryCreate`. Null does not call `SignInAsync`. The attempt stays consumed.

## Security checklist

| Item | S2 test | Fail closed |
|---|---|---|
| Empty authority | `Empty_authority_does_not_start_discovery` | No resolver call and no authorize location. |
| Missing issuer | `Missing_issuer_claim_is_not_a_session` | No principal. |
| Mismatched audience | `Audience_mismatch_does_not_create_a_session` | A result with reason `audience-mismatch` is not a session. S1 still owns the JWT check. |
| State replay | `Consumed_state_is_refused_on_replay` | The second consume is false and the file has one hash line. |
| Race | `Only_one_racer_consumes_the_attempt` | One true and one false. |
| Restart | `Restarted_store_still_refuses_the_attempt` | A new store on the same directory returns false. |
| Purpose | `Github_purpose_does_not_open_an_oidc_attempt` | GitHub-purpose payload unprotects to null and does not consume. |
| Lifetime | `State_envelope_lifetime_is_ten_minutes` | The protector is given 10 minutes. |
| Private address | `Private_address_is_not_dialed` | `10.1.2.3` is not sent. |
| Link-local | `Link_local_address_is_not_dialed` | `169.254.169.254` is not sent. |
| DNS | `Private_dns_answer_is_not_dialed` | A public answer plus `10.0.0.1` is not sent. |
| Loopback exception | `Loopback_idp_is_dialed` | Host `127.0.0.1` is sent. Host `idp.example` resolving to `127.0.0.1` is not. |
| Binding | `Binding_login_is_not_the_raw_claim` | The bound login wins over a different claim. |
| Issuer scope | `Second_issuer_does_not_inherit_the_binding` | The same subject at another issuer has no login. |
| Subject scope | `Second_subject_does_not_inherit_the_login` | The same claim on another subject has no login. |
| Email | `Email_does_not_select_a_binding` | A matching email and a different subject has no login. |
| Foreign cookie | `Foreign_issuer_cookie_is_rejected` | An otherwise valid result whose issuer is not the configured authority has no principal. |
| Default trust | `Unbound_subject_gets_no_grant_when_trust_is_off` | Default settings yield no login. `RequiredRepoPermission=none` does not change that. |
| Still disabled | `Oidc_mode_still_fails_startup` | `Problem()` still contains `is not None or GitHub`. |

## Slices

### S2. Boundaries, mode still disabled

Two commits. `S2-red` is the test class plus compiling stubs that fail the assertions below. `S2` replaces the stub bodies and wraps the production client constructor. `IsKnown` and `Problem()` are untouched in both commits.

Red-commit stubs, so the tests compile and then fail an assertion rather than throwing:

- `OidcActivation.Begin` returns an authorize URI and records one resolver call for every authority, including empty.
- `OidcSessionAdmission.TryCreate` returns a principal whose name is `signed-in` for every result, including a failed one and a missing issuer.
- `OidcConsumedAttemptStore.TryConsume` returns true and does not write the file.
- `OidcAttemptProtector.Unprotect` returns a fixed attempt for every payload, and `Protect` records a lifetime of one day.
- `OidcEgressPolicy.Allow` returns true, and the wrapping constructor still sends.
- `OidcAccountLink.LoginFor` returns the raw login claim, or the email when the claim is empty.

Fix-commit files:

- `server/Application/Review/OidcActivation.cs`. The policy, the link, the admission, and the two attempt interfaces.
- `server/Infrastructure/Review/OidcActivationStore.cs`. The data-protection protector and the file store.
- [OidcSignInClient.cs](../../../server/Infrastructure/Review/OidcSignInClient.cs). Add the wrapping constructor and chain the public constructor through it. Do not change `ValidateAsync`, `FetchAsync`'s redirect and size checks, or the existing internal constructor.
- [ReviewAuthSettings.cs](../../../server/Application/Settings/ReviewAuthSettings.cs). Add `TrustLoginClaim` default false and `OidcBindings` default empty. Do not change `IsKnown` or `Problem()`.
- [allowlist.txt](../../../tests/Antiphon.Tests/Layering/allowlist.txt). One line per new application type the client or the store names.
- `tests/Antiphon.Tests/Review/OidcActivationBoundaryTests.cs`. The red commit adds this file. The fix commit does not weaken it.

Do not edit `ReviewIdentityMapper.cs`, `ReviewAuthEndpoints.cs`, `ReviewSignInGateMiddleware.cs`, `ReviewViewer.cs`, `AntiphonComposition.cs`, `PersonMiddleware.cs`, `OidcSignInCoreTests.cs`, `reviewAuth.ts`, `UserMenu.tsx`, or getting-started. Do not register the store in DI. S3 does that.

#### Red witness

Class `tests/Antiphon.Tests/Review/OidcActivationBoundaryTests.cs`, namespace `Antiphon.Tests.Review`, `[Category("Unit")]`. No Integration, no Slow, no `[NotInParallel]`, no Postgres, no `[Arguments]`, no extra timeout. The consumed-state directory and the data-protection key ring are created once for the class. Each test uses its own file name or a nested directory so one test's hash does not satisfy another. No socket, no AppHost, no child process, no real DNS.

`Empty_authority_does_not_start_discovery` is the primary witness. Authority `""`, client id `review-ui`, secret `test-client-secret`. The first failing assertion on the red commit is:

```csharp
resolverCalls.ShouldBe(0);
```

The stub records one call. The same method then asserts the location is null. A red run that fails to compile, throws before this assertion, or executes zero tests is not the witness.

| Method | First failing assertion on the stub |
|---|---|
| `Empty_authority_does_not_start_discovery` | `resolverCalls.ShouldBe(0)` |
| `Missing_issuer_claim_is_not_a_session` | `principal.ShouldBeNull()` for a successful result whose issuer is `""` |
| `Audience_mismatch_does_not_create_a_session` | `principal.ShouldBeNull()` for `Succeeded=false`, reason `audience-mismatch` |
| `Consumed_state_is_refused_on_replay` | the second `TryConsume` is false, then the file has one line and does not contain the verifier |
| `Only_one_racer_consumes_the_attempt` | exactly one of two overlapping calls is true. The store calls a test hook after it has decided the hash is absent and before it appends. The test holds both callers there. A lock that covers that window lets one through. |
| `Restarted_store_still_refuses_the_attempt` | the second store's `TryConsume` is false |
| `Github_purpose_does_not_open_an_oidc_attempt` | `Unprotect` of a GitHub-purpose payload is null, then `TryConsume` was not called |
| `State_envelope_lifetime_is_ten_minutes` | the lifetime passed to the time-limited protector is 10 minutes |
| `Private_address_is_not_dialed` | the recording handler's send count is 0 for a resolver answer `10.1.2.3` |
| `Link_local_address_is_not_dialed` | the send count is 0 for `169.254.169.254` |
| `Private_dns_answer_is_not_dialed` | the send count is 0 when the answers are `203.0.113.5` and `10.0.0.1` |
| `Loopback_idp_is_dialed` | send count is 1 for host `127.0.0.1`, then send count is 0 for host `idp.example` resolving to `127.0.0.1`. Green on the permissive stub. |
| `Binding_login_is_not_the_raw_claim` | `LoginFor` is `octocat` when the claim is `other` and the binding login is `octocat` |
| `Second_issuer_does_not_inherit_the_binding` | `LoginFor` is null for the same subject at `https://other.example` |
| `Second_subject_does_not_inherit_the_login` | `LoginFor` is null for subject `sub-b` when the binding is `sub-a` and both claims are `octocat` |
| `Email_does_not_select_a_binding` | `LoginFor` is null when the email equals the bound login and the subject does not match |
| `Foreign_issuer_cookie_is_rejected` | `TryCreate` is null when the result issuer is `https://other.example` and the configured authority is `https://idp.example` |
| `Unbound_subject_gets_no_grant_when_trust_is_off` | `LoginFor` is null on default settings, including a second call with `RequiredRepoPermission` `none` |
| `Oidc_mode_still_fails_startup` | `new ReviewAuthSettings { Mode = "Oidc" }.Problem()` contains `is not None or GitHub`. Green on both commits. |

That is 17 red methods and 2 green methods, 19 executed results, no `[Arguments]`. None of the method names is a prefix of another. `OidcActivationBoundaryTests` is not a prefix of `OidcSignInCoreTests`, and the reverse is not true either.

### S3. Activation (named, not checkpointed here)

S3 is a later plan with its own `### Checkpoints`. It is the only commit that may add `Oidc` to `IsKnown`, and the gate change lands in that same commit. It calls the S2 types in the order under Exact behaviour. It does not reimplement them.

Files, from the current tree:

- [ReviewAuthSettings.cs](../../../server/Application/Settings/ReviewAuthSettings.cs) `IsKnown` and `Problem()`. OIDC startup also requires a non-empty authority, client id, secret from `OidcClientSecretConfigKey`, and `KeyRingPath`. A binding with an empty issuer or subject fails startup. `TrustLoginClaim` is not required.
- [AntiphonComposition.cs](../../../server/Composition/AntiphonComposition.cs) resolves `OidcClientSecretConfigKey` when `IsOidc` and does not log the value. `OnValidatePrincipal` rejects an OIDC session whose issuer claim fails `OidcSessionAdmission`. Register the client, the protector, and the store.
- [ReviewAuthEndpoints.cs](../../../server/Api/Endpoints/ReviewAuthEndpoints.cs) login, callback, status, and logout. Status mode string becomes `Oidc`. Logout stays `SignOutAsync` with no identity-provider redirect. The callback uses the S2 order and `SessionAction.Replace`.
- [ReviewSignInGateMiddleware.cs](../../../server/Api/Middleware/ReviewSignInGateMiddleware.cs) treats `IsOidc` like `IsGitHub`. The open-path array is not extended.
- [ReviewViewer.cs](../../../server/Application/Review/ReviewViewer.cs) `HeaderViewerLogin` and `Resolve` treat `IsOidc` like `IsGitHub` by calling `OidcSignInPrecedence`.
- The status and BYOA callers pass sign-in-on for OIDC into `ByoaAuth.ResolveMode`, so the drawer reports `sign-in`.
- Repo grants for a bound login use `IReviewRepoAccess.GetLoginPermissionAsync`. There is no GitHub user id. `sub` is the name identifier.
- [reviewAuth.ts](../../../client/src/api/reviewAuth.ts) and [UserMenu.tsx](../../../client/src/shared/UserMenu.tsx). The menu must not keep treating `Oidc` as signed out.
- [getting-started.md](../../features/012-review-engine/getting-started.md) replaces the "not built yet" paragraph at 1676. The example uses the key name `Review:Secrets:OidcClientSecret` and never a secret value. It says the header and OIDC do not both authenticate, and that email does not link accounts.

S3 evidence that this plan does not pretend to cover: an in-process host, one browser cookie round-trip, a replay through the real callback, a 401 on a protected path, logout with no provider redirect, and one `scripts/antiphon test-client` row for the menu. A descriptor test is not that evidence.

## Existing tests affected

No migration, public DTO, route, operation label, remote script, or statement budget changes in S2. The status DTO stays `None` or `GitHub`.

[tests/impacted-classes.json](../../../tests/impacted-classes.json) (CARD-1782). No row matches `ReviewAuthSettings.cs`, `OidcSignInClient.cs`, `ReviewAuthEndpoints.cs`, or `ReviewViewer.cs`. None.

`OidcSignInCoreTests` stays green because its constructor is unchanged. It is not a checkpoint row. If the wrapping change cannot be kept off that constructor, Code stops and reports blocked rather than editing those 59 methods.

`ReviewSignInApiTests` is the GitHub HTTP suite. S2 does not change those routes, so it is not a checkpoint row. S3 will be.

## Performance budget

No test was executed for this plan. The reading is `c9089224cf46eb96d91ed902000a761e8b54ff66` on this Linux worktree. There is no measured p95 for these 19 methods. The figures are provisional. [docs/investigations/2026-11-30-dev-loop-speed.md](../../investigations/2026-11-30-dev-loop-speed.md) measured granted `Antiphon.Tests` checkpoint builds at median 507 seconds and p90 784 seconds (n=105). That census is not this SHA and is not a p95 of these methods. Each closed row uses `EstimatedMinutes` 14, which covers 784 seconds plus that census's startup. Two times 784 seconds is 26.2 minutes. The importer's row ceiling is `max(15, 3 * EstimatedMinutes)` = 42 minutes, wider than the R5 formula. CARD-1404 owns that gap. Do not add an explicit row timeout above that derivation. Do not set a lower `--total-timeout`. No `totalTimeoutOverrideReason`.

A selection, row, batch, or run observed over 30 minutes gets a Debug task with that timing. Fourteen minutes is under that line, so no Debug task is owed on a single row. The two rows are two commits. Code runs one `--after` per invocation.

Case time is not the 14 minutes. The build is. The class creates one key-ring directory and shares it. Tests that consume state use a nested directory. The race hook is in process. No socket, no AppHost, no Postgres, no container, no git, and no child process. The production HTTP timeout of 10 seconds is not armed, because the recording handler returns immediately and a refused address never sends. No new test-level timeout attribute.

Selection: `OidcActivationBoundaryTests` only. Project: `tests/Antiphon.Tests`. Category: Unit. No extra category. Downstream coverage is the server project that test project already references. No client batch.

| Phase | Owner |
|---|---|
| Container, schema, seed | None |
| Host startup and migrations | None |
| Body | In-process protector, file store, fake resolver, recording handler |
| Teardown | Delete the class directory if the test created it |
| Build and slot wait | Outside the case budget. The row reports them separately. Outputs are `bin-c2188-oidc-s2-red/` and `bin-c2188-oidc-s2/` |

Recording: each row's `report.json` and TRX under its results root (gitignored). Membership is the 19 methods. External calls: none. DNS and HTTP spans are zero because the fake resolver and the recording handler do not leave the process. Build time and build-slot wait stay apart from case time.

The same census reports `Antiphon.Tests` slot-wait median 45 seconds and p90 421 seconds. Slot wait stays outside `EstimatedMinutes`. Exit 4 is reported and is not retried unleased.

### Cost

Ordinary Code floor is 28 minutes, the sum of `EstimatedMinutes`. `--expect-about` for a Code dispatch is that sum plus authoring time. `checkpoints: docs/superpowers/plans/2026-12-13-card-2188-generic-oidc-s2-plan.md@<plan commit sha> section "### Checkpoints"`.

Mutation floor is 798 minutes if the 19 controls run serially as cold builds (19 controls × 3 method-filtered phases × 14 minutes). That campaign is over 30 minutes. R1 requires a Debug task with timing evidence before Mutation runs it. This plan does not file that card. Batch only if binding shows the controls touch different files and methods. Most controls share `OidcActivation.cs` or the store, so the estimate assumes no batching.

## Verification design

CARD-2188 point 4, S2, at base `c9089224cf46eb96d91ed902000a761e8b54ff66`. S1's plan already holds the JWT, PKCE, and discovery witnesses. This section adds the four boundaries S2 owns. Authentication bypass, takeover, unsafe outbound requests, and credential exposure are blockers under the [threat model](../../project-context.md#threat-model-operator-decision-2026-11-29). Read-side visibility between authenticated colleagues is advisory.

TestDesign is folded into this plan. Code executes the closed table below. A separate test-design stage is not required for S2.

### Proves it works now

V-1 through V-19 are the security checklist, in that order. The red-witness table is the same order. Each refusal asserts the first failing assertion named there and then the rest of the row in the security checklist. The fake resolver and the recording handler are the only I/O. A send count of 0 means the inner handler's `SendAsync` was not entered.

### Guards the regression

- R-1 (V-19). `Mode=Oidc` still fails real `Problem()`. None and GitHub are not edited.
- R-2 (V-1, V-2, V-3, V-17). Empty authority, a missing issuer, a failed audience result, and a foreign issuer do not produce a session.
- R-3 (V-4, V-5, V-6, V-7, V-8). Replay, the overlapping pair, restart, the GitHub purpose, and the 10-minute lifetime. Cookie deletion is not the proof.
- R-4 (V-9, V-10, V-11, V-12). Private, link-local, a mixed DNS answer, and the loopback exception. S1's redirect tests stay the redirect proof.
- R-5 (V-13, V-14, V-15, V-16, V-18). A binding is issuer and subject. Email and a shared login claim do not link. Trust defaults off.

### Guard inventory and positive controls

Each row is one guard and one positive control. The witness is the exact method. After Code, bind the control to the source SHA and the executed method. An equivalent mutant, a missing method, a compile error, or zero executed tests leaves the guard unverified. Code runs the ordinary rows only. Mutation runs after land, one method at a time, with filter `/*/*/OidcActivationBoundaryTests/ExactMethod`, Min 1. Baseline green, then the intended assertion red, restore, then green.

| Guard | PC | Compiling defect | Witness and required red oracle |
|---|---|---|---|
| G-1 D-7 empty authority does not resolve | PC-1 | Call the resolver before the authority check | V-1 `resolverCalls` is not 0. |
| G-2 D-9 missing issuer is not a session | PC-2 | Treat a blank issuer as the configured authority | V-2 principal is not null. |
| G-3 D-9 audience failure is not a session | PC-3 | Build a principal from a failed result | V-3 principal is not null. |
| G-4 D-3 replay is refused | PC-4 | Return true when the hash is already in the file | V-4 second consume is not false. |
| G-5 D-3 one winner of the race | PC-5 | Drop the lock around the absent-check and the append | V-5 both callers are true. |
| G-6 D-3 restart keeps the hash | PC-6 | Keep the hashes in a field and not in the file | V-6 the new store returns true. |
| G-7 D-4 GitHub purpose does not open | PC-7 | Unprotect with the GitHub purpose accepted | V-7 unprotect is not null. |
| G-8 D-4 ten-minute envelope | PC-8 | Pass a one-day lifetime | V-8 lifetime is not 10 minutes. |
| G-9 D-7 private addresses | PC-9 | Treat `10.0.0.0/8` as public | V-9 send count is not 0. |
| G-10 D-7 link-local | PC-10 | Treat `169.254.0.0/16` as public | V-10 send count is not 0. |
| G-11 D-7 one bad answer refuses the set | PC-11 | Allow the set when the first answer is public | V-11 send count is not 0. |
| G-12 D-7 loopback only for a loopback host | PC-12 | Refuse `127.0.0.1` as a host | V-12 loopback send count is not 1. |
| G-13 D-5 binding login wins | PC-13 | Return the raw claim | V-13 login is not `octocat`. |
| G-14 D-5 issuer is part of the key | PC-14 | Match on subject only | V-14 the other issuer gets a login. |
| G-15 D-5 subject is part of the key | PC-15 | Match on the login claim | V-15 the other subject gets a login. |
| G-16 D-5 email is not a key | PC-16 | Match a binding by email | V-16 email arm is not null. |
| G-17 D-9 configured issuer only | PC-17 | Skip the issuer comparison | V-17 foreign issuer returns a principal. |
| G-18 D-5 trust defaults off | PC-18 | Default `TrustLoginClaim` to true | V-18 unbound subject gets a login. |
| G-19 D-1 mode stays unknown | PC-19 | Add `Oidc` to `IsKnown` | V-19 `Problem()` no longer contains the refusal sentence. |

19 guards, 19 controls, no duplicate witness. The filter for a control is `/*/*/OidcActivationBoundaryTests/ExactMethod` with that method's name. V-12 and V-19 are green on the red commit. Their controls are the mutants above, not the red commit.

### Out of scope

S3's host, browser cookie, gate, logout, UI, and docs. Userinfo. Refresh tokens. `offline_access`. A second cookie. Editing the mapper. Any change that makes `Mode=Oidc` boot.

### What stays disabled

- `ReviewAuthModes.IsKnown` does not accept `Oidc`. `Problem()` keeps the sentence at line 116. Default `Mode` stays `None`.
- `TrustLoginClaim` defaults false. `OidcBindings` defaults empty.
- The gate, the viewer header, the status DTO, and the user menu are unchanged. A header still authenticates only while mode is not GitHub, which is today's rule.
- No DI registration, so a running server has no new caller of the client, the store, or the policy.
- No userinfo call, no stored refresh token, no `offline_access`, no identity-provider logout redirect.
- The S1 client still returns the mapped login claim. S2 does not turn that claim into a grant.

### Checkpoints

Closed ordinary scope for S2. On CP-1 confirm all 17 named failures by assertion, including V-1's `resolverCalls` of 0 against an actual 1. The tool can return exit 1 for the intentional red row. On CP-2 all 19 pass. One isolated build per row. Both rows are Windows-neutral. The class is new.

Run `dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-13-card-2188-generic-oidc-s2-plan.md --after S2-red --expected-source-sha <committed-HEAD>` and repeat with `--after S2` on the committed fix. Use head mode and the tool's own build slot. Await completion on exit 75, and report an exit 4 as an unavailable slot. Retain each row's fresh TRX, receipt, and unedited CHECKPOINT line.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes |
|---|---|---|---|---|---|---|---:|---:|
| CP-1 | S2-red | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2188-oidc-s2-red/` | oidc-s2-red | `/*/*/OidcActivationBoundaryTests/*` | V-1–V-19, R-1–R-5 | 19 executed, 2 passed, 17 intentional assertion failures, 0 skipped, row exit 1 | 19 | 14 |
| CP-2 | S2 | `tests/Antiphon.Server.ReviewWeb.Tests -> bin-c2188-oidc-s2/` | oidc-s2-green | `/*/*/OidcActivationBoundaryTests/*` | V-1–V-19, R-1–R-5 | 19 executed, 19 passed, 0 failed/skipped, row exit 0 | 19 | 14 |

## Restart and migration

S2 has no migration and no `Down`. A running server does not need a restart for S2, because `Mode=Oidc` still fails `Problem()` and the new types are not registered. S3 is configuration plus the gate. Activating it needs a process restart. Still no migration. The consumption file appears only after a real OIDC callback, which S2 cannot reach.
