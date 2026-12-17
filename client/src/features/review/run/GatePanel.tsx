import { Alert, Box, Button, Group, Paper, Radio, Stack, Text, Textarea, Tooltip } from '@mantine/core'
import { prLabel } from '../../../shared/prLinks'
import { notifications } from '@mantine/notifications'
import { useState } from 'react'
import { TbCircleCheck, TbLock } from 'react-icons/tb'
import type { GateDecision, GateReasonDto, ReviewFindingDto, ReviewGateDto, ReviewRunDetailDto, ReviewViewerDto } from '../../../api/reviewEngine'
import { GateReasonList } from '../checks/GateReasons'
import { gateReasonsOf } from '../checks/gateReasonsOf'
import { ExplainBadge } from '../components/ExplainBadge'
import { GatePasses } from '../components/GatePasses'
import { ChecksDetails } from '../components/RunHealthBadge'
import { PersonChip } from '../components/PersonChip'
import { GateKindBadge } from '../components/ReviewBadges'
import { GateAssignment } from '../components/GateAssignment'
import { SectionLabel } from '../components/SectionLabel'
import { fmtAgo, personLabel, shortSha } from '../reviewFormat'
import { useGateDecision } from '../useReview'
import { ViaByoaMark } from '../../byoa/ViaByoaMark'
import { DISPUTE_CHOICE, decisionCopy, gateDecisions, settledPhrase, viewerBlockReason } from './gateRules'
import { HostApprovalNote } from './HostApprovalNote'

/** GitHub #336: the findings a disputed findings gate lists (one reason each). */
function listedFindings(gate: ReviewGateDto): GateReasonDto[] {
  return (gate.reasonDetails ?? []).filter((r) => r.kind === 'disputed-finding' && !!r.findingKey)
}

/** A decided gate: what was decided, by whom (`decidedBy`), when, and the steer. */
function DecidedGate({ gate, now }: { gate: ReviewGateDto; now: number }) {
  const copy = decisionCopy(gate.kind)
  // GitHub #336: a disputed findings gate decided one way for one finding and another way for another, or closed because every
  // finding on it was settled elsewhere.
  const outcomes = new Set(listedFindings(gate).map((r) => r.settled).filter((s) => s === 'upheld' || s === 'kept' || s === 'closed'))
  const superseded = gate.kind === 'DisputedFindings' && !gate.decision && gate.reasons.some((r) => r.startsWith('superseded:'))
  const label = superseded
    ? 'Superseded: every finding on it was settled'
    : outcomes.size > 1
      ? 'Decided finding by finding'
      : gate.decision
        ? (copy[gate.decision]?.label ?? gate.decision)
        : 'Decided'
  return (
    <Stack gap={4} data-testid="review-gate-decided">
      <Group gap={6} wrap="wrap">
        <TbCircleCheck size={14} color="var(--mantine-color-success-5)" />
        <Text size="xs" fw={700}>
          {label}
        </Text>
        {!superseded && (
          <Text size="xs" c="dimmed">
            by
          </Text>
        )}
        {superseded ? null : gate.decidedBy ? (
          <>
            <PersonChip login={gate.decidedBy} displayName={gate.decidedBy === gate.assigneeLogin ? gate.assigneeDisplayName : null} size="xs" room="wide" />
            <ViaByoaMark via={gate.decidedViaByoa} />
          </>
        ) : (
          <Text size="xs" c="dimmed">
            unknown
          </Text>
        )}
        {gate.decidedAt && (
          <Tooltip label={new Date(gate.decidedAt).toLocaleString()}>
            <Text size="xs" c="dimmed">
              {fmtAgo(gate.decidedAt, now)}
            </Text>
          </Tooltip>
        )}
      </Group>
      {gate.steerPrompt && (
        <Text size="xs" c="gray.4" fs="italic">
          Steer: "{gate.steerPrompt}"
        </Text>
      )}
    </Stack>
  )
}

/**
 * GitHub #336: each finding a disputed findings gate lists, with its live status: still disputed (and, on an open gate, a choice for
 * it), or how it was settled, by whom and when (elsewhere, or on this gate).
 */
