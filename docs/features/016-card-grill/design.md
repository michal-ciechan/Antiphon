# 016: Grilling questionnaires on cards (grill-with-ui hosted by Antiphon)

GitHub #182. An agent interviews the people involved in a card through a web page instead of a terminal. Starting a grill
gives a link to a page of questions with options; each person's answers are kept on the card; every question has its own
thread; questions branch on earlier answers; settled answers become the card's Decisions section and, midway or at the end,
the agent proposes changes to the card's requirements and plan as a diff the owner accepts (a card revision). Underneath is
an agent UI surface: agents hand back a page (question schema, markdown or HTML) that Antiphon hosts sandboxed.

## Base: upstream grill-with-ui, unmodified

The skill is [jasonku09/grill-with-ui](https://github.com/jasonku09/grill-with-ui) (MIT), pinned at commit
`fc0de407ff3ca5c981304afba0ecf059ed5ce6cd`. Its files are vendored **byte-identical** (the git blob bytes, LF) under
`server/ThirdParty/grill-with-ui/`:

| File | Role |
| --- | --- |
| `page.html` | served: the question page, unmodified |
| `SKILL.md`, `visual-brief.md` | served to agents (`GET /api/card-grill/skill`): the interview method, patch rules, state and event schema, the visual brief |
| `server.mjs` | reference: the patch rules Antiphon's port (`GrillPatch`) follows |
| `markdown.mjs`, `README.md`, `LICENSE` | reference, licence |
| `pin.json` | the pin: source URL, repo, ref, commit, and every file's sha256 and git blob id |

`.gitattributes` marks the folder `-text` so a Windows checkout never converts line endings. `GrillUpstreamPinTests`
checks every file against its pinned hash, the embedded copies (Antiphon.Server.Core embeds the folder) against the files,
and that the served page is upstream's page with only the adapter script added. **Never edit these files**: every Antiphon
difference is in the adapter below, so taking an upstream change is a pin bump, not a merge of a fork.

## The adapter (everything Antiphon adds)

### Hosting

`GET /api/cards/{card}/grill/{session}/page` serves `page.html` behind Antiphon sign-in (it is under `/api`, so the sign-in
gate and BYOA scopes apply). The page fetches root-absolute paths (`/state`, `/listener`, `/send`, `/theme`) and points its
visual iframe at `/visual`. The file stays unmodified; the adapter puts **one small script right after `<head>`, before the
page's own scripts** (`GrillUpstream.RenderPage`), that maps exactly those five paths under the session's page base by
wrapping `window.fetch` and the iframe's `src` attribute. Like upstream's server, it fills in `__GRILL_THEME__`. The routes
under the base answer in upstream's shapes: `/state` (the state for this viewer), `/listener` (an agent is attached to the
card: sends are delivered; else they queue), `/send` (`{ok, seq}`, `{error}` on 400/413), `/theme`, `/visual` (sandboxed,
404 `{error:"no visual"}` until one is published). Like upstream, a POST with the opaque `Origin: null` (the sandboxed
visual) is refused with 403.

### State

The session's `state.json` is stored on the card (`CardGrillSessions.StateJson`, jsonb) and written **only through the patch
API** (`POST /api/cards/{card}/grill/{session}/patch`, `scripts/antiphon card grill patch`). `GrillPatch` ports `server.mjs`
rule for rule: `null` deletes at any level; `agent` and `visual` merge one level (`visual.thread` and `visual.queued`
append); questions by id (a known id merges one level, its thread appends; an unknown id needs a title, round and rec and
gets the defaults); terms by term; any other key replaced whole; the server stamps the times the agent leaves out; and
`validateState` / `validateAxesChange` (levels, level reasons, ratings on the grill's axes, axes stable while ratings
remain). Refusals carry upstream's message and leave the state untouched. `GrillPatchParityTests` holds the patch cases of
upstream's `test/server.test.mjs` case for case. A write is one atomic swap (an in-process lock per session plus a version
check across processes).

