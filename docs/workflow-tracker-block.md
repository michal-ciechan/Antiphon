# Workflow `tracker:` block (CARD-0166)

Board external-tracker config lives in the active workflow definition's YAML front matter.
Saving the workflow via `PUT /api/boards/{id}/workflow` (Monaco `WorkflowEditor`) derives
`Board.TrackerKind` from `tracker.kind` — there is no separate activation API.

Parsed by `IssueTrackerConfigParser.TryParse` / `TryResolveBoardTrackerKind`.

## Keys

| Key | Required | Notes |
|---|---|---|
| `kind` | yes (to activate) | `github` / `github_issues` / `githubissues` → `GitHubIssues`; also `linear`, `jira`, `internal`. Absent block or `kind: internal` → board stays/returns to `Internal` and sync stops. |
| `repository` | GitHub | `owner/repo`. Alternatives: `owner` + `repo`. |
| `token_key` | recommended | Name of a CARD-0106 `ApiKeys` row (project scope then global). Alias: `token_key_name`. |
| `api_key_env` | fallback | Env-var name holding a PAT. Alias: `token_env`. Used when `token_key` is absent. |
| `base_url` / `endpoint` | no | Default `https://api.github.com` for GitHub. |
| `active_states` | no | Default `["open"]` for GitHub. List or comma-separated scalar. |
| `sync_out_create` | no | `true` enables Antiphon→GitHub issue creates for cards after the export watermark. Default off. |
| `export_since` | no | ISO-8601 watermark for creates; defaults to `Board.TrackerActivatedAt`. |
| `notify_channel` | no | CARD-0171. Catalog channel that receives a plain-text change summary when a sync is triggered with `notify=true`. A channel GUID (recommended - titles are editable) or an exact, case-insensitive `Title` that is unique in the catalog. Unset = notify is a no-op for this board. |
| `import_column` | no | CARD-0170. Where newly imported (and GitHub-reopened) issues land. `backlog` (default): the board's `CardStatus.Backlog` column, matching manual creates; the tracker then moves a card only across the terminal boundary. `active`: first `IsActive && !IsTerminal` column, and the tracker owns the non-terminal column (the original E10 behaviour). Any other value is a validation error on workflow save. |
| `project` / `project_key` | Linear/Jira | Project key. |
| `jql` | Jira | Extra JQL filter. |
| `operator_logins` | no | CARD-0327. List, or a comma-separated scalar, of tracker logins treated as operators for this board. Compared to the issue author case-insensitively after trimming a leading `@`. Unset (every board before this card) means `AuthorIsOperator` stays null and the operator-default-importance and needs-human-review rules never fire — behaviour is exactly pre-CARD-0327. |

Any other scalar key under `tracker:` is retained in `IssueTrackerConfig.Options` (that is how
`sync_out_create`, `export_since` and `import_column` are read).

## GitHub review pickup pilot

Pickup is off by default. Set `review_pickup_accept_spend` to `true` only on a GitHub.com
workflow whose project checkout and repository match and whose Backlog column is inactive.
Saving the workflow starts eligibility. A minimal disabled configuration looks like this.

```yaml
tracker:
  kind: github
  repository: owner/repo
  review_pickup_accept_spend: false
  review_pickup_mode: verify_only
  review_pickup_actors: owner_or_write
  review_pickup_backfill: false
```

Only `verify_only` and no backfill are supported. The newest unambiguous `status:review`
label event must be strictly newer than activation. Removing pickup or changing repositories
invalidates old pending work. Ordinary edits and restarts preserve the cutoff. The export
watermark and ordinary issue import are independent. The labeler must have write or admin
permission at pickup, verified by GitHub account ID. A YAML list of positive account IDs
replaces that rule and `[]` denies everyone. Issue authorship and `operator_logins` confer
no pickup authority. Polling can miss transient labels and cannot fence later GitHub edits.

Server options under `Orchestrator:GitHubReviewPickup` default to `PollIntervalMinutes=5`
(1–5), `MaxInFlight=1` (fixed), `MaxPerUtcDay=6` (1–6), `AgentKind=Codex` and
`ModelLevel=High` (Sol). The orchestrator must be enabled and unpaused. The database
counts each admitted repository, issue and label event once across all boards, including
failures. Queued, Dispatched, Working and Blocked hold the slot across midnight.
Resolve or cancel unexpected Blocked work. There is no automatic seat release deadline
while parking is off.

