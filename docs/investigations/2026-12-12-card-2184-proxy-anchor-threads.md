# CARD-2184 — out-of-diff findings as proxy threads

Date: 2026-12-12. Read-only acceptance check of CARD-2184 (GitHub #93) against `origin/master` `622f7ac798e631034ecd91f4d3b7ad9e8b232fc3`. The brief pin `1af41dcabe12212bdb11354d7fcb459eb6770f16` is an ancestor. The only review-tree commits between them are CARD-2188 OIDC (`OidcSignIn.cs`, `OidcSignInCoreTests.cs`). Proxy files are identical at both SHAs.

Card status when read: InProgress, High/Normal, external #93. Issue #93 is still open. Owner comment on 2026-11-30 (https://github.com/michal-ciechan/Antiphon/issues/93#issuecomment-7293724471) says the rules-only picker is on master, the default stays `off` because the C2110 publish tests pin the legacy placement, and two pieces were not built: the cheap-model tie-break, and moving the conversation when the real line later enters the diff.

No tests were run. Behaviour below is reconstructed from source on that master tip and from that comment.

## Verdict

Not fully met. Do not close Done. The posting path, header, policy switch, and selection tests are on master. Four acceptance points stay open.

## Per acceptance point

### 1. Real anchor first — met

`ReviewDiffAnchors.Locate` sets `InDiff` on the candidate (`server/Application/Review/Execution/ReviewReviewSteps.cs:713-732`). `ReviewRoundsPolicy.Place` posts an in-diff line inline and an out-of-diff line as summary-only (`server/Application/Review/ReviewRoundsPolicy.cs:285`; witness `tests/Antiphon.Tests/Review/ReviewRoundsPolicyTests.cs:46-47`). The proxy loop skips any candidate with `InDiff` (`ReviewReviewSteps.cs:1376-1380`).

Landed in `afeab96a3aecc6653090483a6dc8af7430a3416c` (2026-11-30).

### 2. Proxy anchor selection — open

What is on master (`server/Application/Review/ReviewProxyAnchor.cs:8-15`, `67-109`), last touched by `45b2ff36db35b47c4fc43deb631298e0cf8f384f` (2026-12-01):

- Right-side added and context lines only (`RightSideLines`, lines 31-65).
- Preference: same file, else (mode `any-file`) same folder, else any changed file (`Pick`, lines 73-83).
- Within a file: blank line, then comment or closing bracket, then the first line in the diff, then any remaining line (`Rank`, lines 98-108).
- Lines already used by this publish's inline comments, earlier posted finding lines, or earlier proxy hosts are skipped (`ReviewReviewSteps.cs:1365-1374`).
- The class comment states "Rules only, no model" (line 14) and "Threads people opened on the PR are not read."

Still open against the card:

- No preference for a file the finding names as the cause. `Pick` receives only `findingFile` (line 67).
- No "section header near the related content" rank, and no distinct "first line of a new file" rank. A `#` header counts as a comment.
- No cheap completion call when several candidates remain. Owner comment: not built.
- The choice is not stored on the finding as `hostAnchor: { path, line, rule, model }`. Publish keeps `Proxied` strings and a `ProxyHosts` list of path, line, and rule on the node output (`ReviewReviewSteps.cs:269-278`, `1507-1512`). `ReviewFinding.PostingMode` (`proxy_thread`) is `[NotMapped]` (`server/Domain/Entities/ReviewEngine.cs:536-537`) and is copied only onto the `review.finding.posted` outbox payload (`server/Infrastructure/Data/ReviewOutboxCapture.cs:109-115`).

### 3. Header note and permalink — met

`ReviewProxyAnchor.Header` (`ReviewProxyAnchor.cs:113-118`) writes the info note naming `path:line`, then "outside this PR's diff", then that the line is not the subject. `BlobRoot` (`121-128`) turns a pull URL into `https://github.com/owner/repo`, and the header links `{root}/blob/{headSha}/{path}#L{line}`. Publish prepends that header (`ReviewReviewSteps.cs:1435-1442`). Witness: `tests/Antiphon.Tests/Review/ReviewProxyAnchorTests.cs:61-67` and `ReviewEndToEndApiTests.ProxyAnchor.cs:40-45`.

### 4. Policy switch — open on the default

Values `off`, `same-file`, and `any-file` are validated (`server/Application/Review/ReviewPolicyLayering.cs:933-934`). A repo layer overrides `ProxyAnchor` (`server/Application/Settings/ReviewPolicySettings.cs:418`; witness `tests/Antiphon.Tests/Review/ReviewPolicyLayeringTests.cs:105-114`). The key on master is `Review:Policy:ProxyAnchor`, documented at `docs/features/012-review-engine/getting-started.md:1822`. The card text says `Review:Publish:ProxyAnchor`.

The code default is `"off"` (`ReviewPolicySettings.cs:203-208`). No repo JSON or YAML in the tree sets another value. With `off`, the finding stays summary-only, and `SummaryOnlyDetails` defaults true so a minor-or-above summary finding is posted in full (`ReviewPolicySettings.cs:210-215`, `getting-started.md:1823`). That is the #92 full-body behaviour the card asks for when the switch is off.

The card's default of `same-file` or `any-file` is not what shipped. The owner comment says the default stays `off` so the C2110 publish tests keep the legacy placement byte for byte.

Nits stay in the summary even when the switch is on (`ReviewReviewSteps.cs:1358-1380`; witness `ReviewEndToEndApiTests.ProxyAnchor.cs:56-85`). Worth-demoted out-of-diff findings also stay in the summary (`ReviewReviewSteps.cs:1379`, `getting-started.md:1817`).

### 5. Sync, and do not confirm Fixed because the proxy line changed — open

Once posted, the proxy comment id is the finding's `ExternalCommentId` (`ReviewReviewSteps.cs:1461-1475`), and `FilePath` / `LineStart` stay the real anchor. `ReviewService.SyncThreadsAsync` (`ReviewService.cs:2004-2056`) feeds every listed thread to `ReviewThreadSync.Apply`.

Met for ordinary thread handling:

- A reply on the proxy comment is recorded on the finding. Witness `ReviewEndToEndApiTests.ProxyAnchor.cs:119-161` (round 2: the WillFix reply lands on comment `c1`, and F1 keeps that thread).
- Resolving the thread accepts a non-blocker the same way as any Antiphon finding (`ReviewThreadSync.cs:290-294`). A resolved blocker stays open (`266-287`).
- An outdated thread alone leaves an open Antiphon finding open (`ReviewThreadSync.cs:297-301` applies Outdated only to external findings). Witness `tests/Antiphon.Tests/Review/ReviewThreadRulesTests.cs:113-136`.
- Fix-verify locates the real file and line (`server/Application/Review/ReviewFixVerifier.cs:147-148`, `162-172`, `412-416`, `458-484`). It does not read the GitHub comment line. `ReviewFixVerifySteps.cs:44` uses `ReviewProxyAnchor.BlobRoot` only for the moved-line link.

Open: a person's unconfirmed Fixed plus `thread.IsOutdated` confirms Fixed for every non-external finding (`ReviewThreadSync.cs:117-125`), with the text "The thread is outdated: the code it was on has changed". GitHub marks the thread outdated when the commented line changes. For a proxy thread that line is the host line. There is no proxy exception, and `PostingMode` is not stored on the finding, so a later sync cannot tell a proxy thread from a real one without reading the publish output. Witness of the confirmation path: `ReviewThreadRulesTests.cs:113-136`.

### 6. Tests, including re-anchor — open

Present, from `a291406652e260e284a4d12c429f97266a803f4e` and `45b2ff36db35b47c4fc43deb631298e0cf8f384f`:

- Same file, other file, no candidate, ranks, header, permalink: `tests/Antiphon.Tests/Review/ReviewProxyAnchorTests.cs`.
- End to end: one proxy thread, two findings on two lines, nit stays in the summary, host that cannot post reviews, second round keeps the thread and does not reuse its line: `tests/Antiphon.Tests/Review/ReviewEndToEndApiTests.ProxyAnchor.cs`.

Missing: a later push whose diff contains the real line, then either moving the conversation or noting that in the thread. `ICodeHost` can post a review, reply, list threads, and resolve (`server/Application/Interfaces/ICodeHost.cs:77-123`). It has no operation that moves an inline comment onto another line. The second-round witness pushes `FixDiff` (`ReviewEndToEndApiTests.cs:65-74`), whose hunk is the `finally` line, not the constructor the proxy finding is about, and asserts F1 keeps the round-1 thread (`ReviewEndToEndApiTests.ProxyAnchor.cs:154-160`). The owner comment says moving the conversation was not built.

## Overlap with the named in-flight files

No diff in those paths between the brief pin and `622f7ac798`. The proxy path does not reference `RunnerTerminalSession.cs`, `AgentSessionService.cs`, `AgentTaskDispatcher*`, `PhoneHome*`, `HostStats*`, `ReviewIdentity*`, `CurrentUserMiddleware.cs`, `ReviewCheck` / `ReviewCheckParser` / `FileConventions` / `ReviewCatalogue`. `ReviewViewer.cs` is the sign-in viewer. A remaining slice touches `ReviewThreadSync.cs` (the outdated confirmation) and is called from `ReviewService.SyncThreadsAsync`. `ReviewFixVerifier.cs` already uses the real anchor. A thread note uses `ICodeHost.ReplyToThreadAsync`; moving the GitHub line would need a host operation that is not there.

## Remaining uncertainties

- No deployed config outside this tree was read. In-repo, nothing overrides the `off` default.
- Whether GitHub's API can retarget an existing review comment was not checked. This repo has no such call.

## Not done, noted

A later plan can keep the default `off` and the rules-only picker, store the host line on the finding, reply on the existing thread when the real line enters the diff, and skip the outdated-thread Fixed confirmation for that host line.

## Next

plan. The root behaviour is confirmed on master; the open points are the ones the owner already named plus the outdated-proxy Fixed confirmation and the missing `hostAnchor` on the finding.
