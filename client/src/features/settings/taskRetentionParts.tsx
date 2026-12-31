import { Alert, Badge, Button, Code, CopyButton, Group, List, Stack, Table, Text } from '@mantine/core'
import { useEffect } from 'react'
import { getApiErrorMessage } from '../../api/client'
import {
  useRestorePreview, type TaskArchiveDto, type TaskRestoreResultDto, type TaskRetentionMode, type TaskRetentionOverviewDto,
} from '../../api/taskRetention'
import { count, fromNow, restoreCommand } from './taskRetentionModel'

// CARD-2896: pieces the three suggested versions of the task retention tab share.

const MODE: Record<TaskRetentionMode, { color: string; text: (o: TaskRetentionOverviewDto) => string }> = {
  Off: { color: 'gray', text: () => 'Off. Nothing is counted, marked or removed.' },
  DryRun: { color: 'blue', text: (o) => `Counting only. Trees older than ${o.days} days are counted; nothing is written.` },
  Mark: { color: 'yellow', text: (o) => `Marking. Free trees get a mark; nothing is removed. A mark is due after ${o.graceDays} days.` },
  Delete: { color: 'red', text: (o) => `Removing trees older than ${o.days} days that stayed unchanged for ${o.graceDays} days after their mark. Each goes into an archive first.` },
}

export function ModeLine({ overview }: { overview: TaskRetentionOverviewDto }) {
  const mode = MODE[overview.mode]
  return (
    <Group gap="xs" wrap="nowrap" align="flex-start">
      <Badge color={mode.color} variant="light" style={{ flexShrink: 0 }}>{overview.mode}</Badge>
      <Text size="sm">
        {mode.text(overview)}
        {overview.nextSweepAt && <Text span size="sm" c="dimmed"> Next sweep {fromNow(overview.nextSweepAt, overview.at)}.</Text>}
      </Text>
    </Group>
  )
}

const REFUSED: Partial<Record<TaskRestoreResultDto['status'], string>> = {
  AlreadyRestored: 'This archive was used before. The command needs --again to use it a second time.',
  IdsExist: 'Some of its rows exist again. Nothing would be restored.',
  NewerMigration: 'The archive was made by a newer Antiphon than this database. Upgrade first.',
  MissingReference: 'One of its own tasks points at something that is gone. A tree does not come back without its tasks.',
  Mismatch: 'The archive cannot be read or does not match what it says it holds.',
  UnknownStep: 'The archive holds a table this version does not know.',
  IncompatibleColumn: 'A stored value no longer fits its column.',
  NotFound: 'There is no such archive.',
}

/** The answer of a dry-run restore, in words: what comes back, what is fixed on the way, and the command that does it. */
export function RestoreAnswer({ result }: { result: TaskRestoreResultDto }) {
  if (result.status !== 'WouldRestore' && result.status !== 'Restored')
    return (
      <Alert color="yellow" title={`It would refuse: ${result.status}`}>
        <Text size="sm">{REFUSED[result.status] ?? result.detail}</Text>
        {result.detail && <Text size="xs" c="dimmed" mt={4}>{result.detail}</Text>}
      </Alert>
    )
  const rows = result.steps.reduce((n, s) => n + s.restored, 0)
  return (
    <Stack gap="xs">
      <Text size="sm">
        <b>{count(rows)} rows</b> in {result.steps.length} tables would come back with their old ids. Nothing has changed yet.
      </Text>
      <Table.ScrollContainer minWidth={320}>
        <Table withTableBorder fz="xs" verticalSpacing={2}>
          <Table.Thead>
            <Table.Tr><Table.Th>Table</Table.Th><Table.Th ta="right">Archived</Table.Th><Table.Th ta="right">Back</Table.Th><Table.Th ta="right" title="A newer value was kept">Newer kept</Table.Th></Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {result.steps.map((s) => (
              <Table.Tr key={s.step}>
                <Table.Td>{s.table}</Table.Td>
                <Table.Td ta="right">{count(s.archived)}</Table.Td>
                <Table.Td ta="right">{count(s.restored)}</Table.Td>
                <Table.Td ta="right">{s.kept ? count(s.kept) : ''}</Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </Table.ScrollContainer>
      {result.adjustments.length > 0 && (
        <List size="xs" spacing={2}>
          {result.adjustments.map((a) => (
            <List.Item key={a.constraint}>
              {a.action === 'cleared'
                ? `${a.rows} ${a.table} row(s) come back with ${a.columns} empty: the ${a.target} row it named is not there.`
                : `${a.rows} ${a.table} row(s) stay out: the ${a.target} row they belong to is gone.`}
              {a.target === 'AgentTasks' && ' Restore the tree of that task first to keep the link.'}
            </List.Item>
          ))}
        </List>
      )}
      {result.addedColumns.length > 0 && <Text size="xs" c="dimmed">New since the archive, filled with defaults: {result.addedColumns.join(', ')}.</Text>}
      {result.droppedColumns.length > 0 && <Text size="xs" c="dimmed">Gone since the archive, left out: {result.droppedColumns.join(', ')}.</Text>}
      <Group gap="xs" wrap="nowrap">
        <Code style={{ overflowX: 'auto', whiteSpace: 'nowrap', flex: 1, minWidth: 0 }}>{restoreCommand(result.rootTaskId)}</Code>
        <CopyButton value={restoreCommand(result.rootTaskId)}>
          {({ copied, copy }) => (
            <Button size="compact-xs" variant="default" onClick={copy} style={{ flexShrink: 0 }}>{copied ? 'Copied' : 'Copy'}</Button>
          )}
        </CopyButton>
      </Group>
    </Stack>
  )
}

/** A button that asks the server for a dry run of one archive and shows the answer under it. */
export function RestorePreview({ archive, startOpen = false }: { archive: TaskArchiveDto; startOpen?: boolean }) {
  const preview = useRestorePreview()
  const { mutate } = preview
  useEffect(() => {
    if (startOpen) mutate(archive)
  }, [startOpen, archive, mutate])
  return (
    <Stack gap="xs">
      {!preview.data && (
        <Button size="compact-xs" variant="light" loading={preview.isPending} onClick={() => mutate(archive)} w="fit-content">
          What would a restore bring back?
        </Button>
      )}
      {preview.error && <Alert color="red">{getApiErrorMessage(preview.error, 'The dry run failed.')}</Alert>}
      {preview.data && <RestoreAnswer result={preview.data} />}
    </Stack>
  )
}
