import { Badge, Box, Group, Paper, ScrollArea, Stack, Text, UnstyledButton } from '@mantine/core'
import { useNavigate } from 'react-router'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { CostText } from '../components/CostText'
import { ModelBadges, StageText } from '../components/ReviewBadges'
import { RoundPips } from '../components/RoundPips'
import { RunActivity } from '../components/RunActivity'
import { fmtAgo, prRef, runCostSplit } from '../reviewFormat'
import { PrRef } from '../components/PrRef'
import { displayedRunStatus, RUN_STATUS_META } from '../reviewMeta'
import { AuthorLine, OpenFindingsCell } from './RunsTable'
import { BOARD_COLUMNS, FINISHED_STATUSES } from './runFilters'
import { RunHealthBadge } from '../components/RunHealthBadge'

function BoardCard({ run, now }: { run: ReviewRunSummaryDto; now: number }) {
  const navigate = useNavigate()
  return (
    // GitHub #286: a div with the button role, so the PR link inside is not an anchor nested in a <button>.
    <UnstyledButton
      component="div"
      role="button"
      tabIndex={0}
      onClick={() => navigate(`/reviews/${run.id}`)}
      onKeyDown={(e) => {
        if (e.target === e.currentTarget && (e.key === 'Enter' || e.key === ' ')) {
          e.preventDefault()
          navigate(`/reviews/${run.id}`)
        }
      }}
      aria-label={`Open ${prRef(run.subject)}`}
    >
      <Paper withBorder radius="sm" p={8} style={{ opacity: FINISHED_STATUSES.includes(run.status) ? 0.6 : 1 }}>
        <Group justify="space-between" gap={4} wrap="nowrap">
          <PrRef pr={run.subject} runId={run.id} status={run.status} />
          <RoundPips round={run.round} botOnly={run.botOnlyRounds} compact />
        </Group>
        <Text size="sm" fw={500} lineClamp={2} mt={2} lh={1.3}>
          {run.subject.title}
        </Text>
        <Box mt={4}>
          <AuthorLine run={run} />
        </Box>
        <Group gap={6} mt={4} wrap="nowrap">
          <StageText stage={run.stage} openGate={run.openGate} />
          {run.status === 'Failed' && (
            <Badge size="xs" color="danger" variant="light">
              failed
            </Badge>
          )}
        </Group>
        <Box mt={4}>
          <RunActivity run={run} now={now} />
          <OpenFindingsCell run={run} />
          <RunHealthBadge run={run} />
        </Box>
        <Group justify="space-between" mt={6} wrap="nowrap" gap={4}>
          <ModelBadges models={run.models} max={3} />
          <CostText usd={run.costUsd} split={runCostSplit(run)} />
        </Group>
        <Text size="xs" c="dimmed" mt={2}>
          {fmtAgo(run.updatedAt, now)}
        </Text>
      </Paper>
    </UnstyledButton>
  )
}

const BOARD_STATUSES = new Set(BOARD_COLUMNS.flatMap((c) => c.statuses))

/**
 * One column per "whose move" group; header shows count and Σ cost. A status no column lists (a
 * newer server) gets an extra "Other" column rather than disappearing.
 */
export function RunsBoard({ runs, now }: { runs: ReviewRunSummaryDto[]; now: number }) {
  const unknown = [...new Set(runs.map((r) => r.status).filter((s) => !BOARD_STATUSES.has(s)))]
  const columns = unknown.length > 0 ? [...BOARD_COLUMNS, { key: 'other', title: 'Other', statuses: unknown, color: 'gray' }] : BOARD_COLUMNS
  return (
    <ScrollArea type="auto" offsetScrollbars>
      <Box style={{ display: 'grid', gridTemplateColumns: `repeat(${columns.length}, minmax(220px, 1fr))`, gap: 8, minWidth: columns.length * 228 }}>
        {columns.map((col) => {
          const items = runs.filter((r) => col.statuses.includes(displayedRunStatus(r)))
          const cost = items.reduce((sum, r) => sum + r.costUsd, 0)
          const split = { actual: items.reduce((sum, r) => sum + r.costActualUsd, 0), estimate: items.reduce((sum, r) => sum + r.costEstimatedUsd, 0) }
          return (
            <Stack key={col.key} gap={6}>
              <Paper p={6} radius="sm" bg="dark.6" style={{ borderTop: `3px solid var(--mantine-color-${col.color}-6)` }}>
                <Group justify="space-between" wrap="nowrap">
                  <Text size="sm" fw={700}>
                    {col.title}
                  </Text>
                  <Badge size="sm" variant="filled" color={col.color}>
                    {items.length}
                  </Badge>
                </Group>
                <Group gap={4}>
                  <CostText usd={cost} split={split} dimmed />
                  <Text size="xs" c="dimmed">
                    · {col.statuses.map((s) => RUN_STATUS_META[s].label.toLowerCase()).join(', ')}
                  </Text>
                </Group>
              </Paper>
              {items.map((r) => (
                <BoardCard key={r.id} run={r} now={now} />
              ))}
              {items.length === 0 && (
                <Text size="xs" c="dimmed" ta="center" py="sm">
                  —
                </Text>
              )}
            </Stack>
          )
        })}
      </Box>
    </ScrollArea>
  )
}
