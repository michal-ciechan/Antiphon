import { useMemo, useState } from 'react'
import { useSearchParams } from 'react-router'
import {
  ActionIcon,
  Alert,
  Badge,
  Button,
  Checkbox,
  Group,
  Modal,
  NumberInput,
  Paper,
  SegmentedControl,
  Select,
  Stack,
  Switch,
  Table,
  Text,
  TextInput,
  Textarea,
  Title,
} from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { TbHistory, TbPencil, TbPlayerPlay, TbPlus, TbTrash } from 'react-icons/tb'
import { getApiErrorMessage } from '../../api/client'
import { useAgentList } from '../../api/agents'
import { useBoards } from '../../api/boards'
import {
  formatNextLocal,
  useCreateSchedule,
  useDeleteSchedule,
  useEditSchedule,
  useFireScheduleNow,
  useMarkFireSeen,
  usePreviewSchedule,
  useScheduleDetail,
  useSchedules,
  useScheduleTriggers,
  type ScheduleDto,
  type ScheduleFireDto,
  type ScheduleFilters,
  type ScheduleFireOutcome,
  type ScheduleKind,
  type SchedulePreviewDto,
  type ScheduleTriggerEvent,
} from '../../api/schedules'
import { EMPTY_FORM, createBody, formFromRow, patchBody, targetText, type ScheduleForm, type Timing } from './scheduleForm'
import { PhoneTable } from '../../shared/PhoneTable'
import { usePhoneSuggestion } from '../../shared/usePhone'

const KINDS: ScheduleKind[] = ['Prompt', 'Card', 'Delegate', 'ReviewRun', 'Command']
/** Misfires and refusals stand out in the history. */
const BAD: ScheduleFireOutcome[] = ['Failed', 'Refused', 'SkippedLate', 'SkippedNoSession', 'SkippedTargetGone', 'CommandFailed']

function outcomeColor(outcome: ScheduleFireOutcome): string {
  if (BAD.includes(outcome)) return 'red'
  return outcome === 'CommandChanged' ? 'blue' : 'gray'
}

function formatDuration(ms: number): string {
  const seconds = Math.max(0, Math.round(ms / 1000))
  if (seconds < 60) return `${seconds}s`
  const minutes = Math.floor(seconds / 60)
  return minutes < 60 ? `${minutes}m${String(seconds % 60).padStart(2, '0')}s` : `${Math.floor(minutes / 60)}h${String(minutes % 60).padStart(2, '0')}m`
}

function creatorText(row: ScheduleDto): string {
  const who = row.createdBy ?? row.creatorLogin ?? 'unknown'
  return row.creatorKind && row.creatorKind !== 'Person' ? `${who} (${row.creatorKind})` : who
}

/**
 * GitHub #185: every schedule, of every kind, on one page: filters by agent, card, board, owner and kind; next fires and
 * history (misfires and refusals included); create and edit for every kind with the spend preview; enable, disable,
 * fire now and remove.
 */
