# Queue filters and the review list query (GitHub #280)

The review queue (`/review-queue`) and the runs list (`/reviews`) take one query language, GitHub-search style. Type it in the
search box, or turn on a named filter chip; the chips and the box are combined into one query that the server reads
(`q=` on `GET /api/review-runs` and `GET /api/review-queue`), so a link, a reload and the API return the same rows.

## Syntax

- Terms are ANDed: `author:dana label:bug` is both.
- `OR` (in capitals) between terms is either: `author:dana OR author:lee`.
- Parentheses group: `(author:dana OR author:lee) blocker:>0`.
- A leading `-` negates a term or a group: `-author:*[bot]`, `-(status:merged OR status:closed)`.
- A comma-separated value is any of them: `size:L,XL`, `status:at-gate,awaiting-merge`.
- `*` is any run of characters and `?` one character, in logins, repos, orgs and labels: `repo:acme/*`, `label:needs-*`.
- `"double quotes"` keep spaces: `"lease timeout"`.
- Any other word is free text: it matches the title, the head branch, the repo or the author, and `#123` (or `123`) the PR
  number.
- Qualifier names ignore case; values ignore case.

A query that does not read is refused with a 400 (`code: invalid_query`) naming what is wrong and where, for example
`Unknown qualifier 'nope:'. Use one of: author:, repo:, ... (at character 1)`. The UI shows it under the search box. An unknown
qualifier or value is an error, never free text, so a typo cannot silently match everything.

## Qualifiers

