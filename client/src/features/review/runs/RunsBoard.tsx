import { Anchor, Badge, Box, Group, Paper, ScrollArea, Stack, Text } from '@mantine/core'
import { Link } from 'react-router'
import type { ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { CostText } from '../components/CostText'
import { ModelBadges, StageText } from '../components/ReviewBadges'
import { RoundPips } from '../components/RoundPips'
import { RunActivity } from '../components/RunActivity'
import { fmtAgo, runCostSplit } from '../reviewFormat'
import { RunPrRef } from '../components/RunPrRef'
import { displayedRunStatus, RUN_STATUS_META } from '../reviewMeta'
import { AuthorLine, OpenFindingsCell } from './RunsTable'
import { BOARD_COLUMNS, FINISHED_STATUSES } from './runFilters'
import { RunHealthBadge } from '../components/RunHealthBadge'
import classes from './RunsBoard.module.css'

function BoardCard({ run, now }: { run: ReviewRunSummaryDto; now: number }) {
  return (
    <Paper withBorder radius="sm" p={8} className={classes.card} data-testid="review-board-card"
      style={{ opacity: FINISHED_STATUSES.includes(run.status) ? 0.6 : 1 }}>
      <Group justify="space-between" gap={4} wrap="nowrap" className={classes.targets}>
        <RunPrRef run={run} />
        <RoundPips round={run.round} botOnly={run.botOnlyRounds} compact />
      </Group>
      <Anchor component={Link} to={`/reviews/${run.id}`} size="sm" fw={500} c="gray.1" mt={2} lh={1.3} display="block" className={classes.title}>
        <Text span inherit lineClamp={2}>{run.subject.title}</Text>
      </Anchor>
      <Box mt={4} className={classes.targetGroups}>
        <AuthorLine run={run} />
      </Box>
      <Group gap={6} mt={4} wrap="nowrap" className={run.openGate ? classes.targets : undefined}>
        <StageText stage={run.stage} openGate={run.openGate} />
        {run.status === 'Failed' && (
          <Badge size="xs" color="danger" variant="light">
            failed
          </Badge>
        )}
      </Group>
      <Box mt={4}>
        <RunActivity run={run} now={now} />
        <OpenFindingsCell run={run} nonBlockingClassName={classes.target} />
        <div className={classes.targetGroups}>
          <RunHealthBadge run={run} />
        </div>
      </Box>
      <Group justify="space-between" mt={6} wrap="nowrap" gap={4} className={classes.modelsAndCost}>
        <ModelBadges models={run.models} max={3} />
        <CostText usd={run.costUsd} split={runCostSplit(run)} />
      </Group>
      <Text size="xs" c="dimmed" mt={2}>
        {fmtAgo(run.updatedAt, now)}
      </Text>
    </Paper>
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