export function SchedulesPage() {
  const phone = usePhoneSuggestion('phone-wide')
  const [filters, setFilters] = useState<ScheduleFilters>({})
  const list = useSchedules(filters)
  const agents = useAgentList()
  const boards = useBoards()
  const edit = useEditSchedule()
  const fireNow = useFireScheduleNow()
  const remove = useDeleteSchedule()
  const [editing, setEditing] = useState<ScheduleDto | 'new' | null>(null)
  // GitHub #257: a Needs me item links to /schedules?schedule=<id>: that schedule's history opens.
  const [searchParams] = useSearchParams()
  const [history, setHistory] = useState<string | null>(() => searchParams.get('schedule'))

  const agentOptions = useMemo(
    () => (agents.data ?? []).map((a) => ({ value: a.id, label: a.name })),
    [agents.data],
  )
  const boardOptions = useMemo(
    () => (boards.data ?? []).map((b) => ({ value: b.id, label: b.name })),
    [boards.data],
  )
  const rows = list.data?.schedules ?? []
  const fail = (what: string) => (error: unknown) =>
    notifications.show({ color: 'red', message: getApiErrorMessage(error, what) })

  return (
    <Stack gap="md" p="md" data-testid="schedules-page">
      <Group justify="space-between">
        <Title order={2}>Schedules</Title>
        <Button leftSection={<TbPlus size={16} />} onClick={() => setEditing('new')}>
          New schedule
        </Button>
      </Group>

      <Group gap="sm" align="flex-end" wrap="wrap" style={phone ? { display: 'grid', gridTemplateColumns: '1fr 1fr' } : undefined}>
        <Select
          label="Agent"
          placeholder="any"
          clearable
          searchable
          data={agentOptions}
          value={filters.agentId ?? null}
          onChange={(v) => setFilters((f) => ({ ...f, agentId: v ?? undefined }))}
        />
        <TextInput
          label="Card"
          placeholder="CARD-0123"
          value={filters.cardId ?? ''}
          onChange={(e) => {
            const value = e.currentTarget.value
            setFilters((f) => ({ ...f, cardId: value || undefined }))
          }}
        />
        <Select
          label="Board"
          placeholder="any"
          clearable
          data={boardOptions}
          value={filters.boardId ?? null}
          onChange={(v) => setFilters((f) => ({ ...f, boardId: v ?? undefined }))}
        />
        <TextInput
          label="Owner"
          placeholder="login"
          value={filters.owner ?? ''}
          onChange={(e) => {
            const value = e.currentTarget.value
            setFilters((f) => ({ ...f, owner: value || undefined }))
          }}
        />
        <Select
          label="Kind"
          placeholder="any"
          clearable
          data={KINDS}
          value={filters.kind ?? null}
          onChange={(v) => setFilters((f) => ({ ...f, kind: (v as ScheduleKind | null) ?? undefined }))}
        />
      </Group>

      {list.error && <Alert color="red">{getApiErrorMessage(list.error, 'Could not load schedules')}</Alert>}
      {!list.isLoading && rows.length === 0 && (
        <Text size="sm" c="dimmed">
          No schedules match.
        </Text>
      )}

      {rows.length > 0 && (
        <PhoneTable phone={{ rows: ['rest', 'fit', { as: 'rest', order: 1 }, { as: 'line', order: 3 }, { as: 'fit', order: 2 },
          { as: 'grow', order: 4 }, { as: 'fit', order: 4 }] }} striped highlightOnHover data-testid="schedules-table">
          <Table.Thead>
            <Table.Tr>
              <Table.Th>Name</Table.Th>
              <Table.Th>Kind</Table.Th>
              <Table.Th>Target</Table.Th>
              <Table.Th>When</Table.Th>
              <Table.Th>Last</Table.Th>
              <Table.Th>Owner</Table.Th>
              <Table.Th />
            </Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {rows.map((row) => (
              <ScheduleRow
                key={row.id}
                row={row}
                showHistory={history === row.id}
                onHistory={() => setHistory((current) => (current === row.id ? null : row.id))}
                onToggle={() =>
                  edit.mutate(
                    { id: row.id, body: { concurrencyToken: row.concurrencyToken, enabled: !row.enabled } },
                    { onError: fail('Could not change the schedule (a spending schedule needs its preview accepted: edit it)') },
                  )
                }
                onFire={() => fireNow.mutate(row.id, { onError: fail('Could not fire the schedule') })}
                onEdit={() => setEditing(row)}
                onDelete={() => {
                  if (!window.confirm(`Delete schedule "${row.name}"? This cannot be undone.`)) return
                  remove.mutate(row.id, { onError: fail('Could not delete the schedule') })
                }}
              />
            ))}
          </Table.Tbody>
        </PhoneTable>
      )}

      <Modal
        opened={editing !== null}
        onClose={() => setEditing(null)}
        title={editing === 'new' ? 'New schedule' : 'Edit schedule'}
        size="lg"
      >
        {editing !== null && (
          <ScheduleEditor
            row={editing === 'new' ? null : editing}
            agentOptions={agentOptions}
            onDone={() => setEditing(null)}
          />
        )}
      </Modal>
    </Stack>
  )
}

