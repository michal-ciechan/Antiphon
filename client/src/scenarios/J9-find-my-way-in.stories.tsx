import type { StoryObj } from '@storybook/react'
import { afterMergeKeys } from '../api/afterMerge'
import { agentTaskKeys, type AgentTaskListEnvelopeDto } from '../api/agentTasks'
import { boardKeys } from '../api/boards'
import { changeKeys } from '../api/changes'
import { flowKeys } from '../api/flows'
import { teamHomeKeys, type NeedsMeDto } from '../api/teamHome'
import { TeamFlowPane } from '../features/flows/TeamFlowPane'
import { GuidePage } from '../features/guides/GuidePage'
import { GuidesPage } from '../features/guides/GuidesPage'
import { REPOS, seedGuides, setupItem } from '../features/guides/guidesSeed'
import { myWorkSince } from '../features/teamHome/myWorkSince'
import { NOW } from '../features/teamHome/teamHomeSeed'
import { TeamHomePage } from '../features/teamHome/TeamHomePage'
import { Route, Routes } from 'react-router'
import { Page } from './ScenarioPage'
import { PEOPLE, scenarioMeta, step, teamHomeAs, type ScenarioPerson } from './scenario'

/**
 * J9 (GitHub #241): the first day, as three people. A new teammate signed in with GitHub, with no repo yet, finds what waits on
 * them and how to add their repo; a repo owner sees their repo is on the built-in flow and copies the Flows prompt for their agent;
 * an operator sees which repos are set up and where teams are configured.
 */
// Storybook indexes the file statically: the default export is an object literal with a literal title (scenario.test.ts).
export default { ...scenarioMeta('J9'), title: 'Scenarios/J9 Find my way in' }
type Story = StoryObj

const newcomer = PEOPLE.newcomer
const owner = PEOPLE.author
const operator = PEOPLE.lead

/**
 * A first-day home: nothing waits on them, no change, no card or task, no flow; a sign-in that reaches only reviews, which can push
 * to one repo Antiphon follows and one it does not (GitHub #243). Their Set up checklist (GitHub #244) has the followed repo ticked.
 */
function firstDay(person: ScenarioPerson) {
  const client = teamHomeAs(person)
  const empty: NeedsMeDto = {
    login: person.login, displayName: person.displayName, isOperator: person.isOperator, teams: [...person.teams], lens: 'me', items: [],
    fleet: null, count: 0, generatedAt: new Date(NOW).toISOString(),
  }
  client.setQueryData(teamHomeKeys.needs('me'), empty)
  client.setQueryData(changeKeys.mine, { login: person.login, items: [], generatedAt: empty.generatedAt })
  client.setQueryData(boardKeys.cardsFor({ updatedSince: myWorkSince(NOW) }), { cards: [], truncated: false })
  client.setQueryData(agentTaskKeys.list(false, { since: 'default' }), { scope: null, items: [], excluded: {} } as unknown as AgentTaskListEnvelopeDto)
  client.setQueryData(flowKeys.teamFlow('team', null, null), {
    lens: 'team', team: null, repo: null, flows: [], changes: 0, waitingOnPerson: 0, repos: [], teams: [], generatedAt: empty.generatedAt,
  })
  client.setQueryData(afterMergeKeys.environments(null), { repo: null, repos: [], environments: [] })
  return seedGuides(
    client,
    {
      repos: [],
      canSeeRepos: false,
      yourRepos: [
        { repo: REPOS[0].repo, followed: true, flows: 'builtin' },
        { repo: 'lumen/onboarding', followed: false, flows: 'unknown' },
      ],
    },
    {
      items: [
        setupItem('repo', true, `Antiphon follows ${REPOS[0].repo}.`),
        setupItem('flows', false, `${REPOS[0].repo} uses the built-in flow (build, code review, merge).`),
        setupItem('notifications', false, 'No browser push and no linked chat yet.'),
        setupItem('byoa', false, 'No key yet: one lets your own coding agent act in Antiphon for you.'),
      ],
      dismissed: false,
    },
  )
}

function guideRoutes() {
  return (
    <Routes>
      <Route path="/guides" element={<GuidesPage />} />
      <Route path="/guides/:id" element={<GuidePage />} />
    </Routes>
  )
}

export const LandOnHome: Story = {
  ...step('J9', 1, 'Land on the home page', newcomer, 'See what waits on me on my first day, and where to start'),
  render: () => (
    <Page client={firstDay(newcomer)}>
      <TeamHomePage />
    </Page>
  ),
}

export const OpenTheGuides: Story = {
  ...step('J9', 2, 'Open the guides', newcomer, 'Find out how to set Antiphon up for my repo'),
  render: () => (
    <Page client={firstDay(newcomer)} path="/guides">
      {guideRoutes()}
    </Page>
  ),
}

export const ReadAddARepo: Story = {
  ...step('J9', 3, 'Read Add a repo', newcomer, 'Learn how to get my repo reviewed, or copy the prompt into my agent'),
  render: () => (
    <Page client={firstDay(newcomer)} path="/guides/add-a-repo">
      {guideRoutes()}
    </Page>
  ),
}

export const SeeTheBuiltinFlow: Story = {
  ...step('J9', 4, 'See my repo is on the built-in flow', owner, 'Tell whether my repo has its own stages, and how to give it some'),
  render: () => (
    <Page client={seedGuides(teamHomeAs(owner))}>
      <TeamFlowPane />
    </Page>
  ),
}

export const CopyTheFlowsPrompt: Story = {
  ...step('J9', 5, 'Copy the Flows prompt for my agent', owner, 'Have my own coding agent write the flow file and open a pull request'),
  render: () => (
    <Page client={seedGuides(teamHomeAs(owner), { repos: [REPOS[0]] })} path="/guides/flows">
      {guideRoutes()}
    </Page>
  ),
}

export const SeeWhatIsSetUp: Story = {
  ...step('J9', 6, 'See which repos are set up', operator, 'See which repos have their own flows, environments and screens, and which guide sets up teams'),
  render: () => (
    <Page client={seedGuides(teamHomeAs(operator))} path="/guides">
      {guideRoutes()}
    </Page>
  ),
}
