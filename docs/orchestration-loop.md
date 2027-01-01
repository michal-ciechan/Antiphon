# The orchestration loop

How a card gets from the board to shipped, using delegates. Written from what actually worked
2026-08-13..16, including the parts that did not. The aim is that this is repeatable without
re-deriving it, and mechanical enough to automate later.

The orchestrator's job is to **decide, verify and record**. The reading, the writing and the running
are delegated. The orchestrator's context is the scarce resource: spend it on judgement, not on
archaeology - and verification is not archaeology's quieter cousin. It is trust, by default.

An **external** orchestrator (ChatGPT / Codex outside an Antiphon TUI) uses a named Delegation
Capability, not `Delegation:AllowedRoots` and not Codex remote control. The operator procedure and
the `scripts/antiphon delegate create --capability` UX live in [ops-http.md](ops-http.md).

| Orchestrator skill | Use |
|---|---|
| [antiphon-status-update](../.claude/skills/antiphon-status-update/SKILL.md) | Operator status, rc progress, and in-flight work; gathers raw facts with `scripts/antiphon status-snapshot`. |

## Orchestrator operational autonomy (restart, rollout)

An orchestrator MAY restart or upgrade the AppHost, restart session runners, and run docker-based
server2 rollouts without asking a human. This includes pulling the canonical checkout with
`git pull --rebase`, running `scripts/antiphon restart-apphost`, restarting the desktop runner even
while detached PtyHosts are active (they are re-adopted), the cold first Seed, and the
`scripts/antiphon deploy-server2 --rolling` phases `deploy-temp`, `drain-old`, `redeploy-old`, `drain-temp`, and
`retire-temp`: its `--dry-run` preview and then, at once, the enabled apply with that preview's
`enabled-<operation-id>` token. Retire temp automatically at the end of every rollout, never asking
(operator, 2026-11-03); stop and report only on `RecycleUnpublishedWork` or `RecycleWorktreeDirty`,
or on a missing registry (`RecycleGitAuditUnknown reason=registry-missing`): only the operator writes
`retirement-origins.json`, so neither a retry nor a Debug task can fix it. Send any other refusal
to a fresh preview and apply once, then a Debug task. Restart the standing server2 runner only
through those rolling phases. Follow the
[AppHost restart](apphost-runbook.md) and [staged server2 rollout](docker-stack.md#staged-server2-rolling-rollout-card-0934) runbooks.
During a staged server2 rolling rollout, keep dispatching new work to `server2-temp` until the standing `server2` is fully ready (`redeploy-old` exit 0 and smoke/Both passed); the moment it is ready send new work to `server2` and start `drain-temp` (which waits for temp's running tasks, `--wait-idle-minutes 240`); there must always be a server2 (standing or temp) accepting work, and the orchestrator never pauses dispatch or drops below its in-flight target (6) because of a rollout. Tasks on `server2-temp` do not block `drain-temp`, it waits for them to settle. Canonical statement: [Continuous dispatch during the rollout](docker-stack.md#continuous-dispatch-during-rollout).
For a desktop runner restart, use `scripts/antiphon restart-session-runner`;
use `--hard` only for a planned supervisor refresh under the AppHost runbook.
`--kill-sessions`, and any other restart, rollout or retire path that stops live sessions, may end only a session that is clearly stale (older than 24 hours and idle, with no Working turn, no live Blocked question awaiting an answer inside that window, and no unpublished work: published, or nothing to publish), while a session younger than 24 hours, one with unpublished or dirty work, or one that is mid-turn, still needs the operator, `-AllowWorktree` stays forbidden, and the stops `RecycleUnpublishedWork`, `RecycleWorktreeDirty` and `RecycleGitAuditUnknown` are unchanged.
An orchestrator may pass `--expendable-leftovers` on `drain-temp` when every remaining session on that runner is at least one day old, and it may not pass `--allow-younger` or `--accept-listed-loss`.

Before and after an AppHost pull or restart, verify that queued lands have finished, no worktree is
half-reset, the canonical source-root `HEAD` matches `GET /api/version` SHA, and `/health` succeeds.
Wait for any land in progress before pulling; never pull while a land runs: the pull fast-forwards
the canonical checkout a land writes to. The server2 rolling phases need no land freeze: lands are
desktop work and the census waits only for a land bound to the runner being recycled (CARD-1353).
After a restart, inspect the
registered child journal. Never use `-AllowWorktree` or touch the user's untracked files in the
canonical checkout. If an intended upgrade makes the before-version differ from the new `HEAD`,
record the old matching SHA before pulling and require the new matching SHA after restarting.
Before an AppHost or desktop runner restart, ensure `logs/apphost.restart.lock` and
`logs/apphost.launch.lock` are clear; AppHost exit 3 refuses the restart, so inspect ownership
and both locks before retrying.

Orchestrators may perform the documented in-container disk cleanup of a **running**
main as the runner user, and remove the retired temp project's volumes. They
must ALWAYS retire temp (`retire-temp`) once scheduling is back on main, under the
[volume recycling policy](docker-stack.md#volume-recycling-and-disk-reclaim-card-1008).
Every drain, zero-work, routing, land, unpublished-work and unreferenced-volume
precondition for volume removal in that procedure must pass. Gate 8 observes exit
and removes only proven owned exited temp containers; always run gate 9
`retire-temp` afterward, including already-absent cleanup. Normal `retire-temp`
also recovers older exited retirement; its pinned offline publication audit and
strict volume proof remain mandatory. Main volume recycling by hand is not
authorized or documented: it is scripted only, to be implemented inside
`redeploy-old` / `deploy-parent` by CARD-1008. Stopping main by hand makes
`Assert-ZeroCounters` refuse with `RunnerCounterUnknown` before deployment.
A retained temp volume blocks deploy-temp before `/drain/clear`.
`Assert-TempRetirementClearable` refuses `TempVolumesRetained` while any of the
four temp-private volumes is present, and an unresolved retirement journal blocks
even when they are absent. Gate 9 stays incomplete until that journal is Completed
with the volumes absent, or an audited Close is recorded. Close is
`scripts/antiphon retire-runner-volumes --close` with the operation
id, the expected journal digest, and a reason file. It is a journal transition,
not a delete. `scripts/antiphon verify-card0849-caches --case Retired` still requires
`tempPrivateVolumes=0`. The publication audit is the content proof. The helper
image is the tooling that runs that audit, not a substitute for it.
Temp retirement deletes exact names in state, dind, tmp, work order, with a durable
intent and fresh guards before each delete. Its four-attempt census uses one
180-second monotonic budget and 2/5/10-second backoffs; a later refusal records
PartialRefused and retains the remaining volumes.

Still requires a human: `Reset`, Docker prune, recycling runner-state or cache volumes
beyond that policy (main state/cache recycling requires explicit opt-in), deleting
deployment markers or donor tars, any removal while a recycling precondition fails,
and other destructive or irreversible steps outside that grant; deleting other data;
killing a session younger than 24 hours, one that is mid-turn, or one holding unpublished or dirty work, and killing alwaysOn agents;
changing budgets, routing pins, or settings; spend beyond a sanctioned canary; handling secrets;
touching the user's untracked files; or touching the standing server2 runner container outside
the rolling phases or the documented in-container cleanup of a running main. Pause for explicit human authorization before any such step, except the
operator's CARD-0934 authorization to stop remaining server2 sessions after the staged rollout's
four-hour drain cap, under [that procedure](docker-stack.md#staged-server2-rolling-rollout-card-0934).

---

## 0. What the orchestrator may read, and what it must send out

1. **Trust the report.** The default, every time. A settled task's own report - what it changed,
   what it ran, what passed - is the evidence. Merge on it, close on it, move on. Re-reading a diff
   or re-running a named test "just to be sure" is not diligence here; it is spending the
   orchestrator's context on a question the delegate already answered. The evidence is the
   task's full `Result` (`scripts/antiphon delegate status <id>`, or the task drawer Report section). A
   `[task … done]` note may be a distillation of that report (CARD-0330,
   `antiphon-output-distiller`) once `OutputDistillerMode=Apply`; until then the note is still
   the raw text and the distilled bullets live on the task as `DistilledResult`. Either way the
   distilled bullets are a pointer, not a substitute. If the summary is not enough, poll the
   full report — that stamps `FullReadAt` on an Applied ledger row.
2. **Ask the same delegate.** Real reason for concern - the report is vague, contradicts itself, or
   skips something the brief asked for - is answered by going back to the agent that did the work,
   not by reading its diff cold. Reply into the same task asking for the missing detail. It has the
   context; re-deriving that context from the code is the archaeology this whole doc exists to
   stop, just moved one stage later.
3. **Delegate the investigation - rare.** Only when the delegation pipeline itself is broken -
   unreachable agent, a stuck task, something wrong with the pipeline rather than the work - does
   direct reading become the answer, and even then it is a `Debug`/`Plan` delegate's job. "This
   one's quick" is the rationalisation that produced CARD-0246's inline fix (eight reads in ninety
   seconds, then an Edit, a build, a commit and a deploy, all in the orchestrator's own context) -
   the exact thing this ladder exists to make rare.

**The standing rule (CARD-0017)**

Delegate the reading. When you need to know how something works - what a file contains, where
something is called, what shape the data is, whether an endpoint exists - send a delegate and
take its answer. Do not read it into your own context. This holds even when the answer looks one
grep away, and even when the delegate is another frontier-tier agent: your context is the scarce
resource for the whole run, and every file read into it is capacity the run never gets back.
Read directly only what you must quote exactly or must judge personally.

The canonical copy is `server/Bundles/orchestrator.md`, which every sub-orchestrator launch
composes and which a standing orchestrator carries when the `orchestrator` bundle is attached;
this copy exists so AGENTS.md has an owner to route to. A standing orchestrator's register is
`ReplyStyle`, chosen per agent, not prose in its prompt append. A standing orchestrator's bundle
composition is kept current automatically: an idle seat with drifted bundles is relaunched with
`--resume` at its next idle window (CARD-0334), so a bundle edit reaches it without a manual
restart.

For a channel-facing standing agent, `Phone` is an explicit reply-style option for its
human Telegram/Slack summaries, including task completions, checks and scheduled prompts.
The full worker report and stage handoff retain their own contracts; do not put Phone
rules into delegation briefs. AlwaysOn or an Orchestrator name alone does not select it.
See [CARD-0417](superpowers/plans/2026-09-07-card-0417-channel-reply-conciseness-plan.md)
for the required real-reply canary before expansion.

**Also delegated: the landing mechanics.** For a delegated Worktree task, the orchestrator orders
the landing with `scripts/antiphon delegate land <id> --expected-source-sha <full-sha>` (optionally `--verify <filter>` and `--review-evidence-id`); the server fetches,
rebases, verifies when required, fast-forwards, pushes, and cleans up. The resulting
`Landed` / `AlreadyPresent` / `LandedWithResidue` outcome records confirmed remote containment.
Publication and cleanup have separate durable statuses. `LandRefused` leaves publication
unconfirmed and can follow local target advancement. A cleanup retry emits `LandingCleanup`
for the same operation, without another publication. A request survives a server restart.

CARD-1379 durable land selection: the single reader reconciles committed pending
requests before its first selection and before every subsequent selection.
Wakeups are hints, including cleanup retries; a failed or incomplete scan admits
nothing. Ready requests sort by original `RequestedAt`, then ordinal lowercase
request ID. Legacy pending tasks are normalized without changing their age.
A Held request is attempted once per sweep generation, so later eligible work
can proceed; its original ordering key returns at the next periodic sweep.
Snapshots hide provisional entries until reconciliation completes. Entry identity
still prevents an old completion from releasing a newer request's claim.

CARD-1379 verification holds the land-execution lock through publication and
cleanup. The repository mutation lease covers source resolution, preparation,
rebase and recovery pins, then ends together with its Git read-cache scope.
An atomic verification-window marker fences ordinary writers during the build
slot wait and verifier children. Only the owning process's live capability
admits typed full-SHA fetches and distinct ordinary managed-worktree claims;
purpose strings and a marker alone grant nothing. Unknown or unjoined child
evidence still fences. Repair/adoption, SourceLanding, Interim and parked work
retain ordinary admission.

After joined verification and build-slot release, the window closes before a
new mutation lease and read scope are acquired. The protocol reloads durable
authority and validates the immutable candidate ticket, checkout identities,
tracked cleanliness, locks, sequencers, pins, source, approval and destination.
It refuses changed candidates instead of resetting them under an old result.
CARD-1463: the tracked-cleanliness, lock and sequencer refusals
(`verification_tracked_tree_changed`, `verification_sequencer_changed`, the
index-lock codes) apply to the land worktree. The task worktree is probed with the
same read-only inventory (`GIT_OPTIONAL_LOCKS=0`, the CARD-1449 C688 list), but a
finding there is guarded-cleanup residue under CARD-0688 D-2/D-12, not a
refusal: the land publishes and cleanup ends `Refused` with `source_dirty`,
`source_branch_mismatch`, `active_sequencer` or the index-lock code. A sequencer
probe that cannot answer still fails closed: `ObserveSourceResidueAsync` does not
catch a `HasActiveSequencerAsync` failure (`rev-parse --absolute-git-dir` failing as
`LandingGitCommandException`, or an unreadable admin entry), so the land refuses as
`landing_io_error` before any push. A task
coordinate, active-operation pointer or status moved during the window refuses as
`task_coordinates_changed`, judged before the lease and pending-operation checks.
The existing remote target observation, push CAS, confirmation and bounded
target-race reprepare path remain authoritative. Completed artifacts do not
make a restarted Prepared operation verified.
The ticketed re-entry keeps the operation's mode: a fresh land settles as `Fresh` on its
terminal `mode=` detail and `LandingMode`; only a fresh entry that finds an operation
mid-flight relabels it `ResumePublication` (CARD-1449).

Generated verification evidence stays ignored (CARD-1015); essential receipt lines and
provenance belong in the stored task report. Ignored output does not dirty tracked source.
Program registers `FileSystemEvidenceRetention` (CARD-1446 S4a): evidence-class ignored files
are copied, byte-verified, under `WorktreeCleanup:RetainedEvidenceRoot` before the tree is removed.
Null or whitespace derives `Path.Combine(WorktreeRoots.Resolve(GitSettings), ".retained")/<taskId:N>/<attemptId:N>/`
(CARD-2244). `WorktreeRoots.Resolve` resolves `Git:WorktreeBasePath` once for creation and cleanup:
an absolute value is only `Path.GetFullPath`; a relative value resolves under `AppContext.BaseDirectory`,
never the process working directory. For an explicit override, use a fully qualified path outside
the current and other managed worktrees. Replace relative or drive-relative overrides such as
`C:retained` with a full path or clear the override to use the default. Before copying, cleanup
checks the normalized path with the host's case rules. An invalid override or two blank settings
refuse evidence-bearing removal and leave the tree in place. Correct the setting and retry cleanup.
Each file is verified beside its destination and renamed into place. On retry, an identical file
is reused. Only a nonempty, shorter, exact prefix at the same task, attempt and relative path is
replaced as an interrupted legacy copy. Other conflicts keep both the original tree and retained
file. Outside writes to the attempt directory are unsupported and can invalidate that attribution.
An unlisted
`.antiphon` spill is evidence (`**/.antiphon/**`, S4b). Publication can still succeed while
cleanup refuses on a protected name and retains residue. Whole completed-card worktree removal belongs to CARD-1017;
this policy supplies neither that deletion authority nor durable raw-artifact storage.
A 409 with code `land_running` means a land is running in this server now: wait for its outcome
event. For a 409 with another code, read its code and message and follow the route it names; the
table below gives tested examples. A `Warning` "did not finish (server restarted); re-running" is
informational. The orchestrator decides the order and what a refusal means, but does none of those
git operations itself.

| Conflict code | Test (TUnit, Antiphon.Tests) | What it asserts |
|---|---|---|
| `land_running` | `AgentTaskLandApprovalRequestTests.C488_ActiveRequestConflicts` | a second request for a task with a queued land is refused `land_running`; one pending request remains |
| `repair_source_landing_owner_required` | `RepairSourceLandRefusalTests.C603_RepairLandRefusalNamesReviewedOwnerRecovery` | a RepairSource task's land is refused with status 409; no land request or landing is recorded, the event count is unchanged and the queue is empty |
| `review_evidence_subject_mismatch` | `AgentTaskLandApprovalRequestTests.C788_AdoptionSubjectMismatchNamesSourceAndFlag` | an owner-subject Review with `AdoptFromTaskId` is refused, naming `--from-task <source>` |

**Reviewed owner recovery (CARD-0753).** A Code/Worktree owner that settled Failed or Blocked can
land only through an explicit Clean Final/Full Review of the exact current pushed source tip.
The Review evidence's `subjectTaskId` names the task whose exact current pushed tip was reviewed:

| Operation | Evidence subject | Landing command |
|---|---|---|
| Ordinary owner review | Original Code/Worktree landing owner | `land <owner> --expected-source-sha <sha> --review-evidence-id <evidence>` |
| Recover reviewed owner branch | Same owner | Same flags plus `--recover-reviewed-source` |
| Adopt another eligible task's reviewed branch | Source task named by `--from-task` | `land <owner> --from-task <source> --expected-source-sha <sha> --review-evidence-id <evidence>` |

The Review's own task ID and `--start-ref` do not establish source identity. The caller's brief
must name both owner and source when they differ. Keep explicit `--card`: a fresh same-card Review
may name the source. Or create a card-less Review with `--worktree --start-ref <sha> --review-subject <owner>`
(CARD-2526): its evidence can bind only to that owner, and only at the SHA its own checkout was cut at. A follow-up Review must name its `FollowUpOfTaskId` as the evidence subject;
commission a fresh same-card Review when an old-owner follow-up conflicts. An adopted source
retains its branch and lands through the original owner. The server validates subject, ref,
repository and SHA,
then pins and aligns the owner source under the repository lease; adoption pushes the owner ref
with an exact `--force-with-lease`. A NeedsResolution request may be superseded by a new reviewed
request; Queued, Held and Running requests cannot. The original task status stays historical.
The request and landing receipt record the old owner remote tip, source relationship, and whether
the reviewed replacement contains each old owner patch; uncontained commit IDs remain visible.
An open land-origin Merge helper with a live session blocks supersession; an inactive helper is
canceled as the new reviewed request takes custody. If a helper fails or is canceled while its
request still needs resolution, the owner gets a Warning and a fresh Conflict notification.
If a reviewed recovery rebases with conflicts, the owner keeps its historical status and the
request remains NeedsResolution. A plain `land` or a completed Merge helper cannot turn that
request into an ordinary land; commission a new reviewed recovery after resolving the source.
An unconfirmed previous publication needs its own recovery before another source is adopted.
After publication, a cleanup-only retry uses that operation's saved recovery authority even if
the owner's later task status changes; it cannot publish again or select a new source. Cleanup
does not remove an owner worktree while its task is Queued, Dispatched or Working.

Reviewed owner recovery and adoption prove identity from live worktree registrations
before moving the owner ref and again immediately before resetting its checkout.
After CAS, only identity is checked: HEAD and branch must be the reviewed tip and
the common directory, registered path, Git directory and symbolic ref must match
the pre-CAS sample. A missing, redirected or otherwise unprovable registration
refuses without resetting or repairing metadata. A post-CAS refusal is
`adopt_local_changed`, except that an untrusted post-reset status refuses
`status_untrusted`: "Git status wrote to stderr; worktree cleanliness could not be verified."
Both refusals retain durable reset intent and recovery pins; a refusal before reset
also keeps the old index/bytes and the ref at the reviewed tip. Cleanup also samples live registration;
uncertainty retains the checkout and any already-confirmed publication.

<a id="adopting-a-land-resolver"></a>
**Adopting a land resolver (CARD-2605).** A Code owner may also adopt its own Succeeded or
Failed land-origin Merge Worktree child H. H must have Target base mode, a recorded start,
the same card, project, repository and target, and its own distinct pushed branch at M.
Check the actual ref even for a `merge_helper_unpublished` failure. A staged result or a push
only to the owner or target cannot supply H's ref. Existing repair, snapshot, pending-land,
RefOnly recovery and live-helper exclusions still apply. Blocked and canceled helpers are
ineligible. Adoption leaves H's checkout and ref intact.

The superseded request's approved tip takes priority over the owner's pre-adoption remote
tip, with the pre-adoption local tip used when the remote was absent. H must have started
at that tip or carry it in M's history. A resumed reset uses recorded before-images. An
unproven relationship refuses before the owner moves.

Commission a fresh same-card Final Review with Full ordinary scope and `--worktree --start-ref <M>`.
Identify H by full GUID as `subjectTaskId` in the brief and bind its full ref, repository and
`reviewedSourceSha` M. Omit the owner follow-up link and `--review-subject` (Code/Debug only).
With that Clean evidence use
`scripts/antiphon delegate land <owner> --from-task <H> --expected-source-sha <M> --review-evidence-id <id>`.
If only the owner's branch holds M, use the owner's own Review and landing route.

**Repair source (CARD-0499).** When a Code Worktree task must work on a branch that is already
checked out elsewhere, pass `scripts/antiphon delegate create --repair-source <owner-guid>` (full GUID of the original
Code/Worktree landing owner). Antiphon records that owner, routes the repair onto its own unique
branch at the owner's recorded SHA, and attributes a claimed post-dispatch commit on the owner's
ref. `--repair-source` alone sets no merge target and grants no Land: a repair task's
`land` is refused `repair_source_landing_owner_required`. Integrate through the original owner
(or an explicit merge target equal to the owner's branch). A task tagged `--repair-source` is not
eligible for `--from-task` adoption. A separate Code/Worktree source started with `--start-ref` can
be adopted after its pushed tip is reviewed; the original owner remains the landing target.
At dispatch, `--repair-source` checks the owner's desktop ref against origin. A mirror behind origin
fails with `repair_source_owner_remote_ahead`; a diverged mirror fails with
`repair_source_owner_diverged`. Use `--worktree --start-ref <remote-sha>` for the repair and the
reviewed `--from-task` adoption route below. If origin cannot be observed, dispatch uses the desktop
ref and records an `owner remote unobserved` warning.
Historical Failed status is preserved.

<a id="repairsource-failed-owner-recovery"></a>
**RepairSource succeeded; owner Failed.** Read the original owner's exact current pushed
full SHA from its origin ref. Commission or reuse an unsuperseded Clean Final/Full Review
whose `subjectTaskId` is the original Code/Worktree owner, with that owner's ref,
repository and full SHA. Then request owner self recovery:

```powershell
scripts/antiphon delegate land <owner-guid> --expected-source-sha <full-sha> --review-evidence-id <review-evidence-id> --recover-reviewed-source
scripts/antiphon delegate status <owner-guid>
```

The registered owner checkout must be clean, on its branch or detached when the live registration, HEAD and direct branch tip are the exact reviewed commit, the branch is free and no sequencer is active. Inspect the status receipt
for confirmed target publication; a queued request is not publication. The original owner's
Failed status, failure code, reason and completion time remain historical. A separate
`--start-ref` Code/Worktree source instead uses an owner Land with `--from-task <source-guid>`
and a Review whose `subjectTaskId` is that separate source. An actual `--repair-source`
task is ineligible for `--from-task` adoption.

<a id="delegate-start-ref"></a>
**Continuing a sibling's work (CARD-0613).** To start a delegate from a commit other than the
default base - continuing an interrupted stage, or picking up where another task's branch got to -
pass the base as a DISPATCH PARAMETER, never as `git checkout -B ...` prose in the goal:

For a fresh Worktree bound to a card, CARD-0442 automatically selects a clean, committed,
quiescent tip from that card's unlanded work in the same local Git repository. The create
response previews the selected task, branch and full SHA; dispatch checks again and cuts a
different task branch at the observed SHA. A pending sibling land holds dispatch when the
base is automatic or a symbolic ref such as master. A StartRef that is a full commit ID
in the repository's object format dispatches at once and keeps the ordinary warning for
an uncontained sibling. An inspection that stops at the inventory cap dispatches with
the incomplete-inspection warning. The same hold exception applies when a CARD-0644
continuation tip or a ref-only parent's `FrozenSourceSha` supplies that fixed commit ID.
Divergent eligible tips refuse creation with `worktree_base_ambiguous`. Choose one with `--base-task <id>`
or explicitly omit the history with `--fresh-worktree`. An invalid, dirty, active or unavailable
explicit source is refused. Inspect the create preview and the dispatch event for changes
between create and launch. Landing still uses the original destination and explicit `land`.

```
scripts/antiphon delegate create --role Code --worktree --start-ref <full-sha> --goal <work>
```

(For a long brief, write it to a file and pass `--goal-file <path>`.) The task still gets its own task branch, cut at that commit and reported as its
`WorktreeBranch` (see [Delegate branch names](#delegate-branch-names-card-1213)); the named
source branch is untouched and can stay checked out in its own worktree. `--start-ref` accepts a
branch, remote-tracking ref, commit tag or SHA the server's repository can already resolve locally,
or a full SHA origin has (fetched once at create under the repository lease)
- prefer a full SHA. It requires `--worktree` and is refused alongside `--shared`/`--read-only`,
`--on-agent`/`--agent`, `--repair-source` and `--source-landing`. It is distinct from `--repair-source`:
that one attributes work committed on ANOTHER task's branch and refuses `land`; `--start-ref` only
chooses where this task's own branch starts, sets no merge target, and changes nothing about
landing. Before relying on it, confirm the running build has it (`GET /api/version`) and that the
task detail shows both the requested ref and the recorded base - an older server silently ignores
an unknown optional JSON property.
After a Clean Final/Full Review of a `--start-ref` repair's pushed tip, `--from-task` can adopt that
branch into the original Code owner's source under the reviewed recovery contract above.

#### Delegate branch names (CARD-1213)

A Worktree delegate's directory is `card-task-<id>`, where `<id>` is the first eight hex digits of
the task id, and the task records its branch as `WorktreeBranch`. With `Delegation:CardBranchNames`
off, a new task branch is `feat/card-task-<id>`. With it on, a task bound to a card whose identifier
is `CARD-<n>` (1-8 ASCII digits) gets `feat/card-<n>-<stage>-<id>` when it has no runner, or when
its runner advertises `workspaceCardBranchV1` both in its registered descriptor and in a live
capability read. `<stage>` is the task's role in lower case (for example `testdesign` or `code`),
or `orch` for an orchestrator. With it on, the branch is still `feat/card-task-<id>` for an unbound
task, a card row that is missing or whose identifier is not `CARD-<n>`, an unknown role, a runner
whose descriptor or live read lacks that exact feature or whose descriptor cannot be read, and
a SourceLanding snapshot. A retried creation adopts the branch already registered for the task's
worktree, in either form. The `--start-ref` and retired-follow-up tests pin `feat/card-task-<id>`
with the setting off only, so read the name from the task's `WorktreeBranch` rather than
rebuilding it from the task id.

#### Landing a `--start-ref` repair (CARD-0675)

A task dispatched with `--repair-source` can never be that source: `--from-task` is refused `adopt_source_invalid` while `RepairSourceTaskId` is set, and the accepted route is a fresh Code worktree started with `--start-ref` and no `--repair-source` that records at least one commit.

Review the repair's pushed tip with the **repair task** named as `subjectTaskId` in the Review
brief. Use a Final round with full ordinary scope; Interim evidence cannot approve adoption. Take
`review-evidence=<id>` from the Review completion header or `scripts/antiphon delegate status <review>`.
Then run:

```
scripts/antiphon delegate land <owner> --from-task <repair> --expected-source-sha <S> --review-evidence-id <id>
scripts/antiphon delegate status <owner>
```

The owner must be Succeeded, Blocked or Failed, never Canceled. The repair must be settled and
not itself landing. Its recorded base must equal or descend from the owner's current remote or
local tip. The owner's desktop worktree must exist and be clean, on its branch or detached when the live registration, HEAD and direct branch tip are the exact reviewed commit, the branch is free and no sequencer is active.
`status <owner>` shows `Recovery: AdoptReviewedSource` and then `Recovery receipt:` with owner
patch containment; uncontained owner commit IDs are printed when present.

| Refusal | Action |
|---|---|
| `adopt_source_lineage` | Cut a new repair at the owner tip and Review it. |
| `source_dirty`, `source_branch_mismatch` | Inspect the owner's registered checkout, branch, index and working files. Preserve real edits; resolve the cause before a new request. |
| `review_evidence_subject_mismatch`, `review_verification_scope_ineligible` | Review the repair itself in a Final/Full round. |
| `adopt_source_remote_changed`, `adopt_source_push_rejected` | Inspect the owner remote tip and request a fresh reviewed adoption. |
| `source_remote_diverged` | Plain land refused the diverged mirror; use `--from-task` as above. |

A fresh explicitly reviewed recovery can finish a prior half-reset only when the prior request's
durable adoption intent and L/S pins identify the same owner, worktree, repository, source and
remote endpoint. The index and actual tracked bytes must still equal the pinned old tip, with no
untracked non-ignored files or unsupported checkout transforms. Unrelated ignored residue
(`.antiphon/inbox`, `bin-*/`, `obj/`) is permitted. An ignored path is refused as `source_dirty`
if it matches a path the reviewed tip S tracks, is an ignored file or symlink at a parent of an
S-tracked path, or lies below an S-tracked file. An ignored independent nested Git repository
(listed by Git as `dir/`) is admitted only with a real, non-reparse `.git` directory,
positive outer ignore evidence, no outer tracked content and no reviewed-path collision.
File-based administrative pointers and unknown evidence still fail closed as
`recovery_checkout_unproven`. Publication cleanup and retirement preserve directories
with their own `.git` entry, even beneath disposable ignored output names: the owner tree,
registration and branch remain with `ignored_content_preserved`. A repository discovered
after unregistering is preserved in the recorded set-aside tree; later resumes preserve it
there too. No private Git command executes. This strict proof is implemented by
[`LandingGit.InspectRecoveryCheckoutAsync`](../server/Infrastructure/Git/LandingGit.cs), with
residue and obstruction coverage in
[`AgentTaskLandHalfResetTests`](../tests/Antiphon.Server.LandCleanup.Tests/Application/AgentTaskLandHalfResetTests.cs)
and [`LandRecoveryCheckoutTests`](../tests/Antiphon.Server.Git.Tests/Infrastructure/LandRecoveryCheckoutTests.cs).
An unknown proof remains
`source_dirty` with `recovery_checkout_unproven`; do not reset the owner tree based only on HEAD.
The repair never runs for ordinary land or cleanup-only requests. The request's
`RecoveryWitnessRequestId` records the prior intent that authorized a successful repair.

A delegate that nonetheless ends up off its own branch is no longer settled as a false failure.
Antiphon reads the registered checkout's actual HEAD and accepts a task-scoped claim line
(`[antiphon-progress:<full-guid> commit=<full-sha>]`, on its own unquoted line) reachable from it,
or a task branch reset into a divergent lineage, as `PrimaryAlternate` progress. That prevents the
wrong verdict and NOTHING else: the branch is left for review, nothing merges back, and the
completion note says `progress=primary-alternate`. Integrating that work is still an explicit,
human-ordered step.

**Post-land server activation check (CARD-0495).** A land confirms publication, not
server activation. Before relying on newly landed server behavior, record the landing
receipt's verified commit, confirm the canonical checkout contains it, and check the
running API's `GET /api/version`. A client that expects `land-v2` POSTs only
`/api/agent-tasks/{id}/land/v2` and refuses (exit 1, zero land POSTs) when the
marker is absent; it never falls back to `/land`. If the build does not demonstrably
include the required change, and the landed commit is the rc tip those hosts run,
restart onto that tip with it as `-ExpectedServerSha`, then confirm the reported SHA
and a direct capability/feature probe. A master-only land is not that restart. Do not treat `/health`, a runner SHA, a pushed branch, or
a succeeded delegate as activation evidence. Use the landing receipt's post-rebase
identity, not an assumption that the Code worktree SHA survived landing unchanged.
On every terminal card move or close, including UI/API moves and tracker closes that
bypass the card command, perform this activation check as an operator step. A successful
card move and task settlement do not verify deployment. AppHost and server2 run the current `rc/YYYY-MM-DD` rc tip, never master. A
master-only land is not a restart. When a restart is due, compare the running
`GET /api/version` SHA with that rc tip, and probe the changed feature. See
[release gates](release-gates.md). For runner or
fake-gateway changes, run `scripts/antiphon check-daemon-build` from that
checkout, restart or redeploy only the affected service when indicated, and recheck
its reported build. A remote worktree's own HEAD is not a deployment target.
An already-running descendant build is sufficient when local ancestry can be
established and the required feature/capability is present; unknown/unrelated build
history cannot establish activation. Record desired and observed full SHAs in the
deployment report. After out-of-band publication, update the canonical checkout
using the existing runbook before choosing the intended deployment HEAD. Executable
procedure: [apphost-runbook.md](apphost-runbook.md). A new enum member (a role, a workspace mode) is a
server capability exactly like `land-v2`: the script accepting it proves nothing about the served
build.

After a restart, a phone-home runner still ineligible after `Alarms:RunnerGraceSeconds`
raises a `RunnerUnavailable` attention row and queues notes to its callers; no separate
session-scoped watch loop is re-armed.

**Also automatic: what a stage run found.** A land op writes its own `StageOutcome` rows with no
orchestrator action (§5). A Review/Test/Merge/Deploy delegate — or any dispatch given `--stage`
(§3) — is asked to end its report with a one-line `[antiphon-finding:<id> found|clean]` self-report
instead; trusting that line is the same rule as trusting the report itself, and overriding it
(`scripts/antiphon delegate finding …`) is rare enough that it should feel like an exception, not a habit.

Since CARD-0247, a `PreToolUse` hook in this repo nudges at the third consecutive cold source read
(it never blocks; `ANTIPHON_ORCHESTRATOR=0` silences it for a hacking session) - the hook is the
backstop at the third read; the rule is the bundle's - and a server sweep records each run as an
`OrchestratorInvestigation` Warning on the attention feed. A row there is not a fault to fix in
the code - it is a habit to fix in the next brief.

---

## Orchestrator deny hook on Linux (CARD-1225)

`DelegationWorktreeService.ArmDenyHookAsync` writes the PreToolUse deny hook into the
orchestrator's own worktree (`.claude/settings.local.json`). The hook matches
`Edit|Write|MultiEdit|NotebookEdit`, writes the "delegate this" line to stderr, and exits 2.
Claude feeds that stderr back to the model. An existing settings file is still left alone,
and the file stays on the git exclude list. When the hook is armed does not change.

Windows placement keeps Windows PowerShell 5.1: `powershell -NoProfile -Command` with that
same script. That command text is unchanged. `powershell.exe` is the Windows interpreter
because it is always present and can be started from cmd or sh.

Linux placement is the runner OS recorded on the task (`ObservedPlatform` `linux`). When no
OS was observed, `RequiredPlatform.Linux` is still a Linux placement, because that task
cannot be admitted on Windows. Any other unobserved requirement, including `Any`, keeps the
Windows command. A Linux placement writes the same script with `pwsh -NoProfile -Command`.
The Linux runner image installs `pwsh` and does not install `powershell`, so the old command
was not a deny hook there. `pwsh` is the interpreter; the exit code and the stderr sentence
stay the same.

---

## 1. The cycle (CARD-0146)

A pipeline stage IS an `AgentTaskRole` — `Investigate`, `Plan`, `TestDesign`, `Code`, `Mutation`, `Review`
(`AgentTaskRoles.IsStage`). Every stage-role report closes with a fixed
`--- next stage ---` block (`next:` / `handoff:` / `artifact:`, D2 in the plan) instead of prose;
settlement parses it onto `AgentTask.NextStage` / `NextHandoff` and the completion header carries
`next=<token>`. The orchestrator reads that bit and dispatches the named stage — it does not
re-derive "what happens now" from the report body:

```
pick a card
  ▼
Investigate  ── skipped when the root cause is already diagnosed
  │ next: plan | investigate (unconfirmed) | decide (several live hypotheses) | none
  ▼
Plan  ── never skipped
  │ next: test-design (hard/medium default) | code (easy — the ## Verification design
  │        section is required IN the plan doc when this stage folds) | decide | investigate
  ▼
TestDesign  ── separate dispatch for hard/medium; folded into the Plan dispatch for easy (D4)
  │ next: code | plan (design as written can't be verified) | decide
  ▼
Code  -- ordinary V/R, commit/push, PCs pending (including zero PCs)
  | next: review | code (ordinary work remains) | decide
  v
Review -- separate ordinary read-only gate at every complexity
  | next: land | code (defects) | decide
  v
record companion -> land <original-code-task> -> confirmed O/L -> required deploy
  | original may close Done with verification pending
  v
Mutation -- fresh SourceLanding Worktree on companion; every PC/variant and discovery
  | next: none (clean) | decide (completed finding); incomplete is failed/blocked
  v
explicit companion disposition and guarded CleanupVerification
```

`next: land` names the original Code landing owner for `land` — see §5 and CARD-0478 below. Mutation findings using `next: decide` first get explicit triage, not an automatic human question. `next: decide` means the artifact already exists
under stated defaults; take the `## Decisions` section straight to `AskUserQuestion`, the task is
**done**, not blocked. A stage report with no block still settles — `next=unmarked` — and the fix
is to send it back to the *same* delegate (§0's ladder), never to read the diff instead.
`Debug`/`Test`/`Coverage`/`Docs`/`Commit`/`Deploy`/`Merge`/`Custom` are **helpers**, dispatched
*inside* a stage (a `Debug` for a red test during Code, a `Docs` slice); they carry no stage
bundle and the block is optional for them (§2).

Landing (fetch, rebase, verify, fast-forward, push, worktree removal, branch deletion) is the
`land` operation's job, not a manual step — see §5. The rc-to-master merge commit is not this
operation; it is manual ([release gates](release-gates.md)): a `Merge`-role task started at the
target tip that pushes its merge as a fast-forward, see
[Merging the rc line into master](release-gates.md#merging-the-rc-line-into-master-merge-role). The fleet's stage glance — one line per card,
in-flight / queued / ready per stage, generalised across all six stage roles (CARD-0146 S4) — is
`/orchestrator?tab=pipeline`.

A Worktree task records the ref it was cut from. Precedence is repair SHA, then an explicit
requested ref, then the merge target, then the project's `BaseBranch` / `Git:DefaultBranch` /
`master` when that ref resolves to a commit, then `HEAD` with a warning naming the failed default
(CARD-0508 S1). CARD-0442 selects an eligible same-card unlanded tip ahead of the ordinary
default when no repair, StartRef or SourceLanding base is requested. Containment of a kept sibling is patch-aware (`git cherry`): a
rebase-landed branch is silent. The dispatcher holds while a sibling land is in flight when the
base is automatic or a symbolic ref, and warns when a divergent kept branch is simply not
landed. A full commit-id StartRef that matches the repository's object format dispatches
during that land. The uncontained sibling keeps the ordinary warning, and an inventory-cap inspection keeps the
incomplete-inspection warning. CARD-0540 snapshots full sibling
commit IDs and emits one warning per surviving observed tip: identical tips share a deterministic
representative, strict ancestors are covered by containing tips, and divergent tips remain separate.
Unknown tips or failed ancestry probes retain visibility. Any original eligible sibling's landing
hold takes precedence over this reduction. The warning names the representative's full observed SHA
and counts other covered branches; it confers no cleanup or publication authority. That warning is a durable
dispatch-base obligation (`AgentTaskLandNotifications.Kind = DispatchBase`, null `RequestId`)
captured with the successful claim; its absence from the parent session is a defect, not an
expected loss. The reduced identities, body and route freeze in the claim transaction; recovery
delivers those original obligations without regrouping moved refs. Historical intents are unchanged.
A sibling holds dispatch only while its current request is pending in Queued, Held or Running;
NeedsResolution emits the ordinary warning. An explicit StartRef that equals or descends from
the request's reviewed source SHA bypasses that sibling check even if a Merge helper later
rewrites the sibling's local tip.
Land a Plan with `scripts/antiphon delegate land <id>` when the plan should be published immediately;
a same-card Execute can continue its committed branch before that land. A `Landed`
line carrying `unlanded-sibling=` means a same-card branch is still stranded; land or drop it. Two 2026-08-10
cases (the CARD-0002 design doc and the CARD-0001 fix) sat unmerged for 9 hours before anyone
noticed. An inspection-unknown Warning names a branch whose containment could not be established.
Inspect that history and decide whether it needs integration; the warning alone does not prove omission.

**Dispatch hazard: a card with many kept sibling branches (CARD-1349).** The desktop dispatch
tick is one serial loop, and before it cuts a Worktree it walks every kept sibling branch of the
card (`EvaluateCardSiblingBaseAsync`: `merge-base`, `rev-list` and `cherry` per sibling, each
under the 5-minute `LandingGit` budget). On 2026-10-19 CARD-1311 had 64 such siblings and that
walk took 13–18 minutes per task; every later task in the tick stayed Queued meanwhile, including
rows whose runner mirror was already recorded, because the deduped "remote workspace preparation
is in flight" hold is not rewritten until the tick ends. Nothing was stuck on server2, the preps
themselves took 14–26 seconds, and a restart only restarts the walk. Until the walk is budgeted
or batched, bind release and rollout work to a fresh card rather than a long-lived card with many
landed-and-kept branches, and read a long `Queued` as "whose sibling walk is the tick inside"
before touching a runner ([remote-prep stall](investigations/2026-10-19-server2-remoteprep-stall.md)
on `feat/card-task-3f531f98`).

<a id="ui-suggestions"></a>
### UI changes: Storybook first, the operator chooses (CARD-0423)

Operator decision, 2026-12-25. A task that changes how something looks or where it sits ends with a suggestion, not a live
change: an entry in `client/src/stories/suggestions/entries` and a `useSuggestion` switch that is off in the app, showing
before and after on the real screen, at phone width when phones matter, and two to five versions when it is a matter of taste
([how to add one](storybook-guide.md#add-a-suggestion)). It stops there with `next: decide`, and its `handoff:` names the
story. No agent picks a version itself. The answer (**Use it**, **Change it** or **Keep today's**) is read from the saved answers
file (`suggestions.json` in `~/.antiphon/storybook-answers`) or from the operator's message, and is recorded on the card. A
second task makes the chosen version live and removes the switch and the other versions. Not needed for bug fixes that restore
what was meant, text changes, or changes the operator already described exactly. There is no new task role, column or label.

### Picking

Lowest `rank` first — the formula already prefers a card that **changes how everything else gets done** over one more feature.
Prefer a card whose plan already exists — but check properly, see below.

<a id="standing-pipeline-policy"></a>
### Standing pipeline policy: four per stage, six on server2, read limits first (CARD-0533)

**This is the orchestrator's default for working the Antiphon board.** It was the operator's
standing instruction on every overnight run from 2026-09-13/14 through 2026-09-18/19, updated by
the operator's 2026-10-01 ruling, and is recorded here so a fresh seat starts from it. The user's words in a
session override it for that session; nothing below needs restating to apply. The delivered copy
is the `orchestrator` bundle; this section carries the reasons.

For a commissioned architecture survey, delegate one area through Investigate with a named question and a time budget. File confirmed structural defects immediately under the standing pipeline policy. Route follow-up work through the ordinary queue.

1. **Each pipeline stage at up to four; at most six tasks on server2 across all stages.** These
   are the operator's defaults. Before dispatching, read the effective-settings route
   (CARD-0881): `GET /api/agent-tasks/pipeline?projectId=<id>` (or `?unscoped=true` for the null
   bucket). Its single `concurrencyScopes` entry carries the absolute and each stage's effective
   limit with its source (`default` is the imported seed; `global` and `project` are runtime
   overrides), the `open`/`parallel`/`queued` counts and the nonnegative `parallelRemaining` and
   `queuedRemaining` slots; `hosts` carries each host's `effectiveLimit`, `configured`, `declared`,
   `source` (`budget`, `config` or `runner`), `inFlight` and `remaining`; `runners` carries
   capacity, occupied seats, `dispatchEligible` and `acceptingNewWork`; `runnerDefaults` carries
   the global and per-kind runner defaults (there is no platform default). Use its limits:
   Antiphon's enforced limits are the ceiling, so use the lower effective stage cap: the lower of four and the enforced stage limit
   applies. Run Investigate, Plan, TestDesign, Code, Review and Mutation in parallel, each task in
   its own `--worktree`, never more tasks in one stage than its cap. Prefer server2
   (`--runner server2`) while it is eligible; shield the desktop/Windows machine by using it only
   when work absolutely requires it (a Windows-only test row, native ConPTY or desktop-only
   behaviour), scoped to that piece, as in CARD-0778 CP-3 and CARD-0801 W-1. A
   `PUT /api/hosts/server2/budget` with `{ "maxInFlight": <n>, "reason": "<why>" }` can
   hold new dispatch, but is an operator-only setting; the orchestrator does not write it on its
   own initiative. The orchestrator still keeps its six-task server2 default when no lower host
   budget is enforced. During a staged server2 rolling rollout, hold that target of 6 by
   dispatching to the accepting runner in [continuous dispatch](docker-stack.md#continuous-dispatch-during-rollout):
   `server2-temp` until `redeploy-old` exits 0 and smoke/Both has passed, then `server2` as
   `drain-temp` starts. Live operating settings: read the file at ANTIPHON_ORCHESTRATOR_INSTRUCTIONS
   (or GET /api/orchestrator-instructions) at session start, after compaction and when a
   settings-changed note arrives; it outranks the numbers in AGENTS.md.
2. **On every completion, dispatch the named next stage.** Read `next=` and `handoff:` off the
   completion header (§1, CARD-0146). `next=unmarked` goes back to the same delegate for the
   missing block (§0's ladder); it is never guessed from the diff.
3. **Land promptly.** Once a stage's work is confirmed — a Plan or investigation artifact, a
   reviewed Code branch — run `land` then (§5), not at the end of the night. Unlanded work is
   how the 9-hour strandings under "Is there a solid plan?" happened.
4. **Keep the Code stage at its depth cap.** The depth cap is four unless Antiphon enforces a
   lower stage limit. Count Code rows that are in flight, queued or `ready` (a settled Plan or
   TestDesign whose `next:` is code) on the pipeline snapshot. Below the cap, pull the next
   unstarted Backlog card with no open blocker — lowest `rank` first, as under Picking — and
   start it through Investigate/Plan toward Code. `investigateBacklog.items` leaves a card with an
   open blocker out; `investigateBacklog.blocked` counts those held cards and `blockedItems` lists
   up to five with their `blockedBy` identifiers (CARD-0100,
   `AgentTaskPipelineStatusTests.C100_investigate_backlog_omits_blocked_cards_and_lists_them_as_blocked`;
   rules in [agent-card-lifecycle.md](agent-card-lifecycle.md#blocked-by-another-card-card-0100)). At the cap, start no new Plan toward Code;
   Investigate, Plan and TestDesign for cards already in the pipe still run. This is CARD-0146
   D7's "planning should only stop if more than 1 card waiting to execute", with its pull side
   stated as well.
5. **Same source area as an in-flight Code task: defer, even with a free Code slot.** A Worktree
   task whose scope intersects a running one is warned, not held (CARD-0063, preserved detail
   below), so nothing stops multiple Code tasks editing the same file and conflicting at merge. When a
   card's plan names the same file or area as another card's in-flight Code task, hold its Code
   dispatch until that task lands, and say so on the card thread. CARD-0537's plan (2026-09-19)
   sequenced its first slice behind CARD-0535's Code task for exactly this reason; the deferral
   costs an hour, the conflict costs a Merge task and a second Review.
6. **File a card the moment a structural defect is found.** Investigate and Review turn up bugs
   outside their card's scope; each one gets its own Backlog card now (`scripts/antiphon card new`, with the
   evidence), never a note to batch later. A finding that lives only in a chat reply or a report
   body is gone at the next compaction.
7. **`--ignore-concurrency-limit` answers the absolute cap, never a same-stage collision.** A 409
   `concurrency_limit` carries `axis` (`absolute` or `role`) and the `open` occupants with their
   roles; the absolute axis wins the report when both caps are exceeded, so read the list, not
   only the axis. `axis: role`, or any listed occupant in the role you are dispatching: defer —
   that is rule 1, and the flag would lift the per-role cap along with the absolute one.
   `axis: absolute` with no occupant in that role: re-send with `--ignore-concurrency-limit`,
   because rule 1 is the standing request for cross-stage parallelism. CARD-0505 adds
   `population` and `canOverride`: the flag is legal only when `population` is `open` and
   `canOverride` is true. A queued population, `canOverride` false, or a same-stage collision
   never justifies it. Read `GET /api/agent-tasks/pipeline?projectId=` (or `?unscoped=true` for
   the null bucket) and `scripts/antiphon dispatch-concurrency` for the effective mode, sources,
   revisions, and open/parallel/queued counts. The shipped role defaults stay Code 2, Review 2,
   and other stages 1; the operator's four-per-stage and six-on-server2 instruction still bounds
   commissioning. An API ceiling is not permission to spend up to it.

Create-time per-project and per-role gates run before host admission (CARD-0654). Passing
those gates can still leave a task Queued when its assigned host is at its dispatch budget.
The pipeline's `hosts` summary shows each host's current count and effective limit;
`inFlightAgainstCap` counts local work only. Runner seats and the local budget are separate.
Raising a host budget releases eligible held work on the next dispatch tick. This round keeps
the existing explicit/default/local placement order; local overflow from a full default runner
is a follow-on placement policy.

### Keep-six in-flight reminder (CARD-1320)

The in-flight target is a server setting, one row per standing orchestrator, default off.
`GET /api/orchestrators/keep-six` lists it, and section 9 of the orchestrator instructions
renders a row only when that row is enabled or held. A reminder names the shortfall. Dispatch
up to that shortfall under the same pipeline rules, or declare a hold with
`scripts/antiphon keep-six` (`scripts\antiphon.cmd keep-six` on Windows). The server does not dispatch.

A Claude orchestrator also arms a native notification hook on SessionStart and Stop. An overdue Session report can wake the caller after ten minutes. Read each named report with `scripts/antiphon delegate status <id>` using the caller’s credential. The job queues the first reminder. An idle caller can receive a native repeat when that same reminder has been withheld for delivery and 15 minutes have elapsed since its last enqueue or repeat. Acknowledgement, a hold or a refill to target retires the outstanding reminder. The attention feed groups overdue unread reports by caller.

<a id="standing-operating-rules"></a>
### Standing operating rules (operator, 2026-10-22; CARD-1469)

The operator's standing rules for every orchestrator seat, in full. The `orchestrator` bundle, AGENTS.md and the antiphon-orchestrator and antiphon-delegate skills point here. The generated instructions file owns the live caps, host budgets, pins and keep-six target.

1. **Failures get a Debug task.** A failed dispatch, launch or infrastructure failure (`[task ... failed]` with a launch or save error, `Agent process did not become ready`, `Process exited`, `Dispatch failed before a session existed`) gets a Debug delegate immediately, briefed with the exact error text, times, task ids and what else was in flight; one retry is allowed as first aid so the in-flight target holds, but a retry is never the whole response. Search the board before filing the fix card; when the operator asks for Codex Astra debug tasks, dispatch them with `--kind Codex --level Frontier` and raise the Debug role cap through `scripts/antiphon dispatch-concurrency set` with the operator's words as the reason.
2. **Keep the in-flight target on the landing host.** The target counts tasks running on server2 that land onto master (section 9 of the generated instructions carries the live number; the operator said 7 on 2026-10-22), and desktop-only Windows work such as qualification monitors or CP-6 style runs is extra. Refill to the target after every completion; when the project cap is lower, raise it through `scripts/antiphon dispatch-concurrency set` with the operator's words as the reason rather than exceeding it with `--ignore-concurrency-limit`.
3. **An Interim Review cannot approve a land.** When the plan's closed checkpoint list holds a row that cannot finish on the loaded host, have the Code owner amend the plan first, descoping the row with the reason and the minimal-testing rule below and recording inherited reds as documented non-receipt rows, so that scope Full is reachable before the Final Review is commissioned.
4. **Review verdict policy, no whack-a-mole.** Apply the blocker criteria in rule 8 when reporting `found`. When a Review reports examples of one bypass class, the fix changes the design (default-deny, one canonical pipeline or normaliser, a table with a witness per row), and the next round checks that the class is closed with one witness, never more examples of a closed class. Rounds are capped at three under [Review rounds](#review-rounds); after round 1 a Review reports no new attack classes.
5. **Verify the card binding.** Read the card title before binding a task to a card identifier (a task was once bound to the wrong card from memory); when no card fits, file the card first.
6. **Do not Reply to a complete report that is Blocked only by runner sync.** When a complete report has settled and only desktop sync is pending, it needs no Reply, even when an older settlement's warning asks for one (CARD-1082, CARD-1472). Review and `land` use the pushed branch, and the settlement sync sweep clears the block. Since CARD-1802 lease contention (`runner_sync_lease_busy`) never Blocks a correlated complete report: with Delegation:RunnerSyncDebtOnSettlement on (the default) it settles Succeeded or Failed with a sync-debt row, and the sweep fetches the pushed objects and fast-forwards the desktop (`syncDebt` on task detail goes Ready). With sync debt enabled, a correlated complete report can settle with Pending debt on admission expiry only when the server sees a full tip on the task's own ref that differs from the baseline. The tip must descend from the baseline or await fetch because the repository lease is busy. A Succeeded or Failed settlement with that debt needs no Reply. For a `done` report, check whether admission was still busy. At expiry, a missing, unchanged or unreadable ref leaves an otherwise successful task Blocked on `workspace_admission_busy` without debt. If admission is still busy at expiry, a marked runner Review with an evidence block repairing an active unbound Delegate finding also stays Blocked without debt. Wait for workspace admission to clear, then Reply for a fresh full completion report. Binding that repair, including from stored evidence, requires a successful inspection of a clean mirror at the confirmed reviewed SHA. If desktop sync succeeds despite a refused inspection, the Review can settle with `next=decide` and the finding stays unbound. Lease contention alone never leaves Pending evidence of a correlated complete report without a debt row (CARD-1802). Bind-refusal recovery has no correlated report, so its lease-contention result stays Blocked on runner_sync_lease_busy with no debt row, and its handoff asks for the correlated completion report that settles it (CARD-1805). A complete report can stay Blocked after an admission refusal (`workspace_admission_busy`), a refused sync (dirty, diverged, rewound, identity) or a progress read that could not verify the pushed work (`runner_sync_progress_unverified`, `baseline_lineage_broken`, `primary_log_unavailable`). A Reply reopens the task as a new model turn. Since CARD-1472, a token-only answer preserves the retained report and supplies no fresh evidence (original incident in Debug fc28850a, [docs/investigations/2026-10-22-report-contract-and-first-prompt-noise.md](investigations/2026-10-22-report-contract-and-first-prompt-noise.md)). Follow a repair handoff after clearing its blocker. If the report is genuinely missing, ask for the full report with its closing token, never just "stop".
7. **Master lands are not activation.** AppHost and server2 run the rc tip, so a land never needs a restart by itself; restart only when the rc tip changed (the post-land server activation check in section 0).
8. **Land quicker, test less (operator, 2026-11-30).** The operator's words: "I think we should work towards a point where we merge very quickly to master, minimal test runs during code generation. Just build and run any new test direct classes affected, then merge and rely on rc style runs to run wider tests with multiple changes in each run and fix things immediately as we find them (similarly quickly onto master) and let them get re run onto next master rc". Apply this scope when writing briefs, checkpoint manifests and handoffs. It supersedes older per-task and Merge test selections.
   - **Code, Debug and Custom** build, then run only the new or changed test classes that directly cover the change: red before the fix, green after. Commit the failing witness before the fix, push and report. Do not run guard batches, plan or class-selection guards, migration-history rows (when a migration was added, run that one migration class), timing or registry rows, neighbouring classes, derived-index checks, mutants or broad rosters.
   - **Review** reads the diff and runs at most the new direct class. Report only blockers involving data loss, integrity, availability or secrets. A Review that finds nothing new hands off to land once required evidence is complete and existing blockers are closed.
   - **Merge** checks the land graph, runs `scripts/antiphon evidence-diff` and compiles the final tree once. In the Antiphon repository run the [three source scans](#merge-verification-is-short-2026-11-18) once per final batch SHA, even for a documentation-only or conflict-free batch (CARD-2190). Otherwise run only classes covering hand-resolved conflicts. Never re-run slice evidence. A failure that reproduces on the attempt's pinned master SHA never blocks the Merge. One Merge may batch several ready branches. The cap is one Merge per project.
   - **rc** runs do the wider testing, many changes per run. Cut rc often from master; qualification runs the changed areas, failed-first. Fix a failure found there at once with a Debug task branched from master, land it through this same quick path, and let the next rc cut re-run it.
9. **rc ports.** Bug and test fixes for code already on the rc line go to master and to the rc line (a reviewed cherry-pick that makes a new rc tip); feature work is master-only. Check that the rc carries the prerequisite chain before porting (CARD-0856 found the rc lacked 27 CARD-1427/1428/1432 commits). Startup-path picks also require the exact-candidate native probe before publication and the post-push restore rehearsal in [Startup-path rc picks](release-gates.md#startup-path-rc-picks); use the [forward recovery](apphost-runbook.md#failed-startup-path-pick) if activation fails.

10. **Test performance (operator, 2026-10-23).** Apply [test performance standards](test-performance-standards.md). Dispatch a Debug task, with exact selection, source/host/run identity and timing evidence, for any row, batch, selection or run expected or observed over 30 minutes; a retry alone is insufficient. Routine speedups and preflights need no further permission. After establishing ownership and retaining evidence, an orchestrator may stop an abandoned/uncreditable qualification through its supported stop path and join cleanup without asking; this grants no authority to kill another session or bypass custody. A clearly stale idle session (older than 24 hours, no Working turn, no live Blocked question awaiting an answer in that window, no unpublished work) is the separate `--kill-sessions` grant in [operational autonomy](#orchestrator-operational-autonomy-restart-rollout); a younger, dirty, or mid-turn session still needs the operator. Before the next full rc run, require instrumentation ready to record per-test time, exact batch membership and phase attribution (CARD-1514). Destructive/one-way/secret/publish/promote/tag actions retain their existing authorization requirements.
<a id="land-graph-refresh"></a>
11. **Land-graph digest mismatch: inherited warns, and the batch's own records refresh and never ask (operator, 2026-11-07; CARD-1753).** When a Merge or Review's base already carries a `LandVerificationBuildGraph` manifest/digest mismatch against the candidate — the mismatch predates the batch's own change — report it as a loud warning and continue past it; it is not a blocker and it is not a silent refresh. When `land-graph-audit --check` fails solely because the landing batch itself changed a selected build-definition record, the selected digest or count, or a target pin, run `scripts/antiphon land-graph-land-refresh --base <batch-base>` (`scripts\antiphon.cmd` on Windows) before `scripts/antiphon delegate land`. That command refreshes once, commits only the land-graph files, re-runs `--check` to exit 0, and never asks. Notify in the land report with the old and new digest, count, pins and changed records, and post a card note; a failed note is not a question and not a land block. A bare `-Update` outside that land path stays forbidden. Still hard-refuse, with no wait: a property or construct the audit rejects (for example `_PtyHostArtifactsArguments`), a malformed manifest, a refresh that would change records outside the batch's own changed files, and a `-Check` that still fails after the refresh. The runtime `LandVerificationPolicy` docs-only build skip and the unrecognized-build-graph build fallback above are unchanged by this rule, which governs only how Merge/Review report an inherited mismatch, not what the server decides at land time. The land-graph digest, the nightly `policyHash` (`tests/test-execution-policy.json`) and the live-lane protected-input pin (`LiveLaneInputDigest.Pinned`, printed by `scripts/antiphon live-lane-input-digest`; `--check` compares it) are three separate identities; the "unchanged policy hash / input digest" requirement applies only to batches that must not touch policy, and a policy-registry edit legitimately moves them, with that edit's own slice updating its pins. See `docs/investigations/2026-11-05-investigate-land-graph-gate-value.md` on its branch: one demonstrated approval catch this week (two changed target pins) against eleven unrelated Merge batches that repeated one inherited mismatch.
12. **Old finished-work deletion is OK without asking (operator, 2026-11-20).** Build outputs (`bin-*`, `obj`, `publish`), temp trees such as `/tmp` task mirrors and `c487-probe-*` leftovers, and old logs and caches may be deleted when the owner task has finished, the files are about 24 to 48 hours old, and no live holder has them open.
    Delete only by exact literal path: `Remove-Item -LiteralPath` in a loop that re-verifies each path (expected parent, exact leaf pattern, the directory is not a link, `GetFullPath` equals the string, and the path is not held open). Run that loop through a Custom delegate on the owning host, with explicit authority, a list regenerated fresh, and a report of counts and bytes freed.
    Never `rm` a variable or a glob, never `rm -rf` a computed parent (the safety watchdog stops it), and never delete live worktrees or sessions, `.git` of a live repo, databases, Docker volumes, `/state`, secrets or credentials, anything younger than the threshold, or anything with no identified owner. Worked examples: [server2 /tmp growth](investigations/2026-11-19-server2-tmp-growth.md), [server2 housekeeping census](investigations/2026-11-19-server2-housekeeping-census.md).
13. **Fast-track lane (operator, 2026-11-20).** `[fast]` in a task title is a request; the classifier decides; a mislabelled `[fast]` is demoted to NORMAL and noted. Full rules: [Fast-track lane](#fast-track-lane-operator-2026-11-20).
14. **KEEP IT SIMPLE (operator, 2026-12-17, CARD-2590).** Check an invariant once at the trust boundary, when admitting a path before the first write or delete. Under [sole ownership](project-context.md#threat-model-operator-decision-2026-11-29), outside writes are **UNSUPPORTED**. Document that risk instead of repeating checks before and after an operation or paying for git calls, process starts or hashes on every write.
    - **Plan** must name a writer outside the run that the threat model covers to justify a repeat. Otherwise flag unnecessary complexity, drop the repeat and document the race under Known issues.
    - **TestDesign** flags such a repeat as complexity. Never inventory it as a guard or assign it a PC-n.
    - **Code** implements the single check. Add no unplanned recheck. Removing a redundant check is a valid slice.
    - **Review** flags redundant checks in the diff as complexity. Never request or block on a recheck for an outside writer to an owned location (NOTE at most).

<a id="fast-track-lane-operator-2026-11-20"></a>
#### Fast-track lane (operator 2026-11-20)

Orchestrator rules, usable today with no server change. Before dispatch, classify the branch by hand (I-1). Approved defaults are D-1..D-9 and O-1..O-8 of the fast-track lane plan at 52b66df5ed0193104514d8a27fb5604ded06c96e. **FT-2** and **FT-5** stay convention until those slices land. FT-2 makes a docs-only land trust a current committed target manifest and skip the build; until it lands, a FAST-DOC or FAST-DOC-CONTRACT land still builds. FT-5 regenerates `tests/derived-impact-index.json` inside the land: after an index-only conflict, and (CARD-2706) after a clean rebase whose landed change adds, deletes or retypes a path or edits a builder input (C# under `src/`, `server/` or `tests/`, `tests/impacted-classes.json`, the OS-gated list, or the index). A direct push still needs the wave regeneration (I-5). `scripts/antiphon delegate create --fast` does not exist until FT-6. Today the request is the title bracket, and the same request is the card label `fast`.

**Marker.** `[fast]` at the start of a task title is a request. The classifier decides the lane from the changed paths. A mislabelled `[fast]` whose computed lane is NORMAL is demoted to the normal pipeline and the demotion is written on the card revision. Review stays on for a demotion. That demotion is the escape hatch.

**Worst path wins.** Each path gets one class. The change takes the most expensive class: NORMAL, then FAST-TEST, then FAST-DOC-CONTRACT, then FAST-DOC. Any one NORMAL path makes the whole change NORMAL. Admit status `A/M/D/R` on regular `100644` files only. Classify a rename on both names. Mode changes, symlinks, gitlinks and executable bits are NORMAL.

**Audit.** Record the lane and the class on the card revision when the lane is chosen and when a request is demoted.

**Cap (O-5).** At most 8 fast lands between post-land early-warning runs. Any red on master from a fast land stops further fast lands until that Debug lands.

Patterns below are ordinal and case-sensitive. The first match wins for a path. Copied from the plan's eligibility table.

**NORMAL (never fast). Any one of these makes the change NORMAL.**

| Glob / condition | Safety reason |
|---|---|
| any status other than `A/M/D/R`, any mode other than `100644`/`000000` per side | type, exec-bit, symlink and gitlink changes alter build or runtime (`LandVerificationPolicy.cs:53-59`) |
| `server/**`, `src/**`, `client/**`, `tools/**` | product and tool code |
| `scripts/**` (includes `scripts/lib/**` nightly, `scripts/regenerate-derived-impact-index/**`) | scripts run on the landing, nightly, rc and deploy paths, and some carry pins |
| `docker/**`, `deploy/**`, `**/Dockerfile*`, `docker-compose*.yml` | images and stack |
| `**/*.csproj`, `**/*.*proj`, `**/*.props`, `**/*.targets`, `**/*.sln*`, `**/*.rsp`, `**/Directory.Build.*`, `global.json`, `nuget.config`, `**/packages.lock.json`, `**/*.globalconfig`, `.editorconfig` | the build graph (`LandVerificationBuildGraph.Includes`), plus analyzer config |
| `**/Migrations/**`, `**/AppDbContext.cs`, `**/*Model.cs` | migrations (Merge migrations row) |
| `tests/Shared/**`, `tests/**/TestHelpers/**`, any `tests/**` file named in another project's `<Compile Include>` | shared and linked test infrastructure (CARD-1996; change-impact D-7) |
| `tests/test-execution-policy.json`, `tests/linux-test-roster.json`, `tests/Antiphon.Tests/slow-tests-allowlist.txt`, `tests/**/*.json` other than the generated index | policy, roster and pin inputs (Merge verification guard union) |
| `tests/Shared/TestClassificationGuardTests.cs`, `tests/Antiphon.Tests/TestHelpers/TestLaneCategoryGuardTests.cs`, `tests/Shared/NativeLinuxPolicyWitness.cs`, `tests/Antiphon.Tests/Scripts/NativeLinuxPolicyWitnessMutationTests.cs` | classification and selector guards ([Merge verification is short](#merge-verification-is-short-2026-11-18)) |
| `tests/Antiphon.E2E/**` | boots real Program and needs Chromium, which server2 lacks; its narrow row cannot run on the fast lane's host |
| `tests/**` non-`.cs` files (fixtures, data) | fixtures can be read by scripts or product code; no reader census exists yet |
| `.claude/**`, `server/Bundles/**`, `AGENTS.md`, `CLAUDE.md` | agent instructions served at runtime and pinned by bundle tests; also outside the land docs skip (`DocumentationPath`) |
| `docs/cards/**` | generated from the board (CARD-0004); a hand edit is wrong in any lane |
| `docs/**` non-`.md` (for example `docs/investigations/evidence/card-0462/Reproduce.csproj`, `docs/schemas/**`) | build-graph files and test-read data under `docs/` (G7) |
| `.gitattributes`, `.gitignore`, `antiphon.areas.json`, `.github/**`, `**/appsettings*.json` | repository, scope or runtime configuration |
| any path matching a secret-handling name: `**/*secret*`, `**/*credential*`, `**/*.pem`, `**/*.key`, `**/*.pfx` | secrets custody (`docs/agent-credentials.md`); never fast, even in docs |
| any path no rule below names | default-deny (the change-impact "Unowned" rule, mapped to NORMAL) |

**FAST-TEST.** `tests/<Project>/**/*.cs`, where `<Project>` is a test project other than `Antiphon.E2E`, and the path is not in the NORMAL table. `tests/derived-impact-index.json` is generated. On its own it does not make a change NORMAL. Until FT-5 it counts as FAST-TEST.

**FAST-DOC-CONTRACT.** `README.md`, or a `docs/**/*.md` path the reader lookup says is read. Read means a path edge in `tests/derived-impact-index.json`, an entry in `cappedPaths`, or a path under `docs/superpowers/plans/**`, `docs/investigations/**`, or `docs/superpowers/mutations/**`. A capped path (`orchestration-loop.md`, `ops-http.md`, `agent-card-lifecycle.md`, `README.md`, and any other `cappedPaths` entry) runs the index's first 25 reader classes. The owed rest waits for the post-land early warning and the rc run (D-9, O-2).

**FAST-DOC.** `docs/reviews/**/*.md`, `docs/superpowers/reviews/**/*.md`, and any `docs/**/*.md` with no reader under the FAST-DOC-CONTRACT rule.

**Not fast:** `AGENTS.md`, `CLAUDE.md`, `.claude/**`, `scripts/**`, policy and pin files, product and tool code (`server/**`, `src/**`, `client/**`, `tools/**`), a pin or manifest reseal, and any path no rule names.

**Interim procedure (I-1..I-8), until FT-2 and FT-5 are mechanical.**

1. **I-1.** Classify with `git diff --name-only origin/master...<branch>` against the tables above before dispatch. Any NORMAL path means the normal pipeline. Write the lane in the brief and put `[fast]` in the title only when the lane is fast. Record the lane and class on the card revision.
2. **I-2. FAST-DOC.** Docs task, no checkpoint rows and no Code build. Automated check only: `scripts/antiphon evidence-diff --base <base>`, `git merge-tree --write-tree origin/master HEAD`, and `checkpoint import --plan` when a `### Checkpoints` table changed. No Opus Review and no Review task. Report `next: land`. Plain `land`. The land still builds until FT-2.
3. **I-3. FAST-DOC-CONTRACT.** Same as I-2, plus one row: the reader classes from `scripts/antiphon impacted-classes --range <base>..<tip>` (one build of `tests/Antiphon.Tests`). A capped path runs its first 25 classes and defers the rest (D-9).
4. **I-4. FAST-TEST.** Code builds the touched test project and runs the touched classes (standing rule 8: one red witness plus one narrow green). Do not run `scripts/antiphon regenerate-derived-impact-index`, do not commit `tests/derived-impact-index.json`, and do not run the guard batch or DerivedImpactIndexTests. Review is a short Sonnet diff-only review, 15 minutes, no checkpoint rerun, aimed at whether the test can fail. Repairs of existing failing tests follow the fixture-only precedent and have no Review. The land build stays (D-6).
5. **I-5.** Server lands regenerate the index themselves (CARD-2706). When a direct push leaves it stale (the rc cut's first check or DerivedImpactIndexTests names it), one small Code task runs the regenerator and DerivedImpactIndexTests and lands the index alone. That one regeneration replaces one replay per branch. Until it lands, DerivedImpactIndexTests is red on master: declare it inherited in Merge and rc briefs.
6. **I-6.** A branch that already committed the index and now conflicts joins a Merge batch with its peers. The batch regenerates once. It does not get a per-branch replay.
7. **I-7.** At most 8 fast lands between post-land early-warning runs (O-5). Any red on master from a fast land stops fast lands until its Debug lands.
8. **I-8.** Never fast: every NORMAL row above, including `AGENTS.md`, `CLAUDE.md`, `.claude/**`, `scripts/**`, policy, product code, and a pin or manifest reseal.

<a id="merge-verification-is-short-2026-11-18"></a>
#### Merge verification is short (2026-11-18)

Follow [standing rule 8](#standing-operating-rules) for every writable Antiphon Merge, including manual and resolver tasks. Finish integration and graph refreshes, regenerate the derived impact index as [documented below](#merge-process-card-1783) and commit any index change. Pin the full final HEAD. Before publication run the following once from the checkout root, even with no conflicts or only documentation changes. Use `scripts\antiphon.cmd` on Windows.

```sh
scripts/antiphon qualification-invariant-preflight --merge --expected-source-sha "$(git rev-parse HEAD)"
```

The command owns the build slots and waits for strict checkpoints with analyzers. Count its two sequential incremental project builds separately. Use them for final compilation where they cover the batch. If the batch needs a solution build, run it once first and reuse the warm outputs. A solution build alone supplies no checkpoint stamp. Report incremental build time separately from test time.

* Require exactly two `TestLaneCategoryGuardTests` and one `PlanCheckpointClassSelectionGuardTests` case (`Plan_checkpoint_rows_select_declared_test_classes_or_are_retired`, CARD-2691) in `tests/Antiphon.Tests` (`CP-invariants-merge-main`, floor 3), plus one `TestFixtureCleanupGuardTests` and three `DerivedImpactIndexInvariantTests` cases in `tests/Antiphon.Tests.Invariants` (`CP-invariants-merge-cleanup`, floor 4). Compare compiled discovery with the [six named methods](superpowers/plans/2026-12-22-card-2190-merge-invariant-preflight-plan.md#proves-it-works-now) plus that plan-row guard, which catches a plan-only land naming a class master lacks. The main row's filter names its three methods, so the rest of the guard class stays out. Apply the [strict receipt procedure](#rc-cut-receipts) to each row using its exact project, filter and expanded UIDs at the pin. Check fresh TRX for skips, omissions and extras. The execution floors alone cannot prove membership.
* Keep the plan under `.antiphon/qualification-invariants/`, run ID, full SHA, report path, exit, CHECKPOINT lines, per-class counts and validation results. Identify every failed, unexecuted or unproved row. Stop publication on a new failure or missing proof, including slot refusal, invalid receipts and zero results. Reproduce only the failing case on the attempt's pinned master before classifying it as inherited. Existing publication authority and inherited-failure handling still apply.
* Count overlap with conflict tests or wider cut coverage once at the same SHA when the required cases have valid proof. Never repeat per subject or intermediate push. A new candidate under [CARD-2086](#merge-master-moves-card-2086) requires fresh proof. This instruction changes neither automatic server landing nor the rc cut gate.

**Historical selection.** The older workflow and its build details follow.

A Merge verifies the subject's narrow witness rows (each under 10 minutes), the complete
project-scoped repository invariant selection, `land-graph -Check`, the pins recompute, the
derived-index regeneration once, and `scripts/antiphon evidence-diff`. Use one build for each
selected invariant project and share it across that project's rows. The subject build is its own test project, except when the batch
touches `tests/Antiphon.Tests/TestHelpers/**` or any csproj that Compile-includes a file under
`tests/Antiphon.Tests` (CARD-1996). Then the one build is `dotnet build Antiphon.sln` once,
leased through `scripts/build-slot.ps1`, in the worktree's native default output, with
`ANTIPHON_LINUX_COMPILER_POLICY=0`. `--no-restore` is allowed only when restore is already warm.
That solution build compiles every mirror that links those files:
`tests/Antiphon.Resilience.Tests`, `tests/Antiphon.GitInProcess.Tests`,
`tests/Antiphon.Observability.Tests`, `tests/Antiphon.SessionRunner.Tests`,
`tests/Antiphon.Checkpoints.LifecycleHost`, and
`scripts/regenerate-derived-impact-index` when its csproj links them. Building each of those
projects once is the same obligation when a full solution build is the wrong scope. A build of
`tests/Antiphon.Tests` alone does not. The one-by-one `<Compile Include>` lists stay. A
`TestHelpers` glob is not safe: each mirror links a different subset, and a glob pulls helpers
that do not compile there. The native output directory is the warm cache; this rule adds no
second one. The narrow witness for the link census is `/*/*/LinkedTestHelperClosureTests/*`.
The repository invariant rows include the classification, lane-category, fixture cleanup
and Linux-policy invariants on every diff. The selector adds affected ordinary witnesses,
including behavior coverage for classification, selector, pin and policy changes. Keep the
subject rows narrow and preserve a row's deadline outcome if it expires with zero failures.
Stress, repetition and broad ordinary execution belong to the rc and nightly lanes.
Poll the load gate every 30 seconds and check it once per repeat block.

#### Merge brief template (helper closure, CARD-1996)

Paste this into the Merge goal when the batch diff touches `tests/Antiphon.Tests/TestHelpers/**`
or any csproj that Compile-includes a file under `tests/Antiphon.Tests`. It replaces "one build"
of `tests/Antiphon.Tests` for that batch:

> The one build is `dotnet build Antiphon.sln` once, leased with `scripts/build-slot.ps1`, in the worktree's native default output, with `ANTIPHON_LINUX_COMPILER_POLICY=0`. Pass `--no-restore` only when restore is already warm. That build compiles every mirror that links Antiphon.Tests files: `tests/Antiphon.Resilience.Tests`, `tests/Antiphon.GitInProcess.Tests`, `tests/Antiphon.Observability.Tests`, `tests/Antiphon.SessionRunner.Tests`, `tests/Antiphon.Checkpoints.LifecycleHost`, and `scripts/regenerate-derived-impact-index` when its csproj links those files. Building each of those projects once is the same obligation if a full solution build is the wrong scope. A build of `tests/Antiphon.Tests` alone does not satisfy it. Leave the one-by-one Compile lists; do not replace them with a TestHelpers glob. Also run `/*/*/LinkedTestHelperClosureTests/*`.

#### Operator standing instructions (2026-10-23)

The operator's wording is preserved here; [the numbered standards](test-performance-standards.md)
turn it into design and review obligations:

> For testing, if it is more than 30 minutes start debugging. Are there slow sections of the app we can move out to their own projects and selectively run when only those change. Make sure we set up AppHost and the database ONCE PER RUN rather than per test or per class. Speed up setup by snapshotting databases and things so we do not need to do everything on every single test launch or test class/run. We need thorough observability in tests (and the live app) to understand how much time is spent on setting up, including spinning up and waiting for docker or similar processes, setting up / prepping data, spinning up the web host, migrations, various other setup, actually running the tests, and teardown. Are timeouts aggressive enough? If a test takes 40 s we should not have a timeout longer than 2 minutes (approx double). We need to start recording in a test where time is going, especially around external calls (db, io, http, cli, other external). Make sure this is committed and used as part of our design/review etc.
>
> This is a monorepo: make sure we have categories/apps per batch so that if something in the messaging layer changes that batch runs, server, Claude runner, Codex runner, shared pty runner, git operations handler (should be its own csproj), so we can scope future rc runs to only the projects that actually need testing (including downstream of those projects).
>
> before the next full rc run record time per test, which tests are in each batch, and where time is going.
>
> we want to speed up releases, tasks and testing so do what is needed (do not ask for permission for routine actions).

Generated instructions section 8 reads `Delegation:OrchestratorInstructions:StandingInstructions`
(`OrchestratorInstructionsSettings`, startup `IOptions`): at most 10 lines of 300 characters.
There is no add-standing-instruction API/script; refresh only re-renders the loaded settings.
The orchestrator owns machine configuration (see [bootstrap overlays](bootstrap.md#3-secrets)),
preserves existing lines, appends a short owner pointer within those limits, and activates it
under the restart runbook before checking `GET /api/orchestrator-instructions` section 8.
A Docs task reports the exact proposed configuration command/text; it never writes live settings
or edits the generated file. The full wording stays here, outside section 8's size cap.

<a id="merge-master-moves-card-2086"></a>
### Master moves during a Merge attempt (CARD-2086)

Hold lands that touch a running Merge's area until it publishes or settles. Check the
Merge scope and touched paths before releasing each land. Unrelated lands may proceed.
Honor pre-authorization in the Merge goal to absorb one advance of master without a
Reply or another approval.

A Merge-role Worktree task integrating into master may merge the updated
`origin/master` into its own assigned branch once per attempt. Shared conflict
helpers and other roles keep their existing Git rules (CARD-0227). The Merge begins
with the master SHA it used as its integration base. Fetch and compare the observed
master SHA before final-tree verification and again immediately before publication.
If master has advanced, record the old and new SHAs and pin the new SHA for the merge.
A second advance in the same attempt stops Blocked. Verification reruns and Replies
within an attempt do not renew the allowance. Report both observed advances, the
latest pushed task SHA and the available check receipts. Stop Blocked on a master
rewind or an unverified ref observation as well.

On the first advance, require a clean worktree and preview with
`git merge-tree --write-tree --name-only --no-messages HEAD <new-master-sha>`. Proceed when the
preview is clean or reports only the pin, roster, and index paths listed below.
A conflicted preview must identify at least one path. Report any other conflict or
preview error and stop Blocked before merging.

- `tests/test-execution-policy.json` for the policy pin and its roster entries.
- `scripts/lib/Antiphon.LiveLane/LiveLaneInputDigest.cs` when the conflict is confined to the
  `PinnedInputDigest` assignment (`LiveLaneInputDigest.Pinned`).
- `tests/expected-platform-skips.json`, `tests/Shared/expected-duration-roster.json`,
  and existing project `slow-tests-allowlist.txt` files under `tests/` for roster entries.
- `tests/derived-impact-index.json` as generated output.

Run `git merge --no-ff --no-commit <new-master-sha>` on the assigned branch and
confirm the actual conflicts are within the same bounds. Abort this merge and stop
Blocked on an unexpected conflict. Resolve the admitted inputs while preserving
the intended changes from both sides. Recompute the derived values in this order.

1. Recompute `policyHash` in `tests/test-execution-policy.json` from the resolved
   policy with `scripts/antiphon live-lane-emit-policy-hash --policy-root .`.
2. Recompute `PinnedInputDigest` (`LiveLaneInputDigest.Pinned` in `scripts/lib/Antiphon.LiveLane/LiveLaneInputDigest.cs`)
   with `scripts/antiphon live-lane-input-digest`, and confirm it with `--check`.
3. Regenerate `tests/derived-impact-index.json` with
   `scripts/antiphon regenerate-derived-impact-index`.

Commit the result and push the assigned branch as a fast-forward. Discard the old tip
as a basis for publication and rerun `land-graph-audit --check` and the final-tree checks
at the new tip. Derive the selection from the updated integration range, and bind clean
receipts to the new commit. After verifying master still matches the pinned SHA and
is an ancestor of the candidate, publish to master under the existing publication
authority using a fast-forward push. If that push races another advance, apply the
same per-attempt rule.

<a id="merge-process"></a>
### Merge process (CARD-1783)

This section documents the historical fixed subset and its selector. Use the 2026-11-30 [standing rule](#standing-operating-rules) to select final-tree checks for a Merge brief.

A Merge batch's final-tree run always appends one cheap fixed high-radius subset, independent of what the subjects' reports name. Each test project in that subset is its own CHECKPOINT row, so an omission is visible. The rc cut (Merge "Cut the new rc line") runs the same rows on the cut pin before pushing the rc ref and does not push that ref while the row is red for any project.

<a id="rc-cut-receipts"></a>
**At the rc cut, produce two strict reports in each execution lane: one for the `tests/Antiphon.Tests` rows, one for every other project (CARD-2648; operator, 2026-12-23).** Until 2026-12-23 each project had its own report. Keep the original selector output and compiled discovery inventory at the full cut SHA. A new SHA starts a new proof. Scope the following run command to each group as described below.

The Merge selection always starts with the project-scoped RepositoryInvariant rows. Use the emitted rows even on an empty or documentation-only diff. Run the portable rows once on the candidate SHA and execute every owed native Windows row on its required platform. Before execution, match each emitted invariant filter against the source-verified compiled TUnit discovery for its project. Retain the expanded UIDs in a JSON object with `sourceSha` and a `rows` array of `id`, `project`, `filter` and `uids`. Produce the invariant receipts with `scripts/antiphon checkpoints run --plan <plan.md> --expected-source-sha <sha> --strict-source`. Validate each invariant receipt with `validate --evidence <report.json> --expected-source-sha <sha> --rows <row-id> --required-invariant-cases <discovery-rows.json>`. Add `--require-windows-host` for the rows in `windowsFilters`. The validator requires explicit `sourceMode=strict` on the report, selected row and its build, and checks the project, filter and every expanded UID against the fresh TRX before discharging the row. Code and Review use the same selector for their checkpoint guard recipe and produce those task receipts in head mode. [Default Code/Review recipe](testing-and-build.md#default-codereview-recipe)

**First, check the generated files on the cut pin (CARD-2706).** Before any group, build or push, run `scripts/antiphon qualification-invariant-preflight --merge --expected-source-sha <cut-sha>` once (`scripts\antiphon.cmd` on Windows). A failure or missing proof, a stale `tests/derived-impact-index.json` included, refuses the pin at once: regenerate and commit on the cut, and start the proof again at the new SHA.

1. **Run each nonempty group once.** The first group is every `tests/Antiphon.Tests` row and the second is every remaining row, whatever its project. List the rows of a group longest first by `EstimatedMinutes`. The rows are not `Serial` (operator, 2026-12-23), so Linux runs two at a time; a row that fails only while another row runs beside it gets a Debug task, and that row alone goes back to `Serial: true` until the fix lands. Add `--rows <exact-comma-separated-ids> --analyzers` to the strict run above. An empty selection runs all rows. Keep full build settings even for invariant-only groups. For the [rc manifest](testing-and-build.md#checkpoint-runner-tool-card-0723), replace `--plan <plan.md>` with the imported manifest path. Rows of one project share one warm build in its standard `bin/` and `obj/` (operator, 2026-12-21: no clean builds; strict checks tracked files only). Run groups in sequence in one worktree slot per lane, reusing its build output, waiting for a terminal result before starting the next. Omit `--total-timeout`: the derived allowance grows with the estimates of the selected rows. Record startup and wall time per group at the next cut and compare them with the last cut that ran one group per project.
2. **Account for every original ID.** Record project, lane, run ID, report path, validation result, counts and missing UIDs. Apply the invariant checks above and each ordinary row's existing gate. A strict run over several projects also writes one complete report per project, `projects/<project>/report.json` in the run folder, and its report.md lists them on `PROJECT` lines with their verdicts. When the group's own report failed, validate each row against its project's report with the same options. A failed project report supplies no valid receipts, even for its green rows. A fault of the whole run (changed source, lost owner, refused evidence) fails every project report. List failed rows, unexecuted rows and green rows lacking proof separately. Retain independently validated receipts at the same pin.
3. **Bound recovery in the cut brief.** Authorize one recovery per failed group for all outstanding required IDs, including green rows without valid proof. That is normally every row of each project whose report failed: rerunning only the failed rows leaves the green rows of that project uncovered. Exclude only IDs covered by independent valid evidence. Preserve lane, IDs, exact filters, minimums, discovery and build settings. Rebuild warm in the same slot and keep the original reports. Check the combined coverage against the original selection. Never rerun a validated project or loop on a failed recovery.

If the brief permits only failed rows, report the uncovered IDs and reason to the caller before retrying. Stay within that restriction and obtain authority for any additional run. Keep the cut blocked and the rc ref unpushed while authority, budget or required proof is missing. Never edit receipts or credit a pass from a failed report. Downstream Windows Impact qualification is unchanged.

The invariant rows cover tracked-file readers only. The server-free ones run from `tests/Antiphon.Tests.Invariants`, and the ones that read other test projects' compiled assemblies from `tests/Antiphon.Tests.AssemblyCensus`, whose row builds the projects it lists; the rest stay in their owning projects, mostly Antiphon.Tests. Migration and model checks are not invariants and do not run on every diff. They are `Antiphon.Server.Persistence.Tests` classes that the `persistence-model-checks` impacted-classes row selects when `server/Migrations/**`, `server/Infrastructure/Data/**` or `server/Domain/**` changes (CARD-2082 follow-up). [Repository invariants](testing-and-build.md#default-codereview-recipe)

The fixed classes are always `TestTimingOperationLabelTests`, `ContractSnapshotTests`, `CheckpointReceiptSafetyTests`, and `HostCleanupCheckpointReceiptTests`, plus the land notification family (CARD-1801): `AgentTaskLandHeldNotificationTests`, `AgentTaskLandNotificationParkFollowUpTests`, `AgentTaskLandNotificationPersistenceTests`, `AgentTaskLandNotificationReconcileLoadTests`, `AgentTaskLandNotificationRecoveryTests`, `AgentTaskLandNotificationRescanTests`, `AgentTaskLandReceiptWatermarkSafetyTests`, `AgentTaskLandReceiptWatermarkTests`, and `ReceiptScanDestinationIntegrationTests`. The fixed methods are the A5 pair, the `ReleaseGatePlatformTests` cases `LinuxOnlyWindowsExclusionPolicy` and `C1686_LinuxOnlyCensus`.

`LinuxOnlyWindowsExclusionPolicy` also resolves every entry in `tests/expected-platform-skips.json` against qualified test declarations on both platforms. A moved or removed test must update its skip entry in the same change.

The subset also runs every impacted-classes row the batch diff selects (CARD-1801). Each 2026-11-08 why-missed note proposed a selector row that no stage ran; resolving the rows on the batch range and running them as CHECKPOINT rows is what executes the table before a land. A migrations row match (`server/Migrations/**`, `AppDbContext.cs`, or a `*Model.cs`) brings the downgrade selector: every `MigrateAsync(<target>)`, `IMigrator`, `MigrationTestDatabase`, and `.Down(` caller. Resolve the filters with:

```sh
scripts/antiphon impacted-classes --merge-subset --range <base>..<tip> --json
```

On Windows, `scripts\antiphon.cmd impacted-classes --merge-subset --range <base>..<tip> --json` (pass SHAs or `HEAD~n`).

That command only resolves filters and is never a CHECKPOINT row: a command row runs no tests and reports green. Without `--range`, `--merge-subset` prints the invariant and fixed rows. Without `--json`, it prints one `filter=<project> <treenodeFilter>` line per `filters` entry and one `windowsFilter=<project> <treenodeFilter>` line per `windowsFilters` entry. The ordinary fixed filters are `/*/*/(TestTimingOperationLabelTests*)/*` on `tests/Antiphon.Tests`, `/*/*/(HostCleanupCheckpointReceiptTests*)/*` on `tests/Antiphon.HostCleanup.Tests`, `/*/*/(AgentTaskLandNotificationRecoveryTests*)/*` on `tests/Antiphon.Server.LandPublication.Tests`, `/*/*/(ReceiptScanDestinationIntegrationTests*)/*` on `tests/Antiphon.Server.ReceiptScan.Tests`, `/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)|(LinuxOnlyWindowsExclusionPolicy*)` on `tests/Antiphon.Tests.Scripts`, `/*/*/(AgentTaskLandHeldNotificationTests*)|(AgentTaskLandNotificationParkFollowUpTests*)|(AgentTaskLandNotificationPersistenceTests*)|(AgentTaskLandNotificationReconcileLoadTests*)/*` and `/*/*/(AgentTaskLandNotificationRescanTests*)|(AgentTaskLandReceiptWatermarkSafetyTests*)|(AgentTaskLandReceiptWatermarkTests*)/*` on `tests/Antiphon.Server.LandDelivery.Tests`, `/*/*/(CheckpointReceiptSafetyTests*)/*` on `tests/Antiphon.Tests.Checkpoints`, and `/*/*/(ContractSnapshotTests*)/*` on `tests/Antiphon.E2E`. `ContractSnapshotTests` needs the server boot the E2E fixture already does. The historical fixed rows took about 10 minutes on a loaded server2. The three historical `tests/Antiphon.Tests` class rows were 44, 34 and 104 tests (2, 1.5 and 4 minutes, one leased run each), the 182 tests of the former single row. The main row floor is 2, with 9 cases in the host cleanup row, 10 cases in the Checkpoints row, 87 in the two land delivery rows, 49 in the land publication row, 23 in the receipt scan row and three model cases in the invariant selection. The downgrade selector stays under an hour on a loaded host and runs only when the migrations row matches.

Build each invariant project once in the checkpoint manifest and share that build across its rows. Attach fresh executed, passed, failed and skipped counts by project and retain any missing cases. The selector decides the cases and their projects. Account for each original `filters` entry by `id`, project and `treenodeFilter`. Use the original filter unless the priced plan splits the row or removes an OS-excluded or `[Explicit]` test. The resulting rows cover each runnable case for that platform exactly once within its original entry. A class row is `CP-merge-subset-<project>` (`tests`, `e2e`, `messaging`, `sessionrunner`); a method row is `CP-merge-subset-<Class>`. A selected class joins the class row of its project, so take each row's filter from the selector, not from the table below. A land row stays at about 120 tests, and `import` warns when a row names more than four land classes (a class name containing `Land`), so the selector splits them (CARD-1801 D-1): when a project's class row would name more than four land classes, those classes leave it and go four at a time, in ordinal order, to `CP-merge-subset-<project>-land-<n>` rows. Seven of the eight fixed land classes are in `tests/Antiphon.Server.LandDelivery.Tests` and fill its `-land-1` and `-land-2`; the eighth is alone in the row of `tests/Antiphon.Server.LandPublication.Tests`; a land class the batch diff selects there starts a new row from `-land-3`, so it never shifts a fixed land row or its floor. A migration diff (`migrations=true`) raises the `CP-merge-subset-tests` `EstimatedMinutes` to 60 and adds `CP-merge-subset-messaging` for the `tests/Antiphon.Messaging.Tests` entry. Without one, drop `CP-merge-subset-messaging`. Any other id the selector emits is one more row with `Min` 1 and the same Group, Serial and Environment as the rows below. The fixed floor for `CP-merge-subset-tests` is 2 tests. The other floors are 9 in `CP-merge-subset-antiphon.hostcleanup.tests`, 49 in `CP-merge-subset-antiphon.server.landpublication.tests`, 23 in `CP-merge-subset-antiphon.server.receiptscan.tests`, 32 in `CP-merge-subset-antiphon.server.landdelivery.tests-land-1`, 55 in `CP-merge-subset-antiphon.server.landdelivery.tests-land-2`, 2 in `CP-merge-subset-ReleaseGatePlatformTests`, 5 in `tests/Antiphon.E2E`, and 1 in `tests/Antiphon.Messaging.Tests` (`InboxConversationMigrationTests`, which needs Docker). The land-1 floor dropped from 34 to 32 when commit `1c645ba190` retired the two historical land notification migration tests. A filter that executes fewer tests fails the row. Every cut also emits four `CP-cut-companion-<method>` rows on `tests/Antiphon.Tests` (CARD-2691), one per Antiphon.Tests [CARD-2368 companion](release-gates.md) case, taken from the list Impact admission reads (`RcImpactCredit.AntiphonTestsCompanion`) with its exact filters: Min 1 and `EstimatedMinutes` 3 each, about 12 minutes on the warm build. They run in the Linux half before Windows Impact is launched, so a broken companion row is red at the cut. They earn no admission credit: the owner-run companion pack is still required.

A row whose table kind carries `"windows": "required"` is also listed in `windowsFilters`, with an id `CP-merge-windows-<project>` or `CP-merge-windows-<Class>`. Its Linux row still runs, but a Linux run cannot see the Windows causes these notes found (read-only git loose objects, Windows temp paths, Windows timing). The batch report lists each `windowsFilters` entry as owed on the native Windows lane, never as passed; the native rc qualification runs it. A kind with `"windows": "only"` is listed in `windowsFilters` only and is omitted from the Linux `filters`.

No row needs an Environment cell. `AntiphonAppFixture` keeps every Windows-path setting from `server/appsettings.json` inside its own workspace (CARD-1795), so the E2E server boot on Linux no longer creates a backslash-named `C:\logs\antiphon\check-interpreter` directory inside the row output, which the tool refused to clean (`RED exit=2 output-ledger-mismatch`) and which broke the next E2E build (`MSB3552`).

| CP | After | Build | Group | Filter | Covers | Expect | Min | EstimatedMinutes | Serial | Environment |
|---|---|---|---|---|---|---|---:|---:|---|---|
| CP-merge-subset-tests | batch | tests/Antiphon.Tests -> bin-merge-tests/ | merge-high-radius | `/*/*/(TestTimingOperationLabelTests*)/*` | CARD-1783 fixed subset, Antiphon.Tests | 0 failed | 2 | 10 | false | n/a |
| CP-merge-subset-antiphon.hostcleanup.tests | batch | tests/Antiphon.HostCleanup.Tests -> bin-merge-hostcleanup/ | merge-high-radius | `/*/*/(HostCleanupCheckpointReceiptTests*)/*` | CARD-1783 fixed subset, host cleanup checkpoint receipts | 0 failed | 9 | 3 | false | n/a |
| CP-merge-subset-antiphon.tests.checkpoints | batch | tests/Antiphon.Tests.Checkpoints -> bin-merge-checkpoints/ | merge-high-radius | `/*/*/(CheckpointReceiptSafetyTests*)/*` | CARD-1783 checkpoint receipt safety | 0 failed | 10 | 3 | false | n/a |
| CP-merge-subset-antiphon.server.landdelivery.tests-land-1 | batch | tests/Antiphon.Server.LandDelivery.Tests -> bin-merge-landdelivery/ | merge-high-radius | `/*/*/(AgentTaskLandHeldNotificationTests*)\|(AgentTaskLandNotificationParkFollowUpTests*)\|(AgentTaskLandNotificationPersistenceTests*)\|(AgentTaskLandNotificationReconcileLoadTests*)/*` | CARD-1801 land notification family, first four land classes | 0 failed | 32 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.landdelivery.tests-land-2 | batch | tests/Antiphon.Server.LandDelivery.Tests -> bin-merge-landdelivery/ | merge-high-radius | `/*/*/(AgentTaskLandNotificationRescanTests*)\|(AgentTaskLandReceiptWatermarkSafetyTests*)\|(AgentTaskLandReceiptWatermarkTests*)/*` | CARD-1801 land notification family, last three land classes of the project | 0 failed | 55 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.landpublication.tests | batch | tests/Antiphon.Server.LandPublication.Tests -> bin-merge-landpublication/ | merge-high-radius | `/*/*/(AgentTaskLandNotificationRecoveryTests*)/*` | CARD-1801 land notification family, recovery class | 0 failed | 49 | 5 | false | n/a |
| CP-merge-subset-antiphon.server.receiptscan.tests | batch | tests/Antiphon.Server.ReceiptScan.Tests -> bin-merge-receiptscan/ | merge-high-radius | `/*/*/(ReceiptScanDestinationIntegrationTests*)/*` | CARD-1783 fixed subset, receipt scan destination | 0 failed | 23 | 3 | false | n/a |
| CP-merge-subset-ReleaseGatePlatformTests | batch | tests/Antiphon.Tests.Scripts -> bin-merge-scripts/ | merge-high-radius | `/*/*/ReleaseGatePlatformTests/(C1686_LinuxOnlyCensus*)\|(LinuxOnlyWindowsExclusionPolicy*)` | CARD-1801 A5 pair, Linux-only census | 0 failed | 2 | 3 | false | n/a |
| CP-merge-subset-e2e | batch | tests/Antiphon.E2E -> bin-merge-e2e/ | merge-high-radius | `/*/*/(ContractSnapshotTests*)/*` | CARD-1783 fixed subset, E2E contract snapshots | 0 failed | 5 | 10 | false | n/a |
| CP-merge-subset-messaging | batch | tests/Antiphon.Messaging.Tests -> bin-merge-messaging/ | merge-high-radius | `/*/*/(InboxConversationMigrationTests*)/*` | CARD-1783 migration diff only | 0 failed | 1 | 5 | false | n/a |

The live cut runs `scripts/antiphon merge-subset-plan --range <base>..<tip> --platform windows|linux`. The selector decides membership here too. Linux takes `filters` and Windows takes `filters` plus `windowsFilters`, subject to explicit OS exclusions. A general rc profile exclusion cannot cancel an explicit selection. The planner uses the selector’s compiling files, including all partials, and checks rewritten filters against the original methods before emitting the table. A missing, extra or repeated method refuses the plan by row and project. At the cut, compare the rows to compiled discovery, including all argument expansions. A minimum is a floor and cannot substitute for that comparison. The planner prices each generated row from `scripts/lib/nightly-class-costs.json`: the sum of the class costs, divided by the lanes that class really gets. An `observed-bound` row that also carries `mergeWallSeconds` is priced from that complete-class wall; `seconds` stays the per-case launch bound the nightly chunk planner reads. A row above 30 minutes splits by whole methods from the start, and the parts together are exactly the cases of the class. A class with no cost is named in the plan. The limit is about twice the estimate. Linux-only rows, the three C2368 companions among them, stay off the Windows plan. The table above is the historical fixed subset, not that priced plan.

The last step before DerivedImpactIndexInvariantTests and the push is `scripts/antiphon regenerate-derived-impact-index` (`scripts\antiphon.cmd regenerate-derived-impact-index` on Windows). The command builds and runs the driver project `scripts/regenerate-derived-impact-index`, which calls DerivedImpactIndexBuilder.Build and DerivedImpactIndexBuilder.Write; it prints whether the bytes changed and commits nothing. Exit 0 either way; exit 1 on build failure. `--no-build` runs an already-built driver, and under a build-slot lease the build takes `-maxcpucount:$ANTIPHON_BUILD_SLOT_MAXCPUCOUNT`. DerivedImpactIndexInvariantTests.committed_index_matches_the_builder keeps the full-byte compare, so a Merge that skips the command still fails. Commit the regenerated tests/derived-impact-index.json when the command prints changed, then run DerivedImpactIndexTests, then push.

<a id="review-rounds"></a>
### Review rounds: at most three, diff-only after the first, then a human (operator, 2026-11-01; CARD-1635)

The operator's words: "Make sure each future review is based only on the diff from the first review not the whole change, and each round it should be less stringent. There should be max 3 review rounds before requiring human intervention." The evidence is the audit of CARD-1609, CARD-1545 and the CARD-1514 series (task 60a7cb17, `docs/investigations/2026-11-01-review-rounds-audit-cards-1609-1545-1514.md` on its branch): 44 Review defects, 27 percent introduced by an earlier fix round, and a diff-only scope would have found 22 of the 24 defects that rounds 2 and later reported.

A round is one code Review of one subject: the card's change, or a combination of parallel slices reviewed as one land. Plan reviews and receipt-only corrections are not rounds.

Apply the [threat model](project-context.md#threat-model-operator-decision-2026-11-29) and treat read-side isolation findings between signed-in users as notes.

1. **Round 1 is the whole change**, the full ordinary Review the stage contract describes.
2. **Round 2 reviews only the diff `<round-1 reviewed SHA>..<new tip>`**, reading in full the files that diff touches. It confirms closure of the round-1 blockers and reports blockers the diff introduced. It adds no new attack classes.
3. **Round 3 has the same diff-only scope (`<round-2 reviewed SHA>..<new tip>`, the diff since the previous reviewed SHA) and reports blockers only.** The operator's "diff from the first review" is read as the diff since the previous reviewed SHA, as the audit and the card's item 1 say. Round 3 confirms closure of the blockers round 2 reported.
4. **After round 3 with a remaining blocker, the orchestrator surfaces it to the operator.** Report the open blockers and the delta since the last reviewed SHA. There is no round 4. Dispatch refuses that create with 409 `review_round_limit` unless the goal carries its own line `operator-decision: review-round-limit`. Before the next handoff the author self-reviews against the blocker rubric (data loss, integrity, availability, secrets). Under the 2026-11-30 standing rule, the orchestrator lands the slice with a fail-closed or subtractive repair and includes it in Windows Full rc qualification. Record the repair's red witness and narrow green row in the handoff.

Rounds 2 and 3 are short mode: diff only, blockers only, and the dispatch ceiling is `shortReview` at 60 minutes when the brief omits `ceilingMinutes` and the card already has a prior Review verdict of Found or Clean. A `shortReview` ceiling hold is `next: decide`, not permission to run the Final roster, a base replay, or a pre-fix replay. Round 1 keeps the full ordinary profile and the 240-minute role ceiling. An explicit `ceilingMinutes` remains the operator override.

Every round applies the blocker and test scope in standing rule 8, and in every round lows and advisories become cards and never hold the land (D-2). Attribute defects introduced by a fix round to that round and name its commit range. A fix brief states the invariant the fix protects, and the fix report names it. Every fix has a red-first witness committed at the pre-fix SHA, followed by a narrow green row. Final Review still requires complete evidence for its assigned scope before reporting `ordinaryScopeCompleted: Full`. A combination of parallel branches is reviewed as the diff from each branch's reviewed tip to the merged tree.

Every round applies the [Review test-quality checklist](testing-and-build.md#review-test-quality-checklist) (CARD-1809 R1-R5: a poll's done-predicate covers every later assertion, generated-text assertions are line-ending neutral, a terminal-state change runs the test class of every caller, a limiter change runs `ProcessSpawnLimitTests`, and a passes-alone red seen twice gets a Debug card) to the tests in its range. Use the available evidence and the test scope in standing rule 8. In particular, round 3 reports a breach only when it is a blocker.

If a data-loss repair adds or widens a preservation heuristic, briefs and Reviews must name both the loss case and a false-positive witness on real output (CARD-2507). Before landing, the handoff must include the witness results and the availability cost of any fail-closed data-loss repair. This requirement applies even with zero false matches, during author self-review after round 3 and under any authorized exception. State what quarantine retains, how many slots or bytes it ties up, when dispatch could stall and how capacity returns. Separate observations from estimates and unknowns.

The Review brief carries the round: the round number, the previous reviewed SHA, the exact range and the stringency; round 1 states the full candidate range and the 240-minute role ceiling. The `stage-review` bundle's `--- review evidence ---` block asks for `reviewRound:` and `reviewedRange:` beside `reviewedSourceSha:`, which the evidence parser ignores; to carry them that bundle alone is capped at 2,600 characters instead of 2,500, because its other lines are pinned verbatim (CARD-1647). Brief lines for rounds 2 and 3:

```
round: 2 of 3; stringency: short mode; diff only; blockers only (data loss, integrity, availability, secrets); no new attack classes
previous reviewed SHA: <full SHA from the previous round's evidence>
range: <previous reviewed SHA>..<full tip SHA>
scope: one red witness and one narrow row; no Final roster, no base replay, no pre-fix replay
ceiling: omit ceilingMinutes so dispatch resolves shortReview at 60 minutes; an explicit ceilingMinutes is an operator override
on the ceiling: stop new rosters and emit next: decide with the blockers already found. The hold's next=decide is that same choice. Do not Extend into a roster or a replay.
evidence: add reviewRound: 2 and reviewedRange: <range actually reviewed> to the review evidence block
```

```
round: 3 of 3; stringency: short mode; diff only; blockers only (data loss, integrity, availability, secrets); no new attack classes
previous reviewed SHA: <full SHA from the previous round's evidence>
range: <previous reviewed SHA>..<full tip SHA>
scope: one red witness and one narrow row; no Final roster, no base replay, no pre-fix replay
ceiling: omit ceilingMinutes so dispatch resolves shortReview at 60 minutes; an explicit ceilingMinutes is an operator override
on the ceiling: stop new rosters and emit next: decide with the blockers already found. The hold's next=decide is that same choice. Do not Extend into a roster or a replay.
evidence: add reviewRound: 3 and reviewedRange: <range actually reviewed> to the review evidence block
```

Standing rule 4 applies inside this limit, and `repeat-proof` (3 normal + 2 loaded repetitions) counts test executions, not Review rounds. CARD-1647 warned and still created the task. CARD-2152 refuses that create (`ReviewRoundGuard`): a brief that declares round 4 or more, or a brief that declares no round on a card that already has three Succeeded Review tasks, is not created and the caller gets 409 `review_round_limit`. A goal that carries its own line `operator-decision: review-round-limit` is admitted, and the `review_round_limit` warning is stored at creation and on the task timeline. The guard reads the first `round N` or `round: N` (any case, `of 3` optional) at the start of a line or after `REVIEW `, so `round: 2 of 3`, `REVIEW ROUND 2 OF 3 (...)`, `Review round 2 (diff-only)` and `Round 2 of 3` all declare round 2 (CARD-1676); the number must be ASCII digits on the same line as the label. The server cannot tell which subject a Review covers, so a card with several reviewed slices can see the second form; read it as a prompt to check the subject's round, and stop for the operator when it is the fourth. A plan review is a Review task like any other (no subject task, role or field marks it), so the count includes plan reviews; declare the round in a code Review brief to rely on the declared form instead.

### rc qualification run-group repair loop (CARD-1514)

The overnight "rc batch" procedure, as practised 2026-10-24, repairs completed
`antiphon-suite` launch groups while the full native Windows rc qualification continues.

1. **Protect the qualification.** It runs detached on the desktop at a pinned rc tip.
   Repair agents never touch, stop or restart it, acquire its native lock, or run native
   or process-spawning tests on the desktop. Record its candidate SHA, run identity and
   evidence location in every brief; keep the timing/group manifest required above.
2. **Dispatch on each failing group.** As soon as a group finishes with failures or a
   watchdog timeout, dispatch one `Debug` per group, titled `Run group NN: <short label>`,
   with `--card CARD-1514` (or the rc card), `--worktree --runner server2 --kind Codex`.
   Use the role matrix for the tier and the effective concurrency limits in section 1.
   Supply failing classes/counts, sample methods, [CARD-0680 context](session-runtime-invariants.md#claude-automated-input-dialog-guard-card-0680) and the full sibling
   exclusion list, so parallel fixers do not edit one another's classes.
   A chunk with a new cause also owes the [why-missed write-up](#why-missed-write-up-card-1781).
   A chunk that is the same cause as an already written note links that note.
3. **Include this DO list.** Start from fetched `origin/master`; one isolated build under
   `scripts/build-slot.ps1`, then run the compiled output through that gate with `--no-build`.
   The 2026-10-24 workaround was necessary because `run-checkpoint.ps1` refused the test
   DLL over its 64 MiB inventory-reader limit; it does not waive the build-slot gate.
   Use exact `--treenode-filter` selections, with a trailing wildcard per class OR operand;
   report counts per class and classify clusters. Supply a pure-string Windows-input
   witness for path/semantics clusters where possible. Fix reproduced clusters with the
   smallest change, reuse shared helpers and retain every assertion. A product change
   requires a red witness and explicit reporting; the ordinary product Review still applies.
   Non-reproducing Linux classes get a native rerun row, never an invented fix.
   Budget 75 minutes with hard timeouts; rerun affected classes, push after each class fix,
   do not rebase, and require clean `git merge-tree --write-tree origin/master HEAD` after
   fetching master. No Review for fixture-only changes (operator); no Unit lane, tags or
   release scripts. Finish with per-class red/green counts, native rows and `next: land`.
4. **Land and triage.** Read each succeeded task's full report, then order
   `scripts/antiphon delegate land <task> --expected-source-sha <full-sha>` and confirm publication.
   A watchdog timeout also gets a desktop `--role Investigate --read-only`, with run/group/timing
   evidence; it grants no test, stop or lock authority. File a card for a product defect.
5. **Qualify the next candidate.** Accumulate native rerun rows for a fresh full Windows
   qualification of the next integrated rc candidate. These Linux repairs do not qualify
   the running rc SHA. Cherry-picking landed repairs onto the rc line is a separate,
   reviewed integration step under [release gates](release-gates.md#the-release-line),
   including the prerequisite-chain and startup-path gates; a master land is not activation.

A post-land summary with new reds gets one Debug per new class under the rc run-group repair loop, before the rc cut, and the Windows qualification is left running.

Condensed task-brief template: CARD-1514 group 37, task `22bd72e0`
(`GET /api/agent-tasks/22bd72e0` supplies the original goal). Replace run evidence,
class roster and sibling exclusions for each dispatch; the DO list above remains mandatory:

> DEBUG+FIX (server2/Linux). Full native Windows rc qualification run a779085c
> (candidate rc/2026-10-24 = a97194ee7a4a, ... NOT yours to touch, stop or restart ...)
> finished antiphon-suite group 37 with 54 failures of 438. Failures by class:
> PhoneHomeTaskDispatchProjectionTests 18, RunnerAlarmDeliveryTests 9, RemoteControlRecoveryTests 7,
> RunnerSeatOrphanSweepTests 7, ContextCompactionSweepTests 4, CardWorktreeCleanupRecoveryTests 3,
> AgentTaskLandQueueAgingTests 2, PhoneHomeQueuedTurnTests 2, ScheduleSweepTests 1, ChannelOutboundRecoveryTests 1.
> CONTEXT: CARD-0680 input-guard family (automated input to a Claude session withheld unless
> the fixture supplies a current generation-bound dialog observation; shared helpers
> ClaudeDialogFixture.CreateBridgeAsync, composer-screen builder, StoreAwareTranscript, ...).
> Sibling fixers for groups 33-36 are in flight or queued (do not touch their classes: ...).
> DO: ... keep every assertion ... Budget 75 minutes with hard timeouts; push after each
> class fix. No Review (operator) for fixture-only changes ... do NOT rebase ... (next: land).

Each new dispatch's brief also requires the why-missed write-up below, or a link when the chunk is the same cause as an already written note. The historical group-37 text above stays the repair DO list.

<a id="why-missed-write-up-card-1781"></a>
### Why-missed write-up for a new rc failure cause (CARD-1781)

Operator (2026-11-08): "Each time we get a failed chunk, we should be sending an agent to figure out and create a write up why was it missed before rc run."

Every Debug dispatched for a failed rc chunk with a new cause delivers, besides the fix, a `WHY-MISSED` section in its done report and a committed note `docs/investigations/<date>-why-missed-<cause>.md`. Copy [docs/investigations/why-missed-template.md](investigations/why-missed-template.md). The report section and the note name these five items:

1. introducing commit/card
2. approving review(s) with scope (Full/Interim) and the selection they actually ran
3. why the failing test was outside that selection (lane/category/path)
4. the cheapest pre-land check as a path-glob -> class-filter entry for the impacted-classes table of CARD-1782
5. Exemption: same cause as an already written note: link it.

Same-cause chunks share that one note. The orchestrator aggregates the notes and files one Backlog card when a cause repeats. The first retrospective, for failures through 2026-11-08, is Investigate 4651491a.

### Post-land miss retrospective (CARD-0811)

Rule 6's post-land sibling. A defect that a Clean Review approved and that was found only in the
running system gets, alongside its ordinary fix card, a retrospective that records why the
pipeline missed it and a Low-tier first pass at the instruction change that would have caught
it. A defect Review or Mutation caught before land is the pipeline working; it is not a retrospective,
so do not fire this for every bug fix.

**Trigger: all five hold, each read from the API now, not from memory.**

1. The fix card names the landed card (`CARD-nnnn`) and the observation: who saw what, where
   (operator report, live incident, a Debug or Investigate finding against the running system)
   and when.
2. `GET /api/stage-outcomes?cardId=<landed-card-guid>&stage=Review` returns a latest row with
   `outcome: Clean`, a `reviewedSourceSha` (C) and `supersedesId: null`. A latest `Found` row
   means the pipeline caught it before land, or this retrospective already ran; stop.
3. `GET /api/agent-tasks/<subjectTaskId>` from that row shows `landing.publication` `Landed` or
   `AlreadyPresent`, `landing.verifiedSha` (L) and `landing.remoteConfirmedAt` (T).
4. The observation is later than T and was made against a running build whose
   `GET /api/version` SHA contains L (`git merge-base --is-ancestor <L> <version-sha>`). A
   defect seen only in a worktree, on an unlanded branch or before activation is not a
   retrospective.
5. The landed card's `Post-land verification:` companion (CARD-0478) does not already report the
   same defect from Mutation.

**Record it before dispatching anything.** Create or discover one same-board Backlog companion:
title `Post-land retrospective: <landed identifier>`, label `post-land-retrospective`, stable key
`post-land-retrospective:<review-outcome-guid>` in the description. Search the board's Backlog,
In Progress and Done cards client-side for the key before creating (`GET /api/cards` needs
`boardId` and `status`); the key is discoverable text, not DB uniqueness, and one Review outcome
gets one retrospective. Record the landed and fix card GUIDs, the Review task and outcome GUIDs,
C, L, T, the observation source, `investigation pending` and `override pending`. Exclude the
companion from feature picking; never Spawn it.

Then override the Review finding so `scripts/antiphon stage-value-report` counts the miss:
`scripts/antiphon delegate finding <review-task-guid> --stage Review --found "post-land miss: <fix card> <one
line>"`, but only when `landing.cleanup` is `Complete`. The override supersedes the Clean row, and
a later `land` retry for residue or cleanup loads evidence by ID and refuses a superseded row
(`review_evidence_superseded`); while cleanup is `Pending` or `Refused`, leave `override pending`
on the companion and record the override after the cleanup retry lands.

**Task A, the retrospective: `--role Investigate --worktree --card <companion-guid>`, role-default
tier.** Evidence only, no fix design; the fix card owns the fix. It writes
`docs/investigations/<date>-card-<landed nnnn>-post-land-retrospective.md` with exactly these
headings: `## Defect` (what the running system did, from the observation); `## What passed it`
(the Review report's evidence lines, the plan's V/R rows and the checkpoint lines that covered the
changed path, quoted with task and outcome GUIDs); `## Why it was missed`, exactly one of
`not-designed` (no V/R row covered the case), `designed-not-asserted` (a row named it but its
test did not assert the outcome), `asserted-wrong-layer` (asserted below the layer that failed),
`bundle-gap` (the reviewer followed the bundle and the bundle does not ask for it),
`reviewer-deviation` (the bundle asks for it and the report shows it was skipped),
`environment-only` (reproducible only with the live host, data or provider), with the evidence
for that one; `## Not done, noted`. It closes `next: none`. The brief carries every GUID from the
companion, the plan path and the Review task's report (`GET /api/agent-tasks/<review-task-guid>`).
Land it.

**Task B, the instruction-gap pass: `--role Docs --kind ClaudeCode --level Low` (or `--kind Codex
--level Low`) `--worktree --card <companion-guid>`, after Task A lands.** Input: the retrospective
file and its `## Why it was missed` line. Output: one appended section
`## Instruction-gap proposal (Low tier)` in the same file, at most 25 lines, opening with one
verdict, `no-instruction-change`, `doc-change`, `bundle-change` or `escalate`, then for a change
the exact file, the sentence to add and, for a stage bundle, the sentence to remove so the file
stays within its 2,480-character cap. Task B never edits a bundle, a test, or any doc other than
its own section; a `not-designed` or `environment-only` miss usually reads
`no-instruction-change`. Land it.

**Disposition: yours, one action, no new column or alert.** `no-instruction-change`: close the
companion Done, naming the classification and the file. `doc-change` or `bundle-change`: file one
Backlog card `Instruction gap: <one line>` with the proposal as its description and label `instruction-gap`, linking the retrospective, then close
the companion naming it; the ordinary pipeline's Plan judges the proposal, not you. `escalate`: move the companion to NeedsDecision
with the question on the move revision. Never apply a Low-tier proposal to a bundle directly:
bundles are size-capped and test-pinned and change through Code and Review like any file.

### Reprioritising the backlog

An agent that can call the API — `scripts/antiphon delegate create --role Custom` (or Plan), or a `ScheduleKind.Prompt`
schedule — writes order through the same endpoints a human drag uses. Nothing runs on the
orchestrator tick. Tracker writes stay explicit.

1. Read `GET /api/cards?status=Backlog&boardId=<b>` and, for cards it intends to move,
   `GET /api/cards/{id}/thread` for the plan/task context.
2. Leave `importanceProvenance: Human` ratings alone unless the reason says why
   (`overrideHumanRatings` stays false; the response lists what was skipped).
3. Prefer one `scripts/antiphon card order` with an ordered file and one reason over N `reorder` calls; put
   the argument for the order in the reason.
4. Never move a card between columns; reprioritising is not dispatching. A card in an active
   column is the tick's business.
5. Report the before/after top-ten in the delegate report so the operator can undo from history.

### "Is there a solid plan?"

Two places, and the second is the one people forget:

1. `docs/superpowers/specs/` — but **read the date**. A plan written before a big refactor may name
   files that no longer exist. CARD-0019's client section targeted a board page that CARD-0042 had
   replaced two days earlier; it had to be replanned.
2. **Unmerged branches.** Plans get stranded. Run this, not `git branch -r`:

   ```bash
   for b in $(git branch -r --list "origin/feat/*" | tr -d ' '); do
     git cherry master "$b" | grep -q '^+' && echo "UNAPPLIED: $b"
   done
   ```

   `git cherry` compares by patch-id, so it distinguishes "rebased and landed under a different
   hash" from "never landed". On 2026-08-16, 8 of 10 unmerged branches were already applied and
   exactly 2 held real work — including a 187-line plan for an open card.

A plan is **not** solid if it predates a refactor of the area, assumes an API that shipped
differently, or is under ~20 lines for a feature. Replanning costs ~$5; implementing the wrong thing
costs an hour and a merge.

---

## Windows Review and Debug routing

**CARD-1011 published policy.** The prompt change landed at `8bb0cea0` after
WQ-2 and amended WQ-3 were met; WQ-1 was operator-excluded for CARD-1022's
legacy inbox deprecation. The Debug pin was updated on 2026-10-04; fresh
effective pin reads that day confirmed the ordered pair below for both roles.
WQ-4 remains post-activation acceptance work. Re-read effective pins for current routing.

Policy on release: Review and Debug on every platform, including Linux, follow
the same policy; use Human Required pins with Grok/High then ClaudeCode/High (`grok-4.7`, then `opus`).
The operator approved this role-wide Debug scope (D-1); pins have no OS key.
Preserve unrelated Human card exceptions. Queued tasks retain their recorded selection.
The role-tier table below is fallback policy; an effective Required pin precedes it.
Grok orchestrators remain unsupported; this policy concerns their worker dispatches.

OS placement is independent of the provider pair. A Windows requirement uses
`--platform Windows`; otherwise omit `--runner` and `--platform` and read runtime
defaults/inventory. `--platform Any` removes an inherited platform constraint.
Normally omit `--kind` and `--level` to preserve ordered availability walking.
OS needs do not authorize `--ignore-routing-pin`. A held/unavailable Grok candidate
can walk to the listed Opus candidate. An exhausted walked list follows normal
host selection, including Any defaults, and persists a durable Blocked task on
the selected eligible host (CARD-1021). It starts no session. The response carries
a task ID and routing warning; track that task and its grouped attention instead
of resubmitting or choosing an unlisted provider. `--refuse-if-exhausted` retains
the opt-in 409 `routing_exhausted`; independent invalid or unavailable placement
still refuses before insertion. Recovery may use only the approved list and
preserves the task's frozen host and platform requirement.
Tests seed this policy only in isolated databases, never production.

### Evidence gates

Actual ModernConPty requires real Review evidence; WQ-1 is excluded by the operator for CARD-1022.
A fresh worktree must reach Ready. Record whether trust appeared; send no startup input without observed trust, or exactly one y if it appeared, then require cleared trust and Ready.
Delivery requires a matching complete UserPrompt transcript.
Settlement requires a final report and confirmed release ownership.
WQ-2 and WQ-3 gate prompt landing and Debug pin activation; WQ-1 is operator-excluded.
The [qualification ledger](investigations/2026-10-03-card-1011-windows-grok-qualification.md)
records WQ-2 and amended WQ-3 as met, WQ-1 as excluded (not passed), and the full
canary identities; WQ-4 remains pending. Backend configuration must be
restored and the actual restored host verified. Configured modern with inbox
fallback, fixtures, Sent status and one successful canary cannot discharge these gates.

### Activation after qualification and independent Final/Full Review

1. Record confirmed land of the reviewed implementation and its publication SHA.
2. Advance the canonical source, perform canonical restart and /api/version
   verification against that SHA. Never deploy/restart from the Code worktree.
3. Serialize affected dispatches; re-read role/card pins, `/api/runner-defaults`,
   `/api/session-runners`, pipeline and host occupancy. Save complete old pin rows.
   Perform the approved Debug pin write and readback, checking scope, strength,
   provenance, aliases and order. Keep Review unless an authorized drift correction
   is required. Do not overwrite unrelated exceptions or newer edits.
4. Confirm bundle stamp and idle-gated refresh of the standing orchestrator;
   inspect its composed stamp and `BundlesOutOfDate`. Audit only the relevant
   custom append for an old Windows exception. Notify is not composition evidence.
5. Require WQ-4 complete receipt and release from Windows Debug with no kind,
   level or bypass override. Record acceptance, then commission SourceLanding PCs.

The following write is for the activation owner **after** the gates, never a
Code test, tracker tick or automatic fleet migration:

```powershell
scripts\antiphon.cmd routing-pin get --role Debug --json
scripts\antiphon.cmd routing-pin get --role Review --json
scripts\antiphon.cmd routing-pin set --role Debug --provenance Human --strength Required --candidates 'Grok/High,ClaudeCode/High' --reason 'CARD-1011: qualified Windows Grok; approved role-wide Debug policy, Grok first and Opus fallback.'
```

Read both pins back after the write. If activation fails, pause new affected
dispatches and restore only this activation's saved pin edits after checking
for newer writes. Restore backend settings canonically and verify the actual host.
Source rollback requires a reviewed revert, normal land/restart and policy refresh.

### Explicit startup recovery

Startup failure requires explicit authorized recovery; do not retry Grok automatically.
Preserve task/session/failure-code and the bounded named startup capture before
recovering. The authorized recipe keeps `--role Review` or `--role Debug`,
`--platform Windows`, `--kind ClaudeCode --level High`, and no --ignore-routing-pin.
Explicit kind narrows to that already-listed fallback; a conflicting card pin
needs an operator decision. Exhausted availability produces durable Blocked after
normal placement, subject to the independent admission rules above. Startup
failure does not promise a new automatic retry or authorize login/settings changes.
See [agent kinds](agent-kinds.md#5-grok-xai-grok-build-tui) for `screenReason` and
capture diagnosis; captures and screen redraws do not prove recipient delivery.

## 2. Tiers

The role sets the model. Do not override without a reason stated in the goal.

**Stage vs helper.** `Investigate`, `Plan`, `TestDesign`, `Code`, `Mutation`, `Review` are pipeline **stages**
(`AgentTaskRoles.IsStage`, §1) — each carries its own `server/Bundles/stage-*.md` standing-rules
bundle and is expected to close with the `--- next stage ---` block. Every other role is a
**helper**, dispatched *inside* a stage to answer one narrow question (a red test during Code, a
conflict left by a worktree task, a docs slice); it carries no stage bundle and the handoff block
is optional for it (typically `next: none` when present at all).

| Role | For | Tier |
|---|---|---|
| `Investigate` | confirm a card's root cause before any fix is designed — evidence only, no fix design (stage) | opus (escalate fable) |
| `Plan` | decompose, design, choose an approach (stage) | fable |
| `TestDesign` | write the `## Verification design` section for a landed plan — separate dispatch for `complexity:hard`/`medium`, folded into Plan for `easy` (stage, same tier as Plan) | fable |
| `Code` | write or change code; implements tests and runs ordinary V/R; commits/pushes then hands off ordinary Review (stage) | opus (override `--level High`) |
| `Mutation` | post-land PCs and missing-control discovery in a fresh SourceLanding snapshot (stage) | Low |
| `Review` | ordinary read-only pre-land review for every complexity; judges implementation, ordinary evidence and pending PC design (stage) | fable |
| `Debug` | find out why something is broken | opus |
| `Coverage` | check what a change missed | opus |
| `Merge` | resolving a conflict left behind by a worktree task (auto-spawned after TryMergeBackAsync fails, rarely dispatched by hand) | opus |
| `Docs` | prose, markdown, comments | sonnet |
| `Commit` | git plumbing, and the CARD-0527 settle child that commits a Shared task's leftover dirty paths through `POST /api/agent-tasks/{id}/commit` | sonnet |
| `Test` / `Deploy` | RUN a thing and report what happened | haiku |

Code owns implementation and ordinary V/R; ordinary Review follows before land. Post-land
Mutation owns all deliberate PCs/variants and missing-control discovery in an independent
snapshot, freeing the Code role slot for another card. See docs/mechanical-pc-contract.md. Commission binding-only at explicit Frontier, then eligible mechanical-execution at Low; one open Mutation per O.

There are two supported Mutation producers (CARD-0604 D-17/D-19). The default is Windows local
inherited execution (`windows-job-v1`). The persistent server2 runner is the other:
`scripts/antiphon delegate create --role Mutation --runner server2 --worktree --source-landing <operation>` creates the
verification snapshot on the runner at the exact landed sha and runs the battery inside a
root-owned cgroup the session cannot leave (`linux-cgroup-v1`). The nested Docker daemon inside
that runner is still never an executor: the placement shim clears the tracked tree's supplementary
groups, so a Mutation session cannot reach the nested socket at all.

### Commit on settle

A Succeeded Shared task's own footprint is committed in-process at settle through `GatedCommitService`
(ignore-rule gate, no push) unless `--no-commit` / `commitOnSettle=Never`, the project column, or
`Delegation:CommitOnSettle` turns it off. Unattributable dirty trees spawn a Commit-role child
routed by the live pin. Worktree merge-back uses the same gate.

A `CommitRecoveryStarted` event is the durable obligation saved before the gate mutates Git; it is
resolved by a `CommitRecoveryNotNeeded` or `CommitRecoveryAbandoned` event naming it, or by a later
`Committed` event (CARD-0547, `CommitRecoveryObligations`). `CommitFailed` resolves it only after
the settlement history search proves no commit exists. While an obligation is unresolved the
overdue watchdog and the dead-session reconciler hold the task for up to
`Delegation:CommitRecoveryHoldMinutes` (default 720; `<= 0` disables the hold) so the report
re-hand can record `committed:`; past the hold they fail it, write `CommitRecoveryAbandoned` by
name, and the parent's note carries `git=commit-recovery-abandoned:<id8>` plus the `git log` recipe
(the commit, if any, is local and unpushed). Retry/reroute/escalate refuse with 409
`commit_recovery_pending` unless `/retry` is sent `{"abandonCommitRecovery":true}`. The attention
feed shows the hold as `CommitRecoveryPending`. The Commit-child audit reads trailers through Git's
parser (`GitWorkspaceService.ReadTrailersAsync`), so any `trailer.separators` spelling is accepted
and body prose is not.

The identity search behind every one of those reads is two `git log` legs and never `--reflog`
(CARD-0527: the full reflog walk cost 74-135s in a many-worktree checkout and blew the git budget
on every settle since go-live): `log --all …` for every ref, then `log --walk-reflogs HEAD …` for
every commit this checkout's HEAD has pointed at within reflog retention, which is what still finds
a gated commit whose branch was deleted. The reflog leg is skipped on a validated unborn HEAD.
When that search, the repository inspection or `status` is unavailable AND no unresolved obligation
or already-found settlement commit says a commit may exist, the settlement degrades instead of
re-handing forever: the task settles once with `uncommitted:N (history search unavailable)`,
`uncommitted:N (repository inspection unavailable)`, `commit refused: status inspection unavailable`
or `no commit needed (status inspection unavailable)`, plus the usual `Report names N file(s) still
uncommitted in the shared checkout:` Warning event; no commit is attempted and no Commit child is
spawned. With an obligation the CARD-0547 hold is unchanged. On the Worktree side a successful
gated commit whose receipt is not yet readable no longer fails the merge-back: the merge proceeds
and the outcome detail carries `gated commit receipt pending (operation <id>)`.

### Default stage shape by complexity (CARD-0352's `complexity:` label)

| Label | Investigate | Plan | TestDesign | Code | Review | Mutation after land | Dispatches |
|---|---|---|---|---|---|---|---|
| `complexity:easy` | if cause unknown | yes | folded into Plan | yes | separate | yes | 4 (+1 Investigate) |
| `complexity:medium` | if cause unknown | yes | separate | yes | separate | yes | 5 (+1 Investigate) |
| `complexity:hard` | unless diagnosed | yes | separate | yes | separate | yes | 5 (+1 Investigate) |

Hard/safety-critical labels affect Review depth, not placement. The operator may force folded
stages separate. Existing `land --verify <filter>` remains available. This is an explicit
caller workflow, not a parser-enforced transition graph or automatic dispatch engine.

**Two different "Verify"s, never renamed.** `AgentTask.Stage : OrchestrationStage?` (CARD-0272:
Rebase/Verify/Cleanup/Review/FollowUp/Deploy) is the **landing-step** outcome `land` records into
`StageOutcomes` — its `Verify` is "did the build/test step of a land pass." The pipeline's Verify,
above, is a different question — "did the delegated work do what it claimed" — answered either by
Code's ordinary V/R, mandatory pre-land `Review`, and post-land Mutation's deliberate PCs. Same English word, two
axes (`AgentTask.Stage` vs `AgentTask.NextStage`); neither is renamed to disambiguate, so read the
column, not the word.

**WIP defaults (CARD-0146 D7, CARD-0533, operator ruling 2026-10-01).** Four per pipeline stage
and six tasks on server2 across all stages are orchestrator defaults, not server configuration.
The 2026-09-01 reading that plan-side stages share one slot is superseded: they run concurrently,
each in its own worktree. Code is fed to its depth cap (in flight + queued + ready); Plan toward
Code holds at that cap and resumes below it. Alternate one complex/UI card with one medium/simple
card, and prefer GitHub-linked cards. Feed depth and alternation are advisory. CARD-0147's
create-time gate is the hard stop: `MaxOpenTasks` defaults to 6 per project scope across all
runners, counting Queued, Dispatched and Working non-specialist tasks but not Blocked ones. Its
live value is exposed only in a 409 `concurrency_limit` response, `axis: absolute`.
Blocked is outside MaxOpenTasks and still occupies a runner seat. A Blocked session keeps its runner seat until parking releases it. At capacity, read GET /api/session-runners/{id}/slots. orphan=true is not a count of free seats: it marks a seat with no live desktop session or no owner task, and a live Blocked child reads orphan=false with its park field. Answer or cancel each Blocked child.
An accepted Reply changes a live Blocked task to Working; it does not itself free the runner seat. Use `continue` only for a Blocked question with standing authority; `refine` returns 409 on Blocked. While parking is disabled, do not assume an automatic release deadline.
The role gate
uses the effective dispatch-concurrency policy (CARD-0505). A fresh database imports
`Delegation:RolePolicy:<role>:RecommendedInFlight` and `Delegation:MaxOpenTasks` once; later
values come from `GET/PUT /api/dispatch-concurrency` and the project route, or the Settings →
Concurrency tab ([below](#concurrency-settings-tab-card-0506)), not from a restart.
The import defaults are Code 2, Review 2 and other named roles 1, mode `LegacyOpen`.
`SeparateQueues` is an explicit opt-in. Read effective values, occupancy, hosts, runners and runner defaults from the
effective-settings route, `GET /api/agent-tasks/pipeline?projectId=<id>` (CARD-0881), before
dispatching; the lower of that role limit and the operator's four-task default applies. Its
`hosts` block reports each host's `effectiveLimit`, `inFlight` and `remaining`; `runners` reports
capacity, occupied seats and eligibility; `runnerDefaults` reports the global and per-kind runner
defaults, with no platform default. CARD-0505 stores the dispatch limits at runtime.
There is no enforced server2 six-task cap beyond its seats unless a host budget is set.
An operator can set
`PUT /api/hosts/server2/budget` with `{ "maxInFlight": <n>, "reason": "<why>" }` to hold excess
new dispatch (`hostBudget`); the orchestrator does not write it on its own initiative. The
desktop delegated-task cap `MaxConcurrentTasks` defaults to 2 and does not
count phone-home seats. Antiphon's role and absolute 409 limits and dispatcher limits are the
hard ceiling. On 409 defer; `--ignore-concurrency-limit` is allowed only for the existing absolute-axis
case with no same-stage occupant, and only when `population` is `open` and `canOverride` is true.
The full rule set is §1's standing pipeline policy.

**A `Test` agent runs and reports. It does not repair.** The boundary, stated so it is not a matter
of taste:

| Allowed at `Test` (haiku) | Escalate to `Debug` (opus) |
|---|---|
| Run a suite, report pass/fail counts and the failing names | Explain *why* something failed |
| Re-run a failure **in isolation** to establish flaky-vs-real | Change any production or test code |
| Re-run at a known-good commit (stash / worktree) to establish pre-existing-vs-caused | Widen a timeout, loosen an assertion, add a retry |
| Bisect by re-running | Decide a failure is "expected" and move on |

Isolating an error is narrowing *where* it lives; fixing it is deciding *what is wrong*. The first
is cheap and mechanical, the second is the expensive judgement this tiering exists to buy. A haiku
agent that starts editing a test to make it pass is the worst possible outcome — it is the exact
instinct that left a live 64 KB-truncation reproduction red for weeks by treating a real defect as a
flaky test.

Say this in the brief explicitly; do not assume the role name carries it.

<a id="runner-placement"></a>
**Runner defaults are not model pins.** Read `GET /api/runner-defaults` and `GET /api/session-runners`
when a fresh task needs a host. Normally omit `--runner`; the runtime default places the task.
Omit `--platform`: a follow-up inherits its predecessor's platform and
a stage inherits the card's platform, else the task is unpinned (`Any`) and the runtime default places
it. To unpin a stage on a pinned card pass `--platform Any` explicitly. Pass a specific platform only
when that piece of work requires it: a test, tool, behaviour or OS-specific API; path or line-ending
handling; file locking; process or terminal behaviour; an OS-only test or probe; or evidence meaningful
only on that OS. Habit, a stage name, "Review always on X", or preferring the current host are not
requirements. If one part is OS-specific, scope a platform-pinned task to just the OS-specific part
with its own filter and budget; leave the rest unpinned. A pipeline tick never writes defaults.
A user-requested settings change is `GET` then `PUT /api/runner-defaults` with the current
revision, a reason, and Human provenance.
`Delegation:DefaultRunnerId` is import-only after the first runtime revision.

**The matrix governs an ordinary Worker dispatch; a pin is the exception.** For role-wide routing,
write the role × complexity matrix with `scripts/antiphon complexity-chain` or the Routing tab.
An ordinary Worker create without an explicit kind/level, standing agent or model-disable bypass
uses `Delegation:DefaultComplexity` (shipped `Medium`) when a role, any-role or config row resolves.
RolePolicy supplies the fallback when that row is unset. A Required pin with candidates can
override the row; a Preferred pin prepends candidates. Escalation, timeout and WIP remain RolePolicy settings.
Kind and level pairs resolve through the [model ladder](agent-kinds.md#3-model-levels).
Codex Frontier candidates resolve to `gpt-6.3-astra`.

| Behaviour | Named test | What it asserts or does not cover |
|---|---|---|
| A plain Worker uses the default-tier role row; an unset row uses RolePolicy | `MatrixDefaultComplexityCreateTests.A_plain_create_walks_the_role_row_at_the_default_tier`, `An_unset_row_keeps_the_role_policy_path` | Plan/Medium selects Codex/Frontier and stamps Medium; unset Plan leaves Complexity null |
| An any-role Medium row stamps every non-specialist Worker role, including the Commit and Merge children, subject to the explicit-ask, agent and Required-pin exclusions | `MatrixDefaultComplexityCreateTests.The_stamp_predicate_excludes_specialists_orchestrators_agents_explicit_asks_and_ignore_model_disabled`, `The_settlement_commit_child_takes_the_commit_row`, `The_server_created_merge_child_takes_the_merge_row`; `ComplexityChainRoleHttpTests.Get_role_Plan_returns_effective_resolvedFrom` | Predicate exclusions, role-cell child stamps and Plan's any-role fallback are tested separately; a 14-role any-role dispatch sweep is not covered by these tests |
| Explicit kind/level bypasses the default row with a warning; an explicit complexity combined with kind/level is refused | `MatrixDefaultComplexityCreateTests.An_explicit_kind_is_not_stamped_and_warns`; `ComplexityCreateTests.Explicit_kind_plus_complexity_is_422` | An explicit kind leaves Complexity null and names the bypassed cell; explicit kind plus complexity is 422 |
| Required pin candidates replace the cell; Preferred candidates precede it | `ComplexityEffectiveComposeTests.A_required_pin_replaces_the_cell_and_sources_pin`, `A_preferred_pin_prepends_and_sources_pin_plus_chain`; `RoutingPinCandidateCreateTests.Required_list_plus_complexity_bypasses_the_chain` | Literal effective lists and sources; the Required list is walked instead of the chain |
| A candidate-free Required pin leaves the chain selecting | `ComplexityRoutingComposeTests.A_required_pin_without_kind_or_level_does_not_bypass_the_chain` | The composed list retains chain candidates |
| A failed default-tier chain read creates the task on RolePolicy with a warning; with an explicit complexity it fails (CARD-1278) | `MatrixDefaultComplexityCreateTests.A_default_tier_create_whose_expiry_sweep_loses_every_race_is_created_with_the_warning`, `An_explicit_complexity_create_whose_expiry_sweep_loses_every_race_still_fails` | An expiry sweep that loses its 3 attempts: Queued with `Routing read failed (DbUpdateConcurrencyException); using today's path.` and no stamp; the explicit `Medium` create throws and saves no task. HTTP status mapping is in [the API doc](antiphon-api.md) sweep table |
| A held single Required target is refused; the unpinned exhausted default row becomes Blocked | `RoutingPinCandidateCreateTests.Required_single_candidate_held_is_still_409_model_disabled_with_coda`; `MatrixDefaultComplexityCreateTests.An_exhausted_default_row_blocks_with_the_cell_name` | 409 `model_disabled` for the single pin; Blocked with the cell named for the exhausted default row |
| A standing-agent pin is displayed as agent-bound | `ComplexityEffectiveHttpTests.Get_role_view_reports_an_agent_only_stage_pin_as_agent_bound` | `source: agent`, empty candidate list, `governsDefault: false`, and a withholding reason |

`scripts/antiphon delegate create --pin` records a card exception. Read `scripts/antiphon complexity-chain get --role <R>` to see the
stored row and effective overlay. On routing exhaustion, relay the result to the operator for a
Retry, explicit Reroute, Cancel or hold change; do not pick a kind yourself.

**Required forbid-only pin over a one-candidate row (CARD-1271).** A forbid-only Required pin
leaves the row selecting, so a one-candidate row produces a single target, not a walk
(`RequiredSingleCandidateRefusalTests` V-1 asserts `walked: false`). These witnessed shapes are
refused with a 409 and no task row (each test asserts zero rows):

- held: `model_disabled`
- forbidden by the pin: `routing_pin_forbidden`
- quota-limited: `subscription_quota_low`
- an Orchestrator with an explicit complexity whose one candidate is Codex: `routing_exhausted`

Witnesses are the five refusal methods of `RequiredSingleCandidateRefusalTests`, including a held
ClaudeCode Orchestrator (`model_disabled`, not `routing_exhausted`). They use an explicit Hard row
for the Orchestrator cases and a default Medium row for the others. The class's sixth method is a
control: for an Orchestrator, the walk chooses one available ClaudeCode row and the task is
created on it. That create takes the `routingWalk.Chosen` branch of `AgentTaskService.CreateAsync`, not the arm.

**Operators read routing at `/settings?tab=routing`** (CARD-0333): the global
Routing settings tab shows live model availability, best-effort subscription-usage observations
(explicitly provider/profile-level, never a per-model quota, and "Unknown" rather than a guessed
number when monitoring is off or no sample exists), runner defaults, the Role policy section, the
active stage-wide/card pins with the Required/Preferred wording above, and the effective
(role × complexity) matrix with inline Configure/Clear. It is the read path for diagnosing "why did
this route where it did," not a new way to change RolePolicy or to control a running session.

**Role policy section and delegate modal level (CARD-0097).** Data: `GET /api/role-policy` (its
block in [antiphon-api.md](antiphon-api.md)). RolePolicy is the `Delegation:RolePolicy`
configuration section; pins: `scripts/antiphon routing-pin` and `/api/routing-pins`.

| Behaviour | Test (runner, file) | What it asserts |
|---|---|---|
| Section order and heading | Vitest `C097 V10 section-order`, `client/src/features/settings/RoutingSettingsTab.test.tsx` | `runner-defaults-section` precedes `role-policy-section`, which precedes `routing-matrix-row-any`; heading `Role policy` |
| Rows come from the route, in route order | Vitest `C097 V08 rows-from-dto-not-mirror`, `client/src/features/settings/RolePolicySection.test.tsx` | a 15-row fixture with an unknown role renders 15 `role-policy-row-*` rows; Mutation shows `ClaudeCode/Low (haiku)`, not `Frontier`; Custom shows `not configured`; TestDesign precedes Mutation |
| Default column label | Vitest `C097 V05 <case>`, `client/src/features/settings/rolePolicyModel.test.ts` | `null-kind-low` (kind null, alias `haiku`) → `ClaudeCode/Low (haiku)`; `configured-kind-undefined` (kind null, alias `""`) → `unknown/Medium ()`; `not configured — DefaultLevel High (opus)`; `unknown` for a null level; `not configured — DefaultLevel unknown` |
| Escalate and Timeout columns | Vitest `C097 V24 <case>`, `client/src/features/settings/rolePolicyModel.test.ts` | `High (manual)`, `—`, `Frontier after 7 min quiet`, `240 min`, `off` (timeout 0) |
| `Effective next create` column label (a projection of `effective`, not a create result) | Vitest `C097 V06 <case>`, `client/src/features/settings/rolePolicyModel.test.ts` | `Required Human pin → Codex/Frontier (gpt-6-astra)`; `default → ClaudeCode/Low (haiku)`; candidate-free pin → `no candidate (agent-only or forbid-only; see the pin)`; unknown source → `unknown` |
| Stage pin column | Vitest `C097 V25 stage-pin-column-and-effective`, `client/src/features/settings/RolePolicySection.test.tsx` | Plan pin shows `Required Human pin`, numbered candidates with availability and the reason; both next-create lines read `Required Human pin → ClaudeCode/Frontier (fable), skipping held gpt-6-astra` (CARD-1250); an unpinned row shows `—` |
| Route failure stays inside the section | Vitest `C097 V09 role-policy-failure-keeps-siblings`, `client/src/features/settings/RoutingSettingsTab.test.tsx` | 500 → `Could not load role policy.` in the section; availability, runner defaults and matrix still render |
| Section has no editor; its copy names `scripts/antiphon routing-pin` as the pin writer | not covered by a test | — |
| Delegate modal preselects the role-policy level | Vitest `C097 V16 server-level-preselects`, `client/src/features/delegations/DelegateModal.test.tsx` | Mutation row `High` → `tier-High`, `delegate-tier-source-rolePolicy`; create body `modelLevel: null` |
| An `effective.source` `pin` level wins in the modal | Vitest `C097 V17 stage-pin-wins`, same file | Plan row with `level` `Frontier` and a Required ClaudeCode/High single pin → `delegate-tier-source-pin`, `tier-High`, no `tier-Frontier` |
| Route failure discloses unknown routing | Vitest `C097 V18 route-failure-discloses-unknown`, same file | 500 → `delegate-tier-source-unknown`, no `tier-Low` promise; Delegate enabled after typing a goal |
| Null policy level falls back to `AGENT_TASK_ROLES` | Vitest `C097 V30 undefined-policy-level-falls-back-to-constant`, same file | Mutation `level: null` → `delegate-tier-source-fallback`, `tier-Low` |
| Sub-orchestrator floor depends on server configuration | Vitest `C097 V27 orchestrator-floor-is-a-server-setting`, same file | Sub-orchestrator + Mutation (`Low`) → exact unknown-floor text and no High/Low badge |
| A withheld role-policy target falls back to `AGENT_TASK_ROLES` | Vitest `C1234 unsupported-policy-kind-falls-back-to-constant`, same file | Mutation `level High`, `kind Raw`, `effective` target null → `delegate-tier-source-fallback`, `tier-Low`, no `tier-High` |
| Project setup names the default tier only when it is a model level | Vitest `C1234 delegation step names the default tier only when it is a model level`, `client/src/features/settings/ProjectSetupModal.test.tsx` | `Medium` → `default Medium tier.`; missing, null or 999 → `default tier unknown.` |

The next-create previews combine role policy, the active stage pin and the role's effective
complexity cells. A one-slot pin composition bypasses the matrix, including a Preferred pin that
deduplicates against policy. Other eligible Workers walk the configured default tier; pin-list
walks without a row filter kinds, stage forbids, holds and quota. Orchestrator walks accept
ClaudeCode and retain the walked level. Single targets can be refused with 409. This includes a Required forbid-only pin with one
default-row candidate: held, quota-limited or forbidden means refusal (V17 D1; V21), even when
the row came from any-role or config. Other exhausted row/list paths become Blocked under
the UI defaults (V3, V15, V17 exhaustion controls). The configured single-target Orchestrator floor is absent
from the reads, so levels below Frontier are shown as unknown. Missing candidate availability,
partial targets and standing-agent details are disclosed as server dependencies. availableNow
includes the null-owner quota gate; a held single target may mask quota, whose create-time check
runs first. These are 15-second snapshots, without card pins or an admission reservation.
Vitest C1250 V17's 58 server-cited rows and V18–V21's exact modal assertions bind the repair;
V1–V16 and C097 V25 bind the existing paths. See the
[repair plan](superpowers/plans/2026-10-14-card-1250-next-create-preview-plan.md).

For card-origin Hand back or a possible CARD-<digits> binding in the derived title, the modal
displays “unknown — a card pin may apply; routing depends on the server” with no target badge.
Identifier boundaries are exact for ASCII neighbours. A non-ASCII neighbour counts as a
possible boundary because browser and server Unicode tables can differ, so this can show
unknown when the server would not bind (C1250 V22 Unicode drift and ASCII controls).
Title derivation and explicit-card context are also covered by C1250 V22;
V23 covers Hand back, goal edits and the card-free control. Bare #N in a goal does not bind;
an explicit API card field can use #N. The Settings column assumes a card-free create.
The modal admission note names card pins, standing-agent details, quota, holds, provider sign-in,
concurrency, workspace and runner conditions as server dependencies (V24).

**Stage pins and the matrix:** the matrix row can show candidates a stage pin keeps out of use.
Read the live pins with
`GET /api/routing-pins?role=<Role>` or `scripts/antiphon routing-pin get --role <Role>` (or
`/settings?tab=routing`) before assuming the matrix is misconfigured. Clearing a pin, or
downgrading it from Required to Preferred, is an operator decision made through
`scripts/antiphon routing-pin`; CARD-0333's matrix UI is read-only for pins.

**Matrix cells with a failed read (CARD-1258, CARD-1270).** A role cell's effective view reads
the stage pin, the chain, the chain metadata, a standing agent's label and each candidate's
availability; a failed part appends `<part> read failed (<type>)` to the cell's alert. The cell
renders a value derived from a failed read as unknown, not as a definite candidate list or
`then this row`. Values from reads that succeeded stay definite, with one exception: after a
failed stage-pin read an own, inherited or configuration origin and the stored candidates are
hidden although the chain read succeeded, because the unread pin can override them (C1258 row
below); an Unset cell keeps `Stored cell: unset`, which the successful chain read established
(C1258 `Unset` rows). The Configure editor still
opens with those stored values; its save writes only the stored row (V-2 `stage pin` editor rows).
The PUT replaces the whole row (a blank reason stores the default `<cell> chain` label, a null
expiry stores none), so the editor asks for an explicit overwrite before it writes over a value it
could not read.

A read that has not returned is not a value either. React Query 5 reports an offline query with
no data as pending and paused (`isLoading` false, no data, no error), so each section of the
Routing tab keys on the pending state: it shows `<subject> loading.` or
`<subject> unknown (read paused offline).` in place of its values, its empty text or a failure,
the matrix builds no Any role row and offers no Configure without the list, and a role row
offers no Configure while its own read is pending. An editor opened from a role cell disables
Save and Clear while that cell's read is pending again (C1270 D-1 rows below).

| Behaviour | Test (runner, file) | What it asserts |
|---|---|---|
| Each read of the Routing tab in each query state: loading, paused offline, failed, refetch failed, fetching with stale data, success with an empty result, success | Vitest `C1270 D-1 $read read $state`, `client/src/features/settings/RoutingSettingsTab.test.tsx` | 62 cases over the list, Plan role row, routing pins, availability, usage, role policy, runner defaults, revisions and session runners reads; each asserts the React Query state it reached, its own loading, paused or failure text and no other, the populated values only on success or while a refetch is in flight, the empty text only on an empty success, and Configure only on success |
| Offline from the first render, then reconnect | Vitest `C1270 D-1 offline from the first render shows no value and sends no PUT after reconnect`, same file | availability, usage, role policy, runner defaults, runner catalogue and matrix show their paused text; no `Unset`, `dispatch blocks`, empty text, `Could not load`, Any role row or Configure; after reconnect the cells load and no PUT or DELETE is sent |
| An editor whose role-cell read is pending again | Vitest `C1270 D-1 editor whose cell read returns to pending blocks %s until the read loads`, same file | `Save and Clear are disabled until the cell's read loads: Plan effective cells unknown (read paused offline).`; Save and Clear override disabled; both enabled after the read loads; no write sent |
| Pending-read labels | Vitest `C1270 D-1 pending read label <case>`, `C1270 D-1 routing pins read label <case>`, `routingSettingsModel.test.ts` | loading, paused offline and pending-idle texts; null once the read loaded, also while a later refetch is paused |
| Clear override after a failed chain read words the cell as unknown | Vitest `C1270 D-2 clear copy after a chain read failure falls back to <fallback>`, `routingSettingsModel.test.ts`; `C1270 D-2 clear confirmation after a chain read failure on <tier>`, `RoutingSettingsTab.test.tsx` | `Clearing Plan/<tier> deletes this cell's own rule, with its reason and expiry, if one exists; its current value is unknown (chain read failed (…)). Without an own rule this cell …`; no `currently replaces` |
| Clear override after a failed chain metadata read names the unread reason and expiry | Vitest `C1270 D-2 clear copy after a chain metadata read failure names the unread reason and expiry (<fallback>)`; `C1270 D-2 clear confirmation after a chain metadata read failure on <tier> names the unread reason and expiry` | the confirmation adds `The stored reason and expiry are unknown (chain metadata read failed (…)); clearing deletes them with the row.`; Clear itself stays behind `Confirm clear` without the overwrite checkbox |
| A failed stage-pin read on an Unset cell | Vitest `C1258 V-2 stage-pin failure on an Unset cell keeps Stored cell: unset <tier>`, `RoutingSettingsTab.test.tsx` | `Effective routing unknown` and `Stored cell: unset`; no RolePolicy candidate, other origin or `dispatch blocks` |
| Every displayed cell field against each failed read, with a Preferred and a Required pin, on the default and a non-default tier | Vitest `C1270 V-2 $read read failure with a $strength pin on $tier`, `client/src/features/settings/RoutingSettingsTab.test.tsx` | 32 cases: literal label, candidate, stored-origin, provenance, reason, expiry, availability, alert, banner and Configure texts, and the definite texts that must be absent |
| A failed stage pin read makes the route unknown for every source | Vitest `C1258 V-2 stage-pin failure suppresses route promises $source/$tier`, same file; `C1258 V-1 stage-pin failure $source/$tier`, `routingSettingsModel.test.ts` | `Effective routing unknown`; no effective or stored candidate and no stored origin |
| A failed chain read under a Preferred pin is unknown; under a Required or standing-agent pin the route stays definite | Vitest `C1270 V-1 effective label <case>`, `client/src/features/settings/routingSettingsModel.test.ts`; the V-2 `chain` rows | Preferred: `Effective routing unknown` with no candidate list, also when the default tier appended RolePolicy; Required: `Required Human pin → Codex/Frontier (gpt-6-astra)`; both `Stored cell: unknown (read failed)` |
| A failed chain or chain metadata read shows the omitted reason and expiry as unknown | The V-2 `chain` and `chain metadata` rows | `Provenance, reason and expiry unknown: chain read failed (…)` or `Reason and expiry unknown: chain metadata read failed (…)`; the stored reason and `Expires` line are not rendered |
| A failed availability read is unknown, not unavailable | Vitest `C1270 V-1 availability <case>`; the V-2 `availability` rows | `availability unknown: availability read failed (…)`; a held reason or free text mentioning the marker renders unchanged |
| A failed standing-agent read names the agent id with `(name unknown)` | `C1270 V-1 effective label <case>`; the V-2 `standing agent` rows | A missing agent keeps `(unavailable)`; a failed read does not |
| A failed routing-pins or role-policy read leaves the cell definite | The V-2 `routing pins` and `role policy` rows | Cell texts match the no-failure row; the section shows its own failure text |
| A failed chain or chain metadata read hides a stored reason the response still carries | Vitest `C1270 V-2 $read read failure beside a stored reason on $tier` | The unknown line is shown; no `Plan cell` and no `Expires` in the cell |
| A standing-agent pin with a failed chain read keeps the agent route | `C1270 V-1 effective label required-standing-agent-with-chain-read-failure`, `preferred-standing-agent-with-chain-read-failure`; Vitest `C1270 V-2 standing agent pin with a chain read failure keeps the agent route with a $strength pin` | The agent label stays definite; `Stored cell: unknown (read failed)` and the provenance, reason and expiry unknown line |
| The Configure editor after a failed chain or chain metadata read | Vitest `C1270 V-2 editor after a $label read failure on $tier`, `RoutingSettingsTab.test.tsx` | Chain: `Current value unknown (chain read failed (…))…`, no candidate row, empty Reason and Expires, Save and Clear override disabled until `Overwrite the unread stored cell…` is ticked, then one PUT. Chain metadata: the read candidates, `Stored reason and expiry unknown (…)…`, empty Reason and Expires, Save disabled until `Overwrite the unread reason and expiry…` is ticked, then a PUT with null reason and expiry. Controls (none, stage pin, availability, standing agent): stored candidates, reason and expiry, no checkbox |
| Routing pins loading, failed, or stale after a failed refetch | Vitest `C1270 V-2 routing pins %s` | Row `Stage and card pins loading.` or `Stage and card pins unknown (routing pins read failed: …)`; card list `Card-specific pins loading.` or `Card-specific pins unknown (…).`; no banner, card-pin count, card pin or `No card-specific pins` |
| Runner-defaults history and runner catalogue reads | Vitest `C1270 V-2 runner defaults history read %s`, `C1270 V-2 runner defaults catalogue read %s`, `RunnerDefaultsSection.test.tsx` | `History unknown (revisions read failed: …).` or `History loading.` in place of `No revisions yet.`; a stored runner reads `<id> · catalogue unknown`, not `missing from catalogue` |

**A Preferred stage pin on an unset non-default tier lists the pin alone.** The effective view
appends RolePolicy after a Preferred pin only on the default tier; on another tier an explicit
`--complexity` walk has an empty row after the pin, so the cell's `then this row` adds no
candidate and an unusable RolePolicy is not diagnosed
(`ComplexityEffectiveComposeTests.A_preferred_pin_on_an_empty_cell_appends_policy_only_for_the_default_tier`,
`A_non_default_preferred_pin_does_not_report_an_unused_policy_as_unlaunchable`;
`ComplexityEffectiveHttpTests.A_preferred_pin_on_empty_tiers_exposes_policy_only_on_the_default_tier`).

**Complexity chains (CARD-0090, CARD-0332, CARD-0097).** Pass `--complexity Hard|Medium|Easy` when the work's hardness
should pick (kind, level) from an ordered fallback list, instead of an explicit `--kind`/`--level`.
The list is a sparse (role × complexity) matrix: the walk reads the role cell, then the any-role
chain, then the config default. Exhaustion follows the refusal/Blocked rules below. Without `--complexity`, an ordinary Worker uses the
configured default tier when a row resolves, or RolePolicy when it does not (tests above).
Combining `--complexity` with `--kind` or `--level` is 422 (`ComplexityCreateTests.Explicit_kind_plus_complexity_is_422`).
Config defaults ship empty; write the live lists with `scripts/antiphon complexity-chain set` (`--role Plan` for
a cell, omit `--role` for the any-role row). When the chain
is exhausted, a Required pin with one effective candidate applies single-target 409 checks
(V17 D1). Otherwise the task is **Blocked** (or 409 `routing_exhausted` with `--refuse-if-exhausted`):
**relay that to the operator; do not pick a kind yourself.** A human answers with Retry,
`scripts/antiphon delegate reroute <id> --kind … --level …`, Cancel, or by clearing a hold. Auto-resume onto
an already-listed candidate when capacity returns is executing the instruction, not a new guess.
A usage-wall reroute is ordinary work on the new candidate: the walled session's capacity wait
ends with the session, and the requeued row dispatches on the next tick unless the new candidate
is itself held (CARD-0481).

**Role-wide writes and stage-pin removal (CARD-0097).** Read the effective view explicitly before
and after a row write that clears a pin:

```powershell
scripts\antiphon.cmd complexity-chain get --role Review
scripts\antiphon.cmd complexity-chain set --role Review --complexity All --candidates Codex/Frontier --clear-stage-pin
scripts\antiphon.cmd complexity-chain get --role Review
```

`--clear-stage-pin` deletes the whole stage pin, including its forbidden list, dates and agent
assignment. It performs no automatic effective read-back. Inspect those fields before choosing
the clear; the two `get --role` commands above are operator work.

| Behaviour | Named test | What it asserts or does not cover |
|---|---|---|
| Three cell writes precede the stage-pin DELETE | `ComplexityChainScriptTests.ClearStagePin_deletes_the_stage_pin_only_after_three_2xx` | Exact Hard/Medium/Easy PUTs, pin lookup, then DELETE by id; the card pin and another role's stage pin remain; no effective read-back request |
| Partial writes leave the stage pin in place | `ComplexityChainScriptTests.ClearStagePin_is_skipped_when_a_tier_failed` | A failed tier stops the sequence before the pin clear |
| `--clear-stage-pin` needs a named role and `--complexity All` | `ComplexityChainScriptTests.ClearStagePin_requires_All_and_a_named_role` | Invalid combinations exit before HTTP |
| GET prints the effective overlay | `ComplexityChainScriptTests.Get_Role_prints_the_effective_line` | Literal effective line from the role-view DTO |
| Operator compares the effective view before and after clear, including forbidden aliases, dates and agent assignment | not covered by a test | Manual acceptance; the command test uses a pin id and checks deletion, not a field-rich live pin |

**Generated matrix instructions (CARD-0097).** The server projects the matrix into section 5 of
`ANTIPHON_ORCHESTRATOR_INSTRUCTIONS.md` and `GET /api/orchestrator-instructions`. Pins, model levels
and standing instructions become sections 6, 7 and 8. Activation needs a server build containing
S-F; inspect `/api/version` after the caller's restart.

| Behaviour | Named test | What it asserts or does not cover |
|---|---|---|
| The matrix names the default complexity and stage-pin overlay | `OrchestratorInstructionsRendererTests.Sections_render_caps_runners_defaults_holds_pins_levels_and_standing_lines`; `OrchestratorInstructionsRefreshTests.Covered_writes_each_regenerate_and_notify` (`routing-pin`) | Literal headings and sample role line; the live snapshot reflects the Code stage pin |
| A failed chain read is shown as unknown in the affected tier | `OrchestratorInstructionsRefreshTests.A_failed_chain_read_marks_the_affected_file_cells_unknown` | Hard, Medium, Easy and simultaneous failures on Plan; persisted file labels include `unknown (chain read failed)` within the 160-byte line cap; matrix elision still uses the route pointer |
| Regeneration reports unreadable cells and their recovery through the existing notice path | `OrchestratorInstructionsRefreshTests.A_failed_chain_read_notice_reports_unknown_and_recovery_reports_the_candidate` | One candidate-to-unknown notice; the same failure keeps revision/count unchanged; recovery sends the reverse transition and removes the file's unknown marker |
| A default-chain or stage-pin read fault makes the effective target and source unknown | `OrchestratorInstructionsRefreshTests.Failed_reads_are_unknown_in_file_and_notice_then_recover` (`chain-default`, `stage pin`); `A_failed_chain_read_notice_reports_unknown_and_recovery_reports_the_candidate` (Medium, simultaneous) | Literal source-to-unknown transitions in the direct delta and a separate bounded file detail; failure notices exclude `→ rolePolicy` and `→ unset` |
| Read faults stay distinct from observed empty settings | `Failed_reads_are_unknown_in_file_and_notice_then_recover` (12 rows in the preceding class) | Default/non-default chain, pin, availability, metadata, standing-agent, policy/local-budget, runner, runner-default, hold and pin-list faults, each row checking both the file and the notice; exception-type changes retain revision/count; recovery adds one notice with observed values. The configured default complexity remains Medium |
| Long previous values retain the unknown reason in the delta | `OrchestratorInstructionsDeltaTests.A_long_known_value_keeps_the_unknown_transition_reason_visible` | A 300-character effective value becomes unknown within the 120-character cap; recovery starts with the unknown-to-value transition |
| Combined unknown reasons retain the matrix byte cap and elision order | `OrchestratorInstructionsRendererTests.Unknown_matrix_details_keep_the_byte_cap_and_matrix_first_elision` | 14 short/combined-unknown rows; diagnostic lines stay within 160 UTF-8 bytes; comma-separated reasons are not candidate elisions; at full minus one the matrix collapses before the sample card pin |
| API and HTTP-guide routing pointers resolve to the owner heading | `OrchestratorInstructionsGuidanceTests.Routing_cross_references_resolve_to_an_existing_owner_heading` | Two API pointers and one HTTP-guide pointer name an existing bold paragraph heading |
| Role lines use up to three candidates per tier, then `+N`, and at most 160 UTF-8 bytes | `OrchestratorInstructionsRendererTests.The_matrix_section_is_bounded_per_line_and_elided_in_place_under_pressure` | 14 role lines with eight candidates per tier; line-byte limits and `+5`; at `full - 1` the matrix collapses in place while the card pin remains |
| Truncation order is matrix, card pins, holds, standing lines, runner features | The preceding renderer test; `Oversized_snapshot_truncates_in_priority_order_under_the_byte_cap` | Matrix first-step elision and the retained trailing cut-notice order; arbitrary snapshots fitting a universal body cap are not covered |
| Cell upsert and clear fire the existing settings signal once per saved write; a repeated cell body produces no new notice | `OrchestratorInstructionsRefreshTests.Covered_writes_each_regenerate_and_notify` (`complexity-chain`) | Signal reasons/counts, revision, file bytes, notice counts, clear and already-clear behavior |
| The notice arrives as a complete prompt | `OrchestratorInstructionsRefreshTests.A_cell_write_notice_is_received_as_one_complete_user_prompt_equal_to_its_queued_body` | One Sent queue row, one matching post-baseline UserPrompt, exact body, recipient version and 14 snapshot roles |
| An unchanged matrix has no delta; a changed cell names its role/tier | `OrchestratorInstructionsDeltaTests.An_identical_matrix_rewrite_produces_no_delta_and_a_changed_cell_names_the_role` | Empty delta for separately allocated equal rows; literal Plan Medium delta |
| Notice persistence/enqueue ordering is retained | not covered by a new test | The existing path saves the version before enqueue; a crash or enqueue failure in that interval can lose the notice. This slice adds no recovery mechanism |

**Matrix migration runbook (operator).** Prerequisites: CARD-1234 and CARD-1213 are landed; the
caller activates S-A/S-B/S-D/S-E/S-F and checks `/api/version` plus the role-view `effective` and
`defaultComplexity` fields. The following migration and rollback steps are copied from the
[landed matrix plan §6.3–6.5](superpowers/plans/2026-10-14-card-0097-matrix-plan.md#6-rollout-and-migration).
These are operator instructions; the live migration and rollback are not acceptance work performed by S-F.

3. **Migration (operator).** `scripts/antiphon migrate-stage-pins-to-cells --out-dir <dir>` (dry
   run) against the live server; read the table and keep the printed snapshot path; `--apply --out-dir <dir>`; then for
   each role run `scripts/antiphon complexity-chain get --role <R>` and read the Routing tab (each migrated cell now says
   `Required Human pin → …` above an own rule whose list equals the pin's). Only then clear the pins, one role at a
   time, with `scripts/antiphon routing-pin clear --role <R>`, and re-read `get --role <R>`: the
   `effective:` line now reads `role` with the same list. The expected cell contents, from the live pins:

   | Role (pin id) | Hard = Medium = Easy |
   |---|---|
   | Plan (`bbdce6e6`) | ClaudeCode/Frontier (fable) |
   | TestDesign (`90e8d896`) | ClaudeCode/Frontier (fable) |
   | Code (`4683c049`) | ClaudeCode/High (opus) |
   | Review (`50328b61`) | Codex/Frontier (gpt-6-astra) |
   | Investigate (`de218932`), Mutation (`64e43198`), Debug (`909836ed`), Coverage (`858afdbb`), Docs (`11a17ef6`), Commit (`68d8d684`), Test (`6855ae74`), Deploy (`f890319f`), Merge (`e6d574aa`) | ClaudeCode/Frontier (fable), ClaudeCode/High (opus) |
   | Custom | no pin, no cell: RolePolicy fallback (`DefaultLevel` High, opus) |

   The reasons carried over are the pin reasons with the `(migrated from stage pin <id>)` suffix. Mutation's RolePolicy
   default is `Low` (`DelegationSettings.cs:357`); the migrated cell says Frontier then High because that is what the
   pin says today — the operator may edit that row afterwards. Writing the three tiers identically means `--complexity
   Hard|Easy` behave like the default until the operator differentiates them.
4. **What changes for callers after the pins are cleared.** An explicit `--kind`/`--level` that disagrees with the row
   runs as asked with a warning instead of 409 `routing_pin_conflict` (OD-2); a plain dispatch whose row is exhausted
   is Blocked and auto-resumes (OD-6); a settlement Commit child or a conflict-resolver Merge child whose row is
   exhausted is Blocked with a note to the settled task's caller (D-3); until the Merge pin is cleared the Merge child
   keeps ignoring it, as today (D-3 step 3); an Orchestrator-kind create and an `ignoreModelDisabled` create follow
   RolePolicy, not the row (OD-7, V-A7, V-A6); `scripts/antiphon delegate create --pin` still writes a card pin, which the cell shows as an
   exception (OD-5); the Role policy section's `Effective next create` column and the delegate modal's tier preview
   read the default-tier row for a Worker create (CARD-1250, superseding D-6). Holds, quota, forbid lists on remaining pins and reroute are unchanged.
5. **Rollback, in this order (R3-03).** Pins first, cells second, so that no interval exists in which neither a pin
   nor the migrated cells decide a create:

   | Step | Operator action | Why in this position | Bound by |
   |---|---|---|---|
   | 1 | For each role whose pin was cleared in §6.3: `scripts/antiphon routing-pin set --role <R> --provenance Human --strength Required --candidates <list> --reason <text>`, list and reason from the §6.3 table | A Required pin with candidates bypasses the row for an ordinary create (`RoutingCandidates.cs:58-63`) and for the two children (D-3 step 3). Deleting the Review cells first would put a plain Worker/Review create on RolePolicy's ClaudeCode/Frontier (`DelegationSettings.cs:358`) until the Review pin is back, where before the migration it ran Codex/Frontier | — (operator step) |
   | 2 | Read back each role: `scripts/antiphon complexity-chain get --role <R>` prints `effective: pin …`; stop here if any `set` failed — nothing has been removed yet | the pin, not the cell, is the governing rule from here on | V-D6 (the line) |
   | 3 | `scripts/antiphon migrate-stage-pins-to-cells --restore --snapshot <first snapshot> --out-dir <dir>` | the command re-checks step 1 itself and refuses with zero writes while a migrated role has no Required stage pin (D-9 precondition 1); with pins back, the order in which cells are removed or re-PUT does not matter | V-E12 (refusal, then proceed), V-E6 (per-case action), V-E4 `restore` (stop on non-2xx) |

   Cells written by the row editor after the first snapshot are overwritten or deleted by step 3, which is why the
   runbook says to restore from the first snapshot and before any editor use. An Auto before-image is cleared, not
   re-created (D-9). An operator who wants the cells gone without recreating the pins is not rolling back: that is
   `scripts/antiphon complexity-chain clear --role <R> --complexity All` per role (S-D), chosen explicitly.

**A Blocked-on-question child (CARD-0294 S1+S2).** The parent `[task … blocked]` note carries
`reason:` / `asks:` / `authority:` / `next:` above the body, outside the excerpt window. If
`authority:` names something, `scripts/antiphon delegate continue <id>` is the one action that replays it;
otherwise `reply` if you can answer, else put `asks:` in your chat reply now — never `NO_REPLY`
a blocked note. Dispatch with `--authority "<the user's own words>"` whenever the user has
pre-approved a sequence. Auto-continue, the 5-minute bound-chat notice, and the unmarked
zero-progress Block are follow-on slices of the same card.

The best single result of this period came from a `Debug` agent; the cheapest useful one was a haiku
check at **$0.12**.

### Concurrency settings tab (CARD-0506)

`/settings?tab=concurrency` edits the CARD-0505 dispatch limits through the routes in
[antiphon-api.md](antiphon-api.md) (Dispatch concurrency routes). Each row below states what the
named test asserts and nothing more; behaviour outside these rows is not documented here. `C506 …`
tests are Vitest titles in the named `client/src` test file, run with
`scripts/antiphon test-client <file>`. The one TUnit method is named with its class
and file.

Navigation:

| Behaviour | Test (file) |
|---|---|
| Tabs read Routing, Concurrency, Status in that order; a router link, back and forward to `?tab=concurrency` or `?tab=routing` select that tab and panel; an unknown `tab` selects Templates | `C506 V16 controlled-tab` (`SettingsPage.test.tsx`) |
| `?tab=concurrency&project=P` selects Concurrency, shows P's revision 4 with Scope `P`, and requests P's route once and the global route zero times | `C506 V15 project-deeplink` (`ConcurrencySettingsTab.test.tsx`) |
| Choosing Scope `Q` sets `project=Q`, unchecks P's draft switch and empties the reason; Save then PUTs to Q's route; choosing Global defaults removes `project` | `C506 V15 scope-selector` (`ConcurrencySettingsTab.test.tsx`) |
| An unknown `project` id shows Scope `Unknown project (<id>)` and a load error whose Retry requests the route again; no Save button, no table, no PUT | `C506 V15 missing-project` (`ConcurrencySettingsTab.test.tsx`) |
| Clicking a tab keeps `project` and an unrelated `keep` parameter | `C506 S3F1 active-tab-click`, `C506 S3F1 away-and-back`, `C506 S3F1 unknown-tab` (`ConcurrencySettingsTab.test.tsx`) |
| The Projects row button `Project concurrency` navigates to `/settings` with `tab=concurrency` and that row's `project`, keeping `keep` | `C506 V17 project-row-link`, `C506 S3F1 row-link-keeps-params` (`ProjectConfig.test.tsx`) |

Editing (`DispatchConcurrencyEditor.test.tsx` unless named):

| Behaviour | Test |
|---|---|
| 14 role rows plus Overall (15 rows), 16 with a DTO-only `FutureRole`; inherited cells show value and source label (`Global override`, `Built-in default`) | `C506 V08 rows-and-sources`, `C506 V08 dto-only-role` |
| `mode` is displayed as text, with no mode combobox or textbox | `C506 V08 rows-and-sources` |
| `scripts/antiphon dispatch-concurrency set` sends a file's `mode` with the other overrides | TUnit `DispatchConcurrencyScriptTests.Set_reads_then_sends_exact_snapshot` (`tests/Antiphon.Tests/Scripts/DispatchConcurrencyScriptTests.cs`; run through the build slot per [testing-and-build.md](testing-and-build.md)) |
| `usePutDispatchConcurrency` sends exactly the keys `expectedRevision`, `expectedGlobalRevision`, `overrides`, `reason` (trimmed), `provenance: "Human"` to the scope's route | `C506 V05 global`, `C506 V05 project-zero`, `C506 V05 project-existing` (`dispatchConcurrency.test.ts`) |
| With no saved overrides, switching on Code max parallel and setting 1 sends `overrides: { roles: { Code: { maxParallel: 1 } } }` (project and global) | `C506 V09 sparse-project`, `C506 V09 sparse-global` |
| After another writer changes only `mode` at r8 (live event or 409), the next Save body carries r8's `mode` when r8 has one and omits it when r8 has none, with the saved limit overrides and the edited cell | `C506 S2F1 live mode-changed`, `… mode-added`, `… mode-removed`, and the three `C506 S2F1 conflict …` cases |
| No limit on Overall max queued, Review max parallel or Review max queued sends that field as `null`; Revert then sends the body without it; Overall max parallel offers no No limit checkbox | `C506 V10 overall-queued`, `C506 V10 review-parallel`, `C506 V10 review-queued` |
| The `Clear all overrides` button opens a confirm with no write; `Clear overrides` sends `overrides: {}`; Cancel writes nothing and keeps the draft and reason; the button is disabled with no saved overrides and enabled with a mode-only override | `C506 V11 global`, `C506 V11 project`, `C506 V11 cancel`, `C506 V11 schema-only-disabled` |
| A 422 for `roles.Code.maxParallel` shows its message in the `role="alert"` error and on the Code max parallel input (`aria-invalid`, accessible description); the value is kept and no success notification appears | `C506 V13 field-error` |
| Notification `No change` when the PUT returns the sent revision; `Saved revision 8` and an emptied reason when it returns r8 | `C506 V14 no-change`, `C506 V14 saved` |

No editor test returns a server 422 for `reason`. `C506 V03 reason <variant>` (`dispatchConcurrencyModel.test.ts`)
asserts that `validateDraft` reports `reason` for an empty, whitespace-only or 401-character reason.

Revision conflict (409 `dispatch_concurrency_revision_conflict`):

| Behaviour | Test |
|---|---|
| After the 409: a second scope GET, the alert `Saved revision changed (now global r8, project r5)` (global case: `project r0`) with `Code max parallel: your draft 1, now saved 3`; project case: edited value and reason kept; one PUT; the next Save sends the refetched revisions | `C506 V12 conflict-project`, `C506 V12 conflict-global` |
| The refetch answers 503: refresh-failed notice, Save disabled and writes nothing, draft kept; `Reload saved settings` shows the conflict alert and re-enables Save, which sends the new revision | `C506 V12 refresh-fails` |

Live updates: `DispatchConcurrencyChanged` marks the global and project
`dispatchConcurrency` scope and revisions queries and the pipeline query invalidated; the cached
project scope data is unchanged, and `['unrelated']` and `['runnerDefaults']` are not invalidated
(`C506 V07 changed-event`, `useSignalRInvalidation.test.ts`).

| Scenario in the test | Asserted result | Test |
|---|---|---|
| Code cell edited to 1 with a reason; the event's refetch returns project r5 / global r8 with Code saved as 3 | Conflict alert with that diff; value 1 and reason kept; next Save sends r5 / r8 | `C506 V12 live-dirty` |
| No edits; the refetch returns project r5 / global r8 with Code saved as 3 | Code switch on with 3, no conflict alert; next Save sends r5 / r8 with that override | `C506 V12 live-clean` |
| No edits; project r4 overrides Code to 1 and the refetch lowers the inherited Code value 3 → 2 at global r8 | Inherited cell shows 2; override stays on with 1; next Save sends r4 / r8 | `C506 V12 inherited-change` |

A refetch to a lower or reused revision (no live event):

| Scenario in the test | Asserted result | Test |
|---|---|---|
| Global r7 (Code 3), no edits; the refetch returns restored r3 (Code 1, Review max queued 9) | Revision 3, Code 1, Review max queued 9, no conflict alert; next Save sends r3 / r3 | `C506 S2R3 rollback-global-clean` |
| Project r4 (Code 1), no edits; the refetch returns project r2 or global r3 with Code 3 | Code 3, Review max queued override off; next Save sends the restored revisions | `C506 S2R3 rollback-project-project-clean`, `… rollback-project-global-clean` |
| Code edited to 2 with a reason; the refetch returns a restored document | Conflict alert with one diff item; value 2 and reason kept; the untouched field follows the restored document in the next Save | `C506 S2R3 rollback-dirty-global`, `… rollback-dirty-project` |
| Global r7 → r3 → r7 again with Code 1, then Review max queued edited to 6 | Code effective 1; next Save sends r7 with Code 1 and Review 6 | `C506 S2R3 reused-revision` |
| The refetch returns r7 again with Code 1 instead of 3 | Code 1, no conflict alert; next Save carries Code 1 | `C506 S2R3 same-revision-new-content` |

A refetch that changes only occupancy has no committed test (Review 7826b06f diagnostic
`R4 occupancy-only refresh of dirty form updates occupancy without banner`).

Known limitations with no committed test (Review 24d4e81c diagnostics; `DispatchConcurrencyEditor.tsx`
comments on `settleSave` and the render fold; `.antiphon/task-87938db0.md` Residuals):

| Limitation | Evidence |
|---|---|
| Restore during a pending PUT: a lower or reused-revision read seen while the PUT is held is replaced by the late reply | Diagnostics `R3 restore during PUT lower read remains current after late reply`, `R3 restore during PUT reused read remains current after late reply` |
| Timestamp collision: after a Save whose refresh failed, a read with the same data object and `dataUpdatedAt` is not adopted | Diagnostic `R3 same store time equal read after failed save refresh is current` |
| Late Save after unmount: whether the continuation invalidates the shared query cache | No test asserts it |

`C506 S2R3 unmount-pending` asserts that a Save released after its project editor unmounts shows one
success notification, and that a new global editor then shows revision 7 with Code max parallel enabled.

### Launching an agent

The hosted dispatcher owns independent serial admission and maintenance loops (CARD-1519).
Each pass opens its own service scope. Full queued admission is due every
`max(1, Delegation:PollIntervalSeconds)` seconds, default five, even while maintenance
waits. A pass already executing adds its remaining duration; inspection, lease, Git,
preparation and launch work add their own time. Repository signals coalesce and can
accelerate a ready batch, but cannot reset or outrank a due full pass. Every attempt
still rechecks capacity and claims through the existing gates. Shutdown joins both
loops and any abandoned sweep's owned scope; an expired host shutdown deadline does
not prove that join completed. `TickAsync` remains a sequential maintenance then
admission wrapper for direct callers.

Every admission pass reconciles sibling inspections against the full queued snapshot
before selecting a ready batch (CARD-1457). Unrelated queued results, workers and
attempt markers survive a partial pass; terminal and empty snapshots still clean
them up. Retention does not grant claim authority: intent, age and frozen refs keep
their existing checks.

A Queued runner-bound task whose mirror is not recorded yet stays Queued. Its deduplicated `Held` detail is one of three texts: remote workspace preparation is in flight (the branch push and mirror were requested); preparation failed N times in a row and the next attempt is not before an instant (exponential backoff, base 30 seconds, cap 900 seconds, reset when the mirror is recorded); or the runner is not dispatch-eligible. Those traces are not a warning on every tick. A warning is written once per failed preparation attempt.

The preparer pushes that branch with `git push origin <branch>` and no `-u` (CARD-1076). The desktop task branch does not track origin, so the worktree does not show itself ahead of or behind `origin/<branch>`. The objects are still on origin for the runner to fetch. One push runs at a time per repository, inside the preparer and off the dispatcher tick; a task waiting for its turn stays in flight. `RemoteWorkspacePreparer.Progress().BehindTaskId` is the current push-gate holder while that task waits for its turn (CARD-1093), read under the gate lock on each call. A waiter names whoever holds the turn now. It is null when that task is pushing or mirroring, and null while the holder is empty. The push budget is `Delegation:RemotePrepPushBudgetMinutes` (default 20, floor 1). The child journal is tagged purpose `remote-prep-push` with the task id. A live record with that purpose does not fence the repository mutation lease. Linux admission recovers a free entry lock. Unresolved records still fence, and the unavailable sentence names `scripts/antiphon recover-repository-children` with `purpose=remote-prep-push` and the task id. When the pipeline shows `remotePrep` with a holder for many minutes, that holder's push is the upload to watch. Do not run `recover-repository-children` against that live record, and do not restart the server: the push starts again from scratch.

`GET /api/agent-tasks/pipeline` queue reason `repositoryLease` is a current stint whose dominant class is the repository lease, not the latest sentence. When the top totals are equal, the class whose latest interval ends latest is dominant (CARD-1835). `heldBy` is the owner named by the latest lease sentence, else the task holding a running land on the same repository, else empty when the journal is only a fence. `remotePrep` is a stint whose dominant class is remote preparation. Its `heldBy` is that current push-gate holder from the status read, or empty. `siblingInspection` is a stint whose dominant class is same-card base inspection, and its `heldBy` is empty. A prepared workspace stays `awaitingDispatch` even when earlier preparation time dominates. `hostBudget` remains the runner-host budget reason.

A runner-bound task crosses the dispatcher's claim twice (CARD-0672). The first crossing cuts its desktop worktree and starts the preparer, under the repository mutation lease. A later re-arm, when the desktop worktree is already cut, the mirror is not recorded, and the progress baseline is already captured, takes no repository lease: that claim runs no git. A re-arm with no baseline still takes the lease, because capturing the baseline does. The second, once the mirror is recorded, only claims the row and launches into the mirror, and takes **no** lease: a runner session never writes the desktop checkout, and only the leased settlement sync moves it (invariant I-A). Repair, SourceLanding and Interim claims keep the lease on every crossing. A queued task refused the lease registers as a lease waiter; a land about to acquire that repository's lease yields while any waiter is registered (hold `repository_lease_yielded_to_dispatch`), so the dispatcher's next tick takes the lease in the gap. Each land request yields for at most `Delegation:LandYieldToDispatchMaxSeconds` (default 90, 0 disables the yield), so N queued waiters cost the land queue about N × 5 seconds. A registered waiter keeps its turn, and its original age, across a tick whose only hold for that task is a prerequisite of the cut: the same-card base inspection is pending, or the observation went stale at claim (CARD-1427; membership never registers a waiter, only a refusal does). The same-card inspection result is not consumed by being read: a cut the lease refused reuses it on its next attempt, until its intent changes, the claim's revalidation under the lease finds it stale (the task is then re-inspected at once and keeps its turn), the task leaves the queue, or 10 minutes pass (CARD-1428). A sibling-land hold or an unknown-integration result is still re-inspected every time, because only a fresh observation lifts it. The 32-entry inspection capacity counts in-flight work only. `HeldAged` rows and the `DispatchHeld` item carry a per-class wait ledger (`leaseWait=`, `prepWait=`, `runnerWait=`, `capWait=`, `otherWait=`, `inspectionWait=`, `class=`; attention `holdClass`) so lease starvation and runner capacity read apart.

Start a new project through `POST /api/projects/setup` (or `scripts/antiphon project new --dir ... --orchestrator --start`): it creates the project, board, and preset agent in one transaction and returns readiness. `POST /api/agents` remains for adding an agent to a project that already exists.

Create and start an agent through `POST /api/agents` + `POST /api/agents/{id}/start` (or the UI).
Never launch the `claude` CLI directly, and never a `launch-remote` script. When setting
`modelLevel`, send it as the string `"Frontier"` (or `"High"` / `"Medium"` / `"Low"`). A numeric
token (`0`, `1`, `99`) is a **400** — the wire is the member name, not the enum ordinal (CARD-0007).
Frontier maps to fable (Claude) by default, or `grok-4.7` when `Kind=Grok` is passed.
If `scripts/antiphon delegate` 409s `model_disabled`, pick an alias from `available` or wait until
`disabledUntil`; do not retry the same kind/tier. If the 409 also says the available list does
not satisfy a routing pin, wait, pass `--ignore-model-disabled` to queue, or replace the pin — do
not pick from `available`. Dispatch is sequential-by-default at the gate: a 409 `concurrency_limit` names
this project's occupants, the cap and the `axis` it tripped. On a board worked under §1's standing
policy that policy is the request for cross-stage parallelism: re-send with `--ignore-concurrency-limit`
when the axis is `absolute` and no listed occupant shares the stage you are dispatching; defer when
the axis is `role` or a same-stage occupant is listed. Elsewhere, only when the user asked for
parallel work this turn. Other projects' work never counts against yours.

### Reuse first

**Default: `scripts/antiphon delegate`.** Unrelated new work needs nothing special — the warm pool reuses an idle
agent in the same directory (compacted first) and spawns a fresh ephemeral delegate only when none
fits. Sequential follow-up that must keep context: `--on-agent <taskId>` for a local pool delegate
or a standing agent (already on the script and in the skill). An extant remote pool delegate
refuses follow-up Create with HTTP 422 `follow_up_remote_pool_unsupported`, before inserting a
task: remote pool continuations cannot reuse that process. Publish the intended source, then
create a fresh task with `--worktree --start-ref <published-sha>` without `--on-agent`. This refusal
also applies to explicit `--shared` and `--read-only`; explicit `--worktree` retains
`workspace_existing_agent_conflict`. A retired Worktree delegate follows the frozen-tip path
described below. Parallelism on one model: let the pool spawn another, or pass `--worktree`. That *is* the
"2–3 reusable workers per directory+model+tier, scale only for real parallelism" policy, implemented
by the pool rather than by named rows.

The unpinned pool skips sessions whose transcript still reads working. Retirement by TTL or
directory cap protects a working session with transcript activity inside the idle TTL and
restarts its idle clock; a full TTL of silence permits retirement. Shared release warns when
it pools a mid-turn session. This preserves process ownership while a resumed turn finishes.

`POST /api/agents` is for a **standing identity**, not a unit of work: an orchestrator seat, a
channel-bound agent, the check interpreter, or a human-facing named worker that should outlive a
card. Pass an existing `BoardId` (the project's real board). A unique `workingDirectory` that is not
a real checkout is how 21 extra `gym-stat-*` projects appeared.

Work you need to hear finish is a task; creating an agent gives you an identity, not a report.
Pin a task onto an existing named standing agent with `scripts/antiphon delegate create --agent <name|slug|guid>`
(CARD-0291): it queues while that agent is busy, delivers into the live session, and settles with
the normal `[task … done]` note. A raw session message to a child is for steering work you already
dispatched, never for handing over work — no completion note will ever arrive for it. A follow-up
behind a Working task waits visibly (`Held` naming the agent and task; `HeldAged` at 300/900 s;
`DispatchHeld` on the attention feed). A follow-up onto an agent parked on a Blocked task is refused
409 `follow_up_agent_blocked`; its text names the recovery that applies. A candidate park of the Blocked task (a current-attempt published park in Parked or ResumePending) whose linked release Reply admission admits is that 409 and says the published seat was released, whether or not the session row still reads live; reply and do not cancel. When no candidate park gives the Reply or mismatch advice, a live Blocked session is that 409 and names Reply or cancel, and a dead session names cancel and re-send. The 422 follow_up_remote_pool_unsupported fires before the Blocked branch and names that task and Reply only when the Blocked task's current attempt has a confirmed published park whose seat release matches Reply admission, including the settlement revision (CARD-1103). When no candidate park of the task is admitted, a confirmed published park whose seat release does not match that admission does not name Reply; that parked answer cannot be continued (CARD-1103). HasConfirmedPublishedParkAsync is scoped to the task's current attempt and accepts Parked or ResumePending only (CARD-1103). Mark-read records the first ReadAt without changing the task's ConcurrencyToken, the settlement revision a seat release records; a matching confirmed-park Reply after a read still queues one new attempt (CARD-1144). Reply to a confirmed published park whose release identity no longer matches, with no accepted answer pending, returns 409 park_release_identity_mismatch before any old-session input is queued (CARD-1144). The remote-pool 422 guidance and confirmed-park Reply continuation use the same EF queries, RunnerSeatReleaseQueries.ForAttempt for release identity and RunnerSeatReleaseQueries.Confirmed for the confirmed receipt; that guidance remains one database read (CARD-1146). Local 409 follow_up_agent_blocked guidance gives the published-seat Reply advice (the seat was released; reply and do not cancel) only when the shared admission query that Reply uses admits the linked release of a candidate park of the Blocked task, a current-attempt published park in Parked or ResumePending (CARD-1154). Across all candidate parks of that task, any admitted park gives the published-seat Reply advice; otherwise, if some candidate has a linked release in state Confirmed with a non-null ConfirmedAt that fails admission, the 409 gives the mismatch text, which says that parked answer cannot be continued and names neither Reply nor cancel; otherwise the ordinary live/dead advice applies (CARD-1154). Confirmed-park guidance performs one database read per blocked follow-up, independent of the number of candidate parks; the existing session-liveness read is separate (CARD-1154). A retired
Worktree follow-up continues that task's committed tip: Antiphon freezes the local branch SHA and
cuts a new worktree there on the follow-up task's own new branch, reported as its `WorktreeBranch`
(see [Delegate branch names](#delegate-branch-names-card-1213)). It does not reuse the old
directory, reset the old branch, or fall back to master. If that tip cannot be proven, create refuses
`follow_up_source_unavailable` and inserts nothing; pass `--worktree --start-ref <sha>` to choose a
commit yourself. Explicit `--shared` or `--read-only` is a new task and is warned as such. A live
follow-up, `--agent`, or a routing pin that names an existing agent keeps that agent's checkout
(Shared, or ReadOnly when that was explicit). Explicit `--worktree` together with one of those is
`workspace_existing_agent_conflict`. Cancel retires a pool agent only when the canceled task ran on it and nothing else open still pins it.

---

## 3. Writing a brief

**Runner task branches are fast-forward-only (CARD-0779).** Never ask a runner-bound Worktree
delegate to rebase, amend, reset a pushed commit, or force-push its task branch. The server
publishes a safe unpushed mirror tip at settlement. To bring source current, land the task (the
land rebases onto the target) or dispatch a fresh task with `--start-ref` on the wanted base.
Confirmation-only work belongs in Review, not a Code task requiring a new commit.

**The standing rules are delivered automatically now (CARD-0058). Do not retype them.** A
non-specialist delegate launches with `server/Bundles/delegate-basics.md` composed into its launch
instructions. That file is **canonical**; this section deliberately does not restate its contents, because a rule
restated in three places drifts in three places, and it drifted here first. Improve a rule by
editing that file in a PR: a fresh launch composes the edited text. A warm-pool reuse delivers the
brief into the running session with no launch, so that session keeps the instructions it launched
with. A sub-orchestrator additionally launches with `server/Bundles/orchestrator.md`.

The carrier depends on the provider (`ComposeDelegateArgs`, `server/Application/Services/AgentTaskDispatcher.cs`):
Claude Code receives `--append-system-prompt <text>` and Codex `-c developer_instructions=<text>`.
Grok receives a `GrokRulesPayload`: the runner writes it to a runner-owned `rules.md` and passes
`--rules` with a bootstrap instruction naming that file (`GrokRulesTransport.Bootstrap`;
`src/Antiphon.SessionRunner/SessionRunnerRuntime.cs`). A Herdr-backed session's launch arguments
are written into a launch script (`src/Antiphon.SessionRunner.Herdr/HerdrLaunchScript.cs`).

| Behaviour | Test | What it asserts |
|---|---|---|
| Claude and Grok carriers equal the expanded composition; Codex carries git-common | `DelegateBundleLaunchTests.C1213_ProvidersReceiveExpandedInstructions` (Antiphon.Tests) | the `--append-system-prompt` value, the Codex `developer_instructions` value and the Grok rules payload contain the git-common render and no `{{`; the Claude and Grok payloads equal the composition |
| Bundles ride the launch, not the brief | `DelegateBundleLaunchTests.bundles_ride_the_launch_and_never_the_brief` (Antiphon.Tests) | the brief has no `[bundle:` header and no delegate-basics text |
| A warm-pool reuse delivers into the live session with no launch | `AgentTaskPoolTests.a_queued_task_takes_over_a_warm_agent_in_its_directory` (Antiphon.Tests) | the task takes the warm agent's live session id; its brief is queued to that session |
| A Herdr launch script keeps arguments intact | `HerdrLaunchShapeTests.Script_content_doubles_single_quotes_is_BOM_and_preserves_newline_args_for_generic_arguments` (Antiphon.SessionRunner.Tests) | quotes are doubled and multi-line arguments are preserved in the script |
| The Grok runner writes the payload to its rules file and passes `--rules` | `GrokRulesAdoptionTests.Restart_recovers_only_a_verified_rules_receipt_and_retains_files_after_worktree_removal` (Antiphon.SessionRunner.Tests) | the receipt file holds the payload bytes; for a non-Herdr child off Windows the captured native argv contains `--rules` |

**Git rules reach delegates as git-common (CARD-1213).** `delegate-basics` carries `{{GIT-COMMON}}`,
so each non-specialist delegate launches with `server/Bundles/Fragments/git-common.md`. Do not
restate those rules in a brief; supply the per-task values only. A runner-bound brief's runner branch
contract prints the branch, base SHA and push command, and restates the rebase, amend, reset and
force-push prohibitions in one sentence, because a recovered session may have launched before
git-common existed; it cites git-common for the remaining rules.

| Behaviour | Test (TUnit, Antiphon.Tests) | What it asserts |
|---|---|---|
| Code, Review, Mutation and orchestrator compositions carry the git-common sentences | `InstructionBundleTests.C1213_GitContractPins` (`Application/InstructionBundleTests.cs`) | each pinned sentence occurs once per composition; the orchestrator bundle contains "Delegates carry git-common; never restate git rules in briefs." |
| The runner branch contract keeps per-task values and the protections | `DelegationReportFormatterTests.Runner_worktree_brief_names_mirror_and_fast_forward_contract` (`Application/DelegationUnitTests.cs`) | for `feat/card-task-7f3a2b91` and `feat/card-1213-code-7f3a2b91`: the exact `Assigned branch:` line, push refspec, ls-remote ref, `fast-forward-only from <40-hex>:` followed by the protection sentence, and the word `git-common` |
| A brief recovered into a session without git-common carries the protections | `DelegationDispatchRecoveryBoundaryTests.C1213_Recovered_brief_keeps_branch_protections_without_git_common` (`Application/DelegationDispatchRecoveryBoundaryTests.BranchProtections.cs`) | for both branch forms, a session whose stamp lacks git-common: the queue's ensure path inserts a brief whose stored payload (read through its spill) holds the protection sentence and exact push refspec; the session records one UserPrompt that completely matches the queued message body, which in this fixture is a spill pointer |

**A stage-role Worker also launches with its own `server/Bundles/stage-<role>.md`** (CARD-0146 S3,
via `InstructionBundles.ForDelegate`), composed alongside `delegate-basics`. That bundle already
carries the stage's **standing** shape: for `stage-plan`, that a design living only in chat is not
a plan, the plan-doc path convention, and the full `next:` vocabulary; for `stage-code`, ordinary V/R and committed SHA with PCs pending; for `stage-mutation`,
every PC red/restore/green and missing-control discovery, with original Code landing owner; for `stage-test-design`, the exact `## Verification design` sub-structure
(Inspection/`V-n`/`R-n`/Guard inventory/`PC-n`/Out of scope/Cost); for `stage-investigate`, that a fix idea is one line under
"Not done, noted", never a design; for `stage-review`, read-only. **None of that belongs in the
brief** — repeating it only costs the delegate's attention. What the brief must still supply is
what no bundle can (below), plus, stage-specific: the **previous stage's `handoff:` line, verbatim**
(that is the sentence the next brief is built from — D2), its `artifact:` path, and — only when the
card is `complexity:easy` and this is a Plan dispatch — the sentence "the test-design stage is
folded into this dispatch; the `## Verification design` section is required."

So a brief is now **the goal plus the state of today**, and the state is the part no bundle can
carry:

- Set the verification selection in the brief using [standing rule 8](#standing-operating-rules). Apply that scope when older templates list broader rows. For data-loss repairs that add or widen a preservation heuristic, name the loss case and the [false-positive witness on real output](testing-and-build.md#review-test-quality-checklist).
- **Name the known-failing tests** and say to verify by stashing. The *rule* is in the bundle; today's
  actual red list is not — it changes weekly, and a bundle naming last week's would be worse than
  silence.
- **Say what is already done** ("slices 1 and 5 are landed as X and Y, build on them, do not redo")
  and **what is out of scope**.
- **Say the warning count, the flaky suites, the ports in use** — anything true this afternoon and
  false next month.
- Give **outcomes, not procedures**. The delegate decides how.
- **Task checkpoint source.** Run Code, Review and Debug checkpoints in the assigned worktree with committed HEAD as the expected SHA. Head mode binds receipts to HEAD and tracked files. Reserve strict proof for Merge and rc/nightly qualification. [Checkpoint runner tool](testing-and-build.md#checkpoint-runner-tool-card-0723)
- **OS branch witnesses (Code and Review).** Apply [the mandatory witness checklist](testing-and-build.md#os-branch-witnesses): identify changed OS branches and real production factories/properties, inspect setup and outcome assertions including absent optional inputs, name exact checkpoints and pending native work, and check startup impact before an rc pick. A seam alone cannot satisfy it. Keep required execution incomplete until fresh receipts exist; standing rule 4 and D-2 retain their verdict meanings.
- **A Code brief names the checkpoint list.** Add one line, `checkpoints: <plan artifact path>@<full plan commit sha> section "### Checkpoints"`, the shape the server already renders for an Interim `selection:`. The table stays in the committed plan (owner: [testing-and-build.md](testing-and-build.md), Checkpoint manifest); `--expect-about` is the sum of its `EstimatedMinutes` column (a time budget, not the `Min` execution counts) plus authoring. The delegate runs that table through the checkpoint tool (`dotnet run --project tools/Antiphon.Checkpoints -- run --plan <plan.md>`), one run per committed slice group, then `wait` until the exit is not 75. The `stage-code` bundle carries the obligation to run it as a closed list and to report per row; do not restate that. Since CARD-0589 every row and every other build/test driver waits for a host build slot (`scripts/run-checkpoint.ps1` itself, anything else through `scripts/build-slot.ps1`), so a Cost on a busy host adds the expected slot wait: `GET :17204/build-slots` on the desktop and the [shared broker probe](docker-stack.md#shared-build-slot-broker-probe) on server2 show occupancy and the queue. Slots compose with seats: CARD-0654 seats decide how many sessions a host runs, slots decide how many of their builds run at once, the live memory floor goes last. A report's `BUILD SLOT timeout` (exit 4) is a row not run, to retry later or end `blocked`; a `BUILD SLOT unleased` line is an unbudgeted run Review reads as such ([testing-and-build.md](testing-and-build.md), Build slots). When behaviour is green on the tested SHA and the only gap is an unusable receipt (another row red, a stopped run, an ancestor SHA), the Code delegate ends `done` with a `RECEIPT GAP:` line naming the rows and the reason, and `next: code` for the receipt rerun, never `failed`: settlement follows the closing token alone (`AgentTaskReplyService.ClassifyReportAsync`), and a Failed owner cannot be answered (CARD-1570). A red run keeps its outputs as evidence, so its receipt fails `report_failed`, not `cleanup_refused`.
- `repeat-proof: at most 3 normal + 2 loaded repetitions per unchanged proof selection; none required after green. Exceed only for a flake already demonstrated by Review; cite that Review, filter, reason and revised budget.` Count total executions per case across the selection; CARD-0885's one-time five-repeat benchmark is its named exception.
- **Pass `--stage` on a Debug/Docs/Custom dispatch that is actually answering a landing-step
  question** (CARD-0272) — a title like "verify CARD-nnnn still builds" or "clean up the stale
  worktrees" gets `--stage Verify` / `--stage Cleanup` even though the role itself never defaults
  one. Review/Test/Merge/Deploy and an `--on-agent` follow-up already get a stage from their role;
  Code and Plan never do, and don't need one. A staged dispatch's brief carries a self-report
  finding line — `[antiphon-finding:<id> found|clean]` on the line before the report token — and
  `scripts/antiphon delegate finding <id> --stage … --found "…"` / `--clean` is the orchestrator's override when
  it judged differently. Full flag reference: `.claude/skills/antiphon-delegate/SKILL.md`.

The test of whether this worked is mechanical: briefs are stored on task rows, so sample the next
week's and grep for the six rule-paragraphs. If they are still being typed, the inversion did not
take and this section is still too gentle.

Bundles reach a delegate **at launch**. A warm pool delegate keeps the bundles it started with until
the pool retires it (`Delegation:PoolIdleRetireMinutes`, configured default 60 idle minutes). A
standing agent's refresh lanes and refusals are in the policy-refresh table of
[`server/Bundles/README.md`](../server/Bundles/README.md). If a rule change matters urgently to a
pool delegate or work in flight, say it in the brief for that dispatch.

**Do not shorten a goal to avoid the spill (CARD-0353).** An ordinary brief over its inline ceiling is
typed as a pointer instead of inline (`AgentTaskDispatcher.FitBriefForTyping`); under the default ceilings an ordinary Grok or
Codex brief takes a pointer by design (CARD-0084/CARD-0099 default-deny). Shortening the goal drops
context the delegate needed and fights §0's rule that the orchestrator hands over full context.
A pointer is not evidence that the payload was read. Wire submission needs a transcript UserPrompt
that completely matches the submitted body; consumption needs separate evidence that the payload
was readable and retained, or that the delegate read it. Before classifying a session that shows
only a pointer, inspect its transcript and its spill and recovery state; §4 covers boot stalls.

| Behaviour | Test (TUnit, Antiphon.Tests) | What it asserts |
|---|---|---|
| Grok's inline brief ceiling is 0 bytes | `GrokDeliveryShapeTests.Narrowing_for_a_joining_composer_touches_the_inline_ceiling_and_nothing_else` | on InboxConhost and ModernConPty, `ForAgentKind(Grok)` gives `BriefInlineMaxBytes` 0 |
| Codex's inline brief ceiling on ModernConPty is 0 bytes | `GrokDeliveryShapeTests.An_unmeasured_kind_is_join_safe_by_default` | on ModernConPty, `ForAgentKind` for Codex, OpenCode and Raw gives `BriefInlineMaxBytes` 0 |
| A pointer whose local spill is missing, corrupt or unreadable is not submitted | `DelegationDispatchRecoveryBoundaryTests.C1150_Local_spill_must_be_present_and_intact` | the ensure path returns Unavailable; the task is Blocked with the input-unavailable reason; the row stays Pending; the session has zero UserPrompts |

---

## 4. Checking on a delegate

On completion, treat `review-evidence-warning=review_evidence_sha_not_review_base` and
`review-evidence-warning=review_evidence_subject_tip_mismatch` as reasons to inspect the
Review's checkout base, named subject and pushed tip before land. A `progress=none` warning
means a Worktree task whose job is a commit, or whose brief asked for one, reported success
without that commit. A review, an investigation or a check that was not asked to commit does
not carry it. The fields stay `progress`, `reason` and `ref`. The warning does not change the
task's settlement status. When it is present, inspect the branch before accepting a claimed artifact.

A `ParkedMessage` attention row on a finished task now clears itself within roughly 10 minutes: the
queue sweep discards the stale machine-origin message rather than retrying it. A parked row that
remains is deliberately one whose content may still need a human decision (for example a UI/channel
message, a completion note, or work on a session with an open task).

**Check-ins are automatic now (CARD-0047, slices 1-3).** Delegate with `--expect-about <minutes>`
(1-1440, defaults to 10) and the server arms a schedule: a deterministic, read-only probe of the
task row, the delegate's session/transcript, its queue and its incidents — plus its git log for a
worktree task — lands in your session as a `[check <id> #n] ...` note, first around the minute mark
you declared, then backing off along a Fibonacci ramp fixed from a 5-minute base (5, 10, 15, 25, 40,
60, 60 …, capped at 60 minutes — CARD-0061) for up to 10 checks. Every gap is rounded to a
human-readable number on the way out — nearest 5 below 30 minutes, nearest 10 from 30 to 60 — a
separate step from the ramp itself, so it keeps the schedule legible even if the base or the ramp
change later; the shipped sequence above is already round, so this doesn't move it. The declared
duration schedules only the first check; it no longer scales the ramp. It costs no model call today
and cannot write to the delegate at all.
**A check note is a progress report, never a completion** — the delegate's own `[task <id> done]`
note still arrives separately, and a check note can never be mistaken for it or settle anything
(see `.claude/skills/antiphon-delegate/SKILL.md`).

**Elapsed counts from the latest reply (CARD-0348).** The check header's `elapsed` bit and the
duration on a completion note use `max(DispatchedAt, RepliedAt)`. When a reply reset the clock, the
header adds `after reply; dispatched … ago` and the completion note carries both `since reply` and
`since dispatch`. An orchestrator judging a stall reads `elapsed` together with `activity` —
`elapsed` after a reply is "how long since we answered", not "how long since dispatch". This is not
`AgentSession.LaunchResumedAt` (CARD-0340's interrupted-launch clock).

**A session showing only its own prompt, and WORKING, is a provider stall (CARD-0353/CARD-0312).**
The Overdue attention row states the prompt's age, the boot-notice and operator thresholds, and the stage.
The check digest names the stall — a `BOOT TURN` line on `SESSION`, and a `DEADLINE:` line
naming `BootModelWait` — and the harness only DETECTS it (CARD-1151): it never fails, stops,
retries or releases the session, and holds no alias.
A transcript-confirmed boot prompt with no model reply is detection only while the session is Working, runner-listed, or safety evidence is unknown. At eight minutes it records BootStallDetected; at the bounded operator threshold (20 minutes with defaults) it asks for an operator decision without failure, retry, input, stop or seat release.
The general and role deadlines do not terminalize that unresolved boot episode; positive model progress returns it to ordinary deadline policy.
The task's events carry `BootStallDetected` and then `BootStallNeedsOperator` Warnings, and its
Overdue attention row turns Error at the operator threshold.
The operator threshold is `prompt + max(positive boot wait, operator wait)`: the boot wait is `Delegation:BootModelWaitDeadlineMinutes` (zero when `<= 0`), and the operator wait is `Delegation:ModelWaitDeadlineMinutes`, or 20 minutes when that is `<= 0`, so a disabled model-wait deadline still waits for a boot wait above 20 minutes.
The decision is yours: inspect the
session, then keep waiting, reply, or explicitly cancel or retry the task (expect the same
provider on a retry). `Delegation:BootStallRepeatHoldMinutes` is retired and holds nothing. Owner
and test pins: [session runtime invariants](session-runtime-invariants.md) ("A boot stall is
detection, never a stop"). For a Grok session, `~/.grok/sessions/<id>/events.jsonl` (`phase_changed: waiting_for_model` with
no `first_token`) and `~/.grok/logs/unified.jsonl` (`shell.turn.inference_start` with no
`inference_done`) are the diagnostics; see `docs/agent-kinds.md`.

**A taskless AlwaysOn session showing only its boot prompt is reported, not recovered (CARD-1156).**
A taskless AlwaysOn boot stall is detection, never a stop (CARD-1156, operator decision option A): the boot reply watchdog records at most one Warning receipt per episode (accepted generation, launch clock and boot prompt sequence) from the boot due (`Delegation:BootModelWaitDeadlineMinutes`, 8 minutes) and at most one Error receipt from the operator threshold (20 minutes with defaults), each in its own context and transaction, keeps the watch armed, and never stops, kills, fails, restarts, latches or types into the session or writes its supervision state.
A hung taskless AlwaysOn boot is reported, not recovered: the session keeps running and keeps its seat until the model replies, an operator acts or the process exits; CARD-0079 remains the only automatic stop of a Working session, and no deadline releases the seat.
Its `LivenessProbeFailed` attention row is Warning from the boot due and Error from the operator
threshold, both computed from the session's current boot facts; its evidence gives the prompt time,
its age and both due times. The decision is yours: inspect the session or its
transcript, then keep waiting, reply through the session, or explicitly Stop and Start/resume the
agent. Owner and test pins: [session runtime invariants](session-runtime-invariants.md) ("A taskless
AlwaysOn boot stall is detection, never a stop").

**A Blocked task keeps its remaining role budget.** The default 240-minute ceiling pauses while Blocked and resumes on an accepted answer. At the ceiling a confirmed Working session stays counted pending a typed decision. A confirmed idle session with transcript evidence can fail. An uncertain observation defers action, and boot stalls remain detection only. The 20-minute model-wait and 90-minute tool deadlines still take precedence when breached. These deadlines neither kill nor retry the session. Read the session before deciding. Bind-refusal recovery still requires an empty transcript (CARD-0551). The independent Blocked age warning and error require no seat and grant no release authority (CARD-1081).

**A Check-role task settles Succeeded when it has produced a reading (CARD-0302).** `LOOKS STUCK` /
`BLOCKED` in that reading is evidence on the **checked** task (its Check event / parent `[check …]`
note), never the Check row's own `Status`. The interpreter's job is the reading; finishing it is
`done`, not a question for the operator. Reply or Cancel on a Check row is unsafe — those verbs
enqueue into or kill the standing `antiphon-check-interpreter` session. Empty or `failed`
interpretations stay degraded (no reading on the checked task). Do not parse LOOKS STUCK as a
classifier input; PastExpectedIdle / ChecksSpent / DeadSession already surface actually-stuck
delegates and already attach the latest interpretation as evidence.

**A task that fails before it is ever dispatched still gets the ramp (CARD-0231).** CARD-0220 already
sends a one-shot `[task <id> failed]` note through `FailAndNotifyAsync`; that note can sit unsubmitted
or be lost, and the orchestrator bundle says not to poll. The same `NextCheckAt` / `CheckCount`
columns now arm on a never-dispatched failure (first look at the 5-minute ramp base, not
`--expect-about`, because that number describes work that never started) and a sweep re-sends the note
only while nothing shows the caller has heard — note `Sent`, a human Drop, `scripts/antiphon delegate status`, or
opening the task drawer. It is a reminder, not a check: no probe, no interpreter, no session. While
the reminder is armed the attention feed lists it as `FailureUnacknowledged` in the **Broken** group
(counted; not a push, not an alert). The ramp stopping after 10 reminders is not acknowledgement —
the row stays until something hears.

**Do not infer from silence** as general practice still holds, but the specific cause behind the
worst observed lags is now found and fixed, not just worked around. It was never a slow pipeline —
task `817682e9` traced the 90-minutes-late and never-arrived notifications to CARD-0055's root
cause: a queued completion note was marked Sent as soon as the screen merely redrew after Enter, so
a swallowed Enter left the note sitting unsubmitted in the composer (one sat there 104 minutes,
only reaching the transcript when a LATER delivery's Enter pushed it in), and a second note was
lost outright when its own Enter resubmitted the first note's stale body instead. CARD-0055
(shipped `4bb65fb`..`165da34`) fixes it at the source: a delivery is now Delivered only when a
matching `UserPrompt` transcript record appears, with Enter re-presses and a late-confirm brake
against double-submission — see the CLAUDE.md gotcha for the mechanism. The schedule above and the
manual probes below still earn their keep as a safety net and for a faster look, but they are no
longer standing in for this specific defect.

To track delegate completions in Monitor, pass each task ID to the watch command. Reuse the same
state file when the Monitor window expires so `CHANGED-SINCE-LAST-WATCH` reports transitions
that happened between runs. Each ID is verified before the first state event. The watch uses the
authenticated status route and leaves full-report delivery pending.

```sh
scripts/antiphon delegate watch 7f3a2b91 a1b2c3d4 --state-file .antiphon/delegate-watch.json --heartbeat-minutes 2
```

Pass IDs as separate arguments, a comma-separated list, or via `--ids-file <path>`. The default
`--until all-terminal` stops when every watched task is Succeeded, Failed, Blocked, or Canceled.
Use `--until any-terminal` to stop on the first terminal sighting, or
`--until never --timeout-minutes 29` for a bounded watch across retries and replies. A normal stop
exits 0 even when a watched task failed. Exit 2 means invalid input or unresolved IDs, 3 means a
status read failed, 4 means the watch deadline expired, and 5 means the state file could not be
used. The deadline begins before loading IDs and state. Use regular files for both. Watch events
are flushed one line at a time. `--json` emits one JSON object per event.

State defaults to a per-API file under `$XDG_STATE_HOME/Antiphon` when that path is absolute, otherwise the user's
local application-data directory under `Antiphon/state`. Give parallel watches distinct paths.
Terminal reports include the available `next=` and `report=` facts from the current settlement,
and `pushed-sha=` from the current attempt's remote-sync evidence. A failed retry with no current
report has `next=unknown`. Read the full report when the handoff needs more context.

For a one-off probe:

```bash
# the stored report — available BEFORE the notification
scripts/antiphon delegate status <id>

# the truest progress signal: commits exist before reports do
git log --oneline master..<worktreeBranch>   # the task's recorded WorktreeBranch; see Delegate branch names

# what it is doing right now
curl -s localhost:17202/api/sessions/<sessionId>/transcript
```

**Traps:**

- Task detail and `scripts/antiphon delegate status` include a read-time `Session:` line: status, working/idle
  and last transcript time, or its end time. Failed/Blocked completion headers carry
  `session=live-working|live-idle|ended`, observed before release. The API-error failure reason
  also names that observation. `Recovery ended (...)` can still describe an exhausted or
  human-required recovery without a later real prompt; it cannot settle from an older stub
  after a real resume. Task terminal status alone does not establish that its session ended.
- **Do not scan processes by command-line substring.** A scan for `*bin-c45*` matched *the scanning
  command itself*, "finding" a runaway agent that was the orchestrator's own session, and the
  follow-up kill terminated its own tool shell. Exclude self and ancestors, or key on session
  ownership.
- **Do not trust the agent's account of what it left behind.** One reported its spec "untracked, not
  committed" when the commit existed and was pushed. Check the repo.
- **`*.ansi.log` files are raw pty capture**, not structured logs. Grepping them yields escape
  sequences. Use `GET /capabilities` and the API instead.

---

## 5. Order the landings and read the outcome lines

**Direct master landing (operator, 2026-12-28, CARD-2851).** The holder of the tested change aims to land it within 15 minutes.
Only a standing orchestrator credential can grant `scripts/antiphon delegate create --may-push-master` for a writable Worktree task.
It defaults off, stays with retries and reroutes, and never passes to children. Check `delegate status` or task details.
Keep task checkpoints in the assigned checkout. Review, Interim and snapshot restrictions still apply.

For publication only, use a detached checkout of `origin/master`. Cherry-pick the content commits,
run `scripts/antiphon regenerate-derived-impact-index` once and commit any change, then `scripts/antiphon land-graph-audit --check`.
Use `build-slot` for one warm build and the affected tests. A push that changes lint inputs of the client
needs a green `npm run lint` in `client/` first, because the landing gate is not passed. A red lint on
master stops every later client landing. On success fetch master, rebase only the detached checkout if master moved,
push `git push origin HEAD:refs/heads/master` fast-forward only and report the SHA. Never force, skip hooks, rewrite published history
or push tags, release refs or any branch besides the task branch and master.

### Runner sync outcomes (CARD-0779)

The task's dispatch baseline is B, origin's exact owned-branch tip is S, and its runner mirror
tip is T.

CARD-0837. An ordinary completion inspects the runner even when S has advanced.
Only a clean fast-forward from a missing or unchanged task ref can use the first-push
recovery. A partial push is inspection-only. For an unmatched tip, a detached HEAD or
a stopped rebase the runner refreshes origin heads and compares HEAD, the task branch
and the original and stopped rebase commits. The warning and task evidence list the
full IDs and subjects still missing after Git checks reachability and matching patches.
If patch comparison fails or takes more than 20 seconds, the runner reports the
commits missing by SHA. A done report with missing commits stays Blocked
(`runner_mirror_unpublished`, `runner_mirror_not_on_branch` or
`runner_mirror_sequencer_active` for these cases). Recover the named commits
on the runner before requesting a fresh report. An empty list
allows settlement to continue even on a detached HEAD, behind or diverged branch,
or stopped rebase. An older runner that supplies no list cannot prove this.
The caller gets one mirror warning for these conditions, dirty files or unavailable
inspection. Failed and blocked reports and cancellation inspect without pushing,
name any missing commits in the caller's note and keep their original status. Patch
equivalence never authorizes cleanup. The [slot preservation rule](session-runtime-invariants.md)
still requires actual reachability.

`runner_no_pushed_progress` means S and T stayed at B; a Code task needs new attributed
work. `runner_mirror_unavailable` in evidence means the runner could not be inspected or lacks
`workspacePublishV1`; inspect that runner and its retained mirror. `runner_mirror_publish_failed`
means T descends from S but its plain push failed; repair the runner's push access and retry
settlement. For a `runner_mirror_diverged` block with unpublished work, keep the mirror,
dispatch a fresh Code task pinned to that runner with `--start-ref` at the wanted base, cherry-pick
the retained commits from the old local branch, and push the new task branch. `runner_sync_diverged`
means S itself diverged from B after a force-push. Review that exact pushed S in a Worktree Review
with `--start-ref <S>`, then use `scripts/antiphon delegate land <owner> --expected-source-sha <S>
--review-evidence-id <guid> --recover-reviewed-source`. The last recovery is explicit; settlement does
not adopt a rewritten branch.

CARD-1082. Delegation:RunnerSyncDebtOnSettlement defaults to true. A complete report whose only desktop failure is runner_sync_lease_busy, with a full server-observed tip, records progressEvidence.remoteSync.state Pending. Pending is never Confirmed. A debt row is created only for the lease-contention or workspace-admission-expiry case of a complete report that settles Succeeded or Failed (CARD-2397). With sync debt enabled, a correlated complete report can settle with Pending debt on admission expiry only when the server sees a full tip on the task's own ref that differs from the baseline. The tip must descend from the baseline or await fetch because the repository lease is busy. A Succeeded or Failed settlement with that debt needs no Reply. For a `done` report, check whether admission was still busy. At expiry, a missing, unchanged or unreadable ref leaves an otherwise successful task Blocked on `workspace_admission_busy` without debt. If admission is still busy at expiry, a marked runner Review with an evidence block repairing an active unbound Delegate finding also stays Blocked without debt. Wait for workspace admission to clear, then Reply for a fresh full completion report. Binding that repair, including from stored evidence, requires a successful inspection of a clean mirror at the confirmed reviewed SHA. If desktop sync succeeds despite a refused inspection, the Review can settle with `next=decide` and the finding stays unbound. Dirty, diverged and rewound Code stay Blocked with no debt row; an unfetched owned tip under lease contention is Pending with a debt row, and the sweep fetches its objects under the lease before the fast-forward (CARD-1802). The policy accepts only the task's own owned ref as the observed tip, and a Code report with no progress evidence under Pending stays Blocked. For a correlated report, a Blocked Pending settlement's warning says Runner sync unavailable and then reply, never Runner sync pending; its evidence still records Pending, and its block reason is never runner_sync_lease_busy (runner_sync_progress_unverified when the progress read gave no reason). For a correlated report, Pending evidence without a debt row means the progress read, not the lease, blocked the task; repair what the handoff names, then reply. Lease contention alone never leaves Pending evidence of a correlated complete report without a debt row (CARD-1802). Bind-refusal recovery has no correlated report, so its lease-contention result stays Blocked on runner_sync_lease_busy with no debt row, and its handoff asks for the correlated completion report that settles it (CARD-1805). An unfetched owned tip settles with the report's claimed commit unverified: the sweep fetches S and fast-forwards but never re-checks the claim, so a claimed commit that is not on S is not caught after settlement; CARD-1109's attestation upgrade would close it (CARD-1805). The unfetched gate reads object presence with git cat-file -e: only exit 1 is an unfetched tip, and any other failure, such as an unreadable repository, is runner_sync_progress_unverified (CARD-1805). When the settlement is not blocked, the report's next= is kept, the caller warning says synced later, and it says No reply is needed. The workspace note contains desktop-sync=pending. `land` uses the pushed branch the same way it does for a synchronized owner. The sweep does not read the kill switch. It retries a Pending debt until `Delegation:RunnerSyncDebtMaxAttempts` (default 48; 0 disables the cap), and backoff is 1, 2, 4, then 5 minutes. At that cap the next due claim holds the row `settlement_sync_attempts_exhausted` before Git. An empty debt table is 1 statement per tick. A synchronized settle is 30 statements and debtSql 0. A pending-review retry is 40 statements and debtSql 1. The kill switch off is 31 statements and debtSql 0. Held debt raises attention SessionDisagreement keyed settlement-sync-debt: and names the recovery. The task attempt, baseline or worktree changed; this debt will not be fast-forwarded. Origin moved past the recorded source; the sweep does not follow it. The desktop checkout is dirty. This debt stays Held. Review that exact pushed S in a Worktree Review with --start-ref is the diverged recovery. Pending debt older than the threshold warns desktop sync still pending (lease contention). RunnerSyncDebtAttentionMinutes defaults to 30. Ready, Superseded, and Pending that is not yet older than that threshold raise nothing. Operators read syncDebt on task detail. A Held debt is re-checked every 60 minutes by restamping NextAttemptAt 60 minutes ahead. The [publication check](session-runtime-invariants.md#settlement-sync-debt) runs before the claim. Any remaining Held reason except `settlement_sync_attempts_exhausted` only restamps its deadline. The claim has no debt registration id to bind a complete retirement. A debt held `settlement_sync_attempts_exhausted` is re-checked on that same hour by reading the desktop worktree HEAD only; when that HEAD is the recorded source and the episode still matches, the row becomes Ready (`settlement_sync_ready`) and the attention warning clears. That recheck does not fetch, merge, or fast-forward.

**Pending sync after mirror release (CARD-2682).** S1 can land with
`Delegation:ReleaseWorkspaceSlotsWhileSyncPending` off (default). Keep it off through the
[rolling rollout](docker-stack.md#staged-server2-rolling-rollout-card-0934). The server runs
the target rc before the runners. Verify every eligible runner's live build includes the B1
fix from Review `a5341b1b` and preserves unpublished work on a failed HEAD reflog read.
Only then enable the option and restart the server. Disable it before reverting a runner.

A confirmed [automatic Linux slot release](session-runtime-invariants.md#runner-workspace-slots-card-0824-s1)
can precede desktop readiness. Compare completion, seat end, the first eligible reconciliation pass,
the release stamp and Ready separately. The reconciler takes up to 50 owed tasks serially and waits
one minute after each pass. A busy desktop lease does not delay an eligible release until the next sync.

The original runner path stays on the debt and in any RefOnly snapshot. A live task path must
match it exactly, including after redirect to a per-task mirror with an earlier slot's stamp.
A cleared task path requires a stamped release with matching slot evidence.
Recovery uses the pinned source from origin and never visits the reused slot. Checkout must confirm
HEAD at that SHA. RefOnly must still have the same Published binding revision and confirm the direct ref.
A release during recovery can clear the path only for the same slot, generation and episode. If that
change interrupts RefOnly inspection, a matching fresh snapshot permits the next paced retry.
Other binding drift stays Held. Drain released Pending debts before reverting to a server that requires
the task's live path.

**Held sync debt abandonment (CARD-2531).** A Held debt never expires automatically.
On a Succeeded, Failed or Canceled task, preserve needed work before an operator
uses the [abandonment route](ops-http.md#abandon-a-held-desktop-sync-debt-card-2531)
with the operator credential file. Take the task ID, `settlement-sync-debt:<debtId>`
key, attempt and full source from attention, including for a prior attempt. On a lost
response check the task timeline for the Warning linking that debt and settlement.
No Reply or runner slot is needed. Abandonment ends only that debt's warning, retries
and ref and retention holds. Other debts, live tasks, lands and retirements can still
protect the work. The request performs no Git, file removal or immediate cleanup.
The original settlement remains intact and its source stays unverified for sibling
selection. Only verified recovery supplies Ready evidence.

**`next: land` in the completion header is the cue to run `land`** (CARD-0146 D2/§1) — read it
off `next=land` rather than deciding from the report body that a stage is done. `next: code` or
`next: review` naming remaining work is the cue to dispatch that stage instead; `next: decide`
routes to `AskUserQuestion`, not to a land.

**Landing order comes from the completion header.** A note whose header carries
`overlapping-running=<ids>` says those tasks were still running when this one settled and touched
the same areas. Land this branch first, or expect its rebase to replay onto their work
(CARD-0063).

For a succeeded Worktree task, make the ordered landing decision with one call:

```powershell
scripts/antiphon delegate land <original-code-task> --expected-source-sha <full-reviewed-sha>
# Optional: --review-evidence-id <review-outcome-guid> --verify "<treenode-filter>"
```

The server performs the fetch, rebase, conditional build, client lint when selected, optional
named test, fast-forward, push, worktree removal and branch deletion.

CARD-0612. The pinned target-to-candidate diff selects whole-client `npm run lint` for changes
to TypeScript, TSX, JS, MJS, CJS, ESLint configuration or npm inputs under `client/`. Both
sides of a rename count. The verifier installs dependencies and lints in the candidate's
`client/` after the build, even without `--verify`. Warnings or errors block the push.
Install failures, an unreadable diff or expiry of the shared seven-minute install and lint
budget refuse publication with `client_lint_infrastructure`. The verifier logs each phase's
duration. Release qualification keeps its existing lint checks.

The request is a row (`LandRequestedAt`); the
in-process channel is only a hand-off. A restart re-runs anything still pending that this
process does not hold. `scripts/antiphon delegate land` prints "Queued land" or "Requeued land" from the
202 `{ status: "queued" | "requeued" }`. A 409 `land_running` means a land is running in this
server now: wait for the outcome event. For another 409 code, see the conflict-code table in
§0 ("Also delegated: the landing mechanics"). Three interrupted
attempts refuse (`LandRefused`); `land` again starts a new request. A `Warning` "did not
finish (server restarted); re-running" is informational. A land yields at admission, before it
takes the repository mutation lease, while a queued dispatch waits for that lease (hold
`repository_lease_yielded_to_dispatch`, CARD-0672); the sweep re-picks it within
`Delegation:LandSweepSeconds`, and after `Delegation:LandYieldToDispatchMaxSeconds` (default 90)
it proceeds with one `Warning` "yield budget exhausted"; admission ends the budget, so a retried
request yields afresh. The yield is not a caller note. The waiter a land yields to persists
across the dispatcher's inspection-pending and stale-observation ticks (CARD-1427), and the cut's
same-card inspection result survives the refusal (CARD-1428), so back-to-back lands give a queued
worktree cut its turn within one land interval plus one yield budget; the land queue's position
reporting and sweep re-pick are unchanged.

The in-process channel is one global single reader, not a queue per repository. A LandAged
note for a request that is still waiting reports that snapshot. Position is one-based among
waiting requests only: the request the worker is executing has no waiting position, the next
waiting request is position 1, and the one behind it is position 2. The note also carries the
waiting count and the time the snapshot was observed. The executing predecessor is named from
that snapshot. A predecessor for a different repository is a queue blocker, not this
repository's lease owner. A durable pending request this process has not replayed says
`queue position=unknown (awaiting replay)` and does not treat a stale database Running row as
a live holder. A blank `holder= ()` is not a diagnosis. Time waiting still starts at last
progress, not at dequeue.

A held land request tells its caller once per holder, not once per hold episode (CARD-0641).
Each change of hold reason or holder is still a `Held` event with its own `HoldEpisode`,
`HeldSince` and aging clocks. The caller note is gated by the request's
`HoldNotificationOwnerKey` anchor: null means no Held note yet, `unknown` means one was sent
without an identified owner, `task:<guid-N>` names the known holder. The first hold of a
request always notes. A later note is minted only when a different known task holds it. A
reason change, a lease reacquisition by the same task, or an unknown/untagged observation
sends nothing. Unknown refines to a known task without a note, and never erases a known
anchor. Anchor, event and note commit in the same task-locked transaction, so a rolled-back
hold does not consume the first note. The anchor survives restart, admission and completion.
A new request starts at null. A request that already has Held notes from before the column
existed adopts the current owner, or `unknown`, and does not replay them. It adopts on its
first post-upgrade evaluation even when nothing about the hold changed, so a later takeover
is still compared against a real anchor. Existing notes are never rewritten or deleted. A
lease tagged with a task id names that owner even when the task row is missing.

A present `.git/index.lock` in a checkout the land is about to mutate holds the request
before admission (`git_index_lock_stale` when the file is at least five minutes old with no
git process started at or before it; `git_index_lock_held` when it is younger or a candidate
git process is still running). The hold consumes no attempt; the 5 s sweep re-picks the
request, so deleting the file resumes the land without a new POST. The same codes refuse
in-protocol immediately before `rebase` / `rebase --abort` / `merge --ff-only`. Hold and
refusal detail name the lock path and the exact `Remove-Item` command. The pipeline never
deletes an `index.lock`, including after a timeout kill of a GitWorkspaceService child.
`GIT_OPTIONAL_LOCKS=0` stops reads from creating one; any leftover lock is surfaced on the
next land. `update-ref` advances are not blocked by a lock in a checkout
that does not have the target branch.

CARD-1536: a source `index_lock_path_error` may reach published cleanup only when the
active operation has a valid publication receipt and matching task, repository,
source/target refs and common directory, and the source is a canonical ordinary
directory with a positively absent `.git` entry and no matching live registration.
Failed observations and aliases retain the hold. This exception still probes the
dedicated land and main target checkouts. It grants no deletion authority: guarded
cleanup rechecks receipt, pins and remote containment, preserves the replacement,
and records `CleanupRetry` / `Refused` / `unregistered_directory` on the same operation
with a completed request and a `LandingCleanup` event, without another publication.

An explicit retry of an eligible terminal `Refused` operation creates a fresh operation,
even when the source is unchanged. It repeats validation and verification as required,
retains the previous operation and recovery pins, and may refuse again if the target or
other prerequisites remain unsafe. Target repair or restart alone does not authorize a
retry. The one exception is a schema-3 operation refused `remote_changed_before_push`:
the same request replaces it and rebases onto the new tip, up to
`Delegation:LandTargetRaceRetries` (default 2, 0 disables), under the same lease and
attempt. Each retry writes one `Warning` "raced with a push to `<remote>:<ref>` (retry n of N)".
When the budget is spent the refusal names the count and the answer is `land` again with
the same SHA, never a hand push of `master`. `push_rejected` means the remote did not move;
`land` again resumes that push. Publication recovery and guarded cleanup retain their
existing operation and evidence.

If the target fully undid a patch that Git skipped, landing retries once with `--reapply-cherry-picks`. A retry conflict stops publication with `rebase_conflict`. Use the Merge-role task to resolve it and keep the reverted change.

`skipped_patch_history_unreadable` means Git objects needed to check a skipped patch are missing or unreadable. Fetch the missing objects, repair the repository, or use a Merge-role task.

### Landing toolchain recovery and FT-2 rollback (CARD-2022, CARD-2036)

The server Dockerfile ships the ASP.NET runtime and pinned Git. The SDK stays in the
publish stage. A clean land whose change moves an index input (CARD-2706) on that server lands the
reviewed commits without the regeneration commit and records a `Warning` on the landing naming
`index-regen-unavailable:dotnet-sdk` (CARD-2723); the release cut's first check and the early-warning
lane catch the stale index, and the fix is a regenerated index landed from an SDK-equipped runner.
"No SDK" means `dotnet --list-sdks` exited 0 with an empty list; a non-zero exit or a dotnet missing
from PATH (`toolchain-check-failed`) and a `global.json` the host cannot satisfy (`build-failed`) refuse.
An index-only conflict on that server leaves the request in `NeedsResolution`; read `landing.reason`
or the conflict receipt for `index-regen-unavailable:dotnet-sdk`. With the SDK present, a failed
regeneration still refuses, and the owner's status names it ("Landing could not regenerate
tests/derived-impact-index.json (index-regen-failed:<why>)."). A timeout (`timeout`, `slot-timeout`,
`toolchain-check-timeout`: a `dotnet --list-sdks` probe that did not answer is not proof the SDK is
absent) is a plain `LandRefused` without a Merge helper; land again when the host is less loaded.
A change to the driver itself (its project folder, the root `Directory.Build.*`, `global.json`) counts
as an index input. The regeneration starts only dotnet
(the driver build, then `dotnet run --no-build` of the driver), so it needs no
PowerShell; a server before unit 41 of the PowerShell-to-C# plan also reported
`index-regen-unavailable:pwsh`. Use the normal Merge conflict path on an SDK-equipped
runner. After resolving the source conflicts, run
`scripts/antiphon regenerate-derived-impact-index` in the merged worktree under a build
slot. Run it again with `--no-build` and require `derived-impact-index unchanged`.
Review the resulting source SHA before retrying the land through the original owner.

Carry the FT-2 policy and the `docs-skip-target-manifest` state-machine literal together
when porting to rc. Before rolling back to a server older than FT-2, pause new land
requests and drain accepted ones on the compatible server. Check `landing.phase` in
`GET /api/agent-tasks/{id}` for each outstanding land and wait for `Verified`,
`PushStarted`, `PublicationConfirmed`, and `CleanupStarted` to settle. The older server
cannot validate a target-manifest skip during publication or cleanup. If a rollback
already hit `landing_transition_refused` or `publication_unconfirmed`, restore an
FT-2-compatible server and confirm the remote target before resuming the existing
request or retrying guarded cleanup.

Read the task's structured `landing` evidence and the outcome's operation ID, original source,
verified commit, observed remote commit, confirmation time, mode and cleanup status.
`AlreadyPresent` records independent containment without claiming a successful push.
`LandedWithResidue` records publication with incomplete cleanup. Re-POST retries guarded cleanup;
its `LandingCleanup` event updates the same publication rather than counting another one.
A schema-3 `LandRefused` leaves the task branch, the task worktree and the canonical checkout
as they were: schema 3 never moves the local target before publication. Its evidence names
the last acknowledged checkpoint. A schema-2 row (pre-2026-09-25) may already have advanced
local `master`; reset that checkout to `origin/master` with fetch and `reset --hard`, then
`land` again. Missing source components alone never prove success.
A `Landed` line that also carries
`unlanded-sibling=<id>:<branch>` (comma-separated if several) means a same-card kept branch is
not present in the pinned verified SHA by patch id (`git cherry`) — land or drop that sibling; the
server warns rather than refusing. A rebase-landed sibling no longer appears. An
inspection-unknown Warning is separate from `unlanded-sibling=`: the server could not prove
whether the branch is contained. Inspect its history and decide on integration or disposal;
successful publication and cleanup are unchanged.

After `land`, the orchestrator's own git involvement is **zero**. Do not re-run `git show`,
`git diff`, `gh run view`, or tests to double-check a `Landed` outcome. This is the same
trust-the-report rule used for content review, extended to the server-measured land step itself.
If the outcome raises a real question, dispatch a follow-up or `Review` delegate rather than
inspecting the branch directly.

A refusal is a judgement call, not a silent gate: dispatch a follow-up to repair it, defer the
landing, or drop the branch.

**`land`'s outcome auto-delivers to the caller session**, via the same `SessionMessageQueueService`
`WhenIdle` mechanism used for a task's own `[task <id> done]` completion (see
`AgentTaskLandService.DeliverAsync`). Wait for it; do not run a manual `GET /api/agent-tasks/{id}`
poll loop after `land` — that only produces a duplicate delivery of the same outcome (CARD-0386).

**Landing records stage outcomes (CARD-0272)** for Rebase, Verify and Cleanup as applicable.
Skipped verification names its reason. Cleanup retries add no second Rebase/Verify result.
Publication with residue records Cleanup Failed while retaining confirmed publication.
Historically, before CARD-0328 shipped
`LandedWithResidue` as its own event (2026-09-03), a "could not delete branch/worktree" cleanup
failure was reported under `LandRefused` too, which read as "did not land" even though the target
had advanced — the plan behind this card flagged that as 9 of 47 backfilled runs misclassified.
CARD-0448 F2 retires the background backfill from that older event prose: historical `Landed`,
`LandedWithResidue` and `LandRefused` text cannot prove which steps succeeded. Existing backfill
rows remain historical projections and are not landing receipts or deletion authority. The
landing operation owns new structured stage rows; no event prose is reparsed into green rows.
`GET /api/stage-outcomes` (via
`scripts/antiphon stage-value-report`, §9) is where these land automatically alongside delegate
self-reported and orchestrator-overridden stage rows for Review/Test/Merge/Deploy passes.

---

## 6. Deploy

Deploy remains an orchestrator decision: batch and order restarts around the landings. Execute the
local deploy through one command, from the main checkout:

```powershell
scripts\antiphon.cmd deploy-local
```

It restarts the AppHost, waits for health, runs the local stack verification without a browser
smoke, and checks the live EF migration history against `server/Migrations/`. Its final line is
the deploy result: `DEPLOY VERDICT: ok`, `DEPLOY VERDICT: failed <detail>`, or
`DEPLOY VERDICT: refused <detail>` (exit 3: a linked or unverifiable worktree; nothing ran). Read that one line;
do not reconstruct the former multi-command deploy sequence by hand.

For a separately scoped `am-service` remote instance in the fixed
`/home/mc/antiphon-messaging` layout, select its SSH destination explicitly:
`scripts\antiphon.cmd deploy-am-service --ssh-target '<user>@<confirmed-host>'`.
Replace the placeholders with the confirmed destination; there is no default target.
See [remote messaging operations](telegram-bot-ops.md#deploying-an-optional-remote-messaging-service).
Once a Deploy-role brief explicitly
authorizes `--deploy`, that Deploy-role delegate may run this command (with `--no-confirm` only
under that authorization) and report its final
`REMOTE DEPLOY VERDICT`; it may not reconstruct the SSH/tar/Compose sequence ad hoc. Its default
run is a read-only preflight. Its Telegram round-trip check is manual and operator-initiated
in Family, whose binding is configured in the channel settings (CARD-1243, 2026-10-14).
A test message reaches a real family group; an agent must not send test traffic there on
its own. Deployment authorization does not authorize test messages.

---

## 7. Close the card — orchestrator writes the verdict, haiku executes it

Run `scripts/antiphon card landed-review --board Antiphon` in the intended checkout to
find Review cards with confirmed publications reachable from local `origin/master`.
The report includes holds and prints the observed tracking tip. It never fetches or writes.
An unverified L may reflect stale or shallow history. Check verified L after a rebase,
since the original C can be absent. A nonzero exit means the report is incomplete.

Open the card from the `CardPublicationReview` warning. Check remaining slices in the text,
the latest Review, acceptance, deployment and companion obligations before adopting a
**Consider Done** draft. Add the actual verification disposition to the terminal reason.
Resolve holds or missing publication evidence first. Idle failed or canceled attempts may
already have [returned to Backlog](agent-card-lifecycle.md#delegated-work--cards-move-themselves-card-0040).

For implementation cards, Done may precede Mutation only after ordinary Review, confirmed
publication, a linked pending companion and all explicit deployment/acceptance conditions.
Name pending verification in the close reason; never call pending PCs clean. The companion
has its own explicit disposition and cleanup (CARD-0478 below).

Split by what each part actually is:

- **The verdict is judgement and stays with the orchestrator.** It is synthesis across the whole run
  — what shipped, what was corrected, what was disproved, what is still open, which other cards it
  touches. A haiku agent cannot see that from the repo.
- **The move and the cleanup in §8 are mechanical — delegate them.** Hand the agent the verdict text
  and the card identifier; it runs `scripts/antiphon card close CARD-nnnn --reason-file <path>`
  (or `--reason` for something short) and reports the result. Closing cancels the card's unstarted
  delegates and leaves started ones with an attention row (CARD-0738), so close after the last
  delegate settles, or expect a Canceled note for anything that had not started.

- **A terminal move preserves its `reason`; use it as the verdict** — what shipped, what was
  corrected, what is still open, with commit hashes.
- **In Progress and Review are no longer yours to move by hand (CARD-0040).** A task bound to a card
  moves it: to In Progress when the task dispatches, to Review when the last open task settles
  `Succeeded`, within 60 s either way, with `card-transitions` as the actor on the revision. Bind it
  by leading the brief's title with `CARD-nnnn` or by passing `scripts/antiphon delegate create --card CARD-nnnn`, which
  prints `- bound to CARD-nnnn` at dispatch so a mis-binding is visible immediately.
- **Done is still yours**, and so is any move you make on purpose: the sweep only acts on evidence
  NEWER than your last move, so dragging a card back with a reason is respected until the next
  dispatch. Nothing automates Review → Done.
- **A move into an active column used to spawn an agent silently — CARD-0051 made that opt-in.**
  Two dead sessions and a stray worktree came from one such PATCH before the fix. `scripts/antiphon card move`
  (and the API underneath it) now only starts a session when `--spawn` / `spawn: true` is passed, and
  says so when it suppressed one. Muscle memory from before the fix should assume nothing starts
  unless asked.
- Corrections to a card's text go through `scripts/antiphon card edit` (`PATCH /api/cards/{id}/content`,
  CARD-0019), which records a revision with a reason. Before that shipped, a wrong card could only
  be corrected by filing another card.
- **`scripts/antiphon card` is the preferred way to touch a card from a shell now** — identifier
  addressing, the limits endpoint, and file-backed text are documented in the header comment of
  `scripts/lib/Antiphon.Nightly/CardCli.cs`, which is canonical; see also the AGENTS.md synopsis. `server/Bundles/board-api.md` (attached to an
  agent that works the board directly) still documents the raw API for callers that can't shell out
  to the CLI — fix a wrong rule there, not here. Everything *around* the card — which agents exist,
  what they are running, a board's columns, a live session's transcript — is
  [ops-http.md](ops-http.md); read it rather than grepping the endpoint files for a route.
- **Card files are opt-in publications (CARD-0408), generated one-way from the board.**
  Edit the card, never generated files. Boards default off; Unknown repository visibility
  blocks publication. Private notes never export. Revocations reconcile existing files even
  on archived/off boards; disabling the feature freezes cleanup. Exact-path commits never
  push. The full policy, pending-cleanup and ignore contract supersedes CARD-0004 here:
  [card-file-privacy.md](card-file-privacy.md).
- Findings that outlive the card go in `docs/investigations/`. Agent scratch output lands in
  `.antiphon/`, which is **gitignored** — an 11 KB proven root-cause writeup was nearly lost that way.

---

## 8. Clean up

For delegated Worktree tasks, worktree removal and branch deletion are the `land` operation's own
job. Do not run them as a manual orchestrator step after a `Landed` outcome. A
`LandedWithResidue`, or `AlreadyPresent` with incomplete cleanup, can be retried with `land`.
The retry refreshes remote proof and validates every surviving component before removal,
then emits `LandingCleanup`. Refusal preserves remaining components and recovery pins;
it never restores components that were already absent or independently removed.

```powershell
Get-ChildItem C:\src\Antiphon -Recurse -Depth 3 -Directory |
  Where-Object { $_.Name -like 'bin-*' -or $_.Name -match '\s$' }
```

A directory whose name ends in a space must be deleted via the `\\?\` prefix; normal path APIs
cannot open it.

---

## 9. What to automate first

**Scheduled prompts have shipped** (CARD-0057 phase 1, `scripts/antiphon schedule`) — a `Daily` schedule
to the orchestrator is how the unmerged-branch sweep from §1 runs. The check-in timer (CARD-0047)
and the card CLI (CARD-0051, `scripts/antiphon card`) have shipped. In rough order of payback for what's left:

1. **The unmerged-branch sweep** from §1 — a `Daily` schedule to the orchestrator that reports genuinely unapplied work.
2. **A post-merge deploy script** that reads the diff and decides which restarts §6 requires.

**Per-stage hit rate vs. cost has shipped** (CARD-0272, `GET /api/stage-outcomes`). Read it with
`scripts/antiphon stage-value-report [--since iso] [--until iso] [--stage name] [--card CARD-nnnn]
[--json] [--include-superseded]` — a table of runs, found/clean/skipped/failed/unreported, hit %, USD spent, USD per
finding and server seconds per stage. Use it before deciding whether a stage-shaped dispatch (§3)
is worth its cost, not just when the card asks for a report.

---

## 10. Distiller prompt review (CARD-0330)

**Report custody and delivery (CARD-0419).** Four limits have separate purposes:
`DistillMinChars` defaults to 4,000 UTF-16 string characters (a rough reading
preference, not tokenization); `DistillMaxRawChars` remains 20,000 inclusive for
model work; the existing summary gates remain 1,500 characters / 0.6 ratio;
transport retains its 3,000 / 14,400 character profiles and final UTF-8 byte guard.
An explicit minimum override (including 1,200) still wins. Internal specialist
goals need room for the prompt wrapper around 20,000 raw characters: the
`AllowWrappedSpecialistGoal` migration widens task Goal storage to text; public
create still accepts at most 20,000 characters. Downgrading this column requires
review of retained wrapped goals; do not truncate them to make a rollback pass.

Settled non-specialist Session replies at or above the configured minimum retain
an exact UTF-8 copy, independent of mode, availability, gates and model input cap:
`<main-checkout>\\.antiphon\\reports\\<full-task-guid>\\<exact-sha256>.md`.
Linked worktrees resolve to their persistent primary checkout. Unsupported or
non-Git layouts may use an absolute `Delegation:ReportStorageRoot`, for example
`C:\Antiphon\reports`; temporary directories and worktrees are refused. This
setting grants no access. Repository destinations must be ignored and untracked;
the store may add a narrow local Git exclude, never edit tracked `.gitignore`.
Reports survive service restart and delegate worktree removal while the main
checkout/root is retained. They have no TTL, are not disk-loss backups, and must
be excluded from generic scratch cleanup while task rows reference them.

Canonical storage wins when available. When unavailable, an oversized report
still runs the legacy transport backstop and populates `ResultFilePath`, including
target Session replies. A pre-existing delegate-authored legacy file is preserved;
Apply advertises it as the full report only if its exact bytes equal `Result`.
Storage failure keeps settlement and its authoritative raw Result. No historical
settled rows or sent notes are backfilled.

Timely gate-approved Apply replaces the original pending, unattempted note with
its header, summary, verified absolute report path and deterministic deliverable
markers. File validation happens before delivery/DB locks; path and raw identity
are rechecked inside them. An unavailable/corrupt/changed file gets the task API
recovery pointer. Rejected, unavailable, busy, expired or lost optional work keeps
the raw/marked-excerpt fallback and finite hold. Shadow leaves the raw note;
disabled invokes no model. A matching parent API poll keeps its existing
suppression semantics. File reads stamp neither `LastPolledResultHash` nor
`FullReadAt`: the latter measures API reads, not total full-report readership.

**Live acceptance is a separate gate.** Production remains Shadow. CARD-0419
closure/general Apply rollout still requires CARD-0392 reviewed recovery evidence
(or an explicit narrower release decision), acceptance of the optional raw
fallback, and CARD-0330 human rollout governance below. The isolated canary is
`OutputDistillationApplyCanaryTests.Real_apply_and_long_fallback_reach_parent_and_files_survive_cleanup`.
Its **operator** hand-writes
`C:\src\Antiphon\.antiphon\acceptance\card-0419\approval.json` only after a
scoped human decision, using the committed
[approval example](examples/card-0419-canary-approval.example.json). That example
is deliberately invalid approval. The operator replaces the example reference,
sets the approved UTC window, names Review/ClaudeCode/the approved current Low
alias, and records an allowed availability check within five minutes of launch.
Set `ANTIPHON_DISTILLER_CANARY_APPROVAL_FILE` to that absolute file and both
`ANTIPHON_HEADED_TESTS=1` and `ANTIPHON_DISTILLER_APPLY_CANARY=1` for the explicit
test. The test never writes its own approval, weakens a hold, or reroutes a model.
The fixture owns its database, random runner and manifest directory, uses a
refusing external-message adapter, and restarts only its own host. See the full
[canary procedure and evidence requirements](superpowers/plans/2026-09-07-card-0419-distillation-delivery-plan.md#mandatory-real-apply-evidence).
An unexecuted, skipped, rejected, expired or incomplete canary is pending/failed
acceptance, never a passing deployment verdict.

A second standing haiku seat, `antiphon-output-distiller`, distils finished delegate reports
after they are written. It is furniture on the agents page beside `antiphon-check-interpreter`
and `antiphon-diagnose`. The seat's prompt is `server/Bundles/output-distiller.md`. A human
merges every change to that file; nothing else may write it, the row's `SystemPromptAppend`,
or the live session. The gates in `OutputDistillationGate` are code and are out of scope for
this loop.

**Shadow → Apply.** `Delegation:OutputDistillerMode` ships as **Shadow**: every eligible
report is distilled, a ledger row is written, `DistilledResult` is stored on the task, and the
queued `[task … done]` note is left untouched. Flip to **Apply** only after a week of ledger
(`scripts/antiphon distiller --stats`). In Apply the held note's body is replaced with header +
distilled bullets + a pointer to the full report; `NoteHeader` and `ContentDigest` stay the
raw report's. `OutputDistillerEnabled=false` returns today's note with no other change.

**Optional-work deadline (CARD-0432 S1-S2).** Admission captures mode and one absolute
deadline, normally 45 seconds after completion-note admission begins. The bounded request
queue admits three waiting requests with explicit refusal; it never drops an accepted request
to make room. Held-model preflight uses the same pinned model alias as dispatch, before
provisioning and again afterward. Known held work immediately keeps the raw note without a
new model turn or a per-report generic unavailable incident. Check and Diagnose retain their
existing runner policies.

Queueing, provisioning, dispatch waiting and application consume the original deadline.
Expired queued Distill tasks and never-typed briefs are canceled; already-attempted input
continues the existing confirmation/recovery contract. Apply takes the session delivery lock
and validates the exact pending, unattempted note, source, raw digest and full-report-read
marker under database row locks. Equality with the deadline is expired. A separate two-second
cleanup allowance covers cancellation, hold release and ledger writes together; the finite raw
hold remains authoritative if database cleanup cannot complete. Incident publication and idle
parent-note confirmation run in owned workers, outside the serial optional-work reader.

`DegradedHeld` and `DegradedExpired` are appended outcomes; historical values and nullable
history remain compatible. `DegradedExpired` will absorb requests that previously waited in a
queue and timed out later. The headline degrade rate may therefore look worse: that is intended
fail-fast behavior, not evidence of a regression. Queue wait, specialist wait, decision/expiry
phase and availability identity are recorded separately. `CleanupMs` records elapsed cleanup
before the ledger save; the debug cleanup phase includes the final save. Eventual run-cost
accounting and the fleet event-pump isolation change require their later implementation stages.

**Weekly trigger.** One CARD-0057 `Prompt` schedule, Daily, Monday `09:00` `Europe/London`,
target `Antiphon-Orchestrator`, `WhenTargetDown=Queue`. Live id
`d687a6bf-e286-4592-92a7-799386235a68` (created 2026-09-05). Recreate with:

```powershell
scripts\antiphon.cmd schedule new `
  --name "Output distiller prompt review" `
  --agent Antiphon-Orchestrator `
  --repeat Daily --at-local 09:00 --days-of-week 1 `
  --time-zone "Europe/London" --when-target-down Queue `
  --prompt-file <path-to-the-PromptText-below>
```

**PromptText** (the schedule body; keep it identical when recreating):

```
Weekly output-distiller prompt review (CARD-0330). Do not read the distillation ledger yourself. Dispatch one Review-role delegate:

scripts/antiphon delegate create --role Review --worktree --level High --expect-about 30 --title "distiller prompt review" --card CARD-0330 --goal "<paste the brief template from docs/orchestration-loop.md section 10>"

Then wait for that delegate's report. Do not edit server/Bundles/output-distiller.md yourself.
```

**Delegate brief template** (the `--goal` the orchestrator pastes; fill the ISO timestamps for
the last 7 days):

```
Review the output-distiller prompt for the window since <since-ISO>.

Read GET /api/distillations/stats?since=<since-ISO> and GET /api/distillations?since=<since-ISO>
(and the Flagged / RejectedOverCompressed / RejectedUnderCompressed rows). Compare each flagged
or rejected sample's raw report with DistilledResult. Judge which prompt sentence caused each
loss or each verbosity.

Evidence bar (must ALL hold before you edit anything): at least 20 distillations in the window,
AND at least one of: 3 or more LostInformation/Noisy flags, OR 10 percent or more of rows
rejected by the gates, OR FullReadAt on 25 percent or more of Applied rows.

If the bar is met: edit server/Bundles/output-distiller.md only. Bump the contract vN line in
that file and OutputDistillation.ContractVersion together. INVARIANTS sentences stay verbatim.
The file must stay at most 3000 characters and keep opening with "You are the Antiphon OUTPUT
DISTILLER (contract v". Do not change OutputDistillationGate or any other gate. Run
InstructionBundleTests and OutputDistillationGateTests. Commit and push a branch. Open a card
in Review with scripts/antiphon card new carrying: the window numbers, the flagged samples you acted on,
the diff, the stamps before/after, and one line of reason per changed sentence.

If the bar is not met: report the numbers and the sentence "no change warranted". Do not open
a card, do not edit the bundle, do not write SystemPromptAppend, and do not type into the
distiller session.
```

**Merge, then restart.** A human reads the Review card and merges or rejects. After a merge,
stop and start the seat (`POST /api/agents/{id}/stop` then `/start`) so the new version
composes. The `BundlesOutOfDate` badge on the agents page is the signal that the running
session is still on the old text. Rollback is `git revert` of that merge and the same
stop/start. The ledger's `BundleStamp` column is how "did v2 do better than v1" is answered.

**What this loop must not do:** write a bundle, `SystemPromptAppend`, or a live session
automatically; edit the INVARIANTS block; grow the bundle past 3 000 characters; change the
gates. The loop tunes what the seat is asked to keep; the gates decide what it is allowed to
drop.


<!-- CARD-0254 preserved source begins -->

## CARD-0254 preserved operational detail

### Preserved Gotcha #4

- **`--scope` is a list of AREA NAMES and/or path globs, and a hold is now a visible `Held` event — never a silent wait** (CARD-0063). The column is `Scope` (was `ScopeGlob`); each comma-separated element is compared independently, area names by EXACT match against [`antiphon.areas.json`](antiphon.areas.json) at the repo root, paths by the old literal-prefix rule. Before this the whole string was one glob compared by string prefix: in 623 live tasks it produced exactly ONE hold, a false one (`card-reopen-cli` held `card-reopen-client` because one label prefixes the other), and missed five genuine collisions where two running tasks' comma-lists shared an element outright. The policy is now per workspace PAIR, not per area: **Shared↔Shared serialises** (one checkout, one `git status`, one `bin/`), **anything with a Worktree only warns** (it collides at merge, and blocking it throws away the parallelism worktrees exist to give), **ReadOnly is outside the lease in both directions**, and an intersection only in a `weight: allow` area (`docs`, the only one) costs nothing. `Delegation:SerialiseSharedWriters` (default **true**) additionally holds a Shared task behind any running Shared task in the same repo *with no scope declared at all* — the skill doc has said since 2026-08-18 that disjoint scopes do not make two shared writers safe, and this is the server asking that question instead of the caller remembering to. An area name the map does not know is ACCEPTED as an opaque label plus a `Warning` event, never a rejected create: a bookkeeping field must not refuse a launch over a typo. CARD-0535: the repository-mutation-lease hold and the concurrency-cap skip now trace through `TraceHeldAsync` like the other holds and name their holder (a Running land on the same repo, else a journal fence, else occupied-by-another-process); a Queued task's hold ages into `HeldAged` at `Delegation:DispatchHeldWarningSeconds` / `DispatchHeldErrorSeconds` (300/900) with attention `DispatchHeld` (`ConditionKey` `dispatch-held:{id}`); dated routing pins are excluded. CARD-0537: a follow-up (`--on-agent`) whose pinned agent is not Idle is the same `Held`/`HeldAged`/`DispatchHeld` path; create refuses 409 `follow_up_agent_blocked` when that agent is parked on a Blocked task; cancel deletes the pool row only when this task ran on it and no other open task still pins it. Nothing enforces what a delegate actually writes — drift is RECORDED at settlement (`ObservedScope`, a `ScopeDrift` event, `drift=` in the completion header) and never blocks, holds, kills or re-types anything; a PreToolUse path hook was considered and rejected because it could only ever be armed in a worktree, where an out-of-area write is already harmless. `scripts/antiphon delegate list-areas` prints the map; the create response prints what your scope just cost; the completion header's `overlapping-running=` names the still-running tasks whose areas this one touched, which is the whole of the merge-ordering deliverable. **Extend the map when two tasks collide in an area, naming it for the work, not the folder** — and never give a glob a leading wildcard in its file name (`Services/*Profile.cs`), because the literal prefix collapses to the directory and the area silently swallows everything in it (`AreaMapContractTests` fails the build on it).

### Preserved Gotcha #36

- **A pre-dispatch failure is reminded on the check ramp until the caller hears, and it counts in the attention feed while that reminder is armed** (CARD-0231; CARD-0220 sent the one-shot `[task … failed]` note via `FailAndNotifyAsync` but nothing ever looked again): `AgentTaskDispatcher.FailAndNotifyAsync` arms `NextCheckAt`/`CheckCount` when `DispatchedAt is null` (`ArmFailureReminder` — first look at the 5-minute ramp base, not `ExpectedDurationMinutes`, because that number describes work that never started). `RemindUnacknowledgedFailuresAsync` (registered in `TickAsync` right after scheduled checks) re-sends the note only while nothing shows the caller has heard — note `Sent`, a human Drop (`Canceled`), `LastPolledResultAt`, or `ReadAt`. A still-Pending note with attempts left is in flight: advance the schedule, send nothing. After 10 reminders the ramp stops; the attention row (`AttentionKind.FailureUnacknowledged`, Error / Broken) stays until acknowledgement. `RunScheduledChecksAsync` must keep filtering to `Dispatched`/`Working` — Failed + `NextCheckAt` is now a legal state and must never reach the check worker.

### Preserved Gotcha #37

- **A killed `git worktree add` leaves git's own `locked initializing` behind, and a locked registration with no directory failed every future dispatch of that task id** (CARD-0220): `WorktreeManager`'s 30 s per-command timeout killed the checkout under IO load (a quiet add of this repo is 5.4 s), the catch deleted the directory, and the timeout's `TaskCanceledException` escaped the dispatcher's per-task catch and killed the tick. `worktree add` now has its own budget (`Git:WorktreeAddTimeoutSeconds`, 180), a timeout is a `TimeoutException`, a failed add rolls back fully (directory → `remove --force --force` → `prune` → branch), `CreateAsync` heals a registered-but-missing worktree (re-attaching the branch, never deleting it), and a dispatch failure reaches the caller as a `[task … failed]` note through `FailAndNotifyAsync`. `git worktree remove --force --force` clears a locked+missing entry in one command; it does NOT clear one whose directory is partially present — delete the directory first.

The preceding CARD-0220 paragraph records historical recovery behavior. CARD-0448 supersedes
its forced-removal, recursive-deletion and unowned healing instructions: uncertain leftovers
are preserved, and only invocation-owned unfinished creation can use guarded rollback.
Use the current CARD-0448 cleanup contract below for operations.

A task branch without its worktree directory (a restart during preparation) is prepared again by the
next dispatch of the same task when the creation record under the worktree root proves it (CARD-0695).
A branch with no registration is attached again where it is, commits included. A registration with no
directory gets the directory back from its own index. Only what an interrupted `git worktree add` left,
with its branch still at the commit it started from, is deleted and made again. Anything unproven or
unreadable fails the task with the exact fact, and removes nothing. The refusal lists the commands to run,
one to a line, for bash or PowerShell. After them the next dispatch prepares the task or names the one
thing still in the way.

### Preserved Gotcha #38

- **A restart can strand "working" forever — two distinct ways** (REQUIREMENT, live miss 2026-08-08, Antiphon-Opus badged Working for 30+ min while idle): (1) *Backfill reordering*: stored transcript sequences are ARRIVAL-ordered — `PersistTranscriptAsync` rebases entries past the session max, so a catch-up sync that lands entries missed during a server restart/stream gap puts stale pre-gap activity ABOVE the already-persisted TurnEnd, and the seq-only working rule read mid-turn forever. Both server `IsWorkingAsync` and client `isWorking()` now carry a timestamp override (record timestamps survive reordering; equal ts keeps the seq verdict); the runner's `TranscriptWorkingState` deliberately has NO override (its mirror is file-ordered). `SessionRunnerEventPump` also catches up ALL runner sessions on every (re)connect — never rely on the lazy GET-transcript sync — and `SyncTranscriptAsync` fires the turn-end queue flush for boundaries that only ever arrive via backfill (the live path dedups them as "seen" and stays silent). (2) *Dead mid-turn process*: a session relaunched after dying mid-turn (reboot/kill) has no TurnEnd coming, ever. The launch paths write a synthetic `SessionRestartBoundary` (a turn END in all working-rule implementations) and, on a genuine `--resume`, queue an auto-continue prompt (`AgentSessionSettings.ResumeAutoContinue`, WhenIdle so it serialises after the launch note). Pinned by `SessionMessageQueueServiceTests` (backfill/boundary cases), `AgentControlServiceIntegrationTests` resume-recovery pair, and the client `isWorking` tests.
<!-- CARD-0254 preserved source ends -->

## CARD-0448 landing evidence and conservative cleanup

CARD-1380 S1: a land takes the OS-backed `land-execution.lock` under the canonical
Git common directory before the repository mutation lease (`landing.lock`). It holds
the execution lock from admission through verification, publication and cleanup. It
does not hold the mutation lease through the verification build: when `PrepareAsync`
returns a verification ticket, `RunLeasedAsync` opens the verification window
(`OpenVerificationWindowAsync`), releases the mutation lease and its read scope
(`LandRepositoryLeaseScope.ReleaseAsync`) and runs `VerifyPreparedAsync` holding only
the execution lock. After the window closes it polls `ReacquireAsync` every 250 ms,
calls `BeginReadScope`, holds `repository_or_source_writer` if a writer appeared, and
only then lets `ResumeAsync` publish and clean up under both (the CARD-1379 window
above). A documentation skip opens no window and keeps the mutation lease throughout.
While the mutation lease is released, a second land on the repository still holds
`land_execution_busy`, and other mutation-lease claims are admitted only as the window
allows. A push to the target from outside the lease, such as a Merge-role fast-forward,
can still move it: the pre-push observation in `ResumeAsync` then refuses
`remote_changed_before_push`, and the target-race retry rebases and verifies again
within `Delegation:LandTargetRaceRetries`. A busy execution lock records
`land_execution_busy` without consuming an attempt. Unfinished child journals
still fence the mutation lease after a restart; loss of the execution lock alone
does not authorize reuse of the land worktree.

A task that waits for a landing's mutation lease names the landing's current step in its `Held`
text (CARD-0743): `Held: repository mutation lease is occupied by task <id> purpose=land
acquired=<time>; landing step: rebasing onto the target, since <time>.` The steps are `fetching and
checking the branches`, `preparing the land worktree`, `rebasing onto the target`, `preparing the
verification build`, `last checks before the push`, `pushing to the remote`, `updating the main
checkout` and `cleaning up the task worktree`. `LandingCurrentStep` reads them from the step times the landing
already saves, and counts only a step that began under the current lease. Without the clause the step
is unknown. The time is the start of the step, so a waiting task gets a row per step, not per tick.

The verification build and its tests are not a step under the lease: they run with the lease
released, behind the verification window. The wait for a build slot is inside that window too. Only a dispatch that cuts a new ordinary task worktree and a
start-ref fetch pass that window. A Shared dispatch, a repair, SourceLanding, Interim or parked task,
and a task whose worktree is already cut but still needs the lease are refused until it closes. Their hold reads `Held:
repository mutation lease is fenced: the landing of task <id> is running its verification build or
waiting for a build slot, since <time> (verification_window_active_or_recovery_required; no recovery needed now).` The
server writes that only for a window it holds open itself, with no other unfinished child. In every
other case the text keeps `verification_window_active_or_recovery_required; inspect <marker path>`.

**Two land worktrees.** A repository has a land worktree, `<worktree root>/land/<id>`, where the
verification build runs, and a rebase worktree beside it, `<worktree root>/land/<id>-rebase`, where
the land rebases, resolves an index-only conflict and regenerates the derived impact index. Both are
detached, locked against pruning, reset before use and safe to delete. A rebase first rewinds to the
reviewed commit's old base. Git gives every rewound file a new write time, and the incremental build
then recompiles projects whose content did not change. So the land worktree moves only once per land,
from the previous candidate to the new one after `Prepared`, and a refused rebase leaves it alone. An
interrupted rebase stays in the rebase worktree until the next land resets it. Admission probes both
for a held index lock.

`Landing:ReuseVerificationArtifacts` defaults to `true`. The verifier retains
owned build generations under
`<git-common>/antiphon/land-verify/v1/<toolchain-key>/`, outside the disposable
land worktree. The key binds the SDK selected in that worktree, OS, process
architecture and explicit Debug configuration. `owner.json` binds repository and
toolchain. Each land target has its own current generation in that root
(CARD-1994): `current` for master, `current-rc` shared by every `rc/*` line, and
a hashed `current-<hex>` for any other target, so alternating rc and master
lands do not rebuild each other's outputs. A generation is marked building
before use and ready as soon as the `dotnet build` child exits normally (exit 0,
or exit 1 for a build error, since MSBuild writes only what compiled), before
any test run; a failed build or test run therefore leaves it reusable and the
next land builds incrementally. A build that was killed or crashed (any other
exit status, cancellation, or a server stop mid-build) leaves it building; the
next attempt reads that mark before scanning any file, marks the generation
`quarantined` and creates a new one.

Each reuse-enabled prepare prunes only that toolchain root under the land execution lock
(CARD-2401). Every lane pointer protects its generation, regardless of ID case. An unreadable
or malformed pointer skips pruning for the entire root (`land_artifacts prune-skipped`).
Only unreferenced, owned, unlinked generation directories directly under the root qualify.
An unfinished `building` generation expires when the UTC write time of its `state` file
is at least 48 hours old. The two newest remaining `building` or `quarantined` generations
survive. Older ones can be pruned by count even within 48 hours. Quarantines have no age
deadline and `ready` outputs stay outside this policy. Each successful deletion logs
`land_artifacts pruned <path>` with `reason=stale_building` or `reason=count`.
Inactive toolchains wait until their next prepare. Foreign markers,
unmarked existing roots and linked paths are retained with a `land_artifacts
cold` diagnostic and a fresh owned temporary fallback. Setting reuse to `false`
selects owned cold outputs for diagnosis. `Landing:BuildSlotMemoryFloorFallbackMinutes` and
`Landing:BuildSlotMemoryFloorFallbackMaxCpuCount` (CARD-1461, default off) bound the verifier's
wait behind the runner's memory floor with an unleased capped build; the rule and the line it
prints are in the desktop land verifier paragraph under Build slots in
[testing-and-build.md](testing-and-build.md).

Build and selected tests share the same artifacts and build slot. Each selected
test invocation writes to a fresh owned results directory; only its exact TRX
path can authorize success. An older passing TRX cannot satisfy a missing report.
S2 replaces the unconditional `base_unchanged` shortcut for new publication.
`Landing:ForceVerificationBuild` defaults to `false`; `true`, a nonempty `--verify`
filter, or any target other than `refs/heads/master` requires a build. AlreadyPresent
still proves exact remote containment without a new publication or a promised build,
even when force-build is set. Historical `base_unchanged` receipts remain readable.

A plain `land` with no review evidence is a normal land. It is gated by the server build
(`LandVerificationPolicy`): a documentation-only diff against master can skip, and every other
diff runs `dotnet build`, plus selected tests only when `--verify` supplies a filter. A Clean
Review does not skip that build. `reviewedSourceClean` is required only when the request carries
review evidence; a missing evidence id is the explicit-caller path, not a refusal. When the build
fails, the land outcome keeps the failing step and the last 40 lines, and `status` prints them.
`status` also names the current phase (`queue`, `admission`, `git`, `build`, `push`, `confirm`)
and when that phase started, and a Completed request stops the no-progress counter.

The land build compiles the candidate rebased onto the target, not the target alone, so a failure
is recorded as a broken target only when the failing land's own diff could not have caused it:
the build output names projects with `CS` compiler errors (`MSB` errors such as copy locks never
count), and that land's diff against the target changes none of those projects, the projects they
reference (transitively, read from the target), or a build input (`*.props`, `*.targets`,
`*.rsp`, `*.sln*`, `global.json`, `nuget.config`, `.editorconfig`, `*.globalconfig`). Changing a
project includes its csproj, files under its directory, and every item include and import it
names (including links). A glob, an MSBuild expression, an unreadable project or an unreadable
diff records nothing. The record is keyed by `TargetBeforeSha` (the target tip before the land)
and refuses for `Landing:KnownBrokenTargetMaxAgeMinutes` (default 30) after the failed land's last
write. Within that window, a later land of the same target commit whose diff changes none of
that closure is refused immediately with `target_build_broken`, without another build, unless a
later build of that commit passed or reached tests. The refusal detail names the failing
operation, task, projects and age, then the overrides, then the saved output. A refused land
records nothing, so it never renews the record. Overrides that need no code change:
`scripts/antiphon delegate land <task> --ignore-known-broken-target` (land body `ignoreKnownBrokenTarget: true`)
clears every recorded broken target when the request is accepted, so the land builds;
`Landing:RefuseKnownBrokenTarget=false` (default true) or `Landing:ForceVerificationBuild` turns
the refusal off. A fix that lies in a referenced project or a build input changes the closure,
so it builds. On `verification_failed` or `target_build_broken`, read the refusal detail before
commissioning a Review.

On master, only regular mode-100644 changes to `docs/**/*.md` and root `README.md`
can skip. The policy reads a NUL-delimited raw diff of the pinned `TargetBeforeSha`
and actual `RebasedSourceSha`, including both names of renames and both file modes.
Empty diffs qualify under the same checks. All other paths, type/mode changes,
links, submodules, malformed output and failed reads build. Bundle Markdown and
docs JSON are build inputs. Review, approval, source checks, publication CAS,
confirmation and cleanup remain required; this is not an advisory-review exemption.

The candidate must also match the audited dotnet-build definition inventory in
`LandVerificationBuildGraph`. A path is included when its lowercased extension
ends with `proj` or is `.props`, `.targets`, `.sln`, `.slnx`, `.slnf`, or `.rsp`,
when the file name starts with `Directory.Build.`, when the lowercased file name
ends with `proj.user` (a tracked `<project>.user` is imported by its project;
CARD-1409, Review 23aedc52 D4), or when the lowercased file name is
`global.json`, `nuget.config`, `packages.lock.json`, `packages.config`, or
`directory.packages.props`. Editing an unrelated script leaves that digest
unchanged, so a docs-only skip still applies. `-Check` and `-Update` refuse an
EmbeddedResource, Content, None, Compile, or AdditionalFiles include that can
select `docs/**/*.md` or the root `README.md`. Matching is case-insensitive and
happens after one `%XX` hex decode of the expanded text. Every such include is resolved from the
definition file's own directory and from each importing project's directory,
including through another import. The nearest `Directory.Build.props`,
`Directory.Build.targets` and `Directory.Packages.props` above a project count as
imported, and so does a tracked `<project>.user` beside the project; their
includes resolve from the importing project's directory (CARD-1409, Review
23aedc52 D3 and D4). An `Import`
`Project` path that starts with `$(MSBuildThisFileDirectory)` or
`$(MSBuildProjectDirectory)` is expanded from that property and is not prefixed
with the importing file's folder again. `$(MSBuildThisFileDirectory)` in an
include is that file's directory. `$(MSBuildProjectDirectory)` is the directory
being checked. An `Import` `Project` path that still contains an unknown
`$(...)`, an `@(...)` item reference or a `%(...)` metadata reference is refused
and is not followed. There is no allow-list: `$(MSBuildExtensionsPath)`,
`$(NuGetPackageRoot)` and `$([MSBuild]::GetPathOfFileAbove(...))` refuse too, so
a future chained `Directory.Build.props` that needs one of them changes the audit
first (CARD-1409). An `Import` with an attribute other than `Project`,
`Condition` or `Label`, such as `Sdk`, is refused; `Condition` is not evaluated,
so a conditional import is still followed. An `Import` `Project` is split on `;`
as MSBuild splits it, and every non-empty part is audited as its own import
(Review 23aedc52 D1). Each part must be tracked at HEAD inside the repository as
a `*proj`, `*proj.user`, `.props` or `.targets` file: an empty `Project`, a path
outside the repository, a path absent from HEAD or a tracked file with another
extension is refused, and the message names the importing file, the whole
attribute text and the resolved path. A part that contains `*` or `?` is refused
outright, whatever it matches: land digests only definition files, so a later
non-definition match of an accepted wildcard would never be re-audited (Review
23aedc52 D2). The real repository has no wildcard import; a future one changes
the audit first. `Microsoft.Common.props` and `Microsoft.Common.targets` import
`$(MSBuildProjectExtensionsPath)$(MSBuildProjectFile).*.props` and `.*.targets`,
`obj/` by default, and the audit does not follow those wildcards either: a
tracked definition file under any `obj/` path segment, in any letter case, is
refused by its path whatever it contains, and a definition file that sets
`BaseIntermediateOutputPath`, `MSBuildProjectExtensionsPath` or
`IntermediateOutputPath` is refused because a redirected extension directory
cannot be evaluated; reading one of those properties inside another property,
as `Directory.Build.targets` does, is not setting it (CARD-1409, Review 8989ece8
F1). The inventory already digests a tracked `obj/` `.props` or `.targets`, so
no manifest covers such a tree and a docs-only land builds. Beyond those
named refusals the audit is default-deny (CARD-1409, Review 31c77116): a
definition file may set only an allow-listed property name, wherever the
`PropertyGroup` sits and including a task `Output` `PropertyName`; declare only
an allow-listed item type, each under a rule (a path item such as `Compile`,
`Content`, `None`, `EmbeddedResource`, `AdditionalFiles`, `EditorConfigFiles`,
`GlobalAnalyzerConfigFiles` or one of the repository's own target-time items
must stay inside the repository and never select docs markdown or the root
README; a `ProjectReference` must resolve to a tracked `*proj` from every
directory it is evaluated from; `PackageReference`, `FrameworkReference` and
`InternalsVisibleTo` are bare names; an include carrying `@(` or `%(` refuses;
item metadata names are allow-listed per item type, so a `ProjectReference`
`AdditionalProperties` or `Properties` and any unknown name refuse);
and hold under `<Project>` only `PropertyGroup`, `ItemGroup`, `Import`, `Target`
and an allow-listed `<Sdk>`, with an allow-listed `Sdk` attribute. Every
tracked `.rsp` is parsed: each non-comment line is one of `-nodeReuse`,
`-maxcpucount`, `-verbosity` or `-nologo` with a checked value, and `-p:`,
`-property:`, `@file` and any other switch refuse. The lists are seeded from
the tracked definition files and kept in the script and in the CARD-1409 plan's
inventory; anything outside them refuses naming the file and the construct, so
a new property, item type, SDK or switch is a reviewed edit of the script,
never a silent acceptance. The failure names the definition
file, the construct and the include, or the import path when the import cannot be resolved.
Regenerating the manifest does not approve that include. A file item is
classified by what it resolves to, not by its spelling (CARD-1409 repair 4,
Review 937bb1c9): every `$(...)` in a path item's `Include` or `Update` is
expanded from the tracked definition files' own property values (the two
directory properties, an output or intermediate root, a `Pkg*` path property
with `GeneratePathProperty`, an `MSBuild` task output, every `PropertyGroup`
value of the name), a reference the audit cannot resolve statically refuses by
name (`$(MSBuildStartupDirectory)`, `$(DocsDir)`, an `Exec` output), and a path
rooted at an output or package root accepts any tail without `..`. The resolved
pattern is expanded against every blob tracked at HEAD with a real glob matcher,
honouring `Exclude`: the root `README.md`, an exact `docs/` path other than the
one allow-listed input (the CARD-0449 captures JSON, by exact path), a wildcard
whose first segment can be `docs` or is `**` (whatever it matches today), and a
markdown or text match outside the document allow-list seeded from the real tree
each refuse naming the resolved path. A property value that reads a file through
a property function outside an output root, or whose literal part is a `docs/`
path, refuses. Every resolved path goes through one normaliser before it is
compared (CARD-1409 repair 5, Review f0fb9035): a segment the Windows land host
would read differently (a trailing `.` or space, a `:` past the drive prefix, an
8.3 `~1` short name) refuses naming the segment, for includes, excludes,
imports, project references, output-root tails, tracked matches and tracked
definition paths alike; a free-text property value is read as the host reads it
and refuses only when that reading is `docs/` or the root README. Item
operations form a closed table (the CARD-1409 plan's O-table): `Include` and
`Update` are censused, `Update` metadata included; `Exclude` and `Remove` only
subtract (metadata on a `Remove` refuses); `KeepMetadata`, `RemoveMetadata`,
`KeepDuplicates`, `MatchOnMetadata` and an element with no operation refuse by
name; any other attribute is metadata that must be allow-listed. ProjectReference
admits `IsAspireProjectResource` as Aspire resource-registration metadata; it does
not change the project closure or reference evaluation globals. Unknown metadata
names still refuse in both attribute and child-element form. A path item
whose pattern reaches a tracked symbolic link refuses naming the link. Every
item or import text is read in MSBuild's order by one pipeline (CARD-1409
repair 6, Review c64987ea): properties and metadata are expanded with their
values in escaped form, the expanded text is split on `;` (an escaped `%3B` is
not a separator, a `;` inside an expanded value is), each part is decoded once
(`%252E` is the literal `%2E`, a malformed escape stays literal, `%00` refuses)
and only then normalised, so an escape a property value splices in is read as
the path the build reads; a decoded `$(` is literal text, an escaped `*` is
read as a wildcard for an include and dropped from an `Exclude`, and the tail
of a file-reading property function may not climb out of its output root. A
property-value part that carries an item, metadata or property-function
reference is skipped on its own and the other parts of the same value are
still classified (CARD-1409 repair 7, Review 7db88932). Where only the two
directory properties are expanded (an `Import`, a property-value path, a name
item), the text is split on `;` first and a directory property at the start of
each part is that directory, so `a;$(MSBuildThisFileDirectory)b` is `a` and
that directory's `b`, as MSBuild expands before it splits (CARD-1409 repair 8,
Review d43d1e4a). A tracked definition path holding a character
MSBuild escapes in `$(MSBuildProjectDirectory)` (`%`, `$`, `@`, `;`, `'`,
`(`, `)`, `*`, `?`) refuses by name, because MSBuild leaves the same characters
unescaped in `$(MSBuildThisFileDirectory)` and the audit does not re-implement
that escaping (CARD-1409 repair 9, Review 4ecdb753). An `Import` is followed as described above. Target bodies are not
evaluated beyond that: a task parameter (`Exec`, `Copy`, `ReadLinesFromFile`)
can name any file and the audit refuses no task (CARD-1409 plan D-18, D-27). Any other definition-file edit still changes the
digest, so the skip stops until the manifest is regenerated.

The fingerprint is SHA-256 over ordinal-sorted `git ls-tree -r -z <candidate>`
records selected by that inventory, each terminated by NUL (mode, type, object ID, path).
The `land-graph-audit` command (`scripts/antiphon land-graph-audit`) writes
`server/Application/Services/LandVerificationBuildGraph.manifest.txt`: the uppercase
digest, then the selected count. That embedded manifest is the audited fingerprint,
never a hand-edited constant and never accepted from the candidate. A missing,
short, or non-hex manifest, a digest or count mismatch, an unreadable tree, and a
definition-file change force a build. Unknown repositories build. No MSBuild
evaluation is run to decide a skip.

Author-time `-Update` requires the pre-check and real MSBuild evaluation. CARD-1528
also checks every tracked definition's evaluation expressions, including inactive
branches, imported definitions and custom/default item metadata. Filesystem property
functions and unknown, dynamic or chained call identities refuse; only the explicit
lexical members in `EvaluationExpressionPolicy` are admitted. Exactly pinned Target
bodies keep their separate reviewed trust boundary; OS pins do not exempt evaluation
expressions. CARD-1540 also refuses timestamp metadata, dynamic metadata-name arguments
and plain properties outside the explicit reviewed set. Every evaluation element that reads
a reviewed environment knob (including OS) needs an exact pin on its own attributes and
direct text, even in an inactive branch. Only MSBuildThisFileDirectory and
MSBuildProjectDirectory are admitted without these pins. The recorder and canary remain additional checks. `-Check` validates the
pre-check and exact digest/pins record. The record's SDK line retains the author-time
evaluator identity as provenance and must name a canonical stable SDK release selectable
by the hashed `global.json` (currently a stable pin with `rollForward: latestMinor`;
other policies and prerelease pins refuse until explicitly qualified). `-Check` always
requires a built evaluator (`-ToolPath` or the documented default path) and successful
real evaluation under the checking host's SDK before accepting, even when the recorded
SDK matches that host. This catches docs reached by SDK imports, items or globs, without
rewriting any approval records. Updating the record still requires successful real
evaluation and records the SDK used. The evaluator does not restore and does not run a
target. It evaluates each solution pass on its own clock: twice the loaded Linux pass
measured by task `359ea86b` on server2 at load 55-68 on 2026-12-25 (43.7 s, so 88 s),
and on Windows at least the 120 s one-pass floor from qualification
`28bbb58e`, which finished a pass and then refused because both passes and the canary copy
shared one 120 s wait. That Windows 120 s floor is provisional until a Windows pass
duration is recorded. The 2026-10-29 sample at `8004259c` (22.328 s, 45 s) is the prior
Linux pass budget. Every finished phase prints `timing: Antiphon.sln <phase> elapsed <s> s of <budget> s`,
and a timeout prints `exceeded <budget> s (elapsed <s> s)` (CARD-2498), so a Windows `--check` log records
the pass duration that floor is waiting for. The canary uses a byte copy. Its Linux budget is twice the
copy-phase p95 rounded up. That copy clock is `EvaluationBudget.MeasuredLinuxCopyP95Milliseconds`;
it does not follow the pass constant. On 2026-12-25 one copy stopped at 79.0 s of the 77 s
budget, so the p95 is 79,000 ms and the budget is 158 s (one observation, provisional).
Debug task `9695a5d3` measured the copy inside `--check`
on server2 at `77ba2e55` on 2026-11-26, with one-minute start loads of 19.62 to 68.19.
Of 21 samples, 20 completed and one hit the 90 s diagnostic cutoff. Counting that
timeout above the completed copies, nearest-rank p95 was 38,305 ms, which gave the prior 77 s.
The earlier 2026-11-19 measurement at `42d7af1f` had 20 completions, p50 2,315 ms and p95 3,751 ms,
which gave the 8 s deadline. The 2026-10-29 samples 1957 ms, 2253 ms and 2249 ms
remain the Windows multiplier base in `EvaluationBudget.MeasuredCopyP95Milliseconds`.
The Windows copy budget is PROVISIONAL with three native
samples: task `0a72f317` on DESKTOP-KTLKPIF measured the existing `CanaryRepository.Create`
at 33515.1436, 25745.3282 and 25641.6397 ms on 2026-10-29. The prior 12 s budget failed
on the combined tree. Nearest-rank p95 is 33515.1436 ms;
`EvaluationBudget.WindowsCopyMeasurementMultiplier` is `ceil(2 * 33515.1436 / 2253) = 30`,
giving 68 s after rounding. Evidence is retained at
`C:\Antiphon\releases\task-0a72f317\copy-samples.json`; remeasure on the next native
qualification. A canary directory left when the audit script process itself dies
is not swept on the next run. Raise the Windows pass floor by editing
`EvaluationBudget.WindowsPassFloorSeconds`, the Linux copy measurement by editing
`EvaluationBudget.MeasuredLinuxCopyP95Milliseconds`, and the provisional Windows multiplier by
editing `EvaluationBudget.WindowsCopyMeasurementMultiplier`, all in
`tools/Antiphon.LandGraphAudit.Core/EvaluationBudget.cs`, from a fresh measurement. The audit
(`LandGraphAuditGate`) waits for the evaluator's `ceiling`, which adds only `EvaluationBudget.StartupGraceSeconds`
(60). A timeout still exits 2. `not-built` lines
stay informational and do not refuse. A landing batch whose own records drifted runs the land-graph-land-refresh command (`scripts/antiphon land-graph-land-refresh --base <batch-base>`) before land: it refreshes once, commits only the land-graph files, re-runs `--check`, and never asks. A bare `-Update` outside that land path stays forbidden. This policy
adds zero land-time runtime work: land still compares the embedded manifest only.

The differential canary evaluates every project twice: pass 1 in the real checkout, pass 2
in a sibling byte copy. The copy set is the tracked files, the untracked files Git does not
ignore (`git ls-files --cached --others --exclude-standard`) and every `docs/**/*.md`
rewritten to a fixed canary text, plus one added `docs/c1483-canary/canary.md`; the root
`README.md` is left out. No git-ignored file is copied, so pass 2 sees what a clean land
checkout has. Pass 2 must evaluate without a refusal, and its properties, imports and item
rows (item type and FullPath, with the two repository roots normalised) must equal pass 1.
One row is tolerated: an item row pass 1 has and pass 2 lacks entirely, whose FullPath is an
existing file inside the repository, reached through no file or directory link, outside the
copy set and absent from the copy. That is a git-ignored file a local run left in a default
glob, such as `tests/Antiphon.E2E/TestOutput/` under the default `None` glob (rc `7f8e9fd1`
C1385). Everything else still refuses: a property or import difference, a changed
multiplicity, a row only pass 2 has, a missing row for a copied (tracked or untracked) file,
for a link or for a path outside the repository, and any item gated on an ignored file
(`!Exists('bin-x/App.dll')` around a docs `Content` item), because pass 2 evaluates the
clean state and its docs check or the comparison sees the dependency. Content is out of
scope: rows carry names, never bytes, and `EvaluationExpressionPolicy` admits no filesystem
property function, so evaluation cannot read an item's bytes. An empty placeholder in pass 2
for each ignored item file was tried first and removed: it restored the file's existence and
approved a docs item gated on its absence (Review `436ebdc6` D-1).

A skip records `Stage=Verify`, `Outcome=Skipped`, `Detail=non-code`, with
`VerificationPassed=false`. The landing's `VerificationCommand` records
`Skipped(non-code)`, target/candidate SHAs and the audited graph fingerprint;
structured logs include task, operation, request and decision reason. Executed
builds keep their existing slot accounting and failure refusal. A skipped build
takes no compiler slot. The repository mutation lease remains held throughout.
Stable paths alone are
not timing evidence; real cold/warm measurements remain post-activation work.
This is master-first work; RC adoption and activation require the operator's go.

The task detail's `landing` object records operation identity, phase, source/verified/remote
SHAs, publication and cleanup separately. AlreadyPresent records independent containment
without claiming a push. A failed or interrupted publication can follow local target advance.
Legacy event prose and disappeared branches grant no cleanup authority. Re-POST preserves an
unfinished operation; cleanup retry requires its saved receipt and fresh remote containment.

Automatic removal now refuses opaque ignored files, dirty/mismatched sources, unregistered
leftovers and unknown receipts. CARD-0459 adds typed `SettledTask` retirement (explicit
`NoFurtherWorkspaceUse` release, unique full-task owner, remote containment) and cleanup-only
retries of a confirmed publication. The Hangfire job `antiphon:worktree-residue` (daily 10:00
Europe/London) is the only scheduler; `WorktreeJanitorHostedService` is no longer registered.
`PruneStaleAsync` remains fail-closed (`typed_removal_authority_required`). Shortening TTL or
invoking the janitor does not grant deletion authority. A retirement claim is refused by a
workspace-use `Launch` row only while that row's owner is live (CARD-0664): a task that is
Queued/Dispatched/Working/Blocked or has a pending land, a session that is
Created/Starting/Running/Stopping, or a row younger than `WorktreeResidue:LaunchGraceMinutes`
(default 15). Other `Launch` rows are orphans; the claim releases them. Task settlement, cancel
and dispatch failure, land outcome, session exit, kill and launch failure, and a refused
admitting operation release their rows after their own commit. Herdr adoption attributes its row
to the adopted session. `WorktreeResidue:Execute` ships false;
activation is a commissioned deploy after Review/land, and CARD-1446 S4d presumes S4a-S4c are
deployed first: copy-based evidence retention, the `**/.antiphon/**` evidence default, and the
Publication lane's pacing. The daily job runs the abandoned-landing reconciler first, whatever `Execute` says. `WorktreeResidue:AbandonedLandingDays` (default 7; 0 disables) marks an Active unpublished landing in a resumable phase Refused when the task is terminal, no land request is pending or live, and the row is older than that many days. A `PushStarted` row whose push exit is 0 or was never recorded stays for a human. A queued cleanup retry stamps the operation's `landing:<opId>` cursor
`NotBefore = now + WorktreeResidue:CleanupRetryCooldownDays` (default 7; 0 disables) and the lane
holds it as `cooldown` until then; a `Refused` cleanup with `WorktreeResidue:MaxCleanupRetries`
(default 3; 0 disables) earlier queued retries becomes `Cleanup=Abandoned` (one `LandingCleanup`
event, worktree kept, candidate `Refused/cleanup_abandoned`) and leaves the lane; an explicit
`land` on the task is its retry path. `MaxActionsPerRun` stays 25. A daily run writes a cursor-backed `Held` candidate row
only when the candidate's `<Lane>|<Outcome>|<ReasonCode>` differs from the cursor's `LastOutcomeKey` (its last
non-preview verdict); action rows and preview rows are always written, run counters count every evaluation, the
run log says `candidates=M rows=N unchanged=M-N`, and `Retention:WorktreeResidueHeldRowRetentionDays` (default 30;
0 disables) prunes `Held`/`Preview` rows older than that while keeping run headers and action rows (CARD-1446
D-5). CARD-0452's ignored-content guard is
unchanged. Failed-add
rollback and stale-registration healing retain uncertain state for inspection. They no longer
force-remove or recursively erase a directory. This increases residue intentionally.

**Creations that were cut off (CARD-2829).** A task can end while its worktree is being created, so that its row
names no folder and no branch. The daily scan reads the creation record of such a folder or branch
(`<worktree root>/.antiphon/worktrees/`), which is written before the folder exists. With
`WorktreeResidue:Execute` on it removes both through the guarded removal, only when:

- exactly one task has the short id, it has ended, and it and the record are older than
  `WorktreeResidue:MinSettledMinutes`;
- no task records the folder or the branch, and no open task, session or reservation uses it: an open task also
  does when it merges into the branch, starts from it, or is a child, follow-up, repair, review or verification of
  its owner;
- its registration in `.git/worktrees` has not changed within `MinSettledMinutes`: a person who unlocked the
  worktree or added it again works in it (`creation_registration_recent`);
- the repository lease is free (a creation holds it to its end, in any server) and stays held to the end;
- branch and HEAD never left the commit they started at, another branch or tag still has that commit, and the
  folder holds nothing of its own.

A checkout that git still marks `locked initializing` is first finished: there a missing file is git's own
unfinished work. A file that is changed, cut short, added or ignored keeps the folder. Without that mark a
missing file counts as a change. The `Inventory` row names the task and says `creation_unclaimed` when a run with
`Execute` would try the removal, otherwise why it is held. A refused one waits 24 hours, so the next daily run
tries it again. The run's action budget goes first to those not tried for the longest time. A folder without a
record stays `identity_unknown`.

**Removal siblings (CARD-2401).** Each preview and daily scan records every matching
`.card-task-<id8>.removing-<key>` directory under the worktree root as
`Inventory` / `Held` / `set_aside_present`, even with execution off. The scan checks
the name, path key and directory type without following links. A sighting has no task,
branch, cursor or retry and grants no deletion authority. Only the original guarded
removal can resume with its required evidence. A scan can precede that removal in the
same run. [Compare paths across runs](ops-http.md) to identify persistent siblings.
Directory timestamps can predate the rename.

**Automatic desktop worktree release (CARD-0824 S4a, CARD-2672, on by default).** The single Hangfire job
`antiphon:desktop-legacy-release` wakes at `15,45 * * * *` UTC with non-overlap and zero automatic retries.
It reads the configured desktop drive through `WorkspaceDiskPressure` once per enabled wake. An ordinary wake
skips before loading candidates if this scope started a non-preview tick in the previous 45 minutes, even
if the process restarted with that tick unfinished. A fresh warning, emergency or hold allows both wakes.
Acceleration depends on CARD-2639 desktop alarm support. Missing, disabled, stale or recovered readings use
ordinary cadence. With 60/40/20 GiB warning, emergency and hold floors, each level starts strictly below its floor.

`WorktreeLegacyRelease:MaxReleasesPerTick` defaults to 100. Ordinary ticks use at most 50 of that ceiling.
Pressure uses the full ceiling. Both budget 25 minutes by default and pause five seconds after work.
These are limits on starts. Removal can still be refused. Direct ticks and previews bypass wake spacing.
After server activation verify one UTC registration and compare first-day removals against newly eligible
trees, oldest waiting age, deferral reasons and free space. The run log includes mode, budget, checks,
unseen and due counts, lease deferrals and elapsed milliseconds. Retained evidence and held trees can
still fill the volume. Leave the separate daily residue executor off.

For each desktop tick, join the summary's `RunId` to details by `ReleaseRunId`
(CARD-2401). Each measured retirement logs `TaskId`, `RunnerId` and
`RemovedPayloadBytes`. The summary sums those bytes and counts `MeasuredRetirements`,
including measured empty checkouts. Subtract that count from `Retired` to find
unmeasured completions such as journal replays. Compare `Retired` with the durable
run's `removed` count. Dry runs, holds, refusals, deferrals and partial work add
no measured retirements. The total is gross logical file length removed from the
desktop checkout, including disposable outputs and evidence sources. It excludes
Git administration, links, retained copies and remote mirrors. A resumed delete counts
only surviving approved files. Partial deletion or a lost tick can leave bytes unreported.
Sparse allocation, hard links and retained evidence can make free-space changes differ.
These measurements exist only in logs. Outside writes to owned paths are unsupported
and can invalidate measurements or cause data loss.

**Build-output prune (CARD-2696).** After its releases, the same tick deletes old build output from finished
`card-task-*` trees that it has not released, including trees it holds as dirty or unpushed. It removes only
git-ignored `bin`, `obj`, `bin-*` and `node_modules` folders that hold no tracked file. Source, `.git` and
everything under `.antiphon` stay. The task must have finished at least
`WorktreeLegacyRelease:PruneMinTerminalHours` (24, minimum 24) ago, and the newest write inside the folder must be
that old too. The release's owner holds apply (live, land pending, sync debt, shared path, live session, open
dependent, leased slot), plus any active release and any live workspace reservation. For both phases a pending
land also holds the task it adopts its source from, and an open Review or verification holds its subject.
A folder is kept whole when it contains a link (`folder_link`), a nested repository (`nested_repository`), a
protected or unknown name (`folder_protected`) or a recent write (`folder_young`). Each folder is renamed aside
before it is deleted. Windows refuses that rename while a process has a file open or its working directory below
the folder, so the folder stays intact (`folder_held`). Linux has no such refusal, and the job is off there.
The prune writes its own run (Scope `desktop-legacy-prune`, Lane `DesktopLegacyPrune`), only when a tree is ready.
Rows are `pruned`, `would_prune`, `nothing_to_prune` or the first reason a folder was kept. A tree an owner holds
writes no prune row. The log line `Desktop build-output prune run` gives folders, bytes, skips by reason and
elapsed time. Kill switch `WorktreeLegacyRelease:PruneBuildOutput=false`, re-read before every tree and folder.
It is off by code default and on in `server/appsettings.json`.

`DesktopLegacyReleasePolicyService` files a SYSTEM release (`CallerIdentity = system:desktop-legacy-policy`)
for a terminal desktop `card-task-<id8>` worktree and retires it through `TryRetireAsync` and guarded removal. Operator Q-3
(2026-11-03) ships it on: `Enabled=true`, `Execute=true`. Kill switch `WorktreeLegacyRelease:Enabled=false`
(re-read before every row, so it also stops a running tick; an invalid hot reload counts as disabled).
Preview with `POST /api/agent-tasks/worktree-residue/desktop-legacy-release/preview` (operator only,
always dry, runs while disabled). Settings are scalars only: a shape validator refuses an array, object or null.
<a id="reported-desktop-worktrees"></a>
**Reported non-Code worktrees (CARD-0670).** The server ships with
`WorktreeLegacyRelease:UseRunnerRetentionForNonCode=true` and
`WorktreeLegacyRelease:ExecuteNonCodeRetention=false`. Leave `WorktreeLegacyRelease:Execute` on.
With these settings, eligible younger tasks get a `would_release` row only. Early checks and retries
do not delay the 48-hour release or count against its retry limit. Build-output prune and salvage-ref
prune continue as before.

The shorter window applies only to Plan, Review, Investigate and TestDesign tasks with a nonblank
stored `Result`. It starts at completion and lasts `RunnerWorktreeRetention:MinTerminalHours`
(default and desktop minimum 12 hours). A next stage of `land` or a HEAD outside the merge target
on origin holds the folder. Publication to the task branch or a rescue ref alone is insufficient.
Card status does not affect this decision. Each tick inspects up to ten such folders within its
existing budget, including holds. An open continuation on the same agent holds the original even
before it acquires a directory.

**Review the full list before enabling removal.** As operator, POST the preview route above for a
snapshot. It lists holds and `over_cap` deferrals but does not advance the inspection cursor.
For the full list, collect successive `RunId` values from the server's `Desktop legacy release run`
log lines with `preview=False`. For each run, GET `/api/agent-tasks/worktree-residue/runs/{runId}?page=0`
and increment `page` until you have read `totalRows`. Combine the `DesktopLegacyPolicy` rows by task ID
and path. Inspect the `would_release` paths and branches, and follow each deferred folder through
later runs until it has a verdict. Scheduled runs check unseen folders first, then the least
recently checked. They omit unchanged holds and deferrals, so retain earlier pages. An unchanged
dirty or unpushed folder logs its reason once. Guarded removal can still refuse a listed folder.

Only after deploying the new server and checking the list may you set
`WorktreeLegacyRelease__ExecuteNonCodeRetention=true`. Older servers reject the unknown key at startup.
Set it back to `false` to stop these releases, including ones already filed. An activated release
pins the merge target, keeps both branches across retries and leaves runner storage to the runner
policy. Selection and filing run outside the repository lease. Guarded removal yields to waiters
between mutations. Outside writes to owned worktrees are unsupported and can cause data loss.

At `WorktreeLegacyRelease:MinTerminalHours` (48 hours by default), the legacy policy takes over for
every role, regardless of the early execution switch. This includes cherry-picked branches, tasks
with a next stage of `land` and tasks without reports.
Both policies require no land, sync debt, shared path, live
session, open dependent (a child task, continuation, a task started from its branch, or a queued task whose requested start
ref or base task names it; a start or base ref names the branch in any spelling git resolves, such as
`heads/<branch>`, `refs/heads/<branch>`, `<branch>^{commit}` or `<branch>~0`, an origin remote-tracking
spelling, and in any letter case, CARD-1701) or leased runner slot. Its leaf matches `^card-task-<id8>\z`
under `Git:WorktreeBasePath`, and it is a clean linked worktree with HEAD on its branch. Publication requires
containment in its own origin branch when present, otherwise the merge target. If that proof fails,
the exact `refs/heads/rescue/<full hyphenated task GUID>` on origin at HEAD also proves publication.
Legacy filing pins the selected ref. Early filing additionally requires containment in the merge
target and pins that target. Removal checks the saved destination under lease.
Only the legacy policy drops the local branch. A reported task with a next stage gets a `Superseded` disposition naming the ref and commit.

Under the legacy policy a blank `Result` qualifies only for SYSTEM release with no next stage, report file or declared deliverable
(path, bundle, PDF, ref or files). The reason records the missing report and published ref. The report digest
stays null and `MissingReportReviewed` stays false. A new report, handoff or artifact invalidates that
authority on the next attempt. Manual release and card-done review rules still apply independently.
Run rows use Scope `desktop-legacy-release` and Lane
`DesktopLegacyPolicy`. Held reasons: `live_owner`, `settling`, `name_control_character`, `slot_managed`,
`leaf_mismatch`, `outside_root`, `slot_leased`, `land_pending`, `sync_debt`, `path_shared`, `live_session`,
`report_missing`, `dependent_open`, `release_active_other`, `directory_absent`, `reparse_point`,
`main_worktree`, `source_dirty`, `status_untrusted` (git status warned, e.g. a directory past MAX_PATH or unreadable), `source_changed`, `unpushed`, `remote_unverified`, `refused_recheck_pending`,
`retry_exhausted`, `worktree_path_too_long` (CARD-1714: the guarded removal refused before the move-aside because an entry, named as it
will be once set aside, reaches MAX_PATH, which the no-follow delete cannot open on Windows; nothing moved),
`worktree_path_unsupported_name` (the same for a name a plain Win32 path cannot open: a DOS device name such as the
`nul` Git Bash leaves for `2>nul`, with or without an extension, or a trailing dot or space; the log names the path), plus the
retirement service's own codes. The guarded removal's own re-check (`LandingGit.InspectAsync`, also every land's
source inspection) runs the same `-c core.longpaths=true` status and refuses a clean listing that warned on stderr as
`status_untrusted` (CARD-1714). **Dirty or unpushed trees are never removed**: the
Held row (path, branch, head SHA, origin tip, reason) is the evidence, and removal stays the caller-filed path.
**Reflog-only commits are salvaged first (CARD-1708, operator 2026-11-05)**: before the move-aside, each commit that
only the tree's HEAD reflog (old or new id of any entry), its HEAD or its branch reflog reaches (no branch, tag or
remote-tracking ref does) gets `refs/antiphon/salvage/<taskId>/<sha>` (at most 64 per tree after dropping commits
another one reaches), a direct ref created from nothing and never through a symbolic ref; an existing one with that
commit is kept. A reflog read or ref write that fails, or a salvage name that is symbolic (even dangling, Review
39f7bfe1) or names another object, refuses the removal (`reflog_salvage_failed`, `reflog_salvage_over_limit`,
`reflog_salvage_collision`) while nothing has moved; the switch is read before the first write and as each write
starts, so an off switch writes no ref. An executing tick prunes, under the repository lease (a busy lease keeps
everything), only the salvage refs of a task whose every release is Complete and finished
`WorktreeLegacyRelease:SalvageRefRetentionDays` (30, 1..3650) ago and whose own reflog is that old, never a symbolic
one; an unfinished or retried release keeps its refs. The switch is re-read before each delete and as it starts, and a
refusal stops the tick (Review 9222cb00 B-1..B-4). Dry runs and previews prune nothing.
Ignored files go through the CARD-0665 gate. Never pre-purge output directories by hand. Protected or unknown
files can hold the entire tree even under build output, and retained evidence must be copied first.
Outside modification of an owned checkout is unsupported and risks data loss.
<a id="what-a-guarded-removal-reads"></a>
**What a guarded removal reads.** Entry kinds (file, folder, link) come from each folder's own listing, not from one
read per path; on Linux a stat per entry stays, because a listing there cannot tell a pipe from a file. Every tracked
or evidence file is read in full three times: for the receipt before the move-aside, which also proves the bytes are
the commit's; for custody after the move, while the tree can still be put back; and just before its own unlink, on
Windows with writers shut out. Between the last two, a file is read again only when its size or write time moved. A
rewrite that restores both is caught by the read before the unlink, so it stops the delete part-way: the file stays in
the recorded set-aside tree. Nothing is remembered from one attempt to the next. Git's clean form of CRLF files is
asked for once, before the move. Build output is listed and never read.
A refused system release whose command removed nothing reopens a
new attempt on its next due tick (60 min doubling to 24 h, at most `MaxRefusedAttempts` = 5); a caller-filed
release keeps the one-command rule. Repository or workspace contention marks the task checked even on
resume, behind unseen work and then in least-recently-checked order, without a refusal or delay. Every
pre-check counts against the run's `ActionBudget` whatever its outcome. A held tree waits for its backoff (60 min
doubling to 24 h). Unseen trees go first, oldest completion first. A missing directory without a release is
recorded once until task facts change. An unchanged Held or `over_cap` row is not rewritten (review 1dcb8d90 D-2). A tree whose pre-check
passes but whose filing the retirement service refuses (for example `mutation_excluded`) backs off the same way
(60 min doubling to 24 h); a change of the task's status, attempt, completion time, path or branch resets that
backoff (CARD-1701). **An unknown key under `WorktreeLegacyRelease` (a misspelling such as `Enabeld`) stops
server startup**: the binder refuses unknown keys and `ValidateOnStart` fails with an
`OptionsValidationException` naming the section, like an out-of-range value or an array. A hot reload that adds
one makes the settings invalid, which the policy treats as disabled (Warning `settings_invalid`, no tick) until
the key is fixed; it never falls back to the shipped-on defaults. A runner listed in
`RunnerWorktreeRetention:Runners` keeps its mirror (CARD-1677 owns it, row reason
`runner_mirror_owned_by_retention`); the desktop half is still retired.

Repository mutation exclusion uses the canonical Git common directory. Before publishing
`antiphon/children/<id>.json`, each mutating Git, worktree or verifier invocation takes
`antiphon/child-locks/<id>.lock` under that directory (`<id>.shared.lock` on Linux). Updating the PID replaces only
the JSON. Normal completion removes the journal after exit and stream drain, closes
the owner's handle and removes the lock file. A leftover lock file alone is harmless.

On Linux the server holds a shared lock with close-on-exec. Only the nominated
child takes its own shared lock via `/bin/sh` and `/usr/bin/flock`. Before executing
the command it checks the server's open descriptor through procfs while holding
the lock. Its helpers inherit that descriptor. Recovery probes exclusively, also
recognising the old exclusive `.lock` format. An older server sees a missing lock
for new entries and leaves them fenced. After a crash,
startup and mutation admission take `landing.lock` and remove valid entries whose
locks are free, including start intents without PIDs, completed roots, verifiers and
`remote-prep-push`. A busy repository defers this work. A held lock keeps the entry
even across PID namespaces. A live preparation push still allows other mutations.
An unreadable lock or invalid record keeps the fence. A legacy Linux entry without a
lock needs manual inspection and removal. Check for these before moving the server.
The inspector can still display old PID information for diagnostics.

Use one server per repository and a local disk or a Docker volume on the same host
with working `flock`. A helper that closes inherited descriptors and outlives all
holders can escape the fence. The production container's init exits with the server,
ending its remaining processes. Outside writes to these files are
unsupported and can invalidate the ownership proof.

On Windows, index regeneration is the exception to manual recovery. Each SDK
command gets a private kill-on-close job before its gate can approve a launch.
The gate and SDK omit WindowsApps aliases from PATH because a packaged helper can
leave the job. Under `landing.lock`, startup or admission can stop the recorded
gate by PID and start time. Release requires both the disappearance of the named
job and a free child lock. An older index record without a job ID, a surviving
lock holder or an uncertain lookup keeps the journal for inspection.

Other Windows entries require manual recovery. A held lock means the operation
is live. For a free lock, the command checks the recorded PID and start time when
available. A new intent without a PID is recoverable, as is a completed root.
An old intent without a lock or PID needs manual inspection and removal.
Git for Windows can leave a hook running after the owner exits.

Preview with `scripts/antiphon recover-repository-children --repository "<checkout>"`
(`scripts\antiphon.cmd` on Windows). Verify that descendants have exited before
repeating the printed command with `--execute --confirm-descendants-exited`.
The command holds `landing.lock`, retains live or uncertain records and never
kills a process. Exit 3 means busy or retained evidence. Exit 0 means none remains.
Leave Git locks, sequencer state and publication evidence intact. Retry the original
operation through its normal recovery path.
Antiphon inspects every registered repository's child journal at startup, on a fenced
land or dispatch, and every `Alarms:SweepMinutes` (15 by default). A stale record raises
a `RepositoryChildJournalStale` attention row with the recovery command; orchestrators
watch the attention feed for this condition.

Creation records now distinguish unfinished intent from a completed/reused checkout. An
owned missing checkout can be reconstructed from its recorded Git admin/index without
forcing checkout over surviving files. Failed-add rollback requires unchanged initial SHA,
registration and an empty status including ignored contents; unknown hook output is retained.
Local child cleanup also rechecks its captured parent SHA, checkout and sequencer state.

A changed preparation at `Verified`, before any target-advance intent, requires an explicit
request and fresh leased source inspection to open a new operation. Source, target, target
checkout, destination and selected verification-filter changes require fresh preparation;
the old operation and pins remain. Automatic recovery cannot replace it, and an operation
that has started target advancement or publication must retain its unresolved evidence.
After rebase, the source must still match HEAD observed when that command completed before
the preparation can be recorded or a local child merge can advance its parent.

The CARD-0448 continuation is not rollout-ready until its complete verification matrix and
creation-recovery/admission coverage are accepted. Do not deploy a checkpoint independently.

## Origin branch deletion after a confirmed land (CARD-0824 S2)

Ships **off**. `PublishedBranchDeletionService` (Hangfire `antiphon:published-branch-deletion`, every 15
minutes, registered only while the flag is on at startup) deletes a landed task's origin branch. Settings
(`Landing:`): `DeleteSourceBranchAfterPublication=false` (re-read before every row, so switching it off
stops a run in flight), `SourceBranchDeleteDelayMinutes=1440`, `SourceBranchDeletionAfterUtc=null` (backlog
cutoff: only publications confirmed strictly after it are eligible; null means none), `MaxSourceBranchDeletionsPerRun=25`,
`SourceBranchDeletionRunnerIds=[]` (drained runner volumes), `SourceBranchDeletionDryRun=false` (classify and
recheck only: no runner call, no push, no row write).

A branch is deleted only when every one of these holds, in this order:
- the landing row is a confirmed publication (`AgentTaskLandingState.HasPublication`), schema 3, no recovery
  or adoption land, confirmed after the cutoff and at least the delay ago; refused, held, failed and
  unconfirmed lands are never touched;
- the source is a delegate branch (`feat/card-task-<8hex>` or `feat/card-<n>-<stage>-<8hex>`), never the
  target, master, `rc/*` or any other name;
- the source identity the lease is taken on holds (`SourceRemoteSha == ReviewedSourceSha == OriginalSourceSha`);
- no open dependent: the owner itself reopened, another open task naming it as `WorktreeBaseBranch`,
  `WorktreeBaseTaskId`, `RequestedWorktreeBaseTaskId` or `RepairSourceTaskId` (CARD-0753), an open task on
  the same branch, an open task that merges into the branch (`MergeTargetRef`), starts from it
  (`WorktreeBaseRequestedRef`, `WorktreeBaseRef`; any spelling, also `origin/<b>^{commit}`), or follows
  (`FollowUpOfTaskId`) or reviews (`ReviewSubjectTaskId`, `VerificationSubjectTaskId`) its owner (CARD-2845), a
  pending land request of another task on the branch, or a card on the branch that is not `Done`. Open is Queued,
  Dispatched, Working or Blocked. A dependent defers (`Deferred dependent_open`), re-evaluated every sweep and free of
  the run bound. `BranchDeletionDetail` names the link and the task that hold now, for example
  `merge_target_open: <id>`; a task event is written when the link changes, not when another task takes over the same
  link. A row already `Deleting` whose origin branch is gone finishes whatever opened since;
- every runner that held the branch is in `SourceBranchDeletionRunnerIds` (else `Deferred
  runner_volume_not_enabled`);
- under the repository lease, a **fresh** read shows origin's target still contains the published SHA (else
  `Kept publication_not_contained`), and origin's branch is still at `SourceRemoteSha` (else `Kept branch_moved`,
  no push);
- each of those runners deletes its own `refs/heads/<b>` and `refs/remotes/origin/<b>` first
  (`WorkspaceBranchRefsDelete`, capability `workspaceBranchRefsV1`): it refuses a checked-out branch, a ref
  ahead of the leased SHA, a non-delegate name and an unknown expected object. Any refusal, missing capability
  or transport failure defers with origin untouched.

Then the `Deleting` intent is saved, the delete is pushed with `--force-with-lease=<ref>:<SourceRemoteSha>`
(a branch that moved meanwhile is refused and kept), origin is read again, and only after it is absent is the
desktop `refs/remotes/origin/<b>` removed (with its old value, at or behind the leased SHA). The desktop
`refs/heads/<b>` (land cleanup owns it) and the `refs/antiphon/land/**` pins are never touched, so a reverted
land keeps its original source commits locally; there is no automatic revert detection, and the 24 h delay
is the window for a manual revert. The landing row records `BranchDeletionState` (`None`, `Deferred`,
`Deleting`, `Deleted`, `Kept`), `BranchDeletionAt`, `BranchDeletionReason`, `BranchDeletionDetail` and
`RunnerRefsDeletedAt`; one `LandingBranchDeletion` task event is written per state or reason change (for
`dependent_open` also per change of the link).

**Enable order** (operator; each step gates the next):
1. CARD-1677 runner retention is active on every runner to be listed (`workspaceRetentionV1` advertised),
   and that volume's drain checklist below is green.
2. A windows-native run of CP-12 and CP-15 of the S2 test design is green (the sweep runs in the desktop
   server).
3. Set `SourceBranchDeletionAfterUtc` to the enable time (no historical backlog) and keep
   `MaxSourceBranchDeletionsPerRun=25`; optionally run one pass with `SourceBranchDeletionDryRun=true` and read
   its log lines.
4. A one-land canary on a disposable branch with delay 0 proves the real GitHub endpoint (protection,
   credentials, latency); then restore delay 1440.

**Per-volume drain checklist** (CARD-0824 amendment §3.3). A runner volume may be added to
`SourceBranchDeletionRunnerIds` only when:
1. CARD-1677 is active on that runner (`workspaceRetentionV1` advertised);
2. one retention preview run, read across every page, shows no `task-*` row with terminal ≥ 24 h in
   `would_remove`;
3. every kept row has a reason the operator accepts (dirty, unpushed and similar);
4. no S1 slot is `Releasing` or quarantined with a custody class (`ledger.json`).
A legacy mirror that retention keeps still has its branch checked out, so the runner op refuses
`branch_checked_out` and origin keeps the branch: the safe direction for the CARD-1008 recycle audit.

## CARD-0443 receipt-backed cleanup checkpoint

The [CARD-0443 plan](superpowers/plans/2026-09-14-card-0443-receipt-backed-cleanup-plan.md)
adds one durable cleanup attempt per land request. The attempt records independent
initial/retry command intents, first Git failure, capture and final component facts.
Committed command slots remain spent across restart. This journal is evidence, not
deletion authority: every removal still requires the current receipt, genuine lease,
canonical identities, remote containment and both content inspections.

After a failed directory removal, the coordinator checkpoints its result and captures
bounded Handle and native delete-access observations. Only a normally exited nonzero
Git removal plus an identity-validated native sharing error 32/33 can nominate one
additional ordinary Git removal. Checkpoint, capture and retry work share a monotonic
ten-second allowance, including one 250 ms delay. Partial or unknown state retains
residue. Branch deletion is never retried automatically.

Configure `WorktreeLockDiagnostics:HandleExecutablePath` as an absolute trusted Windows
executable path. Collection requires existing elevated access and completed Handle
license setup; the server does not elevate, search PATH, accept the license or invoke
a shell. Missing prerequisites are recorded as unavailable. The independent native
probe does not delete or modify files. Observed owners are not authority to stop them.

Task detail and the existing immutable Outcome expose bounded capture evidence, with
prior-request provenance when appropriate. Successful cleanup keeps `LastReason` null
while retaining earlier diagnostics. The existing complete UserPrompt receipt remains
the delivery verdict. Worktree release logs distinguish `StopRequested`, `StopReturned`
and `StopFailed`; none asserts operating-system process exit.

This is an implementation checkpoint, not rollout acceptance. Ordinary test coverage,
worker-death/delivery cuts and real Handle qualification remain incomplete; see the
[Code checkpoint](investigations/2026-09-14-card-0443-code-checkpoint.md).

## Land request and caller receipt (CARD-0467)

An accepted request has its own identity before a landing operation exists. A hold
records the current reason, writer and episode without consuming an attempt. Blocked
writers still exclude landing. Publication, cleanup and caller receipt are separate
facts; a Succeeded delegate is not evidence of publication. A terminal land transaction
owes a durable notification, and an independent worker recovers the same keyed queue
row. Only a complete correlated UserPrompt after the attempt floor confirms receipt.
Status polling does not discharge it. Unexpected execution failures persist a bounded
`terminalFailureCode`, `failureDiagnosticId` and exception type on the request (and in
the Outcome body) without claiming a source refusal; Git inspection failures may add a
fixed command template, exit code and generated diagnostic code, never raw stderr.
The same diagnostic identity correlates the request row, terminal event, notification
and server log. The StageTestDesign delivery inventory and
StageReview audit require producer-to-recipient evidence for changed asynchronous paths.

### Code, ordinary Review, Land, then Mutation (CARD-0478)

Code implements tests, runs every ordinary V/R, commits/pushes and returns `next: review`,
even with zero PCs. Review is separate for every complexity and judges the diff, ordinary
evidence and pending guard/PC inventory read-only. It does not require executed PCs before
land. Clean Review returns `next: land`, defects `next: code`; preserve the original Code
task ID as landing owner. Code's cost is authoring plus ordinary V/R; Mutation's is every
PC/variant plus discovery and reporting. TestDesign retains both numeric floors and their sum.

Before implementation land, create or discover one ordinary same-board Backlog companion:
`Post-land verification: <original identifier>`, label `post-land-verification`, stable key
`post-land-verification:<original-code-task-guid>`. Record full board/card GUIDs, Code/Review
task IDs, reviewed C, plan, commissioning project (including null), pending PC inventory and
`publication pending`. Append the reverse link through a content revision; preserve existing
human description and metadata. Serialize commissioning, inspect linked threads/tasks after
interruption and reconcile conflicting duplicates before dispatch. Missing acknowledgements
never authorize duplicate cards/tasks. The stable text key is discoverable, not DB uniqueness.
Exclude these cards from fresh feature picking; never Spawn a card session for a companion.

Order `scripts/antiphon delegate land <original-code-task-id>`. Its correlated publication outcome starts
the continuation, not a synthetic next-stage report. Only structured HasPublication for
Landed, AlreadyPresent or LandedWithResidue qualifies. Queued land, task success, push exit,
local advance, event prose and LandRefused do not. Record O (operation), L=VerifiedSourceSha
and R=ObservedRemoteTargetSha alongside ordinary-reviewed C; rebase can make C differ from L.
Mutation tests L, even after master advances or reverts. Changed implementation needs fresh
ordinary V/R and Review; never relabel C evidence as L.

Update the same companion with O/L/R. Use a file-backed brief containing the Review handoff
verbatim, full reports/plan, all PC IDs/variants, both card GUIDs, Code/Review task IDs,
C/O/L/R, restart target for context and the persistent evidence root:

```sh
scripts/antiphon delegate create --role Review --card <original-card-guid> --read-only --dir '<code-worktree>' --title 'ordinary review' --goal-file '<review-brief-file>'
# After Review and companion recording:
scripts/antiphon delegate land <original-code-task-id>
# After confirmed publication and required deployment:
scripts/antiphon delegate create --role Mutation --card <verification-card-guid> --worktree --source-landing <operation-guid> --title 'post-land mutation checks' --expect-about <pc-floor-plus-analysis> --goal-file '<mutation-brief-file>'
# After settlement, restoration and durable evidence:
scripts/antiphon delegate cleanup-verification <mutation-task-id>
```

Use the same commissioning project and authorized repository. SourceLanding accepts only a
fresh Worker/Mutation/Worktree, no standing pin, OnAgent, Shared, ReadOnly or merge target.
Record the accepted task ID in a companion revision. Admission serializes same-O open tasks
including Blocked; a 409 names the existing task or refusal. Preserve the pending obligation
after quota/sign-in/capacity refusal; no silent provider fallback. A new explicit same-O attempt
requires prior terminal evidence/restoration assessment. Normal task queues own running-state
visibility; no tick creates cards or spends quota. Next-card Code may use its own Worktree.

Before mutation check exact managed creation, HEAD=L and clean tracked source/index; inventory
outputs. Await all commands, use exact-method green/compiling-defect/intended-red/restore/fresh-
build/green cycles and retain nonzero counts/assertions per variant. Higher-tier analysis runs discovery even with
zero PCs; Low does not locate sites. Missing tests or repairs become findings. Do not reset, substitute latest master,
commit/push even evidence amendments, merge, land or deploy from the snapshot. Use local
inherited execution only; never give snapshot access to an external executor, broker, remote
service or pre-existing process. Preserve full evidence/restoration outside the worktree at
the assigned common-Git verification root. Interrupted work retains contaminated paths.

Original Done means shipped: ordinary V/R and Review passed, publication confirmed, companion
recorded and other explicit deployment/acceptance conditions met. Close with C/O/L, Review ID
and `post-land Mutation pending: <companion>`, never PC-clean. Companion activity cannot reopen
the original automatically. Existing card statuses and explicit tracker actions are unchanged.
All PCs/variants and discovery clean after restoration: Mutation `done`, `next: none`; caller
closes the companion with L, counts, evidence and restoration. Findings: `done`, `next: decide`;
caller reads the full report, creates linked remediation and keeps verification open. Incomplete,
interrupted, unavailable or unknown evidence is failed/blocked, not clean. Explicit abandonment
uses Canceled with reason/successor, never Done/Clean.

Mutation's `next: decide` is a triage continuation, not automatically AskUserQuestion. Distinguish
coverage survivor/missing detection from reproducible unmutated-L product regression, invalid/
noncompiling/equivalent control and infrastructure failure. Report Where/Failure/Why/Fix,
severity, guard/PC and C/O/L evidence. Check the companion thread before creating each actionable
remediation; group one root cause. Forward fix at current target through ordinary V/R, Review
and a new land. Record O2/L2 and explicitly commission a new snapshot on this companion; old
Found evidence remains at L. Never automatically reland the original, revert a surviving mutant,
reset or force-push master. A justified revert is a new reviewed commit and deliberate landing.
Only real operator choices belong on a NeedsDecision move/reopen revision and attention feed;
do not create an alert-sink message or new status for a finding.

Cleanup is separate from both publication and test verdict. CleanupVerification irreversibly
seals this task's complete launch set, imports exact native receipts and reads fresh committed
authority under the genuine repository lease before deletion. A started attempt requires the
original container's descendant-zero observation and drained output; dead root, terminal row,
kill success or worker restoration alone never proves custody. Never-reserved evidence is a
separate closed path. Every attempt, exact L/creation/registration/ref, no owners/sequencer,
restoration and hashed task-owned outputs must match. Unknown files, dirty/replaced trees or
missing/unsupported custody remain actionable residue. No force or recursive deletion.
Terminal-task CleanupVerification can terminate Linux containment. A Windows seal does not
terminate, and that host's existing linger and kill-on-close job remain. A successful kill
is not a receipt and is not a source-clean verdict. The task orchestrator invokes
CleanupVerification after Succeeded, Failed, or Canceled settlement and retries unresolved
residue. That call is the explicit Linux release. It is not periodic and it has no age
deadline. Dead-host recovery kills only the recorded container and stays Unknown: it does
not manufacture a receipt, and snapshot removal stays refused. A live host that adoption
could not take stays alive. The orchestrator asks the operator to verify the terminal task,
the exact binding, namespace, container, and host pid plus start identity, stop that host
through an owned handle, and reissue CleanupVerification. Missing or unreadable accounting
is never zero. Prolonged Draining and unresolved Unknown are warnings only.
A restored Failed/Canceled battery may clean without changing its verdict.
See docs/testing-and-build.md for the restoration schema and docs/ops-http.md for inspection.

Ship source admission, launch custody, no-autosave/no-land fences, cleanup and these contracts
together. Complete ordinary Code and Review before landing/deploying the feature. The caller
uses the canonical main-checkout runbook and verifies loaded SourceLanding behavior, composed
Code/Review/Mutation hashes and runner/host tracking directly; health alone is insufficient.
Only then commission the feature's own pending PCs. Never use a prose-only, Shared or Debug
fallback. Preserve active PC commands: await and restore through their owner before adopting
the new order, keep evidence at its tested SHA and rerun affected controls at the actual L.
No pins/holds/quotas, historical reports, role ordinals or parser tokens change; `verify` still
aliases Review and optional `--stage Verify` remains outcome accounting.

## D-2 advisory policy (CARD-1281)

Code and Review must apply this policy alongside their stage contract. The shared
`delegate-basics` bundle points here because the stage bundles retain their existing
size caps and verbatim instruction guards. A summary does not replace this policy.

Required checkpoint obligations in the Code and Review stage contracts remain enforced. Missing required rows, zero counts, unjustified unlisted/ungated runs, broad runs without named invariant/cost or unprovable builds leave verification incomplete. Missing acceptance, lost assertions, failed tests and inadequate tests remain substantive.

FINDINGS (D-2): Report product/acceptance behavior, verification completeness and advisory documentation separately; record introduced/inherited/unresolved attribution independently. No Review rerun solely for advisory docs/evidence corrections, and no Code repair solely for them. Missing trustworthy required verification remains an incomplete gate, never fabricated Clean/Full or an introduced regression. Initial ordinary Review remains required. Preserve historical outcomes and costs; an unclassified legacy Found still needs Review, never relabeling.

EVIDENCE: Existing same-source receipts may be attached/corrected through deterministic receipt validation and an append-only audit without another model Review. If required execution is absent, request only the exact missing selection once. Until the correction validator/audit exists, or if source identity/provenance is unprovable, retain the incomplete gate. A finding override or recovery command cannot manufacture newly validated execution or Clean.

ADVISORY SOURCE: Freeze the reviewed Code branch; publish the valid reviewed tip first, then commission a separate Docs helper with no open product acceptance. Retain its exact committed SHA and delta digest; use its own unlatched explicit caller approval, never the old Review or reviewedSourceClean. An Interim-latched owner/helper cannot use this path. Eligibility requires inspection of the full delta and its consumers: ordinary narrative only, excluding instructions, policy, test selections, schemas, executable examples, generated inputs, configuration and mixed code. Unknown meaning or unsupported content takes ordinary Review; Markdown extensions alone prove nothing. Comment exemptions remain refused until a language-aware equivalence proof is implemented, excluding directives, annotations, suppressions, generated inputs and behavior-bearing documentation.

D-2 next-stage classification: advisory-only follow-ups are recorded separately and do not force Code or another Review. Substantive repairs or exact missing execution require code; incomplete verification never authorizes land. Final Review may authorize land only when behavior has no substantive finding and required verification is complete. An ungated run, a broad run without a named invariant, a missing row, a zero count, or an unprovable build is verification incomplete and is exact missing execution: its next stage is code for that selection once, never land and never another Review only to relabel it.

ADVISORY (D-2): No Review rerun solely for advisory docs/evidence corrections; initial ordinary Review still applies. Keep behavior, verification completeness, advisory corrections and introduced/inherited/unresolved attribution separate. Missing acceptance, failed tests or untrustworthy required verification cannot become Clean/Full by relabeling. Run an exact missing selection once; attach existing same-source receipts only through deterministic validation and append-only audit when available, otherwise retain the incomplete gate. Preserve historical outcomes/costs. Freeze reviewed source: publish its valid tip first, then use a separate Docs helper's exact SHA, delta digest and unlatched caller approval for inspected narrative-only corrections. Never copy the old Review/source-clean assertion, use an Interim latch escape, or classify instructions, policy, executable/generated/configuration content or unproved comments as narrative.

<a id="verification-rounds"></a>
## Interim and Final verification rounds (CARD-0544, dormant)

Every new Code/Review task carries verification profile v1. `Final` is the default and the only
round that can approve a land: Review reports `ordinaryScopeCompleted: Full`, a Clean Final/Full
outcome binds the exact reviewed SHA, and the completion header shows
`verification=Final; scope=Full; final-review=none`. `Interim` is opt-in per card
(`codeVerificationPolicy`/`reviewVerificationPolicy = AllowInterim`) and only while
`InterimVerification:Enabled` and the nightly backstop readiness receipt/monitor are current; it
runs the selection recorded in a committed plan section against a Clean Final baseline, caps its
handoff at `next=review`, and latches the owner so land requires a later Final/Full Review. The
feature ships disabled with every card `FullOnly` and no enablement path; do not request Interim.
Completion notes of profile-v1 tasks are durable obligations (see
[session-runtime-invariants.md](session-runtime-invariants.md)); dispatch from the header's
`next=`, never re-read the body.

The first Code and the first Review of a card always run `Final`. The 2026-11-30 [standing rule](#standing-operating-rules) defines the current scope of Final verification. The earlier Final recipe was the plan's closed checkpoint rows, the touched and named classes, the batched guards (policy sweep, mechanical contract, TaskPlatformGuidanceTests, layering rows), evidence-diff, merge-tree, and the red/green plus mutant evidence. The whole Unit lane is owned by the nightly backstop and the rc qualification run, not by per-task Final; a failure there gets a Debug task under the rc run-group repair loop. An
omitted `--verification-round` is `Final`. `Interim` is explicit only: the card's role policy must
allow it, and the request names `--verification-subject` (the original landing owner),
`--verification-baseline-outcome` (a full-scope Review outcome) and `--verification-selection-file`
(the committed selection as JSON). A refused Interim request is never resubmitted silently as a
different round. A clean Interim Review routes to a fresh Final Review of the unchanged
candidate, never to land; a latched owner lands only with a Clean Final/Full Review.

CARD-0835 adds an explicit `reviewedSourceClean: true|false` line to the bare Review evidence
block. Review may report true only after its complete required checkpoint selection passes
`validate-checkpoint-receipt.ps1` (or the tool's equivalent) for `reviewedSourceSha`, with
`dirty=0`, stable clean source and verified build binding. Settlement stores the nullable
assertion on the Review outcome. Evidence-backed land admission and every unpublished resume
require true; missing or false returns `review_evidence_source_not_clean`. Old outcomes remain
null and need a fresh Review. An authorized explicit caller SHA without a Review evidence ID
retains its separate approval path; a rejected evidence ID never falls back to that path.
Supplying no review evidence is valid: a plain `land` is gated by the server build, and a review
does not skip that build.

<a id="reviewed-merge-publication"></a>
**Publication merges (CARD-2605).** Freeze the owning task ref at the approved merge M.
Review the full delta from remote master T to M, including generated files and resolutions.
Keep the task history check and run `scripts/antiphon evidence-diff --base <T> --head <M>`
if the ranges differ. At M apply `scripts/antiphon land-graph-audit --check` and the
[land-graph refresh rule](#land-graph-refresh). Report inherited drift and renew approval
and proof after any tip change. Reuse valid receipts at M or run the missing required
selection in the assigned worktree pinned to M, with head proof for Code/Review and strict
proof where Merge requires it. Run
`scripts/antiphon checkpoints validate --evidence <report.json> --expected-source-sha <M> --rows <ids>`
and the applicable pack checks. Record the selection, counts, SHA, clean status and build
provenance. With only parent receipts, even for an identical tree, report
`reviewedSourceClean: false`.

After checking exact remote containment, schema 3 preserves M when the approved input is M
itself with exactly two parents and T first. Land skips rebase, applies normal verification
and publishes by fast-forward. If master moves during verification and still lacks M,
`remote_changed_before_push` ends this request. Obtain a fresh approval on the new base and
submit a new request. Only Merge may integrate master under [CARD-2086](#merge-master-moves-card-2086).

## Expectation watchdog (CARD-0650)

An enabled, explicit board directive can run a minute Hangfire observation sweep independently
of tracker ticks and ordinary caller-note delivery. It watches queued pipeline age, a proven
dispatch-wide fence, in-flight capacity below the configured runner targets, dispatched tasks
without usable sessions or task-local activity, and undelivered caller notes. It records durable
episodes and Check/card audits, prompts the standing orchestrator through the direct session
input path, and pages the configured operator conversation if the prompt is unsafe, uncertain or
unanswered by its persisted deadline. The orchestrator answers with a whole line
`[expectation-ack:<nudge-guid>]` followed by the action or reason; that answer does not clear a
still-observed condition. An unanswered episode receives operator reminders within the configured
repeat bound and no periodic retyping. This watcher observes repository journals only; CARD-0648
owns recovery. Check `GET /api/expectation-watchdog?boardId=<guid>` for actual scan and delivery
state before relying on it.
