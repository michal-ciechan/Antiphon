# CARD-2303: categorise gate-score flips and multi-sample aggregation

**Date:** 2026-12-10
**Stage:** Investigate (task `90045cba`, branch `feat/card-task-90045cba`)
**Card:** CARD-2303 InProgress, High/Normal, external GitHub #156. Board text read with `scripts/antiphon card get CARD-2303 --board Antiphon`. Issue page read at https://github.com/michal-ciechan/Antiphon/issues/156 (`gh` is not installed here).
**Compared with:** `origin/master` `06d0378ad0e666143dc58b9ee6f07f88174c3f8b` (fetched 2026-12-10). Both implementation commits are ancestors of that tip.
**No build and no tests were run.** The brief forbids them. The mechanism is reconstructed from the source on that tip.

Confidence: **[confirmed]** means the cited source on that tip does the thing. **[not run]** means a test exists and was not executed.

## Verdict

The card's three acceptance points are met on current master. The card can close Done.

Sampling stays off until a question sets `Samples` or `SampleProviders`. That is the card's "optionally", not a missing implementation.

The issue thread's 2026-12-06 measurement (aggregation only picks a side of boundary noise, extra samples pay the whole chain, a last-entry answer has nowhere to escalate) is also implemented, in the follow-up commit. GitHub #156 is still labelled `status:review`. The board card is still InProgress. Neither label matches the source on master.

No overlap with the named in-flight areas (`RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewLayer*`, `CliProfile*`, `ReviewIdentity*`, `ReviewService.cs` team resolution). This work is the categorise decision path.

## Commits on master