The ephemeral Debug worker uses a single tool-free model request. The server uses
`Llm:Providers:openai` for Codex or `Llm:Providers:anthropic` for explicitly selected
ClaudeCode. Configure the provider credential through server secret configuration and
ensure the endpoint accepts the chosen launch model alias and effort. Without a supported
route pickup defers. There is no terminal, checkout access, environment inheritance,
delegation or fallback to a standing agent. Enabling pickup sends bounded issue, card
and same-repository PR text and ref evidence to the selected model as untrusted input.

The server reads GitHub with the tracker's credentials. It compares a unique merged
cross-referenced PR's fix against master and the active rc head independently.
For rc proof, after-merge tracking must be enabled and the repository must have one
declared production deployment environment. Its latest completed, successful deployment
must name the line in `release` (`rc/YYYY-MM-DD` or a numbered line such as
`rc/2026-12-15.9`) and its full SHA must match that GitHub head. Report every
activation, including rollbacks. A SHA-only report, a newer failed or pending deployment,
a tie, or a moved head leaves rc unverified. Pickup never
moves cards or writes to GitHub. A settled finding is recorded once in the linked
card discussion, even after opt-out. The next explicit bidirectional sync can post it
to the issue. Remote delivery is outside the local transaction.

## Landing column

New open issues land where manual creates land: the board's `CardStatus.Backlog` column
(fallback: first non-active non-terminal, then first column). The tracker then moves a card only
across the terminal boundary — closed → Done, cursor-proven GitHub reopen → landing column. It
does **not** drag an unowned card back to In Progress on every tick.

`tracker.import_column: active` opts a board back into the original E10 behaviour: first
`IsActive && !IsTerminal` column, tracker state owns the non-terminal column, Linear blocked →
waiting column. That is legitimate when the tracker really is the team's queue; on the default
column shape it means every open issue is eligible for auto-dispatch.

## Example (GitHub)

```yaml
---
tracker:
  kind: github
  repository: michal-ciechan/Antiphon
  token_key: github-antiphon-sync
  active_states: [open]
  sync_out_create: false
  notify_channel: caee9d25-b751-4401-a295-3b7e242842aa
---

Work on {{ issue.identifier }}.
```

## Triggers

- **Read-only tick:** `OrchestratorService.PollTickAsync` calls `ExternalTrackerSyncService.SyncAsync`
  gated by `Orchestrator:TrackerSyncIntervalMinutes` (default 30; `0` = every tick). Writes are
  structurally absent from the tick.
- **Bidirectional (comments / labels / state / creates):** only from
  `POST /api/boards/{id}/tracker/sync`, `POST /api/tracker-sync/run`,
  `scripts/antiphon github-sync`, the board "Sync tracker now" button, or the Windmill
  `u/lndcobra/antiphon_github_sync` schedule (every 3 hours, `0 0 */3 * * *` Europe/London; it starts the thin launcher `scripts/github-sync.ps1`).
- **Change notification (CARD-0171):** opt-in **per trigger**, via `?notify=true` on either
  endpoint (`scripts/antiphon github-sync --notify` forwards it; the Windmill schedule passes `-Notify`). The
  board button deliberately does not - a click must not ping a family chat. The target is
  **per board**: `tracker.notify_channel`. Both are required; the flag alone announces nothing,
  because the per-board config is the consent. Boards that changed are grouped by resolved
  channel, so one channel gets one message per run. A board that changed but could not be
  announced reports why in the response's `notifications[]` (`notify_channel_unset`,
  `channel_not_found`, `channel_ambiguous`, `channel_disabled`, `send_failed`) - never an
  exception, never a failed sync, because the writes have already committed. A per-board
  `error` is not a change and is never announced; `github-sync` exits 1 for it instead.

## GitHub export recovery (CARD-2893)

On boards with `sync_out_create: true`, an incomplete issue listing pauses new
GitHub issue creation for that board for one sync. The result includes one notice
for the pause. The next complete sync can export eligible cards.

Before sending a create request, the server records an attempt for the card.
If it cannot save the resulting link, the next complete sync looks for the
existing card GUID marker in the issue body. Recovery can also find closed
issues. A matching issue is linked to the card. Without a match the card waits,
and the sync result names it. The first sync more than 15 minutes after the
attempt sends a new create request when a full read still finds no marker. So a
refused request, or a server stop before it, never holds a card for ever. An
issue whose marker somebody removed before it was linked is not found again.

## Comment identity and echoes (CARD-0436)

Discussion markers identify stored CardComments and repair their external ID/URL links on
echo. Generated state and content-edit comments use the same-card system-comment marker;
they do not create synthetic discussion rows. Older content-edit posts used revision-ID
discussion markers: after the discussion lookup misses, a persisted revision with that ID,
the issue's CardId and ContentEdit kind identifies an echo. Recognition does not depend on
the author, timestamps, outbound cursor or current import/export origin.

