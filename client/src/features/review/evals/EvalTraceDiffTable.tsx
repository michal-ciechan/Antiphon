import type { ReactNode } from 'react'
import { Badge, Group, Table, Text } from '@mantine/core'
import type {
  ReviewTraceDiffField,
  ReviewTraceDiffNodeDto,
  ReviewTraceDiffSideDto,
  ReviewTraceRunDiffDto,
} from '../../../api/reviewEvals'
import { fmtCost, fmtTokens } from '../reviewFormat'

const CHANGED_BG = 'var(--mantine-color-yellow-light)'
const RUN_ONLY_BG = 'var(--mantine-color-green-light)'
const BASELINE_ONLY_BG = 'var(--mantine-color-red-light)'

function fmtMs(ms: number | null): string {
  if (ms == null) return '—'
  if (ms < 1000) return `${ms}ms`
  const s = ms / 1000
  return s < 60 ? `${s.toFixed(1)}s` : `${Math.floor(s / 60)}m ${Math.round(s % 60)}s`
}

function signed(text: string, delta: number): string {
  return delta > 0 ? `+${text}` : delta < 0 ? `−${text.replace(/^[−-]/, '')}` : text
}

interface Column {
  label: string
  fields: ReviewTraceDiffField[]
  value: (side: ReviewTraceDiffSideDto) => string
  delta?: (row: ReviewTraceDiffNodeDto) => string | null
}

const COLUMNS: Column[] = [
  { label: 'Status', fields: ['status', 'executions'], value: (s) => (s.executions > 1 ? `${s.status} ×${s.executions}` : s.status) },
  { label: 'Outcome', fields: ['outcome'], value: (s) => s.outcome ?? '—' },
  {
    label: 'Model',
    fields: ['provider', 'model'],
    value: (s) => (s.model || s.provider ? [s.provider, s.model].filter(Boolean).join(' / ') : '—'),
  },
  {
    label: 'In',
    fields: ['inputTokens'],
    value: (s) => fmtTokens(s.inputTokens),
    delta: (r) => (r.inputTokensDelta ? signed(fmtTokens(Math.abs(r.inputTokensDelta)), r.inputTokensDelta) : null),
  },
  {
    label: 'Out',
    fields: ['outputTokens'],
    value: (s) => fmtTokens(s.outputTokens),
    delta: (r) => (r.outputTokensDelta ? signed(fmtTokens(Math.abs(r.outputTokensDelta)), r.outputTokensDelta) : null),
  },
  {
    label: 'Cost',
    fields: ['costUsd'],
    value: (s) => fmtCost(s.costUsd),
    delta: (r) => (r.costUsdDelta ? signed(fmtCost(Math.abs(r.costUsdDelta)), r.costUsdDelta) : null),
  },
  {
    label: 'Duration',
    fields: ['durationMs'],
    value: (s) => fmtMs(s.durationMs),
    delta: (r) => (r.durationMsDelta ? signed(fmtMs(Math.abs(r.durationMsDelta)), r.durationMsDelta) : null),
  },
]

function rowKey(row: ReviewTraceDiffNodeDto): string {
  return `${row.iteration}:${row.nodeId}:${row.itemKey ?? ''}`
}

function Cell({ row, column }: { row: ReviewTraceDiffNodeDto; column: Column }) {
  const changed = column.fields.some((f) => row.changed.includes(f))
  let content: ReactNode
  if (row.run && row.baseline) {
    const before = column.value(row.baseline)
    const after = column.value(row.run)
    const delta = changed ? column.delta?.(row) : null
    content = changed ? (
      <>
        <Text span size="xs" c="dimmed" td="line-through">
          {before}
        </Text>{' '}
        → {after}
        {delta ? (
          <Text span size="xs" c="dimmed">
            {' '}
            ({delta})
          </Text>
        ) : null}
      </>
    ) : (
      after
    )
  } else {
    content = column.value((row.run ?? row.baseline)!)
  }
  return (
    <Table.Td
      data-changed={changed ? 'true' : undefined}
      style={{ whiteSpace: 'nowrap', background: changed ? CHANGED_BG : undefined }}
    >
      <Text span size="xs" ff="monospace">
        {content}
      </Text>
    </Table.Td>
  )
}

/**
 * GitHub #130: one eval case's run against its baseline run, node by node (aligned by iteration, node id and item
 * key on the server). A changed cell is highlighted and shows baseline → run with the delta; a node that ran in only
 * one of the two runs is marked and tinted.
 */
export function EvalTraceDiffTable({ diff, showSame = true }: { diff: ReviewTraceRunDiffDto; showSame?: boolean }) {
  const rows = showSame ? diff.nodes : diff.nodes.filter((n) => n.change !== 'Same')
  return (
    <div>
      <Group gap="xs" mb={4}>
        <Text size="xs" c="dimmed">
          {diff.changed} changed · {diff.runOnly} only in run · {diff.baselineOnly} only in baseline · {diff.same} same
        </Text>
        <Text size="xs" c="dimmed" ff="monospace">
          cost {signed(fmtCost(Math.abs(diff.costUsdDelta)), diff.costUsdDelta)} · in{' '}
          {signed(fmtTokens(Math.abs(diff.inputTokensDelta)), diff.inputTokensDelta)} · out{' '}
          {signed(fmtTokens(Math.abs(diff.outputTokensDelta)), diff.outputTokensDelta)}
        </Text>
      </Group>
      <Table.ScrollContainer minWidth={640}>
        <Table striped={false} withRowBorders verticalSpacing={2} horizontalSpacing={6} fz="xs" aria-label="Trace diff">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>Node</Table.Th>
              {COLUMNS.map((c) => (
                <Table.Th key={c.label}>{c.label}</Table.Th>
              ))}
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {rows.map((row) => (
              <Table.Tr
                key={rowKey(row)}
                data-change={row.change}
                style={{
                  background: row.change === 'RunOnly' ? RUN_ONLY_BG : row.change === 'BaselineOnly' ? BASELINE_ONLY_BG : undefined,
                }}
              >
                <Table.Td style={{ whiteSpace: 'nowrap' }}>
                  <Group gap={4} wrap="nowrap">
                    <Text span size="xs" c="dimmed">
                      {row.iteration}
                    </Text>
                    <Text span size="xs" ff="monospace">
                      {row.itemKey ? `${row.nodeId} ${row.itemKey}` : row.nodeId}
                    </Text>
                    {row.change === 'RunOnly' && (
                      <Badge size="xs" color="green" variant="light">
                        only in run
                      </Badge>
                    )}
                    {row.change === 'BaselineOnly' && (
                      <Badge size="xs" color="red" variant="light">
                        only in baseline
                      </Badge>
                    )}
                  </Group>
                </Table.Td>
                {COLUMNS.map((c) => (
                  <Cell key={c.label} row={row} column={c} />
                ))}
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </Table.ScrollContainer>
    </div>
  )
}
