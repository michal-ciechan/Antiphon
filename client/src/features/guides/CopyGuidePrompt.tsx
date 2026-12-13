import { Autocomplete, Button, Group, List, Stack, Text } from '@mantine/core'
import { useState } from 'react'
import { TbCheck, TbCopy } from 'react-icons/tb'
import { getApiErrorMessage } from '../../api/client'
import { useGuidePrompt, type GuideSummaryDto } from '../../api/guides'
import { copyByoaText } from '../byoa/byoaClipboard'

/**
 * GitHub #241: "Copy prompt for your agent", BYOA style. The server writes the prompt: the guide's Markdown URL, this site's address,
 * what Antiphon knows about the repo (for a guide that takes one), how to check the result and open a pull request. It never holds a
 * key; for a short-lived key, use the BYOA button in the header. After a copy the facts it carried are listed, so the person sees what
 * their agent was told.
 */
export function CopyGuidePrompt({
  guide,
  repos,
  compact = false,
  initialRepo = null,
}: {
  guide: GuideSummaryDto
  repos: string[]
  compact?: boolean
  initialRepo?: string | null
}) {
  const [repo, setRepo] = useState(initialRepo ?? (repos.length === 1 ? repos[0] : ''))
  const [copied, setCopied] = useState(false)
  const prompt = useGuidePrompt()
  const copy = async () => {
    setCopied(false)
    const result = await prompt.mutateAsync({ id: guide.id, repo: guide.repoScoped && repo.trim() ? repo.trim() : null })
    await copyByoaText(result.prompt)
    setCopied(true)
  }
  return (
    <Stack gap={6}>
      <Group gap="xs" wrap="wrap" align="flex-end">
        {guide.repoScoped && (
          <Autocomplete
            size="xs"
            w={220}
            label={compact ? undefined : 'Repo'}
            aria-label={`Repo for the ${guide.title} prompt`}
            placeholder="owner/name"
            data={repos}
            value={repo}
            onChange={(value) => {
              setRepo(value)
              setCopied(false)
            }}
          />
        )}
        <Button
          size="xs"
          variant={copied ? 'light' : 'filled'}
          color={copied ? 'green' : undefined}
          loading={prompt.isPending}
          leftSection={copied ? <TbCheck size={14} /> : <TbCopy size={14} />}
          onClick={() => void copy().catch(() => setCopied(false))}
          data-testid={`copy-guide-prompt-${guide.id}`}
        >
          {copied ? 'Copied' : 'Copy prompt for your agent'}
        </Button>
      </Group>
      {prompt.error && (
        <Text size="xs" c="red">
          {getApiErrorMessage(prompt.error, 'The prompt could not be written.')}
        </Text>
      )}
      {copied && prompt.data && (
        <Stack gap={2} data-testid={`guide-prompt-known-${guide.id}`}>
          <Text size="xs" c="dimmed">
            Paste it into your coding agent (Claude Code, Codex, ...). It told the agent:
          </Text>
          <List size="xs" spacing={0}>
            {prompt.data.known.length === 0 ? (
              <List.Item>
                <Text size="xs" c="dimmed">
                  {guide.repoScoped ? 'Nothing about a repo: name one above to include what Antiphon knows about it.' : 'Only the guide.'}
                </Text>
              </List.Item>
            ) : (
              prompt.data.known.map((fact) => (
                <List.Item key={fact}>
                  <Text size="xs">{fact}</Text>
                </List.Item>
              ))
            )}
          </List>
        </Stack>
      )}
    </Stack>
  )
}
