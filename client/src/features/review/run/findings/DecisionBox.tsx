import { ActionIcon, Box, Button, Group, Paper, Stack, Text, Textarea, Tooltip } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useState } from 'react'
import { TbArrowBackUp, TbCheck, TbDots, TbInfoCircle, TbLock, TbPencil, TbRobot, TbX } from 'react-icons/tb'
import type { GateDecision, ReviewFindingDto, ReviewGateDto, ReviewRunDetailDto, ReviewViewerDto } from '../../../../api/reviewEngine'
import { useRunChange, useSendToFix } from '../../../../api/changes'
import { getApiErrorMessage } from '../../../../api/client'
import { ViaByoaMark } from '../../../byoa/ViaByoaMark'
import { GateAssignment } from '../../components/GateAssignment'
import { GatePasses } from '../../components/GatePasses'
import { PersonChip } from '../../components/PersonChip'
import { SectionLabel } from '../../components/SectionLabel'
import { fmtAgo, personLabel, shortSha } from '../../reviewFormat'
import { useGateDecision, useRespondToFindings, useUndoGate } from '../../useReview'
import { decidedGateLook, decidedLabel, gateDecisions, viewerBlockReason } from '../gateRules'
import { HostApprovalNote } from '../HostApprovalNote'
import { approveProblem, dropResponses, gateRequest, listedDisputes, summarise, type Rulings } from './rulings'

const DECIDED: Record<GateDecision, string> = { Approve: 'Approved', AnotherRound: 'Sent back', Close: 'Closed' }

function Decided({ gate, now }: { gate: ReviewGateDto; now: number }) {
  const undo = useUndoGate(gate.runId)
  const { icon: Icon, color } = decidedGateLook(gate)
  return (
    <Box data-testid="decision-made">
      <Group gap={6} wrap="wrap">
        <Icon size={14} color={`var(--mantine-color-${color}-5)`} data-testid="decision-made-icon" data-color={color} />
        <Text size="xs" fw={700}>{decidedLabel(gate)}</Text>
        {gate.decidedBy && <PersonChip login={gate.decidedBy}
          displayName={gate.decidedBy === gate.assigneeLogin ? gate.assigneeDisplayName : null} size="xs" room="wide" />}
        <ViaByoaMark via={gate.decidedViaByoa} />
        {gate.decidedAt && <Text size="xs" c="dimmed">{fmtAgo(gate.decidedAt, now)}</Text>}
        {gate.earlierApproval?.action === 'kept' && (
          <Tooltip label={gate.earlierApproval.why} multiline maw={300}>
            <Text size="xs" c="dimmed">kept from {gate.earlierApproval.approvedHead.slice(0, 7)} after a small push</Text>
          </Tooltip>
        )}
        {gate.undoneAt && <Text size="xs" c="warning.4">undone by {gate.undoneBy}</Text>}
        {gate.canUndo && (
          <Tooltip label="Works until it is merged">
            <Button size="compact-xs" variant="light" color="gray" ml="auto" leftSection={<TbArrowBackUp size={12} />}
              loading={undo.isPending} onClick={() => undo.mutate(gate.id)}>Undo</Button>
          </Tooltip>
        )}
      </Group>
      {gate.steerPrompt && <Text size="xs" c="gray.4" fs="italic" mt={2}>{gate.steerPrompt}</Text>}
    </Box>
  )
}

