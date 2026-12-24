import { Box, Button, Checkbox, Group, Select, Stack, Text, TextInput, Textarea } from '@mantine/core'
import { useState } from 'react'
import type { FindingEventDto, InstructionScope, ReplyIntentDto, ReplyIntentOutcome } from '../../../../api/reviewEngine'
import { INSTRUCTION_SCOPE_META, INSTRUCTION_SCOPES, INTENT_META, INTENT_OUTCOMES } from '../../reviewMeta'
import { useSuggestion } from '../../../../shared/suggestions'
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
  const why = useSuggestion('finding-progress')
  const intent = event.intent
  if (!intent) return null
  return (
    <Box pl={24} data-testid="review-reply-intent">
      <Group gap={6} wrap="wrap">
        <Text size="xs" c={`${INTENT_META[intent.outcome].color}.4`} fw={600} data-testid="review-reply-intent-label">
          Read as: {describeIntent(intent)}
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
      {why && intent.note && (
        <Text size="xs" c="dimmed" style={{ overflowWrap: 'anywhere' }} data-testid="review-reply-intent-note">
          {intent.pick ? `Classifier answered ${INTENT_META[intent.pick].label.toLowerCase()}. ` : ''}
          {intent.note.replace(/`/g, '')}
        </Text>
      )}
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