function ScheduleRow(props: {
  row: ScheduleDto
  showHistory: boolean
  onHistory: () => void
  onToggle: () => void
  onFire: () => void
  onEdit: () => void
  onDelete: () => void
}) {
  const { row } = props
  const next = formatNextLocal(row)
  return (
    <>
      <Table.Tr data-testid={`schedule-${row.id}`}>
        <Table.Td>
          <Text size="sm" fw={600}>
            {row.name}
          </Text>
        </Table.Td>
        <Table.Td>
          <Badge variant="light">{row.kind}</Badge>
        </Table.Td>
        <Table.Td>
          <Text size="sm">{targetText(row)}</Text>
        </Table.Td>
        <Table.Td>
          <Text size="xs">{row.repeatDescription}</Text>
          <Text size="xs" c="dimmed">
            {next ? `next ${next}` : row.repeat === 'Event' ? 'waiting for the event' : 'no next fire'}
            {row.waitForIdle ? ' · when idle' : ''}
            {row.skipIfActive ? ' · only if quiet' : ''}
          </Text>
        </Table.Td>
        <Table.Td>
          {row.lastOutcome && (
            <Badge size="sm" variant="light" color={outcomeColor(row.lastOutcome)} title={row.lastOutcomeDetail ?? ''}>
              {row.lastOutcome}
            </Badge>
          )}
        </Table.Td>
        <Table.Td>
          <Text size="xs">{creatorText(row)}</Text>
          {row.creatorEndNote && (
            <Text size="xs" c={row.enabled ? 'blue' : 'orange'} data-testid={`creator-end-${row.id}`}>
              {row.creatorEndNote}
            </Text>
          )}
        </Table.Td>
        <Table.Td>
          <Group gap={4} wrap="nowrap">
            <Switch size="sm" checked={row.enabled} aria-label={`Enable ${row.name}`} onChange={props.onToggle} />
            <ActionIcon variant="subtle" aria-label={`Fire ${row.name} now`} onClick={props.onFire}>
              <TbPlayerPlay size={15} />
            </ActionIcon>
            <ActionIcon variant="subtle" aria-label={`History of ${row.name}`} onClick={props.onHistory}>
              <TbHistory size={15} />
            </ActionIcon>
            <ActionIcon variant="subtle" aria-label={`Edit ${row.name}`} onClick={props.onEdit}>
              <TbPencil size={15} />
            </ActionIcon>
            <ActionIcon variant="subtle" color="red" aria-label={`Delete ${row.name}`} onClick={props.onDelete}>
              <TbTrash size={15} />
            </ActionIcon>
          </Group>
        </Table.Td>
      </Table.Tr>
      {props.showHistory && (
        <Table.Tr>
          <Table.Td colSpan={7}>
            <ScheduleHistory id={row.id} />
          </Table.Td>
        </Table.Tr>
      )}
    </>
  )
}

/** The schedule's last fires, misfires and refusals in red, with the event that armed each event fire. */
function ScheduleHistory({ id }: { id: string }) {
  const detail = useScheduleDetail(id)
  const fires = detail.data?.fires ?? []
  if (detail.isLoading) return <Text size="xs">Loading…</Text>
  if (fires.length === 0) return <Text size="xs" c="dimmed">No fires yet.</Text>
  return (
    <Stack gap={2} data-testid={`schedule-history-${id}`}>
      {fires.map((fire) => (
        <Stack key={fire.id} gap={2}>
          <Group gap="xs" wrap="nowrap">
            <Text size="xs" w={60}>
              #{fire.fireNumber}
            </Text>
            <Badge size="xs" variant="light" color={outcomeColor(fire.outcome)}>
              {fire.outcome}
            </Badge>
            <Text size="xs" c="dimmed">
              {new Date(fire.claimedAt).toLocaleString()}
              {fire.manual ? ' · fired by hand' : ''}
              {fire.event?.['event.kind'] ? ` · on ${fire.event['event.kind']} ${fire.event['event.subject'] ?? ''}` : ''}
            </Text>
            <Text size="xs">{fire.detail}</Text>
          </Group>
          {(fire.commandSha || fire.commandRun) && <CommandFire scheduleId={id} fire={fire} />}
        </Stack>
      ))}
    </Stack>
  )
}

