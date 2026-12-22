import { useState } from 'react'
import {
  Alert, Anchor, Badge, Button, Card, Checkbox, Container, Group, Loader, SegmentedControl, Select, Stack, Text, TextInput, Title,
} from '@mantine/core'
import { getApiErrorMessage } from '../../api/client'
import {
  useActOnAsk, useAsk, useAskPreferences, useAsks, useChatLinks, useCreateChatLinkCode, useInbox, useRevokeChatLink, useSetAskPreferences,
  useSetChatLinkEnabled,
  type AskActionDto, type AskDto, type AskListState, type AskPreferencesDto, type AskPreferencesUpdate, type FindingDelivery,
} from '../../api/asks'
import { useSuggestion } from '../../shared/suggestions'
import { GuideLink } from '../guides/GuideLink'
import { useNow } from '../review/useNow'
import { NeedsYouPage, QuietFold } from '../teamHome/NeedsYouList'

// GitHub #183: the asks inbox. Open asks for the viewer with the kind's actions as buttons and a command box (the same commands
// every channel parses), the thread with prompts and agent replies, and the answered, expired and cancelled history. The older
// notifications (#182: grill invitations, disagreements, proposals) are listed below.

const STATE_COLOR: Record<string, string> = { Open: 'blue', Answered: 'green', Expired: 'gray', Cancelled: 'gray' }

export function AsksPage() {
  return useSuggestion('needs-you-links') ? <AsksInNeedsYou /> : <AsksPageToday />
}

/** What only the Inbox had stays below the list: the answered asks, and how asks reach the viewer. */
function AsksInNeedsYou() {
  return (
    <NeedsYouPage category="questions" now={useNow()}>
      <QuietFold title="Answered earlier" hint="who answered, and what"><AnsweredAsks /></QuietFold>
      <QuietFold title="How questions reach you" hint="chat accounts, quiet hours and digests"><ChatAccounts /></QuietFold>
    </NeedsYouPage>
  )
}

function AnsweredAsks() {
  const asks = useAsks('history')
  if (asks.isLoading) return <Loader size="sm" aria-label="Loading answered questions" />
  if (asks.isError)
    return <Alert color="red" title="Could not load them">{getApiErrorMessage(asks.error, 'No response from the server.')}</Alert>
  if (!asks.data?.length) return <Text size="sm" c="dimmed">No answered questions yet.</Text>
  return <Stack gap="xs">{asks.data.map((ask) => <AskCard key={ask.id} ask={ask} />)}</Stack>
}

function AsksPageToday() {
  const [state, setState] = useState<AskListState>('open')
  const asks = useAsks(state)
  const inbox = useInbox()
  return (
    <Container size="lg" py="xl">
      <Stack gap="lg">
        <div>
          <Title order={2}>Inbox</Title>
          <Text size="sm" c="dimmed">What Antiphon needs from you: gates to decide, questions to answer. Type /help on any ask for its commands.</Text>
        </div>
        <SegmentedControl
          value={state}
          onChange={(value) => setState(value as AskListState)}
          data={[{ value: 'open', label: 'Open' }, { value: 'history', label: 'History' }]}
          w={240}
        />
        {asks.isLoading && <Loader aria-label="Loading asks" />}
        {asks.isError && <Alert color="red" title="Asks unavailable">{getApiErrorMessage(asks.error, 'Could not load asks')}</Alert>}
        {asks.data?.length === 0 && <Text c="dimmed">{state === 'open' ? 'Nothing is waiting for you.' : 'No answered or expired asks yet.'}</Text>}
        {asks.data?.map((ask) => <AskCard key={ask.id} ask={ask} />)}
        {inbox.data && inbox.data.length > 0 && (
          <Stack gap="xs">
            <Title order={4}>Notifications</Title>
            {inbox.data.map((item) => (
              <Text key={item.id} size="sm" fw={item.readAt ? 400 : 600}>
                {item.link ? <Anchor href={item.link}>{item.title}</Anchor> : item.title}
              </Text>
            ))}
          </Stack>
        )}
        <ChatAccounts />
      </Stack>
    </Container>
  )
}

