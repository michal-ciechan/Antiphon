import {
  Alert, Anchor, Badge, Box, Button, Chip, Group, Loader, Menu, Paper, SegmentedControl, Stack, Text, TextInput, Tooltip, UnstyledButton,
} from '@mantine/core'
import { notifications } from '@mantine/notifications'
import { useQueryClient } from '@tanstack/react-query'
import { useMemo, useState, type ReactNode } from 'react'
import { TbChevronDown, TbChevronRight, TbCircleCheck, TbDots } from 'react-icons/tb'
import { Link, useNavigate, useSearchParams } from 'react-router'
import { useAsk, useInbox, type InboxItemDto } from '../../api/asks'
import type { AttentionItemDto } from '../../api/attention'
import { getApiErrorMessage } from '../../api/client'
import { teamHomeKeys, useNeedsMe, useRunNeedsMeAction, type NeedsMeActionDto, type NeedsMeChoiceDto, type NeedsMeItemDto,
  type NeedsMeLens } from '../../api/teamHome'
import { UserAvatar } from '../../shared/people/UserAvatar'
import { AttentionRowActions } from '../attention/AttentionPanel'
import { StandingRecoveryList } from '../attention/StandingRecoveryList'
import { partitionFleet, targetOf, visualOf } from '../attention/attentionVisuals'
import classes from './NeedsYou.module.css'
import { KIND_META, LENS_STORAGE_KEY } from './needsMeVisuals'
import { isNeedCategory, NEED_CATEGORIES, needsOf, parseOptions, waited, type Need, type NeedCategory } from './needsYouModel'
import { PushToggle } from './PushToggle'

/** The URL parameter that shows one category, so a link can open the list on it (`/?needs=questions`). */
const CATEGORY_PARAM = 'needs'
/** Kinds the category's title already says. */
const PLAIN_KINDS: ReadonlySet<NeedsMeItemDto['kind']> = new Set(['Code', 'Question', 'Decision'])
const SHORT_LIST = 6
const SHORT_INFO = 3

function storedLens(): NeedsMeLens {
  try {
    const value = window.localStorage.getItem(LENS_STORAGE_KEY)
    return value === 'team' || value === 'everyone' ? value : 'me'
  } catch {
    return 'me'
  }
}

/** Everything that waits for a person in one list, split by what to do, and answered where it stands. */
export function NeedsYouList({ now, start = null }: { now: number; start?: NeedCategory | null }) {
  const [lens, setLens] = useState<NeedsMeLens>(storedLens)
  const [params, setParams] = useSearchParams()
  const needs = useNeedsMe(lens)
  const inbox = useInbox()
  const { recovery, byCategory } = useMemo(() => {
    const { recovery, remaining } = partitionFleet(needs.data?.fleet)
    return { recovery, byCategory: needsOf(needs.data?.items ?? [], remaining, inbox.data ?? [], lens) }
  }, [needs.data, inbox.data, lens])
  const asked = params.get(CATEGORY_PARAM)
  const only = asked === 'all' ? null : isNeedCategory(asked) ? asked : start
  const show = (category: NeedCategory | null) =>
    setParams((previous) => {
      const next = new URLSearchParams(previous)
      if (category === start) next.delete(CATEGORY_PARAM)
      else next.set(CATEGORY_PARAM, category ?? 'all')
      return next
    }, { replace: true })
  const chooseLens = (value: string) => {
    setLens(value as NeedsMeLens)
    try {
      window.localStorage.setItem(LENS_STORAGE_KEY, value)
    } catch {
      // Storage blocked: the choice still applies for this visit.
    }
  }
  const present = NEED_CATEGORIES.filter((c) => (byCategory.get(c.key)?.length ?? 0) > 0 || c.key === only)
  // CARD-2933 review: the badge and "Nothing needs you" take the server's personal count, the number the header shows (gates my
  // team has not taken, notices and job reports included). The chips keep their own per-kind counts.
  const needYou = needs.data?.count ?? 0
  const nothing = lens === 'me' ? needYou === 0 : present.length === 0

  return (
    <Stack gap={8} data-testid="needs-you">
      <Group justify="space-between" gap="xs">
        <Group gap="xs">
          <Text fw={700} size="lg">{lens === 'me' ? 'Needs you' : lens === 'team' ? 'Needs your team' : 'Needs someone'}</Text>
          {needs.data && (
            <Tooltip label={`${needYou} need you: the number in the header`}>
              <Badge size="sm" variant={needYou > 0 ? 'filled' : 'light'} color={needYou > 0 ? 'danger' : 'gray'}
                data-testid="needs-you-count">{needYou}</Badge>
            </Tooltip>
          )}
        </Group>
        <Group gap="xs">
          <PushToggle />
          <SegmentedControl size="xs" value={lens} onChange={chooseLens} aria-label="Whose items to show"
            data={[{ value: 'me', label: 'Me' }, { value: 'team', label: 'My team' }, { value: 'everyone', label: 'Everyone' }]} />
        </Group>
      </Group>
      {needs.isLoading && <Group justify="center" py="lg"><Loader size="sm" /></Group>}
      {needs.error && (
        <Alert color="danger" title="Could not load what needs you">{getApiErrorMessage(needs.error,
          'No response from the server.')}</Alert>
      )}
      {needs.data && (
        <>
          <StandingRecoveryList items={recovery} />
          {present.length > 1 && (
            <Group gap={4} role="group" aria-label="Show one kind">
              <Chip size="xs" variant="light" checked={only === null} onChange={() => show(null)}>All</Chip>
              {present.map((c) => (
                <Chip key={c.key} size="xs" variant="light" color={c.color} checked={only === c.key} onChange={() => show(only === c.key
                  ? null : c.key)}>
                  {c.short} {byCategory.get(c.key)?.length ?? 0}
                </Chip>
              ))}
            </Group>
          )}
          {nothing && only === null && <NothingWaits lens={lens} />}
          <Paper withBorder={present.length > 0} radius="md" className={classes.root} style={{ overflow: 'hidden' }}>
            {present.filter((c) => only === null || c.key === only).map((c) => (
              <CategoryBlock key={c.key} category={c.key} needs={byCategory.get(c.key) ?? []} now={now} alone={only !== null} lens={lens}
                viewer={needs.data.login} />
            ))}
          </Paper>
        </>
      )}
    </Stack>
  )
}

