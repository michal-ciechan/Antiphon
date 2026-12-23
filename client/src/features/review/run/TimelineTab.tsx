import { Badge, Box, Group, Paper, ScrollArea, Stack, Text, Tooltip, UnstyledButton } from '@mantine/core'
import { useMemo, useState } from 'react'
import { useSuggestion } from '../../../shared/suggestions'
import type { NodeExecutionDto, ReviewGateDto, ReviewIterationTrigger, ReviewOpenGateDto, ReviewRunDetailDto } from '../../../api/reviewEngine'
import { ByoaRunActivity } from '../../byoa/ByoaRunActivity'
import { CostText } from '../components/CostText'
import { currentReviewApiMode } from '../reviewApi'
import { ModelBadge } from '../components/ReviewBadges'
import { SectionLabel } from '../components/SectionLabel'
import { NODE_STATUS_META, modelColor } from '../reviewMeta'
import { costSplit, fmtDuration, fmtTokens, shaRange, triggerLabel, type CostSplit } from '../reviewFormat'
import { iterationInfo, iterationsOf } from './workflow/overlay'
import { hostApprovalDecides } from './hostApproval'
import { ReviewDownloadMenu } from './download/ReviewDownloadMenu'

const LABEL_W = 150
const LANE_H = 18
const PARK_KINDS = new Set(['Wait', 'Gate'])

interface Track {
  iteration: number
  /** from `iterations[]`; null when the server sent no row for an iteration that has executions */
  round: number | null
  trigger: ReviewIterationTrigger | null
  baseSha: string | null
  headSha: string | null
  start: number
  bars: { exec: NodeExecutionDto; start: number; end: number; lane: number }[]
  parks: NodeExecutionDto[]
  /** steps that ran while the iteration was parked (e.g. record-drift) */
  during: NodeExecutionDto[]
  gates: ReviewGateDto[]
  cost: number
  split: CostSplit
  computeMin: number
  route: string | null
}

/** When an iteration started: its `iterations[]` row, or its earliest execution. */
function iterationStart(run: ReviewRunDetailDto, iteration: number, now: number): number {
  const info = iterationInfo(run, iteration)
  const execStarts = run.nodes.filter((n) => n.iteration === iteration && n.startedAt).map((n) => Date.parse(n.startedAt!))
  // never later than its first execution, so no bar starts before zero
  return Math.min(info ? Date.parse(info.startedAt) : now, ...execStarts)
}

/** One track per iteration, from the run's `iterations[]` (round, trigger, start, base..head). */
function buildTracks(run: ReviewRunDetailDto, now: number): Track[] {
  const iterations = iterationsOf(run)
  return iterations.map((iteration, i) => {
    const info = iterationInfo(run, iteration)
    const execs = run.nodes.filter((n) => n.iteration === iteration)
    const timed = execs.filter((e) => e.startedAt)
    const start = iterationStart(run, iteration, now)
    const next = iterations[i + 1]
    const nextStart = next === undefined ? Infinity : iterationStart(run, next, now)
    const parks = execs.filter((e) => PARK_KINDS.has(e.kind))
    const parkStart = Math.min(...parks.filter((p) => p.startedAt).map((p) => Date.parse(p.startedAt!)), Infinity)
    const duringPark = (e: NodeExecutionDto) => !PARK_KINDS.has(e.kind) && Date.parse(e.startedAt!) > parkStart
    let lane = 0
    const bars = timed
      .filter((e) => !PARK_KINDS.has(e.kind) && e.kind !== 'FanOut' && !duringPark(e))
      .map((e) => {
        const s = (Date.parse(e.startedAt!) - start) / 60_000
        const end = ((e.completedAt ? Date.parse(e.completedAt) : now) - start) / 60_000
        return { exec: e, start: s, end: Math.max(end, s + 0.02), lane: e.kind === 'Agent' ? ++lane : 0 }
      })
    const gates = run.gates.filter((g) => g.decidedAt && Date.parse(g.decidedAt) >= start && Date.parse(g.decidedAt) < nextStart)
    return {
      iteration,
      round: info?.round ?? null,
      trigger: info?.trigger ?? null,
      baseSha: info?.baseSha ?? null,
      headSha: info?.headSha ?? null,
      start,
      bars,
      parks,
      during: timed.filter(duringPark),
      gates,
      cost: execs.reduce((s, e) => s + e.costUsd, 0),
      split: costSplit(execs),
      computeMin: Math.max(0, ...bars.map((b) => b.end)),
      route: execs.find((e) => e.nodeId === 'route')?.summary ?? null,
    }
  })
}

