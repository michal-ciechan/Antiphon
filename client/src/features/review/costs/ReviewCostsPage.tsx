import { UserAvatar } from '../../../shared/people/UserAvatar'
import { Alert, Anchor, Badge, Button, Group, Loader, SegmentedControl, Stack, Switch, Table, Text, TextInput, Title, UnstyledButton } from '@mantine/core'
import { PrRef } from '../../../shared/PrRef'
import { prLabel } from '../../../shared/prLinks'
import { useQuery } from '@tanstack/react-query'
import { Fragment, useState } from 'react'
import { Link } from 'react-router'
import { getApiErrorMessage } from '../../../api/client'
import { reviewCostsApi, type CostFilter, type CostRow, type CostTeamBy, type CostView } from '../../../api/reviewCosts'
import { PhoneTable } from '../../../shared/PhoneTable'

const usd = (value: number) => `$${value.toFixed(value >= 10 ? 2 : 4)}`
const day = (iso: string) => iso.slice(0, 10)

type SortKey = 'key' | 'pullRequests' | 'rounds' | 'roundsPerPrMedian' | 'costUsd' | 'costPerPr' | 'costPerRound' | 'supersededCostUsd' | 'rapidFollowUps' | 'botOnlyRounds' | 'limitRounds'

const COLUMNS: { key: SortKey; label: string }[] = [
  { key: 'pullRequests', label: 'PRs' },
  { key: 'rounds', label: 'Rounds' },
  { key: 'roundsPerPrMedian', label: 'Rounds per PR' },
  { key: 'costUsd', label: 'Cost' },
  { key: 'costPerPr', label: 'Per PR' },
  { key: 'costPerRound', label: 'Per round' },
  { key: 'supersededCostUsd', label: 'Superseded' },
  { key: 'rapidFollowUps', label: 'Rapid pushes' },
  { key: 'botOnlyRounds', label: 'Bot-only' },
  { key: 'limitRounds', label: 'At limit' },
]

/** Rounds per pull request, oldest first, as a small line. */
export function RoundsSparkline({ values }: { values: number[] }) {
  if (values.length < 2) return null
  const max = Math.max(...values, 1)
  const points = values.map((v, i) => `${(i / (values.length - 1)) * 60},${16 - (v / max) * 14}`).join(' ')
  return (
    <svg width={62} height={18} role="img" aria-label={`Rounds per PR: ${values.join(', ')}`}>
      <polyline points={points} fill="none" stroke="currentColor" strokeWidth={1.5} />
    </svg>
  )
}

function RunRounds({ runId, teamBy }: { runId: string; teamBy: CostTeamBy }) {
  const detail = useQuery({ queryKey: ['reviewCostRun', runId, teamBy], queryFn: () => reviewCostsApi.run(runId, teamBy), retry: false })
  if (detail.isLoading) return <Loader size="xs" />
  if (detail.error) return <Alert color="red">{getApiErrorMessage(detail.error, 'Could not load the rounds.')}</Alert>
  const data = detail.data
  if (!data) return null
  return (
    <PhoneTable phone={{ scroll: 640 }} withTableBorder fz="xs"
      aria-label={`Rounds of ${prLabel(data.run.repo, data.run.prNumber, false)}`}>
      <Table.Thead>
        <Table.Tr>
          <Table.Th>Round</Table.Th><Table.Th>Trigger</Table.Th><Table.Th>Started</Table.Th><Table.Th>Since previous</Table.Th>
          <Table.Th>Cost</Table.Th><Table.Th>Raised</Table.Th><Table.Th>Fixed</Table.Th><Table.Th>Notes</Table.Th>
        </Table.Tr>
      </Table.Thead>
      <Table.Tbody>
        {data.rounds.map((r) => (
          <Table.Tr key={r.iteration}>
            <Table.Td>{r.iteration}</Table.Td>
            <Table.Td>{r.trigger} ({r.kind})</Table.Td>
            <Table.Td>{r.startedAt.slice(0, 16).replace('T', ' ')}</Table.Td>
            <Table.Td>{r.minutesSincePrevious == null ? '' : `${r.minutesSincePrevious} min`}</Table.Td>
            <Table.Td>
              {usd(r.costUsd)}
              {(r.supersededCostUsd ?? 0) > 0 && <Text span size="xs" c="orange"> ({usd(r.supersededCostUsd ?? 0)} superseded)</Text>}
            </Table.Td>
            <Table.Td>{r.findingsRaised}</Table.Td>
            <Table.Td>{r.findingsFixed}</Table.Td>
            <Table.Td>
              <Group gap={4}>
                {r.rapidFollowUp && <Badge size="xs" color="orange">rapid push</Badge>}
                {r.botOnly && <Badge size="xs" variant="light">bot-only</Badge>}
                {r.hitLimit && <Badge size="xs" color="red">bot-round limit</Badge>}
              </Group>
            </Table.Td>
          </Table.Tr>
        ))}
      </Table.Tbody>
      {data.otherCostUsd !== 0 && <Table.Caption>Cost outside every round: {usd(data.otherCostUsd)}</Table.Caption>}
    </PhoneTable>
  )
}