/** The overall decision, above the list it sums up. Rulings are recorded with their reasons first, then the decision itself. */
export function DecisionBox({ run, gate, findings, viewer, rulings, onSent, now, phone }: {
  run: ReviewRunDetailDto
  gate: ReviewGateDto
  findings: ReviewFindingDto[]
  viewer: ReviewViewerDto
  rulings: Rulings
  onSent: () => void
  now: number
  phone: boolean
}) {
  const [note, setNote] = useState<string | null>(null)
  const [more, setMore] = useState(!phone)
  const respond = useRespondToFindings(run.id)
  const decide = useGateDecision(run.id)
  const fix = useSendToFix()
  const change = useRunChange(run.id).data
  const blocked = viewerBlockReason(gate)
  const done = gate.status === 'Done'
  const offered = gateDecisions(gate)
  const merge = gate.kind === 'MergeGate'
  const undoable = done ? undefined : run.gates.find((g) => g.canUndo)
  const listed = listedDisputes(gate, findings)
  const disputes = gate.kind === 'DisputedFindings'
  const sum = summarise(findings.filter((f) => !disputes || listed.has(f.key)), rulings, disputes)
  const problem = approveProblem(sum)
  const busy = respond.isPending || decide.isPending || fix.isPending
  const failed = run.checks?.checks.filter((c) => c.state === 'failed').map((c) => c.name) ?? []

  /** The review is already sent back when this runs, so a refusal says that and where to try again. */
  const startAgent = async (findingIds: string[], text: string) => {
    try {
      const result = await fix.mutateAsync({ runId: run.id, request: { findingIds, ...(text ? { note: text } : {}) } })
      notifications.show(result.alreadyRunning
        ? { color: 'warning', title: 'Sent back. An agent was already working on it',
          message: 'It did not get these findings. Send them when it is done.' }
        : { color: 'success', title: 'Sent back, and an agent is on it', message: result.fix.mode === 'resumed'
          ? 'The agent that built this change got the findings you marked Fix.' : 'A new agent got the findings you marked Fix.' })
    } catch (error) {
      notifications.show({ color: 'danger', title: 'Sent back, but no agent started',
        message: `${getApiErrorMessage(error, 'The agent could not start.')} You can try again with “Send agent to fix” at the top of the page.` })
    }
  }

  const send = async (decision: GateDecision, toAgent = false) => {
    try {
      const replies = dropResponses(findings, rulings, listed)
      if (decision !== 'Close' && replies.length > 0) await respond.mutateAsync(replies)
      await decide.mutateAsync({ gateId: gate.id, request: gateRequest(decision, note ?? '', findings, rulings, listed) })
    } catch {
      return // each step shows its own error; the rulings stay so nothing has to be done twice
    }
    if (toAgent) await startAgent(sum.fix.map((f) => f.id), note?.trim() ?? '')
    else notifications.show({ color: 'success', title: disputes ? 'Your rulings are recorded' : DECIDED[decision],
      message: `Recorded as ${personLabel(viewer.login, viewer.displayName)}.` })
    setNote(null)
    onSent()
  }

  const tally = [
    sum.fix.length > 0 && <Text key="fix" span inherit c="danger.4" fw={600}>{sum.fix.length} to fix</Text>,
    sum.drop.length > 0 && <Text key="drop" span inherit c="success.4" fw={600}>{sum.drop.length} let go</Text>,
    sum.missing.length > 0 && <Text key="missing" span inherit c="warning.4" fw={600}>{sum.missing.length} need{sum.missing.length === 1
      ? 's' : ''} your ruling</Text>,
    sum.left.length > 0 && <Text key="left" span inherit c="dimmed">{sum.left.length} left as comments</Text>,
  ].filter(Boolean)
  const mainBack = sum.fix.length > 0
  const noAgent = !mainBack ? 'Mark what must be fixed first'
    : !change ? 'Checking whether an agent can start' : change.canFix ? null : (change.cannotFixReason ?? 'An agent cannot start on this one.')
  const ruledAll = sum.missing.length === 0 && sum.fix.length + sum.drop.length > 0

  return (
    <Paper withBorder p={8} radius="md" data-testid="decision-box"
      style={{ borderTop: `2px solid var(--mantine-color-${done ? decidedGateLook(gate).color : 'pink'}-6)` }}>
      <SectionLabel right={<Text size="10px" c="dimmed">{gate.teamKey ?? 'no team'} · {fmtAgo(gate.openedAt, now)}</Text>}>
        {done ? 'Last decision' : blocked ? 'Needs a decision' : 'Needs your decision'}
      </SectionLabel>
      {done ? <Decided gate={gate} now={now} /> : (
        <Stack gap={6}>
          {undoable && <Decided gate={undoable} now={now} />}
          {(more || blocked) && (
            <>
              <GateAssignment login={gate.assigneeLogin} displayName={gate.assigneeDisplayName} status={gate.status} room="wide" />
              <GatePasses passes={gate.passes} now={now} note={false} />
              <HostApprovalNote note={gate.hostApproval} />
            </>
          )}
          {blocked ? (
            <Group gap={4} wrap="nowrap" align="flex-start" data-testid="decision-blocked">
              <TbLock size={12} style={{ flex: 'none', marginTop: 2 }} />
              <Text size="xs" c="dimmed">{blocked.replace(/\bgate\b/g, 'review')}</Text>
            </Group>
          ) : (
            <>
              <Text size="xs" data-testid="decision-tally">
                {tally.length === 0 ? 'Nothing is open.' : tally.map((t, i) => <span key={i}>{i > 0 && ' · '}{t}</span>)}
              </Text>
              {failed.length > 0 && <Text size="xs" c="danger.4">Failing: {failed.join(', ')}</Text>}
              {disputes ? (
                <Button size="xs" color="pink" disabled={!ruledAll} loading={busy}
                  onClick={() => void send(sum.fix.length > 0 ? 'AnotherRound' : 'Approve')} data-testid="decision-disputes">
                  {ruledAll ? 'Settle' : `Rule on ${sum.missing.map((f) => f.key).join(', ')} first`}
                </Button>
              ) : (
                <>
                  <Group gap={6} wrap="nowrap">
                    {offered.includes('Approve') && (
                      <Tooltip label={problem ?? `Approves ${shortSha(run.subject.headSha)}`}>
                        <Button size="xs" flex={1} color="success" variant={mainBack ? 'light' : 'filled'} px={6}
                          leftSection={<TbCheck size={14} />} data-disabled={!!problem || undefined}
                          aria-disabled={!!problem} loading={busy} onClick={() => { if (!problem) void send('Approve') }}
                            data-testid="decision-approve">
                          {merge ? 'Merge' : 'Approve'}
                        </Button>
                      </Tooltip>
                    )}
                    {offered.includes('AnotherRound') && (
                      <Button size="xs" flex={1} color="warning" variant={mainBack ? 'filled' : 'light'} px={6}
                        leftSection={<TbArrowBackUp size={14} />} loading={busy}
                        onClick={() => void send('AnotherRound')} data-testid="decision-back">
                        {sum.fix.length > 0 ? `Send back ${sum.fix.length}` : 'Send back'}
                      </Button>
                    )}
                    {offered.includes('AnotherRound') && (
                      <Tooltip multiline maw={280} label={noAgent ?? 'Sends it back and starts an agent on the findings you marked Fix'}>
                        <Button size="xs" color="grape" variant="light" px={8} leftSection={<TbRobot size={14} />}
                          styles={phone ? { section: { marginInlineEnd: 0 } } : undefined} aria-disabled={!!noAgent}
                          data-disabled={!!noAgent || undefined} loading={busy} aria-label="Send back to an agent"
                          onClick={() => { if (!noAgent) void send('AnotherRound', true) }} data-testid="decision-agent">
                          {phone ? null : 'To an agent'}
                        </Button>
                      </Tooltip>
                    )}
                    {phone && (
                      <ActionIcon size={30} variant="subtle" color="gray" aria-label="More" aria-expanded={more}
                        onClick={() => setMore((o) => !o)}><TbDots size={16} /></ActionIcon>
                    )}
                  </Group>
                  {problem && <Text size="10px" c="warning.4" data-testid="decision-problem">{problem}</Text>}
                </>
              )}
              {note !== null && (
                <Textarea size="xs" autosize minRows={2} autoFocus aria-label="Note"
                  placeholder="Anything else the author and the next round should know" value={note}
                  onChange={(e) => setNote(e.currentTarget.value)} />
              )}
              {(more || disputes) && <Group gap={2} wrap="wrap" ml={-6}>
                {!disputes && note === null && <Button size="compact-xs" fz={11} variant="subtle" color="gray"
                  leftSection={<TbPencil size={12} />} onClick={() => setNote('')}>Add a note</Button>}
                {offered.includes('Close') && (
                  <Tooltip label={disputes ? 'The findings stay disputed and nobody is asked again'
                    : merge ? 'It stays open and approved' : 'Stops reviewing this pull request'}>
                    <Button size="compact-xs" fz={11} variant="subtle" color="gray" leftSection={<TbX size={12} />} loading={busy}
                      onClick={() => void send('Close')}>
                      {disputes ? 'Leave undecided' : merge ? "Don't merge" : 'Close'}
                    </Button>
                  </Tooltip>
                )}
              </Group>}
              {run.smallPushLines != null && !disputes && !merge && more && (
                <Tooltip multiline w={300}
                  label={`Small is up to ${run.smallPushLines} changed lines since you approved, all pushes together. Every push is still reviewed. `
                    + 'Bringing the branch up to date never asks again. A bigger push withdraws your approval and asks a person again.'}>
                  <Group gap={4} wrap="nowrap" style={{ cursor: 'help' }}>
                    <TbInfoCircle size={11} color="var(--mantine-color-dimmed)" style={{ flex: 'none' }} />
                    <Text size="10px" c="dimmed">Approving also covers small later pushes. A big push asks you again.</Text>
                  </Group>
                </Tooltip>
              )}
            </>
          )}
        </Stack>
      )}
    </Paper>
  )
}
