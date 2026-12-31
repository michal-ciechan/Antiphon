import { Accordion, Badge, Box, Group, Paper, Progress, Stack, Text, UnstyledButton } from '@mantine/core'
import { useState } from 'react'
import { TbArrowRight } from 'react-icons/tb'
import type { TaskRetentionViewProps } from './TaskRetentionTab'
import { bytes, count, day, fromNow, reasonText, settingsLink, shortId } from './taskRetentionModel'
import { ModeLine, RestorePreview } from './taskRetentionParts'

type Stage = 'old' | 'kept' | 'free' | 'marked' | 'archived'

/** Version 2 (`task-retention-path`): the steps a tree goes through, with how many trees are at each; tap one to see them. */
export function TaskRetentionPath({ overview: o, archives }: TaskRetentionViewProps) {
  const [stage, setStage] = useState<Stage>('marked')
  const [open, setOpen] = useState<string | null>(null)
  const kept = o.pastWindow.trees - o.free.trees
  const nextDue = o.next[0]?.dueAt
  const stages: { id: Stage; label: string; value: string; sub: string; color: string }[] = [
    { id: 'old', label: `Older than ${o.days} days`, value: count(o.pastWindow.trees), sub: `${count(o.pastWindow.tasks)} tasks`, color: 'gray' },
    { id: 'free', label: 'Nothing uses them', value: count(o.free.trees), sub: `about ${bytes(o.free.bytes)}`, color: 'blue' },
    { id: 'marked', label: `Marked, waiting ${o.graceDays} days`, value: count(o.marked), sub: o.due ? `${count(o.due)} due now` : nextDue ? `next ${fromNow(nextDue, o.at)}` : 'none due', color: 'yellow' },
    { id: 'archived', label: 'Removed, in an archive', value: count(o.archives.count), sub: `${count(o.removedLast7Days.trees)} in 7 days`, color: 'red' },
  ]
  const box = (s: { id: Stage; label: string; value: string; sub: string; color: string }) => (
    <UnstyledButton key={s.id} onClick={() => setStage(s.id)} aria-pressed={stage === s.id} style={{ flex: '1 1 150px' }}>
      <Paper withBorder p="sm" radius="md" style={{ borderColor: stage === s.id ? `var(--mantine-color-${s.color}-6)` : undefined, borderWidth: stage === s.id ? 2 : 1 }}>
        <Text size="xs" c="dimmed">{s.label}</Text>
        <Text fz={24} fw={700} lh={1.2}>{s.value}</Text>
        <Text size="xs" c="dimmed">{s.sub}</Text>
      </Paper>
    </UnstyledButton>
  )
  return (
    <Stack gap="md" data-testid="task-retention-path">
      <Stack gap={4}>
        <ModeLine overview={o} />
        <Text size="xs" c="dimmed">{settingsLink}</Text>
      </Stack>
      <Group gap={6} wrap="wrap" align="stretch">
        {stages.map((s, i) => (
          <Group key={s.id} gap={6} wrap="nowrap" style={{ flex: '1 1 170px' }}>
            {box(s)}
            {i < stages.length - 1 && <Box visibleFrom="sm"><TbArrowRight aria-hidden style={{ opacity: 0.5 }} /></Box>}
          </Group>
        ))}
      </Group>
      <Group gap={6}>
        <Text size="sm" c="dimmed">Off the path:</Text>
        <UnstyledButton onClick={() => setStage('kept')} aria-pressed={stage === 'kept'}>
          <Badge size="lg" variant={stage === 'kept' ? 'filled' : 'light'} color="teal">{count(kept)} kept, something still uses them</Badge>
        </UnstyledButton>
      </Group>

      <Paper withBorder p="md" radius="md">
        {stage === 'old' && (
          <Text size="sm">
            {count(o.pastWindow.trees)} trees have no task newer than {o.days} days. {count(o.free.trees)} of them nothing uses any more, so they can
            be marked. The other {count(kept)} stay.
          </Text>
        )}
        {stage === 'free' && (
          <Text size="sm">
            Nothing points at these {count(o.free.trees)} trees and none of their tasks runs. Each gets a mark. If it is still unchanged{' '}
            {o.graceDays} days later, it is removed into an archive.
          </Text>
        )}
        {stage === 'kept' && (
          <Stack gap="sm">
            <Text size="sm">Why {count(kept)} old trees stay. A tree can have more than one reason.</Text>
            {o.kept.map((k) => (
              <Stack key={k.reason} gap={2}>
                <Group justify="space-between" gap="xs">
                  <Text size="sm">{reasonText(k.reason)}</Text>
                  <Text size="sm" c="dimmed">{k.trees} trees{k.only < k.trees ? `, ${k.only} for this alone` : ''}</Text>
                </Group>
                <Progress value={(k.trees / kept) * 100} color="teal" size="sm" aria-label={reasonText(k.reason)} />
              </Stack>
            ))}
          </Stack>
        )}
        {stage === 'marked' && (
          <Stack gap="xs">
            <Text size="sm">Soonest due first. A tree whose tasks change before then loses its mark and waits again.</Text>
            {o.next.map((t) => (
              <Group key={t.rootTaskId} justify="space-between" gap="xs" wrap="nowrap">
                <Stack gap={0} style={{ minWidth: 0 }}>
                  <Text size="sm" truncate>{t.cardIdentifier ? `${t.cardIdentifier} · ` : ''}{t.title}</Text>
                  <Text size="xs" c="dimmed">{t.members} tasks · {bytes(t.estimatedBytes)} · marked {day(t.markedAt ?? o.at)}</Text>
                </Stack>
                <Badge variant="light" color="yellow" style={{ flexShrink: 0 }}>{t.dueAt ? fromNow(t.dueAt, o.at) : '—'}</Badge>
              </Group>
            ))}
          </Stack>
        )}
        {stage === 'archived' && (
          <Stack gap="xs">
            <Text size="sm">
              Newest first. An archive is kept {o.archiveDays} days and can put its tree back. Open one to see what a restore would bring back.
            </Text>
            <Accordion variant="separated" chevronPosition="left" value={open} onChange={setOpen}>
              {archives.map((a) => (
                <Accordion.Item key={a.id} value={a.id}>
                  <Accordion.Control>
                    <Group justify="space-between" gap="xs" wrap="nowrap">
                      <Text size="sm">
                        {day(a.archivedAt)} · <Text span ff="monospace" size="sm">{shortId(a.rootTaskId)}</Text> · {a.members} tasks
                      </Text>
                      {a.restoredAt
                        ? <Badge variant="light" color="green">restored {day(a.restoredAt)}</Badge>
                        : <Text size="xs" c="dimmed">{bytes(a.payloadBytes)}</Text>}
                    </Group>
                  </Accordion.Control>
                  {/* Only the open one asks for its dry run. */}
                  <Accordion.Panel>{open === a.id && <RestorePreview archive={a} startOpen />}</Accordion.Panel>
                </Accordion.Item>
              ))}
            </Accordion>
          </Stack>
        )}
      </Paper>
    </Stack>
  )
}
