# CARD-2162 — upstream prompt-source watch against master

Compared card `b36c3a2e-2c8b-4e35-80dd-94abdfd14ad7` (InProgress, external GitHub #68, revisions 1) with fetched `origin/master` `041ffe85de1bbfc963018d76d86bb63dcdf6b33b` (2026-12-10 19:33:00 +0000, `fix(CARD-2412)`). `git ls-remote origin refs/heads/master` returned that same SHA. The brief named `8682a5129e4af9c3f72847bf07b6458f398c0d34` (2026-12-10 16:28:53 +0000); that commit is an ancestor, 31 commits behind the fetched tip. This checkout is that tip. No tests were run. The card cannot close Done.

The card body still says nothing watches prompt sources, `ReviewGateKind.LearnProposal` is unused, and hash-triggered re-merge is design only. Those three sentences are stale on this tip. The five Wanted lines are the acceptance points. The 2026-12-06 issue comment (layered overrides) is owner steer that later commits cite as `#68 follow-up`; it is not in the card body.

## Point 1 — recurring compare of upstream SHA to the recorded lock — met

`ReviewSourceWatcher` is a `BackgroundService`, registered at `server/Composition/AntiphonComposition.cs:1759-1760`. `ExecuteAsync` (`server/Application/Review/ReviewSourceWatcher.cs:206-235`) calls `CheckAsync` when `Review:SourceWatchMinutes` is greater than 0, then the layer-lock check, conversion drafts, layer re-merge, and eval-evidence advance. The property defaults to 0, which the comment defines as on request only (`server/Application/Settings/ReviewDecisionSettings.cs:614-615`). `POST /api/review-sources/check` runs a check now (`server/Api/Endpoints/ReviewRunEndpoints.cs:106-112`).

`CheckOneAsync` (`ReviewSourceWatcher.cs:742-745`) compares the effective pin (`ReviewSourcePins.Effective`, `server/Application/Review/ReviewSourcePins.cs:49-54`) with the ref tip. A source with no `Sha` or no `Ref` is `not-watched` (`ReviewSourceWatcher.cs:736-737`). The same pass checks bundle locks (`ReviewSourceWatcher.cs:220-222`, `CheckLayersAsync` at `303-307`). First slice: `88bc1761ce3caa90d643dd32265cc431d98e2b77`.

## Point 2 — agent draft of the merged checks, instructions, and lock, with confidence and a rationale per change — open

Layer bundles, the 2026-12-06 steer, are met. `ReviewLayerReMerge.DraftAsync` (`server/Application/Review/Layers/ReviewLayerReMerge.cs:158-252`) sends only `drifted-touched` and `conflict` items to the agent, keeps a rationale and confidence per item (`241-243`), and writes `sources.lock` with the new parent pin (`231-233`). No flagged item moves only the lock and does not call a model (`174-180`). Commits `dccdcc778da58dc290afa151a16700dfee378efb` and `763045da449bccbb2a6ee71fb476a55b3dffeae6`.

Plain `Review:Sources` conversions are not that draft. `ReviewSourceDrafts.DraftAsync` (`server/Application/Review/ReviewSourceDrafts.cs:53-58`) returns Markdown text, model, and cost. It sets no `Confidence`, no per-output rationale field, and no lock. The prompt asks for a one-line reason inside the Markdown (`33-36`) and the class comment says nothing is written to the converted files (`12-13`). `Review:SourceDraftChain` defaults to null, so the periodic pass drafts nothing (`ReviewDecisionSettings.cs:617-622`, `ReviewSourceWatcher.DraftMovedAsync` at `689-693`). Commit `0b054695c27f7e87246930e7f57fc541e9737942` (GitHub #119).

## Point 3 — auto-apply when policy, confidence, and diff size allow; otherwise a LearnProposal-style gate or a PR — open

Layer re-merge is met, with the 2026-12-08 defaults. `ReviewLayerReMerge.cs:212-239` auto-approves when there is no conflict, confidence is at least the bar, the diff is within the line limit, and no guarded part is touched. Otherwise the gate is `human`. The bar defaults to 0.8 (`server/Application/Settings/ReviewLayerSettings.cs:79`). `MergeMaxDiffLines` defaults to 0, which that file defines as no limit (`81-87`). `MergeDelivery` defaults to `draft`, not `pull-request` (`95-99`). When delivery is a pull request, `ReviewSourceWatcher.DeliverAsync` (`584-670`) opens one labelled PR and merges it only when the gate is `auto-approved`. An auto-approved draft with no held eval becomes an accepted pin event by `antiphon:agent-remerge` (`ReviewSourceWatcher.cs:376-377`, `391-406`). The human decision for a source or a layer upstream is `POST /api/review-sources/{name}/accept|reject` (`ReviewRunEndpoints.cs:97-100`), not `ReviewGateKind.LearnProposal`.

`LearnProposal` is the learn-from-findings loop, not this watch. `ReviewLearnService.RefuseAsync` opens one (`server/Application/Review/Learn/ReviewLearnService.cs:581`) and `ReviewService.DecideAsync` routes that kind to `DecideLearnProposalAsync` (`server/Application/Review/ReviewService.cs:2693-2694`).

A plain moved source stays a person gate (`ReviewSourceWatcher.cs:178`). Accept records the draft (`ReviewSourcePins.cs:69-84`) and moves the pin. It does not apply check or instruction files, and there is no confidence bar and no PR of the converted files.

## Point 4 — re-merge only changed paths, and keep old SHA, new SHA, diff, and approver — met

Layer items are re-merged only when drift flags them (`ReviewLayerReMerge.cs:112-116` and `158-160`). A plain source's diff is the compare limited to files under that source path (`ReviewSourceWatcher.cs:747-759`).

The audit row is `ReviewSourcePinEvent` (`server/Domain/Entities/ReviewEngine.cs:712-757`): configured SHA, from SHA, to SHA, action, actor, note, changed paths, time, and for a layer re-merge the method, model, confidence, old hash, new hash, and pull request URL. `GET /api/review-sources/{name}/history` lists it (`ReviewRunEndpoints.cs:104-105`). Accept of an auto re-merge stores the justification in the draft and a capped note (`ReviewSourceWatcher.AcceptNote` at `415-428`, cap 2000 at `400`). Introduced by `5ce8195030ce43324bbac7f93eb4082ddb646f12`; merge columns by `dccdcc778da58dc290afa151a16700dfee378efb` (`server/Migrations/20261207160000_AddReviewSourcePinEventMerges.cs`).

## Point 5 — optional A/B of a labelled set, attached to the gate — met for layer pull requests

`Review:Layers:MergeEvidence` defaults to false (`ReviewLayerSettings.cs:132-138`). When delivery is a pull request and the flag is on, the watcher starts a golden-suite compare of the layer at the PR head against the current pin (`ReviewSourceWatcher.StartEvidenceAsync` at `552-564`; suite default `golden`, `ReviewLayerSettings.cs:120-130`) and posts the comparison before an auto-merge (`627-636`, `AdvanceEvidenceAsync` at `433-489`). A regression or a failed read leaves the PR with a person. Commit `2e2ccd3304869a5fd46189238f7d335dcd6bccce`.

Cases imported from past labelled PR runs exist separately (`ReviewEvals.FromRun`, `server/Application/Review/ReviewEvals.cs:1086-1092`, GitHub #94). The plain-source accept gate does not start that replay. The Wanted line says optionally, and the 2026-12-06 comment attaches the comparison to the re-merge PR. That path is on master and off by default.

## Remaining gap

Plain `Review:Sources` still has no structured confidence, no per-output rationale field, no lock, no auto-apply, and no write of the drafted checks and instructions. Accept only moves the pin and stores Markdown. Layer re-merge is not a substitute: the 2026-12-06 comment adds layer overrides beside the external-source watch, and `ReviewSourceDrafts` is still the #119 text draft.

## Overlap

The remaining slice does not need `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*.cs`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `ReviewViewer.cs`, `CurrentUserMiddleware.cs`, `ReviewFixVerifier`, `ReviewThreadSync`, `ICodeHost`, or `ReviewCheck` / `ReviewCheckParser` / `FileConventions` / `ReviewCatalogue`. `ReviewSourceDrafts.ConvertedChecks` only reads instance files through `ReviewCheckCatalogue.InstanceFiles` (`ReviewSourceDrafts.cs:66`). It also does not need `ReviewService.DecideAsync` if the gate stays `POST /api/review-sources/{name}/accept|reject`.

Dispatched tasks on board Antiphon at the time of this note (`GET /api/agent-tasks?boardId=8988ca03-7414-47ad-b0b6-51556c701703&status=Working,Dispatched`; Blocked returned no rows; `Ready,Queued` is not a valid status filter): CARD-2280 Review (regex check kind), CARD-2410 Review (approve race), CARD-2413 Plan (disputed finding), CARD-2183 Plan (eval case budget and suite gate), CARD-2230 Code (scorer chain), CARD-2373 TestDesign (shadow statistics), and this Investigate. CARD-2280 and CARD-2410 are the reasons to stay out of the check parser and `ReviewService.DecideAsync`. CARD-2183 is the reason not to grow eval-suite gating for point 5.

## Recommended slice

One plan, then one code task. Teach the existing conversion draft a confidence and a rationale per declared output, and auto-accept the upstream pin only when policy, confidence, and the path-scoped diff allow it. Otherwise keep the current accept/reject routes. The plan decides where an approved draft is written (instance check files, or a PR to the instance `.antiphon` repo). Leave `LearnProposal` and `MergeEvidence` alone.

## Not done, noted

Parse a confidence and per-output rationale from the conversion draft and auto-accept the pin under a source-level bar, without editing `ReviewService` or the check parser.

## Uncertainties

- Running values of `SourceWatchMinutes`, `SourceDraftChain`, `Layers:MergeDelivery`, and `Layers:MergeEvidence` were not read from the server. The code defaults are the ones cited.
- No watcher pass was executed. The verdicts are the source on `041ffe85de1bbfc963018d76d86bb63dcdf6b33b`.
