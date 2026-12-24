# BYOA (bring your own agent): API

GitHub #113. The routes behind the header's BYOA button, the BYOA keys page and the guides. The route map
for the whole server is [docs/antiphon-api.md](../../antiphon-api.md#byoa-bring-your-own-agent); this page
is the contract. How to use it is in the [reference](reference.md).

Server code: `server/Api/Endpoints/ByoaEndpoints.cs`, `server/Api/Byoa/`, `server/Api/Middleware/ByoaKeyMiddleware.cs`,
`server/Application/Services/ByoaKeyService.cs`, `server/Application/Core/ByoaScopes.cs` and `ByoaRouteScopes.cs`.
DTOs: `server/Application/Dtos/ByoaDtos.cs`.

## Authenticating with a key

| | |
|---|---|
| Header | `X-Antiphon-Api-Key: byoa_<43 base64url characters>`, or (GitHub #133) `Authorization: Bearer byoa_<...>`; not both |
| Acts as | the review viewer who made the key: their login, identity and the repositories they could reach then |
| Scopes | checked per request against [the route table](#which-scope-each-route-needs); a route no row names is refused |
| Rate limit | the key's `rateLimitPerMinute`, one-minute windows, per server process |
| Audit | every request (allowed or refused for scope or rate) is a `ByoaKeyRequests` row; the key's `lastUsedAt` and `requestCount` move |

| Status | `code` | When |
|---|---|---|
| 401 | `byoa_key_invalid` | the header is not a key, there is more than one, both headers carry one, or no key matches |
| 401 | `byoa_key_revoked` | the key was revoked |
| 401 | `byoa_key_expired` | the key's `expiresAt` has passed |
| 401 | `byoa_key_issuer_mismatch` | GitHub sign-in is on and the key was made under another issuer, or before sign-in was on |
| 403 | `byoa_scope_required` | the route needs a scope the key does not hold (the detail names both) |
| 403 | `byoa_route_not_allowed` | the route is never open to keys, or no row names it |
| 403 | `route_not_found` | no row names it and no such route exists (GitHub #180): the detail says `No API route {method} {path}`, `agentGuide` is `/api/byoa`; an unknown route under a row the key may call is the plain 404 `route_not_found` ([unknown routes](../../antiphon-api.md#unknown-routes)) |
| 429 | `byoa_rate_limited` | over the key's limit; `Retry-After` says how many seconds to wait |

A bad key is always refused, even on a route that needs no sign-in: a request never falls back to the
default or header viewer because its key failed. An `Authorization: Bearer` token that does not start
`byoa_` (an identity provider's token read by a gateway) is not a key and leaves the request alone; one that
starts `byoa_` but is not a valid key is 401 `byoa_key_invalid`.

**Behind a proxy that authenticates with `Authorization` (GitHub #133).** When a company proxy in front of
Antiphon authenticates every request with `Authorization` (`Negotiate`, `Basic`, an SSO `Bearer` token), the
agent sends that same header, obtained the way the person obtains it, and the key only in
`X-Antiphon-Api-Key`, never in `Authorization`. `GET /api/byoa/auth` reports the scheme of a non-key
`Authorization` header on the page's own request as `proxyAuthorizationScheme`, and the copied prompt then
says so. Only the scheme is reported; the credential never is.

**`X-Antiphon-Agent` (GitHub #133).** Optional. An agent names itself (`codex`, `claude-code`). On a key
request the value is recorded as the request's `agent` when it is one header value of at most 64 printable
ASCII characters after trimming; otherwise it is dropped. It is a label and grants nothing. On a request
without a key it is ignored.

### "Via BYOA" and the approval hint (GitHub #133)

- A finding response or a gate decision made with a key stores the key's id with the action. The run's
  DTOs show it as `FindingEventDto.viaByoa` and `ReviewGateDto.decidedViaByoa`; the run page shows "via BYOA"
  beside the person, and the code-host reply ("Alice via BYOA will fix this.") and the `antiphon/approval`
  status ("Approved by alice via BYOA") say so too. The actor is still the key's owner.
- `POST /api/review-gates/{id}/decision`, and a finding response with `Dismiss` or `NotABlocker`
  (single or in `POST /api/review-runs/{id}/responses`), made with a key answer with the usual body plus
  `hint` (string): *Done as the key's owner and recorded via BYOA. Do not approve, decide a gate, dismiss a
  blocker or merge unless the person asked for that action or gave you standing permission for it. When
  unsure, say what you would approve and why, and wait.* A request without a key gets no `hint`.

## Routes

| Method | Route | Request | Response |
|---|---|---|---|
| GET | `/api/byoa` | `?q=` (optional) | `ByoaIndexDto` |
| GET | `/api/byoa/guides/{area}` | `?baseUrl=` | `text/markdown; charset=utf-8` |
| GET | `/api/byoa/scopes` | — | `ByoaScopeDto[]` |
| GET | `/api/byoa/auth` | — | `ByoaAuthModeDto` |
| GET | `/api/byoa/me` | — | `ByoaWhoAmIDto` |
| POST | `/api/byoa/gateway-token` | `CreateByoaGatewayCredentialRequest` | `ByoaGatewayCredentialDto` (GitHub #208) |
| GET | `/api/byoa/activity` | `?reviewRunId=` (required), `?limit=` (1-500, default 100) | `ByoaKeyRequestDto[]` |
| GET | `/api/byoa/keys` | — | `ByoaKeyDto[]` |
| POST | `/api/byoa/keys` | `CreateByoaKeyRequest` | 201 `ByoaKeyCreatedDto` |
| POST | `/api/byoa/keys/{id}/revoke` | — | `ByoaKeyDto` |
| GET | `/api/byoa/keys/{id}/requests` | `?limit=` (1-500, default 100) | `ByoaKeyRequestDto[]` |
| GET | `/byoa/{area}.md` | — | `text/markdown; charset=utf-8` |

- The `/api/byoa/keys` routes act on the signed-in viewer's own keys. Another person's key id is 404. A
  key-authenticated caller is refused (403 `byoa_route_not_allowed`): a key can never make, widen,
  list or revoke keys.
- `GET /api/byoa/activity` first reads the run as the viewer (`GET /api/review-runs/{id}` rules), so a run
  the viewer cannot see is 404.
- `GET /api/byoa`, `GET /api/byoa/guides/{area}` and `GET /byoa/{area}.md` carry no data and need no
  sign-in, also with GitHub sign-in on. An unknown area is 404.
- `?baseUrl=` on a guide is used only when it is an absolute `http`/`https` URL, and only its scheme, host
  and port are kept. Otherwise `{{BASE_URL}}` is `Review:PublicBaseUrl`, else the request's own address.
- `GET /api/byoa?q=<words>` (GitHub #133) searches the area guides' action tables: `query` echoes the words
  and `hits` lists every action whose guide title, action, request or scope contains all of them, ignoring
  case (`{ area, guideTitle, action, request, scope, markdownUrl }`, `request` with the address filled).
  Without `?q=`, `query` and `hits` are null. For example `?q=decide gate` finds
  `POST .../api/review-gates/{id}/decision` (`reviews.approve`).

- `POST /api/byoa/gateway-token` (GitHub #208) issues the drawer's opt-in short-lived credential behind a
  header-identity gateway that does not pass keys through (set-up C,
  [reference](reference.md#behind-an-authenticating-gateway)): from `Byoa:Gateway:TokenCommand`, else an
  RFC 8693 exchange of the forwarded access token (`Byoa:Gateway:TokenExchange`), else, only with
  `Byoa:Gateway:AllowForwardedToken`, the forwarded token itself. 409 `byoa_use_one_off_key` where keys
  reach the app (use `POST /api/byoa/keys` with `oneOff`), 409 `byoa_no_credential_source` when no source
  applies (none configured, or no forwarded token to exchange), 409 `byoa_credential_expired` for an
  already expired token, 503 `byoa_token_command_failed` / `byoa_token_exchange_failed` when the source
  fails (the message never carries a token). A key-authenticated caller is refused (403). The response is
  `Cache-Control: no-store`; the server logs who, when, source, access, expiry and scope, never the value.

### `CreateByoaGatewayCredentialRequest`

`access`: `read` (the default) or `change`. It picks `TokenExchange:ReadScope` or `ChangeScope` and is
passed to the token command as `ANTIPHON_BYOA_ACCESS`.

### `ByoaGatewayCredentialDto`

`source` (`token-command`, `token-exchange`, `forwarded-token`), `token` (shown this once), `header`
(`Byoa:Gateway:TokenHeader`), `scheme` (`Bearer`), `environmentVariable` (`ANTIPHON_TOKEN`), `expiresAt`
(null when unknown), `scope` (the issued or requested scope, or null), `access`, `issuedAt`.

### `CreateByoaKeyRequest`

| Field | Type | Notes |
|---|---|---|
| `name` | string | 1-100 characters. A one-off key without a name is named `one-off copy <time>`. |
| `scopes` | string[] | At least one. `area.*` expands to every scope of that area. An unknown scope is 422 `validation_failed` on `scopes`. |
| `expiresInMinutes` | int? | At least 1. Null takes `Byoa:Keys:DefaultLifetime` (unset: no expiry). |
| `neverExpires` | bool | Asks for no expiry. Refused (422) with `expiresInMinutes`, or when `Byoa:Keys:MaxLifetime` is set. |
| `rateLimitPerMinute` | int? | 1 to `Byoa:Keys:MaxRateLimitPerMinute`. Null takes `Byoa:Keys:DefaultRateLimitPerMinute`. |
| `oneOff` | bool | A short-lived key for one copied prompt; its lifetime is capped at `Byoa:Keys:OneOffLifetimeMinutes`. |

More than `Byoa:Keys:MaxActiveKeysPerOwner` unexpired, unrevoked keys is 409 `byoa_key_limit`.

### `ByoaKeyDto`

`id`, `name`, `prefix` (the first eight random characters; the key starts `byoa_<prefix>`), `scopes`,
`ownerLogin`, `ownerDisplayName`, `rateLimitPerMinute`, `oneOff`, `createdAt`, `expiresAt` (null: no
expiry), `revokedAt`, `lastUsedAt`, `requestCount`, `status` (`active`, `expired`, `revoked`). It never
carries the key or its hash.

### `ByoaKeyCreatedDto`

`key` (`ByoaKeyDto`), `secret` (the key; this response is the only place it appears), `environmentVariable`
(`ANTIPHON_API_KEY`), `header` (`X-Antiphon-Api-Key`).

### `ByoaKeyRequestDto`

`id`, `keyId`, `keyName`, `keyPrefix`, `ownerLogin`, `method`, `path` (no query string), `statusCode`,
`scope` (the scope the route needed; null for any-key routes), `outcome` (`allowed`, `scope_denied`,
`rate_limited`), `reviewRunId` (set for `/api/review-runs/{id}/...`), `at`, `durationMs`, `agent` (GitHub
#133: the request's `X-Antiphon-Agent`, sanitised; null when absent or refused).

### `ByoaAuthModeDto`

| Field | Notes |
|---|---|
| `mode` | `direct`, `sign-in` (GitHub sign-in) or `header-identity` (a trusted gateway names the viewer, GitHub #96). `Byoa:Gateway:Mode` overrides detection. |
| `keysReachApp` | False only for `header-identity` without `Byoa:Gateway:PassesApiKeyHeader`. |
| `deviceFlowCommand` | `Byoa:Gateway:DeviceFlowCommand` when keys do not reach the app or `proxyAuthorizationScheme` is set; otherwise null. |
| `keyHeader`, `keyEnvironmentVariable` | `X-Antiphon-Api-Key`, `ANTIPHON_API_KEY` |
| `tokenHeader`, `tokenEnvironmentVariable` | `Byoa:Gateway:TokenHeader` (default `Authorization`), `ANTIPHON_TOKEN` |
| `baseUrl` | `Review:PublicBaseUrl`, or null |
| `viewerLogin`, `keyAuthenticated` | who is asking, and whether they used a key |
| `proxyAuthorizationScheme` | GitHub #133: the scheme (first token: `Bearer`, `Negotiate`, `Basic`) of a non-key `Authorization` header on this request, such as a company proxy's; null when absent, when it carries a `byoa_` key, or when it is a lone token with no credential after it. Never the credential. |
| `forwardedAccessToken` | GitHub #208: in `header-identity` mode, whether the request carried a gateway-forwarded access token (a non-key `Authorization: Bearer`). Never the token. |
| `gatewaySetup` | GitHub #208: in `header-identity` mode, `A` (key pass-through), `C` (server-issued token), `B` (device flow), else null. |
| `credentialSource` | GitHub #208: what the drawer's opt-in credential would be: `one-off-key` where keys reach the app, else `token-command`, `token-exchange` or `forwarded-token`, or null when none is available. |
| `forwardedTokenExpiresAt` | GitHub #208: the forwarded token's JWT `exp`, when there is one. |
| `envoySnippet` | GitHub #208: in `header-identity` mode, the Envoy Gateway HTTPRoute for set-up A with this host and viewer header. |

### `ByoaWhoAmIDto`

`login`, `displayName`, and for a key-authenticated caller `keyId`, `keyName`, `scopes`, `expiresAt`,
`rateLimitPerMinute` (all null or empty otherwise).

## Which scope each route needs

The table is `ByoaRouteScopes.Rules`; `GET /api/byoa/scopes` lists it per scope. In short:

| Scope | Opens |
|---|---|
| (any key) | `GET /api/version`, `GET /api/byoa`, `/api/byoa/guides/*`, `/api/byoa/scopes`, `/api/byoa/auth`, `/api/byoa/me`, `POST /api/config/check` (GitHub #242: it reads only the posted text), and paths outside `/api` and `/hubs` |
| `reviews.read` | `GET` on `/api/review-runs/**`, `/api/review-queue`, `/api/review-me`, `/api/review-workflows/**`, `/api/review-triggers`, `/api/review-sources/**`, `/api/review-polling`, `/api/byoa/activity`; GitHub #242: the configuration guides' checks, `GET /api/flows`, `/api/environments`, `/api/screens`, `/api/scenarios` |
| `reviews.dryrun` | `POST /api/review-runs` with `"dryRun": true`, `POST /api/review-runs/resolve`, `POST /api/review-workflows/validate` |
| `reviews.write` | `POST /api/review-runs` (not a dry run), `POST /api/review-runs/{id}/publish-dry-run` (it posts to the code host; GitHub #144), `.../refresh`, `/reconcile`, `/close`, `/stop-round`, `/rounds`, `/responses`, `POST /api/review-findings/{id}/responses`, `POST /api/review-gates/{id}/assign`, `/pass`, `POST /api/review-workflows/revisions` |
| `reviews.approve` | `POST /api/review-gates/{id}/decision`, `/undo`; also `publish-dry-run?approve=true`, on top of `reviews.write` |
| `experiments.read` | `GET /api/review-evals/**`; `POST /api/review-evals/replay` and `POST /api/review-evals/compare-packs` (GitHub #167: they grade posted artifact bundles with no model call, dry run or stored row) |
| `experiments.run` | `POST /api/review-evals/runs` |
| `experiments.write` | `POST /api/review-evals/suites/{suite}/import`, `POST`/`PUT`/`DELETE` named variants, `POST /api/review-evals/imports` |
| `cards.read` | `GET` on `/api/cards/**`, `/api/boards/**`, `/api/projects/**` |
| `cards.write` | card edits, moves, comments, discussion, archive, reopen, relationships; `POST /api/boards/{id}/cards`, `/card-order` |
| `agents.read` | `GET` on `/api/agents/**`, `/api/agent-tasks/**`, `/api/sessions/**` |
| `agents.write` | start, stop and queue agents; `POST /api/agent-tasks`, `/reply`, `/continue`, `/cancel`, `/retry`, `/read`; session `/messages` and `/input`; `POST /api/cards/{id}/spawn`, `/pr`, `/diagnose` |
| `schedules.read` | `GET` on `/api/schedules/**` (list, one schedule with its fires, `/triggers`, `/{id}/preview`); `POST /api/schedules/preview` (GitHub #185) |
| `schedules.write` | `POST /api/schedules`, `PATCH`/`DELETE /api/schedules/{id}`, `POST /api/schedules/{id}/fire-now` for Prompt and Card schedules into the key owner's own agents and cards (a Card schedule also needs `cards.write`; anything else is 403 `schedule_target_forbidden`); Command schedules (GitHub #257) only for a key acting for an admin (else 403 `schedule_command_forbidden`), and `POST /api/schedules/{id}/fires/{n}/seen` |
| `schedules.spend` | the same for Delegate and ReviewRun schedules and card starts, which spend on each fire (with `acceptSpend`; `experiments.run` is accepted instead) |
| never | `/api/byoa/keys/**`, `/api/api-keys/**`, `/api/delegation-capabilities/**`, `/api/review-auth/**`, `/api/settings/**`, `/api/agent-tui/**`, `/api/operator/**`, `/hubs/**`, and every `/api` route no row names |

GitHub #145: `POST /api/review-runs/publish-dry-runs?preview=true` (list the unposted dry runs a bulk publish would post)
needs `reviews.read`; without `preview` it posts, so it needs `reviews.write`, and `reviews.approve` as well with `approve=true`.
`POST /api/review-runs/{id}/promote-dry-run` (make a dry run live) needs `reviews.write`, and `reviews.approve` as well with
`approve=true`.

Implications: `.write` grants `.read` (and `reviews.write` grants `reviews.dryrun`); `.dryrun`, `.run` and
`.approve` grant `.read`; `schedules.spend` grants `schedules.write` and `schedules.read`. Nothing else is implied, and there is no global wildcard.
