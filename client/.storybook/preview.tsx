import type { Preview } from '@storybook/react'
import { MantineProvider } from '@mantine/core'
import { Notifications } from '@mantine/notifications'
import { INITIAL_VIEWPORTS } from 'storybook/viewport'
import '@mantine/core/styles.css'
import '@mantine/notifications/styles.css'
import { theme } from '../src/theme'

const preview: Preview = {
  // `parameters: { now: <ms> }` holds the clock still for one story, then gives it back.
  beforeEach: ({ parameters }) => {
    const now = parameters.now as number | undefined
    if (now === undefined) return
    const realNow = Date.now
    Date.now = () => now
    return () => {
      Date.now = realNow
    }
  },
  parameters: {
    // Device presets in the viewport toolbar (pick one to see its dimensions / test mobile layouts).
    viewport: { options: INITIAL_VIEWPORTS },
    // The sidebar's order: what to read first, then the app, then old design proposals.
    options: { storySort: { order: ['Grill me', ['Start here', 'All options'], 'Pages', 'Review', 'Agents', '*', 'Scenarios', 'Proposals'] } },
  },
  decorators: [
    (Story) => (
      <MantineProvider theme={theme} defaultColorScheme="dark">
        <Notifications position="top-right" />
        <div style={{ padding: '2rem', background: '#141517', minHeight: '100vh' }}>
          <Story />
        </div>
      </MantineProvider>
    ),
  ],
}

export default preview
