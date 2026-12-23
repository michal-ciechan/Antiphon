import { Alert, Anchor, Badge, Button, Group, List, Paper, Stack, Table, Text, Textarea, Title } from '@mantine/core'
import { useState } from 'react'
import { BeforeAfter } from './BeforeAfter'
import { SUGGESTIONS, areas, suggestion } from './registry'
import { useStayAtTop } from './useStayAtTop'
import { VERDICTS, decisionsText, loadDecisions, saveDecision, type Decisions, type Verdict } from './verdicts'

const COLOR: Record<Verdict, string> = { use: 'green', change: 'yellow', keep: 'gray' }

/** The order agreed with the owner. */
const GOES_LIVE: Record<string, string> = { Bugs: 'Goes live first', 'Review page': 'Goes live second' }

/** One suggestion: what was asked, what changed, before and after, and the final say. */
export function SuggestionPage({ id }: { id: string }) {
  const s = suggestion(id)
  useStayAtTop(id)
  const [decision, setDecision] = useState(() => loadDecisions()[id] ?? {})
  if (!s) return <Alert color="red">There is no suggestion called {id}.</Alert>
  const set = (next: typeof decision) => {
    setDecision(next)
    saveDecision(id, next)
  }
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
          </Stack>
        </Paper>
      </Group>
      {s.stories.map((story) => <BeforeAfter key={`${story.id} ${story.name}`} id={id} story={story} />)}
    </Stack>
  )
}

/** Every suggestion on one page, with the answers so far and the text to paste back. */
export function SuggestionIndex() {
  const [decisions, setDecisions] = useState<Decisions>(loadDecisions)
  const [copied, setCopied] = useState('')
  const [open, setOpen] = useState<string | null>(null)
  const text = decisionsText(SUGGESTIONS, decisions)
  const of = (area: string) => SUGGESTIONS.filter((s) => s.area === area)
  const unanswered = (area: string) => of(area).filter((s) => !decisions[s.id]?.verdict)
  const acceptRest = (area: string) => {
    unanswered(area).forEach((s) => saveDecision(s.id, { ...decisions[s.id], verdict: 'use' }))
    setDecisions(loadDecisions())
  }
  const left = SUGGESTIONS.filter((s) => !decisions[s.id]?.verdict).length
  if (open)
    return (
      <Stack>
        <Group>
          <Button size="compact-sm" variant="default" onClick={() => { setDecisions(loadDecisions()); setOpen(null) }}>All suggestions</Button>
          {SUGGESTIONS.at(-1)?.id !== open && (
            <Button size="compact-sm" onClick={() => setOpen(SUGGESTIONS[SUGGESTIONS.findIndex((s) => s.id === open) + 1].id)}>Next</Button>
          )}
        </Group>
        <SuggestionPage key={open} id={open} />
      </Stack>
    )
  return (
    <Stack gap="md" maw={1100}>
      <Title order={2} size="h3">Suggestions waiting for your final review</Title>
      <Text size="sm">Nothing here is live. Open one, flip between before and after, and say what to do with it. {left} of {SUGGESTIONS.length} have no answer yet.</Text>
      <Group gap="sm">
        <Button size="compact-md" onClick={() => navigator.clipboard.writeText(text).then(() => setCopied('Copied. Paste it to Claude.'), () => setCopied('Could not copy. Select the text at the bottom.'))}>Copy my answers</Button>
        <Text size="sm" role="status">{copied}</Text>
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
                      <Anchor component="button" size="sm" ta="left" onClick={() => setOpen(s.id)}>{s.title}</Anchor>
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
