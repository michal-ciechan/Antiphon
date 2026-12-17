import { Box, Button, Group, Paper, Stack, Tabs, Text } from '@mantine/core'
import { useQuery } from '@tanstack/react-query'
import { useState } from 'react'
import { reviewEngineKeys } from '../../../../api/reviewEngine'
import type { ExecutionArtifactDto, NodeExecutionDto } from '../../../../api/reviewEngine'
import { SectionLabel } from '../../components/SectionLabel'
import { reviewApi } from '../../reviewApi'
import { ServerPagedText } from './ServerPagedText'
import { ExecutionTranscriptTimeline } from './ExecutionTranscriptTimeline'
import { ExecutionTranscriptTrace } from './ExecutionTranscriptTrace'
import { ReviewDownloadMenu } from '../download/ReviewDownloadMenu'

const REASONS: Record<string, string> = {
  expired: 'expired: retention removed the reviewer task',
  pending: 'pending: the reviewer has not answered yet',
}

const partLabel = ({ part, attempt }: ExecutionArtifactDto) => (attempt === null ? part : `${part}, attempt ${attempt}`)

function NotRetained({ reason }: { reason: string | null }) {
  return (
    <Group gap={6} wrap="nowrap">
      <Text size="xs" fw={600} c="dimmed">not retained</Text>
      {reason && <Text size="xs" c="dimmed">{reason}</Text>}
    </Group>
  )
}

function PartList({ runId, executionId, status }: { runId: string; executionId: string; status: NodeExecutionDto['status'] }) {
  const [open, setOpen] = useState<ExecutionArtifactDto | null>(null)
  const query = useQuery({
    queryKey: [...reviewEngineKeys.executionArtifacts(runId, executionId), status],
    queryFn: () => reviewApi().listExecutionArtifacts(runId, executionId),
    refetchInterval: status === 'Running' ? 3000 : false,
  })
  if (!query.data) return <Text size="xs" c={query.isError ? 'danger.4' : 'dimmed'}>{query.isError ? 'Could not load the raw parts.' : 'Loading…'}</Text>

  const items = query.data.items
  if (!items.length) return <NotRetained reason={null} />
  if (items.every((item) => !item.available && item.reason && !(item.reason in REASONS))) return <NotRetained reason={items[0].reason} />
  return (
    <Stack gap={4}>
      {items.map((item) => {
        const label = partLabel(item)
        const isOpen = open?.part === item.part && open.attempt === item.attempt
        return (
          <Group key={label} gap={6} wrap="nowrap">
            <Text size="xs" ff="monospace" miw={110}>{label}</Text>
            {item.available ? (
              <Button variant="subtle" size="compact-xs" aria-label={`${isOpen ? 'Close' : 'Open'} ${label}`} onClick={() => setOpen(isOpen ? null : item)}>
                {isOpen ? 'Close' : 'Open'}
              </Button>
            ) : (
              <Text size="xs" c="dimmed">{REASONS[item.reason ?? ''] ?? item.reason ?? 'not retained'}</Text>
            )}
          </Group>
        )
      })}
      {open && (
        <Paper role="region" aria-label={partLabel(open)} withBorder p="xs" style={{ background: 'var(--mantine-color-default)' }}>
          <ServerPagedText
            key={partLabel(open)}
            queryKey={[...reviewEngineKeys.executionText(runId, executionId, open.part, open.attempt), status]}
            load={(offset) => reviewApi().getExecutionArtifactPage(runId, executionId, open.part, open.attempt, offset)}
            refetchInterval={open.part.startsWith('transcript') && status === 'Running' ? 3000 : false}
          />
        </Paper>
      )}
    </Stack>
  )
}

function RawParts({ runId, execution }: { runId: string; execution: NodeExecutionDto }) {
  const [shown, setShown] = useState(false)
  const label = `it${execution.iteration}${execution.itemKey ? ` · ${execution.itemKey}` : ''}`
  return (
    <Box role="group" aria-label={`Raw parts of ${label}`}>
      <Group gap={4} wrap="nowrap" mb={2}>
        <Text size="xs" fw={600}>{label}</Text>
        <ReviewDownloadMenu runId={runId} target={{ executions: [execution.id] }} label={`${execution.nodeId} ${label}`}
          testId={`review-execution-download-${execution.id}`} />
      </Group>
      {shown ? (
        <Tabs defaultValue="transcript" keepMounted={false}>
          <Tabs.List>
            <Tabs.Tab value="transcript">Transcript</Tabs.Tab>
            <Tabs.Tab value="raw">Raw parts</Tabs.Tab>
          </Tabs.List>
          <Tabs.Panel value="transcript" pt={6}>
            <ExecutionTranscriptTrace runId={runId} executionId={execution.id} />
          </Tabs.Panel>
          <Tabs.Panel value="raw" pt={6}>
            <Stack gap={4}>
              <PartList runId={runId} executionId={execution.id} status={execution.status} />
              <ExecutionTranscriptTimeline runId={runId} executionId={execution.id} />
            </Stack>
          </Tabs.Panel>
        </Tabs>
      ) : (
        <Button variant="subtle" size="compact-xs" onClick={() => setShown(true)}>Show raw input and output</Button>
      )}
    </Box>
  )
}

/**
 * Model call artifacts and reviewer transcript snapshots. Each execution opens on its Transcript tab (GitHub #147: the
 * retained transcripts as a span tree); the raw parts and the raw JSON-line event timeline are on Raw parts.
 */
export function ExecutionRawArtifacts({ runId, executions }: { runId: string; executions: NodeExecutionDto[] }) {
  return (
    <Box mt={6}>
      <SectionLabel>Raw input and output</SectionLabel>
      <Stack gap={6}>
        {executions.map((execution) => <RawParts key={execution.id} runId={runId} execution={execution} />)}
      </Stack>
    </Box>
  )
}