function NothingWaits({ lens }: { lens: NeedsMeLens }) {
  return (
    <Paper withBorder radius="md" p="sm">
      <Group gap="xs" wrap="nowrap" align="flex-start">
        <TbCircleCheck size={18} color="var(--mantine-color-green-5)" style={{ flexShrink: 0 }} />
        <Text size="sm" c="dimmed">
          {lens === 'me' ? 'Nothing needs you right now.' : 'Nothing is waiting here.'} Reviews to decide, fixes,
            questions from agents and decisions on
          your cards show up here. <Anchor component={Link} to="/guides/get-started" size="sm">Get started</Anchor>
        </Text>
      </Group>
    </Paper>
  )
}

function CategoryBlock({ category, needs, now, alone, lens, viewer }: {
  category: NeedCategory
  needs: Need[]
  now: number
  alone: boolean
  lens: NeedsMeLens
  viewer: string
}) {
  const meta = NEED_CATEGORIES.find((c) => c.key === category)!
  const [closed, setClosed] = useState(false)
  const [all, setAll] = useState(false)
  const limit = category === 'info' ? SHORT_INFO : SHORT_LIST
  // One more row costs less than a button that shows one more row.
  const shown = alone || all || needs.length <= limit + 1 ? needs : needs.slice(0, limit)
  const late = needs.filter((n) => n.late).length
  const title = lens === 'me' ? meta.title : category === 'team' ? 'Nobody has taken these' : meta.title.replace(/^Yours: (.)/, (_,
    c: string) => c.toUpperCase())
  return (
    <section aria-label={title} data-testid={`needs-you-${category}`}>
      <UnstyledButton className={classes.band} aria-expanded={!closed} onClick={() => setClosed((c) => !c)}
        style={{ boxShadow: `inset 3px 0 0 var(--mantine-color-${meta.color}-6)` }}>
        {closed ? <TbChevronRight size={14} style={{ flexShrink: 0 }} /> : <TbChevronDown size={14} style={{ flexShrink: 0 }} />}
        <Text size="sm" fw={600} c={category === 'info' ? 'dimmed' : undefined}>{title}</Text>
        <Badge size="sm" variant="light" color={meta.color} style={{ flexShrink: 0 }}>{needs.length}</Badge>
        {late > 0 && <Text size="xs" c="danger.4" style={{ whiteSpace: 'nowrap' }}>{late} late</Text>}
        <Text size="xs" c="dimmed" truncate className={classes.hint}>{meta.hint}</Text>
      </UnstyledButton>
      {!closed && (
        <>
          {shown.map((need) => <NeedRow key={need.id} need={need} now={now} viewer={viewer} />)}
          {needs.length === 0 && <Text size="sm" c="dimmed" px={10} py={8}>Nothing here right now.</Text>}
          {shown.length < needs.length && (
            <Button variant="subtle" color="gray" size="compact-xs" m={6}
              onClick={() => setAll(true)}>Show {needs.length - shown.length} more</Button>
          )}
        </>
      )}
    </section>
  )
}

