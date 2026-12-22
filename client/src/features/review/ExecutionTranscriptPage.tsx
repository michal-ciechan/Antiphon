import { Alert, Anchor, Badge, Button, CopyButton, Group, SegmentedControl, Skeleton, Stack, Text, Title } from '@mantine/core'
import { PrRef } from '../../shared/PrRef'
import { useViewportSize } from '@mantine/hooks'
import { useQuery } from '@tanstack/react-query'
import { TbArrowLeft, TbCheck, TbLink } from 'react-icons/tb'
import { Link, useParams, useSearchParams } from 'react-router'
import { ApiError, getApiErrorMessage } from '../../api/client'
import { reviewEngineKeys } from '../../api/reviewEngine'
import { useByoaPageContext } from '../byoa/byoaContext'
import { executionTranscriptContribution } from '../byoa/pageContexts'
import { TraceViewer } from '../trace-viewer/TraceViewer'
import { FakeApiBanner } from './components/FakeApiBanner'
import { QueryErrorAlert } from './components/ReviewProblem'
import { reviewApi, useReviewLiveUpdates } from './reviewApi'
import { parseAttempt, transcriptPagePath } from './transcriptLink'
import { useExecutionTrace, useReviewRun } from './useReview'
import { ReviewDownloadMenu } from './run/download/ReviewDownloadMenu'
import { useSuggestion } from '../../shared/suggestions'
import { ExecutionDownload } from './ExecutionDownload'
import { ExecutionTranscriptReader } from './ExecutionTranscriptReader'
import { ReviewerSwitch } from './ReviewerSwitch'

/** Room left for the header and toolbar above the span tree. */
const CHROME_PX = 300
const MIN_TREE_PX = 420

/**
 * GitHub #199: `/reviews/:runId/executions/:executionId/transcript?attempt=N&content=true`. One execution's transcript span
 * tree (the node panel's Transcript tab) at full width, in its own tab with a shareable URL: the attempt and "Show content"
 * live in the query string. It reads the run (`GET /api/review-runs/{id}`) and the execution trace route, so it shows exactly
 * what the run page would: a run outside the viewer's scope is the same masked "No such review run", and with sign-in on, a
 * pasted link signs in first and comes back here (the API client's 401 redirect keeps the path and query).
 */
export function ExecutionTranscriptPage() {
  return useSuggestion('transcript-page') ? <ExecutionTranscriptReader /> : <ExecutionTranscriptTreePage />
}

