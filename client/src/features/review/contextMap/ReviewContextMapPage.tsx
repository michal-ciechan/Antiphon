import { Alert, Anchor, Badge, Button, Code, Group, Loader, SegmentedControl, Stack, Switch, Table, Text, TextInput, Title, Tooltip } from '@mantine/core'
import { PrRef } from '../../../shared/PrRef'
import { useMutation, useQuery, useQueryClient } from '@tanstack/react-query'
import { useState } from 'react'
import { Link, useSearchParams } from 'react-router'
import { getApiErrorMessage } from '../../../api/client'
import { reviewContextMapApi, type ContextMapItem, type ContextMapPinAction } from '../../../api/reviewContextMap'
import { PhoneTable } from '../../../shared/PhoneTable'

const KINDS = ['all', 'file', 'folder', 'pattern'] as const

const day = (iso: string | null) => (iso ? iso.slice(0, 10) : '')

function Evidence({ item }: { item: ContextMapItem }) {
  if (item.evidence.length === 0) return null
  return (
    <Tooltip
      withArrow
      multiline
      label={
        <Stack gap={0}>
          {item.evidence.map((e) => (
            <Text key={e.runId} size="xs">
              <PrRef repo={e.repo} number={e.prNumber} full dimmed={false} /> · {day(e.at)}
            </Text>
          ))}
        </Stack>
      }
    >
      <Anchor component={Link} to={`/reviews/${item.evidence[0].runId}?tab=lookups`} size="xs">
        {item.evidence.length} {item.evidence.length === 1 ? 'run' : 'runs'}
      </Anchor>
    </Tooltip>
  )
}

/**
 * GitHub #274: a repository's context-miss map: the files, folders and search patterns its reviewers looked up beyond their packs,
 * ranked by distinct pull requests weighted by age, with the runs behind each item. A pinned file is always a candidate of the context
 * plan's history; an excluded file or folder never is.
 */
