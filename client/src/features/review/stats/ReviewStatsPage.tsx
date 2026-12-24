import { Alert, Anchor, Badge, Card, Group, Loader, SegmentedControl, SimpleGrid, Stack, Text, Title } from '@mantine/core'
import { useQuery } from '@tanstack/react-query'
import type { ReactNode } from 'react'
import { Link, useParams, useSearchParams } from 'react-router'
import { getApiErrorMessage } from '../../../api/client'
import { reviewStatsApi, type ReviewStats, type StatsNumbers } from '../../../api/reviewStats'
import { PrRef } from '../../../shared/PrRef'
import { UserAvatar } from '../../../shared/people/UserAvatar'
import { useSuggestion } from '../../../shared/suggestions'
import { CodeHostStats } from './CodeHostStats'
import { ReplyReadingStats } from './ReplyReadingStats'
import { StatsTrend } from './StatsTrend'

/**
 * GitHub #298: a team's (`/reviews/stats/teams/:org/:team`) or a person's (`/reviews/stats/people/:login`) review stats over a period:
 * volume, speed, quality, cost, hot spots and people, each against the previous period of the same length. The period is in the URL
 * (`since`/`until`, as the digests link it, or `days`), so a digest's link opens the same numbers (GitHub #265).
 */
export function ReviewStatsPage() {
  const { org, team, login } = useParams()
  if (!team && !login) return <CodeHostStats />
  return <PeriodStats login={login} target={login ?? `${org}/${team}`} />
}

