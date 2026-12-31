import { Button, Paper, SimpleGrid, Stack, Table, Text, Title } from '@mantine/core'
import { Fragment, useState } from 'react'
import type { TaskRetentionViewProps } from './TaskRetentionTab'
import { bytes, count, day, fromNow, reasonText, settingsLink, shortId } from './taskRetentionModel'
import { ModeLine, RestorePreview } from './taskRetentionParts'

/** Version 1 (`task-retention-numbers`): five numbers at the top, then three plain tables. */
export function TaskRetentionNumbers({ overview: o, archives }: TaskRetentionViewProps) {
  const [open, setOpen] = useState<string | null>(null)
  const kept = o.pastWindow.trees - o.free.trees
  const tiles = [
    { label: `Older than ${o.days} days`, value: count(o.pastWindow.trees), sub: `trees · ${count(o.pastWindow.tasks)} tasks` },
    { label: 'Free to go', value: count(o.free.trees), sub: `trees · about ${bytes(o.free.bytes)}` },
    { label: 'Kept', value: count(kept), sub: 'trees something still uses' },
    { label: 'Removed in 7 days', value: count(o.removedLast7Days.trees), sub: `trees · ${count(o.removedLast7Days.tasks)} tasks` },
    { label: 'Archives', value: count(o.archives.count), sub: `${bytes(o.archives.bytes)} · ${o.archives.restored} restored` },
  ]
  return (
    <Stack gap="lg" data-testid="task-retention-numbers">
      <Stack gap={4}>
        <ModeLine overview={o} />
        <Text size="xs" c="dimmed">{settingsLink}</Text>
      </Stack>
      <SimpleGrid cols={{ base: 2, sm: 5 }} spacing="sm">
        {tiles.map((t) => (
          <Paper key={t.label} withBorder p="sm" radius="md">
            <Text size="xs" c="dimmed">{t.label}</Text>
            <Text fz={26} fw={700} lh={1.2}>{t.value}</Text>
            <Text size="xs" c="dimmed">{t.sub}</Text>
          </Paper>
        ))}
      </SimpleGrid>
      {o.lastSweep && (
        <Text size="sm">
          Last sweep {fromNow(o.lastSweep.at, o.at)}: removed {count(o.lastSweep.deleted)} trees ({count(o.lastSweep.deletedTasks)} tasks).
          {o.lastSweep.kept > 0 && ` ${o.lastSweep.kept} kept: something started pointing at it after its mark.`}
          {o.lastSweep.gaveWay + o.lastSweep.timedOut + o.lastSweep.refused > 0
            && ` ${o.lastSweep.gaveWay + o.lastSweep.timedOut + o.lastSweep.refused} wait for the next sweep.`}
        </Text>
      )}

      <Stack gap="xs">
        <Title order={4}>Next to go</Title>
        <Text size="xs" c="dimmed">{count(o.marked)} trees are marked. These are due first, if nothing changes in them before then.</Text>
        <Table.ScrollContainer minWidth={560}>
          <Table striped fz="sm" verticalSpacing={4}>
            <Table.Thead>
              <Table.Tr><Table.Th>Card</Table.Th><Table.Th>Title</Table.Th><Table.Th ta="right">Tasks</Table.Th><Table.Th>Due</Table.Th><Table.Th ta="right">Size</Table.Th></Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {o.next.map((t) => (
                <Table.Tr key={t.rootTaskId}>
                  <Table.Td style={{ whiteSpace: 'nowrap' }}>{t.cardIdentifier ?? <Text span size="sm" c="dimmed">no card</Text>}</Table.Td>
                  <Table.Td>{t.title}</Table.Td>
                  <Table.Td ta="right">{t.members}</Table.Td>
                  <Table.Td style={{ whiteSpace: 'nowrap' }}>{t.dueAt ? fromNow(t.dueAt, o.at) : '—'}</Table.Td>
                  <Table.Td ta="right" style={{ whiteSpace: 'nowrap' }}>{bytes(t.estimatedBytes)}</Table.Td>
                </Table.Tr>
              ))}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
      </Stack>

      <Stack gap="xs">
        <Title order={4}>Kept, and why</Title>
        <Text size="xs" c="dimmed">A tree can be kept for more than one reason. “Only this” counts the trees this reason alone keeps.</Text>
        <Table fz="sm" verticalSpacing={4} maw={640}>
          <Table.Thead>
            <Table.Tr><Table.Th>Why</Table.Th><Table.Th ta="right">Trees</Table.Th><Table.Th ta="right">Only this</Table.Th></Table.Tr>
          </Table.Thead>
          <Table.Tbody>
            {o.kept.map((k) => (
              <Table.Tr key={k.reason}>
                <Table.Td>{reasonText(k.reason)}</Table.Td>
                <Table.Td ta="right">{k.trees}</Table.Td>
                <Table.Td ta="right">{k.only}</Table.Td>
              </Table.Tr>
            ))}
          </Table.Tbody>
        </Table>
      </Stack>

      <Stack gap="xs">
        <Title order={4}>Archives</Title>
        <Text size="xs" c="dimmed">
          Newest first. Kept {o.archiveDays} days. A dry run shows what a restore would bring back and changes nothing.
        </Text>
        <Table.ScrollContainer minWidth={620}>
          <Table fz="sm" verticalSpacing={4}>
            <Table.Thead>
              <Table.Tr><Table.Th>Removed</Table.Th><Table.Th>Tree</Table.Th><Table.Th ta="right">Tasks</Table.Th><Table.Th ta="right">Rows</Table.Th><Table.Th ta="right">Size</Table.Th><Table.Th>Restored</Table.Th><Table.Th /></Table.Tr>
            </Table.Thead>
            <Table.Tbody>
              {archives.map((a) => (
                <Fragment key={a.id}>
                  <Table.Tr>
                    <Table.Td style={{ whiteSpace: 'nowrap' }}>{day(a.archivedAt)}</Table.Td>
                    <Table.Td ff="monospace">{shortId(a.rootTaskId)}</Table.Td>
                    <Table.Td ta="right">{a.members}</Table.Td>
                    <Table.Td ta="right">{count(a.rows)}</Table.Td>
                    <Table.Td ta="right" style={{ whiteSpace: 'nowrap' }}>{bytes(a.payloadBytes)}</Table.Td>
                    <Table.Td style={{ whiteSpace: 'nowrap' }}>{a.restoredAt ? `${day(a.restoredAt)} by ${a.restoredBy}` : ''}</Table.Td>
                    <Table.Td ta="right">
                      <Button size="compact-xs" variant={open === a.id ? 'filled' : 'default'} onClick={() => setOpen(open === a.id ? null : a.id)}>
                        Restore preview
                      </Button>
                    </Table.Td>
                  </Table.Tr>
                  {open === a.id && (
                    <Table.Tr>
                      <Table.Td colSpan={7} bg="var(--mantine-color-default-hover)"><RestorePreview archive={a} startOpen /></Table.Td>
                    </Table.Tr>
                  )}
                </Fragment>
              ))}
            </Table.Tbody>
          </Table>
        </Table.ScrollContainer>
        {o.archives.count > archives.length && (
          <Text size="xs" c="dimmed">The newest {archives.length} of {count(o.archives.count)}.</Text>
        )}
      </Stack>
    </Stack>
  )
}
