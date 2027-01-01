import { notifications } from '@mantine/notifications'
import type { KeyboardEvent } from 'react'
import { keepPreviousData, useMutation, useQuery, useQueryClient, type QueryClient } from '@tanstack/react-query'
import { ApiError } from '../../api/client'
import {
  reviewEngineKeys,
  reviewRunChangedKeys,
  type CloseReviewRunRequest,
  type CreateReviewRunRequest,
  type DryRunBulkPublishRequest,
  type FindingResponseRequest,
  type ReplyIntentCorrectionRequest,
  type GateDecisionRequest,
  type QueueScope,
  type ReviewGateDto,
  type ReviewRoundRequest,
  type ReviewRunDetailDto,
  type ReviewRunFilter,
  type ReviewRunSummaryDto,
  type RunFindingResponse,
  type SaveWorkflowRevisionRequest,
  type WorkflowGraphDto,
  type WorkflowScope,
} from '../../api/reviewEngine'
import { getReviewRunOtlpTrace, getReviewRunTrace, reviewTraceKeys } from '../../api/reviewTrace'
import { reviewProblem, notifyReviewError, runExistsForHead } from './reviewErrors'
import { currentReviewApiMode, reviewApi } from './reviewApi'
import { IN_REVIEW_STATUSES } from './runs/runFilters'
import { useReviewUiStore } from './useReviewUiStore'

/**
 * Query and mutation hooks for the review engine (contract: docs/features/012-review-engine/api.md).
 * In HTTP mode `ReviewRunChanged` keeps these fresh; refetch on focus and a poll cover a dropped
 * connection (30s, or 10s for a run that is queued or running). In fake mode `useReviewLiveUpdates`
 * does the same job, so there is no poll. Every mutation reports its failure as a notification
 * with the problem `detail` and `code` (`notifyReviewError`).
 */
const POLL_MS = 30_000
const IN_FLIGHT_POLL_MS = 10_000

const isHttp = () => currentReviewApiMode() === 'http'
const live = () => ({ refetchInterval: isHttp() ? POLL_MS : (false as const), refetchOnWindowFocus: true })

function invalidateRun(queryClient: QueryClient, runId: string | undefined) {
  for (const queryKey of reviewRunChangedKeys(runId)) void queryClient.invalidateQueries({ queryKey })
}

export function useReviewRuns(filter: ReviewRunFilter = {}) {
  return useQuery({
    queryKey: reviewEngineKeys.runList(filter),
    queryFn: () => reviewApi().listRuns(filter),
    placeholderData: keepPreviousData,
    ...live(),
  })
}

export function useReviewKpis() {
  return useQuery({ queryKey: reviewEngineKeys.kpis, queryFn: () => reviewApi().getKpis(), ...live() })
}

export function useReviewRun(runId: string | undefined) {
  const http = isHttp()
  return useQuery({
    queryKey: reviewEngineKeys.run(runId ?? ''),
    queryFn: () => reviewApi().getRun(runId!),
    enabled: !!runId,
    refetchOnWindowFocus: true,
    refetchInterval: (query) => {
      if (!http) return false
      const status = (query.state.data as ReviewRunDetailDto | undefined)?.status
      return status && IN_REVIEW_STATUSES.includes(status) ? IN_FLIGHT_POLL_MS : POLL_MS
    },
  })
}

const VISIT_MS = 5 * 60_000

/**
 * Tells the server the viewer has this review open, on opening and while the page is visible, and answers when they last did. Cached for the
 * page only: the next opening asks again.
 */
export function useReviewVisit(runId: string | undefined, signedIn: boolean) {
  return useQuery({
    queryKey: ['review-visit', runId ?? ''],
    queryFn: () => reviewApi().recordVisit(runId!),
    enabled: !!runId && signedIn,
    gcTime: 0,
    refetchInterval: VISIT_MS,
    refetchOnWindowFocus: 'always',
    retry: false,
  })
}

export function useReviewFindings(runId: string | undefined) {
  return useQuery({
    queryKey: reviewEngineKeys.findings(runId ?? ''),
    queryFn: () => reviewApi().listFindings(runId!),
    enabled: !!runId,
    ...live(),
  })
}

/** Candidates dropped before publishing (GitHub #79); read only when the section is opened. */
export function useDroppedFindings(runId: string | undefined, enabled: boolean) {
  return useQuery({
    queryKey: reviewEngineKeys.droppedFindings(runId ?? ''),
    queryFn: () => reviewApi().listDroppedFindings(runId!),
    enabled: !!runId && enabled,
  })
}

