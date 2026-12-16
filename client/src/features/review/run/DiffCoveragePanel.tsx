import { Badge, Code, Group, Paper, ScrollArea, Stack, Table, Text, Tooltip } from '@mantine/core'
import type { ReviewDiffCoverageDto } from '../../../api/reviewEngine'
import { coverageBudget, coverageCounts, formatCount } from './diffCoverageFormat'

function Paths({ label, paths }: { label: string; paths: string[] }) {
  return (
    <ScrollArea.Autosize mah={240} type="auto" aria-label={label}>
      <Stack gap={2}>
        {paths.map((p) => (
          <Code key={p} fz="xs">{p}</Code>
        ))}
      </Stack>
    </ScrollArea.Autosize>
  )
}

/**
 * GitHub #327: what the reviewers saw of the latest iteration's changed files: the counts, each reviewer group's whole and opened files
 * and the pointed-at files it never saw, the shared diff's budget, and every production file no reviewer saw.
 */
export function DiffCoveragePanel({ coverage }: { coverage: ReviewDiffCoverageDto }) {
  const budget = coverageBudget(coverage)
  const groups = coverage.groups ?? []
  const listed = coverage.unseenProduction
  return (
    <Paper withBorder p="sm" radius="sm" data-testid="diff-coverage">
      <Stack gap="xs">
        <Group gap="xs">
          <Text fw={600} size="sm">Diff coverage, iteration {coverage.iteration}</Text>
          {coverage.partial && <Badge size="xs" variant="light" color="yellow">partial</Badge>}
        </Group>
        <Text size="sm">{coverageCounts(coverage)}</Text>
        {budget && <Text size="xs" c="dimmed">{budget}</Text>}
        {groups.length > 0 && (
          <Table striped withTableBorder fz="xs" aria-label="Coverage per reviewer group">
            <Table.Thead>
              <Table.Tr>
                <Table.Th>Group</Table.Th>
                <Table.Th ta="right">Whole</Table.Th>
                <Table.Th ta="right">Opened</Table.Th>
                <Table.Th ta="right">Pointed at, unseen</Table.Th>
                <Table.Th ta="right">Pack tokens</Table.Th>
                <Table.Th ta="right">Its share</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {groups.map((g) => (
                <Table.Tr key={g.groupKey}>
                  <Table.Td><Code>{g.groupKey}</Code></Table.Td>
                  <Table.Td ta="right">{formatCount(g.whole)}</Table.Td>
                  <Table.Td ta="right">{formatCount(g.opened)}</Table.Td>
                  <Table.Td ta="right">
                    {g.unseenPaths.length > 0 ? (
                      <Tooltip label={<Stack gap={0}>{g.unseenPaths.map((p) => <Text key={p} size="xs">{p}</Text>)}</Stack>} withArrow multiline>
                        <Text size="xs" span td="underline" style={{ textDecorationStyle: 'dotted' }}>{g.relevantUnseen} of {g.relevant}</Text>
                      </Tooltip>
                    ) : (
                      `${g.relevantUnseen} of ${g.relevant}`
                    )}
                  </Table.Td>
                  <Table.Td ta="right">{formatCount(g.packTokens)}</Table.Td>
                  <Table.Td ta="right">{g.shardTokens > 0 ? formatCount(g.shardTokens) : '-'}</Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        )}
        {listed.length > 0 && (
          <>
            <Text size="sm" fw={600}>
              Production files no reviewer saw ({formatCount(coverage.productionUnseen)})
              {listed.length < coverage.productionUnseen ? `: the first ${formatCount(listed.length)}` : ''}
            </Text>
            <Paths label="Production files no reviewer saw" paths={listed} />
          </>
        )}
      </Stack>
    </Paper>
  )
}
