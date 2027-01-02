import { Box, Divider, Group, Paper, Stack, Text, UnstyledButton } from '@mantine/core'
import { useInterval } from '@mantine/hooks'
import { Fragment, useState, type ReactNode } from 'react'
import { Link, useSearchParams } from 'react-router'
import { usePipeline } from '../../api/agentTasks'
import { InlineSkeleton } from '../../shared/SkeletonLayouts'
import { useSuggestion } from '../../shared/suggestions'
import { TaskDrawer } from '../delegations/TaskDrawer'
import {
  STAGE_LABEL,
  candidateRows,
  fleetStrip,
  foldRows,
  foldedCountLine,
  idleLine,
  isPipelineEmpty,
  stageCountLine,
  stagePinLabel,
  pipelineTotals,
  stageRows,
  visibleStages,
  type DoneCards,
  type PipelineRowView,
  type PipelineTotals,
} from './pipelineStageModel'

function poolBytes(label: string, value?: number) {
  return value == null ? '' : ` · ${label} ${value.toLocaleString('en-US')} B`
}

/**
 * Fleet-wide stage glance: one compact line per card, grouped by role. The same component on
 * desktop and phone — a single column, 560 px max, centred. Tap a task row for the drawer; a
 * ready row on any stage goes to the plan reader when it has a deliverable path.
 */
export function PipelineStagesPanel({ doneCards }: { doneCards?: DoneCards } = {}) {
  const pipeline = usePipeline()
  const totals = useSuggestion('pipeline-totals')
  const [now, setNow] = useState(() => Date.now())
  useInterval(() => setNow(Date.now()), 60_000, { autoInvoke: true })
  const [params, setParams] = useSearchParams()
  const taskId = params.get('task')

  const setTask = (id: string | null) => {
    const next = new URLSearchParams(params)
    if (id) next.set('task', id)
    else next.delete('task')
    setParams(next, { replace: true })
  }

  if (pipeline.isPending) {
    return (
      <Box maw={560} mx="auto" style={{ overflowX: 'hidden' }}>
        <Text size="xs" fw={700} tt="uppercase" mb={4} style={{ letterSpacing: 1 }}>
          Pipeline
        </Text>
        <Stack gap="xs">
          <InlineSkeleton />
          <InlineSkeleton />
          <InlineSkeleton />
        </Stack>
      </Box>
    )
  }

  if (pipeline.isError || !pipeline.data) {
    return (
      <Box maw={560} mx="auto" style={{ overflowX: 'hidden' }}>
        <Text size="sm" c="dimmed" px={4}>
          Couldn&apos;t load the pipeline — retrying.
        </Text>
      </Box>
    )
  }

  const data = pipeline.data
  const { shown, idleCount } = visibleStages(data)
  const empty = isPipelineEmpty(data)

  return (
    <Box w="100%" maw={560} mx="auto" style={{ overflowX: 'hidden' }}>
      {totals && <TotalsLine totals={pipelineTotals(data, doneCards)} />}
      <Text size="sm" c="dimmed" px={4} data-testid="pipeline-strip">
        {fleetStrip(data)}
        {data.runners?.filter(r => r.unavailableReason === 'unreachable').map(r => (
          <Text component="span" key={r.runnerId} c="warning" inherit>
            {' · '}{r.displayName} unreachable · {r.platformObservedAt
              ? `last seen ${Math.max(0, Math.floor((Date.parse(data.asOf) - Date.parse(r.platformObservedAt)) / 1000))}s ago`
              : 'no observation yet'}
          </Text>
        ))}
      </Text>
      {data.runners?.map(({ runnerId, workspaceSlotPool: pool }) => {
        if (!pool) return null
        const { openQuarantines, maxQuarantinedDirectories, degraded } = pool
        return (
          <Text key={runnerId} size="sm" c={degraded ? 'warning' : 'dimmed'} px={4} style={{ overflowWrap: 'anywhere' }}>
            {runnerId} · {degraded ? 'Workspace pool degraded' : 'Workspace pool'} ·{' '}
            {openQuarantines} open {openQuarantines === 1 ? 'quarantine' : 'quarantines'}, limit {maxQuarantinedDirectories}
            {degraded && ' · new slot leases blocked'}
            {degraded && pool.reason === 'disk_floor' && (
              <>
                {' · below disk floor'}
                {poolBytes('free', pool.freeBytes)}
                {poolBytes('floor', pool.floorBytes)}
                {poolBytes('shortfall', pool.shortfallBytes)}
                {poolBytes('estimated quarantine size', pool.quarantinedBytes)}
              </>
            )}
          </Text>
        )
      })}
      {empty ? (
        <Text size="sm" c="dimmed" px={4} mt={4} data-testid="pipeline-empty">
          Nothing in the pipeline.
        </Text>
      ) : (
        <Stack gap="sm" mt={4}>
          {shown.map((stage) => {
            const rows = stageRows(stage, now, data)
            const backlog = stage.role === 'Investigate' ? candidateRows(data) : []
            const pin = stagePinLabel(stage)
            const counts = stageCountLine(stage)
            return (
              <Box key={stage.role} data-testid={`pipeline-stage-${stage.role}`}>
                <Group justify="space-between" wrap="nowrap" px={4} mb={4} gap="xs">
                  <Group gap={6} wrap="nowrap" style={{ minWidth: 0 }}>
                    <Text size="xs" fw={700} tt="uppercase" style={{ letterSpacing: 1 }}>
                      {STAGE_LABEL[stage.role]}
                    </Text>
                    {counts ? (
                      <Text size="xs" c="dimmed" truncate>
                        {counts}
                      </Text>
                    ) : null}
                  </Group>
                  {pin ? (
                    <Text size="xs" c="dimmed" style={{ flexShrink: 0 }}>
                      {pin}
                    </Text>
                  ) : null}
                </Group>
                {backlog.length > 0 ? (
                  <Stack gap={4} mb={rows.length > 0 ? 'xs' : 0}>
                    <Group justify="space-between" px={4} gap="xs">
                      <Text size="xs" fw={600}>Backlog candidates</Text>
                      <Text size="xs" c="dimmed">{data.investigateBacklog.total} total · top {backlog.length}</Text>
                    </Group>
                    <RowList rows={backlog} label="Backlog candidates" onOpen={setTask} />
                    <Text size="xs" c="dimmed" px={4}>Ranked by card priority; dispatch is a decision</Text>
                  </Stack>
                ) : null}
                {rows.length > 0 ? (
                  <RowList rows={rows} label={STAGE_LABEL[stage.role]} onOpen={setTask} />
                ) : null}
              </Box>
            )
          })}
          {idleCount > 0 ? (
            <Text size="xs" c="dimmed" px={4} data-testid="pipeline-idle">
              {idleLine(idleCount)}
            </Text>
          ) : null}
        </Stack>
      )}
      <TaskDrawer taskId={taskId} onClose={() => setTask(null)} />
    </Box>
  )
}