/** GitHub #274: the reviewers' lookups; read only while the tab is open. */
export function useContextLookups(runId: string | undefined, enabled: boolean) {
  return useQuery({
    queryKey: reviewEngineKeys.contextLookups(runId ?? ''),
    queryFn: () => reviewApi().getContextLookups(runId!),
    enabled: !!runId && enabled,
  })
}

/** GitHub #280: `q` is a review list query (the chips and the search box combined); blank is the whole queue. */
export function useReviewQueue(scope: QueueScope, login: string | undefined, q?: string) {
  return useQuery({
    queryKey: reviewEngineKeys.queueScope(scope, login, q),
    queryFn: () => reviewApi().getQueue(scope, login, q),
    placeholderData: keepPreviousData,
    ...live(),
  })
}

/**
 * The workflow graph a run used: its snapshotted revision (immutable, so cached for good), or the
 * default workflow when the run has no revision id.
 */
export function useReviewWorkflow(revisionId: string | null) {
  return useQuery({
    queryKey: revisionId ? reviewEngineKeys.workflowRevision(revisionId) : reviewEngineKeys.defaultWorkflow,
    queryFn: () => (revisionId ? reviewApi().getWorkflowRevision(revisionId) : reviewApi().getDefaultWorkflow()),
    staleTime: revisionId ? Infinity : 5 * 60_000,
  })
}

/** The server's step catalogue for the draft editor; fixed for the server's lifetime. */
export function useWorkflowSteps() {
  return useQuery({ queryKey: reviewEngineKeys.workflowSteps, queryFn: () => reviewApi().getWorkflowSteps(), staleTime: Infinity, retry: false })
}

export function useReviewWorkflowPolicy(runId: string, revisionId: string | null) {
  return useQuery({
    queryKey: reviewEngineKeys.workflowPolicy(runId, revisionId),
    queryFn: () => reviewApi().getWorkflowPolicy(runId, revisionId),
  })
}

/**
 * Who the review UI acts as (`GET /api/review-me`). In HTTP mode the server resolves it (identity,
 * or `Review:DefaultViewerLogin` until identity lands); in fake mode it is the banner's "Viewing
 * as" person. Gate permissions come from each gate's `viewerCanDecide`, not from this.
 */
export function useReviewMe(options: { enabled?: boolean; viewer?: string } = {}) {
  return useQuery({
    // CARD-2933 review: a caller that knows the signed-in viewer keeps one answer per viewer (the prefix still invalidates all).
    queryKey: options.viewer === undefined ? reviewEngineKeys.me : [...reviewEngineKeys.me, options.viewer],
    queryFn: () => reviewApi().getMe(),
    staleTime: isHttp() ? 5 * 60_000 : 0,
    enabled: options.enabled ?? true,
  })
}

/** Manual intake (`POST /api/review-runs`); the caller navigates to the new run. */
export function useCreateReviewRun() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: CreateReviewRunRequest) => reviewApi().createRun(request),
    onSuccess: (run) => queryClient.setQueryData(reviewEngineKeys.run(run.id), run),
    // GitHub #209: a run already on this head is shown in the New review dialog, with "Start a new run anyway"
    onError: (error) => {
      if (!runExistsForHead(error)) notifyReviewError('Review not started', error)
    },
    onSettled: (run) => invalidateRun(queryClient, run?.id),
  })
}

/**
 * Reads the text typed into "New review" (`POST /api/review-runs/resolve`). No notification on
 * failure: the modal shows the refusal under the text box.
 */
export function useResolveReviewIntake() {
  return useMutation({ mutationFn: (text: string) => reviewApi().resolveIntake(text) })
}

/**
 * `POST /api/review-runs/demo`. A 404 means the server has demo seeding off: the button hides for
 * the rest of the session instead of reporting an error.
 */
export function useSeedReviewDemo() {
  const queryClient = useQueryClient()
  const setUnavailable = useReviewUiStore((s) => s.setDemoSeedUnavailable)
  return useMutation({
    mutationFn: () => reviewApi().seedDemo(),
    onSuccess: (result) => notifications.show({ color: 'success', message: `Loaded ${result.total} demo review${result.total === 1 ? '' : 's'}.` }),
    onError: (error) => {
      if (error instanceof ApiError && error.status === 404) {
        setUnavailable(true)
        notifications.show({ color: 'gray', title: 'Demo data is off on this server', message: reviewProblem(error, 'Review:DemoSeedEnabled is false.').detail })
        return
      }
      notifyReviewError('Demo data not loaded', error)
    },
    onSettled: () => invalidateRun(queryClient, undefined),
  })
}