/** GitHub #257: a Command fire: the commit it ran at, where, how it ended, its report links and log tail, and "Got it". */
function CommandFire({ scheduleId, fire }: { scheduleId: string; fire: ScheduleFireDto }) {
  const seen = useMarkFireSeen()
  const run = fire.commandRun
  const notice = fire.outcome === 'CommandChanged' || fire.outcome === 'CommandFailed'
  return (
    <Stack gap={2} pl={68} data-testid={`command-fire-${fire.fireNumber}`}>
      <Text size="xs" c="dimmed">
        {fire.commandSha ? `at ${fire.commandSha.slice(0, 10)}` : ''}
        {run ? ` · on ${run.where}` : ''}
        {run?.exitCode != null ? ` · exit ${run.exitCode}` : ''}
        {run?.timedOut ? ' · timed out' : ''}
        {run ? ` · ${formatDuration(run.durationMs)}` : ''}
        {run?.display ? ` · ${run.display}` : ''}
      </Text>
      {run?.links.map((link) => (
        <Text key={link} size="xs" component="a" href={link} target="_blank" rel="noreferrer" c="blue">
          {link}
        </Text>
      ))}
      {run && run.logTail.length > 0 && (
        <details>
          <summary style={{ fontSize: 12, cursor: 'pointer' }}>Log tail</summary>
          <pre style={{ fontSize: 11, whiteSpace: 'pre-wrap', margin: 0 }}>{run.logTail}</pre>
        </details>
      )}
      {notice && (
        <Group gap="xs">
          {fire.seenAt ? (
            <Text size="xs" c="dimmed">
              seen by {fire.seenBy ?? 'someone'}
            </Text>
          ) : (
            <Button
              size="compact-xs"
              variant="light"
              loading={seen.isPending}
              onClick={() =>
                seen.mutate(
                  { id: scheduleId, fireNumber: fire.fireNumber },
                  { onError: (error) => notifications.show({ color: 'red', message: getApiErrorMessage(error, 'Could not mark the run seen') }) },
                )
              }
            >
              Got it
            </Button>
          )}
        </Group>
      )}
    </Stack>
  )
}

