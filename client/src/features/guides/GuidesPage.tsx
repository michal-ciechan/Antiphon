import { Alert, Anchor, Badge, Button, Group, Paper, SimpleGrid, Skeleton, Stack, Text } from '@mantine/core'
import { TbBook, TbExternalLink } from 'react-icons/tb'
import { Link } from 'react-router'
import { getApiErrorMessage } from '../../api/client'
import { useGuides, type GuideOwnRepoDto, type GuideRepoDto, type GuideSummaryDto } from '../../api/guides'
import { useByoaPageContext } from '../byoa/byoaContext'
import { CopyGuidePrompt } from './CopyGuidePrompt'

/**
 * GitHub #241: the Guides page (`/guides`, the header's help entry). Each configuration guide with what it sets up and when you need
 * it, a link to read it (`/guides/:id`, also Markdown at `/byoa/{id}.md`), and a copy prompt for your own coding agent.
 */
export function GuidesPage() {
  const guides = useGuides()
  useByoaPageContext({
    area: 'other',
    title: 'Guides',
    route: '/guides',
    links: [{ label: 'The guide index as Markdown', href: `${window.location.origin}/byoa/index.md` }],
    apiRoutes: [{ method: 'GET', path: '/api/guides', description: 'the configuration guides and the repos Antiphon follows' }],
  })
  const repos = (guides.data?.repos ?? []).map((r) => r.repo)
  const yourRepos = guides.data?.yourRepos ?? []
  return (
    <Stack gap="md" p="md" maw={1200} mx="auto" data-testid="guides-page">
      <Stack gap={4}>
        <Group gap={8}>
          <TbBook size={22} />
          <Text fw={700} size="xl">
            Guides
          </Text>
        </Group>
        <Text size="sm" c="dimmed" maw={820}>
          How to set Antiphon up. Read a guide, or copy its prompt into your own coding agent (Claude Code, Codex, ...): the prompt
          carries what Antiphon knows about your repo, and the agent opens the change as a pull request. How to use Antiphon from your
          agent is in the{' '}
          <Anchor component={Link} to="/byoa/index" size="sm">
            BYOA guides
          </Anchor>
          .
        </Text>
      </Stack>
      {guides.isLoading ? (
        <SimpleGrid cols={{ base: 1, md: 2 }}>
          {[0, 1, 2, 3].map((i) => (
            <Skeleton key={i} h={150} radius="md" />
          ))}
        </SimpleGrid>
      ) : guides.error ? (
        <Alert color="red" title="Could not load the guides">
          {getApiErrorMessage(guides.error, 'No response from the server.')}
        </Alert>
      ) : (
        <>
          {guides.data?.canSeeRepos && <NeedsSetup repos={guides.data.repos} />}
          {!guides.data?.canSeeRepos && yourRepos.length > 0 && <YourRepos repos={yourRepos} />}
          <SimpleGrid cols={{ base: 1, md: 2 }} spacing="md">
            {(guides.data?.guides ?? []).map((guide) => (
              <GuideCard
                key={guide.id}
                guide={guide}
                repos={repos}
                yourRepos={yourRepos}
                state={guides.data?.canSeeRepos ? stateFor(guide, guides.data.repos) : null}
              />
            ))}
          </SimpleGrid>
          {guides.data?.canSeeRepos && guides.data.repos.length > 0 && <FollowedRepos repos={guides.data.repos} />}
        </>
      )}
    </Stack>
  )
}

/** A short "set up on N of M repos" hint for the repo guides, from what Antiphon follows. */
function stateFor(guide: GuideSummaryDto, repos: GuideRepoDto[]): string | null {
  if (repos.length === 0) return guide.id === 'add-a-repo' ? 'Antiphon follows no repo yet' : null
  if (guide.id === 'flows') {
    const own = repos.filter((r) => r.flows === 'declared').length
    return `${own} of ${repos.length} repo${repos.length === 1 ? '' : 's'} with their own flows`
  }
  if (guide.id === 'after-merge') {
    const withEnvironments = repos.filter((r) => r.environments > 0).length
    return `${withEnvironments} of ${repos.length} with environments`
  }
  if (guide.id === 'screens') {
    const screened = repos.filter((r) => r.screens).length
    return `${screened} of ${repos.length} with screens`
  }
  if (guide.id === 'add-a-repo') return `Antiphon follows ${repos.length} repo${repos.length === 1 ? '' : 's'}`
  return null
}

function GuideCard({
  guide,
  repos,
  yourRepos,
  state,
}: {
  guide: GuideSummaryDto
  repos: string[]
  yourRepos: GuideOwnRepoDto[]
  state: string | null
}) {
  return (
    <Paper withBorder radius="md" p="md" data-testid={`guide-card-${guide.id}`}>
      <Stack gap="xs">
        <Group justify="space-between" wrap="wrap" align="flex-start" gap="xs">
          <Anchor component={Link} to={guide.pagePath} fw={700} size="lg">
            {guide.title}
          </Anchor>
          {state && (
            <Badge size="sm" variant="light" color="gray" style={{ maxWidth: '100%' }}>
              {state}
            </Badge>
          )}
        </Group>
        <Text size="sm">{guide.summary}</Text>
        <Text size="xs" c="dimmed">
          {guide.when}
        </Text>
        <Group gap="xs" wrap="wrap">
          <Button component={Link} to={guide.pagePath} size="xs" variant="default">
            Read the guide
          </Button>
          <Button component="a" href={guide.markdownUrl} target="_blank" rel="noreferrer" size="xs" variant="subtle" rightSection={<TbExternalLink size={12} />}>
            Markdown
          </Button>
        </Group>
        <CopyGuidePrompt guide={guide} repos={repos} yourRepos={yourRepos} compact />
      </Stack>
    </Paper>
  )
}