/** One submitted review: every drafted reply on the run, posted together (one code-host notification). */
export function useRespondToFindings(runId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (responses: RunFindingResponse[]) => reviewApi().respondToRun(runId, responses),
    onError: (error) => notifyReviewError('Review not posted', error, 'The review API refused the replies.'),
    onSettled: () => invalidateRun(queryClient, runId),
  })
}

/** GitHub #320: Confirm fixed or Still present on a finding's unconfirmed fix-check verdict. */
export function useDecideFixVerdict(runId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ findingId, decision }: { findingId: string; decision: 'fixed' | 'present' }) => reviewApi().decideFixVerdict(findingId, decision),
    onError: (error) => notifyReviewError('Answer not saved', error),
    onSettled: () => invalidateRun(queryClient, runId),
  })
}

export function useRespondToFinding(runId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ findingId, request }: { findingId: string; request: FindingResponseRequest }) => reviewApi().respondToFinding(findingId, request),
    onError: (error) => notifyReviewError('Reply not saved', error),
    onSettled: () => invalidateRun(queryClient, runId),
  })
}

/** GitHub #190: corrects what a classified reply means (recorded as a learn signal). */
export function useCorrectReplyIntent(runId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ findingId, eventId, request }: { findingId: string; eventId: string; request: ReplyIntentCorrectionRequest }) =>
      reviewApi().correctReplyIntent(findingId, eventId, request),
    onError: (error) => notifyReviewError('Correction not saved', error),
    onSettled: () => invalidateRun(queryClient, runId),
  })
}

/** GitHub #363: "Retry now" on a finding whose sync failed: the retry route, not refresh (refresh does not retry). */
export function useRetryFindingSync(runId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (findingId: string) => reviewApi().retryFindingSync(findingId),
    onError: (error) => notifyReviewError('Retry failed', error),
    onSettled: () => invalidateRun(queryClient, runId),
  })
}

export function useGateDecision(runId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ gateId, request }: { gateId: string; request: GateDecisionRequest }) => reviewApi().decideGate(gateId, request),
    onSuccess: (run) => queryClient.setQueryData(reviewEngineKeys.run(runId), run),
    onError: (error) => notifyReviewError('Decision not recorded', error),
    onSettled: () => invalidateRun(queryClient, runId),
  })
}

/** GitHub #370: takes an approval back until the pull request is merged. */
export function useUndoGate(runId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (gateId: string) => reviewApi().undoGate(gateId),
    onSuccess: (run) => queryClient.setQueryData(reviewEngineKeys.run(runId), run),
    onError: (error) => notifyReviewError('Not undone', error),
    onSettled: () => invalidateRun(queryClient, runId),
  })
}

/** `login` omitted = random pick (the server excludes the author and anyone who passed). */
export function useAssignGate() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ gateId, login }: { gateId: string; login?: string }) => reviewApi().assignGate(gateId, login),
    onError: (error, { login }) => notifyReviewError(login ? 'Could not take it' : 'No one to assign', error),
    onSettled: (gate: ReviewGateDto | undefined) => invalidateRun(queryClient, gate?.runId),
  })
}

/** "Not me": returns the item to the team queue and excludes the caller from the next pick. */
export function usePassGate() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ gateId, reason }: { gateId: string; reason: string }) => reviewApi().passGate(gateId, reason),
    onError: (error) => notifyReviewError('Could not pass it back', error),
    onSettled: (gate: ReviewGateDto | undefined) => invalidateRun(queryClient, gate?.runId),
  })
}

/** GitHub #288: the author's nudge to whoever the open gate waits on; says where it went (or that only the event recorded it). */
export function useNudgeGate() {
  return useMutation({
    mutationFn: ({ gateId }: { gateId: string }) => reviewApi().nudgeGate(gateId),
    onSuccess: (result) =>
      notifications.show({
        color: 'active',
        title: `Nudged ${result.to}`,
        message: result.sentTo.length
          ? `Sent to ${result.sentTo.join(', ')}. The next nudge can go after ${new Date(result.nextAt).toLocaleTimeString([], { hour: '2-digit', minute: '2-digit' })}.`
          : 'No linked chat account or team channel, so only the review.nudge.sent event carries it.',
      }),
    onError: (error) => notifyReviewError('Could not nudge', error),
  })
}

