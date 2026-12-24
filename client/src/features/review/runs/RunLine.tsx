import { ActionIcon, Anchor, Badge, Box, Button, Checkbox, Group, Text, Tooltip } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useMemo, type ReactNode } from 'react'
import { TbArrowsShuffle, TbBellRinging, TbRobot } from 'react-icons/tb'
import { Link } from 'react-router'
import type { GateKind, QueueItemDto, ReviewRunSummaryDto } from '../../../api/reviewEngine'
import { UserAvatar } from '../../../shared/people/UserAvatar'
import { CostText } from '../components/CostText'
import { OwnerChips } from '../components/OwnerChips'
import { GateKindBadge, RunStatusBadge } from '../components/ReviewBadges'
import { RunHealthBadge } from '../components/RunHealthBadge'
import { IgnoreBackBadge, IgnoreButton, IgnoresChip } from '../components/RunIgnore'
import { RunPrRef } from '../components/RunPrRef'
import { NotMeButton } from '../queue/NotMeButton'
import { fmtAgo, personLabel, runCostSplit, slaTooltip } from '../reviewFormat'
import { displayedRunStatus } from '../reviewMeta'
import { useAssignGate, useIgnoreKey, useNudgeGate, usePassGate, useReviewQueue } from '../useReview'
import { RunAuthor } from './RunAuthor'
import classes from './RunLine.module.css'
import { fixAction, LATE_MINUTES, RunLinesContext, waitingSince, waitOf, whyText, type RunPart, type WaitTone } from './runLineModel'
import { claimedBy } from './runSectionModel'

const NEEDS: Partial<Record<GateKind, string>> = { ReviewGate: 'Needs a review', ApprovalGate: 'Needs approval',
  DisputedFindings: 'Needs a ruling' }
const TONE: Record<WaitTone, string> = { late: 'danger', soon: 'warning', ok: 'gray', none: 'gray' }

/** Loads the waiting times for the rows in the section cards inside it. */
export function RunLinesProvider({ login, now, children }: { login: string; now: number; children: ReactNode }) {
  const queue = useReviewQueue('All', login)
  const value = useMemo(() => ({ items: new Map((queue.data?.items ?? []).map((i) => [i.gate.id, i])), now }), [queue.data, now])
  return <RunLinesContext.Provider value={value}>{children}</RunLinesContext.Provider>
}

/** One review in two lines: the reference and author, the title and why it waits, its state, whose move it is and for how long, and what to do. */
export function RunLine({ run, part, item, login, now, picked, onPick }: {
  run: ReviewRunSummaryDto
  part: RunPart
  item: QueueItemDto | undefined
  login: string
  now: number
  picked: boolean
  onPick: (shift: boolean) => void
}) {
  const ignoreKey = useIgnoreKey(login)
  const why = whyText(run, item, part)
  const gate = run.openGate
  // The state column says a person must decide, so the chips leave it out; an approval already on GitHub is news, so that stays.
  const health = gate && !gate.hostApproval ? { ...run, openGate: null } : run
  return (
    <div className={classes.row} data-testid="review-run-section-row" data-run={run.id} data-ignored={!!run.ignoredByMe} tabIndex={0}
      onKeyDown={ignoreKey(run)}>
      <div className={classes.pick}>
        <Checkbox size="xs" checked={picked} aria-label={`Select ${run.subject.title}`} data-testid="review-run-select"
          onChange={() => undefined} onClick={(e) => onPick(e.shiftKey)} />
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
          <IgnoreButton run={run} login={login} />
        </div>
        <div className={classes.line}>
          <div className={classes.health}><RunHealthBadge run={health} /></div>
          {why && (
            <Tooltip label={why} multiline maw={420} openDelay={400}>
              <Text size="xs" c={run.status === 'Failed' ? 'danger.4' : 'dimmed'} lineClamp={1} className={classes.why}
                data-testid="review-run-line-why">{why}</Text>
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
      <div className={classes.who}><WhoseMove run={run} part={part} item={item} login={login} now={now} /></div>
      <Group className={classes.action} gap={4} wrap="nowrap" justify="flex-end"><RowAction run={run} part={part} item={item}
        login={login} /></Group>
    </div>
  )
}

/** One cell: who has the next move and for how long, then their team and how much of the 4 hours is gone. */
function WhoseMove({ run, part, item, login, now }: {
  run: ReviewRunSummaryDto
  part: RunPart
  item: QueueItemDto | undefined
  login: string
  now: number
}) {
  const wait = waitOf(run, item, now)
  const color = TONE[wait.tone]
  const gate = run.openGate
  const taken = claimedBy(run)
  const mine = part === 'fix' || part === 'decide' || taken?.toLowerCase() === login.toLowerCase()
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
            style={{ whiteSpace: 'nowrap' }} data-testid="review-run-line-wait" data-tone={wait.tone}>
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

function RowAction({ run, part, item, login }: {
  run: ReviewRunSummaryDto
  part: RunPart
  item: QueueItemDto | undefined
  login: string
}) {
  const assign = useAssignGate()
  const pass = usePassGate()
  const nudge = useNudgeGate()
  const gate = run.openGate
  const to = `/reviews/${encodeURIComponent(run.id)}`
  const author = run.subject.authorLogin.toLowerCase() === login.toLowerCase()
  if (part === 'fix') {
    const action = fixAction(run)
    return <Button component={Link} to={to + action.tab} size="compact-xs" variant="light" color="orange">{action.label}</Button>
  }
  if (!gate) return null
  const taken = claimedBy(run)
  if (part === 'decide' || taken?.toLowerCase() === login.toLowerCase())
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
      <Tooltip label="It moves to “waiting for me”, and the team sees that you have it">
        <Button size="compact-xs" variant="light" loading={assign.isPending && !!assign.variables?.login}
          onClick={() => assign.mutate({ gateId: gate.id, login: login })} data-testid="review-run-pick-up">
          Take
        </Button>
      </Tooltip>
    </>
  )
}