function NeedRow({ need, now, viewer }: { need: Need; now: number; viewer: string }) {
  if (need.type === 'note') return <NoteRow note={need.item} now={now} />
  if (need.type === 'machine') return <MachineRow item={need.item} now={now} />
  return <ItemRow item={need.item} now={now} quiet={need.category === 'info'} viewer={viewer} />
}

const Wait = ({ since, now, tone }: { since: string; now: number; tone?: 'danger' | 'warning' }) => (
  <Tooltip label={since ? `Since ${new Date(since).toLocaleString()}${tone ? `, ${tone === 'danger' ? 'late' : 'due soon'}` : ''}`
    : 'No start time'}>
    <Text size="xs" ff="monospace" fw={tone === 'danger' ? 700 : 400} c={tone ? `${tone}.4` : 'dimmed'}>{waited(since, now)}</Text>
  </Tooltip>
)

function Row({ id, kind, title, to, facts, children, wait, act, answer, quiet }: {
  id: string
  kind?: ReactNode
  title: string
  to: string | null
  facts?: ReactNode
  children?: ReactNode
  wait: ReactNode
  act?: ReactNode
  answer?: ReactNode
  quiet?: boolean
}) {
  return (
    <div className={quiet ? `${classes.row} ${classes.quiet}` : classes.row} data-testid={`needs-you-row-${id}`}>
      <div className={classes.wait}>{wait}</div>
      <div className={classes.main}>
        <div className={classes.head}>
          {to ? <Anchor component={Link} to={to} size="sm" c={quiet ? 'dimmed' : 'gray.1'}
            style={{ overflowWrap: 'anywhere' }}>{title}</Anchor>
            : <Text size="sm" style={{ overflowWrap: 'anywhere' }}>{title}</Text>}
          {kind}
          {facts}
        </div>
        {children}
      </div>
      {act && <div className={classes.act}><Group gap={4} justify="flex-end">{act}</Group></div>}
      {answer && <div className={classes.answer}>{answer}</div>}
    </div>
  )
}

/** The words of a wait: two lines, or all of them. */
function Words({ text, more, onMore }: { text: string; more: boolean; onMore: () => void }) {
  const long = text.length > 170 || text.split('\n').length > 2
  return (
    <>
      <Text size="xs" c="dimmed" lineClamp={more ? undefined : 2} style={{ whiteSpace: 'pre-wrap' }}>{text}</Text>
      {long && <Anchor component="button" type="button" size="xs" onClick={onMore}>{more ? 'Less' : 'All of it'}</Anchor>}
    </>
  )
}

function ItemRow({ item, now, quiet, viewer }: { item: NeedsMeItemDto; now: number; quiet: boolean; viewer: string }) {
  const [more, setMore] = useState(false)
  const meta = KIND_META[item.kind] ?? KIND_META.Code
  const { words, options } = useMemo(() => parseOptions(item.question ?? item.detail ?? ''), [item])
  const inline = item.actions.filter((a) => a.method !== null)
  const answers = inline.filter((a) => a.needsText || (a.choices?.length ?? 0) > 0)
  const buttons = inline.filter((a) => !answers.includes(a))
  const facts = [item.repo, item.team].filter(Boolean).join(' · ')
  return (
    <Row
      id={item.id} title={item.title} to={item.link} quiet={quiet}
      kind={!PLAIN_KINDS.has(item.kind) && <Badge size="xs" variant="light" color={meta.color}>{meta.label}</Badge>}
      wait={<Wait since={item.since} now={now} tone={item.slaState === 'Breached' ? 'danger' : item.slaState && item.slaState !== 'Ok'
        ? 'warning' : undefined} />}
      facts={(
        <>
          {facts && <Text size="xs" c="dimmed" ff="monospace">{facts}</Text>}
          {item.owner && item.owner !== viewer && <UserAvatar login={item.owner} size="xs" />}
        </>
      )}
      act={buttons.length > 0
        ? buttons.map((action) => <ActButton key={action.kind + action.url} action={action} />)
        : answers.length === 0 && !quiet && <Button component={Link} to={item.link} size="compact-xs" variant="light">Open</Button>}
      answer={answers.length > 0 && answers.map((action) => <AnswerBox key={action.kind + action.url} item={item} action={action}
        options={options} />)}
    >
      {words && <Words text={words} more={more} onMore={() => setMore((m) => !m)} />}
      {more && item.source === 'Ask' && <AskThread id={item.id.replace(/^ask:/, '')} />}
    </Row>
  )
}

