import { Alert, Anchor, Group, SegmentedControl, Skeleton, Stack, Switch, Text } from '@mantine/core'
import { useMemo } from 'react'
import { TbDownload } from 'react-icons/tb'
import { useSearchParams } from 'react-router'
import { useUrlEnum, useUrlFlag, useUrlText } from '../../../../shared/useUrlState'
import type { ReviewRunDetailDto } from '../../../../api/reviewEngine'
import { reviewRunTraceUrl } from '../../../../api/reviewTrace'
import type { TraceLayout } from '../../../trace-viewer/traceCost'
import { otlpAxisSpans } from '../../../trace-viewer/traceModel'
import { TraceViewer } from '../../../trace-viewer/TraceViewer'
import { OpenTranscriptLink } from '../../components/OpenTranscriptLink'
import { QueryErrorAlert } from '../../components/ReviewProblem'
import { currentReviewApiMode } from '../../reviewApi'
import { spanTranscriptTarget } from '../../transcriptLink'
import { useReviewMe, useReviewRunOtlpTrace, useReviewRunTrace } from '../../useReview'
import { CallArtifacts } from './CallArtifacts'
import { TraceCostRollUp } from './TraceCostRollUp'
import { callArtifactLink, jsonlAxisSpans } from './traceModel'
import { TraceWaterfall } from './TraceWaterfall'

type TraceView = 'tree' | 'waterfall'
const TRACE_VIEWS: readonly TraceView[] = ['tree', 'waterfall']

/** GitHub #215: `?tab=trace&waits=hide` opens the Trace tab with gate and wait time collapsed. */
const WAITS_PARAM = 'waits'
/** GitHub #216: `?tab=trace&layout=cost` opens the Trace tab in the cost layout. */
const LAYOUT_PARAM = 'layout'

/**
 * GitHub #124: the run page's Trace tab (`?tab=trace`). GitHub #147: it opens on the span tree (the OTLP form,
 * `GET /api/review-runs/{id}/trace?format=otlp`, drawn by the AgentPrism-based {@link TraceViewer}: run, iterations,
 * nodes, reviewers and model calls with tokens, cost and latency; content off until "Show content" asks for
 * `content=true`); the JSONL waterfall ({@link TraceWaterfall}) is the other view. "Include sessions" adds
 * `sessions=true` to both (GitHub #127: reviewer session transcripts; GitHub #147: one-shot reviewers' retained
 * transcripts too). The external viewer template is `traceViewerUrl` on `GET /api/review-me`. GitHub #215: "Hide waits"
 * (`waits=hide` in the URL) collapses `Gate` and `Wait` node spans and gaps between iterations out of both views' time
 * axis, leaving a marker per wait and a wall / active / waiting total. GitHub #216: the "Time / Cost" switch
 * (`layout=cost`) sizes and orders both views' bars by cost and adds the per-node, per-reviewer and per-round roll-up.
 */
export function TraceTab({ run }: { run: ReviewRunDetailDto }) {
  // GitHub #265: "Include sessions" (`sessions=1`), the view (`view=waterfall`) and "Show content" (`content=1`) live in the URL too,
  // so a reload or a shared link opens the same trace.
  const [sessions, setSessions] = useUrlFlag('sessions')
  const [view, setView] = useUrlEnum<TraceView>('view', TRACE_VIEWS, 'tree')
  const [content, setContent] = useUrlFlag('content')
  // GitHub #265: the tree's span search (`search=`) and "Errors only" (`errors=1`) too
  const [search, setSearch] = useUrlText('search')
  const [errorsOnly, setErrorsOnly] = useUrlFlag('errors')
  // GitHub #265: the tree's selected span (`span=`, its span id), written by identity once one is selected; an id the trace
  // does not have reads as the first span
  const [selectedSpan, setSelectedSpan] = useUrlText('span')
  const [collapsed, setCollapsed] = useUrlText('collapsed')
  const collapse = { value: collapsed, onChange: setCollapsed }
  // GitHub #215: "Hide waits" lives in the URL (`waits=hide`), so a shared link opens the same view; both views read it
  const [params, setParams] = useSearchParams()
  const hideWaits = params.get(WAITS_PARAM) === 'hide'
  // GitHub #216: the Time / Cost layout, also in the URL (`layout=cost`); it combines with "Hide waits"
  const layout: TraceLayout = params.get(LAYOUT_PARAM) === 'cost' ? 'cost' : 'time'
  const setParam = (key: string, value: string | null) =>
    setParams(
      (p) => {
        if (value) p.set(key, value)
        else p.delete(key)
        return p
      },
      { replace: true },
    )
  const setHideWaits = (hide: boolean) => setParam(WAITS_PARAM, hide ? 'hide' : null)
  const fake = currentReviewApiMode() === 'fake'
  const me = useReviewMe()
  const tree = useReviewRunOtlpTrace(run.id, sessions, content, view === 'tree')
  const trace = useReviewRunTrace(run.id, sessions, view === 'waterfall')
  // GitHub #216: the cost roll-up reads the spans of whichever view is loaded
  const treeData = view === 'tree' ? tree.data : undefined
  const waterfallData = view === 'waterfall' ? trace.data : undefined
  const rollUpSpans = useMemo(() => {
    if (layout !== 'cost') return null
    if (treeData) return otlpAxisSpans(treeData)
    return waterfallData ? jsonlAxisSpans(waterfallData.spans) : null
  }, [layout, treeData, waterfallData])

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
      description={
        layout === 'cost'
          ? 'Time layout only: in the cost layout gates and waits have no cost and show as uncosted markers'
          : "Collapse gate and wait time so the axis shows only the engine's work"
      }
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
        <SegmentedControl
          size="xs"
          value={layout}
          onChange={(value) => setParam(LAYOUT_PARAM, value === 'cost' ? 'cost' : null)}
          data={[
            { value: 'time', label: 'Time' },
            { value: 'cost', label: 'Cost' },
          ]}
          aria-label="Trace layout"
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
      {!fake && rollUpSpans && <TraceCostRollUp spans={rollUpSpans} />}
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
          layout={layout}
          filters={{ search, onSearchChange: setSearch, errorsOnly, onErrorsOnlyChange: setErrorsOnly }}
          selection={{ spanId: selectedSpan === '' ? null : selectedSpan, onSpanChange: setSelectedSpan }}
          collapse={collapse}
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
            <TraceWaterfall
              key={sessions ? 'sessions' : 'run'}
              trace={trace.data}
              collapse={collapse}
              viewerUrlTemplate={me.data?.traceViewerUrl}
              hideWaits={hideWaits}
              layout={layout}
            />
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