const ROW_BUTTON = { w: '100%', py: 6 } as const

/** CARD-2733 suggestion: the totals line. A number the server does not send yet reads as a dash. */
function TotalsLine({ totals }: { totals: PipelineTotals }) {
  const cells: [number | null, string][] = [
    [totals.done24h, 'done 24h'],
    [totals.done7d, 'done 7 days'],
    [totals.backlog, 'in Backlog'],
    [totals.inProgress, 'in progress'],
  ]
  return (
    <Group justify="space-between" wrap="nowrap" gap="xs" px={4} mb={4} data-testid="pipeline-totals">
      {cells.map(([value, label]) => (
        <Box key={label} style={{ minWidth: 0 }}>
          <Text fw={700} lh={1.2} style={{ fontVariantNumeric: 'tabular-nums' }}>
            {value ?? '–'}
          </Text>
          <Text size="xs" c="dimmed" truncate>
            {label}
          </Text>
        </Box>
      ))}
    </Group>
  )
}

/**
 * One stage's rows in a bordered list. With every CARD-2733 suggestion off it is today's list. Each
 * suggestion folds a busy list differently: `pipeline-fold-more` keeps two rows and a "more" line,
 * `pipeline-fold-counts` keeps one line of counts, `pipeline-fold-ids` keeps card numbers only.
 * Blocked rows always stay in sight.
 */