/** The manual Refresh (202, no body): re-reads the PR from the code host and retries failed syncs. */
export function useRefreshReviewRun(runId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => reviewApi().refreshRun(runId),
    onError: (error) => notifyReviewError('Refresh failed', error),
    onSettled: () => invalidateRun(queryClient, runId),
  })
}

/** GitHub #66: reconcile the PR's review threads; a notice names how many verdicts were reached. */
export function useReconcileReviewRun(runId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => reviewApi().reconcileRun(runId),
    onSuccess: (report) =>
      notifications.show({
        title: 'Threads reconciled',
        message: report.verdicts.length === 0 ? 'No open findings to check.' : `${report.verdicts.length} findings checked against the current head.`,
      }),
    onError: (error) => notifyReviewError('Reconcile failed', error),
    onSettled: () => invalidateRun(queryClient, runId),
  })
}

/**
 * A manual review round (`POST /api/review-runs/{id}/rounds`). No notification on failure: the
 * round modal shows the refusal (a 409 at a gate, finished or busy) where it was asked.
 */
export function useRequestReviewRound(runId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ expectedGateId, ...body }: ReviewRoundRequest & { expectedGateId?: string }) =>
      expectedGateId === undefined ? reviewApi().requestRound(runId, body) : reviewApi().requestGateRound(runId, expectedGateId, body),
    onSuccess: (run) => queryClient.setQueryData(reviewEngineKeys.run(runId), run),
    onSettled: () => invalidateRun(queryClient, runId),
  })
}

/**
 * GitHub #320: only the fix check (`POST /api/review-runs/{id}/fix-check`), with an optional steer. No notification on failure: the
 * modal shows the refusal (busy, finished, verification off) where it was asked.
 */
export function useCheckFixes(runId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: ReviewRoundRequest) => reviewApi().checkFixes(runId, request),
    onSettled: () => invalidateRun(queryClient, runId),
  })
}

/** Both changes return the updated run. Only Pause can schedule an automatic resume. */
export function useChangeReviewPause(runId: string, action: 'pause' | 'resume') {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: ({ reason, until }: { reason: string | null; until?: string | null }) =>
      action === 'pause'
        ? reviewApi().pauseRun(runId, { reason, ...(until ? { until } : {}) })
        : reviewApi().resumeRun(runId, { reason }),
    onSuccess: (run) => queryClient.setQueryData(reviewEngineKeys.run(runId), run),
    onError: (error) => notifyReviewError(action === 'pause' ? 'Pause failed' : 'Resume failed', error),
    onSettled: () => invalidateRun(queryClient, runId),
  })
}

/**
 * Closes a run (`POST /api/review-runs/{id}/close`). No notification on failure: the close modal
 * shows the refusal (409 merged, 404 gone) where it was asked.
 */
export function useCloseReviewRun(runId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: CloseReviewRunRequest) => reviewApi().closeRun(runId, request),
    onSuccess: (run) => queryClient.setQueryData(reviewEngineKeys.run(runId), run),
    onSettled: () => invalidateRun(queryClient, runId),
  })
}

/** GitHub #374: "What it does". The key's third part is what a new deck invalidates. */
export function useRunAbout(runId: string, headSha: string) {
  return useQuery({
    queryKey: ['reviewAbout', runId, 'reviewDecks', headSha],
    queryFn: () => reviewApi().runAbout(runId),
    staleTime: 5 * 60_000,
    retry: false,
  })
}

/** GitHub #373: stops the round being reviewed; the dialog shows a refusal where it was asked. */
export function useStopReviewRound(runId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: CloseReviewRunRequest) => reviewApi().stopRound(runId, request),
    onSuccess: (run) => queryClient.setQueryData(reviewEngineKeys.run(runId), run),
    onSettled: () => invalidateRun(queryClient, runId),
  })
}

/**
 * GitHub #88/#145: publish a dry run's recorded review (`approve`: and its recorded approval). No notification on failure:
 * the publish modal shows the refusal, a stale head (`review_dry_run_stale`) as "PR moved since this dry run".
 */
export function usePublishDryRun(runId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (approve: boolean) => reviewApi().publishDryRun(runId, approve),
    onSuccess: (run) => queryClient.setQueryData(reviewEngineKeys.run(runId), run),
    onSettled: () => invalidateRun(queryClient, runId),
  })
}

