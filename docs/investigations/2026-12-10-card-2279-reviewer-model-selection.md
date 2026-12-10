# CARD-2279 — reviewer model selection is already on master

**Already met.** Every acceptance point on CARD-2279 is present on `origin/master` `8682a5129e4af9c3f72847bf07b6458f398c0d34`. The card can close Done. GitHub #143 is still open with label `status:review`. This pass did not run tests, edit product code, or close the card or the issue.

## Card and baseline

`scripts/antiphon card get CARD-2279 --board Antiphon` returned InProgress, High/Normal, rank 7, card `8ad1b8c5-ac39-41ac-b254-18a6b4ba5c00`, one revision, external `#143`. The description is the five requested points below. The public issue page (read-only) is the same text, still open: https://github.com/michal-ciechan/Antiphon/issues/143. It records commit `4f006825a251ceabe1e7532727e5fe4945a54d76` on 2026-12-05 and the `status:review` label the same day.

`git fetch origin master` left `origin/master` at `8682a5129e4af9c3f72847bf07b6458f398c0d34` (`fix(CARD-2241): launch grok reviews with permission-mode dontAsk`). The introducing commit and the two follow-ups cited below are ancestors of that tip. Line numbers are that tip.

## Acceptance points

### 1. Per-check model selection — met

Front matter accepts exactly one of `tier`, `chain`, or `profile`.

- `ReviewCheck.Model` is a separate field from severity (`server/Application/Review/Checks/ReviewCheck.cs:49`). `ReviewModelChoice` is `tier`, `chain`, or `profile` (`ReviewCheck.cs:99-123`).
- `ReviewCheckParser.Parse` stores that choice (`server/Application/Review/Checks/ReviewCheckParser.cs:139-141`). `ParseModel` requires a mapping with exactly one of those keys and a name of letters, digits, `-`, `_`, or `.` (`ReviewCheckParser.cs:149-219`). A profile must be a built-in CLI profile (`ReviewCheckParser.cs:204-212`).
- Built-in profiles are `claude-code`, `codex`, and `grok` (`server/Application/Interfaces/ReviewCliProfiles.cs:70-85`). The issue's example `profile: codex-mini` is illustrative ("a CLI reviewer profile"). `codex-mini` is not a built-in name and is a parse error, the same as `profile: gemini` (`tests/Antiphon.Tests/Review/ReviewModelRoutingTests.cs:60`). The operator doc uses `model: { profile: codex }` (`docs/features/012-review-engine/getting-started.md:792-795`).
- Tests: `A_model_block_names_exactly_one_tier_chain_or_profile` covers `model: { tier: cheap }`, `model: { chain: completions-cheap }`, and `profile: Codex` (`ReviewModelRoutingTests.cs:37-49`).

Landed in `4f006825a251ceabe1e7532727e5fe4945a54d76` (2026-12-05, "Review engine: per-check, per-folder and per-category reviewer model selection").

### 2. Per-category and per-folder defaults, with the stated precedence — met

- Section `Review:Reviewers`. `Categories` and `Paths` are the two dictionaries (`server/Application/Settings/ReviewReviewerSettings.cs:7-19`).
- Precedence in `ReviewModelRouting.Resolve`: check front matter, then the most specific matching folder glob, then the category row, else null so grouping applies the severity rule (`server/Application/Review/ReviewModelRouting.cs:51-79`). Specificity is the count of non-wildcard characters (`ReviewModelRouting.cs:68-73`).
- Binding test uses the keys named on the card: `Review:Reviewers:Categories:style:Tier = cheap` and `Review:Reviewers:Paths:imported/**:Chain = completions-cheap` (`ReviewModelRoutingTests.cs:229-246`). Precedence test: front matter `deep` beats a folder `cheap`, the literal folder beats `imported/**`, a category profile applies when no folder matches, and a category with no row returns null (`ReviewModelRoutingTests.cs:70-94`).
- A row with no model, two models, an unknown tier, or an unknown profile fails startup (`server/Application/Settings/ReviewReviewerSettings.cs:237-244`; asserted at `ReviewModelRoutingTests.cs:249-264`). Unknown routes fail the group-checks step (`server/Application/Review/Execution/ReviewSelectionSteps.cs:259-264`).

Same landing commit `4f006825a251ceabe1e7532727e5fe4945a54d76`.

### 3. Named tiers beyond deep and standard, mapped per CLI profile and per delegation level — met

