import type { Meta } from '@storybook/react'
import type { QueryClient } from '@tanstack/react-query'
import type { MeDto } from '../api/teamHome'
import { useFakeViewerStore } from '../features/review/fake/fakeViewer'
import { seeded } from '../features/teamHome/teamHomeSeed'
import { WithScenario } from './ScenarioPage'

/**
 * GitHub #240: the scenario book. One story per step of each team job (design.md J1 to J8; J9 is GitHub #241's first-day walkthrough), titled `Scenarios/<job>/<n> <step>`.
 * Each step declares its person and what they are trying to do in `parameters.scenario`; `WithScenario` (ScenarioPage.tsx) puts that
 * on the page as `data-scenario` (the screens capture reads it into the book). `step` makes the person the viewer: the review fake's
 * "Viewing as" (`useFakeViewerStore`), and `teamHomeAs` seeds the team home's signed-in person. Antiphon screenshots every step at desktop and phone width, scores it
 * 1 to 5 for simple and obvious, and shows it on /scenarios.
 */

export const JOBS = {
  J1: 'What needs me now?',
  J2: 'Where are my changes?',
  J3: 'Fix what came back',
  J4: 'Approve a design early',
  J5: 'See what users will see',
  J6: 'What is my team doing?',
  J7: 'After merge',
  J8: 'Be told at the right time',
  J9: 'Find my way in',
} as const

export type JobId = keyof typeof JOBS

/** The people in the book: the review fake's people, so "Viewing as" and the team home agree. */
export const PEOPLE = {
  author: { label: 'Alice Smith (author)', login: 'asmith', displayName: 'Alice Smith', isOperator: true, teams: ['payments-core'] },
  architect: { label: 'Hugo Martin (architecture reviewer)', login: 'hmartin', displayName: 'Hugo Martin', isOperator: false, teams: ['payments-core', 'platform-sre'] },
  uiReviewer: { label: 'Dana Ruiz (UI reviewer)', login: 'druiz', displayName: 'Dana Ruiz', isOperator: false, teams: ['web-experience'] },
  lead: { label: 'Kenji Sato (team lead)', login: 'ksato', displayName: 'Kenji Sato', isOperator: true, teams: ['payments-core'] },
  // GitHub #241: a new teammate signed in with GitHub, with no repo and no team yet (not one of the review fake's people).
  newcomer: { label: 'Sam Lee (new teammate)', login: 'slee', displayName: 'Sam Lee', isOperator: false, teams: [] },
} as const

export type ScenarioPerson = (typeof PEOPLE)[keyof typeof PEOPLE]

/** A step's `parameters.scenario`; the server reads job, jobTitle, step, stepTitle, person and goal. */
export interface ScenarioParameters {
  job: JobId
  jobTitle: string
  step: number
  stepTitle: string
  person: string
  login: string
  goal: string
}

/** The meta of a job's scenario file. */
export function scenarioMeta(job: JobId): Meta {
  return {
    title: `Scenarios/${job} ${JOBS[job]}`,
    parameters: { layout: 'padded' },
    decorators: [WithScenario],
  }
}

/** A step: its story name (`<n> <step>`) and its scenario. */
export function step(job: JobId, n: number, stepTitle: string, person: ScenarioPerson, goal: string) {
  const scenario: ScenarioParameters = { job, jobTitle: JOBS[job], step: n, stepTitle, person: person.label, login: person.login, goal }
  return {
    name: `${n} ${stepTitle}`,
    parameters: { scenario, docs: { description: { story: `${person.label}: ${goal}` } } },
    beforeEach: () => {
      useFakeViewerStore.setState({ login: person.login })
    },
  }
}

/** The team home's data as the step's person. */
export function teamHomeAs(person: ScenarioPerson): QueryClient {
  const me: Partial<MeDto> = { login: person.login, displayName: person.displayName, isOperator: person.isOperator, teams: [...person.teams] }
  return seeded(me)
}
