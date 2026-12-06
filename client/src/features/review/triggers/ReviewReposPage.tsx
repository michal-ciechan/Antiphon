import { Alert, Anchor, Button, Code, Group, Loader, NumberInput, Paper, Stack, Table, Tabs, Text, Title } from '@mantine/core'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { useState } from 'react'
import { Link } from 'react-router'
import { reviewTriggerApi, type TriggerRepository, type TriggerRuleScope } from '../../../api/reviewEngine'
import { ReviewRunsLink } from './RunTriggerDetails'
import { decidingRule, isLiveReview, triggerDate, triggerError, triggerQueries, triggerValue, useTriggerQuery } from './useTriggerPolicy'

export function triggerRuleLink(scope: TriggerRuleScope, key: string) {
  return `/reviews/rules/${scope}?${new URLSearchParams({ key })}`
}

function ExplainPr({ repo }: { repo: string }) {
  const [pr, setPr] = useState<number | string>('')
  const explain = useMutation({ mutationFn: (number: number) => reviewTriggerApi.explain(repo, number) })
  const result = explain.data
  return (
    <Stack gap="xs">
      <Group component="form" align="flex-end" onSubmit={(event) => {
        event.preventDefault()
        if (typeof pr === 'number' && Number.isInteger(pr) && pr > 0) explain.mutate(pr)
      }}>
        <NumberInput size="xs" label="PR number" min={1} max={2147483647} allowDecimal={false} value={pr}
          onChange={(value) => { setPr(value); explain.reset() }} />
        <Button size="xs" type="submit" loading={explain.isPending} disabled={!isLiveReview() || typeof pr !== 'number' || pr < 1}>Explain PR</Button>
      </Group>
      {explain.error && <Alert color="red">{triggerError(explain.error)}</Alert>}
      {result && (
        <>
          <Text size="sm"><strong>{result.result}</strong> · {result.reason}</Text>
          <Table.ScrollContainer minWidth={370}>
            <Table fz="sm">
              <Table.Thead><Table.Tr>{['Field', 'Value', 'Scope', 'Source'].map((heading) => <Table.Th key={heading}>{heading}</Table.Th>)}</Table.Tr></Table.Thead>
              <Table.Tbody>{Object.entries(result.provenance).map(([field, origin]) => (
                <Table.Tr key={field}>
                  <Table.Td>{field}</Table.Td><Table.Td>{triggerValue(result.effective[field as keyof typeof result.effective])}</Table.Td>
                  <Table.Td>{origin.scope} {origin.displayName ?? origin.key}</Table.Td><Table.Td>{origin.source}</Table.Td>
                </Table.Tr>
              ))}</Table.Tbody>
            </Table>
          </Table.ScrollContainer>
        </>
      )}
    </Stack>
  )
}

function RepoDetails({ repo }: { repo: TriggerRepository }) {
  const decisions = useTriggerQuery(['repo-decisions', repo.repositoryId],
    () => reviewTriggerApi.decisions({ repositoryId: repo.repositoryId, limit: 10 }))
  return (
    <Stack gap="xs" mt="sm">
      <Title order={4}>Recent decisions</Title>
      {decisions.isLoading && <Loader size="xs" />}
      {decisions.error && <Alert color="red">{triggerError(decisions.error)}</Alert>}
      {decisions.data?.length === 0 && <Text size="sm" c="dimmed">No recent decisions.</Text>}
      {decisions.data?.map((decision) => (
        <Text size="sm" key={decision.id}>
          #{decision.pr} · <Code title={decision.headSha}>{decision.headSha.slice(0, 8)}</Code> · {decision.event} · {decision.result} · {triggerDate(decision.createdAt)}
          <br />{decision.reason}{decidingRule(decision) && ` · ${decidingRule(decision)}`}
        </Text>
      ))}
      <ExplainPr repo={repo.fullName} />
    </Stack>
  )
}

