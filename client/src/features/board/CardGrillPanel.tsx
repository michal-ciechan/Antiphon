import { Alert, Anchor, Badge, Box, Button, Code, Group, Loader, Paper, Stack, Text, TextInput, Textarea, Title } from '@mantine/core'
import { useState } from 'react'
import { TbAlertCircle, TbExternalLink, TbFlame } from 'react-icons/tb'
import { getApiErrorMessage } from '../../api/client'
import type { CardProposalDto, GrillQuestionDto } from '../../api/cardGrill'
import {
  useCardDecisions,
  useCardGrill,
  useCardGrills,
  useCardProposals,
  useDecideProposal,
  useRequestProposal,
  useResumeGrill,
  useSettleQuestion,
  useStartGrill,
} from '../../api/cardGrill'

interface CardGrillPanelProps {
  cardId: string
}

/**
 * GitHub #182: grilling questionnaires on a card. Start one (the page link goes to the people asked), see each person's
 * answers with disagreements highlighted and settle them, the card's Decisions section, and the agent's proposed card
 * changes as a diff to accept, edit or reject.
 */
export function CardGrillPanel({ cardId }: CardGrillPanelProps) {
  const grills = useCardGrills(cardId)
  const [selected, setSelected] = useState<string | null>(null)
  const sessionId = selected ?? grills.data?.[0]?.id ?? null

  if (grills.isLoading) {
    return (
      <Group justify="center" p="xl">
        <Loader size="sm" />
      </Group>
    )
  }

  if (grills.error) {
    return (
      <Alert icon={<TbAlertCircle size={18} />} color="red" variant="light" m="sm">
        {getApiErrorMessage(grills.error, 'Grills failed to load')}
      </Alert>
    )
  }

  return (
    <Stack gap="sm" p="sm" data-testid="card-grill">
      <StartGrill cardId={cardId} onStarted={setSelected} />
      {(grills.data?.length ?? 0) > 1 && (
        <Group gap="xs">
          {grills.data!.map((g) => (
            <Button key={g.id} size="compact-xs" variant={g.id === sessionId ? 'filled' : 'light'} onClick={() => setSelected(g.id)}>
              {g.topic}
            </Button>
          ))}
        </Group>
      )}
      {sessionId ? <GrillSession cardId={cardId} sessionId={sessionId} /> : <Text c="dimmed" size="sm">No grill on this card yet.</Text>}
      <Decisions cardId={cardId} />
      <Proposals cardId={cardId} />
    </Stack>
  )
}

function StartGrill({ cardId, onStarted }: { cardId: string; onStarted: (id: string) => void }) {
  const start = useStartGrill(cardId)
  const [topic, setTopic] = useState('')
  const [people, setPeople] = useState('')
  const [decider, setDecider] = useState('')
  const submit = () => {
    if (!topic.trim()) return
    start.mutate(
      {
        topic: topic.trim(),
        people: people.split(',').map((p) => p.trim()).filter(Boolean),
        decider: decider.trim() || undefined,
      },
      { onSuccess: (started) => { setTopic(''); onStarted(started.sessionId) } },
    )
  }
  return (
    <Paper withBorder p="xs" data-testid="card-grill-start">
      <Group align="end" gap="xs" wrap="wrap">
        <TextInput label="Grill me on" placeholder="What should the agent interview people about?" value={topic} onChange={(e) => setTopic(e.currentTarget.value)} style={{ flex: 2 }} />
        <TextInput label="People (optional)" placeholder="alice, bob" value={people} onChange={(e) => setPeople(e.currentTarget.value)} style={{ flex: 1 }} />
        <TextInput label="Decider (optional)" placeholder="carol" value={decider} onChange={(e) => setDecider(e.currentTarget.value)} style={{ flex: 1 }} />
        <Button size="xs" leftSection={<TbFlame size={14} />} onClick={submit} loading={start.isPending} disabled={!topic.trim()}>
          Start
        </Button>
      </Group>
      {start.error && <Text size="xs" c="red">{getApiErrorMessage(start.error, 'Could not start the grill')}</Text>}
    </Paper>
  )
}

