import { Alert, Loader, Stack, Table, Text, Title } from '@mantine/core'
import { useParams, useSearchParams } from 'react-router'
import { reviewTriggerApi, type TriggerRuleScope } from '../../../api/reviewEngine'
import { useReviewMe } from '../useReview'
import { ReviewRunsLink } from './RunTriggerDetails'
import { TriggerRuleEditor } from './TriggerRuleEditor'
import { triggerDate, triggerError, useTriggerQuery } from './useTriggerPolicy'

const ruleScopes: readonly string[] = ['instance', 'org', 'repo']

export function ReviewTriggerRulePage() {
  const { scope } = useParams()
  const [params] = useSearchParams()
  const key = params.get('key')
  return (
    <Stack p="md">
      <ReviewRunsLink />
      <Title order={2}>Review trigger rule</Title>
      {scope && ruleScopes.includes(scope) && key
        ? <TriggerRuleEditor scope={scope as TriggerRuleScope} ruleKey={key} />
        : <Alert color="red">Choose an instance, organization or repository rule.</Alert>}
    </Stack>
  )
}

export function MyReviewSettingsPage() {
  const me = useReviewMe()
  return (
    <Stack p="md">
      <ReviewRunsLink />
      <Title order={2}>My review settings</Title>
      <Text size="sm">This rule applies to your own pull requests. Inherited settings here are instance values. Repository and organization rules can also apply to a specific PR.</Text>
      {me.isLoading && <Loader size="sm" />}
      {me.error && <Alert color="red">{triggerError(me.error)}</Alert>}
      {me.data?.login && <TriggerRuleEditor scope="user" ruleKey={me.data.login} />}
    </Stack>
  )
}

export function ReviewTriggerCoveragePage() {
  const coverage = useTriggerQuery(['coverage'], reviewTriggerApi.coverage)
  return (
    <Stack p="md">
      <ReviewRunsLink />
      <Title order={2}>Review trigger coverage</Title>
      {coverage.isLoading && <Loader size="sm" />}
      {coverage.error && <Alert color="red">{triggerError(coverage.error)}</Alert>}
      {coverage.data?.length === 0 && <Text c="dimmed">No coverage notes in the retention window.</Text>}
      {!!coverage.data?.length && (
        <Table.ScrollContainer minWidth={800}>
          <Table striped>
            <Table.Thead><Table.Tr>
              {['Kind', 'Event type', 'Action', 'Reason', 'Count', 'First seen', 'Last seen', 'Fallback changed share']
                .map((heading) => <Table.Th key={heading}>{heading}</Table.Th>)}
            </Table.Tr></Table.Thead>
            <Table.Tbody>{coverage.data.map((row) => (
              <Table.Tr key={JSON.stringify([row.kind, row.eventType, row.action, row.reason])}>
                <Table.Td>{row.kind}</Table.Td><Table.Td>{row.eventType ?? '—'}</Table.Td>
                <Table.Td>{row.action ?? '—'}</Table.Td><Table.Td>{row.reason}</Table.Td>
                <Table.Td>{row.count}</Table.Td><Table.Td>{triggerDate(row.firstSeen)}</Table.Td>
                <Table.Td>{triggerDate(row.lastSeen)}</Table.Td>
                <Table.Td>{row.fallbackChangedShare == null ? '—' : row.fallbackChangedShare.toLocaleString(undefined, { style: 'percent', maximumFractionDigits: 1 })}</Table.Td>
              </Table.Tr>
            ))}</Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      )}
    </Stack>
  )
}
