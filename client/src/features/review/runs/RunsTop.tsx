import {
  ActionIcon, Anchor, Badge, Box, Button, Chip, Divider, Group, HoverCard, Loader, Menu, Paper, Popover, SegmentedControl, Select,
    Skeleton, Stack, Switch, Text,
  TextInput, Tooltip, UnstyledButton,
} from '@mantine/core'
import type { ReactNode } from 'react'
import { TbAdjustmentsHorizontal, TbDots, TbPlus, TbRefresh, TbSearch, TbSend } from 'react-icons/tb'
import { Link } from 'react-router'
import type { GateKind, ReviewKpisDto, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { FakeDataSwitch } from '../components/FakeApiBanner'
import { ModelBadge } from '../components/ReviewBadges'
import { fmtAgo, fmtCost } from '../reviewFormat'
import { GATE_KIND_META, RUN_STATUS_META } from '../reviewMeta'
import { isLiveReview } from '../triggers/useTriggerPolicy'
import { usePollNow, useReviewPolling, useReviewTriggers } from '../useReview'
import { useReviewUiStore } from '../useReviewUiStore'
import { PollingStrip } from './PollingStrip'
import { FINISHED_STATUSES, gateBreakdown, hasAllStatuses, IN_REVIEW_STATUSES, STATUS_ORDER, toggleStatuses } from './runFilters'
import classes from './RunsTop.module.css'
import { ActionMenu } from '../../../shared/ActionMenu'

export type RunsLayout = 'groups' | 'list' | 'board'

/** An optional dropdown inside Filters (the eval suite and variant, when there are any). */
export interface ExtraFilter {
  label: string
  placeholder: string
  data: string[]
  value: string | null
  onChange: (value: string | null) => void
}

/**
 * Everything above the runs list in three lines. The title line with what you do (new review, and the rest in one
 * menu); the numbers in one strip, the first three still filters; then search, saved filters, Filters and the layout.
 */
export function RunsTop({
  summary, kpis, kpiError, runs, counts, now, layout, onLayout, search, showFinished, onShowFinished, finished, repos, gate, onGate,
    extraFilters, evalLabel, chips,
  mayStats, onNew, onExtensions, onPublish,
}: {
  summary: string | null
  kpis: ReviewKpisDto | undefined
  kpiError: ReactNode
  runs: ReviewRunSummaryDto[]
  counts: Map<string, number>
  now: number
  layout: RunsLayout
  onLayout: (layout: RunsLayout) => void
  search: { busy: boolean; invalid: boolean }
  showFinished: boolean
  onShowFinished: (show: boolean) => void
  finished: number | undefined
  repos: string[]
  gate: GateKind | null
  onGate: (gate: GateKind | null) => void
  extraFilters: ExtraFilter[]
  /** The eval filter from a link, with its remove button. */
  evalLabel: ReactNode
  chips: ReactNode
  mayStats: boolean
  onNew: () => void
  onExtensions: () => void
  onPublish: () => void
}) {
  const filters = useReviewUiStore((s) => s.runsFilters)
  const patch = useReviewUiStore((s) => s.patchRunsFilters)
  const live = isLiveReview()
  const inFilters = filters.statuses.length + (filters.repo ? 1 : 0) + (gate ? 1 : 0) + (showFinished ? 1
    : 0) + extraFilters.filter((f) => f.value).length
  const statuses = showFinished ? STATUS_ORDER : STATUS_ORDER.filter((s) => !FINISHED_STATUSES.includes(s))
  return (
    <Stack gap={8} data-testid="review-runs-top">
      <Group justify="space-between" gap="xs">
        <Group gap={8} align="baseline">
          <Text fw={700} size="lg">Reviews</Text>
          {summary ? <Text size="xs" c="dimmed">{summary}</Text> : <Skeleton h={12} w={180} />}
        </Group>
        <Group gap={6}>
          <CodeHostState now={now} />
          <ActionMenu position="bottom-end" withinPortal>
            <Menu.Target>
              <Button size="xs" variant="default" px={8} aria-label="More"><TbDots size={14} /><Text span size="xs" fw={600} ml={6}
                visibleFrom="sm">More</Text></Button>
            </Menu.Target>
            <Menu.Dropdown>
              {live && (
                <>
                  <Menu.Label>Settings</Menu.Label>
                  <Menu.Item component={Link} to="/reviews/settings">My review settings</Menu.Item>
                  <Menu.Item component={Link} to="/reviews/repos">Repositories</Menu.Item>
                  <Menu.Item component={Link} to="/reviews/routing">Reviewer routing</Menu.Item>
                  <Menu.Item component={Link} to="/reviews/policy">Policy</Menu.Item>
                  <Menu.Item component={Link} to="/reviews/rule-changes">Rule changes</Menu.Item>
                  <Menu.Label>Reports</Menu.Label>
                  <Menu.Item component={Link} to="/reviews/costs">Costs</Menu.Item>
                  <Menu.Item component={Link} to="/reviews/evals">Evals</Menu.Item>
                  {mayStats && <Menu.Item component={Link} to="/reviews/stats/code-host">Code host calls</Menu.Item>}
                  <Menu.Divider />
                </>
              )}
              <Menu.Item leftSection={<TbSend size={14} />} onClick={onPublish}>Publish dry runs</Menu.Item>
              <Menu.Item onClick={onExtensions}>Extensions</Menu.Item>
              <FakeDataSwitch />
            </Menu.Dropdown>
          </ActionMenu>
          <Button size="xs" leftSection={<TbPlus size={14} />} onClick={onNew} data-testid="review-runs-new">New review</Button>
        </Group>
      </Group>

      {kpiError ?? <NumbersStrip kpis={kpis} runs={runs} />}

      <div className={classes.tools}>
        <TextInput size="xs" className={classes.search} placeholder="Search, or author:me label:bug" aria-label="Search runs"
          error={search.invalid}
          leftSection={search.busy ? <Loader size={10} /> : <TbSearch size={12} />} value={filters.q}
            onChange={(e) => patch({ q: e.currentTarget.value })} />
        <Popover position="bottom-start" shadow="md" width={320} withinPortal>
          <Popover.Target>
            <Button size="xs" variant={inFilters > 0 ? 'light' : 'default'} leftSection={<TbAdjustmentsHorizontal size={14} />}
              rightSection={inFilters > 0 ? <Badge size="xs" circle>{inFilters}</Badge> : undefined}>
              Filters
            </Button>
          </Popover.Target>
          <Popover.Dropdown>
            <Stack gap={8}>
              <Chip.Group multiple value={filters.statuses} onChange={(v) => patch({ statuses: v as typeof filters.statuses })}>
                <Group gap={4}>
                  {statuses.map((s) => (
                    <Chip key={s} value={s} size="xs" color={RUN_STATUS_META[s].color} variant="light">
                      {(s === 'AtGate' ? 'Needs a decision' : RUN_STATUS_META[s].label)} {counts.get(s) ?? 0}
                    </Chip>
                  ))}
                </Group>
              </Chip.Group>
              <Switch size="xs" checked={showFinished} onChange={(e) => onShowFinished(e.currentTarget.checked)}
                label={`Show finished${finished !== undefined ? ` (${finished})` : ''}`} data-testid="review-runs-show-finished" />
              <Divider />
              <Select size="xs" aria-label="Repository" placeholder="All repositories" clearable data={repos} value={filters.repo}
                onChange={(repo) => patch({ repo })}
                comboboxProps={{ withinPortal: false }} />
              <Select size="xs" aria-label="Decision" placeholder="Any decision" clearable comboboxProps={{ withinPortal: false }}
                data={(Object.keys(GATE_KIND_META) as GateKind[]).map((k) => ({ value: k, label: GATE_KIND_META[k].label.replace(/ gate$/,
                  '') }))}
                value={gate} onChange={(v) => onGate(v as GateKind | null)} data-testid="review-runs-gate-filter" />
              {extraFilters.map((f) => (
                <Select key={f.label} size="xs" aria-label={f.label} placeholder={f.placeholder} clearable data={f.data} value={f.value}
                  onChange={f.onChange}
                  comboboxProps={{ withinPortal: false }} />
              ))}
            </Stack>
          </Popover.Dropdown>
        </Popover>
        <Box className={classes.chips}>{chips}</Box>
        {evalLabel}
        <SegmentedControl size="xs" value={layout} onChange={(v) => onLayout(v as RunsLayout)} aria-label="Layout"
          data={[{ value: 'groups', label: 'Groups' }, { value: 'list', label: 'List' }, { value: 'board', label: 'Board' }]} />
      </div>
    </Stack>
  )
}

const Label = ({ children }: { children: ReactNode }) => (
  <Text span size="10px" c="dimmed" tt="uppercase" fw={600} style={{ letterSpacing: 0.4 }}>{children}</Text>
)

/** The five numbers and the models in use, one line high. What each number counts is in its tooltip. */
function NumbersStrip({ kpis, runs }: { kpis: ReviewKpisDto | undefined; runs: ReviewRunSummaryDto[] }) {
  const filters = useReviewUiStore((s) => s.runsFilters)
  const patch = useReviewUiStore((s) => s.patchRunsFilters)
  if (!kpis) return <Skeleton h={34} radius="md" />
  const gates = gateBreakdown(runs).map((g) => `${g.count} ${g.title.replace(/ gate$/i, '').toLowerCase()}`).join(', ')
  const deep = runs.filter((r) => r.round >= 3).length
  const max = Math.max(...kpis.modelUsage.map((u) => u.costUsd), 0.0001)
  const toggle = (label: string, value: ReactNode, tip: string, on: boolean, onClick: () => void, accent: string) => (
    <Tooltip label={`${tip} Click to ${on ? 'stop filtering' : 'filter'}.`} multiline maw={300}>
      <UnstyledButton className={classes.cell} aria-pressed={on} onClick={onClick}
        style={{ boxShadow: `inset 0 2px 0 var(--mantine-color-${accent}-6)`, background: on ? `var(--mantine-color-${accent}-light)`
          : undefined }}>
        <Label>{label}</Label>
        <Text span size="sm" fw={700}>{value}</Text>
      </UnstyledButton>
    </Tooltip>
  )
  return (
    <Paper withBorder radius="md" className={classes.strip}>
      {toggle('In review', kpis.inReview, 'Queued or running.', hasAllStatuses(filters, IN_REVIEW_STATUSES),
        () => patch({ statuses: toggleStatuses(filters, IN_REVIEW_STATUSES) }), 'active')}
      {toggle('Waiting for people', kpis.waitingOnHumans, gates ? `${gates}.` : 'Nothing waits for a person.', filters.humans,
        () => patch({ humans: !filters.humans }), 'pink')}
      {toggle('Rounds', kpis.averageRounds.toFixed(1),
        `The average over all reviews, finished ones too. ${deep} listed at round 3 or later.`, filters.deepRounds,
        () => patch({ deepRounds: !filters.deepRounds }), 'gray')}
      <Tooltip multiline maw={300}
        label="All reviews today, finished ones too: what the API billed, plus an estimate for subscription seats. Opens Costs.">
        <Anchor component={Link} to="/reviews/costs" underline="never" c="inherit" className={classes.cell}
          style={{ boxShadow: 'inset 0 2px 0 var(--mantine-color-cyan-6)' }}>
          <Label>Cost today</Label>
          <Text span size="sm" fw={700} ff="monospace">{fmtCost(kpis.costTodayUsd)}</Text>
        </Anchor>
      </Tooltip>
      <Tooltip label="Cost divided by the findings that were fixed or accepted, over all reviews." multiline maw={300}>
        <Box className={classes.cell} style={{ boxShadow: 'inset 0 2px 0 var(--mantine-color-success-6)' }}>
          <Label>Per finding</Label>
          <Text span size="sm" fw={700} ff="monospace">{kpis.costPerAcceptedFindingUsd === null ? '—'
            : fmtCost(kpis.costPerAcceptedFindingUsd)}</Text>
        </Box>
      </Tooltip>
      <Box className={classes.models} style={{ boxShadow: 'inset 0 2px 0 var(--mantine-color-grape-6)' }}>
        <Box px={4}><Label>Models</Label></Box>
        {kpis.modelUsage.length === 0 && <Text size="xs" c="dimmed">No calls yet</Text>}
        {kpis.modelUsage.slice(0, 6).map((u) => {
          const on = filters.models.includes(u.model)
          return (
            <Tooltip key={u.model}
              label={`${u.model}: ${u.calls} calls, ${u.transport === 'Http' ? '' : 'about '}${fmtCost(u.costUsd)}. ${on ? 'Stop filtering' : 'Filter'}.`}>
              <UnstyledButton className={classes.model} aria-pressed={on} style={{ background: on ? 'var(--mantine-color-grape-light)'
                : undefined }}
                onClick={() => patch({ models: on ? filters.models.filter((m) => m !== u.model) : [...filters.models, u.model] })}>
                <ModelBadge model={u.model} usage={u} />
                <Box w={28} h={5} bg="dark.5">
                  <Box h={5} w={`${Math.max(4, (u.costUsd / max) * 100)}%`} bg={u.transport === 'Http' ? 'cyan.6' : 'grape.6'} />
                </Box>
                <Text span size="xs" ff="monospace">{u.transport === 'Http' ? '' : '≈'}{fmtCost(u.costUsd)}</Text>
                <Text span size="xs" ff="monospace" c="dimmed">{u.calls}×</Text>
              </UnstyledButton>
            </Tooltip>
          )
        })}
      </Box>
    </Paper>
  )
}

/** When the code host was last checked, in a few words; the full line is on hover. A failed check or unhealthy events say so in colour. */
function CodeHostState({ now }: { now: number }) {
  const polling = useReviewPolling()
  const triggers = useReviewTriggers()
  const poll = usePollNow()
  const p = polling.data
  if (!p) return null
  const failed = p.lastPass?.repos.filter((r) => r.error).length ?? 0
  const events = triggers.data?.enabled && !triggers.data.healthy
  const bad = failed > 0 || !!events
  const text = failed > 0 ? `GitHub check failed for ${failed} of ${p.lastPass?.repos.length}`
    : events ? `GitHub events: ${triggers.data?.state}`
      : p.lastPass ? `GitHub checked ${fmtAgo(p.lastPass.finishedAt, now)}` : p.enabled ? 'GitHub not checked yet' : 'GitHub checks are off'
  return (
    <Group gap={2} wrap="nowrap">
      <HoverCard position="bottom-end" width={480} shadow="md" openDelay={200} withinPortal>
        <HoverCard.Target>
          <Group gap={6} wrap="nowrap" tabIndex={0} style={{ cursor: 'default' }}>
            <Box w={7} h={7} style={{ borderRadius: 4, flexShrink: 0 }} bg={bad ? 'danger.6' : p.enabled ? 'success.6' : 'gray.6'} />
            <Text size="xs" c={bad ? 'danger.4' : 'dimmed'}>{text}</Text>
          </Group>
        </HoverCard.Target>
        <HoverCard.Dropdown p={6}><PollingStrip now={now} /></HoverCard.Dropdown>
      </HoverCard>
      <Tooltip label="Check GitHub now">
        <ActionIcon size="sm" variant="subtle" color="gray" aria-label="Check GitHub now" loading={poll.isPending || p.running}
          disabled={p.repos.length === 0}
          onClick={() => poll.mutate()}>
          <TbRefresh size={14} />
        </ActionIcon>
      </Tooltip>
    </Group>
  )
}
