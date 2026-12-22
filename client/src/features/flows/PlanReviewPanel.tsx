import { UserAvatar } from '../../shared/people/UserAvatar'
import { Badge, Box, Button, Code, Group, Paper, ScrollArea, Select, Stack, Text, Textarea } from '@mantine/core'
import { useMemo, useState } from 'react'
import { TbGitCommit, TbMessagePlus, TbSend } from 'react-icons/tb'
import { getApiErrorMessage } from '../../api/client'
import { useAddPlanComment, usePlanComments, usePlanDiff, usePlanRevisions, useSendPlanComments } from '../../api/flows'
import { usePhoneSuggestion } from '../../shared/usePhone'
import { formatRelativeAgo } from '../home/tasks/homeTasksModel'

/**
 * GitHub #237 (D6): architecture iteration on a plan. Comment on a section, send the open comments to an agent (it revises the plan
 * and commits), and compare any two revisions of the file. Approval happens on the change page, which pins the revision approved.
 * Collapsed until opened, so the reader's landing view stays the section list.
 */
export function PlanReviewPanel({
  path,
  file,
  sections,
  defaultSection,
  opened,
  onToggle,
  now: nowProp,
}: {
  path: string | null
  file: string
  sections: string[]
  defaultSection?: string | null
  opened: boolean
  onToggle: () => void
  now?: number
}) {
  const phone = usePhoneSuggestion('phone-wide')
  const [mountedAt] = useState(() => Date.now())
  const now = nowProp ?? mountedAt
  const comments = usePlanComments(path, file)
  const revisions = usePlanRevisions(path, file)
  const add = useAddPlanComment(path, file)
  const send = useSendPlanComments(path, file)
  // A section picked here holds until a section's Comment button names another.
  const [picked, setPicked] = useState<{ value: string | null; under: string | null | undefined } | null>(null)
  const section = picked && picked.under === defaultSection ? picked.value : (defaultSection ?? sections[0] ?? null)
  const setSection = (value: string | null) => setPicked({ value, under: defaultSection })
  const [body, setBody] = useState('')
  const [note, setNote] = useState('')
  const [fromPick, setFrom] = useState<string | null>(null)
  const [toPick, setTo] = useState<string | null>(null)
  const revisionList = useMemo(() => revisions.data ?? [], [revisions.data])
  // Compare the two newest revisions until someone picks others.
  const to = toPick ?? revisionList[0]?.sha ?? null
  const from = fromPick ?? revisionList[1]?.sha ?? null

  const diff = usePlanDiff(path, file, from, to)
  const open = (comments.data ?? []).filter((c) => c.state === 'open')
  const current = revisionList[0]?.sha ?? null
  const revisionOptions = revisionList.map((r) => ({ value: r.sha, label: `${r.sha.slice(0, 8)} · ${r.subject}` }))

  if (!opened)
    return (
      <Group mt="sm" gap="xs">
        <Button size="xs" variant="default" leftSection={<TbMessagePlus size={14} />} onClick={onToggle} data-testid="plan-review-open">
          Review this plan
          {open.length > 0 ? ` (${open.length} open comment${open.length === 1 ? '' : 's'})` : ''}
        </Button>
        {revisionList.length > 1 && (
          <Text size="xs" c="dimmed">
            {revisionList.length} revisions
          </Text>
        )}
      </Group>
    )

  return (
    <Paper withBorder radius="md" p="sm" mt="sm" data-testid="plan-review">
      <Stack gap="sm">
        <Group justify="space-between">
          <Text fw={700}>Review this plan</Text>
          <Button size="xs" variant="subtle" color="gray" onClick={onToggle}>
            Close
          </Button>
        </Group>
        <Stack gap={4}>
          <Group gap="xs" align="flex-end" wrap="wrap">
            <Select
              size="xs"
              w={240}
              label="Section"
              data={sections.map((s) => ({ value: s, label: s || '(intro)' }))}
              value={section}
              onChange={setSection}
              searchable
            />
            <Textarea
              size="xs"
              autosize
              minRows={1}
              style={{ flex: 1, minWidth: 220 }}
              label="Comment"
              placeholder="What should change in this section?"
              value={body}
              onChange={(e) => setBody(e.currentTarget.value)}
            />
            <Button
              size="xs"
              leftSection={<TbMessagePlus size={14} />}
              disabled={section === null || body.trim().length === 0}
              loading={add.isPending}
              onClick={() => add.mutate({ section: section ?? '', body, revision: current }, { onSuccess: () => setBody('') })}
            >
              Add comment
            </Button>
          </Group>
          {add.error && (
            <Text size="xs" c="red">
              {getApiErrorMessage(add.error, 'The comment was not saved.')}
            </Text>
          )}
        </Stack>
        {(comments.data ?? []).length > 0 && (
          <Stack gap={4} data-testid="plan-comments">
            {(comments.data ?? []).map((c) => (
              <Group key={c.id} gap={phone ? '2px 6px' : 6} wrap={phone ? 'wrap' : 'nowrap'} align="flex-start">
                <Badge size="xs" variant="light" color={c.state === 'open' ? 'orange' : 'gray'} style={{ flexShrink: 0 }}>
                  {c.state}
                </Badge>
                <Text size="xs" fw={600} style={phone ? { flex: 1 } : { flexShrink: 0 }}>
                  {c.section || '(intro)'}
                </Text>
                <Text size="xs" style={phone ? { flex: '1 0 100%', order: 1 } : { flex: 1 }}>
                  {c.body}
                </Text>
                <Text size="xs" c="dimmed" style={{ flexShrink: 0 }}>
                  <UserAvatar login={c.author} size="xs" /> · {formatRelativeAgo(c.createdAt, now)}
                </Text>
              </Group>
            ))}
          </Stack>
        )}
        {open.length > 0 && (
          <Group gap="xs" align="flex-end" wrap="wrap">
            <Textarea
              size="xs"
              autosize
              minRows={1}
              style={{ flex: 1, minWidth: 220 }}
              placeholder="Note for the agent (optional)"
              value={note}
              onChange={(e) => setNote(e.currentTarget.value)}
              aria-label="Note for the agent"
            />
            <Button
              size="xs"
              color="grape"
              leftSection={<TbSend size={14} />}
              loading={send.isPending}
              onClick={() => send.mutate(note || null, { onSuccess: () => setNote('') })}
            >
              Send {open.length} comment{open.length === 1 ? '' : 's'} to an agent
            </Button>
          </Group>
        )}
        {send.data && (
          <Text size="xs" c="dimmed" data-testid="plan-comments-sent">
            Sent {send.data.comments} comment{send.data.comments === 1 ? '' : 's'}: the agent revises the plan and commits it as the next revision.
          </Text>
        )}
        {send.error && (
          <Text size="xs" c="red">
            {getApiErrorMessage(send.error, 'The comments were not sent.')}
          </Text>
        )}
        {revisionList.length > 0 && (
          <Stack gap={4} data-testid="plan-revisions">
            <Group gap={6}>
              <TbGitCommit size={14} />
              <Text size="sm" fw={600}>
                {revisionList.length} revision{revisionList.length === 1 ? '' : 's'}
              </Text>
              <Text size="xs" c="dimmed">
                newest {revisionList[0].sha.slice(0, 8)} by {revisionList[0].author}, {formatRelativeAgo(revisionList[0].at, now)}
              </Text>
            </Group>
            {revisionList.length >= 2 && (
              <Group gap="xs" wrap="wrap">
                <Select size="xs" w={300} label="From" data={revisionOptions} value={from} onChange={setFrom} />
                <Select size="xs" w={300} label="To" data={revisionOptions} value={to} onChange={setTo} />
              </Group>
            )}
            {diff.data && <DiffView diff={diff.data.diff} />}
          </Stack>
        )}
      </Stack>
    </Paper>
  )
}

/** A unified diff, lines coloured by what happened to them. */
export function DiffView({ diff }: { diff: string }) {
  if (!diff.trim())
    return (
      <Text size="xs" c="dimmed">
        No change to this file between these revisions.
      </Text>
    )
  return (
    <ScrollArea.Autosize mah={420} data-testid="plan-diff">
      <Code block fz="xs">
        {diff.split('\n').map((line, i) => (
          <Box
            key={i}
            component="span"
            style={{
              display: 'block',
              background: line.startsWith('+') && !line.startsWith('+++')
                ? 'var(--mantine-color-teal-light)'
                : line.startsWith('-') && !line.startsWith('---')
                  ? 'var(--mantine-color-red-light)'
                  : undefined,
              color: line.startsWith('@@') ? 'var(--mantine-color-dimmed)' : undefined,
            }}
          >
            {line || ' '}
          </Box>
        ))}
      </Code>
    </ScrollArea.Autosize>
  )
}
