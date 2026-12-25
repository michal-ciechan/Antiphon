import { ActionIcon, Anchor, Badge, Box, Button, Group, HoverCard, Menu, Paper, Popover, Stack, Text, Tooltip,
  UnstyledButton } from '@mantine/core'
import { useMediaQuery } from '@mantine/hooks'
import { useState, type ReactNode } from 'react'
import {
  TbArrowLeft, TbChecklist, TbChecks, TbChevronDown, TbChevronUp, TbDotsVertical, TbDownload, TbExternalLink, TbEye, TbEyeOff, TbGitBranch,
  TbHierarchy3, TbMessagePlus, TbPlayerPause, TbPlayerPlay, TbRefresh, TbSend, TbX,
} from 'react-icons/tb'
import { Link } from 'react-router'
import type { ReviewRunDetailDto } from '../../../api/reviewEngine'
import { ActionMenu } from '../../../shared/ActionMenu'
import { checkedPrUrl } from '../../../shared/prLinks'
import { BlastMini } from '../components/Blast'
import { OwnerChips } from '../components/OwnerChips'
import { PersonChip } from '../components/PersonChip'
import { ResolvedAuthorNote } from '../components/ResolvedAuthor'
import { RoundPips } from '../components/RoundPips'
import { ChecksDetails } from '../components/RunHealthBadge'
import { IgnoreBackBadge, IgnoresChip } from '../components/RunIgnore'
import { RunPrRef } from '../components/RunPrRef'
import { fmtAgo, shortSha } from '../reviewFormat'
import { BOT_ROUND_LIMIT, RUN_STATUS_META, SEVERITY_META, STAGE_META, displayedRunStatus } from '../reviewMeta'
import { FINISHED_STATUSES } from '../runs/runFilters'
import { nonBlockingText } from '../runs/openCounts'
import { RunTriggerDetails } from '../triggers/RunTriggerDetails'
import { useIgnoreRun, useReconcileReviewRun, useReviewMe } from '../useReview'
import { CheckFixesModal } from './CheckFixesModal'
import { ReviewDownloadMenu } from './download/ReviewDownloadMenu'
import { canPromoteDryRun } from './dryRunPromote'
import { canPublishDryRun } from './dryRunPublish'
import { canCheckFixes } from './fixCheck'
import { PendingRoundTimer } from './PendingRoundTimer'
import { PromoteDryRunModal } from './PromoteDryRunModal'
import { PublishDryRunModal } from './PublishDryRunModal'
import { ConfigHashes, ReviewerActivity } from './RunHeaderFacts'
import { PauseDialog, ReviewLatestButton } from './RunPauseControls'
import { canPause, fmtUntil, newCommitsText, openHumanGate } from './runPause'
import { CostFact } from './CostFact'
import { MoveLines } from './MoveLines'
import { journeyOf, movesOf, type Move } from './runMove'
import classes from './run.module.css'
import { StepTrack } from './StepTrack'

type Dialog = 'fixes' | 'pause' | 'resume' | 'publish' | 'promote' | null

function Fact({ label, children }: { label: string; children: ReactNode }) {
  return (
    <Box className={classes.fact}>
      <Text size="10px" c="dimmed" tt="uppercase" fw={700} lh={1.2} mb={3}>{label}</Text>
      <Group gap={5} wrap="nowrap" mih={20} style={{ minWidth: 0 }}>{children}</Group>
    </Box>
  )
}