// GitHub #183 phase 2: link a Slack or Telegram account with a one-time code, then turn delivery on or off, or revoke the link.
export function ChatAccounts() {
  const links = useChatLinks()
  const createCode = useCreateChatLinkCode()
  const setEnabled = useSetChatLinkEnabled()
  const revoke = useRevokeChatLink()
  return (
    <Stack gap="xs" data-testid="chat-accounts">
      <Group justify="space-between" align="center">
        <Title order={4}>Chat accounts</Title>
        <GuideLink id="notifications" title="Notifications" />
      </Group>
      <Text size="sm" c="dimmed">Asks can also reach you in Slack or Telegram, where you can act on them. Link an account with a one-time code.</Text>
      {links.isError && <Alert color="red" variant="light">{getApiErrorMessage(links.error, 'Could not load chat accounts')}</Alert>}
      {links.data?.map((link) => (
        <Group key={link.id} gap="xs">
          <Badge variant="light">{link.provider}</Badge>
          <Text size="sm">{link.displayName ?? link.providerUserId}{link.workspace ? ` (${link.workspace})` : ''}</Text>
          <Button size="xs" variant="subtle" loading={setEnabled.isPending}
            onClick={() => setEnabled.mutate({ id: link.id, enabled: !link.enabled })}>
            {link.enabled ? 'Pause delivery' : 'Resume delivery'}
          </Button>
          <Button size="xs" variant="subtle" color="red" loading={revoke.isPending} onClick={() => revoke.mutate(link.id)}>Unlink</Button>
        </Group>
      ))}
      <Group gap="xs">
        <Button size="xs" variant="light" loading={createCode.isPending} onClick={() => createCode.mutate()}>Link a chat account</Button>
      </Group>
      {createCode.data && (
        <Alert color="blue" variant="light" title={`Link code: ${createCode.data.code}`}>{createCode.data.instructions}</Alert>
      )}
      {createCode.isError && <Alert color="red" variant="light">{getApiErrorMessage(createCode.error, 'Could not make a link code')}</Alert>}
      <FindingAsksPreference />
    </Stack>
  )
}

// GitHub #183 phase 3: findings on the viewer's pull requests come to their linked chat as asks unless they opt out here. The grill's
// Q5: every posted finding including Minor by default; each author picks digest-only or one message per finding, their own per-round
// cap and their own minimum severity.
function FindingAsksPreference() {
  const preferences = useAskPreferences()
  const save = useSetAskPreferences()
  if (!preferences.data) return null
  const { findingAsks, findingMinSeverity, findingMaxPerRound } = preferences.data
  return (
    <Stack gap={4}>
      <Checkbox
        label={`Send me findings on my pull requests (${findingMinSeverity.toLowerCase()} and above, at most ${findingMaxPerRound} per round)`}
        checked={findingAsks}
        disabled={save.isPending}
        onChange={(e) => save.mutate({ findingAsks: e.currentTarget.checked })}
      />
      <Text size="xs" c="dimmed">
        They reach your linked chat accounts, where you can answer /fixed, /wontfix &lt;reason&gt; (dismisses it on your own pull request) or
        /dispute &lt;reason&gt; (a reviewer decides). The PR thread works as before.
      </Text>
      {findingAsks && (
        <FindingDeliveryPreference
          key={`${preferences.data.findingDelivery ?? 'each'}|${preferences.data.ownFindingMaxPerRound ?? ''}|${preferences.data.ownFindingMinSeverity ?? ''}`}
          initial={preferences.data} save={save.mutate} saving={save.isPending} />
      )}
      {/* GitHub #284: the personal review chaser, in the same time zone as the quiet hours. */}
      <Checkbox
        label="Send me a review chaser: a scheduled list of my pull requests that wait on me (fixes, replies, failed checks, merges)"
        checked={preferences.data.chasers ?? true}
        disabled={save.isPending}
        onChange={(e) => save.mutate({ chasers: e.currentTarget.checked })}
        data-testid="ask-preferences-chasers"
      />
      {/* GitHub #298: the personal review stats digest (opt-in unless the instance says otherwise). */}
      <Checkbox
        label="Send me my review stats digest: my PRs reviewed, rounds, cost, findings and the gates I handled, against the last period"
        checked={preferences.data.statsDigests ?? false}
        disabled={save.isPending}
        onChange={(e) => save.mutate({ statsDigests: e.currentTarget.checked })}
        data-testid="ask-preferences-stats-digests"
      />
      <QuietHoursPreference key={`${preferences.data.quietHours ?? ''}|${preferences.data.timeZone ?? ''}|${preferences.data.digestMinutes ?? 0}`}
        initial={preferences.data} save={save.mutate} saving={save.isPending} />
      {save.isError && <Alert color="red" variant="light">{getApiErrorMessage(save.error, 'Could not save the preference')}</Alert>}
    </Stack>
  )
}