function GrillSession({ cardId, sessionId }: { cardId: string; sessionId: string }) {
  const { data, isLoading, error } = useCardGrill(cardId, sessionId)
  const resume = useResumeGrill(cardId, sessionId)
  const propose = useRequestProposal(cardId, sessionId)
  if (isLoading) return <Loader size="sm" />
  if (error || !data) return <Text size="xs" c="red">{getApiErrorMessage(error, 'The grill failed to load')}</Text>
  const s = data.session
  return (
    <Stack gap="xs" data-testid="card-grill-session">
      <Group justify="space-between" wrap="wrap">
        <Group gap={6}>
          <Title order={5}>{s.topic}</Title>
          <Badge size="xs" variant="light">{s.answered}/{s.questions} settled</Badge>
          {s.disputed > 0 && <Badge size="xs" color="red" data-testid="card-grill-disputed-count">{s.disputed} disputed</Badge>}
          {s.queued > 0 && <Badge size="xs" color="yellow">{s.queued} queued for the agent</Badge>}
          <Badge size="xs" variant="outline" color={data.agentAttached ? 'green' : 'gray'}>{data.agentAttached ? 'agent attached' : 'no agent attached'}</Badge>
        </Group>
        <Group gap={6}>
          <Anchor href={s.pageUrl} target="_blank" rel="noreferrer" size="sm">
            Open the grill page <TbExternalLink size={12} />
          </Anchor>
          {s.queued > 0 && data.agentAttached && (
            <Button size="compact-xs" variant="light" onClick={() => resume.mutate()} loading={resume.isPending}>Replay queued sends</Button>
          )}
          <Button size="compact-xs" variant="light" onClick={() => propose.mutate()} loading={propose.isPending}>Ask for card changes</Button>
        </Group>
      </Group>
      <Text size="xs" c="dimmed">
        Owner {s.owner}{s.decider ? `, decider ${s.decider}` : ''}{s.people.length > 0 ? ` · asked: ${s.people.join(', ')}` : ' · anyone signed in may answer'}
      </Text>
      {data.questions.map((q) => (
        <QuestionRow key={q.id} cardId={cardId} sessionId={sessionId} question={q} />
      ))}
      {data.pages.length > 0 && (
        <Group gap="xs">
          <Text size="xs" fw={600}>Agent pages:</Text>
          {data.pages.map((p) => (
            <Anchor key={p.name} href={p.url} target="_blank" rel="noreferrer" size="xs">{p.title ?? p.name} v{p.version}</Anchor>
          ))}
        </Group>
      )}
    </Stack>
  )
}

export function QuestionRow({ cardId, sessionId, question }: { cardId: string; sessionId: string; question: GrillQuestionDto }) {
  const settle = useSettleQuestion(cardId, sessionId)
  const options = Array.from(new Set(question.answers.map((a) => a.label)))
  return (
    <Paper
      withBorder
      p="xs"
      data-testid={`grill-question-${question.id}`}
      style={question.disputed ? { borderColor: 'var(--mantine-color-red-6)', borderWidth: 2 } : undefined}
    >
      <Group justify="space-between" wrap="nowrap">
        <Text size="sm" fw={600}>{question.id} · {question.title}</Text>
        <Group gap={4}>
          {question.removed && <Badge size="xs" color="gray">removed</Badge>}
          {question.disputed && <Badge size="xs" color="red" data-testid={`grill-disputed-${question.id}`}>answers differ</Badge>}
          <Badge size="xs" variant="light">{question.status}</Badge>
        </Group>
      </Group>
      {question.decisionLabel && (
        <Text size="xs">Decision: <b>{question.decisionLabel}</b>{question.settledBy ? ` (by ${question.settledBy})` : ''}</Text>
      )}
      {question.answers.map((a) => (
        <Text key={a.by} size="xs" c={question.disputed ? 'red' : undefined} data-testid={`grill-answer-${question.id}-${a.by}`}>
          {a.by}: {a.label}{a.note ? ` — ${a.note}` : ''}
        </Text>
      ))}
      {question.thread.length > 0 && (
        <Text size="xs" c="dimmed">{question.thread.length} message{question.thread.length === 1 ? '' : 's'} in the thread</Text>
      )}
      {question.disputed && options.length > 1 && (
        <Group gap={4} mt={4}>
          <Text size="xs">Settle as:</Text>
          {question.answers.map((a) => (
            <Button key={a.by} size="compact-xs" variant="light" loading={settle.isPending}
              onClick={() => settle.mutate({ question: question.id, ...settleBody(a.label), reason: `Settled on ${a.by}'s answer` })}>
              {a.label}
            </Button>
          ))}
          {settle.error && <Text size="xs" c="red">{getApiErrorMessage(settle.error, 'Only the owner or decider settles')}</Text>}
        </Group>
      )}
    </Paper>
  )
}

