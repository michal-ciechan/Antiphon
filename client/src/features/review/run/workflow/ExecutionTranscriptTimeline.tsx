import { Button, Group, Stack, Text } from '@mantine/core'
import { useQuery } from '@tanstack/react-query'
import { useState } from 'react'
import type { RetainedReviewTranscriptDto } from '../../../../api/reviewEngine'
import { reviewApi } from '../../reviewApi'

function object(value: unknown): Record<string, unknown> | undefined {
  return value && typeof value === 'object' ? value as Record<string, unknown> : undefined
}

function eventLabel(line: string) {
  try {
    const event = object(JSON.parse(line))
    const payload = object(event?.payload ?? event?.item ?? event?.params)
    const strings = [event?.timestamp, event?.type ?? event?.method, payload?.type ?? payload?.role ?? event?.kind]
    return strings.filter((value): value is string => typeof value === 'string').join(' · ') || 'Event'
  } catch {
    return 'Event'
  }
}

function Events({ runId, executionId, transcript }: {
  runId: string
  executionId: string
  transcript: RetainedReviewTranscriptDto
}) {
  const [offsets, setOffsets] = useState([0])
  const offset = offsets[offsets.length - 1]
  const query = useQuery({
    queryKey: ['reviewTranscriptEvents', runId, executionId, transcript.part, transcript.attempt, transcript.capturedAt, offset],
    queryFn: () => reviewApi().getExecutionTranscriptEvents(runId, executionId, transcript, offset),
  })
  if (!query.data) return <Text size="xs">{query.isError ? 'Could not load transcript events.' : 'Loading…'}</Text>
  const next = query.data.nextOffset
  return (
    <Stack gap={4}>
      {query.data.events.map((line, index) => (
        <details key={offset + index}>
          <summary>{eventLabel(line)}</summary>
          <Text component="pre" size="xs" style={{ whiteSpace: 'pre-wrap', overflowWrap: 'anywhere' }}>{line}</Text>
        </details>
      ))}
      {(offsets.length > 1 || next !== null) && (
        <Group gap={4}>
          <Button size="compact-xs" disabled={offsets.length === 1} onClick={() => setOffsets(offsets.slice(0, -1))}>
            Previous events
          </Button>
          <Button size="compact-xs" disabled={next === null} onClick={() => next !== null && setOffsets([...offsets, next])}>
            Next events
          </Button>
        </Group>
      )}
    </Stack>
  )
}

export function ExecutionTranscriptTimeline({ runId, executionId }: { runId: string; executionId: string }) {
  const [shown, setShown] = useState(false)
  const [selected, setSelected] = useState<string | null>(null)
  const query = useQuery({
    queryKey: ['reviewTranscripts', runId, executionId],
    queryFn: () => reviewApi().listExecutionTranscripts(runId, executionId),
    enabled: shown,
    refetchInterval: shown ? 3000 : false,
  })
  const key = (item: RetainedReviewTranscriptDto) => `${item.attempt}/${item.part}`
  const current = query.data?.find((item) => key(item) === selected)
  return (
    <Stack gap={4}>
      <Button variant="subtle" size="compact-xs" onClick={() => setShown(!shown)}>
        {shown ? 'Hide transcript timeline' : 'Show transcript timeline'}
      </Button>
      {shown && (
        <section aria-label="Transcript timeline">
          {query.isError && <Text size="xs">Could not list retained transcripts.</Text>}
          {query.isPending && <Text size="xs">Loading…</Text>}
          {query.data?.length === 0 && <Text size="xs">No retained transcripts.</Text>}
          {query.data?.map((item, index) => (
            <Group key={key(item)} gap={6}>
              <Button variant="subtle" size="compact-xs" aria-pressed={item === current}
                onClick={() => setSelected(key(item))}>
                {item.part === 'transcript' ? 'CLI stream' : 'Native transcript'} {index + 1}
              </Button>
              <Text size="xs" c="dimmed">
                {[`Attempt ${item.attempt}`, item.status, item.capturedAt && new Date(item.capturedAt).toLocaleTimeString(),
                  item.truncated ? 'truncated' : null].filter(Boolean).join(' · ')}
              </Text>
            </Group>
          ))}
          {current && <Events key={key(current)} runId={runId} executionId={executionId} transcript={current} />}
        </section>
      )}
    </Stack>
  )
}