const SEVERITIES = ['Nit', 'Minor', 'Major', 'Blocker']

// GitHub #183 grill Q5: how findings reach the author: one message per finding or a digest only, their own cap and minimum severity.
function FindingDeliveryPreference({ initial, save, saving }: {
  initial: AskPreferencesDto
  save: (body: AskPreferencesUpdate) => void
  saving: boolean
}) {
  const [delivery, setDelivery] = useState<FindingDelivery>(initial.findingDelivery ?? 'each')
  const [cap, setCap] = useState(initial.ownFindingMaxPerRound ? String(initial.ownFindingMaxPerRound) : '')
  const [severity, setSeverity] = useState(initial.ownFindingMinSeverity ?? '')
  return (
    <Group gap="xs" align="end" data-testid="finding-delivery">
      <Select
        label="Findings arrive"
        value={delivery}
        onChange={(value) => setDelivery((value as FindingDelivery | null) ?? 'each')}
        data={[{ value: 'each', label: 'One message per finding' }, { value: 'digest', label: 'In a digest only' }]}
        w={200}
        allowDeselect={false}
      />
      <TextInput label={`Per round (default ${initial.defaultFindingMaxPerRound ?? 3})`} placeholder="default" value={cap}
        onChange={(e) => setCap(e.currentTarget.value)} w={150} />
      <Select
        label={`Lowest severity (default ${(initial.defaultFindingMinSeverity ?? 'Minor').toLowerCase()})`}
        placeholder="default"
        value={severity || null}
        onChange={(value) => setSeverity(value ?? '')}
        data={SEVERITIES}
        clearable
        w={210}
      />
      <Button size="xs" variant="light" loading={saving}
        onClick={() => save({ findingDelivery: delivery, findingMaxPerRound: Number.parseInt(cap, 10) || 0, findingMinSeverity: severity })}>
        Save finding delivery
      </Button>
    </Group>
  )
}

// GitHub #183 phase 4: quiet hours and a digest interval. Urgent kinds (gates) always come at once; the rest wait and come with a digest.
function QuietHoursPreference({ initial, save, saving }: {
  initial: AskPreferencesDto
  save: (body: { quietHours?: string; timeZone?: string; digestMinutes?: number }) => void
  saving: boolean
}) {
  const [quietHours, setQuietHours] = useState(initial.quietHours ?? '')
  const [timeZone, setTimeZone] = useState(initial.timeZone ?? '')
  const [digestMinutes, setDigestMinutes] = useState(String(initial.digestMinutes ?? 0))
  return (
    <Group gap="xs" align="end">
      <TextInput label="Quiet hours" placeholder="22:00-07:00" value={quietHours} onChange={(e) => setQuietHours(e.currentTarget.value)} w={140} />
      <TextInput label="Time zone" placeholder="Europe/London" value={timeZone} onChange={(e) => setTimeZone(e.currentTarget.value)} w={180} />
      <TextInput label="Digest every (minutes)" value={digestMinutes} onChange={(e) => setDigestMinutes(e.currentTarget.value)} w={160} />
      <Button size="xs" variant="light" loading={saving}
        onClick={() => save({ quietHours, timeZone, digestMinutes: Number.parseInt(digestMinutes, 10) || 0 })}>
        Save quiet hours
      </Button>
      <Text size="xs" c="dimmed">{initial.immediateKinds?.length ? `Always at once: ${initial.immediateKinds.join(', ')}.` : ''}</Text>
    </Group>
  )
}

