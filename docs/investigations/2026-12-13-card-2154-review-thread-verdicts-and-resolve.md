# CARD-2154: review engine replies with a verdict on every PR thread and resolves fixed ones

Investigate stage, task 2323e96d, 2026-12-13. Read-only comparison of the card's four acceptance points
(GitHub #66) with `origin/master` at `74c7652470314d44b809816d15304eb7ad8161c8`. The brief named
8682a5129; master had moved on by the time it was fetched. Nothing was built or run. The GitHub issue
page could not be read: the API was rate-limited and `gh` is absent on this runner.

## Verdict

**Mostly met; four gaps remain.** The reconcile action (on Merged and Closed runs too), the PR-wide
thread sync, verdicts for Antiphon's own findings with citations, model verdicts for other reviewers'
threads, the run-page button, the node record and the optional PR comment are all on master. Still open:

- other reviewers' threads are not judged automatically, neither after a reviewed push nor when the run
  finishes on merge or close;
- two of the card's policy rules are missing: the people-versus-bots reply setting and resolving a
  thread whose author has approved the PR since;
- replies on other reviewers' threads carry no file:line evidence, and outdated or unclear threads get
  no reply;
- the summary gives a per-thread verdict only for findings that are still open.

## Per point

| # | Acceptance point | State | Evidence (origin/master) |
|---|---|---|---|
| 1a | Reconcile run action, also on Merged/Closed | **met** | `POST /{id}/reconcile` at `server/Api/Endpoints/ReviewRunEndpoints.cs:599-600`. `ReviewService.ReconcileAsync` at `server/Application/Review/ReviewService.cs:1696-1728` does not check status: only a dry run or a run with no PR gets 409 (`:1700-1701`). Commit 793fdc57be. |
| 1b | Reads all threads, Antiphon's and other reviewers' (#64) | **met** | `SyncThreadsAsync` runs first in reconcile (`ReviewService.cs:1707`) and in refresh (`:724`). It imports other authors' threads with the `external` flag (`ReviewThreadSync.cs:29`). Commits 067cafec2a, 4c7d04df66; CARD-2219 d9e8d63a01. |
| 1c | Verdict per thread against the head or merge commit: fixed / partly / not fixed / disputed / outdated, with evidence | **met for Antiphon's findings, partly met for other reviewers' threads** | Antiphon's findings: the fix check (`ReviewService.cs:1936`, `FixCheckAsync` `:1870-1898`) uses verdicts fixed / partly / not-fixed / outdated (`ReviewFixVerifier.cs:101-108`), with commit and citation (`FixDetail`, `ReviewService.cs:1901-1906`). The anchor rule is the backup (`ReviewFinishCheck.cs:59-139`). A person's "by design" reply becomes Disputed (`ReviewThreadSync.cs:102-104`, #190). Other reviewers' threads get only addressed / not-addressed / unclear (`ReviewThreadVerdicts.cs:76-110`); there is no partly, disputed or outdated verdict. |
| 1d | One reply per thread with the verdict and evidence | **met for Antiphon's findings, partly met for other reviewers' threads** | Antiphon's: "Still present in `<sha>` at `<file>:<line>`" (`ReviewFinishCheck.cs:91`), the Fixed event text (`:123-134`), and unverified leaning replies with a link to the new location (649fe14c4b). Other reviewers': "Looks addressed at `<sha>` (Antiphon's check, p=…)" or "Still open at `<sha>`…" (`ReviewThreadVerdicts.cs:89,100`), with no file:line citation. An unclear thread gets no reply (`:80`, `:106-109`). The card's Notes ask for "a concrete code citation, or the thread stays open". Today, with `ResolveOthersThreads` on, a thread is resolved on p ≥ 0.8 alone (`:87-95`). |
| 1e | Resolve on fixed/outdated, else leave open | **met for Antiphon's findings, partly met for other reviewers' threads** | A Fixed bot event goes through finding sync, which resolves the thread. On a GitHub-outdated external thread the finding moves to Outdated (`ReviewThreadSync.cs:297-299`), but the thread gets no reply and is not resolved. |
| 1f | Update Antiphon's own findings to match | **met** | Fixed, Outdated, WillFix and Disputed transitions in `ReviewFinishCheck.cs:73,117,123` and `ReviewThreadSync.cs:101-104`. |
| 1g | A workflow node | **met for Antiphon's findings, open for other reviewers' threads** | The `fix-verify` node runs on every re-review (`server/Application/Review/Workflows/pr-review.yaml:18,46`). It closes Antiphon's fixed findings and their threads. No node gives a verdict on other reviewers' threads. |
| 2a | Runs automatically after a push is reviewed | **open for other reviewers' threads** | `ReviewThreadVerdicts.ApplyAsync` has one call site, `ReviewService.cs:1975`, which runs only with `threadVerdicts: true`. Only `ReconcileAsync` passes that (`:1709`), and reconcile has two callers: the endpoint and the run-page button. Commit 51e95896d4's body says "Not built: running reconcile automatically after each reviewed push." Antiphon's own findings are covered by `fix-verify` (row 1g). |
| 2b | Runs before a run finishes on merge or close | **met for Antiphon's findings, open for other reviewers' threads** | `RefreshAsync` calls `FinishCheckAsync(...)` with defaults (`ReviewService.cs:739`): `threadVerdicts: false` and `replyStillPresent: false` (`:1914`). The fix check, the claims check and the anchor rule run; other reviewers' threads are only counted (`ExternalOpen`, `ReviewFinishCheck.cs:33-34,138`). In the card's "Seen" case, the 2 Antiphon findings close but the 5 human threads get no reply until an operator clicks Reconcile. |
| 2c | Explicit operator action on Merged/Closed | **met** | Row 1a. The **Reconcile threads** button appears on any live PR run (`client/src/features/review/run/RunHeader.tsx:19-25,323`, `useReview.ts:248-258`). |
| 3a | Setting: may Antiphon resolve threads it did not open | **met (as a boolean)** | `ResolveOthersThreads`, default false (`server/Application/Settings/ReviewPolicySettings.cs:288-289`). |
| 3b | Setting: reply on people's threads or only on bots' | **open** | Only `ReplyToOthersThreads` exists, default true (`ReviewPolicySettings.cs:285-286`), and it does not tell people from bots. Bot-login handling exists only for Antiphon's own identity (`ReviewThreadSync.cs:226-235`). |
| 3c | Default: reply on all; resolve only Antiphon's own and threads whose author has approved the PR since | **partly met** | Reply-on-all is the default. There is no "author approved since" rule. Data available today: `ListSubmittedReviewsAsync` (`ICodeHost.cs:189-193`, CARD-2412) leaves out reviews with an empty body, so a bare approval is missing. `CodeHostReviewState(Login, State)` (`ICodeHost.cs:316-319`, via `GetPullRequestSignalsAsync`) is ordered oldest first but has no timestamp, so "since the thread" cannot be decided from it directly. |
| 4a | Run page lists the verdict per thread and what is left open | **partly met** | The reconcile and finish nodes store `report.Summary()` and the full report JSON (`ReviewService.cs:1987-2001`). The Timeline tab shows node summaries (`TimelineTab.tsx:229,285`). `Summary()` (`ReviewFinishCheck.cs:18-35`) lists a key and detail for each finding still open. Fixed and outdated findings, and other reviewers' verdicts, appear only as counts. |
| 4b | A final PR comment with the same | **met (opt-in)** | On finish, `FinishCommentAsync` runs when `Review:Policy:FinishComment` is set (default false, `ReviewPolicySettings.cs:300-301`; `ReviewService.cs:749-750,1791-1803`). Reconcile posts with `?comment=true` (`:1715-1724`). Both use the count-level `Summary()` from row 4a. |

## Remaining gap

1. **Automatic verdicts on other reviewers' threads.** They should be judged (a) when a run finishes on
   merge or close, and (b) after a reviewed push. Files: `ReviewService.cs` (`RefreshAsync` finish
   branch `:739`; walk or fix-verify hook) and possibly `ReviewFixVerifySteps.cs` / `pr-review.yaml`.
   Design question: how much model spend per push, since today this is one batched decision call per
   reconcile.
2. **Policy.** Two settings are missing:
   - a people-versus-bots reply setting;
   - an "author approved since" resolve rule.

   Files: `ReviewPolicySettings.cs`, `ReviewPolicySettingsValidator.cs`, `ReviewThreadVerdicts.cs`. The
   approval rule needs per-login approvals with an ordering against the thread, so it touches
   `ICodeHost` / `GitHubCodeHost`: an approval with an empty body is not listed today, and
   `CodeHostReviewState` has no timestamp.
3. **Evidence and coverage on other reviewers' threads.** Three things are missing:
   - a file:line citation in "Looks addressed" and "Still open", and resolving only when a citation is
     present;
   - a reply on unclear threads;
   - a reply and a resolve when a thread is outdated on GitHub.

   Files: `ReviewThreadVerdicts.cs`, `ReviewThreadSync.cs:297-299`.
4. **Summary detail.** A per-thread line for fixed, outdated and other reviewers' verdicts in
   `ReviewFinishReport.Summary()` (`ReviewFinishCheck.cs:18-35`). It feeds the run page and both PR
   comments.

## Overlap with in-flight work

- Gap 1 edits `ReviewService.cs` `RefreshAsync`, which is in flight. Hold it until that work lands, or
  keep the change to the `:739` call.
- Gap 2's approval data touches `ICodeHost`, which is in flight.
- Gap 3's outdated handling touches `ReviewThreadSync`, which is in flight.
- `ReviewThreadVerdicts.cs`, `ReviewFinishCheck.cs` (`Summary`) and `ReviewPolicySettings.cs` are not
  on the in-flight list.

## Recommended slices

- **S1 (S–M, no in-flight overlap):** gaps 3 (citation and unclear reply only), 4 and 2's
  people-versus-bots setting. Files: `ReviewThreadVerdicts.cs`, `ReviewFinishCheck.cs`,
  `ReviewPolicySettings.cs` and its validator.
- **S2 (M, after the in-flight ReviewService/ICodeHost/ReviewThreadSync work lands):**
  - gap 1, the automatic finish and push verdicts;
  - the "approved since" rule, which needs approval data from the code host;
  - replying to and resolving outdated external threads.

Both slices change policy defaults and spend, so the next stage is **plan**, not code.

## Remaining uncertainties

- The GitHub issue #66 page was not read (rate limit), so its current state and comments are unknown.
  Whether the operator considers the commit 649fe14c4b follow-up the end of #66 is not known.
- No test or live run was made. The "met" rows rest on source reading and commit bodies.

## Not done, noted

- Fix idea, one line: pass `threadVerdicts: true` into the finish branch, and gate resolving another
  reviewer's thread on a cited line plus an approval by its author.
