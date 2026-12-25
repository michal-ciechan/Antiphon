import { Alert, Anchor, Button, Code, Group, Loader, NumberInput, Pagination, Paper, Stack, Table, Tabs, Text, TextInput, Title } from '@mantine/core'
import { useMutation, useQueryClient } from '@tanstack/react-query'
import { useState } from 'react'
import { Link } from 'react-router'
import { reviewTriggerApi, type TriggerExplanation, type TriggerPathBehavior, type TriggerRepository, type TriggerRuleSettings } from '../../../api/reviewEngine'
import { TriggerRepoFileDetails } from './TriggerRepoFileDetails'
import { TriggerOverridesTable } from './TriggerOverridesTable'
import { ReviewRunsLink } from './RunTriggerDetails'
import { teamRuleLink, triggerRuleLink } from './triggerRuleLinks'
import { decidingRule, isLiveReview, ruleOrigin, triggerDate, triggerError, triggerQueries, triggerValue, useTriggerQuery } from './useTriggerPolicy'
import { GuideLink } from '../../guides/GuideLink'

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
      {result && <TriggerExplanationDetails key={explain.submittedAt} result={result} />}
    </Stack>
  )
}

export function TriggerExplanationDetails({ result }: { result: TriggerExplanation }) {
  const userRule = result.contributions?.find((rule) => rule.origin.scope.toLowerCase() === 'user')
  const userFields = Object.keys(result.locks ?? {}).filter((field) =>
    result.provenance[field as keyof TriggerRuleSettings]?.scope.toLowerCase() === 'user')
  return (
    <Stack gap="xs">
      <Text size="sm"><strong>{result.result}</strong> · {result.reason}</Text>
      {result.enrollment && <Text size="sm">{result.enrollment}</Text>}
      {result.pendingRound && (
        <Text size="sm">
          Next round at {triggerDate(result.pendingRound.dueAt)} on {result.pendingRound.latestHead.slice(0, 7)} · held
          {' '}{result.pendingRound.debounceSeconds}s after the last push
          {result.pendingRound.maxDueAt ? ` · maximum wait ends ${triggerDate(result.pendingRound.maxDueAt)}` : ''}
        </Text>
      )}
      {!!result.approvalEvents?.length && (
        <Table.ScrollContainer minWidth={650}>
          <Table aria-label="Approval history" fz="sm">
            <Table.Caption>Approval history</Table.Caption>
            <Table.Thead><Table.Tr>{['Time', 'Event', 'Head', 'Result', 'Reason'].map((heading) => <Table.Th key={heading}>{heading}</Table.Th>)}</Table.Tr></Table.Thead>
            <Table.Tbody>{result.approvalEvents.map((entry) => (
              <Table.Tr key={entry.id}>
                <Table.Td>{triggerDate(entry.createdAt)}</Table.Td>
                <Table.Td>{entry.event}</Table.Td>
                <Table.Td><Code title={entry.headSha}>{entry.headSha.slice(0, 8)}</Code></Table.Td>
                <Table.Td>{entry.result}</Table.Td>
                <Table.Td>{entry.reason}</Table.Td>
              </Table.Tr>
            ))}</Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      )}
      {result.repoFile && <TriggerRepoFileDetails file={result.repoFile} />}
      {result.contributions?.filter((rule) => rule.settings.selector).map(({ origin, settings: { selector } }) => (
        <Text size="sm" key={`${origin.scope}:${origin.key}`}>
          Selector matched for {ruleOrigin(origin)} · {[
            selector?.topic ? `topic ${selector.topic}` : '',
            selector?.customProperty ? `${selector.customProperty.name} = ${selector.customProperty.value}` : '',
            selector?.layerTeam ? `layer team ${selector.layerTeam}` : '',
          ].filter(Boolean).join(' and ')}
        </Text>
      ))}
      <Table.ScrollContainer minWidth={650}>
        <Table fz="sm">
          <Table.Thead><Table.Tr>{['Field', 'Value', 'Scope', 'Source', 'Lock', 'Deciding file'].map((heading) => <Table.Th key={heading}>{heading}</Table.Th>)}</Table.Tr></Table.Thead>
          <Table.Tbody>{Object.entries(result.provenance).map(([field, origin]) => {
            const key = field as keyof TriggerRuleSettings
            const lock = result.locks?.[key]
            return (
              <Table.Tr key={field}>
                <Table.Td>{field}</Table.Td>
                <Table.Td>{triggerValue(result.effective[key])}</Table.Td>
                <Table.Td>{origin.scope} {origin.displayName ?? origin.key}</Table.Td>
                <Table.Td>{origin.source}</Table.Td>
                <Table.Td>{lock ? ruleOrigin(lock) : '—'}</Table.Td>
                <Table.Td>{result.decidingFiles?.[field as TriggerPathBehavior] ?? '—'}</Table.Td>
              </Table.Tr>
            )
          })}</Table.Tbody>
        </Table>
      </Table.ScrollContainer>
      <TriggerFileTable result={result} />
      {result.blocked?.map(({ field, lock, attempt }) => (
        <Text size="sm" key={JSON.stringify([field, lock, attempt])}>
          {field} · {attempt ? `Blocked ${ruleOrigin(attempt)}` : 'Skip requires a reason'} · Locked by {ruleOrigin(lock)}
        </Text>
      ))}
      {!!result.conflicts?.length && (
        <Stack gap={4}>
          <Title order={5}>Team rule conflicts</Title>
          {result.conflicts.map(({ field, firstTeam, secondTeam, winner }) => (
            <Text size="sm" key={JSON.stringify([field, firstTeam, secondTeam])}>
              {field} · {firstTeam} and {secondTeam} · Winner {winner}
            </Text>
          ))}
        </Stack>
      )}
      {!!result.overrides?.length && <TriggerOverridesTable overrides={result.overrides} />}
      {!!userFields.length && userRule?.settings.reason && (
        <Text size="sm">User override by {userRule.updatedBy ?? userRule.origin.key} · {userFields.join(', ')} · {userRule.settings.reason}</Text>
      )}
    </Stack>
  )
}

