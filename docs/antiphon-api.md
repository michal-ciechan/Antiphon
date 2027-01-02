# The Antiphon HTTP API

Everything Antiphon's own UI does, it does over this API — and so can a script, a scheduled job,
or an agent. This document is the orientation and the map: the conventions every endpoint follows,
the complete route surface grouped by area, the real-time channel, and the front doors that already
wrap the common calls.

It is **not** a generated schema reference, and it deliberately does not restate every request DTO.
Where a body's exact shape matters, the DTO record in `server/Application/Dtos/` is the authority
and is named here.

## 0. Authentication

In the default `Review:Auth:Mode=None`, the review sign-in gate lets requests through and
`CurrentUserMiddleware` resolves `UserId` to the seeded admin
`a0000000-0000-0000-0000-000000000001`. `UserName` is `admin` unless this trusted-proxy
header path stamps the mapped login. In `GitHub` mode, the
`antiphon.review.session` cookie is required for `/api` and `/hubs` requests.
`/api/review-auth/*` and `/api/version` remain open. A request without a valid session returns
401 `{ error: "sign_in_required", title, signInUrl }` with `signInUrl` set to
`/api/review-auth/login`. A 401 that is not that JSON (an authenticating gateway in front of the
host, plain text `OAuth flow failed.`) is not Antiphon's sign-in. When this status route reports
`gatewayMode: header-identity`, the UI reloads the current page once so that gateway can sign the
browser in again (GitHub #223). [GitHub sign-in setup](features/012-review-engine/getting-started.md#71-signing-in-and-who-is-acting)

**BYOA keys (GitHub #113).** A request may instead carry a personal BYOA key in `X-Antiphon-Api-Key`,
or (GitHub #133) as `Authorization: Bearer byoa_...`; a bearer token that does not start `byoa_` is not a key.
It then runs as the key's owner, in every sign-in mode, limited to the key's scopes. A missing,
malformed, unknown, revoked or expired key is 401 (`byoa_key_*`) and never falls back to the default
viewer. A route the key's scopes do not open, or one never open to keys (keys, secrets, settings,
sign-in, `/hubs`), is 403 (`byoa_scope_required`, `byoa_route_not_allowed`). A route that does not
exist is still refused with 403, but with code `route_not_found` and the same body as the
[unknown-route 404](#unknown-routes) (GitHub #180). A key over its
per-minute limit is 429 `byoa_rate_limited` with `Retry-After`. Every request made with a key is
recorded against the key. The guide index `GET /api/byoa` and `GET /api/byoa/guides/{area}` stay
open in `GitHub` mode, like `/api/version`. See [BYOA](#byoa-bring-your-own-agent) below and the
[BYOA reference](features/014-byoa/reference.md).

Some endpoints are correspondingly powerful: `GET /api/filesystem/browse` enumerates arbitrary
directories on the host, and its own source comment says so — *"intended for the single-user
localhost dev tool only. If Antiphon ever becomes multi-user, gate this behind auth."*

**Do not expose this port beyond localhost or the operator's tailnet.** Operator-only surfaces
(runner force-release, the Hangfire dashboard) need the operator token whatever the client address:
every request reaches Kestrel as loopback (CARD-0653, CARD-0658).

## 1. Base URL and conventions

| | |
|---|---|
| Base URL | `http://localhost:17202` (Aspire stack). Simple mode is `17281`. Scripts read `$env:ANTIPHON_API` and fall back to `http://localhost:17202`. |
| Content type | `application/json` |
| Property casing | camelCase |
| Enums | **names, not integers.** `JsonStringEnumConverter(namingPolicy: null, allowIntegerValues: false)` — `"High"`, not `2`. A numeric token is a 400, not a silent parse. |
| Errors | RFC 9457 `application/problem+json` |
| Unknown routes | 404 `route_not_found` under `/api`, `/hubs`, `/hangfire`, `/metrics` (while the Prometheus endpoint is on) and `/health`; the client's `index.html` only for other paths ([below](#unknown-routes)) |
| Health | `GET /health` (includes a PostgreSQL check); `GET /health/live` (GitHub #330: no checks, for a liveness probe) |
| Metrics | `GET /metrics`: Prometheus scrape of the server's meters (GitHub #203). `Observability:Metrics:Prometheus:Enabled` (default true) turns it off, and `/metrics` is then not a server prefix |
| Real-time | SignalR at `/hubs/antiphon` |

### Review code-host metrics

`GET /metrics` includes the `Antiphon.Review.CodeHost` meter for REST and GraphQL calls sent by
`GitHubCodeHost`. Each page, write and conditional recheck contributes one `review.code_host.http.calls`
increment and a `review.code_host.http.duration` histogram sample in seconds, including the body read.
The histogram has a one-second boundary for comparing slow calls with all calls.

The `review.code_host.http.request.size` and `review.code_host.http.response.size` counters sum
request payload bytes and completed response body bytes, excluding headers. A cached 304 adds zero
response bytes. A send or read that fails before completion has `status="error"` and zero response
bytes. Completed responses use their HTTP status, including errors such as 404.

Group by `method`, `route` and `status`. For example, `/repositories/{id}/issues/comments` includes
repository-wide comment pages addressed by ID or by owner and name. The separate
`/repositories/{id}/issues/{number}/comments` group covers individual conversations. The route
uses fixed templates, with `/other` for unknown paths. Host names, query strings and path values
are omitted.

### Error shape

```json
{
  "type":    "https://tools.ietf.org/html/rfc9110#section-15.5.5",
  "title":   "Not Found",
  "status":  404,
  "detail":  "Card 41 was not found.",
  "traceId": "0HN7…",
  "code":    "herdr_refused",
  "errors":  { "agentKind": ["OpenCode is not a delegate kind. …"] }
}
```

- `code` is present when the exception carried a **stable machine-readable code**. `conflict` and
  `validation_failed` are the generic ones; the specific ones worth branching on are
  `route_not_found` ([unknown routes](#unknown-routes)), `herdr_refused`, `herdr_grok_native_session_missing`, `remote_control_refused`, `subscription_quota_low`, `provider_sign_in_required`, `concurrency_limit`, `card_identifier_ambiguous`, `channel_disabled`, `profile_not_found`,
  `profile_resolution_unavailable`, `profile_revision_conflict`.
- `errors` is present on validation failures (422), keyed by field.
- Additional keys may be spliced in from an exception's `Extensions`.
- `traceId` is the request's trace identifier; it is also on the correlated log lines.
- Body-bind failures (an unknown enum name, a numeric enum token) are mapped to **400 with the
  JSON error's own message** — they used to surface as an opaque 500.

Statuses the middleware maps deliberately: **400** bad request, **403** forbidden, **404** not
found, **409** conflict (concurrency, or a refusal carrying a `code`), **422** validation
(`errors` present), **503** unavailable. Anything else is a 500 with the detail flattened to
*"An unexpected error occurred."* and the real exception in the server log against the same
`traceId`.

### Unknown routes

A request under a prefix the server owns (`/api`, `/hubs`, `/hangfire`, `/metrics`, `/health`) that
matches no route is **404** `application/problem+json` with `Cache-Control: no-store` (GitHub #180).
The server logs it as one information line, `No route {Method} {Path}: 404 route_not_found`, with no
stack trace (GitHub #203). `/metrics` is owned only while the Prometheus endpoint is on
(`Observability:Metrics:Prometheus:Enabled`, default true); with it off, `/metrics` paths fall back to the client.
It used to be the client's `index.html` with 200, so a script that guessed a route had to sniff the
body to learn it failed:

```json
{
  "type":       "https://tools.ietf.org/html/rfc9110#section-15.5.5",
  "title":      "Not Found",
  "status":     404,
  "detail":     "No API route GET /api/no-such-route. Agents: GET /api/byoa lists the guides and the routes a key may call.",
  "traceId":    "0HN7…",
  "code":       "route_not_found",
  "agentGuide": "/api/byoa"
}
```

- The detail names the method and the path as sent; `agentGuide` points agents at the
  [BYOA guide index](#byoa-bring-your-own-agent).
- A wrong method on a route that exists is still **405** (routing answers it, not this fallback).
- Only other paths fall back to the client's `index.html` with 200 (`/reviews/evals`, `/byoa/reviews`).
  Static files are served first, and `/byoa/{area}.md` stays a server route beside the client's
  `/byoa/{area}` pages.
- A request made with a BYOA key is checked against the key's route table first, which refuses a route it
  does not name (fail closed): an unknown route there is **403** with this same body and code. An
  unknown route under an area the key may call (`GET /api/review-runs/{id}/no-such-part`) is the 404.

### Concurrency tokens

Card and board writes are compare-and-swap: the request carries the entity's current
`concurrencyToken` (a guid), and the server rotates it on every write. A stale token is a 409.

Two truly concurrent writers also collide on the database's unique `(CardId, RevisionNumber)`
index, and every content write has been revision-logged since CARD-0019 — so a clobber is readable
and reversible from `GET /api/cards/{id}/revisions`.

### Card identifiers

Anywhere a card id appears in a route it is a **string**, resolved by `CardService.ResolveCardIdAsync`.
`CARD-0051`, `card-51`, `#51`, `51`, and the guid all address the same card. There is no separate
lookup step. A foreign tracker's key (for example a Jira `ANT-12`) resolves through the card's
external-issue ref; `#N` is always `CARD-000N` and never a GitHub issue number.

### Importance, urgency, and rank (CARD-0039)

A card stores `importance` (`Low | Normal | High | Critical`, default `Normal`) and `urgency`
(`Normal | Soon | Now`, default `Normal`) plus an optional `dueAt`. Responses also carry the
derived triple: `effectiveUrgency` (stored urgency escalated by a due date within 14 days → Soon,
within 3 days or passed → Now), `quadrant` (`DoFirst | Schedule | Clear | Someday`), and `rank`
(lower sorts first). There is no `priority` field. `CreateCardRequest` and `UpdateCardContentRequest`
reject unknown JSON members, so a stale `priority` write is **400**, not a silent no-op.

Every card change is recorded under a name. For a signed-in caller it is that person, and a name in the
request (`movedBy`, `editedBy`, `reopenedBy`, `archivedBy` and so on) is ignored. An agent calling with its
delegation token, or anyone when sign-in is off, keeps the name it sent. `editedByKind` on a revision says which:
`SignedIn`, `SelfReported` or `System` (Antiphon did it); null on older rows, which were never checked.

`PATCH /api/cards/{id}/content` takes optional `importance`, `urgency`, `dueAt`, and `clearDueAt`
(the tri-state for the date; null `dueAt` means unchanged). `GET /api/cards/limits` includes
`importanceValues` and `urgencyValues` from `Enum.GetNames`.

CARD-0151: card creation and the content PATCH accept `estimateDays`, a single effort estimate
in days, greater than zero and at most 365, with at most two decimal places. Invalid estimates
return 422 with `estimateDays` errors before any write. On PATCH, omitted or null means preserve;
`clearEstimate: true` clears it. Supplying both a value and clear returns 422 with a
`clearEstimate` error. Content edits snapshot the superseded estimate in the existing revision
trail, under the existing concurrency-token and bounded-reason rules. Cards and content revisions
omit `estimateDays` from JSON when null. Existing cards and older revisions remain unestimated;
there is no backfill.

CARD-0544: the same PATCH takes optional `codeVerificationPolicy` / `reviewVerificationPolicy`
(`FullOnly` | `AllowInterim`, default `FullOnly`; unknown strings 422). `CardDto` and revisions
expose both; a revision records the superseded values.

**Position (CARD-0098).** `CardDto.position` is a nullable dense `1..n` inside the card's
(column, rank cell). Null means never placed and sorts after every placed card in that cell.
`PATCH /api/cards/{id}/position` is relative placement: exactly one of `before` / `after` (a card
ref on the same board) or `placement: "Top" | "Bottom"` of the current cell, or both `before` and
`after` when they are adjacent. Optional `importance` / `urgency` overrides are for undo and
scripts. Neighbours' concurrency tokens are not rotated. **409 `card_order_stale`** when named
neighbours are no longer adjacent; **422 `card_position_unreachable`** when the moved card's
`dueAt` escalates it out of the target cell. A column or axis change clears `position`.

**Importance provenance (CARD-0327).** `CardDto.importanceProvenance` (`Auto | Human`) says who
last set `importance`. Setting `importance` on the content PATCH always flips it to `Human`; a
title-only edit (no `importance` in the body) leaves it unchanged. The optional
`importanceProvenance` field on that same PATCH hands it back explicitly — `"Auto"` lets the
tracker sync own the field again, the analogue of `DELETE /api/routing-pins/{id}`. The tracker sync
itself never overwrites a `Human` card's importance; it only ever writes `Auto`. On an import-origin
card (one with an `externalIssue`), `ExternalIssueDto` carries `author` (the tracker login, or null
if the tracker does not report one), `authorIsOperator` (`true | false | null` — null means the
board's `tracker.operator_logins` is unset and the author was never judged), and
`needsHumanReview` (`true` when the card is import-origin, `authorIsOperator == false`, still
`Auto`, still in Backlog, and not archived). See
[workflow-tracker-block.md](workflow-tracker-block.md) for the full authority rule and
[agent-card-lifecycle.md](agent-card-lifecycle.md) for the review marker.

`Identifier` is unique per **board**, not globally. Every `{id}` card route walks the same scope
`scripts/antiphon delegate create --card` uses (CARD-0218), narrowed by two query parameters:

1. explicit `?boardId=` — a fence. One match on that board is the card; zero is a **404** naming
   the boards that *do* hold it. Never falls through to a different board.
2. else the caller's own card's board and standing agent's board (from `X-Antiphon-Task-Token`)
3. else the boards of every project whose `LocalRepositoryPath` contains `?cwd=`
   (the card command sends `git rev-parse --show-toplevel`)
4. else everywhere

Uniqueness is demanded inside the scope that answers. A collision that survives all of that is
**409 `card_identifier_ambiguous`**, with `detail` listing every candidate (board, guid, status,
title) and a `candidates` extension of `{ id, identifier, title, status, boardId, boardName }`.
A guid is exact and ignores scope. `cwd` is a disambiguation hint, never an authorisation, and
is read on writes as well as reads.

## 2. The surface

Endpoint files under `server/Api/Endpoints/`, mapped in `server/Program.cs`. Each row
below is a route group; the file named is the authority for its exact bodies.

### Work items — cards, boards, projects

`CardEndpoints.cs`, `DiagnosisEndpoints.cs`, `BoardEndpoints.cs`, `ProjectEndpoints.cs`, `HomeEndpoints.cs`

Card detail, card-list and board-detail cards (both full and `view=summary`) carry
`blockers` when the card has `BlockedBy` rows, including resolved rows, and
`openBlockerCount` when the unresolved count is positive. Done, Canceled or archived blockers
are resolved by the shared CardBlockers predicate
(`CardRelationshipApiTests.Card_and_list_views_carry_open_blocker_count_and_blockers_excluding_resolved`
and `CardRelationshipApiTests.Board_views_return_blockers_using_live_resolution_state`).
For a nonempty board result, the board loads these summaries in one query for all returned
cards (CARD-1255; `CardRelationshipApiTests.Board_loads_all_blocker_summaries_in_one_query`).
Cards with no `BlockedBy` rows, including cards that only block other cards, omit both members,
preserving their existing wire shape
(`CardRelationshipApiTests.Board_without_relationships_omits_blocker_fields` and
`CardRelationshipApiTests.Board_loads_all_blocker_summaries_in_one_query`).

```
GET    /api/home/tasks                       read-only home-rail projection of cards and unbound delegations (CARD-0002). Fleet-global; the client filters by project directory. Bound tasks nest as a card's Worker, never as their own item. No question field — that text is GET /api/attention.
GET    /api/cards                            list (?boardId=|status=|updatedSince=, at least one; ?limit=&pageToken=&includeArchived=) → { cards, truncated, nextPageToken }. Bounded summary pages in updatedAt DESC, id ASC order; default excludes archived cards. A continuation binds the scope and limit. Unfiltered is 400.
GET    /api/cards/search                     literal case-insensitive substring search (?q= required; ?boardId=&status=&limit=&pageToken=&includeArchived=) → { cards, total, truncated, nextPageToken }. Searches identifier, alias, title, full description, decoded labels, full terminal reason and the linked tracker issue (`externalIssue` key, URL and author) across all boards/statuses unless scoped. Reference forms match exactly, never as a substring of another number: `183`/`#183` = card CARD-0183, a foreign identifier ending `-183`, or tracker issue #183; `CARD-0183`/`card 183` = the card only; `GH-183`, `gh #183`, `issue 183`, `github issue 183` = the issue only; a pasted `https://.../issues/183` URL = the issue with that URL (query/fragment/trailing slash ignored). Reference forms still match the text fields (alias, title, description, labels, terminal reason, issue author) as substrings. Results are ranked: exact identifier/issue reference first, then title matches, then the rest, newest first within each rank; the page token carries the rank. `total` counts all matches before cursor and limit. Private notes, comments, revisions and archive reason are excluded.
GET    /api/cards/limits                     title/description/reason/actor length ceilings plus importanceValues / urgencyValues (enum names)
GET    /api/cards/review-publications?boardId=<guid>  actionable unarchived Review cards on the required board, with publication evidence and holds
GET    /api/cards/{id}                       one card  (?boardId=&cwd=)
GET    /api/cards/{id}/thread                card + its plans, tasks and commits (read-only projection)  (?boardId=&cwd=)
PATCH  /api/cards/{id}                       move (column + concurrencyToken + reason, optional spawn)  (?boardId=&cwd=)
PATCH  /api/cards/{id}/content               content/estimate edit — revision-logged; estimateDays or clearEstimate (?boardId=&cwd=)
PATCH  /api/cards/{id}/position              relative placement (before/after/top/bottom); 409 card_order_stale, 422 card_position_unreachable  (?boardId=&cwd=)
GET    /api/cards/{id}/revisions             every content write, with actor and reason  (?boardId=&cwd=)
POST   /api/cards/{id}/spawn                 start an agent on this card (409 `remote_control_refused` when `remoteControlName` is set on a kind whose catalog row is not Supported)  (?boardId=&cwd=)
POST   /api/cards/{id}/archive | /unarchive | /reopen  (?boardId=&cwd=)
GET    /api/cards/{id}/relationships         CARD-0100 → { blockedBy, blocks }; `related*` names the other card, `resolved` is computed on the blocker (Done, Canceled or archived)  (?boardId=&cwd=)
POST   /api/cards/{id}/relationships         { concurrencyToken, relatedCard, kind: "BlockedBy", relatedBoardId?, reason?, createdBy? } → 201 row + cardConcurrencyToken; 409 conflict (token, archived either side), card_relationship_exists, card_relationship_cycle; 422 validation_failed (self, kind, lengths); 404 unknown card  (?boardId=&cwd=)
POST   /api/cards/{id}/relationships/{relationshipId}/remove  { concurrencyToken, reason?, removedBy? } → 200 card; 404 when the row is not this card's  (?boardId=&cwd=)
GET    /api/cards/{id}/diff                  the card's branch diff  (?boardId=&cwd=)
POST   /api/cards/{id}/comments              type a review comment into the card's running session, or start one; it is not saved on the card. 409 input_delivery_unknown: do not send it again. 503 input_not_sent: nothing was sent (CARD-2807). 413 input_too_long: nothing was sent, and a second try does not help (CARD-2815)  (?boardId=&cwd=)
GET    /api/cards/{id}/discussion  POST /api/cards/{id}/discussion  (?boardId=&cwd=)
POST   /api/cards/{id}/pr                    open a pull request for the card  (?boardId=&cwd=). GitHub #236: records the PR's change link (the card, its latest agent task and owner) so its review run shows who built it
POST   /api/cards/{id}/diagnose              queue a forced card-label diagnosis (202 `{ queued: true }`; 409 `diagnose_disabled` when `Delegation:DiagnoseEnabled` is false)  (?boardId=&cwd=)
PUT    /api/cards/{id}/owner                 GitHub #235: { ownerLogin } hand the card to a person (code-host login, leading @ and spaces trimmed) or null to clear; publishes CardChanged → card

# GitHub #182: grilling questionnaires (grill-with-ui hosted on a card; docs/features/016-card-grill/design.md)
POST   /api/cards/{id}/grill                 start { topic, intent?, doc?, people?, decider?, owner?, patch? } → 201 { sessionId, pageUrl, statusUrl, agentNotified, summary }; without a round-1 patch the card's agent gets send #1 `draft`
GET    /api/cards/{id}/grill                 the card's grills (summaries the viewer may see)
GET    /api/cards/{id}/grill/{sessionId}     upstream state + per question: each person's current answer and history, the settled decision, settledBy, disputed, thread with authors; events; pages; proposals
POST   /api/cards/{id}/grill/{sessionId}/patch    the agent's patch (raw JSON body, upstream's merge + validation rules) → { ok, questions, open, handled, bytes }; 400 grill_patch_rejected with upstream's message
GET    /api/cards/{id}/grill/{sessionId}/pending  every send line past agent.handled (upstream `pending`)
POST   /api/cards/{id}/grill/{sessionId}/resume   deliver queued sends to the card's attached agent now → { delivered }
POST   /api/cards/{id}/grill/{sessionId}/answers  { question, kind?, option?, options?, text?, ranking?, note? } as the signed-in person → { ok, seq, delivered }
POST   /api/cards/{id}/grill/{sessionId}/questions  a person's follow-up question { title, body?, options?, multi?, followUpTo?, showIf? }
POST   /api/cards/{id}/grill/{sessionId}/questions/{questionId}/thread   { text, askAgent? } a message in that question's thread (author kept)
POST   /api/cards/{id}/grill/{sessionId}/questions/{questionId}/settle   owner or decider settles { kind?, option?, options?, text?, ranking?, reason? }; 403 grill_settle_forbidden
POST   /api/cards/{id}/grill/{sessionId}/questions/{questionId}/options  { text } a person adds an option
POST   /api/cards/{id}/grill/{sessionId}/questions/{questionId}/reopen   show a question branching skipped for the viewer
POST   /api/cards/{id}/grill/{sessionId}/propose  ask the agent for a card change proposal now
GET    /api/cards/{id}/grill/{sessionId}/page     upstream page.html, unmodified, plus the adapter script mapping its paths below
GET    /api/cards/{id}/grill/{sessionId}/page/state | /page/listener | /page/visual    the page's polls (state per viewer: branching applied, own answers, `antiphon` block); visual is sandboxed (CSP)
POST   /api/cards/{id}/grill/{sessionId}/page/send | /page/theme   the page's Send { actions: [...] } → { ok, seq } (unknown action types are queued, never refused); `Origin: null` is 403
GET    /api/cards/{id}/decisions             the card's Decisions section { markdown, items } from every settled question
GET    /api/cards/{id}/proposals  POST /api/cards/{id}/proposals   card change proposals { description, title?, reason?, checkpoint?, sessionId?, designDoc?, final?, revises? } with the diff; `revises` (or, unnamed, the grill's pending proposal with an outstanding revision request) marks that pending proposal superseded and puts the new one on the same review question; tied to a finished grill (finish sent, state finished, checkpoint final / final: true) and Finish pressed by the owner or decider → accepted at once (status accepted, resolutionNote "accepted automatically at Finish by X"; CardGrill:AutoAcceptOnFinish, default true, per board CardGrill:Boards:<boardId>:AutoAcceptOnFinish); otherwise pending and shown on the grill page as a `review` question (review-N) whose owner/decider answer decides it (A accept, B reject, C Edit / Other text starting with "Edit:" = edited accept; C alone posts the text to copy in the thread; any other Other text = a revise instruction: the proposal stays pending, the thread shows "revision requested: ..." and the agent gets `revise` { q, proposal, instruction, by })
GET    /api/cards/{id}/proposals/{proposalId}  POST .../accept { description?, reason? } (a card revision) | .../reject { reason? }; the proposal's review question on the grill page follows the decision
GET    /api/cards/{id}/agent-pages  POST /api/cards/{id}/agent-pages   pages agents hand back { name, kind: schema|markdown|html, content, title?, sessionId? }, versioned
GET    /api/cards/{id}/agent-pages/{name}     host page (?v=) framing /content (served with `Content-Security-Policy: sandbox allow-scripts; ...`)
POST   /api/cards/{id}/agent-pages/{name}/bridge   { type: answer|thread|info, question?, text?, answer?, version? } the sandbox's only way out
GET    /api/card-grill/skill                 Antiphon's adapter notes + upstream SKILL.md + visual-brief.md (text/markdown)
GET    /api/card-grill/upstream              the watched grill-with-ui upstream (?check=true): pin, tip, changes by page/skill/schema, proposed pin.json, bump steps
GET    /api/inbox  POST /api/inbox/{itemId}/read   the signed-in person's inbox (?unread=true&limit=)

# GitHub #235: the team home (docs/features/017-team-home/design.md; TeamHomeEndpoints.cs). A person is the review viewer (GitHub sign-in, the trusted proxy header, BYOA, or Review:DefaultViewerLogin); no viewer is the bootstrap admin. A repository-scoped sign-in reaches /api/me, GET /api/needs-me (+/count; review gates only) and /api/push; the rest needs an instance-wide session.
GET    /api/me                               { login, displayName, isOperator, teams, isBootstrapAdmin }; teams are effective team keys (slug and org/slug)
GET    /api/needs-me                         what waits on the viewer (?lens=me|team|everyone; my-team accepted) → { login, displayName, isOperator, teams, lens, items, fleet, count, generatedAt }. Items come from review gates (GET /api/review-me queue Mine|Teams|All), open asks (gate asks folded into their gate), NeedsDecision cards and blocked agent questions (owner = card/task owner; unowned rows go to operators). Each item has `kind` (Architecture|UI|Code|Decision|Question|Promote|Rollback|Shipped|Failure), `audience` (me|team|unowned|everyone), `primaryAction` and `actions` ({ kind, label, method, url, needsText, body, textField, choiceField, choices }: POST `body` plus the choice in `choiceField` and the text in `textField` to `url`; method null is a link). `fleet` is the other attention rows, operators only (null otherwise). no-store
GET    /api/needs-me/count                   { count, ids, newest (up to 5, newest first) { id, title, link, since } } for the header badge and the push worker. no-store
POST   /api/needs-me/cards/{id}/decide       { answer, boardColumnId? } a NeedsDecision card back to the column it came from (or the one given); the move reason is `Decided by <login>: <answer>`; 409 when the card is not in NeedsDecision → card
GET    /api/teams                            { teams[{ key, name, organization, parentKey, source, active, syncedAt, members[{ login, role, synced, override, overrideBy, overrideReason, effective }] }], organization, lastSyncAt, lastError, nextSyncAt }
POST   /api/teams/sync                       (operator) run the GitHub org team sync now → { teams, membershipsAdded, membershipsRemoved, teamsDeactivated } (422 validation_failed when TeamHome:TeamSync:Organization is unset)
PUT    /api/teams/{key}/members/{login}      (operator) { override: Include|Exclude|null, reason? } an Antiphon override on top of GitHub's membership (a manual team is made on first Include); null clears it → member
GET    /api/people                           everyone Antiphon has seen (login, displayName, isOperator, identitySource, lastSeenAt, shortAlias, avatarIcon, avatar); GitHub #289: shortAlias is the chosen alias or initials of the display name or login; GitHub #290: avatar is { kind (icon|alias|upload), icon (the stored key or the hash fallback), url (the approved picture), source (auto|chosen|admin|alias|upload, null: never set) }
GET    /api/people/{login}                   GitHub #289: a profile, for the avatar's hover card and /people/{login} → { login, displayName, shortAlias, chosenAlias, avatarIcon, known (false: seen only in review data), isOperator, email (null while a placeholder), teams, identitySource, lastSeenAt, timeZone (Ask preferences), identities[{ kind (code-host|chat), provider, handle, url }], reviewing[gate], prsWaiting[gate], canEdit, avatar, pendingUploadUrl (GitHub #290: a picture waiting for approval; the person and operators only) }; a gate is { runId, gateId, kind, repo, prNumber, title, url, assigneeLogin, teamKey, ageWorkingMinutes, slaWorkingMinutes, slaState }: the open gates assigned to the person and those on their PRs
PUT    /api/people/{login}/profile           GitHub #289: (the person, or an operator for anyone, service accounts included) { displayName?, shortAlias?, avatarIcon?, avatarKind? } each replaces the stored value, null or blank clears it → profile. shortAlias is 1 to 3 characters without spaces; avatarIcon is a key of the icon set (GET /api/avatars); a chosen display name is kept over the sign-in's until cleared. GitHub #290: avatarKind is icon (needs avatarIcon), alias or upload (keep the approved picture; 422 when there is none); omitted: icon when an icon is given, else alias. Icon or alias drops an uploaded picture. A reserved icon is the operators' to give (422 for anyone else, unless it is already theirs). 403 otherwise, 422 validation_failed on a bad alias or icon; an unknown login (a bot) is added
PUT    /api/people/{login}/avatar            GitHub #290: (the person, or an operator) the raw body is the picture: Content-Type image/png, a square of 16 to People:Avatars:MaxUploadPixels (512) pixels, at most MaxUploadBytes (256 KB); the page crops and scales it → profile. It shows at once, unless People:Avatars:UploadsNeedApproval holds it for an operator (an operator's upload never waits). 403, 422 validation_failed
GET    /api/people/{login}/avatar            GitHub #290: the approved picture (image/png, ETag; the ?v= hash in avatar.url makes it cacheable for a year); ?pending=true: the waiting one, for the person and operators. 404 when there is none
POST   /api/people/{login}/avatar/approve    GitHub #290: (operator) the waiting picture shows → profile; 409 avatar_upload_not_pending
POST   /api/people/{login}/avatar/reject     GitHub #290: (operator) the waiting picture is deleted → profile; 409 avatar_upload_not_pending
POST   /api/people/{login}/avatar/reset      GitHub #290: (operator) drops the picture and choices; a new icon is assigned as on first sight → profile
GET    /api/avatars                          GitHub #290: { style (Icon|IconWithAlias), uploadsNeedApproval, maxUploadBytes, maxUploadPixels, serviceAccountIcon, icons[{ key, name, tags }], reserved[{ key, note, reservedBy, reservedAt }], display (avatar|letters|full|auto, GitHub #329: People:Avatars:Display) }; the pictures are /avatars/icons/{key}.svg (Fluent Emoji Flat, MIT, LICENSE.txt beside them)
GET    /api/avatars/uploads?status=          GitHub #290: (operator) uploaded pictures, oldest first (default status Pending) → [{ login, status, size, uploadedBy, uploadedAt, url }]
PUT    /api/avatars/icons/{key}/reservation  GitHub #290: (operator) { note? } keep the icon out of the random pick and the picker → { key, note, reservedBy, reservedAt }; 422 on an unknown icon
DELETE /api/avatars/icons/{key}/reservation  GitHub #290: (operator) 204; 404 when it was not reserved
PUT    /api/people/{login}/operator          (operator) { isOperator } 204; TeamHome:Operators always counts as operators
GET    /api/push/config                      { enabled, publicKey } the VAPID public key for PushManager.subscribe
POST   /api/push/subscriptions               { endpoint (https, ≤2000), p256dh, auth } this browser gets a payload-less Web Push when a new Needs me item appears; the service worker reads /api/needs-me/count
POST   /api/push/subscriptions/remove        { endpoint } stop pushes to that browser

# GitHub #236: changes in flight (team home phase 2; ChangeEndpoints.cs). A change is a PR the viewer authored or one their agent built: a PR is linked to the agent task or card whose worktree branch is its head (recorded when POST /api/cards/{id}/pr opens it; otherwise found within 90 s by the background link pass, or when its run's change is read). Needs me also lists the viewer's changes waiting for fixes (source `MyChange`, action `send-to-fix`, hidden while a fix runs). The finding ask (`review-finding`) offers `/fix [note]` ("Send agent to fix" on that finding; BYOA `agents.write`).
GET    /api/my-changes                       (repo-scoped sign-ins too) { login, items[{ repo, prNumber, title, url, runId, stage, status, waitingOn (me|reviewer|review|agent|ci|merge|nobody), waitingOnDetail, openFindings, openBlockers, failedChecks, pendingChecks, authored, builtBy, latestFix, canFix, updatedAt }], generatedAt }: active runs of PRs the viewer authored plus PRs their agents built (and linked PRs with no run yet), waiting-on-me first. `?checks=false` skips reading check runs from the code host (cached 90 s per head otherwise). no-store
GET    /api/changes/links                    ?taskId= or ?cardId= → [{ repo, prNumber, url, headRef, runId, stage, status, taskId, cardId, ownerLogin, source (opened|detected) }]: the PRs that task or card built, with their latest review run

# GitHub #237: named flows (team home phase 3; FlowEndpoints.cs; docs/features/017-team-home/design.md "Phase 3 as built"). A change's flow comes from `.antiphon/flows/<name>.yaml` (layered instance/org/team/repo, read at the base SHA) and is pinned when picked. GET /api/my-changes items and GET /api/review-runs/{id}/change also carry `strip` (the same FlowStripDto). Needs me lists architecture approvals waiting on the viewer (source `Architecture`, kind Architecture, actions `approve-architecture` / `request-architecture-changes`).
GET    /api/flows                            ?repo=&sha=&host= → { repo, sha, defaultFlow, flows[{ name, default, description, layer, location, revision, stages[{ id, label, review, advisory, when, requirePerson, approvers, sla }] }], problems[], layers[{ layer, location, sha, files }] }: the flows a repo has at a commit (default branch when sha is omitted)
GET    /api/changes/view                     ?repo=&pr= | ?card= | ?run= → { title, repo, prNumber, url, cardId, cardIdentifier, runId, taskId, ownerLogin, strip{ flow, revision, layer, source, reason, unsure, stages[{ id, label, review, state (done|current|waiting|failed|skipped|not-reached), advisory, detail, waitingOn }], current, waitingOnPerson, problems }, flow{ flow, layer, location, revision, source (label|command|card|inherited|agent|rules|default), reason, unsure, flows, problems }, architecture[], architectureGate{ stageId, requirePerson, why, approverTeams, approverUsers, viewerCanApprove, state }, planPath }; a card with a PR shows the PR's flow. no-store
PUT    /api/changes/flow                     (reviews.write) { cardId? | repo+prNumber, flow|null } the card's flow field (its PR inherits it) or a PR's override; null lets the classifier pick again; 422 for an unknown flow → change flow
POST   /api/changes/architecture             (reviews.approve) { repo+prNumber | cardId, decision (approved|changes-requested), note?, stageId?, planPath?, planRevision?, planRoot? } a person's architecture decision (pins the plan file, commit and content), or with a UI stage's id an advisory UI note; 403 architecture_not_approver → review
GET    /api/team-flow                        ?lens=me|team|everyone&team=&repo= → { lens, team, repo, flows[{ flow, changes, stages[{ id, label, review, count, waitingOnPerson, failed }] }], changes, waitingOnPerson, repos, teams, generatedAt }: active changes counted at their current stage
GET    /api/plans/revisions                  ?path=&file= → [{ sha, author, at, subject }] every commit (any branch) that changed the plan file, newest first
GET    /api/plans/diff                       ?path=&file=&from=&to= → { file, from, to, diff } the plan file's unified diff between two commits
GET    /api/plan-reviews/comments            ?path=&file= → [{ id, file, section, revision, body, author, state (open|sent|resolved), taskId, createdAt }]
POST   /api/plan-reviews/comments            (cards.write) { path?, file, section, body (≤8000), revision? } a comment on a plan section → comment
POST   /api/plan-reviews/send                (agents.write) { path?, file, note? } the open comments to a Plan agent (worktree, owned by the viewer) that revises and commits the plan → 201 { taskId, comments, mode }; 409 plan_comments_none

# GitHub #238: screens (team home phase 4; ScreensEndpoints.cs; docs/features/017-team-home/design.md "Phase 4 as built"). A repo opts in with `.antiphon/screens.yaml` (read at the base); each PR head gets one run that builds Storybook at the base and the head, screenshots the affected stories per viewport, diffs them and flags overlapping or clipped controls. Advisory: the UI stage's detail carries the run and nothing waits on it. Needs me lists done runs with changed screens for `TeamHome:Screens:NeedsMeLogins` and UI stage approvers (source `Screens`, kind UI, actions `open` / `screens-looked` / `screens-suggest`, the last two calling POST /api/changes/architecture with the UI stage).
GET    /api/screens                          ?repo=&pr= → { repo, prNumber, run{ id, headSha, baseSha, status (queued|running|done|failed|skipped), reason, note, noteBy (agent|rules), stories, changed, flagged, storybookUrl, createdAt, startedAt, finishedAt, log }|null, shots[{ id, storyId, title, name, file, why, viewport, width, height, beforeUrl, afterUrl, diffUrl, diffRatio, changed, findings[{ kind (overlap|clipped|squeezed|covered|overflow|render-error|score-drop), element, other, introduced, rect }], storyUrl, score (#240) }], comments[{ id, runId, storyId, viewport, side, rect{ x, y, width, height } (fractions), body, author, state (open|sent), sentTo, fixId, createdAt }], canSendToAgent, cannotSendReason }: the PR's newest run that is not skipped (else its newest). no-store
GET    /api/screens/runs/{id}/files/{**path}  a run's file (screenshots, diffs, the head Storybook build under storybook-head/); 404 outside the run folder
POST   /api/screens/run                      (reviews.write) { repo, prNumber, host? } queue a run for the PR's current head by hand (an author without write access, a retry of a failed or skipped run) → run; 409 screens_nothing_to_capture (with why), screens_disabled
POST   /api/screens/comments                 (reviews.write) { repo, prNumber, runId, storyId, viewport, side (after|before|diff), rect{ x, y, width, height } (fractions 0-1), body (≤4000) } a comment pinned to a region of one screenshot → comment; 422 for a rect outside the image, an empty body or a story the run lacks
POST   /api/screens/send                     (agents.write for agent, reviews.write for author) { repo, prNumber, to (agent|author), note? } the open comments: to the building agent (resumed, else a fresh one in the project checkout; recorded as a ChangeFix with no findings; its push starts a new run) or as one PR comment → { to, comments, fixId, taskId, commentUrl, message }; 409 screens_nothing_to_send, screens_no_review_run

# GitHub #240: the scenario book (ScreensEndpoints.cs; docs/features/017-team-home/design.md "Scenario book as built"). A repo whose `.antiphon/screens.yaml` at its default branch head has `book: true` (or a glob) gets a book: a screens run with prNumber 0 that screenshots every scenario story (`parameters.scenario` = { job, jobTitle, step, stepTitle, person, goal }) at each viewport, checks the layout and scores each step 1-5 for simple and obvious (TeamHome:Screens:ScoreChain with the screenshot, else the rule). The sweep makes one when the head moved and files under the workdir changed. On a PR run, a changed scenario step whose score fell gets an introduced `score-drop` finding (flagged, never blocking). Shots on /api/screens carry `score{ simple, obvious, why, by (agent|rules), baseSimple, baseObvious }`; finding kinds add squeezed, covered, overflow and score-drop.
GET    /api/scenarios                        ?repo= → { repo, repos (with a book), run (the newest done book), jobs[{ job, title, steps[{ storyId, title, name, scenario{ job, jobTitle, step, stepTitle, person, goal }, shots[{ id, viewport, width, height, url, score{ simple, obvious, why, by, baseSimple, baseObvious }, override{ simple, obvious, note, by, updatedAt }|null, findings[], storyUrl }] }] }] (J1..J9 order, steps in order, desktop first), pending (a newer queued, running or failed book)|null }; without repo, the first repo with a book. no-store
POST   /api/scenarios/run                    (reviews.write) { repo, host? } make the book now at the default branch head (again, for a failed or skipped head) → run; 409 scenarios_exists, scenarios_off (no book key), scenarios_unreadable, screens_disabled
POST   /api/scenarios/overrides              (reviews.write) { repo, storyId, viewport, simple? (1-5), obvious? (1-5), note? (≤1000), host? } a person's own score for a step at one viewport, kept across books (one per repo, story and viewport) → { simple, obvious, note, by, updatedAt }; 422 out of range

# GitHub #241: the Guides page (GuideEndpoints.cs, GuidesService.cs, ConfigGuides.cs; docs/features/017-team-home/design.md "Onboarding and guides as built"). The configuration guides are Markdown at /byoa/{id}.md (and GET /api/byoa/guides/{id}), listed in the BYOA index under "Configure Antiphon". Every example in them names its file and is parsed by the real parser in ConfigGuideExamplesTests.
GET    /api/guides                           → { guides[{ id, title, summary, when, repoScoped, markdownUrl, pagePath }], repos[{ repo, flows (declared|builtin|unknown), flowProblem, environments (declared), screens }] (repos with changes, environments or screens runs in the last 30 days, at most 50), canSeeRepos (false for a sign-in that reaches only reviews: no repos), yourRepos[{ repo, followed, flows }] (GitHub #243: the reviewed repos your GitHub sign-in found you may push to, through the GitHub App; listed even when canSeeRepos is false; followed = changes, environments or screens runs in 30 days, or Antiphon reviews it) }. no-store
POST   /api/config/check                     { file, text, repo? } → { file, kind (flow|screens|review-policy), ok, problems[], warnings[], read[] } (GitHub #242): reads one configuration file from its text with the reader Antiphon uses at a commit (ConfigCheckService): .antiphon/flows/*.yaml (FlowParser with environments), .antiphon/screens.yaml (ScreensConfig.Parse), .antiphon/review/policy.yaml (triggers and policy readers, then the policy layering over this instance's Review:Policy; repo picks its Review:Policy:Repos entry). Reads no repo, commit or stored row; any BYOA key. 422 another file, no text, or over 256,000 characters. no-store
GET    /api/guides/setup                     → { items[{ id (repo|flows|notifications|byoa), title, done, detail, guidePath }], dismissed }: GitHub #244, the home page's first-day Set up checklist for the signed-in person, each item ticked from what Antiphon knows (a followed repo of yours, its declared flows, a push subscription or linked chat, a BYOA key you made). no-store
PUT    /api/guides/setup                     { dismissed } → the checklist as above: hide (true) or show again (false), kept per person. 422 without dismissed
GET    /api/guides/{id}/prompt               ?repo=owner/name&host= → { id, repo, prompt, known[] }: the text to paste into your own coding agent: this site's address, the guide's Markdown URL, what Antiphon knows (a repo guide: the repo's flows and their problems at the default branch, its environments, its screens.yaml, whether Antiphon follows it; a person guide: who you are, your teams, operator or not), how to check the result and to open a pull request. A sign-in that reaches only reviews gets the repo facts only for one of its yourRepos (GitHub #243). Never holds a key. 404 unknown guide, 422 bad repo

# GitHub #239: after merge (team home phase 5; AfterMergeEndpoints.cs; docs/features/017-team-home/design.md "Phase 5 as built"). Environments are the flows' `environment` stages per repo (kind deploy|lane, deployer ci|antiphon). Deployments come from GitHub Deployments (polled, or the signed webhook), POST /api/deployments, or Antiphon running the stage's command; test runs from POST /api/test-runs. Needs me adds Promote (approvers), Rollback (authors of the shipped changes and approvers), Shipped (the author: "#12 reached production") and Failure (the author: a failed deploy or check after merge, with Send agent to fix). The report and gate routes take the operator token header, or a session with reviews.write.
GET    /api/environments                     ?repo= → { repo, repos, environments[{ id, repo, key, label, kind, deployer, source, url, profile, checks, soakMinutes, production, declared, gated, approvers, promoteChecks, proposesRollback, healthUrl, order, current, latest (deployments), latestTest (test run), health (watch), pending (promotion) }] } in flow order; without repo, every tracked repo's
GET    /api/environments/{id}                one environment's history → { environment, deployments, testRuns, promotions }
GET    /api/releases/{id}                    a deployment as a release → { deployment, environment, previous, changes[{ repo, prNumber, title, author, mergeSha, mergedAt, state, link, strip }] (those that first arrived with it), testRuns (on its SHA), health{ state, evidence[], previousDeploymentId, previousSha, previousRelease, rollbackState, ... }, promotion, deckRunId, deckFromRef, deckToRef } (the release explainer deck: POST /api/reviews/{deckRunId}/decks/multi with kind release-range)
POST   /api/deployments                      (operator token or reviews.write) { repo, environment (stage key or GitHub environment), sha (7-64 hex), status (queued|running|succeeded|failed|inactive), release?, externalId? (the same id updates the same row), startedBy?, url?, logUrl?, note?, host?, startedAt?, finishedAt? } → deployment; 422 for a lane, an unknown environment or a bad status
POST   /api/test-runs                        (operator token or reviews.write) { repo, name, sha, status (running|passed|failed), environment? (else the lane whose profile or key is the name), release?, passed?, failed?, skipped?, url?, source?, externalId?, summary?, startedAt?, finishedAt?, host? } → test run; a failed check fails the reach of the changes deployed with that SHA
POST   /api/deployments/github               GitHub's deployment and deployment_status webhook, signed with TeamHome:AfterMerge:WebhookSecret (X-Hub-Signature-256); 404 with no secret configured, 401 bad_signature, ping → { ok }, other events 202
GET    /api/promotions/gate                  (operator token or reviews.write) ?repo=&environment=&sha= for a CI deploy job → { repo, environment, sha, gated, approved, state, checks[{ name, state, testRunId, url }], soaked, decidedBy }
POST   /api/promotions/{id}/decide           { decision (approve|reject), note? } by an approver (users, or members of the teams) → promotion; 403 promotion_not_approver, 409 promotion_not_ready (with what it waits for) or promotion_decided. Approving into an Antiphon environment queues its deploy
POST   /api/rollbacks/{watchId}/confirm      { note? } by an author of the shipped changes, an approver or an operator: rolls back to the previous good release (the rollback command, else the deploy command; a CI environment without one gets a requested rollback that its next deployment of that SHA completes) → { watchId, rollbackState, deployment, message }; 403, 409 rollback_not_proposed
POST   /api/rollbacks/{watchId}/dismiss      { note? } the same people close a proposed rollback → the health watch (rollbackState dismissed); 409 rollback_not_open
POST   /api/after-merge/reaches/{id}/seen    (reviews.write) clears a Shipped or Failure item for its author → 204
POST   /api/after-merge/reaches/{id}/send-to-fix  (reviews.write + agents.write) the author, an approver or an operator sends a failure to an agent: a follow-up of the agent that built the PR (else a fresh one) with a brief to branch from the base, fix and open a new PR that names the merged one → { fix, alreadyRunning }
# GitHub #183: asks, the actionable updates out of Antiphon (docs/features/015-actionable-asks/design.md; rows under the review gates)
GET    /api/asks                             the viewer's asks (?state=open|history|all|answered|expired|cancelled&limit=)
GET    /api/asks/{id}                        one ask with its thread (recipients and its opener only)
POST   /api/asks/{id}/act                    { text?, actionId?, reason?, version?, channel? } a command (/accept, /reject <reason>, /explain, /defer 2h, /help, an option) or a prompt
POST   /api/asks/{id}/reply                  { text } an agent's answer to a prompt, into the thread
POST   /api/asks                             { title, recipients, body?, options?, allowsPrompt?, replySessionId?, expiresInMinutes?, link? } an agent asks people
GET    /api/asks/links                       the viewer's linked chat accounts (?all=true adds revoked ones)
POST   /api/asks/links/code                  a one-time code to send as /link <code> from a Slack or Telegram account
POST   /api/asks/links                       (instance admin) link a chat account to a login without /link
PUT    /api/asks/links/{id}                  { enabled } pause or resume delivery to that account
DELETE /api/asks/links/{id}                  revoke the link
GET    /api/asks/preferences                 the viewer's ask preferences (findingAsks: posted findings on their PRs come as asks)
PUT    /api/asks/preferences                 { findingAsks?, quietHours?, timeZone?, digestMinutes?, findingDelivery?, findingMaxPerRound?, findingMinSeverity?, chasers? } findings to PR authors (opt out, digest-only, own cap and severity); quiet hours and digests; the review chaser opt-out (GitHub #284)
POST   /api/asks/smoke-test                  { waitSeconds? } a test ask to the viewer's linked chat accounts, reported hop by hop

GET    /api/diagnoses                        Diagnoses ledger, newest first (`?cardId=&taskId=&since=&outcome=&kind=&limit=`)
GET    /api/diagnoses/stats                  kind × outcome counts, p50/p90 wait, total cost, Applied label distribution (`?since=`)

GET    /api/boards  |  /api/boards/{id}  |  /api/boards/{id}/columns
GET    /api/boards/{id}?view=summary         the board page's read: card previews, and a terminal column (Done, Canceled) sends only its newest `Cards:SummaryTerminalCards` (default 50, live; 0 sends all); every column carries `cardCount`, its real total, and a terminal column with older cards left carries `olderBefore` (where "Show older" goes on) and `olderVersion` (its membership version), all read in one snapshot. The full view is unchanged and has no `cardCount`.
GET    /api/boards/{id}/columns/{columnId}/cards  one column newest first, paged by cursor: `?before=` the previous page's `next` or the summary column's `olderBefore` (CARD-2931), `?take=` 1..Cards:MaxListResults (default 200 capped at it), `?includeArchived=`; `{ cards, total, next, pageSize, version }`, summary projection, one snapshot; `next` is null exactly when no older card is left; a `version` other than the summary's `olderVersion` means the column changed in between; the board page's "Show older"
POST   /api/boards            DELETE /api/boards/{id}
POST   /api/boards/{id}/cards                create a card on this board (importance/urgency names, optional dueAt and estimateDays; a `priority` field is 400). GitHub #235: `ownerLogin?`; the card records `createdByLogin` (the signed-in person, or the calling agent task's owner) and `ownerLogin` (the request's, else the creator). Card DTOs carry both when set.
POST   /api/boards/{id}/card-order           bulk relative order (listed cards first per rank cell; required reason; skippedHumanRated when Human-rated axes are left alone)
GET    /api/boards/{id}/workflow   PUT /api/boards/{id}/workflow    the board's workflow YAML
PUT    /api/boards/{id}/pipeline   select a shared pipeline definition; `{ "pipelineDefinitionId": null }` inherits the project default
POST   /api/boards/{id}/archive | /unarchive  hide/restore a board (reason body; not a delete)
GET    /api/boards/{id}/card-files/status    read-only policy and cleanup state
PUT    /api/boards/{id}/card-files/settings  explicit opt-in CAS; requires syncCardFiles + expectedSyncCardFiles
POST   /api/boards/{id}/card-files/sync      reconcile permitted public fields and revoked exports (?dryRun=; 200 may refuse writes; see card-file-privacy.md)

GET    /api/projects  |  /api/projects/{id}
POST   /api/projects   PUT /api/projects/{id}   DELETE /api/projects/{id}
PUT    /api/projects/{id}/pipeline   set or clear the project's default pipeline definition
POST   /api/projects/{id}/archive | /unarchive  hide/restore a project (reason body; not a delete)
GET    /api/projects/{id}/deletion-impact
POST   /api/projects/test-connectivity
GET    /api/projects/{id}/readiness                 ProjectReadinessDto
GET    /api/projects/setup-catalog                  ProjectSetupCatalogDto
POST   /api/projects/setup                          ProjectSetupResultDto
```

Board deletion and project deletion with `force=true` return 409
`project_delete_blocked_by_expectation_hold` when an audit nudge selected for deletion
is Attempting, Uncertain or Unconfirmed for an existing destination session's current
generation. The detail identifies those sessions and their
`POST /api/sessions/{id}/expectation-hold/release` routes. An initial check precedes
cascade writes; the nudge DELETE also checks its returned rows and rolls back with 409
if an inserted-and-claimed nudge raced that check. Operator release requires
`X-Antiphon-Operator-Token` and a reason; inspect and clear the composer before releasing.
The guard shares the composer gate's state-and-generation filter; it conservatively
blocks its candidates even if transcript or transient screen evidence would let the queue
proceed. Older-generation attempts and attempts whose destination session has been deleted
do not block audit deletion, as exercised by the generation cases below.

| Behaviour | Named test (ProjectCascadeForeignKeyTests) | What it asserts |
|---|---|---|
| Holding audit refuses board/project deletion | Holding_nudge_refuses_delete_preserves_composer_and_allows_audited_release | Three holding states return 409 with the release route before SQL writes; rows and queue hold survive; audited release permits deletion |
| Non-holding audit permits deletion | Nonholding_nudge_allows_delete_while_another_board_hold_survives | None, Confirmed, Refused, Submitted and Released delete successfully; an unrelated board's nudge and composer hold survive |
| Insert-and-claim race refuses deletion | Nudge_inserted_and_claimed_after_hold_check_refuses_delete_and_preserves_hold | A separately committed nudge claimed after the initial check returns 409; rollback retains its audit, card and composer hold for both delete routes |
| Stale or missing destination permits deletion | Holding_state_without_a_current_destination_generation_allows_delete | Three holding states x stale generation/missing session x board/project delete succeed; the release route has empty IDs or 404 before deletion |

Card list and search use `limit` as a positive page size (default and ceiling
`max(1, Cards:MaxListResults)`, normally 500); zero/negative is 422 on `limit`.
Search trims `q`, requires 1–500 characters, and treats `%`, `_` and backslash
literally. Invalid `q` is 422 on `q`. Invalid GUID, enum, timestamp or integer
binding remains framework 400. A page token is opaque continuation data bound to
the endpoint, filters and effective limit; changed or malformed tokens are 422 on
`pageToken`. Each continuation rechecks matching membership and order in a short
Repeatable Read snapshot. If either changed, it returns 409 `card_page_changed`
with a restart instruction. Final pages have `truncated: false` and
`nextPageToken: null`; search repeats its full 64-bit `total` on every page.
`includeArchived=true` includes archived cards regardless of parent board/project
archival state. Reads scan matching metadata per page, and leading-wildcard text
search may scan the scoped cards; no text index is claimed. Use
`scripts/antiphon card list|search` for complete buffered enumeration.

> A move into an active column **does not start an agent** unless `spawn: true` (CARD-0051), and
> the orchestrator tick will not pick that card up either (CARD-0087).
>
> `GET /api/boards` and `GET /api/projects` hide archived rows unless `?includeArchived=true`
> (the same query name the board-detail endpoint already uses for archived cards). Archive is
> reversible hide, not delete; `scripts/antiphon prune-test-data` (dry run unless `--execute`) is the bulk front door.
>
> `GET /api/projects` leaves the card-file Git checks out (CARD-2928): each row's `cardFileWarnings` is `null`, meaning
> not checked (never "no warnings"). `GET /api/projects/{id}` runs them for that project on every read; nothing is remembered.

Shared pipeline definitions are named, versioned orders of stage roles. The board pointer
overrides the project default, which falls back to the code-owned Standard pipeline. The
definition's active revision changes for future card runs; existing runs stay pinned.

```text
GET    /api/pipeline-definitions[?includeArchived=true]  |  /api/pipeline-definitions/{id}
POST   /api/pipeline-definitions                       create a Custom definition and revision 1
POST   /api/pipeline-definitions/{id}/clone            copy the active revision into a Custom definition
POST   /api/pipeline-definitions/{id}/revisions        append an immutable revision and activate it
POST   /api/pipeline-definitions/{id}/archive | /unarchive
```

Revision stages are ordered `{role, bundleKey, allowedNext}` rows. Roles are the six
`AgentTaskRole` stages; bundle keys name shipping `stage-*` bundles; allowed next tokens
must name a stage in the same revision or `land`, `decide`, or `none`. Built-in definitions
may be cloned but not edited or archived. Archived definitions remain resolvable by existing
pointers; new pointer writes to them return 409. `scripts/antiphon pipeline-definition` exposes
list, get, clone, revise, set-board, and set-project.

### Agents and their sessions

`AgentEndpoints.cs`, `SessionEndpoints.cs`

```
GET    /api/agents  |  /api/agents/{id}    Bare list excludes archived workers. Detail by id always resolves.
GET    /api/agents?includeArchived=true      Full list for name/slug searches. Only archived workers have workerArchivedAt set.
GET    /api/agents?hideStoppedWorkers=true   Excludes stopped pool delegates even with includeArchived=true.
POST   /api/operator/worker-archive/{id}/restore   Operator token required. Preview by default. ?execute=true clears the mark and archive once without starting a session.
GET    /api/agents/{id}/specialist-routing   declared Check routing, exact primary alias, retained candidate reasons; null revision means no explicit chain
PUT    /api/agents/{id}/specialist-routing   { concurrencyToken: guid|null, enabled: bool, candidates: [{ agentKind, modelLevel }] }; 1-3 unique complete ClaudeCode/Codex pairs, primary-matching head; stale revision 409 specialist_routing_stale, invalid declaration 422
POST   /api/agents/{id}/specialist-routing/revalidate  { concurrencyToken: guid }; rotates qualification authorization only, never stamps Qualified or starts a process; disabled feature/configuration 409 specialist_routing_disabled
GET    /api/agents/definitions               the configured Agents:Definitions catalogue
GET    /api/agents/preamble-preset?provider=  telegram | slack (404 for anything else)
GET    /api/agents/bundles                   attachable instruction bundles (read-only; the catalog is code)
POST   /api/agents        POST /api/agents/draft        PATCH /api/agents/{id}    DELETE /api/agents/{id}
GET    /api/agents/{id}/incidents            AgentIncidentDto (Kind, Severity, Message, FailureReason, CreatedAt). `HumanNotifiedAt` is the digest-pager stamp on the `AgentIncidents` row, not an acknowledgement and not on this DTO — a second Critical `ChannelReplyLost` an hour later is a second page.
POST   /api/agents/{id}/start  |  /stop      start accepts optional `resetHerdrFailureHold: bool` (default false). A held dead agent returns 409 `herdr_supervision_held` before other guards; explicit true acknowledges durably before normal validation (even if validation then refuses), preserving the consumed-attempt pair. Already-live Start is idempotent and does not acknowledge. While a previous launch still owns a non-live session during cleanup, Start with a nonblank `prompt` returns 409 `standing_start_cleanup_pending`. No prompt was accepted or queued. Keep the original request and resend it once after cleanup if the agent is still eligible and idle. If a session is already live, send the work via `POST /api/sessions/{id}/messages`. Stop/attach do not clear the hold. Start also refuses 409 `remote_control_refused` when `remoteControl: true` on a kind whose catalog row is not Supported. Named herdr placement (`herdrTabLabel`) preflights `POST :17204/herdr/placement/check` and 409s with the runner code (`pane_occupied` / `herdr_tab_ambiguous` / `herdr_tab_invalid`) **before** enqueue; missing `herdr-named-tab-placement` is 409 `herdr_refused`. A post-preflight runner 409 fails the session row asynchronously.
POST   /api/agents/{id}/attach-herdr         bind a standing Herdr agent to an existing operator pane `{ "paneId": "w2:p3" }`. 409 `herdr_refused` / `session_active` / `herdr_kind_mismatch` / `herdr_pane_bound` / `herdr_native_id_unknown` / `herdr_transcript_not_found` / `herdr_pane_changed` / `session_id_taken`; 404 `herdr_pane_not_found`; 503 `herdr_unreachable`. Stop on an attached session detaches.
POST   /api/herdr/pane-disposals/preview    independent read-only inspection; requires exact paneId and at least one full expectedSessionId/expectedNativeSessionId UUID. Two-minute preview; guardMode=antiphon-best-effort, atomicClose=false. Ownership refusal has an empty previewId and requires fresh inspection after Stop.
POST   /api/herdr/pane-disposals            { operationId, previewId, reason }; explicit best-effort check-then-close. 200 Closed/AlreadyAbsent, 409 refusal, 503 unavailable/Unknown with operationId/receipt. External changes after the final check can race unconditional close.
GET    /api/herdr/pane-disposals/{operationId} durable receipt/reconciliation, or 404; Unknown is never destructively replayed. Runner equivalents are /herdr/pane-disposals (no /api), plus GET /herdr/pane-disposals/previews/{previewId} for immutable ownership lookup. Command: scripts\antiphon.cmd herdr-pane inspect|dispose|status; dispose requires --execute. Ordinary Stop still detaches.
POST   /api/agents/{id}/ensure-directory     create the agent's configured working directory (CARD-0214 readiness `create-directory` fix). Idempotent. 404 if the agent is missing; 422 if mkdir fails. Never takes a path from the caller.
POST   /api/agents/{id}/queue   PATCH /api/agents/{id}/queue   DELETE /api/agents/{id}/queue/{cardId}

POST   /api/sessions                         launch an interactive session
GET    /api/sessions/{id}/buffer             the screen mirror
GET    /api/sessions/{id}/transcript         normalized transcript entries; ?since={sequence} the ones after it, or ?last={n}&before={sequence} one page of the newest (1 to 5000, `hasEarlier` when older ones are left; 422 with since); keys and passwords of a known shape are hidden here and in the live push (best effort)
GET    /api/sessions/{id}/transcript/trace?format=otlp|jsonl&content=true  the same stored entries as one OTLP/JSON (default) or JSONL trace (GitHub #147): trace id = session id, root invoke_agent {definition}, chat / execute_tool spans and compaction, prompt, thinking and turn-end events; text only with content=true (redacted, capped); no-store; 404 unknown session, 422 other format. Span model: features/012-review-engine/api.md "Transcript traces"
POST   /api/sessions/{id}/input              type into the session. 409 input_delivery_unknown: the keys may
                                             already have reached it, do not send them again. 503
                                             input_not_sent: nothing was sent (CARD-2807). 413
                                             input_too_long: nothing was sent, and a second try does
                                             not help (CARD-2815).
GET    /api/sessions/{id}/commands           the slash-command catalogue for this session
GET    /api/sessions/{id}/messages           the delivery queue
GET    /api/sessions/{id}/pending-notes?since={sequence}&limit={n}  pending notes after since, read only (CARD-1591)
POST   /api/sessions/{id}/messages           enqueue (Now / WhenIdle). Now: 409 input_delivery_unknown as below;
                                             read the session's transcript, and its queue, which keeps
                                             a message whose Enter was withheld and finishes it (CARD-2821).
                                             If a person's unfinished text holds the Enter back, the detail
                                             says so, and for how long at most (CARD-2822).
                                             409 without a code while Grok works on a turn: nothing was
                                             sent or queued. Use WhenIdle (CARD-2825).
                                             503 input_not_sent: nothing was sent or queued, because the
                                             runner was away or the screen held input (the detail says why).
                                             413 input_too_long: the same, and a second try does not help.
                                             WhenIdle with interruptCurrentTurn=true requests one guarded
                                             Ctrl+C for the current standing Grok session (CARD-2824).
                                             Reuse requestId (GUID) for retries. The response includes
                                             interruptWritten, interruptedPromptSequence when work may be
                                             lost, and refinementDelivered. Combining with Now returns 422.
                                             An ineligible target returns 409 before enqueue.
DELETE /api/sessions/{id}/messages/{messageId}
POST   /api/sessions/{id}/messages/prune     cancel a session's stale notes in one call (CARD-2878); without `confirm` it only
                                             counts: { olderThanHours?: 24, include?: [Ui|Channel|Mention|Scheduled|
                                             OpenTask|OpenLanding|FailedLanding|Instructions|SupervisionNotice],
                                             confirm?, reason? }. A repeated confirmation: `alreadyDone`. The session's own X-Antiphon-Task-Token or
                                             X-Antiphon-Operator-Token. 409 queue_prune_changed carries a fresh `preview`;
                                             409 session_queue_busy: try again. See ops-http.md
GET    /api/sessions/{id}/messages/canceled?since={sequence}&limit={n}&unread={bool}  canceled messages with text; `record`
                                             says who pruned or abandoned one and why (null for a single DELETE);
                                             `unread=true`: only notes about a task whose result nobody has read
POST   /api/sessions/{id}/messages/{messageId}/abandon  { "reason": "..." }; X-Antiphon-Operator-Token required
POST   /api/sessions/{id}/messages/{messageId}/send-now
                                             Promote this pending row. 200 includes lastDelivery
                                             when this call confirms delivery or recovers a receipt.
                                             409 when held, unconfirmed or no longer pending. Behind a
                                             person's unfinished text the row waits for its end, at most
                                             until 10 minutes after the last key (CARD-2822). While Grok
                                             works on a turn the row waits for its end (CARD-2825).
                                             409 input_delivery_unknown: the message may already have
                                             reached the session. Do not send it again (CARD-2797).
                                             503 input_not_sent: nothing was sent, the row stays.
                                             413 input_too_long: nothing was sent and no try can send
                                             it. The row stays, so delete it (CARD-2815).
POST   /api/sessions/{id}/expectation-hold/release  { "reason": "..." } (required); audited release of an expectation-watchdog composer hold (CARD-0650). Needs X-Antiphon-Operator-Token (403 operator_token_required otherwise); the audit names the authenticated operator. Types nothing; 422 without a reason, 404 unknown session, 200 with the released nudge ids (empty when nothing held).
GET    /api/expectation-watchdog?boardId=<guid>&skip=0&take=20  read-only CARD-0650 status: directive/config faults, scan freshness, lane counts, paged episodes and nudge receipt/answer/operator evidence. boardId is required; task and capability tokens are constrained to their board/project. No channel address, transcript body or send/ACK route is returned.
POST   /api/sessions/{id}/resize  |  /resume  |  /kill
```

The delivery queue lists Pending rows and Sent rows with a null verdict and at least
one attempt. `deliveryUnconfirmed`, `deliveryAttempts`, `lastDeliveryStartedAt` and
the existing body identify uncertain delivery. Unconfirmed Sent rows offer operator
abandonment, never send-now. POST abandon requires a trimmed reason of 1–1000
characters and the same operator header as expectation-hold release (403 without
it). It returns `{sessionId,messageId,status:"Canceled",canceledAt,warning}`;
the warning says the message may have been delivered and cannot be recalled.
Status cancellation and the permanent AuditRecord (message/session, actor, reason,
time) commit together. Retries of an already-abandoned retained row preserve the
original audit/time. Pending, confirmed, zero-attempt and ordinary-cancelled rows
return 409 `queue_abandon_not_unconfirmed`; use DELETE for ordinary Pending
cancellation. Unknown/wrong-session ids return 404, invalid reasons 422.
Abandon sends no terminal input. Later transcript prompts remain recorded but do
not resurrect the cancelled row. Attention retains an actionable ParkedMessage
for unresolved Sent rows without an incident age cutoff, including stopped/failed
sessions; its actions are OpenAgent and AbandonMessage. The switch 409 names the
blocking ids, queue route and exact resolution action.

`PATCH /api/agents/{id}` is where `alwaysOn`, `kind`, `tuiProfileId`, `modelId`, `launchEnv`,
`bundleKeys`, `replyStyle`, `systemPromptAppend`, `sessionBackend`, `herdrWorkspaceLabel` and
`herdrTabLabel` are set (null leaves a label unchanged; empty string clears it) — style keys on
`bundleKeys` are 422 — and where the herdr pairing gate fires
(`409 herdr_refused`) and where the remote-control capability gate fires
(`409 remote_control_refused` on a kind whose catalog row is not Supported — ClaudeCode only
today). See [herdr-sessions.md](herdr-sessions.md). `POST /api/agents/{id}/start` and
`POST /api/cards/{id}/spawn` refuse with the same `remote_control_refused` code when the caller
explicitly asks for remote control on a non-capable kind.

Attach an existing herdr pane (CARD-0213) — standing agents only, no rename, no launch note:

```
curl -s -X POST http://localhost:17202/api/agents/{id}/attach-herdr \
  -H "Content-Type: application/json" \
  -d "{\"paneId\":\"w2:p3\"}"
```

### Delegation

`AgentTaskEndpoints.cs` — the API behind `scripts/antiphon delegate`.

```
POST   /api/agent-tasks                      create (CreateAgentTaskRequest)
POST   /api/agent-tasks/caller-notes/collect  {limit}: lease and return the token session's oldest held notes, remaining count (CARD-2719)
POST   /api/agent-tasks/caller-notes/ack      {ids, leaseUntil}: mark notes that page handed out, still untyped, as received; the rest come back notTaken (CARD-2719)
GET    /api/agent-tasks/current-assignment   own assignment for a task credential sent as X-Antiphon-Task-Token. A recognized session credential returns state not-applicable, with null taskId and attempt. The route takes no task, session or runner selector and sends Cache-Control: no-store.
                                            200 { taskId, attempt, state } with state Dispatched, Working or Blocked. A valid credential without work returns null taskId and attempt with state unassigned. A settled task credential returns null taskId and attempt with state ended.
                                            Missing or unrecognized delegation credentials return 401 or 403. BYOA keys are denied.
GET    /api/agent-tasks                      list envelope `{ scope, items, excluded }`. Query:
                                             rootId, status (comma list of AgentTaskStatus),
                                             includeChecks (bool, default false; hides Check,
                                             Distill, and Diagnose specialist rows), since (ISO
                                             instant), landPending (bool, default false; true
                                             requires LandRequestedAt or LandStartedAt non-null,
                                             composed with status/since/includeChecks and scope;
                                             exclusions count only filtered rows), projectId, boardId, unscoped
                                             (`exclude` default when a scope id is present,
                                             `include`, `only`). `since` keeps every non-settled
                                             row regardless of age and trims only settled rows by
                                             CompletedAt. Omitting projectId/boardId returns every
                                             board (`scope` is null, `excluded` is zeros). In-repo
                                             production list callers are the web client
                                             (`client/src/api/agentTasks.ts`),
                                             `scripts/antiphon checkpoint-task` (Working/Dispatched
                                             occupancy) and `scripts/antiphon prune-test-data`
                                             (open-task safety); `scripts/antiphon delegate` does not list.
                                             Status names are case-insensitive
                                             (`working` == `Working`); an unrecognised value,
                                             including an undefined number, is `422
                                             validation_failed` with `errors.status` naming it,
                                             and a comma list with one bad entry is refused whole
                                             (CARD-0546). An unrecognised query key is `400
                                             unknown_query_parameter` naming the key and listing
                                             the supported set. `unscoped` without a scope id is
                                             `422 validation_failed`. A known board whose project
                                             is not `projectId` is `422 scope_conflict`. Each row
                                             carries projectId/projectName/boardId/boardName/
                                             scopeSource (`Task`/`Card`/`None`). A PowerShell
                                             caller reads `.items` off the envelope.
GET    /api/agent-tasks/{id}                 {id} accepts the 8-char short id.
                                             With a workspace slot, workspaceSlot includes slotId,
                                             generation, releasedAt (null while owed) and revision.
                                             A timestamp includes operator accounting.
                                             `session` is read-time liveness: sessionId,
                                             status, working, lastSeenAt, endedAt,
                                             lastTranscriptAt. Null without a session row.
                                             Working is transcript-derived for Running sessions.
                                             Blocked tasks include `blocked`
                                             (`BlockedContextDto`): kind, round,
                                             isolated question, prior rounds,
                                             canAnswer, plus CARD-0294 `reason`,
                                             `authority`, `canContinue`.
                                             Detail also exposes `standingAuthority`
                                             and `autoContinueOnWait`, and CARD-0331
                                             `landRequestedAt`, `landStartedAt`,
                                             `landAttempt` (a pending land without
                                             reading events).
GET    /api/agent-tasks/{id}/watch           receipt-free watch status. Accepts a GUID or
                                             8-character task ID. Requires an authenticated
                                             viewer or a valid delegation token, under the
                                             normal instance sign-in gate. Task and session
                                             tokens can only watch their own children.
                                             Returns summary, nextStage, nextHandoff,
                                             verdictAttempt and progressEvidence. Handoff
                                             and classification come from the current report
                                             settlement when it can be identified. Polls leave
                                             report and distillation read receipts untouched.
GET    /api/agent-tasks/summary              counters (active, blocked, runs, totalCostUsd,
                                             byStatus) with the same projectId/boardId/unscoped
                                             predicate as the list. Omitted scope is fleet-wide
                                             and independent of the list window. Specialists stay
                                             hidden.
POST   /api/agent-tasks/{id}/commit          gated commit of named paths (task-token caller).
                                             Body `{ paths, message }`. 200 `{ sha, files }`.
                                             Paths is a required nonempty array of explicit repository-relative
                                             file paths. Missing/null/empty or malformed selections are 422
                                             before lease admission or Git mutation; no whole-tree default.
                                             409 codes: ignored_path_staged, ignore_rules_changed,
                                             nothing_to_commit, repository_busy, commit_failed.
                                             403 `delegation_token_required` / `commit_on_settle_never`.
                                             503 `commit_inspection_pending` means the commit succeeded:
                                             `{ committed: true, operationId, sha? }`; files are unknown.
                                             Recover that operation before another POST.
GET    /api/agent-tasks/{id}/commit/{operationId} read-only recovery, same task token required.
                                             200 `{ sha, files }` for the exact task/operation trailers,
                                             even after HEAD advances or policy is disabled. 404 no match;
                                             503 inspection unavailable/ambiguous. Never commits or pushes.
POST   /api/agent-tasks/{id}/cancel  |  /retry  |  /escalate
                                             /retry takes an optional body `RetryAgentTaskRequest`
                                             `{ abandonCommitRecovery: false }` (absent body = false).
                                             Every requeue (retry, reroute, escalate) of a task holding an
                                             unresolved commit-recovery obligation is 409
                                             `commit_recovery_pending` with `obligationEventId`,
                                             `settlement`, `startedAt`, `holdExpiresAt` (CARD-0547);
                                             `abandonCommitRecovery: true` on /retry records a
                                             `CommitRecoveryAbandoned` event and requeues.
                                             /escalate, and /retry of a task not governed by a
                                             chain or pin, are 409 `model_disabled` (the create
                                             body) when the alias the dispatcher would launch is
                                             held (a pinned agent's ModelId or a specialist's
                                             alias wins the tier). Nothing is killed or changed
                                             (CARD-1490).
                                             /retry and /escalate of a task whose session, ended or
                                             live, may keep a process on its runner change nothing
                                             (CARD-2798): 409 `standing_resume_target_active` when the
                                             runner reports it alive (the text names the route that
                                             ends it), 503 `standing_resume_runner_unavailable` when
                                             the runner does not answer or a stop is still owed or on
                                             its way (send the same request again), 409
                                             `standing_resume_runner_unverified` when it is retired or
                                             not configured. Optional `acceptUnverifiedRunner: true`
                                             (operator token) overrides the last two.
                                             A /retry that repeats a launch failure is Blocked. If the
                                             old session has no proven end, it is 409
                                             `launch_failure_repeat` instead: nothing is stopped or
                                             changed. Create a task with a changed goal or another
                                             agent kind.
POST   /api/agent-tasks/{id}/reply           answer a Blocked delegate's question.
                                             Body `ReplyToAgentTaskRequest`:
                                             `message`, optional `round` (stale
                                             guard, 409 if the question moved on),
                                             optional `origin` (`Web` default;
                                             `scripts/antiphon delegate` sends `Cli`).
                                             An open question of a working agent is answered at
                                             once: 409 `input_delivery_unknown` and 503
                                             `input_not_sent` as for send-now (CARD-2797),
                                             and 413 `input_too_long` (CARD-2815).
POST   /api/agent-tasks/{id}/continue        replay the standing authority given at
                                             dispatch as the answer (CARD-0294 S1).
                                             Body `{ origin?: "Web"|"Cli" }`
                                             (default Web). 409 `not_blocked` /
                                             `not_a_question` / `no_authority`.
                                             Returns `AgentTaskSummaryDto` like
                                             `/reply`.
POST   /api/agent-tasks/{id}/refine          steer a running delegate without cancelling it
                                             Body `{ message, now?: boolean }`. The default waits
                                             for idle or folds the text into a queued task's brief.
                                             `now: true` (CLI `delegate refine --now`) promotes the
                                             same marked row without interrupting the active turn.
                                             200 with refinementDelivered="delivered" on confirmation.
                                             409 if the task cannot take input or delivery is held or
                                             unconfirmed. Check status before any further action.
                                             Do not combine now with interruptCurrentTurn.
POST   /api/agent-tasks/{id}/distillation/feedback
                                             CARD-0330: flag a distillation.
                                             Body `{ verdict: "Good"|"Lost"|"Noisy", note? }`.
                                             409 if the task has no distillation row.
                                             `scripts/antiphon delegate flag <id> --verdict Lost|Noisy|Good [--note]`.
GET    /api/distillations                    CARD-0330 ledger. Query: since, outcome,
                                             feedback, limit (default 50, max 200).
                                             Joins raw and distilled texts from the task.
GET    /api/distillations/stats              CARD-0330 counts by outcome/feedback/stamp,
                                             ratio quantiles, top missing-anchor classes,
                                             FullReadAt rate. `scripts/antiphon distiller --stats`.
POST   /api/agent-tasks/{id}/handoff-actions  record an explicit caller observation (200).
GET    /api/agent-tasks/{id}/handoff-actions  read action snapshots and observation history (200).
POST   /api/agent-tasks/{id}/handoff-actions/{actionId}/child  keyed child request/recovery (200).
POST   /api/agent-tasks/{id}/review-evidence/corrections  attach validated execution to a Review (200).
POST   /api/agent-tasks/{id}/finding         CARD-0272: orchestrator override of a stage
                                             finding. Body `RecordStageFindingRequest`:
                                             `stage` (name, not ordinal — unknown is 422),
                                             `found` bool, optional `detail`, optional
                                             `reviewedSourceSha` (Review Clean only; 422
                                             otherwise). Writes a `Source=Orchestrator`
                                             `StageOutcome` row that supersedes the latest
                                             for that (task, stage). Optional nullable
                                             `reviewedSourceClean` requires an explicit
                                             `reviewedSourceSha` and never copies a prior
                                             assertion. `scripts/antiphon delegate finding <id>
                                             --stage … --found "…"` / `--clean`
                                             [`--reviewed-source-sha`]
                                             [`--reviewed-source-clean <bool>`]. Status and
                                             stage-outcome DTOs expose the nullable field.
POST   /api/agent-tasks/{id}/land            queue an explicit land of a Succeeded Worktree task
POST   /api/agent-tasks/{id}/land/v2         same handler as `/land` (CARD-0495). New CLI
                                             callers POST only `/land/v2` after `GET /api/version`
                                             advertises exact `land-v2`. An old process has
                                             no v2 route (404/405, never redirected to `/land`).
                                             Body `{ expectedSourceSha, reviewEvidenceId?,
                                             adoptFromTaskId?, recoverReviewedSource?, verify?,
                                             ignoreKnownBrokenTarget? }`.
                                             `ignoreKnownBrokenTarget: true` (CARD-1995,
                                             `scripts/antiphon delegate land --ignore-known-broken-target`) clears
                                             the recorded broken targets so this land builds
                                             instead of a `target_build_broken` refusal.
                                             `adoptFromTaskId` lands a reviewed source through
                                             the original owner; `recoverReviewedSource` uses
                                             the owner's own reviewed branch. Fresh work requires a full
                                             40/64-hex SHA (422 without it). Optional
                                             review evidence must match subject/SHA/ref/repo
                                             and assert `reviewedSourceClean=true` (409
                                             `review_evidence_source_not_clean` otherwise).
                                             Pending identity is immutable. 202
                                             `{ status: "queued" | "requeued" }`; git
                                             runs in the background after remote-source
                                             freshness. Outcomes: `Landed`
                                             (publication confirmed, cleaned), `AlreadyPresent`
                                             (exact remote containment; cleanup separately
                                             reported), `LandedWithResidue`
                                             (publication confirmed, cleanup left residue;
                                             re-POST to retry cleanup), `LandingCleanup`
                                             (cleanup result for an existing publication;
                                             never a second publication), `LandRefused`
                                             (publication refused/unconfirmed; local target
                                             may have advanced). GET task detail includes
                                             structured `landing`/`landRequest`/`reviewEvidence`:
                                             approved original vs verified SHAs, remote source,
                                             publication, cleanup
                                             and reason. New landing events also carry
                                             nullable landingOperationId, landingPublication,
                                             landingCleanup and landingMode snapshots;
                                             legacy events have no inferred receipt.
                                             409 if a land is
                                             running in this server now (never for a
                                             request no process holds).
GET    /api/stage-outcomes                   CARD-0272 per-stage hit rate vs. cost. Query
                                             `since`, `until`, `stage` (name), `cardId`
                                             (guid), `latestOnly` (default true — one row
                                             per (task, stage), the latest superseding any
                                             orchestrator override). Returns
                                             `StageOutcomeListDto`: `rows` plus `summary`
                                             (one `StageOutcomeSummaryRowDto` per stage —
                                             runs, found, clean, skipped, failed,
                                             unreported, hitPercent = found/(found+clean),
                                             usdSpent, usdPerFinding, serverSecs). Stages
                                             are `Rebase`/`Verify`/`Cleanup`/`Review`/
                                             `FollowUp`/`Deploy`. `scripts/antiphon stage-value-report`
                                             wraps this as a table.
GET    /api/agent-tasks/areas?directory=     the repo's named areas (antiphon.areas.json)
GET    /api/agent-tasks/pipeline             fleet-wide across every board when no query is set. `?projectId=<guid>` and `?unscoped=true` are mutually exclusive and filter tasks, ready rows and the investigate backlog the same way; a scoped read still returns that scope's policy when it has no tasks. Unknown project is 404. A malformed GUID, `unscoped` other than `true`, or both parameters is 422. Host summaries stay fleet totals (`scope: fleet`, `hostSummaryScope: fleet`) and are not project admission. `concurrencyScopes` carries each represented project's effective policy, sources, revisions, and open/parallel/queued counts with nonnegative remaining and explicit overage; the null bucket is included on the fleet read. `recommendedInFlight` is the effective global role value on a fleet or null-bucket read, and that project's role value on a project read. `atOrAboveRecommendation` uses that same global role value on the fleet, and the project's combined parallel bound when the read is scoped. The GET does not seed settings, clear pins, or change tasks. Queued queueReason is one of sharedCheckoutLease, siblingLandInFlight, routingPinNotBefore, repositoryLease, remotePrep, siblingInspection, projectParallelLimit, roleParallelLimit, hostBudget, concurrencyCap, awaitingDispatch. `siblingInspection` is a current stint whose dominant class is same-card base inspection and leaves heldBy empty. `repositoryLease` and `remotePrep` follow that same dominant class, and a prepared workspace stays `awaitingDispatch`. `projectParallelLimit` and `roleParallelLimit` are SeparateQueues dispatch holds and do not replace a lease, sibling land, or dated pin. Advisory in-flight / queued / blocked / ready snapshot. repositoryLease names heldBy from the current-stint lease sentence (the owner task, else the holder of a running land on the same repository). remotePrep names heldBy from the preparer's BehindTaskId, the current push-gate holder while the task waits for its push turn, read under the gate lock and copied by the pipeline status read at read time (CARD-1093, CARD-1100). It is null when that task is pushing or mirroring, and null while the holder is empty. The preparer push is `git push origin <branch>` with no `-u`, so the desktop task branch does not track origin. `maxConcurrentTasks` and `inFlightAgainstCap` describe the local host only; `hosts` gives each host's in-flight count and effective/configured/declared limit. In-flight, queued and blocked rows carry agentKind / modelLevel; in-flight and queued also carry workspace. Ready rows sit on the stage named by a settled stage-role task's `next:` handoff (`Investigate`/`Plan`/`TestDesign`/`Code`/`Review`) and carry `sourcePlanTaskId`, `sourceRole`, `deliverablePath`, `handoff`. A Succeeded Plan with `NextStage` unset and a verified `docs/superpowers/plans/` deliverable still yields a Code ready row (CARD-0146 S4 legacy). `land`/`decide`/`none` produce no ready row. CARD-0881: the response also carries `runners` (the `GET /api/session-runners` rows, fleet-wide on every read) and `runnerDefaults` (the `GET /api/runner-defaults` body; null before the first import), and each `hosts[]` row adds `remaining` = max(0, effectiveLimit − inFlight), null when the effective limit is unknown. With `/api/agent-tasks/pipeline?projectId=<guid>` this is the one effective-settings read before dispatch; it is a snapshot, not a reservation.

The same response has `investigateBacklog: { total, items }`: up to five fresh Backlog candidates across live boards, ranked by the dispatcher's full card key `(rank, position null last, dueAt null last, createdAt)`, then board/card GUID for exact ties. `total` counts all eligible cards before the five-item limit. Each item carries `cardId`, `boardId`, board-scoped `identifier`, `title`, derived `rank`, and nullable `position`. Cards already owned by a session, archived or terminal, marked `post-land-verification`, or bound to an open or succeeded pipeline-stage task are omitted. Failed/canceled history alone does not omit one. Formal `ready` rows remain separate and are ordered by the same card key, then ready age and board/card GUID; each exposes `rank`. The ordering is advisory: WIP, scope and human decisions still govern dispatch. Semantic coverage by a different landed card is an operator check against the card thread and closure evidence, not inferred by this response.
POST   /api/agent-tasks/worktree-residue/preview   CARD-0459 inventory only (projectId/boardId). Never deletes.
POST   /api/agent-tasks/worktree-residue/runner-retention/{runnerId}/preview  CARD-1677 one DryRun retention tick for an allow-listed runner. Never executes; CARD-1804 a request abort finishes its run tick_cancelled.
POST   /api/agent-tasks/worktree-residue/runner-retention/{runnerId}/execute  CARD-1794 operator-only one-shot Execute retention tick for an allow-listed runner; CARD-1796 202 { runnerId, runId }, tick runs in the background, 409 tick_in_progress while another tick runs (CARD-1804: in any server process on the database); the run exists at the 202 and always gets finishedAt.
GET    /api/agent-tasks/worktree-residue/runs/{runId}  durable run/candidate page (`page`).
POST   /api/agent-tasks/{id}/worktree-retirement  record NoFurtherWorkspaceUse release. Does not delete.
POST   /api/agent-tasks/{id}/sync-debts/{debtId}/abandon  operator only, AbandonSyncDebtRequest
DELETE /api/agent-tasks/{id}/worktree-retirement/{retirementId}  revoke only before claim/intent.
```

`CreateAgentTaskRequest` (`server/Application/Dtos/AgentTaskDtos.cs`) is the biggest body in the
API and is fully commented in place. The fields that change behaviour most: `role`, `kind`
(`Worker` / `Orchestrator`), `modelLevel`, `agentKind` (ClaudeCode / Grok / Codex — see
[agent-kinds.md](agent-kinds.md)), `workspace`, `workingDirectory`, `scope`, `followUpOnTask`,
`expectedMinutes`, `envOverride`, `ignoreSubscriptionQuota`, `ignoreModelDisabled`,
`ignoreRoutingPin`, `ignoreConcurrencyLimit` (CARD-0147; omits the create-time project/role cap for this request only), `commitOnSettle` (`Never`/`Always`/`Agent`; omitted inherits project then `Delegation:CommitOnSettle`; `--no-commit` sends Never), `authority` (CARD-0294 standing authority, ≤ 2000 chars; `autoContinue: true`
is 422 `auto_continue_not_available` and is not stored — when the task blocks on a question, use continue or reply). `mergeTargetRef` is the landing target, never a
worktree base. Fresh card-bound Worktrees default to `requestedWorktreeBaseMode: Auto`:
creation returns `worktreeBase` with the observed decision, source task/branch/full SHA,
warnings and inspection counts. `worktreeBaseTask` selects a same-card source task;
`freshWorktree: true` requests the target base. The two overrides are exclusive. A
divergent automatic choice is 409 `worktree_base_ambiguous`; an invalid requested source
is 422 `worktree_base_source_invalid`. Detail records `worktreeBaseRequestedRef`,
`requestedWorktreeBaseMode`, `requestedWorktreeBaseTaskId`, `worktreeBasePreviewJson`,
`worktreeBaseRef`, `worktreeBaseSource`, `worktreeBaseTaskId`, `worktreeBaseBranch`, and
`worktreeBaseSha`. Dispatch rechecks the selection before creating a distinct task branch.
`AgentTaskLandNotifications` also carries `DispatchBase` notes with a null `RequestId`.

`role` is `AgentTaskRole`. Dispatchable: `Investigate`, `Plan`, `TestDesign`, `Code`, `Review`,
`Debug`, `Coverage`, `Docs`, `Commit`, `Test`, `Deploy`, `Merge`, `Custom`. Specialists `Check`,
`Distill`, `Diagnose` stay hidden unless `includeChecks`. Pipeline stages (CARD-0146) are
`Investigate`, `Plan`, `TestDesign`, `Code`, `Review`.

> `POST /api/agent-tasks` can refuse with **409 `subscription_quota_low`** (CARD-0136). That is a
> launch refusal, not a warning attached to a launch that already happened. Retry with
> `ignoreSubscriptionQuota: true`, or pick another `agentKind`/agent. The dispatcher never refuses;
> it only records an informational warning.
>
> It can also refuse with **409 `concurrency_limit`** (CARD-0147 / CARD-0366) when a new non-specialist task
> would push its project scope past `Delegation:MaxOpenTasks` (default 6) or that role within the project past
> `RolePolicy[role].RecommendedInFlight` (default 1; Code and Review default 2). Queued, Dispatched and Working count; Blocked
> does not; specialists and live follow-ups are exempt; tasks with no project scope form their own bucket.
> The `concurrency` extension names the axis, `projectId`, the occupants (same project only), and
> `override: "ignoreConcurrencyLimit"`. Retry with `ignoreConcurrencyLimit: true` only when `population` is `open`, `canOverride` is true, the axis is `absolute`, and no listed occupant is in the stage you are dispatching; a same-stage collision defers. That records a Warning and still does not raise `MaxConcurrentTasks`.
>
> It can also refuse with **409 `review_round_limit`** (CARD-2152) when a Review declares round 4 or
> more, or declares no round on a card that already has three Succeeded Review tasks. Do not retry
> the same create. Re-slice with a fail-closed or subtractive repair and land that slice, or ask the
> operator. A further Review whose goal carries its own line `operator-decision: review-round-limit`
> is admitted, and the warning records that decision.
>
> It can also refuse with **409 `provider_sign_in_required`** (CARD-0324) for a registry-Grok
> create whose `GROK_HOME` has no usable `auth.json`. The problem-details extension carries
> `agentKind`, `grokHome`, and `remedy: "grok login"`. Retry with `allowUnauthenticatedProvider:
> true` (`scripts/antiphon delegate create --allow-unauthenticated-provider`) to queue anyway; the dispatcher still
> fails the task if the store is empty at launch. Never silently reroute. Profiles that
> authenticate with an API key (the standing `gkp` path) are not probed.
>
> It can also refuse with **409 `model_disabled`** (CARD-0022 / CARD-0309) when that kind/alias is
> on an active `ModelAvailabilityHold`. The detail lists remaining aliases (`available: opus,
> sonnet, …`); the `modelAvailability` problem-details extension carries `kind`, `modelAlias`,
> `disabledUntil`, `source`, and `available`. `ignoreModelDisabled: true` on **create only** queues
> the task; the dispatcher still skips it until the hold clears. Start never honours the flag.
> When a Required routing pin ends in this 409, the detail adds a coda that the list does not
> satisfy the pin — do not silently pick from `available`. Routing: see **The matrix governs an ordinary Worker dispatch; a pin is the exception** in
> [orchestration-loop.md](orchestration-loop.md#2-tiers).
>
> Create may also send **`complexity`** (`Hard`/`Medium`/`Easy`) and **`refuseIfExhausted`**
> (CARD-0090 / CARD-0332). Combined with explicit `agentKind`/`modelLevel` or with `ignoreModelDisabled` is
> 422. The walk reads the `(role, complexity)` cell, then the any-role row, then the config
> default. A Required pin with one effective candidate applies single-target 409 checks on
> exhaustion, including a forbid-only pin over a default row (C1250 V17 D1). Other exhausted
> chains insert the task **Blocked** (201 Created; status code not covered by a test) unless `refuseIfExhausted` is true,
> which is **409 `routing_exhausted`** with a `complexityRouting` extension. Auto-over-Human
> chain writes are **409 `complexity_chain_human`**. An Auto PUT to a role cell is the same 409
> when the any-role row for that complexity is Human (write it as Human, or clear the any-role
> row).
>
> With an explicit `complexity`, a forbid-only Required pin and one Codex row, an
> Orchestrator create is refused **409 `routing_exhausted`** and no task row is written
> (CARD-1271; `RequiredSingleCandidateRefusalTests` V-1).
>
> Routing pins (CARD-0305, CARD-0322) can also refuse create with **409 `routing_pin_conflict`**
> (explicit kind/level/agent disagrees with a Required pin; a kind/level conflict lists every
> candidate) or **409 `routing_pin_forbidden`** (resolved alias is on the stage pin's forbid list).
> **409 `routing_pin_human`** is a PUT refusal (Auto PUT onto an active Human row), not a create
> refusal. `ignoreRoutingPin: true` is one-shot
> and does not clear the pin; it is not `ignoreModelDisabled`. A walked multi-candidate pin that
> exhausts is **Blocked** (or 409 `routing_exhausted` with `refuseIfExhausted`).

```
GET    /api/runner-defaults
PUT    /api/runner-defaults                           expectedRevision, globalRunnerId, kindDefaults, reason, provenance
GET    /api/runner-defaults/revisions?beforeRevision=&limit=
GET    /api/dispatch-concurrency                      seed, overrides, effective, nullProject, supportedRoles, ranges, revision, occupancy
PUT    /api/dispatch-concurrency                      expectedRevision, overrides, reason, provenance; expectedGlobalRevision optional
GET    /api/dispatch-concurrency/revisions?beforeRevision=&limit=
GET    /api/projects/{projectId}/dispatch-concurrency  overrides, inherited, effective, revision (0 without a row), globalRevision, occupancy
PUT    /api/projects/{projectId}/dispatch-concurrency  expectedRevision, expectedGlobalRevision, overrides, reason, provenance
GET    /api/projects/{projectId}/dispatch-concurrency/revisions?beforeRevision=&limit=
GET    /api/session-runners                           desktop plus every configured runner
GET    /api/hosts                                     local and configured runner budgets, occupancy, availability and revision
PUT    /api/hosts/{hostId}/budget                     maxInFlight (0–512 or null to clear), reason (required)
GET    /api/session-runners/desktop/workspace-slots   Operator token. The direct runner's slot ledger (slots, open quarantines).
POST   /api/session-runners/{runnerId}/workspace-slots/{slotId}/release-terminal
       Operator token. Send taskId, generation, revision, reason and optional requester.
       200 returns the same target and outcome released or quarantined. Invalid input 400,
       unauthorized 403, missing task 404, held or changed 409, unavailable 503.
POST   /api/session-runners/{runnerId}/workspace-slots/release-authority
       Runner secret. The runner sends lease, epoch and requestId while holding its mutation lock.
       200 returns requestId, permitted and optional reason. Missing or invalid secret returns 403.
GET    /api/session-runners/{runnerId}/capacity       declared capacity, server bound, effective limit and occupancy
PUT    /api/session-runners/{runnerId}/capacity       capacity, reason (required); live runner push
GET    /api/session-runners/slots/release-intents?runnerId=&sessionId=&after=&limit=  pending intent page (operator token)
GET    /api/session-runners/slots/release-intents/{intentId}        incident history (operator token)
POST   /api/session-runners/slots/release-intents/{intentId}/close  RunnerSlotIntentCloseRequest (operator token)
GET    /api/hosts/stats                               latest per-host sample, rollups, state, Antiphon counts
GET    /api/hosts/{hostId}/stats/series?metric=cpu&window=30m
GET    /api/hosts/{hostId}/occupancy-samples?from=&to=&limit=   read-only occupancy audit, newest first (CARD-1079)
```

For the release intent closure procedure, see [Close a runner slot release intent](ops-http.md#close-a-runner-slot-release-intent-card-2078).

Dispatch concurrency routes (CARD-0505; Settings → Concurrency UI, CARD-0506, in
[orchestration-loop.md](orchestration-loop.md#concurrency-settings-tab-card-0506)). Each row states
what the named `DispatchConcurrencyWireTests` method asserts:

| Behaviour | Test |
|---|---|
| Global GET returns revision 1 with seed `origin` `startupConfiguration`; PUT with `expectedRevision` 1 returns 200 and revision 2; a later GET returns revision 2 | `Global_get_put_roundtrip` |
| Project GET without a row returns `revision` 0 and `globalRevision` 1; PUT returns 200 and leaves another project at revision 0; PUT `overrides: {}` returns revision 2; unknown project GET and PUT are 404 and create no row | `Project_get_put_clear_roundtrip` |
| On a store already initialized by a global read: 19 listed bodies (missing, duplicate, unknown or wrong-type field; blank or 401-character reason; unknown provenance; `maxParallel: 0`; `mode` null or numeric; non-object `overrides`; malformed JSON) are 422 `validation_failed` and leave the settings rows and revision count unchanged; unknown project PUT is 404 with the same fingerprint | `Missing_fields_invalid_body_and_unknown_project_write_nothing` |
| A stale `expectedRevision` is 409 `dispatch_concurrency_revision_conflict` with `globalRevision`; of two concurrent PUTs at the same revision one is 200 and one 409; an `Auto` PUT over a `Human` revision is 409 `dispatch_concurrency_human` | `Revision_conflict_returns_current_revisions` |
| After initialization, that test's three 409s and two committed PUTs raise the `MockEventBus` published-event count by exactly 2 (event names not checked; not a recipient-delivery witness) | `Revision_conflict_returns_current_revisions` |
| `/revisions`: default page 50, `limit` 1–100 (0 and 101 are 422), `beforeRevision` cursor (-1 is 422); a GET on a cold store creates no row; GETs leave the fingerprint unchanged | `Revision_routes_are_readonly_and_bounded` |

Not covered by a test: a PUT with a rejected policy value (such as `maxParallel: 0`) on a store
with no global row. `PutAsync` initializes the store before it checks policy values.

Host stats are sampled by each session runner every five seconds and held in a 30-minute memory
ring. `GET /api/hosts/stats` gives `HostStatsDto[]` for desktop and configured runners. `state`
is `live`, `stale`, `offline`, or `unsupported`; stale retains the last known values, while a
missing value is null and must never be interpreted as zero. `current` includes CPU, load where
available, memory, swap, disks and process count; `rollups` carry average and maximum over
1/5/15/30 minutes. `antiphon` carries current tasks by stage and agent kind, queued/held tasks,
lands, sessions, seats, and build slots. `metric=cpu|load|memory` and
`window=1m|5m|15m|30m` are the only series queries; there is no tasks series. Windows
`swapUsedBytes`/`swapTotalBytes` describe page-file **commit charge / commit limit**, not
physical swap use/capacity. `HostStatsUpdated` publishes the same list to SignalR group `hosts`.
The server settings are `HostStats:PollIntervalMs`, `StaleAfterMs`, `RequestTimeoutMs`, and
`SeriesTimeoutMs`; runner settings are under `SessionRunner:HostStats`.

`GET /api/hosts/{hostId}/occupancy-samples` is the durable occupancy audit (CARD-1079).
It is read-only: there is no write route. An unknown host is 404 through the same
host budget lookup as `PUT /api/hosts/{hostId}/budget`. The default window is the
last 24 hours (`from` defaults to `to` minus 24 hours, `to` defaults to now, both
UTC). `limit` defaults to 500 and is clamped to 2000; the applied value is the
response `limit`. `limit=1` and `limit=2000` are applied as given. A `limit`
below 1 is 400 `{ "error": "limit_invalid" }`. A non-numeric or overflowing
`limit` fails model binding and `ExceptionMiddleware` returns 400 problem
details, not a 500 and not `limit_invalid` (CARD-1111). The occupancy
endpoint's malformed `limit` body does not depend on the hosting
environment (CARD-1123). A `to`
within 24 hours of `DateTime.MinValue` with `from` omitted is 400
`{ "error": "window_invalid" }` (CARD-1101): the default window would otherwise
underflow `AddHours(-24)` into a sanitized 500. A reversed window (`from`
after `to`) is 200 with `samples: []` and the requested bounds.
Rows are newest first and carry the stored counters (`inFlight`,
`dispatchedWorking`, `sessions`, `pendingLaunch`, `inFlightMirrors`, `idleSeats`,
`pooledWarmSeats`, `orphanSlots`, `effectiveLimit`, `declaredCapacity`,
`oldestIdleSince`, `inventoryState`, `inventoryReason`). `orphanSlots` counts occupying slots with no live desktop session or no owner task (Queued, Dispatched, Working or Blocked); samples stored before CARD-1124 activated also counted live Blocked owners. `inventoryReason` on
the wire is null or one of four exact categories: `unavailable`, `timeout`,
`error`, or `unavailable: phone-home`. The sampler stores those categories
and never a raw exception message. A runner that is not connected stores
`unavailable: phone-home` (the directory's fixed `phone-home runner unavailable`
token, not the exception text). The route publishes a stored reason only when
it is exactly one of those four; any other stored text, including a legacy
exception message still inside the retention window, is returned as `error`
and is not echoed (CARD-1111). The exception text stays in the server log.
`Attention:SeatWatchEnabled` defaults true; setting it false is the rollback
(the sampler writes nothing and `SeatIdle` (57), `OccupancyDivergence` (58) and
`SlotOrphan` (59) are omitted). Seat rows are phone-home hosts only. Nothing on
this route stops, kills, releases or dispatches.

Task detail includes `parkSync` when the current attempt's sync state is not
`NotRequired`. `GET /api/attention` adds `SessionDisagreement` keyed
`runner-seat-release:{releaseId}` for an open runner-seat release or pending or held
sync. The evidence line carries the park id, sync state, source SHA and reason, and
omits report and answer text. `BlockedTaskParking:Enabled` defaults to false.
`ReclaimExisting` defaults to false. `ReclaimIntervalSeconds` defaults to 120; 0 sweeps on every scheduled call and a negative value is treated as 0. `ReclaimHeldBackoffSeconds` defaults to 600; 0 disables the Held backoff and a negative value is treated as 0. `TerminalRunnerSeatRelease:AutomaticEnabled`
defaults to false. New publication and a Blocked release require both Enabled and
automatic release. Legacy discovery also requires ReclaimExisting. Turning the
switches off does not delete a publication receipt, abandon an accepted answer, or
stop release reconciliation and sync-debt recovery. Parking never stops a Working
session.

CARD-1082. Task detail includes syncDebt (id, state, sourceSha, confirmedSha, reasonCode, attempts, nextAttemptAt, sourceReadyAt) when the current attempt settled with a sync debt row. Pending is never Confirmed. Delegation:RunnerSyncDebtOnSettlement defaults to true. The row's reasonCode identifies runner_sync_lease_busy or workspace_admission_busy (CARD-2397). For a Pending debt, the workspace note contains desktop-sync=pending and the caller warning says synced later. With sync debt enabled, a correlated complete report can settle with Pending debt on admission expiry only when the server sees a full tip on the task's own ref that differs from the baseline. The tip must descend from the baseline or await fetch because the repository lease is busy. A Succeeded or Failed settlement with that debt needs no Reply. For a `done` report, check whether admission was still busy. At expiry, a missing, unchanged or unreadable ref leaves an otherwise successful task Blocked on `workspace_admission_busy` without debt. If admission is still busy at expiry, a marked runner Review with an evidence block repairing an active unbound Delegate finding also stays Blocked without debt. Wait for workspace admission to clear, then Reply for a fresh full completion report. Binding that repair, including from stored evidence, requires a successful inspection of a clean mirror at the confirmed reviewed SHA. If desktop sync succeeds despite a refused inspection, the Review can settle with `next=decide` and the finding stays unbound. GET /api/attention adds SessionDisagreement keyed settlement-sync-debt: for Held debt and for Pending debt older than the threshold. RunnerSyncDebtAttentionMinutes defaults to 30.

### Held sync debt abandonment (CARD-2531)

Preserve needed work before calling this route. Use the task GUID and the debt GUID from
the `settlement-sync-debt:<debtId>` attention warning. Read `X-Antiphon-Operator-Token`
from the operator credential file. The JSON body requires a positive `expectedAttempt`
and the full lowercase 40- or 64-digit hexadecimal `expectedSourceSha` from that warning's
evidence. The trimmed `reason` must contain 1–200 printable UTF-16 code units. The server rejects
control, format, line and paragraph separator characters and the credential in any casing.

| HTTP | Result |
|---|---|
| 200 | `{ debtId, state: "Abandoned", auditEventId }`. The debt and one operator Warning committed together. |
| 403 | `operator_token_required` includes task-only callers. |
| 404 | `not_found` for a missing task or debt or another task's debt. |
| 422 | `validation_failed` with field errors. |
| 409 | `sync_debt_changed` for a nonterminal task, non-Held or confirmed debt, mismatched selector, future attempt, lost update or replay. |

Succeeded, Failed and Canceled tasks can relinquish a current or earlier attempt.
The debt records `settlement_sync_abandoned` with no retry, confirmation or ready time.
If the response is lost, [check the timeline](ops-http.md#abandon-a-held-desktop-sync-debt-card-2531)
for the matching settlement and debt before retrying.

Host budgets are separate from the sampled host stats. A local budget overrides
`Delegation:MaxConcurrentTasks`; a runner's effective limit is the minimum of its configured
budget and declared capacity. A null budget uses the setting or declaration. A zero budget
holds every new task for that host without stopping existing sessions. Runner capacity PUT
requires a live compatible phone-home peer and returns 409 on refusal or timeout. Both writes
record an incident with the operator's reason.

`PUT /api/runner-defaults` is one complete snapshot. `409 runner_defaults_revision_conflict` and
`409 runner_defaults_human` write nothing. `Delegation:DefaultRunnerId` is imported once into
revision 1 and is not a live placement control after that. A task's frozen `requiredPlatform` and
`runnerId` are on the task summary; a card's `requiredPlatform` is its default for new tasks.

```
GET    /api/routing-pins?card=CARD-0304&role=Plan     active pins (card query includes stage-wide)
PUT    /api/routing-pins                              upsert the grain (Human cannot be overwritten by Auto)
DELETE /api/routing-pins/{id}                         clear (204 if already clear)
```

A pin is the standing instruction the **next** create reads; it does not rewrite Queued work.
Stage-wide: omit `card`. A `PUT` for Check, Distill or Diagnose is 422
(`RoutingPinServiceTests.A_specialist_role_has_no_stage_to_pin`). Command: `scripts/antiphon routing-pin get|set|clear`.
`scripts/antiphon delegate create --pin` writes Human Required from the resolved kind/level; `--pin` without a card is
refused (that would be a stage-wide pin).

CARD-0322: `PUT` accepts `candidates: [{agentKind, modelLevel}, …]` (1..8, mutually exclusive
with the `agentKind`/`modelLevel` shorthand). `GET` returns `candidates[]` with
`availableNow`/`unavailableReason` plus `candidateCount`; `agentKind`/`modelLevel`/`modelAlias`
remain the **head**. A kind/level 409 `routing_pin_conflict` lists every candidate; the `routingPin`
extension carries `candidateCount`. Routing: see **The matrix governs an ordinary Worker dispatch; a pin is the exception** in
[orchestration-loop.md](orchestration-loop.md#2-tiers).

```
GET    /api/role-policy                               RolePolicy per routable role beside its active
                                                      stage-wide pin (CARD-0097)
```

Body: `{ defaultLevel, defaultTimeoutMinutes, roles[] }`; each row is `{ role, configured, level,
kind, alias, escalateTo, escalateAfterMinutes, timeoutMinutes, stagePin, effective }` and
`effective` is `{ source, agentKind, modelLevel, alias, strength }` with `source` `pin` or
`rolePolicy`: a projection of the stage pin's first candidate filled from the policy, or of the
policy; it is not a create result. Nullable: `defaultLevel`, `level`, `kind`, `escalateTo`,
`escalateAfterMinutes`, `stagePin` and `effective.agentKind`/`modelLevel`/`alias`/`strength`. A
`kind` is null when no kind is configured or the configured kind is undefined; with no stage pin
the effective target is null for an undefined kind (the two `kind` null rows below). A row with no
configured kind and an undefined level has the same `kind` null, `alias` `""` and null target (case
`policy-level-999`), so `alias` and `effective` do not identify the cause. Pin routes: the `/api/routing-pins` block above.
Configuration validation and create refusals for such values (CARD-1234): the last rows of the table.

`effective` alone is not the next create. The UI composes stage pins before choosing a default-tier
walk or a single target; stage forbids, Orchestrator kind filtering and quota can change the result.
A single held pin is refused. A Required forbid-only pin with one default-row candidate is
also refused when held, quota-limited or forbidden (C1250 V17 D1; V21). Other exhausted
row/list paths can become Blocked (V3, V15, V17 exhaustion controls). Missing floor, alias or
availability facts are disclosed as server dependencies. See CARD-1250 and its cited parity tests
in [orchestration-loop.md](orchestration-loop.md); the tests below bind this DTO.

For card-origin Hand back or a possible CARD-<digits> binding in the derived title, the modal
displays “unknown — a card pin may apply; routing depends on the server” with no target badge.
Identifier boundaries are exact for ASCII neighbours. A non-ASCII neighbour counts as a
possible boundary because browser and server Unicode tables can differ, so this can show
unknown when the server would not bind (C1250 V22 Unicode drift and ASCII controls).
Title derivation and explicit-card context are also covered by C1250 V22;
V23 covers Hand back, goal edits and the card-free control. Bare #N in a goal does not bind;
an explicit API card field can use #N. The Settings column assumes a card-free create.
The modal admission note names card pins, standing-agent details, quota, holds, provider sign-in,
concurrency, workspace and runner conditions as server dependencies (V24).

| Behaviour | Test (runner, file) | What it asserts |
|---|---|---|
| 14 rows in `RoutableRoles` order with the policy fields; Custom is unconfigured and reports the defaults | TUnit `RolePolicyEndpointTests.Get_lists_every_routable_role_in_order_with_policy_fields`, `tests/Antiphon.Server.InstructionBundles.Tests/Api/RolePolicyEndpointTests.cs` | role list Investigate … Custom; Mutation `Low`/`haiku`, `kind` null, `escalateTo` `High`, `effective.source` `rolePolicy`; Custom `configured` false, `High`/`opus`, timeout 240 |
| Active stage-wide pin is `stagePin` and drives `effective` | TUnit `RolePolicyEndpointTests.Get_overlays_the_active_stage_pin_as_effective`, same file | Plan pin Codex/Frontier → `stagePin.id`, head `availableNow`, `effective` `pin`/Codex/Frontier/`gpt-6.3-astra`/`Required`; Code stays `rolePolicy` |
| Card pins and cleared pins are excluded | TUnit `RolePolicyEndpointTests.Get_ignores_card_pins_and_cleared_pins`, same file | live Code card pin and cleared Debug stage pin → both rows `stagePin` null, `effective.source` `rolePolicy` |
| Unsupported or undefined kind/level still answers 200 | TUnit `RolePolicyEndpointTests.Get_serialises_every_row_when_one_role_has_unsupported_values`, same file | 14 rows; Docs level 999 → `level` null, `alias` `""`; Commit `kind` `Raw`, `alias` `""`; Deploy kind 999 → `kind` null; each of the three has `effective` `agentKind`/`modelLevel`/`alias`/`strength` null |
| Per-case withholding of unsupported or undefined values | TUnit `RolePolicyReadServiceTests.Compose_withholds_the_target_for_unsupported_or_undefined_values` (`[MethodDataSource]`, 15 cases), `tests/Antiphon.Server.AgentInstructions.Tests/Application/RolePolicyReadServiceTests.cs` | e.g. `policy-level-999` → `level` null, `alias` `""`; `default-level-999` → `defaultLevel` null; `pin-head-kind-Raw` → `effective` target null, `strength` `Required` |
| `kind` null: no kind configured | TUnit `RolePolicyReadServiceTests.Compose_resolves_alias_from_kind`, `tests/Antiphon.Server.AgentInstructions.Tests/Application/RolePolicyReadServiceTests.cs` | Code `kind` null → `alias` `fable`, `effective.agentKind` ClaudeCode |
| `kind` null: undefined configured kind | TUnit `RolePolicyEndpointTests.Get_serialises_every_row_when_one_role_has_unsupported_values`; `RolePolicyReadServiceTests.Compose_withholds_the_target_for_unsupported_or_undefined_values` case `policy-kind-999` | Deploy kind 999 → `kind` null, `alias` `""`, `effective` `rolePolicy` with `agentKind`/`modelLevel`/`alias`/`strength` null; Docs kind 999 → `kind` null, `alias` `""` |
| Alias follows the configured kind | TUnit `RolePolicyReadServiceTests.Compose_resolves_alias_from_kind`, same file | Docs Grok → `grok-4.7`; Commit Codex → `gpt-6.2-sol`; Code `kind` null → `fable`, `effective.agentKind` ClaudeCode |
| Unconfigured role uses `DefaultLevel`/`DefaultTimeoutMinutes` | TUnit `RolePolicyReadServiceTests.Compose_lists_RoutableRoles_in_order_and_marks_Custom_unconfigured`, same file | DefaultLevel Medium, timeout 90 → Custom `Medium`/`sonnet`/90 |
| First candidate of a stage pin is `effective`; a card pin is not a stage pin | TUnit `RolePolicyReadServiceTests.Compose_effective_prefers_the_first_stage_pin_candidate_and_excludes_card_pins`, same file | Preferred Plan pin head Codex/Frontier is `effective`; Code card pin → `stagePin` null |
| A partial pin head fills from the policy | TUnit `RolePolicyReadServiceTests.Compose_fills_a_missing_pin_level_from_the_policy`, `…Compose_fills_a_missing_pin_kind_from_the_policy`, same file | Grok head without level → Medium/`grok-4.7`; level-only head → policy kind (ClaudeCode `opus`, or Grok `grok-4.7`) |
| A candidate-free pin names no target | TUnit `RolePolicyReadServiceTests.Compose_withholds_the_target_for_a_candidate_free_pin`, same file | `effective` `{pin, null, null, null, Required}` |
| `DelegationSettingsValidator` (configuration validation, not create) rejects a policy `Kind` outside ClaudeCode, Grok and Codex, or an undefined policy `Level`, `EscalateTo` or `DefaultLevel`, naming key and value | TUnit `RolePolicyConfigurationValidationTests.An_unlaunchable_kind_or_undefined_level_fails_validation_naming_role_and_value` (8 cases), `…Binding_unlaunchable_or_undefined_configuration_fails_the_options_read` (Unit), `tests/Antiphon.Tests/Application/RolePolicyConfigurationValidationTests.cs` | one literal failure per case, e.g. `Delegation:RolePolicy:Code:Kind is Raw, which delegation cannot launch. Use ClaudeCode, Grok or Codex, or leave it unset.`; `Test-EscalateTo-999` → `Delegation:RolePolicy:Test:EscalateTo is 999, which is not a model level. Use Frontier, High, Medium or Low.`; binding reads `Value` and throws `OptionsValidationException` with four literals |
| The validator accepts the C# defaults (`shipped` case), ClaudeCode/Grok/Codex/null kinds and defined levels | TUnit `RolePolicyConfigurationValidationTests.A_launchable_kind_and_defined_levels_validate` (12 cases), `…Binding_named_valid_values_and_absent_fields_validates`, same file | `Succeeded`; bound Docs Grok/Low, Plan `EscalateTo` Frontier |
| On a host without the validator, a Docs create with no explicit level or kind that resolves policy `Level` 999, `DefaultLevel` 999 (no Docs entry) or policy `Kind` Raw/OpenCode/999 is refused | TUnit `RolePolicyInvalidValuesCreateTests.post_agent_tasks_refuses_an_unusable_policy_value_with_a_named_422_and_writes_nothing` (5 cases), `tests/Antiphon.Server.AgentInstructions.Tests/Application/RolePolicyInvalidValuesCreateTests.cs` | 422 problem+json; level cases `role_policy_level_invalid` (`errors.RolePolicy`), kind cases `role_policy_kind_unsupported` (`errors.AgentKind`); zero tasks and sessions; a Commit create on the same host then answers 201 at Medium |
| An explicit valid level overrides policy `Level` 999 | TUnit `RolePolicyInvalidValuesCreateTests.an_explicit_level_does_not_consult_an_undefined_policy_level`, same file | Docs create with `modelLevel` Low → 201, created `ModelLevel` Low |
| An orchestrator's policy `Level` 999 is refused before the orchestrator floor | TUnit `RolePolicyInvalidValuesCreateTests.an_orchestrator_refuses_an_undefined_policy_level_instead_of_clamping_it_to_the_floor`, same file | `ResolveLevel(Orchestrator, Docs, null)` throws `ValidationException` `role_policy_level_invalid`; Test resolves High |
| `EscalateTo` 999 on create | not covered by a test (`EscalateTo` has validator cases only) | — |
| No write verb on `/api/role-policy` | not covered by a test | — |

```
GET    /api/complexity-chains                          any-role ×3 first (Hard/Medium/Easy), then every
                                                       active role cell; + roles[], complexities[], defaultComplexity. Each
                                                       entry carries role (null = any) and resolvedFrom
                                                       (role | any | config | none).
GET    /api/complexity-chains?role=Plan                the three EFFECTIVE Plan cells, each with
                                                       resolvedFrom and effective
PUT    /api/complexity-chains/{role}/{complexity}      upsert the cell; role = any|Plan|Code|…;
                                                       optional body concurrencyToken (CARD-1275)
DELETE /api/complexity-chains/{role}/{complexity}      clear the cell (204 if already clear);
                                                       optional ?concurrencyToken= (CARD-1275)
PUT    /api/complexity-chains/{complexity}             alias of /any/{complexity}
DELETE /api/complexity-chains/{complexity}             alias of /any/{complexity}
POST   /api/agent-tasks/{id}/reroute                   { agentKind, modelLevel } — Blocked-for-routing or Queued
```

Config defaults for chains ship **empty**. Command: `scripts/antiphon complexity-chain get|set|clear`
(`--role` omitted or `Any` writes the any-role row). `scripts/antiphon delegate create --complexity Hard|Medium|Easy`,
`--refuse-if-exhausted`, `reroute <id> --kind … --level …`. 422 for Check/Distill/Diagnose as a cell
role ("seat-pinned roles are not routed by chains") and for an unknown role.

The role view adds `effective: { source, candidates, stagePin, governsDefault, withheldReason }`.
Sources are `pin`, `pin+chain`, `role`, `any`, `config`, `rolePolicy` or `agent`; candidates retain
`agentKind`, `modelLevel`, `alias`, `availableNow` and `unavailableReason`. `effective` is null on
the unfiltered list and any-role rows. `defaultComplexity` is the configured ordinary Worker tier,
shipped as `Medium`.

**Concurrency token (CARD-1275).** Each entry carries `concurrencyToken`: the version of the cell's
own active row, rotated by each write and clear, including the lazy `notAfter` expiry sweep
(`ComplexityChainService.StageUpsertAsync`, `ClearAsync`; `ComplexityRoutingService.SweepExpiredAsync`).
It is null when the cell has no row; on the `?role=` view that includes a role cell answered by the
any-role row or by config (`GetEffectiveAsync`; `Effective_view_carries_the_cells_own_token_not_the_any_role_rows`),
so a writer sends the token of the row it would replace. A PUT body `concurrencyToken` or a DELETE
`?concurrencyToken=` is the version the writer read; `ThrowIfStaleAsync` compares it with the row
the request reads:

| Sent | Active row | Result | Source |
|---|---|---|---|
| omitted | — | write without a version check (callers that predate CARD-1275; `scripts/antiphon migrate-stage-pins-to-cells`): last writer wins; see below for a lost race | `ThrowIfStaleAsync` returns at once; `Put_twice_is_last_writer_wins_without_a_409` |
| `00000000-0000-0000-0000-000000000000` | absent | PUT creates the row; DELETE is a 204 no-op | `Stale_delete_is_409_and_keeps_the_row` (PUT); `ClearAsync` returns before the check (DELETE) |
| `00000000-0000-0000-0000-000000000000` | present | 409 `complexity_chain_stale` | `Create_when_absent_needs_no_version_and_the_empty_token_refuses_an_existing_row` |
| the row's token | present | write: a PUT is 200 with the new token, a DELETE 204 | `Stale_delete_is_409_and_keeps_the_row` (second PUT, fresh DELETE) |
| another value | present, or absent on PUT | 409 `complexity_chain_stale` | `Stale_put_is_409_with_the_current_row_and_leaves_it_unchanged`; `Create_when_absent_…` (token of a cleared row) |
| a value | absent on DELETE | 204 no-op (already clear) | `Stale_delete_is_409_and_keeps_the_row` (repeat DELETE) |

The 409 problem body adds `current`: the cell's row as GET returns it now (camelCase, enum names,
nulls kept; `StaleAsync`). The server reads the row, then saves; a write committed in between makes
the save fail, through the UPDATE's EF concurrency token or the unique active-row index
(`TrySaveAsync`, `IsLostRace`). A write that sent a token is then 409 `complexity_chain_stale` with
no second attempt (`RetriesLostRace`; `A_write_with_a_token_that_loses_a_race_is_stale_at_once_with_the_current_row`).
A write without a token reads the row again and re-applies its values, up to 3 attempts
(`ComplexityChainService.UnconditionalAttempts`), and only a race lost on each attempt is 409
`complexity_chain_stale` (`A_race_lost_on_every_attempt_exhausts_the_bound_and_is_stale`); a DELETE
without a token whose row was cleared meanwhile is the usual 204
(`A_delete_without_a_token_that_loses_a_race_is_retried_and_clears`).

The expiry sweep also re-reads after a lost race, up to 3 saves (`ComplexityRoutingService.SweepAttempts`).
After the third lost race its `DbUpdateConcurrencyException` leaves `FindActiveAsync`, and the
request's database context no longer tracks the rows the sweep cleared (CARD-1278;
`A_sweep_that_loses_every_attempt_lets_the_concurrency_error_propagate`,
`A_sweep_of_several_rows_that_loses_every_attempt_leaves_none_of_them_modified`). No test drives
this through HTTP. What the request then answers depends on whether its caller catches it:

| Request | Answer | Source |
|---|---|---|
| `GET /api/complexity-chains` (unfiltered), chain PUT, chain DELETE | 500 | `GetAsync`, `StageUpsertAsync` and `ClearAsync` call `FindActiveAsync`, and the list calls `ListLiveCellsAsync` (same sweep), with no catch; `ExceptionMiddleware.Classify` maps it to 500 |
| `GET /api/complexity-chains?role=` | 200, not 500: the cell falls back as for any failed read, and `effective.withheldReason` carries `chain read failed (DbUpdateConcurrencyException)`, or `chain metadata read failed (DbUpdateConcurrencyException)` when the cell still resolves from its own row | `GetEffectiveAsync` runs each chain read through `ReadPartAsync`, which catches it |
| `POST /api/agent-tasks` with an explicit `complexity` | 500, no task created | `AgentTaskService.CreateAsync` calls `WalkAsync` with no catch; `MatrixDefaultComplexityCreateTests.An_explicit_complexity_create_whose_expiry_sweep_loses_every_race_still_fails` (the service throws `DbUpdateConcurrencyException`; `ExceptionMiddleware.Classify` maps it to 500) |
| `POST /api/agent-tasks` that reads the chain at the default tier | 201: the task is created on today's path (RolePolicy) with the warning `Routing read failed (DbUpdateConcurrencyException); using today's path.` and no complexity stamp | `AgentTaskService.CreateAsync` default-tier `catch (Exception)`; the create endpoint answers `Results.Created` (`AgentTaskEndpoints`); `MatrixDefaultComplexityCreateTests.A_default_tier_create_whose_expiry_sweep_loses_every_race_is_created_with_the_warning` (service level: Queued, that warning, no modified chain row left in the shared context) |

On the `?role=` view a role cell's token, reason and expiry are read before its candidates, so a
cell created or re-created between the two reads is returned with the newer candidates and the older
token (or none), and a save with it is 409; a cell cleared between them is returned without its row
or token (`GetEffectiveAsync`;
`The_role_view_reads_the_token_before_the_candidates_so_a_change_between_them_makes_a_save_stale`).
The unfiltered list takes each entry's candidates and token from one row read (`GetAsync` and
`ListLiveCellsAsync`, then `ToRowDtoAsync`). `scripts/antiphon complexity-chain set|clear` reads
`GET /api/complexity-chains` once and sends each cell's token from that read
(`Set_and_clear_send_each_cells_token_from_one_read_and_stop_on_stale`). The settings editor sends
the version it opened; on a 409 it shows the stored row beside the draft as "Changed since you
opened this: reload", and adopts the new version when the operator presses Reload
(`ComplexityChainCellEditor.test.tsx` `C1275 a stale Save shows the stored row…`). An editor whose
stored row or metadata failed to read sends no token once the operator confirms the overwrite; its
offline-queued note then says the write replaces the row stored when it is sent (`C1275 an unset
cell sends the empty token; an unread cell confirmed for overwrite sends none`, `C1275 D2 an offline
Save from an unread row says the queued write overwrites and sends no token`).

| Behaviour | Named test | What it asserts or does not cover |
|---|---|---|
| Role view includes the effective overlay and default complexity | `ComplexityEffectiveHttpTests.Get_role_view_carries_effective_and_default_complexity_and_card_pins_are_excluded` | Default Medium, role-view effective candidates, excluded card pins and null effective on the list view |
| Candidate ordering reflects Required/Preferred stage pins | `ComplexityEffectiveComposeTests.A_required_pin_replaces_the_cell_and_sources_pin`, `A_preferred_pin_prepends_and_sources_pin_plus_chain` | Exact candidate arrays and `pin` / `pin+chain` sources |
| A target can be withheld | `ComplexityEffectiveComposeTests.An_unlaunchable_policy_is_withheld_with_its_reason`; `ComplexityEffectiveHttpTests.Get_role_view_reports_an_agent_only_stage_pin_as_agent_bound` | Unsupported policy has an empty target and reason; agent-bound pin has `source: agent`, empty candidates and `governsDefault: false` |
| A later PUT without a token replaces the cell | `ComplexityEffectiveHttpTests.Put_twice_is_last_writer_wins_without_a_409` | Second candidates and reason returned by GET, updated timestamp and no 409 |
| A stale PUT or DELETE is refused with the current row | `ComplexityChainConcurrencyHttpTests.Stale_put_is_409_with_the_current_row_and_leaves_it_unchanged`, `Stale_delete_is_409_and_keeps_the_row` | 409 `complexity_chain_stale`, `current.concurrencyToken` equals the stored token, stored row unchanged; a fresh DELETE is 204 and a repeat is 204 |
| Create when absent, expect-absent and a cleared row | `ComplexityChainConcurrencyHttpTests.Create_when_absent_needs_no_version_and_the_empty_token_refuses_an_existing_row` | No-token create 200; empty token over a row 409; no-token overwrite 200; a token for a cleared row 409 with `current.source` `config` |
| Concurrent writers | `ComplexityChainConcurrencyHttpTests.Concurrent_writers_with_one_token_leave_exactly_one_winner` | Six parallel creates and six parallel updates from one version: one 200 and five 409 each; GET equals the winner |
| A lost race without a token is re-run | `ComplexityChainRaceTests.A_write_without_a_token_that_loses_a_race_is_retried_and_the_callers_values_win`, `A_delete_without_a_token_that_loses_a_race_is_retried_and_clears` | A competing commit between the read and the save: the no-token PUT (update and create) saves on the second attempt with the caller's values and a new token; the no-token DELETE clears, and returns at once after losing to a clear |
| A lost race with a token is stale at once | `ComplexityChainRaceTests.A_write_with_a_token_that_loses_a_race_is_stale_at_once_with_the_current_row` | One save attempt; 409 with `current` equal to the competitor's row for a token PUT, a token DELETE and an empty-token create; the old token sent again is 409 |
| The re-run is bounded | `ComplexityChainRaceTests.A_race_lost_on_every_attempt_exhausts_the_bound_and_is_stale` | A competing commit before each save: PUT and DELETE without a token make `UnconditionalAttempts` saves, then 409 |
| The expiry sweep's error after the third lost race propagates | `ComplexityChainRaceTests.A_sweep_that_loses_every_attempt_lets_the_concurrency_error_propagate`, `A_sweep_of_several_rows_that_loses_every_attempt_leaves_none_of_them_modified` | A writer rotates the expired row's token before each sweep save: 3 saves, then `DbUpdateConcurrencyException` out of `FindActiveAsync` or `ListLiveCellsAsync`; the rows stay active, no chain row stays tracked as modified and the context's next save writes 0 rows |
| A default-tier create survives that error; an explicit-complexity create does not | `MatrixDefaultComplexityCreateTests.A_default_tier_create_whose_expiry_sweep_loses_every_race_is_created_with_the_warning`, `An_explicit_complexity_create_whose_expiry_sweep_loses_every_race_still_fails` | Default tier: Queued on the RolePolicy pair with the `Routing read failed` warning, Complexity null; explicit `Medium`: `DbUpdateConcurrencyException`, no task row. Service level, not HTTP |
| The expiry sweep rotates the token and re-reads after a lost race | `ComplexityChainRaceTests.The_expiry_sweep_rotates_the_token_so_a_write_that_read_the_row_live_loses_its_save`, `A_sweep_that_loses_to_a_write_reads_again_and_returns_the_writers_row` | A token PUT that read the row before the sweep is 409 with no row; a no-token PUT recreates it; a sweep that lost to a write returns the writer's row |
| The `?role=` view reads the token before the candidates | `ComplexityChainRaceTests.The_role_view_reads_the_token_before_the_candidates_so_a_change_between_them_makes_a_save_stale` | Re-created between the reads: newer candidates, older token, a save with it 409; created between them: no token, a save with the empty GUID 409; cleared between them: no row, no token |
| A role cell's token is its own row's | `ComplexityChainConcurrencyHttpTests.Effective_view_carries_the_cells_own_token_not_the_any_role_rows` | `?role=Review` Hard carries the cell token; Medium (via any-role) carries null; the list's any-role Medium carries its token |
| Command sends the read token | `ComplexityChainScriptTests.Set_and_clear_send_each_cells_token_from_one_read_and_stop_on_stale` | One GET, then per-cell token or the empty GUID; a 409 stops `set --complexity All` with `code complexity_chain_stale` |
| Ordinary Worker default-tier adoption | `MatrixDefaultComplexityCreateTests.A_plain_create_walks_the_role_row_at_the_default_tier`, `An_unset_row_keeps_the_role_policy_path` | Resolved Plan/Medium is stamped and walked; unset Plan uses RolePolicy |

```
GET    /api/model-availability                         active holds + remaining aliases
PUT    /api/model-availability/{kind}/{alias}          Manual hold (Source=Manual). alias may be *
DELETE /api/model-availability/{kind}/{alias}          clear (204 if already clear)
```

`kind` is the enum member name (`ClaudeCode`, `Grok`, `Codex`). `alias` is a `ModelLevelAliases`
value or `*` (kind-wide, OR'd with per-alias rows). PUT body: `{ disabledUntil?: utc, reason?:
string }`. Omitted `disabledUntil` is open-ended. Past UTC is 422. Command:
`scripts/antiphon model-availability get|hold|clear`.

```
GET    /api/subscription-usage                        latest stored observation per (kind, profile)
```

`SubscriptionUsageEndpoints.cs` (CARD-0333 S1) is a **read-only** projection of
`SubscriptionUsageReader`'s stored samples. It never polls a provider, starts a monitoring sweep, or
flips `SubscriptionUsageMonitoringSettings.Enabled`; no samples is an empty array, not an error.
Each `SubscriptionUsageObservationDto` carries only display-safe fields: `provider` (`AgentKind`),
`planLabel`, `remainingPercent`, `resetsAt`, `observedAt`, `age` — nulls are preserved (a missing
percent/reset is JSON `null`, never a manufactured 0/100). It never returns raw command output,
subscription/profile keys, paths, credentials, or session identifiers, and the observation is
provider/profile-level, not per-model-alias — there is no aggregate fleet percentage and no
"usage remaining" field on a model-availability row. Treat an old `observedAt`/`age` as stale
evidence, not current capacity; monitoring being off or having no sample for a provider looks
identical to this endpoint (empty/absent entry) — the client renders both as "unknown," not "zero."

#### Caller handoff actions and Review evidence corrections (CARD-1303 R10)

The four routes above are implemented by `PipelineHandoffActionEndpoints.cs` and
`ReviewEvidenceCorrectionEndpoints.cs`. All route IDs here are full GUIDs; `{id}` is the
predecessor task for handoffs and the Review task for corrections. These surfaces require
`X-Antiphon-Operator-Token` or an authorized `X-Antiphon-Task-Token`; they do not use the
anonymous UI fallback. A non-operator must have delegation permission and matching project,
repository-root and applicable card/board scope. Handoffs additionally require the predecessor's
completion-recipient session. Scope denials are **403** `handoff_principal_denied`, `handoff_predecessor_denied`,
`handoff_project_denied`, `handoff_repository_denied`, `handoff_card_denied`,
`handoff_board_denied`, `handoff_recipient_denied`; correction denials use
`review_correction_principal_denied`, `review_correction_project_denied`,
`review_correction_repository_denied`, `review_correction_card_denied`,
`review_correction_board_denied`. An authenticated delegate requesting a missing handoff predecessor
gets `handoff_predecessor_denied`. An operator requesting that predecessor gets 404. JSON uses camelCase and enum names;
these request DTOs reject unknown members (400). Service validation is 422 with `errors`.

**Record/read a handoff.** `PipelineHandoffActionRequest` in
`server/Application/Dtos/PipelineHandoffActionDtos.cs` has required fields `attempt` (int >= 0),
`settlementEventId` (nonempty GUID), `nextStage` (`AgentTaskRole` name),
`expectedObservationSequence` (long >= 0), `reasonCode`, `detail` (1–2000 nonblank characters).
Optional nullable fields: `nextObservationAt`, `workflowRunId`, `pipelineDefinitionRevisionId`,
`currentStageId`, `workflowUpdatedAt`, `receipt`. The predecessor must still be Succeeded at that
attempt, with the matching Completed settlement event and authorized next stage. Workflow
coordinates must match the card's active run/revision/stage/update time; without a run the
other workflow fields must be null. `reasonCode` is `consumed`, `eligible`, or a hold:
`dependency`, `decision`, `capacity`, `overlap`, `priority`, `evidence`, `quota`, `placement`.
A hold requires a future `nextObservationAt`; supplied observation/workflow timestamps must
be UTC. Start at sequence 0 and use the latest observation sequence for each new write.
An identical last observation can be replayed with its original expected sequence and actor.

`receipt`, when supplied, is `PipelineHandoffReceiptReference`:
`{ notificationId, queueId, recipientSessionId, recipientGeneration, receiptSequence, wireDigest }`.
`recipientGeneration` is the session's UTC start timestamp. The service validates the confirmed
completion notification, queue/delivery generation, transcript UserPrompt and wire/spill digest.
The current API permits receipt-less observations, including `eligible`; such consumption is
caller accounting, not independent proof of transcript delivery. A bound receipt cannot change
or be omitted on a subsequent observation.

POST returns a `PipelineHandoffActionDto` object; GET returns an array ordered by action creation
time then ID. Each object has `{ action, observations, requestedWithinFiveMinutes,
unexplainedWaitRequiresInvestigation }`. `action` is a `PipelineHandoffAction` snapshot with:

| Group | Fields |
|---|---|
| Identity/fence | `id`, `schemaVersion`, `predecessorTaskId`, `attempt`, `settlementEventId`, `nextStage`, `cardId`, `projectId`, `workflowRunId`, `pipelineDefinitionRevisionId`, `currentStageId`, `workflowUpdatedAt` |
| Optional receipt | `notificationId`, `queueId`, `recipientSessionId`, `recipientGeneration` (round-trip timestamp string), `receiptSequence`, `wireDigest` |
| Clocks/state | `settledAt`, `notifiedAt`, `receivedAt`, `consumedAt`, `eligibleAt`, `childCreatedAt`, `childDispatchedAt`, `reasonCode`, `nextObservationAt`, `requestDigest`, `actor`, `childTaskId`, `createdAt` |

`observations` is sequence-ordered, append-only history of
`{ id, actionId, sequence, reasonCode, detail, actor, observedAt, nextObservationAt }`.
Child clocks are projected from the actual child. `requestedWithinFiveMinutes` is null until
both eligibility and child exist, then tests creation within [eligibleAt, eligibleAt + 5 minutes].
`unexplainedWaitRequiresInvestigation` flags a missing child once `nextObservationAt` is past.
At the exact due time that rule is clear. It also flags a gap of more than 15 minutes after
an `eligible` observation unless a child was created within 15 minutes of that observation.
A later `consumed` observation preserves a historical gap. A hold followed by `eligible`
opens a new five-minute request window. GET creates no consumption or child.

**Request/recover a child.** `PipelineHandoffChildRequest` is
`{ task: CreateAgentTaskRequest, acceptSpend: true, trigger: "caller" }` (`acceptSpend` defaults
false; `trigger` defaults `caller`). It admits a fresh Worker, without a specialist role, pinned
agent or `followUpOnTask`. The nested task must match the action's card/project/next stage.
The caller pilot cannot set `ignoreConcurrencyLimit`, `ignoreSubscriptionQuota`,
`ignoreModelDisabled`, `ignoreRoutingPin` or `allowUnauthenticatedProvider`.
Success is **200**, with the ordinary `AgentTaskCreatedDto` (`id`, `shortId`, `status`,
`modelLevel`, `agentKind`, card/platform/runner fields and ordinary optional creation metadata;
authority: `server/Application/Dtos/AgentTaskDtos.cs`). Repeating the same action and original
request digest returns the existing child without another spend or launch-gate evaluation.
For an unbound action, a 409/422 admission refusal appends an observation with its code and
a five-minute next-observation time. Read the history after a lost answer before changing a request.

Handoff **409** codes from `PipelineHandoffActionService` and `AgentTaskService`:

| Codes | Meaning / recovery |
|---|---|
| `handoff_predecessor_changed`, `handoff_settlement_changed`, `handoff_workflow_changed`, `handoff_scope_changed` | Identity or admission fence changed; re-read predecessor, card/workflow and action before a fresh decision. |
| `handoff_observation_changed`, `handoff_already_requested`, `handoff_receipt_changed`, `handoff_foreign_receipt` | Stale sequence, already-bound child, or unproven/different receipt; read history and the retained receipt coordinates. |
| `handoff_request_changed`, `handoff_child_missing`, `handoff_child_mismatch` | Different request digest or invalid/missing child binding; recover the original keyed request and investigate the binding. |
| `handoff_trigger_held`, `handoff_spend_held`, `handoff_override_held`, `handoff_transaction_owned` | Only the explicit spend-accepted caller pilot is admitted, without overrides and with its own transaction. |
| `handoff_stage_held`, `handoff_decision_held`, `handoff_dependency_held`, `handoff_overlap_held`, `handoff_not_eligible`, `handoff_capacity_held` | Resolve the named stage, decision, blocker, writer overlap, recorded eligibility or host-capacity hold before reconsidering. |

Ordinary creation refusals also apply to a new child (including `concurrency_limit`,
`subscription_quota_low`, routing/model/provider refusals and 422 placement validation).
`handoff_requires_fresh_task` is **422**, not a 409. Card-bound implementation admission
(`Code`, `Custom`, `Debug`, `Docs`, `Merge`, `Commit`, `Deploy`) on ordinary create as well
as a new handoff child can return **409 `card_implementation_closed`** for Done, Canceled or
archived cards, or **409 `card_admission_changed`** when board, identifier, required platform,
or either verification policy changes between the pre-read and the locked decision, or when
status leaves the open columns (Backlog, In Progress, Review) for NeedsDecision. A
transition-sweep move among those open columns, or an active workflow run change, is re-read
under the card lock and admitted from that locked state; it is not `card_admission_changed`.
On an ordinary create both refusals are decided before the capacity preview and before BaseTask git errors (`worktree_base_*`). A closed card that is also at capacity returns `card_implementation_closed`.
Re-read the card after a fence refusal; do not replay or bypass a closed-card refusal.

**Correct Review evidence.** `ReviewEvidenceCorrectionRequest` in
`server/Application/Dtos/ReviewEvidenceCorrectionDtos.cs` has required fields
`{ predecessorEvidenceId, expectedReportDigest, subjectTaskId, sourceSha, sourceRef,
repositoryPath, selection, producerIdentity, bundleDigest, reason }`.
`selection` is `{ path, commitSha, section, digest, rows }`: a committed repository-relative
`docs/**/*.md` path, full commit object ID, exact single-line section (<= 200 characters),
SHA-256 digest, and 1–100 unique `CP-n` row IDs. `sourceSha` is a full Git object ID;
`sourceRef` starts `refs/heads/`; report/bundle/selection digests are 64 lowercase hex characters;
`reason` is nonblank and <= 2000 characters. `expectedReportDigest` hashes the retained Review
result's UTF-8 bytes. `producerIdentity` selects an operator-pinned `CheckpointReceipts:Producers`
entry, never an arbitrary caller-supplied receipt path. `bundleDigest` pins its inventory.

This attaches validated execution to an existing Succeeded Final/profile-v1 Review of the same
Code/Worktree subject and repository. The retained report must contain the single typed
`--- correction assessment v1 ---` block with `Behavior` = `Satisfied` and matching subject/source
coordinates; the commissioned goal's `--- correction selection v1 ---` block must exactly match
the requested selection. It does not replace a substantive behavior Review or edit historical
outcomes/costs. Complete validation appends a linked Clean Final/Full successor and correction audit.

All dispositions return **200** `ReviewEvidenceCorrectionResponse`:
`{ disposition, correctionId, successorEvidenceId, missingRows }`.
`corrected` and replay `already-corrected` include both GUIDs and an empty `missingRows` array.
`incomplete` has null IDs and the missing row IDs; no successor is created. A bundle pin mismatch,
missing/failed required execution or failed validator can be incomplete rather than 409.
Restore exact commissioned execution evidence before retrying; incomplete is not land approval.

Correction **409** codes from `ReviewEvidenceCorrectionService` and `CheckpointReceiptValidator`:

| Codes | Meaning |
|---|---|
| `review_evidence_correction_review_ineligible`, `review_evidence_correction_predecessor_ineligible`, `review_evidence_correction_behavior_requires_review` | Wrong Review/predecessor eligibility or absent Satisfied behavior assessment; ordinary Review is required for behavior gaps. |
| `review_evidence_correction_report_changed`, `review_evidence_correction_prepared_report_changed`, `review_evidence_correction_assessment_coordinates_mismatch`, `review_evidence_correction_subject_changed`, `review_evidence_correction_predecessor_superseded`, `review_evidence_correction_correction_changed` | Retained report, subject/source coordinates, active predecessor or existing correction changed. Re-read the identities before a new decision. |
| `review_evidence_correction_commissioned_selection_mismatch`, `review_evidence_correction_selection_invalid`, `review_evidence_correction_selection_not_committed`, `review_evidence_correction_selection_digest_mismatch`, `review_evidence_correction_selection_section_ambiguous`, `review_evidence_correction_selection_table_missing`, `review_evidence_correction_selection_row_unsupported`, `review_evidence_correction_selection_rows_missing` | Selection differs from its commission or cannot be proved as a supported committed checkpoint table. |
| `review_evidence_correction_producer_untrusted`, `review_evidence_correction_producer_repository_mismatch`, `review_evidence_correction_inventory_digest_mismatch`, `review_evidence_correction_producer_mismatch`, `review_evidence_correction_receipt_coordinates_mismatch`, `review_evidence_correction_duplicate_rows`, `review_evidence_correction_manifest_digest_mismatch`, `review_evidence_correction_receipt_invalid`, `review_evidence_correction_storage_unconfigured`, `review_evidence_correction_retained_evidence_unavailable` | Operator producer pins, receipt provenance/integrity or retained storage cannot be validated. |
| `review_evidence_correction_link_missing`, `review_evidence_correction_link_mismatch`, `review_evidence_correction_link_report_changed`, `review_evidence_correction_link_validation_mismatch`, `review_evidence_correction_link_validation_invalid` | Replay/land validation cannot prove the append-only correction link or its saved validation. |

Invalid selection path/commit/section shape is **422 `verification_selection_invalid`**.
Corrected evidence remains dependent on the retained bundle under `CheckpointReceipts:StorageRoot`:
replay and land re-hash it and can refuse with `review_evidence_correction_retained_evidence_unavailable`.
For land this is **409**, with a detail naming the retained bundle digest and absolute inventory
path when its inventory or any referenced blob is missing, unreadable, or changed (CARD-1303 R12).
Restore the original bundle at that path, ensure the validating server can read the
`CheckpointReceipts:StorageRoot` mount, then retry land. If the exact retained bytes cannot be
restored, commission a new Review of the exact source and use its evidence. Refusal preserves
the correction/history and creates no landing request or queue entry; unverifiable evidence
never approves landing.
Preserve that bundle and make it available to the validating server; the correction ID alone is not proof.

### Schedules

`ScheduleEndpoints.cs` — the API behind `scripts/antiphon schedule` (CARD-0057: prompt delivery and card actions).

```
GET    /api/schedules?agentId=&cardId=&boardId=&enabled=&owner=&kind=
GET    /api/schedules/triggers               the event-trigger catalogue and template fields (GitHub #185)
GET    /api/schedules/{id}                   last 10 fires included
POST   /api/schedules                        create (CreateScheduleRequest)
POST   /api/schedules/preview                same body, no write
GET    /api/schedules/{id}/preview
PATCH  /api/schedules/{id}                   concurrency token; recomputes NextFireAt
DELETE /api/schedules/{id}
POST   /api/schedules/{id}/fire-now          bypasses grace, does not advance recurrence
POST   /api/schedules/{id}/fires/{n}/seen    "Got it" on a changed or failed Command run (GitHub #257); 204
```

`CreateScheduleRequest` / `ScheduleDto` live in `server/Application/Dtos/ScheduleDtos.cs`. `kind: Prompt` enqueues WhenIdle onto a standing agent. `kind: Card` moves a card (`Start=None` bookkeeping, `Release` lifts the auto-dispatch hold, `Spawn` launches now). `Release`/`Spawn` without `acceptSpend: true` is 422 `spend_unacknowledged` with the preview embedded. Repeat is `Once` / `Interval` / `Daily` — no cron. Enums are names. Long prompt text belongs in `--prompt-file` on the command, never inline. Card create: `scripts/antiphon schedule new --card … --to … --start … --accept-spend`. `cardId` on create/preview/list is identifier-or-guid (`CARD-nnnn`, `card-51`, `#51`, `51`, or the guid), resolved by `CardService.ResolveCardIdAsync`.

`kind: Delegate` (GitHub #98) creates an agent task each fire. `delegate` is the task request, exactly as
`POST /api/agent-tasks` takes it: goal, title, role, agentKind, model, workspace, runnerId, scope,
worktreeBaseRequestedRef, and the rest. `delegate.goal` and `delegate.workingDirectory` are required at create and
PATCH (422 otherwise; CARD-2192): a fire creates the task as a caller with no directory of its own to inherit, so a
request without one would be refused at every fire. Create needs `acceptSpend: true`; without it the answer is 422
`spend_unacknowledged` and the preview says `spend: immediate task`. A fire is a manual (operator) creation, so
every pipeline, stage and host cap, quota and model hold applies. A 403, 409 or 422 is a `Refused` fire, which
raises `ScheduleMisfired`. It is never retried or rerouted, and the next occurrence tries again. A created task is
`Delegated`, with the task id in the fire's `createdTaskId`. With `skipIfPreviousOpen`, a fire is
`SkippedPreviousOpen` while the previous fire's task is still open. `PATCH` takes `delegate` and
`skipIfPreviousOpen`. A `PATCH` that changes the task request (role, kind, model, runner, goal, anything in it) or
enables the schedule again needs `acceptSpend: true`, or it is 422 `spend_unacknowledged` with the preview and
changes nothing (CARD-2193); `schedule edit <id> ... --accept-spend` and `schedule enable <id> --accept-spend` send it.
A name, recurrence or `skipIfPreviousOpen` change needs none. A fire that throws anything other than a 403, 409 or 422
is `Failed`. On the command line:
`scripts/antiphon schedule new --delegate --role Review --directory <repo> [--kind K] [--model M] [--worktree] [--runner r]
[--scope s] [--base-ref ref] [--prompt-file f] [--skip-if-previous-open] --accept-spend`. Use
`scripts/antiphon schedule edit <id> [--name] [--prompt|--prompt-file] [--repeat ...]` to change a schedule; for a
Delegate schedule, the prompt is the task goal. A `Prompt` schedule aimed at a keep-six orchestrator previews
`spend: possible`, because its prompt may make the orchestrator delegate. The Schedules page (`/schedules`, GitHub
#185) lists, creates and edits every kind.

GitHub #185 adds relative and idle-aware times, event triggers, ownership and BYOA access:

- **Relative:** `inMinutes` (1..43200) is a one-off that many minutes from now (`Repeat=Once`, no `fireAt`); `PATCH`
  takes it too. `scripts/antiphon schedule new --agent self --in 30m --prompt "check the build"` (`--in` takes `30m`,
  `2h`, `1h30m`, `1d`). `agent: "self"` is the caller's own agent: the CLI sends `ANTIPHON_AGENT_ID`, the server resolves
  it from the task or session token. `name` is optional; the server names the schedule from its timing and prompt.
- **Idle-aware (Prompt only):** `waitForIdle` keeps a due row unclaimed while the agent's session is starting or mid-turn
  ("next time the agent is idle after T"; grace does not apply); `skipIfActive` makes the fire `SkippedActive` when the
  session had activity since the schedule was made, or since its previous fire ("remind me if nothing has happened by
  T"). `skipIfPreviousOpen` on a Prompt schedule skips a fire while the previous fire's prompt is still waiting
  (otherwise a fire supersedes it, as before).
- **Event triggers:** `repeat: Event` with `triggerEvent` (`CardStatusChanged`, `TaskFinished`, `TaskFailed`,
  `ReviewRunFinished`, `ReviewGateOpened`, `AskAnswered`, `AskExpired`, `PrPushed`), `triggerSubject` (the card as
  `CARD-nnnn` or id, the task, run or ask id, or `owner/repo#N` / `owner/repo`; null is any subject, admins only),
  `triggerFilter` (a card's or task's new status, a run's status, a gate kind, or `field=value`) and `triggerOnce`. A
  matching event arms the row (NextFireAt = now) and the same sweep and fire queue fire it, with the same delivery
  options (WhenIdle, `whenTargetDown`, `waitForIdle`, `skipIfActive`, `skipIfPreviousOpen`). The prompt (and a Delegate
  goal) may use the event's fields as `{{card.title}}`, `{{task.result}}` and so on; `GET /api/schedules/triggers` lists
  them, and each fire's `event` holds the event that armed it. Card, task and review events come from the database
  saves (`ScheduleEventCapture`); a PR push comes from the code host's webhooks through the review trigger receiver
  (GitHub #100); an ask's come from its save when it is answered or expires (GitHub #183; `ask.kind=<kind>` filters).
  Several events before one claim arm it once, with the latest.
- **Ownership:** each schedule records its creator (`creatorKind` Person, Task or ByoaKey, `creatorLogin`,
  `creatorTaskId`, `creatorSessionId`, `creatorAgentId`, `creatorByoaKeyId`; older rows are Unknown). When the creating
  task finishes or the key is revoked or expires, the sweep disables the schedule (`creatorEndNote` "disabled: ..."),
  or with `onCreatorEnd: HandOver` passes it to the task's parent task, the session it reports to, or the key's owner
  ("handed over to ...").
- **Permissions:** admins (the review operator: instance scope and a workflow editor, every person on an instance without
  sign-in; a key only when its owner is and it is not limited to some repositories) may schedule into anything. A person
  or BYOA key may schedule only into agents whose `ownerLogin` (`PATCH /api/agents/{id}` `ownerLogin`; null is the
  instance's own) is their login. A task or session token may target its own agent, its delegates' agents, and agents
  with its own agent's owner (so with no owners set, orchestrators keep today's reach). A card whose assigned agent is
  closed to the caller is refused. Only an orchestrator token may schedule delegate tasks. A refusal is 403
  `schedule_target_forbidden`; a non-admin caller lists only schedules it made or may target.
- **BYOA:** `schedules.read` (GETs and preview), `schedules.write` (create, PATCH, DELETE, fire-now for Prompt and Card;
  a Card schedule also needs `cards.write`; a Command schedule also needs the key to act for an admin), `schedules.spend`
  (implies write; also Delegate, ReviewRun and card starts, with `acceptSpend`; `experiments.run` is accepted instead). `scripts/antiphon schedule` sends `ANTIPHON_API_KEY` as
  `X-Antiphon-Api-Key`.

`kind: ReviewRun` (GitHub #69) starts a review-engine run each fire. `reviewRun` is `{ host, repo, prNumber?, baseSha?,
headSha?, workflowRevisionId?, dryRun? }`. GitHub needs `prNumber`. Local needs `baseSha`, and refs such as `main~20` are
allowed, so a Local schedule can review a moving range. `workflowRevisionId` runs a saved revision instead of the
repository's current one. Create needs `acceptSpend: true`, and the preview says `spend: immediate review run`. A
fire runs as `system:schedule` with the trigger `schedule:<schedule id>`. A started run is `ReviewStarted`, with its
id in the fire's `createdReviewRunId`. A 403, 404, 409 or 422 is `Refused`. With `skipIfPreviousOpen`, a fire is
`SkippedPreviousOpen` while the previous fire's run is still queued or running. A GitHub PR with an open live run
gets that run back. A dry run always starts a new run. `PATCH` takes `reviewRun` and `skipIfPreviousOpen`. On the command line: `scripts/antiphon schedule new --review-run --repo <owner/name> (--pr <n> | --base <ref> [--head <ref>]) [--host GitHub|Local] [--workflow-revision <id>] [--dry-run] [--skip-if-previous-open] --accept-spend`.

`kind: Command` (GitHub #257) runs a command the repo declares in `.antiphon/commands.yaml` each fire. `command` is
`{ repo, command, runner?, host?, allowOverlap? }`: `repo` is owner/name, `command` names an entry of the file (the API
never takes command text, argv or a script), `runner` is `server` (the default), a runner id, or `any`, and `host` is
the code host the file is read from (GitHub by default). Only an admin, or a BYOA key acting for one, may create,
`PATCH` or fire one: anyone else, a task or session token included, is 403 `schedule_command_forbidden`, and being
its creator is not enough. Saving checks the command at the default branch head (undeclared is 422), that a named
runner exists, and that a connected named runner has opted in, allows the repo and matches the command's `os` and
`needs`; a preview reports the same as warnings. `skipIfPreviousOpen` is `!allowOverlap`: a fire is
`SkippedPreviousOpen` while the previous fire's command still runs (a run older than 6h30m no longer blocks).

A fire reads the file at the default branch head, records that SHA on the fire (`commandSha`), picks the machine (the
server, the named runner, or the first connected runner that may run it), marks the fire `CommandRunning` and hands
the run to the command worker; nothing is retried. An undeclared command or no machine that may run it is `Refused`
before anything runs. The machine reads the definition from its own checkout at that SHA, runs it in a scratch
worktree there, and the worker records `CommandOk`, `CommandChanged` or `CommandFailed` with `commandRun` (where, the
exit code, duration, whether it timed out, the last 60 log lines, and the JSON report). A command reports through its
last stdout line: `{"status":"ok|changed|failed","summary":"...","links":["https://..."]}`. A refusal, a timeout or a
non-zero exit is failed whatever it says; no report on exit 0 is ok. A changed or failed fire is a Needs me item
(`JobReport` or `JobFailed`) for the schedule's creator, or for operators when it has no creator login, until
`POST /api/schedules/{id}/fires/{n}/seen` (the creator or an admin) or `Schedules:CommandNoticeDays` (14) pass. A
server restart fails the fires it was following. `.antiphon/commands.yaml` is checked by `POST /api/config/check`
(kind `commands`). Settings: `Schedules:CommandsOnServer` (true), `CommandServerTags`, `CommandScratchRoot`,
`CommandWorkers` (2), `CommandNoticeDays` (14); on a runner, `SessionRunner:ScheduledCommands` (see
[command-schedules.md](command-schedules.md)).

### Runner profiles and credentials

`AgentTuiEndpoints.cs`, `ApiKeyEndpoints.cs` — see
[ai-agent-tui-configuration.md](ai-agent-tui-configuration.md) and
[agent-credentials.md](agent-credentials.md).

CARD-0167 adds `providerEndpoints` to project create/PUT/read DTOs: a complete replacement map
keyed by `ClaudeCode`, `Grok` or `Codex`, each value `{ "baseUrl": "http://127.0.0.1:8088",
"apiKeyName": "proxy-key" }` (sentinel example). Null/omitted leaves the map unchanged; `{}` clears.
`PUT /api/projects/{id}` still requires the other project fields; retain them from a fresh GET.
Agent create/PATCH/read DTOs add `providerEndpointMode` (`Inherit`, `Endpoint`, `Direct`) and
`providerEndpoint` (the same URL/name shape). Endpoint mode requires an endpoint; Inherit/Direct
require no own endpoint. Null fields together leave an existing setting unchanged; set the mode
explicitly to clear an own endpoint. Direct does not remove generic env values.

Save validates HTTP(S) URL shape and key names; Codex requires a key name. Invalid input is 422
(`provider_endpoint_unsupported_kind`, `provider_endpoint_key_required` and field-specific URL
codes). A missing named key produces a `warnings` entry without rejecting save; launch refuses
`api_key_not_found`. GET runner-types adds a `providerEndpoint` descriptor with `supported`,
`keyRequired`, `environmentNames` and `argumentTemplate`. These are names/templates, never key
values. Runner-bound Claude/Codex credentials still refuse `phone_home_env_refused`. See
[provider endpoint operations](agent-credentials.md#provider-endpoint-operations-card-0167).

```
GET    /api/agent-tui/runner-types                           per-kind capability catalogue
GET    /api/agent-tui/profiles     POST /api/agent-tui/profiles
GET    /api/agent-tui/profiles/{id}   PATCH …   DELETE …   POST …/duplicate
PUT    /api/agent-tui/profiles/{id}/secrets/{environmentName}    write-only
DELETE /api/agent-tui/profiles/{id}/secrets/{environmentName}
GET    /api/agent-tui/profiles/{id}/models    POST …/models/refresh
GET    /api/agent-tui/profiles/{id}/capabilities
POST   /api/agent-tui/profiles/{id}/validate  GET /api/agent-tui/validation-runs/{runId}
GET    /metrics/agent-tui                                    (root, not under /api)

GET    /api/api-keys   GET /api/api-keys/global
PUT    /api/api-keys/{name}          DELETE /api/api-keys/{id}
GET    /api/projects/{projectId}/api-keys    PUT /api/projects/{projectId}/api-keys/{name}

POST   /api/delegation-capabilities                  issue (201, body includes token + storePath hint)
GET    /api/delegation-capabilities                  list (no token)
GET    /api/delegation-capabilities/{id}             detail (no token)
POST   /api/delegation-capabilities/{id}/rotate      200, new token
POST   /api/delegation-capabilities/{id}/revoke      200, no token
```

Secret and key **values are write-only** — nothing reads one back out over HTTP. Capability GET
list/detail never include the raw token; issue/rotate return it once for `scripts\antiphon.cmd capability` (Windows, DPAPI).
All three capability POST routes require `X-Antiphon-Operator-Token` after the usual API admission checks.
An admitted request with a missing or invalid operator credential receives `403 operator_token_required`
before any request body binding or grant lookup. Revoke and metadata responses contain no bearer or hash.
`IssueDelegationCapabilityRequest` / `DelegationCapabilityDto` live in
`server/Application/Dtos/DelegationCapabilityDtos.cs`.

### Channels

`ChannelEndpoints.cs`

```
GET    /api/channels/consumer                effective inbound consumer identity (group/topic/enabled/broker host-port allowlist)
GET    /api/channels                         the catalog (rows appear on first inbound message)
GET    /api/channels/wake-worker             CARD-1716 heartbeat: the inbound wake worker's last completed pass (completedAt, rowsSeen, rowsQueued, sessionsSkippedBusy, elapsed); null until one completes
GET    /api/channels/outbound-profiles       configured profile previews (project, worker, trigger, prompt revision, timeout)
POST   /api/channels/outbound-deliveries/{id}/retry  explicit uncertain-publication retry; body {"acknowledgePossibleDuplicate":true}
POST   /api/channels/outbound-deliveries/{id}/resume explicit Held retry after original channel binding is repaired
PATCH  /api/channels/{id}                    bind/unbind an agent, preamble, enable/disable, outboundAgentProfile / clearOutboundAgentProfile
```

`ChatChannelService.SendAsync` is an internal proactive send primitive, not an HTTP route. It
bypasses outbound conversion and produces a `ChannelReply` on `channels.outbound`; a disabled
channel is `409 channel_disabled`. There is deliberately no general `POST /{id}/send` route.

`outboundAgentProfile` is an explicit per-channel selection. The named profile must pin a
delegatable worker on the inbound agent's project and a prompt file inside its workspace. A
selected agent reply is accepted as a durable outbound delivery first; it appears on the same
`channels.outbound` topic only after optional conversion and validation. An omitted PATCH field
leaves the binding alone; `clearOutboundAgentProfile: true` clears it. The channel UI previews worker, trigger, deadline,
prompt revision and the automatic metered invocation before a binding is saved.

`ChatChannelDto` (`server/Application/Dtos/ChatChannelDtos.cs`): `lastMessageAt` / `lastAuthor` /
`lastMessagePreview` are inbound only. `lastReplyAt` / `lastReplyPreview` are the last outbound
reply (agent or server-composed). Do not read inbound silence as agent idleness.

`ChannelBridge:MachineTurnTextOrigins` (default `Delegation`, `Check`, `Scheduled`) is the
dial for delivering a machine-triggered turn's plain text as a follow-up; empty is attachments
only. `Channel` / `Ui` / `Supervision` are rejected. Exact `NO_REPLY` opts out. System stays
marker-only unless listed. `Digest:WakeOnIncidentKinds` (default `ChannelReplyLost`) is the
pager kinds for `IncidentPageNotifier`.

The whole inbound/outbound model is [messaging/build-your-own-gateway.md](messaging/build-your-own-gateway.md).

### Orchestration and workflows

`OrchestratorEndpoints.cs`, `WorkflowEndpoints.cs`, `GateEndpoints.cs`, `CascadeEndpoints.cs`,
`ArtifactEndpoints.cs`

```
GET    /api/orchestrator/state    POST /api/orchestrator/pause | /resume | /tick
                                  running = card-spawn sessions plus the current session of every
                                  Dispatched/Working non-Check task; Blocked and interactive
                                  sessions excluded.

GET    /api/workflows  |  /api/workflows/{id}     POST /api/workflows
POST   /api/workflows/{id}/pause | /resume | /abandon | /visit | /close
DELETE /api/workflows/{id}        GET /api/workflows/{id}/delete-info
GET    /api/workflows/{id}/branch-diff  |  /file-content
GET    /api/projects/{projectId}/feature-status/{featureName}

POST   /api/workflows/{id}/gates/approve | /reject | /prompt | /comment | /go-back
POST   /api/workflows/{id}/cascade        GET /api/workflows/{id}/cascade/affected

GET    /api/workflows/{id}/artifacts
GET    /api/workflows/{id}/artifacts/{stageId}
GET    /api/workflows/{id}/artifacts/{stageExecutionId}/section-reviews
POST   /api/workflows/{id}/artifacts/{stageExecutionId}/section-reviews
DELETE /api/workflows/{id}/artifacts/{stageExecutionId}/section-reviews/{**sectionPath}
```

### Review engine

`ReviewRunEndpoints.cs` and `ReviewAuthEndpoints.cs` serve the PR review engine. See the
[feature API contract](features/012-review-engine/api.md) for DTO fields, enums and errors and
the [operator examples](ops-http.md#pr-review-engine) for common reads. IDs are GUIDs.
A run's `subject.repositoryKey` is the immutable repository identity `issuer|id` captured at intake, the
value `POST /api/review-workflows/revisions` takes for a `Repository` save; null for local and legacy subjects.
Success is HTTP 200 unless shown otherwise. The [sign-in gate](#0-authentication) applies to these
routes except the four `/api/review-auth/*` routes. In GitHub mode, gate decisions follow
`Review:Auth:RequiredRepoPermission` and the viewer's access grants. People in
`Review:Auth:AllowedLogins` have a grant for gate decisions on every review repo. The gate reports
`viewerCanDecide` and `viewerCannotDecideReason`. With sign-in off and `Review:HeaderViewerRequiredRepoPermission` set (GitHub #96),
a decision needs that permission for the viewer's mapped login, and `viewerCanDecide` carries the same check; a refusal
is 403 `review_gate_repo_permission`. An unknown value stops the server at startup and refuses every decision, and a
Local review's gates are refused while it is set (CARD-2196, getting-started 7.1).

| Method | Route | Request | Response |
|---|---|---|---|
| GET | `/api/review-runs` | Optional query `status` (one status, or a list comma-separated or repeated, GitHub #116), `active` (`true`: leave finished runs out in the query; finished is `Merged`, `Closed`, and `Failed` after `Review:RunsList:FailedActiveDays`, default 7, GitHub #116), `repo`, `stage`, `q` (GitHub #280: a review list query: qualifiers, `OR`, parentheses, `-` negation and free text over the title, branch, repo, author or PR number, `docs/features/012-review-engine/queue-filters.md`; 400 `invalid_query` when it does not read), `gate` (a `ReviewGateKind`: only runs with that gate open, GitHub #90). An unknown status or an `active` other than `true`/`false` is a 422. | `{ items: ReviewRunSummaryDto[], total, activeOnly, finished, finishedHidden, failedActiveDays }`, newest update first. `finished` counts the finished runs matching the other filters; `finishedHidden` is that count when `active=true` left them out, otherwise 0. Each item has `openGate` `{ id, kind, nodeId, title, assignee, assigneeLogin, addressedTo, openedAt }` or null: the gate the run is parked on, with a readable title such as `Merge gate`, `Approval gate` or `Human review (bot-round limit)`. The run detail has it too. GitHub #227: `reasonDetails` is why the gate waits for a person, `[{ kind, text, checkId?, title?, severity? }]` (a check reason carries the check's id, title and severity); the run detail's `gates[]` and the needs-human-approval and gate executions in `nodes[]` carry it too. GitHub #226: `assigneeLogin` is who claimed the gate (Pick up is `POST /api/review-gates/{id}/assign` with the viewer's login), null when unclaimed; `addressedTo` lists the logins the gate's open ask is addressed to. The runs page sections read both. GitHub #165: optional query `eval`, `suite`, `case` and `variant`: only the eval case runs with those labels. GitHub #236: optional query `author` (a login, leading `@` ignored, case-insensitive; `me` is the viewer): only that person's PRs. GitHub #281: each item carries `sections` (the keys of the viewer's sections whose query matches it); optional query `groupBy=sections` adds `groups: [{ key, name, kind, team, order, collapsed, hidden, runIds }]`, the runs placed in the viewer's sections (`docs/features/012-review-engine/queue-sections.md`); any other `groupBy` is a 400. GitHub #293: a queued run carries `queue` `{ position, ahead, liveAhead, waiting }`, its place among all the instance's queued runs in the executor's claim order (live runs first, then eval and dry runs, oldest update first) and what it waits for; the run detail has it too; absent for any other run. |
| GET | `/api/review-runs/kpis` | | `ReviewKpisDto` with counts, rounds, cost and model usage |
| GET | `/api/review-runs/credential-profiles` | | GitHub #157. `ReviewCredentialProfileDto[]`: `Default` and each `Review:Credentials:Profiles` entry (and any name still on recorded executions) with `allowedRepos`, `spendCapUsd`, `spendCapDays`, `fallbackToDefault`, `costUsd` (all node executions under it), `windowCostUsd` (in the cap window), tokens, `executions` and `capReached`. No key or key name is returned. Instance-wide access (profiles are admin configuration). GitHub #158: `keys` lists each key the profile names (`slot`, `source` `file`/`config`/`stored`/`inline`, `fingerprint` with `last4` and `sha256Prefix`, `lastChangedAt`, `readAt`, `problem`), never the value. GitHub #303: `notifyAtPercent` (empty when none), `notifyAtUsd` and `notify` (`channel`, `users`) are the profile's cap warnings and targets. |
| GET | `/api/admin/credentials` | | GitHub #158. `ReviewCredentialKeyDto[]`: every key the credential profiles name, plus the providers' own configuration keys calls have read (`own:<id>`), read now, with fingerprint (last 4 characters and SHA-256 prefix) and last-changed time; never a value. Instance administrator only (instance-wide access, on `Review:WorkflowEditors` when set, not a BYOA key): otherwise 403 `review_admin_required`. |
| POST | `/api/admin/credentials/reload` | No body | GitHub #158. Drops the cached key files, reloads every configuration source and reads every key now, logging each change with its fingerprint; returns the same list as `GET /api/admin/credentials`. Calls and CLI processes already started keep their key; the next ones use the new key. Instance administrator only (403 `review_admin_required`). |
| GET | `/api/credentials` | | GitHub #159. `StoredCredentialDto[]`: the signed-in person's and their teams' stored LLM credentials (an instance administrator sees all), metadata only: `id`, `profile` (`cred:<id>`, the credential profile to select it by), `name`, `ownerKind` (`user`/`team`), `owner`, `provider`, `baseUrl`, `allowedRepos`, `allowedProviders`, `allowedBaseUrls`, `expiresAt`, `spendCapUsd`, `spendCapDays`, `ownerRunsOnly`, `fingerprint` (`last4`, `sha256Prefix`), `keyWrapper`, `status` (`active`/`expired`/`revoked`), `createdAt`, `createdBy`, `lastRotatedAt`, `lastUsedAt`, `lastTestedAt`, `revokedAt`, `revokedBy`, `spentUsd`, `windowSpentUsd`, `executions`, `canManage`, `canRevoke`. Never a value. Not open to BYOA keys. `Cache-Control: no-store`. |
| POST | `/api/credentials` | `{ name, value, provider?, ownerTeam?, baseUrl?, allowedRepos?, allowedProviders?, allowedBaseUrls?, expiresAt?, spendCapUsd?, spendCapDays?, ownerRunsOnly? }` | GitHub #159. 201 `StoredCredentialDto`. The value is write-only: sealed with AES-GCM under its own data key, wrapped by the master key (`Review:Credentials:Store:KeyWrapper`), never returned or logged. `ownerTeam` must be a team the person is in (403 `llm_credential_team_required`). 422 for a missing name or value, a value with a line break, a bad URL, a past expiry or `ownerRunsOnly` on a team credential; 409 `llm_credential_limit` past `MaxPerOwner`; 503 `llm_credential_protection_unavailable` when the master key is not available; 403 `llm_credential_store_disabled` when the store is off. |
| GET | `/api/credentials/{id}` | | GitHub #159. One `StoredCredentialDto`; 404 for a credential the viewer neither owns nor administers. |
| PATCH | `/api/credentials/{id}` | `{ name?, value?, baseUrl?, allowedRepos?, allowedProviders?, allowedBaseUrls?, expiresAt?, clearExpiresAt?, spendCapUsd?, spendCapDays?, clearSpendCap?, ownerRunsOnly? }` | GitHub #159. `value` rotates the credential (a new data key and fingerprint); the other members replace that part of the scope. The next model call in this server uses the change; a call already sent keeps its key. Owner or team member only (403 `llm_credential_owner_required`); 409 `llm_credential_revoked` for a revoked credential. |
| DELETE | `/api/credentials/{id}` | | GitHub #159. Revokes it: the ciphertext and wrapped data key are erased and the next call under it fails with the reason. Owner, team member or instance administrator. Returns the revoked `StoredCredentialDto`. |
| POST | `/api/credentials/{id}/test` | `{ provider? }` | GitHub #159. One cheap completion ("reply OK") through an HTTP completion provider (`openai-chat`, `anthropic-messages`) under the credential: `{ ok, provider, model, latencyMs, failureKind, statusCode, message, remainingThisHour }`, never the value. At most `Review:Credentials:Store:TestCallsPerHour` per credential (429 `llm_credential_test_rate_limited` with `Retry-After`). Owner or team member only. |
| GET | `/api/credentials/{id}/events` | `?limit=` | GitHub #159. The audit trail, newest first: `{ id, action (created, rotated, updated, used, tested, revoked, rewrapped), actor, runId, detail, createdAt }`; one `used` event per run that used it. Fingerprints only. |
| POST | `/api/admin/credentials/rewrap` | No body | GitHub #159. Master-key rotation: every active stored credential's data key is unwrapped and wrapped again under the current master key (`Review:Credentials:Store:KeyWrapper`, `MasterKeyFile`, with older files in `PreviousMasterKeyFiles`); ciphertexts and secrets are unchanged. `{ keyWrapper, rewrapped, skipped, problems }`. Instance administrator only (403 `review_admin_required`). |
| POST | `/api/review-runs` | `{ host, repo, prNumber?, baseSha?, headSha?, title?, dryRun?, workflowRevisionId?, cliProfile?, modelCache?, workflowOverlay?, newRun?, enableChecks? }`. GitHub #209: a run of the same repo, PR and head SHA that is open or finished with a posted outcome (a live run that did not fail; a dry run whose writes were published or promoted; for a new dry run, any earlier dry run that did not fail) refuses a second one with 409 `review_run_exists_for_head` and `existingRunId`, `existingStatus`, `existingDryRun`, `existingOutcome`, `headSha`; `newRun: true` starts it anyway (never a second live run beside the PR's open run, which still comes back with `existing: true`). Eval case runs are exempt; polling, Kafka, schedule and layer re-merge intake get the earlier run back with `existing: true`, a comment command replies that no review started.. `modelCache` (GitHub #118: `use`, `refresh` or `bypass`) is how the run uses an active model-call cache (`Review:ModelCache:Mode`); any other value is a 422. Each execution in `nodes[]` then carries `cacheStatus` (`hit`, `miss`, `bypassed`), `cacheKey`, `cacheSavedUsd` and (GitHub #136) `cacheReason`, the one-line reason the step kept, and the run carries `modelCache` and `cacheSavedUsd`. `cliProfile` (GitHub #120: `claude-code` or `codex`) runs the reviewers on that CLI profile on the `cli` transport, ahead of the group, repo and instance profiles; an unknown profile, or one that cannot stay read-only (`grok`), is a 422. Each reviewer execution in `nodes[]` then carries `cliName` and `cliVersion`. `workflowRevisionId` (GitHub #69) pins the run to that saved revision, which must be an instance or system revision or one saved for this repository; otherwise the answer is 422. `dryRun: true` (GitHub #88) reads the PR and sends nothing to the code host: statuses, the review, the approval, replies, branch updates and the merge are kept on the run as `dryRunWrites` (`{ at, kind, sha, summary, body, comments }`; the shape and kinds are in [the review engine API](features/012-review-engine/api.md)). It stops as `Closed` at the first enabled gate or wait, saying what it would have waited for, or before branch maintenance. A dry run is never the PR's open run. GitHub takes `owner/name` and a positive `prNumber`. Local requires `baseSha` and defaults `headSha` to `HEAD`. `credentialProfile` (GitHub #157) names a `Review:Credentials:Profiles` entry whose key, base URL and headers every model call of the run uses (decision and completion providers, CLI and delegated reviewers); without it the trigger source's profile (`Review:Credentials:Triggers`), then `Review:Policy:Repos:<repo>:CredentialProfile`, then `Review:Policy:CredentialProfile`, then `Default` (each provider's own key) applies. A profile that is not configured, or whose `AllowedRepos` leave this repo out, is a 422 on `credentialProfile`. The run and each execution in `nodes[]` carry `credentialProfile` (null is `Default`). `policyOverrides` (GitHub #160) is the run's own policy layer in the shape of `Review:Policy` (camelCase), for example `{ "post": [{ "round": 1, "minConfidence": 0.4 }], "approval": { "blockMinConfidence": 0.5 } }`, merged by key over the instance, org, team, workflow graph and repo file (`.antiphon/review/policy.yaml` at the base SHA) layers; the effective policy and its hash are stamped on the run (`GET /api/review-runs/{id}/policy`), and a run with any layer above the instance reads that stamp for its whole life. An unknown key, a bad value or a value outside an instance guard is a 400 `review_policy_rejected`; lowering an approval or human gate without being a review policy administrator is a 403 `review_policy_admin_required`. Dry runs take it too. GitHub #210: `enableChecks` (check ids, at most 50) makes each named check `active` for this run alone, whatever its status (shadow, candidate, retired), so one PR can try a check without editing a layer; selection still applies its triggers and `applies` question. It needs `dryRun: true` (422 on `enableChecks` otherwise); an id the catalogue lacks is a problem on the select step, and the select summary names each enabled check (`run enables X (was shadow)`). | 201 `ReviewRunDetailDto` with a `Location` header for a new run. A GitHub pull request keeps one open (not `Closed`) run: repeated or concurrent intake returns that run as 200 with `existing: true` and changes nothing; after an explicit close the next intake creates a new run and the closed history stays. 403 `review_run_repo_scope` without a grant for the repository, checked before any lookup. GitHub #179: `policyOverrides` outside a guard of the instance or any layer (a bundle's `layer.yaml` `guards.policy`) is 400 naming the guard and the layer that set it; a `workflowRevisionId` whose graph drops a node a guard locks is 400 `review_guard_rejected`. GitHub #81 follow-up: `workflowOverlay` is the run layer's `workflow.yaml` overlay (YAML text, `extends: pr-review` plus operations), applied last in the overlay stack (after the org, team, facet and repo bundles) under every layer's guards; it needs policy admin rights (403 `review_workflow_overlay_forbidden`), with `workflowRevisionId` it is 422, and an overlay that does not apply is 422 naming its conflicts. Every node an applied overlay skipped is in `configBundles.skippedNodes` (`node`, `layer`, `next`). |
| POST | `/api/review-runs/resolve` | `{ text }`: a pull request link, `owner/repo#N`, a folder of a configured local repo, or free text for the `Review:Intake:Chain` model | 200 `ReviewIntakeResolutionDto`: `status` (`Resolved`, `Ambiguous`, `Unresolved`), the `request` to post to `/api/review-runs`, the title and the `steps` that read the text. Creates nothing. Requires instance-wide access. 422 for empty text. |
| POST | `/api/review-runs/demo` | No body | `{ items: ReviewRunSummaryDto[], total }` for seeded runs. Requires instance-wide access. 404 when `Review:DemoSeedEnabled` is false. |
| GET | `/api/review-triggers` | | GitHub #100. `ReviewTriggerStatusDto`: `enabled`, `healthy`, `state` (`off`, `stopped`, `healthy`, `unhealthy`), `lastMessageAt`, `lastConsumeAt`, `lag` (messages waiting), `lastError`, `decodeFailures`, `handled`, `ignored` and `failed` counts by event type, and `pollingIntervalSeconds` in force. Instance-wide access. |
| GET | `/api/review-triggers/repos` | `?state=enrolled\|seen` | GitHub #100 trigger opt-in. Enrolled repositories, or recorded unenrolled ones (`seen`), with topics, custom properties, layer team and how each was enrolled (user or `selector:<org rule>`). |
| PUT | `/api/review-triggers/repos/{repositoryId}/enrollment` | `{ enrolled, repo? }` | Enrols or unenrols a repository; `repo` (`owner/name`) is required for a repository not yet in the catalogue. Anyone with write access to the repo or a member of its layer team. |
| PUT | `/api/review-triggers/repos/{repositoryId}/layer-team` | `{ team }` | Sets the repository's layer team (`org/team`), or restores the CODEOWNERS default with `null`. |
| GET | `/api/review-triggers/caps` | - | GitHub #303: the open cap notices (a reached trigger budget or credential spend cap, and warnings): `[{ id, capKind, scope, key, label, event, threshold, limit, used, window, windowStart, resetsAt, blocked, firstRepo, firstPr, firstRunId, createdAt, skipped: [{ repo, pr, headSha, at }], text }]`. Skipped PRs are those of repositories the viewer can see. |
| POST | `/api/review-triggers/caps/{id}/run-skipped` | - | GitHub #303: reviews each PR a reached trigger budget skipped (that the viewer can see) through the create-run path: `{ started: [{ repo, pr, runId, existing, error }] }`. |
| GET | `/api/review-triggers/decisions` | `?repositoryId=&pr=&runId=&limit=` | Recent trigger decisions (start, ignore, behind, ...) with the deciding rule and reason, newest first; `limit` defaults to 25, at most 100. Scoped to the repositories the viewer can read. |
| GET | `/api/review-triggers/rules/{scope}/{key}` | | The database or configuration rule at a scope (`instance`, `org`, `team`, `repo`, `user`) and its effective settings. |
| GET | `/api/review-triggers/rules/{scope}/{key}/inherited` | | What the scope inherits: effective settings, per-field provenance, locks, the repo policy file layer (`repo` scope) and today's run count, round count and spend (USD) against `maxRunsPerDay`, `maxRoundsPerDay` and `maxUsdPerDay`. |
| GET | `/api/review-triggers/rules/{scope}/{key}/revisions` | | Revision history of the scope's database rule, with actor and time. |
| GET | `/api/review-triggers/rules/{scope}/{key}/overrides` | | Opt-outs from locked fields at this scope (active and removed, newest first), with their reasons. |
| PUT | `/api/review-triggers/rules/{scope}/{key}` | `ReviewTriggerRuleSettings` | Replaces the scope's database settings (start, updates, debounce, locks, selectors, budgets, `paths` entries, `appliesTo`); 400 names the offending field or pattern. |
| DELETE | `/api/review-triggers/rules/{scope}/{key}` | | Removes the scope's database settings; the revision history is kept. |
| GET | `/api/review-context/map` | `?repo=owner/name` (required), optional `?kind=file\|folder\|pattern`, `?limit=` (1-1000, default 100) | GitHub #274. `{ repo, repos, halfLifeDays, minPullRequests, since, truncated, items }`: the repository's context-miss map. `repo` is the map's repository (an alias's target, lower-case), `repos` every name whose evidence it holds. Each item: `{ kind, key, score, pullRequests, runs, calls, outsidePackRuns, heldRuns, heldShare, heldAndUsed, repoWide, groups, firstSeen, lastSeen, pin, evidence: [{ runId, repo, prNumber, at }] }`, pinned first, excluded last, then by `score` (distinct changes weighted `0.5^(age / HalfLifeDays)` by latest lookup). `pullRequests` counts each PR number once, or each pinned `baseSha...headSha` pair for unnumbered reviews, falling back to the run for incomplete pairs (GitHub #305). Instance scope or a grant on every name in `repos`, else 404. 400 for a bad `repo`, `kind` or `limit`. |
| PUT | `/api/review-context/map/pins` | `{ repo, kind, key, action }`, `action` `pin` or `exclude` | GitHub #274. Pins or excludes one map item (replacing its previous pin) and returns `{ repo, kind, key, action, setBy, createdAt }`. A pinned file is always a context-plan history candidate; an excluded file, or any file under an excluded folder, never is. Operator or write access to the repository, else 403. |
| DELETE | `/api/review-context/map/pins` | `?repo=&kind=&key=` | GitHub #274. Removes an item's pin or exclude; 204, or 404 when it had none. |
| GET | `/api/review-costs/{view}` | `view` `authors`, `teams` or `repos`; optional `?days=` (1-366, default 30) or `?since=`, `?team=`, `?repo=`, `?bots=` (default true), `?teamBy=author\|owner`, `?rapidMinutes=` (1-1440, default 10), `?format=json\|csv` | GitHub #276. `{ by, since, until, teamBy, rapidMinutes, bots, team, repo, truncated, total, rows }` for the runs started in the window that the viewer may read (dry runs and eval runs left out). Each row: `key`, `bot`, `pullRequests`, `rounds`, `roundsPerPrMedian`, `roundsPerPrMax`, `costUsd`, `costPerPr`, `costPerRound`, `botOnlyRounds`, `pushRounds`, `commandRounds`, `otherRounds`, `rapidFollowUps`, `findingsRaised`, `findingsFixed`, `findingsRaisedPerRound`, `findingsFixedPerRound`, `limitRounds`, `roundsPerPr` (oldest run first) and `runs`. Every run is in one row, so the rows add up to `total`. `format=csv` returns the rows and the total as CSV. |
| GET | `/api/review-costs/runs/{runId}` | optional `?teamBy=`, `?rapidMinutes=` | GitHub #276. One pull request's rounds: `{ run, rounds, otherCostUsd, rapidMinutes }`; each round has `iteration`, `round`, `trigger`, `kind` (push, command or other), `startedAt`, `minutesSincePrevious`, `costUsd`, `findingsRaised`, `findingsFixed`, `botOnly`, `hitLimit` and `rapidFollowUp`. 404 when the viewer may not read the run. |
| GET | `/api/review-stats/code-host` | Optional query `endpoint` (method, space, normalized route), `caller`, `before` (exclusive sequence cursor) | CARD-2574. Authenticated review operators only. Returns recent GitHub calls with latency in milliseconds and body sizes in bytes, plus totals by endpoint and caller. Both filters apply to the totals and history. Use `nextBefore` for the next page of up to 50 older calls. `Cache-Control: no-store`. |
| GET | `/api/review-stats/reconcile` | | GitHub #324. Review operators only. `{ last }`: the last daily reconcile (null before the first): `startedAt`, `finishedAt`, `trigger` (`daily` or `operator`), `tracked`, `checked`, `drifted`, `fixed`, `recorded` (read for the first time), `failed`, `left` (over `MaxPullRequests`) and `items`, one per pull request that drifted or failed: `{ repo, pr, runId, drift[], action, error }`. `action` is `refreshed`, `none` or `failed`. `Cache-Control: no-store`. |
| POST | `/api/review-stats/reconcile` | | GitHub #324. Review operators only. Runs a reconcile pass now (it waits for one already running) and returns its report. `Cache-Control: no-store`. |
| GET | `/api/review-stats/teams/{org}/{team}` | optional `?days=` (1-92, default 7) or `?since=` and `?until=` (default now) | GitHub #298. A team's review stats over the period and the period before (`{ kind, target, current, previous, link, truncated }`): volume, speed, quality, cost, hot spots and people, for the runs the viewer may read. Each run counts under its first code-owner team, so the PRs, rounds and cost are the #276 cost report's with `teamBy=owner`. `docs/features/012-review-engine/stats-digests.md`. |
| GET | `/api/review-stats/checks` | optional `?team=` (org/team), `?repo=`, `?days=` (1-92, default 7) or `?since=` and `?until=` | GitHub #358. Each check's selection, reviewer spend (own groups wholly, shared groups split equally), findings, outcomes, value (strict precision, pushback, ignored rate, cost per useful finding), the period before, and flags from `Review:Stats:Checks`; plus each reviewer group's calls and cost, for the runs the viewer may read. `docs/features/012-review-engine/stats-digests.md`. |
| GET | `/api/review-stats/replies` | optional `?team=` (org/team), `?repo=`, `?days=` (1-92, default 7) or `?since=` and `?until=` | GitHub #388. How the replies on finding threads were read, per list of outcomes and first model: how many were held against `ReplyIntent:MinConfidence`, went to the judge, were answered, agreed, and were turned from fixed into something else, for the runs the viewer may read. |
| GET | `/api/review-stats/people/{login}` | as the team route; `login` `me` is the viewer | GitHub #298. A person's review stats: their PRs, rounds, cost, findings received and fixed, the gates they decided, and their team's medians. |
| POST | `/api/review-triggers/explain` | `{ repo, pr }` or `{ repo, facts }` | Runs the trigger resolver for a PR (or what-if facts) and returns the decision, per-field provenance, locks and opt-outs, and the per-file table (first 200 files) with the deciding file per field. |
| GET | `/api/review-triggers/coverage` | `?since=&kind=` | Event coverage report: grouped counts of `unrecognised`, `fallback_poll`, `missed` and `late` notes with first/last seen, the share of fallback polls that found a change, and up to three samples. Instance-wide access. |
| GET | `/api/review-layers` | | GitHub #177. The configured layer bundles (org, teams, facets) with their pins (locked commit, upstream now, watched source state, re-merge proposal and whether a re-merge was requested), every override item with its drift state (`current`, `drifted-clean`, `drifted-touched`, `conflict`, `unlocked`), and a `proposedLock` for a bundle with no lock or only untouched-part drift. Each bundle has its configured `ref` and its `sha`, the commit it was read at (a floating `Ref` is resolved to its commit, never stamped as the branch name). Reviews read access. |
| POST | `/api/review-layers/check` | | GitHub #177. Re-reads the bundles and upstreams now and returns the same report as `GET /api/review-layers`. Reviews read access. |
| GET | `/api/review-workflow-overlay/remerge` | | CARD-2164. `WorkflowOverlayRemergeDto { open, conflicts, currentOverlay, proposal, parts, confidence, model, mergeMethod, fromSha, toSha, overlayHash, reasons }`: the instance workflow overlay's re-merge gate after the embedded default moved. Runs keep the last good graph until it is accepted. Instance access; `no-store`. |
| POST | `/api/review-workflow-overlay/remerge/accept` | `ReviewSourceDecisionRequest { toSha, note?, draft? }` | CARD-2164. Accepts the proposed re-merge (or `draft`) for the default hash `toSha`, stores the merged graph and returns the gate. 409 `review_overlay_remerge_not_open` or `review_overlay_remerge_base_moved`; 422 `review_overlay_remerge_invalid` when the draft conflicts, breaks an instance lock or does not validate. Instance access. |
| POST | `/api/review-workflow-overlay/remerge/reject` | `ReviewSourceDecisionRequest { toSha, note?, draft? }` | CARD-2164. Records the re-merge for the default hash `toSha` as rejected (actor, note) and returns the gate. 409 `review_overlay_remerge_not_open` or `review_overlay_remerge_base_moved`. Instance access. |
| GET | `/api/review-artifacts/status` | | GitHub #134. `ReviewArtifactStatusDto`: `store`, `enabled`, `pruneSupported`, `pruneEnabled`, `pruneInterval`, `retentionDays`, `maxTotalBytes`, `runCount`, `totalBytes`, `fileCount`, `oldestDate`, `freeBytes` and `volumeBytes` (file store only), `lowSpaceFreeBytes`, `lowSpace`, `lastPrune` and `detail`. Instance-wide access. `Cache-Control: no-store`. |
| POST | `/api/review-artifacts/prune` | Optional query `dryRun` (default `true`) | GitHub #134. `ReviewArtifactPruneResultDto`: one prune pass of finished runs, by retention and then `Review:Artifacts:MaxTotalBytes`. A dry run deletes nothing and lists what would go; `dryRun=false` deletes. Open runs are never pruned. 422 for a `dryRun` that is not `true` or `false`. Instance-wide access. See [the review engine API](features/012-review-engine/api.md). |
| GET | `/api/review-sources` | | GitHub #68. `ReviewSourceStatusDto[]`: per `Review:Sources` entry, `state` (`current`, `moved`, `not-watched`, `error`), `pinnedSha`, `ref`, `upstreamSha`, `aheadBy`, `changedPaths` under its path, `diff` (cut at 20000 characters), `detail` and `checkedAt`. GitHub #119: `mode` (`checks`, `instructions` or `watch`), `outputs` `{ checks[], instructions[] }` declared by the source, `flagged` (those outputs while `moved`, else empty) and `draft` (the agent's conversion draft for the upstream commit, or null). Instance-wide access. |
| POST | `/api/review-sources/check` | | GitHub #68. Checks every source now and returns the same list. GitHub #165 follow-up: it also reads the running eval evidence of re-merge pull requests (`Review:Layers:MergeEvidence`), posting each comparison that is scored and deciding a merge that waited for it. |
| POST | `/api/review-sources/{name}/draft` | | GitHub #119. Drafts, through the completion chain `Review:SourceDraftChain`, the changes a moved source's upstream diff implies for its declared outputs, and keeps the draft on its status. `ReviewSourceDraftDto` `{ upstreamSha, text, chain, model, costUsd, at }`. 409 `review_source_draft_disabled` (no chain, the default), `review_source_not_moved`, `review_source_not_watched` or `review_source_draft_failed`. Instance-wide access. GitHub #174/#68: for a watched layer upstream (mode `layer`) it runs the agent re-merge instead: the draft adds `method` (`agent-remerge`), `mergeMethod` (`agent` or `lock-refresh`), `confidence`, `conflicts`, `gate` (`auto-approved` or `human`), `reasons`, `items` (per override: file, kind, drift state, changed parts, rationale), `guardHits`, `diffLines`, `commits`, `files`, `oldHash`/`newHash` and, with `Review:Layers:MergeDelivery: pull-request`, `pullRequestNumber`, `pullRequestUrl`, `branch`, `reviewRunId` and `delivery`. GitHub #165 follow-up: with `Review:Layers:MergeEvidence`, `evidence { state (running, attached, failed), suite, variant, baselineEvalId, candidateEvalId, decision, summary, reasons, posted, holdsMerge, problem }`: the layer at the pull request's head against the current pin on `Review:Layers:EvidenceSuite`; an approved re-merge holds its merge until it is attached and merges only with no regression. |
| POST | `/api/review-sources/{name}/accept` | `{ toSha, note?, draft? }` | GitHub #68. Accepts a watched source's upstream commit: `toSha` must be the commit the watcher reports as moved. The source's effective pin moves there while its configured `Sha` is unchanged, and the decision (who, when, old and new SHA, changed paths, note) is recorded. GitHub #119: `draft` is the person's edited or written conversion; absent, the agent's draft is recorded as proposed; the flagged outputs are recorded too. 409 `review_source_not_watched` or `review_source_not_moved`. GitHub #68: for a layer re-merge delivered as a pull request, accepting merges that pull request (best effort; the note says what happened) and the decision records the merge (method, model, confidence, old and new hash, pull request). |
| POST | `/api/review-sources/{name}/reject` | `{ toSha, note? }` | GitHub #68. Records that the upstream commit was looked at and not taken: the watcher reports it as `rejected` until a newer commit arrives. |
| GET | `/api/review-sources/{name}/history` | | GitHub #68. The source's accept and reject decisions, newest first, with (GitHub #119) `flaggedOutputs`, `draft` and `draftOrigin` (`proposed`, `edited`, `manual`). GitHub #68: a layer re-merge decision also has `mergeMethod` (`agent` or `lock-refresh`), `mergeModel`, `mergeConfidence`, `oldHash` and `newHash` (the layer's files before and after) and `pullRequestUrl`; `actor` is the approver (`antiphon:agent-remerge` when the gate passed without a person). |
| GET | `/api/review-evals/suites` | | GitHub #94. `[{ suite, cases[] }]` from `Review:EvalSuitesPath`. Requires instance-wide access; 404 when the path is not set. |
| GET | `/api/review-evals/suites/{suite}/validate` | | GitHub #207. Checks a suite without running it: reads every case file and reports `{ suite, valid, caseCount, invalid, warnings, cases: [{ case, file, valid, errors: [{ field, message }], warnings: [{ field, message }] }] }`. An error is what a start would refuse: a file that does not parse, a bad case name, a field error (an unknown `minSeverity`, `placement` or `statusIn` status, a `pattern` that is not a regular expression, `minPhrases` without or beyond `anyPhrases`, a location with no file or lines, a score bound outside 1 to 5) or a CLI profile it would not run. A warning is a field the case format does not know (a run ignores it) or a case with no expectations (it always passes). Nothing is run or stored. Instance-wide access; 404 for a suite with no folder, 422 for a bad suite name. `Cache-Control: no-store`. |
| POST | `/api/review-evals/suites/{suite}/import` | `{ runId, case, overwrite? }` | GitHub #94. Writes `<suite>/<case>.yaml` from a past run's labelled outcomes: findings fixed, will-fix or accepted, and other reviewers' findings (#64), become `mustFind` (file, line window of 5, severity); dismissed ones become `mustNotPost`. 409 `review_eval_case_exists` without `overwrite`; 422 when the run has nothing labelled. Instance-wide access. |
| POST | `/api/review-evals/runs` | `{ suite, modelCache?, policyOverrides? }` (`policyOverrides`, GitHub #160: every case run's policy overrides, checked against every case's repo before any run starts) (`modelCache`, GitHub #118: `use`, `refresh` or `bypass` for every case run) | 202 `{ evalId, suite, cases: [{ case, runId }] }`: one dry run per case, tagged `eval:<evalId>:<suite>/<case>` on its first iteration. Requires instance-wide access; 422 for a bad or empty suite. GitHub #165: the body also takes `variant?` and `repeats?`. `variant` (a stored variant's name or id) is applied to every case run alone; the request's own `modelCache`, `credentialProfile` and `policyOverrides` win over the variant's, the variant's `workflowRevisionId` and `cliProfile` win over the case's. `repeats` (1 to 10, default 1) runs each case that many times. 202 adds `variant` and each case's `repeat`. Each case run carries its labels: `eval { evalId, suite, case, variant, repeat }` on the run DTO, `antiphon.eval.id|suite|case|variant|repeat` on its trace root span (#112, #125), and `eval` in its `review.run.*` events (#106). 404 for an unknown variant. GitHub #207: `cases` (case names; null or empty runs the whole suite) runs only those cases, so one case is re-run without a one-case suite, and `caseRepeats` (`{ "<case>": n }`, 1 to 10) repeats a named case n times in place of `repeats`; an unknown case, or a `caseRepeats` entry for a case not run, is 422 before any run is created. The eval's score, list headline and comparisons cover the cases it ran. GitHub #294: `modelCacheRefresh` (workflow node ids, at most 20, such as `reviewer`; a fan-out's item node counts) runs those nodes' model calls with `refresh` in every case run while the rest keep `modelCache`; a malformed list is 422. `?preview=true` makes no run and answers 200 `{ suite, variant, runs: [{ case, repeat }], cache }`; `cache` `{ cacheOn, directive, refreshNodes, runs, runsWithoutHistory, steps, expectedHits, expectedMisses, estimatedUsd, expectedSavedUsd, nodes: [{ node, directive, steps, hits, misses, estimatedUsd }], basis, engineVersion, runsByOtherEngine, stepsByOtherEngine, otherEngineUsd, stepsByLayerChange, layerChangeUsd, addedChecks, addedChecksUpToUsd, maxSuiteUsd, warning? }` (GitHub #294 follow-up: steps of an earlier run made by another review engine build count as misses; GitHub #390: steps that read layer files or bundles the start changes against their run count as misses, checks only the start's files hold are priced as an upper bound, and `warning` says when the estimate is over `Review:Evals:MaxSuiteUsd`) estimates the cache from each case and repeat's latest earlier run (the same variant's when there is one); the 202 of a start carries the same `cache`. |
| GET | `/api/review-evals/activation` | | CARD-2183. Activation holds newest first. Each row has `id`, `source`, `suite`, `baselineEvalId`, `candidateEvalId`, `state`, `reason`, `liveHash`, `candidateHash`, and `at`. Requires instance-wide review access. `Cache-Control: no-store`. |
| GET | `/api/review-evals/runs` | Optional query `suite`, `variant`, `limit` (default 25, at most 100) | GitHub #165. The most recently started evals, local and imported, newest first: `[{ evalId, suite, variant, imported, source, startedAt, status (running, done, imported), runs, runsDone, repeats, costUsd, passed, failed, recall, noise, casesChanged }]` (the headline score is null when the suite no longer reads; GitHub #206: it is scored against the cases as each eval started, and `casesChanged` counts the case files edited since). Instance-wide access. `Cache-Control: no-store`. |
| GET | `/api/review-evals/compare` | Required query `evals=a,b,c` (2 to 12 evals of one suite, local or imported) | GitHub #165. Variants by case: `columns[]` (one per eval: `label` (the variant, `import <source>`, or the eval id), `repeats`, `passed`/`scored`, and `recall`, `mustNotPostFailures`, `noise`, `costUsd` per repeat over the suite as `{ mean, min, max, n }`), `cases[]` with a `cell` per eval (the same measures over its repeats of the case, and each run) and `expectations[]` with each eval's `outcomes` (`passed`/`total` and per run `hits` with `detail` and the matched `findingKey`). GitHub #173 follow-up: columns, cells and runs also carry `reviewers` (the reviewer calls, model turns, tool calls, calls that ran the `api` tool loop, tokens split into uncached input, cache write, cache read and output, and cost), so the CLI-vs-API A/B repeats in an eval. 422 for fewer than two evals or evals of different suites. |
| GET | `/api/review-evals/compare/trace-diff` | Required query `evals=a,b,c` | GitHub #165. The #130 trace diff beyond two runs: per case, each eval's first run of it aligned by (iteration, node id, item key): `diff { runIds, nodes: [{ iteration, nodeId, itemKey, kind, changed, sides[] }], same, changed, inputTokens[], outputTokens[], costUsd[] }`. `changed` names the fields any side differs in and `missing` when a run lacks the node; an imported eval has no stored trace (null sides). |
| GET | `/api/review-evals/variants` | | GitHub #165. Every named variant, newest revision of each (see `POST`). Instance-wide access. |
| GET | `/api/review-evals/variants/{name}` | | GitHub #165. One named variant by name or id; 404 when there is none. |
| POST | `/api/review-evals/variants` | `{ name, description?, expectedRevision?, checksFolder?, checkIds?, policyOverrides?, decisionChain?, completionChain?, reviewers? { categories, paths, chainFallback }, workflowRevisionId?, cliProfile?, credentialProfile?, modelCache?, reviewerTransport?, reviewerToolLoop?, reviewerSession?, contextPrefetchMode?, contextPrefetchGroupTokens?, contextPrefetchMinPullRequests?, contextPrefetchPlacement?, contextPrefetchEvidence?, contextPrefetchMaxItemsPerGroup?, contextPlanSharedTokens? }` | GitHub #165. Named eval variants, one row each with a revision bumped on every write (`expectedRevision` set: a write over any other revision is 409 `review_eval_variant_changed`). Checked on save: the cache directive, the CLI profile, the checks folder (an existing absolute folder on the server), the chains (configured), the reviewer routes (the `Review:Reviewers` checks), the policy overrides' schema, and the reviewer transport (GitHub #173), `api` tool loop (`off`, `plan`, `on`; GitHub #173 follow-up) and reviewer session (`per-group`, `shared`; GitHub #270); repo-bound checks run for each case at start. The check set, chains and reviewer routing are stored on each case run (`RunOverrides`) and read by that run alone. Instance-wide access. |
| PUT | `/api/review-evals/variants/{name}` | As for `POST` | GitHub #165. Changes the named variant, as its next revision (`expectedRevision` as for `POST`). |
| DELETE | `/api/review-evals/variants/{name}` | | GitHub #165. Deletes the named variant; 204. |
| POST | `/api/review-evals/imports` | `{ bundle, variant?, source? }` (`bundle`: an eval artifact bundle, as `GET .../artifacts` exports it) | GitHub #165. Imports a run made elsewhere (another engine version or instance) into a new eval of its own: listed, scored (`GET /runs/{evalId}`) and compared beside local evals. 200 `{ evalId, suite, variant, source, cases, score }`. 422 when the bundle's suite is unknown here or names none of its cases. |
| POST | `/api/review-evals/layer-candidates` | `{ layer, name?, repo?, path?, ref?, sha?, suite?, variant?, modelCache?, repeats?, description? }` | GitHub #165 follow-up. A layer bundle at a ref against the current pin: stores the variant `bundles: [{ layer, name, repo, path, ref, sha }]` (`layer` `org`, `team` or `facet`; `name` limits a team candidate to that team and names a facet; `variant` defaults to `layer-<layer>[-<name>]-<sha12 or ref>`), then starts `suite` (default `Review:Layers:EvidenceSuite`, `golden`) twice with `modelCache` (default `use`): as configured and with the variant. 202 `{ variant, suite, candidate, baselineEvalId, candidateEvalId, compare, result }` (`compare` and `result` are the routes reading them). 422 for a candidate naming no known layer or nothing to read, an empty suite or bad repeats; checks as for `POST /variants` and `POST /runs`. Instance-wide access. |
| GET | `/api/review-evals/layer-candidates/{evalId}` | Required query `baseline` (the current pin's eval) | GitHub #165 follow-up. The candidate eval against the current pin's: `{ suite, baselineEvalId, candidateEvalId, pending, decision, reasons, variants, cases, summary, markdown }`. While a case run of either is pending `decision` is null; then `regressed` (a must-find or must-not-post that held at the current pin fails with the candidate, or a case was not scored with it) or `no-regression`. `variants` has a row per side (cases passed, recall, must-not-post failures, noise, placement, cost); `cases` a row per case with each side's state and the expectations that regressed or improved; `markdown` is the table (what a re-merge pull request gets as evidence). 422 without `baseline` or for evals of different suites. Instance-wide access. `Cache-Control: no-store`. |
| GET | `/api/review-evals/runs/{evalId}/artifacts` | | Versioned eval artifact bundle from retained case states. Requires instance-wide access. Returns 404 if no captured case is available. |
| POST | `/api/review-evals/replay` | Eval artifact bundle from the GET route | Grades the captured state against the current suite and returns `ReviewEvalScore`. Requires instance-wide access. No model call, dry run or stored row, so a BYOA key needs `experiments.read` (GitHub #167). |
| GET | `/api/review-evals/runs/{evalId}` | Optional query `baseline` (another eval id), `expectations` (`snapshot`, the default, or `current`) | `ReviewEvalScore`: per case `state` (`scored`, `pending`, `missing`), each expectation's pass or fail with detail, `recall`, `noise`, `costUsd`, `savedUsd` (GitHub #118: what model-cache hits saved) and `passed`. Totals: `passed`, `failed`, `pending`, mean `recall`, `noise`, `costUsd`, `savedUsd`. With `baseline`, `diff` lists per case the `regressions` and `improvements`. GitHub #136: `cacheMisses { misses, reasons: [{ reason, count }], summary }` counts the eval's model-cache misses by the key component each differed in from the nearest earlier entry (or `no-prior-entry`, `entry-gone`, `no-manifest`, `unexplained`), for example `38 misses: 30 pack.suffix, 8 cli.version`. GitHub #206: each case is scored against its file as the eval started (every case run keeps the case's text and hash), so a later edit never changes the result; per case `expectations` (`snapshot`, or `current` for a case the eval kept no snapshot of), `caseHash` and `caseChanged` (the file changed or was removed since), and totals `expectations` and `casesChanged`. `expectations=current` re-scores the eval (and the baseline) against the suite's files now; another value is 422. Per case `postedBasis` says what "posted" was scored from: `placement` for a run that could not post (a dry run, or a host that takes no reviews such as a Local commit pair: inline or summary would post, below the bar would not; for `mustFind`, `mustNotPost`, `mustNotSuggest`, `maxPosted` and `noise`), else `posted`. GitHub #207: the case format adds any-of phrases (`anyPhrases`, `minPhrases`, `pattern`), several `locations` per expectation, gate and outcome expectations (`needsHuman`, `humanReasonsInclude`, `humanReasonsExclude`, `botApproves`, `statusIn`), `categoriesExclude`, `changeKindIn`, blast-radius bounds (`externalContractAtMost: 3`, `reachAtLeast`, ...), `candidatesInclude`, and soft expectations (`soft: true` on an item, or a `softExpect` block): a soft check has `soft: true` and its expectation starts `soft: `; it is reported but not counted in `passed`, `recall`, placement or an A/B gate, and each case counts `softFailed`. With `expectations=current` an eval that kept snapshots scores the cases it ran against their files now (not cases added since). GitHub #212: a GitHub case's `baseSha`/`headSha` pin the range its runs review (as a Local case's do) instead of the pull request's current head, whether or not the PR has since moved, merged or closed; a pin that is not a commit SHA, or a `baseSha` without `headSha`, refuses the suite. Per case `reviewedHeadSha` (the head the run reviewed), `pullRequestHeadSha` (the PR's head when the run started) and `headMoved` (a case pinning `headSha` whose PR head had moved from it), the total `headsMoved`, and a `reviews the pinned head <sha>` check that fails with `head moved since the case was written` when the run reviewed another head (a run started before pins were honoured). |
| GET | `/api/review-evals/runs/{evalId}/trace-diff` | Required query `baseline` (another eval id; an eval records none of its own) | GitHub #130. `ReviewEvalTraceDiff { evalId, baselineEvalId, suite, cases }`: per case (union of both evals' cases) `runId`, `baselineRunId`, `state` (`compared`, `run-missing`, `baseline-missing`) and, when compared, `diff`: the two runs' node executions (the node spans of their #112 traces) aligned by (iteration, node id, item key). Each row has `change` (`Same`, `Changed`, `RunOnly`, `BaselineOnly`), `changed` (the differing fields among `status`, `outcome`, `provider`, `model`, `inputTokens`, `outputTokens`, `costUsd`, `durationMs`, `executions`), a `run` and `baseline` side (`executionId`, `spanId`, `status`, `outcome`, `provider`, `model`, tokens, `costUsd`, `durationMs`, `executions`; a Prompt side's usage comes from its chain calls) and run-minus-baseline deltas (null for a one-sided row). A key's side is its latest execution that was not superseded. A duration counts as changed only past 20% and one second. Totals: `same`, `changed`, `runOnly`, `baselineOnly` and token and cost deltas. Instance-wide access is checked first; runs load through the viewer's read scope. `Cache-Control: no-store`. 404 for an unknown eval; 422 without `baseline`. GitHub #136: `cacheMisses` and `baselineCacheMisses` count each eval's cache misses by reason, as on the score. |
| GET | `/api/review-runs/{id}` | | `ReviewRunDetailDto` with iterations, node executions and gates. A Decision execution carries `decision` (`changeKind`, `scores` with the six 1-5 blast-radius values, `categories`, `selectedChecks` of `{ id, title }`); it is null for other executions, older rows and output it cannot read (GH-61). A Prompt execution carries `prompt` (`fields` of `{ key, value }` in ordinal key order or null after a failure, `attempts` of `{ provider, outcome, model, inputTokens, outputTokens, costUsd, costBasis, latencyMs }`, `failureReason`); no raw prompt or response is stored; null for other kinds (GH-63). A needs-human-approval or bot-approve execution carries `approval` (`rationale`, the business-terms reason no person was needed, or null; `facts` of `{ key, values, source }`; `factNotes`); null for other executions and older rows (GitHub #117). A summary body over 4,096 UTF-8 bytes is sent as a 1,024-character preview with `summaryTruncated: true` and `summaryLength` (body length in Unicode scalars, without the warning block); page the rest from `.../summary`. Short and route-failure summaries are whole (GH-61 S-PAY). GitHub #201: a one-shot (`cli`) or `api` reviewer execution carries `activity` (`turns`, `toolCalls`, `tools`: calls per tool name, summed over its attempts; null for other executions and reviewers that count none), and the run carries `reviewerActivity` (`calls`, `turns`, `toolCalls`, `tools` most used first, `turnsWarnAt`, and `reviewers` of `{ executionId, group, iteration, turns, toolCalls, tools, fileReads, readsOutsidePack, filesOutsidePack, cap, flagged, transcriptUrl }`; `fileReads` and the out-of-pack counts come from the context ledger and are null without retained transcripts; `flagged` is capped or at or over `Review:Policy:CostTurnsWarnAt` turns; null when no reviewer call counted any). GitHub #172 follow-up: the run carries `contextMetrics`, one per iteration from its collate, whoever started the run: `{ iteration, planMode (rules, model or off), groups, packTokens, sharedPlanTokens, extraPlanTokens (the shared section times the groups), cacheReadTokens, cacheWriteTokens, prefixTokens, prefixHitTokens, readsRecorded, reads, heldReads, missedReads, openedSkipped, readsAvoided }`; empty when no collate recorded them. GitHub #295: the run carries `diffCoverage`, the latest iteration's from its collate: `{ iteration, changed, whole (whole in a reviewer's pack: the shared diff or a group's share), headersOnly, opened (by a reviewer), unseen (neither), productionUnseen, unseenProduction (the first 50 paths), skipped: [{ step, capKey, files, cap, paths }], noDiffText, noDiffTextPaths, diffSource, findingsWithoutDiff }` (the files the capped file-conventions and regex steps did not check; GitHub #296: the changed files the diff has no text for, the source read when the host refused the diff, and the findings on those files); null when the packs carried no shared diff. A context-plan execution's `contextPlan` carries `budget` (`sharedTokenBudget`, `runTokenBudget`, `groups`, `prefixHitRate`, `prefixHitSamples`, `expectedWrites`, `tokens`). GitHub #210: `shadowFindings` (`iteration`, `group`, `checkId`, `severity`, `confidence`, `filePath`, `line`, `inDiff`, `anchor`, `title`, `body`, `suggestion`, `note`) and `shadowChecks` (`iteration`, `group`, `checkId`, `status`, `detail`) are what the shadow checks' reviewers reported, apart from the run's findings: never posted and never counted toward approval, blocking or a gate; empty when no shadow check was reviewed. GitHub #327: `diffCoverage` (the latest collate's, null when none) adds `outlined`, `groups` (`groupKey`, `whole`, `opened`, `relevant`, `relevantUnseen`, `unseenPaths`, `packTokens`, `shardTokens`), `diffBudgetTokens`, `diffTokens`, `packTier` and `changedTokens`, and `unseenProduction` lists every production file no reviewer saw (up to 3,000). |
| GET | `/api/review-runs/{id}/change` | | GitHub #236. `RunChangeDto { runId, repo, prNumber, headRef, builtBy, fixes, openFindings, canFix, cannotFixReason }`: the agent work that built the PR (`builtBy { taskId, taskTitle, taskStatus, cardId, cardIdentifier, cardTitle, boardId, ownerLogin, source }`, null when no agent built it) and every "Send agent to fix" on the run, oldest first (`fixes[{ id, round, headSha, findingIds, failedChecks, startedBy, automatic, reason, agentTaskId, agentTaskTitle, agentTaskStatus, mode (resumed|fresh), createdAt }]`). `canFix` is false (with the reason) for a run that is not a PR, a finished run, or one an agent is already fixing. Reviews read access. |
| POST | `/api/review-runs/{id}/fix` | `SendToFixRequest { findingIds?, includeChecks?, note? }` | GitHub #236. "Send agent to fix" as the viewer: the open findings (Open, WillFix, Accepted; `findingIds` keeps some) and, with `includeChecks` (default: only when no finding is open), the head's failed check runs become the brief of a follow-up on the agent task that built the branch (`mode: resumed`, `FollowUpOnTask`), else of a new Code task in a worktree of the project whose git URL is the repo (`mode: fresh`). The brief says to fetch the PR head, fix, run the tests and `git push origin HEAD:<head ref>` without opening a PR; the review's next round checks the pushed head. The task is owned by the viewer and the fix is recorded on the change (who, why). 201 `SendToFixResultDto { fix, alreadyRunning: false }`; 200 with `alreadyRunning: true` and the running fix when an agent is already on it. 409 `change_fix_not_pr`, `change_fix_finished`, `change_fix_nothing` (no open findings, no failed checks) or `change_fix_no_checkout` (no agent built it and no project has the repo). Instance-wide access; BYOA `reviews.write` and `agents.write`. |
| GET | `/api/review-runs/{id}/policy` | | GitHub #160. `ReviewRunPolicyDto`: the effective review policy stamped on the run at intake: `stamped` (false for a run from before #160, which shows the instance policy it reads), `hash` (SHA-256 of the merged policy), `source`, `policy` (the merged tree in the shape of `Review:Policy`, camelCase), `values` (each value with its `path`, for example `post[round=1].minConfidence`, its `source` layer `default`, `instance`, `org`, `team`, `graph`, `repo` or `run`, and `detail`), `layers` (each layer considered, its revision and whether it was applied) and `warnings` (a layer left out, and why). GitHub #197: a layer from a named `policyPaths` entry (repo file or bundle `policy.yaml`) carries `label` (`name`, `reason`, `ref`) on its `layers` row and on each value it set. GitHub #196: `riskTier` (absent when no risk tier is declared): the tier the change was put in (`tier`, `rank`, `label` with its name, reason and ref, `decidedBy` `paths`, `default`, `label` or `fact`, `files` that put the change in it and `fileCount`, `mix` for a mixed change, `change` when a PR label or path fact raised or lowered it, the `declarations` considered, `guarded`, `applied` and `effect`); a value its policy block set has the source `tier`. |
| GET | `/api/review-runs/{id}/config` | | GitHub #178. `ReviewEffectiveConfigDto` (`mode: "run"`): the effective review configuration the run used, read from its stamp (the layer bundles at the stamped commits, the repo layer at the stamped base, its workflow revision and policy stamp), so it does not move when the layers do. `layers` (system, instance, each org/team/facet bundle with repo, path, commit, link and why it applies, the repo layer at the base SHA, the run's own overrides); `checks` (each resolved check with `action` `default`, `added`, `replaced`, `patched` or `disabled`, the `layer` whose definition the run reads and the one it `replaced`, its file and `link`, `patchedBy`, `fields` with the layer that set each (severity, status, requiresHuman, model, triggers, prompt) and `lock`); `prompts` (the reviewer brief with a neutral run identity, the reviewer instructions, every check prompt and the state templates: full `text` and `segments`, each with the `layer` that wrote it, `patchedBy` and `setBy`, the patch records and `lock`); `workflow` (every node with `change` `default`, `added`, `inserted`, `replaced`, `overridden`, `set`, `skipped` or `removed` and the `layer` that did it, edges, the overlays' notes); `models` (per check the tier, chain or profile and the `rule` (`check`, `folder`, `category`, `severity`) with its key and the layer that set it, the routing rules with their layers, and the run's reviewer groups); `policy` (as `GET /api/review-runs/{id}/policy`); `items` and `drift` (the lock state of every override, GitHub #177); `hashes` (one per kind over the resolved values, and `configHash`), `recordedConfigHash` and `recordedKinds` (the layer-input hashes the stamp records), `workflowHash`, `policyHash` and `problems`. Reviews read access. GitHub #179: `guards` `{ rules, decisions }`: every guard in force with the layer that set it, and every change a guard refused (or model route it raised, or change of the PR it would refuse once merged) with the guard, the layer that set it and the layer that tried; check and node rows carry `guard`, a raised model row `guard`. |
| GET | `/api/review-runs/{id}/config/repo-lock` | | CARD-2338. The repo root's `sources.lock` as Antiphon writes it for the run, as a download (`application/yaml`, attachment `sources.lock`): built at the run's exact base against the org, team and facet bundles its stamp records, in order, each read again at its stamped commit and checked against its stamped hash. The file and the headers `X-Antiphon-Repo-Lock-Base` and `X-Antiphon-Repo-Lock-Context` name the base and the context (the ordered layer identities below the root). Read only: nothing is written to the code host and no repo is registered or polled. The repository owner commits the bytes as `.antiphon/review/sources.lock`. A run the viewer cannot read gets the same refusal as `GET /api/review-runs/{id}/config`. 409 `review_repo_lock_unavailable` (no layer stamp, no full base, a host that reads no files), `review_repo_lock_candidate` (candidate bundles or files), `review_repo_lock_inputs` (a candidate, unavailable or changed layer pin, or a repo root that reads differently from the stamp), `review_repo_lock_incomplete` (a keyed file that does not read), `review_repo_lock_drifted` (an override drifted under a touched part or in conflict), `review_repo_lock_current` or `review_repo_lock_nothing` (no eligible change). Reviews read access. |
| GET | `/api/review-checks/{id}` | `?runId=` | GitHub #202. `ReviewCheckDetailDto`: one check by id, so a check id in a PR comment, a gate reason or a finding resolves: `title`, `category`, `severity`, `status`, `requiresHuman`, `flags`, `triggers`, `relatedFiles`, `model` (the tier, chain or profile and the rule that chose it; `route` is the run's model row) and `purpose` (one line: its `@humans` text, else its selector); its source: `layer` (the layer whose definition is read) and `layerKind` (`system`, `instance`, `org`, `team`, `facet`, `repo`), `action`, `source`, `file` and `link`, `commit` and `commitLink` (the layer's commit; the built-in layer's is the server build), `promptHash` (the content hash), `derivedFrom`, `replaced`, `patchedBy`, `fields` (each with the layer that set it), `lock`, `guard`; its full text (`sections` by audience and name: Selector, Prompt, Do not flag, Examples, and `text`); `recentRuns` (newest first: the live runs in the viewer's scope over the last 90 days where the select step weighed it or it raised findings, with whether it was selected, the select reason and its findings) and `stats` (`runsSelected`, `runsWithFindings`, `findingRate`, `findings`, `dismissed`, `disputed`, `dismissalRate`). `from` is `run` (read from a run's stamped configuration: `runId`, else the newest live run in scope that used it, for a check only a layer bundle or a repo defines) or `instance` (the instance catalogue: built-in, instance and pinned sources). GitHub #366: recent runs and every rate count live runs only, as commands and polling take them (#359); eval case runs and dry runs, whose variant or `enableChecks` may force a check's status, are counted apart in `stats.evalRuns` and give the definition only when no live run in the window used the check. `configRunKind` says which: `live`, `eval` or `dry-run` (null for the instance catalogue). With `runId`, `run` is the check on that run: `selected`, `trigger`, `probability` (the selector's answer), `reason`, `result` (`pass`, `finding`, `n/a`, `unverified`, `not selected`) with its detail, and the findings it raised there. Read access follows the run rules: a run the viewer cannot read, or a repo-layer check of a repo it cannot read, is 404. The page for a person is `/review-checks/{id}?run={runId}`. Reviews read access. |
| GET | `/api/review-policy/layers` | | GitHub #160. `ReviewPolicyLayerDto[]`: every stored policy layer that is not deleted: `scope` (`org`, `team` or `graph`), `key` (the owner, `org/team`, or a workflow name or revision id), `revision`, `policy`, `updatedBy`, `updatedAt`, `reason`, `deleted`; GitHub #160 follow-up: `bundle` (`repo`, `path`, `baseRef`, `note`) when `Review:Layers:PolicyEdits` is `pull-request` and the layer's org or team bundle owns it (runs read that file, not the stored copy). |
| GET | `/api/review-policy/layers/{scope}/{key}` | | GitHub #160. One `ReviewPolicyLayerDto` (a deleted one too); 404 when it was never written. A team key's slash is encoded (`acme%2Fpayments`). |
| PUT | `/api/review-policy/layers/{scope}/{key}` | `{ policy, reason? }` | GitHub #160. Writes the layer's whole policy as its next revision; the next run applies it, with no restart. `policy` has the shape of `Review:Policy` (camelCase) and merges by key over the layers below it: `post` rows by `round`, `simpleChange` by `id`, `shippedSources` by `sourceRepo`, other lists replace; `{ "$replace": [...] }`, `{ "$merge": [...] }` or `{ "$mode": "replace" or "merge", "items": [...] }` says so on a list, and `"$delete": true` drops a keyed row. 400 `review_policy_rejected` for an unknown key, a bad value, `credentialProfile`, or a value outside an instance guard (`Review:Policy:Guards`: `Path` with `Locked`, `Min`, `Max`, `MinSeverity`, `MaxSeverity` (GitHub #196, a severity such as `approval.blockAtLeast`), `RaiseOnly` or `LowerOnly`), naming the path and the guard. Org and graph layers need a review policy administrator (instance-wide access, on `Review:WorkflowEditors` when set, not a BYOA key); a team's members may write its layer but not lower an approval or human gate (403 `review_policy_admin_required`). GitHub #179: a team or graph layer is also checked against the org bundle's `policy.yaml` and its `layer.yaml` `guards.policy`; a value outside one is 400 `review_policy_rejected` naming the guard and the layer that set it. GitHub #160 follow-up: with `Review:Layers:PolicyEdits` `pull-request`, an org or team layer whose bundle is configured is written to the bundle instead: after the same checks a pull request is opened on the bundle repo setting the `policy:` section of its `policy.yaml` (other sections kept), the revision is stored as the editor's copy (who, when, why, with the pull request's link; runs do not read it), and the response's `bundle` names `repo`, `path`, `baseRef`, `bundleSha`, `pullRequestNumber`, `pullRequestUrl` and `branch` (no pull request when the file already holds the policy). 400 `review_policy_edit_no_host` when no code host can open a pull request on the bundle repo, `review_policy_edit_failed` when the file cannot be read or rewritten or the pull request fails. |
| DELETE | `/api/review-policy/layers/{scope}/{key}` | `?reason=` | GitHub #160. Deletes the layer as a tombstone revision, keeping its history; 204, or 404 when there is none. The same permission as `PUT`. |
| GET | `/api/review-policy/layers/{scope}/{key}/revisions` | | GitHub #160. Every revision of the layer, newest first: `revision`, `policy`, `updatedBy`, `updatedAt`, `reason`, `deleted`. |
| GET | `/api/review-policy/layers/{scope}/{key}/diff` | `?from=&to=` | GitHub #160. `[{ path, before, after }]`: the values that differ between two revisions (by default the latest and the one before it). |
| POST | `/api/review-policy/preview` | `{ repo, host?, team?, workflowName?, workflowRevisionId?, baseSha?, repoPolicyYaml?, changedPaths?, policyOverrides? }` | GitHub #160. The effective policy a run of `repo` would get, in the shape of `GET /api/review-runs/{id}/policy`: the instance policy, the org layer (the repo owner), the `team` layer (else the repo's layer team), the graph layers (`workflowName`, then `workflowRevisionId`), the repo file (`.antiphon/review/policy.yaml`: its `policy` section, then each `policyPaths` entry whose `match` globs match one of `changedPaths`) read at `baseSha` (instance-wide access) or given as `repoPolicyYaml`, and `policyOverrides`. Creates nothing; refused overrides answer as on `POST /api/review-runs`. GitHub #196: a `policyPaths` entry with `appliesWhen: all` applies only when every changed production file matches; the repo file's `riskTiers` (and the layered `riskTiers`) put `changedPaths` in a risk tier, returned as `riskTier`, whose policy block is a layer after the repo file. GitHub #260: the layer bundles a run would read (the org, team and facet bundles' `policy.yaml`, with their guards) are layers too, so this preview and `POST /api/review-config/preview` agree on every policy key and hash; each value names the layer that set it. Reading the bundles needs the config preview's access (instance-wide, or the repository); without it the bundles are skipped and `warnings` says the preview shows the default and instance layers only. Layer problems (no layer team, an unreadable bundle) are listed in `warnings`. |
| POST | `/api/review-config/preview` | `{ repo, host?, prNumber?, baseSha?, changedPaths?, team?, facets?, excludeFacets?, bundles?, workflowRevisionId?, policyOverrides?, repoPolicyYaml?, repositoryKey? }` | GitHub #178. The effective configuration a run of `repo` would get now, in the shape of `GET /api/review-runs/{id}/config` (`mode: "preview"`), without running or storing anything: the layers resolved as intake would (the `team` and `facets`/`excludeFacets` as a run's `layerSelection`, else the repo-to-team map and facet selectors over `changedPaths`; `bundles` are candidate layer refs as an eval variant's), the repo layer read at `baseSha` (with `prNumber` and no `baseSha` or `changedPaths`, the pull request's base and changed files are read from the code host; no repo layer without a base), the graph intake would pick (a named `workflowRevisionId`, a saved revision, or the effective default with the layers' overlays) and the policy with `policyOverrides`. `recordedConfigHash`/`recordedKinds` are what a run of the same repo, base and paths records, and `hashes` match its view kind by kind. Needs instance-wide access or a grant for the repo (403 `review_run_repo_scope`). Reviews read access. |
| POST | `/api/review-config/diff` | `{ left: { runId } or { preview: { ... } }, right: { runId } or { preview: { ... } } }` | GitHub #178. What differs between two effective configurations (two runs, two previews, or a run and a preview, for example before and after a team bundle change): `kinds` (each kind's hash on each side and whether it changed: checks, prompts, workflow, models, policy, layers), `changes` (each value `added`, `removed` or `changed`, by kind and key: a layer, a check, a prompt or one anchored section (`reviewer-brief#do-not-flag`), a workflow node, a check's model route, a policy path, a lock item), with the value and the layer that set it on each side, and `same`. Reviews read access. |
| GET | `/api/review-runs/{id}/prompts` | | GitHub #181. `ReviewFinalPromptsDto` (`mode: "run"`): the final prompt of every node that called a model, down to the text sent, read from the run's stored calls (GitHub #171: the first call of each execution, its `call-{id}-request`; a transport that keeps no call record shows its stored prompt (`source: "input"`), and a reviewer with neither is rebuilt from its stored pack as its transport builds it (`source: "reconstructed"`); GitHub #181 follow-up: an execution answered from the model cache (GitHub #118) made no call, so it shows the prompt of the call that first made the answer, read from its origin run (`source: "cache-hit"`, `cacheOrigin`: `key`, `cachedAt`, `runId`, `executionId`, `callId`, `nodeId`, `itemKey`, `iteration` and `promptFrom`: `origin-call`, `reconstructed` or `none`), and is listed even when that prompt cannot be read). Each prompt has `key` (`reviewer/<group>`, `<node>`), `parts` (`system`, `shared-prefix`, `group-tail`, `user-message`, `turns`; for a System One decision body (litellm and Jev dialects) `state`, `question` and `criteria`, each a decoded JSON field with `name` the question and `requestPath` a JSON pointer such as `/questions/reach/instructions`), each with its `text`, `cacheBreakpoint` (GitHub #162, #173), `tokens` (four characters a token) and `requestPath`, cut into `sections` that join to it byte for byte: `kind` (`built-in`, `instance`, `org`, `team`, `facet`, `repo`, `run`, `patch` (an anchored patch, GitHub #176), `template-variable` (built-in text with the run's values) or `generated` (the PR, the diff, the context plan, by the stored prompt spans)), `source`, `layer` and `setBy`, `anchor`, `patchedBy`, `target` (the prompt a change request on it changes), `file` and `link`, `commit` and `commitLink` (from GitHub #178's layer stack), `guard` (the lock on it) and `tokens`; `matchesRequest` (every part's sections join to the stored request's text at its `requestPath`), `requestUrl`, `usage` (the call's token split), `otherCalls` (later turns and fallbacks); `layers`, `configHash`, `changeRequests` (the run's prompt change requests) and `problems`. Reviews read access. |
| POST | `/api/review-config/prompts` | `{ preview: { repo, host?, prNumber?, baseSha?, changedPaths?, team?, facets?, excludeFacets?, bundles?, workflowRevisionId?, policyOverrides?, repoPolicyYaml?, repositoryKey? }, groups?: [{ key, checkIds, tier? }], runId? }` | GitHub #181. The final prompts a run of `preview.repo` would send now, in the shape of `GET /api/review-runs/{id}/prompts` (`mode: "preview"`, `source: "preview"`), without running or storing anything: the layers resolved as `POST /api/review-config/preview` resolves them, each reviewer group's prompt as its transport builds it (the api reviewer's system text and cached blocks, a CLI's prompt, a delegated seat's brief), with the text a run generates (the PR, the diff, the context plan) as one `generated` placeholder. The groups are `groups`, else `runId`'s latest groups, else every active check grouped as the group step groups them. Its sections match a run's at the same base, section by section. Needs instance-wide access or a grant for the repo (403 `review_run_repo_scope`). Reviews read access. |
| POST | `/api/review-config/prompts/diff` | `{ left: { runId } or { preview, groups?, groupsFromRun? }, right: { runId } or { preview, groups?, groupsFromRun? } }` | GitHub #181. What differs between two sets of final prompts (two runs, a run and a preview of the repo now, or the current configuration and a candidate: a preview with candidate `bundles`): `changes` (per prompt, each layer section by prompt and anchor (`reviewer-brief#do-not-flag`, `check:SEC-0001 check ...`) `added`, `removed` or `changed`, with its text hash and the layer that set it on each side; generated text and run values are left out), `texts` (each prompt's line diff with generated pieces and run values as placeholders) and `same`. Prompts pair by key, else in order. Reviews read access. |
| GET | `/api/review-prompt-changes` | `?runId=` or `?repo=owner/name` | GitHub #181. The prompt change requests recorded for a run or a repo, newest first (at most 50), each a `ReviewPromptChangeDto`: the request, `target` and `anchor`, `status` (`proposed`, `refused`, `failed`, `opened`), the `layerKind`, `layer` and `layerRepo` the change agent chose and `why`, the `filePath` and `patchText` (an anchored patch), `beforePrompt`, `afterPrompt` and `promptDiff` (the final prompt before and after), `guard` and `problem`, the agent's `model` and `costUsd`, and the `pullRequestNumber`, `pullRequestUrl`, `branch`, `evalVariant` and `evalId` once opened. Needs the run, or instance-wide access or a grant for the repo. Reviews read access. |
| GET | `/api/review-prompt-changes/{id}` | | GitHub #181. One prompt change request (`ReviewPromptChangeDto`). Needs instance-wide access or a grant for its repo. Reviews read access. |
| POST | `/api/review-prompt-changes` | `{ request, target, anchor?, runId? or preview?, promptKey?, layer?, groups? }` | GitHub #181. A change to a prompt (`target`: `reviewer-brief`, `reviewer`, `check:<id>`, `template:<name>`; `anchor`: the section picked) asked for in plain words, made on a run's prompts (`runId`: its repo, PR, base, team and groups, as the repo is now) or a preview. The change agent (`IReviewPromptChangeAgent`; by default the completion chain `Review:Layers:PromptChangeChain`, else `completions-deep`, the top tier) picks the layer it belongs in among those the viewer may write (`repo`: the reviewed repo's `.antiphon/review`, needs repo write access; `team`: the team bundle, needs team membership; `org`: the org bundle, needs a review policy administrator; `layer` asks for one) and writes the smallest change there as an anchored patch file (`prompts/request-<id8>.patch.md`). The patch is applied to a preview of the layers as if merged, so the guards decide (GitHub #179): a replace or remove of a locked section is recorded as `refused` with `guard` naming the guard and the layer that set it; a patch that does not apply is `failed`; otherwise `proposed` with the final prompt before and after (`promptKey`, else the first prompt holding the section), `promptDiff` and `changes`. Recorded either way; nothing is opened. 400 `review_layers_not_configured` without `Review:Layers` (a run reads patches only from layer bundles); 403 `review_prompt_change_forbidden` when the viewer may write no layer. Reviews write access. |
| POST | `/api/review-prompt-changes/{id}/confirm` | `{ evalSuite?, baseRef? }` | GitHub #181. Opens a proposed change as a pull request against the repo that owns its layer through the code host (`ICodeHost.OpenPullRequestAsync`: a branch `antiphon/prompt-change-<id12>` from `baseRef` or the default branch, the patch file, and the pull request), with the request, the layer and why, the patch and the final prompt before and after in its body; with `evalSuite`, a team or org change also gets an eval variant (GitHub #165, `prompt-change-<id8>`) reading that layer from the branch and an eval started on the suite. Records the pull request (`status: "opened"`). The same permission as the proposal is checked again (403); 409 `review_prompt_change_not_proposed` for a change that is not `proposed`; 400 `review_prompt_change_no_host` when the code host cannot open pull requests, `review_prompt_change_pr_failed` when opening failed. Reviews write access. |
| POST | `/api/review-learn/runs` | `{ findingId? or repo? }` | GitHub #191. A learn pass on request: the learn signals (GitHub #190, `ReviewLearnSignals`) of one finding (`findingId`: needs the run), of one repo (`repo`: needs instance-wide access or a grant), or of every repo (neither: a review policy administrator) that no proposal has taken yet, a person's correction replacing the classifier's reading, are grouped by check, path and repo (a standing instruction beyond the PR on its own, or `Review:Learn:MinDismissals` false positives / by design / wrong direction). For each group the learn agent (`IReviewLearnAgent`; by default the completion chain `Review:Learn:Chain`, else `completions-deep`, the top tier) proposes the smallest change: `do-not-flag` (a line on the check that posted the findings), `example` (its Examples section), `context-note` (a note in the check, or in the reviewer brief's `how-to-review` without a check), `severity` (the layer's `checks.patch.yaml`) or `new-check` (`checks/learn/<id>.md`, status `shadow`). Each is written on the narrowest layer covering the signals' scope (the repo's `.antiphon/review`, the team bundle for a team-scoped instruction; GitHub #204: or the wider `Review:Learn:TargetLayer` `team` or `org`, or the `TargetBundle` `{ layer, repo, path, branch }`, per repo with `RepoTargets`, which must be the bundle runs read for that layer, with the scope (`scope: { repos, teams, paths }`) in the file's front matter so only runs of that scope read it; a severity change cannot be scoped and fails there) as an anchored patch (`prompts/learn-<id8>.patch.md`, GitHub #176) carrying its provenance in the front matter (threads, classifier answers, model, chain, prompt version, eval), never a copied file, and checked against the layers as if merged. A change that would weaken a locked check (`lockChecks`), a `requiresHuman` check, or that a guard refuses (GitHub #179) is `refused`, naming the `guard`, and routed to a `LearnProposal` gate on the signals' run (`gateId`). The same normalised change in `Review:Learn:PromoteRepos` repos of a team (`PromoteTeams` teams) is proposed again on the team (org) layer (`promotedFrom`; the repo proposals become `promoted`). With `Review:Learn:OpenPullRequests` (default true, and GitHub #204 unless `Review:Learn:Eval:BeforePullRequest` holds them for the A/B in place) the new proposals are opened as one pull request per layer through the code host (as change by prompt opens its own: `ICodeHost.OpenPullRequestAsync`, branch `antiphon/learn-<run8>-<layer>-<n>`) with the files, the evidence threads and the A/B result, and wait for the eval gate (GitHub #192): `status` `awaiting-eval`, `evalResult` null. Returns `{ learnRunId, trigger, signals, groups, proposals: ReviewLearnProposalDto[], pullRequests, problems }`. 400 `review_layers_not_configured` without `Review:Layers`; 403 `review_learn_forbidden` for every repo without an administrator. Reviews write access. |
| POST | `/api/review-learn/suggestions` | `{ findingId, text }` (text at most 2,000 characters) | GitHub #372. A rule a person wrote on a finding (when its check should stay quiet) becomes a suggested change to that check in the run's repo; no model is asked. Needs the run. Returns the `ReviewLearnProposalDto` (trigger `suggested`): `proposed`, or `refused` when a guard protects the check. It is listed on the rule changes page and never merges without a person. The same rule again returns the open one. 400 `review_layers_not_configured` or `review_rule_change_text`. |
| GET | `/api/review-learn/proposals` | `?repo=&status=&learnRunId=` | GitHub #191. The newest learn proposals (at most 100), for a repo (proposed in it or promoted from it; instance-wide access or a grant) or every repo (instance-wide access), each a `ReviewLearnProposalDto`: `status` (`proposed`, `awaiting-eval`, `refused`, `failed`, `promoted`; GitHub #192: `evaluating`, `passed`, `merged`, `gated`, `approved`, `rejected`), `kind`, `layerKind`, `layer`, `layerRepo`, `filePath` and `patchText`, `target` and `anchor`, `normalizedKey`, `summary`, `why`, `guard`, `gateId`, `problem`, `signalIds`, `sourceThreads`, `provenance`, `model`, `promptVersion`, `costUsd`, `evalResult` and the A/B (`evalSuite`, `evalCases`, `evalBaselineId`, `evalCandidateId`, `evalVariant`, `evalEstimateUsd`, `evalCostUsd`, `evalStartedAt`, `evalCompletedAt`, `eval`), `promotedFrom`, `promotedToId` and the pull request; GitHub #204: `targetLayer` (the layer the file was written to when `Review:Learn:TargetLayer` or `TargetBundle` sends it above `layerKind`; its scope is in the file's `scope:` front matter), `autoMergeBlock` (why auto-merge never applies: it touches a locked or `requiresHuman` check, directly or indirectly) and `evalTable` (the A/B table as Markdown). Reviews read access. |
| GET | `/api/review-learn/proposals/{id}` | none | GitHub #204. One learn proposal (`ReviewLearnProposalDto`, as in the list) with its A/B table as Markdown (`evalTable`: the decision and why, a row per variant, a row per case; null until scored), so a proposal evaluated in place, with no pull request to carry the table, shows it in Antiphon. Instance-wide access or a grant on its repo; 404 otherwise. Reviews read access. |
| POST | `/api/review-learn/proposals/{id}/eval` | none | GitHub #192. The A/B eval gate on one learn proposal (`Review:Learn:Eval:Enabled`; off: 400 `review_learn_eval_off`). An `awaiting-eval` proposal (in its open pull request), or GitHub #204 a `proposed` one not yet in a pull request (`Review:Learn:Eval:BeforePullRequest`, or `OpenPullRequests` off), is started: each of its signals creates or updates the eval case of its PR in `Review:EvalSuitesPath/<Review:Learn:Eval:CaseSuite>` (default `learn`) by its classification (a wrong direction: a must-find on the problem naming the expected `direction` plus a `mustNotSuggest` on the rejected suggestion; a false positive or by design: a must-not-post; a standing instruction: a must-find with the instruction as its direction), an A/B suite `ab-<id8>` is written (the golden set `Review:Learn:Eval:GoldenSuite`, default `golden`, plus those cases), and, within the cost caps (the estimate, two variants at each case's mean earlier run cost or `CaseRunUsd`, against `MaxProposalUsd` and the UTC day's `MaxDailyUsd`; over a cap the A/B is refused and the proposal `gated`), two evals are started (GitHub #165): the current configuration and the named variant `learn-<id8>` whose runs read the proposal's file written into its layer (`files`), both with the model cache (`use`, GitHub #118); `status` `evaluating`. An `evaluating` proposal is scored once both evals are done: per variant must-find recall, must-not-post failures, noise, placement and cost, and per case the expectations that regressed or improved (`eval`, `evalResult`, `evalCostUsd`; the result is also written into the `provenance`). The table is posted on the proposal's pull request (and kept on the proposal, `evalTable`); with no existing must-find, must-not-post, must-not-suggest or direction regression, every new case passing and no signal read below `MinConfidence`, the proposal is `passed` (GitHub #204: a proposal evaluated in place gets its pull request now, on the target bundle's repo and branch, with `OpenPullRequests`; off, the table stays in Antiphon) and its pull request is merged without a person (`AutoMerge`, off by default since GitHub #204, and never for a proposal with an `autoMergeBlock`; `MergeMethod`) once every proposal in it passed or was approved (`merged`); without auto-merge a `LearnProposal` gate waits for a person, whose approval merges it; otherwise it is `gated`: a `LearnProposal` gate on its signals' run with the reasons and the diff of outcomes (`gateId`), which a review policy administrator decides with `POST /api/review-gates/{id}/decision` (`Approve`: approved, then merged with its pull request, which a proposal evaluated in place opens first; `Close`: rejected). Returns the `ReviewLearnProposalDto`. 403 without instance-wide review access; 409 `review_learn_eval_state` for any other status (or a `proposed` one already in a pull request). Reviews write access. |
| GET | `/api/review-learn/changes` | `?repo=` | The rule changes page: the newest learn proposals (at most 500; `total` says how many there are), for a repo (instance-wide access or a grant) or every repo (instance-wide access). Each has what the page needs of the proposal (`status`, `kind`, `repo`, `repos`, `layerKind`, `checkId`, `checkTitle`, `pathGlob`, `filePath`, `summary`, `why`, `patchText`, `problem`, the pull request), `needsPerson` (nothing else moves it on), what the viewer may do (`mayApprove`, `mayOpenPullRequest`, `mayEdit`, `mayDismiss`), the check's findings of the last 90 days where the change applies (`raised`, `dismissed`; live runs only), the `disputes` that led to it (one per person and finding: `repo`, `prNumber`, `findingKey`, `title`, `login`, `name`, `said`, `won` = `person`, `antiphon` or absent while not settled, `threadUrl`, `at`), the A/B in short (`replay`), and once merged `mergedAt`, `mergedBy` (absent when Antiphon merged it without a person) and the check's findings in the 30 days `before` the day of the merge and `since`. `weeks`: the findings of every check in the last 12 weeks. Reviews read access. |
| POST | `/api/review-learn/proposals/{id}/decision` | `{ decision }` | A person decides a suggested rule change. `approve` (one that `needsPerson`, not a guard-refused one) opens its pull request when it has none and merges it, as the approval of its `LearnProposal` gate does; `dismiss` ends it (an open pull request stays open on the code host). An open gate of the proposal is settled with it. Returns `{ change, note }`; `note` says why an approved change is not merged yet. A review policy administrator only, not an agent key (403 `review_learn_forbidden`); 409 `review_rule_change_state`. |
| POST | `/api/review-learn/proposals/{id}/pull-request` | none | Opens the pull request of a suggested rule change now, before its A/B, which still runs. Returns `{ change, note }`. Same access; 409 `review_rule_change_state` when it is in one already or cannot be opened. |
| PUT | `/api/review-learn/proposals/{id}/text` | `{ text }` | A person's own text for a suggested rule change that is not being tested and is in no pull request: the whole file. It is checked against the layers as if merged; one that a guard refuses or that changes nothing is a 400 `review_rule_change_text` and leaves the change as it is. Its A/B result is dropped and a new A/B runs. Returns `{ change, note }`. Same access; 409 `review_rule_change_state`. |
| POST | `/api/review-learn/backfill` | `{ repo?, since? }` | GitHub #204. Classifies the replies on Antiphon's own findings that have no learn signal yet (replies recorded before GitHub #190, or before the instance was upgraded, which a thread sync never classifies again because it skips comments already recorded as finding events), of one repo or every repo, recorded at or after `since`: each is classified as a thread sync would (the fast path, else one batched decision call per run under the run's `Review:Policy:ReplyIntent`, else the regexes; a reply #190 already stamped keeps its reading), its finding event is stamped and a `ReviewLearnSignal` is recorded, so earlier corrections feed the next learn pass. Replies on other reviewers' threads are left out, and finding statuses are not changed. Idempotent: a reply with a signal is never read again. At most 200 replies (oldest first) per call. Returns `{ replies, classified, signals, remaining, problems }`. 403 `review_learn_forbidden` without a review policy administrator (a BYOA key is never one). Reviews write access. |
| GET | `/api/review-runs/{id}/executions/{executionId}/summary` | Optional `offset` (Unicode scalar index, default 0) and `limit` (4–4,096 UTF-8 bytes of text, default 4,096) | `{ text: string, nextOffset: number \| null }`. Pages preserve Unicode scalars and CRLF pairs. 404 when the execution is outside the run or the summary is unavailable. |
| GET | `/api/review-runs/{id}/executions/{executionId}/output` | | GitHub #167. `{ executionId, kind, iteration, itemKey, output, text, truncated, bytes, maxBytes }`: the execution's stored structured output (collate's candidates and drops, the verifier's kept and dropped lists with line resolution, publish's inline, summary and below-bar lists, a reviewer's attempts, ...), redacted as retained transcripts are (secret-named keys masked; secrets and paths in every string redacted). `output` is the JSON when it fits in `maxBytes` (262,144 UTF-8 bytes); otherwise `output` is null, `truncated` is true and `text` holds the first `maxBytes` bytes of the redacted JSON. `bytes` is the redacted size; an execution with no output has `output` null and `bytes` 0. Read through the viewer's scope like the other execution routes; BYOA `reviews.read`. `Cache-Control: no-store`. 404 when the execution is outside the run or the viewer's scope. |
| GET | `/api/review-runs/{id}/executions/{executionId}/artifacts` | | `{ executionId, kind, items: [{ part, attempt, taskId, available, reason }] }`. Parts are `pack`, `input`, `output` and `transcript`. With artifact capture configured, the listing includes retained model calls by attempt. Delegated reviewers can also expose stored packs, task briefs and answers. Missing parts carry a reason. 404 when the execution is outside the run. |
| GET | `/api/review-runs/{id}/executions/{executionId}/artifacts/{part}` | Optional `attempt` for `input`, `output` and `transcript` (defaults to the latest available attempt), plus `offset` and `limit` as for `summary`. | `{ text: string, nextOffset: number \| null }`, paged as for `summary`. 404 for an unavailable part or attempt, or an execution outside the run. |
| GET | `/api/review-runs/{id}/executions/{executionId}/calls` | | `{ executionId, calls: [{ record, requestUrl, responseUrl, transcriptUrl }] }`, oldest first (GitHub #171). `transcriptUrl` (GitHub #199) is the web page `/reviews/{id}/executions/{executionId}/transcript?attempt={attempt}` that shows the call's attempt as a transcript, full width, for a person. One record per model call of the execution (decision, completion and one-shot reviewer calls): `callId` (also the `x-litellm-call-id` sent to the proxy and the trace span's `antiphon.call.id`), `runId`, `iteration`, `executionId`, `attempt`, `callSequence`, `chain`, `entry`, `kind`, `provider`, `transport`, `model`, `resolvedModel`, `usage` (`inputTokens`, `uncachedInputTokens`, `cacheWriteTokens`, `cacheReadTokens`, `outputTokens`, `thinkingTokens`), `costUsd`, `costBasis`, `providerCallId`, `outcome`, `status`, `httpStatus`, `errorClass`, `errorReason`, `errorMessage` (redacted, capped; absent while pull request text is excluded), `requestPart` and `responsePart`. `requestUrl` and `responseUrl` page the call's redacted request (`call-{callId}-request`: the exact HTTP body, or a CLI call's prompt with its `system`/`init` event) and response (`call-{callId}-response`: the raw body, error body or CLI `result` event) through the artifacts route; null when not kept. Retention follows `Review:Artifacts`. 404 when the execution is outside the run. |
| GET | `/api/review-runs/{id}/executions/{executionId}/calls/{callId}` | | `{ record, requestUrl, responseUrl, transcriptUrl }` for one call, as in the list (GitHub #171). 404 when no record is kept for the call or the execution is outside the run. |
| GET | `/api/review-extensions` | Optional repository key. | The registered HTTP extensions' metadata for that repository, as the Extensions dialog lists it. Instance-wide review access required. See [HTTP extensions](features/012-review-engine/http-extensions.md). |
| POST | `/api/review-extensions/{name}/test` | `{ arguments, context: { repositoryKey } }` (at most 32 KB). | The extension's result from its configured backend; no review records change. 400 without `arguments` or `context.repositoryKey`; 404 for an unknown extension; 403 unless the extension sets `AllowTest`. Instance-wide review access required. |
| GET | `/api/review-runs/{id}/executions/{executionId}/template-render` | | The recorded template override render as JSON: text, SHA-256, section character counts and the inputs the renderer shortened. Needs review artifact storage with PR text retention. 404 when nothing was recorded. Instance-wide review access; `Cache-Control: no-store`. |
| POST | `/api/review-runs/{id}/template-preview` | `{ template, text, iteration?, comment? }` (at most 64 KB); `template` is `categorise`, `select`, `packs`, `verify`, `publish` or (GitHub #278) `summary-layout`, whose `text` is a summary layout (YAML or JSON, bare or under `summaryLayout`) and `comment` is `publish` (the default), `approval` or `gate`. | `{ rendered, sectionCharacters, truncated }` for the proposed text against the run's stored evidence (latest iteration by default), with no review posted and no render recorded. A `summary-layout` renders the run's summary, bot approval or approval gate round summary in that layout whatever the policy's `SummaryShape` and the node's template. 400 for another template or comment, empty text or a template or layout format error (`invalid_review_template`, naming every problem); 404 for an unknown iteration. Instance-wide review access; `Cache-Control: no-store`. |
| GET | `/api/review-events/dead-letters` | Optional `after` sequence cursor and `limit` (1–200). | 200 with dead-letter metadata in sequence order. Instance-wide review access required. |
| POST | `/api/review-events/dead-letters/{id}/retry` | Event GUID. No body or query. | 202 requeues the dead letter with its original event ID. Requires instance-wide review access and enabled Kafka events. |
| POST | `/api/review-evals/compare-packs` | `{ shared, unitsPerCheck }` with two eval artifact bundles | Replays both modes against the same suite and returns per-case findings, matches, scores and pack sizes plus per-case and overall recall, precision, usage and cost. Requires instance-wide access and complete bundles with pack evidence. No model call; BYOA `experiments.read` (GitHub #167). `Cache-Control: no-store`. |
| POST | `/api/review-routing/plan` | Optional `{ checkIds?, categories?, repo?, grouping?, prefixTokens?, outputTokens? }` | GitHub #153. `ReviewGroupPlanResponse`: the projected reviewer groups of a check set (the instance catalogue, seeds and instance checks, narrowed by `checkIds` or `categories`; every active check when both are empty) under the effective policy for `repo` (else the instance policy), planned for every routed grouping (`split`, `absorb`, `merge`; `effectiveGrouping` is the policy's own). Each plan lists its groups (`key`, `checkIds`, `categories`, `routedFrom`, `tier`, `route`, `chainFallback`, `provider`, `model`, token estimate) with `estimatedCostUsd` from the GitHub #152 price table (`Review:Providers:<provider>:Prices:<model>`, else the `*` row; null and counted in `unpricedGroups` when no row prices the model, as for delegation reviewers), and the plan total (null when any group is unpriced; `pricedCostUsd` sums the priced ones). The estimate is `prefixTokens` (default `Review:Policy:PackDiffTokenBudget`) plus each group's suffix tokens in and `outputTokens` (default 2000) out; it never calls a model. `problems` lists unknown check ids, unconfigured tiers or chains and catalogue parse errors. Instance-wide access. `Cache-Control: no-store`. |
| GET | `/api/review-runs/{id}/executions/{executionId}/transcripts` | Optional task ID. | Retained CLI streams, native one-shot files and task ranges for the execution; the task ID filters to ranges that task owns. Repository review scope; `Cache-Control: no-store`. |
| GET | `/api/review-runs/{id}/executions/{executionId}/transcripts/{part}` | Optional attempt, zero-based event offset and `taskId`. | A bounded page of JSONL events; `taskId` requires the same ownership check. Repository review scope; `Cache-Control: no-store`. |
| GET | `/api/review-runs/{id}/nodes/{executionId}/artifacts` | | Alias of `/executions/{executionId}/artifacts` (GitHub #110); same answer. |
| GET | `/api/review-runs/{id}/nodes/{executionId}/artifacts/{part}` | As for the `/executions/` form | Alias of `/executions/{executionId}/artifacts/{part}` (GitHub #110); same answer. |
| GET | `/api/review-runs/{id}/nodes/{executionId}/cache` | | GitHub #136. The execution's model-call cache lookup: `status` (`hit`, `miss`, `bypassed`, null when the cache was not in play), `key`, `kind` (`decision`, `completion`, `reviewer`), `savedUsd`, a one-line `reason` (`miss: cli.version 2.1.327 → 2.1.330; pack.suffix changed; everything else equal`, `miss: no prior entry for this call`), the key `manifest` (`[{ name, hash, label }]`: each named key component with a 12-hex hash and a label; a text component is labelled only by its size, never its content), and `lookups` (every keyed call of the step, `lookupsOmitted` past 32). A miss adds `nearest`: up to 5 earlier executions of the same node and item on the same repository and PR (the newest 20 runs searched), each with `key`, `stored` (its entry still exists), `hasManifest`, `differences` (`[{ name, change, from, to }]`, `change` is `changed`, `added` or `removed`) and `nearest` marking the one the reason names; `differences` at the top level repeats the nearest one's. A hit adds `origin`: `cachedAt`, `hits`, the entry's `manifest`, and the `runId`, `executionId`, `nodeId`, `itemKey` and `iteration` it was made by when that run is in the viewer's read scope (null otherwise). Earlier executions outside the read scope are left out. `Cache-Control: no-store`. 404 when the execution is outside the run or the viewer's scope. |
| POST | `/api/review-runs/{id}/events/replay` | Run GUID. No body or query. | 202 `{ requeued: number }` counts acknowledged Kafka outbox events returned to the pending queue. Already pending events stay queued. A later replay can resend events once they are acknowledged again, using the same event IDs. Requires instance-wide review access. In GitHub sign-in mode, unsigned requests get 401 and repository-scoped sessions get 403 `review_instance_scope_required`. BYOA keys get 403 `byoa_route_not_allowed`. Returns 404 for an unknown run and 409 `review_events_disabled` when `Review:Events:Kafka:Enabled` is false. |
| GET | `/api/review-runs/{id}/artifacts.zip` | `execution` (repeatable execution id), `node` (repeatable step id), `iteration`, `item`, `include` | `application/zip` of the run or the executions picked: `execution` and `node` add executions, `iteration` and `item` narrow them, none of the four is the whole run. `include` is a comma list of `inputs`, `outputs`, `transcripts`, `trace`, `decisions` (blank: all). One folder per execution, `it{iteration}/{step}[/{item}]`: the raw parts by attempt (`{attempt}-{part}.txt`), `output.json` and `summary.md`, `trace.otlp.json`, and with decisions `execution.json` (the execution as the run API shows it) and `step.json` (the step's definition and routes in the pinned workflow). A whole run with the trace adds `run.trace.otlp.json`. `manifest.json` lists each execution's folder, files and the parts not retained with the reason. 422 for an unknown `include` kind or `iteration` below 1, 404 when no execution of the run matches (GitHub #110; picker 2026-12-17). `Cache-Control: no-store`. |
| GET | `/api/review-runs/{id}/trace` | Optional `format`: `otlp` (default) or `jsonl` (GitHub #112). Optional `sessions`: `true` adds the delegated reviewers' session transcripts (default `false`, GitHub #127) | The run as one trace, built from what the run already keeps (run, subject, iterations, node executions, gates). `otlp`: `application/json`, an OTLP/HTTP JSON `ExportTraceServiceRequest` (service `antiphon-review`) that can be POSTed unchanged to an OTLP/HTTP JSON receiver. `jsonl`: `application/x-ndjson`, a `{ type: "trace", schema: "antiphon.review-trace.v1", traceId, runId, exportedAt, spanCount }` line, then one `{ type: "span" }` line per span with flat `attributes`. The trace id is the run id without hyphens. Spans: run, iteration, node execution (a fan-out item under its fan-out) and, for a Prompt execution or a Decision or Completion execution that stored its calls (GitHub #128), one `chat {model}` span per chain call. Attributes use the OTel GenAI names (`gen_ai.operation.name`, `gen_ai.provider.name`, `gen_ai.request.model`, `gen_ai.usage.*`), the OpenInference names (`openinference.span.kind`, `llm.*`) and `antiphon.*`. Tokens and cost appear only on model-call spans. With `sessions=true`, each delegated reviewer task's session transcript (windowed from the task's dispatch to its completion, read through the same scope as the run) adds, under the reviewer's `invoke_agent` span, one `chat {model}` span per API call (tokens, cache tokens, model, finish reason; `ERROR` with `error.type` for an API error) and one `execute_tool {tool}` span per tool call (from call to result; `ERROR` when the result is an error); thinking, turn end, compaction, prompts and queue operations become span events. No prompt, response or tool result text is exported, only character counts and the tool arguments redacted and cut to 256 characters. At most 2,000 spans and 2,000 events per reviewer, then an `antiphon.session.truncated` event; with chat spans present the reviewer's own usage moves to `antiphon.usage.*`. Without the flag the export is unchanged. `Cache-Control: no-store`. 404 when the run is out of scope or missing; 422 for another `format`; 400 for a `sessions` value that is not a boolean. The mapping is in [the trace investigation](investigations/2026-12-03-agent-trace-viewer.md). The run page's Trace tab (GitHub #124) draws the `jsonl` form as a waterfall. GitHub #147: optional `content=true` (default `false`) exports the transcripts' text as `input.value`/`output.value`/`antiphon.thinking.text`/`antiphon.prompt.text`, redacted and capped (16,384 characters a value with a visible `…[antiphon: N characters truncated]…` marker and `antiphon.content.truncated`; 2,000,000 a trace, then `antiphon.content.omitted`); `sessions=true` also nests one-shot reviewers' retained attempts and transcripts; with either flag every ancestor of an `ERROR` span gets `antiphon.descendant_errors` and usage is counted once. 400 for a `content` value that is not a boolean. Span model: [Transcript traces](features/012-review-engine/api.md#transcript-traces-github-147). |
| GET | `/api/review-runs/{id}/about` | | GitHub #374. "What it does" on the run page: `{ headSha, current, lines: [{ text, source: { label, url } }] }`, at most 3 lines from the summary of the run's newest PR deck (one of the current head first). No model call: empty until the run has a deck. A line links to the changed line that holds an identifier it names, or to the pull request when it restates its text; a point with neither is left out. |
| GET | `/api/review-runs/{id}/decks` | | GitHub #217: the run's PR explainer decks and every deck of the same repo and PR the viewer can read, newest first: `{ runId, deckNode, decks: [{ id, runId, repo, prNumber, headSha, iteration, kind, title, focusFile, source (`node` or `on-demand`), createdBy, slides, model, costUsd, createdAt, currentRun, standalonePath, downloadPath }] }`. `deckNode` is the run workflow's `ExplainerDeck` node id, or null (the default graph has none). GitHub #218: each deck also has `promptVersion`, `inputTokens`, `outputTokens`, `regenerationCostUsd`, `totalCostUsd`, `stale` and `staleReason` (another head SHA, an older deck prompt or pending review inputs), and the list has `generation` `{ mode, source, set, policyMode, policySource, userPreference }` (the `deck.generation` in force for this viewer and the layer that set it), `headSha` and `promptVersion` (the cache key the run would use), `state` (`ready`, `stale`, `none` or `disabled`), `currentDeckId` and `estimatedCostUsd` (the mean of the repo's recent decks, or null). GitHub #218 follow-up: each deck also has `previousDeckId`, `previousHeadSha` and `updateMode` (`incremental` when it updated the deck of an earlier head, `rebuild` when written from scratch on request, null for a first deck), and the list has `incremental` (`deck.incremental`, default true) and `budgetChars` (`deck.budgetChars`). GitHub #218 (reopened): the list also has `perSlide` (`deck.perSlide`, default true: a lazy first open writes an outline and each slide when it is opened) and `prefetchNext` (`deck.prefetchNext`, default false: the Deck tab also writes the next pending slide). GitHub #219: the list also includes every deck over several pull requests that has this PR as a member; each deck has `kindLabel` and, for a deck over several PRs, `members` `[{ repo, prNumber, title, runId, headSha, currentHeadSha, moved }]` (the head SHA it pinned, the PR's head now and whether it moved; a member that moved makes the deck stale and `staleReason` names it), and the list has `kinds` `[{ kind, label, scope, outline, description, state, currentDeckId, generation, promptVersion, openPath }]` for `reviewer`, `release`, `summary` (scope `pr`) and `linked`, `release-range` (scope `multi`); `state`, `currentDeckId` and `generation` at the top level stay the reviewer deck's. Until the current iteration has the decisions required by its pinned route, each per-PR kind with history stays stale and has no current ID. Historical decks remain readable. `Cache-Control: no-store`. 403 when the run exists but the viewer cannot read it; 404 when it does not exist. |
| POST | `/api/review-runs/{id}/decks` | Optional `{ focus, rebuild, kind }`: `kind` (GitHub #219) is `reviewer` (the default), `release` or `summary`; `focus` is a changed path or a diff anchor (`diff-<sha256>`, optionally `R12`) from the request URL; `rebuild: true` (GitHub #218 follow-up, the Deck tab's "Rebuild from scratch") ignores any previous deck | GitHub #217: generates a deck now from what the run holds at its latest iteration's pinned head: one model call on the run's deck-node chain, else `completions-cheap`. GitHub #218 follow-up: when the PR has a readable deck at an earlier head and `deck.incremental` is on (the default) and `rebuild` is not set, the deck is an incremental update of it (see the PR explainer deck section); `updateMode` in the row says which. 201 with the deck's listing row. 403/404 as for the list; 409 `review_deck_no_iteration` before intake starts or `review_deck_inputs_pending` while the latest iteration lacks a required categorise or select result. The latter returns Problem Details with `headSha`, `iteration`, `stage`, `missingInputs` and a retry hint in `detail`. Refresh the run and retry when the inputs are ready. The check precedes cache lookup and generation. Neither refusal makes a model call or writes a deck; 503 `review_deck_model_failed` when the chain gives no usable answer. |
| POST | `/api/review-runs/{id}/decks/open` | Optional query `kind` (GitHub #219): `reviewer` (the default), `release` or `summary`; each kind has its own outline, prompt, prompt version, cache key and deck (`/reviews/{id}/decks/current?kind=summary` opens the summary card). No body | GitHub #218: the lazy first open of the deck (the Deck tab, the standalone link `/reviews/{id}/decks/current`, the download). 200 `{ deck, cached, modelCalls }`: the deck stored under repo, PR, run head SHA, kind `reviewer` and the current deck prompt version (this run's, or another readable run's of the same PR) with `cached: true` and `modelCalls: 0`; else one generation call writes every slide (`cached: false`); GitHub #218 follow-up: when a deck of an earlier head exists that call is an incremental update of it (`modelCalls` counts every call of a split update). One generation per cache key at a time. 403/404 as for the list; 409 `review_deck_disabled` when `deck.generation` is `never` for this run or viewer; 409 `review_deck_no_iteration` before intake starts or `review_deck_inputs_pending` while the latest iteration lacks a required categorise or select result. The latter returns Problem Details with `headSha`, `iteration`, `stage`, `missingInputs` and a retry hint in `detail`. Refresh the run and retry when the inputs are ready. The check precedes cache lookup and generation. Neither refusal makes a model call or writes a deck; 503 `review_deck_model_failed`. |
| POST | `/api/review-runs/{id}/decks/multi` | `{ kind, prs, discover, fromRef, toRef, rebuild }`: `kind` is `linked` (this run's PR plus `prs`: `owner/name#12`, a pull request URL or `#12`; `discover` (default true when `prs` is empty) also takes every PR the run's PR body cross-links and every readable review run whose title or branch has the same ticket key, `Review:Policy:Facts:ChangeTicketPattern` or `ABC-123`) or `release-range` (every PR merged between `fromRef` and `toRef` of the run's repo: merge commits and squash merges in the code host's commit list); `rebuild: true` ignores the previous deck | GitHub #219: a deck over several pull requests. Each PR with a readable review run is read from its newest run at its head now and pinned there (`ReviewDeckMembers`); a release PR with no review run is listed with risk `unknown`. 201 `{ deck, cached: false, modelCalls }` after one generation call (an update of the previous deck over the same PRs, `updateMode: incremental`, when one of them moved since); 200 `{ deck, cached: true, modelCalls: 0 }` when this run already has the deck over the same PRs at the same heads and prompt version. The deck lists on every member PR's run page. 400 for another kind, an unreadable PR reference, a named PR Antiphon has no review run of, or a linked change with fewer than two PRs; 403 when a named PR's run is not readable; 409 `review_deck_disabled` (`deck.kinds.<kind>` or `deck.generation` never), `review_deck_range_unreadable`, `review_deck_range_empty`; 503 `review_deck_model_failed`. |
| POST | `/api/review-runs/{id}/decks/{deckId}/slides/{slide}/regenerate` | `slide`: 1-based slide number. No body | GitHub #218: regenerates one model-written slide (the change, a call path, the questions or the rollout) with one call that sends the deck so far as context and asks for that slide's fields only; the result is checked against the diff like a whole deck. The other slides are unchanged; every version of the slide is kept in `slideVersions`. 200 `{ deck, version }` (`version`: `{ slide, version, kicker, title, content, source, model, inputTokens, outputTokens, costUsd, createdBy, createdAt, problems }`). A write returns 409 `review_deck_inputs_pending` with a retry hint if the current or original iteration lacks required decisions. 400 for a slide outside the deck; 409 `review_deck_slide_code_written` for a slide code writes alone (read first, test plan); 409 `review_deck_disabled`; 503 `review_deck_model_failed`. |
| POST | `/api/review-runs/{id}/decks/{deckId}/slides/{slide}/open` | `slide`: 1-based slide number. No body | GitHub #218 (reopened): opens one slide of a deck. A lazy first open writes the deck outline first (`deck.perSlide`, on by default: one small outline call; code's slides written, the model's slides pending and listed 1-based in `pendingSlides` of the open response). Opening a pending slide writes that slide only, with one call that sends the deck so far; it is stored in the deck for every later viewer and its cost and tokens are added to the deck's. A slide already written is served with no call. 200 `{ deck, slide, cached, modelCalls }`. A write returns 409 `review_deck_inputs_pending` with a retry hint if the current or original iteration lacks required decisions. 400 for a slide outside the deck; 409 `review_deck_disabled`; 503 `review_deck_model_failed`. With `deck.prefetchNext: true` the Deck tab also opens the next slide. |
| GET | `/api/review-preferences` | | GitHub #218: the review viewer's own preferences: `{ login, deckGeneration, updatedAt, summaryLayout, peopleDisplay }`; `deckGeneration` is `never`, `lazy` or null (follow the policy); `summaryLayout` (GitHub #278) is the viewer's own summary layout text or null; `peopleDisplay` (GitHub #329) is `avatar`, `letters`, `full`, `auto` or null (follow `People:Avatars:Display`). `Cache-Control: no-store`. |
| PUT | `/api/review-preferences` | `{ deckGeneration }`: `never`, `lazy` or null | GitHub #218: sets the viewer's deck preference. It only lowers the policy's `deck.generation`: `never` hides decks for this viewer; `lazy` allows on-demand generation where the policy allows it. 400 for `auto` (a viewer cannot spend a layer's budget on every run) or any other value. |
| PUT | `/api/review-preferences/summary-layout` | `{ summaryLayout }`: a summary layout (YAML or JSON, at most 8192 characters) or null | GitHub #278: saves the viewer's own summary layout, which the run page's Summary tab previews by default. It changes only that preview, never what is posted (that is `Review:Policy:SummaryLayout`). Null or blank clears it. 400 (`invalid_summary_layout`) for a layout that would not parse, naming every problem. |
| PUT | `/api/review-preferences/people-display` | `{ peopleDisplay }`: `avatar`, `letters`, `full`, `auto` or null | GitHub #329: how the viewer sees people in the queue, the runs list and the run page: `avatar` (avatars only), `letters` (avatar and initials), `full` (full names where there is room) or `auto` (full names in wide places, avatar and initials in table columns, bare avatars where space is tight). A chip steps down while its place is too narrow. Null or blank follows the instance's `People:Avatars:Display`. 400 (`invalid_people_display`) for any other value, in any other spelling. |
| GET | `/api/review-runs/{id}/decks/{deckId}` | | GitHub #217: one deck: `{ deck, story, hunks, problems }`. `story` follows `GET /api/review-decks/schema`. For per-PR decks, optional `story.diffCoverage` lists `{ path, state }` for the whole-deck or outline call. Each state is `full`, `headers`, `summarised` or `noText`. A slide can override this list with its own `diffCoverage`. Policy `deck.diffChars` budgets full sections (default 24000, minimum 500, one third for outlines, individual slides and summary cards). `hunks` lists the changed files (path, status, +/- counts, `diff-<sha256 of path>` anchor, file class) and every hunk with old and new line numbers; `problems` are the engine's notes on references it dropped or claims it downgraded. GitHub #218 follow-up: `update` (null for a first deck) is `{ mode, previousDeckId, previousHeadSha, interdiff (interdiff or full-diff), interdiffNote, interdiffFiles, budgetChars, inputChars, split (single, named-inputs or multi-call), calls: [{ name, model, inputTokens, outputTokens, costUsd, inputChars }], changes: [{ slide, id, kicker, title, status (unchanged, updated, added or removed), note, carriedFrom }] }`; a deck stored in parts is assembled whole. `Cache-Control: no-store`. 403/404 as for the list; 404 for a deck of another run. |
| GET | `/api/review-runs/{id}/decks/{deckId}/download` | | GitHub #217: the deck as one self-contained HTML file (CSS, JS, story and hunks inlined; no CDN), `text/html` attachment named `<repo>-pr<n>-<sha7>-deck.html`. Opens offline; keyboard navigation, `#/N` slide URLs, Before/After (B) and the hunk drawer work in it. 403/404 as for the deck. |
| GET | `/api/review-runs/{id}/decks/{deckId}/images/{image}` | `image`: the image block's id (`img1`, ...) | GitHub #315: one screenshot of the deck, read through the code host with the run's credentials from the PR's own repository (the block's address is only mapped to a commit and path). PNG, JPEG, GIF or WebP of at most 5 MB; `private, max-age=3600`, `nosniff`. 404 when the deck has no such image or it cannot be read; the run's read scope as the deck (403) |
| GET | `/api/review-decks/schema` | | GitHub #217: the published JSON Schema (2020-12) of the deck's story JSON; `$defs/answer` is the part the model writes, the deck node's output schema. `application/schema+json`. |
| GET | `/api/review-runs/{id}/executions/{executionId}/trace` | Optional `format` (`otlp` default, or `jsonl`), `attempt` (1 or more), `part` (`transcript`, `transcript-native` or `transcript-range-{id}`) and `content` (default `false`) (GitHub #147) | One execution's retained attempts and transcripts as one trace in the run's trace (trace id = run id; root = the execution's run-trace span, same span id): one `invoke_agent {cli}` (or, for an HTTP model call, `chat {model}`) span per attempt carrying the output header (provider, transport, model, CLI version, duration, exit code, HTTP status, tokens, cost, status) and the snapshot header (`antiphon.transcript.*`), and under it the transcript as `chat`, `execute_tool` and sub-agent `invoke_agent` spans with compaction, prompt, thinking and turn-end events. Reads Claude Code session JSONL (with sidechains), `claude -p` stream-json (totals from its `result` event), Codex rollouts and `codex exec --json`, and Grok session updates. Content off unless `content=true`; then redacted and capped. Read through the viewer's scope first, then the attempts under the artifact routes' rules. `Cache-Control: no-store`. 404 (masked with sign-in) when the run or execution is out of scope or missing; 422 for another `format`, `attempt` below 1 or a non-transcript `part`; 400 for a non-boolean `content`. Span model: [Transcript traces](features/012-review-engine/api.md#transcript-traces-github-147). |
| GET | `/api/review-runs/{id}/findings` | Optional query `status` | `{ items: ReviewFindingDto[], total }`, including response history. GitHub #167: each finding has `placement` (`inline`, `summary`, `belowBar` or `notPosted`: publish has not placed it, or it is another reviewer's imported thread), read from the placement stored on it (#155; a finding posted before that is read from its thread), `placementReason` (the bar's rule that decided it, and "not posted" for a dry run or a host that takes no reviews) and `roundBar` `{ round, row, minSeverity, minConfidence, placementScore, nitsInline, maxNits, score, scoredBy }` (the `rounds.post` row of its round from the run's stamped policy, else the instance policy, and the score it compared). |
| GET | `/api/review-runs/{id}/context-reads` | None | GitHub #274. `{ runId, summary, iterations }`: every lookup the reviewers made, from their retained transcripts. `summary`: `lookups`, `reads`, `heldReads`, `changedReads`, `unchangedReads`, `greps`, `globs`, `repeated` (calls repeating a lookup another group of the iteration made). Per iteration, `groups` (each `{ group, lookups, outsidePack, turns, items }`; an item is `{ part, turn, sequence, tool, path, searchPath, pattern, glob, lineStart, lineEnd, files, kind, outsidePack, alsoBy }` with `tool` `read`, `grep` or `glob` and `kind` `held`, `changed`, `unchanged` or null for a search of a directory or the repo) and `repeats` (`{ tool, path, searchPath, pattern, glob, kind, groups, calls }`, most groups first). GitHub #275: `summary.prefetched` and `summary.prefetchUsed`, and each group's `prefetched` (`{ path, placement, decision, by, tokens, reason, opened, cited, used }`: the files the per-group prefetch gave it, `placement` `group` or `shared`, `by` `rule` or `model`, and whether it opened the file or cited it in a finding; a group with no lookup is listed when it had prefetched files). Empty when no transcript was retained. 404 (masked with sign-in) outside the viewer's scope. |
| GET | `/api/review-runs/{id}/findings/dropped` | None | `{ items: DroppedFindingDto[] }`: candidates collate or the verifier dropped, newest iteration first, with reviewer severity and confidence, the verifier probability, and the reason (GitHub #79) |
| GET | `/api/review-runs/{id}/findings/export` | None | `{ runId, exportedAt, posted, notPosted, dropped }` for scoring replays |
| GET | `/api/review-runs/{id}/packs/{iteration}/{group}` | Run GUID, integer iteration, URL-encoded reviewer group key. No body or query. | 200 with the stored pack as `text/markdown; charset=utf-8`. In GitHub mode, accepts a repository-granted cookie or the active reviewer task token for the exact tuple. Denied and missing packs use the same 404 Problem Details. |
| GET | `/api/review-runs/{id}/workflow-policy` | Optional query `revisionId` | Effective node policy and value sources for the run's repository and chosen graph. Omit `revisionId` to use the run's graph. |
| POST | `/api/review-runs/{id}/refresh` | No body | 202 with an empty body. Checks the code host and queues follow-up work when needed. First (GitHub #64) it reads every review thread on the PR. A later comment by someone else on one of Antiphon's threads is recorded as a `Reply` event on its finding, once per comment. Its wording is read too: "fixed", "done" or "addressed" records a `Fixed` event and moves an open finding to `WillFix`, which stays open until a round verifies it. "By design", "intended", "won't fix", "not a bug" or "false positive" records a `Dispute` and moves the finding to `Disputed`. A negated "not fixed" stays a reply. Polling passes sync threads too (`Review:Polling:SyncThreads`). A thread resolved on the code host moves the open finding to `Accepted`. A thread another reviewer opened is imported once, keyed by its comment id, as an external finding (flag `external`, check `external:<login>`, confidence 0, so it never blocks a round). The run detail's `foundByOthers` counts these. Dry runs and hosts that cannot list threads skip this. When the PR is merged or closed (GitHub #65), each open Antiphon finding is checked against the final head before the run ends, with no model. If its anchor line is gone from its file, it becomes `Fixed`, with a bot `Fixed` event that finding sync posts to its thread and resolves. If the line is still there, it stays open at its current line. If the file was removed, it becomes `Outdated`. A `review-run-finish` node records the verdicts, notes whether the head moved after the last review, lists what is still open, and counts other reviewers' threads still unresolved. With `Review:Policy:FinishModelCheck`, findings the rule kept open after a moved head are also asked `still_present` on the change, and a confident no fixes them. With `FinishComment`, the report is posted as a PR comment. GitHub #115: when the head moved after the last review, the fix check (`Review:Policy:FixVerify`) runs before the anchor rule, as in reconcile, and the node's report carries its `fixCheck`. |
| POST | `/api/review-runs/{id}/fix-check` | Optional `{ steerPrompt? }` (up to 4,000 characters) | GitHub #320. Run only fix verification at the live PR head, even without a push. Returns 200 with a `FixVerifyReport` containing `head`, `since`, `method`, `note` and per-finding `verdicts`. Includes open findings, unconfirmed personal Fixed actions and Accepted or Deferred findings where the PR author names a fixing commit. Records a `fix-check` execution at iteration zero, queues thread replies and resolutions, and posts a short summary when allowed. No round, reviewer call or automatic cap charge. Out-of-scope runs return 404. A busy, terminal, dry, pinned or non-PR run, closed PR, disabled or unavailable verifier, or a concurrent change returns 409. |
| POST | `/api/review-runs/{id}/reconcile` | Optional query `comment=true` | GitHub #66. Closes out the PR's review conversations, on any run, including a `Merged` or `Closed` one. It syncs the threads (#64) and checks each open finding against the PR's current head (#65's rule). It replies "Still present in <sha> at <file>:<line>." on Antiphon's threads whose line is still there, once per head, and lets finding sync post the `Fixed` verdicts and resolve those threads. It records a `review-run-reconcile` node, and with `comment=true` also posts the summary as a PR comment. 200 with the report: `outcome`, `reviewedHead`, `finalHead`, `headMoved`, per-finding `verdicts`, and `externalOpen`. Other reviewers' open threads each get a verdict from one decision call (`Review:Policy:ThreadVerdictChain`, default `decisions-default`), given the comment and the code around its line at the head. Addressed (p at least 0.8) replies "Looks addressed" and, with `ResolveOthersThreads` (default false), resolves the thread. Not addressed (p at most 0.2) replies "Still open". Anything else replies "Could not decide" and is never resolved. CARD-2154: each reply cites the thread's `file:line` when that line is in its file at the head, and is posted only while `ReplyToOthersThreads` is on (the default) to the authors `Review:Policy:OthersReplyAudience` allows: `bots` (the default: a login ending in `[bot]`), `all`, or `off`. A person's thread gets no reply under the default. An open thread is resolved only with that citation. With `ResolveOthersOnAuthorApproval` (default false), a cited addressed thread is also resolved when its author has an `APPROVED` review submitted strictly after the thread. A thread already `Outdated` gets one "Outdated at <sha>" reply on a verdict pass (same audience), with no model call. CARD-2452: it is resolved without a citation when `ResolveOthersThreads` is on, or when `ResolveOthersOnAuthorApproval` is on and its author has an `APPROVED` review submitted strictly after the thread; a resolve whose author the audience excludes posts no reply and still resolves the thread. Once per thread; the thread sync posts nothing for it. With `AutoThreadVerdicts` (default false), the same verdicts also run when the PR is merged or closed and, through the `thread-verdicts` node, on each reviewed push after the first (never in a dry run); off, only reconcile judges other reviewers' threads. The run page has a **Reconcile threads** button. GitHub #115: when the head moved since the last review and `Review:Policy:FixVerify:Enabled` is on (the default), the fix check runs first on the author's own commits since each finding was raised; its confident verdicts stand (fixed resolves the thread; not fixed or partly stays open and is not overridden by a missing anchor line), and the anchor rule backs up the rest. The report's optional `fixCheck` holds the method, each finding's verdict, confidence, commit, citation, evidence and model. 409 `review_reconcile_not_applicable` for a dry run or a run without a PR. |
| POST | `/api/review-runs/{id}/publish-dry-run` | Optional query `approve=true` | GitHub #88. GitHub #209: with `approve=true`, when the bot already approved that head on the code host no second approval is posted; the `published-approval` write records `already approved at <sha> by run <id>` instead (bot-approve does the same on a live run). Posts a dry run's last recorded review (and with `approve=true` its recorded approval) to the code host as recorded, without re-running a model, maps the posted comments to their findings, and records a `published` dry-run write. CARD-2217: each post runs under the run's write lock and is saved before the next starts (the review and its thread links first, then the approval as its own `published-approval` write), so two calls never both post, a failed approval keeps the posted review, and a retry with `approve=true` only approves. 409 `review_not_a_dry_run`, `review_dry_run_in_progress` (the run is Queued or Running), `review_dry_run_nothing_recorded`, `review_dry_run_published` (everything asked for is already posted for that head) or `review_dry_run_stale` (the PR head moved); 503 `review_code_host_*` when the code host refuses the review or the approval. GitHub #144: a BYOA key needs `reviews.write`, and with `approve=true` also `reviews.approve` (else 403 `byoa_scope_required`). Returns the run detail. |
| POST | `/api/review-runs/{id}/rounds` | Optional body `{ steerPrompt? }` | `ReviewRunDetailDto` after requesting another review at the current head. GitHub #310: at an open human gate (`human-review`, including the bot-round-limit hold after a push, or `human-approve`) a signed-in person's request is that gate's `AnotherRound`, decided as them with the steer (the gate's rights apply: 403 `review_gate_not_decider` or `review_gate_repo_permission` with the reason when they may not decide it); comment commands and reconciliation still get 409 `review_run_at_gate`, whose message names Another round. GitHub #308: a round that starts clears the run's `pendingRound` (the debounced round a push was waiting for), so none fires later at its old time; every run summary, run detail and queue item carries `pendingRound: { latestHead, reviewedHead, dueAt, maxDueAt, debounceSeconds, updatesSinceReview, lastPushAt, lastPushBy, paused }` while one is pending, and `pending:true` filters the runs list and queue to them. |
| PUT | `/api/review-runs/{id}/ignore` | | GitHub #344. The viewer ignores the run's pull request in their own review queue: one row per pull request and person, so every run and round of it stays ignored; ignoring again restarts the ignore. Their sections leave it out by default ([queue-sections.md](features/012-review-engine/queue-sections.md#ignoring-a-pull-request-github-344)), their personal chaser digest leaves it out, and everyone else still sees it. Returns the run summary. Every run summary (list, queue item, run detail) carries `ignoredByMe`, `ignoreCount` and `ignoredBy: [{ login, displayName, at }]` (the people who ignore the PR now, oldest first), and `ignoreBack` when the viewer's own ignore no longer holds under `Review:Queue:IgnoreUntil` (`you were assigned`, `you were named`, `a new gate opened`, `new commits were pushed`). The `q` qualifiers `ignored:me`, `ignored:<login>` and `ignores:>N` filter by them. 404 out of scope; 400 without a signed-in viewer. |
| DELETE | `/api/review-runs/{id}/ignore` | | GitHub #344. The viewer stops ignoring the run's pull request (nothing to remove is not an error). Returns the run summary. |
| POST | `/api/review-runs/{id}/pause` | Optional body `{ reason?, until? }` (a reason of at most 500 characters; `until` an auto-resume time, in the future and at most 30 days ahead) | CARD-2540 (GitHub #297). Pauses automatic review rounds on the run's PR, as `/antiphon pause` does: it records the PR's `updates` override with the viewer as actor and the reason, a `Pause` trigger decision (on the review stream as `review.trigger.decided`) and the run's policy reason, and posts a PR comment that names who paused, why, and how to resume (the reason is posted inert: on one line, in a code span, with no mention or HTML comment; `paused.reason` keeps it as typed). While paused, a push or base move starts no round: the run falls behind, and the "behind" notice names the pause. A manual round (`POST /rounds`, the run page's **Review latest changes**) reviews the current head and leaves the pause in place. While paused, a new head's `antiphon/approval` status is pending with "Automatic review paused by …" rather than the plain "behind" text, and the run's `behindCommits` counts the commits the head adds to the reviewed one (the code host's compare; null when not read). With `until`, the PR comment says until when, and the auto-resume pass (every minute) resumes the pause once the time has come, as `resume` does, with `antiphon (auto-resume)` as the actor and its own PR comment. Pausing again replaces the reason and the time. Returns the run detail, whose `paused` is `{ by, at, reason, until }` (also on every run summary; null when not paused or on a dry run). The runs list and queue filter paused runs with `paused:true`. 404 out of scope; 409 `review_run_dry_run`, `review_run_finished` or `review_run_not_pr`; 400 for a longer reason, or an `until` in the past or more than 30 days ahead. BYOA: `reviews.write`. |
| POST | `/api/review-runs/{id}/resume` | No body | CARD-2540. Resumes automatic rounds on the run's PR, as `/antiphon resume` does: removes the pause, records a `Resume` decision, clears the run's policy reason and `paused`, and posts a PR comment. The next push starts a round according to the trigger policy. Returns the run detail. Same refusals as `pause`. BYOA: `reviews.write`. |
| POST | `/api/review-runs/publish-dry-runs` | Optional query `repo`, `maxAgeDays`, `outcome` (`any`, `clean`, `findings`), `approve=true`, `preview=true` | GitHub #145. Publishes every settled dry run of an open PR still at the recorded head that has a recorded review (or, with `approve=true`, a recorded approval) left to post, newest dry run per PR only, at most 100 per call; eval runs are never taken. `preview=true` posts nothing. Returns `{ preview, approve, items, wouldPublish, published, skippedStale, skippedClosed, skippedOther, failed, truncated }`; each item's `result` is `would-publish`, `published`, `skipped-stale`, `skipped-closed`, `skipped-live`, `skipped-superseded`, `skipped-limit` or `failed`. 422 for another `outcome` or a `maxAgeDays` below 1. BYOA: `reviews.read` to preview, `reviews.write` to post, plus `reviews.approve` with `approve=true`. Details in the review-engine API. |
| POST | `/api/review-runs/{id}/promote-dry-run` | Optional query `approve=true` | GitHub #145. Turns a settled dry run into a live run on the same head: posts its unpublished recorded review (with `approve=true`, its recorded approval) and its last recorded commit statuses, makes it the PR's open run, and re-queues the gate, wait or branch step it stopped at, so the workflow continues live from there without re-running earlier steps. 409 `review_not_a_dry_run`, `review_dry_run_in_progress`, `review_dry_run_not_promotable`, `review_dry_run_approval_required`, `review_open_run_exists` (with `openRunId`), `review_dry_run_pr_closed` or `review_dry_run_stale`; 503 `review_code_host_*`. Returns the run detail. BYOA: `reviews.write`, plus `reviews.approve` with `approve=true`. |
| POST | `/api/review-runs/{id}/visit` | | `{ lastOpenedAt }`: when the viewer last had the review open before this visit, or null the first time. The page calls it on opening and every 5 minutes while it is visible. Kept per pull request and person, and told to that person only; seen again within 30 minutes it is the same visit. 400 without a signed-in viewer, 404 out of scope. A BYOA key cannot call it, so an agent reading a review is not a visit. |
| POST | `/api/review-runs/{id}/stop-round` | Optional body `{ reason? }` (at most 2,000 characters) | GitHub #373. `ReviewRunDetailDto`. Stops the round being reviewed and keeps the review open: its reviewers are stopped (what they spent is kept), nothing is posted, `antiphon/review` stays pending, and the run waits (`AwaitingFixes`, `stoppedRound` says who and why) for a push or a requested round, which reviews the same changes. Records a `review-round-stop` node (iteration 0). 409 `review_round_not_running` when no round runs, its findings are being posted, or for a dry run. |
| POST | `/api/review-runs/{id}/close` | Optional body `{ reason? }` | `ReviewRunDetailDto` of the `Closed` run. Ends open gates and outstanding nodes, keeps the history and records a `review-run-close` audit node. Idempotent; 404 out of scope, 409 for a merged run. |
| POST | `/api/review-runs/{id}/responses` | `{ responses: (FindingResponseRequest & { findingId })[] }` | `{ items: ReviewFindingDto[] }` |
| POST | `/api/review-findings/{id}/responses` | `FindingResponseRequest` (`{ action, reasonCategory?, scope?, text? }`) | Updated `ReviewFindingDto` |
| POST | `/api/review-findings/{id}/events/{eventId}/intent` | `ReplyIntentCorrectionRequest` (`{ outcome, standingInstruction?, instruction?, scope?, scopePath? }`) | GitHub #190. Corrects what a classified reply means (`outcome`: `FixedOrWillFix`, `Accepted`, `FalsePositive`, `ByDesign`, `WrongDirection`, `StandingInstruction`, `Question`, `Other`; `scope`: `PullRequest`, `Path`, `Repo`, `Team`). Recorded as a learn signal (kind `reply-intent-correction`, classifier `user`, linked to the signal it corrects) and published as `review.learn.signal_recorded`; the event and the finding's status are unchanged. Works on finished runs. Updated `ReviewFindingDto` (the event's `intent` shows the correction, `intent.classified` the classifier's reading). 404 for an unknown finding or event; 409 `review_reply_not_classified` for an event that is not a classified reply. |
| POST | `/api/review-findings/{id}/fix-verdict` | `{ decision }`: `fixed` (Confirm fixed) or `present` (Still present) | GitHub #320. `ReviewFindingDto`. A person's answer to the finding's latest fix-check verdict when it is unconfirmed (`unverified` with a probability below `Review:Policy:FixVerify:Threshold`). `fixed` sets `Fixed` with the person's `Fixed` event ("Confirmed fixed. The fix check at `<sha>` said ..."): it is not a claim, so no later fix check reopens it, and finding sync resolves the thread. `present` records the person's reply ("Still present. ..."), posted on the thread, and reopens a `WillFix` finding or a person's unconfirmed `Fixed`; `Accepted` and `Deferred` keep their status. Every finding in `GET /api/review-runs/{id}/findings` carries `fixCheck` (`verdict`, `leaning`, `confidence`, `threshold`, `commit`, `citation`, `head`, `detail`, `excerpt`, `checkedAt`, `decision`, `decidedBy`, `decidedAt`, `canDecide`) when a fix check judged it. 409 `review_fix_verdict_not_unconfirmed` when the latest verdict is not unconfirmed or was already answered, `review_run_finished` on a finished run; 422 for another decision. |
| POST | `/api/review-findings/{id}/sync/retry` | none | GitHub #363. Retry now: the finding's (or the run's) Failed responses are Pending again with their attempt count reset, and one finding sync pass runs at once. `ReviewSyncRetryDto { reset, handled }`. A reply that posted before is not posted again (the failed operation and the reply receipt say so): only the resolve is retried. Refresh does not retry failed syncs. Why a sync failed is on every finding and response in `GET /api/review-runs/{id}/findings` as `syncIssue` (`operation`: `reply` (nothing posted) or `resolve` (the reply posted, the thread was not resolved), `kind`: the code host's failure kind or `NoAccess` (a resolve skipped because the reviewer account has read access, #356), `message`, `attempts`, `attemptedAt`, `nextAttemptAt`). An unavailable or rate-limited host is retried on the next pass once, then with backoff (1, 2, 4 ... minutes, at most an hour); another permanent failure is tried 3 times in all; a refusal (403) waits for a manual retry. A thread resolved on the code host (by anyone) settles a resolve-only failure. 404 for a finding or run the viewer cannot see. BYOA `reviews.write`. |
| POST | `/api/review-runs/{id}/sync/retry` | none | GitHub #363. Retry now: the finding's (or the run's) Failed responses are Pending again with their attempt count reset, and one finding sync pass runs at once. `ReviewSyncRetryDto { reset, handled }`. A reply that posted before is not posted again (the failed operation and the reply receipt say so): only the resolve is retried. Refresh does not retry failed syncs. Why a sync failed is on every finding and response in `GET /api/review-runs/{id}/findings` as `syncIssue` (`operation`: `reply` (nothing posted) or `resolve` (the reply posted, the thread was not resolved), `kind`: the code host's failure kind or `NoAccess` (a resolve skipped because the reviewer account has read access, #356), `message`, `attempts`, `attemptedAt`, `nextAttemptAt`). An unavailable or rate-limited host is retried on the next pass once, then with backoff (1, 2, 4 ... minutes, at most an hour); another permanent failure is tried 3 times in all; a refusal (403) waits for a manual retry. A thread resolved on the code host (by anyone) settles a resolve-only failure. 404 for a finding or run the viewer cannot see. BYOA `reviews.write`. |
| GET | `/api/review-queue` | Optional query `scope` (`Mine`, `Teams`, `MyPrs`, `All`, default `All`; GitHub #288: `MyPrs` is the viewer's own PRs, which `Mine` and `Teams` leave out), `login` (for `Mine`) and `q` (GitHub #280: a review list query, `docs/features/012-review-engine/queue-filters.md`) | `{ items: QueueItemDto[], total }` with gate, run and SLA information. A `q` that does not read is a 400 `invalid_query`. GitHub #281: each item's run carries `sections`, the keys of the viewer's sections whose query matches it. |
| GET | `/api/review-queue-filters` | | GitHub #280: `{ filters, saved, on, qualifiers }`: the named filter chips for the viewer (instance, then their org and team layers), their own saved filters, their toggles and the query qualifiers. |
| PUT | `/api/review-queue-filters` | `{ saved?: [{ name, query, default? }], on?: { name: bool } }` | GitHub #280: keeps the viewer's own filters and chip toggles; 400 `invalid_query` for a filter that would not work. |
| GET | `/api/review-queue-sections` | | GitHub #281: `{ sections, state }`: the viewer's queue and runs list sections in order (built-in, instance, their org and team layers, their own) and their fold and hide choices. `docs/features/012-review-engine/queue-sections.md`. |
| PUT | `/api/review-queue-sections` | `{ personal?: [{ name, query, order?, repeat? }], state?: { key: { collapsed?, hidden? } } }` | GitHub #281: keeps the viewer's own sections and choices; 400 `invalid_query` for a section that would not work. |
| GET | `/api/review-chasers/preview` | Query `team` or `login` | GitHub #284: the review chaser's digest as it would go out now (text, items, link, where it goes, why it would not be sent), not sent. `docs/features/012-review-engine/chasers.md`. |
| GET | `/api/review-stats-digests/preview` | Query `team` or `login`, `period` (`daily`/`weekly`) | GitHub #298: the stats digest that would go out at its next time (the exact text, the numbers, where it goes, why it would not be sent), not sent. `docs/features/012-review-engine/stats-digests.md`. |
| POST | `/api/review-gates/{id}/assign` | Optional body `{ login? }`. Omit login to pick at random from the user code owners and each owner team's members (an `@org/team` listed by the code host when it can, else that team's `Review:Viewers`), never the author or anyone who passed; 409 `review_no_eligible_reviewer` when nobody remains. | Updated `ReviewGateDto` |
| POST | `/api/review-gates/{id}/pass` | `{ reason }` | Updated `ReviewGateDto` after returning the gate to the queue |
| POST | `/api/review-gates/{id}/nudge` | (none) | GitHub #288: the author's nudge to the assignee (linked chat) or the gate team's chaser channel; `{ gateId, to, sentTo, at, nextAt, text }`, one per gate per 30 minutes |
| POST | `/api/review-gates/{id}/undo` | (none) | GitHub #370: takes back an approval (`canUndo` on the gate) until the PR is merged. The gate opens again in the same round, `antiphon/approval` goes back to pending, the bot's approving review is dismissed and the PR is told. 409 `review_gate_cannot_undo` once it merged, a round started or the head moved. | Updated `ReviewRunDetailDto` |
| POST | `/api/review-gates/{id}/decision` | `{ decision, steerPrompt? }`. Use one of the gate's `allowedDecisions`. | Updated `ReviewRunDetailDto` |
| GET | `/api/asks` | `?state=open` (default) `\| history \| all \| answered \| expired \| cancelled`, `?limit=` (50, at most 200) | GitHub #183. The signed-in person's asks (they are a recipient), newest change first, without threads: `AskDto[]` (`id`, `version`, `kind` `review-gate`/`card-question`/`agent-question`, `subject { kind, id, link }`, `title`, `body` markdown, `actions[] { id, label, command, style, needsReason, confirm, answers, uiOnly, description }`, `allowsPrompt`, `recipients[] { login, reason }`, `state`, `answeredBy`, `answeredAt`, `answerActionId`, `answerText`, `expiresAt`, `escalation`, `deferredUntil`, `closedReason`, `canAct`). A review gate opens an ask (the sweep, every `Asks:SweepSeconds`) for its assignee, else its code owners and owner-team members (`Review:Viewers`), else the person who started the run; never the PR author. BYOA `cards.read`. |
| GET | `/api/asks/{id}` | | GitHub #183. One `AskDto` with its `thread[] { seq, at, author, channel, kind (action, refusal, prompt, reply, note, reminder), text, actionId, pending }`; 404 unless the viewer is a recipient or opened it. |
| POST | `/api/asks/{id}/act` | `AskActRequest { text?, actionId?, reason?, version?, channel? }`: a command as typed (`/accept`, `/reject <reason>`, `/explain`, `/defer 2h`, `/help`, an option such as `/a` or `/answer q2 B`) or free text (a prompt), or a button's `actionId` with its `reason` | GitHub #183. `AskActResultDto { applied, reply, ask }`. An answer is applied through the subject's own service with the API's checks, as the viewer: a review gate's `/accept` is `Approve` and `/reject` is `Close` with the reason (`POST /api/review-gates/{id}/decision`; a BYOA key also needs `reviews.approve`); a card question's option is the person's grill answer; a review finding's `/fixed`, `/wontfix <reason>` and `/dispute <reason>` are the PR author's finding response, and its `/fix [note]` (GitHub #236) is `POST /api/review-runs/{id}/fix` for that finding as the viewer (BYOA `agents.write`) (`POST /api/review-findings/{id}/responses`: Fixed; `/wontfix` is Dismiss, by design, with the reason, and only the PR author may use it (403 `ask_wontfix_not_author` for anyone else); `/dispute` is Dispute with the reason, which a reviewer settles; a BYOA key also needs `reviews.write`), with a learn signal (classifier `ask`). `/explain` and free text go to the subject's agent (a gate: the `Asks:ExplainChain` completion chain; a card: the card's agent session; an agent's question: the asking session) and the reply lands in the thread. 403 `ask_not_recipient` (says who can act) for someone not asked, or the subject's refusal (`review_gate_not_decider`, ...); 409 `ask_already_answered` "Already answered by X at T."; 400 `ask_command_unknown` (lists the actions); 409 `ask_version_stale` when the action is no longer offered. Refusals are recorded in the thread; nothing else changes. BYOA `cards.write`. |
| POST | `/api/asks/{id}/reply` | `{ text }` | GitHub #183. An agent's answer to a prompt, into the thread (author kept); 409 `ask_no_prompt` when nothing was asked. Returns the `AskDto`. BYOA `cards.write`. |
| POST | `/api/asks` | `CreateAskRequest { title, recipients[], body?, options?[] { id, label }, allowsPrompt?, replySessionId?, expiresInMinutes?, link? }` | GitHub #183. An agent asks people a question (kind `agent-question`): each option is an action `/<id>` (none: `/answer <text>`); the answer and any prompt go to `replySessionId` through the session queue. 201 `AskDto`. BYOA `cards.write`. |
| GET | `/api/asks/links` | Optional `?all=true` (also revoked links) | GitHub #183 phase 2. The viewer's linked chat accounts: `ChatLinkDto[] { id, provider, workspace, providerUserId, displayName, conversationId, enabled, createdAt, revokedAt, revokedBy }`. `enabled` is whether asks are delivered to that account. BYOA `cards.read`. |
| POST | `/api/asks/links/code` | | GitHub #183 phase 2. A one-time link code for the viewer: `ChatLinkCodeDto { code, expiresAt, instructions }`. The person sends `/link <code>` to the bot from the Slack or Telegram account, through a trusted gateway (`Asks:Chat:Gateways`), and the account is linked to their login; asks of the chat kinds (`Asks:Chat:Kinds`) then reach it with their actions, and actions from it act as the login. The code is 8 characters, kept only as a SHA-256, single use, and lives `Asks:Chat:LinkCodeMinutes` (10). Not open to BYOA keys. |
| POST | `/api/asks/links` | `{ provider, workspace?, providerUserId, conversationId, gatewayId, login, displayName? }` | GitHub #225. An instance administrator (instance-wide review access, on `Review:WorkflowEditors` when that list is set, not a BYOA key) links a chat account to `login` without `/link`, for a host where nobody can message the bot (the chat app may not read direct messages). `conversationId` is where the asks go; `gatewayId` must be in `Asks:Chat:Gateways`. Any active link of the same account is revoked (by the administrator). Recorded like a `/link` link: an inbound receipt with outcome `admin-link` and a log line naming the administrator; the login's open asks are routed to it at once. 201 `ChatLinkDto`; 403 `ask_link_admin_required`; 409 `ask_chat_disabled`; 422 for a missing field or an untrusted gateway. |
| PUT | `/api/asks/links/{id}` | `{ enabled }` | GitHub #183 phase 2. Pauses or resumes delivery of asks to that linked account (the viewer's own links only; 404 otherwise). Returns the `ChatLinkDto`. BYOA `cards.write`. |
| DELETE | `/api/asks/links/{id}` | | GitHub #183 phase 2. Revokes the viewer's linked account (kept as the record, with `revokedAt` and `revokedBy`); 204, or 404 for a link that is not the viewer's or already revoked. BYOA `cards.write`. |
| GET | `/api/asks/preferences` | | GitHub #183 phase 3. The viewer's ask preferences: `AskPreferencesDto { findingAsks, findingMinSeverity, findingMaxPerRound, quietHours, timeZone, digestMinutes, lastDigestAt, immediateKinds }`. `findingAsks` (default true): posted findings on the viewer's pull requests at or above `findingMinSeverity` reach them as `review-finding` asks (`/fixed`, `/wontfix <reason>`, `/dispute <reason>`, `/explain`), at most `findingMaxPerRound` per pull request and round; only with a linked chat account. The grill's Q5: `findingMinSeverity` and `findingMaxPerRound` are the values in effect (the person's own `ownFindingMinSeverity`/`ownFindingMaxPerRound`, else `Asks:Findings:MinSeverity` (Minor) and `MaxPerPullRequestRound` (3), given as `defaultFindingMinSeverity`/`defaultFindingMaxPerRound`); `findingDelivery` is `each` (one message per finding) or `digest` (listed in a digest only). BYOA `cards.read`. |
| PUT | `/api/asks/preferences` | `UpdateAskPreferencesRequest { findingAsks?, quietHours?, timeZone?, digestMinutes?, findingDelivery?, findingMaxPerRound?, findingMinSeverity?, chasers? }` | GitHub #183 phases 3 and 4 and the grill's Q5. Changes the viewer's own preferences; a null field keeps its value. GitHub #284: `chasers: false` opts out of the personal review chaser (the scheduled list of their PRs that wait on them); the `AskPreferencesDto` carries `chasers` too. `findingAsks: false` opts out of findings sent to PR authors. `findingDelivery` is `each` or `digest`; `findingMaxPerRound` is 1 to 50 (0 back to the default); `findingMinSeverity` is `Nit`, `Minor`, `Major` or `Blocker` (empty back to the default). `quietHours` is `HH:mm-HH:mm` in `timeZone` (an IANA name; UTC by default), and an empty string clears it. `digestMinutes` runs from 0 (at once) to 10080. During quiet hours, or within `digestMinutes` of the last digest, low-urgency asks (kinds not in `Asks:Digest:ImmediateKinds`, which are `review-gate` and `agent-question`) wait. They then go to chat with one digest message. A bad value is a 422 (validation). Returns the `AskPreferencesDto`. BYOA `cards.write`. |
| POST | `/api/asks/smoke-test` | `AskSmokeTestRequest { waitSeconds? }` (default 20, at most 120) | GitHub #183 grill Q8. Sends a test ask (kind `agent-question`, expires in 30 minutes) to the viewer's linked chat accounts through the configured gateway and reports each hop: `AskSmokeTestDto { ok, askId, hops[] { name, ok, detail } }` with hops `settings` (the asks self-check), `link`, `gateway` (trusted, signed), `open`, `outbound` (produced to `channels.outbound`), `receipt` (the gateway's delivery receipt within `waitSeconds`) and `inbound` (manual: press the test message's button). `scripts/antiphon asks smoke-test`; docs/messaging/slack-setup.md. Not open to BYOA keys. |
| GET | `/api/review-me` | Optional `X-Review-Viewer` header in `None` mode when `Review:AllowViewerHeader` is enabled | `ReviewViewerDto` (`{ login, displayName, teams, maySaveInstanceWorkflow, identity, loginSource, traceViewerUrl? }`; `identity` is the name before mapping and `loginSource` is the step that produced `login`: `user`, `override`, `resolver`, `rule`, `identity`, `code-host sign-in`, or `byoa key`; `traceViewerUrl` is the `Review:Trace:ViewerUrl` template, GitHub #124) |
| GET | `/api/me/identities` | | The signed-in viewer's own saved code-host logins: `{ identity, canEdit, items: [{ host, login, updatedAt }] }`. `canEdit` is true for sources `user`, `override`, `resolver`, `rule` and `identity`. GitHub sign-in and a BYOA key get `canEdit` false and empty `items`. `Cache-Control: no-store`. Not open to BYOA keys. |
| PUT | `/api/me/identities` | `{ host?, login?, identity }` | Saves or clears this viewer's login. CARD-2933: `identity` is the identity the editor showed, required for saving and clearing wherever the viewer can edit (400 `identity_required` when missing or blank); another signed-in identity is 409 `identity_changed` and nothing is stored or cleared. An omitted host is `Review:Identity:DefaultHost`; only `github` is accepted (400 `identity_host_unsupported` otherwise). `login` is 1 to 39 letters, digits or single hyphens (400 `identity_login_invalid`); null, missing or whitespace clears the row. GitHub sign-in is 409 `identity_login_from_code_host`. A BYOA key, and any other source that cannot edit, is 403 `identity_login_not_for_byoa`. Returns the same document as GET. Body limit 4 KB. `Cache-Control: no-store`. Not open to BYOA keys. |
| GET | `/api/review-workflows/default` | | Default `WorkflowGraphDto` |
| GET | `/api/review-workflows/steps` | | `WorkflowStepCatalogueDto` (`{ steps, gateDecisions, waitEvents }`): the registered steps for the workflow editor |
| GET | `/api/review-workflows/revisions/{id}` | Workflow revision GUID | Saved `WorkflowGraphDto` |
| POST | `/api/review-workflows/revisions` | `SaveWorkflowRevisionRequest` (`{ scope: Instance \| Repository \| NextRound, repositoryKey?, runId?, name, note, graph, baseRevisionId?, force? }`) | 201 `WorkflowRevisionSummaryDto`; 422 `{ error: 'workflow_invalid', validation }` when the graph is refused (nothing stored); 403 `review_workflow_editor_not_allowed` for an `Instance` save by a login off a non-empty `Review:WorkflowEditors`; 409 `workflow_save_conflict` when `baseRevisionId` is no longer the scope's newest and `force` is not set. GH-62 S4: `scope: NextRound` with `runId` saves a revision for that run's next round only (`repositoryKey` and `baseRevisionId` are not used; the repository is the run's). The run detail shows it as `pendingWorkflowRevisionId`, and it becomes the run's pinned revision when the next round starts (a push, or a requested round through `/rounds`): the walk then reloads the graph from `intake`. A same-round iteration keeps its graph, including the Refresh `recheck` that retries a failed run with an unchanged head; the revision stays pending. New runs never use it. 422 when `runId` is missing, 404 for a run outside the viewer's scope, 403 `review_workflow_repo_scope` or `review_workflow_instance_scope` when the run's repository (or, without a repository identity, the instance) is outside the session's grants, 409 `review_run_finished` for a merged or closed run. GitHub #179: a `Repository` or `NextRound` save that drops a node a guard locks (`Review:Layers:Guards:LockNodes`, the org bundle's `lockNodes`) is 400 `review_guard_rejected`. |
| GET | `/api/review-workflows/revisions` | Query `scope` (`Instance` or `Repository`), `repositoryKey`, `page`, `pageSize` | `{ items: WorkflowRevisionSummaryDto[], total }`, newest first |
| POST | `/api/review-workflows/validate` | `WorkflowGraphDto` | `WorkflowValidationDto` (`{ valid, diagnostics }`) |
| GET | `/api/review-polling` | | `ReviewPollingDto` with settings, running state and last pass |
| POST | `/api/review-polling/poll` | No body | `ReviewPollingDto` after an on-demand pass. Per-repo failures appear in `lastPass.repos[].error`. |
| GET | `/api/review-auth/status` | | `{ mode, signedIn, login, displayName, gatewayMode }`. Mode is `None`, `GitHub` or `Oidc`. `gatewayMode` is the resolved `Byoa:Gateway:Mode` (`direct`, `sign-in` or `header-identity`). GitHub #223: `header-identity` tells the UI that a non-JSON 401 is an expired gateway session. |
| GET | `/api/review-auth/login` | Optional query `returnUrl` (local path) | 302 to GitHub, or to the OIDC provider in `Oidc` mode, with a 10-minute sign-in state cookie. 404 in `None` mode. |
| GET | `/api/review-auth/callback` | OAuth query `code` and `state` with the sign-in state cookie, or `error` on cancellation | Sets the session cookie and redirects to the return path (302). HTML error page on failure. |
| POST | `/api/review-auth/logout` | No body | Clears the session cookie and returns an HTML signed-out page |

**GH-56 integration note.** Fold the GH-56 list, intake, detail, refresh and rounds entries into
the five matching rows of this table. Fill in the single close row in each API map. When GH-56
lands, remove the pending markers from both maps, the temporary allowance in the route guard and
this note. [GH-56](https://github.com/michal-ciechan/Antiphon/issues/56)

### Review surface

`ReviewEndpoints.cs` — the agent Files review UI: workspace file listing (git ∪ agent activity),
content/diff reads, viewed/reviewed marks, and inline comment threads with agent dispatch.

```
GET    /api/agents/{agentId}/files  |  /files/commits  |  /files/tree  |  /files/content  |  /files/diff
POST   /api/agents/{agentId}/files/ignore/preview  |  /files/ignore  |  /files/review
GET    /api/agents/{agentId}/review/sections   POST …/review/sections   POST …/review/checkpoint
GET    /api/agents/{agentId}/review/threads    POST …/review/threads
POST   /api/review/threads/{threadId}/comments | /dispatch | /resolve
```

### Review engine workflow

The default graph, stored revisions, validation and the effective workflow policy are in the review
engine table above.

The [review engine API contract](features/012-review-engine/api.md) defines validation diagnostics
and policy fields.

### BYOA (bring your own agent)

`ByoaEndpoints.cs` (GitHub #113). Personal keys, the scope catalogue, how an agent authenticates here,
the caller's own key, a review run's BYOA activity, and the per-area guides. DTOs are in
`server/Application/Dtos/ByoaDtos.cs`; the full contract is the
[BYOA API](features/014-byoa/api.md). The `/api/byoa/keys` routes act for the signed-in viewer only and
refuse a key-authenticated caller (403 `byoa_route_not_allowed`).

| Method | Route | Request | Response |
|---|---|---|---|
| GET | `/api/byoa` | `?q=` (optional words) | `ByoaIndexDto`: the key header, the environment variable, and one entry per guide; with `?q=` (GitHub #133), `hits`: the guide actions (action, request, scope) matching every word |
| GET | `/api/byoa/guides/{area}` | `?baseUrl=` (optional, absolute http(s)) | `text/markdown`: the guide with `{{BASE_URL}}` filled |
| GET | `/api/byoa/scopes` | — | `ByoaScopeDto[]`: each scope, its area and the routes it opens |
| GET | `/api/byoa/auth` | — | `ByoaAuthModeDto`: `direct`, `sign-in` or `header-identity`, whether keys reach the app, the device-flow command |
| POST | `/api/byoa/gateway-token` | `CreateByoaGatewayCredentialRequest` (`access`: `read` or `change`) | `ByoaGatewayCredentialDto`: GitHub #208, the drawer's opt-in short-lived credential behind a gateway that does not pass keys (token command, RFC 8693 exchange, or the forwarded token when allowed); `Cache-Control: no-store`; never logged; refused to a key |
| GET | `/api/byoa/me` | — | `ByoaWhoAmIDto`: the viewer, and the key's id, name, scopes, expiry and limit when the caller used one |
| GET | `/api/byoa/activity` | `?reviewRunId=` (required), `?limit=` | `ByoaKeyRequestDto[]`: requests made with keys against that run, newest first; the run must be readable |
| GET | `/api/byoa/keys` | — | `ByoaKeyDto[]`: the viewer's keys (never the key or its hash) |
| POST | `/api/byoa/keys` | `CreateByoaKeyRequest` | 201 `ByoaKeyCreatedDto`: the key, shown this once (`Cache-Control: no-store`) |
| POST | `/api/byoa/keys/{id}/revoke` | — | `ByoaKeyDto` |
| GET | `/api/byoa/keys/{id}/requests` | `?limit=` (1-500, default 100) | `ByoaKeyRequestDto[]`: that key's requests, newest first |
| GET | `/byoa/{area}.md` | — | `text/markdown`: the same guide outside `/api`, for agents (`index`, `reviews`, `cards-and-agents`, `experiments`; GitHub #241: also each configuration guide, `get-started`, `add-a-repo`, `flows`, `screens`, `after-merge`, `teams-and-people`, `notifications`, `agents-and-runners`, also at `/api/byoa/guides/{id}`) |

### Issue-tracker sync

`TrackerSyncEndpoints.cs` — see [workflow-tracker-block.md](workflow-tracker-block.md).

```
POST   /api/boards/{id}/tracker/sync         bidirectional push for one board
POST   /api/tracker-sync/run                 (root route) every activated board
```

Reads happen on the orchestrator tick (`Orchestrator:TrackerSyncIntervalMinutes`, default 30).
**Writes never run from the tick** — only from these two routes, the board's "Sync tracker now"
button, `scripts/antiphon github-sync`, or the Windmill job (it starts the launcher `scripts/github-sync.ps1`).

### Everything else

```
GET    /api/attention                        the one "what needs a human" projection — fleet-global across every board; there is no board filter. Optional `?minSeverity=` (CARD-1085) is omitted for the previous unfiltered feed. The names Info, Warning, Error, and Critical match case-insensitively and drop rows below that floor. Empty, whitespace, numeric, and unknown values are 400 application/problem+json (title Bad Request, code bad_request). `kindCounts` is the unfiltered count per kind.
GET    /api/plans  |  /api/plans/content     read-only projection over plan markdown in the repo (git is the store; there is no write path and there will not be one)
GET    /api/audit  |  /cost-summary  |  /cost-ledger  |  /conversation    DELETE /api/audit/archive
GET    /api/github/status  |  /repos  |  /repos/{owner}/{repo}/branches   POST /api/github/repos/refresh
GET    /api/filesystem/browse  |  /workspaces  |  /worktrees              ⚠ enumerates host directories
GET/POST/PUT/DELETE /api/settings/templates | /template-groups | /providers
GET    /api/settings/templates/{id}/stages
POST   /api/settings/providers/{id}/test
GET/POST /api/settings/providers/{id}/model-routing   PUT|DELETE /api/settings/model-routing/{routingId}
GET    /api/settings/catalog                 GitHub #264: every configuration key with its value, source, live or restart-only, pending restart and database override; secrets carry no value; operators only
PUT    /api/settings/overrides               {key, value, reason, scope}: store a database override and apply it now (scope server, runner:* or runner:<id>; runners are pushed at once); refuses secrets, bootstrap keys, another spelling or another kind of value (400); or {overrides: [{key, value}], reason, scope} (CARD-2543 batch, at most 100 keys, a null value clears): validated once with every key applied and stored in one transaction, for a list row whose fields are only valid together; answers the entries in order (server) or the runner view; 404 when it changes nothing
DELETE /api/settings/overrides?key=&scope=&reason=  clear an override (404 when there is none)
GET    /api/settings/overrides/history?key=&scope=  the key's revisions, newest first: value, cleared, who, when, why
GET    /api/settings/runners                 GitHub #264: runner-scope overrides and, per runner, what it applied, refused and needs a restart for
GET    /api/store/stats                      GitHub #323: the on-disk store: root, bytes, cap, last sweep; per namespace entries, bytes, hits, misses, hit rate, evictions, archived, unread deleted, fetch time saved
DELETE /api/store/{ns}?key=|prefix=          GitHub #323: operators only; one key, every key under a prefix, or (neither) the whole namespace; returns {namespace, deleted}
GET    /health                               liveness + PostgreSQL
GET    /health/live                          GitHub #330: liveness only, no checks (no database connection); "Healthy"
GET    /metrics                              Prometheus scrape of the server's meters (GitHub #203; Observability:Metrics:Prometheus:Enabled, default true)
GET    /api/diagnostics/startup              bounded live startup timings, run identity and build SHA (CARD-1564)
GET    /api/version                          build-time git SHA (CARD-0179) plus `capabilities` (CARD-0495 `land-v2`); /health stays the literal Healthy body
POST   /api/diagnostics/bundle               Report-bug zip (application/zip); best-effort members + errors.txt
GET    /api/diagnostics/session-state        CARD-0701 process/cache counters, live/unknown counts, sanitized pool flags (no transcript text)
GET    /api/diagnostics/db-rate              CARD-1987 query rate, gaps, call sites, transaction rates (minutes 1-1440, default 60)
POST   /api/operator/dashboard-sessions      one-time Hangfire dashboard login link; needs X-Antiphon-Operator-Token (CARD-0658)
GET    /api/operator/dashboard-login?nonce=  redeems the link once; sets the /hangfire session cookie, 302 to /hangfire
POST   /api/operator/always-on/recover       GitHub #188: resume every AlwaysOn Herdr seat with its prior session, hold NativeSessionMissing seats, report per seat; body `{dryRun, resetHerdrFailureHold}` (defaults false, true); needs X-Antiphon-Operator-Token; no BYOA scope (see herdr-sessions.md)
GET    /api/operator/task-retention/archives          CARD-2896: archives of deleted task trees, newest first; `?root=<task id>&limit=` (default 100); ids, times, counts, never row content; needs X-Antiphon-Operator-Token
POST   /api/operator/task-retention/restore           CARD-2896: put a tree back from its archive; body `{rootTaskId, archiveId?, dryRun, again, restoredBy?}` (dryRun defaults true); answers status, steps, droppedColumns, addedColumns, adjustments (see task-retention.md); needs X-Antiphon-Operator-Token
POST   /api/operator/task-retention/archives/prune    CARD-2896: archives past Retention:TaskRetentionArchiveDays; body `{execute}` (default false lists only; refused while the mode is Off), at most 1,000 per call; needs X-Antiphon-Operator-Token
```

`CardPublicationReview` (71) is a Warning keyed by `card-publication:{cardId:D}` with only
`OpenCard`. Its headline is **Consider Done**, **Hold** or **Publication unconfirmed**.
The evidence explains why. Published work in InProgress always stays on hold.
The board GET returns the Review subset as an array of `boardId`, `cardId`, `identifier`,
`status`, `disposition`, `reason` and `operations`. Each operation has `taskId`, `role`,
`sourceSha` (original C), `operationId` (O), `verifiedSha` (published L), `confirmedAt`,
`cleanup` and nullable `reviewEvidenceId`. Only confirmed origin/master operations qualify.
Neither read changes a card or asserts current ancestry, activation or verification success.

`GET /api/attention` includes `CardNeedsDecision` rows for cards currently in the Needs decision
state. Each row carries the card and board IDs, the move/reopen reason as its evidence, and the
`OpenCard` action. The dedicated human-decision surface is
`/orchestrator?tab=decisions`; it uses this same feed rather than a second decisions endpoint.

`AttentionKind.ImportedIssueNeedsReview = 28` (CARD-0327; appended, not renumbered — `27` is
`LivenessProbeFailed`) is a `Warning`, not a decision, so it does not count toward
`AttentionSummaryDto`'s decision total. One row per card with `needsHumanReview == true`: `Title`
is `CARD-nnnn — title`, `Headline` is `Raised on GitHub by <author> (not an operator) — nobody has
rated it.`, `Evidence` carries the issue key/URL, the first line of the body, and the ready-to-paste
`scripts/antiphon delegate` triage command (see [workflow-tracker-block.md](workflow-tracker-block.md)), and
`Actions` is `[OpenCard]`.

`AttentionKind.TrackerPushRefused = 78` (CARD-2879) is a `Warning`: GitHub refuses to close or reopen the
issue of a card, so both differ. One row per card, `ConditionKey` `tracker-push-refused:{cardId}`,
`SinceUtc` the first refusal, `Evidence` the reason: `not signed in` (401), `no permission` (403),
`not found` (404), `no longer there` (410) or `not valid` (422). `Actions` is `[PushAgain, OpenCard]`;
`PushAgain` is `POST /api/boards/{boardId}/tracker/sync`, whose result names the cards refused in that run
in `boards[].refused` (`cardId`, `reason`). See [workflow-tracker-block.md](workflow-tracker-block.md).

`AttentionKind.CommitRecoveryPending = 41` (CARD-0547; appended after 40, not renumbered) is an
`Error` row for a Dispatched/Working task whose oldest unresolved commit-recovery obligation is
older than two minutes: settlement made a gated commit but could not save its record, and the
overdue watchdog and dead-session reconciler hold the task for the re-hand. It is evaluated before
`DeadSession`. `SinceUtc` is the obligation start; `Evidence` (not excerpted) lists the obligation
id, the settlement digest, the `git log --all --reflog` recipe, the hold expiry and the
`/retry {"abandonCommitRecovery":true}` request; `Actions` is `[OpenDrawer, Cancel]`.

## 3. Real-time (SignalR)

Hub: `/hubs/antiphon` (`AntiphonHub`). Client-callable methods: `JoinGroup`, `LeaveGroup`,
`JoinCard`, `LeaveCard`, `SendAsync`, `DelegateCard`.

Groups are how you scope a subscription. The two naming schemes in use:

| Group | Carries |
|---|---|
| `session-{sessionId}` | `AgentTextDelta`, `AgentToolCall`, `AgentToolResult`, `AgentActivityUpdate`, `AgentPromptReceived`, `UserPromptSent`, `SessionStarted`, `SessionExited`, `SessionResumed`, `SessionAdopted`, `SessionTranscript`, `SessionQueueChanged` |
| `workflow-{workflowId}` | `WorkflowStatusChanged`, `WorkflowCompleted`, `StageStarted`, `StageCompleted`, `GateReady`, `GateActioned`, `GateApproved`, `GateRejected`, `CascadeTriggered`, `CascadeCompleted` |

Broadcast to everyone (no group): `AgentChanged`, `AgentTaskChanged`, `BoardChanged`,
`CardChanged`, `ChannelChanged`, `OrchestratorTick`, `RunAttemptChanged`, `ReviewThreadChanged`,
`SessionFinished`.

The client's event → query-invalidation mapping is in
[project-context.md](project-context.md#signalr---query-invalidation-mapping); the authority for
the event names is the `IEventBus` call sites in `server/Application/Services/`.

## 4. The session-runner's own API (internal)

The session-runner is a **separate process** on `http://localhost:17204` with its own small HTTP
surface. The server is its only client; nothing external should call it, and it is documented here
so nobody mistakes it for the public API.

```
GET  /capabilities        pty backend decision, transcript formats, runner build, session backends
GET  /sessions  |  /sessions/{id}
POST /sessions            RunnerLaunchRequest
GET  /sessions/{id}/buffer | /snapshot | /transcript
POST /sessions/{id}/input | /clear-live-buffer | /resize | /kill
POST /sessions/kill-all   scorched earth
POST /sessions/{id}/absence-evidence/prepare   signed; records a fresh, never-used id (CARD-1153)
POST /sessions/{id}/absence-evidence           signed never-created certificate (CARD-1153)
GET  /events              SSE
```

`GET /capabilities` is worth knowing about even from outside: it is how you check which pty backend
is configured for new sessions (`ModernConPty`, deprecated `InboxConhost`, or `UnixPty`) and
whether the runner advertises `herdr`. CARD-1022 release A appends nullable
`ptyBackendDeprecated` after the four Codex CLI observation fields: true for legacy/fallback,
false for modern/Unix, null/absent for an older peer. `ptyBackendRequested` preserves raw input;
`ptyBackendFellBack` distinguishes a missing-pair fallback from an explicit legacy request.
HTTP and phone-home project the same runtime decision. These observations are not delivery
receipts or a new admission gate. Windows defaults to modern; Unix retains Porta.

**Runner absence evidence (CARD-1153).**
POST /sessions/{id}/absence-evidence/prepare and POST /sessions/{id}/absence-evidence are runner routes without /api; ordinary session and transcript GETs still return 404 for a never-created ID.
Pinned by `RunnerAbsenceEvidenceContractTests.C1153_Real_unknown_transcript_has_a_separate_certificate`
and `RunnerAbsenceEvidenceContractTests.C1153_Http_authentication_covers_request_and_response`.
Requests and responses are HMAC-SHA256 signed with the key in
[agent-credentials.md](agent-credentials.md#runner-absence-evidence-key-card-1153). A later start
or attach of a certified id is refused with `session_identity_closed` (phone-home
`phone_home_session_identity_closed`). Phone-home carries the same operations as
`PrepareAbsenceEvidence` (38) and `CertifyAbsence` (39). The wire contract is in `AbsenceEvidenceRoutes`
and `RunnerAbsenceEvidence`, pinned by `RunnerAbsenceEvidenceContractTests`.

**CARD-0478 runtime checkpoint, not a complete deployed feature:** this branch adds
`verificationCustodyV1`, `verificationCustodyBackend` and stable `runnerStoreId` to
capabilities, plus these internal routes:

```text
GET  /sessions/{id}/executions/{executionId}/custody?acceptedStartedAt=<UTC round-trip timestamp>
POST /sessions/{id}/executions/{executionId}/seal
```

POST takes the exact `VerificationExecutionBinding` as its body and durably
closes admission for that execution; it does not kill. GET observes without
sealing a running root. The binding includes the expected capability store ID
and accepted application generation at microsecond precision. A terminal result
carries the exact UTF-8 receipt bytes (JSON encodes byte arrays as base64), after
runner acceptance. Unknown/Unsupported results confer no exit authority.
Application task creation now accepts optional `repairSourceTaskId` (full owner GUID) and
optional `sourceLandingOperationId`; task detail exposes `progressEvidence` (assessment,
reason, sources with origin/ownerTaskId/commit), `repairSourceTaskId`, `sourceLandingSha`, `verificationCleanupResidue`, the cleanup seal id,
execution revision, removal facts, and typed `verificationExecutions` with
`custodyReason` and receipt digest. The explicit
`POST /api/agent-tasks/{id}/cleanup-verification` seals a terminal sourced task and
imports all-attempt custody before guarded removal. It never kills or publishes.
See [ops-http.md](ops-http.md#post-land-verification-card-0478) for the CLI and restrictions.
The full ordinary acceptance matrix remains incomplete; do not deploy this
[checkpoint](investigations/2026-09-11-card-0478-application-custody-checkpoint.md).

## 5. Front doors you probably want instead

For the common operations, use the scripts — they handle base-URL resolution, card-id forms,
concurrency tokens and PowerShell's quoting hazards.

| Script | For |
|---|---|
| `scripts/antiphon card` | `get`, `history`, `new`, `edit`, `move`, `close`, `reopen`, `archive`, `unarchive`, `limits`. Long text via `--description-file` / `--reason-file`, never inline. |
| `scripts/antiphon schedule` | `list`, `get`, `preview`, `new`, `enable`, `disable`, `remove`, `fire`. Long text via `--prompt-file`. Prints preview before create. |
| `scripts/antiphon delegate` | create / `status` / `reply` / `refine` a delegated task |
| `scripts/antiphon github-sync` | a bidirectional tracker push (`--board-id`, `--notify`) |
| `scripts/antiphon checkpoint-task` | WIP-commit a stalled task's work without killing it (`--task-id <id> [--push] [--dry-run]`) |
| `verify-dev-stack` | health check across the whole stack |

Both the card command and `scripts/antiphon delegate` read `ANTIPHON_API`, defaulting to
`http://localhost:17202`. Inside a running agent session, `ANTIPHON_API` is already set.

## 6. Why there is no OpenAPI document (yet)

There is no Swagger/OpenAPI generation wired up: `server/Program.cs` has no `AddOpenApi()`,
`MapOpenApi()`, or Swashbuckle. This was reviewed on CARD-0172 and **hand-written documentation was
chosen over generating a spec**, for a specific reason rather than inertia:

Every endpoint returns an **untyped `IResult`** (`Results.Ok(await service.…())`) and not one
carries a `Produces<T>()` annotation. .NET's OpenAPI generator can infer *paths, methods and
request bodies* from that, but **no response schemas at all**. The document it produced today would
be authoritative-looking and half-empty — which is worse than a page that states its own limits and
names the DTO files.

Every group already carries `.WithTags(...)`, so the groundwork exists. Making generation genuinely
worth it is a real piece of work, not two lines:

1. add `Microsoft.AspNetCore.OpenApi`, `AddOpenApi()` / `MapOpenApi()`;
2. annotate the endpoints with `Produces<T>` / `TypedResults` so response schemas exist;
3. decide whether an unauthenticated schema endpoint should be exposed at all, given §0.

If you want that, file it as a card. Until then this page plus `server/Application/Dtos/` is the
reference.

## See also

- [agent-kinds.md](agent-kinds.md) · [agent-credentials.md](agent-credentials.md) ·
  [herdr-sessions.md](herdr-sessions.md)
- [messaging/build-your-own-gateway.md](messaging/build-your-own-gateway.md) — the Kafka side,
  which is a contract rather than an HTTP API.
- [orchestration-loop.md](orchestration-loop.md) — what to call, in what order, to get work done.
- [project-context.md](project-context.md) — API naming conventions and layer boundaries.

## Card-file publication (CARD-0408)

[Card-file privacy](card-file-privacy.md) owns opt-in settings/status/sync, the
explicit private-notes boundary, private snapshots, revocation and cleanup.
Boards default off and Unknown repository visibility blocks publication. Private
notes do not appear in ordinary DTOs or generated markdown. Outcome and archive
reasons remain public fields on eligible cards. Cleanup pending is independent of
card/session state; disabling the feature freezes existing exports.

## Standing conversation recovery (CARD-0466)

`GET /api/agents/{id}/sessions?take=25&before={session-guid}` returns owned metadata history
with `items` and `nextBefore`. Start appends mutually exclusive `resumeSessionId`,
`retryContinuity` and existing `fresh`; POST acceptance means queued. Optional `acceptUnverifiedRunner` (also on the
Herdr attach body) accepts an old process that its runner cannot confirm gone (CARD-2787); it requires
`X-Antiphon-Operator-Token`, otherwise 403 `operator_token_required`. See
[the operator flow](ops-http.md) for strict ownership, refusals and safe queued input.
CARD-2685: a manual `{}` or `{"fresh":true}` on a `NativeSessionMissing` hold of the current
conversation is accepted and opens a new conversation on the same agent. Only that response sets the
optional `startNotice` on the returned agent detail (null otherwise): new and old ids, the reason, the
moved count and the left-behind unconfirmed ids.

### CARD-0680 additive runner input metadata

`GET /sessions/{id}/snapshot` includes optional `dialog` on runners advertising
`claudeDialogGuardV1`. `POST /sessions/{id}/conditional-input` adds
`requireClaudeDialogClear`, `expectedInputRevision`, `expectedRuntimeEpoch` and a
finite internal `dialogIntent`. HTTP and phone-home carry identical fields.
Ordinary automation uses the default intent; named startup/negative/RC intents
accept only their exact current layout and permitted key. The existing explicit
interactive input route is separate. Missing capability/metadata refuses guarded
writes. Runtime and server activation must both precede use; a land alone does
not activate the guard. Native Windows and Unix watchdog qualification is separate.

### Host load history and shadow advice (CARD-1514 S1)

```text
GET /api/hosts/{hostId}/load                       ?projectId=<guid>&role=<AgentTaskRole>
GET /api/hosts/{hostId}/load/history               ?from=<ISO8601>&to=<ISO8601>&resolution=raw|hour&limit=720&cursor=<opaque>
GET /api/agent-tasks/{id:guid}/load                ?attempt=<positive integer>
```

`HostLoadCurrentDto`, `HostLoadHistoryDto` and `HostLoadTaskDto` in
`server/Application/Dtos/HostLoadDtos.cs` own these additive schemas. The task
route reuses the existing task-status polling caller policy. Invalid history
queries/cursors return typed 400; unknown hosts/tasks return 404. Raw windows are
bounded to seven days, hourly to 90 days, pages to 2,000 records. Cursor membership
excludes rows whose transaction had not committed when the first page was read.
The physical binding is part of cursor identity. Missing history is incomplete,
not an invented empty success. Task windows retain event/sample identities and
explicit boundary age, per-metric coverage and ambient attribution.

Current advice uses the maximum of latest, 15-second average and 60-second average
CPU. Load average and process CPU are separate diagnostics. Startup debt and the
independent known host/seat/project/stage bounds clamp **additional** tasks; an
unknown required input produces zero advice with reasons. Responses expose
provisional 85% command and 75% dispatch thresholds and `shadow: true`. Nullable
`load` additions on runner/pipeline status do not alter admission decisions.

The runner separately serves `GET /host-stats/history?after=<committed cursor>&limit=120`
and phone-home `HostLoadHistory` operation 50 with `hostLoadHistoryV1` capability.
The shared build-slot authority serves read-only `GET /build-slots/host-load`;
its existing acquire/release/renew/list routes retain their behavior. Configuration
and script usage are in [the operator HTTP guide](ops-http.md#host-load-telemetry-card-1514-s1).
