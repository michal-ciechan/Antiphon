import { Alert, Anchor, Group, Skeleton, Stack, Switch, Text } from '@mantine/core'
import { useState } from 'react'
import { TbDownload } from 'react-icons/tb'
import type { ReviewRunDetailDto } from '../../../../api/reviewEngine'
import { reviewRunTraceUrl } from '../../../../api/reviewTrace'
import { QueryErrorAlert } from '../../components/ReviewProblem'
import { currentReviewApiMode } from '../../reviewApi'
import { useReviewMe, useReviewRunTrace } from '../../useReview'
import { TraceWaterfall } from './TraceWaterfall'

/**
 * GitHub #124: the run page's Trace tab (`?tab=trace`). It reads `GET /api/review-runs/{id}/trace?format=jsonl`, adding
 * `sessions=true` when "Include sessions" is on (GitHub #127: reviewer session transcripts as chat and tool spans), and
 * draws it with {@link TraceWaterfall}. The external viewer template is `traceViewerUrl` on `GET /api/review-me`.
 */
export function TraceTab({ run }: { run: ReviewRunDetailDto }) {
  const [sessions, setSessions] = useState(false)
  const fake = currentReviewApiMode() === 'fake'
  const me = useReviewMe()
  const trace = useReviewRunTrace(run.id, sessions)

  return (
    <Stack gap="sm" data-testid="trace-tab">
      <Group justify="space-between" wrap="wrap" gap="xs">
        <Switch
          size="xs"
          checked={sessions}
          onChange={(event) => setSessions(event.currentTarget.checked)}
          label="Include sessions"
          description="Each delegated reviewer's session as chat and tool spans; slower on a long run"
          data-testid="trace-sessions-toggle"
        />
        <Group gap="sm">
          <Anchor href={`/api${reviewRunTraceUrl(run.id, 'otlp', sessions)}`} target="_blank" rel="noreferrer" size="xs">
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
        <Alert color="gray" title="No trace in fake mode">
          The trace is exported by the server from the stored run; the in-memory review API has none.
        </Alert>
      ) : trace.isLoading ? (
        <Stack gap={4}>
          {[0, 1, 2, 3, 4].map((i) => (
            <Skeleton key={i} h={18} radius="sm" />
          ))}
        </Stack>
      ) : trace.error && !trace.data ? (
        <QueryErrorAlert title="Could not load the trace" error={trace.error} onRetry={() => void trace.refetch()} retrying={trace.isFetching} />
      ) : trace.data ? (
        <TraceWaterfall key={sessions ? 'sessions' : 'run'} trace={trace.data} viewerUrlTemplate={me.data?.traceViewerUrl} />
      ) : (
        <Text size="sm" c="dimmed">
          No trace.
        </Text>
      )}
    </Stack>
  )
}