function FindingCounts({ run }: { run: ReviewRunDetailDto }) {
  const rows = ([['Blocker', run.openBlockers], ['Major', run.openMajors], ['Minor', run.openMinors], ['Nit', run.openNits]] as const)
    .filter(([, n]) => (n ?? 0) > 0)
  const firstRound = run.round === 1 && ['Queued', 'Running', 'Failed'].includes(run.status)
  const rest = run.openFindings - rows.reduce((sum, [, n]) => sum + (n ?? 0), 0)
  const aside = nonBlockingText(run)
  return (
    <Tooltip label={run.openFindings === 0 ? 'No open findings' : `${run.openFindings} open${aside ? `, of which ${aside}` : ''}`}>
      <Anchor component={Link} to={`/reviews/${encodeURIComponent(run.id)}?tab=findings`} underline="never" c="inherit">
        <Group gap={7} wrap="nowrap">
          {run.openFindings === 0 &&
            (firstRound ? <Text size="sm" c="dimmed">none yet</Text> : <Text size="sm" c="success.4">none open</Text>)}
          {rows.length === 0 && run.openFindings > 0 && <Text size="sm" fw={600}>{run.openFindings} open</Text>}
          {rows.map(([severity, n]) => (
            <Text key={severity} size="sm" fw={600} c={`${SEVERITY_META[severity].color}.4`} style={{ whiteSpace: 'nowrap' }}>
              {n} <Text span size="xs" fw={400} c="dimmed">{SEVERITY_META[severity].label}</Text>
            </Text>
          ))}
          {rows.length > 0 && rest > 0 &&
            <Text size="sm" fw={600} style={{ whiteSpace: 'nowrap' }}>{rest} <Text span size="xs" fw={400} c="dimmed">other</Text></Text>}
        </Group>
      </Anchor>
    </Tooltip>
  )
}

const CHECK_COLOR: Record<string, string> = { passed: 'success.4', failed: 'danger.3', pending: 'cyan.4' }

function ChecksFact({ run }: { run: ReviewRunDetailDto }) {
  const checks = run.checks
  if (!checks) return null
  return (
    <Fact label="CI checks">
      <Popover width={380} position="bottom-start" withArrow shadow="md">
        <Popover.Target>
          <UnstyledButton data-testid="run-ci-checks">
            <Text size="sm" fw={600}
              c={CHECK_COLOR[checks.state]}>{checks.passed}/{checks.total} <Text span size="xs" fw={400} c="dimmed">passed</Text></Text>
          </UnstyledButton>
        </Popover.Target>
        <Popover.Dropdown p="xs"><ChecksDetails checks={checks} /></Popover.Dropdown>
      </Popover>
    </Fact>
  )
}

function ActivityFact({ run }: { run: ReviewRunDetailDto }) {
  const a = run.reviewerActivity
  if (!a) return null
  const flagged = a.reviewers.filter((r) => r.flagged).length
  return (
    <Fact label="Reviewers">
      <HoverCard width={300} position="bottom-start" withArrow shadow="md">
        <HoverCard.Target>
          <Text size="sm" tabIndex={0} style={{ whiteSpace: 'nowrap', cursor: 'help' }}>
            {a.turns} <Text span size="xs" c="dimmed">turns</Text>
            {flagged > 0 && <Text span size="xs" c="orange.4"> · {flagged} to look at</Text>}
          </Text>
        </HoverCard.Target>
        <HoverCard.Dropdown p="xs"><ReviewerActivity run={run} /></HoverCard.Dropdown>
      </HoverCard>
    </Fact>
  )
}

function ConfigFact({ run }: { run: ReviewRunDetailDto }) {
  const hash = run.configBundles?.configHash ?? run.workflowHash
  if (!hash) return null
  return (
    <Fact label="Settings">
      <HoverCard width={280} position="bottom-end" withArrow shadow="md">
        <HoverCard.Target>
          <Anchor component={Link} to={`/reviews/${encodeURIComponent(run.id)}?tab=config`} size="xs" ff="monospace">
            {hash.slice(0, 7)}</Anchor>
        </HoverCard.Target>
        <HoverCard.Dropdown p="xs"><ConfigHashes run={run} /></HoverCard.Dropdown>
      </HoverCard>
    </Fact>
  )
}

/** When it started and why: the trigger's own words, the raw status and stage, and new commits it has not read. */
function Started({ run, now }: { run: ReviewRunDetailDto; now: number }) {
  return (
    <Popover width={420} position="bottom-start" withArrow shadow="md">
      <Popover.Target>
        <UnstyledButton data-testid="run-started">
          <Text size="xs" c="dimmed"
            style={{ textDecoration: 'underline dotted', textUnderlineOffset: 3 }}>started {fmtAgo(run.startedAt, now)}</Text>
        </UnstyledButton>
      </Popover.Target>
      <Popover.Dropdown p="xs">
        <Stack gap={6}>
          <Text size="xs">
            {new Date(run.startedAt).toLocaleString()} · status {RUN_STATUS_META[displayedRunStatus(run)].label.toLowerCase()} · stage{' '}
            {STAGE_META[run.stage].label.toLowerCase()}
          </Text>
          <RunTriggerDetails run={run} />
        </Stack>
      </Popover.Dropdown>
    </Popover>
  )
}

