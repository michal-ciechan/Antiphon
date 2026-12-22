import { Button, Checkbox, Group, Modal, Select, Stack, Text, TextInput, Textarea } from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useState } from 'react'
import { CARD_LIMITS, type CardDto, type CardImportance, type CardUrgency, useUpdateCardContent } from '../../api/boards'
import { getApiErrorMessage, getApiFieldErrors } from '../../api/client'
import { displayIdentifier } from '../../shared/cardIdentifier'
import { usePrivateNotes, type CardFileVisibility } from '../../api/cardFiles'
import { CardFilePolicyText, PRIVATE_NOTES_LABEL } from './CardFilePrivacy'
import { LimitCounter } from './LimitCounter'
import { useEditorName } from './useEditorName'

interface CardEditModalProps {
  boardId: string
  card: CardDto
  onClose: () => void
}

/** Which 422 keys this dialog has an input for. Anything else falls through to a notification. */
const EDITABLE_FIELDS = ['Title', 'Description', 'Alias', 'Importance', 'Urgency', 'DueAt', 'ClearDueAt', 'Labels', 'Reason', 'privateNotes', 'cardFileVisibility', 'requiredPlatform']

/** The comma-separated labels field, both ways. Consistent with the create dialog, deliberately. */
function parseLabels(value: string): string[] {
  return value.split(',').map((label) => label.trim()).filter(Boolean)
}

function sameLabels(a: string[], b: string[]): boolean {
  return a.length === b.length && a.every((label, index) => label === b[index])
}

/**
 * Correcting a card's text — the point of CARD-0019. A card whose title names the wrong bug is
 * worse than no card, and until now the only fix was to close it and write a new one, which
 * scattered the record across two identifiers.
 *
 * Layered over the fullscreen card page as a plain `Modal` (the same `zIndex={400}` as
 * `MoveMenu`'s reason modal), because the header actions group is where every other card-level
 * action already lives.
 *
 * MOUNTED ON OPEN, not toggled: the prefill is `useState` initialisers, so there is no effect to
 * resynchronise and no way for a background refetch of the board to wipe half-typed edits.
 *
 * Only CHANGED fields are sent. The server reads null as "unchanged", so diffing here is what
 * keeps a one-word title fix from also rewriting a 20k description with whatever this dialog
 * happened to have loaded — and what makes the resulting revision read as the correction actually
 * made.
 */
