import {
  Alert,
  Anchor,
  Badge,
  Box,
  Button,
  Code,
  Group,
  Image,
  Loader,
  Paper,
  SegmentedControl,
  SimpleGrid,
  Stack,
  Text,
  Textarea,
} from '@mantine/core'
import { useMemo, useRef, useState, type CSSProperties, type PointerEvent as ReactPointerEvent } from 'react'
import { TbAlertTriangle, TbExternalLink, TbMessagePlus, TbPhoto, TbRefresh, TbRobot, TbUser } from 'react-icons/tb'
import { getApiErrorMessage } from '../../api/client'
import {
  useAddScreenComment,
  useScreens,
  useSendScreenComments,
  useStartScreensRun,
  type ScreenCommentDto,
  type ScreenFindingDto,
  type ScreenRectDto,
  type ScreenShotDto,
  type ScreenSide,
  type ScreensRunDto,
  type ScreensViewDto,
} from '../../api/screens'

/**
 * GitHub #238: the change page's Screens tab. Per affected story: before (base), after (head) and their diff at each viewport, the
 * layout check's findings, the agent's note on the run, and Open in Storybook (the head build, live). Drag a rectangle on a
 * screenshot to pin a comment to it; send the open comments to the building agent (its push starts a new run, which regenerates
 * the screenshots) or to the author as a PR comment. Advisory: nothing waits on screens.
 */
export function ScreensPanel({ repo, prNumber }: { repo: string; prNumber: number }) {
  const screens = useScreens(repo, prNumber)
  if (screens.isLoading)
    return (
      <Group p="sm">
        <Loader size="xs" />
        <Text size="sm" c="dimmed">
          Loading screens…
        </Text>
      </Group>
    )
  if (screens.error || !screens.data)
    return (
      <Alert color="red" title="Could not load screens">
        {getApiErrorMessage(screens.error, 'Try again in a moment.')}
      </Alert>
    )
  return <ScreensView data={screens.data} />
}

const STATUS_COLOR: Record<string, string> = { queued: 'gray', running: 'blue', done: 'teal', failed: 'red', skipped: 'gray' }

export function ScreensView({ data }: { data: ScreensViewDto }) {
  const stories = useMemo(() => groupStories(data.shots), [data.shots])
  return (
    <Stack gap="md" data-testid="screens">
      <RunSummary data={data} />
      {data.run?.note && (
        <Paper withBorder radius="md" p="sm" data-testid="screens-note">
          <Group gap={6} mb={4}>
            {data.run.noteBy === 'agent' ? <TbRobot size={14} /> : <TbAlertTriangle size={14} />}
            <Text fw={600} size="sm">
              {data.run.noteBy === 'agent' ? 'Visual check (agent)' : 'Visual check (rule)'}
            </Text>
          </Group>
          <Text size="sm" style={{ whiteSpace: 'pre-wrap' }}>
            {data.run.note}
          </Text>
        </Paper>
      )}
      <CommentsBar data={data} />
      {stories.map((story) => (
        <StoryCard key={story.storyId} story={story} data={data} />
      ))}
    </Stack>
  )
}

