import { Alert, Anchor, Badge, Box, Button, Group, Paper, Stack, Text, Tooltip } from '@mantine/core'
import { useState } from 'react'
import { TbAlertTriangle, TbArrowLeft, TbChecks, TbExternalLink, TbGitBranch, TbMessagePlus, TbPlayerPlay, TbRefresh, TbSend, TbX } from 'react-icons/tb'
import { Link } from 'react-router'
import type { ReviewRunDetailDto } from '../../../api/reviewEngine'
import { BlastMini } from '../components/Blast'
import { ChecksDetails } from '../components/RunHealthBadge'
import { CostText } from '../components/CostText'
import { OwnerChips } from '../components/OwnerChips'
import { PersonChip } from '../components/PersonChip'
import { ModelBadges, RunStatusBadge, StageText } from '../components/ReviewBadges'
import { QueuePositionBadge } from '../components/QueuePositionBadge'
import { RoundPips } from '../components/RoundPips'
import { RunPrRef } from '../components/RunPrRef'
import { fmtAgo, fmtCost, runCostSplit, shortSha } from '../reviewFormat'
import { displayedRunStatus, WAITING_ON_META } from '../reviewMeta'
import { FINISHED_STATUSES } from '../runs/runFilters'
import { useReconcileReviewRun } from '../useReview'
import { checkedPrUrl } from '../../../shared/prLinks'
import { RenderedMarkdown } from '../../../shared/RenderedMarkdown'
import { useSuggestion } from '../../../shared/suggestions'
import { RunHeaderNext } from './next/RunHeaderNext'

/** GitHub #66: reply on and resolve the PR's review threads against the current head; works on a merged or closed run too. */
function ReconcileButton({ runId }: { runId: string }) {
  const reconcile = useReconcileReviewRun(runId)
  return (
    <Tooltip label="Checks open findings and other reviewers' threads against the PR's current head, replies, and resolves fixed ones" withArrow openDelay={300}>
      <Button size="xs" variant="default" leftSection={<TbChecks size={14} />} loading={reconcile.isPending} onClick={() => reconcile.mutate()}
        data-testid="review-run-reconcile">
        Reconcile threads
      </Button>
    </Tooltip>
  )
}
import { failedExecution } from './workflow/overlay'
import { canPublishDryRun } from './dryRunPublish'
import { PublishDryRunModal } from './PublishDryRunModal'
import { canPromoteDryRun } from './dryRunPromote'
import { GateReason } from '../checks/GateReasons'
import { gateReasonsOf } from '../checks/gateReasonsOf'
import { PromoteDryRunModal } from './PromoteDryRunModal'
import { PausedBanner, PauseButton, ReviewLatestButton } from './RunPauseControls'
import { RunIgnoreControls } from '../components/RunIgnore'
import { CheckFixesButton } from './CheckFixesModal'
import { ResolvedAuthorNote } from '../components/ResolvedAuthor'
import { PendingRoundTimer } from './PendingRoundTimer'
import { openHumanGate } from './runPause'
import { ReviewDownloadMenu } from './download/ReviewDownloadMenu'

/** GitHub #145 item 3: "Promote to live" on a dry run that stopped at a gate, a wait or branch maintenance. */
function PromoteDryRunButton({ run }: { run: ReviewRunDetailDto }) {
  const [open, setOpen] = useState(false)
  return (
    <>
      <PromoteDryRunModal run={run} opened={open} onClose={() => setOpen(false)} />
      <Tooltip label="Post what this dry run recorded and continue it as a live run from where it stopped" withArrow openDelay={300}>
        <Button size="xs" variant="default" leftSection={<TbPlayerPlay size={14} />} onClick={() => setOpen(true)} data-testid="review-run-promote-dry-run">
          Promote to live
        </Button>
      </Tooltip>
    </>
  )
}

