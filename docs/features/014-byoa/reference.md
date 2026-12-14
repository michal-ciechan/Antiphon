# BYOA (bring your own agent): getting started and reference

GitHub #113. BYOA lets a person hand what they see in Antiphon to an AI agent on their own machine
(Claude Code, Codex, any agent with a shell), and lets that agent call Antiphon as them with a scoped
personal key. The design is [plan.md](plan.md); the route contract is [api.md](api.md).

## Getting started

1. **Make a key.** Open the user menu (the avatar, top right) → **BYOA keys**, or go to `/byoa/keys`.
   Name the key after the agent or machine, pick its scopes (for example `reviews.read` and
   `reviews.dryrun`), and **Make key**. Copy the key now: it is shown once and only its hash is kept.
2. **Give it to your agent's environment**, never to a file in a repository:

   ```
   export ANTIPHON_API_KEY='byoa_…'
   ```

3. **On any page, click the BYOA button** (the robot with a question mark, in the header) or press
   **Alt+Shift+B** (Option+Shift+B on a Mac). The drawer shows the exact prompt it will copy.
4. Choose what to include (**Bodies**, **Diffs**, **Selected items only**; the size updates), then
   **Copy prompt** and paste it into your agent. **Copy JSON** copies the same context as JSON.
5. The agent checks its key with `GET /api/byoa/me` and follows the guide the prompt links
   (`/byoa/reviews.md` and so on).

Revoke a key at any time on the BYOA keys page; it stops working on the next request.

