# Review chasers (GitHub #284)

PRs stall in two places: clean ones wait for a person to approve or merge, and ones with open findings wait for their author. A
**review chaser** is a short scheduled message that lists them, so nobody has to open the queue to see them.

- The **team digest** goes to each owning team's chat channel. It lists the team's clean PRs (no open finding above the bar, every
  required check passed; GitHub #282, #283) that wait at an approval, human-review or merge gate, or for the merge. The oldest wait
  comes first.
- The **personal digest** goes to each author's linked chat accounts as a direct message. It lists their PRs whose next step is theirs:
  open findings to fix or answer, a disputed finding, a question addressed to them, a failed required check, a merge gate they can
  merge, or a PR that moved on past the reviewed head (push or recheck). A PR the author ignores in their review queue (GitHub #344,
  [queue-sections.md](queue-sections.md#ignoring-a-pull-request-github-344)) is left out while the ignore holds.

Each digest is a review list query ([queue-filters.md](queue-filters.md)). The message links to the runs list filtered by that query,
so the page shows the same list as the message:

| Digest | Query |
| --- | --- |
| Team | `owner:@org/team clean:true (gate:approval,human-review,merge OR status:awaiting-merge)` |
| Personal | `author:@me (waiting:me OR checks:failed OR gate:merge OR behind:true)` (the link opens it as the author, so `@me` is them) |

Excluded authors and repositories are added as `-author:` and `-repo:` terms. PRs that have waited less than `MinWaitHours` are listed
on the page but left out of the message.

```
**Review chaser for acme/payments: 3 PRs ready, waiting for an approval or a merge** (oldest first)
- acme/api#41 · Add the ledger · waiting 2d · needs @acme/payments approval (touches the payments API) · [run](https://antiphon.example/reviews/…)
- acme/api#57 · Bump the client · waiting 1d · approved, waiting for the merge · [run](…)
+1 more
All of them: https://antiphon.example/reviews?q=owner%3A%40acme%2Fpayments%20clean%3Atrue%20…

**Your review actions: 2 PRs**
My actions: https://antiphon.example/reviews?q=author%3A%40me%20%28waiting%3Ame%20…
- acme/api#62 · Fix the retry · 1 blocker, 1 major open · [open](…)
- acme/web#9 · Red CI · CI failed: lint · [open](…)
```

Digest and nudge messages name a person as `Name (@login)` when a display name is known, for example `needs Lee Park (@lee) approval`, and as `@login` otherwise (CARD-2577).

## Turning them on

Setting `Review:Policy:Chasers` turns on both digests by default. **Every owning team gets a team digest even if you set only
`Personal`.** Without that instance setting, personal digests are off and an org or team policy layer that sets `chasers` turns on
the team digest for its own teams only. GitHub #302: that includes the bundle layers
(`Review:Layers`, GitHub #174): the `chasers` in the top-level `policy` of the org bundle's or a team bundle's `policy.yaml`, read
after the stored org or team layer (stored org, org bundle, stored team, team bundle; a later key wins). The digest goes to the owner
teams of the open runs, the teams with a channel, the teams whose stored layer sets chasers and the teams `Review:Layers:Teams` names
as `org/team` whose bundle does (a team that only the `default` template covers is reached through its runs). A bundle's policy is kept
for `Review:Layers:PolicyCacheSeconds` (300 by default). Every key is optional:

```yaml
Review:
  Policy:
    Chasers:
      Team:
        Times: ["09:30"]            # local times (HH:mm); two or more for twice daily
        Days: Mon-Fri               # Mon-Fri, Daily, Weekends, or names and ranges such as Mon,Wed,Fri
        TimeZone: Europe/London     # IANA or Windows name; UTC by default
        Channel: slack:C0123ABC     # provider:conversationId, for every team
        Channels:                   # or per team
          acme/payments: teams:19:abc@thread
        MinWaitHours: 4
        ExcludeAuthors: ["svc-dependency-bot", "*[bot]"]
        ExcludeRepos: ["acme/sandbox-*"]
        QuietWhenEmpty: true
        MaxLines: 10                # then "+N more"
        MentionOwners: false        # add "cc @owner" for the code owners who could approve
        RepeatAfterHours: 20        # the same list is not sent again sooner
      Personal:
        Times: ["09:30", "15:30"]
        Days: Mon-Fri
        MinWaitHours: 2
```

A team layer (`PUT /api/review-policy/layers/team/acme%2Fpayments`, or the layer editor) sets its own team digest key by key, for
example `{ "chasers": { "team": { "channel": "slack:CPAY", "timeZone": "America/New_York" } } }`. A `channel` set in the team layer
wins over the instance's `Channels` entry. `{ "chasers": { "team": { "off": true } } }` in an org or team layer opts that org or team out.

Schedules are typed (times on days in a time zone), as every schedule in Antiphon is (CARD-0057 D2: no cron).

### Limit digests to selected teams (GitHub #304)

To send personal digests to members of two teams and keep team digests off by default, set the following at the instance.

```yaml
Review:
  Policy:
    Chasers:
      Team:
        Enabled: false
      Personal:
        Teams: ["acme/payments", "acme/platform"]
        ExcludeAuthors: ["svc*"]
```

`Personal:Teams` selects authors who belong to **any** listed team. Antiphon uses synced membership with manual overrides.
Use full `org/team` names. Matching ignores case and accepts a leading `@`. Omitting the list or leaving it empty keeps all authors
eligible. A listed team with no known members contributes nobody. Members can receive actions for their PRs in shared repositories
regardless of who owns the PR. Author exclusions and personal opt-outs still apply. Authors outside the list get neither a direct
message nor a personal `review.digest.ready` event.

To enable a team digest as well, add `enabled: true` to `chasers.team` in each wanted team's layer, for example
`{ "chasers": { "team": { "enabled": true, "channel": "slack:CPAY" } } }`. An existing layer with only a channel or schedule
inherits `Team:Enabled=false` and stays off. The personal list and the team digest switches are independent.

### Turn personal digests on or off from a layer (GitHub #304 follow-up)

An org or team layer (stored, or the bundle's `policy.yaml`) can switch the personal digest for its own members, without the
instance setting and without a list to keep in step:

- `{ "chasers": { "personal": { "enabled": true } } }` turns it on for the team's members (an org layer: the members of its teams);
- `{ "chasers": { "personal": { "enabled": false } } }` or `{ "personal": { "off": true } }` turns it off for them.

For each of a person's teams, its layers are read widest first (stored org, org bundle, stored team, team bundle) and the last one
that sets `enabled` or `off` decides. When their teams disagree, on wins: one team that turns it on is enough. Without a layer that
says, the instance decides as above (`Review:Policy:Chasers` set, `Personal:Enabled` not false, and a member of `Personal:Teams` when
it lists any). Only the switch comes from a layer: times, days, `MinWaitHours` and `ExcludeAuthors` stay the instance's `Personal`
settings (the defaults when it is not set), and each person's opt-out and time zone still apply. A layer whose `chasers` only sets
`personal` leaves its team digest alone.

### Team digest sections (GitHub #333)

The default team digest lists only clean PRs, so a PR that waits on the team but is not clean (open minors, CI unknown, new
commits) is not in it, even at a gate only the team can decide. `sections` lists the digest's sections instead, each a review list
query in which `@team` stands for the team:

```yaml
chasers:
  team:
    sections:
      - title: Ready, waiting for an approval or a merge
        query: "owner:@team clean:true (gate:approval,human-review,merge OR status:awaiting-merge)"
      - title: Approved on GitHub, Antiphon gate still open
        query: "owner:@team hostapproved:true"
      - title: Waiting for the team to decide a gate
        query: "owner:@team gate:human-review,approval -clean:true"
        maxLines: 5
      - title: "Behind: new commits not reviewed"
        query: "owner:@team behind:true"
```

- A PR is listed in the **first** section it matches, so each PR appears once.
- `ExcludeAuthors`, `ExcludeRepos` and `MinWaitHours` apply to every section. `maxLines` defaults to the chaser's `MaxLines`.
- With `QuietWhenEmpty` (the default) an empty section is left out, and nothing is sent when every section is empty. With it off,
  an empty section says "none".
- A line for a PR that is not clean says what stands in the way, for example `4 minor open, CI unknown, 3 new commits not
  reviewed`. A line for a PR at no gate says the run's step, for example `waiting for the author's fixes`.
- A layer that sets `sections` replaces the whole list. Without it, the digest is the one default list, unchanged.
- At most 10 sections. `Review:Policy:Chasers:Team:Sections` is checked when the settings load: every query must parse, and
  `maxLines` must be 1 to 50. A layer is not checked when it is saved, so a section whose query does not parse says so in the digest,
  and the other sections still go out.
- `hostapproved:true` lists PRs whose open gate shows an approval on GitHub by a person who may decide it
  (`Review:Policy:AcceptHostApproval` `flag`, the default; see getting-started section 7.3). Those PRs need a click, not a review.

The preview and the `review.digest.ready` event carry `sections`, each with its `title`, `query`, `link`, `items`, `total`, its
resolved `maxLines` (the section's own, else the chaser's), and a `problem` when its query does not parse. They also carry the
chaser's resolved `maxLines` and `quietWhenEmpty` (GitHub #345), so a notifier that renders the event itself lists the same number of
lines before "+N more" and shows an empty section as "none" exactly when the layers say so, without parsing `text`.

## Opt-outs

- **A person:** *Inbox > preferences*, "Send me a review chaser" (`PUT /api/asks/preferences { "chasers": false }`). Their own
  time zone there (the quiet hours' zone) also times their digest.
- **An author's PRs:** `ExcludeAuthors` (for example a dependency bot), in either digest.
- **A repository:** `ExcludeRepos`.
- **A team:** `off: true` in its org or team layer, or `Enabled: false` under `Team`.

## When it goes out

A pass runs every minute. For each team and author it takes the latest scheduled time. When that time is newer than the last one the
chaser considered, the digest goes out, but only within 90 minutes of that time: a server that was down at 09:30 does not send the
morning digest at noon, and records the slot as missed. Each scheduled time is considered once. Nothing is sent when:

- the list is empty and `QuietWhenEmpty` is on (the default);
- the list (the same PRs with the same actions) was already sent within `RepeatAfterHours` (20 by default). This way a twice-daily
  chaser does not repeat an unchanged morning list in the afternoon, but chases it again the next morning.

A team without a channel, or an author without a linked chat account, gets no chat message. Their digest still goes out as the
`review.digest.ready` event (on the review event stream, when `Review:Events:Kafka` is on), so an external notifier can render it:

```json
{ "kind": "team", "target": "acme/payments", "at": "…", "total": 3, "query": "owner:@acme/payments …", "link": "https://…/reviews?q=…",
  "items": [{ "runId": "…", "repo": "acme/api", "prNumber": 41, "title": "Add the ledger", "author": "dana", "since": "…",
              "waitingHours": 49.5, "action": "needs @acme/payments approval (touches the payments API)", "link": "https://…/reviews/…" }],
  "sections": [{ "title": "Ready, waiting for an approval or a merge", "query": "…", "link": "…", "items": [ … ], "total": 3, "problem": null,
                 "maxLines": 10 }],
  "maxLines": 10, "quietWhenEmpty": true,
  "text": "**Review chaser for acme/payments: …", "sentTo": ["slack:C0123ABC"] }
```

## Preview

`GET /api/review-chasers/preview?team=org/team` or `?login=dana` (no argument: your own digest) returns the digest as it would go out
now, without sending it:

- the exact `text`, its `items`, `total`, `query` and `link`, and `sections` (GitHub #333): each section's `title`, `query`, `link`,
  `items` and `total`;
- `sendsTo` (the channel, or the linked chat accounts);
- `wouldSend`, and `reason` when delivery is off, the author opted out or falls outside `Personal:Teams`, the list is empty,
  or the same list was sent recently;
- `because` (GitHub #304 follow-up): the key that switched the digest on or off, for example "The team layer acme/payments sets
  chasers.team.enabled: true.", "Review:Policy:Chasers:Team:Enabled is false." or "Review:Policy:Chasers is set, which turns the team
  digest on for every team (Team:Enabled is unset)."; an off team digest's `reason` names it too;
- `nextAt`, the next scheduled time, and `lastSentAt`.

A team you are not in, or another person's digest, needs instance-wide review access.
