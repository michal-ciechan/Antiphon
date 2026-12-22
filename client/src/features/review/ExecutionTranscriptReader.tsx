import { Alert, Anchor, Badge, Button, CopyButton, Group, SegmentedControl, Skeleton, Stack, Text, Title } from '@mantine/core'
import { useQuery } from '@tanstack/react-query'
import { TbArrowLeft, TbCheck, TbLink } from 'react-icons/tb'
import { Link, useParams, useSearchParams } from 'react-router'
import { ApiError, getApiErrorMessage } from '../../api/client'
import { reviewEngineKeys, type NodeExecutionDto, type ReviewRunDetailDto } from '../../api/reviewEngine'
import { PrRef } from '../../shared/PrRef'
import { useSuggestion } from '../../shared/suggestions'
import { useUrlEnum } from '../../shared/useUrlState'
import { useByoaPageContext } from '../byoa/byoaContext'
import { executionTranscriptContribution } from '../byoa/pageContexts'
import { TraceViewer } from '../trace-viewer/TraceViewer'
import { TranscriptReader } from '../trace-viewer/TranscriptReader'
import { formatCost, formatDuration, formatTokens } from '../trace-viewer/traceFormat'
import { spanName, type ReaderDoc } from '../trace-viewer/readerModel'
import { tokensTitle } from '../trace-viewer/readerWords'
import { FakeApiBanner } from './components/FakeApiBanner'
import { QueryErrorAlert } from './components/ReviewProblem'
import { ExecutionDownload } from './ExecutionDownload'
import { ReviewerSwitch } from './ReviewerSwitch'
import { NODE_STATUS_META } from './reviewMeta'
import { reviewApi, useReviewLiveUpdates } from './reviewApi'
import { ReviewDownloadMenu } from './run/download/ReviewDownloadMenu'
import { parseAttempt, transcriptPagePath } from './transcriptLink'
import { useExecutionReader } from './useExecutionReader'
import { useReviewRun } from './useReview'

const ROW_PX = 30

/**
 * The transcript page as a reader: the result, what mattered, then every step. The attempt, the open step and Steps or Tree are in the
 * URL, so a copied link opens the same place.
 */
export function ExecutionTranscriptReader() {
  useReviewLiveUpdates()
  const { runId = '', executionId = '' } = useParams<{ runId: string; executionId: string }>()
  const [params] = useSearchParams()
  const attempt = parseAttempt(params.get('attempt'))
  const run = useReviewRun(runId)
  const execution = run.data?.nodes.find((n) => n.id === executionId) ?? null
  const { doc, trace } = useExecutionReader(run.data, execution, attempt)
  const errors = [run.error, trace.error].filter((e) => !!e).map((e) => getApiErrorMessage(e, 'An error is shown on the page.'))
  useByoaPageContext(runId && executionId
    ? executionTranscriptContribution({ runId, executionId, execution, attempt, content: true, errors }) : null)

  const back = (
    <Anchor component={Link} to={`/reviews/${encodeURIComponent(runId)}?tab=workflow`} size="xs" c="dimmed" style={{ flexShrink: 0 }}>
      <Group gap={4} wrap="nowrap"><TbArrowLeft size={12} /> Review run</Group>
    </Anchor>
  )
  if (run.isLoading)
    return <Stack gap="sm" p="md" data-testid="transcript-page-loading"><Skeleton h={12} w={110} /><Skeleton h={26} w="50%" /><Skeleton
      h={420} radius="md" /></Stack>
  const missing = run.error instanceof ApiError && run.error.status === 404
  if (!run.data || !execution)
    return (
      <Stack gap="sm" p="md">
        <FakeApiBanner />
        {back}
        {run.data ? (
          <Alert color="gray" title="No such transcript"
            data-testid="transcript-page-missing">This review run has no step {executionId}.</Alert>
        ) : (
          <QueryErrorAlert title={missing ? 'No such review run' : 'Could not load the run'} error={run.error}
            onRetry={missing ? undefined : () => void run.refetch()} retrying={run.isFetching} />
        )}
      </Stack>
    )
  return (
    <Stack gap="xs" p="md" miw={0} data-testid="transcript-page">
      <FakeApiBanner />
      <Header run={run.data} execution={execution} attempt={attempt} doc={doc} back={back} />
      <Body key={execution.id} run={run.data} execution={execution} attempt={attempt} doc={doc} trace={trace} />
    </Stack>
  )
}