/** GitHub #145 item 1: "Publish" on a settled dry run with writes left to post; the modal lists them and offers approve. */
function PublishDryRunButton({ run }: { run: ReviewRunDetailDto }) {
  const [open, setOpen] = useState(false)
  return (
    <>
      <PublishDryRunModal run={run} opened={open} onClose={() => setOpen(false)} />
      <Tooltip label="Post the review (and approval) this dry run recorded to the pull request" withArrow openDelay={300}>
        <Button size="xs" variant="default" leftSection={<TbSend size={14} />} onClick={() => setOpen(true)} data-testid="review-run-publish-dry-run">
          Publish dry run
        </Button>
      </Tooltip>
    </>
  )
}

/**
 * GitHub #178: the config hash the run recorded and one hash per kind (the layer stamp's, GitHub #177), with the workflow graph and
 * policy hashes; a run with no layer bundle shows its graph and policy hashes alone. Links to the Effective config tab.
 */
export function ConfigHashes({ run }: { run: ReviewRunDetailDto }) {
  const stamp = run.configBundles
  const kinds: [string, string][] = [
    ...Object.entries(stamp?.kinds ?? {}),
    ...(run.workflowHash ? [['graph', run.workflowHash] as [string, string]] : []),
    ...(run.policyHash ? [['policy-stamp', run.policyHash] as [string, string]] : []),
  ]
  if (!stamp?.configHash && kinds.length === 0) return null
  const label = kinds.map(([kind, hash]) => `${kind} ${hash.slice(0, 12)}`).join('\n')
  return (
    <Box data-testid="review-run-config-hash">
      <Text size="10px" c="dimmed" tt="uppercase" fw={700} mb={2}>
        Config
      </Text>
      <Tooltip multiline w={320} withArrow label={label} style={{ whiteSpace: 'pre-line' }}>
        <Anchor component={Link} to={`/reviews/${encodeURIComponent(run.id)}?tab=config`} size="xs" ff="monospace">
          {stamp?.configHash ? stamp.configHash.slice(0, 12) : 'instance only'}
        </Anchor>
      </Tooltip>
      <Group gap={2} wrap="wrap" maw={240}>
        {kinds.map(([kind, hash]) => (
          <Text key={kind} size="10px" c="dimmed" ff="monospace">
            {kind} {hash.slice(0, 6)}
          </Text>
        ))}
      </Group>
    </Box>
  )
}

/**
 * GitHub #233: the cost footer as the PR bodies lay it out: the headline line, then a collapsed block with one bullet per round
 * (newest first, each reviewer group's prefix hit and the calls to look at under it) and the run totals. Nothing for a run without it.
 */
export function RunCostFooter({ run }: { run: ReviewRunDetailDto }) {
  const footer = run.costFooter
  if (!footer) return null
  const items = [...footer.rounds, ...(footer.earlierRounds ? [footer.earlierRounds] : []), footer.totals]
  return (
    <Box fz="xs" data-testid="review-run-cost-footer" style={{ lineHeight: 1.4 }}>
      <RenderedMarkdown>{footer.headline}</RenderedMarkdown>
      <details data-testid="review-run-cost-details">
        <summary style={{ cursor: 'pointer' }}>Cost and cache details</summary>
        <RenderedMarkdown>{items.map((item) => `- ${item}`).join('\n')}</RenderedMarkdown>
      </details>
    </Box>
  )
}

/**
 * GitHub #201: the reviewer calls' agent turns and tool calls, with the largest call and each call called out (capped, or at or over
 * Review:Policy:CostTurnsWarnAt turns) linked to its transcript page. Nothing when no reviewer call counted them.
 */
