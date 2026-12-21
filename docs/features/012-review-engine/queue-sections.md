# Queue and runs list sections (GitHub #281)

The runs list (`/reviews`, sections view) and the review queue (`/review-queue`) group their rows into sections. These are built
in (GitHub #226, #285):

| Key | Section | Order | Default | Holds |
| --- | --- | --- | --- | --- |
| `me` | Mine: waiting for me | 10 | open | GitHub #361: what the viewer must do. Gates assigned to the viewer or asking them for themselves (a named code owner), and the viewer's own PRs (the resolved author, #346, so a bot PR resolved to them counts) that need them: waiting on the author or awaiting fixes, a failed required check, or behind with no round queued. An ask that reached the viewer as a team member, or as the review's starter (the fallback), does not put a run here. `waiting:me-personal` is the same rule. |
| `my-prs` | Mine: waiting for approval | 20 | open | GitHub #288: the viewer's own PRs (`author:@me`) that wait on someone else, with who each waits on. |
| `teams` | Waiting for my teams | 30 | open | One section per team of the viewer's that owns the change, for runs that wait on a person. |
| `other-teams` | Waiting for @org/team | 35 | folded | One section per owner team the viewer is not in, for runs that wait on a person and that none of their teams owns. |
| `anyone` | Unauthored or unowned | 40 | open | GitHub #361: runs that wait on a person that nobody owns: no owner team and no gate team, or an author still unresolved behind a service account (`authored:unknown`). Each row says which is missing and how to fix it (a CODEOWNERS line, a `Requested by:` line); the #362 findings on the run say the same. |
| `fixes` | Awaiting fixes | 70 | folded | Runs waiting for their author's push or recheck, by author. |
| `running` | Running | 72 | folded | Running runs, with the current step (the node, and the item of a fan-out). |
| `queued` | Queued | 74 | folded | Queued runs. |
| `failed` | Failed | 76 | open | Failed runs, with the reason: the failed node and the first line of what it reported. |
| `evals` | Evals and dry runs | 90 | folded | Eval case runs and dry runs, by eval (suite) and variant, each with its run count and cost; no other built-in section shows them. |
| `rest` | Everything else | 100 | folded | What is left: waiting on the bot, waiting for the required checks, approved. |
| `finished` | Finished | 110 | folded | Merged, closed and skipped runs, when **Show finished** is on (it is off by default). |

Any number more can be defined by a query in the review list query syntax ([queue-filters.md](queue-filters.md)), so a team can move bot
PRs, large PRs, a repo's deploys or old runs out of the way, or bring them to the top.

Filter chips apply first: the list is filtered by the chips that are on, then split into sections. A chip that is on by default and
leaves out the same runs as a section (for example `-bot:true` beside a `bot:true` section) leaves that section empty. To fold such runs
away rather than hide them, keep the chip off by default and let the section collect them (GitHub #281).

## Defining sections

`Review:Policy:QueueSections` lists them. It is a live setting: a change applies without a restart.

```yaml
Review:
  Policy:
    QueueSections:
      # Bot PRs (Renovate, Dependabot, the delegate) in one folded section near the bottom.
      - name: Service accounts
        query: "bot:true"
        collapsed: true
        order: 90
      # Large PRs first, without taking them out of the sections below.
      - name: Large PRs
        query: "size:L,XL"
        order: 5
        repeat: true
      # A repo's PRs together.
      - name: Deployments
        query: "repo:acme/deployments"
        order: 20
      # Runs started more than a week ago.
      - name: Stale
        query: "age:>7d"
        order: 95
      # Rename, reorder, fold or hide a built-in section.
      - name: Mine first
        builtIn: me
        order: 1
      - name: Everything else
        builtIn: rest
        hidden: true
```

Each section has:

| Key | Meaning |
| --- | --- |
| `name` | Shown as the section's title. Unique (case is ignored), no commas, at most 60 characters. |
| `query` | The runs it holds, in the review list query syntax. Required unless `builtIn` is set; at most 1,000 characters. |
| `builtIn` | A built-in section's key (`me`, `my-prs`, `teams`, `other-teams`, `anyone`, `fixes`, `running`, `queued`, `failed`, `evals`, `rest` or `finished`): this row sets that section's name, order, folding and hiding. It takes no `query` and no `repeat`, and each built-in can be listed once. |
| `order` | Where it sits, -1,000 to 1,000, lowest first; equal orders keep the listed order, built-in sections first. Unset is 60. The built-in sections' orders are in the table above. |
| `collapsed` | Starts folded. **Everything else** starts folded unless a row says otherwise. |
| `hidden` | Starts hidden: listed only in the "hidden sections" line under the list. |
| `repeat` | A run in this section is also placed in the sections after it. |

The org and team policy layers (GitHub #160) add sections with a `queueSections` list of the same shape. A viewer gets the
instance's, then those of the org layer of each org they have a team in, then those of each of their team layers. A row replaces
an earlier one of the same name (a `builtIn` row replaces the earlier row for that built-in, whatever its name);
`{ name: Stale, $delete: true }` removes one; `queueSections: { $replace: [...] }` starts the list over. A section that would not
work refuses startup in the instance list and is skipped, with a warning, in a layer.

GitHub #302: the bundle layers (`Review:Layers`, GitHub #174) count too, read from the top-level `policy` of their
`policy.yaml` in the order a run reads them: each stored org layer, then the org bundle (every viewer gets it, as every repo
does), then for each of the viewer's teams its stored layer and then its bundle (its `Review:Layers:Teams` entry, its slug's or
the `default` template's). A bundle's policy is kept for `Review:Layers:PolicyCacheSeconds` (300 by default), so an edit to the
bundle repo shows within that time. The stored org and team layers, and the team bundles, need the viewer's teams: from
`Review:Viewers:<login>:Teams` or the GitHub org team sync (GitHub #235). With neither, a viewer gets the instance's sections and the
org bundle's only.

## Where a run is placed

Sections are tried in order. A run goes to the first section whose query matches it; a `repeat` section keeps it and lets it go
on to the next match. A run no section took goes to the first built-in section that fits, in this order:

1. **Evals and dry runs** for an eval case run or a dry run (`kind:eval` or `kind:dry-run`), so no live section shows them;
2. **Mine: waiting for me** when it waits on the viewer for themselves (GitHub #361, above);
3. **Failed**, then **Finished** (merged, closed or skipped);
4. for a run that waits on a person: **Mine: waiting for approval** when the viewer wrote it; else **Unauthored or unowned** when nobody owns it (GitHub #361);
   else the section of each of the viewer's teams it waits on (the gate's team first, else the owner teams); else the section of each owner team
   (**Waiting for @org/team**, folded: the viewer is not in it);
5. **Awaiting fixes** (it waits on its author), **Running**, **Queued**, or **Everything else**.

A hidden section keeps its runs: they are not shown elsewhere. A built-in section with a query to match is the same runs as a list
filter: `waiting:@org/team` (a person on that owner team), `status:awaiting-fixes`, `status:running`, `status:queued`,
`status:failed`, and `kind:live`, `kind:eval` or `kind:dry-run`.

Each run on `GET /api/review-runs` and `GET /api/review-queue` carries `sections`: the keys of every section whose query matches
it, in section order. A section's key is `s:<name>` for a configured section, `my:<name>` for a viewer's own, the built-in's name
(`me`, `teams`, `fixes`, ...), `team:<org/team>` for one of the viewer's teams and `other-team:<org/team>` for another owner team,
all lower case.

On the queue page the configured sections are listed above the queue table when their order is below **Everything else**'s, and
below it otherwise; the table holds the items no section took.

## Folding, hiding and your own sections

Each section's header folds it, and its eye button hides it; the "hidden sections" line under the list shows one again. These
choices are kept for the viewer, so they survive a reload and another browser. The URL holds them too, while they differ from the
configured defaults: `?collapsed=me,s:service accounts` and `?hidden=rest` (`none` for none), so a link opens the same view. A
page opened without them takes the viewer's remembered choices. A team's section that has no choice of its own takes the
**Waiting for my teams** one, and another team's section the `other-teams` one.

**Add section**, next to the view switch on the runs list and under the filter bar on the queue, saves a section of the viewer's
own: a name, a query (it starts with the page's search box) and whether it repeats. Each viewer may keep 30. They are listed after
the configured sections of the same order, marked "yours", and can be deleted from their header.

## Ignoring a pull request (GitHub #344)

A person can ignore a pull request they will never act on (another team's roll-out owned by a dozen teams, a "DO NOT MERGE" draft, a
PR a teammate has taken). It leaves **their** sections and stays visible to everyone else. The ignore is per pull request, not per
run, so a new round or a new run of the same pull request stays ignored.

- **Ignore** is an eye button on each row of the runs list sections, the runs grid and the review queue (shown on hover or focus),
  and the **I** key on a focused row. The run page header has **Ignore** / **Un-ignore**. Tick several rows (shift-click picks the
  rows between) to ignore or un-ignore them together.
- **Each section** hides the viewer's ignored PRs by default, and its header says how many it left out: `Waiting for me 6 (+3 ignored)`.
  A three-way control on the header (shown while the section has ignored PRs, or is set otherwise) switches it to **Show ignored**
  (the rows come back dimmed, with an eye-off marker) or **Only ignored**. The choice is kept per person and per section, like folding
  and hiding; a team's section without one takes the **Waiting for my teams** one. The review queue's table has the same control
  (key `queue`). A search with `ignored:` (`ignored:me`, `-ignored:me`) decides for itself: the sections then show what it matches.
- **Ignored by me (N)** under the sections lists every ignored PR on the page, each with Un-ignore.
- **Who ignores it.** A row others ignore carries a small muted `N ignores` chip and a light tint; hovering or focusing the chip lists
  each person and when they ignored it. The run page header shows the same chip.
- **When it comes back.** `Review:Queue:IgnoreUntil` (live) is `gate` by default: a gate opening on the pull request after the ignore
  brings it back. `push` brings it back on new commits, `forever` only on Un-ignore. Under `gate` and `push`, being assigned the open
  gate or named by its ask brings it back too. A PR that came back says why on its row: "back: you were assigned", "back: a new gate
  opened", "back: new commits were pushed", until the person ignores it again or un-ignores it.
- **Digests.** A person's personal chaser digest leaves out the PRs they ignore; team digests are unchanged.

## API

- `GET /api/review-runs?groupBy=sections`: the usual list, plus `groups: [{ key, name, kind, team, order, collapsed, hidden,
  runIds, ignoredMode, ignored }]` in section order (GitHub #344: `ignoredMode` is `hide`, `show` or `only`, and `ignored` how many of
  the section's runs the viewer ignores, left out of `runIds` while hidden; a `q` that names `ignored:` makes `show` the default). `kind` is `section`, `team`, `other-team` or a built-in's key (`me`, `anyone`, `fixes`, `running`,
  `queued`, `failed`, `evals`, `rest`, `finished`); `collapsed` and `hidden` are the viewer's
  choice, else the configured default. Any other `groupBy` is a 400.
- `GET /api/review-queue-sections`: `{ sections: [{ key, name, query, builtIn, order, collapsed, hidden, repeat, source }],
  state: { key: { collapsed, hidden, ignored } } }` (GitHub #344: `ignored` is `show` or `only`; absent is `hide`). `source` is `built-in`, `instance`, `org:<org>`, `team:<org/team>` or `mine`.
- `PUT /api/review-queue-sections` with `{ personal?: [{ name, query, order?, repeat? }], state?: { key: { collapsed?, hidden?,
  ignored? } } }`: the viewer's own sections and choices; a part left out keeps what is stored, and a choice with nothing set is
  dropped. An `ignored` that is not `hide`, `show` or `only` is a 400. A section
  that would not work is a 400 `invalid_query` naming it. Returns the `GET` shape.
