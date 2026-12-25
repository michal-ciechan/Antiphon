# CARD-2352 (GitHub #189): review-engine learn loop — investigation

Date: 2026-12-14. Read-only. Compared against origin/master `d4dea863bc91d66519b6f32d95a39ed452e31c96`. The brief named
`13d9afaf8f`, but master moved on during the task; none of the later commits touch the learn code.

## Verdict

**The loop is built end to end.** Its eight steps exist on master: reply, signal, proposal, PR, eval case, A/B, merge or
gate, and provenance. They landed as #190, #191, #192 and #204 between 2026-12-07 and 2026-12-08. The child cards CARD-2350,
CARD-2349, CARD-2367 and CARD-2366 are Done. `design.md` §13 says the loop now runs end to end
(`docs/features/012-review-engine/design.md:2015-2017`). An end-to-end test demonstrates it:
`tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.LearnEval.cs:36`
(`A_wrong_direction_reply_becomes_a_case_whose_ab_merges_its_proposal_and_a_patch_that_drops_a_golden_must_find_is_gated`).
I ran no tests (the brief said not to).

Two parts of point 1 are still open: the "ignored at merge" signal and the "missed (raised by a human)" signal. A smaller
gap sits outside the eight points: the manual `ImportRunAsync` ignores reply intent (see "Seen" below). These are new
signal sources, not missing parts of the loop. They are better as a follow-up card than as a reason to keep this card open.

## Per acceptance point