function RowList({ rows, label, onOpen }: { rows: PipelineRowView[]; label: string; onOpen: (id: string) => void }) {
  const more = useSuggestion('pipeline-fold-more')
  const counts = useSuggestion('pipeline-fold-counts') && !more
  const ids = useSuggestion('pipeline-fold-ids') && !more && !counts
  const [open, setOpen] = useState(false)
  const folding = more || counts || ids
  const { shown, folded } =
    !folding || open ? { shown: rows, folded: [] } : more || rows.length <= 2 ? foldRows(rows) : foldRows(rows, 0)
  const showAll = `Show all ${rows.length} in ${label}`

  const lines: [string, ReactNode][] = shown.map((row) => [row.key, <PipelineRow row={row} onOpen={onOpen} />])
  if (folded.length > 0 && more)
    lines.push(['fold', (
      <UnstyledButton {...ROW_BUTTON} aria-label={showAll} onClick={() => setOpen(true)}>
        <Group justify="space-between" wrap="nowrap" gap="xs">
          <Text size="sm" c="blue.4" style={{ flexShrink: 0 }}>{folded.length} more</Text>
          <Text size="xs" c="dimmed" truncate>{foldedCountLine(folded)}</Text>
        </Group>
      </UnstyledButton>
    )])
  if (folded.length > 0 && counts)
    lines.push(['fold', (
      <UnstyledButton {...ROW_BUTTON} aria-label={showAll} onClick={() => setOpen(true)}>
        <Group justify="space-between" wrap="nowrap" gap="xs">
          <Text size="sm" truncate>{foldedCountLine(folded)}</Text>
          <Text size="xs" c="blue.4" style={{ flexShrink: 0 }}>Show</Text>
        </Group>
      </UnstyledButton>
    )])
  if (folded.length > 0 && ids)
    lines.push(['fold', (
      <Group gap={6} py={6} data-testid="pipeline-fold-ids">
        {folded.map((row) => (
          <RowButton key={row.key} row={row} onOpen={onOpen}>
            <Group gap={4} wrap="nowrap">
              <Box w={6} h={6} bg={row.color} style={{ borderRadius: '50%' }} aria-hidden />
              <Text size="xs" ff="monospace">{row.identifier ?? row.title.slice(0, 14)}</Text>
            </Group>
          </RowButton>
        ))}
        <UnstyledButton aria-label={`Show titles in ${label}`} onClick={() => setOpen(true)}>
          <Text size="xs" c="blue.4">titles</Text>
        </UnstyledButton>
      </Group>
    )])
  if (folding && open && rows.length > 2)
    lines.push(['less', (
      <UnstyledButton {...ROW_BUTTON} aria-label={`Show fewer in ${label}`} onClick={() => setOpen(false)}>
        <Text size="sm" c="blue.4">Show fewer</Text>
      </UnstyledButton>
    )])

  return (
    <Paper withBorder radius="md" px="xs">
      {lines.map(([key, node], index) => (
        <Fragment key={key}>
          {index > 0 && <Divider />}
          {node}
        </Fragment>
      ))}
    </Paper>
  )
}

/** A row's tap target: its drawer, or a link when the row has one. */
function RowButton({
  row,
  onOpen,
  children,
  ...rest
}: {
  row: PipelineRowView
  onOpen: (id: string) => void
  children: ReactNode
  w?: string
  py?: number
}) {
  // A const binding: TypeScript keeps the `in` narrowing inside the onClick closure below, which it
  // drops for `row.target` (a property of a parameter) — `tsc -b` failed on that (CARD-0378).
  const target = row.target
  if ('to' in target) {
    return (
      <UnstyledButton component={Link} to={target.to} {...rest} aria-label={row.ariaLabel} data-testid={`pipeline-row-${row.key}`}>
        {children}
      </UnstyledButton>
    )
  }
  return (
    <UnstyledButton {...rest} aria-label={row.ariaLabel} data-testid={`pipeline-row-${row.key}`} onClick={() => onOpen(target.drawer)}>
      {children}
    </UnstyledButton>
  )
}

function PipelineRow({
  row,
  onOpen,
}: {
  row: PipelineRowView
  onOpen: (id: string) => void
}) {
  const body = (
    <Group wrap="nowrap" gap="xs">
      <Box
        w={8}
        h={8}
        bg={row.color}
        style={{ borderRadius: '50%', flexShrink: 0 }}
        aria-hidden
      />
      <Box style={{ minWidth: 0, flex: 1 }}>
        <Text size="sm" truncate>
          {row.identifier ? (
            <>
              <Text span ff="monospace" c="dimmed">
                {row.identifier}
              </Text>{' '}
              {row.title}
            </>
          ) : (
            row.title
          )}
        </Text>
      </Box>
      <Text size="xs" c="dimmed" style={{ flexShrink: 0, fontVariantNumeric: 'tabular-nums' }}>
        {row.right}
      </Text>
    </Group>
  )

  return (
    <RowButton row={row} onOpen={onOpen} {...ROW_BUTTON}>
      {body}
    </RowButton>
  )
}