/** What was said about a question so far. */
function AskThread({ id }: { id: string }) {
  const ask = useAsk(id)
  if (ask.isLoading) return <Loader size="xs" aria-label="Loading what was said" />
  return (ask.data?.thread ?? []).map((entry) => (
    <Text key={entry.seq} size="xs" c={entry.kind === 'refusal' ? 'danger.4' : 'dimmed'}>
      <b>{entry.author}</b>{entry.pending ? ' (waiting for the agent)' : ''}: {entry.text}
    </Text>
  ))
}

function ActButton({ action }: { action: NeedsMeActionDto }) {
  const run = useRunNeedsMeAction()
  const button = (
    <Button size="compact-xs" variant="light" color={run.isError ? 'danger' : undefined} loading={run.isPending} disabled={run.isSuccess}
      onClick={() => run.mutate({ action }, { onSuccess: () => notifications.show({ color: 'success',
        message: `${action.label}: done` }) })}>
      {action.label}
    </Button>
  )
  return (
    <>
      {action.kind === 'approve-gate' ? <Tooltip label="Approve the code as it was reviewed">{button}</Tooltip> : button}
      {run.isError && <Text size="xs" c="danger.4" role="alert">{getApiErrorMessage(run.error, `${action.label} failed`)}</Text>}
    </>
  )
}

/** The answers of an ask that do not settle it. */
const SIDE_CHOICES = new Set(['explain', 'defer'])

/** The server's answer to an ask: it can refuse in words with a 200. */
function refusalIn(result: unknown): string | null {
  const r = result as { applied?: unknown; reply?: unknown } | null | undefined
  return r?.applied === false && typeof r.reply === 'string' ? r.reply : null
}

/**
 * The options as buttons, then a box for your own words. An option sends at once, with anything typed as a note. A choice that needs a
 * reason asks for it in the same box. What was typed stays when the server refuses.
 */
function AnswerBox({ item, action,
  options }: { item: NeedsMeItemDto; action: NeedsMeActionDto; options: { id: string; label: string }[] }) {
  const run = useRunNeedsMeAction()
  const [text, setText] = useState('')
  const [reasonFor, setReasonFor] = useState<NeedsMeChoiceDto | null>(null)
  const [refusal, setRefusal] = useState<string | null>(null)
  const choices = (action.choices ?? []).filter((c) => c.id !== 'help')
  const isAsk = choices.length > 0
  const typed = text.trim()

  const send = (sent: { action: NeedsMeActionDto; text?: string; choice?: string }, done: string) => {
    setRefusal(null)
    run.mutate(sent, {
      onSuccess: (result) => {
        const refused = refusalIn(result)
        if (refused) return setRefusal(refused)
        setText('')
        setReasonFor(null)
        notifications.show({ color: 'success', message: done })
      },
      onError: (error) => setRefusal(getApiErrorMessage(error, 'The answer was not sent')),
    })
  }
  const pick = (option: { id: string; label: string }) =>
    send({ action, text: `${option.id}. ${option.label}${typed ? `\n\n${typed}` : ''}` }, `Answered: ${option.id}`)
  const choose = (choice: NeedsMeChoiceDto) => {
    if (choice.needsText && !typed) return setReasonFor(choice)
    send({ action, choice: choice.id, text: typed || undefined }, `${choice.label}: sent`)
  }
  const submit = () => {
    if (!typed) return
    if (reasonFor) choose(reasonFor)
    // Free words on an ask go to the agent as a question or a command, the way the Inbox sends them.
    else if (isAsk) send({ action: { ...action, choiceField: null, textField: 'text' }, text: typed }, 'Sent to the agent')
    else send({ action, text: typed }, 'Answer sent')
  }
  const side = choices.filter((c) => SIDE_CHOICES.has(c.id))
  const label = reasonFor ? (reasonFor.id === 'defer' ? 'For how long: 30m, 2h, 1d' : `Why: ${reasonFor.label.toLowerCase()}`)
    : isAsk ? 'Or ask something first' : options.length > 0 ? 'Or answer in your own words' : 'Your answer'
  return (
    <Stack gap={5}>
      {options.length > 0 && !isAsk && (
        <Group gap={5}>
          {options.map((o) => (
            <Button key={o.id} size="compact-xs" variant="light" className={classes.option} disabled={run.isPending} onClick={() => pick(o)}
              leftSection={<Text span size="xs" fw={700}>{o.id}</Text>}>
              {o.label}
            </Button>
          ))}
        </Group>
      )}
      <Group gap={5}>
        {choices.filter((c) => !SIDE_CHOICES.has(c.id)).map((c) => (
          <Button key={c.id} size="compact-xs" variant={reasonFor?.id === c.id ? 'filled' : 'light'} disabled={run.isPending}
            onClick={() => choose(c)}>{c.label}</Button>
        ))}
        {side.length > 0 && (
          <Menu withinPortal position="bottom-start">
            <Menu.Target><Button size="compact-xs" variant="subtle" color="gray" aria-label="More answers"><TbDots
              size={14} /></Button></Menu.Target>
            <Menu.Dropdown>{side.map((c) => <Menu.Item key={c.id} onClick={() => choose(c)}>{c.label}</Menu.Item>)}</Menu.Dropdown>
          </Menu>
        )}
        <TextInput size="xs" style={{ flex: '1 1 130px', minWidth: 0 }} aria-label={`${label} (${item.title})`} placeholder={label}
          value={text}
          onChange={(e) => setText(e.currentTarget.value)} onKeyDown={(e) => { if (e.key === 'Enter') submit() }} />
        <Button size="compact-sm" disabled={!typed} loading={run.isPending} onClick={submit}>Send</Button>
      </Group>
      {refusal && <Text size="xs" c="danger.4" role="alert">{refusal}</Text>}
    </Stack>
  )
}