export function ReviewerActivity({ run }: { run: ReviewRunDetailDto }) {
  const activity = run.reviewerActivity
  if (!activity) return null
  const largest = activity.reviewers.reduce<(typeof activity.reviewers)[number] | null>((max, c) => (max === null || c.turns > max.turns ? c : max), null)
  const tools = Object.entries(activity.tools).map(([name, count]) => `${name} ${count}`).join(', ')
  const label = [
    `${activity.calls} reviewer calls, ${activity.turns} turns, ${activity.toolCalls} tool calls${tools ? ` (${tools})` : ''}`,
    ...(largest ? [`max ${largest.turns} turns: ${largest.group} (iteration ${largest.iteration})`] : []),
    `called out at ${activity.turnsWarnAt > 0 ? `${activity.turnsWarnAt} turns` : 'a cap only'} (Review:Policy:CostTurnsWarnAt)`,
  ].join('\n')
  const flagged = activity.reviewers.filter((c) => c.flagged)
  return (
    <Box maw={260} data-testid="review-run-reviewer-activity">
      <Text size="10px" c="dimmed" tt="uppercase" fw={700} mb={2}>
        Reviewers
      </Text>
      <Tooltip multiline w={360} withArrow label={label} style={{ whiteSpace: 'pre-line' }}>
        <Text size="xs" ff="monospace">
          {`${activity.turns} turns · ${activity.toolCalls} tools`}
        </Text>
      </Tooltip>
      {flagged.map((c) => (
        <Group key={c.executionId} gap={4} wrap="nowrap" data-testid={`review-run-reviewer-flagged-${c.executionId}`}>
          <TbAlertTriangle size={12} color="var(--mantine-color-orange-5)" />
          <Anchor component={Link} to={c.transcriptUrl} size="xs" target="_blank" rel="noreferrer"
            title={c.cap ? `capped: ${c.cap.reason}` : `${c.turns} turns, at or over ${activity.turnsWarnAt}`}>
            {`${c.group} ${c.turns} turns`}
            {c.fileReads != null ? `, ${c.fileReads} reads` : ''}
            {c.readsOutsidePack != null ? ` (${c.readsOutsidePack} not in pack)` : ''}
            {c.cap ? ', capped' : ''}
          </Anchor>
        </Group>
      ))}
    </Box>
  )
}

/**
 * Subject, status, round, blast radius, owners and cost. "Sync from code host" asks the code host for new events (it re-reviews
 * only when automatic updates start a round); "Review latest changes" (when the head moved past the last review) starts a round on
 * the current head; "Pause auto re-review" and the paused banner's Resume hold and bring back automatic rounds (CARD-2540).
 * "Request review round" (when given) opens the round modal for a custom round, and "Close run" (when given) the close
 * confirmation; both hide on a Closed, Merged, or spend-skipped run.
 */
/** GitHub #337: the run page shows the checks while the run waits for them, or watches unsettled ones after the bot approved. */
function showsChecks(run: ReviewRunDetailDto): boolean {
  if (run.status === 'AwaitingChecks') return true
  const checks = run.checks
  return !!checks?.watching && !FINISHED_STATUSES.includes(run.status) && (checks.state === 'pending' || checks.state === 'failed')
}

