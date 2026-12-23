import { Box, Group, HoverCard, Stack, Table, Text, UnstyledButton } from '@mantine/core'
import type { ReviewRunDetailDto } from '../../../../api/reviewEngine'
import { ModelBadges } from '../../components/ReviewBadges'
import { fmtCost, fmtTokens } from '../../reviewFormat'
import { RunCostFooter } from '../RunHeader'
import { costByModel, costByRound } from './runMove'

/** To the cent, which is close enough to compare models. */
const cents = (usd: number) => (usd > 0 && usd < 0.005 ? '<1¢' : usd === 0 ? '0¢' : `$${usd.toFixed(2)}`)

/** One number; the models, the rounds and what was really billed are on the card behind it. */
export function CostFact({ run }: { run: ReviewRunDetailDto }) {
  const models = costByModel(run)
  const rounds = costByRound(run)
  const lost = run.costSupersededUsd ?? 0
  return (
    <HoverCard width={360} position="bottom-start" withArrow shadow="md" openDelay={150}>
      <HoverCard.Target>
        <UnstyledButton data-testid="run-cost" aria-label={`Cost ${fmtCost(run.costUsd)}, show each model`} lh={1}
          style={{ cursor: 'help' }}>
          <Text span size="sm" ff="monospace" fw={600}>{run.costUsd === 0 ? '—' : fmtCost(run.costUsd)}</Text>
          {lost > 0 && <Text span size="10px" c="orange" ml={5}>{fmtCost(lost)} lost</Text>}
        </UnstyledButton>
      </HoverCard.Target>
      <HoverCard.Dropdown p="xs">
        <Stack gap={8}>
          {models.length > 0 ? (
            <Table verticalSpacing={2} horizontalSpacing={4} fz="xs">
              <Table.Tbody>
                {models.map((m) => (
                  <Table.Tr key={m.model}>
                    <Table.Td><ModelBadges models={[m.model]} max={1} /></Table.Td>
                    <Table.Td c="dimmed">{m.calls} {m.calls === 1 ? 'call' : 'calls'}</Table.Td>
                    <Table.Td c="dimmed" ta="right">{fmtTokens(m.tokens)} tokens</Table.Td>
                    <Table.Td ta="right" ff="monospace">{cents(m.costUsd)}</Table.Td>
                  </Table.Tr>
                ))}
              </Table.Tbody>
            </Table>
          ) : <Text size="xs" c="dimmed">No model has been called yet.</Text>}
          {rounds.length > 1 && (
            <Group gap={10}>
              {rounds.map((r) => (
                <Text key={r.round} size="xs"><Text span size="xs" c="dimmed">Round {r.round}</Text> {fmtCost(r.costUsd)}</Text>
              ))}
            </Group>
          )}
          <Box>
            <Text size="xs" c="dimmed">Billed: {cents(run.costActualUsd)}. The rest, {cents(run.costEstimatedUsd)}, ran on subscriptions
              and is what it would have cost.</Text>
            {lost > 0 && <Text size="xs" c="orange">{cents(lost)} went on reviews that a new push stopped.</Text>}
          </Box>
          <RunCostFooter run={run} />
        </Stack>
      </HoverCard.Dropdown>
    </HoverCard>
  )
}