function decider(g: ReviewGateDto): string {
  if (!g.decidedBy) return 'someone'
  const who = g.decidedBy === g.assigneeLogin && g.assigneeDisplayName ? g.assigneeDisplayName : `@${g.decidedBy}`
  // GitHub #133: a decision made through a BYOA key says so. GitHub #334: so does one an approval on GitHub made.
  if (hostApprovalDecides(g.hostApproval) && g.hostApproval?.login === g.decidedBy) return `${who} on GitHub`
  return g.decidedViaByoa ? `${who} via BYOA` : who
}

/** GitHub #90: a park on the run's open gate names the gate ("Merge gate"), not just its node id. */
function parkText(p: NodeExecutionDto, now: number, openGate: ReviewOpenGateDto | null | undefined): string {
  const how = p.status === 'Waiting' ? `parked ${fmtDuration(p.startedAt, null, now)} so far` : `parked ${fmtDuration(p.startedAt, p.completedAt, now)}`
  const on = p.kind === 'Gate' && p.status === 'Waiting' && openGate && openGate.nodeId === p.nodeId ? openGate.title : p.nodeId
  return `${how} on ${on}${p.summary ? ` → ${p.summary}` : ''}`
}

/**
 * Iterations and rounds from `iterations[]` (round, trigger, start, the base..head reviewed): compute
 * bars on one minute scale (parks compressed into pills), gate decisions, cost.
 */
