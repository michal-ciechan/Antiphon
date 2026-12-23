import { Stack, Text, Title } from '@mantine/core'
import type { Meta, StoryObj } from '@storybook/react'
import { BeforeAfter } from './BeforeAfter'
import { useStayAtTop } from './useStayAtTop'

/** Whole screens with every suggestion on at once. For the rest of the app, pick "All suggestions" under the lightning in the toolbar. */
export default { title: 'Suggestions/Everything together' } satisfies Meta

const together = (intro: string, stories: { id: string; name: string; phone?: boolean; height?: number }[]): StoryObj => ({
  render: function Together() {
    useStayAtTop(intro)
    return (
      <Stack gap="md">
        <Title order={2} size="h3">{intro}</Title>
        <Text size="sm">Before is today. After has every suggestion on.</Text>
        {stories.map((s) => <BeforeAfter key={`${s.id} ${s.phone}`} id="all" story={s} />)}
      </Stack>
    )
  },
})
const both = (id: string, name: string, height = 1000) => [{ id, name, height }, { id, name: `${name}, on a phone`, phone: true, height: 900 }]

export const Reviewing: StoryObj = { name: 'A review you have to decide', ...together('A review you have to decide', both('review-review-run--findings-as-gate-reviewer', 'The review page', 1300)) }
export const Running: StoryObj = { name: 'A review that is running', ...together('A review that is running', both('review-review-run--running-first-round', 'The review page')) }
export const List: StoryObj = { name: 'The review list', ...together('The review list', both('review-review-runs-states--sections-very-busy', 'On a busy day', 1300)) }
export const NeedsYou: StoryObj = { name: 'What needs you', ...together('What needs you', both('home-needs-me--very-busy', 'After a day off', 1300)) }
export const Transcript: StoryObj = { name: 'A transcript', ...together('A transcript', both('review-transcript-page--finished', 'What a reviewer did')) }
export const Cockpit: StoryObj = {
  name: 'The cockpit and the menu',
  ...together('The cockpit and the menu', [
    { id: 'pages-home--busy', name: 'A busy afternoon' }, { id: 'pages-home--busy-job-chosen', name: 'A running job' },
    { id: 'pages-home--busy-on-phone', name: 'On a phone', phone: true, height: 900 },
  ]),
}
