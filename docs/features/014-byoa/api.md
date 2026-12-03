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
| Header | `X-Antiphon-Api-Key: byoa_<43 base64url characters>` |
| Acts as | the review viewer who made the key: their login, identity and the repositories they could reach then |
| Scopes | checked per request against [the route table](#which-scope-each-route-needs); a route no row names is refused |
| Rate limit | the key's `rateLimitPerMinute`, one-minute windows, per server process |
| Audit | every request (allowed or refused for scope or rate) is a `ByoaKeyRequests` row; the key's `lastUsedAt` and `requestCount` move |

| Status | `code` | When |
|---|---|---|
| 401 | `byoa_key_invalid` | the header is not a key, there is more than one, or no key matches |
| 401 | `byoa_key_revoked` | the key was revoked |
| 401 | `byoa_key_expired` | the key's `expiresAt` has passed |
| 401 | `byoa_key_issuer_mismatch` | GitHub sign-in is on and the key was made under another issuer, or before sign-in was on |
| 403 | `byoa_scope_required` | the route needs a scope the key does not hold (the detail names both) |
| 403 | `byoa_route_not_allowed` | the route is never open to keys, or no row names it |
| 429 | `byoa_rate_limited` | over the key's limit; `Retry-After` says how many seconds to wait |

A bad key is always refused, even on a route that needs no sign-in: a request never falls back to the
default or header viewer because its key failed.

## Routes

| Method | Route | Request | Response |
|---|---|---|---|
| GET | `/api/byoa` | — | `ByoaIndexDto` |
| GET | `/api/byoa/guides/{area}` | `?baseUrl=` | `text/markdown; charset=utf-8` |
| GET | `/api/byoa/scopes` | — | `ByoaScopeDto[]` |
| GET | `/api/byoa/auth` | — | `ByoaAuthModeDto` |
| GET | `/api/byoa/me` | — | `ByoaWhoAmIDto` |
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
`rate_limited`), `reviewRunId` (set for `/api/review-runs/{id}/...`), `at`, `durationMs`.

### `ByoaAuthModeDto`

| Field | Notes |
|---|---|
| `mode` | `direct`, `sign-in` (GitHub sign-in) or `header-identity` (a trusted gateway names the viewer, GitHub #96). `Byoa:Gateway:Mode` overrides detection. |
| `keysReachApp` | False only for `header-identity` without `Byoa:Gateway:PassesApiKeyHeader`. |
| `deviceFlowCommand` | `Byoa:Gateway:DeviceFlowCommand` when keys do not reach the app; otherwise null. |
| `keyHeader`, `keyEnvironmentVariable` | `X-Antiphon-Api-Key`, `ANTIPHON_API_KEY` |
| `tokenHeader`, `tokenEnvironmentVariable` | `Byoa:Gateway:TokenHeader` (default `Authorization`), `ANTIPHON_TOKEN` |
| `baseUrl` | `Review:PublicBaseUrl`, or null |
| `viewerLogin`, `keyAuthenticated` | who is asking, and whether they used a key |

### `ByoaWhoAmIDto`

`login`, `displayName`, and for a key-authenticated caller `keyId`, `keyName`, `scopes`, `expiresAt`,
`rateLimitPerMinute` (all null or empty otherwise).

## Which scope each route needs

The table is `ByoaRouteScopes.Rules`; `GET /api/byoa/scopes` lists it per scope. In short:

| Scope | Opens |
|---|---|
| (any key) | `GET /api/version`, `GET /api/byoa`, `/api/byoa/guides/*`, `/api/byoa/scopes`, `/api/byoa/auth`, `/api/byoa/me`, and paths outside `/api` and `/hubs` |
| `reviews.read` | `GET` on `/api/review-runs/**`, `/api/review-queue`, `/api/review-me`, `/api/review-workflows/**`, `/api/review-triggers`, `/api/review-sources/**`, `/api/review-polling`, `/api/byoa/activity` |
| `reviews.dryrun` | `POST /api/review-runs` with `"dryRun": true`, `POST /api/review-runs/resolve`, `POST /api/review-runs/{id}/publish-dry-run`, `POST /api/review-workflows/validate` |
| `reviews.write` | `POST /api/review-runs` (not a dry run), `.../refresh`, `/reconcile`, `/close`, `/rounds`, `/responses`, `POST /api/review-findings/{id}/responses`, `POST /api/review-gates/{id}/assign`, `/pass`, `POST /api/review-workflows/revisions` |
| `reviews.approve` | `POST /api/review-gates/{id}/decision` |
| `experiments.read` | `GET /api/review-evals/**` |
| `experiments.run` | `POST /api/review-evals/runs` |
| `experiments.write` | `POST /api/review-evals/suites/{suite}/import` |
| `cards.read` | `GET` on `/api/cards/**`, `/api/boards/**`, `/api/projects/**` |
| `cards.write` | card edits, moves, comments, discussion, archive, reopen, relationships; `POST /api/boards/{id}/cards`, `/card-order` |
| `agents.read` | `GET` on `/api/agents/**`, `/api/agent-tasks/**`, `/api/sessions/**` |
| `agents.write` | start, stop and queue agents; `POST /api/agent-tasks`, `/reply`, `/continue`, `/cancel`, `/retry`, `/read`; session `/messages` and `/input`; `POST /api/cards/{id}/spawn`, `/pr`, `/diagnose` |
| never | `/api/byoa/keys/**`, `/api/api-keys/**`, `/api/delegation-capabilities/**`, `/api/review-auth/**`, `/api/settings/**`, `/api/agent-tui/**`, `/api/operator/**`, `/hubs/**`, and every `/api` route no row names |

Implications: `.write` grants `.read` (and `reviews.write` grants `reviews.dryrun`); `.dryrun`, `.run` and
`.approve` grant `.read`. Nothing else is implied, and there is no global wildcard.
