# Review stats digests (GitHub #298)

The [chasers](chasers.md) list what is waiting. A **stats digest** says how review is going: numbers and trends over a period, with
the change from the previous period of the same length, and a link to the matching stats page.

- The **team digest** goes to each team's chat channel: a short daily one (volume, speed, cost by default) and a full weekly one.
- The **personal digest** goes to a person's linked chat accounts as a direct message: weekly by default, daily on request. It is opt-in
  unless the instance says otherwise.
- Every digest is also a `review.stats.digest` event with the structured numbers, so an external notifier can render it.

## The numbers

A period's PRs are the runs started in it. The [#276 cost report](getting-started.md) supplies the runs, rounds and stored costs,
excluding dry runs and evaluations. Each code-owner team and the resolved layer team see a shared run once, even when the same
team fills both roles. The layer team comes from the intake bundle selection, then the applied team policy, then the repository's
explicit team if neither was recorded. Team stats can overlap. Use `GET /api/review-costs/teams?teamBy=owner&since=…` for totals that
can be added across teams. It assigns each run to its first owner. Personal stats use the runs the person authored.

Changes compare equal periods. A change in a share is in percentage points (`pp`). Lists compare the same repository, check,
person or PR across the displayed rankings, even when its position changes. A missing rank or unavailable measurement has no
delta. Counts can change from zero. Unchanged values have no suffix.

