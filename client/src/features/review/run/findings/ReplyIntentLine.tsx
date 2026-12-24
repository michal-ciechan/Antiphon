import { Box, Button, Checkbox, Group, Select, Stack, Text, TextInput, Textarea } from '@mantine/core'
import { useState } from 'react'
import type { FindingEventDto, InstructionScope, ReplyIntentDto, ReplyIntentOutcome, ReplyJudgementDto, ReplyReadingDto } from '../../../../api/reviewEngine'
import { useSuggestion } from '../../../../shared/suggestions'
import { INSTRUCTION_SCOPE_META, INSTRUCTION_SCOPES, INTENT_META, INTENT_OUTCOMES } from '../../reviewMeta'
import { useCorrectReplyIntent } from '../../useReview'

/** `Wrong direction · standing instruction · scope: repo` */
function describeIntent(intent: ReplyIntentDto): string {
  const parts = [INTENT_META[intent.outcome].label]
  if (intent.standingInstruction && intent.outcome !== 'StandingInstruction') parts.push('standing instruction')
  if (intent.scope) {
    const path = intent.scope === 'Path' && intent.scopePath ? ` ${intent.scopePath}` : ''
    parts.push(`scope: ${INSTRUCTION_SCOPE_META[intent.scope].label}${path}`)
  }
  return parts.join(' · ')
}

function sourceOf(intent: ReplyIntentDto): string {
  if (intent.classifier === 'user') return `corrected by ${intent.correctedBy ?? 'a person'}`
  if (intent.classifier === 'model') return intent.confidence !== null ? `model p ${intent.confidence.toFixed(2)}` : 'model'
  return intent.classifier === 'regex' ? 'regex' : 'regex, model unavailable'
}

const spoken = (outcome: string) => outcome.replace(/_/g, ' ')

function read({ outcome, confidence, model, provider }: ReplyReadingDto): string {
  const score = confidence == null ? '' : ` at ${confidence.toFixed(2)}`
  return `${spoken(outcome)}${score}${model ?? provider ? ` by ${model ?? provider}` : ''}`
}

/** GitHub #388: the reading a second model was asked about, what it said, and which one counts. */
function SecondReading({ judgement }: { judgement: ReplyJudgementDto }) {
  const { first, judge, bar, reason } = judgement
  return (
    <Text size="xs" c="dimmed" style={{ overflowWrap: 'anywhere' }} data-testid="review-reply-second-reading">
      First read as {read(first)}{bar != null && first.confidence != null && first.confidence < bar ? `, under the ${bar.toFixed(2)} bar` : ''}.{' '}
      {judge
        ? <>Second reading: <Text span inherit c="gray.4">{read(judge)}</Text>. {judge.outcome === first.outcome ? 'They agree.' : 'The second one counts.'}</>
        : 'No second reading, so the first one stands.'}
      {reason ? ` ${reason}` : ''}
    </Text>
  )
}

function keepsInstruction(outcome: ReplyIntentOutcome, standing: boolean) {
  return standing || outcome === 'StandingInstruction' || outcome === 'WrongDirection'
}

