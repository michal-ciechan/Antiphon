# Review stats digests (GitHub #298)

The [chasers](chasers.md) list what is waiting. A **stats digest** says how review is going: numbers and trends over a period, with
the change from the previous period of the same length, and a link to the matching stats page.

- The **team digest** goes to each team's chat channel: a short daily one (volume, speed, cost by default) and a full weekly one.
- The **personal digest** goes to a person's linked chat accounts as a direct message: weekly by default, daily on request. It is opt-in
  unless the instance says otherwise.
- Every digest is also a `review.stats.digest` event with the structured numbers, so an external notifier can render it.

## The numbers

A period's PRs are the runs started in it, read exactly as the [#276 cost report](getting-started.md) reads them (dry runs and eval
runs left out). Each run counts under its first code-owner team, so a team's PRs, rounds and cost equal
`GET /api/review-costs/teams?teamBy=owner&team=<org/team>&since=…` over the same window. A person's are the runs they authored
(the `authors` view).

| Section | What it shows |
| --- | --- |
| `volume` | PRs reviewed, rounds, rounds per PR (median and p90), approvals: by the bot (a successful bot approval) or by people (a review or approval gate a person decided Approve; a person's approval wins). |
| `speed` | Hours from the run's start to the end of its first round (the last step of the first iteration numbered 1 or more that started before the round's first gate or wait; the first iteration is the lowest one that reached a gate or wait, or the newest of a run no longer queued or running it, so a round a push retired before its gate or wait is skipped; the close and finish-report steps on iteration 0 and retired reviewers left out), and from there to the approval (median and p90); the human gates decided in the period (a gate a push superseded, or a run close or settled dispute closed with no decision, is not decided) (gate team, else the run's first code-owner team) and their median wait in working hours; how many waited past the 8 working hour SLA (decided ones, plus ones still waiting); the PRs waiting at a human gate past `WaitingHours` working hours at the end of the period. |
| `quality` | Findings raised by severity; the share fixed, deferred, dismissed and disputed; findings people raised that Antiphon missed (imported external threads: a recall signal); candidates the verifier dropped. |
| `cost` | Total, per PR and per round (the runs' stored costs), the three most expensive PRs, and the spend against the schedule's `CostCapUsd`. |
| `hotspots` | (team) The repos and checks with the most findings, and the checks whose findings are often dismissed (at least 3 findings, 30% dismissed): tuning candidates. |
| `people` | (team) The top approvers and gate pick-ups (gates decided, with the median working hours from the gate opening to the decision; no assignment time is recorded), and the authors with the most rounds per PR (at least 2 PRs, a median of 3 or more), worded neutrally. Shown in the weekly digest only unless `People` says otherwise. |
| `handled` | (personal) The gates the person decided and their median pick-up, and their team's median rounds and cost per PR next to theirs. |

Working hours are Monday to Friday 09:00-17:00 UTC, as the queue's SLA.

An **empty period** (no PR, no gate decided, none waiting, nothing handled) sends nothing. Authors in `ExcludeAuthors` are left out of
every digest and of the stats pages.

## Pages

- `/reviews/stats/teams/<org>/<team>` and `/reviews/stats/people/<login>` show the same numbers, by section, each against the previous
  period. The period is in the URL: a digest links `?since=…&until=…`, the page's control sets `?days=1|7|30`.
- The API is `GET /api/review-stats/teams/{org}/{team}` and `GET /api/review-stats/people/{login}` with `days`, or `since` and `until`
  (at most 92 days). They read the runs the viewer may read; the digests read instance-wide.
- A person's profile (`/people/<login>`) links to their stats page.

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