function RunSummary({ data }: { data: ScreensViewDto }) {
  const start = useStartScreensRun()
  const run = data.run
  const canStart = !run || run.status === 'failed' || run.status === 'skipped'
  return (
    <Paper withBorder radius="md" p="sm" data-testid="screens-run">
      <Stack gap={6}>
        <Group gap="xs" justify="space-between" wrap="wrap">
          <Group gap="xs">
            <TbPhoto size={16} />
            <Text fw={700}>Screens</Text>
            <Badge size="sm" variant="light" color="cyan">
              Advisory
            </Badge>
            {run && (
              <Badge size="sm" variant="light" color={STATUS_COLOR[run.status] ?? 'gray'} data-testid="screens-status">
                {run.status}
              </Badge>
            )}
          </Group>
          <Group gap="xs">
            {run?.storybookUrl && (
              <Button size="xs" variant="default" component="a" href={run.storybookUrl} target="_blank" rel="noreferrer" rightSection={<TbExternalLink size={12} />}>
                Storybook (head)
              </Button>
            )}
            {canStart && (
              <Button
                size="xs"
                variant="default"
                leftSection={<TbRefresh size={12} />}
                loading={start.isPending}
                onClick={() => start.mutate({ repo: data.repo, prNumber: data.prNumber })}
              >
                {run ? 'Run again' : 'Run screens'}
              </Button>
            )}
          </Group>
        </Group>
        <Text size="sm" c="dimmed">
          {summaryLine(run)}
        </Text>
        {start.error && (
          <Text size="xs" c="red">
            {getApiErrorMessage(start.error, 'Could not start a run.')}
          </Text>
        )}
        {run?.status === 'failed' && run.log && (
          <Code block style={{ maxHeight: 200, overflow: 'auto', fontSize: 11 }}>
            {run.log}
          </Code>
        )}
      </Stack>
    </Paper>
  )
}

function summaryLine(run: ScreensRunDto | null): string {
  if (!run) return 'No screens run for this pull request yet. A run starts when its repo has .antiphon/screens.yaml and the change touches its folder.'
  const head = run.headSha.slice(0, 10)
  switch (run.status) {
    case 'queued':
      return `Queued for head ${head}.`
    case 'running':
      return `Building Storybook and capturing head ${head}…`
    case 'done':
      return run.stories === 0
        ? `No story is affected at head ${head}.`
        : `${run.changed} of ${run.stories} ${run.stories === 1 ? 'story' : 'stories'} changed on screen at head ${head}`
            + (run.flagged > 0 ? `, ${run.flagged} flagged control${run.flagged === 1 ? '' : 's'}.` : '.')
    case 'failed':
      return `Failed at head ${head}: ${run.reason ?? 'see the log'}`
    default:
      return `Skipped at head ${head}: ${run.reason ?? 'nothing to capture'}.`
  }
}

function CommentsBar({ data }: { data: ScreensViewDto }) {
  const send = useSendScreenComments()
  const [note, setNote] = useState('')
  const open = data.comments.filter((c) => c.state === 'open')
  const sent = data.comments.length - open.length
  if (data.comments.length === 0) return null
  return (
    <Paper withBorder radius="md" p="sm" data-testid="screens-comments">
      <Stack gap={6}>
        <Text size="sm">
          {open.length} open comment{open.length === 1 ? '' : 's'}
          {sent > 0 ? `, ${sent} sent` : ''}
        </Text>
        {open.length > 0 && (
          <Group gap="xs" align="flex-end" wrap="wrap">
            <Textarea
              size="xs"
              autosize
              minRows={1}
              w={320}
              placeholder="Note for all comments (optional)"
              value={note}
              onChange={(e) => setNote(e.currentTarget.value)}
              aria-label="Note for the comments"
            />
            <Button
              size="xs"
              leftSection={<TbRobot size={12} />}
              disabled={!data.canSendToAgent}
              title={data.cannotSendReason ?? undefined}
              loading={send.isPending && send.variables?.to === 'agent'}
              onClick={() => send.mutate({ repo: data.repo, prNumber: data.prNumber, to: 'agent', note: note || null })}
            >
              Send to agent
            </Button>
            <Button
              size="xs"
              variant="default"
              leftSection={<TbUser size={12} />}
              loading={send.isPending && send.variables?.to === 'author'}
              onClick={() => send.mutate({ repo: data.repo, prNumber: data.prNumber, to: 'author', note: note || null })}
            >
              Send to author
            </Button>
          </Group>
        )}
        {!data.canSendToAgent && data.cannotSendReason && open.length > 0 && (
          <Text size="xs" c="dimmed">
            {data.cannotSendReason}
          </Text>
        )}
        {send.data && (
          <Text size="xs" c="teal" data-testid="screens-sent">
            {send.data.message}
          </Text>
        )}
        {send.error && (
          <Text size="xs" c="red">
            {getApiErrorMessage(send.error, 'Could not send the comments.')}
          </Text>
        )}
      </Stack>
    </Paper>
  )
}