const FILES_PER_PAGE = 100

function TriggerFileTable({ result }: { result: TriggerExplanation }) {
  const [page, setPage] = useState(1)
  const files = result.files ?? []
  const totalPages = Math.ceil(files.length / FILES_PER_PAGE)
  const offset = (Math.min(page, totalPages || 1) - 1) * FILES_PER_PAGE
  if (!files.length && !result.filesCutShort) return null
  return (
    <Stack gap="xs">
      <Title order={5}>Per-file decisions</Title>
      {result.filesCutShort && <Alert color="yellow">The changed-file list was cut short before evaluation.</Alert>}
      {result.evaluatedPathCount != null && result.evaluatedPathCount > files.length && (
        <Text size="sm">Explain returned {files.length} of {result.evaluatedPathCount} evaluated paths.</Text>
      )}
      {!!files.length && (
        <Table.ScrollContainer minWidth={650}>
          <Table fz="sm" aria-label="Per-file decisions">
            <Table.Thead><Table.Tr>
              {['File', 'Owners and source', 'Matched entry', 'Start', 'Updates'].map((heading) => (
                <Table.Th key={heading}>{heading}</Table.Th>
              ))}
            </Table.Tr></Table.Thead>
            <Table.Tbody>{files.slice(offset, offset + FILES_PER_PAGE).map((row) => (
              <Table.Tr key={row.file}>
                <Table.Td>{row.file}</Table.Td>
                <Table.Td>{row.owners ? <>
                  {[...row.owners.teams, ...row.owners.users].join(', ') || 'No owners'}
                  {row.owners.primary && <Text size="xs">Primary: {row.owners.primary}</Text>}
                  <Text size="xs" c="dimmed">{row.owners.source}</Text>
                  {row.ownerRules?.map(({ rule, position }) => (
                    <Text size="xs" key={`${rule.scope}:${rule.key}`}>
                      Owner rule {ruleOrigin(rule)} · {position === 'first' ? 'first-listed owner' : 'any listed owner'}
                    </Text>
                  ))}
                </> : '—'}</Table.Td>
                <Table.Td>{row.matchedPathRuleIndex == null ? '—' : `Entry ${row.matchedPathRuleIndex + 1}`}
                  {row.pathRule && <Text size="xs" c="dimmed">{ruleOrigin(row.pathRule)}</Text>}
                  {row.ownerPosition && <Text size="xs" c="dimmed">
                    {row.ownerPosition === 'first' ? 'Matched the first-listed owner' : 'Matched any listed owner'}
                  </Text>}
                </Table.Td>
                <Table.Td>{triggerValue(row.start)}</Table.Td>
                <Table.Td>{triggerValue(row.updates)}</Table.Td>
              </Table.Tr>
            ))}</Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      )}
      {totalPages > 1 && <Pagination aria-label="Per-file decision pages" size="sm" total={totalPages}
        value={Math.min(page, totalPages)} onChange={setPage} />}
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
          {decision.decidingFile && <span> · File {decision.decidingFile}</span>}
          {decision.filesCutShort && <span> · Changed-file list cut short</span>}
        </Text>
      ))}
      <ExplainPr repo={repo.fullName} />
    </Stack>
  )
}

