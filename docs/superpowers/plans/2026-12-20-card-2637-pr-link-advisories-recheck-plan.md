# CARD-2637: PR link host allowlist, copy paths and deck rel: recheck (recommend close)

Plan stage, task 8e1cbb26. Base: origin/master `5366d37544`. CARD-2537 landed on 2026-12-20, after Review round 3 (01d31c2c) came back clean at
`45ecb85002`. This card collects the three non-blocking notes from CARD-2537 Review round 1 (75de633b, subject f80cff58).

**Outcome: none of the three notes is a defect under the threat model in `docs/project-context.md` (operator decision 2026-11-29).
No code change is planned. Recommendation: close CARD-2637.**

## Ground truth (card assumption vs current master)

| # | Card says | Current master | Class |
|---|---|---|---|
| 1a | `checkedPrUrl` keeps any https host when the path names this repo and number. There is no client allowlist. | True: `client/src/shared/prLinks.ts:64-79`. But every URL it checks comes from the server. `ReviewSubject.Url` is set only from the code host snapshot (`server/Application/Review/ReviewIntake.cs:125-126`, `subject.Url = pr.Url`). That is the GitHub API `html_url` returned by a configured host (`server/Infrastructure/Review/GitHubCodeHost.cs`). Typed intake links resolve only under a configured host's web root, and an unknown host comes back as `UnknownHostLink` (`server/Application/Review/ReviewIntakeTextParser.cs:79-110`, `ReviewIntakeResolver.cs:134`). A look-alike host reaches the client only if a configured GitHub host returns one, or if a signed-in user writes one. | At worst a NOTE: a link shown to a signed-in colleague. No integrity, availability, secret or write-authorization effect. |
| 1b | Full-width letters in a host are folded by the browser. | WHATWG `new URL` applies IDNA mapping, so `ｇithub.com` parses to `github.com`. The folded origin is the real host, so the link goes where it says. | Not a defect. |
| 1c | An Enterprise subject whose URL is unusable is rebuilt on github.com. | True (`prLinks.ts:77-78`). But a configured GHE host's `html_url` is https with path `/<owner>/<name>/pull/<n>` at the host root. `ReviewCodeHostSettings.GitHubWebRoot` (`server/Application/Settings/ReviewCodeHostSettings.cs:60-71`) keeps a path prefix only for a non-standard `.../prefix/api/v3` base URL. So the fallback needs bad server data. The card itself calls the result "a wrong link, and a safe one". | NOTE: a wrong link in a hypothetical configuration. |
| 2 | `prPlainText` and `prMarkdown` pass the URL through unchecked. | `prPlainText` has no production caller; only `prLinks.test.ts` and the `prRefScan.test.ts` comment use it. `prMarkdown` is used at `client/src/features/byoa/pageContexts.ts:54, 141, 552` to build BYOA page context labels and titles, which are prompt text for an agent. Review 01d31c2c checked that these reach no rendered Markdown and no anchor. The same strings already include `run.subject.title` unescaped. A PR author controls the title, and nobody can set the URL except the configured host. Checking the URL would not close any channel that the title leaves open. | Not a defect. |
| 3 | `DeckBlocks` links use `rel="noreferrer"` only. | True: `client/src/features/review/deck/DeckBlocks.tsx:47, 131, 359`. In the HTML standard, `noreferrer` implies `noopener`, and browsers already treat `target=_blank` as noopener by default. In total, 37 non-test client anchors (these three included) use `rel="noreferrer"` alone (for example `FinalPrompts.tsx`, `ConfigTab.tsx`, `MyChangesPane.tsx:69`). | Cosmetic. Not a defect. |

The card's companion items (the DeckBlocks PR row, deck deep links and the branch-diff badge) closed in CARD-2537 round 1, `9a159e0bb8`.
Round 3 (01d31c2c) swept the whole client and found no PR, compare or deck ref/file link that skips `checkedPrUrl`.

## Decisions

- **D-1 (allowlist): recommended — no client allowlist; close.** The server already enforces the configured-host trust boundary. A client
  copy of `Review:CodeHosts:Hosts` would need a new settings DTO and route, and the result would be at most a NOTE. Rejected: (a) a hard-coded
  github.com allowlist, which breaks Enterprise links that work today; (b) exposing configured web roots to the client, which adds a public
  DTO and route to settle a NOTE.
- **D-2 (copy paths): recommended — no change; close.** Optional cleanup, not required: delete the unused `prPlainText` (with its two test lines and the
  `prRefScan.test.ts` comment mention) in some later card that touches `prLinks.ts`. Rejected: routing `prMarkdown` through `checkedPrUrl`.
  It does nothing for prompt text whose title field is less trusted than the URL.
- **D-3 (deck rel): recommended — no change; close.** `noreferrer` already gives `noopener`. Rejected: a client-wide `rel` sweep, which would
  churn those files and change no behaviour.

## Risks

None. No change is planned. If the operator wants D-1 anyway, it is a design decision for a new card. The blocker class would be none (a NOTE).
It must not reopen the CARD-2537 link-sweep design (CARD-2590: keep it simple).

## Existing tests affected

None. No migration, no public DTO or route, no operation label, no remote script function, no statement budget.

## Performance budget

No tests are added or run. No checkpoint rows. Nothing applies from docs/testing-and-build.md#performance-standards.

## Verification design

None needed: there is no code change. The evidence is the file:line ground truth above, read at `5366d37544`.

## Stage split

None. Next: close CARD-2637 (orchestrator).