### Sends and delivery

A page Send (or an API answer/thread post, a settlement, a bridge message) is stored as upstream's events.jsonl line
(`CardGrillEvents`, kept as text byte for byte), each action stamped with `by`. It is delivered to the card's agent session
(its running session, the owner session first) through Antiphon's existing queue (`SessionMessageQueueService`,
wait-until-idle) as one message naming the patch route. There is no Monitor or wait loop. While no agent is attached the
sends **queue on the card** and are replayed in order with the next send, the agent's next patch (a sign of life), or
`POST .../resume`; `GET .../pending` lists every send past `agent.handled` (upstream's resume semantics).

### People

- **Answers per person** (`CardGrillAnswers`, append-only, so history is kept): every answer records who, when and a note.
  The question's own upstream `answer` is the **settled decision**: Antiphon sets it when everyone's current answers agree;
  when they differ the question is `reopened` (answer removed), flagged `disputed` on the card, and the owner (the starter,
  or `owner`) and the named `decider` get an inbox item. Either of them settles it
  (`POST .../questions/{q}/settle`), which wins until settled again.
- **Threads carry the author**: a person's thread post is appended at once as `{who:"user", text, at, by}` (so others see
  it before the agent replies) and the send's action says `recorded: true`; the agent appends only its reply.
- **People asked**: `people` limits who may open and answer (others get 404); empty means anyone signed in.
- Each viewer's page shows their own answers, so several people can answer the same question and come back later.
- Antiphon's fields in the state are additive: upstream's validator ignores them and the page renders as before. The
  `/state` a page polls adds an `antiphon` block (viewer, people, skipped, disputed, everyone's answers).

### Branching

Upstream `deps` and the frontier are used as they are. On top, a question may carry Antiphon's `showIf` (every condition
holds) and `skipIf` (any condition rules it out), each `{"q":"q2","in":["B"]}`, `{"q":"q2","notIn":["A"]}` or
`{"q":"q2","answered":true}` (or a list). Conditions read the viewer's own answer, else the settled decision. A question out
of scope for a person is **never in their page's state**; the page's `note` says which were not asked and why, and the
card's Grill tab (or `POST .../questions/{q}/reopen`) shows one again for that person. `removed: "why"` withdraws a
question for everyone. The agent adds and removes questions as answers arrive with ordinary patches.

### Question kinds

Single choice, multiple choice (`multi`), free text and "Other" with text are upstream's (`answer.kind: text`). Ranking is
`kind: "ranking"`: an API or agent-page answer `{ranking:["B","A"]}` is stored in upstream's shape
(`{kind:"text", text:"B > A", options:["B","A"], ranking:true}`). Per-option explanations are upstream's option text,
`rec.why` and Explore deeper; a preview is `preview: {"code","lang"}` or `{"page": "<agent page>"}`. `kind: "review"` is
something to review before Finish (a pending card proposal, with `review: {proposal, target, status}`, or any item the agent
puts up; see Card updates).

### Card updates

