import { Button, Checkbox, Group, Paper, Stack, Text, Textarea, Title } from '@mantine/core'
import { useState } from 'react'
import { BeforeAfter } from './BeforeAfter'
import { SUGGESTIONS, type Suggestion } from './registry'
import { useStayAtTop } from './useStayAtTop'
import { voteBody, voteIssueUrl, type Pick, type Vote } from './verdicts'

/** Bugs are not a matter of taste, so people are asked about the rest. */
const ASK = SUGGESTIONS.filter((s) => s.area !== 'Bugs')

function Ballot({ s, vote, onVote }: { s: Suggestion; vote: Vote; onVote: (v: Vote) => void }) {
  useStayAtTop(s.id)
  const swap = vote.first === 'after'
  const choices: [Pick, string][] = [[vote.first, 'Version 1'], [swap ? 'before' : 'after', 'Version 2'], ['same', 'No difference to me']]
  const mark = (part: string, list: 'useful' | 'useless', on: boolean) => {
    const other = list === 'useful' ? 'useless' : 'useful'
    const without = (l?: string[]) => (l ?? []).filter((p) => p !== part)
    onVote({ ...vote, [other]: without(vote[other]), [list]: on ? [...without(vote[list]), part] : without(vote[list]) })
  }
  return (
    <Stack gap="md">
      {s.stories.map((story) => <BeforeAfter key={`${story.id} ${story.name}`} id={s.id} story={story} names={['Version 1', 'Version 2']} swap={swap} />)}
      <Paper withBorder p="sm">
        <Stack gap="sm">
          <Group gap="xs" role="group" aria-label="Which would you rather use?">
            <Text size="sm" fw={600}>Which would you rather use?</Text>
            {choices.map(([pick, label]) => (
              <Button key={pick} size="compact-md" variant={vote.pick === pick ? 'filled' : 'default'} aria-pressed={vote.pick === pick} onClick={() => onVote({ ...vote, pick })}>{label}</Button>
            ))}
          </Group>
          {!!s.parts?.length && (
            <Stack gap={4}>
              <Text size="sm" fw={600}>Which parts do you use?</Text>
              {s.parts.map((part) => (
                <Group key={part} gap="md">
                  <Text size="sm" w={260}>{part}</Text>
                  <Checkbox size="xs" label="I use this" checked={vote.useful?.includes(part) ?? false} onChange={(e) => mark(part, 'useful', e.currentTarget.checked)} />
                  <Checkbox size="xs" label="I would not miss it" checked={vote.useless?.includes(part) ?? false} onChange={(e) => mark(part, 'useless', e.currentTarget.checked)} />
                </Group>
              ))}
            </Stack>
          )}
          <Textarea size="xs" autosize minRows={2} aria-label="Why" placeholder="Why, or what is missing" value={vote.note ?? ''} onChange={(e) => onVote({ ...vote, note: e.currentTarget.value })} />
        </Stack>
      </Paper>
    </Stack>
  )
}

type Draft = Omit<Vote, 'pick'> & { pick?: Pick }

/** A blind comparison for anyone: which version is new is not said, and which comes first is random. Ends in a GitHub issue. */
export function VotePage({ random = Math.random }: { random?: () => number }) {
  const [drafts, setDrafts] = useState<Draft[]>(() => ASK.map((s) => ({ id: s.id, first: random() < 0.5 ? 'before' : 'after' })))
  const [i, setI] = useState(0)
  const s = ASK[i]
  const votes = drafts.filter((d): d is Vote => !!d.pick)
  if (!ASK.length) return <Text size="sm">There is nothing to compare yet.</Text>
  return (
    <Stack gap="md">
      <Group justify="space-between">
        <Title order={2} size="h3">{s ? `${s.title.replace(/\.$/, '')} (${i + 1} of ${ASK.length})` : 'Send your votes'}</Title>
        <Group gap="xs">
          <Button size="compact-md" variant="default" disabled={i === 0} onClick={() => setI(i - 1)}>Back</Button>
          {s && <Button size="compact-md" onClick={() => setI(i + 1)}>{drafts[i].pick ? 'Next' : 'Skip'}</Button>}
        </Group>
      </Group>
      {s ? (
        <Ballot key={s.id} s={s} vote={drafts[i] as Vote} onVote={(v) => setDrafts(drafts.map((d, k) => (k === i ? v : d)))} />
      ) : votes.length ? (
        <Stack gap="sm" maw={760}>
          <Text size="sm">This opens a new GitHub issue with your votes filled in. Read it there and press Create. Your GitHub name will be on it.</Text>
          <Group><Button component="a" href={voteIssueUrl(votes, ASK)} target="_blank" rel="noreferrer">Open the GitHub issue</Button></Group>
          <Textarea size="xs" readOnly autosize aria-label="Your votes" value={voteBody(votes, ASK)} />
        </Stack>
      ) : (
        <Text size="sm">You skipped every screen, so there is nothing to send.</Text>
      )}
    </Stack>
  )
}