/**
 * GitHub #243: for a sign-in that reaches only reviews, the repos it may push to, each marked whether Antiphon follows it, with the
 * guide to start from: Flows for a followed repo, Add a repo for one Antiphon does not follow yet.
 */
function YourRepos({ repos }: { repos: GuideOwnRepoDto[] }) {
  return (
    <Alert color="blue" variant="light" title="Your repos" data-testid="your-repos">
      <Stack gap={4}>
        {repos.slice(0, 10).map((r) => (
          <Text key={r.repo} size="sm" data-testid={`your-repo-${r.repo}`}>
            <Text span ff="monospace" size="sm">
              {r.repo}
            </Text>
            {r.followed ? ': Antiphon follows it. ' : ': Antiphon does not follow it yet. '}
            <Anchor
              component={Link}
              to={`/guides/${r.followed ? 'flows' : 'add-a-repo'}?repo=${encodeURIComponent(r.repo)}`}
              size="sm"
            >
              {r.followed ? 'Configure flows' : 'Add it'}
            </Anchor>
          </Text>
        ))}
        <Text size="xs" c="dimmed">
          The repos you can push to, from your GitHub sign-in. A copy prompt for one of them carries what Antiphon knows about it.
        </Text>
      </Stack>
    </Alert>
  )
}

/** GitHub #241: what each followed repo has set up, so an operator sees which still need a guide (and a broken flow's problem). */
function FollowedRepos({ repos }: { repos: GuideRepoDto[] }) {
  const flowsFor = (repo: string) => `/guides/flows?repo=${encodeURIComponent(repo)}`
  return (
    <Paper withBorder radius="md" p="md" data-testid="followed-repos">
      <Stack gap="xs">
        <Text fw={700}>What the followed repos have set up</Text>
        {/* A list rather than a table, so it fits a phone without scrolling sideways. */}
        {repos.map((r) => (
          <Stack key={r.repo} gap={0} data-testid={`followed-repo-${r.repo}`}>
            <Text size="sm" ff="monospace" fw={600}>
              {r.repo}
            </Text>
            <Text size="sm" c={r.flowProblem ? 'red' : undefined}>
              {r.flowProblem ? `Flow problem: ${r.flowProblem}. ` : r.flows === 'declared' ? 'Its own flows. ' : r.flows === 'builtin' ? 'The built-in flow. ' : 'No change seen yet. '}
              {(r.flowProblem || r.flows !== 'declared') && (
                <Anchor component={Link} to={flowsFor(r.repo)} size="sm">
                  {r.flowProblem ? 'Fix with the Flows guide' : 'Configure flows'}
                </Anchor>
              )}
            </Text>
            <Text size="xs" c="dimmed">
              {r.environments > 0 ? `${r.environments} environment${r.environments === 1 ? '' : 's'}` : 'No environments'} ·{' '}
              {r.screens ? 'screens on' : 'no screens'}
            </Text>
          </Stack>
        ))}
      </Stack>
    </Paper>
  )
}

/** GitHub #241: above the guides, the followed repos that need one: a flow with a problem first, then those on the built-in flow. */
function NeedsSetup({ repos }: { repos: GuideRepoDto[] }) {
  const broken = repos.filter((r) => r.flowProblem)
  const builtin = repos.filter((r) => !r.flowProblem && r.flows === 'builtin')
  if (broken.length === 0 && builtin.length === 0) return null
  const flowsFor = (repo: string) => `/guides/flows?repo=${encodeURIComponent(repo)}`
  return (
    <Alert color={broken.length > 0 ? 'red' : 'blue'} variant="light" title="Repos that need a guide" data-testid="needs-setup">
      <Stack gap={4}>
        {broken.slice(0, 5).map((r) => (
          <Text key={r.repo} size="sm">
            <Text span ff="monospace" size="sm">
              {r.repo}
            </Text>
            : its flow has a problem ({r.flowProblem}), so the default applies.{' '}
            <Anchor component={Link} to={flowsFor(r.repo)} size="sm">
              Fix it with the Flows guide
            </Anchor>
          </Text>
        ))}
        {builtin.length > 0 && (
          <Text size="sm">
            {builtin.slice(0, 5).map((r) => r.repo).join(', ')}
            {builtin.length > 5 ? ` and ${builtin.length - 5} more` : ''} {builtin.length === 1 ? 'uses' : 'use'} the built-in flow.{' '}
            <Anchor component={Link} to={builtin.length === 1 ? flowsFor(builtin[0].repo) : '/guides/flows'} size="sm">
              Configure flows
            </Anchor>
          </Text>
        )}
        <Text size="xs" c="dimmed">
          Every followed repo is listed below the guides.
        </Text>
      </Stack>
    </Alert>
  )
}
