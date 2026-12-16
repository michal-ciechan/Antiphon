import { UserAvatar } from '../../shared/people/UserAvatar'
import {
  Alert, Anchor, Badge, Button, Card, Container, Group, Image, Loader, Select, SimpleGrid, Stack, Text, TextInput, Title, Tooltip,
} from '@mantine/core'
import { useState } from 'react'
import { TbExternalLink, TbRefresh, TbRobot, TbRuler, TbUser } from 'react-icons/tb'
import { useSearchParams } from 'react-router'
import { getApiErrorMessage } from '../../api/client'
import {
  describeScreenFinding,
  useSaveScenarioOverride,
  useScenarioBook,
  useStartScenarioBook,
  type ScenarioJobDto,
  type ScenarioShotDto,
  type ScenarioStepViewDto,
  type ScreensRunDto,
} from '../../api/screens'
import { formatRelativeAgo } from '../home/tasks/homeTasksModel'

/**
 * GitHub #240: the scenario book at `/scenarios`. Each team job's steps (who, what they are trying to do), the step's screenshot at
 * desktop and phone width from the repo's default branch head, its simple and obvious scores (1 to 5) with the scorer's one-line
 * reason, the layout problems found, and a person's own score, which is kept when the book is made again. Antiphon remakes the book
 * when the Storybook project changes on the default branch; a pull request that lowers a step's score gets a flagged finding.
 */
export function ScenarioBookPage() {
  const [params, setParams] = useSearchParams()
  const repo = params.get('repo')
  const book = useScenarioBook(repo)
  const start = useStartScenarioBook()
  const data = book.data

  return (
    <Container size="xl" py="xl">
      <Stack gap="lg">
        <Group justify="space-between" align="flex-start">
          <div>
            <Title order={2}>Scenario book</Title>
            <Text size="sm" c="dimmed">
              Each team job, step by step, as the person doing it sees it. Scored 1 to 5 for simple (where do I look?) and obvious (what do I do, in
              how many clicks?). Advisory: it flags, it never blocks.
            </Text>
          </div>
          <Group gap="xs">
            {data && data.repos.length > 1 && (
              <Select
                aria-label="Repository"
                data={data.repos}
                value={data.repo}
                onChange={(value) => value && setParams({ repo: value })}
                w={260}
                allowDeselect={false}
              />
            )}
            {data?.repo && (
              <Button
                leftSection={<TbRefresh />}
                variant="light"
                loading={start.isPending}
                onClick={() => start.mutate({ repo: data.repo! })}
              >
                Make it now
              </Button>
            )}
          </Group>
        </Group>
        {start.isError && <Alert color="red" variant="light">{getApiErrorMessage(start.error, 'Could not start the scenario book')}</Alert>}
        {book.isLoading && <Loader aria-label="Loading the scenario book" />}
        {book.isError && <Alert color="red" title="Scenario book unavailable">{getApiErrorMessage(book.error, 'Could not load the scenario book')}</Alert>}
        {data && !data.repo && (
          <Alert color="gray" variant="light" title="No scenario book yet">
            Add <code>book: true</code> to <code>.antiphon/screens.yaml</code> and write stories with <code>parameters.scenario</code> under{' '}
            <code>src/scenarios/</code>. Antiphon makes the book at the default branch head.
          </Alert>
        )}
        {data?.pending && <PendingRun run={data.pending} />}
        {data?.run && <RunLine run={data.run} />}
        {data?.repo && data.run && data.jobs.length === 0 && (
          <Text c="dimmed">The book has no scenario steps: stories need <code>parameters.scenario</code>.</Text>
        )}
        {data?.repo && data.jobs.map((job) => <Job key={job.job} job={job} repo={data.repo!} />)}
      </Stack>
    </Container>
  )
}

function RunLine({ run }: { run: ScreensRunDto }) {
  return (
    <Group gap="xs">
      <Badge variant="light">{run.headSha.slice(0, 12)}</Badge>
      <Text size="sm" c="dimmed">
        {run.reason}
        {run.finishedAt ? ` · made ${formatRelativeAgo(run.finishedAt)}` : ''}
        {run.note ? ` · ${run.note}` : ''}
      </Text>
      {run.storybookUrl && (
        <Anchor href={run.storybookUrl} target="_blank" size="sm">
          Storybook <TbExternalLink size={12} />
        </Anchor>
      )}
    </Group>
  )
}

function PendingRun({ run }: { run: ScreensRunDto }) {
  const failed = run.status === 'failed'
  return (
    <Alert color={failed ? 'red' : 'blue'} variant="light" title={failed ? 'The newest book failed' : `A new book is ${run.status}`}>
      {failed ? (run.reason ?? 'The capture failed.') : `At ${run.headSha.slice(0, 12)}; the book below is the last one made.`}
    </Alert>
  )
}

function Job({ job, repo }: { job: ScenarioJobDto; repo: string }) {
  return (
    <Stack gap="sm" data-testid={`scenario-job-${job.job}`}>
      <Title order={3}>
        {job.job} {job.title}
      </Title>
      {job.steps.map((step) => (
        <Step key={step.storyId} step={step} repo={repo} />
      ))}
    </Stack>
  )
}

