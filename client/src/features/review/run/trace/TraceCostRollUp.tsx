import { Group, Paper, SegmentedControl, SimpleGrid, Stack, Table, Text } from '@mantine/core'
import { useMemo, useState } from 'react'
import type { AxisSpan } from '../../../trace-viewer/traceAxis'
import { costRollUp, type CostRollUpEntry } from '../../../trace-viewer/traceCost'
import { formatCost, formatTokens } from '../../../trace-viewer/traceFormat'

function pct(value: number | null): string {
  return value === null ? '' : `${value.toFixed(value < 10 ? 1 : 0)}%`
}

function RollUpTable({ title, entries, testId }: { title: string; entries: CostRollUpEntry[]; testId: string }) {
  return (
    <Stack gap={4}>
      <Text size="xs" fw={600}>
        {title}
      </Text>
      {entries.length === 0 ? (
        <Text size="xs" c="dimmed">
          None.
        </Text>
      ) : (
        <Table withRowBorders={false} verticalSpacing={2} horizontalSpacing={6} fz="xs" data-testid={testId}>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>Name</Table.Th>
              <Table.Th ta="right">USD</Table.Th>
              <Table.Th ta="right">Share</Table.Th>
              <Table.Th ta="right">Tokens</Table.Th>
              <Table.Th ta="right">Calls</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {entries.map((entry) => (
              <Table.Tr key={entry.name} data-testid="trace-rollup-row" data-name={entry.name}>
                <Table.Td title={entry.executions > 1 ? `${entry.executions} executions` : undefined}>{entry.name}</Table.Td>
                <Table.Td ta="right" ff="monospace">
                  {entry.usd !== null ? (
                    formatCost(entry.usd)
                  ) : (
                    <Text span size="xs" c="dimmed" title={entry.tokens ? 'Tokens but no price: an unpriced model' : 'No model cost (code, gate, wait or cache hit)'}>
                      {entry.tokens ? 'no price' : 'no cost'}
                    </Text>
                  )}
                </Table.Td>
                <Table.Td ta="right" ff="monospace">
                  {pct(entry.sharePct)}
                </Table.Td>
                <Table.Td ta="right" ff="monospace">
                  {entry.tokens !== null ? formatTokens(entry.tokens) : ''}
                </Table.Td>
                <Table.Td ta="right" ff="monospace">
                  {entry.calls}
                </Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      )}
    </Stack>
  )
}

/**
 * GitHub #216: where the run's money went: cost per node name (`review`, `categorise`, `verify`, ...) and per reviewer,
 * summed across rounds, with share of the run's cost, tokens and call count; and the same split for each round.
 */
export function TraceCostRollUp({ spans }: { spans: AxisSpan[] }) {
  const rollUp = useMemo(() => costRollUp(spans), [spans])
  const [scope, setScope] = useState('all')
  const round = scope === 'all' ? null : rollUp.rounds.find((r) => String(r.round) === scope) ?? null
  const shown = round ?? rollUp
  if (rollUp.byNode.length === 0) return null
  return (
    <Paper withBorder p="xs" radius="sm" data-testid="trace-cost-rollup">
      <Stack gap="xs">
        <Group justify="space-between" wrap="wrap" gap="xs">
          <Text size="sm" fw={600}>
            Where the cost went
          </Text>
          {rollUp.rounds.length > 1 && (
            <SegmentedControl
              size="xs"
              value={round ? scope : 'all'}
              onChange={setScope}
              aria-label="Cost roll-up scope"
              data={[
                { value: 'all', label: 'All rounds' },
                ...rollUp.rounds.map((r) => ({ value: String(r.round), label: `Round ${r.round}` })),
              ]}
            />
          )}
        </Group>
        <Text size="xs" c="dimmed" data-testid="trace-rollup-total">
          {shown.usd !== null ? formatCost(shown.usd) : 'no priced cost'}
          {round ? ` in round ${round.round} (${pct(round.sharePct)} of the run)` : ' in all rounds'}
          {shown.tokens !== null ? ` · ${formatTokens(shown.tokens)} tokens` : ''} · {shown.calls} call{shown.calls === 1 ? '' : 's'}
          {!round && rollUp.rounds.length > 1
            ? ` · by round: ${rollUp.rounds.map((r) => `${r.usd !== null ? formatCost(r.usd) : '-'}`).join(', ')}`
            : ''}
        </Text>
        <SimpleGrid cols={{ base: 1, md: 2 }} spacing="sm">
          <RollUpTable title="By node" entries={shown.byNode} testId="trace-rollup-nodes" />
          <RollUpTable title="By reviewer" entries={shown.byReviewer} testId="trace-rollup-reviewers" />
        </SimpleGrid>
      </Stack>
    </Paper>
  )
}