function Header({ run, execution, attempt, doc, back }: {
  run: ReviewRunDetailDto; execution: NodeExecutionDto; attempt: number | null; doc: ReaderDoc | null; back: React.ReactNode
}) {
  const downloads = useSuggestion('transcript-downloads')
  const switching = useSuggestion('transcript-reviewers')
  const [params] = useSearchParams()
  const { subject } = run
  const status = NODE_STATUS_META[execution.status]
  const t = doc?.totals
  const facts = t ? [
    t.model, t.tokens && `${formatTokens(t.tokens.input)} in / ${formatTokens(t.tokens.output)} out`, t.costUsd !== null
      && formatCost(t.costUsd),
    t.durationMs !== null && formatDuration(t.durationMs), t.exitCode ? `exit ${t.exitCode}` : null,
  ].filter(Boolean) : []
  const to = (id: string) => `${transcriptPagePath(run.id, id)}${params.get('view') === 'tree' ? '?view=tree' : ''}`
  return (
    <>
      <Group justify="space-between" wrap="wrap" gap="xs" style={{ rowGap: 4 }}>
        <Group gap="sm" wrap="nowrap" style={{ flex: '1 1 240px', minWidth: 0 }}>
          {back}
          <Text size="xs" c="dimmed" truncate title={subject.title}><PrRef repo={subject.repo} number={subject.prNumber}
            url={subject.url} full />: {subject.title}</Text>
        </Group>
        <Group gap={6} wrap="nowrap">
          {downloads ? <ExecutionDownload run={run} execution={execution} attempt={attempt} ready /> : (
            <ReviewDownloadMenu runId={run.id} target={{ executions: [execution.id] }}
              label={`${execution.nodeId} ${execution.itemKey ?? ''} round ${execution.iteration}`}
              variant="button" buttonSize="compact-xs" testId="transcript-page-download" />
          )}
          <CopyButton value={window.location.href}>
            {({ copied, copy }) => (
              <Button size="compact-xs" variant="light" onClick={copy}
                leftSection={copied ? <TbCheck size={12} /> : <TbLink size={12} />}>{copied ? 'Link copied' : 'Copy link'}</Button>
            )}
          </CopyButton>
        </Group>
      </Group>
      <Group gap="xs" wrap="wrap" style={{ rowGap: 2 }}>
        <Title order={3} size="h4">{execution.nodeId}{execution.itemKey ? ` · ${execution.itemKey}` : ''}</Title>
        <Badge size="sm" variant="light" color={status.hex}>{status.label}</Badge>
        <Text size="xs" c="dimmed" title={t?.tokens ? tokensTitle(t.tokens)
          : undefined}>{[`round ${execution.iteration}`, ...facts].join(' · ')}</Text>
      </Group>
      {switching && <ReviewerSwitch nodes={run.nodes} current={execution} to={to} />}
    </>
  )
}

function Body({ run, execution, attempt, doc, trace }: {
  run: ReviewRunDetailDto; execution: NodeExecutionDto; attempt: number | null; doc: ReaderDoc | null
  trace: ReturnType<typeof useExecutionReader>['trace']
}) {
  const downloads = useSuggestion('transcript-downloads')
  const [params, setParams] = useSearchParams()
  const [view] = useUrlEnum('view', ['steps', 'tree'] as const, 'steps')
  const parts = useQuery({
    queryKey: reviewEngineKeys.executionArtifacts(run.id, execution.id),
    queryFn: () => reviewApi().listExecutionArtifacts(run.id, execution.id),
  })
  const attempts = [...new Set([...(parts.data?.items ?? []).map((i) => i.attempt),
    attempt])].filter((a): a is number => typeof a === 'number').sort((a, b) => a - b)
  // One write for all three: two setParams in one click would each start from the same old URL.
  const set = (changes: Record<string, string | null>) =>
    setParams((p) => {
      for (const [name, value] of Object.entries(changes)) if (value) p.set(name, value)
        else p.delete(name)
      return p
    }, { replace: true })
  const attemptSwitch = (attempts.length > 1 || attempt !== null) && (
    <SegmentedControl size="xs" aria-label="Attempt" value={attempt === null ? 'all' : String(attempt)}
      onChange={(v) => set({ attempt: v === 'all' ? null : v, step: null })}
      data={[{ value: 'all', label: 'All attempts' }, ...attempts.map((a) => ({ value: String(a), label: `Attempt ${a}` }))]} />
  )
  if (!doc) {
    if (trace.isPending || trace.isPlaceholderData) return <Stack gap={4} data-testid="trace-loading"><Skeleton
      h={120} />{[0, 1, 2, 3, 4].map((i) => <Skeleton key={i} h={20} />)}</Stack>
    const gone = !trace.error || (trace.error instanceof ApiError && trace.error.status === 404)
    return (
      <Stack gap="xs" align="flex-start">
        {attemptSwitch}
        {gone ? (
          <Alert color="gray" title="The transcript was not kept" w="100%">
            <Text size="sm">{attempt ? `Attempt ${attempt} left` : 'This step left'} no transcript,
              or it is older than the server keeps them.</Text>
            {execution.summary && <Text size="sm" mt={4}>What it reported: {execution.summary}</Text>}
          </Alert>
        ) : <QueryErrorAlert title="Could not load the transcript" error={trace.error} onRetry={() => void trace.refetch()}
          retrying={trace.isFetching} />}
      </Stack>
    )
  }
  return (
    <TranscriptReader doc={doc} downloads={downloads} view={view} selectedId={params.get('step')} toolbar={attemptSwitch}
      onView={(v) => set({ view: v === 'tree' ? 'tree' : null })} onSelect={(id) => set({ step: id })} onPick={(id) => set({ step: id,
        view: null })}
      tree={(narrow) => (
        <TraceViewer document={trace.data} loading={false} content onContentChange={() => {}} names={spanName}
          treeHeight={ROW_PX * Math.min(narrow ? 9 : 24, doc.steps.length + doc.groups.length + 2)}
          selection={{ spanId: params.get('step'), onSpanChange: (id) => set({ step: id }) }} />
      )} />
  )
}