export function CardEditModal({ boardId, card, onClose }: CardEditModalProps) {
  const updateContent = useUpdateCardContent(boardId)
  const editor = useEditorName()
  const [visibility, setVisibility] = useState<CardFileVisibility>(card.cardFileVisibility ?? 'Inherit')
  const [notesOpen, setNotesOpen] = useState(false)
  const [notesDraft, setNotesDraft] = useState<string | undefined>(undefined)
  const notes = usePrivateNotes(card.id, notesOpen)
  const [title, setTitle] = useState(card.title)
  const [alias, setAlias] = useState(card.alias ?? '')
  const [description, setDescription] = useState(card.description)
  const [importance, setImportance] = useState<CardImportance>(card.importance)
  const [urgency, setUrgency] = useState<CardUrgency>(card.urgency)
  const [dueAt, setDueAt] = useState(card.dueAt ? card.dueAt.slice(0, 10) : '')
  const [clearDueAt, setClearDueAt] = useState(false)
  const [labels, setLabels] = useState(card.labels.join(', '))
  const [reason, setReason] = useState('')
  const [platform, setPlatform] = useState<'Any' | 'Windows' | 'Linux'>(card.requiredPlatform ?? 'Any')
  const [fieldErrors, setFieldErrors] = useState<Record<string, string>>({})

  const titleOverLimit = title.length > CARD_LIMITS.title
  const descriptionOverLimit = description.length > CARD_LIMITS.description
  const reasonOverLimit = reason.length > CARD_LIMITS.reason
  const aliasTrimmed = alias.trim()
  const aliasWords = aliasTrimmed === '' ? [] : aliasTrimmed.split(/\s+/)
  const aliasOverWords = aliasWords.length > CARD_LIMITS.aliasWords
  const aliasOverLimit = aliasTrimmed.length > CARD_LIMITS.alias
  const aliasHasNewline = /[\r\n]/.test(alias)
  const canSubmit = reason.trim().length > 0
    && title.trim().length > 0
    && !titleOverLimit
    && !descriptionOverLimit
    && !reasonOverLimit
    && !aliasOverWords
    && !aliasOverLimit
    && !aliasHasNewline
    && (notesDraft === undefined || notesDraft.length <= 20000)

  const submit = () => {
    if (!canSubmit) return
    const nextLabels = parseLabels(labels)
    const currentDue = card.dueAt ? card.dueAt.slice(0, 10) : ''

    setFieldErrors({})
    updateContent.mutate(
      {
        cardId: card.id,
        request: {
          concurrencyToken: card.concurrencyToken,
          reason: reason.trim(),
          ...(notesDraft === undefined ? {} : { privateNotes: notesDraft }),
          ...(visibility === (card.cardFileVisibility ?? 'Inherit') ? {} : { cardFileVisibility: visibility }),
          ...(platform === (card.requiredPlatform ?? 'Any') ? {} : { requiredPlatform: platform }),
          title: title.trim() === card.title ? null : title.trim(),
          description: description.trim() === card.description ? null : description.trim(),
          alias: aliasTrimmed === (card.alias ?? '') ? null : aliasTrimmed,
          importance: importance === card.importance ? null : importance,
          urgency: urgency === card.urgency ? null : urgency,
          dueAt: clearDueAt || dueAt === currentDue ? null : (dueAt || null),
          clearDueAt: clearDueAt && !!card.dueAt,
          labels: sameLabels(nextLabels, card.labels) ? null : nextLabels,
          // Self-reported and never authenticated. The web UI is the operator's surface; agents
          // hit the API directly and name themselves.
          editedBy: editor,
        },
      },
      {
        onSuccess: () => {
          notifications.show({ color: 'green', message: `${card.identifier} updated` })
          onClose()
        },
        onError: (error) => {
          // 422 retains existing PascalCase keys and uses camelCase for privacy fields; keep the
          // notification for what has nowhere to land — a 409, or a key with no field here.
          const fields = getApiFieldErrors(error)
          const mapped = Object.fromEntries(
            Object.entries(fields).filter(([key]) => EDITABLE_FIELDS.includes(key)),
          )
          setFieldErrors(mapped)
          if (Object.keys(mapped).length !== Object.keys(fields).length || Object.keys(fields).length === 0) {
            notifications.show({ color: 'red', message: getApiErrorMessage(error, 'Update failed') })
          }
        },
      },
    )
  }

  return (
    <Modal
      opened
      onClose={onClose}
      title={`Edit ${displayIdentifier(card.identifier)}`}
      zIndex={400}
    >
      <Stack>
        <CardFilePolicyText status={card.cardFileStatus} />
        <Select
          label="Default task platform"
          description="Copied onto each new task. A Windows task can still bypass a Linux runner preference. Editing this does not move a task that already exists."
          value={platform}
          onChange={(value) => setPlatform((value as 'Any' | 'Windows' | 'Linux') ?? 'Any')}
          data={[
            { value: 'Any', label: 'Any' },
            { value: 'Windows', label: 'Windows' },
            { value: 'Linux', label: 'Linux' },
          ]}
          data-testid="card-platform"
        />
        <Text size="xs">Title, description, outcome and archive reasons are public fields on eligible cards.</Text>
        <Select label="Card-file visibility" data={['Inherit', 'Private', 'Public']} value={visibility} error={fieldErrors.cardFileVisibility} onChange={(v) => setVisibility((v as CardFileVisibility) ?? 'Inherit')} />
        <Button variant="subtle" onClick={() => setNotesOpen(!notesOpen)}>{notesOpen ? 'Hide private notes' : 'Edit private notes'}</Button>
        {notesOpen && (notes.isError ? <Text c="red">Private notes could not be read. An unrelated edit leaves them unchanged.</Text> : notes.isPending ? <Text>Loading private notes...</Text> :
          <Textarea label={PRIVATE_NOTES_LABEL} value={notesDraft ?? notes.data.privateNotes ?? ''} onChange={(e) => setNotesDraft(e.currentTarget.value)} error={fieldErrors.privateNotes ?? ((notesDraft?.length ?? 0) > 20000 ? 'Private notes must be at most 20000 characters.' : undefined)} autosize minRows={3} />)}
        <TextInput
          label="Title"
          value={title}
          error={fieldErrors.Title
            ?? (titleOverLimit
              ? `Title must be at most ${CARD_LIMITS.title.toLocaleString()} characters.`
              : undefined)}
          onChange={(event) => setTitle(event.currentTarget.value)}
        />
        <TextInput
          label="Short alias"
          value={alias}
          placeholder="Optional — at most five words"
          description="A stable short label for check notes. Does not replace the title."
          error={fieldErrors.Alias
            ?? (aliasHasNewline
              ? 'Alias must be a single line.'
              : aliasOverWords
                ? `Alias must be at most ${CARD_LIMITS.aliasWords} words.`
                : aliasOverLimit
                  ? `Alias must be at most ${CARD_LIMITS.alias} characters.`
                  : undefined)}
          onChange={(event) => setAlias(event.currentTarget.value)}
        />
        <Textarea
          label="Description"
          value={description}
          autosize
          minRows={4}
          maxRows={14}
          inputWrapperOrder={['label', 'input', 'description', 'error']}
          description={<LimitCounter value={description.length} limit={CARD_LIMITS.description} />}
          error={fieldErrors.Description}
          onChange={(event) => setDescription(event.currentTarget.value)}
        />
        <Select
          label="Importance"
          data={['Low', 'Normal', 'High', 'Critical']}
          value={importance}
          error={fieldErrors.Importance}
          onChange={(value) => setImportance((value as CardImportance) ?? card.importance)}
        />
        <Select
          label="Urgency"
          data={['Normal', 'Soon', 'Now']}
          value={urgency}
          error={fieldErrors.Urgency}
          onChange={(value) => setUrgency((value as CardUrgency) ?? card.urgency)}
        />
        <TextInput
          label="Due"
          type="date"
          value={clearDueAt ? '' : dueAt}
          disabled={clearDueAt}
          error={fieldErrors.DueAt}
          onChange={(event) => setDueAt(event.currentTarget.value)}
        />
        {card.dueAt && (
          <Checkbox
            label="Clear due date"
            checked={clearDueAt}
            onChange={(event) => setClearDueAt(event.currentTarget.checked)}
          />
        )}
        <TextInput
          label="Labels"
          value={labels}
          error={fieldErrors.Labels}
          onChange={(event) => setLabels(event.currentTarget.value)}
        />
        <Textarea
          label="Reason"
          placeholder="Why this card is being corrected"
          withAsterisk
          autosize
          minRows={2}
          value={reason}
          inputWrapperOrder={['label', 'input', 'description', 'error']}
          description={<LimitCounter value={reason.length} limit={CARD_LIMITS.reason} />}
          error={fieldErrors.Reason}
          onChange={(event) => setReason(event.currentTarget.value)}
        />
        <Text size="xs" c="dimmed">
          The superseded text is kept on the card's history with this reason. Nothing is lost.
        </Text>
        <Group justify="flex-end">
          <Button variant="subtle" onClick={onClose}>Cancel</Button>
          <Button onClick={submit} loading={updateContent.isPending} disabled={!canSubmit}>
            Save
          </Button>
        </Group>
      </Stack>
    </Modal>
  )
}
