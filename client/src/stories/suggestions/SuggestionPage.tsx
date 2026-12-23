import { Alert, Anchor, Badge, Button, Group, List, Paper, Stack, Table, Text, Textarea, Title } from '@mantine/core'
import { useState } from 'react'
import { BeforeAfter } from './BeforeAfter'
import { SUGGESTIONS, areas, suggestion } from './registry'
import { useStayAtTop } from './useStayAtTop'
import { keptWhere, useKeptAnswers } from '../keptAnswers'
import { DECISIONS, VERDICTS, decisionsText, type Decision, type Verdict } from './verdicts'

const COLOR: Record<Verdict, string> = { use: 'green', change: 'yellow', keep: 'gray' }

/** The order agreed with the owner. */
const GOES_LIVE: Record<string, string> = { Bugs: 'Goes live first', 'Review page': 'Goes live second' }

/** One suggestion: what was asked, what changed, before and after, and the final say. */
export function SuggestionPage({ id }: { id: string }) {
  const s = suggestion(id)
  useStayAtTop(id)
  const { answers, save, file } = useKeptAnswers(DECISIONS)
  const decision = answers[id] ?? {}
  if (!s) return <Alert color="red">There is no suggestion called {id}.</Alert>
  const set = (next: Decision) => save({ [id]: next })
  return (
    <Stack gap="md">
      <Group justify="space-between" align="flex-start">
        <Stack gap={4} maw={760}>
          <Title order={2} size="h3">{s.title}</Title>
          <Text size="sm" c="dimmed">You asked: {s.asked}</Text>
          <List size="sm">{s.changed.map((c) => <List.Item key={c}>{c}</List.Item>)}</List>
          {s.needs && <Text size="sm" c="yellow.4">Before it can go live: {s.needs}</Text>}
        </Stack>
        <Paper withBorder p="sm" w={340}>
          <Stack gap="xs">
            <Group gap={6} role="group" aria-label="Your decision">
              {(Object.keys(VERDICTS) as Verdict[]).map((v) => (
                <Button key={v} size="compact-sm" color={COLOR[v]} variant={decision.verdict === v ? 'filled' : 'default'} aria-pressed={decision.verdict === v}
                  onClick={() => set({ ...decision, verdict: decision.verdict === v ? undefined : v })}>
                  {VERDICTS[v]}
                </Button>
              ))}
            </Group>
            <Textarea size="xs" autosize minRows={2} aria-label="Note" placeholder="What to change" value={decision.note ?? ''}
              onChange={(e) => set({ ...decision, note: e.currentTarget.value })} />
            <Text size="xs" c={file === null ? 'yellow.4' : 'dimmed'} style={{ overflowWrap: 'anywhere' }}>{keptWhere(file)}</Text>
          </Stack>
        </Paper>
      </Group>
      {s.stories.map((story) => <BeforeAfter key={`${story.id} ${story.name}`} id={id} story={story} />)}
    </Stack>
  )
}

/** Every suggestion on one page, with the answers so far and the text to paste back. */
export function SuggestionIndex() {
  const [open, setOpen] = useState<string | null>(null)
  if (open)
    return (
      <Stack>
        <Group>
          <Button size="compact-sm" variant="default" onClick={() => setOpen(null)}>All suggestions</Button>
          {SUGGESTIONS.at(-1)?.id !== open && (
            <Button size="compact-sm" onClick={() => setOpen(SUGGESTIONS[SUGGESTIONS.findIndex((s) => s.id === open) + 1].id)}>Next</Button>
          )}
        </Group>
        <SuggestionPage key={open} id={open} />
      </Stack>
    )
  return <AllSuggestions onOpen={setOpen} />
}

function AllSuggestions({ onOpen }: { onOpen: (id: string) => void }) {
  const { answers: decisions, save, file } = useKeptAnswers(DECISIONS)
  const [copied, setCopied] = useState('')
  const text = decisionsText(SUGGESTIONS, decisions)
  const of = (area: string) => SUGGESTIONS.filter((s) => s.area === area)
  const unanswered = (area: string) => of(area).filter((s) => !decisions[s.id]?.verdict)
  const acceptRest = (area: string) =>
    save(Object.fromEntries(unanswered(area).map((s) => [s.id, { ...decisions[s.id], verdict: 'use' as const }])))
  const left = SUGGESTIONS.filter((s) => !decisions[s.id]?.verdict).length
  return (
    <Stack gap="md" maw={1100}>
      <Title order={2} size="h3">Suggestions waiting for your final review</Title>
      <Text size="sm">Nothing here is live. Open one, flip between before and after, and say what to do with it. {left} of {SUGGESTIONS.length} have no answer yet.</Text>
      <Group gap="sm">
        <Button size="compact-md" onClick={() => navigator.clipboard.writeText(text).then(() => setCopied('Copied. Paste it to Claude.'), () => setCopied('Could not copy. Select the text at the bottom.'))}>Copy my answers</Button>
        <Text size="sm" role="status">{copied}</Text>
        <Text size="xs" c={file === null ? 'yellow.4' : 'dimmed'}>{keptWhere(file)}</Text>
      </Group>
      {areas().map((area) => (
        <Paper key={area} withBorder p="sm">
          <Group gap="sm" mb={4}>
            <Text fw={600}>{area}</Text>
            {GOES_LIVE[area] && <Badge variant="light" tt="none">{GOES_LIVE[area]}</Badge>}
            {unanswered(area).length > 0 && <Button size="compact-xs" variant="default" ml="auto" onClick={() => acceptRest(area)}>
              Use {unanswered(area).length === of(area).length ? 'all' : 'the other'} {unanswered(area).length}</Button>}
          </Group>
          <Table verticalSpacing={6}>
            <Table.Tbody>
              {of(area).map((s) => {
                const d = decisions[s.id]
                return (
                  <Table.Tr key={s.id}>
                    <Table.Td>
                      <Anchor component="button" size="sm" ta="left" onClick={() => onOpen(s.id)}>{s.title}</Anchor>
                      <Text size="xs" c="dimmed">{s.changed[0]}</Text>
                    </Table.Td>
                    <Table.Td w={130}>{d?.verdict && <Badge variant="light" color={COLOR[d.verdict]}>{VERDICTS[d.verdict]}</Badge>}</Table.Td>
                  </Table.Tr>
                )
              })}
            </Table.Tbody>
          </Table>
        </Paper>
      ))}
      <Textarea size="xs" readOnly autosize aria-label="Your answers as text" value={text} />
    </Stack>
  )
}
