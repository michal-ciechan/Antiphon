import { Alert, Anchor, Group, SegmentedControl, Skeleton, Stack, Switch, Text } from '@mantine/core'
import { useState } from 'react'
import { TbDownload } from 'react-icons/tb'
import { useSearchParams } from 'react-router'
import type { ReviewRunDetailDto } from '../../../../api/reviewEngine'
import { reviewRunTraceUrl } from '../../../../api/reviewTrace'
import { TraceViewer } from '../../../trace-viewer/TraceViewer'
import { OpenTranscriptLink } from '../../components/OpenTranscriptLink'
import { QueryErrorAlert } from '../../components/ReviewProblem'
import { currentReviewApiMode } from '../../reviewApi'
import { spanTranscriptTarget } from '../../transcriptLink'
import { useReviewMe, useReviewRunOtlpTrace, useReviewRunTrace } from '../../useReview'
import { CallArtifacts } from './CallArtifacts'
import { callArtifactLink } from './traceModel'
import { TraceWaterfall } from './TraceWaterfall'

type TraceView = 'tree' | 'waterfall'

/** GitHub #215: `?tab=trace&waits=hide` opens the Trace tab with gate and wait time collapsed. */
const WAITS_PARAM = 'waits'

/**
 * GitHub #124: the run page's Trace tab (`?tab=trace`). GitHub #147: it opens on the span tree (the OTLP form,
 * `GET /api/review-runs/{id}/trace?format=otlp`, drawn by the AgentPrism-based {@link TraceViewer}: run, iterations,
 * nodes, reviewers and model calls with tokens, cost and latency; content off until "Show content" asks for
 * `content=true`); the JSONL waterfall ({@link TraceWaterfall}) is the other view. "Include sessions" adds
 * `sessions=true` to both (GitHub #127: reviewer session transcripts; GitHub #147: one-shot reviewers' retained
 * transcripts too). The external viewer template is `traceViewerUrl` on `GET /api/review-me`. GitHub #215: "Hide waits"
 * (`waits=hide` in the URL) collapses `Gate` and `Wait` node spans and gaps between iterations out of both views' time
 * axis, leaving a marker per wait and a wall / active / waiting total.
 */
export function TraceTab({ run }: { run: ReviewRunDetailDto }) {
  const [sessions, setSessions] = useState(false)
  const [view, setView] = useState<TraceView>('tree')
  const [content, setContent] = useState(false)
  // GitHub #215: "Hide waits" lives in the URL (`waits=hide`), so a shared link opens the same view; both views read it
  const [params, setParams] = useSearchParams()
  const hideWaits = params.get(WAITS_PARAM) === 'hide'
  const setHideWaits = (hide: boolean) =>
    setParams(
      (p) => {
        if (hide) p.set(WAITS_PARAM, 'hide')
        else p.delete(WAITS_PARAM)
        return p
      },
      { replace: true },
    )
  const fake = currentReviewApiMode() === 'fake'
  const me = useReviewMe()
  const tree = useReviewRunOtlpTrace(run.id, sessions, content, view === 'tree')
  const trace = useReviewRunTrace(run.id, sessions, view === 'waterfall')

  const sessionsToggle = (
    <Switch
      size="xs"
      checked={sessions}
      onChange={(event) => setSessions(event.currentTarget.checked)}
      label="Include sessions"
      description="Each reviewer's transcript as chat and tool spans; slower on a long run"
      data-testid="trace-sessions-toggle"
    />
  )
  const waitsToggle = (
    <Switch
      size="xs"
      checked={hideWaits}
      onChange={(event) => setHideWaits(event.currentTarget.checked)}
      label="Hide waits"
      description="Collapse gate and wait time so the axis shows only the engine's work"
      data-testid="trace-hide-waits"
    />
  )
  const toolbar = (
    <>
      {sessionsToggle}
      {waitsToggle}
    </>
  )

  return (
    <Stack gap="sm" data-testid="trace-tab">
      <Group justify="space-between" wrap="wrap" gap="xs">
        <SegmentedControl
          size="xs"
          value={view}
          onChange={(value) => setView(value as TraceView)}
          data={[
            { value: 'tree', label: 'Tree' },
            { value: 'waterfall', label: 'Waterfall' },
          ]}
          aria-label="Trace view"
        />
        <Group gap="sm">
          <Anchor href={`/api${reviewRunTraceUrl(run.id, 'otlp', sessions, content)}`} target="_blank" rel="noreferrer" size="xs">
            <Group gap={4}>
              <TbDownload size={12} /> OTLP/JSON
            </Group>
          </Anchor>
          <Anchor href={`/api${reviewRunTraceUrl(run.id, 'jsonl', sessions)}`} target="_blank" rel="noreferrer" size="xs">
            <Group gap={4}>
              <TbDownload size={12} /> JSONL
            </Group>
          </Anchor>
        </Group>
      </Group>
      {fake ? (
        <>
          {toolbar}
          <Alert color="gray" title="No trace in fake mode">
            The trace is exported by the server from the stored run; the in-memory review API has none.
          </Alert>
        </>
      ) : view === 'tree' ? (
        <TraceViewer
          key={sessions ? 'sessions' : 'run'}
          document={tree.data}
          loading={tree.isPending}
          error={tree.error}
          onRetry={() => void tree.refetch()}
          content={content}
          onContentChange={setContent}
          toolbar={toolbar}
          hideWaits={hideWaits}
          treeHeight={560}
          spanExtras={(span, ancestors) => {
            // GitHub #169: a model call's retained request and response (or error body), from the attempt its span links to.
            // It carries its own "Open transcript" (GitHub #199).
            const link = callArtifactLink(span.metadata.attributes)
            if (link) return <CallArtifacts runId={run.id} link={link} content={content} />
            // GitHub #199: any span inside an execution opens that execution's transcript (its attempt when known) in a new tab.
            const target = spanTranscriptTarget([span, ...ancestors].map((s) => s.metadata.attributes))
            return target ? (
              <OpenTranscriptLink runId={run.id} executionId={target.executionId} attempt={target.attempt} content={content} label="Open transcript in a new tab" />
            ) : null
          }}
        />
      ) : (
        <>
          <Group gap="sm" wrap="wrap">
            {toolbar}
          </Group>
          {trace.isLoading ? (
            <Stack gap={4}>
              {[0, 1, 2, 3, 4].map((i) => (
                <Skeleton key={i} h={18} radius="sm" />
              ))}
            </Stack>
          ) : trace.error && !trace.data ? (
            <QueryErrorAlert title="Could not load the trace" error={trace.error} onRetry={() => void trace.refetch()} retrying={trace.isFetching} />
          ) : trace.data ? (
            <TraceWaterfall key={sessions ? 'sessions' : 'run'} trace={trace.data} viewerUrlTemplate={me.data?.traceViewerUrl} hideWaits={hideWaits} />
          ) : (
            <Text size="sm" c="dimmed">
              No trace.
            </Text>
          )}
        </>
      )}
    </Stack>
  )
}