| Qualifier | Values | Example | Matches |
|---|---|---|---|
| `author:` | a login (`*` and `?` are wildcards), `@org/team`, `@my-teams` or `@me` | `-author:*[bot]` | The pull request's author: for one a service account opened, the person resolved behind it (GitHub #346; see [Service accounts](#service-accounts)), so `-author:*[bot]` keeps an agent's pull request that resolved to a person. `@org/team` is the team's members (the GitHub org sync, with manual overrides); `@my-teams` the members of your teams. `@name` with no org is a known team's slug, else the login (a stray `@`, which used to match nothing). |
| `repo:` | `owner/name` or a name, wildcards allowed | `repo:acme/*` | The repository; a value without `/` matches the name under any owner. |
| `org:` | an owner, wildcards allowed | `org:acme` | The repository's owner (organization or user). |
| `owner:` | a login, `@org/team`, `@my-teams` or `none` | `owner:@acme/payments` | A code owner of the changed paths. A bare team slug (`@payments`) matches that slug in any org. `none` (GitHub #361): no owner team resolved. |
| `authored:` | `resolved` or `unknown` | `authored:unknown` | GitHub #361: whether a person is known behind the pull request: `resolved` (a person opened it, or author resolution (#346) named one) or `unknown` (a service account opened it and resolution named nobody). |
| `label:` | a label, wildcards allowed | `label:needs-*` | A label on the pull request, as intake last read it. |
| `status:` | `open`, `queued`, `running`, `awaiting-fixes`, `at-gate`, `approved`, `awaiting-merge`, `awaiting-checks`, `merged`, `closed`, `failed`, `skipped-budget` | `status:at-gate` | The run's status; `open` is any status that is not finished. |
| `gate:` | `approval`, `human-review`, `merge`, `disputed`, `learn` or `any` | `gate:merge` | The kind of the run's open gate. |
| `waiting:` | `me`, `me-personal`, `my-team`, `anyone`, `author`, `bot` or `@org/team` | `waiting:me` | Who the run waits for: `me` (its gate is assigned to you, asks you, or you are the author it waits for), `me-personal` (GitHub #361: the queue's "Mine: waiting for me": a gate assigned to you or asking you as a named code owner, or your own PR that needs you: waiting on you, awaiting fixes, a failed required check, or behind with no round queued; a team member's ask or the starter fallback is not personal), `my-team` (a person, on an owner team you are in), `anyone` (a person), `author`, `bot`, or `@org/team` (GitHub #285: a person, on that owner team; a short `@team` name matches too). |
| `kind:` | `live`, `eval` or `dry-run` | `-kind:eval,dry-run` | GitHub #285: what the run is: `live` (a review of a pull request that posts), `eval` (an eval case run) or `dry-run` (a dry run that is not an eval). The runs list keeps eval and dry runs in their own section. |
| `severity:` | `blocker`, `major`, `minor` or `nit` | `severity:blocker,major` | The run has an open finding of this severity. |
| `open:` | a number: `N`, `>N`, `>=N`, `<N`, `<=N` or `N..M` (both ends included) | `open:>0` | The number of open findings. |
| `blocker:` | a number, as `open:` | `blocker:>0` | The number of open blockers. |
| `round:` | a number, as `open:` | `round:>3` | The review round. |
| `cost:` | dollars, as `open:` (`$` optional) | `cost:>5` | What the run has spent, in USD (actual plus estimated). |
| `age:` | a duration with a unit (`m`, `h`, `d` or `w`), as `open:` | `age:<7d` | The time since the run started. |
| `draft:` | `true` or `false` | `draft:false` | The pull request is a draft (as intake last read it). |
| `openedby:` | as `author:` | `-openedby:renovate*` | GitHub #346: the account that opened the pull request: the author, or the service account when the author was resolved. `-openedby:renovate*` drops dependency bots without dropping agent-opened pull requests a person answers for. |
| `bot:` | `true` or `false` | `bot:true` | The author is a service account: a login matching `Review:RunsList:ServiceAccounts` (GitHub apps, `*[bot]`, by default). |
| `size:` | `XS`, `S`, `M`, `L` or `XL` | `size:L,XL` | The size bucket of the counted changed lines (GitHub #137: XS under 10, S under 50, M under 250, L under 1000, XL above). |
| `checks:` | `passed`, `pending`, `failed`, `none`, `off` or `unknown` | `checks:failed` | GitHub #283: the required checks on the head as the run last read them at `await-checks` (GitHub #282). `none`: nothing is required; `off`: `WaitForChecks` is off; `unknown`: not read on this head yet (the run has not reached the wait, or a push moved the head), or could not be read (`CI unknown`, GitHub #333). For a run behind the PR head whose reviewed head could not be read, the latest head's checks count (GitHub #333). |
| `clean:` | `true` or `false` | `clean:true` | GitHub #283: no open finding above the bar (below-bar and advice findings left out) and every required check passed on the head; the row's ✅ clean mark. |
| `behind:` | `true` or `false` | `behind:true` | GitHub #284: the pull request moved on past the reviewed head and the review has not caught up (a push or a recheck is due). |
| `paused:` | `true` or `false` | `paused:true` | GitHub #297: automatic re-review is paused on the pull request (Pause on the run page, or `/antiphon pause`); pushes start no round until it resumes. Use `paused:true behind:true` to find paused reviews with new commits or `-paused:true` to hide paused reviews. |
| `pending:` | `true` or `false` | `pending:true` | GitHub #308: a push is waiting for its debounced round (`updateDebounceSeconds`); the row's timer shows when it starts. |
| `ignored:` | `me` or a login (wildcards allowed) | `-ignored:me` | GitHub #344: the person ignores the pull request in their review queue (and still does, per `Review:Queue:IgnoreUntil`). Sections leave out what the viewer ignores by default; a search that names `ignored:` decides for itself. |
| `ignores:` | a number, as `open:` | `ignores:>2` | GitHub #344: how many people ignore the pull request, so a team can see what everybody is ignoring. |
| `hostapproved:` | `true` or `false` | `hostapproved:true` | GitHub #333: a person who may decide the open gate approved the pull request on the code host, and the gate shows it (`Review:Policy:AcceptHostApproval` `flag`, an earlier head, or a decision that was refused; a dismissed review no longer counts). Use `owner:@acme/payments hostapproved:true` for PRs that need a click, not a review. |

Labels, the draft flag and the size are stored on the run's subject by intake (each round re-reads them); a run from before
GitHub #280 has no labels and no size until its next round.

## Named filter chips

`Review:Policy:QueueFilters` lists chips the UI offers above the queue and the runs list:

```yaml
Review:
  Policy:
    QueueFilters:
      - name: Hide bots
        query: "-author:*[bot]"
        default: on        # on or off: whether the chip starts on
        icon: robot        # optional: robot, user, users, alert, clock, star, flag, filter
      - name: Blockers
        query: "blocker:>0"
```

The org and team policy layers (GitHub #160) add chips with a `queueFilters` list of the same shape. A viewer is offered the
instance's chips, then those of the org layer of each org they have a team in, then those of each of their team layers. A
row replaces an earlier one of the same name; `{ name: Stale, $delete: true }` removes one; `queueFilters: { $replace: [...] }`
starts the list over. Each chip needs a unique name (no commas: the URL keeps the chips that are on, comma-separated), a
query that reads, and `on` or `off`; a layer row that does not is skipped with a warning, and the instance list refuses
startup.

GitHub #302: the bundle layers (`Review:Layers`, GitHub #174) count too, read from the top-level `policy` of their
`policy.yaml` in the order a run reads them: each stored org layer, then the org bundle (every viewer gets it, as every repo
does), then for each of the viewer's teams its stored layer and then its bundle (its `Review:Layers:Teams` entry, its slug's or
the `default` template's). A bundle's policy is kept for `Review:Layers:PolicyCacheSeconds` (300 by default), so an edit to the
bundle repo shows within that time. The stored org and team layers, and the team bundles, need the viewer's teams: from
`Review:Viewers:<login>:Teams` or the GitHub org team sync (GitHub #235). With neither, a viewer gets the instance's chips and the
org bundle's only.

Each viewer may also save their own filters (the bookmark button next to the search box saves the box's query under a name),
and the chips they turned on or off are remembered for them. The URL holds the chips that are on (`?chips=Hide bots,Blockers`,
`?chips=none` for none) while they differ from the configured defaults; a page opened without it takes the viewer's remembered
choice. The search box is `?q=` on both pages.

## Service accounts

`Review:RunsList:ServiceAccounts` (a list of login globs) is what `bot:true` matches. Unset, it is GitHub apps (`*[bot]`). A
blank entry refuses startup.

GitHub #346: a pull request a service account opened is attributed to the person behind it at intake (design 11.5): a
`Requested by:` line, a human `Co-authored-by` trailer, the commit authors, the owner of the card in the title or branch, or the
branch prefix. Its `author:` is then that person and `openedby:` the service account; `bot:` tests the author, so it no longer
matches a resolved pull request. When nothing names anyone the author stays the service account (`authorResolvedBy: unknown`). The
settings are under `Review:Authors` ([getting-started.md](getting-started.md)); `Review:Authors:ServiceAccounts`, when set, replaces
this list for resolution only.

## API

- `GET /api/review-runs?q=<query>` and `GET /api/review-queue?scope=Mine|Teams|All&q=<query>`: the rows the query matches. With
  `active=true`, the runs list's `finished` count counts the finished runs the query matches.
- `GET /api/review-queue-filters`: `{ filters: [{ name, query, defaultOn, icon, source }], saved: [...], on: { name: bool },
  qualifiers: [{ qualifier, values, example, meaning }] }`. `source` is `instance`, `org:<org>`, `team:<org/team>` or `mine`.
- `PUT /api/review-queue-filters` with `{ saved?: [{ name, query, default }], on?: { name: bool } }`: the viewer's own filters
  (at most 50) and toggles; a part left out keeps what is stored. A filter that would not work is a 400 naming it.