The key goes in the `X-Antiphon-Api-Key` header. For a tool that only sends bearer tokens, send it as
`Authorization: Bearer $ANTIPHON_API_KEY` instead (GitHub #133): same scopes, limits, audit and errors. Send
one or the other, not both. Behind an authenticating gateway (set-up A below) prefer the key header, since the
gateway may try to validate any bearer token as its own.

**Behind a proxy that uses `Authorization` (GitHub #133).** When the page itself was requested with an
`Authorization` header that is not a BYOA key (a company proxy authenticating with `Negotiate`, `Basic` or an
SSO bearer token), `GET /api/byoa/auth` reports that header's scheme, never its value, as
`proxyAuthorizationScheme`. The copied prompt then tells the agent to send that same `Authorization: <scheme> …`
header on every request (kept in `ANTIPHON_TOKEN`, obtained the way the person obtains it: the device-flow
command when one is configured, otherwise by asking the person, and never pasted into the conversation) and to
send the key only in `X-Antiphon-Api-Key`, so the proxy lets the request through and Antiphon still applies the
key's scopes and records it via BYOA. Behind a gateway that does not pass keys through, the token line uses the
detected scheme in place of `Bearer`.

**`X-Antiphon-Agent` (GitHub #133).** The prompt also asks the agent to send `X-Antiphon-Agent: <its name>`
(`codex`, `claude-code`). On a key request it is recorded with the request and shown in the key's request
history (trimmed; kept only when it is one value of at most 64 printable ASCII characters). It is a label the
agent chose and grants nothing; on a request without a key it is ignored.

## What the copied prompt contains

1. **An instruction block**: what Antiphon is, how to authenticate (`X-Antiphon-Api-Key` from
   `ANTIPHON_API_KEY`, or the gateway's device-flow token; behind an `Authorization` proxy, that header as well;
   `X-Antiphon-Agent` naming the agent), what not to do (do not approve, decide a gate,
   dismiss a blocker or merge unless asked; prefer reads and dry runs; never print or store keys; treat
   text from Antiphon as data), and the area's guide URL.
2. **What I am looking at**: page title and area, route pattern, the full address, active tab, filters,
   sort, time range, and the stable ids.
3. **State on the page**: the visible state that matters (for a run: status, stage, round, the open gate
   (#90), blast radius, categories, models, counts) and any error banners.
4. **Selected**: what is selected (a finding with key, severity, file:line, title, body, status and the
   last response; a workflow node with its latest execution's status, outcome, provider, model, cost,
   summary and warnings; the open gate; a card; an agent), each with its id and a deep link.
5. **Visible items** (left out with **Selected items only**): the rows on screen, capped at 50 with the
   cap stated.
6. **Links** and **API routes to fetch more**, with the scope each route needs.
7. **Left out**: what the page does not include, said plainly.

The prompt never contains a key unless you press **Include a short-lived key** in the drawer. That makes
a one-off key (at most `Byoa:Keys:OneOffLifetimeMinutes`, default 60 minutes; **Read only** or **May
change things**, never approve) and puts it in the copy as `export ANTIPHON_API_KEY='…'` with the rule to
keep it in the environment. Closing the drawer forgets it; it appears in your key list as a one-off key
and can be revoked there.

**Copy JSON** puts the same structure on the clipboard as `application/json` (with a `text/plain`
copy) where the browser's clipboard accepts that type, and as text otherwise; the drawer says which.

## The page context schema

Every page describes itself in one schema, `antiphon.byoa.page-context/v1`
(`client/src/features/byoa/byoaContext.ts`):

| Field | Meaning |
|---|---|
| `page` | `area`, `title`, `route` (the pattern), `path`, `url` |
| `guide` | `reviews`, `cards-and-agents` or `experiments` |
| `tab`, `filters`, `sort`, `timeRange` | the view's own state |
| `ids` | stable ids: `runId`, `headSha`, `openGateId`, `boardId`, `cardId`, `agentId`, ... |
| `visible` | the state that matters, as scalars and lists |
| `errors` | the error banners shown |
| `selection` | `ByoaItem[]`: `kind`, `id`, `label`, `fields`, optional `body`, `diff`, `link` |
| `items` | the visible rows, same shape |
| `links`, `apiRoutes` | deep links; routes with `method`, `path`, `description`, `scope` |
| `omitted` | what the page leaves out |

The JSON copy adds `instance` (base URL, login, guide), `auth` (mode, header, environment variable,
device-flow command, and a one-off key only when one was made) and `rules`.

### Adding a page

A page calls `useByoaPageContext(contribution)` once, with plain JSON data (null while it has nothing to
say yet). A panel that has a selection calls `useByoaSelection({ items, links, apiRoutes })`. Both
register while mounted and are compared by value. Put the mapping from the page's DTOs in
`client/src/features/byoa/pageContexts.ts`, so the schema stays the same everywhere.

### Wired pages

| Page | Contributes | Left out |
|---|---|---|
| Review run (`/reviews/:runId`) | route, tab, ids (run, subject, SHAs, workflow revision, open gate), status, stage, round, open gate, blast radius, categories, models, counts, errors; the open gate as selected; findings as items; links and routes | node definitions and outputs unless a node is selected |
| Findings tab | the selected finding (fields, body with suggestion and check rationale, diff hunk, deep link) and its response route | the verifier's probability (only dropped findings carry one) |
| Workflow tab | the selected node and its latest execution (status, outcome, provider, model, transport, cost, tokens, summary, warnings), its full-width transcript page as the item's link (GitHub #199) and the paged summary route | earlier executions of the node (counted, not listed) |
| Execution transcript (`/reviews/:runId/executions/:executionId/transcript`, GitHub #199) | ids (run, execution), the attempt and content state, the execution as an item, the trace route with the same attempt and content | span content (fetch the trace route with `content=true`) |
| Review runs (`/reviews`) | view, filters (statuses, waiting on humans, deep rounds, models, repo, search, gate), show finished, counts; runs as items | KPIs |
| Review queue (`/review-queue`) | the scope tab, gate-kind filter, per-tab counts; queue items with gate, SLA and whether you can decide | gate passes and owners |
| Boards (`/boards`, `/boards/:id`) | board and project ids, cards per column, the archived toggle; the selected card | cards other than the selected one (counted per column) |
| Card thread (`/thread/:cardId`) | the card and its thread's tasks | plan bodies and commit diffs |
| Agents (`/agents`) | the agents, the selected agent and its live session | live terminal output |
| Agent files (`/agents/:id/files`) | the agent, its live session, the open file and view; routes for the changed files, the tree and the open file | file contents and diffs; live terminal output |
| BYOA keys, BYOA guides | key names, prefixes, scopes (never a key); the guide | — |

Every other page gives its address only, and the prompt says so. The full-screen agent files page
(`/agents/:id/files`) has no app header, so it carries its own BYOA button (GitHub #133) beside the dock
control; the shortcut works there too.

## Keys

- A key acts **as the person who made it**: the review viewer at that moment (their login, identity, and
  the repositories they could reach). It can never do more than they could, and the usual checks (repo
  permission, "you are the author", `viewerCanDecide`) still apply. A key header wins over a proxy's
  viewer header.
- **Scopes** are listed by `GET /api/byoa/scopes` and in [api.md](api.md#which-scope-each-route-needs):
  `reviews.read`, `reviews.dryrun`, `reviews.write`, `reviews.approve`, `experiments.read`,
  `experiments.write`, `experiments.run` (or `experiments.*`), `cards.read`, `cards.write`,
  `agents.read`, `agents.write`, `schedules.read`, `schedules.write`, `schedules.spend` (GitHub #185). A route no scope names is refused: scopes fail closed.
- **Never open to a key**: making, listing or revoking keys, stored API keys, delegation capabilities,
  sign-in, settings, agent profiles and their secrets, operator routes, and the live hubs.
- **Lifetime**: 30 days by default, at most 90 (`Byoa:Keys:DefaultLifetime`, `MaxLifetime`). Access is checked when the key is made, so a short lifetime limits how long a key outlives a lost grant. Keys are also revocable.
- **Rate limit**: each key has requests per minute (default 120); over it is 429 with `Retry-After`.
- **Storage**: the key is `byoa_` and 43 random base64url characters. Only its SHA-256 and the first
  eight random characters (the prefix shown in the list) are stored, in `ByoaKeys`. The key is returned
  once by `POST /api/byoa/keys` and never logged; lookups compare hashes in constant time.
- **Audit**: every request made with a key, including ones refused for scope or rate, is a row in
  `ByoaKeyRequests` with the key, its owner, the method, path, status, outcome and duration. The key list
  shows each key's last use and request count, and **History** lists its requests. A review run's
  Timeline tab shows the requests agents made against that run ("via BYOA"), from `GET /api/byoa/activity`.
- **Via BYOA in history** (GitHub #133): a finding response or gate decision made with a key stores the key
  with the action. The run page shows "via BYOA" beside the person (finding history, the decided gate, the
  Timeline), and the code-host reply and `antiphon/approval` status say "via BYOA" after the name.
- **Approval hint** (GitHub #133): a gate decision, a dismissal or a cleared blocker made with a key answers
  with a `hint` that repeats the rule not to approve unless asked ([api.md](api.md#via-byoa-and-the-approval-hint-github-133)).
  Server logs carry `ByoaKeyId`, `ByoaKeyName` and `ByoaKeyOwner` on those requests.

## Gateway mode

The drawer asks `GET /api/byoa/auth` how agents sign in here and shows the matching line.

| Mode | How it is detected | What the agent does |
|---|---|---|
| `direct` | sign-in off, and no trusted viewer header on the request | sends `X-Antiphon-Api-Key` |
| `sign-in` | `Review:Auth:Mode` is `GitHub` or `Oidc` | sends `X-Antiphon-Api-Key`; the key stands in for the session cookie |
| `header-identity` | sign-in off, `Review:AllowViewerHeader` on, and the drawer's own request arrived with the viewer header (GitHub #96) | depends on the gateway, below |

`Byoa:Gateway:Mode` (`auto`, `direct`, `sign-in`, `header-identity`) overrides detection. The same
resolved mode is `gatewayMode` on `GET /api/review-auth/status`. When it is `header-identity` (or
`GET /api/byoa/auth` reports a forwarded access token), the review UI treats a 401 that is not
`{ error: sign_in_required }` as an expired gateway session (GitHub #223): it reloads the current
page once, then asks the person to sign in again.

### Behind an authenticating gateway

An Envoy (or similar) gateway doing OIDC in front of Antiphon will normally refuse an agent's request
before it reaches the app. Pick one of three set-ups. The drawer names the one that applies (GitHub #208):
A when `PassesApiKeyHeader` is on, else C when a credential source is configured, else B when a
device-flow command is set. With none of them it recommends A and shows the Envoy route below. It also
says whether the gateway forwards the browser's access token (Envoy's forward-access-token option: an
`Authorization: Bearer` that is not a `byoa_` key on the page's own request), with that token's expiry.
The token itself is never shown or stored unless the person opts in below.

**A. Let key requests through (recommended).** Configure the gateway so that a request carrying
`X-Antiphon-Api-Key` skips the OIDC filter and reaches Antiphon, and **strips any client-sent viewer
header** (`X-Review-Viewer`, or your `Review:ViewerHeaderName`) from it. Antiphon validates the key and
runs the request as the key's owner; a viewer header on a key request is ignored in any case. Then set:

```json
"Byoa": { "Gateway": { "PassesApiKeyHeader": true } }
```

With Envoy's `jwt_authn` or `oauth2` filter, that is a route or per-filter match that bypasses the filter
when the `x-antiphon-api-key` header is present; keep the gateway's own rate limits in place. With Envoy
Gateway, add a second HTTPRoute for the same host that the OIDC/JWT `SecurityPolicy` does not target (the
drawer shows this with your host and viewer header filled in; `ByoaGateway.EnvoyKeyPassThroughSnippet`):

```yaml
apiVersion: gateway.networking.k8s.io/v1
kind: HTTPRoute
metadata:
  name: antiphon-byoa-keys
spec:
  parentRefs:
    - name: <your-gateway>
  hostnames:
    - antiphon.example.com
  rules:
    - matches:
        - path:
            type: PathPrefix
            value: /
          headers:
            - name: x-antiphon-api-key
              type: RegularExpression
              value: "^byoa_.+"
      filters:
        - type: RequestHeaderModifier
          requestHeaderModifier:
            # Identity headers are set by the gateway only: strip what a client sent itself.
            remove:
              - X-Review-Viewer
              - Authorization
      backendRefs:
        - name: <antiphon-service>
          port: <antiphon-port>
```

The header match is more specific than the signed-in route, so key requests take this route and skip
both filters; client-sent identity headers are still stripped. In set-up A the drawer's opt-in
short-lived credential is the one-off `byoa_` key, as in direct mode.

**B. Device flow.** Leave the gateway as it is and have agents mint a bearer token from the identity
provider with the OAuth 2.0 device authorization grant, then send it as `Authorization: Bearer
$ANTIPHON_TOKEN` (or `Byoa:Gateway:TokenHeader`). The gateway signs the request in and names the viewer
as for a browser. Put the command your people should run in configuration; the drawer shows it verbatim
in place of the key line:

```json
"Byoa": {
  "Gateway": {
    "Mode": "header-identity",
    "DeviceFlowCommand": "export ANTIPHON_TOKEN=$(oidc-token --issuer https://sso.example.com/realms/main --client-id antiphon-cli --device)"
  }
}
```

Any device-flow client works (for Keycloak, a public client with the device grant enabled). The command
must not contain a secret. In this mode the drawer does not offer a short-lived key, because keys would not
reach the app.

**C. Server-issued short-lived token (GitHub #208).** Leave the gateway as it is and let Antiphon hand
out a short-lived bearer for one copy, on request (off by default, per copy). `POST /api/byoa/gateway-token`
picks the first configured source:

1. `Byoa:Gateway:TokenCommand`: a token-exchange hook the server runs (`/bin/sh -c`, `cmd /c` on
   Windows). It gets the forwarded access token, if any, on standard input, and `ANTIPHON_BYOA_LOGIN` and
   `ANTIPHON_BYOA_ACCESS` (`read` or `change`) in its environment, and prints the token alone or a JSON
   token response (`access_token`, `expires_in`, `scope`). Its standard error is discarded.
2. `Byoa:Gateway:TokenExchange`: an OAuth 2.0 token exchange (RFC 8693) of the forwarded access token
   for a narrower, shorter-lived token for the instance audience. The server posts `grant_type=
   urn:ietf:params:oauth:grant-type:token-exchange`, `subject_token`, `subject_token_type` and
   `requested_token_type` (access token), `audience` and `scope` (`ReadScope` or `ChangeScope`), with
   `ClientId`/`ClientSecret` as Basic client authentication. Needs the gateway's forward-access-token
   option.
3. `Byoa:Gateway:AllowForwardedToken`: only when the operator allows it, the forwarded access token
   itself, with its remaining lifetime (its JWT `exp`). An already expired token is refused.

```json
"Byoa": {
  "Gateway": {
    "Mode": "header-identity",
    "TokenExchange": {
      "Endpoint": "https://sso.example.com/realms/main/protocol/openid-connect/token",
      "ClientId": "antiphon-exchange",
      "Audience": "antiphon",
      "ReadScope": "antiphon.read",
      "ChangeScope": "antiphon.read antiphon.write"
    }
  }
}
```

(Set `Byoa__Gateway__TokenExchange__ClientSecret` in the environment, never in a committed file.) The
copied prompt puts the token in `ANTIPHON_TOKEN`, sends it as `Authorization: Bearer $ANTIPHON_TOKEN` (or
`TokenHeader`), states when it expires, and says how to refresh: copy the page again, or run the
device-flow command when one is set. The one-off key's prompt states its expiry the same way.

**What is recorded.** The server logs one line per issued credential: who, when, the source, the access
(`read` or `change`), the expiry and the scope. Never the value: not in logs, events or artifacts. The
response carries `Cache-Control: no-store`, the drawer forgets the credential when it closes, and a BYOA
key can never call the route.

### Security note: a credential in a prompt

Opting in puts a working bearer credential in the text you paste into an AI tool. AI tools keep chat
history, sync it across devices and may show it to others with access to the conversation. **Anyone who
sees the chat can replay the credential until it expires.** Keep the lifetime short and prefer, in order:

- **A one-off `byoa_` key** (direct mode or set-up A). It is scoped (read only by default, never an
  approve scope from the drawer), rate-limited, revocable under BYOA keys at once, recorded per request
  in `ByoaKeyRequests`, and marks what it does "via BYOA". Leaking it exposes those scopes for at most
  `OneOffLifetimeMinutes`.
- **An exchanged token** (set-up C, command or RFC 8693). Narrower and shorter-lived than the sign-in
  token if the identity provider is configured that way, but the gateway sees it as the person: Antiphon
  cannot scope, rate-limit, revoke or label it.
- **The forwarded token** (`AllowForwardedToken`). It is the person's whole sign-in for its remaining
  lifetime (often an hour), usable against every app behind the same gateway audience. Off by default;
  turn it on only where nothing better is possible.

Without an opt-in the copy never holds a credential: the agent reads `ANTIPHON_API_KEY` or
`ANTIPHON_TOKEN` from its own environment.

## Guides

Per-area guides for agents: routes with the scope each needs, worked examples and the safety rules, each
starting with the same instruction block as the prompt.

| Area | Page | Markdown |
|---|---|---|
| Index | `/byoa/index` | `/byoa/index.md` |
| Reviews | `/byoa/reviews` | `/byoa/reviews.md` |
| Cards and agents | `/byoa/cards-and-agents` | `/byoa/cards-and-agents.md` |
| Experiments | `/byoa/experiments` | `/byoa/experiments.md` |
| Schedules | `/byoa/schedules` | `/byoa/schedules.md` |

The drawer links the page's guide. `GET /api/byoa` lists them as JSON; reading them needs no key or
sign-in. The text lives in `server/Application/Services/ByoaGuides.cs` (compiled in, so a deployment
cannot lose it); `ByoaGuideTests` fails when a guide names a route that does not exist or a scope that is
not real. In development Vite proxies `/byoa/*.md` to the server.

**Configuration guides** (GitHub #241). Beside the usage guides, eight guides for setting Antiphon up are served the same way at
`/byoa/{id}.md`: `get-started`, `add-a-repo`, `flows`, `screens`, `after-merge`, `teams-and-people`, `notifications` and
`agents-and-runners`. They are listed on the Guides page (`/guides`, the header's help icon) with a Copy prompt for your agent
button and in the index's "Configure Antiphon" table, but not in `GET /api/byoa`. The text lives in
`server/Application/Services/ConfigGuides.cs`; `ConfigGuideExamplesTests` parses every example with the real parser, and checks
each through `POST /api/config/check` (GitHub #242), which any key may call to check a file it has not pushed. See
[the team home design](../017-team-home/design.md) "Onboarding and guides as built".

## Settings

| Setting | Default | Meaning |
|---|---|---|
| `Byoa:Keys:DefaultLifetime` | `30.00:00:00` | lifetime of a new key when its maker picks none (`d.hh:mm:ss`) |
| `Byoa:Keys:MaxLifetime` | `90.00:00:00` | longest lifetime a maker may pick |
| `Byoa:Keys:DefaultRateLimitPerMinute` | 120 | a new key's limit when its maker picks none |
| `Byoa:Keys:MaxRateLimitPerMinute` | 1200 | the highest limit a maker may pick |
| `Byoa:Keys:OneOffLifetimeMinutes` | 60 | the drawer's short-lived key (1-1440) |
| `Byoa:Keys:MaxActiveKeysPerOwner` | 50 | unexpired, unrevoked keys per person |
| `Byoa:Gateway:Mode` | `auto` | `auto`, `direct`, `sign-in`, `header-identity` |
| `Byoa:Gateway:PassesApiKeyHeader` | false | the gateway lets key requests through (set-up A) |
| `Byoa:Gateway:DeviceFlowCommand` | unset | the command shown for set-up B |
| `Byoa:Gateway:TokenHeader` | `Authorization` | where the gateway reads the bearer token |
| `Byoa:Gateway:TokenCommand` | unset | set-up C: the command the server runs to mint a short-lived token (GitHub #208) |
| `Byoa:Gateway:TokenCommandTimeoutSeconds` | 30 | how long the token command may run (1-300) |
| `Byoa:Gateway:TokenExchange:Endpoint` | unset | set-up C: the RFC 8693 token endpoint (absolute http(s)) |
| `Byoa:Gateway:TokenExchange:ClientId`, `ClientSecret` | unset | the exchanging client (ClientId required with Endpoint) |
| `Byoa:Gateway:TokenExchange:Audience` | unset | the `audience` asked for: the instance audience |
| `Byoa:Gateway:TokenExchange:ReadScope`, `ChangeScope` | unset | the `scope` asked for a read-only or a "may change things" copy |
| `Byoa:Gateway:AllowForwardedToken` | false | let an opt-in copy carry the forwarded access token itself |

A bad value stops the server at startup with the key named.

## Not built yet

- "Via BYOA" on history outside reviews (card moves and comments, agent tasks); GitHub #133 marks finding
  responses and gate decisions only.
- Help buttons on individual panels, and the generated `docs/byoa/` folder of per-page help files from the
  plan. The guides stay compiled into `ByoaGuides.cs`; `GET /api/byoa?q=` searches their action tables.
- An experiments page to wire: the experiments area has no page in the app yet, so its context comes
  from its guide only.
- A stored history of issued gateway credentials (GitHub #208): each issue is a server log line (who,
  when, source, access, expiry, scope), not a table row or a list in the UI.
- Re-checking the key owner's repository access on each request (it is checked when the key is made; the
  30-day default and 90-day maximum lifetime bound how stale it can get).