/**
 * GitHub #145 item 3: promote a dry run to a live run (`approve`: also post its recorded approval). No notification on
 * failure: the promote modal shows the refusal (an open live run, a moved or closed PR, an approval that needs approve).
 */
export function usePromoteDryRun(runId: string) {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (approve: boolean) => reviewApi().promoteDryRun(runId, approve),
    onSuccess: (run) => queryClient.setQueryData(reviewEngineKeys.run(runId), run),
    onSettled: () => invalidateRun(queryClient, runId),
  })
}

/**
 * GitHub #145 item 2: bulk publish of unposted dry runs (`preview` lists them and posts nothing). No notification on
 * failure: the bulk publish modal shows the refusal and the per-run report.
 */
export function usePublishDryRuns() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: DryRunBulkPublishRequest) => reviewApi().publishDryRuns(request),
    onSuccess: (report) => {
      if (report.preview) return
      for (const item of report.items) if (item.result === 'published') invalidateRun(queryClient, item.runId)
    },
  })
}

/** Code host polling: the settings and the last pass (`GET /api/review-polling`), refetched every minute. */
export function useReviewPolling() {
  return useQuery({
    queryKey: reviewEngineKeys.polling,
    queryFn: () => reviewApi().getPolling(),
    refetchInterval: isHttp() ? 60_000 : false,
    refetchOnWindowFocus: true,
  })
}

/** GitHub #100: the Kafka trigger source's health; a viewer without instance-wide access gets nothing (no retry). */
export function useReviewTriggers() {
  return useQuery({
    queryKey: reviewEngineKeys.triggers,
    queryFn: () => reviewApi().getTriggers(),
    refetchInterval: isHttp() ? 60_000 : false,
    retry: false,
  })
}

/** "Check GitHub now" (`POST /api/review-polling/poll`): one pass, then the runs list is refetched. */
export function usePollNow() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: () => reviewApi().pollNow(),
    onSuccess: (polling) => queryClient.setQueryData(reviewEngineKeys.polling, polling),
    onError: (error) => notifyReviewError('Could not check GitHub', error),
    onSettled: () => invalidateRun(queryClient, undefined),
  })
}

export function useValidateWorkflow() {
  return useMutation({ mutationFn: (graph: WorkflowGraphDto) => reviewApi().validateWorkflow(graph) })
}

export const WORKFLOW_REVISION_PAGE_SIZE = 10

/** GH-62 S2: saved revisions of one scope, newest first. */
export function useWorkflowRevisions(scope: WorkflowScope, repositoryKey: string | null, page: number, enabled: boolean) {
  return useQuery({
    queryKey: reviewEngineKeys.savedRevisionPage(scope, repositoryKey, page),
    queryFn: () => reviewApi().listWorkflowRevisions(scope, repositoryKey, page, WORKFLOW_REVISION_PAGE_SIZE),
    placeholderData: keepPreviousData,
    enabled,
  })
}

/** Saves a new immutable revision; runs already pinned keep theirs. */
export function useSaveWorkflowRevision() {
  const queryClient = useQueryClient()
  return useMutation({
    mutationFn: (request: SaveWorkflowRevisionRequest) => reviewApi().saveWorkflowRevision(request),
    onSuccess: () => queryClient.invalidateQueries({ queryKey: reviewEngineKeys.savedRevisions }),
  })
}

/**
 * GitHub #124: the run as one trace (`GET /api/review-runs/{id}/trace?format=jsonl`, `sessions=true` with reviewer
 * sessions), for the Trace tab. Keyed under the run, so `ReviewRunChanged` refetches it while the tab is open. The fake
 * API keeps no trace, so it is off in fake mode.
 */
export function useReviewRunTrace(runId: string, sessions: boolean, enabled = true) {
  return useQuery({
    queryKey: reviewTraceKeys.run(runId, sessions),
    queryFn: () => getReviewRunTrace(runId, sessions),
    enabled: enabled && !!runId && isHttp(),
  })
}

/**
 * GitHub #147: the run trace as OTLP/JSON for the span tree (`sessions`, `content`). The previous answer stays on screen
 * while a toggle refetches. Off in fake mode, like the waterfall.
 */
export function useReviewRunOtlpTrace(runId: string, sessions: boolean, content: boolean, enabled = true) {
  return useQuery({
    queryKey: reviewTraceKeys.otlp(runId, sessions, content),
    queryFn: () => getReviewRunOtlpTrace(runId, sessions, content),
    enabled: enabled && !!runId && isHttp(),
    placeholderData: keepPreviousData,
  })
}

