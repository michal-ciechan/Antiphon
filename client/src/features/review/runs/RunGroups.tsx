import { ActionIcon, Anchor, Badge, Box, Button, Checkbox, Group, Paper, Text, Tooltip, UnstyledButton } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useMemo, useState, type ReactNode } from 'react'
import { TbArrowsShuffle, TbBellRinging, TbChevronDown, TbChevronRight, TbEyeOff, TbRobot } from 'react-icons/tb'
import { Link, useSearchParams } from 'react-router'
import type { GateKind, QueueItemDto, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { UserAvatar } from '../../../shared/people/UserAvatar'
import { CostText } from '../components/CostText'
import { OwnerChips } from '../components/OwnerChips'
import { GateKindBadge, RunStatusBadge } from '../components/ReviewBadges'
import { RunHealthBadge } from '../components/RunHealthBadge'
import { IgnoreBackBadge, IgnoreButton, IgnoresChip } from '../components/RunIgnore'
import { RunPrRef } from '../components/RunPrRef'
import { NotMeButton } from '../queue/NotMeButton'
import { COLLAPSED_PARAM } from '../queue/queueSections'
import { fmtAgo, personLabel, runCostSplit, slaTooltip } from '../reviewFormat'
import { displayedRunStatus } from '../reviewMeta'
import { useAssignGate, useIgnoreKey, useIgnoreRun, useNudgeGate, usePassGate, useReviewQueue } from '../useReview'
import { RunAuthor } from './RunAuthor'
import classes from './RunGroups.module.css'
import {
  fixAction, groupRuns, LATE_MINUTES, readGroupPrefs, RUN_GROUPS, storeGroupPrefs, waitingSince, waitOf, whyText,
  type GroupPrefs, type RunGroupKey, type WaitTone,
} from './runGroupModel'
import { claimedBy, evalGroups, type RunSectionsViewer } from './runSectionModel'

const NEEDS: Partial<Record<GateKind, string>> = { ReviewGate: 'Needs a review', ApprovalGate: 'Needs approval',
  DisputedFindings: 'Needs a ruling' }
const TONE: Record<WaitTone, string> = { late: 'danger', soon: 'warning', ok: 'gray', none: 'gray' }

/** A section somebody set up (`Review:Policy:QueueSections` or their own), shown as a group while saved filters do not replace it. */
export interface CustomGroup {
  key: string
  title: string
  query: string
  runs: ReviewRunSummaryDto[]
}

interface Shown {
  key: string
  title: string
  hint: string
  color: string
  closed: boolean
  runs: ReviewRunSummaryDto[]
  group: RunGroupKey | null
}

/**
 * Suggestion `runs-groups`: the runs list as one table, grouped by whose move it is and by whether somebody has taken it. Two lines per
 * pull request; who has it and how long it has waited are one cell; the longest wait comes first.
 */
export function RunGroups({ runs, custom, viewer, now }: {
  runs: ReviewRunSummaryDto[]
  custom: CustomGroup[]
  viewer: RunSectionsViewer
  now: number
}) {
  const { login } = viewer
  // The working-time ages are on the queue's items, not on the runs.
  const queue = useReviewQueue('All', login)
  const items = useMemo(() => new Map((queue.data?.items ?? []).map((i) => [i.gate.id, i])), [queue.data])
  const [params] = useSearchParams()
  const [prefs, setPrefs] = useState<GroupPrefs>(() => readGroupPrefs(login))
  const [picked, setPicked] = useState<Set<string>>(new Set())
  const ignore = useIgnoreRun(login)
  const save = (next: GroupPrefs) => {
    setPrefs(next)
    storeGroupPrefs(login, next)
  }

  const ignored = [...new Map([...custom.flatMap((c) => c.runs), ...runs].filter((run) => run.ignoredByMe).map((run) => [run.id,
    run])).values()]
  const grouped = useMemo(() => groupRuns(runs.filter((run) => !run.ignoredByMe), viewer), [runs, viewer])
  const all: Shown[] = [
    ...custom.map((c): Shown => ({ key: c.key, title: c.title, hint: c.query, color: 'blue', closed: false,
      runs: c.runs.filter((r) => !r.ignoredByMe), group: null })),
    ...RUN_GROUPS.map((g): Shown => ({ ...g, closed: !!g.closed, runs: grouped[g.key], group: g.key })),
    { key: 'ignored', title: 'Ignored by you', hint: 'only you do not see these', color: 'gray', closed: true, runs: ignored, group: null },
  ].filter((g) => g.runs.length > 0)
  const shown = all.filter((g) => !prefs.hidden.includes(g.key))
  const hidden = all.filter((g) => prefs.hidden.includes(g.key))
  const allOpen = params.get(COLLAPSED_PARAM) === 'none'
  const isClosed = (g: Shown) => prefs.closed[g.key] ?? (allOpen ? false : g.closed)
  const itemOf = (run: ReviewRunSummaryDto) => (run.openGate ? items.get(run.openGate.id) : undefined)
  const selection = runs.filter((run) => picked.has(run.id))
  const setIgnored = (on: boolean) => {
    for (const run of selection) if (!!run.ignoredByMe !== on) ignore.mutate({ runId: run.id, ignore: on })
    setPicked(new Set())
  }
  const row = (run: ReviewRunSummaryDto, group: RunGroupKey | null) => (
    <RunRow key={run.id} run={run} group={group} item={itemOf(run)} viewer={viewer} now={now} picked={picked.has(run.id)}
      onPick={() => setPicked((p) => (p.has(run.id) ? new Set([...p].filter((id) => id !== run.id)) : new Set(p).add(run.id)))} />
  )

  return (
    <Box className={classes.root} data-testid="review-run-groups">
      {selection.length > 0 && (
        <Group gap="xs" mb={6} data-testid="review-run-bulk">
          <Text size="xs">{selection.length} selected</Text>
          <Button size="compact-xs" variant="light" onClick={() => setIgnored(true)}>Ignore</Button>
          <Button size="compact-xs" variant="light" color="gray" onClick={() => setIgnored(false)}>Stop ignoring</Button>
          <Button size="compact-xs" variant="subtle" color="gray" onClick={() => setPicked(new Set())}>Clear</Button>
        </Group>
      )}
      <Paper withBorder radius="md" style={{ overflow: 'hidden' }}>
        <Box className={classes.columns}>
          <span />
          {['Pull request', 'What it is, and why it waits', 'State', 'Whose move, how long', ''].map((label, i) => (
            <Text key={i} size="10px" c="dimmed" tt="uppercase" fw={600} style={{ letterSpacing: 0.4 }}>{label}</Text>
          ))}
        </Box>
        {grouped.decide.length + grouped.fix.length === 0 && (
          <Box className={classes.band}>
            <Text size="sm" c="dimmed">Nothing waits for you.</Text>
          </Box>
        )}
        {shown.map((g) => {
          const closed = isClosed(g)
          const late = g.runs.filter((run) => waitOf(run, itemOf(run), now).tone === 'late').length
          return (
            <section key={g.key} aria-label={g.title} data-testid="review-run-group" data-key={g.key}>
              <Box className={classes.band} style={{ boxShadow: `inset 3px 0 0 var(--mantine-color-${g.color}-6)` }}>
                <UnstyledButton style={{ flex: 1, minWidth: 0 }} aria-expanded={!closed}
                  onClick={() => save({ ...prefs, closed: { ...prefs.closed, [g.key]: !closed } })}>
                  <Group gap={8} wrap="nowrap">
                    {closed ? <TbChevronRight size={14} style={{ flexShrink: 0 }} /> : <TbChevronDown size={14}
                      style={{ flexShrink: 0 }} />}
                    <Text size="sm" fw={600}>{g.title}</Text>
                    <Badge size="sm" variant="light" color={g.color} style={{ flexShrink: 0 }}
                      data-testid="review-run-group-count">{g.runs.length}</Badge>
                    {late > 0 && (
                      <Tooltip label={`${late} waiting longer than ${LATE_MINUTES / 60} working hours`}>
                        <Text size="xs" c="danger.4" style={{ whiteSpace: 'nowrap' }}>{late} late</Text>
                      </Tooltip>
                    )}
                    <Text size="xs" c="dimmed" truncate className={classes.hint}>{g.hint}</Text>
                  </Group>
                </UnstyledButton>
                <Tooltip label="Hide this group">
                  <ActionIcon size="sm" variant="subtle" color="gray" className={classes.hide} aria-label={`Hide ${g.title}`}
                    onClick={() => save({ ...prefs, hidden: [...prefs.hidden, g.key] })}>
                    <TbEyeOff size={14} />
                  </ActionIcon>
                </Tooltip>
              </Box>
              {!closed && (g.key === 'evals'
                ? evalGroups(g.runs).map((e) => (
                  <Box key={e.key}>
                    <Group gap={6} px={10} pt={6}>
                      <Text size="xs" fw={600}>{e.title}</Text>
                      <Text size="xs" c="dimmed">{e.runs.length} {e.runs.length === 1 ? 'run' : 'runs'} ·</Text>
                      <CostText usd={e.costUsd} dimmed />
                    </Group>
                    {e.runs.map((run) => row(run, g.group))}
                  </Box>
                ))
                : g.runs.map((run) => row(run, g.group)))}
            </section>
          )
        })}
        {shown.length === 0 && <Text size="sm" c="dimmed" ta="center" py="md">No reviews match these filters.</Text>}
      </Paper>
      {hidden.length > 0 && (
        <Group gap={6} mt={6}>
          <Text size="xs" c="dimmed">Hidden:</Text>
          {hidden.map((g) => (
            <Button key={g.key} size="compact-xs" variant="subtle" color="gray"
              onClick={() => save({ ...prefs, hidden: prefs.hidden.filter((k) => k !== g.key) })}>
              {g.title} · {g.runs.length}
            </Button>
          ))}
        </Group>
      )}
    </Box>
  )
}

function RunRow({ run, group, item, viewer, now, picked, onPick }: {
  run: ReviewRunSummaryDto
  group: RunGroupKey | null
  item: QueueItemDto | undefined
  viewer: RunSectionsViewer
  now: number
  picked: boolean
  onPick: () => void
}) {
  const ignoreKey = useIgnoreKey(viewer.login)
  const why = whyText(run, item, group)
  const gate = run.openGate
  // The state column says a person must decide, so the chips leave it out; an approval already on GitHub is news, so that stays.
  const health = gate && !gate.hostApproval ? { ...run, openGate: null } : run
  return (
    <div className={classes.row} data-testid="review-run-group-row" data-run={run.id} data-ignored={!!run.ignoredByMe} tabIndex={0}
      onKeyDown={ignoreKey(run)}>
      <div className={classes.pick}>
        <Checkbox size="xs" checked={picked} onChange={onPick} aria-label={`Select ${run.subject.title}`} />
      </div>
      <div className={classes.ref}>
        <RunPrRef run={run} size="sm" dimmed={false} />
        <RunAuthor run={run} />
      </div>
      <div className={classes.title}>
        <div className={classes.line}>
          <Anchor component={Link} to={`/reviews/${encodeURIComponent(run.id)}`} size="sm" c="gray.1"
            lineClamp={2}>{run.subject.title}</Anchor>
          {(run.subject.labels ?? []).slice(0, 2).map((label) => (
            <Badge key={label} size="xs" variant="outline" color="gray" tt="none" style={{ flexShrink: 0 }}>{label}</Badge>
          ))}
          <IgnoreBackBadge run={run} />
          <IgnoresChip run={run} />
          <IgnoreButton run={run} login={viewer.login} />
        </div>
        <div className={classes.line}>
          <div className={classes.health}><RunHealthBadge run={health} /></div>
          {why && (
            <Tooltip label={why} multiline maw={420} openDelay={400}>
              <Text size="xs" c={run.status === 'Failed' ? 'danger.4' : 'dimmed'} lineClamp={1} className={classes.why}
                data-testid="review-run-group-why">{why}</Text>
            </Tooltip>
          )}
        </div>
      </div>
      <div className={classes.state}>
        {gate ? <GateKindBadge kind={gate.kind} title={NEEDS[gate.kind] ?? gate.title.replace(/ gate$/i, '')} /> : <RunStatusBadge
          status={displayedRunStatus(run)} size="xs" />}
        <Text size="xs" c="dimmed" component="div" style={{ whiteSpace: 'nowrap' }}>
          <Tooltip label={`Round ${run.round}, ${run.botOnlyRounds} of them without a person. Size ${run.subject.size ?? 'unknown'}.`}>
            <span>R{run.round}{run.subject.size ? ` · ${run.subject.size}` : ''}</span>
          </Tooltip>
          {run.costUsd > 0 && <> · <CostText usd={run.costUsd} split={runCostSplit(run)} dimmed /></>}
        </Text>
      </div>
      <div className={classes.who}><WhoseMove run={run} group={group} item={item} viewer={viewer} now={now} /></div>
      <Group className={classes.action} gap={4} wrap="nowrap" justify="flex-end"><RowAction run={run} group={group} item={item}
        viewer={viewer} /></Group>
    </div>
  )
}

/** One cell: who has the next move and for how long, then their team and how much of the 4 hours is gone. */
function WhoseMove({ run, group, item, viewer, now }: {
  run: ReviewRunSummaryDto
  group: RunGroupKey | null
  item: QueueItemDto | undefined
  viewer: RunSectionsViewer
  now: number
}) {
  const wait = waitOf(run, item, now)
  const color = TONE[wait.tone]
  const gate = run.openGate
  const taken = claimedBy(run)
  const mine = group === 'fix' || group === 'decide' || taken?.toLowerCase() === viewer.login.toLowerCase()
  let who: ReactNode
  if (mine) who = <Text size="xs" fw={600} c="teal.4">You</Text>
  else if (taken) who = <UserAvatar login={taken} displayName={gate?.assignee} size="xs" withName />
  else if (gate) who = <Text size="xs" c="yellow.5">Nobody yet</Text>
  else if (run.waitingOn === 'Bot' || run.status === 'AwaitingChecks')
    who = <Group gap={5} wrap="nowrap"><TbRobot size={14} color="var(--mantine-color-blue-4)" /><Text size="xs">Antiphon</Text></Group>
  else if (run.waitingOn === 'Author' || run.status === 'AwaitingFixes')
    who = <UserAvatar login={run.subject.authorLogin} displayName={run.subject.authorDisplayName} size="xs" withName />
  else who = <Text size="xs" c="dimmed">Nobody</Text>
  const tip = wait.minutes === null
    ? `Since ${fmtAgo(waitingSince(run), now)}`
    : slaTooltip(wait.minutes, LATE_MINUTES, wait.tone === 'late' ? 'Breached' : wait.tone === 'soon' ? 'Warn' : 'Ok',
      wait.minutes / LATE_MINUTES)
  return (
    <>
      <Group gap={6} wrap="nowrap" justify="space-between">
        <Box style={{ minWidth: 0 }}>{who}</Box>
        <Tooltip label={tip} multiline maw={280}>
          <Text size="xs" ff="monospace" fw={wait.tone === 'late' ? 700 : 400} c={wait.tone === 'ok' || wait.tone === 'none' ? 'dimmed'
            : `${color}.4`}
            style={{ whiteSpace: 'nowrap' }} data-testid="review-run-group-wait" data-tone={wait.tone}>
            {wait.text}
          </Text>
        </Tooltip>
      </Group>
      <Group gap={6} wrap="nowrap" justify="space-between" mt={2}>
        <OwnerChips owners={run.subject.owners} max={1} gateTeam={gate?.teamKey ?? null} />
        {wait.ratio !== null && (
          <Box h={4} w={44} style={{ flexShrink: 0, borderRadius: 2, background: 'var(--mantine-color-dark-4)',
            overflow: 'hidden' }} aria-hidden>
            <Box h="100%" w={`${Math.max(4, wait.ratio * 100)}%`} bg={`${color}.6`} />
          </Box>
        )}
      </Group>
    </>
  )
}

function RowAction({ run, group, item, viewer }: {
  run: ReviewRunSummaryDto
  group: RunGroupKey | null
  item: QueueItemDto | undefined
  viewer: RunSectionsViewer
}) {
  const assign = useAssignGate()
  const pass = usePassGate()
  const nudge = useNudgeGate()
  const gate = run.openGate
  const to = `/reviews/${encodeURIComponent(run.id)}`
  const author = run.subject.authorLogin.toLowerCase() === viewer.login.toLowerCase()
  if (group === 'fix') {
    const action = fixAction(run)
    return <Button component={Link} to={to + action.tab} size="compact-xs" variant="light" color="orange">{action.label}</Button>
  }
  if (!gate) return null
  const taken = claimedBy(run)
  if (group === 'decide' || taken?.toLowerCase() === viewer.login.toLowerCase())
    return (
      <>
        {taken && (
          <NotMeButton teamKey={gate.teamKey ?? null} disabled={false} loading={pass.isPending}
            onConfirm={(reason) => pass.mutate({ gateId: gate.id, reason }, {
              onSuccess: () => notifications.show({ color: 'warning', title: `Back with ${gate.teamKey ?? 'the team'}`,
                message: `"${reason}". You will not be picked for it again.` }),
            })} />
        )}
        <Button component={Link} to={to} size="compact-xs">Decide</Button>
      </>
    )
  if (author)
    return (
      <Tooltip label={nudge.isSuccess ? `Asked ${nudge.data.to}`
        : `Remind ${taken ? personLabel(taken, gate.assignee) : (gate.teamKey ?? 'the team')} in chat, once per half hour`}>
        <Button size="compact-xs" variant="default" leftSection={<TbBellRinging size={12} />} loading={nudge.isPending}
          disabled={nudge.isSuccess}
          onClick={() => nudge.mutate({ gateId: gate.id })}>
          {nudge.isSuccess ? 'Reminded' : 'Remind'}
        </Button>
      </Tooltip>
    )
  if (taken) return null
  const teamKey = gate.teamKey ?? item?.gate.teamKey
  return (
    <>
      {teamKey && (
        <Tooltip label={`Let Antiphon pick somebody from ${teamKey}`}>
          <ActionIcon size={22} variant="default" aria-label={`Pick somebody for ${run.subject.title}`} loading={assign.isPending
            && !assign.variables?.login}
            onClick={() => assign.mutate({ gateId: gate.id }, {
              onSuccess: (g) => notifications.show({ color: 'active',
                title: `${personLabel(g.assigneeLogin, g.assigneeDisplayName)} has it now`,
                message: 'Picked at random. The author and anyone who said "not me" were left out.' }),
            })}>
            <TbArrowsShuffle size={13} />
          </ActionIcon>
        </Tooltip>
      )}
      <Tooltip label="It moves to your group, and the team sees that you have it">
        <Button size="compact-xs" variant="light" loading={assign.isPending && !!assign.variables?.login}
          onClick={() => assign.mutate({ gateId: gate.id, login: viewer.login })} data-testid="review-run-pick-up">
          Take
        </Button>
      </Tooltip>
    </>
  )
}
