# CARD-2537: checked PR link URLs on master's shared PrRef

Port of the CARD-2520 Review 5f88ef92 D-1 fix (Debug d128088d, branch `feat/card-task-d128088d`, which cannot land) onto master's
shared `client/src/shared/PrRef.tsx` and `client/src/shared/prLinks.ts` (GitHub #286, 2bcfd9c06b).

## Change

- S1 red (`b44d68b9fb25b699a8c27ace6ce5d46c5644d642`): failing witnesses for `http:`, `javascript:` and mismatched-path URLs, run against
  a pass-through `checkedPrUrl` scaffold that keeps master's behaviour (8 failed, 18 passed).
- S1 fix: `checkedPrUrl(repo, number, url)` in `prLinks.ts`. A given URL is used only when `new URL()` parses it, the scheme is `https:`
  and the path is exactly `/<owner>/<name>/pull/<number>` naming this repo (case-insensitive) and number; without a number, the path
  must start `/<owner>/<name>` (the compare/repo root rule). The link is rebuilt from the parsed URL (query, fragment and user info
  dropped; a GitHub Enterprise host kept). Any other given URL becomes `https://github.com/<owner>/<name>/pull/<n>` for an owner/name
  repo, else null (text). No URL stays null (master's "code host not known" text). A bare-name repo matches the name segment; an empty
  repo (the card context panel, which has no repo) accepts any well-formed https pull URL of its number.
- `prUrlParts` (linkified finding bodies) takes the same parse: https only, path exactly `/<owner>/<name>/pull/<n>`.
- `PrRef` links and its hover card's code-host link use `checkedPrUrl`; `RunHeader`'s host link uses it and gains `noopener`.
- (A) Enterprise deck pinned members: master already links each member through the server's `url`; test only.
- (B) witness that the run icon link and the hover card's code-host link (in a portal) do not reach the row's onClick.

## Verification

- V-1 `C2537_http_and_javascript_urls_are_rebuilt_on_github` (prLinks.test.ts)
- V-2 `C2537_a_url_whose_path_is_not_this_repo_and_number_is_rebuilt`
- V-3 `C2537_a_matching_enterprise_url_is_kept_case_insensitively_and_rebuilt_from_its_parts`
- V-4 `C2537_an_ownerless_repo_is_never_rebuilt_and_no_url_stays_none`
- V-5 `C2537_without_a_number_the_repo_root_takes_the_same_rule`
- V-6 `C2537_http_javascript_and_mismatched_urls_link_to_the_rebuilt_github_pull_request` (PrRef.test.tsx)
- V-7 `C2537_an_ownerless_reference_with_an_unchecked_url_is_text`
- V-8 `C2537_run_header_host_link_takes_only_a_checked_url` (RunHeader.checks.test.tsx)
- V-9 `C2537_enterprise_deck_members_link_to_their_own_host` (DeckTab.test.tsx; coverage, green on master)
- V-10 `GH286_hover_card_run_link_click_does_not_trigger_the_row_click` (PrRef.test.tsx; coverage, green on master)
- V-11 Review 75de633b D-1: `the deck PR table links only a checked PR URL (CARD-2537 D-1)` (DeckBlocks.prTable.test.tsx, CP-2)
- V-12 Review 75de633b D-2: `deck deep links use only a checked PR URL (CARD-2537 D-2)` (deckLinks.test.ts, CP-2)
- V-13 Review 75de633b D-3: `the branch diff PR badge links only a checked PR URL (CARD-2537 D-3)` (BranchDiffViewer.test.tsx, CP-2)
- V-14 Review 75de633b advisory: an empty repo accepts a URL only with a number (V-4 `C2537_an_ownerless_repo_is_never_rebuilt_and_no_url_stays_none`, CP-1)
- V-15 Review e0e94c69 D-4: `CARD-2537 eval case compare link` (EvalCasePull.test.tsx, CP-2): a commit pair compare link uses a given URL only when https and inside this repo
- V-16 Review e0e94c69 D-5: `CARD-2537 D-5: a change with no run never links its title to %s` (MyChanges.test.tsx, CP-2)
- V-17 Review e0e94c69 D-6: `CARD-2537 D-6: the opened change links only its layer repo pull request` and `CARD-2537 D-6: the change table links only a pull request of the change layer repo` (FinalPrompts.test.tsx, CP-2)
- V-18 Review e0e94c69 D-7: `C2537_bundle_pr_links_only_a_pull_request_of_the_bundle_repo` (ReviewPolicyPage.test.tsx, CP-2)
- V-19 round-3 sweep: `C2537_finding_body_refs_link_only_through_a_checked_subject_url` (FindingsTab.test.tsx, CP-2): `#12` in a finding body links only on a checked subject PR URL
- R-1 the existing PrRef surfaces and link consumers stay green (CP-2).
- R-2 the whole solution builds (CP-3; the change is client-only).

### Checkpoints

Closed list. Run through `dotnet run --project tools/Antiphon.Checkpoints -- run --plan docs/superpowers/plans/2026-12-19-card-2537-checked-pr-url-plan.md --expected-source-sha <committed HEAD>`. Command rows run under `sh -lc`; the commands contain no `#`. No `--runner`, no `--platform`.

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---|---|---|---|
| CP-1 | S1 | n/a | c2537-prref | `scripts/antiphon test-client --typecheck-project client/tsconfig.app.json --lint-path client/src/shared src/shared/prLinks.test.ts src/shared/PrRef.test.tsx src/features/review/run/RunHeader.checks.test.tsx src/features/review/deck/DeckTab.test.tsx` | V-1..V-10 | `CLIENT TESTS EXIT CODE: 0`; 0 failed | n/a | 6 | true | n/a |
| CP-2 | S1 | n/a | c2537-surfaces | `scripts/antiphon test-client src/shared/prRefScan.test.ts src/features/afterMerge/AfterMerge.test.tsx src/features/review/OpenGateSurfaces.test.tsx src/features/review/components/GateAssignment.test.tsx src/features/review/deck/deckLinks.test.ts src/features/review/deck/DeckBlocks.prTable.test.tsx src/features/workflow/BranchDiffViewer.test.tsx src/features/review/policy/ReviewPolicyPage.test.tsx src/features/review/run/ConfigTab.test.tsx src/features/review/run/FinalPrompts.test.tsx src/features/review/run/ReviewerActivity.test.tsx src/features/review/run/RunCostFooter.test.tsx src/features/teamHome/MyChanges.test.tsx src/features/review/run/findings/FindingsTab.test.tsx src/features/review/evals/EvalCasePull.test.tsx` | R-1, V-15..V-19 | `CLIENT TESTS EXIT CODE: 0`; 0 failed | n/a | 8 | true | n/a |
| CP-3 | S1 | n/a | c2537-sln | `dotnet build Antiphon.sln -p:UseAppHost=false -maxcpucount:${ANTIPHON_BUILD_SLOT_MAXCPUCOUNT:-6} --nologo` | R-2 | exit 0 | n/a | 20 | true | ANTIPHON_LINUX_COMPILER_POLICY=0 |

## Pending positive controls (SourceLanding Mutation)

- PC-1 `httpsPath`: accept any scheme (drop the `https:` check) -> V-1, V-6, V-8 red.
- PC-2 `checkedPrUrl`: skip the owner/name match -> V-2 red.
- PC-3 `checkedPrUrl`: skip the `pull`/number match -> V-2 red.
- PC-4 `checkedPrUrl`: return the given URL instead of the rebuilt one -> V-3 red.
- PC-5 `checkedPrUrl`: rebuild github.com for a bare-name repo -> V-4, V-7 red.
- PC-6 `prUrlParts`: allow extra leading segments -> V-2 red.
- PC-7 `PrRef`: hover card link uses `url` instead of `href` -> V-6 red.
- PC-8 `RunHeader`: host link uses `s.url` -> V-8 red.
- PC-9 `PrRef`: remove `onClick={stop}` from the run icon link, and separately from the hover card's code-host link -> V-10 red.
- PC-10 `DeckTab`: member PrRef without `url` -> V-9 red.
- PC-11 `PrTable`: link `row.url` instead of the checked URL -> V-11 red.
- PC-12 `deckRefUrl`/`deckFileUrl`: build from `target.url` instead of the checked URL (and separately the blob root from it) -> V-12 red.
- PC-13 `BranchDiffViewer`: badge link `data.prUrl` instead of the checked URL -> V-13 red.
- PC-14 `checkedPrUrl`: an empty repo matches without a number -> V-4 red.
- PC-15 `EvalCasePull`: compare link `pull.url` instead of the checked URL -> V-15 red.
- PC-16 `MyChangeRow`: title link `item.url` instead of the checked URL -> V-16 red.
- PC-17 `FinalPrompts`: `ChangeResult` or the change table links `pullRequestUrl` instead of the checked URL (each separately) -> V-17 red.
- PC-18 `BundlePrLink`: link `bundle.pullRequestUrl` instead of the checked URL -> V-18 red.
- PC-19 `FindingDetail`: `linkifyPrRefs(f.body, subject.url)` instead of the checked subject URL -> V-19 red.

## Advisories (not in scope; filed separately)

- RunsBoard puts a link inside a `role=button` div (accessibility).
- The PrRef hover card opens on mouse hover only; keyboard users cannot reach its details.
- `prPlainText`/`prMarkdown` (copy prompts, notifications) still take the given URL unchecked.
- No client host allowlist: a matching https path keeps any host (look-alike hosts included); trust rests on the server's configured GitHub hosts (Review 75de633b, design decision).