function MachineRow({ item, now }: { item: AttentionItemDto; now: number }) {
  const navigate = useNavigate()
  const queryClient = useQueryClient()
  const [more, setMore] = useState(false)
  const visual = visualOf(item.kind)
  const Icon = visual.icon
  return (
    <Row
      id={item.kind} title={item.title} to={targetOf(item)}
      kind={(
        <Tooltip label={visual.hint} multiline w={280}>
          <Badge size="xs" variant="light" color={visual.color} leftSection={<Icon size={10} />}>{visual.label}</Badge>
        </Tooltip>
      )}
      wait={<Wait since={item.sinceUtc ?? ''} now={now} />}
      answer={item.actions.length > 0 && <AttentionRowActions item={item} onOpen={(to) => navigate(to)}
        onDone={() => void queryClient.invalidateQueries({ queryKey: teamHomeKeys.needsAll })} />}
    >
      <Text size="xs">{item.headline}</Text>
      {item.evidence && <Words text={item.evidence} more={more} onMore={() => setMore((m) => !m)} />}
    </Row>
  )
}

function NoteRow({ note, now }: { note: InboxItemDto; now: number }) {
  return (
    <Row id={note.id} quiet title={note.title} to={note.link} wait={<Wait since={note.createdAt} now={now} />}
      kind={<Badge size="xs" variant={note.readAt ? 'outline' : 'light'} color="gray">{note.readAt ? 'Note' : 'New note'}</Badge>}>
      {note.body && <Text size="xs" c="dimmed" lineClamp={1}>{note.body}</Text>}
    </Row>
  )
}

/** A page of its own address that is this list, opened on one category, with what only that page had below it. */
export function NeedsYouPage({ category, now, children }: { category: NeedCategory; now: number; children?: ReactNode }) {
  return (
    <Box maw={1100} data-testid="needs-you-page">
      <Stack gap="sm">
        <NeedsYouList now={now} start={category} />
        {children}
      </Stack>
    </Box>
  )
}

/** A folded block below the list. */
export function QuietFold({ title, hint, children }: { title: string; hint: string; children: ReactNode }) {
  const [open, setOpen] = useState(false)
  return (
    <Paper withBorder radius="md" className={classes.root} style={{ overflow: 'hidden' }}>
      <UnstyledButton className={classes.band} aria-expanded={open} onClick={() => setOpen((o) => !o)}>
        {open ? <TbChevronDown size={14} /> : <TbChevronRight size={14} />}
        <Text size="sm" fw={600}>{title}</Text>
        <Text size="xs" c="dimmed" truncate className={classes.hint}>{hint}</Text>
      </UnstyledButton>
      {open && <Box p="sm">{children}</Box>}
    </Paper>
  )
}