/** The one button that matters now, for the person looking. */
function MainAction({ run, moves, onRefresh, refreshing, onDialog, fullWidth }: {
  run: ReviewRunDetailDto
  moves: Move[]
  onRefresh: () => void
  refreshing: boolean
  onDialog: (d: Dialog) => void
  fullWidth: boolean
}) {
  const findings = `/reviews/${encodeURIComponent(run.id)}?tab=findings`
  const decide = moves.find((m) => m.gate && (m.by === 'you' || m.gate.viewerCanDecide))
  if (decide)
    return (
      <Button component={Link} to={findings} size="xs" color="pink" variant={decide.by === 'you' ? 'filled' : 'light'} fullWidth={fullWidth}
        data-testid="run-main-action">
        {decide.by === 'you' ? 'Decide' : 'Take it and decide'}
      </Button>
    )
  if (run.status === 'Failed')
    return (
      <Button size="xs" leftSection={<TbRefresh size={14} />} loading={refreshing} onClick={onRefresh} fullWidth={fullWidth}
        data-testid="run-main-action">
        Try again
      </Button>
    )
  if (canPublishDryRun(run))
    return (
      <Button size="xs" leftSection={<TbSend size={14} />} onClick={() => onDialog('publish')} fullWidth={fullWidth}
        data-testid="run-main-action">
        Publish dry run
      </Button>
    )
  if (run.status === 'AwaitingFixes' && moves.some((m) => m.by === 'you'))
    return <Button component={Link} to={findings} size="xs" color="pink" fullWidth={fullWidth} data-testid="run-main-action">Answer
      findings</Button>
  const url = checkedPrUrl(run.subject.repo, run.subject.prNumber, run.subject.url)
  if (url && (run.status === 'Approved' || run.status === 'AwaitingMerge'))
    return (
      <Button component="a" href={url} target="_blank" rel="noopener noreferrer" size="xs" color="success" fullWidth={fullWidth}
        rightSection={<TbExternalLink size={13} />} data-testid="run-main-action">
        Merge on {run.subject.host}
      </Button>
    )
  return null
}

