import { Alert, Anchor, Group, Loader, Stack, Table, Text, Title } from '@mantine/core'
import { Link, useParams, useSearchParams } from 'react-router'
import { reviewTriggerApi, type TriggerRuleScope } from '../../../api/reviewEngine'
import { useReviewMe } from '../useReview'
import { TriggerOverridesTable } from './TriggerOverridesTable'
import { ReviewRunsLink } from './RunTriggerDetails'
import { TriggerRuleEditor } from './TriggerRuleEditor'
import { triggerRuleLink } from './triggerRuleLinks'
import { triggerDate, triggerError, useTriggerQuery } from './useTriggerPolicy'
import { GuideLink } from '../../guides/GuideLink'
import { PeopleDisplaySetting } from '../components/PeopleDisplaySetting'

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
        ? <>
            <TriggerRuleEditor scope={scope as TriggerRuleScope} ruleKey={key} />
            <RuleOverrides scope={scope as TriggerRuleScope} ruleKey={key} />
          </>
        : <Alert color="red">Choose an instance, organization or repository rule.</Alert>}
    </Stack>
  )
}

function RuleOverrides({ scope, ruleKey }: { scope: TriggerRuleScope; ruleKey: string }) {
  const overrides = useTriggerQuery(['overrides', scope, ruleKey], () => reviewTriggerApi.overrides(scope, ruleKey))
  return (
    <>
      {overrides.isLoading && <Loader size="sm" />}
      {overrides.error && <Alert color="red">{triggerError(overrides.error)}</Alert>}
      {overrides.data && <TriggerOverridesTable overrides={overrides.data} />}
    </>
  )
}

export function ReviewTeamPage() {
  const { org, team } = useParams()
  const key = `${org}/${team}`.toLowerCase()
  const repos = useTriggerQuery(['repos', 'enrolled'], () => reviewTriggerApi.repos('enrolled'))
  const seen = useTriggerQuery(['repos', 'seen'], () => reviewTriggerApi.repos('seen'))
  const teamRepos = [...(repos.data ?? []), ...(seen.data ?? [])]
    .filter((repo) => repo.layerTeam?.toLowerCase() === key)
    .sort((a, b) => a.fullName.localeCompare(b.fullName))
  return (
    <Stack p="md">
      <Anchor component={Link} to="/reviews/repos" size="sm">Review repos</Anchor>
      <Title order={2}>{key} team rule</Title>
      <TriggerRuleEditor scope="team" ruleKey={key} />
      <Stack gap="xs">
        <Title order={3}>Layer team repositories</Title>
        {(repos.isLoading || seen.isLoading) && <Loader size="sm" />}
        {(repos.error || seen.error) && <Alert color="red">{triggerError(repos.error ?? seen.error)}</Alert>}
        {repos.data && seen.data && !teamRepos.length && <Text size="sm" c="dimmed">No layer team repositories.</Text>}
        {teamRepos.map((repo) => (
          <Anchor key={repo.repositoryId} size="sm" component={Link} to={triggerRuleLink('repo', repo.repositoryId)}>
            {repo.fullName}
          </Anchor>
        ))}
      </Stack>
      <RuleOverrides scope="team" ruleKey={key} />
    </Stack>
  )
}

export function MyReviewSettingsPage() {
  const me = useReviewMe()
  return (
    <Stack p="md">
      <ReviewRunsLink />
      <Group justify="space-between" align="center">
        <Title order={2}>My review settings</Title>
        <GuideLink id="add-a-repo" title="Add a repo" />
      </Group>
      <PeopleDisplaySetting />
      <Text size="sm">This rule applies to your own pull requests. Inherited settings here are instance values. Repository, team and organization rules can also apply to a specific PR.</Text>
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
