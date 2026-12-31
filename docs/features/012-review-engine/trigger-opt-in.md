# Review triggers: who opts in, where, and to what (draft, 2026-12-05)

Status: design draft. Builds on design section 8.5 (events, polling), section 10 (layers), section 11.4 (routing),
section 12 (teams), GitHub #85 (path filters) and GitHub #100 (Kafka trigger consumer).

## Problem

Today one static list decides everything: `Review:Polling:Repos` in configuration. A repo on the list gets a run for
every open PR that passes its filters (drafts, base branches, `antiphon:skip`, `RequireLabel`, path globs). Every push
to a reviewed PR starts a new round. A repo not on the list is invisible.

That was fine for polling a handful of repos at home. It does not fit an org-wide GitHub event stream on Kafka
(#100):

- The stream carries every event from every repo in the org. Enrolling a repo should not need a config edit and a
  restart, and the dispatcher must drop the rest cheaply, without a code host call.
- Owners differ. A team may want every PR on its repos reviewed. Another repo may want reviews only on request. One
  author may want no automatic rounds on their work-in-progress pushes.
- Reviews cost model spend and runner time, so turning them on is a decision someone owns, and the answer to
  "why did (or didn't) this PR get a review?" must be one lookup.

## What is decided, separately

Two questions, answered separately at every scope:

| Setting | Values | Meaning |
|---|---|---|
| `start` | `auto` | A PR that passes the filters gets a run when it opens, is reopened, or leaves draft. |
| | `label` | Only a PR carrying the opt-in label (default `antiphon:review`) gets a run. Adding the label later starts one. |
| | `command` | Only `/antiphon review` from a trusted commenter starts a run. |
| | `off` | Nothing starts, commands included. Only an operator can start a run (API or UI). |
| `updates` | `auto` | A push starts a new round, debounced (`updateDebounceSeconds`, default 120) so a burst of pushes is one round. `updateDebounceMaxSeconds` (GitHub #308, default unset) caps the wait after the first unreviewed push. |
| | `command` | A push marks the run behind its head. The approval status goes back to pending, as now, but no round starts until `/antiphon recheck` or the Re-run button. |
| | `off` | The run stays on the head it reviewed, but is still told: it is marked behind, as with `command`. |

**Defaults: `start: auto`, `updates: auto`.** An enrolled repo with no other rule reviews every PR that passes its
filters, and every push to a reviewed PR starts a new round (debounced). Rules exist to turn that down, not up.

Whatever `updates` says, an update is never silently dropped for a PR that has a run. A push, a close or merge, a
new review comment, a reply or a resolved thread always reaches the run. The run's state, its threads and its
status check are brought up to date. When the setting holds back a new round, the PR shows that the run is behind:
the status check reads "New commits since the review; comment `/antiphon recheck`" and one PR comment, posted when the
run first falls behind, says why no round starts by itself (GitHub #277). It names the push decision's reason with its
deciding scope (for example "New commits update the tracked run (repo acme/widgets); updates: Command"), a round or
spend budget, a trigger override on the PR, or a debounced round that failed. When a round then starts for the new
commits (a recheck, a manual round, or a later push that starts one), that comment is edited to name the round, so it
does not keep a stale instruction. While a round is already decided (a debounced push round, or a wait that took the
push), the status reads "the next review round starts in about N minutes" and no comment is posted (CARD-2479).
`updates` only decides whether a new **round** starts, not whether the run hears about the change.

The existing per-repo filters move into the same settings and stay as they are: `includeDrafts`, `baseBranches`,
`skipLabels`, `requireLabel` (kept as an alias of `start: label` with that label), `includePaths`, `excludePaths`,
`pathMatch`. Two fields are new:

- `baseMoved`: `auto` (the current base-drift behaviour) or `off`.
- `allowSkipLabel`: default `true`. When `false`, `antiphon:skip` cannot opt a PR out, for mandatory review.

GitHub #272 adds author filters, for service accounts such as dependency-update bots that add no label:

- `skipAuthors`: PR authors that never get an automatic review, for example `["dependency-bot", "*[bot]"]`. `*` matches
  any run of characters and `?` one character; everything else is literal and case is ignored, so `*[bot]` covers
  GitHub App accounts. The decision reads "Not reviewed: author is excluded (team acme/payments)".
- `onlyAuthors`: when set, only these authors get an automatic review ("Not reviewed: author is not included").
  `skipAuthors` is checked first.

Both are read from the author login in the webhook payload, with no code host call. They can be set at instance,
org, team and repo scope and in the repo file, not on a user rule. Like `skipLabels`, a more specific rule's list
replaces a broader one (an empty list clears it), and both can be locked. They stop automatic starts only: a
`/antiphon review` command still starts a review, and a PR that already has a run keeps getting its updates.

GitHub #273 adds a size guard:

- `maxChangedFiles` and `maxChangedLines` (additions plus deletions): a PR over either limit gets no automatic start.
- `sizeAction`: what such a PR needs instead. `command` (the default) waits for `/antiphon review`; `label` starts it
  when it carries the opt-in label (`optInLabel`, default `antiphon:review`).

The decision reads, for example, "Not reviewed: PR is too large (812 changed files, over 300); a review command starts
it (org acme)". The counts come from the changed-file list that path rules already read (cached per PR head); a rule
with a limit makes the trigger read that list. Like the other filters, the guard applies to automatic starts only, at
any scope and in the repo file, and the fields can be locked. A cheaper workflow variant for large PRs is not offered.

It also adds spend and round budgets beside `maxRunsPerDay`, on org, team and repo rules (and in the repo file):

- `maxUsdPerDay`: once the model cost recorded today (UTC) in the scope reaches it, a qualifying PR gets no automatic
  run (the same ignored decision and one PR comment as a run budget, "Daily spend budget for org acme reached ($41.20
  of $40.00)"), and a push to a tracked PR updates the run instead of starting a round. Runs already working finish.
  Org and repo spend is the cost of every run of the org's or repo's PRs, command-started ones included; team spend is
  the cost of the runs the trigger started while that team's rule applied.
- `maxRoundsPerDay`: caps automatic rounds in the scope, a new run's first round included. A round reported by both a
  webhook and a poll is counted once.

Past either budget the push leaves the run behind its head ("...; new commits update the tracked run, and a review
command starts the round"). The automatic caps do not block `/antiphon review`, `/antiphon recheck` or GitHub **Re-request review**. The rule editor shows
today's runs, rounds and spend for the scope.

GitHub #307 adds two fields for GitHub's **Re-request review** button beside the bot in a PR's Reviewers panel. A
request from a person with write access starts a round on the live head at once: the pending update debounce is
cancelled, so a 4-hour `updateDebounceSeconds` does not hold it back.

- `reRequest`: what a request does when the run already reviewed the live head. `nothing` (the default) replies once,
  "Already reviewed at <sha>; nothing new to review"; `rerun` reviews that commit again. It can be set at any scope and
  in the repo file.
- `reviewRequestTeams` (instance rule only): `org/team` names whose team review requests count as a request of the
  bot, when GitHub confirms the bot's login belongs to the team. Empty (the default): only a request naming the bot.
- `reviewRequestTeamsMembership` (instance rule only, GitHub #351): `required` (the default) keeps the membership check
  above; `not-required` counts a request for a listed team from a person with write access even when the bot is not a
  member, so a service account need not join every CODEOWNERS team.

GitHub #397 adds two fields for the requests GitHub makes itself: a CODEOWNERS line such as `* @acme/payments` requests
the team on every PR. Both can be set at instance, org, team or repo scope and in the repo file (which, like every repo
file setting, is not read while the repo is unenrolled); not on a user's rule, which would undo the repo's.

- `reviewRequests`: `on` (the default), or `off` to ignore a listed team's review requests in that scope. No run, no
  reply, no reaction. A request that names the bot itself, a mention and a comment command follow their own settings.
- `reviewRequestSource`: `any` (the default), or `manual` to ignore the requests GitHub makes from CODEOWNERS when a PR opens
  or is marked ready, so one a person adds starts the review. GitHub does not mark its own requests. A request counts as GitHub's when a CODEOWNERS owner
  of the changed files is requested within a minute of the PR opening, by its author, or of it being marked ready, by
  whoever marked it. So a team the author picks by hand while opening the PR is also ignored if it owns the files, or if
  CODEOWNERS cannot be read; asking again later counts. A code owner GitHub adds after a later push counts too, because
  nothing tells it from a person's request.

A team request that the rules refuse (`start: off`, a skipped PR) is also ignored without a reply. Someone who asked for the
bot by name still gets the reason.

The rule editor has both under **Team review requests**: `off` and `manual` are **Ignore**, `on` and `any` are **Accept**.

**Taking one repo out of a team's automatic reviews.** Unenroll it and set `reviewRequests: off` on its repo rule (**Review
repos** links it as **Repo rule**, also under **Seen**).
Unenrolling alone is not enough: `commandsOnUnenrolledRepos` lets requests through. Neither is the repo's `start: off`
when the team's rule locks `start`: a lock means that a repo cannot bypass the team, in either direction. Explain says when
that happens. A team that wants its repos to be able to opt out leaves `reviewRequests` unlocked.

## Scopes and precedence

Rules exist at six scopes. Resolution runs from the least specific to the most specific, and each field takes the
value from the most specific rule that sets it:

1. **Instance.** The default for everything. It ships as `start: auto`, `updates: auto`. A repo that is not
   enrolled still starts nothing on its own (see enrollment below).
2. **Org** (`acme`). For example, "every enrolled repo in acme: `start: label`".
3. **Team** (`acme/payments`). A team rule applies to a PR when the team is the repo's **layer team** (section 10:
   set on the repo, defaulting to the CODEOWNERS catch-all owner), or when `appliesTo: authors` is set and the PR
   author is a member.
4. **Repo** (`acme/widget`, keyed by the immutable repository id, so a rename keeps its rule).
5. **User** (the PR author, by code host login). This covers "my PRs: `updates: command`" or "always review my PRs
   in enrolled repos".
6. **PR.** Labels (`antiphon:skip`, `antiphon:review`) and comment commands. Two pairs of commands are new:
   - `/antiphon pause` and `/antiphon resume` set `updates: off` and back, for that PR only. The run page has the same
     **Pause auto re-review** (with an optional reason and auto-resume time) and **Resume** buttons (CARD-2540, GitHub #297); a pause
     with an auto-resume time ends by itself once the time has come.
   - `/antiphon skip <reason>` and `/antiphon unskip` opt that PR out and back in (see locks below).

**Locks, and opting out with a reason.** This design assumes a high-trust environment: people are trusted to make
the call, and the record shows who made it and why.

A rule can mark fields `locked`, for example a team making review mandatory on its repos (`start: auto`,
`allowSkipLabel: false`, locked). A locked field ignores more specific org, team and repo rules, and the plain
`antiphon:skip` label.

A **person can still opt out with a reason.** Two ways:

- **For their own PRs:** a user rule overriding a locked field must carry a `reason`.
- **For one PR:** `/antiphon skip <reason>` from the PR author or any trusted commenter, or the `antiphon:skip` label
  plus a comment giving the reason. Without a reason, the reply asks for one and nothing changes.

`/antiphon unskip` undoes a skip. The override applies, and the reason is kept in three places: with the decision
record, as a line on the PR's summary or status, and in an **overrides** list on the locking rule's settings page,
so the team can see who opted out of what and why. A lock is shown in the UI on every scope it overrides.

The server caches membership in memory for six hours. Membership and team events invalidate the
cache, and a process restart clears it. User overrides are recorded when a decision applies the
user rule to a locked field in a repository, so the audit identifies the rule revision actually
overridden.

**Enrollment is separate from policy.** A repo must be **enrolled** before a rule can start a run on a **new** PR
there on its own. Anyone who works on a repo can enroll it or unenroll it: a login with write access or more, a
member of its layer team, or an instance operator. Each change is recorded with who and when, as for rules (see
permissions below). A team or user rule never enrolls a repo by itself; it only shapes behaviour inside enrolled
repos. An enrolled repo with every rule resolving to `start: off` still gets commands refused with a clear reply,
and still shows up as enrolled.

**Tracked PRs: a PR with a run is followed wherever it is.** A run can exist on a PR in a repo that is not enrolled,
or no longer is: someone started it by hand from the UI or API, or the repo was unenrolled after the run started.
That PR is **tracked**. Enrollment never cuts it off:

- Every event for a tracked PR is handled. That covers pushes, closes and merges, review comments, replies, resolved
  threads, labels and comment commands. A push to a tracked PR's base branch is handled as well.
- `updates` resolves through the normal rules (default `auto`), so by default a push to a hand-started PR starts a
  new round, exactly as in an enrolled repo. A repo or user rule can still set `command` or `off` there.
  Unenrolling a repo does not stop rounds on its tracked PRs. To stop them, use `updates: off` or close the run.
- `/antiphon recheck` and `/antiphon review` on a tracked PR work as on an enrolled repo.
- A PR stops being tracked when its last run is merged, or closed by hand. A run closed because its PR was closed
  keeps the PR tracked for 30 days, so a `reopened` event picks the run back up as it would in an enrolled repo.

The reconciliation pass covers tracked PRs too. For a tracked PR in a repo that is not enrolled, it refreshes that
run only and never lists the repo's other PRs.

Several teams can match one PR, for example a layer team plus an author team. They are applied in a fixed order: the
layer team first, then author teams sorted by slug. A conflict between two team rules on one field is reported on the
explain page, and the layer team's value wins.

## Where rules live

| Source | Scopes | Edited by | Notes |
|---|---|---|---|
| Configuration (`Review:Polling:Repos`, `Review:Triggers:Defaults`) | instance, repo | operator, by deploy | Read-only in the UI, labelled "from configuration". Existing installs keep working unchanged. |
| Antiphon database (UI and API) | instance, org, team, repo, user | see permissions below | The main place. Every change is a revision with author and time, and emits `review.settings.changed`. |
| Repo file `.antiphon/review/policy.yaml`, `triggers:` section | repo | the repo's own reviewers, by PR | Phase 3. Read from the default branch and cached. Reloaded when a push to the default branch touches `.antiphon/` (section 8.5 `ConfigChanged`). It can tighten but not enroll. |

Database rules beat configuration at the same scope. The repo file sits between the repo's database rule and the
user scope, so a repo can change its own behaviour through a reviewed PR.

**Permissions** (sign-in from `Review:Auth`; high trust, so broad, and every change is recorded):

- Instance and org rules: instance operator.
- Enrolling or unenrolling a repo, and its repo rule: instance operator, or a login with `write`, `maintain` or
  `admin` on the repo (read at sign-in, the same way as `RequiredRepoPermission`), or a member of the repo's layer
  team.
- Team rule: instance operator, or any member of that team.
- User rule, including opt-outs with a reason: the user, for their own login.

## Kafka path

The consumer stays as it is. The decision moves out of the poller into one resolver used by both paths:

```
event ──decode──▶ ReviewWebhookEvents.Map ──▶ dispatcher
                                                │
                    1. relevant? (in-memory snapshots; no I/O)
                       - the repo is enrolled (by repository id), or
                       - the event's PR is tracked: it has an open run (by repository id + PR number), or
                       - it is a push to the base branch of a tracked PR, or
                       - it is a new PR comment starting with the command prefix or a review request for the bot
                         (commandsOnUnenrolledRepos, default on)
                       none of these ─▶ record in "seen repos", count ignored:not-enrolled, done
                    2. ReviewTriggerResolver.Decide(repo, prFacts, event, run?)
                       prFacts from the payload: author login and association, draft, base ref,
                       labels, head SHA (no I/O)
                    3. a path filter or an author-team rule needs data the payload lacks:
                       one code host read (changed files, team membership), cached by head SHA / login
                    4. act: StartRun | NewRound (debounced) | UpdateRun (sync state, threads, status;
                       mark behind when no round starts) | Refuse (reply) | Ignore
                       and record the decision with its reason and deciding rule
```

- **A tracked PR is never dropped.** Step 1 lets its events through whether or not the repo is enrolled. For a
  tracked PR the result is always at least `UpdateRun`, so the run sees every push, close, merge, comment, reply and
  thread change. Only `NewRound` is subject to `updates`. The tracked-PR snapshot is loaded from open runs at start
  and changes whenever a run is created, closed or merged. The current dispatcher looks the repo up in
  `Review:Polling:Repos` before it refreshes a run, so it drops a hand-started run's events. That check is replaced
  by step 1.
- **No more whole-repo polls per event.** Today a `pull_request opened` hint runs a full repo pass, which lists
  every open PR. With the resolver, the dispatcher reads that one PR (a single GET, because events are hints) and
  acts on it. The poller keeps the reconciliation pass: slow while Kafka is healthy, its normal interval when not.
  It covers enrolled repos, plus tracked PRs one run at a time.
- **Seen repos.** A repo that is neither enrolled nor tracked is never called. Its id, name, owner, last event time
  and a 7-day count of PR events are kept, so the repos page can list the most active candidates with an **Enroll**
  button. Discovery costs nothing.
- **Selectors from the payload.** GitHub puts `topics` and, for org repos, `custom_properties` on the `repository`
  object of webhook payloads; this needs checking against a captured event. A rule can then select repos with
  `custom_properties.antiphon-review = auto` or topic `antiphon-review`. An org admin manages that in GitHub, and
  the `custom_property_values` event refreshes it. A selector can apply a policy but still never enrolls a repo,
  unless the operator turns on `enrollBySelector` for that org.
- **Layer-team selector (GitHub #271).** A selector can also name a layer team: `selector: { layerTeam: acme/payments }`.
  It matches repos whose layer team is that team: the one set on the repo, else the first owner on the last `*` line
  of CODEOWNERS on the default branch. With `enrollBySelector` on the org rule, every repo of the org whose layer team
  matches is enrolled and recorded as `selector:<org>`, like the other selector enrollments. When CODEOWNERS changes
  so the repo no longer has that layer team, it is unenrolled; repos enrolled by hand or by configuration are never
  touched. Unenrolled repos have no CODEOWNERS read today, so such a rule makes the snapshot refresh read the layer
  team of each seen repo of that org once a day (and again after a CODEOWNERS push to the default branch). Until a
  repo's layer team has been read, the selector leaves its enrollment as it is. A new rule takes effect on the next
  refresh, within about a minute. The parts of a selector all have to match. Explain names the selector that
  enrolled the repo (`enrollment`), with the repo's layer team.
- **Debounce.** `synchronize` events are coalesced per PR for `updateDebounceSeconds` before a round starts. Under
  polling the two-minute interval did this implicitly; under Kafka every push arrives at once. GitHub #308: the
  pending round and its due time are stored on the run (`pending_round_*` columns), shown on the run, queue and runs
  rows and in the GitHub status, capped by `updateDebounceMaxSeconds`, and re-armed from the database at its original
  time when the poller starts.
- **Commands.** Comment commands still go through the poller's claim rows and dedupe. The resolver only decides
  whether a command is allowed: `start: off` refuses it, and `auto`, `label` and `command` accept it. On a tracked
  PR, `/antiphon review` and `/antiphon recheck` are always accepted from a trusted commenter.
- **Re-request review.** A `pull_request/review_requested` event for the posting login or a configured
  bot team uses the sender's repository write permission. An accepted request starts work on the live
  head and clears any pending debounce. The default for an unchanged head is a single reply.
  Set `Review:Polling:ReRequest` to `rerun` to request another iteration on the same commit.

## Event coverage: what we did not understand, and what we missed

The event stream should make polling unnecessary. To get there we need to know where it falls short, in two ways:
events we received but could not use, and changes that polling found but no event told us about. Both are recorded
as **coverage notes** and reported, so the gaps can be closed one by one. This does not depend on the opt-in work
above. It can be built now on the current consumer, dispatcher and poller.

**1. Unrecognised events, and the fallback poll.** Every consumed message gets exactly one outcome:

| Outcome | When |
|---|---|
| `handled` | Mapped to an action and applied. |
| `ignored` | Unused types (`star`, `fork`), irrelevant actions (`pull_request assigned`, `review_request_removed`, `locked`, `milestoned`, `auto_merge_enabled`), requests for other reviewers, a repo outside scope, or a duplicate delivery. Counted only. |
| `unrecognised` | One of: the message cannot be decoded; an event type the engine uses (`pull_request`, `pull_request_review`, `pull_request_review_comment`, `pull_request_review_thread`, `issue_comment`, `push`, and since GitHub #282 `check_run`, `check_suite` and `status`) arrives with an action on neither the handled nor the known-irrelevant list; or a field the mapping needs is missing (no PR number, no head SHA). |

Redacted messages are deliberate ignores. If a recognised action throws before it can be applied,
the existing failed-action counter records the execution error separately from coverage.

An unrecognised event for an in-scope repo is **not dropped**: it triggers a **fallback poll** of that repo,
coalesced to at most one per repo per 60 seconds. The note records whether the fallback poll then changed anything
(started a run, refreshed one, handled a command). An unrecognised event whose fallback poll did change something
is the most useful signal: that event mattered, and it should be mapped.

**2. Missed and late events.** An **event ledger** in memory remembers, per repository, what the stream told us:

- which PRs opened, reopened or left draft;
- each PR's head SHA from `opened` and `synchronize`;
- which PRs closed or merged;
- the comment ids of command comments;
- the latest review, review comment or thread event per PR.

It is bounded, with the oldest entries dropped first.

Whenever a poll pass that the event itself did not trigger acts on something, it asks the ledger whether an event
already covered it. That covers timer, catch-up, manual and fallback passes:

| The poll found | The event that should have covered it |
|---|---|
| A new PR that passes the filters, with no run, so a run started | `pull_request` `opened`, `reopened` or `ready_for_review` (or `labeled` for a label filter) for that PR |
| A run's PR head moved, so the run refreshed | `pull_request` `synchronize` with that head SHA |
| A run's PR closed or merged | `pull_request` `closed` |
| A comment command | `issue_comment` `created` with that comment id |
| An outstanding request for the bot found on the PR timeline | `pull_request` `review_requested` for the same PR, actor, target and timestamp |
| Thread sync found new replies, reviews or resolutions | A review, review comment or thread event for that PR since the last sync |

When no event covered it, the case goes into a **pending miss**. If the matching event arrives within the grace
period (`MissGraceSeconds`, default 300), it is noted as **late**, with how late it was. Otherwise it is noted as
**missed**, with the observed values (head SHA, comment id, the change time where the host gives one) and the
stream's state at the time (healthy, lag, last message time, partitions assigned).

Misses are judged only when the Kafka trigger is enabled, and only for changes made after the consumer last
started. That way a restart, which empties the in-memory ledger, does not produce false misses. A change made while
the consumer was unhealthy is noted with that state, because the cause there is the outage, not the event.

**Merged before review (GitHub #354).** When the stream is behind, a PR can open and merge before its `opened` event is
handled. A start-capable event (`opened`, `reopened`, `ready_for_review`, `labeled`) handled for a PR that is no longer
open, with no run, is decided as if the PR were open. If the rules would have started a review, the decision keeps the
original event (`Opened`, not `Closed`), is `Ignore`, and its reason starts with one of:

- `Merged before review`: the PR merged before Antiphon looked;
- `Merged too fast to review`: it merged within 2 minutes of the event, so no reviewer could have acted on it anyway;
- `Closed before review`: it closed without merging.

The reason goes on with the timings it knows, for example "merged 20 min after the Opened event, handled 35 min after it
merged, 55 min after the event; it would have started a review". A PR the rules would not have started (a draft, an
excluded author, a path rule not matched) keeps its plain ignore. Such PRs can be reviewed after the fact with
`/antiphon review` or a manual start.

**3. Reports.**

- Each note is written to `review_trigger_coverage_note` with: when; kind (`unrecognised`, `fallback_poll`,
  `missed`, `late`); event type and action; repo; PR; reason; delivery id; and details. Notes are pruned after 30
  days.
- Details hold ids, SHAs, timestamps and, for an unrecognised event, the payload's shape: its key paths and value
  kinds. Never comment bodies, titles or any free text.
- Each note is also logged: `missed` as a warning, the rest as information.
- `GET /api/review-triggers/coverage?since=&kind=` returns a grouped report. Each row is kind, event type, action
  and reason, with count, first and last seen, the share of fallback polls that changed something, and up to three
  sample delivery ids and PRs.
- The trigger status (`GET /api/review-triggers`) gains counters for unrecognised events, fallback polls, misses
  and late events. The runs page strip shows them.
- How we use it: each week, take the top rows and either map the event, add its action to the known-irrelevant
  list, or explain the miss (producer filter, retention, outage).

## Explaining a decision

Every decision is stored: repo, PR, head SHA, event, result, reason, the deciding rule (scope, source, revision) and
any locks that applied. It is visible in three places:

- The run page and the PR's row on the runs page, for example "Not reviewed: repo acme/widget is enrolled, start is
  `label` (org acme); PR has no `antiphon:review` label".
- `POST /api/review-triggers/explain` with `{ repo, pr }` (or with facts, for what-if). Its `requests` say what a listed
  team's review request (`teamRequest`), the same request made by GitHub from CODEOWNERS (`codeOwnersRequest`) and a mention
  (`mention`) would do, each with its result, reason and deciding rule, and `startLock` names a lock that makes a narrower
  rule's `start` count for nothing (GitHub #397). It runs the resolver with
  no side effects and returns every scope's contribution.
- A refusal reply on the PR when a command is refused, as now.

A new outbox event, `review.trigger.decided`, carries the same fields, so the Kafka review stream shows skips as
well as runs.

## Data model

- `review_repository`: host, repository id (immutable key), full name, owner, enrolled (bool), enrolled by and when,
  layer team, last event at, PR events in the last 7 days. One row per repo seen, enrolled or not.
- `review_trigger_rule`: id, scope kind (instance, org, team, repo, user), scope key, settings (JSONB, only the
  fields this rule sets), locked fields, revision, author, updated at. A unique index on (scope kind, scope key).
- `review_trigger_decision`: repo, PR, head SHA, event, result, reason, deciding rule and revision, created at.
  Pruned after `RetentionDays`, like the outbox.
- Team membership for author-team rules: a cache of (team, login) to member-or-not with an expiry, filled from a
  code host read and updated by `membership` events on the stream. It is replaced by the `Team` and `Membership`
  entities when section 12 lands.

The dispatcher reads an in-memory snapshot of enrolled repos and rules. It is reloaded when a rule or enrollment
changes, through the same outbox signal, and every minute as a safety net.

## API and UI

- `GET /api/review-triggers/repos?state=enrolled|seen`; `PUT /api/review-triggers/repos/{repositoryId}/enrollment`.
- `GET`/`PUT`/`DELETE /api/review-triggers/rules/{scope}/{key}`, with revision history at `.../revisions`.
- `POST /api/review-triggers/explain`.
- UI:
  - **Repos** page: enrolled and seen tabs, enroll toggle, effective policy, recent decisions.
  - Team settings: the team rule and the repos it applies to.
  - **My review settings**: the user rule.
  - The run page: why this run started, or why the PR has none.

## Worked example

Rules:

- Instance: the defaults, `start: auto` and `updates: auto`.
- Org acme: none.
- Team acme/payments: `allowSkipLabel: false`, locked.
- Repo acme/docs: `start: label`.
- Repo acme/widget: `baseBranches: [main]`.
- User alice: `updates: command`.
- Enrolled repos: acme/widget (layer team payments) and acme/docs (no layer team). acme/tools is not enrolled.

| PR | Result | Deciding rule |
|---|---|---|
| acme/widget, by bob, to main | Run on open; every push a round (debounced) | instance defaults |
| acme/widget, by alice, to main | Run on open; pushes update the run and mark it behind until `/antiphon recheck` | instance for start, user alice for updates |
| acme/widget, by bob, labelled `antiphon:skip`, no reason | Run anyway; the reply asks for a reason | team payments lock on `allowSkipLabel` |
| acme/widget, by bob, `/antiphon skip hotfix, reviewed in pairing` | No run; the reason is on the PR and in team payments' overrides list | PR opt-out with reason, over the team lock |
| acme/widget, to release/1.2 | No run | repo `baseBranches` |
| acme/docs, no label | No run, "label required" | repo acme/docs |
| acme/docs, `/antiphon review` from a member | Run | repo acme/docs (`label` accepts commands) |
| acme/tools, new PR | No run; the repo is listed under seen repos | enrollment |
| acme/tools #9, `/antiphon review` from a member | Run; #9 is now tracked | `commandsOnUnenrolledRepos` |
| acme/tools #7, run started by hand from the UI | Tracked: every push starts a round (debounced), and closes, merges, replies and threads all reach the run | instance `updates: auto`, tracked PR |
| acme/tools #7 after acme/tools is unenrolled | Unchanged: still tracked until its run is closed or merged | tracked PR |

## Phasing

0. **Event coverage** (the section above), on the current consumer, dispatcher and poller. It starts first so the
   reports exist before the stream takes over from polling.
1. **Repo enrollment and the resolver.**
   - Tables, resolver and explain API.
   - `start` and `updates` with the existing filters, at the instance, org, repo and user scopes.
   - The Kafka fast path, with tracked PRs followed regardless of enrollment, `/antiphon review` on unenrolled
     repos, seen repos, debounce, "behind" status and summary lines, and `review.trigger.decided`.
   - Configuration is imported as the read-only layer.
   - This is enough to run org-wide Kafka safely.
2. **Teams and locks.** Layer team on the repo, team rules, the author-team membership cache, locks and
   `allowSkipLabel`, opt-outs with a reason (`/antiphon skip <reason>`, `/antiphon unskip`, the overrides list),
   `/antiphon pause` and `/antiphon resume`.
3. **Repo-owned policy and selectors.** The `triggers:` section in `.antiphon/review/policy.yaml`, the
   topic and custom-property selectors, `enrollBySelector`, and per-scope run budgets (`maxRunsPerDay`, with excess
   PRs moved to `command` and a note; GitHub #273 adds `maxUsdPerDay` and `maxRoundsPerDay`).
4. **Rules inside one repo: files and code owners** (the section below).

## Rules inside one repo: files and code owners (phase 4)

Owner, 2026-12-06: allow overrides within a single repo, both by sets of files and by code owner. For example:
"`docs/**` is never reviewed on its own"; "anything under `services/payments/` gets every push reviewed"; "PRs that
touch code owned by `@acme/payments` are reviewed automatically, as that team asked".

**Path rules.** A repo rule (and an org or team rule) can carry an ordered list of path rules:

```yaml
paths:
  - match: ["docs/**", "*.md"]
    start: off
  - match: ["services/payments/"]
    updates: auto
    updateDebounceSeconds: 30
  - owners: ["@acme/payments"]      # files whose code owners include this team or user
    start: auto
  - owners: ["@acme/platform"]
    ownerPosition: first             # GitHub #271: only files where this team is the first-listed owner
    updates: auto
```

- **Matching** uses the CODEOWNERS syntax and the matcher already in `ReviewCodeOwners`. That matcher follows
  gitignore rules:
  - A pattern with a slash before its end is anchored at the root; a pattern without one matches at any depth.
  - A trailing slash or a folder name covers everything under it.
  - `*` stays within a path segment and `**` crosses segments.
  - The last matching rule wins for each file, and each pattern has a match timeout.

  Patterns are compiled once per rule revision. A path rule matches on `match` patterns, on `owners`, or on both,
  in which case a file must satisfy both.
- **What a path rule can set:** the behaviour fields `start`, `updates`, `updateDebounceSeconds` and `baseMoved`.
  The PR-level filters (drafts, base branches, labels, `includePaths`) stay on the repo rule, so they keep a single
  meaning.

**Code owners.** A file's owners are worked out the way intake already does it: CODEOWNERS at the PR's base SHA
(`.github/`, the root, then `docs/`), then the configured owner fallbacks (`Review:Owners`). The changed files are
taken over the base to head range, and renames count under both paths. Owners are used in three ways:

1. In path rules, as `owners: [...]` above.
2. **Team rules can apply as owners.** `appliesTo: [owners]` makes a team rule apply to every changed file that the
   team owns. It sits beside the layer team and author teams from phase 2. "Review every PR that touches our code"
   is then one team rule, wherever that code lives.
3. **User rules can apply as owners.** `appliesTo: [owners]` on a user rule makes it apply to files that user owns
   directly, not through a team. An example is "always review changes to code I own".

**Owner position (GitHub #271).** A CODEOWNERS line often lists a primary owner and then secondary approvers, for
example `* @acme/payments @acme/platform`. By default (`ownerPosition: any`) an owner matches wherever it is listed on
the file's last matching line. `ownerPosition: first` matches only the first-listed owner, so "files we own" leaves
out files where the team is only a secondary approver. It can be set on a path rule with `owners`, and on a team or
user rule with `appliesTo: [owners]`. Only CODEOWNERS has an order: owners that come from the configured fallbacks
(`Review:Owners`) never match `first`.

**How a PR's settings come out of its files.** Settings are worked out per changed file, then combined:

1. For each changed file, take the rules in order:
   - instance
   - org
   - team rules that apply as owners of that file
   - author-team rules
   - the layer team
   - the repo rule
   - the repo's path rules that match the file (last match wins)
   - user rules that apply as owners of that file
2. Combine the files into one PR value per field: **the most active value any file asks for wins.**
   - For `start`: `auto` beats `label`, which beats `command`, which beats `off`.
   - For `updates`: `auto` beats `command`, which beats `off`.
   - `baseMoved: auto` beats `off`.
   - `updateDebounceSeconds`: the shortest wins.

   So a docs-only PR with `docs/**: start: off` is not reviewed, but a PR that also touches `src/` is.
3. Then apply the PR author's own user rule, then the PR-level labels and commands, as before.

Locks and opt-outs with a reason (phase 2) work across all of this. A locked field still beats more specific path
and owner rules, and a reason still lets a person opt out.

**Explain.** The explain output gains a per-file table: the file, its owners and where they came from, the path rule
that matched, and that file's `start` and `updates`. GitHub #271 adds the file's primary owner (`owners.primary`),
whether the matched path rule's owners matched on the first-listed owner or any owner (`ownerPosition`), and the
owner rules that applied to the file, each with its position (`ownerRules`). It also names the file that decided each PR-level value. The
decision record keeps the deciding file, or the first one when there are many.

**Cost.**
- The changed-file list is already read for path filters; it is cached by PR head.
- CODEOWNERS is read once per base SHA and cached; a file at a commit never changes, so a push keeps it. A push to the
  default branch that may have changed CODEOWNERS drops the default branch's copy (CARD-2575, see the store section of
  [api.md](api.md#on-disk-store-for-cached-remote-data-github-323)).
- None of this runs unless an applicable rule uses `paths`, `owners` or `appliesTo: [owners]`, so repos without them
  cost nothing extra.
- PRs with very many changed files are capped: the first 3,000 files, as the code host lists them. Beyond that the
  decision says the list was cut short.

**Phase 4 work:**
- the `paths` field on rules, with validation and the API;
- the owner lookup for triggers, reusing `ReviewCodeOwners`, with caching;
- `appliesTo: [owners]` for team and user rules;
- the per-file resolver and the "most active wins" combination;
- the per-file explain table;
- UI for editing path rules in the rule editor, and the per-file explain view;
- docs.

## Open questions

Decided (owner, 2026-12-06): add phase 4, with rules inside one repo by file sets (CODEOWNERS/gitignore-style
patterns) and by code owner, including rules that target code owners for automatic reviews.

Decided (owner, 2026-12-05):

- The defaults are `start: auto` and `updates: auto`.
- A PR with a run is tracked, and its events are never dropped because its repo is not enrolled.
- When `updates` holds a round back, the run is still updated and the PR is told it is behind.
- High-trust environment. A person can opt out of a locked rule with a reason, recorded and shown to the locking
  team.
- People can enroll their own repos: anyone with write access or more, or a member of the repo's layer team.
- `/antiphon review` from a trusted commenter starts a run on a PR in a repo that is not enrolled, and the PR is
  then tracked. The instance switch `commandsOnUnenrolledRepos` (default on) turns this off. Step 1 of the Kafka
  path lets PR comments that start with the command prefix through for every repo. Only those comments go further,
  so an unenrolled repo still costs no code host call until someone asks.

No questions are open.

Phase 1a accepts an optional repository full name in an enrollment request for an identity outside the
catalogue. This allows direct enrolment before Phase 1b starts discovering repositories from events.
The server verifies the name and identity through the code host. Repo routes use the URL-encoded,
issuer-qualified identity to keep repository IDs from different code hosts distinct.

Phase 1b posts a short behind summary as a new PR conversation comment when the behind head changes.
The code-host port can post conversation comments but has no operation to edit an earlier summary.
The run's current behind head and timestamp clear when a later round starts.
