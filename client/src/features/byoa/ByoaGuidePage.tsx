import { Alert, Anchor, Box, Button, CopyButton, Group, Paper, Skeleton, Stack, Text } from '@mantine/core'
import { TbCheck, TbCopy } from 'react-icons/tb'
import { Link, useParams } from 'react-router'
import { RenderedMarkdown } from '../../shared/RenderedMarkdown'
import classes from '../../shared/GuideMarkdown.module.css'
import { useByoaPageContext, type ByoaGuideArea } from './byoaContext'
import { ByoaIcon } from './ByoaIcon'
import { useByoaGuide } from './useByoa'

const GUIDES: { area: string; title: string }[] = [
  { area: 'index', title: 'Index' },
  { area: 'reviews', title: 'Reviews' },
  { area: 'cards-and-agents', title: 'Cards and agents' },
  { area: 'experiments', title: 'Experiments' },
  { area: 'schedules', title: 'Schedules' },
]

/**
 * GitHub #113: a BYOA guide page (`/byoa/:area`): the same Markdown an agent reads at `/byoa/{area}.md`, with this
 * site's address filled in, and a one-line "point an agent here" copy.
 */
export function ByoaGuidePage() {
  const { area = 'index' } = useParams<{ area: string }>()
  const origin = window.location.origin
  const guide = useByoaGuide(area, origin)
  const markdownUrl = `${origin}/byoa/${area}.md`
  const known = GUIDES.find((g) => g.area === area)

  useByoaPageContext({
    area: 'other',
    title: `BYOA guide: ${known?.title ?? area}`,
    route: '/byoa/:area',
    guide: area === 'index' || !known ? undefined : (area as ByoaGuideArea),
    ids: { guide: area },
    links: [{ label: 'This guide as Markdown', href: markdownUrl }],
    apiRoutes: [{ method: 'GET', path: '/api/byoa', description: 'the guide index as JSON' }],
  })

  return (
    <Stack gap="sm" p="md" maw={980}>
      <Group justify="space-between" align="flex-end" wrap="wrap">
        <Group gap={10}>
          <ByoaIcon size={22} />
          <Text fw={700} size="lg">
            BYOA guide: {known?.title ?? area}
          </Text>
        </Group>
        <CopyButton value={`Read ${markdownUrl} and follow it.`}>
          {({ copied, copy }) => (
            <Button size="xs" onClick={copy} leftSection={copied ? <TbCheck size={14} /> : <TbCopy size={14} />}>
              {copied ? 'Copied' : 'Copy “point an agent here”'}
            </Button>
          )}
        </CopyButton>
      </Group>
      <Group gap="md">
        {GUIDES.map((g) => (
          <Anchor key={g.area} component={Link} to={`/byoa/${g.area}`} size="sm" fw={g.area === area ? 700 : undefined}>
            {g.title}
          </Anchor>
        ))}
        <Anchor href={markdownUrl} target="_blank" rel="noreferrer" size="sm">
          {area}.md
        </Anchor>
        <Anchor component={Link} to="/byoa/keys" size="sm">
          BYOA keys
        </Anchor>
      </Group>
      <Paper withBorder radius="md" p="md">
        {guide.isLoading ? (
          <Stack gap={6}>
            <Skeleton h={18} w="40%" />
            <Skeleton h={12} />
            <Skeleton h={12} w="80%" />
          </Stack>
        ) : guide.error ? (
          <Alert color="danger" title="No such guide">
            {guide.error instanceof Error ? guide.error.message : 'The guide could not be loaded.'}
          </Alert>
        ) : (
          <Box data-testid="byoa-guide" className={classes.markdown}>
            <RenderedMarkdown>{guide.data ?? ''}</RenderedMarkdown>
          </Box>
        )}
      </Paper>
    </Stack>
  )
}