function CorrectionForm({ runId, findingId, event, intent, onDone }: {
  runId: string
  findingId: string
  event: FindingEventDto
  intent: ReplyIntentDto
  onDone: () => void
}) {
  const correct = useCorrectReplyIntent(runId)
  const [outcome, setOutcome] = useState<ReplyIntentOutcome>(intent.outcome)
  const [standing, setStanding] = useState(intent.standingInstruction)
  const [scope, setScope] = useState<InstructionScope>(intent.scope ?? 'Repo')
  const [scopePath, setScopePath] = useState(intent.scopePath ?? '')
  const [instruction, setInstruction] = useState(intent.instruction ?? '')
  const keeps = keepsInstruction(outcome, standing)
  const save = () =>
    correct.mutate(
      {
        findingId,
        eventId: event.id,
        request: {
          outcome,
          standingInstruction: standing || outcome === 'StandingInstruction',
          instruction: keeps ? instruction.trim() || null : null,
          scope: keeps ? scope : null,
          scopePath: keeps && scope === 'Path' ? scopePath.trim() || null : null,
        },
      },
      { onSuccess: onDone },
    )
  return (
    <Stack gap={4} mt={4} data-testid="review-reply-intent-form">
      <Group gap={6} align="end">
        <Select
          size="xs"
          label="Means"
          aria-label="Means"
          data={[...INTENT_OUTCOMES, ...(INTENT_OUTCOMES.includes(intent.outcome) ? [] : [intent.outcome])].map((o) => ({ value: o, label: INTENT_META[o].label }))}
          value={outcome}
          onChange={(v) => v && setOutcome(v as ReplyIntentOutcome)}
          allowDeselect={false}
          w={210}
        />
        <Checkbox size="xs" label="Standing instruction" checked={standing || outcome === 'StandingInstruction'} onChange={(e) => setStanding(e.currentTarget.checked)} />
      </Group>
      {keeps && (
        <>
          <Group gap={6} align="end">
            <Select
              size="xs"
              label="Applies to"
              aria-label="Applies to"
              data={INSTRUCTION_SCOPES.map((s) => ({ value: s, label: INSTRUCTION_SCOPE_META[s].label }))}
              value={scope}
              onChange={(v) => v && setScope(v as InstructionScope)}
              allowDeselect={false}
              w={130}
            />
            {scope === 'Path' && <TextInput size="xs" label="Path glob" value={scopePath} onChange={(e) => setScopePath(e.currentTarget.value)} placeholder="src/Leasing/**" />}
          </Group>
          <Textarea size="xs" label="Instruction" autosize minRows={2} maxLength={4000} value={instruction} onChange={(e) => setInstruction(e.currentTarget.value)} />
        </>
      )}
      <Group gap={6}>
        <Button size="compact-xs" onClick={save} loading={correct.isPending} data-testid="review-reply-intent-save">
          Save correction
        </Button>
        <Button size="compact-xs" variant="subtle" color="gray" onClick={onDone}>
          Cancel
        </Button>
      </Group>
    </Stack>
  )
}

/**
 * GitHub #190: what a reply on Antiphon's thread was read as (the decision model's classification, or the regexes'), its
 * instruction and scope, and a correction a person can make. A correction is recorded as a learn signal.
 */
export function ReplyIntentLine({ runId, findingId, event }: { runId: string; findingId: string; event: FindingEventDto }) {
  const [editing, setEditing] = useState(false)
  const both = useSuggestion('reply-second-reading')
  const intent = event.intent
  if (!intent) return null
  // A corrected reply keeps the readings on what the classifier said.
  const { judgement, option } = intent.classified ?? intent
  return (
    <Box pl={24} data-testid="review-reply-intent">
      <Group gap={6} wrap="wrap">
        <Text size="xs" c={`${INTENT_META[intent.outcome].color}.4`} fw={600} data-testid="review-reply-intent-label">
          Read as: {describeIntent(intent)}{both && option && !intent.classified ? ` (${spoken(option)})` : ''}
        </Text>
        <Text size="xs" c="dimmed">
          ({sourceOf(intent)})
        </Text>
        {!editing && (
          <Button size="compact-xs" variant="subtle" onClick={() => setEditing(true)} data-testid="review-reply-intent-correct">
            Correct
          </Button>
        )}
      </Group>
      {intent.note && (
        <Text size="xs" c="dimmed" style={{ overflowWrap: 'anywhere' }} data-testid="review-reply-intent-note">
          {intent.pick ? `Classifier answered ${INTENT_META[intent.pick].label.toLowerCase()}. ` : ''}
          {intent.note.replace(/`/g, '')}
        </Text>
      )}
      {both && judgement?.escalated && <SecondReading judgement={judgement} />}
      {intent.instruction && (
        <Text size="xs" c="gray.4" fs="italic" style={{ overflowWrap: 'anywhere' }}>
          Instruction: {intent.instruction}
        </Text>
      )}
      {intent.classified && (
        <Text size="xs" c="dimmed">
          Classifier read: {describeIntent(intent.classified)} ({sourceOf(intent.classified)})
        </Text>
      )}
      {editing && <CorrectionForm runId={runId} findingId={findingId} event={event} intent={intent} onDone={() => setEditing(false)} />}
    </Box>
  )
}
