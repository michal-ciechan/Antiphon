import { Alert, Card, Table, Text, Title, Tooltip } from '@mantine/core'
import { useQuery } from '@tanstack/react-query'
import { getApiErrorMessage } from '../../../api/client'
import { reviewStatsApi, type ReplyReadingGroup, type StatsPeriod } from '../../../api/reviewStats'

const pct = (share: number | null | undefined) => (share == null ? '–' : `${Math.round(share * 100)}%`)
const of = (count: number, share: number | null | undefined) => (share == null ? '–' : `${count} (${pct(share)})`)

/**
 * GitHub #388: how often a reply's first reading was under the bar, and what the second reading made of it, per first model and list of
 * outcomes: the numbers to set the bar by. Nothing is shown while no reply was held against a bar.
 */
export function ReplyReadingStats({ team, period }: { team: string; period: StatsPeriod }) {
  const { since, until, days } = period
  const query = useQuery({ queryKey: ['reviewStats', 'replies', team, since, until, days], queryFn: () => reviewStatsApi.replies(team, period), retry: false })
  if (query.error) return <Alert color="red">{getApiErrorMessage(query.error, 'Could not load how replies were read.')}</Alert>
  const groups = query.data?.groups ?? []
  if (!groups.some((g) => g.checked)) return null
  return (
    <Card withBorder padding="sm" aria-label="Replies read" component="section">
      <Title order={4} mb="xs">Replies read</Title>
      <Table.ScrollContainer minWidth={620}>
        <Table fz="sm" verticalSpacing={4}>
          <Table.Thead>
            <Table.Tr>
              <Table.Th>First model</Table.Th>
              <Table.Th>Outcomes</Table.Th>
              <Table.Th ta="right">Replies</Table.Th>
              <Head label="Under the bar" help="The first model was not sure enough, so a second one was asked. Share of the replies a bar applied to." />
              <Head label="Agreed" help="The second model read the reply the same way. Often: the bar may be too high." />
              <Head label="Not fixed after all" help="First read as fixed, and the second model read something else: the mistakes the bar caught." />
              <Head label="No second answer" help="The second model failed or refused, so the first reading stood." />
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>{groups.map((g) => <Row key={`${g.optionSet}/${g.provider}/${g.model}`} group={g} />)}</Table.Tbody>
        </Table>
      </Table.ScrollContainer>
      {query.data?.truncated ? <Text size="xs" c="dimmed">More replies than the report reads: these are the newest.</Text> : null}
    </Card>
  )
}

function Head({ label, help }: { label: string; help: string }) {
  return <Table.Th ta="right"><Tooltip label={help} multiline w={260}><span tabIndex={0}>{label}</span></Tooltip></Table.Th>
}

function Row({ group: g }: { group: ReplyReadingGroup }) {
  return (
    <Table.Tr>
      <Table.Td>{g.model ?? g.provider ?? 'No answer from the first model'}</Table.Td>
      <Table.Td>{g.optionSet ? <>Our own <Text span size="xs" c="dimmed">{g.optionSet.slice(0, 6)}</Text></> : 'Built in'}</Table.Td>
      <Table.Td ta="right">{g.replies}</Table.Td>
      <Table.Td ta="right">{of(g.escalated, g.escalationRate)}</Table.Td>
      <Table.Td ta="right">{of(g.agreed, g.agreementRate)}</Table.Td>
      <Table.Td ta="right" c={g.fixedFlipped ? 'yellow.5' : undefined}>{g.judged ? g.fixedFlipped : '–'}</Table.Td>
      <Table.Td ta="right" c={g.judgeFailed ? 'red.4' : undefined}>{g.checked ? g.judgeFailed : '–'}</Table.Td>
    </Table.Tr>
  )
}
