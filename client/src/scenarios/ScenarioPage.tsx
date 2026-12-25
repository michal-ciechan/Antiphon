import type { Decorator } from '@storybook/react'
import { QueryClientProvider, type QueryClient } from '@tanstack/react-query'
import type { ReactNode } from 'react'
import { MemoryRouter } from 'react-router'
import type { ScenarioParameters } from './scenario'

/** GitHub #240: a page under the app's providers: the query client and a router at `path`. */
export function Page({ client, path = '/', children }: { client: QueryClient; path?: string; children: ReactNode }) {
  return (
    <QueryClientProvider client={client}>
      <MemoryRouter initialEntries={[path]}>{children}</MemoryRouter>
    </QueryClientProvider>
  )
}

/** Puts the step's scenario on the page for the capture (`data-scenario`); renders nothing visible. */
export const WithScenario: Decorator = (Story, context) => {
  const scenario = context.parameters.scenario as ScenarioParameters | undefined
  return (
    <div data-scenario={scenario ? JSON.stringify(scenario) : undefined} style={{ display: 'contents' }}>
      <Story />
    </div>
  )
}