function DisputedFindingRows({
  gate,
  findings,
  decisions,
  choices,
  onChoose,
  disabled,
  now,
}: {
  gate: ReviewGateDto
  findings: ReviewFindingDto[]
  decisions: GateDecision[]
  choices: Record<string, GateDecision>
  onChoose: (key: string, decision: GateDecision) => void
  disabled: boolean
  now: number
}) {
  const listed = listedFindings(gate)
  if (listed.length === 0) return null
  return (
    <Stack gap={4} mb={6} data-testid="dispute-findings">
      {listed.map((reason) => {
        const key = reason.findingKey!
        const finding = findings.find((f) => f.key === key)
        const waiting = gate.status !== 'Done' && finding?.status === 'Disputed' && !reason.settled
        const settled = settledPhrase(reason.settled) ?? (finding ? (finding.status === 'Disputed' ? 'still disputed' : finding.status.toLowerCase()) : 'removed')
        return (
          <Box key={key} data-testid={`dispute-finding-${key}`}>
            <Text size="xs" fw={600}>
              {key}
              <Text component="span" inherit fw={400} c="dimmed">
                {' · '}
                {finding?.title ?? reason.title ?? ''}
              </Text>
            </Text>
            {waiting ? (
              <Radio.Group value={choices[key] ?? ''} onChange={(v) => onChoose(key, v as GateDecision)} aria-label={`Decision for ${key}`}>
                <Group gap={10} mt={2}>
                  {decisions.map((d) => (
                    <Radio key={d} size="xs" value={d} disabled={disabled} label={DISPUTE_CHOICE[d]} data-testid={`dispute-choice-${key}-${d}`} />
                  ))}
                </Group>
              </Radio.Group>
            ) : (
              <Group gap={4} wrap="wrap" data-testid={`dispute-settled-${key}`}>
                <Text size="xs" c={finding?.status === 'Disputed' && !reason.settled ? 'pink.3' : 'success.4'}>
                  {reason.settled || finding?.status !== 'Disputed' ? `Settled: ${settled}` : settled}
                </Text>
                {reason.settledBy && (
                  <>
                    <Text size="xs" c="dimmed">
                      by
                    </Text>
                    <PersonChip login={reason.settledBy} size="xs" room="wide" />
                  </>
                )}
                {reason.settledAt && (
                  <Tooltip label={new Date(reason.settledAt).toLocaleString()}>
                    <Text size="xs" c="dimmed">
                      {fmtAgo(reason.settledAt, now)}
                    </Text>
                  </Tooltip>
                )}
              </Group>
            )}
          </Box>
        )
      })}
    </Stack>
  )
}

/**
 * Approve / Another round (with a steer) / Close, limited to the gate's `allowedDecisions`, or why
 * the viewer can't decide (`viewerCannotDecideReason`). A decided gate shows who decided it. GitHub #336: on a disputed findings
 * gate each still-disputed finding takes its own choice, and the decision above applies to all of them at once.
 */