export function RunHeader({
  run,
  now,
  onRefresh,
  refreshing,
  onRequestRound,
  onCloseRun,
}: {
  run: ReviewRunDetailDto
  now: number
  onRefresh: () => void
  refreshing: boolean
  onRequestRound?: () => void
  onCloseRun?: () => void
}) {
  // Waiting for approval (src/stories/suggestions): one sentence, a step track and a menu in place of badges and ten buttons.
  const next = useSuggestion('run-header')
  if (next) return <RunHeaderNext run={run} now={now} onRefresh={onRefresh} refreshing={refreshing} onRequestRound={onRequestRound}
    onCloseRun={onCloseRun} />
  const s = run.subject
  // CARD-2537: the host link takes the same checked URL as the reference, never the stored one as given.
  const hostUrl = checkedPrUrl(s.repo, s.prNumber, s.url)
  const failed = run.status === 'Failed' ? failedExecution(run) : undefined
  return (
    <Stack gap={6} data-testid="review-run-header">
      <Anchor component={Link} to="/reviews" size="xs" c="dimmed">
        <Group gap={4}>
          <TbArrowLeft size={12} /> Review runs
        </Group>
      </Anchor>
      {/* The title box takes a real basis (not flex 1 = basis 0): with a zero basis the row never wrapped, so the
          stats toolbar kept its full width and squeezed the title to one word per line at 1440 px. */}
      <Group justify="space-between" align="flex-start" wrap="wrap" gap="md">
        <Box style={{ minWidth: 0, flex: '1 1 420px' }}>
          <Group gap={8} wrap="wrap">
            {/* GitHub #286: the reference links to the pull request, with a hover card. */}
            <RunPrRef run={run} full />
            {hostUrl && (
              <Anchor href={hostUrl} target="_blank" rel="noopener noreferrer" size="xs" c="dimmed">
                <Group gap={2} wrap="nowrap">
                  {s.host} <TbExternalLink size={11} />
                </Group>
              </Anchor>
            )}
            <RunStatusBadge status={displayedRunStatus(run)} />
            <QueuePositionBadge run={run} />
            <StageText stage={run.stage} openGate={run.openGate} />
            {run.dryRun && (
              <Tooltip
                multiline
                w={420}
                withArrow
                label={
                  (run.dryRunWrites ?? []).length === 0
                    ? 'Nothing sent to the code host, and nothing recorded yet.'
                    : (run.dryRunWrites ?? []).map((w) => `${w.kind}: ${w.summary}`).join('\n')
                }
                style={{ whiteSpace: 'pre-line' }}
              >
                <Badge size="sm" variant="outline" color="yellow" data-testid="review-run-dry-run">
                  dry run · {(run.dryRunWrites ?? []).length} writes held
                </Badge>
              </Tooltip>
            )}
            {!run.dryRun && (run.dryRunWrites ?? []).some((w) => w.kind === 'promoted') && (
              <Tooltip multiline w={420} withArrow label={(run.dryRunWrites ?? []).map((w) => `${w.kind}: ${w.summary}`).join('\n')} style={{ whiteSpace: 'pre-line' }}>
                <Badge size="sm" variant="outline" color="teal" data-testid="review-run-promoted">
                  promoted from a dry run
                </Badge>
              </Tooltip>
            )}
            {(run.foundByOthers ?? 0) > 0 && (
              <Tooltip label="Review threads opened by other reviewers, imported as findings flagged external" withArrow openDelay={300}>
                <Badge size="sm" variant="outline" color="grape" data-testid="review-run-found-by-others">
                  {run.foundByOthers} found by others
                </Badge>
              </Tooltip>
            )}
            {run.waitingOn && (
              <Badge size="sm" variant="light" color={WAITING_ON_META[run.waitingOn].color}>
                waiting on {WAITING_ON_META[run.waitingOn].label.toLowerCase()}
              </Badge>
            )}
            {/* GitHub #227: why the open gate waits for a person, each check linked with its title. */}
            {run.openGate && (run.openGate.reasonDetails?.length ?? 0) > 0 && (
              <Text size="xs" c="pink.4" data-testid="run-header-gate-reasons">
                {gateReasonsOf(undefined, run.openGate.reasonDetails).map((reason, i) => (
                  <span key={i}>
                    {i > 0 && ' · '}
                    <GateReason reason={reason} runId={run.id} />
                  </span>
                ))}
              </Text>
            )}
          </Group>
          <Text fw={700} size="xl" lh={1.25} mt={2}>
            {s.title}
          </Text>
          <Group gap={10} mt={4} wrap="wrap">
            <PersonChip login={s.authorLogin} displayName={s.authorDisplayName} size="xs" room="wide" />
            <ResolvedAuthorNote subject={s} />
            <Group gap={4} wrap="nowrap">
              <TbGitBranch size={12} color="var(--mantine-color-dimmed)" />
              <Text size="xs" ff="monospace" c="dimmed">
                {s.headRef} → {s.baseRef} @ {shortSha(s.headSha)}
              </Text>
            </Group>
            <Text size="xs" c="dimmed">
              started {fmtAgo(run.startedAt, now)} · updated {fmtAgo(run.updatedAt, now)}
            </Text>
          </Group>
        </Box>
        <Paper withBorder radius="md" p="xs">
          <Group gap="lg" wrap="wrap" align="flex-start">
            <Box data-testid="review-run-round">
              <Text size="10px" c="dimmed" tt="uppercase" fw={700} mb={2}>
                Round
              </Text>
              <RoundPips round={run.round} botOnly={run.botOnlyRounds} />
            </Box>
            <Box>
              <Text size="10px" c="dimmed" tt="uppercase" fw={700} mb={2}>
                Blast
              </Text>
              <BlastMini blast={run.blastRadius} height={22} />
            </Box>
            <Box>
              <Text size="10px" c="dimmed" tt="uppercase" fw={700} mb={2}>
                Cost
              </Text>
              <CostText usd={run.costUsd} split={runCostSplit(run)} size="md" />
              {(run.costSupersededUsd ?? 0) > 0 && (
                <Text size="10px" c="orange" data-testid="review-run-superseded-cost">
                  {fmtCost(run.costSupersededUsd ?? 0)} on superseded rounds
                </Text>
              )}
            </Box>
            <Box maw={220}>
              <Text size="10px" c="dimmed" tt="uppercase" fw={700} mb={2}>
                Models
              </Text>
              <ModelBadges models={run.models} max={5} />
            </Box>
            <ReviewerActivity run={run} />
            <ConfigHashes run={run} />
            <PendingRoundTimer run={run} gate={openHumanGate(run.gates)} />
            <ReviewLatestButton run={run} gate={openHumanGate(run.gates)} />
            <Tooltip multiline w={300} withArrow openDelay={300}
              label="Asks the code host for new commits, comments and checks. It does not re-review by itself unless automatic updates start a round.">
              <Button size="xs" variant="default" leftSection={<TbRefresh size={14} />} loading={refreshing} onClick={onRefresh} data-testid="review-run-refresh">
                Sync from code host
              </Button>
            </Tooltip>
            <ReviewDownloadMenu runId={run.id} target={{}} label="the whole run" variant="button" buttonText="Download artifacts"
              testId="review-run-download" />
            {run.subject.prNumber !== null && !run.dryRun && <ReconcileButton runId={run.id} />}
            {/* GitHub #320: only the fix check, at the current head, with an optional steer. */}
            <CheckFixesButton run={run} />
            {canPublishDryRun(run) && <PublishDryRunButton run={run} />}
            {canPromoteDryRun(run) && <PromoteDryRunButton run={run} />}
            {onRequestRound && !FINISHED_STATUSES.includes(run.status) && (
              <Button size="xs" variant="default" leftSection={<TbMessagePlus size={14} />} onClick={onRequestRound} data-testid="review-run-request-round">
                Request review round
              </Button>
            )}
            <PauseButton run={run} />
            <RunIgnoreControls run={run} />
            {onCloseRun && !FINISHED_STATUSES.includes(run.status) && (
              <Button size="xs" variant="default" color="danger" leftSection={<TbX size={14} />} onClick={onCloseRun} data-testid="review-run-close">
                Close run
              </Button>
            )}
          </Group>
        </Paper>
      </Group>
      {run.status === 'Failed' && (
        <Alert color="danger" variant="light" p={8} icon={<TbAlertTriangle size={16} />} title={<Text size="xs" fw={700}>Run failed{failed ? ` at ${failed.nodeId} (it${failed.iteration})` : ''}</Text>}>
          <Text size="xs">{failed?.summary ?? 'No failed step reported a reason.'} Sync from code host rechecks the same head.</Text>
        </Alert>
      )}
      <PausedBanner run={run} now={now} />
      {/* GitHub #337: while the run waits for CI (or watches it after the approval), each awaited check shows with the code host's description. */}
      {showsChecks(run) && (
        <Paper withBorder p={8} data-testid="review-run-checks-panel">
          <ChecksDetails checks={run.checks ?? null} />
        </Paper>
      )}
      <Group gap={4} wrap="wrap">
        <Text size="xs" c="dimmed">
          Owners:
        </Text>
        {/* GitHub #287: the team the open gate waits on is one highlighted chip among the owners. */}
        <OwnerChips owners={s.owners} source={s.ownersSource} gateTeam={run.openGate?.teamKey ?? null} />
        {s.owners.length > 0 && s.ownersSource && (
          <Text size="xs" c="dimmed">
            from {s.ownersSource}
          </Text>
        )}
        {run.categories.map((c) => (
          <Badge key={c} size="xs" variant="light" color="gray" radius="sm" tt="none">
            {c}
          </Badge>
        ))}
      </Group>
      <RunCostFooter run={run} />
    </Stack>
  )
}