function AskCard({ ask }: { ask: AskDto }) {
  const [open, setOpen] = useState(false)
  const [command, setCommand] = useState('')
  const [reasonFor, setReasonFor] = useState<AskActionDto | null>(null)
  const [reason, setReason] = useState('')
  const [reply, setReply] = useState<string | null>(null)
  const act = useActOnAsk()
  const detail = useAsk(open ? ask.id : null)
  const shown = detail.data ?? ask

  const send = (body: { text?: string; actionId?: string; reason?: string }) => {
    setReply(null)
    act.mutate({ id: ask.id, version: shown.version, ...body }, {
      onSuccess: (result) => {
        setReply(result.reply)
        setOpen(true)
        setCommand('')
        setReasonFor(null)
        setReason('')
      },
    })
  }

  const press = (action: AskActionDto) => {
    if (action.needsReason) {
      setReasonFor(action)
      return
    }
    if (action.confirm && !window.confirm(`${action.label}: ${action.description ?? 'are you sure?'}`)) return
    send({ actionId: action.id })
  }

  return (
    <Card withBorder padding="md" data-testid={`ask-${ask.id}`}>
      <Stack gap="xs">
        <Group justify="space-between" wrap="nowrap">
          <Text fw={600}>{shown.title}</Text>
          <Badge color={STATE_COLOR[shown.state] ?? 'gray'}>{shown.state}</Badge>
        </Group>
        <Text size="sm" style={{ whiteSpace: 'pre-wrap' }}>{shown.body}</Text>
        <Text size="xs" c="dimmed">
          Asked: {shown.recipients.map((r) => `${r.login} (${r.reason})`).join(', ') || 'nobody'}
          {shown.subject.link && <> · <Anchor size="xs" href={shown.subject.link}>Open the {shown.subject.kind.replace('-', ' ')}</Anchor></>}
          {shown.expiresAt && shown.state === 'Open' && <> · expires {new Date(shown.expiresAt).toLocaleString()}</>}
          {shown.deferredUntil && <> · deferred until {new Date(shown.deferredUntil).toLocaleString()}</>}
        </Text>
        {shown.state === 'Answered' && (
          <Text size="sm">Answered by {shown.answeredBy} ({shown.answerActionId}{shown.answerText ? `: ${shown.answerText}` : ''})</Text>
        )}
        {shown.closedReason && shown.state !== 'Open' && <Text size="sm" c="dimmed">{shown.closedReason}</Text>}
        {shown.canAct && (
          <Group gap="xs">
            {shown.actions.filter((a) => a.id !== 'help').map((action) => (
              <Button
                key={action.id}
                size="xs"
                variant={action.style === 'primary' ? 'filled' : 'light'}
                color={action.style === 'danger' ? 'red' : undefined}
                title={action.description ?? action.command}
                loading={act.isPending}
                onClick={() => press(action)}
              >
                {action.label}
              </Button>
            ))}
          </Group>
        )}
        {reasonFor && (
          <Group gap="xs" align="end">
            <TextInput
              label={reasonFor.id === 'defer' ? 'For how long (30m, 2h, 1d)' : `Why (${reasonFor.label})`}
              value={reason}
              onChange={(e) => setReason(e.currentTarget.value)}
              style={{ flex: 1 }}
            />
            <Button size="xs" disabled={!reason.trim()} onClick={() => send({ actionId: reasonFor.id, reason })}>Send</Button>
            <Button size="xs" variant="subtle" onClick={() => setReasonFor(null)}>Cancel</Button>
          </Group>
        )}
        <Group gap="xs" align="end">
          <TextInput
            aria-label="Command or question"
            placeholder={shown.allowsPrompt ? '/accept, /reject <reason>, /help, or ask a question' : '/help'}
            value={command}
            onChange={(e) => setCommand(e.currentTarget.value)}
            onKeyDown={(e) => { if (e.key === 'Enter' && command.trim()) send({ text: command }) }}
            style={{ flex: 1 }}
          />
          <Button size="xs" variant="light" disabled={!command.trim()} onClick={() => send({ text: command })}>Send</Button>
          <Button size="xs" variant="subtle" onClick={() => setOpen((o) => !o)}>{open ? 'Hide thread' : 'Thread'}</Button>
        </Group>
        {reply && <Alert color="blue" variant="light">{reply}</Alert>}
        {act.isError && <Alert color="red" variant="light">{getApiErrorMessage(act.error, 'The action was refused')}</Alert>}
        {open && (
          <Stack gap={4}>
            {detail.isLoading && <Loader size="xs" aria-label="Loading thread" />}
            {shown.thread.map((entry) => (
              <Text key={entry.seq} size="xs" c={entry.kind === 'refusal' ? 'red' : entry.kind === 'reply' ? undefined : 'dimmed'}>
                <b>{entry.author}</b> · {entry.kind}{entry.pending ? ' (waiting for the agent)' : ''}: {entry.text}
              </Text>
            ))}
          </Stack>
        )}
      </Stack>
    </Card>
  )
}
