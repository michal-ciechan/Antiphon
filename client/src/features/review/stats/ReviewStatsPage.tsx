import { Alert, Anchor, Badge, Card, Group, Loader, SegmentedControl, SimpleGrid, Stack, Text, Title } from '@mantine/core'
import { useQuery } from '@tanstack/react-query'
import type { ReactNode } from 'react'
import { Link, useParams, useSearchParams } from 'react-router'
import { getApiErrorMessage } from '../../../api/client'
import { reviewStatsApi, type ReviewStats, type StatsNumbers } from '../../../api/reviewStats'
import { PrRef } from '../../../shared/PrRef'
import { UserAvatar } from '../../../shared/people/UserAvatar'

/**
 * GitHub #298: a team's (`/reviews/stats/teams/:org/:team`) or a person's (`/reviews/stats/people/:login`) review stats over a period:
 * volume, speed, quality, cost, hot spots and people, each against the previous period of the same length. The period is in the URL
 * (`since`/`until`, as the digests link it, or `days`), so a digest's link opens the same numbers (GitHub #265).
 */
export function ReviewStatsPage() {
  const { org, team, login } = useParams()
  const [params, setParams] = useSearchParams()
  const since = params.get('since')
  const until = params.get('until')
  const days = Number(params.get('days') ?? '') || 7
  const target = login ?? `${org}/${team}`
  const kind = login ? 'personal' : 'team'
  const query = useQuery({
    queryKey: ['reviewStats', kind, target, since, until, days],
    queryFn: () => (login ? reviewStatsApi.person(login, { since, until, days }) : reviewStatsApi.team(target, { since, until, days })),
    retry: false,
  })
  const choose = (value: string) => setParams(value === 'custom' ? params : { days: value }, { replace: true })

  return (
    <Stack gap="md" p="md">
      <Group justify="space-between" align="flex-end" wrap="wrap">
        <Stack gap={2}>
          <Title order={2}>Review stats: {login ? <UserAvatar login={login} withName /> : target}</Title>
          {query.data ? (
            <Text size="sm" c="dimmed" data-testid="stats-period">
              {period(query.data.current)}, against {period(query.data.previous)}
            </Text>
          ) : null}
        </Stack>
        <SegmentedControl
          aria-label="Period"
          value={since ? 'custom' : String(days)}
          onChange={choose}
          data={[
            { value: '1', label: 'Day' },
            { value: '7', label: 'Week' },
            { value: '30', label: '30 days' },
            ...(since ? [{ value: 'custom', label: 'From the link' }] : []),
          ]}
        />
      </Group>
      {query.isLoading ? <Loader /> : null}
      {query.error ? <Alert color="red">{getApiErrorMessage(query.error, 'Could not load the review stats.')}</Alert> : null}
      {query.data ? <StatsBody stats={query.data} /> : null}
    </Stack>
  )
}

