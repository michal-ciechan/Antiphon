import { Box, Paper, Text } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { useState } from 'react'
import { useSuggestion } from '../../../shared/suggestions'
import { NOW, httpApi, storyFrame } from '../run/runStorySeed'
import type { RuleChange } from './ruleChange'
import { RuleChanges } from './RuleChanges'
import { RULE_CHANGES } from './ruleChangeSeed'

/** Changes to the checks that lost disputes suggest. The app has no such page yet. */
const meta: Meta = { title: 'Review/Suggested rule changes', parameters: { layout: 'fullscreen' }, beforeEach: () => httpApi() }
export default meta

type Story = StoryObj

function Page({ start }: { start: RuleChange[] }) {
  const [items, setItems] = useState(start)
  const on = useSuggestion('rule-changes')
  if (!on)
    return (
      <Paper withBorder p="lg" m="md">
        <Text size="sm" fw={600}>Today there is no page for this.</Text>
        <Text size="xs" c="dimmed">
          Antiphon already writes these suggestions and opens pull requests for them, but they can only be read through the API.
        </Text>
      </Paper>
    )
  return (
    <Box p="md">
      <RuleChanges items={items} now={NOW} onAct={(c, action, text) =>
        setItems((all) => all.map((x) => x.id !== c.id ? x
          : action === 'edit' ? { ...x, patchText: text ?? x.patchText }
            : action === 'dismiss' ? { ...x, status: 'rejected' }
              : { ...x, status: 'awaiting-eval', problem: null, pullRequestNumber: 641,
                pullRequestUrl: 'https://github.com/lumen/payments-api/pull/641' }))} />
    </Box>
  )
}

const page = (start: RuleChange[]) => storyFrame(<Page start={start} />)

/** Three wait for somebody, one is being tested in a pull request, one is merged. */
export const Waiting: Story = { render: () => page(RULE_CHANGES) }

/** Nothing has been suggested. */
export const Empty: Story = { render: () => page([]) }

export const OnPhone: Story = { globals: { viewport: { value: 'iphone12' } }, render: () => page(RULE_CHANGES) }