Unresolved markers remain visible as External discussion imports, with external-ID dedup
as the replay fallback. Human comments remain eligible even when their author also posts
sync comments. Deployment prevents further recognized echoes; it does not remove, hide or
rewrite historical duplicates. Their treatment remains a separate operator decision.

## Field authority for importance (CARD-0327)

`Card.ImportanceProvenance` (`Auto | Human`) says who last set `importance`. `Auto` means a
default or an automatic writer produced the value — today that is only the tracker sync, applying
`CardRanking.FromTrackedIssue`: an explicit `priority:*` label always wins; absent one, an
operator-authored import-origin issue defaults `High`, everything else defaults `Normal`. `Human`
means an explicit content edit (`PATCH /api/cards/{id}/content` with `importance` set, or
`scripts/antiphon card edit --importance`) set it. The guard is one rule: the sync skips the importance branch
entirely whenever `ImportanceProvenance == Human`, so a hand-rated card is never reverted by the
next tick, and no 409 is raised — a background tick has no caller to receive one. Any other content
field the sync overwrites (title, description, labels) is preceded by one `ContentEdit` revision
authored `external-tracker` so the overwrite is visible in history, even while importance itself is
left alone. `ImportanceProvenance` can be handed back to `Auto` explicitly (an optional
`importanceProvenance` field on the content PATCH, or `scripts/antiphon card edit --importance-provenance Auto`) —
"let the tracker own it again" is an explicit act, never an accident.

An import-origin card with `AuthorIsOperator == false` (a non-operator raised it) that is still
`Auto`, still in `Backlog`, and not archived is `needsHumanReview` — derived at read time, nothing
stored. It clears the moment a human rates the card (an explicit `Normal` counts — the review *is*
the rating), moves it out of Backlog, or archives it. It shows as a `review` chip beside the GitHub
key on the board and in `scripts/antiphon card get`, as `needs_human_review:` in `docs/cards/` front matter, and
as an `ImportedIssueNeedsReview` row on `GET /api/attention` (see
[antiphon-api.md](antiphon-api.md)).

**Triage brief (decision 8).** There is no automatic dispatch on a `needsHumanReview` card — the
card says "if needed", and a tick that spends tokens on every external issue is a spend policy
nobody asked for. The seam is a documented, on-demand `scripts/antiphon delegate` brief, run by the operator (or
an orchestrator reading the attention feed) via the ready-to-paste command in that row's evidence:

```
scripts/antiphon delegate create --card CARD-nnnn --role Debug --goal-file <brief.md>, where <brief.md> holds:
Triage GitHub issue #N (raised by <author>, not an operator). Answer, in under 300 words:
(1) is it real - reproduce or cite the code path; (2) is it feasible - name the owner file(s)
and rough size (S/M/L); (3) suggested importance (Low|Normal|High) and why. Post the answer
with POST /api/cards/CARD-nnnn/discussion (author "triage-delegate"). Do NOT edit the card's
importance - the rating is the human's act and is what clears the review marker.
```

Use `Role Debug` for "is this real"; `Role Plan` for a feature-shaped issue. The finding lands as a
`CardComment`, which the next bidirectional sync mirrors onto the GitHub issue as a comment, so the
external author sees the triage without anyone copying text. The delegate never sets importance —
only a human rating (or an explicit `importanceProvenance: Human` edit) clears the review marker.

## Ownership / out of scope (v1)