function RowRuns({ row, teamBy }: { row: CostRow; teamBy: CostTeamBy }) {
  const [open, setOpen] = useState<string | null>(null)
  return (
    <Stack gap={4} py={4}>
      {row.runs.map((run) => (
        <Stack key={run.runId} gap={2}>
          <Group gap="xs">
            <PrRef repo={run.repo} number={run.prNumber} url={run.url} runId={run.runId} full dimmed={false} />
            <Text size="xs">{run.title}</Text>
            <UserAvatar login={run.author} size="xs" />
            <Text size="xs" c="dimmed">{run.team} · {day(run.startedAt)} · {run.rounds} rounds · {usd(run.costUsd)}</Text>
            <Button size="compact-xs" variant="subtle" onClick={() => setOpen(open === run.runId ? null : run.runId)}>
              {open === run.runId ? 'Hide rounds' : 'Show rounds'}
            </Button>
          </Group>
          {open === run.runId && <RunRounds runId={run.runId} teamBy={teamBy} />}
        </Stack>
      ))}
    </Stack>
  )
}

/**
 * GitHub #276: review rounds and cost per PR author, team and repository over a window, with each pull request's rounds (trigger, cost,
 * findings raised and fixed, time since the previous round). Every run is in one row, so the rows add up to the total.
 */