- **Decisions**: `GET /api/cards/{card}/decisions` (and the card's Grill tab) lists every settled question of the card's
  grills with its answer, the reason (the settlement's, else the recommendation's why when the answer is the
  recommendation, else the answerers' notes) and who decided.
- **Proposals**: midway (on request, `POST .../propose`; or at `checkpoints` the agent sets in the state: when that many
  questions are settled the agent gets a `checkpoint` action) and at the end (Finish), the agent posts the card's whole new
  description (requirements and plan) with `POST /api/cards/{card}/proposals`; Finish's design doc rides along as
  `designDoc`. Antiphon stores the line diff against the description it read. The owner or decider accepts it (as is or
  edited: `{description}`), which is `CardService.UpdateContentAsync`, a **card revision** with the superseded text; or
  rejects it. The agent is told either way.
- **Finish applies it** (#182 follow-up, owner request 2026-12-08). A proposal tied to a finished grill (a `finish` action
  was sent, the state has `finished`, or the request says `checkpoint: "final"` / `final: true`) is **accepted
  automatically** when the person who pressed Finish (the newest `finish` action's `by`) is the grill's owner or decider:
  the same card revision as a manual accept (superseded text kept), `resolutionNote` "accepted automatically at Finish by
  X", a comment on the card's thread with that line and the diff, an inbox item to the owner and decider, and the agent's
  `proposal` action (`status: "accepted"`, `atFinish: true`). Setting `CardGrill:AutoAcceptOnFinish` (default `true`),
  overridable per board with `CardGrill:Boards:<boardId>:AutoAcceptOnFinish`. When nobody pressed Finish, someone else did,
  or the setting is off, the proposal stays pending (on the page, below).
- **Review on the grill page.** A proposal that is not applied at once (midway, at a checkpoint, on request, or a final one
  not auto-accepted) is added to the grill's state as a question of kind `review` (`review-1`, `review-2`, ...) with
  `review: {proposal, target: "card-description", status}`: the diff in its body and in `preview: {code, lang: "diff"}`,
  options A Accept / B Reject / C Edit, and a thread to discuss it. People answer it in the page's usual Send flow. The
  owner's or decider's answer (or settlement) decides the proposal once the send is stored: A accepts it as is, B rejects
  it, and Edit is a deliberate edited accept (as on the Grill tab). Anyone else's answer is recorded as an opinion and
  reaches the agent like any answer, and does not settle the question. Whichever way it is decided (the page or the card's
  Grill tab, which keeps the history and can still decide), the review question becomes `answered` with the outcome.
  Anything else an agent wants reviewed before Finish (a design-doc section, a plan) it patches in as its own
  `kind: "review"` question; the adapter notes say so.
- **"Other" text is a revise instruction** (#182 follow-up, owner request 2026-12-09: "revise it like this should be the
  instruction and indeed revised proposal should come back"). The owner's or decider's free text on a review question is
  not the new description: the proposal stays pending, the question's thread shows "revision requested: <text>" (by them),
  `review.revision` holds `{instruction, by, at}`, and the agent gets a `revise` action `{q, proposal, instruction, by}`.
  The agent answers with `POST /api/cards/{card}/proposals` `{sessionId, revises: "<proposal id>", description, ...}` (or
  without `revises`, the grill's pending proposal with an outstanding revision request is the one revised). The revised
  proposal replaces the pending one **on the same review question**: the old one becomes `superseded` (`resolutionNote`
  "superseded by the revised proposal <id>", still listed on the Grill tab), the question shows the new diff, is `open`
  again with `updated: true`, and `review.history` keeps `{proposal, status: "superseded", revision}`; the person can
  Accept, Reject, Edit or ask again. The page does not show a person's own revise text (or an answer to a superseded
  proposal, given before `review.since`) as their answer.
- **Edit.** The pinned page sends an option or a text, never both, and is served unmodified, so Edit works without an
  editor on the page: picking C alone puts the whole proposed description in the question's thread to copy; an "Other"
  answer starting with `Edit:` is the edited description (everything after `Edit:`), accepted as written
  (`resolutionNote` "accepted with edits", the agent's `proposal` action has `edited: true`, the question's answer is C).
  Through the API (`POST .../grill/{session}/answers` `{question, option: "C", text}`), C carries the edited text in one
  answer. The card's Grill tab keeps its own editor.
- **Fewer rounds.** The adapter notes tell agents to ask every question that can be asked now in one round (all
  independent frontier questions, up to 8, overriding upstream SKILL.md's "up to three per round" for Antiphon grills),
  to group dependent follow-ups in the same round with `showIf`/`skipIf` so a person answers the whole round in one Send,
  and to answer a `revise` with the revised proposal and any follow-up questions in the same turn.

### Agent UI surface

`POST /api/cards/{card}/agent-pages` `{name, kind: schema|markdown|html, content, title?, sessionId?}` hosts a page on the
card, versioned (1, 2, ...). `GET .../agent-pages/{name}` is the host page: a version picker and the content in an
`<iframe sandbox="allow-scripts">`. `GET .../agent-pages/{name}/content` serves the content with
`Content-Security-Policy: sandbox allow-scripts; default-src 'none'; script-src 'unsafe-inline' https://cdn.jsdelivr.net;
style-src 'unsafe-inline'; img-src data: blob:; font-src data:; connect-src 'none'; form-action 'none'; base-uri 'none'`
(upstream's sandbox plus no network and no forms): an opaque origin with no cookies, no storage and no way to call Antiphon.
The only way out is the bridge: the content calls `antiphon.answer(q, answer)`, `antiphon.thread(q, text)` or
`antiphon.requestInfo(text, q)`, which `postMessage` to the host page; the host page accepts messages only from its own
frame and only those three types, and posts them to `POST .../agent-pages/{name}/bridge` with the viewer's sign-in. A page
tied to a grill turns them into that person's answer, thread post or `info` action; otherwise they go to the card's agent.
Schema pages render single, multiple, free text, ranking and "other" questions. **Visualize** publishes the grill's visual
here (`name: "visual"`, `sessionId`), and the page's `/visual` serves the newest one with the same policy.

### Notifications

People asked get an inbox item when a grill starts and when the agent adds questions; the owner and decider when answers
differ and when the agent proposes card changes (`GET /api/inbox`, `POST /api/inbox/{id}/read`). The card's agent is told
of every send, settlement and proposal decision through its session queue. The messaging channels (Telegram, Slack) are not
used yet: Antiphon has no mapping from a signed-in login to a channel identity (that is #183's router).

## API, CLI and BYOA

Routes are listed in `docs/antiphon-api.md` (work items) and in the BYOA cards guide; `ByoaRouteScopes` maps the writes to
`cards.write` and the reads to `cards.read`. CLI (compiled C#, `scripts/lib/Antiphon.Nightly/CardGrillCli.cs`):

```
scripts/antiphon card grill start  CARD-0042 --topic "Draft storage" [--intent ..] [--people alice,bob] [--decider carol] [--patch-file round1.json]
scripts/antiphon card grill status CARD-0042 [--session <id>]
scripts/antiphon card grill patch  CARD-0042 --session <id> --file patch.json
```

`GET /api/card-grill/skill` serves the adapter notes (`GrillAdapterNotes`: the command mapping, `by`/`recorded`, the
Antiphon actions `draft`, `settle`, `question-added`, `option-added`, `info`, `propose`, `checkpoint`, `proposal`, branching
fields, publishing the visual, proposals; and, since the #182 follow-up: put everything to review before Finish on the grill
page as `kind: "review"` questions, and at Finish post the final proposal, which auto-applies when allowed; since
2026-12-09: the `revise` action, answered with a revised proposal (`revises`) plus its follow-up questions in the same turn,
and fuller rounds: every independent question that can be asked now, up to 8, overriding SKILL.md's three) followed by
upstream's SKILL.md and visual brief, unmodified.

## Stay in sync with upstream

- **Watched source.** `CardGrillUpstreamSource` registers the repo with the review source watcher (#67/#68/#119) as source
  `grill-with-ui`, mode `watch`, pinned at `pin.json`'s commit, following `main` (`CardGrill:Upstream:Watch`, on by
  default; `Repo`/`Ref` override). It is checked with the other sources on `Review:SourceWatchMinutes` or on request, and
  appears in `GET /api/review-sources`. Its outputs are the vendored files, so a move flags them and, with
  `Review:SourceDraftChain` set, an agent drafts the update (#119's draft). Accept/reject use the same routes.
- **Report.** `GET /api/card-grill/upstream` (`?check=true` to check now): the pin, the tip, the changed paths grouped as
  `page` (page.html, markdown.mjs), `skill` (SKILL.md, visual-brief.md), `schema` (server.mjs: patch rules, state and event
  schema), `tests`, `docs`; the vendored files to refresh; the **proposed pin.json** (new commit, each changed file's hash
  read from the code host at the new commit); the diff; and any send action or state key the new SKILL.md documents that
  the pin does not.
- **Compatibility without code changes.** Unknown state keys at every level are carried through the patch untouched and
  reach the page and the agent (`A_field_a_newer_upstream_adds_is_carried_through_untouched_at_every_level`); an unknown
  send action from a newer page is stored, queued and forwarded, never refused
  (`Sends_queue_without_an_agent_reach_it_when_attached...`). Antiphon's schema is a superset of upstream's.

### Taking a pin bump

1. Clone upstream at the new commit: `git clone https://github.com/jasonku09/grill-with-ui && cd grill-with-ui && git checkout <commit>`.
2. Copy every file named in `pin.json` byte for byte from the git blobs, never through an editor:
   `git cat-file blob <commit>:<file> > <antiphon>/server/ThirdParty/grill-with-ui/<file>` (in Git Bash; PowerShell `>`
   re-encodes).
3. Write the proposed `pin.json` (`GET /api/card-grill/upstream` has it; or `sha256sum` each file). `GrillUpstreamPinTests`
   fails until every hash matches.
4. If `server.mjs` changed, diff its patch section (`applyPatch`, `stampTimes`, `validateState`, `validateAxesChange`)
   against the previous pin and port the change into `GrillPatch`; add the new cases of `test/server.test.mjs` to
   `GrillPatchParityTests`.
5. Run upstream's own tests in the clone (Node 20+): `node --test test/` for the server and markdown tests; the page
   end-to-end tests need Playwright: `npm i --no-save playwright && npx playwright install chromium && node --test test/*.e2e.mjs`.
   They exercise upstream's local server; the adapter's equivalents are `GrillPatchParityTests` (the patch cases) and
   `CardGrillApiTests` (the page's routes, sends, resume).
6. Run Antiphon's grill tests: `GrillPatchParityTests`, `GrillBranchingTests`, `GrillUpstreamPinTests`
   (Antiphon.Server.Core.Tests); `CardGrillApiTests`, `CardGrillUpstreamWatchTests`, `CardGrillCommandTests`
   (Antiphon.Tests); `CardGrillSchemaTests` (Antiphon.Server.Persistence.Tests).
7. Commit, then accept the move: `POST /api/review-sources/grill-with-ui/accept` (until the vendored files are refreshed the
   upstream report says `accepted-not-vendored`).

### Offered upstream

Antiphon changes that would help every user are offered to upstream as pull requests rather than kept as divergence:
per-person answers (`by` on actions and thread messages, a settled decision), `showIf`/`skipIf` conditions, a `ranking`
question kind and `removed`. Until upstream takes them they stay additive fields that its validator ignores.

### Local use

The upstream skill stays usable as is for local, single-person grills; Antiphon serves the same pinned SKILL.md, so both
stay on one version.

## Left for later

- A final proposal that was already pending when Finish is pressed is not auto-accepted; Finish only applies proposals
  posted after it (the agent posts the final one in reply to `finish`).
- Edit has no in-page editor (the pinned page is served unmodified): the text to change is posted in the thread and the
  edited text comes back as an `Edit:` answer. An in-page editor needs an upstream page change (offered upstream) or an
  Antiphon-side page script.
- The 8-per-round cap is guidance in the adapter notes; the patch route does not enforce it.

- Messaging channels for the inbox items (needs #183's login-to-channel identity router).
- The agent-drafted adapter change as a pull request (#174's re-merge flow is for layer bundles; for this source the watcher's
  #119 draft is used when `Review:SourceDraftChain` is configured, and a person opens the PR).
- Running upstream's own Node tests in Antiphon's CI (done by hand on each bump, step 5).
- The page itself shows only the viewer's own answers; everyone's answers, disputes and settling are on the card's Grill tab.
