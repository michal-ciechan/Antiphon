# CARD-2350 learn proposals are already on master

Date: 2026-12-13. Compared read-only with `origin/master` `e7d2d87789872a8c7701d4647deb06459d6095c2` (fetched this pass; `git merge-base --is-ancestor` holds). Card `c48c59e7-053b-46f2-9139-60c3d8d3a4b7` is still Backlog. GitHub #191 is still open, labeled `status:review`. No product code was edited and no test was run. The mechanism is reconstructed from the source and the committed acceptance tests on that tip.

Verdict: both acceptance points are met. The card can close Done.

## Acceptance

### 1. Standing instruction on a deployment-config PR becomes a check proposal, thread linked — met

The quoted rule is the HTTP acceptance test. A standing instruction ("Only add label X to a deploy config when a firewall needs a fixed IP, and say which firewall.") on finding F1 becomes one `context-note` proposal on `check:SEED-0001`, layer `repo` / `acme/widgets`, file `.antiphon/review/prompts/learn-*.patch.md`. The patch starts `patches: check:SEED-0001`, appends `Context: <rule>` under the `prompt` anchor, and carries the discussion URL. The pull-request body contains the same URL. `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.Learn.cs:21-130`.

The same sentence is the unit fixture for grouping and for the anchored patch. A repo-scoped standing instruction is its own group on the repo layer; a team-scoped one is the team layer. The patch target is `check:DEPLOY-1` / anchor `prompt`, and the file contains the source URL, the classifier line, and `promptVersion`. `tests/Antiphon.Tests/Review/ReviewLearnProposalTests.cs:56-87` and `:90-118`.

Mechanism on the tip:

- A standing instruction whose scope is not this pull request is eligible on its own. Groups are repo + check + path. The layer is team when any signal is team-scoped, otherwise repo. `server/Application/Review/Learn/ReviewLearnProposals.cs:94-118`.
- The agent is asked for the smallest of `do-not-flag`, `example`, `context-note`, `severity`, or `new-check`. `server/Application/Review/Learn/ReviewLearnAgent.cs:18-33`.
- A context note is an anchored append on the check's `prompt` section (`Context: …`), or a new shadow check file `checks/learn/<id>.md` when the kind is `new-check`. Not a copied check file. `ReviewLearnProposals.cs:161-180` and `:334-343`; written in `server/Application/Review/Learn/ReviewLearnService.cs:414-465`.
- Provenance on the patch records the proposal, signal ids, source threads, classifier answers, model, chain, prompt version, and the eval result. `ReviewLearnProposals.cs:186-200`.
- The pull-request body lists each evidence thread and an A/B section. `ReviewLearnProposals.cs:462-491`.
- On demand is `POST /api/review-learn/runs` (`server/Api/Endpoints/ReviewPolicyEndpoints.cs:98-103`), which calls `ReviewLearnService.LearnAsync` (`ReviewLearnService.cs:193-298`). The scheduled pass is `ReviewLearnScheduler` every `Review:Learn:IntervalMinutes` (default 60). `server/Application/Review/Learn/ReviewLearnScheduler.cs:12-20` and `server/Application/Settings/ReviewLearnSettings.cs:17-21`. Registered in `server/Composition/AntiphonComposition.cs:1730-1733`.

Team and instance layers are the same writer. Two repos of one team with the same normalised key promote to the team layer; two teams promote to the org layer (the instance overlay). Defaults are 2 and 2. `ReviewLearnSettings.cs:37-41`, `ReviewLearnProposals.cs:375-406`, `ReviewLearnService.cs:271-284`. Unit witness: `ReviewLearnProposalTests.cs:164-191`.

### 2. A proposal that would disable a guarded check is refused and routed to a gate — met

Two false positives on `SEED-0002` with `lockChecks: [SEED-0002]` produce a `do-not-flag` proposal whose status is `refused`, guard `lockChecks SEED-0002 (set by instance)`, and a `LearnProposal` gate on that run (`ReviewQueueItemStatus.Unassigned`). No second pull request is opened. `ReviewEndToEndApiTests.Learn.cs:132-145`.

Any text change (`do-not-flag`, `example`, `context-note`) and any lower severity on a `lockChecks` check or a `requiresHuman` check is refused. A higher severity is not a weakening. A new check is not a weakening. `ReviewLearnProposals.cs:349-373`. Unit witness: `ReviewLearnProposalTests.cs:150-161`.