function MoreMenu({ run, onRequestRound, onCloseRun, onDialog, onDownload }: {
  run: ReviewRunDetailDto
  onRequestRound?: () => void
  onCloseRun?: () => void
  onDialog: (d: Dialog) => void
  onDownload: () => void
}) {
  const login = useReviewMe().data?.login ?? ''
  const ignore = useIgnoreRun(login)
  const reconcile = useReconcileReviewRun(run.id)
  const live = !FINISHED_STATUSES.includes(run.status)
  const pr = run.subject.prNumber !== null
  const [opened, setOpened] = useState(false)
  return (
    <ActionMenu opened={opened} onChange={setOpened} position="bottom-end" width={270} withArrow shadow="md">
      <Menu.Target>
        <Tooltip label="More actions" openDelay={300} disabled={opened}>
          <ActionIcon variant="default" size={30} aria-label="More actions" data-testid="run-more-actions">
            <TbDotsVertical size={16} /></ActionIcon>
        </Tooltip>
      </Menu.Target>
      <Menu.Dropdown>
        <Menu.Label>This review</Menu.Label>
        {onRequestRound && live &&
          <Menu.Item leftSection={<TbMessagePlus size={14} />} onClick={onRequestRound} data-testid="review-run-request-round">Ask for another round</Menu.Item>}
        {canPause(run) && (run.paused
          ? <Menu.Item leftSection={<TbPlayerPlay size={14} />} onClick={() => onDialog('resume')}>Resume automatic rounds</Menu.Item>
          : <Menu.Item leftSection={<TbPlayerPause size={14} />} onClick={() => onDialog('pause')}
            data-testid="review-run-pause">Pause automatic rounds</Menu.Item>)}
        {canPublishDryRun(run) &&
          <Menu.Item leftSection={<TbSend size={14} />} onClick={() => onDialog('publish')}>Publish this dry run</Menu.Item>}
        {canPromoteDryRun(run) &&
          <Menu.Item leftSection={<TbPlayerPlay size={14} />} onClick={() => onDialog('promote')} data-testid="review-run-promote-dry-run">Continue as a live review</Menu.Item>}
        <Menu.Item leftSection={<TbDownload size={14} />} onClick={onDownload}>Download everything</Menu.Item>
        {pr && !run.dryRun && (
          <Menu.Item leftSection={<TbChecks size={14} />} disabled={reconcile.isPending} onClick={() => reconcile.mutate()}
            title="Checks open findings and other reviewers' threads against the latest commit, replies, and resolves the fixed ones">
            Tidy up {run.subject.host} threads
          </Menu.Item>
        )}
        <Menu.Label>Only for you</Menu.Label>
        <Menu.Item leftSection={run.ignoredByMe ? <TbEye size={14} /> : <TbEyeOff size={14} />} disabled={!login}
          onClick={() => ignore.mutate({ runId: run.id, ignore: !run.ignoredByMe })}>
          {run.ignoredByMe ? 'Stop ignoring it' : 'Ignore: hide it from my lists'}
        </Menu.Item>
        {onCloseRun && live && (
          <>
            <Menu.Divider />
            <Menu.Item color="danger" leftSection={<TbX size={14} />} onClick={onCloseRun}
              data-testid="review-run-close">Close this review</Menu.Item>
          </>
        )}
      </Menu.Dropdown>
    </ActionMenu>
  )
}

function PausedLine({ run, now, onResume }: { run: ReviewRunDetailDto; now: number; onResume: () => void }) {
  const paused = run.paused
  if (!paused) return null
  return (
    <Group gap={8} wrap="nowrap" align="flex-start" py={1} data-testid="review-run-paused">
      <Badge size="sm" radius="sm" variant="light" color="yellow" style={{ flexShrink: 0 }} mt={1}>Paused</Badge>
      <Text size="sm" lh={1.4} component="div">
        New commits start no review{paused.until ? ` until ${fmtUntil(paused.until)}` : ''}.{paused.reason ? ` “${paused.reason}”`
          : ''}{' '}
        <PersonChip login={paused.by} size="xs" room="wide" />{' '}
        <Text span size="xs" c="dimmed">{fmtAgo(paused.at, now)}</Text>
        {canPause(run) && <> · <UnstyledButton fz="xs" c="yellow.4" fw={600} onClick={onResume}
          data-testid="review-run-resume">Resume</UnstyledButton></>}
      </Text>
    </Group>
  )
}