| # | Point | State | Evidence |
|---|---|---|---|
| 1 | Capture each outcome, with reason and scope | **Mostly met** | `ReviewLearnSignal` entity `server/Domain/Entities/ReviewEngine.cs:617-673` (outcome, confidence, instruction, scope + ScopePath, source thread, classifier provenance, `CorrectsSignalId`). Producers: thread replies `server/Application/Review/ReviewThreadSync.cs:82-99`; ask responses `/fixed /wontfix /dispute` `ReviewService.cs:2675` (8265c04a9b, #183 p3); finding responses `ReviewService.cs:2762`; person's correction `ReviewService.cs:3913`; dispute conceded `ReviewDisputes.cs:36,275` and `ReviewService.cs:3347` (6ac1eb91ff, #228); backfill of pre-#190 replies `Learn/ReviewLearnBackfillService.cs`. Scopes `ReviewEngineEnums.cs:165-175` (PR, path, repo, team). **Open:** ignored-at-merge and missed (human-raised) emit no signal: grep finds them only in Storybook prototypes (`client/src/stories/review-engine/PrReview.stories.tsx:438`, `Checks.stories.tsx:50`). Human threads are imported as findings with `ExternalFlag` (`ReviewThreadSync.cs:161`), but no learn signal is written. A fix the verifier confirms (`ReviewFixVerifier`) also writes no signal. (👍/👎 reactions on finding comments write `reaction` signals since GitHub #335.) |
| 2 | Classify with a cheap decision model into confirm / FP / wrong direction / standing instruction / noise | **Met** | 9cae9d491a (#190). `server/Application/Review/ReviewReplyIntents.cs:43-170` (decision chain `Review:Policy:ReplyIntent`, regex fast path and fallback). Intents are listed at `ReviewEngineEnums.cs:141-162`: FixedOrWillFix, Accepted, FalsePositive, ByDesign, WrongDirection, StandingInstruction, Question, Other. |
| 3 | Propose a change at the narrowest scope as an anchored patch on a layer | **Met** | 62dcb206df (#191) and 6b47ceb038 (#204). Kinds: do-not-flag, example, context-note, severity, new-check (`Learn/ReviewLearnProposals.cs:57-63`). Writers: anchored patch with provenance front matter `:218`, shadow new check `:340`. The lock/requiresHuman guard is at `:243-252` and `:351`. Promotion by repetition is in `ReviewLearnService`. |
| 4 | Turn the PR into an eval case with the corrected expectation | **Met** (learn path) | 259367e3bd (#192). `Learn/ReviewLearnCases.cs:78-108`: a wrong direction becomes a must-find with `direction` plus `mustNotSuggest`, FP or by design becomes must-not-post, and a standing instruction becomes a must-find with the instruction as its direction. Remaining gap: the manual import ignores reply intent (see "Seen"). |
| 5 | A/B the proposal on the golden set plus the new case | **Met** | `Learn/ReviewLearnEvalService.cs:83-101` (suite `ab-<id8>`, variant `learn-<id8>`) and `:310` (`ReviewLearnEvals.Decide` against `MinConfidence`). Cost caps: `MaxProposalUsd` and `MaxDailyUsd` (`:258`). |
| 6 | Open a PR to the overlay or team bundle with the patch, evidence links and A/B table | **Met** | `Learn/ReviewLearnPullRequests.cs:24-46` (`ICodeHost.OpenPullRequestAsync`), called from `ReviewLearnService.cs:292`. The target bundle is set by `TargetLayer`/`TargetBundle` (#204). The body is built by `ReviewLearnJustification`. |
| 7 | Gate on a human only for a regression or low confidence, else merge by policy | **Met** | The `LearnProposal` gate is created at `ReviewLearnEvalService.cs:523`. Auto-merge is `TryMergeAsync` `:438-475` (`MergeAsync` with the justification commit). Defaults are self-learning (`ReviewLearnSettings.cs:18-21,51`, 87be0997f3). `autoMergeBlock` covers locked and requiresHuman checks. |
| 8 | Record provenance: threads, classifier answer, eval result, merge | **Met** | `ReviewLearnProposals.cs:188-218` writes it on the file and stores `ReviewLearnProposal.ProvenanceJson` (`server/Domain/Entities/ReviewLearnProposal.cs:108`). The merge decision goes into the provenance under `merge` (`Learn/ReviewLearnJustification.cs`). |

## "Seen" scenario on today's master

- **The reply "only add it with a documented reason; make sure that is in a future check":** in the original incident the
  regex `ReviewThreadSync.Classify` matched nothing. On master the reply now goes to the decision chain first
  (`ReviewThreadSync.cs:82`), which can read it as a standing instruction or a wrong direction. The result becomes a
  `reply-intent` signal (`:99`). A standing instruction is enough on its own to form a group (`ReviewLearnProposals.cs:113`).
  The proposal, case, A/B and PR follow. This holds only if the chain reads the reply correctly; with the chain down, the
  regex fallback still gives `Other`.
- **Thread resolved, finding goes to `Accepted`:** unchanged (`ReviewThreadSync.cs:292-296`). It no longer matters to the
  learn loop, which reads signals, not finding status.
- **The manual import would keep the rejected suggestion:** `ReviewEvalService.ImportRunAsync` (`ReviewEvalService.cs:720`)
  still builds the case through `ReviewEvals.FromRun` (`ReviewEvals.cs:1106-1126`). That reads only file, line, severity,
  status and the external flag, so a resolved wrong-direction finding imports as a plain `mustFind` with no `direction` and
  no `mustNotSuggest`. A must-find holds no suggestion text, so the rejected suggestion is not itself asserted. The learn
  path's own case (`ReviewLearnCases`) does carry the correction.

## Not built, as design §13 itself records

These are all outside the card's eight points:

- **Standing instructions:** checked only on the PR they were given on; no synthetic case.
- **A/B runs:** one repeat only.
- **Client view:** none yet for learn proposals and their tables.
- **Severity changes:** no scoped severity change in a shared layer.
- **Bundle switches:** per-layer switches are not read from `layer.yaml`.
- **Facet layers:** none.
- **PR pinning:** the old "GitHub PR case cannot pin an older head" note is stale, since 6c1bb70388 (#212) pins
  `baseSha..headSha`.

## Overlap with in-flight work (if the follow-up is taken)

- A **missed** signal would be written from human-thread import in `ReviewThreadSync`, which is on the in-flight list.
- An **ignored-at-merge** signal belongs on the merge path in `ReviewService.RefreshAsync` (`ReviewService.cs:695`, merge
  handling `:732-734`), which is also in flight.
- A **verifier-fixed** signal would touch `ReviewFixVerifier`, also in flight.
- An **import that respects reply intent** touches only `ReviewEvals.FromRun` and `ReviewEvalService.ImportRunAsync`. It
  does not overlap.

## Remaining uncertainties

- I did not run the end-to-end test, so "built" rests on the code, the commit history and the test's existence.
- I did not measure the classifier's accuracy on the "Seen" reply.

## Not done, noted

- Follow-up card, roughly M: missed and ignored-at-merge learn signals, with "missed" feeding `new-check`. Optionally also
  verifier-fixed, plus an `ImportRunAsync` that reads the latest reply-intent signal per finding.
