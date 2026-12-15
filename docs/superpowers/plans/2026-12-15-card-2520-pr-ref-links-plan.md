# CARD-2520: repo#number references link to the PR (GitHub #286)

Plan date: 2026-12-15. Card CARD-2520 (Antiphon board, GitHub #286). Stage: Code (no Plan stage ran; this file is the Code stage's change record and closed checkpoint list). Base `9ef4e2f912bdf36499b91f444d83daf2ea4b6bec` = `origin/master` at start; the defect was not already fixed there (no `PrRef`, every review surface rendered `prRef(...)` as text).

Client only. No server file, route, DTO or setting changes. No session or release behaviour changes.

## Decisions

- **D-1. One component, one helper module.** `client/src/features/review/components/PrRef.tsx` renders the link and hover card; `prLinks.ts` holds `prUrlOf`, `prRefText`, `prRefPlain`, `prStateOf` (split for `react-refresh/only-export-components`).
- **D-2. URL.** The subject's `url` only when it parses, is `https:` and its path is `/<owner>/<name>/pull/<n>` matching the repo and number case-insensitively (keeps GitHub Enterprise; Review 5f88ef92 D-1); the compare root takes the same check on `/<owner>/<name>`. The run header's host link uses the same checked URL. Deck pinned members take their URL from the deck story's PR rows, else the deck PR's host (Review 5f88ef92 D-2). Otherwise `https://github.com/<owner/name>/pull/<n>` for an owner/name repo. A subject with no PR but a base/head pair links to `<root>/compare/<base>...<head>`. `host: 'Local'` and owner-less repos get no link (text only).
- **D-3. Row click.** The anchor stops click and aux-click propagation, and the hover card dropdown stops click propagation (React events bubble through portals), so a clickable row still opens the run and the reference opens the PR. The runs board card becomes `UnstyledButton component="div" role="button"` with Enter/Space so the anchor is not nested in a `<button>`.
- **D-4. State.** `Merged`/`Closed` run status give merged/closed; `isDraft` gives draft; otherwise open. The run does not carry a live PR state; this is the run's last view.
- **D-5. Plain text.** `prRefPlain` gives `name#n (url)`; the gate-decided notification uses it.

## Covered surfaces

Queue row, runs table, run sections (the title is now the run link), runs board, run header (full `owner/name#n`, hover card), execution transcript header, deck header, deck pinned members, gate-decided notification.

## Deferred (not done in this task)

- **Eval cases with no PR link to the compare view (acceptance 4):** `ReviewEvalCaseScore` (`server/Application/Review/ReviewEvals.cs:423`) and the client `ReviewEvalCaseScoreDto` carry no repo, PR or base/head, so the client cannot build the link. `PrRef` already renders the compare link once the DTO carries `repo`/`baseSha`/`headSha`. Needs a server DTO change.
- Asks inbox and "waiting for" panels, trace/timeline labels, BYOA labels (the run page context already carries `prUrl`), Slack/Kafka payloads (server), linkify in finding bodies and external-thread imports, and the run-link surfaces where the reference itself is the run link today (check page recent runs, costs page, publish dry runs modal, context map tooltip).

## Verification

| ID | Claim | Test |
|---|---|---|
| V-1 | The reference links to the subject URL in a new tab with `noreferrer`; full shows owner/name. | `GH286_links_repo_number_to_the_subject_url_in_a_new_tab`, `GH286_full_shows_owner_and_repo` |
| V-2 | No URL: GitHub owner/name derives the PR URL; Local and owner-less give no link. | `GH286_github_subject_without_url_links_to_the_derived_pull_request`, `GH286_local_or_ownerless_subject_has_no_link` |
| V-3 | A commit pair with no PR links to the compare view. | `GH286_pinned_commit_pair_without_a_pr_links_to_the_compare_view` |
| V-4 | Clicking the reference does not fire the row click; the row still opens the run. | `GH286_clicking_the_reference_does_not_trigger_the_row_click`, `GH286_runs_table_pr_link_is_separate_from_the_row_click`, `GH286_runs_board_card_links_the_pr_and_the_card_still_opens_the_run`, `GH286_queue_row_links_the_pr_and_the_title_still_opens_the_run` |
| V-5 | Hover card: title, author, state, base/head, run link. | `GH286_hover_card_shows_title_author_state_base_head_and_the_run_link`, `GH286_hover_card_state_is_draft_open_or_closed`, `GH286_run_header_links_the_pr_with_a_hover_card` |
| V-6 | Plain text carries the URL. | `GH286_plain_text_carries_the_full_url_next_to_the_reference` |
| V-7 | Grep-style: the nine converted files render no plain `repo#number`. | `GH286_surface_<file>_uses_PrRef` (9 cases) |
| V-8 | A stored URL that is not https, does not parse, or names another repo or number is ignored and the github.com URL rebuilt (null for an owner-less repo); a matching Enterprise URL is kept; the compare root and the run header host link take the same check. | `GH286_D1_http_url_is_rebuilt_on_github`, `GH286_D1_javascript_url_is_rebuilt_on_github`, `GH286_D1_url_whose_path_is_not_this_repo_and_number_is_rebuilt`, `GH286_D1_matching_enterprise_url_is_kept_case_insensitively`, `GH286_D1_compare_root_takes_only_a_checked_url`, `GH286_D1_run_header_host_link_takes_only_a_checked_url` |
| V-9 | Pinned members of an Enterprise deck link on the deck's host. | `GH286_D2_enterprise_deck_members_link_to_the_deck_host` (CP-2) |
| V-10 | A click on the hover card's run link does not fire the row click. | `GH286_hover_card_run_link_click_does_not_trigger_the_row_click` |
| R-1 | Existing tests of the touched surfaces stay green. | CP-2 |

### Checkpoints

Closed list. Run through `scripts/antiphon checkpoints run --plan docs/superpowers/plans/2026-12-15-card-2520-pr-ref-links-plan.md --expected-source-sha <committed HEAD> --rows CP-n`. Command rows run under `sh -lc`; the commands contain no `#`. No `--runner`, no `--platform`. The red was proven by an unlisted direct Vitest run at `1ad711c5ae77eb69f3d4e5bfaa7b241b53c1716c` (21 of 22 failed against the plain-text scaffold) before this table existed.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial |
|---|---|---|---|---|---|---|---|---|---|
| CP-1 | S1 | n/a | c2520-prref | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/components src/features/review/components/PrRef.test.tsx src/features/review/PrRefSurfaces.test.tsx` | V-1, V-2, V-3, V-4, V-5, V-6, V-7, V-8, V-10 | `CLIENT TESTS EXIT CODE: 0`; 29 passed, 0 failed | n/a | 6 | true |
| CP-2 | S1 | n/a | c2520-surfaces | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/features/review/runs src/features/review/ExecutionTranscriptPage.test.tsx src/features/review/OpenGateSurfaces.test.tsx src/features/review/QueueRowOwners.test.tsx src/features/review/deck src/features/review/queue/queueSections.test.tsx src/features/review/run src/features/review/runs src/features/review/evals/ReviewEvalsPage.test.tsx src/features/review/triggers/ReviewTriggers.test.tsx` | R-1, V-9 | `CLIENT TESTS EXIT CODE: 0`; 240 passed, 0 failed | n/a | 8 | true |

## Pending positive controls (SourceLanding Mutation)

| PC | Mutant | Expected red |
|---|---|---|
| PC-1 | Drop `onClick={stop}` on the `PrRef` anchor. | `GH286_clicking_the_reference_does_not_trigger_the_row_click`, runs table and board row-click tests |
| PC-2 | `prUrlOf` ignores `pr.url` and always derives github.com. | `GH286_links_repo_number_to_the_subject_url_in_a_new_tab` |
| PC-3 | Remove the compare branch of `prUrlOf`. | `GH286_pinned_commit_pair_without_a_pr_links_to_the_compare_view` |
| PC-4 | Remove the `host === 'Local'` guard. | `GH286_local_or_ownerless_subject_has_no_link` |
| PC-5 | `prStateOf` returns `open` for `Merged`/`Closed`, or ignores `isDraft`. | `GH286_hover_card_*` state assertions |
| PC-6 | Omit the run link in the hover card. | `GH286_hover_card_shows_title_author_state_base_head_and_the_run_link` |
| PC-7 | Revert one surface to `{prRef(...)}` text. | that file's `GH286_surface_*` case and its surface test |
| PC-8 | Drop `onClick={stop}` on the hover card dropdown. | `GH286_hover_card_run_link_click_does_not_trigger_the_row_click` (proven red by the Debug task for Review 5f88ef92 D-3: `rowClick` called once with the stop removed) |
| PC-9 | `checkedRepoUrl` accepts any scheme, or skips the owner/name or number match. | the `GH286_D1_*` cases |
| PC-10 | `DeckTab` passes no `url` for a pinned member. | `GH286_D2_enterprise_deck_members_link_to_the_deck_host` |

## Follow-up (Review 5f88ef92 advisories, out of scope here)

- A-1: `RunsBoard.tsx` nests the PR link inside a `role="button"` card whose `aria-label` hides the link's name; make the title the run link as `RunsTable` does.
- A-2: the hover card opens on mouse hover only; keyboard users reach the link but not the card's details or run link.
