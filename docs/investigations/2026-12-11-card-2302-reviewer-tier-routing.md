# CARD-2302: Reviewer tier routing already keeps groups, plans cost, falls back, and records each group (investigation, 2026-12-11)

Investigate stage, task e81a42af. Read-only against the code. No build and no test run. Citations are `origin/master` `faa3f3c86d876397bf82ee0749671d26d1629788`. The brief pin `8682a5129e4af9c3f72847bf07b6458f398c0d34` is an ancestor of that tip, and the feature commit `e283a452a4e9349766f8b1ec8eb9ab6bc434a8af` (2026-12-06, `feat(review): routed checks can stay in existing reviewer groups, group plan with cost, chain fallback to a reviewer tier (#153)`) is an ancestor of both. The five commits after this worktree's base do not change the files cited below (blobs match the tip).

GitHub issue #153 has the same four wanted points as the card. It is still open, labelled `enhancement` and `status:review`, and names that commit plus two later review commits (`c88e1e22ef` #165, `c19fad89c8` #173) that do not replace this behaviour. The board card is InProgress. This investigation did not comment on, label, or close the issue.

## Verdict

**Already implemented.** All four acceptance points are met on current master. The card can close Done. The code default is still `split`, so a host that has not set `Review:Policy:RoutedGrouping` still partitions by resolved model. That is the option the card asked for, not a missing one. No production setting in the repo turns it on.

Mechanism reconstructed from the landed source, the landed tests, and the docs. `ReviewRoutedGroupingTests` was not re-run.

## 1. Grouping option — met

`Review:Policy:RoutedGrouping` is `split`, `absorb`, or `merge` (`server/Application/Settings/ReviewPolicySettings.cs:105-113`). The default is `split`. A repo row can override it (`ReviewPolicySettings.cs:550-551`). Any other value fails startup (`server/Application/Review/ReviewPolicySettingsValidator.cs:203-207`).

`ReviewGrouping.Group` (`server/Application/Review/ReviewGrouping.cs:93-129`):

- `split` (null or `"split"`): one partition per chosen model, keys `style@cheap`. Same as the #143 behaviour the card describes.
- `absorb`: a check routed to a **tier** stays in the severity partition (`Absorbed` at `:104-105` is true only when `route.Kind == ReviewModelChoice.TierKind`). `SeverityRoute` (`:141-157`) keeps the severity tier when it is at least as capable as every absorbed route, and raises the group to the most capable absorbed tier otherwise. A cheap route does not lower a group that still has an unrouted major check. A group whose members were all routed cheap runs cheap. Chain and profile routes are not absorbed; they still split.
- `merge`: every check routed to one model shares one reviewer, key `routed@<model>`, split only by the group token budget into `routed-2@…` (`:125-126`, `:177-182`, `MergedKey` at `:272`).

`ReviewRoutedGroupingTests` states the same contract:

- `Split_stays_the_default_and_adds_a_group_per_routed_category_combination` (`tests/Antiphon.Tests/Review/ReviewRoutedGroupingTests.cs:40-49`) — cheap tests and security become `tests@cheap` and `security@cheap` beside `csharp`.
- `Absorb_keeps_tier_routed_checks_in_the_groups_they_would_join_and_a_route_only_raises_a_group` (`:53-77`) — same keys as no routes; the mixed group stays `deep` because "the cheap route never lowers its group"; a `deep` route raises `csharp+docs`.
- `Merge_puts_every_check_routed_to_one_model_into_one_reviewer` (`:81-94`) — `routed@cheap` holds `S1,T1,T2`, and a tight budget yields `routed-2@cheap`.

Docs: `docs/features/012-review-engine/getting-started.md:859-873`.

## 2. Projected group plan — met

`ReviewGroupPlanner.Plan` (`server/Application/Review/ReviewGroupPlan.cs:66-115`) plans `split`, `absorb`, and `merge` for a check set under the instance policy or `policy.ForRepo`. It does not call a model. Each group row carries key, checks, categories, `routedFrom`, tier, route, chain fallback, provider, model, token estimate, and `estimatedCostUsd` (`:28-43`, row built at `:151-152`). Cost is `(prefix + suffix) * input rate + output * output rate` from the #152 price table (`:137`). No price row leaves the group unknown and the plan total null (`:108-110`, `:141-144`). Delegation reviewers are unknown (`:179-180`).

`POST /api/review-routing/plan` loads the instance catalogue and returns that plan (`server/Api/Endpoints/ReviewRunEndpoints.cs:214-227`). The Reviewer routing page is `/reviews/routing` (`client/src/App.tsx:327-335`), `ReviewRoutingPage` (`client/src/features/review/evals/ReviewRoutingPage.tsx:75-147`), and the table shows grouping, reviewers, routed-from, route, model, and estimated cost (`:22-71`).