function LayerTeamEditor({ repo }: { repo: TriggerRepository }) {
  const client = useQueryClient()
  const [draft, setDraft] = useState<string | null>(null)
  const explicit = repo.layerTeamSource === 'explicit'
  const save = useMutation({
    mutationFn: (team: string | null) => reviewTriggerApi.setLayerTeam(repo.repositoryId, team),
    onSuccess: async () => {
      await client.invalidateQueries({ queryKey: triggerQueries })
      setDraft(null)
    },
  })
  return (
    <Stack gap="xs" mt="xs">
      <Text size="sm">
        Layer team{' '}
        {repo.layerTeam
          ? <Anchor component={Link} to={teamRuleLink(repo.layerTeam)}>{repo.layerTeam}</Anchor>
          : 'None'}
        {repo.layerTeamSource && ` · ${explicit ? 'Explicit' : repo.layerTeamSource}`}
      </Text>
      {draft === null ? (
        <Button w="fit-content" size="xs" variant="subtle" disabled={!isLiveReview()}
          onClick={() => setDraft(explicit ? repo.layerTeam ?? '' : '')}>Edit layer team</Button>
      ) : (
        <Group component="form" align="flex-end" onSubmit={(event) => {
          event.preventDefault()
          if (!save.isPending) save.mutate(draft.trim() || null)
        }}>
          <TextInput size="xs" label={`Layer team for ${repo.fullName}`} placeholder="org/team"
            description="Leave blank to use CODEOWNERS." value={draft} disabled={save.isPending}
            onChange={(event) => setDraft(event.currentTarget.value)} />
          <Button size="xs" type="submit" loading={save.isPending}>Save layer team</Button>
          <Button size="xs" variant="default" disabled={save.isPending}
            onClick={() => { setDraft(null); save.reset() }}>Cancel</Button>
        </Group>
      )}
      {save.error && <Alert color="red">{triggerError(save.error)}</Alert>}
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
              <Text size="sm">{repo.source}{repo.enrolledBy?.startsWith('selector:')
                ? ` · Enrolled by selector (${repo.enrolledBy.slice('selector:'.length)})`
                : repo.enrolledBy && ` · ${repo.enrolledBy}`}
                {repo.enrolledAt && ` · ${triggerDate(repo.enrolledAt)}`}</Text>
              <Text size="sm">Start {repo.start} · Updates {repo.updates}</Text>
            </>
          ) : <Text size="sm">{repo.prEvents7d} PR events in 7 days · Last event {triggerDate(repo.lastEventAt)}</Text>}
        </div>
        <Group gap="xs">
          {enrolled && <Anchor size="sm" component={Link} to={triggerRuleLink('repo', repo.repositoryId)}>Repo rule</Anchor>}
          {/* GitHub #274: what this repository's reviewers looked up beyond their packs */}
          <Anchor size="sm" component={Link} to={`/reviews/context-map?repo=${encodeURIComponent(repo.fullName)}`}>Context map</Anchor>
          <Button variant="subtle" size="xs" aria-expanded={expanded} onClick={() => setExpanded(!expanded)}>Decisions and explain</Button>
          {repo.source === 'configuration' ? <Text size="sm" c="dimmed">Read-only enrollment</Text> : (
            <Button variant="default" size="xs" disabled={!isLiveReview()} loading={enrollment.isPending}
              onClick={() => enrollment.mutate()}>{enrolled ? 'Unenroll' : 'Enroll'}</Button>
          )}
        </Group>
      </Group>
      {!!repo.metadata?.topics?.length && <Text size="sm">Topics · {repo.metadata.topics.join(', ')}</Text>}
      {Object.entries(repo.metadata?.customProperties ?? {}).map(([name, values]) => (
        <Text size="sm" key={name}>{name} · {values.join(', ')}</Text>
      ))}
      <LayerTeamEditor repo={repo} />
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
          <GuideLink id="add-a-repo" title="Add a repo" />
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
