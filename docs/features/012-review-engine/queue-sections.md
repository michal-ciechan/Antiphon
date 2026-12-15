# Queue and runs list sections (GitHub #281)

The runs list (`/reviews`, sections view) and the review queue (`/review-queue`) group their rows into sections. Four are built
in: **Waiting for me**, **Waiting for my teams** (one section per team), **Waiting for anyone** and **Everything else**. Any number
more can be defined by a query in the review list query syntax ([queue-filters.md](queue-filters.md)), so a team can move bot
PRs, large PRs, a repo's deploys or old runs out of the way, or bring them to the top.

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
| `builtIn` | `me`, `teams`, `anyone` or `rest`: this row sets that built-in section's name, order, folding and hiding. It takes no `query` and no `repeat`, and each built-in can be listed once. |
| `order` | Where it sits, -1,000 to 1,000, lowest first; equal orders keep the listed order. Unset is 60. The built-in sections are 10 (me), 30 (teams), 40 (anyone) and 100 (rest). |
| `collapsed` | Starts folded. **Everything else** starts folded unless a row says otherwise. |
| `hidden` | Starts hidden: listed only in the "hidden sections" line under the list. |
| `repeat` | A run in this section is also placed in the sections after it. |

The org and team policy layers (GitHub #160) add sections with a `queueSections` list of the same shape. A viewer gets the
instance's, then those of the org layer of each org they have a team in, then those of each of their team layers. A row replaces
an earlier one of the same name (a `builtIn` row replaces the earlier row for that built-in, whatever its name);
`{ name: Stale, $delete: true }` removes one; `queueSections: { $replace: [...] }` starts the list over. A section that would not
work refuses startup in the instance list and is skipped, with a warning, in a layer.

## Where a run is placed

Sections are tried in order. A run goes to the first section whose query matches it; a `repeat` section keeps it and lets it go
on to the next match. A run no section took goes to the built-in sections: **Waiting for me** when it waits on the viewer,
**Waiting for my teams** (the team's section) when it waits on one of their teams, **Waiting for anyone** when it waits on a
person, and **Everything else** otherwise. A hidden section keeps its runs: they are not shown elsewhere.

Each run on `GET /api/review-runs` and `GET /api/review-queue` carries `sections`: the keys of every section whose query matches
it, in section order. A section's key is `s:<name>` for a configured section, `my:<name>` for a viewer's own, the built-in's name
(`me`, `teams`, `anyone`, `rest`) and `team:<org/team>` for one team's section, all lower case.

On the queue page the configured sections are listed above the queue table when their order is below **Everything else**'s, and
below it otherwise; the table holds the items no section took.

## Folding, hiding and your own sections

Each section's header folds it, and its eye button hides it; the "hidden sections" line under the list shows one again. These
choices are kept for the viewer, so they survive a reload and another browser. The URL holds them too, while they differ from the
configured defaults: `?collapsed=me,s:service accounts` and `?hidden=rest` (`none` for none), so a link opens the same view. A
page opened without them takes the viewer's remembered choices. A team's section that has no choice of its own takes the
**Waiting for my teams** one.

**Add section**, next to the view switch on the runs list and under the filter bar on the queue, saves a section of the viewer's
own: a name, a query (it starts with the page's search box) and whether it repeats. Each viewer may keep 30. They are listed after
the configured sections of the same order, marked "yours", and can be deleted from their header.

## API

- `GET /api/review-runs?groupBy=sections`: the usual list, plus `groups: [{ key, name, kind, team, order, collapsed, hidden,
  runIds }]` in section order. `kind` is `section`, `me`, `team`, `anyone` or `rest`; `collapsed` and `hidden` are the viewer's
  choice, else the configured default. Any other `groupBy` is a 400.
- `GET /api/review-queue-sections`: `{ sections: [{ key, name, query, builtIn, order, collapsed, hidden, repeat, source }],
  state: { key: { collapsed, hidden } } }`. `source` is `built-in`, `instance`, `org:<org>`, `team:<org/team>` or `mine`.
- `PUT /api/review-queue-sections` with `{ personal?: [{ name, query, order?, repeat? }], state?: { key: { collapsed?, hidden? } } }`:
  the viewer's own sections and choices; a part left out keeps what is stored, and a choice with nothing set is dropped. A section
  that would not work is a 400 `invalid_query` naming it. Returns the `GET` shape.