function ExecutionTranscriptTreePage() {
  const downloads = useSuggestion('transcript-downloads')
  const reviewers = useSuggestion('transcript-reviewers')
  useReviewLiveUpdates()
  const { runId = '', executionId = '' } = useParams<{ runId: string; executionId: string }>()
  const [params, setParams] = useSearchParams()
  const attempt = parseAttempt(params.get('attempt'))
  const content = params.get('content') === 'true'
  const { height } = useViewportSize()
  const run = useReviewRun(runId)
  const execution = run.data?.nodes.find((n) => n.id === executionId) ?? null
  const trace = useExecutionTrace(runId, executionId, content, attempt, !!execution)
  const parts = useQuery({
    queryKey: reviewEngineKeys.executionArtifacts(runId, executionId),
    queryFn: () => reviewApi().listExecutionArtifacts(runId, executionId),
    enabled: !!execution,
  })
  const attempts = [...new Set([...(parts.data?.items ?? []).map((item) => item.attempt), attempt])]
    .filter((a): a is number => typeof a === 'number')
    .sort((a, b) => a - b)

  const update = (change: (p: URLSearchParams) => void) =>
    setParams(
      (p) => {
        change(p)
        return p
      },
      { replace: true },
    )
  const setContent = (next: boolean) => update((p) => (next ? p.set('content', 'true') : p.delete('content')))
  const setAttempt = (value: string) => update((p) => (value === 'all' ? p.delete('attempt') : p.set('attempt', value)))

  const errors = [run.error, trace.error].filter((e) => !!e).map((e) => getApiErrorMessage(e, 'An error is shown on the page.'))
  useByoaPageContext(runId && executionId ? executionTranscriptContribution({ runId, executionId, execution, attempt, content, errors }) : null)

  const back = (
    <Anchor component={Link} to={`/reviews/${encodeURIComponent(runId)}?tab=workflow`} size="xs" c="dimmed">
      <Group gap={4}>
        <TbArrowLeft size={12} /> Review run
      </Group>
    </Anchor>
  )

  if (run.isLoading)
    return (
      <Stack gap="sm" p="md" data-testid="transcript-page-loading">
        <Skeleton h={12} w={110} />
        <Skeleton h={26} w="50%" />
        <Skeleton h={MIN_TREE_PX} radius="md" />
      </Stack>
    )
  if (!run.data) {
    const missing = run.error instanceof ApiError && run.error.status === 404
    return (
      <Stack gap="sm" p="md">
        <FakeApiBanner />
        {back}
        <QueryErrorAlert
          title={missing ? 'No such review run' : 'Could not load the run'}
          error={run.error}
          onRetry={missing ? undefined : () => void run.refetch()}
          retrying={run.isFetching}
        />
      </Stack>
    )
  }
  if (!execution)
    return (
      <Stack gap="sm" p="md">
        <FakeApiBanner />
        {back}
        <Alert color="gray" title="No such execution" data-testid="transcript-page-missing">
          This run has no node execution {executionId}.
        </Alert>
      </Stack>
    )

  const subject = run.data.subject
  return (
    <Stack gap="sm" p="md" miw={0} data-testid="transcript-page">
      <FakeApiBanner />
      {back}
      <Group justify="space-between" align="flex-start" wrap="wrap" gap="xs">
        <Stack gap={2} miw={0}>
          <Text size="xs" c="dimmed">
            <PrRef repo={subject.repo} number={subject.prNumber} url={subject.url} full />: {subject.title}
          </Text>
          <Group gap="xs" wrap="wrap">
            <Title order={3}>
              {execution.nodeId}
              {execution.itemKey ? ` · ${execution.itemKey}` : ''}
            </Title>
            <Badge size="sm" variant="light" color="gray" tt="none">
              {execution.kind}
            </Badge>
            <Badge size="sm" variant="light" tt="none">
              {execution.status}
            </Badge>
            <Text size="xs" c="dimmed">
              iteration {execution.iteration}
            </Text>
          </Group>
        </Stack>
        <Group gap={6} wrap="nowrap">
          {downloads ? (
            <ExecutionDownload run={run.data} execution={execution} attempt={attempt} />
          ) : (
            <ReviewDownloadMenu runId={runId} target={{ executions: [execution.id] }}
              label={`${execution.nodeId}${execution.itemKey ? ` · ${execution.itemKey}` : ''} iteration ${execution.iteration}`}
              variant="button" buttonSize="compact-xs" testId="transcript-page-download" />
          )}
          <CopyButton value={window.location.href}>
            {({ copied, copy }) => (
              <Button size="compact-xs" variant="light" onClick={copy} leftSection={copied ? <TbCheck size={12} /> : <TbLink size={12} />}>
                {copied ? 'Link copied' : 'Copy link'}
              </Button>
            )}
          </CopyButton>
        </Group>
      </Group>
      {reviewers && <ReviewerSwitch nodes={run.data.nodes} current={execution} to={(id) => transcriptPagePath(runId, id, { content })} />}
      <TraceViewer
        document={trace.data}
        loading={trace.isPending}
        error={trace.error}
        onRetry={() => void trace.refetch()}
        content={content}
        onContentChange={setContent}
        toolbar={
          attempts.length > 1 || attempt !== null ? (
            <SegmentedControl
              size="xs"
              aria-label="Attempt"
              value={attempt === null ? 'all' : String(attempt)}
              onChange={setAttempt}
              data={[{ value: 'all', label: 'All attempts' }, ...attempts.map((a) => ({ value: String(a), label: `Attempt ${a}` }))]}
            />
          ) : null
        }
        treeHeight={Math.max(MIN_TREE_PX, height - CHROME_PX)}
        emptyText={attempt === null ? 'No retained transcript for this execution.' : `No retained transcript for attempt ${attempt}.`}
      />
    </Stack>
  )
}