function ScheduleEditor({
  row,
  agentOptions,
  onDone,
}: {
  row: ScheduleDto | null
  agentOptions: { value: string; label: string }[]
  onDone: () => void
}) {
  const [form, setForm] = useState<ScheduleForm>(() => (row ? formFromRow(row) : EMPTY_FORM))
  const [preview, setPreview] = useState<SchedulePreviewDto | null>(null)
  const [acceptSpend, setAcceptSpend] = useState(false)
  const previewing = usePreviewSchedule()
  const create = useCreateSchedule()
  const edit = useEditSchedule()
  const triggers = useScheduleTriggers()
  const set = <K extends keyof ScheduleForm>(key: K, value: ScheduleForm[K]) => {
    setForm((f) => ({ ...f, [key]: value }))
    setPreview(null)
    setAcceptSpend(false)
  }
  const trigger = triggers.data?.triggers.find((t) => t.event === form.triggerEvent)
  const spends = preview !== null && preview.spend !== 'none'
  const fail = (what: string) => (error: unknown) =>
    notifications.show({ color: 'red', message: getApiErrorMessage(error, what) })

  const onPreview = () =>
    previewing.mutate(createBody(form, false), { onSuccess: setPreview, onError: fail('Could not preview the schedule') })
  const onSave = () => {
    if (row) {
      edit.mutate({ id: row.id, body: patchBody(form, row, acceptSpend) }, { onSuccess: onDone, onError: fail('Could not save the schedule') })
    } else {
      create.mutate(createBody(form, acceptSpend), { onSuccess: onDone, onError: fail('Could not create the schedule') })
    }
  }

  return (
    <Stack gap="sm" data-testid="schedule-editor">
      <TextInput label="Name" placeholder="optional" value={form.name} onChange={(e) => set('name', e.currentTarget.value)} />
      <SegmentedControl
        value={form.kind}
        disabled={row !== null}
        onChange={(v) => {
          const kind = v as ScheduleKind
          set('kind', kind)
          // GitHub #257: a command skips a fire while the previous run is open unless overlap is asked for.
          if (kind === 'Command') set('skipIfPreviousOpen', true)
        }}
        data={KINDS.map((k) => ({ label: k, value: k }))}
      />

      {form.kind === 'Prompt' && (
        <>
          <Select
            label="Agent"
            searchable
            disabled={row !== null}
            data={agentOptions}
            value={form.agent || null}
            onChange={(v) => set('agent', v ?? '')}
          />
          <Textarea
            label="Prompt"
            description={form.timing === 'Event' ? 'Use the event fields, e.g. {{task.result}}' : undefined}
            minRows={3}
            value={form.promptText}
            onChange={(e) => set('promptText', e.currentTarget.value)}
          />
        </>
      )}
      {form.kind === 'Card' && (
        <Group grow>
          <TextInput label="Card" placeholder="CARD-0123" disabled={row !== null} value={form.cardId} onChange={(e) => set('cardId', e.currentTarget.value)} />
          <Select label="Move to" data={['Backlog', 'InProgress', 'Review']} value={form.targetStatus} onChange={(v) => set('targetStatus', v ?? 'InProgress')} />
          <Select label="Start" data={['None', 'Release', 'Spawn']} value={form.start} disabled={row !== null} onChange={(v) => set('start', v ?? 'None')} />
        </Group>
      )}
      {form.kind === 'Delegate' && (
        <>
          <Group grow>
            <TextInput label="Role" value={form.role} onChange={(e) => set('role', e.currentTarget.value)} />
            <TextInput label="Working directory" value={form.workingDirectory} onChange={(e) => set('workingDirectory', e.currentTarget.value)} />
          </Group>
          <Textarea label="Task goal" minRows={3} value={form.goal} onChange={(e) => set('goal', e.currentTarget.value)} />
        </>
      )}
      {form.kind === 'Command' && (
        <Stack gap={4}>
          <Group grow>
            <TextInput label="Repo" placeholder="owner/name" value={form.repo} onChange={(e) => set('repo', e.currentTarget.value)} />
            <TextInput label="Command" placeholder="a name from .antiphon/commands.yaml" value={form.command} onChange={(e) => set('command', e.currentTarget.value)} />
            <TextInput label="Runs on" description="server, any, or a runner id" value={form.runner} onChange={(e) => set('runner', e.currentTarget.value)} />
          </Group>
          <Text size="xs" c="dimmed">
            Each fire runs the command as the repo declares it at its default branch head. Only admins can make Command schedules.
          </Text>
        </Stack>
      )}
      {form.kind === 'ReviewRun' && (
        <Group grow>
          <TextInput label="Repo" placeholder="owner/name" value={form.repo} onChange={(e) => set('repo', e.currentTarget.value)} />
          <NumberInput label="PR" value={form.prNumber} onChange={(v) => set('prNumber', typeof v === 'number' ? v : '')} />
          <TextInput label="Base (local)" value={form.baseSha} onChange={(e) => set('baseSha', e.currentTarget.value)} />
          <TextInput label="Head (local)" value={form.headSha} onChange={(e) => set('headSha', e.currentTarget.value)} />
          <Checkbox label="Dry run" checked={form.dryRun} onChange={(e) => set('dryRun', e.currentTarget.checked)} />
        </Group>
      )}

      <SegmentedControl
        value={form.timing}
        onChange={(v) => set('timing', v as Timing)}
        data={[
          { label: 'In…', value: 'In' },
          { label: 'At', value: 'Once' },
          { label: 'Every', value: 'Interval' },
          { label: 'Daily', value: 'Daily' },
          { label: 'On event', value: 'Event' },
        ]}
      />
      {form.timing === 'In' && (
        <NumberInput label="Minutes from now" min={1} value={form.inMinutes} onChange={(v) => set('inMinutes', Number(v) || 1)} />
      )}
      {form.timing === 'Once' && (
        <TextInput label="Fire at" type="datetime-local" value={form.fireAt} onChange={(e) => set('fireAt', e.currentTarget.value)} />
      )}
      {form.timing === 'Interval' && (
        <NumberInput label="Every minutes" min={1} value={form.everyMinutes} onChange={(v) => set('everyMinutes', Number(v) || 1)} />
      )}
      {form.timing === 'Daily' && (
        <TextInput label="At local (HH:mm)" value={form.atLocal} onChange={(e) => set('atLocal', e.currentTarget.value)} />
      )}
      {form.timing === 'Event' && (
        <Stack gap={4}>
          <Group grow>
            <Select
              label="When"
              data={(triggers.data?.triggers ?? []).map((t) => ({ value: t.event, label: t.event }))}
              value={form.triggerEvent}
              onChange={(v) => set('triggerEvent', (v as ScheduleTriggerEvent | null) ?? 'TaskFinished')}
            />
            <TextInput label="Subject" placeholder={trigger?.subject} value={form.triggerSubject} onChange={(e) => set('triggerSubject', e.currentTarget.value)} />
            <TextInput label="Filter" placeholder={trigger?.filter ?? ''} value={form.triggerFilter} onChange={(e) => set('triggerFilter', e.currentTarget.value)} />
          </Group>
          {trigger && (
            <Text size="xs" c="dimmed">
              {trigger.description} Fields: {trigger.fields.map((f) => `{{${f}}}`).join(', ')}
              {trigger.live ? '' : ' (not raised yet)'}
            </Text>
          )}
          <Checkbox label="Only the first time" checked={form.triggerOnce} onChange={(e) => set('triggerOnce', e.currentTarget.checked)} />
        </Stack>
      )}

      <Group gap="md">
        {form.kind === 'Prompt' && (
          <>
            <Checkbox label="Wait until the agent is idle" checked={form.waitForIdle} onChange={(e) => set('waitForIdle', e.currentTarget.checked)} />
            <Checkbox label="Skip if the session was active" checked={form.skipIfActive} onChange={(e) => set('skipIfActive', e.currentTarget.checked)} />
          </>
        )}
        <Checkbox label="Skip while the previous fire is open" checked={form.skipIfPreviousOpen} onChange={(e) => set('skipIfPreviousOpen', e.currentTarget.checked)} />
        <Checkbox label="Hand over when my task or key ends" checked={form.handOver} onChange={(e) => set('handOver', e.currentTarget.checked)} />
      </Group>

      {preview && (
        <Paper withBorder p="xs" data-testid="schedule-preview">
          <Text size="sm">{preview.effect}</Text>
          <Text size="sm" fw={600} c={spends ? 'orange' : undefined}>
            Spend: {preview.spend}
          </Text>
          {preview.nextOccurrences.map((o) => (
            <Text key={o.utc} size="xs" c="dimmed">
              next {o.local}
            </Text>
          ))}
          {preview.warnings.map((w) => (
            <Text key={w} size="xs" c="orange">
              {w}
            </Text>
          ))}
          {spends && (
            <Checkbox mt="xs" label="I accept this spend" checked={acceptSpend} onChange={(e) => setAcceptSpend(e.currentTarget.checked)} />
          )}
        </Paper>
      )}

      <Group justify="flex-end">
        <Button variant="default" onClick={onPreview} loading={previewing.isPending}>
          Preview
        </Button>
        <Button
          onClick={onSave}
          loading={create.isPending || edit.isPending}
          disabled={preview === null || (spends && !acceptSpend)}
        >
          {row ? 'Save' : 'Create'}
        </Button>
      </Group>
    </Stack>
  )
}