`WriteAsync` calls that refusal before writing a file and `RefuseAsync` stores status `refused`, the guard name, and a `ReviewGate` of kind `LearnProposal` on the signals' run. `ReviewLearnService.cs:361-365` and `:563-587`. A patch the layer preview itself refuses (including a locked prompt anchor) takes the same gate. `ReviewLearnService.cs:501-537`.

A learn proposal never writes a workflow overlay, so a locked node is not weakened. The writer emits only an anchored prompt patch, a `checks.patch.yaml` severity entry, or `checks/learn/<id>.md`. `ReviewLearnService.cs:414-465`. Design records that limit at `docs/features/012-review-engine/design.md:1951`.

## Wanted items (all met on the same tip)

| # | Claim | Where |
|---|---|---|
| 1 | Scheduled and on-demand pass; group by check, path, repo; smallest of do-not-flag, example, context note, severity, new check | `ReviewLearnScheduler.cs:34-47`, `ReviewLearnService.cs:207-268`, `ReviewLearnAgent.cs:21-27` |
| 2 | Anchored patch on the narrowest layer (repo `.antiphon/review`, team bundle, org overlay), not a copied file | `ReviewLearnSettings.cs:56-67` (`TargetLayer` default `narrowest`), `ReviewLearnProposals.cs:161-185`, `ReviewLearnService.cs:368-373` |
| 3 | Never weaken a locked check, a `requiresHuman` gate, or a locked node; the check case goes to a gate | Acceptance 2. Locked node: no workflow write, `design.md:1951` |
| 4 | Same normalised change in 2 repos of a team promotes to the team layer; in 2 teams, to the org (instance) layer | `ReviewLearnSettings.cs:37-41`, `ReviewLearnProposals.cs:375-406` |
| 5 | Provenance: threads, classifier answers, model, prompt version, eval result | `ReviewLearnProposals.cs:186-200` |
| 6 | One pull request per written layer, evidence threads, A/B section | `ReviewLearnPullRequests.cs:8-46` groups by host, written layer, repo, layer label, and base branch |

## Commits on this master

- `62dcb206df034c5949dc349ffab2431809f60654` (2026-12-07) `feat(review): learn proposals turn learn signals into anchored check and prompt patches on the narrowest layer, opened as one PR per layer with provenance (#191)`. Ancestor of `e7d2d877`. This is the first cut of the card.
- `259367e3bdaff430024a4d00f3c987052c7ea43a` A/B-gates each proposal (#192). Also an ancestor.
- `6b47ceb038aa631c67b39fdacf248f8c709692a9` safe enablement and the 2026-12-08 self-learning defaults (#204). Also an ancestor.

Under those defaults, `Review:Learn:Eval:Enabled`, `BeforePullRequest`, and `AutoMerge` are true (`ReviewLearnSettings.cs:265-306`). The proposal, the patch, and the thread link are still written first. The pull request opens after a passing A/B, or after a person approves the gate, instead of at once (`ReviewLearnService.cs:286-294`, `ReviewLearnPullRequests.cs:8-11`). The #191 HTTP test turns the eval gate off so the pull request opens immediately (`ReviewEndToEndApiTests.Learn.cs:65-66`). That ordering change does not drop either acceptance point. A locked or `requiresHuman` check still never auto-merges (`ReviewLearnProposals.AutoMergeBlock`, exercised in `tests/Antiphon.Tests/Review/ReviewLearnSafeEnablementTests.cs:124-140`).

## Tracker lag

The card summary still says section 13 has no implementation beyond the `LearnProposal` gate kind. `design.md:1933` now says the #191 first cut is built, and `design.md:2019-2020` says the loop runs through proposal, pull request, A/B, and merge or gate. GitHub #191's public page (read 2026-12-13, no comment) still shows Backlog and `status:review`, and links `62dcb206df`. Nothing was closed or labeled from this pass.

## Not done, noted

No product gap. Tests named above were not executed in this pass.

## Overlap

No remaining slice. The landed path calls `ICodeHost.OpenPullRequestAsync` at `ReviewLearnPullRequests.cs:46` and parses checks through `ReviewCheckParser` in the unit fixtures. It does not leave an edit in `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewService` `RefreshAsync` / `RequestRoundAsync` / `DecideAsync` / `SyncThreadsAsync`, `ReviewFixVerifier`, `ReviewThreadSync`, or `ReviewCatalogue`.