function Step({ step, repo }: { step: ScenarioStepViewDto; repo: string }) {
  const { scenario } = step
  return (
    <Card withBorder padding="md" data-testid={`scenario-step-${step.storyId}`}>
      <Stack gap="sm">
        <div>
          <Text fw={600}>
            {scenario.step}. {scenario.stepTitle ?? step.name}
          </Text>
          <Text size="sm" c="dimmed">
            {scenario.person ?? 'A team member'}
            {scenario.goal ? `: ${scenario.goal}` : ''}
          </Text>
        </div>
        <SimpleGrid cols={{ base: 1, md: step.shots.length > 1 ? 2 : 1 }} spacing="md">
          {step.shots.map((shot) => (
            <Shot key={shot.id} shot={shot} repo={repo} storyId={step.storyId} />
          ))}
        </SimpleGrid>
      </Stack>
    </Card>
  )
}

function Shot({ shot, repo, storyId }: { shot: ScenarioShotDto; repo: string; storyId: string }) {
  const { score } = shot
  return (
    <Stack gap={6}>
      <Group justify="space-between" gap="xs">
        <Text size="sm" fw={500}>
          {shot.viewport} · {shot.width}px
        </Text>
        {shot.storyUrl && (
          <Anchor href={shot.storyUrl} target="_blank" size="xs">
            Open story <TbExternalLink size={12} />
          </Anchor>
        )}
      </Group>
      {shot.url ? (
        <Anchor href={shot.url} target="_blank">
          <Image src={shot.url} alt={`${storyId} at ${shot.viewport}`} radius="sm" mah={shot.width < 800 ? 420 : 300} fit="contain" />
        </Anchor>
      ) : (
        <Text size="sm" c="dimmed">No screenshot.</Text>
      )}
      <Group gap="xs">
        <ScoreBadge label="Simple" value={score.simple} own={shot.override?.simple ?? null} />
        <ScoreBadge label="Obvious" value={score.obvious} own={shot.override?.obvious ?? null} />
        {score.by && (
          <Tooltip label={score.by === 'agent' ? 'Scored by the agent from the screenshot' : 'Scored by the rule (no score chain answered)'}>
            <Badge variant="outline" color="gray" leftSection={score.by === 'agent' ? <TbRobot size={12} /> : <TbRuler size={12} />}>
              {score.by}
            </Badge>
          </Tooltip>
        )}
      </Group>
      {score.why && <Text size="sm">{score.why}</Text>}
      {shot.findings.length > 0 && (
        <Stack gap={2}>
          {shot.findings.map((f, i) => (
            <Text key={i} size="xs" c="orange">
              {describeScreenFinding(f)}
            </Text>
          ))}
        </Stack>
      )}
      <OverrideForm shot={shot} repo={repo} storyId={storyId} />
    </Stack>
  )
}

function ScoreBadge({ label, value, own }: { label: string; value: number | null; own: number | null }) {
  const shown = own ?? value
  const color = shown === null ? 'gray' : shown >= 4 ? 'green' : shown === 3 ? 'yellow' : 'red'
  return (
    <Tooltip label={own !== null ? `A person scored ${own}; the scorer said ${value ?? 'nothing'}` : `${label}: ${value ?? 'not scored'} of 5`}>
      <Badge color={color} variant="light" leftSection={own !== null ? <TbUser size={12} /> : undefined}>
        {label} {shown ?? '–'}
      </Badge>
    </Tooltip>
  )
}

const SCORES = ['1', '2', '3', '4', '5']

/** A person's own scores and note for the step at this width; kept across books. */
function OverrideForm({ shot, repo, storyId }: { shot: ScenarioShotDto; repo: string; storyId: string }) {
  const [open, setOpen] = useState(false)
  const [simple, setSimple] = useState<string | null>(shot.override?.simple?.toString() ?? null)
  const [obvious, setObvious] = useState<string | null>(shot.override?.obvious?.toString() ?? null)
  const [note, setNote] = useState(shot.override?.note ?? '')
  const save = useSaveScenarioOverride()

  if (!open) {
    return (
      <Group gap="xs">
        <Button size="compact-xs" variant="subtle" onClick={() => setOpen(true)}>
          {shot.override ? 'Change my score' : 'Score it myself'}
        </Button>
        {shot.override && (
          <Text size="xs" c="dimmed">
            <UserAvatar login={shot.override.by} size="xs" /> {formatRelativeAgo(shot.override.updatedAt)}
            {shot.override.note ? `: ${shot.override.note}` : ''}
          </Text>
        )}
      </Group>
    )
  }

  return (
    <Stack gap={6}>
      <Group gap="xs" align="flex-end">
        <Select label="Simple" data={SCORES} value={simple} onChange={setSimple} clearable w={90} size="xs" />
        <Select label="Obvious" data={SCORES} value={obvious} onChange={setObvious} clearable w={90} size="xs" />
        <TextInput label="Why" value={note} onChange={(e) => setNote(e.currentTarget.value)} maxLength={1000} size="xs" style={{ flex: 1 }} />
      </Group>
      <Group gap="xs">
        <Button
          size="xs"
          loading={save.isPending}
          onClick={() =>
            save.mutate(
              { repo, storyId, viewport: shot.viewport, simple: simple ? Number(simple) : null, obvious: obvious ? Number(obvious) : null, note: note.trim() || null },
              { onSuccess: () => setOpen(false) },
            )
          }
        >
          Save
        </Button>
        <Button size="xs" variant="subtle" onClick={() => setOpen(false)}>
          Cancel
        </Button>
      </Group>
      {save.isError && <Alert color="red" variant="light">{getApiErrorMessage(save.error, 'Could not save the score')}</Alert>}
    </Stack>
  )
}
