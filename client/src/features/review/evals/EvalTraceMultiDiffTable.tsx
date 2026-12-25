import { Badge, Group, Table, Text } from '@mantine/core'
import type { ReviewTraceDiffSideDto, ReviewTraceMultiDiffDto, ReviewTraceMultiDiffNodeDto } from '../../../api/reviewEvals'
import { fmtCost, fmtTokens } from '../reviewFormat'

const CHANGED_BG = 'var(--mantine-color-yellow-light)'

function sideText(side: ReviewTraceDiffSideDto): string {
  const model = side.model || side.provider ? [side.provider, side.model].filter(Boolean).join(' / ') : '—'
  return `${side.executions > 1 ? `${side.status} ×${side.executions}` : side.status} · ${model} · ${fmtTokens(side.inputTokens)} in · ${fmtCost(side.costUsd)}`
}

function rowKey(row: ReviewTraceMultiDiffNodeDto): string {
  return `${row.iteration}:${row.nodeId}:${row.itemKey ?? ''}`
}

/**
 * GitHub #165: the trace diff (#130) beyond two runs: one case's runs (one per eval) aligned node by node. A row whose sides
 * differ is tinted and names the fields; a run with no execution of the node shows a dash.
 */
export function EvalTraceMultiDiffTable({
  diff,
  labels,
  showSame = true,
}: {
  diff: ReviewTraceMultiDiffDto
  labels: string[]
  showSame?: boolean
}) {
  const rows = showSame ? diff.nodes : diff.nodes.filter((n) => n.changed.length > 0)
  return (
    <div>
      <Group gap="xs" mb={4}>
        <Text size="xs" c="dimmed">
          {diff.changed} differ · {diff.same} same
        </Text>
        <Text size="xs" c="dimmed" ff="monospace">
          {labels.map((label, i) => `${label} ${fmtCost(diff.costUsd[i] ?? 0)}`).join(' · ')}
        </Text>
      </Group>
      <Table.ScrollContainer minWidth={320 + 220 * labels.length}>
        <Table withRowBorders verticalSpacing={2} horizontalSpacing={6} fz="xs" aria-label="Trace diff across evals">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>Node</Table.Th>
              {labels.map((label, i) => (
                <Table.Th key={`${label}:${i}`}>{label}</Table.Th>
              ))}
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {rows.map((row) => (
              <Table.Tr
                key={rowKey(row)}
                data-differs={row.changed.length > 0 ? 'true' : undefined}
                style={{ background: row.changed.length > 0 ? CHANGED_BG : undefined }}
              >
                <Table.Td style={{ whiteSpace: 'nowrap' }}>
                  <Group gap={4} wrap="nowrap">
                    <Text span size="xs" c="dimmed">
                      {row.iteration}
                    </Text>
                    <Text span size="xs" ff="monospace">
                      {row.itemKey ? `${row.nodeId} ${row.itemKey}` : row.nodeId}
                    </Text>
                    {row.changed.length > 0 && (
                      <Badge size="xs" color="yellow" variant="light">
                        {row.changed.join(', ')}
                      </Badge>
                    )}
                  </Group>
                </Table.Td>
                {labels.map((label, i) => {
                  const side = row.sides[i]
                  return (
                    <Table.Td key={`${label}:${i}`} style={{ whiteSpace: 'nowrap' }}>
                      <Text span size="xs" ff="monospace" c={side ? undefined : 'dimmed'}>
                        {side ? sideText(side) : '—'}
                      </Text>
                    </Table.Td>
                  )
                })}
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </Table.ScrollContainer>
    </div>
  )
}