/**
 * GitHub #147: one execution's transcripts as an OTLP trace, for the node panel's Transcript tab. Content is off unless
 * asked for; turning it on refetches with `content=true` and keeps the tree on screen meanwhile. GitHub #199: `attempt`
 * narrows it to one attempt (the full-width transcript page's `?attempt=N`); null reads every retained attempt.
 */
export function useExecutionTrace(runId: string, executionId: string, content: boolean, attempt: number | null = null, enabled = true) {
  return useQuery({
    queryKey: reviewTraceKeys.execution(runId, executionId, content, attempt),
    queryFn: () => reviewApi().getExecutionTrace(runId, executionId, attempt === null ? { content } : { content, attempt }),
    enabled: enabled && !!runId && !!executionId,
    placeholderData: keepPreviousData,
  })
}

/** GitHub #344: the run (a list's run summary, or a queue item's run) with the viewer's ignore set or cleared, as the server answers it. */
function withIgnore<T extends { id: string; ignoredByMe?: boolean; ignoreCount?: number; ignoredBy?: { login: string; displayName?: string | null; at: string }[]; ignoreBack?: string | null }>(
  run: T,
  ignore: boolean,
  login: string,
): T {
  const me = login.toLowerCase()
  const others = (run.ignoredBy ?? []).filter((i) => i.login !== me)
  const ignoredBy = ignore ? [...others, { login: me, displayName: null, at: new Date().toISOString() }] : others
  return { ...run, ignoredByMe: ignore, ignoredBy, ignoreCount: ignoredBy.length, ignoreBack: null }
}

/** Every cached list (`items` of runs, or of queue items with a `run`) and run detail, with the run's ignore flipped at once. */
function patchIgnore(data: unknown, runId: string, ignore: boolean, login: string): unknown {
  if (!data || typeof data !== 'object') return data
  const value = data as { id?: string; items?: unknown[] }
  if (value.id === runId) return withIgnore(value as { id: string }, ignore, login)
  if (!Array.isArray(value.items)) return data
  return {
    ...value,
    items: value.items.map((item) => {
      const entry = item as { id?: string; run?: { id: string } }
      if (entry.id === runId) return withIgnore(entry as { id: string }, ignore, login)
      if (entry.run?.id === runId) return { ...entry, run: withIgnore(entry.run, ignore, login) }
      return item
    }),
  }
}

/**
 * GitHub #344: ignore a run's pull request for the signed-in person (or stop ignoring it). The lists change at once (the row leaves their
 * sections without a reload) and are read again once the server answers; a failure puts them back and says so.
 */
export function useIgnoreRun(login: string) {
  const queryClient = useQueryClient()
  const keys = [reviewEngineKeys.runs, reviewEngineKeys.queue]
  return useMutation({
    mutationFn: ({ runId, ignore }: { runId: string; ignore: boolean }) => reviewApi().setIgnored(runId, ignore),
    onMutate: async ({ runId, ignore }) => {
      const touched = [...keys, reviewEngineKeys.run(runId)]
      await Promise.all(touched.map((queryKey) => queryClient.cancelQueries({ queryKey })))
      const before = touched.flatMap((queryKey) => queryClient.getQueriesData({ queryKey }))
      for (const queryKey of touched) queryClient.setQueriesData({ queryKey }, (data: unknown) => patchIgnore(data, runId, ignore, login))
      return { before }
    },
    onError: (error, { ignore }, context) => {
      for (const [queryKey, data] of context?.before ?? []) queryClient.setQueryData(queryKey, data)
      notifyReviewError(ignore ? 'Could not ignore it' : 'Could not un-ignore it', error)
    },
    onSettled: (_data, _error, { runId }) => invalidateRun(queryClient, runId),
  })
}

/** GitHub #344: the I key on a focused row ignores or un-ignores its pull request. */
export function useIgnoreKey(login: string) {
  const ignore = useIgnoreRun(login)
  return (run: ReviewRunSummaryDto) => (event: KeyboardEvent) => {
    if (event.key.toLowerCase() !== 'i' || event.altKey || event.ctrlKey || event.metaKey || event.target !== event.currentTarget) return
    event.preventDefault()
    ignore.mutate({ runId: run.id, ignore: !run.ignoredByMe })
  }
}