function StatsBody({ stats }: { stats: ReviewStats }) {
  const { current: now, previous: before } = stats
  if (now.empty)
    return <Alert color="gray">Nothing happened in this period: no PR reviewed, no gate decided and none waiting.</Alert>
  return (
    <Stack gap="md">
      {stats.truncated ? <Alert color="yellow">More runs than the report reads: the numbers cover the newest ones.</Alert> : null}
      <SimpleGrid cols={{ base: 1, md: 2 }}>
        <Section title="Volume">
          <Stat label="PRs reviewed" value={now.volume.pullRequests} before={before.volume.pullRequests} />
          <Stat label="Rounds" value={now.volume.rounds} before={before.volume.rounds} />
          <Stat label="Rounds per PR (median)" value={now.volume.roundsPerPrMedian} before={before.volume.roundsPerPrMedian} note={`p90 ${now.volume.roundsPerPrP90}`} />
          <Stat label="Approved" value={now.volume.approved} before={before.volume.approved}
            note={`${now.volume.approvedByBot} by the bot (${pct(now.volume.botApprovalShare)}), ${now.volume.approvedByPeople} by people`} />
        </Section>
        <Section title="Speed">
          <Stat label="Open to first review (median)" value={hours(now.speed.firstReviewHoursMedian)} before={hours(before.speed.firstReviewHoursMedian)}
            note={`p90 ${hours(now.speed.firstReviewHoursP90)}`} />
          <Stat label="First review to approval (median)" value={hours(now.speed.approvalHoursMedian)} before={hours(before.speed.approvalHoursMedian)}
            note={`p90 ${hours(now.speed.approvalHoursP90)}`} />
          <Stat label="Human gates decided" value={now.speed.gatesDecided} before={before.speed.gatesDecided}
            note={`${hours(now.speed.gateWaitWorkingHoursMedian)} working median`} />
          <Stat label={`Over the ${now.speed.slaWorkingHours}h SLA`} value={now.speed.slaBreaches} before={before.speed.slaBreaches} />
          <Stat label={`Waiting over ${now.speed.waitingHours} working hours at the end`} value={now.speed.waitingAtEnd} before={before.speed.waitingAtEnd} />
          {now.speed.waiting.map((w) => (
            <Group key={w.runId} gap="xs">
              <PrRef repo={w.repo} number={w.prNumber} url={w.url} runId={w.runId} />
              <Text size="xs">{w.title} · {w.gate} · {w.workingHours} working hours</Text>
            </Group>
          ))}
        </Section>
        <Section title="Quality">
          <Stat label={stats.kind === 'team' ? 'Findings raised' : 'Findings received'} value={now.quality.findings} before={before.quality.findings}
            note={now.quality.bySeverity.map((c) => `${c.count} ${c.key}`).join(', ')} />
          <Stat label="Fixed" value={pct(now.quality.fixedShare)} before={pct(before.quality.fixedShare)} note={`${now.quality.fixed}`} />
          <Stat label="Deferred / dismissed / disputed" value={`${pct(now.quality.deferredShare)} / ${pct(now.quality.dismissedShare)} / ${pct(now.quality.disputedShare)}`} />
          <Stat label="Raised by people, missed by Antiphon" value={now.quality.missedByAntiphon} before={before.quality.missedByAntiphon} />
          <Stat label="Dropped by the verifier" value={now.quality.verifierDrops} before={before.quality.verifierDrops} />
        </Section>
        <Section title="Cost">
          <Stat label="Total" value={usd(now.cost.costUsd)} before={usd(before.cost.costUsd)}
            note={now.cost.capUsd != null && now.cost.capShare != null ? `${pct(now.cost.capShare)} of the ${usd(now.cost.capUsd)} cap` : undefined} />
          <Stat label="Per PR" value={usd(now.cost.costPerPr)} before={usd(before.cost.costPerPr)} />
          <Stat label="Per round" value={usd(now.cost.costPerRound)} before={usd(before.cost.costPerRound)} />
          {now.cost.topPrs.map((pr) => (
            <Group key={pr.runId} gap="xs">
              <PrRef repo={pr.repo} number={pr.prNumber} url={pr.url} runId={pr.runId} />
              <Text size="xs">{usd(pr.costUsd)}</Text>
            </Group>
          ))}
          <Anchor component={Link} to="/reviews/costs" size="xs">Costs per author, team and repo</Anchor>
        </Section>
        {stats.kind === 'team' ? (
          <>
            <Section title="Hot spots">
              <List label="Repos with the most findings" items={now.hotspots.repos.map((r) => `${r.key} (${r.count})`)} />
              <List label="Checks with the most findings" items={now.hotspots.checks.map((r) => `${r.key} (${r.count})`)} />
              <List label="Often dismissed (tuning candidates)" items={now.hotspots.oftenDismissed.map((c) => `${c.checkId} (${c.dismissed} of ${c.findings})`)} />
            </Section>
            <Section title="People">
              <People label="Top approvers" people={now.people.topApprovers.map((p) => ({ login: p.login, note: `${p.count}` }))} />
              <People label="Gate pick-ups" people={now.people.gatePickUps.map((p) => ({ login: p.login, note: `${p.count}, ${hours(p.medianWorkingHours)} working median` }))} />
              <People label="Most rounds per PR" people={now.people.manyRounds.map((p) => ({ login: p.login, note: `${p.roundsPerPrMedian} over ${p.pullRequests} PRs` }))} />
            </Section>
          </>
        ) : now.handled ? (
          <Section title="Handled">
            <Stat label="Gates decided" value={now.handled.gates} before={before.handled?.gates ?? 0} note={`${now.handled.approvals} approved`} />
            <Stat label="Gate opening to decision (median)" value={hours(now.handled.pickUpWorkingHoursMedian)} />
            {now.handled.team ? (
              <Stat label={`${now.handled.team} median rounds and cost per PR`}
                value={`${now.handled.teamRoundsPerPrMedian ?? '–'} / ${usd(now.handled.teamCostPerPrMedian ?? 0)}`}
                note={`yours ${now.volume.roundsPerPrMedian} / ${usd(now.cost.costPerPr)}`} />
            ) : null}
          </Section>
        ) : null}
      </SimpleGrid>
    </Stack>
  )
}

function Section({ title, children }: { title: string; children: ReactNode }) {
  return (
    <Card withBorder padding="sm" aria-label={title} component="section">
      <Title order={4} mb="xs">{title}</Title>
      <Stack gap={4}>{children}</Stack>
    </Card>
  )
}

function Stat({ label, value, before, note }: { label: string; value: number | string; before?: number | string; note?: string }) {
  const change = typeof value === 'number' && typeof before === 'number' ? value - before : null
  return (
    <Group gap="xs" wrap="nowrap" data-testid={`stat-${label}`}>
      <Text size="sm" style={{ flex: 1 }}>{label}</Text>
      <Text size="sm" fw={600}>{value}</Text>
      {change != null && change !== 0 ? (
        <Badge size="xs" variant="light" color="gray">{change > 0 ? '+' : '−'}{Math.abs(Math.round(change * 10) / 10)}</Badge>
      ) : before != null && typeof before === 'string' && before !== value ? (
        <Text size="xs" c="dimmed">was {before}</Text>
      ) : null}
      {note ? <Text size="xs" c="dimmed">{note}</Text> : null}
    </Group>
  )
}

function List({ label, items }: { label: string; items: string[] }) {
  return (
    <Text size="sm">
      {label}: {items.length > 0 ? items.join(', ') : 'none'}
    </Text>
  )
}

function People({ label, people }: { label: string; people: { login: string; note: string }[] }) {
  return (
    <Group gap="xs">
      <Text size="sm">{label}:</Text>
      {people.length === 0 ? <Text size="sm">none</Text> : null}
      {people.map((p) => (
        <UserAvatar key={p.login} login={p.login} note={p.note} withName />
      ))}
    </Group>
  )
}

const usd = (value: number) => `$${value.toFixed(2)}`
const pct = (share: number) => `${Math.round(share * 100)}%`
const hours = (value: number | null | undefined) => (value == null ? '–' : `${value}h`)
const period = (n: StatsNumbers) => `${n.since.slice(0, 16).replace('T', ' ')} to ${n.until.slice(0, 16).replace('T', ' ')} UTC`