interface StoryGroup {
  storyId: string
  title: string
  name: string
  file: string | null
  why: string | null
  shots: ScreenShotDto[]
  changed: boolean
}

function groupStories(shots: ScreenShotDto[]): StoryGroup[] {
  const groups = new Map<string, StoryGroup>()
  for (const shot of shots) {
    const group = groups.get(shot.storyId) ?? { storyId: shot.storyId, title: shot.title, name: shot.name, file: shot.file, why: shot.why, shots: [], changed: false }
    group.shots.push(shot)
    group.changed ||= shot.changed
    groups.set(shot.storyId, group)
  }
  // Changed stories first, then by title.
  return [...groups.values()].sort((a, b) => Number(b.changed) - Number(a.changed) || a.title.localeCompare(b.title) || a.name.localeCompare(b.name))
}

type Mode = 'side' | 'diff'

function StoryCard({ story, data }: { story: StoryGroup; data: ScreensViewDto }) {
  const [viewport, setViewport] = useState(story.shots[0]?.viewport ?? 'desktop')
  const [mode, setMode] = useState<Mode>('side')
  const shot = story.shots.find((s) => s.viewport === viewport) ?? story.shots[0]
  if (!shot) return null
  const comments = data.comments.filter((c) => c.storyId === story.storyId && c.viewport === shot.viewport)
  const introduced = shot.findings.filter((f) => f.introduced)
  return (
    <Paper withBorder radius="md" p="sm" data-testid={`screens-story-${story.storyId}`}>
      <Stack gap="xs">
        <Group justify="space-between" wrap="wrap" gap="xs">
          <Stack gap={0}>
            <Group gap={6}>
              <Text fw={700} size="sm">
                {story.title} / {story.name}
              </Text>
              {!shot.beforeUrl ? (
                <Badge size="xs" color="blue" variant="light">
                  new
                </Badge>
              ) : !shot.afterUrl ? (
                <Badge size="xs" color="gray" variant="light">
                  removed
                </Badge>
              ) : shot.changed ? (
                <Badge size="xs" color="orange" variant="light">
                  {(shot.diffRatio * 100).toFixed(1)}% changed
                </Badge>
              ) : (
                <Badge size="xs" color="teal" variant="light">
                  unchanged
                </Badge>
              )}
              {introduced.length > 0 && (
                <Badge size="xs" color="red" variant="filled">
                  {introduced.length} flagged
                </Badge>
              )}
            </Group>
            <Text size="xs" c="dimmed">
              {[story.why, story.file].filter(Boolean).join(' · ')}
            </Text>
          </Stack>
          <Group gap="xs">
            {story.shots.length > 1 && (
              <SegmentedControl
                size="xs"
                value={shot.viewport}
                onChange={setViewport}
                data={story.shots.map((s) => ({ value: s.viewport, label: `${s.viewport} ${s.width}` }))}
                aria-label="Viewport"
              />
            )}
            {shot.diffUrl && (
              <SegmentedControl
                size="xs"
                value={mode}
                onChange={(v) => setMode(v as Mode)}
                data={[
                  { value: 'side', label: 'Before / after' },
                  { value: 'diff', label: 'Diff' },
                ]}
                aria-label="Show"
              />
            )}
            {shot.storyUrl && (
              <Anchor href={shot.storyUrl} target="_blank" rel="noreferrer" size="sm">
                Open in Storybook <TbExternalLink size={11} />
              </Anchor>
            )}
          </Group>
        </Group>
        {mode === 'diff' && shot.diffUrl ? (
          <Shot label="Diff" side="diff" url={shot.diffUrl} shot={shot} data={data} comments={comments} />
        ) : (
          <SimpleGrid cols={{ base: 1, md: 2 }} spacing="xs">
            <Shot label="Before (base)" side="before" url={shot.beforeUrl} shot={shot} data={data} comments={comments} />
            <Shot label="After (head)" side="after" url={shot.afterUrl} shot={shot} data={data} comments={comments} />
          </SimpleGrid>
        )}
        {shot.findings.length > 0 && (
          <Stack gap={2} data-testid="screens-findings">
            {shot.findings.map((f, i) => (
              <Group key={i} gap={6} wrap="nowrap">
                <Badge size="xs" color={f.introduced ? 'red' : 'gray'} variant={f.introduced ? 'filled' : 'light'} style={{ flexShrink: 0 }}>
                  {f.introduced ? `new ${f.kind}` : f.kind}
                </Badge>
                <Text size="xs">
                  {describeFinding(f)}
                </Text>
              </Group>
            ))}
          </Stack>
        )}
        {comments.length > 0 && (
          <Stack gap={2}>
            {comments.map((c, i) => (
              <Text key={c.id} size="xs" data-testid="screens-comment">
                <b>{i + 1}.</b> @{c.author} ({c.side}): {c.body}{' '}
                <Text span size="xs" c={c.state === 'sent' ? 'teal' : 'dimmed'}>
                  {c.state === 'sent' ? `sent to ${c.sentTo}` : 'open'}
                </Text>
              </Text>
            ))}
          </Stack>
        )}
      </Stack>
    </Paper>
  )
}