export function ReviewCostsPage() {
  const [view, setView] = useState<CostView>('authors')
  const [days, setDays] = useState('30')
  const [bots, setBots] = useState(true)
  const [teamBy, setTeamBy] = useState<CostTeamBy>('author')
  const [repoDraft, setRepoDraft] = useState('')
  const [repo, setRepo] = useState('')
  const [sort, setSort] = useState<{ key: SortKey; desc: boolean }>({ key: 'costUsd', desc: true })
  const [expanded, setExpanded] = useState<string | null>(null)
  const filter: CostFilter = { days: Number(days), bots, teamBy, repo: repo || undefined }
  const report = useQuery({ queryKey: ['reviewCosts', view, filter], queryFn: () => reviewCostsApi.report(view, filter), retry: false })
  const rows = [...(report.data?.rows ?? [])].sort((a, b) => {
    const order = sort.key === 'key' ? a.key.localeCompare(b.key) : (a[sort.key] ?? 0) - (b[sort.key] ?? 0)
    return sort.desc ? -order : order
  })
  const header = (key: SortKey, label: string) => (
    <Table.Th key={key}>
      <UnstyledButton onClick={() => setSort({ key, desc: sort.key === key ? !sort.desc : key !== 'key' })} fz="sm" fw={600}>
        {label}{sort.key === key ? (sort.desc ? ' ↓' : ' ↑') : ''}
      </UnstyledButton>
    </Table.Th>
  )
  const total = report.data?.total
  return (
    <Stack p="md">
      <Anchor component={Link} to="/reviews" size="sm">Reviews</Anchor>
      <Title order={2}>Review costs</Title>
      <Text size="sm" c="dimmed">
        Review rounds and cost per PR author, team and repository for the runs started in the window. Many rounds per PR, rapid pushes and
        bot-only rounds point at PRs opened in rough shape and followed by many small pushes.
      </Text>
      <Group align="end">
        <SegmentedControl value={view} onChange={(v) => { setView(v as CostView); setExpanded(null) }}
          data={[{ value: 'authors', label: 'Authors' }, { value: 'teams', label: 'Teams' }, { value: 'repos', label: 'Repos' }]} />
        <SegmentedControl value={days} onChange={setDays} aria-label="Window"
          data={[{ value: '7', label: '7 days' }, { value: '30', label: '30 days' }, { value: '90', label: '90 days' }]} />
        <SegmentedControl value={teamBy} onChange={(v) => setTeamBy(v as CostTeamBy)} aria-label="Team by"
          data={[{ value: 'author', label: "Author's team" }, { value: 'owner', label: 'Code-owner team' }]} />
        <Switch label="Include bots" checked={bots} onChange={(e) => setBots(e.currentTarget.checked)} />
        <TextInput label="Repository" placeholder="owner/name" value={repoDraft} onChange={(e) => setRepoDraft(e.currentTarget.value)} w={220}
          onKeyDown={(e) => { if (e.key === 'Enter') setRepo(repoDraft.trim()) }} />
        <Button size="sm" variant="default" onClick={() => setRepo(repoDraft.trim())}>Filter</Button>
        <Anchor href={reviewCostsApi.csvUrl(view, filter)} size="sm">Export CSV</Anchor>
      </Group>
      {report.isLoading && <Loader size="sm" />}
      {report.error && <Alert color="red">{getApiErrorMessage(report.error, 'Could not load the review costs.')}</Alert>}
      {report.data?.truncated && <Alert color="yellow">Only the newest runs of the window are counted; narrow the window or repository.</Alert>}
      {total && (
        <Text size="sm" data-testid="review-costs-total">
          {total.pullRequests} PRs, {total.rounds} rounds, {usd(total.costUsd)} ({usd(total.costPerPr)} per PR, {usd(total.costPerRound)} per round);
          {' '}{total.rapidFollowUps} rapid pushes, {total.botOnlyRounds} bot-only rounds, {total.limitRounds} at the bot-round limit
          {(total.supersededCostUsd ?? 0) > 0 && `; ${usd(total.supersededCostUsd ?? 0)} spent on superseded rounds`}
        </Text>
      )}
      {report.data && (
        <PhoneTable phone={{ scroll: 1200 }} striped highlightOnHover aria-label="Review costs">
          <Table.Thead>
            <Table.Tr>
              {header('key', view === 'authors' ? 'Author' : view === 'teams' ? 'Team' : 'Repository')}
              {COLUMNS.map((c) => header(c.key, c.label))}
              <Table.Th>Push / command / other</Table.Th>
              <Table.Th>Findings raised / fixed per round</Table.Th>
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {rows.map((row) => (
              <Fragment key={row.key}>
                <Table.Tr>
                  <Table.Td>
                    <Group gap={4} wrap="nowrap">
                      <UnstyledButton onClick={() => setExpanded(expanded === row.key ? null : row.key)} fz="sm" aria-expanded={expanded === row.key}
                        aria-label={row.key}>
                        {view === 'authors' ? <UserAvatar login={row.key} size="xs" withName link={false} /> : row.key}
                      </UnstyledButton>
                      {row.bot && <Badge size="xs" variant="outline">bot</Badge>}
                    </Group>
                  </Table.Td>
                  <Table.Td>{row.pullRequests}</Table.Td>
                  <Table.Td>{row.rounds}</Table.Td>
                  <Table.Td>
                    <Group gap={6} wrap="nowrap">
                      <Text size="sm">{row.roundsPerPrMedian} · max {row.roundsPerPrMax}</Text>
                      <RoundsSparkline values={row.roundsPerPr} />
                    </Group>
                  </Table.Td>
                  <Table.Td>{usd(row.costUsd)}</Table.Td>
                  <Table.Td>{usd(row.costPerPr)}</Table.Td>
                  <Table.Td>{usd(row.costPerRound)}</Table.Td>
                  <Table.Td>{usd(row.supersededCostUsd ?? 0)}</Table.Td>
                  <Table.Td>{row.rapidFollowUps}</Table.Td>
                  <Table.Td>{row.botOnlyRounds}</Table.Td>
                  <Table.Td>{row.limitRounds}</Table.Td>
                  <Table.Td>{row.pushRounds} / {row.commandRounds} / {row.otherRounds}</Table.Td>
                  <Table.Td>{row.findingsRaisedPerRound} / {row.findingsFixedPerRound}</Table.Td>
                </Table.Tr>
                {expanded === row.key && (
                  <Table.Tr>
                    <Table.Td colSpan={COLUMNS.length + 3}><RowRuns row={row} teamBy={teamBy} /></Table.Td>
                  </Table.Tr>
                )}
              </Fragment>
            ))}
          </Table.Tbody>
        </PhoneTable>
      )}
    </Stack>
  )
}
