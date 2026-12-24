# View state in the URL (GitHub #265)

A copied link, a reload and back or forward show the same screen. The rule for every route: the URL holds each piece of
view state that differs from the route's default, and nothing that equals it. Components read the state from the URL and
write changes back with `replace`, so a toggle adds no history step. An unknown or unreadable value reads as the default,
so old and hand-edited links keep working. The BYOA copy prompt lists the same parameters ("view state in the address").

The helpers are in `client/src/shared/useUrlState.ts`: `useUrlFlag` (written `1`, or `0` when the default is on),
`useUrlEnum`, `useUrlText`, `readUrlList` and `useSetUrlParam`.

## Parameters by route

| Route | Parameter | Meaning |
|---|---|---|
| `/reviews/{id}` (run) | `tab` | `findings` (default), `trace`, `config`, ... |
| | `finding` | the selected finding; selecting one writes its key (an item is written by identity, even when it is the first) |
| | `sessions=1` | Trace: Include sessions |
| | `content=1` | Trace: Show content |
| | `view=waterfall` | Trace: the waterfall instead of the tree |
| | `waits=hide` | Trace: Hide waits (#215) |
| | `layout=cost` | Trace: the cost layout (#216) |
| | `search` | Trace tree: the span search text |
| | `errors=1` | Trace tree: Errors only |
| | `span` | Trace tree: the selected span (its span id); an id the trace does not have selects the first span |
| | `collapsed` | Trace tree and waterfall share a comma-separated list of collapsed parent span IDs. `all` collapses every parent. IDs after `all,` identify reopened parents. |
| `/reviews/{id}/deck` | `#/N` | the deck slide (#221) |
| `/reviews/{id}/executions/{e}/transcript` | `attempt`, `step`, `view=tree` | the attempt, the open step, and the tree in place of the steps (#199) |
| `/reviews` (runs list) | `status` | status chips, comma-separated |
| | `humans=1`, `deep=1` | waiting on humans; round 3 or later |
| | `model`, `repo`, `q` | model filter (comma-separated), repository, search text |
| | `view=board` | the board instead of the table |
| | `group=flat` or `group=sections` | the layout; beats the choice stored in this browser (#226) |
| | `gate`, `finished`, `eval`, `suite`, `case`, `variant` | gate filter (#90), show finished (#116), eval labels (#165) |
| `/boards/{id}` | `card` | the open card |
| | `q`, `state`, `imp`, `urgent=1`, `labels`, `archived=1` | search and filters |
| `/settings` | `tab` | the settings tab |
| | `project` | Concurrency: the project scope |
| | `scope`, `q`, `overridden=1` | Configuration: the override scope (`runner:*`, `runner:<id>`), filter, overridden only (#264) |

The run trace starts fully expanded. Expanding the last closed parent or choosing **Expand all** removes `collapsed`.
Both views ignore unknown IDs, duplicate entries and spans without children.

The runs list's filters also live in the review UI store, so they survive opening a run and coming back: an address that
changes from outside (a link, back or forward) fills the store, and a filter changed on the page is written to the address.

## Not yet

- Expanded and collapsed sections (board columns and bands, the runs list's section collapse, workflow sections) stay in
  the page or this browser.
- Pages not listed here keep only the parameters they had before #265.