/** The layout check's finding in words (the server's ScreensService.Describe says the same). */
function describeFinding(f: ScreenFindingDto): string {
  if (f.kind === 'overlap') return `${f.element} overlaps ${f.other ?? 'another control'}`
  if (f.kind === 'clipped') return `${f.element} is clipped${f.other ? ` by ${f.other}` : ''}`
  if (f.kind === 'render-error') return `the story failed to render${f.other ? `: ${f.other}` : ''}`
  return `${f.element}: ${f.kind}`
}

/** One screenshot with its comment rectangles; drag on it to draw a new one, then say what to change. */
function Shot({
  label,
  side,
  url,
  shot,
  data,
  comments,
}: {
  label: string
  side: ScreenSide
  url: string | null
  shot: ScreenShotDto
  data: ScreensViewDto
  comments: ScreenCommentDto[]
}) {
  const add = useAddScreenComment()
  const box = useRef<HTMLDivElement>(null)
  const [start, setStart] = useState<{ x: number; y: number } | null>(null)
  const [rect, setRect] = useState<ScreenRectDto | null>(null)
  const [body, setBody] = useState('')
  const mine = comments.filter((c) => c.side === side)
  if (!url)
    return (
      <Stack gap={4}>
        <Text size="xs" c="dimmed">
          {label}
        </Text>
        <Box p="md" style={{ border: '1px dashed var(--mantine-color-dark-4)', borderRadius: 6 }}>
          <Text size="xs" c="dimmed">
            {side === 'before' ? 'Not at the base (a new story).' : 'Not at the head (a removed story).'}
          </Text>
        </Box>
      </Stack>
    )
  const point = (e: ReactPointerEvent) => {
    const r = box.current!.getBoundingClientRect()
    return { x: clamp((e.clientX - r.left) / (r.width || 1)), y: clamp((e.clientY - r.top) / (r.height || 1)) }
  }
  const onDown = (e: ReactPointerEvent) => {
    const p = point(e)
    setStart(p)
    setRect({ x: p.x, y: p.y, width: 0, height: 0 })
  }
  const onMove = (e: ReactPointerEvent) => {
    if (!start) return
    const p = point(e)
    setRect({ x: Math.min(start.x, p.x), y: Math.min(start.y, p.y), width: Math.abs(p.x - start.x), height: Math.abs(p.y - start.y) })
  }
  const onUp = () => {
    setStart(null)
    if (rect && (rect.width < 0.01 || rect.height < 0.01)) setRect(null)
  }
  const save = () => {
    if (!rect || !data.run) return
    add.mutate(
      { repo: data.repo, prNumber: data.prNumber, runId: data.run.id, storyId: shot.storyId, viewport: shot.viewport, side, rect, body },
      {
        onSuccess: () => {
          setRect(null)
          setBody('')
        },
      },
    )
  }
  return (
    <Stack gap={4}>
      <Group justify="space-between" gap={4}>
        <Text size="xs" c="dimmed">
          {label} · drag to comment
        </Text>
        <Button
          size="compact-xs"
          variant="subtle"
          leftSection={<TbMessagePlus size={12} />}
          onClick={() => setRect({ x: 0, y: 0, width: 1, height: 1 })}
          aria-label={`Comment on the whole ${side} screenshot`}
        >
          Whole screenshot
        </Button>
      </Group>
      <Box
        ref={box}
        pos="relative"
        style={{ cursor: 'crosshair', userSelect: 'none', touchAction: 'none' }}
        onPointerDown={onDown}
        onPointerMove={onMove}
        onPointerUp={onUp}
        data-testid={`screens-shot-${side}`}
      >
        <Image src={url} alt={`${shot.title} / ${shot.name} ${label} at ${shot.viewport}`} draggable={false} radius="sm" />
        {mine.map((c) => (
          <Box key={c.id} style={overlay(c.rect, c.state === 'sent' ? 'teal' : 'yellow')} title={`${c.author}: ${c.body}`}>
            <Text size="10px" fw={700} c="dark" bg={c.state === 'sent' ? 'teal.3' : 'yellow.4'} px={3} style={{ position: 'absolute', top: -14, left: -1 }}>
              {comments.indexOf(c) + 1}
            </Text>
          </Box>
        ))}
        {side === 'after' &&
          shot.findings
            .filter((f) => f.introduced && f.rect)
            .map((f, i) => (
              <Box key={`f${i}`} style={overlay(pixelsToFraction(f.rect!, shot), 'red')} title={f.element} data-testid="screens-finding-box" />
            ))}
        {rect && <Box style={overlay(rect, 'cyan')} data-testid="screens-draft-rect" />}
      </Box>
      {rect && !start && (
        <Group gap="xs" align="flex-end">
          <Textarea
            size="xs"
            autosize
            minRows={1}
            w={300}
            placeholder="What should change here?"
            value={body}
            onChange={(e) => setBody(e.currentTarget.value)}
            aria-label={`Comment on the ${side} screenshot`}
            autoFocus
          />
          <Button size="xs" disabled={body.trim().length === 0} loading={add.isPending} onClick={save}>
            Add comment
          </Button>
          <Button size="xs" variant="subtle" onClick={() => setRect(null)}>
            Cancel
          </Button>
          {add.error && (
            <Text size="xs" c="red">
              {getApiErrorMessage(add.error, 'Could not add the comment.')}
            </Text>
          )}
        </Group>
      )}
    </Stack>
  )
}

function clamp(v: number) {
  return Math.min(1, Math.max(0, Number.isFinite(v) ? v : 0))
}

/** Findings are in CSS pixels of the viewport; the screenshot is the viewport, so divide by its size. */
function pixelsToFraction(rect: ScreenRectDto, shot: ScreenShotDto): ScreenRectDto {
  const w = shot.width || 1
  const h = shot.height || 1
  return { x: clamp(rect.x / w), y: clamp(rect.y / h), width: clamp(rect.width / w), height: clamp(rect.height / h) }
}

function overlay(rect: ScreenRectDto, color: string): CSSProperties {
  return {
    position: 'absolute',
    left: `${rect.x * 100}%`,
    top: `${rect.y * 100}%`,
    width: `${rect.width * 100}%`,
    height: `${rect.height * 100}%`,
    border: `2px solid var(--mantine-color-${color}-5)`,
    background: `color-mix(in srgb, var(--mantine-color-${color}-5) 12%, transparent)`,
    pointerEvents: 'none',
  }
}