export function TimelineTab({ run, now }: { run: ReviewRunDetailDto; now: number }) {
  const tracks = useMemo(() => buildTracks(run, now), [run, now])
  const [selected, setSelected] = useState<string | null>(null)
  // Waiting for approval (src/stories/suggestions): on a phone the ribbon scrolls on its own, not the whole page.
  const ownScroll = useSuggestion('run-tabs')
  const maxMin = Math.max(1, ...tracks.map((t) => t.computeMin))
  const scale = Math.min(140, 820 / maxMin)
  const ticks = [1, 2, 5, 10, 15, 30, 60, 120].find((m) => m * scale >= 44) ?? 240
  const sel = tracks.flatMap((t) => t.bars).find((b) => b.exec.id === selected)?.exec

  // GitHub #113: requests agents made on this run with BYOA keys (only against a real server).
  const byoaActivity = <ByoaRunActivity runId={run.id} enabled={currentReviewApiMode() === 'http'} />

  if (tracks.length === 0)
    return (
      <Stack gap="sm">
        <Text size="sm" c="dimmed">
          Nothing has run yet.
        </Text>
        {byoaActivity}
      </Stack>
    )

  return (
    <Stack gap="sm">
      {byoaActivity}
      <Paper withBorder radius="md" p="xs">
        <SectionLabel>Iterations ribbon</SectionLabel>
        <Group gap={0} wrap="nowrap" align="stretch" style={ownScroll ? { overflowX: 'auto' } : undefined}>
          {tracks.map((t, i) => {
            const last = i === tracks.length - 1
            return (
              <Group key={t.iteration} gap={0} wrap="nowrap" style={{ flex: t.parks.length ? 3 : 2 }} align="stretch">
                <Paper
                  p={6}
                  radius="sm"
                  data-testid={`review-iteration-${t.iteration}`}
                  style={{ flex: 1, border: `1px solid ${last ? '#3b7bf5' : 'var(--mantine-color-dark-4)'}`, background: last ? 'rgba(59,123,245,0.10)' : undefined }}
                >
                  <Group gap={6} wrap="wrap">
                    <Text size="xs" fw={700}>
                      it{t.iteration}
                      {t.round !== null && ` · R${t.round}`}
                    </Text>
                    <ReviewDownloadMenu runId={run.id} target={{ iteration: t.iteration }} label={`iteration ${t.iteration}`}
                      testId={`review-iteration-download-${t.iteration}`} />
                    {t.trigger && (
                      <Badge size="xs" variant="light" color={t.trigger === 'recheck' ? 'orange' : t.trigger === 'another-round' ? 'pink' : 'gray'} tt="none">
                        {triggerLabel(t.trigger)}
                      </Badge>
                    )}
                    <Text span size="xs" c="dimmed">
                      {new Date(t.start).toLocaleString(undefined, { weekday: 'short', hour: '2-digit', minute: '2-digit' })}
                    </Text>
                  </Group>
                  <Tooltip label={t.headSha ? `Reviewed ${t.baseSha ?? '?'}..${t.headSha}` : 'Intake has not pinned the SHAs yet'}>
                    <Text size="xs" ff="monospace" c="dimmed" w="fit-content">
                      {shaRange(t.baseSha, t.headSha)}
                    </Text>
                  </Tooltip>
                  <Text size="xs" c="dimmed">
                    {t.computeMin.toFixed(1)} min compute · {t.route ? `route: ${t.route}` : last && run.status === 'Running' ? 'running' : 'no route yet'}
                  </Text>
                  <CostText usd={t.cost} split={t.split} />
                </Paper>
                {t.parks.map((p) => (
                  <Box key={p.id} px={8} style={{ flex: 1, minWidth: 150 }}>
                    <Box mt={10} h={2} style={{ background: `repeating-linear-gradient(90deg, ${p.kind === 'Wait' ? '#ffa92e' : '#f06595'} 0 6px, transparent 6px 10px)` }} />
                    <Text size="10px" ta="center" c={p.kind === 'Wait' ? 'orange.4' : 'pink.4'} mt={2}>
                      {parkText(p, now, run.openGate)}
                    </Text>
                    {t.during.map((d) => (
                      <Text key={d.id} size="10px" ta="center" c="cyan.4">
                        ↳ {d.nodeId}: {d.summary}
                      </Text>
                    ))}
                    {t.gates.map((g) => (
                      <Text key={g.id} size="10px" ta="center" c="dimmed">
                        {decider(g)} → {g.decision === 'AnotherRound' ? 'another round' : g.decision?.toLowerCase()}
                        {g.steerPrompt ? ` · steer: "${g.steerPrompt}"` : ''}
                      </Text>
                    ))}
                  </Box>
                ))}
              </Group>
            )
          })}
        </Group>
        <Text size="xs" c="dimmed" mt={6}>
          Round {run.round} now · bot-only rounds {run.botOnlyRounds}. Each iteration shows its round, what started it, and the base..head it reviewed; a push or another round starts a new round, a recheck repeats the round on the same head.
        </Text>
      </Paper>

      <Paper withBorder radius="md" p="xs">
        <SectionLabel>Steps by iteration (minutes from the iteration start, one scale) · click a bar</SectionLabel>
        <ScrollArea type="auto">
          <Box pos="relative" h={16} miw={LABEL_W + maxMin * scale + 40}>
            {Array.from({ length: Math.floor(maxMin / ticks) + 1 }, (_, k) => k * ticks).map((m) => (
              <Text key={m} size="10px" c="dimmed" pos="absolute" left={LABEL_W + m * scale} top={0}>
                {m}m
              </Text>
            ))}
          </Box>
          {tracks.map((t) => {
            const lanes = Math.max(0, ...t.bars.map((b) => b.lane)) + 1
            return (
              <Box key={t.iteration} pos="relative" miw={LABEL_W + maxMin * scale + 40} h={lanes * LANE_H + 10} style={{ borderTop: '1px solid var(--mantine-color-dark-5)' }}>
                <Box pos="absolute" left={0} top={4} w={LABEL_W - 10}>
                  <Text size="xs" fw={700}>
                    it{t.iteration}
                    {t.round !== null && (
                      <Text span size="xs" c="dimmed" fw={400}>
                        {' '}
                        R{t.round}
                      </Text>
                    )}
                  </Text>
                  <CostText usd={t.cost} split={t.split} />
                </Box>
                {t.bars.map((b) => {
                  const e = b.exec
                  const w = Math.max(6, (b.end - b.start) * scale)
                  const color = e.model ? `var(--mantine-color-${modelColor(e.model)}-7)` : 'var(--mantine-color-gray-7)'
                  const label = e.itemKey ?? e.nodeId
                  return (
                    <Tooltip
                      key={e.id}
                      withArrow
                      multiline
                      w={300}
                      label={`${e.nodeId}${e.itemKey ? ` (${e.itemKey})` : ''} · ${NODE_STATUS_META[e.status].label} · ${fmtDuration(e.startedAt, e.completedAt, now)}${e.model ? ` · ${e.model}` : ''}${e.summary ? `\n${e.summary}` : ''}`}
                    >
                      <UnstyledButton
                        onClick={() => setSelected(e.id)}
                        pos="absolute"
                        left={LABEL_W + b.start * scale}
                        top={4 + b.lane * LANE_H}
                        w={w}
                        h={LANE_H - 3}
                        aria-label={`${e.nodeId} iteration ${t.iteration}`}
                        style={{
                          background: color,
                          borderRadius: 3,
                          outline: selected === e.id ? '2px solid white' : undefined,
                          borderRight: e.status === 'Running' ? '3px dashed #3b7bf5' : undefined,
                          animation: e.status === 'Running' ? 'reviewPulse 1.6s infinite' : undefined,
                          overflow: 'hidden',
                          paddingLeft: 4,
                          opacity: e.status === 'Failed' ? 1 : 0.95,
                          boxShadow: e.status === 'Failed' ? 'inset 0 0 0 2px var(--mantine-color-danger-6)' : undefined,
                        }}
                      >
                        {w > 46 && (
                          <Text size="10px" c="white" truncate fw={600}>
                            {label}
                            {e.status === 'Running' ? ' …' : ''}
                          </Text>
                        )}
                      </UnstyledButton>
                    </Tooltip>
                  )
                })}
              </Box>
            )
          })}
        </ScrollArea>
        <Text size="10px" c="dimmed" mt={4}>
          Bars are coloured by model (grey: code, no model). Parks on wait and gate steps hold no seat and are shown in the ribbon, not to scale.
        </Text>
      </Paper>

      {sel && (
        <Paper withBorder radius="md" p="xs">
          <Group gap="md" wrap="wrap">
            <Badge variant="light">{sel.nodeId}</Badge>
            <ReviewDownloadMenu runId={run.id} target={{ executions: [sel.id] }}
              label={`${sel.nodeId}${sel.itemKey ? ` · ${sel.itemKey}` : ''} iteration ${sel.iteration}`} testId="review-timeline-download" />
            <Text size="xs">
              it{sel.iteration} · {NODE_STATUS_META[sel.status].label} · {fmtDuration(sel.startedAt, sel.completedAt, now)}
            </Text>
            {sel.model && <ModelBadge model={sel.model} />}
            {sel.inputTokens > 0 && (
              <Text size="xs" ff="monospace" c="dimmed">
                {fmtTokens(sel.inputTokens)} in · {fmtTokens(sel.outputTokens)} out
              </Text>
            )}
            <CostText usd={sel.costUsd} split={costSplit([sel])} />
            <Text size="xs" c="dimmed">
              {sel.summary}
            </Text>
          </Group>
        </Paper>
      )}
    </Stack>
  )
}
