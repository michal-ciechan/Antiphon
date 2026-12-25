import { Alert, Anchor, Box, Group, Paper, Skeleton, Stack, Text } from '@mantine/core'
import { TbArrowLeft, TbExternalLink } from 'react-icons/tb'
import { Link, useParams, useSearchParams } from 'react-router'
import { useGuides } from '../../api/guides'
import { RenderedMarkdown } from '../../shared/RenderedMarkdown'
import { useByoaPageContext } from '../byoa/byoaContext'
import { useByoaGuide } from '../byoa/useByoa'
import { CopyGuidePrompt } from './CopyGuidePrompt'
import { guideMarkdownForPeople } from './guideMarkdown'
import classes from '../../shared/GuideMarkdown.module.css'

/**
 * GitHub #241: one configuration guide (`/guides/:id`): what it sets up and when, the copy prompt, and the Markdown an agent reads at
 * `/byoa/{id}.md` with this site's address filled in, less its title, summary and the instructions for the agent.
 */
export function GuidePage() {
  const { id = 'get-started' } = useParams<{ id: string }>()
  // `?repo=owner/name` (from the home page's built-in flow hint) picks the repo for the copy prompt.
  const [search] = useSearchParams()
  const presetRepo = search.get('repo')
  const origin = window.location.origin
  const guides = useGuides()
  const guide = guides.data?.guides.find((g) => g.id === id)
  const markdown = useByoaGuide(id, origin)
  // The server's public address when it knows the guide; this page's origin otherwise.
  const markdownUrl = guide?.markdownUrl ?? `${origin}/byoa/${id}.md`
  useByoaPageContext({
    area: 'other',
    title: `Guide: ${guide?.title ?? id}`,
    route: '/guides/:id',
    ids: { guide: id },
    links: [{ label: 'This guide as Markdown', href: markdownUrl }],
    apiRoutes: [{ method: 'GET', path: `/api/guides/${id}/prompt`, description: 'the copy prompt for this guide (?repo=owner/name)' }],
  })
  return (
    <Stack gap="sm" p="md" maw={980} mx="auto" data-testid="guide-page">
      <Anchor component={Link} to="/guides" size="sm">
        <Group gap={4}>
          <TbArrowLeft size={14} />
          All guides
        </Group>
      </Anchor>
      <Stack gap={4}>
        <Text fw={700} size="xl">
          {guide?.title ?? id}
        </Text>
        {guide && (
          <>
            <Text size="sm">{guide.summary}</Text>
            <Text size="xs" c="dimmed">
              {guide.when}
            </Text>
          </>
        )}
      </Stack>
      {guide && (
        <Paper withBorder radius="md" p="sm">
          <Group justify="space-between" align="flex-start" wrap="wrap" gap="sm">
            <CopyGuidePrompt
              guide={guide}
              repos={(guides.data?.repos ?? []).map((r) => r.repo)}
              yourRepos={guides.data?.yourRepos ?? []}
              initialRepo={presetRepo}
            />
            <Anchor href={markdownUrl} target="_blank" rel="noreferrer" size="sm">
              <Group gap={4}>
                {id}.md
                <TbExternalLink size={12} />
              </Group>
            </Anchor>
          </Group>
        </Paper>
      )}
      <Paper withBorder radius="md" p="md">
        {markdown.isLoading ? (
          <Stack gap={6}>
            <Skeleton h={18} w="40%" />
            <Skeleton h={12} />
            <Skeleton h={12} w="80%" />
          </Stack>
        ) : markdown.error ? (
          <Alert color="red" title="No such guide">
            {markdown.error instanceof Error ? markdown.error.message : 'The guide could not be loaded.'}{' '}
            <Anchor component={Link} to="/guides">
              See every guide
            </Anchor>
          </Alert>
        ) : (
          <Box data-testid="guide-markdown" className={classes.markdown}>
            <RenderedMarkdown>{guideMarkdownForPeople(markdown.data ?? '', guide?.summary ?? null)}</RenderedMarkdown>
          </Box>
        )}
      </Paper>
    </Stack>
  )
}