// A label reads "B: Files", "A: x + C: y", "ranked ..." or free text: an option label settles by its first letter.
function settleBody(label: string): { option?: string; text?: string } {
  const match = /^([A-Z]):/.exec(label)
  return match && !label.includes(' + ') ? { option: match[1] } : { text: label }
}

function Decisions({ cardId }: { cardId: string }) {
  const { data } = useCardDecisions(cardId)
  if (!data) return null
  return (
    <Paper withBorder p="xs" data-testid="card-decisions">
      <Code block style={{ whiteSpace: 'pre-wrap' }}>{data.markdown}</Code>
    </Paper>
  )
}

function Proposals({ cardId }: { cardId: string }) {
  const { data } = useCardProposals(cardId)
  if (!data || data.length === 0) return null
  return (
    <Stack gap="xs">
      <Title order={6}>Proposed card changes</Title>
      {data.map((p) => <ProposalRow key={p.id} cardId={cardId} proposal={p} />)}
    </Stack>
  )
}

function ProposalRow({ cardId, proposal }: { cardId: string; proposal: CardProposalDto }) {
  const decide = useDecideProposal(cardId)
  const [editing, setEditing] = useState(false)
  const [text, setText] = useState(proposal.proposedDescription)
  return (
    <Paper withBorder p="xs" data-testid={`card-proposal-${proposal.id}`}>
      <Group justify="space-between">
        <Text size="xs">
          {proposal.checkpoint} · by {proposal.proposedBy} · +{proposal.added}/-{proposal.removed}
          {proposal.reason ? ` · ${proposal.reason}` : ''}
        </Text>
        <Badge size="xs" color={proposal.status === 'accepted' ? 'green' : proposal.status === 'rejected' || proposal.status === 'superseded' ? 'gray' : 'blue'}>
          {proposal.status}{proposal.revisionNumber ? ` (revision ${proposal.revisionNumber})` : ''}
        </Badge>
      </Group>
      {proposal.status !== 'proposed' && proposal.resolutionNote && (
        <Text size="xs" c="dimmed" data-testid={`card-proposal-note-${proposal.id}`}>
          {proposal.resolutionNote}{proposal.resolvedBy && !proposal.resolutionNote.includes(proposal.resolvedBy) ? ` (${proposal.resolvedBy})` : ''}
        </Text>
      )}
      {proposal.stale && <Text size="xs" c="orange">The card changed since this was proposed.</Text>}
      {editing ? (
        <Textarea autosize minRows={4} value={text} onChange={(e) => setText(e.currentTarget.value)} />
      ) : (
        <Box component="pre" style={{ fontSize: 12, whiteSpace: 'pre-wrap', margin: 0 }}>
          {proposal.diff.split('\n').map((line, i) => (
            <span key={i} style={{ color: line.startsWith('+') ? 'var(--mantine-color-green-7)' : line.startsWith('-') ? 'var(--mantine-color-red-7)' : undefined }}>
              {line}
              {'\n'}
            </span>
          ))}
        </Box>
      )}
      {proposal.status === 'proposed' && (
        <Group gap="xs" mt={4}>
          <Button size="compact-xs" onClick={() => decide.mutate({ id: proposal.id, accept: true, description: editing ? text : undefined })} loading={decide.isPending}>
            {editing ? 'Accept edited' : 'Accept'}
          </Button>
          <Button size="compact-xs" variant="light" onClick={() => setEditing((e) => !e)}>{editing ? 'Show diff' : 'Edit'}</Button>
          <Button size="compact-xs" variant="subtle" color="gray" onClick={() => decide.mutate({ id: proposal.id, accept: false })}>Reject</Button>
          {decide.error && <Text size="xs" c="red">{getApiErrorMessage(decide.error, 'Only the owner or decider decides')}</Text>}
        </Group>
      )}
    </Paper>
  )
}