function RepoRow({ repo, enrolled }: { repo: TriggerRepository; enrolled: boolean }) {
  const [expanded, setExpanded] = useState(false)
  const client = useQueryClient()
  const enrollment = useMutation({
    mutationFn: () => reviewTriggerApi.enroll(repo.repositoryId, !enrolled),
    onSuccess: () => client.invalidateQueries({ queryKey: triggerQueries }),
  })
  return (
    <Paper withBorder p="sm">
      <Group justify="space-between" align="flex-start">
        <div>
          <Text fw={600}>{repo.fullName}</Text>
          {enrolled ? (
            <>
              <Text size="sm">{repo.source}{repo.enrolledBy && ` · ${repo.enrolledBy}`}
                {repo.enrolledAt && ` · ${triggerDate(repo.enrolledAt)}`}</Text>
              <Text size="sm">Start {repo.start} · Updates {repo.updates}</Text>
            </>
          ) : <Text size="sm">{repo.prEvents7d} PR events in 7 days · Last event {triggerDate(repo.lastEventAt)}</Text>}
        </div>
        <Group gap="xs">
          {enrolled && <Anchor size="sm" component={Link} to={triggerRuleLink('repo', repo.repositoryId)}>Repo rule</Anchor>}
          <Button variant="subtle" size="xs" aria-expanded={expanded} onClick={() => setExpanded(!expanded)}>Decisions and explain</Button>
          {repo.source === 'configuration' ? <Text size="sm" c="dimmed">Read-only enrollment</Text> : (
            <Button variant="default" size="xs" disabled={!isLiveReview()} loading={enrollment.isPending}
              onClick={() => enrollment.mutate()}>{enrolled ? 'Unenroll' : 'Enroll'}</Button>
          )}
        </Group>
      </Group>
      {enrollment.error && <Alert mt="xs" color="red">{triggerError(enrollment.error)}</Alert>}
      {expanded && <RepoDetails repo={repo} />}
    </Paper>
  )
}

export function ReviewReposPage() {
  const [state, setState] = useState<'enrolled' | 'seen'>('enrolled')
  const repos = useTriggerQuery(['repos', state], () => reviewTriggerApi.repos(state))
  const ordered = [...(repos.data ?? [])].sort((a, b) => (state === 'seen' ?
    b.prEvents7d - a.prEvents7d || (Date.parse(b.lastEventAt ?? '') || 0) - (Date.parse(a.lastEventAt ?? '') || 0) : 0)
    || a.fullName.localeCompare(b.fullName))
  return (
    <Stack p="md">
      <ReviewRunsLink />
      <Group justify="space-between">
        <Title order={2}>Review repos</Title>
        <Group>
          <Anchor size="sm" component={Link} to={triggerRuleLink('instance', 'default')}>Instance rule</Anchor>
          {[...new Set(ordered.map((repo) => repo.owner))].map((owner) => (
            <Anchor key={owner} size="sm" component={Link} to={triggerRuleLink('org', owner)}>{owner} org rule</Anchor>
          ))}
        </Group>
      </Group>
      <Tabs value={state} onChange={(value) => { if (value === 'enrolled' || value === 'seen') setState(value) }}>
        <Tabs.List><Tabs.Tab value="enrolled">Enrolled</Tabs.Tab><Tabs.Tab value="seen">Seen</Tabs.Tab></Tabs.List>
        <Tabs.Panel value={state} pt="sm">
          <Stack gap="xs">
            {repos.isLoading && <Loader size="sm" />}
            {repos.error && <Alert color="red">{triggerError(repos.error)}</Alert>}
            {repos.data?.length === 0 && <Text c="dimmed">No {state} repositories.</Text>}
            {ordered.map((repo) => <RepoRow key={repo.repositoryId} repo={repo} enrolled={state === 'enrolled'} />)}
          </Stack>
        </Tabs.Panel>
      </Tabs>
    </Stack>
  )
}