- Default list is `cheap`, `standard`, `deep`, least capable first. A configured `Review:Agents:Tiers` list replaces it (`server/Application/Settings/ReviewAgentSettings.cs:117-137`).
- Delegation: `LevelFor` / `ResolveLevel` maps the tier, else the nearest more capable tier that has a row, else the default level (`ReviewAgentSettings.cs:191-206`). Defaults: cheap = Low, standard = Medium, deep = High (`ReviewAgentSettings.cs:117-122`).
- CLI: `CliModelFor` uses the same ladder (`ReviewAgentSettings.cs:208-212`). The runner calls it with the group's tier (`server/Application/Review/CliReviewAgentRunner.cs:103,116`).
- Delegation runner uses `KindFor(request.ModelProfile)` and `LevelFor(request.Tier)` (`server/Application/Review/DelegationReviewAgentRunner.cs:129,154`).
- Test `Named_tiers_map_per_delegation_level_and_per_cli_profile_and_fall_back_to_the_nearest_more_capable_tier` covers the three defaults, a Codex `cheap -> standard` fallback, and an extra `mini` / `frontier` list (`ReviewModelRoutingTests.cs:197-225`). Operator text: `docs/features/012-review-engine/getting-started.md:816-828`.

Same landing commit `4f006825a251ceabe1e7532727e5fe4945a54d76`.

### 4. Grouping respects the resolved model; key and header show tier and source — met

Default (`Review:Policy:RoutedGrouping` absent or `split`) puts checks with different resolved models in different groups. Keys carry the model after `@` (`style@cheap`, `naming@chain-completions-cheap`). Severity-rule groups keep their old keys (`server/Application/Review/ReviewGrouping.cs:66-75,109-128,160-174`).

The other arm of the card's "or" is also present, off by default. `absorb` keeps a tier-routed check in the severity group and raises that group to the most capable tier any member needs, recording the source (`ReviewGrouping.cs:86-90,141-157`). `merge` is a later option from GitHub #153. Both are documented at `getting-started.md:840-870`.

The live group-checks step resolves routes and passes them into `ReviewGrouping.Group` (`ReviewSelectionSteps.cs:241-267,334-341`). The group-checks summary appends `route.Describe()` (`ReviewSelectionSteps.cs:276-280`). The pack header is `cheap tier, from check`, `chain completions-cheap, from folder`, or `profile codex, deep tier, from category`; a severity group stays `deep tier` (`ReviewSelectionSteps.cs:1083-1097`).

Test `Checks_with_different_models_never_share_a_group_and_the_group_records_its_route` expects keys `style`, `naming@chain-completions-cheap`, and `naming+style@cheap`, with sources `severity`, `folder`, and `check+category` (`ReviewModelRoutingTests.cs:115-153`). Header text is asserted at `ReviewModelRoutingTests.cs:285-297`.

Split behaviour landed in `4f006825a251ceabe1e7532727e5fe4945a54d76`. Absorb, merge, and chain fallback landed in `e283a452a4e9349766f8b1ec8eb9ab6bc434a8af` (2026-12-06, GitHub #153) and did not remove the split default.

### 5. Reviewer node and cost line report the model and why — met

- `ReviewerModel.For` resolves kind, name, source, tier, the CLI model or delegation kind and level, and any fallback (`server/Application/Review/Execution/ReviewReviewSteps.cs:114-173`).
- The reviewer fan-out stores that model on every child output (`ReviewReviewSteps.cs:342-348,465-471`). A chosen model or a fallback is appended to the node summary as `; model: ` plus `Describe()` (`ReviewReviewSteps.cs:465-467`). The usage model id is `child.Model` (`ReviewReviewSteps.cs:1511-1516`).
- The fan-out record stores the route description, the resolved model, the used model, and the cost (`ReviewReviewSteps.cs:498-529`).
- With the cost footer on, once any group's model was chosen or fell back, the line adds `reviewers: style@cheap claude-haiku (tier cheap from check)` (`server/Application/Review/Execution/ReviewRunUsage.cs:484-489,671-690`). A severity-only run omits that clause (`ReviewModelRoutingTests.cs:325-349`).
- The clause does not print a separate "saved $X" delta. The card asks the node and the cost line to report the model and why, so an operator can see the saving. That report is what shipped. `POST /api/review-routing/plan` (GitHub #153) additionally estimates cost per group (`server/Application/Review/ReviewGroupPlan.cs:94-114`).

Node, header, and cost-line behaviour landed in `4f006825a251ceabe1e7532727e5fe4945a54d76`. `783f3ec1e4752d7a45b1ce6ba19e727ec6fc6296` (2026-12-07, GitHub #201) added turn and tool-call text to the same footer and left the model clause in place (`ReviewRunUsage.cs:484-486`).

## In-flight overlap

No remaining slice. A search of `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewService.cs`, `ReviewFixVerifier`, `ReviewThreadSync`, and `ICodeHost` found no `ReviewModelRoute` or GitHub #143 routing. Closing this card does not edit those files.

## Not done, noted

Tests were not executed. The verdict is the source and the assertions on this master tip, not a fresh run. The card and GitHub #143 were left open.