Eval reports carry the recorded groups, not a second projection. `GET` scoring attaches each case's fan-out groups (`server/Application/Review/ReviewEvalService.cs:955-959` and `:1016`) and `reviewersPerCase` (`:922-926`). The eval page prints reviewers per case (`client/src/features/review/evals/ReviewEvalPage.tsx:208`) and, per case, key, model, cost, routed-from, and chain fallback (`:110-124`). The score type is `ReviewEvalCaseScore.Groups` (`server/Application/Review/ReviewEvals.cs:435-439`).

The plan test prices absorb down to one reviewer and leaves an unpriced delegation model unknown (`ReviewRoutedGroupingTests.cs:98-136`). Docs: `getting-started.md:888-899` and the route row in `docs/features/012-review-engine/api.md` and `docs/antiphon-api.md`.

## 3. Chain fallback — met

A chain route takes its own fallback tier, else `Review:Reviewers:ChainFallback` (`server/Application/Review/ReviewModelRouting.cs:82-88`). The setting is `ReviewReviewerSettings.ChainFallback` (`server/Application/Settings/ReviewReviewerSettings.cs:21-27`). Front matter `model: { chain, fallback }` parses to a chain choice with `Fallback`; a fallback without a chain is an error (`server/Application/Review/Checks/ReviewCheckParser.cs:219-232` and `:266`). An unknown tier fails validation (`ReviewRoutedGroupingTests.cs:211-226`).

`ChainReviewAgentRunner.Reject` (`server/Application/Review/ChainReviewAgentRunner.cs:142-149`) refuses text that is not a `review-findings/1` document for the group's checks, which is the #151 reason overload. `CompleteAsync` is called with that predicate (`:75-76`). When every entry fails and a fallback tier is set, the inner runner reviews the group at that tier (`FallBackAsync` `:109-115`, `Fallback` `:152-153`). The chain's tokens and cost stay on the reviewer usage (`:112-113`). The #104 trace records each hand-off and the reason (`:159-171`). No fallback still fails the reviewer (`:80-81`). A later poll, a handle, or attempt greater than 1 goes straight to the fallback (`:56-57`).

`A_chain_route_with_a_fallback_tier_hands_an_unparseable_answer_to_that_tier_and_traces_why` (`ReviewRoutedGroupingTests.cs:140-172`) feeds `"not a findings document"`, expects the inner runner at tier `deep`, cost `0.051` (chain `0.001` plus fallback `0.05`), reason starting `not a review-findings/1 document`, and a failure with no fallback. A later chain entry that does parse is used instead of the tier (`:176-189`).

## 4. Per-group record — met

`ReviewGroup.RoutedFrom` is the categories a route moved into the group (`ReviewGrouping.cs:31-35`, filled at `:167-173`). The fan-out stores `FanOutOutput` of `ReviewGroupRecord` (`server/Application/Review/Execution/ReviewReviewSteps.cs:81-105`): key, check count, `routedFrom`, route, resolved model, used model, `costUsd`, status, and chain fallback. `GroupRecord` (`:514-535`) writes `child.CostUsd` and the resolved `ReviewerModel`. `ReviewerModel.Describe` names routed-from and the chain fallback (`:165-168`). The cost footer does the same (`server/Application/Review/Execution/ReviewRunUsage.cs:685-689`).

`The_fan_out_records_each_groups_routed_from_categories_model_cost_and_chain_fallback` (`ReviewRoutedGroupingTests.cs:231-254`) expects `RoutedFrom` `["naming"]`, used model `claude-opus`, cost `0.051`, and `ChainFallback` `tier deep`, and the footer text `routed from naming, chain fell back to tier deep`.

## Not done, noted

The landing commit already left these outside the four points: the plan estimate ignores cache rates and the fallback reviewer's own cost, the plan reads only seeds and instance checks, absorb does not fold chain or profile routes into the severity group, and a fallback reviewer's own unparseable answer still gets only the usual second attempt.

## Uncertainties

- The tests were read, not executed.
- No live host config was read. Nothing in committed settings sets `RoutedGrouping` or `ChainFallback`, so a host uses `split` and no chain fallback until an operator sets them.
- Whether any other in-flight card is editing `ReviewCheck` or `ReviewCheckParser` was not enumerated. No further slice of CARD-2302 needs those files. The landed change already touches `ReviewCheckParser` for the fallback key.

## Close

Close CARD-2302 Done. `next: none`.