function PeriodStats({ login, target }: { login?: string; target: string }) {
  const [params, setParams] = useSearchParams()
  const since = params.get('since')
  const until = params.get('until')
  const days = Number(params.get('days') ?? '') || 7
  const kind = login ? 'personal' : 'team'
  const replies = useSuggestion('stats-replies-read')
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
          {login ? (
            <Anchor component={Link} to={`/people/${encodeURIComponent(login)}`} size="xs" data-testid="stats-profile-link">
              Profile
            </Anchor>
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
      {replies && kind === 'team' && query.data ? <ReplyReadingStats team={target} period={{ since, until, days }} /> : null}
    </Stack>
  )
}

function StatsBody({ stats }: { stats: ReviewStats }) {
  const { current: now, previous: before } = stats
  if (now.empty)
    return <Alert color="gray">Nothing happened in this period: no PR reviewed, no gate decided and none waiting.</Alert>

  const { volume, speed, quality, cost, hotspots, people, handled } = now
  const priorPrs = volume.pullRequests && before.volume.pullRequests ? before : null
  const priorQuality = quality.findings && before.quality.findings ? before.quality : null
  const priorTeam = handled?.team && same(handled.team, before.handled?.team) ? before.handled : null
  const botShare = volume.approved
    ? ` (${pct(volume.botApprovalShare)}${inline(volume.botApprovalShare, before.volume.approved ? before.volume.botApprovalShare : null, 'share')})`
    : ''
  const cap = cost.capUsd == null ? undefined : cost.capShare == null ? `${usd(cost.capUsd)} cap`
    : `${pct(cost.capShare)} of the ${usd(cost.capUsd)} cap${suffix(cost.capShare, before.cost.capShare, 'share')}`

  return (
    <Stack gap="md">
      {stats.truncated ? <Alert color="yellow">More runs than the report reads: the numbers cover the newest ones.</Alert> : null}
      {/* GitHub #298: the period's trend, one small chart per measure, with a table view. */}
      <StatsTrend points={stats.series ?? []} />
      <SimpleGrid cols={{ base: 1, md: 2 }}>
        <Section title="Volume">
          <Stat label="PRs reviewed" value={volume.pullRequests} before={before.volume.pullRequests} />
          <Stat label="Rounds" value={volume.rounds} before={before.volume.rounds} />
          <Stat label="Rounds per PR (median)" value={volume.roundsPerPrMedian} before={priorPrs?.volume.roundsPerPrMedian}
            note={`p90 ${volume.roundsPerPrP90}${suffix(volume.roundsPerPrP90, priorPrs?.volume.roundsPerPrP90)}`} />
          <Stat label="Approved" value={volume.approved} before={before.volume.approved}
            note={`${volume.approvedByBot} by the bot${suffix(volume.approvedByBot, before.volume.approvedByBot)}${botShare}, ` +
              `${volume.approvedByPeople} by people${suffix(volume.approvedByPeople, before.volume.approvedByPeople)}`} />
        </Section>
        <Section title="Speed">
          <Stat label="Open to first review (median)" unit="hours" value={speed.firstReviewHoursMedian} before={before.speed.firstReviewHoursMedian}
            note={`p90 ${hours(speed.firstReviewHoursP90)}${suffix(speed.firstReviewHoursP90, before.speed.firstReviewHoursP90, 'hours')}`} />
          <Stat label="First review to approval (median)" unit="hours" value={speed.approvalHoursMedian} before={before.speed.approvalHoursMedian}
            note={`p90 ${hours(speed.approvalHoursP90)}${suffix(speed.approvalHoursP90, before.speed.approvalHoursP90, 'hours')}`} />
          <Stat label="Human gates decided" value={speed.gatesDecided} before={before.speed.gatesDecided}
            note={`${hours(speed.gateWaitWorkingHoursMedian)} working median${suffix(speed.gateWaitWorkingHoursMedian, before.speed.gateWaitWorkingHoursMedian, 'hours')}`} />
          <Stat label={`Over the ${speed.slaWorkingHours}h SLA`} value={speed.slaBreaches} before={before.speed.slaBreaches} />
          <Stat label={`Waiting over ${speed.waitingHours} working hours at the end`} value={speed.waitingAtEnd} before={before.speed.waitingAtEnd} />
          {speed.waiting.map((w) => (
            <Group key={w.runId} gap="xs">
              <PrRef repo={w.repo} number={w.prNumber} url={w.url} runId={w.runId} />
              <Text size="xs">{w.title} · {w.gate} · {w.workingHours} working hours{suffix(w.workingHours,
                before.speed.waiting.find((b) => b.runId === w.runId && b.gate === w.gate)?.workingHours, 'hours')}</Text>
            </Group>
          ))}
        </Section>
        <Section title="Quality">
          <Stat label={stats.kind === 'team' ? 'Findings raised' : 'Findings received'} value={quality.findings} before={before.quality.findings}
            note={quality.bySeverity.map((c) => `${c.count} ${c.key}${suffix(c.count, before.quality.bySeverity.find((b) => b.key === c.key)?.count ?? 0)}`).join(', ')} />
          <Stat label="Fixed" value={quality.fixedShare} unit="share" before={priorQuality?.fixedShare}
            note={`${quality.fixed}${suffix(quality.fixed, before.quality.fixed)}`} />
          <Stat label="Deferred / dismissed / disputed" value={(['deferredShare', 'dismissedShare', 'disputedShare'] as const)
            .map((key) => pct(quality[key]) + suffix(quality[key], priorQuality?.[key], 'share')).join(' / ')} />
          <Stat label="Raised by people, missed by Antiphon" value={quality.missedByAntiphon} before={before.quality.missedByAntiphon} />
          <Stat label="Dropped by the verifier" value={quality.verifierDrops} before={before.quality.verifierDrops} />
        </Section>
        <Section title="Cost">
          <Stat label="Total" unit="usd" value={cost.costUsd} before={before.cost.costUsd} note={cap} />
          <Stat label="Per PR" unit="usd" value={cost.costPerPr} before={priorPrs?.cost.costPerPr} />
          <Stat label="Per round" unit="usd" value={cost.costPerRound} before={volume.rounds && before.volume.rounds ? before.cost.costPerRound : null} />
          {cost.topPrs.map((pr) => {
            const prior = before.cost.topPrs.find((b) => pr.prNumber == null ? pr.runId === b.runId : pr.prNumber === b.prNumber && same(pr.repo, b.repo))
            return (
              <Group key={pr.runId} gap="xs">
                <PrRef repo={pr.repo} number={pr.prNumber} url={pr.url} runId={pr.runId} />
                <Text size="xs">{usd(pr.costUsd)}{suffix(pr.costUsd, prior?.costUsd, 'usd')}</Text>
              </Group>
            )
          })}
          <Anchor component={Link} to="/reviews/costs" size="xs">Costs per author, team and repo</Anchor>
        </Section>
        {stats.kind === 'team' ? (
          <>
            <Section title="Hot spots">
              <List label="Repos with the most findings" items={hotspots.repos.map((r) =>
                `${r.key} (${r.count}${inline(r.count, before.hotspots.repos.find((b) => same(b.key, r.key))?.count)})`)} />
              <List label="Checks with the most findings" items={hotspots.checks.map((r) =>
                `${r.key} (${r.count}${inline(r.count, before.hotspots.checks.find((b) => b.key === r.key)?.count)})`)} />
              <List label="Often dismissed (tuning candidates)" items={hotspots.oftenDismissed.map((c) => {
                const prior = before.hotspots.oftenDismissed.find((b) => b.checkId === c.checkId)
                return `${c.checkId} (${c.dismissed}${suffix(c.dismissed, prior?.dismissed)} of ${c.findings}${suffix(c.findings, prior?.findings)})`
              })} />
              {/* GitHub #335: checks people's 👍/👎 reactions call noisy (precision = positive over both). */}
              <List label="Noisy by reactions" items={(hotspots.noisyByReactions ?? []).map((c) =>
                `${c.checkId} (${c.reactionsNegative ?? 0} of ${(c.reactionsPositive ?? 0) + (c.reactionsNegative ?? 0)} reactions negative, precision ${Math.round((c.reactionPrecision ?? 0) * 100)}%)`)} />
            </Section>
            <Section title="People">
              <People label="Top approvers" people={people.topApprovers.map((p) => ({
                login: p.login, note: `${p.count}${suffix(p.count, before.people.topApprovers.find((b) => same(b.login, p.login))?.count)}`,
              }))} />
              <People label="Gate pick-ups" people={people.gatePickUps.map((p) => {
                const prior = before.people.gatePickUps.find((b) => same(b.login, p.login))
                return { login: p.login, note: `${p.count}${suffix(p.count, prior?.count)}, ${hours(p.medianWorkingHours)} working median${suffix(p.medianWorkingHours, prior?.medianWorkingHours, 'hours')}` }
              })} />
              <People label="Most rounds per PR" people={people.manyRounds.map((p) => {
                const prior = before.people.manyRounds.find((b) => same(b.login, p.login))
                return { login: p.login, note: `${p.roundsPerPrMedian}${suffix(p.roundsPerPrMedian, prior?.roundsPerPrMedian)} over ${p.pullRequests} PRs${suffix(p.pullRequests, prior?.pullRequests)}` }
              })} />
            </Section>
          </>
        ) : handled ? (
          <Section title="Handled">
            <Stat label="Gates decided" value={handled.gates} before={before.handled?.gates}
              note={`${handled.approvals} approved${suffix(handled.approvals, before.handled?.approvals)}`} />
            <Stat label="Gate opening to decision (median)" unit="hours" value={handled.pickUpWorkingHoursMedian} before={before.handled?.pickUpWorkingHoursMedian} />
            {handled.team ? (
              <Stat label={`${handled.team} median rounds and cost per PR`}
                value={`${handled.teamRoundsPerPrMedian ?? '–'}${suffix(handled.teamRoundsPerPrMedian, priorTeam?.teamRoundsPerPrMedian)} / ` +
                  `${usd(handled.teamCostPerPrMedian)}${suffix(handled.teamCostPerPrMedian, priorTeam?.teamCostPerPrMedian, 'usd')}`}
                note={`yours ${volume.roundsPerPrMedian}${suffix(volume.roundsPerPrMedian, priorPrs?.volume.roundsPerPrMedian)} / ` +
                  `${usd(cost.costPerPr)}${suffix(cost.costPerPr, priorPrs?.cost.costPerPr, 'usd')}`} />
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

function Stat({ label, value, before, note, unit }: { label: string; value: number | string | null; before?: Measurement; note?: string; unit?: Unit }) {
  const change = typeof value === 'string' ? '' : delta(value, before, unit)
  const display = typeof value === 'string' ? value : value == null ? '–'
    : unit === 'usd' ? usd(value) : unit === 'share' ? pct(value) : unit === 'hours' ? hours(value) : value
  return (
    <Group gap="xs" data-testid={`stat-${label}`}>
      <Text size="sm" style={{ flex: '1 1 8rem' }}>{label}</Text>
      <Text size="sm" fw={600}>{display}</Text>
      {change ? <Badge size="xs" variant="light" color="gray" tt="none">{change}</Badge> : null}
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

type Measurement = number | null | undefined
type Unit = 'hours' | 'usd' | 'share'
const same = (a: string, b?: string | null) => a.toLowerCase() === b?.toLowerCase()
const usd = (value: Measurement) => value == null ? '–' : `$${value.toFixed(2)}`
const pct = (share: number) => `${Math.round(share * 100)}%`
const hours = (value: number | null | undefined) => (value == null ? '–' : `${value}h`)
const period = (n: StatsNumbers) => `${n.since.slice(0, 16).replace('T', ' ')} to ${n.until.slice(0, 16).replace('T', ' ')} UTC`

function delta(value: Measurement, before: Measurement, unit?: Unit) {
  if (value == null || before == null) return ''
  const difference = Math.abs(value - before)
  const amount = unit === 'usd' ? Math.round(difference * 100) / 100 : Math.round(difference * (unit === 'share' ? 1000 : 10)) / 10
  if (!amount) return ''
  const formatted = unit === 'usd' ? usd(amount) : unit === 'share' ? `${amount} pp` : unit === 'hours' ? hours(amount) : amount
  return (value > before ? '+' : '−') + formatted
}

function suffix(value: Measurement, before: Measurement, unit?: Unit) {
  const change = delta(value, before, unit)
  return change ? ` (${change})` : ''
}

function inline(value: Measurement, before: Measurement, unit?: Unit) {
  const change = delta(value, before, unit)
  return change ? `, ${change}` : ''
}
