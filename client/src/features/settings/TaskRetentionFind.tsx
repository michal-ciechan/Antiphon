import { Badge, Group, Paper, SimpleGrid, Stack, Text, TextInput, Timeline, Title, UnstyledButton } from '@mantine/core'
import { useState } from 'react'
import { TbSearch } from 'react-icons/tb'
import type { TaskArchiveDto, TaskRetentionTreeDto } from '../../api/taskRetention'
import type { TaskRetentionViewProps } from './TaskRetentionTab'
import { bytes, count, day, fromNow, settingsLink, shortId } from './taskRetentionModel'
import { ModeLine, RestorePreview } from './taskRetentionParts'

type Picked = { kind: 'marked'; tree: TaskRetentionTreeDto } | { kind: 'archived'; archive: TaskArchiveDto }
const key = (p: Picked) => (p.kind === 'marked' ? p.tree.rootTaskId : p.archive.id)

/** Version 3 (`task-retention-find`): one line of numbers, then look up a tree by card, title or id and see where it stands. */
export function TaskRetentionFind({ overview: o, archives }: TaskRetentionViewProps) {
  const [query, setQuery] = useState('')
  const all: Picked[] = [
    ...archives.map((archive) => ({ kind: 'archived' as const, archive })),
    ...o.next.map((tree) => ({ kind: 'marked' as const, tree })),
  ]
  const [picked, setPicked] = useState<Picked | null>(all[0] ?? null)
  const q = query.trim().toLowerCase()
  const matches = q
    ? all.filter((p) => p.kind === 'marked'
      ? [p.tree.cardIdentifier ?? '', p.tree.title, p.tree.rootTaskId].some((s) => s.toLowerCase().includes(q))
      : [p.archive.rootTaskId, p.archive.id].some((s) => s.toLowerCase().includes(q)))
    : null
  const kept = o.pastWindow.trees - o.free.trees

  const row = (p: Picked) => (
    <UnstyledButton key={key(p)} onClick={() => setPicked(p)} aria-pressed={picked !== null && key(picked) === key(p)}
      p={6} style={{ borderRadius: 6, background: picked !== null && key(picked) === key(p) ? 'var(--mantine-color-default-hover)' : undefined }}>
      {p.kind === 'marked' ? (
        <Group justify="space-between" gap="xs" wrap="nowrap">
          <Text size="sm" truncate>{p.tree.cardIdentifier ? `${p.tree.cardIdentifier} · ` : ''}{p.tree.title}</Text>
          <Badge variant="light" color="yellow" style={{ flexShrink: 0 }}>due {p.tree.dueAt ? fromNow(p.tree.dueAt, o.at) : '—'}</Badge>
        </Group>
      ) : (
        <Group justify="space-between" gap="xs" wrap="nowrap">
          <Text size="sm"><Text span ff="monospace" size="sm">{shortId(p.archive.rootTaskId)}</Text> · {p.archive.members} tasks</Text>
          <Badge variant="light" color={p.archive.restoredAt ? 'green' : 'red'} style={{ flexShrink: 0 }}>
            {p.archive.restoredAt ? 'restored' : `removed ${fromNow(p.archive.archivedAt, o.at)}`}
          </Badge>
        </Group>
      )}
    </UnstyledButton>
  )

  return (
    <Stack gap="md" data-testid="task-retention-find">
      <Stack gap={4}>
        <ModeLine overview={o} />
        <Text size="sm">
          {count(o.pastWindow.trees)} trees older than {o.days} days: {count(o.free.trees)} free, {count(kept)} kept, {count(o.marked)} marked.{' '}
          {count(o.removedLast7Days.trees)} removed in 7 days; {count(o.archives.count)} archives ({bytes(o.archives.bytes)}).
        </Text>
        <Text size="xs" c="dimmed">{settingsLink}</Text>
      </Stack>
      <TextInput leftSection={<TbSearch />} placeholder="Card number, title or task id" aria-label="Find a tree" value={query}
        onChange={(e) => setQuery(e.currentTarget.value)} maw={520} />
      <SimpleGrid cols={{ base: 1, md: 2 }} spacing="md">
        <Stack gap={4}>
          {matches ? (
            <>
              <Text size="xs" c="dimmed">{matches.length ? `${matches.length} found` : 'No marked tree or archive matches. A tree that is kept or still young is not listed here.'}</Text>
              {matches.map(row)}
            </>
          ) : (
            <>
              <Title order={5}>Removed lately</Title>
              {all.filter((p) => p.kind === 'archived').slice(0, 5).map(row)}
              <Title order={5} mt="sm">Going next</Title>
              {all.filter((p) => p.kind === 'marked').slice(0, 5).map(row)}
            </>
          )}
        </Stack>
        {picked && <TreeCard key={key(picked)} picked={picked} at={o.at} graceDays={o.graceDays} />}
      </SimpleGrid>
    </Stack>
  )
}

function TreeCard({ picked, at, graceDays }: { picked: Picked; at: string; graceDays: number }) {
  if (picked.kind === 'marked') {
    const t = picked.tree
    return (
      <Paper withBorder p="md" radius="md">
        <Stack gap="sm">
          <Text fw={600}>{t.cardIdentifier ? `${t.cardIdentifier} · ` : ''}{t.title}</Text>
          <Text size="xs" c="dimmed" ff="monospace">{t.rootTaskId}</Text>
          <Timeline active={1} bulletSize={14} lineWidth={2}>
            <Timeline.Item title="Last task finished"><Text size="xs" c="dimmed">{day(t.newestAt)}</Text></Timeline.Item>
            <Timeline.Item title="Marked"><Text size="xs" c="dimmed">{t.markedAt ? day(t.markedAt) : '—'}</Text></Timeline.Item>
            <Timeline.Item title="Removed into an archive">
              <Text size="xs" c="dimmed">{t.dueAt ? `${fromNow(t.dueAt, at)}, if nothing in it changes for ${graceDays} days after the mark` : '—'}</Text>
            </Timeline.Item>
          </Timeline>
          <Text size="xs" c="dimmed">{t.members} tasks · about {bytes(t.estimatedBytes)}</Text>
        </Stack>
      </Paper>
    )
  }
  const a = picked.archive
  return (
    <Paper withBorder p="md" radius="md">
      <Stack gap="sm">
        <Text fw={600}>Tree <Text span ff="monospace">{shortId(a.rootTaskId)}</Text>, removed {day(a.archivedAt)}</Text>
        <Text size="xs" c="dimmed">{a.members} tasks · {count(a.rows)} rows · {bytes(a.payloadBytes)} · made by {a.productVersion}</Text>
        {a.restoredAt && <Text size="sm">Put back {day(a.restoredAt)} by {a.restoredBy}.</Text>}
        <RestorePreview archive={a} startOpen />
      </Stack>
    </Paper>
  )
}