export function GatePanel({
  run,
  gate,
  findings,
  viewer,
  now,
}: {
  run: ReviewRunDetailDto
  gate: ReviewGateDto
  findings: ReviewFindingDto[]
  viewer: ReviewViewerDto
  now: number
}) {
  const [decision, setDecision] = useState<GateDecision | null>(null)
  const [choices, setChoices] = useState<Record<string, GateDecision>>({})
  const [steer, setSteer] = useState('')
  const decide = useGateDecision(run.id)
  const done = gate.status === 'Done'
  const blocked = viewerBlockReason(gate)
  const copy = decisionCopy(gate.kind)
  const decisions = gateDecisions(gate)
  const notOffered = (['Approve', 'AnotherRound', 'Close'] as const).filter((d) => !decisions.includes(d))
  const openBlockers = findings.filter((f) => f.severity === 'Blocker' && (f.status === 'Open' || f.status === 'Disputed' || f.status === 'WillFix'))
  const dispute = gate.kind === 'DisputedFindings'
  const mergeGate = gate.kind === 'MergeGate'
  const viewerName = personLabel(viewer.login, viewer.displayName)
  // GitHub #336: the listed findings still waiting for a decision, and the choice for each (its own, else "apply to all").
  const waitingKeys = dispute
    ? listedFindings(gate)
        .filter((r) => !r.settled && findings.find((f) => f.key === r.findingKey)?.status === 'Disputed')
        .map((r) => r.findingKey!)
    : []
  const chosen = Object.fromEntries(
    waitingKeys.map((k) => [k, choices[k] ?? decision]).filter((e): e is [string, GateDecision] => !!e[1]),
  )
  const perFinding = new Set(Object.values(chosen)).size > 1
  const effective = decision ?? (Object.values(chosen)[0] as GateDecision | undefined) ?? null
  const ready = !!effective && (!dispute || waitingKeys.every((k) => !!chosen[k]))

  const applyToAll = (d: GateDecision) => {
    setDecision(d)
    if (dispute) setChoices(Object.fromEntries(waitingKeys.map((k) => [k, d])))
  }

  const submit = () => {
    if (!effective || !ready) return
    const findingsChosen = dispute && Object.keys(chosen).length > 0 ? { findings: chosen } : {}
    decide.mutate(
      {
        gateId: gate.id,
        request: { decision: effective, ...findingsChosen, ...(effective === 'AnotherRound' && !dispute && steer.trim() ? { steerPrompt: steer.trim() } : {}) },
      },
      {
        onSuccess: () => {
          notifications.show({
            color: 'success',
            title: perFinding ? 'Decided finding by finding: recorded' : `${copy[effective].label}: recorded`,
            message: `Gate on ${prLabel(run.subject.repo, run.subject.prNumber, false)} decided as ${viewerName}.`,
          })
          setDecision(null)
          setChoices({})
          setSteer('')
        },
      },
    )
  }

  const buttonLabel =
    dispute && perFinding
      ? `Decide ${Object.keys(chosen).length} findings`
      : dispute && effective && !ready
        ? 'Pick a decision for every finding'
        : decision === 'Approve' && mergeGate
          ? `Merge ${shortSha(run.subject.headSha)}`
          : decision === 'Approve' && !dispute
            ? `Approve ${shortSha(run.subject.headSha)}`
            : decision === 'AnotherRound' && !dispute
              ? `Start round ${run.round + 1}${steer.trim() ? ' with steer' : ''}`
              : effective
                ? copy[effective].label
                : 'Pick a decision'

  return (
    <Paper withBorder p="xs" radius="md" data-testid="review-gate-panel" style={{ borderTop: `2px solid var(--mantine-color-${done ? 'success' : 'pink'}-6)` }}>
      <SectionLabel right={<GateKindBadge kind={gate.kind} />}>{done ? 'Last gate decision' : 'Gate decision'}</SectionLabel>
      <Group gap={4} mb={4} wrap="wrap">
        <Text size="xs" c="dimmed">
          Opened {fmtAgo(gate.openedAt, now)} · {gate.teamKey ?? 'no team'} ·
        </Text>
        {/* GitHub #287: the assignment said once (no "Unassigned" chip beside an UNASSIGNED badge). */}
        <GateAssignment login={gate.assigneeLogin} displayName={gate.assigneeDisplayName} status={gate.status} room="wide" />
      </Group>
      <Box mb={4}>
        <GatePasses passes={gate.passes} now={now} note={!done} />
      </Box>
      {gate.hostApproval && (
        <Box mb={4}>
          <HostApprovalNote note={gate.hostApproval} />
        </Box>
      )}
      <Box mb={6}>
        <GateReasonList reasons={gateReasonsOf(gate.reasons, gate.reasonDetails)} runId={run.id} />
      </Box>
      {dispute && (
        <DisputedFindingRows
          gate={gate}
          findings={findings}
          decisions={decisions}
          choices={chosen}
          onChoose={(key, d) => setChoices((c) => ({ ...c, [key]: d }))}
          disabled={!!blocked}
          now={now}
        />
      )}
      {/* GitHub #300: the gate does not wait on CI, but the approver sees where the required checks stand on the head. */}
      {!done && (
        <Box mb={6} data-testid="review-gate-checks">
          <ChecksDetails checks={run.checks ?? null} />
        </Box>
      )}
      {done ? (
        <DecidedGate gate={gate} now={now} />
      ) : (
        <>
          {!dispute &&
            !mergeGate &&
            (openBlockers.length > 0 ? (
              <Alert color="danger" variant="light" p={6} mb={6} icon={<TbLock size={14} />} title={<Text size="xs" fw={700}>Bot approval blocked: {openBlockers.length} open blocker{openBlockers.length === 1 ? '' : 's'}</Text>}>
                <Text size="xs">
                  {openBlockers.map((f) => f.key).join(', ')} · the bot never approves while a blocker is open. A human approve here records it as accepted risk.
                </Text>
              </Alert>
            ) : (
              <Text size="xs" c="success.4" mb={6}>
                No open blockers.
              </Text>
            ))}
          {dispute && waitingKeys.length > 1 && (
            <Text size="xs" fw={600} mb={4}>
              Apply to all
            </Text>
          )}
          <Radio.Group value={decision ?? ''} onChange={(v) => applyToAll(v as GateDecision)}>
            <Stack gap={6}>
              {decisions.map((d) => (
                <Radio
                  key={d}
                  size="xs"
                  value={d}
                  disabled={!!blocked}
                  label={copy[d].label}
                  description={
                    d === 'Approve' && !dispute && !mergeGate && openBlockers.length > 0
                      ? `${copy[d].description} ${openBlockers.length} open blocker${openBlockers.length === 1 ? '' : 's'} recorded as accepted risk by you.`
                      : copy[d].description
                  }
                />
              ))}
            </Stack>
          </Radio.Group>
          {notOffered.length > 0 && (
            <Text size="10px" c="dimmed" mt={4}>
              Not offered on this gate: {notOffered.map((d) => copy[d].label.toLowerCase()).join(', ')}.
            </Text>
          )}
          {decision === 'AnotherRound' && !blocked && !dispute && (
            <Textarea
              mt={6}
              size="xs"
              autosize
              minRows={2}
              label={<Text size="xs">Steer prompt (optional; shared prefix "Human steer from {viewerName}: …")</Text>}
              placeholder="e.g. Recheck F3 against the transaction isolation in UnitOfWorkMiddleware; skip style nits this round."
              value={steer}
              onChange={(e) => setSteer(e.currentTarget.value)}
            />
          )}
          {blocked ? (
            <Box mt={8}>
              <Tooltip multiline w={300} label={blocked}>
                <Box>
                  <Button size="xs" fullWidth disabled leftSection={<TbLock size={12} />}>
                    Decide gate
                  </Button>
                </Box>
              </Tooltip>
              <Text size="xs" c="dimmed" mt={4} fs="italic" data-testid="review-gate-blocked">
                {blocked}
              </Text>
            </Box>
          ) : (
            <Button
              mt={8}
              size="xs"
              fullWidth
              color={perFinding ? 'pink' : effective === 'Approve' ? 'success' : effective === 'Close' ? 'gray' : 'pink'}
              disabled={!ready}
              loading={decide.isPending}
              onClick={submit}
              data-testid="review-gate-decide"
            >
              {buttonLabel}
            </Button>
          )}
        </>
      )}
      {run.needsHumanApproval && !dispute && !mergeGate && (
        <ExplainBadge
          mt={6}
          size="xs"
          variant="outline"
          color="pink"
          tt="none"
          label="human approval is sticky for the rest of this PR"
          hint="A round on this PR needed a human, so every later round needs one too. The bot won't approve this PR on its own."
          title="Human approval is sticky"
          testId="review-sticky-approval"
        >
          <Text size="xs">
            A round on this PR needed a human to approve it (the reasons are listed above). From now on, every clean round on this PR waits for a
            human as well, even if those reasons no longer apply. The bot won't approve this PR on its own.
          </Text>
          <Text size="xs">
            <b>Comes back to you:</b> after a new push by the author (the push withdraws the approval and starts a new round), or when the base
            branch moves in a way the drift check says could affect this PR.
          </Text>
          <Text size="xs">
            <b>Doesn't need you again:</b> bringing the branch up to date with the base when the drift check says the base changes can't affect
            it. The approval carries forward to the new head.
          </Text>
          <Text size="xs" c="dimmed">
            Why: so the bot can't quietly approve a later version of a change that once needed a person.
          </Text>
        </ExplainBadge>
      )}
    </Paper>
  )
}