- Sync owns managed labels `status:*` (always) and `priority:*` (export-origin, and import-origin
  once a human has rated the card — CARD-0327 decision 9: while an import-origin card's importance
  is still `Auto`, the issue keeps its own labels and the card follows them, as before; once a human
  rates it, the sync adds the matching `priority:*` label if missing so GitHub and the card agree).
  The priority label carries the importance *name*: `priority:critical`, `priority:high`,
  `priority:low`. `Normal` importance exports no priority label. A human
  edit of those on GitHub is rewritten on the next sync, **except that the sync never moves an
  issue's status label backwards on its own** (operator 2026-12-01): in the order
  `status:backlog -> status:in-progress -> status:review -> status:done`, when the issue's furthest
  status label is ahead of the card's, the sync keeps the issue's label and logs the hold once
  (per process), unless the card itself moved or was reopened (a `Move`/`Reopen` revision by anyone
  but the tracker sync) after the ref's `LastOutboundSyncedAt` as it stood before that pass. A
  card-originated change still wins, even backwards. `status:needs-decision`, `status:canceled` and
  unknown `status:*` labels are outside the order and keep the card-wins rule
  (`TrackerCardStatePushService.ResolveDesiredStatusLabel`). **The board follows that label
  forward** (operator 2026-12-17, `TrackerBidirectionalSyncService.ApplyExternalStatusAdvancesAsync`):
  on the same condition (an open issue, a card not moved by anyone but the sync since the last
  pass), a card behind its issue's furthest `status:backlog`/`status:in-progress`/`status:review`
  label moves forward to the board's first non-terminal column for that status, recorded as a
  `Move` revision by `external-tracker` and as a `MovedFromGitHub` change ("N cards moved to match
  GitHub status labels"). It never moves a card backwards and never completes one (`status:done`
  on an open issue moves nothing; closing the issue does). A card moved into an active column is
  held from auto-dispatch (`AutoDispatchHeldAt`), because the work is happening on the tracker; a
  card a live session owns is left to it, a card queued for an agent does not move into an active
  column, and a card leaving an agent's queue for Review is dequeued. A board with no column for
  the status keeps the card where it is, and a board with `import_column: active` skips this (its
  read-side sync already places every non-terminal card). Closing is unchanged: a Done/Canceled
  card closes the issue, and a closed issue drops out of the active fetch and its card is closed by
  the read-side stale reconciliation, whoever closed it. **The exception (CARD-2875):** a card
  reopened in Antiphon whose push has not succeeded yet stays open, on a board that can push (a
  resolved token), unless GitHub's `closed_at` is later than the reopen. The next bidirectional sync
  pushes it again, and a state push that fails is named in the board's `skips`. The tick does not
  push. **An issue that is gone (CARD-2879):** a linked issue for which GitHub answers 404 or 410, or
  which was transferred (it comes back from another repository or under another number), is skipped:
  its card and link stay as they are, nothing is pushed to it, and the bidirectional sync names it in
  the board's `skips` on every run (the tick logs it), unless card and issue were both closed before.
  The other issues go on. That needs a repository that answers: one listing per run confirms it, however
  many issues are gone; when it fails, or on any other failure (401, 403, 429, 5xx, a timeout), no closed
  issue of that board is taken over in that run. A linked issue of another repository than the board
  names now is skipped the same way, without a request, because its number is an unrelated issue there;
  a write to it is refused before it is sent. A repository renamed on GitHub is followed as long as the
  board keeps the old name. **A push GitHub refuses (CARD-2879):** when GitHub answers a close or a
  reopen with 401, 403, 404, 410 or 422, the bidirectional sync keeps the time of the first refusal and
  the reason in our own words on the link (`PushRefusedAt`, `PushRefusal`; never GitHub's answer), and
  `GET /api/attention` lists the card as `TrackerPushRefused`. An outage, a timeout, a 429 or a 403 that
  is a rate limit writes nothing and leaves an earlier refusal as it is. A refusal is ignored when the
  same run has read that the issue is already as the card says. A refused reopen after a refused close
  starts anew. The row goes when the push works, when card and issue agree again, or when the issue is
  gone; it is not listed while the card is archived or the board has no tracker. An issue that is closed and reopened on GitHub while a local
  close waits for its push looks unchanged to the sync, so the local close still wins there. **Known noise mode (CARD-0171):** a human
  who re-adds a managed label every cycle produces `labelsChanged=1` on every run, so a
  notify-enabled board would say "labels updated on 1 issue" every 3 hours forever. Mitigation is
  documented, not built: if it happens, drop label-only runs from the notification gate behind a
  `Tracker:NotifyOnLabelOnlyChanges=false` setting (one line in the gate).
- GitHub->card creates are **not** in the change signal: the read-only tick creates the card
  first, so a 3-hourly run's own counters cannot see it. That needs a watermark digest over
  persisted rows - tracked separately as CARD-0173.
- GitHub-only writes. Jira/Linear stay read-only.
- Comment edits/deletions after posting are out of scope (Antiphon→GH and GH→Antiphon).
- Assignees, milestones, GH Projects, webhooks, auto-injecting GH comments into agent sessions,
  TrackerConfig form UI, and archive→GH-close semantics are out of scope.


<!-- CARD-0254 preserved source begins -->

## CARD-0254 preserved operational detail

### Preserved Gotcha #69

- **GitHub Issues bidirectional sync is YAML-activated and write-triggered, never tick-written** (CARD-0166): activation is derived from the workflow `tracker:` block on save (`kind` / `repository` / `token_key` / `sync_out_create` / `export_since` — see `docs/workflow-tracker-block.md`); there is no board PATCH for TrackerKind. The sync owns managed labels `status:*` and (export-origin) `priority:*` — a human edit of those on GitHub is rewritten next sync, except a `status:*` label ahead of its card, which is never moved backwards without a card-originated move and moves the card forward instead (see Ownership above). Reads stay on the orchestrator tick behind `Orchestrator:TrackerSyncIntervalMinutes` (default 30); **writes never run from the tick** (`OrchestratorService` must not reference `TrackerBidirectionalSyncService`). Bidirectional pushes only from `POST /api/boards/{id}/tracker/sync`, `POST /api/tracker-sync/run`, `scripts/github-sync.ps1`, the board "Sync tracker now" button, or Windmill `u/lndcobra/antiphon_github_sync`. v1 is GitHub-only; comment edits/deletions after posting, assignees/milestones, GH Projects, webhooks, auto-injecting GH comments into agent sessions, a TrackerConfig form UI, and archive→GH-close are explicitly out of scope.

### Preserved Gotcha #70

- **`#N` is `CARD-000N` and nothing else** (CARD-0175 / CARD-0170): every card's `Identifier` is `CARD-nnnn`; a GitHub/Jira/Linear key lives only on `ExternalIssueRef.ExternalKey`. `GET /api/cards/%235` is CARD-0005, never GitHub issue #5. The tracker never picks a non-terminal column unless the board sets `tracker.import_column: active` (default is Backlog, the same rule as a manual create). `WorktreeManager.ValidateCardId` is the last line of defence, not the first — `#3` stays rejected; do not widen it.

### Preserved Gotcha #71

- **`CARD-nnnn` is unique per BOARD, and every card route resolves it through the same scope walk `scripts/antiphon delegate create --card` uses** (CARD-0218): explicit `?boardId=` (`scripts/antiphon card ... --board <name|guid>`, on every verb), else the caller's own card's board and standing agent's board (from `X-Antiphon-Task-Token`), else the boards of every project whose `LocalRepositoryPath` contains `?cwd=` (the card command sends `git rev-parse --show-toplevel`), else everywhere — uniqueness demanded inside the scope that answers, never a silent first row. A collision that survives all of that is `409 card_identifier_ambiguous` listing every candidate (board, guid, status, title) in `detail` and in a `candidates` extension; `-Board` on a card the board does not hold is a 404 naming where it does live. Two boards hold cards today (Antiphon, Gym Stat — `CARD-0001…0021` collide) and every project setup adds a board that will collide from its first card, so never resolve an identifier with a bare global query; go through `CardIdentifierScope`.

### Preserved Gotcha #72

- **A tracker sync announces itself by TARGETED SEND, opt-in per trigger, addressed per board** (CARD-0171): the alert path is not it — `ChannelAlertRouter` selects sinks by severity alone, so making a chat an alert sink delivers every stalled-task/quota alert there too, in the `Antiphon alerts:` digest voice. `TrackerSyncNotifier` composes the summary server-side and sends it through `ChatChannelService.SendAsync`; there is deliberately **no** generic `POST /api/channels/{id}/send` (the CARD-0171 draft's endpoint was discarded — a text-to-any-channel megaphone with no audit row needs its own card). Two separate switches, BOTH required: `?notify=true` is **per trigger** (`scripts/github-sync.ps1 -Notify`; the Windmill schedule passes it; the board's "Sync tracker now" button does not, so a click never pings a family chat) and `tracker.notify_channel` is **per board** (a channel GUID, or a unique exact title) — the per-board config is the consent, the flag alone announces nothing. The gate is `TrackerSyncBoardResult.Changes.Count > 0`, which is why `ExternalReopens` had to be added: `ApplyExternalReopens` incremented **nothing** before this card, so a run that only moved a card back out of Done read as a no-op. `IssuesPulled` is never a change, and a per-board `Error` is never announced to the channel — `github-sync.ps1` now exits **1** on one instead (it exited 0, so a failed sync was a green Windmill job). A notification that cannot be sent is a reason on the response (`notify_channel_unset` / `channel_not_found` / `channel_ambiguous` / `channel_disabled` / `send_failed`) plus a Warning log, never an exception and never a failed sync — the writes have already committed. **Known noise mode, documented not built:** a human who re-adds a managed `status:*`/`priority:*` label every cycle makes `labelsChanged=1` fire on every run, so the channel hears "labels updated on 1 issue" every 3 hours; the mitigation is a `Tracker:NotifyOnLabelOnlyChanges=false` gate line if it ever bites. GitHub→card creates are out of the signal by construction (the read-only tick creates the card first) — that is CARD-0173.
<!-- CARD-0254 preserved source ends -->