| Section | What it shows |
| --- | --- |
| `volume` | PRs reviewed, rounds, rounds per PR (median and p90), and approvals by the bot or by people. A successful step that posts a bot approval or confirms one already on the same head counts once per run. A host without approval support contributes none. A person's Approve decision on a review or approval gate takes precedence. |
| `speed` | Hours from the run's start to the end of its first round (the last step of the first iteration numbered 1 or more that started before the round's first gate or wait; the first iteration is the lowest one that reached a gate or wait, or the newest of a run no longer queued or running it, so a round a push retired before its gate or wait is skipped; the close and finish-report steps on iteration 0 and retired reviewers left out), and from there to the approval (median and p90); the human gates decided in the period (a gate a push superseded, or a run close or settled dispute closed with no decision, is not decided) and their median wait in working hours; how many waited past the 8 working hour SLA (decided ones, plus ones still waiting); the PRs waiting at a human gate past `WaitingHours` working hours at the end of the period. |
| `quality` | Findings by severity and the shares fixed, deferred, dismissed and disputed. The missed count uses imported threads with a recorded external login, excluding `[bot]` and `system:` actors. A comment linked to an existing finding adds no miss. The section also counts candidates the verifier dropped. |
| `cost` | Total, per PR and per round (the runs' stored costs, or their node sums when larger: GitHub #357), the three most expensive PRs, and the spend against the schedule's `CostCapUsd`. |
| `hotspots` | (team) The repos and checks with the most findings, and the checks whose findings are often dismissed (at least 3 findings, 30% dismissed): tuning candidates. GitHub #335: and the checks people's reactions call noisy (at least 2 negative reactions and a reaction precision under 50%, lowest first): "noisy by reactions: SEED-0004 (3 of 4 reactions negative)". |
| `people` | (team) The top approvers and gate pick-ups (gates decided, with the median working hours from the gate opening to the decision; no assignment time is recorded), and the authors with the most rounds per PR (at least 2 PRs, a median of 3 or more), worded neutrally. Shown in the weekly digest only unless `People` says otherwise. |
| `handled` | (personal) The gates the person decided and their median pick-up, and their team's median rounds and cost per PR next to theirs. |

Working hours are Monday to Friday 09:00-17:00 UTC, as the queue's SLA.

Gate activity follows the assigned team. An unassigned gate follows the run's teams. A team can receive a digest for gates
on older runs even when no run started during the period. For an existing bot approval, the time is when the step confirmed it.

An **empty period** (no PR, no gate decided, none waiting, nothing handled) sends nothing. Authors in `ExcludeAuthors` are left out of
every digest and of the stats pages.

## Pages

- `/reviews/stats/teams/<org>/<team>` and `/reviews/stats/people/<login>` show the same numbers, by section, each against the previous
  period. The period is in the URL: a digest links `?since=…&until=…`, the page's control sets `?days=1|7|30`.
- The API is `GET /api/review-stats/teams/{org}/{team}` and `GET /api/review-stats/people/{login}` with `days`, or `since` and `until`
  (at most 92 days). They read the runs the viewer may read; the digests read instance-wide.
- A person's profile (`/people/<login>`) links to their stats page, and their stats page and personal digest link back to the profile
  (the digest's heading: `([stats](…) · [profile](…))`).
- A one-day or seven-day page uses the daily or weekly schedule's `CostCapUsd`, including when opened from a digest.
  Team pages use the same org and team overrides for the cap and `WaitingHours` as the digest. A zero cap shows dollars spent
  against $0 without a percentage. Other period lengths and schedules without a cap show spend alone.
- Each page charts the period's **trend**: one small column chart each for the PRs reviewed, the findings, the human gates decided and
  the cost, per bucket (4 hours for a period up to two days, a day up to 45 days, else a week), with a readout of the hovered or focused
  column and a table view of every value. The API carries the buckets as `series` (`since`, `until`, `pullRequests`, `rounds`,
  `findings`, `costUsd`, `gatesDecided`; the same numbers as the period's, over each bucket, so they add up to it) and a personal
  report's `profile` link.

## Check value (GitHub #358)

`GET /api/review-stats/checks?team=org/team&repo=owner/name&days=7` (or `since`/`until`) answers, for each check over the period, what it
cost and what it gave back. It covers the runs the viewer may read, the same runs the team stats count (`team`) and the repository
(`repo`). One row per check:

- **Selection:** rounds and PRs whose select step considered the check, and those where it was selected (shadow checks: selected
  for a shadow review).
- **Spend:** reviewer calls and their model cost. An own group's calls belong wholly to its check. A shared or bypass group's calls
  are split equally between its checks, so calls can be fractional and the checks' costs add up to the groups'. A replica's calls
  count toward its original group. A call whose group the round did not record is in `unattributedCostUsd`. Verify, fix-check and
  adjudicator calls are not attributed yet.
- **Findings:** raised, inline, summary, below the bar, and dropped by the verifier. Threads imported from the code host are left out.
- **Outcomes:** fixed, will fix, agreed (accepted), deferred, dismissed, disputed, outdated, open, and open at close (a posted finding
  still open on a merged or closed run).
- **Value:** strict precision (fixed, will fix or agreed, over those plus dismissed, disputed and deferred), pushback rate (dismissed or
  disputed over the same), ignored rate (open at close over posted), and cost per useful finding.
- **Previous:** the same check's selections, cost, useful findings, precision and cost per useful finding in the period before.
- **Flags**, from `Review:Stats:Checks` (live; a threshold of 0 turns its flag off; a negative value or a share outside 0 to 1
  stops startup):

| Key (default) | Flags a check that |
|---|---|
| `CostPerUsefulFindingAbove` (20) | costs more than this many dollars per useful finding, or has spent more than this with no useful finding |
| `SelectedShareAbove` (0.8), `SelectedShareMinPrs` (5) | is selected on more than this share of the PRs that considered it, once at least that many PRs considered it |
| `PrecisionBelow` (0.25), `PrecisionMinSettled` (8) | has strict precision under this, once it has at least that many settled findings |
| `ShadowSpendAbove` (10) | is a shadow check (it never posts) that spent more than this many dollars |

`groups` lists each reviewer group (`own`, `bypass`, `shadow` or `shared`) with its checks, calls and cost. Not built yet: the Checks tab
on the stats page, a "Check value" section in the weekly digest, the figures on the check page, and token-share attribution within a
shared group.

## How replies were read (GitHub #388)

`GET /api/review-stats/replies?team=org/team&repo=owner/name&days=7` (or `since`/`until`) has one row per list of outcomes (`optionSet`, absent for
the built-in list) and first model (absent when that model gave no answer). It is for setting `ReplyIntent:MinConfidence`:

- `escalationRate`: `escalated` of `checked`, the replies below the bar of those a bar applied to.
- `agreementRate`: `agreed` of `judged`. When it is high, the bar may be higher than needed.
- `fixedFlipped`: first read as fixed, and the judge read something else. These are the mistakes the bar caught.
- `judgeFailed`: the judge gave no answer, so the first reading stood.

## Turning them on

Stats digests are off until `Review:Policy:StatsDigests` is set (an empty `StatsDigests: {}` turns on the defaults below), or an org or
team policy layer sets `statsDigests` (that team's digest only). Schedules are typed, as every schedule in Antiphon (CARD-0057 D2: no
cron), so the issue's `"0 9 * * 1-5"` is `Times: ["09:00"], Days: Mon-Fri`:

```yaml
Review:
  Policy:
    StatsDigests:
      Team:
        Daily:  { Times: ["09:00"], Days: Mon-Fri, Sections: [volume, speed, cost] }
        Weekly: { Times: ["09:00"], Days: Mon, Sections: [volume, speed, quality, cost, hotspots, people], CostCapUsd: 250 }
        TimeZone: Europe/London
        Channel: slack:C0123ABC          # provider:conversationId, or per team:
        Channels:
          acme/payments: slack:CPAY
        People: weekly                   # weekly (default), always or never
        WaitingHours: 8                  # "waiting" at the end of the period, in working hours
      Personal:
        Weekly: { Times: ["09:00"], Days: Mon }   # Daily is off unless set
        OptIn: true                      # only people who opted in; false: everyone who did not opt out
        TimeZone: UTC                    # a person's own Inbox time zone wins
      ExcludeAuthors: ["svc-dependency-bot", "*[bot]"]
```

A daily digest covers the 24 hours before its time, a weekly one the 7 days before it. A team layer sets its own team digest key by key
(`{ "statsDigests": { "team": { "channel": "slack:CPAY", "timeZone": "America/New_York" } } }`; a layer's `daily` or `weekly` replaces
that schedule whole). `{ "statsDigests": { "team": { "off": true } } }` in an org or team layer opts it out.

## Opt-in and opt-out

- **A person:** *Inbox > preferences*, "Send me my review stats digest" (`PUT /api/asks/preferences { "statsDigests": true }`; `false`
  opts out even where the instance sets `OptIn: false`). Their Inbox time zone times their digest.
- **A team:** `off: true` in its org or team layer, or `Enabled: false` under `Team`.
- **An author's PRs:** `ExcludeAuthors`.

## When it goes out

A pass runs every five minutes. For each team and person, and each of the daily and weekly digests, it takes the latest scheduled time.
When that time is newer than the last one considered, the digest goes out, but only within 90 minutes of it (as the chasers): a slot
missed while the server was down is recorded as missed, not sent late. A team without a channel, or a person without a linked chat
account, gets only the `review.stats.digest` event (on the review event stream, when `Review:Events:Kafka` is on):

```json
{ "kind": "team", "period": "weekly", "target": "acme/payments", "at": "…", "since": "…", "until": "…",
  "link": "https://…/reviews/stats/teams/acme/payments?since=…&until=…",
  "current": { "volume": { "pullRequests": 12, … }, "speed": { … }, "quality": { … }, "cost": { … }, "hotspots": { … }, "people": { … } },
  "previous": { … }, "truncated": false, "text": "**Review stats for acme/payments, …", "sentTo": ["slack:CPAY"] }
```

## Preview

`GET /api/review-stats-digests/preview?team=org/team&period=weekly` or `?login=dana&period=daily` (no `team` or `login`: your own)
returns the digest that would go out at its next time, without sending it: the exact `text`, the numbers (`stats`), `sendsTo`,
`wouldSend` and `reason` (off, not opted in, opted out, an empty period so far), `nextAt` and `lastSentAt`. The numbers are those so far
in the period that ends at `nextAt`, so with no new activity the digest sent at `nextAt` is the preview's text. A team you are not in,
or another person's digest, needs instance-wide review access.