/** Whose move it is, how far it got, the numbers on one line, and one button with the rest in a menu. */
export function RunHeader({ run, now, onRefresh, refreshing, onRequestRound, onCloseRun }: {
  run: ReviewRunDetailDto
  now: number
  onRefresh: () => void
  refreshing: boolean
  onRequestRound?: () => void
  onCloseRun?: () => void
}) {
  const s = run.subject
  const narrow = useMediaQuery('(max-width: 640px)', false)
  const [dialog, setDialog] = useState<Dialog>(null)
  const [downloading, setDownloading] = useState(false)
  const [allFacts, setAllFacts] = useState(false)
  const viewer = useReviewMe().data
  const moves = movesOf(run, viewer, now, true)
  const hostUrl = checkedPrUrl(s.repo, s.prNumber, s.url)
  const gate = openHumanGate(run.gates)
  const writes = run.dryRunWrites ?? []
  const writesText = writes.map((w) => `${w.kind}: ${w.summary}`).join('\n')
  const everything = !narrow || allFacts
  const close = () => setDialog(null)

  const main = <MainAction run={run} moves={moves} onRefresh={onRefresh} refreshing={refreshing} onDialog={setDialog} fullWidth={narrow} />
  const icons = (
    <Group gap={6} wrap="nowrap">
      <Tooltip label="Sync: read new commits, comments and checks from the code host" openDelay={300}>
        <ActionIcon variant="default" size={30} loading={refreshing} onClick={onRefresh} aria-label="Sync from code host"
          data-testid="review-run-refresh">
          <TbRefresh size={16} />
        </ActionIcon>
      </Tooltip>
      {canCheckFixes(run) && (
        <Tooltip label="Check fixes: see which findings the latest commits fixed, without a new round" openDelay={300}>
          <ActionIcon variant="default" size={30} onClick={() => setDialog('fixes')} aria-label="Check fixes"
            data-testid="review-run-check-fixes">
            <TbChecklist size={16} />
          </ActionIcon>
        </Tooltip>
      )}
      <Tooltip label="Open the full graph" openDelay={300}>
        <ActionIcon variant="default" size={30} component={Link} to={`/reviews/${encodeURIComponent(run.id)}?tab=workflow&graph=fullscreen`}
          aria-label="Open the full graph" data-testid="run-open-graph">
          <TbHierarchy3 size={16} />
        </ActionIcon>
      </Tooltip>
      {downloading && <ReviewDownloadMenu runId={run.id} target={{}} label="the whole run" defaultOpened testId="review-run-download" />}
      <MoreMenu run={run} onRequestRound={onRequestRound} onCloseRun={onCloseRun} onDialog={setDialog}
        onDownload={() => setDownloading(true)} />
    </Group>
  )
  const extra = (
    <>
      <PendingRoundTimer run={run} gate={gate} />
      <ReviewLatestButton run={run} gate={gate} />
    </>
  )

  return (
    <Stack gap={6} data-testid="review-run-header">
      <Group justify="space-between" align="flex-start" wrap="nowrap" gap="md">
        <Box style={{ minWidth: 0, flex: 1 }}>
          <Group gap={8} wrap="wrap">
            <Anchor component={Link} to="/reviews" size="xs" c="dimmed" aria-label="Review runs">
              <Group gap={3} wrap="nowrap"><TbArrowLeft size={12} />{!narrow && 'Review runs'}</Group>
            </Anchor>
            <RunPrRef run={run} full />
            {hostUrl && !narrow && (
              <Anchor href={hostUrl} target="_blank" rel="noopener noreferrer" size="xs" c="dimmed">
                <Group gap={2} wrap="nowrap">{s.host} <TbExternalLink size={11} /></Group>
              </Anchor>
            )}
            {run.dryRun && (
              <Tooltip multiline w={420} label={writesText || 'Nothing sent to the code host, and nothing recorded yet.'}
                style={{ whiteSpace: 'pre-line' }}>
                <Badge size="sm" variant="outline" color="yellow" data-testid="review-run-dry-run">dry run · {writes.length} held
                  back</Badge>
              </Tooltip>
            )}
            {!run.dryRun && writes.some((w) => w.kind === 'promoted') && (
              <Tooltip multiline w={420} label={writesText} style={{ whiteSpace: 'pre-line' }}>
                <Badge size="sm" variant="outline" color="teal" data-testid="review-run-promoted">was a dry run</Badge>
              </Tooltip>
            )}
            {(run.foundByOthers ?? 0) > 0 && (
              <Tooltip label="Review threads opened by other reviewers, shown among the findings">
                <Badge size="sm" variant="outline" color="grape">{run.foundByOthers} found by others</Badge>
              </Tooltip>
            )}
            <IgnoreBackBadge run={run} />
            <IgnoresChip run={run} />
          </Group>
          {!narrow && <Text fw={700} size="xl" lh={1.25} mt={2}>{s.title}</Text>}
        </Box>
        <Group gap={6} wrap="wrap" justify="flex-end" style={{ flexShrink: 0, maxWidth: '55%' }}>
          {!narrow && <>{main}{extra}</>}
          {icons}
        </Group>
      </Group>
      {narrow && <Text fw={700} size="lg" lh={1.25}>{s.title}</Text>}
      {everything && (
        <Group gap={10} wrap="wrap">
          <PersonChip login={s.authorLogin} displayName={s.authorDisplayName} size="xs" room="wide" />
          <ResolvedAuthorNote subject={s} />
          <Group gap={4} wrap="nowrap" style={{ minWidth: 0 }}>
            <TbGitBranch size={12} color="var(--mantine-color-dimmed)" style={{ flexShrink: 0 }} />
            <Text size="xs" ff="monospace" c="dimmed"
              style={{ overflowWrap: 'anywhere' }}>{s.headRef} → {s.baseRef} @ {shortSha(s.headSha)}</Text>
          </Group>
          <Started run={run} now={now} />
          <Text size="xs" c="dimmed">updated {fmtAgo(run.updatedAt, now)}</Text>
          {run.behindHeadSha && <Badge size="sm" radius="sm" variant="light" color="orange" tt="none">{newCommitsText(run)} ({shortSha(run.behindHeadSha)})</Badge>}
        </Group>
      )}
      <Paper withBorder radius="md" px="sm" py={8}>
        <Group justify="space-between" align="flex-start" wrap="wrap" gap="xs">
          <Box style={{ flex: '1 1 420px', minWidth: 0 }}>
            <MoveLines moves={moves} runId={run.id} now={now} />
            <PausedLine run={run} now={now} onResume={() => setDialog('resume')} />
          </Box>
          <Box pt={3}><StepTrack steps={journeyOf(run)} label="How far this pull request is" narrow={narrow} /></Box>
        </Group>
        {narrow && <Stack gap={6} mt={8} align="stretch">{main}<Group gap={6}>{extra}</Group></Stack>}
        <Group gap={narrow ? 16 : 12} wrap="wrap" align="flex-start" mt={8} pt={8}
          style={{ rowGap: 8, borderTop: '1px solid var(--mantine-color-dark-4)' }}>
          <Fact label="Round">
            <Text size="sm" fw={600}>{run.round}</Text>
            {!narrow && <RoundPips round={run.round} botOnly={run.botOnlyRounds} compact />}
            <Text size="xs" c={run.botOnlyRounds >= BOT_ROUND_LIMIT ? 'pink.4' : 'dimmed'} style={{ whiteSpace: 'nowrap' }}>
              bots {run.botOnlyRounds}/{BOT_ROUND_LIMIT}
            </Text>
          </Fact>
          <Fact label="Blast"><BlastMini blast={run.blastRadius} height={20} /></Fact>
          <Fact label="Cost"><CostFact run={run} /></Fact>
          <Fact label="Findings"><FindingCounts run={run} /></Fact>
          {everything && (
            <>
              <ChecksFact run={run} />
              <ActivityFact run={run} />
              <Fact label={s.ownersSource && s.owners.length > 0 ? `Owners, from ${s.ownersSource}` : 'Owners'}>
                <OwnerChips owners={s.owners} source={s.ownersSource} gateTeam={run.openGate?.teamKey ?? null} />
              </Fact>
              {run.categories.length > 0 && (
                <Fact label="Areas">
                  <Group gap={3} wrap="wrap">
                    {run.categories.map((c) => <Badge key={c} size="xs" variant="light" color="gray" radius="sm" tt="none">{c}</Badge>)}
                  </Group>
                </Fact>
              )}
              <ConfigFact run={run} />
            </>
          )}
        </Group>
        {narrow && (
          <UnstyledButton mt={6} py={6} w="100%" onClick={() => setAllFacts((v) => !v)} aria-expanded={allFacts}
            data-testid="run-more-facts">
            <Group gap={4} justify="center">
              <Text size="xs" c="dimmed">{allFacts ? 'Less' : 'Author, branch, owners and more'}</Text>
              {allFacts ? <TbChevronUp size={13} /> : <TbChevronDown size={13} />}
            </Group>
          </UnstyledButton>
        )}
      </Paper>
      <CheckFixesModal runId={run.id} opened={dialog === 'fixes'} onClose={close} />
      <PublishDryRunModal run={run} opened={dialog === 'publish'} onClose={close} />
      <PromoteDryRunModal run={run} opened={dialog === 'promote'} onClose={close} />
      {(dialog === 'pause' || dialog === 'resume') && <PauseDialog runId={run.id} action={dialog} onClose={close} />}
    </Stack>
  )
}
