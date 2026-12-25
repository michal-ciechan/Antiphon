import { Group, Text } from '@mantine/core'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { fmtDuration } from '../reviewFormat'

export function RunActivity({ run, now }: { run: ReviewRunSummaryDto; now: number }) {
  const active = run.activeExecutions ?? []
  const waiting = active.some((e) => e.itemKey)
    ? 'Waiting for reviewer results'
    : run.status === 'AtGate'
      ? `Waiting on a person${run.openGate ? ` · ${run.openGate.title}` : ''}`
      : run.status === 'AwaitingFixes'
        ? 'Waiting for a push or recheck'
        : run.status === 'AwaitingMerge'
          ? 'Waiting for a merge or close'
          : run.status === 'Queued' && active.length === 0 ? 'Queued' : null
  if (active.length === 0 && !waiting) return null

  return (
    <Group gap={6} py={2} aria-label="Run activity">
      {active.length > 0 && <Text size="xs" fw={700} c="blue.3">Now running</Text>}
      {active.map(({ nodeId, itemKey, startedAt }) => (
        <Text key={JSON.stringify([nodeId, itemKey])} size="xs">
          {nodeId}{itemKey ? ` · ${itemKey}` : ''}
          {startedAt && <> · <time dateTime={startedAt} title={`Started ${new Date(startedAt).toLocaleString()}`}>{fmtDuration(startedAt, null, now)}</time></>}
        </Text>
      ))}
      {waiting && <Text size="xs" c="dimmed">{waiting}</Text>}
    </Group>
  )
}