| Commit | Date | What |
|---|---|---|
| `8625e8607d1edd6b66fb16586827518b77473677` | 2026-12-06 | Multi-sample conservative aggregation (#156) |
| `4c318fdd5be94ec217159c663bc24c1debf462cd` | 2026-12-07 | Cut-off margin, first-entry sampling, variance routes (#156 follow-up) |

`git merge-base --is-ancestor` is true for both against `06d0378ad0e666143dc58b9ee6f07f88174c3f8b`.

## Acceptance

### 1. Optional N samples or N models, conservative aggregate, per question — met

Gate-driving categorise questions are configured individually under `Review:Decisions:Categorise:Questions:<id>` and in `.antiphon/review/categorise.json`. Unset means one chain answer, the previous behaviour.

- `Samples` 1–9, or `SampleProviders` (one extra sample per listed provider when `Samples` is absent): `server/Application/Settings/ReviewDecisionSettings.cs:127-138` and `SampleCount` at `:193-194`.
- Aggregate `max` (default, highest score; for a choice, a human-required category if any sample gave one) or `majority` (most common; a tie takes the higher score, or the human-required choice): `ReviewDecisionSettings.cs:110-115`, `:140-141`, `:196-198`; `server/Application/Review/ReviewCategoriseSampling.cs:170-218`.
- The categorise node asks the extra samples and replaces the chain answer with the aggregate: `server/Application/Review/Execution/ReviewIntakeSteps.cs:149-157`.
- A repo file can set the same fields; omitted fields keep the instance values: `server/Application/Review/ReviewCategorisation.cs:122-126`.
- Invalid counts, aggregates and thresholds are refused: `ReviewDecisionSettings.cs:215-222`.

The scores named on the card are ordinary categorise questions, so the same settings cover them: `reversal_after_months` (`HumanRequiredReversalAtLeast`), `external_contract` (`HumanRequiredExternalContractAtLeast`), and `change_kind` / `persistent_data` (the categories `HumanRequiredCategories` reads). Choice aggregation treats a human-required category as the stricter answer (`ReviewCategoriseSampling.cs:185-197`). The card's examples (reversal 3 vs 4, external contract 3 vs 4, change kind feature vs infra) are those questions.

`HumanRequiredConcededDisputesAtLeast` and `HumanRequiredWhenUnverifiedHighSeverity` are not categorise model scores. They are counted later from conceded disputes and unverified checks (`ReviewDecideSteps.cs` continues after the blast-radius reasons). They do not flip between model samples of identical input, which is the failure the card describes.

### 2. Record samples and the aggregate on the node, and surface flips in evals — met

- Each sampled answer's trace carries `DecisionSampling`: aggregate, every sample, aggregate value, flip, spread, threshold, high-variance: `server/Application/Review/Decisions/DecisionChain.cs:107-108` and `:148-154`. The sampler writes that trace: `ReviewCategoriseSampling.cs:86-92`.
- The categorise execution stores those traces as `decisionAnswers` (GitHub #104) beside the node output: `ReviewWalk.cs:103-105` (`NodeUsage.From` copies `AnswerTraces`); `NodeDecisionFields.cs:40-63`.
- The run page lists the samples under the answer: `client/src/features/review/run/workflow/NodeSidePanel.tsx:328-337`.
- Eval scoring (GitHub #94) reads every decision execution's traces and keeps the flipped ones: `server/Application/Review/ReviewEvalService.cs:944-948` and `:1003-1007`; `ReviewCategoriseSampling.Flips` at `:225-228`. Each case score lists them and the eval total counts them: `server/Application/Review/ReviewEvals.cs:1302` and `:1348`. The eval page shows both: `client/src/features/review/evals/ReviewEvalPage.tsx:76-80` and `:212`.

### 3. High variance is low confidence and escalates to the fallback — met

`VarianceThreshold` unset means no escalation (`ReviewDecisionSettings.cs:143-148`). When the spread (highest minus lowest 1–5 level, or distinct choices minus one) is greater than the threshold, the answer is low confidence (`ReviewCategoriseSampling.cs:212-218`).

The default route is the chain entries after the one that answered, through the usual confidence gating, and that answer is used (`ReviewCategoriseSampling.cs:97-156`). That is the fallback model. The node summary names the disagreement and where it went (`:92-94`, `:155`).

## Follow-up already on master

The issue comment of 2026-12-06 measured that `max` and `majority` only pick a side of cut-off noise and triple the categorise cost, and asked for four behaviours. Commit `4c318fdd5b` implements them:

- `SampleFirstEntry`: extra samples stay on the first answering entry, with no confidence escalation (`ReviewCategoriseSampling.cs:45-47`, `:87-88`, `:283-290`; the categorise node passes those questions into the first call at `ReviewIntakeSteps.cs:149-153`).
- A high-variance answer that already came from the last chain entry keeps the aggregate, and the summary says there is no later entry (`ReviewCategoriseSampling.cs:235-241`, `:136-142`).
- `VarianceRoute` `human` or `chain:<name>` sends that answer to a person or a named chain (`:106-132`).
- `CutoffMargin` records every gate-driving answer's distance from its cut-off and, within the margin, routes it (`ReviewCategoriseCutoff.cs:11-24`, `:33-48`; stored as `decisionAnswers[].margin` at `DecisionChain.cs:110-115`; shown at `NodeSidePanel.tsx:339-345`). The human-approval question adds those reasons: `ReviewDecideSteps.cs:160-167`, fed from `ReviewIntakeSteps.cs:167-169`.

An unknown `chain:<name>` on the instance is refused at startup (`ReviewDecisionSettings.cs:95-102`). A repo `categorise.json` does not refuse an unknown chain; nothing answers it, so an uncertain answer goes to a person and a high-variance answer keeps its aggregate (`getting-started.md` states this; `ReviewCategoriseCutoff.cs:105-109` and `ReviewCategoriseSampling.cs:136-142`).

## Tests present, not run

`tests/Antiphon.Tests/Review/ReviewCategoriseSamplingTests.cs` covers one-sample default, max and majority (including a human-required tie), variance escalation, first-entry sampling, last-entry stand, human and named-chain routes, cut-off margin, and invalid settings. **[not run]**

## Not done, noted

None. Enabling `Samples` on a live question is operator configuration, not remaining code.

## Remaining uncertainties

- Live instance settings were not read. Source default is one sample per question. A deployment that has set `Samples` is using the landed path; one that has not still takes a single answer.
- The tests named above were not executed in this pass.