export function ReviewContextMapPage() {
  const [params, setParams] = useSearchParams()
  const repo = params.get('repo') ?? ''
  const [draft, setDraft] = useState(repo)
  const [kind, setKind] = useState<(typeof KINDS)[number]>('all')
  const [repoWideOnly, setRepoWideOnly] = useState(false)
  const client = useQueryClient()
  const key = ['reviewContextMap', repo, kind] as const
  const map = useQuery({
    queryKey: key,
    queryFn: () => reviewContextMapApi.map(repo, kind === 'all' ? undefined : kind, 300),
    enabled: repo.includes('/'),
    retry: false,
  })
  const pin = useMutation({
    mutationFn: ({ item, action }: { item: ContextMapItem; action: ContextMapPinAction | null }) =>
      action ? reviewContextMapApi.pin(repo, item.kind, item.key, action) : reviewContextMapApi.unpin(repo, item.kind, item.key),
    onSuccess: () => client.invalidateQueries({ queryKey: ['reviewContextMap', repo] }),
  })
  const items = (map.data?.items ?? []).filter((i) => !repoWideOnly || i.repoWide || i.pin)
  return (
    <Stack p="md">
      <Anchor component={Link} to="/reviews/repos" size="sm">Review repos</Anchor>
      <Title order={2}>Context map</Title>
      <Text size="sm" c="dimmed">
        What reviewers of a repository looked up beyond their packs, ranked by distinct pull requests weighted by age. A pinned file is always
        a candidate of the context plan's history; an excluded file or folder never is.
      </Text>
      <Group align="end">
        <TextInput label="Repository" placeholder="owner/name" value={draft} onChange={(e) => setDraft(e.currentTarget.value)} w={320} />
        <Button size="sm" variant="default" onClick={() => setParams({ repo: draft.trim() })} disabled={!draft.includes('/')}>Show</Button>
        <SegmentedControl size="xs" data={[...KINDS]} value={kind} onChange={(v) => setKind(v as (typeof KINDS)[number])} />
        <Switch size="xs" label="Repo-wide only" checked={repoWideOnly} onChange={(e) => setRepoWideOnly(e.currentTarget.checked)} />
      </Group>
      {map.isLoading && <Loader size="sm" />}
      {map.error && <Alert color="red">{getApiErrorMessage(map.error, 'GET /api/review-context/map failed')}</Alert>}
      {pin.error && <Alert color="red">{getApiErrorMessage(pin.error, 'Could not change the pin')}</Alert>}
      {map.data && (
        <>
          <Text size="sm" data-testid="context-map-summary">
            {map.data.items.length} items from {map.data.repos.join(', ')} since {day(map.data.since)}; half-life {map.data.halfLifeDays} days;
            repo-wide from {map.data.minPullRequests} pull requests{map.data.truncated ? '; older evidence left out (MaxRows)' : ''}
          </Text>
          <PhoneTable phone={{ rows: ['fit', 'grow', { as: 'fit', order: 1, label: 'Score' }, { as: 'fit', order: 1, label: 'PRs' },
            { as: 'fit', order: 1, label: 'Outside pack' }, { as: 'fit', order: 1 }, { as: 'fit', order: 1, label: 'Groups' },
            { as: 'fit', order: 1, label: 'Seen' }, { as: 'grow', order: 2 }, { as: 'fit', order: 2 }] }}
            striped withTableBorder fz="xs" aria-label="Context map items">
            <Table.Thead>
              <Table.Tr>
                <Table.Th>Kind</Table.Th>
                <Table.Th>Item</Table.Th>
                <Table.Th>Score</Table.Th>
                <Table.Th>Pull requests</Table.Th>
                <Table.Th>Outside pack</Table.Th>
                <Table.Th>Held</Table.Th>
                <Table.Th>Groups</Table.Th>
                <Table.Th>Last seen</Table.Th>
                <Table.Th>Evidence</Table.Th>
                <Table.Th>Pin</Table.Th>
              </Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {items.map((i) => (
                <Table.Tr key={`${i.kind}|${i.key}`}>
                  <Table.Td>{i.kind}</Table.Td>
                  <Table.Td>
                    <Group gap={4}>
                      <Code>{i.key}</Code>
                      {i.repoWide && <Badge size="xs" variant="light">repo-wide</Badge>}
                      {i.pin && <Badge size="xs" color={i.pin === 'pin' ? 'blue' : 'gray'}>{i.pin === 'pin' ? 'pinned' : 'excluded'}</Badge>}
                      {!!i.prefetched && (
                        <Badge size="xs" variant="outline" color={i.prefetchUsed ? 'green' : 'gray'}>
                          prefetched {i.prefetched}, used {i.prefetchUsed ?? 0}
                        </Badge>
                      )}
                    </Group>
                  </Table.Td>
                  <Table.Td>{i.score.toFixed(2)}</Table.Td>
                  <Table.Td>{i.pullRequests}</Table.Td>
                  <Table.Td>{i.outsidePackRuns} of {i.runs}</Table.Td>
                  <Table.Td>{i.heldAndUsed ? `${Math.round(i.heldShare * 100)}%, held and used` : ''}</Table.Td>
                  <Table.Td>{i.groups.join(', ')}</Table.Td>
                  <Table.Td>{day(i.lastSeen)}</Table.Td>
                  <Table.Td><Evidence item={i} /></Table.Td>
                  <Table.Td>
                    <Group gap={4} wrap="nowrap">
                      {i.pin !== 'pin' && (
                        <Button size="compact-xs" variant="subtle" onClick={() => pin.mutate({ item: i, action: 'pin' })} aria-label={`Pin ${i.key}`}>Pin</Button>
                      )}
                      {i.pin !== 'exclude' && (
                        <Button size="compact-xs" variant="subtle" color="gray" onClick={() => pin.mutate({ item: i, action: 'exclude' })} aria-label={`Exclude ${i.key}`}>
                          Exclude
                        </Button>
                      )}
                      {i.pin && (
                        <Button size="compact-xs" variant="subtle" color="red" onClick={() => pin.mutate({ item: i, action: null })} aria-label={`Clear ${i.key}`}>Clear</Button>
                      )}
                    </Group>
                  </Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </PhoneTable>
        </>
      )}
    </Stack>
  )
}
