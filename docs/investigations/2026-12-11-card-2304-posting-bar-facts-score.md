# CARD-2304 · Posting bar facts score

2026-12-11 · Investigate · Confirmed by reconstruction from source. No code change. Tests and builds were not run.

CARD-2304 (`e9169ff4-04f2-441c-8083-21c7002940a7`, InProgress, external GitHub #155) can close Done. All three Wanted points are on `origin/master` `4e3bfb2e7bc5449509b64a46cb2e38272053f4e6`. The brief named `8682a5129e4af9c3f72847bf07b6458f398c0d34`; fetch moved master 38 commits, and that named commit is an ancestor that already contains the same #155 commits.

Public issue #155 is still open with label `status:review`. That is tracker state. The issue body matches the card. The later comment's worth-floor concern is also already on master (`ffbaf7087175468dac563b9963ae60b538a610b4`).

## Acceptance

| Point | Verdict | Evidence |
| --- | --- | --- |
| 1. Per-round policy option: verifier `facts`, or a combination (`max`, facts when the verifier ran) | met | `9627534d5dbc6d7b83c53a5966e1dc9b661137ec` |
| 2. Record and show both scores and which one decided placement | met | same commit, plus the run-page finding detail |
| 3. Eval support: score placement decisions against expectations (#94) | met | same commit; dry-run "posted" scoring is `ff1a25236d41453f40c986ba5738f8b93ecadf2d` (#206) |

### 1. Policy option, per round row

`ReviewRoundBarSettings.PlacementScore` defaults to `reviewer`. Allowed values are `reviewer`, `facts`, `max` and `factsWhenVerified`. An unknown value, including a different case, fails startup with the key name.

- Settings: `server/Application/Settings/ReviewPolicySettings.cs:1327-1332`, `1365-1376`.
- Choice: `server/Application/Review/ReviewRoundsPolicy.cs:108-121`. `facts` uses the verifier facts score, or 0 when the verifier did not score the finding. `max` uses the higher score and keeps the reviewer's on a tie or when facts is absent. `factsWhenVerified` uses facts when present, otherwise the reviewer's confidence.
- The same score is what `IsBlocking` and the approval bar compare: `server/Application/Review/ReviewRoundsPolicy.cs:169-188`, `256-264`.
- Refusal: `server/Application/Review/ReviewPolicySettingsValidator.cs:36-40`. Test matrix: `tests/Antiphon.Tests/Review/ReviewRoundsPolicyTests.cs:69-128`.
- Documented on the `Post:<n>` row: `docs/features/012-review-engine/getting-started.md:1759`.

The instance default stays `reviewer`, so today's posting behaviour does not change until a round row sets another value. That is the option the card asked for. The issue comment warned against making `facts` the instance default without a worth gate. That gate is `FactsBlock` (`worthFloor` or `minFactsWorth`) on the same row: `server/Application/Settings/ReviewPolicySettings.cs:1334-1348`, `server/Application/Review/ReviewRoundsPolicy.cs:191-238`, migration `server/Migrations/20261207210000_AddReviewFindingVerifierWorth.cs` in `ffbaf7087175468dac563b9963ae60b538a610b4`.

### 2. Record and show both scores

Publish stores the verifier facts score, which score the bar compared (`reviewer` or `facts`), and where the finding went (`inline`, `summary`, `below-bar`).

- Columns: `server/Migrations/20261206170000_AddReviewFindingPlacement.cs:13-31`. Entity: `server/Domain/Entities/ReviewEngine.cs:499-518`.
- Write: `server/Application/Review/Execution/ReviewReviewSteps.cs:1225-1231` (facts and worth), `1247-1249` (`PlacedBy`), `1308-1314` (`Placement`). The publish summary counts findings placed by facts: `1415-1418`.
- API: `ReviewFindingDto.VerifierFacts`, `PlacedBy`, `Placement`, `PlacementReason`, `RoundBar` at `server/Application/Review/ReviewDtos.cs:488-504`, mapped in `server/Application/Review/ReviewService.cs:3441-3460`.
- Run page: the selected finding's detail renders both scores and marks the deciding one with `*`. `client/src/features/review/run/findings/FindingsTab.tsx:98-109`, `client/src/features/review/run/findings/FindingDetail.tsx:128`, `client/src/features/review/run/findings/VerificationDetails.tsx:12-31`. Client types: `client/src/api/reviewEngine.ts:875-905`. Component test text is `p 0.40 · facts 0.86* · inline` in `client/src/features/review/run/findings/VerificationDetails.test.tsx:5-9`.

A finding stored before these columns has null `PlacedBy` and shows the reviewer confidence only (`VerificationDetails.tsx:20-23`).

### 3. Eval placement expectations

A `mustFind` may set `placement` to `inline`, `summary`, `posted` (inline or summary) or `below-bar`. The finding still matches when it was not posted, and a separate `place …` check scores the placement. The detail names the deciding score and both numbers. The case and the eval total `placement` (`expected`, `correct`, `byFacts`) and `placementAccuracy`.

- Expectation and score types: `server/Application/Review/ReviewEvals.cs:181-185`, `244-265`.
- Check: `server/Application/Review/ReviewEvals.cs:1179-1191`, `1321-1330`. `posted` means inline or summary: `server/Application/Review/ReviewRoundsPolicy.cs:39-41`.
- Test: `tests/Antiphon.Tests/Review/ReviewEvalsTests.cs:180-229`. A below-bar finding with `placement: inline` fails `place … inline` with detail `F1 below-bar by reviewer (facts 0.86, reviewer 0.40)` and fails the case.
- Docs: `docs/features/012-review-engine/getting-started.md:3983-3986`.

Dry runs and hosts that take no reviews score "posted" from that placement decision (`inline` or `summary` would post): `server/Application/Review/ReviewEvals.cs:284-289`, `ff1a25236d41453f40c986ba5738f8b93ecadf2d`.

## Overlap

No remaining slice. The landed files are review policy, rounds, publish, evals, the finding migration, and the run-page finding detail. Of the named in-flight files, only `ReviewService.ToDto` (`server/Application/Review/ReviewService.cs:3441-3460`) carries this behaviour. `RefreshAsync`, `RequestRoundAsync`, `DecideAsync` and `SyncThreadsAsync` do not. `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`, and `ReviewCheck` / `ReviewCheckParser` / `FileConventions` / `ReviewCatalogue` are not part of this placement path.

## Remaining uncertainties

- This pass did not execute the cited tests or a live review. The mechanism is the source at the master tip above. The issue comment of 2026-12-06 records a dry-run check on a build that contained the change: a round-1 override `placementScore: factsWhenVerified` posted a minor at reviewer confidence 0.35 and facts 0.6 into the summary and blocked the round.
- Enabling the option is configuration. Until a round row changes `PlacementScore`, the bar still compares the reviewer's confidence.

## Not done, noted

None.
